#version 330 core

// Pre-baked 1-tap Horizon Mountain Shadow Map (0.5.3-dev.59).
// Marches toward the sun across the coarse 8-block terrain height field (8192x8192 wrapping ring)
// at 512x512 (16-block cells), recording the highest sun-blocking terrain ceiling per cell out to
// 2560 blocks. Runs only when the sun moves, the 3D shadow center recenters, or terrain uploads;
// terrain and vanilla shaders replace their multi-step coarse raymarch loop with one bilinear read.
uniform sampler2D vhHeightField;
uniform vec2 vhSunDir;
uniform float vhSunRise;
uniform vec2 vhWrapUv;
uniform float vhSpanBlocks;
uniform float vhReachBlocks;
uniform int vhUse3dMap;
uniform vec2 vhLodCenterRel;
uniform float vhInnerSkip;
uniform float vhCasterSkip;

layout(location = 0) out vec4 outColor;

void main()
{
    vec2 uv = gl_FragCoord.xy / 512.0;
    vec2 relUv = fract(uv - vhWrapUv + 0.5) - 0.5;
    vec2 relPos = relUv * vhSpanBlocks;
    if (max(abs(relPos.x), abs(relPos.y)) > vhReachBlocks)
    {
        outColor = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    vec2 fromLod = relPos - vhLodCenterRel;
    bool recvOutside = vhUse3dMap == 0 || dot(fromLod, fromLod) > vhInnerSkip * vhInnerSkip;
    float casterSkipSq = vhCasterSkip * vhCasterSkip;
    vec2 sunUvPerBlock = vhSunDir / vhSpanBlocks;

    // Start at 32 blocks when the 3D map owns near detail (filtering small near bumps/trees) or
    // 16 blocks when running without the 3D map. Dense 16-block steps to 1536 blocks and 24-block
    // steps to 2560 blocks catch narrow alpine ridge crests without skipping peaks.
    float maxCeil = 0.0;
    float t = vhUse3dMap == 1 ? 32.0 : 16.0;
    for (int step = 0; step < 140; step++)
    {
        float climb = vhSunRise * t;
        if (climb > 384.0) break;

        vec2 atPos = relPos + vhSunDir * t;
        if (max(abs(atPos.x), abs(atPos.y)) > vhReachBlocks) break;

        if (recvOutside)
        {
            float h = textureLod(vhHeightField, uv + sunUvPerBlock * t, 0.0).r * 4096.0;
            maxCeil = max(maxCeil, h - climb);
        }
        else
        {
            vec2 casterFromLod = atPos - vhLodCenterRel;
            if (dot(casterFromLod, casterFromLod) > casterSkipSq)
            {
                float h = textureLod(vhHeightField, uv + sunUvPerBlock * t, 0.0).r * 4096.0;
                maxCeil = max(maxCeil, h - climb);
            }
        }

        t += t < 1536.0 ? 16.0 : 24.0;
        if (t > 2560.0) break;
    }

    outColor = vec4(clamp(maxCeil / 4096.0, 0.0, 1.0), 0.0, 0.0, 1.0);
}
