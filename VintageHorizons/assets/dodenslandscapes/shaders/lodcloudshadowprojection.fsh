#version 330 core

uniform sampler2D cloudMap;
uniform sampler2D weatherBounds;
uniform int boundsReady;
uniform vec3 projectionSun;
uniform float projectionSize;

#include lodcloudshadow.fsh

layout(location = 0) out float blocked;

void main()
{
    vec2 heights = boundsReady == 1 ? texelFetch(weatherBounds, ivec2(0), 0).xy : vec2(-1.25, 11.0);
    blocked = 0.0;
    if (heights.x >= heights.y) return;
    int width = textureSize(cloudMap, 0).x;
    vec2 atReference = gl_FragCoord.xy * 0.5 - (projectionSize * 0.5 - float(width)) * 0.5;
    blocked = traceCloudShadow(atReference, cloudShadowReferenceHeight(heights), projectionSun, cloudMap, width, heights);
}
