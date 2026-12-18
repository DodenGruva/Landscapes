# Doden's Landscapes — architecture

> Tier 1: durable design and settled invariants. Change this document when the design changes, not when a task merely advances.

## Product boundary

Vintage Horizons extends visible terrain beyond Vintage Story's normal chunk view distance by maintaining a persistent level-of-detail cache.

The client must remain useful against an unmodified server. It may only derive terrain from chunk data the server actually sent. An optional server installation can build its own cache, index previously generated terrain, generate transient terrain on request, and offer stored sections to clients.

The mod does not replace the vanilla near-terrain renderer. Its distant terrain currently
keeps a conservative fallback overlap, hands a close radial core back to vanilla as a
playtest stopgap, and fades into fog or the edge of known coverage. Cached geometry no
longer sinks near the transition.

## System flow

```text
client ChunkDirty / server ChunkColumnLoaded / transient generation
    -> column-key deduplication
    -> owning-thread chunk and rain-map snapshot
    -> capture worker: blocks -> vertical RLE runs + loaded-column snow observation
    -> owning-thread palette registration and leaf merge
    -> immutable mip snapshot -> mip worker -> revision-validated owning-thread publication
    -> immutable mesh snapshot -> mesh workers
    -> render-thread GPU upload and draw
    -> 30-second RAM checkpoint -> immutable save snapshots
    -> storage worker serialization/compression -> one SQLite transaction
```

Optional server assist adds:

```text
server cache key manifest
    -> client remote-key skeleton
    -> visibility-driven section requests
    -> bounded dedicated server read-only SQLite reader
    -> ordered owning-thread packet publication
    -> stored compressed section blobs on the client
    -> bounded storage-owner inflation and structural decode
    -> owning-thread block-code resolution, recolor, install, and local persistence
```

Integrated singleplayer sibling-cache discovery adds a dedicated read-only SQLite reader.
It scans new and rewritten rows by `rowid` at a coarse cadence, with a periodic full-key backstop,
computes key deltas on its own thread, and publishes bounded immutable batches for owning-thread
registration. A newer durable level-zero server capture may merge into an older client row without
a reconnect. First sightings and parents fill only missing columns; a changed L0 source may replace
the columns it carries only while the client's submitted content revision is unchanged, and never
erases client-only columns or observed snow. Visibility-driven blob reads use a
second bounded worker and worker-owned read-only connection; the game thread only requests
keys and publishes completed immutable blobs.

Owning-thread section installation is FIFO and bounded by elapsed time and content bytes.
The oldest item is allowed to exceed a ceiling once so an unusually large section cannot
starve itself and every result behind it. Foreign decoder acceptance transfers
responsibility but does not mean installation: deferred world and transport request state
remains in flight until the owning thread publishes or terminally rejects that item.

## Thread ownership

### Client or server owning thread

The owning game thread is the sole mutator of `LodWorld` and live `LodSection` state. It owns:

- Section dictionaries and quadtree key sets.
- Dirty sets and load-in-flight bookkeeping.
- Block registry access and block-code resolution.
- Client palette color and tint classification.
- Publication of completed worker results.

### Capture worker

The capture worker reads chunk references supplied by the owning thread and produces raw
block-id runs. Jobs/results carry a world epoch; the owning thread rejects a result from
a job that completed after world teardown. Publication is bounded at result boundaries
by elapsed time, estimated run bytes, and item count. Queued/in-progress jobs, completed
results, and reload-deferred results share one backpressure limit. Chunk lifetime is controlled by the
engine, so capture tolerates disposal races and records failures rather than mutating game
state.

### Mesh workers

Mesh workers receive immutable section snapshots. They build CPU vertex/index arrays only. They
never call OpenGL or mutate `LodWorld`. Jobs/results carry both the pipeline world epoch and the
renderer texture-mode revision, plus the section content revision and exact render-obligation
revision. Snapshot submission rechecks the render revision, and publication rejects a stale
same-world result while retaining the current live mesh and restoring the exact dirty obligation.
Cross-world and texture-mode identities are rejected before touching new-world in-flight or dirty
bookkeeping.

### Mip worker

The mip worker receives immutable child-section arrays, a copied captured-column mask and palette, the child identity/revision, and a world epoch. It performs boundary collection, sorting, occupancy selection, and merged-run construction. Its output still uses child palette ids. The owning thread rejects stale epochs/revisions, remaps palette ids into the live parent, publishes the quadrant, and only then clears the child's durable `ApplyToParent` obligation.

### Storage worker

The storage worker holds coalesced immutable save snapshots in RAM until the owning
pipeline publishes a checkpoint. It then serializes and compresses the whole batch and
writes its rows in one SQLite transaction. Background loads deserialize block codes
without touching the live block registry; the owning thread resolves those codes before
publication.

The same owner inflates and structurally deserializes compressed sections received from
server assist or the integrated-singleplayer sibling cache. Network and local producers
have separate bounded outstanding allowances. Results carry their world epoch, key,
source, deferred block codes, estimated content bytes, and ready time. The owning thread
rejects cross-world, corrupt, or local-win results, then resolves live ids/flags/tints,
recolours client data, filters skipped runs, and publishes valid sections.

### Local-offer discovery worker

The integrated-singleplayer sibling-cache scanner exclusively owns its read-only SQLite
connection and its discovered-key set. It never touches `LodWorld`; the owning thread
applies each published key batch once. A second below-normal worker exclusively owns the
visibility-driven blob connection, caps outstanding reads, publishes key-tagged byte arrays,
and enforces retry cooldowns. Neither SQLite connection is used by the owning thread.

### Server-assist blob reader

The assist reader exclusively owns one unpooled read-only SQLite connection and prepared
blob command. Its single consumer preserves FIFO request order. Queued, executing, and
completed reads share one bounded outstanding allowance. The server owning thread checks
current player/radius policy before admission, publishes packets under its serving
deadline, and turns a reader failure into an explicit retryable response. Per-player
session identity prevents a completed read from crossing disconnect/reconnect, and an
ordered in-flight batch prevents a later refusal from overtaking an earlier read.

### Render thread

The render thread schedules mesh demand, accepts bounded completed mesh data, owns GPU
resources, traverses the LOD tree, and issues draw calls. Snapshot production is bounded
at job boundaries by 1 ms, 2 MiB of estimated retained arrays, and four jobs. Completed
GPU work is bounded at result boundaries by 2 ms, 4 MiB of live vertex/index data, and
four results. One first item may exceed a ceiling so it cannot starve. The complete new
opaque/water pair is uploaded and published before the previous pair is disposed. Work
here is frame-critical even if the game exposes it separately from game ticks.

## Data model

`LodSection` is a 64×64 grid of vertical columns. Each column contains packed RLE runs. A section-local palette maps run ids to live block ids, untinted colors, material flags, and tint slots.

Each section also holds two 4,096-bit snow maps. `SnowStateObservedBits` says a loaded
client/server/savegame column supplied actual vanilla snow state; transient generated peeks leave
it clear. `SnowCoveredBits` carries the yes/no answer and is meaningful only under that
provenance. Keeping the answer outside the material runs lets thin snow coverage survive mip
downsampling even if the snow block itself does not win a material vote.

Level 0 stores the finest LOD representation. Higher levels double horizontal column size. A parent section receives one quadrant from each child. `ApplyToParent`/`MipDirty` preserves propagation obligations across persistence and restart.

Packed section keys contain level, section X, and section Z. `HasDataSet` includes real rows and synthesized ancestors so the quadtree can descend without loading every section into RAM.

## Persistence

The cache uses SQLite with one row per level/section coordinate. Palette block codes, not numeric block ids, are stored because ids are world- and registry-dependent.

The serialized blob contains:

- Palette codes, colors, and material flags.
- Per-column run counts and packed runs.
- Captured-column bits.
- Optional append-only observed-snow provenance and snow-covered bitsets.

The format-4 snow tails are backward compatible. Old readers ignore data after captured bits.
Current readers treat a missing tail as unknown and reject a partial one. A provenance-only
0.4.43 row is also downgraded to unknown because provenance without its paired yes/no answer
cannot safely assert bare terrain. The authoritative compatibility reasoning is recorded in
`dev/WIRE_HISTORY.md`.

Database schema meaning, blob format, and assist protocol are independent compatibility numbers. Their authoritative history is `dev/WIRE_HISTORY.md`.

Unreadable or semantically outdated cache data may be discarded and rebuilt from future capture. Any such destructive compatibility action must be explicit and measurable.

## Mip propagation

Each group of up to four child columns is merged by vertical boundary slices. A slice survives by majority occupancy, with a reduced threshold at incomplete captured frontiers. Adjacent slices of the same block merge back into a run.

Propagation keeps the child's pending flag set while work is queued or executing. A content revision increments whenever `MarkChanged` accepts a live section mutation. Worker results carry that revision and a world epoch; failed, stale, or cross-world results cannot clear the obligation. Parents are pinned in RAM until their in-flight child results complete. The expensive boundary sweep is off-thread; palette remapping and atomic column-array replacement remain on the owning thread.

## Rendering

The renderer uses a quadtree over section levels. Distance selects the desired detail level. A parent remains as coverage until the required child slots are ready, preventing holes during level transitions.

Renderer resource publication/removal, frame preparation, opaque/water drawing, clear and
disposal cross one path coordinator. The default visible path mirrors CPU-approved opaque terrain
into regional GPU arenas and submits it through indirect multi-draw. Clustered packed geometry is
the required product opaque representation. Missing packed data or any arena, upload, shader or
draw failure suppresses the affected cached opaque draw and reports a required-path failure; the
expanded-indirect and per-section opaque renderers cannot silently substitute. This deliberate
development invariant keeps a broken product path visually obvious. An explicit diagnostic mode
may disable the packed path, but it must name the failure and leave cached opaque terrain absent.
The old per-section `MeshRef` allocation/publication lifecycle remains transitional scaffolding;
it has no visible opaque draw authority and is scheduled for physical removal. Direct OpenGL
probes share exact capture, ordered restoration and verification of every binding they touch.

Opaque and translucent terrain use separate mesh buffers and passes. Seasonal/climate tint data is refreshed from live game color maps and applied in the shader. The camera uses relative section transforms so large world coordinates do not enter mesh vertex data. Cosmetic terrain noise combines section-local vertices with a stable section world origin; it must not sample camera-relative geometry coordinates.

Snow is surface appearance, not LOD geometry. Capture may retain a snow-layer run for backward
compatibility, but current meshing emits no slab, cube, wall, or occlusion cover for it. When an
observed column is snow-covered, the existing highest surface carries the fourth material band;
otherwise the shader uses the snow threshold stored in the climate field at that terrain
position. Frostable tint slots carry a separate material bit, and the shader derives vanilla-like
frost strength from that cell's current temperature, altitude, season temperature, and value
noise before composing it over the ordinary live seasonal tint. Snow therefore does not freeze
or replace the seasonal color system.

Cached water uses dedicated surface and depth programs. OIT is the normal product stage; the
named opaque pipeline is retained only as an explicit dedicated-shader comparison. The legacy
water shader selector is retired. When a requested surface, liquid-depth, junction, repair or OIT
stage is unavailable or fails, cached water and thin cover are suppressed and the required-path
failure is logged. No older water renderer is selected automatically.

Farseer terrain remains opaque fallback scenery, but its ownership seam has a separate
atmospheric volume. The stable 32-block replacement proof emits the exact directed boundary; its
paths are simplified, rounded and resampled into one bounded RGBA field carrying signed lateral
distance, seam-ground height, conservative skip distance and open-end fade. A full-screen
depth-aware raymarch integrates this continuous medium once, so there are no internal sheets,
corner caps or alpha-stacking intersections. Organic billows and rim wobble shape the outside;
a broad width-normalized core guarantees extinction at the exact handoff. The veil draws at
`AfterOIT` order 1.0, after the water capture at 0.99, into a single-color framebuffer attached to
primary RGB. It samples primary depth read-only and never writes primary alpha or depth. Its
explicit single-attachment blend state must not be replaced by the engine's SSAO-aware general
helper (G217-G222, G244-G245).

The settled near handoff is exclusive per-vanilla-render-chunk ownership. Cached terrain
covers uncertain/unready cells, vanilla owns confirmed render-ready cells, fully replaced
cached meshes are skipped before submission, and only mixed frontier meshes pay for a GPU
readiness mask. Per-cell ownership is the default; the measured radial cutoff remains the
explicit fallback. Visibility/ownership remains separate from mesh residency and
persistence; see `dev/plans/PLAN_CHUNK_AWARE_VANILLA_HANDOFF.md`.

Ownership is decided each frame by the preparation at Before/0.994, which has to precede
vanilla's liquid-depth pass at 0.995. The engine moves the local player later in the same stage
(Before/1.0) and fills its frustum culler only after that, so a loss-only late range check at
Before/1.001 re-runs the exact range sweep whenever the physics step changed the player's block
and publishes the ground texels before anything draws. Water's footprint follows at the next
preparation, so every water pass in a frame reads the same footprint.

Opaque terrain faces use outward counter-clockwise winding and render with GPU back-face
culling enabled. Water and thin/cutout surfaces stay two-sided. Selected opaque sections are
then submitted front-to-back from a reusable allocation-free ordering list so nearer depth
can reject farther fragments; the translucent water pass retains traversal order. The whole
cached pass runs at opaque order 0.38, immediately after vanilla terrain at 0.37, so current
chunks populate depth before cached fragments hidden behind them reach the shader. The
renderer can be re-registered at its old 0.36 order with `.dlocclusion off`; re-registration
is required because the engine sorts a renderer only when it is registered.

Post-vanilla ordering supplies the depth used by delayed exact-geometry occlusion. Selected
ordinary opaque draws are wrapped in asynchronous `AnySamplesPassed` queries; results are
polled only after the driver reports them available, so the render thread never waits for a
same-frame answer. A zero-sample result suppresses later mesh submissions. Hidden sections
periodically draw their real geometry again, making one operation both the visibility probe
and the correct terrain draw for that frame. Water is not queried.

OpenGL query commands cannot leave the render context, so their remaining owning-thread
work is explicitly bounded: at most eight new queries and sixteen result-availability checks
per frame. GPU mesh eviction likewise uses a rolling four-key queue instead of periodic
full dictionary sweeps. CPU section eviction examines two rolling resident keys per game
tick. Both policies trade slightly later reclamation for the removal of collection-sized
frame/tick bursts.

Seasonal/climate sampling uses game APIs and therefore also remains on the owning thread.
Stable published slots and the 128×128 field refresh no more than once every 30 seconds. The field
stores raw temperature, rainfall, spread distance, and a quantized current snow threshold at one
64-block cell per level-zero section edge; one existing texture sample serves both biome tint and
snow. Newly arrived authoritative snow coverage coalesces an earlier field refresh after a
one-second debounce rather than waiting for the next calendar interval. A tint slot registered by
a later cache load bypasses the cadence immediately; sampling still advances one slot or field
row per frame into staging arrays and publishes complete tables/field atomically. Mesh scheduling
retains a section's exact dirty obligation while any tint slot in its palette is unpublished, so
geometry is not first revealed with identity-white tint and recoloured later. Untinted sections
do not wait, and existing parent coverage remains live during a refined replacement's appearance
preparation.

The saved blend-pipeline master controls both seam resources and packed-L0 block textures. Off
gates owning-thread atlas resolution and omits texture-slot arrays from immutable mesh snapshots;
live L0 meshes move through the ordinary bounded remesh path to plain colour. On repairs resident
L0 palettes incrementally before textured publication resumes. The block lookup table is uploaded
to a replacement GPU object and swapped only on success, while a previous table remains available
until old slot-bearing meshes retire. World teardown clears both registry and GPU table state.

Visibility state is fail-open and remains independent from residency and persistence. A
projection change or profile-specific camera threshold advances a scene epoch, and results
from an older epoch are consumed but cannot hide anything. Streamed mesh replacement
invalidates only the replaced section; chunk-dirty events and readiness-mask uploads do not
globally erase unrelated results. This distinction is required for convergence during active
exploration. Query allocation/driver failure disables the optimization and draws everything.

The default `aggressive` policy retains results through rotation, invalidates after two
blocks of translation, checks visible sections every eight frames, hidden sections every
sixteen frames, and shortens hidden probes to four frames while turning. A section with mixed
vanilla/cache ownership always draws, protecting the handoff seam from a whole-section
answer. While turning, a narrow normalized band at the horizontal frustum edges also draws,
protecting newly revealed terrain without sacrificing central or stationary culling.
`safe` invalidates on small camera changes; `extreme` retains results through all camera
motion and deliberately removes the edge guard. `.dltemporal` and
`.dltemporalprofile` change these session-only controls; `.dlinfo` exposes their counters.

The earlier same-frame bounding-box experiment remains a recorded rejection, not a
contradiction: 83% hidden proxy boxes produced no FPS gain because proxy raster, same-frame
dependency and retained submission cost replaced the saved work, and it ran before the
nearby vanilla occluder existed in depth. The accepted delayed path queries the real draw
after that depth exists and skips later CPU/GPU submissions.

The renderer maintains a horizontal world-space rectangle over all opaque and water mesh
keys. Additions expand it in constant time; removing an extreme marks it for one rebuild
from the surviving keys. Ordinary frames derive the farthest required distance from the
rectangle without scanning resident meshes. The camera far plane rounds upward in
512-block steps, grows immediately, and shrinks only after a lower step remains stable for
five seconds. The shader's effective far edge remains continuous, and `.dlfar` remains an
explicit culling/far-edge cap rather than a different residency policy.

Render-dirty membership is exact owning-thread state, while scheduling uses a separate
nearest-first priority index. New dirty keys enter incrementally. Existing priorities
rebuild only after the camera crosses a 256-block cell, detail distance changes, or the
world is cleared. A dequeued heap entry must still exist in the exact set, and a key with
mesh or load work already in flight is restored rather than losing its dirty obligation.
The scheduler examines only a finite prefix sized to include the bounded in-flight work.

Mesh jobs estimate every array they retain, including immutable run and column arrays
shared with live sections. Completed results estimate only live vertex/index counts, not
pooled backing capacity. Telemetry records scheduled/uploaded items and bytes, pending
bytes and oldest age, direct GL upload calls, and resource disposal separately. The
frame-local budget state is a value type so enforcing the limits does not create steady
render-thread heap traffic.

Visibility, residency, and persistence are different concerns:

- Visibility decides what is traversed and drawn now.
- Residency decides which CPU/GPU resources remain available.
- Persistence decides whether a section can be reconstructed after eviction.

They must not share one timestamp or state flag if doing so makes turning the camera trigger remesh storms.

Persisted mesh demand is likewise independent of draw visibility. Exact loadable/offered rows are
tracked separately from structural quadtree ancestors. Two bounded eight-lane planners split one
fixed allowance: an inner foundation advances the first configured band through L0 even while
vanilla suppresses it, while the outward wave pipelines nearer refinement with the next coarse
band. The foundation receives 24 of 32 unresolved slots and six of eight new requests per frame;
the outward reservation retains at least one unresolved slot per lane, so prioritizing near
sharpness cannot stop panoramic progress. Camera orientation is not an input. Both feed exact render-dirty ownership before the
empty-mesh return and never bypass asynchronous loads, snapshot/upload budgets, or parent coverage.

Persistence has its own monotonically increasing per-section revision, separate from the
content revision used by mip jobs. This distinction is required because clearing the
persisted `ApplyToParent` flag changes a row without changing terrain content. Snapshot
enqueue reserves a revision but leaves `SaveDirty` set. Normal mutations stay solely in
authoritative RAM until a 30-second checkpoint begins. The owning thread freezes a bounded
oldest-first batch—up to eight snapshots per pump, subject to its elapsed-time/byte admission
budget—because live section and registry state cannot be read safely by the worker; serialization,
compression, and I/O do not run there. A drained checkpoint can be followed immediately when more
work is ready, while an idle pipeline retains the coarse cadence. One checkpoint admits at most
256 distinct dirty keys. The storage owner
coalesces newer pending snapshots for the same key and publishes the completed checkpoint
as one SQLite transaction. Additional dirty keys remain in RAM for the next checkpoint.

Every executed snapshot receives a success/failure acknowledgement. Only a successful
acknowledgement matching the current persistence revision clears dirty state; stale success
and all failure paths retain it. Failures retry with bounded exponential delay. A successful
local write retires a foreign fallback only after that acknowledgement. A client and an
integrated-server cache are separate active pipelines and therefore each owns its own
checkpoint transaction when both are capturing.

Shutdown applies the same protocol rather than using a separate best-effort path: drain
accepted writes, publish their acknowledgements, queue remaining dirty revisions, and
repeat until clean or the fixed deadline. A timed-out close reports every unresolved key
and revision before world state is cleared. Persistence revisions are runtime identity,
not part of the SQLite schema, section blob, or assist protocol.

## Optional server behavior

Server capture and serving are additive. Players without the mod remain unaffected. A first server
offer or a parent merge only fills missing columns. A newer durable server L0 may replace the
columns it carries only if the client's content revision has not advanced since submission; later
client observation wins that race, and remote data never erases client-only columns or observed
snow.

Savegame sweeping may load only terrain already known to exist with a safe generated neighborhood.
Transient generation uses `PeekChunkColumn` and must not write generated terrain to the savegame.
Runtime absence verification measures this promise, and reports inconclusive when another generator
was already active.

`/dlworldgen` is the sole deliberate terrain-writing exception. After a permitted player prepares
and confirms the permanent operation, it requests real chunk columns with `keepLoaded: true`, works
in 16×16-chunk tiles, and records durable progress. A circle is the default: the player's tile is
first, tiles advance through clockwise circular radial bands, and columns are nearest-first within
each tile. Engine-queue, capture, persistence, server-load and disk-space gates bound the job. It
can pause, resume and stop; an interrupted plan is offered after restart and never resumes silently.
Kept leases are released through the validated force-loaded-list seam only after the job's exact
capture/durability obligation is safe. A server-cache row alone is not completion provenance,
because transient peeks populate the same cache.

After the sweep has built its generated-column map, dormant snow refresh is change-driven rather
than a perpetual terrain scan. Loaded chunks take the exact path through vanilla's chunk-dirty
event. Every 30 seconds the server reads public regional snow-accumulation snapshots, reduces
corner deltas to accumulation/melt band crossings, and starts a finite campaign over eligible
existing columns. One dormant map-region canary is loaded per poll so unloaded weather history
eventually becomes visible. Campaign work is rate-limited by `RefreshColumnsPerSecond` (default
1, clamped 0–16), shares the sweep's 1 ms owning-thread issue budget, and cannot generate an
absent column. There is no “can accept snow” classification: unknown, wholly bare, wholly covered,
and mixed observed columns already provide the safe directional filter.

The server must answer every accepted section request, including explicit refusal. Silence strands the client's in-flight slot indefinitely.

Persisted changed level-zero rows are offered live to connected clients with the
append-compatible refresh flag. Only L0 is transferred; each client rebuilds its own parents.
A replacement may overwrite an older remote/local row only if the submitted content revision is
still current, so a later client capture remains authoritative. The remote-update route remains
live until the exact replacement persistence revision is acknowledged.

## Settled decisions register

1. **Vanilla-server compatibility is a product requirement.** The client pipeline cannot depend on server installation.
2. **Optional server assist is additive.** It may improve coverage but never become required for ordinary client capture.
3. **Block codes are persisted; block ids are resolved live.** Numeric registry ids are not stable storage identity.
4. **The block registry remains on the owning thread.** Some registry reads lazily mutate internal engine state.
5. **OpenGL work remains on the render thread.** Workers produce arrays, not GPU objects.
6. **A parent covers until children are ready.** Detail transitions may be temporarily coarse but must not open holes. Since 0.4.135 it covers only the quarters whose children are waiting and descends into the rest whenever the clustered path, which can draw a quarter exactly, is drawing; any other opaque path and `.dlstandin off` keep the whole-footprint cover (G269).
7. **Local observed data wins over remote offered data.** A remote source cannot overwrite newer client truth.
8. **Sweeping must not generate terrain.** Frontier columns without a complete known neighborhood are skipped.
9. **Transient generation must not persist world terrain.** The LOD cache is the only intended output.
10. ~~**Competing LOD mods cause this renderer to defer.**~~ **Superseded by 55 (2026-10-10):** the mod never steps aside; it names the other mod and the player keeps one.
11. **Performance work is evidence-driven.** Count budgets are not accepted as frame budgets without elapsed-time measurements.
12. **Owning-thread install drains are FIFO, time/byte bounded, and progress-guaranteed.** One oversized oldest item may exceed a tick's ceiling; later work waits.
13. **Foreign decode acceptance is not publication.** Request responsibility and source
    fallback survive background decode until the owning thread installs or terminally
    rejects the exact result. Local observed data still wins the race.
14. **Capture publication is boundary-budgeted.** The owning thread stops after its
    elapsed-time, raw-run-byte, or item ceiling. One admitted result remains atomic and
    may exceed a ceiling; later results wait under combined job/result backpressure.
15. **Render-dirty membership and priority are separate.** Exact membership owns the
    obligation; a coarse-cell-refreshed heap orders available work. Stale or temporarily
    blocked heap entries cannot clear the exact dirty state.
16. **Mesh production and upload are boundary-budgeted.** Time, retained/uploaded bytes,
    and item caps all apply. One atomic first item may exceed a ceiling; later work waits.
    A replacement becomes live before the previous GPU resources are disposed.
17. **Save enqueue is not durability.** `SaveDirty` remains the exact reconstruction
    obligation until the storage owner acknowledges the current persistence revision.
    Failures retry, superseded pending snapshots coalesce, and close either reaches clean
    state or reports exact unresolved revisions.
18. **Near terrain has one renderer owner per vanilla chunk.** The intended handoff keeps
    uncertain cells cache-owned, transfers confirmed cells exclusively to vanilla, skips
    wholly replaced cached meshes, and masks only mixed frontier meshes. Ownership does
    not itself evict resident cache resources.
19. **Opaque cached terrain rejects back faces and submits nearest first.** Outward CCW
    winding makes culling safe for all six solid face directions; water and thin surfaces
    remain two-sided. Front-to-back ordering affects opaque submission only and reuses its
    storage rather than allocating per frame.
20. **Ordinary persistence is a coarse RAM checkpoint, not a mutation stream.** Each active
    pipeline starts no more than one checkpoint every 30 seconds, freezes no more than one
    section per tick, caps the retained batch, and commits it in one storage-thread SQLite
    transaction. Shutdown remains the explicit immediate durability boundary.
21. **Collection maintenance is rolling where reclamation may lag safely.** Mesh eviction
    checks four keys per frame and CPU section eviction checks two per tick. Seasonal tint
    tables refresh one slot per frame on a 30-second cadence. Full periodic sweeps are not
    reintroduced merely for exact reclamation timing.

22. **Cached terrain carries no per-position light, and water is the one exception.** One
    sky-exposed level from the world's own ramp multiplies every cached surface; nothing in
    the capture format stores a light value. Submerged ground is shaded anyway, because water
    absorbs one light level per block and the depth is arithmetic on water runs the cache
    already holds - so it needs no capture change and no re-exploration. The factor is baked
    into the stored colour at mesh time, which is exact rather than an approximation:
    `SunBrightness` is the world's MAXIMUM sun level rather than the clock, and with no block
    light vanilla's own light maths is linear in that level. Overhangs, cave mouths and
    foliage remain unshaded; only water is derivable this way.
23. **A seam can only land on a 32-block vanilla chunk plane**, because ownership is decided
    per chunk. That makes it a STATIC, section-local property available when a mesh is built,
    unlike the blend band, which is a distance field rebuilt per frame from vanilla's current
    footprint and moves with the player. Mesh detail that only matters at a seam is therefore
    confined to that grid rather than paid for everywhere or gated on the band: cached water
    keeps one quad per block within a block of it so the surface can carry the engine's own
    liquid warp, which measured +0.99% of the mesh against +16.32% for doing it everywhere.
24. **Water is not shaded by its normal, because vanilla's is not.** `chunkliquid.fsh` has no
    normal term at all. This is invisible while cached water is a flat plane and becomes a
    bright crease along every quad boundary the moment the surface is displaced, so the two
    must stay in step: any future change that tilts cached water must leave its shading alone.
25. **Vanilla's shoreline foam is a shallow-water term and must not be applied to open water.**
    The engine reads its depth buffer, caps the reading and multiplies by 1500, so anything
    more than a block or two deep drives the term to exactly zero. A shader with no depth
    buffer to read has to supply the DEEP answer, not the shallow one; substituting zero depth
    pins the effect at maximum and adds roughly a third of the water's own brightness to every
    lake and sea.
26. **Required renderer paths fail visibly during development.** Clustered packed terrain and
    dedicated water suppress cached output and report a named required-path failure when their
    selected resources or stages are unavailable. Expanded-indirect, per-section opaque and
    legacy water rendering cannot activate automatically. An explicit diagnostic comparison
    must say which path it selects.
27. **A missing vanilla neighbour is not an ocean shoreline.** The liquid tessellator may emit
    a vertical side against a substitute empty chunk when real neighbour data is absent. Only an
    outward horizontal liquid face at such a genuinely missing client chunk is suppressed. A
    loaded empty neighbour, top/bottom face or interior liquid face remains engine-owned.
28. **Water continuity must not redefine terrain ownership.** A same-frame water correction may
    use immutable vanilla images inside the dedicated water stage, but water development does not
    add weaker facts to the shared readiness mask or change ground ownership, publication or
    stabilization semantics. Version 0.4.38 crossed this boundary and produced severe terrain and
    seabed holes; 0.4.39 completely restores the 0.4.37 terrain-safe state. Any future terrain
    ownership change is separate work requiring explicit owner authorization and terrain-first
    runtime evidence.
29. **Observed snow provenance and snow coverage are separate facts.** Generated peeks remain
    unknown; loaded captures may assert bare or covered. Both facts persist and propagate, and
    a coarse parent may assert either only when all contributing captured children were observed.
30. **Snow changes surface material, not topology.** Snow layers do not add LOD geometry. Actual
    observed coverage marks the existing top face; unknown terrain uses a spatial climate
    threshold. Frost composes over live seasonal tint.
31. **Dormant snow refresh follows weather transitions.** Loaded chunks recapture from dirty
    events; unloaded regions use 30-second snapshot signals, finite rate-limited campaigns and
    sparse canaries. Continuous full-world column cycling is intentionally absent.
32. **Live server refresh transfers durable L0 only.** Connected clients may replace older rows
    after a refresh notification, but local capture wins revision races and mip ancestors rebuild
    locally. Since 0.4.126 a syncing client learns of those rows from versioned spans (decision 52).
33. **Range ownership is decided from the player block the engine will draw with.** An ownership
    decision that predicts vanilla's range clause must use the block position the culler is
    given, which exists only after the player's physics step at Before/1.0. The preparation stays
    at 0.994 for the water passes; the late range check at 1.001 is loss-only, goes through the
    ordinary publication handshake, and defers water's footprint by one frame (G170).
34. **Distant anti-aliasing belongs to the pixels cached terrain drew.** A depth snapshot taken
    before the first cached draw decides which pixels cached terrain drew (nearer than the
    snapshot). Only those, and sky pixels beside them, are nudged, blended and written back;
    vanilla terrain, creatures and water keep the pixels they were drawn with. Strength follows
    on-screen block size, from the live projection and render height against the player's reach,
    never a distance in blocks, so it holds at any vanilla view distance, FOV or render scale.
    History reaches full share before the nudge begins, is re-sampled by Catmull-Rom, and settles
    fully only once the whole camera holds still; sharpening applies to the output, never to the
    history (G175).
35. **Automatic LOD thresholds follow the screen.** L1 is where a level-0 column reaches the target
    on-screen width (1.5 px by default) and each later threshold doubles it, so every level hands
    over at the same size on screen. Level 0 is held past the vanilla view distance, the blend band
    and one section, because band textures exist only on level-0 quads; that floor holds L1 alone,
    and a later level moves only where L1 would otherwise pass it (0.4.169, G294: until then the
    floor started the doubling and moved every level). The presets set the target (decision 63).
    `Level0Pixels` can hand L1 alone over at a finer size than the target, with every later level on
    the target; at or above the target it changes nothing (0.5.2-dev.32, decision 79).
    The player's own thresholds stay in the file for when automatic is off.
36. **A block is recorded as what it shows.** A block whose look lives in its block entity has no
    type-level colour, so capture reads the entity where the job is created and records a chisel as
    its most visible material: the eligible material with the most exposed voxel faces, summed per
    block, ties to the first. Server and client then store the same ordinary block, and nothing on
    disk or on the wire changes shape. The chisel's own flags still decide the column's snow. A
    block-entity block that reaches a type-level colour takes another of its own textures or neutral
    grey, never the missing-texture image; a plain block whose own answer is that image (a removed
    mod's block) keeps it, matching what the game draws up close (G180-G182).
37. **Settings has one editor and each setting keeps its real owner.** The guarded in-game
    **Landscapes** tab and `.dlconfig` compose the same editor; the command remains the fallback if
    Vintage Story's private Settings header seam moves. The Vanilla distance marker writes the
    actual game setting with the game's range, step, mouse-up commit and Custom-preset side effect,
    so mod Cancel never rolls it back. Its neutral visual band ends before the coloured L0 band.
    The saved pause-loading choice reuses the same bounded owner-thread LOD work from a render stage
    at 50 ms cadence; it never unpauses or advances simulation (G184-G186).
38. **Real terrain generation is explicit and permanent.** Savegame sweeping, `/dlgen` and every
    automatic frontier path retain the generates-nothing promise. `/dlworldgen` alone may write
    new terrain, only after a player with `controlserver` privilege prepares and confirms the area.
    Its durable plan, kept leases and job-owned persistence obligations make pause, resume, stop and
    restart recovery bounded and visible; no interrupted job resumes silently (G193-G197).
39. **The frontier yields; explicit jobs own generation authority.** A future travelling frontier
    may borrow otherwise idle generation capacity but never holds the exclusive authority merely
    because it is enabled. It yields immediately to `/dlworldgen` and `/dlgen`; simultaneous
    producers cannot make each other's provenance, completion or absence diagnostics ambiguous.
40. **Silhouette height truth is ordered, and accelerators are optional.** Captured terrain wins,
    then the engine's own Terrain-pass preview, then an accepted accelerator. Horizons prefers
    Watersheds' native sampler when both supported samplers are installed and accepts Algernon's
    Terrain Sampler when Watersheds is absent; neither is a dependency. Accelerator work stays off
    the main thread, and one named failure disables that adapter for the session and returns to
    previews. Representative shape is the product requirement; it is not voxel-LOD truth.
41. **Silhouette delivery is demand- and session-owned.** A current peer offers tile revisions and
    answers bounded nearest-first requests; every accepted key ends as success, explicit refusal or
    bounded retry. Transport generation and world-session identity are append-only protocol-1
    fields, so a stale world cannot release a current request slot. An older peer's direct-push
    packets remain a deliberate compatibility path. Dedicated servers offer the feature only after
    explicit admin opt-in and clamp reach; integrated/LAN servers retain the automatic default.
42. **Ready real terrain owns the Farseer join; only the unresolved edge slopes.** Farseer is a
    separate fallback height field, never section-cache data and never terrain ownership. It may
    not remain visible over ready vanilla or LOD terrain, including below excavated vanilla ground,
    but it remains until live replacement coverage is proven so a pending mesh cannot expose sky.
    At an unresolved frontier, an adjustable buried apron slopes only the near Farseer edge down;
    the distant field keeps its representative height. A global sink, visible join bands, exact
    coplanar contact and a separately visible skirt are rejected designs. The cached fade and
    Farseer pass retain the shared classic-colour handoff, and the existing stepped far-plane policy
    owns both extents.
43. **A silhouette off switch removes the feature's live cost.** It sends one final off demand,
    then clears client offers, requests, tile data, worker obligations and GPU meshes; its render
    pass returns without GL work, its shader is not compiled merely because the saved switch is on,
    and its extent contributes nothing to projection. The server drops that player's demand and is
    idle when nobody asks. Stored server tiles remain reusable. Terrain Ahead is an independent,
    later feature with a separate switch and acceptance.
44. **Farseer is intentionally coarse and incrementally regenerated.** Representative rolling
    shape, not terrain detail, is the requirement. A tile stores 16/8/4-quad meshes and draws one;
    outline detail chooses by projected size, while Hill softness changes broad worker-only
    feathering. Decode and mesh work stay capped off-thread, owner-thread snapshots/publication and
    uploads stay bounded, shape changes debounce and roll through dirty tiles, and reach changes
    retain the intersection instead of clearing the disc. The client tile store is lazy and
    off-owned: it opens only for an enabled offered feature and closes with live state on off/world
    teardown.
45. **Farseer suppression is proven by the exact installed mesh, at every LOD level.** Each L0-L6
    mesh result carries a compact 32-block mask derived from the opaque top surfaces the worker
    actually emitted, and that immutable mask travels through publication with the mesh identity.
    Suppression selects a distance-appropriate resident target from camera position, then a
    coarser resident parent, then finer resident descendants. Cached data, requested work, mutable
    section contents, current-frame draw selection, frustum state and camera yaw are not ownership
    proof. Unknown or partial cells fail open and keep Farseer (G212-G215).
46. **Farseer ridge contrast is world-directed and geometry-free.** The fragment shader
    reconstructs the coarse surface's geometric normal, shades it from a world/sun direction and
    adds gentle world-distance depth separation. Contrast may not depend on camera yaw, and it may
    not add terrain detail merely to distinguish overlapping hills (G216).
47. **The Farseer/LOD seam veil is derived from ownership but never changes it.** The exact stable
    32-block replacement answer emits a unique directed boundary. Maximal paths become a centreline
    by a fixed-window moving average of the staircase, corner-cut once and densely resampled; only
    true open ends fade longitudinally. The fog spills visually across both owners, with a wider
    shoulder over Farseer, but never suppresses more terrain, invents a boundary beside a missing
    tile or dilates ownership. Surface paint, hard outer walls and ownership dilation are rejected
    designs (G217, G221-G222).
48. **Seam fog is a post-water RGB overlay with read-only depth.** It draws at `AfterOIT` order
    1.0, after the water capture at 0.99, so water cannot repaint the seam over it. It marches at
    half resolution into its own two-target framebuffer (premultiplied fog, and each ray's length)
    with blending off, then a depth-aware upsample composites into a framebuffer that owns only the
    primary `ColorAttachment0`, with premultiplied blending configured explicitly. Since 0.5.3-dev.71
    the upsample resolves into the fog's own memory and a separate composite pass blends it
    (decisions 106-107). Both passes
    sample primary depth read-only; the composite writes RGB only and preserves primary alpha/depth.
    A shader/draw/GL failure disables Farseer for the session rather than continuing with a
    plausible no-fog fallback. Fog work may not change water shaders, water depth/revealage, water
    ownership or the shared terrain readiness mask (G218-G220, G250).
49. **Seam fog is one continuous field and one integrated medium, not layered geometry.** An
    owning-thread snapshot copies the traced paths and all live seam-height inputs. One bounded
    worker rasterizes them, runs a separable squared Euclidean distance transform, measures how far
    the real staircase strays from the centreline, and converts the field to half floats; results
    carry a revision, stale work cannot publish, and only the render thread uploads the `RGBA16F`
    field and the baked, mipmapped 3D noise texture. The field is eight blocks per texel unless the
    reach needs more, bounded at 2,048x2,048. Farseer waits for the first valid field, while an
    established field may remain during replacement. Card/sheet intersections, corner fans and
    horizontal slices are rejected because source-over accumulation exposes them as hard gradation
    lines (G244). The medium has two parts with separate densities (0.4.125). A **seam strip** a few
    blocks deep hides the seam on its own: its vertical column is 3.5 optical depth over a band of
    the measured stray plus a small margin, noise varies but never opens it there, and past the band
    it frays out in lobes (G245, G247). It rests on the surface each ray lands on near its landing
    point, clamped to the sampled seam height, and march steps may not jump it (G252-G253, G386). The
    **bank** is scenery: over a core of the measured stray plus a margin it does not thin, beyond it
    it fades exponentially, coverage erosion turns its rim into strands, and a faint haze continues
    the fade. It is quoted along a level crossing, not its vertical column, so it stays see-through
    from the ground (G251). A dense body filling the bank's full height is rejected as a painted wall
    (G246). Sunlight with one probe toward the sun shades both below the horizon fog colour. Steps are
    optically thin in dense fog, grow with distance in thin fog, and are sampled at their middle
    (G249). `Fog quality` controls march precision; the old persisted `FogLayerDetail` name remains
    only for settings compatibility.
50. **The seam fog's outline is a function of the terrain, not of the view.** It is built from every
    Farseer tile within reach (or, without Farseer, every tile of decision 57's disc), whichever way
    the camera faces; each tile caches its replacement
    coverage, refreshed as it draws or a few off-screen tiles per frame. Every point of the
    centreline depends only on the staircase near it, and the field's texel size is fixed by the
    reach. The frustum, camera yaw and the momentary extent of the tile window may not move it; the
    only legitimate movers are real ownership changes and the billows' drift (G248; the fog-side
    counterpart of decision 45).
51. **Fog left behind by a moved seam dissolves; fog over a new seam appears at once.** A field is
    never simply replaced. When a build begins, the render thread snapshots the shown field and any
    residual still fading, and the same worker carries them onto the new field's lattice as a
    residual. Its weight is the old fog's open-end fade plus a head start for the build's own time,
    or what an earlier residual had left, and it is zero wherever the new field is unchanged. The
    shader subtracts the fade durations elapsed since the build began, applies the weight to the old
    bank's envelope and, squared, to its strip, and shows the thicker of old and new. A second
    update arriving mid-fade carries the fade on instead of cutting it (G254). Fields on different
    lattices, which only a reach change produces, do not blend. The new seam is never left
    uncovered while old fog fades.
52. **A returning client is owed exactly what its server's cache changed since it last caught up.**
    Every server-cache row carries a version that only grows, committed with the counter in the same
    transaction, and the cache has a generation that changes whenever its versions stop being one
    ordered lineage (a format purge, or a write by a build without versions). A client records the
    generation and version it caught up to, plus the held sections announced but not yet merged and
    saved, and writes a span's debts with its version in one transaction. The server answers a join
    with every level-0 section written since that version, then keeps each player's live spans
    contiguous: joins and broadcasts share one FIFO and are applied in that order. A client with no
    record, or one for another generation, re-checks every section it holds, newest winning (owner,
    2026-09-22). This was chosen over keeping what it has; the re-check is resumable, so it happens
    once. A debt settles only when a copy at least as new as announced is durable (G16, G7); a merge
    frees its fetch slot at once (G256). Owed sections are fetched nearest first, inside the serving
    radius. Integrated play does not take part, because the sibling cache's rowids already say what
    changed.
53. **The mod rests the game's chunk thread, and only where the engine would spin** (owner,
    2026-09-28). With one world-generation thread on 8+ logical processors the engine re-scans
    parked neighbour requests back to back while players explore (G261). A postfix on the queue scan
    sleeps the thread for the engine's own `ServerThread.SleepMs` after a pass that found nothing and
    only while the engine's interval is negative; a pass with work never rests, and generation order
    and output are untouched. It is on by default where this mod's server side runs, switchable per
    session (`/dlchunkrest`) and removable by config (`RestIdleChunkThread`). Enabling a second
    generation thread also stops the spin but changes terrain, and was rejected (Session 91). The
    hook sits on the scan, not on the interval getter, because the getter can be inlined (G262).
54. **The all-cores garbage collector is offered by editing the game's own start-up file, opt-in**
    (owner, 2026-09-28). The collector is fixed when the process starts, so a running mod cannot
    choose it; `Vintagestory.runtimeconfig.json` beside the game is the only place that sets it for
    every later start without a launcher. The Performance tab's switch, off by default, adds
    `System.GC.Server` with a marker property naming this mod, keeps a one-time backup, and switching
    off removes only what the mod added; a collector property set by anyone else is never touched.
    Each client start keeps the file in step with the setting, because a game update replaces the
    file. A file that cannot be read or written leaves the setting unchanged and says why. Only the
    adaptive Server GC is offered: a larger gen0 budget and a fixed heap count both lengthen pauses
    (G265).
55. **This mod never steps aside for another LOD mod, and keeps no switch to** (owner,
    2026-10-10; supersedes 10). Two LOD mods drawing at once still fight over the far plane, but the
    player manages the mod list: a known LOD mod that is switched on (`OtherLodMods.Known`) is named
    in the log and in a login notice offering only OK; without one, a general reminder can be
    dismissed (`HideLodModNotice`), which never hides a named conflict. A mod whose own switch reads
    off does not count; "cannot tell" counts as on. Detection is the known list only: scanning other
    mods' code was rejected by the owner.
56. **Mod shaders are first built on the engine's shader reload, never at mod start** (2026-10-13,
    G274). Every failure reports at full volume; nothing is excused as a provisional attempt. A
    first-frame fallback covers a session the reload never reached.
57. **The seam fog does not need Farseer** (owner, 2026-10-14; 0.4.146). Its outline is the cached
    terrain's ownership edge, which Farseer's tiles only framed. With Farseer off, or on with no tile,
    the fog traces that edge over every 512-block tile in a disc to 0.75 of the cached far distance
    (where cached terrain fades into the sky); a cell outside the disc is no owner, so the rim never
    draws fog; heights are the highest cached surface at each 32-block corner, with no globe drop.
    Farseer's tiles take over the moment they arrive. Farseer off frees only Farseer's meshes; the fog
    switch off frees the fog. Its colour is the game's natural fog colour (owner, 2026-10-16), with
    the player-local darkening taken in part since decision 59. Loading Farseer's tiles only to shape
    the fog was written and rejected for this.
58. **Without Farseer, mist hangs down the cached terrain's wall as a veil** (owner, 2026-10-18;
    0.4.149-0.4.156). Past the cached edge stands a wall from the lip to y = 1, every column's foot.
    For a field built from that edge only (`fogCurtainActive`), the fog hangs a curtain over it: a
    sheet from just behind the outermost stretch of wall outward, dense in falling streams and nearly
    clear between them, so the wall shows dimly (owner: less coverage looks more real; it is never
    hidden whole). Beside empty sky the bank's floor curves down past the band so the fog rolls over
    the lip, and the dense strip ends there. The curtain never rides the wind: it crosses the top
    slowly along a path in the edge's own frame, falls at the drift dial's pace, is bent by a slower
    unseen eddy field so its shapes change as they fall, and ends in tendrils 48 blocks below the foot.
    Farseer's ground hides the wall, so Farseer's fog has no curtain and is unchanged. Rejected: a
    cross-faded flow map, the nearest edge point as place everywhere, a bent dense strip, and tendrils
    cut from the flowing pattern (G281-G283).
59. **The seam fog takes the player's own weather and cave darkness only in part** (owner,
    2026-10-18; 0.4.152). The game's fog colour includes modifiers describing only the player's spot
    (`weather`, `desertstorm`, `lightningambient`, `blackfogincaves`; G284), which turned the whole
    horizon bank grey. `LodSteadyFogColour` repeats the game's blend with those at 30% of their weight;
    time of day, the world's saved ambient and water or lava over the eyes count whole. The cached
    terrain's own haze keeps the game's colour.
60. **The mod never reads, moves or deletes anything under its old id** (owner, 2026-10-19; 0.4.160).
    `vintagehorizons` is the original Vintage Horizons' own folder and settings, so a take-over could
    only ever touch another mod's data after release (G276). The id survives only to name the original
    on the login notice. Rejected: a copy limited to files proven to be the fork's.
61. **A client outside the protocol's bounds gets no reply** (2026-10-18; 0.4.161, 0.4.163-0.4.164).
    The server accepts what the mod's own client can send with headroom - 64 keys per section or tile
    request, 256 queued per player, one hello per connection, an unchanged silhouette request once per
    5 s from the last one acted on - and ignores the rest without answering, because answering it is the
    cost (G288). The bounds are checked on the network thread where the size alone decides.
62. **For release, the section list and change notices cover the whole world** (owner, 2026-10-19).
    The serve radius limits which terrain is sent, not the keys a modded player hears about. Filtering
    the list or the notices by radius breaks section sync (G289), so it waits for a design in which the
    server remembers held-back changes per player across sessions; the README tells admins, and
    `EnableServing: false` stops sharing entirely. Rejected for release: filtering the list, the
    notices, or both.
63. **A preset sets the whole picture, keyed to the screen; Quality is the default** (owner,
    2026-10-19; 0.4.168-0.4.169). A preset (`LodPreset`) sets the seven feature switches, the cached
    draw distance, Farseer and its reach, the seam fog and the automatic LOD target, and switches
    Automatic on; the player's own distances stay underneath. Performance: 2,048, Farseer to 4,096,
    no fog, 3 px. Balanced: 4,096, Farseer to 8,192, fog, 2 px, every feature but seam blending and far
    biome colours. Quality: 8,192, Farseer to 8,192, fog, 1.5 px, every feature but far biome colours,
    which stay an opt-in everywhere. Farseer stays on in every preset, even at the cached distance,
    because it fills the unexplored ground inside it. Quality is what a new install draws and what
    General's Defaults restores (all-cores collection and Developer options excepted), so players see
    what the mod can do; a first-run prompt asks every player once. Rejected: presets storing block
    distances (they would mean something different at every field of view and resolution); Quality's
    reach at 16,384; Balanced as the default. The values above were revised from measurements in
    decision 79 (2026-11-03); the principles stand. The prompt offers all four presets, "Quality (Recommended)",
    and asks again once per preset round (`PresetPromptRound`; round 2 is 0.5.2) (owner, 2026-11-03; dev.45).
64. **The settings window keeps every dial, out of the way** (owner, 2026-10-19; 0.4.166-0.4.175).
    Tabs are General and Generate, plus Developer while General's remembered Developer options switch
    is on; Developer holds every tuning dial in Anti-aliasing, Farseer look and Seam fog sub-tabs.
    General is one title over the distance bar, a rule, and the visual features in two columns with a
    coarse cost word each (Low, Moderate, High; never "Varies"); paused loading and Developer options
    sit in the action row. The window stays 640 tall; labels shrink to fit on one line (G292).
    Rejected: deleting the dials (asked for, then reversed), the Advanced switch, a taller or
    scrolling window. Sampler mods stay optional (silhouette plan D13); the window warns in red when
    the server found neither. Revised 2026-11-03 (owner; 0.5.2-dev.33-dev.43): the presets are a row of
    buttons across the top of General with Custom as a readout, a rule beneath and the version at the row's end; cost
    words are Minimal, Low, Moderate and High from measurements, and the seam fog says Varies; one 22-point heading size;
    Plant Detail on General and the plant switches in a Developer > Plants group; NO SAMPLER in red beside Farseer's title
    with the explanation in its hover; no tip shows while a drop-down list is open.
65. **The game's map layers run one thread at a time** (2026-10-30; 0.5.2-dev.2). With Algernon's Terrain
    Sampler and no Watersheds, `EngineMapGate` holds one lock around `GenMaps.OnMapRegionGen` and around each
    sampler call, point by point. No game code is replaced and no result changes. If the patch cannot attach,
    the sampler is not used and silhouettes build from previews. Rejected: replacing the game's methods as
    Watersheds does (it touches world generation for every mod). G306, G309.
66. **The main log is for players; detail goes to the debug logs** (owner, 2026-10-29; 0.5.2-dev.2). Routine
    lines use `LodDetailLog.Detail`, reaching `client-debug.log` and `server-debug.log` with no setup, because
    the owner relies on numbers landing in a file by themselves. Warnings, failures, what a session is running
    and one hitch summary a minute stay in the main log; `VINTAGEHORIZONS_STATS=1` keeps everything there for
    scripts. Rejected: deleting the detail; a Developer switch that every install must remember. G310.
67. **Reeds and ferns draw as two crossed planes, not cubes** (owner, 2026-10-31; 0.5.2-dev.3-dev.7). `FlagCrossed`:
    at level 0 two planes corner to corner, 2.75 blocks tall (1.25 for sedge, cut reeds and ferns), the layout of the
    game's own far model; past level 0 a mat, opaque for reeds and the old see-through one for ferns. Packed faces
    6 and 7 hold the planes, and the vertex stage turns each toward the camera, so one quad serves both sides. They
    wear the sheet of the plant's `lod2shape`, or a fern's `tall*` frond, cut out by alpha at every level-0 distance.
    The Plant Textures setting (Quality and Balanced on, Performance off) keeps the plain tapered planes as its off
    state, with no remesh. Rejected: a single camera-facing spike (owner: lackluster), a plain cube (a third of the
    real height), grass (owner: probably never). G312-G314.
68. **Textures on cubes stay inside the seam band** (owner, 2026-10-31; 0.5.2-dev.6; narrowed 2026-11-01). Leaf textures
    on cubes past it were built and removed: nothing shows past about 500 blocks. This closes that avenue. See-through
    plants wear their sheets to the end of level 0 at the owner's direction, since a plane needs its sheet to have a
    shape at all. Rejected: see-through leaf blocks, +26.84% level-0 quads. G315.
69. **Every plant feature is a switch with a cheaper form** (owner, 2026-11-01; 0.5.2-dev.12). The Plants tab: Plant Detail
    over a switch per feature, keeping their positions, and Leaf Shape. Off is a flat patch, plain colour or cube, and
    removes the cost. Plant Textures gates what a sheet cuts out. Performance turns Plant Detail off. Since dev.34 Plant
    Detail is on General and the switches are a Developer > Plants group (decision 64).
70. **Leaves are Leaf Clusters with Tops at level 0** (owner, 2026-11-01; 0.5.2-dev.12-dev.14). Two planes across each
    two-block cell holding a visible leaf, merged up the stack, a flat plane through its top. Any visible leaf fills its
    cell, which rounds gappy trees and costs 74-82% of cubes' quads. A leaf plane is a crossed plant only in the private
    `SectionSnapshot`, level 0 only, and neighbours are told so cover agrees. Quads carry `LeafBuried`; flat tops dissolve
    edge-on. Cubes and three other shapes stay in the drop-down. Rejected: Crossed Planes with Tops. G319.
    Since 2026-11-03 (owner; dev.37-dev.39): **Dense Leaves**, on by default, gives leaves their sheet layered with a
    half-tile-shifted and a mirrored copy at full brightness, about 75-81% leaf against 46-60%, one texture fetch, swapped
    in the table without a remesh (packed by decision 80); standing leaf tiles have their corners rounded in the shader
    (G345). **Vanilla Style** (each leaf block its own pair of 2x1-diagonal planes) stays in the drop-down, in no preset,
    "Too High Cost" (+27% quads, ~0.7 ms). Not pursued: per-tree colour mix and per-puff shading.
71. **A small useful thing is one quad facing the camera** (owner, 2026-11-01; 0.5.2-dev.15-dev.16). A packed record with no
    footprint is a marker: mushrooms and loose flint and ore at no less than two pixels, flowers at true size on their
    own picture, resin as flat amber in front of its log at three. They read as tiny cubes at a sixth of the faces.
    Revised 2026-11-03 (owner; dev.52): the two- and three-pixel minimums apply only with **Finds Stay Visible**, off by
    default, because resin on far trees made finding it "almost cheating"; otherwise markers keep their true size.
    Capture looks above the rain map for the ground ones (`ReedTable`). Loose stones are not drawn. Past level 0 they
    are mats, as ferns are. Flower Sheets is cosmetic and separate; Forage Markers covers the useful ones.
72. **Plants are drawn from what the game draws** (owner, 2026-11-01). Vines are one flat sheet per run on the side that holds
    them. Bushes are two crossed planes and a flat one, wearing their sparse sheets layered into one picture
    (`ComposePlant`), a block and a quarter tall by the screen rather than the model (G323). Fruit trees carry their
    species and state as a palette variant, so a tree shows what it did when last loaded, and their wood stops at the
    canopy in one brown, covering nothing there (G327). Colour comes from the art the plant shows: a mushroom's cap, a
    fern's season from its model. Berries are not drawn: a cluster is under a pixel at cached distance (owner, 2026-11-01).
73. **Distant light is the game's finished light, copied per column** (owner, 2026-11-01; 0.5.2-dev.21). Capture reads the cell
    above the rain-map top, observed captures only, so walls stop it and an open torch counts though it is never a run.
    `LodSection.BlockLight` is replaced whole. Mips keep the brightest of four, so a torch outlasts its level. Lit sections
    hold a 64x64 tile in one texture, one texel per column at any level, named by the section record's float at offset 28;
    an unlit section pays one comparison. A tile is written when a section is sent to be meshed, since it belongs to a place.
    The shader mixes as `applyLight` does, so daylight all but hides it. Terrain programs only: cached water is unlit. The
    General switch Distant Lights gives the tiles up. Rejected: lamp dots (about 2 pixels at 1,000 blocks), working light out
    from `LightPositions` (it would pass through walls), quads split by light (packed quads have no spare bits).
74. **What shows nothing of its own draws as structure wood** (2026-11-01; 0.5.2-dev.19). A chisel still a chisel after capture has
    no visible material, and a multiblock filler has no art. Both take one colour, the game's rotten beam, through all of
    G322's paths, so stored caches correct on load. This narrows decision 36's neutral grey for chisels. Collider shells stay
    as dark cubes so huge gears keep a shape, though the game draws nothing there (G328).
75. **Shore foam reads the scene's depth in the OIT water program, as vanilla does** (2026-11-02; 0.5.2-dev.23-dev.24). The
    transparent framebuffer shares the primary depth; with depth writes off the bed behind cached water is there to read.
    Five samples keep vanilla's scale, with its own near and far planes (G331); brightness is the surface light (G330);
    strength 1.0 by the owner, apart from the accepted 1.6 grain. No mesh or cache data. Rejected: depth carried in the mesh
    (more geometry) and any assumed depth (it pinned foam over every ocean before).
76. **Cached water's share of liquid depth is decided at full resolution, and our readers read it exactly** (2026-11-02;
    0.5.2-dev.25-dev.26). Cached water depth is drawn at the primary framebuffer's size; a quarter texel takes it only where at
    least half its pixels are water, under the same Less test, so vanilla's own water is untouched (G332). Cached ground, its
    sky fade and Farseer use the engine's murk formulas over the full-resolution image and the vanilla-only snapshot. The
    engine's own sky and clouds keep the quarter image. Stays inside the water stage: no ownership or mask change.
77. **The seam band's width is a share of level 0 beyond vanilla's edge, set by the preset** (owner, 2026-11-02; 0.5.2-dev.27).
    Max (Ultra until 0.5.2-dev.32) 1, Quality 0.66, Balanced 0.33; level 0 is where the band's textures live, so 1 is as far as it goes. Level 0 is
    measured before the band stretches it (G333), and the width is capped where the seam field would cut the ramp. Replaced a
    fixed 128 blocks.
78. **Farseer's tile coverage is remembered between frames, inside margins** (2026-11-02; 0.5.2-dev.29-dev.31). Which cached
    levels cover a Farseer tile was asked again every frame, about 8 us per in-view tile inside the terrain (G335). Each tile now
    keeps per-level masks of resident and covered sections, updated when a section's mesh is installed or removed, and reuses
    its decision while the camera has moved less than the distance to the nearest level handover or cull edge and while the
    snapped camera's jump plus the terrain end's change stays under the end margin (G336). The detail policy and cull distance
    are its context. Readiness is still applied fresh every frame, and tiles wholly past the terrain's end or wholly covered
    are skipped. `.dlsilhouette coverage check` compares every answer with a fresh one; it stays, off by default, to guard
    later changes to what coverage depends on. Rejected: recomputing on a timer (stale answers show as holes or doubled edges).
79. **The presets follow the per-preset measurements** (owner, 2026-11-03; 0.5.2-dev.32). Anything measured as essentially
    free is in every preset. Performance: 2,048, Farseer to 8,192, no fog, 3 px, every free switch on (tree colours, slabs,
    water effects, plants with sheets and flowers, Distant Lights), with seam blending, biome colour, distant anti-aliasing and
    leaf shapes off. Balanced: 8,192, fog, 2 px, every switch on, seam blending over a third of level 0. Quality: 8,192, fog,
    1.5 px, every switch on, band two thirds, and level 0 out to 1 px (`Level0Pixels`, +0.5 ms measured, G340). Max, renamed
    from Ultra: 1 px everywhere, band over all of level 0. `Level0Pixels` travels with the visual switches, so presets set it,
    preset matching compares it and Save keeps it; a file without it follows the target (G339). Far Biome Colors stays its own
    switch (owner). Leaf shapes are not split by distance (owner). Rejected: Quality's L1 as a block distance (decision 63),
    and the old Balanced without seam blending.
80. **Pictures the mod builds are packed by the game when it builds its atlas** (2026-11-03; 0.5.2-dev.50-dev.51).
    Dense leaf pictures and berry bush sheets are made at `AssetsLoaded` as PNG assets of this mod (G344); a Harmony prefix
    on `BlockTextureAtlasManager.CollectTextures` registers them before any block's texture, so they open the first atlas
    page, and names each on its blocks under an extra texture key nothing the game draws uses. The late `InsertTexture`
    tile stays as the fallback for anything not covered, and the hook fails open. Rejected: a second atlas page in the
    shader (every texture read would change); every-page common textures (they must exist as files before loading).
    G343.
81. **Measurement never runs in default play** (2026-11-03; 0.5.2-dev.48-dev.49). The depth pyramid's classification and
    the cull pass's live counters read results back from the card, and on NVIDIA each read held the frame 14-19 ms even
    when fenced (G342). They run only while `.dlhzb on` asks for the measurement (`DepthPyramidClassifying`,
    `CountersWanted`); the pyramid itself stays on for culling. A new GPU-to-CPU read follows the same rule.
82. **Far Clouds extends the game's own clouds** (owner, 2026-11-16; 0.5.3-dev.1). A prefix on
    `CloudRendererMap.InitCloudTiles` builds the game's volumetric grid out to a requested reach under the game's 200-tile
    cap (5,000 blocks); the mod never calls it, and a live change sets the game's own `requireTileRebuild`, consumed while
    the cloud thread is idle. Off by default, Developer > Clouds and `.dlclouds`. Rejected: a second cloud layer, which would
    need its own seam with the game's clouds.
83. **Far weather follows the game's rules fed the land's climate** (2026-11-16..17; 0.5.3-dev.2-dev.3). Where the client
    has only dummy weather (G346): rain cloud is the game's world-wide `GetRainCloudness` with the climate field's rainfall
    (a `LoadLerp` postfix), and each far region gets a weather pattern drawn with the game's `getWeight` per 3x3 group and
    7.5-hour epoch, as one stand-in simulation per pattern swapped into the cloud pass's own reader on its own thread only
    (`FarCloudFill`). Large methods are hooked, never the small shared getters (G262). `fill local` keeps copying the
    player's weather for comparison.
84. **Far climate comes from the server's own regions first** (2026-11-17; 0.5.3-dev.6). The server answers a region a
    client lacks from its held map region, otherwise from the world's climate generator with forced climate, but only once
    that generator has reproduced held regions exactly (at least three, four matches per mismatch; G351). Generation runs on
    its own thread under the generator's lock; packets and map regions stay on the main thread. The client writes a cell
    only where it cannot read the region itself and does not hold the cell, only into a patch the store has answered for,
    and stores temperature as it reads its own (G352). Feature bit 3; requests of at most 32 regions, 256 queued per player.
    Rejected: a terrain sampling API as the source (far more work, climate read at a distorted position).
85. **Cloud shadows and rain shafts read the game's cloud map; no march keys a dither to the screen** (owner, 2026-11-17;
    0.5.3-dev.4, dev.8-dev.16). Shadows: `1 - exp(-opacity * slab path)` along the light, taking their own depth of the light
    (0.55 by default, the owner's) faded by the sun's height and daylight only, never by the game's `shadowIntensity`, which
    follows the player's weather (G354). They hold to the seam (Shadow fade at seam, default 0), since vanilla terrain has no
    cloud shadows and fading them made ground brighten on approach (G360), and there give way by how solid the cloud over the
    player is. Rain shafts: an AfterOIT half-resolution march at 0.95, rebuilt with the seam fog's depth-aware upsample.
    Neither the shafts nor the seam fog offsets samples by a hash of the pixel's screen position (G348), and a check keeps it out.
    Decision 91 records the current ordered volume. Decision 93 records the shared sun-ray shadow projection.
86. **Rain falls where the game says it rains, from a cloud, behind nearer clouds** (owner, 2026-11-17; 0.5.3-dev.13-dev.16).
    The shafts' extent is the game's own rain field (`FarRainTable`), its side a contour of that field; they hang from the
    cloud base, densest under it and thinning toward the ground, in a share of the game's own lit cloud colour
    (`CloudRendererMap.TextureCol`, Rain tone 0.35, the owner's; G358). Every raining tile gets a rain cloud: after the game's
    tile pass `RainClouds` floors its targets (thick, nearly opaque, darker, not flat) by the game's rain rule, near tiles too,
    and eases it from its pre-pass value at the game's speed (G357; owner: "rain requires clouds", changing vanilla to fit is
    fine). The march dims the rain by the game's clouds between the camera and the rain (G356). Rejected: rain only under the
    cloud map's cores, columns from a separate noise (dev.10-dev.12), ramps on the rain field (G359).
    Decisions 90–91 record the current sampling and composition paths.
87. **Terrain shadows come from height maps of land and canopy** (owner, 2026-11-17; 0.5.3-dev.17-dev.19). `LodShadowHeightField`
    rings: coarse, 8-block cells to about 4 km, each the MEAN top of levels 0-3 (forests shade as a mass, lone trees not);
    fine, 2-block cells to about 1 km, level 0 only, each the HIGHEST top (small hills and every tree shade, trees as a
    canopy-sized blob; G361). The mesher notes column tops as it walks them; the renderer stamps sections, the finer level
    winning, refills strips as the ring follows the camera, and uploads a bounded number of rows a frame. The fragment shader
    marches eight short fine steps then twelve widening coarse ones toward the sun, by the sun's own height (not
    `shadowIntensity`, G354), faded under a cloud hiding the sun. Rejected: screen-space shadows (lose off-screen casters,
    follow the view), baked shading (the packed quad has no spare bit and merges greedily), tree shadows true to shape
    (a height map holds one top per cell).
88. **Distant terrain is lit without the player's own weather** (owner, 2026-11-17; 0.5.3-dev.19). `LodSteadyFogColour.SteadyAmbient`
    repeats the game's ambient blend without the local modifiers (G355), and the daylight boost uses the game's drop-shadow
    intensity from sun and moon alone; ground takes the game's own values at the vanilla edge and these 512 blocks beyond,
    so the seam matches and far ground is darkened by the clouds over it instead.
89. **Distance haze on cached terrain** (owner, 2026-11-17; 0.5.3-dev.20). Toward the seam fog's steady colour, zero at the
    vanilla edge, `strength * (1 - exp(-distance / haze distance))`, thinner where the air between camera and ground is high
    (400-block falloff), applied before the far edge fades into Farseer's colour. This reverses for distant terrain the
    Session 63-64 rule that the game's atmosphere stays exactly as the game makes it; vanilla terrain's own fog and haze are
    untouched. Developer > Haze (60%, 3 km).
90. **One world-fixed precipitation snapshot drives storm clouds and falling precipitation** (0.5.3-dev.23–dev.24).
    `FarRainTable` captures owning-thread inputs in bounded slices and publishes an immutable worker result keyed to
    world, grid footprint, weather override and calendar. It samples 50-block cell centres using the vanilla rain
    height map, cached terrain or sea level. Region inputs take priority when available. The field stores amount and
    resolved rain, snow or hail separately, applies `0.02` before quantization, and records input provenance. Cloud tiles
    sample it at their drifted world positions. Near vanilla particles retain the game's own per-player sample. Compare
    both with `.dlclouds here` (G362).
91. **Clouds and falling precipitation share the game's depth-binned transparency pass** (0.5.3-dev.25–dev.41).
    The ordered pass walks the cloud and precipitation cells front to back against terrain and liquid depth.
    It preserves separate near, middle and far accumulation, and retraces full-resolution rays at discontinuities.
    Effects use world-space noise and have distinct rain, snow and hail responses. The player-relative handoff gives
    the local particle footprint a fixed exclusion and an outer fade. The Farseer mask applies to falling precipitation
    while cloud geometry continues across the seam (G363). Opaque columns are a session-only diagnostic. Both dense
    and sparse ordered paths use GPU height bounds, with per-group skipping in sparse conditions. Fully classified ground
    spans can be reused across precipitation cells. The dry shader runs if no published wet cell intersects the precipitation
    reach, counting the cell's full footprint. The dry triangle is clipped wherever the cloud height envelope rules out an
    intersection over the whole depth range.
92. **Frame timing captures are opt-in and associate GPU spans with their submitting frame** (0.5.3-dev.33).
    `.dlframe` uses the CPU profiler and bounded asynchronous GPU timestamp queries. It collects available results later,
    reports missing spans and timing overhead, and writes the JSON on a worker. CPU and GPU clocks are distinct and spans
    can nest. Compare paired captures and read the parent span separately from its children. See
    [Session 128](sessions/SESSION_128.md).
93. **Project cloud slab shadows once for cached terrain and water** (0.5.3-dev.42). Trace sunward through the published
    slabs on a half-tile lattice on a plane at or below the lowest cloud base. Receivers below the envelope sample the
    result at their sun ray's intersection with that plane. Receivers inside the envelope or outside the padded map
    use the direct slab trace (G364). The OIT projection follows the game cloud map at 0.30 and the ordered sky at
    0.31. It runs at 0.35 before cached water at 0.38. The next opaque draw sees the same map and shadow publication.
    Guard reuse by source frame, texture ID, width and the availability of matching height bounds (G350). Register
    the projection as its own GPU span and measure the full terrain draw (G365). See [Session 129](sessions/SESSION_129.md).
94. **Distant ground shows where far weather falls** (owner, 2026-11-20; 0.5.3-dev.43). Cached terrain reads the falling
    weather's own 50-block cells: rain darkens the ground, snow lightens it toward snow white, hail toward a pale
    blue-white, snow and hail favouring up-facing surfaces. Blended between cell centres with a world-anchored noise edge,
    full from an amount of 0.15, land only and before lighting, faded out across the seam band because vanilla terrain
    never changes under rain. Needs Far Clouds. Three dials on Developer > Haze (the Clouds page is full). Not on Farseer
    silhouettes or water. See [Session 130](sessions/SESSION_130.md).
95. **The water junction test reads only the revealage the game's chunks added** (0.5.3-dev.44). Revealage is copied at
    OIT 0.365, after the clouds and ordered weather at 0.30 and before the game's chunks at 0.37, and divided out of the
    copy at 0.38 (G366). Without the earlier copy the shader falls back to the undivided value.
96. **Distant terrain and cloud shadows run inside the game's own world shaders** (owner, 2026-11-21; 0.5.3-dev.52, dev.54).
    `VanillaShadowShaderPatcher` hooks `ShaderRegistry.LoadShaderProgram`, `ShaderProgram.Compile` and
    `ShaderProgramBase.Use` (fail-open: original source is restored and recompiled on any error) to inject distant hill
    shadows, outer 3D shadows and projected cloud shadows inside `getBrightnessFromShadowMap()` of all seven world shaders
    (`chunkopaque`, `chunktopsoil`, `chunktransparent`, `chunkliquid`, `entityanimated`, `instanced`, `standard`), combining
    with vanilla's shadow maps via `min()` before face shading, block light, daylight boost and fog. Seam shadow strength
    (`vhSeamTerrainShadow`), local weather ambient dimming (`LodSteadyFogColour.LocalWeatherDimming` / `RemainingCloudDepth`)
    and `SeamFade` gating (`SeamBandOwnsPixels`, G372) are shared with cached LOD terrain at `vhSteady == 0`. After
    `Compile()`, engine samplers are restored to their exact unpatched slots `0..N-1` and injected samplers take dedicated
    high units `10..14` (G371). On `chunkopaque.fsh`, transparent leaf-cutout pixels discard before shadow lookups under
    `#if NORMALVIEW == 0` (G374). Retires the dev.45-dev.51 opaque-0.375 full-screen overlay pass (`lodvanillashadow.*`).
    See [Session 131](sessions/SESSION_131.md).
97. **Cached 3D sun-space shadow map replaces 2-block tree blobs** (owner, 2026-11-21; 0.5.3-dev.53, dev.55). `LodShadowMap`
    renders a world-texel-snapped `2048x2048` orthographic depth shadow map (`lodshadowmap.vsh/.fsh`, `DepthComponent24`,
    hardware `CompareRefToTexture`, 512-block half-extent / 0.50-block texels, fade 400..480 blocks) directly from the
    resident packed GPU terrain arenas (L0 within 320 blocks, 2-block L1 preferred 320..608 blocks, bottom faces and
    sun-backfacing walls culled in the vertex stage, markers/reeds skipped). Rebuilt asynchronously only on >56-block travel,
    >0.5 deg sun movement, or 500 ms throttled nearby section updates (`GL.GetError()` checked on initial build only, G373).
    Sampled on both cached LOD terrain (`LodTerrainSamplerLayout.LodShadowMap = 25`; 4-tap rotated PCF on near solid ground,
    1-tap hardware bilinear PCF on leaf sheets and >280-block terrain) and outer vanilla terrain. Coarse 8-block height-map
    casters hand off smoothly outside the 3D fade ring; the 2-block fine height map (decision 87) remains only as fallback
    below `MinSunY` (0.03). See [Session 131](sessions/SESSION_131.md).
98. **Packed opaque LOD Z-prepass and dense-forest foliage thinning** (owner, 2026-11-21; 0.5.3-dev.56-dev.57). Packed
    opaque LOD terrain runs a depth-only prepass (`lodterrainpackeddepth.vsh/.fsh`) before the color pass, moves climate
    and tint shading behind Early-Z, and thins outer-L0 foliage passes to eliminate stacked-leaf overdraw in dense forests.
    See [Session 132](sessions/SESSION_132.md).
99. **Pre-baked `1024x1024` bare-earth peak Horizon Mountain Shadow Map and near-vanilla 3D depth-skip** (owner,
    2026-11-21; 0.5.3-dev.58-dev.60). Distant mountain shadows (`48..2,560` blocks when 3D shadows are active, `16..2,560`
    blocks without) are pre-baked into a `1024x1024` `R16` shadow-ceiling ring (`lodhorizonshadow.vsh/.fsh`,
    `LodTerrainSamplerLayout.HorizonShadowMap = 26`, vanilla unit `15`) swept via exact `texelFetch` reads (`8`-block
    1-texel steps to `1,024`m, `16`-block steps to `2,560`m, `+4`-block half-cell sun bias) from `LodShadowHeightField.Coarse`,
    which stores `8x8` maximum solid bare-earth terrain elevations (`Highest: true`) with foliage, plants, snow layers, and
    naturally grown tree trunks (`treeFellingGroupCode`) excluded across levels `0-3` (G377). Both cached LOD terrain and
    patched vanilla world shaders read this map with 1 bilinear fetch (`0 ms` on steady frames; `~0.2 ms` on rare sun/256m/
    upload rebuilds; fixed 12-step geometric ladder retained as fail-open fallback, G375). On near vanilla terrain, the 3D
    LOD shadow map stays active with light-space depth-skip `vhSkipZ` so `80..480`m mountains cast cleanly to the player's
    feet without softening `<80`m vanilla shadows (G376). See [Session 132](sessions/SESSION_132.md).
100. **Weather-free vanilla/LOD seam lighting under per-pixel cloud shadows** (owner, 2026-11-21; 0.5.3-dev.61). Whenever
    Far Clouds per-pixel cloud shadows are active inside patched vanilla world shaders, both vanilla world shaders
    (`VanillaShadowShaderPatcher`) and cached LOD terrain share `LodSteadyFogColour.WeatherFreeAmbient` (omitting only the
    global `"weather"` modifier while keeping caves, lightning, desert storms, night, sunset, and underwater tint) and
    `SteadyShadowIntensity` (blended smoothly across sunrise/sunset `sun.Y` `0..0.05` and `DayLightStrength` `0.15..0.25`)
    for ambient lighting, vanilla shadow maps, `lightDayBoost`, normal floors, water specular, and `SeamTerrainShadow`.
    Vanilla's own shadows fade per pixel by `(1 - vhSunCloudBlocked)` under clouds, and `effectiveLocalWeatherDim` scales
    down to `0` so full per-pixel `FarCloudShadows.Depth` darkens only ground actually beneath clouds rather than
    neighboring sunlit valleys (G378). Falls back cleanly to vanilla's local weather dimming when Far Clouds or unified
    vanilla shadows are off. See [Session 132](sessions/SESSION_132.md).
101. **Band ground is sampled as the game samples it** (owner, 2026-11-21; 0.5.3-dev.62). Ground in the seam band samples
    at the game's own mip level (`GroundTextureDetail`, default 0; `.dltexture ground`), picks alternates, quarter turns and
    grass mirrors with the engine's per-position hashes, lays each face as its tesselator does, and places tiles from
    section-local coordinates (G381). Plant and leaf sheets keep `BlockTextureDetail`; leaves take no alternates. The block
    table carries two variation rows per slot and a two-row alternates pool. See [Session 133](sessions/SESSION_133.md).
102. **Submerged faces keep their texture; speckle is off by default** (owner, 2026-11-22; 0.5.3-dev.63). A textured solid
    face carries the water's darkening in colour-word bits 12-19 beside its 12-bit slot, applied after the table lookup
    (G379). Band speckle defaults to 0: the texture is the variation it stood in for. See
    [Session 133](sessions/SESSION_133.md).
103. **Lakebeds take the game's underwater light; clarity defaults to 0** (owner, 2026-11-22; 0.5.3-dev.64-dev.66). The
    depth table copies the engine: liquid occlusion 0.67 on faces looking into water while smooth lighting is on, and the
    level of the water block resting on the bed, sky - (d - 1), both in the engine's bytes (G380). Clarity stays a dial,
    default 0, and a value saved before dev.66 is reset to 0 once (`WaterLightModel`, as `ResetOutdatedFogDials` does). A terrain-shadow explanation was disproved by the owner's `.dlclouds shadowsplit`
    shot. See [Session 133](sessions/SESSION_133.md).
104. **Distant rain shears with sky wind, wears organic feathered curtains, and drops unison vertical scroll** (owner,
    2026-11-22; 0.5.3-dev.67, dev.69). `ComputeRainSlant` reads unsheltered sky wind (`BaseSlant 0.14`, capped at `0.45`)
    and shears precipitation coordinates from `cloudLevel` with conservative slant+feather padding in `lodweatherbounds.fsh`.
    Three static octaves (`broad`, `wisps`, `ribbons`) plus 64-block `billow` are pre-baked into a periodic `128x32x128`
    `RGBA8` mipmapped 3D volume (`MakeRainCurtainNoise`), replacing 3-4 manual 3D fetches per step with 1 hardware-filtered
    lookup and removing the uniform `fallSeconds * 48.0` vertical scroll (G384). See [Session 134](sessions/SESSION_134.md).
105. **Half-res weather upsampling runs in a dedicated lightweight resolve shader** (owner, 2026-11-22; 0.5.3-dev.68-dev.69).
    The ordered weather pass samples a hardware-linear `RGBA8` `rainLinearTexture` on a deterministic quadratic distance
    lattice (`18*k + 0.65*k^2`) with a below-cloud fast path and `lastCloudCell` caching, then upsamples in standalone
    `lodweatherresolve.fsh` without compiling `traceVolume()` into the full-res pass (G383): empty near/middle OIT bins are
    skipped via `weatherBounds`, foreground silhouettes (`< localPrecipitationRadius` and below clouds) fast-discard, and
    rare 1-pixel mid-distance silhouettes search the 3x3 half-res neighborhood instead of launching full-res raymarches. See
    [Session 134](sessions/SESSION_134.md).
106. **The seam fog remembers, and never refuses its memory by depth** (owner, 2026-11-22; 0.5.3-dev.71). The march turns
    one-surface blocks through their four texels (0, 3, 1, 2) and records each ray's length and texel (RG32F); edge
    blocks keep the far/near choice. A resolve blends this frame's estimate with the last result, reprojected as distant
    anti-aliasing reprojects, held to the 3x3 range of marched rays, 0.75 kept where the pixel's own ray was marched and
    0.9 where it was filled in, halved by 24 pixels of motion. No depth test refuses history: the anti-aliasing nudge
    changes the depth under every edge pixel each frame (G385). The result lives in two ping-pong full-resolution RGBA16F
    textures; a composite lays it over the scene. `.dlfog memory off` restores the old fog. The strip's step cap uses the
    closing rate (G386). See [Session 135](sessions/SESSION_135.md).
107. **The seam fog spends work only where it draws** (owner's goal, 2026-11-22: "hyper-optimized, when possible";
    0.5.3-dev.74-dev.78). With the memory on, the march marches one checkerboard half of its 8x8-block tiles a frame and
    draws only those tiles as squares; a tile not marched this frame keeps the memory, which moved with the camera. A tile
    mask (one texel per 4x4 blocks) marks where fog can reach, and the resolve draws one square per foggy mask tile, so no
    fog-free pixel is started. No fog read takes implicit derivatives. Measured on the owner's card and rejected:
    per-pixel and whole-tile discards (0-17% saved, G387), checkerboard halves packed into narrower targets (G389),
    reading the next step's field early (no change), a lower step budget (far fog vanishes; G388). `.dlfog sparse`,
    `probe` and `steps` are session-only comparisons. See [Session 135](sessions/SESSION_135.md).
108. **Distant lightning follows the game's own thunderstorms, and its strokes follow the clock** (owner, 2026-11-23;
    0.5.3-dev.82-dev.84). A thunderstorm is the game's weather event: where the client holds the region, its own event,
    whose temperature check is trusted (the field holds the yearly mean, G392); elsewhere the game's event weights at the
    region's centre with the rain falling now, drawn per region group and 7.5-hour epoch (`FarWeatherPick.EventDraw`).
    Visible strokes are 0.4 of the game's bolt rate. Half-second slots hashed with world seed and region start and shape
    each stroke, so nothing is stored and every player sees the same; a stroke tries four spots in its region for rain
    before it is dropped. `StormLightning` holds the rules; a minute summary goes to `client-debug.log`. Rejected: a storm
    model of our own. See [Session 136](sessions/SESSION_136.md).
109. **A flash is lit per sample in our cloud pass, as a ball of light fading through its cloud** (owner, 2026-11-23;
    0.5.3-dev.84, dev.89). The ordered weather pass (`lodprecipitationbody.fsh`) lights each cloud sample from up to eight
    flashes centred 120 blocks above the cloud level, vertical distance divided by 1.4: a bright core and a glow
    `0.45 / (1 + 0.2 r^2)` gone by eight radii, so the whole cloud a flash is in glows from below, the sides and the top;
    rain under it catches it by horizontal distance. While our pass draws, the game's cloud colour pass
    (`CloudLightningShaderPatcher`, fail-open) gets no flashes: it lights whole 50-block tiles (G394). Rejected: per-tile
    light; light at the cloud base (a slab from the side, G395).
110. **Our bolts fall only beyond the game's own weather; the game's bolts light the area too** (owner, 2026-11-23;
    0.5.3-dev.84, dev.87, dev.89). Ground bolts (35% of distant strokes by default) are CPU-built ribbons at least a few
    pixels wide with branches, drawn after the transparent pass with additive blending and hidden by the scene's depth.
    Regions the game runs keep its bolts, read from `simLightning.lightningFlashes` and lit at 0.6 of ours over a smaller
    spot (owner: proportionally off for its thin bolt); we never draw them again. Cloud in front of our bolt dims it
    (decision 115); rain does not.
111. **Thunder is the game's recordings, late and quieter with distance, never doubling the game's** (owner, 2026-11-23;
    0.5.3-dev.85-dev.87). Strokes beyond the game's own weather (and test strokes) queue thunder at 343 blocks a second,
    volume `0.9 * exp(-d / 4000)` times the dial (a bolt 1.35x, none past 12 km), deeper with distance, as weather sound,
    not placed in the world. Four seeded treatments of the game's five recordings and a quieter second roll in nearly half;
    no layer slower than 0.72 (G393). Near storms keep the game's thunder.
112. **The dark scene and the ground light up with lightning, by facing, with hills shading bolts** (owner, 2026-11-23;
    0.5.3-dev.85-dev.91). Sky glow is an ambient modifier of our own (`dodenslandscapes-lightning`), kept last (G399) and not
    local, pulling scene, fog and cloud brightness toward full by at most 0.35, none by day. Ground glow adds lit spots
    under flashes and bolts (separate area dials) on cached terrain (`lodsurfacefinish.fsh`) and, through the vanilla
    world shader patch, on vanilla terrain, whose pixel is divided by distant terrain's seam light first (G397). Each spot
    knows its source (a flash's cloud base, a bolt's mid channel); surfaces light by `clamp(0.5 + 0.9 dot(n, toSource),
    0.15, 1.3)` with derivative normals, and for bolts ten samples of the coarse land height map hold the light back
    behind hills and forests (G396). Rejected: a shadow map per bolt (an extra scene render per strike, engine hooking,
    a hitch each time). The defaults are the owner's.
113. **Two-pass temporal HZB occlusion culling, pure-solid L1+ shaders, and hardware-linear fragment lookups** (owner,
    2026-11-23; `0.5.3-dev.93`-`dev.95`, [Session 137](sessions/SESSION_137.md)). Replaced the fixed 512-block two-pyramid
    split with single-pyramid two-pass temporal HZB culling as the default opaque occlusion path (`.dlhzb twopass on|off`
    for A/B): Pass 1 reprojects all cluster boxes against frame `N-1`'s pyramid (`2x` depth bias) and writes skipped commands
    to `pass2CommandBuffer` with zero CPU readbacks; a single depth pyramid is then built from vanilla + Pass 1 depth;
    Pass 2 re-tests only skipped commands against frame `N`'s fresh pyramid to rescue disoccluded clusters on the same frame.
    Interior non-stand-in L1+ packed batches outside the handoff, readiness-mask, seam-band, and far-fade windows split onto
    zero-`discard` pure-solid depth and color shaders (`lodterrainpackedsoliddepth`, `lodterrainpackedsolid`). Reusable
    OpenGL sampler objects (`linearClampSampler`, `linearRepeatSampler`) switch `vanillaWaterDepth`, `climateField`, and
    `climateMaps` from 4-tap `texelFetch` to 1-tap hardware bilinear, `vhWeatherCells` reads `rainLinearTexture`, dry pixels
    exit `vhUnderwaterMurkiness()` on `d0 >= 1.0`, and L1+ skips sub-pixel 3D frost noise. Rejected: adding a second fixed
    distance split (still blind behind mountains at arbitrary distances and adds a third pyramid build).
114. **Exact water depth binds in `ApplyFrameUniforms` and heals the vanilla-to-LOD water junction via combined
    `liquidDepth`** (2026-11-23; `0.5.3-dev.94`-`dev.95`, [Session 137](sessions/SESSION_137.md)). Every terrain shader
    reading `lodwatermurk.fsh` binds units 10 and 17 in `ApplyFrameUniforms` so `VanillaShadowShaderPatcher`'s unit-10
    cloud-bounds bind at `0.37` cannot clobber `vanillaWaterDepth` on Pass 1 (G402). In `vhVanillaWaterDepthAt()`, whenever
    any texel in the 2x2 `vanillaWaterDepth` footprint holds water (`d < 1.0`), the shader samples the combined, hole-repaired
    `liquidDepth` so the vanilla-to-LOD water boundary filters continuously without exposing a braided un-murked seabed seam
    (G403), while dry land and distant cached shores (`d == 1.0`) skip that fetch and keep exact full-resolution cached depth.
115. **A bolt and its cloud agree: lit while it shows, brightest where it enters, hidden by the cloud** (owner,
    2026-11-23; `0.5.3-dev.96`-`dev.98`, [Session 138](sessions/SESSION_138.md)). The last pulse of a bolting stroke takes
    `Strength * sqrt(BoltLight)` while that is brighter (`StormLightning.CloudLight`), so the cloud follows the bolt's
    return strokes and goes dark with it (G406). The flash a bolt hangs from, ours or the game's, carries a core
    (`Flash.Core`, `vhFlashCore[8]`): a ball half the flash's radius centred on its cloud tile's own underside over the
    bolt's top, at 1.5 times the flash's light, added after the glow's 2.0 cap (G405); the game's bolt is lit at the top of
    its own line (`LightningFlash.points[0]`). Our bolt shader marches the game's cloud map from the camera to each pixel
    and dims it by `exp(-depth)`, depth being the cloud pass's own measure (cover times path through each tile's slab, in
    tiles), so the bolt enters the cloud at its real underside and nearer cloud stands in front of it (G404). Rejected:
    hiding only above the bolt's own tile; starting the bolt at a CPU estimate of the underside (its undulation exists only
    on the graphics card); a disc on the underside (owner chose a ball).
116. **The seam fog stands behind clouds and in their shade, as the ground does** (owner, 2026-11-23;
    `0.5.3-dev.99`-`dev.100`, [Session 139](sessions/SESSION_139.md)). Laid over the scene after the clouds, the fog march
    measures the cloud between the camera and where its ray enters the fog's box from the cloud map the cloud pass drew
    this frame, as that pass measures it, and multiplies its result by `exp(-depth)` (G407); a camera under the clouds does
    no work. Once per pixel, at the fog's contribution-weighted depth, it takes the shade cached terrain gets there: the
    projected cloud shadow at the cloud shadow depth less the local weather near the seam, and the horizon mountain shadow,
    the darker winning (G408), scaled by the Terrain shade dial (default 100%, 0 skips it). The fog's own sun shading and
    colour, with decision 59's 30% share of the player's weather, are unchanged. Rejected: the fog before the clouds
    composite (cloud behind a bank against the sky would cover it); a fog front distance in the memory; per-step shading.
117. **General's switches are three columns of five, with Clouds, Rain and Shadows, and presets set them** (owner,
    2026-11-23; `0.5.3-dev.101`, [Session 140](sessions/SESSION_140.md)). Fifteen switches under short names (Farseer
    Horizon, Seam Blending, Anti-Aliasing, All-Cores GC); the bar's L1-L6 boxes are one line. Clouds is Far Clouds (on in a
    fresh install), Rain needs it and is greyed while it is off, Shadows off builds no shadow maps and keeps the dials. A
    preset sets them: Performance none; Balanced clouds and the large terrain shadows, without rain or small shadows;
    Quality and Max all; the reaches stay the player's. Every way a preset is chosen applies them (the window, the
    first-run prompt, `.dlset preset`). Rejected: seven rows of two; full names with the cost words in the hovers.
118. **Three-tier packed opaque shader specialization and single-pass pure-solid L1+** (owner-verified, 2026-11-24;
    `0.5.3-dev.103`–`dev.106`, [Session 141](sessions/SESSION_141.md)). Packed opaque multi-draw batches split by
    `LodGpuBatchKind` into three tiers classified by exact per-cell `VanillaReadinessMask.HasReadyInWindow` and
    `VanillaSeamDistanceField.HasCellBelow` queries (G412): (1) `Cutout` (inner L0 touching vanilla/seam, stand-ins,
    far edge) runs `lodterrainpackeddepth` + `lodterrainpacked`; (2) `OuterCutout` (L0 beyond readiness mask and active
    seam band, `.dlprepass outer on|off`) compiles out ownership, the seam-band block texture decoder, and seam speckle
    via `VH_NO_SEAM` (`lodterrainpackedouter*`, 23 color / 4 depth varyings); (3) `PureSolid` (interior L1+,
    `VH_PURE_SOLID` + `VH_NO_SEAM`) skips the depth pre-pass by default (`SolidDepthPrepass = false`, `.dlprepass solid
    on|off`) and draws front-to-back in a single `DepthFunc(Less)` + `DepthMask(true)` pass after L0, with dead water
    code and 15 unused varyings stripped (`34 -> 19` floats) and a `vhBoxDist < vhLodShadowFade.y` guard before the 3D
    shadow-matrix multiply. Rejected: omitting `lodownershiptest.fsh` in L0 `GL_EQUAL` (`nodiscard`, causes coplanar
    vanilla/LOD seam Z-fighting, G411); enabling `.dltint leafcheap` by default (visible autumn canopy change).
119. **64x64x64 3D hardware value-noise LUT for terrain fragment shading** (owner-verified, 2026-11-24; `0.5.3-dev.107`,
    [Session 141](sessions/SESSION_141.md)). `LodTerrainNoiseLut` uploads a deterministic 64^3 `R8` tileable lattice
    (256 KiB) once as `GL_TEXTURE_3D` (`GL_LINEAR`, `GL_REPEAT`) on reserved unit `27` (`LodTerrainSamplerLayout.NoiseLut3d`,
    bound via cached `GL.GetUniformLocation` + `GL.Uniform1` because the engine's sampler scanner ignores `sampler3D`,
    G413). `vhValueNoise(vec3 p)` computes cubic Hermite smoothstep weights, wraps integer cell coordinates modulo 64
    before adding `d + 0.5` for exact float32 precision at 512k+ blocks, and issues one hardware trilinear lookup in
    place of four `cmod289` permutations across surface breakup, frost, weather edge, and seasonal row noise
    (`.dlprepass noiselut on|off`).
120. **Overhead sky-dome shadow face contrast and dedicated `Developer > Shadows` tab** (owner-verified, 2026-11-24;
    `0.5.3-dev.109`–`dev.110`, `0.5.3`, [Session 143](sessions/SESSION_143.md)). Inside cloud and terrain/mountain
    shadows, `min(faceShade, shadowLight)` otherwise clamps tops (`0.95`) and sides (`0.45..0.85`) to the same floor.
    Both `lodsurfacefinish.fsh` (excluding water `band == 1` and crossed foliage `vhFaceAxis >= 4`) and
    `VanillaShadowShaderPatcher.cs` (`vhApplyWorldShadows`) apply the identical normal-derived sky-dome factor
    `vhFaceFactor = 1.0 - vhShadowContrast * clamp((1.0 - clamp(n.y, -1.0, 1.0)) * 0.27 + n.x*n.x*0.15 + n.z*n.z*0.03, 0.0, 0.55)`,
    weighted smoothly by shadow darkness (`mix(1.0, vhFaceFactor, clamp(dark * 2.0, 0.0, 1.0))`) so sunlit surfaces are
    untouched and the vanilla/LOD seam stays exact (with the terrain-shadow early-out multiplied by `vhFaceFactor`,
    G415). Default `0.65`, live dial on the new `Developer > Shadows` sub-tab (holding all cloud/terrain shadow switches
    and dials, separated from `Developer > Clouds`) and `.dlclouds shadowcontrast`.
121. **Self-contained SoA delta blob format 5 compressed with Vintage Story's bundled `libzstd` and `0.5.3` assist transcoding** (owner-verified, 2026-12-01; `0.5.4-dev.11`, [Session 144](sessions/SESSION_144.md)).
    Section blobs move from format 4 (`DeflateStream`) to format 5 (`[5][uint32 LE uncompressedLen][single RFC 8878 Zstd level-3 frame]`) using Vintage Story's own `Vintagestory.Common.Convert.ZstdNative` (`Lib/libzstd.dll`, zero extra DLLs or NuGet packages), with Structure-of-Arrays delta-coded runs, width-adaptive `paletteIds`, and pooled semaphore-bounded native `ZstdCCtx`/`ZstdDCtx` contexts plus 256 KiB-capped per-thread scratch slots (`LodZstdCodec.cs`, G419–G420). `SchemaVersion` remains `"6"` so existing format-4 caches read unchanged and upgrade lazily on write (45.5% smaller, 5.9x faster encode, 4.7x faster decode on 1,000 real sections); multiplayer backward compatibility with `0.5.3` clients negotiates `AssistHello.MaxBlobFormat` (field 7) and transcodes v5 -> v4 on `LodAssistBlobReader`'s background thread after closing the SQLite reader.
122. **Zero-duplicate `ClusteredPacked` GPU arenas with pooled direct staging uploads** (owner-verified, 2026-12-01; `0.5.4-dev.2`–`dev.7`, [Session 144](sessions/SESSION_144.md)).
    When `ClusteredPacked` regional rendering is active, dead expanded `MeshRef` and flat-packed GPU geometry copies are not allocated (~6.8x less geometry VRAM per mesh), per-mesh cluster staging arrays are pooled and uploaded directly to regional arenas without intermediate copies, steady-frame `GL.Get*` state-restore readbacks are gated off, zero-apron Farseer scans/remeshes are skipped, and `LodStore.LoadSection` releases `transactionLock` before decompressing blobs (guarding corrupt-row deletes with `DeleteSectionIfMatching`).
123. **Lattice-snapped ordered-weather `weatherGroups` skipping and refined deterministic `10*k + 0.25*k^2` rain lattice** (owner-verified, 2026-12-02; `0.5.4-dev.10`, `dev.12`, `dev.15`, `dev.18`, [Session 144](sessions/SESSION_144.md)).
    `marchFallGroups` skips dry 8x8 weather groups in below-cloud and pre-cloud spans by snapping every wet group's `[p0, p1]` outward onto the exact quadratic march lattice and carrying any straddling step across `cloudFrom`, keeping `[0.0]` delta across all 6 OIT attachments (G418), controlled by `.dlclouds groupskip [auto|on|off]` with calibrated wet-group thresholds. To eliminate concentric distance rings inside heavy storms without screen-fixed dither (Decision 85, G348) or blur-inducing step-aware mip bias (G422), the deterministic rain lattice was refined from `18.0*k + 0.65*k^2` (`s < 84`) to `10.0*k + 0.25*k^2` (`s < 144`) via shared `fallLatticeT`/`fallLatticeIndex` helpers (4.3x radial ripple reduction offline; rings eliminated on live RX 9070 XT at `+0.11 ms`).
124. **Zero-allocation top-down `L2 -> L1 -> L0` 3D LOD shadow map quadtree selector** (2026-12-02; `0.5.4-dev.18`, [Session 144](sessions/SESSION_144.md)).
    `LodShadowMap.SelectSections<TSink>` stages each `L2` subtree on the stack with side-effect-free `CanAdd` and 16-bit `CanAddClusterMask` occupancy checks plus `unresolvedSubCells` propagation, replacing the independent 5-pass selector that dropped outer `L0` siblings whenever 1 inner `L0` drew under a straddling `L1` (G421) and guaranteeing exact 1x coverage with zero holes and zero coarse-over-fine overlap.
125. **Dual-channel `RG16` Horizon Shadow Map with unbiased `G` summit crest and far away-wall self-shadowing** (owner-verified, 2026-12-02; `0.5.4-dev.15`, `dev.17`, `dev.19`, [Session 144](sessions/SESSION_144.md)).
    `lodhorizonshadow.fsh` writes two ceilings per texel (`G >= R` everywhere): `R` sweeps `t >= 48` with a `+4` block half-cell bias (`climbFar = vhSunRise * (t + 4.0)`) so coarse 8-block cells never overshoot crisp 1-block 3D shadow tips inside `400 m`, while `G` sweeps `t >= 8` with exact `climbFull = vhSunRise * t` and a `(G - (y + 0.5)) / 3.0` receiver ramp across cached LOD, patched vanilla world shaders, and seam fog. Beyond the 3D shadow box (`400..480 m`), opaque solid non-water vertical walls turned away from the sun (`vhFaceAxis < 4 && abs(normal.y) < 0.5`) add `vhWallShadow = smoothstep(0.0, 0.05, -dot(normal, vhSun)) * smoothstep(0.03, 0.08, vhSun.y) * vhSmallShadowShare` at the far endpoint of `mix(max(vhShadowed, vhShadow3d), max(vhHorizonFullShadow, vhWallShadow), vhHorizonBoxFade)` so convex mountain domes and summit cliffs stay shadowed seamlessly past `480 m` (G423).
126. **Zero-overlap vertical seam integrity via vanilla chunk-bounds unification, full-pool split detection, and ground-only `edgeY` checks** (owner-verified visually, 2026-12-02; `0.5.4-dev.20`, [Session 145](sessions/SESSION_145.md)).
    Instead of re-introducing a 1-chunk overlap apron under vanilla terrain, `VanillaChunkBoundsPatch` unifies centre and 1-block edge draw spheres across `ChunkRenderer.AddTesselatedChunk` and `TesselatedChunk.MergeIfEqual` (using `ConditionalWeakTable` baselines, `MergeState.Captured`, and float32 `Plane.AABBisOutside` enclosure) so partial edge rebuilds cannot range-cull independently from chunk centres (G424). `VanillaChunkGeometry.ReadDrawBounds` scans every drawable non-hidden centre/edge pool (`Unavailable | Exact | Split`), `VanillaDrawRange.DrawsGround` requires `LodLevel 1` when present, `RefreshUploadedReadinessCells` refreshes uploaded spheres same-frame at `Before/0.994`, `lodownershiptest.fsh` applies a ground-only `edgeY` (`ownershipBand != 1`) plane check, and `CanSkipSectionByPublishedMask` verifies the `±1 X/Z` halo while allowing ready air cells (G425).
127. **See-through glacier ice is drawn at its texture's opacity** (owner-played 2026-12-02; `0.5.4-dev.21`, slab in `dev.23`, [Session 146](sessions/SESSION_146.md)).
    `LodBlockPolicy.IsSeeThroughGlacierIce` picks `game:glacierice`, `game:ice-glacier` and a slab mod's glacier half block by code, or any block wearing one plain game glacier texture on every face, only while it draws in the transparent pass; `TextureColorFor` scales the texture mean by its coverage (179/255). The seam band follows the palette colour and is not scaled again; the ice stays in the opaque terrain, not the water buffer. Packed glacier ice is unchanged; lake ice follows the colour rule since decision 136. A texture-only rule for the slab fails on the baked block (G427).
128. **Cached light follows vanilla's `applyLight` closed form, level-0 grey included** (owner-played 2026-12-02: "Minbrightness matches great"; `0.5.4-dev.22`, [Session 146](sessions/SESSION_146.md)).
    The surface shader evaluates `contrast * max(s, b) * (2sS + bc) / (2s^2 + bc)` per pixel; with dynamic lights off it follows `applyLightWithoutPointLight`, with no floor and no 1.05 contrast (owner's choice). Distant Lights and the lightning ground glow use the same sky term (G311).
129. **Glacier ice covers nothing on a level-0 chunk plane** (`0.5.4-dev.23`, unplayed, [Session 146](sessions/SESSION_146.md)).
    A cached face on a 32-block chunk plane beside a block vanilla draws see-through is kept, so vanilla's ice never shows the cache's hollow inside (G426). Level 0 only; water, coarser levels, coverage and shadow heights are unchanged; marks travel on `SectionSnapshot.PaletteSeeThroughInVanilla` for the section and its four sides (corners only feed cave light). Cave-filled cells are asked by cell and still cover (G428). Overlap stays zero.
130. **On a chunk plane a slab covers only its lower half** (owner-played 2026-12-03: no more holes; `0.5.4-dev.24`, [Session 146](sessions/SESSION_146.md)).
    Vanilla draws every slab half a block tall; the cache draws only surface slabs half (G429). On a 32-block plane a neighbouring slab covers a wall only up to its half, and a block resting on a slab whose top is a Y plane keeps its floor. Cave fill is drawn whole, a real slab under fill in one merged run gets a floor at the plane, and a filled cell covers only when its carried material would (cave culling and the mesher share the carry rule). Stacks of slab cells in one run are not handled.
131. **A slab sharing its cell with liquid keeps its half block** (owner-played 2026-12-03: "Looks good" (dev.25), "Excellent. This looks good." (dev.26); `0.5.4-dev.25`-`dev.26`, [Session 146](sessions/SESSION_146.md)).
    Capture reads liquid first (G430). Where liquid continues above, a terrain slab in the last liquid cell takes the cell (`LodBlockPolicy.IsTerrainHalf`). At the waterline the slab takes the cell with the palette variant `wet:<liquid code>` (`LodWetSlab`) and the liquid's own entry beside it, so the stored and sent format is unchanged. Variant tables and the reverse liquid map are built per pipeline on the registry's thread and handed to snapshots and mip jobs. The mesher draws the half slab and the liquid over its top half; only solid cover directly on the slab is a lid (G432); where half blocks are not drawn the cell is its liquid, repacked and joined with the liquid below (G433). Parents vote it as the liquid, merges carry the liquid's entry, and a liquid code past 128 bytes stays water. Older mod versions draw the cell as a dry, untextured slab.
132. **Tiled cubes wear the engine's piece** (owner-played 2026-12-03; `0.5.4-dev.25`, [Session 146](sessions/SESSION_146.md)).
    A cube whose six faces share one tiled layout (vanilla `sandwavy-*`: 16 pieces, 4 wide) carries its pieces in the alternate pool, count stored less one, and the band shader picks one with the engine's `GetTiledTexturesSelector` and a modulo safe for negative coordinates (G431), checked on the GPU by `scripts/tile-selector-check.py`. Per-face tiling and underside UV parity are not done.
133. **The game's named-shader table grows to fit every mod** (owner-played 2026-12-03, crash not reproduced in game; `0.5.4-dev.27`, [Session 146](sessions/SESSION_146.md)).
    The engine keeps named shaders in two fixed arrays of 100 and gives mods slots 50-99 (G434). `ShaderTableGrowth` doubles both arrays before a registration would write past them: a Harmony prefix on the engine's named registration (every mod), installed in `StartPre`, plus the same check in our own `RegisterShader`, which works without the prefix. It never shrinks a table or touches the name map or counter. `.dlshaderslots` reads the table.
134. **Level 0 draws sub-blocks at their own size** (owner-played 2026-12-03: "The sub blocks look good"; `0.5.4-dev.28`-`dev.29`, [Session 146](sessions/SESSION_146.md)).
    `LodSubBlockProfiles` lists the boxes (sixteenths): fruit trunks standing on the ground, boulders, palisade strips, posts, legs and half-tops, and upper and sideways slabs of cobblestone, plank, stone brick and brick. Chiselled blocks stay whole. A face keeps whole-cell grid coordinates and carries its box number in a field it never reads for position (a side face's redundant coordinate as 64 + n; a cap's `y1` as `y0 XOR n`, so caps must lie at one height). Every packed decoder moves the face in to its box before the back-face test (`lodsubblock.vsh`, a `switch`, never a const array, G435). Faces merge only along an axis the box fills; cover is by contact; on a chunk plane a sub-block hides nothing. Coarser levels draw these blocks whole. `.dlsubblocks on|off` is the A/B; `subblockfield` prices it.
135. **Packed camera-side tests measure from the eye, not the record origin** (owner-played 2026-12-03: "It's fixed."; `0.5.4-dev.30`, [Session 146](sessions/SESSION_146.md)).
    Record origins are relative to `Entity.CameraPos`, the player's feet; the view matrix places the eye above it (G436). `LodTerrainRenderer.EyeOffset()` inverts `CameraMatrixOriginf` and uploads the translation as `vhEyeOffset` beside every `packedBackfaceCull` upload; the four packed vertex bodies use `vhEyeRel = vhRecordOrigin.xyz - vhEyeOffset` for back-face tests, plane distances and grazing rejects, marker facing and crossed-plane swaps. Positions still come from `vhRecordOrigin`. `StaticAssetChecks` holds both halves.
136. **Lake ice is drawn at its texture's opacity** (`0.5.4-dev.33`, unplayed, [Session 148](sessions/SESSION_148.md)).
    `LodBlockPolicy.IsSeeThroughIce` adds a transparent `game:lakeice`, named by code since `lake*` bakes into alternates (G427), to decision 127's colour rule: `TextureColorFor` scales its texture mean by 149/255. Decision 129's seam rule stays glacier-only, since lake ice is one block over water and has no hollow inside. Expected to read slightly greyer than vanilla's, which shows the water through it; a water tint is the agreed next step only if the owner finds it so.
137. **Fruit tree wood wears its species' bark** (`0.5.4-dev.34`, unplayed, [Session 148](sessions/SESSION_148.md)).
    Capture reads `BlockEntityFruitTreePart.TreeType` on wood as on foliage (G437) and records `species:plain` or `species:dead` (`LodFruitTrees.WoodVariantOf`; bark does not follow the season). `FruitWoodLook` draws the species' `bark.png` mean and, in the seam band, its texture; dead wood the block's `deadtree` (aged bark); no species, every species' bark averaged with no texture. Never tinted. Servers store that average on wood variants for older clients (G438); `LodDenseLeafAssets` reserves every `fruittree` bark before texture collection (G343); `RecolorForeignPalette` keeps a variant's look on imported sections (G439); `ClearFruitLooks` runs with the texture registry (G440); the canopy cut-off carries across touching wood runs (G441). Old caches change on recapture.
138. **Silence pauses Farseer previews; it never stops them for the session** (`0.5.4-dev.31`, unplayed, [Session 147](sessions/SESSION_147.md)).
    `LodPreviewAdmission` numbers every submitted preview and existence probe. 20 s of silence on owed requests (outstanding and newer than the last reopen, G445), with the builder ticking on time, pauses admission for a cooldown: 30 s, doubled per failed recovery check, capped at 10 minutes, forgiven after 5 minutes open. Any answer lets it reopen when the cooldown ends; with nothing heard, one `TestMapChunkExists` at the first demanding player's chunk proves life (G442). Pending work and claims are kept; accelerator fallbacks, expiry retries and held negatives go through existence probes under the shared gates; late probe answers are kept only where some demand covers the tile. `LodPreviewQueue` gives each attempt its admission sequence; an unanswered preview is re-checked and retried once after 5 minutes, then released with its claim and `attempted` (G444). No chat for a pause (owner's choice). `LodWorldgenErrorBrake` stays latched and is evaluated first. Pass counts are log-only. Rejected: judging the thread by `ChunkThreadRest` pass counts; reflection into the engine's peek queue; yielding to any queued real chunk; a chat line after long pauses.
139. **A younger preview's answer proves older ones were dropped; refinements wait their turn** (`0.5.4-dev.32`, unplayed, [Session 147](sessions/SESSION_147.md)).
    Peeks are served and answered first in, first out (G443), so `LodPreviewQueue.TakeDropped` retires every older in-flight attempt when one lands, before any early return, and re-checks them for existence at once. Drops do not use up the expiry retry; three quick drops (`MaxDrops`) are one failure: the first sends the candidate to `delayedProbes` for one re-check after 5 minutes while demanded, the second lets it go. Expiry keeps the drop count. `IssueWork` order: previews, required `deferredProbes`, discovery, then `coastProbes` (coastline refinements, kept through a pause) with the budget left; a refinement no demand covers is released. Rejected: waiting for expiry; letting a thrice-dropped tile go at once.

140. **Bare and dead fruit tree crowns draw the game's twig cards** (`0.5.4-dev.38`, [Session 149](sessions/SESSION_149.md)).
    Capture records such a crown as its foliage block with the variant `twigs:<u|n|e|s|w>[:species]` (`LodFruitTwigs`).
    Level 0 draws one packed record per card, and `vhTwigVertex` rebuilds the game's corners with its fixed per-block
    shift and tilt; ownership asks the card's cell (G446 for the guard). Every other reader takes twigs for air (`Thin`,
    `Crossed`), and the mip vote passes them to the ground. Dead crowns carry no species, so no season leafs them out.

141. **Fruit tree wood takes the game's shapes** (`0.5.4-dev.37`, [Session 149](sessions/SESSION_149.md)).
    Wood carries `species:plain|dead:x|y|z` from `PartType` and `GrowthDir`; level 0 draws bars along X or Z, the stem
    pole and joins inferred from neighbouring bars (sub-block boxes 40-46). The mip vote groups wood by look whatever
    its axis, and parents drop the axis.

142. **Blossoms come from each species' blossom picture** (`0.5.4-dev.36`, [Session 149](sessions/SESSION_149.md)).
    A deciduous crown in bloom is cut from its species' `largeblossom` picture (0.8 blossom, 0.2 bark); evergreens bloom
    as tinted leaf with the blossom's share. Blossom pictures are reserved with the barks before texture collection.

143. **The server keeps distant fruit trees current** (`0.5.4-dev.39`, [Session 149](sessions/SESSION_149.md)).
    The sweep fingerprint watches `BlockEntityFruitTreeFoliage` (branches excluded: the root's timers tick), and
    `FruitTreeStateWatch` (Harmony, server side) queues a column when a part's look changed in
    `RootBh_OnFruitingStateChange`, `OnBlockInteractStop` or `getRootBhSetupListener` (G453).

144. **Distant fruit trees show the season as a display, never a rewrite** (`0.5.4-dev.40`, [Session 149](sessions/SESSION_149.md)).
    `LodFruitSeason.Replay` is the game's root machine (checked against `FruitTreeRootBH.onRootTick` by reflection),
    with species' average traits. `LodFruitSeasonView` swaps the crown's palette entry where a level-0 section is copied
    for meshing (`ISeasonalLooks`, G447), and the fog's heights read the same flags. The temperature is the game's at
    the tree's place, from the client's climate map or climate memory only (owner: the season wins where the climate
    is known, the last state seen where it is not; G452). One place per section, 0.3 ms of work a frame, eight climate
    rechecks a frame, a cooldown after a failed temperature. Coarse levels keep the captured look.

145. **Walking away never changes a fruit tree** (`0.5.4-dev.42`-`dev.43`, owner-confirmed on dev.43, [Session 149](sessions/SESSION_149.md); owner, 2026-12-05).
    `LodSeenDays` holds the in-game day each look was seen per vanilla chunk column, naming the exact runs, in the
    cache's `SeenDay` table. Only a capture of loaded chunks that read the whole chunk column creates or renews one
    (G451); a column still loaded is seen again each root step; a copy from elsewhere keeps only the runs it left
    standing (`ForeignContentChanged`); looks are gathered across foliage blocks, wood excluded (G450). A seen crown
    keeps its look for `SeenHoldDays` (one game day), then carries on from the seen state and day (`Replay` with
    `Seen`); a never-seen crown takes the estimate. The snapshot gives each slot (quadrant, seen) that shows otherwise
    its own palette copy (G448). Changed chunk columns holding sightings jump the capture queue (`LodColumnQueue`).
    A capture's read columns are taken before `ReplaceColumns` (G454), and its day is weighed against the calendar
    as it is applied (G455). The record is ready to stamp all terrain: `LodSeenDays.WholeColumn`, bound to no runs. Accepted limit: a tree
    that changes in the second before the player crosses vanilla's draw edge shows its previous look until its
    capture and mesh land.

146. **Stale vanilla shadow maps are never sampled during rain, fog, or dusk** (`0.5.4-dev.44`, [Session 150](sessions/SESSION_150.md)).
    When `DropShadowIntensity <= 0.01`, Vintage Story stops rendering and clearing `shadowMapFar` and `shadowMapNear`,
    leaving old camera-relative shadows frozen in VRAM (G456). Two lightweight completion witnesses
    (`ShadowFarDone`/`ShadowNearDone`, stage order `1.1`) report `VanillaShadowLiveCascades` (`0`, `1`, or `2`) each
    frame; `VanillaShadowShaderPatcher` branches before the 9–18 shadow-map texture lookups inside
    `getBrightnessFromShadowMap()`, zeroing stale vanilla coverage and lifting `vhVanillaCastReach` so our live 3D LOD
    shadow map, Horizon Mountain Shadow Map, and fine fallback take over cleanly while daylight boost, normal floor,
    and reflections stay weather-free. `BindVanillaWorldShadows` clears its enable and cascade uniforms up front and
    restores `ActiveTexture` in `finally` so bind failures fail open to stock.

147. **Mapped frost runs before albedo multiplication, and Slot 1 is reserved for unmapped frost** (`0.5.4-dev.45`, owner-confirmed, [Session 150](sessions/SESSION_150.md)).
    `lodsurfacecolor.fsh` frosts a local copy `vec3 vhSurfaceTint = tint;` before multiplying by the block colour,
    removing the post-multiply `frostedTint / max(tint, vec3(0.02))` division that left zero-blue seasonal rows
    yellow-green and blew up untinted `vhCob` overlays (G457); guarded by `#ifndef VH_WATER_SURFACE` and
    `!translucent && band != 1 && band != 3`. `LodTintRegistry.SlotFrostableUnmapped = 1` (`FirstDynamicSlot = 2`) is
    statically reserved with white fallback, `NoPage`, and flags `FlagFrostable | FlagUnmappedFrost` (`6`), skipped by
    refresh and always ready. Unpacked terrain carries `vec2(rawAlpha, signed alpha * w)` in `frostAtVertex` so mapped
    frost preserves linear interpolation while packed and unpacked execute the identical vanilla `!mapped` luminance
    frost (`vec3(luma + rawAlpha * 0.2)`, clamped to `<= 1.0`). Expanded baked snow in `LodMesher.AddVert` clears its
    alpha to `SlotNone`. Verified on both game installs by `scripts/frost-shader-check.py`.

148. **Tint slots and synthetic map carriers preserve source `Frostable` and `Leaves` flags** (`0.5.4-dev.45`, owner-confirmed, [Session 150](sessions/SESSION_150.md)).
    `LodTintRegistry.slotByMaps` includes `isLeaves` (`season != null && block.BlockMaterial == EnumBlockMaterial.Leaves`),
    `blocksByColorMaps` caches by `(Climate, Season, Frostable, IsLeaves)`, `ColorMapCarrier` sets `Frostable` and
    `BlockMaterial`, and `fruitLooks` keys by `(BlockId, Key)` (G458). Fruit wood, twigs, deciduous flowering crowns,
    and full-colour mapless plants (`BlockCrop`, `BlockDeadCrop`, `BlockMushroom`, `BlockSapling`, `flower-croton-*`,
    `flower-rafflesia-*`; G459) route to `UnmappedSlotFor` (`SlotFrostableUnmapped` when frostable). `.dltint` shares
    `LodFruitTrees.VariantOf(BlockEntity?)`, `ResolveFruitBark(..., loadAtlas: false)`, and `ComposeFruitFoliageLook` so
    diagnostics are read-only and cold-cache accurate. A 64-slot share ceiling is deferred until in-game occupancy is
    measured.

149. **Textured LOD snow from vanilla's live `snowlayer-1` slot and unclamped mapped frost** (`0.5.4-dev.46`, owner-confirmed in `dev.49`, [Session 150](sessions/SESSION_150.md)).
    Startup resolves `game:snowlayer-1` (fallback `game:snowblock`) into a dedicated block-table slot (`vhSnowTextureSlot`)
    with its exact row-2 albedo mean (`vhSnowAlbedo`) replacing hardcoded `vec3(0.93, 0.94, 0.97)`. Upward snow tops
    sample the 6-alternate snow pool using `vhBlock + ivec3(0, 1, 0)` to match vanilla's `snowlayer-1` placement hash.
    Mapped frost drops the `[0, 1]` clamp on `vhFrostBlend` (matching vanilla's unclamped peak white lift) and uses
    linear-interpolated `vhValueNoiseLinear` on the fine 1-block octave outside the exact vanilla seam path.

150. **Nearest-player server snow refresh and shader-driven seasonal snow over an independent `LodSnowField` ring** (`0.5.4-dev.47`, owner-confirmed in `dev.49`, [Session 150](sessions/SESSION_150.md)).
    Server dormant snow refresh (`LodSnowRefreshScheduler`, `LodSavegameSweep`) uses nearest-player region buckets,
    shared load allowance (`SpendSnowRefreshAllowance`), forward `> 12h` calendar-jump priority resets, explicit
    `Idle -> Requested -> Resident -> CaughtUp` canary lifecycle, and 30 s cooldown / 3-attempt fairness. Client-side
    seasonal snow runs an independent budgeted 128×128 RGBA8 wrapped ring (`LodSnowField`, reserved sampler unit 27,
    shifting `vhNoiseLut3d` to 28) simulating vanilla's `WeatherSimulationRegion.UpdateSnowAccumulation` formula over
    the full `[-1, 8.6]` accumulation range (`vhSnowAccumMax`; G460). Packed Top caps encode `SnowableCapBit` (bit 15)
    and `ObservedCapBit` (bit 14) inside `qy0 ^ qy1` at zero extra VRAM while keeping full 16-bit quarter-block height
    (`0..16,383.75`). Per-column L0 4-quadrant 1-day walk-away holds (`LodSeenDays.WholeColumn`) stay uncoupled from
    `HasFruitSighting`, gate on `IsCalendarSettled`, defer pre-settle spawn-ring captures until settled, and clear
    immediately on `/time set` (`|Δdays| > 1`) or `SeasonOverride` (G461).

151. **Inner L0 vanilla seam pattern sync without patching vanilla, backed by a per-page mipmapped `Rgba8` seasonal atlas** (`0.5.4-dev.48`–`dev.50`, owner-confirmed on RX 9070 XT, [Session 150](sessions/SESSION_150.md)).
    Vanilla chunk shaders stay untouched. `seasonColumn` is widened from a 1-column slice to the full `128 × (16 * pages)`
    seasonal atlas (`136 KiB` for 17 base maps) uploaded uniformly as `PixelInternalFormat.Rgba8` across levels `0..maxMip`
    (`UploadSeasonAtlas`; G463) with isolated per-page 2×2 box mips (`LodSeasonMapPages.BuildMipLevel`), version-gated
    binding (`IsSeasonAtlasReady` / `EffectiveLeafSeasonVariation`), 1 s retry backoff, and `seasonMipSampler` matching
    vanilla's `GL_NEAREST_MIPMAP_LINEAR` + `GL_LINEAR`. Strictly inside `#ifndef VH_NO_SEAM` (`vhInSeamBand = bandWeight > 0 || seamCells <= 1.5`
    so the first cache-owned cell always qualifies even at `.dlband width 8, inner 0`), L0 evaluates vanilla's exact
    3-corner fixed-diagonal `(v0, v2)` triangle `valuenoise` on `worldPos - playerReferencePos` (G462) using bit-exact
    shared-cell helpers (`vhVanillaNoiseHalfInt3`, `vhVanillaNoiseSharedCell3`, `vec3` `vhVanillaNoiseInt3`, `vhValueNoiseFast`,
    cutting scalar `perm()` hashes ~3×) and analytic triangle-plane `textureGrad` (`.dltint vanilla [on|off]`). Measured GPU
    cost on RX 9070 XT (`dev.50`): **`+0.035 ms`** at 256-block view distance (`+0.103 ms` at 32-block view distance) in
    `vh:opaque pass1 color cutout`, `0.000 ms` in outer L0 and L1–L6.

152. **Sky-light gating and hue-preserving albedo cap for vanilla ground lightning** (`0.5.4-dev.51`, owner-confirmed, [Session 151](sessions/SESSION_151.md)).
    `VanillaShadowShaderPatcher.cs` gates `vhGroundFlash(vec3 lit)` by squared sky exposure `(clamp((vhSkyLight - floor)/(open - floor), 0, 1))^2`
    evaluated after `dFdx`/`dFdy` (failing open when span `<= 0.001`), caps reconstructed `vhAlbedo` peak at `1.0` preserving hue so cave
    torches cannot cause 24–30× flash blowout (G464), and reads bolt height-map occlusion via `textureLod(..., 0.0)`. `LodTerrainRenderer.Lightning.cs`
    tracks eye-level, dimension-aware `UpdatePlayerSkyExposure` (instant drop on loaded darkness, ~0.5 s ease emerging, refreshed even under `/time stop`)
    scaling `SceneBrightness`/`FogBrightness` in `SetSkyGlow` while preserving `CloudBrightness`, and `BindVanillaWorldWithRollback<TState>` rolls
    back all four enable flags atomically without allocation on bind errors.

153. **Per-section opaque command encoding, shared camera-independent `LodWaterDrawCache`, and link-time guarded lean water-depth uniforms** (`0.5.4-dev.52`, owner-confirmed `.dlframe` A/B, [Session 151](sessions/SESSION_151.md)).
    `LodGpuIndirectBuilder` stores section metadata once per section in a reusable side list (`SectionEntry`), emits slim `ClusterEntry` items
    in one atomic validation/selection loop, and encodes each 64-byte `LodGpuSectionRecord` once per section in `EndCore` before copying across
    clusters via `Span.CopyTo`. Water depth, OIT, and legacy water share a single zero-allocation `LodWaterDrawCache` (generic `struct` provider,
    invalidated with `waterFrame` and stamped by `waterMeshesVersion`), keeping live per-pass `camPos`/cull radii/counters while resolving oceanity,
    stand-in quarters, open edges, and light tiles lazily after culling. `lodwaterdepth.vsh` defines `VH_WATER_DEPTH 1` so `lodvertexsurface.vsh`
    skips dead climate/frost/fog work (cutting AMD active uniforms `74 -> 39` with bit-exact depth parity, G465), guarded at every shader reload
    by `InspectWaterDepthActiveUniforms` with visible fallback. Fine-grained CPU sub-timers use `LodHitchMarks.EnterCapturePart` gated on
    `LodFrameCapture.IsRecording` and opt-in `emitOpaqueSubParts` on opaque drawers (G466). Measured RX 9070 XT gain: **+19–23% FPS**
    (`305 -> 364 FPS` surface, `322 -> 396 FPS` cave wall).

154. **Page-grouped regional indirect water batching, exact wave-reach oceanity gating, and opaque collect caching** (`0.5.4-dev.53`–`dev.54`, owner-confirmed `.dlframe` A/B, [Session 152](sessions/SESSION_152.md)).
    Cached water depth (`lodwaterdepthindirect.*`) and OIT (`lodwateroitindirect.*`) draw from a single-region expanded `LodGpuGeometryMirror`
    (16 MiB vertex / 8 MiB index pages, `singleRegion: true`) via page-pair-bucketed `LodGpuIndirectBuilder` (`preserveOrder: false`, G468) and
    `LodGpuIndirectDrawer`, carrying `vhStandInQuarters` and IEEE-754 `vhOceanity` in the unused `vhRecordMask.zw` slots of the 64-byte
    `LodGpuSectionRecord` while leaving opaque records bit-for-bit identical and retaining per-section `MeshRef`s for live `.dlwater indirect on|off`
    A/B and `.dlwater pipeline opaque`. Water-mirror staging runs in its own isolated `try/catch` so water-arena failures never veto terrain or
    `MeshRef` publication, retryable failures use bounded `MaxTransientMirrorRetries` (`3`) via `HandleWaterMirrorPublishFailure`, and transient
    depth gaps propagate via `waterDepthTransientMissingThisFrame` so OIT skips one frame cleanly without latching failure (G467, G469).
    `SectionOceanity` is gated to exact wave reach (`vertexwarp.vsh` zero-warp proof; `0` when `WaterSeamStripBlocks <= 0`) with direct
    `GetMapRegion`, 250 ms per-region retry cooldown, and split miss counters. Opaque collect caches mask/seam classification (`LodOpaqueMaskSeamCache`
    keyed on ref + `VanillaSeamDistanceField.BuildGeneration`), 4× open edges (`LodWorld.HasDataRevision`), and single `liveMeshStats` lookups
    (`lastSectionStatsCaptured`). Measured RX 9070 XT gain (`dev.52` → `dev.54`): water draws collapsed to **2 batches/pass**, `vh:water:draw`
    **-72% to -75%**, `vh:waterdepth:draw` **-54% to -60%**, `vh:lod opaque:collect` **-31% to -36%**, total `vh:*` CPU **-26% to -28%**
    (`1.056 -> 0.765 ms`, cave **411 FPS**).

155. **Low-sun shadow emergence, pass-scoped shadow hold, and sunrise 3D/fine tree shadow parity** (`0.5.4-dev.55`, `dev.56`, `dev.60`, [Session 153](sessions/SESSION_153.md)).
    Near sunrise and sunset, `LowSunShadowMath` evaluates a smooth `EmergenceRamp` over `-2.25°..+1.5°` on the player's `ApparentSunY`
    (matching `SystemRenderSunMoon.prepareSunMat`'s `(playerY - seaLevel) / 500000` dip), clamps shadow-casting sun elevation to `+1.5°`
    (`ShadowSunMinY`) with a `-3°..-2.25°` direction lead-in, and temporarily holds `AmbientManager.DropShadowIntensity` (`0.02`) and
    calendar sun swaps strictly inside vanilla shadow stages (G470), guarded by `ShadowFarDone`/`ShadowNearDone` completion witnesses
    and the 3-state `vhLowSunFloor` sentinel (`0` off, `-1` stale/missing cascade, `> 0` active floor). Cached terrain, seam fog, and
    the Horizon Mountain Shadow Map consume dedicated `vhShadowSunPos` and `vhFarShadowFade` uniforms, preserving exact `dev.54` parity
    when disabled or set to `0%` (default `LowSunShadows = 0.80`). To prevent a sunrise dead zone on 3D and fine tree/small-object shadows
    (`dev.60`, G473), `LowSunShadowMath.Lod3dShadowSun` feeds `LodTerrainRenderer.LodShadowMap` the clamped sun with `Lod3dMinSunY`
    admission (`BuildMatrices(..., minSunY)`), while `vhLowSun3d` sets `vhSun3dFade = 1.0` (avoiding double emergence) and drops the
    `0.015..0.03` fine-shadow choke across vanilla world shaders and `lodsurfacefinish.fsh`; `.dlshadows probe` (`LodTerrainRenderer.ShadowProbe`)
    exposes zero-allocation live shadow/cascade/LOD telemetry.

156. **Two-blocker `(H, d)` Horizon Mountain Shadow Map, level square sun-disc penumbra, and `.dlshadows` namespace** (`0.5.4-dev.57`–`dev.58`, [Session 153](sessions/SESSION_153.md)).
    In disc mode (`SunDiscSoftnessDeg > 0`, default `2.5°`, range `0..3.5°`), `lodhorizonshadow.fsh` bakes a single-layer `1024×1024`
    `RGBA16` texture storing two normalized `(height, distance) / 4096` blockers per cell: `.xy` maximizes blocker slope from ground
    (`h0 + 2`) and `.zw` maximizes `h - 0.005 * d` (with `0.025` duplicate-slot fallback) so receivers at any height `y` evaluate
    `atan(max(0, (H - y) / d))` against analytical flat-topped square sun-disc transmittance (`HorizonSunDiscMath.DiscAreaAbove`,
    matching Vintage Story's `sun.png` `2.501°` bright core). Because the blockers depend only on horizontal azimuth, sun elevation
    changes and slider tweaks in `(0, 3.5]` never require a rebake; `UniformRadiusDeg` locks the shader decoder to the published map's
    format (G471), and `r = 0` keeps `dev.56`'s single-slope ceiling bake for bit-exact parity. All shadow commands live under
    `.dlshadows` (`.dlclouds` redirects legacy shadow subcommands).

157. **Localized rain shadow and sunlit-ground decoupling with Far Clouds on** (`0.5.4-dev.59`, [Session 153](sessions/SESSION_153.md)).
    When Far Clouds steady-weather lighting is active, daytime vanilla shadow passes stay live during camera-local rain even when
    Low-Sun Shadows is off/0%, holding only `AmbientManager.DropShadowIntensity` across shadow cascades while subtracting `serverambient`
    fog and preserving stale-map guards (G472). Dawn/dusk steady-weather restoration and cloud shadow fade share `LowSunShadowMath.EmergenceRamp`
    (`-2.25°..+1.5°`, warming cloud projection at `-3°`) across C#, cached LOD, and seam fog, with `vhCloudWeatherLoss` capping
    cloud-covered rain pixels at their original rain darkness while sunlit dry valleys outside the storm remain bright and shadowed.

158. **Standing canopy shadow casters and sun-locked shadow rebuilds** (`0.5.4-dev.61`, [Session 154](sessions/SESSION_154.md)).
    To keep low-sun 3D LOD tree shadows steady as the camera moves or nearby sections dirty (G474), standing textured tree and bush
    leaf diagonals are tagged with bit 12 in both flat and clustered packed streams (`LodPackedQuadFormat`, `LodMesher`) and rendered
    as camera-independent vertical depth quads in `lodshadowmap.vsh` (twigs, markers, vines, and crossed plants stay excluded). Both
    `LodShadowMap` (`LodShadowMapMath.ChooseBuildSun`) and `HorizonShadowMap` (`HorizonSunDiscMath`) keep their baked sun direction
    locked across dirty-section and camera-recenter rebuilds until the sun-angle threshold triggers a genuine sun update, reported via
    `SunLocked` in `.dlshadows probe`.

159. **Steady sky-wind slant, isotropic falling rain tufts, phase-smooth eddies, and interior broad-shaft weaving** (`0.5.4-dev.62`–`dev.63`, [Session 154](sessions/SESSION_154.md)).
    Distant rain slant samples unsheltered sky wind via `BlockAccessor.GetWindSpeedAt` (avoiding `CurrentWindSpeedClient.Z`'s synthetic
    foliage wobble, G475) with smooth near-calm heading transitions (`0..0.05`) and slant-space exponential smoothing (`StepRainSlant`,
    `tau = 4.0 s`, snapping on the initial rain frame and freezing while paused). `lodprecipitationbody.fsh` adds 1 extra
    `textureLod(rainFoldNoise, ..., max(0.0, lod - 2.0)).b` fetch stretched 4× horizontally (`1/2048` XZ, `1/512` Y) for isotropic
    `16³ m` (`64×128 m`) falling tufts with exact color and mean density, driven by frame-by-frame phase accumulators (`StepRainAnimation`,
    zero live slider-drag jumps) with fold and non-rising bend caps, plus zero-extra-fetch pure-arithmetic lateral broad-shaft weaving
    gated strictly inside deep storms (`wetCover > 0.95 && below > 24.0`) through one coherent woven coordinate `sw` (G476). All five
    rain-animation controls live on the 2-column Developer > Clouds tab and `.dlclouds` (`Rain tufts` 65%, `Rain tuft fall` 48 b/s,
    `Rain tuft bend` 150%, `Rain eddy speed` 100%, `Rain shaft weave` 50%).

160. **Synchronized rain-cloud darkening (`TextureDataBuffer2.g` / `tile.g`), sunlit storm cloud tops, and organic rain-correlated storm clouds** (`0.5.4-dev.64`–`dev.65`, [Session 154](sessions/SESSION_154.md)).
    `RainClouds` replaces abrupt onset floors and hard `Math.Max` slabs with smooth zero-slope curves from `DropletCutoff`, proportional
    lift preserving vanilla cloud billows, a gentle thin-sky smooth drizzle floor (`smax`), bilinear 4-corner rim feathering (including
    dry lip tiles), and deterministic 2D noise keyed to the cloud parcel (`centre + gridOffset - WindTileOffset`, invariant across wind
    rolls and recentering, G478). Heavy rain and hail dim cloud bases by up to `75%` at `Storm darkening 100%` (`0..125%` dial range;
    snow stays soft at `18%..22.5%`). Engine `CloudTile.Brightness` stays on the `18%` reference curve while visible brightness eases
    separately per `CloudTile` identity; `WriteTexture` publishes `B_ref - B_visible` into unused `TextureDataBuffer2.g` (skipping known-clean
    dry frames while keeping `UploadedBuffer` published and retaining history across transient shader reloads, G477). An optional
    `cloudmap.fsh` patch darkens `TextureCol` for every cloud consumer and packs the exact removed pre-fog ambient `deltaRGB` into unused
    `tile.g` (`0x00800000`-biased finite normal float). `lodprecipitationbody.fsh` unpacks `tile.g` with zero extra precipitation uniforms
    or fetches to keep rain at its exact reference darkness, and both ordered weather (`VH_CLOUDS_ONLY` included) and an independently
    patched vanilla `cloudvolumetric.fsh` (`RainLiftPublished()` gate + `abs(d.y) < 1e-5` guard) restore `deltaRGB` smoothly toward cloud
    tops using the optically-weighted mean depth `u` along each slab segment so undersides stay dark while upper sides and tops stay sunlit.

161. **Link-time sampler unit seeding for patched vanilla shaders and gated pass-entry GL error isolation** (`0.5.4-dev.66`, [Session 155](sessions/SESSION_155.md)).
    Every successfully linked patched vanilla shader in `VanillaShadowShaderPatcher.cs` immediately writes all six injected shadow sampler
    uniforms to their dedicated non-zero units (`10..15`, including `sampler2DArray vhHorizonShadowMap`) via raw GL `CurrentProgram`
    save/restore (`SeedInjectedSamplerUnits` / `ApplyInjectedSamplerUnits`), so programs whose `(PassName, Oit)` `Use()` hook is later
    replaced by another registration under the same pass name (`standard`, `entityanimated`, `instanced`) never draw with mixed sampler
    types on OpenGL default unit `0` (G479). `BindNoiseLut3d` likewise assigns `vhNoiseLut3d` (`sampler3D`) to unit `28` unconditionally.
    To prevent a pre-existing foreign GL error from permanently latching off checked mod render passes without reintroducing steady-state
    `glGetError()` pipeline syncs (G373), indirect backends do not drain internally; instead each outer pass (`RenderFrame` warm-up,
    `DrawIndirectOpaque` growth, `DrawWaterDepthBefore`, `DrawWaterOit`, `RenderLodShadowMapPass`, `RenderHorizonShadowMapPass`,
    `DrawCloudShadowProjection`) calls zero-alloc `LodGlErrorIsolation.DrainPending` strictly before its first GL setup and only when an
    error check is actually armed (`IsWarmingUp`, `WillCheckErrors(builder, withCull, twoPass)` with `withCull: false` on non-culled passes,
    first-build, or resize), with both water passes pre-building exact indirect commands via pure-CPU `PrepareWaterIndirectCommands` inside
    their outer `try/catch` failure handlers before checking `WillCheckErrors` (G480).
162. **Comprehensive GL error isolation, pixel-store guards, per-submission cull drain gating, and cull rollback** (`0.5.4-dev.68`, [Session 156](sessions/SESSION_156.md)).
    `LodGlErrorIsolation.DrainPending` and `TryEstablishBaseline` return bounded `LodGlDrainStatus` (`Clean`, `Exhausted`, `ContextLost`)
    and terminate immediately on `GL_CONTEXT_LOST` (`0x0507`) so no drain loop can spin indefinitely (G481). Zero-alloc
    `LodGlPixelUnpackGuard` saves, clears, and restores `PixelUnpackBufferBinding` and `UNPACK_*` state (including `UnpackSwapBytes`)
    around 2D/3D texture uploads (`EnsureNoiseLut3d`, `UploadRainFoldNoise`, `UploadSilhouetteFogBatch`, `UploadSeasonAtlas`), while
    `LodTerrainRenderer.SkyWitness` guards `PixelPackBufferBinding` and `PACK_*` state around `GL.GetTexImage`. Pre-setup foreign-error
    drains cover GPU arena `CreatePage`/`Upload`/`TryRead`, depth pyramid storage checks (`NeedsStorageCheck`), `willWork`-gated HZB
    classification, TAA allocation/resize (`NeedsTaaResourceAllocation`), silhouette fog VAO/draw (with post-draw `GL.GetError()` inside
    `finally` after `LodGlStateGuard.TryRestore` and before `incoming.Use()`), precipitation volume / rain-fold noise re-arming, sampler
    creation, and `ClientSettings.GlErrorChecking`-gated engine `UploadMesh()` calls. `LodGpuCullPass` tracks independent single-pass and
    two-pass warm-up counters and exposes `WillCheckErrors(bool twoPass, LodGpuCullBucket bucket)`; opaque submissions evaluate pure
    `ShouldDrainOpaqueSubmission` against the actual cull request and `ShouldDrainPass2Cull` inside the post-rebuild Pass-2 callback so
    permanent or alternating pyramid failures never stall steady frames (G373, G482). `LodGpuDrawBackend` and `LodGpuPackedDrawBackend`
    restore GL state unconditionally on cull/draw failure via `AbortCull` / `finally`, and `GpuRendererChecks` pins the executable
    `GL.GetError()` file inventory.
163. **Read-only direct savegame import with atomic claims, live-ownership veto, and bounded server residency** (`0.5.5-dev.1`–`dev.3`, [Session 158](sessions/SESSION_158.md), [PLAN_DIRECT_SAVEGAME_IMPORT](plans/PLAN_DIRECT_SAVEGAME_IMPORT.md)).
    Instead of loading dormant explored terrain one column at a time through Vintage Story's server chunk thread, the startup savegame
    sweep reads finished columns directly from the savegame SQLite database on a private read-only connection (`LodSavegameImportReader`,
    `LodSavegameColumnDecoder`, `LodColumnBlockSource`) and feeds them into the existing LOD builder in 2×2 level-0 section groups
    (`LodDirectImport`, `LodDirectImportWorker`, controlled by `DirectSavegameImport` default `"enabled"`, optional `DirectImportFrontier`
    default `false`, and `VINTAGEHORIZONS_DIRECT_IMPORT*` overrides). Live gameplay always wins: `LodLiveColumnOwnership` tracks loaded,
    dirty, and recently touched columns so live captures veto or supersede dormant imports, while clients converge via Option A eventual
    consistency when a live edit briefly races a freshly committed import. `LodColumnClaim` attaches column fingerprints directly to
    `LodSaveSnapshot` so `LodStorageThread` and `LodStore` commit each level-0 section row and all its uncommitted claims in one SQLite
    transaction (with coalesced snapshots carrying all pending claims and live-invalidated claims deleted cleanly). `LodPipeline` bounds
    clean durable server RAM via `ServerResidentSectionMiB` (default `128`), keeping dirty, top-level, active, and claim-holding sections
    pinned and reloading evicted rows asynchronously on late quadrant merges or parent mip updates.
164. **Index-time `CurrentIncompletePass == Done` gate, terminal `Unfinished` outcome, and `RainHeight == 0` parity** (`0.5.5-dev.4`–`dev.5`, [Session 158](sessions/SESSION_158.md)).
    `LodSavegameScan.ReadExistence` parses each mapchunk's `CurrentIncompletePass` (`LodSavegameColumnDecoder.TryReadMapChunkPass`)
    during the startup scan, populating `LodColumnMap Finished` while keeping every existing row in `Exists` so the 9×9 neighbourhood
    safety test stays exact. Unfinished interior columns resolve to terminal `EnumDirectImportOutcome.Unfinished` and never enter the
    engine-loading `fallbackQueue`, eliminating worldgen fallback stalls and inaccurate ETAs (G488). `RainHeight == 0` columns are
    captured cleanly and `LiveChunkColumnSource` guards against mid-scan chunk disposal (G487).
165. **Singleplayer pause-time direct import integrated with "Load Terrain while Paused"** (`0.5.5-dev.4`, [Session 158](sessions/SESSION_158.md)).
    When singleplayer is paused with "Load Terrain while Paused" enabled, `PausedDirectImportPump` and `LodSingleplayerPauseBridge` keep
    advancing read-only direct savegame import and persistence without invoking worldgen or the engine chunk loader. Any worldgen leases
    that finish while paused are queued and drained at the top of `LodServerCaptureSystem.TickPipeline()` on unpause rather than from the
    pause pump (G489).
166. **Context-aware server tick budgets and proportional singleplayer paused rate boost** (`0.5.5-dev.6`–`dev.7`, [Session 158](sessions/SESSION_158.md)).
    Client-sized `512 KiB / 2 ms` drain caps bottlenecked `350–400 KiB` server sections to 1 section/tick across checkpoints, ready-group
    application, and warm-cache disk reloads (G490). `LodPipelineTickBudgets` separates `ClientDefault` (`512 KiB / 2 ms`, unchanged),
    `ServerLiveSingleplayer` (`2 MiB / 2 ms`), `ServerLiveDedicated` (`6 MiB / 2 ms`), and `ServerPaused` (`8 MiB / 4 ms`) across
    `PumpPersistenceCheckpoint`, `ApplyReady` (with elapsed-time guard), and `InstallLoadedSections(budgets)`. Worker `MaxInFlight` scales
    to `12` at `ChunksY = 12`, and `DirectImportColumnsPerSecond` defaults to `64` (clamped `1..512`) with a proportional singleplayer
    paused boost (`PausedRateFor`: `4×` live up to `256/s`) that immediately clamps leftover burst tokens back to live limits on resume.
167. **Copy-on-write immutable `LodSection.Runs` and `ColumnStart` arrays shared zero-copy by save, mip, and mesh snapshots** (`0.5.5-dev.8`, [Session 158](sessions/SESSION_158.md)).
    `LodSection.Runs` and `LodSection.ColumnStart` are never mutated in place after publication: `LodSection.ColumnRuns(int)` returns
    `ReadOnlySpan<ulong>`, and `SetColumn` (alongside `ReplaceColumns` and `RemoveRunsWithFlag`) always allocates replacement arrays even
    when the column run count is unchanged. `LodSaveSnapshot.Of` therefore shares `section.Runs` and `section.ColumnStart` directly —
    matching `LodMip.CreateJob` and `SectionSnapshot.From` — while keeping `Captured` and snow bitmasks cloned and retaining conservative
    `EstimatedBytes` for backpressure. This eliminates server main-thread Large Object Heap snapshot copies during fast direct import
    (G491) and closes the latent equal-length `SetColumn` race against mip and mesh workers.
168. **Publication-time seam recheck, terminal faulted mesh outcomes, and adoption-gated load repairs** (`0.5.5-dev.9`, [Session 159](sessions/SESSION_159.md)).
    When publishing a mesh with non-zero `AssumedCoveredSides`, `RecordPublishedSeamGuesses` clears any side bit whose neighbour is already
    resident, failed, or absent from `HasDataSet`, and queues one dirty repair if any bit changed — preserving the invariant that every
    recorded missing-side bit names a neighbour absent from RAM at publication time (G492). `LodWorker.MeshLoop` publishes a terminal
    `MeshResult.Failed` outcome whenever `BuildMesh` throws, releasing `meshJobInFlight` via job-ID-gated `TryReleaseMeshJob` and bounding
    retries per `InputRevision` (`HandleMeshBuildFailure`). `LodWorld.InstallLoaded` returns `bool` so `InstallLoadedSections` credits
    `PaletteEntriesRepaired` and dirties saves/renders only when the arriving section was actually adopted rather than discarded behind newer
    live data.
169. **Decoupled worker-feeding budgets, retained-bytes watermark, zero-GPU upload discard drain, and bounded read-ahead** (`0.5.5-dev.11`, [Session 159](sessions/SESSION_159.md)).
    `ScheduleMeshJobs` splits per-frame copied snapshot bytes from a separate `64 MiB` total retained-bytes ceiling (`OutstandingMeshBytes`),
    `UploadFinishedMeshes` drains stale/cancelled/failed/wrong-epoch results under a separate bounded zero-GPU discard allowance so discarded
    work never burns GPU upload slots or bytes, and `LodStorageThread` batches up to `8` reads per pass under `16 MiB / 64`-item result
    backpressure with wake-on-consume.
170. **Zero-diff cave-cull and mesher CPU shortcuts gated by an offline differential harness** (`0.5.5-dev.10`, `dev.12`, [Session 159](sessions/SESSION_159.md)).
    `LodCaveCull` and `LodMesher` accelerate occupancy span/bitset fills, ordinary-side conservative bounds, bulk sky-daylight seeding,
    directional sweep truncation, and 64-height bitset through-rays (`3.78×` faster L0, `5.58×` faster L1 on 384 real-cache sections) behind
    `LoadingDifferentialChecks` (11 golden SHA-256 digests comparing both cave fill masks and final mesh outputs). `LodLoadingTelemetry.IsUsableCamera`
    rejects unsynced Frame-1 `(0,0,0)` `CameraPos` placeholders before freezing join coverage footprints (G493).
171. **Cooperative mesh cancellation, in-sector cardinal side priority, ready overtake, bounded wave look-ahead, and 6-worker scaling** (`0.5.5-dev.13`, [Session 159](sessions/SESSION_159.md)).
    In-flight `MeshJob`s carry a lightweight `MeshCancellation` checked before cave culling and meshing; `LodRadialDemandPlanner` prioritizes
    in-sector same-wave cardinal neighbours, transfers idle slots/starts across foundation and outward planners within the shared `32/8`
    budget (`PrepareAdmissions`), and allows continuous pending-only 150 ms 1-wave look-ahead with a 2-slot reserve; `ScheduleMeshJobs` lets
    ready work overtake jobs waiting on `LoadsInFlight` sides under a non-renewing 100 ms deadline; worker count scales to
    `clamp(ProcessorCount - 4, 1, 6)` with matching 6-schedule pacing.
172. **Per-frame ready-load install pump with classification caching and decoupled local cardinal side RAM pre-loading** (`0.5.5-dev.14`–`dev.15`, [Session 159](sessions/SESSION_159.md)).
    Client ready-load installation runs on rendered frames (`PumpReadyLoadInstalls`: `1 ms / 4 MiB / 8 items`, cold-item-only-first including
    fruit-tree variants, `LodBlockClassificationCache` + `TintSlotOf` caching, G494) under a shared `3 ms` frame ceiling across install,
    schedule, and upload with 1..4-frame overrun skip debt, a progress-only single-queue-head upload rule, and visible paused-frame ownership
    preventing minimized-to-visible double-drain. `RequestMesh` starts non-resident exact-row async reads at admission and seeds L0–L3 keys
    into `PumpSidePreloads` (running before `ScheduleMeshJobs`, decoupled from mesh worker backlogs, excluding synthetic ancestors and
    `RemoteOnly`, bounded by storage queue/item/byte caps), while `ScheduleMeshJobs` retains dirty obligations across reloads via
    `RenderDirty.Restore(best)` and `RadialDemandPending` tracks actual mesh obligations only — cutting seam repairs by `91%` and builds
    per unique section from `2.30×` to `1.13×` (G495).
173. **Phase 5A teleport cleanup with uninterpolated `Entity.Pos` detection, `RequiredLoads` ownership, and travel-exempt live repairs** (`0.5.5-dev.16`–`dev.17`, [Session 159](sessions/SESSION_159.md)).
    `LodTravelDemandState` detects large horizontal displacements (`≥ 2,048` blocks) from uninterpolated `Entity.Pos` plus consecutive
    `≥ 64`-block teleport-step bursts (immune to `PlayerCamera` sub-tick interpolation, G498, and normal flight/wobble), bumping
    `DemandGeneration` independently of `worldEpoch` and `ContentRevision`. Non-renderer callers (mips, deferred captures, eager fills,
    direct imports) protect loads via `LodWorld.RequiredLoads` (`RequiredLoads ⊆ LoadsInFlight`, centralized through `ReleaseInFlight` across
    all local/remote release sites, G496) and monotonic `LodStorageThread` `RequestId` attempt IDs. Pre-jump speculative decoded loads are
    discarded on the owning thread ahead of cold-palette and byte gates via `CancelLoaded` (never touching `LoadFailed`; live-data-won
    checked before null-miss recording in `InstallLoaded`), while live-mesh repairs, `opaqueWithheld` backfills, and `arenaUploadFailed`
    retries are travel-exempt (`IsTravelExemptObligation`, G497) and out-of-range speculative first builds cancel cooperatively or reject
    pre-upload under the zero-GPU discard allowance.
174. **250 ms join-convergence timeline, benchmark-gated full-range coverage, and zero-warmup startup probe** (`0.5.5-dev.18`, [Session 160](sessions/SESSION_160.md)).
    `LodJoinTimeline` samples live join progress at 250 ms cadence (`join-timeline:` / `join-split:`), combining 128-slot per-worker
    phase-span rings + bounded 64-retry seqlock reads (separating mesh vs cave worker time), race-free `WorkerEpochCounters`,
    cold vs warm install timing, split pending-job vs retained-byte schedule stops, and submission-based `FirstDrawMs`. Full
    32,768-block coverage is benchmark-gated behind `VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1` (default OFF to keep normal joins on
    `dev.17`'s lightweight footprint, reusing scratch buffers when ON), paired with a fresh-process zero-warmup `MeshField` startup
    probe (`--pose/--range/--thresholds/--workers/--startup-sim/--copy-cache`, key-sorted SHA-256 parity digest, selected-key-only
    neighbor isolation).
175. **26-site `AggressiveOptimization` on hot mesher and cave-cull kernels with assembly metadata pin** (`0.5.5-dev.19`, [Session 160](sessions/SESSION_160.md)).
    Because .NET 10 Tiered Compilation delays Tier-1 promotion ~12.5 s under startup JIT load (G499), the exact 26 hottest mesher and
    cave-cull methods (`4` in `LodCaveCull.cs` including local functions `ScanLine`/`Sweep`/`SweepThroughWindow` and `RebuildColumn`;
    `18` in `LodMesher.cs` with named `static` `CompareHorizontalFaces`/`CompareVerticalFaces`; `2` in `LodPackedCluster.cs`; `2` in
    `LodPackedQuadFormat.cs`) carry `[MethodImpl(MethodImplOptions.AggressiveOptimization)]`. A whole-assembly IL metadata test
    (`AggressiveOptimizationSitesPinned`) pins the exact 26-method set while verifying occupancy/daylight/other methods remain unflagged,
    cutting 600-mesh warm-join time by 36% with bit-for-bit golden parity.
176. **Demand-terminal clean empty mesh publications and budgeted cold installs** (`0.5.5-dev.20`, [Session 160](sessions/SESSION_160.md)).
    `LodRenderer` tracks clean empty mesh builds in `publishedEmpty` keyed by `(InputRevision, TextureModeRevision)` (recorded in
    `PublishLegacy` ahead of `RecordPublishedSeamGuesses`, cleared on non-empty publish/eviction/reset, and included in `RemeshAll()`
    so settings toggles like Plant Detail still re-mesh). `RadialDemandTerminal` treats matching `publishedEmpty` entries as terminal so
    sparse fringe sections never trap `LodRadialDemandPlanner.minimumWave` in an infinite rebuild spin loop (G500), while draw/coverage
    stand-in gates remain untouched so recursive draw-through cannot open terrain holes (G501). `LodPipeline.PumpReadyLoadInstalls`
    batches cheap cold installs inside its existing ms/byte/item budgets with overrun skip debt instead of hard-yielding after a single
    cold item per frame (G502).
177. **8-worker scaling on `≥ 16`-thread clients pinned at 24 pending mesh jobs** (`0.5.5-dev.21`, [Session 160](sessions/SESSION_160.md)).
    `LodWorker.ResolveMeshWorkerCount(processorCount, isClient, overrideCount)` selects `8` mesh workers on `≥ 16`-thread clients
    (keeping `clamp(n - 4, 1, 6)` on `< 16`-thread clients and all servers, with an optional client-only `VINTAGEHORIZONS_MESH_WORKERS`
    override), while pinning `MaxPendingMeshJobsFor` at `24` so deeper queues do not amplify stale work or memory churn.
178. **2-worker parallel storage decode, startup install debt waiver, catch-up tick latch/window, tightened seam hold, and 6 uploads/frame** (`0.5.5-dev.22`, [Session 160](sessions/SESSION_160.md)).
    `LodStore` separates serialized SQLite blob reads (`ReadSectionBlob` returning `openGeneration` + `rowid` via `EnsureLoadOneCommand`)
    from stateless `DecodeSectionBlob` and byte/rowid/generation-guarded `DeleteCorruptSectionIfCurrent`; `LodStorageThread` runs 2
    below-normal decode workers (`UseParallelStoreDecode()`) with decoded-byte reservations against the 16 MiB watermark, save-first
    shutdown before bounded decoder join, exception isolation in `DecodeLoop`, and `storage-split:` telemetry (G505). On frames with zero
    downstream mesh/upload work, `LodDrainBudget.TryConsumeInstallTurn` waives install overrun skip debt; `CanUseSoftMeshFallback`
    requires all mesh workers and load queues idle (`activeOrQueuedMeshes == 0 && pendingLoadResults == 0 && loadsInFlight == 0`) with
    `SideWaitMaxMilliseconds = 250` (G503); tick install allowance pairs the one-shot frame-pump skip latch with a `250 ms` `Volatile`
    window so back-to-back catch-up ticks never pull cold installs onto the game tick (G504); and `MeshUploadsPerFrame` rises from `4` to
    `6` inside the existing 2 ms / 4 MiB / 3 ms ceilings.
179. **Starving-frame install borrowing and bulk `v4` / Tier-1 `v5` storage decode (`0.5.5-dev.23`, Session 161):**
    `LodFrameLoadingBudget.InstallBudgetForFrame` borrows `2.0 ms / 16 items` inside the unchanged `3.0 ms` shared frame ceiling
    (with the overrun debt threshold capped strictly at `3.0 ms` so any install breaching the ceiling still pays skip debt) whenever
    `ActiveOrQueuedMeshes < MeshThreads && PendingMeshResults == 0`, while keeping `PumpSidePreloads` in its pre-schedule slot inside
    the `3.0 ms` ceiling so seeds remain in `RenderDirty` and neighbors enter `LoadsInFlight` before seam-hold checks (G507). On
    storage decode, `LodStore.DeserializeV4` bulk-reads column counts and run arrays via `bounded.ReadExactly(MemoryMarshal.AsBytes(...))`
    (preserving `MaxUnpackedSectionBytes - bounded.Consumed` and endianness handling, eliminating ~50k–100k per-item `BinaryReader`
    calls on `DeflateStream`, G506), and `LodStore.DeserializeV5Core` carries `[MethodImpl(MethodImplOptions.AggressiveOptimization)]`
    (27th pinned site in `AggressiveOptimizationSitesPinned`) with `[AggressiveInlining]` on its per-run helpers (`TryReadCanonicalVarint`,
    `TryReadCanonicalZigZag3`, `ZigZagDecode`, `LodSection.PackRun`).
180. **Budgeted seasonal refresh and sampled-prefix tint readiness (`0.5.5-dev.25`, Session 161):**
    `LodTintRegistry.CompleteRefresh(int sampledUpTo)` advances `ReadySlotCount` monotonically strictly through `sampledUpTo` so slots
    registered after that cursor stay unready until sampled, and `InvalidateReadiness()` clears `slotReferenceTaken` alongside readiness
    (G509). `LodSeasonalRefreshStepper` replaces `LodTerrainRenderer`'s single `seasonalRefreshSlot` cursor with split `TintSlot` and
    `ClimateRow` cursors and atomic `Reset()` on calendar jumps and world clears: when `seasonalStateInitialized` is true and a late
    tint slot registers while idle, `StepIdleUnreadySlots` samples only the unready suffix at the current camera position under a `1.0 ms`
    budget and publishes immediately without re-walking the 128-row `climateField` or resetting the 30 s cadence; active full passes
    batch units up to `1.0 ms/frame` while blocking (`!initialized || HasUnreadySlots`), keep startup tint+climate publication coupled
    (deferring the final sweep when sampling exhausts the budget), publish caught-up tints early if a late slot arrives mid-periodic-pass,
    and keep non-blocking periodic refreshes at 1 unit/frame (G508).
181. **Distant anti-aliasing session comparison infrastructure, transactional commit, CPU adaptive schedule, and bit-exact `RoundHalf` (`0.5.5-dev.26`, Session 162):**
    `LodTaaCommitState` prepares pending TAA slot, stillness, jitter phase, and timestamps before drawing and commits atomically via
    `TryCommit` only after both the GPU draw and GL state restoration succeed. Session-only `.dltaa compare` supports `current`, `trial`,
    `adaptive` (CPU-only M2+M3 schedule: Original 8 Halton, moving `sharpen 0.50 / nudge 0.50 / blend 0.92`, `50 ms` confirmed stop on a
    unified per-second clock, anchored `200 ms` ramps to settled `sharpen 0.25 / parked nudge 1.00`, `50 ms` sharpen return / instant `0.50`
    nudge snap on motion, preserving `0` user sharpen/nudge bypass), `adaptive-round` (M2+M3 + `RoundHalfRgb` only), `adaptive-m4` (60 FPS
    anchor), and `adaptive-m4-120` (120 FPS anchor), cleared on intentional dial edits, `OnLeaveWorld()`, and `Dispose()` and never saved to
    disk; `FormatDistantAntiAliasingStatus()` formats status without arming delayed GPU timers. `lodtaaresolve.fsh` preserves the exact
    legacy expression sequence inside `if (adaptiveFlags == 0)` for bit-exact `current`/`trial` parity (G511) and splits `adaptiveFlags`
    into bit `0` (`px/s` motion scaling + `exp2(k * log2(share))` before spatial ramp) and bit `1` (bit-exact GLSL 3.30 `RoundHalfRgb` with
    three independent RGB salts and monotonic `FramesResolved` seed fixing AMD RDNA4 `RGBA16F` truncation latching, G510). GPU capture spans
    (`HitchLodTaaCopy` and inner `HitchLodTaa` with outer `timeGpu: false`) plus `taaDiagnostics` and per-frame `taa` validity records keep
    `.dlframe` analysis isolated and paired strictly by submitted `frame` ID. Based on owner live playtest of `dev.26`, `adaptive-round` is
    the working base (`adaptive-m4-120` retained as challenger; 60 FPS `adaptive-m4` ruled out as too slow to settle at ~425 FPS) ahead of
    moving snow-staircase Moiré mitigation (G513).
182. **Distant anti-aliasing M5–M6 promotion: rotation/parallax-aware clipping, slope-aware disocclusion probe, per-axis motion nudge, and one-time config migration (`0.5.5-dev.27`–`dev.31`, Session 163):**
    Promoted `adaptive-probe-120` (`DefaultShaderFlags = 31`: bit `0` 120 FPS `px/s` + `exp2` time scaling, bit `1` bit-exact `RoundHalfRgb`, bit `2` rigid-rotation clip decoupling, bit `3` projective parallax + 2×2 Catmull-Rom anti-ringing clamp, bit `4` contiguous 1-px `sceneDepth`-only downstream disocclusion probe with affine reciprocal-depth slope trend `invZTap > 1.05 * invZRef` and `probeCount = min(18, 2 + int(ceil(8.0 * parallaxPx)))`, keeping `lodtaaresolve.fsh` byte-identical at SHA-256[:16] `27935400ee157591`) to the default shipping AA path (`Current`). Promoted `LodTaaMath` defaults to `DefaultFeedback = 0.92f` (`MaxFeedback` kept `0.97f`), `DefaultSharpen = 0.70f` (`0.5×` confirmed-still ramp), and `DefaultNudge = 1.00f` (per-axis hysteretic `1.0× ↔ 0.5×` switch keyed to `12 / 8 px/s` rotational screen speed via explicit `NarrowX`/`NarrowY` latches, G516). All 6 `.dlconfig` dials drive the promoted path directly. Added uninitialized `VintageHorizonsConfig.TaaModel` (`CurrentTaaModel = 2`) with one-time `ResetOutdatedTaaDials(configLoaded)` upgrading only untouched 0.5.4 defaults (`0.97→0.92`, `1.00→0.70`, `0.50→1.00`) while preserving custom values and explicit zeroes. Trimmed `.dltaa compare` to `[current|legacy|clear]` (with `legacy` using frozen 0.5.4 blend/sharpen/nudge/still while preserving live `Reach` and `Clip`, `flags = 0`, frame-count stillness), emitted `variant = "current-m6"` / `"legacy"` and `effectiveNudgeX`/`Y` in `.dlframe` diagnostics, and updated VTML-safe slider tips (G514–G516).
183. **ZFar-invariant vanilla and cached water shore foam and underwater murkiness (`0.5.5-dev.32`, Session 164):**
    Vanilla `Camera.ZFar` is fixed at `3000f` and `fogandlight.fsh`'s `linearDepth()` returns `eyeDepth / zFar`; because `ShaderRegistry.HandleIncludes` is recursive, `ShaderProgramBase.Use()` automatically uploads live `ZNear`/`ZFar` to both vanilla shaders and our mod shaders (reversing the second half of G331). Lifting `MainCamera.ZFar` for LOD terrain and Farseer silhouettes (`8,704–33,280` blocks) shrank `linearDepth()` by `3000 / zFar`, stretching shore foam across entire lakes and weakening underwater murkiness proportionally. `VanillaShadowShaderPatcher.TryPatchWaterDepthScale` now normalizes signed depth gaps in `chunkliquid.fsh` (`* (vhWaterDepthNorm != 0 ? zFar / 3000.0 : 1.0)` before `< 0.001` and `abs()`, covering water `* 1500`, lava `* 1000`, the `0.001` foreground guard, and the `0.05` clamp) and `getUnderwaterMurkiness()` in `underwatereffects.fsh` across all 8 vanilla underwater consumers (`chunkopaque`, `chunktopsoil`, `chunktransparent`, `chunkliquid`, `entityanimated`, `standard`, `particlescube`, `particlesquad`), decoupled from the shadow-pass gate so particles receive no shadow samplers and missing/duplicate water anchors never disable unified shadows. Water-normalized shader instances are tracked in a `ConditionalWeakTable<ShaderProgramBase, object>` gated on active uniform location `>= 0` (G518). Cached shaders drop redundant `vhLinearDepth`/`vhZNear`/`vhZFar`, normalize `vhShoreGap` directly on `linearDepth()` in `lodfragmentinputs.fsh`, and route both exact and fallback `vhUnderwaterMurkiness()` paths in `lodwatermurk.fsh` through the same `VH_VANILLA_ZFAR = 3000.0` scale; `getSkyMurkiness()`/`vhSkyMurkiness()` stay untouched so clear sky depth `1.0` never goes negative. `.dlwater depthscale [on|off]` provides a session-only A/B toggle (`vhWaterDepthNorm`, default `1`). Distant/angled `D24` depth quantization exposed by restoring full vanilla murk/foam strength is tracked in `dev/TODO.md` (G517).
184. **7/8 (`0.875`) exposed level-7 water/lava surface height (`0.5.5-dev.33`, Session 165):**
    Decompiled `ChunkTesselator.waterLevels[7]` is `0.875f`, whereas cached LOD water previously meshed exposed `LiquidLevel == 7` tops at full `1.0` (`+1/8`-block height step at the vanilla seam). `LodBlockPolicy.LoweredWaterTable`, `LodWorker`, `LodMesher`, and `LodTerrainRenderer` now lower exposed level-7 water/lava top faces to `0.875` while keeping shorelines, wet slabs, stacked liquids, and terraced deep/shallow river steps sealed (`WetSlabChecks.cs`).
185. **Hoist all fragment screen-space derivatives before `discard` (`0.5.5-dev.34`, Session 165):**
    Executing `dFdx`/`dFdy`/`fwidth` after `lodownershiptest.fsh`'s per-pixel `discard;` causes AMD OpenGL 2×2 pixel quads to read killed helper lanes along the vanilla handoff, producing exact odd/even parity 1-px dark land lines and opaque cyan water dashes (G519). All 7 affected fragment shader files (`lodterrainbody.fsh`, `lodwaterfragment.fsh`, `lodsurfacecolor.fsh`, `lodsurfacefinish.fsh`, `lodterrainpackeddepth.fsh`, `lodterrainpackedouterdepth.fsh`, `lodsilhouette.fsh`) now hoist all derivatives (`worldPos.xyz`, `sectionLocal`, `terrainPos.xz`, and flat-axis `vhPlaneUv`) to the top of `main()` before any `discard;`, permanently enforced across all 13 expanded fragment shaders by `StaticAssetChecks.FragmentDerivativesPrecedeDiscard`. Removed `dev.33`'s temporary `.dltaa solidseam` toggle in `dev.35` once the seam was verified invisible with it off.
186. **Default `.dlhitch` off and condense client/server logs and `.dlinfo` (`0.5.5-dev.35`, Session 165):**
    `LodHitchRecorder` now defaults to `enabled = false` (opt-in via `.dlhitch on`) so normal sessions incur zero per-minute log output and zero profiler/allocation-sampler overhead. Per-send server assist logs (`sent N keys`, `offered N sections`) are gated behind `VINTAGEHORIZONS_STATS=1`; join sync, hardware/GC/config startup essays, and routine shader/fog diagnostics move to `Detail`/`VerboseDebug` (preserving `VINTAGEHORIZONS_STATS=1` scripts and required markers); periodic silhouette/cache/climate logs run on a 5-min unchanged-skipping cadence with zero counters omitted; `TryReadTextureMean` skips `Assets.TryGet` on our synthetic `Origin == null` dense-leaf/bush-sheet assets (G520); recoverable errors/warnings log concise single-line `e.Message` instead of raw stack traces; and `.dlinfo` prints a 3-line summary by default (`.dlinfo full` for complete counters).

## Concurrency invariants

- No worker mutates `LodWorld` or a live section.
- No background task reads the live block registry.
- Every asynchronous request eventually produces success, explicit failure, cancellation, or retryable state.
  The one exception is a network request outside the protocol's bounds, which gets no reply
  (settled decision 61); the mod's own client never sends one.
- A completed server-assist read cannot cross player-session identity or reorder a later
  response ahead of an earlier accepted read.
- Queue backpressure is applied before retaining large chunk, mesh, or section snapshots.
- Dirty state is cleared only when responsibility for that exact revision has transferred safely.
- A stale result cannot overwrite a newer section revision.
- Every worker result carries a world epoch or an equivalent teardown identity; clearing
  a queue alone cannot stop an in-progress job from publishing afterward.
- Shutdown either persists acknowledged work or reports exactly what remained.
- Diagnostics must not be capable of killing a worker thread.

## What is deliberately derived from source

File inventories, method lists, queue field names, and module counts are not maintained here. They are cheap to obtain accurately with repository search and expensive to keep correct in prose.
