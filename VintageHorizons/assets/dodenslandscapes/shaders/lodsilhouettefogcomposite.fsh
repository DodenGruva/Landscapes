#version 330 core

// Lays the seam fog's full-resolution result (lodsilhouettefogupsample.fsh, which is also the
// fog's memory for the next frame) over the scene. The fog is premultiplied; the draw blends it
// with one and one minus its opacity.

uniform sampler2D fogResolved;

layout(location = 0) out vec4 outColor;

void main()
{
    vec4 fog = texelFetch(fogResolved, ivec2(gl_FragCoord.xy), 0);
    if (fog.a < 0.002) discard;
    outColor = fog;
}
