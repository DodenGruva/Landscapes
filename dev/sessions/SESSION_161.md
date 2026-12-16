# Session 161 — Sub-10-second cached warm joins Checkpoints E–G (`0.5.5-dev.23`–`dev.25`)

**Date:** `2026-12-16`
**Branch/commit:** `main` / `00ec988` (`0.5.5-dev.25`; also records `dev.23` `4d916b4`, `dev.24` `b6b3601`)
**Mod version:** `0.5.5-dev.25`
**Assist protocol / blob / schema:** `1 / 5 / 6` (unchanged). No saved-setting changes.

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Session 160 (`0.5.5-dev.18`–`dev.22`) cut ordinary warm cached joins on the owner's reference world (RX 9070 XT, 16 logical CPUs, 12,567 cached sections, 32,768-block reach) from `19.5 s` (`dev.15`) to `12.4 s` (`+11.3 s` after control). To clear the **`5–10 s`** target of [PLAN_FASTER_CACHED_JOINS.md](../plans/PLAN_FASTER_CACHED_JOINS.md) cleanly with zero hitches or visual regressions, we inspected the three remaining drags isolated by `dev.22`'s `join-timeline:`, `join-split:`, and `storage-split:` logs, collaborated on design and full-diff code reviews with Claude Opus 5.5 and ChatGPT Sol 6.2 (no local Qwen in this session), and executed Checkpoints E through G (`dev.23`–`dev.25`) with live owner playtests after every checkpoint.

## Work narrative

### 1. Checkpoint E — Starving-frame install borrowing & bulk `v4` / Tier-1 `v5` storage decode (`0.5.5-dev.23`, `4d916b4`)

- **Empirical cache DB discovery (G506):** Querying the owner's live cache DB read-only revealed that **`58%` of near-spawn L0 (`844/1,443`) and `45%` of near-spawn L1 (`492/1,097`) were legacy format-4 (`DeflateStream`) blobs**. `LodStore.DeserializeV4` was calling `BinaryReader.ReadUInt16()` 4,096 times and `BinaryReader.ReadUInt64()` ~40k–100k times directly on `LodBoundedReadStream(DeflateStream)`.
- **Storage decode overhaul (`LodStore.cs`, `LodSection.cs`, `LodStorageThread.cs`, `LoadingDifferentialChecks.cs`):**
  - Replaced `DeserializeV4`'s per-column `counts` and per-run `section.Runs` loops with bulk `bounded.ReadExactly(MemoryMarshal.AsBytes(...))` + big-endian reversal fallback and explicit `capturedBits` length check, preserving `MaxUnpackedSectionBytes - bounded.Consumed` because `BinaryReader` never buffers ahead.
  - Annotated `LodStore.DeserializeV5Core` with `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` (27th pinned site in `AggressiveOptimizationSitesPinned`) and `[MethodImpl(MethodImplOptions.AggressiveInlining)]` on `TryReadCanonicalVarint`, `TryReadCanonicalZigZag3`, `ZigZagDecode`, and `LodSection.PackRun`.
  - Added `(v4 X, v5 Y)` counts to `storage-split:` and v4/v5 parity + truncated-blob rejection checks in `ReusedStorageChecks` (`64 ok`).
  - **Fresh-process Release benchmark on 200 real L0/L1 blobs from the cache DB:** `v4` dropped from `522.2 ms` (`2.61 ms/ea`) → **`60.4 ms` (`0.30 ms/ea`, 8.6× faster)** cold and `1.88 → 0.20 ms/ea` warm (**9.3×**); `v5` dropped from `148.6 ms` (`0.74 ms/ea`) → **`67.6 ms` (`0.34 ms/ea`, 2.2× faster)** cold and `0.67 → 0.25 ms/ea` warm (**2.7×**).
- **Starving-frame install borrowing (`LodDrainBudget.cs`, `LodTerrainRenderer.cs`):**
  - Added `LodFrameLoadingBudget.InstallBudgetForFrame(activeOrQueuedMeshes, meshWorkerCount, pendingMeshResults)` borrowing **`2.0 ms / 16 items`** with overrun debt threshold capped strictly at **`3.0 ms`** (`DefaultFrameLoadMaxMilliseconds`, closing the `3.0–3.5 ms` blind gap caught by Sol) only when `ActiveOrQueuedMeshes < MeshThreads && PendingMeshResults == 0`.
  - Kept `PumpSidePreloads()` in its single pre-`ScheduleMeshJobs()` slot inside the `3.0 ms` ceiling after Sol and Opus caught that deferring or skipping preloads below `3.0 ms` drops seeds from `world.RenderDirty` before cardinal neighbors enter `LoadsInFlight` (G507).
- **Read-only wave look-ahead diagnostics (`LodRadialDemandPlanner.cs`, `VintageHorizonsModSystem.cs`):** Deferred C1 wave-barrier changes per Opus & Sol and added join-only read-only stall counters (`wait / same-lane / budget / no-next / admitted`) and `borrowed frames` to `join-split:`.
- **3-AI review & build:** Verified on `1.22.0` and `1.22.7` (`111,692` assertions, `0` failures, `0` Release warnings).
- **Live run (`Logs/client-debug.log`; owner: *"Visuals looked good"*):** `first / 100 / 300 / 600 / 1,200` meshes **`2.2 / 3.6 / 4.7 / 6.3 / 8.8 s`**, `any 100%` **`5.3 s` (`+4.3 s`)**, full target `95% / 100%` **`10.3 / 10.6 s` (`+9.6 s` after control)** — breaking `< 10 s` after control! `storage-split:` decode fell **6.34×** (`5,188.3 → 818.7 ms`, `v4: 545, v5: 1,086`), `idle-with-installs-queued` fell `-56%` (`18.6 → 8.2` worker-s), overrun skips `72 → 42` (`73` borrowed frames), seam repairs flat (`232`), tick hitches `0/0/0` (max `22.6 ms`), render hitches `1/0/0`, `0` errors. The `t = 3.11..3.38 s` `0%`-worker dead zone survived alongside `look-ahead same-lane = 367 + 339` (`706` frames).

### 2. Checkpoint F — Diagnostic C1 A/B test (`0.5.5-dev.24`, `b6b3601`, reverted in `dev.25`)

- Replaced `LodRadialDemandPlanner.TryFindRequestable` with exact-wave `TryFindRequestableAtWave` so stalled lanes could admit `W+1` after the unchanged `150 ms` stall delay while tagging `admitted[key] = lookAheadWave`, keeping 2 reserved retry slots, and never reaching `W+2` (`RadialDemandChecks`, `97 ok`). Unanimously `[APPROVE]`d on Round 1 by Opus 5.5 and Sol 6.2; `111,712` assertions, `0` failures on `1.22.0` and `1.22.7`.
- **Live A/B result:** Even with `141` same-lane `W+1` admissions (`same-lane-admitted 86 / 55`), the `~535 ms` `t = 3.31..3.58 s` `0%`-worker freeze STILL occurred with `loadQ req 0 res 0`, while speculative early admissions slightly regressed full target `10.6 → 10.9 s` (`+20` seam repairs `232 → 252`, `+30` overrun skips `42 → 72`).
- **Root-cause breakthrough:** Correlating the `t = 3.03..3.58 s` freeze timestamps directly against `client-debug.log` (fruit-tree bark discovery at `t ≈ 3.0 s`) and `RenderDirtyBlocked` proved the real culprit was **`RefreshSeasonalState()`** (`LodTerrainRenderer.cs:3574–3656`, G508): stepping 1 tint slot or 1 `climateField` row (`128` rows) per frame took ~150 frames (`~600–1,000 ms` at 250 fps; `2.5–5.0 s` at 60/30 fps) at join startup AND restarted all ~150 frames from scratch whenever 1–2 late tint slots registered mid-join before calling `tints.CompleteRefresh()`.

### 3. Checkpoint G — C1 revert, budgeted seasonal refresh & sampled-prefix tint readiness (`0.5.5-dev.25`, `00ec988`)

- **Clean C1 revert:** Restored `LodRadialDemandPlanner.cs`, `DescribeWaveLookAhead`, and `RadialDemandChecks.cs` identically to `dev.23`.
- **Sampled-prefix tint readiness (`LodTintRegistry.cs`, G509):** Added monotonic `CompleteRefresh(int sampledUpTo)` (clamping `readySlotCount` strictly through `sampledUpTo` so slots appended mid-pass never publish untinted) and cleared `slotReferenceTaken` inside `InvalidateReadiness()`.
- **Split-cursor budgeted `LodSeasonalRefreshStepper` (`LodTintRegistry.cs`, `LodTerrainRenderer.cs`, G508–G509):**
  - Split `seasonalRefreshSlot` into explicit `TintSlot` and `ClimateRow` cursors with atomic `Reset()` on both calendar jumps and world clears (closing the latent bug where a slot appended during climate rows shifted `fieldRow = seasonalRefreshSlot - tintUnits` backward and skipped the new slot).
  - **Idle late-slot suffix fast path (`StepIdleUnreadySlots`):** when `seasonalStateInitialized` is true and a late tint slot registers while idle, samples only `[ReadySlotCount .. RefreshUnitCount - 1]` at the current camera `(int)camPos.X, (int)camPos.Z` (Sol's post-teleport fix) and unchanged `SeasonRel` under a `1.0 ms` budget and publishes immediately without re-walking `climateField` or disturbing the 30 s cadence.
  - **Blocking startup / mid-pass refresh (`StepActiveFullPass`):** batches tint slots and climate rows up to `1.0 ms/frame` while `!initialized || HasUnreadySlots`, keeps startup tint+climate publication coupled (deferring the final sweep to the next frame if sampling already spent `>= 1.0 ms`), publishes caught-up tints immediately if a late slot arrives mid-periodic-pass, and preserves 1 unit/frame pacing on non-blocking periodic refreshes.
  - Added 4 new tests (`+41` assertions) in `TintReadinessChecks` (`90 ok`).
- **3-AI review & build:** Designed and reviewed with Opus 5.5 and Sol 6.2; verified on `1.22.0` and `1.22.7` (`111,733` assertions, `0` failures, `0` Release warnings). Note: per owner request starting with `dev.25`, copy-install leaves older `dodenslandscapes_*.zip` copies intact in both Mods folders.
- **Live run (`Logs/client-debug.log`; owner: *"Visuals looked good. This was an incredibly successful implementation and fantastic optimization."*):**
  - `first / 100 / 300 / 600 / 1,200` meshes: **`1.3 / 2.8 / 3.8 / 5.2 / 7.8 s`** (**10.3× faster** at 1,200 meshes vs `dev.10`'s `80.2 s`!).
  - `any 100%` (full horizon covered): **`3.4 s` (`+2.6 s` after control)** (vs `6.7 s` in `dev.22`, `5.3 s` in `dev.23`).
  - Full target `95% / 100%`: **`9.4 s` (`+8.6 s` after control)** (**-10.1 s / -52% vs `dev.15`**, clearing `< 10 s` on BOTH total join-open time and post-control time!).
  - Both startup (`t = 1.0..2.0 s`) and mid-join (`t = 3.1..3.6 s`) dead zones **100% gone**: 8-worker utilization jumped to **`71.7%`** (`98–100%` continuously from `t = 3.06 s` through settlement), `look-ahead same-lane` blocks collapsed `706 → 3` (**-99.6%**), `seasonal` render `p95` dropped `875 → 200 us`, frame pacing `p50 4.0 ms` (~250 fps, over-baseline `p95/p99` `0.98 / 4.5 ms`), game tick hitches **`0/0/0` (max `17.8 ms`)**, render hitches **`1/0/0`**, settled GC max **`2 ms`** (`0` frames `≥ 10 ms`), `0` errors.

### Live progression summary (RX 9070 XT, 16 logical CPUs, 32,768-block reach)

| Build | Commit | First / 100 / 300 / 600 / 1,200 meshes | `any 100%` | Full target settled | Decode (`storage-split:`) | Tick hitches (`25/50/100`) | Notes |
|---|---|---|---|---|---|---|---|
| `dev.15` | `b1ed07e` | `2.4 / 5.4 / 9.0 / 14.4 / 18.0 s` | `~11 s` | `19.5 s` | — | `0/0/0` | Session 159 baseline |
| `dev.22` | `af6da24` | `2.6 / 4.7 / 6.0 / 7.6 / 10.6 s` | `6.7 s (+5.6 s)` | `12.4 s (+11.3 s)` | `5,188.3 ms` | `0/0/0` (`19.7 ms`) | Session 160 end |
| `dev.23` | `4d916b4` | `2.2 / 3.6 / 4.7 / 6.3 / 8.8 s` | `5.3 s (+4.3 s)` | `10.6 s (+9.6 s)` | `818.7 ms` | `0/0/0` (`22.6 ms`) | Install borrowing + bulk `v4` / Tier-1 `v5` decode |
| `dev.24` | `b6b3601` | `2.0 / 4.0 / 5.2 / 6.6 / 9.2 s` | `6.2 s (+5.3 s)` | `10.9 s (+10.1 s)` | `735.0 ms` | `0/0/0` (`16.7 ms`) | Diagnostic C1 A/B (reverted in `dev.25`) |
| `dev.25` | `00ec988` | **`1.3 / 2.8 / 3.8 / 5.2 / 7.8 s`** | **`3.4 s (+2.6 s)`** | **`9.4 s (+8.6 s)`** | **`824.9 ms`** | **`0/0/0` (`17.8 ms`)** | C1 revert + budgeted seasonal refresh & prefix tint readiness |

## Delivered

- **Commits on `main` (local only, not pushed):**
  - `4d916b4` — `0.5.5-dev.23`: starving-frame install borrowing, bulk `v4` + Tier-1 `v5` decode, read-only look-ahead diagnostics (`dist/dodenslandscapes_0.5.5-dev.23.zip`, `1,415,382` bytes, SHA-256 `68DFDAFE1C45CE63466F54C0C53FA99D83A3DB0C9103142B8DFDB5FA1389F94C`).
  - `b6b3601` — `0.5.5-dev.24`: diagnostic exact-wave same-lane `W+1` look-ahead (`dist/dodenslandscapes_0.5.5-dev.24.zip`, `1,415,301` bytes, SHA-256 `2CDEA53D32380F62A4BDBA23882B3987756461C6984E6338FE03EFA52AE813AB`).
  - `00ec988` — `0.5.5-dev.25`: C1 revert, budgeted seasonal refresh (`LodSeasonalRefreshStepper`), and monotonic sampled-prefix tint readiness (`dist/dodenslandscapes_0.5.5-dev.25.zip`, `1,416,515` bytes, SHA-256 `30F6D2684F0E8D5B43566B5267B44C950DB419E10C106C8B57F102DC3CD1A3D2`).
- **Verification:** Release build (`0` warnings, `0` errors) and fast check suite (`111,733` assertions, `0` failures on `dev.25`) passed on both Vintage Story `1.22.0` and `1.22.7`; packaged and copy-installed into both local Mods profiles (preserving older zips from `dev.25` onward); live owner-played across all three checkpoints (`dev.25` visuals confirmed good).

## Decisions

- **Decision 179 (`dev.23`):** Starving-frame shared-budget install borrowing (`LodFrameLoadingBudget.InstallBudgetForFrame`: `2.0 ms / 16 items / 3.0 ms` debt threshold when `ActiveOrQueuedMeshes < MeshThreads && PendingMeshResults == 0`, keeping `PumpSidePreloads` pre-schedule inside `3.0 ms`), plus bulk-read `DeserializeV4` (`bounded.ReadExactly(MemoryMarshal.AsBytes(...))`) and `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` on `DeserializeV5Core` (27th pinned site) with `[AggressiveInlining]` on its per-run helpers.
- **Decision 180 (`dev.25`):** Clean revert of `dev.24` C1 same-lane look-ahead, monotonic `LodTintRegistry.CompleteRefresh(int sampledUpTo)` + `InvalidateReadiness()` clearing `slotReferenceTaken`, and `LodSeasonalRefreshStepper` (split `TintSlot` / `ClimateRow` cursors, atomic `Reset()`, current-camera idle late-slot suffix fast path, `1.0 ms/frame` blocking startup/unready sampling budget keeping startup publish coupled and periodic passes at 1 unit/frame, and immediate mid-periodic-pass tint publication).

## Traps

- **G506:** Legacy format-4 cache blobs (`58%` of near-spawn L0 / `45%` of near-spawn L1) reading `BinaryReader.ReadUInt16()` / `ReadUInt64()` per column/run directly on `DeflateStream` cost ~50k–100k tiny virtual reads per section (`8.6×` faster cold with bulk `bounded.ReadExactly(MemoryMarshal.AsBytes(...))`).
- **G507:** Deferring `PumpSidePreloads` behind `ScheduleMeshJobs` (or skipping it below `3.0 ms` while scheduling still runs) drops `RenderDirty` seeds before cardinal neighbors enter `LoadsInFlight`, breaking seam-hold ordering.
- **G508:** Single-unit-per-frame `RefreshSeasonalState()` stalls join meshing for ~150 frames at startup (`~1.0 s`) and again whenever a late tint slot registers mid-join (`~550 ms` 0%-worker freeze at 250 fps, `2.5–5.0 s` at 60/30 fps), misleadingly inflating radial `same-lane` blocks to `706`.
- **G509:** Sharing one cursor (`fieldRow = seasonalRefreshSlot - tintUnits`) across tint slots and climate rows skips mid-pass slots while `CompleteRefresh()` blindly marked them ready untinted; use split cursors + monotonic `CompleteRefresh(sampledUpTo)` and sample idle late slots at the current camera position (for post-teleport biome accuracy).

## Flagged and unverified

- **Full-range & scenario verification (`PLAN_FASTER_CACHED_JOINS.md` §7):** Run a `VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1` 32,768-block live capture plus the §7 checklist (native / 144 / 60 / 30 FPS caps, active integrated savegame import, another world, quiet rejoin, 180° turn, flight, saturated 2,100-block A–B–A teleport, pause/resume/minimize/leave) on `0.5.5-dev.25`.
- **Low-priority P3 polish (Opus `dev.25` review):** Optionally cache the small per-frame `RefreshSeasonalState` closure delegates on `LodTerrainRenderer` fields; decide whether to keep or retire test-only `LodTintRegistry.RefreshDue`.
- **Deferred optional phases (`PLAN_FASTER_CACHED_JOINS.md` §6):** `LodBlockClassificationCache` pre-warm, Piece D quarter-completion tie-breaker, Phase 5B direct descent, and Phase 6 disposable geometry cache remain deferred (not needed after hitting `9.4 s` total / `+8.6 s` after control).
