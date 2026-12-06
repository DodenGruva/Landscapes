#version 430 core
invariant gl_Position;

// Depth-only pre-pass vertex shader for packed opaque LOD terrain (0.5.3-dev.56).
// Keeps gl_Position bit-for-bit identical to lodterrainpacked.vsh so the colour pass can run
// with GL_EQUAL and hardware Early-Z, while skipping climate, season, frost, fog and block-light
// work and skipping blockTable fetches on solid quads.
layout(std430, binding = 0) readonly buffer VhPackedQuadBuffer
{
    uint vhPackedWords[];
};

layout(location = 2) in vec4 vhRecordOrigin;     // xyz camera-relative origin, w section size
layout(location = 3) in vec4 vhRecordNoise;      // xy stable world origin, z column blocks
layout(location = 4) in ivec4 vhRecordMask;      // xy section origin in whole vanilla chunks

#define modelMatrix mat4(1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, vhRecordOrigin.x, vhRecordOrigin.y, vhRecordOrigin.z, 1.0)

uniform mat4 viewMatrix;
uniform mat4 projectionMatrix;
uniform float viewDistance;
uniform float farViewDistance;

uniform float vhTaaBlockScale;
uniform float vhTaaJitterX;
uniform float vhTaaJitterY;
uniform float vhTaaStartPixels;
uniform float vhTaaFullPixels;

uniform int packedBackfaceCull;
// The eye the view is drawn from, relative to the game's CameraPos (the player's feet).
uniform vec3 vhEyeOffset;
uniform int plantTextureEnabled;
uniform int markerMinimum;
uniform float bandSinkBlocks;
uniform sampler2D blockTable;

const int TINT_SLOTS = 64;

flat out int vhBlockSlot;
flat out int vhFaceAxis;
out vec2 vhPlaneUv;
flat out float vhColumnBlocks;
flat out ivec2 vhMaskSectionOrigin;
flat out float vhColorAlpha;
out vec3 sectionLocal;
out float radialDistance;
out float dist;

#include vertexflagbits.ash
#include vertexwarp.vsh
#include lodsubblock.vsh

void main()
{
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
    vhFaceAxis = vhFace < 2u ? 1 : (vhFace < 4u ? 2 : (vhFace < 6u ? 3 : 4));
    vhPlaneUv = vec2(0.0);
    float vhY0 = float(vhHeights & 65535u) * 0.25;
    float vhY1 = vhFace < 2u ? vhY0 : float(vhHeights >> 16u) * 0.25;
    uint vhSubBlock = vhSubBlockProfile(vhFace, vhGeometry, vhHeights);
    vhSubBlockInset(vhFace, vhSubBlock, vhX0, vhX1, vhY0, vhY1, vhZ0, vhZ1);
    // A bare fruit tree crown's twig card (vhTwigCode, lodsubblock.vsh): no early test below is its.
    bool vhIsTwig = vhTwigCode(vhFace, vhGeometry) < VH_TWIG_CODES;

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

    // Exact same early foliage vertex rejections as lodterrainbody.vsh (dev.57).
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
    else if (vhIsTwig)
    {
        ivec3 vhTwigBlock = ivec3(vhRecordMask.x * 32 + int(vhX0), int(vhY0), vhRecordMask.y * 32 + int(vhZ0));
        vertexPositionIn = vhTwigVertex(vhTwigCode(vhFace, vhGeometry), vhLogicalCorner,
            vhEyeRel - vec3(0.0, vhSinkY, 0.0),
            vec3(vhX0, vhY0, vhZ0), vhTwigBlock, vhPlaneUv);
    }
    else if (vhFace >= 6u && vhX0 == vhX1 && vhZ0 == vhZ1)
    {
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
        uint vhFlatCorner = vhEyeRel.y + vhY0 > 0.0 ? (4u - vhLogicalCorner) % 4u : vhLogicalCorner;
        vertexPositionIn = vhFlatCorner == 0u ? vec3(vhX0, vhY0, vhZ0)
            : vhFlatCorner == 1u ? vec3(vhX0, vhY0, vhZ1)
            : vhFlatCorner == 2u ? vec3(vhX1, vhY0, vhZ1)
            : vec3(vhX1, vhY0, vhZ0);
        vhPlaneUv = vertexPositionIn.xz;
    }
    else if (vhFace >= 6u)
    {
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
        if (vhX0 == vhX1) vertexPositionIn.x += vhEyeRel.x + vhX0 < 0.0 ? 0.06 : -0.06;
        else if (vhZ0 == vhZ1) vertexPositionIn.z += vhEyeRel.z + vhZ0 < 0.0 ? 0.06 : -0.06;
        vhPlaneUv = vec2(vhPlaneFarEnd != (vhFace == 7u) ? 1.0 : 0.0, vhLogicalCorner < 2u ? 1.0 : 0.0);
    }
    else
    {
        vertexPositionIn = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ1)
            : vhLogicalCorner == 1u ? vec3(vhX1, vhY0, vhZ1)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY1, vhZ1)
            : vec3(vhX0, vhY1, vhZ1);
    }

    vhColorAlpha = float(vhColor >> 24u) / 255.0;
    if ((vhGeometry & 0x80000000u) != 0u)
    {
        vhBlockSlot = int(vhColor & 0x00000FFFu);
        if (vhFace >= 6u)
        {
            vec4 vhAverage = texelFetch(blockTable, ivec2(vhBlockSlot, 9), 0);
            if (vhAverage.a > 1.5)
            {
                vhFaceAxis = 5;
                if (vhY1 > vhY0)
                    vhPlaneUv.y *= (vhY1 - vhY0) / max(max(vhX1 - vhX0, vhZ1 - vhZ0), 1.0);
                else
                    vhFaceAxis = 6;
            }
            if (plantTextureEnabled == 0) vhBlockSlot = -1;
        }
    }
    else
    {
        vhBlockSlot = -1;
    }

    // A twig card leans up to a third of a block out of its cell, across a chunk edge where one is
    // near. Vanilla draws it whole with its own chunk, so ownership asks its cell, not each pixel.
    sectionLocal = vhIsTwig ? vec3(vhX0, vhY0, vhZ0) + 0.5 : vertexPositionIn;

    vec4 worldPos = modelMatrix * vec4(vertexPositionIn, 1.0);
    worldPos.y -= bandSinkBlocks;
    worldPos = applyGlobalWarping(worldPos);

    float distStart = viewDistance * 0.785;
    float radial = length(worldPos.xz);
    radialDistance = radial;
    dist = (radial - distStart) / (farViewDistance - distStart - 512.0);

    vec4 camPos = viewMatrix * worldPos;
    gl_Position = projectionMatrix * camPos;

    if (vhTaaBlockScale > 0.0 && gl_Position.w > 0.0)
    {
        float vhBlockPixels = vhTaaBlockScale / gl_Position.w;
        float vhTaaWeight = clamp((vhTaaStartPixels - vhBlockPixels)
            / max(vhTaaStartPixels - vhTaaFullPixels, 0.001), 0.0, 1.0);
        gl_Position.xy += vec2(vhTaaJitterX, vhTaaJitterY) * (vhTaaWeight * gl_Position.w);
    }

    vhColumnBlocks = vhRecordNoise.z;
    vhMaskSectionOrigin = vhRecordMask.xy;
}
