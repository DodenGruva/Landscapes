namespace VintageHorizons.Checks;

public static class RadialDemandChecks
{
    public static void Run(Check c)
    {
        ExactRowsExcludeStructuralAncestors(c);
        ZeroResidentCacheStartsBoundedWork(c);
        EqualWaveServicesEveryDirection(c);
        RefinementAndOuterCoverageShareTheNextWave(c);
        ClosestFoundationReachesFinestStoredLevel(c);
        FoundationAndOutwardWindowsStayBoundedTogether(c);
        SameWaveCardinalSidePriorityPreservesSectorFairness(c);
        ContinuousPendingStallTriggersBoundedLookAhead(c);
        SameLaneLookAheadAllLanesPendingAndRetryPriority(c);
        SharedIdleCapacityTransferRespectsLiveBounds(c);
        PublishedEmptySectionIsTerminalAndAdvancesWave(c);
        PublishedEmptyInvalidatesOnInputOrTextureMode(c);
        PublishedEmptyRecordedBeforeSeamRepairReopens(c);
    }

    static void PublishedEmptySectionIsTerminalAndAdvancesWave(Check c)
    {
        const double camera = 6432; // inside L0 (100, 100)
        var chain = ChainAbove(LodWorld.SectionKey(0, 100, 100));
        long emptyL4 = chain.First(k => LodWorld.KeyLevel(k) == 4);
        long l3 = chain.First(k => LodWorld.KeyLevel(k) == 3);
        var ready = new HashSet<long>(chain.Where(k => LodWorld.KeyLevel(k) > 4));
        var pending = new HashSet<long>();
        var requested = new List<long>();
        var dirty = new LodRenderDirtySet();
        var published = new Dictionary<long, (long InputRevision, long TextureModeRevision)>();
        const long textureMode = 1;
        bool Terminal(long k) => LodTerrainRenderer.IsPublishedEmptyCurrent(
            published, k, dirty.InputRevision(k), textureMode);
        var planner = new LodRadialDemandPlanner(sectorCount: 8, outstandingLimit: 8, requestsPerFrame: 8);
        void Pump() => planner.Pump(chain, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 2048,
            ready.Contains, pending.Contains, Terminal,
            k => { pending.Add(k); requested.Add(k); return true; });

        dirty.Add(emptyL4);
        Pump();
        c.SeqEq(new[] { emptyL4 }, requested.ToArray(), "the L4 gate is the first unresolved wave");
        int emptyWave = planner.CurrentWave;

        // The worker took the obligation and the build committed with nothing to draw.
        dirty.Remove(emptyL4);
        c.True(LodTerrainRenderer.NotePublishedEmpty(published, emptyL4,
                hasOpaque: false, hasWater: false, opaqueWithheld: false, dirty, textureMode),
            "a clean empty commit is recorded");
        pending.Clear();
        Pump();
        c.Eq(1, requested.Count(k => k == emptyL4), "a published-empty section is not re-requested");
        c.True(requested.Contains(l3), "the next wave starts at once behind the empty section");
        c.True(planner.CurrentWave > emptyWave, "the planner's minimum wave advances past the empty section");
        c.Eq(LodRadialDemandPlanner.WaveFor(l3, camera, camera), planner.CurrentWave,
            "and lands on the next unresolved wave");
    }

    static void PublishedEmptyInvalidatesOnInputOrTextureMode(Check c)
    {
        long key = LodWorld.SectionKey(4, 3, 3);
        var dirty = new LodRenderDirtySet();
        var published = new Dictionary<long, (long InputRevision, long TextureModeRevision)>();

        dirty.Add(key);
        c.False(LodTerrainRenderer.NotePublishedEmpty(published, key, false, false, false, dirty, 1),
            "an empty commit whose obligation is queued again is not settled");
        dirty.Remove(key);
        c.True(LodTerrainRenderer.NotePublishedEmpty(published, key, false, false, false, dirty, 1),
            "a settled empty commit is recorded");
        c.True(LodTerrainRenderer.IsPublishedEmptyCurrent(published, key, dirty.InputRevision(key), 1),
            "it matches its own input and texture mode");
        c.False(LodTerrainRenderer.IsPublishedEmptyCurrent(published, key, dirty.InputRevision(key), 2),
            "a texture-mode change invalidates it");

        // A content edit or seam repair (RecordPublishedSeamGuesses uses Add) re-opens the section.
        dirty.Add(key);
        c.False(LodTerrainRenderer.IsPublishedEmptyCurrent(published, key, dirty.InputRevision(key), 1),
            "an input revision change invalidates it so the section can re-mesh");

        // The rebuild produced geometry: the record is forgotten.
        dirty.Remove(key);
        c.False(LodTerrainRenderer.NotePublishedEmpty(published, key, hasOpaque: true, false, false, dirty, 1),
            "a non-empty publication is not recorded");
        c.False(published.ContainsKey(key), "and removes the earlier empty record");
        LodTerrainRenderer.NotePublishedEmpty(published, key, false, false, false, dirty, 1);
        LodTerrainRenderer.NotePublishedEmpty(published, key, false, false, opaqueWithheld: true, dirty, 1);
        c.False(published.ContainsKey(key), "a withheld publication is never empty");
    }

    static void PublishedEmptyRecordedBeforeSeamRepairReopens(Check c)
    {
        long key = LodWorld.SectionKey(4, 5, 5);
        var dirty = new LodRenderDirtySet();
        var published = new Dictionary<long, (long InputRevision, long TextureModeRevision)>();

        // PublishLegacy order: record the empty publication, then RecordPublishedSeamGuesses
        // queues a repair (Add), which must re-open the section for an empty-to-nonempty rebuild.
        c.True(LodTerrainRenderer.NotePublishedEmpty(published, key, false, false, false, dirty, 1),
            "the empty commit is recorded before seam guesses");
        long recorded = dirty.InputRevision(key);
        dirty.Add(key);
        c.True(dirty.InputRevision(key) != recorded, "a seam repair advances the input revision");
        c.False(LodTerrainRenderer.IsPublishedEmptyCurrent(published, key, dirty.InputRevision(key), 1),
            "so the repair invalidates the empty record and the section rebuilds");

        // The rebuild after the repair is empty again: re-recorded against the new revision.
        dirty.Remove(key);
        c.True(LodTerrainRenderer.NotePublishedEmpty(published, key, false, false, false, dirty, 1),
            "an empty rebuild after the repair is recorded again");
        c.True(LodTerrainRenderer.IsPublishedEmptyCurrent(published, key, dirty.InputRevision(key), 1),
            "and is terminal at its new input revision");

        // Settings toggle (RemeshAll): a previously empty section (e.g. vine-only coarse section
        // before toggling plant detail) is included in RemeshAll's dirty pass, which bumps its
        // input revision so it is no longer terminal and rebuilds into drawable geometry.
        LodTerrainRenderer.NotePublishedEmpty(published, key, false, false, false, dirty, 1);
        c.True(LodTerrainRenderer.IsPublishedEmptyCurrent(published, key, dirty.InputRevision(key), 1),
            "vine-only empty section starts terminal before settings toggle");
        foreach (long emptyKey in published.Keys.ToArray())
            dirty.Add(emptyKey);
        c.False(LodTerrainRenderer.IsPublishedEmptyCurrent(published, key, dirty.InputRevision(key), 1),
            "RemeshAll over publishedEmpty.Keys invalidates the empty stamp via InputRevision");
        dirty.Remove(key);
        c.False(LodTerrainRenderer.NotePublishedEmpty(published, key, hasOpaque: true, hasWater: false, opaqueWithheld: false, dirty, 1),
            "a non-empty rebuild after toggling settings clears publishedEmpty");
        c.False(published.ContainsKey(key), "publishedEmpty entry is removed once geometry exists");

        // Eviction (RemoveMeshesLegacy) and reset drop the record; a missing key is never terminal.
        LodTerrainRenderer.NotePublishedEmpty(published, key, false, false, false, dirty, 1);
        published.Remove(key);
        c.False(LodTerrainRenderer.IsPublishedEmptyCurrent(published, key, dirty.InputRevision(key), 1),
            "an evicted section is not terminal");
        LodTerrainRenderer.NotePublishedEmpty(published, key, false, false, false, dirty, 1);
        published.Clear();
        c.False(LodTerrainRenderer.IsPublishedEmptyCurrent(published, key, dirty.InputRevision(key), 1),
            "a reset section is not terminal");
    }

    static List<long> ChainAbove(long finest)
    {
        var chain = new List<long>();
        for (long key = finest; ; key = LodWorld.ParentKey(key))
        {
            chain.Add(key);
            if (LodWorld.KeyLevel(key) == LodWorld.MaxLevel) break;
        }
        return chain;
    }

    static void ExactRowsExcludeStructuralAncestors(Check c)
    {
        var world = new LodWorld();
        long stored = LodWorld.SectionKey(0, 12, 14);
        world.InstallStoredKey(0, 12, 14, applyToParent: false);

        c.Eq(7, world.HasDataSet.Count,
            "one L0 row still synthesises its complete quadtree path");
        c.Eq(1, world.AvailableDataSet.Count,
            "the demand source set contains only the exact loadable row");
        c.True(world.AvailableDataSet.Contains(stored),
            "the exact stored row is available to the planner");
        c.False(world.AvailableDataSet.Contains(LodWorld.ParentKey(stored)),
            "a structural ancestor is not mistaken for a storage row");
    }

    static void ZeroResidentCacheStartsBoundedWork(Check c)
    {
        const double camera = 6432;
        var world = RingOfL0Rows();
        var planner = new LodRadialDemandPlanner(
            sectorCount: 8, outstandingLimit: 4, requestsPerFrame: 8);
        var pending = new HashSet<long>();

        planner.Pump(world.AvailableDataSet, world.AvailableDataRevision,
            LodWorld.DetailPolicyRevision, camera, camera, 0, 2048,
            _ => false, pending.Contains, _ => false,
            key => pending.Add(key));

        c.Eq(0, world.Sections.Count, "the persisted fixture begins with zero resident sections");
        c.Eq(0, world.RenderDirty.Count, "and no mutation accidentally bootstraps it");
        c.Eq(4, pending.Count, "the planner immediately starts a bounded admission window");
        c.Eq(4, planner.PendingCount, "the outstanding ceiling is owned explicitly");
        c.True(pending.All(world.AvailableDataSet.Contains),
            "bootstrap requests exact rows rather than synthetic ancestors");
    }

    static void EqualWaveServicesEveryDirection(Check c)
    {
        const double camera = 6432;
        var world = RingOfL0Rows();
        var planner = new LodRadialDemandPlanner(
            sectorCount: 8, outstandingLimit: 8, requestsPerFrame: 8);
        var requested = new List<long>();
        var pending = new HashSet<long>();

        planner.Pump(world.AvailableDataSet, world.AvailableDataRevision,
            LodWorld.DetailPolicyRevision, camera, camera, 0, 2048,
            _ => false, pending.Contains, _ => false,
            key => { pending.Add(key); requested.Add(key); return true; });

        int[] sectors = requested
            .Select(key => LodRadialDemandPlanner.SectorFor(key, camera, camera, 8))
            .Distinct().Order().ToArray();
        c.Eq(8, requested.Count, "one admission round gives every radial lane work");
        c.SeqEq(Enumerable.Range(0, 8).ToArray(), sectors,
            "camera direction cannot leave a rear or side lane idle");
    }

    static void RefinementAndOuterCoverageShareTheNextWave(Check c)
    {
        const double camera = 7680;
        long nearCoarse = LodWorld.SectionKey(6, 1, 1);
        long nearRefined = LodWorld.SectionKey(5, 3, 3);
        long outerCoarse = LodWorld.SectionKey(6, 2, 1);

        c.Eq(0, LodRadialDemandPlanner.WaveFor(nearCoarse, camera, camera),
            "nearby L6 coverage is the first wave");
        c.Eq(1, LodRadialDemandPlanner.WaveFor(nearRefined, camera, camera),
            "one nearby refinement is the next wave");
        c.Eq(1, LodRadialDemandPlanner.WaveFor(outerCoarse, camera, camera),
            "the next radial band's coarse coverage shares that wave");

        var available = new[] { outerCoarse, nearRefined, nearCoarse };
        var ready = new HashSet<long>();
        var pending = new HashSet<long>();
        var planner = new LodRadialDemandPlanner(
            sectorCount: 8, outstandingLimit: 8, requestsPerFrame: 8);

        planner.Pump(available, 1, LodWorld.DetailPolicyRevision,
            camera, camera, 0, 32768, ready.Contains, pending.Contains, _ => false,
            key => pending.Add(key));
        c.SeqEq(new[] { nearCoarse }, pending.ToArray(),
            "a later wave does not overtake unresolved nearby coarse coverage");

        pending.Clear();
        ready.Add(nearCoarse);
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision,
            camera, camera, 0, 32768, ready.Contains, pending.Contains, _ => false,
            key => pending.Add(key));
        c.True(pending.SetEquals(new[] { nearRefined, outerCoarse }),
            "near sharpening and farther coarse arrival pipeline together");
    }

    static void ClosestFoundationReachesFinestStoredLevel(Check c)
    {
        const double camera = 6432;
        long finest = LodWorld.SectionKey(0, 100, 100);
        var chain = new List<long>();
        for (long key = finest; ; key = LodWorld.ParentKey(key))
        {
            chain.Add(key);
            if (LodWorld.KeyLevel(key) == LodWorld.MaxLevel) break;
        }

        var ready = new HashSet<long>();
        var pending = new HashSet<long>();
        var requested = new List<long>();
        var planner = new LodRadialDemandPlanner(
            sectorCount: 8, outstandingLimit: 16, requestsPerFrame: 4);

        for (int wave = 0; wave <= LodWorld.MaxLevel; wave++)
        {
            planner.Pump(chain, 1, LodWorld.DetailPolicyRevision,
                camera, camera, 0, 512, ready.Contains, pending.Contains, _ => false,
                key => { pending.Add(key); requested.Add(key); return true; });
            foreach (long key in pending) ready.Add(key);
            pending.Clear();
        }

        c.True(requested.Contains(finest),
            "the under-player foundation continues through the exact stored L0 row");
        c.Eq(LodWorld.MaxLevel + 1, ready.Count,
            "every required gate from coarse coverage to finest terrain becomes ready");
        c.Eq(finest, requested[^1],
            "the foundation finishes at fine terrain rather than stopping at a suppressed coarse mesh");
    }

    static void FoundationAndOutwardWindowsStayBoundedTogether(Check c)
    {
        c.Eq(LodRadialDemandPlanner.DefaultOutstandingLimit,
            LodTerrainRenderer.FoundationDemandOutstanding
                + LodTerrainRenderer.OutwardDemandOutstanding,
            "the inner and outward planners share the established 32-row admission ceiling");
        c.Eq(LodRadialDemandPlanner.DefaultRequestsPerFrame,
            LodTerrainRenderer.FoundationDemandRequestsPerFrame
                + LodTerrainRenderer.OutwardDemandRequestsPerFrame,
            "the two waves share rather than double the per-frame request allowance");
        c.True(LodTerrainRenderer.FoundationDemandOutstanding
                > LodTerrainRenderer.OutwardDemandOutstanding,
            "the closest L0 foundation owns the dominant admission share");
        c.True(LodTerrainRenderer.FoundationDemandRequestsPerFrame
                > LodTerrainRenderer.OutwardDemandRequestsPerFrame,
            "the closest L0 foundation owns the dominant per-frame request share");
        c.True(LodTerrainRenderer.OutwardDemandOutstanding
                >= LodRadialDemandPlanner.DefaultSectorCount,
            "outward progress retains at least one outstanding slot per radial lane");
        c.True(LodTerrainRenderer.OutwardDemandRequestsPerFrame > 0,
            "near-first acceleration never stops the outward wave");
    }

    static void SameWaveCardinalSidePriorityPreservesSectorFairness(Check c)
    {
        const double camera = 6432; // inside L0 (100, 100)
        // Dense +X sector ((103,100), (105,100), (106,100)) competing with opposite -X ((97,100)).
        long nearNonNb = LodWorld.SectionKey(0, 103, 100);
        long anchor = LodWorld.SectionKey(0, 105, 100);
        long farCardinal = LodWorld.SectionKey(0, 106, 100);
        long opp = LodWorld.SectionKey(0, 97, 100);
        var available = new[] { nearNonNb, anchor, farCardinal, opp };
        var pending = new HashSet<long>();
        var requested = new List<long>();
        var planner = new LodRadialDemandPlanner(sectorCount: 8, outstandingLimit: 8, requestsPerFrame: 2);

        // Pump 1 with 2-start budget: must give one start to +X and one start to -X (sector fairness).
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 2048,
            _ => false, pending.Contains, _ => false,
            k => { pending.Add(k); requested.Add(k); return true; });
        c.Eq(2, requested.Count, "first pump uses both starts");
        c.True(requested.Contains(nearNonNb) && requested.Contains(opp),
            "dense sector does not starve opposite sparse sector under a 2-start budget");

        // Explicit same-wave cardinal preference over a nearer same-sector non-neighbour:
        // admit anchor (105,100), then offer both nearer non-neighbour (104,101) and farther
        // cardinal neighbour (106,100) in +X; (106,100) must be chosen first.
        long nonNbCloser = LodWorld.SectionKey(0, 104, 101);
        var prefAvail = new[] { anchor, nonNbCloser, farCardinal };
        var prefPending = new HashSet<long>();
        var prefRequested = new List<long>();
        var prefPlanner = new LodRadialDemandPlanner(sectorCount: 8, outstandingLimit: 8, requestsPerFrame: 1);
        prefPlanner.Pump(new[] { anchor }, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 2048,
            _ => false, prefPending.Contains, _ => false,
            k => { prefPending.Add(k); prefRequested.Add(k); return true; });
        c.Eq(anchor, prefRequested[0], "anchor admitted first");
        prefPlanner.Pump(prefAvail, 2, LodWorld.DetailPolicyRevision, camera, camera, 0, 2048,
            _ => false, prefPending.Contains, _ => false,
            k => { prefPending.Add(k); prefRequested.Add(k); return true; });
        c.Eq(farCardinal, prefRequested[1],
            "same-wave cardinal neighbour of an admitted key beats a nearer non-neighbour in the same sector");

        // Verify out-of-range keys are never pulled by side priority.
        long outOfRange = LodWorld.SectionKey(0, 200, 100);
        prefPlanner.Pump(new[] { anchor, outOfRange }, 3, LodWorld.DetailPolicyRevision, camera, camera, 0, 512,
            _ => false, prefPending.Contains, _ => false,
            k => { prefPending.Add(k); prefRequested.Add(k); return true; });
        c.False(prefRequested.Contains(outOfRange), "side priority never pulls out-of-range keys");
    }

    static void ContinuousPendingStallTriggersBoundedLookAhead(Check c)
    {
        const double camera = 7680;
        long w0 = LodWorld.SectionKey(6, 1, 1);           // wave 0 (sector A)
        long w1SameLane = LodWorld.SectionKey(5, 3, 3);   // wave 1 (same lane as w0)
        long w1OtherLane = LodWorld.SectionKey(6, 2, 1);  // wave 1 (different lane)
        long w2OtherLane = LodWorld.SectionKey(5, 5, 3);  // wave 2 (different lane)
        var available = new[] { w0, w1SameLane, w1OtherLane, w2OtherLane };
        var ready = new HashSet<long>();
        var pending = new HashSet<long>();
        var planner = new LodRadialDemandPlanner(sectorCount: 8, outstandingLimit: 8, requestsPerFrame: 8);

        // Rejected request at wave 0 must NOT start the stall timer.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            ready.Contains, pending.Contains, _ => false, _ => false, nowMs: 0);
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            ready.Contains, pending.Contains, _ => false, _ => false, nowMs: 500);
        c.Eq(0, pending.Count, "rejected wave-0 requests do not trigger look-ahead");

        // Now admit w0 cleanly at t=1000: Pump 1 must NOT look ahead immediately.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            ready.Contains, pending.Contains, _ => false, k => pending.Add(k), nowMs: 1000);
        c.SeqEq(new[] { w0 }, pending.ToArray(), "fresh wave-0 admission does not look ahead");

        // First fully-pending observation at t=1050 starts the stall timer; at t=1199 (149ms) still no look-ahead.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            ready.Contains, pending.Contains, _ => false, k => pending.Add(k), nowMs: 1050,
            collectStallDiagnostics: true);
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            ready.Contains, pending.Contains, _ => false, k => pending.Add(k), nowMs: 1199,
            collectStallDiagnostics: true);
        c.SeqEq(new[] { w0 }, pending.ToArray(), "no look-ahead at 149 ms continuous stall");

        // At t=1200 (150ms): exact-wave W+1 starts in both other lanes and the stalled lane; W+2 never starts.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            ready.Contains, pending.Contains, _ => false, k => pending.Add(k), nowMs: 1200,
            collectStallDiagnostics: true);
        c.True(pending.Contains(w1OtherLane), "at 150 ms stall, another lane at W+1 starts via look-ahead");
        c.True(pending.Contains(w1SameLane), "at 150 ms stall, same lane at W+1 also starts via exact-wave look-ahead");
        c.False(pending.Contains(w2OtherLane), "look-ahead never jumps to W+2");
        c.True(planner.LookAheadWaitFrames >= 2, "stall delay frames are counted before look-ahead opens");
        c.Eq(2L, planner.LookAheadAdmitted, "look-ahead admission counter records both W+1 admissions");
        c.Eq(1L, planner.LookAheadSameLaneAdmitted, "same-lane admission counter records the stalled-lane W+1 admission");

        // Next pump at t=1250: all W+1 candidates are now pending; W+2 stays blocked and no-next increments.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            ready.Contains, pending.Contains, _ => false, k => pending.Add(k), nowMs: 1250,
            collectStallDiagnostics: true);
        c.False(pending.Contains(w2OtherLane), "W+2 stays blocked even when every W+1 item is pending");
        c.Eq(1L, planner.LookAheadNoNextWave, "no-next counter increments when no W+1 candidates remain");

        // With diagnostics off, stalled frames leave counters unchanged.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            ready.Contains, pending.Contains, _ => false, k => pending.Add(k), nowMs: 1300,
            collectStallDiagnostics: false);
        c.Eq(1L, planner.LookAheadNoNextWave,
            "look-ahead counters stay idle when stall diagnostics are disabled");

        // Reserve 2 slots for W retries: with outstandingLimit=3 and 1 pending at W, look-ahead budget is 0.
        var tightPending = new HashSet<long>();
        var tightPlanner = new LodRadialDemandPlanner(sectorCount: 8, outstandingLimit: 3, requestsPerFrame: 8);
        tightPlanner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            _ => false, tightPending.Contains, _ => false, k => tightPending.Add(k), nowMs: 0,
            collectStallDiagnostics: true);
        tightPlanner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            _ => false, tightPending.Contains, _ => false, k => tightPending.Add(k), nowMs: 10,
            collectStallDiagnostics: true);
        tightPlanner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            _ => false, tightPending.Contains, _ => false, k => tightPending.Add(k), nowMs: 500,
            collectStallDiagnostics: true);
        c.SeqEq(new[] { w0 }, tightPending.ToArray(),
            "look-ahead keeps two slots reserved for W retries");
        c.Eq(1L, tightPlanner.LookAheadBudgetBlocked,
            "budget-blocked counter records reserved-slot look-ahead block");
        tightPlanner.Pump(available, 1, LodWorld.DetailPolicyRevision, camera, camera, 0, 32768,
            _ => false, tightPending.Contains, _ => false, k => tightPending.Add(k), nowMs: 550,
            outstandingLimitOverride: 1, collectStallDiagnostics: true);
        c.Eq(1L, tightPlanner.LookAheadBudgetBlocked,
            "ordinary capacity exhaustion does not inflate the look-ahead reserved-slot counter");
    }

    static void SameLaneLookAheadAllLanesPendingAndRetryPriority(Check c)
    {
        // Single-sector layout where the ONLY lane is stalled at W=0 while W+1 and W+2 wait behind it:
        // - w0=(6,1,1) at dist 0 (wave 0)
        // - w1First=(5,4,3) at dist 7 (wave 1)
        // - w1CloserNonAdj=(5,3,4) at dist 22 (wave 1, not adjacent to w1First)
        // - w1FartherAdj=(5,4,4) at dist 23.1 (wave 1, cardinal neighbour of w1First)
        // - w2=(4,7,7) (wave 2)
        const double camX = 8185;
        const double camZ = 8170;
        long w0 = LodWorld.SectionKey(6, 1, 1);
        long w1First = LodWorld.SectionKey(5, 4, 3);
        long w1CloserNonAdj = LodWorld.SectionKey(5, 3, 4);
        long w1FartherAdj = LodWorld.SectionKey(5, 4, 4);
        long w2 = LodWorld.SectionKey(4, 7, 7);
        c.Eq(0, LodRadialDemandPlanner.WaveFor(w0, camX, camZ), "all-lanes-pending: w0 is wave 0");
        c.Eq(1, LodRadialDemandPlanner.WaveFor(w1First, camX, camZ), "all-lanes-pending: w1First is wave 1");
        c.Eq(1, LodRadialDemandPlanner.WaveFor(w1CloserNonAdj, camX, camZ), "all-lanes-pending: w1CloserNonAdj is wave 1");
        c.Eq(1, LodRadialDemandPlanner.WaveFor(w1FartherAdj, camX, camZ), "all-lanes-pending: w1FartherAdj is wave 1");
        c.Eq(2, LodRadialDemandPlanner.WaveFor(w2, camX, camZ), "all-lanes-pending: w2 is wave 2");

        var available = new[] { w0, w1First, w1CloserNonAdj, w1FartherAdj, w2 };
        var pending = new HashSet<long>();
        var started = new List<long>();
        var planner = new LodRadialDemandPlanner(sectorCount: 1, outstandingLimit: 5, requestsPerFrame: 1);

        // Admit w0 at t=0, start continuous stall at t=10.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camX, camZ, 0, 32768,
            _ => false, pending.Contains, _ => false, k => { started.Add(k); return pending.Add(k); },
            nowMs: 0, collectStallDiagnostics: true);
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camX, camZ, 0, 32768,
            _ => false, pending.Contains, _ => false, k => { started.Add(k); return pending.Add(k); },
            nowMs: 10, collectStallDiagnostics: true);
        c.SeqEq(new[] { w0 }, started.ToArray(), "all-lanes-pending: w0 admits first");

        // At t=160 (150ms): 5 - 1 - 2 reserved = 2 look-ahead slots; requestsPerFrame=1 admits w1First.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camX, camZ, 0, 32768,
            _ => false, pending.Contains, _ => false, k => { started.Add(k); return pending.Add(k); },
            nowMs: 160, collectStallDiagnostics: true);
        c.SeqEq(new[] { w0, w1First }, started.ToArray(), "all-lanes-pending: nearest W+1 admits behind stalled W");
        c.Eq(1L, planner.LookAheadSameLaneAdmitted, "all-lanes-pending: same-lane admission counted");

        // At t=170: w1FartherAdj (dist 23.1) beats w1CloserNonAdj (dist 22) ONLY if w1First was tagged wave W+1.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camX, camZ, 0, 32768,
            _ => false, pending.Contains, _ => false, k => { started.Add(k); return pending.Add(k); },
            nowMs: 170, collectStallDiagnostics: true);
        c.SeqEq(new[] { w0, w1First, w1FartherAdj }, started.ToArray(),
            "all-lanes-pending: admitted W+1 carries exact wave tag W+1 for same-wave cardinal adjacency");
        c.Eq(2L, planner.LookAheadSameLaneAdmitted, "all-lanes-pending: second same-lane admission counted");

        // At t=180: 3 admitted + 2 reserved == 5 outstanding -> look-ahead stops, W+2 never starts.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camX, camZ, 0, 32768,
            _ => false, pending.Contains, _ => false, k => { started.Add(k); return pending.Add(k); },
            nowMs: 180, collectStallDiagnostics: true);
        c.Eq(3, started.Count, "all-lanes-pending: two slots remain reserved for W retries");
        c.Eq(1L, planner.LookAheadBudgetBlocked, "all-lanes-pending: reserved-slot ceiling blocks further look-ahead");
        c.False(pending.Contains(w2), "all-lanes-pending: W+2 never starts while W is unresolved");

        // Now w0 becomes retryable: next pump immediately prioritizes w0 using reserved capacity and resets stall timer.
        pending.Remove(w0);
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camX, camZ, 0, 32768,
            _ => false, pending.Contains, _ => false, k => { started.Add(k); return pending.Add(k); },
            nowMs: 200, outstandingLimitOverride: 8, requestsPerFrameOverride: 8, collectStallDiagnostics: true);
        c.Eq(4, started.Count, "W retry priority: only w0 re-admits on the retry frame (stall timer resets)");
        c.Eq(w0, started[3], "W retry priority: w0 preempts remaining W+1 candidates");
        c.False(pending.Contains(w1CloserNonAdj), "W retry priority: remaining W+1 waits for a fresh stall window");

        // Fresh stall timer starts at t=210; at t=359 (149ms) still no W+1, at t=360 (150ms) w1CloserNonAdj admits.
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camX, camZ, 0, 32768,
            _ => false, pending.Contains, _ => false, k => { started.Add(k); return pending.Add(k); },
            nowMs: 210, outstandingLimitOverride: 8, requestsPerFrameOverride: 8, collectStallDiagnostics: true);
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camX, camZ, 0, 32768,
            _ => false, pending.Contains, _ => false, k => { started.Add(k); return pending.Add(k); },
            nowMs: 359, outstandingLimitOverride: 8, requestsPerFrameOverride: 8, collectStallDiagnostics: true);
        c.False(pending.Contains(w1CloserNonAdj), "W retry priority: stall timer reset holds W+1 through 149 ms");
        planner.Pump(available, 1, LodWorld.DetailPolicyRevision, camX, camZ, 0, 32768,
            _ => false, pending.Contains, _ => false, k => { started.Add(k); return pending.Add(k); },
            nowMs: 360, outstandingLimitOverride: 8, requestsPerFrameOverride: 8, collectStallDiagnostics: true);
        c.True(pending.Contains(w1CloserNonAdj), "W retry priority: W+1 resumes at 150 ms into the fresh stall");
    }

    static void SharedIdleCapacityTransferRespectsLiveBounds(Check c)
    {
        // Idle foundation lends all 24 slots and 6 starts to outward (total 32 / 8).
        var idle = LodTerrainRenderer.ComputeSharedDemandBudgets(
            foundationPending: 0, outwardPending: 0, foundationStarted: 0);
        c.Eq((24, 32, 8), idle, "idle foundation lends its full 24/6 allowance to outward");

        // Outward borrowed 12 extra slots (20 pending): when foundation wakes up, loans are subtracted
        // so foundation gets 12 (12 + 20 = 32) and outward never exceeds the shared 32 cap.
        var wakeup = LodTerrainRenderer.ComputeSharedDemandBudgets(
            foundationPending: 12, outwardPending: 20, foundationStarted: 6);
        c.Eq((12, 20, 2), wakeup, "foundation wake-up subtracts outward loans while outward keeps 2 starts");

        // Full contention: foundation holds 24/6, outward retains its reserved 8/2.
        var full = LodTerrainRenderer.ComputeSharedDemandBudgets(
            foundationPending: 24, outwardPending: 8, foundationStarted: 6);
        c.Eq((24, 8, 2), full, "under full contention both bands stay at their exact 24/6 and 8/2 shares");

        // Live two-planner loop: outward borrows all 32 slots while foundation is idle, then
        // foundation wakes up while outward repeatedly finishes and tries to refill. Preparing
        // both planners' admissions first ensures foundation reclaims every freed slot immediately!
        // Place 48 distinct L1 rows inside the L1 band [foundationRadius, ThresholdForLevel(2))
        // so all 48 share the exact same outward wave and can fill all 32 borrowed slots cleanly.
        const double camera = 6432;
        int foundationRadius = (int)Math.Ceiling(LodWorld.ThresholdForLevel(1));
        int l2Radius = (int)Math.Floor(LodWorld.ThresholdForLevel(2));
        double ringRadius = foundationRadius + Math.Min(256, Math.Max(128, (l2Radius - foundationRadius) * 0.5));
        int centerS1 = (int)Math.Floor(camera / 128.0);
        var outwardSet = new HashSet<long>();
        for (int dz = -20; dz <= 20 && outwardSet.Count < 48; dz++)
        {
            for (int dx = -20; dx <= 20 && outwardSet.Count < 48; dx++)
            {
                long k = LodWorld.SectionKey(1, centerS1 + dx, centerS1 + dz);
                double d = Math.Sqrt(LodWorld.NearestDistanceSqTo(k, camera, camera));
                if (d > foundationRadius + 16 && d < l2Radius - 16 && LodWorld.WantedLevelForSq(d * d) == 1)
                    outwardSet.Add(k);
            }
        }
        var outwardKeys = outwardSet.ToList();
        _ = ringRadius;
        var foundationKeys = new List<long>
        {
            LodWorld.SectionKey(0, 100, 100),
            LodWorld.SectionKey(0, 101, 100),
            LodWorld.SectionKey(0, 100, 101),
            LodWorld.SectionKey(0, 99, 100),
        };
        var ready = new HashSet<long>();
        var pending = new HashSet<long>();
        var foundation = new LodRadialDemandPlanner(
            outstandingLimit: LodTerrainRenderer.FoundationDemandOutstanding,
            requestsPerFrame: LodTerrainRenderer.FoundationDemandRequestsPerFrame);
        var outward = new LodRadialDemandPlanner(
            outstandingLimit: LodTerrainRenderer.OutwardDemandOutstanding,
            requestsPerFrame: LodTerrainRenderer.OutwardDemandRequestsPerFrame);

        void PumpPair(IEnumerable<long> avail, int rev, long nowMs)
        {
            foundation.PrepareAdmissions(avail, rev, LodWorld.DetailPolicyRevision, camera, camera,
                0, foundationRadius, ready.Contains, pending.Contains, _ => false);
            outward.PrepareAdmissions(avail, rev, LodWorld.DetailPolicyRevision, camera, camera,
                foundationRadius, 32768, ready.Contains, pending.Contains, _ => false);
            int loans = Math.Max(0, outward.PendingCount - LodTerrainRenderer.OutwardDemandOutstanding);
            int fLimit = Math.Max(0, LodTerrainRenderer.FoundationDemandOutstanding - loans);
            int fBefore = foundation.RequestsStarted;
            foundation.Pump(avail, rev, LodWorld.DetailPolicyRevision, camera, camera,
                0, foundationRadius, ready.Contains, pending.Contains, _ => false,
                k => pending.Add(k), nowMs: nowMs,
                outstandingLimitOverride: fLimit,
                requestsPerFrameOverride: LodTerrainRenderer.FoundationDemandRequestsPerFrame);
            int fStarted = foundation.RequestsStarted - fBefore;
            (_, int oLimit, int oStarts) = LodTerrainRenderer.ComputeSharedDemandBudgets(
                foundation.PendingCount, outward.PendingCount, fStarted);
            outward.Pump(avail, rev, LodWorld.DetailPolicyRevision, camera, camera,
                foundationRadius, 32768, ready.Contains, pending.Contains, _ => false,
                k => pending.Add(k), nowMs: nowMs,
                outstandingLimitOverride: oLimit,
                requestsPerFrameOverride: oStarts);
        }

        // Phase 1: only outward rows exist; outward borrows up to 32 slots across frames.
        for (int f = 0; f < 6; f++) PumpPair(outwardKeys, rev: 1, nowMs: f * 16);
        int borrowed = outward.PendingCount;
        c.True(borrowed > LodTerrainRenderer.OutwardDemandOutstanding && borrowed <= 32,
            $"idle foundation lets outward borrow past 8 up to 32 (borrowed={borrowed})");

        // Phase 2: foundation wakes up with 4 nearby L0 rows while outward completes 1 row per frame.
        var combined = outwardKeys.Concat(foundationKeys).ToList();
        int fBeforeWake = foundation.RequestsStarted;
        for (int step = 0; step < 4; step++)
        {
            long finishedOutward = pending.First(k => LodWorld.KeyLevel(k) == 1);
            pending.Remove(finishedOutward);
            ready.Add(finishedOutward);
            PumpPair(combined, rev: 2, nowMs: 200 + step * 16);
            c.True(foundation.PendingCount + outward.PendingCount <= 32,
                "live combined pending count stays within the shared 32-slot ceiling");
        }
        c.Eq(fBeforeWake + 4, foundation.RequestsStarted,
            "foundation immediately reclaims every freed slot on wake-up without being starved by outward");
    }

    static LodWorld RingOfL0Rows()
    {
        var world = new LodWorld();
        foreach ((int sx, int sz) in new[]
        {
            (102, 100), (102, 102), (100, 102), (98, 102),
            (98, 100), (98, 98), (100, 98), (102, 98),
        })
        {
            world.InstallStoredKey(0, sx, sz, applyToParent: false);
        }
        return world;
    }
}
