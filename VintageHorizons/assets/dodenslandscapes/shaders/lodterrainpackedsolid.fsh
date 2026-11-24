#version 330 core
#extension GL_ARB_explicit_attrib_location: enable

// Pure-solid shading variant for interior L1+ packed batches: zero discard instructions,
// unlocking hardware Early-Z on every winning fragment and skipping ownership/foliage/seam tests.
#define VH_INDIRECT 1
#define VH_PACKED 1
#define VH_PURE_SOLID 1
#define VH_NO_SEAM 1
#include lodterrainbody.fsh
