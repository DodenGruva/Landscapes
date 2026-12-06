using VintageHorizons.Net;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VintageHorizons.Checks;

/// <summary>
/// Stage B (server-side snow refresh scheduling and admission) and Stage C (client-side
/// shader-driven seasonal snow accumulation, snowable-surface tagging, incremental budgeted
/// publication, and local freshness holds with immediate calendar-jump flip).
/// </summary>
public static class SnowSeasonChecks
{
    public static void Run(Check c)
    {
        StageB_DormantRegionPriority(c);
        StageB_FrontierStarvationAndUnloadRecovery(c);
        StageB_PendingColumnPriorityAndAging(c);
        StageB_SweepWiring(c);
        StageC_PackedSnowableBit(c);
        StageC_BlockPolicyAndMesher(c);
        StageC_SnowFieldFormulaBudgetAndFailureRecovery(c);
        StageC_SeenDaysFreshnessAndForeignInvalidation(c);
        StageC_ShaderAndRendererWiring(c);
    }

    static void StageB_DormantRegionPriority(Check c)
    {
        const int cpr = 16;
        var sched = new LodSnowRefreshScheduler();
        int[] rxs = { 10, 1, 19, 5, -1 };
        foreach (int rx in rxs)
            sched.Add(rx * cpr + 8, 8, cpr);

        long RKey(int rx, int rz) => LodColumnMap.Key(rx, rz);

        var players = new (int Cx, int Cz)[] { (8, 8), (20 * cpr + 8, 8) };
        var loaded = new HashSet<long>();
        int safety = 0;

        c.Eq(DormantPickResult.Picked, sched.TryPickDormantRegion(players,
            k => loaded.Contains(k),
            (_, _) => { safety++; return true; },
            null, maxSafetyChecks: 16, nowMs: 1000, wakePendingTimeoutMs: 60_000,
            out long pick1, out _, out _),
            "picks a dormant region when unloaded candidates exist");
        long expectedTie1 = Math.Min(RKey(-1, 0), Math.Min(RKey(1, 0), RKey(19, 0)));
        c.Eq(expectedTie1, pick1, "equidistant nearest regions break ties deterministically by regionKey");
        c.Eq(1, safety, "canary eligibility runs only until the first accepted winner");

        // Mark winner caught up -> advances round so remaining round-0 nearest regions come first.
        sched.MarkRegionWoken(pick1);
        c.Eq(DormantPickResult.Picked, sched.TryPickDormantRegion(players,
            k => loaded.Contains(k), (_, _) => true, null, 16, 1000, 60_000,
            out long pick2, out _, out _),
            "second wake picks the next round-0 nearest region");
        c.True(pick2 != pick1 && (pick2 == RKey(-1, 0) || pick2 == RKey(1, 0) || pick2 == RKey(19, 0)),
            "woken region advances round so remaining round-0 nearest regions run first");

        // Bump priority round (calendar jump): previously woken regions return to equal round-0 footing.
        sched.MarkRegionWoken(pick2);
        sched.BeginPriorityRound();
        c.Eq(DormantPickResult.Picked, sched.TryPickDormantRegion(players,
            k => loaded.Contains(k), (_, _) => true, null, 16, 2000, 60_000,
            out long pickAfterJump, out _, out _),
            "after BeginPriorityRound, nearest regions compete on equal round-0 footing again");
        c.Eq(expectedTie1, pickAfterJump, "post-jump wake restarts nearest to players");

        // Loaded regions are excluded and reported via onLoadedRegion.
        var reportedLoaded = new HashSet<long>();
        foreach (int rx in rxs) loaded.Add(RKey(rx, 0));
        c.Eq(DormantPickResult.NoEligibleRegions, sched.TryPickDormantRegion(players,
            k => loaded.Contains(k), (_, _) => true, k => reportedLoaded.Add(k), 16, 2000, 60_000,
            out _, out _, out _),
            "returns NoEligibleRegions when all regions are already loaded");
        c.Eq(rxs.Length, reportedLoaded.Count, "reports every loaded region so weather polls still run");
    }

    static void StageB_FrontierStarvationAndUnloadRecovery(Check c)
    {
        // Opus #4 + Sol #1: Region A (nearest) has 100 unsafe candidates; Region B (farther) has 1 safe candidate.
        // With maxSafetyChecks=64: call 1 scans 64 (BudgetExhausted), call 2 scans remaining 36 of A
        // (100 total, NEVER repeating checked candidates!) and IMMEDIATELY picks B!
        const int cpr = 16;
        var sched = new LodSnowRefreshScheduler();
        for (int i = 0; i < 100; i++)
            sched.Add(i % cpr, i / cpr, cpr); // region (0, 0): 100 unsafe candidates
        sched.Add(2 * cpr + 5, 5, cpr);       // region (2, 0): 1 safe candidate

        var players = new (int Cx, int Cz)[] { (0, 0) };
        int checks = 0;
        bool IsSafe(int cx, int cz)
        {
            checks++;
            return cx >= 2 * cpr;
        }

        c.Eq(DormantPickResult.BudgetExhausted, sched.TryPickDormantRegion(
            players, _ => false, IsSafe, null, maxSafetyChecks: 64, nowMs: 1000, wakePendingTimeoutMs: 60_000,
            out _, out _, out _),
            "call 1 stops cleanly at maxSafetyChecks=64 and signals BudgetExhausted");
        c.Eq(64, checks, "call 1 performs exactly 64 checks");

        c.Eq(DormantPickResult.Picked, sched.TryPickDormantRegion(
            players, _ => false, IsSafe, null, maxSafetyChecks: 64, nowMs: 1050, wakePendingTimeoutMs: 60_000,
            out long pickedB, out int bx, out _),
            "call 2 resumes from saved cursor, advances frontier region A, and picks safe region B");
        c.Eq(LodColumnMap.Key(2, 0), pickedB, "region B is woken within 2 polls");
        c.Eq(2 * cpr + 5, bx, "returns region B's safe canary column");
        c.Eq(101, checks, "never repeats the first 64 rejected checks (100 unsafe in A + 1 safe in B = 101)");

        // Sol #1: Full Requested -> Resident -> unload-mid-catchup -> timeout -> CaughtUp lifecycle!
        // While Requested (async load in flight, GetMapRegion still null): PollInFlightWakes neither
        // drops the wake nor mistakes it for an unload; once resident, it queues the weather poll!
        var residentSet = new HashSet<long>();
        var polledRegions = new List<long>();
        int retries = 0;
        sched.PollInFlightWakes(nowMs: 1150, loadTimeoutMs: 15_000,
            k => residentSet.Contains(k), polledRegions.Add, () => retries++);
        c.Eq(0, polledRegions.Count, "in-flight Requested canary does not queue weather poll before region is resident");
        c.Eq(0, retries, "in-flight Requested canary is not mistaken for an unload before timeout");

        // Region B becomes resident -> transitions Requested -> Resident and queues weather poll!
        residentSet.Add(pickedB);
        sched.PollInFlightWakes(nowMs: 1200, loadTimeoutMs: 15_000,
            k => residentSet.Contains(k), polledRegions.Add, () => retries++);
        c.True(polledRegions.Count == 1 && polledRegions[0] == pickedB && sched.IsWakeResident(pickedB),
            "when Requested canary becomes resident, PollInFlightWakes transitions to Resident and queues poll");

        // Region B unloads BEFORE finishing >480h catch-up -> enters cooldown in round 0 and arms retry!
        residentSet.Remove(pickedB);
        sched.PollInFlightWakes(nowMs: 1300, loadTimeoutMs: 15_000,
            k => residentSet.Contains(k), polledRegions.Add, () => retries++);
        c.False(sched.IsWakeResident(pickedB), "unloading mid-catchup clears Resident state");
        c.Eq(1, retries, "unloading mid-catchup re-arms retry");
        long afterCooldown = 1300 + LodSnowRefreshScheduler.WakeFailureCooldownMs + 1;
        c.Eq(DormantPickResult.Picked, sched.TryPickDormantRegion(
            players, _ => false, IsSafe, null, maxSafetyChecks: 64, nowMs: afterCooldown, wakePendingTimeoutMs: 60_000,
            out long repickedB, out _, out _),
            "after cooldown expires, unloaded region B stays in round 0 and re-wakes ahead of round-1 frontier region A");
        c.Eq(pickedB, repickedB, "re-wakes region B");

        // Timeout if async load never materializes: returns to Idle, sets cooldown, and arms retry.
        sched.PollInFlightWakes(nowMs: afterCooldown + 15_001, loadTimeoutMs: 15_000,
            _ => false, polledRegions.Add, () => retries++);
        c.Eq(2, retries, "timed-out Requested canary returns to Idle and arms retry");

        // Opus #2 + Sol #2: Two safe regions A (nearest) and B (farther). If A repeatedly times out,
        // cooldown immediately lets B wake on the very next poll, and 3 timeouts advance A's round!
        var fair = new LodSnowRefreshScheduler();
        fair.Add(0, 0, cpr);         // Region A (0,0) - nearest
        fair.Add(2 * cpr, 0, cpr);   // Region B (2,0) - farther
        long keyA = LodColumnMap.Key(0, 0), keyB = LodColumnMap.Key(2, 0);
        long tMs = 10_000;
        // Attempt 1: picks A, A times out -> cooldown lets B wake immediately!
        c.Eq(DormantPickResult.Picked, fair.TryPickDormantRegion(players, _ => false, (_, _) => true, null, 64, tMs, 60_000, out long p1, out _, out _), "fair pick 1");
        c.Eq(keyA, p1, "nearest safe region A is tried first");
        tMs += 15_001;
        fair.PollInFlightWakes(tMs, 15_000, _ => false, _ => { }, () => { });
        c.Eq(DormantPickResult.Picked, fair.TryPickDormantRegion(players, _ => false, (_, _) => true, null, 64, tMs + 100, 60_000, out long p2, out _, out _), "Sol #2: cooldown lets safe region B wake immediately after A fails");
        c.Eq(keyB, p2, "region B wakes instead of A monopolizing the round");
        fair.ClearRegionWakePending(keyB, tMs + 100); // release B's pending wake, then advance past cooldowns
        // Exhaust A's remaining 2 retries (total 3 = MaxWakeRetriesPerRound) -> A advances to round 1!
        var fairCap = new LodSnowRefreshScheduler();
        fairCap.Add(0, 0, cpr);
        fairCap.Add(2 * cpr, 0, cpr);
        long tc = 10_000;
        for (int attempt = 0; attempt < LodSnowRefreshScheduler.MaxWakeRetriesPerRound; attempt++)
        {
            c.Eq(DormantPickResult.Picked, fairCap.TryPickDormantRegion(players, _ => false, (_, _) => true, null, 64, tc, 60_000, out long pa, out _, out _), $"retry cap attempt {attempt + 1}");
            c.Eq(keyA, pa, $"attempt {attempt + 1} tries A after cooldown");
            tc += 15_001;
            fairCap.PollInFlightWakes(tc, 15_000, _ => false, _ => { }, () => { });
            tc += LodSnowRefreshScheduler.WakeFailureCooldownMs + 1;
        }
        c.Eq(DormantPickResult.Picked, fairCap.TryPickDormantRegion(players, _ => false, (_, _) => true, null, 64, tc, 60_000, out long afterCap, out _, out _),
            "Opus #2: after 3 timeouts A advances round so B wakes even after cooldown expires");
        c.Eq(keyB, afterCap, "region B wakes ahead of round-1 region A");

        // Opus #3 + Sol #4: Even when B is already loaded, A's 3rd timeout STILL enforces cooldown
        // on the same tick instead of spinning immediately in round 1!
        var singleFail = new LodSnowRefreshScheduler();
        singleFail.Add(0, 0, cpr);
        long ts = 10_000;
        for (int attempt = 0; attempt < LodSnowRefreshScheduler.MaxWakeRetriesPerRound; attempt++)
        {
            c.Eq(DormantPickResult.Picked, singleFail.TryPickDormantRegion(players, _ => false, (_, _) => true, null, 64, ts, 60_000, out _, out _, out _), $"single-region attempt {attempt + 1}");
            ts += 15_001;
            singleFail.PollInFlightWakes(ts, 15_000, _ => false, _ => { }, () => { });
            if (attempt + 1 < LodSnowRefreshScheduler.MaxWakeRetriesPerRound)
                ts += LodSnowRefreshScheduler.WakeFailureCooldownMs + 1;
        }
        c.Eq(DormantPickResult.NoEligibleRegions, singleFail.TryPickDormantRegion(players, _ => false, (_, _) => true, null, 64, ts, 60_000, out _, out _, out _),
            "Sol #4 / Opus #3: 3rd timeout retains cooldown on the same tick even with no other round-0 regions");
        c.Eq(DormantPickResult.Picked, singleFail.TryPickDormantRegion(players, _ => false, (_, _) => true, null, 64, ts + LodSnowRefreshScheduler.WakeFailureCooldownMs + 1, 60_000, out _, out _, out _),
            "and becomes eligible again once cooldown expires");

        // Opus #6: Routine MarkRegionCaughtUp on an Idle (already-loaded) region does NOT inflate WakeRound!
        c.False(sched.MarkRegionCaughtUp(pickedB), "MarkRegionCaughtUp ignores Idle regions");
    }

    static void StageB_PendingColumnPriorityAndAging(Check c)
    {
        const int cpr = 16;
        var sched = new LodSnowRefreshScheduler();
        sched.Add(160, 0, cpr);
        sched.Add(161, 0, cpr);
        for (int i = 0; i < 12; i++) sched.Add(i, 0, cpr);

        c.Eq(2, sched.Signal(10, 0, EnumLodSnowChange.Accumulating), "far region queues 2 columns");
        c.Eq(12, sched.Signal(0, 0, EnumLodSnowChange.Accumulating), "near region queues 12 columns");
        c.Eq(14, sched.Pending, "tracks total queued columns across region buckets");
        c.Eq(2, sched.RegionCount, "groups columns into per-region buckets");

        var players = new (int Cx, int Cz)[] { (0, 0) };
        int farServedAt = -1;
        for (int step = 1; step <= 10; step++)
        {
            c.True(sched.TryNextNearest(players, maxDiscards: 32, out int cx, out _, out var chg),
                $"step {step} dequeues a column");
            c.Eq(EnumLodSnowChange.Accumulating, chg, "preserves snow change direction");
            if (step <= 8)
                c.True(cx < 16, $"step {step} prioritizes near player's region over older far region");
            else if (cx >= 160 && farServedAt < 0)
                farServedAt = step;
        }
        c.Eq(9, farServedAt, "aging guard serves oldest far region after every 8 near dequeues so it never starves");

        // Bounded maxDiscards stops scanning when ineligible entries exceed cap.
        var discardSched = new LodSnowRefreshScheduler();
        for (int i = 0; i < 10; i++)
        {
            discardSched.Add(i, 0, cpr);
            discardSched.Observe(i, 0, observedColumns: 100, coveredColumns: 0);
        }
        discardSched.Signal(0, 0, EnumLodSnowChange.Accumulating);
        for (int i = 0; i < 10; i++)
            discardSched.Observe(i, 0, observedColumns: 100, coveredColumns: 100);
        c.False(discardSched.TryNextNearest(players, maxDiscards: 3, out _, out _, out _),
            "stops scanning once ineligible discards hit maxDiscards");
        c.Eq(7, discardSched.Pending, "leaves remaining entries for later ticks rather than stalling one tick");

        // With no players online, FIFO order within a bucket is preserved across Signal calls.
        var fifo = new LodSnowRefreshScheduler();
        fifo.Add(1, 0, cpr);
        fifo.Add(2, 0, cpr);
        fifo.Add(3, 0, cpr);
        fifo.Signal(0, 0, EnumLodSnowChange.Accumulating);
        var order = new List<int>();
        while (fifo.TryNext(out int cx, out _, out _)) order.Add(cx);
        c.True(order.SequenceEqual(new[] { 1, 2, 3 }),
            "no-player fallback preserves FIFO column order");
    }

    static void StageB_SweepWiring(Check c)
    {
        string sweep = ReadSrc("Net", "LodSavegameSweep.cs");
        c.True(sweep.Contains("void SpendSnowRefreshAllowance(int count, bool playerHeld)", StringComparison.Ordinal)
            && sweep.Contains("floorAllowance.Spend(count);", StringComparison.Ordinal)
            && sweep.Contains("refreshAllowance.Spend(count);", StringComparison.Ordinal),
            "Stage B: shared SpendSnowRefreshAllowance charges floorAllowance even when playerHeld");
        c.True(sweep.Contains("if (SnowRefreshAllowance(now, out bool playerHeld) <= 0) return;", StringComparison.Ordinal)
            && sweep.Contains("SpendSnowRefreshAllowance(1, playerHeld);", StringComparison.Ordinal),
            "Stage B: dormant region wake shares the snow-refresh allowance gate and spend");
        c.True(sweep.Contains("if (picked == DormantPickResult.NoEligibleRegions) canaryWakeDue = false;", StringComparison.Ordinal)
            && sweep.Contains("snowRefresh.PollInFlightWakes(", StringComparison.Ordinal)
            && sweep.Contains("snowRefresh.ClearRegionWakePending(regionKey, sapi.World.ElapsedMilliseconds);", StringComparison.Ordinal)
            && sweep.Contains("snowRefresh.MarkRegionCaughtUp(regionKey);", StringComparison.Ordinal),
            "Stage B: tracks Requested->Resident->CaughtUp via PollInFlightWakes, clears pending with cooldown on unload mid-catchup, and marks caught up only for woken regions");
        c.True(sweep.Contains("if (deltaHours > SnowCalendarJumpHours)", StringComparison.Ordinal)
            && sweep.Contains("snowRefresh.BeginPriorityRound();", StringComparison.Ordinal)
            && sweep.Contains("else if (deltaHours < -1.0)", StringComparison.Ordinal),
            "Stage B: StepSnowSignals detects forward >12h jumps and logs backward jumps without rewinding watermark");
    }

    static void StageC_PackedSnowableBit(Check c)
    {
        const float maxY = 65535 * 0.25f;

        uint[] w1 = new uint[3];
        LodPackedQuadFormat.Encode(w1, LodPackedFace.Top, 2, 10, maxY, maxY, 3, 12, 0x112233, 0, 0, profile: 0, snowable: true);
        c.True(LodPackedQuadFormat.IsSnowable(w1[0], w1[1]), "plain Top quad carries snowable bit");
        c.Eq(0, LodPackedQuadFormat.Profile(w1[0], w1[1]), "plain snowable Top quad keeps profile == 0");
        var f1 = LodPackedQuadFormat.PlainFields(w1[0], w1[1], 0);
        c.Eq(65535u, f1.Y0, "plain snowable Top quad preserves max quantized Y0 == 65535 (16383.75)");
        c.Eq(65535u, f1.Y1, "plain snowable Top quad normalizes Y1 == Y0");
        for (int corner = 0; corner < 4; corner++)
        {
            LodPackedQuadFormat.DecodeVertex(w1, 0, corner, 1, out float vx, out float vy, out float vz, out _);
            c.Eq(maxY, vy, $"plain snowable Top vertex {corner} decodes exact max height");
            c.True(vx >= 2f && vx <= 10f && vz >= 3f && vz <= 12f, "XZ bounds intact");
        }

        int slab = LodSubBlockProfiles.UpperSlab;
        uint[] w2 = new uint[3];
        LodPackedQuadFormat.Encode(w2, LodPackedFace.Top, 4, 5, maxY, maxY, 6, 7, 0x445566, 0, 0, profile: slab, snowable: true, snowObserved: true);
        c.True(LodPackedQuadFormat.IsSnowable(w2[0], w2[1]), "profiled UpperSlab Top carries snowable bit");
        c.True(LodPackedQuadFormat.IsSnowObserved(w2[0], w2[1]), "profiled UpperSlab Top carries snowObserved bit 14 simultaneously");
        c.Eq(slab, LodPackedQuadFormat.Profile(w2[0], w2[1]), "profiled snowable+observed UpperSlab keeps exact profile id");
        var f2 = LodPackedQuadFormat.PlainFields(w2[0], w2[1], slab);
        c.Eq(65535u, f2.Y0, "profiled snowable+observed UpperSlab preserves max Y0");
        c.Eq(65535u, f2.Y1, "profiled snowable+observed UpperSlab normalizes Y1 == Y0");

        uint[] w3 = new uint[3];
        LodPackedQuadFormat.Encode(w3, LodPackedFace.Top, 4, 5, maxY, maxY, 6, 7, 0x445566, 0, 0, profile: slab, snowable: false, snowObserved: true);
        c.False(LodPackedQuadFormat.IsSnowable(w3[0], w3[1]), "snowable=false leaves snowable bit clear");
        c.True(LodPackedQuadFormat.IsSnowObserved(w3[0], w3[1]), "observed bit works independently of snowable bit");
        c.Eq(slab, LodPackedQuadFormat.Profile(w3[0], w3[1]), "snowable=false keeps exact profile id");

        uint[] we = new uint[3];
        bool threw = false;
        try
        {
            LodPackedQuadFormat.Encode(we, LodPackedFace.East, 4, 4, 100f, 102f, 6, 7, 0xFFFFFF, 0, 0, profile: 0, snowable: true);
        }
        catch (ArgumentException) { threw = true; }
        c.True(threw, "non-Top faces reject snowable=true");

        LodPackedQuadFormat.Encode(we, LodPackedFace.East, 4, 4, 100f, 102f, 6, 7, 0xFFFFFF, 0, 0, profile: 0, snowable: false);
        c.False(LodPackedQuadFormat.IsSnowable(we[0], we[1]), "side faces never report IsSnowable");
    }

    static void StageC_BlockPolicyAndMesher(Check c)
    {
        Block solid = new() { BlockId = 1, Code = new AssetLocation("game", "soil-medium-none"), DrawType = EnumDrawType.Cube, BlockMaterial = EnumBlockMaterial.Soil };
        solid.SideSolid[BlockFacing.UP.Index] = true;
        Block air = new() { BlockId = 0, Code = new AssetLocation("game", "air"), DrawType = EnumDrawType.Empty };
        air.SideSolid[BlockFacing.UP.Index] = true;
        Block leaves = new() { BlockId = 2, Code = new AssetLocation("game", "leaves-grown-oak"), DrawType = EnumDrawType.Cube, BlockMaterial = EnumBlockMaterial.Leaves };
        leaves.SideSolid[BlockFacing.UP.Index] = true;
        Block nonSolid = new() { BlockId = 3, Code = new AssetLocation("game", "tallgrass-short-free"), DrawType = EnumDrawType.Cube, BlockMaterial = EnumBlockMaterial.Plant };
        nonSolid.SideSolid[BlockFacing.UP.Index] = false;
        Block snowLayer = new() { BlockId = 4, Code = new AssetLocation("game", "snowlayer-1"), DrawType = EnumDrawType.Cube, BlockMaterial = EnumBlockMaterial.Snow };
        snowLayer.SideSolid[BlockFacing.UP.Index] = true;
        Block snowCovered = new()
        {
            BlockId = 5,
            Code = new AssetLocation("game", "tallgrass-short-snow"),
            DrawType = EnumDrawType.Cube,
            BlockMaterial = EnumBlockMaterial.Stone,
            Variant = new Vintagestory.API.Util.RelaxedReadOnlyDictionary<string, string>(
                new Dictionary<string, string> { ["cover"] = "snow" }),
        };
        snowCovered.SideSolid[BlockFacing.UP.Index] = true;
        Block water = new() { BlockId = 6, Code = new AssetLocation("game", "water-still-7"), DrawType = EnumDrawType.Liquid, BlockMaterial = EnumBlockMaterial.Water, MatterState = EnumMatterState.Liquid, LiquidCode = "water" };
        water.SideSolid[BlockFacing.UP.Index] = true;

        c.True(LodBlockPolicy.AllowsSnowCoverage(solid), "solid soil allows snow coverage");
        c.False(LodBlockPolicy.AllowsSnowCoverage(air), "air (BlockId 0) never allows snow coverage");
        c.False(LodBlockPolicy.AllowsSnowCoverage(leaves), "leaves never allow snow coverage");
        c.False(LodBlockPolicy.AllowsSnowCoverage(nonSolid), "non-solid top blocks never allow snow coverage");
        c.False(LodBlockPolicy.AllowsSnowCoverage(snowLayer), "snowlayer blocks do not self-stack");
        c.False(LodBlockPolicy.AllowsSnowCoverage(snowCovered), "snow-covered variants do not take dynamic snow");
        c.False(LodBlockPolicy.AllowsSnowCoverage(water), "water never allows snow coverage");
        c.False(LodBlockPolicy.AllowsSnowCoverage(null), "null block is not snowable");

        const int SoilId = 1, LeafId = 2, WaterId = 3, CoveredId = 4;
        var snowableTable = new bool[8];
        snowableTable[SoilId] = true;

        var sec = new LodSection();
        int soil = sec.FindOrAddPaletteEntry(SoilId, 0x557733, 0);
        int leaf = sec.FindOrAddPaletteEntry(LeafId, 0x557733, 0);
        int wat = sec.FindOrAddPaletteEntry(WaterId, 0x224488, LodPaletteEntry.FlagWater);
        int cov = sec.FindOrAddPaletteEntry(CoveredId, 0xDDEEFF, LodPaletteEntry.FlagSnowCovered);

        sec.SetColumn(LodSection.ColumnIndex(2, 2), new[] { LodSection.PackRun(soil, 100, 90) });
        sec.SetSnowStateObserved(LodSection.ColumnIndex(2, 2), true);
        // Col (2, 3): same soil at y=100, UNOBSERVED (must NOT merge with observed (2, 2)!)
        sec.SetColumn(LodSection.ColumnIndex(2, 3), new[] { LodSection.PackRun(soil, 100, 90) });
        sec.SetColumn(LodSection.ColumnIndex(3, 2), new[] { LodSection.PackRun(leaf, 100, 90) });
        sec.SetColumn(LodSection.ColumnIndex(4, 2), new[] { LodSection.PackRun(soil, 108, 106), LodSection.PackRun(soil, 100, 90) });
        sec.SetColumn(LodSection.ColumnIndex(5, 2), new[] { LodSection.PackRun(wat, 104, 100), LodSection.PackRun(soil, 100, 90) });
        sec.SetColumn(LodSection.ColumnIndex(6, 2), new[] { LodSection.PackRun(cov, 100, 90) });

        var snap = SectionSnapshot.Of(sec, snowableBlocks: snowableTable);
        var mesh = LodMesher.BuildMesh(new MeshJob
        {
            Key = LodWorld.SectionKey(0, 0, 0),
            Self = snap,
            Neighbors = new SectionSnapshot?[8],
            HalfBlockLevels = 0,
            SurfaceHalfBlocksOnly = false,
        });

        var tops = new List<(float X0, float X1, float Z0, float Z1, float Y, bool Snowable, bool Observed)>();
        uint[] words = mesh.ClusteredPackedOpaqueQuads;
        for (int q = 0; q < mesh.ClusteredPackedOpaqueQuadCount; q++)
        {
            int wi = q * 3;
            if (LodPackedQuadFormat.FaceOf(words, q) != LodPackedFace.Top) continue;
            int prof = LodPackedQuadFormat.Profile(words[wi], words[wi + 1]);
            var pf = LodPackedQuadFormat.PlainFields(words[wi], words[wi + 1], prof);
            tops.Add((pf.X0, pf.X1, pf.Z0, pf.Z1, pf.Y0 * 0.25f,
                LodPackedQuadFormat.IsSnowable(words[wi], words[wi + 1]),
                LodPackedQuadFormat.IsSnowObserved(words[wi], words[wi + 1])));
        }

        bool FindTop(float x, float z, float y, out bool snowable, out bool observed, out float spanX)
        {
            foreach (var t in tops)
            {
                if (x >= t.X0 && x < t.X1 && z >= t.Z0 && z < t.Z1 && MathF.Abs(t.Y - y) < 0.01f)
                {
                    snowable = t.Snowable;
                    observed = t.Observed;
                    spanX = t.X1 - t.X0;
                    return true;
                }
            }
            snowable = false;
            observed = false;
            spanX = 0f;
            return false;
        }

        c.True(FindTop(2.5f, 2.5f, 100f, out bool sSoil, out bool oSoil, out float spanSoil) && sSoil && oSoil && spanSoil == 1f,
            "exposed observed soil top sets both snowable and observed bits and splits from adjacent leaf/unobserved soil");
        c.True(FindTop(2.5f, 3.5f, 100f, out bool sUnobs, out bool oUnobs, out _) && sUnobs && !oUnobs,
            "adjacent unobserved soil top keeps snowable=true and observed=false in the same section");
        c.True(FindTop(3.5f, 2.5f, 100f, out bool sLeaf, out _, out float spanLeaf) && !sLeaf && spanLeaf == 1f,
            "exposed leaf top is non-snowable");
        c.True(FindTop(4.5f, 2.5f, 108f, out bool sRoof, out _, out _) && sRoof, "exposed roof top is snowable");
        c.True(FindTop(4.5f, 2.5f, 100f, out bool sFloor, out _, out _) && !sFloor, "interior floor under a roof is non-snowable");
        c.True(FindTop(5.5f, 2.5f, 100f, out bool sBed, out _, out _) && !sBed, "submerged lakebed under water is non-snowable");
        c.True(FindTop(6.5f, 2.5f, 100f, out bool sCov, out _, out _) && !sCov, "snow-covered opaque variant is non-snowable");
    }

    static void StageC_SnowFieldFormulaBudgetAndFailureRecovery(Check c)
    {
        // 1. Vanilla WeatherSimulationRegion.UpdateSnowAccumulation hourly step
        float a = 0f;
        a = LodSnowField.StepAccumulation(a, temperature: -5f, rainfall: 0.6f, stepHours: 1f, snowCap: 8.6f);
        c.True(MathF.Abs(a - 0.2f) < 1e-5f, "cold wet builds at R/3 per hour");
        a = LodSnowField.StepAccumulation(a, temperature: 3f, rainfall: 0.9f, stepHours: 1f, snowCap: 8.6f);
        c.True(MathF.Abs(a - 0f) < 1e-5f, "warm T > 1.5 melts at -T/15 even when raining");
        a = LodSnowField.StepAccumulation(1f, temperature: 1.0f, rainfall: 0.02f, stepHours: 1f, snowCap: 8.6f);
        c.True(MathF.Abs(a - (1f - 1f / 15f)) < 1e-5f, "dry positive temp (R < 0.05 && T > 0) melts at -T/15");
        c.Eq(8.6f, LodSnowField.StepAccumulation(8.5f, temperature: -10f, rainfall: 1f, stepHours: 5f, snowCap: 8.6f),
            "clamps upper bound at full DefaultSnowCap 8.6");
        c.Eq(-1f, LodSnowField.StepAccumulation(-0.9f, temperature: 20f, rainfall: 0f, stepHours: 5f, snowCap: 8.6f),
            "clamps lower bound at -1");

        // 2. Opus #3 / Sol #5: Encode/Decode preserves FULL [-1, 8.6] range so (0, 8.6) snow line stays within < 1 block!
        foreach (float v in new[] { -1f, 0f, 1.1f, 1.35f, 1.6f, 4.0f, 6.5f, 8.6f })
        {
            float back = LodSnowField.DecodeAccum(LodSnowField.EncodeAccum(v, 8.6f), 8.6f);
            c.True(MathF.Abs(back - v) <= 9.6f / 255f + 1e-5f, $"full-range EncodeAccum/DecodeAccum round-trip for {v}");
        }
        float decLow = LodSnowField.DecodeAccum(LodSnowField.EncodeAccum(0f, 8.6f), 8.6f);
        float decHigh = LodSnowField.DecodeAccum(LodSnowField.EncodeAccum(8.6f, 8.6f), 8.6f);
        float exactSnowLineY = 110f + (1.35f / 8.6f) * (255f - 110f);
        float encodedSnowLineY = 110f + ((1.35f - decLow) / (decHigh - decLow)) * (255f - 110f);
        c.True(MathF.Abs(encodedSnowLineY - exactSnowLineY) < 1.0f,
            $"encoded (0, 8.6) mountain snow line ({encodedSnowLineY:F2}) matches unclamped vanilla ({exactSnowLineY:F2}) within 1 block");

        // 3. Sol #6: budgetMs == 0 MUST perform ZERO freshness lookups and ZERO climate lookups!
        var zeroField = new LodSnowField(128);
        zeroField.Step(0, 0, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, budgetMs: 0.0, nowMs: 1000,
            (int _, int _, out byte t, out byte r) => { t = 128; r = 128; return true; },
            (int _, int _, int _, byte _, byte _, double _, out float temp, out float rain) => { temp = -5f; rain = 0.5f; return true; },
            (_, _, _, _) => false);
        c.Eq(0L, zeroField.FreshnessLookups, "budgetMs=0 executes zero freshness lookups");
        c.Eq(0L, zeroField.RealClimateLookups, "budgetMs=0 executes zero real-climate lookups");
        c.Eq(0L, zeroField.ClimateCalls, "budgetMs=0 executes zero climate samples");

        // 4. Ring simulation, 4-quadrant freshness, incremental single-cell updates, and steady carry-forward
        var field = new LodSnowField(8); // 8x8 cells = 512x512 blocks
        int climateSamples = 0;
        bool winterMode = true;
        bool RealKnown(int bx, int bz, out byte t, out byte r) { t = 128; r = 128; return bx >= 0; }
        bool Sample(int bx, int y, int bz, byte rawT, byte rawR, double day, out float temp, out float rain)
        {
            climateSamples++;
            temp = winterMode ? -6f : 18f;
            rain = winterMode ? 0.6f : 0.2f;
            if (y > 180) temp -= 10f;
            return true;
        }
        bool Fresh(int cx, int cz, int q, double d) => cx == 0 && cz == 0 && q == 1;

        field.Step(32, 32, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 1000, RealKnown, Sample, Fresh);
        c.True(field.ValidCornerCount == field.TotalWindowCorners && field.TotalWindowCorners > 0,
            "initial replay completes all window corners within budget");
        c.Eq(0, field.PublishedGeneration, "publishes generation 0");
        c.True(field.TryReadCell(0, 0, out float low00, out float high00, out int mask00, out bool valid00)
            && valid00 && mask00 == (1 << 1) && low00 >= 7.5f && high00 >= 7.5f,
            "known winter cell sets ValidFlag, full 8.6 winter accum, and ONLY quadrant 1 fresh");
        c.True(field.TryReadCell(-1, 0, out _, out _, out _, out bool validM1) && !validM1,
            "unknown/spread cell leaves ValidFlag == 0");

        // Opus #1: Marking ONE cell dirty on a 128x128 ring does NOT scan 16,384 cells (stays tiny/bounded)!
        var bigField = new LodSnowField(128);
        bigField.Step(0, 0, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, 250.0, 1000,
            (int _, int _, out byte t, out byte r) => { t = 128; r = 128; return true; }, Sample, (_, _, _, _) => false);
        long freshBefore = bigField.FreshnessLookups;
        bigField.MarkCellDirty(0, 0);
        bigField.Step(0, 0, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 1016,
            (int _, int _, out byte t, out byte r) => { t = 128; r = 128; return true; }, Sample, (_, _, _, _) => true);
        long freshDelta = bigField.FreshnessLookups - freshBefore;
        // 1 dirty cell (4 lookups) + at most ExpiryScanRowsPerStep (2) * 128 cells * 4 = 1028 lookups << 65,536!
        c.True(freshDelta > 0 && freshDelta <= 1200,
            $"single-cell capture update stays incremental ({freshDelta} freshness lookups vs 65,536 full-ring scan)");

        // Steady carry-forward: advancing 2 hours does minimal samples (not full replay)
        int beforeSteady = climateSamples;
        field.Step(32, 32, 100.0 + 2.0 / 24.0, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 2000, RealKnown, Sample, Fresh);
        int steadySamples = climateSamples - beforeSteady;
        c.True(steadySamples > 0 && steadySamples <= field.TotalWindowCorners * 6,
            $"steady 2h carry-forward runs incrementally ({steadySamples} samples)");

        // Calendar jump (generation 1, summer) + instant freshness bit clear
        winterMode = false;
        field.ClearAllFreshnessBits();
        field.Step(32, 32, 160.0, 24f, 512, 110, 256, true, 8.6f, 1, 50.0, 3000, RealKnown, Sample, (_, _, _, _) => false);
        c.True(field.TryReadCell(0, 0, out float sumLow, out _, out int sumMask, out bool sumValid)
            && sumValid && sumMask == 0 && sumLow <= 0f,
            "summer jump clears fresh bits and melts low-altitude accumulation");

        // Disabling snowAccum clears ValidFlag
        field.Step(32, 32, 160.0, 24f, 512, 110, 256, snowAccumEnabled: false, 8.6f, 1, 50.0, 4000, RealKnown, Sample, Fresh);
        c.True(field.TryReadCell(0, 0, out _, out _, out _, out bool disValid) && !disValid,
            "snowAccum=false clears ValidFlag everywhere");

        // 5. Sol #2: One failing climate corner MUST NOT stall later corners, and expires stale past 24h!
        var failField = new LodSnowField(8);
        bool failCorner0 = false;
        bool FailSample(int bx, int y, int bz, byte rawT, byte rawR, double day, out float temp, out float rain)
        {
            if (failCorner0 && bx == 0 && bz == 0) { temp = 0; rain = 0; return false; }
            temp = -6f; rain = 0.6f; return true;
        }
        bool AllReal(int bx, int bz, out byte t, out byte r) { t = 128; r = 128; return true; }
        // First succeed on all corners at day 100
        failField.Step(32, 32, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 1000, AllReal, FailSample, (_, _, _, _) => false);
        int allCount = failField.TotalWindowCorners;
        c.Eq(allCount, failField.ValidCornerCount, "all corners start valid before failure injection");
        // Now corner (0,0) fails in steady state across 26h (> MaxStaleCornerHours=24h): other corners STILL advance,
        // and corner (0,0) clears Valid so outdated snow does not freeze forever!
        failCorner0 = true;
        failField.Step(32, 32, 100.0 + 26.0 / 24.0, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 5000, AllReal, FailSample, (_, _, _, _) => false);
        // 6. Opus #1 + Sol #3: Window shift preserves overlapping cells' ValidFlag AND zeroes BOTH
        //    ValidFlag and freshness bits in newly exposed recycled slots (zero horizon flash, zero slot aliasing)!
        var shiftField = new LodSnowField(8); // minCell [-4..3] around cam (0, 0)
        // Stamp freshness on exiting west-edge cell (-4, 0) ONLY.
        shiftField.Step(0, 0, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 1000,
            AllReal, Sample, (cx, cz, q, _) => cx == -4 && cz == 0 && q == 0);
        c.True(shiftField.TryReadCell(2, 0, out _, out _, out _, out bool overlapBefore) && overlapBefore,
            "overlap cell (2, 0) starts valid before shift");
        c.True(shiftField.TryReadCell(-4, 0, out _, out _, out int exitMask, out _) && exitMask == 1,
            "exiting cell (-4, 0) holds fresh bit 0 before shift");
        // Move camera +4 cells (+256 blocks) east so window shifts to [0..7]:
        // (-4, 0) exits and its ring slot (4, 0) is recycled by newly entered cell (+4, 0)!
        // Use a tiny budget (0.0001 ms) so new strips cannot finish in this call.
        shiftField.Step(256, 0, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, 0.0001, 1016,
            AllReal, Sample, (cx, cz, q, _) => cx == -4 && cz == 0 && q == 0);
        c.True(shiftField.TryReadCell(2, 0, out _, out _, out _, out bool overlapAfter) && overlapAfter,
            "Opus #1: overlapping cell (2, 0) preserves ValidFlag across 256-block window shift (no horizon flash)");
        c.True(shiftField.TryReadCell(4, 0, out _, out _, out int newMask, out bool newValid)
            && !newValid && newMask == 0,
            "Sol #3: newly entered recycled slot (4, 0) clears BOTH ValidFlag and stale freshness bits from (-4, 0)");

        // Opus #4: Once all known-climate corners finish, IsCatchingUp drops to false even when unknown corners exist!
        var partialClimate = new LodSnowField(8);
        partialClimate.Step(32, 32, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 1000, RealKnown, Sample, (_, _, _, _) => false);
        c.False(partialClimate.IsCatchingUp,
            "Opus #4: IsCatchingUp drops to false after known corners finish even when unexplored corners lack climate");

        // Opus #1 + Sol #3 (Round 4): Rewinding 12h then advancing +12h back to the original time
        // must keep LastTotalHours ahead (no double-counted snowfall and zero extra climate calls)!
        var rewindField = new LodSnowField(8);
        bool LightSnow(int bx, int y, int bz, byte rawT, byte rawR, double day, out float temp, out float rain)
        {
            // Produces partial snow (~1.2) over 45d replay only if not double-counted
            temp = -2f; rain = day >= 99.5 ? 0.3f : 0.0f;
            return true;
        }
        rewindField.Step(32, 32, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 1000, AllReal, LightSnow, (_, _, _, _) => false);
        c.True(rewindField.TryReadCell(0, 0, out float preLow, out float preHigh, out _, out bool preVal) && preVal,
            "rewind fixture starts with valid partial snow");
        long callsBeforeRewind = rewindField.ClimateCalls;
        rewindField.Step(32, 32, 99.5, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 1050, AllReal, LightSnow, (_, _, _, _) => false);
        rewindField.Step(32, 32, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 1100, AllReal, LightSnow, (_, _, _, _) => false);
        c.Eq(callsBeforeRewind, rewindField.ClimateCalls,
            "Opus #1 / Sol #3: 12h rewind + 12h return executes zero duplicate climate samples");
        c.True(rewindField.TryReadCell(0, 0, out float postLow, out float postHigh, out _, out _)
            && MathF.Abs(postLow - preLow) < 1e-4f && MathF.Abs(postHigh - preHigh) < 1e-4f,
            "Opus #1 / Sol #3: 12h rewind + 12h return leaves AccumLow and AccumHigh unchanged (no double snowfall)");

        // Sol #3 (Round 3): Travelling while snowAccum=false queues zero undrained dirty cells and keeps IsCatchingUp false!
        var disabledField = new LodSnowField(8);
        disabledField.Step(0, 0, 100.0, 24f, 512, 110, 256, snowAccumEnabled: false, 8.6f, 0, 50.0, 1000, AllReal, Sample, (_, _, _, _) => false);
        disabledField.Step(256, 0, 100.0, 24f, 512, 110, 256, snowAccumEnabled: false, 8.6f, 0, 50.0, 1050, AllReal, Sample, (_, _, _, _) => false);
        c.Eq(0, disabledField.PendingDirtyCells, "Sol #3: disabled window move queues zero pending dirty cells");
        c.False(disabledField.IsCatchingUp, "Sol #3: disabled window move does not leave IsCatchingUp stuck true");

        // Sol #3 (Round 3): Window move coinciding with a config change clears outgoing slot freshness bits!
        var cfgShift = new LodSnowField(8);
        cfgShift.Step(0, 0, 100.0, 24f, 512, 110, 256, true, 8.6f, 0, 50.0, 1000,
            AllReal, Sample, (cx, cz, q, _) => cx == -4 && cz == 0 && q == 0);
        cfgShift.Step(256, 0, 100.0, 24f, 512, 110, 256, true, 6.0f, 0, 0.0001, 1050,
            AllReal, Sample, (cx, cz, q, _) => cx == -4 && cz == 0 && q == 0);
        c.True(cfgShift.TryReadCell(4, 0, out _, out _, out int cfgNewMask, out bool cfgNewValid)
            && !cfgNewValid && cfgNewMask == 0,
            "Sol #3: window move coinciding with config change clears outgoing freshness bits in recycled slot");
    }

    static void StageC_SeenDaysFreshnessAndForeignInvalidation(Check c)
    {
        var seen = new LodSeenDays();
        long key = LodWorld.SectionKey(0, 12, -7);
        var saved = new List<(int Quad, string Look, double Day)>();
        void Save(long _, int q, string look, double day, ulong[] __) => saved.Add((q, look, day));

        // WholeColumn does NOT count as a fruit sighting (uncouples OnChunkDirty urgency!)
        c.True(LodSightings.NoteWholeColumn(seen, key, 2, 50.0, LodFruitSeason.StepDays, Save, null, 50.0, allowFreshStamp: true),
            "complete capture outside grace window stamps WholeColumn");
        c.False(seen.HasFruitSighting(key, 2), "WholeColumn sighting does NOT mark quadrant as a fruit sighting");

        // Opus #2 walk-away fixture: stamp at d=50.0, keep loaded, refresh every StepDays (1/3d),
        // unload at d + 0.9 -> MUST still be fresh at d + 1.5!
        for (int s = 1; s <= 2; s++)
        {
            double t = 50.0 + s * LodFruitSeason.StepDays; // 50.333, 50.667
            LodSightings.RefreshWholeColumn(seen, (_, _) => true, t, LodFruitSeason.StepDays, Save);
        }
        // Unloaded at 50.9; check at 51.5 (0.6d after leaving, 0.833d after last refresh <= WholeColumnHoldDays 1.333d!)
        c.True(seen.HasFreshWholeColumn(key, 2, 51.5, LodSightings.WholeColumnHoldDays),
            "Opus #2: chunk stayed loaded until d+0.9 and unloaded is STILL fresh at d+1.5");
        c.False(seen.HasFreshWholeColumn(key, 2, 52.1, LodSightings.WholeColumnHoldDays),
            "chunk goes stale once WholeColumnHoldDays passes after last loaded refresh");
        c.False(seen.HasFreshWholeColumn(key, 2, 49.5, LodSightings.WholeColumnHoldDays),
            "negative elapsed time (rewind) is never fresh");

        // Opus #3 + Sol #2 off-boundary walk-away fixture:
        // Stamp at 50.01 (off step boundary), refresh at 50.334 (first step tick), unload at 50.66 ->
        // MUST renew at 50.334 and remain fresh at 51.66 (full >= 1.0 day after leaving)!
        var walkSeen = new LodSeenDays();
        long walkKey = LodWorld.SectionKey(0, 20, 20);
        LodSightings.NoteWholeColumn(walkSeen, walkKey, 0, 50.01, LodFruitSeason.StepDays, Save, null, 50.01, allowFreshStamp: true);
        LodSightings.RefreshWholeColumn(walkSeen, (_, _) => true, 50.334, LodSightings.WholeColumnHoldDays, Save);
        c.True(walkSeen.TryGet(walkKey, 0, LodSeenDays.WholeColumn, out var renewedWalk) && renewedWalk.Day == 50.334,
            "Opus #3: loaded refresh renews off-boundary stamp at 50.334 rather than skipping");
        c.True(walkSeen.HasFreshWholeColumn(walkKey, 0, 51.66, LodSightings.WholeColumnHoldDays),
            "Opus #3: after unloading at 50.66, chunk is still fresh at 51.66 (>= 1.0 full day after leaving)");

        // Sol #2: A delayed capture (dated 50.10) arriving after the 50.334 renewal does NOT move stamp backward!
        LodSightings.NoteWholeColumn(walkSeen, walkKey, 0, 50.10, LodFruitSeason.StepDays, Save, null, 50.40, allowFreshStamp: true);
        c.True(walkSeen.TryGet(walkKey, 0, LodSeenDays.WholeColumn, out var monoWalk) && monoWalk.Day == 50.334,
            "Sol #2: delayed capture cannot move a newer WholeColumn timestamp backward within a jump generation");

        // Opus #2: Unloaded expired WholeColumn sightings are pruned from memory and SQLite, while fruit sightings survive!
        walkSeen.Stamp(walkKey, 0, "cherry:flowering", 50.0, new[] { 999UL });
        saved.Clear();
        LodSightings.RefreshWholeColumn(walkSeen, (_, _) => false, 53.0, LodSightings.WholeColumnHoldDays, Save);
        c.Eq(0, walkSeen.WholeColumnCount, "Opus #2: expired unloaded WholeColumn sighting is pruned from memory");
        c.True(saved.Any(s => s.Quad == 0 && s.Look == LodSeenDays.WholeColumn && double.IsNaN(s.Day)),
            "Opus #2: expired unloaded WholeColumn sighting queues SQLite NaN delete");
        c.True(walkSeen.HasFruitSighting(walkKey, 0), "fruit sighting survives WholeColumn pruning");

        // Opus #2 startup load prune:
        var loadSeen = new LodSeenDays();
        loadSeen.Stamp(walkKey, 1, LodSeenDays.WholeColumn, 10.0, Array.Empty<ulong>());
        loadSeen.Stamp(walkKey, 2, LodSeenDays.WholeColumn, 52.5, Array.Empty<ulong>());
        saved.Clear();
        c.Eq(1, loadSeen.PruneExpiredWholeColumns(53.0, LodSightings.WholeColumnHoldDays, Save),
            "PruneExpiredWholeColumns drops only expired startup rows");
        c.Eq(1, loadSeen.WholeColumnCount, "fresh startup WholeColumn row survives");

        // Sol #3: acquisition-time grace eligibility rejects a delayed capture acquired during grace!
        c.False(LodSightings.NoteWholeColumn(seen, key, 3, 50.0, LodFruitSeason.StepDays, Save, null, 50.5, allowFreshStamp: false),
            "Sol #3: capture acquired during grace window cannot stamp fresh even when applied later");
        c.False(seen.HasFreshWholeColumn(key, 3, 50.5, LodSightings.WholeColumnHoldDays), "suppressed quadrant stays stale");

        // Incomplete capture blocks stamping
        int q3Col = LodSection.ColumnIndex(32, 32);
        c.False(LodSightings.NoteWholeColumn(seen, key, 3, 50.0, LodFruitSeason.StepDays, Save, col => col != q3Col, 50.0, allowFreshStamp: true),
            "partial capture cannot stamp WholeColumn");

        // Sol #1 (Round 3): Foreign merge touching ONLY quadrant 1 (both FillMissing AND snow-only merge)
        // reports ChangedQuadrants == (1 << 1) and invalidates ONLY quadrant 1, leaving quadrant 0's fresh hold intact!
        var heldSec = new LodSection();
        int hRock = heldSec.FindOrAddPaletteEntry(1, 0x808080, 0);
        heldSec.SetColumn(LodSection.ColumnIndex(2, 2), new[] { LodSection.PackRun(hRock, 100, 90) }); // quad 0
        heldSec.SetSnowStateObserved(LodSection.ColumnIndex(2, 2), true);
        var foreignFill = new LodSection();
        int fRock = foreignFill.FindOrAddPaletteEntry(1, 0x808080, 0);
        foreignFill.SetColumn(LodSection.ColumnIndex(40, 2), new[] { LodSection.PackRun(fRock, 100, 90) }); // quad 1 only
        foreignFill.SetSnowStateObserved(LodSection.ColumnIndex(40, 2), true);
        LodMergeResult fillRes = heldSec.MergeFrom(foreignFill, LodMergeMode.FillMissing);
        c.Eq((byte)(1 << 1), fillRes.ChangedQuadrants, "FillMissing merge touching only quadrant 1 sets bit 1 only");

        var foreignSnow = new LodSection();
        int sRock = foreignSnow.FindOrAddPaletteEntry(1, 0x808080, 0);
        foreignSnow.SetColumn(LodSection.ColumnIndex(40, 2), new[] { LodSection.PackRun(sRock, 100, 90) }); // same runs
        foreignSnow.SetSnowStateObserved(LodSection.ColumnIndex(40, 2), true);
        foreignSnow.SetSnowCovered(LodSection.ColumnIndex(40, 2), true); // snow-only change in quad 1!
        LodMergeResult snowRes = heldSec.MergeFrom(foreignSnow, LodMergeMode.NewerWins);
        c.True(!snowRes.ContentChanged && snowRes.SnowStateChanged && snowRes.ChangedQuadrants == (byte)(1 << 1),
            "snow-only foreign merge touching only quadrant 1 sets bit 1 only");

        var qSeen = new LodSeenDays();
        qSeen.Stamp(key, 0, LodSeenDays.WholeColumn, 50.0, Array.Empty<ulong>());
        qSeen.Stamp(key, 1, LodSeenDays.WholeColumn, 50.0, Array.Empty<ulong>());
        saved.Clear();
        c.True(LodSightings.InvalidateWholeColumn(qSeen, key, Save, snowRes.ChangedQuadrants),
            "InvalidateWholeColumn invalidates quadrant 1 from changed-quadrant mask");
        c.True(qSeen.HasFreshWholeColumn(key, 0, 50.5, LodSightings.WholeColumnHoldDays),
            "Sol #1: untouched quadrant 0 keeps its fresh hold across a foreign merge in quadrant 1");
        c.False(qSeen.HasFreshWholeColumn(key, 1, 50.5, LodSightings.WholeColumnHoldDays),
            "affected quadrant 1 loses its hold on foreign merge");
        c.True(saved.Count == 1 && saved[0].Quad == 1 && double.IsNaN(saved[0].Day),
            "only quadrant 1 queues a SQLite NaN delete");

        // Sol #3: Foreign replacement invalidates WholeColumn hold (and deletes SQLite row) while keeping fruit sightings!
        seen.Stamp(key, 2, "cherry:flowering", 50.0, new[] { 123UL });
        saved.Clear();
        c.True(LodSightings.InvalidateWholeColumn(seen, key, Save),
            "Sol #3: foreign server copy invalidates local WholeColumn hold");
        c.False(seen.HasFreshWholeColumn(key, 2, 51.0, LodSightings.WholeColumnHoldDays),
            "WholeColumn hold is gone after foreign replacement");
        c.True(saved.Any(s => s.Quad == 2 && s.Look == LodSeenDays.WholeColumn && double.IsNaN(s.Day)),
            "foreign invalidation queues SQLite NaN delete");
        c.True(seen.HasFruitSighting(key, 2), "fruit sighting stays managed by LodSightings.Validate");

        // Sol #1 (Round 5): Upgrading an unobserved bare column (worldgen peek) to observed bare
        // changes the packed mesh's per-face ObservedCapBit (bit 14), so MergeFrom MUST report
        // SnowAppearanceChanged=true (rebuilding the mesh); a repeat observed-bare merge reports false!
        var peekSec = new LodSection();
        int pRock = peekSec.FindOrAddPaletteEntry(1, 0x808080, 0);
        int peekCol = LodSection.ColumnIndex(6, 6);
        peekSec.SetColumn(peekCol, new[] { LodSection.PackRun(pRock, 140, 90) }); // unobserved bare
        var obsBareSrc = new LodSection();
        int oRock = obsBareSrc.FindOrAddPaletteEntry(1, 0x808080, 0);
        obsBareSrc.SetColumn(peekCol, new[] { LodSection.PackRun(oRock, 140, 90) }); // same runs
        obsBareSrc.SetSnowStateObserved(peekCol, true);
        LodMergeResult upgradeRes = peekSec.MergeFrom(obsBareSrc, LodMergeMode.NewerWins);
        c.True(!upgradeRes.ContentChanged && upgradeRes.SnowStateChanged && upgradeRes.SnowAppearanceChanged,
            "Sol #1 (R5): unobserved-bare to observed-bare upgrade dirties mesh so ObservedCapBit updates");
        LodMergeResult repeatObsRes = peekSec.MergeFrom(obsBareSrc, LodMergeMode.NewerWins);
        c.True(!repeatObsRes.ContentChanged && !repeatObsRes.SnowStateChanged && !repeatObsRes.SnowAppearanceChanged,
            "Sol #1 (R5): already-observed bare repeat merge causes zero mesh rebuilds");

        // Sol #3 (Round 5): Pre-sync reconnect captures MUST NOT be eligible for fresh snow stamping
        // before JoinBaselineGraceMs has elapsed (otherwise provisional day 0 can overwrite a saved hold).
        const long t0 = 10_000;
        c.False(LodTerrainRenderer.AllowsFreshSnowAtAcquisition(false, long.MinValue, long.MinValue, t0),
            "Sol #3 (R5): uninitialized calendar baseline rejects fresh acquisition");
        c.False(LodTerrainRenderer.AllowsFreshSnowAtAcquisition(true, t0, long.MinValue, t0 + LodTerrainRenderer.JoinBaselineGraceMs - 1),
            "Sol #3 (R5): pre-settle reconnect window rejects fresh acquisition");
        c.True(LodTerrainRenderer.AllowsFreshSnowAtAcquisition(true, t0, long.MinValue, t0 + LodTerrainRenderer.JoinBaselineGraceMs),
            "Sol #3 (R5): settled baseline with no jump allows fresh acquisition");
        long tJump = t0 + 5_000;
        c.False(LodTerrainRenderer.AllowsFreshSnowAtAcquisition(true, t0, tJump, tJump + LodTerrainRenderer.PostJumpFreshGraceMs - 1),
            "Sol #3 (R5): post-jump grace window still rejects fresh acquisition");
        c.True(LodTerrainRenderer.AllowsFreshSnowAtAcquisition(true, t0, tJump, tJump + LodTerrainRenderer.PostJumpFreshGraceMs),
            "Sol #3 (R5): settled and past post-jump grace allows fresh acquisition");

        // Opus #1 (Round 6): Pre-settle spawn-ring captures defer their (key, quadrant) instead of
        // permanently losing their walk-away hold; on settle, still-loaded quadrants stamp at the
        // settled day, while foreign-invalidated, unloaded, incomplete, or post-jump ones do not!
        c.True(LodTerrainRenderer.ShouldDeferPreSettleFreshSnow(0, 0, allowFreshAtAcquisition: false, long.MinValue),
            "Opus #1 (R6): pre-settle capture with no jump defers its whole-column hold");
        c.True(LodTerrainRenderer.ShouldDeferPreSettleFreshSnow(2, 2, allowFreshAtAcquisition: false, long.MinValue),
            "Opus #1 (R6): works across world switches where CalendarJumpGeneration > 0");
        c.False(LodTerrainRenderer.ShouldDeferPreSettleFreshSnow(0, 1, allowFreshAtAcquisition: false, tJump),
            "Opus #1 (R6): stale pre-jump generation never defers");
        c.False(LodTerrainRenderer.ShouldDeferPreSettleFreshSnow(1, 1, allowFreshAtAcquisition: false, tJump),
            "Opus #1 (R6): post-jump grace capture never defers");
        c.False(LodTerrainRenderer.ShouldDeferPreSettleFreshSnow(0, 0, allowFreshAtAcquisition: true, long.MinValue),
            "Opus #1 (R6): already-eligible capture does not defer");

        var deferSeen = new LodSeenDays();
        var pending = new HashSet<(long Key, int Quadrant)>();
        long spawnKey = LodWorld.SectionKey(0, 4, 4);
        int q2MissingCol = LodSection.ColumnIndex(0, 32);
        c.True(LodSightings.DeferWholeColumn(pending, spawnKey, 0), "pre-settle complete quad 0 defers");
        c.True(LodSightings.DeferWholeColumn(pending, spawnKey, 1), "pre-settle complete quad 1 defers");
        c.False(LodSightings.DeferWholeColumn(pending, spawnKey, 2, col => col != q2MissingCol),
            "incomplete pre-settle capture is not deferred");
        c.True(LodSightings.DeferWholeColumn(pending, spawnKey, 3), "pre-settle complete quad 3 defers");
        // Foreign copy hits quad 1 before settle -> dropped from pending!
        c.True(LodSightings.DropPendingWholeColumns(pending, spawnKey, (byte)(1 << 1)),
            "foreign invalidation drops pending quad 1 before settle");
        // Quad 3 unloads before settle; only quad 0 remains loaded!
        saved.Clear();
        var flushedKeys = LodSightings.FlushPendingWholeColumns(
            pending, deferSeen,
            (cx, cz) => cx == 8 && cz == 8, // quad 0 of section (4, 4)
            day: 50.25, interval: LodFruitSeason.StepDays, Save);
        c.Eq(0, pending.Count, "flushing drains pending set");
        c.True(flushedKeys.Contains(spawnKey), "flushed section key is returned for snow-field freshness update");
        c.True(deferSeen.TryGet(spawnKey, 0, LodSeenDays.WholeColumn, out var spawnHold) && spawnHold.Day == 50.25,
            "Opus #1 (R6): still-loaded pre-settle quad 0 receives a hold at the settled day 50.25");
        c.False(deferSeen.TryGet(spawnKey, 1, LodSeenDays.WholeColumn, out _),
            "Opus #1 (R6): foreign-invalidated pre-settle quad 1 receives NO sighting");
        c.False(deferSeen.TryGet(spawnKey, 3, LodSeenDays.WholeColumn, out _),
            "Opus #1 (R6): unloaded pre-settle quad 3 receives NO sighting");

        // Monotonicity on reconnect: pre-settle defer over a saved day-50.0 hold settling at 50.1
        // preserves the saved day-50.0 hold without writing backward or spamming SQLite.
        var reconSeen = new LodSeenDays();
        reconSeen.Stamp(spawnKey, 0, LodSeenDays.WholeColumn, 50.0, Array.Empty<ulong>());
        var reconPending = new HashSet<(long Key, int Quadrant)>();
        LodSightings.DeferWholeColumn(reconPending, spawnKey, 0);
        saved.Clear();
        LodSightings.FlushPendingWholeColumns(reconPending, reconSeen, (_, _) => true, 50.1, LodFruitSeason.StepDays, Save);
        c.True(reconSeen.TryGet(spawnKey, 0, LodSeenDays.WholeColumn, out var reconHold) && reconHold.Day == 50.0
            && saved.Count == 0,
            "Opus #1 (R6): settling within StepDays of a saved hold preserves it monotonically");

        // Sol #1 (Round 7): Complete pre-settle capture queues pending hold, then a partial
        // post-settle eligible recapture MUST NOT drop the pending hold before flush!
        var partialSeqSeen = new LodSeenDays();
        var partialSeqPending = new HashSet<(long Key, int Quadrant)>();
        int q0MissingCol = LodSection.ColumnIndex(0, 0);
        c.False(LodSightings.NoteOrDeferWholeColumn(partialSeqSeen, partialSeqPending,
            spawnKey, 0, day: 0.0, LodFruitSeason.StepDays, Save, captured: null, now: 0.0,
            allowFreshStamp: false, deferIfWithheld: true),
            "Sol #1 (R7): complete pre-settle capture defers without stamping day 0");
        c.True(partialSeqPending.Contains((spawnKey, 0)), "pending hold is queued");
        c.False(LodSightings.NoteOrDeferWholeColumn(partialSeqSeen, partialSeqPending,
            spawnKey, 0, day: 50.25, LodFruitSeason.StepDays, Save,
            captured: col => col != q0MissingCol, now: 50.25,
            allowFreshStamp: true, deferIfWithheld: false),
            "Sol #1 (R7): partial post-settle recapture does not stamp");
        c.True(partialSeqPending.Contains((spawnKey, 0)),
            "Sol #1 (R7): partial post-settle recapture leaves the pending complete hold intact");
        var seqFlushed = LodSightings.FlushPendingWholeColumns(
            partialSeqPending, partialSeqSeen, (_, _) => true, 50.25, LodFruitSeason.StepDays, Save);
        c.True(seqFlushed.Contains(spawnKey)
            && partialSeqSeen.TryGet(spawnKey, 0, LodSeenDays.WholeColumn, out var seqHold)
            && seqHold.Day == 50.25,
            "Sol #1 (R7): subsequent flush stamps the preserved pending hold at settled day 50.25");

        // Sol #2 (Round 5): When packed per-face ObservedCapBit is active, LodClimateField keeps
        // the real snow line instead of overwriting the 64-block cell with sentinel 255.
        c.False(LodTerrainRenderer.ShouldSuppressClimateSnowLineForObservation(
            packedPerFaceObservationActive: true, cellCenterObserved: true),
            "Sol #2 (R5): packed path keeps real snow line in climateField so unobserved sibling quadrants keep snow caps");
        c.True(LodTerrainRenderer.ShouldSuppressClimateSnowLineForObservation(
            packedPerFaceObservationActive: false, cellCenterObserved: true),
            "Sol #2 (R5): legacy unpacked fallback retains cell-centre observation sentinel");
        var mixedClimate = new LodClimateField(4);
        mixedClimate.BeginRefresh(32, 32, minSnowY: 0f, maxSnowY: 255f);
        LodClimateField.SeasonalSampler packedSampler = (int bx, int bz, out byte t, out byte r, out float snowLine, out bool obs) =>
        {
            t = 128; r = 128; snowLine = 50f;
            obs = LodTerrainRenderer.ShouldSuppressClimateSnowLineForObservation(
                packedPerFaceObservationActive: true, cellCenterObserved: true);
            return true;
        };
        for (int row = 0; row < mixedClimate.RefreshRowCount; row++)
            mixedClimate.RefreshRow(row, packedSampler);
        mixedClimate.CompleteRefresh();
        c.True(mixedClimate.TrySnowLineAt(32, 32, out float mixedSnowLine)
            && MathF.Abs(mixedSnowLine - 50f) < 1.5f,
            $"Sol #2 (R5): packed-mode LodClimateField preserves real snowLine=50 even when cell centre is observed (got {mixedSnowLine:F1})");

        // ClearWholeColumnSightings wipes WholeColumn across all sections while keeping fruit sightings intact!
        LodSightings.NoteWholeColumn(seen, key, 2, 55.0, LodFruitSeason.StepDays, Save, null, 55.0, allowFreshStamp: true);
        var cleared = seen.ClearWholeColumnSightings();
        c.Eq(1, cleared.Count, "ClearWholeColumnSightings removes exactly the WholeColumn entry");
        c.True(cleared[0] == (key, 2), "returns exact removed (key, quadrant)");
        c.True(seen.HasFruitSighting(key, 2), "fruit tree sighting survives ClearWholeColumnSightings");
    }

    static void StageC_ShaderAndRendererWiring(Check c)
    {
        string renderer = ReadSrc("Render", "LodTerrainRenderer.cs");
        string mod = ReadSrc("VintageHorizonsModSystem.cs");
        string subblock = ReadShader("shaderincludes", "lodsubblock.vsh");
        string surfColor = ReadShader("shaderincludes", "lodsurfacecolor.fsh");
        string fragBody = ReadShader("shaderincludes", "lodterrainbody.fsh");

        c.True(LodTerrainSamplerLayout.Bindings.Any(b => b.Name == "vhSnowField" && b.Unit == LodTerrainSamplerLayout.SnowField),
            "vhSnowField is registered in LodTerrainSamplerLayout");
        c.True(renderer.Contains("snowSampleClimate.Rainfall = snowSampleClimate.WorldgenRainfall;", StringComparison.Ordinal),
            "TrySampleSnowClimate resets Rainfall to WorldgenRainfall before ForSuppliedDate_TemperatureRainfallOnly");
        c.True(renderer.Contains("public const long PostJumpFreshGraceMs = 10_000;", StringComparison.Ordinal)
            && renderer.Contains("public const long JoinBaselineGraceMs = 1_500;", StringComparison.Ordinal)
            && renderer.Contains("public bool IsCalendarSettled(long nowMs)", StringComparison.Ordinal)
            && renderer.Contains("AllowsFreshSnowAtAcquisition", StringComparison.Ordinal)
            && renderer.Contains("AllowsFreshSnowAtApply", StringComparison.Ordinal)
            && renderer.Contains("prog.Uniform(\"vhSnowAccumMax\", snowField.EncodedAccumMax);", StringComparison.Ordinal)
            && renderer.Contains("cachedSnowRealClimate ??= TryRealClimate;", StringComparison.Ordinal)
            && mod.Contains("bool calendarSettled = renderer.IsCalendarSettled(nowMs);", StringComparison.Ordinal)
            && mod.Contains("pipeline.ShouldAllowFreshSnow =", StringComparison.Ordinal)
            && mod.Contains("LodSightings.NoteOrDeferWholeColumn(seenDays, pendingPreSettleWholeColumns", StringComparison.Ordinal)
            && mod.Contains("LodSightings.DropPendingWholeColumns(pendingPreSettleWholeColumns", StringComparison.Ordinal)
            && mod.Contains("LodSightings.FlushPendingWholeColumns(", StringComparison.Ordinal)
            && mod.Contains("LodSightings.InvalidateWholeColumn(seenDays, key, SaveSighting, changedQuads)", StringComparison.Ordinal)
            && mod.Contains("renderer.ClearSnowFreshnessBits();", StringComparison.Ordinal),
            "renderer and mod wire acquisition-time grace, pre-settle deferred stamping, single IsCalendarSettled prune gate, full vhSnowAccumMax, cached delegates, and quadrant-scoped foreign/jump invalidation");
        c.True(subblock.Contains("((heights ^ (heights >> 16u)) & 0x3FFFu)", StringComparison.Ordinal),
            "lodsubblock.vsh masks bits 15 (snowable) and 14 (observed) out of vhSubBlockProfile");
        c.True(surfColor.Contains("vhSnowChunkX = maskSectionOriginX + int(floor(sectionLocal.x / 32.0));", StringComparison.Ordinal)
            && surfColor.Contains("bool vhObservedSurface = (vhSurfaceFlags & 2) != 0;", StringComparison.Ordinal)
            && surfColor.Contains("vhSnowFresh = (columnBlocks <= 1.5) && ((vhSnowMeta & (1 << vhSnowQuad)) != 0);", StringComparison.Ordinal)
            && surfColor.Contains("if (!vhUsePredictedSnow && !vhHoldCapturedSnow && (vhObservedSurface || !vhSnowableSurface))", StringComparison.Ordinal)
            && surfColor.Contains("float vhAccumSpan = max(vhSnowAccumMax + 1.0, 2.6);", StringComparison.Ordinal)
            && renderer.Contains("ShouldSuppressClimateSnowLineForObservation(", StringComparison.Ordinal)
            && fragBody.Contains("vhHoldCapturedSnow", StringComparison.Ordinal),
            "shaders enforce L0-only freshness independent of snowability, per-quad observation bit 14 even when vhSnowFieldEnabled == 0, and full vhSnowAccumMax decoding");

        string[] packedVerts =
        {
            Path.Combine("shaderincludes", "lodterrainbody.vsh"),
            Path.Combine("shaders", "lodterrainpackeddepth.vsh"),
            Path.Combine("shaders", "lodterrainpackedouterdepth.vsh"),
            Path.Combine("shaders", "lodterrainpackedsoliddepth.vsh"),
            Path.Combine("shaders", "lodshadowmap.vsh"),
        };
        foreach (string rel in packedVerts)
        {
            string src = ReadShader(rel);
            c.True(src.Contains("float vhY1 = vhFace < 2u ? vhY0 : float(vhHeights >> 16u) * 0.25;", StringComparison.Ordinal),
                $"{rel} normalizes Top/Bottom vhY1 to vhY0 so snowable bit 15 cannot distort vertex height");
        }

        // 0.5.4-dev.48: Vanilla frost & all-season grass seam pattern sync.
        LodTerrainRenderer.SplitPlayerReferencePos(null, 1_024_000, 1_024_000,
            out int defCx, out int defCz, out float defRx, out float defRy, out float defRz);
        c.Eq(16000, defCx, "null playerReferencePos defaults X chunk to MapSizeX/2 / 32");
        c.Eq(16000, defCz, "null playerReferencePos defaults Z chunk to MapSizeZ/2 / 32");
        c.Near(0f, defRx, 1e-6f, "default X remainder is 0");
        c.Near(0f, defRy, 1e-6f, "default Y remainder is 0");
        c.Near(0f, defRz, 1e-6f, "default Z remainder is 0");

        LodTerrainRenderer.SplitPlayerReferencePos(new Vec3d(532_123.375, 0.0, -33.25), 1_024_000, 1_024_000,
            out int rebCx, out int rebCz, out float rebRx, out float rebRy, out float rebRz);
        c.Eq(16628, rebCx, "fractional rebase positive X floors chunk origin cleanly");
        c.Near(27.375f, rebRx, 1e-6f, "fractional rebase positive X keeps exact sub-chunk remainder");
        c.Eq(-2, rebCz, "negative Z floors chunk origin toward -infinity");
        c.Near(30.75f, rebRz, 1e-6f, "negative Z keeps non-negative remainder in [0, 32)");
        c.Near(0f, rebRy, 1e-6f, "Y remainder stays exact");

        // Per-page seasonal mipmaps (levels 1..3) stay strictly isolated per page (zero bleed
        // between a bright page 0 and dark page 1 even at mip level 3 = 16x2 per page).
        var mipPages = new LodSeasonMapPages();
        var map0 = new ColorMap
        {
            Code = "test-page-0",
            Padding = 0,
            OuterSize = new Size2i(LodSeasonMapPages.PageWidth, LodSeasonMapPages.PageHeight),
            Pixels = Enumerable.Repeat(unchecked((int)0xFF_F0_C0_40), LodSeasonMapPages.PageWidth * LodSeasonMapPages.PageHeight).ToArray(),
        };
        var map1 = new ColorMap
        {
            Code = "test-page-1",
            Padding = 0,
            OuterSize = new Size2i(LodSeasonMapPages.PageWidth, LodSeasonMapPages.PageHeight),
            Pixels = Enumerable.Repeat(unchecked((int)0xFF_10_20_80), LodSeasonMapPages.PageWidth * LodSeasonMapPages.PageHeight).ToArray(),
        };
        var rep0 = new Block { SeasonColorMapResolved = map0 };
        var rep1 = new Block { SeasonColorMapResolved = map1 };
        c.True(mipPages.Adopt(new Block?[] { rep0 }), "adopts initial single seasonal page");
        int v1 = mipPages.Version;
        c.True(LodTerrainRenderer.IsSeasonAtlasReady(true, v1, mipPages.Version),
            "uploaded v1 atlas matches published v1 page table");
        c.Near(1f, LodTerrainRenderer.EffectiveLeafSeasonVariation(true, v1, mipPages.Version, 1f), 1e-6f,
            "detailed seasonal sampling enabled when uploaded version matches published version");

        // Simulate atlas growth to 2 pages where base-level GPU upload fails: old 1-page atlas
        // remains alive, so detailed seasonal sampling must drop to 0 (averaged slot tint) until
        // the resized v2 atlas uploads cleanly, and retries wait out the cooldown.
        c.True(mipPages.Adopt(new Block?[] { rep0, rep1 }), "grows seasonal atlas to two pages (v2)");
        int v2 = mipPages.Version;
        c.True(v2 != v1, "growing the seasonal atlas advances its version");
        c.False(LodTerrainRenderer.IsSeasonAtlasReady(true, v1, v2),
            "failed resize leaves uploaded v1 behind published v2 -> detailed atlas sampling disabled");
        c.Near(0f, LodTerrainRenderer.EffectiveLeafSeasonVariation(true, v1, v2, 1f), 1e-6f,
            "failed resize falls back to averaged slot tint (leafSeasonVariation = 0) rather than indexing past old atlas");
        c.False(LodTerrainRenderer.ShouldAttemptSeasonAtlasUpload(
            mipPages.PageCount, true, v1, v2, 3, 3, nowMs: 1500, retryAfterMs: 2000),
            "failed upload backs off during retry cooldown instead of churning every frame");
        c.True(LodTerrainRenderer.ShouldAttemptSeasonAtlasUpload(
            mipPages.PageCount, true, v1, v2, 3, 3, nowMs: 2000, retryAfterMs: 2000),
            "upload retries automatically once cooldown elapses");
        c.True(LodTerrainRenderer.IsSeasonAtlasReady(true, v2, v2),
            "detailed seasonal sampling resumes once v2 atlas upload succeeds");
        c.Near(1f, LodTerrainRenderer.EffectiveLeafSeasonVariation(true, v2, v2, 1f), 1e-6f,
            "configured leafSeasonVariation restored after v2 upload succeeds");

        int[] mip3 = mipPages.BuildMipLevel(LodSeasonMapPages.MaxMipLevel, out int mw3, out int mh3);
        c.Eq(16, mw3, "mip level 3 width is 128 >> 3 = 16");
        c.Eq(4, mh3, "mip level 3 height is (16 >> 3) * 2 pages = 4");
        int expP0 = LodClimateMapPages.PackTexel(unchecked((int)0xFF_F0_C0_40));
        int expP1 = LodClimateMapPages.PackTexel(unchecked((int)0xFF_10_20_80));
        c.Eq(expP0, mip3[0], "mip level 3 page 0 row 0 matches page 0 colour exactly");
        c.Eq(expP0, mip3[1 * mw3 + 15], "mip level 3 page 0 bottom row never bleeds from page 1");
        c.Eq(expP1, mip3[2 * mw3 + 0], "mip level 3 page 1 top row never bleeds from page 0");
        c.Eq(expP1, mip3[3 * mw3 + 15], "mip level 3 page 1 bottom row matches page 1 colour exactly");

        string fragInputs = ReadShader("shaderincludes", "lodfragmentinputs.fsh");
        c.True(renderer.Contains("prog.Uniform(\"vhSeasonRel\", capi.Render.ShaderUniforms.SeasonRel);", StringComparison.Ordinal)
            && renderer.Contains("prog.Uniform(\"vhPlayerRefChunkX\", refChunkX);", StringComparison.Ordinal)
            && renderer.Contains("prog.Uniform(\"vhPlayerRefChunkZ\", refChunkZ);", StringComparison.Ordinal)
            && renderer.Contains("prog.Uniform(\"vhPlayerRefRem\", playerRefRemUniform);", StringComparison.Ordinal)
            && renderer.Contains("prog.Uniform(\"vhVanillaSeamSync\", VanillaSeamPatternSync ? 1 : 0);", StringComparison.Ordinal)
            && renderer.Contains("GL.BindSampler(LodTerrainSamplerLayout.SeasonColumn, seasonMipSampler);", StringComparison.Ordinal)
            && renderer.Contains("UploadSeasonAtlas(seasonMaxMip, out int uploadedMax);", StringComparison.Ordinal)
            && renderer.Contains("GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8,", StringComparison.Ordinal)
            && renderer.Contains("GL.TexImage2D(TextureTarget.Texture2D, level, PixelInternalFormat.Rgba8,", StringComparison.Ordinal)
            && !renderer.Contains("UploadOwnTexture(seasonPages.Texels, SeasonColumnUnit", StringComparison.Ordinal)
            && renderer.Contains("EffectiveLeafSeasonVariation(", StringComparison.Ordinal)
            && renderer.Contains("ShouldAttemptSeasonAtlasUpload(", StringComparison.Ordinal)
            && mod.Contains("renderer.VanillaSeamPatternSync", StringComparison.Ordinal)
            && fragInputs.Contains("vec3 seasonSampleGrad(int page, float uNorm, float vNorm, vec2 dUvDx, vec2 dUvDy)", StringComparison.Ordinal)
            && fragInputs.Contains("vec3 vhVanillaNoiseInt3(vec3 p0, vec3 p1, vec3 p2)", StringComparison.Ordinal)
            && fragInputs.Contains("vec3 vhVanillaNoiseHalfInt3(vec3 c0, vec3 c1, vec3 c2)", StringComparison.Ordinal)
            && fragInputs.Contains("vec3 vhVanillaNoiseSharedCell3(vec3 p0, vec3 p1, vec3 p2)", StringComparison.Ordinal)
            && fragInputs.Contains("void vhVanillaFaceTriangle(", StringComparison.Ordinal)
            && surfColor.Contains("vhVanillaNoiseSharedCell3(vhC0 / 24.0, vhC1 / 24.0, vhC2 / 24.0)", StringComparison.Ordinal)
            && surfColor.Contains("vhVanillaNoiseSharedCell3(vhC0 / 12.0, vhC1 / 12.0, vhC2 / 12.0)", StringComparison.Ordinal)
            && surfColor.Contains("vhVanillaNoiseHalfInt3(vhC0, vhC1, vhC2)", StringComparison.Ordinal)
            && surfColor.Contains("vhInSeamBand && vhVanillaSeamSync == 1", StringComparison.Ordinal),
            "dev.48 wires per-page mipmapped 128x(16*pages) seasonColumn with version-gated sampling, retry backoff, vanilla NearestMipmapLinear sampler, band-only 3-corner grass+frost sync, 4x int3 hash, and .dltint vanilla A/B toggle");
    }

    static string ReadSrc(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { GameAssemblies.RepoRoot, "VintageHorizons", "src" }.Concat(parts).ToArray()));

    static string ReadShader(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes" }.Concat(parts).ToArray()));
}
