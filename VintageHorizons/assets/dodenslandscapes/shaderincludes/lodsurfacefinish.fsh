    // Vanilla's light term, derived by reading applyLight in fogandlight.vsh for the
    // case a LOD section is in: sky light, no baked block light, no glow. Every scale
    // factor there cancels except the contrast constant and the sun light level, leaving
    // the pixel multiplied by 1.05 * lightColor.a * ambientColor. The ambient colour
    // already carries the sunset hue, the night blue, and the scene-brightness dimming,
    // so nothing here has to re-derive any of them; sunLightLevel is the sun level, and
    // the comment on it says why treating it as 1 was worth 24% brightness everywhere.
    // brightnessFloorScale is the game's minbrightness setting as a factor on that term.
    // dev.19: the game's ambient colour and shadow intensity describe the weather where the player
    // stands, so a storm overhead dimmed every mountain to the horizon (owner). At the vanilla edge
    // ground takes them as vanilla's does; over vhSteadySpan blocks beyond it, the steady values
    // without that weather, and the clouds over far ground darken it instead (cloud shadows).
    float vhSteady = smoothstep(vhSteadyFrom, vhSteadyFrom + vhSteadySpan, length(worldPos.xz));
    vec3 vhAmbient = mix(rgbaAmbientIn, vhSteadyAmbient, vhSteady);
    vec3 light = lightAmbientColor == 1
        ? 1.05 * sunLightLevel * vhAmbient * brightnessFloorScale
        : clamp(sunColor * dayLight, 0.02, 1.0);
    // Vanilla ground receives this factor through applyFogAndShadowWithNormal. Liquid calls
    // getBrightnessFromShadowMap directly and never applies the daylight multiplier, so
    // sharing ground's boost made cached water up to 22.7% brighter at the handoff.
    if (lightDayBoost == 1 && band != 1)
        light *= 1.0 + max(0.0, mix(shadowIntensity, vhSteadyShadowIntensity, vhSteady) * 2.0 - 1.66) / 1.5;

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
    // How much of the sun the cloud above stops, for terrain shadows below: none under solid cloud.
    float vhSunCloudBlocked = 0.0;
    float vhCloudStrength = vhCloudShadowDepth * smoothstep(0.0, 0.15, sunPosition.y)
        * smoothstep(0.15, 0.5, dayLight);
    // Under its own cloud the game dims the whole view, vanilla terrain with it, so near the seam the
    // shadow also gives way by how solid the cloud over the player is: no hard line at vanilla's
    // edge then, and full shadows still reach the seam while the player stands in sun.
    float vhCloudKeep = 1.0 - max(vhCloudShadowSeamFade, vhCloudPlayerCover) * bandWeight;
    if (vhCloudShadowEnabled == 1 && vhCloudStrength > 0.0 && vhCloudKeep > 0.0)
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
        vhCloudBright = 1.0 - vhCloudStrength * vhCloudBlocked * vhCloudKeep;
        shade = min(shade, vhCloudBright);
        vhSunCloudBlocked = vhCloudBlocked;
    }

    // Terrain shadows (0.5.3-dev.17). From the fragment toward the sun, twelve steps that widen
    // from 12 to about 700 blocks over the height map; any land or canopy above the ray shades it,
    // softly over 6 blocks. The ray starts 12 blocks out and 1.5 up so a surface does not shade
    // itself through its own 8-block cell. Never past the ring's reach, and faded out before it.
    //
    // Toward the SUN, whatever the light vector follows, and as dark as the strength until the sun
    // is within about three degrees of the horizon, then gone by its last third of a degree. Not the
    // game's shadowIntensity (dev.17-dev.18): the game takes its own shadows away as the sun gets
    // low, and by the fog where the player stands, so the longest shadows of the day never showed
    // (owner). Under cloud there is no direct sun, so the cloud above takes them away instead.
    vec3 vhSun = normalize(sunPosition);
    if (vhTerrainShadowStrength > 0.0 && vhSun.y > 0.003)
    {
        float vhSunFlat = length(vhSun.xz);
        float vhFromCamera = length(worldPos.xz);
        float vhShadowFade = 1.0 - smoothstep(0.85 * vhShadowReach, vhShadowReach, vhFromCamera);
        float vhDirectShadow = vhTerrainShadowStrength * smoothstep(0.003, 0.05, vhSun.y)
            * (1.0 - vhSunCloudBlocked);
        // Where the game will draw its own shadows, these give way to them, by the game's own fade
        // from full near the player to none at 90% of its shadow range (dev.47; owner's reference
        // videos). Cached ground there turns into the game's as the player nears, and the shadow
        // then stays the game's instead of dropping a chunk at a time. A low sun fades the game's.
        // Small shadows (trees, bumps) give way completely wherever the game draws any shadows, which
        // it draws of the same trees crisply, and come in only past its range (dev.48, owner).
        float vhGiveWay = 1.0;
        float vhSmallGiveWay = 1.0;
        if (vhVanillaShadowRange > 0.0)
        {
            float vhToCamera = length(worldPos.xyz);
            vhGiveWay = 1.0 - vhVanillaShadowIntensity * clamp(1.0
                - (clamp(vhToCamera / vhVanillaShadowRange - 0.15, 0.0, 1.0) * 2.0 - 0.5), 0.0, 1.0);
            vhSmallGiveWay = 1.0 - vhVanillaShadowIntensity
                * (1.0 - smoothstep(0.9 * vhVanillaShadowRange, 1.15 * vhVanillaShadowRange, vhToCamera));
        }
        vhDirectShadow *= vhGiveWay;
        // Both height maps can block at most all the remaining direct sun. If the
        // ground is already that dark, tracing either height map cannot change shade.
        if (vhSunFlat > 0.001 && vhFromCamera < vhShadowReach && 1.0 - vhDirectShadow * vhShadowFade < shade)
        {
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
            // Small terrain shadows (dev.18): first eight short steps, 2 to about 43 blocks, over the
            // fine map, where each cell is the highest top of its 2x2 columns, so small hills and
            // every tree within level 0 shade the ground beyond them. A softer 2-block edge and a
            // 0.6-block offset suit its scale. Faded out over the last stretch of its reach, where
            // level 0 ends and the coarse map alone carries on.
            if (vhSmallShadowShare > vhShadowed && vhSmallGiveWay > 0.0 && vhFromCamera < vhFineShadowReach)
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
                // The direct strength already holds vhGiveWay, which is never below vhSmallGiveWay.
                vhShadowed = max(vhShadowed, vhSmall * vhSmallShadowShare
                    * min(1.0, vhSmallGiveWay / max(vhGiveWay, 0.001))
                    * (1.0 - smoothstep(0.85 * vhFineShadowReach, vhFineShadowReach, vhFromCamera)));
            }
            shade = min(shade, 1.0 - vhDirectShadow * vhShadowed * vhShadowFade);
        }
    }

    vec4 terraColor = vec4(albedo, outAlpha);
    terraColor.rgb *= shade * light;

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
                    * clamp(specular * clamp(1.5 * shadowIntensity, 0.0, 1.0)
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
    if (band == 1) terraColor.a = clamp(terraColor.a + fogAmount, 0.0, 1.0);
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
        float vhBeyond = length(worldPos.xz) - vhHazeFrom;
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
