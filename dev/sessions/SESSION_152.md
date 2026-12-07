# Session 152 — Regional indirect water batching, wave-reach oceanity gating, and opaque collect caching

**Date:** 2026-12-06  
**Builds:** `0.5.4-dev.53` (`7056d5c`), `0.5.4-dev.54` (`997710b`)  
**Branch:** `main` (not pushed)  
**Compatibility:** None; protocol / blob / schema remain `1 / 5 / 6`, no saved-setting changes.

## 1. Goal and starting evidence

Session 151's `0.5.4-dev.52` `.dlframe 10 gpu` captures on RX 9070 XT (1920×1080, VSync off) remained 100% CPU-bound (`end = 0.026 ms`), with nearly half of remaining `vh:*` CPU concentrated in two areas (~0.49 ms):
1. **Per-section water draws + distant oceanity misses (`0.335 ms`):** `vh:water:draw` (`0.209 ms`) + `vh:waterdepth:draw` (`0.126 ms`) drew ~355 water sections individually twice per frame and incurred ~355 `SectionOceanity` misses per frame (`1.22–1.38M` misses per 10 s capture).
2. **`vh:lod opaque:collect` (`0.157 ms`):** repeated per-section mask/seam scans, 4× neighbor lookups, and duplicate `liveMeshStats` lookups on every frame.

## 2. `0.5.4-dev.53` (`7056d5c`) — Regional indirect water, oceanity gating, and opaque collect caching

3-AI designed and code-reviewed (Antigravity, Claude Opus 5.5, ChatGPT Sol 6.2; unanimous `[APPROVE]` across 6 review rounds).

- **Pillar 1A — Regional indirect water batching (decision 154, G467, G469):**
  - Added `singleRegion: true` and `StageExpanded(...)` to `LodGpuGeometryMirror` (with exception-safe `Abandon` in both `StageExpanded` and `TryAllocateIn` so page-creation or upload exceptions leak zero arena bytes) and added `LodGpuMirrorFailureReason.Oversize`.
  - Reused the two unused 32-bit slots inside the 64-byte `LodGpuSectionRecord` (`vhRecordMask.zw`, offsets `40` and `44`) for `vhStandInQuarters` and IEEE-754 `vhOceanity` (`SingleToInt32Bits`), keeping opaque records bit-for-bit identical.
  - Added ASCII-only indirect water shaders (`lodwaterdepthindirect.vsh/.fsh`, `lodwateroitindirect.vsh/.fsh`) and strictly `VH_WATER_INDIRECT`-guarded hooks in `lodvertexinputs.vsh`, `lodwaterbody.vsh`, and `lodfragmentinputs.fsh` (all `VH_PACKED` / opaque shaders untouched), plus link-time active-uniform rejection (`EvaluateWaterDepthIndirectActiveUniforms`, `EvaluateWaterOitIndirectActiveUniforms`).
  - Added shared `SubmitWaterIndirect<TProvider>` (checking `added == 0` for `Empty` and calling `builder.End(...)` before checking `CommandCount == 0`, G467), frame-latched `.dlwater indirect on|off` (default `on`, retaining `waterMeshes` `MeshRef`s for live A/B and `.dlwater pipeline opaque`), and frame-scoped `waterDepthTransientMissingThisFrame` so a transient mirror gap skips OIT for that frame only without latching permanent failure or logging duplicate errors per frame (G469).
  - Isolated `waterMirror.StageExpanded` in its own `try/catch` inside `UploadFinishedMeshes` so water-mirror failures never veto terrain or `MeshRef` publication, charged both water copies against `uploadBudget` (`EstimateUploadBytesWithMirror`), and added `HandleWaterMirrorPublishFailure` with bounded `MaxTransientMirrorRetries` (`3`, re-dirtying the section via the normal mesh budget — note this rebuilds the section's terrain mesh as well, bounded to at most 3 attempts), reclaim-generation deferral for `CapacityExhausted`, and immediate halt for `Oversize`/`InvalidFormat`.
  - Hardened `LodGpuOpenGlDrawBackend` (`Create`, `UploadFrame`, `BeginCull`, `BeginDraw` exception rollback) and `LodGpuIndirectDrawer.Draw()` (propagating `EndDraw()` restore failure via `Failed`).
- **Pillar 1B — Exact wave-reach oceanity gating and split miss counters:**
  - Verified against engine `vertexwarp.vsh` that horizontal warp is identically zero when `glitchWaviness <= 0.1f && globalWarpIntensity <= 0f && (perceptionEffectId != 2 || perceptionEffectIntensity <= 0f)` (`DefaultShaderUniforms.GlobalWorldWarp`); `ComputeWaveReachCutoff` returns `0.0` when `WaterSeamStripBlocks <= 0 || WaterWaveReachBlocks <= 0f` and `viewDistance + WaterWaveReachBlocks + 1.0` otherwise, skipping `SectionOceanity` outside reach (`OceanitySkippedOutOfReach`).
  - Switched `SectionOceanity` to direct `GetMapRegion` with bounded 250 ms per-region retry cooldown and split counters (`OceanityHits`, `OceanityNoRegionMisses`, `OceanityEmptyMapMisses`, `OceanityCooldownSuppressed`, `OceanityExceptions`), evicted `oceanityBySection` in both `DisposeMeshRefs` and `SwapMeshRefs`, and removed dead `waterPass` code from `SetupSectionTransform`.
- **Pillar 2 — Safe `vh:lod opaque:collect` caching:**
  - Added `LodOpaqueMaskSeamCache` keyed on full ref + revision + `VanillaSeamDistanceField.BuildGeneration` (bumped on both `Build()` and `Clear()`), `openEdgesCache` keyed on `(world, LodWorld.HasDataRevision)`, single `liveMeshStats` lookup shared between `SetupSectionTransform` and `SubmitOpaqueMesh` (guarded by `lastSectionStatsCaptured` so neither cross-pass staleness nor `SectionKey(0, 0, 0) == 0` can misread stats), and `standInQuarters.Count != 0` fast path.
  - Intentionally dropped a `CanSkipSectionByPublishedMask` cache during design review because `CommittedReadyCells` and `SetMaskExcluded` cannot form a sound key without risking terrain/seabed holes.
- **Verification (`dev.53`):** Release `0` warnings; fast checks `35,388` assertions, `0` failures on both `1.22.0` and `1.22.7` (note: test 6 checking the depth→OIT frame-flag handoff is a source-text check, so callback handoff is source-traced rather than integration-tested; retry, exception rollback, and `SubmitWaterIndirect` flows are behavior-tested); `scripts/frost-shader-check.py` (17 shaders compiled & linked, 69 GPU pixel fixtures) and real AMD RX 9070 XT OpenGL depth + 6-MRT OIT bit-exact parity (`WAVINGSTUFF=0/1`, `0` forbidden uniforms, `lean` confirmed, `max_diff = 0.0`) passed on both `1.22.0` and `1.22.7`. Packaged (`dist/dodenslandscapes_0.5.4-dev.53.zip`, `98` entries, `1,260,316` bytes, SHA-256 `16551DDCAEFC5B9FFD6D75E2359AA11DBFFAB431BDC6EDC2AE47734F0469637E`) and copy-installed in both local Mods profiles.

## 3. `dev.53` playtest findings and `0.5.4-dev.54` (`997710b`)

Owner played `dev.53` on RX 9070 XT (7 `.dlframe 10 gpu` runs including surface day/night, cave down/inward/wall, and a lake A/B with `.dlwater indirect on` vs `off`):
- **Visual parity:** Owner confirmed *"Water looks the same."* Lake GPU water time was virtually unchanged (`0.133 -> 0.128 ms`).
- **Oceanity gating:** Lookups dropped from `1.22–1.38M` misses/capture to **`0` lookups / `0` misses** across all 7 runs (owner's config has `WaterSeamStripBlocks: 0`, so waves were already disabled in the shader).
- **Multi-page batch fragmentation caught in live data (G468):** The owner's world held `~34.25 MB` of cached water across 8 pages (4× 8 MiB vertex + 4× 4 MiB index = 48 MiB committed). Because `waterIndirectBuilder` used `preserveOrder: true`, streamed sections across those 4 page pairs shattered ~388 commands into **121–131 batches per pass** (~250 multi-draws/frame) — confirming Opus's Round 5/6 prediction.
- **Chat UX note:** Bare `.dlwater` printed settings only without the indirect/oceanity summary (which was behind `.dlwater log`).

**`0.5.4-dev.54` (`997710b`):**
- Switched `waterIndirectBuilder` to page-pair bucketing (`preserveOrder: false`; both water depth `GL_LESS` and weighted-blended OIT are order-independent) and raised water arena pages to `16 MiB` vertex / `8 MiB` index (same 48 MiB committed for the owner's world, half as many pages -> **2 batches/pass**).
- Extracted `DescribeWaterIndirectSummary()` and surfaced it directly in bare `.dlwater` and `.dlwater indirect` chat replies (plus `.dlwater` help text).
- **Verification (`dev.54`):** Release `0` warnings; fast checks `35,381` assertions, `0` failures on both `1.22.0` and `1.22.7`. Packaged (`dist/dodenslandscapes_0.5.4-dev.54.zip`, `98` entries, `1,260,294` bytes, SHA-256 `F2D6328F775249491820749BE350F52C57837AF4BC2CEA37D186CFBEF6D80034`) and copy-installed in both local Mods profiles.

## 4. Measured in-game `.dlframe 10 gpu` results (`dev.52` → `dev.53` → `dev.54`, RX 9070 XT, 1920×1080, VSync off)

| Scene | `vh:water:draw` | `vh:waterdepth:draw` | `vh:lod opaque:collect` | Total `vh:*` CPU | Water batches/cmds | FPS |
|---|---:|---:|---:|---:|---:|---:|
| Surface | `0.197 → 0.075 → 0.050 ms` (**-75%**) | `0.118 → 0.077 → 0.054 ms` (**-54%**) | `0.147 → 0.118 → 0.102 ms` (**-31%**) | `1.005 → 0.906 → 0.740 ms` (**-26%**) | `— → 125/387 → 2/374` | `364 → 337 → 316`* |
| Cave looking in | `0.187 → 0.076 → 0.053 ms` (**-72%**) | `0.141 → 0.077 → 0.056 ms` (**-60%**) | `0.155 → 0.121 → 0.102 ms` (**-34%**) | `1.047 → 0.927 → 0.771 ms` (**-26%**) | `— → 121/394 → 2/375` | `392 → 401 → 411`* |
| Cave wall | `0.209 → 0.077 → 0.052 ms` (**-75%**) | `0.126 → 0.079 → 0.056 ms` (**-56%**) | `0.157 → 0.121 → 0.100 ms` (**-36%**) | `1.056 → 0.930 → 0.765 ms` (**-28%**) | `— → 127/394 → 2/369` | `396 → 403 → 411`* |
| Lake A/B (`dev.53`, `off → on`) | `0.126 → 0.062 ms` (**-51%**) | `0.093 → 0.065 ms` (**-30%**) | `0.093 → 0.093 ms` | `0.833 → 0.737 ms` | `0/0 → 131/304` | `265 → 263` (GPU-bound, `end ≈ 1.9 ms`) |

- **\*Night darkness / shadow-pass effect confirmed:** Pitch-dark midnight (`dev.52`, `dev.53`) had `stage:ShadowFar = 0.000 ms` on both CPU and GPU; the lighter night in `dev.54` ran vanilla shadows (`+0.20–0.30 ms` GPU, `+0.05 ms` CPU), pushing the surface capture GPU-bound (`end = 1.07 ms`) while both CPU-bound cave scenes still reached **411 FPS** even with shadows active.
- Remaining mod CPU (~`0.75 ms` total) is now spread evenly across small slices (`opaque:collect` `0.10 ms`, `prepare:walk` `0.10 ms`, `farseer` `0.07 ms`, `opaque:pass1` `0.06 ms`, `waterdepth:draw` `0.056 ms`, `water:draw` `0.052 ms`).

## 5. Left open

- **Ocean-shore check with `WaterSeamStripBlocks > 0`:** confirm `oceanityHits > 0` at a real ocean shoreline (owner's test world had `WaterSeamStripBlocks: 0`, so wave-reach gating skipped 100% of lookups).
- **NVIDIA RTX 3060 Ti check:** confirm `dev.53`–`dev.54` indirect water path and `frost-shader-check.py` on NVIDIA.
- **Minor polish (Opus Round 6 nit):** if a section ever exhausts `MaxTransientMirrorRetries` and enters `waterArenaFailed`, distinguish the preflight message from a transient missing section (noting `.dlwater indirect off`).
