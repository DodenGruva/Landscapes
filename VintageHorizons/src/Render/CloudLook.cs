namespace VintageHorizons.Render;

/// <summary>
/// The look of far cloud shadows and rain shafts (0.5.3-dev.15): the dials on Developer > Clouds and
/// the numbers `.dlclouds shadowdepth|seamfade|raintone|raindensity|rainedge` set. Saved in the config.
/// </summary>
/// <param name="ShadowDepth">How much light a fully covering cloud takes while the sun is up, 0-1.</param>
/// <param name="ShadowSeamFade">How much of the shadow fades out across the seam band toward vanilla
/// terrain, 0-1. 0 keeps it to the seam: fading it made shaded ground brighten as the player came
/// near, then darken again once vanilla took over (owner, 2026-11-17).</param>
/// <param name="RainTone">Rain's brightness as a share of the cloud above it, 0-1.5.</param>
/// <param name="RainDensity">How thick the rain is, 1 the default, 0-4.</param>
/// <param name="RainEdgeSoftness">How gradually a curtain's sides fade, 0 sharp to 1 soft.</param>
internal sealed record CloudLook(float ShadowDepth, float ShadowSeamFade, float RainTone, float RainDensity,
    float RainEdgeSoftness)
{
    /// <summary>
    /// Shadow depth 0.55 and rain tone 0.35 are the owner's own, set by hand against Ghostchunks'
    /// storm (2026-11-17); the edge softness is the first guess at "a curtain, not a fog".
    /// </summary>
    internal static readonly CloudLook Default = new(0.55f, 0f, 0.35f, 1f, 0.2f);

    internal CloudLook Normalize() => new(
        Math.Clamp(ShadowDepth, 0f, 1f), Math.Clamp(ShadowSeamFade, 0f, 1f), Math.Clamp(RainTone, 0f, 1.5f),
        Math.Clamp(RainDensity, 0f, 4f), Math.Clamp(RainEdgeSoftness, 0f, 1f));
}
