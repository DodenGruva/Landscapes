bool clipCloudShadowAxis(float p, float d, float width, inout float entry, inout float end)
{
    if (abs(d) < 1e-6) return p >= 0.0 && p < width;
    vec2 hits = (vec2(0.0, width) - p) / d;
    entry = max(entry, min(hits.x, hits.y));
    end = min(end, max(hits.x, hits.y));
    return entry < end;
}

// Grid coordinates and height in cloud tiles. Integrate only the portion of each
// real cloud slab that the sun ray crosses, using the same optical depth as the clouds.
float traceCloudShadow(vec2 position, float height, vec3 sun, sampler2D clouds, int width, vec2 heights)
{
    float inverseVertical = 1.0 / max(sun.y, 0.05);
    float entry = max(0.0, (heights.x - height) * inverseVertical);
    float end = (heights.y - height) * inverseVertical;
    if (entry >= end || !clipCloudShadowAxis(position.x, sun.x, float(width), entry, end)
        || !clipCloudShadowAxis(position.y, sun.z, float(width), entry, end)) return 0.0;

    vec2 direction = sun.xz;
    vec2 point = position + direction * (entry + min(0.0001, (end - entry) * 0.5));
    ivec2 cell = clamp(ivec2(floor(point)), ivec2(0), ivec2(width - 1));
    ivec2 stepDirection = ivec2(sign(direction));
    vec2 stepSize = 1.0 / max(abs(direction), vec2(1e-6));
    vec2 edge = vec2(cell) + max(vec2(stepDirection), vec2(0.0));
    vec2 t = (edge - position) * vec2(stepDirection) * stepSize;
    t = mix(t, vec2(1e20), lessThan(abs(direction), vec2(1e-6)));
    float extinction = 0.0;
    for (int i = 0; i < width * 2; ++i)
    {
        vec4 cloud = texelFetch(clouds, cell, 0);
        float limit = min(end, min(t.x, t.y));
        if (cloud.r > 0.0)
        {
            float near = max(entry, (cloud.b - height) * inverseVertical);
            float far = min(limit, (cloud.a - height) * inverseVertical);
            extinction += max(0.0, far - near) * cloud.r;
            if (extinction >= 6.0) break;
        }
        if (limit >= end) break;
        bvec2 next = lessThanEqual(t, vec2(limit));
        cell += ivec2(next) * stepDirection;
        t += vec2(next) * stepSize;
        if (any(lessThan(cell, ivec2(0))) || any(greaterThanEqual(cell, ivec2(width)))) break;
        entry = limit;
    }
    return 1.0 - exp(-extinction);
}

// Use a fixed reference plane below the clouds and a half-tile lattice. Changes to
// the sun angle, cloud bounds or grid centre do not rescale the shadow samples.
float cloudShadowReferenceHeight(vec2 heights)
{
    return min(-1.25, heights.x);
}
