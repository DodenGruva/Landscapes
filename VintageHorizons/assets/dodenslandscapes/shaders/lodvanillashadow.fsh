#version 330 core

// Terrain shadows on the game's own terrain (0.5.3-dev.45; owner: a hillside's shadow vanished chunk
// by chunk as he walked into it). Drawn between the game's terrain (opaque 0.37) and ours (0.38), so
// every pixel with depth is the game's. Multiplies the pixel by the same shadow cached terrain takes:
// the same two height maps and the same march as lodsurfacefinish.fsh (TerrainShadowChecks keeps the
// two marches alike). Only what the game cannot shade itself counts: an occluder sample inside the
// game's far shadow map, over ground that map still reaches, is left to the game (shadowcoords.vsh).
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
// The game's shadowRangeFar, 0 when it draws no shadows.
uniform float vanillaShadowRange;

layout(location = 0) out vec4 outColor;

// How much of the game's far shadow a receiver this far from the camera gets (shadowcoords.vsh).
float vanillaReceives(float distance)
{
    if (vanillaShadowRange <= 0.0) return 0.0;
    float far = clamp(distance / vanillaShadowRange - 0.15, 0.0, 1.0) * 2.0 - 0.5;
    return clamp(1.0 - far, 0.0, 1.0);
}

// Whether an occluder at this camera-relative position is inside the game's far shadow map.
float vanillaHolds(vec2 at)
{
    if (vanillaShadowRange <= 0.0) return 0.0;
    return 1.0 - smoothstep(0.8 * vanillaShadowRange, 0.9 * vanillaShadowRange, length(at));
}

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    float depth = texelFetch(sceneDepth, pixel, 0).r;
    if (depth >= 1.0) discard;
    vec2 ndc = gl_FragCoord.xy / vec2(textureSize(sceneDepth, 0)) * 2.0 - 1.0;
    vec4 view = invProjection * vec4(ndc, depth * 2.0 - 1.0, 1.0);
    vec3 worldPos = (invView * vec4(view.xyz / view.w, 1.0)).xyz;
    float yLevel = cameraY + worldPos.y;

    vec3 vhSun = normalize(sunPosition);
    float vhSunFlat = length(vhSun.xz);
    float vhFromCamera = length(worldPos.xz);
    if (vhDirectShadow <= 0.0 || vhSun.y <= 0.003 || vhSunFlat <= 0.001 || vhFromCamera >= vhShadowReach) discard;

    float vhReceives = vanillaReceives(length(worldPos));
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
        float vhOurs = 1.0 - vhReceives * vanillaHolds(vhAt);
        vhShadowed = max(vhShadowed, clamp((vhLand - vhRay) / 6.0, 0.0, 1.0) * vhOurs);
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
            float vhOurs = 1.0 - vhReceives * vanillaHolds(vhAt);
            vhSmall = max(vhSmall, clamp((vhLand - vhRay) / 2.0, 0.0, 1.0) * vhOurs);
            if (vhSmall >= 1.0) break;
            vhNear *= 1.55;
        }
        vhShadowed = max(vhShadowed, vhSmall * vhSmallShadowShare
            * (1.0 - smoothstep(0.85 * vhFineShadowReach, vhFineShadowReach, vhFromCamera)));
    }

    // Only ground under open sky. The game's terrain includes caves, rooms and the floor under a
    // canopy: the land above them would shadow torch-lit floors that the sun never reached anyway.
    // The fine map holds each 2-block cell's highest top; the coarse one an 8-block mean, which
    // sits above a sloping receiver by a few blocks, so it allows more. 0 is an unknown cell.
    float vhOpenSky;
    if (vhSmallShadowShare > 0.0 && vhFromCamera < vhFineShadowReach)
    {
        float vhTop = texture(vhFineShadowHeights, (worldPos.xz + vhFineShadowWrap) / vhFineShadowSpan).r * 4096.0;
        vhOpenSky = 1.0 - smoothstep(2.0, 5.0, vhTop - yLevel);
    }
    else
    {
        float vhTop = texture(vhShadowHeights, (worldPos.xz + vhShadowWrap) / vhShadowSpan).r * 4096.0;
        vhOpenSky = 1.0 - smoothstep(6.0, 14.0, vhTop - yLevel);
    }

    float vhDark = vhDirectShadow * vhShadowed * vhShadowFade * vhOpenSky;
    if (vhDark <= 0.0) discard;
    // Blended as destination times this colour.
    outColor = vec4(vec3(1.0 - vhDark), 1.0);
}
