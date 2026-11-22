#version 330 core

// Pre-baked 1-tap Horizon Mountain Shadow Map (0.5.3-dev.59, refined dev.60).
// Sweeps the bare-earth coarse 8-block terrain peak field (1024x1024 wrapping ring, 8192x8192
// blocks) at matching 1024x1024 resolution with exact texelFetch reads, preserving 100% of sharp
// alpine peak elevation and twin-peak silhouettes out to 2560 blocks. Because trees, bushes and
// trunks are excluded from vhHeightField, the sweep is world-space-invariant (no moving camera
// cutout around the 3D shadow map) and runs only on sun shift, 256-block camera travel, or
// throttled terrain uploads -- 0 ms on steady frames.
uniform sampler2D vhHeightField;
uniform vec2 vhSunDir;
uniform float vhSunRise;
uniform vec2 vhWrapUv;
uniform float vhSpanBlocks;
uniform float vhReachBlocks;
uniform int vhUse3dMap;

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

    // Start at 48 blocks when the 3D shadow map owns near detail (ignoring small nearby hills and
    // keeping crisp 1-block vanilla/3D shadows clean), or 16 blocks when running without the 3D
    // map. Exact 8-block (1-texel) steps to 1024 blocks and 16-block steps to 2560 blocks catch
    // narrow alpine spires without skipping peaks; the +4 block half-cell bias keeps 8-block max
    // cells from overshooting the 3D shadow map's 1-block tip.
    float maxCeil = 0.0;
    float t = vhUse3dMap == 1 ? 48.0 : 16.0;
    for (int step = 0; step < 230; step++)
    {
        float climb = vhSunRise * (t + 4.0);
        if (climb > 384.0) break;

        vec2 atPos = relPos + vhSunDir * t;
        if (max(abs(atPos.x), abs(atPos.y)) > vhReachBlocks) break;

        ivec2 sampleCell = ivec2(floor(cellCenter + sunTexelsPerBlock * t)) & 1023;
        float h = texelFetch(vhHeightField, sampleCell, 0).r * 4096.0;
        maxCeil = max(maxCeil, h - climb);

        t += t < 1024.0 ? 8.0 : 16.0;
        if (t > 2560.0) break;
    }

    outColor = vec4(clamp(maxCeil / 4096.0, 0.0, 1.0), 0.0, 0.0, 1.0);
}
