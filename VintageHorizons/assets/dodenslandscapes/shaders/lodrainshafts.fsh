#version 330 core

// Rain shafts (0.5.3): grey veils hanging from distant rain clouds to the ground, where the
// game's own rain field says it rains (FarRainTable), under clouds the game's own cloud map says
// are there. Half resolution, like the seam fog: each pixel marches the ray of one texel of its
// 2x2 block, alternately the farthest and the nearest, and records that ray's length so
// lodrainupsample.fsh can rebuild full resolution without spreading rain across depth edges.
// Output is premultiplied: colour times opacity, and opacity.
//
// The medium lives below the cloud base and above the ground the ray ends on, from a little past
// the game's own rain particles out to the cloud grid's edge. Its density is the precipitation
// times how thick the cloud above is, so the rain hangs from the clouds' own shapes and starts at
// their base; faded in near the player and out at the grid's edge.
//
// The look is a soft grey curtain the land shows through (owner, 2026-11-17, from Ghostchunks'
// storm beside ours): about two thirds of the cloud base's brightness, neutral grey, at most most
// of the way opaque across a whole storm. dev.10-dev.12 cut the rain into separate columns with a
// 640/160-block cell pattern and a sharp threshold, and coloured it a quarter of the fog colour:
// that drew hard-edged dark boxes floating under thin cloud. Now nothing is thresholded: broad
// folds 160 blocks across vary the curtain softly, and striations 56 blocks across, stretched 420
// along the fall and leaning with the wind, scroll down so it reads as falling rain. Thin cloud
// rains nothing. Snow is paler and its grain softer.
//
// No per-pixel jitter: a dither fixed to screen pixels showed as a pattern that stayed on the
// screen while the world moved behind it (owner, dev.10; G348). Samples are evenly spaced along
// each ray, so a shortfall shows as smooth bands in the world instead of noise on the screen.

uniform sampler2D sceneDepth;
// RG per 50-block world tile, sampled linearly: precipitation 0-1, then the share that is snow.
uniform sampler2D rainTable;
// The game's volumetric cloud map, sampled linearly through a sampler object: r opacity, b and a
// the cloud slab's bottom and top in tiles above the cloud level.
uniform sampler2D cloudMap;
// The game's lit colour of each cloud tile, beside the map (cloudmap.fsh's second output), read
// with the same sampler; unread when cloudColourOk is 0, and the fog colour stands in.
uniform sampler2D cloudColour;
uniform int cloudColourOk;
// Rain's brightness as a share of the cloud above it (`.dlclouds raintone`).
uniform float rainTone;
// How gradually a curtain's sides fade, 0 sharp to 1 soft (`.dlclouds rainedge`). The game's rain
// field changes slowly across the land, so dev.13-dev.14's gentle ramps on it spread a curtain's
// side over hundreds of blocks and the rain read as a general fog (owner, dev.14).
uniform float rainEdgeSoftness;
uniform mat4 invProjection;
uniform mat4 invView;
// The camera's world height, and its world X and Z modulo the noise period (a whole number of
// noise cells), so the streaks stay put in the world without large coordinates in the shader.
uniform float cameraY;
uniform vec2 cameraNoiseXZ;
// Texel 0's near corner, camera-relative, its tile size in blocks and its width in tiles.
uniform vec2 rainOrigin;
uniform float rainTileBlocks;
uniform float rainWidth;
uniform vec2 cloudOrigin;
uniform float cloudTileBlocks;
uniform float cloudWidth;
uniform float cloudLevel;
// Where the shafts begin (beyond the game's rain particles), over how many blocks they fade in,
// and how far they reach (inside the cloud grid's own edge fade).
uniform float shaftStart;
uniform float shaftFade;
uniform float shaftReach;
uniform float shaftStrength;
// How far the streaks have fallen, integrated on the CPU and wrapped on a whole number of cells.
uniform float rainFall;
// Horizontal blocks per block of fall, from the wind where the player is.
uniform vec2 rainSlant;
uniform vec4 rgbaFogIn;
uniform float dayLight;

layout(location = 0) out vec4 outFog;
layout(location = 1) out float outDistance;

float vhRainHash(vec3 p)
{
    p = fract(p * 0.3183099 + vec3(0.71, 0.113, 0.419));
    p *= 17.0;
    return fract(p.x * p.y * p.z * (p.x + p.y + p.z));
}

float vhRainNoise(vec3 p)
{
    vec3 cell = floor(p);
    vec3 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float n000 = vhRainHash(cell);
    float n100 = vhRainHash(cell + vec3(1.0, 0.0, 0.0));
    float n010 = vhRainHash(cell + vec3(0.0, 1.0, 0.0));
    float n110 = vhRainHash(cell + vec3(1.0, 1.0, 0.0));
    float n001 = vhRainHash(cell + vec3(0.0, 0.0, 1.0));
    float n101 = vhRainHash(cell + vec3(1.0, 0.0, 1.0));
    float n011 = vhRainHash(cell + vec3(0.0, 1.0, 1.0));
    float n111 = vhRainHash(cell + vec3(1.0, 1.0, 1.0));
    return mix(mix(mix(n000, n100, f.x), mix(n010, n110, f.x), f.y),
               mix(mix(n001, n101, f.x), mix(n011, n111, f.x), f.y), f.z);
}

bool vhRainInside(vec2 uv)
{
    return uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0;
}

void main()
{
    // One texel of this pixel's 2x2 block, as the seam fog picks it.
    ivec2 depthSize = textureSize(sceneDepth, 0);
    ivec2 lowTexel = ivec2(gl_FragCoord.xy);
    bool wantFar = ((lowTexel.x + lowTexel.y) & 1) == 0;
    ivec2 depthTexel = clamp(lowTexel * 2, ivec2(0), depthSize - ivec2(1));
    float opaqueDepth = texelFetch(sceneDepth, depthTexel, 0).r;
    for (int corner = 1; corner < 4; corner++)
    {
        ivec2 candidate = clamp(lowTexel * 2 + ivec2(corner & 1, corner >> 1),
            ivec2(0), depthSize - ivec2(1));
        float candidateDepth = texelFetch(sceneDepth, candidate, 0).r;
        if (wantFar ? candidateDepth > opaqueDepth : candidateDepth < opaqueDepth)
        {
            depthTexel = candidate;
            opaqueDepth = candidateDepth;
        }
    }
    vec2 screenUv = (vec2(depthTexel) + 0.5) / vec2(depthSize);
    float reconstructDepth = min(opaqueDepth, 0.999999);
    vec4 viewPoint = invProjection
        * vec4(screenUv * 2.0 - 1.0, reconstructDepth * 2.0 - 1.0, 1.0);
    outFog = vec4(0.0);
    outDistance = 0.0;
    if (abs(viewPoint.w) < 0.0000001) return;
    viewPoint /= viewPoint.w;
    vec3 relativeEndpoint = (invView * viewPoint).xyz;
    outDistance = length(relativeEndpoint);
    if (outDistance <= 0.001) return;
    vec3 rayDirection = relativeEndpoint / outDistance;

    // Only between the bottom of the world and the cloud level, and out to the reach measured
    // across the ground: a far column is drawn all the way down, where a reach along the ray cut
    // off the lower part of every column whose foot lay beyond it (dev.11).
    float horizontal = length(rayDirection.xz);
    float marchStart = shaftStart;
    float marchEnd = min(outDistance, horizontal > 0.001 ? shaftReach / horizontal : outDistance);
    float topRelative = cloudLevel - cameraY;
    float bottomRelative = -cameraY;
    if (abs(rayDirection.y) > 0.00001)
    {
        float enter = bottomRelative / rayDirection.y;
        float leave = topRelative / rayDirection.y;
        marchStart = max(marchStart, min(enter, leave));
        marchEnd = min(marchEnd, max(enter, leave));
    }
    else if (topRelative < 0.0 || bottomRelative > 0.0)
    {
        return;
    }
    if (marchEnd <= marchStart) return;

    const int steps = 40;
    float stepLength = (marchEnd - marchStart) / float(steps);
    float rainTableBlocks = rainTileBlocks * rainWidth;
    float cloudMapBlocks = cloudTileBlocks * cloudWidth;
    // Without the cloud colours: the fog colour, darkened as the cloud base is darker than the fog.
    vec3 fogBase = rgbaFogIn.rgb * 0.75;
    float transmittance = 1.0;
    vec3 colour = vec3(0.0);
    for (int s = 0; s < steps; s++)
    {
        float t = marchStart + (float(s) + 0.5) * stepLength;
        vec3 p = rayDirection * t;
        vec2 rainUv = (p.xz - rainOrigin) / rainTableBlocks;
        if (!vhRainInside(rainUv)) continue;
        vec2 rain = texture(rainTable, rainUv).rg;
        if (rain.r < 0.004) continue;
        vec2 cloudUv = (p.xz - cloudOrigin) / cloudMapBlocks;
        if (!vhRainInside(cloudUv)) continue;
        vec4 cloud = texture(cloudMap, cloudUv);
        // Rain is a darker, greyer share of the cloud it falls from (dev.13 took the fog colour,
        // which in rain is far brighter than a cloud's underside, and read as white mist); snow
        // is paler. So it follows the clouds through dusk, night and the weather's own tint.
        vec3 base = cloudColourOk == 1 ? texture(cloudColour, cloudUv).rgb : fogBase;
        base = mix(base, vec3(dot(base, vec3(0.299, 0.587, 0.114))), 0.5);
        vec3 rainColour = base * rainTone;
        vec3 snowColour = base * min(1.0, rainTone * 1.35);
        float worldY = cameraY + p.y;
        float below = cloudLevel + cloud.b * cloudTileBlocks - worldY;
        if (below <= 0.0) continue;

        // The game's tile opacity runs 0-2 for ordinary cloud (cloudmap.fsh); rain cloud is
        // thick, and a thin sheet rains nothing, so a curtain never hangs from clear-looking sky.
        // Sharp (softness 0), a curtain's side is where the cloud turns solid, within about one
        // 50-block tile; soft (1) is dev.14's gradual 0.3-1.4.
        float soft = clamp(rainEdgeSoftness, 0.0, 1.0);
        float covered = smoothstep(mix(0.95, 0.3, soft), mix(1.1, 1.4, soft), cloud.r);
        float underBase = smoothstep(0.0, 12.0, below);
        float across = length(p.xz);
        float nearFade = smoothstep(shaftStart, shaftStart + shaftFade, across);
        float edgeFade = 1.0 - smoothstep(0.85 * shaftReach, shaftReach, across);
        vec2 world = p.xz + cameraNoiseXZ;
        float folds = vhRainNoise(vec3(world / 160.0, 3.5));
        float fallen = worldY + rainFall;
        vec2 slanted = world + rainSlant * fallen;
        // Streaks 56 blocks across: 28 averaged away at a kilometre or more (dev.13).
        float streak = vhRainNoise(vec3(slanted.x / 56.0, fallen / 420.0, slanted.y / 56.0));
        float grain = mix(0.65, 1.35, folds)
            * mix(mix(0.35, 1.65, streak), mix(0.8, 1.2, streak), rain.g);
        // The rain front's edge is where the game's precipitation leaves zero: sharp, a contour
        // line; soft, dev.14's ramp up to 0.35. Light rain is still thinner inside the curtain.
        float strength = smoothstep(0.0, mix(0.03, 0.35, soft), rain.r)
            * mix(0.7, 1.0, smoothstep(0.05, 0.4, rain.r));
        float density = shaftStrength * strength * covered * underBase * nearFade * edgeFade * grain;
        // About 0.6 opaque across 500 blocks of full rain: the land behind a storm shows through.
        float absorbed = 1.0 - exp(-density * 0.0018 * stepLength);
        colour += transmittance * absorbed * mix(rainColour, snowColour, rain.g);
        transmittance *= 1.0 - absorbed;
        if (transmittance < 0.02) break;
    }

    float opacity = 1.0 - transmittance;
    float alpha = min(opacity, 0.85);
    if (alpha <= 0.0) return;
    outFog = vec4(colour * (alpha / max(opacity, 0.0001)), alpha);
}
