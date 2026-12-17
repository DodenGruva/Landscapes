// Underwater darkening for this mod's own shaders, from an exact picture of where water is.
// Include after fogandlight.fsh and underwatereffects.fsh.
//
// The engine's helpers read its quarter-resolution liquid depth, blurred. Even resolved by
// majority (lodwaterresolve.fsh) that leaves a rim one quarter texel wide at every shore, and
// cached ground under a false rim also loses its atmospheric fog, so at distance it reads as a
// clear, dark spot in the haze. Here cached water comes from the full-resolution image it was
// resolved from, and vanilla water from the quarter snapshot taken before cached water was
// added, filtered as the engine filters its own. The formulas are the engine's, unchanged.

// Immutable vanilla-only depth, never the attached liquid-depth destination. The depth
// and OIT surface passes both read the same snapshot so a clear boundary pixel cannot get
// cached murk coverage without the cached surface that belongs over it.
uniform sampler2D vanillaWaterDepth;
// Cached water at the primary framebuffer's size, 1.0 where there is none.
uniform sampler2D vhCachedWaterDepth;
// 1 when both images belong to this frame; 0 falls back to the engine's helpers.
uniform int vhExactWaterDepth;
// 1 when a hardware GL_LINEAR sampler object is bound on vanillaWaterDepth.
uniform int vhVanillaWaterLinear;
// 1 when cached water drew into vhCachedWaterDepth this frame; 0 means every texel is 1.0.
uniform int vhCachedWaterHasCoverage;

// The quarter snapshot at this full-resolution pixel, bilinear as the engine reads liquidDepth.
// Uses hardware bilinear when a linear sampler object overrides the nearest texture filter;
// falls back to 4-tap texelFetch otherwise so callers without sampler objects stay exact.
float vhVanillaWaterDepthAt(vec2 pixel)
{
    vec2 fullSize = vec2(textureSize(vhCachedWaterDepth, 0));
    float d;
    if (vhVanillaWaterLinear == 1)
    {
        d = textureLod(vanillaWaterDepth, pixel / fullSize, 0.0).r;
    }
    else
    {
        ivec2 size = textureSize(vanillaWaterDepth, 0);
        vec2 q = pixel * vec2(size) / fullSize - 0.5;
        ivec2 i = ivec2(floor(q));
        vec2 f = q - floor(q);
        ivec2 last = size - ivec2(1);
        float a = texelFetch(vanillaWaterDepth, clamp(i, ivec2(0), last), 0).r;
        float b = texelFetch(vanillaWaterDepth, clamp(i + ivec2(1, 0), ivec2(0), last), 0).r;
        float c = texelFetch(vanillaWaterDepth, clamp(i + ivec2(0, 1), ivec2(0), last), 0).r;
        float e = texelFetch(vanillaWaterDepth, clamp(i + ivec2(1, 1), ivec2(0), last), 0).r;
        d = mix(mix(a, b, f.x), mix(c, e, f.x), f.y);
    }
    // At the vanilla-to-LOD water junction, vanillaWaterDepth holds 1.0 on the cached side
    // so filtering it alone blends water depth toward 1.0 and pushes ldepth behind the seabed.
    // Whenever any texel in the 2x2 vanilla footprint holds water (d < 1.0), read the combined
    // and repaired liquidDepth instead so the junction stays seamless while distant cached
    // shores (where d == 1.0) keep exact full-resolution cached water depth.
    if (d < 1.0)
    {
        d = textureLod(liquidDepth, pixel / frameSize.xy, 0.0).r;
    }
    return d;
}

float vhLiquidDepthAt(vec2 pixel)
{
    if (vhCachedWaterHasCoverage == 0) return vhVanillaWaterDepthAt(pixel);
    ivec2 last = textureSize(vhCachedWaterDepth, 0) - ivec2(1);
    float cached = texelFetch(vhCachedWaterDepth, clamp(ivec2(pixel), ivec2(0), last), 0).r;
    return min(vhVanillaWaterDepthAt(pixel), cached);
}

// Vanilla Camera.ZFar is 3000.0; fogandlight.fsh's linearDepth() returns eyeDepth / zFar.
// Rescaling depth differences by zFar / 3000.0 keeps underwater murkiness and shore foam at
// vanilla's true block depth regardless of extended LOD/Farseer far planes.
// 1 = normalized to vanilla 3000 (default); 0 = legacy unscaled A/B (.dlwater depthscale off).
const float VH_VANILLA_ZFAR = 3000.0;
uniform int vhWaterDepthNorm = 1;

// underwatereffects.fsh's getUnderwaterMurkiness, reading the exact picture (or falling back to
// liquidDepth) with both paths normalized to vanilla's 3000-block reference far plane.
float vhUnderwaterMurkiness()
{
    if (cameraUnderwater > 0.7) return 0.0;
    float ldepth;
    if (vhExactWaterDepth == 0)
    {
        ldepth = linearDepth(max(
            texture(liquidDepth, gl_FragCoord.xy / frameSize.xy).r,
            texture(liquidDepth, (gl_FragCoord.xy + vec2(0.0, 3.0)) / frameSize.xy).r));
    }
    else
    {
        float d0 = vhLiquidDepthAt(gl_FragCoord.xy);
        if (d0 >= 1.0) return 0.0;
        ldepth = linearDepth(max(
            d0,
            vhLiquidDepthAt(gl_FragCoord.xy + vec2(0.0, 3.0))));
    }
    float fdepth = linearDepth(gl_FragCoord.z);
    float depthScale = vhWaterDepthNorm != 0 ? zFar / VH_VANILLA_ZFAR : 1.0;
    return clamp(max(0.0, fdepth - ldepth) * (350.0 * depthScale), 0.0, 1.0);
}

// underwatereffects.fsh's getSkyMurkiness, reading the exact picture.
float vhSkyMurkiness()
{
    if (vhExactWaterDepth == 0) return getSkyMurkiness();
    if (cameraUnderwater > 0.7) return 0.0;
    float ldepth1 = linearDepth(vhLiquidDepthAt(gl_FragCoord.xy));
    float ldepth2 = linearDepth(vhLiquidDepthAt(gl_FragCoord.xy + vec2(0.0, 3.0)));
    float ldepth3 = linearDepth(vhLiquidDepthAt(gl_FragCoord.xy + vec2(0.0, 6.0)));
    return 1.0 - (ldepth1 + ldepth2 + ldepth3) / 3.0;
}
