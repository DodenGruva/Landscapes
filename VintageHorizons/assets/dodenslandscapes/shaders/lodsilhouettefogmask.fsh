#version 330 core

// Which screen tiles the seam fog can touch (0.5.3-dev.75). One texel per tile of
// fogMaskTileBlocks x fogMaskTileBlocks marched blocks: 1 where any marched ray the upsample
// could read for a pixel of the tile has fog the composite would draw, else 0.
//
// The upsample used to read the nine rays around every screen pixel before it could tell there
// was no fog there, and that check over the whole screen was the larger part of its cost
// (owner's dev.74 capture: 0.22 ms of the fog's 0.39). Now a fog-free pixel reads one texel of
// this mask. A pixel of tile t reads rays from block t*T - 1 to (t + 1)*T + 1 along each axis
// (its nearest marched ray is at most one block past the tile, and the memory's range one block
// further), so that is what each texel looks at.

uniform sampler2D fogLow;
uniform int fogMaskTileBlocks;

layout(location = 0) out float outMask;

void main()
{
    ivec2 lowSize = textureSize(fogLow, 0);
    ivec2 tile = ivec2(gl_FragCoord.xy);
    ivec2 first = tile * fogMaskTileBlocks - ivec2(1);
    int span = fogMaskTileBlocks + 3;
    float strongest = 0.0;
    for (int y = 0; y < span; y++)
        for (int x = 0; x < span; x++)
            strongest = max(strongest, texelFetch(fogLow,
                clamp(first + ivec2(x, y), ivec2(0), lowSize - ivec2(1)), 0).a);
    // The composite draws nothing under 0.002; the upsample stops at the same line.
    outMask = strongest >= 0.002 ? 1.0 : 0.0;
}
