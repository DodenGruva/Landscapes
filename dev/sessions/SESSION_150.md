# Session 150 — Frozen vanilla shadow maps in rain/fog and frost across birch, fruit trees, and plants

**Date:** `2026-12-05` to `2026-12-06`
**Branch/commit:** `main` (`fad35d9` dev.44, `5eefa16` dev.45)
**Mod version:** `0.5.4-dev.45`
**Assist protocol / blob / schema:** `1 / 5 / 6`

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Two visual issues came from the owner's in-game recordings and screenshots, plus a follow-up question on Session 146's `0.5.4-dev.28` top-face culling regression:

1. **Shadows sliding across flat vanilla ground with the camera in rain** (two replay clips from `2026-12-03`). Decompiling `SystemRenderShadowMap` and `ClientMain` established that once local rain, fog, or dusk drives `DropShadowIntensity <= 0.01`, Vintage Story stops rendering and clearing `shadowMapFar` and `shadowMapNear`, leaving their camera-relative depth textures frozen at an older position. Stock shaders hide the frozen texture by multiplying by `shadowIntensity` (`0.0`), but our steady-weather lighting patch (`0.5.3-dev.61`, decision 100) substituted weather-free `vhSeamShadowIntensity` onto those frozen lookups, making old shadows slide with the camera while stale vanilla coverage kept our live 3D LOD shadow map deferring to them.
2. **What exposed the feet-based top-face culling check in `0.5.4-dev.28` (Session 146, G436).** Byte-for-byte comparison of the `dev.26`–`dev.29` commits and shipped zips established that no code change altered ordinary terrain top-face encoding, clustering, `vhRecordOrigin.y`, `bandSinkBlocks`, or `vhFace == 1u && vhPlaneY >= 0.0` (which dated back to `0.5.3-dev.56`). `dev.28` only widened the symptom slightly on sub-blocks (boulders and half-top palisades sitting inside the `(feet + 0.0625, eye)` band and exposing underlying soil tops); for plain grassy terraces the culling window was a ~1.6-block vertical slice requiring that exact boundary chunk to be cache-owned at the moment of viewing, which `dev.28`'s AMD slowdown and active chunk import made much more likely to hit.
3. **Frost missing on fruit trees/plants and yellow-green blotches on frosted birch canopies** (owner screenshots `2026-12-05_23-45-15` through `23-46-33` on Jan 1, paired cached vs vanilla, including `.dlprepass noiselut off` ruling out `vhNoiseLut3d`). Direct pixel inspection of `birchtint.png` (col 3) showed rows 4 (`raw=(83,51,2)`) and 9 (`raw=(78,46,0)`) have zero or near-zero blue; multiplying `albedo = vhBaseRgb * tint` first zeroed blue, and the subsequent `albedo *= frostedTint / max(tint, vec3(0.02))` ratio could never recover zero blue while also scaling untinted `vhCob` overlays up to 50x. Separately, `BlockWithColorMaps`/`ColorMapCarrier` dropped `Frostable` and `BlockMaterial == Leaves` flags (breaking olive, orange, other fruit crowns, and small ferns), and unmapped frostable blocks (crops, dead crops, fruit wood/twigs/deciduous blossoms, bamboo, mushrooms, wild bamboo shoots, croton, rafflesia) received `SlotNone` instead of vanilla's `!mapped` luminance frost.

Both `0.5.4-dev.44` and `0.5.4-dev.45` were designed and code-reviewed with Claude Opus 5.5 and ChatGPT Sol 6.2 to unanimous `[APPROVE]`.

## Work narrative

### 1. Skip frozen vanilla shadow maps during rain, fog, or dusk (`0.5.4-dev.44`)

- Added two lightweight completion witnesses (`ShadowFarDone` / `ShadowNearDone`, stage order `1.1`) and `VanillaShadowLiveCascades` (`0`, `1`, or `2`) in `LodTerrainRenderer.VanillaShadows.cs` so the renderer knows on every frame how many vanilla shadow cascades actually completed.
- Updated `VanillaShadowShaderPatcher.cs` inside `getBrightnessFromShadowMap()` to branch on `vhVanillaShadowCascades` *before* the 9–18 shadow-map texture reads: stale frames skip stale lookups, zero the map intensity terms and `vhVanillaCov`, and lift `vhVanillaCastReach` so our live 3D LOD shadow map, Horizon Mountain Shadow Map, and fine fallback take over cleanly while daylight boost, normal floor, and water specular stay weather-free.
- Hardened `BindVanillaWorldShadows` to clear its enable and cascade uniforms before writing samplers and to restore `ActiveTexture` in `finally`, so a bind exception fails open to stock lighting.
- Expanded `TerrainShadowChecks.cs` and `scripts/vanilla-shadow-check.py` with poisoned stale-map fixtures across Shadow Quality 0, 1, and 2. Verified `34,018` fast-check assertions (`0` failures) and `23` patched shaders + `73` GPU shadow fixtures on both `1.22.0` and `1.22.7`, Release build `0` warnings.

### 2. Pre-multiply mapped frost and unmapped frost for fruit trees and plants (`0.5.4-dev.45`)

- **Mapped frost before albedo multiplication (`lodsurfacecolor.fsh`, `lodterrainbody.fsh`):** Frost now blends a local `vec3 vhSurfaceTint = tint;` toward white (`mix(vhSurfaceTint, vec3(1.0), clamp(vhFrostBlend, 0.0, 1.0))`) before multiplying by `vhBaseRgb` / `vertexColor.rgb`, and removes the `albedo *= frostedTint / max(tint, vec3(0.02))` division. By the share identity `s + (1 - s) * mix(B, 1, f) == mix(s + (1 - s) * B, 1, f)`, untinted shares stay exact while zero-blue seasonal rows (birch Jan 1 rows 4 & 9, autumn maple/oak/birch/larch) lift cleanly to neutral silver-white and `vhCob` petals/cobs stay untouched. Guarded by `#ifndef VH_WATER_SURFACE` and `!translucent && band != 1 && band != 3` so water and snow stay exempt.
- **Reserved `SlotFrostableUnmapped = 1` (`FirstDynamicSlot = 2`) and unified unmapped frost (`LodTintRegistry.cs`, `lodvertexinputs.vsh`, `lodfragmentinputs.fsh`, `lodvertexsurface.vsh`, `lodsurfacecolor.fsh`, `lodterrainbody.fsh`, `LodTerrainRenderer.cs`):**
  - Slot 1 is seeded at construction with white fallback, `NoPage`, and flags `FlagFrostable | FlagUnmappedFrost` (`6`) before `MirrorRow`, preserved through `AssignPages`, `BuildSlotTable`, `InvalidateReadiness`, and `SectionTintsReady`, and skipped by `RefreshUnit` / `seasonalRefreshSlot = FirstDynamicSlot`.
  - Unpacked terrain encodes `vec2 frostAtVertex = vec2(frostAlpha, unmappedFrost ? -frostBlend : frostBlend)` (zero extra varying slots; preserves linear `alpha * w` interpolation for mapped frost while carrying `frostAlpha` separately for unmapped frost). Both packed and unpacked execute the same vanilla luminance frost formula (`vhLuma = (albedo.r + albedo.g + albedo.b) / 3.0; vhFrostColor = min(vec3(vhLuma + vhFrostAlpha * 0.2), vec3(1.0)); albedo = mix(albedo, vhFrostColor, clamp(vhFrostBlend, 0.0, 1.0));`).
  - Excluded full-colour mapless plants (`BlockSapling`, `BlockDeadCrop`, `flower-croton-*`, `flower-rafflesia-*`) alongside `BlockCrop` and `BlockMushroom` from `TakesPlantFallback` so they route to `SlotFrostableUnmapped` instead of inheriting `PlantTintFallback`.
- **Source-owned material identity, fruit trees, snow baking, and read-only `.dltint` (`VintageHorizonsModSystem.cs`, `LodFruitTrees.cs`, `LodMesher.cs`, `LodTintRegistry.cs`):**
  - Widened `slotByMaps` to include `isLeaves` (`season != null && block.BlockMaterial == EnumBlockMaterial.Leaves`), `blocksByColorMaps` to `(Climate, Season, Frostable, IsLeaves)`, and `fruitLooks` to `(BlockId, Key)`.
  - Threaded `(frostable, isLeaves)` into `BlockWithColorMaps`, `ColorMapCarrier`, and `FallbackTintBlock` for both `ReadFruitLook` (olive, orange, apple, etc.) and `ReadModelPartColor` (small ferns, flowers, saplings, cattails).
  - Routed fruit tree wood (`TintSlotOf`, `ReadFruitWoodLook`), twigs (`FruitTwigLook`), and deciduous flowering crowns (`ReadFruitLook`) through `tints.UnmappedSlotFor(...)`.
  - Extracted shared `LodFruitTrees.VariantOf(BlockEntity?)`, `ResolveFruitBark(..., loadAtlas)`, and `ComposeFruitFoliageLook(...)` so `.dltint` reports aimed and named fruit wood and foliage accurately on a cold cache without mutating `SlotCount`, `fruitLooks`, `fruitWoodLooks`, or `blockTextures`.
  - `LodMesher.AddVert` clears baked expanded snow alpha to `LodTintRegistry.SlotNone`.
- **64-slot saturation ceiling deferred:** Both Opus and Sol advised deferring a soft 48-slot share ceiling until real in-game slot occupancy is measured on `dev.45`.
- **Verification:** `34,062` C# fast-check assertions (`0` failures on `1.22.0` and `1.22.7`); new `scripts/frost-shader-check.py` compiling and linking all `15` `lodterrain*` + `lodwater*` OpenGL programs and verifying `14` GPU pixel fixtures (including birch rows 4 & 9, `vhCob`, Slot 1 full & partial cold, packed flag-byte decoding, unpacked triangle interpolation midpoint `0.2000`, and `VH_WATER_SURFACE` guard) on both `1.22.0` and `1.22.7`; `scripts/twig-shader-check.py` (`1,792` cases) passing on both; Release build on `1.22.7` `0` warnings.
- **Owner in-game confirmation (2026-12-06):** *"It all looked good! Let's update docs and commit."*

---

## Delivered

- **`0.5.4-dev.44` (`fad35d9`, 2026-12-05):** Frozen vanilla shadow-map fix during rain/fog/dusk (`LodTerrainRenderer.VanillaShadows.cs`, `VanillaShadowShaderPatcher.cs`, `TerrainShadowChecks.cs`, `scripts/vanilla-shadow-check.py`). Artifact: `dist/dodenslandscapes_0.5.4-dev.44.zip` (`94` entries, `1,230,715` bytes, SHA-256 `8febe84b70d40461efe3d5befaf0a826e503d8b6512c4571bed36c1261caacd3`), copy-installed to both local Mods profiles.
- **`0.5.4-dev.45` (`5eefa16`, 2026-12-06):** Pre-multiply mapped frost fix for birch/deciduous canopies, reserved `SlotFrostableUnmapped = 1` with unified packed/unpacked vanilla luminance frost for crops/fruit wood/twigs/deciduous blossoms/full-colour plants, source-owned `Frostable` + `Leaves` identity across map carriers and tint slots, read-only `.dltint` fruit lookups, expanded baked-snow slot clear, and `scripts/frost-shader-check.py`. Artifact: `dist/dodenslandscapes_0.5.4-dev.45.zip` (`94` entries, `1,232,903` bytes, SHA-256 `16ee49fcf151aa92c7fc12bc8325554c49c2ff9dfab46c405a81007a4e6e51ef`), copy-installed to both local Mods profiles; owner-verified visually.
- **Documentation:** Session 150 record, index, changelog, gotchas G456–G459, settled decisions 146–148, TODO, and regenerated STATUS.

## Decisions

- **Hard handoff on stale vanilla shadow cascades (`0.5.4-dev.44`, decision 146):** Track live cascade completion (`0`, `1`, or `2`) via `ShadowFarDone` / `ShadowNearDone` witnesses and skip stale vanilla shadow-map lookups completely rather than fading them or disabling weather-free daylighting. Rejected: a mid-fade blend produced a brightness pulse at the rain cutoff; disabling steady-weather lighting altogether would bring back Session 132's overcast dim seam.
- **Frost the colour-map tint before albedo multiplication (`0.5.4-dev.45`, decision 147):** Eliminates division by `max(tint, 0.02)` (fixing zero-blue seasonal rows and `vhCob` blow-out) while keeping untinted shares exact.
- **Reserve static Slot 1 (`SlotFrostableUnmapped`) for mapless frostable blocks (`0.5.4-dev.45`, decision 147):** Costs zero dynamic refresh work, never stalls meshing, and carries `(rawAlpha, signed alpha * w)` on unpacked terrain so mapped frost keeps linear interpolation and packed/unpacked share one unmapped luminance frost formula.
- **Defer 64-slot soft ceiling until measured (`0.5.4-dev.45`):** Both reviewers rejected a premature 48-slot share ceiling because it would degrade exact untinted shares in discovery order while slots 48..63 remain unused. Revisit if play logs show occupancy reaching ~56+.

## Traps

- **G456 — Frozen vanilla shadow maps when `DropShadowIntensity <= 0.01`:** Under heavy rain, fog, or dusk, Vintage Story stops rendering and clearing `shadowMapFar`/`shadowMapNear`, leaving old camera-relative shadows frozen in VRAM; steady-weather lighting that substitutes a nonzero intensity onto vanilla's shadow lookups makes those old shadows slide with the camera. Gate vanilla shadow sampling on per-frame cascade-completion witnesses.
- **G457 — Post-multiply frost ratio `frostedTint / max(tint, 0.02)` cannot recover zero tint channels and blows up `vhCob`:** Once `albedo = base * tint` zeros a channel (birch Jan 1 rows 4 & 9, many autumn deciduous rows), dividing by `max(tint, 0.02)` leaves that channel zero or severely attenuated (yellow-green blotches) while multiplying untinted `vhCob` petals/cobs up to 50x. Frost a local copy of `tint` before multiplying into `albedo`, and never mutate `in vec3 tint` on unpacked fragment shaders.
- **G458 — Synthetic map carriers and tint slots must carry both `Frostable` and `Leaves`:** Caching `BlockWithColorMaps` by `(climate, season)` alone or keying `LodTintRegistry` without `isLeaves` lets whichever block registered first dictate frostability and seasonal noise scale for fruit trees and model-part plants (leaving olive and small ferns unfrostable and giving orange fruit trees ground-scale noise).
- **G459 — `TakesPlantFallback` overrides full-colour mapless plants before unmapped frost:** Mapless `Plant` blocks with full-colour art (wild bamboo shoots `BlockSapling`, `flower-croton-*`, `flower-rafflesia-*`, `BlockDeadCrop`) fell into `PlantTintFallback` and took mapped plant-green instead of keeping their own colours plus `SlotFrostableUnmapped`.

## Flagged and unverified

- **Judgement calls / deferred items:**
  - **64-slot tint table occupancy:** Measure real occupancy from a `dev.45` play log after visiting fruit trees in every state; revisit a share-approximation ceiling only if occupancy reaches ~56+.
  - **Static wild vines (`wildvine-static`):** Still borrow `PlantTintFallback` at level 0 (Sol, Round 3 Low deferral); cleaner future fix is distinguishing confirmed mapless models from unresolved shapes in the shape cache rather than adding another code-prefix rule.
  - **Evergreen blossom and ripe-fruit untinted shares under frost:** Remain unfrosted in mixed crowns (sub-pixel at cached distance; deferred by agreement).
- **Evidence boundaries:**
  - `0.5.4-dev.45` visual frost fixes (birch/deciduous canopies, fruit trees, plants): **human-tested** ("It all looked good!").
  - `0.5.4-dev.44` rain/fog/dusk shadow handoff: **built** and **harness-tested** (`34,018` C# assertions, `23` shaders + `73` OpenGL fixtures on `1.22.0` and `1.22.7`); included in `dev.45`, but specifically confirm in heavy rain/thick fog moving over flat vanilla ground when next encountered.
  - NVIDIA RTX 3060 Ti visual check for `dev.44`–`dev.45` remains unrun.
