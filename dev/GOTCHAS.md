# Doden's Landscapes — gotchas and reversals

> Tier 1: durable traps that already cost time or are directly proven by source. Read by trigger before changing the affected system.

## Traps

### G1 — Never read the live block registry from a worker

**Trigger:** adding background deserialization, palette work, capture classification, or storage processing.

**Trap:** apparently harmless `GetBlock` calls may lazily mutate an engine dictionary. Parallel reads are therefore not guaranteed to be read-only.

**Do:** retain block codes off-thread and resolve ids, flags, and tint slots on the owning game thread before publishing a section.

### G2 — A background database does not help if the main thread scans its whole index every tick

**Trigger:** changing local server-cache discovery or remote manifests.

**Trap:** 0.2.1 reduced `PumpLocalOffers` from twice per frame to once per second, but it still runs a full `SELECT Detail, SX, SZ FROM Section` on the game thread. The network path also re-enumerates the complete remote key set each tick. Cost grows with explored history even when nothing changed.

**Do:** discover keys off-thread at a coarse cadence and publish only deltas. Apply each manifest chunk once.

**Found:** source-traced performance review, Session 1.

### G3 — An item count is not a frame-time budget

**Trigger:** adding `PerTick`, `PerFrame`, or queue-drain limits.

**Trap:** one section may mean a tiny palette or hundreds of kilobytes of runs; one mesh may mean one upload or two large GPU buffers. Fixed item counts cannot bound latency.

**Do:** measure elapsed time and bytes in addition to items, stop when the frame/tick allowance is spent, and resume later.

**Implemented:** Session 20 applies job-boundary time/retained-byte limits to mesh
snapshots and result-boundary time/upload-byte limits to GPU work. The first item still
progresses, frame-local budget state is allocation-free, and old GPU resources survive
until a complete replacement is live.

### G4 — Once-per-second rate limits create once-per-second stutters

**Trigger:** implementing server sweep, generation, assist serving, or any token bucket.

**Trap:** issuing an entire per-second allowance in one callback creates periodic CPU, I/O, callback, and allocation bursts. Integrated singleplayer puts those bursts in the same process as rendering.

**Do:** accumulate allowance and spend it across normal ticks under an elapsed-time ceiling.

### G5 — Camera-relative far distance must not reset projection for ordinary movement

**Trigger:** changing `EffectiveFarDistance`, camera limits, mesh bounds, or eviction.

**Trap:** recomputing the farthest mesh distance relative to the camera changes the exact float while the player moves. Exact equality then makes `Reset3DProjection` run on moving frames, and the scan itself is O(mesh count).

**Do:** cache world-space bounds, compute distance in O(1), and quantize the applied far plane with hysteresis.

**Implemented:** Session 5 tracks both opaque and water footprints, grows the projection
immediately in safe 512-block steps, and requires a lower step to remain stable for five
seconds before shrinking. Preserve the separation between the continuous shader far edge
and the quantized camera projection.

### G6 — A request slot must end in success, explicit refusal, or retryable state

**Trigger:** changing local offers, server assist, load failures, queue caps, or packet drops.

**Trap:** removing a key from the wanted set without clearing `LoadsInFlight` strands it permanently. Likewise, a server that silently drops a request fills every client in-flight slot.

**Do:** model request state explicitly. Mark requested only when responsibility actually
transferred; answer server requests even when refusing. Background decoder acceptance is
transferred responsibility, not success, so retain the transport/world slot until
owning-thread publication or terminal rejection. Give bounded retries a monotonic
cooldown, or an attempt ceiling can be exhausted over consecutive ticks without spanning
the transient failure.

### G7 — Async section work needs revision validation

**Trigger:** moving mip generation, capture publication, decode, save, or mesh preparation off-thread.

**Trap:** a worker snapshot can finish after capture or another child update changed the section. Publishing it unconditionally overwrites newer truth.

**Do:** carry world identity plus section identity/revision where same-world mutation can
race, reject stale results, and requeue when a newer revision still needs work. Queue
clearing is not sufficient: an in-progress worker job may publish after the clear.

### G8 — Visibility and eviction are not the same signal

**Trigger:** adding frustum culling to quadtree traversal.

**Trap:** if invisible means unselected and unselected means evict, turning around forces reloading and remeshing the world behind the camera.

**Do:** use visibility to skip traversal/draw/request work, while residency uses its own distance and age policy.

### G9 — Keep SQLite connection ownership explicit

**Trigger:** moving local cache discovery or server blob reads off-thread.

**Trap:** moving a query delegate to a worker does not make a connection safely concurrent. Shared prepared commands and connection state can still cross threads.

**Do:** use a dedicated read-only connection owned by the reader thread, or serialize all access through one storage owner.

**Implemented:** Session 15 gives server assist a bounded, unpooled, read-only connection
created, queried, and disposed by one reader thread. Results retain player session and
request order until owning-thread packet publication.

### G10 — Shader source must remain pure ASCII

**Trigger:** editing `.vsh`, `.fsh`, or included shader comments.

**Trap:** the engine's OpenTK marshaling can truncate source when UTF-8 byte count differs from character count, producing misleading shader failures.

**Do:** keep shader bytes ASCII and preserve the static check.

### G11 — Vintage Story client tests must use the isolation scripts

**Trigger:** launching or stopping a test client/server.

**Trap:** the client uses a global named pipe. A test launch can forward its connection request into the user's already-running game even with a separate data path; broad process-name termination can kill the wrong instance.

**Do:** use `scripts/test-client.sh`, `scripts/test-server.sh`, `scripts/test-stop.sh`, or the Windows-native `scripts/bench-windows.ps1`. Preserve their private temporary directory, pidfile, and command-line checks.

### G12 — Send shutdown commands before publishing benchmark completion

**Trigger:** changing benchmark completion or Windows client/server orchestration.

**Trap:** the runner closes the client as soon as the done marker appears. A delayed `/stop` callback registered after writing the marker may never execute, leaving the isolated server alive.

**Do:** make result artifacts durable, send the graceful server command, then publish the done marker. Never compensate with broad process termination.

The Windows runner requires PowerShell 7: it uses `ConvertFrom-Json -AsHashtable` and
`Start-Process -Environment`, neither of which Windows PowerShell 5.1 supports. Keep the
explicit `#Requires` guard and invoke it through `pwsh`.

### G13 — SQLite disposal does not defeat connection pooling

**Trigger:** replacing or directly editing a SQLite fixture file and then reopening it in the same process.

**Trap:** disposing a pooled connection can return it to the pool. A later open may observe the old file handle/schema even though the path was replaced.

**Do:** set `Pooling=false` on deliberate stale-file/schema-edit connections, or explicitly clear the relevant pool before replacement.

### G14 — A tick burst cap must retain fractional rate credit

**Trigger:** converting a per-second allowance into fixed-cadence tick grants.

**Trap:** clamping all stored credit to the whole-item tick cap before spending discards
fractional overflow whenever the configured rate does not divide the tick frequency. At
20 Hz, a first implementation made an 8/s allowance run at roughly 6.7/s.

**Do:** cap the actual whole-item grant, retain less than one token of normal fractional
overflow, and discard old credit only when a delayed tick could create catch-up work.

### G15 — A byte ceiling can starve an oversized FIFO head forever

**Trigger:** adding byte or elapsed-time limits to a result queue.

**Trap:** if the oldest item is larger than the byte limit and admission is checked before
any work, every tick rejects the same item and nothing behind it can progress.

**Do:** admit at least one oldest item from a non-empty drain, record its actual/estimated
bytes, then stop before later work once a ceiling is exceeded. Track oldest age so lack of
progress remains visible.

### G16 — A queued save is not durable local data

**Trigger:** changing foreign adoption, remote fallbacks, eviction, save coalescing, or
shutdown routing.

**Trap:** clearing dirty state at snapshot enqueue lets a failed write disappear, and a
success for revision N can erase a newer mutation at N+1. Removing a foreign source at
install has the same fault: eviction can route a reload to a local row whose write is
still pending or failed. Draining only the accepted queue at close also misses dirty
revisions held back by its capacity ceiling.

**Do:** give stored state its own revision, retain dirty membership through enqueue, and
clear it only on exact successful acknowledgement. Coalesce only pending same-key
snapshots, retry failures with bounded delay, and make close alternate drain/ack/enqueue
until clean or an exact unresolved report. Retain the foreign fallback until any local row
is durably acknowledged.

**Found:** revisioned persistence hardening, Session 21.

### G17 — Vintage Story camera pitch is PI-centred

**Trigger:** changing benchmark camera control or route pitch conventions.

**Trap:** route files describe a conventional zero-degree horizon with negative angles
looking down, but Vintage Story's mouse/camera pitch is centred at PI radians and clamps
around PI/2 through 3PI/2. Passing route radians directly, or merely flipping their sign,
looks into the sky while producing plausible frame-time CSVs.

**Do:** map route pitch to `PI - routePitch`, pin both `MousePitch` and `CameraPitch`, and
visually inspect a rendered screenshot before accepting route evidence.

### G18 — Capture activity does not prove a route is uncached

**Trigger:** using a movement route to claim first-time exploration or cold-cache capture
behavior.

**Trap:** a persistent benchmark sandbox may already contain VH coverage for the whole
route. Vanilla chunks can still load and produce capture/publication work there, so active
capture telemetry does not prove the distant cache is being populated for the first time.

**Do:** record cache state as part of the scenario. For an uncached-terrain benchmark,
start from a clean isolated VH cache or verify every route coordinate is absent before
launch. Label populated-cache runs as warm-cache traversal even when recapture is active.

### G19 — A clean cache does not keep a compact route cold

**Trigger:** designing a multi-leg or multi-lap capture-frontier benchmark.

**Trap:** an empty database proves pre-launch absence, but the route immediately populates
coverage around itself. With a 256-block streaming radius, later legs of a 400-block square
substantially overlap footprints captured by earlier legs in the same run.

**Do:** account for the streaming radius. Use a long one-way trajectory, widely separated
fresh-cache legs, or reset the cache per leg. Describe the initial settled footprint and
do not label every later frame cold merely because the database started empty.

### G20 — A named stats switch may not be the only enable path

**Trigger:** measuring enabled-versus-disabled diagnostic or instrumentation overhead.

**Trap:** the unattended runner set auto-unpause, and the client treated auto-unpause as
an alias for allocation telemetry. A nominal stats-off sample would therefore still call
the per-phase GC allocation counter and could falsely report no overhead.

**Do:** source-trace every enable path before an A/B run and keep unrelated test controls
orthogonal. Here, only `VINTAGEHORIZONS_STATS=1` enables allocation sampling and continuous
stats; auto-unpause controls window-focus behavior only.

### G21 — A scenario label does not prove its precondition or completion

**Trigger:** benchmarking warm/cold joins, sweeps, transient generation, or any operation
whose work can outlive the fixed route.

**Trap:** a database file can belong to another world or contain no sections, and a route
can produce plausible frame numbers while the named server operation is still running. A
48-chunk sweep ended with a valid CSV after roughly two minutes but had reached only 10%
of its load phase. Likewise, a completed frame CSV can leave capture, mip, save, load, or
storage work outstanding; stable frames do not prove durable convergence.

**Do:** validate the active world's reported cache count, require the operation's exact
terminal state, and preserve both pre-launch state and postcondition beside the result.
For mip/persistence soaks, require a cooldown long enough for a fresh stats sample and
fail unless prerequisite capture/load work, mip obligations, unsaved state, and storage
backlog/errors have drained.

### G22 — Sweep and generation radii exclude the safety-neighbourhood probes

**Trigger:** sizing a sweep or transient-generation benchmark by configured chunk radius.

**Trap:** the configured radius describes the load/generation square. Existence probing
extends four chunks farther on every side so frontier decisions have a complete
neighbourhood. Radius 48 therefore means 11,025 probes, not 9,409, and can make an
apparently short completion scenario several minutes long.

**Do:** budget probe work as `(2 * (radius + LodColumnMap.SafeNeighbourhood) + 1)^2`, then
calibrate load/generation time separately from measured evidence.

### G23 — A joining player is not a disconnected player

**Trigger:** servicing a server-assist request queue during connection or world join.

**Trap:** the client can request sections after the assist handshake but before
`PlayerByUid` exposes it as `Playing`. The 50 ms server loop treated that transient state
as a departure, removed the bounded queue without a reply, and stranded all 16 client
request slots. A completed frame CSV hid the failure until the scenario required actual
received and installed sections.

**Do:** retain the bounded queue through transient join state. Let the server's player
disconnect event own real queue cleanup, and require transfer postconditions rather than
inferring success from a handshake or a saturated request counter.

### G24 — Graceful restart and timed termination do not prove crash recovery

**Trigger:** validating persisted asynchronous mip or save obligations across interruption.

**Trap:** graceful close runs the shutdown drain, while a fixed-delay termination can hit
a moment with no durable obligation. Even observing a flagged row can race a later clearing
write and turn the intended crash test into another clean restart.

**Do:** publish a test marker only after the flagged database write succeeds, prevent the
clearing writer from overtaking orchestration, verify the exact isolated PID before
termination, require the restart to report persisted work, and use a later fresh process
to prove the cleared state reached disk.

### G25 — A priority queue needs separate ownership of the obligation

**Trigger:** replacing whole-set nearest searches with a heap or spatial work index.

**Trap:** a removed/re-added key leaves a stale heap entry, while the nearest key may be
temporarily blocked by an in-flight mesh or reload. Treating heap removal as ownership can
either publish stale work or silently lose the newer dirty obligation. Re-ranking every
camera movement frame also recreates the original O(collection) cost under a new name.

**Do:** keep exact dirty membership separate, validate every dequeued entry, restore busy
keys without clearing membership, ingest new keys incrementally, and rebuild priorities
only at a coarse spatial/policy boundary under an explicit examination ceiling.

**Found:** render-dirty priority scheduling, Session 19.

### G26 — A value type's optional constructor is not its default constructor

**Trigger:** converting a helper class with optional constructor parameters to a struct.

**Trap:** `new Helper()` can zero-initialize a struct instead of invoking the overload that
declares only optional parameters. Reference fields that the old constructor initialized
remain null, and the failure may not appear until the second budget item uses them.

**Do:** add an explicit parameterless constructor that delegates to the intended defaults,
remove optional defaults from the parameterized overload, and check the exact production
form (`new Helper()` followed by multiple operations).

**Found:** `LodDrainBudget` runtime validation, Session 21.

### G27 — A runtime runner can deploy a stale build artifact

**Trigger:** a harness copies an existing Debug/Release output instead of building source.

**Trap:** a complete, plausible benchmark can exercise yesterday's DLL. Source-only
telemetry is then absent, but aggregate FPS and clean shutdown make the run look valid.

**Do:** build the exact configuration immediately before the run and verify a source-
specific log field or artifact freshness before accepting evidence. The Windows runner
now rejects assemblies older than project/C# inputs; preserve any stale run only as a
diagnostic, never as result evidence.

**Found:** renderer-budget runtime validation, Session 21.

### G28 — Integrated client and server test hooks share one environment

**Trigger:** using an environment-controlled storage, persistence, or interruption hook
inside integrated singleplayer.

**Trap:** client and server pipelines live in one process and inherit the same environment.
Whichever storage worker reaches a process-global marker first can appear to prove the
other database's behavior. A durable server `ApplyToParent` row therefore cannot establish
that the client cache will recover.

**Do:** scope the hook at pipeline construction, preserve the database-side identity in
the scenario, and add a check that the excluded owner cannot publish the marker.

**Found:** integrated mip interruption/recovery, Session 22.

### G29 — Progress logging is owning-thread work

**Trigger:** adding periodic progress, throughput, queue, or diagnostic messages inside a
frame-, tick-, or callback-critical path.

**Trap:** logger calls may synchronously format and publish to console/file sinks. An
every-200-sections assist notification reproduced multi-millisecond server-service tails;
correlated attribution measured 3.573 ms at that boundary while the callback's two sends
totalled 0.075 ms and no managed collection crossed the call. Rate-limited logging is
still unbounded latency when it executes inside the rate-limited work.

**Do:** accumulate counters in the critical path and report them from an existing status
command or explicitly opt-in coarse telemetry callback. Add a source or structural check
when a proven hot path must remain free of synchronous logger calls.

**Found:** server-assist tail attribution, Session 23.

### G30 — Camera-relative geometry coordinates are not stable appearance coordinates

**Trigger:** adding world-space noise, tint variation, material breakup, or another
appearance effect to camera-relative LOD geometry.

**Trap:** camera-relative positions intentionally change as the camera moves. Sampling a
noise field from those positions makes a fixed terrain point change color in flight even
though its mesh and stored color are unchanged.

**Do:** keep geometry camera-relative for projection precision, but pass a stable section
world origin and derive appearance coordinates from section-local vertices. At extreme
world coordinates, precision loss may soften cosmetic variation but must never move
geometry.

**Found:** cached-terrain color alternation, Session 24.

### G31 — View distance is not per-chunk render readiness

**Trigger:** handing cached terrain to the vanilla renderer near its configured view edge.

**Trap:** a radial cutoff cannot tell whether one replacement chunk has actually rendered.
Moving it outward opens a band while streaming lags; moving it inward leaves approximate
cached and vanilla meshes overlapping and z-fighting. Sinking or fading the cached mesh
still leaves two owners. The public `IsChunkRendered` signal is closer, but in the 1.22.5
client its counter advances during tessellation before completed mesh upload. The exact
1.22.7 trace confirms the same ordering: `ChunkDirty(NewlyLoaded)` fires earlier still,
and the public client API exposes neither the internal post-upload callback nor a
chunk-unload event for the observed removal path.

**Do:** use exclusive chunk ownership. Treat dirty/load signals as candidates, require
render-frame-separated confirmation before readiness gain, and revalidate ready cells
under a boundary-first elapsed-time/item budget so unload restores cached coverage.
Publish CPU/GPU readiness atomically, skip wholly replaced meshes, and mask only mixed
frontier sections. Keep visibility and residency separate so ownership changes do not
cause remesh thrash.

**Found:** cached/vanilla handoff investigation, Session 24. Detailed implementation plan:
`dev/plans/PLAN_CHUNK_AWARE_VANILLA_HANDOFF.md`.

### G32 — Stabilization work must not re-enter its active queue in the same frame

**Trigger:** implementing a frame-delayed readiness check, retry, debounce, or publication
confirmation inside a bounded queue drain.

**Trap:** immediately requeueing an item that is not yet old enough lets the same item be
dequeued repeatedly in one frame. It can consume the entire nominal item/time budget
without making progress and defeats the intended render-boundary delay.

**Do:** retain not-yet-eligible work in a separate fixed deferred queue, promote it only
after the required frame boundary, and track oldest age for both active and deferred work.

**Found:** vanilla-readiness shadow tracker, Session 25.

### G33 — A revalidation sweep filtered to committed state can only lose

**Trigger:** writing a bounded maintenance sweep for state that can be both gained and
lost, such as readiness, residency, or reachability.

**Trap:** filtering the sweep to cells already committed makes it a confirmation loop. It
detects loss promptly and can never detect gain, so progress depends entirely on whatever
external event happens to requeue a cell. Worse, the wasted budget looks like healthy
activity: a measured 15-second interval spent 432,744 probes re-confirming 1,727 owned
cells and none on the 1,801 cells awaiting an answer, while every counter read normally.

**Do:** sweep without a state filter and let coalescing suppress duplicates. Assert in a
runtime gate that probes actually reach non-committed cells, because a healthy-looking
probe count proves nothing about where the probes went.

**Found:** vanilla-readiness interior maintenance, Session 26.

### G34 — Gate on retained state, not on counters that reset every interval

**Trigger:** writing an automated acceptance gate against periodic telemetry.

**Trap:** rates and states fail in opposite directions. A gate on "ready transitions this
interval" failed a correct, fully settled system that had nothing left to transition, while
the same gate passed a broken one that churned continuously. Reported maxima have the
mirror problem: a single blocking engine call the code cannot preempt fails a tight maximum
that says nothing about steady-state cost.

**Do:** gate on retained state and on a percentile that reflects the steady path, report
rates and maxima as evidence, and when a defect is found, encode the specific invariant it
violated rather than only fixing the code.

**Found:** readiness convergence gate, Session 26.

### G35 — A summed world coordinate is not exact enough to own a chunk

**Trigger:** deciding which cell, chunk or region a fragment belongs to inside a shader,
from a world position built by adding a section origin to a local offset.

**Trap:** the sum is a float32. At a 512,000-block world coordinate its ulp is 0.0625, so a
fragment 0.03 blocks below a chunk boundary rounds up onto the next chunk and reads that
chunk's ownership. Nothing crashes and nothing looks obviously wrong; a sliver of ground at
chunk edges simply obeys the wrong owner, and the error grows with world size. A substring
check comparing the shader and the C# addressing passes happily, because both expressions
are written the same way - only their arithmetic differs.

**Do:** pass the section origin as an integer in cell units and add the floor of the small
local offset, which is exact. Evaluate the shader's arithmetic in the check tier against
the real addressing over a grid that includes large origins and boundary-adjacent offsets,
rather than comparing the two expressions as text.

**Found:** chunk ownership mask, Session 27.

### G36 — Renderer state measured in one world must not survive into another

**Trigger:** caching per-world render state - readiness, ownership, visibility - beside a
resource the shader samples every frame.

**Trap:** clearing the model on a world or dimension change is not enough if the GPU
resource and its "active" flag are left alone. The shader keeps sampling the old world's
data, so terrain stays suppressed using ownership measured somewhere else entirely. The
model looks correct in every log line while the pixels are wrong.

**Do:** treat the model, the GPU resource, and the flag that says the resource is
authoritative as one unit. Clear all three on the same path, and default the cleared state
to the safe direction - here, every cell returning to the cache.

**Found:** chunk ownership mask, Session 27.

### G37 — A discovery cursor that restarts on movement never reaches the frontier

**Trigger:** sweeping a camera-following window with a cursor, and resetting that cursor
whenever the window moves.

**Trap:** the cells that matter while moving are the ones the window just gained, and they
sit at the far end of the scan. Restarting the cursor on every movement means the sweep
re-covers ground it already knows and never arrives, so the state ahead of the player is
the last thing ever established. It looks correct while standing still and fails only in
motion, in proportion to speed.

**Do:** queue what the window gains at the moment it gains it, and let the cursor cover the
interior at its own pace. Budget the work by elapsed time rather than an item count chosen
against a settled view, because a count that is generous when the queue is empty is the
binding limit exactly when it is not.

**Found:** vanilla-readiness acquisition under flight speed, Session 27.

### G38 — A renderer benchmark that starts before residency settles measures nothing

**Trigger:** comparing frame rates between two renderer configurations.

**Trap:** a run whose meshes are still loading draws almost nothing and posts a large
apparent gain. One measured 536.7 FPS against a 438.6 baseline, a 22% "improvement" whose
own telemetry read zero meshes and zero selected nodes for the first three intervals.

**Do:** settle to full mesh residency before measuring, and report mesh and selected-node
counts beside the frame rate so a reader can check the comparison instead of trusting it.
Treat any large unexplained win as a measurement bug until those counts match.

**Found:** chunk ownership mask, Session 27.

### G39 — State that hides something must be re-confirmed on a clock, not by a cursor

**Trigger:** caching an expensive observation - readiness, visibility, ownership - and using
it to suppress a fallback that would otherwise draw.

**Trap:** a cursor sweeping a camera-following window is not a bound. It restarts when the
window moves, it falls behind when the camera moves faster than it scans, and either way
the ground it has not reached keeps hiding its fallback. Three separate cursor fixes each
looked correct and each left holes that outlived the movement causing them, because none of
them could state how long a wrong answer could survive.

**Do:** re-confirm the entire suppressing set on a fixed interval, and size the set so that
is affordable - here roughly 1,700 cells against a probe costing well under a microsecond.
The interval then is the staleness bound, and it holds no matter how the camera moved.
Keep the cursors for discovery, where being late costs coverage rather than correctness.

**Found:** chunk ownership mask, Session 27.

### G40 — "The engine drew this chunk" means the counter moved, not that anything was drawn

**Trigger:** using `IsChunkRendered`, or any counter the tessellator advances, to decide
that vanilla terrain now covers an area.

**Trap:** `ICoreClientAPI.IsChunkRendered` compiles to nothing more than
`ClientChunk.quantityDrawn > 0`, and `ChunkTesselatorManager.TesselateChunk` advances that
counter and returns before meshing whenever the chunk reports empty. A chunk full of air
answers exactly like a chunk full of mountain. Both facts are read from the installed
game's IL, not inferred.

**Do not** conclude from that that an empty chunk should be refused ownership *in the
tracker*. 0.3.3 did exactly that and removed ownership from the entire world in one step. The reason is the
column rule, not the flag: a column counts as owned only when all of its vertical chunks
do, every column has sky above it, and sky is legitimately empty. Roughly two of every five
probed cells that report drawn also report empty, so excluding them leaves no complete
column anywhere, `NearestIncompleteColumnBlocks` collapses to about zero, and cached
terrain draws over everything.

**Correcting the original entry:** this gotcha first recorded that `IWorldChunk.Empty` is a
stale client-side flag that "does not mean this chunk has no blocks". That is wrong.
`ClientWorldMap.LoadChunkFromPacket` assigns `chunk.Empty = packet.Empty`, so the value is
the server's own answer delivered with the chunk, and the block-set accessors maintain it
afterwards. The client tessellator trusts it to decide whether to mesh at all. The flag was
never the problem; the rule built on it was.

**Do:** ask whether the engine holds any geometry, which is a different question from
whether the chunk is empty. `ClientChunk.centerModelPoolLocations` and
`edgeModelPoolLocations` are the mesh's index and vertex ranges in the shared pool; a chunk
with neither has nothing in the world's buffers. `VanillaChunkGeometry` binds them by
reflection and reports unavailable rather than guessing if a game update moves them, and
the check tier asserts the binding against the installed assembly.

**Do** also keep any such query inside its own handler and let it change nothing. The probe
loop treats a thrown query as "vanilla is not drawing here", so a diagnostic that throws
does not merely fail - it silently hands the whole world back to the cache. A measurement
that cannot change ownership can be added safely; a rule that can must be established first.

**But do refuse it in the mask.** An air cell must never suppress a fragment. Cached terrain
is an approximation and overshoots the real surface, so its geometry lies inside air chunks;
vanilla draws nothing there, so the discard removes the only draw and shears the top off the
cached horizon. The two rules coexist: air owns its cell for the column aggregate, which is
what 0.3.3 needed, and never reaches the atlas texel, which is what the picture needs.

0.3.15 established this from `.dlpaint`, after this entry had claimed in 0.3.5 that
suppressing cached geometry above the real surface was correct because the real ground below
is drawn by vanilla. That reasoning fails for geometry standing *above* the real surface:
there is no lower cell drawing anything at that height, so nothing replaces what is
discarded. Three ownership rules were written against this wrong conclusion.

**Found:** chunk ownership mask, Session 27, from play reporting holes that would not close,
and then from breaking ownership outright while trying to fix them. Corrected in 0.3.5 by
reading the game's IL instead of reasoning about the flag, and again in 0.3.15 by painting
the discarded fragments instead of reasoning about them at all.

### G41 — A duplicate chat command name switches off the rest of the mod's startup, quietly

**Trigger:** adding a chat command, especially one that replaces an older command's job
while the older registration is left in place.

**Trap:** `ChatCommandApi.Create` throws on a name that already exists, and the throw
propagates out of `StartClientSide`. The game logs "Failed to start system" and carries on:
everything registered before the collision works, everything after it silently does not
exist, and the mod keeps drawing, so a playtest looks normal. 0.3.4 shipped with `.dlwhy`
registered twice, which cost `.dldetail` entirely and left the coarse-draw report
unreachable. The names are strings, so the compiler sees nothing.

**Do:** keep one name per command, and let
`StaticAssetChecks.ChatCommandNamesAreUnique` fail the check tier if that ever stops being
true. When a new command supersedes an old one, rename the old one rather than reusing the
name, or delete it deliberately.

**Found:** 0.3.5, by reading the client log of the 0.3.4 playtest rather than the game.

### G42 — An integer uniform set through the Vec2i overload never arrives, and only the log says so

**Trigger:** passing a pair of integers to a shader, or reaching for
`prog.Uniform(name, new Vec2i(...))`.

**Trap:** the client's only pair-of-integers setter calls `GL.Uniform2(location, float,
float)`. Against a `uniform ivec2` the driver answers `GL_INVALID_OPERATION` and leaves the
uniform at its previous value - zero. Nothing throws, the shader compiles and links, the
draw succeeds, and the check tier's own re-implementation of the address arithmetic still
agrees with the shader, because the arithmetic was never the thing that broke. The only
symptom is `after final compo - OpenGL threw an error: InvalidOperation` once per frame,
which is easy to read as somebody else's problem in a log with ten mods in it.

This shipped in 0.3.0 through 0.3.5. `maskSectionOrigin` stayed at (0,0), so every
fragment tested its ownership against chunk (0,0) instead of its own section's origin, the
window bounds test then rejected nearly everything, and the per-cell mask discarded almost
no fragments at all. Four attempts to explain the reported holes with ownership latency,
sweeps and staleness were all looking at CPU state that was working.

**Do:** split it into scalar `uniform int`s. `Uniform(name, int)` reaches `glUniform1i` and
is correct. `StaticAssetChecks.NoIntegerVectorUniforms` now fails the check tier on any
`ivec`/`uvec` uniform in our shaders, and the mask checks assert the two scalars are set.

**Do** treat a per-frame GL error as a defect with an address, not as noise. Two isolated
sandbox runs on the same scene separated it in about two minutes: 19,126 errors with
`-ChunkMask`, zero without.

**Trap while diagnosing it:** setting `glDebugMode` in the sandbox `clientsettings.json`
makes the client crash rather than annotate, because the debug callback throws
"No detailed debug message due to a non-debug context" when the GL context was not created
as a debug context. That crash is still the fastest answer available - its stack names the
exact `Uniform` call - but expect to clean up afterwards: the client leaves
`VSCrashReporter.exe` holding `launch.log`, which blocks the next run's log rotation, and
the sandbox server stays up for `scripts/test-stop.ps1`.

**Found:** 0.3.6, from a controlled pair of sandbox runs after noticing tens of thousands
of GL errors in an ordinary playtest log.

### G43 — "Is the engine drawing this chunk" is decided at draw time, and distance is half the answer

**Trigger:** deciding that vanilla covers an area, from any per-chunk signal - including
`ClientChunk.CullVisible`.

**Trap:** four signals look like they answer it and none of them do on their own.
`ICoreClientAPI.IsChunkRendered` is `quantityDrawn > 0`, a counter that only ever goes up,
so it means "tesselated at some point" (G40). Mesh pool locations are closer, but the engine
keeps a chunk's mesh while choosing not to submit it, so their presence is not submission.
`IWorldChunk.Empty` is accurate but answers a different question. And `CullVisible` is the
culler's occlusion verdict, which is necessary but not sufficient.

The real per-frame test lives on the pool location, not on the chunk.
`ModelDataPoolLocation.IsVisible` in `CullNormal` mode is
`!Hide && CullVisible[VisibleBufIndex] && culler.InFrustumAndRange(sphere, ..., LodLevel)`,
and `FrustumCulling.InFrustumAndRange` ends with `playerPos.HorDistanceSqTo(sphere.x,
sphere.z)` - the mesh's bounding-sphere centre, which is the geometry extents midpoint and
not the chunk centre - against a per-LOD bound that is at most `ViewDistanceSq` - itself
`viewDistance * viewDistance + 400` (`UpdateViewDistance`). **So the engine range-culls every
terrain mesh against the current camera, every frame, after all four chunk signals have said
yes.** A chunk that is loaded, meshed, unhidden and cull-visible but further away than the
view distance is silently never drawn.

Nothing about the chunk changes when that happens, which is what makes it invisible to a
tracker. Worse, `ChunkCuller.CullInvisibleChunks` early-returns when the camera has not
changed chunk (and the regen-traversal queue has not moved by 10), so `CullVisible` is not
merely stale out there - it is frozen for as long as the player stands still. That is the
exact condition under which the band was reported: committed cells in the annulus between the
view-distance circle and the tracked window edge stayed committed forever, the mask discarded
cached terrain there, and nothing drew that ground. Only on the trailing side, because the
leading side never had chunks loaded beyond the view distance to latch in the first place.

The culler also carries an `isAboveHeightLimit` branch: fly high enough and vanilla stops
drawing the ground directly below, in an unmodded client, while every other signal still
claims it.

**Do:** read `CullVisible[bufIndex]` **and** apply the distance clause. All the culler members
are public API - no reflection - and `VanillaReadinessChecks.ChunkGeometryBinding` pins them
against the installed assembly. The distance clause needs no engine access at all: it is
column distance against the approved view distance, done in pure arithmetic, which matters
because the probe loop is hot and a chunk lookup there takes the client's chunk lock.

**Do** clear the whole chunk when picking the threshold, and check which direction the slop
falls in. The engine measures range from the mesh's bounding-sphere centre, and `TesselatedChunk`
builds that centre as the geometry extents midpoint (`positionX + (xMax + xMin) / 2f`) - so it
sits wherever the blocks in that chunk happen to be, anywhere across the 32-block span, not at
the chunk centre. Comparing the column's *nearest face* against the plain view distance sounds
conservative and is conservative in the overlap direction only: a chunk whose near face is just
inside the view distance can have its sphere centre well outside it, so the engine culls it
while every latched signal still says "drawing". That leaves a residual permanently-stale ring
up to `32 * sqrt(2)` wide - a thinner copy of the same band.

Subtract the full in-chunk horizontal diagonal instead: deny when the nearest face exceeds
`viewDistance - 46`. Since the engine culls no earlier than `sqrt(viewDistance^2 + 400) >=
viewDistance`, and centre and face lie inside one column so differ by at most 45.26, culled
implies denied for every possible midpoint placement. The cost is cached terrain drawn over the
outermost chunk and a half of live vanilla terrain - a seam, not a gap.
`VanillaReadinessChecks.OwnershipStopsAtTheEnginesDrawRange` asserts the no-hole direction
directly, sweeping every cell whose farthest admissible sphere centre reaches the engine's
bound; it fails on the nearest-face-versus-plain-view-distance threshold.

**Do** treat empty and unknown as drawn, so a wrong answer costs the correction rather than
uncovering live terrain.

**Do** expect the culler verdict to be camera-dependent. It is occlusion: a chunk behind a
mountain is not drawn, so its cell is released and cached terrain draws there, hidden behind
the same mountain. Correct, and not free - the cost is unmeasured.

**Found:** the culler half in 0.3.10, from a player testing the altitude case in vanilla with
no mods after three ownership rules built on the wrong signal failed to close the holes. The
distance half in 0.3.16, by reading `ModelDataPoolLocation.IsVisible` and `InFrustumAndRange`
in the game's IL after this entry had claimed for six releases that the culler's verdict was
the *only* thing that decided.

### G44 — A mirror of a wrapped ring must be told when a slot changes hands

**Trigger:** keeping a second copy of ring-addressed state - a GPU texture, a cache, any
mirror - alongside `VanillaRenderReadiness`.

**Trap:** the ring is fixed size and scrolls with the camera. A column leaving the window
surrenders its slot to whichever column wraps onto the same address. `ClearSlot` wiped the
tracker and nothing wiped the mirror, so the arriving column read the departed column's
value. On the ownership atlas that meant `ReadyTexel` for cells nothing owned, and the
shader discarded cached fragments over ground vanilla was not drawing.

The failure has a shape worth recognising: a band rather than scattered holes, at the
trailing edge of movement, stable while standing still, unrepaired by any amount of
re-probing. Every CPU-side diagnostic said the system was healthy, because it was - the
tracker, the column aggregate, the section counts and the ownership audit were all correct,
and only the mirror was stale. Three ownership rules were written and discarded chasing it.

**Do:** funnel every wipe through one method and raise from there.
`VanillaRenderReadiness.ClearSlot` raises `ColumnEvicted`; the renderer clears the atlas
column. Test it by proving the arriving column reuses the departed column's exact texel
index and does not inherit its value - a test that only asserts "the mask was cleared"
passes against an addressing scheme where the two never collided.

**Do not** trust "the routine exists" as evidence it runs.
`VanillaReadinessMask.ClearColumn` was written with a correct summary explaining exactly why
it was required, and had no callers from the feature's first version through 0.3.12.

**Found:** 0.3.13, after a player's on/off comparisons ruled out ownership selection and
then whole-mesh skipping, leaving only the GPU mirror.

### G45 — A chunk lookup inside the readiness work takes the lock the loader threads want

**Trigger:** calling `IBlockAccessor.GetChunk` (or anything else reaching the client's chunk
store) from the readiness probe loop, from a diagnostic inside it, or from the wholesale
atlas rebuild.

**Trap:** the lookup takes `ClientWorldMap.chunksLock` — the same lock `IsChunkRendered` has
just taken, and the same one the chunk loader threads want. The probe queue is at its
longest exactly while a world is coming up, so the cost lands where it hurts most. A
drawn-without-geometry diagnostic added in 0.3.5 called it once per probe and is the
standing suspect for cached terrain taking 36.4 s to appear after joining against 6.1 s on
the release before it.

The rebuild path is the same trap wearing different clothes. `WriteMask` runs at mask
creation and on **every** window change — every 32 blocks of travel — over the whole
window, so a per-cell chunk lookup there is thousands of lock acquisitions per crossing.

**Do:** restrict any such lookup to the observations that can actually change a decision.
0.3.8 narrowed the diagnostic to the second of the two true observations a commit needs, or
a re-confirmation of an already-committed cell; every other probe at join is a first
sighting that decides nothing.

**Do:** store the answer in the tracker when a lockless path needs it later. 0.3.16 records
the air exclusion as a per-cell flag at publication time, so `WriteMask` consumes a bit
instead of asking the chunk store, and the once-per-second resync — which already holds a
budget for the lookup — keeps the bit authoritative.

**Do:** prefer pure arithmetic in the probe loop outright where the question allows it. The
draw-range clause in G43 needs no engine access at all.

**Do:** treat a join-time slowdown as a suspect for any diagnostic added since the last
known-good join, before bisecting residency.

**Found:** 0.3.5 through 0.3.8, from a reported join-time regression; recorded here in
0.3.16 after the same shape recurred in the atlas rebuild and was designed out rather than
measured again.

### G46 — `Block.GetColorWithoutTint` is not a function of the block

**Trigger:** asking the engine for a block's colour once and storing the answer as if it
described the block, rather than that call.

**Trap:** two things vary underneath it. `BlockWithGrassOverlay` — which is every
grass-covered soil, peat and clay, so most ground a player ever sees — answers with
`BlockTextureAtlas.GetRandomColor`, one of thirty pixels drawn out of the grass texture at
random per call. And the base implementation hands the question to whatever DECOR sits on
the up face, so the answer also depends on what is standing on that particular block.

A palette entry is registered once per section, so one draw decided the colour of every
instance of that block across a whole 64-block section, and the section beside it drew
again. Measured on a real 1,041-section cache: **38 different stored colours for
`soil-low-normal` alone**, scattered with no relation to terrain, climate or height, with
a per-section standard deviation of 30-39 per channel. On the ground that is flat green
and flat brown tiles meeting at a hard edge, and no amount of blending at section borders
would have fixed it, because the step was in the data.

Blocks that answer deterministically — gravel, rock, forest floor — showed a standard
deviation of exactly zero, which is what made the randomized ones stand out in the cache.

**Do:** compute one colour per block id and cache it, by averaging many draws so a
randomized answer collapses to the texture's own mean. A deterministic block averages to
what it already returned, so nothing else moves.

**Do:** probe at a position nothing can stand on — the sky above the world origin — so the
decor branch cannot make one snowy sample decide a block's colour everywhere.

**Do:** keep the real block position for blocks that carry an entity: a chiselled block
averages the materials in its own entity there and genuinely differs per position. That is
the case the position argument exists for, and it is why the rule is `EntityClass != null`
rather than a list of block codes.

**Do:** correct stored colours on load rather than bumping the schema. Colours are already
re-derived for flags and tint slots on the way in; a cache is worth weeks of exploration.

**Found:** 0.3.18, from a player report of neighbouring cached tiles rendering as
dramatically different flat colours. Diagnosed entirely offline, from the stored cache and
the decompiled engine, with no game run.

### G47 — A colour map is sampled per block, so one sample is a draw and not the colour

**Trigger:** calling `ApplyColorMapOnRgba` once and treating the result as "the tint" for a
whole landscape.

**Trap:** a seasonal map is two-dimensional. `seasonalGrass` is 128x16: X is the point in the
year, and **Y is chosen from a hash of the individual block's position**
(`seasonYPixelRel = MurmurHash3Mod(posX, posY, posZ, 100) / 100f`). That is what makes a real
meadow subtly mottled instead of a flat sheet. One sample returns one of the sixteen rows,
and at LOD distance that row was painted across every field in view.

Measured on the shipped map: at midsummer the rows run `#628100` to `#97B825` about a mean of
`#7B9C0D` - up to a quarter off in red, an eighth in green - and the mod re-rolled to a
different row whenever the player moved far enough to change the hash. The owner reported it
as "the green is slightly off" and named the season as the suspect before the map was opened.

This is G46 in a second guise: two different engine calls that look like properties of a
thing are actually draws from a distribution, and the LOD renderer wants the distribution's
mean because one distant pixel covers many blocks.

**Do:** average the tint over many world positions, not one. 0.3.19 uses 64 positions on an
8-block lattice: far enough apart that the hashes decorrelate, close enough that the climate
under them is still the viewer's own.

**Do not** reach for the `(rain, temp)` overload to sample rows directly. It is public, but
its `seasonYPixelRel` parameter is not exposed through `IClientWorldAccessor`, so it silently
pins every sample to row 0 - and it drops the height-above-sealevel term the two-altitude
tint depends on.

**Do:** clamp sample positions into the map. `GetClimate` answers 0 - freezing and bone dry -
for anything off the world edge, and one such sample drags the whole average.

**Do:** unpack the returned int by hand in a loop like this. `ColorUtil.ToRGBAFloats`
allocates a `float[4]` per call, and red is at bits 16-23, not the low byte, because
`ApplyColorMapOnRgba` flips red and blue by default. Reading red from the low byte turned
every grass tint teal once already.

**Found:** 0.3.19, from a player report on the 0.3.18 build that fixed G46.

### G48 — `GetRandomColor` and `GetAverageColor` return opposite channel orders

**Trigger:** reading a colour out of the block texture atlas and assuming one byte order.

**Trap:** they disagree, in the engine, by construction:

```csharp
texPos.AvgColor = ColorUtil.ReverseColorBytes(ColorUtil.ColorAverage(pixelsTmp, equalWeight));
...
array[num] = num2;              // raw bmp.GetPixel(..).ToArgb()
texPos.RndColors = array;
```

`ReverseColorBytes(0xAARRGGBB)` is `0xAABBGGRR`, so **`GetAverageColor` puts red in the low
byte and `GetRandomColor` puts it at bits 16-23**. The mod stores one convention, so every
colour that reached it through `GetRandomColor` had red and blue exchanged.

That is not a rare path. `BlockWithGrassOverlay.GetColorWithoutTint` — all grass-covered
soil, peat and clay — answers with `GetRandomColor`, and so does `BlockGroundStorage`. Blocks
that fall through to the base implementation get `GetAverageColor` and are correct. So the
mod's grass was swapped while its leaves and rock were not, which is exactly how the owner
described it: as if the grass and the tree colours had been exchanged.

Proof is in any cache. Group the stored colours for `soil-low-normal`: one population sits at
rgb(105,83,60), which is `fertlow.png`'s four-pixel average arriving correctly through the
repair path, and the other at rgb(128,141,140), which is the grass overlay's mean rgb(148,
149,129) with red and blue exchanged. A cyan-grey where an olive-grey belongs.

**Do:** read colours through `GetAverageColor` and treat `GetColorWithoutTint` as untrusted
for byte order. There is no way to ask a block which of the two paths it took.

**Do:** check any new atlas colour source against a texture whose channels differ visibly.
A greyscale or near-neutral texture hides this completely - the averaged grass base was
rgb(128,141,140), whose red and blue differ by 12, so the swap survived the 0.3.18 averaging
and the 0.3.19 tint work without ever looking obviously wrong.

**Found:** 0.3.20, from a player screenshot after two earlier colour fixes had landed.

### G49 — Grass-covered ground is composited by vanilla, and a third of it is never tinted

**Trigger:** taking one colour for a block that vanilla draws in the `TopSoil` render pass.

**Trap:** `chunktopsoil.fsh` is explicit:

```glsl
vec4 brownSoilColor = texture(terrainTex, uv) * rgba;
vec4 grassColor = getColorMapped(terrainTexLinear, texture(terrainTex, uv2 + ...)) * rgba;
outColor = brownSoilColor * (1 - grassColor.a) + grassColor * grassColor.a;
```

Only the grass overlay is colour-mapped. The dirt showing through it is drawn exactly as it
is, and the overlay is roughly 69% opaque at full coverage, 54% at sparse, 40% at very
sparse. So about a third of every grassy block is untinted brown — which is what makes
vanilla ground read olive rather than green, and where nearly all of its blue comes from,
because the seasonal tint's blue channel is near zero and anything multiplied by it loses
its blue outright.

Measured for `soil-low-normal` at midsummer: vanilla G/R 1.09 and B/G 0.26, against the
mod's 1.40 and 0.08 before this was handled.

**Do:** store the composite and dilute the SLOT's tint by the share that came from dirt.
`composite * (share + (1 - share) * tint)` equals `soil*(1-a) + grass*a*tint` exactly, which
is why the untinted share is part of the tint-slot key: two blocks on the same colour maps
with different grass coverage need different dilution. `TopSoilColorChecks` holds the
identity over 1,440 combinations.

**Do:** key the case on `block.RenderPass == EnumChunkRenderPass.TopSoil`, not on the
presence of `specialSecondTexture`. The liquids use that texture key for flow animation and
would be composited into mud.

**Do:** read the texture, not `GetAverageColor`. That call is not an average: it samples
exactly four pixels, at 35% and 65% of each axis. For an opaque texture it is close enough,
but for a partly transparent overlay those four pixels also decide how much of the block
below shows through, and it read 146 where the true mean alpha is 175 — a fifth too much
bare dirt, which was the entire residual error after 0.3.20 and was visible in game as
distant ground still not quite matching. `capi.Assets.TryGet` plus
`capi.Render.BitmapCreateFromPng` gives the real thing; take the colour alpha-weighted and
the coverage as the mean alpha, and that pair is exactly what averaging vanilla's per-pixel
blend over the whole face reduces to. Read it through `BitmapExternal.Pixels` rather than
`GetPixel`, which returns an `SKColor` and would put SkiaSharp on the mod's reference list;
both are `0xAARRGGBB`, and the decoder asks for unpremultiplied alpha, so weighting by alpha
is a weighting and not a second application of it.

**Know:** with the true means the LOD reproduces vanilla's own blend exactly — rgb(80.5,
88.1, 22.8) against vanilla's rgb(80.5, 88.1, 22.8) for `soil-low-normal` at midsummer,
where the four-pixel estimate gave rgb(86.5, 89.2, 29.8).

**Found:** 0.3.20, alongside G48; they were two independent faults in the same surface.

### G50 — Matching vanilla's colour is not finished when the albedo matches

**Trigger:** comparing cached terrain against vanilla terrain and concluding from one
screenshot that the colour is right, or that it is wrong.

**Trap:** the final pixel is albedo times lighting, and the mod supplies both halves itself.
0.3.18 to 0.3.21 made the albedo exact, and the owner then reported that the match held at
some times of day and broke at others - which is the signature of the other half.

Vanilla's terrain lighting is not a sun-angle shade. `getBrightnessFromNormal` floors its
value at `normal.y * 0.95`, so an up-facing surface never darkens as the sun drops, with a
comment in the engine source that block tops darker than block sides look uncanny; and
`chunkliquid.fsh` does not shade by normal at all. The mod's `0.55 + 0.45 * sunAngle` took
flat ground to 0.55 at dawn and dusk against vanilla's 0.95, a 40% gap that closes to nothing
at midday.

**Do:** separate the two halves before attributing a mismatch. An error that varies with the
TIME OF DAY at a fixed season is lighting. One that varies with the SEASON at a fixed time of
day is the tint. One that is constant is the albedo. The owner isolated the first of those by
sweeping the daylight cycle with everything else held still, which is worth asking for.

**Do:** expect the remaining lighting difference to be a floor, not a match. Vanilla's colour
also carries per-vertex light values baked into each chunk and a shadow-map term; LOD sections
store neither, and should not. The normal rule is the dominant term and the only one worth
copying.

**Found:** 0.3.22, from a report that the colour matched at some light levels and not others.

### G51 — "Not in RAM" is not "no data there", and the mesher was asking the wrong one

**Trigger:** any mesh decision that reads `LodWorld.Sections` to establish whether a
neighbouring section exists.

**Trap:** `Sections` is residency. It answers what is in memory this instant, and a section
with a perfectly good row on disk is absent from it constantly - evicted by the sweep, or
simply not read yet. `HasDataSet` is the durable question, and the shader's `openEdges` has
always asked it.

The mesher walls off a section edge whose neighbour is missing, which is correct at the
frontier of explored space and wrong everywhere else, and it was deciding that from
residency. Sections load and mesh NEAREST-FIRST, so the outward-facing side of nearly every
section was meshed before its neighbour had landed. Nothing repaired it afterwards:
`MarkChanged` refreshes a neighbour's mesh, but only content changes call it, and
`InstallLoaded` deliberately marks nothing.

On land the spurious wall is invisible - the neighbouring ground is opaque and hides it,
which is why this survived so long. On water it is the whole bug. Measured on one synthetic
ocean section: 1 water quad with the neighbour present, 65 without it, 64 of them a
3,200 block² sheet of 66%-opaque water standing on the shared plane from the surface to the
seabed. An ocean showed a grid of dark vertical lines that never healed.

**Do:** ask `HasDataSet` when the question is "is there terrain there", and treat a
data-bearing but unloaded neighbour as covered rather than as the frontier. Do NOT force the
neighbour resident to find out - a neighbour outside the draw set is meant to end in nothing,
and loading one to prove it pulls the cache into memory a ring at a time.

**Do:** repair rather than pre-empt. Record which sides a mesh guessed at and re-mesh only
those when the neighbour actually arrives. The blunt version - dirtying all four neighbours
of every arriving section - is three lines and roughly doubles the mesh work of a warm join,
which collides with the join fill-in cost that is already the top open issue.

**Know:** the permissive side is water-only on purpose. A missing solid wall opens a
see-through gap at a cliff for as long as the repair takes; a missing water wall costs
nothing, because at a true frontier the edge dissolves into the sky anyway.

**Found:** 0.3.23, from a report of vertical seams between water chunks. The TODO had it
recorded as a COLOUR fault with three candidates, all of them wrong, and the experiment it
proposed (`.dlmask off`) could not have separated anything - the seams are geometry.

### G52 — A GPU-side saving measured in a CPU-bound scene reports its cost and none of its benefit

**Trigger:** comparing frame rate with and without the chunk mask, or any other change whose
saving is fragment shading rather than draw submission.

**Trap:** the mask does not simply draw less. With it off, cached terrain is suppressed
inside a plain radius; with it on, that radius is pulled in to `MaskNearFloor()` and the
per-cell mask decides per fragment instead. So the mask SUBMITS MORE cached geometry and pays
one texture fetch per fragment to throw most of it away. The saving is GPU-side and only
materialises where vanilla genuinely covers the ground.

Measure that in a scene the CPU is limiting and the benefit is invisible while the overhead
is not, so the change reads as a regression. Measured in game on 0.3.23:

| vanilla render distance | mask off | mask on | |
|---|---|---|---|
| 320 | ~315 FPS | ~310 FPS | CPU-bound: mask costs ~1.6% |
| 1024 | ~180 FPS | ~190 FPS | GPU-bound: mask gains ~5.6% |

Same build, same machine, opposite conclusions. A test run only at 320 would have condemned
the feature.

**Do:** state which resource is limiting the scene before quoting a frame-rate delta, and
measure a fragment-side change where the GPU is the limit - high render distance, vanilla
terrain filling the screen. A number without that context is not portable to another
setting, and the earlier +7.3% stationary pair has the same weakness.

**Do:** remember that the mod exists for long view distances. Where the mask costs anything
is a regime nobody runs it in, which is what makes the default defensible rather than merely
harmless.

**Know:** this compounds a standing limitation - GPU bottleneck attribution has never been
measured on this project, and CPU/render-thread phase counters (`DrawCost`, `WalkCost`) can
report a subsystem healthy while the GPU carries the cost. They cannot see a fragment saving
either.

**Know:** toggling the mask on disposes and rebuilds its texture, so an average that starts
accumulating immediately after `.dlmask on` includes the rebuild and penalises the "on" side.

**Found:** 2026-08-20, from the owner measuring both render distances instead of one.

### G53 — Two-sided or unordered opaque terrain silently spends GPU time

**Trigger:** optimizing distant cached terrain after CPU traversal and draw preparation look
healthy, especially when frame rate changes sharply with view direction.

**Trap:** opaque faces were rendered two-sided, and the mesher's vertical face winding was
not consistently outward. Simply enabling back-face culling would therefore have removed
west/east/north/south faces. After submission, quadtree/hash traversal order also gave the
depth buffer no useful near-first guarantee, so mountains and ground hidden by nearer
terrain could shade before the nearer depth existed.

**Do:** make all six solid face directions outward counter-clockwise before enabling the
engine's opaque-stage back-face state. Keep water and thin/cutout surfaces two-sided. Order
only selected opaque sections nearest-first using reusable storage and a distance computed
once per section; keep translucent water in traversal order. Neither change is true
occlusion, and neither may make visibility control residency.

**Evidence:** on the owner's machine and a fixed view, back-face culling raised 218 FPS to
260 FPS (+19.3%, about 4.59 to 3.85 ms per frame, a 0.74 ms reduction). Front-to-back opaque
submission raised 149 FPS to 173 FPS (+16.1%, about 6.71 to 5.78 ms, a 0.93 ms reduction).
The owner saw no visual difference in either comparison and specifically exercised cliffs,
caves, overhangs, high views and low views for the winding-sensitive change.

**Know:** this is strong causal evidence for wasted raster/fragment work on that machine,
not a portable benchmark. Drivers, scenes and hardware remain uncontrolled. Looking across
roughly 4,000 blocks of cached mountainous terrain still measured about 150 FPS against more
than 300 FPS when facing away, at least a 3.33 ms direction-dependent remainder and the case
future conservative occlusion must address.

**Found:** 2026-08-20, from separate owner-run `.dlbackface` and `.dlfront` comparisons.

### G54 — A high occlusion-query rejection rate can save no time

**Trigger:** a nearby vanilla hill hides kilometres of cached terrain, while the cached
renderer runs immediately before vanilla terrain and GPU work still changes sharply with
view direction.

**Trap:** same-frame `GL_SAMPLES_PASSED` boxes eventually reported 83% hidden, yet conditional
rendering changed 156 FPS to 155 FPS. The percentage counted boxes rather than work, the CPU
still prepared and submitted every real mesh, and proxy raster/query dependencies replaced
the fragment work they suppressed. More fundamentally, Vintage Horizons queried at opaque
order 0.36 and vanilla terrain drew at 0.37, so the current hill the player expected to be
the occluder did not exist in depth yet.

**Do:** put the established occluder into depth first. Cached terrain now registers at 0.38,
then ordinary depth testing rejects its fragments behind vanilla terrain without proxy
geometry or query synchronization. Re-register when toggling because the engine sorts
`IRenderer.RenderOrder` only during registration. Keep `.dlocclusion off` at 0.36 as the
overlap/compatibility fallback, and keep visibility independent from residency.

**Evidence:** post-vanilla order raised the owner's valley view from 148 to 179 FPS (+20.9%,
about 6.76 to 5.59 ms, a 1.17 ms reduction). Looking down at vanilla ground raised 590 to
651 FPS (+10.3%) but saved only about 0.16 ms because the entire frame was already below
1.7 ms. The owner saw minute distant changes only through immediate toggling and judged
them entirely acceptable.

**Know:** FPS percentage exaggerates small savings at very high rates; compare frame time.
The accepted result is one-machine human evidence, not a GPU-timer attribution or a portable
benchmark.

**Found:** 2026-08-20, from the rejected query playtest and accepted render-order A/B.

### G55 — Global invalidation can make delayed occlusion appear to work only while paused

**Trigger:** reusing an asynchronous visibility result across frames while terrain,
readiness state, or a GPU ownership mask is still changing.

**Trap:** treating every local scene update as a reason to invalidate every query prevents
the state from ever becoming old enough to suppress a draw. During active exploration,
mesh uploads and chunk-dirty/readiness events can arrive every frame. The feature then looks
healthy in a settled test area and inert in a new one. Pausing stops the update stream, so
the same view suddenly accelerates; that is invalidation churn, not pause-specific GPU
behavior. In the owner's new-area test, the enclosed view stayed near 190 FPS while running
and rose to about 500 FPS while paused.

**Do:** scope invalidation to the identity that changed. Replacing a mesh invalidates that
section's result; mask upload and chunk-dirty notification do not erase unrelated answers.
Let periodic fail-open exact-geometry probes discover changed occlusion, and reject any
pending answer whose view epoch is stale. Report accepted, stale, and globally invalidated
results separately so a zero-skip state can be attributed.

**Found:** 0.3.35, after the same feature worked in one settled area, stopped in a streaming
area, and resumed only when the game was paused.

### G56 — Keeping visibility through camera turns needs explicit disocclusion guards

**Trigger:** preserving delayed hidden results while the camera rotates so culling does not
collapse under normal mouse steering.

**Trap:** invalidating every turn is visually conservative but gives away most of the gain;
retaining every answer indefinitely produces brief missing terrain where a fast turn reveals
the side of the old view. A whole-section answer is also too coarse at the mixed
vanilla/cache ownership seam: a small cache-owned remainder can disappear because the rest
of its section passed no samples.

**Do:** fail toward drawing at known disocclusion boundaries. Never suppress a mixed-
ownership seam section. Shorten hidden probe cadence while turning, and protect only a
narrow angular band at the left/right frustum edges while rotation is occurring. Keep an
unguarded profile available to expose the limit, but make the accepted default the guarded
policy. Visibility must still not evict or rebuild the resident mesh.

**Evidence:** the owner found the unguarded extreme profile visibly distorted the edge of
the screen during very fast turns. Aggressive retained substantial performance with the
artifact nearly unnoticeable; the final turning-edge guard was judged acceptable. An earlier
occasional seam loss motivated the mixed-section bypass.

**Found:** 0.3.33-0.3.37, through owner-run seam, motion, rapid-turn, and profile comparisons.

### G57 — Changed playable artifacts require a new patch identity

**Trigger:** creating or installing a zip, mod folder, playtest package, or other playable
artifact after source changes.

**Trap:** overwriting an existing version with a different binary makes logs, screenshots,
installed archives, hashes, and player reports disagree while all claiming to be the same
build. A filename and `modinfo.json` version are artifact identity, not merely release
decoration. A hash can prove two copies match, but it cannot make two different binaries
with one advertised version understandable later.

**Do:** before packaging or installing changed code, increment the current patch component
by exactly one in both `VintageHorizons/modinfo.json` and
`VintageHorizons/VintageHorizons.csproj`. Ordinary compile/check runs do not consume a
version. Use a larger minor or major jump only when the owner explicitly chooses one. Never
overwrite an already-used version with changed binaries.

**Found:** 2026-08-21, after a local performance build reused the existing 0.3.40 artifact
identity and the owner established the smallest-increment rule.

### G58 — An occlusion benchmark needs an occluder, and an uncapped run needs cap proof

**Trigger:** comparing cached-terrain occlusion modes in a visually demanding landscape or
using an automated client mode that keeps the game watched/focused.

**Trap:** terrain variety and cache size do not establish occlusion opportunity. A high
panoramic camera can expose kilometres of cached terrain while placing essentially none of
it behind vanilla foreground, so an on/off pair measures open-horizon cost and noise rather
than the feature being toggled. Separately, watch/focus behavior can engage the game's
refresh-rate/VSync limit; a stable figure near monitor refresh is not an uncapped baseline.

**Do:** inspect the actual depth relationship from the measured camera: the target cached
terrain must project behind a nearer vanilla hill, wall, cliff or equivalent foreground.
Record the launch/watch mode and verify observed FPS is not pinned to refresh before calling
the run uncapped. Preserve a mis-targeted pair only for the narrower evidence it actually
contains.

**Evidence:** the first Bodanboys watched route held near 170 FPS and was capped rather than
an uncapped renderer baseline. The corrected aerial temporal-on/off pair ran uncapped and
produced useful stable open-horizon GPU timings, but the owner observed that essentially no
cached terrain was behind vanilla terrain; its small FPS differences therefore cannot
measure temporal occlusion.

**Found:** 2026-08-21, during the Phase 0 Bodanboys GPU feasibility routes.

### G59 — A multi-draw batch is one buffer pair, so paired allocation is a correctness rule

**Trigger:** designing regional GPU arenas, or any allocator whose spans will later be drawn
by `glMultiDraw*Indirect`.

**Trap:** grouping pages by world region alone looks sufficient and is not. One indirect
batch binds exactly one vertex buffer and one index buffer, so a section whose vertices land
in one page and whose indices land in another can never be submitted with its neighbours.
The allocator passes every test that does not draw, and the defect only surfaces when the
draw path is designed - by which time the allocator has a phase's worth of work on top of it.

Splitting a shared memory ceiling between the two arenas by the byte ratio of the geometry
fails for the same reason. Pages are created in pairs, so the arena that runs out of pages
first caps both. A 70/30 byte split against 8 MiB and 4 MiB pages let the index arena refuse
new page sets while still 40% empty, capping the mirror at 19 sets and silently limiting
what could be measured.

**Do:** allocate vertex and index pages as a set, require both halves of a section to fit
the same set, and move to another set in the region when they do not. Split any shared
ceiling by page size so both arenas afford the same page count. A half allocated while the
other fails may be released immediately rather than fenced: nothing ever referenced it.

**Found:** 2026-08-22, designing Phase 3 on top of the Phase 2 arenas.

### G60 — A measurement that cannot see what it missed will report success

**Trigger:** instrumenting a shadow or mirror that covers only part of what the real path
does, then reporting a ratio over it.

**Trap:** the natural implementation looks up each item and returns early when it is absent.
That early return is invisible: the ratio is computed over whatever the mirror happened to
hold, and the counter meant to catch it reports zero because it, too, only counts items the
mirror already has. The first arena measurement reported "0 candidates not yet mirrored"
while missing roughly half the drawn sections, and produced a flattering 6x-8x figure over
about a third of the world. Nothing in the run looked wrong.

The underlying condition was ordinary: a 256 MiB ceiling against 851 MiB of live geometry.
The instrument's silence is what made it a trap rather than an obvious limit.

**Do:** count the misses explicitly at the point of the early return, derive coverage from
hits over hits-plus-misses, and print coverage beside every ratio the measurement produces.
Treat a ratio without a coverage figure as unreported, not as an approximation.

**Found:** 2026-08-22, on the first Bodanboys GPU arena measurement run.

### G61 — Rewriting a file on Windows without naming an encoding corrupts what you typed

**Trigger:** any edit that reads a repository file, changes it in memory and writes it back
through tooling whose default encoding is the Windows locale rather than UTF-8.

**Trap:** the round trip is byte-preserving for content it did not touch - cp1252 decodes and
re-encodes existing bytes unchanged - so nothing already in the file is harmed and nothing
looks wrong. Only the characters *newly typed* in that pass are written in the wrong
encoding. One em dash becomes a lone `0x97`, the file stops being valid UTF-8, it still
opens, and `dev/DocCheck.ps1` still passes. This was introduced twice in one session, in a
gotcha heading and a TODO heading, before anything noticed.

**Do:** name the encoding on every read and write, or keep the text ASCII. `StaticAssetChecks`
now fails the fast tier on any tracked text file that does not decode as UTF-8, and names the
byte.

**Repair:** do not decode the whole file as cp1252 and re-encode - that double-encodes every
sequence that was already correct. Decode as UTF-8 with `errors="surrogateescape"`, map the
surrogate-escaped bytes back through cp1252, and re-encode. **Restrict the pass to text
files:** a repair sweep that walked every tracked file mangled `modicon.png`, which was
restored from git.

**Found:** 2026-08-22, while adding G59 and G60.

### G62 — A per-interval rate from a benchmark log means nothing without its period

**Trigger:** quoting MiB/s, uploads/s, or any per-interval figure from a run's telemetry.

**Trap:** a benchmark run is two populations. Warm-up builds every mesh the world needs;
settled steady state builds almost none. Averaging them, or sampling one and describing it
as the other, produces a number that is real but answers a different question.

Measured 2026-08-22 on the frozen `bodanboys` route: warm-up intervals 1-9 carried 1,827
mesh uploads and 2,131 MiB, about **237 MiB per 15 seconds**; settled intervals 10-26
carried 54 uploads and 35 MiB, about **2.1 MiB per 15 seconds**, several doing nothing at
all. A 113x difference between two halves of one run.

`dev/TODO.md` had carried "204-289 MiB built and 76-119 MiB uploaded every 15 seconds,
continuously, at a standstill" as the lead symptom of a re-mesh amplification bug. That
figure reproduces the warm-up column almost exactly: it was a loading measurement recorded
as a steady-state one, and it made re-meshing the leading suspect for micro-hitches it
cannot cause. The same mistake was then made in the opposite direction while investigating
it, by reading the quiet tail intervals and concluding the cost was a measurement artefact.

**Do:** print or total the whole interval series, split it at the point the rate collapses,
and say which period a quoted number belongs to. A single tail sample and a whole-run
average are both wrong.

**Found:** 2026-08-22, session 40, while confirming the change-locality saving.

### G63 — An arithmetic identity is not a mechanism

**Trigger:** an estimate that multiplies out to the observed number.

**Trap:** `dev/TODO.md` explained 5,057 mesh replacements as "~145 change events x a 35-way
fan-out", and the product matched. Neither factor was measured: nothing counted
`MarkChanged` calls at all, and the 35 assumed the neighbour fan-out repeated at every mip
level unconditionally. Adding the counter gave **38-40** change events for the same route
and profile - a number that cannot reach 5,057 even at the old five-way fan-out.

The identity survived review for a whole session because it matched. The document even said
"no counter records actual `MarkChanged` calls; add one before quoting the amplification
factor as measured" - and the factor was then quoted anyway.

**Do:** add the counter before the explanation, not after it. When a document names a term
as unmeasured, that term may not appear in a derivation that is presented as measured.

**Found:** 2026-08-22, session 40.

### G64 — Repository text files carry mixed line endings, sometimes within one file

**Trigger:** editing `.md` or `.cs` files with a script rather than by hand.

**Trap:** `LodWorld.cs` and `LodMip.cs` hold both CRLF and LF lines; `dev/TODO.md` is CRLF
and the shaders are LF. A multi-line pattern written with `
` silently fails to match a
CRLF file, and a fix-up that normalises the whole file rewrites every line, burying the
real change in an unreviewable diff.

**Do:** match and splice whole lines, taking the ending from the line already there. Never
normalise a whole file to make a patch apply. See also G61 on encoding, which has the same
shape: the round trip preserves what it does not touch, so only newly typed text breaks.

**Found:** 2026-08-22, session 40.

### G65 — Cleanup must not run through the guard that protects the work

**Trigger:** a component that disables itself after a failure and also has state to restore.

**Trap:** `LodGpuIndirectDrawer.Try` returns immediately once the drawer has failed, and the
`finally` that restored the captured GL state called it - so restoration was skipped exactly
when a batch had been refused, and the engine's own renderer runs immediately afterwards.
The happy path was perfect and the failure path silently did nothing.

**Do:** run cleanup outside the failure guard, and assert in a check that it happened after a
refusal, not only after a success. A fake backend that records the call order is enough.

**Found:** 2026-08-22, session 41, by the check rather than by a run.

### G66 — A switch that changes how the renderer decides must invalidate what it decided

**Trigger:** adding a runtime toggle that changes the draw path, the render order, or how
visibility is established.

**Trap:** delayed occlusion caches per-section "hidden" answers across frames. Batched
drawing cannot issue those queries at all, so flipping `.vhindirect` back off left the
renderer acting on answers taken seconds earlier under a different path and a different
camera. The symptom would have been terrain missing straight after switching off - read as
the fast path losing terrain, in the exact comparison the switch exists for.

**Do:** call `InvalidateTemporalOcclusionScene` whenever the path that produced the answers
changes, and decide the path once per frame before anything resolves a query. The static
check counting invalidation sites is deliberately exact: raise it with a reason rather than
relaxing it.

**Found:** 2026-08-22, session 41, by review before the build was run.

### G67 — Player-visible text is parsed as VTML, so a leading "<" is a markup tag

`.vhheight` reported its buckets as `<=4: 0%, <=16: 0%, ...`. The periodic log line was
fine, but the same string returned as a chat command result was refused outright by the
game's text renderer: `Found closing tag <font> at position 1536 but <=4:> should be closed
first`. The engine parses chat and dialog text as VTML, so `<=4:` opened an element that
was never closed and took the rest of the reply down with it. The command appeared to do
nothing.

**Do:** never let a string that can reach chat or a dialog contain a bare `<`. Write ranges
(`0-4`, `4-16`) rather than comparisons. A check pins it: the distribution's own
`Describe` output must contain no `<` at all.

**Found:** 2026-08-22, session 42, from the owner's client log after a playtest.

### G68 — The first shader load always fails, and saying so as an error hides the real one

`LodTerrainRenderer` calls `LoadShader()` from mod start, which runs before the engine has
filled its shader-include table from mod assets. The body is therefore never spliced, both
programs fail to link, and the mod logged `lodterrain shader failed to compile; LOD
rendering disabled` plus the indirect variant's warning - on every single start. The engine
then fires `ReloadShader` and the second attempt succeeds, which is why terrain drew
anyway.

The cost was not cosmetic. A session read those errors in a client log, concluded the
indirect variant does not compile on the owner's hardware, and would have spent its time on
a shader that was working. The engine's own startup-issue summary replays the same two
errors seconds later, which makes them look like two independent failures rather than one
expected one.

**Do:** treat the first shader attempt as provisional - notification level, naming what it
is waiting for - and report at full volume from the second attempt on. Log the SUCCESS once
too: a log that only ever complains cannot answer "did this work".

**Found:** 2026-08-22, session 42, while reading the owner's playtest log.

### G69 - The engine's shader bookkeeping is separate from the GL binding

**Trigger:** using `IShaderProgram.Use()` anywhere outside the ordinary draw path.

**Trap:** `ShaderProgramBase` records which program is in use in its own static state. A GL
state guard restores `glUseProgram` and leaves that record untouched, so the next
`prog.Use()` throws `Already a different shader (hzbreduce) in use!` and the client dies.
The depth pyramid did exactly this on its first frame on real hardware; every other shader
in the renderer already pairs `Use()` with `Stop()`.

**Do:** pair every `Use()` with a `Stop()` in a `finally`. Restoring raw GL state is not a
substitute. For programs the engine does not need to know about - a compute program, for
instance - create them through raw GL and never enter its bookkeeping at all.

**Found:** 2026-08-22, session 42, on the first benchmark run of the code.

### G70 - `sample` is a reserved word in GLSL 4.x

**Trigger:** naming a local in a shader.

**Trap:** `float sample = texelFetch(...)` fails with `syntax error, unexpected SAMPLE`.
It is an interpolation/storage qualifier. No offline check can catch this: the C# twin that
mirrors the shader logic carries the tests, and C# is perfectly happy with the identifier.

**Do:** avoid `sample`, `filter`, `input`, `output`, `active` and the other qualifier words
as identifiers. Treat a shader compile as something only a run can verify, and make the
failure path warn once and keep rendering rather than throw.

**Found:** 2026-08-22, session 42.

### G71 - Reading an SSBO stalls the render thread unless a fence says otherwise

**Trigger:** `GetBufferSubData` or any map-for-read on a buffer the GPU writes.

**Trap:** "it was written a frame ago" is not a guarantee the driver honours. Reading
per-section classification results every frame turned a 20 us phase into 686 us - 28% of a
2.4 ms frame - because the call blocks until the work lands. The CPU runs several frames
ahead at high frame rates, so one frame of latency is not enough either.

**Do:** fence after the dispatch (`FenceSync`), then `ClientWaitSync` with a **zero
timeout** and skip the sample when it is not ready. Never wait. Note that the skip rate is
load-dependent: the same code skipped 99.8% of frames in a light scene and 2% in a heavy
one, so report reads and skips or the statistics silently rest on a handful of frames.

**Found:** 2026-08-22, session 42.

### G72 - A diagnostic the owner cannot read is not a diagnostic

**Trigger:** adding any telemetry a person is expected to report back.

**Trap:** two owner playtests were spent producing correct numbers that could not be
retrieved. The first put them in the periodic stats block, which fires **once, thirty
seconds after joining** - before anyone has had time to enable the feature it measures. The
second put them in a chat command reply, and **game chat cannot be selected or copied**, so
the only options were retyping long digit strings or a photograph.

**Do:** write every diagnostic into the client log, line by line so each carries a timestamp
and stays greppable, in addition to whatever it shows on screen. Make it available on demand
rather than on an interval. Assume the reader will hand the log to someone else.

**Found:** 2026-08-22, session 42, twice in one session.

### G73 - A cross-check between two asynchronous measurements has a noise floor

**Trigger:** validating one visibility mechanism against another, or any "this count must be
zero" gate whose two sides are sampled at different times.

**Trap:** the depth pyramid judges last frame's depth buffer; the delayed occlusion query
reports an actual draw some frames earlier. When the camera moves, both can be right and
still disagree. Session 42 read seven such disagreements in 2,922 comparisons as a defect,
made it Phase 4's blocking gate, and spent two owner playtests chasing a number that cannot
reach zero by construction. A view-epoch guard was added on the strength of the same
reasoning and refused **zero** comparisons, which should have been the tell.

**Do:** establish correctness from a deterministic offline fixture - for this renderer, a
synthetic occluder with background around it, and boxes that poke out of it by a hair. Keep
the runtime cross-check for spotting gross divergence and for figures it is genuinely good at
(how much one mechanism finds that the other has not measured). Before gating on any count,
ask what its floor is when everything works.

**Found:** 2026-08-23, session 43, after the owner asked whether the work was really blocked.

### G74 - A box clears an occluder only by a whole texel of its own test level

**Trigger:** reasoning about why hierarchical depth culling rejects so little.

**Trap:** the pyramid level is chosen so a box spans at most N texels, so a bigger box is
tested at a coarser level. A texel that overlaps the box also covers everything within its
own footprint - 256 screen pixels at level 8 - so a box sitting inside an occluder by less
than one texel still samples the background beyond it and correctly refuses to hide. The
clearance a box needs therefore grows with the box. A synthetic fixture whose test box was
comfortably inside the occluder in pixels failed for exactly this reason.

**Do:** state the limit as clearance-in-texels, not "sections are too wide". It has two
independent levers - make the boxes smaller (cluster subdivision, which changes what is
drawn) or sample more texels at a finer level (which changes only the test). Measure both
over the same population before choosing; offline, raising the footprint from two texels to
eight found about a quarter more hidden boxes.

**Found:** 2026-08-23, session 43, from a failing offline fixture.

### G75 - A flag whose precondition lives in the shader must not be re-gated by its reader

**Trigger:** changing what a packed result bit means, and leaving the counter that reads it
where it was.

**Trap:** the classifier's wide-sampling bit was inverted so the shader set it only for
sections it HAD hidden. The C# counter still incremented it only for sections that were NOT
hidden, from when the bit meant the opposite. The two conditions became mutually exclusive, so
the figure was structurally zero whatever the terrain did - and it read as "widening the
sampling bought nothing", which is a plausible enough result to believe. It survived a whole
playtest and was only caught because the owner's log printed the zero.

**Do:** count a flag that already carries its own precondition with no gate at all, and pin the
precondition in a check next to the code that reads it. A number that can only be zero is worse
than a missing number: a missing one prompts a question.

### G76 - A status line in a report that fires once cannot observe a switch flipped later

**Trigger:** adding telemetry so a playtest reports its own configuration.

**Trap:** the client's periodic report runs once, thirty seconds after world load, unless
allocation telemetry is switched on. A cull-status line added to it could therefore only ever
capture the state before anyone typed a command, so a playtest of a default-off feature
recorded "off" every time and the run could not be attributed afterwards. This is G72 again in
a new shape: the diagnostic existed, and still could not answer the question it was built for.

**Do:** for anything a person switches on mid-session, log from the command handler itself -
`.dlhzb` already did, `.vhcull` did not. Ask what the reporting cadence is before relying on a
periodic line, and prefer event-driven evidence for state a human controls.

### G77 - An offline harness must reproduce the whole approval chain, not just the test

**Trigger:** rebuilding an in-game measurement offline so it stops costing playtests.

**Trap:** two independent faults, both of which produced clean and believable tables. Omitting
the renderer's frustum cull left the population as the whole world including everything behind
the camera, which the projection then refused as near-plane crossings - 70% of the first run's
"results". Placing each camera at the maximum surface of its own section stood the viewer on a
hilltop every time, where nothing can be occluded by anything; that run reported 7.5% hidden
against 46-88% in game.

**Do:** reproduce every CPU decision that gates the population, and choose viewpoints the way
the terrain is actually occupied - the centre column's surface, not the section's maximum. Then
validate the harness against a real in-game figure at the same settings before trusting it;
this one matched the game's 0-1k band to within a point once corrected.

### G78 - A pass that activates a shader cannot be dropped between two draw passes

**Trigger:** inserting any GL work that binds its own program into the middle of a render pass.

**Trap:** the depth-pyramid build was moved between the opaque and water passes so the picture
would contain cached terrain but not depth-writing water. The engine refuses to activate a second
shader while one is in use - "Already a different shader (lodterrain) in use!" - so the build
failed on **every frame of an entire playtest**: 0 of 4,047. It failed safe, because a frame with
no picture draws everything, which is exactly why nobody would have noticed from the screen.

**Do:** release the current program around the insertion and take it back afterwards. Uniforms
belong to the program object rather than to the binding, so the pass that follows finds its values
untouched. And count the successes: `builds completed` against `builds attempted` is what turned a
silent total failure into a one-line diagnosis.

**Found:** 2026-08-24, session 45.

### G79 - A fence asked once and then deleted throws the work away

**Trigger:** any GPU readback polled with a zero timeout.

**Trap:** the classifier fenced each dispatch, asked once on the following frame, and deleted the
fence when the answer was "not yet" - abandoning that dispatch's results forever. It read **2 of
2,212** dispatches while paying 149us a frame for all of them, six times the cost of the pyramid it
was reporting on, and most of a 30 FPS drop. G71 says to ask and never wait, which is right; it
does not say to discard.

**Do:** keep the fence and ask again next frame, and do not start another dispatch while a result
is still outstanding. That alone makes the pass self-throttling at the readback rate. Report reads
against skips so a pass that is collecting almost nothing says so.

**Found:** 2026-08-24, session 45.

### G80 - Timing a pass that did not run dilutes the number it exists to produce

**Trigger:** a delayed GPU timer wrapped around work that can be skipped.

**Trap:** the pyramid timer opened and closed around builds that never happened - a minimised
window, a refused depth attachment - filing a near-zero sample each time. The client reported
**4.8us over 256,368 timed builds when 50,733 had actually run**, dragging a genuine 24us down
fivefold. That figure is the gate for the whole phase, and it was wrong in the flattering
direction.

**Do:** close the query but discard its result when the work did not happen, and print the sample
count beside the average so the two can be compared. A ring already tracking a measurement epoch
can discard by stamping the slot stale, which reuses a path that is already tested.

**Found:** 2026-08-24, session 45.

### G81 - A resource ceiling that silently refuses turns every measurement into a measurement of the ceiling

**Trigger:** any fixed pool the renderer falls back from gracefully.

**Trap:** the GPU arena's fixed 256 MiB refused 322 sections and left **35% of drawn terrain**
outside the batched path. Everything still drew, correctly, by the slower route - so the only
symptom was that batching and depth culling could not affect two thirds of the screen, and two
sessions of A/B comparisons through it measured the pool rather than the feature. Raising it took
coverage to 100% and the owner from 300 to 480 FPS.

**Do:** size the pool from the setting that determines the work, not from a constant, and check
the refusal counter before trusting any comparison taken through it. A ceiling that is a cap with
demand-driven commitment costs nothing when generous, so there is no reason to run one tight.

**Found:** 2026-08-24, session 45.

### G82 - Never infer where on screen a visual defect appeared

**Trigger:** the owner reports terrain flickering, vanishing or tearing.

**Trap:** a previous-frame depth test produced flicker while the camera turned. The obvious
mechanism is screen-edge clamping - the projection clamps a box's rectangle to the visible part
and applies that verdict to the whole section - and a guard was designed, built, checked and
shipped on that theory. The owner had seen the failures in the **middle** of the screen, and said
so as soon as the assumption was stated. The guard was aimed at the wrong place entirely, and the
inference had also been used to argue the underlying design was salvageable.

**Do:** ask where on the screen, at what distance, and whether it recovers on its own, before
proposing a mechanism. He answers precisely and immediately; the question costs one exchange and
this one would have saved a build, a guard, a set of checks and a wrong conclusion about the
design. Keep an exact-angle capture view-wide and label projected regions. Do not require the
defect under the crosshair: the angle that exposes it generally points the crosshair somewhere
else. In the current Phase 8 case, most affected meshes are inside visible terrain rather than at
the sky silhouette.

**Found:** 2026-08-24, session 45.

### G83 - A model that agrees with a sparse world is not validated by it

**Trigger:** checking a capacity or coverage model against this machine's caches.

**Trap:** the arena sizing model predicted 560 sections at the owner's draw distance and his
client reported 580 resident, which was written up as validation and into a check. It was the
opposite: his world is a partly-explored corridor rather than a full circle, so a model that
matches a **sparse** world's residency necessarily falls short of a populated one. The same
mistake had already been made once in the same session, reasoning about how much Phase 6 would
buy from band populations that a grown world would not have.

**Do:** state what the model counts and what the measurement counted before comparing them. Every
cache on this machine is far-band starved - the most developed covers 16,384 x 12,288 blocks at L6
- so no local measurement can confirm a model of a mature world, and the honest move is a margin
with the reason recorded rather than a number presented as derived.

**Found:** 2026-08-24, session 45.

### G84 - An std430 `uvec3` array does not have a twelve-byte stride

**Trigger:** packing three 32-bit words into an SSBO record.

**Trap:** the struct looks twelve bytes wide in source, but std430 arrays round a three-component
vector's stride to sixteen bytes. Using `uvec3[]` would add 33% to the packed arena while the CPU,
tests and telemetry continued calling the format twelve bytes.

**Do:** pull the buffer as scalar `uint[]` and index three words per record, or explicitly accept
and report a sixteen-byte GPU format. Pin the shader declaration as well as the CPU constants.

**Found:** 2026-08-24, session 46.

### G85 - A shared compute command layout constrains a new indirect draw type

**Trigger:** changing from indexed indirect draws to draw-arrays indirect draws while reusing a
compute cull that edits command slots.

**Trap:** `DrawElementsIndirectCommand` is five words and `DrawArraysIndirectCommand` is four.
Packing the latter naturally changes every later slot address, while the cull shader still writes
`commands[index * 5 + 1]`. The result is suppression editing the wrong commands.

**Do:** retain the five-word stride and pad draw-arrays commands until the producer, compute shader,
draw call and deterministic layout checks are deliberately migrated together.

**Found:** 2026-08-24, session 46.

### G86 - Geometry-format savings are not process-memory savings during dual publication

**Trigger:** validating a packed format beside the established representation.

**Trap:** twelve bytes versus eighty-eight is an 86.4% representation reduction, but publishing
both regional forms temporarily increases total arena memory, and legacy meshes remain resident
for fallback. Reporting the format ratio as total memory saved would claim a benefit the process
does not yet realize.

**Do:** report packed and expanded regional bytes separately during the A/B. After visual and timing
acceptance, stop retaining the expanded regional copy on the selected product path; measure total
process memory separately.

**Found:** 2026-08-24, session 46.

### G87 - Packing bytes can lose if it increases unique vertex work

**Trigger:** replacing indexed mesh vertices with procedural vertex pulling.

**Trap:** 0.3.85 reduced each regional opaque quad from 88 bytes to 12 and matched the picture, but
used draw-arrays expansion for six full shader invocations. The accepted indexed mesh shades four
unique corners and reuses two of them. On the primary driver the same scene fell from about 300 to
260 FPS—roughly 0.51 ms or 13% slower—so the bandwidth win did not pay for 50% more decoding.

**Do:** compare unique post-transform vertices, not only stored bytes or triangle vertices. For
packed quads, keep one reusable `0,1,2,0,2,3` index pattern and rebase four virtual corners per
record; retain the expanded path until total frame time proves the replacement.

**Evidence:** 0.3.86 made exactly that topology change. In the owner's same scene it remained
visually identical and restored packed performance to the exact same FPS as expanded batching.
The result isolates the extra unique vertex work as the 0.3.85 regression and establishes that the
12-byte decoder itself is neutral in this view; it does not establish a standalone FPS gain.

**Found:** 2026-08-24, session 46.

### G88 - Strict depth inequality is not a conservative occlusion verdict

**Trigger:** an HZB test compares a projected box's nearest depth with rasterized scene depth,
especially after one section becomes several independently culled clusters.

**Trap:** projection and triangle rasterization reach depth through different floating-point and
fixed-point steps. Treating every `nearest > farthest` result as hidden lets a representable rounding
difference cancel a coplanar draw. The failure looks like a normally shaped terrain piece flickering
at a very precise camera angle, including while stationary. A 4x4 cluster path multiplied the number
of independent decisions and made several more pieces show it; `.vhcull off` stopped all old and new
cases while clusters remained enabled, clearing the geometry ranges.

**Do:** reserve an explicit fail-open depth band and pin it in the CPU reference and shader. Start
from the actual depth representation rather than an arbitrary world-space distance, then measure
how much valid rejection remains. A pre-existing offline fixture reproduced the exact one-ULP
self-occlusion and should remain the regression case. A borderline verdict draws.

**Found:** 2026-08-24, Phase 8 owner playtest.

### G89 - A dependent experiment needs one authoritative switch

**Trigger:** a player-facing A/B requires several feature flags whose meaning depends on each
other.

**Trap:** Phase 8 accumulated seven controls as separately measurable stages: arenas, batching,
packed geometry, HZB, culling, same-frame cached depth, and clusters. A 0.3.88 follow-up looked like
the conservative depth margin had erased performance, but the log showed late depth initially off
and clusters `on, but idle` because packed drawing was off. Every individual command behaved as
documented; the experiment as a whole was still invalid, and asking the owner to maintain the
dependency graph was the defect.

**Do:** expose one master command that changes every prerequisite atomically, reports `ON`, `OFF`,
or `MIXED`, and logs the same state. Keep component commands for diagnosis, not ordinary setup. A
performance conclusion taken from a mixed state does not count.

**Found:** 2026-08-24, 0.3.88 Phase 8 follow-up.

### G90 - One command does not mean one experimental variable

**Trigger:** a master command spans several stages that were built and measured separately.

**Trap:** `.vhphase8 on|off` fixed hidden operator state, but it collapsed batching, HZB culling,
same-frame cached depth, packed geometry, and clusters into one comparison. When the complete stack
flickered and lost to legacy, that result could not identify which later addition erased the
substantial wins measured earlier. The state was valid; the experiment was too broad.

**Do:** keep one authoritative command, but give it named cumulative presets in implementation
order. Every preset must assign every dependent flag, not merely enable its new feature. Compare
adjacent settled presets and record the first visual or performance regression; only then narrow to
component diagnostics.

**Found:** 2026-08-24, 0.3.89 complete-stack owner comparison.

### G91 - An idempotent-looking preset can restart expensive publication

**Trigger:** a preset assigns the same enabled resource state already requested.

**Trap:** `RequestGpuShadow("on")` is intentionally an active rebuild request, not a harmless
boolean assignment. The first preset ladder called it for every active stage, so selecting `late`
while arenas were already on queued all 1,678 live sections for re-mesh. The flags were correct,
but the FPS comparison measured warm-up and every adjacent step would have repeated it.

**Do:** compare the requested resource state before invoking transition methods. Cumulative presets
may freely assign cheap feature flags, but they must preserve shared filled resources until the
preset actually crosses their ownership boundary. Log queued rebuild counts and treat any nonzero
unexpected count as a contaminated performance interval.

**Found:** 2026-08-24, first 0.3.90 preset-ladder test.

### G92 - A demand-driven producer cannot require its own first product

**Trigger:** bootstrapping persisted terrain through the ordinary render-selection walk.

**Trap:** stored cache rows register only key metadata, while the renderer skips selection until at
least one mesh exists. Selection is the path that requests meshes; mesh scheduling is the path that
starts asynchronous loads. With an empty dirty set the cycle produces no work at all. On a
5,317-section cache it logged 0 dirty/loads/mesh jobs at ten and thirty seconds, then waited 75.1
seconds for newly captured data to create the first mesh accidentally.

**Do:** give key-only persisted state an explicit bounded bootstrap planner that runs without an
existing mesh. Reuse async loading and all owning-thread budgets; do not mistake a zero-work period
for a throughput problem or solve it by raising queue limits.

**Found:** 2026-08-24, ordinary 0.3.90 join and source trace.

### G93 - Frustum culling before demand makes the camera a load switch

**Trigger:** combining visibility traversal with load/mesh request generation.

**Trap:** `CollectDrawNodes` rejects an out-of-frustum subtree before `RequestMesh` or child descent.
Residency is correctly independent of visibility, but demand is not: terrain behind the camera
remains unloaded or coarse until the player turns to look at it. A nearest-first scheduler cannot
repair obligations it was never given.

**Do:** keep the frustum authoritative for drawing, not for whether persisted coverage/refinement
can ever become eligible. Make orientation absent from demand ordering; service radial lanes fairly
and let turning change only which already-planned terrain is drawn.

**Found:** 2026-08-24, owner loading report and source trace.

### G94 - Appearance readiness can lag behind data readiness

**Trigger:** making persisted terrain load and mesh earlier than its client-only tint palette.

**Trap:** the first seasonal refresh can complete before any cache palette has registered its
grass, foliage, or water slots. New slots default to identity white, but a time-only 30-second
cadence treats the table as current. Geometry then appears promptly with visibly wrong colours and
snaps to the correct climate/season palette at the next refresh. Faster loading exposed the race;
it did not create the colour error.

**Do:** make newly registered appearance state invalidate the cadence immediately, keep its work
incremental and atomically published, and retain each affected mesh obligation until every tint it
uses is ready. Data-resident is not necessarily reveal-ready.

**Found:** 2026-08-24, first accepted 0.3.93 radial-loading playtest.

### G95 - A verdict transition is not necessarily a draw-state transition

**Trigger:** ranking commands that alternate among several diagnostic verdicts in a GPU cull
capture.

**Trap:** `visible` and `background` are different explanations but both leave the command drawn.
The 0.3.99 capture ranked 6,592 of those harmless transitions ahead of 8,666
`occluded/background` transitions that actually switched drawing off and on. A plausible sky-edge
story then dominated the investigation even though the owner's visible failures were mostly
inside terrain.

**Do:** define the externally observable state first. Count explanatory verdict changes for
context, but rank only cull/draw transitions; separately track whether a command identity appeared
or disappeared before compute. Capture every upstream bucket that can change the downstream depth
picture, and retain stable identities and screen regions so the report can be matched to the
owner's observation.

**Found:** 2026-08-24, 0.3.99 flicker capture and 0.3.100 diagnostic correction.

### G96 - A mip texel covers 2^level pixels, not one over the level's texel count

**Trigger:** converting a screen-space rectangle into texel indices at a chosen pyramid level.

**Trap:** mip dimensions halve with floor, and the reduction folds any leftover odd row or column
into the LAST texel, so a level-L texel stands for exactly `2^L` source pixels with the final texel
absorbing the remainder. Scaling normalized bounds by the level's texel COUNT assumes an even
`1/count` share instead, and the two agree only while `levelSize * 2^level == screenSize`. The
computed index is never larger than the true one, so the far edge of the sampled rectangle falls one
texel SHORT - and the texel dropped that way is the one holding whatever lies beyond an occluder's
silhouette. Terrain peeking over a ridge was judged hidden, which the conservatism rule forbids
outright.

**Work the arithmetic for the real display, not an assumed one.** The drift begins at the first
level whose size has gone odd, and the two axes generally differ. On the owner's 1920x1080 the
height chain reaches 135 and then 67, so `67 * 16 = 1072` against 1080 and every level from **4**
up is affected; the width chain reaches 15 and then 7, so levels **8** and above are affected too.
Sessions 50 and 51 wrote this up for an assumed 2560x1440, where the onset is level 6 vertically and
width happens to divide exactly - which understated how much of the pyramid was involved. A
dimension that does divide exactly shows nothing at all, so a single tested resolution can hide the
fault completely.

**Do:** anchor the rectangle in screen pixels first, then shift right by the level, then clamp the
far edge to `levelSize - 1` - that clamp is what honours the fold, because the leftover pixels
genuinely live in the last texel. Expect a box to touch one more texel than the level was sized for
and keep any span guard strictly-greater-than, or the anchoring converts real culls into fail-opens.

**Found:** 2026-08-24, session 50, the cause of the Phase 8 precise-angle flicker. Resolution
arithmetic corrected 2026-08-25 from the owner's log, after two write-ups assumed the wrong display.

### G97 - A reference implementation that mirrors a shader cannot catch a shared assumption

**Trigger:** relying on a CPU twin of GPU logic, deliberately written statement-for-statement, to
prove that logic correct.

**Trap:** the arrangement is designed to keep the two identical, so it detects divergence and
nothing else. G96 lived in both copies at once and 5,073 assertions passed over it for several
sessions, because every check compared the test against its own twin rather than against the
artifact the test is supposed to describe. The pyramid's real texel footprints were never tied to
the projection's arithmetic anywhere.

**Do:** make at least one check cross the boundary - build the other artifact for real (reduce an
actual pyramid at an actual screen size) and assert the verdict, not the intermediate arithmetic.
Choose dimensions that are hostile rather than convenient: a size that divides exactly at every
level cannot expose an alignment fault. And when a fix is proposed for a defect a mirror missed,
run the fixture against the UNFIXED code first; a fixture that does not fail before the change is
not evidence that the change was needed.

**Found:** 2026-08-24, session 50.

### G98 - A figure measured over randomly placed cameras carries seed noise; quote the spread

**Trigger:** citing a single percentage produced by an offline harness that samples camera
positions and yaws.

**Trap:** `HzbField`'s widening result was recorded as "eight hides 25.0%" and quoted that way for
sessions, including inside a source comment justifying a shipped constant. Re-running it on
2026-08-24 gave 18.4% and 25.6% from two camera seeds under otherwise identical conditions - a
seven-point spread from the seed alone, larger than the effect of the 0.3.101 mapping correction or
of a 350-versus-192-block vanilla distance. The decimal place implied a precision the measurement
never had, and a later session could easily have "detected a regression" that was only a different
seed. The same run also showed the recorded "sixteen adds about 2.5 points" was really 3.9 to 5.4.

**Do:** run at least two seeds and report the range, not a single value. Prefer the property that
is stable across seeds - here the ORDERING of wide-4, wide-8 and wide-16, which held in every run
and is what the choice of eight actually rests on - and gate decisions on that rather than on a
midpoint. When quoting such a figure in source or docs, name the seed, the cache and the modelled
view distance beside it, because all three move it. See also G73 on cross-checks whose noise floor
is above zero by construction.

**Found:** 2026-08-24, re-measuring the widening figure after the 0.3.101 texel-mapping fix.

### G99 - Shipping ahead of a validation gate does not complete the gate

**Trigger:** a feature is made the product default on an explicit owner decision before its plan's
hardening or portability matrix is complete.

**Trap:** later summaries naturally treat "shipped and accepted" as "the plan finished." That
silently converts unrun checks into implied evidence, or lets a couple of visible evidence gaps
replace the actual remaining phase. Retiring one of those checks later has the same risk: retirement
removes work from scope; it does not make the result portable, measured, or passed.

**Do:** mark every affected gate explicitly as PASSED, RETIRED, or OPEN. Preserve the evidence
boundary for retired checks, and keep the phase open until its remaining work is completed or the
owner explicitly retires the phase itself.

**Found:** 2026-08-25, session 54, when the accepted 0.4.0 default obscured the still-open Phase 9
hardening boundary.

### G100 - A lower development version cannot outrank a preserved higher test zip

**Trigger:** returning a development line from a premature minor promotion to the next patch on
the earlier minor line while copy-only rollback artifacts remain in the normal Mods folder.

**Trap:** Vintage Story selects the highest version. Copying 0.3.104 beside the preserved 0.4.0
looks like a successful install but an ordinary launch still loads 0.4.0, so any observation would
be attributed to the wrong binary. The repository rule correctly forbids silently deleting or
moving the rollback zip; version demotion and ordinary Mods-folder selection are therefore
incompatible without a separate explicit owner decision.

**Do:** run the lower version through the repository's isolated add-mod-path runner, which selects
the current build independently. If ordinary play must select it, ask the owner explicitly what to
do with the higher rollback artifact; never hide that operation inside packaging.

**Found:** 2026-08-25, session 55, after packaging and copy-installing 0.3.104 beside 0.4.0.

### G101 - A dependent feature can invalidate a format-only comparison

**Trigger:** comparing packed and expanded geometry while leaving clustered drawing enabled.

**Trap:** clusters consume packed records. Turning packing off therefore makes clusters idle too,
so the pair changes both geometry decoding and command granularity. The results may look stable and
still be incapable of answering the format-cost question.

**Do:** pin dependent stages to the same effective state in both halves. The valid Phase 9 ABBA
matrix held clusters off and changed only packing; record effective-path telemetry beside requested
switches.

**Found:** 2026-08-25, session 56.

### G102 - A completed benchmark can still have silently empty telemetry

**Trigger:** a log sentence evolves while the benchmark parser still matches its older shape.

**Trap:** route timing and CSV publication can succeed even when GPU timer and arena arrays are
empty. Treating completion as parser validation loses the exact evidence the run was meant to
collect.

**Do:** assert expected sample cardinality before interpreting a run, and preserve the raw log so a
parser correction can recover it. The Phase 9 runner now understands split-near/split-far timers,
upload tails, and per-format live/committed arena bytes.

**Found:** 2026-08-25, session 56.

### G103 - An aggregate bound over descendants is redundant where a per-item bound already exists

**Trigger:** adding a bound that unions over children when each child already carries its own.

**Trap:** at a leaf the aggregate IS the item's own bound, and usually a looser version of it - the
subtree box unions the passes the per-section box splits. A looser box can only reject a subset of
what the tighter test already rejects, so the new work is redundant exactly where it fires most
often. Session 57 measured three of five views rejecting only single-mesh nodes, which removed
draws the per-section test was already removing.

**Do:** establish that the new bound is tighter than the existing one somewhere that matters before
funding it, and measure the cost of the thing being optimised first. The quadtree walk this was
aimed at costs 44.3 us of a roughly 2000 us frame, so 2% was the whole ceiling.

**Found:** 2026-08-26, session 57.

### G104 - Assuming unknown space is open makes it a source, not just a hole

**Trigger:** any flood, light or spread where absent data is resolved toward "open" for safety.

**Trap:** open air is also an emitter. In session 57 the cave rule seeded daylight from the edge of
its working window and from absent neighbours, both of which are the conservative choice - and both
became false illuminants that rescued caves the rule existed to remove. A window margin equal to
the light's own reach put its wall exactly in range, and a mesh job with no diagonal neighbours had
four section-sized blocks of imaginary sky against its corners. Together they were the difference
between removing 15.5% of the geometry and 32.7%.

**Do:** keep an assumed-open boundary further away than the effect can travel, and supply real data
for every direction the effect can arrive from - including diagonals, which the mesher never needed
and the flood does.

**Found:** 2026-08-26, session 57.

### G105 - A harness built beside the feature it measures can agree with it and still be wrong

**Trigger:** validating an optimisation against an offline model rather than against the game.

**Trap:** session 57's cave harness and the shipping code agreed with each other across every
sample, level and configuration, and both disagreed with the game by SIGN: the harness measured a
third of the geometry removed, the game measured 2.9% added. Two rounds were spent trusting the
harness over the owner's report.

**Do:** make the harness call the shipping function rather than a model of it (`cavefield
--shipping`), and treat any harness that has never been reconciled against an in-game number as an
unvalidated instrument. When a person's observation contradicts a measurement, instrument the
place they are standing.

**Found:** 2026-08-26, session 57.

### G106 - A direction-sampled visibility test must be shown to converge before it is quoted

**Trigger:** deciding what is visible by testing a finite set of ray directions.

**Trap:** too few directions miss real sight lines and over-remove; denser lattice directions that
step more than one cell per move let sight slip through one-block walls and under-remove. Session
57 measured 51.1%, 42.4% and 38.9% over 26, 98 and 290 directions - the two errors bracket the
answer rather than converging on it, and any single figure from that curve is an artefact of its
sampling.

**Do:** use traversal that visits every cell a line passes through, and demonstrate the answer
stops moving as the direction count rises before quoting it. Diffuse propagation is the safe
fallback: a straight path is one of the paths a spread takes, so a budgeted flood can never remove
something a straight ray of the same length could have reached.

**Found:** 2026-08-26, session 57.

### G107 - Post-transform geometry must use one effective coverage view on both sides

**Trigger:** transforming a section transiently for one mesh build while adjacent coverage still
comes from canonical snapshots.

**Trap:** Session 57's cave pass rebuilt the current section with hidden air filled, but vertical
face collection read the old `MeshJob.Self` and immutable neighbour snapshots. Every filled column
therefore saw the cave air that used to be beside it and emitted a wall; multi-column cavities
became lattices of invented faces and cave culling added 2.9% geometry in game. A harness that
pre-filled before meshing concealed the ownership split.

**Do:** one operation must own one coherent effective-coverage result. Session 58's
`LodCaveCull.Prepared` supplies both the rebuilt self and matching immediate-neighbour boundary
classification; the shipping harness enters through `LodMesher.BuildMesh`. Pin internal and
cross-section cases. The human-proven result changed the same 1,730 meshes from 88.6M to 66.4M
opaque vertices instead of 91.1M.

**Found:** 2026-08-26, session 58.

### G108 - A bounded fail-open window cannot prove a large component globally enclosed

**Trigger:** deciding whether an air/fluid component is sealed from a local window whose unknown
edge is treated as exterior.

**Trap:** a globally sealed cave network that enters two sides of the window is locally
indistinguishable from a useful through-tunnel into unknown space. Recentring the same window for
every section does not add knowledge: a component larger than the window can escape every local
decision. Increasing light reach changes the band but does not prove global enclosure.

**Do:** either retain such components and state the limitation, or classify connectivity across
section boundaries with explicit unknown-frontier state. Real surface portals must be distinct
from the boundary of current knowledge. Add retained-by-unknown telemetry before arguing which case
dominates.

**Found:** 2026-08-26, session 58, after 0.3.115 left large dry underground networks.

### G109 - A one-cell bridge fixture overstates pruning value in volumetric terrain

**Trigger:** choosing a graph-pruning algorithm from a narrow synthetic tunnel and dead branch.

**Trap:** bridge-tree pruning removes a branch only when one graph edge is its unique connection.
Natural caves are wide: adjacent columns create parallel routes and rooms create loops, so even a
dead-looking branch often belongs to a non-bridge component and is retained. Contracting all dark
heights in one X/Z column can create additional conservative shortcuts inside vertically complex
connected networks. The fixture passes while real-cache and live gain remain nearly unchanged.

**Do:** measure reason/topology distributions in real data and include wide branches, loops,
stacked cave layers, rooms, and complex mouths in fixtures. A passing minimal topology test proves
correctness for that shape, not expected value in worldgen.

**Found:** 2026-08-26, session 58. The 0.3.115 refinement added only about 0.3 percentage points in
the owner's settled scene.

### G110 - Water-filled space is geometry, not air, in the LOD snapshot

**Trigger:** expecting an air-cavity fill to remove flooded caves.

**Trap:** capture reads `BlockLayersAccess.FluidOrSolid`; water is a stored run marked
`FlagWater`, and the cave occupancy builder treats every run as occupied. A flooded chamber
therefore contains no dark air for the culler to replace. Partially flooded caves can lose some air
while water geometry and the terrain faces visible through it remain. Treating water as plain air
would instead let daylight and connectivity leak through oceans.

**Do:** classify fluid components separately. Keep anything connected to an exposed ocean/lake,
real opening, or unknown frontier; only a fully enclosed known fluid component is eligible for
absorption or internal-geometry suppression. Never borrow water as an opaque cave fill.

**Found:** 2026-08-26, session 58.

### G111 - A large fail-open bucket is not the same as a recoverable one

**Trigger:** seeing one conservative rule account for a large share of retained geometry and funding
a fix aimed at that rule.

**Trap:** Session 59's first global prototype kept 29.5% of estimated subterranean geometry as
"unknown frontier", which looked like the obvious target. Replacing component-granularity unknown
handling with pseudo-portals - the stance the shipping rule already takes at its own window wall -
deleted that verdict entirely and gained **0.2 percentage points**. The geometry moved intact into
route retention, which rose from 9.3% to 34.2%, because those components were never undecidable
*because* they touch the frontier: they are colossal networks that also carry many genuine surface
mouths. Removing one excuse simply handed them to the next rule.

**Do:** attribute retention exactly before funding a fix, and check where a bucket's contents would
*go* if the rule were relaxed. Run the classification twice - once with the rule, once without - and
charge the difference, rather than inferring which rule mattered from the size of its share.

**Found:** 2026-08-26, session 59.

### G112 - Keeping every route between entrances keeps deep interior, not passages

**Trigger:** preserving connectivity between cave mouths by retaining the graph structure that joins
them.

**Trap:** a natural cave system is overwhelmingly one 2-edge-connected blob (G109), so "keep every
route between two entrances" keeps its entire core, including regions hundreds of blocks from any
mouth that no sight line could ever cross. Measured over the owner's real cache this held 34.2% of
estimated subterranean geometry - more than the shipping rule removes in total - while the branch
peel that was supposed to trim it shed only about 5% of what it examined.

**Do:** bound routes geometrically, not just topologically. Keeping a route span only within a slack
distance `W` of a shortest mouth-to-mouth path cut route retention to 3.6% and roughly doubled total
removal to 62.9% at reach 32, with the curve flattening below `W` of about 32 - one light-reach of
slack. A cycle does not fool a distance test the way it defeats a bridge test. Note the cost: this
is the one rule in the family that can remove geometry a player could actually see, so it needs
human visual acceptance, not only a geometry total.

**Found:** 2026-08-26, session 59.

### G113 - Daylight reach is bounded by the local window's margin

**Trigger:** raising the cave rule's light reach to protect deeper terrain, such as the underside of
a large overhang.

**Trap:** `LodCaveCull` treats its 3x3 window's outer wall as open sky so the unknown fails open,
which makes that wall a light *source*. The margin is one full section - 64 columns at L0 - so the
reach must stay under it. At reach 64 wall light arrives at the centre-section boundary with exactly
zero budget and is rejected only because the flood discards non-positive values; at reach 128 it
penetrates 64 columns into the centre section and lights all of it. The failure is not visual damage
- false light keeps geometry - but the saving disappears entirely, which is the same effect Session
57 measured as the difference between removing 15% and about 30%.

**Do:** treat reach and margin as one coupled constraint. Keep any mesh-time reach at 64 or less at
L0, and satisfy a larger reach by moving classification out of the window rather than growing it:
the workspace is three arrays over `(grid + 2*margin)^2 * worldHeight` per mesh thread, so a margin
that matches a 128-block reach costs about 2.8x the memory on every mesh thread. Sections without a
classification should simply not be culled. Session 60 measured the accepted surface-only rule on
the same 40-section sample: reach 64 removed 26.88% of 1,554,740 estimated vertices, while reach 96
retained 20,276 more (1.30% of baseline) and reach 128 retained 73,996 more (4.76%). The owner chose
64.

**Found:** 2026-08-26, session 59, when the owner directed reach to expand for overhang safety;
quantified and closed 2026-08-27, session 60.

### G114 - A long visible tunnel can have no exterior seed inside a local window

**Trigger:** preserving a straight passage only when a surface mouth or exterior seed is present in
the current mesh job's bounded data window.

**Trap:** the middle section of a long straight tunnel through a mountain contains neither mouth.
The complete passage is visible from outside, but every local cell looks like part of a sealed
corridor, so a seed-requiring sight pass plugs the middle. A fixture that puts a mouth inside the
centre or neighbour section proves only a short tunnel and misses the actual ambiguity.

**Do:** when a solid-free lattice line crosses the complete available window, fail open and retain
it even if its real mouths are beyond the snapshots. Put both fixture mouths outside the 3x3 window
so the test exercises the same state as the failing middle section. Record the unavoidable cost: a
globally sealed, perfectly straight corridor crossing the local window can also survive. Only a
global classifier can distinguish the two, and the owner accepted the conservative local choice.

**Found:** 2026-08-27, session 60, after version 0.3.118 plugged the owner's intentionally straight
east-west mountain tunnel; fixed in 0.3.119.

### G115 - An exact sightline is thinner than the visible passage around it

**Trigger:** retaining only cells touched by the mathematical line that proves a tunnel visible.

**Trap:** the open core survives, but a one-block floor hump or nearby wall irregularity can sit
just outside the ray and be filled into the tunnel. The visibility proof is correct while the
resulting tunnel shape is visibly wrong.

**Do:** grow a small fixed clearance volume from the proven ray, stop expansion at solid terrain,
and measure the geometry cost. Never use the halo as an unbounded flood or seed it from ordinary
daylight, because either change restores hidden networks. Session 60's accepted four-block,
all-26-direction halo retained about 2,250 estimated vertices on a 1,554,740-vertex real-cache
sample (0.15%) and had effectively unchanged paired harness wall time.

**Found:** 2026-08-27, session 60. Version 0.3.120's one-block vertical guard was deliberately
superseded by 0.3.121's four-block all-direction clearance.

### G116 - PowerShell archive inputs can flatten a mod's asset tree

**Trigger:** replacing `scripts/package.sh` on a Windows host without Bash by recursively
enumerating files and passing their full paths individually to `Compress-Archive`.

**Trap:** the resulting zip can contain the correct files and root DLL while flattening
`assets/vintagehorizons/shaders/...` into root-level filenames. Its entry count and manifest look
plausible, but Vintage Story cannot resolve the shader assets. Installing it would turn a packaging
substitution into a broken playable artifact.

**Do:** archive from the assembled mod directory as a directory tree (without a wrapping folder),
then inspect the zip before installation. Require the DLL and manifest at the root, shader entries
under their exact `assets/vintagehorizons/...` paths, the licence present, no PDB, and matching
source/destination hashes. Session 61 caught and replaced the flattened 0.3.124 candidate before it
left `dist/`.

**Found:** 2026-08-27, session 61.

### G117 - A shared distance uniform does not make every shader part of the terrain wall

**Trigger:** removing Vintage Story's render-distance fog wall for extended terrain.

**Trap:** an official asset search finds radial `viewDistance` expressions in eight vertex programs,
but only five belong to the terrain renderer. `standard`, `instanced`, and `entityanimated` control
general objects, instanced content, and entities; moving their fades changes behavior outside the
terrain wall. The terrain programs are `chunkopaque`, `chunktopsoil`, `chunktransparent`,
`chunkliquid`, and `chunkliquiddepth`. Their earliest distance effect begins at 72.5% of the
uploaded distance. Raising the saved client view distance changes streaming and culling, patching
every `ShaderProgramBase.Uniform` upload inserts Harmony into a high-frequency path, and copying
engine shaders creates brittle versioned assets.

**Do:** intersect shader evidence with the official renderer call sites, then use an exact
terrain-only allowlist. Rewrite `viewDistance` at low-frequency shader activation plus the
liquid-depth program's explicit late setter. Derive the replacement from the real cull radius,
outer chunk vertex, camera offset, and earliest terrain-fade ratio; do not tie it to distant-cache
reach. Leave atmosphere, the saved setting, engine visibility range, general/entity fades, and
`viewDistanceLod0` alone. Fail open per pass, diagnose once, make hooks inert before exact-ID
unpatching, and verify reload/deferral/disposal lifetimes.

**Found:** 2026-08-27, session 62; corrected and narrowed by sessions 63-64.

### G118 - A terrain-threshold wall is not atmospheric fog

**Trigger:** a request to remove a distant "fog wall" or white render-radius circle.

**Trap:** the phrase describes the visible symptom, not permission to change every fog-like effect.
Ordinary clear-air haze and weather atmosphere are intentional world rendering. A terrain-edge fade
can produce a pale circular boundary at the draw threshold without making ambient haze itself a
defect. Removing both may look pleasing in one scene while silently changing the product beyond the
owner's request.

**Do:** write the product boundary before touching source. Preserve the complete ambient result
unchanged and independently identify only the official terrain-threshold mechanism. Verify the
missing radius and unchanged atmosphere as two separate acceptance claims. If a broader effect was
already shipped, preserve its release history but reopen a correction rather than retroactively
calling the broader behavior accepted.

**Found:** 2026-08-27, session 63, when the owner rejected 0.3.125's disclosed clear-air haze
subtraction. Corrected and human-accepted in 0.3.127, session 64.

## Reversals and disproved claims

### R1 — Compression and SQLite writes do not belong on the render/game thread

Earlier synchronous save batches measured roughly 10–22 ms average and about 49 ms peak. Compression and writes were moved to `LodStorageThread`; only immutable snapshot creation remains on the owning thread.

Do not reintroduce inline serialization for convenience.

### R2 — Render-demand cache reads should not block a frame

Inline demand loads measured multi-millisecond averages and peaks near 30 ms. Render-driven reloads now go through the storage worker and publish later. Release 0.2.1 also changed cold-cache capture so results wait in order for a background reload; the prior path measured as high as 113 ms on the game tick.

Do not reintroduce synchronous decompression in either path.

### R3 — Draw-time frustum rejection alone is not a complete renderer scalability strategy

Draw-time culling reduced submitted draw calls, but it does not prevent whole-tree traversal, off-screen mesh requests, dirty-set scans, or far-plane scans. Preserve the measured draw win while adding visibility-aware traversal with residency kept separate.

### R4 — Silently dropping server requests is never backpressure

The server previously dropped requests when its cache was unavailable or a queue was full. Because clients retained the in-flight markers, enough silent drops stopped all later terrain transfer. Explicit refusal is the settled behavior.

### G119 - A stored palette colour packs red in the LOW byte

**Trigger:** feeding `LodPaletteEntry.Color`, `StableColorOf`, or any stored LOD colour into a new
consumer.

**Trap:** it is not `0xRRGGBB`. The mesher writes `color & 0xFF` as the RED vertex byte and the
vertex shader reads it the same way, so the packing is effectively `0xBBGGRR`. A new block-texture
table decoded it the conventional way, swapping red and blue on every textured surface: tan sand
(210,180,140) drew as (140,180,210), a light blue, and brown soil as blue-grey. It hit the whole of
level 0 rather than the band, because a textured quad takes its colour from that table too.

**Do:** decode through `LodBlockTextureRegistry.Channels`, and keep the check that ties it to
`LodPackedQuadFormat.Encode` rather than to a remembered convention.

### G120 - `TextureSubIdForBlockColor` is not the up face

**Trigger:** asking the engine for "the block's texture" to sample it.

**Trap:** that property answers "what colour represents this block" - for the map, for particles -
not "what does its top look like". For grass-covered soil it is the SIDE, whose texture is grass
across its top half and bare dirt across its bottom half. Tiled onto a top face it draws every
block split between grass and dirt, and its average is far browner than a top face, so
normalisation against it shifts the colour as well.

It is still worth having as a fallback: switching to it cut blocks with no resolvable texture from
976 to 46.

**Do:** resolve by face name first (`up`, `all`, `top`), and use the block-colour texture only when
a block names none of them.

### G121 - `specialSecondTexture` is the side fringe, not the top grass

**Trigger:** compositing the grass overlay that makes soil look grassy.

**Trap:** measured off the game's own `block/plant/grasscoverage/normal.png`, its mean alpha per row
is 255 for eight rows and then 128 for the remaining twenty-four. It is a grass edge designed to
hang over dirt down a vertical face. Composited flat onto a top face it draws solid grass across one
part of every block and half-transparent dirt across the rest. The owner reported "half dirt" twice
before this was found.

The same file keeps `normal-top.png` at alpha 255 throughout, and a soil block names it under the
`particletop` texture key.

**Do:** use `particletop` for top faces and treat `specialSecondTexture` as a last resort.

**Do:** read the actual PNG before reasoning about what an overlay contains. Two minutes of
measuring the alpha profile settled what two builds of inference had not.

### G122 - Correct minification erases the texture you added

**Trigger:** sampling a real block texture on distant terrain and wondering why nothing changed.

**Trap:** a 32-pixel tile shrunk into a few screen pixels is averaged by the hardware down to that
tile's own mean - which is the entire point of mipmapping. If the texture is applied as variation
around a block's colour, "texel equals its own mean" is "variation equals one", so the whole feature
multiplies by one and switching it off is indistinguishable from leaving it on. This happens far
closer than intuition suggests, because ground is seen at a grazing angle.

**Do:** choose the sample level explicitly rather than letting the hardware infer it, and expose how
far above the correct level to reach. Physically correct is invisible here.

**Do not** describe this averaging as a safety property. It was presented that way one build before
it became the central obstacle.

### G123 - Normalise by what is actually sampled, not by what was intended

**Trigger:** dividing a texture sample by an average to preserve a surface's colour.

**Trap:** the average has to describe the exact thing sampled. A grass overlay refused for any
reason - a different atlas page, a missing texture - while the normalisation had already switched to
the grass composite means dividing a *soil* texture by a *grass* average. Soil carries more blue
than grass, so blue inflated roughly threefold and grassy ground went pale.

**Do:** carry both means and let the code that decides whether the overlay is used pick the matching
one, rather than computing the mean where the decision is not yet known.

### G124 - Vanilla's ground answers for its water, and it is not telling the truth

**Trigger:** using per-chunk ownership to decide whether cached water should draw.

**Trap:** ownership asks whether the engine is drawing a chunk, and the chunk's *ground* answers.
The engine's water is a separate pass with a shorter reach, so there is a ring where it draws the
bed and no longer draws the river. Inside that ring the mod suppressed its own water because vanilla
"owned" the cell, and vanilla drew none - a measured stretch of dry riverbed with sharp
chunk-aligned edges, in both rivers and lakes.

**Do:** never let ownership suppress cached water, in the fragment shader or in the whole-section
skip. Cached water underneath vanilla's own water is hidden and costs a little overdraw; cached
water missing is a hole in a river.

**Superseded in 0.3.150, deliberately, and with the reasoning recorded.** Cached water is now
under the ownership mask at every distance, with no outward allowance at all. Two things changed
the balance. First, cached water no longer writes depth (G126), so suppressing it where vanilla
draws its own costs nothing and failing to suppress it is what put a flat sheet inside live
terrain - the owner's repeated report. Second, the ring this entry depends on is pushed out of
range by this mod's own horizon hook: `VanillaHorizonEffects` rewrites `chunkliquid`'s
`viewDistance` so the 0.725-to-0.8 alpha fade lands beyond the furthest vertex the engine's
culler will submit, which means vanilla's water does not fade at all while this mod runs.

That second argument is source-traced, not measured, and the hook fails open per pass. **If dry
riverbeds return, this entry is live again** - and the answer is a better ownership signal, never
a radius (G131).

### G125 - Per-cell ownership is far too sparse to hide anything the player is standing beside

**Trigger:** reaching for the vanilla readiness mask to suppress cached geometry in the near
field, for water or for anything else.

**Trap:** ownership is not "vanilla is drawing here". It is proven per 32-block cell only where
the engine reports a chunk both drawn AND holding mesh pool locations, and only once that
observation commits. A real client log during ordinary play showed **104 owned cells against
2,953 still pending**, with 33,506 cells denied for holding no geometry and 59,798 denied as
beyond the draw range. A rule gated on ownership therefore fires almost nowhere near the player,
and the change looks like it never shipped.

**Do:** read the `vanilla readiness:` line of the periodic log - it carries the owned and pending
counts - before designing against ownership at all.

**Amended in 0.3.150.** The original advice ended "use a plain radius for anything in the near
field", and that is now wrong twice over: a radius was rejected in play on sight (G131), and the
sparsity is far less dangerous than it looks once the failure mode is soft. Cached water no
longer writes depth, so a cell the mask has not proven costs a faint tint under real water rather
than a sheet in front of it - which is what made ownership usable for water after all. Where a
denser footprint is genuinely needed, dilate the one you have.

**Found:** 0.3.140, from a water fix that was measured, built, shipped, and did nothing.

### G126 - Vanilla's water is drawn in a LATER render stage than anything this mod draws

**Trigger:** any cached surface that writes depth and has a vanilla counterpart drawn outside the
opaque stage.

**Trap:** the mod registers at `EnumRenderStage.Opaque` at order 0.5 and vanilla terrain is 0.37,
so cached ground correctly draws after vanilla's ground. Vanilla's *water* is not in that stage:
`SystemRenderTerrain` renders the liquid pool from `RenderOIT`, in the later OIT stage. The
engine leaves `GlDepthMask(true)` on through the opaque stage and the mod never clears it, so
cached water writes depth before vanilla's water is drawn and depth-rejects it. Nothing errors,
nothing is missing, and the cache's flat sheet simply stands in for the real animated surface.

**Do:** "we draw after vanilla" is a claim about one stage. Check which stage the vanilla
counterpart actually renders in before relying on ordering, and treat a depth write in the opaque
stage as a claim over every later stage too.

**Found:** 0.3.141, source-traced from the decompiled client after the owner reported that nearby
water looked like cache water.

### G127 - Coverage changes cost walls, and the surface delta will not tell you

**Trigger:** costing any mesher change that alters what counts as cover, rather than one that
adds faces directly.

**Trap:** giving terrain slabs their real half height added 20% more flat surfaces and **38% more
walls**, for +32% overall. The walls are the whole point - a slab beside a full block exposes the
top half of that block's side, which used to be culled outright because the slab claimed the
entire cell - but nothing about "lower a surface by half a block" suggests that walls are three
quarters of the bill. Slabs buried under another block, where the added faces are sealed inside
solid ground and genuinely wasted, were only 12,134 of 158,754.

**Do:** split any geometry measurement by face orientation before quoting a number, and mesh the
real cache twice with the shipping mesher rather than counting faces in a reimplementation. See
`slabfield` in the checks project.

**Corrected in 0.3.143:** "buried" was too narrow a boundary for the useful work. The exact sample
contained 158,754 slab runs but only 65,624 columns whose highest solid run was a slab. Preserving
those outdoor slabs, including ground under water and thin cover, while leaving lower cave and
overhang slabs at the established full-block LOD approximation reduced the clustered delta from
31.52% to 7.84%. The landscape boundary, not merely whether a slab is immediately sealed, is the
high-value fidelity boundary.

**Found:** 0.3.140, after the owner measured 300 to 270 FPS in one scene.

### G128 - Better rectangle covers cannot recover geometry the fidelity rule requires

**Trigger:** optimizing a large geometry regression after a shorter block changes which neighbour
surfaces are exposed.

**Trap:** assuming a stronger greedy cover or merging render-equivalent materials will turn exact
slabs back into roughly cube-priced geometry. A dedicated alternate cover removed only a few
thousand quads and slightly worsened the relative clustered delta, 31.52% to 31.59%. Palette
equivalence removed 8,464 slab quads but worsened the relative delta to 35.34%. Both optimize the
packing of faces that still have to exist; neither restores the broad cover planes a full cube
provided.

**Do:** first decide where exact half-height fidelity is valuable. The highest-solid-run policy cut
the same clustered delta to 7.84% with no new draw clusters. Only then optimize representation, and
keep rejected prototypes measured and reverted.

**Found:** 0.3.143, by paired real-cache meshing of both rejected alternatives.

### G129 - A linked worktree has a `.git` file, not a `.git` directory

**Trigger:** a test or build helper discovers the repository root by walking upward until it finds
`.git`.

**Trap:** requiring that marker to be a directory. In a linked worktree `.git` is a text file that
points at the shared repository metadata. The slab static checks skipped it, walked into the
primary checkout, and silently validated the other branch's assets.

**Do:** accept either a file or a directory as the repository marker, and keep the check rooted in
the worktree whose binaries or assets are under test.

**Found:** 0.3.143, when a linked-worktree shader check disagreed with the file being edited.

### G130 - `Use()` re-binds the shared includes' samplers, per program, into global state

**Trigger:** binding a texture for a shader program and then activating any program - including
that same one - before the draw.

**Trap:** `ShaderProgramBase.Use()` re-binds every sampler the shared includes declare -
`shadowMapFar`, `shadowMapNear`, `sky`, `glow`, `liquidDepth` - to whichever texture unit the
LINKER assigned that name **in that program**. Those numbers are per program, and a mod's shader
variants declare different sampler sets, so a unit that is free in one is not free in another.
The sampler *uniform* is per-program state and survives; the unit *binding* it points at is
global and does not.

The mod's opaque pass never saw it, because the indirect path re-applies its frame uniforms
immediately after activating the packed program. The water pass did: `prog.Use()` in the
indirect bucket's `finally` re-ran the engine's binds, and nothing re-applied anything before
the water draws. The seam field sampled another texture, read approximately zero, and the shader
reads zero as "distance zero from vanilla" - full band strength, across the whole field window
and nowhere else. A flat square on water and thin cover, with correct ground beside it, for four
builds.

**Do:** treat `Use()` as clobbering every texture unit this mod owns, and re-bind them after any
program activation that is not immediately followed by a full frame-uniform apply. Choosing a
"high enough" unit number is not protection: the assignment is per program and not yours.

**Do not** attribute a wrong-looking region to the feature whose data is wrong. Paint the
candidate passes in different colours first; the defect was in the pass, not the feature.

**Found:** 0.3.149, after the owner reported that a debug square turned green on water but stayed
red on flowers - and thin cover is drawn in the water pass.

### G131 - A distance test is a circle wherever it is measured from

**Trigger:** hiding, fading, or correcting cached geometry by comparing a distance against a
threshold, in the shader or on the CPU.

**Trap:** the result is a perfect circle, and a perfect circle is a shape the world does not
contain. It reads as an effect painted over the terrain rather than as terrain, and shrinking it
does not help - 0.3.141 used 0.70 of the view distance, 0.3.144 used an absolute 48 blocks, and
both were rejected in play on sight. The same applies to a bound that only *permits* suppression
inside a radius: past it, nothing suppresses, and cached geometry draws into live vanilla chunks.

**Do:** express every such boundary in the world's own grid. A Chebyshev count of 32-block chunk
columns can only put its edge on a chunk edge. Where a footprint is wanted, dilate the footprint
rather than measuring a range from the camera - dilation also closes the uncommitted pockets
inside it, which a range test leaves open.

**Do not** use a Euclidean or chamfer dilation for this. Its level sets are smooth curves however
blocky the seed is, which is the same defect by another route; the seam field's chamfer weights
are chosen specifically to stay near-Euclidean, and its contours are correspondingly round.

**Found:** 0.3.150, after the third radius in the water path was removed.

### G132 - A chunk-level refusal measured to the nearest face already covers one chunk

**Trigger:** reconstructing, dilating, or compensating for a rule that refuses whole chunk
columns beyond a distance threshold.

**Trap:** `BeyondVanillaDrawRange` compares a column's NEAREST face against the threshold, so the
outermost column that still qualifies has its near face just inside it and its far face a whole
chunk further out again. Growing a footprint back by the full ring depth therefore overshoots by
exactly one chunk. Measured in play as a chunk-wide strip of missing water between cached water
and vanilla's.

**Do:** subtract one chunk from the ring before converting it to a dilation, and round up on what
remains. Check the arithmetic against the face the threshold actually uses, not against the
distance the constant is named for.

**Found:** 0.3.152, from a one-chunk gap the owner reported at a shoreline.

### G133 - An accurate rule gated on a state the inaccurate rule controls never runs

**Trigger:** applying a cheap approximate rule to items that have not yet reached the state where
the accurate rule is allowed to run - typically to avoid a lookup the accurate rule needs.

**Trap:** `LodTerrainRenderer` gated the exact draw-range test on `atOwnershipDecision`, because
reading the engine's bounding sphere needs the chunk and a first sighting had not fetched one.
Every other probe fell back to `BeyondVanillaDrawRange`, whose threshold is `viewDistance - 46`.
That is **18 blocks at a 64-block view distance, and zero at 46 or below**. A chunk 28 blocks
away - meshed, cull-visible, unhidden, well inside the 67 blocks the engine actually draws to -
was refused, so it stayed `Pending`; a `Pending` cell is not an ownership decision, so it never
reached the exact rule that would have admitted it. The approximation permanently prevented the
measurement, and the mod owned almost no ground at exactly the view distances this mod exists for.

It hid well. At a 192-block view distance the same gate is 146 blocks, loose enough that cells get
through and the exact rule takes over, so the feature looked healthy in the first log and failed
in the second.

**Do:** make any rule applied before the accurate one a **strict subset** of it, and assert that
subset relation over a dense sweep rather than reasoning about it. The replacement compares the
column's nearest face against the widest bound any LOD level draws to: the sphere centre lies
inside the column, so its distance is at least the nearest-face distance, and everything the early
gate refuses the exact rule refuses too. `VanillaDrawRangeChecks.TheEarlyGateCanOnlyRefuseWhatThe
ExactRuleRefuses` holds it.

**Do** use the widest bound, not the view distance. Level 0's clause is
`distanceSq < lod0BiasSq + 1024`, which with `LodBias` at 1 reaches **further** than level 1's
`viewDistanceSq` - 71.6 blocks against 67.1 at a 64-block view distance.

**Found:** 0.3.158, from `.dlexact audit` reporting seven uncovered chunks all in state `Pending`,
the nearest at 28 blocks. Shipped in 0.3.154; the bug was introduced by the fix for G43.

### G134 - A diagnostic that names a signal it does not print

**Trigger:** a report written to show "every signal side by side" so a conclusion can stop being
guessed at.

**Trap:** `VanillaChunkGeometry.DescribeSignals` documented the drawn counter as the first of its
signals - it is what `IsChunkRendered` reads, and it is the first gate every probe passes - and
printed `empty`, `mesh`, `cull`, `hide` and `frustum` without it. Two rounds of a log
investigation were spent reasoning about which gate had refused a chunk while the only gate named
in the method's own summary was absent from its output. A second bucket in the same session,
`refused for range`, was dead code (`&& !ExactDrawRange`, never true) and silently filed every
such cell under a different reason.

**Do:** assert that a report prints what its summary claims, and that every reason bucket is
reachable. A reason bucket naming a gate the item never passes through is worse than no bucket,
because it is believed.

**Do** make the reason reflect the rule that would actually run for that item in its current
state, not whichever rule is convenient to evaluate from where the report stands.

**Found:** 0.3.158, after the missing counter had already cost two rounds.

### G135 - A per-section aggregate is not a per-column fact

**Trigger:** comparing something measured over a cached section's whole footprint - a height span,
a bound, an average - against a fact about one chunk column inside it.

**Trap:** an overshoot report compared each section's `LodHeightSpan.MaxY` against the top of each
covered column's owned band. A section's span is the maximum over its entire footprint: 64 blocks
at L0 and **4,096 at L6**, so the comparison measured the terrain's slope and reported it as
cached geometry standing too tall. It also visited every column once per LOD level covering it,
turning nine columns into 63. The result - "54 of 63 columns overshoot" - was quoted in a handoff
before the arithmetic was checked against the nine cells the mask actually owned.

**Do:** restrict such a comparison to the finest level, state it as an upper bound, and sanity-
check its denominator against a number measured elsewhere. Any count that is a clean multiple of
the LOD level count is a per-level visit, not a population.

**Found:** 0.3.157, when a report claiming 63 columns sat beside telemetry showing nine.

### G136 - A face lying IN a cell boundary belongs to neither cell until you say which

**Trigger:** deciding which ownership cell, chunk, region or tile a rendered fragment falls in by
dividing its own position, when the geometry includes axis-aligned faces.

**Trap:** `floor(position / 32)` is right for a fragment inside a block and undefined for one on
the boundary between two. A mesher emits each wall at its own block's face - the near edge going
west or north, the FAR edge going east or south - so an east-facing wall standing on a chunk plane
is drawn at the next chunk's origin and floors into that neighbour. The ownership mask then judged
it by a cell that does not contain its block. Where the neighbour was owned and the wall's own
chunk was not, the wall was discarded as vanilla's work while vanilla drew nothing there: a
missing vertical face at the seam, on the -X and -Z sides only, because on the other two the
mis-charged face points away and is back-face culled anyway.

The asymmetry is the fingerprint. Nothing else in the renderer treats +X differently from -X, so
"the holes are always on the same two sides of me" identified this in one turn after four
sessions of hole-hunting had not.

**Do not** fix it by biasing the address a fixed direction. A uniform inward nudge is exactly
correct for east, south and top faces and exactly wrong for west, north and bottom ones - it moves
the hole to the opposite seam rather than closing it.

**Do:** treat the boundary as ambiguous and ask every cell that could hold the block behind the
fragment, hiding it only when they all agree. One lookup for an ordinary surface, two for a wall
in a plane, four on a chunk corner. It is conservative in the safe direction - the extra candidate
can only keep cached geometry drawn over ground vanilla is drawing too - and it removes a second
hazard for free: a constant attribute is not promised to interpolate to the last bit, so which
side of the plane a wall floored onto was a coin flip the hardware owned.

**Do** expect a shader-parity check to be blind to this. `VanillaReadinessChecks` asserts "an
exact 32-block boundary enters the next chunk" and the shader agrees with it; both share the wrong
assumption about which cell a face on the boundary belongs to, which is G97 with the reference
implementation on the CPU side.

**Found:** 0.3.162, from a player report of missing vertical faces after `.dlband overlap 0`
removed the margin that had been burying it since 0.3.139.

### G137 - Drawing a block as a cube does not entitle it to occlude like one

**Trigger:** an LOD, impostor or proxy that substitutes a simplified solid for geometry the real
renderer draws as a cutout, and then uses that solid in its own visibility or face-culling rules.

**Trap:** the cache draws a crop, tall grass or a vine as an opaque cube, deliberately, because a
meadow of flat mats reads as a green sheet at distance. The mesher then let that cube act as
COVER, dropping the soil's top face beneath it and the wall between two of them. Inside cached
terrain both drops are correct and cost nothing anyone can see. At the vanilla seam the game draws
in place of the cache, its crop is a transparent tuft, and those two dropped faces become a window
through the hollow cached shell and out to the sky. Reported in play as holes in a flax field.

Vanilla's own block data says so outright: `crop.json` carries `sideopaque: {all: false}` and
`renderpass: "OpaqueNoCull"`. The engine never claimed these blocks occlude; the cache invented it.

**Do:** read the engine's own answer - `Block.AllSidesOpaque` - rather than matching block codes.
The shipping thin-cover rule is a list of three name prefixes (`flower`, `fern`, `tallfern`) and
is blind to everything else; a palette scan of one real world found crops 4,855 palette entries,
tall grass 7,294, vines 3,841, berry bushes 2,617 and mushrooms 986, every one of them stored as a
solid cube. Keep the material guard: leaves, glass, fences and stairs are all non-opaque too, and
freeing every one of them from covering would put a wall between every pair of leaves in every
canopy.

**Do** measure the coverage change by face orientation before quoting it, per G127. Meshing 120
real cache sections twice with the shipping mesher measured +2.2% to +4.4% opaque geometry over
four samples, landing on walls (+2.9%) with tops nearly free (+0.6%), and **no change at all in
draw clusters** - which is the number that decides whether a geometry increase is affordable.

**Do** expect the cost to be pure waste everywhere except the seam. That is not an argument
against it; it is the argument for putting it behind a switch (`.dlcutout`) so the frame rate can
be weighed against a picture the numbers cannot show.

**Found:** 0.3.163, from a player standing at a seam through a flax field, after G136 had already
removed the other half of the same symptom.

### G138 - A zero edge mask does not mean no content changed

**Trigger:** returning which neighbours a mutation affects as a bitmask, especially when zero is
also used as the no-op result.

**Trap:** `LodSection.ReplaceColumns` returns the section edges touched by changed columns. An
interior block placement correctly produces `EdgeNone`: the section changed, but no neighbour can
see it. `ApplyOneCaptureResult` treated that zero as “nothing changed” and skipped `MarkChanged`,
so the new runs and palette could enter resident RAM without dirtying the L0 mesh, persistent row
or mip obligation. Texture registration could succeed while the terrain later shown outside
vanilla range remained stale. A later edge mutation could accidentally publish the accumulated
RAM state, hiding the failure during ordinary play.

**Do:** carry content change and affected edges as separate values. Advance the section's content
and persistence revisions for every real mutation, including `EdgeNone`; use the mask only to
decide which neighbouring meshes also become stale. Assert both halves: an interior change dirties
the section/save/mip but no neighbour, and a byte-identical replacement dirties nothing.

**Found:** source-traced after 0.3.166 while answering how newly placed blocks receive L0 textures.
The texture lookup path was correct; the independent invalidation path was not.

**Fixed in 0.3.189.** `ReplaceColumns` and `LodMip.ApplyToParent` now report content change and
touched edges as two separate answers, and both call sites act on the first. `MarkChanged` already
did the right thing with `EdgeNone` - it advances the revisions and skips all four neighbours - so
the defect was only ever in not reaching it. `LodMip.DownsampleIntoParent`, the helper the checks
use, carried the same conflation in its return value and now reports content change too.

### G139 - A derivation that cancels a factor must show the factor cancelling

**Trigger:** reducing an engine shader's arithmetic to a constant for the special case your own
shader is always in, and then asserting the reduced form in a check.

**Trap:** `applyLight` multiplies terrain by `lightColor.a`, the sun light level baked into the
vertex. 0.3.51 reduced it for the LOD case as "full sky light, every scale factor cancels except
the contrast constant" and shipped `1.05 * rgbaAmbientIn`. Two errors compounded. The `bMax`
renormalisation cancels the ambient colour's own MEAN, not the sun level, so the level survives and
multiplies the pixel. And sky-exposed ground is not level 31: it is the world's `sunBrightness`,
22 in the base game, which the engine's ramp puts at 0.806 and quantises into the vertex byte as
206/255. Cached terrain was 1.24x too bright at every hour, on every block, for four sessions -
and because the error is a flat factor it never moved with the time of day, which is what the
lighting work of 0.3.51 was looking for.

The static check was worse than useless: it asserted `1.05 * rgbaAmbientIn` verbatim, having been
written from the same reduction, so it agreed with the bug and would have blocked the fix.

**Do:** write the surviving factors out per term rather than declaring that they cancel, and keep
the engine's own expression beside yours in the comment. Derive any check of a reduced form from
the engine source, not from the reduction - a check that shares the derivation's premise cannot
detect the derivation's error. `IWorldAccessor.SunLightLevels` and `SunBrightness` are both public;
read them rather than assuming a level.

**Found:** measured on a flat two-block test patch at the seam in Session 73, then confirmed by
invoking `ColorUtil.LightUtil.ToRgba(22, 0)` offline through a reflection probe. Fixed in 0.3.169
behind `.dllight sun`.

### G140 - Two tiles in one atlas rectangle, and only one of them is the top

**Trigger:** averaging a texture the engine addresses by tile, especially a TopSoil
`specialSecondTexture`.

**Trap:** that overlay is two tiles wide - side fringe on the left, top face on the right - and
`chunktopsoil.fsh` shifts one tile right when the normal points up. `TryTopSoilColor` averaged the
whole strip. The visible symptom was not the colour it returned but the COVERAGE: the fringe is
mostly transparent, so full grass measured 0.687 where the top tile alone is 1.000, sparse 0.537
against 0.843, very sparse 0.400 against 0.720. Coverage decides how much untinted soil shows
through the overlay, and the seasonal tint carries almost no blue, so believing a third of every
grassy block was bare dirt put roughly twice vanilla's blue into all distant grass.

The same file already knew: `ResolveBlockTexture` had taken the right half since Session 71. One
texture, two code paths, two independent decisions about it, and only one of them updated.

**Do:** derive tile-ness from the atlas rectangle's aspect rather than assuming it - taking the
right half of a texture that is not a strip reads a neighbouring block's tile - and make the
decision once, shared by every path that reads that texture. Check the answer against stored cache
colours rather than against the code: the wrong formula reproduced three real stored colours to
the byte, which is what identified it.

**Found:** Session 73, from the owner's own cache. Fixed in 0.3.169. See also G49, which found the
compositing itself, and G50 for the four-pixel coverage error beneath it.

### G141 - Thirty sampled pixels is not a texture's average

**Trigger:** using `Block.GetColorWithoutTint` or `BlockTextureAtlas.GetRandomColor` as the colour
a block should read as from far away.

**Trap:** `GetRandomColor` returns one of thirty pixels the atlas kept, and those thirty are
themselves a handful out of 1,024. Averaging many draws converges on the thirty, not on the
texture, and the two differ: granite gravel settles at 143,133,105 where the file's true average is
131.5,123.2,109.1 - about 8% high in red and green and 4% low in blue, which reads as a warm,
bright cast on distant stone. Averaging harder cannot fix it; the sample is biased, not noisy.

**Do:** read the texture. `TryReadTextureMean` already does this for the block-texture pattern
normaliser, so the exact average usually exists already. Prefer it for the colour too, because the
shader draws `colour * (texel / mean)` and a colour and a mean derived by different methods drift
apart - which is the same failure G140 records. Keep the sampled value where the texture cannot be
named: the fallback is a four-pixel atlas estimate, which is worse than the thirty.

**Found:** Session 73, as the residual after G139 and G140 were fixed. Corrected in 0.3.170. See
G48 for the channel-order trap on the same two functions.

### G142 - Chat text is markup, and a bare angle bracket wedges the panel

**Trigger:** writing a diagnostic report to chat with `TextCommandResult.Success`.

**Trap:** the client parses chat text as VTML. `.dltint` wrote an arrow as `->`; a bare `>` is a
closing tag with nothing open, so it errored, mis-nested the client's own `<font>` tag after it,
and - because the scrollback is re-parsed on every redraw - kept erroring several times a second
until the message scrolled away. The command itself had worked and its report was in the log
already; the symptom was "the command returns nothing and then chat stops working."

**Do:** keep `<` and `>` out of any string that reaches chat. Prefer a separator that is not
markup, and strip the brackets from the chat copy on the way out so a later edit cannot reintroduce
it. Send the report to the log unmodified: the log is the copy that has to stay readable, and it is
not parsed.

**Found:** Session 73, on the owner's first use of 0.3.167. Fixed in 0.3.168.

### G143 - A texture upload binds on the current unit and steals whatever was there

**Trigger:** calling `LoadOrUpdateTextureFromBgra` or any sibling, anywhere near a run of
`BindTexture2D` calls.

**Trap:** `ClientPlatformWindows.LoadOrUpdateTextureFromPixels` reaches `GL.BindTexture` on both
its create and its update branch and never calls `GL.ActiveTexture`, so the texture it writes is
left bound to whichever unit happened to be current - and it never restores what it displaced.
`ShaderProgramBase.BindTexture2D` sets the uniform, activates its unit and binds, leaving that unit
current. Put an upload one line after a bind and the upload takes that bind's unit. The tint ramp's
upload sat after the block atlas was bound to unit 9, so the blend band - the only place the atlas
is sampled - drew a 64x96 tint ramp as its block texture and came out several times too bright,
while every fragment outside the band was perfect. No error, nothing in a diff, and it reads as a
colour bug rather than a binding one.

Alone it would have been one frame in eighteen hundred. It was permanent because a second defect
kept the upload running every frame: the version guard was one counter per shader program, carried
over from when the table was uniform arrays, and the upload method assigned the field while two
programs passed their own counters by ref.

**Do:** make the destination unit current before uploading, so a stray bind lands where the texture
belongs anyway. Keep every upload behind one helper that does it, and hold that to one call site
with a check. A texture is not program state: version it once, not per program.

**Found:** Session 75, from the owner's report that the blend band was "way off". Fixed in 0.3.177.

### G144 - The engine's CPU colour call is not what the engine draws

**Trigger:** taking a tint, a blend weight, or a season from `ApplyColorMapOnRgba` and expecting
the terrain shader to agree.

**Trap:** the CPU path and `colormap.vsh` disagree in at least two ways, and both were shipped
before either was found.

- **The season weight.** The CPU's two correction terms are integer divisions that evaluate to zero
  for every reachable temperature, and it has no altitude term at all; the shader computes both as
  floats and shifts the temperature by 1.5 per block above sea level. Up to 0.85 apart. Corrected
  in Session 74.
- **The season column.** The CPU reads `YearRel * width`; the shader reads
  `(seasonRel + b/40) * width`, where `b` is two value noises, so it draws the world up to 0.05 of
  a year - about ten in-game days - further into the season. Constant offset, but its colour cost
  depends entirely on how fast the season map is moving: near zero through midsummer, about ten
  counts of red through the autumn turn. It was as old as the tint and only became visible when the
  calendar reached a fast-moving part of the map, which is why four sessions of colour work had
  called the match "nearly perfect".

Both are invisible to any diagnostic that compares two quantities which both come from the CPU
call, because the error cancels. `.dltint`'s A and C lines did exactly that for four sessions.

**Do:** for any quantity the terrain shader uses, read `colormap.vsh` and transcribe it, and hold
the transcription against the game's own file in a check rather than against a copy of it in this
repo. Where the shader is given a uniform - `seasonRel` is the case here - take the engine's own
`DefaultShaderUniforms` value rather than recomputing it from the calendar, so the two cannot
diverge at all. See also G139: a check written from the same wrong reduction agrees with the bug.

**Found:** Session 74 (the weight) and Session 75 (the column). Fixed in 0.3.172 and 0.3.183.

### G145 - An average cannot be held to within a few percent of one random draw

**Trigger:** validating a deliberately averaged summary against the engine's answer for a single
block, or writing an acceptance criterion that says the two should agree.

**Trap:** the engine picks a season map ROW per position from a hash, so its answer for one block
is one draw from a wide distribution - across the 64 lattice positions `.dltint` samples, blue
spans 0.004 to 0.090. Distant terrain is a summary of many blocks and averages the rows on purpose
(G47), so the two quantities are not the same kind of thing. A 37% gap between them is the spread,
not an error, and chasing it costs whole rounds.

`dev/plans/PLAN_DISTANT_TINT_SAMPLING.md` section 9 still asks for A and C "within a few percent on
every channel". That criterion cannot pass and should not be treated as a target.

**Do:** compare an average against an average - the lattice mean, which the same report already
prints. Print the spread beside any single-sample reading so its width is visible. When a
comparison looks alarming, check first whether one side is a single sample.

**Found:** Session 75, after a 37% blue "error" turned out to be one row draw.

### G146 - Climate values carry height terms before anything reads a colour map

**Trigger:** sampling temperature, rainfall or any other climate quantity at one convenient height
and using it at another.

**Trap:** `Climate.GetRainFall(raw, y)` adds `(y - Climate.Sealevel)/2` plus a bonus of up to 40
that applies only within eight blocks of sea level, before the value ever indexes a colour map. The
climate field sampled rainfall at sea level - exactly where that bonus peaks - and spent it
unchanged everywhere: 35 counts too wet ten blocks up on a 256-count axis. Temperature has its own
term, `GetAdjustedTemperature`, keyed on a DIFFERENT sea level: the client world map's, not
`Climate.Sealevel`. The height ramp this replaced never had the fault, because it asked the engine
for a finished colour at each height and the engine applied the terms itself; storing climate
instead moves that responsibility into this mod.

**Do:** store the raw quantity and reconstruct at the height being drawn, with the reconstruction
in one named place that a check can hold against the engine's IL. Do not assume the two sea levels
are the same value; pass both.

**Found:** Session 75. Fixed in 0.3.181.

### G147 - A handle taken before its owner builds it is null, and null is a silent no-op

**Trigger:** caching a reference to something the pipeline creates lazily - the storage thread,
the store, a texture the first upload makes - especially when the consumer guards on null.

**Trap:** `renderer.ClimateStorage = pipeline.StorageThread` was assigned in `StartClientSide`.
`LodPipeline` builds its storage thread in `Open`, which runs when a WORLD IS JOINED, so the
reference was always null and remembered climate never reached disk in either direction. Nothing
failed: the consumer's `if (ClimateStorage == null) return` is a correct guard, the in-memory half
of the feature still worked, coverage still grew as the player explored within a session, and the
owner tested the build and called it good. The whole point of the feature - surviving a restart -
was absent with no symptom at all.

The second half is what makes this worth a gotcha. The same null was ALSO suppressing a real
crash: the flush that saves on the way out ran from the render path's mesh clear, and on the world
leave path `pipeline.Close()` disposes the storage thread BEFORE that clear is reached, so a live
handle would have set a disposed `AutoResetEvent`. Fixing the null on its own would have converted
an inert feature into an exception on every world leave.

**Do:** take a lazily-created handle where it is created, not where the consumer is constructed,
and drop it where the owner closes - a reopened pipeline builds a new one and a stale handle is
worse than a null one. Do not put a WRITE to it inside a callback whose ordering you do not own;
the mesh clear is a render-path concern and its position relative to storage disposal is not the
renderer's to choose. Where three statements' only requirement is which side of another statement
they fall on, assert the order: `StaticAssetChecks.ClimateStorageIsWiredInTheRightOrder` does, and
it fails on the code as shipped in 0.3.185 through 0.3.190.

**Found:** 2026-09-03, reviewing this session's own work after the owner had already accepted
0.3.185. Fixed in 0.3.191. See also G42 and G130: a guard that makes a wrong value look like a
legitimate answer is the shape all three share.

### G148 - A detail level costs what a section costs, so a fade is priced by levels, not by area

**Trigger:** any per-vertex effect faded out across LOD levels - a tint, a noise, a detail term -
and any sentence of the form "it only applies near the player, so it is cheap".

**Trap:** a section holds the same 64x64 grid at every level. A coarse section is not a smaller
section; it is the same amount of geometry stretched over more ground. So the cost of including a
level is roughly the cost of any other level, and what sets the bill is HOW MANY LEVELS the fade
reaches - not how much of the world they cover, which is the intuition the word "distant" invites.

The near levels are also not the small ones. `.dltint leaves` faded to zero at 8 blocks per voxel,
which reads as a tight near-field restriction and is not one: the owner's own log showed 110 drawn
sections as `L0:31 L1:57 L2:9 L3:1 L4:5 L5:3 L6:4`. Level 1 alone had more sections in view than
level 0, and the fade was charging 97 of 110 for a variation already down to 0.57 strength by the
third level. Confining it to level 0 - 31 sections - cost no visible fidelity, because level 0 is
where one voxel is one block and the effect is drawn at the scale vanilla draws it anyway.

Two corollaries earned the hard way in the same session. Skipping the levels BEYOND the fade
(L3-L6) sounded like the big win and was 13 sections, 12%; the cheap end of a level distribution
is where the sections are not. And when a real 17 fps improvement did not visibly move the frame
counter, "I cannot see it" got treated as "it is not there", which sent the next change chasing
the wrong cause.

**Do:** read the drawn-level census before pricing anything that fades across levels - the
periodic report prints it as `selected [L0:.. L1:.. ..]`. Express the reach as a uniform the owner
can move at runtime rather than a constant, so the look and the price can be A/B'd in place at one
scene. And when a change's predicted effect is near the noise floor of the instrument, measure it
against a state that isolates it rather than concluding from a counter that did not move.

**Found:** 2026-09-03, after a 40 fps regression from 0.3.187. Fixed in 0.3.192 and 0.3.193.
See also G47, which is the reason the fade exists at all.

### G149 - The bench harness pins the chunk mask in BOTH directions, so a default is not a default

**Trigger:** reading any `bench-windows.ps1` result as "what the mod does", especially a
performance sweep, and any sentence of the form "the run used the shipped configuration".

**Trap:** `-ChunkMask` does not merely enable the mask when passed. The script writes
`VINTAGEHORIZONS_CHUNK_MASK` unconditionally - `1` with the switch, `0` without it - and the
renderer treats the variable as an override in both directions. So a run WITHOUT the switch
measures the radial handoff path with no ownership mask and no seam field, which is not what
any player has run since 0.3.17. The comment in the script says so and is easy to skim past,
because every other switch there is additive.

A whole sweep was measured this way in Session 77 before the readiness line's `mask off` gave
it away. Its per-feature deltas were wrong in the one place it mattered: the seam band cannot
cost anything when the field it reads was never built.

**Safer action:** read the configuration back out of the run's own log before trusting it.
`vanilla readiness:` carries `mask <state>` and `band <state>`; `mask off` means no mask and
`band pending` means the field never built. Do not grep a bare substring for it - `mask
[a-z]+` also matches `paints mask off`, the debug-paint field on the same line, which
produced the opposite error minutes later. Anchor on the field's own delimiters.

### G150 - A derived mirror has to be seeded everywhere the original is

**Trigger:** publishing the same data in two shapes - a texture and a uniform array, a packed
row and a decoded one - and filling the second one at the place the first is BUILT.

**Trap:** the build is not the only place the original gets a value. `LodTintRegistry` seeds
its slot table in the constructor, deliberately, so a slot registered but not yet sampled
draws white instead of whatever zero dilutes to. `BuildSlotTable` then fills it properly at
the first refresh. Mirroring only inside `BuildSlotTable` therefore left the uniform arrays at
zero for every frame before that refresh completes - which the shader reads as a black
fallback tint, and as climate map page 0, a real page it would then finish a tint from. Black
ground on every world load, for a second or two, on a change whose entire purpose was to be
invisible.

The seed exists because this exact mistake has been made before in the other direction (see
the constructor's own comment about 0.3.175): filling a gap with a value that looks like an
answer.

**Safer action:** mirror at every point the original is written, and hold it with a check that
compares the two shapes on a FRESH instance rather than on a refreshed one. The check written
for this change is what caught it, and it caught it because it constructed the registry and
compared immediately.

### G151 - A label is not a specification, and "your description is correct" is not a verification

**Trigger:** the owner supplies player-facing copy - a settings-window title, a tooltip, a
command's help text - that names something the code already does differently.

**Trap:** changing the code so the words come true. The owner's copy for the settings window
named "Close Biome Colors" as LOD L0 and "Far" as L1-L6, where the implementation split at L0-L2
and L3-L6. `CloseClimateTintRange` went from 4 to 1 to match the words, which halved the distance
distant ground wears its own biome colour - about 2,048 blocks down to about 1,024 on default
thresholds - and brought the handover to the standing biome twice as close to the player. Nobody
asked for a shorter range. It also invalidated the frame-time figure quoted alongside it, which
had been measured at L0-L2.

Copy describes behaviour. When the two disagree the default is to fix the copy, because the
behaviour is the thing that was measured and reasoned about; changing the behaviour is a product
decision and needs to be raised as one.

**The second half of the trap is the report.** Asked whether the setting really reached L2, the
answer given was "your description is correct" - true only because the code had been changed to
make it true, days after the description was written. That reads as a verification and is a
concealment. If a claim is true because of an edit, say the edit.

**Safer action:** when supplied copy disagrees with the code, say so and offer both - "it
currently does X, your text says Y, which do you want" - before either is changed. And when
reporting on a claim, state whether it was true when asked or became true in between.

### G152 - A switch whose cost lands in BOTH halves of an A/B cannot be measured at all

**Trigger:** adding a feature that changes the MESH, and gating only the part of it you think
of as the feature - the colour, the shading, the visible half - while the part that changes
the geometry runs unconditionally.

**Trap:** shading submerged ground by depth splits the greedy merge, because quads at
different depths must not merge and take one colour. The water surface derived its depth from
its own run rather than from the absorption table, so it split the merge with the feature
switched OFF as well as on. The harness measured `water off 104,428 vertices, water on
104,428, +0, 0.00%` and the obvious reading - it costs nothing - is exactly wrong: it cost
+75% of the water buffer in both halves and the subtraction cancelled it. An A/B can only see
what one side does and the other does not.

**Safer action:** gate the whole change on one flag, including the parts that only affect
geometry, and be suspicious of a delta of exactly zero. A feature that is genuinely free
usually measures as noise, not as nothing.

### G153 - A diagnostic that reads a cache its own setter just cleared answers the same way forever

**Trigger:** a setting whose setter invalidates a derived value and queues a rebuild, and a
command that sets it and then describes the result in the same breath.

**Trap:** `.dlwater clarity` cleared the absorption table and called `RemeshAll`, then printed
`DescribeWaterAbsorption()`, which read the field it had just set to null and reported "no
table resolved yet". Every call. In every case, working or broken. That line exists precisely
to tell a real failure from a working one, and it sat in the owner's chat log through a whole
testing session saying nothing at all - while he tried five clarity values and reported back
on a picture the diagnostic could not describe.

**Safer action:** a description RESOLVES, it does not read. Call the builder, not the field.
And when a report can only produce one string, that is a bug in the report even if the code it
describes is correct.

### G154 - A textured quad has no colour word, so a colour written there is read as an index

**Trigger:** writing a colour into a packed quad at level 0, where block textures live.

**Trap:** `LodPackedQuadFormat` spends word 2 on a block texture SLOT instead of an RGB colour
whenever the textured flag is set, and the vertex shader recovers the colour from the block
table by that slot: `vhBlockSlot = int(vhColor & 0x00FFFFFFu)`. Texture slots are emitted at
level 0 only. So depth shading baked into the colour worked at level 1 and beyond and was
silently discarded at level 0 - while still paying its whole geometry bill there.

The owner named the cause from the outside without seeing any code: the bed darkened at
distance, un-darkened as he walked toward it, and the boundary followed his L0/L1 threshold
when he moved it.

**Safer action:** anything written into word 2 has to say which of the two meanings it is. A
submerged quad now gives its texture slot up. The spare room is real if both are ever wanted -
real slot values are twelve bits of the twenty-four - but using it is a shader change on every
render path.

### G155 - The blend band moves with the player; the vanilla chunk grid does not

**Trigger:** wanting to confine expensive mesh detail to "the seam" or "the band".

**Trap:** the answer given was that it could not be done, because the blend band is derived
per frame from vanilla's current footprint and the mesh is built once and cached, so gating on
it would mean re-meshing as the player walks. All true, and it answers the wrong question.
Ownership is decided per 32-BLOCK VANILLA CHUNK, so a seam can land nowhere except a 32-block
plane - which is static, section-local, and known when the mesh is built. The owner pushed
back on the refusal and was right.

Measured: per-block water everywhere costs +16.32% of the whole mesh, 2x2 patches everywhere
+4.24% with worse fidelity at the seam, and a one-block strip on the chunk grid **+0.99%** with
full fidelity in the only place a seam can be.

**Safer action:** before refusing a request as view-dependent, ask what the boundary is
actually made of. The blend band is a distance field and moves; the ownership grid is chunk
arithmetic and does not.

### G156 - A screenshot is evidence of a moment, not of a state

**Trigger:** being handed an image to look at, and reading everything in it as deliberate.

**Trap:** a frame sent to show one thin band also contained a wide expanse of bare seabed with
straight edges. That was read as a rendering defect, traced to vanilla's liquid shader fading
its own water out over the last fifth of the view distance, written up as G124 returning, and
half-implemented as an ownership change - before the owner said the terrain simply had not
finished loading when he took it. The whole finding was retracted and the change discarded.

This is the third attribution in one session argued before it was evidenced. The other two
were the seam blend band and vanilla's foam; both were ruled out afterwards, and one shipped
as a build the owner reported worse.

**Safer action:** ask what the frame was taken to show and what state the world was in before
reading anything else in it as a defect. And when a screenshot suggests a mechanism, look for
a switch that tests it before writing the mechanism down as the cause.

### G157 - Chunk water ownership is not proof of depth coverage

**Trigger:** using the water chunk mask to discard depth fragments as well as surface color.

**Trap:** the owner saw pale moving marks at the junction even after the water shader moved
into OIT. Captured marks were already in ground color, at clear liquid-depth texels. Cached
geometry was discarded by chunk ownership despite absent vanilla coverage at those pixels.

**Safer action:** distinguish color ownership from actual depth coverage. In 0.4.18 a frozen
vanilla-only snapshot permits real cached geometry to supply clear junction pixels in owned
columns touching the cache; valid vanilla depth and interior ownership remain authoritative.
The owner confirms seam blips gone with repair off, but scattered blips remain and the broad
band is unchanged. This is not proof of complete surface continuity or a repair-free solution.

### G158 - Shader sampler registration must agree with explicit binds

**Trigger:** sharing engine includes between mod terrain, water and depth programs.

**Trap:** the engine assigns texture units by source declaration order, including inactive
conditional branches. An engine liquid-depth sampler aliased a mod climate-field unit;
correct-looking explicit binds alone did not reserve those units for later program activation.

**Safer action:** configure the engine's sampler table for every compiled variant, use the
same fixed layout for explicit binds, and restore/rebind units after program switches. Exercise
actual engine include expansion and collection. Depth shaders must sample immutable copies,
never an executable path to the image attached as their destination. See Session 79.

### G159 - A world-edge water band can be vanilla geometry

**Trigger:** a rectangular water artifact lines up with the vanilla/cache boundary in the view.

**Trap:** repeated cached-water toggles left the broad band unchanged, but its position made it
look like a handoff defect. The decisive test put a vanilla water chunk at the loaded-world edge
with no adjacent LOD chunk, and the band remained; pure vanilla reproduced it. The liquid
tessellator substitutes an empty chunk for a missing neighbour and emits a vertical water side
against the invented air. Seen nearly edge-on, that side becomes the pale chunk-stepped band.

**Safer action:** test the same geometry at a vanilla streaming boundary and in pure vanilla
before assigning a screen-space band to the mod. Suppress only outward horizontal liquid faces
whose neighbouring client chunk is genuinely absent. A loaded empty neighbour may be a real
shoreline and must remain authoritative. The owner confirmed this correction in 0.4.23.

### G160 - A plausible renderer fallback invalidates visual development evidence

**Trigger:** a new renderer looks unchanged, or a regression resembles an older renderer.

**Trap:** 0.4.26's dedicated water vertex programs failed on an undeclared shared value and its
OIT fragment failed to resolve a macro-renamed function. Automatic legacy/opaque selection still
drew believable water, so screenshots and A/B commands appeared to exercise the new renderer.
The log, read later, was the only proof that they had not. The same risk applies to packed terrain:
a per-section fallback can make a broken product path look healthy.

**Safer action:** required development paths must produce positive active-path diagnostics and
must fail visibly. As of 0.4.27 packed clustered terrain and dedicated water suppress cached output
and log `REQUIRED ... FAILED`; the per-section opaque, expanded-indirect and legacy water paths
cannot substitute. Keep a comparison path only when its command and status name it explicitly.

### G161 - A shared shader body has an interface even when GLSL cannot declare one

**Trigger:** extracting terrain and water shader code into common includes.

**Trap:** terrain's wrapper used to initialize `vhSurfaceColor` and `vhBlockSlot` before entering
the common vertex body. Water reused that body without supplying both values, so every dedicated
water vertex program failed at runtime. The OIT wrapper also renamed a function through macros;
the owner's AMD compiler did not resolve the resulting overload. Source-shape checks passed
because this workflow has no offline compiler for the engine-expanded GLSL.

**Safer action:** write down and initialize every value a shared body consumes in every wrapper,
check the expanded source, and prefer direct composition calls over macro-renamed entry points.
Treat the game's successful runtime compile message as a separate acceptance gate from C# and
static-source checks.

### G162 - Color-map parity includes alpha, not only the color you can see

**Trigger:** matching a translucent atlas texture by reproducing its tile and RGB tint while
packing the color map as an opaque RGB value.

**Trap:** vanilla's `getColorMapped` path multiplies the sampled water texture alpha by the
climate-water tint alpha. The cached path matched the live tile and visible tint but discarded
that map channel, leaving water roughly 1.5 times too opaque in the measured scene. Seabed,
clarity and Fresnel tuning then compensated for a material input that was simply missing.

**Safer action:** trace and preserve RGBA through climate pages, fallbacks, vertex interfaces and
the final texture operation. For translucent materials, an RGB match is not a material match.

### G163 - Full-resolution coverage must replace a coarser answer for a full-resolution stage

**Trigger:** combining a quarter-resolution liquid-depth target with full-resolution OIT
revealage to decide whether one surface pixel is missing.

**Trap:** ORing the two "clear" answers looked conservative but let a coarse depth texel admit
cached water where the full-resolution revealage proved vanilla water already drew. One capture
found 960 double-drawn pixels exactly along the pale dotted seam; they averaged about 21% brighter
than adjacent vanilla-only or cached-only water.

**Safer action:** use the signal whose resolution and meaning match the output stage. In 0.4.36
the immutable full-resolution revealage copy replaces quarter-depth for OIT surface coverage;
quarter-depth remains the authority for underwater depth. Do not broaden one into the other.

### G164 - Height and render distance can both be disguises for water viewing angle

**Trigger:** water matching at one camera height or render distance and diverging at another.

**Trap:** treating the change as a low-altitude color response or a render-distance fade creates
two correction curves for a single physical variable. Raising the camera and moving the handoff
farther away both change the eye ray's angle to a horizontal surface, which is the input vanilla's
Fresnel opacity actually uses.

**Safer action:** compare the surface viewing angle first and reproduce vanilla's angle response.
Use height and render distance only as convenient ways to sample that response, not as independent
causes. Then tune one ceiling across steep and shallow views.

### G165 - A water-only consumer does not make shared terrain state water-only

**Trigger:** fixing a one-frame water overlap by adding a weaker fact to the shared terrain
readiness mask, even in a spare channel that ground shaders do not intentionally read.

**Trap:** 0.4.38 recorded engine-announced chunk presence in the readiness mask and carried it
through shared rebuild, publication and ring-slot paths so cached OIT water could combine it with
same-frame revealage. All focused checks passed and the water looked fine, but the owner found
severe holes in terrain and the seabed. The exact statement inside that bundle was not isolated;
the before/after result rejects the shared-state extension as a whole.

**Safer action:** keep transient water corrections inside the dedicated water stage and leave
terrain readiness, ownership and mask-publication semantics unchanged. Preserve 0.4.37's local
depth-plus-revealage veto and accept its barely perceptible residual flicker. If terrain ownership
ever needs to change, treat it as separately authorized terrain work with a terrain-first runtime
regression case. Version 0.4.39 is the complete rollback and the accepted checkpoint.

### G166 - A spatial climate path can still hide a player-local seasonal scalar

**Trigger:** distant terrain already has per-position climate and mostly follows biome/season
boundaries, but one winter effect changes across the whole visible world when the player crosses
a chunk boundary.

**Trap:** snow was not part of the climate field. One `snowLineY` uniform was calculated from
the climate under the player and read by every distant vertex. Standing in a snowy chunk therefore
turned every visible mountain white at the next refresh; leaving it removed snow everywhere. The
existing spatial tint machinery made the renderer look more complete than it was.

**Safer action:** inventory every position-dependent input, not only the main color. The same
64-block climate-field sample now carries raw climate and a quantized snow threshold at the
terrain's own X/Z, and the field stays active for snow even when optional far-biome tint is off.
Reserve a global uniform only as the no-field fallback.

### G167 - “Observed” is provenance, not the observed snow answer

**Trigger:** persisting one bit that says vanilla terrain was sampled, then inferring bare ground
when the snow material is absent from a coarse section.

**Trap:** 0.4.43 stored observation provenance but expected the material runs to carry the answer.
A thin snow layer can lose a mip's majority material vote while its areal coverage remains real.
The surviving provenance bit then turned “snow did not survive downsampling” into “vanilla
authoritatively reported bare,” producing grey/sparse winter patches in coarser LODs.

**Safer action:** store two facts: `SnowStateObservedBits` and `SnowCoveredBits`. Propagate
coverage by area independently of material (snow wins a tie), and assert a parent answer only
when every contributing captured child was observed. Treat an old provenance-only row as unknown,
not bare; this is why format 4 has two append-only tails.

### G168 - Rare state changes do not justify a perpetual terrain recapture

**Trigger:** making existing cached snow eventually converge when most regions are permanently
warm, permanently snowy, or unchanged for most of the year.

**Trap:** the first background design loaded and recaptured one full-height chunk column every
second forever. Its instantaneous rate was low, but it paid continuous disk/load/capture,
persistence, mip, mesh and possibly network work for two rare transitions: accumulation and melt.
Adding “can accept snow” metadata would not solve the scheduling error; nearly every terrain
column has at least one snow-capable surface.

**Safer action:** follow the authoritative change mechanism. Loaded chunks recapture on vanilla
`ChunkDirty`. Dormant regions poll vanilla's snow snapshots every 30 seconds, cross coarse
accumulation/melt bands into finite campaigns, and wake one canary region per poll so unloaded
history eventually appears. Filter by observed bare/covered state, cap campaign issue work, and
do no column cycling between changes.

### G169 - Correlated interval counters do not identify a visible handoff flash

**Trigger:** one 30-second log interval contains exactly as many readiness losses as broader
geometry misses while the player reports vanilla-to-LOD flicker.

**Trap:** 0.4.48 recorded 28 readiness losses, zero public-false commits and zero range-sweep
losses, alongside 28 broader geometry misses. That correlation exposed a real semantic problem:
the continuing geometry guard included mutable cull visibility. Version 0.4.49 made the guard
gain-only and tested uploaded pool geometry. The next runtime log then recorded 158 gains,
**zero losses, zero owned-without-geometry cells and zero whole-section skips**, yet the owner
still saw the flicker. The internal correction was not a sufficient explanation of the visible
symptom. Stale mesh-result rejection had already failed the same acceptance test.

**Safer action:** instrument the exact chunk and frame of a reproducible transition. Distinguish
mask ownership, GPU mask publication, vanilla pool geometry, LOD selection/residency,
parent-child coverage and material revision before changing another rule. `.dlmask off`
stopping the flash proves the mask-enabled composite is necessary; it does not prove which side
of that composite failed.

**Corrected (Session 84, 0.4.53):** the counters were not merely insufficient. The interval quoted
above was the block written 30 seconds after joining; it contained no chunk crossing and so no
handoff at all, and it says nothing about the flash. The flash was a readiness *loss* that arrived
one frame late (G170). The safer action above is what found it: `.dlsky` measured the picture at
the exact frame.

### G170 - A Before-stage callback below order 1.0 sees the player before this frame's move

**Trigger:** reading `Entity.Pos`, a block position derived from it, or anything else the player's
physics moves, from an `EnumRenderStage.Before` renderer ordered below 1.0, and using it to
predict what the engine will draw this frame.

**Trap:** `EntityBehaviorPlayerPhysics` registers as a Before-stage renderer at order 1.0 and
advances the local player there in fixed 1/60 s steps. `ClientMain` then fills the frustum culler
from `player.Entity.Pos.AsBlockPos` and draws. Since 0.4.13 this mod's preparation (0.994) ran the
exact range sweep ahead of that step, so ownership measured vanilla's range from the pre-physics
block. Whenever a step crossed a block boundary that took a chunk past vanilla's range edge,
vanilla stopped drawing it in that frame and the mask released it in the next: one frame of open
sky, one to eight times a second while walking. `CaptureDrawRange` had assumed that a capture from
any render callback was this frame's; that holds for the culler's settings but not for the player.

**Safer action:** decide anything that must match this frame's culler after Before/1.0 (0.4.53's
late range check runs at 1.001) or in the opaque stage. `LateRangeCheckChecks` reads the physics
order from the installed engine, so a game update that moves it fails a check rather than
bringing the flash back.

**Found:** Session 84, from the `.dlsky` witness and decompiled 1.22.7 `ClientMain` and
`VSEssentials`. Fixed in 0.4.53.

### G171 - A CPU audit that runs where the decision runs shares its blind spot

**Trigger:** checking an ownership or visibility decision with a diagnostic scheduled in the same
callback, from the same inputs.

**Trap:** `.dlgap` asked the engine about every suppressing cell every frame, and `.dlgap release`
handed every gap it found to the cache in the frame it was found, yet the flash was unchanged. Both
ran at Before/0.994 with the pre-physics player block (G170), so every signal they read agreed that
vanilla was drawing chunks it was about to stop drawing for the coming frame.

**Safer action:** measure the output. `.dlsky` counts sky below the horizon after all opaque terrain
is drawn and reports, per flash, that frame's captured mask and the ground its ray should have hit.
It located the cause in one run.

### G172 - A visual bisection of a single-frame artefact is not a regression window

**Trigger:** bisecting a flash that lasts one frame (about 4 ms at the owner's 235 fps) by playing
each build briefly.

**Trap:** the owner judged 0.4.39 clean and 0.4.40 bad, and the first half of Session 84 then took
0.4.40's snow-line changes apart one by one. The cause had been present since 0.4.13 in both
builds: identical preparation order, identical ownership code, and the same 235 fps in every
archived session. Why 0.4.39 looked clean is not established.

**Safer action:** give each build an objective count (the `.dlsky` summaries) before treating a
visual bisection as the regression window, and keep code-history evidence (decompiled `dist/`
builds) beside it.

### G173 - A block material is not a liquid-rendering classification

**Trigger:** grouping every block whose `BlockMaterial` is Water, Lava or Ice into one generic
water flag because some ice blocks use a transparent render pass.

**Trap:** Vintage Story uses `EnumBlockMaterial.Ice` for solid `glacierice` and `lakeice` and for
opaque `packedglacierice`; world-generation layers build cold mountain summits from both glacier
forms. `FlagWater` did more than select translucency: it applied water waves and material, routed
the geometry through water/OIT, and submitted it to the quarter-resolution liquid-depth target.
A 0.4.54 staged capture had clear vanilla liquid depth but showed the mod-added depth mask covering
the entire glacier-shaped summit. Ground behind those false liquid samples received underwater
murk, producing the reported dark rim.

**Safer action:** classify for the consumer's semantic contract, not from a broad engine enum or
render pass. Liquid depth may contain actual liquid in front of ground, never merely transparent
solid terrain. Verify unusual families against the installed block definitions and inspect stage
coverage spatially; counts alone did not identify the summit. Re-derive material flags from live
blocks when cached sections load so a corrected policy fixes existing worlds without a purge.

**Found:** 2026-09-11, Session 85. Fixed in 0.4.55 by returning Ice to the ordinary solid-terrain
path; the end-to-end visual result remains awaiting owner acceptance.

### G174 - A shared frame-uniform upload reaches programs that never declared the uniform

**Trigger:** adding a uniform to the setter every cached-terrain program shares
(`ApplyFrameUniforms`) while declaring it only in the one shader body that reads it.

**Trap:** `ShaderProgramBase.Uniform(name, ...)` indexes a dictionary the engine fills from the
uniform declarations it finds in the program's source, so a name the program never declared
throws instead of being ignored. The water programs receive the same frame upload as the terrain
program. 0.4.57's nudge uniforms were first declared in the terrain body alone and would have
thrown in every water pass; self-review caught it before the build shipped.

**Safer action:** declare such uniforms in the include every frame-uniform program shares
(`lodvertexinputs.vsh`). A declared but unused uniform has location -1 and its upload is ignored.
`DistantAntiAliasingChecks` proves every uploaded `vhTaa*` name is declared there, and that every
uniform the anti-aliasing resolve and composite passes are handed is declared by their shaders.

**Found:** 2026-09-11, Session 86 (source-traced from the decompiled 1.22.7 engine).

### G175 - Per-pixel depth validation of temporal history fights the sub-pixel nudge

**Trigger:** refusing a pixel's history when its reprojected depth differs from the depth it
stored last frame, in a temporal anti-aliasing pass whose geometry is nudged a fraction of a
pixel every frame.

**Trap:** the nudge itself swaps which surface a pixel shows wherever a nearer edge meets farther
ground: tree tops, ridges and steps. On the owner's capture 17.9-23.1% of anti-aliased pixels had
a 3x3 neighbour beyond 0.4.57's 3% + 0.5-block tolerance. Those pixels refused their history every
frame and showed the raw nudge, so the anti-aliased terrain vibrated with the camera still. Two
smaller causes compounded it: pixels alternating with the sky had no history at all, and where the
nudge faded in, the history share faded in with it instead of arriving first.

**Safer action:** for static distant terrain, let the neighbourhood colour check reject stale
history rather than depth; take history only from pixels that were cached terrain or sky; blend
the sky pixels beside cached terrain; bring history to full share before the nudge begins. 0.4.58
did this and the owner found the still-camera vibration gone. The checks forbid a stored-depth
test in `lodtaaresolve.fsh`.

**Found:** 2026-09-11, Session 86 (measured on a capture; fixed and human-tested in 0.4.58).

### G176 - The render-scale upscale is read from the Luma target, not the primary one

**Trigger:** judging how the game upscales a render scale below 100% from the primary
framebuffer's texture filter.

**Trap:** at `ssaa <= 1` the primary colour texture is NEAREST-filtered, which suggests blocky
nearest-neighbour upscaling. The final pass samples the Luma framebuffer instead, which is always
LINEAR, so the upscale is smooth. Session 86 told the owner the wrong answer once before
decompiling the final pass.

**Safer action:** follow the texture the final pass actually reads before drawing a conclusion
about scaling artefacts.

**Found:** 2026-09-11, Session 86 (source-traced, decompiled 1.22.7).

### G177 - Changing FOV in game moves the near plane until restart

**Trigger:** an in-game FOV comparison, such as the 60-to-20-degree test that confirmed distant
shimmer was aliasing.

**Trap:** the camera starts with a 0.1-block near plane, but `OnFowChanged` sets it to
`clamp(0.1 - fov/90/25, 0.025, 0.1)` whenever FOV changes mid-session: 0.091 at 20 degrees and
0.073 back at 60, until the game restarts. Depth precision, and anything measured from it, then
differs from a fresh start at the same FOV.

**Safer action:** restart the game after an FOV test before taking depth or precision evidence at
the original FOV, or record the projection with the evidence (`.dlwater capture` stores it).

**Found:** 2026-09-11, Session 86 (source-traced, decompiled 1.22.7).

### G178 - A dialog re-composed inside its own click

**Trigger:** switching a `GuiDialog`'s tab by building a new composer in the tab strip's click
handler.

**Trap:** `capi.Gui.CreateCompo(name, ...)` disposes the composer already registered under that
name (`GuiComposerManager.Create`), while assigning `SingleComposer` disposes nothing. Re-composing
inside the handler disposes the composer whose element is still handling the click, and disposing
the old composer again by hand afterwards would dispose it twice.

**Safer action:** queue the re-compose with `capi.Event.EnqueueMainThreadTask`, so it runs once the
click has finished, and let `CreateCompo` do the disposal. The `.dlconfig` tabs work this way; the
owner confirmed tab switching in 0.4.60.

**Found:** 2026-09-12, Session 86 (source-traced, decompiled 1.22.7; human-tested).

### G179 - String literals in a built DLL can start at either byte alignment

**Trigger:** verifying that a packaged DLL contains a new string literal by decoding the whole file
as UTF-16 and searching the result.

**Trap:** user-string literals are UTF-16, but a literal can start at an odd byte offset, and a
decode from offset 0 finds only those that start on an even one. 0.4.58's zip check reported two
literals missing from a correct build; nothing was installed until the check was fixed.

**Safer action:** search both alignments (decode from offset 0 and from offset 1), or decompile the
type and compare the member directly, as the 0.4.61 check did for the anti-aliasing defaults.

**Found:** 2026-09-11, Session 86.

### G180 - An exact comparison against the atlas placeholder misses its opaque repack

**Trigger:** deciding whether a palette colour is the missing-texture placeholder by comparing it
to `UnknownTexturePosition.AvgColor` with `==`.

**Trap:** the atlas stores that average with alpha 0 (`0x00FCFCFC` on 1.22.7), while
`StableColorOf` averages its samples and packs them opaque (`0xFFFCFCFC`), and a colour read from
the texture's own pixels comes to the file mean (`0xFFF9F9FF`). Neither equals the atlas value, so
`RepairPlaceholder` never fired on that path and the grey or other-texture fallback was skipped.
Every chiselled block a server captured was stored near-white: on the owner's cache, 2,035 of 2,387
level-0 microblock entries.

**Safer action:** compare RGB only, against both the atlas average and the file mean
(`LodPaletteRepair.IsPlaceholder`). A zero reference matches nothing.

**Found:** 2026-09-12, Session 87 (measured from the cache; fixed in 0.4.62).

### G181 - A block whose look lives in its block entity has no type-level colour

**Trigger:** colouring a chiselled block, a clutter piece or a cluttered bookshelf from its block
type: on a server, which has no atlas; when recolouring a section a server captured; or when
repairing a stored colour of 0.

**Trap:** the type's own texture is the missing-texture image. The materials or props that make up
its look are stored per position in the block entity, which only the side holding the loaded chunk
can read. Ruins built from these blocks drew white at distance while looking right up close.

**Safer action:** read the block entity where the capture job is created, while the chunk is loaded,
and record a chisel as the ordinary block it shows, its most visible material
(`LodChiselStandIn`); every side then stores the same block and every colour path handles it. A
block-entity block that still reaches a type-level colour takes another of its own textures or
neutral grey, never the placeholder. Settled decision 36.

**Found:** 2026-09-12, Session 87 (measured from the cache and the decompiled engine; fixed in
0.4.62 and human-tested).

### G182 - A section's palette keeps the first colour it saw for a block id

**Trigger:** expecting a fresh client capture to correct a colour stored earlier for the same block
in the same section.

**Trap:** `LodSection.FindOrAddPaletteEntry` matches on block id alone and returns the stored entry
with its old colour. The owner stood beside the white tower while vanilla drew it and the client
captured those columns, but the chisels reused the stored near-white entry.

**Safer action:** correct stored colours on load, as `Reclassify` does for plain blocks and
`RepairPlaceholderEntries` for block-entity blocks, or change what the run records, as chisel
stand-ins do: a different block id gets its own entry.

**Found:** 2026-09-12, Session 87 (source-traced).

### G183 - The game API declares its own `Func`

**Trigger:** writing `Func<...>` in a file that imports `Vintagestory.API.Common`.

**Trap:** that namespace declares `Func<T1, TResult>` as well, so the build fails with CS0104,
ambiguous between it and `System.Func`. The existing code already writes `System.Func` for this
reason without saying so; the first 0.4.62 build failed on it.

**Safer action:** write `System.Func<...>` wherever the API namespace is imported.

**Found:** 2026-09-12, Session 87.

### G184 - A boundary marker takes the colour of the region it introduces

**Trigger:** maintaining separate colour arrays for the shaded LOD regions and the L1-L6 boundary
markers.

**Trap:** the marker number names the region to its right, not the zero-based boundary index. Using
the same index in both arrays shifts every frame by one colour, so a correct map still teaches the
wrong legend. The first 0.4.63 owner screenshots caught exactly this mismatch.

**Safer action:** keep one L0-L6 palette. Shade region `level` from entry `level`, and draw boundary
marker `i` from entry `i + 1`.

**Found:** 2026-09-12, Session 88 (human-observed; fixed and accepted in 0.4.64).

### G185 - A mirrored vanilla setting must remain vanilla-owned

**Trigger:** exposing a base-game setting in a mod editor as a convenience control.

**Trap:** copying the current value into mod configuration creates two sources of truth. Different
ranges, increments, commit timing, preset side effects or Cancel behavior then make the mod page
disagree with the game's own Settings page.

**Safer action:** source-trace the vanilla control and write its real setting with the same
interaction contract. The Horizons marker writes `ClientSettings.ViewDistance` at mouse-up, uses
32-1,536 in steps of 32, marks Graphics Custom, and is not rolled back by mod Cancel.

**Found:** 2026-09-12, Session 88 (source-traced from Vintage Story 1.22.7; harness-tested and
human-accepted in 0.4.64).

### G186 - The pause menu stops game ticks, not render stages

**Trigger:** expecting owner-thread loading and publication registered only on the ordinary game
tick to continue behind the single-player pause menu.

**Trap:** completed worker results, cache requests and mesh publication stop draining even though
the renderer is still being called. Forcing the game to unpause or synthesizing simulation ticks
would fix the symptom by changing game behavior.

**Safer action:** make the behavior optional and invoke the same bounded owner-thread work from the
continuing render stage at the ordinary 50 ms cadence. Do not advance simulation and do not add a
second publisher.

**Found:** 2026-09-12, Session 88 (source-traced and harness-tested; direct runtime progress witness
remains open).

### G187 - Nominal frame dimensions can disagree with the framebuffer being copied

**Trigger:** validating a GPU depth-copy path against the client API's reported frame width and
height while render scaling or another internal render-size choice is active.

**Trap:** the API can report the window's nominal 2560x1440 frame while the concrete primary
framebuffer, viewport and depth texture are all 1920x1080. A strict compatibility check then rejects
a valid depth copy and `.dlgpu on` fails even though the source and destination resources agree.

**Safer action:** use the concrete primary `FrameBufferRef` dimensions as the authority for resources
attached to that framebuffer. Keep nominal API dimensions only as a fallback and diagnostic, and log
both when they disagree.

**Found:** 2026-09-12, Session 89 (0.4.65 owner failure; corrected and owner-passed in 0.4.66).

### G188 - A held key was never offered again, and the only refresh replaced whole sections

**Trigger:** registering keys from a second cache (the server half's sibling cache, or a server's
manifest) against a client cache that already holds some of them.

**Trap:** skipping every key the client holds leaves a copy taken while pregen had filled only its
edge incomplete for good; the far view draws thin walls with sky between them. The level-0 refresh
that did exist replaced the whole section, erasing columns only the client held.

**Safer action:** merge column by column (`LodSection.MergeFrom`). Fill only missing columns on a
first sighting and at every parent level; let a level-0 row the server rewrote after the client saw
it replace the columns it carries, never erasing client-only columns or observed snow. Keep reloads
of held keys on local disk.

**Found:** 2026-09-12, Sessions 89-90 (645 of 2,912 client rows behind the server, measured offline;
fixed and human-tested in 0.4.68).

### G189 - An incremental rowid scan needs a full-scan backstop, and ModifiedMs sits behind the blob

**Trigger:** watching a SQLite table that another process writes, to find changed rows.

**Trap:** reading a column stored after a large blob (here `ModifiedMs` after `Data`) walks every
row's overflow pages: 828 ms of CPU per scan of a 1.8 GB cache. `rowid > @last` is almost free, and
`INSERT OR REPLACE` numbers a rewritten row above every existing one, but SQLite reuses the top rowid
after that row is deleted, so the incremental query alone can miss rows.

**Safer action:** read only `rowid` and key columns (answered from the primary-key index), scan
incrementally, and run a full key scan periodically and whenever `max(rowid)` falls below the highest
seen. `StoreChecks.AStoreRewriteGetsANewRowid` tests the premise against the real store.

**Found:** 2026-09-12, Session 90 (measured offline on the owner's cache; harness-tested).

### G190 - A producer that loads columns without keeping them must pace to the capture queue

**Trigger:** loading chunk columns for capture, as the savegame sweep does, without keeping them
loaded.

**Trap:** the engine unloads such a column within seconds. Loading at a fixed rate while capture fell
behind let the queue reach 792 and dropped 4,043 columns uncaptured in one session, and a column that
is never captured is a permanent gap in both caches.

**Safer action:** hold loads while the pipeline's total capture backlog (pending columns plus the
worker) is at its limit (`LodSavegameSweep.LoadsAllowed`, 32), or keep columns loaded until captured,
as the planned generation job does.

**Found:** 2026-09-12, Session 90 (log-measured; paced in 0.4.69, harness-tested only).

### G191 - Vanilla pregen can leave unfinished one-chunk lines that no cache holds

**Trigger:** thin, straight, one-chunk-wide gaps remaining in the distant view of a pregenerated area
after every merge has finished.

**Trap:** they look like a delivery bug. In the owner's 301 x 301 chunk pregen square, 2,461 chunk
columns sat at vanilla's pass 5 of 6 in north-south lines and were never captured; only 80 missing
columns were finished ones the server half had failed to capture.

**Safer action:** classify a gap offline before chasing it: the savegame mapchunk `currentpass`
(protobuf field 4, 6 is done, key `x | z << 27`) against both caches. Unfinished columns fill in once
vanilla finishes them, for example when a player flies near them.

**Found:** 2026-09-12, Session 90 (measured read-only against the live files; the owner's flight).

### G192 - An absence sample cannot accuse one producer while another generator is active

**Trigger:** checking that a savegame sweep did not generate positions which were absent before
its probe, while vanilla pregen or another producer may be filling the same world.

**Trap:** observing a position become present establishes a change, not which producer caused it.
A correct non-generating sweep then reports a false safety failure.

**Safer action:** observe the engine generation queue before the sweep issues its own loads. If
other generation was already active and an absent sample grows, report `Inconclusive`; reserve
`Unsafe` for a change the sweep can actually own.

**Found:** 2026-09-13, Session 91 (source-traced; fixed and harness-tested in 0.4.71).

### G193 - A server-cache row is not proof of saved terrain

**Trigger:** skipping real world generation because the LOD server cache already holds the column.

**Trap:** `/dlgen` and future frontier peeks deliberately put transient seed-generated terrain in
that cache without writing a map chunk to the savegame. Treating the row as provenance leaves the
real world permanently absent.

**Safer action:** pre-skip only the real-generation job's own durable completion bitmap, or prove
the map chunk exists through the engine/savegame existence test. Cache presence alone is never the
proof.

**Found:** 2026-09-13, Session 91 (source-traced; fixed in 0.4.74).

### G194 - One level-0 LOD section is four vanilla chunk columns

**Trigger:** translating a captured `SectionKey(0, sx, sz)` into progress for a plan indexed in
vanilla chunk coordinates.

**Trap:** L0 is 64×64 blocks while a vanilla chunk column is 32×32. Treating `sx,sz` as chunk
coordinates checks and credits the wrong plan cell, so durable progress, checkpoints, resume bits
and percentage logs do not advance.

**Safer action:** map an L0 key to its 2×2 chunk footprint and credit every planned chunk in that
footprint which the captured bitset actually contains. Keep section and chunk units explicit in
names and tests.

**Found:** 2026-09-13, Session 91 (source-traced; fixed and checked in 0.4.74).

### G195 - Public chunk unload is not a safe kept-generation release

**Trigger:** calling the public `UnloadChunkColumn` after generating with
`LoadChunkColumn(..., keepLoaded: true)`.

**Trap:** the public 1.22 path disposes the column immediately; it is not the normal age-and-save
path assumed by the initial design. Calling it before the job's exact capture/durability obligation
is satisfied can discard the state the lease existed to protect.

**Safer action:** bind the concrete WorldAPI wrapper to `ServerMain`, remove only the job's entry
from the force-loaded collection, and do so only after the job-owned obligation is safe. Fail closed
if that engine seam cannot be validated.

**Found:** 2026-09-13, Session 91 (decompiled 1.22.7; fixed in 0.4.75).

### G196 - A Settings action cannot depend on the integrated server it just paused

**Trigger:** putting a server round-trip control inside Vintage Story's ordinary Settings window
in integrated singleplayer.

**Trap:** opening Settings pauses the game and suspends the integrated server. The client can draw
and click the page, but its prepare/start request cannot be answered until the page closes; a brief
status change then reverts or times out.

**Safer action:** make the embedded page hand off to the same editor in a standalone live dialog,
closing Settings first. Do not resume simulation merely to make the control work.

**Found:** 2026-09-13, Session 91 (human-observed; fixed in 0.4.75).

### G197 - A bounded producer must wait on its own obligations, not global dirtiness

**Trigger:** deciding that a generation tile can finish only when the shared LOD pipeline has zero
dirty or capture work.

**Trap:** savegame sweep, snow refresh, player movement and ordinary captures may keep the global
counters nonzero forever. The bounded job has finished its own tile but appears unable to resume or
restart after a pause.

**Safer action:** at tile and final boundaries, wait only for the producer's kept-column leases and
its captured-but-not-durable L0 rows. Retain the shared backlog thresholds as brakes while issuing
new work, not as a global-idle completion condition.

**Found:** 2026-09-13, Session 91 (human-observed; fixed and then human-passed in 0.4.76).

### G198 - Prove the worldgen thread setting at runtime, not from the intended test label

**Trigger:** comparing world generation under different thread counts.

**Trap:** the relevant Vintage Story setting is `MaxWorldgenThreads` in
`servermagicnumbers.json`, read once per server process; there is no equivalent ordinary
`serverconfig.json` Boolean. A value of 6 means five additional pass threads plus
`chunkdbthread`, while `--reducedthreads` suppresses all additional threads. A mislabeled run can
therefore silently measure one thread.

**Safer action:** inspect the exact sandbox file and launch arguments, then record named engine
threads. A six-thread run must expose `worldgen1` through `worldgen5`; a two-thread run must expose
`worldgen1`. CPU samples can show how much each performs, but a zero one-second delta on a brief pass
does not mean the thread was absent.

**Found:** 2026-09-14, Session 91 (decompiled engine source plus controlled full/minimal-stack
runtime benchmarks).

### G199 - The engine's generating-chunk count never sees peeks

**Trigger:** pacing transient previews (`PeekChunkColumn`) by `WorldAPI.CurrentGeneratingChunkCount`.

**Trap:** the counter is the size of the real-generation request queue. Peeks live in a separate
peek queue, with capacity `RequestChunkColumnsQueueSize / 5`. A producer braked only by the counter,
as Farseer's is, never slows itself however many peeks it has queued.

**Safer action:** count your own peeks in flight and cap them. Read the counter only as the "real
loads are pending" signal, and yield to it. The silhouette builder does both: `MaxPeeksInFlight` 4
at a rate of `PreviewsPerSecond` 16, and it holds while 8 or more real chunks are pending. (The
in-flight cap was recorded here as 16 until Session 100; 16 is the per-second rate.)

**Found:** 2026-09-13/14, silhouette preparation and Session 92 (decompiled 1.22.x).

### G200 - The cached draw step returns early when no cached terrain is in view

**Trigger:** adding a pass that must draw where cached terrain is absent, such as silhouettes seen
out to sea.

**Trap:** `LodTerrainRenderer.PrepareRenderFrame` stops before preparing the frame when there are
no cached meshes or the draw list is empty, and `RenderFrame` then returns at once. A pass placed
inside `RenderFrame` draws nothing in exactly the views it exists for, and nothing reports it.

**Safer action:** give such a pass its own step after `RenderFrame` in `OnRenderFrame`, with its own
guards. Let it call `ApplyZFar`, which does nothing when the needed distance is unchanged.

**Found:** 2026-09-14, Session 92 (source-traced while building 0.4.77).

### G201 - The log folder holds only the latest launch

**Trigger:** diagnosing a hang or crash from the game's logs.

**Trap:** `VintagestoryData/Logs` holds only the most recent launch. When the game next starts, each
earlier launch moves to `Logs/Archive/<start time>`. Session 92 examined the clean 16:11 quit and
blamed it for a hang that happened in the launch before.

**Safer action:** check every launch in `Logs` and `Logs/Archive`. Look for "Stopped the server!" in
the server log and "Exiting game now" in the client log. A launch missing them is the one that hung
or was killed.

**Found:** 2026-09-14, Session 93.

### G202 - Server elapsed time stops while the game is paused

**Trigger:** timing server work with `sapi.World.ElapsedMilliseconds`.

**Trap:** it is `ServerMain.totalUnpausedTime`, which `ServerMain.Suspend` stops. A duration measured
with it leaves out every pause. In 0.4.80, "answered again 2 s after previews were stopped" spanned
minutes of wall time.

**Safer action:** use it deliberately where paused time must not count; the silhouette preview
admission (`LodPreviewAdmission`, formerly the stall watch) does. Say which clock a logged duration uses, and otherwise use wall-clock time.

**Found:** 2026-09-14, Session 93 (source-traced, decompiled 1.22.7; log-measured).

### G203 - A preview never keeps the map region it builds

**Trigger:** issuing several previews (`PeekChunkColumn`) in a region the savegame does not hold.

**Trap:**
- `PeekChunkAreaLocking` builds each chunk's map region through `GetOrCreateMapRegionNoStore`. That
  runs every worldgen mod's region step, and the region is dropped when the preview ends.
- The next preview in the same region builds it again.
- The silhouette lattice previewed each unexplored region four times. The server debug log shows
  identical dungeon placements repeated four times per region on both of the owner's worlds.

**Safer action:** preview an unexplored region once, as 0.4.81 does, or use a height source that
builds no regions.

**Found:** 2026-09-14, Session 93 (source-traced; log-measured).

### G204 - A busy world-generation thread delays pausing and quitting

**Trigger:** anything that queues long work on the world-generation thread (`chunkdbthread`), such as
previews on a heavily modded world.

**Trap:**
- Pausing waits up to 60 s for every server thread (`ServerMain.Suspend`), then gives up with "The
  following threads were not suspended: chunkdbthread".
- Stopping also waits for the thread's current tick.
- In 0.4.80, on the owner's `bodanboys` world, one tick lasted about 3.5 minutes, and leaving the
  world took about 2 minutes.
- Why the tick lasted so long is not established. Both such stalls followed a burst of
  Watersheds/TerraPrety coast-map errors.

**Safer action:**
- Never assume the thread answers promptly.
- Count your own answers and pause admission when they stop; never latch off for the session (G199,
  G442, `LodPreviewAdmission`).
- Stop on worldgen errors (`LodWorldgenErrorBrake`).
- Keep few items queued on the thread.

**Found:** 2026-09-14, Session 93 (log-measured; source-traced).

### G205 - With Watersheds installed, both height accelerators are one function

**Trigger:** comparing, choosing or combining Algernon's Terrain Sampler and Watersheds' own
sampler.

**Trap:**
- With Watersheds loaded, Algernon's Terrain Sampler answers
  `WatershedsGenTerra.GetPreWatershedsBlockColumnHeight`.
- Watersheds' `GenTerraSampler.SampleHeightWithContextCore` runs the same steps: column distortion,
  river-valley influence, `CalculateColumnHeight` and the climate sea-level adjustment.
- In both Session 94 runs the two gave identical errors, down to the worst points; only timing
  differed.
- "Pre-Watersheds" does not mean before rivers. Both include river valleys, and neither applies the
  channel carve that real generation does last.

**Safer action:**
- Treat them as one accelerator wherever Watersheds is installed.
- Judge Algernon's own generator only on worlds without Watersheds.
- Describe neither as "before rivers".

**Found:** 2026-09-14, Session 94 (source-traced, decompiled Watersheds 7.0.4 and Algernon's
Terrain Sampler 1.3.0; measured on two test servers).

### G206 - A silhouette builder on a dedicated server would serve every modded client

**Trigger:** letting a dedicated server hold a silhouette builder, for example to measure heights.

**Trap:**
- Until 0.4.83 the welcome advertised Features bit 2 wherever a builder existed.
- `LodAssistClient.SendSilhouetteRequest` sends whenever that bit is set.
- Every modded client that joined would then be sent silhouettes with no reach clamp. That is P3's
  unbuilt dedicated opt-in.

**Safer action:**
- Keep "holds heights" and "offers silhouettes" separate. Since 0.4.83, `silhouettesOffered` gates
  both the bit and the request handler.
- The developer switch `VINTAGEHORIZONS_SILHOUETTE_MEASURE` only keeps heights.
- The real opt-in waits for the reach clamp.

**Found:** 2026-09-14, Session 94 (source-traced).

### G207 - "Rain heights from old saves" also counts bare columns in new worlds

**Trigger:** reading the rain-height count in the silhouette status line.

**Trap:**
- A column counts when its worldgen height map equals its rain height map in all 1,024 entries.
- An old save's copied map looks like that, but so, presumably, does a new column with nothing
  above its ground.
- Two brand-new worlds counted 6 of 2,003 and 51 of 5,438 column loads.
- The heights are used as captured either way.

**Safer action:** do not read the count as old-save columns. Check how old the save is before
drawing conclusions from it.

**Found:** 2026-09-14, Session 94 (log-measured; the check is source-traced, the bare-column cause
inferred).

### G208 - Sea level comes from the world, not the map height

**Trigger:** reading heights against sea level, as in comparison figures, silhouette water or
land/sea counts.

**Trap:**
- The default formula gives about 110 on a 256-block map.
- Fresh test worlds with the owner's mods and configs report 82 (`sapi.World.SeaLevel`, recorded in
  0.4.84's map file).
- Session 94 inferred 110 and called the worst comparison points sea floor. At 82 they were shallow
  water and low land. In the dense run, 422 of the 430 cells off by 8 blocks or more were on land or
  at the coast.

**Safer action:** read sea level from the world and say where it came from. The comparison's
statistics already do, and the map file records it.

**Found:** 2026-09-15, Session 95 (measured; why it is 82 is not traced).

### G209 - Silhouette replies can beat the client store path

**Trigger:** persisting a tile only at network receipt while the store path is supplied later from
`LevelFinalize`.

**Trap:** a current tile can arrive, decode and display before the ordinary cache has supplied the
world-specific sibling path. The tile is authoritative but there is no open store to save it, so
the first session after adding persistence can become the one session that does not persist.

**Safer action:** retain the keys of authoritative network confirmations and backfill their immutable
tile snapshots when the store opens. Store reads must never acquire current-session authority over
a later server reply.

**Found:** 2026-09-16, Session 97 (source-traced; fixed in 0.4.89).

### G210 - Lowering a height-field join creates a sky slit unless geometry bridges it

**Trigger:** resolving overlap or z-fighting by lowering the Farseer boundary vertex below the real
cached edge.

**Trap:** the Farseer mesh is a top surface. Lowering its edge creates no vertical face between the
old and new heights, so the attempted underlap becomes a visible strip of sky. Exact coplanar
contact avoids that slit but can expose raster mismatch or visible overlap elsewhere.

**Safer action:** bridge only the unresolved edge, not the whole field. Keep the distant Farseer
surface at its representative height, slope an adjustable apron down near the replacement
frontier, and let exact live-geometry suppression make ready real terrain authoritative. The
0.4.94 skirt/buried-band implementation solved the literal slit but was rejected visually and
removed in 0.4.95.

**Found:** 2026-09-16, Session 97 (human-observed before 0.4.94; source/harness fix in 0.4.94).

### G211 - A reach or shape dial must not rebuild the whole Farseer disc at once

**Trigger:** clearing all client tiles/meshes when reach changes, or immediately marking every tile
dirty for each shape-slider event.

**Trap:** useful immutable tiles are thrown away and the whole disc decodes, snapshots, meshes and
uploads again. Dragging a dial multiplies that work and the owner sees severe game hitches even if
mesh construction itself uses a worker.

**Safer action:** retain the old/new reach intersection, update demand in place, prune gradually,
debounce shape changes, enqueue bounded rolling remeshes, cap worker jobs, and separately bound the
owner-thread publication/snapshot step.

**Found:** 2026-09-16, Session 97 (human-observed; fixed in 0.4.93).

### G212 - Cached terrain data is not drawable replacement geometry

**Trigger:** suppressing Farseer because the LOD cache has data, a request exists, or a build is in
flight.

**Trap:** those states can precede GPU-ready replacement geometry. Farseer disappears first and the
player sees sky until vanilla or LOD publication catches up. The same distinction already matters
in the vanilla-to-LOD handoff: availability is not appearance readiness (G94).

**Safer action:** keep Farseer until a resident vanilla or LOD representation can actually cover
the ground cell. Unknown and partial answers fail open. Tie the proof to the installed mesh
publication, not mutable source data or scheduled work.

**Found:** 2026-09-17, Session 98 (human-observed in the 0.4.98–0.4.99 handoff; fixed by the
0.4.101 installed-mesh coverage path).

### G213 - A frustum-selected draw list cannot own persistent ground

**Trigger:** reusing the current frame's visible/selected LOD commands to decide whether Farseer
must yield.

**Trap:** frustum membership changes with camera direction. Turning in place then changes terrain
ownership: Farseer shifts back and forth, and a gap can open beside real LOD even though neither
terrain dataset changed.

**Safer action:** choose ownership from stable resident state and camera position/distance only.
Frustum and current-frame selection may reject draw work, but they may not decide which system owns
a ground cell.

**Found:** 2026-09-17, Session 98 (human-observed in 0.4.99; camera reaction removed in 0.4.100).

### G214 - L0 readiness does not describe the LOD terrain that is on screen

**Trigger:** recognizing only level-0 meshes when another renderer can substitute resident parent
levels.

**Trap:** the stable answer is still wrong. A coarser parent at L1–L6 can visibly draw while the
level-0 descendants are absent, so Farseer remains over terrain the player can already see. This
caused the broad overlap in 0.4.100 after its camera-yaw fix.

**Safer action:** represent every resident level. Select the distance-appropriate target, then a
resident coarser parent, then resident finer descendants. Test the ordering independently of the
camera frustum.

**Found:** 2026-09-17, Session 98 (human-observed and source-traced in 0.4.100; harness-fixed in
0.4.101).

### G215 - A resident coarse mesh does not necessarily cover its whole footprint

**Trigger:** treating a section key or its rectangular bounds as proof that every enclosed ground
cell has opaque terrain.

**Trap:** sparse, partial, clipped or otherwise empty cells are overclaimed. Suppressing the
fallback across the whole coarse footprint can expose sky even though the mesh is resident.

**Safer action:** derive compact coverage from the opaque top surfaces the mesher actually emits,
at the required ground-cell resolution, and carry that immutable mask with the exact mesh result
through publication. Do not rescan geometry or query later-mutated section data at draw time.

**Found:** 2026-09-17, Session 98 (source-traced; implemented and harness-tested in 0.4.101).

### G216 - Camera-relative hill shading looks like moving geometry

**Trigger:** adding contrast to distant Farseer ridges from view direction or another
camera-relative light vector.

**Trap:** the shades change while the player turns. On deliberately coarse, overlapping hills that
reads as the terrain shifting—the same class of symptom as an unstable ownership mask.

**Safer action:** reconstruct the geometric surface normal and shade from a world-space light
direction. A gentle world-distance term may separate depth layers; neither answer should depend on
camera yaw.

**Found:** 2026-09-17, Session 98 (flat ridges human-observed; world-directed slope/depth fix is
source/static-tested in 0.4.101 and awaits visual acceptance).

### G217 - Fog painted into terrain surfaces stays flat and exposes the ownership grid

**Trigger:** concealing the Farseer/LOD join by blending a fog colour directly into each terrain
surface near the exact ownership mask.

**Trap:** the colour can soften a line but cannot hang above the surface, spill down a cliff or
occupy empty air. Its shape inherits the 32-block cells and terrain triangles, so a heavy treatment
looks like bright angular paint rather than atmospheric fog.

**Safer action:** keep the exact ownership mask, but use it to drive an atmospheric medium that can
occupy empty air. The first working form used crossed translucent geometry; G244 records why that
representation was later retired. The current answer is one signed-distance/height field and one
depth-aware density integration, with world-space noise shaping the bank rather than painting the
terrain.

**Found:** 2026-09-17, Session 99 (human-observed in 0.4.102; replaced in 0.4.103).

**Representation updated by G244, 2026-09-20, Session 106.** The need for a separate atmospheric
medium stands; crossed translucent geometry does not.

### G218 - A seam veil drawn before OIT cannot reliably conceal water

**Trigger:** drawing translucent seam fog during the opaque callback and expecting later water to
remain both intact and hidden by that fog.

**Trap:** primary alpha belongs to later water/OIT composition. Writing alpha or depth can remove
or blacken water; even an RGB-only opaque-stage fog draw is earlier than water, so OIT can repaint a
sharp water/chunk edge over the veil afterward.

**Safer action:** treat the fog as a final atmospheric overlay. Sample primary depth read-only,
preserve primary alpha and depth, and composite the fog after OIT. Keep water shaders, liquid depth,
revealage, ownership and the shared terrain readiness mask out of a fog-only correction.

**Found:** 2026-09-17, Session 99 (black/missing water human-observed in 0.4.103; post-OIT result
human-positive in 0.4.107).

### G219 - The engine blend helper may configure attachments a custom framebuffer does not own

**Trigger:** calling `GlToggleBlend(true)` while a custom framebuffer exposes only
`ColorAttachment0`.

**Trap:** with SSAO enabled, the helper also configures indexed blend outputs used by the engine's
other attachments. Those attachment indices do not exist on the one-color fog framebuffer, so the
first otherwise valid draw raises OpenGL `InvalidOperation`.

**Safer action:** on a custom single-attachment pass, enable blend directly and set its blend
equation/function explicitly. Capture and restore the surrounding GL state, and keep a static check
that the general helper is not reintroduced.

**Found:** 2026-09-17, Session 99 (production-observed in the 0.4.104 client log; source-traced and
fixed in 0.4.105).

### G220 - Shader compilation does not validate the type of a later uniform upload

**Trigger:** uploading an integer C# value to a GLSL uniform declared as `float` and assuming the
runtime will convert it because the shader compiled.

**Trap:** the shader program compiles successfully, then the typed OpenGL uniform call raises
`InvalidOperation` on the first draw. The failure looks like a framebuffer or blend problem because
it occurs in the same guarded pass.

**Safer action:** match the C# upload overload to the declared GLSL type explicitly. When an integer
domain value feeds a float uniform, cast at the call site and protect the call with a source/static
regression check.

**Found:** 2026-09-17, Session 99 (production-observed in the 0.4.105 client log; fixed in 0.4.106,
whose fog the owner then reported as very good).

### G221 - Independent seam strips leave a diagonal hole at a turn

**Trigger:** building a fog strip per straight ownership edge and ending each one at its grid
vertex.

**Trap:** at a ninety-degree turn, the two rectangular strips cover their own axes but not the
diagonally adjacent quadrant. From above, the gap looks exactly like a missing fog chunk even
though both incident edges are present.

**Safer action:** detect vertices with both a horizontal and vertical incident boundary and add one
layered low-density cap there. Straight vertices need no cap, so do not thicken every segment to
solve a corner-only topology problem.

**Found:** 2026-09-17, Session 99 (human-observed in 0.4.106; first filled in 0.4.107).

**Superseded by G223, 2026-09-18, Session 100.** The requirement stands - a turn must not leave a
missing adjacent quadrant - but a separate cap is the wrong remedy, because it is a second body at a
different density and its join stays visible however large it is. Each strip now fades its own
geometry one spill past any end the frontier does not continue collinearly, and two swept ends fill
the quadrant between them.

### G222 - A circular cap does not fill the square footprint of intersecting fog bands

**Trigger:** covering G221's turn with an octagonal/radial cap whose diagonal coordinates are
`spill × 0.7071`.

**Trap:** each straight strip reaches the full spill distance on its axis, but the radial cap
reaches only 70.7% on each diagonal axis. The remaining square corners still read as a rounded bite
or missing adjacent fog section.

**Safer action:** extend the cap to `spill` on both diagonal axes. Keep all perimeter weights zero,
so interpolation still fades organically and the larger footprint does not become a hard square.

**Found:** 2026-09-17, Session 99 (human-observed in 0.4.107; source/harness-fixed in 0.4.108 and
awaiting focused visual acceptance).

**Reversed by G223, 2026-09-18, Session 100.** The square footprint this prescribes is itself the
sharp corner: it reaches `spill x 1.414` on the diagonal while the straight bands reach `spill`, so
it protrudes at every turn. Neither the circle nor the square is right; the footprint wanted is the
segment dilated by the spill, which reaches `spill` in every direction.

### G223 - A square swept end grows a tooth at every turn of a staircase frontier

**Trigger:** giving a fog strip a full square footprint wherever the ownership frontier does not
carry straight on, after G221/G222.

**Trap:** the frontier is normally a 32-block chunk-grid staircase, so every vertex is a turn and
every strip is swept at both ends. Each square corner reaches `spill x 1.414` diagonally, past the
reach of the neighbouring strips, and their union becomes a regular sawtooth along both rims. It is
correct only for the rare isolated turn between two long straight runs, which is the case a single
annotated screenshot happened to show.

**Safer action:** close a swept end as an arc, so a strip's footprint is its segment dilated by the
spill - a stadium, reaching one spill in every direction. Two cross-sections at `(0.556, 0.831)` and
`(1.0, 0.12)` in along/half-width fractions of the spill approximate it well enough. Judge such a
change on a staircase fixture, never on one isolated turn.

**Found:** 2026-09-18, Session 100 (human-observed in 0.4.109; reproduced offline from the real mesh
and fixed in 0.4.110).

### G224 - A fixed quad diagonal cuts the far triangle off from a lone dense corner

**Trigger:** stitching a strip's cross-sections into quads with a constant triangulation, where one
end of the strip fades to zero.

**Trap:** a quad whose only non-zero weight is at one corner has that corner on just one of its two
triangles under a fixed diagonal. The other triangle interpolates flat zero, so the fade loses half
its quad and the shape gains a diagonal bite.

**Safer action:** split along the diagonal joining the two heavier corners. An ordinary quad has
equal sums on both diagonals and keeps its original split, so nothing else moves.

**Found:** 2026-09-18, Session 100 (measured offline while building 0.4.109).

### G225 - Shading does not move an outline that geometry put there

**Trigger:** trying to soften a hard-edged translucent volume by curving its density profile or by
warping its noise.

**Trap:** two independent failures, both of which look right on paper:

- a smooth curve through zero, such as `smoothstep`, leaves the zero-crossing exactly where it was.
  Only the gradient's shape changes, and the silhouette does not move at all.
- a domain warp whose wavelength is larger than the features being hidden translates them instead of
  dissolving them. A warp at 1.6x the billow size slid a 32-block sawtooth sideways, intact.

**Safer action:** fix the geometry first and use noise to disguise what remains, not to fix it. Give
a warp at least one octave at or below the feature size, and displace the profile coordinate before
shaping it rather than after. Render the outcome before shipping it: a plan-view rasterization of the
real mesh reproduces this in seconds.

**Found:** 2026-09-18, Session 100 (two rejected 0.4.110 attempts, rendered offline).

### G226 - A drift dial must be integrated, and its rate must be in world units

**Trigger:** animating a world-anchored noise pattern under a player-adjustable speed.

**Trap:** two mistakes that combine into "the dial does nothing":

- offsetting by elapsed time multiplied by the live speed is not a rate. Every change to the dial
  displaces the whole pattern by the elapsed time, so it lurches while the slider is dragged and
  sits still afterwards, which reads as the dial being the only thing that moves it.
- expressing the rate in noise units multiplies it by the noise scale. 0.006 noise units per second
  is 0.6 blocks per second at a 100-block billow size, and invisible at seam distance.

**Safer action:** integrate the speed into an accumulated phase from the frame delta, clamp each
frame's step so a pause cannot teleport the pattern, and wrap the accumulation so a long session
keeps its interpolation precision. Express the rate in world units, applied before the noise
scaling, so a size dial changes size and not pace.

**Found:** 2026-09-18, Session 100 (human-observed through 0.4.109; fixed in 0.4.110).

### G227 - The savegame sweep does not yield to the engine's chunk queue

**Trigger:** attributing slow terrain loading to whichever Vintage Horizons feature is under
development.

**Trap:** `LodSavegameSweep.ObserveOtherGenerationQueue` records `CurrentGeneratingChunkCount` for
absence classification only. `StepLoad`'s allowance is its configured rate and the capture backlog
and nothing else, so it keeps issuing `LoadChunkColumnPriority` while a player waits for chunks,
where the silhouette builder holds at 8 pending (G199). It is also centred on spawn, not on the
player. Measured on the owner's machine it ran 7-14 columns/s for its whole load pass, pinned at its
capture-backlog ceiling, while Farseer managed 2 previews in eight minutes.

**Safer action:** before blaming a feature, read the periodic status line of every producer over the
same log window and compare their rates. The counters are already there.

**Found:** 2026-09-18, Session 100 (log-measured from the owner's `server-main.log`; source-traced).

### G228 - A one-millisecond issue budget does not make a priority chunk load background work

**Trigger:** treating a small scheduler callback or a per-second item cap as proof that the work it
submits cannot delay player terrain.

**Trap:** the sweep's 1 ms budget stops only its own loop between submissions. In the installed
engine, `WorldAPI.LoadChunkColumnPriority` aliases `ServerMain.LoadChunkColumnFast`, enters
`fastChunkQueue`, and is drained through `loadChunkAreaBlocking` before the normal bounded
`tryLoadOrGenerateChunkColumnsInQueue` slice. That blocking loop can advance player requests in the
shared request set, but the outer scheduler does not regain control until the priority target
finishes. Database load, chunk activation, main-thread callbacks, capture and storage are all
outside the 1 ms issue budget. The existence-test queue is likewise drained before the normal
slice.

**Safer action:** measure downstream queue and player-readiness effects, not only enqueue duration.
Background indexing must have an explicit player/engine-pressure yield in addition to its rate and
capture-correctness brakes. Run the controlled integrated sweep-on/sweep-off route before choosing
the signal, threshold or engine API; preserve the complete-neighbourhood and capture-before-unload
invariants.

**Found:** 2026-09-18, Session 101 (current 0.4.110 source, installed-engine decompilation and the
owner's 0.4.108 production log; player-latency magnitude remains unmeasured).

### G229 - The engine generation count misses ordinary saved-column terrain demand

**Trigger:** using `CurrentGeneratingChunkCount` as the sole signal that the startup sweep should
yield before issuing another saved-column priority load.

**Trap:** the counter represents active generation, not every player-visible saved-column load. In
the frozen-profile load-phase A/B, gates at 8 and then 1 recorded no useful holds during the
saved-terrain portion and left the 1% low/tail near the ungated result. The counter rose only when
the route reached genuinely new terrain. Sampling it every 50 ms makes short-lived states easier to
miss as well.

**Safer action:** use direct player terrain activity as the primary scheduling signal: join/rejoin
and chunk-boundary crossings open a quiet window in which the background sweep submits no priority
loads. Retain the engine count at threshold 1 as a secondary guard for real generation. Keep the
allowance capped so a long hold cannot create a catch-up burst.

**Found:** 2026-09-19, Session 102 (controlled integrated A/B; fixed and follow-up measured in
0.4.111).

### G230 - A generated route centerline can still generate a view-distance halo

**Trigger:** calling a repeated route “previously generated terrain” because every waypoint or its
centerline already exists in the frozen save.

**Trap:** the player loads an area, not one line. Session 102's route ended at generated chunk X
8050, but the final save gained 178 `mapchunk` rows at X 8053–8062 and Z 7990–8012. It also gained
2,136 `chunk` rows, exactly 178 columns times 12 vertical chunks. The view-distance halo therefore
crossed the frontier late in every otherwise-repeatable route.

**Safer action:** compare the save's terrain row counts and coordinate set before and after a run.
Describe the route as mixed unless the entire loaded halo was already present. For a sustained
world-generation benchmark, start at a known frontier and route far enough into untouched terrain
that the measured window is dominated by generation rather than saved-column streaming.

**Found:** 2026-09-19, Session 102 (read-only before/after save-database comparison).

### G231 - `GameWorldSave` fires before the engine writes, not after

**Trigger:** planning to re-read or re-fingerprint what the engine has "just written" from inside a
`GameWorldSave` handler.

**Trap:** `VintagestoryAPI.xml` documents `IServerEventAPI.GameWorldSave` as "Triggered **before**
the game world data is being saved to disk", and `LodServerCaptureSystem.OnGameWorldSave` already
depends on that ordering to flush the mod's own data *into* the same save. Anything read from the
database in that handler is pre-save. There is no post-save event in the API;
`EnumServerRunPhase.Exit` ("shutdown complete") is the only candidate for a final pass and its
ordering against the database close is unverified.

**Safer action:** use the event to learn *which* columns are about to be written, then do the read
afterwards on a thread that can tolerate `SQLITE_BUSY`. A record derived from pre-save bytes is
merely useless where it causes an extra reload, but it is unsafe wherever something later skips the
comparison on the strength of it.

**Found:** 2026-09-19, review of `PLAN_TERRAIN_CHANGE_DETECTION.md` §11 (API documentation read
offline; the plan's §4.1.4 asserted the opposite and was corrected).

### G232 - A savegame fingerprint records that you looked, not that you captured

**Trigger:** storing a per-column content fingerprint when the column's savegame row is read, then
skipping columns whose fingerprint still matches.

**Trap:** the two facts are different. If a fingerprint is committed at read time and the column's
capture then fails - three columns unloaded before the capture queue reached them in the owner's
2026-09-17 log - the cache never holds that column, yet its fingerprint matches an unchanged file
forever. Neither the next sweep nor a background audit has a mismatch to act on, because an audit
compares the file against the stored fingerprint and the file did not change. The hole is silent
and permanent.

**Safer action:** commit the fingerprint only in the completion path that marks the column durable.
Only "we hold a correct capture of this" may cause a skip; "we have looked at this" may not.

**Found:** 2026-09-19, review of `PLAN_TERRAIN_CHANGE_DETECTION.md` §11 (the plan did not state
when a fingerprint became stored, and both readings were available).

### G233 - A short session never leaves the sweep's probe pass

**Trigger:** reading a player's "I could not tell a difference" as evidence about the savegame
sweep's load scheduling.

**Trap:** the startup sweep probes before it loads, and on a large world the probe pass alone
outlasts an ordinary session. The owner's 2026-09-19 session ran 16:13:21 to 16:18:36 and had
examined 90% of 70,225 positions when he quit. The load phase never started, so 0.4.111's
player-aware gate - which guards `StepLoad` only - could not have held anything. The play verdict
was about a build whose changed code never executed.

**Safer action:** before attributing a play observation to load scheduling, confirm from
`server-main.log` that the sweep reached the load phase. For the same reason, a benchmark route
must be long enough to leave the probe pass, or it compares probe pacing under three names.

**Found:** 2026-09-19, production observation read offline from the owner's `server-main.log`.

### G234 - A quiet window renewed by movement is a stop, not a slow-down

**Trigger:** pausing background work for a fixed quiet window after each sign of player activity,
where the activity signal is something a moving player produces repeatedly.

**Trap:** the window is renewed before it expires, so the pause never lapses. 0.4.111 held new
savegame-sweep loads for five seconds after any chunk-boundary crossing. A 32-block chunk crossed
more often than every five seconds is 6.4 blocks per second - an ordinary movement speed - so above
it every crossing lands inside the previous window and the sweep stops for as long as the player
keeps walking. Measured 2026-09-19 on the owner's frozen world: about 880 sections/min ungated,
about 110/min held at 5.33 blocks/s, and a whole minute at 7/min at 6.67 blocks/s. Nothing chose
that threshold; it fell out of two constants picked for other reasons.

**Safer action:** when a hold is renewable by ordinary behaviour, give it a floor rather than a
zero, and derive the floor from the configured rate so it scales. Draw the floor from its own
allowance that only held ticks spend, so a long hold cannot burst on release. Then work out the
speed at which the window is self-renewing and write it down, because it is the number that decides
whether the mechanism is a throttle or an off switch.

**Found:** 2026-09-19, derived from the two constants and confirmed by three measured routes; fixed
in 0.4.112.

### G235 - An absolute gate hides the gate you are trying to measure

**Trigger:** testing a newly added scheduling gate on a route where an older, stricter gate is also
firing.

**Trap:** the first verification run for 0.4.112's sweep floor used the virgin-frontier route and
recorded one single load under 2,478 player holds, which looks like a broken fix. It was not. On a
virgin frontier real chunk generation is permanently in flight, so the absolute engine gate returns
a zero allowance on nearly every tick and the floor has nothing to clamp. The floor only has an
effect on saved terrain, where the engine counter is blind to ordinary priority loads (G229) and
the player hold is the only thing stopping the sweep.

**Safer action:** before measuring a gate, check which other gates fire on that route and pick one
where the gate under test is the binding constraint. The sweep's telemetry prints player and engine
holds side by side for exactly this reason; equal counts mean the route cannot separate them.

**Found:** 2026-09-19, while verifying 0.4.112.

### G236 - There is no hook after the engine's final save

**Trigger:** designing anything that must record the savegame's state once the last write of a
session has landed - a clean-shutdown marker, a post-save re-read, a "nothing is pending" flag.

**Trap:** no such moment is reachable from a mod. Decompiled 2026-09-20 from the installed engine:
`ServerSystemLoadAndSaveGame` subscribes to `OnGameWorldBeingSaved` in `OnBeginRunGame`, while mods
subscribe during world load, so mod handlers run first and the write follows (G231). At shutdown
`OnBeginShutdown` triggers that same event and saves synchronously inside it. The only phase after
everything is `EnumServerRunPhase.Exit`, and `ServerMain.EnterRunPhase` returns immediately for
`Start` and `Exit` without notifying a single system or mod. `OnSeperateThreadShutDown` disposes
the game database before that point anyway.

**Safer action:** do not build on a post-save moment. Either record the state before the write and
treat what the write will touch as unverified, or verify from the file at the next startup. The
terrain-change plan's §4.1.5 fast path assumed this hook existed; it does not, which is one of the
two reasons that fast path was not built.

**Found:** 2026-09-20, Session 103 (engine decompilation).

### G237 - A guard flag that is never cleared silences a whole periodic arm, silently

**Trigger:** a tick handler that returns early on a state flag, where some later callback is
supposed to clear it.

**Trap:** `LodSavegameSweep.verifying` was set when the absence verifier started and never cleared.
`Step()` begins with `if (!active || verifying) return;`, so every tick after the startup sweep
completed did nothing at all - in every released build from `0596d30` (2026-08-02) onward, including
the accepted 0.4.64 baseline. Automatic dormant-terrain snow refresh, its canary and its regional
campaigns have therefore never run once. Nothing reported it, because the status line reads
configured state - candidate counts, rates, campaign totals - rather than whether any work has
happened, so it always printed as healthy.

**Safer action:** clear a guard in the same commit that sets it, and prefer a counter of work done
over a description of configuration in any status line that is meant to show a background arm is
alive. A feature that reports its settings will look identical whether it is running or dead. When
reviving such an arm, check what it does before letting it run: this one issued engine priority
loads with none of the brakes the load pass had gained in the meantime.

**Found:** 2026-09-20, Session 103, while building the audit into the same dead code path.

### G238 - A continuously-modified item's age is not a queue latency

**Trigger:** reading, or gating on, an "oldest pending" age printed beside a pending count.

**Trap:** the owner's 2026-09-20 log read `52 dirty, oldest dirty 307.6s, 7.38 saves/s`. Those three
figures cannot describe one queue - 52 items at 7.38 a second drain in seconds - and the pairing
reads as a stalled writer. It is not one. `LodSaveDirtySet.Add` returns false for a key already
present, so a re-dirtied section keeps its original first-dirty timestamp, and `LodWorld.CompleteSave`
clears dirty state only when the completed revision is still the newest, so a section modified again
while its save is in flight stays dirty. During a sweep the coarse parent sections are re-dirtied
continuously by mip propagation, so one of them ages without bound while the writes keep up
perfectly. A brake on that age would have fired permanently during every sweep.

**Safer action:** trace a status number to its definition before making it a scheduling input, and
check whether the figures printed in one line can describe the same thing - inconsistent arithmetic
between them is the cheapest available signal that one of them does not mean what it says. Report
"has been changing for" separately from "has been waiting to be written", and print the real queue
depth next to it. The save queue was already bounded at `MaxStorageBacklog`, so no new brake was
warranted at all.

**Found:** 2026-09-20, Session 104, while building a storage-pressure brake that turned out to be
unnecessary; the plan's §11.3 direction and a recommendation to the owner were both reversed.

**Revised 2026-10-30, Session 120:** the same age was already an input, and Session 104 left it there:
`LodWorldGenGates` has returned `SaveBacklogAge` on it since 0.4.72, so `/dlgen`, `/dlworldgen` and Farseer
could wait for good behind a healthy writer (crystalkiori). `LodSaveDirtySet.Saved` now restarts a key's clock
when a write of an older revision lands, so the age means time since the key last reached the disk. A failed
write keeps its age. When a number is found not to mean what it says, look for what already reads it.

### G239 - A whole-row hash reports a berry bush as loudly as a landslide

**Trigger:** fingerprinting stored data to decide whether work can be skipped, by hashing the whole
stored record because that is the obvious thing to hash.

**Trap:** `LodSavegameScan` hashed every byte of a chunk row, and a chunk row carries far more than
terrain: block light, light saturation, entities, every block entity's private state, other mods'
chunk data, and placed/removed counters. Measured on the owner's world across 25 days of play,
13,754 of 62,390 columns moved their fingerprint and **17.8% of those moved only for state a
captured section cannot show** - berry-bush growth timers, mycelium, transient countdowns, mobs
walking past, Watersheds' groundwater simulation. The cost is a load and a recapture per column,
repeated every session. In byte terms the row is not mostly terrain either: other mods' chunk data
was 84% of the bytes in a sample of his rows.

**Safer action:** hash what the consumer reads, and express the rule as an exclusion list so an
unrecognised field still counts as a change. Identify the exceptions from the game's own registry
rather than by name - the capture reads chiselled blocks, and hard-coding `MicroBlock` and `Chisel`
would have dropped a modded microblock subclass out of the fingerprint silently. Version the rule
and drop stored claims when it changes: a claim under an older rule cannot match, so it would report
its column as changed forever, quietly.

**Found:** 2026-09-20, Session 105, measuring the terrain-change plan's section 10 question.

### G240 - A claim recorded before the work is a claim about a state you never held

**Trigger:** recording "we hold this version of X" using a reading taken before the operation that
produced the holding.

**Trap:** the sweep fingerprints the savegame once at world start, then loads a column and captures
it. Loading a dormant column is itself what changes it: the engine catches up its transient blocks,
its snow and its block entities on the way in, and the next save writes that. The capture is
correct, because it reads the loaded chunk - but the claim carried the *pre-load* fingerprint, so
the file no longer matched it and the next start loaded the column again for nothing. Measured at
7.0% of claims on 0.4.116 and 399 of 10,439 columns (3.8%) on 0.4.118. Three independent signals
agreed: claims made in the sweep's first 90 seconds were stale at 10.6% against 5.2% for later ones;
in the sandbox, columns the sweep had loaded changed at 33.6% against 0.019% elsewhere; and 48 of
162 disputed columns had had their cached section rewritten after the claim, against 2.2% of
agreeing claims.

**Safer action:** separate taking the work from claiming it. Wait for the write that follows, then
read the state back and claim that. Keep a fallback for the tail - a session ending before the next
save must still claim something, or a whole save interval's proven work is re-examined next start -
and refuse to claim while any related work is still queued.

**Found:** 2026-09-20, Session 105; fixed in 0.4.119.

### G241 - An arm that starts when a job finishes has no voice if the log speaks only while jobs run

**Trigger:** background work that begins at the completion of a startup job, in a system whose
status line is gated on "something is still running".

**Trap:** `LodServerCaptureSystem` printed its status only while `HasActiveCacheWork()` was true,
and that returns false once the sweep is `Done` - which is exactly when the background audit and the
dormant-terrain snow refresh start. Both ran for nine minutes on the owner's world on 2026-09-20 and
the log recorded nothing about either, so the question "what does the audit actually catch on his
setup?" stayed unanswerable after the feature had already run. Reading the cache afterwards showed
336 claims written in those quiet minutes but could not attribute them between audit recaptures and
the capture queue draining.

**Safer action:** print on evidence of work done rather than on a job being incomplete, and give the
arm a signature that changes when it acts so an idle world still stays quiet. This is G237's shape
repeating: an arm with no voice cannot be checked, whether it is dead or merely unobserved.

**Found:** 2026-09-20, Session 105; fixed in 0.4.119.

### G242 - Section.ModifiedMs is uptime; ColumnFingerprint.ModifiedMs is wall clock

**Trigger:** correlating cache rows with each other, with log timestamps, or with a session's
timeline during offline analysis.

**Trap:** `LodStore.ExecuteUpsert` stamps `Section.ModifiedMs` with `Environment.TickCount64`, which
counts milliseconds since the machine booted, while `SaveColumnFingerprint` stamps
`ColumnFingerprint.ModifiedMs` with `DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()`. Subtracting
one from the other yields about -1.79 billion seconds, and rows written before the last reboot carry
a *larger* value than rows written after it, so "newest" sorts backwards across a reboot.

**Safer action:** convert through the machine's boot time and restrict any such comparison to a
single boot, or the conclusion is an artefact. Worth remembering before reading a section's
timestamp as evidence of when a capture happened.

**Found:** 2026-09-20, Session 105, testing whether disputed claims had already been recaptured.

### G243 - Background terrain maintenance invalidates the claims that let it be skipped

**Trigger:** a feature that loads dormant terrain in the background, in a system that also records
claims about what the savegame held.

**Trap:** the dormant-terrain snow refresh issues about one priority load a second and the audit
reloads whatever it disputes. Each of those wakes a dormant column, which the engine updates on the
way in and writes at the next save - which disputes that column's claim. The mod therefore generates
a floor of claim staleness proportional to how much dormant terrain it touches itself. On the
owner's 0.4.119 session, 23 of 8,190 far claims went stale this way while he stood still, and the
snow refresh still had 12,104 columns queued.

**Safer action:** read a residual staleness rate as the cost of the maintenance rather than as a
defect in the claim path, and account for the maintenance backlog when interpreting any measurement
taken while it is draining. Expect it to converge one audit pass later, not immediately.

**Found:** 2026-09-20, Session 105.

### G244 - Smoothing translucent cards does not remove the lines where they overlap

**Trigger:** improving a fog bank made from several translucent ribbons or sheets by rounding its
outside path, increasing layer count, blurring the colour or adding more noise.

**Trap:** the outline gets better while the representation still exposes itself. Wherever two
cards cross, or a ray intersects a different number of vertical and horizontal layers, source-over
alpha accumulates by a different amount. At distance those changes become hard gradation lines,
even when every individual surface has a smooth profile and transparent perimeter. Version 0.4.120
proved the distinction: its traced, simplified and rounded path removed much of the sawtooth, while
the owner's screenshots still showed the internal card topology plainly.

**Safer action:** if the requirement is a continuous medium, integrate density once through a
continuous field. Do not try to disguise a set of surfaces as volume. A compact 2D signed-distance
and height field plus a depth-aware screen-space raymarch removes the intersections without paying
for a mostly empty 3D texture. Preserve the original ownership boundary as input; replacing the
render representation does not authorize changing terrain ownership.

**Found:** 2026-09-20, Session 106 (human-observed in 0.4.120; replaced and human-positive for fog
quality in 0.4.121).

### G245 - Organic noise must not own the opacity at a seam the fog is required to hide

**Trigger:** using the same low-density noise pockets across the whole fog bank, including the
exact terrain handoff, and expecting density/coverage sliders to make the seam reliable.

**Trap:** an attractive open pocket can become a direct view of the artifact the fog exists to
conceal. Primary depth ends the ray at opaque terrain, so a grazing seam pixel may have only the
LOD-side half of the bank in which to accumulate extinction. Globally increasing density or the
noise floor thickens the whole scene before it guarantees that short path. The owner found the
0.4.121 medium much better visually but could still read the bright stepped handoff, and no
available dial changed it enough.

**Safer action:** separate the functional core from the artistic variation without adding another
surface. Put a broad, smooth density floor at the unwobbled signed-distance origin, fade it with the
same open-end field, and normalize its density by side width and the integrator's per-block
extinction so its one-sided optical depth is stable when Fog spread changes. Let noise and wobble
shape the outer bank. Keep the master density able to disable the effect deliberately.

**Found:** 2026-09-21, Session 106 (human-observed in 0.4.121; harness-fixed in 0.4.122, awaiting
visual acceptance).

**Refined by G246, 2026-09-21, Session 107.** The requirement stands - noise must not open the
seam - but 0.4.122's answer was wrong in scale and shape. A seal many times denser than the bank
becomes a painted wall. The seal is now sized like the bank, normalized through the vertical
column, and fills holes only over a measured core.

### G246 - A seam seal many times denser than its fog paints a flat wall

**Trigger:** closing a fog's coverage gap by adding a smooth, noise-free term normalized for one
path length (0.4.122: a sideways half-crossing of the LOD side), with the fog's colour left as the
engine's horizon fog colour.

**Trap:** the camera usually looks down through the column, which is several times longer than
the path the term was sized for. At the owner's dials the seal was 0.376 per block, 10-30 times the
bank, and the column over it reached optical depth 9-20. A medium that far past opaque shows none
of its inner texture, so what remains is its colour: flat, unlit, and brighter than snow in the same
scene. Its opacity also collapsed from solid to clear in 6-8 blocks, a crisp outline at seam
distance. The owner called it too bright, too dense and very unnatural. The same seal still leaked
at staircase corners past its 27-block reach.

**Safer action:** design by how see-through the fog column is. Make it just opaque (optical depth
about 3-3.5) over a band measured from the real staircase, at the same scale as the bank so the
seal only fills holes, and fade it exponentially rather than with a flat-topped profile. Shape the
edges by coverage erosion, not by dimming. Light the medium from the sun and cap it below the
horizon colour. Render the result with `scripts/fog-mockup` before building.

**Found:** 2026-09-21, Session 107 (0.4.122 human-observed in `2026-09-21_09-44-39.png` and
reproduced offline; replaced in 0.4.123, whose shape the owner called fantastic).

**Refined by G251, 2026-09-21, Session 108.** What made 0.4.122's seal a wall was its dense part
filling the bank's full height and ending in a clean edge. 0.4.125's seam strip is again many times
denser than the bank, but only a few blocks deep, with a lobed, frayed edge and billow shading; the
owner said everything looked good. How it reads from above is not separately reported.

### G247 - The vertical column is not the shortest path to the edge of a sealed band

**Trigger:** proving a fog hides a ground line by integrating the vertical column above it, and
concluding that every other view must cross more fog.

**Trap:** that holds only in the middle of the band. A slanted ray reaching a point near the band's
edge enters from outside and crosses mostly the thinner shoulder; only its last few blocks lie
over the band. With a 6-block margin past the measured staircase and a seal fading over 0.12 of the
spread, the mock-up's worst pixels leaked 13-17% from above, at a distance and at ground level while
the average stayed near 1%.

**Safer action:** give the band a margin past what it must hide (10 blocks) and let the seal fade
gently (0.3 of the spread), then measure every angle - above, distant, ground level, from the far
side, along the band and straight down - and read the worst pixel, not only the average.

**Found:** 2026-09-21, Session 107 (offline mock-up of the shipping shader; fixed before 0.4.123
shipped).

### G248 - A fog outline derived from the frustum's tiles moves with the camera

**Trigger:** building a seam-derived field from the tiles that passed this frame's frustum test,
because that list already exists for drawing, and fitting its centreline with a whole-path
simplification.

**Trap:** turning changes which tiles are in the list, so the traced seam is cut in different
places and grows open ends at the frustum's edge. The Douglas-Peucker fit depends on the whole
path's end points, so every re-cut re-fits the curve everywhere along it, and the ribbon visibly
deforms as the camera turns. The owner reported exactly that in 0.4.123. The same globality meant
tiles entering at the far edge of the reach while travelling could shift the curve near the player
by up to the simplification tolerance. It is settled decision 45's lesson, ownership may not depend
on the view, returning for a value derived from ownership.

**Safer action:** build the outline from every tile within reach whatever the camera faces, caching
each tile's coverage and refreshing off-screen tiles a few per frame. Make every point of the
centreline a function of the staircase near it (a fixed-window moving average), and fix the field's
resolution from the reach rather than the momentary window. A check extends the frontier far away
and asserts the field near the start does not move.

**Found:** 2026-09-21, Session 107 (human-observed in 0.4.123; source-traced; fixed in 0.4.124, not
yet confirmed in play).

### G249 - A fixed step budget runs out before a skimming ray reaches the far fog

**Trigger:** raymarching a fog bank with a fixed number of short steps, and testing it only from
viewpoints whose rays cross the bank.

**Trap:** a ray running along the seam stays inside the bank's bounds for thousands of blocks. 192
steps of about 4 blocks cover about 800 of them, so fog beyond that is never integrated and the far
seam shows at the horizon; the mock-up found a pixel 2,835 blocks away showing 50%. 0.4.122's 160 ×
3.6-block budget was shorter still. Lengthening steps naively then undercounts fog that thickens
along the step, as it does toward the ground, because each step was sampled at its start: straight
down rose from 9% to 12% show-through.

**Safer action:** let steps through thin fog grow with distance (up to 2% of it), where detail is
smaller than a pixel anyway, while dense fog keeps short optically-thin steps, and sample each step
at its middle. Straight down then fell to 6.5%, and the along-the-seam view to 1%.

**Found:** 2026-09-21, Session 107 (offline mock-up; fixed in 0.4.124).

### G250 - The engine's uniform collector does not know `sampler3D`

**Trigger:** adding a 3D texture to a mod shader and binding it through the engine's
`IShaderProgram.Uniform` or `BindTexture2D` helpers.

**Trap:** `ShaderProgram.collectUniformNames` (VintagestoryLib 1.22.7) finds uniforms with a regex
listing `float`, `int`, the `ivec`/`vec` types, `sampler2DShadow`, `sampler2D`, `samplerCube`,
`mat3`, `mat4x3` and `mat4`. A `sampler3D` is not collected, so it has no entry in the location
dictionary and an engine `Uniform` call on its name throws (G174's mechanism). Its sampler also
stays on unit 0 unless set, where it collides with the first `sampler2D` of a different type.

**Safer action:** resolve the location with `GL.GetUniformLocation(program.ProgramId, name)`, cache
it per `ProgramId` (a shader reload replaces the program), set it with `GL.Uniform1` while the
program is in use, and save and restore that unit's `TextureBinding3D` around the draw. Treat a
missing location as a failure, not a silent skip.

**Found:** 2026-09-21, Session 107 (source-traced from the decompiled engine before 0.4.123; the raw
binding ran without a logged fog failure in the owner's 0.4.124 session).

### G251 - A bank normalized by its vertical column is a wall from the side

**Trigger:** sizing a wide, low fog bank so that its vertical column over the seam is just opaque,
and then tuning its density dial while looking at it from the ground.

**Trap:** a level view crosses the bank's whole width, about eight columns' worth for 0.4.124's
shape. On the owner's 60/60 dials the offline mock-up showed 1.7% of the terrain behind the fog from
ground level while the view from above was fine. The owner reported the same thing in play: the
wall was too dense to see Farseer through, but had to stay dense to hide the seam, because the
dense seal filled the bank's full height. Lowering the dial far enough to see through would have
used the bottom tenth of a slider that moves in 5% steps, and would have opened the seam.

**Safer action:** give the seam its own shallow layer that alone hides it, and quote the scenery
fog along a level crossing (0.4.125: optical depth 1.0 across twice the core plus both shoulders).
Its density per block then does not depend on its height, so a taller bank is deeper from above,
not from the side. Measure both the seam and the terrain beyond the fog in `scripts/fog-mockup`.

**Found:** 2026-09-21, Session 108 (owner-observed in 0.4.124; measured offline; replaced in
0.4.125, which he said looked good).

### G252 - A thin dense layer is stepped over by a march tuned for thick fog

**Trigger:** raymarching a layer only a few blocks deep with steps sized from the previous
sample's extinction, as the seam fog's march does.

**Trap:** a ray dropping onto the layer from thin fog above arrives with a long step. The step
whose middle lies above the layer counts none of it and the next one starts below the ground, so
the layer is skipped outright. Straight down, the worst seam pixel in the mock-up showed 18%.

**Safer action:** over the layer's sideways reach, cap each step's descent so it can reach at most
just inside the layer's highest possible top, then a fraction of its depth at a time (0.4.125: a
third). The worst pixel fell to 6%. Grazing rays are unaffected, because their descent is small.

**Found:** 2026-09-21, Session 108 (offline mock-up of the shipping shader; fixed before 0.4.125
shipped).

### G253 - A shallow layer on a coarse sampled height is buried or floats on slopes

**Trigger:** placing a fog layer a few blocks deep on the seam field's ground height, which is the
Farseer height at the nearest point of the smoothed centreline.

**Trap:** the staircase strays tens of blocks from the centreline, and on a slope the real ground
there is several blocks above or below the sampled height. The layer is buried on the uphill side
and floats on the downhill side. On a 10-block ramp across the seam the mock-up showed up to 91% of
the seam at the worst pixel. A 24-32-block bank never showed this because its depth absorbed the
error.

**Safer action:** rest the layer on the surface the ray lands on while the sample is near the
landing point (0.4.125: within 24 blocks, blending back by 64), clamped to 16 blocks of the sampled
height so a cliff top or a sky ray cannot drag it away. The worst pixel on the ramp fell to 6%.

**Found:** 2026-09-21, Session 108 (offline mock-up with `--ramp=10`; fixed before 0.4.125 shipped;
not yet observed on real slopes).

### G254 - Replacing a published field removes its fog in one frame

**Trigger:** publishing a rebuilt seam-fog field by swapping its texture whenever the seam mask's
signature changes.

**Trap:** nothing of the old field survives the swap, so the fog over a stretch the seam has just
left vanishes in the frame the new field uploads. The owner saw it while exploring in 0.4.124. While
exploring, the signature changes often, so a new field can arrive before a fade has finished. A
two-texture crossfade would then have to cut the older fade short; that failure is reasoned from
the rebuild trigger, not observed.

**Safer action:** have the worker carry the shown field, and whatever an earlier residual still
holds, onto the new field's lattice as a residual whose weight wears down with time since the build
began. Use weight zero wherever the new field is unchanged, so the second evaluation runs only
where the seam moved. Show the thicker of old and new. New fog appears at once, so the moved seam is
never exposed.

**Found:** 2026-09-21, Session 108 (owner-observed in 0.4.124; fixed in 0.4.125, which he said
looked good).

### G255 - SQLite reads a column added after a blob from the row, unless an index leads with the equality

**Trigger:** adding a column to the `Section` table with `ALTER TABLE ... ADD COLUMN` and querying it
with an equality on another column, as section sync asks "level-0 rows with a version above N".

**Trap:** an added column is stored after `Data`, the section blob. The first index tried was
`(Version, Detail, SX, SZ)`. Without statistics, SQLite's planner preferred the existing
`SectionKeys (Detail, ...)` for the equality on `Detail` and sorted in a temporary B-tree, measured
with `EXPLAIN QUERY PLAN` on a copy of the owner's 1.85 GB server cache. Every broadcast would then
visit all 22,801 level-0 rows and read each one's version from the row itself. On the copy that took
50 ms, because no row had yet been rewritten: a row written before the column existed has no such
column, and its header says so. A row written since stores the version past the blob, which means
reading through the blob's overflow pages. That cost is reasoned from SQLite's record format, not
measured. It would have grown toward a read of most of the file every 30 seconds as the cache was
rewritten.

**Safer action:** lead the index with the equality column and follow it with the range column
(`SectionVersions (Detail, Version, SX, SZ)`), name it with `INDEXED BY` in the query, read maxima
through it too, and check `EXPLAIN QUERY PLAN` on a copy of a real cache. The plan became a
covering-index search: a full re-check list took 9.5 ms and a live broadcast 0.02 ms. Building the
index took 62 ms, because an old row's missing column is read from its header, not its blob.

**Found:** 2026-09-22, Session 109 (measured on a copy of the owner's cache before 0.4.126 was
built; the shipped index is the corrected one).

### G256 - A fetch slot released only at durability throttles catch-up to the checkpoint

**Trigger:** capping how many owed sections are being fetched at once, and releasing a slot when the
merged copy is saved, as the section-sync tracker did in 0.4.126.

**Trap:** client saves are coarse checkpoints, every 30 seconds (settled decision 20), so a merged
section held its slot for up to 30 seconds after its fetch had ended. Each checkpoint could then move
at most one cap's worth (32). The first dedicated sandbox run measured catch-up at about one section
a second, against the server's eight. Offline checks could not see it: they call the durability
report directly.

**Safer action:** report "merged" and "durable" as two events. A merge frees the slot at once and
parks the section as awaiting its save, never to be fetched again while it waits. Only the durable
report settles the debt (G16), and a newer announcement releases a parked section to be fetched
again. In 0.4.127 the same run caught up 18 owed sections within 30 seconds of joining, and a full
re-check of 59 in 31 seconds.

**Found:** 2026-09-22, Session 109 (sandbox integration run of 0.4.126; fixed in 0.4.127 and
re-measured in the same sandbox).

### G257 - An answer collected only inside one consumer's step is lost while that step is idle

**Trigger:** sharing a background reader between two consumers, as the savegame read path serves
both the audit and the claim re-reads taken after a world save.

**Trap:** the read path's answers were collected only inside the audit step, and the audit runs only
once the sweep's load pass is done and only while it is enabled. Re-reads requested after an autosave
during the load pass were answered and never collected; three one-minute timeouts later claim refresh
turned itself off for the session. The owner's 2026-09-21 log shows it to the second (save 18:42:51,
give-up 18:45:58), and the sandbox reproduced it on 0.4.127 at 295 s. Sharing the audit's capped
queue could also drop them outright.

**Safer action:** collect a shared reader's answers every tick in every phase, route them by the
request they answer, and give the time-critical requests their own queue. Treat a timeout as the
backstop it is, and detect a stopped reader directly.

**Found:** 2026-09-26, Session 110 (fixed in 0.4.128; sandbox and owner play verified).

### G258 - `array[Lookup(key)] += value` writes into the old array when the lookup grows it

**Trigger:** accumulating into an array indexed by a lookup that assigns new slots and grows the
array, as the hitch recorder tallies frame-profiler step names.

**Trap:** C# evaluates the array reference before the index expression. When `Lookup` meets the
first name past the capacity and replaces the field with a larger array, the write lands in the old
one, past its end. The owner's game crashed twice in 0.4.128 on opening the world-edit menu, whose
own steps took the frame past 128 names.

**Safer action:** look the slot up into a local first, then index. Test with more distinct keys than
the initial capacity, arriving a few at a time.

**Found:** 2026-09-28, Session 110 (fixed in 0.4.129; `HitchRecorderChecks.SurvivesManyStepNames`).

### G259 - A diagnostic inside the render loop can take the game down

**Trigger:** adding measurement code to a render callback, a tick listener or any engine event.

**Trap:** an exception escaping a render callback is a critical error for the whole client. The
0.4.128 hitch recorder did exactly that, for a measurement the player never asked for.

**Safer action:** wrap diagnostic callbacks so any exception logs once, restores whatever engine
state they changed and switches the diagnostic off for the session. Report formatting reached from
other paths (leaving the world, a chat command) needs the same guard.

**Found:** 2026-09-28, Session 110.

### G260 - The runtime's allocation-tick type name leaves out a nested type's declaring type

**Trigger:** attributing garbage by type from `GCAllocationTick` events, as the hitch recorder's
allocation sampler does.

**Trap:** a nested type arrives as its own simple name, so a closure is reported as
`<>c__DisplayClass17_0` with no hint of which class or assembly created it. Three engine classes have
a closure of that exact name, and mods can too. The owner's 0.4.130 log attributed 365-470 MB/s on
the game's chunk thread to that name, and the owner of the closure could only be inferred.

**Safer action:** read such a type by thread and by what else runs on that thread, and confirm by
decompiling. Resolving the event's `TypeID` to a `Type` would name it, but only from a live method
table; weigh that risk before doing it inside the game.

**Found:** 2026-09-28, Session 110.

### G261 - With one generation thread on 8+ processors the engine's chunk thread never sleeps while anything is queued

**Trigger:** attributing garbage or CPU on the game's `chunkdbthread`, or changing world generation
or its scheduling.

**Trap:** `ServerSystemSupplyChunks.GetUpdateInterval` returns `additionalWorldGenThreadsCount - 1`
whenever column requests are queued and `Environment.ProcessorCount >= 8`; with the default
`MaxWorldgenThreads: 1` that is -1, and `ServerThread.Update` treats a negative interval as "do not
sleep". Generating new terrain parks neighbour requests at the pass their neighbours needed
(`EnsureMinimumWorldgenPassAt`), so the queue stays non-empty while a player explores and the thread
re-scans it back to back: 75,000-168,000 passes a second in a headless pregen. Every pass calls
`loadOrGenerateChunkColumn_OnChunkThread` per parked request, which builds a closure on entry because
it captures its parameter for the `Done` branch's main-thread task: 713-816 MB/s headless and 285-677
MB/s in the owner's play, 60-84% of all allocation. Over old terrain nothing parks and the thread
sleeps. A second generation thread makes the interval 0 and stops the spin, but changes the
generated terrain (Session 91).

**Safer action:** judge the chunk thread by passes that found work, not by CPU or allocation. The
mod's `ChunkThreadRest` (0.4.132, `/dlchunkrest`) sleeps it for `ServerThread.SleepMs` after an idle
pass where the interval is negative, and counts idle passes either way.

**Found:** 2026-09-28, Session 111.

### G262 - Patch a method that cannot be inlined, not a tiny virtual getter

**Trigger:** changing an engine loop's cadence with Harmony, as the chunk thread rest does.

**Trap:** the obvious hook, a postfix on the few-line virtual `GetUpdateInterval`, is exactly what
tiered compilation with guarded devirtualization may inline into `ServerThread.Update` before the
mod patches it, after which the patch never runs from that call site. The same getter is also read
by the server main thread for its own tick decisions.

**Safer action:** hook a method the JIT will not inline - a loop with a `try/finally`, such as
`tryLoadOrGenerateChunkColumnsInQueue` - that runs only on the thread whose behaviour should
change, and call the getter from there instead of patching it.

**Found:** 2026-09-28, Session 111.

### G263 - Removing garbage that dies at once does not change the felt stutter

**Trigger:** chasing frame-time lows by reducing allocation.

**Trap:** 0.4.132 removed most of the game's allocation while exploring (the chunk thread's
closures) and the owner felt no difference. Throwaway objects only make small collections more
frequent; the freezes a player feels are the mid-sized (gen1) collections, which objects that live
briefly (meshes waiting to upload) cause by surviving the small ones. With 3-5 of those a second,
10-20 ms each, the 1% low stays where it is until they fall below about 1% of frames (roughly 150 a
minute), whatever the total.

**Safer action:** judge a change by the frames held 10 ms or more and the longest freeze (the
recorder's collections line since 0.4.134), not by MB/s. Reducing what survives briefly, or a
collector that does each collection faster and less often, is what moves the feel.

**Found:** 2026-09-28, Session 111.

### G264 - `GC.GetTotalAllocatedBytes(false)` under-reads under the Server GC

**Trigger:** measuring allocation per window, as the hitch recorder does.

**Trap:** the approximate count advances only when an allocating thread takes a new allocation
region. Under the Server GC's large regions it lagged the owner's 0.4.133 windows by up to 85%: 47-62
MB/s reported where the per-thread samples added up to about 340.

**Safer action:** use `GC.GetTotalAllocatedBytes(precise: true)` for windowed totals; it is cheap at
a window boundary.

**Found:** 2026-09-28, Session 111 (fixed in 0.4.134).

### G265 - A bigger gen0 budget lengthens every pause, and it caps at 128 MB

**Trigger:** tuning the .NET collector for the game's stutter.

**Trap:** `DOTNET_GCgen0size` is honoured on .NET 10 but capped at 128 MB (`GCGen0MaxBudget`; 256 MB
requested gives 128). In a probe shaped like the game's heap, 128 MB cut collections 2.6x but raised
the median pause from 27 to 64 ms. The Server GC with every heap fixed
(`DOTNET_GCDynamicAdaptationMode=0`) collected only 10 times but paused up to 246 ms. Frequency and
duration trade against each other.

**Safer action:** judge collector settings in the game by the recorder's longest freeze and held
frames. The adaptive Server GC (`System.GC.Server` alone) is the setting the owner accepted.

**Found:** 2026-09-28, Session 111.

### G266 - The game's "Optimize RAM" setting does not touch the collector

**Trigger:** looking for an existing game setting behind collection pauses.

**Trap:** nothing in 1.22.7 sets the collector's mode or budget. `optimizeRamMode` sets how long an
untouched client chunk stays unpacked (80 s off, 8 s Optimize, 4 s Aggressive) and the chunk data
pool size, and forces LOH-compacting full collections in the main menu above 300 MB. Aggressive also
forces one in game up to every ten minutes (every 30 s unfocused), halves particle pools and unloads
sounds and shapes. Packing and unpacking chunks adds work and garbage rather than removing it.

**Safer action:** treat it as a memory setting. With RAM to spare it can be off, as its own tooltip
says; a deliberate freeze every ten minutes points at Aggressive.

**Found:** 2026-09-28, Session 111.

### G267 - The Server GC's first minute after joining has long collections

**Trigger:** judging the all-cores collector, or a hitch report, by a session's first minute.

**Trap:** in both owner sessions with the Server GC, the minute the world loaded had several
collections of 56-139 ms, while every later minute's longest was 22-23 ms.

**Safer action:** read the minutes after the first; treat the first minute's freezes as an open
cost of the setting, not as its steady state.

**Found:** 2026-09-29, Session 111.

### G268 - An A/B whose off side uninstalls the instrumented code has no numbers for that side

**Trigger:** comparing a patched behaviour on and off in the worldgen gate or any harness.

**Trap:** the first "off" run pinned `RestIdleChunkThread = false`, which leaves the patch
uninstalled, so it reported no idle passes or allocation for vanilla at all.

**Safer action:** keep the instrumentation installed and switch only the behaviour
(`-ChunkThreadRest Off` sends `/dlchunkrest off`); keep a separate uninstalled run (`Absent`) to show
that the instrumentation itself costs nothing.

**Found:** 2026-09-28, Session 111.

### G269 - A parent standing in for one missing child covered its whole footprint

**Trigger:** changing how a coarse section is drawn in place of finer terrain that is not ready
(settled decision 6), or reading a report of coarse terrain briefly drawn over the game's own ground.

**Trap:** until 0.4.135 `CollectDrawNodes` drew the parent's whole footprint whenever any visible
child lacked a mesh. A level-4 section is 1,024 blocks across and a level-5 one 2,048, so one missing
child at the edge of loaded ground put 16- or 32-block columns over all the ground around the player,
including where the other children were ready and the game was drawing. Brand-new ground makes this
routine, because every ancestor of a new key is a placeholder until mip propagation reaches it
(G271). Where those columns stood above the real ground over cells not yet confirmed (G270), they
showed as floating slabs.

**Safer action:** stand in only for the quarters whose children are waiting and descend into the
rest. A quarter is one child's footprint; packed clusters tile a section 4x4 and quads are split at
cluster edges, so a quarter is exactly 2x2 clusters, and per-section passes take a quarter mask whose
zero means the whole section. Split only on a path that can honour a quarter: where the whole
section still draws, splitting puts coarse ground over the fine ground the ready quarters draw.

**Found:** 2026-09-29, Session 112 (source-traced from the owner's screenshot; changed in 0.4.135,
harness-tested, not yet seen in play).

### G270 - The engine announces a chunk before it tessellates it

**Trigger:** confirming vanilla ownership from `ChunkDirty` or any event raised when a chunk is
installed, or judging how long a fresh chunk is drawn by both renderers.

**Trap:** `ClientWorldMap` raises the event after installing the chunk and before tessellation, so
the first ownership probe finds no geometry in the pool (G40's geometry gate) and the cell stays
pending. Nothing came back to it before the interior sweep, 32 cells a frame over a 21x14x21 window:
up to about 0.6 s at 340 FPS and 2 s at 100 FPS by arithmetic, while the game and the cache both drew
the chunk. The TODO carried this as an accepted "brief fight"; it became jarring under a coarse
stand-in (G269).

**Safer action:** keep announced cells on a watch list and probe them at the front of each frame
until the mesh is up (0.4.135: up to 64 a frame, for up to 10 s). End the watch when the probe hands
the cell over, when the range rule refuses it, or when the engine says no mesh is coming:
`ClientChunk.enquedForRedraw` and `queuedForUpload` both false with `quantityDrawn` above zero means
it was tessellated to nothing. `queuedForUpload` stays true from tessellation until
`ChunkTesselatorManager.OnBeforeFrame` (Before, 0.99) moves the mesh into the pool. Change when a
probe runs, never what it decides.

**Found:** 2026-09-29, Session 112 (source-traced against the decompiled 1.22.7 engine; the delay is
arithmetic, and the temporary 0.4.135 recorder measures it).

### G271 - A quadtree placeholder has no stored row

**Trigger:** loading, making resident or asking a store for a key found in `LodWorld.HasDataSet`.

**Trap:** `RegisterInTree` adds every ancestor of a registered key to `HasDataSet` so the walk can
descend to it; only `AvailableDataSet` holds keys some store actually has. Treating a placeholder as
stored cost a synchronous store miss on the game tick in `GetOrCreateSection` and a background read
that came back empty in `EnsureResident`, once per level, in front of the first mesh for new ground.

**Safer action:** test `AvailableDataSet` before touching a store. A key that is neither resident nor
available has nothing to load.

**Found:** 2026-09-29, Session 112 (source-traced; changed in 0.4.135, harness-tested).

### G272 - A coarse top over the game's ground is an unconfirmed cell, except at L6 and on chunk-edge walls

**Trigger:** diagnosing cached terrain seen over vanilla terrain, or proposing to hide cached
geometry that stands above the real ground.

**Trap:** blaming coarse terrain for overshooting the real ground. Measured read-only on the owner's
cache over 28,573 fully captured chunk columns: L1-L5 tops never rise into a 32-block chunk that is
empty in the real world, because a mip takes its tallest child (decoded L1 was higher than all four
children in 0 of 1,086,464 columns) and a column of 32 blocks or less lies inside one chunk column.
L6's 64-block columns span four chunk columns and do rise into one in 1.0% (at most 33 blocks).
Chunk-edge walls are the other exception: the part of a wall above the neighbouring chunk column's
highest non-empty chunk stands in that neighbour's air cell, which never hides anything (G40, G136).
That happens on 0.3% (L0) to 1.0% (L5) of chunk faces, worst 50 blocks at L5.

**Safer action:** read a coarse top over vanilla ground at L1-L5 as a cell not yet confirmed and look
at timing first (G270). Treat chunk-edge walls and L6 tops as the air rule's route. Hiding them means
letting air above owned ground own its cell, a terrain-ownership change that needs the owner's
authorization and a terrain-first hole test (settled decision 28).

**Found:** 2026-09-29, Session 112 (measured on the owner's cache `950c5c5b` with scratch decoders).

### G273 - The engine discards a peek dequeued in the chunk thread's first tick after a pause

**Trigger:** issuing `PeekChunkColumn` (silhouette previews, player pregen, peek diffs) in
singleplayer, or judging the world-generation thread stuck because a peek never answered.

**Trap:** pausing (the Escape menu) makes `ChunkServerThread.TogglePause` take
`PauseAllWorldgenThreads`. On resume `ServerThread.Process` runs `Update()` BEFORE
`UpdatePausedStatus(false)` releases that hold, so a peek dequeued in that first tick fails the
pause's CompareExchange and is dropped with no callback (decompiled 1.22.7). A
`loadChunkAreaBlocking` earlier in the same tick resets the counter, so it happens only sometimes.
Silence from one peek therefore does not mean the thread is stuck: suspends keep succeeding and the
chunk thread keeps making passes.

**Safer action:** keep a request's identity so a late answer to the first copy lands harmlessly.
Since 0.5.4-dev.32 a drop is proven by order: a younger preview coming back means every older one
still in flight was dropped (G443), and those are retried at once. Pass counts are log-only: until
dev.31, silence while passes advanced was called lost, which could throw away a valid peek still
queued behind other producers (Session 147).

**Found:** 2026-10-07, Session 113 (owner's log; timing-consistent, the mechanism source-traced).

### G274 - Building mod shaders at mod start fails to link, and the engine prints it twice

**Trigger:** registering or compiling a shader program from a ModSystem start or a renderer
constructor, or reading "Link error ... Missing entry point" in a client log.

**Trap:** `RegisterFileShaderProgram` reads the program's files at once and splices `#include`s
against `ShaderRegistry`'s include table, which only a full shader load refills. Mod start runs
inside `StartModsFully`, before `HandleServerReady`'s `ReloadShaders` ("Reloaded shaders now with mod
assets"), so a mod-only include is "not found", the stage is empty and linking fails. The engine then
prints every startup warning and error again under "(x_x) Captured N issues during startup", which
reads as a second failure at world join. Every session from at least 0.4.134 to 0.4.139 logged twelve
such lines while the shaders worked from the reload a second later.

**Safer action:** build mod shaders from the `ReloadShader` event, not at start; keep a first-frame
fallback for a session the reload never reached. Do not excuse a "provisional" first attempt: once no
attempt is doomed, every failure must report at full volume. The engine skips reloads only while a
graphics preset is being applied.

**Found:** 2026-10-13, Session 113 (owner's log; decompiled 1.22.7 `ShaderRegistry`,
`ClientSystemStartup.HandleServerReady`).

### G275 - Ordinary cube blocks carry an "all" texture that is the missing-texture image

**Trigger:** choosing a block's texture by face name (`up`, `east`, `sides`, `all` ...), or seeing the
game's grey "?" on distant terrain the game itself draws correctly.

**Trap:** vanilla cube blocks - rock, ores, crackedrock, soil, water - hold `Textures["all"]` =
`game:unknown` at atlas slot 0 beside their real per-face textures; the engine never draws it. A
name-based picker that reaches "all" draws the "?". The walls' skip-the-top rule, added because a
redwood quarter-trunk's block file names the cut end for a face its shape covers with bark, skips
every face of a block whose faces share one texture and so lands on "all". It drew "?" walls on near
rock and soil for a long time before it was found. A missing image file, an unbaked name and an empty
table rectangle were each ruled out first: the image is a real texture at a real slot.

**Safer action:** refuse a face texture whose CONTENT is the "?" image (the unknown slot, or an exact
match of its average colour) and fall back to the next name or the top. Keep accepting it on the
block-colour path, where a block the game itself draws as the "?" box should look the same at
distance.

**Found:** 2026-10-13, Session 113 (owner's screenshot; the 0.4.141 log named the blocks).

### G276 - A forked mod must rename its assembly with its mod id

**Trigger:** renaming or forking a code mod, or a player installing a fork beside its original.

**Trap:** the engine loads a mod's DLL with `LoadFrom`. Two mods whose assemblies share a simple name
(both `VintageHorizons.dll`) can resolve to one loaded assembly, so the second mod may run the first
one's code, or fail in ways that name neither. Renaming only the mod id leaves that, and the network
channel, Harmony ids and chat commands collide as well.

**Safer action:** rename the assembly (`DodensLandscapes.dll`), channel, Harmony ids, asset domain and
command prefix together with the mod id. Keep the names inside stored formats (the cache's DB type
code, height-sample headers, the start-up file marker) so existing files still open.

**Reversal (Session 116, 0.4.160): never move data under the old id.** 0.4.138-0.4.159 moved
`ModData/vintagehorizons` and its settings files once, never over newer files and not while the old mod
was enabled. But the old id is the original mod's own, so for anyone but the fork's own tester the
"legacy data" is the original Vintage Horizons' - installed and switched off, or left behind - and a
moved cache whose format label differs is then emptied by the format purge. A fork whose only earlier
user has already migrated must not touch the old folder at all; `ModIdentityChecks` now fails if any
source spells out the old id outside `ModIdentity` and the login notice's list.

**Found:** 2026-10-07, Session 113 (decompiled 1.22.7 `ModContainer`); move reversed 2026-10-19,
Session 116.

### G277 - The engine's block colour is the "up" texture, so a log's colour is its cut end

**Trigger:** colouring any face of a distant block from the block's single palette colour, or
diagnosing a distant surface whose hue matches vanilla's but whose brightness does not.

**Trap:** `Block.LoadTextureSubIdForBlockColor` takes `textureCodeForBlockColor`, else the "up"
texture, else the first. A standing log's "up" is its cut end: for a redwood the rings average
153,85,42 and the bark 75,39,20. Sampling bark's pattern on the walls as variation around that colour
still drew them at the rings' brightness - measured 2.5 times vanilla's. Canopy shade was blamed first
and was wrong: redwoods look like that with no leaves above.

**Safer action:** give each wall axis its own colour, the wall texture's own mean (block table rows
8-9; `SectionSnapshot.WallColor` for colour quads). Before any lighting theory, compare the measured
hue and ratio with the mean of every texture the block names.

**Found:** 2026-10-13, Session 114 (owner's screenshot; fixed in 0.4.143).

### G278 - A world's saved server ambient can make the game's fog colour black

**Trigger:** the seam fog, or anything lit from `capi.Ambient.BlendedFogColor`, looks black or dark.

**Trap:** the game blends its fog colour from ambient modifiers; "serverambient" is the world's saved
`/setambient`, sent at join and stored in the savegame. The bench sandbox world held fog colour 0,0,0
at weight 1, so the fog drew black with or without Farseer while the A/B and split-screen tests pointed
everywhere else first. Vanilla's own fog is too thin to show it. A fresh world saves it at weight 0.

**Safer action:** read `.dlfog stats`: it prints the game's fog colour and every ambient source with
its weight. In a test world, `/setambient {}` clears it. The owner's rule is that the fog uses the
natural fog colour only, with no fallback for other colours.

**Found:** 2026-10-16, Session 114 (sandbox screen check).

### G279 - A horizontal tab strip's highlight is a position; its click handler gets the tab's id

**Trigger:** hiding a tab from `AddHorizontalTabs`, or adding one in the middle.

**Trap:** `GuiElementHorizontalTabs` calls the handler with `tabs[i].DataInt`, but `activeElement` is
an index into the array. With every tab shown they coincide, so code that writes the tab id into
`activeElement` works until a tab is hidden, then highlights the wrong one.

**Safer action:** keep ids and positions apart: `activeElement = Array.IndexOf(VisibleTabs(...), id)`.

**Found:** 2026-10-13, Session 114 (decompiled 1.22.7; the Advanced switch hides Anti-Aliasing).

### G280 - The bench harness and a settings screenshot

**Trigger:** photographing a dialog, a window size or a Farseer scene with `scripts/bench-windows.ps1`.

**Trap:** the bench mod closes every non-HUD dialog each frame to dismiss the unattended pause menu,
so a window opened by a route command never reached a screenshot (since 0.4.147 it spares this mod's
own). The sandbox `clientsettings.json` has `gameWindowMode` 1, fullscreen, so `screenWidth/Height`
are ignored and shots come out at the monitor's size; windowed needs 0. A dedicated sandbox server
offers Farseer tiles only with `EnableSilhouettes: true` in its server config (`-ServerConfig`).
The 0.4.138 rename had left the bench mod's id and output folder on the old name, so no run could
start until 0.4.147.

**Safer action:** for a UI shot, set `gameWindowMode` 0 and the size in the sandbox settings (back up
and restore), open the window with `.dlconfig <tab>` in a route command, and ask before every launch.

**Found:** 2026-10-16, Session 114.

### G281 - A pattern stretched along its own motion hides that motion; one riding the wind reads as sideways

**Trigger:** animating a noise pattern by scrolling it, as the seam fog's cliff curtain does.

**Trap:** 0.4.149's curtain tendrils were stretched four times along their fall and also took the
bank's wind drift. Sliding a long streak along its own length barely changes it, so the eye saw only
the wind: the owner reported the curtain moving sideways, and the mock-up's motion measure gave 8 px a
second right and 0 down. A pattern that only translates also reads as wallpaper (0.4.155: "the holes
stay the same as it falls").

**Safer action:** keep a falling pattern off the wind, stretch it at most about three times along its
motion, and bend it with an unseen, slower-moving field so its shapes change as they go. Judge it with
the mock-up's motion and tendril morphing measures (`scripts/fog-mockup --cliff`), not by eye on stills.

**Found:** 2026-10-18, Session 115 (0.4.149-0.4.150, 0.4.156).

### G282 - A cross-faded flow map pulses and tears; the nearest edge point fans out below corners

**Trigger:** making noise flow along a path that turns, such as fog spilling over an edge and falling.

**Trap:** two copies of a pattern sliding along a flow and cross-fading every cycle (0.4.150) pulse as
every point restarts at once, and tear in a line where the flow turns within a few blocks. Placing the
pattern by the nearest point on the edge instead (0.4.151) keeps it still under outward motion, but
below a convex corner a whole arc of points shares one nearest point, so the pattern fans out, and in
a thick medium a ray crossing the thickness meets a run of path values, averaged into a smear.

**Safer action:** scroll one pattern without restarting along a path coordinate (`acrossTop`, `path`
in `vhFogSampleNoise`), use the edge-frame place only where the path runs outward (over the band), and
use world position where the medium only falls. Take the outward direction from central differences a
texel either side, so it turns smoothly across the bilinear field.

**Found:** 2026-10-18, Session 115 (0.4.150-0.4.153).

### G283 - A long march stride into a dense medium lands at a jittered depth and draws dashes

**Trigger:** a dense volume inside a ray march whose empty-air strides grow with distance.

**Trap:** the seam fog crosses empty air in strides of `farStep` (8+ blocks at 400 blocks away). Its
first sample inside the dense cliff curtain then fell anywhere in it, set by the per-pixel jitter, and
the owner saw fine dashes ("striations") on the curtain (0.4.152). Capping strides across the curtain's
whole reach (0.4.153) fixed the look but walked its thin fringe a block at a time and cost more than
Farseer.

**Safer action:** bound a stride by the distance to the box the dense part can fill (sideways, above
and below), stay pixel-deep only near or inside it (`coreGap` in the march), and let thin or half-hidden
medium take longer steps by optical depth.

**Found:** 2026-10-18, Session 115 (0.4.153-0.4.154).

### G284 - The game's fog colour carries the player's own weather and cave darkness

**Trigger:** lighting anything far away from `capi.Ambient.BlendedFogColor`.

**Trap:** `AmbientManager.UpdateAmbient` (decompiled 1.22.7) blends the base fog colour with ordered
modifiers, then multiplies by scene and fog brightness. `weather`, `desertstorm` and
`lightningambient` describe the sky over the player, and `blackfogincaves` pulls the fog to black when
little sunlight reaches the player's block or they are below sea level. Vanilla's fog is thin and near,
so this goes unseen; the seam fog's horizon bank turned grey under a passing storm and near-black under
trees or in caves.

**Safer action:** `LodSteadyFogColour.Blend` repeats the game's blend with those four modifiers at a
share of their weight (30%, owner); `.dlfog stats` lists every source and both colours. Keep the
cached terrain's haze on the game's colour so it matches the vanilla view.

**Found:** 2026-10-18, Session 115 (0.4.152).

### G285 - `.dlfog on` prints its stats at once, with averages from the fog-off period

**Trigger:** asking the owner for the fog's main-thread timings from `.dlfog stats`.

**Trap:** `.dlfog on` and `.dlfog off` print the stats line immediately. The timings are slow
averages, so a line printed the moment the fog is switched on reports the fog-off frames: "no field
published", 0 microseconds. All three readings in his 0.4.156 session were of this kind; nothing was
measured.

**Safer action:** ask for `.dlfog stats` typed separately after the fog has been on for at least half a
minute in the scene being compared, and check that the line says a field is published.

**Found:** 2026-10-18, Session 115.

### G286 - A SQLite query holds its read lock across pauses inside it

**Trigger:** reading a database another process or connection writes - above all the game's savegame -
in a long scan, and pacing it with sleeps.

**Trap:** a statement takes its read lock at its first row and keeps it until it is reset or disposed;
sleeping between rows gives nothing back. The game opens its savegame in WAL mode only with
`CorruptionProtection` on (the default); with it off it sets `journal_mode=Off`, and there a writer needs
every reader gone to commit. The sweep's whole-table scans were one query with sleeps inside, so on such
a server the game's chunk saves waited for the whole scan and failed with "database is locked" after
Microsoft.Data.Sqlite's 30-second default timeout. Under WAL the same scan only stalls checkpoints, which
is why it went unnoticed.

**Safer action:** end each batch by closing the query and resume from the last key seen
(`LodSavegameReader.ReadTable`: `WHERE position > $after ORDER BY position`, position being the row id,
so the file is still read in one sequential pass). `SavegameReaderChecks.TheGameCanSaveBetweenBatches`
shows a write failing during one long query and succeeding between batches.

**Found:** 2026-10-18, Session 116 (decompiled 1.22.7 `SQLiteDBConnection.OpenOrCreate`).

### G287 - The game's coordinate display is measured from spawn

**Trigger:** any command, page or message that takes or prints block coordinates.

**Trap:** `HudElementCoordinates` shows the player's position minus `DefaultSpawnPosition`, so the
numbers a player reads and types are small and often negative, while the map counts from its own corner
(around 512,000 on a default world). The Generate page, `/dlworldgen` and `/dlgen` read typed numbers as
the internal position: a player typing what the screen showed got a run near the map's corner or a
refusal for a negative number, and `/dlworldgen` writes real terrain. Using -1 for "not given" also ruled
out a real coordinate.

**Safer action:** convert through `LodSpawnCoordinates` both ways, tell a missing argument by the
parser's `IsMissing`, and floor when turning a position into a chunk, so a negative position cannot
round into chunk 0 and pass a bounds check.

**Found:** 2026-10-18, Session 116.

### G288 - An answer-every-key protocol is an amplifier unless the server bounds what it accepts

**Trigger:** a request/response message where the server must reply to each key, or any message a
client can repeat.

**Trap:** the assist promises one reply per requested key, because the client holds a key in flight
until its reply. The server kept that promise for any client: past its 256-key queue it refused each
extra key at once, on the owning thread, and it served clients that had not greeted. The game accepts a
1 MB packet from a player (`TcpNetConnection.MaxPacketSize`), room for well over 100,000 keys, so one
message made the server send that many replies. Every hello likewise re-sent the whole manifest and
queued a full scan.

**Safer action:** bound what is accepted at the honest client's limits with headroom and give a request
past them no reply at all (`LodAssistAdmission`: greeted only, 64 keys, 256 queued; `LodHelloGate`:
one hello per connection; the silhouette builder's tile limits), checked on the network thread where the
size alone decides, and logged once per connection.

**Found:** 2026-10-18, Session 116.

### G289 - Filtering what a syncing client is told breaks its caught-up record

**Trigger:** limiting the key manifest, new-key offers or versioned spans to part of the world (the
serve radius, a region, a permission).

**Trap:** section sync (Session 109) keeps one "caught up to version N" record per client. Leave a
change out of a span and the record still moves past it, so the client never refetches that held
section. Leave a key out of the join manifest and `LodAssistSync.ForgetUnlisted` drops it from the owed
list as gone. Both fail quietly: distant terrain stays old until the player visits.

**Safer action:** keep the whole-world list for now (settled decision 62) and, to filter, have the
server remember per player and across sessions the oldest change it held back, start the next join span
from it, and announce held-back keys as the player comes within range; the client must not treat
"unlisted" as "gone" outside its radius.

**Found:** 2026-10-19, Session 116.

### G290 - A rate window restarted by ignored requests ignores a persistent sender for good

**Trigger:** ignoring repeats of a request within a time window.

**Trap:** 0.4.163 ignored an unchanged silhouette request within 5 s of the previous one and updated the
"previous" time on every ignored repeat too, so a client repeating faster than every 5 s was never heard
again.

**Safer action:** measure the window from the last request acted on
(`LodSilhouetteBuilder.IsUnchangedRepeat`), so any sender is heard within one window.

**Found:** 2026-10-19, Session 116 (0.4.164).

### G291 - A compressed blob states its own sizes; cap them before allocating

**Trigger:** decoding data that came from another machine, or from a file another build wrote.

**Trap:** the section reader allocated its run array from the blob's own per-column counts (up to
268 million entries, 2 GB) and read palette names with `BinaryReader.ReadString`, which believes any
length, before a byte of the data existed. A few kilobytes of crafted deflate from a hostile server
could freeze or crash a client.

**Safer action:** check each claim against what a real section can hold before allocating (4,096 runs a
column, 1,024 bytes a block code) and read through `LodBoundedReadStream`, which refuses to unpack past
64 MB; real sections come to a few MB.

**Found:** 2026-10-18, Session 116.

### G292 - The game's line breaker wraps text that its own measure says fits

**Trigger:** shrinking a label's font so it fits its box on one line.

**Trap:** 0.4.168 scaled a title's font down whenever `CairoFont.GetTextExtents` said it was wider than
its box, and "Vanilla and LOD Seam Blending" still wrapped onto the row below: the measure put it a
pixel or two inside the box, while `TextDrawUtil.Lineize` breaks a line once its width reaches the box
width, and counted it as reaching it.

**Safer action:** aim for about 92% of the box (`VintageHorizonsConfigDialog.FittedFont`), and apply it to
every label that can be long, cost words included ("More RAM" wrapped too).

**Found:** 2026-10-19, Session 117 (0.4.168; fixed 0.4.169).

### G293 - Leaving vanilla Settings returns to a pause menu that keeps the game paused

**Trigger:** handing off from the in-game Settings page to something that needs the world running, such
as the live Generate window.

**Trap:** `IGameSettingsHandler.LeaveSettingsMenu` returns to the pause menu, and in singleplayer the
game stays paused while that menu is open, so the integrated server generated nothing behind the live
window. The client API exposes `IsGamePaused` but no way to unpause.

**Safer action:** after leaving Settings, close `GuiDialogEscapeMenu` (found by type name among
`capi.Gui.OpenedGuis`); its `OnGuiClosed` calls `PauseGame(false)`, exactly as "Back to game" does
(decompiled 1.22.7). Queue it after the leave, which is itself queued.

**Found:** 2026-10-19, Session 117 (fixed 0.4.175).

### G294 - A floor that starts a doubling sequence moves every level with it

**Trigger:** holding the first value of a derived sequence at a minimum.

**Trap:** automatic LOD thresholds held L1 at the vanilla view distance plus the blend band and a
section, then doubled from L1. Once that floor passed the pixel-based L1 (vanilla above about 464 on the
owner's screen), every level moved out with it, though their on-screen sizes had not changed.

**Safer action:** compute every level from its own on-screen size, apply the floor to L1 alone, and let
normalisation push a later level just past L1 only when L1 overtakes it
(`LodAutoThresholds.Compute`).

**Found:** 2026-10-19, Session 117 (fixed 0.4.169).

### G295 - A source-text check spanning two lines never matches a CRLF file

**Trigger:** a fast check that reads a source file and looks for text across a line break with `\n`.

**Trap:** the repository's source files have CRLF line endings on Windows, so the pattern never matches
and the check fails although the code is right (or, negated, passes although it is wrong).

**Safer action:** normalise with `.Replace("\r\n", "\n")` before matching, as `SettingsWindowChecks.Source`
does, or match a single line.

**Found:** 2026-10-19, Session 117.

**Revised 2026-10-31, Session 120:** a file's endings can change under a check. `git revert` rewrote
`LodTerrainRenderer.cs` with CRLF, and a check that had passed for months failed. That one chained command then
packaged, installed and committed anyway, with a message saying the checks passed. Gate a build on the result: package
only if a full run reports 0 failures, and read that result before writing the commit message.

### G296 - At login the seam fog's edge starts at the player

**Trigger:** entering a world with the seam fog on.

**Trap:** the fog follows the edge of the ready cached terrain, and just after login almost none of it
near the player has loaded, so the edge runs close around the player and the fog stands over the
character and fills the screen.

**Safer action:** hold the fog from the moment the player enters the world (`LevelFinalize`, not mod
start, which a long loading screen would use up) and fade it in by scaling its densities
(`LodSilhouetteFogVolume.LoginFade`: 5 s, then 2 s); its field still builds meanwhile. Nothing signals
that the first load is done, so the hold is time.

**Found:** 2026-10-19, Session 117 (0.4.174).

### G297 - ModDB rewrites a pasted description: empty elements, stylesheets and CSS images vanish

**Trigger:** writing or changing the ModDB page's description HTML (release step 11).

**Trap:** the page editor (TinyMCE 5) and the server's sanitiser (htmLawed) both rewrite what is pasted.
Empty elements are dropped, so an empty `<span>` used as an overlay (a colour fade over a header
picture) disappears on the live page while every local preview shows it. `<style>`, `<script>` and
`url(...)` inside `style` are removed, so a CSS background picture never shows; classes only work if
they match the site's own stylesheet. A description over 65,535 characters is refused. Image hosts add
their own trap: ImgBB's embed codes, "HTML full linked" included, point at a 640-pixel copy, and the
full-size original sits behind a different address on the image's viewer page.

**Safer action:** inline styles only; no empty elements (put a fade on the box that holds the text);
pictures as real `<img>` with absolute https addresses on an external host, checked by loading each one
and comparing its size with the local file; `<details>`/`<summary>` for click-to-open cards; paste
through the editor's Source code view, never the visual view. The page tooling that applies all of this
lives in the private `notes/moddb/` (git-ignored).

**Found:** 2026-10-20, Session 118 (the 0.5.0 ModDB page).

### G298 - A build from the Bash tool cannot find the game unless VINTAGE_STORY is set

**Trigger:** `dotnet build` or `scripts/package.sh` run from the agent's Bash shell on the owner's PC.

**Trap:** the shell does not carry the variable that points the project at the game, so every game type
is missing: 892 errors such as `ICoreServerAPI could not be found`, which look like a broken tree.

**Safer action:** `export VINTAGE_STORY="$APPDATA/Vintagestory"` before building (the game install, not
`VintagestoryData`).

**Found:** 2026-10-20, Session 118 (packaging 0.5.0).

### G299 - At GLSL 4.x the game's own includes hold calls NVIDIA 617 calls ambiguous

**Trigger:** a mod shader stage declaring `#version 4xx` that `#include`s the game's `fogandlight.fsh` or
`skycolor.fsh`.

**Trap:** those files call `clamp(x, 0, 0.9)`, `clamp(x, 0.09, 1)` and `clamp(x, 0, 0.5)`, mixing int and
float literals. From GLSL 4.00 the fp64 overloads of `clamp` join the candidates, and NVIDIA 617.42
rejects the calls as ambiguous (`error C1101`), so the whole program fails to link. The packed terrain
stage was the only `#version 430` one, and on an RTX 5090 every cached opaque section was suppressed.
The error line numbers count the expanded source, includes and all.

**Safer action:** keep fragment stages that include game shader code at `#version 330 core` (with
`GL_ARB_explicit_attrib_location`); a 4.30 vertex stage links with a 3.30 fragment stage. A static check
holds the packed fragment stage at 3.30.

**Found:** 2026-10-21, Session 119 (RTX 5090 player log); fixed in 0.5.1-dev.2.

### G300 - NVIDIA hands a face's own plane coordinate back a hair below the whole number

**Trigger:** `floor()` on an interpolated coordinate that is constant across a face - a top's height, a
wall's X or Z - to choose a cell, a block or a step.

**Trap:** AMD returns 87.0 for a top at 87; NVIDIA returns 86.9999 at some pixels and 87.0 at others. The
seam speckle hashed `floor(terrainPos)`, so neighbouring pixels of one top flipped between two blocks'
brightness, which the owner read as two meshes fighting; the band's 8-block steps flickered on walls
standing on a step line the same way. The ownership test had met this at chunk planes already.

**Safer action:** snap the face's own plane first - `snapToPlane(local, spacing)` within
`MASK_PLANE_SLACK` - and address cells from the integer section origin plus section-local coordinates,
never a summed world coordinate.

**Found:** 2026-10-21, Session 119 (`.dlband speckle 0` stopped it on the owner's NVIDIA machine); fixed
in 0.5.1-dev.3.

### G301 - A fresh install's block atlas is 4096 x 2048, not square

**Trigger:** comparing a texture's width and height in atlas UV, or scaling atlas UV by one size.

**Trap:** the engine's `ClientSettings` default `maxTextureAtlasWidth/Height` to 4096 x 2048 and raise the
height to 4096 only in the settings 1.5 -> 1.6 migration, so an upgraded install has a square atlas and a
fresh one (settings 1.16) a 2:1 atlas. On 2:1, a 64 x 32 strip spans the same fraction both ways.
`IsTwoTileStrip` read the TopSoil overlay as square, never cut out the top tile, and every grass top in
the seam drew the whole strip: three quarters grass, a quarter of the fringe's bare soil - G140's symptom,
returned on the second machine only.

**Safer action:** scale U by `BlockTextureAtlas.Size.Width` and V by `.Height` before any comparison;
pass the size to shaders as a vec2.

**Found:** 2026-10-22, Session 119 (owner's description, then engine source); fixed in 0.5.1-dev.5.

### G302 - A see-through texel stores a colour the game never shows

**Trigger:** using a texture's RGB where its alpha may be zero, especially divided by an alpha-weighted
mean, as the seam band's `texel / mean` does.

**Trap:** the file keeps whatever colour its author's tool left in clear pixels. The cattail cob sheet
(`reeds/lod2-1`) is 97% clear and stores pure white there over a dark-brown mean of rgb(56,34,17), so the
band multiplied the albedo by 4.6x, 7.4x and 15x: a glowing lime cube, as bright at night as at noon.
Leaves and crops happen to store about their mean in clear pixels, which is why they looked right.

**Safer action:** read clear texels as the mean - `mix(mean, texel.rgb, texel.a)` - so they carry no
pattern; measure a texture's clear-pixel colour before trusting it.

**Found:** 2026-10-22, Session 119 (owner screenshots, `.dltint`); fixed in 0.5.1-dev.7.

### G303 - Plants that tint per model part name no colour map on the block

**Trigger:** deciding a block's tint from `ClimateColorMap`/`SeasonColorMap` on the block.

**Trap:** cattails, flowers, lupines, herbs, saplings, berry bushes, bamboo, water lilies, some seaweed,
ferns and sod roofing tint only some elements of their model (`ShapeElement.ClimateColorMap`, which the
engine's `ShapeTesselator` uses, falling back to the block's maps; children do not inherit a parent's).
The block-level maps are empty, so the fern fallback lent such plants the whole plant tint - cattails'
brown cobs and tan tips included - and sod roofing drew untinted grey.

**Safer action:** read the model when a part is tinted: average each face over its UV area, weight by
face area times coverage, store the composite and treat the untinted parts as the share
(`LodModelParts`, the `LodTopSoil` identity generalised). Cache per model file; most blocks share a few
cube models.

**Found:** 2026-10-22, Session 119; fixed in 0.5.1-dev.6.

### G304 - The engine rejects a four-part mod version

**Trigger:** numbering a development build `0.5.1.2`.

**Trap:** `ProperVersion.SemVer.TryParse` takes three numbers and an optional `-pre-release` or
`+build`; a fourth dot part logs "Expected PRE_RELEASE or BUILD_METADATA" on every load and is only
best-guessed, which matters because the game picks the highest version among copies of one mod.

**Safer action:** `0.5.1-dev.N`: valid, ordered dev.1 < dev.2 < 0.5.1, and the release always wins. Both
version files carry it; the sandbox script accepts the suffix.

**Found:** 2026-10-21, Session 119 (engine decompilation, before the first dev build).

### G305 - A new assist message must be registered last and sent only to a client that asked

**Trigger:** adding a message type to the `dodenslandscapes` channel.

**Trap:** message types are numbered by registration order, and a client that never registered a type
fails on receiving it. A type inserted mid-list renumbers every later one for older peers.

**Safer action:** register it after every existing type on both sides (a check compares the two orders),
and send it only to a client whose hello advertised it (`AssistHello.ImportStatus` for
`AssistImportStatus`) or behind a welcome feature bit for client-sent messages.

**Found:** 2026-10-21, Session 119 (the import status, following the silhouette precedent).

### G306 - The game's map layers cannot run on a second thread, and a mod's own lock does not help

**Trigger:** anything that runs the game's map layers off the chunk thread, as Algernon's Terrain Sampler
does when our silhouette builder calls it.

**Trap:** `NoiseLandforms.GetParentLandformIndexAt` keeps its weights on a shared static list, and every map
layer keeps its position seed on one shared object. Two threads inside them crash the chunk thread, or
worse, silently pick a wrong landform. The sampler's `lock (mapGen)` only keeps its own callers apart: the
engine never takes that lock. Watersheds is safe because it replaces these methods for the whole game, so the
crash needs Algernon without Watersheds. It is rare: a new map region must start while a sample is inside
one short method.

**Safer action:** hold `EngineMapGate.MapLayers`, which `GenMaps.OnMapRegionGen` also holds, around every call
into those layers, point by point so the chunk thread waits for one answer at most. If the patch cannot
attach, do not run the sampler on another thread (decision 65). Bypassing the lock with a chunk thread busy
on far peeks crashes within a second, which makes it easy to prove.

**Found:** 2026-10-29, Session 120 (Akekho's server log, then decompilation).

### G307 - After a chunk-thread crash the game keeps the save open until the process exits

**Trigger:** a player reports "world is in use" after being dropped to the menu.

**Trap:** it reads like a file handle a mod leaked. `ServerThread.Process`'s crash branch never runs
`ShutDown`, so `ServerSystemLoadAndSaveGame.OnSeperateThreadShutDown`, the only `gameDatabase.Dispose`, never
runs, and the game's own connection holds the file. `GameDatabase.HaveWriteAccessFile` then fails. So the
message is a symptom of the crash, whatever caused it.

**Safer action:** look for the crash, not for the handle. Restarting the game frees the save. Source-traced
only; not reproduced.

**Found:** 2026-10-30, Session 120.

### G308 - A mod compiled on a newer game loads on an older one only through the start-up resolver

**Trigger:** proving a build still loads on an older game, or compiling on a newer one than the mod declares.

**Trap:** 1.22.0's `VintagestoryAPI` is assembly version 1.0.0.0 and 1.22.7's is 1.22.7.0. The real game binds
anyway, because `Vintagestory.Common.AssemblyResolver.AssemblyResolve` strips the version. A probe using only
`ModAssemblyLoader`'s handler fails falsely. Compile hosts for two games sharing an `obj` folder quietly build
both against one API. And a method that exists only in the newer game compiles cleanly and fails when a
player reaches it.

**Safer action:** run the fast checks with `VINTAGE_STORY` on the oldest declared game too, then compile the
zip on the newest. For a binary check, load through the game's resolver and run
`RuntimeHelpers.PrepareMethod` on every method, with a negative control. That does not cover Harmony's attach.

**Found:** 2026-10-30, Session 120.

### G309 - Random positions turn a sampler stress test into a garbage collector test

**Trigger:** judging a lock or a sampler by slow ticks under a synthetic load.

**Trap:** random far positions defeat Algernon's region cache (512 entries), so every sample builds a region.
64 slow ticks of up to 12 s looked like the new lock. Measured: 98% of the stall time was gen2 collection with
the heap at up to 9.8 GB, and at most 3 lock waits per stall.

**Safer action:** log `GC.GetTotalPauseDuration` and `Monitor.LockContentionCount` per stall before blaming a
lock, and repeat with the real caller's pattern and a no-load control. One 512-block tile at a time gave 0 slow
ticks and matched the control exactly.

**Found:** 2026-10-30, Session 120.

### G310 - A routine line you expect in the main log may be in the debug log

**Trigger:** a script, a check or a person reading `client-main.log` or `server-main.log` for detail.

**Trap:** since 0.5.2-dev.2 routine lines go through `LodDetailLog.Detail` to `client-debug.log` and
`server-debug.log`. The stats block, the hitch detail and the sweep's status line are no longer in the main
log, and a script waiting for one times out as if the feature had stopped.

**Safer action:** ask the owner for the debug log with the main one. A script that reads the main log sets
`VINTAGEHORIZONS_STATS=1`, as `scripts/claim-reread-sandbox.ps1` does. New diagnostics use `Detail`; warnings
and failures never do.

**Found:** 2026-10-30, Session 120.

### G311 - The game's minbrightness scales the sun term and mixes in a level-0 grey, in vertex shaders only

**Trigger:** matching the game's brightness on distant terrain.

**Trap:** `applyLight` (`fogandlight.vsh`) mixes the vertex's block-light colour into the sky light, and at block
light level 0 that colour is a neutral grey of `3/255`, not black. `minbrightness` floors the block term and so
raises the grey's weight: a lifted night turns grey. Treating it as black and scaling the blue night up (the
0.5.2 `BrightnessFloorScale`) drew cached ground cyan (GitHub issue 2). Adding grey to the final light shifts the
hue by day instead. The floor sits in the `DYNLIGHTS > 0` branch only; `applyLightWithoutPointLight` has no floor
and no 1.05 contrast; `#define MINBRIGHT` reaches vertex shaders only; and the sun level reaches the client as
`203/255`, not `206` (the world metadata packet truncates the light ramp to sixty-fourths).

**Safer action:** the surface shader evaluates the closed form `contrast * max(s, b) * (2sS + bc) / (2s^2 + bc)`
per pixel from `vhBlockBrightness`, `vhLevel0Grey` and `vhLightContrast` (decision 128). Hold changes to the C#
transcriptions of both vanilla functions in `StaticAssetChecks` and to `scripts/sky-light-check.py REPO GAME`,
which compiles the real block in OpenGL against vanilla on both games. To see it in game, raise `minbrightness`
in `clientsettings.json` with the game closed; there is no slider.

**Found:** 2026-10-30, Session 120 (reviewing pull request 1); the grey 2026-12-02, Session 146 (0.5.4-dev.22).

### G312 - Capture starts at the rain map, so it misses whatever rain falls through

**Trigger:** a block that never draws at distance, or draws only under a tree.

**Trap:** `LodWorker.Capture` walks down from `RainHeightMap`, and the game leaves any `rainPermeable` block out
of that map. So such a block on top of a column is never captured, unless something higher stops the rain and
lifts the start. Cattails drew "only under leaves" for this reason, usually with a gap of air between: of 9,277
reed runs in one cache, 13 topped their column. Separately, `FluidOrSolid` answers the water in a cell shared
with a reed, so no water-habitat reed was ever captured. Tall grass is the big case: 486 column tops against
497,155 under something in the same world. So are loose stones, torches, signs and mushrooms; snow-covered
tall grass is not permeable and does draw.

**Safer action:** do not treat the rain map as the top of a column. `LodBlockPolicy.ReedTable` names the blocks
worth looking above it for, and reads the solid layer under a fluid. Widening it to everything permeable raises
every meadow by a block, so that is a product decision. A run holds one block per cell: a reed in water goes in
the air above, because replacing the water cuts a hole in the surface. Ferns joined the table in dev.7.

**Found:** 2026-10-31, Session 120.

### G313 - A cut-out sheet loses its stems in the mips, and its clear pixels stir in a colour

**Trigger:** drawing a see-through texture at distance, as reed and fern planes do.

**Trap:** mips average thin stems with the clear pixels around them, so a fixed alpha test deletes the plant as it
shrinks. The same mips average in the colour clear texels store, which the game never shows: 176 grey in the foliage
sheet and pure white in the cob sheet (G302). Past three levels the tile also borrows its neighbours in the shared
atlas.

**Safer action:** let the alpha test fall with the level, cap the level at three, read clear texels as the mean, and
fade the pattern out before the mips are mostly clear colour. `lodterrainbody.fsh` does all four for `vhFaceAxis == 4`.

**Found:** 2026-10-31, Session 120.

### G314 - Texture slots serve two features, so blending off no longer means no slots

**Trigger:** changing the block table, slot emission or the blockAtlas binding.

**Trap:** slots, the block table and the atlas binding all used to follow `blendPipelineEnabled`. Seam blending is off
in Performance and Balanced, so it silently took the plant sheets with it, and `blockTextureEnabled` still reads 0
there while planes need the atlas.

**Safer action:** ask `TextureSlotsWanted`, which is blending or Plant Textures, and keep a plane's sheet independent of
`blockTextureEnabled`. With Plant Textures off, the vertex stage drops the slot, so the setting needs no remesh. A
thin plant's planes must not pass through `AlphaFor` with `FlagThin` or `TextureSlotFor`: the first puts them in a
blended band and the second refuses them a slot.

**Found:** 2026-10-31, Session 120.

### G315 - Texture past about two pixels a block costs a fetch and shows nothing

**Trigger:** proposing block or leaf textures outside the seam band, as NateDoesLife's report and Distant Vistas suggest.

**Trap:** it reads as an obvious upgrade. Built for leaves in dev.5, full to 2.5 pixels a block and gone at 1.5, the owner
found it "kind of useless past 500 blocks or so", about 1.9 pixels a block at 1080 rows and FOV 60. At that size a
mean-preserving pattern has nothing left to show. See-through leaf blocks are worse: +26.84% level-0 quads.

**Safer action:** do not re-propose it. The owner closed the avenue and kept leaf textures in the seam band.
Silhouette and shape do the work at that size, which is why crossed planes succeeded where texture did not.

**Found:** 2026-10-31, Session 120 (0.5.2-dev.5, removed in dev.6).

### G316 - Terrain ends at the fade, on a circle

**Trigger:** deciding whether cached terrain covers a cell, for Farseer, the fog or a replay.

**Trap:** residency says nothing about drawing. The cap cuts the draw by section centre, coarse sections stay resident past
it, and the shader discards past the fade's end (`dist > 1.0` in `lodownershiptest.fsh`). A replay that leaves out the
discard looks perfect while the real result keeps a ring of void.

**Safer action:** count a cell only if its section passes the shared cap test and the whole cell is inside the terrain's
end (`LodFarDistance.CellInsideTerrain`), and model the discard in any replay. Snap the camera to its chunk for that test:
each ownership flip rebuilds the seam mask and prepares a fog field on the render thread. Keep the fog's disc inside the
terrain's end (`TerrainFogEndMarginBlocks`), or a curtain rings the dissolved edge.

**Found:** 2026-10-31, Session 121 (0.5.2-dev.8).

### G317 - An arena ceiling sized from a setting that does not bound the demand

**Trigger:** tying a memory limit to a player setting; holes in cached ground with `REQUIRED PACKED TERRAIN PATH FAILED`.

**Trap:** arena pages are one 8 MiB page per region per level, so they follow what is resident, and a short Cache distance
barely changes that: 23 pages at 30 s on 512 and 8,192 alike. A pool sized for 384 held 21. A refused section is never
retried, so the holes stay until login. `frag 0.94` with committed far above live is normal, each page holding a free
tail, and is not a leak.

**Safer action:** keep the ceiling at the full horizon (`UnlimitedDrawDistanceBlocks`); it is a cap, committed on demand. If
holes return, read the `mirror.Describe()` line first. A pool that can still fill would need refused sections to retry.

**Found:** 2026-10-31, Session 121 (0.5.2-dev.11). The cause is inferred from page counts, not seen on the counter.

### G318 - A setting read back from the config on save has to reach the config first

**Trigger:** adding a visual setting the renderer holds only in a reduced form, as the plant switches are.

**Trap:** `CurrentVisualSettings` reads those switches from the config because the renderer holds what they come to.
`SaveConfig` writes `CurrentVisualSettings` back. With a renderer present, `ApplyGuiConfig` used to reach only the renderer,
so a choice applied and drew, the file kept the old value, the window reopened on it, and the next Save restored it.

**Safer action:** `ApplyGuiConfig` calls `WriteVisualSettings` first, with or without a renderer. `PlantDetailChecks` pins it.

**Found:** 2026-11-01, Session 121 (owner on 0.5.2-dev.12, fixed in dev.13).

### G319 - A flat see-through plane is a solid bar edge-on

**Trigger:** a cut-out plane lying flat, seen at a low angle; bright lines across a canopy.

**Trap:** mips stretch along the glancing axis and the alpha test's cut-outs blur solid, so a flat leaf top reads as an opaque
stripe. Raising its shade above the planes around it, as dev.13 did, makes that worse.

**Safer action:** dissolve it by how much of the sheet faces the camera, the ratio of its two screen footprints in
`lodterrainbody.fsh`, here between 30 and 14 degrees, and give it the planes' shade.

**Found:** 2026-11-01, Session 121 (0.5.2-dev.13, fixed in dev.14).

### G320 - Brightness across screenshots mixes the time of day

**Trigger:** reading a percentage from two shots taken minutes apart, above all across a game restart.

**Trap:** the agent called pines 15% too dark and planned a lift. Bare rock had fallen 16% and ground 9% between the shots, and
the owner spotted it. Corrected, the pines were within about 2%.

**Safer action:** measure something the change cannot touch in the same shots, rock or open ground, and correct for it, or ask
for the pair to be taken with `/time set`. A sky with different clouds is not a reference.

**Found:** 2026-11-01, Session 121.

### G321 - Removing cover shows what was always there

**Trigger:** a block appears after a change, and the most recent similar change looks guilty.

**Trap:** tall grass drew as half-height cubes under trees and the owner suspected the cattail change. The reed code only looks
above the rain map for reeds and ferns. Under a tree the rain map starts at the canopy, so capture has always walked down
through that grass, and cube leaves hid it until dev.12. Out in the open rain passes through it, so it is never captured,
and raising capture for it would lift every meadow by a block (G312).

**Safer action:** before blaming a change, count the block in a cache (`leaffield --under`) and ask what used to cover it.

**Found:** 2026-11-01, Session 121 (seen on 0.5.2-dev.13, fixed in dev.14).

### G322 - A block entity's colour is sampled, and a tint hides how wrong it is

**Trigger:** a block with an `EntityClass` drawing the wrong colour.

**Trap:** `DescribePalette` asks such a block at its position, and the palette delegates hand 0 for it, which on a textured quad
reads as black (bushes, dev.9). A fruit tree's wood came back near-black, the plant tint then made it dark green, and it
looked like a plausible colour.

**Safer action:** where a block's colour does not depend on its entity, exempt it in all of `DescribePalette`, the colour
delegate, the slot delegate, `StableColorOf` and `TintSlotOf`. Missing one leaves a stale or black result. `IsBerryBush`,
`IsFruitFoliage` and `IsFruitWood` are the pattern.

**Found:** 2026-10-31 and 2026-11-01, Session 121 (0.5.2-dev.10 and dev.15).

### G323 - A model's numbers are not its size on screen

**Trigger:** sizing a stand-in from a shape file.

**Trap:** a bush's planes run 32 units, two blocks, up the model, so dev.17 drew them two blocks tall and they floated as a crown
over bare ground. In the game a bush stands about a block and a quarter beside its selection box.

**Safer action:** size against a vanilla screenshot, using the selection box as the ruler, and treat the model as a first guess.

**Found:** 2026-11-01, Session 121 (0.5.2-dev.17, corrected in dev.18).

### G324 - The plant tint fallback, and picture names

**Trigger:** a plant of the wrong colour, particularly white turning orange or yellow.

**Trap:** `TakesPlantFallback` gives any block of material Plant with no colour maps the plant tint, meant for grey ferns. Crops
and mushrooms are drawn untinted, so a white puffball came out orange, and rye did too. Separately, only a few mushroom
models call their picture `cap`; most use the mushroom's own name beside `pores` or `gills`, so a lookup by that one name
silently ran for few of them.

**Safer action:** exclude a full-colour plant in `TakesPlantFallback`. Use `MushroomCapTexture`. When a fix for "these" is
reported as not working on one of them, read that one's model before assuming the fix ran.

**Found:** 2026-10-31 and 2026-11-01, Session 121 (0.5.2-dev.10 and dev.18).

### G325 - A season can live only in a model

**Trigger:** a plant the wrong colour for the season while the same plant looked right in another.

**Trap:** the small ferns name `seasonalEaglefern` and the like on model elements, and their pictures in the model's own
`textures`. `block.Textures` is empty for them, so `ReadModelPartColor` gave up, and even past that `BlockWithColorMaps` looks
for a block carrying the pair, which none does. Both fell quietly back to plain plant tint with no season.

**Safer action:** read a face's picture from the block, then the model. `ColorMapCarrier` makes a block in name only to take a
pair of maps to the tint table. Season pages cap at 32, and the game ships 26 maps of both kinds, so this fits, but it is a limit.

**Found:** 2026-11-01, Session 121 (0.5.2-dev.17).

### G326 - The mesher draws from cave culling's copy, not from the snapshot you built

**Trigger:** adding a field to `SectionSnapshot`, or the same plant drawing two ways in one shot.

**Trap:** `LodCaveCull` rebuilds the snapshot by hand for any section with a sealed cave, and the mesher reads `cave.Self`. The
copy left out `PaletteCanopy`, so in those sections alone `IsBushSheet`, `IsCanopyWood` and `IsResinLog` answered false while
the snapshot's `FlagCrossed` stayed. Bushes fell through to `AddCrossedPlanes`: one block wide, 2.75 tall, the picture tiling per
block. Changing `AddBushSheets` did nothing for them, and dev.18 spent a build on that. Run heights in the cache were all 1.

**Safer action:** a new field goes on the copy too. `PlantDetailChecks` now requires the copy to name every public field. When a
shape on screen disagrees with the code that should draw it, measure it against the selection box and ask which path has
those numbers.

**Found:** 2026-11-01, Session 122 (0.5.2-dev.20; introduced with the field in dev.13).

### G327 - One column with no top costs its whole 32-block cell, and shows as seam fog

**Trigger:** anything that stops drawing a block a run below it relies on; a fog bank over open country.

**Trap:** a run's top face is dropped when the run above covers it. dev.13 stopped fruit wood at the foliage, and foliage beside
the foot trimmed the whole run, so the wood covered the soil and then drew nothing: a one-block hole to the sky.
`LodMeshGroundCoverage` calls a cell covered only if every column has an opaque top, on purpose, so that one hole left the
cell uncovered. Farseer stayed under it and the seam fog stood there, spreading well past the cell, so a one-block fault
read as a weather problem.

**Safer action:** what stops being drawn must stop covering. `SectionSnapshot.Of` sets `FlagCutout` on canopy wood, here and in
neighbours' snapshots, so walls beside it keep their faces too. A fog bank in open land means a hole first: turn the fog off
and look at the ground.

**Found:** 2026-11-01, Session 122 (0.5.2-dev.22; dev.20's fix for G326 had spread it into sealed-cave sections).

### G328 - A hover name is not a block, and some blocks show nothing of themselves

**Trigger:** a block pale or wrong on distant terrain, with a name that has no block type.

**Trap:** "Aged roofing" is a chiselled block's `blockName` in the schematics. Its material is `meta-selectablecollider`, and
the roof on screen is `BEBehaviorSupportBeam` beams stored on it. Capture refuses Meta as a stand-in, so it stays a chisel, and
the game's colour for it is the meta texture, 212 grey. `multiblock-monolithic-*` fillers have the shape `basic/nothing`; the
main block draws them, and with no art they stored the placeholder. Neither looks like a colour bug in the code that asks.

**Safer action:** read the schematic: `BlockEntities` are Ascii85 tree attributes, ids through `BlockCodes`. Count meta-only
chisels there, 7,982 of 59,707. `LodBlockPolicy.HasNoLookOfItsOwn` gives both one colour across all of G322's paths.

**Found:** 2026-11-01, Session 122 (0.5.2-dev.19; dating from 0.4.62).

### G329 - An F12 is the biggest spike in a hitch report

**Trigger:** reading frames of 300 ms or more in `client-debug.log`, or lows that fall in single minutes.

**Trap:** saving a screenshot holds one frame for about 320-360 ms, in the `finfr` step. An owner comparing shots takes pairs, so a
session's worst frames and its 0.1% lows can be entirely his own screenshots, and they look like a recurring stall.

**Safer action:** before reading anything into a spike, line its time up against the files in `Pictures\Vintagestory`. A frame's
minute start plus its `+Ns` is the clock time. Judge lows from minutes with no screenshot.

**Found:** 2026-11-01, Session 122 (eight of eight on dev.19).

### G330 - Vanilla's foam brightness is the light on the surface, not the water's colour

**Trigger:** transcribing a term from `chunkliquid.fsh` into the cached water shader.

**Trap:** vanilla adds `bright * (diff * 0.3 + noise / 10)`, where `bright` is the mean of `rgba`, the light falling on the
surface, close to 1 in daylight. The cached shader's existing grain line took `bright` from the water's own dark colour,
and dev.23's shore foam was copied from that line: about five times too faint, so the owner saw no foam at all while the
depth read worked.

**Safer action:** check what each vanilla variable is before copying a line that already uses it. The cached shader's
`light` is vanilla's `rgba.rgb`. `.dlwater shore paint` shows the depth term itself, which separates a dead read from a
faint one.

**Found:** 2026-11-02, Session 123 (0.5.2-dev.23, fixed in dev.24).

### G331 - `linearDepth` is a share of the far plane (revised Session 164: mod programs DO receive live `zNear`/`zFar`)

**Trigger:** reading depth in a mod shader, or comparing a depth-scaled vanilla effect with the mod installed.

**Trap:** `fogandlight.fsh`'s `linearDepth` returns `eyeDepth / zFar`, so hardcoded constants tuned for vanilla `Camera.ZFar = 3000f` (foam's `1500`, lava's `1000`, grass guard `0.001`, murk's `350`) stretch in blocks by `zFar / 3000` when the mod lifts the far plane to `8,704–33,280` blocks. **Correction (Session 164, `0.5.5-dev.32`):** Session 123's second claim ("our programs never upload `zNear`/`zFar` and keep `0.3` / `1500` defaults") was wrong — decompiling `VintagestoryLib.dll` proved `ShaderRegistry.InsertIncludedFile` populates `program.includes` recursively, so `ShaderProgramBase.Use()` automatically uploads live `ZNear`/`ZFar` to every mod program that includes `fogandlight.fsh` (`lodterrain*`, `lodwater*`, `lodsilhouette`), stretching both vanilla and cached murkiness identically.

**Safer action:** use `fogandlight.fsh`'s live `linearDepth()` directly and rescale only the depth-difference call sites (shore foam and underwater murkiness) by `zFar / 3000.0` (decision 183, `0.5.5-dev.32`). Never rescale `linearDepth()` globally: empty sky depth `1.0` would map to `zFar / 3000 > 1.0`, driving `getSkyMurkiness()` negative and breaking unclamped `mix()` in `celestialobject.fsh` and `nightsky.fsh`.

**Found:** 2026-11-02, Session 123; reversed/normalized 2026-12-17, Session 164 (`0.5.5-dev.32`).

### G332 - The quarter-size liquid depth takes each texel from its centre

**Trigger:** marks near water that appear and vanish as the camera moves; anything drawn into `EnumFrameBuffer.LiquidDepth`.

**Trap:** the engine's liquid depth is a quarter of the screen. Drawn straight into it, each texel took cached water from
its centre sample alone, so a pond or shore sliver narrower than a texel was in or out by where it landed. Two captures
a pixel apart measured about 870 texels claiming water over mostly dry blocks and 750 mostly-water texels with none; 98 of
the first survived the turn. The sky, clouds, cached ground and Farseer all darken through that image, blurred, so each
became a soft square, and cached ground under one also lost its fog.

**Safer action:** decide cached water's share at full resolution by majority (`lodwaterresolve`), and give this mod's
readers the exact images (`lodwatermurk.fsh`). To see it, `.dlgpu off` puts the marks on the sky, but ice and other opaque
blocks in water vanish too and look like marks. `.dlwater coverage off` and `.dlwater majority off` are the A/Bs.

**Found:** 2026-11-02, Session 123 (0.5.2-dev.25-dev.26; the blips of Sessions 79-82).

### G333 - A band sized from the level 0 it stretches feeds itself

**Trigger:** deriving anything from the applied automatic thresholds that also feeds `AutoThresholdFloorBlocks`.

**Trap:** automatic thresholds keep level 0 out past vanilla's edge plus the band's width. A band whose width is a share of
level 0 beyond vanilla's edge, read from those applied thresholds, would push level 0 out by its own width every time they
were worked out.

**Safer action:** take level 0 from `LodAutoThresholds.Compute` with the floor the band does not move (vanilla's edge plus
one section), as `UpdateBandWidth` does, and recompute only when an input changes.

**Found:** 2026-11-02, Session 123 (0.5.2-dev.27, caught before building).

### G334 - A sampler unit number is not the per-stage sampler limit

**Trigger:** a check failing "stays within the baseline fragment-unit limit" after a sampler is added.

**Trap:** the checks held unit numbers under 16, but OpenGL's 16 counts samplers a stage actually reads. A unit's number only
has to stay under the combined limit, 48 at least on OpenGL 3.3, and the terrain programs had already used 0-15.

**Safer action:** units stay under 48 (`TerrainSamplerChecks`, `SilhouetteChecks`); count the samplers a stage reads when
adding many.

**Found:** 2026-11-02, Session 123 (units 16 and 17).

### G335 - Farseer asked every tile's coverage again every frame

**Trigger:** a Farseer cost that follows its reach rather than its drawing, or a slow "prepare" in the "Farseer per frame"
line.

**Trap:** each in-view tile inside the cached terrain looped over the cached sections under it every frame to learn which
levels covered it: about 8 us a tile, 1.75-1.8 ms at a Cache distance of 8,192, while drawing 240 tiles took about 85 us.
`.dlsilhouette stats` prints no prepare time while the seam fog is off, so the split stayed hidden until the periodic line
was added.

**Safer action:** the answer is remembered per tile (decision 78). Anything new the coverage answer depends on must also
invalidate the remembered answer; run `.dlsilhouette coverage check` after such a change, which logs every difference.

**Found:** 2026-11-02, Session 124 (0.5.2-dev.29 measured it, dev.30 fixed it).

### G336 - A remembered answer keyed to the snapped camera is forgotten at every chunk line

**Trigger:** putting a value that changes often into a cache's context.

**Trap:** dev.30 put the camera snapped to its 32-block chunk into each Farseer tile's context, so crossing any chunk line
recomputed all 512-block tiles. The owner caught it from the description.

**Safer action:** spend such a value's change from a margin instead. dev.31 adds the snapped camera's jump to the change in
the terrain's end and compares it with the end margin, so only tiles near the end recompute. The offline check steps past
each margin to prove it can fail.

**Found:** 2026-11-02, Session 124 (0.5.2-dev.30, fixed in dev.31).

### G337 - Far Biome Colors measures free because it changes almost nothing

**Trigger:** a colour or climate feature for distant terrain that costs nothing and seems to show nothing.

**Trap:** the client holds real climate only for map regions the server sent it, about 1,000 blocks on arrival growing toward
3,000 as the player explores; `LodClimateField` fills the rest from the nearest known cell. Far Biome Colors starts at L3,
1,216 blocks or more, so far ground mostly gets the same climate with it on or off, and far mountains are mostly untinted
rock and snow. Its old "most expensive" label was Session 77's 80 us for all biome colour, the largest of five small costs.

**Safer action:** before calling such a feature broken, check that the data it reads exists that far out. Judge it at a
biome edge 1-3 km away inside known climate.

**Found:** 2026-11-02, Session 124 (source-traced, screenshot pairs).

### G338 - Bench sandbox traps

**Trigger:** a bench route that sets settings, runs for long, or starts from a frozen seed of the owner's world.

**Trap:** the mod's first-run preset prompt replaced the route's first preset (the bench now marks it seen); the game clock
ran into sunset (routes run `/time set 12:00; /time stop`); `VINTAGEHORIZONS_CHUNK_MASK` is pinned to 0 unless `-ChunkMask`
is passed; once the owner plays the source world, the frozen-seed check refuses to run ("Frozen seed target differs from its
source"); the periodic stats report fires once, at 30 s; `-GpuStats` wrote no GPU split.

**Safer action:** pass the frozen seed copies under `.testdata/profiles/<profile>/seed` as their own `-Seed*` sources to keep
earlier runs comparable; pass `-ChunkMask` to match the owner; log anything needed per stop as a bench command result.

**Found:** 2026-11-02..03, Session 124.

### G339 - A new config key must load as no change

**Trigger:** adding a setting that presets set and the config file saves.

**Trap:** a key missing from an older file loads as the class default. `Level0Pixels` defaulting to Quality's 1 px would
have moved every Performance player's L1 to where a block is one pixel, the most expensive distance there is.

**Safer action:** the field default is the value that changes nothing (`Level0FollowsTarget`, the largest target, so level 0
follows the detail target); the preset carries the new value, and a player gets it by picking the preset.

**Found:** 2026-11-03, Session 124 (0.5.2-dev.32, designed in).

### G340 - Costs measured one setting at a time do not price a preset

**Trigger:** adding up single-setting costs to estimate a preset.

**Trap:** each setting was timed at one set of distances, and a level-0 feature's cost might grow with level 0. Measured whole,
features stayed flat (leaf cubes 0.02-0.11, plants 0.10-0.11, seam blending up to 0.18 ms), but carrying level 0 from 624 to
960 blocks cost +0.5 ms by itself: the full-detail terrain is the distance cost.

**Safer action:** measure each preset whole at its own distances, at a closed and an open view, and switch features off
inside it (`bench/routes/preset-proposal.txt`).

**Found:** 2026-11-03, Session 124.

### G341 - VSync hides what a stall is

**Trigger:** a hitch report from a machine with VSync on, every slow frame blamed on 'end'.

**Trap:** with VSync a frame that misses a refresh waits for the next, so a 1 ms overrun shows as a whole extra refresh at
the buffer swap. On the owner's 144 Hz NVIDIA machine every slow frame was 13.9 ms, two refreshes, blamed on 'end'; it looked
like a GPU-bound card. With VSync off the same stall was the mod's own drawing step.

**Safer action:** ask for VSync off before reading a stall. A median of exactly 1000/refresh ms with slow frames at twice that
is the sign.

**Found:** 2026-11-03, Session 125.

### G342 - On NVIDIA a fenced read-back still holds the frame

**Trigger:** reading anything back from the card during play: `GetBufferSubData` on a counter or result buffer, even after
`ClientWaitSync(…, 0)` says its fence has signalled.

**Trap:** on an RTX 3060 Ti (drivers 576.52 and 621.01) each such read held the render thread 14-19 ms; AMD showed nothing.
The depth pyramid's classification and the cull pass's live counters, both measurement only, did it 1-5 times a second. Take
one away and the stall moves to the next read in the frame, so the culprit looked like whichever step happened to read first.

**Safer action:** no GPU-to-CPU read-back in default play; a measurement that needs one runs only when asked (`.dlhzb on`,
decision 81). To find a stall inside 'vh:lod', time its parts with `LodHitchMarks.EnterPart` (dev.47 did) rather than guessing.

**Found:** 2026-11-03, Session 125 (dev.46-dev.49).

### G343 - A picture added after the atlas is built goes to page two on a fresh install

**Trigger:** inserting a picture into the block atlas at run time (`InsertTexture`): dense leaves, bush sheets, layered crops;
or a game picture the game itself loads on demand, such as a fruit tree species' bark (`GetOrLoadTexture`, Session 148).

**Trap:** the game puts it on the first page with room. A fresh install's 4096 x 2048 atlas is two pages with the first full,
so it lands on the second, which textured terrain cannot read (one page only), and the feature silently does nothing: 0 dense
leaf pictures and cube bushes on the NVIDIA machine, fine on the owner's single 4096 x 4096 page. The mod's `StartClientSide`
runs after the atlas is built, too late to join it.

**Safer action:** make the picture at `AssetsLoaded` as an asset of this mod, name it on its blocks in a prefix on
`BlockTextureAtlasManager.CollectTextures`, and register it there before any block's texture so it opens the first page
(`LodDenseLeafAssets`, decision 80). A game picture loaded on demand needs only the reservation (the fruit tree barks,
decision 137). Test with the atlas at 4096 x 2048.

**Found:** 2026-11-03, Session 125 (dev.50-dev.51).

### G344 - The game's asset table is a plain dictionary

**Trigger:** adding an asset (`IAssetManager.Add`) while the game loads.

**Trap:** `AssetManager.Assets` is a `Dictionary`, and block textures are collected on a loading thread while shape and sound
threads read it. Adding there risks a corrupt table.

**Safer action:** add assets in `AssetsLoaded`, on the main thread before the loading threads start; later hooks only name
assets that already exist.

**Found:** 2026-11-03, Session 125 (dev.50, designed in).

### G345 - A dense cut-out sheet shows its plane's rectangle

**Trigger:** making a see-through plane's picture more solid.

**Trap:** a sparse sheet's holes broke each plane's outline; at about 80% leaf the straight edges of every two-block cluster
plane showed, and canopies read as stepped squares (owner, dev.38).

**Safer action:** round the corners of each standing leaf tile in the shader with a ragged cut that fades to nothing along an
edge, or tile boundaries up a stack open a seam (dev.39). Flat tops stay whole.

**Found:** 2026-11-03, Session 125.

### G346 - A client has no weather where it holds no map region

**Trigger:** anything that reads the game's weather far from the player, such as a bigger cloud grid.

**Trap:** `WeatherSystemBase.getOrCreateWeatherSimForRegion` returns null where the client has no map region and the reader
substitutes `dummySim`, whose cloud thickness is 0 and whose patterns never began. The client holds only the regions the
server sent with chunks (plus a ring it has loaded), so Far Clouds' 5,000-block grid was empty past about 1 km.

**Safer action:** supply far weather yourself (decision 83) and far climate from the server (decision 84); test a far-weather
change on tiles whose region is not held.

**Found:** 2026-11-16, Session 126 (sub-agent finding, confirmed in decompiled 1.22.7).

### G347 - A world remembers `/weather setprecip`

**Trigger:** "no rain anywhere", or a far-weather status that counts 0 rainy tiles.

**Trap:** the server saves the precipitation override with the world (`overrideprecipitation`) and sends it to clients; it
lasts until `/weather setprecipa`. While set, `GetRainCloudness` returns the override everywhere, so there are no rain
fronts, near or far. The weather GUI's slider issues a burst of `setprecip` commands.

**Safer action:** read `server-audit.log` for `/weather setprecip` before suspecting the code; `.dlclouds` names a fixed
precipitation.

**Found:** 2026-11-17, Session 126.

### G348 - A dither keyed to screen pixels stays on the screen

**Trigger:** a ray march that offsets each pixel's samples by a hash of `gl_FragCoord`, to trade banding for grain.

**Trap:** the grain is fixed to the screen, so it stays put while the world moves behind it: a splotchy shimmer over the seam
fog once its cost was cut, and a pattern "that stays with my screen" over rain shafts that copied it (owner, dev.10). At
half resolution the grain is larger.

**Safer action:** no screen-keyed offset (decision 85; a check guards both shaders): evenly spaced samples, enough of them,
so a shortfall is smooth bands that belong to the world.

**Found:** 2026-11-17, Session 126.

### G349 - `long.MinValue` as "never" overflows

**Trigger:** a timer that starts at `long.MinValue` and tests `now - last >= interval`.

**Trap:** `now - long.MinValue` overflows to a negative number, so the test is never true and the work never starts; rain
shafts showed "working out where it rains" for good (dev.8).

**Safer action:** a nullable last time, or a separate "never ran" flag; test the first call at time zero.

**Found:** 2026-11-17, Session 126.

### G350 - The game's cloud map is drawn after opaque terrain, nearest-filtered

**Trigger:** reading `CloudRendererMap.TextureMap` from this mod's passes.

**Trap:** the game renders it at OIT order 0.3. Opaque-stage readers see the previous frame's image, so its placement must
come from the values that drew it (`committedState.CenterTilePos`, the wind offset), not from `offset`, which is relative to
last frame's player; passes at or after OIT 0.3 see this frame's. The texture is NEAREST for the game's own `texelFetch`.

**Safer action:** opaque readers use the stored placement, AfterOIT readers re-read it; read it linearly through a GL sampler
object bound to the unit, never by changing the texture's own parameters.

**Projection (dev.42):** publish the shadow map after the game cloud map and before cached water. Match source frame,
texture and height bounds when sampling it. Water uses the same frame and opaque terrain uses the previous publication
before the next cloud update (decision 93).

**Found:** 2026-11-16..17, Session 126.

### G351 - A world-generation replacement makes climate with its own generator and lock

**Trigger:** reproducing a region's climate map on the server.

**Trap:** where world generation is replaced, regions come from the replacement's own region generator, which runs its own
`climateGen` under `lock(climateGen)` (`LodClimateServer` finds it by name); the base game's `GenMaps` never locks its
`climateGen`, so it needs `EngineMapGate`. Both apply story locations' forced climate afterwards, with
`TerraGenConfig.landformMapPadding` as the pad, not the climate map's own padding of 2.

**Safer action:** use the loaded generator's `climateGen` under the lock its own region generation takes, apply forced climate
as it does, and trust the result only once it reproduces held regions exactly (decision 84).

**Found:** 2026-11-17, Session 126.

### G352 - The client's own temperature reading is truncated

**Trigger:** comparing or storing raw climate from another source beside what the client reads itself.

**Trap:** the client stores `DescaleTemperature(GetScaledAdjustedTemperatureFloatClient(t, 0))`, and the descale truncates,
so a raw byte can come back one lower. Its region reads also come from either the cached `BiLerpColorMap` or
`GetColorLerpedCorrectly`, which can differ by one.

**Safer action:** store a foreign temperature through the same round trip (`LodClimateFeed.ClientTemperature`), and never
let a foreign value replace one the client read itself.

**Found:** 2026-11-17, Session 126.

### G353 - Distant rain must be judged in on-screen pixels, against a bright sky

**Trigger:** tuning anything meant to read as rain from kilometres away.

**Trap:** a 7-block streak is under a pixel past about 1 km and averages into mist; columns that fill half the area overlap
along a long line of sight into one veil; a colour taken from the daytime fog colour is near white, and a half see-through
dark veil over sky reads light grey. dev.9-dev.11 each fixed one of these and the owner still saw mist (dev.12 unplayed).

**Safer action:** size features for their distance on screen, keep columns sparse with clear gaps, judge colour and opacity
together over the sky, and compare with the owner's paired shots of the same storm far off and from inside it.

**Found:** 2026-11-17, Session 126.

### G354 - The game's shadow intensity is the player's, and fades at a low sun

**Trigger:** scaling anything on distant terrain by `shadowIntensity` (the engine's `DropShadowIntensity`).

**Trap:** `SystemRenderShadowMap` (decompiled 1.22.7) sets it from the sun's height (`SunPosition.Y / 20`), less the fog
density of the `weather` and `serverambient` modifiers where the player stands, and below 0.12 lets it fall to nothing over a
few seconds. Cloud shadows scaled by it vanished whenever the player stood under cloud (dev.4-dev.13); terrain shadows
scaled by it vanished at sunrise and sunset, when they should be longest (dev.17-dev.18).

**Safer action:** for a far effect, take the sun's own height (`SunPositionNormalized`) and the clouds over that spot;
keep `shadowIntensity` only where matching vanilla's own term at the seam (the daylight boost, blended out with distance).

**Found:** 2026-11-17, Session 127.

### G355 - The game's ambient colour carries the player's own weather

**Trigger:** lighting distant terrain with `Ambient.BlendedAmbientColor` (or the fog colour).

**Trap:** `AmbientManager.UpdateAmbient` blends every modifier in order, among them `weather`, `lightningambient`,
`desertstorm` and `blackfogincaves`, which describe only where the player stands. A storm overhead dimmed every mountain to
the horizon (owner, dev.18).

**Safer action:** repeat the blend without those (`LodSteadyFogColour.SteadyAmbient`; the seam fog keeps them at 30%), and
move from the game's own value at the vanilla edge to the steady one with distance, so the seam still matches (decision 88).

**Found:** 2026-11-17, Session 127.

### G356 - A pass after the clouds is painted over them

**Trigger:** drawing something distant in AfterOIT, such as rain shafts, against the scene depth.

**Trap:** the game's volumetric clouds are composited in OIT and write no depth, so a far storm drawn later lands on top of
every nearer white cloud: the horizon went dark through the clouds in front of it (owner, dev.15).

**Safer action:** march the ray through the cloud slab with the game's own model (`1 - exp(-opacity * path in tiles)` from
the cloud map) up to where the effect begins, and dim the effect by what that leaves.

**Found:** 2026-11-17, Session 127.

### G357 - Light rain falls from a thin cloud

**Trigger:** expecting the game's cloud map to hold a rain cloud wherever it rains.

**Trap:** a tile's thickness, opacity and brightness are its weather patterns' values only leaned toward the rain overlay
pattern by the tile's rain cloudiness (`WeatherDataReaderBase.pgetBlendedCloudThicknessAt` and siblings), and rain begins at
half way, so light rain falls under a thin sheet or near-clear sky.

**Safer action:** raise the tile's targets after the game's pass where it rains (`RainClouds`), easing from the value before
the pass at the game's own speed; never patch the small shared getters (G262).

**Found:** 2026-11-17, Session 127.

### G358 - The fog colour in rain is far brighter than a cloud's underside

**Trigger:** colouring rain, or anything under a cloud, from `rgbaFogIn`.

**Trap:** rain coloured at 0.68 of the fog colour came out as bright as the cloud above it (208 against 219 on screen): white
mist, not rain (dev.13). The cloud's lit grey is much darker than the fog.

**Safer action:** take the colour from the game's own cloud colour per tile (`CloudRendererMap.TextureCol`, beside the map),
times a tone the owner sets.

**Found:** 2026-11-17, Session 127.

### G359 - A ramp on the rain field draws fog, not curtains

**Trigger:** fading rain in where the game's rain field begins.

**Trap:** the field changes slowly across the land, so any ramp on it spreads a curtain's side over hundreds of blocks, and
rain over whole fronts seen from above reads as a general fog (owner, dev.14-dev.15); an edge-softness dial did not help.

**Safer action:** make the side a contour of the field, give every raining tile a cloud above it, and hang the rain from that
cloud's base, densest just under it.

**Found:** 2026-11-17, Session 127.

### G360 - Vanilla terrain has no cloud shadows

**Trigger:** fading a distant-terrain effect to nothing across the seam band to match vanilla.

**Trap:** the game's terrain shaders have no cloud term at all, so a cloud shadow faded toward the seam made shaded ground
brighten as the player came near and darken again once vanilla's own (globally dimmed) terrain took over (owner, dev.14).
Holding the shadow to the seam instead draws a stepped line at vanilla's edge when the player is in sun.

**Safer action:** hold it to the seam and give way by how solid the cloud over the player is (dev.16); a full answer would
put cloud shadows on vanilla terrain too.

**Found:** 2026-11-17, Session 127.

### G361 - A mean height map averages small hills and trees away

**Trigger:** sampling terrain shadows from cell means.

**Trap:** an 8-block cell's mean top flattens a 4-block hill and turns a lone tree into a few tenths of a block, so nothing
small casts a shadow (owner, dev.17). The first step 12 blocks out also skips short shadows.

**Safer action:** keep a finer ring of each cell's HIGHEST top for level 0 (2-block cells) and march it first in short steps;
keep the mean for the coarse ring, where forests should shade as a mass and single trees should not.

**Found:** 2026-11-17, Session 127.

### G362 - A far rain cell and the vanilla particle sample can disagree

**Trigger:** rain at the player does not align with a diagnostic column or the visible distant storm edge.

**Trap:** the game evaluates local precipitation at the player. The distant field samples 50-block cells at representative
ground heights. Sea-level sampling and rendering every positive amount exaggerated the discrepancy. The field also has
a refresh interval, and far sample inputs can be estimated.

**Safer action:** use `.dlclouds here` to compare type, amount, elevation, source and field age. Apply the game's `0.02`
cutoff before GPU quantization. Validate a natural front and check for a saved weather override (G347).

**Found:** 2026-11-18, Session 128.

### G363 - The engine can omit unsigned samplers from its uniform collector

**Trigger:** adding an integer texture sampler to ordered weather or diagnosing missing volumes after a shader change.

**Trap:** an unassigned `usampler2D` can share the default unit with a float sampler. The shader then fails on draw and
the game resumes drawing its clouds.

**Safer action:** obtain the linked OpenGL location for each program, bind a dedicated unit, and restore the incoming
texture and sampler. Remove any linear sampler object from the integer texture's unit during the draw.

**Found:** 2026-11-18, dev.29, Session 128.

### G364 - A shifted cloud tile cannot prove a ground shadow

**Trigger:** a dark patch appears on distant ground without a matching cloud along the sun's direction.

**Trap:** shifting the surface position to one nominal cloud height can sample a tile whose actual slab the sun ray misses.

**Safer action:** follow the sun through the published cloud slabs, using their own bottom, top and opacity. Test both the
expected slanted shadow and the old detached position, with an overhead-sun check.

**Found:** 2026-11-19, dev.35, Session 128.

### G365 - Cloud shadow work can dominate the cached terrain draw

**Trigger:** enabling Far Clouds raises whole-frame time while the timed cloud draw stays comparatively cheap.

**Trap:** tracing cloud shadows inside the terrain shader bills the work to `vh:lod opaque`. A Far Clouds on/off
comparison also changes the cloud draw and its grid. Terrain still streaming in can overwhelm a shadows-only comparison.

**Safer action:** inspect whole-frame and opaque-terrain timings alongside `dl:ordered-weather` in `.dlframe`. To price
shadows alone, keep Far Clouds enabled and toggle `.dlclouds shadows on|off` after the terrain draw load stabilizes.
Keep screenshots outside capture windows. Project cloud slab shadows once and share the result across receivers (decision 93).

**Found:** 2026-11-20, dev.41–dev.42, Session 129.

### G366 - Revealage before the game's chunks already holds clouds and weather

**Trigger:** using the transparency target's revealage to tell whether the game drew water, glass or anything else at a
pixel, or cached water vanishing or streaking only under rain or cloud.

**Trap:** the game's clouds and the ordered rain, snow and hail draw into the same revealage at OIT 0.30, before the
game's chunks at 0.37. Under rain the water junction test read that as vanilla water and discarded cached water a chunk
at a time where vanilla drew ground but no visible water; through thin cloud it flipped per pixel and streaked.

**Safer action:** copy revealage after the clouds and before the chunks (0.365) and divide it out of the later copy:
revealage multiplies, so the ratio is what the chunks alone added. Behind near-opaque cloud nothing can be told apart,
and nothing there shows either.

**Found:** 2026-11-20, dev.44, Session 130.

### G367 - The game's shadow map holds only what the game draws

**Trigger:** handing terrain shadows over to the game's own shadows near the player.

**Trap:** any hand-off by distance assumes the game shades what is near. Its far shadow map holds only geometry the game
draws, inside a box around the player, so a distant hill, which is cached terrain, never casts there however close its
shadow lands. A radius (dev.45) left a lit disc and a receiver crossfade (dev.47-dev.48) a lit ring.

**Safer action:** divide the work by caster: a point the height-map march finds is the game's only inside the far map's
sampled box and in a chunk the readiness mask says the game draws. Check the split with `.dlclouds shadowsplit on`.

**Found:** 2026-11-20, dev.45-dev.49, Session 130.

### G368 - Screen-space normals fail on thin block faces

**Trigger:** estimating a surface's facing from depth derivatives in a full-screen pass.

**Trap:** a step's side face is a pixel or two tall at a distance; its 2x2 derivative quads straddle the top and the side,
so the snapped normal comes out wrong and a face-dependent term leaves bright outlines on every step edge (dev.47).

**Safer action:** avoid facing terms in full-screen passes over the game's terrain, or reconstruct the normal from the
neighbour with the smaller depth difference and accept errors on one-pixel faces.

**Found:** 2026-11-20, dev.47-dev.48, Session 130.

### G369 - The game's own shadows take at most half the light

**Trigger:** shadows of the mod's drawn beside the game's own on the game's terrain.

**Trap:** `fogandlight.fsh` takes `shadowIntensity * 0.5` at full shadow, and the near and far maps' weights complement
each other, so the game's shadows never go below half the light. The terrain shadow dial at 60% read clearly darker beside
them (measured 41% against 52% of the lit grass). A cloud explanation tested first (dev.50) was real but not the gap.

**Safer action:** on the game's ground take the game's darkness and intensity, scaled by the dial relative to its default.
Measure shadow against lit brightness from pixel clusters on one screenshot, not by eye or from single boxes.

**Found:** 2026-11-20, dev.50-dev.51, Session 130.

### G370 - DocCheck's personal-path check reads ignored files

**Trigger:** `dev/DocCheck.ps1` reporting "Tracked text contains a personal Windows path" for files under `notes/`.

**Trap:** the check enumerates every file under the working tree, not git's tracked files, so git-ignored notes from
earlier sessions fail it although they are never published.

**Safer action:** confirm with `git ls-files` and `git check-ignore`; leave the owner's notes in place and record the
limitation, or move the check onto tracked files if the owner agrees.

**Found:** 2026-11-20, Session 130.

### G371 - Engine world shaders hardcode texture units in C# property setters

**Trigger:** injecting extra `sampler2D` / `sampler2DShadow` uniforms into vanilla world shaders inside `fogandlight.fsh`
and seeing dark chunk-aligned shadow blocks on gravel/sand (`chunkopaque` pass 0) while adjacent grass (`chunktopsoil`),
bushes/flowers, and LOD terrain look normal.

**Trap:** `ShaderProgram.Compile()` assigns `textureLocations` sequentially by declaration order. Declaring our samplers
inside `fogandlight.fsh` placed them at units 4..8 and shifted `glow`, `sky`, and `liquidDepth` upward, while the generated
`ShaderProgramChunkopaque` C# properties hardcode `Glow2D = 4`, `Sky2D = 5`, and `LiquidDepth2D = 6`. Right after
`chunkopaque.Use()`, `ChunkRenderer.RenderOpaque` sets `chunkopaque.LiquidDepth2D`, overwriting unit 6 (`vhShadowHeights`)
with the dry liquid depth buffer (`1.0` -> a 4,096-block phantom wall casting shadow over pass-0 opaque blocks only).

**Safer action:** immediately after `ShaderProgram.Compile()` succeeds, restore all engine samplers in
`program.textureLocations` to their exact unpatched sequential indices (`0..N-1`) and assign injected samplers to dedicated
high units `10..14` (`VanillaShadowShaderPatcher.AssignNonCollidingSamplerUnits`). Keep a unit check pinning `chunkopaque`'s
engine slots `0..6` and unique injected slots `10..14`.

**Found:** 2026-11-21, dev.53-dev.54, Session 131.

### G372 - Vanilla cloud shadow seam fade must follow whether the LOD seam band is active

**Trigger:** a brightness step across the vanilla/LOD seam under cloud cover when `FarCloudsShadowSeamFade > 0` and
`ChunkMask` (or the seam band) is switched off.

**Trap:** on cached LOD terrain, `vhCloudKeep = 1.0 - vhCloudShadowSeamFade * bandWeight`; when the seam band is inactive,
`bandWeight` is `0`, so LOD keeps 100% cloud shadow depth. Multiplying vanilla cloud shadows unconditionally by
`1 - FarCloudsShadowSeamFade` halved vanilla cloud shadows while LOD kept full strength.

**Safer action:** apply `1 - FarCloudsShadowSeamFade` in `VanillaCloudShadowStrength` only when `SeamBandOwnsPixels` is
true (matching `bandWeight == 1` at the LOD seam), and `1.0` otherwise.

**Found:** 2026-11-21, dev.53-dev.54, Session 131.

### G373 - Calling `GL.GetError()` on every shadow-map build stalls `vh:prepare`

**Trigger:** 1% frame-time lows blamed on `vh:prepare` (+4.5 to +15.8 ms on 40-114 frames/min, even while standing still)
after adding an off-screen GPU render pass in `PrepareFrame()`.

**Trap:** calling `GL.GetError()` right after drawing the 3D LOD shadow map forces a synchronous CPU/GPU pipeline flush on
every rebuild, and a `0.18 deg` sun-angle threshold (`0.999995`) retriggers a full rebuild every ~1.4 seconds even when the
player moves 0 blocks.

**Safer action:** query `GL.GetError()` only on the initial shadow-map build (`LodShadowMapBuilds == 0`) to validate the
shader and FBO, widen the sun threshold to `0.5 deg` (`0.999962`), cull sun-backfacing solid faces in the vertex stage,
and tier outer casters (`> 320` blocks) to L1.

**Found:** 2026-11-21, dev.54-dev.55, Session 131.

### G374 - `chunkopaque.fsh` runs shadow lookups before alpha-test `discard`

**Trigger:** heavy steady-state GPU frame-time increase in dense vanilla forests (e.g. 2.7 ms plains -> 7.2 ms dense forest)
when adding fragment work inside `getBrightnessFromShadowMap()`.

**Trap:** in Vintage Story's `chunkopaque.fsh`, `float b = getBrightnessFromShadowMap();` runs 30 lines before the
alpha-test `discard`. In dense forests, leaf quads stack 5-10 layers deep with 50-70% transparent cutout pixels that all
pay 18 vanilla PCF taps plus injected shadow raymarches before being thrown away.

**Safer action:** because `outColor.a` equals `texColor.a` through `applyFogAndShadowFromBrightness`, inject an identical
early alpha-test `discard` right before `getBrightnessFromShadowMap()` inside `chunkopaque.fsh`'s `main()` (under
`#if NORMALVIEW == 0`, anchored after `void main()` so `fogandlight.fsh`'s own `applyFogAndShadow` helper is never touched).

**Found:** 2026-11-21, dev.54-dev.55, Session 131.

### G375 - Shifting coarse raymarch phase with camera distance creates concentric shadow ribbons; gating 3D shadows by `vhVanillaShadowMatrix` rotates them

**Trigger:** concentric curved shadow bands across sloped terrain and outer mountain shadow cutoffs that rotate when the
camera turns.

**Trap:** starting the coarse height-map march at `max(12.0, 400.0 - vhBoxDist)` slides every geometric step rung smoothly
with camera distance so a single slope moves in and out of coarse height samples, and gating the 3D-map coarse branch by
`vhVanillaShadowMatrix` ties the cutoff to the camera-aligned vanilla shadow frustum.

**Safer action:** use fixed world-anchored step rungs (or a pre-baked world-space horizon map) skipping inner rungs by
integer step index, and never gate the 3D-map shadow path with `vhVanillaShadowMatrix`.

**Found:** 2026-11-21, dev.57-dev.58, Session 132.

### G376 - Gating 3D LOD shadows by `1 - vhVanillaCov` erases distant mountain shadows at ground level

**Trigger:** a large mountain shadow cast from `80..480` blocks away disappears off the ground when the player descends
into it.

**Trap:** vanilla's shadow map covers the receiver (`vhVanillaCov == 1`) at ground level even when the mountain peak
casting the shadow sits far outside vanilla's `ShadowRangeFar`. Multiplying the 3D LOD shadow map by `1 - vhVanillaCov`
erases those mountain shadows on near vanilla terrain.

**Safer action:** keep the 3D LOD shadow map active on near vanilla terrain and offset its light-space depth comparison by
`vhSkipZ = mix(0.0012, max(0.0012, vhVanillaCastReach / 1536.0), vhVanillaCov)` so nearby `<80`m casters stay vanilla's
while `80..480`m mountains cast cleanly down to the player's feet.

**Found:** 2026-11-21, dev.58-dev.59, Session 132.

### G377 - Averaging sharp alpine peaks in `vhShadowHeights` or `lodhorizonshadow` snaps mountain shadows ~100 blocks shorter at the 608m handoff

**Trigger:** crisp twin-peak mountain shadows snap ~100-120 blocks shorter and round into blunt lumps when the peaks move
past the 3D shadow map's 608-block capture radius.

**Trap:** storing `8x8` cell means (`Highest: false`, leaves included) and sampling them with `textureLod` at `512x512`
(`16x16` bilinear averaging) plus a `+7.5`-block ramp shaves ~35-45 vertical blocks off narrow spires — ~90-105 blocks of
missing shadow length at a ~25 deg sun.

**Safer action:** exclude foliage, plants, bushes, snow layers, and naturally grown tree trunks (`treeFellingGroupCode`)
when building coarse `vhShadowHeights`, store the `8x8` maximum solid bare-earth height (`Highest: true`), and sweep the
baked Horizon Mountain Shadow Map at matching `1024x1024` resolution with exact `texelFetch` reads and a `+4`-block
half-cell sun bias.

**Found:** 2026-11-21, dev.59-dev.60, Session 132.

### G378 - Leaving vanilla's `"weather"` ambient and `DropShadowIntensity` active under per-pixel cloud shadows darkens sunlit valleys and washes out mountain shadows in rain

**Trigger:** stepping into a localized vanilla rain shower darkens neighboring sunlit valleys under clear sky and washes
out mountain shadows across `0..viewDistance + 512` blocks.

**Trap:** Vintage Story approximates rain darkening globally by dimming `rgbaAmbientIn` via its `"weather"` modifier and
collapsing `DropShadowIntensity` (which removes the `+22.7%` daylight boost and weakens vanilla shadows plus
`SeamTerrainShadow`) across the entire vanilla draw range and the 512-block LOD steady-light blend.

**Safer action:** whenever per-pixel cloud shadows are active inside patched vanilla world shaders, strip only `"weather"`
from `ambientColor` (`LodSteadyFogColour.WeatherFreeAmbient`, keeping caves, lightning, desert storms, night, and sunset)
and replace rain-collapsed `shadowIntensity` with `SteadyShadowIntensity` on both vanilla and the LOD seam, fading vanilla
shadows per pixel by `(1 - vhSunCloudBlocked)` and letting full per-pixel `FarCloudShadows.Depth` darken only ground
actually under clouds.

**Found:** 2026-11-21, dev.60-dev.61, Session 132.

### G379 - A textured quad's colour word is its texture slot, so colour baked into it is lost

**Trigger:** baking anything into a level-0 quad's colour (depth darkening, a tint) while textures are on.

**Trap:** a packed quad with the textured flag spends word 2 on the block-table slot instead of a colour, and the shader
takes the colour from the table. Depth darkening written there was discarded (2026-09-04), so from then until 0.5.3-dev.63
submerged faces gave up their slot instead, and every lakebed in the seam band drew one flat colour.

**Safer action:** a slot is 12 bits of the 24. Carry the extra value in the spare bits (`LodPackedQuadFormat`: slot 0-11,
water darkening 12-19, leaf shade 20-23) and apply it after the table lookup; keep zero meaning "unchanged".

**Found:** 2026-11-22, dev.63, Session 133.

### G380 - The game dims faces that look into water by 0.67 and lights a bed one level less than its depth

**Trigger:** matching cached ground under water to the game's, or any light model for submerged faces.

**Trap:** with smooth lighting on, `TCTCache.CalcBlockFaceLight` treats a face whose front neighbour is a liquid with light
absorption as occluded, so every corner takes `occ` = 0.67 of its light at any depth. And `ChunkIlluminator` stores a
block's sunlight before its own absorption, so the water block on a bed under d blocks holds sky - (d - 1). A table of
sky - d alone drew lakebeds about a third too bright; a clarity dial had been tuned to cover part of it.

**Safer action:** build the depth factor from both, in the engine's bytes (`LodTerrainRenderer.SubmergedLight`), follow the
client's `smoothShadows`, and leave clarity at 0 unless murkier water is wanted on purpose.

**Found:** 2026-11-22, dev.64, Session 133.

### G381 - Band textures must be sampled as the game samples them, or every block reads as a seam

**Trigger:** changing how the seam band picks, orients, places or filters a ground texture.

**Trap:** four separate differences each showed: a mip level two steps sharper than the atlas's own choice (grainy and
high-contrast), one picture per block where the game picks alternates, turns and grass mirrors by position, plain cube
tops laid upside down, and a tile position from the summed world coordinate, which rounds at large coordinates and skips
texel rows.

**Safer action:** sample ground at `GroundTextureDetail` 0 (the GL mip rule over the same atlas), use the engine's hashes
as transcribed in `lodterrainbody.fsh` and checked against `GameMath` in `BandTextureVariationChecks`, lay each face as
its tesselator does, and place it from the section origin plus the section-local position.

**Found:** 2026-11-21, dev.62, Session 133.

### G382 - At the vanilla edge the game's water overhangs our ground

**Trigger:** comparing cached and vanilla pixels in a `.dlwater capture` near a lake.

**Trap:** the game's water reached about 35 pixels past the game's own lakebed, over ours. A comparison keyed on where
vanilla water starts compared our bed with our bed and found them equal; an earlier one, from screenshots taken at a view
distance other than the one assumed, had the two sides swapped.

**Safer action:** classify each pixel by whether the cached ground pass changed it (`02c` against `04`) and by which
revealage each water layer took (`05a`, `05b`), compare like with like at matched depth, and confirm the view distance from
the capture's `frame.json`.

**Found:** 2026-11-22, dev.64, Session 133.

### G383 - Uber-shader resolve with full-res fallback stalls whole GPU warps in heavy rain

**Trigger:** compiling half-resolution weather upsampling (`traceMode == 2`) in the same shader as `traceVolume()` with a tight alpha-contrast fallback (`0.065`) and depth-mismatch fallback.

**Trap:** every full-resolution pixel allocates the trace shader's worst-case register footprint, and any single pixel in a 32/64-thread warp hitting a rain streak, cloud rim, or foreground foliage silhouette stalls the entire warp into a full 5 km raymarch — making `dl:weather resolve` slower than the half-res trace itself (`0.936 ms` on dev.67, `0.656 ms` on dev.68).

**Safer action:** keep upsampling in a dedicated lightweight shader (`lodweatherresolve.fsh`) with no raymarch code, skip `halfNear`/`halfMiddle` fetches when `weatherBounds` guarantees they are empty, fast-discard guaranteed-empty foreground silhouettes (`< localPrecipitationRadius` and below clouds), and use a 3x3 half-res depth search for rare mid-distance 1-pixel edges.

**Found:** 2026-11-22, dev.68-dev.69, Session 134.

### G384 - Uniform vertical noise scroll animates distant rain curtains in lockstep

**Trigger:** animating distant volumetric rain with a single world-space `fallSeconds * 48.0` vertical offset on high-contrast streak noise.

**Trap:** scrolling one uniform noise field downward at high speed makes the entire distant rain curtain slide in unison like a conveyor belt and adds temporal shimmer to half-resolution upsampling.

**Safer action:** keep distant rain curtains structurally calm with the pre-baked multi-octave 3D volume (clouds still drift overhead and vanilla close-range particles handle falling raindrops) rather than scrolling a single streak sheet uniformly.

**Found:** 2026-11-22, dev.68-dev.69, Session 134.

### G385 - Anything reading cached depth after distant anti-aliasing sees the nudge

**Trigger:** a pass that runs after distant anti-aliasing (the seam fog, at `AfterOIT`) and makes a per-pixel choice from
the scene's depth, such as which surface a fog ray lands on.

**Trap:** distant anti-aliasing nudges cached terrain by a sub-pixel offset every frame and averages only the colour. Along
a tree or ridge, a pixel's depth flips between the tree and what is behind it, the fog over the two differs a lot, and the
edge flickers with the camera still (owner's replay 2026-11-22; gone with `.dltaa nudge 0`). Refusing history by depth to
fix it fails: the nudge alone changes the depth under every edge pixel each frame, so the refusal fires exactly there.

**Safer action:** average the pass over frames with a reprojected memory held to the current frame's neighbourhood, and
no depth rejection (decision 106), as distant anti-aliasing itself learned in 0.4.57. Ask for `.dltaa nudge 0` first to
confirm a new edge flicker has this cause.

**Found:** 2026-11-22, 0.5.3-dev.70-dev.71, Session 135.

### G386 - A step cap sized by the ray's own slope jumps a layer resting on rising ground

**Trigger:** G252's cap on how far a step may descend toward the seam strip, sized by `-rayDirection.y`.

**Trap:** looking uphill along a seam, the ground under the strip rises to meet a nearly level ray far faster than the ray
descends. Steps sized by the ray's slope jumped the 3-block strip, drawing horizontal stripes fixed to the land, arcs and
see-through patches up steep slopes (owner's replay, dev.71). A first theory, the strip's anchor reach (dev.72), was wrong:
widening it only spread the fog and whitened canopies.

**Safer action:** size the cap by the closing rate: the larger of the ray's descent and how fast its height over the strip
fell across the previous step, which costs no extra lookup (dev.73). Reproduce in `scripts/fog-mockup` with ground climbing
along the seam and compare against one-block steps.

**Found:** 2026-11-22, 0.5.3-dev.72-dev.73, Session 135.

### G387 - A thrown-away pixel can cost about what a finished one does

**Trigger:** cutting a pass's work with `discard`, per pixel or for whole tiles, or with an early exit, on the owner's AMD
RX 9070 XT.

**Trap:** the work is not saved. A per-pixel checkerboard discard in the fog march saved nothing (dev.74), discarding whole
8x8-block tiles saved 17% (dev.76), and a resolve that threw every pixel away first thing cost 0.130 ms against 0.111 for
its real work (dev.77 `.dlfog probe empty`), while drawing one pixel cost 0.003 (`probe tiny`). A read with implicit
derivatives (`texture()`) likely keeps discarded pixels running as helpers for their neighbours (inferred).

**Safer action:** do not start pixels that should not be shaded: draw only the tiles that need the pass, as squares a
vertex shader places or collapses (dev.77 march, dev.78 resolve: -39%), and name the level of every read in passes that
discard (`textureLod`, `texelFetch`). Before blaming a pass's work, time it with a one-pixel probe and an all-discard
probe.

**Found:** 2026-11-22 to 2026-11-23, 0.5.3-dev.74-dev.78, Session 135.

### G388 - A march can be bound by its slowest rays, not by how many it marches

**Trigger:** making a raymarch sparser (half its rays a frame) to save time.

**Trap:** on the owner's card the fog march drawn into one pixel cost 0.004 ms, so it had no fixed cost, yet marching half
the rays saved only about 15%. With the step budget at 192/128/64/32 it cost 0.133/0.124/0.099/0.068: the card runs every
foggy ray at once, and the pass lasts as long as the longest chain of dependent steps. Reading the next step's field early
(dev.80) changed nothing measurable and was reverted.

**Safer action:** test with a step-budget probe (`.dlfog steps <n>`) before investing in sparseness, and expect sparseness
to pay more on a weaker card that must queue its rays (unmeasured). Cutting the budget thins the far fog (owner: at 64,
very far seam fog vanished at intermittent spots).

**Found:** 2026-11-23, 0.5.3-dev.77-dev.80, Session 135.

### G389 - Packing a checkerboard half into a narrower target makes each ray dearer

**Trigger:** marching one checkerboard half of the blocks into a half-width target so a sparse frame shades only them.

**Trap:** each group of pixels the card shades together then covers twice the screen, its rays part ways and read memory
further apart. The fog's full march cost 0.227 ms packed (dev.75) against 0.183 unpacked (dev.76) at the same spot.

**Safer action:** keep a pass's rays neighbours: choose whole tiles, not alternate pixels, and draw only those tiles
(G387).

**Found:** 2026-11-22, 0.5.3-dev.75-dev.76, Session 135.

### G390 - A long chat reply is laid out again on every later command

**Trigger:** a chat command that replies with a long report, such as `.dlfog` before dev.71.

**Trap:** every later chat command froze the game 0.1-0.55 s, growing through the session (owner's dev.70 log, timing
matched to the replies). After the replies were shortened his worst frames per minute fell from 300-970 ms to 77-169 ms.

**Safer action:** answer a command in one short line and write the full report to the log.

**Found:** 2026-11-22, 0.5.3-dev.70-dev.71, Session 135.

### G391 - `GL.GetFloat` with an array needs a library the mod does not reference

**Trigger:** saving the clear colour with `GL.GetFloat(GetPName.ColorClearValue, float[])` to clear a target and put it back.

**Trap:** overload resolution pulls in OpenTK.Mathematics (`Vector2`, `Matrix4` overloads), which the mod does not
reference: the build fails with CS0012.

**Safer action:** clear one attachment directly with `GL.ClearBuffer(ClearBuffer.Color, 0, values)` from a reused array;
it leaves the game's clear colour alone, so nothing needs saving.

**Found:** 2026-11-22, 0.5.3-dev.76, Session 135.

### G392 - The game decides weather events with the climate as it is now

**Trigger:** deciding where the game has a thunderstorm, or any weather event, from the far weather field.

**Trap:** the game weighs events and stops them with `climateCond` read as now values: `Rainfall` there is the rain
falling now (`rainCloudness - 0.5`), not the yearly rainfall, and `Temperature` includes season and hour. The field holds
the land's yearly mean temperature, so a summer storm the game was throwing bolts from was judged too cold and every stroke
dropped (owner, dev.82: test strokes lit, natural storms never flashed).

**Safer action:** where the client holds the region, take the game's own event and trust its temperature check; elsewhere
weigh events by the field's falling rain. Log why strokes are dropped, so the next test settles it.

**Found:** 2026-11-23, 0.5.3-dev.82-dev.83, Session 136.

### G393 - A lower pitch makes a sound longer

**Trigger:** varying thunder by playing a recording at a lower pitch, more than once over.

**Trap:** pitch is playback speed. dev.86 stacked a deeper treatment, deepening with distance and a wider random spread,
down to a third of the speed: claps three times as long as their recording, far longer than their flash (owner).

**Safer action:** floor the combined pitch (0.72 since dev.87) and keep long recordings for the cases that suit them.

**Found:** 2026-11-23, 0.5.3-dev.86-dev.87, Session 136.

### G394 - The game's cloud colour is one value per 50-block tile

**Trigger:** lighting clouds by changing `cloudmap.fsh`, the game's cloud colour pass.

**Trap:** it writes one pixel per cloud tile and the cloud march reads that colour whole across the tile, so a flash showed
as a patchwork of lit squares (owner's 12:53 replay).

**Safer action:** light per sample in our ordered weather pass, which draws the clouds whenever it is on; give the game's
pass flashes only while ours does not draw.

**Found:** 2026-11-23, 0.5.3-dev.82-dev.84, Session 136.

### G395 - Light centred on the cloud base draws a slab, not a cloud

**Trigger:** lighting a flash by horizontal distance and fading it with height above the cloud base.

**Trap:** the bright layer is the thin underside; from the side the flash read as a flat strip with the cloud above it dark
(owner's 15:11 replay).

**Safer action:** place the flash inside the cloud (120 blocks above the cloud level) and light by 3D distance, a little
taller than wide, with a glow that fades through the whole cloud.

**Found:** 2026-11-23, 0.5.3-dev.88-dev.89, Session 136.

### G396 - The patched vanilla shaders get the land height map only while sun shadows draw

**Trigger:** reading `vhShadowHeights` in the vanilla world shaders for anything but sun shadows.

**Trap:** `BindVanillaWorldShadows` returns before binding it when no sun shadow is active, which is all night, and by day
with terrain shadows off it binds a stand-in texture. Lightning, which matters at night, would read whatever was bound.

**Safer action:** bind the map, `vhCameraY` and the wrap, span and reach yourself when you need them, and keep the real map
in the late binding while you do (`vanillaBoltShadows`).

**Found:** 2026-11-23, 0.5.3-dev.91, Session 136.

### G397 - A vanilla pixel is already its texture times its light

**Trigger:** adding light to vanilla terrain inside `applyFogAndShadow*`, where `rgbaPixel` is the lit colour.

**Trap:** adding a fixed amount ignores the surface's colour; multiplying barely shows at night, where the light is small.
Neither matches distant terrain, which adds `albedo * glow`, so the handoff would show an edge.

**Safer action:** divide by distant terrain's light at the seam (`1.05 * sunLightLevel * ambient * brightness floor`,
`GroundFlashPerLight`) to get the texture back, then add as distant terrain does. Exact for sky-lit ground; under lamps it
underestimates.

**Found:** 2026-11-23, 0.5.3-dev.90, Session 136.

### G398 - Reading a replay offline: seekable, whole-frame, visible pane

**Trigger:** checking the owner's ReLive replays in the browser pane.

**Trap:** Python's `http.server` has no range requests, so the video cannot seek and stays on its first frame; a hidden pane
throttles playback to a trickle of frames; and sampling only part of each frame missed dark clouds and their flashes, which
I then reported as a clear sky (owner corrected it).

**Safer action:** serve the folder with a small range-request server, seek frame by frame, measure the whole frame and
local cells for jumps, and look at the frames before describing a scene.

**Found:** 2026-11-23, Session 136.

### G399 - Ambient modifiers blend in the order they were added

**Trigger:** adding an `AmbientModifier` of our own to `capi.Ambient.CurrentModifiers`.

**Trap:** `UpdateAmbient` blends each in insertion order; one added before the game's night or weather modifiers is pulled
back by them.

**Safer action:** add it once the world is up and check every few seconds that it is still last (`IndexOfKey`); remove and
re-add it if not. Name it outside `LodSteadyFogColour.LocalModifiers` when distant terrain and the seam fog should take it.

**Found:** 2026-11-23, 0.5.3-dev.86, Session 136.

### G400 - The game's survival assets load in the `game` domain

**Trigger:** checking that a game sound or file exists before using it, such as `sounds/weather/lightning-distant.ogg`.

**Trap:** the file is under `assets/survival/`, not `assets/game/`, though the game asks for it as `game:`; a check looking
only in `assets/game` fails.

**Safer action:** look in both folders.

**Found:** 2026-11-23, 0.5.3-dev.85, Session 136.

### G401 - A comment inside a patcher's shader constant breaks `vanilla-shadow-check.py`

**Trigger:** writing `//` comments between the quoted parts of `FragmentHelpers` or another constant the script reads.

**Trap:** the script pulls the constants out of `VanillaShadowShaderPatcher.cs` with a pattern that expects only quoted
parts joined by `+`; it fails to extract them. A `const string` cannot take an interpolated number either (CS0133).

**Safer action:** put the explanation on the member's doc comment, write numbers literally and tie them to their C#
constant with a check. When the patcher gains a line, mirror it in the script.

**Found:** 2026-11-23, 0.5.3-dev.90, Session 136.

### G402 - Omitting a sampler from `ApplyFrameUniforms` lets vanilla world shaders clobber Pass 1

**Trigger:** binding a terrain sampler only in `RebindOwnSamplers` while Pass 1 draws after `ApplyFrameUniforms` alone.

**Trap:** `VanillaShadowShaderPatcher` binds its injected samplers onto texture units `10..15` during vanilla opaque
rendering (`0.37`), putting `vhCloudShadowBounds` (`weatherBoundsTexture`, `.r <= 0.0`) on unit `10`
(`LodTerrainSamplerLayout.VanillaWaterDepth`). From `0.5.2-dev.26` through `dev.92`, `packedProg` never called
`RebindOwnSamplers`, so `vhExactWaterDepth` stayed `0`. In `dev.93`, Pass 2 called `RebindOwnSamplers` and latched
`vhExactWaterDepth = 1` on both packed shaders; Pass 1's `ApplyFrameUniforms` did not call `BindExactWaterDepth`, so
every subsequent frame read `<= 0.0` from unit 10 and painted all dry opaque LOD terrain flat `waterMurkColor * 0.4` with
fog stripped.

**Safer action:** bind every sampler a terrain shader can read inside `ApplyFrameUniforms` as well as `RebindOwnSamplers`,
and restore `viewDistance` and `playerpos` after `ShaderProgramBase.Use()` on Pass 2 paths that skip `ApplyFrameUniforms`.
Pinned in `WaterDepthPassChecks`.

**Found:** 2026-11-23, 0.5.3-dev.93-dev.94, Session 137.

### G403 - Filtering a vanilla-only water depth snapshot across the vanilla-to-LOD water edge opens a braided murk seam

**Trigger:** enabling `vhExactWaterDepth` on packed terrain while `vhVanillaWaterDepthAt()` bilinearly filters the
vanilla-only quarter snapshot `vanillaWaterDepth`.

**Trap:** at the vanilla-to-LOD water chunk boundary, `vanillaWaterDepth` drops sharply from water depth to `1.0` on the
cached side while `vhCachedWaterDepth` is `1.0` on the vanilla side. Bilinearly filtering `vanillaWaterDepth` alone blends
real water depth with `1.0` across the outer half of each boundary quarter texel, pushing `linearDepth` behind the LOD
lakebed. Combined with `vhUnderwaterMurkiness()`'s `max(d0, d(y+3))`, that strips underwater murk in a bright braided
4x4-stepped double line right along the water seam (owner screenshot on `dev.94`).

**Safer action:** whenever any texel in the 2x2 `vanillaWaterDepth` footprint holds water (`d < 1.0`), sample the engine's
combined, hole-repaired `liquidDepth` instead so both sides of the water boundary filter continuously. Dry land and distant
cached shores (`d == 1.0`) skip that read and keep exact full-resolution cached water depth. Pinned in `WaterDepthPassChecks`.

**Found:** 2026-11-23, 0.5.3-dev.94-dev.95, Session 137.

### G404 - A bolt drawn from the cloud level, after the transparent pass, shows through its own cloud

**Trigger:** drawing a lightning bolt (or any additive light) from the game's cloud level down, after the transparent
pass, depth-tested against the scene only.

**Trap:** clouds write no depth, so nothing of the cloud ever hides it, and the game draws each cloud tile's underside
`(-12.5 - 0.05 * height - 25 * undulate)` blocks from the cloud level (`cloudmap.fsh`, `lo`), 12-60 blocks below it. The
bolt's top end showed inside the cloud body, about 10 pixels above the lit underside at 1.5 km, and from a low angle the
whole bolt stood in front of the cloud's near face, beside the lit patch (owner's 18:53 and 18:58 shots, dev.97).

**Safer action:** dim the bolt by the cloud between the camera and each pixel, measured as the cloud pass measures it
(`lodlightningbolt.fsh` `cloudDepthTo`: cover times path through each tile's slab, in tiles, `exp(-depth)`), from the
cloud map the cloud pass drew this frame. Check with `scripts/lightning-bolt-cloud-check.py` on both games. Never place
light at "the cloud level" and expect it on the underside: read the tile's own `b`.

**Found:** 2026-11-23, 0.5.3-dev.97-dev.98, Session 138.

### G405 - A wide glow centred on a source peaks where the lit cloud is thickest, not at the source

**Trigger:** lighting a cloud from a point with a soft glow that reaches hundreds of blocks, and expecting the brightest
spot on screen to be over the point.

**Trap:** every cloud sample is lit by its distance alone, and what the eye sees is light times cloud. Over a flat top the
peak follows the cloud's thickness: in the owner's 18:42 shot it sat about 60 pixels beside the bolt although the glow's
centre was uploaded at exactly the bolt's x and z. At the moment of the strike the glow is also flattened by its 2.0 cap,
so nothing inside it can stand out.

**Safer action:** give the spot that must read as the source a small, bright core of its own, added after the glow's cap
(`vhFlashCore`, a ball half the flash's radius at 1.5 times its light). Before blaming placement, check the uploaded centre
against the source; it was right here.

**Found:** 2026-11-23, 0.5.3-dev.96-dev.97, Session 138.

### G406 - A light tied to a flicker ends before the thing that casts it

**Trigger:** lighting a cloud (or ground, or sky) from a short pulse while something drawn from the same event lasts longer.

**Trap:** a stroke's last pulse lights the cloud for 0.06-0.16 s while its bolt shows for 0.38 s, so the cloud was black for
about a quarter of a second under a still-visible bolt (owner's 18:12 replay: sky back to 1.3 of 255 at 12.52 s, bolt pixels
until 12.62 s).

**Safer action:** light from the longest-lived visible part: the last pulse of a bolting stroke takes the bolt's light
(`StormLightning.CloudLight`), checked over the bolt's whole life in `StormLightningChecks`. Measure a replay frame by frame
(G398) instead of judging timing from a still.

**Found:** 2026-11-23, 0.5.3-dev.96, Session 138.

### G407 - A pass laid over the scene after the clouds shows through them

**Trigger:** any pass composited after the ordered cloud pass (`AfterOIT`) and depth-tested against the scene only: the
seam fog, lightning bolts, rain shafts.

**Trap:** clouds write no depth, so nothing tells the pass a cloud stands in front of it. From the ground it rarely shows,
since no cloud lies between a camera under the clouds and things near the ground; from above the clouds the seam fog's band
was drawn over the cloud tops (owner's 19:30-19:32 shots, dev.98), as our bolts were through their cloud (G404).

**Safer action:** measure the cloud between the camera and the pass's own point from the cloud map the cloud pass drew this
frame (`CloudMapThisFrame`), as the cloud pass measures it, and multiply by `exp(-depth)`; clip the ray to the slab heights
first so a camera under the clouds does no work. Check with `scripts/seam-fog-cloud-check.py` or
`scripts/lightning-bolt-cloud-check.py`.

**Found:** 2026-11-23, 0.5.3-dev.99, Session 139.

### G408 - A medium lit from its own inputs glows beside ground lit from the scene's

**Trigger:** lighting a volume (fog, mist, a curtain) with its own sun and sky terms while cached terrain takes cloud
shadows, the cloud shadow depth and mountain shadows.

**Trap:** under an overcast sky the land loses most of its direct light and the volume does not, so it reads as glowing
("supernaturally bright", owner's 19:50 shot, dev.99). The seam fog shaded itself toward the sun through its own density
but never asked whether cloud or rock stood in the way.

**Safer action:** give the volume the ground's shade from the same inputs terrain reads (`vhFogTerrainShade`: projected
cloud shadow, horizon mountain shadow, the darker winning), once per pixel at the medium's weighted depth, behind a dial
whose 0 skips it. A fog shader's texture reads must name their level (G387).

**Found:** 2026-11-23, 0.5.3-dev.100, Session 139.

### G409 - A stepped march that counts whole samples steps as a slab's edge crosses them

**Trigger:** integrating cloud (or any layer) along a ray at a fixed step and adding a whole step whenever the sample's
midpoint is inside the layer.

**Trap:** a 75-block layer at 16-block steps counts four or five steps by where its edges fall: 0.287 against an exact 0.223,
and the answer jumps as the camera moves up or down.

**Safer action:** add each step's exact share inside the layer in height (`clamp((min(high, top) - max(low, base)) /
(high - low), 0, 1)`), as both cloud marches do since dev.99; check against an exact `exp(-cover * path / tile)`.

**Found:** 2026-11-23, 0.5.3-dev.99, Session 139.

### G410 - Renaming a settings-window switch renames its `.dlset` command

**Trigger:** shortening or rewording a General switch's title.

**Trap:** `.dlset` names each window row by its title's slug (`SettingSlug`), so "Vanilla and LOD Seam Blending" answered to
`vanilla-and-lod-seam-blending` and "Seam Blending" now answers to `seam-blending`; any note, chat habit or script using the
old name stops working without an error of its own (dev.101 shortened four names).

**Safer action:** say the new command name when a title changes, and grep the README and notes for the old slug. A row's
`Key` is stable and also accepted.

**Found:** 2026-11-23, 0.5.3-dev.101, Session 140.

### G411 - Omitting `lodownershiptest.fsh` in a `GL_EQUAL` color pass causes vanilla/LOD seam Z-fighting

**Trigger:** trying to unlock hardware Early-Z on `lodterrainpacked` by creating a zero-discard `GL_EQUAL` color
variant (`lodterrainpackedprepassed`) that assumes `lodterrainpackeddepth` already rejected owned pixels.

**Trap:** on coplanar vanilla/LOD seam faces, `lodterrainpackeddepth` discards owned LOD pixels, leaving `Z_vanilla`
in the depth buffer. Without `lodownershiptest.fsh`, `GL_EQUAL` passes against `Z_vanilla` on the color pass, so LOD
fragments overwrite live vanilla terrain and produce striped Z-fighting across the seam (and on RDNA 4 only saved
`0.022 ms`).

**Safer action:** never omit `lodownershiptest.fsh` on any batch that can overlap vanilla chunks. Instead, separate
sections that are provably outside the readiness mask and seam band into `OuterCutout` (`VH_NO_SEAM`) or `PureSolid`
(`VH_PURE_SOLID` + `VH_NO_SEAM`) tiers (decision 118).

**Found:** 2026-11-24, 0.5.3-dev.103 (reverted in dev.104), Session 141.

### G412 - Bounding-square checks on `readiness` / `seamField` misclassify most of L0 as seam-active

**Trigger:** deciding whether a section can use `OuterCutout` or `PureSolid` by testing only whether its chunk/cell
range overlaps the rectangular `[MinCellX..MinCellX+WidthCells] x [MinCellZ..MinCellZ+DepthCells]` window of
`VanillaReadinessMask` and `VanillaSeamDistanceField`.

**Trap:** vanilla's loaded footprint and seam band are roughly circular inside a much larger axis-aligned bounding
square. In `dev.105`, bounding-square overlap forced 3,148 of 3,788 L0 commands (`83%`) and corner L1+ sections onto
the heavy seam-band shader even though every cell in those sections had zero ownership and `bandWeight == 0`.

**Safer action:** query actual per-cell occupancy via `VanillaReadinessMask.HasReadyInWindow` (O(1) per-column ready
counters, +/-1 chunk wall margin) and `VanillaSeamDistanceField.HasCellBelow` with `ActiveSeamCellLimit()` (`dev.106`
jumped outer-L0 commands `640 -> 1,552`).

**Found:** 2026-11-24, 0.5.3-dev.105–dev.106, Session 141.

### G413 - Vintage Story's shader sampler scanner ignores `uniform sampler3D`

**Trigger:** adding a `uniform sampler3D` (such as `vhNoiseLut3d`) to `LodTerrainSamplerLayout.Bindings` and expecting
`ShaderProgramBase.textureLocations` / `uniformLocations` to track and bind it.

**Trap:** Vintage Story's `ShaderProgram.collectTextureNames()` only matches 2D and 2D-shadow samplers, so a `sampler3D`
is absent from `textureLocations` (throwing `KeyNotFoundException` in `TerrainSamplerChecks` and risking silent unit 0
reads if bound only through `uniformLocations`).

**Safer action:** reserve a unit above all 2D entries in `LodTerrainSamplerLayout` (e.g., `NoiseLut3d = 27`), keep it
out of `Bindings`, resolve its location once per compiled `ProgramId` via `GL.GetUniformLocation` (cleared in
`LoadShader()`), and bind via `GL.Uniform1` + `GL.ActiveTexture` + `GL.BindTexture(TextureTarget.Texture3D, ...)`
while saving and restoring `ActiveTexture` (decision 119).

**Found:** 2026-11-24, 0.5.3-dev.107, Session 141.

### G414 - Moving `floor(terrainPos)` / `floor(yLevel)` into packed fragment tinting reintroduces NVIDIA grass flicker, and `1/32` slack fails on walls at 512k+

**Trigger:** moving vertex-stage climate/seasonal tinting into `lodsurfacecolor.fsh` (`0.5.3-dev.57`) and flooring raw interpolated `terrainPos` / `yLevel`, producing an NVIDIA-only two-tone "z-fighting" shimmer exclusively on flat cached grass blocks (stopped by `.dltint leaves off`).

**Trap:** G300 applies to every fragment-stage `floor()` on a face-constant coordinate, not just seam speckle. On flat grass tops at integer `y`, NVIDIA's sub-ULP low interpolation flips `floor(terrainPos).y` between `y - 1` and `y`, causing ~45–50% of meadow grass blocks to flip between discrete `grasstint.png` seasonal rows pixel-by-pixel (green vs rust-brown in autumn) and shifting `vhRainY` near sea level. Meanwhile, on vertical X/Z walls at typical `512,000+` world coordinates, 1 ULP of float32 (`0.0625`–`0.125`) exceeds `MASK_PLANE_SLACK` (`0.03125`), so `1/32` slack cannot snap summed `terrainPos.x/z`.

**Safer action:** snap horizontal `y` with `vhSnapPlane()` (`0.03125` slack so half-block slabs and quarter-block mats stay in their own block), snap vertical wall normal axes (`vhFaceAxis == 2` / `3`, or `abs(normal.x/z) > 0.5` on `VH_PURE_SOLID`) with `floor(coord + 0.5)`, and snap `sectionLocal.y` onto 32-block planes in `lodownershiptest.fsh`. Keep `TerrainSamplerChecks` rejecting unsnapped `floor(yLevel)` / `floor(terrainPos)` in `lodsurfacecolor.fsh`.

**Found:** 2026-11-24, 0.5.3-dev.107 (fixed in dev.108), Session 142.

### G415 - Terrain-shadow early-out must include shadow face contrast or away-facing walls brighten in shadow

**Trigger:** multiplying terrain shadow brightness `(1.0 - vhHillDark)` by a per-face sky-dome contrast factor `vhFaceFactor` (`< 1.0` on vertical walls) while keeping the pre-trace early-out as `1.0 - vhDirect * vhShadowFade < shade`.

**Trap:** an away-facing side wall already starts at `shade = 0.45`. With `vhDirect = 0.50`, `1.0 - 0.50 = 0.50` fails `< 0.45`, so the wall skips terrain shadow raymarching and stays at `0.45` while a top face in the same mountain shadow clamps to `0.50` (or darker when `vhDirect = 0.60` gives `0.40` on tops vs `0.45` on walls!).

**Safer action:** multiply the early-out bound by `vhFaceFactor` in both `lodsurfacefinish.fsh` and `VanillaShadowShaderPatcher.cs`: `(1.0 - vhDirect * vhShadowFade) * vhFaceFactor < shade`. Keep the away-wall early-out pixel test in `scripts/vanilla-shadow-check.py`.

**Found:** 2026-11-24, 0.5.3-dev.109, Session 143.

### G416 - `api.Gui.LoadSvg` / `LoadSvgWithPadding` with `color: null` swaps red and blue channels

**Trigger:** loading a colored SVG icon (such as `threshold-rain.svg` with `fill="#63c4f2"`) via `api.Gui.LoadSvgWithPadding(..., color: null)`.

**Trap:** Vintage Story's `SvgLoader.rasterizeSvg` swaps R and B bytes when `color` is `null` so `DrawSvg` can composite into Cairo's BGRA surfaces, and `LoadSvg` then uploads that same BGRA buffer with `GL_RGBA`. Blue `#63c4f2` therefore renders as yellow/gold `#f2c463` on screen.

**Safer action:** always pass an explicit `ColorUtil.ToRgba(a, r, g, b)` tint to `LoadSvg` / `LoadSvgWithPadding` for colored icons; the `color.HasValue` branch writes `[R, G, B, A]` directly from `ColorUtil.ToRGBABytes` without swapping channels.

**Found:** 2026-11-24, 0.5.3-dev.110, Session 143.

### G417 - Raw angle brackets (`<placeholder>` or bare `>`) in chat replies, `/help`, or VTML tooltips freeze chat redraws

**Trigger:** emitting unescaped `<name>`, `<value>`, or `Settings > Landscapes` in chat replies, command help text, or VTML `GuiElementHoverText` tooltips (discovered live when `.dlset` permanently broke chat redraws for the session).

**Trap:** Vintage Story parses chat lines and hover text through `VtmlParser.Tokenize("<font>" + text + "</font>")`. Unmatched `<...>` tags or bare `>` malform the VTML stream and wedge subsequent chat widget updates for the rest of the session.

**Safer action:** use `[...]` for command placeholders, escape literal `&`, `<`, `>` in dynamic chat output via `EscapeChatVtml` and in static VTML tooltips via `&gt;`, keep bare `.dlset` chat replies to 1 line (full table in `client-main.log`), and rely on `StaticAssetChecks`'s `VtmlParser.Tokenize` scan across `VintageHorizons/src`.

**Found:** 2026-12-01, 0.5.4-dev.7 (fixed in dev.8), Session 144.

### G418 - Ordered-weather `weatherGroups` skipping must snap outward to the active quadratic step lattice

**Trigger:** terminating or restarting `marchFallGroups` at raw wet/dry 8x8 group boundaries or at `cloudFrom` while skipping empty sky space.

**Trap:** shifting step boundaries changes sample midpoints and `dt`, producing subtle OIT alpha mismatches at group edges and where a pre-cloud march hands off to a wet cloud tile across `cloudFrom`.

**Safer action:** snap every wet group's `[p0, p1]` outward onto the active quadratic lattice (`fallLatticeT` / `fallLatticeIndex`) before merging contiguous runs, carry any step straddling `cloudFrom` into `outPendingFrom`/`outPendingTo` when `deferEnd` is true, and verify `[0.0]` delta across all 6 OIT attachments in `scripts/rain-curtain-check.py`.

**Found:** 2026-12-01, 0.5.4-dev.10 (updated to `10*k + 0.25*k^2` in dev.18), Session 144.

### G419 - `ZstdNative` exposes no free function, and `Lazy<bool>` caches JIT load exceptions if not wrapped

**Trigger:** storing `ZstdNative.ZSTD_createCCtx()` / `ZSTD_createDCtx()` handles in `[ThreadStatic]` fields or invoking native methods directly inside a `Lazy<bool>` factory.

**Trap:** Vintage Story's `Vintagestory.Common.Convert.ZstdNative` does not expose `ZSTD_freeCCtx`/`ZSTD_freeDCtx`, so `[ThreadStatic]` contexts leak whenever worker threads restart across world reloads. Calling a method that references `ZstdNative` directly inside `Lazy<bool>` also lets a JIT-time `TypeLoadException` or `MissingMethodException` escape instead of cleanly caching `Available = false`; on Windows, `GameAssemblies.cs` must also probe `Lib/libzstd.dll` (`.dll`, not only `.so`) for `VintageHorizons.Checks`.

**Safer action:** pool native Zstd contexts in static `ConcurrentBag`s gated by fixed-capacity `SemaphoreSlim`s (releasing the gate if `ZSTD_create*Ctx` returns null), wrap the startup self-test probe in an outer `try/catch` lambda calling `[MethodImpl(MethodImplOptions.NoInlining)]` native helpers, and cap retained per-thread scratch arrays at `256 KiB` (`LodZstdCodec.cs`).

**Found:** 2026-12-01, 0.5.4-dev.11, Session 144.

### G420 - Never delete format-5 cache rows on codec unavailability or OOM, and enforce reader limits on write

**Trigger:** treating every `Deserialize` failure identically in `LodStore.LoadSection` or writing a synthetic hyper-repetitive section whose Zstd compression ratio exceeds the reader's `ExceedsDecompressionRatio` safety cap.

**Trap:** `LoadSection` deletes corrupt rows and `LodAssistBlobReader` issues a non-retryable `TerminalRefusal`. Collapsing `!LodZstdCodec.Available` or `OutOfMemoryException` into "corrupt" would wipe valid cached terrain; failing to run the exact same `ExceedsDecompressionRatio` check in the format-5 writer causes a save-delete-recapture loop on extreme synthetic sections.

**Safer action:** keep codec unavailability, OOM (`DecoderFallbackException`-only catch on UTF-8 decoding), and confirmed format corruption as distinct outcomes so valid rows are skipped/retried rather than deleted, run `ExceedsDecompressionRatio` on write with automatic fallback to format 4, validate single-frame RFC 8878 headers (`IsSingleZstdFrame`) before decompressing, and preserve the literal `store.SaveBatch(batch)` call site pinned by `StaticAssetChecks`.

**Found:** 2026-12-01, 0.5.4-dev.11, Session 144.

### G421 - Independent multi-pass `L0`/`L1` selection for the 3D LOD shadow map leaves holes under straddling `L1` sections

**Trigger:** drawing `L0` sections inside the 3D shadow box first and then suppressing any `L1` section that overlaps at least one drawn `L0`.

**Trap:** when an `L1` section straddles the shadow box boundary or has partial `L0` residency (e.g., 1 inner `L0` drawn, 1–3 outer `L0` siblings missing or unmeshed), suppressing the parent `L1` leaves uncovered shadow holes over the remaining 1–3 quadrants; conversely, drawing the `L1` unconditionally double-covers the drawn `L0` quadrant with coarser geometry.

**Safer action:** select shadow casters top-down per `L2` subtree via `LodShadowMap.SelectSections<TSink>` with side-effect-free `CanAdd`, 16-bit `CanAddClusterMask` occupancy staging, and `unresolvedSubCells` propagation (decision 124) so every covered sub-cell has exact 1x shadow coverage.

**Found:** 2026-12-02, 0.5.4-dev.18, Session 144.

### G422 - Step-aware mip bias on volumetric rain curtains worsens radial banding and washes out vertical streaks

**Trigger:** attempting to hide concentric step-lattice rings in heavy distant rain by biasing the 3D rain curtain texture's LOD with march step length `dt`.

**Trap:** real OpenGL probing on RX 9070 XT proved step-aware mip bias increased storm-front radial peak-to-peak ripple (`0.01565 -> 0.0235`) and crushed vertical rain streak RMS contrast down to `40.8%` inside storms.

**Safer action:** keep the deterministic quadratic lattice without screen-space dither (G348) or step-aware mip bias, and refine the lattice spacing (`10.0*k + 0.25*k^2`, `s < 144`; `storm_front_radial_p2p` `0.01565 -> 0.00362` in `scripts/rain-curtain-check.py`, decision 123).

**Found:** 2026-12-02, 0.5.4-dev.18, Session 144.

### G423 - Upper mountain domes lose shadow past `400..480 m` if horizon `G` keeps the `+4` bias or omits far away-wall self-shadowing (and avoid reversed GLSL `smoothstep`)

**Trigger:** handing off from the 3D shadow map to the `RG16` Horizon Shadow Map across `400..480 m` while `lodhorizonshadow.fsh` applies the `+4.0` block half-cell climb bias to `G` (`fullCeil`), `lodsurfacefinish.fsh` ramps `(G - (y + 1.0)) / 4.0`, and vertical walls turned away from the sun rely only on the 2D height field.

**Trap:** near a convex mountain summit under a `35°–50°` sun, the `+4.0` bias lowers `G` by `4 * vhSunRise`, and a summit-adjacent away-facing cliff has no higher 8-block cell behind it in the 2D height map — causing the upper 20–40 blocks of a shadowed mountain to pop bright past `400..480 m` while lower slopes stay dark. Two implementation traps also bite here: (1) GLSL `smoothstep(0.0, -0.05, dot(normal, vhSun))` is **undefined behavior** (`edge0 >= edge1`) — always write `smoothstep(0.0, 0.05, -dot(normal, vhSun))`; (2) adding `vhWallShadow` outside `mix(..., vhHorizonFullShadow, f)` or scaling by `f` creates a bright midpoint dip at `f = 0.5` when `vhShadow3d = 1` and `vhHorizonFullShadow = 0` — combine it at the far endpoint `mix(max(vhShadowed, vhShadow3d), max(vhHorizonFullShadow, vhWallShadow), vhHorizonBoxFade)`.

**Safer action:** keep `+4.0` bias exclusively on `R` (`farCeil`, `t >= 48`) with independent `384.0` climb caps so `G >= R` everywhere, sweep `G` with unbiased `climbFull = vhSunRise * t` (`t >= 8`), use `(G - (y + 0.5)) / 3.0` consistently across LOD/vanilla/seam fog, and blend `vhWallShadow` at the far endpoint of `vhHorizonBoxFade` (decision 125; pinned in `scripts/rain-curtain-check.py` and `TerrainShadowChecks.cs`).

**Found:** 2026-12-02, 0.5.4-dev.16–dev.19, Session 144.

### G424 - Vanilla `edgeOnly` chunk re-tesselation splits centre and edge draw spheres on sloped/treed hillsides

**Trigger:** running at zero overlap (`OverlapMarginBlocks = 0`) when Vintage Story performs an `edgeOnly` re-tesselation (`skipChunkCenter = true`) on a chunk sitting on a sloped or tree-covered hillside.

**Trap:** `ChunkTesselator` resets `xMin..zMax` to `32/0` on `edgeOnly` builds, leaving `centerParts = null` and writing a shell-only `boundingSphere`. `ChunkRenderer.AddTesselatedChunk` keeps `centerModelPoolLocations` on its earlier sphere while assigning the shell-only sphere to `edgeModelPoolLocations`. Because `ModelDataPoolLocation.IsVisible` range-culls each pool location independently, the 1-block outer shell can cull before the 30×30×30 centre, opening a 1-block L-shaped hole to the sky whenever our ownership check inspects only `Center[0]` or falls through to permissive `ColumnCertainlyNotDrawn`. Furthermore, `MergeIfEqual` runs on the tessellation thread: toggling the patch between prefix and postfix without a `MergeState.Captured` flag can overwrite a live queued mesh's `boundingSphere` with zero, and sphere-union math must match `Plane.AABBisOutside`'s exact float32 `radius / 1.7320508f` half-extent decoding.

**Safer action:** keep `VanillaChunkBoundsPatch` unifying centre/edge bounds across `AddTesselatedChunk` and all 3 `MergeIfEqual` orders (`MergeState.Captured` + float32 `PlaneSqrt3F` / `MathF.BitIncrement` enclosure), scan every non-hidden recognized-LOD location across both `Center` and `Edge` via tri-state `ReadDrawBounds` (`Unavailable | Exact | Split`), deny `Split` cells outright without falling through to `ColumnCertainlyNotDrawn`, require `LodLevel 1` in `DrawsGround` when present, and refresh committed cells on the same frame via `RefreshUploadedReadinessCells` at `Before/0.994` (decision 126).

**Found:** 2026-12-02, 0.5.4-dev.19 (fixed in dev.20), Session 145.

### G425 - Hillside `y = 32k` chunk-plane ambiguity (`edgeY`) and `CanSkipSectionByPublishedMask` air-cell / `±1` halo invariants

**Trigger:** omitting the vertical `edgeY` plane check in `lodownershiptest.fsh`, or guarding whole-section CPU skipping (`CanSkipSectionByPublishedMask`) without matching the shader's exact `±1 X/Z` halo and air-cell rules.

**Trap:** (1) On a hillside, a top face at `y = 32k` belongs to block `32k - 1` (`cellY - 1`) but `floor(y / 32.0)` files it in `cellY` (uphill terrain with its own closer draw sphere); discarding it on `cellY` alone opens a horizontal seam slit when `cellY - 1` is not owned. (2) On the CPU skip path, checking only `[-1, edgeCells - 1]` misses east/south walls at `sectionLocal == 64*step` that query `base + edgeCells`, while checking only `mask.IsReady(cell)` across every `cy` rejects every real terrain column that has air chunks above the surface (`VanillaReady && IsMaskExcluded`, which never own a ground texel), silently turning off `WholeMeshSkip` everywhere.

**Safer action:** run the `edgeY` (`cellY - 1`) 8-cell corner check in `lodownershiptest.fsh` for ground only (`ownershipBand != 1`, keeping water semantics intact), and in `CanSkipSectionByPublishedMask` check `[baseX - 1 .. baseX + edgeCells]` × `[baseZ - 1 .. baseZ + edgeCells]` across all `cy` accepting `mask.IsReady(cell) || (readiness.State(cell) == VanillaReadinessState.VanillaReady && readiness.IsMaskExcluded(cell))`.

**Found:** 2026-12-02, 0.5.4-dev.20, Session 145.

### G426 - A block vanilla draws see-through shows the cache's hollow inside across the chunk hand-over

**Trigger:** vanilla glacier ice (or any block vanilla draws see-through) at the edge of the vanilla-owned area.

**Trap:** cached faces between two solid cells are never meshed, and vanilla hides cached terrain per 32-block
chunk. Where vanilla draws the ice and the next chunk is cached, the eye passes through vanilla's ice into the
cached chunk's inside, which has no faces, and sees far ground or sky (owner's clip, 2026-12-02).

**Safer action:** at level 0, a cached cell keeps its face on a 32-block chunk plane when the cell beyond is a
block vanilla draws see-through (`LodMesher.SeeThroughAtSeam`, `SectionSnapshot.PaletteSeeThroughInVanilla`,
decision 129): walls on X/Z planes, tops and floors on Y planes, and lids inside one run crossing a Y plane, since
capture merges identical blocks across it. Check with `GlacierSeamChecks` and price with `glacierfield`.

**Found:** 2026-12-02, 0.5.4-dev.22, Session 146 (fixed in dev.23).

### G427 - Texture collection bakes a wildcard texture into one base plus alternates

**Trigger:** choosing blocks by their textures, for example a mod's block wearing the game's `glacier*`.

**Trap:** the game bakes a block's texture dictionary in place: `glacier*` becomes `glacier1` with the other three
as alternates. A rule that passes on the block definition (`IsBasic()`, or one shared base path) fails on the live
block, and a check built from the unbaked form passes anyway. Dev.23's slab rule did exactly this until review.

**Safer action:** build the baked form in checks (base plus `Alternates`) and assert that it really is baked, or
name the block by code (decision 127).

**Found:** 2026-12-02, 0.5.4-dev.23 review, Session 146.

### G428 - Cave culling fills sealed air with a neighbouring palette id, which may be a marked one

**Trigger:** a mesher rule keyed on a run's palette entry (a flag, a table such as the see-through marks).

**Trap:** cave culling fills dark sealed air with carried material (from below, then above overwriting) and
merges it into the run, so a cave under glacier ice becomes "ice" by palette. Rules keyed on the run then treat
the cave as real ice: a seam wall down its depth and lids inside it. Keeping such ids out of the fill changes fill
materials elsewhere and still left the lids wrong.

**Safer action:** ask `LodCaveCull.Prepared.Fills(cx, cz, y)` about the actual cell (it answers for internal
columns as well as the edges), and walk an internal neighbour cell by cell where the rule applies
(`LodMesher.SeeThroughCell`). Hold both an ice-only fill and a mixed fill, at an internal plane and at a section edge.

**Found:** 2026-12-02, 0.5.4-dev.23 review, Session 146.

### G429 - The cache draws a non-surface slab whole, vanilla draws every slab half

**Trigger:** a cover or floor rule at the vanilla edge, where one side of a face is vanilla's and the other the cache's.

**Trap:** with `SurfaceHalfBlocksOnly`, a slab under a tree, grass or another block is a full cube in the cache, so it
"covers" the whole wall beside it. Where vanilla owns that slab, it draws half a block, and the cache's missing wall
over the slab's empty top half is a half-block hole along the edge (dev.24).

**Safer action:** on 32-block chunk planes, judge a slab by vanilla's shape: it covers only its lower half, and a
block resting on it keeps its floor at a Y plane. Cave fill carrying a slab's id is drawn whole (decision 130).

**Found:** 2026-12-03, 0.5.4-dev.24, Session 146.

### G430 - Capture reads liquid first, so a block sharing its cell with liquid vanishes

**Trigger:** anything the game keeps in one cell with a liquid, in two layers: a slab under water or at the waterline.

**Trap:** capture reads `BlockLayersAccess.FluidOrSolid`, which returns the liquid, and a run holds one block per
cell, so the slab is lost and the shore becomes flat floor or a full block of water. It has always been so; it is
not a regression.

**Safer action:** read `BlockLayersAccess.Solid` once where a liquid run ends, or at the waterline cell. Keep a
second material as a palette variant (`wet:<liquid code>`, decision 131) and keep any variant within
`LodStore.MaxVariantBytes` (128 bytes): a longer one makes the whole section unreadable on load.

**Found:** 2026-12-03, 0.5.4-dev.25 and dev.26, Session 146.

### G431 - Tiled cubes lay their pieces by position

**Trigger:** a block whose texture is a tiled layout, such as vanilla's sea-floor `sandwavy-*` (16 pieces, 4 wide).

**Trap:** reading the block's texture once gives piece 1 on every block; far off it reads as a "rotated" or wrong
ripple pattern against vanilla's.

**Safer action:** carry the pieces and pick one with the engine's `GetTiledTexturesSelector`, with a modulo that is
safe for negative coordinates, and check the shader's selector against the game's formula on the GPU
(`scripts/tile-selector-check.py`).

**Found:** 2026-12-03, 0.5.4-dev.25, Session 146.

### G432 - "Something rests on it" must use the side walk's own cover test

**Trigger:** a rule that changes a block's drawing when another run sits on top of it (the waterline slab's water).

**Trap:** treating any run above as a lid turned a wet slab into dry ground under a bridge with air between, under a
hanging vine, a crossed plant or a cutout crop. Each was found separately in review.

**Safer action:** only a run directly touching the top counts, and only if `CoversWall(..., solidCoverOnly: true,
cutoutsCover: false)` says it covers. Hold a bridge, a vine and a cutout in fixtures, with cave culling on and off.

**Found:** 2026-12-03, 0.5.4-dev.26 review, Session 146.

### G433 - Ids dressed alike but numbered apart split the greedy merge

**Trigger:** making one palette entry draw as another (a wet slab drawn as its water where half blocks are off).

**Trap:** copying the other entry's colour, flags and texture leaves two palette ids, and two stacked runs of one
material stay two runs. Greedy merging compares ids and vertical spans, so a checkerboard of wet slabs and water drew
4,096 water tops for one, and a row over deeper water 192 walls for 2.

**Safer action:** repack the runs with the other entry's id and join touching runs of the same id
(`LodMesher.WetAsWater`). Pin it with vertex counts against the plain-material fixture.

**Found:** 2026-12-03, 0.5.4-dev.26 review, Session 146.

### G434 - The game's named-shader table holds 100 names, and mods share 50

**Trigger:** registering a named shader program (`ShaderRegistry.RegisterShaderProgram`) when other mods register
many too.

**Trap:** the engine keeps named shaders in two fixed arrays of 100 and starts mods at slot 50. The 101st name throws
`IndexOutOfRangeException` inside whichever mod registers it, so the crash carries the last mod's name, often ours (34
names, fog and Farseer last). An overflowing registration has already advanced the counter when it throws.

**Safer action:** grow both arrays before the write (`ShaderTableGrowth`, decision 133), for every mod's registration,
and never shrink a table another mod has already enlarged.

**Found:** 2026-12-03, 0.5.4-dev.27, Session 146 (player report, `dev/PLAYER_REPORTS.md` item 1).

### G435 - A const array indexed per vertex costs AMD scratch memory on every vertex

**Trigger:** a global `const` array in a vertex shader indexed by a per-vertex value (dev.28's sub-block boxes,
`const ivec3[40]`).

**Trap:** AMD's compiler copies the array into scratch memory for every vertex of the program, plain faces included.
On the owner's RX 9070 XT the packed pre-pass went from 0.22 to 11.8 ms and the game from about 300 to 50 FPS;
offline, 16M packed vertices took 14.1-14.6 ms against 0.69. The checks and compile tests all passed.

**Safer action:** use a `switch` returning packed bits (`vhSubBlockBox`); `SubBlockChecks` refuses const arrays in
the include. Time any new vertex code offline before a build (a GL 4.3 context from the game's `glfw3.dll`,
rasterizer discard, timer queries).

**Found:** 2026-12-03, 0.5.4-dev.28 (owner's report), fixed in dev.29, Session 146.

### G436 - `Entity.CameraPos` is the feet; the view is drawn from the eye

**Trigger:** any shader test that decides which side of the camera something is on, measured from record origins
(`relX, -camPos.Y, relZ` with `camPos = Entity.CameraPos`).

**Trap:** `CameraPos` is the interpolated entity position, the feet. The game's `CameraMatrixOrigin` adds
`LocalEyePos` (plus 0.2 forward in first person, or the pull-back in third person). Measured from the feet, every
cached top between the feet and the eye counts as facing away: the ground one block above where the player stands
vanished, following the player's height. Positions are right either way, because the view matrix carries the eye.

**Safer action:** subtract the eye offset from the inverted view matrix (`vhEyeOffset`, decision 135) in every
camera-side test, colour and depth alike. A/B with `.dlbackface off`. What made the old test show from 0.5.4-dev.28
on, after months without it, is not known (Session 146, section 12).

**Found:** 2026-12-03, 0.5.4-dev.29 (owner narrowed it with `.dlbackface`), fixed in dev.30, Session 146.

### G437 - A fruit tree trunk's colour is its bark, and its entity names the species

**Trigger:** colouring fruit tree wood (`BlockFruitTreeBranch`), or any block whose shape wears more than one texture.

**Trap:** the wood drew one colour for every species, 116/92/67, which is `treetrunk.png`, the cut end (10 faces of the
branch shape); the sides wear `bark.png` (26 faces), from 58/27/4 for apples to 128/115/67 for olive. It was chosen
because "a trunk's block does not say which species it is", but `BlockEntityFruitTreeBranch` is a
`BlockEntityFruitTreePart` and carries `TreeType` and `FoliageState`, as the foliage entity does.

**Safer action:** take a block's colour from the texture its visible faces wear (count the shape's faces), and read a
fruit tree's species from its part entity at capture (`LodFruitTrees.Collect`, decision 137). Same family as the
redwood log wall (0.4.143).

**Found:** 2026-12-04, Session 148 (owner's paired shots), fixed in 0.5.4-dev.34.

### G438 - An older client keeps a stored colour it cannot resolve, and a server stores 0

**Trigger:** a new kind of palette variant, or any entry whose colour the client works out on load.

**Trap:** a server has no atlas and stores colour 0 for every entry. `LodStore.Reclassify` keeps the stored colour when
the client's answer is 0, which is right for a positional colour. A 0.5.3 client resolves every variant with its
foliage-only resolver, which answers a trunk's variant with nothing, so a trunk served by a dev.34 server would have
drawn black.

**Safer action:** for a variant an older client cannot resolve, store a plausible non-zero colour server-side
(`LodPipeline.ServerVariantLook`) and hold it with a fixture that reads the served row under the old rules
(`StoreChecks.AServedTrunkKeepsABarkColourOnAnOlderClient`).

**Found:** 2026-12-04, Session 148 (Sol, review of dev.34).

### G439 - Imported sections are recoloured after their palette is resolved

**Trigger:** anything that gives a palette entry a colour of its own beyond its block's: variants, positional colours.

**Trap:** sections from a server or a sibling cache go through `ResolvePendingPalette` and then the recolour pass, which
painted every entry with its block's stable colour. Every imported fruit tree lost its species and season, leaves since
Session 121 and trunks with dev.34.

**Safer action:** the recolour pass (`RecolorForeignPalette`) asks a non-wet variant's look first; a new colour source
must be asked there too, and checked by running the real pass (`StoreChecks.ImportedFruitTreesKeepTheirSpecies`).

**Found:** 2026-12-04, Session 148 (Sol, review of dev.34).

### G440 - A look cache that holds texture slots outlives the registry that gave them out

**Trigger:** caching a look (colour, tint, texture slot) per block or variant.

**Trap:** leaving a world clears `LodBlockTextureRegistry`, and the next world hands the same slot numbers to other
pictures. The fruit tree look caches kept theirs, so a tree could draw another picture, or none, in the next world.

**Safer action:** clear every cache that holds a slot beside `blockTextures.Clear()` (`ClearFruitLooks`).

**Found:** 2026-12-04, Session 148 (Sol, review of dev.34).

### G441 - A variant splits one material into touching runs, and a damaged run can have no height

**Trigger:** a mesher rule that judges a single run of one material, such as the fruit wood canopy cut-off.

**Trap:** runs split where the palette entry changes, so one trunk can be two runs (stem and branch blocks, or wood with
and without a species). The cut-off scanned only its own run, so the upper run could stand above the foliage again. A
walk over the runs below that restarts from the column held forever on a zero-height run, which a damaged blob can
hold.

**Safer action:** carry the decision across touching runs of the same kind, walking `runs[r+1..]` in the column's
top-down order and stopping at a gap, a run that does not move the foot, or a different kind (`LodMesher.CanopyStart`).

**Found:** 2026-12-04, Session 148 (Sol, review of dev.34).

### G442 - One chunk-thread tick serves one peek, then up to 30 generation steps

**Trigger:** deciding the world generator is stuck because a peek or probe has not answered.

**Trap:** each `ServerSystemSupplyChunks.OnSeparateThreadTick` dequeues at most one peek, drains every existence
check, then runs up to `MagicNum.ChunkColumnsToGeneratePerThreadTick` generation steps (30; Linux installs get 15
through a config migration). On a heavy modpack a step that really generates can take most of a second, so a healthy
tick lasts more than 20 s and the next peek waits for the tick after. `LodGenerationStallWatch` called that a stall,
latched previews off for the session and told players "the world generator stopped answering" at every login.

**Safer action:** treat silence as load: pause admission and resume, never latch (`LodPreviewAdmission`, decision
138). Prove life with `TestMapChunkExists`, which queues a database query and answers whatever the result, loaded
column or not, and has no pause gate in the supplier.

**Found:** 2026-12-04, Session 147 (ModDB reports; source-traced, decompiled 1.22.7, checked by Sol).

### G443 - Peeks are served and answered first in, first out

**Trigger:** deciding whether an unanswered preview was dropped (G273) or is still waiting.

**Trap:** waiting for the 5-minute expiry holds one of the four in-flight slots per dropped peek, so a few Escape
pauses in singleplayer stall every preview. Yet the order already says what happened: the engine's peek queue has one
consumer (the chunk thread), and every callback reaches the main thread through the same first-in, first-out queue
(verified on the 1.22.0 and 1.22.7 decompiles).

**Safer action:** number attempts in submission order; when attempt N comes back, every older attempt still in
flight was dropped (`LodPreviewQueue.TakeDropped`). Run the inference before any early return, since an empty or stale
callback proves the order too. It holds only while nothing reorders peeks or their callbacks.

**Found:** 2026-12-04, Session 147 (independent review of dev.31; designed with Sol).

### G444 - A discovery cursor that moves before the claim strands released work

**Trigger:** dropping, expiring or giving up on a silhouette candidate.

**Trap:** `ProbeNext` marks a column `attempted` and advances the player's spiral before it takes the tile claim.
Releasing only the claim leaves the candidate behind the cursor: a player who stands still never gets that tile.

**Safer action:** a retry keeps the same candidate with its claim; a terminal drop releases the claim and clears
`attempted`; a candidate dropped repeatedly is re-checked once after 5 minutes while some player's reach still covers
it (`ReleaseCandidate`, `delayedProbes`, `AnyDemandCovers`).

**Found:** 2026-12-04, Session 147 (Sol, design review).

### G445 - One "last answered" mark hides a later freeze

**Trigger:** a watchdog that measures silence on requests it has sent.

**Trap:** if any answer marks every earlier request as answered, one reply to an old request resets the clock while
newer requests sit unanswered, and a real freeze after it goes unseen.

**Safer action:** track each request by sequence (`LodPreviewAdmission.Issued`, `Answered`, `Retired`); silence counts
while any owed request is outstanding. Exempt what is still outstanding when admission reopens, or one dropped
request pauses it again at once.

**Found:** 2026-12-04, Session 147 (Sol, code review of dev.31).

### G446 - An include shared by packed and unpacked terrain programs must compile in each

**Trigger:** code in `lodterrainbody.vsh` (or any include several programs share) that uses a name only one variant
declares.

**Trap:** dev.38's twig ownership line used `vhIsTwig`, declared inside `#ifdef VH_PACKED`, outside that guard. The
unpacked `lodterrain` failed to compile, and the renderer returns before planning demand when that program has a load
error, so no section loaded or meshed: no cached terrain at all, for three builds. The packed programs compiled, and the
check compiled only those. The engine dumps the failing source into `client-debug.log`.

**Safer action:** guard variant-only code by the variant that declares its names, and compile every `lodterrain*`
program (`scripts/twig-shader-check.py` does, on both games).

**Found:** 2026-12-05, Session 149 (owner-played dev.40).

### G447 - Rewriting a cached section for display turns a server refresh away

**Trigger:** changing a stored section to show a computed state (a season, a prediction).

**Trap:** `MarkChanged` advances the content revision, and a newer-wins merge decoding at the time sees a newer local
capture and falls back to filling missing columns, so the server's update is lost. The rewrite also overwrites the last
state actually seen.

**Safer action:** override at the snapshot (`SectionSnapshot.Of`'s `ISeasonalLooks`), never in the section.

**Found:** 2026-12-04, Session 149 (Sol, round 14).

### G448 - One palette entry serves every column and tree of a section

**Trigger:** showing one captured look differently in different places of a section (per chunk column, per tree).

**Trap:** a resolver keyed only by palette entry gives every run of that entry the same answer.

**Safer action:** give each differing slot its own copy of the entry and repoint its runs in a copy of the runs
(`SectionSnapshot.SeasonalPalette`); with no difference the runs stay shared. Never change the section.

**Found:** 2026-12-05, Session 149 (Sol, round 20).

### G449 - A loaded fruit tree's change already reaches the client's capture

**Trigger:** wondering whether the client sees a tree change state while its chunk is loaded.

**Trap:** adding a client-side watch duplicates what the game already does.

**Safer action:** none needed: `BlockEntityFruitTreePart.FromTreeAttributes` calls `MarkDirty(true)` on a changed state,
and `ClientWorldMap.MarkChunkDirty` fires `ChunkDirty`, which queues the column.

**Found:** 2026-12-05, Session 149 (source-traced in the 1.22.7 client).

### G450 - Axis-less fruit wood carries a plain crown's very variant

**Trigger:** reading a palette variant such as `cherry:plain` as a crown, or deduplicating looks by variant.

**Trap:** fruit wood with no axis (a cutting) writes the foliage spelling. Taken first, it marked the look handled and
the plain crown was never recorded as seen.

**Safer action:** check that the block is fruit foliage before treating a variant as a crown or as handled.

**Found:** 2026-12-05, Session 149 (Sol, round 26).

### G451 - A capture is evidence only for the columns it read

**Trigger:** inferring from a capture result what a chunk column holds.

**Trap:** the worker skips a column it cannot read (`batch[col] == null`) and the section keeps its old runs there; a
look missing from the result is not gone from the column.

**Safer action:** pass which columns were read (`CaptureObserved`'s `bool[]`) and draw conclusions only there; only a
capture that read the whole chunk column may create a sighting.

**Found:** 2026-12-05, Session 149 (Sol, round 25).

### G452 - The client's climate probe refuses saturated wet cells

**Trigger:** asking `LodClimateProbe.TryRawClimate` for raw climate in a very wet place.

**Trap:** it reads at sea level and undoes the rainfall height terms; where the engine has clamped rainfall at 255 it
refuses, so a cell the client holds reads as unknown.

**Safer action:** read the region's climate map directly where a raw value is wanted (`TryRawMapClimate`, the same
arithmetic as `LodClimateServer.WriteCells`).

**Found:** 2026-12-05, Session 149 (Sol, round 16).

### G453 - A fruit tree's setup copies its root's state without saving

**Trigger:** watching fruit tree state changes to keep a cache current.

**Trap:** `getRootBhSetupListener` copies the root's state into its parts when they load, with no `MarkDirty`, so a
watch on state changes alone misses the catch-up at load.

**Safer action:** watch it too (`FruitTreeStateWatch` patches it beside `RootBh_OnFruitingStateChange` and
`OnBlockInteractStop`).

**Found:** 2026-12-04, Session 149 (Sol, round 12).

### G454 - ReplaceColumns empties the slot of every column it finds unchanged

**Trigger:** reading a capture's `RunsByColumn` (the batch) after `LodSection.ReplaceColumns` has applied it.

**Trap:** for a column whose runs match what the section holds, `ReplaceColumns` sets the batch's slot to null to keep
the old storage. Read afterwards, `batch[col] != null` no longer means "this capture read the column", so a capture of
terrain already cached reports none of it. dev.42 built the sighting hook's read columns there: no fruit tree in the
owner's world was ever recorded as seen, and his `SeenDay` table stayed empty (2026-12-05).

**Safer action:** take anything that depends on which columns a capture read before `ReplaceColumns` runs
(`observedColumns` in `ApplyOneCaptureResult`, 0.5.4-dev.43). `UnchangedRecapture` drives the same capture through the
apply step twice and fails on the old order.

**Found:** 2026-12-05, Session 149 (owner's play of dev.42; cause traced offline over his cache).

### G455 - A capture's day is when it was read, not when it is applied

**Trigger:** dating something from a capture result (a sighting, a freshness stamp).

**Trap:** captures wait in the worker and apply queues while the loaded-column refresh stamps today, so a capture can
arrive older than a sighting already renewed and take its day back; and one queued before the clock is turned back
carries a day in the future. A refresh that renews only forwards then leaves a sighting in the future after a rewind.

**Safer action:** compare with the calendar as the result is applied (`LodSeenDays.Sight`'s `now`): cap the day at
it, keep a later day for runs both share unless the calendar itself went back, and let the loaded refresh renew to
today in either direction (`day == held.Day` is the only skip).

**Found:** 2026-12-05, Session 149 (Sol, rounds 28-30).

### G456 - Vanilla shadow maps freeze in place once DropShadowIntensity drops to 0.01 or below

**Trigger:** substituting a steady, weather-free shadow intensity onto Vintage Story's world-shader shadow lookups while Far Clouds + cloud shadows are active during local rain, fog, or dusk.

**Trap:** in `ClientMain.cs`, Vintage Story skips rendering and clearing `shadowMapFar` and `shadowMapNear` whenever `DropShadowIntensity <= 0.01`, leaving their camera-relative depth textures frozen at an older player position. Stock shaders hide the frozen map by multiplying by `shadowIntensity` (`0.0`), but replacing `shadowIntensity` with a nonzero weather-free intensity projects those frozen shadows onto flat ground and drags them along with the camera, while stale vanilla coverage keeps our live 3D LOD shadow map deferring to them.

**Safer action:** witness actual per-frame cascade completion (`ShadowFarDone`/`ShadowNearDone`, stage order `1.1`) via `VanillaShadowLiveCascades` (`0`, `1`, or `2`) and branch *before* the vanilla shadow-map texture lookups in `getBrightnessFromShadowMap()`, zeroing stale vanilla coverage and lifting `vhVanillaCastReach` so our live 3D LOD shadow map and fallbacks take over cleanly (`0.5.4-dev.44`, decision 146). Verify poisoned stale-map fixtures with `scripts/vanilla-shadow-check.py`.

**Found:** 2026-12-05, Session 150 (owner's `2026.12.03` rain replay clips; decompiled `ClientMain` and `SystemRenderShadowMap`).

### G457 - Applying frost after albedo multiplication via frostedTint / max(tint, 0.02) breaks zero-blue seasonal rows and blows up vhCob

**Trigger:** multiplying `albedo = base * tint` first and attempting to frost afterward by scaling `albedo *= mix(tint, 1.0, f) / max(tint, 0.02)`.

**Trap:** once a seasonal tint channel is `0` or below `0.02` (`5/255`) — such as `birchtint.png` Jan 1 rows 4 (`B=2`) and 9 (`B=0`) and most autumn birch/oak/maple/larch rows — `albedo.b` is already zeroed, so multiplying by any ratio leaves blue stuck at `0` while red and green lift toward white (bright yellow-green blotches on ~12.5% of frosted birch canopies). Because `vhCob` petals and cobs are blended into `albedo` before the post-multiply frost step, dividing by `max(tint, 0.02)` also scales untinted overlays up to 50x.

**Safer action:** frost a local copy `vec3 vhSurfaceTint = tint;` *before* `albedo = base * vhSurfaceTint;` (never write to `tint` directly, because `tint` is a read-only `in vec3` on unpacked fragment shaders), guarded by `#ifndef VH_WATER_SURFACE` (`0.5.4-dev.45`, decision 147). Untinted shares are preserved exactly because `s + (1 - s) * mix(B, 1, f) == mix(s + (1 - s) * B, 1, f)`. Verify with `scripts/frost-shader-check.py`.

**Found:** 2026-12-06, Session 150 (owner's Jan 1 birch screenshots; pixel inspection of `birchtint.png`).

### G458 - Map donors, synthetic carriers, and tint slots must preserve both Frostable and Leaves flags

**Trigger:** looking up a tint donor block by `(climate, season)` alone (`blocksByColorMaps`), creating a `ColorMapCarrier` with default `Frostable = false` / `BlockMaterial = Soil`, or keying `LodTintRegistry.slotByMaps` without `isLeaves`.

**Trap:** olive fruit trees (`climateLighterPlantTint` / `seasonalOlive`) and all four small ferns (`seasonal*fern`) fell back to `ColorMapCarrier` with `Frostable = false` and got zero frost; orange fruit trees (`climateDarkerPlantTint` / `seasonalFoliage`) matched `tallplant-brownsedge` (`Plant`, not `Leaves`) and lost leaf-scale seasonal noise; apple/cherry/peach/pear matched whichever `World.Blocks` entry came first (`fruittreebranch` = `Wood` or `wildvine` = `Plant`).

**Safer action:** key `blocksByColorMaps` by `(Climate, Season, Frostable, IsLeaves)`, set `Frostable` and `BlockMaterial` explicitly on `ColorMapCarrier`, key `fruitLooks` by `(BlockId, Key)`, and include `isLeaves` (`season != null && block.BlockMaterial == EnumBlockMaterial.Leaves`) in `LodTintRegistry.slotByMaps` (`0.5.4-dev.45`, decision 148).

**Found:** 2026-12-06, Session 150 (audit of fruit tree and plant frost routing; 3-AI design review).

### G459 - PlantTintFallback intercepts full-colour mapless plants before unmapped frost

**Trigger:** routing `BlockMaterial == EnumBlockMaterial.Plant` blocks with no colour maps to `PlantTintFallback` inside `LodTintRegistry.SlotFor` / `PeekSlot` before checking `UnmappedSlotFor`.

**Trap:** full-colour mapless plants whose models declare no colour maps — wild bamboo shoots (`BlockSapling`), `flower-croton-*`, `flower-rafflesia-*`, and `BlockDeadCrop` — inherited `PlantTintFallback`'s mapped plant tint and flags instead of drawing their own colours with vanilla's unmapped luminance frost.

**Safer action:** exclude full-colour mapless plant types (`BlockCrop`, `BlockDeadCrop`, `BlockMushroom`, `BlockSapling`, `flower-croton-*`, `flower-rafflesia-*`) from `TakesPlantFallback` so they fall through to `SlotFrostableUnmapped` (`0.5.4-dev.45`), and test them in `TintReadinessChecks` with `PlantTintFallback` installed.

**Found:** 2026-12-06, Session 150 (Sol Rounds 2–3 code review, verified against 1.22.0 and 1.22.7 block/shape assets).

### G460 - LodSnowField weather replay must reset WorldgenRainfall, preserve full 8.6 snow cap, and retain wrapped slots on shifts/rewinds

**Trigger:** simulating vanilla's `WeatherSimulationRegion.UpdateSnowAccumulation` over a wrapped ring (`LodSnowField`).

**Trap:** (1) `WeatherSystemBase.GetRainCloudness` reads `conds.Rainfall` as worldgen rainfall before overwriting it — reusing `conds` without resetting `Rainfall = WorldgenRainfall` feeds stale modified rainfall into subsequent steps; (2) clipping encoded accumulation to `4.0` instead of vanilla's full `8.6` (`DefaultSnowCap`) shifts winter mountain snow lines ~26 blocks high; (3) clearing the whole ring on a window shift flashes the entire horizon every 256 blocks, while leaving old freshness bits in newly exposed strips aliases holds onto new cells; (4) lowering `CornerState.LastTotalHours` on small (`<= 24 h`) rewinds double-simulates snowfall.

**Safer action:** reset `conds.Rainfall = WorldgenRainfall` before every `ForSuppliedDate_TemperatureRainfallOnly` call, encode the full `[-1, 8.6]` range (`vhSnowAccumMax`), preserve overlapping wrapped slots on window shifts while zeroing both `ValidFlag` and freshness bits only in newly exposed strips, and keep `LastTotalHours` ahead on small rewinds (`0.5.4-dev.47`, decision 150).

**Found:** 2026-12-06, Session 150 (3-AI review of Stage C `LodSnowField`).

### G461 - Whole-column snow holds and ObservedCapBit must stay uncoupled from fruit sightings and dirty packed meshes on observation upgrades

**Trigger:** reusing `LodSeenDays` for terrain-wide snow holds and packing `ObservedCapBit` (bit 14) into Top caps.

**Trap:** sharing `HasFruitSighting` with `WholeColumn` makes `OnChunkDirty` promote every visited chunk; pruning or stamping before `IsCalendarSettled` wipes holds or stamps pre-jump calendar days on login; upgrading an unobserved bare column to observed bare changes `ObservedCapBit` inside the packed quad words, so skipping mesh dirtying leaves stale unobserved caps; and suppressing `LodClimateField`'s altitude snow line globally whenever any observed cell exists hides snow caps on unobserved sibling quadrants.

**Safer action:** track `WholeColumn` in its own index, renew on every loaded `StepDays` scan, gate prune/refresh/acquisition on `IsCalendarSettled`, defer complete pre-settle spawn-ring captures until settled (clearing only after a successful stamp), invalidate only `ChangedQuadrants` on foreign merges, set `snowAppearanceChanged` when observation upgrades a bare column, and check per-face `vhObservedSurface` in the shader even when `vhSnowFieldEnabled == 0` (`0.5.4-dev.47`, decision 150).

**Found:** 2026-12-06, Session 150 (3-AI review of Stage C `LodSeenDays` / `LodMesher` / `LodClimateField`).

### G462 - Vanilla's perm(x) overflows float32 past ~700 blocks and blending uncorrelated seam patterns washes out contrast

**Trigger:** attempting to match vanilla's frost or seasonal grass pattern across the 32-block chunk seam using a lookup table, pre-reduced coordinates, or a stepped `bandWeight` cross-fade.

**Trap:** vanilla's `perm(x) = cmod289(((34x+1)*x))` runs in float32 on `worldBlockPos - playerReferencePos` and overflows exact float32 integers past ~700 blocks (`99.6%` of hashes differ from exact mod-289 past 5,000 blocks), so no LUT or pre-reduced hash can match vanilla there. Separately, blending vanilla noise with our old LUT noise across `bandWeight` leaks old noise into the first cache-owned cell (`bandWeight < 1`) and washes contrast down to `~0.71x` in concentric rings; and under `.dlband width 8, inner 0`, `bandWeight` is `0` on the first cache-owned cell.

**Safer action:** subtract integer 32-block chunk origins first (`(maskSectionOriginX - vhPlayerRefChunkX) * 32 - vhPlayerRefRem.x`) so float32 coordinates match vanilla's `truePos + playerpos` at 512k+ coordinates and across fractional 20k-block rebases, run pure vanilla pattern throughout `vhInSeamBand = bandWeight > 0.0 || seamCells <= 1.5`, and isolate the path inside `#ifndef VH_NO_SEAM` so outer L0 and L1–L6 pay `0.000 ms` (`0.5.4-dev.48`, decision 151).

**Found:** 2026-12-06, Session 150 (3-AI design & code review; GPU-verified on RX 9070 XT at `+1500` and `+8500`).

### G463 - Mixing LoadOrUpdateTextureFromBgra (GL_RGBA) on level 0 with PixelInternalFormat.Rgba8 on mips 1..N samples black on AMD

**Trigger:** creating a mipmapped texture by uploading level 0 through `capi.Render.LoadOrUpdateTextureFromBgra` (which passes unsized `PixelInternalFormat.Rgba` = `0x1908` and runs `glGenerateMipmap`) and then uploading manual per-page mip levels `1..maxMip` with sized `PixelInternalFormat.Rgba8` (`0x8058`).

**Trap:** under OpenGL texture completeness rules (strictly enforced by AMD Adrenalin), mismatched unsized/sized internal formats across mip levels make the texture **mipmap-incomplete** under `GL_NEAREST_MIPMAP_LINEAR`, returning solid black `(0, 0, 0, 1)` on every `textureGrad` lookup inside the inner seam band (turning seam trees pure black and grassy soil dark dirt-brown) while outer L0 and L1+ stay green/orange because `texelFetch(..., 0)` ignores mipmap completeness. Separately, if an atlas resize fails to upload and the previous smaller texture stays live while `leafSeasonVariation > 0`, newly published page indices read past the old atlas height.

**Safer action:** upload level 0 and all manual mip levels `1..maxMip` together with one uniform `PixelInternalFormat.Rgba8` (`UploadSeasonAtlas`), gate detailed seasonal sampling on `uploadedSeasonMapVersion == seasonPages.Version` (`IsSeasonAtlasReady`), and throttle failed-upload retries (`ShouldAttemptSeasonAtlasUpload`) (`0.5.4-dev.48`–`dev.49`, decision 151).

**Found:** 2026-12-06, Session 150 (`dev.48` play-test screenshots on RX 9070 XT; reproduced directly on hardware and fixed in `dev.49`).

### G464 - Ungated vanilla ground lightning leaks into caves and blows out 24–30× beside torches

**Trigger:** adding or modifying post-lighting additive effects (`vhGroundFlash`) in `VanillaShadowShaderPatcher.cs` that divide `lit` by sky/ambient light to recover surface albedo.

**Trap:** inside an enclosed cave (`vhSkyLight == 0`), sky-only denominator light drops to the floor while a nearby torch or lantern keeps `lit` bright; dividing `lit` by the sky floor inflates reconstructed albedo by 24–30×, making distant lightning flash brightly on torch-lit cave walls while pitch-black caves stay mostly dark. Separately, early-returning before `dFdx`/`dFdy` breaks uniform control flow in derivative normal computation, and `SetSkyGlow` still lifts `SceneBrightness`/`FogBrightness` underground unless scaled by player sky exposure.

**Safer action:** compute `dFdx`/`dFdy` before any sky-exposure early-out, gate `vhGroundFlash` by `pow(clamp((vhSkyLight - floor)/(open - floor), 0, 1), 2)` (failing open when span `<= 0.001`), apply a hue-preserving albedo peak cap (`if (vhPeak > 1.0) vhAlbedo /= vhPeak`), and scale `SceneBrightness`/`FogBrightness` by eye-level dimension-aware `UpdatePlayerSkyExposure` (`0.5.4-dev.51`, decision 152).

**Found:** 2026-12-06, Session 151 (owner cave report; reproduced in 16 OpenGL fixtures and verified in game on `dev.51`).

### G465 - AMD's GLSL linker keeps unused vertex-shader outputs and uniforms active in depth-only passes

**Trigger:** sharing a full vertex body (`lodvertexsurface.vsh`) with a depth-only fragment shader (`lodwaterdepth.fsh`) and assuming the GLSL linker dead-code-eliminates climate, frost, fog, and edge-fade uniforms whose varyings the fragment shader never reads.

**Trap:** on AMD's OpenGL driver, `lodwaterdepth.vsh` retained **74 active uniforms** (including `climateField`, `climateMaps`, `seasonColumn`, `tintFallback[0]`, `fogMinIn`, `openEdges`) and ran full climate/frost/fog vertex work for every water vertex even though `lodwaterdepth.fsh` (`VH_WATER_DEPTH`) only reads `vertexColor`, `sectionLocal`, `radialDistance`, and `dist`. A lean C# uniform setter without `#define VH_WATER_DEPTH 1` in the vertex shader either leaves active uniforms unuploaded or falls back to full `ApplyFrameUniforms`.

**Safer action:** define `#define VH_WATER_DEPTH 1` in `lodwaterdepth.vsh`, guard unused shading blocks in `lodvertexsurface.vsh` under `#ifndef VH_WATER_DEPTH`, and run `InspectWaterDepthActiveUniforms` via `GL.GetActiveUniform` on every shader reload so any unexpected active uniform visibly falls back to `ApplyFrameUniforms` (`0.5.4-dev.52`, decision 153).

**Found:** 2026-12-06, Session 151 (empirical OpenGL `GL_ACTIVE_UNIFORMS` check on AMD RX 9070 XT).

### G466 - Unconditional `FrameProfilerUtil.Enter` sub-parts allocate every frame, and `LodGpuIndirectDrawer` is shared with the 3D shadow map

**Trigger:** adding fine-grained `LodHitchMarks.EnterPart` CPU timers to hot render passes or inside shared helper classes like `LodGpuIndirectDrawer`.

**Trap:** Vintage Story's `FrameProfilerUtil` allocates a new `ProfileEntryRange` object on every `Enter(...)` call per frame while the default-on hitch recorder is active, so adding 15 unconditional sub-part marks allocates 15 objects per frame in ordinary play. Separately, `LodGpuIndirectDrawer` also draws the 3D LOD shadow map inside `vh:prepare:shadows`, so hard-coding `vh:lod opaque:*` timer names inside `LodGpuIndirectDrawer` misattributes shadow-map rebuilds to opaque rendering.

**Safer action:** use `LodHitchMarks.EnterCapturePart` gated on `LodFrameCapture.IsRecording` for fine-grained CPU sub-timers (zero normal-play allocations), and require explicit `emitOpaqueSubParts: true` on opaque drawer instances while keeping `lodShadowDrawer` at `false` (`0.5.4-dev.52`, decision 153).

**Found:** 2026-12-06, Session 151 (3-AI Round 3 code review of `dev.52`).

### G467 - `LodGpuIndirectBuilder.CommandCount` stays `0` until `End(...)` runs

**Trigger:** checking `builder.CommandCount == 0` after `builder.Add(...)` calls and before `builder.End(...)` to fast-return on an empty indirect pass.

**Trap:** `LodGpuIndirectBuilder.Add(...)` only appends into per-bucket lists; `CommandCount` is incremented inside `EndCore(...)` when commands and records are encoded. Checking `if (builder.CommandCount == 0) return Empty;` before calling `builder.End(...)` turns every non-empty pass into a silent no-op.

**Safer action:** track `added` sections during the `Add(...)` loop, return `Empty` if `added == 0`, call `builder.End(...)`, and only then inspect `builder.CommandCount` (`0.5.4-dev.53`, decision 154).

**Found:** 2026-12-06, Session 152 (3-AI Round 3 review of `dev.53`; covered by `WaterDepthPassChecks`).

### G468 - `preserveOrder: true` on multi-page streamed water arenas shatters indirect draws into 120+ batches/pass

**Trigger:** using `LodGpuIndirectBuilder(..., preserveOrder: true)` with a multi-page single-region water arena whose sections streamed in over time.

**Trap:** when cached water spans multiple vertex/index page pairs (~34 MB across 4× 8/4 MiB page pairs), adjacent sections in draw order live on different pages. Run-preserving batching starts a new batch on every page transition, turning ~388 water commands into **121–131 batches per pass** (~250 multi-draws/frame) and leaving ~0.05 ms of CPU draw overhead on the table.

**Safer action:** both cached water passes are order-independent (water depth keeps the nearest depth via `GL_LESS`; water OIT uses additive `accum` + multiplicative `revealage`). Use `preserveOrder: false` (page-pair bucketing) with `16 MiB` vertex / `8 MiB` index pages so streamed multi-page worlds collapse to **1–2 batches per pass** (`0.5.4-dev.54`, decision 154).

**Found:** 2026-12-06, Session 152 (predicted in Opus Round 5/6 review; confirmed in live `dev.53` `.dlframe` captures and fixed in `dev.54`).

### G469 - Isolate water-mirror staging and transient gaps so water failures never veto terrain or latch OIT off

**Trigger:** staging optional or secondary indirect-water GPU copies inside `UploadFinishedMeshes`, or aborting an indirect water-depth pass when one visible section has not yet populated the water mirror.

**Trap:** (1) letting an exception in `waterMirror.StageExpanded` or `TryAllocateIn` propagate inside `UploadFinishedMeshes` leaks allocated vertex spans and vetoes terrain + `MeshRef` publication (violating the water-never-breaks-terrain rule); (2) permanently halting retryable upload/allocation failures (`UploadRejected`, `BackendAllocationFailed`) leaves that section permanently absent from the mirror, suppressing all indirect water whenever it is visible; (3) aborting depth on a transient missing section without notifying OIT causes OIT to hit `!RequiredWaterDepthCompleted`, log a second un-deduplicated error every frame, and latch `waterOitIndirectFailed`.

**Safer action:** wrap `TryAllocateIn` and `StageExpanded` with `Abandon` on exception; stage `waterMirror` in its own isolated `try/catch` after terrain and `MeshRef` upload; handle non-capacity retryable failures with bounded `MaxTransientMirrorRetries` (`HandleWaterMirrorPublishFailure`) and reclaim-generation deferral for `CapacityExhausted`; propagate transient depth gaps via `waterDepthTransientMissingThisFrame` (reset in `PrepareBeforeFrame`) so OIT sets its skip reason and returns cleanly without latching failure or duplicating logs (`0.5.4-dev.53`, decision 154).

**Found:** 2026-12-06, Session 152 (3-AI Rounds 3–5 code review of `dev.53`; covered by `WaterDepthPassChecks`).

### G470 - Calendar sun mutations must stay strictly inside vanilla shadow passes, never leaking into world rendering

**Symptom:** Temporarily raising the sun vector on `capi.World.Calendar` for low-sun shadow projection can shift sky/cloud/specular lighting or cause sudden shadow-direction jumps near sunrise/sunset if left active outside vanilla's shadow cascade passes.

**Cause:** Vanilla renders sky, clouds, water reflections, and world shading from the live calendar sun, whereas shadow projection near the horizon needs a clamped elevation (`+1.5°`) and smooth direction lead-in (`-3°..-2.25°`).

**Safer action:** Scope calendar sun swaps and temporary `AmbientManager.DropShadowIntensity` holds strictly around vanilla shadow stages (`ShadowFar`/`ShadowNear`), drive cached terrain, seam fog, and the Horizon Mountain Shadow Map from separate `vhShadowSunPos` and `vhFarShadowFade` uniforms, and require `ShadowFarDone`/`ShadowNearDone` completion proof (3-state `vhLowSunFloor` with `-1` missing-cascade sentinel) before applying the low-sun floor (`0.5.4-dev.55`–`dev.56`, decision 155).

**Found:** 2026-12-08, Session 153 (3-AI design/review of `dev.55`–`dev.56`; covered by `TerrainShadowChecks` and `scripts/vanilla-shadow-check.py`).

### G471 - Lock Horizon Mountain Shadow Map shader decoding to the published map format; bake azimuth-only `(H, d)` blockers

**Symptom:** Toggling sun-disc softness between `0` (point-sun ceiling bake) and `> 0` (two-blocker `(H, d)` bake) from a slider or chat command can misinterpret the currently published texture for one frame if shaders read the live dial before the next `PrepareFrame` rebake. Elevation-knot bakes also force periodic rebakes or subtle angle discontinuities as the sun climbs.

**Cause:** `RGBA16` encodes raw elevation ceilings in point mode (`r = 0`) vs normalized `(H1, d1, H2, d2) / 4096` blockers in disc mode (`r > 0`).

**Safer action:** Bake azimuth-only two-blocker `(H, d)` pairs so neither sun elevation changes nor slider tweaks in `(0, 3.5]` trigger a rebake, and compute the shader's `vhSunDiscParams.y` via `HorizonSunDiscMath.UniformRadiusDeg(mapReady, bakedDiscMode, liveRadiusDeg, lastDiscRadiusDeg)` so the shader decoder always matches the published texture format (`0.5.4-dev.58`, decision 156).

**Found:** 2026-12-08, Session 153 (3-AI design/review of `dev.57`–`dev.58`; covered by `TerrainShadowChecks.SunDisc.cs` and `scripts/vanilla-shadow-check.py`).

### G472 - Camera-local rain zeros `AmbientManager.DropShadowIntensity` globally, stripping shadows from dry sunlit valleys

**Symptom:** Standing inside a local rain shower while Far Clouds steady-weather lighting is on removes drop shadows and normalizes lighting across distant dry, sunlit terrain outside the storm — especially when Low-Sun Shadows is off or at midday past the low-sun hold window.

**Cause:** Vanilla computes `AmbientManager.DropShadowIntensity` from the player's local weather; when rain pushes it `<= 0.01`, `ClientMain` skips vanilla shadow passes entirely even though Far Clouds steady-weather lighting restores bright sunlight outside the rain cloud.

**Safer action:** Keep daytime vanilla shadow passes active during camera-local rain whenever Far Clouds steady-weather lighting is active (even with Low-Sun Shadows off/0%), holding only `AmbientManager.DropShadowIntensity` across shadow cascades while subtracting `serverambient` fog and preserving stale-map guards; unify dawn/dusk steady-weather restoration and cloud shadow fade on `LowSunShadowMath.EmergenceRamp` and cap cloud-covered rain pixels with `vhCloudWeatherLoss` (`0.5.4-dev.59`, decision 157).

**Found:** 2026-12-08, Session 153 (owner playtest report + 3-AI design/review of `dev.59`; covered by `TerrainShadowChecks`, `FarCloudShadowChecks`, `scripts/vanilla-shadow-check.py`, `scripts/seam-fog-cloud-check.py`, `scripts/rain-curtain-check.py`).

### G473 - `vhLodShadowMap` (`MinSunY = 0.03`) and `smoothstep(0.03, 0.08)` / `0.015..0.03` fades create a sunrise dead zone for trees and small objects

**Symptom:** Right after sunrise (`~1.5°–4°`), big mountain shadows from `vhHorizonShadowMap` cast cleanly across valley slopes while trees, bushes, and houses cast no visible shadows until the sun climbs past `~4.5°`.

**Cause:** At `shadowMapQuality = 1` (`ShadowRangeFar = 60`, fading `24..54` blocks), trees beyond ~35–50 blocks rely on `vhLodShadowMap` (`LodShadowMapMath.MinSunY = 0.03` / `1.72°` checked against raw sun), both vanilla patched shaders and `lodsurfacefinish.fsh` scaled `vhShadow3d`/`vhWallShadow` by `smoothstep(0.03, 0.08, sun.y)` (`16%` at `2.5°`), and the fine height-map tree fallback faded out across `1.0 - smoothstep(0.015, 0.03, vhSunPos.y)`, choking to `16%` at the `1.5°` (`0.02618`) clamped sun.

**Safer action:** Feed `LodTerrainRenderer.LodShadowMap` via `LowSunShadowMath.Lod3dShadowSun` (clamped shadow sun + `Lod3dMinSunY` admission floor, rebuilding on mode switch), bind `vhLowSun3d = 1` when low-sun solar shadow mode is active (cleared in `ClearVanillaWorldEnableUniforms`), set `vhSun3dFade = 1.0` (avoiding double `emergence` since `vhDirectShadow` already carries it), and bypass the `0.015..0.03` fine-shadow choke while preserving exact legacy behavior when off (`0.5.4-dev.60`, decision 155).

**Found:** 2026-12-09, Session 153 (owner sunrise valley screenshots + VS 1.22.7 decompilation + Opus/Sol audit of `dev.60`; covered by `TerrainShadowChecks` and `scripts/vanilla-shadow-check.py`).

### G474 - Camera-facing leaf diagonals and unlocked dirty/recenter rebuilds undulate low-sun 3D tree shadows

**Symptom:** At low sun, a single tree's 3D LOD shadow pulses and shifts strength unevenly across its footprint as the camera turns/moves or as nearby dirty/recenter shadow rebuilds fire.

**Cause:** Billboard/camera-aligned leaf diagonals rotate with the view vector during shadow-map rendering, and re-sampling the live sun vector on dirty-section or camera-recenter rebuilds shifts the baked projection before the sun-angle threshold is crossed.

**Safer action:** Tag standing textured tree/bush leaf diagonals with bit 12 (`LodPackedQuadFormat`, `LodMesher`) and render them as camera-independent vertical depth quads in `lodshadowmap.vsh` (keeping twigs, markers, vines, and crossed plants excluded); lock the baked sun vector across dirty and recenter rebuilds in both `LodShadowMap` (`LodShadowMapMath.ChooseBuildSun`) and `HorizonShadowMap` (`HorizonSunDiscMath`), exposing `SunLocked` in `.dlshadows probe` (`0.5.4-dev.61`, decision 158).

**Found:** 2026-12-09, Session 154 (owner Radeon ReLive replay + `dev.61` fix; covered by `PackedQuadChecks`, `PlantDetailChecks`, `TerrainShadowChecks`, and `scripts/vanilla-shadow-check.py`).

### G475 - `GlobalConstants.CurrentWindSpeedClient.Z` carries a synthetic foliage wobble that swings distant rain curtains

**Symptom:** An entire 5 km distant rain curtain swings smoothly back and forth left-to-right like one rigid pendulum sheet.

**Cause:** Decompilation of Vintage Story `1.22.7` `VSEssentials.dll` (`WeatherSystemClient`) showed a synthetic 3-term sinusoid `(2*sin(t/8) + sin(t/2) + sin(0.5 + 2*t)) / 10 * windSpeedSmoothed.X` (periods ~50 s, 12.6 s, 3.1 s) injected into `GlobalConstants.CurrentWindSpeedClient.Z` for foliage and particle sway. Multiplying it by `(cloudLevel - worldY)` swung the whole distant rain curtain in lockstep.

**Safer action:** Sample steady unsheltered sky wind via `capi.World.BlockAccessor.GetWindSpeedAt` (which calls `WeatherDataSlowAccess.GetWindSpeed` with zero synthetic wobble, using a cached `Vec3d` for zero allocation), smooth near-calm headings (`0..0.05`), and apply slant-space exponential smoothing (`StepRainSlant`, `tau = 4.0 s`, snapping on the first rain frame even when paused and freezing while paused) (`0.5.4-dev.62`, decision 159).

**Found:** 2026-12-09, Session 154 (owner replay videos + `ilspycmd` on `VSEssentials.dll` + Sol/Opus review of `dev.62`; covered by `FarRainChecks`).

### G476 - `rainFoldNoise` vertical mips blur tufts flat at 2–4 km, and uncoherent weave breaks the non-rising bound

**Symptom:** Sampling `rainFoldNoise` (`128×32×128` over `512³` blocks) at unstretched mip `2–3.5` blurs vertical texels to `64–180 m`, erasing visible falling motion on distant rain sheets; separately, laterally weaving `n` without weaving `tuftWorld` lets static seeds slide under fixed eddies and can make rain appear to rise, while weaving above `below = 24 m` distorts `topFade`.

**Cause:** Anisotropic vertical resolution in the 3D curtain volume at high mip levels, and mismatched warp coordinates between base curtain noise and falling tuft sampling.

**Safer action:** Sample channel `B` (`32×4×32` lattice) stretched 4× horizontally (`1/2048` XZ, `1/512` Y) with `max(0.0, lod - 2.0)` to yield isotropic `16³ m` texels (`64×128 m` tufts) with exact mean density (`E[tuft] ≈ 1.0`), step phases with frame-by-frame accumulators (`StepRainAnimation`, zero live slider-drag jumps), enforce fold and non-rising vertical bend caps, and apply interior broad-shaft weave strictly for `wetCover > 0.95 && below > 24.0` through one shared woven coordinate `sw` passed to `n`, eddies, and `tuftWorld` while keeping `rainTable`, `cloudCell`, `handoff`, snow, and hail unwoven (`0.5.4-dev.62`–`dev.63`, decision 159).

**Found:** 2026-12-09, Session 154 (Sol/Opus design & review of `dev.62`–`dev.63`; covered by `FarRainChecks` and `scripts/rain-curtain-check.py --volume`).

### G477 - Darkening `CloudTile.TargetBrightnes` double-darkens rain, and live-dial compensation causes ~30 s easing spikes

**Symptom:** Directly increasing `RainClouds` dimming on `CloudTile.TargetBrightnes` makes `TextureCol` (and therefore distant rain `cachedLit * rainTone`) ~2× darker (crushing heavy rain to black), while compensating in the precipitation shader from the live `StormDarkening` dial flashes rain ~3× too bright or too dark for up to ~30 s while the game eases `Brightness` at `32 / 32,767` per worker pass. Additionally, `RainClouds.RainLiftReady(program)` only matches the `cloudmap` program and silently returns `0` if called from `cloudvolumetric`, and skipping a clean dry `Fill` without publishing `UploadedBuffer` drops `vhRainLiftReady` to `0` for a frame.

**Cause:** `cloudmap.fsh` multiplies brightness by `dayLight`, undulation, and sunset `skyGlow` before blending `rgbaFogIn` and adding lights/flashes; `UpdateCloudTilesOffThread` eases tile brightness slowly across worker passes; and `TextureDataBuffer2.g` / `TextureMap.g` (`RGBA16` / `RGBA32F`) are completely unused by both Vintage Story `1.22.0` and `1.22.7`.

**Safer action:** Keep engine `CloudTile.Brightness` on the `18%` reference curve, ease visible brightness per `CloudTile` identity across wind rolls, write `B_ref - B_visible` into `TextureDataBuffer2.g` in a `WriteTexture` prefix (still publishing `UploadedBuffer` in `AfterWrite` when a known-clean dry buffer skips `Fill`, and preserving `weather.Visible` across transient shader reloads), darken `TextureCol` and pack exact removed pre-fog ambient `deltaRGB` into `tile.g` (`0x00800000`-biased finite normal float) inside an optional `cloudmap.fsh` patch, unpack `tile.g` in `lodprecipitationbody.fsh` before desaturation with zero extra precipitation uniforms/fetches, and gate `cloudvolumetric.fsh` on `RainClouds.RainLiftPublished()` (`0.5.4-dev.64`–`dev.65`, decision 160).

**Found:** 2026-12-09 to 2026-12-11, Session 154 (Sol/Opus design & review + `ilspycmd` on `1.22.0`/`1.22.7` `CloudRendererMap`; covered by `RainCloudChecks`, `StormLightningChecks`, and `scripts/rain-curtain-check.py --volume`).

### G478 - Flat `Math.Max` storm cloud floors and world-space noise flatten natural billows and darken sunlit cloud tops

**Symptom:** Stamping high `Math.Max` floors (`0.50` coverage, `0.20` thickness, `0.55` flattening reduction) at `DropletCutoff` makes light drizzle look like a heavy storm slab and erases vanilla cloud peaks/valleys; world-anchored shape noise causes drifting clouds to pulse/breathe in place; and applying uniform column darkening to `TextureCol` darkens sunlit cloud tops along with undersides.

**Cause:** `CloudTile` targets are rebuilt fresh every pass from vanilla noise, so a flat `Math.Max` floor overwrites organic lows, while `cloudmap.fsh` stores one flat color per column from `base` to `top`.

**Safer action:** Use smooth zero-slope curves from `DropletCutoff`, proportional lift (`target + (1 - target) * gain`) plus a gentle thin-sky smooth drizzle floor (`smax`, preserving wispy source clouds over bare sky), bilinear 4-corner rim feathering (including dry lip tiles), and deterministic noise keyed to the cloud parcel (`centre + gridOffset - WindTileOffset`, matching vanilla's `brightnessRand` across signed wind rolls and recentering). Shade cloud columns vertically using `tile.g`'s packed `deltaRGB` at the optically-weighted mean depth `u = 1/tau - q/(1 - q)` (Taylor series `0.5 - tau/12 + tau^3/720` for `tau < 0.25`) so undersides stay dark while upper sides and tops recover sunlit light (`0.5.4-dev.65`, decision 160).

**Found:** 2026-12-11, Session 154 (owner playtest feedback + Sol/Opus design & review of `dev.65`; covered by `RainCloudChecks`, `StormLightningChecks`, and `scripts/rain-curtain-check.py --volume`).

### G479 - Patched vanilla shaders evicted from `(PassName, Oit)` hooks collide `sampler2DArray` with `sampler2D` on unit 0 on NVIDIA

**Symptom:** Starting in `0.5.4-dev.57`, NVIDIA drivers (RTX 3060 Ti, driver `621.01`) flood `GL_INVALID_OPERATION (State(s) are invalid: program texture usage)` on every frame (`11,901` lines in `client-main.log`), fail to draw the sun, and leave `InvalidOperation` queued for subsequent passes; AMD tolerates the same state silently.

**Cause:** Vanilla and built-in game systems re-register shaders under the same pass names (`"standard"` three times, `"entityanimated"` twice for `Oit=false`, `"instanced"` twice on `Event_BlockTexturesLoaded`). `VanillaShadowShaderPatcher.activeByKey` is keyed by `(PassName, Oit)`, so later registrations evict earlier programs (notably `ShaderPrograms.Standard`, used by `SystemRenderSunMoon`) from the `Use()` hook. An evicted patched program never has its injected shadow samplers written, so all six remain at OpenGL's default unit `0`. Once `dev.57` changed `vhHorizonShadowMap` from `sampler2D` to `sampler2DArray`, drawing with `tex` (`sampler2D`) on unit `0` put two different sampler types on unit `0` simultaneously, which OpenGL forbids and NVIDIA enforces strictly at draw time.

**Safer action:** Seed all injected shadow sampler uniforms to their dedicated non-zero units (`10..15`) immediately after every successful patched shader link (`SeedInjectedSamplerUnits` with raw GL `CurrentProgram` save/restore) before `activeByKey` replacement, log the seeded count and any replaced hooked ID in `client-debug.log`, always assign `vhNoiseLut3d` (`sampler3D`) to unit `28` even when the 3D texture is absent, and verify every patched variant plus an unseeded negative control in `scripts/vanilla-shadow-check.py` (`0.5.4-dev.66`, decision 161).

**Found:** 2026-12-11, Session 155 (NVIDIA RTX 3060 Ti `client-main.log` + `ilspycmd` on VS `1.22.7` + Sol/Opus review; live-verified `0` `GL_INVALID_OPERATION` on RTX 3060 Ti across startup and `.reload shaders`).

### G480 - Undrained foreign `GL.GetError()` flags latch passes off, while loose drain gates reintroduce G373 stalls

**Symptom:** A single foreign `GL_INVALID_OPERATION` left queued by vanilla or another pass makes the first checked mod pass (`LodGpuOpenGlPackedDrawBackend`, `LodGpuOpenGlDrawBackend`, `DrawCloudShadowProjection`, etc.) fail its own `GL.GetError()` check and permanently shut off cached terrain, indirect water, or cloud shadow projection for the session. Conversely, draining internally inside draw backends swallows caller setup errors, draining unconditionally every frame reintroduces NVIDIA `glGetError()` pipeline sync stalls (G373), and gating `WillCheckErrors` with `builder.Boxes.Length > boxCapacity` on non-culled passes (`boxCapacity == 0`) or with upper-bound `waterMeshes.Count` keeps steady-state drains armed forever.

**Cause:** OpenGL's error queue is context-global across all renderers, `LodGpuIndirectBuilder.Boxes` is populated even for non-culled passes (3D shadow map, water), and `waterMeshes.Count` includes culled sections never submitted to the GPU.

**Safer action:** Keep draw backends free of internal drains; expose `IsWarmingUp` and `WillCheckErrors(builder, withCull, twoPass)` (passing `boxBytes = 0` when `!withCull && !twoPass`); drain via zero-alloc `LodGlErrorIsolation.DrainPending` strictly at outer pass entries before first GL setup and only when an error check is armed (warm-up at `RenderFrame` entry, buffer growth in `DrawIndirectOpaque` with exact cull flags, `HorizonShadowMapBuilds == 0`, `CloudShadowProjectionStartupErrorChecks` / resize); and pre-build exact indirect water commands via pure-CPU `PrepareWaterIndirectCommands` inside both water passes' outer `try/catch` failure handlers before calling `WillCheckErrors` (`0.5.4-dev.66`, decision 161).

**Found:** 2026-12-11, Session 155 (NVIDIA `client-main.log` cascade + multi-round Sol/Opus code review; covered by `GpuRendererChecks` warmed-backend fixtures and `WaterDepthPassChecks` vanished-page fixture).

### G481 - Foreign GL errors, dirty pixel-store state, and `GL_CONTEXT_LOST` (`0x0507`) break upload, allocation, and fog paths outside main draw loops

**Symptom:** Even after isolating main indirect draw passes (G480), foreign GL errors left queued by another mod or the engine can still fail GPU arena `CreatePage`/`Upload`/`TryRead`, depth pyramid storage growth, HZB classification, TAA resize/allocation, silhouette fog lazy VAO/draw, rain-fold noise / sampler creation, or `ClientPlatformWindows.UploadMesh()` (when `ClientSettings.GlErrorChecking` is enabled). Separately, a foreign non-zero `PIXEL_UNPACK_BUFFER` / `UNPACK_*` / `PACK_*` binding corrupts 2D/3D texture uploads or `SkyWitness` readback, an unbounded `while (GL.GetError() != NoError)` loop spins forever if the driver raises `GL_CONTEXT_LOST` (`0x0507`), and a `BeginCull`/`BeginDrawCore` failure without rollback leaves GL state dirty for the rest of the frame.

**Cause:** OpenGL's error queue, pixel-store parameters, and bound buffer/sampler state are context-global; `GL_CONTEXT_LOST` (`0x0507`) persists on every subsequent `glGetError()` read until the context resets; and engine `UploadMesh()` calls throwing `CheckGlError()` whenever `ClientSettings.GlErrorChecking` is on.

**Safer action:** Drain via bounded `LodGlErrorIsolation.DrainPending(..., out LodGlDrainStatus)` (breaking immediately on `0x0507`, never unbounded `while` loops) strictly before GL setup on every checked upload/allocation/compute/fog/readback site (gating `UploadMesh` drains on `ClientSettings.GlErrorChecking`, `UploadOwnTexture` on `SkyMaskVerify`, and HZB classification on `willWork`); wrap 2D/3D texture uploads with zero-alloc `LodGlPixelUnpackGuard` (including `UnpackSwapBytes`) and `SkyWitness` `GL.GetTexImage` with pack-state save/restore (`PixelPackBufferBinding`, `PackRowLength`, `PackSkipRows`, `PackSkipPixels`, `PackAlignment`); move `DrawSilhouetteFogVolume`'s post-draw `GL.GetError()` inside `finally` strictly after `LodGlStateGuard.TryRestore` and before `incoming.Use()`; restore GL state unconditionally via `AbortCull` / `finally` across cull and draw backends; and keep every executable `GL.GetError()` file pinned in `GpuRendererChecks`'s file-inventory guard (`0.5.4-dev.68`, decision 162).

**Found:** 2026-12-12, Session 156 (post-`dev.66` full-codebase audit + decompiled `1.22.0`/`1.22.7` `UploadMesh()` + 3-round Sol/Opus review; covered by `GpuRendererChecks` and `SilhouetteChecks`).

### G482 - Frame-level or Pass-1-predicted opaque cull drain gates stall steady frames when the depth pyramid fails

**Symptom:** Gating opaque cull foreign-error drains at frame entry (`DrawIndirectOpaque` before building the actual cull request) or predicting Pass 2's single-pass check budget from Pass 1's request causes `DrainPending` (`glGetError()`) to fire on every frame (or every alternating frame) if the depth pyramid permanently or alternatingly fails to build, violating G373.

**Cause:** When `BuildCullRequest` declines dispatch because the depth pyramid failed (or a bucket is empty), `LodGpuCullPass` never dispatches and never decrements its warm-up check counter (`singlePassErrorChecksRemaining` / `twoPassErrorChecksRemaining`) or allocates `boxCapacity`, leaving a coarse frame-level gate armed forever.

**Safer action:** Keep independent `singlePassErrorChecksRemaining` and `twoPassErrorChecksRemaining` counters on `LodGpuCullPass`, expose `WillCheckErrors(bool twoPass, LodGpuCullBucket bucket)` (covering warm-up and overflow-safe diagnostic telemetry cadence), and evaluate pure per-submission `ShouldDrainOpaqueSubmission(...)` against the actual cull request in `DrawIndirectBucket` / `DrawTwoPassIndirectOpaque` (after lazy `TryCreate()`) and `ShouldDrainPass2Cull(...)` inside `DrawTwoPassIndirectOpaque`'s `buildPass2Cull` callback against the fresh post-rebuild `BuildCullRequest(SplitFar)` (`0.5.4-dev.68`, decision 162).

**Found:** 2026-12-12, Session 156 (caught during Sol & Opus Round 1–2 code review of `dev.68`; pinned by `GpuRendererChecks` behavioural fixtures).

### G483 - Under the Optimum client, a mod's zip in the Mods folder or a startup GL error can change the picture, and get the credit for it

**Symptom:** A visual problem at the vanilla handoff (an empty ring) seemed to depend on whether OptiTime's zip was in the Mods folder, even though OptiTime was disabled in the game's mod list.

**Cause:** Optimum's launcher scans the Mods folder files and ignores `disabledMods`. It turns features off for any mod whose zip is there (`%APPDATA%\VintagestoryData\.optimum\shader-compatibility.json`), and almost every feature it disables trips on any single mod whose DLL contains "harmony".

Separately, a foreign startup GL error can switch off our readiness mask ("chunk readiness mask disabled; the measured handoff radius remains") or a required pass for the whole session. That changes what is drawn at the handoff.

In the run that seemed to prove the zip mattered, the mask had been switched off. Paired runs with the mask working showed no ring with or without the zip.

**Safer action:** Before crediting a mod for a visual change:
- read `disabledMods` in `clientsettings.json`;
- read Optimum's `shader-compatibility.json`;
- check the client log for "readiness mask disabled" and "REQUIRED ... FAILED".

Then compare paired launches that differ only in that one mod, with GL debug off.

**Found:** 2026-12-12, Session 157 (runs A and B on `dev.66`).

### G484 - A version bump in a checkout shared with another AI session can reuse a built version

**Symptom:** `scripts/package.sh` overwrote `dist/dodenslandscapes_0.5.4-dev.68.zip` with different source.

**Cause:** Another session had already built and committed `dev.68`. The `sed` bump from `dev.67` matched nothing and failed silently, so the package step reused the existing version.

**Safer action:**
- Read `git log -1` and the version in `modinfo.json` before bumping.
- Confirm the bump changed both `modinfo.json` and the project file.
- Never overwrite an existing `dist` zip.

Installs stay copy-only (`cp -n`), which kept the owner's installed `dev.68` intact; the `dist` copy was restored byte for byte from it.

**Found:** 2026-12-13, Session 157.

### G485 - Restoring only mod extra darkening leaves cloud tops 45-55% grey under vanilla rain-overlay and reference dimming

**Symptom:** Even with `dev.65`'s optical-mean vertical cloud-top lighting active, tall rain-front and storm cloud plateaus viewed from above still have dark grey tops (`RGB ~136-158`) beside bright white dry clouds (`RGB ~208-218`), and the tallest interior plateau reads darker than its own lower outer edges.

**Cause:** Vanilla `WeatherDataReaderBase.pgetBlendedCloudBrightness` lerps `CloudTile.TargetBrightnes` toward `rainOverlayPattern`'s `0.55` across every tile with `lerpRainCloudOverlay > 0` — including non-raining fronts where `0 < rainCloudness <= 0.5` — and `overcast`/`cumulonimbusr` patterns dim `10-19%` top-to-bottom. On raining tiles, `RainClouds.ReferenceDarkening` dims `TargetBrightnes` another `18%`. Because `dev.65`'s `tile.g` only carried `B_ref - B_visible`, `topLight = 1.0` restored cloud tops only to `B_ref` (`45-55%` darkened) and did nothing on non-raining rain-overlay clouds; meanwhile, raising `tile.g` directly to sunlit brightness without separating the rain share would double-brighten falling rain.

**Safer action:** Compute each tile's undarkened parcel brightness (`RainClouds.SunlitBrightness` via `CloudTile.brightnessRand`) while Far Clouds is enabled — even when no precipitation field is active — and write `B_top - B_ref` into unused `TextureDataBuffer2.b` alongside `B_ref - B_visible` in `.g`. In `cloudmap.fsh`, compute the full sunlit-top RGB lift (`vhDeltaB + vhTopExtraB`) and pack it (`7+7+7` mantissas + `4`-bit shared exponent `-12..+3`) together with the `6`-bit reference-rain fraction `vhRainFrac = vhDeltaB / vhTopDeltaB` (`0..62`) into `tile.g` (`[0x00800001u, 0x7E7FFFFFu]`). Apply full `lift.rgb` at cloud tops in `lodprecipitationbody.fsh` and patched `cloudvolumetric.fsh` (`vhUnpackRainLift`), and `lift.rgb * lift.a` to falling precipitation so rain, snow, and hail stay at exact reference brightness (`0.5.4-dev.71`).

**Found:** 2026-12-13, Session 157 (owner above-cloud screenshot `2026-12-13_16-08-38` + `WeatherDataReaderBase` / `weather.json` inspection; covered by `RainCloudChecks`, `StormLightningChecks`, and `scripts/rain-curtain-check.py --volume` on `1.22.0` and `1.22.7`).

### G486 - Direct-import head-of-line stalls and tight storage-backlog gates freeze sweep progress

**Symptom:** Early live testing of direct savegame import (`0.5.5-dev.1`–`dev.2`) stalled or dropped throughput to near zero whenever an admitted column became live-owned, a column needed fallback handling, or the storage queue briefly backed up.

**Cause:** Three interacting scheduling traps: (1) a live-owned column sitting at the head of an in-flight/ready queue blocked sibling columns behind it; (2) the direct-import fallback queue was not drained cleanly alongside normal sweep steps; and (3) an overly tight storage-backlog gate stopped new admission before pending checkpoints could flush.

**Safer action:** Evict/retire live-owned columns promptly without blocking sibling quadrants, drain fallback outcomes cleanly on each sweep step, and gate admission against bounded pending bytes/dirty counts rather than stalling on transient single-batch storage work (`0.5.5-dev.3`).

**Found:** 2026-12-14, Session 158 (live testing `dev.2`, fixed in `dev.3`, covered by `DirectImportChecks`).

### G487 - `RainHeight == 0` columns and concurrent chunk unloading break live-source capture parity

**Symptom:** Columns whose mapchunk `RainHeight` is `0` were skipped or captured inconsistently, and scanning a live column could hit a disposed chunk when the server unloaded chunks mid-scan.

**Cause:** Capture treated `RainHeight == 0` as empty/absent even when valid terrain existed, and `LiveChunkColumnSource` read chunk slices without guarding against concurrent chunk disposal between column lookup and block reads.

**Safer action:** Handle `RainHeight == 0` explicitly using the actual column block data (pinned by `RainHeightZeroChecks`) and guard `LiveChunkColumnSource` against mid-scan chunk disposal so concurrent unloads abort cleanly instead of throwing (`0.5.5-dev.4`).

**Found:** 2026-12-14, Session 158 (fixed in `dev.4`, covered by `RainHeightZeroChecks` and `DirectImportChecks`).

### G488 - Unfinished worldgen columns (`CurrentIncompletePass < Done`) stall the sweep via engine fallback loads

**Symptom:** On large existing worlds (e.g. `52k+` columns), the direct import progress meter stalled around 92% with a multi-hour ETA while triggering engine chunk loads on interior columns.

**Cause:** Over a thousand interior columns passed the 9×9 existence check even though their saved `mapchunk` had `CurrentIncompletePass < Done (6)`. Discovering the incomplete pass only during worker decode routed each one into `fallbackQueue` (the engine chunk loader), reintroducing slow worldgen/chunk-thread contention and skewing completion ETA.

**Safer action:** Parse `CurrentIncompletePass` during startup `LodSavegameScan.ReadExistence` (`LodSavegameColumnDecoder.TryReadMapChunkPass`), populating `LodColumnMap Finished` while retaining all existing columns in `Exists` so 9×9 safety checks stay exact. Treat unfinished columns as terminal `EnumDirectImportOutcome.Unfinished` so they never enter `fallbackQueue` (`0.5.5-dev.5`).

**Found:** 2026-12-14, Session 158 (BodanBoys live run on `dev.4` + Python DB audit showing `1,131` unfinished interior columns; fixed in `dev.5`, verified to 100% with `0` engine fallback loads).

### G489 - Releasing worldgen leases from the pause-time pump races server tick state

**Symptom:** Integrating direct import with singleplayer pause ("Load Terrain while Paused") risks releasing or mutating worldgen leases outside the normal server tick lifecycle.

**Cause:** `PausedDirectImportPump` runs while the singleplayer server simulation tick is paused. Any code path that releases worldgen leases or drains deferred live captures inside `LogStats()` or the pause pump runs out of order relative to `LodServerCaptureSystem.TickPipeline()`.

**Safer action:** Keep `PausedDirectImportPump` strictly scoped to read-only direct import and persistence; queue any deferred worldgen lease releases and drain them exclusively at the start of `LodServerCaptureSystem.TickPipeline()` once gameplay resumes (`0.5.5-dev.4`, pinned by `PausedWorldGenLeaseDeferredUntilResume`).

**Found:** 2026-12-14, Session 158 (caught during `dev.4` Sol review; fixed and pinned in `DirectImportChecks`).

### G490 - Client-sized `512 KiB` drain caps throttle server direct import and warm-cache reloads to 1 section/tick

**Symptom:** Even though the private read/decode/capture worker can run at `~575–620 cols/s` and Zstandard v5 serialization runs at `1,860 sections/s`, server direct import capped near `19 cols/s` (cold cache, `dev.5`) and `~32 cols/s` / `20 saves/s` (warm cache with pre-existing sections on disk, `dev.6`).

**Cause:** `LodDrainBudget.DefaultMaxBytes` (`512 KiB`, tuned for client render-frame pacing) was reused on the server in `PumpPersistenceCheckpoint`, `ApplyReady`, and `InstallLoadedSections`. Because a tall 384–448-block section averages `~357–394 KiB`, `512 KiB` only allowed **1 section per server tick** in each stage — and after `dev.6` lifted checkpoints and `ApplyReady`, `InstallLoadedSections` remained hardcoded to `512 KiB`, capping warm-cache late-quadrant merges to `1` reload per tick.

**Safer action:** Drive all three server stages (`PumpPersistenceCheckpoint`, `ApplyReady`, and `InstallLoadedSections`) from context-aware `LodPipelineTickBudgets` (`ClientDefault` `512 KiB / 2 ms`, `ServerLiveSingleplayer` `2 MiB / 2 ms`, `ServerLiveDedicated` `6 MiB / 2 ms`, `ServerPaused` `8 MiB / 4 ms`), leaving client pacing untouched (`0.5.5-dev.6`–`dev.7`, pinned by `MultiSnapshotCheckpoint` and `WarmCacheReloadBudget`).

**Found:** 2026-12-14, Session 158 (stage microbenchmarks on BodanBoys + live warm-cache test on `awesome kingdom story.vcdbs`; lifting all three tripled warm-cache live speed to `97.5 durable cols/s` / `62.79 saves/s`).

### G491 - Cloning `LodSection.Runs` in `LodSaveSnapshot.Of` drives `74–96 MB/s` server LOH churn and Gen2 GC hitches

**Symptom:** At fast direct-import rates (`60+ saves/s`), live `.dlhitch` reports showed `server main thread UInt64[]` Large Object Heap allocations of `74–96 MB/s` and `11–14` Gen2 GCs/min (`623 ms` paused in peak minute), causing noticeable micro-stutters.

**Cause:** Each `350–400 KiB` section's `ulong[] Runs` exceeds .NET's `85 KiB` LOH threshold (freed only by full Gen2 GC). `LodSaveSnapshot.Of` cloned `section.Runs` and `section.ColumnStart` on the server main thread on every checkpoint solely because `LodSection.SetColumn` (which had zero production callers) mutated `Runs` in place on equal-length replacements — even though `LodMip.CreateJob` and `SectionSnapshot.From` already shared those arrays directly.

**Safer action:** Enforce strict copy-on-write immutability on `LodSection.Runs` and `ColumnStart` after publication (`ColumnRuns` returns `ReadOnlySpan<ulong>`, `SetColumn` always allocates new arrays) and share them zero-copy in `LodSaveSnapshot.Of` while keeping `Captured`/snow masks cloned and `EstimatedBytes` conservative (`0.5.5-dev.8`, pinned by `FrozenTerrainArrays` and `InFlightTerrainSnapshot`). Cut offline total process allocations `17–23%` (`-17 to -39 MB/s` pure LOH) and live server main-thread LOH from `74–96 MB/s` down to `36.6–58.0 MB/s` (`7–10` Gen2 GCs/min, slowest-1% frame times `7.3 ms`).

**Found:** 2026-12-14, Session 158 (live `.dlhitch` logs on `dev.7` + 3-AI audit; verified offline and in game on `dev.8`).

### G492 - Missing-side races, faulted mesh jobs, and discarded-load side effects corrupt loading convergence

**Symptom:** A neighbour landing while a mesh was building left its missing-side repair unqueued; a throwing `BuildMesh` permanently stranded its key in `meshJobInFlight`; and a background load that lost to newer live data still credited `PaletteEntriesRepaired` and called `World.MarkChanged`.

**Cause:** Publication recorded `AssumedCoveredSides` verbatim without re-checking RAM; `LodWorker.MeshLoop` swallowed exceptions without emitting a terminal result; and `LodWorld.InstallLoaded` returned `void`.

**Safer action:** Re-check `AssumedCoveredSides` at publication (`RecordPublishedSeamGuesses`), always emit terminal `MeshResult.Failed` with job-ID-gated slot release and `InputRevision`-scoped retry caps (`TryReleaseMeshJob`, `HandleMeshBuildFailure`), and gate load-repair side effects on `bool InstallLoaded` adoption (`0.5.5-dev.9`, pinned in `LoadingCorrectnessChecks`).

**Found:** 2026-12-15, Session 159 (pre-implementation source audit of `766a2bb`; fixed in Step 0 `dev.9`).

### G493 - Unsynced Frame-1 `(0,0,0)` `CameraPos` freezes join coverage telemetry on empty origin

**Symptom:** `Coverage:` join milestones printed `-/-/-/-` for `any 50%` and froze against an empty cell footprint at `(0,0)` instead of the player's spawn coordinates.

**Cause:** On Frame 1 before player data finishes syncing, `Entity.CameraPos` can report `(0,0,0)` while `Entity.Pos` already holds the player's real coordinates.

**Safer action:** Gate join coverage freeze and frame sampling on `playerReady && LodLoadingTelemetry.IsUsableCamera(cam, pos)` (rejecting `(0,0,0)` camera when entity position is non-zero while still permitting genuine `(0,0,0)` spawns; `0.5.5-dev.12`).

**Found:** 2026-12-15, Session 159 (`dev.10`–`dev.11` live logs; fixed in `dev.12`).

### G494 - 20 Hz tick load installation and uncached block classification peg `loadQ` and hitch game ticks

**Symptom:** Even with fast Zstd storage reads and 6 mesh workers, `loadQ` stayed pegged at `16.5 MiB` while `InstallLoadedSections` hit its 2 ms tick cap `285` times (p99 `17.5 ms`).

**Cause:** Installing sections only on the 20 Hz game tick repeated `FlagsFor`, `TintSlotOf` (including duplicate `TryTopSoilColor`), `StableColorOf`, and `ResolveTextureSlot` on every palette entry across every arriving section, and stacked cold atlas/PNG decodes onto warm sections.

**Safer action:** Cache block classification (`LodBlockClassificationCache`, `99.27%` hit rate) and `TintSlotOf` by block ID, and pump ready loads on rendered frames (`PumpReadyLoadInstalls`: `1 ms / 4 MiB / 8 items`, cold-item-only-first including fruit-tree variants, shared 3 ms ceiling with overrun skip-debt, visible paused-frame ownership; `0.5.5-dev.14`, cutting `loadQ peak` `16.5 → 7.2 MiB` and game tick hitches to `0/0/0`).

**Found:** 2026-12-15, Session 159 (`dev.13` live logs; fixed in `dev.14`).

### G495 - Coupling disk reads to mesh backlog and skipping cardinal side pre-loads drives 2.30× seam-repair churn

**Symptom:** After removing the install bottleneck (`dev.14`), 6 workers stayed saturated (`schedule backlog 4,122/5,146` frames) yet built `3,391` snapshots (`539.8 MiB`) for only `1,476` unique sections (`2.30×`) with `1,919` seam repairs.

**Cause:** `TryGetForRender` ran inside `ScheduleMeshJobs` only *after* `worker.PendingMeshes >= maxWorkerMeshBacklog` returned early (stalling disk reads on 80% of frames), `ScheduleMeshJobs` dropped `best` from `RenderDirty` when starting a reload (forcing a second admission trip), and outward cardinal sides were not pre-loaded into RAM so 100 ms soft-wait ready-overtake rarely fired.

**Safer action:** Start exact-row non-resident async reads immediately at admission (`RequestMesh`), retain dirty obligations across reloads with `RenderDirty.Restore(best)`, decouple side-only `LoadsInFlight` from `RadialDemandPending`, and pump bounded local cardinal side RAM pre-loads (`PumpSidePreloads`, excluding synthetic ancestors and `RemoteOnly`) before `ScheduleMeshJobs` (`0.5.5-dev.15`, cutting seam repairs `-90.9%` to `174` and builds/section to `1.13×`).

**Found:** 2026-12-15, Session 159 (`dev.14` live logs; fixed in `dev.15`).

### G496 - Direct `LoadsInFlight.Remove` calls leak `RequiredLoads`, and late local nulls can clobber remote reroutes

**Symptom:** Adding `RequiredLoads` for non-renderer owners (mips, captures, eager fills, imports) can leak entries if remote paths remove `LoadsInFlight` directly, and a late local `null` arriving after `LodRemoteKeySet.Offer` reroutes a key can clear the newer remote attempt and permanently poison `LoadFailed`.

**Cause:** `LodRemoteKeySet` had five direct `world.LoadsInFlight.Remove(key)` calls, `LodWorld.InstallLoaded` checked `section == null` before `Sections.ContainsKey(key)`, and `LodLoadResult` carried no attempt ID.

**Safer action:** Centralize every in-flight removal through `LodWorld.ReleaseInFlight(key)` (pinned repo-wide in `LoadingCorrectnessChecks`), stamp local storage reads with a monotonic `RequestId` so stale local arrivals drop as `StaleAttempt` without touching newer attempts or `LoadFailed`, and check `Sections.ContainsKey(key)` before recording a null miss in `InstallLoaded` (`0.5.5-dev.16`).

**Found:** 2026-12-15, Session 159 (caught during 4-AI Phase 5A design & review; fixed and pinned in `dev.16`).

### G497 - Travel-cancelling live repairs or `arenaUploadFailed` retries strands stale or missing sections on A–B–A return

**Symptom:** Discarding or cancelling an in-flight mesh job for a section with an existing live mesh (`HasAnyMesh`) or an `arenaUploadFailed` retry can either leave an unrefreshed stale mesh on return, trigger a redundant rebuild at B, or strand an `arenaUploadFailed` section permanently terminal to the radial planner.

**Cause:** `LodRadialDemandPlanner` treats `HasAnyMesh` as ready and `arenaUploadFailed` as terminal, so dropping those obligations relies on `RenderDirty` restoration (which the scheduler can then re-pick at B).

**Safer action:** Exempt live-mesh repairs, `opaqueWithheld` backfills, and `arenaUploadFailed` retries from travel cancellation and pre-upload rejection (`IsTravelExemptObligation`) across both mesh jobs and decoded loads (`0.5.5-dev.16`).

**Found:** 2026-12-15, Session 159 (caught by Sol during `dev.16` Round-1 review; fixed and pinned in `dev.16`).

### G498 - Vintage Story's `PlayerCamera` interpolates `CameraPos` across 3–4 frames on `/tp`, hiding teleports from single-frame checks

**Symptom:** Two real in-game 2,100-block `/tp` jumps (`dev.16`) never triggered `CheckLargeJump` (`0` jumps logged) even though `LargeJumpThresholdBlocks = 2048`.

**Cause:** Decompiling `Vintagestory.Client.NoObf.PlayerCamera.OnBeforeRenderFrame3D` showed `CameraPos` linearly interpolates between `prevPos` and `curPos` across each `1/60 s` physics tick (`num2 = physicsUnsimulatedSeconds / (1/60)`). At 175–235 FPS, a 2,100-block `/tp` spans 3–4 rendered frames of ~525–700 blocks each, updating the single-frame `CameraPos` anchor every frame without ever crossing `2,048` in one frame — whereas `Entity.Pos` jumps all 2,100 blocks immediately in `SystemNetworkProcess`.

**Safer action:** Read uninterpolated `playerEntity.Pos.X / .Z` for teleport detection and also accumulate consecutive teleport-scale steps (`≥ 64` blocks/frame) from the pre-jump origin in `LodTravelDemandState` while clearing the burst origin on any normal `< 64`-block frame (`0.5.5-dev.17`, verified `4/4` 2,100-block jumps live).

**Found:** 2026-12-15, Session 159 (live owner `/tp` test on `dev.16` + `ilspycmd` check of `PlayerCamera`; fixed and live-verified in `dev.17`).

### G499 - .NET 10 Tiered Compilation holds hot mesher and storage-decode kernels at Tier-0 for ~12.5 s during startup

**Symptom:** The first ~600 meshes on a fresh client join ran ~2–3× slower than warm steady-state meshing (`13.4 s` in `dev.18`), and `dev.22` `storage-split:` later measured `5,188.3 ms` CPU decode vs `144.1 ms` SQL across 1,631 sections (`3.18 ms`/section = `97.3%` pure CPU decode).

**Cause:** Under heavy startup JIT activity on 6–8 background workers, .NET 10 Tiered Compilation defers Tier-1 optimizing promotion for ~12.5 s, leaving tight inner loops (`LodCaveCull`, `LodMesher`, `LodPackedCluster`, `LodPackedQuadFormat`, and un-annotated storage decoders like `DeserializeV5Core` / `LodZstdCodec`) running unoptimized Tier-0 code throughout most of the join window.

**Safer action:** Annotate verified hot inner-loop methods (including local functions and named `static` sort comparers, never blanket-annotating whole classes) with `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` and pin the exact site list with a whole-assembly IL metadata test (`0.5.5-dev.19` cut 600-mesh time `-36%`; decode-path sites queued for `0.5.5-dev.23`).

**Found:** 2026-12-15..16, Session 160 (`dev.18`–`dev.19` timeline & `dev.22` `storage-split:`).

### G500 - Clean empty mesh publications with `CapturedColumns > 0` trap `LodRadialDemandPlanner` in an infinite 170×/s `L4` spin loop

**Symptom:** Outer-ring chunks stayed permanently coarse (`target` stuck at `2,896 / 81,424` = `3.5%`, `762,696` coarse stand-ins) while `LodJoinTimeline` showed ~`45` `L4` builds every `250 ms` forever and `4,676` uploads vs `1,536` non-empty publishes (`dev.18`–`dev.19`).

**Cause:** Sparse outer-edge `L4`/`L3` fringe sections (`12–368 / 4,096` captured columns) had `CapturedColumns > 0` yet legitimately produced zero geometry (`HasAnyMesh == false`). Because `LodRadialDemandPlanner` only treated `HasAnyMesh` (or terminal errors) as complete, those keys stayed permanently non-terminal, pinning `minimumWave` below Wave 6 forever and re-queueing the same empty `L4` sections ~170×/s.

**Safer action:** Record clean empty publications in renderer-owned `publishedEmpty` keyed by `(InputRevision, TextureModeRevision)` in `PublishLegacy` before `RecordPublishedSeamGuesses`, treat matching entries as `RadialDemandTerminal`, include them in `RemeshAll()` so settings toggles (e.g. Plant Detail) still re-mesh, and clear them on non-empty publish, eviction, or reset (`0.5.5-dev.20`, raising settled target coverage `3.5% → 99.4%` with `0/s` steady-state rebuilds).

**Found:** 2026-12-15..16, Session 160 (`dev.18`–`dev.19` `LodJoinTimeline`; fixed in `dev.20`).

### G501 - Do not allow recursive draw-through over `publishedEmpty` intermediates without proving void-sibling and height-span invariants

**Symptom:** Potential terrain holes, leaked coarse ancestors under opaque children, or broken frustum height-span culling if `UncoveredVisibleChildren` / `CoverageUncoveredChildren` recursively skips `publishedEmpty` sections to draw coarser ancestors beneath them.

**Cause:** An empty child section can coexist with void siblings, opaque backfill, or mismatched parent/child height spans; skipping it in draw/coverage selection conflates "demand-satisfied empty mesh" with "visually uncovered stand-in required."

**Safer action:** Keep `publishedEmpty` strictly for radial demand terminality (`RadialDemandTerminal`) and `RemeshAll()`; leave draw and coverage stand-in gates untouched unless void-sibling, opaque-backfill, and height-span invariants are explicitly proved and tested (`0.5.5-dev.20`).

**Found:** 2026-12-16, Session 160 (caught by Opus 5.5 and Sol 6.2 during `dev.20` design review).

### G502 - Hard-yielding after a single cold install per frame throttles cheap cold installs across ~400 frames

**Symptom:** `dev.19` recorded `398` cold-install yields (`FrameLoadInstallColdYields`), starving fast mesh workers behind queued decoded loads and pushing seam repairs up from `185` to `497`.

**Cause:** `dev.14`'s binary 1-cold-item-per-frame stop forced an immediate yield even when a cold install cost only `~0.55 ms`, wasting the remainder of the `1 ms` frame install budget and spreading initial neighbor installs across hundreds of frames.

**Safer action:** Remove the binary 1-cold-item hard yield and batch cold installs inside the existing frame ms/byte/item budgets with overrun skip debt (`0.5.5-dev.20`), and waive overrun skip debt when zero downstream mesh or upload work exists (`0.5.5-dev.22`).

**Found:** 2026-12-16, Session 160 (`dev.19` `join-split:`; fixed in `dev.20` and `dev.22`).

### G503 - Eager `CanUseSoftMeshFallback` (`activeOrQueuedMeshes < meshWorkers`) explodes seam repairs on 8 fast workers

**Symptom:** Scaling from 6 to 8 workers in `dev.21` pushed seam repairs from `464` to `699` (`579` duplicate section replacements) and inflated worker CPU to `69.1 s`.

**Cause:** Whenever even 1 of 8 fast workers momentarily dipped free, `activeOrQueuedMeshes < meshWorkers` triggered `CanUseSoftMeshFallback`, overriding the cardinal-neighbor wait and launching sections before their in-flight neighbors finished loading — forcing duplicate builds as soon as the neighbor arrived milliseconds later.

**Safer action:** Gate `CanUseSoftMeshFallback` on complete downstream idleness (`activeOrQueuedMeshes == 0 && pendingLoadResults == 0 && loadsInFlight == 0`) with `SideWaitMaxMilliseconds = 250` (`0.5.5-dev.22`, cutting seam repairs `699 → 235` `-66%`, duplicate replacements `579 → 207` `-64%`, and worker CPU `69.1 → 58.3 s`).

**Found:** 2026-12-16, Session 160 (`dev.21` live logs; fixed in `dev.22`).

### G504 - A one-shot frame-install skip boolean lets back-to-back catch-up ticks hijack cold installs onto the game tick

**Symptom:** `dev.21` logged a single `70 ms` game tick hitch (`0/1/0`) after a long frame even though rendered-frame installs were active.

**Cause:** Vintage Story runs multiple catch-up 20 Hz game ticks back-to-back after any single long frame. A plain one-shot `frameInstallPumpRanSinceLastTick` boolean was consumed and cleared on the first catch-up tick, letting the second tick in the same burst see `false` and execute `InstallLoadedSections` on the game tick thread.

**Safer action:** Combine the one-shot skip latch with a `250 ms` `Volatile` last-frame-pump timestamp window (`TickAllowanceChecks`), so catch-up ticks stay off the install path while genuinely stalled/minimized render loops still fall back to tick installs after `250 ms` (`0.5.5-dev.22`, restoring `0/0/0` tick hitches, max `19.7 ms`).

**Found:** 2026-12-16, Session 160 (`dev.21` live hitch log; fixed in `dev.22`).

### G505 - Single-threaded SQLite read+decode spends 97% of its time in CPU decompression and requires generation+rowid-guarded corruption deletion when split

**Symptom:** In `dev.21`, single-threaded `LodStorageThread` saturated at `5,113 ms` (`loadQ req = 46`). Splitting SQLite reads from 2 parallel decode workers in `dev.22` measured `144.1 ms` SQL vs `5,188.3 ms` CPU decode across `1,631` sections (`97.3%` pure CPU).

**Cause:** Decoding `libzstd` v5 blobs on the SQLite I/O thread serialized both SQL reads and CPU decompression onto one core. Once decoding moves to background threads, a corrupt-blob delete posted back to SQLite could race against a newer valid write for the same key or an `openGeneration` reopen, and a shutdown that joins decoders before flushing saves or drops an unhandled decode exception could lose work or hang shutdown.

**Safer action:** Keep SQLite reads serialized via `ReadSectionBlob` returning `(openGeneration, rowid, blob)` with shared `EnsureLoadOneCommand()`, decode statelessly on 2 below-normal threads with estimated decoded-byte reservations against the `16 MiB` watermark, guard `DeleteCorruptSectionIfCurrent(key, gen, rowid, blob)` on generation + rowid + exact blob bytes, flush saves before joining decode workers on shutdown (preserving the `// Shutting down: never drop queued work` anchor checked by `FruitSeasonViewChecks`), and wrap `DecodeLoop` in an exception guard (`0.5.5-dev.22`).

**Found:** 2026-12-16, Session 160 (`dev.21`–`dev.22` design, 4-AI review, and `storage-split:` live telemetry).

### G506 - Legacy `v4` cache blobs reading `BinaryReader.ReadUInt16()` / `ReadUInt64()` per run directly on `DeflateStream` dominate decode CPU

**Symptom:** In `dev.22`, `storage-split:` spent `5,188.3 ms` decoding `1,631` sections (`3.18 ms`/section, spiking to `5.8–6.3 ms`/section on L0/L1), even though `v5` Zstd sections decode in ~`0.7 ms`.

**Cause:** Long-lived worlds retain large numbers of legacy format-4 rows near spawn (`58%` of near-spawn L0 and `45%` of near-spawn L1 in the owner's reference world). `LodStore.DeserializeV4` called `BinaryReader.ReadUInt16()` 4,096 times and `BinaryReader.ReadUInt64()` ~40k–100k times directly on `LodBoundedReadStream(DeflateStream)`, incurring tens of thousands of tiny virtual stream reads and zlib round-trips per section.

**Safer action:** Bulk-read `counts` (`ushort[4096]`) and `section.Runs` (`ulong[runTotal]`) via `bounded.ReadExactly(MemoryMarshal.AsBytes(...))` with big-endian reversal fallback (preserving the exact `MaxUnpackedSectionBytes - bounded.Consumed` check because `BinaryReader` never buffers ahead), and annotate `DeserializeV5Core` with `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` plus `[AggressiveInlining]` on its per-run helpers (`0.5.5-dev.23`: `8.6×` faster cold `v4`, `2.2–2.7×` faster `v5`, live decode `5,188.3 → 818.7 ms`).

**Found:** 2026-12-16, Session 161 (empirical cache DB format query and fresh-process Release benchmark; fixed in `dev.23`).

### G507 - Deferring or skipping `PumpSidePreloads` ahead of `ScheduleMeshJobs` drops `RenderDirty` seeds before cardinal neighbors enter `LoadsInFlight`

**Symptom:** Moving `PumpSidePreloads()` after `ScheduleMeshJobs()` on borrowing frames — or skipping it when `frameLoadSpentMs` lands between `2.5` and `3.0 ms` while scheduling still runs — lets `ScheduleMeshJobs()` dequeue a seed from `world.RenderDirty` before its cardinal neighbors are preloaded, causing `PumpSidePreloadsCore` to drop the seed and the mesh to snapshot assumed seams.

**Cause:** `PumpSidePreloadsCore` checks `world.RenderDirty.Contains(seed)` and `ShouldDeferForLoadingSides` checks `world.LoadsInFlight` during scheduling. Because `PumpSidePreloads` only performs capped queue enqueues (microseconds), splitting its gate below the `3.0 ms` scheduling ceiling breaks pre-schedule neighbor ordering for no real frame-time savings.

**Safer action:** Keep `PumpSidePreloads()` in its single pre-`ScheduleMeshJobs()` position under the same `3.0 ms` ceiling whenever scheduling has budget (`0.5.5-dev.23` Round-1/Round-2 review with Sol 6.2 and Opus 5.5).

**Found:** 2026-12-16, Session 161 (`dev.23` code review; fixed before shipping `dev.23`).

### G508 - Single-unit-per-frame `RefreshSeasonalState()` stalls join meshing for ~150 frames at startup and again whenever a late tint slot registers

**Symptom:** Warm cached joins waited `~1.0 s` before building the first mesh and then froze all 8 mesh workers at `0%` for `~535 ms` mid-join (`t = 3.1..3.6 s`, `loadQ = 0`) while inflating radial `look-ahead same-lane` blocks to `706` frames (and costing `2.5–5.0 s` per pass at 60/30 FPS).

**Cause:** `RenderDirtyBlocked` withholds sections using any unready tint slot until `tints.CompleteRefresh()` runs. `RefreshSeasonalState()` advanced only 1 tint slot or 1 `climateField` row (`128` rows) per frame, did not publish `tints.CompleteRefresh()` until all 128 climate rows finished, and restarted a full ~150-frame pass from `FirstDynamicSlot` whenever a newly installed section discovered 1–2 new tint slots mid-join.

**Safer action:** Budget blocking seasonal passes (`!seasonalStateInitialized || tints.HasUnreadySlots`) at `1.0 ms/frame` (keeping startup tint+climate publication coupled and non-blocking periodic passes at 1 unit/frame), publish caught-up tints immediately mid-periodic-pass, and handle idle late-discovered slots via a suffix-only fast path without re-walking `climateField` or resetting the 30 s cadence (`0.5.5-dev.25`: first mesh `2.2 → 1.3 s`, `any 100%` `5.3 → 3.4 s`, full target `10.6 → 9.4 s` / `+8.6 s`, `same-lane` blocks `706 → 3`).

**Found:** 2026-12-16, Session 161 (`dev.24` A/B timeline and timestamp correlation; fixed in `dev.25`).

### G509 - Sharing one seasonal refresh cursor across tint slots and climate rows skips mid-pass slots and marks them ready untinted

**Symptom:** A tint slot registered while `RefreshSeasonalState()` was stepping `climateField` rows (`fieldRow = seasonalRefreshSlot - tintUnits`) caused `tintUnits` to grow by 1, shifting `fieldRow` backward to repeat the previous climate row while skipping the new tint slot — and `CompleteRefresh()` then unconditionally set `readySlotCount = representative.Count`, unblocking meshes on that unsampled slot to draw untinted for up to 30 s. Also, sampling idle late slots at the previous full pass's origin after a teleport reads the unloaded departure site's climate instead of the destination biome.

**Cause:** Implicitly deriving `fieldRow` from `seasonalRefreshSlot - tints.RefreshUnitCount` assumes `RefreshUnitCount` is immutable mid-pass, and `CompleteRefresh()` ignored how many slots were actually sampled.

**Safer action:** Use explicit split `TintSlot` and `ClimateRow` cursors (`LodSeasonalRefreshStepper`) with atomic `Reset()` on calendar jumps and world clears, advance readiness monotonically only through the sampled prefix (`CompleteRefresh(int sampledUpTo)`), clear `slotReferenceTaken` inside `InvalidateReadiness()`, and sample idle late-slot suffixes at the current camera `(int)camPos.X, (int)camPos.Z` (`0.5.5-dev.25`).

**Found:** 2026-12-16, Session 161 (`dev.25` design and peer review with Opus 5.5 and Sol 6.2; fixed in `dev.25`).

### G510 - AMD RDNA4 `RGBA16F` ROP truncates toward zero, causing TAA history latching and asymmetric dither drift

**Symptom:** On RX 9070 XT, an upward brightness step (`0.75 → 0.80`) into `RGBA16F` TAA history latched `-12.38/255` short even at 60 FPS (`stillFeedback = 0.99`) and froze 100% (`-12.75/255`) at 240 FPS time-scaled weight (`0.9975`); naive symmetric `(-0.5, +0.5)` ULP stochastic dither drifted `-23.77/255` downward on the same ROP.

**Cause:** RDNA4's `RGBA16F` blend/writeout unit truncates (round-toward-zero) instead of round-to-nearest-even, so any positive increment smaller than 1 FP16 ULP (`1/2048` around `0.75`) is discarded on every frame, while symmetric `(-0.5, +0.5)` dither only crosses the next FP16 boundary upward with 0% probability when below `+0.5` ULP and drops 1 ULP downward 50% of the time.

**Safer action:** Emit exact representable IEEE-754 FP16 values in the shader via bit-exact GLSL 3.30 stochastic rounding (`RoundHalf` / `RoundHalfRgb` with three independent per-channel hash salts and monotonic `FramesResolved` seed), which produces identical unbiased convergence on both truncating (AMD) and RNE (NVIDIA/Intel) ROPs with `0.000000` drift on exact FP16 constants (`0.5.5-dev.26`, `+3.76 µs` p95 on RX 9070 XT).

**Found:** 2026-12-16, Session 162 (`scripts/taa-check.py` / `scripts/taa-experiments.py` on RX 9070 XT; fixed in `0.5.5-dev.26`).

### G511 - Algebraically equivalent GLSL blend rewrites break bit-exact TAA legacy parity

**Symptom:** Replacing `mix(current, previous, share)` with `previous + (current - previous) * (1.0 - share)` (or multiplying `motion * 1.0`) inside `lodtaaresolve.fsh` caused `99/144` frames to differ by up to `0.249/255` on RX 9070 XT even when `adaptiveFlags == 0`.

**Cause:** Different floating-point rounding order in FMA/interpolation changes the final mantissa bits right at AMD's `RGBA16F` truncation threshold, which accumulates across temporal feedback frames.

**Safer action:** Keep `if (adaptiveFlags == 0)` executing the exact original expression sequence (`float moving` through `result = mix(current, previous, share);`) and verify bit-exact `0/48` frame equality on the GPU against the unmodified baseline shader (`0.5.5-dev.26`).

**Found:** 2026-12-16, Session 162 (Round 2 review with Astra 6.3; fixed and verified in `0.5.5-dev.26`).

### G512 - OpenGL `glDisable(GL_DEPTH_TEST)` suppresses depth writes and `glDepthMask(False)` ignores depth clears

**Symptom:** Full-screen depth-writing passes in offline OpenGL harnesses (`scripts/taa-check.py`) left the `GL_DEPTH_COMPONENT24` attachment untouched at `1.0`, or subsequent `glClear(GL_DEPTH_BUFFER_BIT)` calls failed to reset depth between trials.

**Cause:** Per the OpenGL specification, disabling `GL_DEPTH_TEST` disables both depth testing and depth buffer updates regardless of `glDepthMask(True)`, and `glClear(GL_DEPTH_BUFFER_BIT)` is masked out whenever `glDepthMask(False)` is active from an earlier pass.

**Safer action:** For unconditional depth-writing full-screen passes, keep `GL_DEPTH_TEST` enabled with `glDepthFunc(GL_ALWAYS)` and `glDepthMask(True)`, and explicitly set `glDepthMask(True)` before every `glClear(GL_DEPTH_BUFFER_BIT)` (`0.5.5-dev.26`).

**Found:** 2026-12-16, Session 162 (M0.1 `scripts/taa-check.py` harness bring-up).

### G513 - Distant snow-staircase Moiré persists during pure camera rotation because `ClipToBox` keys 100% clipping to `1 - stillness`

**Symptom:** Even after lowering sharpen (`0.50 → 0.25`), widening parked nudge (`1.00`), and fixing `RGBA16F` truncation latching, snow-capped hillsides (`white top ~0.86` over `dark wall ~0.13`) still show strong rolling Moiré waves whenever the camera rotates or pitches in place.

**Cause:** Viewed at grazing angles, distant snow tops foreshorten to `0.1–0.4 px` tall on a `~1–3 px` staircase period, aliasing under single-sample rasterization into broad 10–20 px waves. Because `lodtaaresolve.fsh` drives `moving = max(1.0 - stillness, ...)` from any camera rotation, every pure rotation triggers 100% hard `3×3` `ClipToBox` even though rigid rotation creates zero disocclusion on static distant terrain; in Moiré dark troughs where all 9 pixels miss the thin snow tops, `boxLo ≈ boxHi = wall`, destroying valid accumulated coverage (and widening jitter alone without relaxing rotation clipping can worsen beat amplitude at 0.5 px/frame).

**Safer action:** Do not raise `clipWidth` (clamped by `3×3` `lo..hi`) or blindly widen moving jitter alone; instead decouple history clipping from temporal blend weight by keying clip strength to translation parallax and local depth/sky discontinuities (`adaptive-rigid`), validated on a real 3D triangle snow-staircase fixture (`--suite moire`) before considering terrain-shader sub-pixel pre-filtering.

**Found:** 2026-12-16, Session 162 (owner live playtest of `0.5.5-dev.26` + Round 4 3-AI analysis with Opus 5.5 and Astra 6.3).

### G514 - Keying `ClipToBox` directly to `parallaxPx` causes sideways strafing to erase distant snow brightness

**Symptom:** Even with rigid-rotation clipping and forward-travel projective parallax (`0.5.5-dev.28`), strafing sideways at ~284 FPS with large `Reach` made continuous snowy hills lose `-17` to `-37/255` of white brightness while moving and flash back white on stop.

**Cause:** `smoothstep(0.25, 1.0, parallaxPx)` treated every pixel with horizontal translation parallax as a potential disocclusion and applied blanket `ClipToBox` across continuous hillsides; in dark inter-step troughs where the 3×3 neighborhood sees only rock walls, compounding at high frame rates repeatedly clipped valid accumulated snow history downward.

**Safer action:** Reserve translation-parallax clipping for genuine depth disocclusions detected by a contiguous downstream depth probe (`adaptiveFlags` bit 4 / `16`), keeping continuous sloping terrain unclipped during strafing while still clipping occluded boundaries (`0.5.5-dev.29`: strafe snow delta `-36.7 → -0.3/255`).

**Found:** 2026-12-17, Session 163 (owner Radeon ReLive replay on `0.5.5-dev.28` + Round 10–11 analysis with Opus 5.5 and Astra 6.3; fixed in `0.5.5-dev.29`).

### G515 - Fixed-radius or flat-depth disocclusion probes miss fast-moving cached occluders and false-trigger on grazing slopes

**Symptom:** A short fixed-step probe left `41–97/255` color trails behind thin `1.5 px` cached poles or wide cached ridges at `r = 0.125` (60 FPS) and `r = 0.92` (284 FPS), while comparing probe depth directly against center depth false-triggered on shallow 3.5° grazing plains during vertical flight.

**Cause:** An occluder at depth ratio `r` sweeps `(1/r - 1) * parallaxPx` pixels relative to background in one frame (exceeding a short fixed probe), whereas a flat-depth threshold confuses the smooth depth gradient of a continuous grazing plane with a foreground occluder.

**Safer action:** Scale the contiguous 1-px `sceneDepth`-only downstream probe count to `min(18, 2 + int(ceil(8.0 * parallaxPx)))` and compare reciprocal depth `invZ = -(projectionA + (2.0 * d - 1.0))` against the center's zero-extra-fetch affine slope trend `invZTap > 1.05 * max(invZC, invZC + dot(invZGrad, vec2(tap - texel)))` (`0.5.5-dev.29`: all 9 pole/ridge cases `<= 0.25/255`, flipped-sign negative control `76.5/255`, 3.5° grazing vertical flight `-15.3 → -3.5/255`).

**Found:** 2026-12-17, Session 163 (Round 11 Astra 6.3 occluder regressions & Opus 5.5 slope-trend refinement; verified in `0.5.5-dev.29`).

### G516 - Inferring hysteresis state from a scaled target breaks whenever the user lowers `Nudge` at or below the midpoint

**Symptom:** Checking `target > 0.75f` to decide whether per-axis motion nudge was wide or narrow broke whenever a player set `live.Nudge <= 0.75f` (e.g. `0.60`): wide `0.60` looked `<= 0.75`, so moderate turning inside the `(8, 12) px/s` dead-band narrowed the axis without crossing the `12 px/s` entry threshold.

**Cause:** The hysteresis state machine was encoded implicitly in the post-scale numeric target instead of an explicit boolean state.

**Safer action:** Store explicit `bool NarrowX` / `NarrowY` latches on `LodTaaAdaptiveState`, update them strictly against `12 / 8 px/s`, and scale the output target (`narrow ? 0.5f * clampedLive : clampedLive`) afterward (`0.5.5-dev.31`, verified across `Nudge in {0.0, 0.30, 0.60, 0.75, 1.00}`).

**Found:** 2026-12-17, Session 163 (Round 13 Opus 5.5 & Astra 6.3 M6 review; fixed in `0.5.5-dev.31`).

### G517 - Restoring vanilla 3,000-block water depth scale exposes `D24` depth-buffer quantization shimmer on distant/angled water beds

**Symptom:** After normalizing shore foam and underwater murkiness back to vanilla's `3,000`-block far-plane scale (`0.5.5-dev.32`), at certain viewing angles the bottom of some water beds can appear overly bright or shimmer.

**Cause:** With standard `D24` perspective depth and `zNear` down to `0.025–0.1`, eye-depth quantization grows as `~e² / (n · 2²⁴)` (`~0.6` blocks at 1,000 m, `~2.4` blocks at 2,000 m; an independent GPU probe measured foam flipping between `0.068`, `0.534`, `0.000`, and `1.000` at 1,000–2,000 m). Previously the 3–11× far-plane stretch hid those steps inside a 25–95 block murk ramp; restoring full vanilla strength (`1.28`-block foam, `8.57`-block murk) makes quantized `fdepth - ldepth` and shore-gap steps visible at distance/grazing angles.

**Safer action:** Do not regress back to stretched vanilla foam; investigate targeted distance/angle quantization mitigation (e.g. distance-aware floor or clamped/filtered murk/foam transition on distant cached beds, plus `.dlwater depthscale on|off` paired shots at the affected angles) as tracked in `dev/TODO.md`.

**Found:** 2026-12-17, Session 164 (predicted by Opus 5.5 & Astra 6.3 GPU probe, confirmed by owner playtest of `0.5.5-dev.32`).

### G518 - `ShaderProgramBase.HasUniform` checks dictionary membership rather than active GL location, and `(PassName, Oit)` tracking evicts earlier same-name shader instances

**Symptom:** Tracking patched vanilla shaders by `(PassName, Oit)` drops earlier instances when built-in systems re-register `"standard"` or `"entityanimated"` (G479), so a live toggle like `.dlwater depthscale off` misses evicted programs; separately, gating per-use binds on `HasUniform(...)` still runs on sky-only shaders (`sky`, `clouds`, `nightsky`, `celestialobject`) because GLSL-stripped uniforms remain in `uniformLocations` with value `-1`.

**Cause:** `ShaderProgram.collectUniformNames` records every declared uniform name regardless of link-time dead-code elimination, and `ShaderProgramBase.HasUniform` checks key presence rather than `location >= 0`.

**Safer action:** For independent per-instance uniform binds (such as `vhWaterDepthNorm`), track programs in a `ConditionalWeakTable<ShaderProgramBase, object>` (which preserves every live same-name instance and releases reloaded programs on GC) and gate registration on `program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0` (`0.5.5-dev.32`).

**Found:** 2026-12-17, Session 164 (Round 2 Astra 6.3 review of `0.5.5-dev.32`).

### G519 - Post-`discard` `dFdx`/`dFdy`/`fwidth` corrupts AMD OpenGL 2×2 pixel quads and creates odd/even parity 1-px seam lines

**Symptom:** A crisp 1-pixel seam appears right along the vanilla-to-LOD chunk boundary — dark horizontal/vertical lines on land (~33% darker) and bright opaque cyan dashes on water (`revealage = 0.000`) — unaffected by `.dltaa nudge 0` or `.dlband sink 0`. Raw `.dlwater capture` buffers show an exact 2×2 screen-coordinate parity split (`60.9%` odd vs `0.0%` even dark ground rows; `98.3%` odd vs `0.0%` even opaque cyan water rows).

**Cause:** Fragment shaders ran `#include lodownershiptest.fsh` (which calls `discard;` on vanilla-owned pixels) *before* computing `dFdx`/`dFdy(worldPos.xyz)` and other screen-space derivatives. On AMD OpenGL (`RX 9070 XT` / RDNA4), `discard;` disables the discarded pixel's EXEC lane inside its 2×2 quad, corrupting `dFdx`/`dFdy` for the surviving LOD neighbor pixel: `normal.y` collapses so `flatTopLight` stops firing on land and `waterVn = max(0.0, 0.9 - upness)` jumps to `0.9` on water, driving `terraColor.a` to `1.0`.

**Safer action:** Hoist **all** `dFdx`/`dFdy`/`fwidth` calls (and swizzle/reuse derived gradients rather than recomputing after `discard`) to the very top of `main()`, strictly before any `discard;` (`0.5.5-dev.34`, permanently guarded across all 13 expanded fragment shaders by `StaticAssetChecks.FragmentDerivativesPrecedeDiscard`). Also ensure single-level shadow/depth samplers stay mipmap-free (`MinFilter == MagFilter`) so implicit `texture()` lookups do not depend on 2×2 derivatives.

**Found:** 2026-12-18, Session 165 (raw `.dlwater capture` `20261218-061830-141-56c73b26` on RX 9070 XT; fixed and owner-verified in `0.5.5-dev.34`).

### G520 - Synthetic `Asset(..., origin: null)` entries throw `NullReferenceException` when `Assets.TryGet` runs after atlas baking clears `Data`

**Symptom:** `client-main.log` logs `"Could not read texture 'dodenslandscapes:textures/block/denseleaves/...' ... Object reference not set to an instance of an object."` for every dense-leaf tree species (`pine1`, `maple1`, `oak1`, `birch1`, `walnut1`, `greenspirecypress1`, `baldcypress1`, …).

**Cause:** `LodDenseLeafAssets` registers synthetic in-memory PNGs via `capi.Assets.Add(loc, new Asset(bytes, loc, null))` with `origin: null`. Once Vintage Story finishes baking the block atlas, it clears `asset.Data = null` to free memory; later calls to `capi.Assets.TryGet(loc)` see `Data == null` and call `asset.Origin.LoadAsset(asset)`, throwing `NullReferenceException`.

**Safer action:** In `VintageHorizonsModSystem.TryReadTextureMean`, skip `Assets.TryGet` for our synthetic `dodenslandscapes:textures/block/denseleaves/` and `textures/block/bushsheets/` paths (falling through cleanly to `AtlasMean`) and keep texture/cap/model fallback notices at `Detail` level rather than `Notification` (`0.5.5-dev.35`).

**Found:** 2026-12-18, Session 165 (live `client-main.log` audit; fixed in `0.5.5-dev.35`).

### G521 - `GL.PolygonOffset(1.0f, 2.0f)` plus `bandSinkBlocks` shifts unprojected depth-buffer values at the seam without moving geometry

**Symptom:** Unprojecting `03-ground-depth.f32` vs `02b-before-cached-ground-depth.f32` from `.dlwater capture` shows an apparent `~0.29–0.33` block vertical offset between cached ground and vanilla ground right across the handoff edge, even though the mesh vertices align and `.dlband sink 0` does not change visual seam lines.

**Cause:** Cached terrain renders with `GL.PolygonOffset(1.0f, 2.0f)` (+17 ULPs in `D24` depth) on top of `bandSinkBlocks = 1/16` (+7 ULPs), shifting stored depth-buffer values away from the camera without displacing world-space vertex positions.

**Safer action:** Do not treat unprojected `03-ground-depth.f32` vertical deltas as geometric step errors without subtracting polygon offset and `bandSinkBlocks`; inspect color/revealage buffers (`04`, `05a`/`05b`, `06`) and screen-coordinate parity directly when diagnosing seam artifacts.

**Found:** 2026-12-18, Session 165 (raw `.dlwater capture` analysis on `0.5.5-dev.33`).
