# Session 159 — Faster terrain loading, seam-repair elimination, and Phase 5A teleport cleanup (`0.5.5-dev.9`–`dev.17`)

**Date:** `2026-12-15`
**Branch/commit:** `main` / `5c02bac` (`0.5.5-dev.17`; also records `dev.9` `8ef2388`, plan revisions `97a334a`, `dev.10` `177c58f`, `dev.11` `024bdfd`, `dev.12` `c5a1121`, `dev.13` `0c3a744`, `dev.14` `ffcb3b8`, `dev.15` `b1ed07e`, `dev.16` `59c52f3`)
**Mod version:** `0.5.5-dev.17`
**Assist protocol / blob / schema:** `1 / 5 / 6` (unchanged). No saved-setting changes.

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Starting from `0.5.5-dev.8` (`765a52e` / `766a2bb`), ordinary warm cached joins on the owner's reference 11,689-section world (RX 9070 XT, 32,768-block reach) took `80.2 s` to reach `1,200` meshes (`3.6 s` to first mesh). After reviewing [PLAN_TERRAIN_LOADING_AND_REFINEMENT.md](../plans/PLAN_TERRAIN_LOADING_AND_REFINEMENT.md) against live source with Claude Opus 5.5, ChatGPT Sol 6.2, and (from `dev.11` onward) local Qwen4, we agreed on the revised Section 6 roadmap: fix three existing loading-correctness bugs first, establish baseline telemetry and a zero-diff mesher harness, feed existing workers, land CPU mesher shortcuts behind the harness, scale workers and cancellation, remove the load-install and seam-repair bottlenecks, and finish with Phase 5A teleport cleanup while deferring Piece D, Phase 5B direct descent, and Phase 6 return caching.

## Work narrative

### 1. Step 0–1: Correctness fixes, baseline telemetry & differential harness (`dev.9`–`dev.10`, `8ef2388`, `177c58f`)

- **Three loading correctness fixes (`dev.9`, decision 168, G492):**
  - Publication-time seam recheck (`RecordPublishedSeamGuesses`): clears any `AssumedCoveredSides` bit whose neighbour is already resident, failed, or absent from `HasDataSet`, queueing one repair when any bit changed.
  - Terminal faulted mesh jobs: `LodWorker.MeshLoop` publishes `MeshResult.Failed` on `BuildMesh` exceptions so `meshJobInFlight` is never stranded, with job-ID-gated release (`TryReleaseMeshJob`) and bounded `InputRevision`-scoped retries (`HandleMeshBuildFailure`).
  - Adoption-gated load repairs: `LodWorld.InstallLoaded` returns `bool` so `InstallLoadedSections` credits `PaletteEntriesRepaired` and dirties saves/renders only when the section was actually adopted.
- **Baseline instrumentation & differential harness (`dev.10`, decision 170):** Added `LodDrainStopStats` (drained/time/bytes/count/backlog), 4 Hz live coverage against a frozen baseline-policy cell footprint, `LodCaveCull.Prepare` test seam, `LoadingDifferentialChecks` (11 golden SHA-256 digests + coast/water/withheld/missing-middle/handoff fixtures), and `MeshField` CLI. Live `dev.10` baseline on the 11,689-section world: first mesh `3.6 s`, `100 / 300 / 600 / 1,200` meshes at `16.3 / 28.1 / 43.0 / 80.2 s`.

### 2. Step 2–3: Feeding workers & zero-diff mesher shortcuts (`dev.11`–`dev.12`, `024bdfd`, `c5a1121`)

- **Feeding existing workers (`dev.11`, decision 169):** Raised client install cap to `4 MiB`, split per-frame snapshot copy bytes from a `64 MiB` total retained-bytes ceiling (`OutstandingMeshBytes`), added a bounded zero-GPU discard drain in `UploadFinishedMeshes`, and added bounded `LodStorageThread` read-ahead (`MaxReadsPerPass = 8`, `16 MiB / 64`-item backpressure with wake-on-consume).
- **Zero-diff Phase 1 cave-cull & mesher shortcuts (`dev.12`, decision 170, G493):** Landed occupancy span/bitset fills, ordinary-side conservative bounds, bulk sky-daylight seeding, directional sweep truncation, and 64-height bitset through-rays — verified bit-for-bit identical on both cave fill masks and final meshes across 384 real-cache sections (**3.78×** faster L0, **5.58×** faster L1). Added `LodLoadingTelemetry.IsUsableCamera` rejecting unsynced Frame-1 `(0,0,0)` `CameraPos` placeholders so join coverage freezes on the player's actual spawn.

### 3. Step 4: Cancellation, side priority, look-ahead & 6-worker scaling (`dev.13`, `0c3a744`)

- Added cooperative `MeshCancellation` checked before cave culling and meshing, in-sector same-wave cardinal side priority, non-renewing 100 ms soft-preference `LoadsInFlight` ready-overtake, continuous pending-only 150 ms 1-wave look-ahead with a 2-slot reserve, shared `32/8` planner capacity transfer (`PrepareAdmissions` on both planners), late-diagonal positive-control fixture, and `clamp(ProcessorCount - 4, 1, 6)` worker / 6-schedule scaling (decision 171).
- **Owner live test:** `1,200` meshes dropped from `80.2 s` (`dev.10`) to **`23.8 s`** (`first 2.5 s`, `100 / 300 / 600` at `7.0 / 14.2 / 17.7 s`; owner: *"that is a lot, lot faster compared to before we started"*), exposing `loadQ` pegged at `16.5 MiB` behind 20 Hz tick installs (`285` time stops, p99 `17.5 ms`).

### 4. Phase 2A/2B: Classification cache & per-frame ready-load installs (`dev.14`, `ffcb3b8`)

- 4-AI designed and unanimously `[APPROVE]`d (decision 172, G494). Added `LodBlockClassificationCache` (hoisted delegate fields, zero per-hit allocations), `TintSlotOf` caching with single `TryTopSoilColor` evaluation, and per-frame `PumpReadyLoadInstalls` (`1 ms / 4 MiB / 8 items`, cold-item-only-first including fruit-tree variants, shared `3 ms` frame ceiling with 1..4-frame overrun skip debt, progress-only single-queue-head upload rule, visible paused-frame ownership preventing minimized-to-visible double-drain, separate `FillPumpCost`, and stand-in quarter-frame telemetry including whole-parent cover).
- **Owner live test:** `loadQ peak` dropped **-56%** (`16.5 → 7.2 MiB`), classification cache hit **`99.27%`** (`283,037` hits / `2,093` misses), game tick hitches dropped to **`0 / 0 / 0`** (`total p95 3.25 ms`, `0` tick installs). With installs unblocked, logs exposed the final large startup waste: `3,391` snapshots (`539.8 MiB`) built for `1,476` unique sections (**2.30×**) with `1,919` seam repairs while `ScheduleMeshJobs` hit `backlog` on `4,122 / 5,146` frames.

### 5. Seam-repair elimination via admission reads & cardinal side pre-load (`dev.15`, `b1ed07e`)

- 4-AI designed and unanimously `[APPROVE]`d on Round 1 (decision 172, G495). `RequestMesh` now starts exact-row non-resident async reads immediately at admission and queues L0–L3 keys into `sidePreloadSeeds`; `PumpSidePreloads` runs in `PrepareRenderFrame` after `PruneRenderDirty` and before `ScheduleMeshJobs` (decoupled from mesh worker backlogs, excluding synthetic ancestors, `RemoteOnly`, and out-of-range keys, bounded by `MaxSidePreloadsPerFrame = 16`, `MaxReadAheadQueuedRequests = 48`, `12 MiB / 48` ready results); `ScheduleMeshJobs` preserves dirty obligations in one trip via `RenderDirty.Restore(best)`; `RadialDemandPending` tracks mesh obligations only; added 4-bucket assumed-side attribution committed after snapshot-budget acceptance.
- **Owner live test (11,689 cached sections):**
  - Seam repairs **`1,919 → 174` (-90.9%)**, replacements **`1,713 → 176` (-89.7%)**, builds/unique section **`2.30× → 1.13×`** (`1,780 / 1,579`), GPU upload **`539.8 → 281.6 MiB` (-48%)**, stale discards **`0`**, cancelled **`198 → 25`**.
  - `first / 100 / 300 / 600 / 1,200` meshes **`2.4 / 5.4 / 9.0 / 14.4 / 18.0 s`** (**4.5× faster** than `dev.10`), `any 50%` **`2.5 s`**, `target 100%` **`19.5 s`** (`0` backlog), `0 / 0 / 0` game tick hitches, `1 / 0 / 0` render phase hitches during startup burst, `0` GC pauses `≥ 10 ms` in settled minute 2 (~235 FPS p50).

### 6. Step 5 / Phase 5A: Saturated A–B–A teleport cleanup (`dev.16`–`dev.17`, `59c52f3`, `5c02bac`)

- **Design & implementation (`dev.16`, decision 173, G496–G497):** 4-AI designed and unanimously `[APPROVE]`d in Round 2 (folding in Sol's Round-1 catches on `arenaUploadFailed`/live-repair exemptions and last-valid-anchor lookup plus Qwen4's repo-wide `LoadsInFlight.Remove` pin and saturated discard-cap fixtures). Added `LodTravelDemandPolicy` / `LodTravelDemandState` (`≥ 2,048`-block jump detection, `1.15×` transition margin + parent-gate preservation + `FarViewDistanceCap`), `LodWorld.RequiredLoads` promoted by `EnsureResident` with centralized `ReleaseInFlight` across all local/remote sites and monotonic `LodStorageThread` `RequestId` attempts, pre-palette `CancelLoaded` discard ahead of cold/byte gates (never touching `LoadFailed`; live-data-won checked before null-miss recording in `InstallLoaded`), cooperative travel mesh cancellation (`CancelObsoleteMeshJobsCore`), zero-GPU pre-upload travel rejection exempting `HasAnyMesh`, `opaqueWithheld`, and `arenaUploadFailed` (`IsTravelExemptObligation`), and `travel:` diagnostics.
- **Real-game `PlayerCamera` interpolation fix (`dev.17`, G498):** Owner live `/tp 0 300 0` → `/tp 0 300 -2100` testing on `dev.16` (12,429-section world) revealed `0` jump triggers. Decompiling `Vintagestory.Client.NoObf.PlayerCamera.OnBeforeRenderFrame3D` confirmed `CameraPos` linearly interpolates between `prevPos` and `curPos` across 3–4 rendered frames per 60 Hz physics tick (~525–700 blocks/frame at 175–235 FPS), whereas `Entity.Pos` jumps all 2,100 blocks instantaneously in `SystemNetworkProcess`. Switched `CheckLargeJump` to read `playerEntity.Pos.X / .Z` and added a consecutive teleport-step (`≥ 64` blocks/frame) burst accumulator in `LodTravelDemandState` that clears immediately on any normal `< 64`-block frame.
- **Owner live test (`dev.17`, 12,429-section world, four 2,100-block A → B → A → B → A `/tp` jumps):** All `4/4` jumps detected immediately on the jump frame (`cancelled 18` in-flight mesh jobs + `1` pre-upload reject on the saturated first jump, cutting `1,200` meshes `21.2 → 19.3 s`, `first / 100 / 300 / 600` at `2.3 / 5.3 / 8.8 / 13.9 s`, `0` queued storage reads on all 4 jumps, `0/0/0` game tick hitches, `0` errors, `0` backlog at settle).

---

## Delivered

- `0.5.5-dev.9` (`8ef2388`): Step 0 loading correctness fixes (publication-time seam recheck, terminal faulted mesh jobs + bounded retries, adoption-gated load repairs).
- `0.5.5-dev.10` (`177c58f`): Step 1 baseline loading telemetry, `LoadingDifferentialChecks`, and `MeshField` CLI (`dev.10` live baseline `80.2 s` to `1,200` meshes).
- `0.5.5-dev.11` (`024bdfd`): Step 2 worker-feeding budgets, `64 MiB` retained watermark, zero-GPU upload discard drain, and bounded storage read-ahead.
- `0.5.5-dev.12` (`c5a1121`): Step 3 zero-diff Phase 1 cave-cull & side-mesher shortcuts (`3.78×` L0 / `5.58×` L1) + Frame-1 `(0,0,0)` `CameraPos` sync guard.
- `0.5.5-dev.13` (`0c3a744`): Step 4 cooperative cancellation, cardinal side priority, ready overtake, 150 ms wave look-ahead, shared `32/8` planner capacity transfer, and 6-worker scaling (`1,200` meshes `23.8 s`).
- `0.5.5-dev.14` (`ffcb3b8`): Phase 2A/2B `LodBlockClassificationCache` (`99.27%` hit rate), `TintSlotOf` caching, and per-frame `PumpReadyLoadInstalls` under a shared 3 ms ceiling (`loadQ peak 16.5 → 7.2 MiB`, `0/0/0` tick hitches).
- `0.5.5-dev.15` (`b1ed07e`): Admission-time async self-reads, single-trip `Restore(best)`, and decoupled bounded local cardinal side RAM pre-loading (seam repairs `-90.9%` to `174`, builds/section `1.13×`, `1,200` meshes **`18.0 s`**, `target 100%` **`19.5 s`**).
- `0.5.5-dev.16` (`59c52f3`): Phase 5A saturated A–B–A teleport cleanup (`LodTravelDemandPolicy`, `RequiredLoads`, `ReleaseInFlight`, `RequestId`, `CancelLoaded`, travel mesh cancellation/rejection with live-repair exemptions).
- **`0.5.5-dev.17` (`5c02bac`):** Uninterpolated `Entity.Pos` teleport detection + consecutive `≥ 64`-block jump-burst guard. Verified on `1.22.0` (`111,011` assertions, `0` failures) and `1.22.7` (`0` warnings, `0` errors, `111,011` assertions, `0` failures), packaged (`dist/dodenslandscapes_0.5.5-dev.17.zip`, `98` entries, `1,393,376` bytes, `0` `.pdb`s, SHA-256 `84160CA6C03B5A8F4B852A4E58C1852BA8FF689A745A10B179AF58D5DB4EF3F5`), copy-installed in both local Mods profiles, and owner-verified live across four 2,100-block A–B–A–B–A teleports (`4/4` detected, `18` cancelled + `1` rejected, `0/0/0` tick hitches, `0` errors).

## Decisions

- **Decision 168 (Publication-time seam recheck, terminal faulted mesh outcomes & adoption-gated load repairs):** Re-check `AssumedCoveredSides` against RAM on publication, emit terminal `MeshResult.Failed` with job-ID release and `InputRevision`-scoped retry caps, and gate load-repair side effects on `bool InstallLoaded`.
- **Decision 169 (Decoupled worker-feeding budgets, retained watermark, zero-GPU upload discard drain & bounded read-ahead):** Split per-frame snapshot copy bytes from a `64 MiB` total retained-bytes cap, drain stale/cancelled/failed/epoch-mismatched mesh results under a separate zero-GPU allowance, and cap `LodStorageThread` read-ahead at `8/pass` and `16 MiB / 64` items with wake-on-consume.
- **Decision 170 (Zero-diff mesher CPU shortcuts behind an offline differential harness):** Gate cave-cull and side-mesher optimizations on bit-exact `LoadingDifferentialChecks` (cave fill mask + final mesh SHA-256 digests), and gate join coverage freezes on `LodLoadingTelemetry.IsUsableCamera`.
- **Decision 171 (Cooperative mesh cancellation, side priority, ready overtake, wave look-ahead, shared capacity & 6-worker scaling):** Check `MeshCancellation` before cave culling/meshing, prioritize in-sector cardinal sides, allow 100 ms soft ready-overtake and 150 ms 1-wave look-ahead with a 2-slot reserve, transfer idle slots/starts across foundation/outward planners within `32/8`, and scale to `clamp(ProcessorCount - 4, 1, 6)` workers.
- **Decision 172 (Per-frame ready-load install pump with classification caching & decoupled cardinal side RAM pre-loading):** Pump ready loads on rendered frames (`1 ms / 4 MiB / 8 items`, cold-item-only-first, shared `3 ms` ceiling with overrun skip debt) backed by `LodBlockClassificationCache`, start exact-row self-reads at admission, keep dirty obligations in one trip via `Restore(best)`, decouple side-only `LoadsInFlight` from `RadialDemandPending`, and pre-load eligible local cardinal sides into RAM before `ScheduleMeshJobs`.
- **Decision 173 (Phase 5A teleport cleanup via uninterpolated `Entity.Pos`, `RequiredLoads`, local `RequestId`, and travel-exempt live repairs):** Detect `≥ 2,048`-block jumps from `Entity.Pos` + consecutive `≥ 64`-block bursts, protect non-renderer loads with `RequiredLoads ⊆ LoadsInFlight` (`ReleaseInFlight` centralized repo-wide) and monotonic `RequestId` attempts, discard pre-jump speculative decoded loads before palette resolution via `CancelLoaded` (never poisoning `LoadFailed`), and exempt live-mesh repairs, `opaqueWithheld`, and `arenaUploadFailed` retries from travel cancellation/rejection.

## Traps

- **Missing-side races, faulted mesh jobs, and discarded-load repair side effects** (G492).
- **Unsynced Frame-1 `(0,0,0)` `CameraPos` freezing join coverage telemetry** (G493).
- **20 Hz tick load installation and repeated uncached block classification stalling `loadQ`** (G494).
- **Coupling disk reads to mesh worker backlog and unpreloaded cardinal sides causing `2.30×` seam-repair churn** (G495).
- **Direct `LoadsInFlight.Remove` calls leaking `RequiredLoads` and late local nulls clobbering remote reroutes** (G496).
- **Travel-cancelling live repairs or `arenaUploadFailed` retries stranding stale/missing sections on A–B–A return** (G497).
- **Vintage Story's `PlayerCamera` sub-tick interpolation splitting `/tp` across 3–4 rendered frames** (G498).

## Flagged and unverified

- **Ordinary join target (`5–10 s`) vs measured (`18.0–19.5 s`):** Seam waste is down to `1.13×`, and early `0→600` meshes ran ~3× slower than `600→1,579` alongside `295–375` cold-item single-admit frames (`FrameLoadInstallColdYields`). Cold classification pre-warming (or separately approved Piece D / Phase 5B / Phase 6 work) remains optional future work.
- **Storage-side unread FIFO skip:** Deliberately deferred; live `dev.17` telemetry recorded `0` queued storage reads across all four 2,100-block teleports, confirming unread FIFO skipping is currently unneeded.
- **Low-priority P3 polish:** Separating travel-discard time from `FrameLoadInstallCost` on jump frames if jump-frame install p95 ever matters.
