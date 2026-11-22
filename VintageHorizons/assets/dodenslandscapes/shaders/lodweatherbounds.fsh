#version 330 core

uniform sampler2D cloudMap;
uniform sampler2D rainTable;
uniform sampler2D groupBounds;
uniform vec2 cloudOrigin;
uniform vec2 rainOrigin;
uniform float cloudTileBlocks;
uniform float rainTileBlocks;
uniform float cloudLevel;
uniform vec2 windSlant;
uniform int hasWeather;
uniform int reduceBounds;

layout(location = 0) out vec4 bounds;

const int groupBlocks = 8;

void main()
{
    // Values are in cloud tile units. An inverted interval means an empty cloud group.
    bounds = vec4(1e20, -1e20, -1e20, 0.0);
    if (reduceBounds != 0)
    {
        ivec2 size = textureSize(groupBounds, 0);
        for (int y = 0; y < size.y; y++)
        for (int x = 0; x < size.x; x++)
        {
            vec4 group = texelFetch(groupBounds, ivec2(x, y), 0);
            bounds = vec4(min(bounds.x, group.x), max(bounds.yzw, group.yzw));
        }
        return;
    }

    ivec2 first = ivec2(gl_FragCoord.xy) * groupBlocks;
    ivec2 limit = min(first + groupBlocks, textureSize(cloudMap, 0));
    float highestBase = -1e20;
    for (int y = first.y; y < limit.y; y++)
    for (int x = first.x; x < limit.x; x++)
    {
        vec4 tile = texelFetch(cloudMap, ivec2(x, y), 0);
        highestBase = max(highestBase, tile.b);
        if (tile.r > 0.0 && tile.a > tile.b)
        {
            bounds.x = min(bounds.x, tile.b);
            bounds.y = max(bounds.y, tile.a);
        }
    }

    if (hasWeather == 0) return;
    // Weather cells are world fixed, while cloud cells drift. Falling weather also slants
    // downwind below cloudLevel and feathers half a weather cell into adjacent cells, so
    // include every weather cell whose slanted, feathered footprint can enter this group.
    vec2 offset = cloudOrigin - rainOrigin;
    vec2 topShift = windSlant * max(highestBase, 0.0) * cloudTileBlocks;
    vec2 groundShift = -windSlant * cloudLevel;
    vec2 padLow = min(groundShift, topShift) - vec2(0.5 * rainTileBlocks + 0.01);
    vec2 padHigh = max(groundShift, topShift) + vec2(0.5 * rainTileBlocks + 0.01);
    ivec2 wetFirst = max(ivec2(0), ivec2(floor((offset + vec2(first) * cloudTileBlocks + padLow) / rainTileBlocks)));
    ivec2 wetEnd = min(textureSize(rainTable, 0) - 1,
        ivec2(floor((offset + vec2(limit) * cloudTileBlocks + padHigh) / rainTileBlocks)));
    for (int y = wetFirst.y; y <= wetEnd.y; y++)
    for (int x = wetFirst.x; x <= wetEnd.x; x++)
    {
        if (texelFetch(rainTable, ivec2(x, y), 0).g > 0.0)
        {
            bounds.z = highestBase;
            bounds.w = 1.0;
            return;
        }
    }
}
