# Session 151 — Cave lightning sky-light gating and opaque/water CPU optimization

**Date:** 2026-12-06  
**Builds:** `0.5.4-dev.51` (`0b91e26`), `0.5.4-dev.52` (`72f536a`)  
**Branch:** `main` (not pushed)  
**Compatibility:** None; protocol / blob / schema remain `1 / 5 / 6`, no saved-setting changes.

## 1. Goal and starting evidence

The owner reported two cave issues:
1. Deep inside a cave around multiple turns, distant lightning flashes still lit cave walls — especially prominently when holding a torch or lantern, and rarely in near-pitch black.
2. Looking straight down inside the cave jumped FPS dramatically, while looking horizontally into the cave or nose-up against a cave wall stayed near surface FPS.

Four paired `.dlframe 10 gpu` captures on `0.5.4-dev.51` (RX 9070 XT, 1920×1080, VSync off) plus `.dlhzb` proved:
- Vanilla depth and two-pass temporal HZB (`1920×1080`, 11 levels, 5,634 opaque cluster commands) already culled opaque GPU shading in the cave.
- Both `1_surface` (`3.277 ms` / `305.1 FPS`, `end = 0.025 ms`) and `4_wall` (`3.102 ms` / `322.3 FPS`, `end = 0.025 ms`) were **100% CPU-bound**, with mod CPU at `2.04–2.07 ms` vs `0.419 ms` looking straight down (`2_down`, `619.0 FPS`).
- Top mod CPU consumers in `4_wall`: `vh:lod opaque` (`0.917 ms`), `vh:waterdepth` (`0.308 ms`), `vh:water` (`0.286 ms`), `vh:prepare:walk` (`0.118 ms`), and `vh:lod farseer` (`0.069 ms`).

## 2. `0.5.4-dev.51` (`0b91e26`) — Cave lightning sky-light gating and torch albedo cap

3-AI designed and reviewed (Antigravity, Claude Opus 5.5, ChatGPT Sol 6.2; unanimous `[APPROVE]` across 5 rounds).

- **Root cause (source-traced):** `vhGroundFlash(vec3 lit)` in `VanillaShadowShaderPatcher.cs` did not gate by sky light, and reconstructed surface albedo by dividing `lit` by sky-only ambient/sun light. Next to a cave torch (`lit` bright while sky light was `0`), that division blew up `vhAlbedo` by 24–30×, turning distant lightning into bright flashes on torch-lit cave walls while pitch-black surfaces stayed dark. Separately, `SetSkyGlow` still lifted global `SceneBrightness` and `FogBrightness` underground.
- **Fix (decision 152, G464):**
  - Added `vhGroundFlashSkyFloor`/`vhGroundFlashSkyOpen` uniforms in `VanillaShadowShaderPatcher.cs`; gated `vhGroundFlash` by squared sky exposure `pow(clamp((vhSkyLight - floor)/(open - floor), 0, 1), 2)` after `dFdx`/`dFdy` (uniform control flow, fails open if span `<= 0.001`), switched bolt height-map lookup to `textureLod(..., 0.0)`, and added a hue-preserving albedo peak cap (`if (vhPeak > 1.0) vhAlbedo /= vhPeak`).
  - Added eye-level, dimension-aware `UpdatePlayerSkyExposure` (`StormLightning.cs`, `LodTerrainRenderer.Lightning.cs`, `Stopwatch` sub-ms `dt`, refreshes even under `/time stop`, immediate drop to `0` on loaded darkness, ~0.5 s ease emerging) scaling `SceneBrightness` and `FogBrightness` in `SetSkyGlow` while preserving `CloudBrightness`, and bound `vhCameraY` for all active vanilla flashes.
  - Added zero-allocation `BindVanillaWorldWithRollback<TState>` (`LodTerrainRenderer.VanillaShadows.cs`) clearing all 4 enable flags if either shadow or lightning uniform binding throws.
- **Verification:** Release `0` warnings; fast checks `34,380` assertions, `0` failures on both `1.22.0` and `1.22.7` (including 22+ new assertions in `StormLightningChecks.CaveLightningGate`); `scripts/vanilla-shadow-check.py` (23 shaders + 16 new `vhGroundFlash` GPU pixel fixtures), `scripts/lightning-glow-check.py`, `scripts/lightning-bolt-cloud-check.py`, and `scripts/rain-curtain-check.py --volume` passed on both versions.
- **Human-tested (`dev.51`):** Owner confirmed *"lightning looks good now - it already did on dev51."*

## 3. `0.5.4-dev.52` (`72f536a`) — Opaque & water CPU optimization and capture sub-timers

3-AI designed and reviewed (Antigravity, Claude Opus 5.5, ChatGPT Sol 6.2; unanimous `[APPROVE]` across 5 rounds).

- **Changes (decision 153, G465–G466):**
  - **Opaque command builder (`LodGpuSectionRecords.cs`):** Replaced the ~220 B per-cluster `Entry` copy with a per-section `List<SectionEntry>` plus slim `ClusterEntry`; collapsed clustered `CanAdd` + quarter-selection into one atomic validation loop; encoded each 64-byte `LodGpuSectionRecord` once per section in `EndCore` and copied across its clusters via `Span.CopyTo` over `CollectionsMarshal.AsSpan`.
  - **Opaque loop hoisting (`LodTerrainRenderer.cs`):** Hoisted frame-invariant classification state (`OpaqueClassifyContext`, keeping `double` precision on `HandoffThreshold = handoff + 4.0`) once at the start of `DrawPackedOpaque()`, reused double-precision section origins and a single `StandInQuartersFor` lookup per section, and reused a scratch `Vec3f` in `ApplyFrameUniforms`.
  - **Shared camera-independent water cache (`LodTerrainRenderer.WaterDepth.cs`, `WaterOit.cs`, `WaterDepthFull.cs`, `LodTerrainRenderer.cs`):** Unified depth, OIT, and legacy water behind zero-allocation `LodWaterDrawCache` (generic `struct` provider `ILodWaterEntryProvider`), tied to `InvalidateWaterFrame()` and `waterMeshesVersion` (incremented on every `waterMeshes` mutation). Each pass keeps its own live `camPos`, `frustum`, `cullDistSq`, and cull counters; oceanity, stand-in quarters, open edges, and light tiles resolve lazily only after distance and frustum culling. Removed all per-frame scratch allocations (`LodOpenGlStateApi`, `Vec2f`s, and `LodHzbPipelineState.Capture` scratch arrays) and cleared `oceanityBySection` on world clear.
  - **Lean water-depth shader & link-time uniform guard (`lodwaterdepth.vsh`, `lodvertexsurface.vsh`, `WaterDepth.cs`):** Real OpenGL inspection on AMD revealed 74 active uniforms in `lodwaterdepth.vsh` because AMD did not dead-code-eliminate unused climate/frost/fog/edgeFade vertex outputs. Adding `#define VH_WATER_DEPTH 1` to `lodwaterdepth.vsh` and guarding unused shading blocks in `lodvertexsurface.vsh` cut active uniforms to 39 (`WAVINGSTUFF=1`) / 29 (`WAVINGSTUFF=0`) with bit-exact 32F depth parity. `InspectWaterDepthActiveUniforms` verifies active uniforms on every shader reload and falls back visibly to `ApplyFrameUniforms` if any uncovered uniform appears.
  - **Capture-gated CPU sub-timers (`LodHitchRecorder.cs`, `LodGpuIndirectDrawer.cs`, `LodFrameCapture.cs`):** Added `LodHitchMarks.EnterCapturePart` gated on `LodFrameCapture.IsRecording` (zero normal-play `FrameProfilerUtil` allocations), opted in `LodGpuIndirectDrawer` opaque sub-parts via `emitOpaqueSubParts: true` (keeping the 3D LOD shadow-map drawer isolated), and sealed `waterDiagnostics` (`depthUniformPath` + counter deltas) in `.dlframe` JSON before the GPU tail drain (and in `.dlhitch` / `.dlwater`).
- **Verification:** Release `0` warnings; fast checks passed on `1.22.0` (`34,708` assertions, `0` failures) and `1.22.7` (`34,692` assertions, `0` failures), including byte-for-byte builder parity (including mid-batch multi-section encoding) and behavioral `LodWaterDrawCache` lifecycle checks; real OpenGL bit-exact water-depth parity (`waving=0/1`) and `vanilla-shadow-check.py` passed on both versions. Packaged (`dist/dodenslandscapes_0.5.4-dev.52.zip`, `94` entries, `1,266,799` bytes, SHA-256 `8f7a272fef7227102b0b7b8c3b47d1f551b91d8efabf95544091aad441fde7fb`) and copy-installed in both local Mods profiles.

## 4. Measured in-game `.dlframe 10 gpu` results (`dev.51` → `dev.52`, RX 9070 XT, 1920×1080, VSync off)

| Scene | `dev.51` → `dev.52` FPS | Median frame time | Mod CPU | `end` (GPU wait) |
|---|---:|---:|---:|---:|
| `1_surface` (outside horizontal) | **305.1 → 364.4 FPS** (+19.4%) | 3.277 → 2.744 ms | 2.041 → 1.367 ms | 0.026 ms |
| `2_down` (cave looking down) | **619.0 → 630.3 FPS** (+1.8%) | 1.616 → 1.586 ms | 0.419 → 0.390 ms | 0.180 ms |
| `3_cave` (cave deeper in) | **321.7 → 391.8 FPS** (+21.8%) | 3.108 → 2.553 ms | 2.050 → 1.497 ms | 0.026 ms |
| `4_wall` (cave nose against wall) | **322.3 → 396.2 FPS** (+22.9%) | 3.102 → 2.524 ms | 2.073 → 1.508 ms | 0.026 ms |

`waterDiagnostics` confirmed `depthUniformPath: "lean"` on all four runs, and exposed **~355 `SectionOceanity` misses per frame** (`1,379,885` lookups / `1,379,885` misses / `0` exceptions across `3,887` frames in `4_wall`). Top remaining mod CPU sub-parts in `4_wall` (still CPU-bound with `end = 0.026 ms`):
- `vh:water:draw`: `0.209 ms` + `vh:waterdepth:draw`: `0.126 ms` = **`0.335 ms`** (per-section water draws + 355 oceanity misses/frame)
- `vh:lod opaque:collect`: **`0.157 ms`** (classification window scans + neighbor lookups)
- `vh:prepare:walk`: `0.094 ms`, `vh:lod farseer`: `0.067 ms`, `vh:lod opaque:pass1`: `0.063 ms`
- Meanwhile `encode` (`0.034 ms`), `upload` (`0.018 ms`), `sort` (`0.009 ms`), and water `uniforms` (`0.010–0.017 ms`) are now minor.

## 5. Left open for next session (`dev.53`)

- **Regional indirect water batching + oceanity miss elimination (`0.335 ms`):** move water onto regional arenas / CPU-ordered indirect commands (`PLAN_GPU_DRIVEN_TERRAIN_RENDERER.md` §13) and eliminate the ~355/frame distant `GetMapChunk` oceanity misses (e.g., negative-cache invalidated on region arrival or region-bounds check).
- **`vh:lod opaque:collect` (`0.157 ms`):** cache `HasReadyInWindow` / `HasCellBelow` classification results per section keyed on readiness/seam publication revisions.
- **Shoreline visual check on `dev.52`:** confirm no water swimming or seam glitch while walking past water.
