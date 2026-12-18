# Doden's Landscapes — TODO and verification debt

> Tier 2 companion: open work only. Completed narrative moves to `dev/history/DONE.md`; current conclusions belong in `STATUS.md`.

## Start here

Read [Session 165](sessions/SESSION_165.md) for **0.5.5-dev.35** (`2bb5ce9`; `dev.34` `4a7c4ba`, `dev.33` `e647fc4`; fast checks `112,914` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`; real AMD RX 9070 XT GPU compile/link of all 16 terrain/water/silhouette shaders + `scripts/vanilla-shadow-check.py` + `scripts/taa-check.py --suite parity` on both installs; copy-installed in both local Mods profiles preserving older zips; `dev.33`–`dev.34` owner-played on RX 9070 XT, `dev.35` built & checked, not pushed): eliminates the visible 1-pixel vanilla-to-LOD seam on both land and water via 7/8 (`0.875`) exposed level-7 water/lava height (`dev.33`, decision 184) and pre-`discard` fragment derivative hoisting across all 7 affected fragment shaders + permanent static guard `StaticAssetChecks.FragmentDerivativesPrecedeDiscard` (`dev.34`, decision 185, G519, G521; 3-AI designed/reviewed with Opus 5.5 and Astra 6.3, unanimous `[APPROVE]`; owner live confirmation: *"Brilliant! Seam is gone and invisible!"*, live capture `20261218-071632-942-9a7880a7`). Then in `dev.35` (decision 186, G520), removes `dev.33`'s unneeded `.dltaa solidseam` toggle, defaults `.dlhitch` off, silences per-send server console/log spam, fixes Dense Leaves `Origin == null` `NullReferenceException` spam in `TryReadTextureMean`, condenses client/server startup, periodic, and join bursts, replaces 11 full-stack-trace `Error`/`Warning` dumps with single-line `e.Message`, and adds concise `.dlinfo` (with `.dlinfo full`). Open items are under **"What Session 165 left open"** below.

Read [Session 164](sessions/SESSION_164.md) for **0.5.5-dev.32** (`f3b4612`; fast checks `112,821` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`; `scripts/vanilla-shadow-check.py` passing `30` patched vanilla world+particle shader variants and GPU invariance fixtures across `zFar = 3,000..33,280`, `zNear = 0.025..0.1` on both installs; copy-installed in both local Mods profiles preserving older zips; owner-played on RX 9070 XT, not pushed): normalizes both vanilla and cached water shore foam and underwater murkiness back to vanilla's `3,000`-block far-plane depth scale (decision 183, G331 reversed, G517–G518; 3-AI designed and reviewed with Opus 5.5 and Astra 6.3, unanimous `[APPROVE]`). Decouples `VanillaShadowShaderPatcher.TryPatchWaterDepthScale` from the shadow gate (covering all 8 vanilla underwater consumers including particles, tracked per-instance via `ConditionalWeakTable<ShaderProgramBase, object>` gated on active uniform location `>= 0`), unifies exact and fallback normalized `vhUnderwaterMurkiness()` in `lodwatermurk.fsh`, removes redundant `vhLinearDepth`/`vhZNear`/`vhZFar` in `lodfragmentinputs.fsh` / `LodTerrainRenderer.WaterOit.cs`, leaves `getSkyMurkiness()`/`vhSkyMurkiness()` untouched, and adds session-only `.dlwater depthscale [on|off]`. Owner playtest: *"It all looks pretty good, except at certain angles, the bottom of certain water beds can appear bright/shimmer."* Open items are under **"What Session 164 left open"** below.

Read [Session 163](sessions/SESSION_163.md) for **0.5.5-dev.31** (`671b1f9`; `dev.27`–`dev.30` `4ceebe8`–`02543d8`; fast checks `111,938` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`; offline OpenGL `parity`/`legacy`/`contamination`/`m4`/`moire` passing including `promoted-m6` at `Reach = 2.5 / 19.5 / 32.0` and `0/48` pinned parity diffs; copy-installed in both local Mods profiles preserving older zips; `dev.27`–`dev.30` owner-played on RX 9070 XT, not pushed): completes Milestones M5–M6 of [PLAN_DISTANT_ANTI_ALIASING](plans/PLAN_DISTANT_ANTI_ALIASING.md) (decision 182, G514–G516) with 3-AI design and peer review across Rounds 5–14 (Opus 5.5, Astra 6.3; unanimous `[APPROVE]`). Eliminates moving snow-staircase Moiré during panning (`dev.27`), forward travel (`dev.28`), and sideways strafing (`dev.29`, contiguous 1-px slope-aware reciprocal-depth disocclusion probes keeping all 9 cached-occluder trails `<= 0.25/255`), and promotes `adaptive-probe-120` @ `0.70 / 0.35` sharpen (`flags = 31`, `120 FPS` anchor, `lodtaaresolve.fsh` byte-identical at `27935400ee157591`) to the default shipping AA path in `0.5.5-dev.31` with live 6-dial pass-through, explicit `NarrowX`/`NarrowY` hysteresis latches (G516), one-time `TaaModel = 2` config migration preserving custom values/zeroes, and trimmed `.dltaa compare [current|legacy|clear]`. Final probe-path GPU performance is owner-observed (*"essentially identical to the current tlaa setting"*); isolated GPU benchmark was explicitly waived by the owner. Next items are under **"What Session 163 left open"** below.

Read [Session 162](sessions/SESSION_162.md) for **0.5.5-dev.26** (`a7bac77`; fast checks `111,840` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`; offline OpenGL `parity`/`legacy`/`m4` passing on both installs; `taa-frame-report.py` `14/14`; copy-installed in both local Mods profiles preserving older zips; isolated 6-leg RX 9070 XT Release benchmark + owner-played live on RX 9070 XT, not pushed): completes Milestones M0–M4 of [PLAN_DISTANT_ANTI_ALIASING](plans/PLAN_DISTANT_ANTI_ALIASING.md) (decision 181, G510–G513) with 3-AI design and review (Opus 5.5, Astra 6.3). Adds offline OpenGL harness (`scripts/taa-check.py`), `.dlframe` timing analyzer (`scripts/taa-frame-report.py`), bench `@` post-settle trigger + `-StopHold`, transactional `LodTaaCommitState`, tight GPU spans (`HitchLodTaaCopy` + `HitchLodTaa`), session-only `.dltaa compare [current|trial|adaptive|adaptive-round|adaptive-m4|adaptive-m4-120|clear]` (defaults/config untouched), CPU-only adaptive sharpening & parked-nudge schedule (Original 8 gradual), and bit-exact GLSL 3.30 `RoundHalfRgb` fixing AMD RDNA4 `RGBA16F` truncation latching (`+3.76 µs` incremental / `+4.00 µs` total AA p95 over `current`, 4% of the `+100 µs` budget; `22,982/22,982` frames paired, `60/64` max spans, `0` errors). Owner playtest confirmed all adaptive modes beat `current` and `trial`, ruled out 60 FPS `adaptive-m4` (slow settle at ~425 FPS), locked `adaptive-round` as the working base (`adaptive-m4-120` as challenger), and identified moving camera-rotation Moiré on snow-capped block staircases (G513). Next work is under **"What Session 162 left open"** below.

Read [Session 161](sessions/SESSION_161.md) for **0.5.5-dev.25** (`00ec988`; `dev.23` `4d916b4`, `dev.24` `b6b3601`; fast checks `111,733` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`; copy-installed in both local Mods profiles preserving older zips; `dev.23`–`dev.25` owner-played on RX 9070 XT, not pushed): completes Checkpoints E–G of [PLAN_FASTER_CACHED_JOINS](plans/PLAN_FASTER_CACHED_JOINS.md) (decisions 179–180, G506–G509), achieving the **`5–10 s`** warm cached join target cleanly — full settled target detail in **`9.4 s`** total (**`+8.6 s` after control**, down from `19.5 s` in `dev.15` and `80.2 s` in `dev.10`), `1,200` meshes in **`7.8 s`**, `any 100%` in **`3.4 s` (`+2.6 s`)**, and `first mesh` in **`1.3 s` (`+0.5 s`)**, with **`71.7%`** 8-worker utilization (`98–100%` continuously from `t = 3.06 s`), `0/0/0` game tick hitches (max `17.8 ms`), `1/0/0` render hitches, `2 ms` max settled GC, `0` errors, and owner visual confirmation (*"Visuals looked good. This was an incredibly successful implementation and fantastic optimization."*). Adds starving-frame 2 ms / 16-item install borrowing capped at the 3 ms ceiling plus bulk-read `DeserializeV4` and Tier-1 `DeserializeV5Core` (27th pinned `AggressiveOptimization` site, slashing live `storage-split:` decode `5,188.3 → 818.7 ms`, `dev.23`), A/B-tested and cleanly reverted C1 same-lane look-ahead (`dev.24`), and eliminated ~150-frame startup and mid-join seasonal tint-readiness stalls via `LodSeasonalRefreshStepper` and monotonic `CompleteRefresh(sampledUpTo)` (`dev.25`, cutting `look-ahead same-lane` blocks `706 → 3`). Remaining verification debt is under **"What Session 161 left open"** below.

Read [Session 160](sessions/SESSION_160.md) for **0.5.5-dev.22** (`af6da24`; `dev.18`–`dev.21` `8e73e08`–`27f2661`; fast checks `111,658` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`; copy-installed in both local Mods profiles; `dev.18`–`dev.22` owner-played on RX 9070 XT, not pushed): executes Checkpoints A–D of [PLAN_FASTER_CACHED_JOINS](plans/PLAN_FASTER_CACHED_JOINS.md) (decisions 174–178, G499–G505), cutting full settled warm-join target detail from `19.5 s` (`dev.15`) to **`12.4 s`** (`+11.3 s` after control; `1,200` meshes `18.0 → 10.6 s`, `any 100%` `6.7 s`) with `0/0/0` game tick hitches (max `19.7 ms`), `99%+` outer-ring detail (`L5:0 / L6:0`), `0–3 ms` settled GC, and `0` errors. Adds 250 ms `LodJoinTimeline` (`join-timeline:` / `join-split:`), benchmark-gated 32,768-block telemetry (`VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1`), and fresh-process `MeshField` probe (`dev.18`); pins 26-site `AggressiveOptimization` on hot mesher/cave kernels (`dev.19`, `-36%` at 600 meshes); makes clean empty publications demand-terminal (`publishedEmpty`, eliminating the infinite 170×/s `L4` spin loop that left outer terrain coarse) and removes binary 1-cold-item install yields (`dev.20`); scales `≥ 16`-thread clients to 8 mesh workers pinned at 24 pending jobs (`dev.21`); splits serialized SQLite reads from 2 parallel decode workers (`storage-split:`), waives startup install skip debt when downstream is idle, tightens `CanUseSoftMeshFallback` (`250 ms` hold, seam repairs `699 → 235`), adds catch-up tick latch + `250 ms` window, and raises uploads/frame `4 → 6` (`dev.22`). Follow-ups completed in Session 161.

Read [Session 159](sessions/SESSION_159.md) for **0.5.5-dev.17** (`5c02bac`; `dev.9`–`dev.16` `8ef2388`–`59c52f3`; fast checks `111,011` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`; copy-installed in both local Mods profiles; `dev.10`–`dev.17` owner-played on RX 9070 XT across stationary joins and A–B–A–B–A teleports, not pushed): completes all approved Section 6 steps of [PLAN_TERRAIN_LOADING_AND_REFINEMENT](plans/PLAN_TERRAIN_LOADING_AND_REFINEMENT.md) (decisions 168–173, G492–G498). Cuts stationary 1,200-mesh warm join time **4.5×** (`80.2 s → 18.0 s`, `target 100%` `19.5 s`, `any 50%` `2.5 s`), cuts seam repairs **-90.9%** (`1,919 → 174`) and builds/section from `2.30× → 1.13×`, eliminates game tick hitches (`0/0/0`) via per-frame ready-load installs + block-classification caching (`99.27%` hit rate) + decoupled cardinal side pre-loading, and adds Phase 5A teleport cleanup (`Entity.Pos` + consecutive `≥ 64`-block jump bursts, `RequiredLoads` ownership, local `RequestId` attempts, pre-palette `CancelLoaded` discard, travel mesh cancellation/rejection preserving live repairs; `4/4` 2,100-block `/tp` jumps caught live). Open items under **"What Session 159 left open"** below.

Read [Session 158](sessions/SESSION_158.md) for **0.5.5-dev.8** (`765a52e`; `dev.1`–`dev.7` `0e6f79d`–`7801797`; fast checks `108,149` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`; copy-installed in both local Mods profiles; `dev.4`–`dev.8` owner-played to 100% on large worlds, `dev.8`: *"Fantastic. Feels much smoother."*, not pushed): implements [PLAN_DIRECT_SAVEGAME_IMPORT](plans/PLAN_DIRECT_SAVEGAME_IMPORT.md) Phases 1–4 plus warm-cache reload budgets and zero-copy immutable save snapshots (decisions 163–167, G486–G491). Direct savegame import reads finished, dormant columns on a private read-only SQLite worker with atomic section+claim commits, live-ownership veto, bounded `ServerResidentSectionMiB` (`128`), index-time `CurrentIncompletePass == Done` filtering, pause-time singleplayer import integrated with "Load Terrain while Paused", context-aware `LodPipelineTickBudgets` (`ClientDefault` `512 KiB / 2 ms`, `ServerLiveSingleplayer` `2 MiB / 2 ms`, `ServerLiveDedicated` `6 MiB / 2 ms`, `ServerPaused` `8 MiB / 4 ms`) across checkpoints / `ApplyReady` / `InstallLoadedSections`, default `64/s` rate with `4×` paused boost up to `256/s`, and zero-copy copy-on-write `LodSection.Runs`/`ColumnStart` in `LodSaveSnapshot.Of` (offline total alloc `-17% to -23%`; live 448-block-tall world `11,470/11,470` columns in `2m 37s`, server main-thread LOH `74–96 -> 36.6–58.0 MB/s`, Gen2 GCs `11–14 -> 7–10/min`, slowest-1% frame times `7.3 ms`, `0` errors). Open items under **"What Session 158 left open"** below.

Read [Session 157](sessions/SESSION_157.md) for **0.5.4** (promoted from `0.5.4-dev.71` `816d8d0`, tag `v0.5.4`; `dev.69`–`dev.70` `7afcc7b`, `f037803`; fast checks `106,930` assertions, `0` failures on `1.22.0` and `1.22.7`; copy-installed in both local Mods profiles; notice display `"Looks great"` and sunlit cloud tops `"Much better."` owner-verified): resizes the OptiTime notice's fix-button label to fit, keeps cloud tops completely undarkened across storm/rain-overlay/overcast clouds (G485), and records the parked Optimum client fork investigation (G483-G484). Open items under **"What Session 157 left open"** below.

Read [Session 156](sessions/SESSION_156.md) for **0.5.4-dev.67-dev.68** (`d2dc9d2`, `79282a1`; fast checks `106,695` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`; copy-installed in both local Mods profiles; unplayed, not pushed): adds a login notice (`OptiTimeShaderNotice`, `dev.67`) when OptiTime's `ShaderOptimizations` is enabled with a one-click `.optitime shaders off` button, and closes every remaining foreign OpenGL error, `GL_CONTEXT_LOST` (`0x0507`), pixel-store state leak (`LodGlPixelUnpackGuard`, `SkyWitness` pack guard), and cull/draw GL-state rollback hole across GPU arenas, compute culling (per-submission `ShouldDrainOpaqueSubmission` + `ShouldDrainPass2Cull`), depth pyramid, HZB classifier, TAA resize, silhouette fog, precipitation volume / rain-fold noise, samplers, and `ClientSettings.GlErrorChecking`-gated `UploadMesh` calls without reintroducing steady-state `glGetError()` stalls (decision 162, G481–G482; unanimous `[APPROVE]` from Sol and Opus across 3 review rounds). Open items under **"What Session 156 left open"** below.

Read [Session 155](sessions/SESSION_155.md) for **0.5.4-dev.66** (`39b7f6d`; fast checks `106,630` assertions, `0` failures on `1.22.0` and `1.22.7`, `scripts/vanilla-shadow-check.py` passing all 25 patched vanilla shader variants + unseeded negative control; copy-installed in both local Mods profiles; owner-verified on NVIDIA RTX 3060 Ti driver `621.01`, VS `1.22.7`, GL Debug Mode ON, including `.reload shaders`: `0` `GL_INVALID_OPERATION` down from `11,901`, `0` errors/fallbacks, **115–134 FPS** at 8,192-block reach, *"It seemed to run fine. Everything looked good."*, not pushed): fixes the NVIDIA `GL_INVALID_OPERATION (program texture usage)` crash introduced in `dev.57` via link-time sampler unit seeding (`10..15`) for every patched vanilla shader and unconditional unit-28 assignment for `vhNoiseLut3d`, plus gated outer-pass GL error isolation (`LodGlErrorIsolation.DrainPending`, `IsWarmingUp`, `WillCheckErrors(..., withCull, twoPass)`, pure-CPU water command pre-building inside outer `try/catch` handlers; zero steady-state `glGetError()` syncs; decision 161, G479–G480). Open items under **"What Session 155 left open"** below.

Read [Session 154](sessions/SESSION_154.md) for **0.5.4-dev.61-dev.65** (`47cbb8b` to `9f9573a`; fast checks `106,502` assertions, `0` failures on `1.22.0` and `1.22.7`, OpenGL `--volume` passing across ordered direct, grouped, `VH_CLOUDS_ONLY`, and patched vanilla `cloudvolumetric.fsh`; copy-installed in both local Mods profiles; owner-played `dev.61`–`dev.65` on RX 9070 XT, `dev.65`: *"Looks good."*, not pushed): fixes undulating low-sun 3D tree shadows via bit-12 standing canopy casters and sun-locked rebuilds (`dev.61`, decision 158, G474); replaces rigid swinging rain curtains with steady unsheltered sky wind, isotropic falling rain tufts, phase-smooth eddies, interior broad-shaft weaving, and 2-column Developer > Clouds dials (`dev.62`–`dev.63`, decision 159, G475–G476; `dev.62` `.dlframe 10 gpu`: `208.8 FPS`, `dl:ordered-weather = 0.596 ms`); darkens rain/hail clouds up to `75%` at `100%` (`0..125%` dial; snow soft `18%..22.5%`) while keeping rain at its exact reference darkness via synchronized `TextureDataBuffer2.g` / `tile.g` `deltaRGB` lift (`dev.64`, decision 160, G477); adds optical-mean sunlit storm cloud tops in ordered weather and patched vanilla `cloudvolumetric.fsh` plus organic rain-correlated storm clouds (smooth onset, proportional lift, smooth thin-sky drizzle floor, bilinear rims + lip tiles, cloud-parcel-keyed wind-drifting noise, `.dlclouds` lift status, dry-clean `Fill` skip, reload-safe history; `dev.65`, decision 160, G478). Open items under **"What Session 154 left open"** below.

Read [Session 153](sessions/SESSION_153.md) for **0.5.4-dev.55-dev.60** (`c27a2d4` to `d5efa88`; fast checks `35,987` assertions, `0` failures on `1.22.0` and `1.22.7`, `scripts/vanilla-shadow-check.py` `23` shaders / `182` fixtures, `scripts/seam-fog-cloud-check.py`, `scripts/rain-curtain-check.py --volume`; copy-installed in both local Mods profiles; owner-played on RX 9070 XT, `dev.60`: *"It looked good, mostly."*, not pushed): keeps drop shadows visible through sunrise and sunset with a smooth `-2.25°..+1.5°` apparent-sun emergence ramp, `+1.5°` shadow-sun clamp, pass-scoped vanilla cascade hold + isolated calendar swap (`dev.55`–`dev.56`, decision 155, G470); adds a compact single-layer `RGBA16` two-blocker `(H, d) / 4096` Horizon Mountain Shadow Map with analytical level `2.5°` square sun-disc penumbra (`0..3.5°` dial, zero elevation/slider rebakes, locked shader decode mode) and migrates all shadow commands to `.dlshadows` (`dev.57`–`dev.58`, decision 156, G471); keeps sunlit valleys bright and shadowed during camera-local rain when Far Clouds is ON (`dev.59`, decision 157, G472); fixes the sunrise 3D/fine tree and small-object shadow dead zone (`vhLowSun3d`, `Lod3dShadowSun`) and adds zero-allocation `.dlshadows probe` (`dev.60`, decision 155, G473). Open items under **"What Session 153 left open"** below.

Read [Session 152](sessions/SESSION_152.md) for **0.5.4-dev.53-dev.54** (`7056d5c`, `997710b`; fast checks `35,388` / `35,381` assertions, `0` failures on `1.22.0` and `1.22.7`, `scripts/frost-shader-check.py` `17` shaders + `69` GPU fixtures, bit-exact AMD OpenGL depth + 6-MRT OIT parity; copy-installed in both local Mods profiles; owner-played on RX 9070 XT, not pushed): moves cached water depth and OIT onto a page-grouped single-region indirect GPU path (`16/8 MiB` pages, `preserveOrder: false`, **2 batches/pass**, live `.dlwater indirect on|off` A/B, isolated staging + bounded 3-retry recovery so terrain publication is never vetoed), gates `SectionOceanity` to exact wave reach (`1.22–1.38M` misses -> `0`), caches opaque mask/seam, open-edge, and `liveMeshStats` lookups in `vh:lod opaque:collect`, and surfaces the batch/oceanity summary directly in `.dlwater` (decision 154, G467–G469; owner: *"Water looks the same"*; paired `.dlframe 10 gpu` `dev.52` → `dev.54`: `vh:water:draw` **-72–75%**, `vh:waterdepth:draw` **-54–60%**, `vh:lod opaque:collect` **-31–36%**, total `vh:*` CPU **-26–28%** `1.056 → 0.765 ms`, cave **411 FPS** even with vanilla shadows active). Open items under **"What Session 152 left open"** below.

Read [Session 151](sessions/SESSION_151.md) for **0.5.4-dev.51-dev.52** (`0b91e26`, `72f536a`; fast checks `34,708` / `34,692` assertions, `0` failures on `1.22.0` and `1.22.7`, `scripts/vanilla-shadow-check.py` `23` shaders + `16` `vhGroundFlash` GPU fixtures, bit-exact OpenGL water-depth parity; copy-installed in both local Mods profiles; owner-played on RX 9070 XT, not pushed): gates vanilla lightning ground/sky glow by sky light and caps torch albedo blowout (`dev.51`, decision 152, G464; owner: *"lightning looks good now"*), and cuts opaque + water CPU overhead via per-section `LodGpuIndirectBuilder` encoding, `OpaqueClassifyContext` hoisting, zero-alloc `LodWaterDrawCache`, `#define VH_WATER_DEPTH 1` + link-time guarded lean water-depth uniforms (`74 -> 39` active uniforms on AMD), and capture-gated CPU sub-timers (`dev.52`, decision 153, G465–G466; paired `.dlframe 10 gpu`: surface **305.1 → 364.4 FPS** +19%, cave **321.7 → 391.8 FPS** +22%, cave wall **322.3 → 396.2 FPS** +23%). Water batching, oceanity misses, opaque collect caching, and shoreline parity were completed in Session 152.

Read [Session 150](sessions/SESSION_150.md) for **0.5.4-dev.44-dev.50** (`fad35d9` to `96095af`; fast checks `34,355` assertions, `0` failures on `1.22.0` and `1.22.7`, `scripts/vanilla-shadow-check.py` `23` shaders / `73` GPU fixtures, `scripts/frost-shader-check.py` `15` programs / `69` GPU fixtures, `scripts/twig-shader-check.py` `1,792` cases; copy-installed in both local Mods profiles; `dev.45`, `dev.49`, and `dev.50` owner-played on RX 9070 XT across summer, autumn, and winter: *"At 32 render distance, I literally cannot tell where vanilla ends and LOD begins"* / *"winter and autumn... all absolutely perfect"*, not pushed): skips frozen vanilla shadow maps during rain, fog, or dusk (`dev.44`, decision 146, G456); fixes frosted birch/autumn blotches and applies vanilla luminance frost across fruit trees and plants (`dev.45`, decisions 147–148, G457–G459); textures LOD snow tops from vanilla's 6-alternate `game:snowlayer-1` slot + matches frost contrast (`dev.46`, decision 149); adds nearest-player server snow refresh + independent budgeted `LodSnowField` seasonal snow with zero-VRAM Top cap tags, 1-day walk-away holds, and immediate `/time set` flip (`dev.47`, decision 150, G460–G461); syncs inner L0 seam frost and all-season grass/foliage patterns with vanilla via bit-exact shared-cell 3-corner triangle `valuenoise` on `worldPos - playerReferencePos` and a per-page mipmapped `Rgba8` seasonal atlas (`dev.48`–`dev.50`, decision 151, G462–G463; paired `.dlframe 10 gpu` A/B on `dev.50`: **`+0.035 ms`** at 256 vd and `+0.103 ms` at 32 vd in `vh:opaque pass1 color cutout`, `0.000 ms` in outer L0/L1+). Open items under **"What Session 150 left open"** below.

Read [Session 149](sessions/SESSION_149.md) for **0.5.4-dev.35-dev.43** (`fe6799b`; fast checks `33,980` assertions, `0` failures on `1.22.0` and `1.22.7`; copy-installed in both local Mods profiles, owner-played, not pushed): distant fruit trees in every state (decisions 140–145, G446–G455). Open items under **"What Session 149 left open"** below.

Read [Session 148](sessions/SESSION_148.md) for **0.5.4-dev.33-dev.34** (`604e11f`; fast checks `33,604` assertions, `0` failures on `1.22.0` and `1.22.7`; copy-installed in both local Mods profiles, unplayed, not pushed): distant lake ice at its texture's opacity (dev.33, decision 136) and fruit tree trunks in their species' bark, textured near the edge (dev.34, decision 137, G437-G441). Open items under **"What Session 148 left open"** below.

Read [Session 147](sessions/SESSION_147.md) for **0.5.4-dev.31-dev.32** (`cd85eb6`; fast checks `0` failures on `1.22.0` and `1.22.7`; copy-installed in both local Mods profiles, unplayed, not pushed): Farseer previews pause on silence and resume, instead of stopping for the session with "the world generator stopped answering" (dev.31, decision 138, G442, G444-G445; no chat, owner's choice), and dropped previews are inferred from first-in, first-out order and retried at once, with coastline refinements kept through a pause (dev.32, decision 139, G443). Open items under **"What Session 147 left open"** below.

Read [Session 146](sessions/SESSION_146.md) for **0.5.4-dev.21-dev.30** (`2fdeaa0`; fast checks `33,533` assertions, `0` failures on `1.22.0` and `1.22.7`; copy-installed in both local Mods profiles, not pushed): distant glacier ice at its texture's opacity (dev.21, decision 127), cached light from `applyLight`'s closed form with the level-0 grey so a raised `minbrightness` no longer turns cached ground cyan (dev.22, decision 128, G311; owner: "Minbrightness matches great"), dev.23's slab-mod glacier half blocks plus glacier seam faces on level-0 chunk planes (decision 129, G426-G428), slab steps at the vanilla edge (dev.24, decision 130, G429; owner: no more holes), slabs under water and the wavy sea-floor sand tiles (dev.25, decisions 131-132, G430-G431; owner: "Looks good"), and slabs at the waterline as a `wet:` palette variant (dev.26, decision 131, G432-G433). Open items under **"What Session 146 left open"** below. dev.27-dev.30: the game's shader table grows to fit every mod (decision 133, G434), level-0 sub-blocks (decision 134; dev.29 removed their AMD per-vertex cost, G435), and packed back-face tests measured from the eye, not the feet (decision 135, G436; owner: "It's fixed.").

Read [Session 145](sessions/SESSION_145.md) for **0.5.4-dev.20** (`f6b57b3`, fast checks `33,089` assertions, `0` failures on `1.22.0` and `1.22.7`, 14-variant OpenGL ownership shader/pixel verification passing; copy-installed in both local Mods profiles, not pushed): fixes see-through 1-block L-shaped vertical hillside seam holes while keeping zero overlap (`OverlapMarginBlocks = 0`) via `VanillaChunkBoundsPatch` (Harmony unification on `ChunkRenderer.AddTesselatedChunk` + `TesselatedChunk.MergeIfEqual`, `.dlexact spherepatch [on|off]`), tri-state full-pool `ReadDrawBounds` (`Unavailable | Exact | Split`), `DrawsGround` LOD 1 gating, same-frame `Before/0.994` upload refreshes, ground-only `edgeY` plane checks in `lodownershiptest.fsh`, and `±1 X/Z` halo + ready-air-cell gating in `CanSkipSectionByPublishedMask` (decision 126, G424–G425). Owner verified visually on RX 9070 XT (*"Looks good, I don't see any holes like before."*). Open follow-up under **"What Session 145 left open"** below: `.dlexact audit` still reported non-zero `hidden with nothing drawing` counts (`122` at `96` render distance, `12` at `32` render distance).
Read [Session 144](sessions/SESSION_144.md) for **0.5.4-dev.19** (`e64004c`; `dev.1`–`dev.19`, fast checks `33,047`
assertions, 0 failures on `1.22.0` and `1.22.7`, all 5 OpenGL GPU suites passing; copy-installed in both local Mods
profiles, not pushed): multi-phase performance overhaul (retired dead duplicate GPU geometry streams ~6.8× less VRAM,
pooled `ClusteredPacked` uploads, stripped steady-frame GL readbacks, SQLite decompression unlock, incremental
readiness resync, shadow stagger, bucketed 4-spare seam-fog pool, flat `byte[]` seam mask; decision 122), VTML
chat-freeze fix (`dev.8`, G417), native `libzstd` SoA delta blob format 5 with `0.5.3` assist transcoding (`dev.11`,
decision 121, G419–G420), lattice-snapped ordered-weather group skipping + refined `10*k + 0.25*k^2` rain lattice
eliminating concentric rain rings (`dev.10`, `dev.12`, `dev.15`, `dev.18`, decision 123, G418, G422), zero-alloc
top-down 3D shadow map quadtree selector (`dev.18`, decision 124, G421), and upper-mountain shadow fix past `400..480 m`
via dual-channel `RG16` Horizon Shadow Map + far away-wall self-shadowing (`dev.19`, decision 125, G423; owner:
*"Excellent. Shadows look good now."*). Open items — including the deferred AMD RX 9070 XT initial fill-in `SwapBuffers`
(`end`) lag spikes — are under **"What Session 144 left open"** below.
Read [Session 143](sessions/SESSION_143.md) for **Release 0.5.3** (promoted from owner-played **0.5.3-dev.110**
`9901c7c`, tagged `v0.5.3` and pushed on 2026-11-24; fast checks `28,869` assertions, 0 failures on 1.22.0 and 1.22.7):
adds overhead sky-dome shadow face contrast inside cloud and mountain/terrain shadows on both vanilla and cached
terrain with a live dial on the new `Developer > Shadows` tab (`dev.109`, `4c9c387`, decision 120, G415) plus
threshold-bar spacing, blue rain-drop icon (`LoadSvgWithPadding` explicit tint, G416), uniform handle text, shortened
`Farseer` sub-tab, and removed `Clouds` status text (`dev.110`, `9901c7c`).
Read [Session 142](sessions/SESSION_142.md) for **0.5.3-dev.108** (`ae5030b`): NVIDIA-only cached grass seasonal-row
flicker fix (G414; owner-verified on RTX 3060 Ti: "Excellent. That fixed it.").
Read [Session 141](sessions/SESSION_141.md) for **0.5.3-dev.107** (`45e1e85`): Wave 2
opaque LOD GPU optimization (decisions 118–119, G411–G413). Skipped L1+ solid Z-prepass, stripped dead water code and
unused varyings (`34 -> 19` floats on L1+), added the lean `VH_NO_SEAM` Outer-L0 tier with exact per-cell mask/seam
classification, added a 64^3 `R8` 3D hardware value-noise LUT, and added a `.dlframe` chat completion notice. Cut
`vh:lod opaque` by `-26.5%` on top of Wave 1 (`1.992 -> 1.465 ms`, `216.2 -> 253.8 FPS` on RX 9070 XT). Confirmed
running on NVIDIA RTX 3060 Ti with flickering shadow issues noted for follow-up under "What Session 141 left open".
Read [Session 140](sessions/SESSION_140.md) for **0.5.3-dev.101** (`5763cb4`): General in
three columns with Clouds, Rain and Shadows switches, one-line level boxes, presets that set clouds, rain and shadows
(decision 117, G410). Unplayed; open items under "What Session 140 left open".
Read [Session 139](sessions/SESSION_139.md) for **0.5.3-dev.100** (`f8abc6e`): the seam fog
stands behind clouds and takes the ground's cloud and mountain shade, with a Terrain shade dial (decision 116, G407-G409).
Owner-played: no performance hit (292 FPS on and off), "It looks great". Open items under "What Session 139 left open".
Read [Session 138](sessions/SESSION_138.md) for **0.5.3-dev.98** (`0f7f671`): a lightning
bolt and its cloud agree (decision 115, G404-G406). The cloud stays lit for the bolt's life (dev.96; owner: "Much better"),
a bright ball of light sits where the bolt enters the cloud's underside, for the game's bolts too, and cloud in front of or
around our bolt hides it as the cloud pass draws it. dev.98 is unplayed; open items under "What Session 138 left open".
Read [Session 137](sessions/SESSION_137.md) for **0.5.3-dev.95** (`ce160fd`): single-pyramid
two-pass temporal HZB occlusion culling (default on, `.dlhzb twopass on|off`), zero-`discard` pure-solid L1+ depth and color
shaders, 1-tap hardware-linear fragment lookups (water/climate/weather) with dry-pixel murk early-out, skipped legacy shader
uploads, and `.dlframe` opaque sub-pass spans (decisions 113-114, G402-G403). Paired three-scene `.dlframe 10 gpu` captures
on RX 9070 XT cut `vh:lod opaque` by `14.2%-27.0%` (`+18` to `+63 FPS`, mountain view `2.417 -> 1.764 ms`). Owner tested
`dev.95` and confirmed the vanilla-to-LOD water seam fix ("Excellent. That's all fixed."). Lighting every face (below) stays
planned.
Read [Session 136](sessions/SESSION_136.md) for **0.5.3-dev.92** (`a02b8be`): distant
lightning (decisions 108-112, G392-G401). Flashes light their whole cloud, bolts fall beyond the game's own weather, thunder
arrives late and quieter with distance, and the dark land, sky and clouds light faintly, by facing, with hills shading bolts.
Owner on dev.91: "Everything looks good." dev.92 sets his settings as defaults.
Read [Session 135](sessions/SESSION_135.md) for **0.5.3-dev.81** (`b68f846`): the seam fog's
memory (dev.71, decision 106; owner: "substantially better"), the slope striation fix (dev.73, G386; owner: "Acceptable"),
and the fog's cost cut from 0.395 to 0.249 ms at the owner's spot (dev.74-dev.78, decision 107, G387-G389). dev.81 is the
played dev.79 with a new version. **Next planned work:** Distant Lights on every face, as the game lights it (owner,
2026-11-23), in [PLAN_DISTANT_LIGHT_EVERY_FACE](plans/PLAN_DISTANT_LIGHT_EVERY_FACE.md); its open questions need the
owner first. Open items are under "What Session 135 left open" below.
Read [Session 134](sessions/SESSION_134.md) for **0.5.3-dev.69** (`d7af394`), the latest local test build: wind-slanted
organic feathered rain curtains (dev.67, decision 104; owner: "Excellent! This looks fantastic!"), hardware-linear
`rainLinearTexture` and quadratic march lattice (dev.68), dedicated lightweight `lodweatherresolve` upsampling (decision
105, G383), pre-baked mipmapped `128x32x128` 3D curtain volume, and removal of the unison vertical rain scroll (G384).
Open check: in-game `.dlframe 10 gpu` confirmation on `dev.69` heavy rain and natural visual verdict on the calm curtains.
Read [Session 133](sessions/SESSION_133.md) for **0.5.3-dev.66** (`93eaacf`): seam band ground
textures sampled as the game samples them (dev.62, decision 101; owner: "I literally cannot tell where vanilla ends"),
speckle off by default and textured lakebeds (dev.63, decision 102), and the game's own underwater light with clarity 0 by
default, a saved clarity reset once (dev.64-dev.66, decision 103; owner: "Outstanding!"). Its open items are under "Seam band textures and lakebeds"
below.
[Session 132](sessions/SESSION_132.md) covers **0.5.3-dev.61** (`374cbde`): packed opaque
LOD Z-prepass and dense-forest foliage optimizations (`dev.56`–`dev.57`, decision 98), fixed coarse step rungs (`dev.58`),
pre-baked 1-tap `1024x1024` bare-earth peak Horizon Mountain Shadow Map + near-vanilla 3D depth-skip (`dev.59`–`dev.60`,
decision 99; owner: "Excellent! Much better."), and weather-free vanilla/LOD seam lighting with steady shadow intensity under
per-pixel cloud shadows (`dev.61`, decision 100, unplayed).
[Session 131](sessions/SESSION_131.md) covers unified vanilla world-shader shadows (decision 96), the cached `2048x2048` 3D
LOD shadow map (decision 97), and sampler-unit isolation (`dev.52`–`dev.55`).
[Session 130](sessions/SESSION_130.md) covers ground under far weather (decision 94) and the water handoff fix (decision 95).
[Session 129](sessions/SESSION_129.md) covers dev.42's cloud shadow projection and ridge benchmark.
The [weather plan](plans/PLAN_CLOUD_AND_RAIN_OVERHAUL.md) tracks the remaining acceptance work. Earlier context
is in [Session 128](sessions/SESSION_128.md) for the ordered volume, [Session 127](sessions/SESSION_127.md) for
terrain shadows, distant light and haze and
[Session 126](sessions/SESSION_126.md) for Far Clouds and far climate. For the last release, read
[Session 125](sessions/SESSION_125.md), then
[Session 124](sessions/SESSION_124.md). **0.5.2-dev.52**
(`6395851`) was the test build for that release, played and accepted on the owner's AMD card and on an NVIDIA RTX 3060 Ti:
the settings window pass, Dense Leaves with rounded tiles, the NVIDIA read-back stalls removed (decision 81), pictures
packed with the game's atlas (decision 80) and Finds Stay Visible, on top of Session 124's presets and Farseer coverage;
sections "What Session 125 left open" onward below. The owner promoted it to **0.5.2** on 2026-11-03 (version stamps and mod page link only; commit `f8043b9`, tagged `v0.5.2`, pushed). It declares game
1.22.0, compiles on 1.22.7 and is intended for 1.22.5+ (owner, no more testing below that). Player reports, with their
evidence, are in the git-ignored `dev/PLAYER_REPORTS.md`.
**0.5.1** was the release before: the owner-played 0.5.1-dev.7, promoted on 2026-10-22 with only the two
version strings changed (commit `7959339`, not tagged) and pushed. It fixes the packed shader on NVIDIA 617,
sweeps all explored land nearest a player first, adds the import popup and progress line, and fixes the
seam on NVIDIA and on fresh installs (a 4096 x 2048 atlas) and part-tinted plants. Development builds are
numbered `<next release>-dev.N`; the owner approves every promotion to a release number. The mod is
**Doden's Landscapes** (mod id `dodenslandscapes`, `.dl` commands, `[Landscapes]` in chat and log),
licensed GPL-3.0 only with a Vintage Story exception. **0.5.0** was build 0.4.175,
which the owner played, promoted on 2026-10-20 with only the two version strings changed (commit
`2826b2e`, tag `v0.5.0`), copy-installed, and pushed with all 0.4.143-0.4.175 history to
`DodenGruva/Landscapes`. Session 117 rebuilt the settings window from his screenshots (one General page,
every dial on a Developer tab shown by Developer options, settled decision 64), made presets set draw
distance, Farseer, the seam fog and the automatic LOD target with Quality as the default and a first-run
prompt (decision 63), let the vanilla floor hold only L1 (decision 35), held the seam fog for 5 s at
login, and made Generate's Settings button unpause the game; it carries Session 116's review fixes. The
fast tier passes (27,056 assertions at 0.5.2-dev.52). Session 118 built the ModDB page (private tooling in `notes/moddb/`, G297). The stutter while exploring
is solved for him by the all-cores garbage collector, an opt-in switch on General (0.4.134, settled
decision 54), and the game's chunk thread rests when it has nothing to do (0.4.132, settled decision 53).

### Next development cycle: CPU cost that occlusion does not reach (NVIDIA cave captures, 2026-12-13)

Two RTX 3060 Ti frame captures in `TEST Logs/` from a cave: `frames-20261213-204402-3580270Z.json` facing a
wall (166 FPS, 6.02 ms) and `frames-20261213-204421-0229871Z.json` looking straight up (259 FPS, 3.86 ms).
The owner's call: the existing culling works, so press on; optimise this in the next cycle.

- **Culling works as on AMD.** Behind the wall the two-pass HZB leaves `vh:opaque pass1 color` 0.122 ms and
  `pass2 color` 0.026 ms on the GPU; Farseer's GPU span is 0.024 ms. Looking up, the frustum removes our CPU walk.
- **What is left is CPU cost that only frustum culling reduces.** Facing a wall the whole horizon is still in the
  frustum. Wall minus up: 2.17 ms of CPU in all, about 1.8 ms of it ours (our phases 3.45 vs 1.62 ms):
  `vh:lod farseer` +0.50 (one `RenderMesh` and six uniform sets per tile, `DrawSilhouettes` in
  `LodTerrainRenderer.Silhouette.cs`), `vh:lod opaque:collect` +0.29, `vh:prepare:walk` +0.24,
  `vh:lod opaque:pass1` +0.16, `vh:lod opaque:pass2` +0.10, `vh:lod opaque:encode` +0.07, water `other` phases +0.22.
- **Candidates:** batch Farseer tiles (per-tile values in a buffer, one multi-draw) so the cost is cut in every view;
  skip or coarsen Farseer and the far walk when the previous frame's depth pyramid shows the horizon hidden, without a
  synchronous read-back (settled decision 81, G341-G342: no read-back in default play).
- **Unproven reading:** the `vh:prepare` GPU span is 1.93 ms facing the wall (p50 1.59, p90 3.54) and 0.26 looking up,
  while its CPU parts total about 0.68 ms and AMD captures show it near 0. It is probably GPU idle time inside the
  span (the capture notes say spans can contain submission gaps), not real work; GPU work outside it matches the
  looking-up capture. Confirm before acting on it.
- **No matched AMD capture exists.** A wall capture at the same cave spot on the 9070 XT would separate the
  machine's CPU speed from our cost.

### What Session 165 left open (`0.5.5-dev.33`–`dev.35` — invisible vanilla-to-LOD seam & condensed logging)

- **Live smoke test of `0.5.5-dev.35`:** Verify `.dlhitch` stays off by default, `client-main.log` / `server-main.log` / `*-debug.log` are clean and concise (no per-send server console lines, no Dense Leaves `NullReferenceException` lines), `.dlinfo` / `.dlinfo full` work cleanly, and the seam stays invisible after removing `.dltaa solidseam`.
- **NVIDIA spot check (`RTX 3060 Ti`):** `0.5.5-dev.34`/`dev.35` pre-`discard` derivative hoisting has been human-verified on AMD RX 9070 XT only.
- **Optional low-priority polish (deferred by owner):**
  - Residual `~4.4%` broad water opacity/tint delta across the seam (`dRev = -0.044`, `dRGB = (-0.014, -0.006, -0.001)` in capture `20261218-071632-942-9a7880a7`, likely `WaterFoam = 1.6f` grain alpha in `lodsurfacefinish.fsh`).
  - Report-only audit note from Opus 5.5: `VanillaShadowShaderPatcher.cs:827` injects `dFdx(vhWorldPos)` inside `vhGroundFlash()` while line `1015` injects an early cutout alpha `discard` in `chunkopaque.fsh`; revisit only if lightning flashes show 1-px artifacts on vanilla cutout leaf edges.

### What Session 164 left open (`0.5.5-dev.32` — ZFar-normalized water shore foam & underwater murkiness)

- **Bright / shimmering water beds at certain angles (owner-observed on `0.5.5-dev.32`, G517 — primary follow-up):** Owner playtest confirmed the restored vanilla foam and murkiness look good overall, except at certain viewing angles the bottom of some water beds can appear bright or shimmer. Likely driven by `D24` perspective depth quantization (`~e² / (n · 2²⁴)`) now exposed at true vanilla murk/foam strength (and/or grazing-angle `fdepth - ldepth` quantization / `groundFog = clamp(fogAmount - 50.0 * groundMurk, 0.0, 1.0)` interaction when `groundMurk` steps between `0` and positive on distant/angled shallow beds). Capture paired `.dlwater depthscale on|off` screenshots (and `.dlwater shore paint` / `.dlwater murk off`) at the affected angles and distances to pinpoint whether the shimmer is in cached underwater murkiness, cached shore foam, or vanilla water, then evaluate a targeted distance/angle-aware mitigation (such as a smooth quantization floor or distance fade on cached depth-driven murk/foam) without regressing near vanilla fidelity.
- **NVIDIA & stacked-liquid spot check:** `0.5.5-dev.32` has not yet been playtested on NVIDIA (RTX 3060 Ti), nor have waterfalls / stacked-liquid views been explicitly checked under the restored vanilla `~0.429`-block `chunkliquid.fsh:85–86` discard threshold.
- **Non-blocking code-review follow-ups from Opus 5.5 & Astra 6.3:**
  - In `VanillaShadowShaderPatcher.OnAfterCompile`, when a shader received both shadow injection and water depth-scale patching and fails to compile, retry shadow-only before marking the shadow pass failed (currently combined compile failure falls back to untouched vanilla for both).
  - In `scripts/vanilla-shadow-check.py`, extract and execute the production `vhShoreGap` / 5-tap accumulation snippet from `lodfragmentinputs.fsh` / `lodsurfacefinish.fsh` directly rather than an inline copy.

### What Session 163 left open (`0.5.5-dev.31` — Distant AA M0–M6 complete; optional polish & owner check)

- **Live smoke check on `0.5.5-dev.31`:** Confirm one-time config upgrade on startup (preserves custom `Reach = 19.5`, upgrades untouched `0.97 / 1.00 / 0.50` once to `0.92 / 0.70 / 1.00` and logs the migration) and confirm `.dltaa compare legacy` vs `current` matches the `dev.30` look.
- **Optional owner design calls (non-blocking P3 from Opus Round 14):**
  - Confirm whether `Still` (`0.99`) anchored at `120 FPS` counts as an accepted change in meaning (owner already played and approved it as-is).
  - Confirm whether the promoted internal constants (`12/8 px/s` turn-nudge thresholds, `0.5` ratios, ramp times, probe `1.05` depth ratio and `18`-tap cap) should stay fixed internals or later be exposed on the Developer tab.
- **Deferred optional cleanups (P2/P3 from Round 14):**
  - Extend `scripts/taa-check.py` `promoted-m6` vs `adaptive-probe-120 @ 0.70/0.35` parity check from rounded aggregate metrics to raw framebuffer comparison if desired; optionally remove dead non-motion `LodTaaAdaptiveState.Step()` helper or keep for unit tests; isolated GPU timing of the final `flags = 31` probe path remains unmeasured (owner-waived).

### What Session 161 left open (`0.5.5-dev.25` — `< 10 s` achieved; §7 verification matrix queued)

- **Full-range verification matrix (`PLAN_FASTER_CACHED_JOINS.md` §7):** Run a `VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1` 32,768-block live capture plus the §7 checklist on `0.5.5-dev.25` (native / 144 / 60 / 30 FPS caps, active integrated savegame import, another world, quiet rejoin, 180° turn, flight, saturated 2,100-block A–B–A teleport, pause/resume/minimize/leave).
- **Low-priority P3 polish (from Opus `dev.25` review):** Cache the small per-frame `RefreshSeasonalState` closure delegates on `LodTerrainRenderer` fields if desired for strict G257 zero-alloc hygiene; decide whether to keep or remove the test-only `LodTintRegistry.RefreshDue` helper.
- **Deferred optional phases (`PLAN_FASTER_CACHED_JOINS.md` §6):** `LodBlockClassificationCache` pre-warm, Piece D quarter-completion tie-breaker, Phase 5B direct descent, and Phase 6 disposable geometry cache remain deferred (not needed after hitting `9.4 s` total / `+8.6 s` after control in `dev.25`).

### What Session 159 left open (`0.5.5-dev.17`)

- **Cold block-classification pre-warm investigation (optional, to push ordinary join closer to 5–10 s):** In `dev.15`–`dev.17`, `0→600` meshes ran ~3× slower than `600→1,579` alongside `295–375` cold-item single-admit frames (`FrameLoadInstallColdYields`). Measuring cold vs warm install timing (or pre-warming `LodBlockClassificationCache` safely without extending the loading screen) is the cheapest candidate before considering larger hierarchy changes.
- **Deferred optional phases (owner-approved deferral):** Piece D (immediate-child quarter-completion tie-breaker in `LodRadialDemandPlanner`), Phase 5B (direct descent with conservative coverage proof), and Phase 6 (disposable finished-geometry side cache) remain deferred unless separately owner-approved.
- **Low-priority P3 follow-ups from `dev.16` review:** Separate discard timing from `FrameLoadInstallCost` on jump frames if jump-frame install p95 ever matters; storage-side unread FIFO skip remains unneeded (`0` queued storage reads observed across all 4 live teleports in `dev.17`).

### What Session 158 left open (`0.5.5-dev.8`)

- **Dedicated-server multiplayer soak:** Exercise `ServerLiveDedicated` (`6 MiB / 2 ms`) and concurrent remote-client assist delivery (`8 sections/s` per player) during a full direct savegame import on a live dedicated server.
- **Cold-cache spinning-HDD check:** Measure whether Y-major chunk lookups become seek-bound on a cold spinning hard drive.
- **Owner's local server config:** Reset local `ModConfig/dodenslandscapes-server.json` `DirectImportColumnsPerSecond` from `256` back to the shipped default (`64`, with `4×` paused boost to `256/s`) before a `0.5.5` release soak.
- **Low-priority P3 polish (from Opus `dev.8` review):** Tighten `SectionSnapshot.ColumnRuns` (`LodWorker.cs:123`) from `Span<ulong>` to `ReadOnlySpan<ulong>` and add a `SectionSnapshot` immutability assertion alongside `MipJob` in `DirectImportChecks.FrozenTerrainArrays`.

### What Session 157 left open (`0.5.4-dev.71`)

- **OptiTime notice button not yet clicked in play:** confirm that **Turn off OptiTime shaders** runs `.optitime shaders off`, OptiTime confirms it, and the notice stays away after a client restart.
- **Optimum client fork compatibility (parked by the owner, 2026-12-12; reopen only on his go-ahead):** the private brief beside the repo (`..\optimum-ring-brief.md`) holds the evidence and sources. In priority order:
  1. A foreign startup GL InvalidOperation switched off required paths for the session on `dev.66` (water, the readiness mask, indirect drawing). Retest on `dev.68` or later under Optimum with GL debug off.
  2. Missing seam-band textures.
  3. The cut-off cloud precipitation footprint and the letters inside it. The suspected cause, unproven, is a wrong texture read, possibly from GL state left by Optimum's Skia GPU GUI backend.
  4. The empty handoff ring, which no longer reproduces (G483).

### What Session 156 left open (`0.5.4-dev.68`)

- **Owner playtest before promoting `0.5.4`:** Run `0.5.4-dev.68` in game (required by `docs/RELEASING.md` before promoting to `0.5.4`):
  - Paired `.dlhitch` on a warmed stationary scene (confirm zero regression in frames held `>= 10 ms`) and sustained streaming (price `LodGpuArenaBackend.Upload`'s drain + post-check `glGetError()` calls during heavy streaming).
  - Optional spot-checks: resize window after 30 s (confirm distant TAA stays on), toggle GPU cull off/on (confirm cached terrain stays active), test the `dev.67` login notice if OptiTime is enabled, and skim `client-main.log` / `server-main.log` through a player/admin's eyes (`docs/RELEASING.md` §4b).
- **Pre-`0.5.4` player-facing docs:** Update `README.md` (which still carries `### Far weather in 0.5.3-dev.42` saying Far Clouds is opt-in) and review `modinfo.json` / ModDB cards before publishing `0.5.4`.
- **Optional post-`0.5.4` cleanup (deferred unanimously by Sol & Opus):** Consolidate the six already-working pass check windows onto a shared `LodGlCheckWindow` struct; revisit Harmony `Use()`/`Stop()` hook hardening inside packed submissions / `SilhouetteFog` `prog.Stop()` only if live `client-debug.log` evidence shows need.

### What Session 155 left open (`0.5.4-dev.66`)

- **Optional GL Debug cleanliness (low priority, non-blocking):** NVIDIA GL Debug Mode logged `DebugSeverityMedium DebugTypeUndefinedBehavior` shadow-sampler depth-compare notices for ~4 s right after join (`21:38:36–21:38:40`) and 6 lines immediately after `.reload shaders` (`21:42:38`), then `0` for the rest of the session (not GL errors; silent with GL Debug Mode off). Clean up only if we want zero medium-severity GL Debug notices during startup/reload.
- **Deferred design choice (separate visual scope):** Decide whether evicted patched vanilla shaders (`instanced` id `123`, `entityanimated` id `72`, explicitly excluding `ShaderPrograms.Standard` for sun/moon) should move to object-keyed `Use()` hooks so they also receive live terrain/cloud shadows.

### What Session 154 left open (`0.5.4-dev.65`)

- **Cross-GPU verification (`dev.66` confirmed clean run on NVIDIA RTX 3060 Ti):** Baseline stability, shadows, indirect water, and shader reload verified clean on RTX 3060 Ti (`dev.66`); only targeted storm/sunrise visual spot-checks (rain tufts + weave, darkened rain clouds, sunlit storm tops) remain if desired during normal NVIDIA play.
- **Optional telemetry & low-priority polish (only if noticed in play):**
  - Paired `.dlframe 10 gpu` on `dev.65` (clear sky vs dense storm) to confirm the 4-corner bilinear lookups in `RainClouds` and optical-mean cloud top shading add negligible CPU/GPU cost.
  - Non-blocking Opus P3 notes from `dev.65` review: optional `RainClouds` inner-edge `0.18 * x` base-step smoothing (`max(refContaining, bilinear(ref) + bilinear(extra))`), `MathF.Round` in `ToTarget`, and `Describe()` status line for the optional `cloudvolumetric.fsh` patch (`vhUnpackRainLift` rename done in `dev.71`).
  - Non-blocking Opus P2/P3 notes from `dev.63` review: if any inner storm-edge twinkle or `24–48` block cloud-base kink appears with `Rain shaft weave`, widen the interior distance ramp or `smoothstep(24.0, 96.0, below)`.

### What Session 153 left open (`0.5.4-dev.60`)

- **Follow up on *"mostly"* from `dev.60` live sunrise playtest:**
  - Confirm whether flat lit ground at `1.5°–2.5°` shows any grazing-angle self-shadow acne streaks (if so, add CPU-precomputed slope-scaled `vhLodShadowBias` in `VanillaShadowShaderPatcher.cs` and `lodsurfacefinish.fsh` so flat ground stays clean without peter-panning vertical tree trunks).
  - If close foreground trees (`< 30` blocks, inside vanilla `shadowMapFar`) still miss shadows in any sunrise condition, inspect `.dlshadows probe` output (`fogPenalty`, `sunL/moonL`, `appliedFloor`, `boundLowSunFloor`, `liveCascades`, `shadowRangeFar`).
  - Check whether near forested ridges (`< 512 m`, drawn by `vhLodShadowMap`) read too hard beside `dev.58`'s soft distant-ridge sun-disc penumbra; if so, evaluate blocker-distance-aware softening for `vhLodShadowMap` without capping with bare-earth `vhHorizonShadowMap`.
- **Localized rain live verification (`dev.59`):** Confirm sunlit dry valleys stay bright and shadowed while standing inside rain with Far Clouds ON across midday and sunrise/sunset. Optional future enhancement: localized rain lighting and shadow decoupling when Far Clouds is off.
- **NVIDIA RTX 3060 Ti check:** Confirm `dev.55`–`dev.60` shadow shaders and GPU harnesses on NVIDIA.

### What Session 152 left open (`0.5.4-dev.54`)

- **Ocean-shore check with `WaterSeamStripBlocks > 0`:** confirm `oceanityHits > 0` at a real ocean shoreline (owner's test config had `WaterSeamStripBlocks: 0`, so wave-reach gating skipped 100% of lookups).
- **NVIDIA RTX 3060 Ti check:** confirm `dev.53`–`dev.54` indirect water path and `scripts/frost-shader-check.py` on NVIDIA.
- **Minor log polish (Opus Round 6 nit):** if a water section ever exhausts `MaxTransientMirrorRetries` and enters `waterArenaFailed`, distinguish the preflight log wording from a transient gap (noting `.dlwater indirect off`).
- **Remaining minor CPU slices (only if further CPU budget is ever needed):** `vh:lod opaque:collect` (`0.100 ms`), `vh:prepare:walk` (`0.096 ms`), `vh:lod farseer` (`0.068 ms`), `vh:lod opaque:pass1` (`0.062 ms`), and the two indirect water loops (`0.056` + `0.052 ms`) — total `vh:*` CPU is now ~`0.75 ms` with no single dominant spike.

### What Session 150 left open (`0.5.4-dev.50`)

- **Deferred seam-sync visual follow-ups (`dev.48`–`dev.50`):** Under-canopy/overhang sky-light frost attenuation (`1 - pow(2*sunlightLevel, 10)`, needs sky light stored in `LodSection` / `LodBlockLightTiles`); leaf `perTreeOffset` (`±4` columns on autumn canopies); mip gradients on crossed plants/leaf clusters/twigs (`vhFaceAxis >= 4`); checking whether vanilla's colour-map atlas offsets align mod 8; and deciding whether seam sync should also run when the `SeamBand: false` preset is used.
- **Stage C edge verification (`dev.47`):** dedicated spawn-ring 1-day walk-away hold test (join, wait > 2 s, fly away, confirm spawn holds captured state for >= 1 game day) and real multiplayer calendar-sync latency against `JoinBaselineGraceMs = 1.5 s`.
- **Tint slot occupancy measurement (deferred 64-slot guard):** read the live slot count from `.dltint` or the client log after visiting fruit trees in every state; only build a share-approximation ceiling if real occupancy approaches ~56 of 64 slots.
- **Rain/fog/dusk shadow check in game (`dev.44`):** confirm next time heavy rain or thick fog hits open flat vanilla ground that no ghost shadows slide with the camera.
- **Deferred low-priority polish (`dev.45`, Sol Round 3):** `wildvine-static` (level 0 only) still borrows `PlantTintFallback` rather than `SlotFrostableUnmapped`; evergreen blossom and ripe-fruit untinted shares remain unfrosted in mixed crowns (sub-pixel at cached distance).
- **NVIDIA:** `dev.44`–`dev.50` (including `frost-shader-check.py`) not yet verified on the RTX 3060 Ti.

### What Session 149 left open (`0.5.4-dev.43`)

- **Partly played:** dev.43's fruiting trees look right after a visit (owner, 2026-12-05). Not yet seen: a tree in
  blossom walked away from, one stood by for a while then left, and the hold ending a game day later.
- **Shots wanted:** twig cards, blossoms and branch bars against vanilla; winter to spring; the level-0/level-1
  hand-off, where coarse levels keep the captured look (seasons there only if the shots show a jump).
- **Accepted limit, not measured:** a tree that changes in the second before the draw edge shows its previous look
  until its capture and mesh land.
- **Never compared in game:** the prepared-climate temperature against a direct query at a real tree.
- **Small:** the reddish trunk in the owner's `2026-12-04_19-19-00` shot; the settings tooltip still describes bare
  trees as before dev.38; a packed twig-card seam case in the GPU harness (Sol).
- **Later, if the owner asks:** stamp all terrain in `SeenDay` (`LodSeenDays.WholeColumn`), e.g. for distant crops.

### What Session 148 left open (`0.5.4-dev.34`)

- **Not human-tested:** dev.33 and dev.34. Lake ice: does distant ice still stand out white, or read too grey beside vanilla's (expected about 85/91/91 against 92/110/110)? If too grey, blend a water tint (agreed with Sol). Fruit trunks: different species in different barks, close to vanilla's (the owner's 2026-12-03 19:52 pair); bark texture at the vanilla edge; no trunk standing above its foliage or drawn black.
- **Two-page atlas:** the bark reservation is source-traced only (the owner's atlas is one page). On the RTX 3060 Ti machine, read `client-debug.log` for `Fruit tree bark <variant>: ... atlas page N, texture slot S` and the startup line's "fruit tree barks reserved".
- **Not tried live:** a 0.5.3 client against a dev.34 server (expected: trunks in the bark average, held by a fixture).
- **Mod fruit trees** with bark outside a `fruittree` folder are not reserved early; on a two-page atlas they may keep only their colour.

### What Session 147 left open (`0.5.4-dev.32`)

- **Not human-tested:** dev.31 and dev.32, and no affected ModDB player has tried them. On a heavy modpack, look in the
  server log for "has not answered for", "answering again; previews resume" and "previews were dropped by the engine"
  lines, and check that silhouettes keep filling in after a pause.
- **The third ModDB report's freeze** (no new chunks, "Host not responding", a 2.5-minute exit) is unexplained; ask for
  a server log with dev.32. The pause line lists what was outstanding when silence began.
- **Engine peek-queue growth on very slow packs** (past about 75 s per preview, about 8 an hour at 90 s by estimate):
  if logs show it, bound all submissions while expired attempts are unresolved (Sol's suggestion).
- **Small, deferred:** a late answer does not cancel its retry (one wasted preview after 5 minutes); the drop log line
  can announce retries that cleanup then releases; `Checked` allows one re-check per candidate lifetime.
- **Owner decision:** `ProbeNext` marks a column `attempted` before taking the tile claim, so a tile's other lattice
  columns are skipped while its first probe is out, until the player re-centres (pre-existing).

### What Session 146 left open (`0.5.4-dev.30`)

- **NVIDIA:** dev.21-dev.30 not yet seen on the RTX 3060 Ti.
- **What exposed the feet-based back-face test in dev.28 (closed in Session 150):** byte-for-byte inspection of `dev.26`–`dev.29` commits and zips confirmed no code change altered ordinary terrain top-face encoding, clustering, `vhRecordOrigin.y`, `bandSinkBlocks`, or `vhFace == 1u && vhPlaneY >= 0.0` (unchanged since `0.5.3-dev.56`). `dev.28` only widened the symptom slightly on sub-blocks inside `(feet + 0.0625, eye)`, and its AMD slowdown plus active chunk import made the narrow ~1.6-block cache-owned slice far more likely to appear on plain terraces. Already fixed by `dev.30` (decision 135, G436).
- **Not human-tested:** dev.30 in third person beside a cached wall; the shader-table growth (dev.27) with a real shader-heavy mod list; sub-block shadows at low sun.
- **Deferred by review:** stacked slab cells in one run at a chunk plane (dev.24, none found in the sample); per-face tiling, underside UV parity and the redundant final modulo in the band shader's tile selector (dev.25).
- **GitHub issue 2:** fixed in dev.22; no reply posted. The owner replies himself; offer a draft.
- **Not covered:** another mod's wildcard glacier texture after baking (G427) stays at its paint. (Lake ice: built in dev.33, Session 148.)

### What Session 145 left open (`0.5.4-dev.20`)

- **`.dlexact audit` reports `hidden with nothing drawing` (`122` at `96` render distance, `12` at `32` render distance) despite no visible terrain holes:**
  - Observed live by the owner on `0.5.4-dev.20` (visual check passed: no hillside seam holes seen).
  - Investigate in `LodTerrainRenderer.LogCoverageAudit` (`overOwned` classification) what category of chunks accounts for these cells: e.g., underground cave/buried chunks with zero mesh parts or `Hide` set (where `AllPoolGroupsDrawGround` returns `false` while `mask.IsReady` is `true`), `chunk.Empty` cells whose mask exclusion was stale, or newly uploaded/evicted border chunks. Determine whether the audit predicate should distinguish underground solid-occluded chunks from true seam exposure or whether ownership should be cleared on those cells.
- **Cross-GPU & skip telemetry check for `0.5.4-dev.20`:**
  - Verify `0.5.4-dev.20` (and `VanillaOwnedDrawsSkipped` remaining non-zero after the `CanSkipSectionByPublishedMask` air-cell fix) on NVIDIA RTX 3060 Ti as well as AMD RX 9070 XT.

### What Session 144 left open (`0.5.4-dev.19`, deferred for later)

- **AMD RX 9070 XT `400–1290 ms` `end` (`SwapBuffers`) spikes during initial ~2-minute fill-in (`.dlhitch` on `dev.19`, `2026-12-02` `11:50:58–11:53:02`):**
  - Owner logged 3 manual `.dlhitch` reports showing 7 major `end` (`SwapBuffers`) stalls: `1008.0 ms`, `438.7 ms` (very next frame), `389.3 ms`, `789.3 ms`, `1289.8 ms`, `444.5 ms`, and `469.8 ms` (plus one unrelated `122.0 ms` `doneMTT` vanilla `/time set` + WorldEdit spike). Once initial fill-in settled (`11:53:09–11:54:39`), 90 seconds / 2,031 blocks of flight ran at `318–328 FPS` with **0 frames > 50 ms** (worst `20.7 ms`).
  - Logs ruled out .NET GC (`3–7 ms` max during `.dlhitch` windows), mod C# CPU phases (`0` phase hitches `>= 25 ms`), timed GPU passes (`opaque <= 1.368 ms`, `water <= 0.196 ms`, `cull <= 0.053 ms`, `TAA <= 0.205 ms`), screenshots (0 taken), ReLive replay saves (saved at `11:54:12`, after all spikes), and `seam-fog` publish alone (absent on 3 of 7 spikes). Not seen on RTX 3060 Ti logs (0 `end` spikes `> 200 ms`).
  - **Quick live A/B checks when resuming:** Test Borderless Windowed vs Fullscreen, toggle off AMD Adrenalin overlay / ReLive Instant Replay, and run `.dlframe 10 gpu` during the first ~90 s right after joining to separate an untimed GPU pass spike from a driver/swapchain stall.
  - **Code-side suspects to audit (with 3-AI collab):** `LodGpuOpenGlArenaBackend.Upload()` (`VintageHorizons/src/Render/Gpu/LodGpuArenaBackend.cs`: `GL.BufferSubData` into active in-flight 8 MiB `ClusteredPacked` SSBO pages + synchronous per-upload `GL.GetError()`) and per-frame buffer orphaning in `LodGpuPackedDrawBackend.Stream()` (`LodGpuPackedDrawBackend.cs`), plus adding lightweight per-frame hitch attribution noting whether an arena page allocation, `BufferSubData` upload, or shadow/fog rebuild ran on an `end`-spike frame.
- **Minor background diagnostics spotted in `dev.19` RX 9070 XT `client-debug.log` (not the 400–1290 ms cause):**
  - `delayed GPU pass` logged `8845 time-query target conflicts` in the GPU timer query ring — inspect query-ring contention/skipping when convenient.
  - `unnamed thread 12280` continuously allocates `~30 MB/s` of `Vec3d` (matches Session 126's cloud-thread observation; verify whether any new work contributes).
- **Cross-GPU & multiplayer live verification remaining for `0.5.4-dev.19`:**
  - Live RTX 3060 Ti visual and `.dlframe 10 gpu` verification of `dev.18`–`dev.19` (refined `10*k + 0.25*k^2` rain lattice and `dev.19` upper-mountain shadow handoff).
  - Early-Z (`.dlprepass earlyz on|off`) A/B measurement on AMD RX 9070 XT (measured `0.0%` on RTX 3060 Ti driver 621.01 in `dev.9`).
  - Live multi-client `0.5.3` server-assist v5->v4 transcode stress test (`3.95 ms/section` offline on background reader thread).

### Unified shadows, Horizon Mountain Shadow Map, and weather-free seam lighting (Session 132; dev.60 accepted visually, dev.61 unplayed)

- **Rain-edge lighting on dev.61 (unplayed):** Fly into and out of a localized vanilla rain shower and confirm neighboring
  sunlit valleys stay bright, mountain and tree shadows stay crisp outside the rain cloud, ground beneath thick rain clouds
  darkens cleanly without double-darkening or fake sun shadows, and caves (`blackfogincaves`) plus sunrise/sunset transitions
  stay natural.
- Localized rain lighting and shadow decoupling with Far Clouds off could be fleshed out later.
- **Occasional forest-flight hitches:** Owner noted a few major hitches during dense-forest flight on dev.57; if they still
  appear on dev.61, capture `.dlhitch` logs to isolate the phase.
- **Low sun (sunrise/sunset) across the seam:** Check the handoff from the 3D shadow map to the Horizon Mountain Shadow Map
  below `MinSunY` (0.03) and the sunrise/sunset `steadyWeatherBlend` ramp.
- **Portability:** Verify patched vanilla world shaders (units 10..15), the packed Z-prepass, the `2048x2048` 3D shadow
  map, and the `1024x1024` Horizon Mountain Shadow Map on an NVIDIA GPU.

### Ground under far weather and the water handoff (Session 130)

- **Wet ground (decision 94):** owner "Looks good" on dev.43. Not yet judged: strengths 40/45/40%, snow and hail ground,
  the dials' place on Developer > Haze. Cost unmeasured. Not on Farseer silhouettes or water.
- **Water handoff (decision 95, G366):** owner "Looks much better" on dev.44. Unverified: whether the game draws rain
  particles between OIT 0.365 and 0.38, which would leave part of the veto; NVIDIA.
- **DocCheck (G370):** two git-ignored notes from Session 128 hold personal paths and fail its publication check.

### Weather acceptance on dev.42

- **Natural storm route.** Use the same view from outside, across the edge and inside the storm. Check cloud separation,
  precipitation depth, cloud-base attachment and the transition to vanilla particles while moving. Include a look from
  above and an oblique sun angle to confirm shadow placement. Verify rain, snow and hail read distinctly and the cloud
  and rain handles set independent reaches. Check that the import notice stays dismissed after restart.
- **Weather accuracy.** At a clear point, a storm edge, a valley and a ridge, compare `.dlclouds here` with the live
  particles and the diagnostic cells. Compare client-only and assisted climate, and check restart and rejoin. Try finer
  25-block edge sampling if these comparisons show a useful case. The shipped field still uses 50-block cells.
- **Frame time.** The isolated ridge benchmark met the 2.2 ms recovery target. For the remaining A/B work, let terrain
  finish filling and keep the same view and settings. Use `.dlclouds shadows on|off` with Far Clouds enabled to measure
  the full shadow cost. Pair `.dlframe 15 gpu` captures with `.dlclouds rain off` and `on` in a dry view, a heavy storm
  in view and an inside-storm view. Use `.dlhitch` for worst frames. Price terrain shadows separately by comparing
  `terrainshadows 0` with `0.6` and `smallshadows 0` with `1`.
- **Portability.** Check the ordered volume and shadow projection with another GPU and in sustained play. Current evidence
  includes offline shader fixtures and ridge timings on one AMD GPU.

### Earlier weather and lighting verification debt

- **Distance haze (dev.20) is unplayed.** Ask for the look at midday, sunset and night, whether 60% at 3 km suits, any line
  at the vanilla edge or where cached terrain meets Farseer, and whether the seven-tab Developer strip fits. Not done: haze
  that thickens in rain or fog, as in the owner's stormy reference scene, without following the player's own weather (G355).
- **The line at vanilla's edge under a cloud shadow** (owner's 18:21 shot, dev.15): dev.16 gives way by the player's own
  cover, resting on the game dimming the whole view under that cloud. Unconfirmed. The full answer would be cloud shadows
  on vanilla terrain itself (patching the game's terrain shaders, which the owner allows "to sensibly fit").
- **Low-sun speckle:** terrain shadows at a grazing sun may stripe voxel slopes (dev.19 is their first real low-sun test).
- **The fast tier's count on 1.22.7 varied** on single runs (27,300-27,504 against 27,607, 0 failures, full on rerun);
  find which group runs fewer assertions sometimes.
- **The seam fog without its dither (dev.12):** the owner looked at the fog closely through dev.70-dev.80 (Session 135)
  and named the edge shimmer (G385) and slope stripes (G386), both fixed, but never a splotchy shimmer. Not asked
  directly; close it if he confirms.
- **Far climate:** unverified on a dedicated server, with a second player, and on a world with the base game's own generator; the server's
  minute line in `server-debug.log` says what it generated and matched.
- **Far Clouds' default (off) and cost on a weaker machine;** the game's cloud thread allocates 22-33 MB/s of `Vec3d` on the
  200-tile grid (gen0 pauses at most 3 ms on his machine). Terrain shadows, haze and the steady light work without Far
  Clouds; rain clouds, rain shafts and cloud shadows need it.
- **The `.dlhzb` wording fix** listed under Session 125 below is still not done.

### From the owner's reference screenshots (2026-11-17)

Paired shots of the look he wants beside ours (2026-11-17 16:13-16:58 in `Pictures\Vintagestory`; a side-by-side crop
in the git-ignored `notes/`). Distance haze and terrain shadows are done (Session 127, decisions 87 and 89). Still open:

- **Speckle on far slopes and trees:** ours sparkles like static where theirs is smooth. Haze may hide part of it; the
  rest is our own smoothing.
- **Overcast sky:** ours shows streaks fanning toward the horizon and a bright white strip behind far mountains; theirs
  is smooth.
- **Ambient occlusion** (creases, gullies, forest floors darker whatever the sun): the fine height map could give a soft
  version cheaply, so small terrain still reads under overcast when sun shadows are gone. Offered, not asked for.
- **Speed is ours to keep:** in the same rainy scene they ran 159 FPS average (111 low), we ran 248 (193).

### Reported after 0.5.2

- **Generate looks like it slows down mid-run** (owner, 2026-11-06; logs read, nothing changed). His run: 8,497-column
  circle, 47 tiles, queue target 120, world `71c0c6af` with Watersheds 7.0.4, TerraPrety, BetterRuins and others; stopped
  at 4,674 columns when he logged out (13:09-13:30, his own pause 13:28-13:29 excluded). Measured from the 5% steps and the
  silhouette line's 30-second column count:
  - Steady about 4.0 columns/s overall: 4.4/s for the first half, 3.7/s for the second. No collapse.
  - One real stall, 13:16:55-13:17:55: the engine completed nothing for about a minute while its queue sat at 195/120.
    Our side was idle by design (EngineQueue gate) and kept saving about 9 sections/s. No dungeon, save, overload or
    pause in that window. Suspected Watersheds, unproven: it warned "Chunk cache thrash detected ... resident budget is
    below the generation working set" at 13:20:34 (about where the slower half starts), took 8.4 minutes to its first
    chunk, holds a 671 MB database for this world, logs nothing of its own work and has no cache-size setting.
  - **Our part, cheap:** the status line's speed and ETA use only the last 60 seconds (`LodWorldGenJob.Snapshot`), so
    the one stall swung the ETA 14 -> 79 -> 17 minutes. Base the ETA on the run's average (excluding pauses) and say
    plainly when the engine has completed nothing for a while.
  - **Telemetry:** log every 10 seconds the columns completed, engine queue, kept columns and gate, so stalls and tile
    boundaries show exactly. At each tile boundary the job waits for its kept columns and their durable rows
    (`BoundaryGate`); the engine queue read 0/120 at 13:19:17, cost unmeasured at 30-second resolution.
  - **To settle the cause:** a headless A/B on a copy of the world with and without Watersheds over the same area
    (standing test-server permission; about 30-40 minutes). Reporting to the Watersheds author is the owner's call.

### What Session 125 left open

- **Crops drawn from several layers** use a late-inserted picture (G343) and may show as flat patches on two-page atlases;
  not seen. Their layers are only known once the server sends the block list, after `AssetsLoaded`, so decision 80's route
  does not reach them as it stands.
- **`.dlgpu off` then `on`** left cached terrain undrawn on the RTX 3060 Ti until the next session; it works on AMD. A
  diagnostic command, not investigated.
- **The depth pyramid stays on: settled 2026-11-06.** Owner A/B on 0.5.2 (AMD, standing still): `.dlhzb off` took about
  340 FPS to 230, about 1.4 ms a frame, against the pyramid's own ~0.04 ms. The "0% hidden" this line used to quote came
  from the shadow classifier, which tests one bedrock-to-top box per section; the real cull tests 16 fitted cluster boxes
  per section, and the classifier read 0 even on 2026-08-25 when the live cull removed 26.5-33% (Session 52). Offline,
  `hzbfield` on his cache hides 74% of far clusters at eye height, 54% at +10 blocks, 30% at +30, 9% at +80. No per-piece
  live percentage was logged: the counters arm only after typing `.dlhzb on`.
- **`.dlhzb` wording is misleading; fix in the next build (owner, 2026-11-06; not worth a build of its own).** The command
  description and its on/off reply say "Measurement only; hides nothing", "off by default" and "nothing reads the result
  yet", but the pyramid is on by default and `.dlhzb off` turns off the real cull and the near/far split with it. Say that
  off stops culling distant terrain behind hills, and that `on` also starts the measurement counters (which read back from
  the card). The `GpuCullEnabled` and `DepthPyramidEnabled` source comments say off by default too. Session 125's
  "`.dlhzb off` lowered the spikes most" was also a culling-off test.
- **The shadow classifier measures the wrong unit.** It should test the cluster boxes the cull uses, or be retired in
  favour of the live counters; its whole-section figure says nothing about what the cull removes.
- **`hzbfield` gained a cluster column and `--lift <blocks>`** (2026-11-06, uncommitted until the next build commit).
- **Leaf pictures outside `block/plant/leaves`** and bushes without a `leavescenter1` sheet fall back to the late insert.
- **Mod page link:** fixed in 0.5.2. `modinfo.json` pointed at the slug address, which 404s; it now names
  `/show/mod/75034`. (An earlier line here said the ModDB page still said Ultra; it never did.)

### What Session 124 left open

- **Quality's level 0 at 1 px** (928/1248/2496/... at 1080 rows): its +0.5 ms was measured on his hand-set
  960/1536/2496/4096/8192/16384, not the built rule. The presets were played through dev.33-dev.52.
- **Performance's 1% lows** at the valley went from 2.7 to 3.4 ms with the free switches on, on 20-second measures; watch it
  in play before acting.
- **No GPU/CPU split:** `-GpuStats` wrote nothing, so costs bound by the graphics card may read free on his RX 9070 XT. One
  machine, one world, view distance 32.
- **Far Biome Colors' look** was never compared at a biome edge 1-3 km away inside known climate (G337).

### What Session 123 left open

- **Water, not looked for:** far shore foam shimmer while moving; vanilla's weak-foam flag (bit 28 halves its brightness)
  was not found set; one scene read cached shallows 20% brighter than vanilla at unmatched depths.
- **With terrain off** a faint rim around water stays on the sky; it is the engine's sky and clouds reading the quarter
  image, as they do for vanilla's own water.


### What Session 137 left open

- **NVIDIA verification for dev.93–dev.95:** Confirm two-pass temporal HZB, pure-solid L1+ shaders (`lodterrainpackedsolid*`),
  and OpenGL sampler objects (`linearClampSampler` / `linearRepeatSampler`) on an NVIDIA GPU.
- **Further opaque LOD optimization candidates (optional, not yet started):**
  - `vh:opaque pass2 color` took `0.066-0.126 ms` on stationary frames in the 3-scene captures; check whether that is empty
    multi-draw batch overhead (issuing Pass 2 draws with `MultiDrawElementsIndirectCount` or skipping empty batches) or
    clusters oscillating under TAA jitter / `2x` vs `1x` HZB bias.
  - Further fragment/prepass cuts if desired: split L1+ solid lighting/shadow work by distance, or test skipping the
    depth prepass on pure-solid batches when two-pass temporal HZB already draws front-to-back.

### What Session 141 left open

- **NVIDIA RTX 3060 Ti flickering shadows:** owner confirmed `0.5.3-dev.107` runs on the NVIDIA card but exhibits
  flickering shadow issues; investigate on NVIDIA (check shadow map depth/bias/sampling, `VanillaShadowShaderPatcher`,
  and sampler object interaction on `GL_DEPTH_COMPONENT` / `sampler2DShadow`).
- **Shallow distant water moiré shimmer (pre-existing):** owner captured `Vintage Story_replay_2026.11.24-01.30.mp4`
  showing angle-dependent moiré shimmer on 1–2 block shallow distant lakes (audited Wave 2 diffs: water shaders and
  water depth were untouched). Isolate via `.dlwater foam 0`, `.dlwater texture off`, and `.dltaa off` at that angle
  when polishing water.
- **Optional Pass 2 indirect-count compaction:** `vh:opaque pass2 color` sits at `0.072 ms` (`4.9%` of opaque);
  `GL.Arb.MultiDrawElementsIndirectCount` remains an optional future micro-optimization if chasing `<0.04 ms`.

### What Session 140 left open

- **Owner's look:** dev.101 in game: the short names and cost words in their columns, the bar's lanes, Rain greyed while
  Clouds is off, the version label.
- **Cost words** for Clouds (Minimal), Rain (Low) and Shadows (Low) are provisional; price each preset whole with clouds,
  rain and shadows (as Session 124 did) and small shadows alone.

### What Session 139 left open

- **Not built:** cloud inside the seam fog's box (high mountains raise it into the cloud layer) does not hide the fog; the
  fog's shade is one value per pixel at its average depth.
- **Unmeasured:** the fog's cost above the clouds with its cloud march running; NVIDIA.

### What Session 138 left open

- **Seen:** from above the clouds, cloud hides our bolts (owner, Session 139: "They do. Perfect.").
- **Not seen yet:** the bolt entering the cloud at the bright ball from a low angle, the game's bolts with the ball.
- **Not built:** rain between the camera and a bolt does not dim it; the game's own bolt line is not hidden by cloud; the
  game's fallback per-tile cloud pass has no ball; where a cloud's underside undulates above the cloud level, our bolt
  stops short of it.
- **Unmeasured:** the bolt shader's cloud march (up to 160 cloud-map reads per bolt pixel) while a bolt is lit; NVIDIA.

### What Session 136 left open

- **Not seen yet:** a bolt hidden behind a hill (he found it hard to frame); hill shadows from a bolt in a natural storm
  (dev.91); dev.92's defaults (version and defaults only).
- **Not built:** rain between the camera and a bolt does not dim it (cloud does since dev.98); the game's fallback cloud pass (with the
  ordered volume off) still lights whole tiles; thunder is not directional; vanilla ground under torches or lamps catches
  less glow than it should; individual objects cast no lightning shadows (only land and forests, from the height map).
- **Unmeasured:** NVIDIA for dev.82-dev.92; GPU time while a bolt is lit.

### What Session 135 left open

- **Lighting every face** ([plan](plans/PLAN_DISTANT_LIGHT_EVERY_FACE.md)): ask the owner its open questions (tall walls,
  light inside leaves, the memory cap, a forced re-sweep) before build 1.
- **The fog on a weaker card:** sparse march saves about 15% of the march on the owner's RX 9070 XT, where every foggy ray
  runs at once (G388); on a card that queues its rays it should save more. Unmeasured; so is NVIDIA for dev.70-dev.81.
- **The fog's look after dev.76-dev.78:** the owner said sparse looked the same as off in dev.74 and reported no square
  cut-offs at fog edges after the tile builds, but no look check of dev.76-dev.78 was reported, fast turns included.
- **dev.81** is unplayed; it is dev.79's source with a new version.
- **Run-to-run noise** at the owner's spot is about 0.01 ms per fog pass; compare captures from one session where possible.

### What Session 122 left open


- **Distant Lights on NVIDIA:** compiled and ran on the RTX 3060 Ti in Session 125; the night glow was not looked at there.
- **Limits accepted for now:** top surfaces only, so roofs and treetops stay dark and ground under trees records nothing;
  a wall takes the light of the ground at its foot; cached water is unlit (the owner asked on 2026-11-23 for every face
  lit as the game lights it: [plan](plans/PLAN_DISTANT_LIGHT_EVERY_FACE.md)); land gains light only as chunks load again, and a
  `FingerprintRule` bump would force one re-sweep per world. Past 1,024 lit sections the rest stay unlit, counted and not
  logged, and surface lava was not measured against that.
- **Small lag spikes (set aside by the owner, 2026-11-01):** 20-50 ms frames while moving, from mixed sources. Not solved. If he
  raises them again, line frames up against screenshots first (G329) and ask for the clock time of one he felt.
- **Structures, seen and left:** the lantern is a solid orange cube, an awning flat grey, banners and door tops dark above
  their first block, and collider shells dark cubes where the game draws nothing (decision 74).
- **Pale stored colours not looked at:** `drycarcass-*` and `glass-vintage`.
- **`flower-croton-*` and `flower-rafflesia-*`** use other picture names and stay patches with Flower Sheets on.

### What Session 121 left open

- **Not reported on:** resin at distance, flint and ore in the open, Vine Sheets and Forage Markers off, cattails after the
  fern fix (same code, may have shifted colour), fruit tree species past plain green.
- **Anti-aliasing from vanilla's edge:** whether leaf shimmer is gone and whether it smears while moving needs his eye. No
  frame-rate pair was taken; his later sessions held 243-281 FPS across different scenes.
- **Limits accepted for now:** mushrooms on trunks are captured only under leaves, and vines on open cliffs not at all, since
  capture looks one block above the rain map. Open-ground finds reach explored land only as chunks load again;
  forcing it means a `FingerprintRule` bump and one re-sweep per world. Fruit trees show no separate fruit. Each vine
  type uses one of its six pictures. A texture reload would invalidate the layered tiles, not handled.
- **If the pine carpet returns:** the next step is a cell filling only with more than one leaf in it. Held back in case it
  hollows birches.
- **Pending from dev.9-dev.11:** whether terrain should end at the number set (at view 256, terrain ends at 1,280 for Cache
  1,280-1,792); a seam band slider, for which level 1 would have to carry texture slots (`step == 1`); the pool test (384
  and 512, relog, fly 10+ minutes) and the short-cap seam, where Farseer can poke through near a very short cap; a lower
  cap frees little memory (at 384, 504 sections resident and 153 drawn); refused sections never retry; fennel as the
  "flax" he saw is inferred.

### What Session 120 left open

- **Plants, still to look at:** cattails and ferns are owner-approved. Not reported on: the Plant Textures switch and
  whether each preset sets it, reeds in water, tule and sedge in the open, and shimmer on far stems. Plant Textures is
  on in Balanced by the agent's choice, for the owner to confirm. Cached land gains open-air reeds only when captured again; forcing it would mean a `FingerprintRule` bump and one full
  re-sweep per world, which was not done. Frame cost is an estimate; an on/off pair of Plant Textures would settle it.
- **Other blocks rain falls through (G312):** tall grass stays out by the owner's choice. Saguaro, tree ferns and
  bamboo also let rain through and showed no runs in the one world checked, which may only mean they do not grow
  there. Look at one in a desert or a jungle before saying anything about them.
- **Never run together:** the lock (decision 65) with the real silhouette builder and a connected player on
  an Algernon-only world. Headless runs called the same sampling code with the builder's tile pattern and
  stayed clean. Akekho's setup is the final check; look for silence in his next report.
- **Waiting on players:** whether crystalkiori's generator now starts (a failing disk was not ruled out; that
  player's log was never seen), and replies to Akekho, crystalkiori, Case_Hardened and davidkiraly on the page.
- **Pull request 1:** the owner declines it himself with a note. Its author is credited in `f874186` and the
  changelog, and for nothing wider. Do not merge, close or comment on it. Local `backup/before-credit-split` keeps
  the pre-split history and is never pushed; delete it once the owner is happy.
- **Reports to others, the owner's call:** Anego about G307 and the map layers, Algernon about the race (G306).
- **At release:** the changelog's `[0.5.2-dev.N]` sections fold into the release entry, the disclaimer about 1.22.0
  goes on the mod page, and modinfo's description is checked again. dev.1 to dev.7 are not pushed.

### Publishing (owner's calls)

- **ModDB:** 0.5.1 is live at `mods.vintagestory.at/show/mod/75034` (the slug address 404s). The page's
  text still says the startup sweep works around spawn; since 0.5.1 it covers all explored land. The
  description is the card page from `notes/moddb/` ("Copy all cards for ModDB", pasted through the Source
  code view); its 12 pictures are on ImgBB at full size, addresses in `notes/moddb/images.json`. Check
  ModDB's own preview for the dark fade behind each photo card's text (G297). Gallery pictures, resized to
  1920x1080 and under 2 MB, are in `Pictures\moddb\1080p`; the card image (picture B, 480x320) is
  `Pictures\moddb\B-22-27-41-480x320.png`.
- **GitHub:** `DodenGruva/Landscapes` is public. The old fork `DodenGruva/Horizons` still showed his
  personal email in 91 commits when last checked; he deletes it (a public fork cannot be made private).
- **Not run for 0.5.0:** the smoke test of the shipped zip (release step 8) and the game-launching
  check tiers (`scripts/check.sh smoke` and `matrix`, about 25 minutes; not run since the rename; the
  `lod-conflict` and `farseer-off` scenarios have never run). Ask before launching anything.
- **The review's observations, still unasked** (they ride in every build since 0.4.164): on the
  Generate page, Coordinates, type the numbers off the coordinate display (one negative) and press
  Prepare - the reply should say "around" the same numbers (do not Confirm unless he wants that
  terrain); `/dlgen start 4 <x> <z>` should report the same numbers; distant terrain loads as before, and
  no "ignored without a reply" warning appears in the server log. A Generate-page centre saved before
  0.4.160 was an internal position and now reads as a huge spawn-relative one; retype it.
- **The fast tier's assertion count varies between runs** on the same source (26,377, then 26,432 twice,
  0 failures each). It held still through nine runs in Session 120 (six at 26,558, three at 26,569), then read
  26,548 and 26,598 on the same binary, then 26,646 five times. The varying suite is still not identified, and
  those two runs were not kept to compare; the ModDB testing card's 26,432 is a count actually seen.

### Left for after 0.5.1 (owner, 2026-10-22)

- **The NVIDIA warble, watched:** distant ground near the seam jittered briefly while the camera turned,
  then settled, on the owner's NVIDIA machine. Not distant anti-aliasing (`.dltaa off`), not depth
  fighting (`.dlband sink 8` changed nothing), not speckle or textures; gone with seam blending off. On
  dev.5 after a restart he saw little of it. Cause unknown; he keeps an eye on it.
- **Never seen in game:** the import popup and the faint progress line (its corner, faintness, the
  ten-minute and one-minute thresholds are the owner's to judge); the sweep reaching land beyond the old
  4,096-block square (the Session 119 sandbox run stopped at 89 of the 129 chunks needed); the absence
  check sampling beside the frontier.
- **The sandbox sweep slowed down unexplained:** about 8 columns/s, then about 2.7 after 35 minutes, as
  "held for engine terrain demand" climbed by roughly 3,300 ticks every 6 minutes with no player and no
  new columns. A second start on `.testdata/claim-reread/sweep-all` (kept, 3.3 GB) would also show how
  fast a repeat start skips what is captured; ask before launching.
- **Tint slots:** each part-tinted plant with its own untinted share takes one of the 64 slots; a full
  table falls back to the block's old slot. Not measured on a large modded world.
- **Bench:** `completed-sweep` no longer pins a radius, so it now sweeps its whole frozen world and takes
  longer.

### What Session 117 left open

- **Unseen in game:** the red no-sampler note (needs a world whose server has neither Algernon's
  Terrain Sampler nor Watersheds); the seam fog's 5 s login hold and fade (log in several times, one on
  a slow load); Open Live Controls + Unpause from the game's Settings, Generate tab; the first-run
  prompt and General at GUI scale 1.5 on 1080p.
- **The login hold is a fixed 5 s.** If it proves short on slow machines, a real load signal (the
  ready cached terrain around the player) would beat a longer timer.

### What Session 116 left open

- **P1, the rough first minutes:** every session in his 2026-10-18 logs loaded 150-1,000 savegame
  columns in the server half in the first 1-3 minutes, and those minutes had the low 1% lows, the
  360-420 ms worst frames and the full collections. Correlation only. Measure before changing code: one
  start with `SweepSavegame: false` in that world's `dodenslandscapes-server.json` against a normal
  start, compared by the hitch lines (then switch it back). If the sweep is the cause, candidates are
  skipping columns the client cache already holds in singleplayer, starting after the join settles, or
  a slower rate while joining.
- **Section list by radius (post-release, settled decision 62, G289):** a design in which the server
  remembers per player and across sessions the oldest change it held back, starts the next join span
  from it, announces held-back keys as the player comes within range, and the client stops treating
  "unlisted" as "gone" outside its radius. Old clients must keep working. Test on the sandbox dedicated
  server with `bench/routes/section-sync.txt`; ask before launching.
- **Unplayed and harness-tested only:** the coordinate conversion, the admission limits (no second
  player or modified client has ever exercised them), and the batched savegame reads on a real
  non-WAL world.

### What Session 113 left open

- **Lost silhouette previews (G273):** 0.4.137 has not been seen to re-issue one in play; look for
  "previews went unanswered ... lost rather than stuck" in a server log after pauses while exploring.
- **Beside the original Vintage Horizons:** running the two together is untested; both may patch the
  same parts of the game (the settings screen).
- **The login notice's layout** was seen at 1920x1080 and GUI 1.25 in the sandbox (Session 114,
  text box now 290); other scales are unseen.
- **Memory:** his 0.4.139 session reached 12.1 GB for the whole game while flying up to 5,200 blocks a
  minute, the highest seen; part of the longer memory look below.

### What Session 115 left open

- **Where the fog's 0.52 ms goes.** On one scene the owner measured fog off 490 FPS, fog only (Farseer
  off) 390, Farseer on 410. Cutting the curtain's work (about 70% fewer extra texture reads in the
  mock-up) did not move his numbers, so most of the cost is the fog's general machinery. Next, ask for
  `.dlfog stats` typed on its own after the fog has been on for half a minute (G285): it gives the
  main-thread microseconds for Farseer's and the fog's preparation and for issuing the fog pass. Its
  first readings were taken at the instant of switching on and measured nothing. The 0.4.156 pacing of
  the outline's tile walks (960 a second instead of 16 a frame) has not been measured either.
- **The outline's path tracing runs on the main thread.** While he travelled in his 0.4.156 session,
  9-10% of the main thread's 40-46 MB/s of allocation was `LodSilhouetteFogVolume.Prepare`'s
  `ValueTuple<PlanPoint, ...>[]` arrays, built on every field rebuild from
  `QueueSilhouetteFogVolume`. Moving that tracing to the build worker, or reusing its arrays, is the
  obvious main-thread saving.
- **The graphics card's share** is now timed pass by pass and was cut (Session 135, decision 107). The main-thread
  share above is still open: the owner's dev.76 log has `.dlfog` reports reading 161 and 47 microseconds preparing
  Farseer and the fog, 21 and 16 issuing the pass, but how long the fog had been on before each is not known (G285).
- **The veil's look, unconfirmed in game:** in the mock-up the wall's stepped outline and flat foot
  show faintly between streams, and the strands below the foot are darker than the sky when the sun is
  behind the cliff (the floating terrain shades them; lighting them was tried and rejected). The owner
  has not commented on either. In game the wall is light grey.
- **No player dial for the curtain:** its density, speed and length are constants
  (`LodSilhouetteFogVolume.Curtain*`); the seam density and drift dials scale it. Add a dial only if he
  asks.
- **The curtain at the largest far distances and on a slower machine** is untested.

### What Session 114 left open

- **The disc at the largest far distances:** at 32,768 blocks the disc is about 2,100 tiles and the
  field 32 blocks per texel; since 0.4.156 the coverage refresh is 960 tiles a second. Untested on a
  slower machine.
- **Translation:** every settings and notice string is written in the code; the owner deferred
  moving them to language files until after release.
- **The bench sandbox world** now has its server ambient cleared (`/setambient {}`); earlier fog
  screenshots from it were taken with a black fog colour.

### Coarse stand-ins: what is left (Sessions 112-113)

- **Held: air above owned ground.** Chunk-edge walls rise into a neighbour's air cell on 0.3-1.0% of
  chunk faces, and L6 tops into an empty chunk in 1.0% of chunk columns (G272); the air rule never
  hides either. Closing them means letting air directly above ground the game draws own its cell, a
  terrain-ownership change that needs his explicit authorization and a terrain-first hole test
  (settled decision 28, G40). Propose it only if his log or sightings show walls over confirmed
  ground.
- **One unexplained outlier:** in his 0.4.135 test a level-1 stand-in sat at the player for 18.4 s,
  its finer piece "not asked for yet". Look only if lingering coarse ground is seen again; the
  recorder that reported it is gone (0.4.136).
- **Unmeasured:** the watch list's per-frame cost (estimated at a few tens of microseconds for 64
  rechecks), and its started, promoted, expired and refused counters, which are not logged.

### Stutter: what 0.4.134 left open (Session 111)

The recorder's collections line now gives the longest freeze in one frame, the frames held 10 ms or
more, and memory; judge any change by those, not by MB/s (G263). Its startup line names the
collector in force.

- **The bug report to the game's developers** is drafted (Session 111, section 11); the owner sends
  it. Its memory line is now known: about 0.3-0.5 GB, 5%, from the 0.4.134 pair.
- **The Server GC's first minute after joining** has 56-139 ms collections while the world loads
  (G267). Not investigated; the adaptive heap count growing and the startup sweep's burst are
  candidates. Session 116 found the sweep's loads in every bad first minute of his 2026-10-18 logs;
  see P1 above for the measurement to make.
- **Before recommending it to players:** a longer paired memory look (the 0.4.134 off session was
  about two minutes, its first stationary), and a look on a smaller machine; Linux, macOS and a
  read-only game folder are untested. The README now describes the all-cores switch, on General since 0.4.167 (Session 113);
  the ModDB description should mention it at release.
- **The next slowest frames** are 2-4 ms spikes in the game's entity ticking (`tick-gtentity`) and
  this mod's `vh:prepare`, with occasional 16-23 ms `vh:lod` frames. Not examined.
- **This mod's remaining garbage:** 55-70 MB/s of large `UInt64[]` on the client and server main
  threads (the capture path's whole-section `Runs`/`ColumnStart` rebuild, shared by reference with
  mesh and mip snapshots, so reuse needs reference tracking) and the meshers' large `Int32[]`. Large
  arrays are freed only by full collections.
- **The installed-off headless run was 20% faster** than both vanilla and rest-on (80.9 s against
  101.2 and 100.7 s for 961 columns). Repeat each mode in
  `scripts/worldgen-thread-gate.ps1 -ChunkThreadRest` before saying anything about generation speed
  beyond "rest on matches vanilla".
- **The rest on a dedicated server with players** is untested; headless and singleplayer only.
- **Unexplained single freezes:** the ~415 ms `finfr` freeze (Session 110) has not recurred; one
  170 ms frame outside the profiled frame in the 0.4.134 session.
- **The snow refresh shows no cost worth chasing:** in the 0.4.128 session it loaded 62 columns a
  minute while he stood still, beside 5-10 gen1 collections a minute and a 1% low near 210 FPS.

### Section sync: what is left

- **Singleplayer first run: done.** His 0.4.128 session logged "Adding section versions to this server
  cache (6247 sections, one time only)" at 2026-09-28 06:43:41, and nothing looked different.
- **No second player has been involved.** The sandbox's "changed while away" was written into the
  server cache between joins, the way a server save would make it. A dedicated server with a second
  player changing terrain while the first is offline is the remaining real test. After it, the first
  player's rejoin should log "N held sections changed on the server since this client last caught
  up", then "caught up".
- **The large-world re-check is arithmetic, not measured.** About 15,000 held sections at the
  server's default 8 per second is roughly 30 minutes and 700 MB per player on a bodanboys-sized
  world. Measure it once when a dedicated copy of a large world is at hand. It has to finish across
  quits; the owed list makes that possible, but a real multi-session re-check has not been observed.
- **A server cache restored from an older backup** is detected only when a client's record is newer
  than the restored copy. That is a limit of the design, recorded rather than open work, unless
  backups become a normal workflow.
- Re-run the sandbox test with [`bench/routes/section-sync.txt`](../bench/routes/section-sync.txt)
  and [`scripts/section-sync-inject.py`](../scripts/section-sync-inject.py). Session 109's profile
  is `.testdata/profiles/phaseb`.

### Seam fog: what 0.4.125 left open

- **Not separately reported.** "Everything looked good" is a whole-result verdict. If the owner
  mentions the fog again, the specific questions are:
  - whether the strip reads as mist or as a painted stripe from above;
  - whether any trace of the steps shows straight down (the mock-up's worst pixel is 6%);
  - whether edges taller than the strip show at the seam: tree lines, cliff faces, the sunk
    Farseer apron. Seam strip height is the dial for that;
  - whether the ribbon holds still while turning and travelling (0.4.124's fix);
  - halos or blocky edges around near objects from the half-resolution upsample;
  - whether 0.8 s is the right fade, and whether new fog should fade in as well (offered, not built).
- **Cost.** Without Farseer it was taken in Session 115: 490 FPS off against 390 on, one scene (see
  "What Session 115 left open"). With Farseer the fog alone has not been taken since 0.4.123's 400
  against 550 FPS.
- **Defaults.** His tuning (spread 36, floor depth 20, edge softness 35%) is the source default after
  0.4.125 and reaches players with the next build.
- Render `scripts/fog-mockup` before and after any change to the medium, and read its worst pixel
  as well as its average.

### A fast check that fails intermittently

During the Session 108 doc pass, `VanillaReadinessChecks.SteadyStateAllocation` ("converged lookup,
revalidation scheduling, probing, and classification allocate nothing") failed in 3 of 7 runs of
the fast tier with no source change between them; it had passed in every earlier run that session.
It counts allocations on its own thread only, but its warm-up never called `QueueMaintenanceCells`
or `PromoteObserved` before the measured loop. Session 120 warmed them up, and it has passed in every run
since, at least nine. The cause is still not established; reopen if it fails again.

## Also open: 0.4.119 needs a session with a real sweep behind it

Read [Session 105](sessions/SESSION_105.md) first. Two builds landed and both were played on
`test2`, so phase A is no longer waiting on a play verdict: the startup sweep demonstrably skips
what it has already captured (10,172 of 17,296 columns, finishing in 27 seconds against 25 minutes
for a first adoption), the background audit and the revived snow refresh have reported real numbers
for the first time, and a clean quit left 0.34% of claims stale against 3.8% a session earlier.

What is not settled is how the new claim path behaves under load. The 0.4.119 session captured 273
columns; the interesting case is a session with a large sweep behind it, where hundreds of columns
settle at once and the re-read queue matters.

Open, in the order they block further work:

- **Play a world with a real sweep behind it.** The claim path under load is now sandbox-proven:
  0.4.128 read back 5,459 of 5,459 claims after saves during a long first-adoption sweep on a copy of
  the frozen `bodanboys` seed (`scripts/claim-reread-sandbox.ps1`, Session 110), where 0.4.127 gave
  up at 295 s. The owner's own worlds have not had a sweep long enough to overlap an autosave since.
- **Acceptance tests 2/3/16 and 5 have sandbox evidence** (Session 110): a hand-edited WAL save
  was detected column for column, and a forced kill mid-write left both databases intact with the
  restart exactly as predicted. The plan asks for the owner's own runs; 1, 6, 7, 9, 10 and 14 have
  harness or sandbox evidence at most.
- **Prove the audit catches a real fault.** Unchanged and still open. It is now proven to run and
  to dispute claims - 81 in one pass on the owner's world - but every dispute so far is ordinary
  change, not a cache that was wrong. Staging real corruption was not possible in a live world;
  its decision rules are covered offline.

- **Complete the underlying ownership/motion matrix.** Fog intentionally conceals the transition,
  but must not become an excuse to regress correctness:
  - hold position and turn through the whole scene; Farseer ownership must not shift with yaw;
  - approach vanilla and LOD edges from oblique angles; no Farseer may appear over ready terrain;
  - move quickly enough to watch replacement load and unload; Farseer must remain until the
    replacement draws, with no sky flash or gap outside the veil;
  - look into excavated vanilla ground; no Farseer may show beneath it;
  - compare overlapping hills; slope/depth contrast should remain stable as the camera turns.
- **Complete the remaining P4/P5 observations:**
  - look once at night, in rain/natural fog and in winter;
  - verify the final scale typography/spacing and that the reach handle changes actual reach;
  - tune Outline detail, Hill softness and Apron width/depth once the fog is accepted. The Seam fog
    switch and ten fog dials (seam and outer density, coverage, spread, height, floor depth, billow
    size, drift speed, Fog quality and edge softness) already persist and preview live;
  - record Farseer off/on and seam fog off/on FPS in one scene, and any reach/shape-change hitch.
    The owner's earlier 550→450 Farseer observation was informal and predates the geometry
    simplification, exact all-level coverage and the fog pass;
  - compare islands/inlets only after the join is accepted; refine low/coastal sampling only if the
    picture still needs it.
- **Finish Farseer credit deliberately.** Rename remaining player-facing “Silhouette” labels,
  settings and commands where compatibility permits, while leaving registered protocol names
  stable. Bundle Farseer's MIT license/notice in addition to the existing source attribution.
- **P3 integration debt.** Source and harness work is complete; live evidence is not.
  - In singleplayer, let the requested disc complete and confirm counts, sources and fill ratio.
  - Persistence is human-seen across leave/rejoin. Still check a cold client restart, full-disc
    read-back, and store unopened/closed behavior while Farseer is off.
  - With other players available, exercise a dedicated server explicitly opted in, its reach clamp,
    per-player fairness, disconnect/off cleanup and a current/older peer combination.
  - No `/dlworldgen` run has yet been checked for its captured columns appearing in silhouette
    tiles (the P2 integration gate).
- **Then P6:** Terrain Ahead remains a separate feature with its own switch; P7 canopy follows only
  after P6 acceptance.
- **Useful but non-blocking silhouette measurements:** mountains (the P0.3 areas were coastal),
  accelerator sampling beside real generation, and why the test worlds' sea level is 82 (G208).
- **`bodanboys` preview stall** remains set aside by the owner. Previews there stalled the
  world-generation thread after Watersheds/TerraPrety coast-map errors (G204). Its cause requires a
  dump of a stalled process; whether the world stalls without silhouettes is unknown.
- **Later, not now: the sampler's other values** (owner, 2026-09-14). Algernon's Terrain Sampler
  also returns rainfall, temperature, geologic activity, forest and shrub density. These may help
  later work such as P7 canopy; nothing is planned yet.

The world-generation/LOD-coverage plan's core is complete (Session 91). Its verification debt,
not a gate for silhouette work:

- **Final durability.** Let one small circular job reach its final completed state and verify the
  server/cache rows are durable after a normal quit.
- **Restart resume.** Interrupt an active job with a real server shutdown, reload the world, accept
  the offered resume, and verify the bitmap continues rather than restarting or resuming silently.
- **Dedicated server.** Verify `controlserver` can prepare/confirm/pause/resume/stop, an unprivileged
  player sees progress read-only, and an older/vanilla server makes the Generate page unavailable.
- **Long run.** Measure memory, disk growth and the job's named gates over a larger circle.
- **Shutdown setting (W8).** `LodPipeline.StorageShutdownTimeoutMs` is still a fixed 15 seconds;
  expose it as a bounded server setting if this plan is revisited.
- **Deferred speed experiment.** Starting the next tile while the previous tile saves may remove a
  boundary bubble, using existing backlog gates as the brake. The owner said to hold off on
  2026-09-14; do not begin it without renewed direction.
- **P3 after-comparison.** `siblingfield` was not re-run after the owner's revisit; the 80 finished
  but uncaptured columns of the 18:23 world are still missing from its server cache.
- **Existing limits retained.** Dedicated servers cannot fill an already-held section from an
  unchanged pre-join row, and snow refreshes do not directly transfer far parents; clients rebuild
  parents from newer L0 where a durable refresh exists.

## Savegame sweep after 0.4.111: frontier evidence and workload avoidance

Authoritative analysis, engine queue trace, invariants, alternatives and acceptance matrix:
[`plans/ANALYSIS_SAVEGAME_SWEEP_SCHEDULING.md`](plans/ANALYSIS_SAVEGAME_SWEEP_SCHEDULING.md).

The controlled frozen-profile A/B and 0.4.111 follow-up are complete; see
[Session 102](sessions/SESSION_102.md) and §18 of the analysis. During the priority-load phase,
sweep on and off had effectively identical average FPS, but the original sweep worsened the 1% low
from 110.3 to 88.3 FPS, the 1% frame-time tail from 9.07 to 11.32 ms and RSS from 7,578 to 8,820 MB.
Engine-counter-only gates at thresholds 8 and 1 failed to see ordinary saved-column demand.

Version 0.4.111 instead pauses new startup-sweep priority loads for five seconds after any player
joins or crosses a chunk boundary. Any player's movement extends the window; stationary players and
no-player servers permit configured-rate progress. `CurrentGeneratingChunkCount >= 1` remains a
secondary real-generation guard, and the capped allowance prevents a catch-up burst. The follow-up
recovered 109.0 FPS / 9.17 ms tails, essentially the sweep-off control's 110.3 / 9.07, with no
capture drops/errors. The original A/B, signal selection and 0.4.69 drop-line runtime debt are
complete and live in `dev/history/DONE.md`.

Open, in the order they block further work:

- ~~**Run a sustained virgin-frontier A/B.**~~ **Done 2026-09-19**, and it produced 0.4.112's rate
  floor. Results in `STATUS.md`. Three conditions on `bench/routes/sweep-virgin-frontier.txt` with
  the frozen seed restored per run; the pre-gate arm was built from checkpoint `2fbf2d1`, whose
  only source difference from 0.4.111 is the sweep. What remains from it:
  - **0.4.112's floor has an informal play verdict:** the owner's 0.4.125 session (2026-09-21) held
    2,592 ticks for movement with 22 columns loaded at the floor and "seemed good". Its size was
    still chosen from one A/B rather than tuned.
  - **Multi-player fairness is still unmeasured.** One player's hold still stops the sweep for
    every other player; the floor bounds how badly, but nothing has been measured with two.
  - **The snow-refresh arm is still ungated.** `StepRefresh` issues `LoadChunkColumnPriority` with
    no player gate, no engine gate and no capture-backlog brake. 1/s by default against the sweep's
    16/s, so small, but the startup pass terminates and snow campaigns do not.
  - Per-waypoint readiness was not captured; the comparison rests on frame tails, storage age and
    sweep throughput.
- **Decide what to do about the probe pass, which is the cost a short session actually pays.** On
  the owner's world the probe phase alone outlasts a five-minute session, every start, and captures
  nothing while it runs. Phase A of the terrain-change plan removes that pass outright (§4.1.6 item
  1). That is a stronger case for Phase A than the repeated-load waste the plan leads with, and it
  is worth the owner knowing before he sequences the work.
- **Fold in or discard the §12 review's recommendations about §11 itself.** Findings 1-3 were
  factual errors or genuine gaps and are already corrected in §§4.1.4, 4.1.5, 4.1.6, 4.3 and 7.
  Findings 4-8 are about §11's own text and are the owner's call: §11.3 should say "reuse the
  existing `AutomaticGenerationGate`" rather than "add storage pressure" (capture backlog has
  gated loads since 0.4.68); §11.4 needs a starvation floor; the snow-refresh arm should be named
  as the known-open lane rather than an eventual nicety; §11.5's probe paragraph contradicts Phase
  A2/A3; §11.2 duplicates analysis §18.5.
- ~~**Give `StepRefresh` the same gates as `StepLoad`.**~~ **Done in 0.4.116**, and it became urgent
  rather than optional: the arm had never run at all (G237), so reviving it would have put an
  unmeasured ungated priority-load path into the world. It now takes the capture-backlog brake, the
  engine-generation gate and the player-activity hold with its rate floor. Its cost has not been
  isolated, but the hitch recorder shows nothing worth chasing (Session 110; see the top of this file).
- **Implement terrain change detection.** ~~Phase A~~ **A1–A3 and A5 are built (0.4.113–0.4.116)**;
  see Session 103 and `STATUS.md`. ~~Phase B~~ **Built (0.4.126–0.4.127), Session 109**; its open
  items are under "Section sync" at the top. **A4's fast path was
  dropped by the owner on 2026-09-26** (Session 103 §7): there is no hook after the engine's
  final save, so its marker cannot record the file's post-save state, and the payoff fell from
  5m35s of contention to 73.3 s of off-thread reading once A3 removed the probe pass.
  The three corrections from the §12 review are implemented: a fingerprint is committed only once a
  column's capture reached the durable row; the change counter replaces file size and mtime, with a
  WAL branch; and nothing re-fingerprints inside `GameWorldSave`, which fires before the write.
- **Do not substitute time or population for change detection.** In-game time may pace an audit,
  but it cannot prove a change. Singleplayer can change terrain immediately; many multiplayer users
  may change nothing. Live hooks cover loaded changes while the mod is active, and fingerprints
  cover disabled, crashed or externally changed intervals. Player movement/count is a scheduling
  signal only.
- ~~**Choose any additional pressure gate from frontier evidence.**~~ **Closed 2026-09-20: none is
  warranted, and the candidate signal was misread.** Dirty *age* does not measure a write backlog —
  a section keeps its first-dirty timestamp while it continues to change, so the coarse parents age
  without bound during any sweep while the writes keep up (G238). Gating on it would have throttled
  the sweep permanently for a benign reason. The dirty *count* never approached its limit (52
  against 512) in the one production observation available, and the save queue is already bounded at
  `MaxStorageBacklog` = 256. Reopen only with evidence that downstream persistence is actually
  player-facing, not with a number that merely looks large. (The existing `SaveBacklogAge` gate did read
  that age, and held a player's generation for good; Session 120 fixed the age, G238.)
- **Probe scheduling is moot where the read path works.** The probe pass only runs now when the
  savegame read path is unavailable (A3), so its pacing is a fallback concern rather than a live
  one. The item below predates that.
- **Leave probe scheduling alone for now.** The probe on/off pair had a worse 1% tail with probes,
  but average and median FPS moved the other way. Repeat or add waypoint evidence before changing
  probe pacing.
- ~~**Apply fairness to later background work.**~~ **Done in 0.4.116:** the audit and the snow
  refresh arm both take the load pass's gates and the same capped no-catch-up allowance. What
  remains is the assessment, not the policy: **winter convergence has never been demonstrated and
  until 0.4.116 could not have been**, because the arm that performs it never ran (G237). Judge it
  fresh rather than reading the old debt as a tuning problem.
- **Count the swept arc's cost.** Each swept end now emits two cross-sections instead of one, and on
  a staircase frontier every strip is swept at both ends. The vertex/index budget is exact and
  harness-checked, but it has not been counted against a real frontier or measured on the GPU.
- ~~**Split the Farseer yield counter by reason.**~~ **Done in 0.5.2-dev.2** (`EnumSilhouetteYield`). The
  suspect it was meant to confirm, `SaveBacklogAge`, was fixed in the same build, so how much of the old 73%
  it held was never measured.
## Distant structures and block-entity colours: what 0.4.62 leaves open

The white ruins are fixed and human-tested ([Session 87](sessions/SESSION_87.md), G180-G182).
Remaining:

- **Clutter, bookshelves, ground storage and lamps have no single material.** They take a colour
  from one of their own textures, or neutral grey; how that reads at distance has not been looked
  at specifically.
- **Structures cached before 0.4.62 turn grey, not their real colours.** 1,105 stored placeholder
  colours were repaired on load in the owner's first 30 seconds. They gain their materials only
  when the ground is captured again; whether `/dlrefresh` on the server delivers the refreshed rows
  to the client has not been checked.
- **The server half is not counted in any log the owner sends.** In 30 seconds the client's own
  captures recorded 4,496 chisels as their material, 28 without one and no failed reads. Whether the
  server reads block entities on every capture path (savegame sweep, generation peeks) is
  unmeasured.
- **Neither half of the cost is measured:** copying chisel contents where capture jobs are created,
  and the arithmetic on the capture worker.
- **Snow on a chiselled roof** comes from the chisel's own flags; source-reviewed only.

## Distant anti-aliasing and automatic thresholds: what is open

The shimmer is fixed and tuned by the owner ([Session 86](sessions/SESSION_86.md)); he kept the
dial ranges on 2026-09-12. Remaining:

- **Cost is measured on one machine.** The owner's RX 9070 XT at 1920x1080 rendered reported the
  resolve and composite at p95 100 us and the depth snapshot at p95 25 us, over about 464,000
  frames. Weaker GPUs and 4K are unmeasured; the Performance preset turns the feature off.
- **Not specifically looked at:** a large reach across the vanilla edge, distant water's edges, and
  smear at low frame rates, where each frame of memory lasts longer on screen.
- **The shaders are compiled only in game.** No GLSL validator is installed here; a compile failure
  switches the feature off for the session with one log line, and `.dltaa` reports it.
- **Automatic thresholds have been in use since 0.4.57 without complaint**, but not evaluated at
  other FOVs, render scales or larger vanilla view distances, where re-selection and the level-0
  floor move.

## Handoff flash follow-ups

The vanilla-to-LOD handoff flash is fixed in 0.4.53 and confirmed by the owner. Its cause, the
change that introduced it (0.4.13) and the fix are in [Session 84](sessions/SESSION_84.md) and
G170. Remaining:

- **`.dlgap` scans before the physics step** (Before/0.994), so its range verdicts can be a frame
  old. Move the scan after the late range check or retire it.
- **Comparison switches for disproved hypotheses.** `.vhsnowline` was retired in 0.4.70. Retire
  `.dlgap release` or keep it deliberately. `.dlsky` is worth keeping as a diagnostic.
- **Stale recorded spheres and eviction gaps.** When vanilla re-tessellates a buried chunk beside a
  newly unloaded neighbour, the recorded draw sphere disagrees for 1–7 frames (invisible in
  practice); the sandbox also found two eviction gaps of 4 and 7 frames. Refreshing the recorded
  sphere from `RegisterOnChunkRetesselated` would close the first.
- **The 0.4.39 bisection result.** It was judged clean although its timing matches 0.4.40's. This
  is not explained; measure it with an objective count only if it matters.

## Winter update verification debt

The mechanism is built and the sampled appearance is satisfactory, but temporal convergence has
not yet received a clean acceptance run:

- Observe one real accumulation and one real melt without travelling through the target area.
  Confirm the 30-second regional signal, finite campaign, durable L0 update, live offer and client
  mip rebuild all occur, and record elapsed time for the configured 1-column/s default.
- Verify permanently warm and fully snow-covered regions become idle between weather-band
  crossings, while a dormant seasonal region eventually wakes through the one-region-per-poll
  canary.
- Exercise `/dlrefresh` at radius 0, the default radius and a frontier. Confirm no absent
  vanilla column is generated and a connected client receives the durable replacement.
- Compare authoritative snow at L0 and across mip boundaries, including mixed/tied coverage,
  frosted grass and frosted foliage. The owner has accepted the general look, not this matrix.
- Measure campaign tick cost and network/storage volume in a large explored world. The design is
  bounded (1 ms issue budget, default 1 column/s, level-zero transfer only), but no paired runtime
  performance capture isolates it yet.

## Distant water: protect the accepted water and complete continuity evidence

The accepted baseline is `0.4.64` on `codex/water-depth-light` (owner, 2026-09-12); the water
behaviour accepted in `0.4.39` is what this section protects. Read
[the current handoff](plans/HANDOFF_WATER_SEAM.md) and
[Session 82](sessions/SESSION_82.md). The settled seam and the 0.4.37 streaming improvement are
human-accepted in the tested scenes. Version 0.4.38's shared readiness-mask extension caused severe
terrain/seabed holes and was completely removed in 0.4.39.

- **Treat the remaining streaming flicker as an accepted limitation.** When a new vanilla water
  chunk first draws, a barely perceptible light flicker may remain. Do not pursue it through the
  shared readiness tracker, terrain ownership mask, chunk-presence state or publication timing.
  Any further experiment must stay inside the dedicated water stage and leave opaque terrain and
  seabed continuity untouched. A terrain-ownership change is separate scope requiring explicit
  owner authorization and a terrain-first runtime test.
- **Do not regress the settled seam or safe 0.4.37 veto.** Full-resolution OIT revealage replaces
  quarter-resolution liquid depth for junction SURFACE coverage. Before durable ownership catches
  up, cached OIT water is suppressed only when revealage and liquid depth both prove vanilla
  liquid at that pixel. Liquid depth remains authoritative for underwater murk. Preserve alpha
  1.3 / foam 1.6 / clarity 0 (40 until 0.5.3-dev.65, decision 103).
- **The movement-only blips are explained and mostly fixed** (Session 123, G332): cached water in the
  quarter-size liquid depth, now resolved at full resolution by majority (0.5.2-dev.25-dev.26). What is
  left is an NVIDIA check.
- **Complete the continuity matrix:** repeated movement and chunk streaming, both sides of the
  junction, corners and LOD joins, same seabed through each surface, shallow/deep shores, below
  water, stale cache, resize/fullscreen, shader reload and world changes. Include unrelated OIT
  transparencies after the same-frame veto is built.
- **Finish required-path lifecycle coverage:** transparency disabled and deliberate resource
  failures must produce a named failure and missing cached output, never plausible output from an
  older path.
- **Keep opaque fallback retirement separate from water development.** The per-section opaque
  `RenderMesh` call and runtime selection are gone, but remaining `MeshRef` allocation,
  publication and disposal are terrain-renderer work. Do not fold that cleanup into a water fix;
  it needs its own authorization and regression scope.
- **Rework old Phase 9 failure-injection expectations.** Tests and benchmark notes that expect a
  same-frame or next-frame legacy fallback are superseded for product renderer failures. Retain
  explicit diagnostic A/B modes only where they cannot be mistaken for automatic recovery.
- **Retain earlier geometry debt:** unknown-column water walls, wave strip/reach tradeoffs and
  shoreline detail need their own evidence. The owner's current wave-strip value of zero is a
  separate saved choice, not part of the accepted material defaults.

## Frame-time regression and Settings: what remains

Branch `codex/vertex-tint-cost`, `0.4.0`. The regression is measured and its unreachable half
is closed; what follows is what a sandbox run cannot answer. Read `dev/sessions/SESSION_77.md`
before touching this.

- **The fixes are measured in the sandbox, not in the owner's scene.** 100 us of 270 recovered
  at one seam viewpoint that runs about 2.9x lighter than his. The proportion should carry and
  the mechanism does not depend on the scene, but the number in his world is inference. **The
  tell: the same spot that read 285 fps on 0.3.194.**
- **The pause-time loading mechanism needs a direct runtime witness.** The source and harness
  establish that it runs the same bounded owner-thread work at 50 ms cadence without unpausing
  simulation. Hold the single-player pause menu open and observe cache/mesh progress, then turn
  **Load terrain while paused** off and confirm progress stops while the world stays paused.
- **The residue is closed as an aggregate, not item by item.** All-features-off on 0.3.195
  measures exactly 0.3.127, so the three named costs are gone between them. Their individual
  shares were never separated, and doing so would need a shader edit per hypothesis.
- **`.dlcutout` is deliberately absent from the window.** It is a small win that reintroduces
  the seam holes it was added to fix. If it is ever wanted there, it needs the hole fixed
  first, not a warning label.

## Distant terrain colour: what is left after Session 76

Sessions 73-76, branch `codex/seasonal-tint-blend-weight`, committed through `f8d22f7`. The four causes
the plan set out to fix are fixed and human-accepted; what follows is the remainder. Read
`dev/sessions/SESSION_76.md` and `dev/plans/PLAN_DISTANT_TINT_SAMPLING.md` before touching this.

- **Remembered climate was inert from 0.3.185 to 0.3.190 and is fixed in 0.3.191, unseen.** The
  handle to the cache writer was taken in `StartClientSide`, but the pipeline builds it in `Open`
  when a world is joined, so it was always null and nothing crossed the disk in either direction.
  The in-memory half worked, so coverage still grew within a session and the owner's acceptance of
  0.3.185 was about behaviour that was really there - just not the durable part. See G147; the
  same null was also masking a crash on world leave. **The tell is now testable: explore, quit,
  rejoin, and `.dlclimate` should report remembered cells before you have gone anywhere.**
- **Distant leaves turn unevenly again, and the design question it raised is answered.** Built in
  0.3.187: the shader picks the game's own season map ROW per position using the engine's own
  `noise3d.ash`, and blends toward the averaged colour as one voxel grows, because G47's reasoning
  holds once a voxel is a neighbourhood. What the entry could not decide in advance was where that
  fade should sit; it is now settled by measurement rather than by eye. See G148.

  The reach is `LeafSeasonFadeBlocks`, a uniform, defaulting to 2 - level 0 alone. `.dltint
  leafwide on` restores the old fade to 8 blocks so the two can be compared in place at one scene.
  Owner-measured: **292 fps across three levels, 300 at one, 310 with the feature off**, against
  315 before the feature existed, with **no visible difference between one level and three**.

  Two things it still will not do, both reasoned from the mesher rather than measured: match
  vanilla tree-for-tree beyond level 0, where one voxel is many blocks; and reproduce variation
  WITHIN one canopy, because merged leaf faces sample only at their corners. Distinct trees are
  separated by air and keep their own noise, which is the part that matters.

- **About 10 fps at level 0 is the seasonal row's residual cost, and nobody has attacked it.**
  That is the floor of a design that fetches a season row per vertex: two value noises and a
  scattered texture fetch into a 136 KiB paged map, on every vertex of every level-0 section. The
  only obvious way to remove it is to bake the row into the mesh at build time - the noise is a
  pure function of world position, so it is a per-vertex constant being recomputed every frame -
  but the season moves, so a baked row trades frame cost for a mesh rebuild whenever it does. Not
  obviously worth it at 10 fps. Do not start this without first re-reading G148: the last two
  attempts to price this feature both guessed wrong about where its cost was.

- **Five fps sit between "feature off" (310) and the pre-feature baseline (315), unexplained.**
  Small enough to be scene variance, and the owner's two readings were minutes apart rather than
  back to back. It is also where 0.3.186 through 0.3.191 sit. Worth isolating only if it grows or
  if it bothers the owner; the way to do it is `.dltint leaves off` on 0.3.185 against the same on
  0.3.194 at one scene.

- **Slot sharing is fixed but unseen.** The key was the MEAN of the share's three channels
  rounded to eighths, which collapsed the base game's 29 top-soil blocks onto six shares and lent
  `soil-medium-verysparse` (0.176, 0.125, 0.079) the share of `forestfloor-5` (0.188, 0.142,
  0.107) - 35% too much blue, and blue is where it shows because the seasonal tint carries almost
  none. The key is now the exact byte triple the slot table publishes, and overflow falls back to
  the nearest registered share rather than to untinted. Measured against the game's own textures:
  24 distinct shares at 1/64 per channel across 29 blocks, so this costs about two dozen slots of
  64 rather than six. Shipped in 0.3.186; the tell would be sparse-grass soil no longer reading
  too blue.
- **`.dltint`'s labels were corrected in 0.3.184.** A is now the flat fallback and says whether
  it is actually what draws; B is the lattice average; C is labelled as the single random season
  row it is, with a pointer to G145 saying not to hold it against an average. The C' line and the
  weight switch went with the height ramp. The D lines remain the report of what reaches the
  screen.
- **The plan's section 9 acceptance criterion cannot pass as written** - see G145. It should ask
  for the field path against the lattice mean, not against the engine's answer for one block.
- **The placed-block invalidation defect (G138) is fixed in 0.3.189 and unseen.** Content change
  and touched edges are separate answers now. The tell would be a block placed well inside a
  cached area updating in the distant terrain without needing an edge mutation to flush it.
- **Nothing has been measured since 0.3.183.** The owner's verdict is "much better"; no post-fix
  screenshot has been differenced, so the size of any remaining mismatch is unknown.
- **No shader is compile-verified offline.** The vertex stage's tint path was rewritten again on
  all three render paths. It draws, so it compiles, but nothing offline can say so.
- **The climate field's coverage figures are one world, one machine, one afternoon.**

## Distant terrain colour: verification debt carried from Session 73

- **0.3.170 changed the stored colour of every non-TopSoil block in the game.** Stone and grassy
  soil were measured; nothing else was. Any block whose thirty-pixel sample happened to be badly
  unrepresentative moves further than gravel's 8%. The tell would be one block type looking wrong
  rather than a general shift.
- **The 4% residual on gravel is unattributed.** Ambient occlusion, shadow-map filtering and the
  atlas mip chain are the candidates. A screenshot cannot separate them, and it is below the level
  worth chasing unless something else makes it matter.
- **Sparse grass pattern: fixed in 0.3.188, unseen.** `TryTopSoilOverlay` preferred
  `particletop`, which for `soil-*` is always `normal-top` regardless of coverage, where the
  engine draws the right tile of the coverage-specific `specialSecondTexture`. It now takes the
  strip first and keeps `particletop` only as a fallback. Safe for full grass: `normal-top.png`
  and the right tile of `normal.png` are byte-identical, checked pixel by pixel. Colour was never
  affected - the mean the shader divides by is the mean of whatever is sampled - so the tell is
  pattern density on sparse ground inside the band, not hue.
- **Grey `soil-low-normal`: confirmed gone, and the stale colours behind it are inert.** Scanned
  the owner's live 446 MB cache on 2026-09-03: 7,201 sections, 3,804 entries for that block,
  **zero** still flat grey (134,134,134). What is there instead is 3,521 at (133,128,107) - the
  PRE-0.3.169 whole-strip composite, arithmetically confirmed - against 283 at the corrected
  (152,154,127). So the disk is 92.5% stale, and it does not matter: both load paths call
  `ResolvePendingPalette` before a section is installed, and `Reclassify` re-derives the colour
  from the live block there, so the stale value never reaches a mesh. Session 73's "writes back"
  is true only for sections that happen to be re-saved; its "corrects itself on load" is true for
  every section that draws, which is the part that was load-bearing. No action; recorded so the
  next person does not re-scan.

## Exact draw-range ownership: what 0.3.160 has not proven

Ownership reads the engine's own bounding sphere and view distance instead of bounding them, and
`.dlexact audit` measured 100% coverage with zero holes. That is one world, one view distance, one
camera mode.

- **The water footprint's dilation now derives to zero.** It follows the refused ring, which the
  exact rule took from 62 blocks to 16 and Session 70's overlap default takes to zero, so G132's
  arithmetic rounds the growth to nothing either way. That is the correct consequence and it has
  not been seen in play. 0.3.151's chunk-wide dry strip came from exactly this quantity;
  `.dlwater edge <chunks>` overrides it live.
- **The band's inner offset moved with the ring**, 46 blocks to 16 and now to zero, and the band
  was human-tuned against the first of those. `.dlband inner <blocks>` pins it, `auto` hands it
  back. The owner has been running at a zero ring by hand since before Session 70 without
  reporting the band, so this is stale-looking rather than unobserved.
- **Third person is untested** and is where it should matter most: the engine measures range from
  the player and the mod used to measure from the camera, which trail each other by several blocks.
  That correction is unobservable in first person.
- **No benchmark.** The range sweep's own counter fell from a 1.899 ms peak to 0.386 ms once the
  world settled, and probe rate is unchanged at roughly 28,000/s. Neither is a frame-time
  measurement, and nothing has been benchmarked since 0.3.9.
- **The stored sphere can go stale** if a chunk retessellates into a different shape, bounded by
  the 1 Hz revalidation and usually corrected sooner by `ChunkDirty`. Fails toward overlap in one
  direction and a brief hole in the other; neither observed.
- **0.3.160's shader-success line has not been seen in a log.**

## Seam holes: what Session 70 has not proven

Both causes are fixed and `.dlband overlap` defaults to 0 on the strength of it. 0.3.162 is
human-tested and was reported as excellent; 0.3.163 is not.

- **0.3.163 is not human-tested.** The flax-field hole is the acceptance case: stand at a seam
  running through a crop field and look for sky through the plants.
- **The crop coverage rule costs 2.2-4.4% geometry and has no frame-time measurement.** Draw
  clusters do not move in any of four offline samples, which is the number that usually decides,
  but nothing has been benchmarked. `.dlcutout on` is the A/B and reports the live vertex total.
  The +4.37% sample is roughly double the median with no cause established; four samples is a
  small n (G98).
- **Leaves carry G137's defect and are excluded on cost. NOW PRICED - it is the owner's call.**
  Measured 2026-09-03 against the owner's live cache with `cutoutfield --families
  leaves-,leavesbranchy-`, the measurement this entry asked for:

  | | crops (accepted, 0.3.163) | leaves |
  |---|---|---|
  | share of level-0 sections | 42% | **78%** |
  | palette entries in the cache | 4,855 | **88,322** |
  | opaque geometry | +2.19 to +4.37% | **+19.95 / +20.24 / +22.02%** (three seeds, 120 sections) |
  | draw clusters | +0.00% | **+0.00%** |

  So it is six to ten times what crops cost, and the cost lands exactly where the entry predicted:
  X and Z walls +25 to +27%, tops nearly free at +9%, because every pair of adjacent leaves in a
  canopy gains a wall between them. Draw clusters do not move at any level, which is the number
  that usually decides - here it does not, because this is vertex memory and upload rather than
  submissions.

  **It does not fall off with distance:** +19.80% at level 1, +19.27% at level 2, +15.99% at
  level 3. So restricting the flag to level 0 - fixing the seam, which is where holes are visible,
  and leaving the far field alone - is a real option and a real saving rather than a free one.
  Still nobody has observed a seam hole on a tree; the harness reports the entire cost and cannot
  report the benefit.
- **The blend band's own address carries G136's off-by-one** at 8-block granularity, so a wall on
  an 8-block plane takes its neighbour's band weight. Left alone as colour-only and not verified
  as harmless in play. Fixing it means choosing what a distance field should answer at a boundary,
  which is a look decision, not arithmetic.
- **`OverlapMarginBlocks = 0` is source-only.** The owner directed no new artifact for a default
  change, so the installed 0.3.163 zip still starts at 16 and `.dlband overlap 0` is still needed
  in that build. The next packaged artifact carries the new default.
- **No shader this session was compile-verified offline.** There is no GLSL validator in the
  toolchain; 0.3.162 loading in game is the only proof, and 0.3.163 has not been run.

## Half-vanilla trees at the seam: investigated, accepted, not fixed

Reported in Session 70 and closed as correct behaviour rather than a defect. Recorded so it is not
rediscovered.

Ownership is decided per 32-block cell against that cell's OWN bounding sphere, whose centre
`TesselatedChunk` places at the geometry extents midpoint - so a cell holding only a tree canopy
and the cell holding the trunk beneath it can have centres up to `32 * sqrt(2)` apart and fall on
opposite sides of the engine's range test. Vanilla genuinely draws the canopy and genuinely does
not draw the trunk; the mask reads both correctly and the cache fills in the rest.

The only safe correction is to deny a column whose cells disagree, which reinstates most of the
46-block sphere slack the exact rule exists to remove, concentrated on exactly the sparse-geometry
columns that produce trees. `.dlexact off` already demonstrates that trade in one command, at the
cost of the full ring. Do not rebuild it as a new rule without a product decision first.

## Complete columns are unreachable, and two features wait on them

Measured this session and unsolved. Both the whole-mesh skip (`.dlskip`) and the radial handoff
need a column owned from bedrock to sky, and the underground cells cannot be owned: solid stone
with no exposed face holds no mesh, and a chunk nobody has visited was never tesselated, so
neither reports drawn.

- `0 owned draws skipped` in **every log ever recorded**, and `handoff 0 blocks` with `nearest
  incomplete 0 blocks`, so `.dlmask off` is not a working fallback either.
- Counting only the band each cached mesh occupies was proposed and **measured worthless before
  being built**: `.dlskip why` reported 0 of 1248 sections would gain, because the cells the mesh
  occupies were not owned either. Do not rebuild that without re-running it.
- 0.3.159 produced the first fully-owned columns this world has recorded - five of eighty-one - by
  fixing the air/no-sphere threshold. Whether that is enough for an aligned 2x2 block at L0 is
  unmeasured; `.dlskip why` answers it.

## Terrain slabs: optional exact-mode verification debt

Surface-only terrain slabs are implemented, human-accepted, and the 0.3.143 default. The former
sink experiment and default decision are closed. Two non-blocking measurements remain:

- **The half-block cave-boundary branch has no dedicated check.** `CollectSideWithCaveCoverage`
  handles a neighbouring slab covering only the lower half of its top cell, and nothing exercises
  that specific branch. Its non-slab behaviour is regression-covered: `slabfield --half-levels 0`
  produced bit-identical meshes to the baseline over 120 real sections with cave culling on.
- No controlled frame-time benchmark isolates the packed shader early exit. The owner did test the
  complete surface-mode 0.3.142 build in the scene that exposed the regression and reported very
  little performance cost; paired cache geometry supplies the quantitative result.

## The blend band is circular by construction

Not a defect introduced this session, and the owner accepts the band as it stands - recorded so it
is not rediscovered a fourth time. Confirmed from a live `.dlband map`: concentric rings, full
strength to about 190 blocks, fading to nothing at about 310.

Two independent causes were recorded. **The first is closed as of 0.3.159**: ownership is no
longer refused by a radius, so the footprint the band measures from now follows vanilla's own
chunk edges rather than a disc 62 blocks inside them. The band has not been looked at since, and
its inner offset moved with the ring (46 blocks to 16), so its shape and placement both want a
fresh look.

The remaining cause is intrinsic:

- A chamfer distance field's level sets are smooth curves however blocky the seed is, and the
  weights are chosen specifically to stay within 2% of Euclidean.

If it is ever revisited: step the ramp on 32-block chunk edges rather than 8-block cells. The
"seed from vanilla's loaded footprint" half of this note is done.

## Seam band textures and lakebeds: what Session 133 left open

- **dev.65-dev.66 unplayed.** They change only the clarity default and reset a saved clarity once; check that the log
  shows the reset for a file saved at 40, that it does not repeat on the next start, and that the lake still matches.
- **Water layer and grain.** At the capture our water let through 0.69 of the bed against the game's 0.74, and the surface
  grain still scales by the water colour, not the light (G330 fixed shore foam only; grain 1.6 accepted). Not raised by the
  owner after dev.64; measure before changing.
- **The ~3% residual under water** is attributed to our water surface standing higher than the game's. Not measured.
- **Water surfaces count as ground tops** in the terrain-shadow height loop (`LodMesher`, no liquid skip). Disproved as this
  symptom's cause; not shown to be visible anywhere.
- **NVIDIA** is untested for dev.62-dev.66. Sand and gravel turns and grass mirrors follow the engine's code and are covered
  by the owner's overall verdict, not checked case by case.

## Seam blending, block textures and the master toggle: what is open

The base pipeline shipped and was human-tested through 0.3.139. Forest Floor's top-texture fix in
0.3.164, the saved master switch in 0.3.165, and the lifecycle corrections in 0.3.166 are
source/check verified only. The five findings from the 0.3.165 review are complete and recorded in
`dev/history/DONE.md` and Session 72.

### Placed-block recapture invalidation: FIXED, entry removed

The correction this section asked for - return changed/not-changed separately from the edge
mask, and call MarkChanged for every content change including EdgeNone - is implemented in
`LodPipeline.ApplyOneCaptureResult` and carries G138 in its comment. Verified against the
source on 2026-09-04; the section duplicated one the top of this file already marked fixed in
0.3.189. Recorded rather than silently deleted so the next reader does not re-derive it.

### Blend-toggle acceptance still open

- Exercise startup-off, on-to-off, off-to-on, rapid double toggles, a world change with workers busy,
  table-refresh failure, and Forest Floor in game. Run a controlled performance comparison before
  describing the switch's benefit quantitatively.

### Earlier verification debt

- **No benchmark was run.** The band costs one texture fetch inside it plus a bounded field rebuild;
  block textures add a fetch on textured fragments and a mip-level computation. Both are expected to
  be small and neither is measured. A paired route would settle it.
- **Only the packed render path draws block textures.** The legacy path and the non-packed indirect
  path carry no block slots and are unchanged; they have not been exercised against this work.
- **Near-field suppression now defaults to zero.** The artefact it guarded against - coarse cached
  geometry at arm's length in cells vanilla never proves, typically underground - has not been
  re-tested. `.dlnear 48` restores it. The owner's 2026-09-28 screenshot (Session 112) shows coarse
  strips close to the player that the 48-block floor would have hidden. By inspection of that one
  frame they are the stand-in route (G269, G270), not cells vanilla never proves.
- ~~**The unload-hole fix is a mitigation.**~~ **Answered in Session 70 and closed.** It was
  never about unload timing. The 16-block margin was burying two seam defects - a wall charged to
  the wrong ownership cell (G136) and a crop cube claiming an occlusion vanilla does not provide
  (G137) - and with both fixed the margin defaults to zero. `.dlholes` remains the diagnostic if a
  hole recurs, but a hole that only `.dlband overlap` closes is now evidence of a third cause
  rather than of loss latency.
- **46 blocks resolve no texture and 241 keep per-position colour.** Neither figure has been checked
  against what ground it actually covers.
- **Grass keeps the established olive tone.** The distant colour pipeline blends soil and grass by
  the SIDE texture's coverage, which is long-standing tuned behaviour and was deliberately not
  touched while the texture work was in flight. If grass now reads correct in pattern but brown in
  tone, this is where to look.
- Water, thin cover and cliff sides: water and plants are untextured by design, and side faces use
  the up-face texture rather than a side one.

## Renderer optimisation sweep is closed; one optional subtree A/B remains

Session 61 measured every unfunded candidate before building it. Sixteen-MiB pages saved only two
of 76 observed batches while increasing committed cluster-arena memory from 200 to 368 MiB. The
camera-relative command/record/box stream is 116 bytes per command and peaked at about 239 KiB per
frame, below 100 MiB/s even around 400 FPS. Direct GPU timestamp pairs then measured split-far cull
dispatch at 25 us p95 and p99, with 108 us as the largest interval maximum. Larger pages, a
region-anchored record rewrite, and two-tier cluster culling are therefore rejected on measured
payoff. Narrative and exact route figures are in `dev/history/DONE.md` and Session 61.

The only surviving obligation from this candidate list is a controlled
`VINTAGEHORIZONS_SUBTREE_HEIGHT_CULLING=0` A/B in one settled view. It is optional confirmation of
an already answered feature whose complete theoretical ceiling was about 2% of frame time; do not
mistake it for a funded optimisation.

**Explicitly not recommended, with reasons, so they are not re-proposed:**

- **No third depth stage or previous-frame HZB for far-on-far occlusion.** Split-far already removes
  most far commands, front-to-back order plus early-Z caps the shading cost of what remains, and the
  plan permits only one cached-on-cached strategy. Diminishing returns against real synchronisation
  cost.
- **No verdict hysteresis or temporal damping.** With a conservative mapping restored, a remaining
  knife-edge flip is draw-safe by construction - a hidden thing drawn for a frame, never a visible
  thing missing. Damping would add cross-frame GPU state to suppress something that no longer
  reaches pixels, and would mask the next real conservatism defect.
- **No finer-than-4x4 clusters, no GPU-owned LOD selection, no water batching.** Each is a
  measured-branch decision the plan already gates correctly, and nothing measured so far justifies
  any of them.

## Cached terrain lighting: the sky band is the only untested part left

The four terrain lighting corrections are **done and human-tested** - shipped in 0.3.51, and
the owner reported the result substantially better with nothing else regressed. The
mechanism, the measurements and the disproved theory are in `dev/history/DONE.md` and
session 40; G50 carries the durable rule.

**Owed: one look at the far dissolve band**, the edge where cached terrain fades into sky, at
dusk and at night, flipping `.dllight sky`. Shipped in 0.3.52 and not yet seen. It is
identical in full daylight, so midday shows nothing. Measured effect: about 20% too dim
through dusk and about 60% too bright on a moonlit night before the correction.

**Open, small, and deliberately not done here:** all five switches default on and none is
persisted. If the owner keeps them on after testing, they can collapse into the shader
unconditionally and the command can go. Nothing depends on that; it is cleanup.

**Sequencing note, now spent.** The Phase 3 fast shader was gated on this lighting being
settled, and it has been written (0.3.53). It is not a port: both paths compile from one
body file and differ only in where the per-section values come from, so a pixel difference
is a wiring bug rather than a transcription slip. The `sky` correction above is the one
part of that body a human has not accepted yet - if it changes, both variants change with
it, which is the point of the arrangement.

## Batched terrain drawing is established; its legacy-occlusion A/B has not been run

Phase 3 of `dev/plans/PLAN_GPU_DRIVEN_TERRAIN_RENDERER.md` is complete in source and, since
0.3.69/0.3.70, has been played. Opaque cached terrain draws from the regional arenas with one
multi-draw per page set instead of one call per section, behind `.dlgpu on` and
`.vhindirect on`, saved per install since 0.3.71.

**Established:** the indirect shader variant compiles on the owner's hardware (RX 9070 XT, GL
4.3 core, GLSL 4.60), the batches draw, and the picture was reported correct across two
sessions. The measured draw-call collapse from session 39 stands: 87-182 opaque submissions
per frame become 8-19 multi-draw batches on the frozen route.

**Still owed:** an honest comparison against the former path. Batching suspends the delayed
occlusion queries, which were worth 170 to 500 FPS on a hill view in session 34, so the useful A/B is
the product-default batching-plus-cluster-culling path against the established per-section path with
occlusion queries - not batching against itself. Nothing has run that comparison; the current
default was accepted from the complete renderer's broader evidence, not from this isolated A/B.

## Phase 7: packed format and regional-memory policy complete

The source path is complete. Greedy opaque rectangles now have an exact three-word record:
four 7-bit X/Z endpoints, two quarter-block 16-bit heights, three face bits, and the unmodified
32-bit RGBA/tint payload. That is **12 bytes instead of 88**, an 86.4% reduction from the accepted
four-vertex/six-index representation. Eight bytes cannot retain those semantics; sixteen adds no
fidelity. Workers write packed records directly beside the expanded arrays, a separate bounded
regional arena publishes them, and `lodterrainpacked` pulls four unique corners per quad while a
shared index pattern emits the same six triangle indices.

`.vhpacked on|off` provides an immediate, session-only visual comparison. The scriptable gate is
`VINTAGEHORIZONS_GPU_PACKED=0|1` or `bench-windows.ps1 -GpuPacked 0|1`; keep arenas and indirect
drawing on in both halves. Version 0.3.105 retains only the selected regional representation. A
missing payload, arena, page, shader, upload, or draw falls back to the established per-section
renderer rather than requiring a second regional copy.

**Source evidence:** the fast tier passes 3,911 assertions. The 782 packed-format assertions cover
all six faces, L0/L1/L3/L6, the 14-bit height limit, every tint/material alpha band, quarter-block
cover, degenerate rectangles, rejection cases and exact decoded equality with the expanded mesh.
Arena replacement/fence lifetime, byte-for-byte upload, padded indirect commands, batching and
static shader structure and the indexed-only backend are separately pinned.

**Primary-driver result from 0.3.85:** visual parity passed, but performance did not. The owner
reported the same scene at about 300 FPS expanded and 260 FPS packed, approximately 0.51 ms or 13%
slower. The first backend decoded six independently generated vertices per quad while the expanded
indexed path shaded four unique corners. That draw-arrays implementation is rejected.

0.3.86 keeps the 12-byte record and uses one reusable `0,1,2,0,2,3` index pattern, rebased by four
virtual corners per packed quad. This restores four decoder invocations per quad without restoring
per-section index storage. The owner's same-view comparison reports exact visual parity and the
exact same FPS with packing off and on. The indexed revision therefore recovered the full 0.3.85
loss. Packing is performance-neutral in this scene rather than a standalone FPS optimization, and
the primary-driver format/draw-topology gate is accepted.

**Final primary-driver memory decision, 2026-08-25:** a controlled ABBA route with clusters pinned
off measured 2.4392 ms expanded and 2.4367 ms packed, a -0.10% delta below repeat variation. The
indexed decoder is therefore timing-neutral on this route. The mirror now retains exactly one
regional form: expanded, whole-packed, or clustered-packed according to the selected path. On the
same route the product-default cluster copy was about 90.33 MiB live against about 833.7 MiB for all
three former copies, removing roughly 89% of live regional duplicate bytes. This is not a claim
about total process memory because legacy meshes remain resident.

The owner retired the second-driver requirement on 2026-08-25. This does not establish portability;
it removes that evidence from the project scope.

### Phase 8 cluster results: the correctness gate is closed

The implementation, preset ladder, rejected margin search, real-command suppression measurements,
failed 0.3.99 sky guard, and the 0.3.100 capture instrumentation are completed history in
`dev/history/DONE.md` and Sessions 47-50.

**The flicker is fixed in 0.3.101 and human-accepted.** The cause was the HZB texel-mapping defect
recorded as G96, not the cluster ranges, the depth margin, the sky silhouette, or a missing texture
barrier. The 0.3.100 two-bucket capture was never run: the defect was found by source tracing and
proven on a deterministic fixture instead. `.vhflicker` remains available and is now most useful for
confirming that the sky guard has gone idle.

Phase 8's implementation and correctness branch is closed. `.vhsplitbias` is gone and the sky
guard was measured, found costly, and removed before 0.4.0. The owner retired a corrected-mapping
suppression/FPS re-measurement on 2026-08-25, so the older figures remain historical and must not be
quoted as current. Metadata/dispatch cost and turning/streaming behavior now belong to the remaining
Phase 9 hardening coverage rather than to a reopened Phase 8 experiment.

Do not repeat the stage ladder or split-bias values, re-add a sky guard, or add a texture barrier
without new evidence. The margin ladder behaved the same at 4/16/64/256 steps because the flip was
between real depth and the exact clear value; the guard inspected outside the rectangle while the
hole lay inside it; and the HZB reduction reads and writes disjoint, explicitly clamped mip levels,
so the same-texel feedback condition for a barrier has never been established.

## Change-locality has one cheap cold/moving verification left

The owner reports that join-time warm-up is smooth after the loading-protocol rebuild, so the old
237-MiB-per-15-seconds burst remains sizing evidence rather than an open player-facing stutter.
Change-locality itself still has one cheap evidence gap: the one-edge-per-change result comes only
from a frozen, warm
profile, which produces no first-time captures. A cold or moving route should show two edges
per change and a smaller saving; `ChangeLocalityChecks` pins both cases, but neither has been
run in game.

**Corrected in the GPU plan too.** `dev/plans/PLAN_GPU_DRIVEN_TERRAIN_RENDERER.md` carried
the same withdrawn inference and has been fixed, with the consequence spelled out there:
arena retirement and reclamation must be sized for a burst during load rather than a
sustained trickle, and settled play does not exercise that path enough to validate it.

## The mask default is settled; what remains is coverage, not the decision

**The band is closed** (0.3.16, human-confirmed 2026-08-19). It was the engine's per-frame
range cull, which no per-chunk signal reflects; see G43 and session 29. **The mask became the
default in 0.3.17** on the owner's decision.

**The frame-rate question is now answered well enough to stop blocking on it** (2026-08-20,
in-game averages on 0.3.23, mask off against on):

| vanilla render distance | mask off | mask on | |
|---|---|---|---|
| 320 | ~315 FPS | ~310 FPS | mask costs ~1.6% |
| 1024 | ~180 FPS | ~190 FPS | mask gains ~5.6% |

The sign flip is the useful part, and it is not "the mask culls more at range" - that would
predict a gain at both distances. With the mask off, cached terrain is suppressed inside a
plain circle; with it on, that circle is pulled in to `MaskNearFloor()` and the per-cell mask
decides instead, so the mask SUBMITS MORE cached geometry and discards it per fragment. That
trade is paid in fragment shading, which is GPU work. At 320 the scene is CPU-bound at
~315 FPS, so only the mask's own overhead is visible; at 1024 it is GPU-bound and the saving
dominates. See G52.

**The default is therefore defensible in the regime that matters:** the distance where the
mask costs anything is a distance nobody runs this mod for. The owner's verdict was that the
difference is negligible either way and the picture is much better, so it stays.

Still owed, but as ordinary coverage rather than a blocker:

- **A controlled benchmark, demoted.** Two samples, one per condition, no alternation, and
  the in-game average may have started before the mask texture finished rebuilding - which
  penalises the "on" figure, so the 1024 result is if anything understated. Run it with
  `-ChunkMask` against a run without; the harness pins the variable in both directions since
  0.3.17, so an unflagged run measures the radial path rather than whatever the sandbox had
  saved. Nothing has been benchmarked since 0.3.9, so the culler rule, the atlas resync, the
  air exclusion, the draw-range clause and the stored exclusion bit still have no number.
- **The visual matrix.** Water, shoreline and cliff were confirmed individually on 0.3.23.
  Boundary flicker, approach popping, cave and structure have never been.
- **Anything that only appears away from this machine:** multiplayer, other drivers, long
  sessions. A default reaches all of them.

Reverting the default remains one line and the saved setting keeps working, but there is no
longer a live reason to expect that to be needed.

### Standing constraints

- Keep air owned in the tracker. The column aggregate feeds the radial handoff and 0.3.3
  proved what happens when it collapses. Exclude air from the mask texel only, and keep the
  exclusion stored per cell so the wholesale rebuild honours it without a chunk lookup (G45).
- Any new ownership rule stays gated on `ChunkMaskEnabled` until it is visually confirmed.
- Do not trust a CPU-side diagnostic to prove a rendering subsystem healthy. Through two
  sessions every one of them reported health while a band of world was missing, because they
  all consumed the same incomplete signal. Make the picture answer.
- Before adding an ownership rule from reasoning, read the engine's IL. Every confirmed
  finding across sessions 28 and 29 came from the decompiled game or from the owner's
  screen; none came from reasoning about the mod.

### Reading the periodic log

- `stale committed found` non-zero once settled means committed ownership is surviving after
  vanilla stopped drawing and the one-second re-confirmation is not reaching those cells.
- `count repairs` should always be zero; any figure is a bug in the ownership aggregate.
- `mask resyncs` should settle near zero. A steady non-zero figure means an incremental
  update path into the atlas is still missing and the once-per-second rebuild is hiding it.
- `denied beyond view distance` counts cells refused ownership because the engine
  range-culls them. A steady non-zero figure while moving is normal and is the trailing
  annulus being released; zero while travelling means the draw-range clause is not running,
  which is how the band returns.
- `drawn-but-empty chunks` is expected to be large and means nothing is wrong: it counts
  sky. Read the corrected G40 first.
- `drawn-without-geometry` and `owned without geometry ... per Y` are dominated by buried
  chunks with no exposed faces, which hold no mesh and are invisible. A blanket rule denying
  those cells ownership would strip it from everything underground and repeat 0.3.3.

## Renderer scaling after delayed occlusion

The accepted current-renderer sequence remains
`dev/plans/PLAN_MAIN_THREAD_PERFORMANCE.md`; the staged follow-on is
`dev/plans/PLAN_GPU_DRIVEN_TERRAIN_RENDERER.md`. Phase 0 capability feasibility and Phase 1
source/harness work are complete and recorded in `dev/history/DONE.md`. Open work is:

- Owner-check that the next correctly versioned playable artifact is visually and
  behaviorally indistinguishable with `VINTAGEHORIZONS_GPU_RENDERER=off` and `shadow`,
  including shader reload, a world change, mod deferral and shutdown.
- Let the owner establish FPS baselines/noise. A temporal-occlusion comparison must place
  cached terrain behind vanilla foreground and prove the client is uncapped (G58); the
  aerial Bodanboys pair does neither feature attribution nor Phase 1 acceptance.
- Do not begin a visible fast path until its phase is approved. Phase 2's real regional GL
  shadow buffers also need an explicit bounded dual-residency memory ceiling.

The renderer rejects off-screen quadtree nodes, distance-capped sections, fully
vanilla-owned sections and back-facing opaque triangles; submits opaque sections nearest
first; runs after vanilla terrain; and reuses asynchronous exact-geometry query results to
skip later opaque submissions. Completed rendering narrative lives in `dev/history/DONE.md`.
The accepted owner evidence is:

| change | off | on | frame-time reduction | owner verdict |
|---|---:|---:|---:|---|
| opaque back-face culling | 218 FPS | 260 FPS | about 0.74 ms | no visual difference |
| opaque front-to-back submission | 149 FPS | 173 FPS | about 0.93 ms | no visual difference |
| post-vanilla cached pass | 148 FPS | 179 FPS | about 1.17 ms | minute distant changes; entirely acceptable |
| delayed exact-geometry occlusion, stationary | about 170 FPS | nearly 500 FPS | about 3.88 ms | accepted after motion/seam/edge guards |

All four are default-on in 0.3.37, with `.dlbackface off`, `.dlfront off`, `.dlocclusion off`,
and `.dltemporal off` as session-only fallbacks. Delayed occlusion defaults to the aggressive
profile; `.dltemporalprofile safe|aggressive|extreme` exposes the safety and artifact limits.
The first three rows are same-view A/Bs. The temporal row and its roughly 250-350 FPS motion
range are sequential owner playtests across evolving builds and areas, not a controlled
benchmark. The rejected same-frame proxy/query prototype remains rejected: delayed queries
over real geometry after vanilla depth are a different design. Remaining work:

- Run a controlled alternating 0.3.37 `.dltemporal off/on` comparison in the same settled
  view, plus a second pair during sustained streaming. Quantify the final edge guard rather
  than inferring its cost from the earlier profile ranges.
- Repeat on another driver/machine and cover multiplayer, caves/structures, vertical
  look transitions, long turns, teleports and long sessions. The accepted evidence is one
  owner, machine and world.
- Watch `.dlinfo`: global invalidations should follow profile/view thresholds rather than
  mesh-upload cadence; stale results may occur but must never hide terrain; seam and
  turning-edge protection should rise only in their intended cases.
- Measure remaining CPU draw-submission time before choosing regional combined buffers,
  multi-draw, or instancing. Use the proposed GPU-driven plan's Phase 0 noise floor and
  independent regional/HZB go/no-go gates rather than treating the whole vision as one
  rewrite. Keep visibility independent from residency and persistence.

### Existing near-handoff coverage

The approved rendering design is
`dev/plans/PLAN_CHUNK_AWARE_VANILLA_HANDOFF.md`. Its phases are now built: GPU mask
publication, shader sampling and the CPU whole-mesh skip all exist and, since 0.3.6,
actually run, and since 0.3.16 they do so without the band. What remains is evidence and the
ordinary coverage recorded at the top of this file; the ship/shelve decision is closed.

Measurement still owed:

- Convergence of the readiness-driven handoff at join and after a teleport. The derived
  radius starts small, showing more cached terrain near the camera than the old constant
  did until the tracker converges; duration and visibility are unknown.
- The single-unowned-pocket case: one column near the camera that never becomes ready
  collapses the global radius and restores overlap everywhere. How often that happens in
  play is the evidence for whether the per-cell mask earns its cost at all.
- Teleport and live view-distance change at runtime; both are harness-only today.
- Whether state-agnostic maintenance and the derived handoff cost measurable frame time.
  Repeated alternating runs are required; the existing pair is one run per side inside the
  lap spread.
- Cache-only, vanilla-settled, moving-frontier, large-cache, teleport and
  view-distance-change scenarios, before claiming neutral or improved performance. Nothing
  has been benchmarked since 0.3.9, so the culler-based ownership rule, the once-per-second
  atlas resync and the air exclusion are all unmeasured.
- Independent residency must stay preserved: suppressed fallback should remain warm without
  triggering unload, reload or remesh churn.

Human-reported and still open:

- Approaching terrain fast, cached and vanilla briefly fight where vanilla has just loaded.
  This is ownership gain latency and fails in the safe direction. **It became objectionable in
  Session 112:** under a whole-footprint coarse stand-in it showed as floating slabs over new
  ground (G269, G270). 0.4.135 takes the shorter path this entry asked for: announced chunks are
  rechecked every frame until their mesh is up. Open until the owner's exploring test; see the
  stand-in section at the top.
- **Land colour: four causes found and fixed, 0.3.18 to 0.3.20.** The tile-to-tile step is
  human-confirmed fixed ("it looks so much better"); the follow-up green correction in
  0.3.19 has not been seen yet. Original diagnosis follows. Neighbouring cached
  sections rendered as dramatically different flat colours - one green, the one beside it
  brown. `Block.GetColorWithoutTint` answers grass-covered ground with a RANDOM pixel of the
  grass texture, and a palette entry is registered once per section, so each section painted
  its whole surface with its own draw. Measured in the 2026-08-19 cache: 38 stored colours
  for `soil-low-normal` across 1,041 sections, per-channel sd 30-39, while deterministic
  blocks had sd 0. One colour per block id now, averaged and cached, with existing caches
  corrected on load. See G46.

  The same person then reported the agreed-on green itself slightly off, and named the season
  as a suspect, correctly. A seasonal colour map is sixteen shades per point in the year with
  the row picked per block from a position hash, so a field is all sixteen mixed and one
  sample was up to a quarter off in red. 0.3.19 averages the tint over 64 positions. See G47.
  A screenshot on 0.3.19 showed distant grass still substantially greener than vanilla's,
  and the owner guessed the grass and tree colours looked swapped - which was literally true.
  `GetRandomColor` and `GetAverageColor` return opposite channel orders (G48), and grass-
  covered ground is the main thing the engine answers with the former, so grass alone had red
  and blue exchanged. Under that sat a larger fault: vanilla composites untinted dirt with a
  two-thirds-opaque grass overlay and tints only the grass (G49), and the mod tinted
  everything, which removed the olive and nearly all the blue. 0.3.20 fixes both.
  0.3.20 was reported better but still not perfect, and the reason was measurable:
  `GetAverageColor` samples four pixels, and for the see-through grass layer those four also
  decide how much dirt shows through - 0.573 against a true 0.687, a fifth too much dirt.
  0.3.21 reads the whole texture and now reproduces vanilla's blend exactly.
  **What the playtest has to say:** whether distant grass now reads the same as the meadow
  underfoot, and whether sparse/very sparse ground and the non-grass surfaces still look
  right - the change touches every block vanilla draws in the TopSoil pass.

- **Lighting, not colour, was the next thing - and it is resolved.** 0.3.21's albedo was
  accepted as correct, and the owner then found the match held at some times of day and broke
  at others by sweeping the daylight cycle with the season held still. That is the lighting
  half: vanilla never darkens up-facing ground as the sun drops and the mod did. 0.3.22
  adopts vanilla's rule, and the owner confirmed it across the daylight cycle and asked for it
  to stay default. Still unjudged: cached water takes the same floor and was not looked at
  separately, and no one has checked whether flat ground now reads too bright at dawn against
  its own surroundings rather than against vanilla.

- **The seasonal blend weight: FIXED, and the entry that was here is superseded.** Carried as a
  hypothesis from Session 31 and settled in Sessions 74 and 75. The divergence was real and
  larger than the "roughly a third" estimated here - up to 0.85 of weight, with the sign flipping
  around temperature 128, which is why no single global correction had ever worked. The shader now
  computes the weight itself from the climate field, so there is no CPU weight left to disagree
  with. The general lesson outlived the instance and is G144: the engine's CPU colour call is not
  what the engine draws, and it has now differed twice.
- **Water seams are fixed and human-confirmed (0.3.23); one measurement is still owed.**
  See G51 and session 31 for the cause. The 2026-08-20 log reads `974 seam repairs` beside
  `599 meshes` at the 30-second mark - non-zero as designed, and the same join reached its
  100-mesh mark in 6.6 s, so the repairs did not cost visible fill-in time. Whether the count
  SETTLES is still unknown: `Stats after 30s` fires once, so one sample is all an ordinary
  session produces. A second reading needs `VINTAGEHORIZONS_STATS=1`, which prints every 15
  seconds; a figure still climbing after terrain stops arriving would mean a repair is
  re-queueing itself.
- Re-run the visual matrix. The 2026-08-18 playtest was reported acceptable overall, but
  seams, boundary flicker and approach popping were not separately confirmed, and no cliff,
  water, cave or structure case was reported individually. Nothing in the matrix has been
  re-run since the mask began working. Water, shoreline and cliff were each confirmed
  individually on 0.3.23; seams elsewhere, boundary flicker, approach popping, cave and
  structure remain unconfirmed.

### Documentation and baseline

- Repeat the recorded hardware/settings/config benchmark on the eventual release candidate if its code or sandbox state differs materially.

### Renderer scaling

- Human-check clipping and turn-around behavior on the thousands-section build. Automated
  scaling now covers 3,132 persisted sections; the controlled 601-section pair remains the
  causal traversal comparison.
- Complete the owner runtime-equivalence check for Phase 1 using the next correctly
  versioned playable artifact. Keep owner-run FPS/noise evidence separate from source and
  capability evidence. After that gate, seek approval before Phase 2 creates real regional
  GL shadow buffers; no visible fast-path phase is approved.
- Decide whether startup configuration should change from unlimited cached drawing. The
  `.dlconfig` scale and its `Defaults` button now use 32,768 blocks, but that player-facing
  choice is not a controlled far-cap benchmark. The mask's benefit scales with vanilla
  render distance (above), so the two interact: a larger cap makes the mask worth more,
  not less.

### Low-priority coverage and verification debt

- Keep the report of cached terrain becoming coarser during extreme fast flight. The owner
  has played extensively since and does not see it in normal gameplay; those speeds are not
  normally achievable, so this is deliberately demoted rather than removed. If it becomes
  visible again, `.dlcoarse` already separates storage, mesh-worker, scheduling-slot and
  unexplained waits. Read `coarse cover waits` before changing a budget.
- The brief cached/vanilla fight is not limited to extremely fast approach: the owner met it while
  exploring new ground in ordinary flight (Session 112). It resolves toward safe overlap, not a
  hole; 0.4.135's fix is tracked in the stand-in section at the top.

## Flagged decisions awaiting human evidence

- **The arenas are gated on capability the indirect path does not use.**
  `LodGpuCapabilityPolicy.Evaluate` only reports `Tier1RuntimeValidated` when the HZB
  requirements - compute shaders, image load/store, a validated depth copy - all pass, and
  the arenas only attach behind that flag. Indirect drawing needs multi-draw and the arenas
  and nothing else, so on a driver with MDI but no compute it would be refused for no
  reason. Not touched here deliberately: that flag also gates the measurement shadow whose
  accepted numbers were taken under it, and everything validates on the owner's machine, so
  changing it now would alter a validated path to fix a case nobody has hit. Revisit when
  Phase 4 splits the gates anyway, or if a second machine refuses.
- Should new/startup configuration remain unlimited, or adopt the `.dlconfig` Defaults
  value of 32,768 blocks after a controlled benchmark and playtest?
- Does visual quality permit more aggressive off-screen GPU eviction without noticeable turn-around stalls?
- Is the hybrid's one-time chunk handoff pop preferable to any residual overlap? The
  "cliff/water seams" half of this question is closed: the seams were the mesher's frontier
  rule, not the handoff, and both cases were confirmed clean on 0.3.23.

## Verification debt

- The readiness tracker has five isolated runs across moving and stationary routes: no probe
  errors, no dropped events, no renderer phase at 25 ms, 18-28 microseconds average frame
  cost, zero steady-state allocation after a single 377 KiB construction, and 232 of 441
  columns fully owned. A recurring multi-millisecond outlier is attributed to a blocking
  `IsChunkRendered` call by inference only. Teleport, live view-distance change, multiplayer,
  and long soaks remain uncovered.
- The readiness-driven handoff held 192 blocks stationary and 160-192 blocks moving against
  a 64-block constant, with zero fallback samples and the applied radius never exceeding the
  measured ownership bound. Frame rate is neutral within noise rather than proven neutral,
  and no CPU or GPU saving exists yet because suppressed fragments are still rasterized.

- Two one-way 1,600-block capture-frontier runs started with zero active VH databases and
  `0 sections from cache`. Both had zero VH ticks at or above 25 ms; capture backlog stayed
  within 20 results / 1.61 MiB / 234 ms and converged during the endpoint cooldown. The
  first run generated server-save terrain and the second reused it, so aggregate FPS is
  not controlled A/B evidence. No person watched the cold route in motion.
- Asynchronous mip propagation now has a 120-second movement/capture convergence soak,
  graceful restart, deliberate interruption after a durable `ApplyToParent` write,
  successful recovery of one persisted obligation, and a third fresh process reporting
  zero obligations. Both dedicated client/server and integrated-singleplayer durability
  are established for the guarded routes.
- The complete game-backed Release tier passes 1,533 assertions, including the Session 24
  handoff/shader coverage, readiness and water-frontier suites, delayed-occlusion state/view/
  seam/edge coverage, and static renderer/query/default wiring. A real game process still
  supplies the only end-to-end proof of callback ordering, renderer cost, and GPU behavior.
- The world-stable color coordinate, removed approach sink, and conservative radial
  handoff have source/build evidence and a packaged playtest. The user found the first
  render-fixes package better but still observed cached/vanilla mixing; the latest radial
  package has no completed human result. The hybrid's readiness model now has source/
  harness evidence and pixel-neutral renderer wiring, but runtime convergence/timing,
  visual seams, GPU cost, and net performance remain open.
- Live server-assist transfer exercises network request state end to end. An integrated
  command-generation run discovered 211 sibling keys, forced one retryable miss, and
  installed that exact key plus 62 others. Natural miss frequency and default-sweep
  sibling-cache behavior remain unmeasured.
- Cached bounds and projection hysteresis pass 30 isolated assertions. The corrected long
  warm-cache route completed with five projection resets and no tick hitches, and human
  review found motion smooth with no noticed clipping. The earlier route screenshots were
  sky-biased; cold terrain/coverage arrival still needs visual review.
- Visibility-aware traversal passes source/harness checks and a controlled same-cache
  601-section route: selected nodes fell 64.2%, average traversal 19.8%, and average draw
  submission 9.3%, while both sides retained 543 meshes with zero evictions. A later
  3,132-section automated route bounded renderer queues and converged, but aggregate FPS
  is not a controlled comparison and human motion review remains.
- Incremental render-dirty scheduling passes 20 focused assertions and a functional
  601-section moving/rotation route that settled every waypoint and converged all guarded
  queues. A later 3,132-section route supplied functional scaling evidence, but there is
  no controlled old/new scheduler comparison or human review of this build.
- Mesh snapshot/upload budgets pass deterministic accounting/progress checks and a
  zero-warning Release build. A 12,800-block cache-growth route processed 94,285
  snapshots/uploads, bounded sampled queues to 18/four items, measured direct GL upload
  below 6.9 ms, recorded no 25 ms renderer phase, and converged. No person watched visual
  replacement behavior and no second driver has been measured.
- Revisioned persistence passes injected failure/retry, repeated mutation, pending
  coalescing, 300-key drain, and newest-row restart checks. A 3,132-section runtime route
  reopened the cache, wrote 138 revisions, and ended with zero unsaved/backlog/errors.
  Persistent-failure timeout reporting has source/check evidence but has not been forced
  inside a game process.
- Capture publication is source-bounded and passed a warm-cache same-route before/after
  run: its maximum fell from 12.038 to 5.732 ms and backlog peaked at 9 results / 0.70 MiB /
  93 ms. One admitted result remains non-preemptible; unseen terrain and interrupted
  shutdown were not exercised.
- A warm-cache join adopted 558 sections with an 11.180 ms worst Vintage Horizons tick
  and no 25 ms hitch. Background-load backlog reached 181 sections / 51.93 MiB / 11.531 s
  old and drained by 30 seconds. This is one client-only warm sample, not a cold/warm A/B
  comparison. Integrated recovery/postcheck processes later loaded 168 sections and
  converged, but they were correctness routes rather than join-performance evidence.
- A pinned dedicated-server sweep examined 3,249 dependency-aware positions, loaded 1,018
  existing columns, skipped 377 frontier columns, generated nothing, and verified 256/256
  sampled absent positions. Server pipeline ticks peaked at 17.874 ms with no 25 ms hitch;
  probe/load issue maxima were 3.945/6.004 ms. The server cache was warm, and
  savegame-sweep cadence remains unprofiled in integrated singleplayer.
- Completed transient generation produced 289/289 columns with zero timeouts or unusable
  height maps and preserved 256/256 sampled absences. This is one radius-8 dedicated-server
  absence-preservation run. A radius-12 integrated run separately generated 414 columns
  with no timeout/height-map failure and fed live sibling adoption, but all absence samples
  were excluded near the player; neither is a long/default-radius soak.
- Saturated assist now has off-thread-reader separation plus correlated setup/publication/
  admission, send, allocation, and GC-crossing evidence. The reproduced progress-log tail
  is fixed, but the old 32.450 ms sample lacks its raw correlated log and cannot be
  relabelled conclusively. All accepted runs cover one machine and one player at the
  elevated 64/s stress rate; default-rate, multiplayer, long-soak, and human review remain
  open.
- Two warmed steady-stationary on/off pairs measured about 0.7% lower average FPS and
  1.0% lower median FPS with allocation telemetry at roughly 445 uncapped FPS. Their 1%
  lows reversed direction, and ordinary capped-frame-rate overhead remains unmeasured.
- GPU bottleneck attribution remains unmeasured; CPU/render-thread findings must not be presented as proof that the shader or GPU is innocent.
