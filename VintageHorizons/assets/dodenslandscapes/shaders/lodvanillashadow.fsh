#version 330 core

// Terrain shadows on the game's own terrain (0.5.3-dev.45; owner: a hillside's shadow vanished chunk
// by chunk as he walked into it). Drawn between the game's terrain (opaque 0.37) and ours (0.38), so
// every pixel with depth is the game's. The same two height maps and the same march as
// lodsurfacefinish.fsh (TerrainShadowChecks keeps the two alike) give how dark cached terrain would
// be here. Cached terrain takes the darker of that and its face shade; the game's terrain took the
// darker of its own shadow map and face shade (chunkopaque). So the pixel is brought down to our
// shadow only as far as the game left it brighter, never twice (dev.46: dev.45 guessed what the
// game's map held from distances, and left a lit disc where it held nothing, owner's video).
uniform sampler2D sceneDepth;
uniform mat4 invProjection;
uniform mat4 invView;
uniform float cameraY;
uniform vec3 sunPosition;
// Terrain shadow strength with the sun's height and the cloud over the player already in it.
uniform float vhDirectShadow;
uniform sampler2D vhShadowHeights;
uniform vec2 vhShadowWrap;
uniform float vhShadowSpan;
uniform float vhShadowReach;
uniform sampler2D vhFineShadowHeights;
uniform float vhSmallShadowShare;
uniform vec2 vhFineShadowWrap;
uniform float vhFineShadowSpan;
uniform float vhFineShadowReach;

// The game's own terrain lighting (fogandlight.fsh, shadowcoords.vsh, chunkopaque.vsh).
// vanillaShadowQuality is the game's shadow setting: 0 none, 1 far map, 2 far and near.
uniform int vanillaShadowQuality;
uniform sampler2DShadow shadowMapFar;
uniform sampler2DShadow shadowMapNear;
uniform mat4 toShadowMapSpaceMatrixFar;
uniform mat4 toShadowMapSpaceMatrixNear;
uniform float shadowRangeFar;
uniform float shadowRangeNear;
uniform vec2 shadowMapTexelFar;
uniform vec2 shadowMapTexelNear;
uniform float shadowIntensity;
uniform vec3 lightPosition;

layout(location = 0) out vec4 outColor;

// getBrightnessFromShadowMap with calcShadowMapCoords' weights, without the block light the game
// adds (unknown here): a torch-lit pixel reads darker than the game drew it, so it is darkened less.
float vanillaShadowBrightness(vec4 worldPos)
{
    if (vanillaShadowQuality <= 0) return 1.0;
    float len = length(worldPos);
    float nearSub = 0.0;
    float b = 1.0;
    if (vanillaShadowQuality > 1)
    {
        vec4 near = toShadowMapSpaceMatrixNear * worldPos;
        float distanceNear = clamp(
            max(max(0.0, 0.03 - near.x) * 100.0, max(0.0, near.x - 0.97) * 100.0) +
            max(max(0.0, 0.03 - near.y) * 100.0, max(0.0, near.y - 0.97) * 100.0) +
            max(0.0, near.z - 0.98) * 100.0 + max(0.0, len / shadowRangeNear - 0.15), 0.0, 1.0);
        float weightNear = clamp(1.0 - distanceNear, 0.0, 1.0);
        if (near.z >= 0.999) weightNear = 0.0;
        nearSub = weightNear;
        if (weightNear > 0.0)
        {
            float lit = 0.0;
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    lit += texture(shadowMapNear, vec3(near.xy + vec2(x, y) * shadowMapTexelNear, near.z - 0.0005));
            b -= shadowIntensity * (1.0 - lit / 9.0) * weightNear * 0.5;
        }
    }
    vec4 far = toShadowMapSpaceMatrixFar * worldPos;
    float distanceFar = clamp(
        max(max(0.0, 0.03 - far.x) * 10.0, max(0.0, far.x - 0.97) * 10.0) +
        max(max(0.0, 0.03 - far.y) * 10.0, max(0.0, far.y - 0.97) * 10.0) +
        max(0.0, far.z - 0.98) * 10.0 + max(0.0, len / shadowRangeFar - 0.15), 0.0, 1.0);
    distanceFar = distanceFar * 2.0 - 0.5;
    float weightFar = max(0.0, clamp(1.0 - distanceFar, 0.0, 1.0) - nearSub);
    if (far.z >= 0.999) weightFar = 0.0;
    if (weightFar > 0.0)
    {
        float lit = 0.0;
        for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
                lit += texture(shadowMapFar, vec3(far.xy + vec2(x, y) * shadowMapTexelFar, far.z - 0.0009));
        b -= shadowIntensity * (1.0 - lit / 9.0) * weightFar * 0.5;
    }
    return clamp(b, 0.0, 1.0);
}

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    float depth = texelFetch(sceneDepth, pixel, 0).r;
    vec2 ndc = gl_FragCoord.xy / vec2(textureSize(sceneDepth, 0)) * 2.0 - 1.0;
    vec4 view = invProjection * vec4(ndc, depth * 2.0 - 1.0, 1.0);
    vec3 worldPos = (invView * vec4(view.xyz / view.w, 1.0)).xyz;
    // Block faces are axis-aligned: snap the screen-space normal to its main axis, so the face
    // shade below matches the game's except on the pixel lines where two faces meet.
    vec3 vhSlope = cross(dFdx(worldPos), dFdy(worldPos));
    vec3 vhAxis = abs(vhSlope);
    vec3 vhNormal = vhAxis.y >= vhAxis.x && vhAxis.y >= vhAxis.z ? vec3(0.0, sign(vhSlope.y), 0.0)
        : vhAxis.x >= vhAxis.z ? vec3(sign(vhSlope.x), 0.0, 0.0) : vec3(0.0, 0.0, sign(vhSlope.z));
    if (dot(vhNormal, worldPos) > 0.0) vhNormal = -vhNormal;
    if (depth >= 1.0) discard;
    float yLevel = cameraY + worldPos.y;

    vec3 vhSun = normalize(sunPosition);
    float vhSunFlat = length(vhSun.xz);
    float vhFromCamera = length(worldPos.xz);
    if (vhDirectShadow <= 0.0 || vhSun.y <= 0.003 || vhSunFlat <= 0.001 || vhFromCamera >= vhShadowReach) discard;

    float vhShadowFade = 1.0 - smoothstep(0.85 * vhShadowReach, vhShadowReach, vhFromCamera);
    vec2 vhSunDir = vhSun.xz / vhSunFlat;
    float vhSunRise = vhSun.y / vhSunFlat;
    float vhReachSq = vhShadowReach * vhShadowReach;
    float vhShadowed = 0.0;
    float vhAlong = 12.0;
    for (int vhStep = 0; vhStep < 12; vhStep++)
    {
        vec2 vhAt = worldPos.xz + vhSunDir * vhAlong;
        if (dot(vhAt, vhAt) > vhReachSq) break;
        float vhLand = texture(vhShadowHeights, (vhAt + vhShadowWrap) / vhShadowSpan).r * 4096.0;
        float vhRay = yLevel + 1.5 + vhSunRise * vhAlong;
        vhShadowed = max(vhShadowed, clamp((vhLand - vhRay) / 6.0, 0.0, 1.0));
        if (vhShadowed >= 1.0) break;
        vhAlong *= 1.45;
    }
    if (vhSmallShadowShare > vhShadowed && vhFromCamera < vhFineShadowReach)
    {
        float vhFineReachSq = vhFineShadowReach * vhFineShadowReach;
        float vhSmall = 0.0;
        float vhNear = 2.0;
        for (int vhFineStep = 0; vhFineStep < 8; vhFineStep++)
        {
            vec2 vhAt = worldPos.xz + vhSunDir * vhNear;
            if (dot(vhAt, vhAt) > vhFineReachSq) break;
            float vhLand = texture(vhFineShadowHeights, (vhAt + vhFineShadowWrap) / vhFineShadowSpan).r * 4096.0;
            float vhRay = yLevel + 0.6 + vhSunRise * vhNear;
            vhSmall = max(vhSmall, clamp((vhLand - vhRay) / 2.0, 0.0, 1.0));
            if (vhSmall >= 1.0) break;
            vhNear *= 1.55;
        }
        vhShadowed = max(vhShadowed, vhSmall * vhSmallShadowShare
            * (1.0 - smoothstep(0.85 * vhFineShadowReach, vhFineShadowReach, vhFromCamera)));
    }

    // Deep under the land (caves, cellars) the sun never reached; leave the game's light there.
    // The coarse map's 8-block mean sits a few blocks above a slope or forest floor, so only well
    // below it counts. 0 is an unknown cell.
    float vhTop = texture(vhShadowHeights, (worldPos.xz + vhShadowWrap) / vhShadowSpan).r * 4096.0;
    float vhOpenSky = 1.0 - smoothstep(12.0, 24.0, vhTop - yLevel);

    float vhOurs = 1.0 - vhDirectShadow * vhShadowed * vhShadowFade * vhOpenSky;
    if (vhOurs >= 1.0) discard;
    // The game's own: the darker of its shadow map and its face shade (chunkopaque.vsh's nb).
    float vhIntensity = vanillaShadowQuality > 0 ? 0.34 + (1.0 - shadowIntensity) / 8.0 : 0.45;
    float vhFace = max(max(vhIntensity, 0.5 + 0.5 * dot(vhNormal, lightPosition)), vhNormal.y * 0.95);
    float vhVanilla = min(vanillaShadowBrightness(vec4(worldPos, 1.0)), vhFace);
    float vhScale = min(1.0, vhOurs / max(vhVanilla, 0.001));
    if (vhScale >= 1.0) discard;
    // Blended as destination times this colour.
    outColor = vec4(vec3(vhScale), 1.0);
}
