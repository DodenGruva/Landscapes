# Session 141 — Wave 2 Opaque LOD Terrain GPU Optimization

**Date:** `2026-11-24`
**Branch/commits:** `main`, dev.102 `14e5778`, dev.103 `d6fcec6`, dev.104 `c739f46`, dev.105 `2328e2c`, dev.106 `e3471d7`, dev.107 `45e1e85`
**Mod version:** `0.5.3-dev.107`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and investigation

Executed the Wave 2 opaque LOD terrain optimization plan ([PLAN_OPAQUE_TERRAIN_OPTIMIZATION.md](../plans/PLAN_OPAQUE_TERRAIN_OPTIMIZATION.md)) on top of Wave 1 (`0.5.3-dev.93`–`dev.95`, Session 137). Every change was paired with a session toggle (or clean before/after build), measured via `.dlframe 10 gpu` at the same high mountain/autumn-valley overlook scene on the owner's AMD Radeon RX 9070 XT (`1920x1080` render target, GL 4.3 Core, driver `26.11.2`), verified visually by the owner, compiled and linked in real headless OpenGL, and verified with the fast check suite on both Vintage Story `1.22.0` and `1.22.7`.

## Work narrative

### 1. Phase 0 — Sub-pass instrumentation (`dev.102`, `14e5778`)
- Split `.dlframe` opaque GPU spans into `cutout` vs `solid` for Pass 1 pre-pass, Pass 1 color, Pass 2 color, and split equivalents (`LodTerrainRenderer.cs`), added explicit Pass 1 / Pass 2 rescue formatting in `LodGpuCullPass.cs` / `LodGpuCullTelemetry.cs`, and reported last-frame batch/command counts in `.dlhzb`.
- **Measured Wave 1 baseline (`dev.102`):** whole frame `4.625 ms` (`216.2 FPS`), `vh:lod opaque` `1.992 ms` (`pass1 prepass cutout` `0.385 ms`, `pass1 prepass solid` `0.179 ms`, `pass1 color cutout` `0.861 ms`, `pass1 color solid` `0.444 ms`, `pass2 color` `0.076 ms`, `hzb + cull` `0.034 ms`).
- **Daytime tall-mountain cloud-shadow check (Plan Item 5):** toggling Far Clouds shadows on vs off at this daytime peak-in-clouds scene moved `vh:lod opaque` by only `0.011 ms` (`1.992 -> 1.981 ms`); skipped as negligible.

### 2. Skip L1+ solid Z-prepass & test/revert `nodiscard` (`dev.103`, `d6fcec6`)
- **Kept (Item 1):** Skipped the depth pre-pass on pure-solid interior L1+ batches (`SolidDepthPrepass = false`, `.dlprepass solid on|off`), drawing `packedSolidProg` in a single `DepthFunc(Less)` + `DepthMask(true)` pass after L0 pre-pass and color. Saved `-0.189 ms` pre-pass vs `+0.014 ms` solid color overdraw = **`-0.175 ms` net** (93% retained).
- **Reverted in `dev.104` (Item 2):** Tested a zero-discard `GL_EQUAL` L0 color shader (`lodterrainpackedprepassed.vsh/.fsh`, `.dlprepass nodiscard`). Saved only `0.022 ms` (`0.846 -> 0.824 ms`), and the owner caught texture Z-fighting at the vanilla/LOD seam (`2026-11-24_00-51-55.png`): on coplanar seam faces, `packedDepthProg` discards owned LOD pixels leaving `Z_vanilla` in depth, so omitting `lodownershiptest.fsh` allowed `GL_EQUAL` to pass against `Z_vanilla` and overwrite vanilla terrain (G411). Removed completely in `dev.104`.

### 3. Dead water-code strip, lean varyings, shadow-matrix guard & TAA HZB pad (`dev.104`, `c739f46`)
- Reverted `nodiscard` / `lodterrainpackedprepassed`.
- Added `VH_HZB_PIXEL_PAD` / `uniform float taaPixelPad` (`1.0 px` when distant TAA is active, `.dlhzb taapad on|off`) to `TwoPassPrimaryCullSource` in `LodHzbClassifier.cs`; Pass 2 delta was negligible (`0.073 -> 0.070 ms`, still `17.8%` rescued, likely due to foreground waving vanilla trees).
- Specialized packed opaque shaders via `#ifdef VH_PACKED` and `#define VH_PURE_SOLID 1` (in both `lodterrainpackedsolid.vsh` and `.fsh`):
  - Stripped unreachable water wave warping (`lodvertexsurface.vsh`), water Fresnel (`lodsurfacecolor.fsh`), and ~86 lines of unreachable water foam / 3x 3D `gnoise` / glint (`lodsurfacefinish.fsh`) from all packed opaque shaders.
  - Replaced redundant `yLevel` (`#define yLevel terrainPos.y`) and `rgbaFog` (`#define rgbaFog rgbaFogIn`) varyings on `VH_PACKED`, and stripped 8 unused varyings (`sectionLocal`, `radialDistance`, `vhPlaneUv`, `vhMaskSectionOrigin`, `vhBlockSlot`, `vhFaceAxis`) plus `vhFace >= 6u` / `blockTable` vertex branches on `VH_PURE_SOLID` (34 → 19 floats on L1+).
  - Added `&& vhBoxDist < vhLodShadowFade.y` guard in `lodsurfacefinish.fsh` to skip the `vhLodShadowMatrix` multiply outside the 3D shadow fade radius.
- **Result:** `pass1 color solid` dropped **`-35.1%`** (`0.484 -> 0.314 ms`, `-0.170 ms`), taking `vh:lod opaque` to **`1.654 ms`** (`247.7 FPS`).

### 4. L0 diagnostic probes & lean Outer-L0 tier (`dev.105` `2328e2c`, `dev.106` `e3471d7`)
- With L1+ down to `0.31 ms`, 73% of remaining opaque cost sat in L0 (`0.836 ms` color + `0.380 ms` pre-pass). Three in-game probes on `dev.104` isolated L0 feature costs:
  - `.dltint leafcheap on`: `-0.071 ms` (`0.836 -> 0.765 ms`; owner could see a visual change in autumn foliage, so left off).
  - `.dlclouds smallshadows 0`: `-0.033 ms` (`0.836 -> 0.803 ms`).
  - `.dltexture off`: only `-0.024 ms` (`0.836 -> 0.812 ms`), proving the ~200-line seam-band decoder's compiled-in VGPR/varying footprint mattered even when branched off.
- **`dev.105`:** Split packed opaque batches three ways (`LodGpuBatchKind`: `Cutout`, `OuterCutout`, `PureSolid`) and added `VH_NO_SEAM` lean Outer-L0 shaders (`lodterrainpackedouter.vsh/.fsh` at 23 varyings, `lodterrainpackedouterdepth.vsh/.fsh` at 4 varyings with zero ownership test), toggleable via `.dlprepass outer on|off`. Also stripped unreachable `applyLiquidWarping` from `lodterrainpackeddepth.vsh` and skipped redundant breakup `valuenoise` when `vhTextureShown >= 0.999`. Owner saw zero visual difference; `vh:lod opaque` dropped to `1.612 ms`, and `.dlhzb` revealed that coarse bounding-square overlap left `3,148` commands in `inner cutout` and only `640` in `outer L0` (G412).
- **`dev.106`:** Added O(1) `columnReadyCounts` + `HasReadyInWindow` on `VanillaReadinessMask` and `ActiveSeamCellLimit` + `HasCellBelow` on `VanillaSeamDistanceField`, replacing bounding-square checks in `ClassifyPackedSection`. Outer-L0 commands jumped `2.4x` (`640 -> 1,552`, inner cutout `3,148 -> 2,218`, solid `1,574 -> 1,609`). Clean back-to-back A/B on `dev.106`: `vh:lod opaque` `1.590 ms` (`outer off`) → **`1.570 ms`** (`outer on`, pre-pass `0.369 -> 0.346 ms`), whole frame **`4.009 ms` (`249.4 FPS`)**.

### 5. 64x64x64 3D hardware value-noise LUT & `.dlframe` chat notice (`dev.107`, `45e1e85`)
- Added `LodTerrainNoiseLut` (`64x64x64` `R8` deterministic tileable lattice, 256 KiB VRAM) uploaded once as `GL_TEXTURE_3D` (`GL_LINEAR`, `GL_REPEAT`) on reserved unit `27` (`LodTerrainSamplerLayout.NoiseLut3d`, bound via cached `GL.GetUniformLocation` + `GL.Uniform1` because Vintage Story's sampler scanner only tracks 2D/shadow samplers, G413).
- Replaced all four fragment `valuenoise()` call sites (breakup, frost, weather edge, seasonal row) with `vhValueNoise(vec3 p)` using cubic Hermite weights and modulo-64 cell wrap before adding `d + 0.5` for exact float32 precision at 512k+ block coordinates (`.dlprepass noiselut on|off`).
- Added main-thread `api.ShowChatMessage` completion notice in `LodFrameCapture.Save` so `.dlframe` reports when recording finishes without needing a stopwatch.
- **Clean back-to-back A/B on `dev.107`:** `vh:lod opaque` `1.549 ms` (`noiselut off`) → **`1.465 ms`** (`noiselut on`, `-0.084 ms` / `-5.4%`), Pass 1 color `1.080 -> 0.996 ms` (`cutout 0.577 -> 0.522 ms`, `outer 0.176 -> 0.164 ms`, `solid 0.325 -> 0.308 ms`), whole frame **`3.940 ms` (`253.8 FPS`, `+6.2 FPS`)**. Owner: "I can't see any substantial visual difference. It still looks great."

## Measured Wave 2 Progression (RX 9070 XT, `1920x1080`, same overlook scene)

| Metric (median) | `dev.102` (Wave 1) | `dev.104` (lean L1+) | `dev.106` (outer L0) | `dev.107` (+3D LUT) | Wave 2 Total |
|---|---:|---:|---:|---:|---:|
| **Whole frame (FPS)** | `4.625 ms` (`216.2`) | `4.036 ms` (`247.7`) | `4.009 ms` (`249.4`) | **`3.940 ms` (`253.8`)** | **`-0.685 ms` (`+37.6 FPS`)** |
| **`vh:lod opaque`** | `1.992 ms` | `1.654 ms` | `1.570 ms` | **`1.465 ms`** | **`-0.527 ms` (`-26.5%`)** |
| `pass1 prepass` | `0.564 ms` | `0.380 ms` | `0.346 ms` | **`0.344 ms`** | **`-0.220 ms` (`-39.0%`)** |
| `pass1 color` | `1.319 ms` | `1.153 ms` | `1.101 ms` | **`0.996 ms`** | **`-0.323 ms` (`-24.5%`)** |
| `pass2 color` | `0.076 ms` | `0.070 ms` | `0.073 ms` | `0.072 ms` | `-0.004 ms` |

High-speed fly-around after `dev.107` capture (`2,000–3,800` blocks/min): `271–310 FPS` average, `3.2–3.5 ms` median frame, near-zero >50 ms hitches.

## Verification

- **OpenGL shader compilation:** all 9 terrain/water shader programs (`lodterrainpacked`, `lodterrainpackedouter`, `lodterrainpackedsolid`, `lodterrainpackeddepth`, `lodterrainpackedouterdepth`, `lodterrainpackedsoliddepth`, `lodterrain`, `lodterrainindirect`, `lodwater`) compiled and linked with 0 errors in real headless OpenGL on the RX 9070 XT driver.
- **Fast checks:** `28,856` assertions, 0 failures on both Vintage Story `1.22.0` and `1.22.7`; Release compiled on `1.22.7` last, packaged cleanly (89 entries, no `.pdb`), copy-installed and SHA-256 verified in both profiles.
- **Cross-GPU (NVIDIA RTX 3060 Ti):** owner confirmed `0.5.3-dev.107` runs on the NVIDIA card; noted flickering shadow issues to be investigated separately.

## Decisions

- **Decision 118:** Three-tier packed opaque shader specialization (`Cutout`, `OuterCutout`, `PureSolid`) classified by exact per-cell `VanillaReadinessMask` + `VanillaSeamDistanceField` queries, single-pass `Less` pure-solid L1+ rendering (`SolidDepthPrepass = false`), and dead water-code/varying stripping on `VH_PACKED` / `VH_NO_SEAM` / `VH_PURE_SOLID`. Rejected: omitting `lodownershiptest.fsh` in L0 `GL_EQUAL` (`nodiscard`, causes coplanar seam Z-fighting, G411); switching `leafcheap` on by default (visible autumn foliage change).
- **Decision 119:** `64x64x64` `R8` tileable 3D hardware value-noise LUT (`LodTerrainNoiseLut`) bound on reserved unit `27` with cubic Hermite weights and modulo-64 coordinate wrap for fragment breakup, frost, weather edge, and seasonal row noise.

## Traps

- **G411:** Never omit `lodownershiptest.fsh` in a `GL_EQUAL` color pass on any batch that can overlap vanilla terrain (`Z_vanilla` passes `GL_EQUAL` on coplanar seam faces and flickers).
- **G412:** Testing only the square bounding box of `VanillaReadinessMask` / `VanillaSeamDistanceField` misclassifies >80% of L0 sections and corner L1+ sections as seam-active; query actual per-cell ownership and active seam distance.
- **G413:** Vintage Story's `ShaderProgram.collectTextureNames()` only scans 2D/shadow samplers; `uniform sampler3D` must reserve a unit above `LodTerrainSamplerLayout.Bindings` and bind via cached `GL.GetUniformLocation` + `GL.Uniform1` + `TextureTarget.Texture3D`.

## Flagged and left open

- **NVIDIA RTX 3060 Ti flickering shadows:** owner confirmed `dev.107` runs on NVIDIA with flickering shadow issues; investigate separately in a dedicated session.
- **Shallow distant water moiré shimmer (pre-existing):** owner captured a high-angle video (`Vintage Story_replay_2026.11.24-01.30.mp4`) showing angle-dependent moiré shimmer on 1–2 block shallow distant lakes; audited all Wave 2 diffs and confirmed water shaders/water depth were untouched — track as a separate visual polish item.
- **Optional Pass 2 compaction:** `pass2 color` is down to `0.072 ms` (`4.9%` of opaque); `GL_ARB_indirect_parameters` (`MultiDrawElementsIndirectCount`) remains optional if chasing `<0.04 ms`.
