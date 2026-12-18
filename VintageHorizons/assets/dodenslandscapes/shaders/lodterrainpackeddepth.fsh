#version 330 core
#define VH_INDIRECT 1
#define VH_PACKED 1
#define VH_DEPTH_ONLY 1

// Depth-only pre-pass fragment shader for packed opaque LOD terrain (0.5.3-dev.56).
// Runs ownership and foliage cutout discard only, with colour writes disabled, so the full
// shading pass runs with GL_EQUAL and hardware Early-Z (1x shading overdraw in dense forests).
flat in int vhBlockSlot;
flat in int vhFaceAxis;
in vec2 vhPlaneUv;
flat in float vhColumnBlocks;
flat in ivec2 vhMaskSectionOrigin;
flat in float vhColorAlpha;
in vec3 sectionLocal;
in float radialDistance;
in float dist;

#define columnBlocks vhColumnBlocks
#define maskSectionOriginX vhMaskSectionOrigin.x
#define maskSectionOriginZ vhMaskSectionOrigin.y
#define vertexColor vec4(0.0, 0.0, 0.0, vhColorAlpha)

uniform float cacheHandoffDistance;
uniform int vhStandInQuarters;
uniform sampler2D readinessMask;
uniform int maskEnabled;
uniform int maskMinX;
uniform int maskMinZ;
uniform int maskWidth;
uniform int maskDepth;
uniform int maskCapacity;
uniform int maskVerticalChunks;
uniform int waterNearChunks;
uniform int camChunkX;
uniform int camChunkZ;
uniform int waterSurfaceVisible;

uniform sampler2D blockAtlas;
uniform vec2 blockAtlasSize;
uniform sampler2D blockTable;
uniform float blockTextureDetail;

const int TINT_SLOTS = 64;

#include lodownership.fsh

void main()
{
    vec2 vhPlaneUvDx = vec2(0.0);
    vec2 vhPlaneUvDy = vec2(0.0);
    if (vhFaceAxis >= 4)
    {
        vhPlaneUvDx = dFdx(vhPlaneUv);
        vhPlaneUvDy = dFdy(vhPlaneUv);
    }
#include lodownershiptest.fsh

    if (vhFaceAxis >= 4)
    {
        vec2 vhSheetUv = vhFaceAxis >= 5 ? fract(vhPlaneUv) : vhPlaneUv;
        if (vhFaceAxis == 6)
        {
            float vhFacing = abs(vhPlaneUvDx.x * vhPlaneUvDy.y - vhPlaneUvDx.y * vhPlaneUvDy.x)
                / max(max(dot(vhPlaneUvDx, vhPlaneUvDx), dot(vhPlaneUvDy, vhPlaneUvDy)), 1e-9);
            float vhDither = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
            if (vhFacing < mix(0.25, 0.5, vhDither)) discard;
        }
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
            float vhSheetLod = min(max(vhSheetMip - blockTextureDetail, 0.0), 3.0);
            float vhFoliageAlpha = textureLod(blockAtlas, vhSheet.xy + vhSheetUv * vhSheetSize, vhSheetLod).a;
            float vhCobAlpha = 0.0;
            // Only crossed plants/reeds (vhFaceAxis == 4) carry cob overlays; skip the extra
            // blockTable fetch on every overdrawn leaf sheet (vhFaceAxis >= 5).
            if (vhFaceAxis == 4)
            {
                vec4 vhMeanRow = texelFetch(blockTable, ivec2(vhBlockSlot, 2), 0);
                if (vhMeanRow.a > 0.5)
                {
                    vec4 vhCobs = texelFetch(blockTable, ivec2(vhBlockSlot, 3), 0);
                    vhCobAlpha = textureLod(blockAtlas,
                        vhCobs.xy + vhSheetUv * (vhCobs.zw - vhCobs.xy), vhSheetLod).a;
                }
            }
            float vhCoverage = max(vhFoliageAlpha, vhCobAlpha);
            if (vhCoverage < mix(0.5, 0.12, vhSheetLod / 3.0)) discard;
        }
    }
}
