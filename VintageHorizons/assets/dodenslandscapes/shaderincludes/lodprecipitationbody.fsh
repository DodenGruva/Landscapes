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
uniform int traceMode; // 0 full resolution, 1 trace to half resolution, 2 resolve
uniform sampler2D halfNear;
uniform sampler2D halfMiddle;
uniform sampler2D halfFar;
uniform sampler2D halfDepth;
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

#if VH_CLOUDS_ONLY == 0
// The 3D texture stores the 16-bit lattice hash values (64x32x64 repeating).
// Keep XZ scales as powers of two dividing 8192 so world-space wrapping stays seamless.
float sampleFoldNoise(vec3 p, vec3 scale)
{
    vec3 q = p / scale;
    vec3 f = smoothstep(vec3(0.0), vec3(1.0), fract(q));
    vec3 uvw = (floor(q) + f + 0.5) / vec3(64.0, 32.0, 64.0);
    return textureLod(rainFoldNoise, uvw, 0.0).r;
}
#endif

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

vec2 measureCloud(float from, float to, float rayY, float opacity, float base, float top)
{
    if (opacity > 0.0 && clipAxis(rayY, base - cameraY, top - cameraY, from, to))
        return vec2(opacity * (to - from) / cloudTileBlocks, (from + to) * 0.5);
    return vec2(0.0);
}

#if VH_CLOUDS_ONLY == 0
// Integrate falling precipitation across [from, to] on a deterministic quadratic distance lattice
// T(k) = 18*k + 0.65*k^2 (18.7 m near -> ~95 m at 3 km, covering 5 km in <= 76 steps).
// Snapping to a fixed ray-distance lattice keeps samples identical across cloud or group splits.
void marchFallSpan(inout vec4 result, float from, float to, vec3 ray,
    vec2 invRainSpan, ivec2 cloudSize, inout GroundWalk ground, vec2 localInterval)
{
    if (precipitationDensity <= 0.0 || to <= from || result.a >= 0.985) return;
    float spanFrom = from;
    for (int spanIdx = 0; spanIdx < 32 && spanFrom < to && result.a < 0.985; spanIdx++)
    {
        float spanEnd;
        if (!nextDistantPrecipitationSpan(ground, ray.xz, localInterval, to, spanFrom, spanEnd)) break;
        float k = max(0.0, floor((-18.0 + sqrt(324.0 + 2.6 * spanFrom)) / 1.3));
        float t0 = 18.0 * k + 0.65 * k * k;
        for (int s = 0; s < 84 && t0 < spanEnd && result.a < 0.985; s++)
        {
            float k1 = k + 1.0;
            float t1 = 18.0 * k1 + 0.65 * k1 * k1;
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
            float base = cloudLevel + texelFetch(cloudMap, cloudCell, 0).b * cloudTileBlocks;
            float below = base - worldY;
            if (below <= 0.0) continue;

            vec2 fromPlayer = point.xz - precipitationPlayerOffset;
            float handoff = smoothstep(localPrecipitationRadius * localPrecipitationRadius,
                fullPrecipitationRadius * fullPrecipitationRadius, dot(fromPlayer, fromPlayer));
            if (handoff <= 0.0) continue;

            vec3 typeW = w.rgb / wetCover;
            vec3 slantedWorld = vec3(slantedXZ.x + cameraNoiseXZ.x, worldY, slantedXZ.y + cameraNoiseXZ.y);
            bool onEdge = wetCover < 0.999;

            // Sample only the noise octaves resolved at this distance and needed by edge or rain.
            float broad = 0.5;
            float wisps = 0.5;
            float ribbons = 0.5;
            float edgeNoise = 0.5;
            float edgeMask = 1.0;

            if (onEdge || typeW.x > 0.0)
            {
                broad = sampleFoldNoise(slantedWorld, vec3(128.0, 160.0, 128.0));
                float wispDetail = 1.0 - smoothstep(1400.0, 2200.0, distance);
                if (wispDetail > 0.0)
                    wisps = mix(0.5, sampleFoldNoise(slantedWorld + vec3(317.0, 113.0, 521.0), vec3(32.0, 96.0, 32.0)), wispDetail);
                float ribbonDetail = 1.0 - smoothstep(650.0, 1250.0, distance);
                if (ribbonDetail > 0.0)
                    ribbons = mix(0.5, sampleFoldNoise(slantedWorld + vec3(733.0, 41.0, 197.0), vec3(16.0, 128.0, 16.0)), ribbonDetail);
                edgeNoise = broad * 0.50 + wisps * 0.34 + ribbons * 0.16;

                if (onEdge)
                {
                    // Deep inside a storm (wetCover == 1), edgeMask stays 1. Across the 50-block edge
                    // belt, multi-scale wisps carve irregular bays and protruding feathery curtains.
                    float fray = mix(0.52, 0.72, smoothstep(10.0, 175.0, below));
                    float edgeStart = (1.0 - edgeNoise) * fray;
                    float edgeRamp = smoothstep(edgeStart, min(1.0, edgeStart + 0.44), wetCover);
                    edgeMask = edgeRamp * mix(edgeRamp, 1.0, 0.60);
                    if (edgeMask <= 0.0) continue;
                }
            }

            // Soft cloud-base emergence avoids flat horizontal ceiling cuts; rain still thins gently below.
            float topFade = smoothstep(0.0, 12.0 + 12.0 * (1.0 - edgeNoise), below);
            float underside = mix(0.20, 1.0, topFade) * smoothstep(0.0, 4.0, below)
                * mix(1.0, 0.66, smoothstep(40.0, 200.0, below));
            if (underside <= 0.0) continue;

            vec3 litCloud = texelFetch(cloudColour, cloudCell, 0).rgb;
            vec3 neutral = vec3(dot(litCloud, vec3(0.299, 0.587, 0.114)));
            vec3 lit = mix(litCloud, neutral, 0.55);

            float amount = w.a / wetCover;
            float strength = pow(amount, 0.72) * precipitationDensity;
            float detail = 1.0 - smoothstep(230.0, 750.0, distance);

            float extinction = 0.0;
            vec3 colourSum = vec3(0.0);

            if (typeW.x > 0.0)
            {
                float curtain = smoothstep(0.14, 0.86,
                    broad * 0.45 + smoothstep(0.20, 0.82, wisps) * 0.35 + smoothstep(0.28, 0.80, ribbons) * 0.20);
                float streak = detail > 0.0 ? smoothstep(0.42, 0.82,
                    sampleFoldNoise(slantedWorld + vec3(0.0, fallSeconds * 48.0, 0.0), vec3(8.0, 64.0, 8.0))) : 0.0;
                float e = 0.0048 * mix(0.12, 1.0, curtain) * mix(1.0, 0.7 + 0.8 * streak, detail) * typeW.x;
                vec3 c = lit * rainTone * mix(0.92, 1.08, ribbons) * mix(1.0, 1.35, detail * streak);
                extinction += e;
                colourSum += c * e;
            }
            if (typeW.y > 0.0)
            {
                vec3 snowWorld = vec3(point.x + cameraNoiseXZ.x - windSlant.x * (cloudLevel - worldY) * 2.0,
                                      worldY + fallSeconds * 6.0,
                                      point.z + cameraNoiseXZ.y - windSlant.y * (cloudLevel - worldY) * 2.0);
                float billow = sampleFoldNoise(snowWorld, vec3(64.0, 64.0, 64.0));
                float e = 0.0038 * (0.43 + 0.49 * billow) * typeW.y;
                vec3 c = lit * (0.85 + 0.15 * billow);
                extinction += e;
                colourSum += c * e;
            }
            if (typeW.z > 0.0)
            {
                vec3 hailWorld = slantedWorld + vec3(0.0, fallSeconds * 30.0, 0.0);
                float pockets = smoothstep(0.30, 0.75, sampleFoldNoise(hailWorld, vec3(32.0, 64.0, 32.0)));
                float e = 0.0021 * (0.28 + 0.76 * pockets) * typeW.z;
                vec3 c = lit * (0.58 + 0.18 * pockets);
                extinction += e;
                colourSum += c * e;
            }

            if (extinction > 0.0)
                composite(result, colourSum / extinction,
                    extinction * strength * underside * edgeMask * handoff * dt, distance);
        }
        spanFrom = spanEnd;
    }
}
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
#endif
#if USEOIT > 0
    // Even broad storms have empty space above and below the contributing layers.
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
    float fallFrom = weatherFrom, fallTo = weatherTo;
    bool crossesFall = crossesWeather && bounds.w > 0.0
        && !(weatherFrom >= localInterval.x && weatherTo <= localInterval.y)
        && clipAxis(ray.y, -cameraY, cloudLevel + bounds.z * cloudTileBlocks - cameraY, fallFrom, fallTo);
    if (!crossesCloud && !crossesFall) return;
    // Fast path: ray stays strictly below all clouds, so skip the cloud grid walk completely.
    if (!crossesCloud)
    {
        marchFallSpan(outVolume, fallFrom, fallTo, ray, invRainSpan, cloudSize, ground, localInterval);
        return;
    }
    from = crossesFall ? min(cloudFrom, fallFrom) : cloudFrom;
    to = crossesFall ? max(cloudTo, fallTo) : cloudTo;
#endif
#else
    float cloudFrom = from;
    float fallFrom = weatherFrom, fallTo = weatherTo;
    bool crossesFall = crossesWeather
        && !(weatherFrom >= localInterval.x && weatherTo <= localInterval.y);
#endif

#if VH_CLOUDS_ONLY == 0
    float pendingFrom = -1.0, pendingTo = -1.0;
    // Carry any precipitation strictly ahead of the cloud envelope into the pending span
    // without walking cloud cells below the cloud base or splitting the distance lattice.
    if (crossesFall && fallFrom < cloudFrom)
    {
        pendingFrom = fallFrom;
        pendingTo = min(fallTo, cloudFrom);
        fallFrom = pendingTo;
        from = max(from, cloudFrom);
    }
#endif

    GridWalk clouds = startGrid(ray.xz, cloudOrigin, cloudTileBlocks, cloudSize, from, to);
#if USEOIT > 0 && VH_WEATHER_GROUPS > 0
    ivec2 lastGroup = ivec2(-1);
#endif
    int maxSegments = cloudSize.x + cloudSize.y + 4;
    for (int i = 0; i < maxSegments && from < to; i++)
    {
#if USEOIT > 0 && VH_WEATHER_GROUPS > 0
        ivec2 group = clouds.cell / 8;
        if (any(notEqual(group, lastGroup)))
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
                from = exitGroup;
                if (from >= to) break;
                clouds = startGrid(ray.xz, cloudOrigin, cloudTileBlocks, cloudSize, from, to);
                continue;
            }
        }
#endif
        float end = min(to, min(clouds.nextEdge.x, clouds.nextEdge.y));
        if (end > from)
        {
            vec4 cloud = texelFetch(cloudMap, clouds.cell, 0);
            float base = cloudLevel + cloud.b * cloudTileBlocks;
            float top = cloudLevel + cloud.a * cloudTileBlocks;
            vec2 layer = measureCloud(from, end, ray.y, cloud.r, base, top);
#if VH_CLOUDS_ONLY > 0
            if (layer.x > 0.0) composite(outVolume, texelFetch(cloudColour, clouds.cell, 0).rgb, layer.x, layer.y);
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
                vec3 litCloud = texelFetch(cloudColour, clouds.cell, 0).rgb;
                if (ray.y < 0.0) composite(outVolume, litCloud, layer.x, layer.y);
                if (cellFall && outVolume.a < 0.985)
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
    if (pendingFrom >= 0.0 && outVolume.a < 0.985)
        marchFallSpan(outVolume, pendingFrom, pendingTo, ray, invRainSpan, cloudSize, ground, localInterval);
#endif
}

#if USEOIT > 0 && VH_CLOUDS_ONLY == 0
bool resolveHalf(ivec2 fullPixel, vec4 viewEnd)
{
    ivec2 size = textureSize(halfDepth, 0);
    ivec2 anchor = fullPixel / 2;
    ivec2 odd = fullPixel & ivec2(1);
    float fullStop = abs(viewEnd.z) / max(abs(viewEnd.w), 1e-7);
    vec4 blended[3] = vec4[3](vec4(0.0), vec4(0.0), vec4(0.0));
    vec4 first[3];
    int matched = 0;
    bool allEmpty = true;
    float maxTapStop = 0.0;

    for (int corner = 0; corner < 4; corner++)
    {
        ivec2 offset = ivec2(corner & 1, corner >> 1);
        if (any(greaterThan(offset, odd))) continue;
        ivec2 tap = min(anchor + offset, size - 1);
        float stop = texelFetch(halfDepth, tap, 0).r;
        maxTapStop = max(maxTapStop, stop);
        vec4 v0 = texelFetch(halfNear, tap, 0);
        vec4 v1 = texelFetch(halfMiddle, tap, 0);
        vec4 v2 = texelFetch(halfFar, tap, 0);
        if (v0.a > 0.0005 || v1.a > 0.0005 || v2.a > 0.0005) allEmpty = false;

        // Only blend half-resolution taps on the same side of any depth silhouette;
        // 1-pixel ridges or gaps with no depth-matching tap fall through to a full trace.
        if (abs(fullStop - stop) <= max(1.5, min(fullStop, stop) * 0.035))
        {
            if (matched == 0)
            {
                first[0] = v0;
                first[1] = v1;
                first[2] = v2;
            }
            else
            {
                // Preserve sharp boundaries between cloud bodies even against uninterrupted sky.
                if ((v0.a <= 0.001) != (first[0].a <= 0.001) || any(greaterThan(abs(v0 - first[0]), vec4(0.065)))
                    || (v1.a <= 0.001) != (first[1].a <= 0.001) || any(greaterThan(abs(v1 - first[1]), vec4(0.065)))
                    || (v2.a <= 0.001) != (first[2].a <= 0.001) || any(greaterThan(abs(v2 - first[2]), vec4(0.065))))
                    return false;
            }
            blended[0] += v0;
            blended[1] += v1;
            blended[2] += v2;
            matched++;
        }
    }

    // If every surrounding half-res tap saw clear air at least as far as this pixel,
    // a depth discontinuity (e.g. foliage or terrain edge) cannot hold clouds or rain.
    if (allEmpty && fullStop <= maxTapStop + max(1.5, maxTapStop * 0.035))
    {
        outVolume.a = 0.0;
        return true;
    }
    if (matched == 0) return false;

    float weight = 1.0 / float(matched);
    for (int layer = 0; layer < 3; layer++) volumeBins[layer] = blended[layer] * weight;
    outVolume.a = 1.0 - (1.0 - volumeBins[0].a) * (1.0 - volumeBins[1].a) * (1.0 - volumeBins[2].a);
    return true;
}
#endif

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
#if USEOIT > 0
    volumeBins[0] = volumeBins[1] = volumeBins[2] = vec4(0.0);
#endif
#if USEOIT > 0 && VH_CLOUDS_ONLY == 0
    if (traceMode == 2 && ((pixel.x | pixel.y) & 1) == 0)
    {
        ivec2 tap = min(pixel / 2, textureSize(halfDepth, 0) - 1);
        volumeBins[0] = texelFetch(halfNear, tap, 0);
        volumeBins[1] = texelFetch(halfMiddle, tap, 0);
        volumeBins[2] = texelFetch(halfFar, tap, 0);
        outVolume.a = 1.0 - (1.0 - volumeBins[0].a) * (1.0 - volumeBins[1].a) * (1.0 - volumeBins[2].a);
    }
    else
    {
        if (traceMode == 1) pixel = min(pixel * 2, textureSize(sceneDepth, 0) - 1);
        vec4 viewEnd = depthPoint(pixel);
        if (traceMode != 2 || !resolveHalf(pixel, viewEnd)) traceVolume(viewEnd);
        if (traceMode == 1)
        {
            volumeRevealBins = volumeBins[0];
            volumeReveal = volumeBins[1];
            volumeGlow = volumeBins[2];
            volumeNear = vec4(viewStop);
            return;
        }
    }
#else
    traceVolume(depthPoint(pixel));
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
