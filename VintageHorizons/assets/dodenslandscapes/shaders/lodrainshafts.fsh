#version 330 core

// Rain shafts (0.5.3): grey curtains hanging from rain clouds to the ground wherever the game's own
// rain field says it actually rains (FarRainTable). Every raining tile has a thick rain cloud above
// it (RainClouds raises the game's own cloud there), so the rain does not depend on the cloud map
// for where it falls (owner, dev.15: "rain requires clouds"). Half resolution, like the seam fog:
// each pixel marches the ray of one texel of its 2x2 block, alternately the farthest and the
// nearest, and records that ray's length so lodrainupsample.fsh can rebuild full resolution
// without spreading rain across depth edges. Output is premultiplied: colour times opacity, and
// opacity.
//
// The medium lives below the cloud base and above the ground the ray ends on, from a little past
// the game's own rain particles out to the cloud grid's edge. It is densest just under the base and
// thins toward the ground, so a curtain hangs from its cloud rather than standing as a slab. Its
// side is where the game's rain stops: a contour of the rain field, not a ramp on it, which spread
// a side over hundreds of blocks into a fog (dev.13-dev.15).
//
// Clouds hide rain behind them. The game's clouds are already in the picture when this pass runs,
// and they are not in the depth buffer, so dev.8-dev.15 painted far storms over nearer white
// clouds (owner, dev.15). The ray is also marched through the cloud slab, with the game's own model
// (1 - exp(-opacity * path in tiles), as cloudvolumetric.fsh and the cloud shadows use), up to
// where the rain begins, and the rain is dimmed by what that leaves.
//
// Colour: a darker, greyer share of the cloud the rain falls from (the game's own lit cloud colour),
// so it follows the clouds through dusk, night and the weather's tint; snow is paler. Folds 160
// blocks across and striations 56 blocks across are attached to the first visible rain surface.
// Their contrast is applied AFTER integrating the wet path: unrelated folds deeper in a storm
// cannot fill every thin opening and average the whole curtain into fog. The surface is refined
// at the actual weather/cloud boundary so the pattern does not jump between march samples.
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
// The world's sea level: a curtain thins from its cloud base down toward it.
uniform float seaLevel;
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

// How much light the game's clouds let through along the ray from the camera out to `until`:
// exp(-opacity * path in tiles), marched through the slab the clouds can occupy (from a tile below
// the cloud level to the tallest tower cloudmap.fsh draws, 10.25 tiles above it).
float vhCloudsInFront(vec3 rayDirection, float until, float cloudMapBlocks)
{
    float slabLow = cloudLevel - cloudTileBlocks - cameraY;
    float slabHigh = cloudLevel + 10.5 * cloudTileBlocks - cameraY;
    float from = 0.0;
    float to = until;
    if (abs(rayDirection.y) > 0.00001)
    {
        float a = slabLow / rayDirection.y;
        float b = slabHigh / rayDirection.y;
        from = max(from, min(a, b));
        to = min(to, max(a, b));
    }
    else if (slabLow > 0.0 || slabHigh < 0.0)
    {
        return 1.0;
    }
    // Clip to the map too, then visit each crossed cell. Fixed-distance probes could step over
    // a nearby cloud entirely. The game uses constant slab heights within each tile, not a
    // linear blend of the heights of its neighbours.
    for (int axis = 0; axis < 2; axis++)
    {
        float d = rayDirection.xz[axis];
        float lo = cloudOrigin[axis];
        float hi = lo + cloudMapBlocks;
        if (abs(d) < 0.00001)
        {
            if (lo > 0.0 || hi < 0.0) return 1.0;
        }
        else
        {
            from = max(from, min(lo / d, hi / d));
            to = min(to, max(lo / d, hi / d));
        }
    }
    if (to <= from) return 1.0;
    ivec2 cell = clamp(ivec2(floor((rayDirection.xz * (from + 0.001) - cloudOrigin)
        / cloudTileBlocks)), ivec2(0), ivec2(int(cloudWidth) - 1));
    ivec2 advance = ivec2(sign(rayDirection.xz));
    vec2 delta = cloudTileBlocks / max(abs(rayDirection.xz), vec2(0.00001));
    vec2 edge = cloudOrigin + (vec2(cell) + max(vec2(advance), vec2(0.0))) * cloudTileBlocks;
    vec2 next = vec2(abs(rayDirection.x) < 0.00001 ? 1e30 : edge.x / rayDirection.x,
                     abs(rayDirection.z) < 0.00001 ? 1e30 : edge.y / rayDirection.z);
    float opticalDepth = 0.0;
    // A 200 by 200 map has at most 399 crossed cells, even on a diagonal.
    for (int s = 0; s < 402; s++)
    {
        float end = min(to, min(next.x, next.y));
        vec4 cloud = texelFetch(cloudMap, cell, 0);
        float lo = cloudLevel + cloud.b * cloudTileBlocks - cameraY;
        float hi = cloudLevel + cloud.a * cloudTileBlocks - cameraY;
        float enter = from;
        float leave = end;
        if (abs(rayDirection.y) > 0.00001)
        {
            enter = max(enter, min(lo / rayDirection.y, hi / rayDirection.y));
            leave = min(leave, max(lo / rayDirection.y, hi / rayDirection.y));
        }
        else if (lo > 0.0 || hi < 0.0) leave = enter;
        opticalDepth += cloud.r * max(0.0, leave - enter) / cloudTileBlocks;
        if (opticalDepth > 6.2) return 0.0;
        if (end >= to) break;
        bool crossX = next.x <= next.y;
        bool crossZ = next.y <= next.x;
        if (crossX) { cell.x += advance.x; next.x += delta.x; }
        if (crossZ) { cell.y += advance.y; next.y += delta.y; }
        if (any(lessThan(cell, ivec2(0))) || any(greaterThanEqual(cell, ivec2(int(cloudWidth))))) break;
        from = end;
    }
    return exp(-opticalDepth);
}

// Use exactly the cloud tile the game draws. Smoothing slab heights put rain inside a visible
// cloud along tile boundaries, darkening its underside instead of starting below it.
vec4 vhCloudAt(vec2 xz)
{
    ivec2 cell = ivec2(floor((xz - cloudOrigin) / cloudTileBlocks));
    return texelFetch(cloudMap, clamp(cell, ivec2(0), ivec2(int(cloudWidth) - 1)), 0);
}

bool vhWetAt(vec3 p)
{
    vec2 rainUv = (p.xz - rainOrigin) / (rainTileBlocks * rainWidth);
    vec2 cloudUv = (p.xz - cloudOrigin) / (cloudTileBlocks * cloudWidth);
    if (!vhRainInside(rainUv) || !vhRainInside(cloudUv)) return false;
    float base = cloudLevel + vhCloudAt(p.xz).b * cloudTileBlocks;
    return texture(rainTable, rainUv).r >= 0.004 && cameraY + p.y < base;
}

float vhCurtainProfile(vec3 front, float snow)
{
    vec2 world = front.xz + cameraNoiseXZ;
    float base = cloudLevel + vhCloudAt(front.xz).b * cloudTileBlocks;
    float below = max(0.0, base - cameraY - front.y);
    // Folds hang from their attachment and lean downwind, without drifting with the camera.
    vec2 hanging = world - rainSlant * below;
    float folds = vhRainNoise(vec3(hanging / 160.0, 3.5));
    float streak = vhRainNoise(vec3(hanging.x / 56.0, (cameraY + front.y + rainFall) / 420.0,
        hanging.y / 56.0));
    float ribbons = smoothstep(0.28, 0.72, folds);
    float threads = smoothstep(0.25, 0.75, streak);
    // Thin folds stay thin even with kilometres of rain behind them. Snow keeps a softer veil.
    float rain = mix(0.06, 1.0, ribbons * mix(0.25, 1.0, threads));
    return mix(rain, mix(0.55, 1.0, ribbons), snow);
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
    float firstRain = -1.0;
    float frontSnow = 0.0;
    for (int s = 0; s < steps; s++)
    {
        float t = marchStart + (float(s) + 0.5) * stepLength;
        vec3 p = rayDirection * t;
        vec2 rainUv = (p.xz - rainOrigin) / rainTableBlocks;
        if (!vhRainInside(rainUv)) continue;
        vec2 rain = texture(rainTable, rainUv).rg;
        if (rain.r < 0.004) continue;
        vec2 cloudUv = (p.xz - cloudOrigin) / cloudMapBlocks;
        bool underMap = vhRainInside(cloudUv);
        if (!underMap) continue;
        vec4 cloud = vhCloudAt(p.xz);
        vec3 base = cloudColourOk == 1 && underMap ? texture(cloudColour, cloudUv).rgb : fogBase;
        base = mix(base, vec3(dot(base, vec3(0.299, 0.587, 0.114))), 0.5);
        vec3 rainColour = base * rainTone;
        vec3 snowColour = base * min(1.0, rainTone * 1.35);
        float worldY = cameraY + p.y;
        float cloudBase = cloudLevel + cloud.b * cloudTileBlocks;
        float below = cloudBase - worldY;
        if (below <= 0.0) continue;

        // Densest just under the base, thinning toward the ground to about half.
        float underBase = smoothstep(0.0, 12.0, below);
        float hang = mix(1.0, 0.5, clamp(below / max(cloudBase - seaLevel, 16.0), 0.0, 1.0));
        float across = length(p.xz);
        float nearFade = smoothstep(shaftStart, shaftStart + shaftFade, across);
        float edgeFade = 1.0 - smoothstep(0.85 * shaftReach, shaftReach, across);
        // The side is where the game's rain stops; light rain is still thinner inside the curtain.
        float strength = smoothstep(0.0, 0.03, rain.r) * mix(0.7, 1.0, smoothstep(0.05, 0.4, rain.r));
        float density = shaftStrength * strength * underBase * hang * nearFade * edgeFade;
        if (density <= 0.0) continue;
        if (firstRain < 0.0)
        {
            float lo = max(marchStart, t - stepLength);
            float hi = t;
            for (int refine = 0; refine < 6; refine++)
            {
                float middle = (lo + hi) * 0.5;
                if (vhWetAt(rayDirection * middle)) hi = middle; else lo = middle;
            }
            firstRain = hi;
            frontSnow = rain.g;
        }
        // About 0.7 opaque across 500 blocks of full rain under the base: what stands inside a
        // storm is mostly hidden, as rain hides it.
        float absorbed = 1.0 - exp(-density * 0.0025 * stepLength);
        colour += transmittance * absorbed * mix(rainColour, snowColour, rain.g);
        transmittance *= 1.0 - absorbed;
        if (transmittance < 0.02) break;
    }

    float opacity = 1.0 - transmittance;
    float alpha = min(opacity, 0.9);
    if (alpha <= 0.0 || firstRain < 0.0) return;
    // Whatever cloud lies between the camera and the rain hides it as it hides the sky.
    float clear = vhCloudsInFront(rayDirection, firstRain, cloudMapBlocks);
    if (clear <= 0.002) return;
    float curtain = vhCurtainProfile(rayDirection * firstRain, frontSnow);
    outFog = vec4(colour * (alpha / max(opacity, 0.0001)), alpha) * clear * curtain;
}
