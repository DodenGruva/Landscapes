#version 330 core

// One square per tile of the fog's tile mask (lodsilhouettefogmask.fsh), in screen pixels; a
// tile with no fog the upsample could show collapses to a point, so no pixel of it is started
// (0.5.3-dev.78). On the owner's card a started pixel cost about as much as a finished one, even
// thrown away at once, and the full-screen pass cost the same whatever the fog covered.
//
// Fog shape and depth come from the continuous field and the scene's depth texture, so this
// geometry never carries surfaces of its own: it only says which pixels the upsample shades.

// Which tiles of fogMaskTileBlocks x fogMaskTileBlocks marched blocks have fog any of their
// pixels could read: 1 or 0.
uniform sampler2D fogTileMask;
uniform int fogMaskTileBlocks;
// Screen pixels per marched block along each axis, as the march used.
uniform int fogResolutionScale;
// The screen's size in pixels. Two scalars, not an ivec2: the engine sets a vector of integers
// as floats, which the driver refuses (G42).
uniform int fogFullWidth;
uniform int fogFullHeight;

const ivec2 QuadCorners[6] = ivec2[6](ivec2(0, 0), ivec2(1, 0), ivec2(0, 1),
    ivec2(0, 1), ivec2(1, 0), ivec2(1, 1));

void main()
{
    ivec2 maskSize = textureSize(fogTileMask, 0);
    int quad = gl_VertexID / 6;
    ivec2 tile = ivec2(quad - (quad / maskSize.x) * maskSize.x, quad / maskSize.x);
    ivec2 fullSize = ivec2(max(fogFullWidth, 1), max(fogFullHeight, 1));
    int tilePixels = fogMaskTileBlocks * clamp(fogResolutionScale, 1, 2);
    ivec2 corner = min((tile + QuadCorners[gl_VertexID - quad * 6]) * tilePixels, fullSize);
    bool foggy = texelFetch(fogTileMask, tile, 0).r >= 0.5;
    vec2 pixel = foggy ? vec2(corner) : vec2(0.0);
    gl_Position = vec4(pixel / vec2(fullSize) * 2.0 - 1.0, 0.0, 1.0);
}
