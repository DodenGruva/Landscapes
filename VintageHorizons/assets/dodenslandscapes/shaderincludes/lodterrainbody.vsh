#include lodvertexinputs.vsh
#include lodsubblock.vsh
void main()
{
#ifdef VH_PACKED
    uint vhQuad = uint(gl_VertexID) / 4u;
    uint vhLogicalCorner = uint(gl_VertexID) % 4u;
    uint vhBase = vhQuad * 3u;
    uint vhGeometry = vhPackedWords[vhBase];
    uint vhHeights = vhPackedWords[vhBase + 1u];
    uint vhColor = vhPackedWords[vhBase + 2u];

    float vhX0 = float(vhGeometry & 127u) * vhRecordNoise.z;
    float vhX1 = float((vhGeometry >> 7u) & 127u) * vhRecordNoise.z;
    float vhZ0 = float((vhGeometry >> 14u) & 127u) * vhRecordNoise.z;
    float vhZ1 = float((vhGeometry >> 21u) & 127u) * vhRecordNoise.z;
    uint vhFace = (vhGeometry >> 28u) & 7u;
#ifndef VH_PURE_SOLID
    vhFaceAxis = vhFace < 2u ? 1 : (vhFace < 4u ? 2 : (vhFace < 6u ? 3 : 4));
    vhPlaneUv = vec2(0.0);
#endif
    float vhY0 = float(vhHeights & 65535u) * 0.25;
    float vhY1 = vhFace < 2u ? vhY0 : float(vhHeights >> 16u) * 0.25;
    uint vhCapXor = vhFace == 1u ? (vhHeights ^ (vhHeights >> 16u)) : 0u;
    vhSurfaceFlags = ((vhCapXor & 0x8000u) != 0u ? 1 : 0)
        | ((vhCapXor & 0x4000u) != 0u ? 2 : 0);
    uint vhSubBlock = vhSubBlockProfile(vhFace, vhGeometry, vhHeights);
    vhSubBlockInset(vhFace, vhSubBlock, vhX0, vhX1, vhY0, vhY1, vhZ0, vhZ1);
    // A bare fruit tree crown's twig card (vhTwigCode, lodsubblock.vsh): no early test below is its.
    bool vhIsTwig = vhTwigCode(vhFace, vhGeometry) < VH_TWIG_CODES;

    // vhEyeRel (below) is eye-relative. Bottom/Top normals point toward -Y/+Y; West/North
    // normals point toward negative X/Z; East/South normals point positive. A camera on the
    // opposite side of that plane is exactly the face the fixed-function culler rejects later.
    // Put every corner outside the same clip plane and return before the block-table fetches
    // and shared shader body. Packed quads are opaque-only, so bandSinkBlocks always applies.
    float vhSinkY = bandSinkBlocks;
    // vhRecordOrigin is relative to the game's CameraPos, the player's feet; the eye the view is
    // drawn from stands vhEyeOffset away (eye height, plus the third-person pull-back). Every
    // which-side-of-the-camera test measures from the eye, or tops between feet and eye vanish.
    vec3 vhEyeRel = vhRecordOrigin.xyz - vhEyeOffset;
    float vhPlaneY = vhEyeRel.y + vhY0 - vhSinkY;
    bool vhNoWarpY = glitchWaviness <= 0.1 && (perceptionEffectId != 2 || perceptionEffectIntensity <= 0.0);
    bool vhBackface = packedBackfaceCull != 0
        && ((vhNoWarpY && ((vhFace == 0u && vhPlaneY <= 0.0) || (vhFace == 1u && vhPlaneY >= 0.0)))
            || (vhFace == 2u && vhEyeRel.x + vhX0 <= 0.0)
            || (vhFace == 3u && vhEyeRel.x + vhX1 >= 0.0)
            || (vhFace == 4u && vhEyeRel.z + vhZ0 <= 0.0)
            || (vhFace == 5u && vhEyeRel.z + vhZ1 >= 0.0));
    if (vhBackface)
    {
        gl_Position = vec4(2.0, 0.0, 0.0, 1.0);
        return;
    }

#ifndef VH_PURE_SOLID
    // Early foliage vertex rejections (dev.57), matched identically in lodterrainpackeddepth.vsh:
    // 1. Flat-top leaf planes viewed below ~9.2 deg (well under the 14.5 deg fragment dither cutoff)
    //    always discard every pixel, so skip triangle setup and rasterization completely.
    // 2. Past 352..480 blocks (world-anchored stagger so no ring moves through forests), drop the
    //    more edge-on diagonal of each crossed leaf cluster and keep the >=70.7% face-on plane.
    // A twig card wears its picture or is not drawn: without the cut-out it is a solid square.
    if (vhIsTwig && plantTextureEnabled == 0)
    {
        gl_Position = vec4(2.0, 0.0, 0.0, 1.0);
        return;
    }
    if (vhFace >= 6u && !vhIsTwig)
    {
        if (vhY0 == vhY1)
        {
            vec3 vhFlatRel = vhEyeRel + vec3((vhX0 + vhX1) * 0.5, vhY0 - vhSinkY, (vhZ0 + vhZ1) * 0.5);
            float vhFlatDist = length(vhFlatRel);
            if (vhFlatDist > 32.0 && abs(vhFlatRel.y) < 0.16 * vhFlatDist)
            {
                gl_Position = vec4(2.0, 0.0, 0.0, 1.0);
                return;
            }
        }
        else if (vhX0 != vhX1 && vhZ0 != vhZ1)
        {
            vec2 vhMidRel = vhEyeRel.xz + vec2((vhX0 + vhX1) * 0.5, (vhZ0 + vhZ1) * 0.5);
            uint vhThinHash = uint(int(vhX0) * 7 + int(vhZ0) * 13
                + vhRecordMask.x * 31 + vhRecordMask.y * 61) & 31u;
            float vhThinDist = 352.0 + float(vhThinHash) * 4.0;
            if (dot(vhMidRel, vhMidRel) > vhThinDist * vhThinDist)
            {
                bool vhPreferFace7 = abs(vhMidRel.x + vhMidRel.y) > abs(vhMidRel.y - vhMidRel.x);
                if ((vhFace == 6u && vhPreferFace7) || (vhFace == 7u && !vhPreferFace7))
                {
                    gl_Position = vec4(2.0, 0.0, 0.0, 1.0);
                    return;
                }
            }
        }
    }
#endif

    vec3 vertexPositionIn;
    if (vhFace == 0u)
    {
        vertexPositionIn = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ0)
            : vhLogicalCorner == 1u ? vec3(vhX1, vhY0, vhZ0)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY0, vhZ1)
            : vec3(vhX0, vhY0, vhZ1);
    }
    else if (vhFace == 1u)
    {
        vertexPositionIn = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ0)
            : vhLogicalCorner == 1u ? vec3(vhX0, vhY0, vhZ1)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY0, vhZ1)
            : vec3(vhX1, vhY0, vhZ0);
    }
    else if (vhFace == 2u)
    {
        vertexPositionIn = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ0)
            : vhLogicalCorner == 1u ? vec3(vhX0, vhY0, vhZ1)
            : vhLogicalCorner == 2u ? vec3(vhX0, vhY1, vhZ1)
            : vec3(vhX0, vhY1, vhZ0);
    }
    else if (vhFace == 3u)
    {
        vertexPositionIn = vhLogicalCorner == 0u ? vec3(vhX1, vhY0, vhZ0)
            : vhLogicalCorner == 1u ? vec3(vhX1, vhY1, vhZ0)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY1, vhZ1)
            : vec3(vhX1, vhY0, vhZ1);
    }
    else if (vhFace == 4u)
    {
        vertexPositionIn = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ0)
            : vhLogicalCorner == 1u ? vec3(vhX0, vhY1, vhZ0)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY1, vhZ0)
            : vec3(vhX1, vhY0, vhZ0);
    }
#ifndef VH_PURE_SOLID
    else if (vhIsTwig)
    {
        ivec3 vhTwigBlock = ivec3(vhRecordMask.x * 32 + int(vhX0), int(vhY0), vhRecordMask.y * 32 + int(vhZ0));
        vertexPositionIn = vhTwigVertex(vhTwigCode(vhFace, vhGeometry), vhLogicalCorner,
            vhEyeRel - vec3(0.0, vhSinkY, 0.0),
            vec3(vhX0, vhY0, vhZ0), vhTwigBlock, vhPlaneUv);
    }
    else if (vhFace >= 6u && vhX0 == vhX1 && vhZ0 == vhZ1)
    {
        // A marker (LodMesher.AddMarker): a square at the middle of its column, facing the camera,
        // which from any distance these are seen at is a tiny cube for one quad. At its true size it
        // shrinks and goes with distance; with Finds Stay Visible (markerMinimum) never under two
        // pixels across, or three for resin (face 7), which also stands out in front of its log.
        // One with a texture is a flower, a picture rather than a mark, and keeps its true size.
        bool vhMarkerSheet = (vhGeometry & 0x80000000u) != 0u;
        vec3 vhMarkerCentre = vec3(vhX0 + 0.5, (vhY0 + vhY1) * 0.5, vhZ0 + 0.5);
        vec3 vhToCamera = -(vhEyeRel + vhMarkerCentre);
        float vhMarkerDistance = max(length(vhToCamera), 0.001);
        vhToCamera /= vhMarkerDistance;
        if (vhFace == 7u) vhMarkerCentre += vhToCamera * 0.75;
        float vhMarkerHalf = (vhY1 - vhY0) * 0.5;
        if (vhTaaBlockScale > 0.0 && !vhMarkerSheet && markerMinimum != 0)
            vhMarkerHalf = max(vhMarkerHalf, (vhFace == 7u ? 1.5 : 1.0) * vhMarkerDistance / vhTaaBlockScale);
        vec3 vhMarkerRight = normalize(cross(vec3(0.0, 1.0, 0.0), vhToCamera) + vec3(0.0001, 0.0, 0.0));
        vec3 vhMarkerUp = cross(vhToCamera, vhMarkerRight);
        vertexPositionIn = vhMarkerCentre
            + vhMarkerRight * (vhLogicalCorner == 1u || vhLogicalCorner == 2u ? vhMarkerHalf : -vhMarkerHalf)
            + vhMarkerUp * (vhLogicalCorner < 2u ? -vhMarkerHalf : vhMarkerHalf);
        if (vhMarkerSheet)
            vhPlaneUv = vec2(vhLogicalCorner == 1u || vhLogicalCorner == 2u ? 1.0 : 0.0, vhLogicalCorner < 2u ? 1.0 : 0.0);
    }
    else if (vhFace >= 6u && vhY0 == vhY1)
    {
        // A leaf canopy's flat plane (LodMesher.AddFlatPlane): a crossed plane with no height.
        // Its corners run the other way round from below, so it faces the camera from both sides.
        uint vhFlatCorner = vhEyeRel.y + vhY0 > 0.0 ? (4u - vhLogicalCorner) % 4u : vhLogicalCorner;
        vertexPositionIn = vhFlatCorner == 0u ? vec3(vhX0, vhY0, vhZ0)
            : vhFlatCorner == 1u ? vec3(vhX0, vhY0, vhZ1)
            : vhFlatCorner == 2u ? vec3(vhX1, vhY0, vhZ1)
            : vec3(vhX1, vhY0, vhZ0);
        vhPlaneUv = vertexPositionIn.xz;
    }
    else if (vhFace >= 6u)
    {
        // A reed's crossed plane (LodMesher.AddCrossedPlanes). Seen from behind its corners run
        // the other way round the quad, so it faces the camera from both sides with one quad.
        // With no sheet to wear, the top narrows by a quarter a side so it reads as a tuft.
        vec2 vhPlaneA = vec2(vhX0, vhFace == 6u ? vhZ0 : vhZ1);
        vec2 vhPlaneB = vec2(vhX1, vhFace == 6u ? vhZ1 : vhZ0);
        vec2 vhPlaneMiddle = (vhPlaneA + vhPlaneB) * 0.5;
        vec2 vhPlaneAlong = vhPlaneB - vhPlaneA;
        if (dot(vec2(-vhPlaneAlong.y, vhPlaneAlong.x), -(vhEyeRel.xz + vhPlaneA)) < 0.0)
        {
            vec2 vhPlaneSwap = vhPlaneA;
            vhPlaneA = vhPlaneB;
            vhPlaneB = vhPlaneSwap;
        }
        bool vhPlaneFarEnd = vhLogicalCorner == 1u || vhLogicalCorner == 2u;
        vec2 vhPlaneEnd = vhPlaneFarEnd ? vhPlaneB : vhPlaneA;
        float vhPlaneNarrow = (vhGeometry & 0x80000000u) != 0u && plantTextureEnabled != 0 ? 0.0 : 0.5;
        vertexPositionIn = vhLogicalCorner < 2u
            ? vec3(vhPlaneEnd.x, vhY0, vhPlaneEnd.y)
            : vec3(mix(vhPlaneEnd.x, vhPlaneMiddle.x, vhPlaneNarrow), vhY1,
                mix(vhPlaneEnd.y, vhPlaneMiddle.y, vhPlaneNarrow));
        // A vine's plane runs along a block's edge, not across the block: it stands just off
        // what holds it, on the camera's side, as the game's own does.
        if (vhX0 == vhX1) vertexPositionIn.x += vhEyeRel.x + vhX0 < 0.0 ? 0.06 : -0.06;
        else if (vhZ0 == vhZ1) vertexPositionIn.z += vhEyeRel.z + vhZ0 < 0.0 ? 0.06 : -0.06;
        // The second plane mirrors the sheet, so two planes do not show the same plant twice.
        vhPlaneUv = vec2(vhPlaneFarEnd != (vhFace == 7u) ? 1.0 : 0.0, vhLogicalCorner < 2u ? 1.0 : 0.0);
    }
#endif
    else
    {
        vertexPositionIn = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ1)
            : vhLogicalCorner == 1u ? vec3(vhX1, vhY0, vhZ1)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY1, vhZ1)
            : vec3(vhX0, vhY1, vhZ1);
    }

    // Word 0's top bit: set means word 2 is a block texture slot, not a colour.
    // L1+ pure-solid sections never emit block texture slots (LodMesher.TextureSlotFor checks step == 1).
    vec4 vertexColorIn;
#ifdef VH_PURE_SOLID
    vertexColorIn = vec4(
        float(vhColor & 255u),
        float((vhColor >> 8u) & 255u),
        float((vhColor >> 16u) & 255u),
        float(vhColor >> 24u)) / 255.0;
#endif
#ifndef VH_PURE_SOLID
    if ((vhGeometry & 0x80000000u) != 0u)
    {
        vhBlockSlot = int(vhColor & 0x00000FFFu);
        float vhAlpha = float(vhColor >> 24u) / 255.0;
        if (vhFace < 6u)
        {
            // Solid textured quads resolve their averaged albedo from blockTable in the
            // post-Early-Z fragment pass (dev.57) instead of per hidden vertex. The colour
            // carries only the water's darkening above the face (LodPackedQuadFormat
            // .DepthShadeShift, dev.63), which the fragment multiplies into that albedo.
            vertexColorIn = vec4(vec3(1.0 - float((vhColor >> 12u) & 255u) / 255.0), vhAlpha);
        }
        else
        {
            vec4 vhAverage = texelFetch(blockTable, ivec2(vhBlockSlot, 9), 0);
            vertexColorIn = vec4(vhAverage.rgb, vhAlpha);
            // Row 9's alpha above one marks leaves, whose sheet tiles up a plane of any height where
            // a plant's is one picture. A flat plane has no height to tile up, and already holds
            // its position. Leaves under other leaves sit in their shade (LodMesher.LeafBuried), and
            // a stack's foot in its own, the more the taller it is.
            if (vhAverage.a > 1.5)
            {
                vhFaceAxis = 5;
                vertexColorIn.rgb *= 1.0 - 0.03 * float((vhColor >> 20u) & 15u);
                if (vhY1 > vhY0)
                {
                    vhPlaneUv.y *= (vhY1 - vhY0) / max(max(vhX1 - vhX0, vhZ1 - vhZ0), 1.0);
                    if (vhLogicalCorner < 2u)
                        vertexColorIn.rgb *= 1.0 - mix(0.16, 0.36, clamp((vhY1 - vhY0) / 12.0, 0.0, 1.0));
                }
                else
                {
                    vhFaceAxis = 6;
                }
            }
            if (plantTextureEnabled == 0) vhBlockSlot = -1;
        }
    }
    else
    {
        vhBlockSlot = -1;
        vertexColorIn = vec4(
            float(vhColor & 255u),
            float((vhColor >> 8u) & 255u),
            float((vhColor >> 16u) & 255u),
            float(vhColor >> 24u)) / 255.0;
    }
    // The foot of a reed bed sits in its own shade, which is most of what gives it depth. Resin is
    // the one marker kept one flat colour, so it stays amber at two pixels.
    if (vhFaceAxis == 4 && vhLogicalCorner < 2u && !vhIsTwig && !(vhFace == 7u && vhX0 == vhX1 && vhZ0 == vhZ1))
        vertexColorIn.rgb *= 0.55;
#endif
#endif

    // The established expanded mesh has no spare vertex attribute, so an opaque textured
    // L0 vertex uses the otherwise-unused fourth alpha band: 192..255 means RGB is the
    // 24-bit block-table slot and alpha - 192 is the original tint slot. Decode it before
    // the common body sees the colour. Packed quads set vhBlockSlot above instead.
    vec4 vhSurfaceColor = vertexColorIn;
#ifndef VH_PACKED
    int vhEncodedAlpha = int(vertexColorIn.a * 255.0 + 0.5);
    vhBlockSlot = -1;
    vhFaceAxis = 0;
    vhPlaneUv = vec2(0.0);
    if (vhEncodedAlpha >= 192)
    {
        ivec3 vhSlotBytes = ivec3(vertexColorIn.rgb * 255.0 + 0.5);
        vhBlockSlot = vhSlotBytes.r | (vhSlotBytes.g << 8) | (vhSlotBytes.b << 16);
        vec4 vhAverage = texelFetch(blockTable, ivec2(vhBlockSlot, 1), 0);
        vhSurfaceColor = vec4(vhAverage.rgb, float(vhEncodedAlpha - 192) / 255.0);
    }
#endif
#include lodvertexsurface.vsh
#ifdef VH_PACKED
#ifndef VH_NO_SEAM
    // A twig card leans up to a third of a block out of its cell, across a chunk edge where one is
    // near. Vanilla draws it whole with its own chunk, so ownership asks its cell, not each pixel.
    // Packed records only: the unpacked lodterrain program has no twig cards and no vhIsTwig, and
    // without this guard it did not compile, so nothing cached drew (0.5.4-dev.38 to dev.40).
    if (vhIsTwig) sectionLocal = vec3(vhX0, vhY0, vhZ0) + 0.5;
#endif
#endif

    // LodBlockLightTiles: 64 texels to a tile at every level, 32 tiles to a row.
    vhLightTexel = vertexPositionIn.xz / sectionSize * 64.0;
    float vhLightTileIndex = noiseOrigin.w - 1.0;
    vhLightTile = vhLightTileIndex < 0.0
        ? vec2(-1.0)
        : vec2(mod(vhLightTileIndex, 32.0), floor(vhLightTileIndex / 32.0)) * 64.0;

    // Distant anti-aliasing: move the finished position by this frame's sub-pixel offset,
    // weighted by how many pixels one block spans here. gl_Position.w is the view depth. This
    // ramp is the second half of the resolve's, where history is already at full share.
    if (vhTaaBlockScale > 0.0 && gl_Position.w > 0.0)
    {
        float vhBlockPixels = vhTaaBlockScale / gl_Position.w;
        float vhTaaWeight = clamp((vhTaaStartPixels - vhBlockPixels)
            / max(vhTaaStartPixels - vhTaaFullPixels, 0.001), 0.0, 1.0);
        gl_Position.xy += vec2(vhTaaJitterX, vhTaaJitterY) * (vhTaaWeight * gl_Position.w);
    }

#ifdef VH_INDIRECT
    vhColumnBlocks = vhRecordNoise.z;
#ifndef VH_NO_SEAM
    vhMaskSectionOrigin = vhRecordMask.xy;
#endif
#endif
}
