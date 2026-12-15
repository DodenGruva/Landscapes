using System.Diagnostics;

namespace VintageHorizons.Checks;

/// <summary>
/// The join-coverage telemetry's rules, with no game client: 32-block cell geometry, overlap
/// counted once, the two denominators, hash-based settling, retroactive milestones, the
/// window timeout and the leave-world flush. Times are caller-supplied ticks, so every
/// assertion is exact.
/// </summary>
public static class LoadingTelemetryChecks
{
    // The camera stands inside this level-0 section and its level-1 parent, where the wanted
    // level is 0 whatever the detail distance is.
    const double CameraX = 10000, CameraZ = 10000;
    static readonly long L0 = LodWorld.SectionKey(0, 156, 156);
    static readonly long L0Neighbour = LodWorld.SectionKey(0, 157, 156);
    static readonly long L1 = LodWorld.SectionKey(1, 78, 78);

    public static void Run(Check c)
    {
        CellGeometry(c);
        FrozenFootprint(c);
        ClocksAndSettling(c);
        SameCountDifferentCellsIsAChange(c);
        WaterOnlyIsNotGround(c);
        MixedCoastAndMissingIntermediate(c);
        LoneL0ExcludesSyntheticAncestors(c);
        StandInQuartersAndVanillaClipping(c);
        IdleQueueWithMissingCoverage(c);
        TimeoutAndLeave(c);
        DrainRefusals(c);
    }

    static LodLoadingTelemetry Started(long beginTick = 0)
    {
        var telemetry = new LodLoadingTelemetry();
        telemetry.Begin(beginTick);
        return telemetry;
    }

    static void Sample(LodLoadingTelemetry t, long tick, bool pending, params (long Key, bool AtTarget, bool WaterOnly)[] selected)
    {
        long started = t.BeginSample();
        foreach (var (key, atTarget, waterOnly) in selected) t.AddSelected(key, atTarget, waterOnly);
        t.EndSample(tick, pending, started);
    }

    static void CellGeometry(Check c)
    {
        c.Eq(2, LodLoadingTelemetry.CellsPerSide(0), "a level-0 section is 2 x 2 cells of 32 blocks");
        c.Eq(4, LodLoadingTelemetry.CellsPerSide(1), "a level-1 section is 4 x 4 cells");
        c.Eq(128, LodLoadingTelemetry.CellsPerSide(6), "a level-6 section is 128 x 128 cells");

        var ground = new ulong[4];
        LodLoadingTelemetry.SetRange(ground, 60, 70);
        c.Eq(10, System.Numerics.BitOperations.PopCount(ground[0]) + System.Numerics.BitOperations.PopCount(ground[1]),
            "a bit range that crosses a word boundary sets exactly its cells");

        c.True(LodLoadingTelemetry.ClassifyCell(true, false, false) == CellCoverage.Ground,
            "live opaque ground is ground");
        c.True(LodLoadingTelemetry.ClassifyCell(true, true, true) == CellCoverage.WaterOnly,
            "withheld opaque with live water counts only as water-only");
        c.True(LodLoadingTelemetry.ClassifyCell(true, false, true) == CellCoverage.None,
            "withheld opaque with no live water covers nothing");
        c.Eq(2, LodLoadingTelemetry.CountExcluding(new ulong[] { 0b1111 }, new ulong[] { 0b0101 }),
            "a vanilla ownership mask removes its cells from the count");
    }

    static void FrozenFootprint(Check c)
    {
        var t = Started();
        t.Freeze(0, CameraX, CameraZ, 1024, new[] { L1, L0 });
        c.Eq(16, t.FrozenAnyCells, "a parent and its child cover their cells once: the 4 x 4 of the parent");
        c.Eq(4, t.FrozenTargetCells, "only the level-0 section is at its wanted level");
        c.Eq(16, t.FrozenSectorCells.Sum(), "every start cell lands in exactly one direction sector");

        var far = Started();
        far.Freeze(0, CameraX, CameraZ, 1024, new[] { LodWorld.SectionKey(0, 156 + 100, 156) });
        c.Eq(0, far.FrozenAnyCells, "a section outside the range is not part of the start footprint");

        var clipped = Started();
        clipped.Freeze(0, CameraX, CameraZ, 32, new[] { L1 });
        c.True(clipped.FrozenAnyCells > 0 && clipped.FrozenAnyCells < 16,
            "the range clips a section to the cells whose centre is inside the circle");

        var withVanilla = Started();
        withVanilla.Freeze(0, CameraX, CameraZ, 1024, new[] { L0 }, vanillaRadiusBlocks: 4);
        c.Eq(4, withVanilla.FrozenL0OutsideVanillaCells + withVanilla.FrozenL0UnderVanillaCells,
            "level-0 start cells are split between beyond and under vanilla");

        // A genuine spawn at (0, 0) freezes cleanly once playerReady is true.
        var origin = Started(100);
        long originKey = LodWorld.SectionKey(0, 0, 0);
        origin.NoteFrame(200, paused: false);
        origin.Freeze(200, 0, 0, 1024, new[] { originKey });
        c.Eq(4, origin.FrozenAnyCells, "a real spawn at world origin (0,0) still freezes its cached cells");
        c.Eq(100L, origin.FirstCameraMs, "and records first camera at the ready frame");

        // Rejoin resets cleanly after a completed join.
        origin.Begin(5000);
        c.True(origin.NeedsFreeze && origin.FirstCameraMs == -1 && origin.FrozenAnyCells == 0,
            "rejoin Begin resets frozen state and clocks cleanly");

        // Camera readiness rejects Frame-1 unsynced (0,0,0) placeholder when Entity.Pos is non-zero,
        // rejects non-finite coordinates, and accepts both genuine origin spawns and synced positions.
        c.False(LodLoadingTelemetry.IsUsableCamera(0, 0, 0, 512682, 115, 513139),
            "unsynced Frame-1 (0,0,0) CameraPos is rejected when Entity.Pos is non-zero");
        c.False(LodLoadingTelemetry.IsUsableCamera(0, 0, 0, 10, 110, 10),
            "unsynced (0,0,0) CameraPos is rejected even when Entity.Pos is within 64 blocks of origin");
        c.True(LodLoadingTelemetry.IsUsableCamera(0, 0, 0, 0, 0, 0),
            "genuine spawn at (0,0,0) is accepted when both CameraPos and Entity.Pos are zero");
        c.True(LodLoadingTelemetry.IsUsableCamera(512682, 115, 513139, 512682, 115, 513139),
            "synced non-zero CameraPos is accepted");
        c.False(LodLoadingTelemetry.IsUsableCamera(double.NaN, 115, 513139, 512682, 115, 513139),
            "NaN CameraPos is rejected");
        c.False(LodLoadingTelemetry.IsUsableCamera(512682, 115, double.PositiveInfinity, 512682, 115, 513139),
            "infinite CameraPos is rejected");
        c.False(LodLoadingTelemetry.IsUsableCamera(512682, 115, 513139, double.NegativeInfinity, 115, 513139),
            "non-finite Entity.Pos is rejected");

        // Paused join records camera on paused frame and control when unpaused.
        var pausedJoin = Started(1000);
        pausedJoin.NoteFrame(1200, paused: true);
        c.Eq(200L, pausedJoin.FirstCameraMs, "paused join records camera time immediately");
        c.Eq(-1L, pausedJoin.FirstControllableMs, "but waits for unpause to record control time");
        pausedJoin.NoteFrame(1700, paused: false);
        c.Eq(700L, pausedJoin.FirstControllableMs, "unpausing records control time");
    }

    static void ClocksAndSettling(Check c)
    {
        var t = Started(1000);
        c.False(t.ShouldSample(1000), "nothing samples before the footprint is frozen");
        t.NoteCacheOpened(1500);
        t.NoteFrame(2000, paused: true);
        t.NoteFrame(3000, paused: false);
        t.NoteFirstDraw(3100);
        c.Eq(500L, t.CacheOpenMs, "the cache open is timed from the join start");
        c.Eq(1000L, t.FirstCameraMs, "the first camera is the first valid frame, paused or not");
        c.Eq(2000L, t.FirstControllableMs, "control returns on the first unpaused frame");
        c.Eq(2100L, t.FirstDrawMs, "the first draw is timed from the join start");

        t.Freeze(3000, CameraX, CameraZ, 1024, new[] { L1, L0 });
        c.True(t.NeedsFreeze == false && t.ShouldSample(3000), "the first sample is due once frozen");

        // Sample 1: only the level-0 section. Sample 2 on: its level-1 parent alone.
        Sample(t, 3000, true, (L0, true, false));
        c.False(t.ShouldSample(3100), "the sampler is quiet between its 250 ms beats");
        c.True(t.ShouldSample(3250), "the sampler is due 250 ms later");
        Sample(t, 3250, true, (L1, false, false));
        for (long tick = 3500; tick <= 4500; tick += 250)
        {
            // Pending work holds settling even after the hash has been still for a second.
            Sample(t, tick, tick < 4500, (L1, false, false));
            if (tick < 4500) c.False(t.Finished, "settling waits while eligible work remains");
        }

        c.True(t.Finished && t.Settled, "a still hash with no pending work settles");
        c.Eq(2250L, t.StableSinceMs, "stability counts from the sample the covered cells last changed");
        c.Eq(3500L, t.SettledAtMs, "settled at the first sample a second after that, with no work pending");
        c.Eq(16, t.SettledCells, "the settled footprint is the final selected cells");
        c.Eq(16, t.SettledGroundCells, "ground cells are counted apart from water-only");
        c.Eq(0, t.SettledWaterOnlyCells, "no water-only cells in this fixture");
        long[] settled = t.SettledAnyMilestones;
        c.Eq(2250L, settled[0], "50% of the settled set is reached when the parent arrives");
        c.Eq(2250L, settled[3], "all of the settled set is reached at the same sample");
        long[] frozenAny = t.FrozenAnyMilestones;
        c.Eq(2250L, frozenAny[3], "the frozen start footprint reaches 100% at the same sample");
        c.Eq(2000L, t.FirstCoveredMs, "the first covered cell is the first sample's time");
        c.True(t.TryTakeReport(out string report), "the settled join produces a report");
        c.True(report.StartsWith("Coverage (settled):", StringComparison.Ordinal)
            && report.Contains("selected (pre-vanilla-clip)", StringComparison.Ordinal)
            && report.Contains("vanilla-ground-overlap", StringComparison.Ordinal)
            && report.Contains("worstSampleUs", StringComparison.Ordinal)
            && report.Contains("(+", StringComparison.Ordinal),
            "the report names its state, pre-vanilla-clip label, vanilla overlap, sampler cost and post-control seconds");
        c.False(t.TryTakeReport(out _), "a report is handed out once");
    }

    static void SameCountDifferentCellsIsAChange(Check c)
    {
        var t = Started();
        t.Freeze(0, CameraX, CameraZ, 1024, new[] { L0, L0Neighbour });
        Sample(t, 0, false, (L0, true, false));
        Sample(t, 250, false, (L0, true, false));
        c.Eq(0L, t.StableSinceMs, "an identical sample leaves the stable-since time alone");
        Sample(t, 500, false, (L0Neighbour, true, false));
        c.Eq(4, t.LastCoveredCells, "the swapped section covers the same number of cells");
        c.Eq(500L, t.StableSinceMs, "the same count over different cells is a change, not stability");
    }

    static void WaterOnlyIsNotGround(Check c)
    {
        var t = Started();
        t.Freeze(0, CameraX, CameraZ, 1024, new[] { L0 });
        Sample(t, 0, true, (L0, true, true));
        c.Eq(4, t.LastCoveredCells, "a water-only section still covers its cells");
        c.Eq(0, t.LastGroundCells, "a water-only section is not ground");
        c.Eq(1, t.LastSelectedKeys, "the sample counts what it was given");
    }

    static void MixedCoastAndMissingIntermediate(Check c)
    {
        // Mixed coast: one opaque land section beside one water-only ocean section.
        var coast = Started();
        coast.Freeze(0, CameraX, CameraZ, 1024, new[] { L0, L0Neighbour });
        Sample(coast, 0, true, (L0, true, false), (L0Neighbour, true, true));
        c.Eq(8, coast.LastCoveredCells, "mixed coast counts both land and water-only cells once");
        c.Eq(4, coast.LastGroundCells, "only the land section counts as opaque ground");

        // Missing intermediate LOD row: L2 and L0 exist in the cache, L1 is missing.
        long l2 = LodWorld.ParentKey(L1);
        var missingMid = Started();
        missingMid.Freeze(0, CameraX, CameraZ, 2048, new[] { l2, L0 });
        c.Eq(64, missingMid.FrozenAnyCells, "missing L1 still leaves the L2 footprint intact (8 x 8 cells)");
        c.Eq(4, missingMid.FrozenTargetCells, "only the L0 child meets the wanted level here");
    }

    static void IdleQueueWithMissingCoverage(Check c)
    {
        // Even if the work queue goes idle with only part of the frozen footprint covered,
        // the frozen denominator keeps reporting the missing coverage (never falsely 100%).
        var t = Started();
        t.Freeze(0, CameraX, CameraZ, 1024, new[] { L1, L0 });
        for (long tick = 0; tick <= 1250; tick += 250)
            Sample(t, tick, pending: false, (L0, true, false));

        c.True(t.Finished && t.Settled, "an idle unchanged partial view still settles after 1s");
        c.Eq(4, t.SettledCells, "settled denominator reflects the 4 cells actually drawn");
        c.Eq(16, t.FrozenAnyCells, "frozen denominator preserves all 16 expected cells");
        c.Eq(-1L, t.FrozenAnyMilestones[0], "frozen 50% milestone stays unset when only 4/16 cells loaded");
        c.Eq(0L, t.SettledAnyMilestones[3], "settled 100% still records the shape of what did arrive");
    }

    static void LoneL0ExcludesSyntheticAncestors(Check c)
    {
        // Registering a lone L0 key in LodWorld populates synthetic ancestors up to L6 in HasDataSet,
        // while AvailableDataSet holds only the exact L0 row. Freezing from AvailableDataSet must count
        // only the 4 cells of L0 (not the 16,384 cells of a synthetic L6 ancestor).
        var world = new LodWorld();
        world.InstallStoredKey(0, 156, 156, applyToParent: false);
        c.True(world.HasDataSet.Count > 1, "setup: HasDataSet contains synthetic ancestors");
        c.Eq(1, world.AvailableDataSet.Count, "setup: AvailableDataSet contains only the lone L0 row");

        var t = Started();
        t.Freeze(0, CameraX, CameraZ, 8192, world.AvailableDataSet);
        c.Eq(4, t.FrozenAnyCells, "freezing from AvailableDataSet counts only the exact 4 cells of the lone L0 row");
        c.Eq(4, t.FrozenTargetCells, "and all 4 cells are at target level");
    }

    static void StandInQuartersAndVanillaClipping(Check c)
    {
        // L1 parent (78,78) spans L0 children (156,156), (157,156), (156,157), (157,157).
        // Simulate: L1 has opaque mesh, child (157,156) (quarter qx=1,qz=0) has live water ONLY
        // (opaque withheld), quarter (0,0) has NO child mesh (uncovered -> L1 stands in ONLY for (0,0)),
        // and quarters (0,1) and (1,1) have no data at all (absent -> uncovered=0 for them, not drawn!).
        long child00 = LodWorld.ChildKey(L1, 0, 0); // (156,156) - missing mesh, data exists -> L1 stands in here
        long child10 = LodWorld.ChildKey(L1, 1, 0); // (157,156) - water-only live mesh (opaque withheld)
        var opaque = new HashSet<long> { L1 };
        var water = new HashSet<long> { child10 };
        var data = new HashSet<long> { L1, child00, child10 };

        int Uncovered(long parent)
        {
            int mask = 0;
            if (parent == L1) mask |= LodStandInPolicy.QuarterBit(0, 0); // only q(0,0) needs stand-in
            return mask;
        }

        var t = Started();
        t.Freeze(0, CameraX, CameraZ, 1024, new[] { L1, child00, child10 });
        long s0 = t.BeginSample();
        LodLoadingTelemetry.CollectCoverageTree(
            L1, CameraX, CameraZ, standInFix: true, clusterDrawing: true,
            opaque.Contains, water.Contains, data.Contains, Uncovered, t);
        t.EndSample(0, pendingWork: true, s0);

        c.Eq(8, t.LastCoveredCells, "L1 stand-in quarter (4 cells) + water-only L0 child (4 cells) = 8 covered, not 16");
        c.Eq(4, t.LastGroundCells, "only the 1 stand-in quarter counts as opaque ground (4 cells)");

        // Vanilla ownership is tracked separately without erasing LOD coverage or shrinking the
        // frozen denominator: 4 live target cells out of 8 frozen target cells must NOT hit 100%
        // just because vanilla took over 4 cells under a coarse stand-in.
        int c00MinX = 156 * 2;
        int c00MinZ = 156 * 2;
        bool VanillaOwns(int cx, int cz) => cz == c00MinZ && (cx == c00MinX || cx == c00MinX + 1);

        long s1 = t.BeginSample();
        LodLoadingTelemetry.CollectCoverageTree(
            L1, CameraX, CameraZ, standInFix: true, clusterDrawing: true,
            opaque.Contains, water.Contains, data.Contains, Uncovered, t, VanillaOwns);
        t.EndSample(250, pendingWork: true, s1);

        c.Eq(2, t.LastVanillaOwnedCells, "vanilla ownership is reported separately (2 overlapping cells)");
        c.Eq(8, t.LastCoveredCells, "LOD coverage stays intact (4 stand-in ground + 4 water-only = 8 cells)");
        c.Eq(4, t.LastGroundCells, "LOD ground stays intact (4 cells)");
        c.Eq(8, t.FrozenTargetCells, "frozen target denominator stays constant at 8 cells (child00 + child10)");
        c.Eq(-1L, t.FrozenTargetMilestones[3],
            "vanilla overlap under a coarse stand-in cannot inflate 4/8 live target cells to 100%");

        // Verify world-space bounds (ActiveWidth/ActiveDepth) prevent wrapped coordinates from
        // matching a modulo-indexed readiness mask.
        var mask = new VanillaReadinessMask(64, 4);
        mask.Set(new VanillaChunkCell(0, 0, 3), true);
        int activeMinX = 0, activeMinZ = 0, activeWidth = 8, activeDepth = 8;
        bool InWindow(int cx, int cz) =>
            cx >= activeMinX && cx < activeMinX + activeWidth
            && cz >= activeMinZ && cz < activeMinZ + activeDepth
            && mask.ColumnHasReady(cx, cz);
        c.True(InWindow(0, 3), "ready cell inside ActiveWidth/ActiveDepth is owned");
        c.False(InWindow(0, 67), "wrapped coordinate Z=67 outside ActiveDepth is NOT falsely owned");

        // Source pins for LodTerrainRenderer wiring.
        string rendererPath = Path.Combine(
            Directory.GetParent(AppContext.BaseDirectory)!.Parent!.Parent!.Parent!.Parent!.Parent!.FullName,
            "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs");
        string renderer = File.ReadAllText(rendererPath);
        c.True(renderer.Contains("LoadingTelemetry.Freeze(nowTick, camPos.X, camPos.Z, rangeBlocks, world.AvailableDataSet",
            StringComparison.Ordinal),
            "FreezeLoadingFootprint freezes exact AvailableDataSet rows, never synthetic HasDataSet");
        int autoIdx = renderer.IndexOf("UpdateAutoThresholds();", StringComparison.Ordinal);
        int freezeIdx = renderer.IndexOf("if (playerReady && LoadingTelemetry.NeedsFreeze) FreezeLoadingFootprint(loadingNow);", StringComparison.Ordinal);
        c.True(renderer.Contains("capi.PlayerReadyFired", StringComparison.Ordinal)
            && renderer.Contains("LodLoadingTelemetry.IsUsableCamera(", StringComparison.Ordinal)
            && autoIdx >= 0 && freezeIdx > autoIdx,
            "FreezeLoadingFootprint waits for PlayerReadyFired + synced CameraPos and runs after UpdateAutoThresholds");
        c.True(renderer.Contains("readiness.ActiveWidth", StringComparison.Ordinal)
            && renderer.Contains("readiness.ActiveDepth", StringComparison.Ordinal)
            && !renderer.Contains("minZ + readinessMask.Height", StringComparison.Ordinal),
            "SampleLoadingCoverage bounds vanilla checks by ActiveWidth/ActiveDepth, never packed texture Height");
        c.True(renderer.Contains("LodLoadingTelemetry.CollectCoverageTree(", StringComparison.Ordinal),
            "SampleLoadingCoverage runs the shared stand-in-aware CollectCoverageTree walker");
        c.True(renderer.Contains("if (published && HasAnyMesh(result.Key))", StringComparison.Ordinal),
            "UploadFinishedMeshes counts first/replacement publications only when a live mesh remains");
    }

    static void TimeoutAndLeave(Check c)
    {
        var t = Started();
        t.MaxWindowMs = 2000;
        t.Freeze(0, CameraX, CameraZ, 1024, new[] { L0 });
        Sample(t, 0, true, (L0, true, false));
        Sample(t, 2000, true, (L0, true, false));
        c.True(t.Finished && !t.Settled, "a join that never settles stops at its window");
        c.True(t.TryTakeReport(out string timedOut) && timedOut.Contains("timed out", StringComparison.Ordinal)
            && timedOut.Contains("not settled", StringComparison.Ordinal)
            && timedOut.Contains($"at ({CameraX:0},{CameraZ:0}):", StringComparison.Ordinal),
            "the timeout report includes the frozen world coordinates and says it did not settle");
        c.False(t.ShouldSample(10_000), "nothing samples after the window");

        var left = Started();
        left.Freeze(0, CameraX, CameraZ, 1024, new[] { L0 });
        Sample(left, 0, true, (L0, true, false));
        left.Flush(500, "left world");
        c.True(left.TryTakeReport(out string leaveReport) && leaveReport.Contains("left world", StringComparison.Ordinal),
            "leaving mid-join reports what was seen");

        var never = Started();
        never.Flush(500, "left world");
        c.True(never.TryTakeReport(out string noCamera) && noCamera.Contains("no usable camera", StringComparison.Ordinal),
            "leaving before a camera reports the clocks only");

        var idle = new LodLoadingTelemetry();
        idle.Flush(0, "left world");
        c.False(idle.TryTakeReport(out _), "a telemetry that never began reports nothing");

        var many = Started();
        many.Freeze(0, CameraX, CameraZ, 8192, Array.Empty<long>());
        int due = 0;
        for (long tick = 0; tick < 100_000; tick++) if (many.ShouldSample(tick)) { due++; many.BeginSample(); many.EndSample(tick, true, Stopwatch.GetTimestamp()); }
        c.True(due > 0 && due < 500, "the sampler is due about four times a second, not every frame");
    }

    static void DrainRefusals(Check c)
    {
        long now = 0;
        var budget = new LodDrainBudget(100, 0, 10, () => now);
        c.True(budget.TryStart(10), "the first item starts");
        c.True(budget.LastRefusal == LodDrainRefusal.None, "an admitted item leaves no refusal");
        c.False(budget.TryStart(500), "an item over the byte ceiling waits");
        c.True(budget.LastRefusal == LodDrainRefusal.Bytes, "a byte refusal is named as bytes");
        now = 20;
        c.False(budget.TryStart(1), "an expired budget refuses");
        c.True(budget.LastRefusal == LodDrainRefusal.Time, "time is checked first and named as time");

        var stops = new LodDrainStopStats();
        stops.Record(LodDrainRefusal.Time);
        stops.Record(LodDrainRefusal.Bytes);
        stops.Record(LodDrainRefusal.None);
        stops.Drained++;
        stops.Count += 2;
        stops.Backlog += 3;
        c.Eq("drained 1, time 1, bytes 1, count 2, backlog 3", stops.Describe(),
            "the stop counters describe themselves in one line");
    }
}
