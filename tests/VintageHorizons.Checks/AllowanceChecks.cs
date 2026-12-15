using VintageHorizons.Net;

namespace VintageHorizons.Checks;

public static class AllowanceChecks
{
    public static void Run(Check c)
    {
        c.Eq(1, LodTickAllowance.MaxPerTick(1), "a one-per-second rate still makes progress");
        c.Eq(1, LodTickAllowance.MaxPerTick(16), "the default sweep rate issues one per tick");
        c.Eq(4, LodTickAllowance.MaxPerTick(64), "a high rate rounds one tick's share upward");

        // A sweep loads only as fast as capture drains. Past the limit a swept column waits
        // longer than the engine keeps it loaded, and is dropped uncaptured.
        c.Eq(1, LodSavegameSweep.LoadsAllowed(1, 0, 0),
            "idle engine and capture queues let the sweep load at its rate");
        c.Eq(2, LodSavegameSweep.LoadsAllowed(4,
                LodSavegameSweep.MaxCaptureBacklogForLoads - 2, 0),
            "a nearly full capture queue admits only the loads it has room for");
        c.Eq(0, LodSavegameSweep.LoadsAllowed(4,
                LodSavegameSweep.MaxCaptureBacklogForLoads, 0),
            "a full capture queue holds the sweep");
        c.Eq(0, LodSavegameSweep.LoadsAllowed(4, 792, 0),
            "the owner's backed-up queue holds the sweep instead of going negative");
        c.Eq(0, LodSavegameSweep.LoadsAllowed(
                1, 0, LodSavegameSweep.YieldGeneratingChunks),
            "any real engine terrain demand holds the background priority load");

        var players = new LodPlayerTerrainActivity();
        c.False(players.MustYield(0), "a server with no players does not hold the sweep");
        players.BeginSample();
        players.Observe("one", 10, 20, 1_000);
        c.True(players.MustYield(1_000), "a joining player gets first claim on terrain loads");
        players.BeginSample();
        players.Observe("one", 10, 20, 5_999);
        c.True(players.MustYield(5_999), "an idle player retains the original quiet window");
        c.False(players.MustYield(6_000), "the sweep resumes after five quiet seconds");
        players.BeginSample();
        players.Observe("one", 11, 20, 7_000);
        c.True(players.MustYield(11_999), "crossing a chunk boundary restarts the quiet window");
        players.BeginSample();
        players.BeginSample();
        players.Observe("one", 11, 20, 13_000);
        c.True(players.MustYield(13_000), "a rejoining player gets a fresh quiet window");

        var low = new LodTickAllowance();
        c.Eq(1, low.Available(0, 8), "a new low-rate queue can serve one item immediately");
        low.Spend(1);
        c.Eq(0, low.Available(100, 8), "fractional credit does not spend early");
        c.Eq(1, low.Available(125, 8), "fractional credit reaches one at the configured rate");
        low.Spend(1);

        int issued = 0;
        for (long now = 175; now <= 1125; now += 50)
        {
            int available = low.Available(now, 8);
            issued += available;
            low.Spend(available);
        }
        c.Eq(8, issued, "normal ticks preserve the long-run per-second rate");

        var high = new LodTickAllowance();
        c.Eq(4, high.Available(0, 64), "initial credit is only one tick's high-rate share");
        high.Spend(4);
        c.Eq(3, high.Available(50, 64), "a 50ms tick accrues its fractional high-rate share");
        high.Spend(3);
        c.Eq(4, high.Available(10_000, 64), "a delayed tick cannot release catch-up work");
        high.Spend(4);
        c.Eq(3, high.Available(10_050, 64), "the tick after a delay resumes the normal rate");
        high.Spend(3);
        c.Eq(0, high.Available(9_000, 64), "a backwards clock jump grants no credit");

        var unused = new LodTickAllowance();
        c.Eq(2, unused.Available(0, 32), "the global default starts with a two-item ceiling");
        c.Eq(2, unused.Available(30_000, 32), "idle credit remains capped to one tick");

        c.Throws<ArgumentOutOfRangeException>(() => unused.Spend(3),
            "callers cannot overspend an allowance silently");

        // The player hold is a floor, not a stop. A walking player renews the quiet window
        // faster than it expires, so a hold that granted nothing would suspend the sweep for
        // as long as they keep moving; measured at 7 sections/min on 2026-09-19 (G234).
        c.Eq(2, LodSavegameSweep.FloorPerSecond(16),
            "the default 16/s sweep keeps a 2/s floor while a player holds it");
        c.Eq(1, LodSavegameSweep.FloorPerSecond(1),
            "the slowest configured sweep still keeps a one-per-second floor");
        c.Eq(8, LodSavegameSweep.FloorPerSecond(64),
            "the floor scales with the configured rate rather than being a fixed constant");
        c.True(LodSavegameSweep.FloorPerSecond(16) < 16,
            "the floor is a reduction; a hold must still cost the sweep most of its rate");

        // The floor is drawn from its own allowance, which only a held tick spends. A long
        // hold must not let it accumulate into a burst when movement stops.
        var floor = new LodTickAllowance();
        int floorRate = LodSavegameSweep.FloorPerSecond(16);
        c.Eq(1, floor.Available(0, floorRate), "a held tick may issue one column at the floor");
        floor.Spend(1);
        c.Eq(0, floor.Available(50, floorRate), "the floor does not grant on every 50ms tick");
        c.Eq(1, floor.Available(500, floorRate), "the floor grants again at its own rate");
        floor.Spend(1);
        c.Eq(1, floor.Available(600_000, floorRate),
            "ten minutes of holding cannot release a catch-up burst at the floor");

        BurstWindow(c);
        CaptureLedger(c);
        SweepDecision(c);
        SweepOrder(c);
        SweepAbsenceSample(c);
        ImportProgress(c);
        AuditRules(c);
        SettledClaims(c);
        ImportTallyOneState(c);
        SweepPlanDec9Fixture(c);
        SweepPlanEdgeCases(c);
        SweepPlanReSortAndRetry(c);
        ImportDistanceBands(c);
        CompletionRate(c);
        PresenterZeroPaceAndCompletion(c);
        LedgerWithoutIndexFingerprint(c);
        SweepLifecycle(c);
        SweepDrainAndStop(c);
        StaleDurableRowDoesNotSatisfyRecapture(c);
        OffThreadClassification(c);
    }

    /// <summary>A 150 ms burst window lets 32/s survive 66-100 ms server ticks.</summary>
    static void BurstWindow(Check c)
    {
        c.Eq(5, LodTickAllowance.MaxPerTick(32, 150), "a 150 ms window at 32/s holds 5");
        c.Eq(2, LodTickAllowance.MaxPerTick(32), "the one-argument cap is unchanged");

        double Rate(Func<int, int> tick)
        {
            var a = new LodTickAllowance(150);
            long now = 0, issued = 0;
            int n = 0;
            int first = a.Available(now, 32);
            a.Spend(first);
            for (; now < 60_000; n++)
            {
                now += tick(n);
                int got = a.Available(now, 32);
                issued += got;
                a.Spend(got);
            }
            return issued * 1000.0 / now;
        }
        foreach ((string name, Func<int, int> tick) in new (string, Func<int, int>)[]
        {
            ("66 ms", _ => 66), ("82 ms", _ => 82), ("50-100 ms", n => 50 + (n * 37) % 51),
        })
        {
            double rate = Rate(tick);
            c.True(Math.Abs(rate - 32) <= 0.64, "32/s over " + name + " ticks sustains " + rate.ToString("F2") + "/s");
        }
        c.True(Rate(_ => 82) > 24.5 + 1, "the burst window beats the 24.5/s the one-tick cap clips to");

        var stall = new LodTickAllowance(150);
        stall.Spend(stall.Available(0, 32));
        c.Eq(5, stall.Available(5_000, 32), "a 5 s stall grants one burst cap, not a catch-up");

        var plain = new LodTickAllowance();
        var explicit50 = new LodTickAllowance(50);
        var tiny = new LodTickAllowance(1);
        c.True(plain.Available(0, 32) == 2 && explicit50.Available(0, 32) == 2 && tiny.Available(0, 32) == 2,
            "the default and anything under one tick keep the one-tick cap");
    }

    static string ReadSweepSource() => File.ReadAllText(Path.Combine(
        GameAssemblies.RepoRoot, "VintageHorizons", "src", "Net", "LodSavegameSweep.cs"));

    /// <summary>
    /// One pending state and one removal per coordinate. Movement, a re-sort or a retry reaching
    /// the same column again must never debit another column in the same 512-block cell.
    /// </summary>
    static void ImportTallyOneState(Check c)
    {
        long a = LodColumnMap.Key(2, 3);
        long b = LodColumnMap.Key(4, 5);          // same 16 x 16 cell as a
        long stranger = LodColumnMap.Key(6, 7);   // same cell, never counted
        long elsewhere = LodColumnMap.Key(-40, 90);

        var tally = new LodImportTally();
        c.True(tally.Add(a), "a column is counted once");
        c.False(tally.Add(a), "counting the same column again changes nothing");
        c.Eq(1, tally.Pending, "a duplicate add does not double-count");
        c.Eq(1, tally.Started, "nor inflate the started figure");
        tally.Add(b);
        tally.Add(elsewhere);
        c.Eq(3, tally.Pending, "three distinct columns are pending");

        c.False(tally.Remove(stranger),
            "removing an uncounted key in an occupied cell is refused");
        c.Eq(3, tally.Pending, "and does not debit the columns that are counted there");
        c.True(tally.IsPending(a) && tally.IsPending(b), "both counted columns are still pending");

        c.True(tally.Remove(a), "a counted column is removed");
        c.False(tally.Remove(a), "a second removal of it - a retry - is refused");
        c.Eq(2, tally.Pending, "a retry cannot debit the neighbour");
        c.True(tally.IsPending(b), "the neighbour in the same cell is untouched");
        c.Eq(2, tally.Histogram(0, 0).Sum(),
            "the histogram agrees with the pending count after a refused removal");

        // Re-adding after a removal is a new pending state (a column recaptured later).
        c.True(tally.Add(a), "a removed column can be counted again");
        c.Eq(3, tally.Pending, "and counts once");
        tally.Clear();
        c.Eq(0, tally.Pending + tally.Started, "clearing forgets every key");
        c.True(tally.Add(a), "so a cleared tally counts a key afresh");
    }

    /// <summary>
    /// A world shaped like the owner's Dec 9 warm session: 47,441 explored columns, 35,033 of
    /// them already matching the cache, 12,292 on the frontier - leaving exactly 116 to load.
    /// The old estimate counted every explored column not matched, 12,408.
    /// </summary>
    static void SweepPlanDec9Fixture(Check c)
    {
        var exists = new LodColumnMap();
        var interior = new List<long>();

        // A 187 x 187 interior and a 12 x 15 one, each inside a four-column ring of frontier,
        // far apart; the rest of the 12,292 frontier columns are lone explored columns.
        void Block(int x0, int z0, int w, int h)
        {
            for (int x = x0 - 4; x < x0 + w + 4; x++)
            for (int z = z0 - 4; z < z0 + h + 4; z++)
                exists.Add(x, z);
            for (int x = x0; x < x0 + w; x++)
            for (int z = z0; z < z0 + h; z++)
                interior.Add(LodColumnMap.Key(x, z));
        }
        Block(10, 10, 187, 187);
        Block(1000, 1000, 12, 15);
        int ring = (187 + 8) * (187 + 8) - 187 * 187 + (12 + 8) * (15 + 8) - 12 * 15;
        int lone = 12_292 - ring;
        for (int n = 0; n < lone; n++) exists.Add(5000 + 10 * (n % 100), 5000 + 10 * (n / 100));
        c.Eq(47_441, exists.Count, "the fixture explores 47,441 columns");

        var prints = new Dictionary<long, ulong>();
        var captured = new Dictionary<long, ulong>();
        foreach (long key in exists.KeysSnapshot()) prints[key] = (ulong)key | 1;
        for (int i = 116; i < interior.Count; i++) captured[interior[i]] = prints[interior[i]];
        c.Eq(35_033, captured.Count, "35,033 columns match the cache");
        var ledger = new LodCaptureLedger(captured);
        ledger.SetSavegame(prints);

        LodSweepPlan plan = LodSweepPlan.Classify(exists.KeysSnapshot(), exists, ledger);
        c.Eq(116, plan.LoadKeys.Count, "the estimate starts at the 116 columns that need loading");
        c.Eq(12_292, plan.FrontierKeys.Count, "the frontier is classified, not counted as work");
        c.Eq(35_033, plan.AlreadyCapturedCount, "matches are recognised");
        c.Eq(47_441, plan.ExistingKeys.Count, "every real column is carried for snow maintenance");
        c.Eq(0, plan.LoadKeys.Intersect(plan.FrontierKeys).Count(), "work and frontier never overlap");
        c.True(plan.LoadKeys.All(k => !ledger.AlreadyCaptured(k)), "no matched column is work");

        var tally = new LodImportTally();
        foreach (long key in plan.LoadKeys) tally.Add(key);
        c.Eq(116, tally.Pending, "the import status begins at 116 pending columns");
        c.Eq(116, tally.Started, "and 116 started");
        c.Eq(116, tally.Histogram(0, 0).Sum(), "the bands account for all of them");
        c.True(plan.FrontierKeys.All(k => !tally.IsPending(k)), "no frontier column is pending");

        // Snow: matches and edges stay candidates (the regression that surfaces months later).
        var snow = new LodSnowRefreshScheduler();
        foreach (long key in plan.ExistingKeys)
            snow.Add(LodColumnMap.KeyCx(key), LodColumnMap.KeyCz(key), 16);
        c.Eq(47_441, snow.Count, "every explored column is registered, matches and edges included");

        // The absence check samples beside the frontier the plan found.
        List<long> sample = exists.AbsentBesideFrontier(plan.FrontierKeys, 64);
        c.True(sample.Count > 0 && sample.All(k => !exists.Contains(
                LodColumnMap.KeyCx(k), LodColumnMap.KeyCz(k))),
            "the frontier keys feed an absence sample of positions that do not exist");
    }

    static void SweepPlanEdgeCases(Check c)
    {
        var none = LodSweepPlan.Classify(Array.Empty<long>(), new LodColumnMap(), new LodCaptureLedger());
        c.Eq(0, none.LoadKeys.Count + none.FrontierKeys.Count + none.ExistingKeys.Count,
            "a world with nothing explored has no work");

        // All frontier: lone columns have no complete neighbourhood.
        var map = new LodColumnMap();
        var keys = new List<long>();
        for (int i = 0; i < 20; i++)
        {
            map.Add(i * 20, 0);
            keys.Add(LodColumnMap.Key(i * 20, 0));
        }
        LodSweepPlan frontier = LodSweepPlan.Classify(keys, map, new LodCaptureLedger());
        c.Eq(0, frontier.LoadKeys.Count, "an all-frontier world has no work");
        c.Eq(20, frontier.FrontierKeys.Count, "and keeps every real position for the absence check");
        c.Eq(20, frontier.ExistingKeys.Count, "and for snow");
        var tally = new LodImportTally();
        foreach (long key in frontier.LoadKeys) tally.Add(key);
        c.Eq(0, tally.Started, "zero-work: nothing started, so no import status is ever sent");

        // A key the map does not hold is neither work nor frontier.
        LodSweepPlan ghost = LodSweepPlan.Classify(new[] { LodColumnMap.Key(7, 7) }, map,
            new LodCaptureLedger());
        c.Eq(0, ghost.ExistingKeys.Count, "an absent position is not a real column");

        // Merging columns the game loaded while the index was being read.
        var indexed = new LodColumnMap();
        for (int x = 0; x < 9; x++)
        for (int z = 0; z < 9; z++)
            indexed.Add(x, z);
        var observed = new LodColumnMap();
        observed.Add(500, 500);        // loaded during indexing, newer than the read
        observed.Add(4, 4);            // already in the index
        c.Eq(1, LodSweepPlan.MergeObserved(indexed, observed), "only the column the index lacked is new");
        c.True(indexed.Contains(500, 500), "a column observed while indexing is not lost");
        c.True(indexed.Contains(8, 8) && indexed.Count == 82, "and everything indexed is kept");
        c.Eq(EnumColumnAction.Load, indexed.Classify(4, 4), "the merged map still classifies by neighbourhood");
        c.Eq(EnumColumnAction.SkipFrontier, indexed.Classify(500, 500), "and the lone observed column is frontier");
    }

    /// <summary>
    /// Re-sorting and retrying never change what is pending: each visited work key leaves the
    /// tally exactly once however many times it is reached.
    /// </summary>
    static void SweepPlanReSortAndRetry(Check c)
    {
        var map = new LodColumnMap();
        for (int x = 0; x < 28; x++)
        for (int z = 0; z < 28; z++)
            map.Add(x, z);
        long[] all = map.KeysSnapshot();
        LodSweepPlan plan = LodSweepPlan.Classify(all, map, new LodCaptureLedger());
        c.Eq(400, plan.LoadKeys.Count, "a 28 x 28 block has a 20 x 20 interior of work");

        var tally = new LodImportTally();
        foreach (long key in plan.LoadKeys) tally.Add(key);

        var order = new LodSweepOrder();
        order.Begin(all, new[] { (0, 0) });
        WaitForSort(order);
        int removed = 0;
        void VisitAndComplete(int count)
        {
            for (int i = 0; i < count && order.TryPeek(out long key); i++)
            {
                order.Advance();
                if (tally.Remove(key)) removed++;
                tally.Remove(key);   // a retry of the same column
            }
        }
        VisitAndComplete(300);
        order.Resort(new[] { (27, 27) });
        VisitAndComplete(100);
        WaitForSort(order);
        VisitAndComplete(10_000);
        c.True(order.Finished, "the re-sorted pass finishes");
        c.Eq(400, removed, "each work key completed exactly once across the re-sort and retries");
        c.Eq(0, tally.Pending, "nothing is left pending, and the count never went below zero");
    }

    /// <summary>
    /// Per-player bands: a limited Cache distance sees only its own surroundings, an unlimited
    /// one sees everything, and two players far apart each get their own picture.
    /// </summary>
    static void ImportDistanceBands(Check c)
    {
        var tally = new LodImportTally();
        for (int i = 0; i < 40; i++) tally.Add(LodColumnMap.Key(1000 + i % 8, 1000 + i / 8));   // near A
        for (int i = 0; i < 60; i++) tally.Add(LodColumnMap.Key(3000 + i % 10, 1000 + i / 10)); // near B
        double ax = 1000 * 32, az = 1000 * 32, bx = 3000 * 32, bz = 1000 * 32;

        int[] forA = tally.Histogram(ax, az), forB = tally.Histogram(bx, bz);
        c.Eq(100, forA.Sum(), "each player's bands account for every pending column");
        c.Eq(40, LodImportView.PendingWithin(forA, 4096), "A's limited distance sees A's land only");
        c.Eq(60, LodImportView.PendingWithin(forB, 4096), "B's limited distance sees B's land only");
        c.Eq(100, LodImportView.PendingWithin(forA, 0), "an unlimited distance sees both");
        c.Eq(100, LodImportView.PendingWithin(forB, 0), "for either player");
        c.True(LodImportView.PendingWithin(forA, 65_536) == 100,
            "a distance past the 32,768 band reaches the far band");
        c.Eq(0, LodImportView.PendingWithin(null, 4096), "no status means nothing pending");
    }

    /// <summary>
    /// The pace is fed completed imports. It stays 0 while starting and while nothing completes,
    /// so clients fall back to their assumed pace instead of an absurd estimate.
    /// </summary>
    static void CompletionRate(Check c)
    {
        var meter = new LodRateMeter();
        meter.Note(0, 0);
        meter.Note(10_000, 0);
        c.Eq(0.0, meter.PerSecond, "startup: nothing measured, nothing claimed");
        for (long t = 15_000; t <= 60_000; t += 5_000) meter.Note(t, 0);
        c.Eq(0.0, meter.PerSecond, "a stall - loads submitted, none completed - reads 0, not a made-up pace");

        // Completion starts at 10 a second after the stall; the window spans both.
        for (long t = 65_000; t <= 120_000; t += 5_000) meter.Note(t, (t - 60_000) / 1000 * 10);
        double span = meter.PerSecond;
        c.True(span > 4.5 && span < 5.5,
            "the rolling window averages across the stall and the recovery (about 5/s): " + span);

        for (long t = 125_000; t <= 300_000; t += 5_000) meter.Note(t, (t - 60_000) / 1000 * 10);
        c.Near(10.0, meter.PerSecond, 0.01, "steady completion reads its true pace once the window moves on");

        meter.Clear();
        c.Eq(0.0, meter.PerSecond, "a cleared meter claims nothing");
        meter.Note(0, 500);
        meter.Note(5_000, 500);
        c.Eq(0.0, meter.PerSecond, "a short window claims nothing");
    }

    /// <summary>The client's side of the contract is unchanged, and is pinned here.</summary>
    static void PresenterZeroPaceAndCompletion(Check c)
    {
        AssistImportStatus Status(int nearby, double pace) => new()
        {
            Active = true, BandBlocks = LodImportStatusBands.BandBlocks,
            PendingByBand = new[] { nearby }.Concat(new int[LodImportStatusBands.Count - 1]).ToArray(),
            ColumnsPerSecond = pace,
        };

        var view = new LodImportPresenter();
        view.Step(Status(6000, 0), 8192, 0);
        c.False(view.PaceMeasured, "a zero pace is not a measurement");
        c.Near(6000 / LodImportView.AssumedColumnsPerSecond, view.SecondsNearby, 1e-9,
            "the client substitutes its assumed 8 columns a second");
        c.True(view.OverlayText?.Contains("working out the time left") == true,
            "and says it is working out the time rather than quoting one");
        c.True(view.PopupDue, "a 750 second import still earns the popup at the assumed pace");

        view.Step(Status(3000, 12), 8192, 1_000);
        c.True(view.PaceMeasured, "a positive pace is taken as measured");
        c.Near(250.0, view.SecondsNearby, 1e-9, "and used as it is");

        view.Step(Status(0, 0), 8192, 2_000);
        c.Eq(0, view.PendingNearby, "nothing pending nearby is complete, whatever the pace");
        c.Eq("Explored land nearby is imported", view.OverlayText, "and says so");

        var far = new LodImportPresenter();
        AssistImportStatus farOnly = Status(0, 0);
        farOnly.PendingByBand[30] = 9_999;
        far.Step(farOnly, 8192, 0);
        c.True(far.OverlayText == null, "work outside the player's distance is not their import");
    }

    /// <summary>
    /// A column submitted without an index-time fingerprint still settles after the next save,
    /// and a flush with no re-read available records nothing for it.
    /// </summary>
    static void LedgerWithoutIndexFingerprint(Check c)
    {
        long known = LodColumnMap.Key(1, 1);
        long unknown = LodColumnMap.Key(2, 2);   // not in the startup read
        var captured = new Dictionary<long, ulong>();
        var ledger = new LodCaptureLedger(captured);
        ledger.SetSavegame(new Dictionary<long, ulong> { [known] = 41 });
        ledger.Submitted(known);
        ledger.Submitted(unknown);
        ledger.MarkCaptured(known);
        ledger.MarkCaptured(unknown);
        c.Eq(2, ledger.Pending, "both are followed to durability");

        var handed = new Dictionary<long, ulong?>();
        c.Eq(2, ledger.TakeDurableEntries(_ => true, 8, (k, p) => handed[k] = p),
            "both leave the waiting set once durable");
        c.Eq(41UL, handed[known] ?? 0, "the known column keeps its index-time fingerprint");
        c.True(handed[unknown] == null, "the unknown one carries none - not a zero");
        c.Eq(0, captured.Count, "nothing is claimed until the caller decides");

        // The post-save re-read supplies the fingerprint the index never had.
        ledger.Claim(unknown, 9_001);
        c.True(ledger.AlreadyCaptured(unknown), "a re-read after the save earns it a real claim");
        c.Eq(9_001UL, captured[unknown], "recording what the file held then");

        // The legacy form skips a column without a fingerprint rather than invent one.
        var legacy = new LodCaptureLedger();
        legacy.Submitted(unknown);
        legacy.MarkCaptured(unknown);
        int calls = 0;
        c.Eq(1, legacy.TakeDurable(_ => true, 8, (_, _) => calls++),
            "the older form still drains the waiting set");
        c.Eq(0, calls, "but never hands a fingerprintless column to a claim");

        string source = ReadSweepSource();
        c.True(source.Contains("if (print is not ulong held) continue;", StringComparison.Ordinal),
            "the end-of-session flush skips settling columns that have no index-time fingerprint");
        c.True(source.Contains("if (canRefresh) settling[key] = print;", StringComparison.Ordinal),
            "a fingerprintless column still enters settling when a post-save re-read is possible");
    }

    /// <summary>
    /// The two lifecycle fixes. The sweep itself needs a game process, so the decision rule is
    /// checked directly and the ordering that depends on it is read from the source.
    /// </summary>
    static void SweepLifecycle(Check c)
    {
        c.False(LodSavegameSweep.ShouldStopAfterStartup(false, 16, true),
            "an audit-only server keeps the sweep's tick listener, and with it the audit");
        c.False(LodSavegameSweep.ShouldStopAfterStartup(true, 0, true),
            "snow refresh keeps it too");
        c.False(LodSavegameSweep.ShouldStopAfterStartup(true, 16, true), "and so do both");
        c.True(LodSavegameSweep.ShouldStopAfterStartup(false, 0, true),
            "with both arms off there is nothing left to tick for");
        c.True(LodSavegameSweep.ShouldStopAfterStartup(false, 16, false),
            "an audit with no savegame read path cannot run, so it keeps nothing alive");

        string source = ReadSweepSource();
        int step = source.IndexOf("void Step()", StringComparison.Ordinal);
        int end = source.IndexOf("void ObservePlayerTerrainActivity", step, StringComparison.Ordinal);
        c.True(step >= 0 && end > step, "Step is found in the source");
        string body = source.Substring(step, end - step);
        int collect = body.IndexOf("CollectReadPathResults();", StringComparison.Ordinal);
        int commit = body.IndexOf("CommitDurableFingerprints();", StringComparison.Ordinal);
        int claims = body.IndexOf("StepClaimRefresh(now);", StringComparison.Ordinal);
        int guard = body.IndexOf("if (verifying) return;", StringComparison.Ordinal);
        c.True(collect >= 0 && collect < commit && commit < claims && claims < guard,
            "claim answers, durable captures and claim refresh all drain before verification returns");
        c.False(body.Contains("if (!active || verifying) return;", StringComparison.Ordinal),
            "verification no longer short-circuits the tick before them");
        c.True(body.Contains("ShouldStopNow(Done, AutomaticSnowRefresh, auditPerSecond, UsedSavegameIndex,",
                StringComparison.Ordinal),
            "Step stops the listener through the rule, not on snow refresh alone");
        int finish = source.IndexOf("void Finish(LodAbsenceVerifier verified)", StringComparison.Ordinal);
        int finishEnd = source.IndexOf("internal static bool ShouldStopAfterStartup", finish, StringComparison.Ordinal);
        c.True(finish >= 0 && finishEnd > finish
                && !source.Substring(finish, finishEnd - finish).Contains(" Stop();", StringComparison.Ordinal),
            "Finish no longer stops the listener while captures or claims may be in flight");
    }

    /// <summary>
    /// The listener outlives the load pass while a capture is awaited or a claim is settling,
    /// whichever background arms are on.
    /// </summary>
    static void SweepDrainAndStop(Check c)
    {
        // Stop rule: nothing in flight, startup done, no arm needing the listener.
        c.True(LodSavegameSweep.ShouldStopNow(true, false, 0, true, 0, 0),
            "done, arms off, nothing in flight: stop");
        c.False(LodSavegameSweep.ShouldStopNow(true, false, 0, true, 3, 0),
            "an awaited capture keeps the listener alive even with snow refresh and audit off");
        c.False(LodSavegameSweep.ShouldStopNow(true, false, 0, true, 0, 2),
            "so does a settling claim");
        c.False(LodSavegameSweep.ShouldStopNow(true, false, 0, true, 0, 0, pendingFrontierAudits: 1),
            "so does a frontier audit recapture waiting for direct-import credit");
        c.False(LodSavegameSweep.ShouldStopNow(false, false, 0, true, 0, 0),
            "and the load pass not being done");
        c.False(LodSavegameSweep.ShouldStopNow(true, true, 0, true, 0, 0),
            "an arm that needs the listener still keeps it");

        // Drain: waits for durable captures, bounded.
        long t0 = 1_000;
        long stall = LodSavegameSweep.DrainStallTimeoutMs;
        c.Eq(LodSavegameSweep.EnumDrain.Drained,
            LodSavegameSweep.EvaluateDrain(true, 0, 0, t0, t0), "nothing outstanding: drained");
        c.Eq(LodSavegameSweep.EnumDrain.Drained,
            LodSavegameSweep.EvaluateDrain(false, 5, 0, t0 + stall * 10, t0),
            "completion that cannot be followed never holds the sweep");
        c.Eq(LodSavegameSweep.EnumDrain.Waiting,
            LodSavegameSweep.EvaluateDrain(true, 5, 0, t0 + 1_000, t0),
            "captures outstanding: still draining");
        c.Eq(LodSavegameSweep.EnumDrain.Waiting,
            LodSavegameSweep.EvaluateDrain(true, 5, 0, t0 + stall - 1, t0),
            "and until the stall timeout");
        c.Eq(LodSavegameSweep.EnumDrain.Waiting,
            LodSavegameSweep.EvaluateDrain(true, 5, 4, t0 + stall * 3, t0),
            "a capture still queued is progress to come, not a stall");
        c.Eq(LodSavegameSweep.EnumDrain.TimedOut,
            LodSavegameSweep.EvaluateDrain(true, 5, 0, t0 + stall, t0),
            "outstanding, nothing queued and no completion for the timeout: give up");

        // A failed final write never completes: abandoning leaves it unclaimed and retryable.
        long stuck = LodColumnMap.Key(3, 3);
        long done = LodColumnMap.Key(4, 4);
        var captured = new Dictionary<long, ulong>();
        var ledger = new LodCaptureLedger(captured);
        ledger.SetSavegame(new Dictionary<long, ulong> { [stuck] = 1, [done] = 2 });
        ledger.Submitted(stuck);
        ledger.Submitted(done);
        ledger.MarkCaptured(stuck);
        ledger.MarkCaptured(done);
        c.Eq(1, ledger.TakeDurable(k => k == done, 8, ledger.Claim), "one write lands");
        c.Eq(1, ledger.Pending, "one is stuck and keeps the drain waiting");
        c.Eq(1, ledger.AbandonAwaiting(), "the timeout abandons it");
        c.Eq(0, ledger.Pending, "nothing is left to drain");
        c.False(ledger.AlreadyCaptured(stuck), "and it is never claimed, so the next start retries it");

        // Wiring, read from the source: the order is exhausted -> drain -> verify, and the
        // status reports the shortfall rather than a finish.
        string source = ReadSweepSource();
        int drain = source.IndexOf("if (!StepDrain(now)) return;", StringComparison.Ordinal);
        int verify = source.IndexOf("verifying = true;", drain, StringComparison.Ordinal);
        c.True(drain >= 0 && verify > drain, "verification starts only after the drain");
        c.True(source.Contains("(Done || verifying) && ImportIncomplete == 0", StringComparison.Ordinal),
            "an import that gave up is never reported finished");
    }

    /// <summary>
    /// A durable row left by an earlier capture must not satisfy a recapture that has not run.
    /// </summary>
    static void StaleDurableRowDoesNotSatisfyRecapture(Check c)
    {
        long key = LodColumnMap.Key(8, 9);
        var captured = new Dictionary<long, ulong>();
        var ledger = new LodCaptureLedger(captured);
        ledger.SetSavegame(new Dictionary<long, ulong> { [key] = 70 });

        ledger.Submitted(key);
        c.Eq(0, ledger.TakeDurable(_ => true, 8, ledger.Claim),
            "an already-durable stale row does not complete a fresh submission");
        c.Eq(1, ledger.Pending, "it keeps waiting for the capture to be applied");
        c.False(ledger.AlreadyCaptured(key), "and nothing is claimed");

        ledger.MarkCaptured(LodColumnMap.Key(1, 1));
        c.Eq(0, ledger.TakeDurable(_ => true, 8, ledger.Claim), "marking another column changes nothing");

        ledger.MarkCaptured(key);
        c.Eq(0, ledger.TakeDurable(_ => false, 8, ledger.Claim), "applied but not yet durable still waits");
        c.Eq(1, ledger.TakeDurable(_ => true, 8, ledger.Claim),
            "once the capture is applied, an unchanged row completes it immediately");
        c.True(ledger.AlreadyCaptured(key), "and the claim is taken");

        // Resubmitting starts the wait again and rejects captures scheduled before submission.
        ledger.Submitted(key, afterSequence: 42);
        c.Eq(0, ledger.TakeDurable(_ => true, 8, ledger.Claim), "a resubmission needs a new capture");
        ledger.MarkCaptured(key, sequence: 41);
        c.Eq(0, ledger.TakeDurable(_ => true, 8, ledger.Claim),
            "an older in-flight capture scheduled before submission cannot satisfy the new request");
        ledger.MarkCaptured(key, sequence: 42);
        c.Eq(0, ledger.TakeDurable(_ => true, 8, ledger.Claim),
            "a capture at the exact submission boundary is still pre-submission");
        ledger.MarkCaptured(key, sequence: 43);
        c.Eq(1, ledger.TakeDurable(_ => true, 8, ledger.Claim),
            "only a capture scheduled strictly after submission satisfies the request");

        string capture = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons", "src", "Net", "LodServerCaptureSystem.cs"));
        c.True(capture.Contains("sweep?.ObserveCaptured(cx, cz, sequence);", StringComparison.Ordinal),
            "the pipeline's sequenced applied-capture hook reaches the sweep");
        string sweepSource = ReadSweepSource();
        c.True(sweepSource.Contains("void RequestSweepColumn(int cx, int cz)", StringComparison.Ordinal)
            && sweepSource.Contains("OnLoaded = () => { if (active) queueColumn(cx, cz); }", StringComparison.Ordinal),
            "sweep and audit dispatch route through LoadChunkColumnPriority with OnLoaded (covers loaded, metadata-only and cold columns)");
    }

    /// <summary>
    /// Classification runs off-thread over copies; a captured column skips the neighbourhood
    /// test, and a frontier column that becomes loadable afterwards is counted when dispatched.
    /// </summary>
    static void OffThreadClassification(Check c)
    {
        var map = new LodColumnMap();
        for (int x = 0; x < 12; x++)
        for (int z = 0; z < 12; z++)
            map.Add(x, z);
        long[] keys = map.KeysSnapshot();

        // Interior (4..7) is 4 x 4 = 16 columns with a full neighbourhood.
        var ledger = new LodCaptureLedger();
        var prints = new Dictionary<long, ulong>();
        foreach (long k in keys) prints[k] = 5;
        ledger.SetSavegame(prints);
        long interiorCaptured = LodColumnMap.Key(5, 5);
        long edgeCaptured = LodColumnMap.Key(0, 0);       // frontier, but the cache holds it
        ledger.Claim(interiorCaptured, 5);
        ledger.Claim(edgeCaptured, 5);

        var already = new bool[keys.Length];
        for (int i = 0; i < keys.Length; i++) already[i] = ledger.AlreadyCaptured(keys[i]);

        // Off-thread, over a private copy of the map, exactly as the sweep runs it.
        LodSweepPlan plan = Task.Run(() =>
        {
            var local = new LodColumnMap();
            foreach (long k in keys) local.Add(LodColumnMap.KeyCx(k), LodColumnMap.KeyCz(k));
            return LodSweepPlan.Classify(keys, local, already);
        }).GetAwaiter().GetResult();
        LodSweepPlan sync = LodSweepPlan.Classify(keys, map, ledger);
        c.SeqEq(sync.LoadKeys, plan.LoadKeys, "the flag-array form plans the same work as the ledger form");
        c.Eq(15, plan.LoadKeys.Count, "16 interior columns, less the captured one: 15 to import");
        c.Eq(2, plan.AlreadyCapturedCount, "both captured columns are recognised");
        c.False(plan.LoadKeys.Contains(interiorCaptured) || plan.LoadKeys.Contains(edgeCaptured),
            "a captured column is never work");
        c.Eq(144, plan.ExistingKeys.Count, "and every real column is still a snow candidate");
        c.Eq(144 - 16 - 1, plan.FrontierKeys.Count,
            "a captured column skips the neighbourhood test and is not listed as frontier");

        // The load pass dispatches a frontier column whose last neighbour arrived after the plan.
        var live = new LodColumnMap();
        for (int x = 0; x < 9; x++)
        for (int z = 0; z < 9; z++)
            if (!(x == 8 && z == 8)) live.Add(x, z);
        long[] liveKeys = live.KeysSnapshot();
        LodSweepPlan before = LodSweepPlan.Classify(liveKeys, live, new LodCaptureLedger());
        long centre = LodColumnMap.Key(4, 4);
        c.False(before.LoadKeys.Contains(centre), "missing one neighbour: the column is on the frontier");
        var tally = new LodImportTally();
        foreach (long k in before.LoadKeys) tally.Add(k);
        live.Add(8, 8);                                    // the last missing neighbour arrives
        c.Eq(EnumColumnAction.Load, live.Classify(4, 4), "now it is a load");
        EnumSweepColumnAction action = LodSweepDecision.Decide(live.Classify(4, 4), false);
        if (action == EnumSweepColumnAction.Load) tally.Add(centre);
        c.True(tally.IsPending(centre), "the visit counts it in the import tally");
        c.False(tally.Add(centre), "and counting it again changes nothing");
        tally.Remove(centre);
        c.False(tally.IsPending(centre), "its completion uncounts it exactly once");

        string source = ReadSweepSource();
        c.True(source.Contains("if (action == EnumSweepColumnAction.Load) importTally.Add(key);",
                StringComparison.Ordinal),
            "the load pass counts a dispatched column itself");
        c.True(source.Contains("planning = Task.Run(", StringComparison.Ordinal)
                && source.Contains("if (StepPlanning()) StepLoad(now);", StringComparison.Ordinal),
            "classification runs off-thread and the load pass waits for it");
        c.True(source.Contains("loadOrder.Begin(keys, LoadTargets());", StringComparison.Ordinal),
            "every key stays in the load order, frontier included");
    }

    /// <summary>
    /// The load pass covers every explored column, nearest a player first.
    ///
    /// Until 0.5.1 it walked a fixed square 4,096 blocks around spawn, so explored land further
    /// out never reached the cache however long the server ran (a player report, 2026-10-21).
    /// </summary>
    static void SweepOrder(Check c)
    {
        (int, int)[] spawn = { (0, 0) };
        long near = LodColumnMap.Key(2, 1);
        long middle = LodColumnMap.Key(-40, 30);
        long far = LodColumnMap.Key(10_000, -10_000);   // 320,000 blocks out

        long[] sorted = LodSweepOrder.SortRemaining(
            new[] { far, middle, near }, 0, null, spawn);
        c.Eq(3, sorted.Length, "nothing is dropped for being far away: there is no limit");
        c.Eq(near, sorted[0], "the column nearest the target comes first");
        c.Eq(far, sorted[2], "the farthest column comes last, but it comes");

        // Two players: each is served from their own surroundings outwards, so a column beside
        // the second player goes ahead of one halfway between them.
        (int, int)[] two = { (0, 0), (10_000, -10_000) };
        long besideSecond = LodColumnMap.Key(10_001, -10_000);
        long between = LodColumnMap.Key(5_000, -5_000);
        sorted = LodSweepOrder.SortRemaining(new[] { between, besideSecond }, 0, null, two);
        c.Eq(besideSecond, sorted[0], "distance is to the nearest player, not to one of them");

        // What came before the cursor, or was already visited, is not sorted back in.
        sorted = LodSweepOrder.SortRemaining(
            new[] { near, middle, far }, 1, new HashSet<long> { far }, spawn);
        c.Eq(1, sorted.Length, "a re-sort keeps only what is left to visit");
        c.Eq(middle, sorted[0], "and that is the unvisited remainder");

        // A re-sort while the pass carries on visits every column exactly once. The swap only
        // happens at Collect, so the visits between Resort and Collect are the ones that ran
        // while the sort did - deterministically, however fast the sorting thread is.
        var keys = new List<long>();
        for (int x = -6; x <= 6; x++)
        for (int z = -6; z <= 6; z++)
            keys.Add(LodColumnMap.Key(x * 7, z * 7));

        var order = new LodSweepOrder();
        order.Begin(keys.ToArray(), spawn);
        c.False(order.Finished, "a pass is not finished while its first sort runs");
        WaitForSort(order);
        c.Eq(LodColumnMap.Key(0, 0), Peek(order), "the first order starts at the target");

        var visited = new List<long>();
        for (int i = 0; i < 5; i++) Visit(order, visited);
        order.Resort(new[] { (42, 42) });
        for (int i = 0; i < 7; i++) Visit(order, visited);
        WaitForSort(order);
        c.Eq(LodColumnMap.Key(42, 42), Peek(order),
            "after the swap the pass continues from the new target");
        while (order.TryPeek(out _)) Visit(order, visited);

        c.True(order.Finished, "the pass finishes once everything is visited");
        c.Eq(keys.Count, visited.Count, "every column is visited");
        c.Eq(keys.Count, visited.Distinct().Count(), "and none twice across the re-sort");
        c.Eq(keys.Count, order.Visited, "the progress count matches");
        c.Eq(2L, order.Sorts, "both orders were swapped in");

        // Re-sorting is for real movement, not every step.
        c.False(order.WantsResort(new[] { (42 + 8, 42 - 8) }, 8),
            "a player within the move distance of the last sort does not re-sort");
        c.True(order.WantsResort(new[] { (42 + 9, 42) }, 8),
            "a player past it does");
        c.True(order.WantsResort(new[] { (42, 42), (0, 0) }, 8),
            "a join re-sorts at once, wherever the newcomer is");
    }

    /// <summary>
    /// What a player is told about the import (owner, 2026-10-21): everyone affected, but only
    /// about land inside their own Cache distance, and only when it is worth telling.
    /// </summary>
    static void ImportProgress(Check c)
    {
        // The tally, in a world whose spawn is chunk 8000 (block 256,000), like the test world.
        var tally = new LodImportTally();
        for (int i = 0; i < 100; i++) tally.Add(LodColumnMap.Key(8000 + i % 10, 8000 + i / 10));
        for (int i = 0; i < 50; i++) tally.Add(LodColumnMap.Key(8500 + i, 8000));   // 16 km east
        tally.Add(LodColumnMap.Key(-3, -3));                                       // negative cells
        c.Eq(151, tally.Pending, "every counted column is pending");
        int[] bands = tally.Histogram(256_000, 256_000);
        c.Eq(LodImportStatusBands.Count, bands.Length, "one count per band");
        c.Eq(151, bands.Sum(), "the bands account for every pending column");
        c.Eq(100, bands[0] + bands[1], "the land around the player sits in the nearest bands");
        c.Eq(51, LodImportView.PendingWithin(bands, 0) - LodImportView.PendingWithin(bands, 8192),
            "land 16 km away, and the far-off corner, are outside an 8,192-block Cache distance");
        c.Eq(150, LodImportView.PendingWithin(bands, 32768),
            "a 32,768-block Cache distance reaches the land 16 km away");
        tally.Remove(LodColumnMap.Key(8000, 8000));
        tally.Remove(LodColumnMap.Key(123, 456));   // never counted
        c.Eq(150, tally.Pending, "a column the pass reaches stops counting; an uncounted one is ignored");

        // The bands a Cache distance takes: those that start inside it.
        int[] simple = new int[LodImportStatusBands.Count];
        simple[0] = 10; simple[1] = 20; simple[2] = 30; simple[^1] = 1000;
        c.Eq(10, LodImportView.PendingWithin(simple, 512), "a 512-block distance takes the first band");
        c.Eq(30, LodImportView.PendingWithin(simple, 1000), "a band that starts inside the distance counts");
        c.Eq(1060, LodImportView.PendingWithin(simple, 0), "an unlimited distance takes everything");
        c.Eq(1060, LodImportView.PendingWithin(simple, 40_000),
            "a distance past the last band's start takes the far band too");

        c.Eq("under a minute", LodImportView.Describe(30), "short imports are not given false precision");
        c.Eq("about 10 min", LodImportView.Describe(600), "minutes under an hour");
        c.Eq("about 1 h", LodImportView.Describe(3600), "a whole hour");
        c.Eq("about 1 h 20 min", LodImportView.Describe(4790), "hours in five-minute steps");

        // The pace is measured, never assumed once it can be.
        var meter = new LodRateMeter();
        meter.Note(0, 0);
        meter.Note(2_000, 999);   // within five seconds of the last sample: ignored
        for (long t = 5_000; t <= 25_000; t += 5_000) meter.Note(t, t / 1000 * 8);
        c.Eq(0.0, meter.PerSecond, "no pace is claimed from under 30 seconds");
        meter.Note(30_000, 240);
        c.Near(8.0, meter.PerSecond, 1e-9, "the pace is loads over the measured window");

        // The presenter, one step a second.
        AssistImportStatus Status(int nearby, double pace) => new()
        {
            Active = true, BandBlocks = LodImportStatusBands.BandBlocks,
            PendingByBand = new[] { nearby }.Concat(new int[LodImportStatusBands.Count - 1]).ToArray(),
            ColumnsPerSecond = pace,
        };
        var view = new LodImportPresenter();
        view.Step(null, 8192, 0);
        c.True(view.OverlayText == null && !view.PopupDue, "nothing shows before the server reports");
        view.Step(Status(100, 0), 8192, 1_000);
        c.True(view.OverlayText == null && !view.PopupDue,
            "a few seconds' import nearby bothers nobody");

        var farOnly = Status(0, 8);
        farOnly.PendingByBand[40] = 50_000;   // 20 km away
        view.Step(farOnly, 8192, 2_000);
        c.True(view.OverlayText == null && !view.PopupDue,
            "land outside the player's Cache distance does not count for them");

        view.Step(Status(6000, 0), 8192, 3_000);
        c.True(view.PopupDue, "an import of ten minutes or more nearby brings the popup");
        c.True(view.OverlayText?.Contains("working out the time left") == true,
            "the overlay does not claim a time before the pace is measured");
        c.Near(LodImportPresenter.GhostAlpha, view.OverlayAlpha, 1e-6, "and it is faint");
        view.PopupShown();
        view.Step(Status(3000, 5), 8192, 4_000);
        c.False(view.PopupDue, "the popup shows once a session");
        c.Eq("Importing explored land: 50% · about 10 min left", view.OverlayText,
            "progress against the most seen nearby, and the measured time left");

        view.Step(Status(0, 5), 8192, 5_000);
        c.Eq("Explored land nearby is imported", view.OverlayText, "done is said, not just vanished");
        view.Step(Status(0, 5), 8192, 5_000 + LodImportPresenter.DoneHoldMs + LodImportPresenter.FadeMs / 2);
        c.True(view.OverlayAlpha > 0 && view.OverlayAlpha < LodImportPresenter.GhostAlpha,
            "then it fades");
        view.Step(Status(0, 5), 8192, 5_000 + LodImportPresenter.DoneHoldMs + LodImportPresenter.FadeMs);
        c.True(view.OverlayText == null, "and is gone");

        c.True(LodImportNotice.Text(12345, 8192, "about 1 h 20 min", true, false).StartsWith(
                "This world has explored land that is not in your distant view yet: your Cache distance "
                + "is set to 8,192 blocks - about 12,345 chunks within that distance need to be imported.",
                StringComparison.Ordinal),
            "the popup opens with the owner's wording (2026-10-21)");
        c.True(LodImportNotice.Text(5, 0, "under a minute", false, true)
                .Contains("your Cache distance is unlimited - about 5 chunks across the world", StringComparison.Ordinal)
                && LodImportNotice.Text(5, 0, "under a minute", false, true)
                    .Contains("shared by everyone online", StringComparison.Ordinal),
            "the unlimited and server forms say so");

        var finished = new LodImportPresenter();
        finished.Step(Status(2000, 8), 8192, 0);
        finished.Step(new AssistImportStatus { Finished = true }, 8192, 1_000);
        c.Eq("Explored land nearby is imported", finished.OverlayText,
            "the server's last status ends the line the same way");
    }

    static long Peek(LodSweepOrder order) => order.TryPeek(out long key) ? key : long.MinValue;

    static void Visit(LodSweepOrder order, List<long> visited)
    {
        if (!order.TryPeek(out long key)) return;
        visited.Add(key);
        order.Advance();
    }

    static void WaitForSort(LodSweepOrder order)
    {
        // The swap happens in Collect; the sort itself is on the thread pool.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        long sorts = order.Sorts;
        while (order.Sorts == sorts && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(1);
            order.Collect();
        }
    }

    /// <summary>
    /// With no square to sample from, the absence check samples beside the frontier, which is
    /// where a load that reached too far would have generated terrain.
    /// </summary>
    static void SweepAbsenceSample(Check c)
    {
        const int R = 12;
        var map = new LodColumnMap();
        var frontier = new List<long>();
        for (int x = -R; x <= R; x++)
        for (int z = -R; z <= R; z++)
            map.Add(x, z);
        for (int x = -R; x <= R; x++)
        for (int z = -R; z <= R; z++)
        {
            if (map.Classify(x, z) == EnumColumnAction.SkipFrontier)
                frontier.Add(LodColumnMap.Key(x, z));
        }

        List<long> sample = map.AbsentBesideFrontier(frontier, 64);
        bool onlyAbsent = true, beside = true;
        foreach (long key in sample)
        {
            int cx = LodColumnMap.KeyCx(key), cz = LodColumnMap.KeyCz(key);
            onlyAbsent &= !map.Contains(cx, cz);
            int outside = Math.Max(Math.Abs(cx), Math.Abs(cz)) - R;
            beside &= outside >= 1 && outside <= LodColumnMap.SafeNeighbourhood;
        }
        c.True(sample.Count > 0, "an explored area with an edge yields a sample");
        c.True(sample.Count <= 64, "the sample respects its cap");
        c.True(onlyAbsent, "the sample holds only positions absent from the map");
        c.True(beside, "every sampled position is just past the explored edge");
        c.Eq(sample.Count, sample.Distinct().Count(), "no position is sampled twice");

        Func<int, int, bool> eastOnly = (cx, _) => cx > R;
        List<long> filtered = map.AbsentBesideFrontier(frontier, 8, eastOnly);
        bool East(long k) => eastOnly(LodColumnMap.KeyCx(k), LodColumnMap.KeyCz(k));
        c.True(filtered.Any(East), "the filter's preferred positions are sampled");
        c.True(filtered.SkipWhile(East).All(k => !East(k)),
            "and taken before the fallback tops the sample up");

        c.Eq(0, map.AbsentBesideFrontier(new List<long>(), 64).Count,
            "no frontier, nothing to sample");
    }

    /// <summary>
    /// When a claim is allowed to exist, and what it records.
    ///
    /// The fingerprint read during the startup index describes the file before the column was
    /// loaded, and loading a dormant column is itself what changes it - the engine catches up
    /// its transient blocks, snow and block entities on the way in, and the next save writes
    /// that. A claim made from the index-time reading therefore describes a file state this
    /// cache never captured, and costs a reload on the next start for nothing: 399 of 10,439
    /// columns on the owner's world on 2026-09-20. So taking a durable capture and claiming it
    /// are two separate steps, with a re-read of the file in between.
    /// </summary>
    static void SettledClaims(Check c)
    {
        long key = LodColumnMap.Key(11, 12);
        const ulong AtIndexTime = 100;
        const ulong AfterTheSave = 777;

        var captured = new Dictionary<long, ulong>();
        var ledger = new LodCaptureLedger(captured);
        ledger.SetSavegame(new Dictionary<long, ulong> { [key] = AtIndexTime });
        ledger.Submitted(key);
        ledger.MarkCaptured(key);

        ulong taken = 0;
        int handed = ledger.TakeDurable(_ => true, 8, (_, print) => taken = print);
        c.Eq(1, handed, "a durable capture is handed over");
        c.Eq(AtIndexTime, taken, "with the fingerprint read when it was submitted");
        c.False(ledger.AlreadyCaptured(key),
            "taking a durable capture does not by itself claim the column");
        c.Eq(0, captured.Count, "and writes nothing");

        // The claim the re-read produces has to move both halves. The skip test compares what
        // the savegame says against what this cache claims, so leaving the savegame side at
        // the older reading would make the column look changed for the rest of the session -
        // the same reload this exists to prevent, one session earlier.
        ledger.Claim(key, AfterTheSave);
        c.True(ledger.AlreadyCaptured(key), "a claim taken after the save is skippable");
        c.Eq(AfterTheSave, captured[key], "and records what the file held after the save");
        c.False(ledger.Disagrees(key, AfterTheSave),
            "the audit agrees with a claim that matches the file");
        c.True(ledger.Disagrees(key, 999),
            "and still disputes one the file has moved away from");

        // A column that never becomes durable is never handed over, so it cannot be claimed
        // from either reading. It is examined again next start, which is the safe direction.
        long never = LodColumnMap.Key(13, 14);
        ledger.SetSavegame(new Dictionary<long, ulong> { [never] = 55 });
        ledger.Submitted(never);
        ledger.MarkCaptured(never);
        c.Eq(0, ledger.TakeDurable(_ => false, 8, (_, _) => { }),
            "a capture that is not durable is not handed over");
        c.False(ledger.AlreadyCaptured(never), "and the column stays unclaimed");
        c.Eq(1, ledger.Pending, "it simply waits");
    }

    /// <summary>
    /// What the background audit acts on. Its job is to disprove claims this cache makes,
    /// so the question it asks is narrower than it first looks: a column with no claim is
    /// not a failed audit, it is simply uncaptured.
    /// </summary>
    static void AuditRules(Check c)
    {
        long held = LodColumnMap.Key(4, 5);
        long uncaptured = LodColumnMap.Key(6, 7);

        var captured = new Dictionary<long, ulong>();
        var ledger = new LodCaptureLedger(captured);
        ledger.SetSavegame(new Dictionary<long, ulong> { [held] = 100, [uncaptured] = 200 });

        c.False(ledger.Disagrees(held, 100),
            "a column with no claim is not a mismatch even when the savegame knows it");

        ledger.Submitted(held);
        ledger.MarkCaptured(held);
        ledger.TakeDurable(_ => true, 8, ledger.Claim);
        c.True(ledger.AlreadyCaptured(held), "the column is now claimed");

        c.False(ledger.Disagrees(held, 100), "a claim matching the savegame is not a mismatch");
        c.True(ledger.Disagrees(held, 999),
            "a claim the savegame no longer agrees with is what the audit exists to find");

        // The rule that stops the audit re-reporting every uncaptured column in the world
        // forever, which would bury the real findings and load terrain nobody asked for.
        c.False(ledger.Disagrees(uncaptured, 12345),
            "an uncaptured column is never an audit mismatch, whatever the savegame holds");

        // Acting on a mismatch drops the claim first, so nothing skips the column while its
        // recapture is in flight.
        ledger.UpdateSavegame(held, 999);
        ledger.Forget(held);
        c.False(ledger.AlreadyCaptured(held),
            "a disproved column stops being skippable immediately");
        c.False(ledger.Disagrees(held, 999),
            "a forgotten column has no claim left to disagree with");

        // And the recapture re-earns the claim at the content the audit actually saw.
        ledger.Submitted(held);
        ledger.MarkCaptured(held);
        ledger.TakeDurable(_ => true, 8, ledger.Claim);
        c.True(ledger.AlreadyCaptured(held), "the recaptured column is claimed again");
        c.Eq(999UL, captured[held],
            "the re-earned claim records what the audit read, not the content it replaced");

        // The rotation covers what the cache claims, so a column proven later is included
        // when the order is rebuilt rather than being audited never.
        List<long> order = ledger.CapturedKeys();
        c.Eq(1, order.Count, "the rotation covers the claims that exist");
        c.SeqEq(new[] { held }, order, "and only those");
        ledger.Submitted(uncaptured);
        ledger.MarkCaptured(uncaptured);
        ledger.TakeDurable(_ => true, 8, ledger.Claim);
        c.Eq(2, ledger.CapturedKeys().Count,
            "a column proven after the rotation was built appears when it is rebuilt");
    }

    /// <summary>
    /// The load pass's per-column outcome, and the snow invariant the plan calls the single
    /// easiest regression to introduce: every column the savegame actually holds must stay a
    /// snow-refresh candidate, including the ones the sweep decides not to load.
    /// </summary>
    static void SweepDecision(Check c)
    {
        c.Eq(EnumSweepColumnAction.Nothing,
            LodSweepDecision.Decide(EnumColumnAction.Peek, alreadyCaptured: false),
            "a column the savegame does not hold is no work for the sweep");
        c.Eq(EnumSweepColumnAction.Frontier,
            LodSweepDecision.Decide(EnumColumnAction.SkipFrontier, alreadyCaptured: false),
            "a frontier column is refused so the engine is not made to generate its neighbours");
        c.Eq(EnumSweepColumnAction.Frontier,
            LodSweepDecision.Decide(EnumColumnAction.SkipFrontier, alreadyCaptured: true),
            "the frontier rule outranks the fingerprint; a held column is still not loadable");
        c.Eq(EnumSweepColumnAction.Load,
            LodSweepDecision.Decide(EnumColumnAction.Load, alreadyCaptured: false),
            "a safe column the cache lacks is loaded");
        c.Eq(EnumSweepColumnAction.AlreadyCaptured,
            LodSweepDecision.Decide(EnumColumnAction.Load, alreadyCaptured: true),
            "a safe column the cache already proved it captured is skipped");

        // The invariant, stated over every outcome rather than over the ones that exist
        // today, so a future outcome has to decide this question deliberately.
        foreach (EnumSweepColumnAction action in Enum.GetValues<EnumSweepColumnAction>())
        {
            c.Eq(action != EnumSweepColumnAction.Nothing,
                LodSweepDecision.RegistersSnowCandidate(action),
                $"{action} registers a snow candidate exactly when the savegame holds the column");
        }

        c.True(LodSweepDecision.RegistersSnowCandidate(EnumSweepColumnAction.AlreadyCaptured),
            "a column skipped as already captured is still snow-maintained - this is the "
            + "regression that shows up months later as no snow in the distance");
        c.True(LodSweepDecision.RegistersSnowCandidate(EnumSweepColumnAction.Frontier),
            "a frontier column stays a snow candidate for when exploration fills its edge");

        // Only a real load may spend the rate. Charging a skip would leave a world where
        // nothing changed crawling through its spiral one allowance at a time.
        c.True(LodSweepDecision.CostsAllowance(EnumSweepColumnAction.Load),
            "a real load spends the rate allowance");
        c.False(LodSweepDecision.CostsAllowance(EnumSweepColumnAction.AlreadyCaptured),
            "deciding a column needs nothing does not spend the rate allowance");
        c.False(LodSweepDecision.CostsAllowance(EnumSweepColumnAction.Frontier),
            "refusing a frontier column does not spend the rate allowance");
        c.False(LodSweepDecision.CostsAllowance(EnumSweepColumnAction.Nothing),
            "an absent column does not spend the rate allowance");
    }

    /// <summary>
    /// The skip rule and its fingerprint commit point. Both of this class's mistakes are
    /// silent: skipping a column that changed leaves distant terrain permanently wrong, and
    /// recording a fingerprint for a capture that failed does the same while also making the
    /// audit blind to it.
    /// </summary>
    static void CaptureLedger(Check c)
    {
        long a = LodColumnMap.Key(10, 20);
        long b = LodColumnMap.Key(11, 20);
        long never = LodColumnMap.Key(99, 99);

        var captured = new Dictionary<long, ulong>();
        var ledger = new LodCaptureLedger(captured);

        // Before the savegame has been read, nothing may be skipped. This is the state a
        // world is in when the read path failed, and it must behave exactly as the sweep did
        // before fingerprints existed.
        c.False(ledger.AlreadyCaptured(a), "nothing is skipped before the savegame is read");
        ledger.Submitted(a);
        ledger.MarkCaptured(a);
        c.Eq(1, ledger.Pending,
            "a column submitted with no savegame fingerprint is still followed to durability");
        ulong? seen = 123;
        c.Eq(1, ledger.TakeDurableEntries(_ => true, 8, (_, print) => seen = print),
            "and handed over once durable");
        c.True(seen == null,
            "with no fingerprint: it is never fingerprinted from thin air, and never a bogus zero");
        c.False(ledger.AlreadyCaptured(a), "so nothing is claimed for it");

        ledger.SetSavegame(new Dictionary<long, ulong> { [a] = 111, [b] = 222 });
        c.False(ledger.AlreadyCaptured(a),
            "a column the cache has never proved it captured is never skipped");
        c.Eq(0, ledger.AlreadyCapturedCount, "an empty cache matches nothing");

        // The commit point. A submitted column earns its fingerprint only once its capture
        // is durable, never when its savegame row was read.
        ledger.Submitted(a);
        ledger.MarkCaptured(a);
        c.Eq(1, ledger.Pending, "a submitted column waits for its capture");
        c.False(ledger.AlreadyCaptured(a),
            "a column whose capture is still in flight is not yet skippable");

        int written = ledger.TakeDurable(_ => false, 32, (_, _) =>
            c.True(false, "a capture that is not durable must never be handed over"));
        c.Eq(0, written, "nothing commits while the capture has not reached the durable row");
        c.Eq(1, ledger.Pending, "the column is still waiting, not dropped");

        var writes = new List<long>();
        written = ledger.TakeDurable(key => key == a, 32, (key, print) =>
        {
            writes.Add(key);
            ledger.Claim(key, print);
        });
        c.Eq(1, written, "a durable capture commits exactly once");
        c.SeqEq(new[] { a }, writes, "the durable column is the one written");
        c.Eq(0, ledger.Pending, "committing clears the column from the waiting set");
        c.True(ledger.AlreadyCaptured(a), "a proven column is skippable afterwards");
        c.Eq(111UL, captured[a], "the committed fingerprint is the savegame content it was submitted at");

        // The whole point of comparing content rather than existence: the savegame changing
        // underneath a proven column must make it loadable again.
        ledger.SetSavegame(new Dictionary<long, ulong> { [a] = 999, [b] = 222 });
        c.False(ledger.AlreadyCaptured(a),
            "a column whose savegame content changed is no longer skippable");
        c.Eq(0, ledger.AlreadyCapturedCount, "the changed column stops counting as captured");

        // A column nobody has ever mentioned is not skippable in either direction.
        c.False(ledger.AlreadyCaptured(never), "an unknown column is never skipped");

        // The per-tick bound must not lose anything it did not commit.
        var many = new LodCaptureLedger();
        var savegame = new Dictionary<long, ulong>();
        for (int i = 0; i < 10; i++) savegame[LodColumnMap.Key(i, 0)] = (ulong)(i + 1);
        many.SetSavegame(savegame);
        for (int i = 0; i < 10; i++)
        {
            many.Submitted(LodColumnMap.Key(i, 0));
            many.MarkCaptured(LodColumnMap.Key(i, 0));
        }
        c.Eq(10, many.Pending, "every submitted column is waiting");
        c.Eq(4, many.TakeDurable(_ => true, 4, many.Claim),
            "a bounded commit writes at most its limit");
        c.Eq(6, many.Pending, "the rest keep waiting rather than being dropped");
        c.Eq(6, many.TakeDurable(_ => true, 32, many.Claim),
            "the remainder commits on a later tick");
        c.Eq(0, many.Pending, "nothing is left behind");
    }
}
