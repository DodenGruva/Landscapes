#version 330 core

// Pre-baked 1-tap Horizon Mountain Shadow Map (0.5.3-dev.59, refined dev.60, dual-channel RG16
// 0.5.4-dev.15, two-layer four-knot sun-disc array 0.5.4-dev.57).
// Sweeps the bare-earth coarse 8-block terrain peak field (1024x1024 wrapping ring, 8192x8192
// blocks) at matching 1024x1024 resolution with exact texelFetch reads, preserving 100% of sharp
// alpine peak elevation and twin-peak silhouettes out to 2560 blocks. Because trees, bushes and
// trunks are excluded from vhHeightField, the bake is world-space-invariant and runs only on sun
// shift, 256-block camera travel, or throttled terrain uploads -- 0 ms on steady frames.
//
// Sun-disc penumbra (0.5.4-dev.57): a 1024x1024x2 RGBA16 array written in one MRT pass. Each layer holds
// four ceilings C(s_k) = max_t(h - s_k * t) at the four ascending knot slopes vhHorizonSlopes (evenly
// spaced in angle over the apparent sun disc, padded; see HorizonSunDiscMath). Consumers invert them in
// slope to a blocker elevation and take the disc's visible area. With the point sun (radius 0) every knot
// is dev.56's single shadow-sun slope, so .x of each layer is exactly dev.56's R (far) and G (full).
//
// Layer layout (invariants: full >= far per knot, and x >= y >= z >= w within each layer):
//   layer 0 = far ceilings (t >= 48 blocks, +4 block half-cell bias), used inside the 3D shadow map so
//       crisp 1-block 3D shadows stay untouched by 8-block coarse cells.
//   layer 1 = full ceilings (t >= 8 blocks, unbiased t), blended in across the 3D shadow fade band and
//       used beyond 480 blocks (or when the 3D map is off) so steep upper mountain domes past
//       480 blocks keep self-shadowing right up to their summit crest.
uniform sampler2D vhHeightField;
uniform vec2 vhSunDir;
uniform vec4 vhHorizonSlopes;
uniform vec2 vhWrapUv;
uniform float vhSpanBlocks;
uniform float vhReachBlocks;

layout(location = 0) out vec4 outFar;
layout(location = 1) out vec4 outFull;

void main()
{
    vec2 uv = gl_FragCoord.xy / 1024.0;
    vec2 relUv = fract(uv - vhWrapUv + 0.5) - 0.5;
    vec2 relPos = relUv * vhSpanBlocks;
    if (max(abs(relPos.x), abs(relPos.y)) > vhReachBlocks)
    {
        outFar = vec4(0.0);
        outFull = vec4(0.0);
        return;
    }

    vec2 cellCenter = gl_FragCoord.xy;
    vec2 sunTexelsPerBlock = vhSunDir * (1024.0 / vhSpanBlocks);

    // Exact 8-block (1-texel) steps starting at t = 8 (cell centers: 8, 16, 24, 32, 40, 48, ...)
    // to 1024 blocks and 16-block steps to 2560 blocks catch narrow alpine spires and immediate
    // upper-ridge crests without skipping peaks. Only the far set (t >= 48) applies the +4 block
    // half-cell bias so 8-block max cells cannot overshoot crisp 1-block 3D shadow tips inside
    // 400 blocks; the full set (t >= 8) uses exact t so upper mountain crests beyond 480 blocks
    // stay shadowed (0.5.4-dev.19). One texelFetch per step feeds all eight maxes. Every knot keeps
    // its own 384-block climb cap; the loop ends only once the shallowest knot passes it.
    vec4 farCeil = vec4(0.0);
    vec4 fullCeil = vec4(0.0);
    float t = 8.0;
    for (int step = 0; step < 230; step++)
    {
        if (vhHorizonSlopes.x * t > 384.0) break;

        vec2 atPos = relPos + vhSunDir * t;
        if (max(abs(atPos.x), abs(atPos.y)) > vhReachBlocks) break;

        ivec2 sampleCell = ivec2(floor(cellCenter + sunTexelsPerBlock * t)) & 1023;
        float h = texelFetch(vhHeightField, sampleCell, 0).r * 4096.0;
        vec4 climbFull = vhHorizonSlopes * t;
        fullCeil = mix(fullCeil, max(fullCeil, vec4(h) - climbFull), lessThanEqual(climbFull, vec4(384.0)));
        if (t >= 48.0)
        {
            vec4 climbFar = vhHorizonSlopes * (t + 4.0);
            farCeil = mix(farCeil, max(farCeil, vec4(h) - climbFar), lessThanEqual(climbFar, vec4(384.0)));
        }

        t += t < 1024.0 ? 8.0 : 16.0;
        if (t > 2560.0) break;
    }

    // Steeper knots only lose samples and climb faster, so these hold already; enforce them exactly.
    farCeil.y = min(farCeil.y, farCeil.x);
    farCeil.z = min(farCeil.z, farCeil.y);
    farCeil.w = min(farCeil.w, farCeil.z);
    fullCeil.y = min(fullCeil.y, fullCeil.x);
    fullCeil.z = min(fullCeil.z, fullCeil.y);
    fullCeil.w = min(fullCeil.w, fullCeil.z);
    fullCeil = max(fullCeil, farCeil);

    outFar = clamp(farCeil / 4096.0, 0.0, 1.0);
    outFull = clamp(fullCeil / 4096.0, 0.0, 1.0);
}
