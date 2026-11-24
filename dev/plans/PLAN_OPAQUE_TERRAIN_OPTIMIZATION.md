# Plan — Opaque LOD Terrain GPU Optimization (Wave 2)

> Tier 3 plan. Written at the close of Session 137 (`2026-11-23`) after `0.5.3-dev.93`–`dev.95` shipped Wave 1.
> **Wave 2 completed in Session 141 (`2026-11-24`, `0.5.3-dev.102`–`dev.107`).** See [Session 141](../sessions/SESSION_141.md), `dev/ARCHITECTURE.md` decisions 118–119, and `dev/GOTCHAS.md` G411–G413.

## Wave 2 Outcome Summary (`0.5.3-dev.102`–`dev.107`)

On the owner's AMD Radeon RX 9070 XT (`1920x1080`, mountain/autumn-valley overlook), Wave 2 cut `vh:lod opaque` by **`-0.527 ms` (`-26.5%`)** on top of Wave 1 (`1.992 -> 1.465 ms`), raising median frame rate from **`216.2 FPS` (`4.625 ms`) to `253.8 FPS` (`3.940 ms`, `+37.6 FPS`)** with zero visual compromise:

- **Item 1 (Skip L1+ solid Z-prepass):** **Shipped** (`dev.103`, `.dlprepass solid on|off`, off by default) — **`-0.175 ms` net**.
- **Item 2 (Zero-discard L0 `GL_EQUAL` color):** **Tested & reverted** (`dev.103` → reverted `dev.104`) — only `0.022 ms` saved and caused coplanar vanilla/LOD seam Z-fighting (G411).
- **Item 3 (Stationary Pass 2 overhead):** **Measured & padded** (`dev.104`, `.dlhzb taapad on|off`, `1 px` TAA pad) — `0.076 -> 0.072 ms` (`4.9%` of opaque); `MultiDrawElementsIndirectCount` left optional.
- **Item 4 (Shader specialization & trim):** **Shipped across three parts** — dead water-code strip + lean varyings (`34 -> 19` floats on L1+) + 3D shadow-matrix fade guard (`dev.104`, `-0.170 ms` on L1+); lean `VH_NO_SEAM` Outer-L0 shader tier (`lodterrainpackedouter*`, `.dlprepass outer on|off`) + depth-prepass water-warp strip + seam breakup noise skip + exact per-cell mask/seam-band classifier (`dev.105`–`dev.106`, `-0.084 ms`, G412); `64x64x64` `R8` 3D hardware value-noise LUT on reserved unit `27` (`.dlprepass noiselut on|off`, `dev.107`, `-0.084 ms`, G413).
- **Item 5 (Daytime tall-mountain cloud-shadow fallback):** **Measured & skipped** (`dev.102`) — `0.011 ms` delta in a daytime peak-in-clouds view; negligible.
- **Item 6 (Cross-GPU NVIDIA verification):** **Partially verified** — owner confirmed `0.5.3-dev.107` runs on NVIDIA RTX 3060 Ti; noted flickering shadow issues logged in `dev/TODO.md` for a dedicated follow-up.

---

## Goal

Further reduce GPU time in `vh:lod opaque` beyond the 14%–27% gain shipped in `0.5.3-dev.93`–`dev.95`, without
regressing visual fidelity, water seams, or CPU frame-time lows. Every change must be paired with an A/B toggle
(or clean before/after build) measured via `.dlframe 10 gpu` at the same viewpoint and verified visually.

## Where we stand after Wave 1 (`0.5.3-dev.93`–`dev.95`)

### Already shipped (do not redo)

- **Two-pass temporal HZB occlusion culling** (default on, `.dlhzb twopass on|off`, zero CPU readbacks, 1 depth
  pyramid build/frame, same-frame Pass 2 disocclusion rescue).
- **Pure-solid interior L1+ shaders** (`lodterrainpackedsoliddepth.vsh/.fsh` with zero `discard`,
  `lodterrainpackedsolid.vsh/.fsh` with `#define VH_PURE_SOLID 1`, batch split via `PureSolid`).
- **Hardware-linear fragment trims** (1-tap hardware bilinear via reusable OpenGL sampler objects for
  `vanillaWaterDepth`, `climateField`, and `climateMaps`; `vhWeatherCells` on `rainLinearTexture`; dry-pixel
  early-out `d0 >= 1.0` in `vhUnderwaterMurkiness()`; sub-pixel 3D frost `valuenoise` skipped past L0).
- **Water-murk correctness fixes** (`BindExactWaterDepth` called in `ApplyFrameUniforms` so vanilla shadow
  patching at `0.37` cannot clobber unit 10, G402; `vhVanillaWaterDepthAt()` reads combined repaired `liquidDepth`
  whenever `vanillaWaterDepth < 1.0` to keep the vanilla-to-LOD water seam continuous, G403).
- **CPU/driver cleanup & instrumentation** (skipped unused legacy `prog` uploads on packed frames, gated steady-frame
  `GL.GetError()` in `LodGpuPackedDrawBackend`, added `.dlframe` GPU sub-pass spans for opaque rendering).

### Measured Wave 1 baseline (RX 9070 XT, `1920x1080` render target, `0.5.3-dev.94`)

| Sub-pass (`TwoPass ON`) | Scene 1 (`235902`) | Scene 2 (`000011`) | Scene 3 — mountain (`000413`) | Share of `vh:lod opaque` |
|---|---:|---:|---:|---:|
| **`vh:lod opaque` total** | **1.787 ms** | **2.020 ms** | **1.764 ms** | 100% |
| `vh:opaque pass1 color` | `1.135 ms` | `1.283 ms` | `1.094 ms` | ~62–64% |
| `vh:opaque pass1 prepass` | `0.505 ms` | `0.615 ms` | `0.455 ms` | ~26–30% |
| `vh:opaque pass2 color` | `0.101 ms` | `0.066 ms` | `0.126 ms` | ~3–7% |
| `vh:opaque hzb build` | `0.017 ms` | `0.018 ms` | `0.017 ms` | ~1% |
| `vh:opaque pass1 cull` | `0.009 ms` | `0.009 ms` | `0.009 ms` | ~0.5% |
| `vh:opaque pass2 cull` | `0.009 ms` | `0.009 ms` | `0.008 ms` | ~0.5% |

Against the old 512-block split (`TwoPass OFF`), `vh:lod opaque` dropped `-0.295 ms` (`-14.2%`, `+18 FPS`),
`-0.360 ms` (`-15.1%`, `+23 FPS`), and `-0.653 ms` (`-27.0%`, `+63 FPS`).

Over **90%** of the remaining `1.76–2.02 ms` sits in just two passes: `pass1 color` (`1.09–1.28 ms`) and
`pass1 prepass` (`0.46–0.62 ms`), plus an unexpected `0.07–0.13 ms` in stationary `pass2 color`.

---

## Remaining and newly identified optimization items

### 1. Skip the Z-prepass on pure-solid interior L1+ batches (High value, low risk)

- **Why:** `pass1 prepass` currently takes `0.46–0.62 ms` (~28% of `vh:lod opaque`) because every L0 and L1+
  triangle is transformed and rasterized twice (once for depth, once for color). L0 needs the pre-pass because
  overlapping alpha-tested leaf planes and crossed plants create heavy fragment overdraw. Interior L1+ batches
  (`PureSolid == true`) have **zero** foliage cutouts, **zero** `discard`, and already have occluded clusters
  stripped by two-pass temporal HZB.
- **Change:**
  - Add a session toggle (e.g. `.dlhzb solidprepass on|off` or `.dlprepass solid on|off`) to skip
    `packedSolidDepthProg` on `PureSolid` batches and draw `packedSolidProg` directly in a single pass with
    `DepthMask(true)` and `DepthFunc(Less)` (while L0/cutout batches keep the depth pre-pass + `DepthFunc(Equal)`).
  - Order `PureSolid` draws (or clusters/sections within each arena page) front-to-back where possible so hardware
    Early-Z rejects back-layer L1+ surfaces in one pass instead of two.
- **Expected impact:** Cuts `pass1 prepass` roughly in half on far-heavy views (~`0.15–0.30 ms`), minus whatever
  small L1+ overdraw enters `pass1 color`.
- **Watch out for:**
  - Verify `DepthMask` and `DepthFunc` transitions between L0 (`Equal`, `DepthMask(false)`) and pure-solid L1+
    (`Less`, `DepthMask(true)`) so `BuildDepthPyramid` after Pass 1 still sees all Pass 1 L1+ depth!
  - Measure both open/mountain views and steep-cliff/ridge views with `.dlframe 10 gpu` to confirm total
    `pass1 prepass + pass1 color` drops cleanly (not just prepass shifting cost into color).

### 2. Skip redundant ownership/cutout discards in the L0 `GL_EQUAL` color pass (Medium–high value)

- **Why:** In Pass 1 (`useDepthPrepass == true`), `packedDepthProg` already runs the full ownership mask test,
  near/far radius cutoff, stand-in quarter test, flat-top leaf dither, rounded leaf corners, and foliage atlas
  alpha-threshold discards before writing the winning depth. When `packedProg` immediately runs under
  `GL_DEPTH_FUNC == GL_EQUAL`, it still executes every `discard` instruction again — which prevents hardware
  Early-Z on `packedProg` and re-evaluates discarded pixels' ownership/foliage math.
- **Change:**
  - Add a `VH_PREPASSED` (or `GL_EQUAL`-only) color shader variant for Pass 1 L0 draws that omits `discard`
    instructions already enforced by `packedDepthProg` (keeping only texture/shading lookups needed for color;
    leaf/cob detail still reads `blockAtlas` only on pixels that passed Early-Z!).
  - **Crucial detail:** Pass 2 runs with `useDepthPrepass == false` (`DepthFunc(Less)`), so Pass 2 MUST keep
    the full `packedProg` with all discards active.
  - Also keep `MaskDebugPaint` and `BandDebugPaint` on the full `packedProg`.
- **Expected impact:** Unlocks hardware Early-Z on `pass1 color` for L0 and removes duplicate ownership/cutout
  ALU + texture fetches on rejected fragments (~`0.10–0.25 ms` on forest/L0-heavy views).
- **Watch out for:**
  - `packedDepthProg` and `packedProg` must agree 100% bit-for-bit on every discard condition (including
    `vhStandInQuarters`, `maskEnabled`, `vhFacing` dither, leaf corners, reed/cob alpha threshold, and
    `waterSurfaceVisible`). Check `lodterrainpackeddepth.fsh` vs `lodownershiptest.fsh` + `lodterrainbody.fsh`
    line by line before removing any discard, and add a static parity check in `TerrainSamplerChecks.cs`.
  - Verify `bandWeight` is still computed for seam-band textures/blending even when ownership `discard` is
    omitted.

### 3. Diagnose and shrink stationary `pass2 color` overhead (`0.066–0.126 ms`) (Medium value, low risk)

- **Why:** On a stationary camera, Pass 2 should rescue ~0 clusters, yet `vh:opaque pass2 color` took
  `0.066–0.126 ms` across all three captures (`~0.10 ms` average). Two likely causes:
  1. **Empty multi-draw batch submission:** Pass 2 loops over every `builder.Batches` entry (potentially 10–30
     batches across arena pages and solid/cutout splits) and issues `GL.MultiDrawElementsIndirect` even when
     every command in that batch has `instanceCount == 0`, plus two shader `Use()/Stop()` + `RebindOwnSamplers`
     cycles.
  2. **Temporal HZB oscillation under TAA jitter / bias mismatch:** Pass 1 uses `2x` `OcclusionDepthBias` against
     frame `N-1`'s jittered HZB, while Pass 2 uses `1x` bias against frame `N`'s HZB. Clusters right on a
     horizon/ridge silhouette can be culled in Pass 1 and rescued in Pass 2 every single frame.
- **Change:**
  - Step A (diagnose first): Add a `.dlhzb` counter (only when `DepthPyramidClassifying` is on, never on normal
    frames per decision 81 / G342!) reporting Pass 1 skipped vs Pass 2 rescued counts, or inspect whether
    `pass2 color` drops to ~`0.01 ms` when Pass 2 skips `GL.MultiDrawElementsIndirect` via
    `GL.MultiDrawElementsIndirectCount` (OpenGL 4.6 / `ARB_indirect_parameters`) or a single GPU-driven draw
    count per batch.
  - Step B: If TAA jitter is causing silhouette oscillation, widen the conservative Pass 1 screen-space AABB
    padding by 1 pixel (or match Pass 1/Pass 2 bias cleanly) so borderline visible clusters stay in Pass 1
    instead of bouncing into Pass 2 every frame.
- **Expected impact:** Reclaim `0.05–0.11 ms` on steady and slowly panning frames.

### 4. Coarse-LOD (L2+) fragment shading simplifications in `lodterrainpackedsolid.fsh` (Medium value)

- **Why:** `pass1 color` (`1.09–1.28 ms`) still runs a fairly heavy fragment shader on every distant L1–L6 pixel:
  - Per-pixel `climateField` + `climateMaps` + `slotTable` + `seasonColumn` lookups (`lodsurfacecolor.fsh`).
    Beyond `climateFadeBlocks`, climate tint already falls back to flat tint, yet `climateField` is still
    sampled per pixel for snow line and frost. For coarse L2+ voxels (`>= 4` blocks wide), moving climate/snow
    sampling back to the vertex stage (or keeping per-pixel only on L0–L1) cuts fragment texture bandwidth on
    the millions of far mountain pixels.
  - Per-pixel 3D `valuenoise(terrainPos / period)` terrain breakup (`lodterrainbody.fsh:397-401`) runs on every
    distant solid pixel, including far mountains where haze and distance make it barely visible; check whether
    cheaper hash/2D noise or distance fading saves measurable fragment ALU.
  - Per-pixel `blockLightTiles` branch and `vhWetGroundEnabled` weather lookup run across all L1+ terrain even
    when a section has no lit tile (`vhLightTile.x < 0`) or is far outside any rain zone.
- **Change:** Profile `pass1 color` split between L0 (`packedProg`) and L1+ (`packedSolidProg`) first by adding
  two optional `.dlframe` sub-spans (`pass1 color cutout` vs `pass1 color solid`) so we know whether L0 or L1+
  dominates `pass1 color` before simplifying shaders!
- **Expected impact:** Depends on the L0 vs L1+ color split — instrumenting that split first prevents guessing.

### 5. Daytime tall-mountain cloud shadow fallback (`lodsurfacefinish.fsh`) (Low–medium value, daytime only)

- **Why:** In `lodsurfacefinish.fsh:77-92`, any terrain pixel higher than the cloud layer bottom
  (`vhCloudReceiver > vhCloudHeights.x`) cannot use the 1-tap `vhCloudShadowProjection` map and falls back to
  a full per-pixel `traceCloudShadow` DDA raymarch through `vhCloudMap`. That did not trigger in the night
  captures of Session 136, but will trigger on tall mountains in daylight whenever Far Clouds shadows are on.
- **Change:** Measure a daytime tall-mountain view with `.dlframe 10 gpu` (`.dlclouds shadows on` vs `off`).
  If `traceCloudShadow` shows up on peaks above cloud base, either project a second upper-slice map or clamp
  peaks above `vhCloudHeights.y` cleanly (already skipped when `>= vhCloudHeights.y`, so only peaks inside
  `[vhCloudHeights.x, vhCloudHeights.y)` pay the raymarch).

### 6. Cross-GPU verification (NVIDIA)

- **Why:** All Wave 1 playtesting (`0.5.3-dev.93`–`dev.95`) was on AMD Radeon RX 9070 XT (GL 4.3 Core, driver
  `26.11.2`).
- **Checks needed on NVIDIA (e.g. RTX 3060 Ti):**
  - Confirm zero shader compile/link issues on `lodterrainpackedsoliddepth`, `lodterrainpackedsolid`, and the
    two-pass compute cull shader.
  - Confirm OpenGL sampler objects (`linearClampSampler` / `linearRepeatSampler`) on `vanillaWaterDepth`
    (`GL_DEPTH_COMPONENT32`), `climateField`, and `climateMaps` render identically with zero driver warnings or
    GL errors.
  - Confirm two-pass temporal HZB produces zero stalls (no GPU readbacks on normal frames, G342) and wins vs
    `.dlhzb twopass off`.

---

## Recommended execution order

1. **Instrument first (tiny, zero-risk):** Split `vh:opaque pass1 prepass` and `vh:opaque pass1 color` in
   `.dlframe` into `cutout` (L0) vs `solid` (L1+) sub-spans, and check Pass 2's rescued-cluster count under
   `.dlhzb on`. One 10-second capture immediately tells us whether **Item 1** (L1+ prepass skip), **Item 2**
   (L0 `GL_EQUAL` no-discard color), **Item 3** (Pass 2 overhead), or **Item 4** (L1+ fragment shading) has the
   biggest payoff.
2. **Tackle the top measured bottleneck one build at a time**, keeping a session toggle for clean `.dlframe` A/B
   comparison on each change.
3. **Never compromise G402 / G403:** Every terrain color shader variant must keep `BindExactWaterDepth` in
   `ApplyFrameUniforms` and keep `lodwatermurk.fsh`'s vanilla-junction `liquidDepth` fallback intact.
