using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VintageHorizons.Render;

/// <summary>
/// Pure math, eligibility rules, and pass-scoped ambient-hold state machine for keeping drop
/// shadows visible near sunrise and sunset (0.5.4-dev.55, 3-AI converged design; dev.56 gentler
/// -2.25..+1.5 deg emergence on the apparent sun and a 1.5 deg shadow-sun clamp). Kept free of
/// OpenGL and engine-singleton state so unit checks can exercise the curve, fog penalty,
/// dawn/dusk continuity, hold and calendar-swap lifecycles, and cascade-validity contract directly.
/// </summary>
internal static class LowSunShadowMath
{
    /// <summary>Provisional Developer dial default: 0.80 = 40% shadow darkening (noon is 50%).</summary>
    internal const float DefaultStrength = 0.80f;

    /// <summary>Legacy (dev.54) horizon cutoff (~0.17 deg) for far terrain, seam fog and the horizon map.</summary>
    internal const float RampMinSunY = 0.003f;

    /// <summary>Legacy (dev.54) far-terrain and seam-fog horizon ramp top (~2.87 deg).</summary>
    internal const float LegacyRampMaxSunY = 0.05f;

    /// <summary>Emergence ramp start: -sin(2.25 deg), so shadows begin to fade in before the sun's disc clears the horizon.</summary>
    internal const float EmergenceStartSunY = -0.03925982f;

    /// <summary>
    /// Start of the direction-only lead-in: -sin(3 deg). From here to <see cref="EmergenceStartSunY"/> the
    /// shadow-casting sun eases from the live sun's height up to <see cref="ShadowSunMinY"/>, so shadows the
    /// game already draws (its intensity carries a moon term) turn smoothly instead of jumping about 3.5 deg.
    /// Adds no darkness: the floor, forced passes and far fades still start at -2.25 deg.
    /// </summary>
    internal const float DirectionLeadInStartSunY = -0.05233596f;

    /// <summary>
    /// Emergence ramp top and the lowest elevation any shadow is cast from: sin(1.5 deg). Below it the
    /// shadow-casting sun keeps the live azimuth but is held at this height (0.5.4-dev.56).
    /// </summary>
    internal const float ShadowSunMinY = 0.02617695f;

    /// <summary>3D map admission floor with room for rounding when normalizing the clamped sun.</summary>
    internal const float Lod3dMinSunY = ShadowSunMinY - 1e-4f;

    /// <summary>
    /// <c>SystemRenderSunMoon.prepareSunMat</c> draws the sun at <c>SunPosition.Y - (Pos.Y - SeaLevel) / 10000</c>
    /// with <c>SunPosition = SunPositionNormalized * 50</c>, so in normalized units the dip is
    /// <c>(Pos.Y - SeaLevel) / 500000</c>.
    /// </summary>
    internal const float ApparentDipDivisor = 500000f;

    /// <summary>Finite-safety clamp on the apparent dip (far beyond any reachable height).</summary>
    internal const float ApparentDipLimit = 0.05f;

    /// <summary>Forced ambient-hold fade start: sin(2.75 deg), where vanilla's clear-sky curve turns on.</summary>
    internal const float HoldFadeStartSunY = 0.04797813f;

    /// <summary>Forced ambient-hold fade end: sin(5 deg), preventing daytime rain/fog from waking shadow passes.</summary>
    internal const float HoldFadeEndSunY = 0.08715574f;

    /// <summary>Upper sun-Y edge of the 3D LOD shadow map fade band (matches smoothstep(0.03, 0.08, sun.y)).</summary>
    internal const float HorizonBlendMaxSunY = 0.08f;

    /// <summary>Vanilla clear-sky intensity at HoldFadeStartSunY (2.5 * sin(2.75 deg) ~= 0.12).</summary>
    internal const float HoldFadeStartVanilla = 2.5f * HoldFadeStartSunY;

    /// <summary>Vanilla clear-sky intensity at HoldFadeEndSunY (2.5 * sin(5 deg) ~= 0.218).</summary>
    internal const float HoldFadeEndVanilla = 2.5f * HoldFadeEndSunY;

    /// <summary>Vanilla engine's shadow-pass skip cutoff (ClientMain / SystemRenderShadowMap).</summary>
    internal const float VanillaShadowCutoff = 0.01f;

    /// <summary>Temporary AmbientManager.DropShadowIntensity value held only across forced shadow passes.</summary>
    internal const float AmbientHoldIntensity = 0.02f;

    /// <summary>
    /// 3-state <c>vhLowSunFloor</c> sentinel: <c>0.0</c> = low-sun off (legacy bypass),
    /// <c>-1.0</c> = low-sun active but missing current-frame cascade proof (rejects stale maps),
    /// <c>&gt; 0.0</c> = valid low-sun intensity floor.
    /// </summary>
    internal const float ShaderMissingCascadeSentinel = -1f;

    internal static float SmoothStep(float from, float to, float x)
    {
        if (!float.IsFinite(x)) return 0f;
        float t = Math.Clamp((x - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    internal static bool IsEffectivelyEnabled(bool sessionEnabled, float strength) =>
        sessionEnabled && float.IsFinite(strength) && strength > 0f;

    /// <summary>
    /// Sun height as the game draws the sun's disc for a player at <paramref name="playerY"/>
    /// (<c>SystemRenderSunMoon.cs:294</c>, normalized). Non-finite heights add no dip.
    /// </summary>
    internal static float ApparentSunY(float sunY, double playerY, double seaLevel)
    {
        double dip = (playerY - seaLevel) / ApparentDipDivisor;
        if (!double.IsFinite(dip)) dip = 0.0;
        return sunY - (float)Math.Clamp(dip, -ApparentDipLimit, ApparentDipLimit);
    }

    /// <summary>
    /// Sunrise/sunset emergence: 0 at -2.25 deg, 1 at +1.5 deg and flat above, on the apparent sun.
    /// Shared by the vanilla floor, far-terrain shadows and seam-fog mountain shade.
    /// </summary>
    internal static float EmergenceRamp(float apparentSunY) =>
        SmoothStep(EmergenceStartSunY, ShadowSunMinY, apparentSunY);

    /// <summary>
    /// Direction-only lead-in weight on the apparent sun: 0 at -3 deg, 1 from -2.25 deg up (the full clamp).
    /// </summary>
    internal static float DirectionLeadIn(float apparentSunY) =>
        SmoothStep(DirectionLeadInStartSunY, EmergenceStartSunY, apparentSunY);

    /// <summary>
    /// Far-terrain and seam-fog fade uniform (<c>vhFarShadowFade</c>): the emergence ramp while low-sun
    /// is effectively on and the game casts from the sun, otherwise <c>-1</c> so the shaders keep dev.54's
    /// <c>smoothstep(0.003, 0.05, sun.y)</c> on the real sun (a moon-selected twilight stays dev.54).
    /// </summary>
    internal static float FarShadowFadeUniform(bool effectiveLowSunEnabled, bool sunSelected, float emergence) =>
        effectiveLowSunEnabled && sunSelected
            ? (float.IsFinite(emergence) ? Math.Clamp(emergence, 0f, 1f) : 0f)
            : -1f;

    /// <summary>
    /// The fade the shaders apply for a <c>vhFarShadowFade</c> value: itself when &gt;= 0, otherwise dev.54's
    /// <c>smoothstep(0.003, 0.05, sunY)</c>. Shared with the quality-0 seam.
    /// </summary>
    internal static float FarTerrainShadowFade(float fadeUniform, float sunY) =>
        fadeUniform >= 0f ? fadeUniform : SmoothStep(RampMinSunY, LegacyRampMaxSunY, sunY);

    /// <summary>
    /// Hill/far-terrain intensity shared by vanilla world hills, cached LOD terrain and seam fog:
    /// fades any stock-derived intensity (e.g. from moonlight) by <paramref name="emergence"/> before
    /// taking the max with <paramref name="appliedFloor"/>, so the direction lead-in never snaps hill
    /// shadows on before the bright rim appears while leaving stock cascade darkness untouched.
    /// Off or moon-selected frames return <paramref name="baseIntensity"/> unchanged (dev.54 parity).
    /// </summary>
    internal static float EffectiveHillShadowIntensity(
        bool effectiveLowSunEnabled, bool snapshotCurrent, bool sunSelected,
        float baseIntensity, float emergence, float appliedFloor)
    {
        if (!effectiveLowSunEnabled || !snapshotCurrent || !sunSelected)
            return baseIntensity;
        float clampedEmergence = float.IsFinite(emergence) ? Math.Clamp(emergence, 0f, 1f) : 0f;
        float clampedFloor = float.IsFinite(appliedFloor) ? Math.Clamp(appliedFloor, 0f, 1f) : 0f;
        return Math.Max(baseIntensity * clampedEmergence, clampedFloor);
    }

    /// <summary>
    /// Shadow-casting sun direction: the live azimuth with its height held at or above sin(1.5 deg),
    /// renormalized to unit length. Returns false (and the zero vector) for non-finite or zero input, and
    /// for a sun below 1.5 deg with no horizontal direction to keep.
    /// </summary>
    internal static bool ClampShadowSunDirection(float x, float y, float z, out float cx, out float cy, out float cz) =>
        ShadowSunDirection(x, y, z, 1f, out cx, out cy, out cz);

    /// <summary>
    /// Shadow-casting sun direction across the lead-in: the height eases from the live sun's
    /// (<paramref name="leadIn"/> 0) to the 1.5 deg clamp (<paramref name="leadIn"/> 1), keeping the live
    /// azimuth at unit length. A sun at or above 1.5 deg passes through unchanged.
    /// </summary>
    internal static bool ShadowSunDirection(float x, float y, float z, float leadIn, out float cx, out float cy, out float cz)
    {
        cx = cy = cz = 0f;
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(leadIn)) return false;
        float len = MathF.Sqrt(x * x + y * y + z * z);
        if (!(len > 1e-6f) || !float.IsFinite(len)) return false;
        x /= len; y /= len; z /= len;
        float w = Math.Clamp(leadIn, 0f, 1f);
        if (y >= ShadowSunMinY || w <= 0f)
        {
            cx = x; cy = y; cz = z;
            return true;
        }
        float flat = MathF.Sqrt(x * x + z * z);
        if (!(flat > 1e-6f)) return false;
        float ty = w >= 1f ? ShadowSunMinY : y + (ShadowSunMinY - y) * w;
        // cos(height) / flat keeps the azimuth and makes the result exactly unit length.
        float scale = MathF.Sqrt(1f - ty * ty) / flat;
        cx = x * scale; cy = ty; cz = z * scale;
        return true;
    }

    /// <summary>One frame's shadow-casting sun for every consumer: vanilla passes, hill shadows, cached terrain, seam fog, horizon map.</summary>
    internal readonly record struct ShadowSunFrame(
        bool SunSelected, float Emergence, bool ShadowSunActive, bool ClampActive, float X, float Y, float Z);

    /// <summary>
    /// The shadow sun and its emergence, decided once: off, or the moon selected, gives no shadow sun (the
    /// consumers keep dev.54's raw-sun behaviour). Otherwise from -3 deg the direction leads in to the clamp.
    /// </summary>
    internal static ShadowSunFrame EvaluateShadowSun(
        bool effectiveLowSunEnabled, float rawX, float rawY, float rawZ, float apparentSunY,
        float sunLightStrength, float moonLightStrength)
    {
        if (!effectiveLowSunEnabled) return default;
        float emergence = EmergenceRamp(apparentSunY);
        if (!IsSunSelected(sunLightStrength, moonLightStrength))
            return new ShadowSunFrame(false, emergence, false, false, 0f, 0f, 0f);
        float leadIn = DirectionLeadIn(apparentSunY);
        if (!(leadIn > 0f) || !ShadowSunDirection(rawX, rawY, rawZ, leadIn, out float x, out float y, out float z))
            return new ShadowSunFrame(true, emergence, false, false, 0f, 0f, 0f);
        bool clamp = IsClampSunActive(true, rawY, apparentSunY, sunLightStrength, moonLightStrength);
        return new ShadowSunFrame(true, emergence, true, clamp, x, y, z);
    }

    /// <summary>
    /// The horizon map's bake sun: the shadow sun while one is active (low-sun bake), otherwise the raw sun
    /// (dev.54). Usable only above dev.54's 0.003 cutoff, the same gate every consumer applies.
    /// </summary>
    internal static bool HorizonBakeSun(
        bool shadowSunActive, float shadowX, float shadowY, float shadowZ,
        float rawX, float rawY, float rawZ, out float x, out float y, out float z)
    {
        if (shadowSunActive) { x = shadowX; y = shadowY; z = shadowZ; }
        else { x = rawX; y = rawY; z = rawZ; }
        return float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z) && y > RampMinSunY;
    }

    /// <summary>Selects the 3D map's direction and elevation floor for this frame.</summary>
    internal static bool Lod3dShadowSun(
        bool lowSunEnabled, bool snapshotCurrent, bool sunSelected, bool shadowSunActive, float emergence,
        float shadowX, float shadowY, float shadowZ, float rawX, float rawY, float rawZ,
        out float x, out float y, out float z, out float minSunY, out bool lowSunMode)
    {
        lowSunMode = lowSunEnabled && snapshotCurrent && sunSelected && shadowSunActive && emergence > 0f;
        (x, y, z) = lowSunMode ? (shadowX, shadowY, shadowZ) : (rawX, rawY, rawZ);
        minSunY = lowSunMode ? Lod3dMinSunY : LodShadowMapMath.MinSunY;
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) return false;
        double len = Math.Sqrt(x * (double)x + y * (double)y + z * (double)z);
        return len > 1e-5f && y / len >= minSunY;
    }

    internal static bool ClampShadowSunDirection(Vec3f sunNorm, out Vec3f clampedNorm)
    {
        bool ok = ClampShadowSunDirection(sunNorm.X, sunNorm.Y, sunNorm.Z, out float x, out float y, out float z);
        clampedNorm = new Vec3f(x, y, z);
        return ok;
    }

    /// <summary>
    /// Whether this frame's sun is low enough to need the shadow-sun clamp for the game's own shadow passes
    /// and vanilla hill shadows: low-sun effectively on, the engine picks the sun (never the moon), the sun is
    /// under 1.5 deg, and the direction lead-in has begun (above -3 deg on the apparent sun).
    /// </summary>
    internal static bool IsClampSunActive(
        bool effectiveLowSunEnabled, float rawSunY, float apparentSunY,
        float sunLightStrength, float moonLightStrength) =>
        effectiveLowSunEnabled && float.IsFinite(rawSunY) && rawSunY < ShadowSunMinY
        && DirectionLeadIn(apparentSunY) > 0f
        && IsSunSelected(sunLightStrength, moonLightStrength);

    /// <summary>
    /// The pass-only calendar swap runs on a current low-sun snapshot with an active clamp (sun selected,
    /// -3..+1.5 deg) whenever the game's shadow pass will run: forced by a live floor, or already live on
    /// its own (stock intensity above the 0.01 cutoff). The direction no longer waits for the floor, so a
    /// shadow the game already draws turns smoothly through the lead-in instead of jumping when the floor wakes.
    /// </summary>
    internal static bool ShouldSwapCalendar(
        bool effectiveLowSunEnabled, bool snapshotCurrent, float appliedFloor, float stockAmbientDropShadow,
        bool clampSunActive) =>
        effectiveLowSunEnabled && snapshotCurrent && clampSunActive
        && ((float.IsFinite(appliedFloor) && appliedFloor > 0f)
            || (float.IsFinite(stockAmbientDropShadow) && stockAmbientDropShadow > VanillaShadowCutoff));

    /// <summary>
    /// Matches <c>SystemRenderShadowMap.PrepareForShadowRendering</c> (<c>MoonLightStrength &gt; SunLightStrength</c>):
    /// returns true when the engine selects the sun (including ties) as the shadow-map light source.
    /// </summary>
    internal static bool IsSunSelected(float sunLightStrength, float moonLightStrength) =>
        float.IsFinite(sunLightStrength) && float.IsFinite(moonLightStrength)
        && !(moonLightStrength > sunLightStrength);

    /// <summary>
    /// Replicates <c>SystemRenderShadowMap.OnRenderBefore</c>'s fog penalty exactly: starts at
    /// <c>-0.1</c> only when the <c>"weather"</c> modifier is absent, otherwise <c>"weather"</c>
    /// overwrites it before <c>"serverambient"</c> is added, then clamps to <c>&gt;= 0</c>.
    /// </summary>
    internal static float VanillaFogPenalty(AmbientModifier? weather, AmbientModifier? serverAmbient)
        => FogPenalty(weather, serverAmbient, includeWeather: true);

    // Preserve the engine's -0.1 fallback only when the weather slot is absent.
    internal static float ServerFogPenalty(AmbientModifier? weather, AmbientModifier? serverAmbient)
        => FogPenalty(weather, serverAmbient, includeWeather: false);

    static float FogPenalty(AmbientModifier? weather, AmbientModifier? serverAmbient, bool includeWeather)
    {
        double num = weather == null ? -0.1 : includeWeather ? ModifierFogTerm(weather) : 0.0;
        if (serverAmbient != null)
            num += ModifierFogTerm(serverAmbient);
        return double.IsFinite(num) ? (float)Math.Max(0.0, num) : 0f;
    }

    static double ModifierFogTerm(AmbientModifier mod)
    {
        float fogDensity = mod.FogDensity != null ? mod.FogDensity.Weight * mod.FogDensity.Value : 0f;
        float fogMin = mod.FogMin != null ? mod.FogMin.Value * mod.FogMin.Weight : 0f;
        float flatFog = 0f;
        if (mod.FlatFogDensity != null && mod.FlatFogYPos != null)
        {
            flatFog = mod.FlatFogDensity.Weight * mod.FlatFogDensity.Value
                * Math.Max(0f, mod.FlatFogYPos.Weight * (mod.FlatFogYPos.Value > 0f ? 1f : 0f));
        }
        return (fogDensity + fogMin + flatFog) * 12f;
    }

    /// <summary>
    /// Monotonic clear-sky solar contrast floor on the apparent sun: ramps from 0 at -2.25 deg to
    /// <paramref name="strength"/> at +1.5 deg and stays flat so <c>max(vanilla, floor)</c> never dips
    /// as the sun climbs. Shadows below 1.5 deg are cast from the clamped shadow sun.
    /// </summary>
    internal static float RawSolarFloor(float apparentSunY, float strength)
    {
        if (!float.IsFinite(apparentSunY) || !float.IsFinite(strength) || strength <= 0f)
            return 0f;
        return Math.Clamp(strength, 0f, 1f) * EmergenceRamp(apparentSunY);
    }

    /// <summary>
    /// Blends the local solar floor toward the floor with only server fog using the cloud sun fade.
    /// Returns 0 when the moon is selected as the shadow-map light source.
    /// </summary>
    internal static float WeatherWeightedSolarFloor(
        float sunY, float strength, float fogPenalty, float steadyWeatherBlend,
        float sunLightStrength, float moonLightStrength, float serverFogPenalty = 0f)
    {
        if (!IsSunSelected(sunLightStrength, moonLightStrength))
            return 0f;
        if (!float.IsFinite(fogPenalty) || !float.IsFinite(steadyWeatherBlend))
            return 0f;
        float clearFloor = RawSolarFloor(sunY, strength);
        if (clearFloor <= 0f)
            return 0f;
        float localFloor = Math.Max(0f, clearFloor - Math.Max(0f, fogPenalty));
        float steadyFloor = Math.Max(0f, clearFloor - serverFogPenalty);
        float blend = Math.Clamp(steadyWeatherBlend, 0f, 1f);
        return Math.Clamp(localFloor + (steadyFloor - localFloor) * blend, 0f, 1f);
    }

    /// <summary>
    /// 1 through 2.75 deg, fading smoothly to 0 by 5 deg.
    /// </summary>
    internal static float HoldWindowFactor(float sunY) =>
        float.IsFinite(sunY) ? 1f - SmoothStep(HoldFadeStartSunY, HoldFadeEndSunY, sunY) : 0f;

    /// <summary>
    /// Smooth continuity weight combining the low-angle hold window (<c>1 - smoothstep(2.75, 5)</c>)
    /// with stock intensity recovery (<c>smoothstep(0.12, 0.218, stock)</c>):
    /// - In clear sky (<c>stock == 2.5 * sunY</c>), the two smoothsteps are exact complements so
    ///   their sum is identically <c>1.0</c> across every elevation (strictly monotonic, zero dip).
    /// - In fog, crossing vanilla's <c>0.12</c> turn-on/decay threshold or the <c>0.01</c> hold
    ///   cutoff produces zero step because <c>stockRecovery == 0</c> at <c>stock &lt;= 0.12</c>.
    /// - With no localized weather recovery, daytime fog can reduce the factor to zero.
    /// </summary>
    internal static float ContinuityFactor(float sunY, float stockAmbientDropShadow)
    {
        if (!float.IsFinite(sunY) || !float.IsFinite(stockAmbientDropShadow))
            return 0f;
        float holdWindow = HoldWindowFactor(sunY);
        float stockRecovery = SmoothStep(HoldFadeStartVanilla, HoldFadeEndVanilla, stockAmbientDropShadow);
        return Math.Min(1f, holdWindow + stockRecovery);
    }

    /// <summary>
    /// Floors at or under the 0.01 cutoff are too faint to force a shadow pass for, so they read 0; from the
    /// cutoff to twice it the floor rises linearly from 0 to meet itself, so turn-on never steps by 0.01.
    /// Identity at and above 0.02. Applied in both branches so a stock crossing of 0.01 cannot step either.
    /// </summary>
    internal static float CutoffFade(float floor) =>
        floor > VanillaShadowCutoff ? Math.Min(floor, 2f * (floor - VanillaShadowCutoff)) : 0f;

    internal readonly record struct FrameDecision(
        bool ApplyAmbientHold,
        float AppliedFloor);

    /// <summary>
    /// Computes the per-frame ambient-hold decision and effective low-sun floor once in Before.
    /// <paramref name="sunY"/> is the calendar's own height (vanilla's stock curve and the hold window
    /// follow it); the floor follows <paramref name="apparentSunY"/>, the drawn disc, defaulting to sunY.
    /// </summary>
    internal static FrameDecision EvaluateFrame(
        bool lowSunEnabled,
        bool vanillaInjectionReady,
        bool ambientFieldReady,
        int shadowQuality,
        float stockAmbientDropShadow,
        float sunY,
        float strength,
        float fogPenalty,
        float steadyWeatherBlend,
        float sunLightStrength,
        float moonLightStrength,
        float? apparentSunY = null,
        float steadyDropShadow = 0f,
        float serverFogPenalty = 0f,
        bool weatherSuppressesStock = false)
    {
        if (!vanillaInjectionReady || shadowQuality <= 0)
            return default;
        if (!float.IsFinite(stockAmbientDropShadow) || !float.IsFinite(sunY))
            return default;

        bool stockLive = stockAmbientDropShadow > VanillaShadowCutoff;
        // Recover the passes only when camera weather suppresses an otherwise viable solar shadow.
        // This serves the unfloored daytime intensity even with Low-Sun Shadows switched off.
        float restoredIntensity = stockLive || weatherSuppressesStock ? steadyDropShadow * steadyWeatherBlend : 0f;
        bool localizedHold = ambientFieldReady && !stockLive && weatherSuppressesStock
            && restoredIntensity > VanillaShadowCutoff && sunY >= ShadowSunMinY
            && IsSunSelected(sunLightStrength, moonLightStrength);

        float effectiveFloor = 0f;
        if (IsEffectivelyEnabled(lowSunEnabled, strength))
        {
            float weightedFloor = WeatherWeightedSolarFloor(
                apparentSunY ?? sunY, strength, fogPenalty, steadyWeatherBlend,
                sunLightStrength, moonLightStrength, serverFogPenalty);
            // As the low-sun window closes, the weather-free stock curve carries the floor
            // through the handoff just as live stock contrast does in clear weather.
            float continuityStock = Math.Max(stockAmbientDropShadow, restoredIntensity);
            effectiveFloor = CutoffFade(weightedFloor * ContinuityFactor(sunY, continuityStock));
        }
        if (stockLive)
            return new FrameDecision(ApplyAmbientHold: false, AppliedFloor: effectiveFloor);

        if (!ambientFieldReady || !(localizedHold || effectiveFloor > 0f))
            return default;

        return new FrameDecision(ApplyAmbientHold: true, AppliedFloor: effectiveFloor);
    }

    /// <summary>
    /// Encodes the 3-state <c>vhLowSunFloor</c> uniform for patched vanilla world shaders:
    /// <c>0</c> when low-sun is off or inactive, <c>-1</c> when a boost was requested without
    /// required current-frame cascade completion (suppressing stale maps), or <c>&gt; 0</c> when live.
    /// </summary>
    internal static float ComputeShaderLowSunFloor(
        bool lowSunEnabled, float appliedFloor, int liveCascades, int requiredCascades)
    {
        if (!lowSunEnabled || !float.IsFinite(appliedFloor) || appliedFloor <= 0f)
            return 0f;
        return liveCascades >= requiredCascades
            ? appliedFloor
            : ShaderMissingCascadeSentinel;
    }
}

/// <summary>
/// Pure pass-scoped state machine for temporarily holding <c>AmbientManager.DropShadowIntensity</c>
/// at <see cref="LowSunShadowMath.AmbientHoldIntensity"/> across forced shadow cascades and
/// restoring the exact engine value immediately afterward (or on abort / teardown / toggle-off).
/// </summary>
internal struct LowSunAmbientHoldState
{
    bool active;
    float savedValue;

    internal readonly bool IsActive => active;

    internal void Apply(ref float ambientDropShadow)
    {
        if (!active)
        {
            savedValue = ambientDropShadow;
            active = true;
        }
        ambientDropShadow = LowSunShadowMath.AmbientHoldIntensity;
    }

    internal void OnShadowFarDone(ref float ambientDropShadow, int currentShadowQuality)
    {
        if (active && currentShadowQuality <= 1)
            Restore(ref ambientDropShadow);
    }

    internal void OnShadowNearDone(ref float ambientDropShadow)
    {
        if (active)
            Restore(ref ambientDropShadow);
    }

    internal void Restore(ref float ambientDropShadow)
    {
        if (!active) return;
        active = false;
        ambientDropShadow = savedValue;
    }

    internal void ResetWithoutWrite()
    {
        active = false;
        savedValue = 0f;
    }
}

/// <summary>
/// Pure pass-scoped swap of the calendar's <c>SunPositionNormalized</c> and <c>SunPosition</c> (x50) for the
/// clamped shadow sun, wrapped tightly around <c>SystemRenderShadowMap</c>'s ShadowFar/ShadowNear setup
/// (0.5.4-dev.56). Writes in place with <c>Set</c>; the first <see cref="Apply"/> keeps the engine's values
/// and a repeated Apply never overwrites them. <see cref="Restore"/> is idempotent and puts the engine's
/// values back only while the calendar still holds the swapped ones, so a calendar update that landed in
/// between is never clobbered.
/// </summary>
internal struct LowSunCalendarSwapState
{
    /// <summary>The calendar's <c>SunPosition</c> is <c>SunPositionNormalized * 50</c> (ClientGameCalendar.Update).</summary>
    internal const float SunPositionScale = 50f;

    bool active;
    float savedNx, savedNy, savedNz, savedPx, savedPy, savedPz;
    float swapNx, swapNy, swapNz;

    internal readonly bool IsActive => active;

    internal void Apply(Vec3f sunNormalized, Vec3f sunPosition, Vec3f clampedNorm)
    {
        if (!active)
        {
            savedNx = sunNormalized.X; savedNy = sunNormalized.Y; savedNz = sunNormalized.Z;
            savedPx = sunPosition.X; savedPy = sunPosition.Y; savedPz = sunPosition.Z;
            active = true;
        }
        swapNx = clampedNorm.X; swapNy = clampedNorm.Y; swapNz = clampedNorm.Z;
        sunNormalized.Set(swapNx, swapNy, swapNz);
        sunPosition.Set(swapNx * SunPositionScale, swapNy * SunPositionScale, swapNz * SunPositionScale);
    }

    internal void Restore(Vec3f sunNormalized, Vec3f sunPosition)
    {
        if (!active) return;
        active = false;
        if (sunNormalized.X != swapNx || sunNormalized.Y != swapNy || sunNormalized.Z != swapNz)
            return;
        sunNormalized.Set(savedNx, savedNy, savedNz);
        sunPosition.Set(savedPx, savedPy, savedPz);
    }

    internal void ResetWithoutWrite() => active = false;
}
