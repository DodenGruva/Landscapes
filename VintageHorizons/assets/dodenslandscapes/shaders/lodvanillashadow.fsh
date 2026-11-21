#version 330 core

// Terrain shadows on the game's own terrain (0.5.3-dev.45; owner: a hillside's shadow vanished chunk
// by chunk as he walked into it). Drawn between the game's terrain (opaque 0.37) and ours (0.38), so
// every pixel with depth is the game's. The same two height maps and the same march as
// lodsurfacefinish.fsh (TerrainShadowChecks keeps the two alike) find what stands between this
// pixel and the sun. The pixel is multiplied by the shadow alone.
//
// Split by caster (dev.49, owner): every point the march finds is the game's to shade when the
// game's far shadow map holds it - inside that map's box, in a chunk the game draws - and the
// game's shadow reaches this pixel; otherwise it is ours. One caster, one system: trees, houses and
// near hills keep the game's crisp shadows, and a distant hill's shadow reaches the player's feet.
// dev.47-dev.48 split by the pixel's distance instead, which left a lit ring wherever a hill the
// game does not draw shaded the ground near the player (owner's videos).
uniform sampler2D sceneDepth;
uniform mat4 invProjection;
uniform mat4 invView;
uniform float cameraY;
uniform vec3 sunPosition;
// Terrain shadow strength with the sun's height in it, and the cloud over the player too when the
// cloud shadow projection is not available.
uniform float vhDirectShadow;
// The cloud between each pixel and the sun takes its terrain shadow away, exactly as on cached
// terrain (lodsurfacefinish.fsh): the same projected cloud map, the same envelope and the same
// conditions, so a shadow crossing from cached ground onto the game's keeps its brightness (dev.50,
// owner's screenshots: under thin cloud the game's side was far darker). vhCloudFade is 0 when cached
// terrain would not weaken it here (cloud shadows off, sun low, or the cloud over the player solid).
uniform int vhCloudFade;
uniform sampler2D vhCloudShadowBounds;
uniform int vhCloudShadowBoundsReady;
uniform sampler2D vhCloudShadowProjection;
uniform vec4 vhCloudProjection;
uniform vec2 vhCloudOrigin;
uniform float vhCloudLevel;
uniform float vhCloudTileSize;
uniform sampler2D vhShadowHeights;
uniform vec2 vhShadowWrap;
uniform float vhShadowSpan;
uniform float vhShadowReach;
uniform sampler2D vhFineShadowHeights;
uniform float vhSmallShadowShare;
uniform vec2 vhFineShadowWrap;
uniform float vhFineShadowSpan;
uniform float vhFineShadowReach;

// The game's far shadow map: its shadowRangeFar (0 when it draws no shadows), shadowIntensity and
// the matrix its terrain shader takes a camera-relative position into that map with.
uniform float vhVanillaShadowRange;
uniform float vhVanillaShadowIntensity;
uniform mat4 vhVanillaShadowMatrix;
// Which chunks the game draws (lodownership.fsh's mask, red channel), when vhMaskReady is 1.
// The camera's chunk and its position inside that chunk place a camera-relative point in it.
uniform sampler2D readinessMask;
uniform int vhMaskReady;
uniform int maskMinX;
uniform int maskMinZ;
uniform int maskWidth;
uniform int maskDepth;
uniform int maskCapacity;
uniform int maskVerticalChunks;
uniform int vhCameraChunkX;
uniform int vhCameraChunkZ;
uniform vec2 vhCameraInChunk;
// 1 tints instead of shading: red where these shadows land, blue where the game's map holds the
// caster and they leave the shadow to it (`.dlclouds shadowsplit on`).
uniform int vhShadowSplitDebug;

layout(location = 0) out vec4 outColor;

// How much of the game's far shadow a receiver this far from the camera gets (shadowcoords.vsh).
float vanillaReceives(float len)
{
    float far = clamp(len / vhVanillaShadowRange - 0.15, 0.0, 1.0) * 2.0 - 0.5;
    return clamp(1.0 - far, 0.0, 1.0);
}

bool vanillaDrawsChunk(vec3 at)
{
    if (vhMaskReady == 0) return true;
    ivec2 chunk = ivec2(vhCameraChunkX, vhCameraChunkZ) + ivec2(floor((vhCameraInChunk + at.xz) / 32.0));
    int cellY = int(floor((cameraY + at.y) / 32.0));
    if (cellY < 0 || cellY >= maskVerticalChunks) return false;
    if (chunk.x < maskMinX || chunk.x >= maskMinX + maskWidth) return false;
    if (chunk.y < maskMinZ || chunk.y >= maskMinZ + maskDepth) return false;
    int wrap = maskCapacity - 1;
    return texelFetch(readinessMask, ivec2(chunk.x & wrap, (chunk.y & wrap) + cellY * maskCapacity), 0).r > 0.5;
}

// 1 when the game's far shadow map holds a caster at this camera-relative point: inside the part
// of the map the game samples (shadowcoords.vsh's 3% border and depth limit), in a drawn chunk.
float vanillaHolds(vec3 at)
{
    vec4 map = vhVanillaShadowMatrix * vec4(at, 1.0);
    if (any(lessThan(map.xy, vec2(0.03))) || any(greaterThan(map.xy, vec2(0.97))) || map.z >= 0.98) return 0.0;
    return vanillaDrawsChunk(at) ? 1.0 : 0.0;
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

    float vhShadowFade = 1.0 - smoothstep(0.85 * vhShadowReach, vhShadowReach, vhFromCamera);
    float vhSunCloudBlocked = 0.0;
    if (vhCloudFade == 1)
    {
        vec2 vhCloudHeights = vhCloudShadowBoundsReady == 1
            ? texelFetch(vhCloudShadowBounds, ivec2(0), 0).xy : vec2(-1.25, 11.0);
        vec2 vhCloudPosition = (worldPos.xz - vhCloudOrigin) / vhCloudTileSize;
        float vhCloudReceiver = (yLevel - vhCloudLevel) / vhCloudTileSize;
        if (vhCloudHeights.x < vhCloudHeights.y && vhCloudReceiver < vhCloudHeights.y
            && vhCloudProjection.z > 0.0 && vhCloudReceiver <= vhCloudHeights.x)
        {
            // lodcloudshadow.fsh's cloudShadowReferenceHeight.
            vec2 vhCloudAtReference = vhCloudPosition
                + (min(-1.25, vhCloudHeights.x) - vhCloudReceiver) * vhCloudProjection.xy;
            vec2 vhCloudUv = (vhCloudAtReference + vhCloudProjection.w) * vhCloudProjection.z;
            if (all(greaterThanEqual(vhCloudUv, vec2(0.0))) && all(lessThan(vhCloudUv, vec2(1.0))))
                vhSunCloudBlocked = textureLod(vhCloudShadowProjection, vhCloudUv, 0.0).r;
        }
    }
    float vhDirect = vhDirectShadow * (1.0 - vhSunCloudBlocked);
    if (vhDirect <= 0.0) discard;
    // How much of the game's own shadow this pixel takes; 0 means every caster is ours.
    float vhReceives = vhVanillaShadowRange > 0.0
        ? vhVanillaShadowIntensity * vanillaReceives(length(worldPos)) : 0.0;
    vec2 vhSunDir = vhSun.xz / vhSunFlat;
    float vhSunRise = vhSun.y / vhSunFlat;
    float vhReachSq = vhShadowReach * vhShadowReach;
    float vhShadowed = 0.0;
    float vhHeld = 0.0;
    float vhAlong = 12.0;
    for (int vhStep = 0; vhStep < 12; vhStep++)
    {
        vec2 vhAt = worldPos.xz + vhSunDir * vhAlong;
        if (dot(vhAt, vhAt) > vhReachSq) break;
        float vhLand = texture(vhShadowHeights, (vhAt + vhShadowWrap) / vhShadowSpan).r * 4096.0;
        float vhRay = yLevel + 1.5 + vhSunRise * vhAlong;
        float vhBlock = clamp((vhLand - vhRay) / 6.0, 0.0, 1.0);
        if (vhBlock > 0.0)
        {
            float vhGame = vhReceives > 0.0 ? vhReceives * vanillaHolds(vec3(vhAt.x, vhLand - 1.0 - cameraY, vhAt.y)) : 0.0;
            vhShadowed = max(vhShadowed, vhBlock * (1.0 - vhGame));
            vhHeld = max(vhHeld, vhBlock * vhGame);
        }
        if (vhShadowed >= 1.0) break;
        vhAlong *= 1.45;
    }
    if (vhSmallShadowShare > vhShadowed && vhFromCamera < vhFineShadowReach)
    {
        float vhFineReachSq = vhFineShadowReach * vhFineShadowReach;
        float vhSmall = 0.0;
        float vhSmallHeld = 0.0;
        float vhNear = 2.0;
        for (int vhFineStep = 0; vhFineStep < 8; vhFineStep++)
        {
            vec2 vhAt = worldPos.xz + vhSunDir * vhNear;
            if (dot(vhAt, vhAt) > vhFineReachSq) break;
            float vhLand = texture(vhFineShadowHeights, (vhAt + vhFineShadowWrap) / vhFineShadowSpan).r * 4096.0;
            float vhRay = yLevel + 0.6 + vhSunRise * vhNear;
            float vhBlock = clamp((vhLand - vhRay) / 2.0, 0.0, 1.0);
            if (vhBlock > 0.0)
            {
                float vhGame = vhReceives > 0.0 ? vhReceives * vanillaHolds(vec3(vhAt.x, vhLand - 1.0 - cameraY, vhAt.y)) : 0.0;
                vhSmall = max(vhSmall, vhBlock * (1.0 - vhGame));
                vhSmallHeld = max(vhSmallHeld, vhBlock * vhGame);
            }
            if (vhSmall >= 1.0) break;
            vhNear *= 1.55;
        }
        float vhFineFade = vhSmallShadowShare
            * (1.0 - smoothstep(0.85 * vhFineShadowReach, vhFineShadowReach, vhFromCamera));
        vhShadowed = max(vhShadowed, vhSmall * vhFineFade);
        vhHeld = max(vhHeld, vhSmallHeld * vhFineFade);
    }

    // Deep under the land (caves, cellars) the sun never reached; leave the game's light there.
    // The coarse map's 8-block mean sits a few blocks above a slope or forest floor, so only well
    // below it counts. 0 is an unknown cell.
    float vhTop = texture(vhShadowHeights, (worldPos.xz + vhShadowWrap) / vhShadowSpan).r * 4096.0;
    float vhOpenSky = 1.0 - smoothstep(12.0, 24.0, vhTop - yLevel);

    float vhStrength = vhDirect * vhShadowFade * vhOpenSky;
    float vhOurs = 1.0 - vhStrength * vhShadowed;
    if (vhShadowSplitDebug == 1)
    {
        float vhGame = vhStrength * vhHeld;
        if (vhOurs >= 1.0 && vhGame <= 0.0) discard;
        // Destination times this: red where ours land, blue where the game's map holds the caster.
        outColor = vec4(1.0 - 0.5 * vhGame, vhOurs * (1.0 - 0.5 * vhGame), vhOurs, 1.0);
        return;
    }
    if (vhOurs >= 1.0) discard;
    // Blended as destination times this colour.
    outColor = vec4(vec3(vhOurs), 1.0);
}
