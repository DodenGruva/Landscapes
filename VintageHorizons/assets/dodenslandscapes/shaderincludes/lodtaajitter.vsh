// Shared distant anti-aliasing sub-pixel vertex jitter (0.5.5-dev.33).
// Included by lodterrainbody.vsh and all three packed depth-prepass vertex shaders so
// GL_EQUAL colour and depth passes execute identical clip-space arithmetic.
// Solid terrain (faces 0..5) uses solid-reach thresholds so it stays un-nudged across
// the vanilla chunk handoff while foliage sheets and markers (faces 6..7) keep SeamReach.
void vhApplyTaaJitter(inout vec4 clipPos, bool isSolid)
{
    if (vhTaaBlockScale > 0.0 && clipPos.w > 0.0)
    {
        float vhStart = isSolid ? vhTaaSolidStartPixels : vhTaaStartPixels;
        float vhFull = isSolid ? vhTaaSolidFullPixels : vhTaaFullPixels;
        float vhBlockPixels = vhTaaBlockScale / clipPos.w;
        float vhTaaWeight = clamp((vhStart - vhBlockPixels)
            / max(vhStart - vhFull, 0.001), 0.0, 1.0);
        clipPos.xy += vec2(vhTaaJitterX, vhTaaJitterY) * (vhTaaWeight * clipPos.w);
    }
}
