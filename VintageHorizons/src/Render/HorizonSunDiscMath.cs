using System.Numerics;

namespace VintageHorizons.Render;

/// <summary>
/// Sun-disc angular penumbra for distant ridge shadows (0.5.4-dev.57; two-blocker <c>(H, d)</c> horizon map
/// and flat-topped square sun profile in 0.5.4-dev.58). In disc mode (radius &gt; 0) the horizon mountain shadow
/// map bakes two actual blocker <c>(height, distance)</c> pairs per cell, normalized by 4096 in <c>RGBA16</c>:
/// pair 1 (<c>.xy</c>) maximizes blocker slope from ground (<c>h0 + d0</c>), and pair 2 (<c>.zw</c>) maximizes
/// <c>h - 0.005 * d</c> across the sweep so tall distant ridges, upper fog crests, and lower sub-cell slopes all
/// evaluate <c>atan(max(0, (H - y) / d))</c> directly against the receiver's actual height <c>y</c>. Because
/// the baked blockers depend only on horizontal azimuth, neither sun elevation changes nor slider tweaks within
/// <c>[0.01, 3.5]</c> trigger a rebake, and bilinear filtering of <c>(H, d)</c> stays a convex combination of
/// corner slopes. Radius 0 keeps dev.56's single-slope ceiling bake in <c>.x</c> for bit-identical A/B parity.
/// Kept free of OpenGL so checks can drive it; the GLSL copies (<c>vhDiscBlockerAngle</c>,
/// <c>vhSampleHorizonShadow</c>) mirror it line for line.
/// </summary>
internal static class HorizonSunDiscMath
{
    /// <summary>
    /// Exact angular half-height of the game's bright sun square (<c>sun.png</c> 98/256 core at
    /// <c>sunScale = 0.04</c> and quad distance <c>50 - 128 * 0.04 = 44.88</c> gives <c>atan(1.96/44.88) = 2.501 deg</c>).
    /// </summary>
    internal const float DefaultSunDiscRadiusDeg = 2.5f;

    /// <summary>Upper slider limit (covers the bright inner halo of <c>sun.png</c> out to ~3.26 deg).</summary>
    internal const float MaxSunDiscRadiusDeg = 3.5f;

    /// <summary>Smallest positive radius that stays in disc mode (below this snaps to 0 so bake and shader never disagree).</summary>
    internal const float MinPositiveRadiusDeg = 0.01f;

    /// <summary>Ground-aligned height offset for pair 1 selection: far lower quarter-point (1 + 0.25*4) and full ramp midpoint (0.5 + 0.5*3).</summary>
    internal const float GroundOffsetBlocks = 2f;

    /// <summary>Shallow (~0.29 deg) and medium (~1.43 deg) reference slopes for pair 2 (<c>max(h - s * d)</c>) and duplicate-slot fallback.</summary>
    internal const float Pair2ReferenceSlope = 0.005f;
    internal const float Pair3FallbackSlope = 0.025f;

    /// <summary>Minimum normalized distance (<c>d / 4096</c>, ~0.82 blocks) below which a slot is treated as empty.</summary>
    internal const float MinEncodedDistance = 0.0002f;

    /// <summary>Below this visible flat-horizon area the 0/0 limit applies.</summary>
    internal const float FlatAreaEpsilon = 1e-4f;

    /// <summary>A blocker above this elevation (radians) counts as a ridge in the 0/0 limit.</summary>
    internal const float BlockerAngleEpsilon = 1e-5f;

    const float RadToDeg = 180f / MathF.PI;

    /// <summary>Saved dial clamp: non-finite resets to the default, sub-threshold positive snaps to 0, otherwise 0.01 .. 3.5 deg.</summary>
    internal static float NormalizeRadiusDeg(float radiusDeg)
    {
        if (!float.IsFinite(radiusDeg)) return DefaultSunDiscRadiusDeg;
        float clamped = Math.Clamp(radiusDeg, 0f, MaxSunDiscRadiusDeg);
        return clamped < MinPositiveRadiusDeg ? 0f : clamped;
    }

    /// <summary>
    /// Radius (degrees) uploaded in <c>vhSunDiscParams.y</c> so the shader's decoder always matches the currently
    /// published horizon map format even across a transient slider/command toggle before the next <c>PrepareFrame</c> rebake.
    /// </summary>
    internal static float UniformRadiusDeg(bool mapReady, bool bakedDiscMode, float liveRadiusDeg, float lastDiscRadiusDeg)
    {
        float live = NormalizeRadiusDeg(liveRadiusDeg);
        if (!mapReady) return live;
        if (!bakedDiscMode) return 0f;
        if (live > 0f) return live;
        float fallback = NormalizeRadiusDeg(lastDiscRadiusDeg);
        return fallback > 0f ? fallback : DefaultSunDiscRadiusDeg;
    }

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

    /// <summary>Whether the requested radius selects the height-indexed disc bake (true) or dev.56's point-sun ceiling bake (false).</summary>
    internal static bool IsDiscMode(float radiusDeg) => NormalizeRadiusDeg(radiusDeg) > 0f;

    /// <summary>
    /// Invalidations that must rebuild this frame and are never deferred: unbuilt map, bake-sun mode change
    /// (low-sun shadow sun vs raw sun), or switching between point-sun (0) and disc (&gt; 0) modes. Changing the
    /// radius within <c>(0, 3.5]</c> or changing sun elevation alone never requires a rebuild.
    /// </summary>
    internal static bool MustRebuildNow(
        bool valid, bool cachedLowSunBake, bool lowSunBake, bool cachedDiscMode, bool discMode) =>
        !valid || cachedLowSunBake != lowSunBake || cachedDiscMode != discMode;

    /// <summary>
    /// Whether a valid horizon bake can be kept: no <see cref="MustRebuildNow"/> invalidation, the sun direction
    /// within <see cref="LodShadowMapMath.SunDotThreshold"/> (normalized XZ azimuth in disc mode, 3D bake sun in
    /// point mode), the camera within its recentre distance and no due height upload.
    /// </summary>
    internal static bool CanReuseHorizonBake(
        bool valid, bool cachedLowSunBake, bool lowSunBake, bool cachedDiscMode, bool discMode,
        float sunDot, bool camMoved, bool heightsDirty) =>
        !MustRebuildNow(valid, cachedLowSunBake, lowSunBake, cachedDiscMode, discMode)
        && !(sunDot < LodShadowMapMath.SunDotThreshold) && !camMoved && !heightsDirty;

    /// <summary>Choose the build key: a horizontal unit azimuth in disc mode, or a 3D unit sun in point mode.</summary>
    internal static Vector3 ChooseBuildSun(
        Vector3 live, Vector3 baked, bool valid, bool cachedLowSunBake, bool lowSunBake,
        bool cachedDiscMode, bool discMode, float sunDot) =>
        !MustRebuildNow(valid, cachedLowSunBake, lowSunBake, cachedDiscMode, discMode)
        && !(sunDot < LodShadowMapMath.SunDotThreshold) ? baked : live;

    /// <summary>
    /// Fraction of the game's level flat-topped square sun above a horizontal line at <c>u</c> half-heights
    /// from its centre (<c>prepareSunMat</c> uses pure yaw-then-pitch with zero roll, so the top edge stays
    /// parallel to the horizon).
    /// </summary>
    internal static float DiscAreaAbove(float u) => Math.Clamp(0.5f - 0.5f * u, 0f, 1f);

    /// <summary>
    /// Added mountain shadow (0 lit .. 1 dark) for a blocker at elevation angle <paramref name="thetaRad"/>:
    /// the part of the sun square visible above a flat horizon that the blocker hides. With the sun fully
    /// below the horizon it is the limit, 1 for any ridge and 0 otherwise.
    /// </summary>
    internal static float DiscShadowFromAngle(float thetaRad, float alphaRad, float radiusRad)
    {
        float aFlat = DiscAreaAbove(-alphaRad / radiusRad);
        if (aFlat <= FlatAreaEpsilon) return thetaRad > BlockerAngleEpsilon ? 1f : 0f;
        float aRidge = DiscAreaAbove((thetaRad - alphaRad) / radiusRad);
        return Math.Clamp((aFlat - aRidge) / aFlat, 0f, 1f);
    }

    /// <summary>Added mountain shadow from a blocker slope <paramref name="rise"/> (used by the coarse fallback).</summary>
    internal static float DiscShadowFromRise(float rise, float alphaRad, float radiusRad) =>
        DiscShadowFromAngle(MathF.Atan(rise), alphaRad, radiusRad);

    /// <summary>
    /// Packs two blocker <c>(height, distance)</c> pairs (in blocks) into the normalized <c>RGBA16</c> texel
    /// layout written by <c>lodhorizonshadow.fsh</c> (<c>(H1, d1, H2, d2) / 4096</c>).
    /// </summary>
    internal static Vector4 EncodeBlockerTexel(float h1, float d1, float h2, float d2) => new(
        Math.Clamp(h1 / 4096f, 0f, 1f),
        Math.Clamp(d1 / 4096f, 0f, 1f),
        Math.Clamp(h2 / 4096f, 0f, 1f),
        Math.Clamp(d2 / 4096f, 0f, 1f));

    /// <summary>
    /// Evaluates the blocker elevation angle (radians) for receiver height <paramref name="y"/> from a baked
    /// two-blocker texel <c>(H1, d1, H2, d2) / 4096</c>: <c>atan(max(0, (H1 - y) / d1, (H2 - y) / d2))</c>.
    /// </summary>
    internal static float BlockerAngleFromTexel(Vector4 texel, float y)
    {
        float yNorm = y / 4096f;
        float s = 0f;
        if (texel.Y > MinEncodedDistance) s = MathF.Max(s, (texel.X - yNorm) / texel.Y);
        if (texel.W > MinEncodedDistance) s = MathF.Max(s, (texel.Z - yNorm) / texel.W);
        return MathF.Atan(s);
    }

    /// <summary>
    /// Horizon-map shadow for one caster set from the raw normalized texel <paramref name="texel"/>.
    /// Radius 0: dev.56's <c>clamp((texel.X * 4096 - (y + bias)) / minRamp, 0, 1)</c>.
    /// Radius &gt; 0: evaluates the two-blocker angle at <c>y + bias + {0.25, 0.75} * minRamp</c>.
    /// </summary>
    internal static float EvaluateHorizonDiscShadow(
        Vector4 texel, float y, float bias, float minRamp, float alphaRad, float radiusRad)
    {
        if (!(radiusRad > 0f))
            return Math.Clamp((texel.X * 4096f - (y + bias)) / minRamp, 0f, 1f);
        float yc = y + bias;
        float lo = DiscShadowFromAngle(BlockerAngleFromTexel(texel, yc + 0.25f * minRamp), alphaRad, radiusRad);
        float hi = DiscShadowFromAngle(BlockerAngleFromTexel(texel, yc + 0.75f * minRamp), alphaRad, radiusRad);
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
