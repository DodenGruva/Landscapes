#version 330 core
// Dedicated lightweight depth-aware upsample for half-resolution clouds and precipitation.
// Keeping resolve separate from traceVolume avoids allocating full raymarch register
// state across full-resolution pixels and eliminates full-resolution fallback warp stalls.
uniform sampler2D sceneDepth;
uniform sampler2D liquidDepth;
uniform sampler2D weatherBounds;
uniform sampler2D halfNear;
uniform sampler2D halfMiddle;
uniform sampler2D halfFar;
uniform sampler2D halfDepth;
uniform mat4 invProjection;
uniform mat4 invView;
uniform float cameraY;
uniform float cloudTileBlocks;
uniform float cloudLevel;
uniform vec2 precipitationPlayerOffset;

const float localPrecipitationRadius = 104.0;

layout(location = 0) out vec4 volumeRevealBins;
layout(location = 1) out vec4 volumeReveal;
layout(location = 2) out vec4 volumeGlow;
layout(location = 3) out vec4 volumeNear;
layout(location = 4) out vec4 volumeMiddle;
layout(location = 5) out vec4 volumeFar;

float pixelDepthStop(ivec2 pixel, out vec2 uv, out float ndcZ)
{
    ivec2 sceneSize = textureSize(sceneDepth, 0);
    uv = (vec2(pixel) + 0.5) / vec2(sceneSize);
    ivec2 waterSize = textureSize(liquidDepth, 0);
    ivec2 waterPixel = clamp(ivec2(uv * vec2(waterSize)), ivec2(0), waterSize - 1);
    float depth = min(texelFetch(sceneDepth, pixel, 0).r, texelFetch(liquidDepth, waterPixel, 0).r);
    ndcZ = min(depth, 0.999999) * 2.0 - 1.0;
    vec2 zw = invProjection[2].zw * ndcZ + invProjection[3].zw;
    return abs(zw.x) / max(abs(zw.y), 1e-7);
}

bool clipY(float rayY, float low, float high, float to)
{
    if (abs(rayY) < 1e-7) return low <= 0.0 && high > 0.0;
    vec2 hits = vec2(low, high) / rayY;
    return min(to, max(hits.x, hits.y)) > max(0.0, min(hits.x, hits.y));
}

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    ivec2 halfSize = textureSize(halfDepth, 0);
    vec4 bounds = texelFetch(weatherBounds, ivec2(0), 0);
    float cloudLow = cloudLevel + bounds.x * cloudTileBlocks;
    float cloudHigh = cloudLevel + bounds.y * cloudTileBlocks;
    float minCloudDist = bounds.y > bounds.x ? max(0.0, max(cloudLow - cameraY, cameraY - cloudHigh)) : 1e30;
    float minFallDist = bounds.w > 0.0 ? max(0.0, localPrecipitationRadius - length(precipitationPlayerOffset)) : 1e30;
    float minWeatherDist = min(minCloudDist, minFallDist);
    bool hasNear = minWeatherDist < 19.46;
    bool hasMiddle = minWeatherDist < 104.45;

    vec4 v0 = vec4(0.0), v1 = vec4(0.0), v2 = vec4(0.0);

    if (((pixel.x | pixel.y) & 1) == 0)
    {
        ivec2 tap = min(pixel / 2, halfSize - 1);
        if (hasNear) v0 = texelFetch(halfNear, tap, 0);
        if (hasMiddle) v1 = texelFetch(halfMiddle, tap, 0);
        v2 = texelFetch(halfFar, tap, 0);
    }
    else
    {
        vec2 uv;
        float ndcZ;
        float fullStop = pixelDepthStop(pixel, uv, ndcZ);
        ivec2 anchor = pixel / 2;
        ivec2 odd = pixel & ivec2(1);

        int matched = 0;
        float closestDiff = 1e30;
        ivec2 closestTap = min(anchor, halfSize - 1);

        for (int corner = 0; corner < 4; corner++)
        {
            ivec2 offset = ivec2(corner & 1, corner >> 1);
            if (any(greaterThan(offset, odd))) continue;
            ivec2 tap = min(anchor + offset, halfSize - 1);
            float stop = texelFetch(halfDepth, tap, 0).r;
            float diff = abs(fullStop - stop);
            if (diff < closestDiff)
            {
                closestDiff = diff;
                closestTap = tap;
            }
            if (diff <= max(1.5, min(fullStop, stop) * 0.035))
            {
                if (hasNear) v0 += texelFetch(halfNear, tap, 0);
                if (hasMiddle) v1 += texelFetch(halfMiddle, tap, 0);
                v2 += texelFetch(halfFar, tap, 0);
                matched++;
            }
        }

        if (matched > 0)
        {
            float inv = 1.0 / float(matched);
            v0 *= inv;
            v1 *= inv;
            v2 *= inv;
        }
        else
        {
            // Rare 1-pixel silhouette: discard immediately when the ray ends strictly before
            // both distant precipitation and the cloud layer (e.g. foreground trees or ridges).
            vec4 viewEnd = invProjection * vec4(uv * 2.0 - 1.0, ndcZ, 1.0);
            if (abs(viewEnd.w) < 1e-7) discard;
            vec3 endpoint = (invView * (viewEnd / viewEnd.w)).xyz;
            float to = length(endpoint);
            float rayY = endpoint.y / max(to, 1e-5);
            bool maybeFall = bounds.w > 0.0 && to > minFallDist
                && clipY(rayY, -cameraY, cloudLevel + bounds.z * cloudTileBlocks - cameraY, to);
            bool maybeCloud = bounds.y > bounds.x && to > minCloudDist
                && clipY(rayY, cloudLow - cameraY, cloudHigh - cameraY, to);
            if (!maybeFall && !maybeCloud) discard;

            // Search the immediate 3x3 half-res neighborhood for a depth-matching tap.
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                ivec2 tap = clamp(anchor + ivec2(dx, dy), ivec2(0), halfSize - 1);
                float stop = texelFetch(halfDepth, tap, 0).r;
                float diff = abs(fullStop - stop);
                if (diff < closestDiff)
                {
                    closestDiff = diff;
                    closestTap = tap;
                }
                if (diff <= max(1.5, min(fullStop, stop) * 0.035))
                {
                    if (hasNear) v0 += texelFetch(halfNear, tap, 0);
                    if (hasMiddle) v1 += texelFetch(halfMiddle, tap, 0);
                    v2 += texelFetch(halfFar, tap, 0);
                    matched++;
                }
            }
            if (matched > 0)
            {
                float inv = 1.0 / float(matched);
                v0 *= inv;
                v1 *= inv;
                v2 *= inv;
            }
            else
            {
                if (hasNear) v0 = texelFetch(halfNear, closestTap, 0);
                if (hasMiddle) v1 = texelFetch(halfMiddle, closestTap, 0);
                v2 = texelFetch(halfFar, closestTap, 0);
            }
        }
    }

    float totalAlpha = 1.0 - (1.0 - v0.a) * (1.0 - v1.a) * (1.0 - v2.a);
    if (totalAlpha <= 0.0) discard;
    volumeNear = v0;
    volumeMiddle = v1;
    volumeFar = v2;
    volumeRevealBins = vec4(1.0 - v0.a, 1.0 - v1.a, 1.0 - v2.a, 1.0);
    volumeReveal = vec4(1.0 - totalAlpha);
    volumeGlow = vec4(0.0, 0.0, 0.0, totalAlpha);
}
