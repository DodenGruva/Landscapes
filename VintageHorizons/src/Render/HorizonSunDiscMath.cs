using System.Numerics;

namespace VintageHorizons.Render;

/// <summary>
/// Sun-disc angular penumbra for distant ridge shadows (0.5.4-dev.57, 3-AI locked spec). The horizon
/// mountain shadow map bakes four ceilings <c>C(s_k) = max_t(h - s_k t)</c> at four ascending slopes
/// spread evenly in angle over the apparent disc (padded so a 0.5 deg reuse window stays inside). A
/// receiver at height <c>y</c> inverts the ceilings piecewise-linearly in slope to its blocker
/// elevation and takes the uniform disc's circular-segment area above it, relative to the area above
/// a flat horizon, so flat ground never darkens and the low-sun emergence ramp stays the strength
/// envelope. Radius 0 is the exact dev.56 point sun. Kept free of OpenGL so checks can drive it; the
/// GLSL copies (<c>vhDiscShadowFromRise</c>, <c>vhSampleHorizonShadow</c>) mirror it line for line.
/// </summary>
internal static class HorizonSunDiscMath
{
    /// <summary>The game's sun disc bright core radius (sunScale 0.04 on sun.png).</summary>
    internal const float DefaultSunDiscRadiusDeg = 2.2f;

    internal const float MaxSunDiscRadiusDeg = 2.5f;

    /// <summary>Half of the hysteresis between overlapping fixed angular knot windows; ensures 2*step >= 2*r + 0.6 deg.</summary>
    internal const float KnotHysteresisDeg = 0.30f;

    /// <summary>Smallest fixed knot step, keeping knots strictly ascending even for tiny radii.</summary>
    internal const float MinKnotStepDeg = 0.50f;

    /// <summary>Steepest baked knot; tan stays finite and positive.</summary>
    internal const float MaxBakeAngleDeg = 89f;

    /// <summary>Below this visible flat-horizon area the 0/0 limit applies.</summary>
    internal const float FlatAreaEpsilon = 1e-4f;

    /// <summary>A blocker above this elevation (radians) counts as a ridge in the 0/0 limit.</summary>
    internal const float BlockerAngleEpsilon = 1e-5f;

    const float BracketEpsilonDeg = 1e-3f;
    const float DegToRad = MathF.PI / 180f;
    const float RadToDeg = 180f / MathF.PI;

    /// <summary>Saved dial clamp: non-finite resets to the default, otherwise 0 (off) .. 2.5 deg.</summary>
    internal static float NormalizeRadiusDeg(float radiusDeg) =>
        float.IsFinite(radiusDeg) ? Math.Clamp(radiusDeg, 0f, MaxSunDiscRadiusDeg) : DefaultSunDiscRadiusDeg;

    /// <summary>
    /// The radius in force: a session override (<c>.dlshadows sundisc off|on</c>) when set, otherwise the
    /// saved dial. 0 means the point sun (exact dev.56).
    /// </summary>
    internal static float EffectiveRadiusDeg(float? sessionOverrideDeg, float savedDeg) =>
        NormalizeRadiusDeg(sessionOverrideDeg ?? savedDeg);

    /// <summary>The session override <c>.dlshadows sundisc on</c> selects: the saved radius when positive, else the default.</summary>
    internal static float? SessionOnOverride(float savedDeg) =>
        NormalizeRadiusDeg(savedDeg) > 0f ? null : DefaultSunDiscRadiusDeg;

    /// <summary>Apparent sun elevation in degrees from its normalized height; non-finite reads as 0.</summary>
    internal static float ApparentSunAngleDeg(float apparentSunY) =>
        float.IsFinite(apparentSunY) ? MathF.Asin(Math.Clamp(apparentSunY, -1f, 1f)) * RadToDeg : 0f;

    /// <summary>
    /// Fixed angular grid spacing for a given disc radius: <c>max(r + 0.30 deg, 0.50 deg)</c>. Adjacent
    /// 4-knot windows <c>[k*step .. (k+3)*step]</c> and <c>[(k+1)*step .. (k+4)*step]</c> share three knots
    /// spanning <c>2*step &gt;= 2*r + 0.60 deg</c>, so every live disc at a window handoff lies completely inside
    /// the shared intervals and an elevation-triggered rebuild produces zero brightness jump.
    /// </summary>
    internal static float KnotStepDeg(float radiusDeg) =>
        MathF.Max(NormalizeRadiusDeg(radiusDeg) + KnotHysteresisDeg, MinKnotStepDeg);

    internal static int MaxGridWindowIndex(float stepDeg) =>
        Math.Max(0, (int)MathF.Floor(MaxBakeAngleDeg / stepDeg) - 3);

    internal static float MaxGridAngleDeg(float stepDeg) =>
        (MaxGridWindowIndex(stepDeg) + 3) * stepDeg;

    /// <summary>
    /// Four strictly ascending, finite, non-negative slopes on the overlapping fixed angular grid
    /// <c>[k*step, (k+1)*step, (k+2)*step, (k+3)*step]</c> containing the live apparent disc
    /// <c>[max(0, alpha - r), alpha + r]</c> with at least <see cref="KnotHysteresisDeg"/> margin on both ends.
    /// </summary>
    internal static Vector4 ComputeBakedSlopes(float apparentSunY, float radiusDeg)
    {
        float alpha = ApparentSunAngleDeg(apparentSunY);
        float step = KnotStepDeg(radiusDeg);
        int k = Math.Clamp((int)MathF.Floor(alpha / step - 1f), 0, MaxGridWindowIndex(step));
        return new Vector4(
            MathF.Tan(k * step * DegToRad),
            MathF.Tan((k + 1) * step * DegToRad),
            MathF.Tan((k + 2) * step * DegToRad),
            MathF.Tan((k + 3) * step * DegToRad));
    }

    /// <summary>Point-sun (radius 0) bake: dev.56's single slope in every knot, so <c>.x</c> is bit-identical.</summary>
    internal static Vector4 PointSlopes(float sunRise) => new(sunRise, sunRise, sunRise, sunRise);

    /// <summary>
    /// Whether the live visible disc <c>[max(0, alpha - r), alpha + r]</c> lies inside the published knot range.
    /// Always true for the point sun.
    /// </summary>
    internal static bool LiveBracketContained(Vector4 publishedSlopes, float apparentSunY, float radiusDeg)
    {
        float r = NormalizeRadiusDeg(radiusDeg);
        if (r <= 0f) return true;
        if (!float.IsFinite(publishedSlopes.X) || !float.IsFinite(publishedSlopes.W)) return false;
        float maxAngle = MaxGridAngleDeg(KnotStepDeg(r));
        float alpha = ApparentSunAngleDeg(apparentSunY);
        float liveLo = Math.Clamp(alpha - r, 0f, maxAngle);
        float liveHi = Math.Clamp(alpha + r, liveLo, maxAngle);
        float theta0 = MathF.Atan(publishedSlopes.X) * RadToDeg;
        float theta3 = MathF.Atan(publishedSlopes.W) * RadToDeg;
        return theta0 <= liveLo + BracketEpsilonDeg && liveHi <= theta3 + BracketEpsilonDeg;
    }

    /// <summary>
    /// Invalidations that must rebuild this frame and are never deferred: bake mode (low-sun shadow sun vs raw
    /// sun), disc mode or radius, or the live disc leaving the published knot range.
    /// </summary>
    internal static bool MustRebuildNow(
        bool valid, bool cachedLowSunBake, bool lowSunBake, float cachedRadiusDeg, float radiusDeg,
        Vector4 publishedSlopes, float apparentSunY) =>
        !valid || cachedLowSunBake != lowSunBake
        || NormalizeRadiusDeg(cachedRadiusDeg) != NormalizeRadiusDeg(radiusDeg)
        || !LiveBracketContained(publishedSlopes, apparentSunY, radiusDeg);

    /// <summary>
    /// Whether a valid horizon bake can be kept: no <see cref="MustRebuildNow"/> invalidation, the sun direction
    /// within <see cref="LodShadowMapMath.SunDotThreshold"/> (the apparent sun in disc mode, the bake sun for the
    /// point sun), the camera within its recentre distance and no due height upload.
    /// </summary>
    internal static bool CanReuseHorizonBake(
        bool valid, bool cachedLowSunBake, bool lowSunBake, float cachedRadiusDeg, float radiusDeg,
        Vector4 publishedSlopes, float apparentSunY, float sunDot, bool camMoved, bool heightsDirty) =>
        !MustRebuildNow(valid, cachedLowSunBake, lowSunBake, cachedRadiusDeg, radiusDeg, publishedSlopes, apparentSunY)
        && !(sunDot < LodShadowMapMath.SunDotThreshold) && !camMoved && !heightsDirty;

    /// <summary>Fraction of a uniform disc above a horizontal line at <c>u</c> radii from its centre.</summary>
    internal static float DiscAreaAbove(float u)
    {
        u = Math.Clamp(u, -1f, 1f);
        return (MathF.Acos(u) - u * MathF.Sqrt(MathF.Max(0f, 1f - u * u))) / MathF.PI;
    }

    /// <summary>
    /// Added mountain shadow (0 lit .. 1 dark) for a blocker at slope <paramref name="rise"/>: the part of the disc
    /// visible above a flat horizon that the blocker hides. With the disc fully below the horizon it is the limit,
    /// 1 for any ridge and 0 otherwise.
    /// </summary>
    internal static float DiscShadowFromRise(float rise, float alphaRad, float radiusRad)
    {
        float theta = MathF.Atan(rise);
        float aFlat = DiscAreaAbove(-alphaRad / radiusRad);
        if (aFlat <= FlatAreaEpsilon) return theta > BlockerAngleEpsilon ? 1f : 0f;
        float aRidge = DiscAreaAbove((theta - alphaRad) / radiusRad);
        return Math.Clamp((aFlat - aRidge) / aFlat, 0f, 1f);
    }

    /// <summary>
    /// Blocker slope for receiver height <paramref name="y"/>: <c>s0</c> at or above <c>C0</c>, <c>s3</c> below
    /// <c>C3</c>, otherwise linear in slope between the bracketing knots (a chord over convex <c>C</c>, so any
    /// error is extra shadow, never a leak).
    /// </summary>
    internal static float BlockerRise(Vector4 c, Vector4 s, float y)
    {
        if (y >= c.X) return s.X;
        if (y >= c.Y) return s.X + (s.Y - s.X) * ((c.X - y) / MathF.Max(c.X - c.Y, 1e-4f));
        if (y >= c.Z) return s.Y + (s.Z - s.Y) * ((c.Y - y) / MathF.Max(c.Y - c.Z, 1e-4f));
        if (y >= c.W) return s.Z + (s.W - s.Z) * ((c.Z - y) / MathF.Max(c.Z - c.W, 1e-4f));
        return s.W;
    }

    /// <summary>
    /// Horizon-map shadow for one caster set. Radius 0: dev.56's <c>clamp((c0 - (y + bias)) / minRamp, 0, 1)</c>.
    /// That ramp is exactly the point-sun test averaged over receivers <c>y + bias + u * minRamp</c>, u in [0, 1]; the
    /// disc takes the same average at its midpoint quarters (u = 1/4 and 3/4), keeping the 3-4 block minimum softness
    /// against 8-block cell steps without reaching below <c>y + bias</c> (centring it there shadowed flat ground).
    /// </summary>
    internal static float EvaluateHorizonDiscShadow(
        Vector4 ceilings, Vector4 slopes, float y, float bias, float minRamp, float alphaRad, float radiusRad)
    {
        if (!(radiusRad > 0f))
            return Math.Clamp((ceilings.X - (y + bias)) / minRamp, 0f, 1f);
        float yc = y + bias;
        float lo = DiscShadowFromRise(BlockerRise(ceilings, slopes, yc + 0.25f * minRamp), alphaRad, radiusRad);
        float hi = DiscShadowFromRise(BlockerRise(ceilings, slopes, yc + 0.75f * minRamp), alphaRad, radiusRad);
        return 0.5f * (lo + hi);
    }

    /// <summary>
    /// Coarse-fallback disc shadow for one height sample <paramref name="along"/> blocks sunward: the blocker rise
    /// from the ray base (<c>y + 1.5</c>) at the quarter points of dev.56's 6-block ramp (+1.5 and +4.5), which lies
    /// wholly above the base.
    /// </summary>
    internal static float CoarseDiscShadow(float land, float rayBase, float along, float alphaRad, float radiusRad) =>
        0.5f * (DiscShadowFromRise((land - (rayBase + 1.5f)) / along, alphaRad, radiusRad)
            + DiscShadowFromRise((land - (rayBase + 4.5f)) / along, alphaRad, radiusRad));

    /// <summary>dev.56's coarse ladder step: <c>clamp((land - (rayBase + rise * along)) / 6, 0, 1)</c>.</summary>
    internal static float CoarsePointShadow(float land, float rayBase, float along, float sunRise) =>
        Math.Clamp((land - (rayBase + sunRise * along)) / 6f, 0f, 1f);

    /// <summary>
    /// Tracks an explicit sun-disc slider edit inside the settings dialog against an active chat session
    /// override (<c>.dlshadows sundisc on|off</c>): moving the slider (or resetting Shadow defaults) clears
    /// the override for live preview and on Save, while Cancel restores the exact previous override, and
    /// editing unrelated settings leaves the chat override intact.
    /// </summary>
    internal struct SunDiscEditorSession
    {
        readonly float? initialOverrideDeg;
        bool edited;

        internal SunDiscEditorSession(float? initialOverrideDeg)
        {
            this.initialOverrideDeg = initialOverrideDeg;
            edited = false;
        }

        internal readonly bool Edited => edited;

        internal void MarkEdited() => edited = true;

        internal readonly float? PreviewOverride() => edited ? null : initialOverrideDeg;

        internal readonly float? SaveOverride() => edited ? null : initialOverrideDeg;

        internal readonly float? CancelOverride() => initialOverrideDeg;
    }
}
