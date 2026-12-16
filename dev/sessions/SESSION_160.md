# Session 160 — Faster cached warm joins Checkpoints A–D (`0.5.5-dev.18`–`dev.22`)

**Date:** `2026-12-15` to `2026-12-16`
**Branch/commit:** `main` / `af6da24` (`0.5.5-dev.22`; also records `dev.18` `8e73e08`, `dev.19` `01bf6b0`, `dev.20` `cd30a32`, `dev.21` `27f2661`)
**Mod version:** `0.5.5-dev.22`
**Assist protocol / blob / schema:** `1 / 5 / 6` (unchanged). No saved-setting changes. Optional benchmark/diagnostic environment variables: `VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1` (default OFF) and `VINTAGEHORIZONS_MESH_WORKERS` (client-only override).

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Session 159 (`0.5.5-dev.9`–`dev.17`) cut ordinary warm cached joins on the owner's reference world (RX 9070 XT, 16 logical CPUs, 32,768-block reach) from `80.2 s` to `18.0 s` (`1,200` meshes) and `19.5 s` (`target 100%`). To close the remaining gap toward a **`5–10 s`** warm join without hitches, holes, or visual regressions, we reviewed [PLAN_FASTER_CACHED_JOINS.md](../plans/PLAN_FASTER_CACHED_JOINS.md) alongside our prior cold-install pre-warm and Piece D notes with Claude Opus 5.5, ChatGPT Sol 6.2, and local Qwen4, executing Checkpoints A through D (`dev.18`–`dev.22`) with live owner runs after every checkpoint.

## Work narrative

### 1. Checkpoint A — Measurement control (`0.5.5-dev.18`, `8e73e08`)

- Added 250 ms `LodJoinTimeline` (`join-timeline:` / `join-split:` in `VintageHorizons/src/LodJoinTimeline.cs`, raising C# file count to `225`): 128-slot per-worker phase-span rings + bounded 64-retry seqlock reads separating mesh vs cave worker time, race-free `WorkerEpochCounters`, cold vs warm install timing, split pending-job vs retained-byte schedule stops, and submission-based `FirstDrawMs`.
- Added benchmark-gated 32,768-block full-range coverage (`VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1`, default OFF to preserve `dev.17`'s lightweight footprint, reusing scratch buffers when ON) and a fresh-process zero-warmup `MeshField` startup probe (`--pose/--range/--thresholds/--workers/--startup-sim/--copy-cache`, key-sorted SHA-256 parity digest, selected-key-only neighbor isolation).
- **4-AI review & build:** Unanimous `[APPROVE]`. `111,214` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`.
- **Live run (`Archive\2026-12-15_22_20_50`, 12,561 cached sections):** `first / 100 / 300 / 600` meshes `2.5 / 5.5 / 8.8 / 13.4 s`, last eligible any `17.8 s`, target `18.5 s`, schedule stops `47 / 1,401`, `185` seam repairs, `0/0/0` tick hitches, `0` errors. Immediately caught target coverage stuck at `2,896 / 81,424` (`3.5%`) due to a pre-existing infinite `L4` empty-mesh spin loop.

### 2. Checkpoint B — 26-site `AggressiveOptimization` (`0.5.5-dev.19`, `01bf6b0`)

- Annotated all 26 exact hot mesher and cave-cull methods from §3.2 (`4` in `LodCaveCull.cs` including local functions `ScanLine`/`Sweep`/`SweepThroughWindow` and `RebuildColumn`; `18` in `LodMesher.cs` promoting both `faces.Sort` lambdas to named `static` comparers `CompareHorizontalFaces`/`CompareVerticalFaces`; `2` in `LodPackedCluster.cs`; `2` in `LodPackedQuadFormat.cs`) with `[MethodImpl(MethodImplOptions.AggressiveOptimization)]`.
- Added whole-assembly IL metadata pin `AggressiveOptimizationSitesPinned` asserting the exact 26-method set while verifying occupancy/daylight/other methods remain unflagged, plus bit-for-bit golden parity (`LoadingDifferentialChecks`, `242 ok`).
- **4-AI review & build:** Unanimous `[APPROVE]`. `111,288` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`.
- **Live run:** `first / 100 / 300 / 600` meshes **`2.4 / 4.5 / 6.8 / 8.6 s`** (**-4.8 s / -36% at 600** vs `dev.18`), last eligible any `6.5 s` (**-11.3 s / -63%**), target `11.5 s` (`+10.5 s` after control), backlog stops `1,401 → 164` (-88%), smoother frame pacing (`over-baseline p95/p99/max` `1.50/5.25/72.2 ms`), `0/0/0` tick hitches, `4 ms` settled GC, `0` errors. Exposed two blockers clearly:
  1. Infinite `L4` empty-mesh spin loop (`45` L4 builds/250 ms forever, `4,676` uploads vs `1,536` non-empty publishes, `762,696` coarse stand-ins with nothing pending — directly explaining owner-observed coarse outer blocks).
  2. `398` cold-install single-item yields throttling neighbor arrival and pushing seam repairs `185 → 497`.

### 3. Checkpoint C1 — Terminal empty publications & budgeted cold installs (`0.5.5-dev.20`, `cd30a32`)

- Added renderer-owned `publishedEmpty` (`Dictionary<long, (long InputRevision, long TextureModeRevision)>`) recorded in `PublishLegacy` before `RecordPublishedSeamGuesses`, included in `RadialDemandTerminal` (unblocking `minimumWave` to Wave 6 and stopping the 170×/s `L4` loop) and `RemeshAll()` (preserving settings toggles like Plant Detail), cleared on non-empty publish/eviction/reset, and logging the first 5 empty keys per world; kept draw/coverage stand-in gates untouched (deferring draw-through per Opus & Sol review to avoid holes, G501).
- Removed the binary 1-cold-item hard yield in `LodPipeline.PumpReadyLoadInstalls` so cheap cold installs batch inside existing frame ms/byte/item budgets with overrun skip debt.
- **4-AI review & build:** Unanimous `[APPROVE]`. `111,329` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`.
- **Live run (`Archive\2026-12-16_00_23_48`):** Infinite `L4` loop **100% gone** (`0/s`), join settled cleanly for the first time (`1,620` meshes, target `80,912 / 81,424` = **99.4%**, selected `L1/L2/L3/L4/L5/L6` = `48/48/30/10/1/0`, coarse stand-ins `-60%` to `307,785`), `first / 100 / 300 / 600 / 1,200` meshes `2.5 / 4.8 / 6.2 / 8.0 / 11.4 s`, full target **`13.7 s` (`+12.8 s` after control)** (-5.8 s vs `dev.15`), `464` seam repairs, `0/0/0` tick hitches, `7 ms` settled GC, `0` errors. Empty-mesh logger confirmed all 5 empty sections were sparse outer-edge `L4`/`L3` fringes (`12–368 / 4,096` captured columns).

### 4. Checkpoint C2 — 8 mesh workers on `≥ 16`-thread clients (`0.5.5-dev.21`, `27f2661`)

- Extracted pure `LodWorker.ResolveMeshWorkerCount(processorCount, isClient, overrideCount)` (`clamp(n - 4, 1, 6)` for `< 16` CPUs or servers; `8` on `≥ 16`-thread clients; optional client-only `VINTAGEHORIZONS_MESH_WORKERS`), logged `[Landscapes] Mesh workers: {0}`, pinned `MaxPendingMeshJobsFor` at `24`, extracted `CanUseSoftMeshFallback`, and added 8-worker saturated cancellation & pending-work `Dispose` tests (`LoadingCorrectnessChecks`, `2,794 ok`).
- **4-AI review & build:** Unanimous `[APPROVE]`. `111,548` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`.
- **Live run:** `Mesh workers: 8`, `1,620` meshes settled (`L5:0 / L6:0` on screen; owner: *"Yes, visuals looked good."*), `100 / 300 / 600 / 1,200` meshes `4.5 / 6.2 / 7.9 / 11.1 s`, full target **`13.0 s` (`+12.1 s` after control)**, stand-ins `275,711` (-64%), `0` errors. Timeline isolated four remaining drags: eager `CanUseSoftMeshFallback` seam churn (`699` repairs, `579` duplicate replacements), single-threaded `LodStorageThread` saturation (`5,113 ms`, `loadQ req = 46`), `152` overrun skips + one `70 ms` catch-up game tick hitch, and `389` upload count stops at 4/frame.

### 5. Checkpoint D — 2-worker parallel storage decode, debt waiver, tightened seam hold, catch-up tick guard & 6 uploads/frame (`0.5.5-dev.22`, `af6da24`)

- Split `LodStore.ReadSectionBlob` (serialized SQLite `SELECT` returning `openGeneration` + `rowid` via shared `EnsureLoadOneCommand()`) from stateless `DecodeSectionBlob` and generation+rowid+byte-guarded `DeleteCorruptSectionIfCurrent`.
- Added 2 below-normal decode threads in `LodStorageThread.UseParallelStoreDecode()` with estimated decoded-byte reservations against the 16 MiB watermark, save-first shutdown before bounded decoder join (preserving `FruitSeasonViewChecks`'s `// Shutting down: never drop queued work` anchor), `DecodeLoop` exception guard, and `storage-split:` logging (`ReusedStorageChecks`, `52 ok`).
- Replaced the one-shot tick skip flag with a one-shot latch + `250 ms` `Volatile` window (`TickAllowanceChecks`, `18 ok`); waived install overrun skip debt in `LodDrainBudget.TryConsumeInstallTurn` when zero downstream mesh/upload work exists; tightened `CanUseSoftMeshFallback` to require `activeOrQueuedMeshes == 0 && pendingLoadResults == 0 && loadsInFlight == 0` with `SideWaitMaxMilliseconds = 250`; bumped `MeshUploadsPerFrame` `4 → 6` inside the existing 2 ms / 4 MiB / 3 ms ceilings.
- **4-AI review & build:** Unanimous `[APPROVE]`. `111,658` assertions, `0` failures, `0` Release warnings on `1.22.0` and `1.22.7`.
- **Live run (`Logs/client-debug.log`, 12,567 cached sections):** `first / 100 / 300 / 600 / 1,200` meshes **`2.6 / 4.7 / 6.0 / 7.6 / 10.6 s`**, `any 100%` **`6.7 s` (`+5.6 s`)**, full target `95% / 100%` **`12.4 s` (`+11.3 s` after control)** (**-7.1 s / -36% vs `dev.15`**), seam repairs `699 → 235` (-66% vs `dev.21`), duplicate replacements `579 → 207` (-64%), worker CPU `69.1 → 58.3 s` (-16%), overrun skips `152 → 72` (-53%), upload count stops `389 → 84` (-78%, max queue 10), stand-ins `244,446` (-68% vs `dev.19`), game tick hitches **`0/0/0` (max `19.7 ms`)**, render hitches `2/0/0`, settled GC `0–3 ms`, `0` errors.
- **Next-step diagnostic discoveries (`storage-split:` & `join-split:`):**
  - `storage-split:`: `sql 1,631 reads / 144.1 ms` (`0.088 ms`/section) vs **`decode 1,631 rows / 5,188.3 ms` (`3.18 ms`/section = 97.3% pure CPU decode, un-annotated and likely running at .NET 10 Tier-0)**.
  - `join-split:`: **`idle-with-installs-queued = 18.6` worker-s (`2.32 s` wall)** behind `424` 1-ms frame-install time stops while schedule/upload leave unused headroom inside the 3 ms shared ceiling.
  - Wave-barrier straggler pause at `t = 3.77..4.30 s` (~`0.5 s` where all 8 workers go ~95% idle).

### Live progression summary (RX 9070 XT, 16 logical CPUs, 32,768-block reach)

| Build | Commit | First / 100 / 300 / 600 / 1,200 meshes | Full target settled | Seam repairs | Tick hitches (`25/50/100`) | Notes |
|---|---|---|---|---|---|---|
| `dev.15` | `b1ed07e` | `2.4 / 5.4 / 9.0 / 14.4 / 18.0 s` | `19.5 s` | `174` | `0/0/0` | Session 159 stationary baseline |
| `dev.18` | `8e73e08` | `2.5 / 5.5 / 8.8 / 13.4 / —` | `18.5 s` (3.5% stuck) | `185` | `0/0/0` | Timeline caught infinite `L4` loop |
| `dev.19` | `01bf6b0` | `2.4 / 4.5 / 6.8 / 8.6 / —` | `11.5 s` (3.5% stuck) | `497` | `0/0/0` | 26-site `AggressiveOptimization` (`-36%` at 600) |
| `dev.20` | `cd30a32` | `2.5 / 4.8 / 6.2 / 8.0 / 11.4 s` | `13.7 s` (`99.4%`) | `464` | `0/0/0` | `publishedEmpty` + budgeted cold installs |
| `dev.21` | `27f2661` | `— / 4.5 / 6.2 / 7.9 / 11.1 s` | `13.0 s` (`99.4%`) | `699` | `0/1/0` (`70 ms`) | 8 workers @ 24 pending; exposed seam/decode/tick drags |
| `dev.22` | `af6da24` | **`2.6 / 4.7 / 6.0 / 7.6 / 10.6 s`** | **`12.4 s`** (`+11.3 s`) | **`235`** | **`0/0/0`** (`19.7 ms`) | 2-worker decode + debt waiver + seam/tick fixes + 6 uploads/frame |

## Delivered

- **Commits on `main` (local only, not pushed):**
  - `8e73e08` — `0.5.5-dev.18`: 250 ms `LodJoinTimeline`, benchmark-gated 32,768 telemetry, zero-warmup `MeshField` probe (`dist/dodenslandscapes_0.5.5-dev.18.zip`, `1,409,662` bytes, SHA-256 `27AEBD627A81ABC8640A47180A000D0B3373CBB51159AEDE7434535288F86536`).
  - `01bf6b0` — `0.5.5-dev.19`: 26-site `AggressiveOptimization` + assembly metadata pin (`dist/dodenslandscapes_0.5.5-dev.19.zip`, `1,409,574` bytes, SHA-256 `A16F3A00A15A900EB842D82BB3BB904D8F77B702A4FA9CF99666B3586A96D807`).
  - `cd30a32` — `0.5.5-dev.20`: `publishedEmpty` radial-demand terminality + budgeted cold installs (`dist/dodenslandscapes_0.5.5-dev.20.zip`, `1,409,927` bytes, SHA-256 `A21B1EE141AB5F5A76D6722909C44E39D004D96F8FD49F43F1BE9AA37CDC77A0`).
  - `27f2661` — `0.5.5-dev.21`: 8-worker client scaling (`>=16` threads) pinned at `24` pending jobs (`dist/dodenslandscapes_0.5.5-dev.21.zip`, `1,410,135` bytes, SHA-256 `3AFA55733E952182EBC78E2A4AB82B401E1F765DECA19187752E097B43A3A5C4`).
  - `af6da24` — `0.5.5-dev.22`: 2-worker parallel storage decode, startup install debt waiver, tightened seam hold, catch-up tick guard, 6 uploads/frame (`dist/dodenslandscapes_0.5.5-dev.22.zip`, `1,413,733` bytes, SHA-256 `8F9253DA472DA151D721FA16E4DD6C3EBBF88910A55B8F6B03944581DFE41920`).
- **Verification:** Release build (`0` warnings, `0` errors) and fast test suite (`111,658` assertions, `0` failures on `dev.22`) passed on both Vintage Story `1.22.0` and `1.22.7`; packaged and copy-installed into both local Mods profiles (`C:\Games\VintagestoryData-1.22.0\Mods` and `%APPDATA%\VintagestoryData\Mods`); live owner-played across all five checkpoints.

## Decisions

- **Decision 174 (`dev.18`):** 250 ms `LodJoinTimeline` (`join-timeline:` / `join-split:`), benchmark-gated 32,768-block telemetry (`VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1`, default OFF), and fresh-process zero-warmup `MeshField` startup probe.
- **Decision 175 (`dev.19`):** Exact 26-site `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` across hot mesher/cave methods with whole-assembly IL metadata pin (`AggressiveOptimizationSitesPinned`) and golden parity verification.
- **Decision 176 (`dev.20`):** Renderer-owned `publishedEmpty` keyed by `(InputRevision, TextureModeRevision)` as `RadialDemandTerminal` + `RemeshAll()` participant (deferring recursive draw-through), plus budgeted cold installs without binary 1-cold-item frame yields.
- **Decision 177 (`dev.21`):** `LodWorker.ResolveMeshWorkerCount` selecting `8` mesh workers on `≥ 16`-thread clients (`clamp(n - 4, 1, 6)` otherwise, optional client-only `VINTAGEHORIZONS_MESH_WORKERS`), pinned at `24` pending mesh jobs.
- **Decision 178 (`dev.22`):** 2-worker stateless parallel storage decode (`ReadSectionBlob` / `DecodeSectionBlob` / `DeleteCorruptSectionIfCurrent`, decoded-byte watermark reservations, save-first shutdown, `storage-split:`), startup install overrun debt waiver on idle downstream frames, tightened `CanUseSoftMeshFallback` (`250 ms` hold), catch-up tick one-shot latch + `250 ms` `Volatile` window, and `MeshUploadsPerFrame` `4 → 6`.

## Traps

- **G499:** .NET 10 Tiered Compilation holds hot mesher and storage-decode kernels at Tier-0 for ~12.5 s under startup JIT load.
- **G500:** Clean empty mesh publications with `CapturedColumns > 0` trap `LodRadialDemandPlanner` in an infinite 170×/s `L4` spin loop if not marked demand-terminal.
- **G501:** Recursive draw-through over `publishedEmpty` intermediates risks terrain holes unless void-sibling, opaque-backfill, and height-span invariants are proved.
- **G502:** Binary 1-cold-item frame yields throttle cheap cold installs across ~400 frames and amplify seam repairs.
- **G503:** Eager `CanUseSoftMeshFallback` (`activeOrQueuedMeshes < meshWorkers`) explodes seam repairs on 8 fast workers (`464 → 699`); require idle workers/loads + `250 ms` hold (`→ 235`).
- **G504:** A one-shot frame-install skip boolean lets back-to-back catch-up ticks pull cold installs onto the game tick (`70 ms` hitch in `dev.21`); combine with a `250 ms` `Volatile` window (`0/0/0` in `dev.22`).
- **G505:** Single-threaded SQLite read+decode spends `97.3%` in CPU decompression; splitting decode requires generation+rowid+byte-guarded corrupt-row deletion, decoded-byte watermark reservations, save-first shutdown preserving `FruitSeasonViewChecks`'s comment anchor, and `DecodeLoop` exception isolation.

## Flagged and unverified

- **`0.5.5-dev.23` (queued next session to break `< 10 s`):**
  1. Dynamic shared-budget install borrowing (up to ~`2.5 ms` inside the existing 3 ms ceiling when decoded loads are queued and mesh workers are starving — targeting `18.6` worker-s / `2.32 s` wall lost behind `424` 1-ms install time stops).
  2. `AggressiveOptimization` on hot storage decode kernels (`DeserializeV5Core` / `LodZstdCodec`, targeting `5,188.3 ms` CPU decode = `97.3%` of storage read time) plus verifying 2 vs 3 decode workers.
  3. Wave-barrier straggler pause (~`0.5 s` idle dip at `t = 3.77..4.30 s`).
- **Full-range & scenario verification (`PLAN_FASTER_CACHED_JOINS.md` §7):** `VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1` 32,768-block capture and full §7 verification matrix (60/30 FPS cap, active savegame import, quiet rejoin, 180° turn, flight, saturated 2,100-block A–B–A teleport, pause/resume/minimize/leave) deferred until `dev.23` clears `< 10 s`.
- **Deferred optional phases (`PLAN_FASTER_CACHED_JOINS.md` §6):** `LodBlockClassificationCache` pre-warm, Piece D quarter-completion tie-breaker, Phase 5B direct descent, and Phase 6 disposable geometry cache remain deferred unless needed after `dev.23`.
