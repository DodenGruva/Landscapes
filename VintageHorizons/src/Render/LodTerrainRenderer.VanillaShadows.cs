using HarmonyLib;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// Unified terrain and cloud shadows inside Vintage Story's own world shaders (0.5.3-dev.52).
///
/// Replaces the 0.5.3-dev.45-dev.51 full-screen multiplicative overlay pass at opaque 0.375 with
/// in-memory shader injection via <see cref="VanillaShadowShaderPatcher"/> into
/// <c>getBrightnessFromShadowMap()</c>. Vanilla's shadow maps, distant hill shadows and projected
/// cloud shadows combine with <c>min()</c> before face shading, block-light override, daylight
/// boost and atmospheric fog -- matching cached LOD terrain's exact lighting order and eliminating
/// double-darkening, darkened fog and height-map cave guesses.
/// </summary>
public partial class LodTerrainRenderer
{
    /// <summary>Order ahead of SystemRenderShadowMap.OnRenderBefore (0.0) to clear any leaked ambient hold.</summary>
    internal const double LowSunBeforeRestoreOrder = -0.1;

    /// <summary>Order after SystemRenderShadowMap's 1.0 finish callbacks on ShadowFarDone/ShadowNearDone.</summary>
    internal const double ShadowDoneWitnessOrder = 1.1;

    /// <summary>
    /// ShadowFar/ShadowNear order just ahead of SystemRenderShadowMap's pass setup (0.0): swaps the
    /// calendar's sun for the clamped shadow sun (0.5.4-dev.56).
    /// </summary>
    internal const double LowSunSwapOrder = -0.1;

    /// <summary>
    /// ShadowFar/ShadowNear order just after SystemRenderShadowMap's setup (0.0) and strictly before
    /// SystemRenderTerrain (0.37) and SystemRenderEntities (0.4) draw casters: restores the calendar.
    /// </summary>
    internal const double LowSunSwapRestoreOrder = 0.01;

    /// <summary>Vanilla engine's shadow-pass skip cutoff (ClientMain / SystemRenderShadowMap).</summary>
    internal const float VanillaShadowIntensityCutoff = LowSunShadowMath.VanillaShadowCutoff;

    static readonly AccessTools.FieldRef<AmbientManager, float>? ambientDropShadowRef = TryCreateAmbientDropShadowRef();

    static AccessTools.FieldRef<AmbientManager, float>? TryCreateAmbientDropShadowRef()
    {
        try
        {
            return AccessTools.FieldRefAccess<AmbientManager, float>("DropShadowIntensity");
        }
        catch
        {
            return null;
        }
    }

    sealed class ShadowPassWitnessRenderer(Action onComplete, double order) : IRenderer
    {
        public double RenderOrder => order;
        public int RenderRange => 9999;
        public void OnRenderFrame(float dt, EnumRenderStage stage) => onComplete();
        public void Dispose() { }
    }

    VanillaShadowShaderPatcher? vanillaShadowPatcher;
    ShadowPassWitnessRenderer? lowSunBeforeRestore;
    ShadowPassWitnessRenderer? shadowFarDoneWitness;
    ShadowPassWitnessRenderer? shadowNearDoneWitness;
    ShadowPassWitnessRenderer? shadowFarSwap;
    ShadowPassWitnessRenderer? shadowFarSwapRestore;
    ShadowPassWitnessRenderer? shadowNearSwap;
    ShadowPassWitnessRenderer? shadowNearSwapRestore;
    long vanillaShadowFarDoneFrame = -1;
    long vanillaShadowNearDoneFrame = -1;
    long lowSunSnapshotFrame = -1;
    float lowSunAppliedFloor;
    LowSunAmbientHoldState lowSunHold;
    LowSunCalendarSwapState lowSunCalendarSwap;

    /// <summary>This frame's emergence ramp (0..1) on the apparent sun; 0 while low-sun is off.</summary>
    float lowSunEmergence;

    /// <summary>The engine casts from the sun this frame (never the moon); off or moon keeps every consumer at dev.54.</summary>
    bool lowSunSunSelected;

    /// <summary>The game's own DropShadowIntensity as this frame's Before left it (before any hold).</summary>
    float lowSunStockDropShadow;

    /// <summary>The shadow sun (sun selected, above -3 deg) is valid for far terrain, seam fog and the horizon map.</summary>
    bool lowSunShadowSunActive;

    /// <summary>The engine's shadow passes and vanilla hill shadows take the clamped sun (sun selected, -3..+1.5 deg).</summary>
    bool lowSunClampSunActive;

    /// <summary>Shadow-casting sun: the live azimuth held at or above sin(1.5 deg). Never the drawn sun.</summary>
    readonly Vec3f lowSunShadowSun = new();
    static readonly Vec3f NoShadowSun = new();
    readonly Vec3f vanillaShadowSun = new();
    string? vanillaShadowOffReason = "waiting for shader reload";

    /// <summary>How much light the game's own shadows take at full intensity (fogandlight.fsh's 0.5).</summary>
    internal const float GameShadowDarkness = 0.5f;

    bool vanillaTerrainShadowsEnabled = true;

    /// <summary>Session switch for comparing (`.dlclouds vanillashadows on|off`); not saved.</summary>
    internal bool VanillaTerrainShadowsEnabled
    {
        get => vanillaTerrainShadowsEnabled;
        set
        {
            vanillaTerrainShadowsEnabled = value;
            if (!value) RestoreLowSunPassState();
        }
    }

    bool lowSunShadowsEnabled = true;

    /// <summary>Session A/B switch for low-sun shadow visibility (`.dlclouds lowsun on|off`); not saved.</summary>
    internal bool LowSunShadowsEnabled
    {
        get => lowSunShadowsEnabled;
        set
        {
            lowSunShadowsEnabled = value;
            if (!value) RestoreLowSunPassState();
        }
    }

    /// <summary>Strength of the low-sun shadow floor (0-1, 0.80 = 40% shadow darkening; Developer dial).</summary>
    public float LowSunShadowStrength { get; set; } = LowSunShadowMath.DefaultStrength;

    /// <summary>
    /// Single effective-enable predicate unifying the session toggle and the 0% Developer dial so
    /// 0% restores exact dev.54 parity (no hold, legacy 0.05 horizon ramp, no low-sun horizon mix).
    /// </summary>
    internal bool EffectiveLowSunShadowsEnabled =>
        LowSunShadowMath.IsEffectivelyEnabled(LowSunShadowsEnabled, LowSunShadowStrength);

    /// <summary>
    /// Session diagnostic (`.dlclouds shadowsplit on|off`): tints vanilla world pixels by shadow
    /// source -- blue for the game's shadow map, red for distant hill/outer shadows, green for clouds.
    /// </summary>
    internal bool ShadowSplitDebug { get; set; }

    internal string VanillaShadowStatus => vanillaShadowOffReason == null
        ? $"in {vanillaShadowPatcher?.PatchedProgramCount ?? 0} vanilla world shaders"
        : "not on vanilla terrain: " + vanillaShadowOffReason;

    void LoadVanillaShadowShader()
    {
        LoadLodShadowMapShader();
        LoadHorizonShadowMapShader();
        if (vanillaShadowPatcher == null || !vanillaShadowPatcher.Installed)
            vanillaShadowOffReason = "shader hook not installed";
        else if (vanillaShadowPatcher.PatchedProgramCount == 0)
            vanillaShadowOffReason = "no vanilla world shaders patched";
        else
            vanillaShadowOffReason = null;
    }

    void RegisterVanillaShadowStage()
    {
        vanillaShadowFarDoneFrame = -1;
        vanillaShadowNearDoneFrame = -1;
        lowSunSnapshotFrame = -1;
        lowSunAppliedFloor = 0f;
        ClearLowSunShadowSun();
        lowSunHold.ResetWithoutWrite();
        lowSunCalendarSwap.ResetWithoutWrite();
        vanillaShadowPatcher = new VanillaShadowShaderPatcher
        {
            WaterDepthNormalized = WaterDepthNormalized
        };
        if (!vanillaShadowPatcher.Install(capi.Logger, BindVanillaWorldShadows))
        {
            vanillaShadowPatcher.Dispose();
            vanillaShadowPatcher = null;
            vanillaShadowOffReason = "shader hook unavailable";
            return;
        }

        // Ordered ahead of SystemRenderShadowMap.OnRenderBefore (0.0) so an exceptional abort
        // during a forced shadow pass can never leave 0.02 in AmbientManager for the next frame's
        // dt/4 decay.
        lowSunBeforeRestore = new ShadowPassWitnessRenderer(
            RestoreLowSunPassState, LowSunBeforeRestoreOrder);
        shadowFarDoneWitness = new ShadowPassWitnessRenderer(
            OnShadowFarDoneWitness, ShadowDoneWitnessOrder);
        shadowNearDoneWitness = new ShadowPassWitnessRenderer(
            OnShadowNearDoneWitness, ShadowDoneWitnessOrder);
        // Pass-only calendar swap (0.5.4-dev.56, no Harmony): only SystemRenderShadowMap's own setup at
        // 0.0 sees the clamped sun; casters (0.37 terrain, 0.4 entities) and every later stage see the real one.
        shadowFarSwap = new ShadowPassWitnessRenderer(ApplyLowSunCalendarSwap, LowSunSwapOrder);
        shadowFarSwapRestore = new ShadowPassWitnessRenderer(RestoreLowSunCalendarSwap, LowSunSwapRestoreOrder);
        shadowNearSwap = new ShadowPassWitnessRenderer(ApplyLowSunCalendarSwap, LowSunSwapOrder);
        shadowNearSwapRestore = new ShadowPassWitnessRenderer(RestoreLowSunCalendarSwap, LowSunSwapRestoreOrder);
        capi.Event.RegisterRenderer(lowSunBeforeRestore, EnumRenderStage.Before,
            "dodenslandscapes-lowsun-restore");
        capi.Event.RegisterRenderer(shadowFarDoneWitness, EnumRenderStage.ShadowFarDone,
            "dodenslandscapes-shadowfar-witness");
        capi.Event.RegisterRenderer(shadowNearDoneWitness, EnumRenderStage.ShadowNearDone,
            "dodenslandscapes-shadownear-witness");
        capi.Event.RegisterRenderer(shadowFarSwap, EnumRenderStage.ShadowFar,
            "dodenslandscapes-lowsun-farswap");
        capi.Event.RegisterRenderer(shadowFarSwapRestore, EnumRenderStage.ShadowFar,
            "dodenslandscapes-lowsun-farswap-restore");
        capi.Event.RegisterRenderer(shadowNearSwap, EnumRenderStage.ShadowNear,
            "dodenslandscapes-lowsun-nearswap");
        capi.Event.RegisterRenderer(shadowNearSwapRestore, EnumRenderStage.ShadowNear,
            "dodenslandscapes-lowsun-nearswap-restore");
    }

    void UnregisterVanillaShadowStage()
    {
        RestoreLowSunPassState();
        if (lowSunBeforeRestore != null)
            capi.Event.UnregisterRenderer(lowSunBeforeRestore, EnumRenderStage.Before);
        if (shadowFarDoneWitness != null)
            capi.Event.UnregisterRenderer(shadowFarDoneWitness, EnumRenderStage.ShadowFarDone);
        if (shadowNearDoneWitness != null)
            capi.Event.UnregisterRenderer(shadowNearDoneWitness, EnumRenderStage.ShadowNearDone);
        if (shadowFarSwap != null)
            capi.Event.UnregisterRenderer(shadowFarSwap, EnumRenderStage.ShadowFar);
        if (shadowFarSwapRestore != null)
            capi.Event.UnregisterRenderer(shadowFarSwapRestore, EnumRenderStage.ShadowFar);
        if (shadowNearSwap != null)
            capi.Event.UnregisterRenderer(shadowNearSwap, EnumRenderStage.ShadowNear);
        if (shadowNearSwapRestore != null)
            capi.Event.UnregisterRenderer(shadowNearSwapRestore, EnumRenderStage.ShadowNear);
        lowSunBeforeRestore = null;
        shadowFarDoneWitness = null;
        shadowNearDoneWitness = null;
        shadowFarSwap = null;
        shadowFarSwapRestore = null;
        shadowNearSwap = null;
        shadowNearSwapRestore = null;
        vanillaShadowFarDoneFrame = -1;
        vanillaShadowNearDoneFrame = -1;
        lowSunSnapshotFrame = -1;
        lowSunAppliedFloor = 0f;
        ClearLowSunShadowSun();
        DisposeLodShadowMap();
        DisposeHorizonShadowMap();
        vanillaShadowPatcher?.Dispose();
        vanillaShadowPatcher = null;
    }

    int CurrentShadowQuality() =>
        capi.Ambient is AmbientManager am ? am.ShadowQuality : ClientSettings.ShadowMapQuality;

    void OnShadowFarDoneWitness()
    {
        // Backstop: the +0.01 restore normally ran already; an aborted pass must not leak the clamped sun.
        RestoreLowSunCalendarSwap();
        vanillaShadowFarDoneFrame = frameCounter;
        // ClientMain branches on AmbientManager.ShadowQuality > 1 immediately after ShadowFarDone.
        // Only restore here at quality 1; at quality 2..4, ShadowNear still reads DropShadowIntensity.
        if (lowSunHold.IsActive && ambientDropShadowRef != null && capi.Ambient is AmbientManager am)
            lowSunHold.OnShadowFarDone(ref ambientDropShadowRef(am), CurrentShadowQuality());
    }

    void OnShadowNearDoneWitness()
    {
        RestoreLowSunCalendarSwap();
        vanillaShadowNearDoneFrame = frameCounter;
        if (lowSunHold.IsActive && ambientDropShadowRef != null && capi.Ambient is AmbientManager am)
            lowSunHold.OnShadowNearDone(ref ambientDropShadowRef(am));
    }

    internal void RestoreLowSunAmbientHold()
    {
        if (!lowSunHold.IsActive) return;
        if (ambientDropShadowRef != null && capi.Ambient is AmbientManager am)
            lowSunHold.Restore(ref ambientDropShadowRef(am));
        else
            lowSunHold.ResetWithoutWrite();
    }

    /// <summary>Puts every temporary engine value back: the ambient hold and the calendar swap.</summary>
    internal void RestoreLowSunPassState()
    {
        RestoreLowSunCalendarSwap();
        RestoreLowSunAmbientHold();
    }

    /// <summary>
    /// ShadowFar/ShadowNear at -0.1: hands SystemRenderShadowMap's light-view setup the clamped shadow
    /// sun, so a sun at or under the horizon casts from 1.5 deg on its own azimuth instead of from below.
    /// </summary>
    void ApplyLowSunCalendarSwap()
    {
        if (!LowSunShadowMath.ShouldSwapCalendar(EffectiveLowSunShadowsEnabled,
                lowSunSnapshotFrame == frameCounter, lowSunAppliedFloor, lowSunStockDropShadow, lowSunClampSunActive))
            return;
        if (capi.World?.Calendar is not IClientGameCalendar cal) return;
        lowSunCalendarSwap.Apply(cal.SunPositionNormalized, cal.SunPosition, lowSunShadowSun);
    }

    void RestoreLowSunCalendarSwap()
    {
        if (!lowSunCalendarSwap.IsActive) return;
        if (capi.World?.Calendar is IClientGameCalendar cal)
            lowSunCalendarSwap.Restore(cal.SunPositionNormalized, cal.SunPosition);
        else
            lowSunCalendarSwap.ResetWithoutWrite();
    }

    void ClearLowSunShadowSun()
    {
        lowSunEmergence = 0f;
        lowSunSunSelected = false;
        lowSunStockDropShadow = 0f;
        lowSunShadowSunActive = false;
        lowSunClampSunActive = false;
        lowSunShadowSun.Set(0f, 0f, 0f);
    }

    /// <summary>
    /// Clears per-frame low-sun snapshot and cascade stamps on early-exit frames (such as
    /// <c>FrameWidth == 0</c> before <c>frameCounter++</c>) so prior-frame stamps can never look current.
    /// </summary>
    void InvalidateLowSunShadowFrame()
    {
        RestoreLowSunPassState();
        lowSunSnapshotFrame = -1;
        lowSunAppliedFloor = 0f;
        ClearLowSunShadowSun();
        vanillaShadowFarDoneFrame = -1;
        vanillaShadowNearDoneFrame = -1;
    }

    /// <summary>
    /// <c>vhFarShadowFade</c>: the emergence ramp while low-sun is on and the sun is selected, -1 (dev.54 ramp
    /// on the real sun) while off or under the moon. Without this frame's snapshot it reads the calendar.
    /// </summary>
    internal float LowSunFarShadowFade()
    {
        if (!EffectiveLowSunShadowsEnabled) return -1f;
        if (lowSunSnapshotFrame == frameCounter)
            return LowSunShadowMath.FarShadowFadeUniform(true, lowSunSunSelected, lowSunEmergence);
        IClientGameCalendar cal = capi.World.Calendar;
        return LowSunShadowMath.FarShadowFadeUniform(true,
            LowSunShadowMath.IsSunSelected(cal.SunLightStrength, cal.MoonLightStrength),
            LowSunShadowMath.EmergenceRamp(cal.SunPositionNormalized.Y));
    }

    /// <summary><c>vhShadowSunPos</c>: the clamped shadow sun, or zero so shaders use <c>sunPosition</c>.</summary>
    internal Vec3f LowSunShadowSunUniform() =>
        EffectiveLowSunShadowsEnabled && lowSunSnapshotFrame == frameCounter && lowSunShadowSunActive
            ? lowSunShadowSun : NoShadowSun;

    /// <summary>
    /// Runs once per non-minimized frame in Before (order 0.994, strictly after
    /// SystemRenderShadowMap.OnRenderBefore at 0.0 and right after <c>frameCounter++</c>).
    /// Snapshots the low-sun floor independent of LOD draw-list emptiness and holds skipped solar
    /// passes for low sun or localized weather. The last required cascade restores the ambient value.
    /// </summary>
    void PrepareLowSunShadowFrame(bool allowAmbientHold, AmbientModifier? weatherMod,
        AmbientModifier? serverMod, float serverFogPenalty)
    {
        RestoreLowSunPassState();
        lowSunSnapshotFrame = frameCounter;
        lowSunAppliedFloor = 0f;
        ClearLowSunShadowSun();

        bool lowSunEnabled = EffectiveLowSunShadowsEnabled;
        IClientGameCalendar cal = capi.World.Calendar;
        Vec3f rawSun = cal.SunPositionNormalized;
        var player = capi.World.Player?.Entity;
        float apparentSunY = player != null
            ? LowSunShadowMath.ApparentSunY(rawSun.Y, player.Pos.Y, capi.World.SeaLevel)
            : rawSun.Y;
        float sunLight = cal.SunLightStrength;
        float moonLight = cal.MoonLightStrength;
        AmbientManager? am = capi.Ambient as AmbientManager;
        int shadowQuality = am != null ? am.ShadowQuality : ClientSettings.ShadowMapQuality;
        int patchedPrograms = vanillaShadowPatcher?.PatchedProgramCount ?? 0;
        bool vanillaInjectionReady = VanillaTerrainShadowsEnabled
            && vanillaShadowPatcher is { Installed: true } && patchedPrograms > 0;
        bool ambientFieldReady = am != null && ambientDropShadowRef != null;
        float stockAmbientDrop = ambientFieldReady
            ? ambientDropShadowRef!(am!)
            : capi.Render.ShaderUniforms.DropShadowIntensity;
        float fogPenalty = LowSunShadowMath.VanillaFogPenalty(weatherMod, serverMod);
        ref var probe = ref shadowProbe.Prepare;
        probe = new LowSunShadowProbe.PrepareState
        {
            Frame = frameCounter,
            Branch = ShadowPrepareBranch.Disabled,
            SessionOn = LowSunShadowsEnabled,
            Strength = LowSunShadowStrength,
            Effective = lowSunEnabled,
            RawSunY = rawSun.Y,
            ApparentSunY = apparentSunY,
            ShadowSunY = rawSun.Y,
            SunLight = sunLight,
            MoonLight = moonLight,
            ShadowQuality = shadowQuality,
            VanillaInjectionReady = vanillaInjectionReady,
            PatchedPrograms = patchedPrograms,
            AmbientFieldReady = ambientFieldReady,
            AllowAmbientHold = allowAmbientHold,
            StockAmbientDrop = stockAmbientDrop,
            FogPenalty = fogPenalty,
            ServerFogPenalty = serverFogPenalty,
            SteadyBlend = steadyWeatherBlend,
            WeatherFreeIntensity = weatherFreeSeamShadowIntensity
        };
        if (!lowSunEnabled && steadyWeatherBlend <= 0f)
            return;

        // One decision for every consumer (0.5.4-dev.56): the moon selected, or the sun under -3 deg, gives no
        // shadow sun, so the game's passes, hill shadows, cached terrain, seam fog and the horizon bake all keep
        // dev.54's raw sun together. From -3 deg the direction leads in to the 1.5 deg clamp by -2.25 deg.
        LowSunShadowMath.ShadowSunFrame sun = LowSunShadowMath.EvaluateShadowSun(
            lowSunEnabled, rawSun.X, rawSun.Y, rawSun.Z, apparentSunY, sunLight, moonLight);
        probe.SunSelected = lowSunSunSelected = sun.SunSelected;
        probe.Emergence = lowSunEmergence = sun.Emergence;
        if (sun.ShadowSunActive)
        {
            lowSunShadowSun.Set(sun.X, sun.Y, sun.Z);
            lowSunShadowSunActive = true;
            probe.ClampActive = lowSunClampSunActive = sun.ClampActive;
            probe.ShadowSunY = sun.Y;
        }

        // The swap follows the game's own live passes as well as forced ones (direction decoupled from the floor),
        // but only while our shadows are in the game's shaders: switched off, the game's passes stay untouched.
        lowSunStockDropShadow = vanillaInjectionReady && shadowQuality > 0 ? stockAmbientDrop : 0f;

        // Under 1.5 deg the game's pass may only be forced when it can cast from the clamped sun.
        if (!(rawSun.Y >= LowSunShadowMath.ShadowSunMinY) && !lowSunClampSunActive)
        {
            probe.Branch = ShadowPrepareBranch.BelowClamp;
            return;
        }

        probe.Branch = ShadowPrepareBranch.Evaluated;
        bool weatherSuppressesStock = steadyWeatherBlend > 0f && fogPenalty > serverFogPenalty
            && LodSteadyFogColour.SteadyShadowIntensity(cal.SunPosition.Y, cal.MoonPosition.Y,
                cal.MoonPhaseBrightness, fogPenalty) == 0f;
        probe.WeatherSuppressesStock = weatherSuppressesStock;

        LowSunShadowMath.FrameDecision decision = LowSunShadowMath.EvaluateFrame(
            lowSunEnabled: lowSunEnabled,
            vanillaInjectionReady: vanillaInjectionReady,
            ambientFieldReady: allowAmbientHold && ambientFieldReady,
            shadowQuality: shadowQuality,
            stockAmbientDropShadow: stockAmbientDrop,
            sunY: rawSun.Y,
            strength: LowSunShadowStrength,
            fogPenalty: fogPenalty,
            steadyWeatherBlend: steadyWeatherBlend,
            sunLightStrength: sunLight,
            moonLightStrength: moonLight,
            apparentSunY: apparentSunY,
            steadyDropShadow: weatherFreeSeamShadowIntensity,
            serverFogPenalty: serverFogPenalty,
            weatherSuppressesStock: weatherSuppressesStock);

        probe.AppliedFloor = lowSunAppliedFloor = decision.AppliedFloor;
        if (decision.ApplyAmbientHold && allowAmbientHold && ambientFieldReady)
        {
            lowSunHold.Apply(ref ambientDropShadowRef!(am!));
            probe.HoldApplied = true;
        }
    }

    /// <summary>
    /// Reports how many vanilla shadow cascades actually completed on <paramref name="currentFrame"/>:
    /// 0 when shadow maps are off or the engine skipped its shadow passes (leaving
    /// <c>shadowMapFar</c>/<c>shadowMapNear</c> frozen at an older camera position), 1 when only the
    /// far cascade completed, or 2 when quality &gt; 1 and both far and near cascades completed.
    /// Does not reject forced low-sun passes whose shader copy of <c>DropShadowIntensity</c> is 0:
    /// <c>ClientMain</c> only triggers <c>ShadowFarDone</c>/<c>ShadowNearDone</c> when the pass ran.
    /// </summary>
    internal static int VanillaShadowLiveCascades(
        int shadowQuality,
        long farDoneFrame, long nearDoneFrame, long currentFrame)
    {
        if (shadowQuality <= 0 || farDoneFrame != currentFrame)
            return 0;
        return shadowQuality > 1 && nearDoneFrame == currentFrame ? 2 : 1;
    }

    float cloudSunFade;
    float steadyWeatherBlend;
    float cloudWeatherLoss;

    /// <summary>
    /// Computes the shared vanilla/LOD seam lighting once per frame: when per-pixel cloud shadows
    /// are active inside patched vanilla world shaders, smoothly strips the camera-position
    /// "weather" ambient dimming and rain-collapsed DropShadowIntensity so sunlit valleys beside
    /// a rainstorm stay bright with full mountain/tree shadows while clouds darken per pixel.
    /// </summary>
    void UpdateSeamWeatherLighting(float serverFogPenalty)
    {
        Vec3f blended = capi.Ambient.BlendedAmbientColor;
        IClientGameCalendar cal = capi.World.Calendar;
        cloudSunFade = CloudSunFade(cal.SunPositionNormalized.Y);
        float blend = 0f;
        if (VanillaTerrainShadowsEnabled
            && vanillaShadowPatcher is { Installed: true, PatchedProgramCount: > 0 }
            && FarClouds.Enabled && cloudShadow.On && VanillaCloudProjectionReady && FarCloudShadows.Depth > 0f)
        {
            blend = cloudSunFade;
        }
        steadyWeatherBlend = blend;
        steadyWeatherActive = blend > 0f;
        float sunY = cal.SunPosition.Y;
        float moonY = cal.MoonPosition.Y;
        float moonPhase = cal.MoonPhaseBrightness;
        steadyShadowIntensity = LodSteadyFogColour.SteadyShadowIntensity(sunY, moonY, moonPhase);
        weatherFreeSeamShadowIntensity = steadyWeatherActive && serverFogPenalty > 0f
            ? LodSteadyFogColour.SteadyShadowIntensity(sunY, moonY, moonPhase, serverFogPenalty)
            : steadyShadowIntensity;
        seamAmbient.Set(
            blended.X + (weatherFreeAmbient.X - blended.X) * blend,
            blended.Y + (weatherFreeAmbient.Y - blended.Y) * blend,
            blended.Z + (weatherFreeAmbient.Z - blended.Z) * blend);
        effectiveLocalWeatherDim = localWeatherDim * (1f - blend);
        cloudWeatherLoss = steadyWeatherActive
            ? LodSteadyFogColour.RestoredWeatherCloudLoss(blended, seamAmbient)
            : 0f;
    }

    float EffectiveSeamShadowIntensity()
    {
        float dropShadow = Math.Clamp(capi.Render.ShaderUniforms.DropShadowIntensity, 0f, 1f);
        return dropShadow + (weatherFreeSeamShadowIntensity - dropShadow) * steadyWeatherBlend;
    }

    /// <summary>
    /// Shadow-map darkness intensity shared with <see cref="SeamTerrainShadow"/>: lifts the map
    /// darkness to the low-sun floor while leaving <see cref="EffectiveSeamShadowIntensity"/>
    /// untouched for daylight boost, normal floor, and water specular.
    /// </summary>
    float EffectiveMapShadowIntensity() =>
        LowSunShadowMath.EffectiveHillShadowIntensity(
            EffectiveLowSunShadowsEnabled,
            lowSunSnapshotFrame == frameCounter,
            lowSunSunSelected,
            EffectiveSeamShadowIntensity(),
            lowSunEmergence,
            lowSunAppliedFloor);

    /// <summary>
    /// Terrain shadow strength at the vanilla/LOD seam: matches the game's own shadow darkness
    /// (<see cref="GameShadowDarkness"/> times effective map shadow intensity, scaled by the dial
    /// relative to default) when vanilla shadows are on, or the dial times low-sun fade when off.
    /// Shared by both vanilla world shaders and cached LOD terrain at <c>vhSteady == 0</c>.
    /// </summary>
    internal float SeamTerrainShadow(Vec3f sun)
    {
        if (!TerrainShadowsDrawable) return 0f;
        float strength = CurrentShadowQuality() > 0
            ? GameShadowDarkness * EffectiveMapShadowIntensity()
                * TerrainShadowStrength / CloudLook.Default.TerrainShadows
            : TerrainShadowStrength * FarTerrainShadowFade(sun);
        return Math.Clamp(strength, 0f, 1f);
    }

    /// <summary>
    /// Sun fade shared by far terrain (<c>vhFarShadowFade</c>), seam fog and the quality-0 seam: the
    /// apparent-sun emergence ramp while low-sun is on and the sun selected, otherwise dev.54's exact
    /// <c>smoothstep(0.003, 0.05, sun.y)</c> on the raw sun.
    /// </summary>
    float FarTerrainShadowFade(Vec3f sun) => LowSunShadowMath.FarTerrainShadowFade(LowSunFarShadowFade(), sun.Y);

    bool SeamBandOwnsPixels => blendPipelineEnabled && readinessMaskActive && readinessMask != null
        && seamFieldActive && seamField != null && seamFieldTexture != null;

    /// <summary>
    /// Full overcast cloud shadow darkness on vanilla world geometry after accounting for how much
    /// the game's local weather ambient is still dimming the scene (<see cref="effectiveLocalWeatherDim"/>).
    /// Matches <c>vhCloudDepthHere</c> on cached LOD terrain at <c>vhSteady == 0</c>.
    /// </summary>
    internal float VanillaCloudShadowStrength()
    {
        if (!cloudShadow.On || !VanillaCloudProjectionReady || FarCloudShadows.Depth <= 0f) return 0f;
        float remaining = LodSteadyFogColour.RemainingCloudDepth(FarCloudShadows.Depth, effectiveLocalWeatherDim);
        return remaining;
    }

    /// <summary>
    /// Use the actual sun for both weather restoration and cloud shade. Share the low-sun
    /// emergence endpoints even when the Low-Sun Shadows dial is off.
    /// </summary>
    internal static float CloudSunFade(float sunY) => LowSunShadowMath.EmergenceRamp(sunY);

    static void ClearVanillaWorldEnableUniforms(ShaderProgramBase program)
    {
        SetUniform(program, "vhVanillaShadowsOn", 0);
        SetUniform(program, "vhSteadyWeatherOn", 0);
        SetUniform(program, "vhVanillaLiveCascades", 0);
        SetUniform(program, "vhLowSunFloor", 0f);
        SetUniform(program, "vhLowSunHorizon", 0);
        SetUniform(program, "vhLowSun3d", 0);
        SetUniform(program, "vhGroundFlashCount", 0);
    }

    internal static void BindVanillaWorldWithRollback<TState>(
        TState state,
        Action<TState> clearEnables,
        Action<TState> bindShadows,
        Action<TState> bindLightning)
    {
        try
        {
            bindShadows(state);
            bindLightning(state);
        }
        catch
        {
            try { clearEnables(state); }
            catch { }
            throw;
        }
    }

    void BindVanillaWorldShadows(ShaderProgramBase program)
    {
        // Bind lightning last so bolt shadows keep their own texture bindings.
        BindVanillaWorldWithRollback(
            (Self: this, Program: program),
            static s => s.Self.RollbackVanillaWorldShadows(s.Program),
            static s => s.Self.BindVanillaShadowUniforms(s.Program),
            static s => s.Self.ApplyGroundLightning(s.Program, vanilla: true));
    }

    void RollbackVanillaWorldShadows(ShaderProgramBase program)
    {
        try { ClearVanillaWorldEnableUniforms(program); }
        finally
        {
            ShadowProgramPass pass = GetShadowProgramPass(program.PassName);
            if (CaptureShadowBind(pass))
            {
                ref var probe = ref shadowProbe.Bind;
                probe.Outcome = ShadowBindOutcome.RolledBack;
                probe.VanillaShadowsOn = false;
                probe.LowSun3d = false;
                probe.BoundLowSunFloor = 0f;
                probe.LiveCascades = 0;
            }
        }
    }

    void BindVanillaShadowUniforms(ShaderProgramBase program)
    {
        ShadowProgramPass pass = GetShadowProgramPass(program.PassName);
        LowSunShadowProbe.BindState ignored = default;
        ref var probe = ref (CaptureShadowBind(pass) ? ref shadowProbe.Bind : ref ignored);
        probe = new LowSunShadowProbe.BindState
        {
            Frame = frameCounter,
            Pass = pass,
            ProgramId = program.ProgramId,
            FarDoneFrame = vanillaShadowFarDoneFrame,
            NearDoneFrame = vanillaShadowNearDoneFrame
        };

        // Fail-open up front and on any exception: clear every enable flag before fallible bind
        // work (and roll all of them back if either shadow or lightning binding throws) so dropping
        // this program from the active set can never leave sticky uniforms from an earlier bind.
        ClearVanillaWorldEnableUniforms(program);

        // Always assign dedicated sampler units so our sampler2D uniforms never default to unit 0
        // and collide with sampler2DShadow (shadowMapFar) even when disabled.
        AssignSamplerUnit(program, "vhShadowHeights");
        AssignSamplerUnit(program, "vhFineShadowHeights");
        AssignSamplerUnit(program, "vhCloudShadowBounds");
        AssignSamplerUnit(program, "vhCloudShadowProjection");
        AssignSamplerUnit(program, "vhLodShadowMap");
        AssignHorizonSamplerUnit(program);

        if (!VanillaTerrainShadowsEnabled)
        {
            probe.Outcome = ShadowBindOutcome.Off;
            vanillaShadowOffReason = "switched off";
            return;
        }
        if (capi.World?.Player?.Entity == null)
        {
            probe.Outcome = ShadowBindOutcome.NoPlayer;
            return;
        }

        var uniforms = capi.Render.ShaderUniforms;
        int shadowQuality = CurrentShadowQuality();
        int liveCascades = VanillaShadowLiveCascades(
            shadowQuality, vanillaShadowFarDoneFrame, vanillaShadowNearDoneFrame, frameCounter);
        int requiredCascades = shadowQuality > 1 ? 2 : 1;
        probe.LiveCascades = liveCascades;
        probe.RequiredCascades = requiredCascades;
        probe.ShaderDropShadow = uniforms.DropShadowIntensity;
        probe.ShadowRangeFar = uniforms.ShadowRangeFar;
        bool hasVanillaMatrix = uniforms.ToShadowMapSpaceMatrixFar is { Length: 16 };
        probe.HasVanillaMatrix = hasVanillaMatrix;

        // Bind low-sun map darkness and live-cascade proof BEFORE the preparedFrameReady, dial, and
        // fallbackTex early returns so low-sun shadows still apply on fresh worlds (empty LOD draw
        // list) and with Terrain/Cloud dials at zero, while rejecting frozen uncompleted shadow maps.
        bool lowSunSnapshotCurrent = EffectiveLowSunShadowsEnabled && lowSunSnapshotFrame == frameCounter;
        bool lowSun3d = lowSunSnapshotCurrent && lowSunSunSelected && lowSunShadowSunActive && lowSunEmergence > 0f;
        if (lowSunSnapshotCurrent && shadowQuality > 0)
        {
            SetUniform(program, "vhVanillaLiveCascades", liveCascades);
            float shaderLowSunFloor = LowSunShadowMath.ComputeShaderLowSunFloor(
                lowSunEnabled: true,
                appliedFloor: lowSunAppliedFloor,
                liveCascades: liveCascades,
                requiredCascades: requiredCascades);
            SetUniform(program, "vhLowSunFloor", shaderLowSunFloor);
            probe.BoundLowSunFloor = shaderLowSunFloor;
        }

        if (!preparedFrameReady)
        {
            probe.Outcome = ShadowBindOutcome.FloorOnlyUnprepared;
            return;
        }

        // Clouds keep the real sun; hill shadows take the clamped shadow sun while the clamp is active
        // (sun selected, under 1.5 deg), matching the horizon map and the game's swapped shadow passes.
        vanillaShadowSun.Set(capi.World.Calendar.SunPositionNormalized);
        Vec3f shadowSun = lowSunSnapshotCurrent && lowSunClampSunActive && lowSunShadowSunActive
            ? lowSunShadowSun : vanillaShadowSun;
        float direct = SeamTerrainShadow(shadowSun);
        bool weatherLighting = steadyWeatherActive && VanillaCloudProjectionReady;
        // Only apply seam fade when the band owns pixels (bandWeight == 1 at the LOD edge).
        float cloudKeep = SeamBandOwnsPixels ? 1f - Math.Clamp(FarCloudShadows.SeamFade, 0f, 1f) : 1f;
        float cloudMixScale = weatherLighting ? steadyWeatherBlend * cloudKeep : 0f;
        bool cloudFade = cloudMixScale > 0f;
        float cloudStrength = cloudFade ? VanillaCloudShadowStrength() : 0f;
        bool terrainOn = direct > 0f && TerrainShadowsDrawable;
        bool active = terrainOn || cloudFade || weatherLighting;

        if (!active && !ShadowSplitDebug)
        {
            probe.Outcome = ShadowBindOutcome.FloorOnlyInactive;
            vanillaShadowOffReason = !TerrainShadowsDrawable && !cloudShadow.On
                ? "terrain and cloud shadows are off"
                : "the sun is down or hidden";
            return;
        }

        int fallbackTex = shadowHeights.TextureId != 0 ? shadowHeights.TextureId
            : cloudShadowProjectionTexture != 0 ? cloudShadowProjectionTexture : 0;
        if (fallbackTex == 0)
        {
            probe.Outcome = ShadowBindOutcome.FloorOnlyNoFallback;
            return;
        }

        if (weatherLighting)
        {
            SetUniform(program, "vhSeamAmbient", seamAmbient);
            SetUniform(program, "vhSeamShadowIntensity", EffectiveSeamShadowIntensity());
        }
        SetUniform(program, "vhCameraY", (float)camPos.Y);
        SetUniform(program, "vhSunPos", shadowSun);
        float directShadow = terrainOn ? direct : 0f;
        SetUniform(program, "vhDirectShadow", directShadow);
        probe.DirectShadow = directShadow;
        SetUniform(program, "vhShadowContrast", Math.Clamp(ShadowFaceContrast, 0f, 1f));
        SetUniform(program, "vhShadowSplitDebug", ShadowSplitDebug ? 1 : 0);
        bool lowSunHorizon = lowSunSnapshotCurrent && lowSunSunSelected && SmallShadowsDrawable
            && shadowSun.Y < LowSunShadowMath.HorizonBlendMaxSunY;
        SetUniform(program, "vhLowSunHorizon", lowSunHorizon ? 1 : 0);
        SetUniform(program, "vhLowSun3d", lowSun3d ? 1 : 0);
        probe.LowSun3d = lowSun3d;

        // Cloud shadow projection (shared with cached LOD terrain).
        SetUniform(program, "vhCloudFadeOn", cloudFade ? 1 : 0);
        SetUniform(program, "vhCloudShadowStrength", cloudStrength);
        SetUniform(program, "vhCloudMixScale", cloudMixScale);
        SetUniform(program, "vhCloudWeatherLoss", cloudWeatherLoss * cloudKeep);
        bool currentProj = cloudShadowProjectionFrame == frameCounter;
        bool bounds = cloudFade && projectedCloudBounds && weatherBoundsTexture != 0;
        SetUniform(program, "vhCloudShadowBoundsReady", bounds ? 1 : 0);
        SetUniform(program, "vhCloudProjection", projectedCloudSlopeX, projectedCloudSlopeZ,
            cloudFade ? 2f / cloudShadowProjectionSize : 0f, (float)CloudShadowProjectionPadding);
        SetUniform(program, "vhCloudOrigin",
            currentProj ? projectedCloudOriginX : cloudShadow.OriginX,
            currentProj ? projectedCloudOriginZ : cloudShadow.OriginZ);
        SetUniform(program, "vhCloudLevel", currentProj ? projectedCloudLevel : cloudShadow.CloudLevel);
        SetUniform(program, "vhCloudTileSize", Math.Max(1f, currentProj ? projectedCloudTileSize : cloudShadow.TileSize));

        // Terrain height maps (coarse hills + fine outer shadows outside vanilla's shadow range).
        LodShadowHeightField.Shape coarse = LodShadowHeightField.Coarse;
        SetUniform(program, "vhShadowWrap", (float)RainWrap(camPos.X, coarse.SpanBlocks),
            (float)RainWrap(camPos.Z, coarse.SpanBlocks));
        SetUniform(program, "vhShadowSpan", (float)coarse.SpanBlocks);
        SetUniform(program, "vhShadowReach", coarse.ReachBlocks);

        bool small = terrainOn && SmallShadowsDrawable;
        bool map3d = terrainOn && LodShadowMapReady;
        bool horizon = terrainOn && HorizonShadowMapReady;
        SetUniform(program, "vhSmallShadowShare", (map3d || small) ? SmallShadowShare : 0f);
        LodShadowHeightField.Shape fine = LodShadowHeightField.Fine;
        SetUniform(program, "vhFineShadowWrap", (float)RainWrap(camPos.X, fine.SpanBlocks),
            (float)RainWrap(camPos.Z, fine.SpanBlocks));
        SetUniform(program, "vhFineShadowSpan", (float)fine.SpanBlocks);
        SetUniform(program, "vhFineShadowReach", fine.ReachBlocks);
        SetUniform(program, "vhLodShadowMapReady", map3d ? 1 : 0);
        SetUniform(program, "vhHorizonShadowReady", horizon ? 1 : 0);
        HorizonSunDiscUniforms(out float discAlpha, out float discRadius);
        SetUniform(program, "vhSunDiscParams", discAlpha, discRadius);
        probe.Lod3dReady = map3d;
        probe.HorizonReady = horizon;
        probe.DiscAlphaDeg = discAlpha * (180f / MathF.PI);
        probe.DiscRadiusDeg = discRadius * (180f / MathF.PI);
        if (map3d)
        {
            SetUniformMatrix(program, "vhLodShadowMatrix", lodShadowSampleMatrix);
            SetUniform(program, "vhLodShadowOffset",
                (float)(camPos.X - lodShadowCenter.X),
                (float)(camPos.Y - lodShadowCenter.Y),
                (float)(camPos.Z - lodShadowCenter.Z));
            SetUniform(program, "vhLodShadowFade", LodShadowMapMath.FadeStartBlocks, LodShadowMapMath.FadeEndBlocks);
        }

        // Near-caster edge preservation: casters well inside vanilla's drawn chunks and far shadow box
        // keep vanilla's crisp voxel shadow edge; distant hills cast all the way to the player.
        // When the engine skipped its shadow passes (missing cascade completion), never sample the
        // frozen depth buffers and lift cast reach so our live 3D map and fallback paths take over.
        SetUniform(program, "vhVanillaLiveCascades", liveCascades);
        bool hasVanillaShadowMap = shadowQuality > 0
            && liveCascades >= requiredCascades
            && hasVanillaMatrix;
        float farRange = uniforms.ShadowRangeFar > 0f ? uniforms.ShadowRangeFar * 0.85f : float.MaxValue;
        float castReach = hasVanillaShadowMap
            ? Math.Max(0f, Math.Min(ApprovedViewDistance() - 48f, farRange))
            : 0f;
        SetUniform(program, "vhVanillaCastReach", castReach);
        probe.CastReach = castReach;
        if (hasVanillaShadowMap)
            SetUniformMatrix(program, "vhVanillaShadowMatrix", uniforms.ToShadowMapSpaceMatrixFar);

        int prevActive = GL.GetInteger(GetPName.ActiveTexture);
        try
        {
            BindSampler2D(program, "vhShadowHeights", terrainOn || vanillaBoltShadows ? shadowHeights.TextureId : fallbackTex);
            BindSampler2D(program, "vhFineShadowHeights", small ? fineShadowHeights.TextureId : fallbackTex);
            BindSampler2D(program, "vhCloudShadowBounds", bounds ? weatherBoundsTexture : fallbackTex);
            BindSampler2D(program, "vhCloudShadowProjection", cloudFade ? cloudShadowProjectionTexture : fallbackTex);
            int depthTex = SafeLodShadowDepthTextureId();
            if (depthTex != 0) BindSampler2D(program, "vhLodShadowMap", depthTex);
            // A sampler2DArray since 0.5.4-dev.57: never a 2D texture, even as the not-ready fallback.
            BindHorizonSamplerArray(program, horizon);
        }
        finally
        {
            GL.ActiveTexture((TextureUnit)prevActive);
        }

        // Enable injected shadows only after every uniform, matrix and sampler bound cleanly.
        SetUniform(program, "vhSteadyWeatherOn", weatherLighting ? 1 : 0);
        SetUniform(program, "vhVanillaShadowsOn", 1);
        probe.VanillaShadowsOn = true;
        probe.Outcome = ShadowBindOutcome.BoundFull;
        vanillaShadowOffReason = null;
    }

    /// <summary>
    /// Points the hidden <c>sampler2DArray vhHorizonShadowMap</c> at its reserved unit (15) by location; the engine's
    /// scanner never lists it, so <see cref="AssignSamplerUnit"/> cannot.
    /// </summary>
    bool AssignHorizonSamplerUnit(ShaderProgramBase program, out int unit)
    {
        if (!program.textureLocations.TryGetValue("vhHorizonShadowMap", out unit)) return false;
        int loc = HorizonArraySamplerLocation(program);
        if (loc < 0) return false;
        GL.Uniform1(loc, unit);
        return true;
    }

    void AssignHorizonSamplerUnit(ShaderProgramBase program) => AssignHorizonSamplerUnit(program, out _);

    void BindHorizonSamplerArray(ShaderProgramBase program, bool ready)
    {
        if (AssignHorizonSamplerUnit(program, out int unit))
            BindHorizonShadowArray(unit, ready);
    }

    static void AssignSamplerUnit(ShaderProgramBase program, string name)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0
            && program.textureLocations.TryGetValue(name, out int unit))
            GL.Uniform1(loc, unit);
    }

    static void BindSampler2D(ShaderProgramBase program, string name, int textureId)
    {
        if (!program.uniformLocations.TryGetValue(name, out int loc) || loc < 0) return;
        if (!program.textureLocations.TryGetValue(name, out int unit)) return;
        GL.Uniform1(loc, unit);
        GL.ActiveTexture(TextureUnit.Texture0 + unit);
        GL.BindTexture(TextureTarget.Texture2D, textureId);
        // Clear any leftover sampler object from earlier stages (G363) without touching TextureWrapT.
        GL.BindSampler(unit, 0);
    }

    static void SetUniform(ShaderProgramBase program, string name, int value)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform1(loc, value);
    }

    static void SetUniform(ShaderProgramBase program, string name, float value)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform1(loc, value);
    }

    static void SetUniform(ShaderProgramBase program, string name, float x, float y)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform2(loc, x, y);
    }

    static void SetUniform(ShaderProgramBase program, string name, float x, float y, float z)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform3(loc, x, y, z);
    }

    static void SetUniform(ShaderProgramBase program, string name, Vec3f value)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform3(loc, value.X, value.Y, value.Z);
    }

    static void SetUniform(ShaderProgramBase program, string name, float x, float y, float z, float w)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform4(loc, x, y, z, w);
    }

    static void SetUniformMatrix(ShaderProgramBase program, string name, float[] matrix)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.UniformMatrix4(loc, 1, false, matrix);
    }
}
