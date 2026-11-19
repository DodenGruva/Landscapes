#version 330 core

// Diagnostic: each wet weather cell is a solid square prism. The scene depth clips the
// view of the prism at the terrain, and the cloud base at the cell's centre caps its top.
uniform sampler2D sceneDepth;
uniform sampler2D rainTable;
uniform sampler2D cloudMap;
uniform mat4 invProjection;
uniform mat4 invView;
uniform float cameraY;
uniform vec2 rainOrigin;
uniform float rainTileBlocks;
uniform int rainParity;
uniform vec2 cloudOrigin;
uniform float cloudTileBlocks;
uniform float cloudLevel;

#include lodprecipitationground.fsh

layout(location = 0) out vec4 outColor;

// Intersect an interval along a ray whose origin is zero on this axis.
bool clipAxis(float direction, float low, float high, inout float enter, inout float leave)
{
    if (abs(direction) < 1e-7) return low <= 0.0 && high > 0.0;
    float a = low / direction;
    float b = high / direction;
    enter = max(enter, min(a, b));
    leave = min(leave, max(a, b));
    return leave > enter;
}

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    vec2 uv = gl_FragCoord.xy / vec2(textureSize(sceneDepth, 0));
    float depth = min(texelFetch(sceneDepth, pixel, 0).r, 0.999999);
    vec4 viewEnd = invProjection * vec4(uv * 2.0 - 1.0, depth * 2.0 - 1.0, 1.0);
    if (abs(viewEnd.w) < 1e-7) discard;
    vec3 endpoint = (invView * (viewEnd / viewEnd.w)).xyz;
    float enter = 0.0;
    float leave = length(endpoint);
    if (leave < 1e-6) discard;
    vec3 ray = endpoint / leave;
    leave = min(leave, precipitationDistance(ray.xz, precipitationReach));
    GroundWalk ground = startGroundWalk(ray.xz);

    ivec2 size = textureSize(rainTable, 0);
    vec2 rainEnd = rainOrigin + vec2(size) * rainTileBlocks;
    if (!clipAxis(ray.x, rainOrigin.x, rainEnd.x, enter, leave)
        || !clipAxis(ray.z, rainOrigin.y, rainEnd.y, enter, leave)
        || !clipAxis(ray.y, -cameraY, cloudLevel + cloudTileBlocks - cameraY, enter, leave)) discard;

    // Visit each crossed weather cell in depth order, including the one containing the camera.
    vec2 direction = ray.xz;
    vec2 entry = (direction * enter - rainOrigin) / rainTileBlocks;
    ivec2 advance = ivec2(sign(direction));
    ivec2 cell = clamp(ivec2(floor(entry)), ivec2(0), size - 1);
    vec2 edge = rainOrigin + (vec2(cell) + max(vec2(advance), vec2(0.0))) * rainTileBlocks;
    vec2 next = vec2(abs(direction.x) < 1e-7 ? 1e30 : edge.x / direction.x,
                     abs(direction.y) < 1e-7 ? 1e30 : edge.y / direction.y);
    vec2 delta = rainTileBlocks / max(abs(direction), vec2(1e-7));
    ivec2 cloudSize = textureSize(cloudMap, 0);
    for (int i = 0; i < size.x + size.y; i++)
    {
        float end = min(leave, min(next.x, next.y));
        if (end > enter)
        {
            // Only liquid rain (255) gets a diagnostic column.
            vec2 cellOrigin = rainOrigin + vec2(cell) * rainTileBlocks;
            vec2 nearest = clamp(precipitationPlayerOffset, cellOrigin, cellOrigin + rainTileBlocks);
            vec2 fromPlayer = nearest - precipitationPlayerOffset;
            if (dot(fromPlayer, fromPlayer) >= localPrecipitationRadius * localPrecipitationRadius
                && texelFetch(rainTable, cell, 0).g == 1.0)
            {
                vec2 centre = cellOrigin + rainTileBlocks * 0.5;
                ivec2 cloudCell = ivec2(floor((centre - cloudOrigin) / cloudTileBlocks));
                if (all(greaterThanEqual(cloudCell, ivec2(0))) && all(lessThan(cloudCell, cloudSize)))
                {
                    float base = cloudLevel + texelFetch(cloudMap, cloudCell, 0).b * cloudTileBlocks;
                    float from = enter;
                    float to = end;
                    float visibleEnd;
                    if (clipAxis(ray.y, -cameraY, base - cameraY, from, to)
                        && nextPrecipitationSpan(ground, direction, to, from, visibleEnd))
                    {
                        // Alternate two solid colours so even adjacent wet cells show their boundaries.
                        bool alternate = ((cell.x + cell.y + rainParity) & 1) != 0;
                        outColor = vec4(alternate ? vec3(0.02, 0.28, 0.55) : vec3(0.03, 0.7, 0.95), 1.0);
                        return;
                    }
                }
            }
        }
        if (end >= leave) break;
        bool crossX = next.x <= next.y;
        bool crossZ = next.y <= next.x;
        if (crossX) { cell.x += advance.x; next.x += delta.x; }
        if (crossZ) { cell.y += advance.y; next.y += delta.y; }
        if (any(lessThan(cell, ivec2(0))) || any(greaterThanEqual(cell, size))) break;
        enter = max(enter, end);
    }
    discard;
}
