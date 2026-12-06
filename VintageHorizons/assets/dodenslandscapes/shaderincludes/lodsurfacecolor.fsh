    // Flat-shaded facet normal from position derivatives - no normals in the mesh.
    vec3 normal = normalize(cross(dFdx(worldPos.xyz), dFdy(worldPos.xyz)));

    // sunPosition arrives as Calendar.SunPositionNormalized, so it is already a unit
    // vector. The call below passes it to getSkyColorAt unnormalized for the same reason.
    //
    // lightPosition is the engine's own shading vector: the sun position lerped toward
    // the moon as moonlight overtakes sunlight. Vanilla terrain shades by that, not by
    // the sun, so at night vanilla lights slopes from the moon while this shader was
    // still lighting them from a sun below the horizon.
    vec3 lightVec = lightMoonDir == 1 ? lightPosition : sunPosition;
    float sunAngle = dot(normal, lightVec);
    float shade = lightVanillaRamp == 1
        ? max(0.45, 0.5 + 0.5 * sunAngle)
        : 0.55 + 0.45 * max(0.0, sunAngle);

    // Vanilla never lets an up-facing surface darken as the sun drops. Its
    // getBrightnessFromNormal floors the shade at normal.y * 0.95, with a comment in the
    // engine's own source saying that block tops coming out darker than block sides looks
    // uncanny; its liquid shader does not shade by normal at all. Without the same floor,
    // cached ground fell to 0.55 at dawn and dusk while the vanilla ground beside it stayed
    // near 0.95, and the two only matched around midday - reported as the colour matching
    // well at some times of day and not others, after the albedo itself was already exact.
    //
    // A max, so this can only ever brighten: cliffs and side faces keep the shading they
    // had, and only surfaces that actually face upwards are affected.
    //
    // Behind a switch because it is a judgement call about how distant ground should look at
    // dawn and dusk, and the only way to settle that is to flip it while looking at the
    // ground. See .dltoplight.
    if (flatTopLight == 1) shade = max(shade, clamp(normal.y, 0.0, 1.0) * 0.95);

    // Decode the tint slot, then snow line on up-facing terrain.
    int vhSlotRaw = int(vertexColor.a * 255.0 + 0.5);
    int band = vhSlotRaw / TINT_SLOTS;  // 0 opaque, 1 water, 2 thin, 3 observed snow
#ifdef VH_PACKED
    const bool translucent = false;
#endif
#ifndef VH_PACKED
    bool translucent = band == 1 || band == 2;
#endif

#ifdef VH_PACKED
    // Post-Early-Z climate, seasonal leaf variation and frost resolution (0.5.3-dev.57).
    int vhSlot = clamp(vhSlotRaw - band * TINT_SLOTS, 0, TINT_SLOTS - 1);
    vec3 tint = tintFallback[vhSlot].rgb;
    float tintAlpha = tintFallback[vhSlot].a;
    float snowLineAtVertex = snowLineY;
    float vhFrostAlpha = 0.0;
    float vhFrostBlend = 0.0;
    bool vhUsePredictedSnow = false;
    bool vhHoldCapturedSnow = false;
    float vhPredictedSnow = 0.0;
    bool vhSnowableSurface = (vhSurfaceFlags & 1) != 0;
    bool vhObservedSurface = (vhSurfaceFlags & 2) != 0;
    if (vhSnowFieldEnabled == 1)
    {
        int vhSnowChunkX = int(floor(terrainPos.x * (1.0 / 32.0)));
        int vhSnowChunkZ = int(floor(terrainPos.z * (1.0 / 32.0)));
#ifndef VH_NO_SEAM
        // Integer section origin + section-local offset keeps chunk/quadrant boundaries exact
        // even at 512k+ world coordinates, matching ownership mask precision.
        vhSnowChunkX = maskSectionOriginX + int(floor(sectionLocal.x / 32.0));
        vhSnowChunkZ = maskSectionOriginZ + int(floor(sectionLocal.z / 32.0));
#endif
        int vhSnowCx = vhSnowChunkX >> 1;
        int vhSnowCz = vhSnowChunkZ >> 1;
        bool vhSnowFresh = false;
        bool vhSnowValid = false;
        vec4 vhSnowTexel = vec4(0.0);
        if (vhSnowCx >= vhSnowMinCellX && vhSnowCx < vhSnowMinCellX + vhSnowCapacity
            && vhSnowCz >= vhSnowMinCellZ && vhSnowCz < vhSnowMinCellZ + vhSnowCapacity)
        {
            int vhSnowWrap = vhSnowCapacity - 1;
            vhSnowTexel = texelFetch(vhSnowField,
                ivec2(vhSnowCx & vhSnowWrap, vhSnowCz & vhSnowWrap), 0);
            int vhSnowMeta = int(vhSnowTexel.b * 255.0 + 0.5);
            int vhSnowQuad = (vhSnowChunkX & 1) + 2 * (vhSnowChunkZ & 1);
            vhSnowValid = (vhSnowMeta & 16) != 0;
            // Only level-0 sections (columnBlocks == 1) hold a local 32-block sighting; coarse
            // L1+ stand-ins may carry older mip data and must never inherit an L0 freshness hold.
            vhSnowFresh = (columnBlocks <= 1.5) && ((vhSnowMeta & (1 << vhSnowQuad)) != 0);
        }

        if (vhSnowFresh)
        {
            // Fresh L0 quadrants hold their exact captured state (snowable or non-snowable) and
            // never fall through to the legacy altitude snow-line fallback.
            vhHoldCapturedSnow = true;
        }
        else if (vhSnowValid && vhSnowableSurface)
        {
            vhUsePredictedSnow = true;
            float vhAccumSpan = max(vhSnowAccumMax + 1.0, 2.6);
            float vhAccumLow = -1.0 + vhSnowTexel.r * vhAccumSpan;
            float vhAccumHigh = -1.0 + vhSnowTexel.g * vhAccumSpan;
            float vhAccumY = clamp(
                (yLevel - vhSnowSeaLevel) / max(vhSnowMapHeight - vhSnowSeaLevel, 1.0),
                0.0, 1.0);
            float vhSnowAccum = mix(vhAccumLow, vhAccumHigh, vhAccumY);
            // Vanilla WeatherSimulationSnowAccum: visible snow spans [1.1, 1.6).
            vhPredictedSnow = smoothstep(1.1, 1.6, vhSnowAccum);
        }
    }
    if (!vhUsePredictedSnow && !vhHoldCapturedSnow && (vhObservedSurface || !vhSnowableSurface))
    {
        // Per-quad observation flag (bit 14 of Top cap XOR): observed surfaces with no valid
        // seasonal prediction (including while vhSnowFieldEnabled == 0) keep their captured state
        // across mixed 64-block cells, while genuinely unobserved snowable terrain (worldgen peeks
        // / Terrain Ahead) falls through to the altitude snow-line caps in climateField.
        vhHoldCapturedSnow = true;
    }

    vec4 vhClimateSample = vec4(0.0);
    bool vhHaveClimate = false;
    if (climateFieldEnabled == 1)
    {
        if (vhClimateLinear == 1)
        {
            float vhCap = float(climateCapacity);
            float vhFx = clamp(terrainPos.x / climateCellBlocks - 0.5,
                float(climateMinCellX), float(climateMinCellX + climateCapacity - 1));
            float vhFz = clamp(terrainPos.z / climateCellBlocks - 0.5,
                float(climateMinCellZ), float(climateMinCellZ + climateCapacity - 1));
            int vhBaseX = climateMinCellX & ~(climateCapacity - 1);
            int vhBaseZ = climateMinCellZ & ~(climateCapacity - 1);
            vec2 vhClUv = vec2(vhFx - float(vhBaseX) + 0.5, vhFz - float(vhBaseZ) + 0.5) / vhCap;
            vhClimateSample = textureLod(climateField, vhClUv, 0.0);
        }
        else
        {
            float fx = terrainPos.x / climateCellBlocks - 0.5;
            float fz = terrainPos.z / climateCellBlocks - 0.5;
            int lo = climateMinCellX;
            int hi = climateMinCellX + climateCapacity - 2;
            int cx = clamp(int(floor(fx)), lo, hi);
            int loZ = climateMinCellZ;
            int hiZ = climateMinCellZ + climateCapacity - 2;
            int cz = clamp(int(floor(fz)), loZ, hiZ);

            vec4 c00 = climateCell(cx, cz);
            vec4 c10 = climateCell(cx + 1, cz);
            vec4 c01 = climateCell(cx, cz + 1);
            vec4 c11 = climateCell(cx + 1, cz + 1);
            vhClimateSample = mix(mix(c00, c10, clamp(fx - float(cx), 0.0, 1.0)),
                                  mix(c01, c11, clamp(fx - float(cx), 0.0, 1.0)),
                                  clamp(fz - float(cz), 0.0, 1.0));
        }
        snowLineAtVertex = climateSnowMinY + vhClimateSample.a * 255.0 * climateSnowStepY;
        vhHaveClimate = true;
    }

    vec4 vhPageRow = tintPages[vhSlot];
    int vhMaterialFlags = int(vhPageRow.b * 255.0 + 0.5);
    bool vhFrostUnmapped = (vhMaterialFlags & 4) != 0;
    bool vhIsLeaves = (vhMaterialFlags & 1) != 0;
    bool vhWantFrost = false;
    float vhHereTemp = 1.0;
    if ((vhMaterialFlags & 2) != 0 && vhHaveClimate)
    {
        float vhFrostAdjusted = clamp(
            vhClimateSample.r * 255.0 - (yLevel - climateSeaLevel) / 1.5,
            0.0, 255.0) / 255.0;
        vhHereTemp = vhFrostAdjusted + seasonTemperature;
        vhWantFrost = vhHereTemp < 0.333;
    }

    int vhTintPage = 255;
    if (climateTintEnabled == 1 && vhHaveClimate
        && (climateFadeBlocks <= 0.0 || columnBlocks <= climateFadeBlocks))
    {
        vhTintPage = int(vhPageRow.r * 255.0 + 0.5);
    }
    int vhSeasonPage = 255;
    float vhSeasonAmount = 0.0;
    float vhAdjusted = 0.0;
    float vhRainfall = 0.0;
    float vhSeasonWeight = 0.0;
    vec4 vhSeasonRow = vec4(0.0);
    if (vhTintPage < 255)
    {
        vec2 vhClimate = vhClimateSample.rg * 255.0;
        float vhSeaDist = yLevel - climateSeaLevel;
        vhAdjusted = clamp(vhClimate.x - vhSeaDist / 1.5, 0.0, 255.0);
        int vhRainY = int(floor(vhSnapPlane(yLevel)));
        vhRainfall = clamp(
            vhClimate.y
            + float((vhRainY - climateRainSeaLevel) / 2)
            + 5.0 * float(clamp(8 + climateRainSeaLevel - vhRainY, 0, 8)), 0.0, 255.0);
        float vhWeightTemp = vhAdjusted + max(0.0, vhSeaDist * 1.5);
        vhSeasonWeight = clamp(
            0.5 - cos(vhWeightTemp / 42.0) / 2.3
            + max(0.0, 128.0 - vhWeightTemp) / 512.0
            - max(0.0, vhWeightTemp - 130.0) / 200.0, 0.0, 1.0);
        vhSeasonRow = texelFetch(slotTable, ivec2(vhSlot, 0), 0);
        vhSeasonPage = int(vhPageRow.g * 255.0 + 0.5);
        float vhCoarse = clamp((columnBlocks - 1.0)
            / max(leafSeasonFadeBlocks - 1.0, 1.0), 0.0, 1.0);
        vhSeasonAmount = leafSeasonVariation * (1.0 - vhCoarse);
    }

    bool vhUseVanillaFrost = false;
    bool vhUseVanillaSeason = false;
    float vhVanillaFrostAlpha = 0.0;
    vec3 vhSyncedSeason = vec3(0.0);

#ifndef VH_NO_SEAM
    // Compute continuous sectionLocal derivatives outside dynamic branches so 2x2 helper lanes
    // never diverge when driving textureGrad on the mipmapped seasonal atlas.
    vec3 vhDslDx = dFdx(sectionLocal);
    vec3 vhDslDy = dFdy(sectionLocal);
    // Restrict exact 3-corner vanilla noise to the inner seam band (vhInSeamBand at L0, which
    // includes the first cache-owned cell even under .dlband width 8, inner 0): outer L0
    // (VH_NO_SEAM) compiles this block out completely (zero outer ALU cost and zero float32
    // terrainPos ULP drift).
    vhUseVanillaFrost = vhInSeamBand && vhVanillaSeamSync == 1
        && columnBlocks <= 1.5 && vhWantFrost;
    vhUseVanillaSeason = vhInSeamBand && vhVanillaSeamSync == 1
        && columnBlocks <= 1.5 && vhSeasonPage < 255 && vhSeasonAmount > 0.0
        && vhSeasonWeight * vhSeasonRow.a > 0.0 && leafSeasonCheapRow == 0;

    if (vhUseVanillaFrost || vhUseVanillaSeason)
    {
        // Shared L0 vanilla coordinate frame: worldBlockPos - playerReferencePos.
        // Subtracting integer 32-block chunk origins first keeps float32 exact at 512k+
        // coordinates and preserves fractional playerReferencePos after a 20,000-block rebase.
        vec3 vhRefDelta = vec3(
            float((maskSectionOriginX - vhPlayerRefChunkX) * 32) - vhPlayerRefRem.x,
            -vhPlayerRefRem.y,
            float((maskSectionOriginZ - vhPlayerRefChunkZ) * 32) - vhPlayerRefRem.z);
        if (vhFaceAxis >= 1 && vhFaceAxis <= 3)
        {
            vec3 vhC0, vhC1, vhC2, vhTriW;
            vec2 vhDUvDx, vhDUvDy;
            bool vhTriFlip, vhCornersInt;
            vhVanillaFaceTriangle(sectionLocal, vhRefDelta, vhFaceAxis, normal,
                vhDslDx, vhDslDy, vhC0, vhC1, vhC2, vhTriW,
                vhDUvDx, vhDUvDy, vhTriFlip, vhCornersInt);
            // Share valuenoise(corner / 2.0) across frost coarse octave, seasonal b/40 column
            // jitter, and leaf row noise so it is evaluated once per triangle corner. On integer
            // block corners, vhVanillaNoiseHalfInt3 shares one lattice cube (8 perms even-Y, 14
            // odd-Y/wall instead of 48).
            vec3 vhHalfN = vhCornersInt
                ? vhVanillaNoiseHalfInt3(vhC0, vhC1, vhC2)
                : vec3(vhValueNoiseFast(vhC0 / 2.0), vhValueNoiseFast(vhC1 / 2.0), vhValueNoiseFast(vhC2 / 2.0));
            if (vhUseVanillaFrost)
            {
                vec3 vhFineFrost = vhCornersInt
                    ? vhVanillaNoiseInt3(vhC0 * 2.0, vhC1 * 2.0, vhC2 * 2.0)
                    : vec3(vhValueNoiseFast(vhC0 * 2.0), vhValueNoiseFast(vhC1 * 2.0), vhValueNoiseFast(vhC2 * 2.0));
                vec3 vhFrost3 = (vhHalfN + vhFineFrost) * 1.25 - 0.5;
                // Vanilla interpolates signed frostAlpha across the triangle, then tests > 0 per fragment.
                vhVanillaFrostAlpha = max(0.0, dot(vhTriW, vhFrost3));
            }
            if (vhUseVanillaSeason)
            {
                vec3 vhOneN = vhCornersInt
                    ? vhVanillaNoiseInt3(vhC0, vhC1, vhC2)
                    : vec3(vhValueNoiseFast(vhC0), vhValueNoiseFast(vhC1), vhValueNoiseFast(vhC2));
                vec3 vhU3 = clamp(vec3(vhSeasonRel) + (vhOneN + vhHalfN) / 40.0, 0.01, 0.99);
                vec3 vhV3 = vhIsLeaves
                    ? clamp((vhVanillaNoiseSharedCell3(vhC0 / 6.0, vhC1 / 6.0, vhC2 / 6.0)
                        + vhHalfN - 0.55) * 1.25,
                        0.5 / 16.0, 15.5 / 16.0)
                    : clamp((vhVanillaNoiseSharedCell3(vhC0 / 24.0, vhC1 / 24.0, vhC2 / 24.0)
                        + vhVanillaNoiseSharedCell3(vhC0 / 12.0, vhC1 / 12.0, vhC2 / 12.0) - 0.55) * 1.25,
                        0.5 / 16.0, 15.5 / 16.0);
                // Analytic triangle-plane gradients drive hardware mip selection without kinking
                // at block edges or triangle diagonals (matches vanilla's vertex-interpolated UV).
                float vhDuDu = vhTriFlip ? (vhU3.z - vhU3.y) : (vhU3.y - vhU3.x);
                float vhDuDv = vhTriFlip ? (vhU3.y - vhU3.x) : (vhU3.z - vhU3.y);
                float vhDvDu = vhTriFlip ? (vhV3.z - vhV3.y) : (vhV3.y - vhV3.x);
                float vhDvDv = vhTriFlip ? (vhV3.y - vhV3.x) : (vhV3.z - vhV3.y);
                vec2 vhSeasonGradX = vec2(vhDuDu * vhDUvDx.x + vhDuDv * vhDUvDx.y,
                                          vhDvDu * vhDUvDx.x + vhDvDv * vhDUvDx.y);
                vec2 vhSeasonGradY = vec2(vhDuDu * vhDUvDy.x + vhDuDv * vhDUvDy.y,
                                          vhDvDu * vhDUvDy.x + vhDvDv * vhDUvDy.y);
                vhSyncedSeason = seasonSampleGrad(vhSeasonPage,
                    dot(vhTriW, vhU3), dot(vhTriW, vhV3), vhSeasonGradX, vhSeasonGradY);
            }
        }
        else
        {
            // Crossed plants, leaf clusters, and twigs (vhFaceAxis >= 4): single-point evaluation
            // in vanilla's reference frame keeps dense forests fast while sharing valuenoise(vp/2).
            vec3 vhVp = vhRefDelta + vec3(sectionLocal.x, vhSnapPlane(sectionLocal.y), sectionLocal.z);
            float vhHalf1 = vhValueNoiseFast(vhVp / 2.0);
            if (vhUseVanillaFrost)
                vhVanillaFrostAlpha = max(0.0, (vhHalf1 + vhValueNoiseFast(vhVp * 2.0)) * 1.25 - 0.5);
            if (vhUseVanillaSeason)
            {
                float vhB1 = vhValueNoiseFast(vhVp) + vhHalf1;
                float vhSeasonU = clamp(vhSeasonRel + vhB1 / 40.0, 0.01, 0.99);
                float vhSeasonV = clamp(((vhIsLeaves
                    ? vhValueNoiseFast(vhVp / 6.0) + vhHalf1
                    : vhValueNoiseFast(vhVp / 24.0) + vhValueNoiseFast(vhVp / 12.0)) - 0.55) * 1.25,
                    0.5 / 16.0, 15.5 / 16.0);
                vhSyncedSeason = seasonSampleGrad(vhSeasonPage, vhSeasonU, vhSeasonV,
                    vec2(0.0), vec2(0.0));
            }
        }
    }
#endif

    if (vhWantFrost)
    {
        if (vhUseVanillaFrost)
        {
            // Pure vanilla frost throughout the seam band (including the first cache-owned cell at
            // bandWeight < 1.0): blending two uncorrelated speckle patterns across bandWeight steps
            // leaks old noise at the seam and washes out contrast into concentric rings.
            vhFrostAlpha = vhVanillaFrostAlpha;
        }
        else
        {
            // Past L0 the 1-block and 2-block frost noises are sub-pixel; use vanilla's real
            // fract(k/41) triangle-interpolated mean (0.7189). Outside the inner seam band (or
            // when vanilla seam sync is off), L0 uses the fast 3D LUT path.
            float vhFarFrostNoise = columnBlocks > 1.5
                ? 0.7189
                : (vhValueNoise(terrainPos / 2.0) + vhValueNoiseLinear(terrainPos)) * 1.25 - 0.5;
            vhFrostAlpha = max(0.0, vhFarFrostNoise);
        }
        vhFrostBlend = vhFrostAlpha * clamp((0.333 - vhHereTemp) * 15.0, 0.0, 1.0);
    }

    if (vhTintPage < 255)
    {
        vec3 vhSeason = vhSeasonRow.rgb;
        if (vhSeasonPage < 255 && vhSeasonAmount > 0.0)
        {
            if (vhUseVanillaSeason)
            {
                vhSeason = mix(vhSeason, vhSyncedSeason, vhSeasonAmount);
            }
            else
            {
                bool vhSnapX = vhFaceAxis == 2;
                bool vhSnapZ = vhFaceAxis == 3;
#ifdef VH_PURE_SOLID
                vhSnapX = abs(normal.x) > 0.5;
                vhSnapZ = abs(normal.z) > 0.5;
#endif
                vec3 vhSeasonPos = floor(vec3(
                    vhSnapX ? floor(terrainPos.x + 0.5) : terrainPos.x,
                    vhSnapPlane(terrainPos.y),
                    vhSnapZ ? floor(terrainPos.z + 0.5) : terrainPos.z));
                vhSeason = mix(vhSeason, seasonAt(vhSeasonPage, vhSeasonPos, vhIsLeaves), vhSeasonAmount);
            }
        }

        vec4 vhClimateTint = climateColor(vhTintPage, vhAdjusted, vhRainfall);
        vec3 vhBlended = mix(vhClimateTint.rgb, vhSeason, vhSeasonWeight * vhSeasonRow.a);
        vec3 vhShare = texelFetch(slotTable, ivec2(vhSlot, 1), 0).rgb;
        tint = clamp(vhShare + (1.0 - vhShare) * vhBlended, 0.0, 1.0);
        tintAlpha = vhClimateTint.a;
    }
#endif

    // WATER IS NOT SHADED BY ITS NORMAL, because vanilla's is not - chunkliquid.fsh has no
    // normal term at all, which the comment above already says. It made no difference while
    // cached water was a flat plane and every normal was the same, and it made a very visible
    // one the moment the surface started carrying vanilla's wave: a tilted quad picked up a
    // different shade from a flat one, and the boundary between them drew a bright crease.
    // Measured off an owner screenshot at a chunk edge, a 20-pixel band went from luma 29 to
    // 49 and back - a 70% step across three rows, where the geometry either side is the same
    // water at the same depth.
#ifndef VH_PACKED
    bool vhUsePredictedSnow = false;
    bool vhHoldCapturedSnow = false;
    float vhPredictedSnow = 0.0;
    if (band == 1) shade = 1.0;
#endif

    vec3 vhSurfaceTint = tint;
    bool vhFullSnowCover = vhUsePredictedSnow ? (vhPredictedSnow >= 0.999) : (band == 3);
#ifndef VH_WATER_SURFACE
#ifndef VH_PACKED
    float vhFrostAlpha = frostAtVertex.x;
    float vhFrostBlend = abs(frostAtVertex.y);
    bool vhFrostUnmapped = frostAtVertex.y < 0.0;
#endif
    if (!translucent && band != 1 && !vhFullSnowCover && !vhFrostUnmapped && vhFrostBlend > 0.0)
    {
        // Vanilla frosts the colour-map tint before multiplying by the block texture, leaving
        // the frost blend unclamped above 1.0 so bright noise peaks push toward crisp frost white
        // (and keep the L0 mean aligned with the L1+ constant 0.75). Frosting here avoids
        // dividing by a zero tint channel (which left birch and autumn canopies yellow-green
        // when seasonal blue dropped to zero) and leaves untinted vhCob overlays untouched.
        vec3 frostedTint = mix(vhSurfaceTint, vec3(1.0), vhFrostBlend);
        vhSurfaceTint = frostedTint;
    }
#endif

#ifdef VH_PACKED
    vec3 vhBaseRgb = vertexColor.rgb;
    if (vhBlockSlot >= 0 && vhFaceAxis >= 1 && vhFaceAxis < 4)
    {
        int vhColorRow = vhFaceAxis == 1 ? 1 : (vhFaceAxis == 2 ? 8 : 9);
        // vertexColor is white here but for the water's darkening over a submerged face.
        vhBaseRgb = texelFetch(blockTable, ivec2(vhBlockSlot, vhColorRow), 0).rgb * vertexColor.rgb;
    }
    vec3 albedo = vhBaseRgb * vhSurfaceTint;
#else
    vec3 albedo = vertexColor.rgb * vhSurfaceTint;
#endif
#ifdef VH_PACKED
    const float outAlpha = 1.0;
#endif
#ifndef VH_PACKED
    float outAlpha = band == 2 ? THIN_ALPHA : (band == 1 ? WATER_ALPHA : 1.0);

    // A cached water surface faces up unless it is a wall; the derivative normal's SIGN is
    // whichever way the triangle happened to be wound on screen, so only its magnitude can be
    // trusted here. Vanilla splits on exactly the same threshold, fragNormal.y < 0.5.
    bool waterTop = abs(normal.y) > 0.5;

    // Vanilla's water opacity, transcribed from chunkliquid.vsh. The eye vector is biased
    // 3.5 blocks up, as vanilla's is, and the surface normal is up: the result is a grazing
    // -angle term that is nearly transparent at your feet and clamps opaque within a few tens
    // of blocks. Cached water was a flat 0.66 at every distance, which is why the cached
    // lakebed showed through at the seam where vanilla's water is solid.
    float waterFresnelValue = 1.0;
    if (band == 1)
    {
        vec3 eyeFresnel = normalize(vec3(worldPos.x, worldPos.y - 3.5, worldPos.z));
        // max() rather than vanilla's bare add: a dot product one ulp below -1 would make
        // the cube of a negative number, which is undefined for pow and free here.
        float rise = max(0.0, 1.0 + eyeFresnel.y);
        waterFresnelValue = max(0.2, 0.01 + 4.5 * rise * rise * rise);
        if (waterFresnel == 1)
        {
            outAlpha = clamp(
                0.8 * waterFresnelValue, 0.0, max(0.0, waterMaxAlpha));
            if (!waterTop) outAlpha *= 0.3333333;
        }
    }
#endif

#ifdef VH_WATER_SURFACE
    // Vanilla water is the terrain-atlas tile as well as the view-angle opacity above. The
    // cached surface carried only that tile's mean RGB and no texture alpha, so even identical
    // seabed and murk became a different final colour as soon as the two water surfaces were
    // composited. Sample the live standard-water tile once per world block, globally: ending
    // this term at a quality band would merely move the seam to the band's far edge.
    int waterTintSlot = int(vertexColor.a * 255.0 + 0.5) - TINT_SLOTS;
    if (band == 1 && waterTop && waterTextureEnabled == 1
        && waterTextureSlot > 0 && waterTintSlot == waterTextureTintSlot)
    {
        vec4 waterRect = texelFetch(blockTable, ivec2(waterTextureSlot, 0), 0);
        if (waterRect.z > waterRect.x)
        {
            vec2 rectSize = waterRect.zw - waterRect.xy;
            vec2 tile = terrainPos.xz;
            vec2 localUv = fract(tile);

            // Keep both samples one atlas texel inside the tile, matching vanilla's clamp.
            // Explicit gradients come from the unwrapped world coordinate so fract() cannot
            // choose a coarse mip at every block edge.
            vec2 atlasPixel = 1.0 / max(blockAtlasSize, vec2(1.0));
            vec2 inset = min(atlasPixel / max(rectSize, atlasPixel), vec2(0.49));
            localUv = clamp(localUv, inset, vec2(1.0) - inset);
            vec2 dx = dFdx(tile) * rectSize;
            vec2 dy = dFdy(tile) * rectSize;
            vec4 forwardTexel = textureGrad(
                blockAtlas, waterRect.xy + localUv * rectSize, dx, dy);
            vec4 reverseTexel = textureGrad(
                blockAtlas, waterRect.xy + (vec2(1.0) - localUv) * rectSize, -dx, -dy);

            // chunkliquid.vsh moves between the tile and its inverse with this exact phase.
            float phase = mod(vhWaterStill + length(terrainPos.xz) * 0.3333333, 2.0);
            float stillBlend = smoothstep(0.0, 1.0, abs(phase - 1.0));
            vec4 waterTexel = mix(reverseTexel, forwardTexel, stillBlend);

            // The palette colour is already the texture's mean with climate tint applied, so
            // RGB contributes variation around that mean. Vanilla's getColorMapped multiplies
            // the sampled texture's alpha by climateWaterTint alpha as well; omitting that one
            // channel made cached water about 1.5x as opaque at the measured handoff. The
            // climate-mapped alpha then multiplies the sum of vertex opacity and the foam-mode
            // addition, exactly where chunkliquid.fsh applies it.
            vec3 waterMean = texelFetch(blockTable, ivec2(waterTextureSlot, 2), 0).rgb;
            albedo *= waterTexel.rgb / max(waterMean, vec3(0.02));
            float mappedWaterAlpha = waterTexel.a * tintAlpha;
            float textureAlphaAddition = mappedWaterAlpha;
#if FOAMEFFECT > 0
            textureAlphaAddition = max(0.0, mappedWaterAlpha - 0.4);
#endif
            outAlpha = clamp(
                mappedWaterAlpha * (outAlpha + textureAlphaAddition), 0.0, 1.0);
        }
    }
#endif
