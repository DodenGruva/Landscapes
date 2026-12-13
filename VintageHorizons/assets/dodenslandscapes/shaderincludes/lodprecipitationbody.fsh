// Premultiplied cloud and precipitation colour, composited front to back along one ray.
// Grids can have different origins: weather is world-anchored and the cloud grid drifts.
uniform sampler2D sceneDepth;
uniform sampler2D liquidDepth;
uniform sampler2D cloudMap;
uniform sampler2D cloudColour;
uniform mat4 invProjection;
uniform mat4 invView;
uniform float cameraY;
uniform vec2 cloudOrigin;
uniform float cloudTileBlocks;
uniform float cloudLevel;
// Distant lightning (dev.84): x, z relative to the camera, the radius in blocks, the light. Lit per
// sample, so a flash is round and smooth where the game's colour pass could only light whole tiles.
uniform int vhFlashCount;
uniform vec4 vhFlashes[8];
uniform vec3 vhFlashColour;

// A flash's centre, this far above the game's cloud level: inside the body of the cloud, whose base
// sits a little below that level and whose top can rise 500 blocks above it (dev.89).
const float vhFlashHeight = 120.0;

// A bolt's flash (dev.97; owner: the bolt should leave the cloud from its brightest part, "a very
// bright immediate circle of light on the underside of the cloud that radiates out from the origin of
// the bolt"; "more of a sphere too, in order to spread voluminously through the cloud"): 1 adds a
// bright ball of light centred where the bolt enters the cloud, on the cloud's underside over its
// top, fading outward in every direction and lit past the glow's cap. Its lower half is the bright
// circle on the underside; the rest spreads up through the cloud. The wide glow alone peaked wherever
// the lit cloud was thickest, a little to one side of the bolt. dev.98: centred on each cloud tile's
// own underside, which the game sets 12-60 blocks under the cloud level (owner's 18:53 shot: the
// bolt's top sat above the brightest band).
uniform float vhFlashCore[8];
const float vhBoltCoreRadius = 0.5;   // in flash radii
const float vhBoltCoreBright = 1.5;

// One flash's light at a distance, r2 the squared distance in flash radii: a bright core, and a
// glow that fades gently through the whole cloud the flash is in: about a ninth of the centre's light
// three radii away, a twentieth at five, gone by eight (dev.89; owner: "the entire cloud in which the lightning
// originates should light up, with fading light as it gets further away from the source").
float flashShape(float r2)
{
    float q = max(0.0, 1.0 - r2);
    float glow = 0.45 / (1.0 + 0.2 * r2) * (1.0 - smoothstep(25.0, 64.0, r2));
    return q * q + glow;
}

// The light the flashes give inside the cloud at a camera-relative point (dev.89; owner's dev.88
// video: each flash was a thin bright slab along the cloud's underside, the cloud above it dark,
// so from the side it read as a flat strip). Each flash is a ball of light inside the cloud, a
// little taller than wide, so the whole billow around it glows: its base, its sides and its top.
// base: the world height of this cloud tile's underside.
vec3 flashLight(vec3 point, float base)
{
    float lit = 0.0;
    float core = 0.0;
    float above = point.y + cameraY - (cloudLevel + vhFlashHeight);
    float overTop = point.y + cameraY - base;
    for (int i = 0; i < vhFlashCount; i++)
    {
        vec4 f = vhFlashes[i];
        vec3 d = vec3(point.x - f.x, above / 1.4, point.z - f.y) / max(f.z, 1.0);
        lit += f.w * flashShape(dot(d, d));
        if (vhFlashCore[i] > 0.0)
        {
            vec3 e = vec3(point.x - f.x, overTop, point.z - f.y) / max(f.z * vhBoltCoreRadius, 1.0);
            float q = max(0.0, 1.0 - dot(e, e));
            core += f.w * vhFlashCore[i] * q * q;
        }
    }
    return vhFlashColour * (min(lit, 2.0) + min(core * vhBoltCoreBright, 2.0));
}

// Under the cloud, rain catches the flash by how far it is across from it.
vec3 flashLightAcross(vec2 pointXZ)
{
    float lit = 0.0;
    for (int i = 0; i < vhFlashCount; i++)
    {
        vec4 f = vhFlashes[i];
        vec2 d = (pointXZ - f.xy) / max(f.z, 1.0);
        lit += f.w * flashShape(dot(d, d));
    }
    return vhFlashColour * min(lit, 2.0);
}
#if VH_CLOUDS_ONLY == 0
// Hardware-linear RGBA8 map: R = rain, G = snow, B = hail, A = amount (0 on dry cells),
// clamped to a transparent black border so outer edges feather smoothly to zero.
uniform sampler2D rainTable;
uniform sampler3D rainFoldNoise;
uniform vec2 cameraNoiseXZ; // Camera world XZ wrapped at 8192 blocks.
uniform vec2 rainOrigin;
uniform float rainTileBlocks;
uniform float fallSeconds; // Wrapped at 4096 seconds.
uniform vec2 windSlant; // Horizontal blocks per block of fall.
uniform vec4 rainTuft; // Fall offset, two eddy phases, and density gain.
uniform vec2 rainTuftBend; // Lateral and vertical bend, in blocks.
uniform vec4 rainWeave; // Two weave phases, amplitude in blocks, unused.
uniform float rainTone;
uniform float precipitationDensity;
uniform int hasWeather;
#include lodprecipitationground.fsh
#endif
#if USEOIT > 0
uniform sampler2D weatherBounds;
#if VH_WEATHER_GROUPS > 0
uniform sampler2D weatherGroups;
#endif
#endif

#if USEOIT > 0
layout(location = 0) out vec4 volumeRevealBins;
layout(location = 1) out vec4 volumeReveal;
layout(location = 2) out vec4 volumeGlow;
layout(location = 3) out vec4 volumeNear;
layout(location = 4) out vec4 volumeMiddle;
layout(location = 5) out vec4 volumeFar;
vec4 volumeBins[3];
vec4 outVolume;
#if VH_CLOUDS_ONLY == 0
uniform int traceMode; // 0 full resolution, 1 trace to half resolution
float viewStop;
#endif
#else
layout(location = 0) out vec4 outVolume;
#endif

struct GridWalk
{
    ivec2 cell;
    ivec2 stepDirection;
    vec2 nextEdge;
    vec2 edgeSpacing;
};

bool clipAxis(float direction, float low, float high, inout float from, inout float to)
{
    if (abs(direction) < 1e-7) return low <= 0.0 && high > 0.0;
    vec2 hits = vec2(low, high) / direction;
    from = max(from, min(hits.x, hits.y));
    to = min(to, max(hits.x, hits.y));
    return to > from;
}

bool clipGrid(vec2 direction, vec2 origin, vec2 size, inout float from, inout float to)
{
    return clipAxis(direction.x, origin.x, origin.x + size.x, from, to)
        && clipAxis(direction.y, origin.y, origin.y + size.y, from, to);
}

GridWalk startGrid(vec2 direction, vec2 origin, float spacing, ivec2 size, float from, float to)
{
    GridWalk walk;
    vec2 point = direction * (from + min(0.001, 0.5 * (to - from)));
    walk.cell = clamp(ivec2(floor((point - origin) / spacing)), ivec2(0), size - 1);
    walk.stepDirection = ivec2(sign(direction));
    walk.edgeSpacing = spacing / max(abs(direction), vec2(1e-7));
    vec2 edge = origin + (vec2(walk.cell) + max(vec2(walk.stepDirection), vec2(0.0))) * spacing;
    walk.nextEdge = vec2(abs(direction.x) < 1e-7 ? 1e30 : edge.x / direction.x,
                         abs(direction.y) < 1e-7 ? 1e30 : edge.y / direction.y);
    return walk;
}

void advanceGrid(inout GridWalk walk, float distance)
{
    if (walk.nextEdge.x <= distance)
    {
        walk.cell.x += walk.stepDirection.x;
        walk.nextEdge.x += walk.edgeSpacing.x;
    }
    if (walk.nextEdge.y <= distance)
    {
        walk.cell.y += walk.stepDirection.y;
        walk.nextEdge.y += walk.edgeSpacing.y;
    }
}

bool insideGrid(GridWalk walk, ivec2 size)
{
    return all(greaterThanEqual(walk.cell, ivec2(0))) && all(lessThan(walk.cell, size));
}

void composite(inout vec4 result, vec3 colour, float opticalDepth, float distance)
{
    float alpha = 1.0 - exp(-opticalDepth);
    vec4 layer = vec4(colour, 1.0) * alpha;
    result += (1.0 - result.a) * layer;
#if USEOIT > 0
    // Boundaries at the midpoints of vanilla's log(distance / 30 + 1) bins.
    // Resolve the order *inside* each bin here. The final compositor only sorts bins.
    int bin = distance < 19.46 ? 0 : (distance < 104.45 ? 1 : 2);
    volumeBins[bin] += (1.0 - volumeBins[bin].a) * layer;
#endif
}

float cloudOpticalMean(float tau)
{
    if (tau < 0.25) return 0.5 - tau / 12.0 + (tau * tau * tau) / 720.0;
    float q = exp(-tau);
    return 1.0 / tau - q / (1.0 - q);
}

vec3 measureCloud(float from, float to, float rayY, float opacity, float base, float top, bool shadeTop)
{
    if (opacity <= 0.0 || !clipAxis(rayY, base - cameraY, top - cameraY, from, to))
        return vec3(0.0);
    float tau = opacity * (to - from) / cloudTileBlocks;
    float shadeT = shadeTop ? mix(from, to, cloudOpticalMean(tau)) : 0.0;
    return vec3(tau, (from + to) * 0.5, shadeT);
}

float cloudTopLight(float rayY, float shadeT, float base, float top)
{
    float height = max(top - base, 1.0);
    float h = clamp((rayY * shadeT - (base - cameraY)) / height, 0.0, 1.0);
    float w = smoothstep(25.0, 300.0, height);
    return smoothstep(0.40 - 0.05 * w, 0.60 + 0.15 * w, h);
}

// The cloud map's unused green channel carries the ambient RGB removed below the sunlit cloud top
// (rgb) and the fraction of it needed to restore falling precipitation to the reference brightness (a).
vec4 unpackRainLift(float encoded)
{
    if (encoded == 0.0) return vec4(0.0);
    uint payload = floatBitsToUint(encoded) - 0x00800000u;
    vec3 mantissa = vec3(uvec3(payload, payload >> 7u, payload >> 14u) & 127u);
    float scale = exp2(float((payload >> 21u) & 15u) - 12.0) / 127.0;
    float rainFrac = float(payload >> 25u) * (1.0 / 62.0);
    return vec4(mantissa * scale, rainFrac);
}

#if VH_CLOUDS_ONLY == 0
// Integrate falling precipitation across [from, to] on a deterministic quadratic distance lattice
// T(k) = 10*k + 0.25*k^2 (10.25 m near -> ~50 m at 2.5 km, covering 5 km in 123 steps; the
// 144-step cap covers >6.6 km including steep pitched rays). Shorter steps suppress concentric
// spherical aliasing rings against the 4-block rainFoldNoise volume without screen-keyed dither
// (G348), while snapping to a fixed ray-distance lattice keeps samples identical across cloud or
// group splits. The mipmapped 3D rainFoldNoise volume tiles every 512 blocks: R = multi-octave
// edge noise, G = multi-octave rain curtain, B = fine vertical ribbons, A = 64-block billow noise.
float fallLatticeT(float k)
{
    return 10.0 * k + 0.25 * k * k;
}

float fallLatticeIndex(float t)
{
    return (-10.0 + sqrt(100.0 + max(0.0, t))) * 2.0;
}

void marchFallSpan(inout vec4 result, float from, float to, vec3 ray,
    vec2 invRainSpan, ivec2 cloudSize, inout GroundWalk ground, vec2 localInterval)
{
    if (precipitationDensity <= 0.0 || to <= from || result.a >= 0.965) return;
    ivec2 lastCloudCell = ivec2(-1);
    float cachedBase = cloudLevel;
    vec3 cachedLit = vec3(0.0);
    float spanFrom = from;
    for (int spanIdx = 0; spanIdx < 32 && spanFrom < to && result.a < 0.965; spanIdx++)
    {
        float spanEnd;
        if (!nextDistantPrecipitationSpan(ground, ray.xz, localInterval, to, spanFrom, spanEnd)) break;
        float k = max(0.0, floor(fallLatticeIndex(spanFrom)));
        float t0 = fallLatticeT(k);
        for (int s = 0; s < 144 && t0 < spanEnd && result.a < 0.965; s++)
        {
            float k1 = k + 1.0;
            float t1 = fallLatticeT(k1);
            float a = max(t0, spanFrom);
            float b = min(t1, spanEnd);
            k = k1;
            t0 = t1;
            float dt = b - a;
            if (dt <= 0.0) continue;

            float distance = 0.5 * (a + b);
            vec3 point = ray * distance;
            float worldY = point.y + cameraY;

            // Sheared horizontal coordinates anchored at cloudLevel so the entire precipitation
            // curtain hangs from its cloud and leans downwind (+windSlant) as it falls.
            vec2 slantedXZ = point.xz - windSlant * (cloudLevel - worldY);
            vec2 uv = (slantedXZ - rainOrigin) * invRainSpan;
            vec4 w = textureLod(rainTable, uv, 0.0);
            float wetCover = w.r + w.g + w.b;
            if (wetCover <= 1e-4) continue;

            ivec2 cloudCell = clamp(ivec2(floor((point.xz - cloudOrigin) / cloudTileBlocks)), ivec2(0), cloudSize - 1);
            if (any(notEqual(cloudCell, lastCloudCell)))
            {
                lastCloudCell = cloudCell;
                vec4 cloudCellData = texelFetch(cloudMap, cloudCell, 0);
                cachedBase = cloudLevel + cloudCellData.b * cloudTileBlocks;
                vec4 lift = unpackRainLift(cloudCellData.g);
                vec3 litCloud = texelFetch(cloudColour, cloudCell, 0).rgb + lift.rgb * lift.a;
                vec3 neutral = vec3(dot(litCloud, vec3(0.299, 0.587, 0.114)));
                cachedLit = mix(litCloud, neutral, 0.55);
            }
            float below = cachedBase - worldY;
            if (below <= 0.0) continue;

            vec2 fromPlayer = point.xz - precipitationPlayerOffset;
            float handoff = smoothstep(localPrecipitationRadius * localPrecipitationRadius,
                fullPrecipitationRadius * fullPrecipitationRadius, dot(fromPlayer, fromPlayer));
            if (handoff <= 0.0) continue;

            vec3 typeW = w.rgb / wetCover;
            vec3 slantedWorld = vec3(slantedXZ.x + cameraNoiseXZ.x, worldY, slantedXZ.y + cameraNoiseXZ.y);
            vec3 sw = slantedWorld;
            bool onEdge = wetCover < 0.999;

            float lod = clamp(log2(max(1.0, distance * 0.0020)), 0.0, 3.5);
            vec4 n = vec4(0.5);
            float edgeMask = 1.0;

            if (onEdge || typeW.x > 0.0)
            {
                if (rainWeave.z > 0.0 && typeW.x > 0.0 && wetCover > 0.95 && below > 24.0)
                {
                    const float TwoPi = 6.2831853;
                    float ww = rainWeave.z * smoothstep(0.95, 1.0, wetCover) * smoothstep(24.0, 48.0, below);
                    float pA = TwoPi * (sw.x * (1.0 / 1024.0) + sw.z * (1.0 / 2048.0) + worldY * (1.0 / 768.0) + rainWeave.x);
                    float pB = TwoPi * (sw.z * (1.0 / 1024.0) - sw.x * (1.0 / 2048.0) + worldY * (1.0 / 768.0) + rainWeave.y);
                    sw.xz += ww * vec2(sin(pA), sin(pB));
                }
                n = textureLod(rainFoldNoise, sw * (1.0 / 512.0), lod);
                if (onEdge)
                {
                    // Deep inside a storm (wetCover == 1), edgeMask stays 1. Across the 50-block edge
                    // belt, multi-scale wisps carve irregular bays and protruding feathery curtains.
                    float fray = mix(0.52, 0.72, smoothstep(10.0, 175.0, below));
                    float edgeStart = (1.0 - n.r) * fray;
                    float edgeRamp = smoothstep(edgeStart, min(1.0, edgeStart + 0.44), wetCover);
                    edgeMask = edgeRamp * mix(edgeRamp, 1.0, 0.60);
                    if (edgeMask <= 0.0) continue;
                }
            }

            // Soft cloud-base emergence avoids flat horizontal ceiling cuts; rain still thins gently below.
            float topFade = smoothstep(0.0, 12.0 + 12.0 * (1.0 - n.r), below);
            float underside = mix(0.20, 1.0, topFade) * smoothstep(0.0, 4.0, below)
                * mix(1.0, 0.66, smoothstep(40.0, 200.0, below));
            if (underside <= 0.0) continue;

            float amount = w.a / wetCover;
            float strength = pow(amount, 0.72) * precipitationDensity;

            float extinction = 0.0;
            vec3 colourSum = vec3(0.0);
            // Rain under a flash catches its light, most just under the cloud base (dev.84).
            vec3 rainFlash = vhFlashCount > 0
                ? flashLightAcross(point.xz) * (0.7 * exp(-below / 180.0)) : vec3(0.0);

            if (typeW.x > 0.0)
            {
                // Keep the static extinction calculation when the tuft dial is off.
                float e = 0.0048 * mix(0.12, 1.0, n.g) * typeW.x;
                if (rainTuft.w > 0.0)
                {
                    float tuftWeight = rainTuft.w * smoothstep(8.0, 28.0, below);
                    if (tuftWeight > 0.0)
                    {
                        // The static noise seeds two slower downward eddies around the falling tufts.
                        const float TwoPi = 6.2831853;
                        float ex = sin(TwoPi * (sw.x * (1.0 / 512.0) + worldY * (1.0 / 256.0) + rainTuft.y) + n.r * TwoPi);
                        float ez = sin(TwoPi * (sw.z * (1.0 / 512.0) + worldY * (1.0 / 256.0) + rainTuft.z) + n.a * TwoPi);
                        float ev = 0.5 * (ex + ez);
                        vec3 tuftWorld = vec3(
                            sw.x + ex * rainTuftBend.x,
                            worldY + rainTuft.x + ev * rainTuftBend.y,
                            sw.z + ez * rainTuftBend.x);
                        float fb = textureLod(rainFoldNoise,
                            tuftWorld * vec3(1.0 / 2048.0, 1.0 / 512.0, 1.0 / 2048.0),
                            max(0.0, lod - 2.0)).b;
                        e *= 1.0 + tuftWeight * (2.0 * fb - 1.0);
                    }
                }
                vec3 c = cachedLit * rainTone * mix(0.92, 1.08, n.b);
                extinction += e;
                colourSum += c * e;
            }
            if (typeW.y > 0.0)
            {
                vec3 snowWorld = vec3(point.x + cameraNoiseXZ.x - windSlant.x * (cloudLevel - worldY) * 2.0,
                                      worldY + fallSeconds * 6.0,
                                      point.z + cameraNoiseXZ.y - windSlant.y * (cloudLevel - worldY) * 2.0);
                float billow = textureLod(rainFoldNoise, snowWorld * (1.0 / 512.0), lod).a;
                float e = 0.0038 * (0.43 + 0.49 * billow) * typeW.y;
                vec3 c = cachedLit * (0.85 + 0.15 * billow);
                extinction += e;
                colourSum += c * e;
            }
            if (typeW.z > 0.0)
            {
                vec3 hailWorld = slantedWorld + vec3(0.0, fallSeconds * 30.0, 0.0);
                float pockets = smoothstep(0.30, 0.75,
                    textureLod(rainFoldNoise, hailWorld * vec3(1.0 / 256.0, 1.0 / 512.0, 1.0 / 256.0), lod).a);
                float e = 0.0021 * (0.28 + 0.76 * pockets) * typeW.z;
                vec3 c = cachedLit * (0.58 + 0.18 * pockets);
                extinction += e;
                colourSum += c * e;
            }

            if (extinction > 0.0)
                composite(result, colourSum / extinction + rainFlash,
                    extinction * strength * underside * edgeMask * handoff * dt, distance);
        }
        spanFrom = spanEnd;
    }
}

#if USEOIT > 0 && VH_WEATHER_GROUPS > 0
// Skip dry 8x8 cloud groups before marching falling precipitation. Snaps each wet group's
// interval outward to the quadratic lattice T(k) = 10*k + 0.25*k^2 (clamped to [origFrom, to])
// before merging contiguous/overlapping runs, so every lattice step straddling a wet/dry group
// boundary keeps its exact original midpoint and dt without double-sampling. When deferEnd is
// true, a trailing wet run reaching `to` is returned in outPendingFrom/outPendingTo so the
// cloud loop can merge it seamlessly with the first tile.
void marchFallGroups(inout vec4 result, float from, float to, vec3 ray,
    vec2 invRainSpan, ivec2 cloudSize, inout GroundWalk ground, vec2 localInterval,
    bool deferEnd, out float outPendingFrom, out float outPendingTo)
{
    outPendingFrom = -1.0;
    outPendingTo = -1.0;
    if (precipitationDensity <= 0.0 || to <= from || result.a >= 0.965) return;
    float origFrom = from;
    ivec2 groupSize = textureSize(weatherGroups, 0);
    float groupSpacing = 8.0 * cloudTileBlocks;
    GridWalk groups = startGrid(ray.xz, cloudOrigin, groupSpacing, groupSize, from, to);
    int maxGroups = groupSize.x + groupSize.y + 4;
    float wetFrom = -1.0, wetTo = -1.0;
    for (int g = 0; g < maxGroups && from < to && result.a < 0.965; g++)
    {
        float end = min(to, min(groups.nextEdge.x, groups.nextEdge.y));
        if (end > from)
        {
            vec4 localBounds = texelFetch(weatherGroups, groups.cell, 0);
            float p0 = from, p1 = end;
            bool wet = localBounds.w > 0.0
                && clipAxis(ray.y, -cameraY, cloudLevel + localBounds.z * cloudTileBlocks - cameraY, p0, p1);
            if (wet)
            {
                float kLo = max(0.0, floor(fallLatticeIndex(p0)));
                float kHi = max(0.0, ceil(fallLatticeIndex(p1)));
                p0 = max(origFrom, fallLatticeT(kLo));
                p1 = min(to, fallLatticeT(kHi));
                if (wetFrom < 0.0) { wetFrom = p0; wetTo = p1; }
                else if (p0 <= wetTo + 0.01) wetTo = max(wetTo, p1);
                else
                {
                    marchFallSpan(result, wetFrom, wetTo, ray, invRainSpan, cloudSize, ground, localInterval);
                    wetFrom = p0; wetTo = p1;
                }
            }
        }
        if (end >= to) break;
        advanceGrid(groups, end);
        if (!insideGrid(groups, groupSize)) break;
        from = end;
    }
    if (wetFrom >= 0.0 && result.a < 0.965)
    {
        if (deferEnd && wetTo >= to - 0.01)
        {
            outPendingFrom = wetFrom;
            outPendingTo = to;
        }
        else
        {
            marchFallSpan(result, wetFrom, wetTo, ray, invRainSpan, cloudSize, ground, localInterval);
        }
    }
    if (deferEnd && outPendingFrom < 0.0 && result.a < 0.965)
    {
        // Even when the pre-cloud tail is dry, carry the start of any lattice step straddling `to`
        // (cloudFrom) into pendingFrom..pendingTo so a wet cloud cell right after `cloudFrom`
        // keeps the exact original step midpoint and dt.
        float kEnd = max(0.0, floor(fallLatticeIndex(to)));
        float tEdge = max(origFrom, fallLatticeT(kEnd));
        if (tEdge < to - 0.01 && (wetTo < 0.0 || tEdge >= wetTo - 0.01))
        {
            outPendingFrom = tEdge;
            outPendingTo = to;
        }
    }
}
#endif
#endif

vec4 depthPoint(ivec2 pixel)
{
    ivec2 sceneSize = textureSize(sceneDepth, 0);
    vec2 uv = (vec2(pixel) + 0.5) / vec2(sceneSize);
    ivec2 waterSize = textureSize(liquidDepth, 0);
    ivec2 waterPixel = clamp(ivec2(uv * vec2(waterSize)), ivec2(0), waterSize - 1);
    float depth = min(texelFetch(sceneDepth, pixel, 0).r, texelFetch(liquidDepth, waterPixel, 0).r);
    return invProjection * vec4(uv * 2.0 - 1.0, min(depth, 0.999999) * 2.0 - 1.0, 1.0);
}

void traceVolume(vec4 viewEnd)
{
    outVolume = vec4(0.0);
#if USEOIT > 0 && VH_CLOUDS_ONLY == 0
    viewStop = abs(viewEnd.z) / max(abs(viewEnd.w), 1e-7);
#endif
    if (abs(viewEnd.w) < 1e-7) return;
    vec3 endpoint = (invView * (viewEnd / viewEnd.w)).xyz;
    float to = length(endpoint);
    if (to < 0.001) return;
    vec3 ray = endpoint / to;

    ivec2 cloudSize = textureSize(cloudMap, 0);
    float from = 0.0;
    if (!clipGrid(ray.xz, cloudOrigin, vec2(cloudSize) * cloudTileBlocks, from, to)
        || !clipAxis(ray.y, -cameraY, cloudLevel + 11.0 * cloudTileBlocks - cameraY, from, to)) return;
#if USEOIT > 0
    // Read global bounds before precipitation/ground setup so empty-sky and dry-horizon rays
    // exit without touching rainTable or farseerGround.
    vec4 bounds = texelFetch(weatherBounds, ivec2(0), 0);
    float cloudFrom = from, cloudTo = to;
    bool crossesCloud = bounds.y > bounds.x
        && clipAxis(ray.y, cloudLevel + bounds.x * cloudTileBlocks - cameraY,
            cloudLevel + bounds.y * cloudTileBlocks - cameraY, cloudFrom, cloudTo);
#if VH_CLOUDS_ONLY > 0
    if (!crossesCloud) return;
    from = cloudFrom;
    to = cloudTo;
#else
    float fallFrom = from, fallTo = min(to, precipitationDistance(ray.xz, precipitationReach));
    bool crossesFall = false;
    vec2 invRainSpan = vec2(0.0);
    vec2 localInterval = vec2(1e30, -1e30);
    if (hasWeather != 0 && bounds.w > 0.0 && fallTo > fallFrom
        && clipAxis(ray.y, -cameraY, cloudLevel + bounds.z * cloudTileBlocks - cameraY, fallFrom, fallTo))
    {
        ivec2 weatherSize = textureSize(rainTable, 0);
        invRainSpan = 1.0 / (vec2(weatherSize) * rainTileBlocks);
        vec2 weatherRayXZ = ray.xz + windSlant * ray.y;
        vec2 dualOrigin = rainOrigin - vec2(0.5 * rainTileBlocks) + windSlant * (cloudLevel - cameraY);
        if (clipGrid(weatherRayXZ, dualOrigin, vec2(weatherSize + ivec2(1)) * rainTileBlocks, fallFrom, fallTo))
        {
            localInterval = localPrecipitationInterval(ray.xz);
            crossesFall = !(fallFrom >= localInterval.x && fallTo <= localInterval.y);
        }
    }
    if (!crossesCloud && !crossesFall) return;
    GroundWalk ground;
    if (crossesFall) ground = startGroundWalk(ray.xz);
    // Fast path: ray stays strictly below all clouds, so skip the cloud grid walk completely,
    // while still skipping dry 8x8 weather groups when group skipping is active.
    if (!crossesCloud)
    {
#if VH_WEATHER_GROUPS > 0
        float unusedFrom, unusedTo;
        marchFallGroups(outVolume, fallFrom, fallTo, ray, invRainSpan, cloudSize, ground, localInterval,
            false, unusedFrom, unusedTo);
#else
        marchFallSpan(outVolume, fallFrom, fallTo, ray, invRainSpan, cloudSize, ground, localInterval);
#endif
        return;
    }
    from = crossesFall ? min(cloudFrom, fallFrom) : cloudFrom;
    to = crossesFall ? max(cloudTo, fallTo) : cloudTo;
#endif
#else
#if VH_CLOUDS_ONLY == 0
    ivec2 weatherSize = textureSize(rainTable, 0);
    vec2 invRainSpan = 1.0 / (vec2(weatherSize) * rainTileBlocks);
    vec2 weatherRayXZ = ray.xz + windSlant * ray.y;
    vec2 dualOrigin = rainOrigin - vec2(0.5 * rainTileBlocks) + windSlant * (cloudLevel - cameraY);
    float weatherFrom = from;
    float weatherTo = min(to, precipitationDistance(ray.xz, precipitationReach));
    GroundWalk ground = startGroundWalk(ray.xz);
    bool crossesWeather = hasWeather != 0 && weatherTo > weatherFrom
        && clipGrid(weatherRayXZ, dualOrigin, vec2(weatherSize + ivec2(1)) * rainTileBlocks, weatherFrom, weatherTo);
    vec2 localInterval = crossesWeather ? localPrecipitationInterval(ray.xz) : vec2(1e30, -1e30);
    float cloudFrom = from;
    float fallFrom = weatherFrom, fallTo = weatherTo;
    bool crossesFall = crossesWeather
        && !(weatherFrom >= localInterval.x && weatherTo <= localInterval.y);
#endif
#endif

#if VH_CLOUDS_ONLY == 0
    float pendingFrom = -1.0, pendingTo = -1.0;
    // Carry any precipitation strictly ahead of the cloud envelope without walking cloud cells
    // below the cloud base; with weatherGroups active, skip dry 8x8 groups first and hand any
    // trailing wet run touching cloudFrom to pendingFrom/pendingTo so it merges seamlessly.
    if (crossesFall && fallFrom < cloudFrom)
    {
        float preEnd = min(fallTo, cloudFrom);
#if USEOIT > 0 && VH_WEATHER_GROUPS > 0
        marchFallGroups(outVolume, fallFrom, preEnd, ray, invRainSpan, cloudSize, ground, localInterval,
            preEnd < fallTo, pendingFrom, pendingTo);
#else
        pendingFrom = fallFrom;
        pendingTo = preEnd;
#endif
        fallFrom = preEnd;
        from = max(from, cloudFrom);
    }
#endif

    GridWalk clouds = startGrid(ray.xz, cloudOrigin, cloudTileBlocks, cloudSize, from, to);
#if USEOIT > 0 && VH_WEATHER_GROUPS > 0
    ivec2 lastGroup = ivec2(-1);
    ivec2 weatherGroupSize = textureSize(weatherGroups, 0);
#if VH_CLOUDS_ONLY == 0
    float groupSkipFlushAt = -1.0;
    float groupSkipNoSkipUntil = -1.0;
#endif
#endif
#if USEOIT > 0 && VH_WEATHER_GROUPS > 0
    int maxSegments = cloudSize.x + cloudSize.y + weatherGroupSize.x + weatherGroupSize.y + 8;
#else
    int maxSegments = cloudSize.x + cloudSize.y + 4;
#endif
    for (int i = 0; i < maxSegments && from < to; i++)
    {
#if USEOIT > 0 && VH_WEATHER_GROUPS > 0
#if VH_CLOUDS_ONLY == 0
        if (groupSkipFlushAt >= 0.0 && from >= groupSkipFlushAt - 1e-4)
        {
            if (pendingFrom >= 0.0)
            {
                marchFallSpan(outVolume, pendingFrom, pendingTo, ray, invRainSpan, cloudSize, ground, localInterval);
                pendingFrom = -1.0;
                if (outVolume.a >= 0.995) break;
            }
            groupSkipFlushAt = -1.0;
            lastGroup = ivec2(-1);
        }
        bool allowGroupSkip = groupSkipFlushAt < 0.0 && from >= groupSkipNoSkipUntil - 1e-4;
#else
        bool allowGroupSkip = true;
#endif
        ivec2 group = clouds.cell / 8;
        if (allowGroupSkip && any(notEqual(group, lastGroup)))
        {
            lastGroup = group;
            vec4 localBounds = texelFetch(weatherGroups, group, 0);
            ivec2 cellOffset = clouds.cell & 7;
            ivec2 extra = ivec2(clouds.stepDirection.x > 0 ? 7 - cellOffset.x : cellOffset.x,
                               clouds.stepDirection.y > 0 ? 7 - cellOffset.y : cellOffset.y);
            vec2 edge = clouds.nextEdge + vec2(extra) * clouds.edgeSpacing;
            float exitGroup = min(to, min(edge.x, edge.y));
            float c0 = from, c1 = exitGroup;
            bool cloudInGroup = localBounds.y > localBounds.x
                && clipAxis(ray.y, cloudLevel + localBounds.x * cloudTileBlocks - cameraY,
                    cloudLevel + localBounds.y * cloudTileBlocks - cameraY, c0, c1);
            bool emptyGroup = !cloudInGroup;
#if VH_CLOUDS_ONLY == 0
            float p0 = max(from, fallFrom), p1 = min(exitGroup, fallTo);
            bool rainInGroup = crossesFall && localBounds.w > 0.0 && p1 > p0
                && clipAxis(ray.y, -cameraY, cloudLevel + localBounds.z * cloudTileBlocks - cameraY, p0, p1);
            emptyGroup = emptyGroup && !rainInGroup;
#endif
            if (emptyGroup && exitGroup > from)
            {
                // Coalesce consecutive empty 8x8 groups into one dry span [from, emptyRunEnd].
                float emptyRunEnd = exitGroup;
                if (emptyRunEnd < to)
                {
                    GridWalk gWalk = startGrid(ray.xz, cloudOrigin, 8.0 * cloudTileBlocks,
                        weatherGroupSize, emptyRunEnd, to);
                    int maxEmpty = weatherGroupSize.x + weatherGroupSize.y + 4;
                    for (int eg = 0; eg < maxEmpty && emptyRunEnd < to; eg++)
                    {
                        float gEnd = min(to, min(gWalk.nextEdge.x, gWalk.nextEdge.y));
                        if (gEnd > emptyRunEnd)
                        {
                            vec4 gb = texelFetch(weatherGroups, gWalk.cell, 0);
                            float gc0 = emptyRunEnd, gc1 = gEnd;
                            bool gCloud = gb.y > gb.x
                                && clipAxis(ray.y, cloudLevel + gb.x * cloudTileBlocks - cameraY,
                                    cloudLevel + gb.y * cloudTileBlocks - cameraY, gc0, gc1);
                            bool gEmpty = !gCloud;
#if VH_CLOUDS_ONLY == 0
                            float gp0 = max(emptyRunEnd, fallFrom), gp1 = min(gEnd, fallTo);
                            bool gRain = crossesFall && gb.w > 0.0 && gp1 > gp0
                                && clipAxis(ray.y, -cameraY, cloudLevel + gb.z * cloudTileBlocks - cameraY, gp0, gp1);
                            gEmpty = gEmpty && !gRain;
#endif
                            if (!gEmpty) break;
                            emptyRunEnd = gEnd;
                        }
                        if (gEnd >= to) break;
                        advanceGrid(gWalk, gEnd);
                        if (!insideGrid(gWalk, weatherGroupSize)) break;
                    }
                }
#if VH_CLOUDS_ONLY == 0
                if (pendingFrom >= 0.0)
                {
                    if (pendingTo >= from - 0.01)
                    {
                        float kHi = max(0.0, ceil(fallLatticeIndex(pendingTo)));
                        float latticeEnd = min(fallTo, fallLatticeT(kHi));
                        if (latticeEnd >= emptyRunEnd && emptyRunEnd < fallTo)
                        {
                            // Short empty corner clip inside one lattice step: keep pendingFrom open
                            // and walk real cells through emptyRunEnd without splitting the step.
                            groupSkipNoSkipUntil = emptyRunEnd;
                        }
                        else if (latticeEnd > from + 0.01)
                        {
                            // Walk real cells up to latticeEnd so per-cell cloud.b clipping matches direct walk.
                            groupSkipFlushAt = latticeEnd;
                        }
                    }
                    if (groupSkipFlushAt < 0.0 && groupSkipNoSkipUntil < emptyRunEnd - 1e-4)
                    {
                        marchFallSpan(outVolume, pendingFrom, pendingTo, ray, invRainSpan, cloudSize, ground, localInterval);
                        pendingFrom = -1.0;
                        if (outVolume.a >= 0.995) break;
                    }
                }
                if (groupSkipFlushAt < 0.0 && groupSkipNoSkipUntil < emptyRunEnd - 1e-4)
                {
                    float jumpTarget = emptyRunEnd;
                    if (crossesFall && emptyRunEnd < min(to, fallTo))
                    {
                        // Stop at the start of the lattice step straddling emptyRunEnd so real cells
                        // in [tEdge, emptyRunEnd] supply exact per-cell cloud.b clipping before wet cells.
                        float kLo = max(0.0, floor(fallLatticeIndex(emptyRunEnd)));
                        float tEdge = max(max(from, fallFrom), fallLatticeT(kLo));
                        if (tEdge < emptyRunEnd)
                        {
                            jumpTarget = tEdge;
                            groupSkipNoSkipUntil = emptyRunEnd;
                        }
                    }
                    if (jumpTarget > from + 1e-4)
                    {
                        from = jumpTarget;
                        if (from >= to) break;
                        clouds = startGrid(ray.xz, cloudOrigin, cloudTileBlocks, cloudSize, from, to);
                        lastGroup = ivec2(-1);
                        continue;
                    }
                }
#else
                from = emptyRunEnd;
                if (from >= to) break;
                clouds = startGrid(ray.xz, cloudOrigin, cloudTileBlocks, cloudSize, from, to);
                lastGroup = ivec2(-1);
                continue;
#endif
            }
        }
#endif
        float end = min(to, min(clouds.nextEdge.x, clouds.nextEdge.y));
#if USEOIT > 0 && VH_WEATHER_GROUPS > 0 && VH_CLOUDS_ONLY == 0
        if (groupSkipFlushAt >= 0.0 && end > groupSkipFlushAt)
            end = groupSkipFlushAt;
#endif
        if (end > from)
        {
            vec4 cloud = texelFetch(cloudMap, clouds.cell, 0);
            float base = cloudLevel + cloud.b * cloudTileBlocks;
            float top = cloudLevel + cloud.a * cloudTileBlocks;
            vec3 layer = measureCloud(from, end, ray.y, cloud.r, base, top, cloud.g > 0.0);
            vec3 cloudFlash = vec3(0.0);
            if (vhFlashCount > 0 && layer.x > 0.0)
            {
                cloudFlash = flashLight(ray * layer.y, base);
            }
#if VH_CLOUDS_ONLY > 0
            if (layer.x > 0.0)
            {
                vec3 topRestore = cloud.g > 0.0 ? cloudTopLight(ray.y, layer.z, base, top) * unpackRainLift(cloud.g).rgb : vec3(0.0);
                vec3 litCloud = texelFetch(cloudColour, clouds.cell, 0).rgb + topRestore + cloudFlash;
                composite(outVolume, litCloud, layer.x, layer.y);
            }
#else
            float f0 = max(from, fallFrom), f1 = min(end, fallTo);
            bool cellFall = crossesFall && f1 > f0 && clipAxis(ray.y, -cameraY, base - cameraY, f0, f1);
            if (layer.x > 0.0)
            {
                if (ray.y >= 0.0 && cellFall)
                {
                    if (pendingFrom < 0.0) { pendingFrom = f0; pendingTo = f1; }
                    else if (f0 <= pendingTo + 0.01) pendingTo = max(pendingTo, f1);
                    else
                    {
                        marchFallSpan(outVolume, pendingFrom, pendingTo, ray, invRainSpan, cloudSize, ground, localInterval);
                        pendingFrom = f0; pendingTo = f1;
                    }
                    cellFall = false;
                }
                if (pendingFrom >= 0.0)
                {
                    marchFallSpan(outVolume, pendingFrom, pendingTo, ray, invRainSpan, cloudSize, ground, localInterval);
                    pendingFrom = -1.0;
                    if (outVolume.a >= 0.995) break;
                }
                vec3 topRestore = cloud.g > 0.0 ? cloudTopLight(ray.y, layer.z, base, top) * unpackRainLift(cloud.g).rgb : vec3(0.0);
                vec3 litCloud = texelFetch(cloudColour, clouds.cell, 0).rgb + topRestore + cloudFlash;
                if (ray.y < 0.0) composite(outVolume, litCloud, layer.x, layer.y);
                if (cellFall && outVolume.a < 0.965)
                    marchFallSpan(outVolume, f0, f1, ray, invRainSpan, cloudSize, ground, localInterval);
                if (ray.y >= 0.0 && outVolume.a < 0.995) composite(outVolume, litCloud, layer.x, layer.y);
            }
            else if (cellFall)
            {
                if (pendingFrom < 0.0) { pendingFrom = f0; pendingTo = f1; }
                else if (f0 <= pendingTo + 0.01) pendingTo = max(pendingTo, f1);
                else
                {
                    marchFallSpan(outVolume, pendingFrom, pendingTo, ray, invRainSpan, cloudSize, ground, localInterval);
                    pendingFrom = f0; pendingTo = f1;
                }
            }
#endif
        }
        if (end >= to || outVolume.a >= 0.995) break;
        advanceGrid(clouds, end);
        if (!insideGrid(clouds, cloudSize)) break;
        from = end;
    }
#if VH_CLOUDS_ONLY == 0
    if (pendingFrom >= 0.0 && outVolume.a < 0.965)
        marchFallSpan(outVolume, pendingFrom, pendingTo, ray, invRainSpan, cloudSize, ground, localInterval);
#endif
}

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
#if USEOIT > 0
    volumeBins[0] = volumeBins[1] = volumeBins[2] = vec4(0.0);
#endif
#if USEOIT > 0 && VH_CLOUDS_ONLY == 0
    if (traceMode == 1) pixel = min(pixel * 2, textureSize(sceneDepth, 0) - 1);
#endif
    traceVolume(depthPoint(pixel));
#if USEOIT > 0 && VH_CLOUDS_ONLY == 0
    if (traceMode == 1)
    {
        volumeRevealBins = volumeBins[0];
        volumeReveal = volumeBins[1];
        volumeGlow = volumeBins[2];
        volumeNear = vec4(viewStop);
        return;
    }
#endif
#if USEOIT > 0
    if (outVolume.a <= 0.0) discard;
    volumeNear = volumeBins[0];
    volumeMiddle = volumeBins[1];
    volumeFar = volumeBins[2];
    volumeRevealBins = vec4(1.0 - volumeNear.a, 1.0 - volumeMiddle.a, 1.0 - volumeFar.a, 1.0);
    volumeReveal = vec4(1.0 - outVolume.a);
    volumeGlow = vec4(0.0, 0.0, 0.0, outVolume.a);
#endif
}
