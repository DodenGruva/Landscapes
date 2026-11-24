# Session 142 — NVIDIA Cached Grass Seasonal-Row Flicker Fix

**Date:** `2026-11-24`
**Branch/commit:** `main`, `0.5.3-dev.108` (`ae5030b`)
**Mod version:** `0.5.3-dev.108`
**Assist protocol / blob / schema:** `1 / 4 / 6`

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Testing `0.5.3-dev.107` on the owner's NVIDIA RTX 3060 Ti surfaced a z-fighting-like shimmer on grass blocks only, absent on AMD (RX 9070 XT) and absent on every other block type. The owner suspected the grass overlay texture on top of soil.

Source-tracing ruled out overlapping geometry and the grass-over-soil overlay: both vanilla `chunktopsoil.fsh` and LOD `lodterrainbody.fsh` composite grass over soil in a single pass, and the seam-band ground decoder already snaps flat-face planes via `snapToPlane()`.

Auditing every discontinuous `floor()` / `ceil()` / `fract()` call across all fragment shaders surfaced a regression of G300 introduced when packed climate/seasonal tinting moved from the vertex shader into `lodsurfacecolor.fsh` in `0.5.3-dev.57` (and `dev.107` was the first `0.5.3` build playtested on the owner's NVIDIA machine):

- `lodsurfacecolor.fsh` called `seasonAt(vhSeasonPage, floor(terrainPos), vhIsLeaves)` on raw interpolated `terrainPos`, and `int vhRainY = int(floor(yLevel))` on raw interpolated `yLevel` (`terrainPos.y`).
- On flat horizontal grass tops at integer `y`, AMD interpolates exact `y`, while NVIDIA interpolates `y - epsilon` on some pixels and `y` on neighbors (G300), flipping `floor(terrainPos).y` between `y - 1` and `y` pixel-by-pixel.
- Offline simulation of `LodTerrainNoiseLut` + `seasonAt()` showed **~45–50% of grass blocks** on a flat meadow land on a different discrete `grasstint.png` row between `y` and `y - 1` (with adjacent rows jumping up to 66–71 RGB levels between green and rust-brown in autumn), creating a two-tone shimmer that closely mimics grass z-fighting against brown soil underneath.
- Only blocks with climate/seasonal maps (`vhTintPage < 255` / `vhSeasonPage < 255`) enter this path, which is why stone, bare dirt, sand, gravel, snow, and wood never showed it.
- Owner confirmed in-game on NVIDIA: the flickering occurred only on cached terrain and disappeared immediately with `.dltint leaves off`.

The audit also caught a companion unsnapped height floor in `lodownershiptest.fsh` (`int cellY = int(floor(sectionLocal.y / 32.0));`), which can flip between the owned solid chunk below and unowned air chunk above on flat top faces at exact 32-block multiples (`y = 64, 96, 128, ...`).

## Work narrative

1. **Plane-snapping helper in `lodfragmentinputs.fsh` (`vhSnapPlane`):** Added `vhSnapPlane(float v)` inside `#ifdef VH_PACKED` with the same `1/32` block slack (`0.03125`) as `lodownership.fsh`'s `snapToPlane()`, because `VH_NO_SEAM` shaders (`lodterrainpackedouter`, `lodterrainpackedsolid`) omit `lodownership.fsh`.
2. **Snapped rainfall and seasonal tint coordinates in `lodsurfacecolor.fsh`:**
   - Replaced `int(floor(yLevel))` with `int(floor(vhSnapPlane(yLevel)))`.
   - Snapped `terrainPos` before flooring for `seasonAt()`: horizontal `y` uses `vhSnapPlane(terrainPos.y)` (preserving half-block slabs at `.5` and quarter-block mats at `.25`), while vertical walls (`vhFaceAxis == 2` for X walls, `vhFaceAxis == 3` for Z walls; `abs(normal.x/z) > 0.5` on `VH_PURE_SOLID`) use `floor(coord + 0.5)` because float32 ULP at `512k+` world coordinates (`0.0625` at `512,000`, `0.125` past `1,048,576`) exceeds `1/32` block (G414). Kept zero extra `#else` preprocessor branches so `StaticAssetChecks`'s fragment-alternative count stays unchanged.
3. **Snapped chunk-Y ownership in `lodownershiptest.fsh`:** Changed `int cellY = int(floor(sectionLocal.y / 32.0));` to `int cellY = int(floor(snapToPlane(sectionLocal.y, 32.0) / 32.0));`.
4. **Regression checks (`TerrainSamplerChecks.cs`):** Updated the packed-fragment check to require `vhSnapPlane(yLevel)`, `vhSnapPlane(terrainPos.y)`, `seasonAt(vhSeasonPage, vhSeasonPos, vhIsLeaves)`, and `snapToPlane(sectionLocal.y, 32.0)`, while rejecting raw `int(floor(yLevel))` and `seasonAt(vhSeasonPage, floor(terrainPos)`.
5. **Verification:**
   - All 10 non-OIT terrain/water shaders (`lodterrainpacked*`, `lodterrain`, `lodterrainindirect`, `lodwater`, `lodwaterdepth`) compiled and linked with 0 errors in real headless OpenGL.
   - Fast check suite passed `28,858` assertions, 0 failures on both Vintage Story `1.22.0` and `1.22.7`.
   - Packaged Release on `1.22.7` (`dist/dodenslandscapes_0.5.3-dev.108.zip`, 89 entries, no `.pdb`) and copy-installed with SHA-256 verification to both local Mods profiles.
   - **Human-tested (NVIDIA RTX 3060 Ti):** owner re-enabled `.dltint leaves on` on `0.5.3-dev.108` and confirmed: "Excellent. That fixed it."

---

## Delivered

- **`0.5.3-dev.108` (`ae5030b`):**
  - Shader fix: `lodfragmentinputs.fsh` (`vhSnapPlane`), `lodsurfacecolor.fsh` (snapped rainfall height and face-aware seasonal block coordinates), `lodownershiptest.fsh` (32-block Y plane snap).
  - Tests: `TerrainSamplerChecks.cs` regression guards (`28,858` assertions, 0 failures on `1.22.0` and `1.22.7`).
  - Artifact: `dist/dodenslandscapes_0.5.3-dev.108.zip` (89 entries, no `.pdb`), copy-installed and SHA-256 verified in both profiles, owner-verified on NVIDIA RTX 3060 Ti.

## Decisions

- **Wall plane snap uses nearest-integer rounding (`floor(coord + 0.5)`) rather than `0.03125` slack:** on vertical walls (`vhFaceAxis == 2` or `3`), the face's normal axis is always an integer block plane, and at `512,000+` world coordinates float32 ULP (`0.0625`–`0.125`) exceeds `MASK_PLANE_SLACK` (`0.03125`). Horizontal faces keep `0.03125` slack (`vhSnapPlane`) so half-block slabs and quarter-block thin cover stay in their own block without needing a separate branch.

## Traps

- **G414:** Moving vertex-stage lookups (`floor(terrainPos)`, `floor(yLevel)`) into the fragment stage reintroduces NVIDIA G300 pixel flicker on flat faces — most visibly on grass blocks whose discrete seasonal tint rows jump sharply between green and brown in autumn. Furthermore, a fixed `1/32` (`0.03125`) snap slack is smaller than 1 ULP of float32 at `512k+` world coordinates (`0.0625`), so vertical walls using summed `terrainPos` must snap with nearest-integer rounding (`floor(coord + 0.5)`) on their face-normal axis rather than `0.03125` slack.

## Flagged and unverified

- **Still open from Session 141:** separate NVIDIA RTX 3060 Ti flickering shadows report, shallow distant water moire shimmer, and optional Pass 2 indirect-count compaction remain tracked in `dev/TODO.md`.
