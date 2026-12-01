using System.Reflection;
using Vintagestory.API.Client;

namespace VintageHorizons.Checks;

public static class VanillaReadinessChecks
{
    public static void Run(Check c)
    {
        CoordinateMapping(c);
        WindowCalculation(c);
        CandidateWindowAndRing(c);
        MovingWindowQueuesFrontier(c);
        CommittedOwnershipIsRevalidatedWholesale(c);
        SectionCountsSurviveEveryWindowOperation(c);
        StabilizationAndPublication(c);
        DeferredObservationQueue(c);
        AggregateClassification(c);
        VerticalColumnReadiness(c);
        NearestIncompleteColumn(c);
        OwnershipMask(c);
        ShaderAddressAgreement(c);
        BoundaryRevalidation(c);
        WindowInvalidationAndTeardown(c);
        SteadyStateAllocation(c);
        ChunkGeometryBinding(c);
        MaskForgetsEvictedColumns(c);
        MaskExcludedCellsOwnGroundWithoutATexel(c);
        OwnershipStopsAtTheEnginesDrawRange(c);
        RecordedSpheresDriveTheLossSweep(c);
        RangeEntryQueuesCellsAtFrontWithoutWeakeningGain(c);
        BandOwnershipIgnoresTheCellsNoMeshOccupies(c);
        FreshChunksAreRecheckedUntilHandedOver(c);
        FreshChunkWatchesEndCleanly(c);
        IncrementalResyncSkipsChunkLookupsOnUnreadyCells(c);
    }

    /// <summary>
    /// A chunk the engine has just announced is rechecked at the front of every frame's probes
    /// until it is handed to the game (0.4.135).
    ///
    /// <para>
    /// The engine announces a chunk before tesselating it, so the probe answering the
    /// announcement finds nothing and leaves the cell Pending in no queue. Before this it waited
    /// for the interior sweep - about 190 frames at a 256-block view distance - while vanilla was
    /// already drawing it and the cache drew it too, which is how coarse stand-ins came to show
    /// over freshly loaded ground. What must not change is the rule for handing it over: still
    /// two observations a render frame apart, through the publication handshake.
    /// </para>
    /// </summary>
    static void FreshChunksAreRecheckedUntilHandedOver(Check c)
    {
        var model = new VanillaRenderReadiness(8, 4);
        model.SetWindow(0, 0, 8, 8);
        DrainQueue(model);
        var fresh = new VanillaChunkCell(3, 1, 3);
        var swept = new VanillaChunkCell(5, 2, 5);

        // The announcement and the probe that answers it, before tesselation.
        model.EnqueueCandidate(fresh, 10, engineEvent: true);
        c.True(model.Watch(fresh, nowMs: 1000), "an announced cell goes on the fresh-chunk list");
        c.Eq(1, model.PendingWatches, "and takes one place on it");
        model.TryDequeueCandidate(out _);
        model.Observe(fresh, rendered: false, 10, out _);
        c.Eq(VanillaReadinessState.Pending, model.State(fresh), "the first probe finds nothing to hand over");

        // Next frame: sweep work queued earlier does not hold it back.
        model.EnqueueCandidate(swept, 11);
        c.Eq(1, model.PromoteWatched(11, 1016, 10_000, 64, promote: true),
            "the watched cell is put back into the probes");
        c.True(model.TryDequeueCandidate(out VanillaChunkCell first), "and is probed");
        c.Eq(fresh, first, "ahead of sweep work that was queued before it");
        c.False(model.Observe(fresh, rendered: true, 11, out _),
            "one observation still hands nothing over");
        c.True(model.TryDequeueCandidate(out VanillaChunkCell second) && second == swept,
            "the sweep's cell is still probed in the same frame");

        // The frame after: the watch and the deferred observation both want it; it is probed once.
        c.Eq(1, model.PromoteWatched(12, 1032, 10_000, 64, promote: true),
            "the watched cell is promoted again for its second look");
        c.Eq(0, model.PromoteObserved(12, 8),
            "the deferred observation finds it already at the front and does not queue it twice");
        c.True(model.TryDequeueCandidate(out VanillaChunkCell again) && again == fresh,
            "it is probed first");
        c.False(model.TryDequeueCandidate(out _), "and only once");
        c.True(model.Observe(fresh, rendered: true, 12, out VanillaReadinessPublication ready),
            "a second observation a frame later proposes the hand-over");
        c.True(model.ResolvePublication(ready, accepted: true), "through the ordinary handshake");
        c.Eq(1000L, model.TakeAnnouncement(fresh), "the announcement time is there to measure the wait");
        c.Eq(0L, model.TakeAnnouncement(fresh), "and is taken only once");

        c.Eq(0, model.PromoteWatched(13, 1048, 10_000, 64, promote: true),
            "a handed-over cell is not probed again from the list");
        c.Eq(0, model.PendingWatches, "and leaves it");
        c.False(model.Watch(fresh, 2000), "a committed cell has nothing to wait for and is not watched");

        // A cell the sweep already queued keeps its place rather than appearing twice.
        var queued = new VanillaChunkCell(1, 0, 1);
        DrainQueue(model);
        model.EnqueueCandidate(queued, 20);
        model.Watch(queued, 3000);
        c.Eq(0, model.PromoteWatched(20, 3000, 10_000, 64, promote: true),
            "a watched cell that is already queued is not queued again");
        c.True(model.TryDequeueCandidate(out VanillaChunkCell only) && only == queued, "it is still there once");
        c.False(model.TryDequeueCandidate(out _), "and nowhere else");
    }

    /// <summary>
    /// The ways a watch ends without a hand-over, each returning the cell to the ordinary sweeps -
    /// which is all this list ever changes: how soon a cell is looked at, never what it is given.
    /// </summary>
    static void FreshChunkWatchesEndCleanly(Check c)
    {
        // Past its limit.
        VanillaRenderReadiness model = WatchModel();
        var late = new VanillaChunkCell(2, 0, 2);
        model.Watch(late, 1000);
        c.Eq(0, model.PromoteWatched(1, 1000 + 10_001, 10_000, 64, promote: true),
            "a cell still waiting past the limit is not promoted");
        c.Eq(1L, model.WatchesExpired, "it is counted as expired");
        c.False(model.IsWatched(late), "and leaves the list");
        c.Eq(0L, model.TakeAnnouncement(late), "taking its announcement with it");

        // Switched off: the list is only kept tidy.
        model = WatchModel();
        var idle = new VanillaChunkCell(2, 1, 2);
        model.Watch(idle, 5000);
        c.Eq(0, model.PromoteWatched(2, 5016, 10_000, 64, promote: false),
            "with fast confirmation off nothing is promoted");
        c.False(model.TryDequeueCandidate(out _), "and nothing is queued");
        c.True(model.IsWatched(idle), "but the cell stays listed, so its wait is still measured");
        c.Eq(5000L, model.TakeAnnouncement(idle), "from when it was announced");
        c.Eq(0, model.PromoteWatched(3, 5032, 10_000, 64, promote: true),
            "a watch whose announcement was already taken is over");
        c.False(model.IsWatched(idle), "and leaves the list rather than being measured twice");

        // Unwatched by the caller (out of range, or tesselated to nothing).
        model = WatchModel();
        var buried = new VanillaChunkCell(4, 0, 4);
        model.Watch(buried, 6000);
        model.Unwatch(buried);
        c.False(model.IsWatched(buried), "an unwatched cell is off the list at once");
        c.Eq(0, model.PromoteWatched(3, 6016, 10_000, 64, promote: true),
            "and its stale entry promotes nothing");
        c.Eq(0, model.PendingWatches, "and is dropped");

        // Its column leaving the window. A ring slot then serves another column, which must not
        // inherit either the watch or the time it was measured from.
        var moving = new VanillaRenderReadiness(8, 4);
        moving.SetWindow(0, 0, 4, 4);
        DrainQueue(moving);
        var departing = new VanillaChunkCell(1, 1, 1);
        moving.Watch(departing, 7000);
        moving.SetWindow(8, 8, 4, 4);
        DrainQueue(moving);
        var arriving = new VanillaChunkCell(9, 1, 9);
        c.False(moving.IsWatched(arriving), "the column now in that ring slot is not watched");
        c.Eq(0L, moving.TakeAnnouncement(arriving), "and has no announcement of its own");
        c.Eq(0, moving.PromoteWatched(4, 7016, 10_000, 64, promote: true),
            "the departed column's entry promotes nothing");
        c.Eq(0, moving.PendingWatches, "and is dropped");

        // World teardown empties the list.
        model = WatchModel();
        model.Watch(new VanillaChunkCell(5, 3, 5), 8000);
        model.Clear();
        c.Eq(0, model.PendingWatches, "clearing the tracker empties the list");
    }

    /// <summary>An 8x8 window with its setup work drained, for one watch scenario each.</summary>
    static VanillaRenderReadiness WatchModel()
    {
        var model = new VanillaRenderReadiness(8, 4);
        model.SetWindow(0, 0, 8, 8);
        DrainQueue(model);
        return model;
    }

    /// <summary>
    /// The measurement behind `.dlskip why`: whether a section's own geometry band is owned,
    /// as against whether its whole bedrock-to-sky box is.
    ///
    /// <para>
    /// `Classify` asks the second question, and the answer in play has always been no - the
    /// whole-mesh skip has never fired in any log. One unowned cell anywhere in the column
    /// disqualifies the section, and the bottom cells are unownable by construction: solid
    /// stone with no exposed face holds no mesh, and a chunk nobody has visited was never
    /// tesselated, so neither can report drawn. The cached mesh does not occupy those cells.
    /// </para>
    /// </summary>
    static void BandOwnershipIgnoresTheCellsNoMeshOccupies(Check c)
    {
        const int capacity = 8;
        const int vertical = 8;
        var model = new VanillaRenderReadiness(capacity, vertical);
        model.SetWindow(0, 0, 8, 8);

        // One L0 section covers a 2x2 block of chunk columns. Own every cell of it from Y=3
        // upward and leave the three deep bands unowned, which is the shape play produces.
        long key = LodWorld.SectionKey(0, 0, 0);
        for (int z = 0; z < 2; z++)
        for (int x = 0; x < 2; x++)
        for (int y = 3; y < vertical; y++)
            CommitReady(model, new VanillaChunkCell(x, y, z), frame: 10 + y);

        c.Eq(VanillaSectionOwnership.Mixed, model.Classify(key),
            "the whole-column rule refuses the section for cells no mesh occupies");
        c.True(model.AllOwnedInBand(key, 3, vertical - 1),
            "while the band the mesh actually occupies is completely owned");
        c.False(model.AllOwnedInBand(key, 0, vertical - 1),
            "and asking for the whole column agrees with Classify");

        // A hole inside the band is a real disqualification and must still be caught.
        c.False(model.AllOwnedInBand(key, 2, vertical - 1),
            "one unowned band below the geometry still refuses when it is asked about");

        var gap = new VanillaChunkCell(1, 5, 1);
        c.True(model.Observe(gap, rendered: false, 100, out VanillaReadinessPublication loss),
            "a cell inside the band can be lost");
        c.True(model.ResolvePublication(loss, accepted: true), "and committed as lost");
        c.False(model.AllOwnedInBand(key, 3, vertical - 1),
            "a hole inside the occupied band disqualifies the section");

        // Out-of-window columns answer false rather than being skipped as absent, so the
        // measurement cannot report ownership over ground nothing is tracking.
        long outside = LodWorld.SectionKey(0, 100, 100);
        c.False(model.AllOwnedInBand(outside, 0, vertical - 1),
            "a section outside the tracked window is never reported owned");

        // A band clamped past the world answers on what exists rather than throwing.
        c.NoThrow(() => model.AllOwnedInBand(key, -5, vertical + 20),
            "an out-of-range band is clamped rather than throwing into the render thread");
        c.False(model.AllOwnedInBand(key, 6, 3), "an inverted band owns nothing");

        HighestSuppressingCellSkipsAir(c);
        LeavingTheObservedStateReleasesItsQueueSlot(c);
    }

    /// <summary>
    /// A cell that stops being ObservedRendered must give up its observation-queue slot.
    ///
    /// <para>
    /// The flag and the ring can disagree, and when they do the flag wins: `QueueObservation`
    /// refuses to queue a cell that is already marked queued. So a cell whose entry was
    /// discarded while the flag stayed set is marked queued forever and never enters the
    /// deferred path again - it reaches ObservedRendered and waits for a sweep to happen past
    /// it. Nothing incorrect is ever committed, because the two-observation rule is enforced by
    /// the frame stamp rather than by this flag, which is precisely why it survived: the
    /// symptom is slower ownership, not wrong ownership.
    /// </para>
    /// </summary>
    static void LeavingTheObservedStateReleasesItsQueueSlot(Check c)
    {
        var model = new VanillaRenderReadiness(8, 4);
        model.SetWindow(0, 0, 8, 8);
        // SetWindow queues every column the window gained, which here is all of them - and the
        // candidate ring is exactly cell-sized, so it is left FULL. PromoteObserved breaks out
        // when the candidate queue is full, so without draining first this measures the queue
        // depth rather than the flag lifecycle it is written for.
        DrainQueue(model);
        var cell = new VanillaChunkCell(2, 1, 2);

        model.Observe(cell, rendered: true, 10, out _);
        c.Eq(VanillaReadinessState.ObservedRendered, model.State(cell),
            "a first true observation defers the cell");
        c.Eq(1, model.PendingObservations, "and takes an observation slot");

        // The engine changes its mind before the second observation - a chunk unloads, the
        // culler turns it off, the range rule refuses it. The cell drops back to Pending.
        model.Observe(cell, rendered: false, 11, out _);
        c.Eq(VanillaReadinessState.Pending, model.State(cell), "a false observation demotes it");

        // The stale ring entry is discarded rather than treated as a live reservation.
        model.PromoteObserved(12, 8);
        c.Eq(0, model.PendingObservations, "the stale observation entry is discarded");

        // The real assertion: the cell can be deferred again. Before the fix this second
        // observation reached ObservedRendered and was never queued, so nothing promoted it.
        model.Observe(cell, rendered: true, 20, out _);
        c.Eq(VanillaReadinessState.ObservedRendered, model.State(cell), "it can be observed again");
        c.Eq(1, model.PendingObservations, "and it takes a slot again rather than being refused");

        c.Eq(1, model.PromoteObserved(21, 8), "so the deferred path still promotes it");
        c.Eq(0, model.PendingObservations, "and releases the slot on promotion");

        // Repeated cycles must not leak slots either.
        for (int cycle = 0; cycle < 20; cycle++)
        {
            DrainQueue(model);
            model.Observe(cell, rendered: true, 30 + cycle * 3, out _);
            model.Observe(cell, rendered: false, 31 + cycle * 3, out _);
            model.PromoteObserved(32 + cycle * 3, 8);
        }
        DrainQueue(model);
        c.Eq(0, model.PendingObservations, "twenty oscillations leak no observation slots");
        model.Observe(cell, rendered: true, 200, out _);
        c.Eq(1, model.PendingObservations, "and the cell is still able to defer afterwards");
    }

    /// <summary>
    /// The top of the band that can actually hide a fragment, which is not the top of the
    /// owned band. Air cells are owned and excluded from the mask at the same time (G40), so a
    /// measurement that read ownership alone would report cached geometry as covered while the
    /// player watches it stand there.
    /// </summary>
    static void HighestSuppressingCellSkipsAir(Check c)
    {
        var model = new VanillaRenderReadiness(8, 8);
        model.SetWindow(0, 0, 4, 4);
        var column = (X: 2, Z: 2);

        c.Eq(-1, model.HighestSuppressingY(column.X, column.Z),
            "a column with no ownership suppresses nothing");

        // Ground at Y=3, air owned above it - the ordinary shape of a surface column.
        for (int y = 3; y <= 6; y++)
            CommitReady(model, new VanillaChunkCell(column.X, y, column.Z), frame: 10 + y);
        for (int y = 4; y <= 6; y++)
            model.SetMaskExcluded(new VanillaChunkCell(column.X, y, column.Z), excluded: true);

        c.Eq(3, model.HighestSuppressingY(column.X, column.Z),
            "the top of the suppressing band is the ground, not the owned air above it");

        // Un-excluding the top cell moves it, which is what proves the exclusion is what the
        // measurement is reading rather than the ownership.
        model.SetMaskExcluded(new VanillaChunkCell(column.X, 6, column.Z), excluded: false);
        c.Eq(6, model.HighestSuppressingY(column.X, column.Z),
            "a cell that stops being excluded becomes the top of the band");

        c.Eq(-1, model.HighestSuppressingY(99, 99),
            "a column outside the window suppresses nothing rather than throwing");
    }

    /// <summary>
    /// The tracker's half of the exact draw-range rule: it remembers where the engine measures
    /// each committed chunk from, and hands back the ones the engine has stopped drawing.
    ///
    /// <para>
    /// The point of storing the sphere at all is that the sweep must not need the chunk. A
    /// sweep that took the client's chunk lock once per committed cell every time the player
    /// crossed a block boundary would be G45 with a new name, so what is asserted here is that
    /// the whole loss decision is answerable from tracker state alone.
    /// </para>
    /// </summary>
    static void RecordedSpheresDriveTheLossSweep(Check c)
    {
        const int capacity = 8;
        const int vertical = 4;
        var model = new VanillaRenderReadiness(capacity, vertical);
        model.SetWindow(0, 0, 8, 8);

        var near = new VanillaChunkCell(1, 2, 1);
        var far = new VanillaChunkCell(6, 2, 6);
        CommitReady(model, near, frame: 10);
        CommitReady(model, far, frame: 10);

        c.False(model.TryGetDrawSphere(near, out _, out _, out _),
            "a cell starts with no recorded sphere, so the sweep leaves it to the bounded rule");
        c.Eq(0, model.CellsWithDrawSphere(), "and none are counted");

        // Centres placed at the middle of each chunk for legibility; the rule does not care.
        c.True(model.SetDrawSphere(near, 48f, 48f, VanillaDrawRangeState.EverywhereLod),
            "an active cell records the engine's measurement");
        c.True(model.SetDrawSphere(far, 208f, 208f, VanillaDrawRangeState.EverywhereLod),
            "so does its neighbour");
        c.True(model.TryGetDrawSphere(far, out float centreX, out float centreZ, out int lodMask),
            "the recorded sphere reads back");
        c.Eq(208f, centreX, "with its X intact");
        c.Eq(208f, centreZ, "and its Z");
        c.Eq(VanillaDrawRangeState.EverywhereLod, lodMask, "and the pool levels it was holding");
        c.Eq(2, model.CellsWithDrawSphere(), "both committed cells now carry one");

        var losses = new List<VanillaChunkCell>();

        // A 200-block view distance from the origin: the near chunk's centre is 68 blocks out
        // and stays; the far one is 294 and does not.
        var range = new VanillaDrawRangeState(0, 0, 200 * 200 + 400, lod0BiasSq: 0f, lod2BiasSq: 0.45);
        c.Eq(1, model.CollectRangeLosses(range, losses), "exactly the cell past the bound is collected");
        c.Eq(far, losses[0], "and it is the far one");

        // Nothing is withdrawn by collecting. The caller still has to run the publication
        // handshake, so a collect that ran and then failed to publish cannot leave the CPU
        // aggregates and the GPU mask disagreeing about who owns the ground.
        c.Eq(VanillaReadinessState.VanillaReady, model.State(far),
            "collecting proposes nothing on its own");
        c.True(model.Observe(far, rendered: false, 20, out VanillaReadinessPublication loss),
            "the collected cell proposes loss through the ordinary path");
        c.True(model.ResolvePublication(loss, accepted: true), "and commits it");
        c.Eq(VanillaReadinessState.Pending, model.State(far), "the far cell is cache-owned again");

        model.ClearDrawSphere(far);
        c.False(model.TryGetDrawSphere(far, out _, out _, out _),
            "a demoted cell forgets its sphere rather than being re-tested from it");
        c.Eq(0, model.CollectRangeLosses(range, losses),
            "and is not collected twice");

        // A cell with no recorded sphere is skipped, never demoted. Those cells were decided
        // by the conservative bound - air, or a chunk holding no mesh - and the sweep has no
        // business withdrawing ownership it cannot re-derive.
        var unrecorded = new VanillaChunkCell(7, 3, 7);
        CommitReady(model, unrecorded, frame: 30);
        c.Eq(0, model.CollectRangeLosses(range, losses),
            "a committed cell with no sphere is left alone however far away it is");
        c.Eq(VanillaReadinessState.VanillaReady, model.State(unrecorded),
            "and keeps its ownership");

        // An unavailable range state must sweep nothing at all, or a failed culler read would
        // withdraw ownership from the entire world in one frame.
        model.SetDrawSphere(unrecorded, 240f, 240f, VanillaDrawRangeState.EverywhereLod);
        c.Eq(0, model.CollectRangeLosses(default, losses),
            "an unavailable range state collects nothing");
        c.Eq(1, model.CollectRangeLosses(range, losses),
            "while a usable one still finds the same cell");

        // The ring is mirrored state and a slot changing hands has to forget the sphere with
        // everything else. An arriving column inheriting the departed column's geometry would
        // be tested against the wrong ground, and near the boundary that decides whether it is
        // drawn at all - G44 with a different payload.
        var evicting = new VanillaRenderReadiness(capacity, vertical);
        evicting.SetWindow(0, 0, 4, 4);
        var held = new VanillaChunkCell(1, 2, 1);
        CommitReady(evicting, held, frame: 10);
        evicting.SetDrawSphere(held, 48f, 48f, VanillaDrawRangeState.EverywhereLod);
        c.True(evicting.TryGetDrawSphere(held, out _, out _, out _), "the sphere is held before the slide");

        evicting.SetWindow(capacity, capacity, 4, 4);
        var arriving = new VanillaChunkCell(held.X + capacity, held.Y, held.Z + capacity);
        c.Eq(VanillaReadinessMask.TexelIndex(held.X, held.Y, held.Z, capacity, vertical),
            VanillaReadinessMask.TexelIndex(arriving.X, arriving.Y, arriving.Z, capacity, vertical),
            "the arriving column really does reuse the departed column's slot");
        c.False(evicting.TryGetDrawSphere(arriving, out _, out _, out _),
            "and does not inherit the departed column's sphere");
        c.Eq(0, evicting.CellsWithDrawSphere(), "no measurement survives the slide");
    }

    static void CoordinateMapping(Check c)
    {
        c.Eq(0, VanillaRenderReadiness.ChunkCoordinate(0.0), "world zero maps to chunk zero");
        c.Eq(0, VanillaRenderReadiness.ChunkCoordinate(31.999), "the upper side of a chunk stays half-open");
        c.Eq(1, VanillaRenderReadiness.ChunkCoordinate(32.0), "an exact 32-block boundary enters the next chunk");
        c.Eq(1, VanillaRenderReadiness.ChunkCoordinate(63.999), "the second chunk keeps its upper interior");
        c.Eq(2, VanillaRenderReadiness.ChunkCoordinate(64.0), "an exact 64-block boundary enters chunk two");
        c.Eq(-1, VanillaRenderReadiness.ChunkCoordinate(-0.001), "coordinate conversion uses floor rather than truncation");

        const int largeOrigin = 1_000_000;
        c.Eq(largeOrigin, VanillaRenderReadiness.ChunkCoordinate(largeOrigin, 31.999f),
            "section-local addressing is stable at a large chunk origin");
        c.Eq(largeOrigin + 1, VanillaRenderReadiness.ChunkCoordinate(largeOrigin, 32f),
            "section-local addressing crosses an exact boundary at a large origin");
    }

    static void CandidateWindowAndRing(Check c)
    {
        var model = new VanillaRenderReadiness(4, 2);
        model.SetWindow(8, 12, 4, 4);
        DrainQueue(model);
        var first = new VanillaChunkCell(8, 0, 12);
        c.True(model.EnqueueCandidate(first), "an active cell enters the bounded candidate queue");
        c.Eq(VanillaReadinessState.Pending, model.State(first), "an event-fed candidate remains cache-owned while pending");
        c.False(model.EnqueueCandidate(first, engineEvent: true), "a duplicate candidate is coalesced");
        c.Eq(1L, model.CandidateEventsCoalesced, "candidate coalescing is counted");
        c.False(model.EnqueueCandidate(new VanillaChunkCell(7, 0, 12), engineEvent: true),
            "a candidate outside the active window fails toward cached coverage");
        c.Eq(1L, model.CandidateEventsDropped, "out-of-window candidates are counted as dropped");
        c.True(model.TryDequeueCandidate(out VanillaChunkCell dequeued), "the accepted candidate can be drained");
        c.Eq(first, dequeued, "candidate coordinates survive the fixed ring queue");

        int cursor = 0;
        c.Eq(3, model.SeedUnknownCells(ref cursor, 3), "initial discovery obeys its item budget");
        c.Eq(3, model.PendingCandidates, "budgeted discovery leaves exactly its admitted work queued");

        model.SetWindow(12, 12, 4, 4); // Same physical X slots, different world tags.

        // The move queues the columns it gained. What must never come back out is a cell
        // from the window that was left behind: those slots are now aliased to different
        // world coordinates, and publishing one would attribute ownership to the wrong place.
        int drained = 0;
        while (model.TryDequeueCandidate(out VanillaChunkCell swept))
        {
            drained++;
            c.True(swept.X >= 12 && swept.X < 16 && swept.Z >= 12 && swept.Z < 16,
                "ring-alias candidates from the old window are rejected as stale");
        }
        c.True(drained > 0, "the columns the window gained are queued for probing");

        var aliased = new VanillaChunkCell(12, 0, 12);
        c.True(model.EnqueueCandidate(aliased), "the aliased slot accepts its new world coordinate");
        c.True(model.TryDequeueCandidate(out dequeued), "the new ring generation drains normally");
        c.Eq(aliased, dequeued, "ring wrapping cannot publish the old coordinate as the new cell");
    }

    /// <summary>
    /// While the camera moves, the columns the window just gained are the ground the player
    /// is heading into, and they are the ones showing cached terrain over real terrain
    /// until they are probed. They must be queued when the window moves. A discovery cursor
    /// alone cannot do this: at flight speed the window moves again long before a sweep
    /// reaches the far edge, so the frontier would be the last thing ever probed.
    /// </summary>
    static void MovingWindowQueuesFrontier(Check c)
    {
        var model = new VanillaRenderReadiness(8, 2);
        model.SetWindow(0, 0, 4, 4);
        DrainQueue(model);

        // One step east: the window gains exactly the column strip at x = 4.
        model.SetWindow(1, 0, 4, 4);
        var gained = new List<VanillaChunkCell>();
        while (model.TryDequeueCandidate(out VanillaChunkCell cell)) gained.Add(cell);

        c.Eq(4 * 2, gained.Count, "every cell of the gained column strip is queued");
        c.True(gained.TrueForAll(cell => cell.X == 4),
            "only the newly covered column is queued, not the whole window again");
        c.True(gained.Exists(cell => cell.Y == 0) && gained.Exists(cell => cell.Y == 1),
            "the strip is queued through the full world height, not one surface layer");

        // Standing still queues nothing: an unchanged window is not new ground.
        c.False(model.SetWindow(1, 0, 4, 4), "an unchanged window reports no movement");
        c.Eq(0, model.PendingCandidates, "a stationary window queues no repeat work");
    }

    /// <summary>
    /// Ownership that is never revisited is a hole that never closes. Three cursor-based
    /// sweeps each failed to reach ground the camera had moved away from, and each failure
    /// was reported from play as terrain that simply stayed missing. Re-confirming the whole
    /// committed set bounds that by construction, so this asserts the set is complete: every
    /// committed cell, wherever it sits in the ring, and nothing that is not committed.
    /// </summary>
    static void CommittedOwnershipIsRevalidatedWholesale(Check c)
    {
        var model = new VanillaRenderReadiness(8, 2);
        model.SetWindow(0, 0, 8, 8);
        DrainQueue(model);

        var owned = new[]
        {
            new VanillaChunkCell(0, 0, 0),
            new VanillaChunkCell(7, 1, 7),
            new VanillaChunkCell(3, 0, 5),
        };
        int frame = 1;
        foreach (VanillaChunkCell cell in owned) { CommitReady(model, cell, frame); frame += 2; }
        DrainQueue(model);

        c.Eq(owned.Length, model.QueueAllReadyCells(frame),
            "every committed cell is queued for re-confirmation");

        var queued = new List<VanillaChunkCell>();
        while (model.TryDequeueCandidate(out VanillaChunkCell cell)) queued.Add(cell);
        foreach (VanillaChunkCell cell in owned)
            c.True(queued.Contains(cell), $"committed cell {cell.X},{cell.Y},{cell.Z} is revisited");
        c.Eq(owned.Length, queued.Count, "cells that own nothing are not re-probed");

        // A cell that has lost ownership drops out of the set, so the pass cannot grow
        // without bound as terrain streams.
        model.EnqueueCandidate(owned[0], frame);
        model.TryDequeueCandidate(out _);
        c.True(model.Observe(owned[0], rendered: false, frame, out VanillaReadinessPublication drop),
            "a committed cell that stops rendering proposes its loss");
        model.ResolvePublication(drop, accepted: true);
        DrainQueue(model);
        c.Eq(owned.Length - 1, model.QueueAllReadyCells(frame + 1),
            "a cell that lost ownership is no longer re-confirmed");
    }

    /// <summary>
    /// The per-section ready counts are what the whole-mesh skip trusts, and nothing
    /// re-derives them: a count that drifts high hides its section permanently, which is
    /// what a hole that survives standing still looks like. Cell states are re-probed every
    /// second and repair themselves; these counts cannot. So every operation that can touch
    /// them is run here and the counts are audited against the cell states afterwards.
    /// </summary>
    static void SectionCountsSurviveEveryWindowOperation(Check c)
    {
        var model = new VanillaRenderReadiness(8, 2);
        model.SetWindow(0, 0, 8, 8);
        DrainQueue(model);
        c.Eq(0, model.AuditReadyCounts(), "an empty model has consistent section counts");

        int frame = 1;
        foreach (var cell in new[]
        {
            new VanillaChunkCell(0, 0, 0), new VanillaChunkCell(1, 1, 1),
            new VanillaChunkCell(6, 0, 6), new VanillaChunkCell(7, 1, 7),
        })
        {
            CommitReady(model, cell, frame);
            frame += 2;
        }
        DrainQueue(model);
        c.Eq(0, model.AuditReadyCounts(), "committing ownership keeps the counts consistent");

        var lost = new VanillaChunkCell(1, 1, 1);
        model.EnqueueCandidate(lost, frame);
        model.TryDequeueCandidate(out _);
        model.Observe(lost, rendered: false, frame, out VanillaReadinessPublication drop);
        model.ResolvePublication(drop, accepted: true);
        c.Eq(0, model.AuditReadyCounts(), "losing ownership keeps the counts consistent");

        // Sliding the window drops columns; the counts must lose exactly their cells.
        model.SetWindow(2, 0, 8, 8);
        DrainQueue(model);
        c.Eq(0, model.AuditReadyCounts(), "sliding the window keeps the counts consistent");

        // Far enough that ring slots alias to different world coordinates, which is where a
        // stale count would hide.
        model.SetWindow(64, 64, 8, 8);
        DrainQueue(model);
        c.Eq(0, model.AuditReadyCounts(), "ring aliasing keeps the counts consistent");

        CommitReady(model, new VanillaChunkCell(64, 0, 64), frame + 40);
        DrainQueue(model);
        c.Eq(0, model.AuditReadyCounts(), "committing in an aliased slot keeps the counts consistent");

        model.SetWindow(0, 0, 8, 8);
        DrainQueue(model);
        c.Eq(0, model.AuditReadyCounts(), "returning to the original window keeps the counts consistent");
        c.Eq(VanillaSectionOwnership.CacheOnly, model.Classify(LodWorld.SectionKey(0, 32, 32)),
            "ownership committed in a window that has been left behind does not survive");

        model.Clear();
        c.Eq(0, model.AuditReadyCounts(), "clearing keeps the counts consistent");
    }

    static void WindowCalculation(Check c)
    {
        VanillaReadinessWindow centered = VanillaRenderReadiness.CalculateWindow(
            cameraX: 512, cameraZ: 512, approvedViewDistance: 256, mapSizeX: 2048, mapSizeZ: 2048);
        c.Eq(16, centered.CenterX, "camera block coordinates map to the expected window chunk");
        c.Eq(8, centered.VanillaRadius, "approved block distance rounds outward to vanilla chunks");
        c.Eq(10, centered.OuterRadius, "the active window includes the conservative guard band");
        c.Eq(21, centered.Width, "a centred window covers both radial sides and its centre");
        c.Eq(32, centered.RequiredCapacity, "ring capacity rounds up to a power of two");

        VanillaReadinessWindow corner = VanillaRenderReadiness.CalculateWindow(
            cameraX: 1, cameraZ: 1, approvedViewDistance: 256, mapSizeX: 320, mapSizeZ: 320);
        c.Eq(0, corner.MinX, "world-edge windows clamp rather than producing negative chunk coordinates");
        c.Eq(10, corner.Width, "world-edge windows clamp to the finite map width");
        c.Eq(16, corner.RequiredCapacity, "clamped dimensions still receive power-of-two storage");
    }

    static void StabilizationAndPublication(Check c)
    {
        var model = new VanillaRenderReadiness(4, 2);
        model.SetWindow(0, 0, 4, 4);
        DrainQueue(model);
        DrainQueue(model);
        var cell = new VanillaChunkCell(0, 0, 0);
        model.EnqueueCandidate(cell);
        model.TryDequeueCandidate(out _);

        c.False(model.Observe(cell, rendered: true, 10, out _),
            "the first true observation keeps cached coverage");
        c.Eq(VanillaReadinessState.ObservedRendered, model.State(cell),
            "the first true observation records stabilization state");
        c.False(model.Observe(cell, rendered: true, 10, out _),
            "a second observation in the same render frame cannot transfer ownership");
        c.True(model.Observe(cell, rendered: true, 11, out VanillaReadinessPublication ready),
            "a later render frame proposes vanilla ownership");
        c.True(ready.Ready, "the stabilized proposal sets the readiness bit");
        c.Eq(0, model.CommittedReadyCells, "CPU ownership cannot advance before GPU publication acceptance");

        c.False(model.ResolvePublication(ready, accepted: false), "a failed texture publication is rejected");
        c.Eq(0, model.CommittedReadyCells, "failed publication leaves cache ownership intact");
        c.True(model.Observe(cell, rendered: true, 12, out ready), "a rejected ready publication remains retryable");
        c.True(model.ResolvePublication(ready, accepted: true), "an accepted texture update commits ownership");
        c.Eq(VanillaReadinessState.VanillaReady, model.State(cell), "accepted publication commits the ready state");
        c.Eq(1, model.CommittedReadyCells, "accepted publication advances the CPU aggregate once");

        c.True(model.Observe(cell, rendered: false, 12, out VanillaReadinessPublication lost),
            "the first false observation proposes immediate cached restoration");
        c.False(lost.Ready, "loss publication clears rather than sets the GPU bit");
        c.Eq(1, model.CommittedReadyCells, "CPU clearing also waits for matching GPU publication");
        c.True(model.ResolvePublication(lost, accepted: true), "an accepted clear commits cached ownership");
        c.Eq(0, model.CommittedReadyCells, "the committed clear removes the ready aggregate");
        c.Eq(VanillaReadinessState.Pending, model.State(cell), "a lost cell must stabilize again before readiness");
    }

    static void AggregateClassification(Check c)
    {
        var model = new VanillaRenderReadiness(4, 2);
        model.SetWindow(0, 0, 4, 4);
        DrainQueue(model);
        DrainQueue(model);
        long l0 = LodWorld.SectionKey(0, 0, 0);
        long l1 = LodWorld.SectionKey(1, 0, 0);
        c.Eq(VanillaSectionOwnership.CacheOnly, model.Classify(l0), "a zero-count section keeps the unmasked cache path");

        CommitReady(model, new VanillaChunkCell(0, 0, 0), 1);
        c.Eq(1, model.ReadyCount(l0), "a ready cell increments its L0 ancestor");
        c.Eq(1, model.ReadyCount(l1), "the same transition increments its coarser ancestor");
        c.Eq(VanillaSectionOwnership.Mixed, model.Classify(l0), "a partial L0 section selects the mixed mask path");
        c.Eq(VanillaSectionOwnership.Mixed, model.Classify(l1), "a partial coarse section also selects the mask path");

        int frame = 2;
        for (int z = 0; z < 2; z++)
        for (int x = 0; x < 2; x++)
        for (int y = 0; y < 2; y++)
        {
            if (x == 0 && y == 0 && z == 0) continue;
            CommitReady(model, new VanillaChunkCell(x, y, z), frame++);
        }
        c.Eq(8, model.ReadyCount(l0), "all 2x2xY cells contribute to the aligned L0 total");
        c.Eq(VanillaSectionOwnership.VanillaOnly, model.Classify(l0),
            "a complete section can skip both cached draw submissions");
        c.Eq(VanillaSectionOwnership.Mixed, model.Classify(l1),
            "a complete child remains only partial coverage of its L1 parent");

        for (int level = 0; level <= LodWorld.MaxLevel; level++)
        {
            long ancestor = LodWorld.SectionKey(level, 0, 0);
            c.True(model.ReadyCount(ancestor) > 0, $"one point transition updates the fixed L{level} ancestor");
        }
    }

    /// <summary>
    /// Whole-section vanilla ownership needs every vertical chunk of a column, so this
    /// distribution is what decides whether the planned CPU whole-mesh skip is reachable
    /// against the real engine. The counters must separate a column nobody has probed
    /// from a column that is genuinely only partly ready.
    /// </summary>
    static void VerticalColumnReadiness(Check c)
    {
        var model = new VanillaRenderReadiness(4, 3);
        model.SetWindow(0, 0, 4, 4);
        DrainQueue(model);
        int[] readyByY = new int[3];

        // Entering the window queues every column, so all of them are tracked and pending
        // before anything is probed. Ownership, not tracking, is what the counts are for.
        model.GetColumnReadiness(readyByY, out int tracked, out int full, out int partial, out int deepest);
        c.Eq(16, tracked, "the columns the window covers are tracked once it is set");
        c.Eq(0, full, "an unprobed window reports no complete columns");
        c.Eq(0, partial, "an unprobed window reports no partially ready columns");
        c.Eq(0, deepest, "an unprobed window has no ready cell in any column");

        var fresh = new VanillaRenderReadiness(4, 3);
        fresh.GetColumnReadiness(new int[3], out int freshTracked, out _, out _, out _);
        c.Eq(0, freshTracked, "a model with no window tracks nothing at all");

        CommitReady(model, new VanillaChunkCell(1, 0, 1), 1);
        CommitReady(model, new VanillaChunkCell(1, 1, 1), 3);
        model.GetColumnReadiness(readyByY, out tracked, out full, out partial, out deepest);
        c.Eq(16, tracked, "each column is counted once regardless of its cell count");
        c.Eq(1, partial, "a column missing one vertical chunk counts as partial, not complete");
        c.Eq(0, full, "a column missing its top chunk cannot report complete ownership");
        c.Eq(2, deepest, "the deepest column reports how many vertical chunks reached ready");
        c.Eq(1, readyByY[0], "the histogram attributes a ready cell to its own Y band");
        c.Eq(1, readyByY[1], "the second Y band is counted separately");
        c.Eq(0, readyByY[2], "a Y band that never reports rendered stays visibly empty");

        CommitReady(model, new VanillaChunkCell(1, 2, 1), 5);
        model.GetColumnReadiness(readyByY, out tracked, out full, out partial, out deepest);
        c.Eq(1, full, "a column whose every vertical chunk is ready reports complete");
        c.Eq(0, partial, "completing the last chunk moves the column out of the partial count");
        c.Eq(3, deepest, "a complete column reports the full vertical extent");

        c.Throws<ArgumentException>(() => model.GetColumnReadiness(new int[2], out _, out _, out _, out _),
            "a histogram shorter than the world is refused rather than silently truncated");
    }

    /// <summary>
    /// A single radial handoff can only suppress cached terrain inside the nearest column
    /// that is not completely owned. These bounds decide whether one global radius is worth
    /// anything, so they must never read further than the truth: an untracked window edge,
    /// a partially ready column, and an unknown column all have to pull the radius in.
    /// </summary>
    static void NearestIncompleteColumn(Check c)
    {
        var model = new VanillaRenderReadiness(8, 2);
        model.SetWindow(0, 0, 8, 8);
        DrainQueue(model);
        double centreX = 4 * 32 + 16;
        double centreZ = 4 * 32 + 16;

        // Nothing is ready, so the camera's own column bounds the radius at zero.
        c.Eq(0d, model.NearestIncompleteColumnBlocks(centreX, centreZ, out double unready),
            "an unowned camera column allows no suppression at all");
        c.Eq(0d, unready, "the same column is also the nearest wholly unready one");

        for (int z = 0; z < 8; z++)
        for (int x = 0; x < 8; x++)
        for (int y = 0; y < 2; y++)
            CommitReady(model, new VanillaChunkCell(x, y, z), 1 + (x + z * 8) * 2 + y);

        // Every tracked column is complete, so only the window edge bounds the radius.
        // The window spans blocks [0, 256); its far edge at 112 blocks is nearer than its
        // near edge at 144, and the bound must take the nearest of the four.
        double edge = model.NearestIncompleteColumnBlocks(centreX, centreZ, out unready);
        c.Near(112d, edge, 0.001, "a fully owned window is bounded by its nearest edge");

        // One column losing a single vertical chunk pulls the bound back to that column.
        var lost = new VanillaChunkCell(6, 1, 4);
        model.EnqueueCandidate(lost, 500);
        model.TryDequeueCandidate(out _);
        c.True(model.Observe(lost, rendered: false, 500, out VanillaReadinessPublication drop),
            "a committed cell that stops rendering proposes its loss");
        model.ResolvePublication(drop, accepted: true);

        // Column x=6 begins 48 blocks from the camera and shares its z band, so the bound
        // is the horizontal gap to that column rather than to a chunk corner.
        double partial = model.NearestIncompleteColumnBlocks(centreX, centreZ, out unready);
        c.Near(48d, partial, 0.001, "a column missing one vertical chunk bounds the radius at its own edge");
        c.True(unready > partial, "a partly ready column is not counted as wholly unready");
    }

    /// <summary>
    /// The mask is the only thing the shader reads, so its addressing, its accounting, and
    /// above all its failure direction matter more than its speed. Every uncertain path has
    /// to leave a cache-owned texel: a stale owned texel hides terrain vanilla is not
    /// drawing, which is the hole this whole design exists to prevent.
    /// </summary>
    static void OwnershipMask(Check c)
    {
        var mask = new VanillaReadinessMask(4, 2);
        c.Eq(4, mask.Width, "the atlas is one texel per chunk across the ring");
        c.Eq(8, mask.Height, "Y slices stack down a single 2D texture");
        c.Eq(0L, mask.ReadyTexels, "a new mask owns nothing, so cached terrain covers everything");

        var cell = new VanillaChunkCell(1, 1, 2);
        c.True(mask.Set(cell, ready: true), "committing ownership changes the texel");
        c.True(mask.IsReady(cell), "the committed cell reads back as vanilla-owned");
        c.Eq(1L, mask.ReadyTexels, "owned texels are counted");
        c.False(mask.Set(cell, ready: true), "an unchanged texel is not reported as a change");

        c.Eq(VanillaReadinessMask.ReadyTexel, mask.Texels[
            VanillaReadinessMask.TexelIndex(1, 1, 2, 4, 2)], "the texel lands at its computed address");
        c.Eq(VanillaReadinessMask.TexelIndex(1, 1, 2, 4, 2),
            VanillaReadinessMask.TexelIndex(1 + 4, 1, 2 + 4, 4, 2),
            "ring wrapping maps a coordinate one full ring away onto the same texel");

        c.False(mask.Set(new VanillaChunkCell(0, 2, 0), ready: true),
            "a cell above the world cannot be marked owned");
        c.False(mask.Set(new VanillaChunkCell(0, -1, 0), ready: true),
            "a cell below the world cannot be marked owned");

        mask.MarkUploaded();
        c.False(mask.Dirty, "an accepted upload clears the dirty flag");
        c.Eq(1L, mask.Uploads, "uploads are counted for telemetry");
        mask.Set(cell, ready: false);
        c.True(mask.Dirty, "losing ownership dirties the buffer again");
        c.Eq(0L, mask.ReadyTexels, "the owned count follows the loss");

        mask.Set(new VanillaChunkCell(3, 0, 3), ready: true);
        mask.Set(new VanillaChunkCell(3, 1, 3), ready: true);
        mask.ClearColumn(3, 3);
        c.Eq(0L, mask.ReadyTexels,
            "a column leaving the window releases every vertical cell before its slot is reused");

        mask.Set(cell, ready: true);
        mask.Clear();
        c.Eq(0L, mask.ReadyTexels, "clearing returns every cell to the cache");
        c.True(mask.Dirty, "a cleared mask must reach the GPU before it is trusted");

        c.Throws<ArgumentOutOfRangeException>(() => new VanillaReadinessMask(3, 1),
            "a non-power-of-two ring cannot be addressed by masking and is refused");

        // The tracker owns the window, so a rebuild is what keeps a reused ring slot from
        // carrying another place's ownership into the texture.
        var model = new VanillaRenderReadiness(4, 2);
        model.SetWindow(0, 0, 4, 4);
        DrainQueue(model);
        DrainQueue(model);
        var owned = new VanillaChunkCell(1, 0, 1);
        var excluded = new VanillaChunkCell(1, 1, 1);
        CommitReady(model, owned, 1);
        CommitReady(model, excluded, 3);
        // The rebuild must reproduce what the incremental path produces, exclusions and all.
        // Marking every committed cell ready instead is what put air ownership back into the
        // atlas on every window change - which is every 32 blocks of travel.
        model.SetMaskExcluded(excluded, true);
        var rebuilt = new VanillaReadinessMask(4, 2);
        model.WriteMask(rebuilt);
        c.True(rebuilt.IsReady(owned), "a rebuild reproduces committed ownership");
        c.False(rebuilt.IsReady(excluded), "a rebuild honours the stored mask exclusion");
        c.Eq(1L, rebuilt.ReadyTexels, "a rebuild reproduces exactly the committed, non-excluded cells");

        model.SetMaskExcluded(excluded, false);
        model.WriteMask(rebuilt);
        c.Eq(2L, rebuilt.ReadyTexels, "clearing the exclusion returns the cell to the rebuild");
        model.SetMaskExcluded(excluded, true);

        model.SetWindow(8, 8, 4, 4);
        model.WriteMask(rebuilt);
        c.Eq(0L, rebuilt.ReadyTexels,
            "moving the window past the owned column leaves no ownership behind in the ring");
    }

    /// <summary>
    /// The fragment shader recomputes the atlas address from world coordinates in GLSL. A
    /// substring check proves the two expressions look alike; this evaluates the shader's
    /// arithmetic against the real one over a grid that crosses chunk boundaries, ring
    /// wraps and world extremes. A divergence here would not crash - it would silently
    /// read another chunk's ownership and hide ground that vanilla is not drawing.
    /// </summary>
    static void ShaderAddressAgreement(Check c)
    {
        const int capacity = 32;
        const int verticalChunks = 8;
        int mismatches = 0;
        int compared = 0;

        // Exactly what lodterrain.fsh does: an integer section origin in chunks plus the
        // floor of the section-local offset. The local offset is small and therefore exact
        // in float32, which is the whole point - a summed world coordinate is not. Passing
        // 512031.99 as one float rounds to 512032.0 and takes the next chunk's ownership.
        static int ShaderIndex(int originChunkX, int originChunkZ, float localX, float localY, float localZ)
        {
            int cellX = originChunkX + (int)MathF.Floor(localX / 32.0f);
            int cellY = (int)MathF.Floor(localY / 32.0f);
            int cellZ = originChunkZ + (int)MathF.Floor(localZ / 32.0f);
            int wrap = capacity - 1;
            return ((cellZ & wrap) + cellY * capacity) * capacity + (cellX & wrap);
        }

        // Section origins are multiples of the section footprint, which is itself a
        // multiple of the chunk size, so the origin in chunks is always exact.
        foreach (double originX in new[] { 0d, 1024d, 512_000d, 1_024_000d })
        foreach (double originZ in new[] { 0d, 64d, 512_064d })
        foreach (float localX in new[] { 0f, 31.999f, 32f, 63.999f })
        foreach (int y in new[] { 0, 1, 7 })
        {
            float localY = y * 32f + 1f;
            const float localZ = 1f;
            int originChunkX = (int)(originX / VanillaReadinessMask.ChunkBlocks);
            int originChunkZ = (int)(originZ / VanillaReadinessMask.ChunkBlocks);

            int expected = VanillaReadinessMask.TexelIndex(
                VanillaRenderReadiness.ChunkCoordinate(originChunkX, localX),
                y,
                VanillaRenderReadiness.ChunkCoordinate(originChunkZ, localZ),
                capacity, verticalChunks);
            int actual = ShaderIndex(originChunkX, originChunkZ, localX, localY, localZ);
            compared++;
            if (expected != actual) mismatches++;
        }

        c.Eq(0, mismatches, $"the shader address matches the mask address at all {compared} sampled points");
        c.True(compared >= 60, "the agreement sample crosses boundaries, wraps and large world coordinates");

        // Half-open boundaries: the last block of a chunk and the first of the next must
        // land in different cells, or a surface exactly on a boundary flips ownership.
        const int farOrigin = 512_000 / 32;
        c.True(ShaderIndex(farOrigin, 0, 31.999f, 1f, 1f) != ShaderIndex(farOrigin, 0, 32f, 1f, 1f),
            "an exact 32-block boundary crosses into the next ownership cell");
        c.Eq(ShaderIndex(farOrigin, 0, 0f, 1f, 1f), ShaderIndex(farOrigin, 0, 31.999f, 1f, 1f),
            "a whole chunk of ground shares one ownership cell even at a large world origin");
    }

    static void DeferredObservationQueue(Check c)
    {
        var model = new VanillaRenderReadiness(4, 1);
        model.SetWindow(0, 0, 4, 4);
        DrainQueue(model);
        var cell = new VanillaChunkCell(1, 0, 1);
        model.EnqueueCandidate(cell, renderFrame: 19);
        c.Eq(19L, model.OldestCandidateFrame(), "candidate age telemetry retains the oldest queued frame");
        model.TryDequeueCandidate(out _);
        c.Eq(-1L, model.OldestCandidateFrame(), "draining the queue clears candidate age telemetry");
        model.Observe(cell, rendered: true, 20, out _);
        c.Eq(20L, model.OldestObservedFrame(), "stabilization age starts at the first true observation");
        c.Eq(1, model.PendingObservations, "a first true observation enters the fixed deferred queue");
        c.Eq(0, model.PromoteObserved(20, 4), "an observation cannot re-probe in its first render frame");
        c.False(model.TryDequeueCandidate(out _), "same-frame stabilization cannot spin through the probe budget");
        c.Eq(1, model.PromoteObserved(21, 4), "a complete render boundary promotes the observation");
        c.True(model.TryDequeueCandidate(out VanillaChunkCell promoted), "the promoted observation becomes probe work");
        c.Eq(cell, promoted, "deferred stabilization preserves the exact cell identity");
        c.True(model.Observe(promoted, rendered: true, 21, out VanillaReadinessPublication publication),
            "the promoted second true observation proposes readiness");
        c.True(model.ResolvePublication(publication, accepted: true),
            "the deferred production path commits through the publication handshake");
    }

    static void BoundaryRevalidation(Check c)
    {
        var model = new VanillaRenderReadiness(16, 1);
        model.SetWindow(0, 0, 9, 9);
        DrainQueue(model);
        var interior = new VanillaChunkCell(4, 0, 4);
        var boundary = new VanillaChunkCell(6, 0, 4);
        CommitReady(model, interior, 1);
        CommitReady(model, boundary, 3);

        int cursor = 0;
        c.Eq(1, model.QueueReadyShell(4, 4, innerRadius: 2, outerRadius: 2,
            ref cursor, maxCells: 16), "boundary-first revalidation queues the ready frontier cell");
        c.True(model.TryDequeueCandidate(out VanillaChunkCell queued),
            "the frontier revalidation candidate can be probed");
        c.Eq(boundary, queued, "the shell scan does not spend its queue slot on an interior ready cell");
        c.False(model.TryDequeueCandidate(out _), "the interior ready cell was not queued by a radius-two shell");
        c.True(model.TrackedArrayBytes > model.ActiveCells,
            "readiness telemetry reports the fixed state and queue arrays, not only readiness bytes");

        // A ready-only interior sweep can lose ownership but never gain it. A route on
        // 2026-08-18 measured a full 15-second interval spending 432,744 probes on
        // already-ready cells and none on 1,801 pending ones, so maintenance must revisit
        // a cell whose chunk was not yet rendered when its dirty event was probed.
        var missed = new VanillaChunkCell(1, 0, 1);
        model.EnqueueCandidate(missed, 5, engineEvent: true);
        model.TryDequeueCandidate(out _);
        model.Observe(missed, rendered: false, 5, out _);
        c.Eq(VanillaReadinessState.Pending, model.State(missed),
            "a chunk that is not rendered yet leaves its cell cache-owned and pending");
        while (model.TryDequeueCandidate(out _)) { }

        int maintenance = 0;
        bool requeued = false;
        for (int pass = 0; pass < model.ActiveCells && !requeued; pass++)
        {
            model.QueueMaintenanceCells(ref maintenance, 1, 7);
            while (model.TryDequeueCandidate(out VanillaChunkCell swept))
                requeued |= swept == missed;
        }
        c.True(requeued, "interior maintenance revisits a pending cell rather than only ready ones");

        long eventsBefore = model.CandidateEventsAccepted;
        long sweepsBefore = model.ScheduledCandidatesAccepted;
        model.EnqueueCandidate(new VanillaChunkCell(2, 0, 2), 8, engineEvent: true);
        model.EnqueueCandidate(new VanillaChunkCell(3, 0, 3), 8);
        c.Eq(eventsBefore + 1, model.CandidateEventsAccepted,
            "engine-announced candidates are counted apart from the tracker's own sweeps");
        c.Eq(sweepsBefore + 1, model.ScheduledCandidatesAccepted,
            "scheduled sweep candidates have their own counter");
    }

    static void WindowInvalidationAndTeardown(Check c)
    {
        var model = new VanillaRenderReadiness(4, 1);
        model.SetWindow(0, 0, 4, 4);
        DrainQueue(model);
        var cell = new VanillaChunkCell(0, 0, 0);
        CommitReady(model, cell, 1);
        long section = LodWorld.SectionKey(0, 0, 0);
        c.Eq(1, model.ReadyCount(section), "precondition: the old window owns one ready cell");

        model.SetWindow(1, 0, 4, 4);
        c.Eq(VanillaReadinessState.Unknown, model.State(cell), "a cell leaving the active window becomes cache-owned");
        c.Eq(0, model.ReadyCount(section), "window movement removes stale CPU aggregate ownership");
        c.Eq(0, model.CommittedReadyCells, "window invalidation updates the global committed count");

        var current = new VanillaChunkCell(1, 0, 0);
        CommitReady(model, current, 3);
        model.Clear();
        c.Eq(VanillaReadinessState.Unknown, model.State(current), "world teardown rejects old cell state");
        c.Eq(0, model.ReadyCount(section), "world teardown clears ancestor aggregates");
        c.Eq(0, model.PendingCandidates, "world teardown clears pending candidates");

        model.SetWindow(1, 0, 4, 4);
        model.EnqueueCandidate(current);
        model.TryDequeueCandidate(out _);
        model.Observe(current, rendered: true, 5, out _);
        model.Observe(current, rendered: true, 6, out VanillaReadinessPublication oldWorldPublication);
        model.Clear();
        model.SetWindow(1, 0, 4, 4);
        model.EnqueueCandidate(current);
        model.TryDequeueCandidate(out _);
        model.Observe(current, rendered: true, 7, out _);
        model.Observe(current, rendered: true, 8, out VanillaReadinessPublication newWorldPublication);
        c.False(model.ResolvePublication(oldWorldPublication, accepted: true),
            "a late publication from the old world cannot commit into a reseeded coordinate");
        c.True(model.ResolvePublication(newWorldPublication, accepted: true),
            "the current world's token still commits after rejecting the stale result");
    }

    static void SteadyStateAllocation(Check c)
    {
        var model = new VanillaRenderReadiness(4, 2);
        model.SetWindow(0, 0, 4, 4);
        DrainQueue(model);
        DrainQueue(model);
        var cell = new VanillaChunkCell(0, 0, 0);
        CommitReady(model, cell, 1);
        long section = LodWorld.SectionKey(0, 0, 0);

        // Warm JIT and dictionary lookup paths before measuring the quiet, converged path.
        _ = model.State(cell);
        _ = model.Classify(section);
        _ = model.TryDequeueCandidate(out _);
        int boundaryCursor = 0;
        int interiorCursor = 0;
        model.QueueReadyShell(0, 0, 0, 0, ref boundaryCursor, 1);
        model.TryDequeueCandidate(out VanillaChunkCell warmCell);
        model.Observe(warmCell, rendered: true, 10, out _);
        model.Watch(cell, 1000);
        model.PromoteWatched(20, 1000, 10_000, 64, promote: true);

        void Pass()
        {
            _ = model.State(cell);
            _ = model.Classify(section);
            model.QueueReadyShell(0, 0, 0, 0, ref boundaryCursor, 1);
            model.QueueMaintenanceCells(ref interiorCursor, 1);
            model.Watch(cell, 1000);
            model.PromoteWatched(20, 1000, 10_000, 64, promote: true);
            model.PromoteObserved(20, 1);
            while (model.TryDequeueCandidate(out VanillaChunkCell queued))
                model.Observe(queued, rendered: true, 20, out _);
        }

        // The measured loop calls two methods the warm-up above does not, and this check failed 3
        // of 7 runs in Session 108 with no source change. Every path gets its first run here.
        for (int i = 0; i < 10_000; i++) Pass();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) Pass();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        c.Eq(0L, allocated,
            "converged lookup, revalidation scheduling, fresh-chunk rechecks, probing, and "
            + "classification allocate nothing");
    }

    /// <summary>
    /// Empties the candidate queue. Moving the window queues the columns it gained, so a
    /// test that only wants the window as setup drains that work before measuring its own.
    /// </summary>
    static void DrainQueue(VanillaRenderReadiness model)
    {
        while (model.TryDequeueCandidate(out _)) { }
        model.ResetTelemetry();
    }

    static void CommitReady(VanillaRenderReadiness model, VanillaChunkCell cell, int frame)
    {
        model.EnqueueCandidate(cell);
        model.TryDequeueCandidate(out _);
        model.Observe(cell, rendered: true, frame, out _);
        if (!model.Observe(cell, rendered: true, frame + 1, out VanillaReadinessPublication publication))
            throw new InvalidOperationException("Test setup failed to produce a readiness publication.");
        if (!model.ResolvePublication(publication, accepted: true))
            throw new InvalidOperationException("Test setup failed to commit readiness.");
    }

    /// <summary>
    /// The drawn-without-geometry diagnostic reads two internal fields on the game's own
    /// ClientChunk. Reflection fails silently by design - an unbound query measures nothing
    /// rather than guessing - so the only thing that notices a game update renaming them is
    /// a check that asks the installed assembly directly.
    ///
    /// This asserts against the real game DLL, not against a fixture, which is the point.
    /// </summary>
    static void ChunkGeometryBinding(Check c)
    {
        Type? clientChunk = Type.GetType(
            "Vintagestory.Client.NoObf.ClientChunk, VintagestoryLib", throwOnError: false);
        c.True(clientChunk != null, "the installed game still has Vintagestory.Client.NoObf.ClientChunk");
        if (clientChunk == null) return;

        foreach (string name in VanillaChunkGeometry.FieldNames)
        {
            FieldInfo? field = clientChunk.GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            c.True(field != null, $"ClientChunk still declares {name}");
            c.True(field?.FieldType == typeof(ModelDataPoolLocation[]),
                $"{name} is still a ModelDataPoolLocation array");
        }

        // The binding is what the renderer actually calls; a compiled getter that threw
        // during static construction would leave this false with everything above passing.
        c.True(VanillaChunkGeometry.Available,
            "the renderer's chunk geometry query bound against the installed game");

        // The fresh-chunk recheck asks whether a chunk's mesh is still on its way, which is the
        // only thing that tells a chunk waiting for upload from one buried in rock. An unbound
        // field would quietly send every fresh chunk back to the slow sweep - the behaviour the
        // recheck exists to replace - so the installed game is asked directly.
        foreach (string name in VanillaChunkGeometry.UploadStateFieldNames)
        {
            FieldInfo? field = clientChunk.GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            c.True(field != null, $"ClientChunk still declares {name}");
            c.True(field?.FieldType == typeof(bool), $"{name} is still a bool");
        }
        c.True(VanillaChunkGeometry.UploadStateAvailable,
            "the fresh-chunk recheck can read whether a chunk's mesh is still on its way");

        // The culler's verdict is the only signal that means "drawing this now". It is
        // public API and needs no reflection, but a game update could still move it, and
        // losing it silently would put ownership back on a counter that only goes up.
        FieldInfo? cullVisible = clientChunk.GetField("CullVisible",
            BindingFlags.Instance | BindingFlags.Public);
        c.True(cullVisible != null && cullVisible.FieldType.Name == "Bools",
            "ClientChunk still exposes the culler's per-chunk visibility as a public Bools");
        FieldInfo? bufIndex = clientChunk.GetField("bufIndex",
            BindingFlags.Static | BindingFlags.Public);
        c.True(bufIndex != null && bufIndex.FieldType == typeof(int),
            "ClientChunk still exposes the public buffer index the culler writes through");

        // A chunk type the query does not understand must answer "unavailable", never a
        // confident false: the whole diagnostic depends on not inventing discrepancies.
        c.False(VanillaChunkGeometry.TryHoldsGeometry(null, out bool holds),
            "a missing chunk is unmeasurable rather than empty");
        c.False(holds, "an unmeasurable chunk never reports geometry");
    }

    /// <summary>
    /// The atlas is a wrapped ring, so a column that leaves the window hands its texels to
    /// a different column at the same address. If the mask does not forget the old one, the
    /// shader reads the departed column's ownership for the arriving one and discards cached
    /// terrain in cells nothing owns - a band of missing world at the trailing edge of a
    /// moving window, stable while standing still, invisible to every CPU-side check because
    /// the tracker is correct and only its GPU mirror is stale.
    ///
    /// That shipped from 0.3.0 to 0.3.12. `VanillaReadinessMask.ClearColumn` existed the
    /// whole time, documented as required, and nothing ever called it.
    /// </summary>
    static void MaskForgetsEvictedColumns(Check c)
    {
        const int capacity = 8;
        const int vertical = 4;
        var model = new VanillaRenderReadiness(capacity, vertical);
        var mask = new VanillaReadinessMask(capacity, vertical);
        model.ColumnEvicted = (x, z) => mask.ClearColumn(x, z);

        model.SetWindow(0, 0, 4, 4);
        var cell = new VanillaChunkCell(1, 2, 1);
        CommitReady(model, cell, frame: 10);
        mask.Set(cell, true);
        c.True(mask.IsReady(cell), "the mask holds the committed column before the window moves");

        // Slide far enough that the old column is outside the new window, and far enough
        // that a different world column wraps onto the very same ring slot.
        model.SetWindow(capacity, capacity, 4, 4);
        c.False(mask.IsReady(cell), "the mask forgot the column that left the window");

        var arriving = new VanillaChunkCell(cell.X + capacity, cell.Y, cell.Z + capacity);
        c.Eq(VanillaReadinessMask.TexelIndex(cell.X, cell.Y, cell.Z, capacity, vertical),
            VanillaReadinessMask.TexelIndex(arriving.X, arriving.Y, arriving.Z, capacity, vertical),
            "the arriving column really does reuse the departed column's texel");
        c.False(mask.IsReady(arriving),
            "the arriving column does not inherit the departed column's ownership");
        c.Eq(0L, mask.ReadyTexels, "no ownership survives the slide");
    }

    /// <summary>
    /// Air owns its cell and must never own its texel, and the two halves of that rule have
    /// to hold together. Refusing air ownership outright collapsed 0.3.3 - a column counts as
    /// owned only when every one of its chunks does and every column has sky - while letting
    /// air reach the atlas shears the top off the cached horizon, because cached terrain
    /// overshoots into air chunks that vanilla draws nothing in.
    ///
    /// The exclusion therefore lives beside the state rather than being applied by whoever
    /// happens to be writing the texel, and this asserts both halves at once: zero texel,
    /// full aggregates.
    /// </summary>
    static void MaskExcludedCellsOwnGroundWithoutATexel(Check c)
    {
        var model = new VanillaRenderReadiness(4, 2);
        model.SetWindow(0, 0, 2, 2);
        DrainQueue(model);

        long section = LodWorld.SectionKey(0, 0, 0);
        int frame = 1;
        for (int z = 0; z < 2; z++)
        for (int x = 0; x < 2; x++)
        for (int y = 0; y < 2; y++)
        {
            CommitReady(model, new VanillaChunkCell(x, y, z), frame);
            frame += 2;
        }

        var air = new VanillaChunkCell(1, 1, 1);
        c.True(model.SetMaskExcluded(air, true), "flagging a cell excluded reports the change");
        c.False(model.SetMaskExcluded(air, true), "an unchanged exclusion is not reported as a change");
        c.True(model.IsMaskExcluded(air), "the exclusion reads back from the tracker");
        c.False(model.IsMaskExcluded(new VanillaChunkCell(0, 0, 0)),
            "flagging one cell does not exclude its neighbours");

        var mask = new VanillaReadinessMask(4, 2);
        model.WriteMask(mask);
        c.False(mask.IsReady(air), "an excluded cell produces no texel from a rebuild");
        c.Eq(7L, mask.ReadyTexels, "only the excluded cell is withheld from the atlas");

        c.Eq(8, model.CommittedReadyCells, "an excluded cell still counts as committed");
        c.Eq(8, model.ReadyCount(section), "an excluded cell still counts toward its section");
        c.Eq(VanillaSectionOwnership.VanillaOnly, model.Classify(section),
            "an excluded cell does not stop its section from being wholly owned");
        model.GetColumnReadiness(new int[2], out _, out int fullColumns, out _, out _);
        c.Eq(4, fullColumns, "an excluded cell still completes its column");
        c.Eq(0, model.AuditReadyCounts(), "exclusion does not disturb the audited section counts");

        // The bit is cell state, so it goes when the cell does. A slot handed to different
        // world coordinates must not answer for them with the old column's exclusion.
        model.SetWindow(4, 4, 2, 2);
        DrainQueue(model);
        c.False(model.IsMaskExcluded(air), "a column leaving the window drops its exclusions");
        var arriving = new VanillaChunkCell(air.X + 4, air.Y, air.Z + 4);
        CommitReady(model, arriving, frame);
        c.False(model.IsMaskExcluded(arriving),
            "a column arriving in a reused slot does not inherit the departed exclusion");
        model.WriteMask(mask);
        c.True(mask.IsReady(arriving), "the arriving column reaches the atlas on its own terms");
    }

    /// <summary>
    /// Loaded, meshed, unhidden and cull-visible is still not drawn. The engine range-culls
    /// every terrain pool location per frame against the view distance, and none of the
    /// signals ownership is built on follow: the drawn counter never resets, the mesh stays
    /// in the pool, and the culler freezes its verdict outright while the camera holds still
    /// in one chunk. Ground the player travelled away from therefore stayed committed
    /// forever, and the mask discarded cached terrain there against nothing - a band at the
    /// seam, on the trailing side only, that never healed.
    ///
    /// The threshold has to clear the whole chunk rather than merely reach it, and that is
    /// the part worth pinning. The engine measures range from the mesh bounding sphere's
    /// centre, which `TesselatedChunk` builds as the geometry extents midpoint
    /// (`positionX + (xMax + xMin) / 2f`) - so it sits wherever the blocks in that chunk
    /// happen to be, anywhere across the 32-block span. Comparing the column's nearest face
    /// against the plain view distance would leave a residual stale ring up to 32*sqrt(2)
    /// blocks wide, which is a thinner copy of the same band.
    ///
    /// So the property asserted here is the no-hole direction, not the no-overlap one: for
    /// every cell whose sphere centre could be range-culled under any admissible midpoint,
    /// the clause must deny. Overlap is asserted only to be bounded, because overlap is the
    /// accepted cost.
    /// </summary>
    static void OwnershipStopsAtTheEnginesDrawRange(Check c)
    {
        // Camera at the centre of chunk 0, so a column's distance is a clean multiple of 32.
        // At a 256-block view distance the threshold is 256 - 46 = 210 blocks.
        const double cameraX = 16, cameraZ = 16;
        const float viewDistance = 256;

        c.False(VanillaRenderReadiness.BeyondVanillaDrawRange(0, 0, cameraX, cameraZ, viewDistance),
            "the camera's own column is never beyond the draw range");
        c.False(VanillaRenderReadiness.BeyondVanillaDrawRange(7, 0, cameraX, cameraZ, viewDistance),
            "the last column that cannot hide a culled sphere centre is still drawn");
        c.True(VanillaRenderReadiness.BeyondVanillaDrawRange(8, 0, cameraX, cameraZ, viewDistance),
            "a column whose geometry could sit past the engine's bound is denied");
        c.False(VanillaRenderReadiness.BeyondVanillaDrawRange(-7, 0, cameraX, cameraZ, viewDistance),
            "the denial is symmetric: the trailing side keeps the same last drawn column");
        c.True(VanillaRenderReadiness.BeyondVanillaDrawRange(-8, 0, cameraX, cameraZ, viewDistance),
            "the trailing side is denied at the same distance as the leading side");
        c.True(VanillaRenderReadiness.BeyondVanillaDrawRange(6, 6, cameraX, cameraZ, viewDistance),
            "the bound is radial, so a diagonal column is denied while its axial peer is not");
        c.False(VanillaRenderReadiness.BeyondVanillaDrawRange(6, 0, cameraX, cameraZ, viewDistance),
            "that same axial offset is inside the threshold");

        // The camera's own column must survive every view distance, including degenerate
        // ones: the mask's near-field floor is gated on the camera's cell being owned, so a
        // clamp failure here would suppress nothing at all rather than fail safe.
        foreach (float distance in new[] { 0f, 8f, 46f, 64f })
        {
            c.False(VanillaRenderReadiness.BeyondVanillaDrawRange(0, 0, cameraX, cameraZ, distance),
                $"the camera's own column survives a {distance}-block view distance");
        }

        // A window is built at the view distance plus two guard chunks, so the annulus this
        // rule releases covers the guard band - which is where the band was reported.
        VanillaReadinessWindow window = VanillaRenderReadiness.CalculateWindow(
            cameraX, cameraZ, viewDistance, mapSizeX: 32768, mapSizeZ: 32768);
        c.True(VanillaRenderReadiness.BeyondVanillaDrawRange(
                window.CenterX + window.OuterRadius, window.CenterZ, cameraX, cameraZ, viewDistance),
            "the outer edge of the tracked window is beyond what the engine draws");
        c.False(VanillaRenderReadiness.BeyondVanillaDrawRange(
                window.CenterX + window.VanillaRadius - 3, window.CenterZ, cameraX, cameraZ, viewDistance),
            "the interior of the vanilla radius is not touched by the rule");

        // The property that matters. The engine's test is the sphere centre's horizontal
        // distance squared against ViewDistanceSq = viewDistance^2 + 400
        // (FrustumCulling.UpdateViewDistance), and every terrain LOD level's bound is at
        // most that. The centre can be any point in the chunk column, so the cell is at risk
        // of being culled as soon as the column's FARTHEST point reaches that bound - and
        // every such cell has to be denied, or it is a hole.
        int denied = 0;
        int atRisk = 0;
        int holes = 0;
        int overlapTooDeep = 0;
        double worstOverlapBlocks = 0;

        foreach (float distance in new[] { 64f, 128f, 256f, 512f })
        foreach (double camera in new[] { 0d, 16d, 31.9d, 1_000_016d })
        for (int offsetZ = -24; offsetZ <= 24; offsetZ++)
        for (int offsetX = -24; offsetX <= 24; offsetX++)
        {
            int chunkX = offsetX + (int)Math.Floor(camera / 32);
            int chunkZ = offsetZ + (int)Math.Floor(camera / 32);
            bool deniedHere = VanillaRenderReadiness.BeyondVanillaDrawRange(
                chunkX, chunkZ, camera, camera, distance);
            if (deniedHere) denied++;

            // The worst admissible sphere centre: a corner of the column's horizontal span.
            double farX = Math.Max(Math.Abs(chunkX * 32.0 - camera), Math.Abs(chunkX * 32.0 + 32 - camera));
            double farZ = Math.Max(Math.Abs(chunkZ * 32.0 - camera), Math.Abs(chunkZ * 32.0 + 32 - camera));
            double engineBoundSq = distance * (double)distance + 400;
            if (farX * farX + farZ * farZ >= engineBoundSq)
            {
                atRisk++;
                if (!deniedHere) holes++;
            }

            // Overlap is allowed, but only just past the slack the sphere centre needs.
            double face = VanillaRenderReadiness.ColumnDistanceBlocksFrom(chunkX, chunkZ, camera, camera);
            if (!deniedHere) continue;
            double insideBy = distance - face;
            if (insideBy > worstOverlapBlocks) worstOverlapBlocks = insideBy;
            if (insideBy > 46.0001) overlapTooDeep++;
        }

        c.True(atRisk > 1000, "the sweep actually reaches cells the engine's range test can cull");
        c.True(denied > 1000, "the sweep actually exercises the denial");
        c.Eq(0, holes,
            "every cell whose geometry could sit beyond the engine's range bound is denied, "
            + "whatever the chunk's own flags say");
        c.Eq(0, overlapTooDeep,
            "the denial never reaches more than the in-chunk sphere-centre slack inside the view distance");
        c.True(worstOverlapBlocks > 0,
            "the accepted overlap is real: cells the engine may still draw are demoted at the seam");
    }

    /// <summary>
    /// Regression check for the vanilla-entry vertical-face Z-fighting flicker (0.5.4-dev.1):
    /// a chunk whose draw sphere leaves vanilla range and later re-enters it (or a column whose
    /// near edge crosses into the widest draw bound) must be queued at the front of the probe
    /// queue on the block crossing instead of waiting for QueueMaintenanceCells, and second-look
    /// confirmations must also jump ahead of background sweeps.
    /// </summary>
    static void RangeEntryQueuesCellsAtFrontWithoutWeakeningGain(Check c)
    {
        var model = new VanillaRenderReadiness(16, 4);
        model.SetWindow(0, 0, 16, 16);
        DrainQueue(model);

        var cell = new VanillaChunkCell(8, 2, 0); // x in [256..288), z in [0..32)
        CommitReady(model, cell, frame: 10);
        // Sphere sits at x=260, z=16. At vd=256 (ViewDistanceSq = 65936, r ~= 256.78):
        // from player x=3 (dx=257, dz=16 -> dSq=66305 >= 65936) it is out of range;
        // from player x=5 (dx=255, dz=16 -> dSq=65281 < 65936) it is in range.
        model.SetDrawSphere(cell, 260f, 16f, VanillaDrawRangeState.EverywhereLod);

        var outOfRange = new VanillaDrawRangeState(3, 0, 256 * 256 + 400, lod0BiasSq: 0f, lod2BiasSq: 0.45);
        var backInRange = new VanillaDrawRangeState(5, 0, 256 * 256 + 400, lod0BiasSq: 0f, lod2BiasSq: 0.45);

        // Loss sweep collects it and demotes it to Pending, keeping its recorded sphere.
        var losses = new List<VanillaChunkCell>();
        c.Eq(1, model.CollectRangeLosses(outOfRange, losses), "stepping back collects the range loss");
        c.True(model.Observe(cell, rendered: false, 20, out VanillaReadinessPublication drop),
            "loss proposes cache ownership");
        c.True(model.ResolvePublication(drop, accepted: true), "loss commits");
        c.Eq(VanillaReadinessState.Pending, model.State(cell), "cell is Pending after range loss");
        c.True(model.TryGetDrawSphere(cell, out _, out _, out _), "sphere stays recorded for range re-entry");
        c.Eq(0, model.CellsWithDrawSphere(), "non-ready cells are excluded from committed-sphere telemetry");
        c.Eq(0, model.CollectRangeLosses(outOfRange, losses), "non-ready cell is never re-collected as a loss");

        // While still out of range, moving further away does not queue it.
        var furtherOut = new VanillaDrawRangeState(1, 0, 256 * 256 + 400, lod0BiasSq: 0f, lod2BiasSq: 0.45);
        c.Eq(0, model.QueueRangeGains(outOfRange, furtherOut, 0f, 21),
            "moving further away queues no range-entry probe for the out-of-range sphere");

        // Put background sweep work in the queue first, then step back into range.
        var background = new VanillaChunkCell(1, 0, 1);
        model.EnqueueCandidate(background, 22);
        int queued = model.QueueRangeGains(outOfRange, backInRange, 0f, 22);
        c.True(queued >= 1, "stepping back into range queues the re-entering cell");
        c.True(model.TryDequeueCandidate(out VanillaChunkCell first), "re-entering cell dequeues immediately");
        c.Eq(cell, first, "ahead of background sweep work");
        c.Eq(VanillaReadinessState.Pending, model.State(cell),
            "QueueRangeGains never grants ownership directly; two observations are still required");

        // First observation defers it; on the next frame PromoteObserved also puts it ahead of background work.
        DrainQueue(model);
        c.False(model.Observe(cell, rendered: true, 22, out _), "first observation defers");
        model.EnqueueCandidate(background, 23);
        c.Eq(1, model.PromoteObserved(23, 8), "second-look confirmation promotes on the next frame");
        c.True(model.TryDequeueCandidate(out VanillaChunkCell secondLook), "promoted cell dequeues");
        c.Eq(cell, secondLook, "second-look confirmation also jumps ahead of background sweep work");
        c.True(model.Observe(secondLook, rendered: true, 23, out VanillaReadinessPublication ready),
            "second observation commits ownership");
        c.True(model.ResolvePublication(ready, accepted: true), "handshake completes");

        // A column with no stored spheres crossing ColumnCertainlyNotDrawn also queues at the front.
        DrainQueue(model);
        var farColRange0 = new VanillaDrawRangeState(0, 0, 64 * 64 + 400, lod0BiasSq: 0f, lod2BiasSq: 0.45);
        var farColRange1 = new VanillaDrawRangeState(30, 0, 64 * 64 + 400, lod0BiasSq: 0f, lod2BiasSq: 0.45);
        // Column x=3 (blocks 96..128) is certainly not drawn from x=0 (nearest=96 > 67.1),
        // and enters widest bound from x=30 (nearest=66 <= 67.1).
        c.True(farColRange0.ColumnCertainlyNotDrawn(3, 0, 0f), "precondition: column starts outside widest bound");
        c.False(farColRange1.ColumnCertainlyNotDrawn(3, 0, 0f), "precondition: column crosses into widest bound");
        int entered = model.QueueRangeGains(farColRange0, farColRange1, 0f, 30);
        c.True(entered >= 4, "all vertical cells of the newly entering column are queued");
        bool sawEnteredCol = false;
        while (model.TryDequeueCandidate(out VanillaChunkCell q))
        {
            if (q.X == 3 && q.Z == 0) sawEnteredCol = true;
        }
        c.True(sawEnteredCol, "the newly entering column's cells were actually queued");

        // Zero allocations in steady state.
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            model.QueueRangeGains(outOfRange, furtherOut, 0f, 40 + i);
            DrainQueue(model);
        }
        c.Eq(0L, GC.GetAllocatedBytesForCurrentThread() - before,
            "QueueRangeGains allocates nothing");

        // Wiring check: LodTerrainRenderer calls QueueRangeGains, keeps spheres on range denial,
        // and pairs PolygonOffsetFill with restoration in finally on seam-tier opaque batches.
        string renderer = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        c.True(renderer.Contains("readiness.QueueRangeGains(", StringComparison.Ordinal),
            "renderer schedules range-entry probes on player block crossings");
        c.True(renderer.Contains("lastGainSweptDrawRange = drawRange;", StringComparison.Ordinal),
            "range-entry tracking is decoupled from RunLateRangeCheck's lastSweptDrawRange");
        c.True(renderer.Contains("GL.PolygonOffset(1.0f, 2.0f);", StringComparison.Ordinal)
            && renderer.Contains("GL.PolygonOffset(0f, 0f);", StringComparison.Ordinal),
            "seam-tier opaque batches apply and restore PolygonOffsetFill to stop coplanar vertical-face Z-fighting");
    }

    /// <summary>
    /// 0.5.4-dev.13: incremental readiness mask resync visits every cell in the active window
    /// across bounded slices so stale GPU mask bits on non-ready cells are still cleared, while
    /// the chunk-air lookup runs strictly on VanillaReady cells.
    /// </summary>
    static void IncrementalResyncSkipsChunkLookupsOnUnreadyCells(Check c)
    {
        var model = new VanillaRenderReadiness(4, 2);
        model.SetWindow(0, 0, 4, 4); // 4 * 4 * 2 = 32 cells
        var mask = new VanillaReadinessMask(4, 2);

        var readySolid = new VanillaChunkCell(1, 0, 1);
        var readyAir = new VanillaChunkCell(2, 1, 2);
        var staleUnready = new VanillaChunkCell(3, 0, 3);

        CommitReady(model, readySolid, frame: 10);
        CommitReady(model, readyAir, frame: 11);

        // Seed deliberate drift: readySolid missing from mask, readyAir & staleUnready stuck true.
        mask.Set(readySolid, false);
        mask.Set(readyAir, true);
        mask.Set(staleUnready, true);

        int airLookups = 0;
        bool IsChunkAir(VanillaChunkCell cell)
        {
            airLookups++;
            return cell == readyAir;
        }

        int cursor = 0;
        int slices = 0;
        int totalChanges = 0;
        bool done = false;
        while (!done)
        {
            done = LodTerrainRenderer.StepResyncReadinessMask(
                model, mask, IsChunkAir, ref cursor,
                maxCells: 5, maxTicks: long.MaxValue, out int sliceChanges);
            slices++;
            totalChanges += sliceChanges;
            c.True(slices <= 10, "resync converges in bounded slices");
        }

        c.Eq(7, slices, "32 cells at 5 cells/slice takes ceil(32/5) = 7 slices");
        c.Eq(32, cursor, "cursor reaches exact total cell count on completion");
        c.Eq(2, airLookups, "chunk-air lookup runs ONLY on the 2 VanillaReady cells, never on the 30 unready cells");
        c.Eq(3, totalChanges, "resync repairs all 3 drifted mask bits (1 ready set + 1 air clear + 1 stale unready clear)");
        c.True(mask.IsReady(readySolid), "solid ready cell is marked ready in GPU mask");
        c.False(mask.IsReady(readyAir), "air ready cell is cleared in GPU mask");
        c.False(mask.IsReady(staleUnready), "stale unready cell is cleared in GPU mask without a chunk lookup");
        c.Eq(0, model.HighestSuppressingY(1, 1), "solid ready cell remains suppressing");
        c.Eq(-1, model.HighestSuppressingY(2, 2), "air ready cell is excluded from suppression");

        // Time-budget guard: maxTicks = 0 stops immediately once a ready cell triggers the clock check.
        int timedCursor = 0;
        bool timedDone = LodTerrainRenderer.StepResyncReadinessMask(
            model, mask, IsChunkAir, ref timedCursor,
            maxCells: 32, maxTicks: 0, out _);
        c.False(timedDone, "zero tick budget stops early instead of running the whole window");
        c.True(timedCursor > 0 && timedCursor < 32, "time-budgeted slice advances partway through the window");

        // 1-second revalidation cadence must keep firing even while a sliced resync is still in
        // progress, without resetting the active resync cursor back to 0.
        long lastRevalidate = 1000;
        bool resyncActive = false;
        int resyncCursor = 0;
        c.True(LodTerrainRenderer.StepReadinessRevalidateTick(
                nowMs: 2000, ref lastRevalidate, intervalMs: 1000,
                maskAvailable: true, ref resyncActive, ref resyncCursor),
            "first 1s tick triggers revalidation");
        c.True(resyncActive && resyncCursor == 0, "and arms a new resync from cursor 0");
        resyncCursor = 17;
        c.True(LodTerrainRenderer.StepReadinessRevalidateTick(
                nowMs: 3000, ref lastRevalidate, intervalMs: 1000,
                maskAvailable: true, ref resyncActive, ref resyncCursor),
            "next 1s tick still triggers revalidation while resync is still running");
        c.Eq(17, resyncCursor, "without resetting the in-progress resync cursor");
        c.True(resyncActive, "and keeps the resync running");

        // Flight continuity: moving the window across slices (with WriteMask rebuilding from
        // tracker state) must not starve air-exclusion repair on a retained cell.
        var flightModel = new VanillaRenderReadiness(8, 2);
        flightModel.SetWindow(0, 0, 6, 6); // 72 cells
        var flightMask = new VanillaReadinessMask(8, 2);
        var retained = new VanillaChunkCell(4, 0, 4);
        CommitReady(flightModel, retained, frame: 50);
        flightModel.SetMaskExcluded(retained, false);
        flightModel.WriteMask(flightMask);
        c.True(flightMask.IsReady(retained), "precondition: retained cell suppresses cached ground");

        // The retained cell becomes air while the player flies forward one chunk every slice.
        int flightCursor = 0;
        bool flightDone = false;
        int flightSlices = 0;
        for (int step = 0; step < 20 && !flightDone; step++)
        {
            if (step < 3)
            {
                flightModel.SetWindow(step + 1, step + 1, 6, 6, 60 + step);
                flightModel.WriteMask(flightMask);
            }
            flightDone = LodTerrainRenderer.StepResyncReadinessMask(
                flightModel, flightMask, cell => cell == retained,
                ref flightCursor, maxCells: 12, maxTicks: long.MaxValue, out _);
            flightSlices++;
        }
        c.True(flightDone, "resync finishes across window moves instead of starving during flight");
        c.False(flightMask.IsReady(retained), "retained cell that became air is cleared from GPU mask");
        c.Eq(-1, flightModel.HighestSuppressingY(4, 4), "and its air exclusion is updated in the tracker");

        // Map-edge window resize without tracker reallocation (69x69 -> 68x69 -> 69x69 inside
        // capacity 128): ring-slot indexing keeps the retained cell at a fixed cursor slot so
        // shrinking and regrowing ActiveWidth mid-sweep never skips it.
        var edgeModel = new VanillaRenderReadiness(128, 2);
        edgeModel.SetWindow(0, 0, 69, 69);
        var edgeMask = new VanillaReadinessMask(128, 2);
        var edgeRetained = new VanillaChunkCell(67, 0, 40);
        CommitReady(edgeModel, edgeRetained, frame: 80);
        edgeModel.SetMaskExcluded(edgeRetained, false);
        edgeModel.WriteMask(edgeMask);
        c.True(edgeMask.IsReady(edgeRetained), "precondition: map-edge retained cell suppresses cached ground");

        int edgeCursor = 0;
        bool edgeDone = false;
        int edgeSlices = 0;
        while (!edgeDone && edgeSlices < 64)
        {
            if (edgeSlices == 11)
            {
                edgeModel.SetWindow(0, 0, 68, 69, 90);
                edgeModel.WriteMask(edgeMask);
            }
            else if (edgeSlices == 12)
            {
                edgeModel.SetWindow(0, 0, 69, 69, 91);
                edgeModel.WriteMask(edgeMask);
            }
            edgeDone = LodTerrainRenderer.StepResyncReadinessMask(
                edgeModel, edgeMask, cell => cell == edgeRetained,
                ref edgeCursor, maxCells: 512, maxTicks: long.MaxValue, out _);
            edgeSlices++;
        }
        c.True(edgeDone, "ring-slot resync finishes across map-edge 69x69 -> 68x69 -> 69x69 resizes");
        c.False(edgeMask.IsReady(edgeRetained), "map-edge retained cell that became air is cleared from GPU mask");
        c.Eq(-1, edgeModel.HighestSuppressingY(67, 40), "and its air exclusion is updated in the tracker");
    }
}
