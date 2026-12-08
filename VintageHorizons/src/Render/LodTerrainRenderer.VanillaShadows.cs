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
    long vanillaShadowFarDoneFrame = -1;
    long vanillaShadowNearDoneFrame = -1;
    long lowSunSnapshotFrame = -1;
    float lowSunAppliedFloor;
    LowSunAmbientHoldState lowSunHold;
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
            if (!value) RestoreLowSunAmbientHold();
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
            if (!value) RestoreLowSunAmbientHold();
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
        lowSunHold.ResetWithoutWrite();
        vanillaShadowPatcher = new VanillaShadowShaderPatcher();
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
            RestoreLowSunAmbientHold, LowSunBeforeRestoreOrder);
        shadowFarDoneWitness = new ShadowPassWitnessRenderer(
            OnShadowFarDoneWitness, ShadowDoneWitnessOrder);
        shadowNearDoneWitness = new ShadowPassWitnessRenderer(
            OnShadowNearDoneWitness, ShadowDoneWitnessOrder);
        capi.Event.RegisterRenderer(lowSunBeforeRestore, EnumRenderStage.Before,
            "dodenslandscapes-lowsun-restore");
        capi.Event.RegisterRenderer(shadowFarDoneWitness, EnumRenderStage.ShadowFarDone,
            "dodenslandscapes-shadowfar-witness");
        capi.Event.RegisterRenderer(shadowNearDoneWitness, EnumRenderStage.ShadowNearDone,
            "dodenslandscapes-shadownear-witness");
    }

    void UnregisterVanillaShadowStage()
    {
        RestoreLowSunAmbientHold();
        if (lowSunBeforeRestore != null)
            capi.Event.UnregisterRenderer(lowSunBeforeRestore, EnumRenderStage.Before);
        if (shadowFarDoneWitness != null)
            capi.Event.UnregisterRenderer(shadowFarDoneWitness, EnumRenderStage.ShadowFarDone);
        if (shadowNearDoneWitness != null)
            capi.Event.UnregisterRenderer(shadowNearDoneWitness, EnumRenderStage.ShadowNearDone);
        lowSunBeforeRestore = null;
        shadowFarDoneWitness = null;
        shadowNearDoneWitness = null;
        vanillaShadowFarDoneFrame = -1;
        vanillaShadowNearDoneFrame = -1;
        lowSunSnapshotFrame = -1;
        lowSunAppliedFloor = 0f;
        DisposeLodShadowMap();
        DisposeHorizonShadowMap();
        vanillaShadowPatcher?.Dispose();
        vanillaShadowPatcher = null;
    }

    int CurrentShadowQuality() =>
        capi.Ambient is AmbientManager am ? am.ShadowQuality : ClientSettings.ShadowMapQuality;

    void OnShadowFarDoneWitness()
    {
        vanillaShadowFarDoneFrame = frameCounter;
        // ClientMain branches on AmbientManager.ShadowQuality > 1 immediately after ShadowFarDone.
        // Only restore here at quality 1; at quality 2..4, ShadowNear still reads DropShadowIntensity.
        if (lowSunHold.IsActive && ambientDropShadowRef != null && capi.Ambient is AmbientManager am)
            lowSunHold.OnShadowFarDone(ref ambientDropShadowRef(am), CurrentShadowQuality());
    }

    void OnShadowNearDoneWitness()
    {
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

    /// <summary>
    /// Clears per-frame low-sun snapshot and cascade stamps on early-exit frames (such as
    /// <c>FrameWidth == 0</c> before <c>frameCounter++</c>) so prior-frame stamps can never look current.
    /// </summary>
    void InvalidateLowSunShadowFrame()
    {
        RestoreLowSunAmbientHold();
        lowSunSnapshotFrame = -1;
        lowSunAppliedFloor = 0f;
        vanillaShadowFarDoneFrame = -1;
        vanillaShadowNearDoneFrame = -1;
    }

    /// <summary>
    /// Runs once per non-minimized frame in Before (order 0.994, strictly after
    /// SystemRenderShadowMap.OnRenderBefore at 0.0 and right after <c>frameCounter++</c>).
    /// Snapshots the low-sun floor independent of LOD draw-list emptiness and, when stock shadow
    /// passes would skip in the low-sun window, applies an ambient-only 0.02 hold that is restored
    /// immediately after the last required shadow cascade finishes.
    /// </summary>
    void PrepareLowSunShadowFrame(bool allowAmbientHold)
    {
        RestoreLowSunAmbientHold();
        lowSunSnapshotFrame = frameCounter;
        lowSunAppliedFloor = 0f;

        if (!EffectiveLowSunShadowsEnabled)
            return;

        AmbientManager? am = capi.Ambient as AmbientManager;
        int shadowQuality = am != null ? am.ShadowQuality : ClientSettings.ShadowMapQuality;
        bool vanillaInjectionReady = VanillaTerrainShadowsEnabled
            && vanillaShadowPatcher is { Installed: true, PatchedProgramCount: > 0 };
        bool ambientFieldReady = am != null && ambientDropShadowRef != null;
        float stockAmbientDrop = ambientFieldReady
            ? ambientDropShadowRef!(am!)
            : capi.Render.ShaderUniforms.DropShadowIntensity;

        AmbientModifier? weatherMod = null;
        AmbientModifier? serverMod = null;
        var modifiers = capi.Ambient?.CurrentModifiers;
        if (modifiers != null)
        {
            modifiers.TryGetValue("weather", out weatherMod);
            modifiers.TryGetValue("serverambient", out serverMod);
        }
        float fogPenalty = LowSunShadowMath.VanillaFogPenalty(weatherMod, serverMod);

        IClientGameCalendar cal = capi.World.Calendar;
        LowSunShadowMath.FrameDecision decision = LowSunShadowMath.EvaluateFrame(
            lowSunEnabled: true,
            vanillaInjectionReady: vanillaInjectionReady,
            ambientFieldReady: allowAmbientHold && ambientFieldReady,
            shadowQuality: shadowQuality,
            stockAmbientDropShadow: stockAmbientDrop,
            sunY: cal.SunPositionNormalized.Y,
            strength: LowSunShadowStrength,
            fogPenalty: fogPenalty,
            steadyWeatherBlend: steadyWeatherBlend,
            sunLightStrength: cal.SunLightStrength,
            moonLightStrength: cal.MoonLightStrength);

        lowSunAppliedFloor = decision.AppliedFloor;
        if (decision.ApplyAmbientHold && allowAmbientHold && ambientFieldReady)
            lowSunHold.Apply(ref ambientDropShadowRef!(am!));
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

    float steadyWeatherBlend;

    /// <summary>
    /// Computes the shared vanilla/LOD seam lighting once per frame: when per-pixel cloud shadows
    /// are active inside patched vanilla world shaders, smoothly strips the camera-position
    /// "weather" ambient dimming and rain-collapsed DropShadowIntensity so sunlit valleys beside
    /// a rainstorm stay bright with full mountain/tree shadows while clouds darken per pixel.
    /// </summary>
    void UpdateSeamWeatherLighting()
    {
        Vec3f blended = capi.Ambient.BlendedAmbientColor;
        vanillaShadowSun.Set(capi.World.Calendar.SunPositionNormalized);
        float blend = 0f;
        if (VanillaTerrainShadowsEnabled
            && vanillaShadowPatcher is { Installed: true, PatchedProgramCount: > 0 }
            && cloudShadow.On && VanillaCloudProjectionReady && FarCloudShadows.Depth > 0f)
        {
            blend = CloudSunFade(vanillaShadowSun);
        }
        steadyWeatherBlend = blend;
        steadyWeatherActive = blend > 0f;
        seamAmbient.Set(
            blended.X + (weatherFreeAmbient.X - blended.X) * blend,
            blended.Y + (weatherFreeAmbient.Y - blended.Y) * blend,
            blended.Z + (weatherFreeAmbient.Z - blended.Z) * blend);
        effectiveLocalWeatherDim = localWeatherDim * (1f - blend);
        seamShadowIntensity = EffectiveSeamShadowIntensity();
    }

    float EffectiveSeamShadowIntensity()
    {
        float dropShadow = Math.Clamp(capi.Render.ShaderUniforms.DropShadowIntensity, 0f, 1f);
        return dropShadow + (steadyShadowIntensity - dropShadow) * steadyWeatherBlend;
    }

    /// <summary>
    /// Shadow-map darkness intensity shared with <see cref="SeamTerrainShadow"/>: lifts the map
    /// darkness to the low-sun floor while leaving <see cref="EffectiveSeamShadowIntensity"/>
    /// untouched for daylight boost, normal floor, and water specular.
    /// </summary>
    float EffectiveMapShadowIntensity()
    {
        float baseIntensity = EffectiveSeamShadowIntensity();
        if (!EffectiveLowSunShadowsEnabled || lowSunSnapshotFrame != frameCounter)
            return baseIntensity;
        return Math.Max(baseIntensity, lowSunAppliedFloor);
    }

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
            : TerrainShadowStrength * SmoothStep(LowSunShadowMath.RampMinSunY,
                LowSunShadowMath.FarTerrainRampTop(EffectiveLowSunShadowsEnabled), sun.Y);
        return Math.Clamp(strength, 0f, 1f);
    }

    bool SeamBandOwnsPixels => blendPipelineEnabled && readinessMaskActive && readinessMask != null
        && seamFieldActive && seamField != null && seamFieldTexture != null;

    /// <summary>
    /// Full overcast cloud shadow darkness on vanilla world geometry after accounting for how much
    /// the game's local weather ambient is still dimming the scene (<see cref="effectiveLocalWeatherDim"/>).
    /// Matches <c>vhCloudDepthHere</c> on cached LOD terrain at <c>vhSteady == 0</c>; sun height and
    /// <see cref="FarCloudShadows.SeamFade"/> travel separately in <see cref="VanillaCloudMixScale"/>
    /// so partial cloud cover and seam fade interpolate cleanly between clear-sky and overcast caps.
    /// </summary>
    internal float VanillaCloudShadowStrength()
    {
        if (!cloudShadow.On || !VanillaCloudProjectionReady || FarCloudShadows.Depth <= 0f) return 0f;
        float remaining = LodSteadyFogColour.RemainingCloudDepth(FarCloudShadows.Depth, effectiveLocalWeatherDim);
        return Math.Clamp(remaining, 0f, 1f);
    }

    /// <summary>
    /// Shared sun-elevation and daylight ramp for cloud shadow blending and steady-weather
    /// restoration, keeping both ramps locked together at dawn and dusk.
    /// </summary>
    internal float CloudSunFade(Vec3f sun) =>
        SmoothStep(0f, 0.15f, sun.Y)
        * SmoothStep(0.15f, 0.5f, Math.Max(0f, capi.World.Calendar.DayLightStrength));

    /// <summary>
    /// Cloud blend weight scale on vanilla world geometry (sun height times seam keep). Applies
    /// <see cref="FarCloudShadows.SeamFade"/> only when the seam band actually owns pixels
    /// (<c>bandWeight == 1</c> at the edge on LOD); when the seam band is off, keeps full blend on both sides.
    /// </summary>
    internal float VanillaCloudMixScale(Vec3f sun)
    {
        if (!cloudShadow.On || !VanillaCloudProjectionReady || FarCloudShadows.Depth <= 0f) return 0f;
        float sunFade = CloudSunFade(sun);
        if (sunFade <= 0f) return 0f;
        float seamKeep = SeamBandOwnsPixels ? 1f - Math.Clamp(FarCloudShadows.SeamFade, 0f, 1f) : 1f;
        return Math.Clamp(sunFade * seamKeep, 0f, 1f);
    }

    static float SmoothStep(float from, float to, float x)
    {
        float t = Math.Clamp((x - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    static void ClearVanillaWorldEnableUniforms(ShaderProgramBase program)
    {
        SetUniform(program, "vhVanillaShadowsOn", 0);
        SetUniform(program, "vhSteadyWeatherOn", 0);
        SetUniform(program, "vhVanillaLiveCascades", 0);
        SetUniform(program, "vhLowSunFloor", 0f);
        SetUniform(program, "vhLowSunHorizon", 0);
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
        AssignSamplerUnit(program, "vhHorizonShadowMap");

        // Bind shadows first (may return early at night or when shadows are off), then bind
        // distant lightning's ground glow LAST so bolt shadows can never be overwritten by a
        // daytime fallbackTex bind, rolling back all enable flags if either stage throws.
        BindVanillaWorldWithRollback(
            (Self: this, Program: program),
            static s => ClearVanillaWorldEnableUniforms(s.Program),
            static s => s.Self.BindVanillaShadowUniforms(s.Program),
            static s => s.Self.ApplyGroundLightning(s.Program, vanilla: true));
    }

    void BindVanillaShadowUniforms(ShaderProgramBase program)
    {
        if (!VanillaTerrainShadowsEnabled)
        {
            vanillaShadowOffReason = "switched off";
            return;
        }
        if (capi.World?.Player?.Entity == null)
            return;

        var uniforms = capi.Render.ShaderUniforms;
        int shadowQuality = CurrentShadowQuality();
        int liveCascades = VanillaShadowLiveCascades(
            shadowQuality, vanillaShadowFarDoneFrame, vanillaShadowNearDoneFrame, frameCounter);
        int requiredCascades = shadowQuality > 1 ? 2 : 1;

        // Bind low-sun map darkness and live-cascade proof BEFORE the preparedFrameReady, dial, and
        // fallbackTex early returns so low-sun shadows still apply on fresh worlds (empty LOD draw
        // list) and with Terrain/Cloud dials at zero, while rejecting frozen uncompleted shadow maps.
        bool lowSunSnapshotCurrent = EffectiveLowSunShadowsEnabled && lowSunSnapshotFrame == frameCounter;
        if (lowSunSnapshotCurrent && shadowQuality > 0)
        {
            SetUniform(program, "vhVanillaLiveCascades", liveCascades);
            float shaderLowSunFloor = LowSunShadowMath.ComputeShaderLowSunFloor(
                lowSunEnabled: true,
                appliedFloor: lowSunAppliedFloor,
                liveCascades: liveCascades,
                requiredCascades: requiredCascades);
            SetUniform(program, "vhLowSunFloor", shaderLowSunFloor);
        }

        if (!preparedFrameReady)
            return;

        vanillaShadowSun.Set(capi.World.Calendar.SunPositionNormalized);
        float direct = SeamTerrainShadow(vanillaShadowSun);
        float cloudMixScale = VanillaCloudMixScale(vanillaShadowSun);
        bool cloudFade = cloudMixScale > 0f;
        float cloudStrength = cloudFade ? VanillaCloudShadowStrength() : 0f;
        bool terrainOn = direct > 0f && TerrainShadowsDrawable;
        bool active = terrainOn || cloudFade || steadyWeatherActive;

        if (!active && !ShadowSplitDebug)
        {
            vanillaShadowOffReason = !TerrainShadowsDrawable && !cloudShadow.On
                ? "terrain and cloud shadows are off"
                : "the sun is down or hidden";
            return;
        }

        int fallbackTex = shadowHeights.TextureId != 0 ? shadowHeights.TextureId
            : cloudShadowProjectionTexture != 0 ? cloudShadowProjectionTexture : 0;
        if (fallbackTex == 0)
            return;

        if (steadyWeatherActive)
        {
            SetUniform(program, "vhSeamAmbient", seamAmbient);
            SetUniform(program, "vhSeamShadowIntensity", EffectiveSeamShadowIntensity());
        }
        SetUniform(program, "vhCameraY", (float)camPos.Y);
        SetUniform(program, "vhSunPos", vanillaShadowSun);
        SetUniform(program, "vhDirectShadow", terrainOn ? direct : 0f);
        SetUniform(program, "vhShadowContrast", Math.Clamp(ShadowFaceContrast, 0f, 1f));
        SetUniform(program, "vhShadowSplitDebug", ShadowSplitDebug ? 1 : 0);
        bool lowSunHorizon = lowSunSnapshotCurrent && SmallShadowsDrawable
            && HorizonShadowMapReady && vanillaShadowSun.Y < LowSunShadowMath.HorizonBlendMaxSunY;
        SetUniform(program, "vhLowSunHorizon", lowSunHorizon ? 1 : 0);

        // Cloud shadow projection (shared with cached LOD terrain).
        SetUniform(program, "vhCloudFadeOn", cloudFade ? 1 : 0);
        SetUniform(program, "vhCloudShadowStrength", cloudStrength);
        SetUniform(program, "vhCloudMixScale", cloudMixScale);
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
            && uniforms.ToShadowMapSpaceMatrixFar is { Length: 16 };
        float farRange = uniforms.ShadowRangeFar > 0f ? uniforms.ShadowRangeFar * 0.85f : float.MaxValue;
        float castReach = hasVanillaShadowMap
            ? Math.Max(0f, Math.Min(ApprovedViewDistance() - 48f, farRange))
            : 0f;
        SetUniform(program, "vhVanillaCastReach", castReach);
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
            BindSampler2D(program, "vhHorizonShadowMap", horizon ? horizonShadowTexture : fallbackTex);
        }
        finally
        {
            GL.ActiveTexture((TextureUnit)prevActive);
        }

        // Enable injected shadows only after every uniform, matrix and sampler bound cleanly.
        SetUniform(program, "vhSteadyWeatherOn", steadyWeatherActive ? 1 : 0);
        SetUniform(program, "vhVanillaShadowsOn", 1);
        vanillaShadowOffReason = null;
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
