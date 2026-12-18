# Session 165 — 0.5.5-dev.33–dev.35: Invisible vanilla-to-LOD seam (7/8 water + pre-discard derivatives), `.dlhitch` off by default, and condensed logs

**Date:** `2026-12-17..18`
**Branch/commit:** `main` / `e647fc4` (`dev.33`), `4a7c4ba` (`dev.34`), `2bb5ce9` (`dev.35`)
**Mod version:** `0.5.5-dev.35`
**Assist protocol / blob / schema:** `1 / 5 / 6`

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

The owner shared two annotated screenshots (a snow/grass hillside and a lake) tracing a crisp 1-pixel seam right along the vanilla-to-LOD chunk handoff: dark lines along land edges and bright opaque cyan lines along water edges.

### 1. First pass (`0.5.5-dev.33`) and raw `.dlwater capture` root-cause proof

With 3-AI design review (Antigravity, Claude Opus 5.5, ChatGPT Astra 6.3), `0.5.5-dev.33` addressed two verified discrepancies:
- **7/8 (`0.875`) exposed level-7 water/lava height:** Decompiled `ChunkTesselator.waterLevels[7] == 0.875f`, whereas cached LOD water meshed exposed `LiquidLevel == 7` tops at full `1.0` (`+1/8` block step). `LodBlockPolicy.LoweredWaterTable`, `LodWorker`, `LodMesher`, and `LodTerrainRenderer` now lower exposed level-7 water/lava top faces to `0.875` while keeping shorelines, wet slabs, stacked liquids, and terraced deep/shallow river steps sealed (`WetSlabChecks.cs`, +40 assertions).
- **Solid-terrain TAA seam hold (`.dltaa solidseam`, later removed in `dev.35`):** Temporarily held solid-face TAA jitter to zero across the vanilla handoff while keeping foliage sheets on `SeamReach`.

When the owner tested `0.5.5-dev.33` in-game, the 1-pixel seam line was still just as visible, and `.dltaa nudge 0` and `.dlband sink 0` made no difference. The owner then ran `.dlwater capture` (`20261218-061830-141-56c73b26`).

Analyzing the raw `f32` capture buffers (`02b-before-cached-ground-depth`, `03-ground-depth`, `04-before-cached-water`, `05a-vanilla-oit-revealage`, `05b-combined-oit-revealage`, `06-after-water-composition`) proved an exact **2×2 GPU pixel-quad parity split (pre-TAA)**:
- **Horizontal ground seam (`ey - 1`):** even `ey` = `0.0%` dark (median `0.9975`, invisible); odd `ey` = `60.9%` dark (`218/358`, median `0.6730`).
- **Vertical ground seam (`ex - 1`):** even `ex` = `1.4%` dark (median `0.9881`); odd `ex` = `60.2%` dark (`53/88`, median `0.6637`).
- **Horizontal water seam (`wy - 1`):** even `wy` = `0.0%` opaque (median revealage `0.455`, `dluma = +0.0006` — proving `dev.33`'s 7/8 water height matched vanilla cleanly); odd `wy` = `98.3%` opaque cyan (`170/173`, median revealage `0.000`).

**Mechanism (G519):** Our fragment shaders ran `#include lodownershiptest.fsh` (which executes `discard;` on vanilla-owned pixels) *before* computing `dFdx`/`dFdy` in `lodsurfacecolor.fsh`, `lodsurfacefinish.fsh`, `lodterrainbody.fsh`, `lodterrainpackeddepth.fsh`, `lodterrainpackedouterdepth.fsh`, and `lodsilhouette.fsh`. On AMD OpenGL (`RX 9070 XT`), `discard;` kills the discarded lane in a 2×2 quad, corrupting `dFdx`/`dFdy(worldPos.xyz)` for the surviving LOD partner pixel: `normal.y` collapsed so `flatTopLight` stopped firing on land (~33% darker) and `waterVn = max(0.0, 0.9 - upness)` jumped to `0.9` on water, driving `terraColor.a` to `1.0` (`revealage = 0.000`, bright opaque cyan dashes). (Separately, the apparent ~0.3-block depth jump when unprojecting `03-ground-depth.f32` vs `02b` was traced to `GL.PolygonOffset(1.0f, 2.0f)` + `bandSinkBlocks = 1/16`, G521.)

### 2. Pre-discard derivative hoisting (`0.5.5-dev.34`) and owner verification

Unanimously `[APPROVE]`d across 3-AI design and code review (Opus 5.5, Astra 6.3):
- Hoisted **all** screen-space derivatives (`dFdx`/`dFdy` of `worldPos.xyz`, `sectionLocal`, `terrainPos.xz`, and `vhPlaneUv` under flat `vhFaceAxis >= 4`) to the top of `main()`, before any `discard;`, across all 7 affected fragment shader files (`lodterrainbody.fsh`, `lodwaterfragment.fsh`, `lodsurfacecolor.fsh`, `lodsurfacefinish.fsh`, `lodterrainpackeddepth.fsh`, `lodterrainpackedouterdepth.fsh`, `lodsilhouette.fsh`).
- Replaced `dFdx`/`dFdy(vhAcross)` with `.xz`/`.zy`/`.xy` swizzles of hoisted `vhDslDx`/`vhDslDy`, reused hoisted `normal` and `vhWorldDx/Dy.xz` in `lodsurfacefinish.fsh`, and verified all single-level shadow/depth samplers have no mipmaps.
- Added permanent static regression check `StaticAssetChecks.FragmentDerivativesPrecedeDiscard` across all 13 expanded fragment shaders banning `dFdx|dFdy|fwidth` (+ `Fine|Coarse`) outside `main()` or after the first `discard;` in `main()`.
- **Owner live verification on `0.5.5-dev.34` (RX 9070 XT):** *"Brilliant! Seam is gone and invisible! .dltaa solidseam on/off makes no difference."* Live `.dlwater capture` (`20261218-071632-942-9a7880a7`) confirmed mathematically:
  - Land/lakebed odd rows: median `0.9955`, `1.0%` dark (`7/682`) — matching even rows (`0.9951`, `1.2%` dark).
  - Water surface odd rows: `0.0%` opaque (`0/362`), median revealage `0.478` — matching even rows (`0/241`, median revealage `0.473`).
  - Residual broad water tint (8 px above vs 8 px below seam, `n = 557`): `dRGB = (-0.014, -0.006, -0.001)`, `dRev = -0.044` (explicitly deferred by the owner as too minor to chase now).

### 3. `.dltaa solidseam` removal, `.dlhitch` off by default, and log condensation (`0.5.5-dev.35`)

Following owner confirmation that `.dltaa solidseam` was unnecessary and feedback from another player that our error, status, and server logs were excessively verbose:
- **Removed `.dltaa solidseam`:** Reverted `lodtaajitter.vsh`, `vhTaaSolidStartPixels`/`vhTaaSolidFullPixels`, `SolidJitterThresholds`, `ComputeVanillaHandoffRangeBlocks`, and its diagnostics/CLI/unit-test entries while preserving `dev.33`'s 7/8 water height fix and all `dev.34` derivative fixes.
- **Defaulted `.dlhitch` to OFF:** `LodHitchRecorder.enabled` now defaults to `false` (eliminating per-minute `client-main.log` summaries, 10–15 lines/min `client-debug.log` bursts, and default profiler/allocation-sampler overhead), guarded `Flush()` when inactive, shortened the startup legend from 1,050 chars to 1 line, moved GC summary to `Detail`, and added a default-off check in `HitchRecorderChecks.cs`.
- **Silenced per-send server console/log spam & condensed periodic dumps:**
  - `LodAssistServerSystem.cs`: gated `sent N keys`, `offered N newly cached sections`, and `offered N refreshed L0 sections` behind `VINTAGEHORIZONS_STATS=1`; moved `assist hello` to `VerboseDebug`; moved per-player join sync notices from `Notification` to single-line `Detail`.
  - `LodSilhouetteBuilder.cs`: stopped firing status dumps on every movement recenter, raised periodic status interval `30 s → 5 min` (skipping unchanged summaries), moved routine player/preview notices to `Detail`, and condensed `Describe()` by omitting zero counters (`~996 → ~180–240` chars).
  - `LodServerCaptureSystem.cs`, `LodSavegameSweep.cs`, `LodClimateServer.cs`: raised periodic cache/climate status intervals to `5 min`, skipped repeating `sweep.Status` after completion unless `VINTAGEHORIZONS_STATS=1`, and logged sweep progress every `25%` instead of `10%`.
- **Fixed Dense Leaves `NullReferenceException` log spam (G520) & condensed startup / join bursts:**
  - `VintageHorizonsModSystem.TryReadTextureMean`: skipped `Assets.TryGet` on our synthetic `Origin == null` `dodenslandscapes:textures/block/denseleaves/` and `bushsheets/` assets (which threw `NullReferenceException` per tree species after atlas baking cleared `asset.Data`) and moved texture/cap/model fallback logs to `Detail`.
  - Moved verbose client and server startup essays (`GPU probe`, `All-cores GC`, `Dense Leaves`, `shaders ready`, `LOD cache`, `Chunk thread rest`, `Direct savegame import`, `Savegame read path`, `Config.Describe()`) to `Detail` (keeping `VINTAGEHORIZONS_STATS=1` scripts and required markers like `Level finalized. LOD capture active` and `Savegame sweep finished: ... nothing generated` intact).
  - Gated `join-timeline` per-250ms samples and `Stats after 30s`'s 38 sub-lines behind `VINTAGEHORIZONS_STATS=1` (keeping 1-line summaries in normal sessions), silenced `VanillaShadowShaderPatcher`'s 12 routine `seeded 6/6` lines (logging only mismatches), and moved `seam-fog field published` to `VerboseDebug`.
- **Shortened `Error`/`Warning` messages & `.dlinfo`:**
  - Replaced full exception stack-trace dumps (`{0}, e`) with concise single-line `e.Message` across 11 client/server error and warning call sites.
  - Condensed `.dlinfo` to a readable 3-line summary by default (logged to `Detail`), adding `.dlinfo full` for the complete counter dump.

---

## Delivered

- **Source, shaders & tests:**
  - `0.5.5-dev.33` (`e647fc4`): 7/8 exposed level-7 water/lava height (`LodBlockPolicy.cs`, `LodWorker.cs`, `LodMesher.cs`, `LodTerrainRenderer.cs`, `WetSlabChecks.cs`) + temporary `.dltaa solidseam` (reverted in `dev.35`).
  - `0.5.5-dev.34` (`4a7c4ba`): pre-`discard` derivative hoisting across 7 fragment shader files (`lodterrainbody.fsh`, `lodwaterfragment.fsh`, `lodsurfacecolor.fsh`, `lodsurfacefinish.fsh`, `lodterrainpackeddepth.fsh`, `lodterrainpackedouterdepth.fsh`, `lodsilhouette.fsh`) + `StaticAssetChecks.FragmentDerivativesPrecedeDiscard`.
  - `0.5.5-dev.35` (`2bb5ce9`): `.dltaa solidseam` removal, `.dlhitch` default OFF, dense-leaf `TryGet` NRE fix, silenced per-send server logs, condensed startup/periodic/error/warning logs, and `.dlinfo [full]` across 35 files.
- **Verification:**
  - `VintageHorizons.Checks` (Release): **`112,914` assertions, `0` failures**, `0` Release warnings on both `1.22.0` and `1.22.7` (`dev.35`).
  - **Real GPU OpenGL 3.3 Core compile/link (AMD RX 9070 XT)** on both `1.22.0` and `1.22.7`: all 10 `lodterrain*` programs + 1,792 twig checks (`scripts/twig-shader-check.py`), all 6 `lodwater*`/`lodsilhouette` programs, `scripts/vanilla-shadow-check.py`, and `scripts/taa-check.py --suite parity`.
  - **Human in-game verification:** `0.5.5-dev.34` seam fix confirmed invisible by owner + live `.dlwater capture` (`20261218-071632-942-9a7880a7`). `0.5.5-dev.35` (`.dltaa solidseam` removal + log condensation) is built, harness-tested, and GPU-compiled, awaiting live owner smoke test.
- **Playable test builds:**
  - `dist/dodenslandscapes_0.5.5-dev.35.zip` (`1,432,818` bytes, `98` entries, `0` `.pdb`s, SHA-256 `86316B09A8F2ABA8798DC4268F07C5D50A91CDB66ED78F2FAA24AF8CD42EA1DB`), copy-installed in both local Mods folders (preserving older zips; not pushed).

## Decisions

- **Lower exposed level-7 water/lava top faces to 7/8 (`0.875`) (decision 184):** Matches vanilla `ChunkTesselator.waterLevels[7] == 0.875f` while keeping shorelines, wet slabs, stacked liquids, and terraced river steps sealed.
- **Hoist all fragment screen-space derivatives before any `discard;` (decision 185):** Eliminates AMD OpenGL 2×2 pixel-quad helper-lane corruption at the vanilla ownership boundary, permanently enforced by `StaticAssetChecks.FragmentDerivativesPrecedeDiscard`. Removed `dev.33`'s `.dltaa solidseam` hold once the true seam cause was resolved and confirmed irrelevant.
- **Default `.dlhitch` off, silence per-send server logs, and condense startup/periodic/error/status output (decision 186):** Keeps normal `client-main.log`, `server-main.log`, and `*-debug.log` concise for players and server operators while preserving full diagnostic output under `VINTAGEHORIZONS_STATS=1`, `.dlhitch on`, and `.dlinfo full`.

## Traps

- **G519 (Post-`discard` `dFdx`/`dFdy`/`fwidth` corrupts AMD OpenGL 2×2 pixel quads at the vanilla seam):** Running `lodownershiptest.fsh` (`discard;`) before `dFdx`/`dFdy(worldPos.xyz)` kills discarded helper lanes in 2×2 quads on AMD RDNA4, collapsing `normal.y` on odd screen rows/columns (`flatTopLight` drops ~33% on land; `waterVn` spikes `alpha -> 1.0` / opaque cyan dashes on water). Always hoist every derivative to the top of `main()` before any `discard` (`FragmentDerivativesPrecedeDiscard`).
- **G520 (Synthetic `Asset(..., origin: null)` entries throw `NullReferenceException` in `Assets.TryGet` after atlas baking clears `Data`):** `LodDenseLeafAssets` adds synthetic dense-leaf and bush-sheet textures with `origin: null`; once the atlas clears `asset.Data`, later `Assets.TryGet` calls invoke `Origin.LoadAsset` and throw `NullReferenceException`, spamming `client-main.log`. Skip `TryGet` for our synthetic `denseleaves/` and `bushsheets/` paths.
- **G521 (`GL.PolygonOffset` + `bandSinkBlocks` shifts unprojected depth-buffer values without moving geometry):** Unprojecting `03-ground-depth.f32` vs `02b` shows an apparent ~0.29–0.33 block vertical offset at the seam caused by `GL.PolygonOffset(1.0f, 2.0f)` (+17 ULPs) and `bandSinkBlocks = 1/16` (+7 ULPs) in the depth buffer rather than misaligned mesh vertices.

## Flagged and unverified

- **Claims lacking full runtime verification:**
  - `0.5.5-dev.35` (`.dltaa solidseam` removal, `.dlhitch` default off, dense-leaf NRE fix, and condensed client/server logs) has not yet been live-played by the owner (offline build, 112,914-assertion suite, and GPU shader checks all pass on `1.22.0` and `1.22.7`).
  - `0.5.5-dev.34`/`dev.35` seam fix has not yet been spot-checked on NVIDIA (RTX 3060 Ti).
- **Deferred minor items:**
  - Residual ~4.4% broad water opacity/tint delta (`dRev = -0.044`, `dRGB = (-0.014, -0.006, -0.001)` in capture `20261218-071632-942-9a7880a7`, likely `WaterFoam = 1.6f` grain alpha in `lodsurfacefinish.fsh`) — explicitly deferred by owner.
  - Report-only audit note from Opus 5.5: `VanillaShadowShaderPatcher.cs:827` injects `dFdx(vhWorldPos)` inside `vhGroundFlash()` for vanilla lightning flashes while line `1015` injects an early cutout alpha `discard` in `chunkopaque.fsh`; out of scope unless lightning flashes show 1-px artifacts on vanilla cutout leaf edges.
