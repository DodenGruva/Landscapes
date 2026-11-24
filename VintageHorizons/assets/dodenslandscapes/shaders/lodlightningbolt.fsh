#version 330 core
#extension GL_ARB_explicit_attrib_location: enable

// Distant lightning bolts (dev.84): a white core in a soft glow, added to the scene. Nearer land
// hides it: the scene's depth at this pixel, as a distance from the camera, against the bolt's own.
uniform sampler2D sceneDepth;
uniform mat4 invProjection;
uniform mat4 invView;
uniform vec3 boltColour;
// dev.98: the game's cloud map, as our cloud pass reads it (r cover, b underside, a top, in tiles above
// the cloud level). Cloud between the camera and the bolt hides it as the cloud pass makes that cloud
// opaque, so the bolt goes into the cloud at its underside and nearer cloud stands in front of it
// (owner's 18:53 and 18:58 shots: its top showed through the cloud, beside the lit part). cloudHides 0:
// no map this frame, nothing hidden.
uniform sampler2D cloudMap;
uniform int cloudHides;
uniform vec2 cloudOrigin;
uniform float cloudTileBlocks;
uniform float cloudLevel;
uniform float cameraY;

// The cloud's optical depth from the camera to a camera-relative point: each tile's cover times the
// path through its slab in tiles, the cloud pass's measureCloud, sampled every 16 blocks or so.
float cloudDepthTo(vec3 point)
{
    if (cloudHides == 0) return 0.0;
    float span = length(point);
    if (span <= 0.0) return 0.0;
    vec3 direction = point / span;
    int steps = int(clamp(ceil(span / 16.0), 1.0, 160.0));
    float dt = span / float(steps);
    ivec2 size = textureSize(cloudMap, 0);
    float depth = 0.0;
    for (int i = 0; i < steps && depth < 8.0; i++)
    {
        float t0 = float(i) * dt;
        vec3 p = direction * (t0 + 0.5 * dt);
        ivec2 cell = ivec2(floor((p.xz - cloudOrigin) / cloudTileBlocks));
        if (any(lessThan(cell, ivec2(0))) || any(greaterThanEqual(cell, size))) continue;
        vec4 cloud = texelFetch(cloudMap, cell, 0);
        if (cloud.r <= 0.0) continue;
        // The share of this step inside the tile's slab, exactly in height (dev.99), so the depth
        // does not step as the slab's edges cross the samples.
        float y0 = cameraY + direction.y * t0;
        float y1 = y0 + direction.y * dt;
        float low = min(y0, y1), high = max(y0, y1);
        float base = cloudLevel + cloud.b * cloudTileBlocks;
        float top = cloudLevel + cloud.a * cloudTileBlocks;
        float inside = high - low < 0.0001 ? (low >= base && low <= top ? 1.0 : 0.0)
            : clamp((min(high, top) - max(low, base)) / (high - low), 0.0, 1.0);
        depth += cloud.r * dt * inside / cloudTileBlocks;
    }
    return depth;
}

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
    float shown = exp(-cloudDepthTo(boltPosition));
    if (shown <= 0.004) discard;
    float a = abs(boltAcross);
    float core = exp(-a * a * 16.0);
    float glow = 0.3 * (1.0 - a) * (1.0 - a);
    // Thinner with distance through the air between, never gone.
    float air = mix(1.0, 0.45, smoothstep(2000.0, 9000.0, distance));
    outColor = vec4(boltColour * (boltLight * (1.7 * core + glow) * air * shown), 0.0);
}
