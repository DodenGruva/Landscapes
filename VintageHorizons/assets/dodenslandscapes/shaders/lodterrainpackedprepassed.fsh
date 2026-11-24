#version 330 core
#extension GL_ARB_explicit_attrib_location: enable

// Pre-passed L0/cutout shading variant for Pass 1 under GL_EQUAL: zero discard instructions,
// unlocking hardware Early-Z after lodterrainpackeddepth has already decided ownership and
// foliage cutouts. Pass 2 (DepthFunc Less) and debug views keep full lodterrainpacked.
#define VH_INDIRECT 1
#define VH_PACKED 1
#define VH_PREPASSED 1
#include lodterrainbody.fsh
