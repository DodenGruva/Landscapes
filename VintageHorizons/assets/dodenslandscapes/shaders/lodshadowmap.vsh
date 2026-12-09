#version 430 core

// Depth-only packed quad shadow pass for the cached 3D LOD shadow map (0.5.3-dev.53).
// Pulls solid terrain, cliffs, trunks, buildings and leaf canopy planes directly from the
// resident packed GPU arena using the same record layout as lodterrainbody.vsh. Tiny markers and
// crossed plant sheets are skipped so grass and flowers do not speckle distant shadows.
layout(location = 2) in vec4 vhRecordOrigin;
layout(location = 3) in vec4 vhRecordNoise;
layout(std430, binding = 0) readonly buffer VhPackedQuads { uint vhPackedWords[]; };

uniform mat4 vhLightMatrix;
uniform vec3 vhSunDir;
#include lodsubblock.vsh

void main()
{
    uint vhQuad = uint(gl_VertexID) / 4u;
    uint vhLogicalCorner = uint(gl_VertexID) % 4u;
    uint vhBase = vhQuad * 3u;
    uint vhGeometry = vhPackedWords[vhBase];
    uint vhHeights = vhPackedWords[vhBase + 1u];

    uint vhFace = (vhGeometry >> 28u) & 7u;
    float vhY0 = float(vhHeights & 65535u) * 0.25;
    float vhY1 = vhFace < 2u ? vhY0 : float(vhHeights >> 16u) * 0.25;

    // Skip bottom faces and solid walls facing away from the sun.
    bool vhSkip = (vhFace == 0u)
        || (vhFace == 2u && vhSunDir.x > 0.0)
        || (vhFace == 3u && vhSunDir.x < 0.0)
        || (vhFace == 4u && vhSunDir.z > 0.0)
        || (vhFace == 5u && vhSunDir.z < 0.0);
    if (vhSkip)
    {
        gl_Position = vec4(2.0, 0.0, 0.0, 1.0);
        return;
    }

    float vhStep = vhRecordNoise.z;
    float vhX0 = float(vhGeometry & 127u) * vhStep;
    float vhX1 = float((vhGeometry >> 7u) & 127u) * vhStep;
    float vhZ0 = float((vhGeometry >> 14u) & 127u) * vhStep;
    float vhZ1 = float((vhGeometry >> 21u) & 127u) * vhStep;

    bool vhStanding = vhFace >= 6u && vhY0 != vhY1;
    if (vhFace >= 6u && (vhTwigCode(vhFace, vhGeometry) < VH_TWIG_CODES
        || (vhX0 == vhX1 && vhZ0 == vhZ1)
        || (vhStanding && (vhX0 == vhX1 || vhZ0 == vhZ1
            || (vhGeometry & 0x80000000u) == 0u
            || (vhPackedWords[vhBase + 2u] & 0x1000u) == 0u))))
    {
        gl_Position = vec4(2.0, 0.0, 0.0, 1.0);
        return;
    }

    uint vhSubBlock = vhSubBlockProfile(vhFace, vhGeometry, vhHeights);
    vhSubBlockInset(vhFace, vhSubBlock, vhX0, vhX1, vhY0, vhY1, vhZ0, vhZ1);

    vec3 pos;
    if (vhStanding)
    {
        bool vhFarEnd = vhLogicalCorner == 1u || vhLogicalCorner == 2u;
        pos = vec3(vhFarEnd ? vhX1 : vhX0, vhLogicalCorner < 2u ? vhY0 : vhY1,
            vhFarEnd == (vhFace == 6u) ? vhZ1 : vhZ0);
    }
    else if (vhFace >= 6u)
    {
        pos = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ0)
            : vhLogicalCorner == 1u ? vec3(vhX1, vhY0, vhZ0)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY0, vhZ1)
            : vec3(vhX0, vhY0, vhZ1);
    }
    else if (vhFace == 1u)
    {
        pos = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ0)
            : vhLogicalCorner == 1u ? vec3(vhX0, vhY0, vhZ1)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY0, vhZ1)
            : vec3(vhX1, vhY0, vhZ0);
    }
    else if (vhFace == 2u)
    {
        pos = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ0)
            : vhLogicalCorner == 1u ? vec3(vhX0, vhY0, vhZ1)
            : vhLogicalCorner == 2u ? vec3(vhX0, vhY1, vhZ1)
            : vec3(vhX0, vhY1, vhZ0);
    }
    else if (vhFace == 3u)
    {
        pos = vhLogicalCorner == 0u ? vec3(vhX1, vhY0, vhZ0)
            : vhLogicalCorner == 1u ? vec3(vhX1, vhY1, vhZ0)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY1, vhZ1)
            : vec3(vhX1, vhY0, vhZ1);
    }
    else if (vhFace == 4u)
    {
        pos = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ0)
            : vhLogicalCorner == 1u ? vec3(vhX0, vhY1, vhZ0)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY1, vhZ0)
            : vec3(vhX1, vhY0, vhZ0);
    }
    else
    {
        pos = vhLogicalCorner == 0u ? vec3(vhX0, vhY0, vhZ1)
            : vhLogicalCorner == 1u ? vec3(vhX1, vhY0, vhZ1)
            : vhLogicalCorner == 2u ? vec3(vhX1, vhY1, vhZ1)
            : vec3(vhX0, vhY1, vhZ1);
    }

    gl_Position = vhLightMatrix * vec4(vhRecordOrigin.xyz + pos, 1.0);
}
