using Vintagestory.API.Common;

namespace VintageHorizons.Render;

/// <summary>
/// Pure math, eligibility rules, and pass-scoped ambient-hold state machine for keeping drop
/// shadows visible near sunrise and sunset (0.5.4-dev.55, 3-AI converged design). Kept free of
/// OpenGL and engine-singleton state so unit checks can exercise the curve, fog penalty,
/// dawn/dusk continuity, hold lifecycle, and cascade-validity contract directly.
/// </summary>
internal static class LowSunShadowMath
{
    /// <summary>Provisional Developer dial default: 0.80 = 40% shadow darkening (noon is 50%).</summary>
    internal const float DefaultStrength = 0.80f;

    /// <summary>Lower sun-elevation ramp start (~0.17 deg), matching cached terrain's horizon cutoff.</summary>
    internal const float RampMinSunY = 0.003f;

    /// <summary>Low-sun ramp top: sin(2 deg).</summary>
    internal const float LowSunRampMaxSunY = 0.034899497f;

    /// <summary>Legacy (dev.54) far-terrain and seam-fog horizon ramp top (~2.87 deg).</summary>
    internal const float LegacyRampMaxSunY = 0.05f;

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

    internal static float FarTerrainRampTop(bool effectiveLowSunEnabled) =>
        effectiveLowSunEnabled ? LowSunRampMaxSunY : LegacyRampMaxSunY;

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
    {
        double num = -0.1;
        if (weather != null)
            num = ModifierFogTerm(weather);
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
    /// Monotonic clear-sky solar contrast floor: ramps from 0 at 0.17 deg to <paramref name="strength"/>
    /// at 2 deg and stays flat so <c>max(vanilla, floor)</c> never dips as the sun climbs.
    /// </summary>
    internal static float RawSolarFloor(float sunY, float strength)
    {
        if (!float.IsFinite(sunY) || !float.IsFinite(strength) || strength <= 0f)
            return 0f;
        return Math.Clamp(strength, 0f, 1f) * SmoothStep(RampMinSunY, LowSunRampMaxSunY, sunY);
    }

    /// <summary>
    /// Blends the fog-penalized local solar floor toward the clear-sky solar floor using the
    /// existing steady-weather weight (0 when cloud shadows are off or at very low sun).
    /// Returns 0 when the moon is selected as the shadow-map light source.
    /// </summary>
    internal static float WeatherWeightedSolarFloor(
        float sunY, float strength, float fogPenalty, float steadyWeatherBlend,
        float sunLightStrength, float moonLightStrength)
    {
        if (!IsSunSelected(sunLightStrength, moonLightStrength))
            return 0f;
        if (!float.IsFinite(fogPenalty) || !float.IsFinite(steadyWeatherBlend))
            return 0f;
        float clearFloor = RawSolarFloor(sunY, strength);
        if (clearFloor <= 0f)
            return 0f;
        float localFloor = Math.Max(0f, clearFloor - Math.Max(0f, fogPenalty));
        float blend = Math.Clamp(steadyWeatherBlend, 0f, 1f);
        return Math.Clamp(localFloor + (clearFloor - localFloor) * blend, 0f, 1f);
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
    /// - During heavy daytime rain (<c>sunY &gt;= sin(5 deg)</c>, <c>stock &lt;= 0.01</c>), the
    ///   factor is <c>0</c>, preserving G456 without waking vanilla shadow passes.
    /// </summary>
    internal static float ContinuityFactor(float sunY, float stockAmbientDropShadow)
    {
        if (!float.IsFinite(sunY) || !float.IsFinite(stockAmbientDropShadow))
            return 0f;
        float holdWindow = HoldWindowFactor(sunY);
        float stockRecovery = SmoothStep(HoldFadeStartVanilla, HoldFadeEndVanilla, stockAmbientDropShadow);
        return Math.Min(1f, holdWindow + stockRecovery);
    }

    internal readonly record struct FrameDecision(
        bool ApplyAmbientHold,
        float AppliedFloor);

    /// <summary>
    /// Computes the per-frame ambient-hold decision and effective low-sun floor once in Before.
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
        float moonLightStrength)
    {
        if (!IsEffectivelyEnabled(lowSunEnabled, strength) || !vanillaInjectionReady || shadowQuality <= 0)
            return default;
        if (!float.IsFinite(stockAmbientDropShadow))
            return default;

        float weightedFloor = WeatherWeightedSolarFloor(
            sunY, strength, fogPenalty, steadyWeatherBlend, sunLightStrength, moonLightStrength);
        if (weightedFloor <= 0f)
            return default;

        float effectiveFloor = weightedFloor * ContinuityFactor(sunY, stockAmbientDropShadow);
        if (stockAmbientDropShadow > VanillaShadowCutoff)
            return new FrameDecision(ApplyAmbientHold: false, AppliedFloor: effectiveFloor);

        if (!ambientFieldReady || effectiveFloor <= VanillaShadowCutoff)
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
