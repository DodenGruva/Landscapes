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
const int VH_SUBBLOCK_COUNT = 47;
// The box, min X Y Z then max X Y Z in five bits each. A switch, not an indexed constant array:
// AMD's compiler copies a constant array indexed by a per-vertex value into scratch memory for
// every vertex, whether or not the face is a sub-block, and that made every packed pass about ten
// times dearer in the vertex stage (0.5.4-dev.28: 300 to 50 FPS on an RX 9070 XT).
uint vhSubBlockBox(uint profile)
{
    switch (profile)
    {
        case 0u: return 554172416u; // min 0 0 0, max 16 16 16
        case 1u: return 386241541u; // min 5 0 5, max 11 16 11
        case 2u: return 510100481u; // min 1 0 1, max 15 6 15
        case 3u: return 553779200u; // min 0 0 0, max 4 16 16
        case 4u: return 554172428u; // min 12 0 0, max 16 16 16
        case 5u: return 151519232u; // min 0 0 0, max 16 16 4
        case 6u: return 554184704u; // min 0 0 12, max 16 16 16
        case 7u: return 151126016u; // min 0 0 0, max 4 16 4
        case 8u: return 151519244u; // min 12 0 0, max 16 16 4
        case 9u: return 553791488u; // min 0 0 12, max 4 16 16
        case 10u: return 554184716u; // min 12 0 12, max 16 16 16
        case 11u: return 151519236u; // min 4 0 0, max 16 16 4
        case 12u: return 151388160u; // min 0 0 0, max 12 16 4
        case 13u: return 554184708u; // min 4 0 12, max 16 16 16
        case 14u: return 554053632u; // min 0 0 12, max 12 16 16
        case 15u: return 553783296u; // min 0 0 4, max 4 16 16
        case 16u: return 419561472u; // min 0 0 0, max 4 16 12
        case 17u: return 554176524u; // min 12 0 4, max 16 16 16
        case 18u: return 419954700u; // min 12 0 0, max 16 16 12
        case 19u: return 547487744u; // min 0 0 0, max 4 10 16
        case 20u: return 547880972u; // min 12 0 0, max 16 10 16
        case 21u: return 145227776u; // min 0 0 0, max 16 10 4
        case 22u: return 547893248u; // min 0 0 12, max 16 10 16
        case 23u: return 144834560u; // min 0 0 0, max 4 10 4
        case 24u: return 145227788u; // min 12 0 0, max 16 10 4
        case 25u: return 547500032u; // min 0 0 12, max 4 10 16
        case 26u: return 547893260u; // min 12 0 12, max 16 10 16
        case 27u: return 145227780u; // min 4 0 0, max 16 10 4
        case 28u: return 145096704u; // min 0 0 0, max 12 10 4
        case 29u: return 547893252u; // min 4 0 12, max 16 10 16
        case 30u: return 547762176u; // min 0 0 12, max 12 10 16
        case 31u: return 547491840u; // min 0 0 4, max 4 10 16
        case 32u: return 413270016u; // min 0 0 0, max 4 10 12
        case 33u: return 547885068u; // min 12 0 4, max 16 10 16
        case 34u: return 413663244u; // min 12 0 0, max 16 10 12
        case 35u: return 554172672u; // min 0 8 0, max 16 16 16
        case 36u: return 553910272u; // min 0 0 0, max 8 16 16
        case 37u: return 554172424u; // min 8 0 0, max 16 16 16
        case 38u: return 285736960u; // min 0 0 0, max 16 16 8
        case 39u: return 554180608u; // min 0 0 8, max 16 16 16
        case 40u: return 344463488u; // min 0 4 6, max 16 8 10
        case 41u: return 545587334u; // min 6 4 0, max 10 8 16
        case 42u: return 386241541u; // min 5 0 5, max 11 16 11
        case 43u: return 344103040u; // min 0 4 6, max 5 8 10
        case 44u: return 344463499u; // min 11 4 6, max 16 8 10
        case 45u: return 176488582u; // min 6 4 0, max 10 8 5
        case 46u: return 545598598u; // min 6 4 11, max 10 8 16
        default: return 0u;
    }
}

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

    uint vhBox = vhSubBlockBox(profile);
    ivec3 vhBoxMin = ivec3(vhBox & 31u, (vhBox >> 5u) & 31u, (vhBox >> 10u) & 31u);
    ivec3 vhBoxMax = ivec3((vhBox >> 15u) & 31u, (vhBox >> 20u) & 31u, (vhBox >> 25u) & 31u);
    vec3 lo = vec3(vhBoxMin) / 16.0;
    vec3 hi = vec3(16 - vhBoxMax) / 16.0;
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
        y1 = max(y0, min(y1, cell + float(vhBoxMax.y) / 16.0));
    }
}
