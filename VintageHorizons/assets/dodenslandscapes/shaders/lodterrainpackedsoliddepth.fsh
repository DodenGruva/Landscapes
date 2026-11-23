#version 330 core
// Pure-solid depth-only pre-pass fragment shader for interior L1+ packed batches.
// Empty fragment stage so the GPU runs full-rate Z-only rasterization and Hi-Z updates.
void main()
{
}
