# Plan — Intensity-driven clouds and 3D rain

**Status at 0.5.3-dev.42 (`4560e04`, 2026-11-20).** The shared field, storm-cloud response and ordered volumes are built
and offline-verified. The isolated ridge benchmark met the 2.2 ms recovery target. Natural-storm visual acceptance and
feature-specific timings remain open. The original baseline was `0.5.3-dev.22` (`1de3b1e`), which drew opaque weather
cells for diagnosis. [Session 128](../sessions/SESSION_128.md) records the implementation, and
[Session 129](../sessions/SESSION_129.md) records the dry-weather and shadow optimizations and ridge benchmark.

| Work | Landed | Remaining evidence |
|---|---|---|
| Shared weather field | Terrain-aware 50-block cells, local vanilla comparison, type and intensity, bounded publication | Compare clear, edge, valley and ridge points in game with client-only and assisted climate. Decide on 25-block edge refinement from measured mismatches. |
| Storm cloud response | Shared field sampled at the drifted cloud position. Separate coverage, thickness and darkening controls. Shared sun-ray shadow map for terrain and water. | Compare clear through heavy settings with falling precipitation off. Check the shadow source, edge softness and cloud appearance at low sun and in wind. |
| Ordered volume | Distinct rain, snow and hail. Depth-tested ordering, half-resolution wet tracing and edge retracing. Culled cloud-only path when no falling weather is in range. Player-relative vanilla handoff and Farseer mask. | Fly one natural storm route from outside to inside and turn. Check distinct layers, streaks and storm edges, restart/rejoin and another GPU. |
| Performance | `.dlframe` and the dev.42 isolated ridge benchmark. The late enabled capture was 5.28 ms versus the original dev.41 capture's 8.64 ms. | Capture shadows off/on with Far Clouds enabled after terrain settles. Pair rain off/on at the same dry, storm-edge and inside-storm views. Check sustained hitch impact before revisiting defaults. |

## Outcome

A storm should occupy the part of the world where the game says it is raining. From outside,
heavier rain should visibly descend from a readable cloud base and obscure more of the land.
Inside, the player should see rain moving downward at multiple distances. Flying in or turning
should reveal the same storm from a new angle. Light rain and heavy rain should look distinct in
both the cloud and the falling rain, with cloud brightness, rain visibility, and ground shadows
independently testable.

Extend the game's existing clouds and keep the game's immediate rain particles. Retain the
opaque columns as a named diagnostic. This plan covers weather sampling, storm-cloud appearance,
and rain rendering. Changes to terrain ownership, world generation, distant haze, and weather
simulation are outside its scope. Use the existing climate assistance protocol for the first pass.

## Original baseline and evidence

- The original `FarRainTable` ran every three seconds, sampled 50-block cell centres at sea level, and marked
  any positive amount as wet. It estimated snow at sea level plus 30. The game samples at the
  player's location and elevation, resolves rain/snow/hail from its weather state and
  temperature, and spawns droplets when the rain amount exceeds `0.02`. Its particles occupy
  an area around the player. The opaque diagnostic overlays those particles.
- In a synthetic 240,000-position probe using the engine's precipitation calculation, changing
  the cutoff reduced disagreement from 5.78% to 5.10%. Using local terrain elevation reduced it to
  2.00%, and 25-block cells reduced it to 1.04%. The probe used three seeds, two dates, synthetic
  climate and ground heights, and pointwise eligibility as the reference. These figures establish
  which variables matter in that fixture. Live agreement on the owner's save is a separate gate.
- The original `RainClouds` read each cloud tile's rain overlay and reached its full added
  thickness, opacity, and darkening at a precipitation amount of `0.15`. In the same probe,
  88.1% of eligible samples reached that target. Cloud tiles also drift with the game's wind
  offset while the diagnostic draws a separate world grid.
- The earlier rain march washed out small density changes along long views through a storm.
  Dev.21 gave the first visible rain encounter control over the pattern applied to the entire
  ray. The owner saw wedges and sheets while turning. A flat, windless, outside-only rig
  exercised neither failure mode.

## 1. Establish the shared weather field

1. **Add the comparison first.** Expand `.dlclouds here` to report the live vanilla particle
   input, including amount, resolved type, sample elevation, and whether it passes the droplet
   cutoff. Report local particle settings separately. Alongside it, read the same published cell
   the GPU draws and report its amount, type, sample position and height, climate and height
   sources, and age. Instrument rain and cloud costs independently. Use the comparison to record
   a clear point, a storm-edge crossing, and a valley and ridge in a natural storm.
2. **Evaluate the game rule once per sample.** Keep the amount in the game's 0–1 range and
   resolve eligibility before GPU quantization. Amount above `0.02` is eligible for the resolved rain, snow or hail type.
   Keep cloudiness and precipitation amount as separate values. Use held map-region climate and
   known weather state where available. Reuse validated server climate and the client's climate
   cache for distant samples. Resolve explicit rain, snow, or hail where the game provides it.
   Use temperature for Auto, with the game's threshold where available. Record when an amount,
   elevation, or precipitation type is estimated. Unknown data is distinct from a verified dry
   sample. Use local particle settings only to explain what vanilla draws around the player.
3. **Sample at the relevant elevation.** Use the current player's actual elevation for the
   exact local comparison. For the ground rain map, use the game ground height in loaded areas
   and a cached representative ground height farther out. Keep an explicit fallback for missing
   height. Establish which height source reflects the terrain surface before reusing a shadow
   height field, since its canopy peaks and averaged heights serve a different purpose. Keep map
   and chunk lookups on their owning thread and hand the worker immutable inputs.
4. **Publish one coherent field.** Make an immutable snapshot for the cloud thread, rain renderer,
   and commands. Carry world identity, field generation, origin and spacing, calendar sample time,
   and upstream revisions that matter. Capture or validate overrides and time offsets across a
   build; reject obsolete results on world change, teleport, or a materially changed footprint.
   Use separate writable and published buffers so commands cannot read a table mid-update. Tie
   the uploaded data and placement to the same revision. Keep the field anchored to world
   coordinates and update on elapsed time, material weather changes, and movement as needed.
5. **Refine where it buys accuracy.** Start with 50-block coarse cells, then test 25-block samples
   near the player and across wet/dry transitions. Use the probe and live comparisons to justify
   the area and cadence. At maximum reach, uniform 25-block sampling would increase the grid
   from 40,000 to 160,000 cells. Validate seams between resolutions. The column diagnostic should
   continue to show raw boundaries, with an optional intensity visualization or unknown-data view.

**Gate:** Repeat the offline spatial comparison and record false wet and false dry separately.
Verify the exact local diagnostic agrees with the game's inputs and that the displayed cell
matches the uploaded snapshot. Include fixed light and heavy precipitation, a natural moving
front, snow or hail where available, world transitions, and both client-only and assisted climate.
Record disagreement near cell edges and where data is estimated. Use this as the first playable
development checkpoint.

## 2. Tie the cloud response to the field

1. In the cloud tile pass, sample the shared field at the projected world position of the tile
   using the cloud pass's grid placement and wind offset. Associate the inputs with the cloud
   state that will actually be published. Keep the game's base cloud patterns and easing. Use the
   storm field for the extra coverage needed above rain, including in far regions whose weather
   patterns are approximated. Check attachment as the cloud tiles drift or the grid recentres.
2. Replace the `0.15` saturation with separately tunable, monotonic responses for the extra
   cloud coverage and thickness. Light rain gets a readable source cloud; heavy rain can build
   more cloud mass. Keep the additional darkening independently capped and tunable. Reuse the
   game's lighting and preserve the existing cloud shadow path, then distinguish the visual
   effect of cloud shade on the land from rain obscuring the view through the air.
3. Expose tuning through the existing Developer controls. Keep weather accuracy independent of
   appearance settings. Exercise coverage, thickness, and darkening in isolation before setting
   their defaults.

**Gate:** With falling rain disabled, compare the same scene at clear, light, moderate, and
heavy precipitation. Cover and thickness should have room to increase past `0.15`, and the
cloud underside should stay readable. Repeat at dusk and with wind. Use the diagnostic map
to confirm coverage still follows the same wet footprint and the existing cloud shadows follow
the clouds. Check cloud update work and frame times against the first checkpoint.

## 3. Render the full volume of rain

1. **Build a world-space medium.** Sample the shared amount and an independent, world-anchored
   pattern of heavier and lighter pockets inside its wet area. Use the rendered cloud base
   to bound the top and terrain or liquid depth to stop the view of the rain. Use wind to
   lean and move the falling detail without moving the storm's weather footprint. Let rain
   density increase with precipitation and accumulate through the part of the storm the ray
   crosses. Leave lighter passages even in deep views. Keep the cloud base readable through
   geometry and contrast. The first wet encounter may bound the search, but never supplies the
   pattern for the rest of the ray.
2. **Use detail that fits the viewing distance.** Retain the game's close droplets. Add visible,
   moving streaks at different depths where the screen can resolve them. At long range,
   represent subpixel rain by accumulated attenuation with larger storm structure. Use a
   measured transition near the vanilla particles. Check entry into the volume, flight above
   it, camera turns in wind, steep terrain, and multiple wet pockets at different distances.
3. **Prove composition before tuning colour.** Test a foreground cloud between the camera and
   rain, a nearer pocket of rain in front of a cloud, and two rain pockets with a cloud between
   them. Evaluate using the game's depth-binned transparency pass first. Its existing cloud
   renderer also curves view rays, so verify projected cloud attachment in the live game.
   If the transparency hooks are incompatible with a supported game build, evaluate explicit
   cloud transmittance along the rain path as a separate fallback design, and repeat those
   ordering tests. Terrain and water depth must stop rain behind them. The gameplay effect
   must preserve visible nearby vanilla precipitation.
4. **Bound the work before increasing detail.** Skip dry areas and rays that cannot cross rain.
   Use a limited number of samples in wet intervals, and finish once the view is sufficiently
   obscured. Measure whether reduced resolution with depth-aware reconstruction preserves cloud
   bases, rainfall edges, and moving streaks. Keep the sample pattern independent of screen
   coordinates. Set a frame cost budget from baseline measurements before choosing defaults.

**Gate:** The shader harness must exercise a variable cloud base, wind, near and far viewpoints,
occluding terrain and clouds, and a camera inside a wide storm. At fixed path length, heavier
rain must obscure more of the background. At fixed intensity, longer wet paths must obscure
more than shorter ones. In game, compare clear, light, moderate, and heavy scenes, then fly one
continuous route from clear air through a natural front and turn inside it. Look for grounded
depth and downward motion, a readable underside, clear land beside the storm, and a clean
transition to vanilla particles. Use paired rain-off/on frame-time runs with a dry view, a
heavy storm in view, and a view from inside it. Test supported shader paths and restart and
world-rejoin behavior before proposing defaults.

## Delivery and references

- First playable checkpoint: shared weather and diagnostic comparison. Second: cloud response
  and attachment. Third: volumetric rendering and depth ordering. Keep each independently
  reviewable so visual feedback can identify the responsible stage.
- Use the offline check tier and direct shader harness for each affected stage. Profile on the
  same route and graphics settings. Owner playtesting is the acceptance evidence for appearance.
- Uniform test weather is useful for comparing intensity curves. Restore automatic precipitation
  before measuring a natural front, since the game's precipitation override persists with the save.
- Current implementation anchors: [rain table](../../VintageHorizons/src/Render/FarRainTable.cs),
  [far cloud fill](../../VintageHorizons/src/Render/FarCloudFill.cs),
  [rain cloud response](../../VintageHorizons/src/Render/RainClouds.cs),
  [ordered volume](../../VintageHorizons/src/Render/LodTerrainRenderer.PrecipitationVolume.cs),
  [diagnostic columns and sampling](../../VintageHorizons/src/Render/LodTerrainRenderer.RainShafts.cs), and
  [shader harness](../../scripts/rain-curtain-check.py).
- Prior decisions and evidence appear in [architecture decisions 82–86 and 90–93](../ARCHITECTURE.md),
  [gotchas G346–G365](../GOTCHAS.md), and [sessions 126–129](../sessions/INDEX.md).
