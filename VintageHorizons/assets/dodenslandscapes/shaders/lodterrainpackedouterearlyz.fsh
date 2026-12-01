#version 330 core
#extension GL_ARB_explicit_attrib_location: enable
#extension GL_ARB_shader_image_load_store: require

// Pre-passed outer-L0 shading variant for GL_EQUAL + DepthMask(false) color passes only.
// Forces hardware early fragment tests while keeping foliage cutout discard checks intact
// for exact-Z coincidences. Stays at GLSL 3.30 for NVIDIA 617.42 vanilla includes.
layout(early_fragment_tests) in;

#define VH_INDIRECT 1
#define VH_PACKED 1
#define VH_NO_SEAM 1
#include lodterrainbody.fsh
