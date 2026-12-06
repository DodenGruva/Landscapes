#version 430 core

// Depth-only packed quad shadow pass for the cached 3D LOD shadow map (0.5.3-dev.53).
// Pulls solid terrain, cliffs, trunks, buildings and flat leaf canopy planes directly from the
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

    // Skip markers, flowers, crossed reed sheets, bottom faces (LodPackedFace.Bottom == 0, never
    // face a sun above the horizon) and solid walls facing away from the sun; keep sun-facing
    // solid faces (including Top == 1) and flat leaf canopies.
    bool vhSkip = (vhFace == 0u)
        || (vhFace == 2u && vhSunDir.x > 0.0)
        || (vhFace == 3u && vhSunDir.x < 0.0)
        || (vhFace == 4u && vhSunDir.z > 0.0)
        || (vhFace == 5u && vhSunDir.z < 0.0)
        || (vhFace >= 6u && vhY0 != vhY1);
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
    uint vhSubBlock = vhSubBlockProfile(vhFace, vhGeometry, vhHeights);
    vhSubBlockInset(vhFace, vhSubBlock, vhX0, vhX1, vhY0, vhY1, vhZ0, vhZ1);

    vec3 pos;
    if (vhFace == 0u || vhFace >= 6u)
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
