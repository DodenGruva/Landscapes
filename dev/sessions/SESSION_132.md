# Session 132 — Forest Z-prepass, bare-earth Horizon Mountain Shadow Map, and weather-free seam lighting

**Date:** `2026-11-21`
**Branch/commit:** `main`, dev.56 `fa236c6`, dev.57 `f0b3548`, dev.58 `5fdae47`, dev.59 `0265ce9`, dev.60 `b40a5b8`, dev.61 `374cbde`
**Mod version:** `0.5.3-dev.61`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and investigation

Owner play-testing on dev.55 in a dense forest (two `.dlframe 10 gpu` captures and `.dlhitch`) showed no overall FPS gain yet (~140 FPS vs ~250 FPS in non-forest scenes) because packed opaque LOD foliage overdraw still ran full lighting, climate tinting, and shadow sampling on occluded leaf layers. Over six focused checkpoints (`dev.56`–`dev.61`), the session recovered forest GPU throughput, eliminated coarse-shadow phase and camera-rotation artifacts, replaced the per-pixel coarse raymarch with a pre-baked 1-tap `1024x1024` bare-earth peak Horizon Mountain Shadow Map, and finished unifying weather lighting across vanilla and cached LOD terrain so stepping into localized vanilla rain no longer darkens sunlit valleys or washes out mountain shadows.

## Work narrative

### 1. Packed opaque Z-prepass and forest foliage optimization (dev.56–dev.57)

- **Z-prepass (`dev.56`):** Added a depth-only prepass (`lodterrainpackeddepth.vsh/.fsh`) ahead of the packed opaque color pass so occluded stacked forest foliage layers reject in Early-Z before fragment shading. Owner forest FPS jumped from ~140 to ~175 FPS ("Things look good and there was a significant performance gain").
- **Post-Early-Z climate/tint and outer-L0 foliage thinning (`dev.57`):** Moved climate/tint work behind Early-Z and thinned redundant outer-L0 foliage passes. Owner verdict on performance: **"Performance seems really good. Like really really good. Well done."** — while reporting strange shadow ribbons turning and rotating with the camera in his clips.

### 2. Fixed coarse step rungs and removing camera-rotating shadow cutoffs (dev.58)

Owner clips on dev.57 revealed concentric curved shadow ribbons and a camera-rotating shadow cutoff. Two causes were traced in `lodsurfacefinish.fsh` and `VanillaShadowShaderPatcher.cs` (G375):
- `vhAlong = max(12.0, 400.0 - vhBoxDist)` shifted the coarse raymarch step phases continuously with camera distance `vhBoxDist`, carving concentric rings across sloped terrain.
- Gating the 3D-map coarse path with `vhVanillaShadowMatrix` clipped outer mountain shadows against the camera-aligned vanilla shadow frustum, rotating the cutoff as the camera turned.

Dev.58 replaced the drifting start distance with a fixed 12-step geometric ladder (`12..715` blocks, `1.45^k`) skipping inner zero-weight rungs via `ceil(log2(...))`, and aligned `VanillaShadowShaderPatcher.cs` to the same world-anchored `400..480`m `vhCoarseWeight` fade without the camera-rotating matrix gate. Owner verdict: **"This looks good. Shadows no longer turn and rotate with the camera."**

### 3. Pre-baked 1-tap Horizon Mountain Shadow Map and near-vanilla 3D depth-skip (dev.59)

Two further owner clips on dev.58 exposed two distant-mountain shadow failures:
1. Backing away past the 12-step ladder's ~715-block reach caused a huge mountain shadow to disappear off the valley floor.
2. Descending toward the ground inside a mountain shadow caused it to vanish at ground level because vanilla's own shadow map covered the receiver (`vhVanillaCov == 1`), suppressing the 3D LOD shadow map even though the mountain peak (`80..480`m away) stood beyond vanilla's shadow reach (G376).

Dev.59 introduced:
- **Horizon Mountain Shadow Map (`lodhorizonshadow.vsh/.fsh`, `LodTerrainRenderer.HorizonShadowMap.cs`):** Pre-baked `R16` horizon ceiling texture (`LodTerrainSamplerLayout.HorizonShadowMap = 26`, vanilla unit `15`), sweeping out to `2,560` blocks and replacing the per-pixel multi-step coarse raymarch in both cached LOD terrain and patched vanilla world shaders with a single bilinear lookup (0 ms on steady frames; fixed 12-step ladder retained as fail-open fallback).
- **Near-vanilla 3D depth-skip (`VanillaShadowShaderPatcher.cs`):** Replaced the `1 - vhVanillaCov` gate on `vhLodShadowMap` with a light-space depth offset `vhSkipZ = mix(0.0012, max(0.0012, vhVanillaCastReach / 1536.0), vhVanillaCov)` so nearby `<80`m vanilla shadows keep vanilla's crisp voxel edges while `80..480`m mountains cast cleanly all the way down to the player's feet.

Owner verdict: **"Much better. Still some minor hiccups with shadows changing, but it seems like there's some shadow handoff between systems happening that looks a bit weird."**

### 4. Bare-earth `1024x1024` peak Horizon Map for seamless mountain shadow handoffs (dev.60)

Owner clips on dev.59 (`275–330` FPS) confirmed the mountain shadow held steady down to the grass at the player's feet, but snapped ~100–120 blocks shorter and rounded into a blunt lump the moment sharp snowy twin peaks crossed the 3D shadow map's `608`-block capture radius. Three smoothing losses in `vhShadowHeights` / `lodhorizonshadow` chopped ~35–45 vertical blocks (~90–105 horizontal blocks at ~25 deg sun) off narrow alpine spires (G377): `8x8` mean averaging in `LodShadowHeightField.Coarse`, `16x16` bilinear averaging at `512x512`, and a `+7.5`-block soft ramp.

Dev.60 fixed all three with zero steady-frame GPU cost:
- **Pure bare-earth peak heights (`LodBlockPolicy.IsNonTerrainShadow`, `SectionSnapshot.IsNonTerrainShadow`, `LodMesher`, `LodShadowHeightField.Coarse`):** Excludes leaves, plants, bushes, snow layers, fruit branches, and naturally grown tree trunks (via Vintage Story's `treeFellingGroupCode` attribute plus code-prefix fallbacks) across levels `0–3` and stores the **`8x8` maximum solid terrain elevation** (`Highest: true`). Trees and bushes stay strictly in vanilla + the near 3D shadow map (0% distant canopy inflation), while razor-sharp alpine peaks keep 100% of their true height.
- **Peak-preserving `1024x1024` Horizon Map (`lodhorizonshadow.fsh`, `LodTerrainRenderer.HorizonShadowMap.cs`):** Matched the baked texture to `1024x1024` (`8`-block cells, 1-to-1 with `vhShadowHeights`) using exact `texelFetch` reads (`8`-block 1-texel steps to `1,024`m, `16`-block steps to `2,560`m, `+4`-block half-cell sun bias) and tightened the receiver ramp to `(vhHorizonCeil - (yLevel + 1.0)) / 4.0`. Live GPU benchmark on RX 9070 XT measured `0.205 ms/build` (0 ms on steady frames) with exact twin-peak readback (`140.2m` / `86.6m` sunlit gap / `125.2m`).
- **World-space-invariant sweep:** Removed the moving `400–420`m camera cutout around `lodShadowCenter` (`t` starts at `48` blocks when 3D shadows are active, filtering small nearby hills while keeping distant mountains identical at every camera distance and cutting rare rebuilds ~5x).

Owner verdict: **"Excellent! Much better."**

### 5. Weather-free vanilla/LOD seam lighting and steady shadow intensity under cloud shadows (dev.61)

An owner clip on dev.60 (`220–260` FPS) showed crisp, snap-free mountain shadows in clear air, but flying into a localized vanilla rain patch darkened the entire surrounding sunlit valley and washed out the mountain shadow across `0..viewDistance + 512` blocks (`~0..800`m). Dev.19 had stripped local weather only from distant LOD terrain beyond the seam blend, and dev.52 matched `SeamTerrainShadow` to vanilla's rain-collapsed `DropShadowIntensity` (G378).

Dev.61 unifies weather lighting across all seven patched vanilla world shaders and cached LOD terrain whenever per-pixel cloud shadows are active:
- **`LodSteadyFogColour.WeatherFreeAmbient`:** Strips only Vintage Story's global `"weather"` sky-darkening modifier from `ambientColor` in `applyLight()` and at the LOD seam (preserving `"blackfogincaves"`, `"lightningambient"`, `"desertstorm"`, `"night"`, `"sunglow"`, and underwater tint), smoothly blended across sunrise/sunset (`sun.Y` 0..0.05, `DayLightStrength` 0.15..0.25) so dusk/dawn transitions never pop.
- **Steady sun/moon `shadowIntensity` + per-pixel cloud fade on vanilla shadows:** Replaces rain-collapsed `DropShadowIntensity` in `fogandlight.fsh` (`totalFar`, `totalNear`, `lightDayBoost`), normal floors, water specular, and `SeamTerrainShadow` with `SteadyShadowIntensity`, sets `effectiveLocalWeatherDim = localWeatherDim * (1 - blend)` so full per-pixel `FarCloudShadows.Depth` darkens only ground actually beneath clouds, and fades vanilla's own shadow darkness `(1 - b)` by `(1 - vhSunCloudBlocked)` under clouds.
- Fails back cleanly to vanilla's local weather dimming when Far Clouds or unified vanilla shadows are off.

---

## Delivered

- Six local source checkpoints (`fa236c6`, `f0b3548`, `5fdae47`, `0265ce9`, `b40a5b8`, `374cbde`), each built in Release on 1.22.7 with 0 warnings / 0 errors, harness-tested on both 1.22.0 and 1.22.7 (`28,340` assertions, `0` failures at dev.61; all `16` real patched vanilla world shaders + `18` OpenGL pixel fixtures passing in `scripts/vanilla-shadow-check.py` on both installs; all `9` LOD shaders compiled and linked cleanly), packaged, and copy-installed to both local Mods folders:
  - `0.5.3-dev.56` (`fa236c6`): SHA-256 `BBF8437BC0A7FE4085EF988979C835F618DB9FBE3AE03DFFA47EA3BF2720FD03` (owner-played: forest ~140 -> ~175 FPS).
  - `0.5.3-dev.57` (`f0b3548`): SHA-256 `A99AF963F441B10DF8BF5308FA07C91B85953994CD37EBCD145D43B42820152B` (owner-played: strong forest FPS; exposed dev.58 shadow bug).
  - `0.5.3-dev.58` (`5fdae47`): SHA-256 `15FBF64D7D18357287B2A154332A7502F834C6B391AE144B7E57C95CA4F03B9B` (owner-played: fixed rotating shadows; exposed mountain reach/descent bugs).
  - `0.5.3-dev.59` (`0265ce9`): SHA-256 `750DCC3F330EF6E81FFF71D529FEDEA428CB3EA560D6DB0DB855022717AC3247` (owner-played: fixed reach & descent; exposed 608m peak handoff snap).
  - `0.5.3-dev.60` (`b40a5b8`): SHA-256 `4F421E2DE8EA52BA3B5FA23C13CA900928E2974CCC5FB4518C0B530DEB4239D4` (owner-played: "Excellent! Much better."; exposed vanilla rain darkening/washout).
  - `0.5.3-dev.61` (`374cbde`): SHA-256 `3AA6418AB877D1EBB8C923B90EFD9DFDA50AFE5F9AF51606A259827BACCBF927` (built & harness-tested; unplayed).
- New source/shader files: `LodTerrainRenderer.HorizonShadowMap.cs`, `lodhorizonshadow.vsh`, `lodhorizonshadow.fsh`, `lodterrainpackeddepth.vsh`, `lodterrainpackeddepth.fsh`.
- Terrain sampler unit `26` (`vhHorizonShadowMap`) added to `LodTerrainSamplerLayout`; vanilla world shaders reserve dedicated high unit `15`.
- Protocol, blob, schema (`1 / 4 / 6`) and saved client config keys are unchanged.

## Decisions

- **Decision 98:** Use a depth-only Z-prepass (`lodterrainpackeddepth`) plus post-Early-Z climate/tint shading and outer-L0 foliage thinning on packed opaque LOD terrain to eliminate stacked forest leaf overdraw.
- **Decision 99:** Pre-bake distant mountain shadows into a world-space-invariant `1024x1024` `R16` Horizon Mountain Shadow Map (`lodhorizonshadow`, unit `26` / vanilla unit `15`) built from bare-earth `8x8` maximum terrain peaks (excluding foliage, plants, and naturally grown tree trunks via `treeFellingGroupCode`), and use light-space depth-skip (`vhSkipZ`) on near vanilla terrain so `80..480`m mountains cast cleanly to ground level without softening `<80`m vanilla shadows.
- **Decision 100:** When per-pixel cloud shadows are active inside patched vanilla world shaders, replace Vintage Story's global `"weather"` ambient darkening and rain-collapsed `DropShadowIntensity` across both vanilla and the LOD seam with `WeatherFreeAmbient` and `SteadyShadowIntensity`, fading vanilla shadows per pixel by `(1 - vhSunCloudBlocked)` and letting full per-pixel cloud depth darken only ground beneath clouds.

## Traps

- **G375:** Continuous camera-relative coarse raymarch step phases (`max(12.0, 400.0 - vhBoxDist)`) create concentric shadow ribbons, and gating the 3D-map path by `vhVanillaShadowMatrix` rotates shadow cutoffs with the camera.
- **G376:** Suppressing the 3D LOD shadow map by `1 - vhVanillaCov` erases distant (`80..480`m) mountain shadows when the player descends to the ground inside vanilla shadow coverage; depth-skip near casters instead.
- **G377:** `8x8` mean + `16x16` bilinear averaging shaves ~35–45 blocks off sharp alpine spires, causing a ~100-block shadow retreat when peaks leave the 608-block 3D shadow map; store bare-earth `8x8` maxima and sweep at `1024x1024` with `texelFetch`.
- **G378:** Leaving Vintage Story's global `"weather"` ambient modifier and rain-collapsed `DropShadowIntensity` active across `0..viewDistance + 512` blocks darkens sunlit valleys beside a rain shower and washes out mountain shadows.

## Flagged and unverified

- **Judgement calls awaiting human review:**
  - Verify `0.5.3-dev.61` in-game while flying into and out of a localized vanilla rain shower: neighboring sunlit valleys should stay bright, mountain/tree shadows should stay crisp outside the rain cloud, and ground directly under a thick rain cloud should darken cleanly without double-darkening or fake hard sun shadows.
  - Check sunrise/sunset transition smoothness (`steadyWeatherBlend`) and cave darkening (`blackfogincaves`) on dev.61.
- **Claims lacking full evidence:**
  - Occasional hitch spikes reported by the owner on dev.57 during dense-forest flight have not yet been captured with `.dlhitch` on dev.60–dev.61.
  - Portability of the Z-prepass, `1024x1024` Horizon Mountain Shadow Map, and patched vanilla weather/shadow shaders (units `10..15`) on an NVIDIA GPU remains unverified.
