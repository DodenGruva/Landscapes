#version 330 core

uniform sampler2D cloudMap;
uniform sampler2D rainTable;
uniform sampler2D groupBounds;
uniform vec2 cloudOrigin;
uniform vec2 rainOrigin;
uniform float cloudTileBlocks;
uniform float rainTileBlocks;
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
    // Weather cells are world fixed, while cloud cells drift. Include every weather
    // cell that can overlap this group, including one at an exact shared edge.
    vec2 offset = cloudOrigin - rainOrigin;
    ivec2 wetFirst = max(ivec2(0), ivec2(floor((offset + vec2(first) * cloudTileBlocks - 0.01) / rainTileBlocks)));
    ivec2 wetEnd = min(textureSize(rainTable, 0) - 1,
        ivec2(floor((offset + vec2(limit) * cloudTileBlocks + 0.01) / rainTileBlocks)));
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
