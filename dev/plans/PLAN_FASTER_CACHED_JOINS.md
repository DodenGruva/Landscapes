# Faster cached joins after Session 159

**Proposed implementation plan · 2026-12-15 · Baseline 0.5.5-dev.17 (`5c02bac`)**

**Goal.** On the reference PC, show 95% of the available panorama at its intended detail
within **5–10 seconds** of starting the mod's join work. Keep nearby ground sharp, avoid
visible holes and preserve smooth movement after loading. Ten seconds is the first acceptance
threshold. Five seconds is a stretch goal.

**First decision.** Measure the full view, then test whether compiling the busiest terrain
routines at full speed on first use removes the early slowdown. Keep six mesh workers for
that comparison. Test eight separately if the remaining wait is still in construction.
Stop when the player goal and the quality checks pass.

This follows [Session 159](../sessions/SESSION_159.md) and the
[original loading plan](PLAN_TERRAIN_LOADING_AND_REFINEMENT.md). Its approved steps remain
in place. The experiments below are proposals. The larger changes in section 6 each need
their own approval. Keep protocol 1, blob 5, schema 6, saved settings and the game's startup
files unchanged throughout the initial work.

## 1. Evidence and uncertainty

The last comparable stationary join was **dev.15**, with 11,689 cached sections and a
32,768-block reach. First draw was 2.4 s, 600 meshes took 14.4 s, 1,200 took 18.0 s and
both 95% and 100% of the measured target arrived at 19.5 s. The first unpaused camera
frame was at 0.9 s. Dev.17's 19.3 s to 1,200 included teleports in another world.
Establish a fresh stationary control on current code before attributing any gain.

The follow-up probe used a closed copy of the first world's cache, the logged camera,
1080 rendered rows, 60° FOV and thresholds 928 / 1248 / 2496 / 4992 / 9984 / 19968.
It found the same 1,579 sections and 57,150 target cells within the old measurement radius.
Each trial started a fresh Release process with server GC, predecoded snapshots, available
neighbors, clustered packed output, cave reach 64 and surface slabs at L0.

| Offline construction of 1,579 sections | Workers | Median | Range over three runs |
|---|---:|---:|---:|
| Current code with simulated startup activity | 6 | 15.424 s | 15.259–15.431 s |
| Targeted immediate optimization with the same activity | 6 | 9.362 s | 9.357–9.418 s |
| Same optimized code with two more workers | 8 | 7.551 s | 7.489–7.643 s |

In a quiet single pair, six workers took 6.798 s and 6.869 s respectively. The benefit appears
specific to startup. The probe first called a different trivial method roughly every 31 ms
for up to 12 s. Under that load, the compiler trace showed `CollectSide` still running its
initial version at 12 s and optimized by 12.58 s. The candidate used optimized code from
the first observation. [The .NET runtime](https://github.com/dotnet/runtime/blob/v10.0.0/src/coreclr/vm/tieredcompilation.cpp)
can extend the delay before it counts calls while new methods are arriving.
**The game's actual compilation timeline remains unknown.**

The offline timer excluded roughly 1.6 s of reading, decoding and basic snapshot preparation.
Live registry resolution, textures and plants, variable neighbor arrival, repairs, uploads,
drawing and competition with the integrated server also need live measurement. These stages
overlap. Do not add their isolated times or subtract the offline gain from 19.5 s to predict
a join. The prototype matched all 1,579 combined cave and mesh digests and passed 472 focused
assertions. Repeat those checks on the actual implementation.

## 2. Establish a fair control

### 2.1 Measure the whole panorama

Work in `LodLoadingTelemetry`, `LodTerrainRenderer.FreezeLoadingFootprint`,
`SampleLoadingCoverage`, `LodRadialDemandPlanner` and `LoadingTelemetryChecks`.

- [ ] Use the same effective range as `PlanRadialDemand`. Today measurement clamps to
  16,384 blocks and substitutes 8,192 for an uncapped setting. The planner uses 32,768
  for uncapped demand. Share the range calculation and emit configured and measured radii.
  Keep a 16,384-block comparison from the same sample when the view extends farther.
- [ ] Preserve the original reference set at the first valid camera. Count exact available
  rows at the wanted level in 32-block cells, with circular clipping, quarter masks and
  one count per cell. Keep stand-ins, synthetic ancestors and previews out of target credit.
  Record ground, water-only, withheld ground, vanilla overlap, gaps and later arrivals
  separately. Validate the footprint against a fully ready offline traversal, including
  missing intermediate rows. Explain discrepancies before timing a candidate.
- [ ] Retain the existing pre-vanilla-clip series for comparison. Also report near L0 outside
  vanilla, L0 reserve beneath vanilla, each populated sector and the full circle. Use
  instantaneous selected coverage for 95%. Report first crossing, the start of the first
  uninterrupted second at or above 95%, last eligible cell and final stable selection
  with queues empty. A drop below 95% restarts the one-second check. Report incomplete
  runs and zero eligible cells explicitly. Separate the retrospective settled footprint
  from the frozen one. The historic 2.5 s to half coverage used the settled subset.
- [ ] Bound the sampling cost. A dense square at 32,768 has 2,049² cells. Eight bitsets and
  two 16-bit stamp arrays alone approach 20 MiB. Start with a benchmark-only full-range
  mode at 4 Hz. Build the reference from immutable keys off the frame path if necessary.
  Prefer sparse tiles or pooled buffers if dense clears or allocation add long frames.
  Keep the original clock while preparing the reference, capture early samples and flag
  missing samples. Reject old-world results and release buffers on completion, timeout,
  leave and reset. No GPU readback.
- [ ] Test capped, uncapped and small ranges, negative coordinates, ring edges, a far-only
  target beyond 16,384, holes, overlapping levels, water, withheld parents, empty sets,
  camera placeholders, threshold regression, timeout and a second world. Reproduce 57,150
  inner target cells with the matching seed. An offline count at the rounded logged pose
  found about 126,874 across the full range. Recompute at the exact pose before pinning it.

### 2.2 Find where each second goes

- [ ] Preserve the existing start at `LoadingTelemetry.Begin` before cache open. Log the
  external join request separately, plus cache open, first usable camera, first unpaused
  frame, first actual draw and control when observable. Label the unpaused proxy accurately.
  Report elapsed time both from join work and after control. Reject a win that shifts the
  wait onto the loading screen.
- [ ] Add bounded 250 ms summaries through convergence in `LodWorker`, `LodPipeline`,
  `LodStorageThread` and the renderer. Capture read, decode, install, snapshot, queue wait,
  cave, remaining mesh work, publication and selection. Track completions by level,
  unique builds, replacements, repairs, cancellations, oldest queue age and high-water
  bytes. Record worker busy time per interval, including work spanning interval boundaries.
  Split the scheduler's combined backlog counter into pending-job and retained-byte stops.
- [ ] Count cold and warm install costs separately, including overrun debt and worker idle
  time while waiting for installation. A cold yield means a later item waited for a fresh
  frame. It cannot tell us how many milliseconds were lost. Separate travel discards.
- [ ] Use worker-local counters and monotonic timestamps. Aggregate outside hot loops and
  log summaries through the existing detail logger. Keep per-key traces opt-in, bounded
  and keyed by world epoch, job or read attempt and section. Compare instrumentation off
  and on before accepting the control. Keep identical instrumentation in every timed build.

**Exit.** A fresh reference join has a verified denominator, a repeatable timing range and
a breakdown that distinguishes busy workers from workers waiting for input or publication.
Use the test procedure in section 7 for every live comparison.

## 3. Test immediate optimization with six workers

### 3.1 Make the experiment reproducible

- [ ] Extend the opt-in [MeshField harness](../../tests/VintageHorizons.Checks/MeshField.cs)
  with a pose, reach, detail policy and fresh-process startup workload. Keep the existing
  ordered row-limit and digest commands working. Accept a closed client cache, copy it
  before reading and keep private databases, coordinates and logs out of source control.
- [ ] Reproduce the probe's order by sorting eligible rows by wave, then nearest distance,
  with stable ties. Build each selected row once with selected neighbors. Use dedicated
  below-normal threads, pooled outputs and zero warmup. Time preparation separately.
  Also test partial neighborhoods and the real planner order. Distinguish job starts,
  worker finishes, first publications and actual coverage in all reports.
- [ ] Run the quiet control and simulated first calls from section 1 in separate processes.
  Keep the synthetic workload confined to tests. Record runtime version, GC mode, CPU
  count, thread count, wall time, CPU time, allocation and section counts. Run one separate
  diagnostic pass with method compilation events for `CollectSide` and the sightline sweeps.
  Check for delayed optimization during an isolated live join if tracing is available.
  Keep compiler output and tracing out of scored runs. If tracing is unavailable, judge
  the paired change by live timings and leave the cause unconfirmed.

### 3.2 Reproduce the successful candidate

Apply `MethodImplOptions.AggressiveOptimization` only at the following 24 sites in the
first experimental variant. This inventory is sufficient to reconstruct the local prototype.
Keep method bodies, comparisons, ordering, flags, masks and output formats identical.

| File | Sites |
|---|---|
| `LodCaveCull.cs` | Local functions `ScanLine`, `Sweep`, `SweepThroughWindow` and method `RebuildColumn` |
| `LodMesher.cs` | `EmitHorizontalGreedy`, `EmitVerticalMerged` and both corresponding `faces.Sort` comparison lambdas |
| `LodMesher.cs` | `UnderWater`, `WetTop`, `HoldsHalf`, `HoldsSeeThrough`, `TopHalf`, `IsSurfaceHalfRun` |
| `LodMesher.cs` | `CollectSide`, `CollectSideWithCaveCoverage`, `FillCovers`, `CoversWall`, `HoldsSubBlock` |
| `LodMesher.cs` | `AddQuad`, `TextureSlotFor`, `AddVert` |
| `LodPackedCluster.cs` | `LodPackedClusterBuilder.Bounds.Include` and `LodPackedClusterBuilder.Append` |
| `LodPackedQuadFormat.cs` | `Append` and `Encode` |

- [ ] Keep six workers, current thread priority, queue and upload limits, installation
  policy, view distance and all appearance settings fixed. Use separate compiled variants.
  The attribute is decided at compilation. A chat toggle in an already warm process cannot
  provide this comparison. Avoid process-wide runtime changes or a synthetic game warmup.
- [ ] Verify the emitted attributes on compiler-generated methods as well as ordinary
  methods. Avoid blanket annotation. An earlier variant including occupancy and daylight
  loops took 12.82 s in one startup probe and increased those phases' cost.
  [Microsoft's attribute reference](https://learn.microsoft.com/en-us/dotnet/api/system.runtime.compilerservices.methodimploptions?view=net-10.0)
  explains the loss of adaptive optimization and possible memory cost.
- [ ] Compare exact key sets and digests captured by the control against the candidate.
  Include cave fill masks and rebuilt runs, valid packed data, cluster bounds, water,
  shadows and ground coverage. Check pooled and unpooled outputs, missing sides and
  diagonals, and real live visuals. A mismatch blocks promotion.
- [ ] Repeat a quiet workload, an already-running world rejoin and a sustained flight.
  If warm performance or memory regresses, remove one group at a time in offline trials
  and retest the smallest useful set. Pay particular attention to first-use stalls.

**Decision.** Keep the candidate only for a repeatable player-visible improvement under
section 7. If it fails, restore the original methods and use the measured bottleneck to
choose the next experiment. Keep the measurement work independent. If six workers meet
the goal with acceptable smoothness, retain six and stop increasing CPU demand.

## 4. Test eight workers independently

Proceed when the best six-worker build still misses ten seconds and ready jobs keep the
workers occupied. Compare against that build, even if section 3 was rejected.

- [ ] Extract the mesh worker count policy from `LodWorker` into a pure tested function.
  Preserve `clamp(ProcessorCount - 4, 1, 6)` as the control. For the trial allow eight on
  the 16-logical-processor reference client through a benchmark-only override. Verify the
  actual count in the log. Keep server-only pipelines and smaller machines unchanged.
- [ ] Isolate concurrency. The renderer derives queued work from four pending jobs per
  worker, so changing six to eight also changes 24 to 32 queued jobs. Pin the trial at
  24 initially. Keep the 64 MiB retained watermark, six schedules and four uploads per
  frame. Record how the ready-overtake fallback responds to the new idle-worker threshold.
  Test a deeper queue separately only if workers run dry.
- [ ] Measure per-thread cave buffers, retained results, peak process memory, garbage
  collection, contention with capture, mip and the server sweep, shutdown and world
  changes. Exercise saturated teleport cancellation and verify exactly one terminal
  outcome and release for every accepted job. Test one, four, eight, ten, twelve and
  sixteen logical processors, explicit overrides and shutdown with work pending.
- [ ] If eight hurts frame pacing or server progress, compare seven only when the data
  warrants it. Otherwise return to six. Choose the lowest count that meets the goal.
  A single reference machine cannot establish a universal threshold. Require evidence
  on a smaller CPU before broadening the default. Leave dynamic worker parking for a
  separate proposal if startup and steady play require different counts.

## 5. Spend the remaining budget where the logs point

Try one row at a time. Repeat the same coverage and smoothness tests after each change.

| Trigger | Experiment | Reject or stop when |
|---|---|---|
| Ready sections wait behind cold appearance work while workers idle | Resolve only codes and variants from imminent demand using the existing classification cache on the owning thread. Charge time to the current install allowance, yield between items and invalidate with the existing world and asset lifecycle. | No reduction in worker starvation, worse first draw, incorrect first colors or longer frame holds |
| Completed meshes accumulate at a frame cap | Compare four, six and eight uploads within the existing 2 ms, 4 MiB and shared 3 ms ceilings. Keep the bounded discard loop and single-head progress rule. Test snapshot starts separately if six then binds. | Upload age stops improving, frame holds rise or arena pressure grows |
| A retained-byte stop coincides with idle workers | Measure unique retained arrays versus repeated estimates for shared neighbors. Test one bounded cap change only after checking peak memory. | Workers already busy or memory rises without earlier coverage |
| Repairs still consume material worker time | Separate missing in-range local sides from out-of-range, remote and live changes. Prefer already requested local sides and preserve the 100 ms limit, job identity and publication recheck. | More read amplification, delayed first coverage or increased stale work |

The stationary log had 295 cold yields and 2,383 combined backlog stops. Neither count
alone proves lost time. At 180 FPS, increasing the modeled watermark from 64 to 256 MiB
changed the optimized six-worker median from 9.50 to 9.49 s. At 30 FPS, four uploads cap
throughput at 120 per second. Even 1,579 unique uploads need at least 13.16 s at that rate.
The eight-worker replay moved from 13.53 to 9.23 s with eight uploads at 30 FPS. It omitted
real graphics calls and frame costs. Protect the elapsed-time and byte ceilings in game.

## 6. Larger options if the measured gap remains

Keep these outside the initial implementation. Start with a measured estimate of seconds
recoverable on the failing scenario and obtain approval before changing behavior.

1. **Quarter completion ordering (Piece D).** If many nearly complete parents visibly linger,
   favor the last needed immediate child among otherwise equal candidates. Preserve sector
   turns, near priority and the existing handoff. Compare stand-in quarter-frames, oldest
   wait by sector, nearby 95% and panorama 95%. Drop the preference if it starves other lanes.
2. **Direct descent (original Phase 5B).** The offline selection contained 1,130 exact
   targets. Keeping targets and roots would leave 1,143 jobs, a theoretical reduction
   of 436. The optimized eight-worker replay took 5.60 s for that subset. It assumed
   replacement coverage was free. First shadow the decision without changing draws.
   Require a complete, current, drawable replacement for every affected quarter, then
   switch atomically. Keep the old parent on missing data, withheld opaque, upload refusal,
   eviction or revision change. Test sparse coastlines, mixed detail boundaries and fast
   reversals against the [original coverage proof](PLAN_TERRAIN_LOADING_AND_REFINEMENT.md#5b-replace-intermediate-levels-only-with-proven-coverage).
3. **Finished geometry on return (original Phase 6).** If repeat visits dominate, measure
   validated reuse before writing a new cache. Include source and neighbor content, missing
   sides, appearance, season, lighting, algorithm version and material rebinding. Price
   validation, I/O and uploads. Start with a disposable last-location cache. Simulate a
   crash, corrupt data, changed assets and edits. Every rejected entry must rebuild from
   authoritative terrain. Report return visits separately from ordinary cached joins.

## 7. Verification and delivery

### Run order

| Checkpoint | Only intended difference | Compare with |
|---|---|---|
| A | Accurate coverage and bounded diagnostics, current six workers | Uninstrumented current build for measurement overhead |
| B | Immediate optimization at six workers | A |
| C, conditional | Eight workers, fixed pending limit | Best accepted six-worker build |
| D, conditional | One measured bottleneck from section 5 | Last accepted checkpoint |
| Final | Winning settings with diagnostic overhead checked | A and an ordinary play session |

- [ ] Build Release and run the full fast checks on 1.22.0 and 1.22.7, compiling on 1.22.7
  last. Include loading telemetry, differential, radial demand, dirty scheduling, travel,
  frame budgets, cave culling, meshing, slabs, ice, pooling and GPU publication. Preserve
  golden digests. Run the real-cache comparisons separately. Give each playable checkpoint
  its own next development version, verify the package, copy-install and checkpoint it
  under the repository rules. Keep earlier builds available for rollback.
- [ ] Obtain permission before each game launch. Use the isolated
  [Windows runner](../../scripts/bench-windows.ps1) with a frozen save, matching client
  and server caches, identical settings and a verified warm client cache. Adapt the
  [warm join route](../../bench/routes/warm-cache-join.txt) to the actual saved starting
  view. Its sample coordinates differ from the reference. Avoid a positioning teleport
  during measurement. Record the initial pose and denominator, cache identity, game and
  mod versions, GC mode, resolution, FOV, weather, sweep state, frame cap and worker count.
- [ ] Screen with one matched pair, then alternate order to obtain at least three fresh
  process runs per variant on the reference scenario. Use no warmup lap. Record cold
  filesystem starts separately. Keep diagnostic traces separate. Hold position through
  convergence and a settled minute. Keep timeouts as failures. If the camera moves,
  label the run as travel and repeat the stationary comparison.
- [ ] Confirm the winner at native frame rate, 144, 60 and 30 FPS. Include an active
  integrated sweep, another world, a quiet rejoin, a 180° turn, flight and a saturated
  2,100-block A–B–A teleport. Verify pause, resume, minimization and leave during loading.
  Check owner observations for visible holes, wrong colors, late sharpening and stutter.
  Use main and debug logs from client and server, plus `.dlhitch` and `.dlframe` where useful.

### Decision record for each checkpoint

Record median and range per scenario, the number of attempts and all failures. Keep the
first milestone times in seconds from join work and in seconds after control.

| Question | Required evidence |
|---|---|
| Did the view arrive sooner? | First draw, coarse 95%, nearby L0 95%, full-circle target 50/90/95/100%, sustained 95%, last eligible cell, worst sector and final stable time |
| Where did time change? | Time to 100/300/600/1,200 live meshes, worker utilization, queue ages, stop reasons, cold costs, repairs per unique build and upload bytes |
| Was play smooth? | Frame and tick p50/p95/p99/max, frames held at least 10 ms, longest freeze, GC pauses, server progress, peak memory and GPU arena use during loading and the settled minute |
| Is the result correct? | Same eligible footprint and settled coverage, matching digests, no new holes, failed publications, stranded jobs, unbounded queues or persistent travel regressions |

**Proposed pass rule.** The main score is the median time to the start of sustained
full-radius 95% on the reference stationary join. Require at most 10 s, report the tail
and retain the original near-detail and coarse-coverage goals as separate outcomes.
For an intermediate change, require an improvement larger than sampling uncertainty and
normal run-to-run variation. Repeat overlapping or noisy comparisons before deciding.
Reject systematic deterioration in responsiveness, final coverage or visual quality even
when the median improves. Report constrained hardware and return visits separately.

**Rollback.** Revert only the failed experiment to the last accepted variant. Preserve
Session 159's correctness fixes, seam repair handling, travel cancellation, frame budgets
and regression tests. If the goal remains out of reach, report the measured remaining
cost and the smallest justified next experiment.
