# Session 137 — Two-pass temporal HZB occlusion culling, pure-solid L1+ shaders, and water-murk junction fix

**Date:** `2026-11-23`
**Branch/commit:** `main` (`5e02131` dev.93, `e4a5cba` dev.94, `ce160fd` dev.95)
**Mod version:** `0.5.3-dev.95`
**Assist protocol / blob / schema:** `1` / `4` / `6`

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Session 136 closed with paired `.dlframe 10 gpu` captures on the owner's AMD Radeon RX 9070 XT (`1920x1080`) showing `vh:lod opaque` jumping from `1.30 ms` in an open view (`3.24 ms` / `308 FPS`) to `2.25-2.40 ms` when looking at a mountain with extensive distant terrain behind it (`4.26-4.43 ms` / `226-235 FPS`).

Source inspection of `LodTerrainRenderer.cs`, `LodGpuCullPass.cs`, `LodGpuIndirectDrawer.cs`, `LodGpuPackedDrawBackend.cs`, `LodGpuSectionRecords.cs`, and the packed terrain shaders identified four independent causes of the ~1 ms jump:

1. **512-block HZB split blind spot:** The same-frame near/far split built a second depth pyramid only at `512` blocks (`SplitDepthDistance`). Any mountain beyond `512` blocks landed in the far bucket alongside all terrain behind it, so no distant ridge or mountain could ever occlude anything behind it, while every frame paid for two depth pyramid builds.
2. **Alpha-test / discard overhead on interior L1+ geometry:** `lodterrainpackeddepth` and `lodterrainpacked` both contained `discard` instructions for readiness-mask ownership and L0 foliage cutouts, disabling hardware Z-only fast paths and Early-Z/Hi-Z on L1+ sections that only ever emit solid axis-aligned cube faces well outside the ownership and seam-band windows.
3. **Manual 4-tap bilinear texture fetches in the fragment stage:** `lodwatermurk.fsh`, `lodsurfacecolor.fsh`, `lodfragmentinputs.fsh`, and `lodterrainbody.fsh` performed manual 4-tap `texelFetch` interpolation on `vanillaWaterDepth`, `climateField`, `climateMaps`, and `vhWeatherCells`, plus dry-pixel double lookups in `vhUnderwaterMurkiness()` and sub-pixel 3D frost noise past L0.
4. **Unused legacy program and per-frame error check overhead:** Every packed indirect frame still called `prog.Use()` and uploaded ~80 uniforms to the unused legacy `lodterrain` shader, and `LodGpuPackedDrawBackend` called `GL.GetError()` on steady frames.

## Work narrative

### 1. Two-pass temporal HZB, pure-solid shaders, and fragment trims (`0.5.3-dev.93`, `5e02131`)

Implemented and bundled all safe optimizations together:

- **Two-pass temporal HZB occlusion culling (default ON, `.dlhzb twopass on|off`):**
  - Pass 1 runs `TwoPassPrimaryCullSource` (`LodHzbClassifier.cs`, `LodGpuCullPass.DispatchTwoPass`), reprojecting each cluster box against frame `N-1`'s view-projection matrix and camera delta with `2x` depth bias against frame `N-1`'s depth pyramid. Visible clusters stay in the primary command buffer; culled clusters are written to a second GPU command buffer (`pass2CommandBuffer` in `LodGpuPackedDrawBackend.cs`) with zero CPU readbacks.
  - After Pass 1 draws, a **single** depth pyramid is built from frame `N`'s depth buffer (vanilla + Pass 1 cached terrain) and snapshotted as `prevHzb*`.
  - Pass 2 re-tests only Pass 1's skipped clusters against frame `N`'s fresh pyramid (`LodGpuIndirectDrawer.DrawTwoPass`) and draws any newly disoccluded clusters on the same frame (zero pop-in).
  - Added `.dlframe` GPU sub-pass spans (`vh:opaque pass1 cull/prepass/color`, `vh:opaque hzb build`, `vh:opaque pass2 cull/color`, plus `near`/`far` split spans).
- **Pure-solid depth pre-pass and color shaders for interior L1+ batches:**
  - Added `lodterrainpackedsoliddepth.vsh/.fsh` (empty fragment shader, zero `discard`) and `lodterrainpackedsolid.vsh/.fsh` (`#define VH_PURE_SOLID 1`, skipping ownership, band debug, foliage cutout, and seam-band code).
  - Split packed batches by `PureSolid` (`LodGpuSectionRecords.cs`, `LodTerrainRenderer.IsPureSolidSection`) strictly for non-stand-in L1+ sections outside the handoff, readiness-mask, seam-band, and far-fade boundaries.
- **Fragment shading and CPU trims:**
  - Added reusable `linearClampSampler` and `linearRepeatSampler` OpenGL sampler objects (`EnsureLinearSamplers` / `BindLinearSamplers` / `UnbindLinearSamplers`) for 1-tap hardware bilinear lookups on `vanillaWaterDepth`, `climateField`, and `climateMaps`, plus a dry-pixel early-out (`if (d0 >= 1.0) return 0.0;`) in `vhUnderwaterMurkiness()`, skipping 3D frost `valuenoise` past L0 (`columnBlocks > 1.5 ? 0.75 : ...`), and switching `vhWeatherCells` to 1-tap hardware-linear `rainLinearTexture`.
  - Skipped activating and uploading uniforms to the unused legacy `prog` on packed indirect frames and gated steady-frame `GL.GetError()` checks in `LodGpuPackedDrawBackend`.

### 2. Fixing the `dev.93` dark-teal terrain bug (`0.5.3-dev.94`, `e4a5cba`)

In-game testing on `0.5.3-dev.93` showed all solid LOD terrain (`!translucent`, both L0 `packedProg` and L1+ `packedSolidProg`) rendered flat dark teal (`R=39, G=54, B=53` = `waterMurkColor * 0.4`) with atmospheric fog stripped, while water (`band == 1`), thin plants (`band == 2`), vanilla terrain, and Farseer silhouettes were normal.

Root cause (G402):
- Since `0.5.2-dev.26`, `BindExactWaterDepth` was called only in `RebindOwnSamplers`, never in `ApplyFrameUniforms`. Packed terrain had never called `RebindOwnSamplers` before `dev.93`, so `vhExactWaterDepth` had always stayed `0` on `packedProg`.
- In `dev.93`, Pass 2 called `RebindOwnSamplers`, latching `vhExactWaterDepth = 1` on both `packedProg` and `packedSolidProg`.
- On every subsequent frame, `VanillaShadowShaderPatcher` bound `vhCloudShadowBounds` (`weatherBoundsTexture`, `.r <= 0.0`) to texture unit `10` (`InjectedSamplerUnitBase = 10`, which is `LodTerrainSamplerLayout.VanillaWaterDepth`) during vanilla opaque rendering (`0.37`). Pass 1's `ApplyFrameUniforms` (`0.38`) did not rebind units 10 and 17, so `vhUnderwaterMurkiness()` read `<= 0.0` on every dry pixel and painted all solid LOD terrain with full underwater murk.

`0.5.3-dev.94` called `BindExactWaterDepth(prog)` inside `ApplyFrameUniforms` (except on `waterDepthProg`), restored `viewDistance` and `playerpos` overwritten by `ShaderProgramBase.Use()` in Pass 2, rebound `blockLightTiles` in `RebindOwnSamplers`, uploaded `playerpos` in `ApplyPackedSolidDepthUniforms`, and added a `WaterDepthPassChecks` assertion.

### 3. Three-scene A/B measurements and water-seam fix (`0.5.3-dev.95`, `ce160fd`)

The owner ran three paired `.dlframe 10 gpu` captures on `0.5.3-dev.94` comparing `.dlhzb twopass on` vs `.dlhzb twopass off` (RX 9070 XT, `1920x1080` render target):

| Scene | Two-Pass OFF (512 split) | Two-Pass ON | `vh:lod opaque` delta | Frame delta |
|---|---|---|---|---|
| Scene 1 (`235902` vs `235927`) | `2.082 ms` opaque (`4.21 ms` / `238 FPS`) | `1.787 ms` opaque (`3.90 ms` / `256 FPS`) | `-0.295 ms` (`-14.2%`) | `-0.31 ms` (`+18 FPS`) |
| Scene 2 (`000011` vs `000035`) | `2.380 ms` opaque (`4.35 ms` / `230 FPS`) | `2.020 ms` opaque (`3.95 ms` / `253 FPS`) | `-0.360 ms` (`-15.1%`) | `-0.40 ms` (`+23 FPS`) |
| Scene 3 (`000413` vs `000433`, mountain) | `2.417 ms` opaque (`3.84 ms` / `261 FPS`) | `1.764 ms` opaque (`3.08 ms` / `324 FPS`) | `-0.653 ms` (`-27.0%`) | `-0.76 ms` (`+63 FPS`) |

Sub-pass medians with Two-Pass ON: `pass1 cull` `0.009 ms`, `hzb build` `0.017-0.018 ms` (vs `0.036 ms` for two builds), `pass2 cull` `0.008-0.009 ms`, `pass2 color` `0.066-0.126 ms`. Two-pass won across all three scenes, with zero penalty on lighter views.

Visual check on `dev.94`: all terrain and distant views looked great, except a bright braided double-line appeared along the vanilla-to-LOD water chunk boundary (`2026-11-23_18-02-33.png`). Cropping around the crosshair confirmed 4x4 quarter-texel steps doubled vertically by `+3 px`: now that `vhExactWaterDepth == 1` actually ran on `packedProg`, filtering the vanilla-only quarter snapshot `vanillaWaterDepth` across the chunk edge blended real water depth with `1.0` on the cached side, pushing `ldepth` behind the LOD lakebed and clearing murk along the seam (G403).

`0.5.3-dev.95` updated `vhVanillaWaterDepthAt()` in `lodwatermurk.fsh` so that whenever any texel in the 2x2 `vanillaWaterDepth` footprint holds water (`d < 1.0`), it reads the combined, hole-repaired `liquidDepth` instead (continuous across the chunk edge), while dry land and distant cached shores (`d == 1.0`) skip that read and keep exact full-resolution cached water depth. Owner tested `dev.95` in-game: "Excellent. That's all fixed."

---

## Delivered

- **`0.5.3-dev.93` (`5e02131`):** Two-pass temporal HZB occlusion culling (`.dlhzb twopass on|off`), pure-solid L1+ depth pre-pass and color shaders, hardware-linear sampler objects for water/climate/weather lookups, dry-pixel murk early-out, L1+ frost-noise skip, skipped unused legacy shader uploads, and `.dlframe` opaque sub-pass spans. Copy-installed to both Mods folders; `28,717` assertions, `0` failures on 1.22.0 and 1.22.7.
- **`0.5.3-dev.94` (`e4a5cba`):** Bound exact water depth in `ApplyFrameUniforms`, restored Pass 2 `viewDistance`/`playerpos` after `Use()`, rebound `blockLightTiles` in `RebindOwnSamplers`, uploaded `playerpos` in `ApplyPackedSolidDepthUniforms`, and added a `WaterDepthPassChecks` assertion. Copy-installed to both Mods folders; `28,718` assertions, `0` failures on 1.22.0 and 1.22.7. Owner-played with 3-scene A/B `.dlframe` comparison.
- **`0.5.3-dev.95` (`ce160fd`):** Healed the vanilla-to-LOD water-junction murk seam in `lodwatermurk.fsh` via combined `liquidDepth` when `vanillaWaterDepth < 1.0`, plus a `WaterDepthPassChecks` assertion. Copy-installed to both Mods folders; `28,719` assertions, `0` failures on 1.22.0 and 1.22.7 (`1.22.7` Release compiled last). Owner-played and accepted visually ("Excellent. That's all fixed.").

## Decisions

- **Decision 113 — Two-pass temporal HZB occlusion culling, pure-solid interior L1+ shaders, and hardware-linear fragment lookups (owner, 2026-11-23; `0.5.3-dev.93`-`dev.95`):** Replaced the 512-block two-pyramid split with single-pyramid two-pass temporal HZB culling as the default opaque occlusion path (`.dlhzb twopass on|off` retained for A/B). Split interior L1+ packed batches onto zero-`discard` pure-solid depth and color shaders, and replaced manual 4-tap `texelFetch` bilinear filters on `vanillaWaterDepth`, `climateField`, `climateMaps`, and `vhWeatherCells` with hardware-linear 1-tap fetches via reusable OpenGL sampler objects. Rejected: adding a second fixed distance split (would still fail behind mountains at arbitrary distances and add a third pyramid build).
- **Decision 114 — Exact water depth always binds in `ApplyFrameUniforms` and delegates vanilla-touching pixels to combined `liquidDepth` (`0.5.3-dev.94`-`dev.95`):** Every terrain shader that reads `lodwatermurk.fsh` binds units 10 and 17 in `ApplyFrameUniforms` (not only `RebindOwnSamplers`), and `vhVanillaWaterDepthAt()` falls back to the combined, repaired `liquidDepth` whenever the 2x2 `vanillaWaterDepth` neighborhood contains water (`d < 1.0`), preserving exact full-resolution cached shores without reintroducing a vanilla-to-LOD junction seam.

## Traps

- **G402 — `ApplyFrameUniforms` omitting `BindExactWaterDepth` let vanilla shadow patching clobber unit 10:** `VanillaShadowShaderPatcher` binds `vhCloudShadowBounds` (`<= 0.0`) onto unit 10 (`VanillaWaterDepth`) during vanilla opaque rendering (`0.37`). Once Pass 2 called `RebindOwnSamplers` and latched `vhExactWaterDepth = 1` on packed terrain, Pass 1 ran without rebinding units 10 and 17 and painted every dry opaque LOD pixel as full underwater murk. Always bind every sampler a shader reads inside `ApplyFrameUniforms` as well as `RebindOwnSamplers`.
- **G403 — Bilinear filtering a vanilla-only water depth snapshot across the vanilla-to-LOD chunk boundary creates a braided murk seam:** `vanillaWaterDepth` drops to `1.0` on the cached side while `vhCachedWaterDepth` is `1.0` on the vanilla side. Filtering `vanillaWaterDepth` alone blends water depth toward `1.0`, pushing `ldepth` behind the LOD lakebed and clearing murk at both `y` and `y+3`. Whenever `vanillaWaterDepth < 1.0`, sample the combined, repaired `liquidDepth` instead.

## Flagged and unverified

- **Judgement calls awaiting human review:** None; `0.5.3-dev.95` accepted in-game on the owner's AMD RX 9070 XT.
- **Unverified / open follow-ups:**
  - NVIDIA GPU verification of two-pass temporal HZB, pure-solid shaders, and OpenGL sampler objects (`linearClampSampler` / `linearRepeatSampler`).
  - `vh:opaque pass2 color` measured `0.066-0.126 ms` on stationary frames; if more opaque headroom is ever wanted, investigate whether Pass 2 is issuing mostly-empty indirect batches or re-drawing jitter-oscillating clusters under TAA.
