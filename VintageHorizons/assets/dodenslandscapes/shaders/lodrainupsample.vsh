#version 330 core

// One full-screen triangle, as for the seam fog: the shafts' shape and depth come from the rain
// table, the cloud map and the scene's depth texture, not from geometry.
void main()
{
    vec2 corner = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(corner * 2.0 - 1.0, 0.0, 1.0);
}
