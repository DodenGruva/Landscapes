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

#if VH_CLOUDS_ONLY == 0
const int Hail = 64;
const int Snow = 128;
const int Rain = 255;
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
float cellHash(ivec3 cell, ivec3 period)
{
    uvec3 key = uvec3(cell & (period - 1));
    uint h = key.x * 2654435761u ^ key.y * 2246822519u ^ key.z * 3266489917u;
    h = (h ^ (h >> 16u)) * 668265263u;
    return float((h ^ (h >> 15u)) & 65535u) / 65535.0;
}

// Sizes are powers of two so the noise is continuous at the coordinate and clock wraps.
float worldNoise(vec3 p, ivec3 size)
{
    vec3 samplePoint = p / vec3(size);
    ivec3 i = ivec3(floor(samplePoint));
    vec3 f = smoothstep(vec3(0.0), vec3(1.0), fract(samplePoint));
    ivec3 period = 8192 / size;
    float a = mix(cellHash(i, period), cellHash(i + ivec3(1, 0, 0), period), f.x);
    float b = mix(cellHash(i + ivec3(0, 0, 1), period), cellHash(i + ivec3(1, 0, 1), period), f.x);
    float c = mix(cellHash(i + ivec3(0, 1, 0), period), cellHash(i + ivec3(1, 1, 0), period), f.x);
    float d = mix(cellHash(i + ivec3(0, 1, 1), period), cellHash(i + ivec3(1, 1, 1), period), f.x);
    return mix(mix(a, b, f.z), mix(c, d, f.z), f.y);
}

// The texture stores the same 16-bit lattice values as cellHash (64x32x64 repeating).
// Keep XZ scales as powers of two dividing 8192 so world-space wrapping stays seamless.
float sampleFoldNoise(vec3 p, vec3 scale)
{
    vec3 q = p / scale;
    vec3 f = smoothstep(vec3(0.0), vec3(1.0), fract(q));
    vec3 uvw = (floor(q) + f + 0.5) / vec3(64.0, 32.0, 64.0);
    return textureLod(rainFoldNoise, uvw, 0.0).r;
}

struct WeatherCell
{
    vec2 c00, c10, c01, c11;
    vec2 originXZ; // Corner c00's centre in camera-relative sheared XZ.
    bool hasWet;
};

vec2 fetchWeather(ivec2 cell, ivec2 size)
{
    if (any(lessThan(cell, ivec2(0))) || any(greaterThanEqual(cell, size))) return vec2(0.0);
    return texelFetch(rainTable, cell, 0).rg;
}

WeatherCell loadWeatherCell(ivec2 dualCell, ivec2 weatherSize, vec2 unslantedDualOrigin)
{
    WeatherCell cell;
    cell.c00 = fetchWeather(dualCell - ivec2(1, 1), weatherSize);
    cell.c10 = fetchWeather(dualCell - ivec2(0, 1), weatherSize);
    cell.c01 = fetchWeather(dualCell - ivec2(1, 0), weatherSize);
    cell.c11 = fetchWeather(dualCell, weatherSize);
    cell.originXZ = unslantedDualOrigin + vec2(dualCell) * rainTileBlocks;
    cell.hasWet = (cell.c00.g + cell.c10.g + cell.c01.g + cell.c11.g) > 0.0;
    return cell;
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
void integrateFall(inout vec4 result, float from, float to, vec3 ray,
    WeatherCell cell, vec3 litCloud, float base)
{
    if (!cell.hasWet || precipitationDensity <= 0.0) return;
    vec3 neutral = vec3(dot(litCloud, vec3(0.299, 0.587, 0.114)));
    vec3 lit = mix(litCloud, neutral, 0.55);

    // Each interval is bounded by weather and cloud cells. Sample more finely nearby, where
    // falling detail resolves, and cap the work even for a near-vertical ray inside one cell.
    int samples = int(clamp(ceil((to - from) / mix(12.0, 30.0, smoothstep(260.0, 900.0, from))), 1.0, 12.0));
    float stepSize = (to - from) / float(samples);
    vec4 codes = vec4(cell.c00.g, cell.c10.g, cell.c01.g, cell.c11.g);
    vec4 isRain = vec4(greaterThan(codes, vec4(0.75)));
    vec4 isSnow = vec4(greaterThan(codes, vec4(0.375))) * vec4(lessThanEqual(codes, vec4(0.75)));
    vec4 isHail = vec4(greaterThan(codes, vec4(0.1))) * vec4(lessThanEqual(codes, vec4(0.375)));
    vec4 isWet = vec4(greaterThan(codes, vec4(0.0)));

    for (int i = 0; i < samples; i++)
    {
        float distance = from + (float(i) + 0.5) * stepSize;
        vec3 point = ray * distance;
        float worldY = point.y + cameraY;
        float below = max(0.0, base - worldY);
        vec2 fromPlayer = point.xz - precipitationPlayerOffset;
        float handoff = smoothstep(localPrecipitationRadius * localPrecipitationRadius,
            fullPrecipitationRadius * fullPrecipitationRadius, dot(fromPlayer, fromPlayer));
        if (handoff <= 0.0) continue;

        // Sheared horizontal coordinates anchored at cloudLevel so the entire precipitation
        // curtain hangs from its cloud and leans downwind (+windSlant) as it falls.
        vec2 slantedXZ = point.xz - windSlant * (cloudLevel - worldY);
        vec2 f = clamp((slantedXZ - cell.originXZ) / rainTileBlocks, 0.0, 1.0);
        vec4 bw = vec4((1.0 - f.x) * (1.0 - f.y), f.x * (1.0 - f.y), (1.0 - f.x) * f.y, f.x * f.y);
        vec4 wet = bw * isWet;
        float wetCover = wet.x + wet.y + wet.z + wet.w;
        if (wetCover <= 1e-4) continue;

        vec3 slantedWorld = vec3(slantedXZ.x + cameraNoiseXZ.x, worldY, slantedXZ.y + cameraNoiseXZ.y);
        // Three world-anchored, wind-slanted octaves from the 3D LUT: broad storm lobes (~128 m),
        // undulating mid-scale curtains (~32 m), and slender rain ribbons/wisps (~16 m).
        // Shorter vertical periods on the medium/fine octaves keep edges organically wavy rather
        // than ruler-straight lines from cloud to ground.
        float broad = sampleFoldNoise(slantedWorld, vec3(128.0, 160.0, 128.0));
        float wisps = sampleFoldNoise(slantedWorld + vec3(317.0, 113.0, 521.0), vec3(32.0, 96.0, 32.0));
        float ribbons = sampleFoldNoise(slantedWorld + vec3(733.0, 41.0, 197.0), vec3(16.0, 128.0, 16.0));
        float edgeNoise = broad * 0.50 + wisps * 0.34 + ribbons * 0.16;

        // Deep inside a storm (wetCover == 1), edgeMask stays 1. At dry boundaries (wetCover == 0),
        // edgeMask stays 0. Across the 50-block edge belt, multi-scale wisps carve irregular bays
        // and protruding feathery curtains, fraying more as the fall descends toward the ground.
        float fray = mix(0.52, 0.72, smoothstep(10.0, 175.0, below));
        float edgeStart = (1.0 - edgeNoise) * fray;
        float edgeRamp = smoothstep(edgeStart, min(1.0, edgeStart + 0.44), wetCover);
        float edgeMask = edgeRamp * mix(edgeRamp, 1.0, 0.60);
        if (edgeMask <= 0.0) continue;

        // Soft cloud-base emergence avoids flat horizontal ceiling cuts; rain still thins gently below.
        float topFade = smoothstep(0.0, 12.0 + 12.0 * (1.0 - edgeNoise), below);
        float underside = mix(0.20, 1.0, topFade) * smoothstep(0.0, 4.0, below)
            * mix(1.0, 0.66, smoothstep(40.0, 200.0, below));
        if (underside <= 0.0) continue;

        float amount = (wet.x * cell.c00.r + wet.y * cell.c10.r
                      + wet.z * cell.c01.r + wet.w * cell.c11.r) / wetCover;
        float strength = pow(amount, 0.72) * precipitationDensity;
        vec3 typeW = vec3(dot(wet, isRain), dot(wet, isSnow), dot(wet, isHail)) / wetCover;
        float detail = 1.0 - smoothstep(230.0, 750.0, distance);

        float extinction = 0.0;
        vec3 colourSum = vec3(0.0);

        if (typeW.x > 0.0)
        {
            float curtain = smoothstep(0.14, 0.86,
                broad * 0.45 + smoothstep(0.20, 0.82, wisps) * 0.35 + smoothstep(0.28, 0.80, ribbons) * 0.20);
            float streak = detail > 0.0 ? smoothstep(0.42, 0.82,
                worldNoise(slantedWorld + vec3(0.0, fallSeconds * 48.0, 0.0), ivec3(8, 64, 8))) : 0.0;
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
            float billow = worldNoise(snowWorld, ivec3(64, 64, 64));
            float e = 0.0038 * (0.43 + 0.49 * billow) * typeW.y;
            vec3 c = lit * (0.85 + 0.15 * billow);
            extinction += e;
            colourSum += c * e;
        }
        if (typeW.z > 0.0)
        {
            vec3 hailWorld = slantedWorld + vec3(0.0, fallSeconds * 30.0, 0.0);
            float pockets = smoothstep(0.30, 0.75, worldNoise(hailWorld, ivec3(32, 64, 32)));
            float e = 0.0021 * (0.28 + 0.76 * pockets) * typeW.z;
            vec3 c = lit * (0.58 + 0.18 * pockets);
            extinction += e;
            colourSum += c * e;
        }

        if (extinction > 0.0)
        {
            composite(result, colourSum / extinction,
                extinction * strength * underside * edgeMask * handoff * stepSize, distance);
            if (result.a >= 0.995) return;
        }
    }
}

void integrateCell(inout vec4 result, float from, float to, vec3 ray,
    WeatherCell weather, vec4 cloud, vec3 litCloud, inout GroundWalk ground, vec2 localInterval)
{
    float base = cloudLevel + cloud.b * cloudTileBlocks;
    float top = cloudLevel + cloud.a * cloudTileBlocks;
    vec2 cloudLayer = measureCloud(from, to, ray.y, cloud.r, base, top);

    float fallFrom = from, fallTo = to;
    bool hasFall = weather.hasWet
        && clipAxis(ray.y, -cameraY, base - cameraY, fallFrom, fallTo);

    // A descending ray crosses the cloud before the falling phase in this cell.
    if (ray.y < 0.0 && cloudLayer.x > 0.0) composite(result, litCloud, cloudLayer.x, cloudLayer.y);
    if (hasFall)
    {
        float end;
        for (int i = 0; i < 5 && result.a < 0.995; i++)
        {
            if (!nextDistantPrecipitationSpan(ground, ray.xz, localInterval, fallTo, fallFrom, end)) break;
            integrateFall(result, fallFrom, end, ray, weather, litCloud, base);
            fallFrom = end;
        }
    }
    if (ray.y >= 0.0 && cloudLayer.x > 0.0) composite(result, litCloud, cloudLayer.x, cloudLayer.y);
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
    ivec2 dualSize = weatherSize + ivec2(1);
    vec2 weatherRayXZ = ray.xz + windSlant * ray.y;
    vec2 unslantedDualOrigin = rainOrigin - vec2(0.5 * rainTileBlocks);
    vec2 dualOrigin = unslantedDualOrigin + windSlant * (cloudLevel - cameraY);
    // The cloud grid can extend beyond a stale or smaller weather footprint. The weather walker
    // starts at its entry and ends at its exit; cloud layers still contribute on either side.
    float weatherFrom = from;
    float weatherTo = min(to, precipitationDistance(ray.xz, precipitationReach));
    GroundWalk ground = startGroundWalk(ray.xz);
    bool crossesWeather = hasWeather != 0 && weatherTo > weatherFrom
        && clipGrid(weatherRayXZ, dualOrigin, vec2(dualSize) * rainTileBlocks, weatherFrom, weatherTo);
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
    from = crossesCloud ? (crossesFall ? min(cloudFrom, fallFrom) : cloudFrom) : fallFrom;
    to = crossesCloud ? (crossesFall ? max(cloudTo, fallTo) : cloudTo) : fallTo;
#endif
#endif
    GridWalk clouds = startGrid(ray.xz, cloudOrigin, cloudTileBlocks, cloudSize, from, to);
#if VH_CLOUDS_ONLY == 0
    GridWalk weather;
#if USEOIT > 0
    // Keep the original intersections inside contributing intervals, even when they only
    // split a cloud, so the existing transparency-bin placement stays intact.
    if (crossesWeather && from < weatherTo)
        weather = startGrid(weatherRayXZ, dualOrigin, rainTileBlocks, dualSize, max(from, weatherFrom), weatherTo);
#else
    if (crossesWeather) weather = startGrid(weatherRayXZ, dualOrigin, rainTileBlocks, dualSize, weatherFrom, weatherTo);
#endif
#endif

#if USEOIT > 0 && VH_WEATHER_GROUPS > 0
    ivec2 lastGroup = ivec2(-1);
#endif
    int maxSegments = cloudSize.x + cloudSize.y + 4;
#if VH_CLOUDS_ONLY == 0
    maxSegments += dualSize.x + dualSize.y;
#endif
    for (int i = 0; i < maxSegments; i++)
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
            float p0 = max(from, weatherFrom), p1 = min(exitGroup, weatherTo);
            bool rainInGroup = crossesFall && localBounds.w > 0.0 && p1 > p0
                && clipAxis(ray.y, -cameraY, cloudLevel + localBounds.z * cloudTileBlocks - cameraY, p0, p1);
            emptyGroup = emptyGroup && !rainInGroup;
#endif
            if (emptyGroup && exitGroup > from)
            {
                from = exitGroup;
                if (from >= to) break;
                clouds = startGrid(ray.xz, cloudOrigin, cloudTileBlocks, cloudSize, from, to);
#if VH_CLOUDS_ONLY == 0
                if (crossesWeather && from >= weatherFrom && from < weatherTo)
                    weather = startGrid(weatherRayXZ, dualOrigin, rainTileBlocks, dualSize, from, weatherTo);
#endif
                continue;
            }
        }
#endif
        float end = min(to, min(clouds.nextEdge.x, clouds.nextEdge.y));
#if VH_CLOUDS_ONLY > 0
        if (end > from)
        {
            vec4 cloud = texelFetch(cloudMap, clouds.cell, 0);
            vec2 layer = measureCloud(from, end, ray.y, cloud.r, cloudLevel + cloud.b * cloudTileBlocks,
                cloudLevel + cloud.a * cloudTileBlocks);
            if (layer.x > 0.0) composite(outVolume, texelFetch(cloudColour, clouds.cell, 0).rgb, layer.x, layer.y);
        }
        if (end >= to || outVolume.a >= 0.995) break;
#else
        bool inWeather = crossesWeather && from >= weatherFrom && from < weatherTo && insideGrid(weather, dualSize);
        if (crossesWeather && from < weatherFrom) end = min(end, weatherFrom);
        if (inWeather) end = min(end, min(weatherTo, min(weather.nextEdge.x, weather.nextEdge.y)));
        if (end > from)
        {
            vec4 cloud = texelFetch(cloudMap, clouds.cell, 0);
            WeatherCell cell = WeatherCell(vec2(0.0), vec2(0.0), vec2(0.0), vec2(0.0), vec2(0.0), false);
            if (inWeather) cell = loadWeatherCell(weather.cell, weatherSize, unslantedDualOrigin);
            if (cell.hasWet)
                integrateCell(outVolume, from, end, ray, cell, cloud,
                    texelFetch(cloudColour, clouds.cell, 0).rgb, ground, localInterval);
            else if (cloud.r > 0.0)
            {
                vec2 layer = measureCloud(from, end, ray.y, cloud.r, cloudLevel + cloud.b * cloudTileBlocks,
                    cloudLevel + cloud.a * cloudTileBlocks);
                if (layer.x > 0.0) composite(outVolume, texelFetch(cloudColour, clouds.cell, 0).rgb, layer.x, layer.y);
            }
        }
        if (end >= to || outVolume.a >= 0.995) break;
        if (inWeather) advanceGrid(weather, end);
#endif
        advanceGrid(clouds, end);
        if (!insideGrid(clouds, cloudSize)) break;
        from = end;
    }
}

#if USEOIT > 0 && VH_CLOUDS_ONLY == 0
vec4 gatherHalf(int layer, ivec2 pixel)
{
    if (layer == 0) return texelFetch(halfNear, pixel, 0);
    if (layer == 1) return texelFetch(halfMiddle, pixel, 0);
    return texelFetch(halfFar, pixel, 0);
}

bool resolveHalf(ivec2 fullPixel, vec4 viewEnd)
{
    ivec2 size = textureSize(halfDepth, 0);
    ivec2 anchor = fullPixel / 2;
    ivec2 odd = fullPixel & ivec2(1);
    float fullStop = abs(viewEnd.z) / max(abs(viewEnd.w), 1e-7);
    vec4 blended[3] = vec4[3](vec4(0.0), vec4(0.0), vec4(0.0));
    vec4 first[3];
    for (int corner = 0; corner < 4; corner++)
    {
        ivec2 offset = ivec2(corner & 1, corner >> 1);
        if (any(greaterThan(offset, odd))) continue;
        ivec2 tap = min(anchor + offset, size - 1);
        float stop = texelFetch(halfDepth, tap, 0).r;
        // Re-trace across terrain or water depth changes, including ridge silhouettes.
        if (abs(fullStop - stop) > max(1.5, min(fullStop, stop) * 0.035)) return false;
        for (int layer = 0; layer < 3; layer++)
        {
            vec4 value = gatherHalf(layer, tap);
            if (corner == 0) first[layer] = value;
            // Preserve sharp boundaries between cloud bodies even against uninterrupted sky.
            if ((value.a <= 0.001) != (first[layer].a <= 0.001)
                || any(greaterThan(abs(value - first[layer]), vec4(0.065)))) return false;
            blended[layer] += value;
        }
    }
    float weight = 1.0 / float((1 + odd.x) * (1 + odd.y));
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
