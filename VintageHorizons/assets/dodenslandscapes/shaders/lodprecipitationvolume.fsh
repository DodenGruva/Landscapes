#version 330 core

// Premultiplied cloud and precipitation colour, composited front to back along one ray.
// Grids can have different origins: weather is world-anchored and the cloud grid drifts.
uniform sampler2D sceneDepth;
uniform sampler2D liquidDepth;
uniform sampler2D rainTable;
uniform sampler2D cloudMap;
uniform sampler2D cloudColour;
uniform mat4 invProjection;
uniform mat4 invView;
uniform float cameraY;
uniform vec2 cameraNoiseXZ; // Camera world XZ wrapped at 8192 blocks.
uniform vec2 rainOrigin;
uniform vec2 cloudOrigin;
uniform float rainTileBlocks;
uniform float cloudTileBlocks;
uniform float cloudLevel;
uniform float fallSeconds; // Wrapped at 4096 seconds.
uniform vec2 windSlant; // Horizontal blocks per block of fall.
uniform float rainTone;
uniform float precipitationDensity;
uniform int hasWeather;

#if USEOIT > 0
layout(location = 0) out vec4 volumeRevealBins;
layout(location = 1) out vec4 volumeReveal;
layout(location = 2) out vec4 volumeGlow;
layout(location = 3) out vec4 volumeNear;
layout(location = 4) out vec4 volumeMiddle;
layout(location = 5) out vec4 volumeFar;
vec4 volumeBins[3];
vec4 outVolume;
#else
layout(location = 0) out vec4 outVolume;
#endif

const int Hail = 64;
const int Snow = 128;
const int Rain = 255;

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

float fallingGrains(vec3 p, ivec3 size, float radius)
{
    vec3 scaled = p / vec3(size);
    ivec3 cell = ivec3(floor(scaled));
    ivec3 period = 8192 / size;
    vec3 centre = vec3(cellHash(cell, period), cellHash(cell + ivec3(37, 11, 3), period),
                       cellHash(cell + ivec3(13, 17, 29), period));
    float d = length(fract(scaled) - mix(vec3(0.22), vec3(0.78), centre));
    return 1.0 - smoothstep(radius * 0.4, radius, d);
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

void integrateFall(inout vec4 result, float from, float to, vec3 ray,
    vec2 weather, vec3 litCloud, float base)
{
    int kind = int(round(weather.g * 255.0));
    if ((kind != Rain && kind != Snow && kind != Hail) || precipitationDensity <= 0.0 || to <= 36.0) return;
    from = max(from, 36.0);
    vec3 neutral = vec3(dot(litCloud, vec3(0.299, 0.587, 0.114)));
    vec3 lit = mix(litCloud, neutral, 0.55);
    float strength = pow(weather.r, 0.72) * precipitationDensity;

    // Each interval is bounded by weather and cloud cells. Sample more finely nearby, where
    // falling detail resolves, and cap the work even for a near-vertical ray inside one cell.
    int samples = int(clamp(ceil((to - from) / mix(12.0, 33.0, smoothstep(260.0, 900.0, from))), 1.0, 12.0));
    float stepSize = (to - from) / float(samples);
    for (int i = 0; i < samples; i++)
    {
        float distance = from + (float(i) + 0.5) * stepSize;
        vec3 point = ray * distance;
        vec3 world = vec3(point.x + cameraNoiseXZ.x, point.y + cameraY, point.z + cameraNoiseXZ.y);
        float below = max(0.0, base - world.y);
        float underside = mix(0.6, 1.0, smoothstep(0.0, 10.0, below))
            * mix(1.0, 0.68, smoothstep(35.0, 200.0, below));
        float handoff = smoothstep(36.0, 92.0, distance);
        float detail = 1.0 - smoothstep(230.0, 750.0, distance);
        float extinction;
        vec3 colour;

        if (kind == Rain)
        {
            world.xz += windSlant * world.y;
            float folds = smoothstep(0.19, 0.82, worldNoise(world, ivec3(128, 256, 128)));
            float streak = detail > 0.0 ? smoothstep(0.44, 0.82,
                worldNoise(world + vec3(0.0, fallSeconds * 48.0, 0.0), ivec3(8, 64, 8))) : 0.0;
            extinction = 0.0044 * mix(0.16, 1.0, folds) * mix(1.0, 0.7 + 0.8 * streak, detail);
            colour = lit * rainTone * mix(1.0, 1.35, detail * streak);
        }
        else if (kind == Snow)
        {
            world.xz += windSlant * world.y * 2.5;
            world.x += 6.0 * sin((world.y + fallSeconds * 10.0) * (6.2831853 / 64.0));
            float billow = worldNoise(world, ivec3(64, 64, 64));
            float flake = detail > 0.0 ? fallingGrains(world + vec3(0.0, fallSeconds * 6.0, 0.0),
                ivec3(16, 16, 16), 0.21) * detail : 0.0;
            extinction = 0.0038 * (0.43 + 0.49 * billow + 2.6 * flake);
            colour = lit * mix(0.92, 1.40, flake);
        }
        else
        {
            world.xz += windSlant * world.y * 0.6;
            float pockets = worldNoise(world, ivec3(64, 128, 64));
            float pellet = detail > 0.0 ? fallingGrains(world + vec3(0.0, fallSeconds * 30.0, 0.0),
                ivec3(8, 16, 8), 0.15) * detail : 0.0;
            extinction = 0.0021 * (0.36 + 0.60 * pockets + 6.0 * pellet);
            colour = lit * mix(0.66, 1.55, pellet);
        }

        composite(result, colour, extinction * strength * underside * handoff * stepSize, distance);
        if (result.a >= 0.995) return;
    }
}

void integrateCell(inout vec4 result, float from, float to, vec3 ray,
    vec2 weather, vec4 cloud, vec3 litCloud)
{
    float base = cloudLevel + cloud.b * cloudTileBlocks;
    float top = cloudLevel + cloud.a * cloudTileBlocks;
    float cloudFrom = from, cloudTo = to;
    float cloudDepth = 0.0;
    if (cloud.r > 0.0 && clipAxis(ray.y, base - cameraY, top - cameraY, cloudFrom, cloudTo))
        cloudDepth = cloud.r * (cloudTo - cloudFrom) / cloudTileBlocks;

    float fallFrom = from, fallTo = to;
    bool hasFall = weather.g > 0.0
        && clipAxis(ray.y, -cameraY, base - cameraY, fallFrom, fallTo);

    // A descending ray crosses the cloud before the falling phase in this cell.
    float cloudDistance = (cloudFrom + cloudTo) * 0.5;
    if (ray.y < 0.0 && cloudDepth > 0.0) composite(result, litCloud, cloudDepth, cloudDistance);
    if (hasFall && result.a < 0.995) integrateFall(result, fallFrom, fallTo, ray, weather, litCloud, base);
    if (ray.y >= 0.0 && cloudDepth > 0.0) composite(result, litCloud, cloudDepth, cloudDistance);
}

void traceVolume()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    ivec2 sceneSize = textureSize(sceneDepth, 0);
    vec2 uv = gl_FragCoord.xy / vec2(sceneSize);
    ivec2 waterSize = textureSize(liquidDepth, 0);
    ivec2 waterPixel = clamp(ivec2(uv * vec2(waterSize)), ivec2(0), waterSize - 1);
    float depth = min(texelFetch(sceneDepth, pixel, 0).r, texelFetch(liquidDepth, waterPixel, 0).r);
    vec4 viewEnd = invProjection * vec4(uv * 2.0 - 1.0, min(depth, 0.999999) * 2.0 - 1.0, 1.0);
    outVolume = vec4(0.0);
    if (abs(viewEnd.w) < 1e-7) return;
    vec3 endpoint = (invView * (viewEnd / viewEnd.w)).xyz;
    float to = length(endpoint);
    if (to < 0.001) return;
    vec3 ray = endpoint / to;

    ivec2 weatherSize = textureSize(rainTable, 0);
    ivec2 cloudSize = textureSize(cloudMap, 0);
    float from = 0.0;
    if (!clipGrid(ray.xz, cloudOrigin, vec2(cloudSize) * cloudTileBlocks, from, to)
        || !clipAxis(ray.y, -cameraY, cloudLevel + 11.0 * cloudTileBlocks - cameraY, from, to)) return;
    // The cloud grid can extend beyond a stale or smaller weather footprint. The weather walker
    // starts at its entry and ends at its exit; cloud layers still contribute on either side.
    float weatherFrom = from, weatherTo = to;
    bool crossesWeather = hasWeather != 0
        && clipGrid(ray.xz, rainOrigin, vec2(weatherSize) * rainTileBlocks, weatherFrom, weatherTo);
    GridWalk clouds = startGrid(ray.xz, cloudOrigin, cloudTileBlocks, cloudSize, from, to);
    GridWalk weather;
    if (crossesWeather) weather = startGrid(ray.xz, rainOrigin, rainTileBlocks, weatherSize, weatherFrom, weatherTo);

    int maxSegments = cloudSize.x + cloudSize.y + weatherSize.x + weatherSize.y + 4;
    for (int i = 0; i < maxSegments; i++)
    {
        float end = min(to, min(clouds.nextEdge.x, clouds.nextEdge.y));
        bool inWeather = crossesWeather && from >= weatherFrom && from < weatherTo && insideGrid(weather, weatherSize);
        if (crossesWeather && from < weatherFrom) end = min(end, weatherFrom);
        if (inWeather) end = min(end, min(weatherTo, min(weather.nextEdge.x, weather.nextEdge.y)));
        if (end > from)
        {
            vec2 amount = inWeather ? texelFetch(rainTable, weather.cell, 0).rg : vec2(0.0);
            vec4 cloud = texelFetch(cloudMap, clouds.cell, 0);
            if (amount.g > 0.0 || cloud.r > 0.0)
                integrateCell(outVolume, from, end, ray, amount, cloud, texelFetch(cloudColour, clouds.cell, 0).rgb);
        }
        if (end >= to || outVolume.a >= 0.995) break;
        if (inWeather) advanceGrid(weather, end);
        advanceGrid(clouds, end);
        if (!insideGrid(clouds, cloudSize)) break;
        from = end;
    }
}

void main()
{
#if USEOIT > 0
    volumeBins[0] = volumeBins[1] = volumeBins[2] = vec4(0.0);
#endif
    traceVolume();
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
