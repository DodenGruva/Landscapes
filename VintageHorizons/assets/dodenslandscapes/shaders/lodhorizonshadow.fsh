#version 330 core

// Pre-baked 1-tap dual-channel Horizon Mountain Shadow Map (0.5.3-dev.59, refined dev.60,
// dual-channel RG16 0.5.4-dev.15).
// Sweeps the bare-earth coarse 8-block terrain peak field (1024x1024 wrapping ring, 8192x8192
// blocks) at matching 1024x1024 resolution with exact texelFetch reads, preserving 100% of sharp
// alpine peak elevation and twin-peak silhouettes out to 2560 blocks. Because trees, bushes and
// trunks are excluded from vhHeightField, the bake is world-space-invariant and runs only on sun
// shift, 256-block camera travel, or throttled terrain uploads -- 0 ms on steady frames.
//
// Channel layout (invariant: G >= R everywhere):
//   R = far ceiling (t >= 48 blocks, +4 block half-cell bias), used inside the 3D shadow map so
//       crisp 1-block 3D shadows stay untouched by 8-block coarse cells.
//   G = full ceiling (t >= 8 blocks, unbiased t), blended in across the 3D shadow fade band and
//       used beyond 480 blocks (or when the 3D map is off) so steep upper mountain domes past
//       480 blocks keep self-shadowing right up to their summit crest.
uniform sampler2D vhHeightField;
uniform vec2 vhSunDir;
uniform float vhSunRise;
uniform vec2 vhWrapUv;
uniform float vhSpanBlocks;
uniform float vhReachBlocks;

layout(location = 0) out vec4 outColor;

void main()
{
    vec2 uv = gl_FragCoord.xy / 1024.0;
    vec2 relUv = fract(uv - vhWrapUv + 0.5) - 0.5;
    vec2 relPos = relUv * vhSpanBlocks;
    if (max(abs(relPos.x), abs(relPos.y)) > vhReachBlocks)
    {
        outColor = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    vec2 cellCenter = gl_FragCoord.xy;
    vec2 sunTexelsPerBlock = vhSunDir * (1024.0 / vhSpanBlocks);

    // Exact 8-block (1-texel) steps starting at t = 8 (cell centers: 8, 16, 24, 32, 40, 48, ...)
    // to 1024 blocks and 16-block steps to 2560 blocks catch narrow alpine spires and immediate
    // upper-ridge crests without skipping peaks. Only farCeil (R, t >= 48) applies the +4 block
    // half-cell bias so 8-block max cells cannot overshoot crisp 1-block 3D shadow tips inside
    // 400 blocks; fullCeil (G, t >= 8) uses exact t so upper mountain crests beyond 480 blocks
    // stay shadowed (0.5.4-dev.19). Both keep the 384-block vertical climb cap independently so
    // farCeil stays bit-identical while fullCeil never truncates early (G >= R everywhere).
    float farCeil = 0.0;
    float fullCeil = 0.0;
    float t = 8.0;
    for (int step = 0; step < 230; step++)
    {
        float climbFull = vhSunRise * t;
        if (climbFull > 384.0) break;

        vec2 atPos = relPos + vhSunDir * t;
        if (max(abs(atPos.x), abs(atPos.y)) > vhReachBlocks) break;

        ivec2 sampleCell = ivec2(floor(cellCenter + sunTexelsPerBlock * t)) & 1023;
        float h = texelFetch(vhHeightField, sampleCell, 0).r * 4096.0;
        fullCeil = max(fullCeil, h - climbFull);
        if (t >= 48.0)
        {
            float climbFar = vhSunRise * (t + 4.0);
            if (climbFar <= 384.0) farCeil = max(farCeil, h - climbFar);
        }

        t += t < 1024.0 ? 8.0 : 16.0;
        if (t > 2560.0) break;
    }

    outColor = vec4(clamp(farCeil / 4096.0, 0.0, 1.0), clamp(fullCeil / 4096.0, 0.0, 1.0), 0.0, 1.0);
}
