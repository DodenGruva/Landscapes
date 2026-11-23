#version 330 core

// One full-screen triangle, or on a sparse frame only the tiles that march.
//
// Fog shape and depth come from the continuous field and the scene's depth texture, so this
// geometry never carries surfaces of its own: it only says which pixels the march shades.
//
// A sparse frame marches one checkerboard half of the march's tiles of SparseTileBlocks x
// SparseTileBlocks blocks (fogMarchParity 0 or 1; -1 marches every block). The other half keep
// last frame's rays, and the upsample fills them from the fog's memory. The tiles are drawn as
// squares, so the graphics card never starts work for the others. Each earlier way of skipping
// cost nearly as much as marching (owner's captures): 0.5.3-dev.74 threw away every other block
// and saved nothing, 0.5.3-dev.75 packed each half into a narrower target and made each ray
// dearer, and 0.5.3-dev.76 threw away whole tiles in the shader and saved 17%.
uniform int fogMarchParity;
// The march's size in blocks. Two scalars, not an ivec2: the engine sets a vector of integers
// as floats, which the driver refuses (G42).
uniform int fogLowWidth;
uniform int fogLowHeight;
const int SparseTileBlocks = 8;

const ivec2 QuadCorners[6] = ivec2[6](ivec2(0, 0), ivec2(1, 0), ivec2(0, 1),
    ivec2(0, 1), ivec2(1, 0), ivec2(1, 1));

void main()
{
    if (fogMarchParity < 0)
    {
        vec2 corner = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
        gl_Position = vec4(corner * 2.0 - 1.0, 0.0, 1.0);
        return;
    }
    // Every row holds the same number of this half's tiles, rounded up; a tile past the right
    // edge of a row that has one fewer collapses to a point and draws nothing.
    ivec2 lowSize = ivec2(max(fogLowWidth, 1), max(fogLowHeight, 1));
    int tilesX = (lowSize.x + SparseTileBlocks - 1) / SparseTileBlocks;
    int perRow = (tilesX + 1) / 2;
    int quad = gl_VertexID / 6;
    int row = quad / perRow;
    int column = 2 * (quad - row * perRow) + ((row + fogMarchParity) & 1);
    ivec2 corner = (ivec2(column, row) + QuadCorners[gl_VertexID - quad * 6]) * SparseTileBlocks;
    vec2 block = column < tilesX ? vec2(min(corner, lowSize)) : vec2(0.0);
    gl_Position = vec4(block / vec2(lowSize) * 2.0 - 1.0, 0.0, 1.0);
}
