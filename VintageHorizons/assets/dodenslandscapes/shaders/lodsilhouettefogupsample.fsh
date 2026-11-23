#version 330 core

// Rebuilds the half-resolution seam fog at full resolution, and keeps a memory of it. The
// result is premultiplied fog written to the fog's own history texture; a separate composite
// pass lays it over the scene. The texture is cleared before this pass, and a pixel with no fog
// to show writes nothing (0.5.3-dev.76): writing zeros over the whole screen was most of this
// pass's cost wherever the fog was thin.
//
// This frame's estimate: each screen pixel blends the four nearest marched rays by position,
// but only as far as each ray ended at about the same distance as this pixel's own: fog
// marched past a far hillside does not bleed onto a near tree in front of it. A pixel whose
// own ray was marched this frame takes it exactly.
//
// The memory (0.5.3-dev.71): the estimate is blended with where the same surface was in the
// previous frame's result. Two things need it. Distant anti-aliasing nudges cached terrain by a
// fraction of a pixel every frame, so along a tree or ridge in the fog a pixel lands on the
// tree one frame and on the ground behind the next, and the fog over them differs a lot: the
// edge flickered with the camera still (owner, 2026-11-22). Averaged over frames it settles
// where the anti-aliased terrain settles. And one-surface blocks march a different texel each
// frame, so over four frames the memory holds every pixel's own ray: full-resolution detail
// far away at half-resolution cost.
//
// History is held to the colours the marched rays around the pixel show this frame, so fog
// cannot trail behind a moving edge. No depth test refuses history: the nudge alone changes
// the depth under an edge pixel every frame, and refusing there would bring the flicker back
// (the same lesson as distant anti-aliasing's 0.4.57).

uniform sampler2D sceneDepth;
uniform sampler2D fogLow;
// The marched ray's length, and which texel of its block it was (x + 2y).
uniform sampler2D fogLowDistance;
// Which checkerboard half of the march's tiles marched this frame (lodsilhouettefogvolume.fsh);
// -1 when all did. A block of the other half holds last frame's ray: a pixel among only such
// blocks takes its fog from the memory, carried with the camera, rather than from a ray one
// frame behind.
uniform int fogMarchParity;
const int SparseTileBlocks = 8;
// Which tiles of fogMaskTileBlocks x fogMaskTileBlocks blocks have any fog this pixel could read
// (lodsilhouettefogmask.fsh): a fog-free pixel stops after one read.
uniform sampler2D fogTileMask;
uniform int fogMaskTileBlocks;
// The previous frame's result, filtered linearly.
uniform sampler2D fogHistory;
uniform mat4 invProjection;
uniform mat4 invView;
// Last frame's projection times its view, and how far the camera moved since.
uniform mat4 prevViewProjection;
uniform vec3 cameraDelta;
// Screen pixels per marched pixel along each axis, as the march used: 2 by default, 1 under
// `.dlfog fullres`, where each pixel finds its own ray exactly and nothing is blended.
uniform int fogResolutionScale;
// The texel one-surface blocks marched this frame (x + 2y); -1 without the memory, when the
// march took the farthest or nearest texel everywhere and nothing is remembered.
uniform int fogSampleCorner;
uniform int fogHistoryValid;
// The share of the memory kept where this pixel's own ray was marched this frame, and where it
// was filled in from its neighbours; less of both while the view turns fast.
uniform float fogMemoryExact;
uniform float fogMemoryFilled;
uniform float fogMemoryFastPixels;
// `.dlfog probe empty` (0.5.3-dev.77, a timing diagnostic): 1 throws every pixel away before any
// read, so a capture shows what this pass costs with no work to do. The fog is not drawn.
uniform int fogResolveProbe;

layout(location = 0) out vec4 outFog;

ivec2 vhClampBlock(ivec2 block)
{
    return clamp(block, ivec2(0), textureSize(fogLow, 0) - ivec2(1));
}

vec4 vhLowFog(ivec2 block)
{
    return texelFetch(fogLow, vhClampBlock(block), 0);
}

vec2 vhLowRay(ivec2 block)
{
    return texelFetch(fogLowDistance, vhClampBlock(block), 0).rg;
}

// Whether a block's ray was marched this frame.
bool vhFresh(ivec2 block)
{
    ivec2 tile = vhClampBlock(block) / SparseTileBlocks;
    return fogMarchParity < 0 || ((tile.x + tile.y) & 1) == fogMarchParity;
}

void main()
{
    if (fogResolveProbe == 1) discard;
    ivec2 fullSize = textureSize(sceneDepth, 0);
    ivec2 texel = clamp(ivec2(gl_FragCoord.xy), ivec2(0), fullSize - ivec2(1));
    int scale = clamp(fogResolutionScale, 1, 2);
    // No fog anywhere this pixel could read: one read decides it, and nothing is written over
    // the cleared texture.
    if (texelFetch(fogTileMask, (texel / scale) / fogMaskTileBlocks, 0).r < 0.5) discard;
    // Where the marched rays lie: this frame's texel of each block when the texels turn, else
    // the middle of each block, as before the memory.
    bool remembering = fogSampleCorner >= 0;
    bool turning = remembering && scale == 2;
    vec2 marchedOffset = turning
        ? vec2(float(fogSampleCorner & 1), float(fogSampleCorner >> 1))
        : vec2(0.5 * float(scale) - 0.5);
    vec2 lowPosition = (vec2(texel) - marchedOffset) / float(scale);
    ivec2 lowBase = ivec2(floor(lowPosition));
    vec2 fraction = lowPosition - vec2(lowBase);

    // The nine marched rays around this pixel: the blend's four, this pixel's own and the range
    // the memory is held to are all among them (0.5.3-dev.74).
    ivec2 centreBlock = ivec2(floor(lowPosition + 0.5));
    vec4 around[9];
    float strongest = 0.0;
    for (int i = 0; i < 9; i++)
    {
        around[i] = vhLowFog(centreBlock + ivec2(i % 3 - 1, i / 3 - 1));
        strongest = max(strongest, around[i].a);
    }
    // None of them has fog the composite would draw: neither the blend nor the memory, held to
    // their range, can either. A pixel in a tile with fog elsewhere stops here, before any
    // depth or history read.
    if (strongest < 0.002) discard;

    // The same endpoint reconstruction as the march, so equal surfaces compare equal.
    float depth = min(texelFetch(sceneDepth, texel, 0).r, 0.999999);
    vec2 screenUv = (vec2(texel) + 0.5) / vec2(fullSize);
    vec4 viewPoint = invProjection * vec4(screenUv * 2.0 - 1.0, depth * 2.0 - 1.0, 1.0);
    bool reconstructs = abs(viewPoint.w) >= 0.0000001;
    vec3 viewPosition = reconstructs ? viewPoint.xyz / viewPoint.w : vec3(0.0);
    float surfaceDistance = length(viewPosition);
    float tolerance = surfaceDistance * 0.03 + 1.0;

    // The blend's four rays: from those marched this frame where there are any.
    ivec2 firstAround = centreBlock - ivec2(1);
    vec4 cornerFog[4];
    float cornerGap[4];
    float cornerWeight[4];
    bool cornerFresh[4];
    bool anyFresh = false;
    for (int corner = 0; corner < 4; corner++)
    {
        ivec2 offset = ivec2(corner & 1, corner >> 1);
        ivec2 unclamped = lowBase + offset;
        ivec2 index = unclamped - firstAround;
        cornerFog[corner] = around[index.y * 3 + index.x];
        cornerGap[corner] = abs(vhLowRay(unclamped).r - surfaceDistance);
        float bilinear = (offset.x == 1 ? fraction.x : 1.0 - fraction.x)
            * (offset.y == 1 ? fraction.y : 1.0 - fraction.y);
        cornerWeight[corner] = bilinear * exp(-cornerGap[corner] / tolerance);
        cornerFresh[corner] = vhFresh(unclamped);
        anyFresh = anyFresh || cornerFresh[corner];
    }
    vec4 blended = vec4(0.0);
    float weights = 0.0;
    vec4 closest = vec4(0.0);
    float closestGap = 1e30;
    for (int corner = 0; corner < 4; corner++)
    {
        if (anyFresh && !cornerFresh[corner]) continue;
        blended += cornerFog[corner] * cornerWeight[corner];
        weights += cornerWeight[corner];
        if (cornerGap[corner] < closestGap)
        {
            closestGap = cornerGap[corner];
            closest = cornerFog[corner];
        }
    }
    // No sample ended near this pixel's surface: take the nearest match rather than a blend.
    vec4 current = weights > 0.001 ? blended / weights : closest;

    // This pixel's own ray, if its block marched it this frame: then it is exact. Without the
    // memory the blend stands as it always did.
    ivec2 ownBlock = vhClampBlock(texel / scale);
    int ownCorner = scale == 2 ? (texel.x & 1) + 2 * (texel.y & 1) : 0;
    vec2 ownRay = vhLowRay(ownBlock);
    bool exact = int(ownRay.y + 0.5) == ownCorner && vhFresh(ownBlock);
    if (exact && (remembering || scale == 1)) current = vhLowFog(ownBlock);

    vec4 result = current;
    if (fogHistoryValid == 1 && remembering && reconstructs)
    {
        // Where this pixel's surface was on screen last frame. The fog lies along the ray in
        // front of it; the surface is the one place on that ray both frames can agree on.
        vec3 relative = (invView * vec4(viewPosition, 1.0)).xyz + cameraDelta;
        vec4 previousClip = prevViewProjection * vec4(relative, 1.0);
        if (previousClip.w > 0.0)
        {
            vec2 previousUv = previousClip.xy / previousClip.w * 0.5 + 0.5;
            if (all(greaterThanEqual(previousUv, vec2(0.0)))
                && all(lessThanEqual(previousUv, vec2(1.0))))
            {
                // History may only say what the rays marched around this pixel this frame could
                // also say: the range they span, which across an edge holds both sides.
                vec4 lo = current;
                vec4 hi = current;
                for (int i = 0; i < 9; i++)
                {
                    lo = min(lo, around[i]);
                    hi = max(hi, around[i]);
                }
                vec4 remembered = clamp(texture(fogHistory, previousUv), lo, hi);
                float motion = length((previousUv - screenUv) * vec2(fullSize));
                float share = (exact ? fogMemoryExact : fogMemoryFilled)
                    * mix(1.0, 0.5, smoothstep(0.0, max(1.0, fogMemoryFastPixels), motion));
                // No ray around this pixel was marched this frame: the memory, carried with the
                // camera, is newer than any of them.
                if (!anyFresh) share = 1.0;
                result = mix(current, remembered, share);
            }
        }
    }
    // A value that is not a number would otherwise never leave the memory while the view is
    // still.
    if (any(isnan(result)) || any(isinf(result))) result = current;
    outFog = clamp(result, vec4(0.0), vec4(1.0));
}
