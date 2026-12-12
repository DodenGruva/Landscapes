# Session 155 — Fix NVIDIA `GL_INVALID_OPERATION` sampler-unit crash and isolate pass-entry GL error checks

**Date:** `2026-12-11`  
**Branch/commit:** `main` / `39b7f6d` (`0.5.4-dev.66`, not pushed)  
**Mod version:** `0.5.4-dev.66`  
**Assist protocol / blob / schema:** `1 / 5 / 6` (unchanged; no saved-setting changes)

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

On the owner's NVIDIA RTX 3060 Ti rig (driver `621.01`, Vintage Story `1.22.7`, GL Debug Mode enabled), builds from `0.5.4-dev.57` through `dev.65` hit a severe `GL_INVALID_OPERATION` flood (`11,901` error lines in `client-main.log`: `State(s) are invalid: program texture usage`) that hid the sun and cascaded into permanent session failures across cached terrain, indirect water, and cloud shadow projection. AMD RX 9070 XT tolerated the same state silently.

Decompiling Vintage Story `1.22.7` (`VintagestoryLib.dll`, `VSEssentials.dll`, `VSSurvivalMod.dll`) and tracing `VanillaShadowShaderPatcher.cs` and `git show b23aef8` established two linked root causes:

1. **Primary NVIDIA draw fault (G479):** `VanillaShadowShaderPatcher` tracked hooked programs in `activeByKey` keyed only by `(PassName, Oit)`. Vanilla and built-in game systems re-register shader passes under the same pass names (`"standard"` three times — `ShaderPrograms.Standard`, `SurvivalCoreSystem` smithing work item, and `ModSystemFpHands`; `"entityanimated"` twice for `Oit=false`; and `"instanced"` twice on `Event_BlockTexturesLoaded`), evicting the earlier programs from `activeByKey` so their `Use()` hook never ran. When evicted `ShaderPrograms.Standard` drew first (`SystemRenderSunMoon.OnRenderFrame3D`, `Opaque` 0.3), it bound `tex` (`sampler2D`) on unit `0` while all six injected shadow samplers stayed at OpenGL's default unit `0`. In `dev.57`, `vhHorizonShadowMap` changed from `sampler2D` to `sampler2DArray`, placing `TEXTURE_2D_ARRAY` and `TEXTURE_2D` on unit `0` simultaneously — which NVIDIA strictly rejects at draw time with `GL_INVALID_OPERATION`.
2. **Secondary cascade fault (G480):** Several mod render passes (`LodGpuOpenGlPackedDrawBackend`, `LodGpuOpenGlDrawBackend`, `DrawCloudShadowProjection`, `RenderLodShadowMapPass`, `RenderHorizonShadowMapPass`, `DrawWaterDepthBefore`, `DrawWaterOit`) checked `GL.GetError()` without draining pre-existing foreign GL errors at the outer pass boundary. A single foreign `InvalidOperation` left queued by the engine caused our first checked pass to blame itself and permanently latch off cached terrain, water, or cloud shadow projection for the session.

## Work narrative

Design and multi-round code review were run with ChatGPT Sol (`gpt-6.2-sol`) and Claude Opus (`claude`) until both gave `[APPROVE]`:

1. **Link-time sampler seeding (look-neutral fix, decision 161, G479):**
   - In `VanillaShadowShaderPatcher.cs`, added pure testable `ApplyInjectedSamplerUnits(...)` and `SeedInjectedSamplerUnits(ShaderProgram)` using raw GL `CurrentProgram` save/restore (`GL.UseProgram`, `GL.GetUniformLocation`, `GL.Uniform1`, `finally` restore; GL 3.3 safe).
   - Every successfully linked patched vanilla shader immediately seeds all six injected shadow sampler uniforms to their dedicated non-zero units (`10..15`, including hidden `vhHorizonShadowMap`) before any `activeByKey` replacement can evict its `Use()` hook. Moved `activeByKey` insertion inside the success branch and added a `Detail` log line reporting pass name, OIT mode, program ID, seeded count, and any replaced previous hooked ID.
   - Deferred object-keyed `Use()` hooks so `dev.66` remains strictly look-neutral (matching `dev.65` visuals on all previously working passes).
2. **Defensive `vhNoiseLut3d` unit assignment:**
   - In `LodTerrainRenderer.cs` (`BindNoiseLut3d`), always writes `vhNoiseLut3d` (`sampler3D`) to unit `28` before returning when `noiseLut3dTexture == 0`, preventing any `sampler3D` vs `sampler2D` unit-0 collision if the 3D LUT fails to initialize.
3. **Gated outer-pass GL error isolation without steady-state `glGetError()` stalls (decision 161, G480):**
   - Added zero-allocation `LodGlErrorIsolation.DrainPending(...)` (one `GL.GetError()` read on clean frames, bounded drain + single warning on stale flags).
   - Removed internal backend drains from `LodGpuOpenGlPackedDrawBackend` and `LodGpuOpenGlDrawBackend` (Round 1 review caught that nested drains swallowed caller setup errors) and exposed `IsWarmingUp` and `WillCheckErrors(commandBytes, recordBytes, boxBytes, requiredQuads, twoPass)` on `ILodGpuDrawBackend` / `LodGpuIndirectDrawer` (with `MaxQuadsPerCommand` tracked on `LodGpuIndirectBuilder`).
   - Added explicit `withCull` / `twoPass` flags to `LodGpuIndirectDrawer.WillCheckErrors(builder, withCull, twoPass)` so non-culled passes (`RenderLodShadowMapPass`, water depth, water OIT) pass `boxBytes = 0` and do not re-arm drains against `boxCapacity == 0` on every rebuild after warm-up (Round 2 review catch).
   - Moved opaque warm-up draining to `RenderFrame` entry (before `BeginTaaFrame()`) when `ActiveDrawer is { IsWarmingUp: true }`, leaving `DrawIndirectOpaque` to drain only on actual steady-state buffer growth with exact `nearCullActive` / `farCullActive` / `twoPassCullActive` gates.
   - Split `SubmitWaterIndirect` into pure-CPU `PrepareWaterIndirectCommands` + `SubmitPreparedWaterIndirect` so `DrawWaterDepthBefore` and `DrawWaterOit` pre-build exact indirect commands inside their outer `try/catch` failure handlers before checking `WillCheckErrors(waterIndirectBuilder!, withCull: false, twoPass: false)` (eliminating permanent `waterMeshes.Count` overestimation and catching `builder.End()` vanished-page throws cleanly, Round 2–3 review catches).
   - Added `CloudShadowProjectionStartupErrorChecks = 8` (re-armed on reload/resize) and `HorizonShadowMapBuilds == 0` gates so every pass drains foreign errors strictly before its first GL setup and only when an error check is actually armed (zero steady-state `glGetError()` syncs, preserving G373).
4. **Automated & live NVIDIA verification:**
   - Extended `TerrainShadowChecks`, `GpuRendererChecks`, and `WaterDepthPassChecks` (link-time seeding, `DrainPending`, warmed packed/expanded backend non-stalling gates, outer pre-setup drain ordering, and vanished-arena-page `builder.End()` fixture).
   - Extended `scripts/vanilla-shadow-check.py` to compile, link, seed, and draw all **25** patched vanilla shader variants (including `standard`, `entityanimated`, `instanced`) with `glGetUniformiv` verification and an unseeded negative control proving the unit-0 `sampler2D` + `sampler2DArray` conflict.
   - `VintageHorizons.Checks` (`Release`): **106,630 assertions, 0 failures** on both `1.22.0` and `1.22.7`. `scripts/vanilla-shadow-check.py`: all 25 variants + shadow fixtures passed on both `1.22.0` and `1.22.7`.
   - **Owner live test on NVIDIA RTX 3060 Ti** (`driver 621.01`, Vintage Story `1.22.7`, GL Debug Mode ON, 6-minute run including ~1,550 blocks of flight and `.reload shaders`; owner: *"It seemed to run fine. Everything looked good."*):
     - `GL_INVALID_OPERATION` / `program texture usage` / `InvalidOperation`: **`0`** (down from **`11,901`**).
     - `[Error]` / `[Fatal]` / drained foreign GL errors / pass failures: **`0`**.
     - `client-debug.log` confirmed all 12 patched shader links seeded `6/6` injected sampler units at both startup and `.reload shaders`, including all four predicted evictions (`standard` id `6 -> 138 -> 141`, `entityanimated` id `72 -> 144`, `instanced` id `123 -> 255`).
     - Packed clustered opaque terrain, GPU HZB culling, indirect OIT water (`water pipeline: oit (indirect)`), cloud shadow projection, and Farseer silhouettes all stayed active at **115–134 FPS average** (8,192-block reach, GL Debug Mode on).

---

## Delivered

- **Source & test checkpoint `0.5.4-dev.66` (`39b7f6d`):**
  - `VintageHorizons/src/Render/VanillaShadowShaderPatcher.cs` (link-time `SeedInjectedSamplerUnits` + `ApplyInjectedSamplerUnits` + eviction `Detail` log).
  - `VintageHorizons/src/Render/LodTerrainRenderer.cs` (`BindNoiseLut3d` always assigns unit 28; `RenderFrame` warm-up drain + growth-only `DrawIndirectOpaque` drain with exact cull flags).
  - `VintageHorizons/src/Render/Gpu/LodGlErrorIsolation.cs`, `LodGpuIndirectDrawer.cs`, `LodGpuPackedDrawBackend.cs`, `LodGpuDrawBackend.cs`, `LodGpuSectionRecords.cs` (`DrainPending`, `IsWarmingUp`, `WillCheckErrors(..., withCull, twoPass)`, `MaxQuadsPerCommand`, expanded backend 8-frame warm-up cadence).
  - `VintageHorizons/src/Render/LodTerrainRenderer.CloudShadowProjection.cs`, `LodTerrainRenderer.HorizonShadowMap.cs`, `LodTerrainRenderer.LodShadowMap.cs`, `LodTerrainRenderer.WaterDepth.cs`, `LodTerrainRenderer.WaterOit.cs` (gated pre-setup outer drains; pure-CPU `PrepareWaterIndirectCommands` inside outer failure handlers).
  - `tests/VintageHorizons.Checks/TerrainShadowChecks.cs`, `GpuRendererChecks.cs`, `WaterDepthPassChecks.cs` (`106,630` assertions, `0` failures on `1.22.0` and `1.22.7`).
  - `scripts/vanilla-shadow-check.py` (25 patched vanilla shader variants + sampler-unit verification + unseeded negative control on `1.22.0` and `1.22.7`).
- **Playable package:** `dist/dodenslandscapes_0.5.4-dev.66.zip` (`98` entries, `DodensLandscapes.dll` only, `0` `.pdb`s, `1,317,233` bytes, SHA-256 `37C4CE857B9C97AB3EC599A27144A311826753D58F185FB237FC6684B093C408`), copy-installed with identical SHA-256 to both local Mods profiles.

## Decisions

- **Decision 161 (link-time sampler seeding + gated outer-pass GL error isolation):** Seed all injected vanilla shadow sampler uniforms (`10..15`) right after every successful patched shader link rather than relying solely on `Use()` hooks, and isolate every checked mod render pass from foreign GL errors via gated outer-entry drains (`IsWarmingUp` / `WillCheckErrors` / first-build / resize) that issue zero `glGetError()` calls on steady-state frames.
- **Rejected for `dev.66` (deferred):** Keying `VanillaShadowShaderPatcher` hooks by `ShaderProgram` instance instead of `(PassName, Oit)` was deferred to keep `dev.66` strictly look-neutral (so evicted shaders like `ShaderPrograms.Standard` continue rendering sun/moon without newly receiving terrain shadows). Internal drains inside `LodGpuOpenGlPackedDrawBackend` / `LodGpuOpenGlDrawBackend` were rejected because they swallow caller setup errors.

## Traps

- **G479:** Patched vanilla shaders whose `(PassName, Oit)` hook is replaced by a later shader draw with injected `sampler2DArray` uniforms left at OpenGL default unit `0`, colliding with `sampler2D` (`tex`) on NVIDIA and raising `GL_INVALID_OPERATION` on every draw.
- **G480:** Undrained foreign `GL.GetError()` flags permanently latch off checked mod render passes, while draining unconditionally (or gating with `boxBytes > 0` against `boxCapacity == 0` or overestimated `waterMeshes.Count`) reintroduces per-frame `glGetError()` pipeline syncs (G373).

## Flagged and unverified

- **Harmless startup/reload NVIDIA GL Debug notices (non-blocking):** During the first ~4 s after world join (`21:38:36–21:38:40`) and for 6 lines immediately after `.reload shaders` (`21:42:38`), NVIDIA GL Debug Mode logged `DebugSeverityMedium DebugTypeUndefinedBehavior` notices about shadow-sampler depth-compare state on unbound texture `0` / depth texture `24` (`0` lines during the remaining 5+ minutes of steady play and `0` GL errors). Worth cleaning up only if desired for a completely silent GL Debug log.
- **Judgement call deferred:** Whether evicted patched programs (such as `instanced` id `123` or `entityanimated` id `72`) should eventually receive object-keyed `Use()` hooks (explicitly excluding `ShaderPrograms.Standard` for sun/moon) remains a separate visual-change scope.
