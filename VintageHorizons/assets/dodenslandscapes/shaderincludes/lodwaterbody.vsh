// Water and thin cover retain their established vertex format and transforms.
#include lodvertexinputs.vsh
void main()
{
    // Water keeps the expanded vertex layout. The shared surface body consumes the
    // normalized colour and texture selector that terrain now prepares explicitly.
    vec4 vhSurfaceColor = vertexColorIn;
    vhBlockSlot = -1;
    vhFaceAxis = 0;
    vhPlaneUv = vec2(0.0);
#include lodvertexsurface.vsh
#ifdef VH_INDIRECT
    vhColumnBlocks = vhRecordNoise.z;
#ifndef VH_NO_SEAM
    vhMaskSectionOrigin = vhRecordMask.xy;
#ifdef VH_WATER_INDIRECT
    vhStandInQuartersRecord = vhRecordMask.z;
#endif
#endif
#endif
}
