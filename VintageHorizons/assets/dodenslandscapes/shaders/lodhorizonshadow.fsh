#version 330 core

// Pre-baked 1-tap Horizon Mountain Shadow Map (0.5.3-dev.59, refined dev.60, dual-channel RG16
// 0.5.4-dev.15, two-layer RGBA16 array 0.5.4-dev.57, height-indexed exact blocker angles 0.5.4-dev.58).
// Sweeps the bare-earth coarse 8-block terrain peak field (1024x1024 wrapping ring, 8192x8192
// blocks) at matching 1024x1024 resolution with exact texelFetch reads, preserving 100% of sharp
// alpine peak elevation and twin-peak silhouettes out to 2560 blocks. Because trees, bushes and
// trunks are excluded from vhHeightField, the bake is world-space-invariant and runs only on sun
// shift, 256-block camera travel, or throttled terrain uploads -- 0 ms on steady frames.
//
// Two-layer MRT layout (1024x1024x2 RGBA16):
//   layer 0 = far set (t >= 48 blocks, +4 block half-cell bias), used inside the 3D shadow map so
//       crisp 1-block 3D shadows stay untouched by 8-block coarse cells.
//   layer 1 = full set (t >= 8 blocks, unbiased t), blended in across the 3D shadow fade band and
//       used beyond 480 blocks (or when the 3D map is off) so steep upper mountain domes past
//       480 blocks keep self-shadowing right up to their summit crest.
//
// Modes (selected by vhHorizonDiscMode):
//   0 (point sun, radius 0): exact dev.56 single-slope ceilings max_t(h - vhSunRise * t) / 4096 in .x
//       with the 384-block climb cap early-out, so `.dlshadows sundisc off` stays bit-identical to dev.56.
//   1 (sun-disc penumbra, radius > 0): three exact maximum blocker elevation angles atan(max_t((h - y_k) / t))
//       normalized by pi/2 in .xyz at height offsets h0 + (d0, 10, 40) (d0 = 2.0 far, 1.25 full), plus the
//       baked bare-earth reference height h0 / 4096 in .w. Depends only on horizontal azimuth vhSunDir (zero
//       elevation rebakes, zero slider rebakes, zero chord inflation on distant ridges).
uniform sampler2D vhHeightField;
uniform vec2 vhSunDir;
uniform float vhSunRise;
uniform int vhHorizonDiscMode;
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

    if (vhHorizonDiscMode == 0)
    {
        float farCeil = 0.0;
        float fullCeil = 0.0;
        float t = 8.0;
        for (int step = 0; step < 230; step++)
        {
            if (vhSunRise * t > 384.0) break;

            vec2 atPos = relPos + vhSunDir * t;
            if (max(abs(atPos.x), abs(atPos.y)) > vhReachBlocks) break;

            ivec2 sampleCell = ivec2(floor(cellCenter + sunTexelsPerBlock * t)) & 1023;
            float h = texelFetch(vhHeightField, sampleCell, 0).r * 4096.0;
            fullCeil = max(fullCeil, h - vhSunRise * t);
            if (t >= 48.0)
            {
                float climbFar = vhSunRise * (t + 4.0);
                if (climbFar <= 384.0)
                    farCeil = max(farCeil, h - climbFar);
            }

            t += t < 1024.0 ? 8.0 : 16.0;
            if (t > 2560.0) break;
        }

        fullCeil = max(fullCeil, farCeil);
        outFar = vec4(clamp(farCeil / 4096.0, 0.0, 1.0), 0.0, 0.0, 0.0);
        outFull = vec4(clamp(fullCeil / 4096.0, 0.0, 1.0), 0.0, 0.0, 0.0);
        return;
    }

    // Disc mode: bake two actual blocker (height, distance) pairs per cell in RGBA16 normalized by 4096.
    // Pair 1 (.xy) maximizes slope from ground (h0 + 2); pair 2 (.zw) maximizes (h - 0.005 * d) for tall distant
    // ridges, falling back to (h - 0.025 * d) when pair 1 and pair 2 pick the same ridge so mixed near/far
    // ridges (sub-cell slopes behind a lower ridge with a taller far mountain) keep both blockers.
    ivec2 selfCell = ivec2(floor(cellCenter)) & 1023;
    float h0 = texelFetch(vhHeightField, selfCell, 0).r * 4096.0;
    if (h0 <= 0.0)
    {
        outFar = vec4(0.0);
        outFull = vec4(0.0);
        return;
    }

    float baseY = h0 + 2.0;
    float farP1Slope = 0.0, farP1H = 0.0, farP1D = 0.0;
    float farP2Score = -1e9, farP2H = 0.0, farP2D = 0.0;
    float farP3Score = -1e9, farP3H = 0.0, farP3D = 0.0;
    float fullP1Slope = 0.0, fullP1H = 0.0, fullP1D = 0.0;
    float fullP2Score = -1e9, fullP2H = 0.0, fullP2D = 0.0;
    float fullP3Score = -1e9, fullP3H = 0.0, fullP3D = 0.0;
    float t = 8.0;
    for (int step = 0; step < 230; step++)
    {
        vec2 atPos = relPos + vhSunDir * t;
        if (max(abs(atPos.x), abs(atPos.y)) > vhReachBlocks) break;

        ivec2 sampleCell = ivec2(floor(cellCenter + sunTexelsPerBlock * t)) & 1023;
        float h = texelFetch(vhHeightField, sampleCell, 0).r * 4096.0;
        if (h > 0.0)
        {
            float sFull = (h - baseY) / t;
            if (sFull > fullP1Slope) { fullP1Slope = sFull; fullP1H = h; fullP1D = t; }
            float scFull = h - 0.005 * t;
            if (scFull > fullP2Score) { fullP2Score = scFull; fullP2H = h; fullP2D = t; }
            float scFull3 = h - 0.025 * t;
            if (scFull3 > fullP3Score) { fullP3Score = scFull3; fullP3H = h; fullP3D = t; }

            if (t >= 48.0)
            {
                float dFar = t + 4.0;
                float sFar = (h - baseY) / dFar;
                if (sFar > farP1Slope) { farP1Slope = sFar; farP1H = h; farP1D = dFar; }
                float scFar = h - 0.005 * dFar;
                if (scFar > farP2Score) { farP2Score = scFar; farP2H = h; farP2D = dFar; }
                float scFar3 = h - 0.025 * dFar;
                if (scFar3 > farP3Score) { farP3Score = scFar3; farP3H = h; farP3D = dFar; }
            }
        }

        t += t < 1024.0 ? 8.0 : 16.0;
        if (t > 2560.0) break;
    }

    if (farP1D <= 0.0) { farP1H = farP2H; farP1D = farP2D; }
    if (abs(farP1D - farP2D) < 1.0 && farP3D > 0.0) { farP2H = farP3H; farP2D = farP3D; }
    if (fullP1D <= 0.0) { fullP1H = fullP2H; fullP1D = fullP2D; }
    if (abs(fullP1D - fullP2D) < 1.0 && fullP3D > 0.0) { fullP2H = fullP3H; fullP2D = fullP3D; }
    outFar = clamp(vec4(farP1H, farP1D, farP2H, farP2D) / 4096.0, 0.0, 1.0);
    outFull = clamp(vec4(fullP1H, fullP1D, fullP2H, fullP2D) / 4096.0, 0.0, 1.0);
}
