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
// Masking & 0x3FFFu keeps Top cap bits 15 (snowable) and 14 (observed) out of the profile decode.
uint vhSubBlockProfile(uint face, uint geometry, uint heights)
{
    uint field = face == 2u ? (geometry >> 7u) & 127u
        : face == 3u ? geometry & 127u
        : face == 4u ? (geometry >> 21u) & 127u
        : face == 5u ? (geometry >> 14u) & 127u
        : face < 2u ? 64u + ((heights ^ (heights >> 16u)) & 0x3FFFu)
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

// Fruit tree twig cards (LodFruitTwigs, 0.5.4-dev.38). A record whose x1 holds 100 + a card's code
// (LodPackedQuadFormat.TwigFieldBase) is one of the game's twig cards in a bare crown: x0, z0 and y0
// are its cell. Its corners are vanilla's before jitter (vhTwigStatic, generated from
// LodFruitTwigs.Static), then BlockEntityFruitTreeFoliage.CopyRndSticksMesh's shift and tilt from
// GameMath.MurmurHash3Mod of the block's world position, exactly as LodFruitTwigs.Corner does.
const uint VH_TWIG_FIELD_BASE = 100u;
const uint VH_TWIG_CODES = 15u;

// The card code a record carries, or VH_TWIG_CODES for none.
uint vhTwigCode(uint face, uint geometry)
{
    uint field = (geometry >> 7u) & 127u;
    return face >= 6u && field >= VH_TWIG_FIELD_BASE && field - VH_TWIG_FIELD_BASE < VH_TWIG_CODES
        ? field - VH_TWIG_FIELD_BASE : VH_TWIG_CODES;
}

// A switch, not a constant array (see vhSubBlockBox).
vec3 vhTwigStatic(uint index)
{
    switch (index)
    {
        case 0u: return vec3(0.500000, 0.000000, 0.031250);
        case 1u: return vec3(0.500000, 1.000000, 0.031250);
        case 2u: return vec3(0.500000, 1.000000, 1.031250);
        case 3u: return vec3(0.500000, 0.000000, 1.031250);
        case 4u: return vec3(0.031250, 0.000000, 0.500000);
        case 5u: return vec3(0.031250, 1.000000, 0.500000);
        case 6u: return vec3(1.031250, 1.000000, 0.500000);
        case 7u: return vec3(1.031250, 0.000000, 0.500000);
        case 12u: return vec3(0.000000, 0.428347, 0.977903);
        case 13u: return vec3(0.000000, 1.135454, 0.270796);
        case 14u: return vec3(1.000000, 1.135454, 0.270796);
        case 15u: return vec3(1.000000, 0.428347, 0.977903);
        case 16u: return vec3(0.468750, 0.759803, 1.309359);
        case 17u: return vec3(0.468750, 1.466910, 0.602252);
        case 18u: return vec3(0.468750, 0.759803, -0.104854);
        case 19u: return vec3(0.468750, 0.052697, 0.602252);
        case 20u: return vec3(0.000000, 0.459597, 0.996653);
        case 21u: return vec3(0.000000, 0.459597, -0.003347);
        case 22u: return vec3(1.000000, 0.459597, -0.003347);
        case 23u: return vec3(1.000000, 0.459597, 0.996653);
        case 24u: return vec3(0.022097, 0.428347, 0.000000);
        case 25u: return vec3(0.729204, 1.135454, 0.000000);
        case 26u: return vec3(0.729204, 1.135454, 1.000000);
        case 27u: return vec3(0.022097, 0.428347, 1.000000);
        case 28u: return vec3(-0.309359, 0.759803, 0.468750);
        case 29u: return vec3(0.397748, 1.466910, 0.468750);
        case 30u: return vec3(1.104854, 0.759803, 0.468750);
        case 31u: return vec3(0.397748, 0.052697, 0.468750);
        case 32u: return vec3(0.003347, 0.459597, 0.000000);
        case 33u: return vec3(1.003347, 0.459597, 0.000000);
        case 34u: return vec3(1.003347, 0.459597, 1.000000);
        case 35u: return vec3(0.003347, 0.459597, 1.000000);
        case 36u: return vec3(1.000000, 0.428347, 0.022097);
        case 37u: return vec3(1.000000, 1.135454, 0.729204);
        case 38u: return vec3(0.000000, 1.135454, 0.729204);
        case 39u: return vec3(0.000000, 0.428347, 0.022097);
        case 40u: return vec3(0.531250, 0.759803, -0.309359);
        case 41u: return vec3(0.531250, 1.466910, 0.397748);
        case 42u: return vec3(0.531250, 0.759803, 1.104854);
        case 43u: return vec3(0.531250, 0.052697, 0.397748);
        case 44u: return vec3(1.000000, 0.459597, 0.003347);
        case 45u: return vec3(1.000000, 0.459597, 1.003347);
        case 46u: return vec3(0.000000, 0.459597, 1.003347);
        case 47u: return vec3(0.000000, 0.459597, 0.003347);
        case 48u: return vec3(0.977903, 0.428347, 1.000000);
        case 49u: return vec3(0.270796, 1.135454, 1.000000);
        case 50u: return vec3(0.270796, 1.135454, 0.000000);
        case 51u: return vec3(0.977903, 0.428347, 0.000000);
        case 52u: return vec3(1.309359, 0.759803, 0.531250);
        case 53u: return vec3(0.602252, 1.466910, 0.531250);
        case 54u: return vec3(-0.104854, 0.759803, 0.531250);
        case 55u: return vec3(0.602252, 0.052697, 0.531250);
        case 56u: return vec3(0.996653, 0.459597, 1.000000);
        case 57u: return vec3(-0.003347, 0.459597, 1.000000);
        case 58u: return vec3(-0.003347, 0.459597, 0.000000);
        case 59u: return vec3(0.996653, 0.459597, 0.000000);
        default: return vec3(0.0);
    }
}

// Every card wears the picture once: u and v by corner (vanilla's east face, uv 0..16).
vec2 vhTwigUv(uint corner)
{
    return vec2(corner < 2u ? 1.0 : 0.0, corner == 0u || corner == 3u ? 1.0 : 0.0);
}

uint vhTwigRotl(uint x, uint r) { return (x << r) | (x >> (32u - r)); }

uint vhTwigMurmurStep(uint h, int v)
{
    h ^= vhTwigRotl(uint(v) * 0xcc9e2d51u, 15u) * 0x1b873593u;
    return vhTwigRotl(h, 13u) * 5u + 0xe6546b64u;
}

// GameMath.MurmurHash3Mod(x, y, z, 100): GameMath.Mod of the hash's signed value.
float vhTwigHash(int x, int y, int z)
{
    uint h = vhTwigMurmurStep(vhTwigMurmurStep(vhTwigMurmurStep(0x90u, x), y), z) ^ 3u;
    h = (h ^ (h >> 16u)) * 0x85ebca6bu;
    h = (h ^ (h >> 13u)) * 0xc2b2ae35u;
    h = h ^ (h >> 16u);
    int k = int(h);
    int r = k >= 0 ? int(uint(k) % 100u) : -int((~h + 1u) % 100u);
    return float(r < 0 ? r + 100 : r);
}

// A twig card's corner for this vertex as the game draws it at world block b: the corner before
// jitter (vhTwigStatic), then BlockEntityFruitTreeFoliage.CopyRndSticksMesh's shift and its
// tilt about a point by the branch, exactly as LodFruitTwigs.Corner does. The card is turned to
// face the eye from either side, as a reed's plane is, so it is never culled from behind; its
// picture's u and v come with it. eyeRel is the record origin relative to the eye, sink
// included, and cell the card's cell in record coordinates. The hash and the turn are worked
// out once and serve the facing test and the corner both.
vec3 vhTwigVertex(uint code, uint logicalCorner, vec3 eyeRel, vec3 cell, ivec3 b, out vec2 uv)
{
    uint direction = code / 3u;
    vec3 shift = vec3(vhTwigHash(b.x, b.y, b.z), vhTwigHash(b.x, -b.y, b.z), vhTwigHash(b.x, b.y, -b.z));
    shift = (shift - 50.0) / 500.0;
    float tiltA = (vhTwigHash(-b.x, -b.y, b.z) - 50.0) / 150.0;
    float tiltB = (vhTwigHash(-b.x, -b.y, -b.z) - 50.0) / 150.0;
    vec3 origin = vec3(0.5, 0.0, 0.5);
    float radX = tiltA;
    float radZ = tiltB;
    if (direction == 0u) shift.y = 0.0;
    else if (direction == 1u) { origin = vec3(0.5, 0.25, 1.3125); radX = -tiltA; }
    else if (direction == 2u) { origin = vec3(-0.3125, 0.25, 0.5); radX = tiltB; radZ = -tiltA; }
    else if (direction == 3u) { origin = vec3(0.5, 0.25, -0.3125); }
    else { origin = vec3(1.3125, 0.25, 0.5); radX = 0.0; radZ = tiltA; }
    // Mat4f.RotateXYZ(radX, 0, radZ), by columns.
    float sx = sin(radX), cx = cos(radX), sz = sin(radZ), cz = cos(radZ);
    mat3 turn = mat3(cz, cx * sz, sx * sz, -sz, cx * cz, sx * cz, 0.0, -sx, cx);
    vec3 anchor = origin - shift;

    vec3 p0 = vhTwigStatic(code * 4u);
    vec3 c0 = origin + turn * (p0 - anchor);
    vec3 normal = turn * cross(vhTwigStatic(code * 4u + 1u) - p0, vhTwigStatic(code * 4u + 3u) - p0);
    bool facing = dot(normal, -(eyeRel + cell + c0)) >= 0.0;
    uint corner = facing ? logicalCorner : (4u - logicalCorner) % 4u;
    uv = vhTwigUv(corner);
    return cell + origin + turn * (vhTwigStatic(code * 4u + corner) - anchor);
}
