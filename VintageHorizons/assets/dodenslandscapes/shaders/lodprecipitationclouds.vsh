#version 330 core

uniform sampler2D weatherBounds;
uniform mat4 invProjection;
uniform mat4 invView;
uniform float cameraY;
uniform float cloudLevel;
uniform float cloudTileBlocks;

float cloudClipDepth(vec2 screen)
{
    vec2 heights = texelFetch(weatherBounds, ivec2(0), 0).xy;
    if (heights.y <= heights.x) return 2.0;
    heights = cloudLevel + heights * cloudTileBlocks - cameraY;
    const float heightMargin = 0.0625;
    float side, boundary;
    if (heights.x > heightMargin)
    {
        side = 1.0;
        boundary = heights.x - heightMargin;
    }
    else if (heights.y < -heightMargin)
    {
        side = -1.0;
        boundary = heights.y + heightMargin;
    }
    else return 0.0;

    // Use the same depth interval as depthPoint. A positive homogeneous W lets us compare
    // the endpoint height to the slab boundary before the perspective divide.
    const float farDepth = 0.999998;
    vec4 w = vec4(invProjection[0].w, invProjection[1].w, invProjection[2].w, invProjection[3].w);
    if (w.w + min(-w.z, farDepth * w.z) - abs(w.x) - abs(w.y) <= 1e-7) return 0.0;

    vec4 viewHeight = vec4(invView[0].y, invView[1].y, invView[2].y, invView[3].y);
    vec4 plane = transpose(invProjection) * (side * (viewHeight - vec4(0.0, 0.0, 0.0, boundary)));
    float gradient = abs(plane.x) + abs(plane.y);
    float margin = 1e-5 * (1.0 + gradient + abs(plane.z) + abs(plane.w));
    // Maximize over all possible terrain/water depths. Negative pixels can never touch a cloud.
    float allowance = plane.w + max(-plane.z, farDepth * plane.z) + margin;
    // The triangle extends to NDC 3. The scale keeps its depth non-negative so only the
    // rasterizer's far clip plane can remove pixels. The cloud pass has depth testing off.
    float scale = max(1.0, abs(allowance) + 3.0 * gradient);
    return 1.0 - (dot(plane.xy, screen) + allowance) / scale;
}

void main()
{
    vec2 corner = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    vec2 screen = corner * 2.0 - 1.0;
    gl_Position = vec4(screen, cloudClipDepth(screen), 1.0);
}
