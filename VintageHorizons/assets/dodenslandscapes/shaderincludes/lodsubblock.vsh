// Sub-blocks (0.5.4): a level-0 face drawn smaller than its cell - a fruit tree's slim trunk, a low
// boulder, palisade stakes, a slab in the top or one side half. The mesher writes ordinary
// whole-cell faces and tags each with its box's number in a field the face never reads for its
// position (LodPackedQuadFormat): a West face's x1, an East face's x0, a North face's z1 and a
// South face's z0 hold 64 + the number; a Top or Bottom face's y1 holds y0 XOR the number.
// Every packed decoder calls these two right after reading the record and before any backface
// test, so colour, depth and shadow passes move the face identically.
//
// The table is LodSubBlockProfiles, in sixteenths of a block; a check compares the two entry by
// entry. Numbers are only ever appended.
const int VH_SUBBLOCK_COUNT = 40;
const ivec3 vhSubBlockMin[VH_SUBBLOCK_COUNT] = ivec3[VH_SUBBLOCK_COUNT](
    ivec3(0, 0, 0),
    ivec3(5, 0, 5),
    ivec3(1, 0, 1),
    ivec3(0, 0, 0),
    ivec3(12, 0, 0),
    ivec3(0, 0, 0),
    ivec3(0, 0, 12),
    ivec3(0, 0, 0),
    ivec3(12, 0, 0),
    ivec3(0, 0, 12),
    ivec3(12, 0, 12),
    ivec3(4, 0, 0),
    ivec3(0, 0, 0),
    ivec3(4, 0, 12),
    ivec3(0, 0, 12),
    ivec3(0, 0, 4),
    ivec3(0, 0, 0),
    ivec3(12, 0, 4),
    ivec3(12, 0, 0),
    ivec3(0, 0, 0),
    ivec3(12, 0, 0),
    ivec3(0, 0, 0),
    ivec3(0, 0, 12),
    ivec3(0, 0, 0),
    ivec3(12, 0, 0),
    ivec3(0, 0, 12),
    ivec3(12, 0, 12),
    ivec3(4, 0, 0),
    ivec3(0, 0, 0),
    ivec3(4, 0, 12),
    ivec3(0, 0, 12),
    ivec3(0, 0, 4),
    ivec3(0, 0, 0),
    ivec3(12, 0, 4),
    ivec3(12, 0, 0),
    ivec3(0, 8, 0),
    ivec3(0, 0, 0),
    ivec3(8, 0, 0),
    ivec3(0, 0, 0),
    ivec3(0, 0, 8));
const ivec3 vhSubBlockMax[VH_SUBBLOCK_COUNT] = ivec3[VH_SUBBLOCK_COUNT](
    ivec3(16, 16, 16),
    ivec3(11, 16, 11),
    ivec3(15, 6, 15),
    ivec3(4, 16, 16),
    ivec3(16, 16, 16),
    ivec3(16, 16, 4),
    ivec3(16, 16, 16),
    ivec3(4, 16, 4),
    ivec3(16, 16, 4),
    ivec3(4, 16, 16),
    ivec3(16, 16, 16),
    ivec3(16, 16, 4),
    ivec3(12, 16, 4),
    ivec3(16, 16, 16),
    ivec3(12, 16, 16),
    ivec3(4, 16, 16),
    ivec3(4, 16, 12),
    ivec3(16, 16, 16),
    ivec3(16, 16, 12),
    ivec3(4, 10, 16),
    ivec3(16, 10, 16),
    ivec3(16, 10, 4),
    ivec3(16, 10, 16),
    ivec3(4, 10, 4),
    ivec3(16, 10, 4),
    ivec3(4, 10, 16),
    ivec3(16, 10, 16),
    ivec3(16, 10, 4),
    ivec3(12, 10, 4),
    ivec3(16, 10, 16),
    ivec3(12, 10, 16),
    ivec3(4, 10, 16),
    ivec3(4, 10, 12),
    ivec3(16, 10, 16),
    ivec3(16, 10, 12),
    ivec3(16, 16, 16),
    ivec3(8, 16, 16),
    ivec3(16, 16, 16),
    ivec3(16, 16, 8),
    ivec3(16, 16, 16));

// The box number this face carries, or 0 for a whole cell.
uint vhSubBlockProfile(uint face, uint geometry, uint heights)
{
    uint field = face == 2u ? (geometry >> 7u) & 127u
        : face == 3u ? geometry & 127u
        : face == 4u ? (geometry >> 21u) & 127u
        : face == 5u ? (geometry >> 14u) & 127u
        : face < 2u ? 64u + ((heights ^ (heights >> 16u)) & 65535u)
        : 0u;
    return field > 64u && field - 64u < uint(VH_SUBBLOCK_COUNT) ? field - 64u : 0u;
}

// Restores the tagged field and moves the face in to its box (LodPackedQuadFormat.Inset): X and Z
// ends by the box's margins, since a merged span only runs along an axis the box fills; Y the same
// when the box fills Y, otherwise clamped inside the face's own cell.
void vhSubBlockInset(uint face, uint profile, inout float x0, inout float x1, inout float y0,
    inout float y1, inout float z0, inout float z1)
{
    if (profile == 0u) return;
    if (face == 2u) x1 = x0;
    else if (face == 3u) x0 = x1;
    else if (face == 4u) z1 = z0;
    else if (face == 5u) z0 = z1;
    else y1 = y0;

    vec3 lo = vec3(vhSubBlockMin[profile]) / 16.0;
    vec3 hi = vec3(16 - vhSubBlockMax[profile]) / 16.0;
    x0 += lo.x;
    x1 -= hi.x;
    z0 += lo.z;
    z1 -= hi.z;
    if (face == 1u)
    {
        y0 -= hi.y;
        y1 = y0;
    }
    else if (face == 0u)
    {
        y0 += lo.y;
        y1 = y0;
    }
    else if (lo.y > 0.0 || hi.y > 0.0)
    {
        float cell = floor(y0);
        y0 = max(y0, cell + lo.y);
        y1 = max(y0, min(y1, cell + float(vhSubBlockMax[profile].y) / 16.0));
    }
}
