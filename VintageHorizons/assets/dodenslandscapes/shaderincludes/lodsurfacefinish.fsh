    // Vanilla's light term, applyLight in fogandlight.vsh for the case a LOD section is in:
    // sky light, no glow, no point light, and block light at level 0, which is not black but
    // a faint neutral grey (vhLevel0Grey, 3/255 in the base game). The sky light is the sun
    // level times the ambient colour, which already carries the sunset hue, the night blue and
    // the scene-brightness dimming; sunLightLevel's comment says why treating the level as 1
    // was worth 24% brightness everywhere. applyLight mixes sky and grey by brightness, with
    // the grey's weight raised to minbrightness, then renormalises to the brighter of the two:
    // contrast * max(s, b) * (2sS + bc) / (2s^2 + bc). On a bright sky the grey vanishes and this
    // is contrast * S; as minbrightness lifts a dark night, the grey turns it neutral, as it
    // does on vanilla's ground. Taking the grey as zero (until 0.5.4-dev.22) kept that night
    // blue and drew distant ground cyan beside vanilla's grey (issue 2).
    // dev.19: the game's ambient colour and shadow intensity describe the weather where the player
    // stands, so a storm overhead dimmed every mountain to the horizon (owner). At the vanilla edge
    // ground takes them as vanilla's does; over vhSteadySpan blocks beyond it, the steady values
    // without that weather, and the clouds over far ground darken it instead (cloud shadows).
    float vhHorizDist = length(worldPos.xz);
    float vhSteady = smoothstep(vhSteadyFrom, vhSteadyFrom + vhSteadySpan, vhHorizDist);
    vec3 vhAmbient = mix(rgbaAmbientIn, vhSteadyAmbient, vhSteady);
    vec3 light = clamp(sunColor * dayLight, 0.02, 1.0);
    if (lightAmbientColor == 1)
    {
        vec3 vhSky = sunLightLevel * vhAmbient;
        float vhSkyMean = (vhSky.r + vhSky.g + vhSky.b) / 3.0;
        float vhGrey = vhBlockBrightness * vhLevel0Grey;
        float vhMixWeight = 2.0 * vhSkyMean * vhSkyMean + vhGrey;
        // Black where vanilla's own arithmetic would divide by zero (black sky, no grey).
        light = vhMixWeight > 0.0
            ? vhLightContrast * max(vhSkyMean, vhBlockBrightness) * (2.0 * vhSkyMean * vhSky + vec3(vhGrey)) / vhMixWeight
            : vec3(0.0);
    }
    // Vanilla ground receives this factor through applyFogAndShadowWithNormal. Liquid calls
    // getBrightnessFromShadowMap directly and never applies the daylight multiplier, so
    // sharing ground's boost made cached water up to 22.7% brighter at the handoff.
    if (lightDayBoost == 1 && band != 1)
        light *= 1.0 + max(0.0, mix(vhSeamShadowIntensity, vhSteadyShadowIntensity, vhSteady) * 2.0 - 1.66) / 1.5;

#ifdef VH_BLOCK_LIGHT
    // Lamps, torches and lava, mixed in as applyLight in fogandlight.vsh mixes them: colour by
    // brightness, with the sun's term counted twice, then the brighter of the two as the level.
    // So daylight all but hides it, as it does on vanilla ground. Texels are column centres, and
    // the half texel at each edge stops the filter reading the next section's tile.
    if (blockLightEnabled == 1 && vhLightTile.x >= 0.0)
    {
        vec3 vhBlockLight = 1.05 * textureLod(blockLightTiles,
            (vhLightTile + clamp(vhLightTexel, vec2(0.5), vec2(63.5))) / 2048.0, 0.0).rgb;
        float vhBlockLevel = (vhBlockLight.r + vhBlockLight.g + vhBlockLight.b) / 3.0;
        if (vhBlockLevel > 0.0)
        {
            float vhSunLevel = (light.r + light.g + light.b) / 3.0;
            vec3 vhMixed = (2.0 * vhSunLevel * light + vhBlockLevel * vhBlockLight)
                / (2.0 * vhSunLevel + vhBlockLevel);
            light = vhMixed * max(vhSunLevel, vhBlockLevel)
                / max((vhMixed.r + vhMixed.g + vhMixed.b) / 3.0, 0.001);
        }
    }
#endif

    // Overhead sky-dome facing contrast inside cloud and terrain shadows (0-1).
    // Keeps block tops brighter than side walls and subtly separates N/S from E/W walls
    // when shadow clamping would otherwise flatten every face to the same brightness.
    float vhFaceFactor = 1.0;
    if (vhShadowContrast > 0.0 && band != 1 && vhFaceAxis < 4)
    {
        float vhUpDrop = (1.0 - clamp(normal.y, -1.0, 1.0)) * 0.27;
        float vhAxisDrop = normal.x * normal.x * 0.15 + normal.z * normal.z * 0.03;
        vhFaceFactor = 1.0 - vhShadowContrast * clamp(vhUpDrop + vhAxisDrop, 0.0, 0.55);
    }

    // Far Clouds' shadow. Follow the sun ray through the same cloud slabs the sky renderer draws.
    // At full cover
    // it takes vhCloudShadowDepth of the light while the sun is up, taken as the darker of that and
    // the facing shade as vanilla takes it. Across the seam band vhCloudShadowSeamFade of it fades
    // out; 0, the default, keeps it to the seam, because fading it made shaded ground brighten as
    // the player came near and darken again once vanilla took over (owner, dev.14). Not the game's
    // shadowIntensity (dev.4-dev.13): that follows the weather where the player stands, so under
    // an overcast sky every far storm lost its shadow, and at best it took half the light (owner,
    // 2026-11-17: in his reference screenshots a storm darkens the ground under it, ours did not).
    float vhCloudBright = 1.0;
    // Effective cloud blend weight (0 = clear sky, 1 = full overcast at midday), carrying seam fade
    // and sun height once so partial clouds and SeamFade > 0 interpolate smoothly between clear-sky
    // terrain shadows and overcast without bright cloud-edge halos or shadow erasure.
    float vhCloudMix = 0.0;
    float vhCloudCap = 1.0;
    float vhCloudWeatherCap = 1.0;
    // At the seam (vhSteady == 0), subtract local weather ambient dimming identically to vanilla
    // world shaders so passing clouds glide across the handoff and storms never double-darken;
    // beyond vhSteadySpan, full steady cloud depth applies regardless of weather over the player.
    float vhLocalDim = vhLocalWeatherDim * (1.0 - vhSteady);
    float vhCloudDepthHere = vhCloudShadowDepth > vhLocalDim
        ? clamp((vhCloudShadowDepth - vhLocalDim) / max(1.0 - vhLocalDim, 0.01), 0.0, 1.0) : 0.0;
    float vhCloudKeep = 1.0 - vhCloudShadowSeamFade * bandWeight;
    if (vhCloudShadowEnabled == 1 && vhCloudShadowDepth > 0.0 && vhCloudSunFade > 0.0 && vhCloudKeep > 0.0)
    {
        // Fallback envelope covers the game's cloud slabs even before a reduction is available.
        vec2 vhCloudHeights = vhCloudShadowBoundsReady == 1
            ? texelFetch(vhCloudShadowBounds, ivec2(0), 0).xy : vec2(-1.25, 11.0);
        vec2 vhCloudPosition = (worldPos.xz - vhCloudOrigin) / vhCloudTileSize;
        float vhCloudReceiver = (yLevel - vhCloudLevel) / vhCloudTileSize;
        float vhCloudBlocked = 0.0;
        if (vhCloudHeights.x < vhCloudHeights.y && vhCloudReceiver < vhCloudHeights.y)
        {
            bool vhCloudSampled = false;
            if (vhCloudProjection.z > 0.0 && vhCloudReceiver <= vhCloudHeights.x)
            {
                vec2 vhCloudAtReference = vhCloudPosition
                    + (cloudShadowReferenceHeight(vhCloudHeights) - vhCloudReceiver) * vhCloudProjection.xy;
                vec2 vhCloudUv = (vhCloudAtReference + vhCloudProjection.w) * vhCloudProjection.z;
                if (all(greaterThanEqual(vhCloudUv, vec2(0.0))) && all(lessThan(vhCloudUv, vec2(1.0))))
                {
                    vhCloudBlocked = textureLod(vhCloudShadowProjection, vhCloudUv, 0.0).r;
                    vhCloudSampled = true;
                }
            }
            if (!vhCloudSampled)
            {
                vhCloudBlocked = traceCloudShadow(vhCloudPosition, vhCloudReceiver, sunPosition,
                    vhCloudMap, vhCloudWidth, vhCloudHeights);
            }
        }
        vhCloudMix = clamp(vhCloudBlocked * vhCloudKeep * vhCloudSunFade, 0.0, 1.0);
        vhCloudWeatherCap = 1.0 - vhCloudBlocked * vhCloudKeep * vhCloudWeatherLoss * (1.0 - vhSteady);
        vhCloudBright = min(1.0 - vhCloudDepthHere * vhCloudMix, vhCloudWeatherCap);
        float vhCloudFace = mix(1.0, vhFaceFactor, clamp(vhCloudDepthHere * 2.0, 0.0, 1.0));
        vhCloudCap = (1.0 - vhCloudDepthHere) * vhCloudFace;
    }

    // Terrain shadows (0.5.3-dev.17). From the fragment toward the sun, twelve steps that widen
    // from 12 to about 700 blocks over the height map; any land or canopy above the ray shades it,
    // softly over 6 blocks. The ray starts 12 blocks out and 1.5 up so a surface does not shade
    // itself through its own 8-block cell. Never past the ring's reach, and faded out before it.
    //
    // At the vanilla edge (vhSteady == 0) terrain shadow strength matches vanilla's own shadow
    // darkness and sun fade (vhSeamTerrainShadow), then ramps smoothly across vhSteadySpan to the
    // full distant dial following the sun's own height so far ridges keep long sunrise/sunset
    // shadows without creating a step at the vanilla handoff (dev.52).
    //
    // Low-sun shadows (0.5.4-dev.56): shadows are cast from vhShadowSunPos (never below 1.5 deg) and
    // fade in with the sun's emergence (vhFarShadowFade, -2.25..+1.5 deg). Across the 3D map's 1.72 deg
    // start, the horizon map stands in for it until smoothstep(0.03, 0.08) brings it in, as on vanilla.
    float vhHillDark = 0.0;
    vec3 vhSun = dot(vhShadowSunPos, vhShadowSunPos) > 0.0001 ? normalize(vhShadowSunPos) : normalize(sunPosition);
    bool vhLowSunOn = vhFarShadowFade >= 0.0;
    if (vhCloudMix < 1.0 && vhTerrainShadowStrength > 0.0 && vhSun.y > 0.003)
    {
        float vhSunFlat = length(vhSun.xz);
        float vhFromCamera = vhHorizDist;
        float vhShadowFade = 1.0 - smoothstep(0.85 * vhShadowReach, vhShadowReach, vhFromCamera);
        float vhFarDirectShadow = vhTerrainShadowStrength
            * (vhLowSunOn ? vhFarShadowFade : smoothstep(0.003, 0.05, vhSun.y));
        float vhDirectShadow = mix(vhSeamTerrainShadow, vhFarDirectShadow, vhSteady);
        float vhMinClearCap = (1.0 - vhDirectShadow * vhShadowFade) * vhFaceFactor;
        // Both height maps can block at most all the remaining direct sun. If even the darkest
        // blended shadow cannot darken shade further, tracing either height map cannot change shade.
        if (vhSunFlat > 0.001 && vhFromCamera < vhShadowReach
            && mix(vhMinClearCap, vhCloudCap, vhCloudMix) < shade)
        {
            vec2 vhSunDir = vhSun.xz / vhSunFlat;
            float vhSunRise = vhSun.y / vhSunFlat;
            float vhReachSq = vhShadowReach * vhShadowReach;
            float vhShadowed = 0.0;
            bool vhUse3dMap = vhLodShadowMapReady == 1 && vhSmallShadowShare > 0.0;
            float vhBoxDist = vhUse3dMap ? length(worldPos.xz + vhLodShadowOffset.xz) : 0.0;
            float vhSun3dFade = smoothstep(0.03, 0.08, vhSun.y);
            // Low sun without the horizon map: the 3D map is ready from 1.72 deg but adds nothing until
            // smoothstep(0.03, 0.08) brings it in, so the coarse ladder's inner steps and the fine march keep
            // their share and hand it over as the 3D map fades in. 0 when off or with the horizon map (dev.54).
            float vhFallbackKeep = vhLowSunOn && vhUse3dMap && vhHorizonShadowReady != 1 ? 1.0 - vhSun3dFade : 0.0;
            bool vhHorizonUsed = false;
            float vhHorizonFullShadow = 0.0;
            float vhHorizonBoxFade = 0.0;
            // Pre-baked 1-tap Horizon Mountain Shadow Map (dev.59, RG16 0.5.4-dev.15, sun-disc array
            // 0.5.4-dev.57): layer 0 holds far ceilings (t >= 48) for crisp 3D shadows near the camera;
            // layer 1 holds full ceilings (t >= 8) so steep mountain faces beyond 480 blocks never lose
            // self-shadowing from their own summit crest. Falls back to the 12-step ladder if unavailable.
            if (vhHorizonShadowReady == 1)
            {
                vhHorizonUsed = true;
                vec2 vhHorizonUv = (worldPos.xz + vhShadowWrap) / vhShadowSpan;
                vec4 vhHorizonFar = texture(vhHorizonShadowMap, vec3(vhHorizonUv, 0.0));
                vec4 vhHorizonFull = texture(vhHorizonShadowMap, vec3(vhHorizonUv, 1.0));
                float vhHorizonFarShadow = vhSampleHorizonShadow(vhHorizonFar, yLevel, 1.0, 4.0);
                vhHorizonFullShadow = vhSampleHorizonShadow(vhHorizonFull, yLevel, 0.5, 3.0);
                if (vhUse3dMap)
                {
                    float vhNearOccluderBox = length(worldPos.xz + vhSunDir * 48.0 + vhLodShadowOffset.xz);
                    vhHorizonBoxFade = smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, vhBoxDist);
                    float vhHorizonNearBlend = smoothstep(
                        vhLodShadowFade.x, vhLodShadowFade.y, max(vhBoxDist, vhNearOccluderBox));
                    if (vhLowSunOn)
                    {
                        // At 1.72 deg the 3D map adds nothing yet: keep the full horizon ceiling there.
                        vhHorizonBoxFade *= vhSun3dFade;
                        vhHorizonNearBlend = mix(1.0, vhHorizonNearBlend, vhSun3dFade);
                    }
                    vhShadowed = mix(vhHorizonFarShadow, vhHorizonFullShadow, vhHorizonNearBlend);
                }
                else
                {
                    vhShadowed = vhHorizonFullShadow;
                }
            }
            else
            {
                const float vhCoarseSteps[12] = float[12](
                    12.0, 17.4, 25.23, 36.58, 53.05, 76.92, 111.53, 161.72, 234.49, 340.01, 493.02, 714.88);
                int vhStartStep = vhUse3dMap && vhFallbackKeep <= 0.0 && vhBoxDist < vhLodShadowFade.x - 12.0
                    ? min(12, int(ceil(log2((vhLodShadowFade.x - vhBoxDist) / 12.0) * 1.8654875 - 0.001)))
                    : 0;
                for (int vhStep = vhStartStep; vhStep < 12; vhStep++)
                {
                    float vhAlong = vhCoarseSteps[vhStep];
                    vec2 vhAt = worldPos.xz + vhSunDir * vhAlong;
                    if (dot(vhAt, vhAt) > vhReachSq) break;
                    float vhCoarseWeight = vhUse3dMap
                        ? mix(smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, length(vhAt + vhLodShadowOffset.xz)),
                            1.0, vhFallbackKeep)
                        : 1.0;
                    if (vhCoarseWeight > 0.0)
                    {
                        float vhLand = texture(vhShadowHeights, (vhAt + vhShadowWrap) / vhShadowSpan).r * 4096.0;
                        float vhRay = yLevel + 1.5 + vhSunRise * vhAlong;
                        // Sun disc (0.5.4-dev.57): the disc shadow per step, before its coverage weight.
                        float vhRawBlock = vhSunDiscParams.y > 0.0
                            ? vhCoarseDiscShadow(vhLand, yLevel + 1.5, vhAlong)
                            : clamp((vhLand - vhRay) / 6.0, 0.0, 1.0);
                        vhShadowed = max(vhShadowed, vhRawBlock * vhCoarseWeight);
                        if (vhShadowed >= 1.0) break;
                    }
                }
            }
            // Cached 3D LOD shadow map (dev.53, forest-tuned dev.55): true 3D tree canopies, trunks,
            // roofs, cliffs and small hills. Near solid surfaces keep 4-tap rotated hardware PCF;
            // overlapping leaf sheets (vhFaceAxis >= 4) and distant terrain use 1-tap hardware
            // bilinear PCF to cut forest foliage texture bandwidth by 4x.
            float vhShadow3d = 0.0;
            if (vhUse3dMap && vhSmallShadowShare > vhShadowed && vhBoxDist < vhLodShadowFade.y)
            {
                vec3 vhLs = (vhLodShadowMatrix * vec4(worldPos.xyz + vhLodShadowOffset, 1.0)).xyz;
                if (vhLs.x > 0.01 && vhLs.x < 0.99 && vhLs.y > 0.01 && vhLs.y < 0.99
                    && vhLs.z > 0.0 && vhLs.z < 0.999)
                {
                    float vhTexel = 1.0 / 2048.0;
                    float vhZ = vhLs.z - 0.0012;
                    float vhLit;
                    if (vhFaceAxis >= 4 || vhFromCamera > 280.0)
                    {
                        vhLit = texture(vhLodShadowMap, vec3(vhLs.xy, vhZ));
                    }
                    else
                    {
                        vhLit = 0.25 * (
                            texture(vhLodShadowMap, vec3(vhLs.xy + vec2(-0.75, -0.25) * vhTexel, vhZ)) +
                            texture(vhLodShadowMap, vec3(vhLs.xy + vec2( 0.25, -0.75) * vhTexel, vhZ)) +
                            texture(vhLodShadowMap, vec3(vhLs.xy + vec2( 0.75,  0.25) * vhTexel, vhZ)) +
                            texture(vhLodShadowMap, vec3(vhLs.xy + vec2(-0.25,  0.75) * vhTexel, vhZ)));
                    }
                    vhShadow3d = (1.0 - vhLit) * smoothstep(0.03, 0.08, vhSun.y) * vhSmallShadowShare;
                }
            }
            float vhFineKeep = vhUse3dMap ? vhFallbackKeep : 1.0;
            if (vhFineKeep > 0.0 && vhSmallShadowShare > vhShadowed && vhFromCamera < vhFineShadowReach)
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
                float vhFineShare = vhSmallShadowShare * vhFineKeep;
                // Low sun: hand fine shadows to the 3D map's zero start at 1.72 deg, as vanilla does.
                if (vhLowSunOn && vhHorizonUsed && vhSun.y < 0.03)
                    vhFineShare *= 1.0 - smoothstep(0.015, 0.03, vhSun.y);
                vhShadowed = max(vhShadowed, vhSmall * vhFineShare
                    * (1.0 - smoothstep(0.85 * vhFineShadowReach, vhFineShadowReach, vhFromCamera)));
            }
            // Beyond the 3D shadow map (400..480 blocks), opaque solid vertical walls turned away
            // from the sun are physically self-shadowed by their own block even right below a
            // mountain summit where no higher terrain lies behind the crest (0.5.4-dev.19).
            // Scaled identically to vhShadow3d (sun fade * small-shadow share) and combined only at
            // the far endpoint of the 3D fade band so near PCF (< 400 m), midpoint blending (440 m),
            // dawn/dusk transitions, and Small-Shadows-off rendering stay seamless.
            float vhWallShadow = 0.0;
#ifdef VH_PACKED
            if (!translucent && band != 1 && vhFaceAxis < 4 && abs(normal.y) < 0.5)
            {
                vhWallShadow = smoothstep(0.0, 0.05, -dot(normal, vhSun))
                    * smoothstep(0.03, 0.08, vhSun.y) * vhSmallShadowShare;
            }
#endif
            if (vhHorizonUsed && vhUse3dMap)
            {
                vhShadowed = mix(max(vhShadowed, vhShadow3d), max(vhHorizonFullShadow, vhWallShadow), vhHorizonBoxFade);
            }
            else if (vhUse3dMap)
            {
                float vhWallFade = smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, vhBoxDist);
                vhShadowed = max(vhShadowed, mix(vhShadow3d, vhWallShadow, vhWallFade));
            }
            vhHillDark = vhDirectShadow * vhShadowed * vhShadowFade;
        }
    }
    if (vhCloudMix > 0.0 || vhHillDark > 0.0)
    {
        float vhClearCap = vhHillDark > 0.0
            ? (1.0 - vhHillDark) * mix(1.0, vhFaceFactor, clamp(vhHillDark * 2.0, 0.0, 1.0))
            : 1.0;
        float vhCombinedCap = vhCloudMix > 0.0
            ? mix(vhClearCap, vhCloudCap, vhCloudMix)
            : vhClearCap;
        shade = min(shade, vhCombinedCap);
        shade = min(shade, vhCloudWeatherCap);
    }

    vec4 terraColor = vec4(albedo, outAlpha);
    terraColor.rgb *= shade * light;

    // Distant lightning (dev.85): ground under a flash or a bolt catches its cold light for a moment,
    // in its own colour, whatever shade or shadow it is in.
    // dev.91: each surface turned toward the light is lit more and away from it less, and hills and
    // forests between a bolt and the ground (the terrain shadow height map) hold its light back.
    if (vhGroundFlashCount > 0)
    {
        vec3 vhFace = normalize(cross(dFdx(worldPos.xyz), dFdy(worldPos.xyz)));
        if (dot(vhFace, worldPos.xyz) > 0.0) vhFace = -vhFace;
        float vhFlashLit = 0.0;
        for (int vhFlash = 0; vhFlash < vhGroundFlashCount; vhFlash++)
        {
            vec4 vhF = vhGroundFlashes[vhFlash];
            vec2 vhD = (worldPos.xz - vhF.xy) / max(vhF.z, 1.0);
            float vhQ = max(0.0, 1.0 - dot(vhD, vhD));
            if (vhQ <= 0.0) continue;
            vec2 vhSource = vhGroundFlashSource[vhFlash];
            vec3 vhToLight = vec3(vhF.x - worldPos.x, vhSource.x - yLevel, vhF.y - worldPos.z);
            float vhFacing = clamp(0.5 + 0.9 * dot(vhFace, normalize(vhToLight)), 0.15, 1.3);
            float vhSight = 1.0;
            if (vhSource.y > 0.5 && vhFlashShadows == 1 && length(vhToLight.xz) > 4.0)
            {
                float vhBlocked = 0.0;
                for (int vhStep = 1; vhStep <= 10; vhStep++)
                {
                    float vhT = float(vhStep) / 11.0;
                    vhT *= vhT;
                    // Not the receiver's own 8-block cell: its mean top can stand above a pixel low on a slope.
                    if (vhT * length(vhToLight.xz) < 10.0) continue;
                    vec2 vhAt = worldPos.xz + vhToLight.xz * vhT;
                    if (dot(vhAt, vhAt) > vhShadowReach * vhShadowReach) break;
                    float vhLand = texture(vhShadowHeights, (vhAt + vhShadowWrap) / vhShadowSpan).r * 4096.0;
                    float vhRay = yLevel + 2.0 + vhToLight.y * vhT;
                    vhBlocked = max(vhBlocked, clamp((vhLand - vhRay) / 8.0, 0.0, 1.0));
                    if (vhBlocked >= 1.0) break;
                }
                vhSight = 1.0 - vhBlocked;
            }
            vhFlashLit += vhF.w * vhQ * vhQ * vhFacing * vhSight;
        }
        terraColor.rgb += albedo * vhGroundFlashColour * min(vhFlashLit, 1.5);
    }

    // Vanilla's own two water surface terms, on the same band the ground's corrections use.
    // Both are transcribed from chunkliquid.fsh's cold-liquid branch for the case a distant
    // LOD lake is in: still water, so its flow vector is zero and the flow counter passes
    // through. Applied AFTER lighting and before fog, where vanilla applies them.
    // Every cached water fragment, NOT the blend band.
    //
    // These were band-weighted for cost, and that was a mistake with a visible edge: the two
    // terms faded out over the band and then stopped, so distant water carried a line across
    // it exactly where the band ended. Vanilla's water is shiny and grainy everywhere it is
    // drawn, out to its own horizon, so cached water carrying the same terms everywhere is
    // MORE faithful than fading them, not less - and a term that ends nowhere cannot draw an
    // edge anywhere. waterGlint and waterFoam are the strengths; zero turns each off.
#ifndef VH_PACKED
    float waterAmount = band == 1 ? 1.0 : 0.0;
    if (waterAmount > 0.0 && (waterFoam > 0.0 || waterGlint > 0.0))
    {
        float upness = clamp(abs(normal.y), 0.0, 1.0);
        float waterVn = max(0.0, 0.9 - upness);
        vec3 foamPos = worldPos.xyz + vhFoamOrigin;
        float a = foamPos.x + foamPos.y;
        float b = foamPos.z;
        float noise1 = gnoise(vec3(a * 15.0, -abs(b * 15.0), vhWaterFlow))
            + gnoise(vec3(a * 5.0, b * 5.0, vhWaterFlow));
        float noise2 = gnoise(vec3(a, b, vhWaterFlow));

        if (waterFoam > 0.0)
        {
            float foamAmount = waterAmount * waterFoam;
            // Zero is deep water, and it has to stay exactly zero there. A noisy expression fed
            // a guessed depth produced bright, opaque foam patches across the ocean.
            float diff = 0.0;
#if defined(VH_WATER_OIT) && FOAMEFFECT > 0
            if (waterShoreFoam != 0.0)
            {
                // chunkliquid.fsh's depth difference: vanilla sums 25 samples over 16, and five
                // spread across the same footprint keep that scale for a fifth of the reads.
                ivec2 pixel = ivec2(gl_FragCoord.xy);
                ivec2 lastPixel = textureSize(vhShoreDepth, 0) - ivec2(1);
                float ownDepth = vhLinearDepth(gl_FragCoord.z);
                float gapTotal = vhShoreGap(ownDepth, pixel, lastPixel)
                    + vhShoreGap(ownDepth, pixel + ivec2(2, 0), lastPixel)
                    + vhShoreGap(ownDepth, pixel + ivec2(-2, 0), lastPixel)
                    + vhShoreGap(ownDepth, pixel + ivec2(0, 2), lastPixel)
                    + vhShoreGap(ownDepth, pixel + ivec2(0, -2), lastPixel);
                float gap = min(gapTotal * 5.0 / 16.0, 0.05 - waterVn / 10.0);

                // The fine noise is finer than a block, so it can only sparkle once a pixel
                // covers one. Keyed to the pixel's size in the world, never to a distance.
                float pixelBlocks = max(length(dFdx(worldPos.xz)), length(dFdy(worldPos.xz)));
                float fineNoise = (noise2 - noise1) / 2.0
                    * (1.0 - smoothstep(0.25, 1.0, pixelBlocks));
                diff = upness * clamp(1.0 - gap * 1500.0 + fineNoise, 0.0, 1.0)
                    * abs(waterShoreFoam);
            }
#endif
            float grain = upness
                * (gnoise(vec3(a * 0.4, b * 0.4, vhWaterFlow)) / 2.0 + noise2 / 2.0 + 0.5) / 2.0;
            float bright = (terraColor.r + terraColor.g + terraColor.b) / 3.0;
            // Vanilla's `bright` is rgba, the light on the surface, and `light` above is that same
            // term. Taken from the water's own dark colour, shore foam comes out about 5x too faint.
            float surfaceLight = (light.r + light.g + light.b) / 3.0;
            terraColor.rgb += vec3(max(0.0, surfaceLight * diff * 0.3 * waterAmount
                + bright * grain / 10.0 * foamAmount));
            terraColor.a += (
                max(0.0, diff / 16.0 * waterAmount
                    + grain / (12.0 - 8.0 * min(1.0, vhWindSpeed)) * foamAmount)
                + waterVn / 4.0 * foamAmount) / clamp(waterFresnelValue, 0.5, 1.0);
            // .dlwater shore paint: what the depth read found, white at the shore.
            if (waterShoreFoam < 0.0) terraColor = vec4(vec3(diff), 1.0);
        }

        // Specular sun glint. Vanilla also scales this by a shadow-map sample; distant open
        // water is unshadowed, and this shader has no shadow lookup, so that factor is 1.
        if (waterGlint > 0.0 && vhSunSpecular > 0.0)
        {
            vec3 noisepos = vec3(foamPos.x, foamPos.z, vhWaterWave / 8.0 + vhWindWave / 6.0);
            float dy = noise2 / 20.0 + clamp(gnoise(noisepos) / 10.0, 0.0, 0.6);
            vec3 waveNormal = normalize(vec3(dy, 1.0, -dy));
            vec3 eye = normalize(vec3(worldPos.x, worldPos.y - 2.0, worldPos.z));
            float p = dot(reflect(vhSunPosRel, waveNormal), eye);
            if (p > 0.0)
            {
                float sunb = clamp(vhSunPosRel.y * 10.0, 0.0, 1.0)
                    * clamp(1.5 - vhSunPosRel.y, 0.0, 1.0) * vhSunSpecular;
                float specular = pow(p, 50.0) * sunb;
                float weight = upness
                    * clamp(specular * clamp(1.5 * mix(vhSeamShadowIntensity, vhSteadyShadowIntensity, vhSteady), 0.0, 1.0)
                        * pow(vhCloudBright, 4.0), 0.0, 1.0)
                    * waterAmount * waterGlint;
                // chunkliquid.fsh fogs the reflected sky here, then fogs the finished liquid
                // below. Keep that exact ordering at the handoff even though it looks like a
                // double application when read in isolation.
                vec3 reflected = applyFog(vec4(vhReflectColor, 1.0), fogAmount).rgb;
                terraColor.rgb = mix(terraColor.rgb, reflected + noise1 * 0.2, weight);
                terraColor.a = mix(terraColor.a, terraColor.a + specular / 2.0, weight);
            }
        }

        terraColor.a = clamp(terraColor.a, 0.0, 1.0);
    }
#endif

    // Vanilla removes atmospheric fog from submerged ground, then mixes it toward
    // waterMurkColor. Sunlight absorption alone cannot reproduce either operation.
    // The engine's separate liquid-depth target is complete before opaque rendering,
    // so this reads no attachment of the framebuffer we are currently writing.
    // Use the same screen-space test as vanilla: the visible bed can be in a different
    // ownership cell from the water in front of it. No extra overlap or radius.
    float groundMurk = 0.0;
    float groundFog = fogAmount;
    if (!translucent && waterGroundMurk == 1)
    {
        groundMurk = vhUnderwaterMurkiness();
        groundFog = clamp(fogAmount - 50.0 * groundMurk, 0.0, 1.0);
    }
    terraColor = applyFog(terraColor, groundFog);
    // chunkliquid.fsh makes distant water itself opaque as atmospheric fog rises:
    // applyFog changes its colour, then the shader adds fogAmount to alpha before OIT.
    // Leaving that second step out made vanilla's last visible water surge toward opaque
    // while cached water started again at its Fresnel/texture alpha, drawing the broad
    // handoff band even though the ground colour and liquid depth were continuous.
#ifndef VH_PACKED
    if (band == 1) terraColor.a = clamp(terraColor.a + fogAmount, 0.0, 1.0);
#endif
    terraColor = applySpheresFog(terraColor, groundFog, worldPos.xyz);
    if (!translucent && waterGroundMurk == 1)
        terraColor.rgb = applyUnderwaterEffects(terraColor.rgb, groundMurk);

    // Distance haze (dev.20; owner: "a haze effect to LOD that increases with distance, so things in
    // front of each other will look closer"). Zero at the vanilla edge, so the seam is untouched, and
    // growing as 1 - exp(-distance / vhHazeDistance) beyond it toward vhHazeStrength: the air a ray
    // crosses. Thinner when that air is high: the mean of the camera's and the ground's height above
    // sea level, falling off over 400 blocks, so from a peak the far valleys still haze while a
    // flight over the clouds sees further. In the seam fog's steady colour, which follows the time
    // of day and only part of the weather where the player stands, so haze and fog bank agree. Before
    // the far edge's fade below, which still ends in Farseer's colour, so there is no line there.
    if (vhHazeStrength > 0.0)
    {
        float vhBeyond = vhHorizDist - vhHazeFrom;
        if (vhBeyond > 0.0)
        {
            float vhCameraY = yLevel - worldPos.y;
            float vhAirY = max(0.0, 0.5 * (yLevel + vhCameraY) - float(silhouetteSeaLevel));
            float vhThin = exp(-vhAirY / 400.0);
            float vhHaze = vhHazeStrength * (1.0 - exp(-vhBeyond * vhThin / vhHazeDistance));
            terraColor.rgb = mix(terraColor.rgb, vhHazeColour, vhHaze);
        }
    }

    // Dissolve both the far edge of the cache and the edges of the explored area
    // into the sky, so neither ends in a visible wall.
    float fade = max(smoothstep(0.75, 1.0, dist), edgeFade);

    // Only work out the sky where it is actually mixed in. mix(x, y, 0.0) is x, so
    // skipping this where fade is zero cannot change a pixel, and fade is zero across
    // the inner part of the band, which is most of the terrain on screen.
    //
    // It is worth skipping. getSkyColorAt costs several texture fetches, three
    // normalize calls, a pow, and a noise chain of eight sin calls, per fragment,
    // and all of it was being multiplied by zero.
    //
    // The branch is coherent: fade is a function of distance, so the fragments that
    // take it are a ring near the horizon rather than a speckle across the screen.
    if (fade > 0.0) {
        vec4 skyColor = vec4(1.0);
        vec4 skyGlow = vec4(1.0);
        vec3 worldPosInSky = normalize(worldPos.xyz) * 250.0;
        // Only the sky colour takes the corrected value. The glow clamp below is this
        // mod's own night dimming, not a transcription of vanilla, and its 0.05 constant
        // is calibrated against DayLightStrength - SkyDaylight never falls below 0.0625,
        // so feeding it here would leave a faint glow burning all night.
        float skyLight = lightSkyDayLight == 1 ? skyDayLight : dayLight;
        getSkyColorAt(worldPosInSky, sunPosition, 0.25, clamp(skyLight, 0.0, 1.0), horizonFog, skyColor, skyGlow);
        float murkiness = max(0.0, vhSkyMurkiness() - 14.0 * fogDensityIn);
        skyColor.rgb = applyUnderwaterEffects(skyColor.rgb, murkiness);
        skyGlow.y *= clamp((dayLight - 0.05) * 2.0 - 50.0 * murkiness, 0.0, 1.0);

        vec4 fadeColor = skyColor;
        vec4 fadeGlow = skyGlow;
        if (silhouetteEnabled == 1)
        {
            vhSilhouetteTerrainColor(worldPos.xyz, yLevel, sunPosition, sunColor, dayLight,
                horizonFog, fogAmount, silhouetteSkyTint, silhouetteColorTint,
                silhouetteLightLevelBias, 1.0, fadeColor, fadeGlow);
            fadeGlow *= dist;
        }

        outColor = mix(terraColor, fadeColor, fade);
        outGlow = mix(vec4(0.0), fadeGlow, fade);
    } else {
        outColor = terraColor;
        outGlow = vec4(0.0);
    }

#if SSAOLEVEL > 0
    outGPosition = vec4(0.0);
    outGNormal = vec4(0.0);
#endif
