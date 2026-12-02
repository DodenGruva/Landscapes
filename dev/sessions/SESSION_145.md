# Session 145 — Vertical hillside seam holes fixed via chunk-bounds unification and edgeY mask check

**Date:** `2026-12-02`
**Branch/commit:** `main` (`f6b57b3`)
**Mod version:** `0.5.4-dev.20`
**Assist protocol / blob / schema:** `1 / 5 / 6`

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

The owner shared a gameplay replay from `0.5.4-dev.19` (`1920x1080`, AMD Radeon RX 9070 XT, vanilla view distance `96` / exact range `98` blocks, `OverlapMarginBlocks = 0`, `BandSinkVoxels = 1`) showing see-through terrain openings along vertical hillsides and slopes — never on flat ground. Two visual shapes appeared at chunk boundaries: steady 90° L-shaped dashed sky slits on treed hillsides and a continuous 1-block-wide 90° L-shaped chevron opening along two edges of a `32x32` chunk while both the vanilla interior and surrounding distant terrain stayed solid.

Decompiling Vintage Story 1.22.7/1.22.0 IL (`ChunkRenderer.AddTesselatedChunk`, `TesselatedChunk.MergeIfEqual`, `ChunkTesselator`, `ModelDataPoolLocation.IsVisible`, `FrustumCulling`, `Plane.AABBisOutside`) and reviewing the ownership path with 3-AI collaboration (Claude + ChatGPT) established three causes:

1. **Primary root cause (vanilla partial re-tesselation + mod single-pool read):** When Vintage Story performs an `edgeOnly` re-tesselation (`skipChunkCenter = true`, triggered when neighboring chunks stream in or update), `ChunkTesselator` resets `xMin..zMax` to `32/0`, leaves `centerParts = null`, and computes a shell-only `boundingSphere`. `ChunkRenderer.AddTesselatedChunk` then leaves `centerModelPoolLocations` on its earlier sphere while overwriting `edgeModelPoolLocations` with the shell-only sphere. Because `ModelDataPoolLocation.IsVisible` range-culls each pool location independently, sloped or tree-covered hillsides can push the 1-block outer shell past draw range while the 30×30×30 centre stays drawn. `VanillaChunkGeometry.TryReadDrawBounds` only read `Center[0]`, so the ownership mask stayed ready over the missing 1-block L-shaped shell and discarded cached LOD underneath.
2. **Secondary cause 1 (vertical chunk-plane ambiguity in `lodownershiptest.fsh`):** The shader checked horizontal `edgeX` and `edgeZ` chunk planes so boundary walls stay covered when either adjacent chunk is unowned, but omitted the symmetric `edgeY` (`cellY - 1`) check on `y = 32k` planes. On hillsides, `cellY` holds uphill terrain with its own closer draw sphere and can be owned while `cellY - 1` (which owns the top face at `y = 32k`) is not.
3. **Secondary cause 2 (LOD0 vs LOD1 ground range and stale spheres while stationary):** At `viewDistance = 96` and `LodBias = 1.0`, `LodLevel 0` reaches `101.19 m` while solid-ground `LodLevel 1` stops at `98.06 m`; checking any-LOD range could keep ground ownership past `LodLevel 1`. In addition, `AddTesselatedChunk` runs at `Before/0.99` (ahead of `LodTerrainRenderer` preparation at `Before/0.994`), so a sphere shift on re-tesselation waited up to the periodic resync interval while the camera stood still.

## Work narrative

1. **3-AI design convergence:** Two design rounds with Claude and ChatGPT verified the IL behavior on Vintage Story `1.22.0` and `1.22.7` and converged on keeping `OverlapMarginBlocks = 0` while fixing the vanilla split directly via a scoped Harmony patch plus mod-side read/range/shader hardening (decision 126).
2. **Implementation (`f6b57b3`):**
   - Added `VanillaChunkBoundsPatch` (`HarmonyId = "dodenslandscapes.chunkbounds"`) patching `ChunkRenderer.AddTesselatedChunk(TesselatedChunk, ClientChunk)` and `TesselatedChunk.MergeIfEqual(TesselatedChunk)` via `AccessTools.FieldRefAccess`. Tracks pre-union centre baseline bounds in `ConditionalWeakTable`s and computes exact conservative sphere unions (`UnionSpheres`, matching `Plane.AABBisOutside` float32 `radius / 1.7320508f` half-extent decoding + `MathF.BitIncrement` enclosure) on edge-only uploads and all 3 `MergeIfEqual` merge orders, restores centre bounds on empty edge uploads, and notifies `LodTerrainRenderer` on every dimension-0 upload at `Before/0.99`. Added `.dlexact spherepatch [on|off]` diagnostic toggle (VTML-safe, no angle brackets).
   - Replaced `VanillaChunkGeometry.TryReadDrawBounds` with tri-state `ReadDrawBounds` (`Unavailable | Exact | Split`) scanning every drawable, non-hidden, recognized-LOD pool location across both `Center` and `Edge`, plus `TryReadPoolGroupBounds` and `AllPoolGroupsDrawGround`.
   - Added `VanillaDrawRange.DrawsGround` / `DrawsGroundWithMargin` requiring `LodLevel 1` whenever `EverywhereLod` is present; wired `VanillaRenderReadiness` (`CollectRangeLosses`, `QueueRangeGains`, `HasPendingPublication`), `LodTerrainRenderer.HandoffGaps`, and `LogCoverageAudit`.
   - Added same-frame `RefreshUploadedReadinessCells` at `Before/0.994` (ahead of `SweepRangeLosses`): updates stored spheres, immediately withdraws out-of-range or `Split` cells without forcing a full sweep while stationary, restores `MaskExcluded` air-to-solid transitions in range, and marks `chunk.Empty` mask-excluded. Explicit `Split` denial in the probe path prevents falling through to permissive `ColumnCertainlyNotDrawn`.
   - Added ground-only `edgeY` plane-ambiguity check (`ownershipBand != 1 && edgeY == 1 && cellY > 0` with 8-cell corner short-circuiting) to `lodownershiptest.fsh`, leaving water (`ownershipBand == 1`) untouched.
   - Hardened `SkipVanillaOwnedSection` with `CanSkipSectionByPublishedMask` checking the `±1 X/Z` shader halo across every Y slice.
3. **3-AI post-implementation code review catches (all fixed before packaging):**
   - **ChatGPT caught 5 concrete issues:** (1) missing `+1 X/Z` halo in `CanSkipSectionByPublishedMask` for east/south walls at `sectionLocal == 64*step`; (2) `MergeIfEqual` toggle/failed-prefix race that could zero `boundingSphere` on a live queued mesh (fixed with `MergeState.Captured`); (3) stale `MaskExcluded` on air-to-solid uploads in `RefreshUploadedReadinessCells`; (4) float32 `PlaneSqrt3F` decoding mismatch in `UnionSpheres`; (5) direct per-cell withdrawal to avoid full sweeps while stationary + visible warning on `Uninstall` failure.
   - **Claude caught 1 performance blocker:** `CanSkipSectionByPublishedMask` initially required `mask.IsReady(cell)` for every `cy`, which rejected every real terrain column that has air chunks above the surface (`VanillaReady && IsMaskExcluded`) and silently disabled `WholeMeshSkip`. Updated to accept `mask.IsReady(cell) || (readiness.State(cell) == VanillaReadinessState.VanillaReady && readiness.IsMaskExcluded(cell))` and added dedicated tests for both air-allowed and unmasked-solid-blocked cases (G425).
4. **Verification:**
   - Fast checks (harness-tested): `33,089` assertions, `0` failures on both Vintage Story `1.22.0` and `1.22.7`.
   - Real OpenGL shader verification (integration-tested on both `1.22.0` and `1.22.7`): all 14 ownership shader variants (`lodterrainpacked`, `lodterrainpackeddepth`, `lodterrainpackedearlyz`, `lodterrain`, `lodwater`, `lodwaterdepth`, `lodwateroit` × `SSAOLEVEL 0/1`) compiled and linked, plus 7/7 live GPU pixel assertions for `edgeY`, 8-corner intersections, and unchanged water semantics.
   - Release build on `1.22.7` compiled with `0` warnings / `0` errors, packaged (`dist/dodenslandscapes_0.5.4-dev.20.zip`, `93` files, `1,177,740` bytes, `DodensLandscapes.dll` only, `0` `.pdb`s, SHA-256 `9CCA7BD5AB18EE1C010473831E12DC18FDF0BD37995EC2E03C56A1460F01C2B0`), and copy-installed to both local Mods profiles.
   - **Human-tested verdict (`0.5.4-dev.20`):** Owner confirmed the hillside holes are gone (*"Looks good, I don't see any holes like before."*), while noting that `.dlexact audit` still reported some cells as `hidden with nothing drawing` (`122` at `96` render distance, `12` at `32` render distance) — logged in `dev/TODO.md` for follow-up.

---

## Delivered

- **Playable test checkpoint `0.5.4-dev.20` (`f6b57b3`):**
  - Source: `VanillaChunkBoundsPatch.cs` (new), `VanillaChunkGeometry.cs`, `VanillaDrawRange.cs`, `VanillaRenderReadiness.cs`, `LodTerrainRenderer.cs`, `LodTerrainRenderer.HandoffGaps.cs`, `VintageHorizonsModSystem.cs`, `lodownershiptest.fsh`.
  - Tests: expanded `VanillaDrawRangeChecks.cs`, `StaticAssetChecks.cs`, `TerrainSamplerChecks.cs` (`33,089` assertions, `0` failures on `1.22.0` and `1.22.7`).
  - Artifact: `dist/dodenslandscapes_0.5.4-dev.20.zip`, copy-installed to both local Mods folders (older zips preserved), committed locally on `main` (not pushed).
- **Documentation (this session wrap-up):** `SESSION_145.md`, `INDEX.md`, `CHANGELOG.md`, `GOTCHAS.md` (`G424`–`G425`), `ARCHITECTURE.md` (decision `126`), `TODO.md`, `STATUS.md`.

## Decisions

- **Decision 126 (chunk-bounds unification + tri-state read + `edgeY` check, keeping zero overlap):** Rather than re-introducing a 1-chunk overlap margin (`OverlapMarginBlocks > 0`) that adds fragment overdraw around the entire vanilla perimeter, keep `OverlapMarginBlocks = 0` and unify centre/edge draw spheres at the vanilla upload/merge boundary via `VanillaChunkBoundsPatch`, paired with full-pool split detection, solid-ground LOD1 range gating, same-frame upload refresh, and a ground-only `edgeY` plane check.
- **Rejected alternative:** Re-enabling a 1-chunk overlap margin under vanilla terrain — works around the split symptom at the cost of extra overdraw and seam overlap; unnecessary once centre and edge spheres stay unified.

## Traps

- **G424:** Vintage Story's `edgeOnly` partial re-tesselations (`skipChunkCenter = true`) overwrite `edgeModelPoolLocations` with a shell-only `boundingSphere` while leaving `centerModelPoolLocations` on its earlier sphere, letting sloped/treed chunk shells range-cull independently from their centres. Always scan every pool location across both `Center` and `Edge`, deny ownership on `Split` without falling through to `ColumnCertainlyNotDrawn`, and unify bounds across `AddTesselatedChunk` and `MergeIfEqual` using `MergeState.Captured` and exact float32 `Plane.AABBisOutside` (`radius / 1.7320508f`) math.
- **G425:** Vertical chunk-plane ambiguity (`y = 32k`) and `CanSkipSectionByPublishedMask` air-cell / `±1` halo mismatch. On hillsides, `y = 32k` top faces fall into `cellY` (uphill chunk) and need a ground-only `edgeY` (`cellY - 1`) check in `lodownershiptest.fsh` (never on water, `ownershipBand == 1`). On the CPU side, `CanSkipSectionByPublishedMask` must cover the `±1 X/Z` halo (both `-1` and `+1`) and accept ready air cells (`VanillaReady && IsMaskExcluded`) alongside `mask.IsReady(cell)`, or `WholeMeshSkip` silently stops firing on every real terrain column that has air chunks above the surface.

## Flagged and unverified

- **Judgement calls awaiting human review:** None.
- **Open follow-up / unverified claims:**
  - **`.dlexact audit` non-zero `hidden with nothing drawing` counts (human-observed on `0.5.4-dev.20`):** Owner observed `122` cells at `96` render distance and `12` at `32` render distance even though no visual terrain holes appeared. Investigate what category of cells triggers `overOwned` in `LogCoverageAudit` (e.g., underground cave-culled/hidden chunks, `Empty` chunks whose mask texel was still set, or chunks with empty/all-hidden pool arrays where `AllPoolGroupsDrawGround` returns `false` while `mask.IsReady` is `true`).
  - **Cross-GPU verification:** `0.5.4-dev.20` has been verified visually on AMD RX 9070 XT and harness/OpenGL-tested offline; live RTX 3060 Ti check and `VanillaOwnedDrawsSkipped` telemetry verification remain open.
