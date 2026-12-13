# Session 156 — OptiTime shader notice and full GL error isolation & state-guard hardening

**Date:** `2026-12-12`  
**Branch/commit:** `main` / `79282a1` (`0.5.4-dev.68`; also records `0.5.4-dev.67` `d2dc9d2`, not pushed)  
**Mod version:** `0.5.4-dev.68`  
**Assist protocol / blob / schema:** `1 / 5 / 6` (unchanged; no saved-setting changes)

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Two follow-up tasks closed out compatibility and OpenGL isolation ahead of `0.5.4`:

1. **OptiTime shader-option login notice (`0.5.4-dev.67`, `d2dc9d2`):** OptiTime's `ShaderOptimizations` option replaces Vintage Story's terrain shaders and breaks the handoff between distant cached terrain and vanilla terrain at the view-distance edge. `dev.67` added a login dialog (`OptiTimeShaderNotice`) when OptiTime is enabled and `ModConfig/OptiTime.json` reports `ShaderOptimizations` on (or unreadable), shown before `LodModNotice`, with a button that runs OptiTime's own `.optitime shaders off` command and prompts for a client restart.
2. **Comprehensive GL error isolation audit (`0.5.4-dev.68`, `79282a1`):** Following `dev.66`'s pass-entry GL error isolation (Session 155, decision 161, G480), the owner asked to verify there were no remaining holes where foreign OpenGL errors left queued by other mods or the engine could fail or permanently shut down Doden's Landscapes shaders, render passes, GPU arenas, or features.

A full codebase audit (and decompilation of `ClientPlatformWindows.UploadMesh()` and `ShaderProgram.Compile()` on Vintage Story `1.22.0` and `1.22.7`) together with ChatGPT Sol (`gpt-6.2-sol`) and Claude Opus (`claude`) identified remaining exposure across GPU arena operations, compute culling, depth pyramid / HZB classification, TAA resource allocation, silhouette fog, precipitation volume / rain-fold noise, engine `UploadMesh()` calls (when `ClientSettings.GlErrorChecking` is on), pixel-store state leaks (`PIXEL_UNPACK_BUFFER` / `UNPACK_*` / `PACK_*`), `GL_CONTEXT_LOST` (`0x0507`) unbounded drain risk, and cull/draw GL-state rollback on failure.

## Work narrative

Design (2 rounds) and code review (3 rounds) were completed with ChatGPT Sol and Claude Opus until both gave unanimous `[APPROVE]`, preserving G373 (zero `glGetError()` pipeline syncs on steady-state warmed frames):

1. **Bounded drain status & `GL_CONTEXT_LOST` guard (`LodGlErrorIsolation.cs`, G481):**
   - Added `LodGlDrainStatus` (`Clean`, `Exhausted`, `ContextLost`) and `ContextLostError = 0x0507`.
   - Updated zero-alloc `DrainPending(..., out LodGlDrainStatus)` (17-read cap matching `TryEstablishBaseline`) and `TryEstablishBaseline` to break immediately on `0x0507` so a lost GL context cannot spin indefinitely.
   - Replaced the unbounded `while (GL.GetError() != ErrorCode.NoError)` loop in `EnsureNoiseLut3d()` with `DrainPendingGlErrors`.
2. **Zero-alloc pixel-unpack and pack-state guards (`LodGlPixelUnpackGuard.cs`, `LodTerrainRenderer.cs`, `LodTerrainRenderer.RainFoldNoise.cs`, `LodTerrainRenderer.SilhouetteFog.cs`, `LodTerrainRenderer.SkyWitness.cs`):**
   - Added `readonly struct LodGlPixelUnpackGuard` saving, clearing, and restoring `PixelUnpackBufferBinding`, `UnpackRowLength`, `UnpackSkipPixels`, `UnpackSkipRows`, `UnpackImageHeight`, `UnpackSkipImages`, `UnpackAlignment`, and `UnpackSwapBytes` around 2D/3D texture uploads (`EnsureNoiseLut3d`, `UploadRainFoldNoise`, `UploadSilhouetteFogBatch`, `UploadSeasonAtlas`, with `ActiveTexture`/`TextureBinding2D` save/restore in `UploadSeasonAtlas`).
   - Wrapped `GL.GetTexImage` in `LodTerrainRenderer.SkyWitness.cs` with `try`/`finally` saving/clearing/restoring `PixelPackBufferBinding`, `PackRowLength`, `PackSkipRows`, `PackSkipPixels`, and `PackAlignment`, reporting `readbackError = GL.GetError()` separately.
3. **Remaining pre-setup foreign GL error drains without steady-state stalls (decision 162, G481–G482):**
   - **GPU arenas (`LodGpuArenaBackend.cs`):** Drained pending foreign errors after argument validation and before `WithCopyWriteBinding` in `CreatePage`, `Upload`, and `TryRead`, while retaining per-upload transfer validation.
   - **Opaque culling (`LodGpuCullPass.cs`, `LodTerrainRenderer.cs`):** Split `LodGpuCullPass`'s single warm-up counter into independent 4-dispatch `singlePassErrorChecksRemaining` and `twoPassErrorChecksRemaining`, and exposed `WillCheckErrors(bool twoPass, LodGpuCullBucket bucket)` covering warm-up plus overflow-safe diagnostic telemetry cadence. Replaced the frame-level cull drain shortcut with pure testable per-submission `ShouldDrainOpaqueSubmission(...)` (evaluated against the actual cull request in `DrawIndirectBucket` and `DrawTwoPassIndirectOpaque` after lazy `TryCreate()`) and `ShouldDrainPass2Cull(...)` inside `DrawTwoPassIndirectOpaque`'s `buildPass2Cull` callback after midpoint pyramid rebuild — closing two review-caught G373 regressions where permanent or alternating pyramid failures could otherwise stall every steady frame (G482).
   - **Depth pyramid, HZB classifier, TAA, precipitation volume, samplers, and engine `UploadMesh`:** Added pre-drain `NeedsStorageCheck(...)` in `LodGpuDepthPyramid.Build()`, `willWork`-gated drain in `LodHzbClassifier.Classify()`, pre-drain `NeedsTaaResourceAllocation(primary)` in `LodTerrainRenderer.Taa.BeginTaaFrame()`, `|| (field != null && rainFoldNoiseTexture == 0)` outer re-arming in `LodTerrainRenderer.PrecipitationVolume.cs`, `RenderFrame` pre-warming of `EnsureLinearSamplers()` / `EnsureNoiseLut3d()` / `UploadClimateTables()`, drain before `GL.GenSampler()`, and `ClientSettings.GlErrorChecking`-gated drains before `capi.Render.UploadMesh` in `Upload(...)` and `UploadSilhouetteMeshes` plus `SkyMaskVerify`-gated drain before `UploadOwnTexture`.
   - **Silhouette fog (`LodTerrainRenderer.SilhouetteFog.cs`):** Moved baseline drain in `DrawSilhouetteFogVolume` before lazy VAO allocation and residual retirement using `DrainPendingGlErrors(..., out LodGlDrainStatus)` (`ContextLost` stops fog cleanly; `Exhausted` keeps drawing while skipping error attribution/decrement), and moved post-draw `GL.GetError()` inside `finally` strictly after `LodGlStateGuard.TryRestore` and before `incoming.Use()`.
4. **Cull & draw GL-state rollback (`LodGpuDrawBackend.cs`, `LodGpuPackedDrawBackend.cs`):**
   - Added `AbortCull` (`inCull = false` + `Restore(cullState)`) on `BeginCull`, `BeginTwoPassCull`, and `BeginPass2Cull` error/exception paths, `try`/`finally` unconditional `Restore(cullState)` in `EndCull` and `EndTwoPassCull`, and `try`/`catch` + `EndDraw()` rollback in `BeginDrawCore`.
5. **Automated verification:**
   - Extended `GpuRendererChecks.cs` and `SilhouetteChecks.cs` with behavioural fixtures for `DrainPending` (`Clean`, exact cap, `Exhausted`, `ContextLost`), `LodGpuCullPass.WillCheckErrors`, `ShouldDrainOpaqueSubmission`, `ShouldDrainPass2Cull`, source-ordering checks for all fixed sites, pixel-store guard checks, and a comment-stripped executable `GL.GetError()` file-inventory guard.
   - Verified Release builds (`0` warnings, `0` errors) and fast checks (**106,695 assertions, 0 failures**) on both Vintage Story `1.22.0` (`21.1 s`) and `1.22.7` (`20.8 s`, compiled last).
   - Packaged `dist/dodenslandscapes_0.5.4-dev.68.zip` (`98` entries, `1,320,917` bytes, `0` `.pdb`s, `DodensLandscapes.dll` only, SHA-256 `1CB6B251B92117B3C9A9C929BB7EE85E732430D5344C88EF330F9C44A2BC833C`) and copy-installed with identical SHA-256 to both local Mods profiles.

---

## Delivered

- **Source & test checkpoint `0.5.4-dev.67` (`d2dc9d2`):**
  - `VintageHorizons/src/Gui/OptiTimeShaderNotice.cs`, `VintageHorizons/src/VintageHorizonsModSystem.cs`, `tests/VintageHorizons.Checks/DeferralChecks.cs`.
- **Source & test checkpoint `0.5.4-dev.68` (`79282a1`):**
  - `VintageHorizons/src/Render/Gpu/LodGlErrorIsolation.cs`, `LodGlPixelUnpackGuard.cs` (new), `LodGpuArenaBackend.cs`, `LodGpuCullPass.cs`, `LodGpuDepthPyramid.cs`, `LodGpuDrawBackend.cs`, `LodGpuPackedDrawBackend.cs`, `LodHzbClassifier.cs`.
  - `VintageHorizons/src/Render/LodTerrainRenderer.cs`, `LodTerrainRenderer.PrecipitationVolume.cs`, `LodTerrainRenderer.RainFoldNoise.cs`, `LodTerrainRenderer.Silhouette.cs`, `LodTerrainRenderer.SilhouetteFog.cs`, `LodTerrainRenderer.SkyWitness.cs`, `LodTerrainRenderer.Taa.cs`.
  - `tests/VintageHorizons.Checks/GpuRendererChecks.cs`, `SilhouetteChecks.cs` (`106,695` assertions, `0` failures on `1.22.0` and `1.22.7`).
- **Playable package:** `dist/dodenslandscapes_0.5.4-dev.68.zip` (`98` entries, `1,320,917` bytes, `0` `.pdb`s, SHA-256 `1CB6B251B92117B3C9A9C929BB7EE85E732430D5344C88EF330F9C44A2BC833C`), copy-installed with verified SHA-256 in both local Mods profiles.

## Decisions

- **Decision 162 (comprehensive GL error isolation, pixel-store guards, per-submission cull drain gating, and cull rollback):** Extend `LodGlErrorIsolation` with `LodGlDrainStatus` (`Clean` / `Exhausted` / `ContextLost`) and immediate `0x0507` termination; guard 2D/3D texture uploads with zero-alloc `LodGlPixelUnpackGuard` and `SkyWitness` readback with pack-state save/restore; drain foreign GL errors strictly before setup across GPU arenas, depth pyramid, HZB classifier, TAA allocation, silhouette fog, precipitation volume / rain-fold noise, samplers, and `ClientSettings.GlErrorChecking`-gated `UploadMesh` calls; gate opaque cull drains per submission via pure `ShouldDrainOpaqueSubmission` and `ShouldDrainPass2Cull` against the actual cull request; and enforce `AbortCull` / `finally` GL-state restoration across cull and draw backends while keeping steady-state warmed frames at zero `glGetError()` reads (G373).
- **Deferred (unanimous across reviewers):** Consolidating the six already-working pass check windows onto a shared `LodGlCheckWindow` struct; broader Harmony `Use()`/`Stop()` hook hardening inside packed submissions / `SilhouetteFog` `prog.Stop()` (wait for live `client-debug.log` evidence).

## Traps

- **G481:** Remaining GL upload/allocation/compute/readback sites outside the main indirect draw loops (GPU arenas, depth pyramid, HZB classifier, TAA resize, silhouette fog VAO/draw, precipitation noise, sampler creation, `ClientSettings.GlErrorChecking`-enabled `UploadMesh`) could still inherit foreign GL errors or dirty `PIXEL_UNPACK_BUFFER` / `UNPACK_*` / `PACK_*` state, and an unbounded `while (GL.GetError() != NoError)` loop spins forever on `GL_CONTEXT_LOST` (`0x0507`).
- **G482:** Gating opaque cull foreign-error drains at frame entry (or predicting Pass 2's single-pass check budget from Pass 1's request) reintroduces recurring steady-state `glGetError()` syncs (G373) if the depth pyramid permanently or alternatingly fails to build and Pass 1/Pass 2 never dispatch to decrement their warm-up counters.

## Flagged and unverified

- **Human playtest pending (`0.5.4-dev.68`):** Built, harness-tested, packaged, and copy-installed, not yet human-tested in game. Before promoting to `0.5.4`, run a warmed stationary + sustained-streaming `.dlhitch` check (to verify the extra drain in `LodGpuArenaBackend.Upload` does not add streaming stalls) and spot-check window resize / GPU cull toggle / `dev.67` login notice as desired.
- **Deferred optional cleanup:** Refactoring the existing pass error-check windows onto a shared helper struct and auditing `LodGpuArenaBackend.Upload`'s per-upload `glGetError()` streaming cost remain optional post-`0.5.4` follow-ups.
