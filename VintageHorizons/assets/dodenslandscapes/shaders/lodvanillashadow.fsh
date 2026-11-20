#version 330 core

// Terrain shadows on the game's own terrain (0.5.3-dev.45; owner: a hillside's shadow vanished chunk
// by chunk as he walked into it). Drawn between the game's terrain (opaque 0.37) and ours (0.38), so
// every pixel with depth is the game's. The same two height maps and the same march as
// lodsurfacefinish.fsh (TerrainShadowChecks keeps the two alike) give how dark cached terrain would
// be here. Where the game draws its own shadows they give way to them by the game's own receiver
// fade, as on cached terrain (dev.47, the owner's reference videos); past it they carry on over the
// game's ground. Cached terrain takes the darker of its shadow and face shade, and so does the
// game's (chunkopaque's nb), so the pixel comes down only as far as its face shade left it brighter.
// dev.46 read the game's shadow map to the same end, and left a dark chunk-edged block in play.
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

// The game's own shadows: its shadowRangeFar (0 when it draws none), shadowIntensity and light.
uniform float vhVanillaShadowRange;
uniform float vhVanillaShadowIntensity;
uniform int vanillaShadowQuality;
uniform vec3 lightPosition;

layout(location = 0) out vec4 outColor;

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

    // Give way where the game draws its own, exactly as lodsurfacefinish.fsh does.
    float vhGiveWay = 1.0;
    if (vhVanillaShadowRange > 0.0)
        vhGiveWay = 1.0 - vhVanillaShadowIntensity * clamp(1.0
            - (clamp(length(worldPos.xyz) / vhVanillaShadowRange - 0.15, 0.0, 1.0) * 2.0 - 0.5), 0.0, 1.0);
    float vhOurs = 1.0 - vhDirectShadow * vhGiveWay * vhShadowed * vhShadowFade * vhOpenSky;
    if (vhOurs >= 1.0) discard;
    // The game's face shade (chunkopaque.vsh's nb): cached terrain takes the darker of it and the shadow.
    float vhIntensity = vanillaShadowQuality > 0 ? 0.34 + (1.0 - vhVanillaShadowIntensity) / 8.0 : 0.45;
    float vhFace = max(max(vhIntensity, 0.5 + 0.5 * dot(vhNormal, lightPosition)), vhNormal.y * 0.95);
    float vhScale = min(1.0, vhOurs / max(vhFace, 0.001));
    if (vhScale >= 1.0) discard;
    // Blended as destination times this colour.
    outColor = vec4(vec3(vhScale), 1.0);
}
