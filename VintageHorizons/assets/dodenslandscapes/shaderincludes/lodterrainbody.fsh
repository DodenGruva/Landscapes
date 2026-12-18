#include lodfragmentinputs.fsh
#ifndef VH_NO_SEAM
#include lodownership.fsh
#endif
#ifndef VH_WATER_DEPTH
#define VH_BLOCK_LIGHT 1
in vec2 vhLightTexel;
flat in vec2 vhLightTile;
#ifndef VH_NO_SEAM

// The engine's own per-position choices, bit for bit (GameMath, decompiled 1.22.7), so a block
// in the band wears the same picture, turned the same way, as vanilla gives the block beside it
// - and the one it becomes when vanilla takes it over. Unsigned throughout: GLSL wraps uint
// arithmetic exactly as the engine's unchecked int arithmetic does.
uint vhRotl(uint x, uint r) { return (x << r) | (x >> (32u - r)); }

uint vhMurmurStep(uint h, int v)
{
    h ^= vhRotl(uint(v) * 0xcc9e2d51u, 15u) * 0x1b873593u;
    return vhRotl(h, 13u) * 5u + 0xe6546b64u;
}

// GameMath.MurmurHash3(x, y, z), as its uint bits.
uint vhMurmur3(ivec3 p)
{
    uint h = vhMurmurStep(vhMurmurStep(vhMurmurStep(0x90u, p.x), p.y), p.z) ^ 3u;
    h = (h ^ (h >> 16u)) * 0x85ebca6bu;
    h = (h ^ (h >> 13u)) * 0xc2b2ae35u;
    return h ^ (h >> 16u);
}

// GameMath.Mod(int k, n): the remainder that is never negative.
uint vhModSigned(uint k, uint n)
{
    if (int(k) >= 0) return k % n;
    uint r = (~k + 1u) % n;
    return r == 0u ? 0u : n - r;
}

// GameMath.oaatHashUMany, three rounds.
uint vhOaat(uint x)
{
    for (int i = 0; i < 3; i++)
    {
        x += x << 10u; x ^= x >> 6u; x += x << 3u; x ^= x >> 11u; x += x << 15u;
    }
    return x;
}

// GameMath.Mod(int k, n) for a signed k. GLSL leaves % on a negative operand undefined, so
// the remainder is taken on the bits as vhModSigned takes it.
int vhModInt(int k, int n)
{
    return int(vhModSigned(uint(k), uint(n)));
}

// BakedCompositeTexture.GetTiledTexturesSelector: which of a tiled texture's pictures a face
// at p wears. Side is the engine's tile side (0 north, 1 east, 2 south, 3 west, 4 up, 5 down),
// turn the texture's own quarter turn, count the tiles, width how many the picture is wide.
int vhTileSelector(int side, ivec3 p, int width, int count, int turn)
{
    int n = count / width;
    int a = p.x, b = p.y, c = p.z;
    if (side == 0) { a = p.x; b = p.z; c = p.y; }
    else if (side == 1) { a = p.z; b = -p.x; c = p.y; }
    else if (side == 2) { a = -p.x; b = p.z; c = p.y; }
    else if (side == 3) { a = -p.z; b = -p.x; c = p.y; }
    else if (side == 5) { c = -p.z; }
    if (turn == 0) return vhModInt(-a + b, width) + width * vhModInt(-c, n);
    if (turn == 1) return vhModInt(c + b, width) + width * vhModInt(a, n);
    if (turn == 2) return vhModInt(a + b, width) + width * vhModInt(c, n);
    return vhModInt(-c + b, width) + width * vhModInt(-a, n);
}

// Picture `index` of one face's run of alternates (start * 16 + count - 1) in the pool under the
// twelve slot rows (LodBlockTextureRegistry.PoolRows).
vec4 vhPoolPicture(int run, uint index)
{
    int at = (run >> 4) + int(index);
    int width = textureSize(blockTable, 0).x;
    return texelFetch(blockTable, ivec2(at % width, 12 + at / width), 0);
}
#endif
#endif
void main()
{
#ifndef VH_WATER_DEPTH
    // Hoist screen-space derivatives into uniform control flow before any discard in
    // lodownershiptest.fsh or foliage cutouts. Computing dFdx/dFdy after a per-pixel discard
    // leaves surviving 2x2 quad partners reading killed helper lanes (GLSL 6.4/8.14), which
    // tilted seam normals on odd scanlines/columns and turned land dark and water opaque.
    vec3 vhWorldDx = dFdx(worldPos.xyz);
    vec3 vhWorldDy = dFdy(worldPos.xyz);
#ifndef VH_NO_SEAM
    vec3 vhDslDx = dFdx(sectionLocal);
    vec3 vhDslDy = dFdy(sectionLocal);
#endif
#ifndef VH_PACKED
    vec2 vhTerrainPosDx = dFdx(terrainPos.xz);
    vec2 vhTerrainPosDy = dFdy(terrainPos.xz);
#endif
#ifndef VH_PURE_SOLID
    vec2 vhPlaneUvDx = vec2(0.0);
    vec2 vhPlaneUvDy = vec2(0.0);
    if (vhFaceAxis >= 4)
    {
        vhPlaneUvDx = dFdx(vhPlaneUv);
        vhPlaneUvDy = dFdy(vhPlaneUv);
    }
#endif
#endif
#ifdef VH_NO_SEAM
    int ownershipBand = 0;
    float bandWeight = 0.0;
#else
#include lodownershiptest.fsh
#endif
    // How far this fragment is from vanilla's own ground, as a 0..1 ramp: 1 at the seam,
    // 0 at the far edge of the band. Derived from the same integer section origin plus
    // section-local offset the ownership test above uses, for the same reason - a summed
    // world coordinate rounds a fragment near a cell edge onto its neighbour at large world
    // coordinates. Cells outside the field's window are ordinary cached terrain.
#ifdef VH_WATER_DEPTH
    // The same water mesh, warping and ownership as the colour pass. Thin plants
    // share the CPU buffer but must never become water in the liquid-depth image.
    if (ownershipBand != 1) discard;
    outColor = vec4(1.0);
#else
#ifndef VH_NO_SEAM
#include lodbanddebug.fsh
#endif
#include lodsurfacecolor.fsh
    float vhTextureShown = 0.0;
#ifndef VH_PURE_SOLID
    // A reed's crossed plane wears the sheet the game's own far model wears, at every distance
    // the planes reach rather than only in the band. The game's reeds take no shading by facing.
    // Leaves (5, or 6 for a flat top) tile their sheet. With the vertex stage's shade under other
    // leaves, which averages 0.84 over real forest, these come out about 11% under the plain 0.78
    // and 0.95 they had: those read 5-13% over the game's own trees, with bright ground between.
    if (vhFaceAxis >= 4)
    {
        shade = vhFaceAxis >= 5 ? 0.82 : 1.0;
        vec2 vhSheetUv = vhFaceAxis >= 5 ? fract(vhPlaneUv) : vhPlaneUv;
        // Nearly edge-on a flat top's cut-outs blur into a solid bar across the tree. How much of
        // the sheet faces the camera is the ratio of its two footprints on screen, and the top
        // dissolves between 30 and 14 degrees, in a pattern the anti-aliasing smooths over.
        if (vhFaceAxis == 6)
        {
            float vhFacing = abs(vhPlaneUvDx.x * vhPlaneUvDy.y - vhPlaneUvDx.y * vhPlaneUvDy.x)
                / max(max(dot(vhPlaneUvDx, vhPlaneUvDx), dot(vhPlaneUvDy, vhPlaneUvDy)), 1e-9);
            float vhDither = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
            if (vhFacing < mix(0.25, 0.5, vhDither)) discard;
        }
        // A standing leaf tile is a rectangle, and with Dense Leaves its straight edges showed as
        // square canopies (owner, 2026-11-03). Its corners are rounded off, unevenly, so each tile
        // reads as a puff and stacked tiles notch between them, as the game's overlapping leaves
        // do. Only the corners: the ragged cut fades to nothing along an edge, or every tile
        // boundary up a stack would open a seam. Flat tops stay whole, or a canopy would be dots.
        if (vhFaceAxis == 5)
        {
            const float vhCornerRadius = 0.6;
            vec2 vhCorner = max(abs(vhSheetUv * 2.0 - 1.0) - (1.0 - vhCornerRadius), 0.0) / vhCornerRadius;
            float vhCornerSq = dot(vhCorner, vhCorner);
            if (vhCornerSq > 1.0) discard;
            if (vhCornerSq > 0.4 && vhCorner.x > 0.0 && vhCorner.y > 0.0)
            {
                float vhRagged = fract(sin(dot(floor(vhSheetUv * 16.0), vec2(12.9898, 78.233))) * 43758.5453);
                if (vhCornerSq > 1.0 - 0.6 * vhRagged * min(vhCorner.x, vhCorner.y)) discard;
            }
        }
        vec4 vhSheet = vhBlockSlot >= 0
            ? texelFetch(blockTable, ivec2(vhBlockSlot, 0), 0)
            : vec4(0.0);
        if (vhSheet.z > vhSheet.x)
        {
            vec2 vhSheetSize = vhSheet.zw - vhSheet.xy;
            vec2 vhSheetFootprint = max(abs(vhPlaneUvDx), abs(vhPlaneUvDy))
                * vhSheetSize * blockAtlasSize;
            float vhSheetMip = log2(max(max(vhSheetFootprint.x, vhSheetFootprint.y), 1.0));
            // Past three levels a tile starts to borrow its neighbours in the shared atlas.
            float vhSheetLod = min(max(vhSheetMip - blockTextureDetail, 0.0), 3.0);
            vec4 vhFoliage = textureLod(blockAtlas, vhSheet.xy + vhSheetUv * vhSheetSize, vhSheetLod);
            vec4 vhMeanRow = vec4(0.0);
            vec4 vhCob = vec4(0.0);
            if (vhFaceAxis == 4)
            {
                vhMeanRow = texelFetch(blockTable, ivec2(vhBlockSlot, 2), 0);
                if (vhMeanRow.a > 0.5)
                {
                    vec4 vhCobs = texelFetch(blockTable, ivec2(vhBlockSlot, 3), 0);
                    vhCob = textureLod(blockAtlas,
                        vhCobs.xy + vhSheetUv * (vhCobs.zw - vhCobs.xy), vhSheetLod);
                }
            }

            // Mips average thin stems with the clear pixels around them, so a fixed test would
            // lose the plant with distance. The test falls with them to keep it standing.
            float vhCoverage = max(vhFoliage.a, vhCob.a);
            if (vhCoverage < mix(0.5, 0.12, vhSheetLod / 3.0)) discard;

            if (vhFaceAxis >= 5) vhMeanRow = texelFetch(blockTable, ivec2(vhBlockSlot, 2), 0);

            // Clear texels store a colour the game never shows, and mips stir it into their
            // neighbours, so the pattern bows out where the mean is the better answer (G302).
            // A crop's clear texels hold its own mean, so it keeps its picture (row 1's alpha).
            float vhSheetHold = texelFetch(blockTable, ivec2(vhBlockSlot, 1), 0).a > 1.5
                ? 1.0 : clamp(2.0 - vhSheetLod, 0.0, 1.0);
            float vhSheetDetail = clamp(blockTextureMipLimit - vhSheetMip, 0.0, 1.0) * vhSheetHold;
            vec3 vhFoliageTexel = mix(vhMeanRow.rgb, vhFoliage.rgb, vhFoliage.a);
            albedo *= mix(vec3(1.0), vhFoliageTexel / max(vhMeanRow.rgb, vec3(0.02)), vhSheetDetail);
            albedo = mix(albedo, vhCob.rgb, vhCob.a * vhSheetDetail);
        }
    }
#endif

    vec3 vhSnowColor = (vhSnowAlbedo.r + vhSnowAlbedo.g + vhSnowAlbedo.b) > 0.0
        ? vhSnowAlbedo : vec3(0.898, 0.896, 0.974);
    float vhSnowUpness = !translucent ? clamp(normal.y, 0.0, 1.0) : 0.0;
    // Band 3 (when fresh or non-snowable) and full predicted seasonal snow (>= 0.999 on
    // stale snowable exposed tops) both route into vanilla's live snow texture slot.
    // Requiring normal.y > 0.5 keeps vertical walls (even in VH_PURE_SOLID where vhFaceAxis
    // is defined as 1 and derivative normals can carry tiny positive float noise) and downward
    // faces off the snow path; vhFaceAxis < 4 preserves leaf-top cutout planes (vhFaceAxis == 6).
    bool vhObservedSnowTop = !translucent && vhFullSnowCover && vhFaceAxis < 4
#ifndef VH_PURE_SOLID
        && (vhFaceAxis == 0 || vhFaceAxis == 1)
#endif
        && normal.y > 0.5;
    // Stale snowable tops with a valid seasonal prediction use vhPredictedSnow (adding winter
    // snow or melting winter-captured band-3 ground back to grass/soil). Fresh L0 quadrants hold
    // their exact captured state without falling through to the legacy altitude snow line;
    // non-snowable faces and unobserved/spread cells preserve captured band 3 and the fallback.
    float vhSnowMix = !translucent
        ? (vhUsePredictedSnow
            ? vhPredictedSnow
            : (vhHoldCapturedSnow
                ? (band == 3 ? 1.0 : 0.0)
                : (band == 3 ? 1.0 : smoothstep(snowLineAtVertex, snowLineAtVertex + 24.0, yLevel)))) * vhSnowUpness
        : 0.0;
    if (vhObservedSnowTop) albedo = vhSnowColor;

#ifndef VH_NO_SEAM
    // Real vanilla texels, where the band asks for them.
    //
    // The table rows are read HERE rather than in the vertex stage. They are wanted only by a
    // fragment that is inside the band, on an opaque quad that carries a slot, with textures
    // switched on - and the band is a ring of the screen, against millions of vertices. Read
    // per vertex they were three dependent fetches and eleven floats of flat varying paid by
    // every vertex in the view, textures on or off. See lodterrainbody.vsh's vhBlockSlot.
    //
    // Observed snow tops swap to vanilla's live snow slot instead of sampling the buried ground
    // beneath, falling back to flat vhSnowColor (with far-field breakup) when no slot is live.
    int vhTexSlot = vhObservedSnowTop
        ? (vhSnowTextureSlot > 0 ? vhSnowTextureSlot : -1)
        : vhBlockSlot;
    if (!translucent && blockTextureEnabled == 1 && bandWeight > 0.0 && vhTexSlot >= 0
        && vhFaceAxis < 4)
    {
        // Which face this is: the vertex stage's exact answer for packed quads, the derivative
        // normal's guess otherwise. A wrong guess here puts the side texture on a top, laid
        // along the block, which is what NVIDIA showed on grass (2026-10-21).
        bool vhWall = vhFaceAxis != 0 ? vhFaceAxis != 1 : abs(normal.y) <= 0.5;
        bool vhAlongX = vhFaceAxis != 0 ? vhFaceAxis == 2 : abs(normal.x) > 0.5;
        // Row 0 is the top atlas rectangle; walls read their own rectangle and mean (rows 4 and 5
        // for faces along X, rows 6 and 7 for faces along Z). Selecting the row before fetching
        // avoids a wasted row-0 fetch on every wall fragment. An empty rectangle means the slot
        // describes no texture. Row 1 is the averaged colour and was consumed as this quad's
        // albedo already.
        int vhWallRow = vhAlongX ? 4 : 6;
        int vhRectRow = vhWall ? vhWallRow : 0;
        vec4 vhBlockRect = texelFetch(blockTable, ivec2(vhTexSlot, vhRectRow), 0);
        int vhMeanRowIndex = vhWall ? vhWallRow + 1 : 2;
        if (vhBlockRect.z > vhBlockRect.x)
        {
            // Which block this is and where on its face, from the integer section origin plus
            // the section-local position, as ownership and the speckle address it. The world
            // position this used to take is a float of hundreds of thousands of blocks, which
            // carries a block to 1/32 near the default spawn - one texel of a 32-pixel tile -
            // and to 1/16 past 524,288, where every second texel was skipped. Section origins
            // are whole blocks, so the fraction is the same and exact.
            //
            // The face's own plane is snapped (see snapToPlane) and stepped inward: a top at
            // y = 110 belongs to block 109, an east wall at x = 8 to block 7. Back faces are
            // culled, so the derivative normal faces the camera and its sign is the face's.
            bool vhOutward = !vhWall ? normal.y > 0.0 : (vhAlongX ? normal.x > 0.0 : normal.z > 0.0);
            ivec3 vhCell = ivec3(floor(sectionLocal));
            vec2 vhAcross;
            vec2 vhAcrossDx;
            vec2 vhAcrossDy;
            if (!vhWall)
            {
                float vhPlane = snapToPlane(sectionLocal.y, 1.0);
                vhCell.y = vhOutward ? int(ceil(vhPlane)) - 1 : int(floor(vhPlane));
                vhAcross = sectionLocal.xz;
                vhAcrossDx = vhDslDx.xz;
                vhAcrossDy = vhDslDy.xz;
            }
            else if (vhAlongX)
            {
                float vhPlane = snapToPlane(sectionLocal.x, 1.0);
                vhCell.x = vhOutward ? int(ceil(vhPlane)) - 1 : int(floor(vhPlane));
                vhAcross = sectionLocal.zy;
                vhAcrossDx = vhDslDx.zy;
                vhAcrossDy = vhDslDy.zy;
            }
            else
            {
                float vhPlane = snapToPlane(sectionLocal.z, 1.0);
                vhCell.z = vhOutward ? int(ceil(vhPlane)) - 1 : int(floor(vhPlane));
                vhAcross = sectionLocal.xy;
                vhAcrossDx = vhDslDx.xy;
                vhAcrossDy = vhDslDy.xy;
            }
            ivec3 vhBlock = ivec3(maskSectionOriginX * 32 + vhCell.x, vhCell.y,
                maskSectionOriginZ * 32 + vhCell.z);
            // Snow sits one block above the supporting block (game:snowlayer-1 at y + 1),
            // so hashing vhBlock + (0, 1, 0) matches vanilla's alternate selection per block.
            ivec3 vhHashBlock = vhObservedSnowTop ? vhBlock + ivec3(0, 1, 0) : vhBlock;
            vec2 vhWithin = fract(vhAcross);

            // Where on the texture each corner of the face lands, as the engine lays it
            // (CubeFaceVertices with DrawBlockFace; CubeMeshUtil for JSON shapes). Walls stand
            // upright and read left to right seen from outside. A plain cube's top lies turned
            // half round from a JSON cube's.
            vec4 vhVary = texelFetch(blockTable, ivec2(vhTexSlot, 10), 0);
            int vhFlags = int(vhVary.x + 0.5);
            bool vhJson = (vhFlags & 1) != 0;
            vec2 vhSt;
            if (!vhWall) vhSt = vhJson ? vhWithin : 1.0 - vhWithin;
            else vhSt = vec2(vhOutward != vhAlongX ? vhWithin.x : 1.0 - vhWithin.x, 1.0 - vhWithin.y);

            // The picture the engine picks here, and how a JSON cube is turned.
            int vhRun = int((!vhWall ? vhVary.y : (vhAlongX ? vhVary.z : vhVary.w)) + 0.5);
            uint vhPictures = vhRun > 0 ? uint(vhRun & 15) + 1u : 0u;
            if (vhJson)
            {
                // JsonTesselator: MurmurHash3Mod over every variant, the height left out
                // unless the block randomizes on all three axes. A variant is a texture
                // alternate and a shape alternate at once, each taken modulo its own count.
                vec4 vhTurns = texelFetch(blockTable, ivec2(vhTexSlot, 11), 0);
                uint vhChoices = uint(vhTurns.x + 0.5);
                if (vhChoices > 1u)
                {
                    ivec3 vhAt = vhHashBlock;
                    if ((vhFlags & 8) == 0) vhAt.y = 0;
                    uint vhPick = vhModSigned(vhMurmur3(vhAt), vhChoices);
                    uint vhShapes = uint(vhTurns.y + 0.5);
                    if (!vhWall && vhShapes > 0u)
                    {
                        // A quarter turn about Y carries the top's pattern round with it
                        // (Mat4f.RotateXYZ: x' = x cos + z sin, z' = z cos - x sin). The walls'
                        // reading does not change: each turns onto a face read the same way.
                        uint vhQuarter = (uint(vhTurns.z + 0.5) >> (2u * (vhPick % vhShapes))) & 3u;
                        vec2 vhC = vhSt - 0.5;
                        if (vhQuarter == 1u) vhSt = vec2(-vhC.y, vhC.x) + 0.5;
                        else if (vhQuarter == 2u) vhSt = 0.5 - vhC;
                        else if (vhQuarter == 3u) vhSt = vec2(vhC.y, -vhC.x) + 0.5;
                    }
                    if (vhPictures > 1u)
                        vhBlockRect = vhPoolPicture(vhRun, vhPick % vhPictures);
                }
            }
            else if (vhPictures > 1u && (vhFlags & 16) != 0)
            {
                // CubeTesselator's tiles, asked before alternates: laid by position, the
                // picture the selector names modulo the count (wavy sea-floor sand).
                int vhTileInfo = int(texelFetch(blockTable, ivec2(vhTexSlot, 11), 0).w + 0.5);
                int vhSide = !vhWall ? (vhOutward ? 4 : 5)
                    : (vhAlongX ? (vhOutward ? 1 : 3) : (vhOutward ? 2 : 0));
                int vhTile = vhTileSelector(vhSide, vhHashBlock, max(vhTileInfo >> 2, 1),
                    int(vhPictures), vhTileInfo & 3);
                vhBlockRect = vhPoolPicture(vhRun, uint(vhModInt(vhTile, int(vhPictures))));
            }
            else if (vhPictures > 1u)
            {
                // CubeTesselator: GameMath.Mod(MurmurHash3(x, y, z), count), one hash for
                // every face. TopsoilTesselator: oaatHashU(x, y, z) % count.
                uint vhIndex = (vhFlags & 4) != 0
                    ? (vhOaat(uint(vhHashBlock.x)) ^ vhOaat(uint(vhHashBlock.y)) ^ vhOaat(uint(vhHashBlock.z))) % vhPictures
                    : vhModSigned(vhMurmur3(vhHashBlock), vhPictures);
                vhBlockRect = vhPoolPicture(vhRun, vhIndex);
            }

            vec2 rectSize = vhBlockRect.zw - vhBlockRect.xy;
            // Never exactly on the far edge, where a nearest lookup would land in the next tile.
            vec2 blockUv = vhBlockRect.xy + clamp(vhSt, 0.0, 0.99999) * rectSize;

            // How far into the mip chain this fragment is asking to go, by the GL rule the
            // hardware uses for vanilla's own ground: the longer of the two screen steps,
            // measured in texels. Deep mips blend a block's tile into its neighbours' in the
            // shared atlas, which would put another block's colour on this ground, so past a
            // limit the texture bows out and the averaged colour - what a fully minified
            // texture converges to anyway - takes over. That is also free performance: the
            // far field never pays for a fetch.
            //
            // The limit cannot be cautious. The seam sits hundreds of blocks out, where one
            // block covers a few pixels and a 32-pixel tile is already asking for mip three
            // or four, so a low limit would remove the texture at exactly the distance it
            // exists for. Each axis in its own pixels: U by the atlas width, V by its height.
            vec2 vhTexels = rectSize * blockAtlasSize;
            vec2 vhStepX = vhAcrossDx * vhTexels;
            vec2 vhStepY = vhAcrossDy * vhTexels;
            float mipWanted = 0.5 * log2(max(max(dot(vhStepX, vhStepX), dot(vhStepY, vhStepY)), 1.0));
            float mipFade = clamp(blockTextureMipLimit - mipWanted, 0.0, 1.0);

            float textureAmount = bandWeight * clamp(blockTextureStrength, 0.0, 1.0) * mipFade;
            if (!vhObservedSnowTop && vhSnowMix >= 0.999) textureAmount = 0.0;
            vhTextureShown = !vhObservedSnowTop ? textureAmount * (1.0 - vhSnowMix) : textureAmount;
            if (textureAmount > 0.0)
            {
                // Row 2, or the wall's mean row, is the sampled texture's own mean, with alpha
                // flagging whether a grass-style overlay exists; row 3 is that overlay's
                // rectangle. Deferred inside textureAmount > 0 so minified far-band fragments
                // skip both table fetches cleanly.
                vec4 vhMeanRow = texelFetch(blockTable, ivec2(vhTexSlot, vhMeanRowIndex), 0);
                vec3 vhBlockMean = vhMeanRow.rgb;
                vec4 vhBlockOverlay = vhMeanRow.a > 0.5
                    ? texelFetch(blockTable, ivec2(vhTexSlot, 3), 0)
                    : vec4(0.0);

                // Variation around the block's colour, never the colour itself. Dividing the
                // texel by its own texture's mean leaves a number that is 1 where the texture
                // is average and swings either side of it where it has detail, so the ground
                // keeps exactly the colour it had and gains the pattern. Taking the texel
                // directly instead drew grass as bare soil: the green is an overlay
                // composited over a brown base, and the base is what the atlas holds. An
                // alternate picture divides by the first one's mean, so it stays as much
                // brighter or darker than its siblings as it is in the game.
                //
                // Explicit level, not the inferred one: fract() tears once per block, so a
                // GPU left to derive the level itself picks the coarsest mip on every block
                // boundary and draws a grid of grey lines. At groundTextureDetail 0 it is the
                // level vanilla's own hardware lookup picks; the atlas object, its filter and
                // its mip cap are the game's.
                float sampleLod = max(mipWanted - groundTextureDetail, 0.0);
                // A see-through texel shows nothing in the game, but it still stores a colour,
                // and dividing that by the mean is not variation - it is whatever the file kept.
                // Cattails' block-colour texture is 97% clear pixels stored as pure white over a
                // dark-brown cob mean, so the cube blew out to a glowing lime, day and night
                // (owner screenshots, 2026-10-22). Read clear texels as the mean itself: no
                // pattern where the game draws nothing. Leaves and crops store about their mean
                // there already, and opaque ground is untouched.
                vec4 baseTexel = textureLod(blockAtlas, blockUv, sampleLod);
                vec3 texel = mix(vhBlockMean, baseTexel.rgb, baseTexel.a);

                // Grass over soil, composited exactly the way the engine's own top-soil
                // shader does it: soil * (1 - grass.a) + grass * grass.a, per pixel. On a top
                // the engine mirrors the grass by MurmurHash3Mod(x, y, z, 4) - not, or across,
                // along, or both (TopsoilTesselator's rotIndex) - over unmirrored soil.
                if (vhBlockOverlay.z > vhBlockOverlay.x)
                {
                    vec2 vhOverlaySt = vhSt;
                    if (!vhWall && (vhFlags & 2) != 0)
                    {
                        uint vhMirror = vhModSigned(vhMurmur3(vhHashBlock), 4u);
                        vhOverlaySt = vec2((vhMirror & 1u) != 0u ? vhWithin.x : 1.0 - vhWithin.x,
                                           (vhMirror & 2u) != 0u ? vhWithin.y : 1.0 - vhWithin.y);
                    }
                    vec2 overlaySize = vhBlockOverlay.zw - vhBlockOverlay.xy;
                    vec4 overlayTexel = textureLod(blockAtlas,
                        vhBlockOverlay.xy + clamp(vhOverlaySt, 0.0, 0.99999) * overlaySize, sampleLod);
                    texel = mix(texel, overlayTexel.rgb, overlayTexel.a);
                }
                vec3 detail = texel / max(vhBlockMean, vec3(0.02));
                albedo *= mix(vec3(1.0), detail, textureAmount);
            }
        }
    }
#endif
    if (!translucent && band != 1 && !vhFullSnowCover && vhFrostUnmapped && vhFrostBlend > 0.0) {
        // Vanilla's unmapped frost path (colormap.fsh): frostable blocks without a colour
        // map (crops, fruit wood/twigs/deciduous blossoms, bamboo, mushrooms) blend toward
        // neutral luminance plus 0.2 * frostAlpha in cold weather.
        float vhFrostMix = clamp(vhFrostBlend, 0.0, 1.0);
        float vhLuma = (albedo.r + albedo.g + albedo.b) / 3.0;
        vec3 vhFrostColor = min(vec3(vhLuma + vhFrostAlpha * 0.2), vec3(1.0));
        albedo = mix(albedo, vhFrostColor, vhFrostMix);
    }
    if (!translucent && !vhObservedSnowTop && vhSnowMix > 0.0) {
        albedo = mix(albedo, vhSnowColor, vhSnowMix);
    }

    // Water is a smooth surface; only break up land. The noise stands in for texture where there
    // is none, so it gives way where the real texture shows: at the seam vanilla's ground has no
    // such noise, and the band's copy of it should not either.
    if (!translucent && vhTextureShown < 0.999) {
        float period = max(4.0, columnBlocks * 6.0);
        float n = vhValueNoise(terrainPos / period);
        albedo *= 1.0 + 0.10 * (n - 0.5) * (1.0 - vhTextureShown);
    }

#ifndef VH_NO_SEAM
    // Wear vanilla's colouring at the seam and relax outward. Land only: the owner reports
    // cached water surrounded by cached water already looks right, and the water defect at
    // the transition is depth fighting on the bed rather than the surface's colour.
    // Applied to albedo rather than to the finished pixel so it passes through lighting and
    // fog exactly as the surface's own colour does.
    if (!translucent && bandWeight > 0.0) {
        float bandAmount = bandWeight * clamp(bandStrength, 0.0, 1.0);

        // One value per world block. The coordinate is wrapped to a 256-block period first:
        // terrainPos runs to hundreds of thousands of blocks, where a float hash loses its
        // low bits and collapses into visible banding, and a 256-block repeat of random
        // per-block speckle is not something an eye can find.
        //
        // Addressed like ownership, from the integer section origin plus the section-local
        // position, with the face's own plane snapped (see snapToPlane): the same block as
        // floor(terrainPos) everywhere, except that a top or wall can no longer flicker
        // between the block it belongs to and its neighbour.
        if (bandSpeckle != 0.0) {
            ivec3 speckleBlock = ivec3(
                maskSectionOriginX * 32 + int(floor(snapToPlane(sectionLocal.x, 1.0))),
                int(floor(snapToPlane(sectionLocal.y, 1.0))),
                maskSectionOriginZ * 32 + int(floor(snapToPlane(sectionLocal.z, 1.0))));
            vec3 speckleCell = vec3(speckleBlock & ivec3(255));
            float speckle = fract(
                sin(dot(speckleCell, vec3(127.1, 311.7, 74.7))) * 43758.5453);
            albedo *= 1.0 + bandSpeckle * (speckle - 0.5) * 2.0 * bandAmount;
        }

        // Rec. 709 luminance, so the split into "how bright" and "how far from grey" matches
        // what the eye weights rather than a flat channel average.
        float bandLuma = dot(albedo, vec3(0.2126, 0.7152, 0.0722));
        vec3 saturated = vec3(bandLuma) + (albedo - vec3(bandLuma)) * bandSaturate;
        albedo = mix(albedo, saturated, bandAmount) * mix(1.0, bandDarken, bandAmount);
    }
#endif

    // Ground under far weather (dev.43; owner: a clear footprint under the rain so the player can
    // tell where it actually falls). Darker where it rains, as wet ground; lighter where it snows;
    // lighter and a little blue where it hails. Reads the hardware-linear RGBA8 weather cells
    // texture (R=rain, G=snow, B=hail, A=amount, ClampToBorder 0) in 1 tap instead of 4 fetches,
    // edged by world-anchored noise so no 50-block square shows, and faded out across the seam band.
    if (vhWetGroundEnabled == 1 && !translucent && bandWeight < 1.0)
    {
        vec2 vhWeatherUv = (worldPos.xz - vhWeatherOrigin)
            / (vhWeatherCellBlocks * vec2(textureSize(vhWeatherCells, 0)));
        vec4 vhWeatherSample = textureLod(vhWeatherCells, vhWeatherUv, 0.0);
        float vhKindSum = vhWeatherSample.r + vhWeatherSample.g + vhWeatherSample.b;
        if (vhKindSum > 0.0 && vhWeatherSample.a > 0.02)
        {
            float vhFallingTotal = clamp((vhWeatherSample.a / vhKindSum - 0.02) / 0.13, 0.0, 1.0) * vhKindSum;
            if (vhFallingTotal > 0.0)
            {
                float vhEdgeNoise = vhValueNoise(terrainPos / 23.0) - 0.5;
                float vhCover = smoothstep(0.2, 0.7, vhFallingTotal + 0.35 * vhEdgeNoise) * (1.0 - bandWeight);
                vec3 vhKind = vhWeatherSample.rgb / vhKindSum;
                // Snow and hail settle on tops more than on walls; rain wets both.
                float vhSettles = 0.35 + 0.65 * clamp(normal.y, 0.0, 1.0);
                albedo *= 1.0 - vhWetGround.x * vhKind.r * vhCover;
                albedo = mix(albedo, vhSnowColor, vhWetGround.y * vhKind.g * vhCover * vhSettles);
                albedo = mix(albedo, vec3(0.78, 0.87, 1.0), vhWetGround.z * vhKind.b * vhCover * vhSettles);
            }
        }
    }

#include lodsurfacefinish.fsh

#endif
}
