#version 330 core

// Depth-only pre-pass fragment shader for outer L0 packed opaque terrain (0.5.3-dev.105).
// Runs foliage cutout discard only (no vanilla readiness mask or seam ownership work).
flat in int vhBlockSlot;
flat in int vhFaceAxis;
in vec2 vhPlaneUv;

uniform sampler2D blockAtlas;
uniform vec2 blockAtlasSize;
uniform sampler2D blockTable;
uniform float blockTextureDetail;

void main()
{
    if (vhFaceAxis >= 4)
    {
        vec2 vhPlaneUvDx = dFdx(vhPlaneUv);
        vec2 vhPlaneUvDy = dFdy(vhPlaneUv);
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
