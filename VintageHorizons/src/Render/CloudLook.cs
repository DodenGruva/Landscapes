namespace VintageHorizons.Render;

/// <summary>
/// The look of far cloud shadows, rain clouds, rain shafts, terrain shadows and distance haze: the
/// dials on Developer > Clouds and > Haze and the numbers `.dlclouds shadowdepth|seamfade|raintone|
/// raindensity|rainclouds|stormcoverage|stormthickness|stormdarkening|terrainshadows|smallshadows|
/// haze|hazedistance` set. Saved in the config.
/// </summary>
/// <param name="ShadowDepth">How much light a fully covering cloud takes while the sun is up, 0-1.</param>
/// <param name="ShadowSeamFade">How much of the shadow fades out across the seam band toward vanilla
/// terrain, 0-1. 0 keeps it to the seam: fading it made shaded ground brighten as the player came
/// near, then darken again once vanilla took over (owner, 2026-11-17).</param>
/// <param name="RainTone">Rain's brightness as a share of the cloud above it, 0-1.5.</param>
/// <param name="RainDensity">How thick the rain is, 1 the default, 0-4.</param>
/// <param name="RainClouds">Master strength for the source clouds above rain, snow, and hail, 0-1.</param>
/// <param name="TerrainShadows">How much light land and forests take from the ground they shade
/// (<see cref="LodShadowHeightField"/>), 0 off, 0-1.</param>
/// <param name="SmallShadows">Small terrain shadows' share of that: small hills and trees within
/// level 0 (the fine map), 0 off, 0-1.</param>
/// <param name="HazeStrength">How far distance haze goes toward the haze colour at the very horizon,
/// 0 off, 0-1 (dev.20).</param>
/// <param name="HazeDistanceKm">How quickly it builds: past the vanilla edge, the distance in
/// kilometres at which it has reached about two thirds of its strength, 0.5-16.</param>
/// <param name="StormCoverage">Strength of the opacity floor for clouds above precipitation, 0-1.</param>
/// <param name="StormThickness">Strength of the thickness and shape response above precipitation, 0-1.</param>
/// <param name="StormDarkening">Strength of the brightness reduction above precipitation, 0-1.</param>
internal sealed record CloudLook(float ShadowDepth, float ShadowSeamFade, float RainTone, float RainDensity,
    float RainClouds, float TerrainShadows, float SmallShadows, float HazeStrength, float HazeDistanceKm,
    float StormCoverage, float StormThickness, float StormDarkening)
{
    /// <summary>Shadow depth 0.55 and rain tone 0.35 are the owner's own, set by hand against his reference screenshots (2026-11-17).</summary>
    internal static readonly CloudLook Default = new(0.55f, 0f, 0.35f, 1f, 1f, 0.6f, 1f, 0.6f, 3f, 1f, 1f, 1f);

    internal CloudLook Normalize() => new(
        Math.Clamp(ShadowDepth, 0f, 1f), Math.Clamp(ShadowSeamFade, 0f, 1f), Math.Clamp(RainTone, 0f, 1.5f),
        Math.Clamp(RainDensity, 0f, 4f), Math.Clamp(RainClouds, 0f, 1f), Math.Clamp(TerrainShadows, 0f, 1f),
        Math.Clamp(SmallShadows, 0f, 1f), Math.Clamp(HazeStrength, 0f, 1f), Math.Clamp(HazeDistanceKm, 0.5f, 16f),
        Math.Clamp(StormCoverage, 0f, 1f), Math.Clamp(StormThickness, 0f, 1f), Math.Clamp(StormDarkening, 0f, 1f));

    /// <summary>The cloud and shadow dials back to their defaults, the haze left as it is.</summary>
    internal CloudLook WithCloudDefaults() =>
        Default with { HazeStrength = HazeStrength, HazeDistanceKm = HazeDistanceKm };

    /// <summary>The haze dials back to their defaults, everything else left as it is.</summary>
    internal CloudLook WithHazeDefaults() =>
        this with { HazeStrength = Default.HazeStrength, HazeDistanceKm = Default.HazeDistanceKm };
}
