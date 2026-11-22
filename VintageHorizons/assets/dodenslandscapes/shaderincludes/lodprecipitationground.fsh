uniform float precipitationReach;
uniform float farseerGroundReach;
uniform vec2 farseerGroundOrigin;
uniform usampler2D farseerGround;
uniform vec2 precipitationPlayerOffset; // Player XZ relative to the camera.

// Leave room for the vanilla 60-block spawn square, drift and flight lead. A fixed size
// keeps the same rain along a sightline as the player starts or stops moving.
const float localPrecipitationRadius = 104.0;
const float fullPrecipitationRadius = localPrecipitationRadius + 64.0;

struct GroundWalk
{
    ivec2 size;
    ivec2 group;
    uvec4 words;
    float reach;
    vec2 inverseDirection;
    vec2 positiveStep;
    float nextEdge;
    bool blocked;
};

float precipitationDistance(vec2 direction, float blocks)
{
    return blocks * inversesqrt(max(dot(direction, direction), 1e-12));
}

// Distance interval inside the local particle footprint at any altitude. An inverted
// interval means the ray misses it, which also covers an offset third-person camera.
vec2 localPrecipitationInterval(vec2 direction)
{
    vec2 centre = precipitationPlayerOffset;
    float a = dot(direction, direction);
    float c = dot(centre, centre) - localPrecipitationRadius * localPrecipitationRadius;
    if (a < 1e-12) return c < 0.0 ? vec2(-1e30, 1e30) : vec2(1e30, -1e30);
    float b = dot(direction, centre);
    float discriminant = b * b - a * c;
    if (discriminant <= 0.0) return vec2(1e30, -1e30);
    float spread = sqrt(discriminant);
    return vec2(b - spread, b + spread) / a;
}

GroundWalk startGroundWalk(vec2 direction)
{
    GroundWalk walk;
    walk.reach = precipitationDistance(direction, farseerGroundReach);
    // Every covered span on this ray uses the same direction and forward edge offset.
    vec2 delta = sign(direction);
    walk.inverseDirection = delta / max(abs(direction), vec2(1e-7));
    walk.positiveStep = max(delta, vec2(0.0));
    walk.nextEdge = 0.0;
    walk.blocked = false;
    walk.group = ivec2(-1);
    walk.words = uvec4(0);
    walk.size = farseerGroundReach > 0.0 ? textureSize(farseerGround, 0) / ivec2(2, 1) : ivec2(0);
    return walk;
}

void advanceGroundSpan(inout GroundWalk walk, vec2 direction, float from, float end)
{
    const vec2 groupSize = vec2(512.0, 256.0);
    const uint full = 0xffffffffu;
    float epsilon = max(0.001, from * 1e-6);
    vec2 point = direction * (from + min(epsilon, (end - from) * 0.5)) - farseerGroundOrigin;
    ivec2 cell = ivec2(floor(point / 32.0));
    ivec2 group = cell >> ivec2(4, 3);
    if (any(notEqual(group, walk.group)))
    {
        walk.group = group;
        ivec2 tile = ivec2(group.x, group.y >> 1);
        walk.words = all(greaterThanEqual(tile, ivec2(0))) && all(lessThan(tile, walk.size))
            ? texelFetch(farseerGround, ivec2(tile.x * 2 + (group.y & 1), tile.y), 0) : uvec4(0);
    }
    // Skip an entire pack of 128 cells when it contains a single owner.
    bool filled = all(equal(walk.words, uvec4(full)));
    bool uniformGroup = filled || all(equal(walk.words, uvec4(0)));
    ivec2 local = cell & ivec2(15, 7);
    uint bits = walk.words[local.y >> 1];
    walk.blocked = filled || ((bits >> ((local.y & 1) * 16 + local.x)) & 1u) != 0u;

    vec2 edge = farseerGroundOrigin + (uniformGroup
        ? (vec2(group) + walk.positiveStep) * groupSize : (vec2(cell) + walk.positiveStep) * 32.0);
    vec2 hit = mix(edge * walk.inverseDirection, vec2(1e30), lessThan(abs(direction), vec2(1e-7)));
    walk.nextEdge = min(walk.reach, max(from + epsilon, min(hit.x, hit.y)));
}

// A 50-block weather cell crosses at most two internal 32-block edges along each axis.
// Reuse the last edge and its coverage across weather and cloud intervals on the same ray.
bool nextPrecipitationSpan(inout GroundWalk walk, vec2 direction, float end, inout float from, out float to)
{
    to = end;
    if (from >= end) return false;
    if (from >= walk.reach) return true;
    // Several weather intervals can fit inside one already classified ground span.
    if (end <= walk.nextEdge)
    {
        from = walk.blocked ? walk.nextEdge : from;
        return !walk.blocked;
    }
    float cursor = from;
    bool found = false;
    for (int i = 0; i < 32 && cursor < min(end, walk.reach); i++)
    {
        if (cursor >= walk.nextEdge) advanceGroundSpan(walk, direction, cursor, end);
        if (!walk.blocked && !found)
        {
            from = cursor;
            found = true;
        }
        else if (walk.blocked && found)
        {
            to = cursor;
            return true;
        }
        cursor = walk.nextEdge;
    }
    if (cursor < min(end, walk.reach)) to = cursor;
    if (found) return true;
    from = cursor;
    return from < end;
}

bool nextDistantPrecipitationSpan(inout GroundWalk ground, vec2 direction, vec2 localInterval,
    float end, inout float from, out float to)
{
    if (from < localInterval.x)
    {
        float beforeLocal = min(end, localInterval.x);
        if (nextPrecipitationSpan(ground, direction, beforeLocal, from, to)) return true;
        if (end <= localInterval.x) return false;
    }
    from = max(from, localInterval.y);
    return nextPrecipitationSpan(ground, direction, end, from, to);
}
