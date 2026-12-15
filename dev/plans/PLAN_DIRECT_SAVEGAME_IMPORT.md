# Faster imports for existing worlds

**Implementation plan · 2026-12-13 (revised after 3-AI review) · baseline 0.5.4 (`a32341b`) · Phases 1–4 + warm-cache reload budgets + zero-copy save snapshots implemented and owner-played in `0.5.5-dev.1`–`0.5.5-dev.8` (`765a52e`, [Session 158](../sessions/SESSION_158.md))**

## What players should experience

When someone opens a large existing world, nearby explored terrain should fill in first, even while
the game has other chunks queued. They should be able to play, leave and resume without losing
completed work. A saved hillside can initially show the snow it had when last saved. As soon as
the game loads it, live terrain takes precedence, including any edits or seasonal changes.

Keep the persistent LOD cache. Give the startup sweep a second way to fill it. Read finished,
dormant terrain from the save in the background and feed it through the existing LOD builder.
Reserve the game's loader for cases requiring live interpretation. Make the time estimate accurate
enough that a returning player with a handful of changes does not get an hours-long warning.

**First performance goal:** sustain 32 durable chunk columns per second on a representative
large-world run while stationary, then try 64. At those rates, 35,141 columns would take about
18 or 9 minutes respectively, plus indexing and any slower tail. Treat 100/s as an idle experiment.
These are **server durability** targets; dedicated-client assist delivery defaults to 8 sections/s
per player (at most 32 imported columns/s with four useful quadrants per row), so measure server
durability and client visibility separately. Measure the whole job, including exceptions, disk
commits and client delivery, before quoting a completion time.

## Evidence and limits

One chunk column is a 32 × 32 footprint through the world's height. Four fit in a 64 × 64
level-zero (L0) LOD section. Higher levels summarize progressively larger areas.

| Evidence | What it tells us |
| --- | --- |
| Dec 7 integrated session, 0.5.4-dev.54, 14:12:35–14:18:35 | 134 loads submitted in 360 seconds, zero additional movement holds and 5,149 engine holds. The queue includes the sweep's own requests. The log cannot assign each hold to a producer. |
| Dec 9 warm session, 20:02:18–20:04:38 | 47,441 explored minus 35,033 matches gave 12,408 initial candidates. Only 116 were loaded. The remaining 12,292 were frontier skips. |
| Dec 11 read-only inspection, 0.5.4-dev.64 | Of 64,647 explored columns, 53,122 passed the 9 × 9 safety check. Of those, 17,981 had stored fingerprints and 35,141 lacked them. 33,810 of the latter were marked fully generated, leaving 1,331 at earlier stages. There were 8,396 complete groups of four unclaimed columns before filtering by stage. A stored fingerprint must still match. |
| Offline sample on 1.22.7 | Reading 2,048 columns including map data took 2.98 s on the first pass. For a separate 240-column timed sample, preparing filtered chunk objects averaged 0.15 ms per column and first capture 7.04 ms. Repeated capture averaged about 4.5 ms. |

The offline test used terrain, fluid, light, version and height data with placeholder block policy
tables. It excluded production field extraction costs from the capture timer, special entity
handling, palette application, parent generation, writing, delivery and gameplay contention.
The current loader still has value for exceptional terrain. An earlier full sweep became
capture-bound near 8/s, and competing priority loads hurt frame-time lows during exploration.
Use those runs to design the comparison. [Session 119](../sessions/SESSION_119.md) ·
[Scheduling analysis, §18](ANALYSIS_SAVEGAME_SWEEP_SCHEDULING.md)

## Work routing

Build one work list from the existing read-only index. Classify each overworld coordinate once
for the initial estimate, then check eligibility again before dispatch and publication.

| Condition, in priority order | Action |
| --- | --- |
| Sweep disabled | Start no import work. Preserve ordinary gameplay capture. |
| File unavailable or initial scan fails | Use the existing bounded engine probe around the first player. Its discovered candidates follow the existing safety rules. |
| Absent or incomplete 9 × 9 neighbourhood | Skip startup import. Keep real edge positions for the absence sample and snow coverage. |
| Matching, valid durable cache claim | Skip conversion. Retain audit and dormant snow eligibility. |
| Live, dirty, queued for live capture, or touched since the scan began | Give the live path ownership. Reuse or request its capture and track the outcome. |
| Complete neighbourhood, finished generation pass, valid supported data | Read and convert privately. |
| Earlier generation pass, unsupported version or unresolved special data | Queue a bounded normal recapture under the original engine, player and backlog limits. Recheck safety first. |
| Missing, inconsistent or corrupt rows | Retry a fresh read within limits. Defer if safety or completeness is uncertain. Never generate a replacement to fill a gap. |

Keep today's 9 × 9 neighbourhood rule during phases 0–3 for apples-to-apples comparison, and
permanently for the engine-loading fallback path (where loading an unsafe frontier can trigger
worldgen). Because a read-only SQLite read cannot generate terrain, trial importing finished-pass
frontier columns (`CurrentIncompletePass == Done`) as an explicit switchable phase 3b once phase 3
parity is proven. Keep transient generation, explicit refresh, world generation and weather
wake-ups on their current paths. Clients on unmodified servers continue to capture only what the
server sends.

## Implementation sequence

### 0. Establish a repeatable baseline

1. Freeze copies of a closed large save and its matching caches. Record game and mod versions,
   world height, mod list, view and cache distances, storage device and profile settings. Prepare
   empty, partly imported and warm cache copies. Include at least one cold-cache run on the slowest
   target storage device to check whether scattered Y-major point lookups become seek-bound.
   Restore the same starting files before each run.
2. Add an offline command to `tests/VintageHorizons.Checks` that accepts a copied save and a
   separate scratch cache. Enumerate dimension-zero keys in sorted order, apply the safety and
   fingerprint rules, and record a deterministic sample manifest with a seed and input hashes.
   Keep private saves and coordinates local. Include the single-column read and capture timings
   above, then measure a second run through actual cache persistence.
3. Reuse the existing `.dlhitch` report and aggregated debug counters rather than building a heavy
   new measurement framework upfront. Count examined, matched, frontier, live-owned, direct,
   fallback, retried, failed, applied and durable columns separately. Time indexing, SQL reads,
   decoding, capture, owner-thread apply, parent work (`PropagationsPerTick`), checkpoint waits,
   commits and delivery. Record queue counts, bytes, oldest age, server resident section count and
   bytes, and parent propagations/s. Keep per-column traces restricted to the harness.
4. Record three key milestones from world entry: first useful nearby LOD visible, 90% of eligible
   nearby land available, and last eligible L0 column durable. Track parent convergence, server
   durability and final client visibility separately. Compare identical eligible sets, including
   the slow tail.

**Exit:** a replay identifies the first constrained stage (disk seeks, decode, owner-thread apply,
mip propagation, SQLite commits or delivery), accounts for every candidate and can compare output
by coordinate across runs. Reproduce the late slowdown with a sufficiently long baseline or
explicitly record that it did not recur.

### 1. Fix eligibility and the estimate independently

**Touch:** `LodSavegameIndex`, `LodColumnMap`, `LodSavegameSweep`, `LodImportProgress` and
`LodAssistServerSystem`. Extend `AllowanceChecks` and `SavegameScanChecks`.

- Classify a snapshot off the server thread while keeping `ReadExistence` position-only (do not
  force ~70k `mapchunk` blob reads at startup just to pre-classify generation pass; classify pass
  at dispatch). Publish immutable work keys, frontier candidates and counts per existing 512-block
  cell. Merge loads observed during indexing instead of replacing `exists`, without losing new
  snow candidates. Register every real column for snow maintenance, including matches and edges.
- Keep the whole-world, nearest-player order and existing re-sort behaviour. Count only real
  work in the initial histogram (excluding frontier skips). Give each pending key one state and
  one removal so movement, reassignment and retries never double-count it or debit another key in
  the same cell.
- Replace the submitted-load rate with successful completions. Start with the current live path,
  then count both paths through the same completion tracker in phase 3. Use a rolling window long
  enough to span multiple checkpoints. Test existing client behaviour explicitly (clients
  substitute 8/s when pace is zero and show completion when `PendingNearby <= 0`) before changing
  any status contract. Preserve per-player cache distance, five-second reports and existing popup
  thresholds.
- **Defer** the dual direct/fallback ETA estimator until phase 3 has produced and measured both
  queues. Once both exist with enough samples, estimate each from remaining work and measured
  service rate using the slower projected finish while keeping existing packet fields for legacy
  clients.
- Distinguish exhausted work order, outstanding captures, pending writes, failures and verification.
  Fix two pre-existing sweep lifecycle bugs in `LodSavegameSweep`: keep claim responses draining
  during `verifying` instead of returning early, and do not call `Stop()` when
  `!AutomaticSnowRefresh` if background audit is still enabled. A terminal failure must leave the
  column retryable and must never produce a success message. Agree on any new player-facing
  wording or protocol extension before introducing it.
- Benchmark skipping the startup `ReadFingerprints` full-table scan on zero-claim cold caches so
  cold imports do not read the entire savegame twice. Gate this on first updating
  `LodCaptureLedger.Submitted` so fallback columns can still settle through post-save reread
  without an index-time hash.

**Exit:** the Dec 9 fixture starts at 116 eligible loads, plus same-cell retry and load-during-index
fixtures pass. Test zero-work, all-frontier, pause/resume, failed saves, re-sort, limited/unlimited
range, audit-without-snow-refresh and two players. Compare the estimate with actual remaining time
after warm-up. This phase ships independently.

### 2. Prove an isolated single-column decoder offline

**Touch:** `LodSavegameReader`, `LodSavegameScan`, `LodWorker.Capture`, `LodFruitTrees`,
`LodChiselStandIn` and a new isolated import reader + terrain decoder. Start with one reader and
one private conversion worker.

1. **Dedicated read-only connection and thread:** Do not multiplex direct-import reads onto
   `LodSavegameIndex.ServeAudits`. Give imports their own read-only SQLite connection (`Mode =
   ReadOnly`, `Pooling = false`) on a dedicated thread so import pressure cannot starve the 60 s
   `ClaimRereadTimeoutMs` or kill claim refresh and background audits. Wrap each column's
   `mapchunk` and vertical `chunk` queries in one short explicit `BEGIN ... COMMIT` read
   transaction (using position-sorted `IN` lists) and close it before decoding, waiting for a
   worker or yielding. Classify `SqliteException` codes 5 and 6 (`SQLITE_BUSY` / `SQLITE_LOCKED`)
   as transient retryable errors with backoff instead of disabling the reader; disable only on
   schema or unrecoverable I/O failure. Also fix `LodSavegameReader.Read` sleeping inside an open
   query. Handle WAL, rollback and `OFF` journal modes without ever changing the game's journaling
   settings.
2. **Validation and fingerprint continuity:** Validate dimension, generation pass, row positions,
   vertical completeness, field sizes, compressed/decompressed bounds before materializing blobs
   (G291), compression version and the 1,024 rain heights. Keep the existing **Rule 2 landscape
   fingerprint** computed from the chunk rows actually read so all existing stored claims (17,981
   in the Dec 11 fixture) remain valid with zero bulk purge and zero extra `mapchunk` I/O during
   startup/audit (retaining the unused `ColumnFingerprint.Rows` column as a future schema-6 escape
   hatch if ever needed). Because Vintage Story 1.22.7 commits `chunk` and `mapchunk` writes in
   separate transactions (including on unload), a SQLite snapshot alone cannot prevent cross-table
   tearing on an unloading column; treat the startup scan as candidates and rely on phase 3's
   sticky live-ownership tracker as a hard correctness invariant.
3. **Shared vertical walk over private buffers:** Extract `LodWorker.Capture`'s exact vertical walk
   over a generic `TSource : struct, IColumnBlockSource` adapter (for fluid/solid reads, solid
   reads, light and rain height) implemented by both live `IWorldChunk[]` and private worker-owned
   unpacked buffers. This gives structural parity with live capture (fluid precedence, waterline
   and submerged slabs, reeds above the rain map, block light, snow) and lock-free private reads
   without touching the engine's `ChunkDataPool` or `ServerChunk.AfterDeserialization` in
   production. Keep filtered `ServerChunk.FromBytes` strictly for the offline reference harness.
   Reuse the engine's tested decompression routines with worker-owned buffers after verifying no
   shared mutable state.
4. **Block entities (chisels and full fruit trees):** Do **not** reuse
   `LodSavegameScan.FingerprintWatches` as the decoder's block-entity filter, because it
   deliberately omits `BlockEntityFruitTreeBranch`. Pass a dedicated capture class allowlist that
   includes `BlockEntityMicroBlock`, `BlockEntityFruitTreeFoliage` **and**
   `BlockEntityFruitTreeBranch`. Both fruit foliage and branch entities serialize `treeType`,
   `foliageState`, `growthDir` and `partType` directly on their own `TreeAttribute` in 1.22.7;
   decode those saved attributes and chisel `blockids`/`cuboids` into the existing capture records
   and reuse `LodFruitTrees`/`LodChiselStandIn` rules. Route missing or unsupported appearance
   attributes to bounded engine fallback and measure the fallback fraction.
5. **Parity verification:** Compare normalized runs, block codes, variants (including fruit tree
   branches/trunks and crowns whose root lies across a chunk boundary, picked crowns, dead wood
   and chisels), coverage, block light and snow against a reference live capture of the same frozen
   state at L0 and through every parent level. Separately compare with vanilla after wake-up and
   identify legitimate time-dependent differences.

**Exit:** zero unexplained differences on supported fixtures (including lamps/block light, chisels,
fruit-tree branches/foliage, shorelines, caves, snow, tall worlds and modded worlds). Invalid,
partial, oversized, busy-locked and old-format fixtures take tested recovery paths without disabling
the reader. Quantify both the supported fraction and the throughput cost of exceptions before
integrating.

### 3. Integrate safely with live play, L0 batching, atomic claims and bounded server memory

**Touch:** `LodServerCaptureSystem`, `LodSavegameSweep`, `LodCaptureLedger`, `LodPipeline`,
`LodWorker`, `LodWorld`, `LodStore`, `LodStorageThread` and the integrated and dedicated cache
delivery paths.

- **Reversible rollout and scratch-cache trial:** Introduce a reversible development switch for the
  direct path while keeping `SweepSavegame` as the master switch. Start with a comparison mode that
  discards private results, followed by a single-worker publishing trial into a scratch cache
  before enabling shared sibling/dedicated delivery. Preserve the existing live loader as control.
- **Dedicated private capture queue:** Do not feed direct imports into `LodWorker`'s single FIFO
  capture queue, where they would fill `MaxWorkerCaptureBacklog = 24` and stall live
  `ScheduleCaptures`. Run direct imports on a separate private queue/worker that live work always
  preempts on owner-thread apply.
- **Sticky live ownership (hard correctness invariant):** Track live ownership from before indexing
  using a world epoch plus a sticky per-column "touched live this session" revision bumped on
  column load, dirty events, placement, breakage, fruit-tree changes and other capture requests,
  retaining ownership even after the column unloads. Seed the tracker with already loaded columns
  and retain ownership through queued, active and deferred live work. Carry world epoch,
  coordinate, unique attempt ID, source fingerprint and live revision through read, decode,
  deferred section reload and apply. Make the apply-time liveness veto mandatory: discard stale
  work and release its resources exactly once. World switches and overlapping generation jobs must
  also invalidate affected work. Defer live-owned columns that unload before capture to the next
  sweep/audit rather than building complex mid-session save-wait reconciliation.
- **Explicit 3-state capture provenance (`Live`, `DirectSavegameImport`, `TransientPeek`):** Do not
  overload `SnowStateObserved`, which currently gates block light, snow bits, `CaptureObserved`
  (`LodSeenDays`), `SnowStateCaptured` and `worldGen` lease credit. Key block-light capture and
  observed snow bits to provenance so `DirectSavegameImport` preserves saved snow and block light
  while never advancing live-only seasonal clocks (`LodSeenDays`), firing live snow-sighting
  clocks, satisfying a world-generation lease or erasing newer live data.
- **Opportunistic L0 4-column batching from the first publishing trial:** Group ready direct work
  by L0 section (using existing world-key helpers, ordered by nearest eligible member) rather than
  deferring batching to a later phase. Single-column publication forces up to 4×
  `LodSection.ReplaceColumns` full-array copies, 4× L0 storage rewrites and can saturate
  `PropagationsPerTick = 3` (60 mip jobs/s max at 20 Hz). Keep four independent eligibility and
  liveness checks; publish partial groups promptly when a member is live-owned, slow, unsupported
  or absent, and keep fallback work in a separate bounded queue. Combine edge masks, dirty
  notifications and parent scheduling in one owner-thread visit within time/byte budgets. Reuse the
  existing `RequestPersistenceCheckpoint()` for an early bounded nearby flush and final drain,
  pacing subsequent checkpoints by dirty bytes/age before considering any new cadence.
- **Atomic claims inside the L0 storage transaction:** Remove synchronous owner-thread
  `SaveColumnFingerprint` autocommits (`LodStore.cs:566-583`, which block the server tick on
  `transactionLock`) from the direct-import path. Attach accepted direct-import claims to the exact
  frozen L0 save snapshot and write/invalidate them in the same SQLite transaction as the L0 row in
  `LodStorageThread`. This makes claims durable by construction, removes `TakeDurable` /
  `IsAuthoritativeChunkDurable` polling for direct imports, and survives coalesced writes cleanly.
  Also clear affected claims whenever `LodStore` deletes an unreadable/corrupt L0 row. Preserve
  live captures' existing post-save settling (batching off-thread and revalidating revision before
  recording).
- **Client precedence (Option A — settled simplicity & convergence):** Keep protocol 1, blob 5 and
  schema 6 unchanged with no receiver-side fill-only mask. Because a client only captures server
  state and the mandatory apply-time sticky liveness veto prevents the server from committing an
  import read before a column went live, dormant disk state is authoritative for past sessions (and
  correctly updates structures demolished in prior sessions). Verify with a deterministic
  convergence fixture that the short `t1..t4` window (server commits import C1 -> column loads live
  -> client captures C2 -> client merges C1) self-heals automatically on the server's next live
  checkpoint.
- **Bounded server-side residency:** `LodServerCaptureSystem` currently never evicts clean sections
  (`EvictColdSections` is client-only), which would leave ~11,700+ sections pinned on the server
  heap during a 35k-column import. Add server-side clean-section eviction in import order: evict
  clean, durable, unpinned, propagated sections (retaining `HasDataSet` keys) under a measured
  resident-byte budget, and throttle direct admission when pinned, dirty or frozen snapshot bytes
  grow. Test late quadrant arrival after eviction, parent reload and live capture during a
  checkpoint.
- **Drain and shutdown:** Drain in-flight work and flush a final checkpoint before reporting
  completion. Keep after-save responses flowing during verification, run the absence verifier once,
  then let audits, dormant snow wake-ups and refresh campaigns proceed cleanly. During shutdown
  cancel admission, close reader queries, discard obsolete results and let existing persistence
  finish accepted work.

**Exit:** force delayed reads, inverted completion order, `t1..t4` client merge convergence, edits,
unloads, server eviction + late quadrant reload, corrupt-row deletion, stale save acknowledgements,
disconnects and world changes. A restart after interruption recovers every unproven column; a
second warm run skips every unchanged, proven column. Verify bounded server RAM, no cross-world
publication and zero importer-created terrain on a controlled stationary run.

### 3b. Switchable frontier recovery (follow-up)

Once phase 3 parity and A/B comparisons against the current sweep are complete, add a separate
toggle allowing the **direct read-only path** to import frontier columns outside the 9 × 9 interior
whose `mapchunk` confirms a finished generation pass (`CurrentIncompletePass == Done`) and valid
vertical chunk rows, while keeping the 9 × 9 rule permanently on the engine-loading fallback path.
Recheck pass and live ownership before dispatch and apply; if a neighbour's later worldgen modifies
a frontier column, existing fingerprints and background audits recapture it automatically. Measure
the newly recovered share of the Dec 9/Dec 11 frontier pool and verify zero engine-generated
terrain.

### 4. Scale and tune only the measured bottleneck

1. **Measure before scaling workers:** At 4.5–7 ms/column, one private worker already exceeds
   140 cols/s in isolation, so keep **one** private conversion worker by default. Benchmark two or
   four workers only if an end-to-end replay proves conversion CPU—rather than scattered disk
   seeks, owner-thread apply, mip propagation (`PropagationsPerTick`), or `LodStorageThread`
   Deflate/commits—is the limiting stage.
2. **End-to-end memory budgets:** Share no mutable decoder buffers or live world references. Size
   the import memory budget by world height (an unpacked column is ~1.5–2 MiB at 256 blocks tall,
   larger in tall worlds) and bound input, executing, completed, deferred, dirty-resident and
   frozen-snapshot bytes together rather than capping only the decoder queue.
3. **Live priority and pacing:** Give live work first access to publication while respecting the
   existing 2 ms / 512 KiB drain and first-item exception. Keep the 32-column live backlog brake,
   engine gate and movement floor for normal/fallback loads. Private reads can progress while the
   engine queue is busy as long as live service, memory, saves and frame times remain healthy.
4. **Rate ladder (defer adaptive control until needed):** Start trials at 16/s, then test 32/s and
   64/s with explicit overrides. Pause on hard memory limits or storage faults and keep existing
   administrator limits effective. Defer an adaptive rate controller until sustained multi-run
   profiles show fixed pacing with memory/dirty-age backpressure is insufficient. Test idle and
   zero-player servers separately.
5. **Optional bulk-read polish:** Only if conversion CPU still limits throughput after measuring
   the shared `IColumnBlockSource` adapter, optimize the private adapter's bulk array access while
   keeping live chunk synchronization untouched and re-running the parity corpus.

**Exit:** select the fewest workers that meet the measured goal. If output stalls, tune the
limiting stage before adding workers. Reject any optimization that changes terrain or leaves a
growing queue or unbounded server heap after steady travel.

## Validation and rollout

| Scenario | Required evidence |
| --- | --- |
| Offline replay | Fixed manifest, same world and cache state for both paths, normalized comparison after reopening the cache, time and memory by stage. |
| Integrated, stationary | Cold, partial and warm caches. Measure first visible land, whole-job durable throughput, slowest sustained five minutes, tail completion and restart. |
| Walking, fast travel and new frontier | Replay the existing [exploration route](../../bench/routes/sweep-active-exploration.txt) plus the [fast frontier route](../../bench/routes/sweep-virgin-frontier-fast.txt). Compare player chunk readiness, frame-time tails and hitches against current sweep and sweep-off controls. Separate ordinary exploration growth from sweep activity. |
| Dedicated multiplayer | Empty server, two players far apart, join during import, disconnect and return, older compatible clients, and a client on an unmodified server. Check delivery, per-player estimates and edit precedence. |
| Save pressure and failure | Concurrent autosaves under both journal modes, busy database, truncated rows, incompatible formats, damaged cache, writer failure, shutdown during each stage, restart and rollback. Check bounded memory, explicit failure and eventual retry. |
| Seasonal and visual review | Compare the same settlement and shoreline before approach, after vanilla takes over and after walking away. Verify picked fruit, chisels, lamps, snow catch-up and an edit made during import. |

Run the fast checks on 1.22.0 and 1.22.7, building on 1.22.7 last. Extend the reader, scan,
allowance, pooling, merge, storage, mip, snow and assist checks with deterministic race fixtures.
Use the repository isolation scripts and obtain approval before each game launch. Compare at
least three paired runs per shortlisted configuration, alternating order with identical settings.
Record median and range, 1% lows, p95/p99 tick and frame times, frames held at least 10 ms,
longest freeze, RAM high-water mark, save latency, direct share, fallback time and dropped work.

**Proposed rollout criteria:** zero silent losses, stale overwrites or extra generated terrain.
All queues drain after work ends. Aim for at least 32 durable columns/s across the mixed eligible
workload after indexing. Investigate a repeatable regression above 5% in player chunk readiness,
1% lows or p99 frame time against the current build, and any new long freezes or autosave errors.
Report the fallback tail separately even when the direct portion meets target. Require owner
acceptance of visible transitions and responsiveness before enabling the feature by default.

**Rollback:** stop new direct work, invalidate outstanding tickets and return unresolved safe
columns to the paced loader. Keep valid LOD rows. Use the existing probe fallback if indexing
itself fails. Protocol 1, blob 5 and schema 6 remain completely unchanged under the settled
client-precedence and Rule-2 fingerprint decisions. Verify a return to 0.5.4 on a copied cache.

## Implementation references

- [Sweep and capture ledger](../../VintageHorizons/src/Net/LodSavegameSweep.cs),
  [import progress](../../VintageHorizons/src/Net/LodImportProgress.cs) and
  [server capture hooks](../../VintageHorizons/src/Net/LodServerCaptureSystem.cs).
- [Read-only database access](../../VintageHorizons/src/Storage/LodSavegameReader.cs),
  [index and audit service](../../VintageHorizons/src/Storage/LodSavegameIndex.cs) and
  [fingerprint rules](../../VintageHorizons/src/Storage/LodSavegameScan.cs).
- [Capture worker](../../VintageHorizons/src/Lod/LodWorker.cs),
  [publication and checkpoints](../../VintageHorizons/src/Lod/LodPipeline.cs) and
  [client merge rules](../../VintageHorizons/src/Lod/LodRemoteKeySet.cs).
- [Terrain change detection](PLAN_TERRAIN_CHANGE_DETECTION.md),
  [main-thread budgets](PLAN_MAIN_THREAD_PERFORMANCE.md), [architecture](../ARCHITECTURE.md),
  [compatibility](../WIRE_HISTORY.md) and [known traps](../GOTCHAS.md) G190, G192, G199,
  G227–G238, G286, G291 and G310.
