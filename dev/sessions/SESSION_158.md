# Session 158 — Direct savegame import (Phases 1–4), pause-time import, warm-cache reload budgets, and zero-copy save snapshots (`0.5.5-dev.1`–`dev.8`)

**Date:** `2026-12-14`
**Branch/commit:** `main` / `765a52e` (`0.5.5-dev.8`; also records plan `7d1c2b1`, Phases 1–3b `fe9422d`–`5a44773`, `dev.1` `0e6f79d`, `dev.2` `544c348`, `dev.3` `185606f`, `dev.4` `ba1f315`, `dev.5` `1831f13`, `dev.6` `8b675b6`, `dev.7` `7801797`)
**Mod version:** `0.5.5-dev.8`
**Assist protocol / blob / schema:** `1 / 5 / 6` (unchanged). Server config `ModConfig/dodenslandscapes-server.json` gains `DirectSavegameImport` (default `"enabled"`), `DirectImportFrontier` (default `false`), `DirectImportColumnsPerSecond` (default `64`, clamped `1..512`), and `ServerResidentSectionMiB` (default `128`).

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

On large explored worlds (`50,000+` existing columns), the startup savegame sweep previously had to ask Vintage Story's server chunk thread to load every uncached column one by one (`SweepColumnsPerSecond = 16`, often held to `< 1/s` behind normal chunk traffic). We reviewed [PLAN_DIRECT_SAVEGAME_IMPORT.md](../plans/PLAN_DIRECT_SAVEGAME_IMPORT.md) in a 3-AI design pass (Antigravity, Claude Opus 5.5, ChatGPT Sol 6.2), resolved the open policy questions with the owner (Option A eventual client convergence when live edits race a freshly imported row, and preferring lower performance impact where nothing substantial is lost), and built, benchmarked, and live-tested the entire direct savegame import pipeline from Phase 1 through Phase 4 plus two post-Phase-4 live-profiling optimizations (`dev.7` and `dev.8`).

## Work narrative

### 1. Phases 1–3b: isolated direct savegame import (`7d1c2b1`–`0e6f79d`, `dev.1`–`dev.3`)

- **Phase 1 (`fe9422d`):** Fixed sweep eligibility accounting, accurate completion ETA (`LodImportProgress`), and sweep lifecycle so returning worlds with mostly matched fingerprints no longer show hours-long estimates.
- **Phase 2 (`cd35daa`):** Built the isolated read-only SQLite reader (`LodSavegameImportReader`), protobuf chunk/mapchunk decoder (`LodSavegameColumnDecoder`), and shared block-source abstraction (`LodColumnBlockSource`) with bit-for-bit capture parity against live engine capture (`DirectImportChecks`, `SavegameImportDecoderChecks`).
- **Phase 3 (`6c6af17`) & Phase 3b (`5a44773`):** Integrated private capture into `LodPipeline` and `LodSavegameSweep`:
  - `LodDirectImport` and `LodDirectImportWorker` schedule nearest-player columns grouped into 2×2 level-0 section batches off the server chunk thread.
  - `LodLiveColumnOwnership` tracks live-owned, dirty, or recently touched columns so live gameplay always vetoes or supersedes dormant direct imports.
  - `LodColumnClaim` carries column fingerprints on `LodSaveSnapshot` and commits them atomically in the same SQLite transaction as the level-0 section row (`LodStore`, `LodStorageThread`), preventing orphaned claims on crash or coalesced rewrites.
  - Added bounded server residency (`ServerResidentSectionMiB = 128`) so clean durable sections evict cleanly while active, dirty, top-level, or claim-holding sections stay pinned and reload asynchronously on late quadrant merges or parent mip updates.
  - Added switchable read-only frontier recovery (`DirectImportFrontier`) and audit recapture support (Phase 3b).
- **Test builds `dev.1`–`dev.3` (`0e6f79d`, `544c348`, `185606f`):** Enabled direct import by default for live testing (`dev.2`), then fixed three live-discovered stalls in `dev.3` (G486): unblocked the direct-import fallback queue, cleared a live head-of-line stall when an admitted column became live-owned, and relaxed an overly tight storage-backlog gate.

### 2. Hidden terrain capture & pause-time direct import (`dev.4`, `ba1f315`)

- **Fixed `RainHeight == 0` capture & mid-scan chunk disposal (G487):** Columns with `RainHeight == 0` (covered or non-standard height maps) are now captured cleanly, and `LiveChunkColumnSource` guards against mid-scan chunk disposal when chunks unload concurrently.
- **Pause-time direct import integrated with "Load Terrain while Paused" (decision 165, G489):** Added `PausedDirectImportPump` and `LodSingleplayerPauseBridge` so when the owner pauses singleplayer with "Load Terrain while Paused" enabled, direct savegame import continues reading and committing explored terrain without touching worldgen or the engine chunk loader. Any deferred worldgen leases are drained safely at the top of `LodServerCaptureSystem.TickPipeline()` on unpause rather than from the pause pump.
- **Burst allowance & telemetry:** Raised `LodTickAllowance` burst window to `150 ms` and added `UnfinishedPass` counters to direct-import telemetry.
- **Owner live test (BodanBoys):** Paused import ran `2,103` steps (`+2,210` columns committed in `102 s` while paused), saved and quit cleanly while paused at ~50%, `0` errors.

### 3. Index-time `CurrentIncompletePass == Done` gate (`dev.5`, `1831f13`)

- **Root cause (G488):** Even after Phase 3, `1,131` interior columns in BodanBoys had `CurrentIncompletePass < Done (6)`. Because they passed the 9×9 existence check, the importer read them, saw an incomplete pass, and sent them to `fallbackQueue` (the engine loader), stalling progress meters at 92% with hours-long ETAs and triggering unnecessary worldgen/chunk loads.
- **Fix (decision 164):** `LodSavegameColumnDecoder.TryReadMapChunkPass` parses each mapchunk's pass during `LodSavegameScan.ReadExistence` (`2.5 s` in C# across `64,647` mapchunks / `1,096.6 MiB`), populating `LodColumnMap Finished` while keeping all rows in `Exists` so the 9×9 safety check remains exact. Unfinished columns now resolve to terminal `EnumDirectImportOutcome.Unfinished` (never entering `fallbackQueue`). Also added early-pause index handoff and a detailed `Shutdown sweep status:` summary line.
- **Owner live test (BodanBoys):** All `52,204` finished columns completed cleanly to **100%** with `0` engine worldgen fallback loads (`held 0 ticks for engine terrain demand`), `0` errors, and a clean transition into snow refresh and background audit (`13.6 s` startup scan vs `7.4 s` before).

### 4. Phase 4 server tick budgets & proportional paused boost (`dev.6`, `8b675b6`)

- **Bottleneck (G490):** Stage microbenchmarks on BodanBoys (`ChunksY = 12`, 384 blocks tall) showed private read/decode/capture at `~1.61–1.74 ms/col` (`~575–620 cols/s`) and `LodStore.SerializeV5` at `1,860 sections/s`, yet end-to-end throughput capped at `~19 cols/s` because `LodDrainBudget` defaulted to `512 KiB / 2 ms` per tick — and an average BodanBoys section is `~357–394 KiB`, permitting only **1 section/tick** in `PumpPersistenceCheckpoint` and `ApplyReady`.
- **Fix (decision 166):**
  - Added context-aware `LodPipelineTickBudgets`: `ClientDefault` unchanged (`512 KiB / 2 ms`), `ServerLiveSingleplayer` (`2 MiB / 2 ms`), `ServerLiveDedicated` (`6 MiB / 2 ms`), and `ServerPaused` (`8 MiB / 4 ms`).
  - Raised worker `MaxInFlight` to `12` at `ChunksY = 12` and added an elapsed-time guard to `ApplyReady`.
  - Set `DirectImportColumnsPerSecond` default to `64` (clamped `1..512`), with a proportional singleplayer paused rate boost (`PausedRateFor`: `4×` live up to `256/s`, clamping leftover tokens immediately back to live burst cap on resume).
- **Offline BodanBoys rate-ladder benchmark (2,000 real columns, read-only save into temp scratch DB):**
  - `Live-SP 64/s`: `62.6 durable cols/s` (`13.8 min` projected for 52k cols), `Alloc 72.7 MB/s`.
  - `Live-SP 128/s`: `113.2 durable cols/s` (`7.7 min` projected), `Alloc 104.9 MB/s`.
  - `Paused-SP 256/s`: `179.6 durable cols/s` (`4.8 min` projected), `Alloc 190.2 MB/s`.

### 5. Warm-cache reload tick budgets (`dev.7`, `7801797`)

- **Discovery (G490):** Owner live testing `dev.6` on `awesome kingdom story.vcdbs` (which already had `5,296` cached sections on disk with `0` fingerprints) capped at `20.00 saves/s` (`~32 cols/s`) even at `DirectImportColumnsPerSecond = 256`. `LodPipeline.InstallLoadedSections` was still hardcoded to `LodDrainBudget.DefaultMaxBytes` (`512 KiB`), allowing only `1` reloaded section per tick before late-quadrant merges could proceed.
- **Fix (decision 166):** Added `LoadInstallMaxBytes` and `LoadInstallMaxMs` to `LodPipelineTickBudgets` and wired `LodPipeline.InstallLoadedSections(budgets)`, covered by `WarmCacheReloadBudget` in `DirectImportChecks`.
- **Owner live test (`awesome kingdom story.vcdbs`, `256/s` live):** **Tripled** real in-game warm-cache speed (`97.5 durable cols/s` live, `62.79 saves/s` vs `20.00` in `dev.6`), completing all `8,547` remaining columns to **100%** in `2 min 20 s` with `0` errors. The `.dlhitch` report pinpointed the next bottleneck: `server main thread UInt64[]` Large Object Heap churn at `74–96 MB/s` (`11–14` Gen2 GCs/min, `623 ms` paused in peak minute).

### 6. Zero-copy immutable `Runs`/`ColumnStart` in `LodSaveSnapshot` (`dev.8`, `765a52e`)

- **3-AI design audit & implementation (decision 167, G491):** Both Claude Opus 5.5 and ChatGPT Sol 6.2 audited every write to `Runs` and `ColumnStart` across `VintageHorizons/src/` and confirmed `LodMip.CreateJob` and `SectionSnapshot.From` already shared those arrays without copying; only `LodSection.SetColumn` (zero production callers) mutated `Runs` in place on equal-length replacements.
  - Sol implemented the change: `LodSection.ColumnRuns(int)` now returns `ReadOnlySpan<ulong>`, `LodSection.SetColumn` is strictly copy-on-write (always allocating a new `Runs` array and, on length change, a new `ColumnStart` array), and `LodSaveSnapshot.Of` shares `section.Runs` and `section.ColumnStart` directly (keeping `Captured` and snow bitmasks cloned and `EstimatedBytes` unchanged for conservative backpressure). Also closed the latent equal-length `SetColumn` race against `LodMip` and mesh snapshots.
  - Added `FrozenTerrainArrays` and `InFlightTerrainSnapshot` (concurrent storage-thread freeze test) in `DirectImportChecks` and updated `EditsPreservePublishedRuns` in `SectionPropertyChecks`.
  - Opus 5.5 code review: **`[APPROVE]`** with 0 P0/P1/P2 findings.
- **Offline BodanBoys benchmark (`dev.6` → `dev.8`, 2,000 columns):**
  - `Live-SP 64/s`: total process alloc `72.7 → 55.8 MB/s` (**-23.2%**, `-16.9 MB/s`), `62.8 durable/s`, `Tick max 3.29 ms`.
  - `Live-SP 128/s`: `104.9 → 86.8 MB/s` (**-17.3%**, `-18.1 MB/s`), `115.3 durable/s`, `Tick max 4.32 ms`.
  - `Live-SP 256/s`: `115.1 → 94.9 MB/s` (**-17.5%**, `-20.2 MB/s`), `136.7 durable/s`.
  - `Paused-SP 256/s`: `190.2 → 151.6 MB/s` (**-20.3%**, `-38.6 MB/s`), `182.0 durable/s`.
- **Owner live test (`terra prety watersheds.vcdbs`, 448 blocks tall / `ChunksY = 14`, modded, `256/s` live):**
  - Imported all `11,470` eligible columns to **100%** in **`2 min 37 s`** (`~73.1 durable cols/s`, `0.24 / 0.14 / 1.57 ms` read/decode/capture, `459.4 MiB` read, `342` paused import steps, `0` shadowed, `0` engine fallback loads, `0` deferred, `0` failed, `0` errors).
  - Server main-thread `UInt64[]` LOH dropped **~45–55%** (`74–96 MB/s` on `dev.7` → **`36.6–58.0 MB/s`** on `dev.8`), Gen2 GCs dropped from `11–14/min` to **`7–10/min`** (`363–605 ms` paused), and slowest-1% frame times dropped to **`7.3 ms`** during active 256/s import. Owner: *"Fantastic. Feels much smoother."*

---

## Delivered

- `0.5.5-dev.1`–`dev.3` (`0e6f79d`, `544c348`, `185606f`): direct savegame import Phases 1–3b enabled by default with live head-of-line, fallback-queue, and storage-backlog fixes.
- `0.5.5-dev.4` (`ba1f315`): `RainHeight == 0` capture & disposal guard, pause-time direct import integrated with "Load Terrain while Paused", `150 ms` burst allowance, and `UnfinishedPass` telemetry. Owner-played on BodanBoys.
- `0.5.5-dev.5` (`1831f13`): index-time `CurrentIncompletePass == Done` gate, terminal `Unfinished` outcome, early-pause index handoff, and shutdown sweep status log. Owner-played to 100% (`52,204` columns, `0` errors) on BodanBoys.
- `0.5.5-dev.6` (`8b675b6`): Phase 4 context-aware server tick budgets (`LodPipelineTickBudgets`), `MaxInFlight = 12`, `DirectImportColumnsPerSecond` default `64` (`1..512`), and proportional singleplayer paused rate boost (`4×` live up to `256/s`). Benchmarked offline and owner-played.
- `0.5.5-dev.7` (`7801797`): wired `LoadInstallMaxBytes`/`LoadInstallMaxMs` into `LodPipeline.InstallLoadedSections(budgets)` for warm-cache reloads. Owner-played to 100% (`97.5 durable cols/s`, `2m 20s`, `0` errors) on `awesome kingdom story.vcdbs`.
- **`0.5.5-dev.8` (`765a52e`):** zero-copy immutable `Runs`/`ColumnStart` in `LodSaveSnapshot.Of` and copy-on-write `LodSection.SetColumn`. Verified on `1.22.0` (`108,149` assertions, `0` failures) and `1.22.7` (`0` warnings, `0` errors, `108,149` assertions, `0` failures), packaged (`dist/dodenslandscapes_0.5.5-dev.8.zip`, `98` entries, `1,347,547` bytes, `0` `.pdb`s, SHA-256 `16c207fc3e9c1e25a3b396bc44545503debcb97cd4b29804485fc57f3c0e6197`), copy-installed in both local Mods profiles, benchmarked offline, and owner-played to 100% (`11,470` columns, `2m 37s`, `7.3 ms` 1% lows, `0` errors; *"Fantastic. Feels much smoother."*).

## Decisions

- **Decision 163 (Read-only direct savegame import, Phases 1–3b):** Read finished, dormant terrain directly from the savegame SQLite file on a private background worker with atomic level-0 section+claim transactions, live-ownership veto, bounded server residency (`ServerResidentSectionMiB = 128`), and Option A eventual client convergence on live edits.
- **Decision 164 (Index-time `CurrentIncompletePass == Done` gate):** Parse each mapchunk's pass during startup existence indexing (`LodSavegameScan.ReadExistence`), keeping all existing columns in `Exists` for 9×9 safety while routing unfinished columns to terminal `Unfinished` rather than the engine worldgen fallback queue.
- **Decision 165 (Pause-time direct import):** Integrate paused direct import into the existing "Load Terrain while Paused" setting in singleplayer via `PausedDirectImportPump` and `LodSingleplayerPauseBridge`, deferring any worldgen lease releases until `TickPipeline()` runs on unpause.
- **Decision 166 (Context-aware server tick budgets & proportional paused rate boost):** Split `LodPipelineTickBudgets` into `ClientDefault` (`512 KiB / 2 ms`), `ServerLiveSingleplayer` (`2 MiB / 2 ms`), `ServerLiveDedicated` (`6 MiB / 2 ms`), and `ServerPaused` (`8 MiB / 4 ms`) across persistence checkpoints, ready-group application, and `InstallLoadedSections`; default `DirectImportColumnsPerSecond = 64` (clamp `1..512`) with a `4×` paused singleplayer boost up to `256/s` that clamps immediately on resume.
- **Decision 167 (Copy-on-write immutable `Runs`/`ColumnStart`):** Never mutate `LodSection.Runs` or `ColumnStart` after publication (`ColumnRuns` returns `ReadOnlySpan<ulong>`, `SetColumn` replaces arrays wholesale), allowing `LodSaveSnapshot`, `LodMip`, and `SectionSnapshot` to share terrain arrays zero-copy while keeping `EstimatedBytes` conservative for backpressure.

## Traps

- **Direct-import head-of-line stall and storage-backlog gate starvation** (G486).
- **`RainHeight == 0` columns and `LiveChunkColumnSource` mid-scan chunk disposal** (G487).
- **Unfinished worldgen columns (`CurrentIncompletePass < Done`) stalling the sweep via engine fallback loads** (G488).
- **Releasing worldgen leases from the pause-time pump instead of `TickPipeline()`** (G489).
- **Client-sized `512 KiB` drain caps bottlenecking server persistence, ready-group apply, and warm-cache reload installs to 1 section/tick** (G490).
- **Cloning `LodSection.Runs` in `LodSaveSnapshot.Of` driving `74–96 MB/s` server main-thread LOH churn and Gen2 GC hitches** (G491).

## Flagged and unverified

- **Dedicated-server multiplayer soak:** `ServerLiveDedicated` (`6 MiB / 2 ms`) and concurrent remote-client assist delivery (`8 sections/s` per player) during a full direct import have been harness-tested and offline-benchmarked, not yet soaked on a live dedicated server with remote clients.
- **Cold-cache spinning-HDD check:** All live and offline benchmarks ran on SSD storage; seek behavior of Y-major chunk lookups on a cold spinning HDD is unmeasured.
- **Owner's local server config:** `ModConfig/dodenslandscapes-server.json` still has `"DirectImportColumnsPerSecond": 256` from live stress testing (fresh installs default to `64` with `4×` paused boost to `256/s`).
- **Low-priority P3 follow-ups from Opus `dev.8` review:** `SectionSnapshot.ColumnRuns` (`LodWorker.cs:123`) can be tightened from `Span<ulong>` to `ReadOnlySpan<ulong>` (zero write callers today), and a two-line `SectionSnapshot` immutability assertion can be added beside `MipJob` in `FrozenTerrainArrays`.
