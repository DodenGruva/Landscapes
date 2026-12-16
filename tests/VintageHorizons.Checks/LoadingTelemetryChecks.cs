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
        // Checkpoint A1: full-range coverage.
        RangeSharing(c);
        BruteForceFootprints(c);
        FullRangeInnerSeriesMatchesSixteenThousand(c);
        HolesGapsAndLaterArrivals(c);
        WithheldGroundIsCountedApart(c);
        EmptyFootprintAndTimeoutDetail(c);
        StreakDropAndGapRestart(c);
        L0VanillaSplitAndSectors(c);
        ScratchBuffersReleasedAndSecondWorld(c);
        RendererAndPipelinePins(c);
        // Checkpoint A2: worker busy accounting and the join timeline.
        BusySpansSplitAcrossIntervals(c);
        BusyConcurrentClampAndReadAhead(c);
        BusyEpochResetAndLateCompletion(c);
        WorkerCompletionCounters(c);
        JoinTimelineArithmetic(c);
        // Checkpoint A Round-1 review fixes.
        FullRangeTelemetryGate(c);
        BusyJobFinishedBeforeLatePoll(c);
        BusyCavePhaseAcrossBoundary(c);
        BusyBoundedSeqlockRead(c);
        WorkerEpochCounterInterleavings(c);
        FirstDrawNeedsSubmittedBatch(c);
    }

    static string RepoFile(params string[] parts) => File.ReadAllText(Path.Combine(
        new[] { Directory.GetParent(AppContext.BaseDirectory)!.Parent!.Parent!.Parent!.Parent!.Parent!.FullName }
            .Concat(parts).ToArray()));

    /// <summary>Distinct 32-block cells the frozen footprint should hold, computed cell by cell.</summary>
    static int BruteCells(double camX, double camZ, int range, IEnumerable<long> keys, bool targetOnly,
        int innerRadius = int.MaxValue)
    {
        var cells = new HashSet<(long, long)>();
        double rangeSq = (double)range * range;
        double innerSq = (double)innerRadius * innerRadius;
        foreach (long key in keys)
        {
            int level = LodWorld.KeyLevel(key);
            double nearSq = LodWorld.NearestDistanceSqTo(key, camX, camZ);
            if (nearSq > rangeSq) continue;
            int wanted = LodWorld.WantedLevelForSq(nearSq);
            if (level < wanted || (targetOnly && level != wanted)) continue;
            long n = LodLoadingTelemetry.CellsPerSide(level);
            long x0 = LodWorld.KeySx(key) * n, z0 = LodWorld.KeySz(key) * n;
            for (long cz = z0; cz < z0 + n; cz++)
            for (long cx = x0; cx < x0 + n; cx++)
            {
                double dx = cx * 32.0 + 16 - camX, dz = cz * 32.0 + 16 - camZ;
                double d = dx * dx + dz * dz;
                if (d <= rangeSq && d <= innerSq) cells.Add((cx, cz));
            }
        }
        return cells.Count;
    }

    static void RangeSharing(Check c)
    {
        c.Eq(32768, LodRadialDemandPlanner.EffectivePlanningRadius(0), "uncapped plans to the coarsest level's 32,768");
        c.Eq(32768, LodRadialDemandPlanner.EffectivePlanningRadius(-5), "a negative cap reads as uncapped");
        c.Eq(8192, LodRadialDemandPlanner.EffectivePlanningRadius(8192), "a cap inside the reach is used as is");
        c.Eq(300, LodRadialDemandPlanner.EffectivePlanningRadius(300), "a small cap is used as is");
        c.Eq(32768, LodRadialDemandPlanner.EffectivePlanningRadius(262144), "a cap past the reach is clamped");
        c.Eq(LodRadialDemandPlanner.UnlimitedPlanningRadius, LodLoadingTelemetry.FullRangeBlocks,
            "benchmark telemetry measures exactly the planner's uncapped radius");
        c.Eq(16384, LodLoadingTelemetry.MaxRangeBlocks, "ordinary joins keep the dev.17 16,384 ceiling");

        var uncapped = Started(fullRange: true);
        uncapped.Freeze(0, CameraX, CameraZ, LodRadialDemandPlanner.EffectivePlanningRadius(0),
            new[] { L0 }, configuredCapBlocks: 0);
        c.True(uncapped.MeasuredRangeBlocks == 32768 && uncapped.ConfiguredCapBlocks == 0
            && !uncapped.RangeTruncated && uncapped.HasInnerSeries,
            "uncapped: measured 32,768, configured 0, not truncated, inner series on");
        uncapped.Flush(10, "left world");
        c.True(uncapped.TryTakeReport(out string summary, out string detail)
            && summary.StartsWith("Coverage (left world):", StringComparison.Ordinal)
            && detail.Contains("range configured unlimited, measured 32768", StringComparison.Ordinal)
            && detail.Contains("anchored at the start pose", StringComparison.Ordinal),
            "the detail line reports configured and measured radii and the anchored footprint");

        var huge = Started(fullRange: true);
        huge.Freeze(0, CameraX, CameraZ, LodRadialDemandPlanner.EffectivePlanningRadius(262144),
            new[] { L0 }, configuredCapBlocks: 262144);
        c.True(huge.RangeTruncated && huge.MeasuredRangeBlocks == 32768, "a cap past 32,768 is flagged as truncated");
        huge.Flush(10, "left world");
        c.True(huge.TryTakeReport(out _, out string hugeDetail) && hugeDetail.Contains("truncated", StringComparison.Ordinal),
            "and the detail line says so");

        var capped = Started();
        capped.Freeze(0, CameraX, CameraZ, 8192, new[] { L0 }, configuredCapBlocks: 8192);
        c.True(capped.MeasuredRangeBlocks == 8192 && !capped.HasInnerSeries && capped.InnerFrozenAnyCells == 0,
            "a capped range at or under 16,384 emits no inner series");
        capped.Reset();

        var tiny = Started();
        tiny.Freeze(0, CameraX, CameraZ, 1, new[] { L0 });
        c.Eq(32, tiny.MeasuredRangeBlocks, "a range under one cell is raised to one cell");
        tiny.Reset();
    }

    static void BruteForceFootprints(Check c)
    {
        // Off-grid camera so no cell centre sits exactly on the ring.
        const double cx = 10007.25, cz = 9993.5;
        long[] keys =
        {
            LodWorld.SectionKey(0, 156, 156), LodWorld.SectionKey(0, 157, 157),
            LodWorld.SectionKey(1, 79, 77), LodWorld.SectionKey(2, 40, 39), LodWorld.SectionKey(2, 37, 38),
            LodWorld.SectionKey(3, 21, 19), LodWorld.SectionKey(3, 18, 20),
        };
        foreach (int range in new[] { 100, 700, 1500 })
        {
            var t = Started();
            t.Freeze(0, cx, cz, range, keys);
            c.Eq(BruteCells(cx, cz, range, keys, false), t.FrozenAnyCells, $"ring edge at {range}: any cells match a cell-by-cell count");
            c.Eq(BruteCells(cx, cz, range, keys, true), t.FrozenTargetCells, $"ring edge at {range}: target cells match");
            t.Reset();
        }

        // Negative coordinates: keys are unsigned, but a camera west of and below the origin puts
        // the cell grid (and the camera itself) at negative coordinates; floor, not truncation,
        // must decide every cell.
        const double nx = -300.5, nz = -40.25;
        long[] negative =
        {
            LodWorld.SectionKey(0, 0, 0), LodWorld.SectionKey(0, 1, 0), LodWorld.SectionKey(0, 0, 1),
            LodWorld.SectionKey(1, 1, 1), LodWorld.SectionKey(2, 1, 0),
        };
        var neg = Started();
        neg.Freeze(0, nx, nz, 1000, negative);
        c.Eq(BruteCells(nx, nz, 1000, negative, false), neg.FrozenAnyCells, "negative coordinates: any cells match");
        c.Eq(BruteCells(nx, nz, 1000, negative, true), neg.FrozenTargetCells, "negative coordinates: target cells match");
        c.True(neg.FrozenAnyCells > 0, "setup: the negative-coordinate footprint is not empty");
        Sample(neg, 0, false, (negative[0], true, false));
        c.Eq(4, neg.LastCoveredCells, "a level-0 section seen from negative coordinates covers its 2 x 2 cells");
        neg.Reset();
    }

    static void FullRangeInnerSeriesMatchesSixteenThousand(Check c)
    {
        long l5Straddle = LodWorld.SectionKey(5, 12, 4);   // x 24576..26623: crosses 16,384 from the camera
        long l6Far = LodWorld.SectionKey(6, 7, 2);         // x 28672..32767: nearest edge 18,672, far only
        long[] keys = { L0, L0Neighbour, L1, l5Straddle, l6Far };

        var full = Started(fullRange: true);
        full.Freeze(0, CameraX, CameraZ, 32768, keys);
        var inner = Started();
        inner.Freeze(0, CameraX, CameraZ, 16384, keys);

        c.True(full.FrozenAnyCells > inner.FrozenAnyCells, "the full range holds the far-only target beyond 16,384");
        c.Eq(inner.FrozenAnyCells, full.InnerFrozenAnyCells, "inner any cells equal a 16,384 freeze of the same keys");
        c.Eq(inner.FrozenTargetCells, full.InnerFrozenTargetCells, "inner target cells equal a 16,384 freeze");
        c.Eq(BruteCells(CameraX, CameraZ, 32768, keys, false, innerRadius: 16384), full.InnerFrozenAnyCells,
            "inner any cells match a cell-by-cell count");
        c.Eq(BruteCells(CameraX, CameraZ, 32768, keys, false), full.FrozenAnyCells,
            "full-range any cells match a cell-by-cell count");

        // Same selections on both: the inner series is the 16,384 measurement from the same sample.
        for (long tick = 0; tick <= 1500; tick += 250)
        {
            var selected = tick == 0
                ? new[] { (L0, true, false) }
                : keys.Select(k => (k, true, false)).ToArray();
            Sample(full, tick, false, selected);
            Sample(inner, tick, false, selected);
        }
        c.True(full.Finished && inner.Finished && full.Settled && inner.Settled, "both settle on the same samples");
        c.Eq(string.Join(",", inner.FrozenAnyMilestones), string.Join(",", full.InnerAnyMilestones),
            "inner any milestones equal the 16,384 run's");
        c.Eq(string.Join(",", inner.FrozenTargetMilestones), string.Join(",", full.InnerTargetMilestones),
            "inner target milestones equal the 16,384 run's");
        c.Eq(inner.SettledCells, full.SettledInnerCells, "inner settled cells equal the 16,384 run's settled cells");
        c.Eq(string.Join(",", inner.SettledAnyMilestones), string.Join(",", full.SettledInnerAnyMilestones),
            "inner settled milestones equal the 16,384 run's");
        c.True(full.TryTakeReport(out _, out string detail)
            && detail.Contains("inner 16384 same sample", StringComparison.Ordinal),
            "the detail line carries the inner comparison");
        c.True(inner.TryTakeReport(out _, out string innerDetail)
            && !innerDetail.Contains("inner 16384", StringComparison.Ordinal),
            "a 16,384 run emits no inner series");
    }

    static void HolesGapsAndLaterArrivals(Check c)
    {
        long stranger = LodWorld.SectionKey(0, 155, 156);   // not in the frozen footprint
        var t = Started();
        t.Freeze(0, CameraX, CameraZ, 1024, new[] { L0, L0Neighbour });
        for (long tick = 0; tick <= 1000; tick += 250)
            Sample(t, tick, false, (L0, true, false), (stranger, true, false));
        c.True(t.Settled, "a still partial view settles");
        c.Eq(4, t.FinalGapCells, "the missing neighbour is a 4-cell gap");
        c.Eq(4, t.FinalTargetGapCells, "and a 4-cell target gap");
        c.Eq(4, t.NeverCoveredAnyCells, "that was never covered at all");
        c.Eq(4, t.LaterArrivalCells, "a section outside the frozen footprint is a later arrival");
        c.Eq(0L, t.LastEligibleTargetMs, "the last eligible cell arrived on the first sample");
        c.True(t.TryTakeReport(out _, out string detail)
            && detail.Contains("gaps 4", StringComparison.Ordinal)
            && detail.Contains("later arrivals 4", StringComparison.Ordinal),
            "gaps and later arrivals are reported apart");

        var late = Started();
        late.Freeze(0, CameraX, CameraZ, 1024, new[] { L0, L0Neighbour });
        Sample(late, 0, true, (L0, true, false));
        Sample(late, 250, true, (L0, true, false));
        Sample(late, 500, true, (L0, true, false), (L0Neighbour, true, false));
        late.Flush(600, "left world");
        c.Eq(500L, late.LastEligibleTargetMs, "the last eligible cell time is the neighbour's first sample");
    }

    static void WithheldGroundIsCountedApart(Check c)
    {
        var opaque = new HashSet<long>();
        var water = new HashSet<long> { L0 };
        var data = new HashSet<long> { L0 };
        var withheldSet = new HashSet<long> { L0 };
        var t = Started(fullRange: true);
        t.Freeze(0, CameraX, CameraZ, 1024, new[] { L0 });
        long s = t.BeginSample();
        LodLoadingTelemetry.CollectCoverageTree(L0, CameraX, CameraZ, true, true,
            opaque.Contains, water.Contains, data.Contains, _ => 0, t, null, withheldSet.Contains);
        t.EndSample(0, true, s);
        c.Eq(4, t.LastCoveredCells, "withheld ground under live water still covers its cells");
        c.Eq(0, t.LastGroundCells, "withheld ground is never ground");
        c.Eq(4, t.LastWithheldGroundCells, "withheld ground is counted apart");

        long s2 = t.BeginSample();
        LodLoadingTelemetry.CollectCoverageTree(L0, CameraX, CameraZ, true, true,
            opaque.Contains, water.Contains, data.Contains, _ => 0, t);
        t.EndSample(250, true, s2);
        c.Eq(0, t.LastWithheldGroundCells, "plain water-only is not withheld ground");
        t.Reset();
    }

    static void EmptyFootprintAndTimeoutDetail(Check c)
    {
        var t = Started();
        t.MaxWindowMs = 1000;
        t.Freeze(0, CameraX, CameraZ, 1024, Array.Empty<long>());
        Sample(t, 0, true);
        Sample(t, 1000, true);
        c.True(t.Finished && !t.Settled, "an empty footprint times out");
        c.True(t.TryTakeReport(out string summary, out string detail)
            && summary.Contains("timed out", StringComparison.Ordinal)
            && detail.Contains("incomplete: timed out", StringComparison.Ordinal)
            && detail.Contains("zero eligible target cells", StringComparison.Ordinal)
            && detail.Contains("zero eligible cells", StringComparison.Ordinal),
            "an incomplete run and zero eligible cells are reported explicitly");
        c.Eq(-1L, t.TargetStreak.FirstCrossMs, "zero eligible cells never count as 95%");
    }

    static void StreakDropAndGapRestart(Check c)
    {
        var drop = new LodPercentStreak();
        drop.Note(0, true);
        drop.Note(250, true);
        drop.Note(500, false);
        foreach (long ms in new long[] { 750, 1000, 1250, 1500 }) drop.Note(ms, true);
        c.Eq(0L, drop.FirstCrossMs, "the instantaneous crossing is the first sample at 95%");
        c.Eq(-1L, drop.StreakStartMs, "a drop restarts the one-second check");
        drop.Note(1750, true);
        c.Eq(750L, drop.StreakStartMs, "the held second starts after the drop");
        c.Eq(1, drop.Restarts, "one restart is counted");

        var gap = new LodPercentStreak();
        gap.Note(0, true);
        gap.Note(250, true);
        gap.Note(1000, true);        // 750 ms with nobody looking
        gap.Note(1250, true);
        c.Eq(-1L, gap.StreakStartMs, "a sampling gap restarts the check even at 95%");
        gap.Note(2000 - 0, true);    // 1000 -> 2000 would be a gap too (750 ms)
        c.Eq(-1L, gap.StreakStartMs, "a second gap restarts it again");
        foreach (long ms in new long[] { 2250, 2500, 2750, 3000 }) gap.Note(ms, true);
        c.Eq(2000L, gap.StreakStartMs, "the held second starts at the last restart");

        var t = Started();
        t.Freeze(0, CameraX, CameraZ, 1024, new[] { L0 });
        Sample(t, 0, true, (L0, true, false));
        Sample(t, 250, true);
        Sample(t, 1250, true, (L0, true, false));
        foreach (long tick in new long[] { 1500, 1750, 2000, 2250 }) Sample(t, tick, true, (L0, true, false));
        c.Eq(0L, t.TargetStreak.FirstCrossMs, "target 95% first crossing through the telemetry");
        c.Eq(1250L, t.TargetStreak.StreakStartMs, "target held second after the drop and the gap");
        c.Eq(1, t.MissedSampleGaps, "the 1 s gap is flagged as a missed sample");
        t.Reset();
    }

    static void L0VanillaSplitAndSectors(Check c)
    {
        var t = Started(fullRange: true);
        t.Freeze(0, CameraX, CameraZ, 1024, new[] { L0, L0Neighbour }, vanillaRadiusBlocks: 32);
        c.Eq(3, t.FrozenL0UnderVanillaCells, "three level-0 cell centres lie within 32 blocks");
        c.Eq(5, t.FrozenL0OutsideVanillaCells, "five lie beyond");
        Sample(t, 0, true, (L0, true, false));
        c.Eq(0L, t.L0Under95Ms, "the L0 reserve beneath vanilla reaches 95% with the camera's own section");
        c.Eq(-1L, t.L0Outside95Ms, "near L0 outside vanilla does not, yet");
        c.True(t.WorstSector() >= 0, "a populated sector short of 95% is the worst");
        Sample(t, 250, true, (L0, true, false), (L0Neighbour, true, false));
        c.Eq(250L, t.L0Outside95Ms, "near L0 outside vanilla reaches 95% with the neighbour");
        long[] sectors = t.Sector95Milestones;
        int populated = 0;
        for (int s = 0; s < 8; s++)
        {
            if (t.FrozenSectorCells[s] == 0) continue;
            populated++;
            c.True(sectors[s] >= 0, $"populated sector {s} reached 95% once everything is covered");
        }
        c.True(populated > 0 && t.SectorLastCovered.Sum() == t.FrozenAnyCells,
            "sector coverage sums to the frozen footprint when it is all covered");
        int worst = t.WorstSector();
        c.True(worst >= 0 && sectors[worst] == sectors.Max(), "the worst sector is the last to reach 95%");
        t.Flush(300, "left world");
        c.True(t.TryTakeReport(out _, out string detail)
            && detail.Contains("near L0 outside vanilla 8/5", StringComparison.Ordinal) == false
            && detail.Contains("near L0 outside vanilla 5/5", StringComparison.Ordinal)
            && detail.Contains("L0 reserve beneath vanilla 3/3", StringComparison.Ordinal)
            && detail.Contains("worst sector", StringComparison.Ordinal),
            "near L0, the reserve beneath vanilla and the worst sector are reported");
    }

    static void ScratchBuffersReleasedAndSecondWorld(Check c)
    {
        // Ordinary joins (the default): the dev.17 footprint, everything released at the end.
        var ordinary = Started();
        c.Eq(0L, ordinary.ScratchBytes, "nothing is held before the freeze");
        ordinary.Freeze(0, CameraX, CameraZ, 32768, new[] { L0 }, configuredCapBlocks: 0);
        long light = ordinary.ScratchBytes;
        c.True(ordinary.MeasuredRangeBlocks == 16384 && !ordinary.HasInnerSeries && light > 0 && light < 8L * 1024 * 1024,
            $"an ordinary join stays at the 16,384 cap with no inner series ({light / 1024} KiB)");
        for (long tick = 0; tick <= 1000; tick += 250) Sample(ordinary, tick, false, (L0, true, false));
        c.True(ordinary.Settled && ordinary.ScratchBytes == 0, "settling releases every scratch array");
        c.Eq(4, ordinary.SettledCells, "and the settled figures survive the release");

        // Benchmark joins: the full 32,768 grid, kept and reused by the next join.
        var t = Started(fullRange: true);
        t.Freeze(0, CameraX, CameraZ, 32768, new[] { L0 }, configuredCapBlocks: 0);
        long held = t.ScratchBytes;
        c.True(t.MeasuredRangeBlocks == 32768 && t.HasInnerSeries && t.InnerFrozenAnyCells == 4,
            "a benchmark join measures 32,768 with the 16,384 inner series");
        c.True(held > 16L * 1024 * 1024 && held < 32L * 1024 * 1024,
            $"the full range holds the documented ~21-25 MiB while watched ({held / (1024 * 1024)} MiB)");
        for (long tick = 0; tick <= 1000; tick += 250) Sample(t, tick, false, (L0, true, false));
        c.True(t.Settled && t.ScratchBytes == held, "a settled benchmark join keeps its scratch for the next one");
        c.Eq(4, t.SettledCells, "and still reports its settled figures");
        t.Begin(10_000);
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        t.Freeze(10_000, CameraX + 7.5, CameraZ - 3.25, 32768, new[] { L0 }, configuredCapBlocks: 0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        c.True(t.ScratchBytes == held && allocated < 1024 * 1024,
            $"the next benchmark join reuses the retained arrays ({allocated / 1024} KiB allocated)");
        t.ReleaseScratchBuffers();
        c.Eq(0L, t.ScratchBytes, "ReleaseScratchBuffers drops the retained benchmark arrays");

        var timedOut = Started();
        timedOut.MaxWindowMs = 250;
        timedOut.Freeze(0, CameraX, CameraZ, 4096, new[] { L0 });
        Sample(timedOut, 0, true, (L0, true, false));
        Sample(timedOut, 250, true, (L0, true, false));
        c.True(timedOut.Finished && timedOut.ScratchBytes == 0, "a timeout releases every scratch array");

        var left = Started();
        left.Freeze(0, CameraX, CameraZ, 4096, new[] { L0 });
        left.Flush(10, "left world");
        c.Eq(0L, left.ScratchBytes, "leaving releases every scratch array");

        var reset = Started();
        reset.Freeze(0, CameraX, CameraZ, 4096, new[] { L0 });
        reset.ReleaseScratchBuffers();
        c.Eq(0L, reset.ScratchBytes, "ReleaseScratchBuffers frees the arrays directly");
        reset.Begin(0);
        reset.Freeze(0, CameraX, CameraZ, 4096, new[] { L0 });
        c.True(reset.ScratchBytes > 0, "setup: a fresh freeze holds arrays again");
        reset.Reset();
        c.True(reset.ScratchBytes == 0 && !reset.Started, "a reset releases them too");

        // Second world: Begin forgets the first world's frozen state, range and figures.
        t.Begin(50_000);
        c.True(t.NeedsFreeze && t.ConfiguredCapBlocks == -1 && t.MeasuredRangeBlocks == 0
            && t.FrozenAnyCells == 0 && t.SettledCells == 0 && t.TargetStreak.FirstCrossMs == -1,
            "a second world starts from nothing");
        long other = LodWorld.SectionKey(0, 0, 0);
        t.Freeze(50_000, -20.5, -20.5, 1024, new[] { other }, configuredCapBlocks: 1024);
        c.True(t.FrozenAnyCells == 4 && t.MeasuredRangeBlocks == 1024 && !t.HasInnerSeries,
            "and freezes its own footprint");
        t.Reset();
    }

    static void RendererAndPipelinePins(Check c)
    {
        string renderer = RepoFile("VintageHorizons", "src", "Render", "LodTerrainRenderer.cs");
        c.True(renderer.Contains("LodRadialDemandPlanner.EffectivePlanningRadius(FarViewDistanceCap)", StringComparison.Ordinal)
            && renderer.Contains("configuredCapBlocks: Math.Max(0, FarViewDistanceCap)", StringComparison.Ordinal),
            "the footprint is frozen at the planner's effective radius with the raw cap reported");
        int pendingStop = renderer.IndexOf("worker.PendingMeshes >= maxWorkerMeshBacklog", StringComparison.Ordinal);
        int pendingCount = renderer.IndexOf("ScheduleStopsPendingJobs++;", StringComparison.Ordinal);
        int retainedStop = renderer.IndexOf("if (stoppedByRetainedCap)", StringComparison.Ordinal);
        int retainedCount = renderer.IndexOf("ScheduleStopsRetainedBytes++;", StringComparison.Ordinal);
        c.True(pendingStop >= 0 && pendingCount > pendingStop && retainedStop > pendingCount
            && retainedCount > retainedStop,
            "the combined backlog stop is split into pending-job and retained-byte counters");
        int drawOpaque = renderer.IndexOf("renderPaths.DrawOpaque();", StringComparison.Ordinal);
        int firstDraw = renderer.IndexOf("LoadingTelemetry.NoteFirstDraw(", StringComparison.Ordinal);
        c.True(drawOpaque >= 0 && firstDraw > drawOpaque
            && renderer.Contains("LoadingTelemetry.NoteFirstSelected(loadingNow)", StringComparison.Ordinal),
            "the first draw is noted after the opaque submission, selection separately");
        c.True(renderer.Contains("FrameInstallOverrunSkippedFrames++;", StringComparison.Ordinal),
            "overrun skip-debt frames are counted");

        string pipeline = RepoFile("VintageHorizons", "src", "Lod", "LodPipeline.cs");
        int first = pipeline.IndexOf("NoteInstallTiming(cold, installStarted);", StringComparison.Ordinal);
        int second = first < 0 ? -1 : pipeline.IndexOf("NoteInstallTiming(cold, installStarted);", first + 1, StringComparison.Ordinal);
        c.True(first >= 0 && second > first, "both install paths time cold and warm installs");

        string modSystem = RepoFile("VintageHorizons", "src", "VintageHorizonsModSystem.cs");
        c.True(modSystem.Contains("\"  drains: install({0}) | schedule({1}) | upload({2}) | pubs first={3} replace={4} | \"", StringComparison.Ordinal)
            && modSystem.Contains("BeginJoinTimeline();", StringComparison.Ordinal)
            && modSystem.Contains("joinTimeline.Reset();", StringComparison.Ordinal),
            "the drains line is untouched and the timeline begins with the join and clears on leave");
    }

    static void BusySpansSplitAcrossIntervals(Check c)
    {
        var ledger = new LodWorkerBusyLedger(1);
        c.Eq(0L, ledger.Sample(0, 0, 7).BusyTicks, "an empty window holds nothing");
        ledger.BeginJob(0, 7, 100);
        var a = ledger.Sample(0, 250, 7);
        var b = ledger.Sample(250, 500, 7);
        var d = ledger.Sample(500, 750, 7);
        ledger.EndJob(0, 900);
        var e = ledger.Sample(750, 1000, 7);
        c.Eq(150L, a.BusyTicks, "the first interval holds the job's first 150 ticks");
        c.Eq(250L, b.BusyTicks, "a whole interval inside the job is all busy");
        c.Eq(250L, d.BusyTicks, "so is the next");
        c.Eq(150L, e.BusyTicks, "the last interval holds the job's tail");
        c.Eq(800L, a.BusyTicks + b.BusyTicks + d.BusyTicks + e.BusyTicks,
            "interval busy sums to the job's duration across boundaries");
        c.True(a.ActiveWorkers == 1 && e.ActiveWorkers == 0, "active workers are reported");

        // Two jobs inside one interval, one job across three.
        ledger.BeginJob(0, 7, 1010);
        ledger.EndJob(0, 1050);
        ledger.BeginJob(0, 7, 1100);
        ledger.EndJob(0, 1200);
        ledger.BeginJob(0, 7, 1200);
        long sum = 0;
        sum += ledger.Sample(1000, 1250, 7).BusyTicks;
        sum += ledger.Sample(1250, 1500, 7).BusyTicks;
        ledger.EndJob(0, 1600);
        sum += ledger.Sample(1500, 1750, 7).BusyTicks;
        c.Eq(40L + 100L + 400L, sum, "several jobs: interval busy sums to the job durations");
    }

    static void BusyConcurrentClampAndReadAhead(Check c)
    {
        var ledger = new LodWorkerBusyLedger(3);
        ledger.BeginJob(0, 1, -500);   // started before the window
        ledger.BeginJob(1, 1, 0);
        ledger.BeginJob(2, 1, 0);
        var full = ledger.Sample(0, 250, 1);
        c.Eq(750L, full.BusyTicks, "three active workers fill the window, never beyond window x workers");
        c.Eq(3, full.ActiveWorkers, "all three are active");
        c.True(full.BusyTicks <= full.WindowTicks * ledger.Workers, "busy is clamped to capacity");

        // Cancellation is just an early end: its spans count up to the end, then nothing.
        var cancel = new LodWorkerBusyLedger(1);
        cancel.BeginJob(0, 3, 50);
        cancel.BeginCave(0, 60);
        cancel.EndJob(0, 70);
        var cancelled = cancel.Sample(0, 250, 3);
        c.True(cancelled.MeshTicks == 10 && cancelled.CaveTicks == 10 && cancelled.ActiveWorkers == 0,
            "a job cancelled inside its cave phase counts 10 mesh and 10 cave ticks once");
        c.Eq(0L, cancel.Sample(250, 500, 3).BusyTicks, "and nothing afterwards");

        // More spans than the ring holds between samples: the oldest are lost, never double-counted.
        var ring = new LodWorkerBusyLedger(1);
        int jobs = LodWorkerBusyLedger.SpansPerWorker + 10;
        for (int j = 0; j < jobs; j++)
        {
            ring.BeginJob(0, 5, j * 2L);
            ring.EndJob(0, j * 2L + 1);
        }
        c.Eq((long)LodWorkerBusyLedger.SpansPerWorker, ring.Sample(0, 10_000, 5).BusyTicks,
            "an overflowing ring undercounts to its capacity");
    }

    // Linear in ms, so differences of converted times are exact.
    static long Ms(long ms) => ms * Math.Max(1, Stopwatch.Frequency / 1000);

    /// <summary>Review fix: a job that ends before a late poll is still split at the window boundary.</summary>
    static void BusyJobFinishedBeforeLatePoll(Check c)
    {
        var ledger = new LodWorkerBusyLedger(1);
        ledger.BeginJob(0, 2, Ms(490));
        ledger.EndJob(0, Ms(600));                 // finished before the 500 ms poll ran
        var first = ledger.Sample(0, Ms(500), 2);
        var second = ledger.Sample(Ms(500), Ms(750), 2);
        c.Eq(Ms(10), first.BusyTicks, "[0, 500] holds the job's first 10 ms, not all 110");
        c.Eq(Ms(100), second.BusyTicks, "[500, 750] holds the remaining 100 ms, not 0");
        c.True(first.CaveTicks == 0 && second.CaveTicks == 0, "a job without a cave phase has no cave time");
    }

    /// <summary>Review fix: cave time is recorded as its own spans and split across the boundary.</summary>
    static void BusyCavePhaseAcrossBoundary(Check c)
    {
        var ledger = new LodWorkerBusyLedger(1);
        ledger.BeginJob(0, 4, Ms(480));            // mesh 480..510
        ledger.BeginCave(0, Ms(510));              // cave 510..560
        ledger.EndCave(0, Ms(560));                // mesh 560..600
        ledger.EndJob(0, Ms(600));
        var first = ledger.Sample(0, Ms(500), 4);
        var second = ledger.Sample(Ms(500), Ms(750), 4);
        c.True(first.MeshTicks == Ms(20) && first.CaveTicks == 0,
            "[0, 500]: 20 ms of mesh and no cave");
        c.True(second.MeshTicks == Ms(10) + Ms(40) && second.CaveTicks == Ms(50),
            "[500, 750]: 50 ms of mesh (10 + 40) and exactly 50 ms of cave");
        c.Eq(Ms(120), first.BusyTicks + second.BusyTicks, "together they are the whole 120 ms job");

        // Sampled while the cave phase is still active.
        var live = new LodWorkerBusyLedger(1);
        live.BeginJob(0, 4, Ms(480));
        live.BeginCave(0, Ms(510));
        var mid = live.Sample(Ms(500), Ms(530), 4);
        c.True(mid.MeshTicks == Ms(10) && mid.CaveTicks == Ms(20) && mid.ActiveWorkers == 1,
            "an active cave span counts as cave up to the window end");

        string mesher = RepoFile("VintageHorizons", "src", "Lod", "LodMesher.cs");
        int begin = mesher.IndexOf("LodWorker.BeginCurrentJobCave(", StringComparison.Ordinal);
        int fin = begin < 0 ? -1 : mesher.IndexOf("finally", begin, StringComparison.Ordinal);
        int end = fin < 0 ? -1 : mesher.IndexOf("LodWorker.EndCurrentJobCave(", fin, StringComparison.Ordinal);
        c.True(begin >= 0 && fin > begin && end > fin,
            "the mesher returns the span to mesh in a finally, even if cave culling throws");
    }

    /// <summary>Review fix: a slot held by its writer is skipped after a bounded retry, never spun on.</summary>
    static void BusyBoundedSeqlockRead(Check c)
    {
        var ledger = new LodWorkerBusyLedger(2);
        ledger.BeginJob(0, 1, 0);
        ledger.BeginJob(1, 1, 0);
        ledger.HoldWriteForTest(1);                // the writer of worker 1 is mid-update
        var held = ledger.Sample(0, 100, 1);
        c.True(held.SkippedWorkers == 1 && held.BusyTicks == 100 && held.ActiveWorkers == 1,
            "the held worker is skipped and the readable one is still counted");
        ledger.HoldWriteForTest(1);                // the write completes
        var free = ledger.Sample(100, 200, 1);
        c.True(free.SkippedWorkers == 0 && free.BusyTicks == 200, "once released both are read");
    }

    static void BusyEpochResetAndLateCompletion(Check c)
    {
        var ledger = new LodWorkerBusyLedger(1);
        ledger.BeginJob(0, 1, 0);                  // old world's job, still running
        var reset = ledger.Sample(0, 100, 2);      // the world changed
        c.True(reset.BusyTicks == 0 && reset.ActiveWorkers == 0,
            "a new epoch ignores the old world's active job");
        ledger.EndJob(0, 300);                     // late completion of the old job
        c.Eq(0L, ledger.Sample(100, 400, 2).BusyTicks, "a late completion from the old world is not counted");
        ledger.BeginJob(0, 2, 400);
        ledger.EndJob(0, 600);
        c.Eq(200L, ledger.Sample(400, 700, 2).BusyTicks, "the new world's own job is counted");
        ledger.BeginJob(0, 1, 700);                // a stray older-epoch job after the new one
        ledger.EndJob(0, 900);
        c.Eq(0L, ledger.Sample(700, 1000, 2).BusyTicks, "an older epoch's span never joins the newer total");
    }

    /// <summary>Review fix: per-epoch counters are fresh objects, so no interleaving loses or leaks a count.</summary>
    static void WorkerEpochCounterInterleavings(Check c)
    {
        using var worker = new LodWorker(job => new MeshResult
        {
            WorldEpoch = job.WorldEpoch, Key = job.Key, JobId = job.JobId,
            Xyz = Array.Empty<float>(), Rgba = Array.Empty<byte>(), Indices = Array.Empty<int>(),
        }, meshThreadCount: 1);

        // (a) An old job captures epoch N's counters and passes the epoch check; the epoch resets
        // to N+1; the old job then records its completion.
        WorkerEpochCounters oldCounters = worker.BeginTelemetryEpoch(5);
        WorkerEpochCounters captured = worker.CurrentEpochCounters;
        c.True(ReferenceEquals(oldCounters, captured) && captured.Epoch == 5, "setup: the job captured epoch 5's counters");
        WorkerEpochCounters fresh = worker.BeginTelemetryEpoch(6);
        worker.RecordCompletion(captured, 5, 0, replacement: false, cancelled: false, failed: false);
        c.True(!ReferenceEquals(fresh, captured) && fresh.Epoch == 6, "a reset publishes a new object");
        c.True(fresh.Unique == 0 && fresh.Replacement == 0 && fresh.CompletionsByLevel.Sum() == 0,
            "the old job's completion never reaches epoch N+1's counters");
        var afterReset = worker.SampleWorkerBusy(0, 0, 6);
        c.True(afterReset.UniqueBuilds == 0 && afterReset.CompletionsByLevel.Sum() == 0,
            "and the N+1 sample reports nothing from it");
        worker.RecordCompletion(fresh, 5, 0, replacement: false, cancelled: false, failed: false);
        c.True(fresh.Unique == 0 && worker.SampleWorkerBusy(0, 0, 6).LateEpochCompletions == 1,
            "an old job that captured the new object is a late completion, the new counts untouched");

        // (b) Epoch N+1 is published, then a new job records a completion: no later read erases it.
        WorkerEpochCounters published = worker.BeginTelemetryEpoch(7);
        worker.SampleWorkerBusy(0, 0, 7);
        worker.RecordCompletion(worker.CurrentEpochCounters, 7, 2, replacement: false, cancelled: false, failed: false);
        var read = worker.SampleWorkerBusy(0, 0, 7);
        c.True(read.UniqueBuilds == 1 && read.CompletionsByLevel[2] == 1, "the new epoch's completion is reported");
        worker.SampleWorkerBusy(0, 0, 7);
        c.True(ReferenceEquals(published, worker.BeginTelemetryEpoch(7)) && published.Unique == 1
            && published.CompletionsByLevel[2] == 1,
            "later reads and a repeated publish of the same epoch never zero it");
    }

    /// <summary>Review fix: the first-draw clock needs a submitted batch, not a non-empty draw list.</summary>
    static void FirstDrawNeedsSubmittedBatch(Check c)
    {
        var t = Started(1000);
        t.NoteFirstSelected(1100);
        t.NoteFirstDraw(1150, submittedBatches: 0);    // opaque pass: water-only frame, nothing submitted
        t.NoteFirstDraw(1160, submittedBatches: 0);    // water pass: nothing submitted either
        c.Eq(100L, t.FirstSelectedMs, "selection is recorded on its own");
        c.Eq(-1L, t.FirstDrawMs, "a frame with no submitted batch is not the first draw");
        t.NoteFirstDraw(1300, submittedBatches: 0);
        t.NoteFirstDraw(1310, submittedBatches: 2);    // the first water batch actually submitted
        c.Eq(310L, t.FirstDrawMs, "the first draw is the first submitted batch");
        t.NoteFirstDraw(1400, submittedBatches: 5);
        c.Eq(310L, t.FirstDrawMs, "and it is recorded once");

        string renderer = RepoFile("VintageHorizons", "src", "Render", "LodTerrainRenderer.cs");
        c.True(renderer.Contains("LoadingTelemetry.NoteFirstDraw(Environment.TickCount64, LastIndirectBatches)", StringComparison.Ordinal)
            && renderer.Contains("(int)(WaterDrawCalls - waterBatchesBefore)", StringComparison.Ordinal)
            && !renderer.Contains("drawList.Count > 0 && !LoadingTelemetry.Finished", StringComparison.Ordinal),
            "the renderer notes the first draw from submitted opaque and water batches only");
    }

    /// <summary>Review fix: full-range telemetry is benchmark-only, off by default.</summary>
    static void FullRangeTelemetryGate(Check c)
    {
        c.Eq("VINTAGEHORIZONS_FULL_JOIN_TELEMETRY", LodLoadingTelemetry.FullRangeEnvironmentVariable,
            "the benchmark switch is the documented environment variable");
        string? previous = Environment.GetEnvironmentVariable(LodLoadingTelemetry.FullRangeEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(LodLoadingTelemetry.FullRangeEnvironmentVariable, null);
            c.False(LodLoadingTelemetry.FullRangeFromEnvironment(), "unset: off");
            Environment.SetEnvironmentVariable(LodLoadingTelemetry.FullRangeEnvironmentVariable, "0");
            c.False(LodLoadingTelemetry.FullRangeFromEnvironment(), "0: off");
            Environment.SetEnvironmentVariable(LodLoadingTelemetry.FullRangeEnvironmentVariable, "1");
            c.True(LodLoadingTelemetry.FullRangeFromEnvironment(), "1: on");
        }
        finally
        {
            Environment.SetEnvironmentVariable(LodLoadingTelemetry.FullRangeEnvironmentVariable, previous);
        }

        var off = new LodLoadingTelemetry();
        c.False(off.FullRangeTelemetry, "a plain telemetry is off");
        off.Begin(0);
        off.Freeze(0, CameraX, CameraZ, 32768, new[] { L0 }, configuredCapBlocks: 0);
        c.True(off.MeasuredRangeBlocks == 16384 && !off.HasInnerSeries && off.ScratchBytes < 8L * 1024 * 1024,
            "off: a 32,768 request is held to the lightweight 16,384 grid with no inner series");
        off.Reset();

        var on = new LodLoadingTelemetry(fullRangeTelemetry: true);
        on.Begin(0);
        on.Freeze(0, CameraX, CameraZ, 32768, new[] { L0 }, configuredCapBlocks: 0);
        c.True(on.MeasuredRangeBlocks == 32768 && on.HasInnerSeries && on.ScratchBytes > 16L * 1024 * 1024,
            "on: the full 32,768 grid and the 16,384 inner series");
        on.ReleaseScratchBuffers();

        string renderer = RepoFile("VintageHorizons", "src", "Render", "LodTerrainRenderer.cs");
        c.True(renderer.Contains("new(fullRangeTelemetry: LodLoadingTelemetry.FullRangeFromEnvironment())", StringComparison.Ordinal)
            && renderer.Contains("FarViewDistanceCap > 0 ? FarViewDistanceCap : LodLoadingTelemetry.DefaultRangeBlocks", StringComparison.Ordinal),
            "the renderer reads the switch and keeps the dev.17 footprint when it is off");
        string modSystem = RepoFile("VintageHorizons", "src", "VintageHorizonsModSystem.cs");
        c.True(modSystem.Contains("pipeline.Worker?.SampleWorkerBusy(windowStartTicks, nowTicks, pipeline.WorldEpoch)", StringComparison.Ordinal),
            "the timeline samples workers over [previous sample, now], null-safely");
    }

    static void WorkerCompletionCounters(Check c)
    {
        SectionSnapshot snapshot = SectionSnapshot.Of(Fixtures.SolidSection(), includeTextureSlots: false);
        long l2Key = LodWorld.SectionKey(2, 10, 10);
        MeshJob Job(long id, long key, long epoch = 7, bool replacement = false, bool cancelled = false)
        {
            var cancellation = new MeshCancellation();
            if (cancelled) cancellation.MarkSuperseded();
            return new MeshJob
            {
                WorldEpoch = epoch, Key = key, JobId = id, Self = snapshot, Neighbors = new SectionSnapshot?[8],
                EstimatedRetainedBytes = 100, IsReplacement = replacement, Cancellation = cancellation,
            };
        }
        using var worker = new LodWorker(job => job.JobId == 99
            ? throw new InvalidOperationException("fixture failure")
            : new MeshResult
            {
                WorldEpoch = job.WorldEpoch, Key = job.Key, JobId = job.JobId,
                Xyz = Array.Empty<float>(), Rgba = Array.Empty<byte>(), Indices = Array.Empty<int>(),
            }, meshThreadCount: 1);
        long start = Stopwatch.GetTimestamp();
        var baseline = worker.SampleWorkerBusy(start, start, 7);
        c.Eq(0L, baseline.BusyTicks, "the worker's first sample for an epoch is the baseline");

        worker.EnqueueMesh(Job(1, L0));
        worker.EnqueueMesh(Job(2, l2Key, replacement: true));
        worker.EnqueueMesh(Job(3, L0, cancelled: true));
        worker.EnqueueMesh(Job(99, L0));
        worker.EnqueueMesh(Job(5, L0, epoch: 6));
        if (!SpinWait.SpinUntil(() => worker.PendingMeshResults == 5 && worker.ActiveOrQueuedMeshes == 0, 5000))
            throw new TimeoutException("worker fixture did not finish");
        long now = Stopwatch.GetTimestamp();
        var sample = worker.SampleWorkerBusy(start, now, 7);
        c.Eq(1, sample.UniqueBuilds, "one unique build");
        c.Eq(1, sample.ReplacementBuilds, "one replacement build");
        c.Eq(1, sample.Cancellations, "one cancellation");
        c.Eq(1, sample.Failures, "one failure");
        c.Eq(1, sample.LateEpochCompletions, "one late completion from another epoch, kept apart");
        c.True(sample.CompletionsByLevel[0] == 1 && sample.CompletionsByLevel[2] == 1
            && sample.CompletionsByLevel.Sum() == 2, "completions are counted by level");
        c.True(sample.BusyTicks >= 0 && sample.BusyTicks <= sample.WindowTicks * sample.Workers,
            "busy time stays within window x workers");
        c.True(sample.HighWaterBytes >= 100, "the queued snapshot bytes reach the high-water mark");
        var next = worker.SampleWorkerBusy(now, Stopwatch.GetTimestamp(), 7);
        c.True(next.UniqueBuilds == 0 && next.Cancellations == 0, "counts are per interval");
        while (worker.TryTakeMeshResult(out MeshResult? r)) worker.ReleaseMeshResult(r);
    }

    static void JoinTimelineArithmetic(Check c)
    {
        long f = Stopwatch.Frequency;
        LodWorkerBusySample Workers(long busyMs) => new(
            f / 4, busyMs * f / 1000, 0, 1, 2, new[] { 1, 0, 0, 0, 0, 0, 0 }, 1, 0, 0, 0, 0, 1024, 3, 40);
        LodJoinTimelineInput Input(long ms, long busyMs, long coldItems, long coldMs, long warmItems,
            long pendingStops, long retainedStops, long skips, int pendingResults) => new(
            ms, Workers(busyMs),
            new LodInstallTotals(coldItems, coldMs * f / 1000, warmItems, warmItems * f / 1000, 0, 0),
            pendingStops, retainedStops, skips, 0, 0, 0, pendingResults, 0, 10, 20, 5, 10);

        var timeline = new LodJoinTimeline();
        c.False(timeline.ShouldSample(0), "nothing samples before a join begins");
        timeline.Begin();
        c.True(timeline.ShouldSample(0), "the first sample is due at once");
        timeline.Add(Input(0, 0, 10, 50, 10, 100, 100, 7, 0));   // baseline: totals only
        c.Eq(0, timeline.SampleCount, "the baseline is not a sample");
        c.False(timeline.ShouldSample(200), "quiet between beats");
        timeline.Add(Input(250, 125, 12, 54, 15, 103, 101, 9, 3));
        c.Eq(1, timeline.SampleCount, "one interval recorded");
        c.Eq(2L, timeline.ColdInstallItems, "cold installs are the difference of the totals");
        c.Eq(5L, timeline.WarmInstallItems, "warm installs likewise");
        c.True(Math.Abs(timeline.ColdInstallMs - 4.0) < 0.01 && Math.Abs(timeline.WarmInstallMs - 5.0) < 0.01,
            "cold and warm install time are separated");
        c.True(Math.Abs(timeline.IdleWhileInstallsQueuedMs - 375.0) < 0.5,
            "idle capacity (2 x 250 - 125 ms) counts while decoded sections wait");
        timeline.Add(Input(500, 500, 12, 54, 15, 103, 101, 9, 3));
        c.True(Math.Abs(timeline.IdleWhileInstallsQueuedMs - 375.0) < 0.5,
            "fully busy workers add no idle time even with installs queued");
        timeline.Add(Input(750, 0, 12, 54, 15, 103, 101, 9, 0));
        c.True(Math.Abs(timeline.IdleWhileInstallsQueuedMs - 375.0) < 0.5,
            "idle workers with nothing queued are not waiting on installs");

        List<string> lines = timeline.Flush("settled");
        c.Eq(4, lines.Count, "three samples and one summary");
        c.True(lines.All(l => l.StartsWith(LodJoinTimeline.LinePrefix, StringComparison.Ordinal)),
            "every line carries the dedicated join-timeline prefix");
        c.True(lines[0].Contains("sched stops pending-job 3 retained-bytes 1", StringComparison.Ordinal)
            && lines[0].Contains("install cold 2/", StringComparison.Ordinal)
            && lines[0].Contains("overrun skips 2", StringComparison.Ordinal)
            && lines[0].Contains("built L0-L6 1/0/0/0/0/0/0", StringComparison.Ordinal),
            "a sample line shows the stop split, cold installs, skip debt and completions by level");
        c.True(lines[^1].Contains("summary (settled): 3 samples", StringComparison.Ordinal),
            "the summary names its reason and sample count");
        c.True(!timeline.Active && timeline.SampleCount == 0 && timeline.Flush("again").Count == 0,
            "a flushed timeline is cleared and reports once");

        timeline.Begin();
        for (int i = 0; i <= LodJoinTimeline.MaxSamples + 20; i++)
            timeline.Add(Input(i * 250L, 100, 0, 0, 0, 0, 0, 0, 0));
        c.True(timeline.SampleCount == LodJoinTimeline.MaxSamples && timeline.Truncated && !timeline.Active,
            "the timeline is capped at 160 samples (40 s)");
        timeline.Reset();
        c.True(timeline.SampleCount == 0 && !timeline.Active, "a world reset clears it");
    }

    static LodLoadingTelemetry Started(long beginTick = 0, bool fullRange = false)
    {
        var telemetry = new LodLoadingTelemetry(fullRange);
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
        t.NoteFirstDraw(3100, submittedBatches: 1);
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
