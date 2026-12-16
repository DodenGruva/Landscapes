# Faster terrain loading and refinement

**Implementation plan · 2026-12-15 · Section 6 Steps 0–5 completed (`0.5.5-dev.9`–`dev.17`, [Session 159](../sessions/SESSION_159.md)) · Baseline 0.5.5-dev.8**

The playable baseline was `765a52e` from [Session 158](../sessions/SESSION_158.md) (source audited at `766a2bb`). All approved Section 6 steps shipped and were verified offline and live in `0.5.5-dev.9` through `0.5.5-dev.17` (`5c02bac`); Piece D, Phase 5B direct descent, and Phase 6 return cache remain deferred as separate owner-approved proposals.

## 1. What the player should see

After joining or teleporting into explored country, the player should see land in every direction
almost immediately. The ground nearest the player should sharpen first. Distant ridges should reach
the detail appropriate to their distance without a long series of visible steps. Turning around,
running out of vanilla range or crossing a detail boundary should reveal terrain already prepared.

**Build the ordinary loading path first.** Phases 1–5 must work with only the existing terrain
database. They also improve the work done after a new capture, edit, assisted load or failed
restore. Phase 6 can then reuse finished geometry on return visits. A genuinely unexplored
destination still depends on capture, generation or server delivery.

| Player outcome on the reference machine | Engineering target | How to judge it |
|---|---:|---|
| Panoramic coarse coverage where data exists | Under 0.5 s | Time to 95% coverage, with every populated direction represented |
| Nearby terrain at intended detail | 1–3 s | Time to 95% of the near band at target, plus the under-player check |
| Ordinary cached destination | 5–10 s | Time to 95% of the panorama at target, with the remaining tail reported |
| Return to a location with valid finished geometry | 1–3 s | Same measure, plus coverage on the first controllable frame |

These are goals for the reference scenarios in section 3. Hold detail thresholds, draw distance,
appearance, cave visibility and vanilla handoff constant. Report missed targets and the reasons.
A faster reveal bought with a longer loading screen, new pauses, holes or a lower final detail
level fails acceptance.

The [accepted startup plan](PLAN_CACHE_STARTUP_AND_REFINEMENT.md) and
[Session 48](../sessions/SESSION_48.md) explain the current radial priorities. Keep the empty-world
bootstrap, eight-direction progress, L0 preparation under vanilla and correct colors on first reveal.
Use [the main-thread performance plan](PLAN_MAIN_THREAD_PERFORMANCE.md) for elapsed-time budgets,
[the architecture](../ARCHITECTURE.md) for ownership and [the gotchas](../GOTCHAS.md) for the
regressions each stage must avoid. The [existing-world import plan](PLAN_DIRECT_SAVEGAME_IMPORT.md)
covers upstream server work separately.

## 2. Evidence and priorities

### What was measured

A recent join on the baseline reported the first mesh at 2.6 s, 100 at 23.6 s, 600 at 65.6 s
and 1,200 at 128.2 s. At 30 s, 578 completed results included 228 stale results. The GPU mirror
recorded 350 publications including 162 replacements, leaving 188 live sections. Local server
merges and captures were active. These counts demonstrate repeated work. They cannot attribute
all of it to seams or tell us how much of the view was sharp.

The offline investigation used two closed client caches at the first logged readiness position,
1,080 rendered rows, 60-degree FOV, thresholds of 928 / 1,248 / 2,496 / 4,992 / 9,984 / 19,968
blocks and a 32,768-block cap. It selected available rows whose level was at least the level wanted
at the nearest point in the section, sorted by the current wave and distance.

| Offline measurement | View A | View B |
|---|---:|---:|
| Available rows in database | 4,639 | 12,426 |
| Selected rows / rows exactly at target | 1,513 / 1,084 | 1,622 / 1,166 |
| Read and stage compressed input, warm file system | 0.07 s | 0.11 s |
| Read staged data, decode and create basic snapshots | 1.45 s | 2.27 s |
| Palette entries / distinct code and variant pairs | 199,870 / 1,966 | 283,156 / 3,145 |
| Four workers, current geometry construction and comparison copy | 22.16 s | 25.53 s |
| Four workers, combined prototype and comparison copy | 6.44 s | 6.57 s |
| Packed opaque and expanded water payload | 150.8 MiB | 224.3 MiB |
| Simple repeated snapshot allocations / cumulative retained-byte estimates | 118 / 5,405 MiB | 145 / 5,087 MiB |

The comparison used pooled results, the available selected neighbors, cave reach 64, surface
half blocks at L0 and clustered packed opaque output. All 3,135 compared outputs matched for
packed opaque data, water arrays, cluster records, shadow tops and ground coverage. The isolated
cave and mesher suites passed 280 assertions. The basic snapshots omit live registry resolution,
full texture and plant setup, seasonal overrides and other live inputs. They cannot prove in-game
appearance, upload cost or hitch behavior. Cumulative retained estimates include shared arrays
many times and do not represent peak RAM.

The local investigation bundle is called `LoadingProbe.zip`. It contains `Run-LoadingProbe.ps1`,
`LoadingProbe.cs`, `Replay-A.txt` and `Replay-B.txt`. It is outside the repository. The runner
uses temporary copies of source, a matching Release checks assembly, a closed client database and
its matching debug log. Phase 1 should move the useful experiments into maintainable repository
checks. No private cache, log or local path belongs in source control.

### What the scheduling replay predicts

The replay used the radial planners and dirty scheduler with measured per-key worker costs.
These are **modeled seconds to process the selected work at 60 FPS**. A completion in this model
does not prove a successful draw. It omits real main-thread costs, live changes, graphics calls,
frame stalls and contention from extra workers. Rows within each group are cumulative unless
specified. The first group isolates throughput by disabling repair work.

| Scenario | A | B |
|---|---:|---:|
| Existing limits, repairs omitted | 70.80 | 76.98 |
| Faster mesher alone | 70.55 | 76.30 |
| Also admit ready loads per frame | 25.33 | 27.12 |
| Also model 16 MiB snapshot allowance | 11.47 | 12.77 |
| Also allow 24 outward outstanding requests and six starts per frame | 7.25 | 7.60 |
| Same four-worker setup, now account for repairs and recheck arrivals during builds | 17.00 | 17.32 |
| Also prefetch adjacent required rows and briefly defer incomplete jobs | 7.13 | 7.20 |
| Eight workers, higher request, job and snapshot limits, coordinated reads | 4.38 | 4.38 |
| Same larger setup, only roots and target rows | 3.00 | 2.97 |

The four-worker repair comparison went from 3,791 to 1,515 jobs in A and 3,995 to 1,629 in B.
Treat these as sensitivity tests. In particular the model assumes a conservative repair for a
neighbor arriving during a build. The last row omits the cost and correctness proof of replacing
intermediate parents. The numbers are neither release forecasts nor proposed fixed defaults.

**Decision.** Remove the two independent limits on getting useful work to the workers, reduce
the cost of each job and prevent redundant builds before tuning parallelism. Keep SQLite, the
current compression and CPU meshing. Revisit them only if cold reads, decompression or residual
worker costs dominate the integrated measurements. The two planners together took about
0.10 ms per settled pump and 0.6–0.7 ms per rebuild in the samples. Optimize index maintenance
only if larger or rapidly changing worlds show significant cost.

## 3. Measurement contract

Establish this contract before changing scheduling. Use the same reporting code on both sides
of every comparison.

1. **Start and stop the clocks consistently.** Record join request, cache open, first usable
   camera and renderer, first controllable frame, first draw and first stable target coverage.
   For a teleport, start at the first camera update at the destination. Report both total time
   and time after control returns. For flight, record the age of any area lagging its target.
2. **Count ground once.** For a stationary camera, freeze the starting set of exact available
   rows, detail policy, vanilla footprint and range. Build an offline reference selection with
   all eligible data ready. Compare actual selected ground against that reference in 32-block
   cells, clipping by parent quarter, range and ownership. Count overlapping levels once.
   Separate dry ground, water-only areas, partial coverage, unknown cells, real cache gaps and
   rows arriving later. Keep the original denominator through the run. Report refusals,
   terminal failures and unavailable target detail explicitly. Exclude synthetic ancestors
   and Farseer previews from evidence of ready cached terrain.
3. **Track both directions of progress.** Report first coverage, 50%, 90%, 95%, last eligible
   cell, and time stable for one second for the initial view, the full circle and each populated
   sector. Measure near L0 outside vanilla separately from the L0 reserve beneath vanilla.
   For the rear hemisphere track what would be selectable, then verify with an actual turn.
   For a moving camera maintain a separate rolling window. Key counts and worker completions
   are diagnostic only. Use bounded, sampled CPU counters with no synchronous GPU readback.
4. **Locate the wait.** Sample request, queued read, decoded, ready to install, installed,
   waiting for appearance or neighbors, prepared, worker start/end, uploaded, published and
   selected. Separate storage, sibling offers, remote assist, capture, mip updates, repairs
   and optional restore. Record queue ages and high-water bytes, idle workers, stalls by
   budget, revisions rejected before and after construction, unique builds, replacements,
   missing-side repairs, retries, abandoned demand and upload refusals.
5. **Protect smoothness.** Pair coverage with median, p95, p99 and maximum frame and tick
   times, frames held at least 10 ms, longest freeze, collection pauses, managed allocation,
   peak working set, retained job bytes, GPU arena usage and upload bytes. Include the settled
   minute after convergence. Summarize in `client-debug.log` using the existing detail logger.
   Keep costly per-key traces opt-in and bounded. Cross-check with `.dlhitch` and `.dlframe`.

Use [the warm-cache route](../../bench/routes/warm-cache-join.txt) as the starting point. Extend
its observation window to capture the tail. Record timeouts as incomplete. Use identical closed
cache copies, matching settings, client versions, positions, headings, weather and background
activity. Alternate baseline and candidate order, initially three runs each, and report the
median and range. Repeat noisy cases. Distinguish an OS-warm read from the first read after a
cold start. Test at 60 and 144 FPS, plus a constrained 30 FPS case. Require a repeatable gain
outside baseline variation on the targeted measure, no systematic worsening of long frames,
no unbounded queues and no loss of final coverage. Compare the owner's paired views for visual
acceptance. Obtain permission before each game launch and use the isolated benchmark scripts.

## 4. Implementation sequence

Use separate, measurable changes within each phase. Keep a clean baseline build or a named
development-only comparison path. Roll back the smallest failed experiment and retain independent
wins. Recheck the measurements after each change before raising another limit. A phase can close
with a documented negative result for an optional optimization.

### Phase 1 — Measure the baseline and reduce construction cost

**Work in** `VintageHorizonsModSystem.ReportFillIn`, `LodTerrainRenderer`, `LodWorker`,
`LodCaveCull`, `LodMesher` and `tests/VintageHorizons.Checks`.

- [ ] Add section 3 instrumentation alongside the existing milestones and coarse-wait counters.
  Capture the unchanged baseline. Separate first uploads from replacements and count a result
  discarded before upload separately from actual GPU transfers.
- [ ] Add an opt-in offline cache benchmark with deterministic row order, warm-up, reversed A/B
  order, worker count and per-stage timings. Preserve a reference implementation in tests.
  Compare valid array lengths, exact data, cluster bounds, section heights, water indices,
  coverage, shadow arrays and flags. Include null and missing neighbors. Fail on a mismatch.
- [ ] Populate occupancy by filling contiguous runs and setting the corresponding ranges in
  the solid bitset. Cover one-word ranges, 63/64/65 boundaries, partial last words, empty
  columns, variable world height and reuse after a taller job.
- [ ] Bulk-mark unobstructed sky above each column at full daylight. Seed the remaining flood
  from side openings next to higher columns and from the four exterior walls. Keep the same
  six directions, downward rule, distance costs, reach and full 3×3 window. Retain the
  original seeding path when surface data is unavailable, including the measurement path
  with surface sight disabled.
- [ ] Stop each directional sweep after its last intersection with the target and one-cell
  border. For through-window rays, test groups of up to 64 starting heights against every
  column on the full ray. Shift surviving heights back onto the target. Preserve both slopes,
  opposite walls, long tunnels and the clearance pass. Test rays crossing multiple words.
- [ ] In ordinary side collection skip runs entirely above the remaining face and stop below
  it using conservative bounds. Keep the original detailed checks for overlaps, seam planes,
  water, slabs, ice, sub-blocks and cave fill. Compare side and sight changes independently.

**Exit.** Zero differences on deterministic fixtures and the paired real-cache corpus. Exercise
`CaveCullChecks`, `MesherChecks`, `GlacierSeamChecks`, `WetSlabChecks` and `PoolingChecks`,
including the prototype's disabled paths. Verify missing diagonals, bent passages, overhangs and
holes beside section boundaries. Report wall time and CPU per level. Use the accepted local
rule described in [the cave plan](PLAN_GLOBAL_CAVE_CLASSIFIER.md) and G106–G115. A change in
visibility fails even if it removes more geometry.

### Phase 2 — Feed workers continuously and budget actual work

**Work in** `LodStorageThread`, `LodStore`, `LodPipeline.InstallLoadedSections`,
`LodPipelineTickBudgets`, `LodDrainBudget`, `SectionSnapshot`, `LodTerrainRenderer.ScheduleMeshJobs`
and the client tick and render callbacks.

#### 2A. Separate reading, preparation and installation

- [ ] Keep SQLite on its existing owner. Add bounded read-ahead for exact in-range rows. Let
  reads continue when the mesh queue is full, subject to independent decoded-byte, item and
  age limits. Drain reads in bounded batches so foreign decode, climate, save acknowledgements
  and persistence checkpoints still make progress. Preserve retryable misses and explicit
  failure completion for every accepted request.
- [ ] Isolate the ready local-load drain from the 50 ms tick. Pump it at a verified owning-thread
  point before mesh scheduling, including an empty renderer. Keep capture, mip, saves and
  server work on their existing cadences. If the render callback cannot legally mutate the
  world, transfer only prepared immutable results and use an owning-thread callback. Keep
  paused loading functional. Prevent double spending across tick and render callbacks.
- [ ] Start by testing the replay's maximum of eight installs and 4 MiB per frame behind a
  measured time limit. Compare with smaller windows. Stop between items when time runs out,
  admit one valid oversized first item, then yield. A slow frame earns no burst credit.
  Split unusually expensive preparation across pumps without exposing partial sections.
- [ ] Preserve source priority and correctness. A current local capture wins, remote merges
  retain their version and retry rules, and a late read cannot replace newer RAM contents.
  Separate genuinely missing demand from refreshes of held sections. Give both bounded service.
  Measure local offers and server assist independently before touching their distinct limits.

#### 2B. Resolve stable appearance once

- [ ] Profile the calls behind `ResolvePendingPalette`, variant resolution, color repair,
  tint registration, skipped runs and texture backfill. Count cache hits already provided by
  each registry. Measure cost per unique block and per entry before adding another table.
- [ ] If material, build an immutable lookup on the owning thread keyed by the live registry,
  block identity, variant and relevant policy revision. Separate stable flags and slot identities
  from per-location colors, fruit season, snow, light and capture-specific overrides. Keep
  unresolved or late entries on the existing owning-thread path. Never store an unresolved
  placeholder as a permanent answer.
- [ ] Workers may consume frozen tables and decoded arrays. Only the owning thread accesses
  live blocks, assigns slots, repairs authoritative data or publishes a section. Invalidate
  on world, assets, atlas, texture mode or applicable policy changes. Retain first-reveal tint
  readiness and existing fallbacks for unknown codes and older blobs.

#### 2C. Separate frame cost from retained memory

- [ ] Replace the single per-frame charge for all referenced arrays with two limits. Budget
  elapsed preparation time and newly copied bytes per frame. Bound total outstanding retained
  storage across queued, executing and completed work, including reservations and pooled arrays.
  Track shared backing storage once over its actual lifetime, or start conservatively with a
  separate measured retention ceiling. Preserve room for one valid progress item.
- [ ] Compare 2, 8 and 16 MiB equivalent preparation windows with four starts per frame while
  holding the time limit constant. Measure how often time, bytes, count or worker pressure
  stopped progress. Choose the smallest window that keeps workers supplied without hitches.
- [ ] Test sharing immutable neighbor inputs by section and revision. Distinguish self, edge
  and diagonal requirements, leaf and slab policy, seasonal resolver, texture revision and
  snow state. Reuse only equivalent data. Shared runs must remain immutable for the job
  lifetime. Copy mutable masks and palette fields. Bound reuse by bytes and age. Release
  references on success, stale rejection, error, cancellation and teardown.

**Exit.** Exercise `DrainBudgetChecks`, `StoreChecks`, `RemoteKeyChecks`, `SectionMergeChecks`,
`SectionSyncChecks`, `ServerAssistChecks`, `TintReadinessChecks`, `TextureSlotBackfillChecks`
and `PoolingChecks`. Inject slow reads, large rows, a full output queue, concurrent capture,
pause/resume and world changes. Prove bounded in-flight memory, eventual installation, normal
save progress and unchanged server settings. Keep phases 2A–2C independently reversible.

### Phase 3 — Build neighborhoods once and reject superseded work

**Work in** `LodRadialDemandPlanner`, `LodRenderDirtyScheduler`, `LodWorld.InstallLoaded`,
`LodWorker.MeshLoop`, and the renderer’s scheduling, arrival and publication paths.

- [ ] First reproduce the arrival race. Schedule A without B, install B while A is building,
  then publish A. Currently the missing-side record is set on publication, while the arrival
  callback checks the live record. A callback can therefore precede registration. Test both
  arrival orders, replacement of a live A, eviction, failed B and simultaneous edge edits.
- [ ] Track missing sides and relevant neighbor revisions from snapshot to publication.
  Recheck them before committing. A newly available dependency must either be incorporated
  or leave one explicit repair. A change that makes the result stale retains the old live
  geometry and the latest dirty obligation. Cover diagonal effects on cave classification
  without invalidating every neighbor for unrelated edits.
- [ ] Prefetch the four same-level sides already required by the selected work. Coalesce
  duplicate keys across both planners and normal demand. Start with the replay's bounded
  read window of 48 as an experiment. Limit speculative bytes separately. Do not recursively
  pull in neighbors outside the demand set. Test diagonal prefetch only when measured useful.
- [ ] Let ready work overtake a job whose sides are due soon. Compare immediate construction,
  a two-frame delay and early wake on arrival with a 100 ms maximum measured from the first
  deferral. Keep initial coarse coverage moving. Do not wait for nonexistent or terminal
  rows. Do not renew the deadline after each change. Preserve frontier and water repair rules.
- [ ] Coalesce pending section and edge changes to the newest required revision. Check a
  thread-safe cancellation or generation token before expensive CPU work. Retain the final
  world, texture and render-revision checks. A canceled or faulted job must return a terminal
  outcome to its owner so it can release the matching slot and reschedule any remaining work.
  Never let an old completion clear a newer job for the same key.

**Exit.** Count builds per useful section, repairs per edge, stale work by stage and pending
repairs after settling. Require convergence on a static cache and under continuous snow or
edit traffic. Check ocean walls, shoreline gaps, cliff faces, diagonals and cave borders.
If prefetch increases stale builds, retain the publication fix and narrow or disable read-ahead.

### Phase 4 — Scale demand, workers and uploads together

**Work in** `LodRadialDemandPlanner.Pump`, `LodWorker`, `LodTerrainRenderer.PlanRadialDemand`,
`ScheduleMeshJobs`, `UploadFinishedMeshes` and the GPU publication coordinator.

- [ ] Measure each change in isolation. The present inner planner has 24 outstanding slots
  and six starts per frame. The outer planner has eight and two. Compare 24/6 outward while
  preserving the inner reservation, then a shared pool with minimum service in all eight
  directions. Let idle capacity transfer between bands. Bound total work by queued bytes,
  age and downstream capacity. Verify that one slow row cannot block all sectors indefinitely.
- [ ] Profile planner rebuilds on movement and large manifest deltas. If material, index only
  changed regions, reuse sorted candidates and advance per-sector cursors. Retain exact-row
  filtering, detail-policy invalidation and complete coverage after a jump. Avoid sustained
  per-frame scans of the full explored world.
- [ ] Compare four, six and eight active mesh workers. On the 16-logical-processor test machine,
  an earlier prototype on 303 sections reached 159–160, 238–249 and 290–302 sections/s
  respectively. Twelve reached 316–340 with more workspace pressure. These were isolated
  throughput runs. Start low on small CPUs. Grow only during sustained ready backlog with
  spare frame, CPU and memory capacity. Park workers with hysteresis during recovery and
  steady play. Bound thread-local cave workspaces and result buffers before activating more.
- [ ] Tune job starts and upload count separately. The current four uploads per frame give a
  ceiling of 120/s at 30 FPS or 240/s at 60 FPS. Compare up to eight starts and uploads only
  after measuring the existing 1 ms preparation and 2 ms upload limits. Price actual packed
  bytes, expanded water, the water mirror, arena allocation and deferred disposal. Test a
  32 MiB snapshot window and 40/12 outward demand as a high-throughput experiment only.
- [ ] Coordinate a single frame allowance across installation, scheduling and upload. Use
  sustained spare time, measured costs, oldest waiting work and queue pressure. Reduce
  speculative reads and worker activation when results accumulate. Preserve a small progress
  allowance for required work. No GL calls on workers, blocking readbacks, relaxed arena
  ceilings or publication of half an opaque/water replacement.

**Exit.** Compare capped, uncapped and integrated server runs. Keep the smallest stable setting
near peak useful throughput. Verify `GpuRendererChecks`, `PoolingChecks` and overload recovery.
On a slow GPU or small CPU, memory and frame times must recover when the backlog drains.
A regression with extra workers should be reversible independently of upload pacing.

### Phase 5 — Reach final detail sooner during joins and travel

#### 5A. Reprioritize after movement

- [ ] Detect a large displacement from loss of overlap with the active demand region. Track
  a demand generation independent of the world epoch and content revisions. Rebuild destination
  priorities immediately and reuse overlapping resident, decoded and in-flight work.
- [ ] Drop obsolete speculative work before issuing reads or starting meshes. For accepted
  reads retain completion bookkeeping and discard or reuse the result safely. Keep legitimate
  edits, persistence, parent propagation and network acknowledgements intact. Preserve normal
  distance and age eviction. Check rapid A–B–A jumps and teleport while queues are saturated.
- [ ] For sustained movement, experiment with a small velocity-based read-ahead allowance
  bounded by speed, measured lead time and cache availability. Reduce it on turns and stops.
  Keep orientation independent of demand eligibility. Reserve the under-player foundation,
  rear sectors and near-vanilla handoff even during fast flight.

#### 5B. Replace intermediate levels only with proven coverage

A and B contain 429 and 456 rows above the final target respectively. Some hold the landscape
together during refinement. The current `UncoveredVisibleChildren` checks immediate children.
Removing intermediate requests alone can keep a parent on screen indefinitely or expose holes.

- [ ] Keep today's full refinement path as the control. First test reordering within the
  current hierarchy. Get a coarse panorama established with exact available rows, then prioritize
  groups of final-detail descendants that can retire an entire coarse quarter soonest.
- [ ] Prototype a conservative coverage proof for each parent quarter. Track the exact required
  footprint and the complete, current descendant geometry available to replace it. Account for
  partial captures, real gaps, withheld opaque geometry, water-only areas, mixed water and land,
  vanilla ownership and the actual range edge. A synthetic ancestor, mere residency, a failed
  row or a culled draw cannot prove coverage. Keep Farseer ground coverage semantics separate.
- [ ] Start with a shadow comparison against current traversal. When a whole replacement group
  is ready, switch that quarter in one frame. Keep the old parent live until then. Revoke a
  proof when an input changes, a mesh is evicted, the detail policy moves or an upload fails.
  Preflight replacement capacity. If limits prevent a safe switch, request the necessary
  intermediate level and continue the established traversal.
- [ ] Compare full waves, selective bridges and roots plus target rows. Use selective bridges
  for missing data, slow descendants, mixed detail boundaries, sparse coastlines or prolonged
  coarse exposure. Never hold a coarse quarter forever waiting for an impossible descendant.
  Validate the terrain handoff first. Keep the vanilla readiness mask and water clipping
  contract intact. Avoid changing ownership rules as a side effect of scheduling.

**Exit.** Run `RadialDemandChecks`, `RenderDirtySchedulerChecks`, `StandInChecks`,
`ResidencyChecks`, `GpuRendererChecks` and water checks. Add fixtures for a missing middle
level, sparse trees, an empty child, a delayed fourth sibling, a deep cave below a surface,
a mixed shoreline, a turn mid-swap and arena refusal. Check G5, G8, G92–G94, G215, G269–G272
and G316–G317. Require owner confirmation of smooth transitions without holes, double surfaces,
color flashes or surprise coarsening. If direct descent fails, retain ordinary waves with the
earlier throughput improvements. Close ordinary loading with restore disabled before Phase 6.

### Phase 6 — Restore finished geometry on return visits

**Purpose.** Reuse a previous location's finished CPU geometry while the regular system handles
misses and updates. The authoritative terrain database remains sufficient to render the world.
Deletion, corruption or disabling of the optional cache must leave ordinary loading functional.

1. **Measure the opportunity.** Record which sections at departure are reusable on the next
   visit. Start with the last surrounding panorama, including near L0 and necessary fallback
   parents. Prioritize the target rows. In A they accounted for about 96 MiB of the 151 MiB
   raw geometry. The isolated 24–32 ms read of a freshly written file measured OS-warm array
   transfer only. Price metadata, cold reads, validation, remapping, decompression, uploads,
   peak memory and extra writes separately before choosing compression or a storage cap.
2. **Define durable identity first.** Scope entries to the exact world and cache lineage,
   section key, source content and relevant neighboring dependencies including missing sides.
   Include mesh format and algorithm versions, applicable detail and geometry settings,
   block policy, resource changes, seasonal and snow inputs and lighting dependencies.
   Store stable material identities for tint and atlas rebinding or reject incompatible
   entries. Session-local slot numbers, world epochs and render revisions cannot prove
   freshness across launches. Client `ModifiedMs` uses `Environment.TickCount64`. It cannot
   establish cross-session identity either.
3. **Make validation cheaper than rebuilding.** Prototype content fingerprints tied to durable
   source rows and their dependencies. Confirm a save acknowledgement for the matching revision
   before making its geometry eligible for future sessions. Reject anything that cannot be
   proven current, including an unclean shutdown with uncertain source identity. Compare a
   small validated index against hashing source blobs on demand. If the index would alter
   canonical storage semantics, review [wire history](../WIRE_HISTORY.md) and design that
   compatibility change separately. Measure hit rate after validation before funding uploads.
4. **Capture without GPU readback.** After successful publication, retain only the valid CPU
   ranges needed by a bounded background writer before pooled buffers are returned. Use
   explicit ownership or bounded copies. Save clustered opaque quads, cluster descriptors,
   water geometry, heights, coverage, edge assumptions, shadow tops and the information needed
   to restore lighting, appearance and dependent fields. Audit any consumer that still needs
   a resident section. Never serialize GL handles or pointers. Drop optional writes first
   under pressure. Never delay a frame, checkpoint or exit waiting for the cache to finish.
5. **Use disposable, bounded storage.** Give the side file an independent format identifier,
   checked sizes, offsets, counts, integrity checks and a crash-safe manifest committed after
   its payload. Reject malformed data before allocation or GPU use. Keep the previous complete
   generation until the replacement is safe. Handle disk full, interrupted writes and read-only
   profiles. Enforce per-world and total limits. Trim optional entries only. Decide retention,
   player controls and defaults with the owner after measuring real storage costs.
6. **Restore during existing loading time.** Once world identity is known, read and validate
   the last-location index asynchronously. Reconcile it with the actual camera and current
   settings. Stage likely hits before control returns where possible. Do not extend the loading
   screen to finish optional work. Use the Phase 4 upload budget and the ordinary complete
   publication path. Recheck current world, demand and revisions before committing. Live
   captures or newer results win. Keep normal priority for urgent misses, provide a bounded
   timeout, and release duplicate work exactly once.
7. **Prove value and reversibility.** Test full hit, partial hit, new location, changed assets,
   calendar jump, server edits, changed settings, old format, truncation, failed upload, disk
   pressure, world switch mid-read and return after a crash. Compare selected geometry and
   appearance with a fresh ordinary build. Measure first controllable frame, 95% coverage,
   rejected hits by reason, disk footprint, writes and exit time. Disable restore and repeat
   ordinary loading. Consider multiple frequent destinations only after last-location reuse
   earns its cost.

## 5. Release and verification checklist

| Scenario | Required evidence |
|---|---|
| Stationary warm join and ordinary teleport to an explored destination | Matched before/after timings with restore disabled, sector coverage, near reserve and long-frame counts |
| Immediate 180-degree turn, flight, repeated jumps and return | No view-triggered loading, stranded work, eviction storm or starvation behind the player |
| Singleplayer with active import, live edits, pause and seasonal change | Useful foreground progress, newest data wins, save and mip queues drain, correct snow and tint |
| Client-only server, assisted server, slow or missing rows | Missing terrain distinguished from slow refinement, retries bounded, held merges and sync still converge |
| Ocean, cliff, deep tunnel, dense forest, ice, slabs, water boundary and partial exploration | Paired owner views during refinement and at rest, no new edge walls, gaps, flashes or loss of detail |
| Small CPU, busy GPU, repeated joins and world changes | Bounded RAM and GPU residency, no cross-world results, pooled storage returned, no persistent slowdown |
| Return cache enabled, disabled and invalid | Older or incomplete entries safely miss, ordinary progress continues, improved time from join to usable view |

For each independent implementation step, record the baseline, change, scenario, timing range,
worst frame, peak memory, correctness results and decision to keep or revert. Run the Release
checks against the compatibility install and current build install, with the latter last. Use
the [repository testing instructions](../../README.md) and existing build process for playable
checkpoints. Preserve assist protocol 1, section format 5 and database schema 6 throughout the
ordinary loading work. No new graphics quality preset, network requirement or public release
is part of this plan.

**First implementation task.** Establish the Phase 1 coverage and timing baseline and bring
the offline differential test into the checks project. Land each CPU shortcut behind that test.
The first integrated comparison should then add the independent load drain and snapshot
accounting changes before concluding whether the faster mesher improves the player's wait.

## 6. Review revisions (2026-12-15 · Approved)

Agreed after source-traced review against `766a2bb` before implementation began. These revisions
supersede the phase order and scope boundaries above while preserving the original analysis:

1. **Step 0 — Fix three existing correctness bugs first (standalone dev build with check fixtures):**
   - **Publication-time seam recheck:** When publishing a mesh whose `AssumedCoveredSides` is
     non-zero, clear any side bit whose neighbor is already resident in RAM and, if any bit was
     cleared, queue one dirty repair for that section. Preserve the invariant that every stored
     missing-side bit refers to a neighbor not in RAM at publication time.
   - **Terminal outcome for faulted mesh jobs:** Make `LodWorker.MeshLoop` publish a job-scoped
     terminal failure `MeshResult` when `LodMesher.BuildMesh` throws (matching `MipLoop`), so a
     faulted job never strands its key permanently in `meshJobInFlight`. Bound retries for
     persistent faults and guard against an old completion clearing a newer job for the same key.
   - **Gate load-repair side effects on adoption:** Return `bool` from `LodWorld.InstallLoaded`
     so `LodPipeline.InstallLoadedSections` only increments `PaletteEntriesRepaired` and calls
     `World.MarkChanged` when the loaded section was actually adopted into RAM (not discarded
     because newer live data won).
2. **Step 1 — Lean baseline instrumentation and offline differential harness:**
   - Extend existing counters with per-drain stop reasons (time, bytes, item count, queue),
     4 Hz live selected coverage against the settled set, a frozen starting baseline-policy
     footprint in 32-block cells (catching coverage regressions without running a second full
     traversal at runtime), and frame-time overrun counts alongside `.dlhitch` GC pauses.
   - Port the offline differential mesher harness into `tests/VintageHorizons.Checks` (comparing
     cave fill masks and full mesh outputs) and place coast, water-only, withheld-opaque,
     missing-middle and vanilla-handoff cell fixtures in the fast checks suite.
   - Gate micro-steps on offline checks and the differential harness; run owner-approved in-game
     comparisons at phase boundaries.
3. **Step 2 — Feed the existing workers before rewriting the mesher:**
   - Profile Phase 2B (`Reclassify`, `RemoveRunsWithFlag`, `RepairUncoloredPalette`), then test
     a higher client install byte cap on the existing 50 ms tick under the 2 ms time cap first.
     Move installs onto rendered frames only if the 20 Hz tick cadence still binds — and if so,
     introduce the shared per-frame time allowance immediately with 2A (protecting 144 FPS) and
     verify early-join (`prog == null`) and pause behavior.
   - Split `MeshSnapshotMaxBytesPerFrame` into a per-frame copy/time budget and a separate total
     retained-bytes ceiling (converting `PendingMeshBytes`/`PendingMeshResultBytes` to atomic
     counters when polled per frame). Defer cross-job neighbor snapshot caching unless copied
     bytes remain material.
   - Drain stale/wrong-epoch mesh results under a separate bounded zero-GPU cleanup loop in
     `UploadFinishedMeshes` so discarded work does not consume GPU upload slots or bytes.
   - Add per-pass read batching and both byte and item backpressure caps on `LodStorageThread`
     (`loadResults`), waking the storage thread when consumption frees capacity and keeping
     foreign, climate, save and oversized-row progress intact.
4. **Step 3 — Land Phase 1 CPU construction shortcuts individually behind the differential harness:**
   - Occupancy span/bitset fills, ordinary-side conservative bounds, bulk sky daylight seeding,
     directional sweep truncation and 64-height bitset through-rays — each verified for zero
     difference on both the cave fill mask and final mesh output.
5. **Step 4 — Cancellation, in-range side ordering and fixed-limit scaling:**
   - Volatile `Superseded` check on in-flight `MeshJob` before cave culling and meshing.
   - Treat Phase 3 "prefetch" strictly as reordering existing in-range demand (prioritizing sides
     of active jobs without pulling out-of-range rings). Accept late diagonal arrivals as
     culling-only after adding a late-diagonal cave check fixture.
   - Tune fixed limits one at a time: bounded wave look-ahead past a slow item in the radial
     planner, fixed worker cap `clamp(ProcessorCount - 4, 1, 6)` tested alongside an active
     sweep (deferring dynamic parking with hysteresis), and upload count/byte limits.
6. **Step 5 — Travel and safe hierarchy ordering; defer 5B direct descent and cut Phase 6:**
   - Evaluate Phase 5A (saturated A–B–A teleport cleanup) and prioritize the last immediate child
     needed to retire a coarse quarter within the existing handoff.
   - **Deferred / cut from this pass:** Phase 5B direct descent (coverage proof + atomic
     multi-child quarter swap) and Phase 6 (finished-geometry side cache). Revisit either only as
     a separate owner-approved plan if measured post-Step-4 ordinary loading still misses the
     5–10 s target.

## 7. Completion ledger (2026-12-15 · Session 159)

All approved Section 6 steps were implemented, verified on Vintage Story `1.22.0` and `1.22.7`
(`111,011` assertions, `0` failures on `0.5.5-dev.17`), 4-AI reviewed, and owner-tested live:

- **Step 0 (`0.5.5-dev.9`, `8ef2388`):** Publication-time seam recheck, terminal faulted mesh jobs
  with bounded retries and job-ID release, and adoption-gated load repairs.
- **Step 1 (`0.5.5-dev.10`, `177c58f`):** Baseline loading telemetry (`LodDrainStopStats`, 4 Hz
  selected coverage, frozen baseline cell footprint), `LoadingDifferentialChecks` (11 golden
  SHA-256 digests), and `MeshField` CLI. Baseline stationary join: `3.6 s` first mesh, `80.2 s` to
  `1,200` meshes.
- **Step 2 (`0.5.5-dev.11`, `024bdfd`):** Fed existing workers (`4 MiB` install cap, split copy vs
  `64 MiB` retained ceiling, bounded zero-GPU upload discard drain, bounded storage read-ahead).
- **Step 3 (`0.5.5-dev.12`, `c5a1121`):** Zero-diff Phase 1 cave-cull and mesher CPU shortcuts
  (`3.78×` L0 / `5.58×` L1 on 384 real-cache sections) + Frame-1 `(0,0,0)` `CameraPos` sync guard.
- **Step 4 (`0.5.5-dev.13`, `0c3a744`):** Cooperative `MeshCancellation`, in-sector cardinal side
  priority, 100 ms soft-preference ready-overtake, 150 ms 1-wave look-ahead with 2-slot reserve,
  shared `32/8` planner capacity transfer, and 6-worker / 6-schedule scaling (`1,200` meshes in
  `23.8 s`).
- **Phase 2A/2B (`0.5.5-dev.14`, `ffcb3b8`):** `LodBlockClassificationCache` (`99.27%` hit rate),
  `TintSlotOf` caching, and per-frame `PumpReadyLoadInstalls` (`1 ms / 4 MiB / 8 items`,
  cold-item-only-first, shared `3 ms` ceiling with overrun skip debt, `0/0/0` game tick hitches,
  `loadQ peak` `16.5 → 7.2 MiB`).
- **Seam-repair elimination (`0.5.5-dev.15`, `b1ed07e`):** Admission-time async self-reads,
  single-trip `RenderDirty.Restore(best)`, and decoupled bounded local cardinal side RAM
  pre-loading (`PumpSidePreloads`). Live stationary join (11,689 cached sections): seam repairs
  `1,919 → 174` (**-90.9%**), replacements `1,713 → 176` (**-89.7%**), builds/unique section
  `2.30× → 1.13×`, `first / 100 / 300 / 600 / 1,200` meshes **`2.4 / 5.4 / 9.0 / 14.4 / 18.0 s`**
  (**4.5× faster**), `any 50%` `2.5 s`, `target 100%` **`19.5 s`**, `0/0/0` tick hitches, `0`
  settled GC pauses `≥ 10 ms`.
- **Step 5 / Phase 5A (`0.5.5-dev.16` `59c52f3`, `0.5.5-dev.17` `5c02bac`):** Saturated A–B–A
  teleport cleanup with uninterpolated `Entity.Pos` + consecutive `≥ 64`-block jump-burst
  detection (`dev.17`), `RequiredLoads` ownership (`EnsureResident` + centralized `ReleaseInFlight`
  + monotonic `RequestId`), pre-palette `CancelLoaded` discard, cooperative travel mesh
  cancellation, and zero-GPU pre-upload rejection preserving live repairs. Live A–B–A–B–A run
  (12,429 sections, four 2,100-block `/tp` jumps): `4/4` jumps detected on the jump frame
  (`cancelled 18` jobs + `1` pre-upload reject on the first saturated jump, `1,200` meshes
  `21.2 → 19.3 s`, `0` queued storage reads, `0/0/0` tick hitches, `0` errors).
- **Deferred:** Piece D quarter-completion ordering, cold block-classification pre-warm study,
  Phase 5B direct descent, and Phase 6 finished-geometry return cache.

For the proposed next round of measurements, startup compilation and worker-count tests,
see [Faster cached joins after Session 159](PLAN_FASTER_CACHED_JOINS.md).
