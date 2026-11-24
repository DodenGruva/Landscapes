#version 330 core
#extension GL_ARB_explicit_attrib_location: enable

// Outer L0 shading variant for sections outside the vanilla readiness mask and seam band:
// keeps foliage cutouts and solid block-table albedo, while compiling out ownership tests,
// seam-band block texture hashing, and seam speckle for lower VGPR pressure and varyings.
#define VH_INDIRECT 1
#define VH_PACKED 1
#define VH_NO_SEAM 1
#include lodterrainbody.fsh
