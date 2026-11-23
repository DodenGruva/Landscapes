#version 330 core
#extension GL_ARB_explicit_attrib_location: enable

// Distant lightning bolts (dev.84): a white core in a soft glow, added to the scene. Nearer land
// hides it: the scene's depth at this pixel, as a distance from the camera, against the bolt's own.
uniform sampler2D sceneDepth;
uniform mat4 invProjection;
uniform mat4 invView;
uniform vec3 boltColour;

in vec3 boltPosition;
in float boltAcross;
in float boltLight;

layout(location = 0) out vec4 outColor;

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    float depth = texelFetch(sceneDepth, pixel, 0).r;
    float distance = length(boltPosition);
    if (depth < 1.0)
    {
        vec2 uv = (vec2(pixel) + 0.5) / vec2(textureSize(sceneDepth, 0));
        vec4 viewPoint = invProjection * vec4(uv * 2.0 - 1.0, depth * 2.0 - 1.0, 1.0);
        vec3 scene = (invView * vec4(viewPoint.xyz / viewPoint.w, 1.0)).xyz;
        if (length(scene) < distance - 2.0) discard;
    }
    float a = abs(boltAcross);
    float core = exp(-a * a * 16.0);
    float glow = 0.3 * (1.0 - a) * (1.0 - a);
    // Thinner with distance through the air between, never gone.
    float air = mix(1.0, 0.45, smoothstep(2000.0, 9000.0, distance));
    outColor = vec4(boltColour * (boltLight * (1.7 * core + glow) * air), 0.0);
}
