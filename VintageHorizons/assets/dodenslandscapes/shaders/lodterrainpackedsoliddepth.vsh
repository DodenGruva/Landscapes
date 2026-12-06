#version 430 core
invariant gl_Position;

// Pure-solid depth-only pre-pass vertex shader for interior L1+ packed opaque LOD batches.
// Produces bit-for-bit identical gl_Position to lodterrainpacked.vsh for faces 0..5, with zero
// fragment varyings so lodterrainpackedsoliddepth.fsh stays empty and enables full hardware Z-only
// rasterization and Early-Z/Hi-Z population.
layout(std430, binding = 0) readonly buffer VhPackedQuadBuffer
{
    uint vhPackedWords[];
};

layout(location = 2) in vec4 vhRecordOrigin;     // xyz camera-relative origin, w section size
layout(location = 3) in vec4 vhRecordNoise;      // xy stable world origin, z column blocks

#define modelMatrix mat4(1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, vhRecordOrigin.x, vhRecordOrigin.y, vhRecordOrigin.z, 1.0)

uniform mat4 viewMatrix;
uniform mat4 projectionMatrix;

uniform float vhTaaBlockScale;
uniform float vhTaaJitterX;
uniform float vhTaaJitterY;
uniform float vhTaaStartPixels;
uniform float vhTaaFullPixels;

uniform int packedBackfaceCull;
// The eye the view is drawn from, relative to the game's CameraPos (the player's feet).
uniform vec3 vhEyeOffset;
uniform float bandSinkBlocks;

const int TINT_SLOTS = 64;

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
    float vhY0 = float(vhHeights & 65535u) * 0.25;
    float vhY1 = vhFace < 2u ? vhY0 : float(vhHeights >> 16u) * 0.25;
    uint vhSubBlock = vhSubBlockProfile(vhFace, vhGeometry, vhHeights);
    vhSubBlockInset(vhFace, vhSubBlock, vhX0, vhX1, vhY0, vhY1, vhZ0, vhZ1);

    float vhSinkY = int(vhColor >> 24u) / TINT_SLOTS != 1 ? bandSinkBlocks : 0.0;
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
    else
    {
        vertexPositionIn = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ1)
            : vhLogicalCorner == 1u ? vec3(vhX1, vhY0, vhZ1)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY1, vhZ1)
            : vec3(vhX0, vhY1, vhZ1);
    }

    float vhColorAlpha = float(vhColor >> 24u) / 255.0;
    int slotRaw = int(vhColorAlpha * 255.0 + 0.5);

    vec4 worldPos = modelMatrix * vec4(vertexPositionIn, 1.0);
    if (slotRaw / TINT_SLOTS != 1) worldPos.y -= bandSinkBlocks;
    worldPos = applyGlobalWarping(worldPos);

    vec4 camPos = viewMatrix * worldPos;
    gl_Position = projectionMatrix * camPos;

    if (vhTaaBlockScale > 0.0 && gl_Position.w > 0.0)
    {
        float vhBlockPixels = vhTaaBlockScale / gl_Position.w;
        float vhTaaWeight = clamp((vhTaaStartPixels - vhBlockPixels)
            / max(vhTaaStartPixels - vhTaaFullPixels, 0.001), 0.0, 1.0);
        gl_Position.xy += vec2(vhTaaJitterX, vhTaaJitterY) * (vhTaaWeight * gl_Position.w);
    }
}
