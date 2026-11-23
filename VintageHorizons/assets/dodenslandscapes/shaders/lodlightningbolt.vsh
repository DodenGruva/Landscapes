#version 330 core
#extension GL_ARB_explicit_attrib_location: enable

// Distant lightning bolts (dev.84): ribbons built on the CPU, camera-relative, already as wide as
// they should be on screen.
layout(location = 0) in vec3 positionIn;
layout(location = 1) in vec2 ribbonIn; // x: -1..1 across the ribbon, y: light

uniform mat4 projectionMatrix;
uniform mat4 viewMatrix;

out vec3 boltPosition;
out float boltAcross;
out float boltLight;

void main()
{
    boltPosition = positionIn;
    boltAcross = ribbonIn.x;
    boltLight = ribbonIn.y;
    gl_Position = projectionMatrix * viewMatrix * vec4(positionIn, 1.0);
}
