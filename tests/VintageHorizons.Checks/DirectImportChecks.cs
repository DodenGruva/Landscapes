using System.Diagnostics;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using VintageHorizons.Net;

namespace VintageHorizons.Checks;

/// <summary>
/// Plan phase 3: the direct savegame import integrated with live play. Covers the switch, the
/// sticky live-ownership veto, capture provenance, level-0 batching, claims committed in the
/// row's own transaction, client convergence, bounded server residency, the sweep's accounting,
/// a real-SQLite restart and a prompt shutdown while the savegame is held busy.
/// </summary>
public static class DirectImportChecks
{
    const int Rock = 1, Dirt = 2, Grass = 3;
    const int Blocks = 64;

    public static void Run(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-direct-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            ConfigSwitch(c);
            Ownership(c);
            Budget(c);
            Provenance(c);
            GroupApply(c);
            InvertedCompletionAndBatching(c);
            RingOrder(c);
            PartialGroups(c);
            ApplyTimeVeto(c);
            ReadOutcomes(c);
            Backpressure(c);
            StoreClaimsAtomic(c, Path.Combine(dir, "store"));
            PipelineClaims(c, Path.Combine(dir, "pipeline"));
            InFlightClaimInvalidation(c, Path.Combine(dir, "in-flight"));
            ServerResidency(c, Path.Combine(dir, "residency"));
            ClientConvergence(c);
            SweepAccounting(c);
            EndToEndRestart(c, Path.Combine(dir, "e2e"));
            PartialCaptureFallsBack(c, Path.Combine(dir, "partial"));
            ScratchCacheIsolation(c, Path.Combine(dir, "scratch"));
            InterruptReadTransactions(c, Path.Combine(dir, "interrupt"));
            ShutdownWhileBusy(c, Path.Combine(dir, "busy"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { /* temp; not worth failing over */ }
        }
    }

    // ---- The switch ----

    static void ConfigSwitch(Check c)
    {
        c.Eq(EnumDirectImportMode.Off, LodServerConfig.ParseDirectImportMode(null), "switch: missing is off");
        c.Eq(EnumDirectImportMode.Off, LodServerConfig.ParseDirectImportMode("off"), "switch: off");
        c.Eq(EnumDirectImportMode.Shadow, LodServerConfig.ParseDirectImportMode(" SHADOW "), "switch: shadow, any case");
        c.Eq(EnumDirectImportMode.Enabled, LodServerConfig.ParseDirectImportMode("Enabled"), "switch: enabled");
        c.Eq(EnumDirectImportMode.Off, LodServerConfig.ParseDirectImportMode("maybe"), "switch: anything else is off");

        var config = new LodServerConfig { DirectSavegameImport = "ShAdOw" };
        config.Sanitize();
        c.Eq("shadow", config.DirectSavegameImport, "switch: sanitised to its canonical spelling");
        config.DirectSavegameImport = "nonsense";
        config.Sanitize();
        c.Eq("off", config.DirectSavegameImport, "switch: a bad value sanitises to off");
        c.Eq("off", new LodServerConfig().DirectSavegameImport, "switch: off by default");

        string? before = Environment.GetEnvironmentVariable(LodServerConfig.DirectImportVariable);
        try
        {
            Environment.SetEnvironmentVariable(LodServerConfig.DirectImportVariable, "enabled");
            c.Eq(EnumDirectImportMode.Enabled, config.DirectImportMode, "switch: the environment overrides the file for a paired trial");
            Environment.SetEnvironmentVariable(LodServerConfig.DirectImportVariable, null);
            c.Eq(EnumDirectImportMode.Off, config.DirectImportMode, "switch: without it, the file's value holds");
        }
        finally
        {
            Environment.SetEnvironmentVariable(LodServerConfig.DirectImportVariable, before);
        }

        c.Eq("-server", LodServerCaptureSystem.ServerCacheSuffix(null), "scratch cache: default suffix");
        c.Eq("-server", LodServerCaptureSystem.ServerCacheSuffix("  "), "scratch cache: blank is the default");
        c.Eq("-scratch1", LodServerCaptureSystem.ServerCacheSuffix("scratch1"), "scratch cache: a name gets its dash");
        c.Eq("-a_b", LodServerCaptureSystem.ServerCacheSuffix("-a/b"), "scratch cache: unsafe characters cannot leave the cache folder");
        c.False(LodServerCaptureSystem.ServerCacheSuffix("-SERVER").Equals("-server", StringComparison.OrdinalIgnoreCase),
            "scratch cache: a case-only override cannot alias the real cache on Windows");
    }

    // ---- Sticky live ownership ----

    static void Ownership(Check c)
    {
        var owned = new LodLiveColumnOwnership();
        owned.Reset(7);
        c.False(owned.IsLiveOwned(3, 4), "ownership: nothing is live in a new world");
        c.True(owned.StillDormant(7, 3, 4), "ownership: a dormant column may be published");
        long first = owned.Touch(3, 4);
        c.True(first > 0 && owned.IsLiveOwned(3, 4), "ownership: a touch makes it live, with a revision");
        c.False(owned.StillDormant(7, 3, 4), "ownership: and vetoes its publication");
        long second = owned.Touch(3, 4);
        c.True(second > first && owned.LiveRevision(3, 4) == second, "ownership: each touch advances the revision");
        c.True(owned.IsLiveOwned(3, 4), "ownership: sticky - nothing unloading can clear it");
        c.False(owned.StillDormant(8, 5, 5), "ownership: work for another world epoch is never dormant");
        owned.Reset(8);
        c.False(owned.IsLiveOwned(3, 4), "ownership: only a world switch clears it");
        c.True(owned.StillDormant(8, 3, 4) && !owned.StillDormant(7, 3, 4), "ownership: and the old epoch's work is refused");
        owned.Touch(-2, -9);
        c.True(owned.IsLiveOwned(-2, -9) && !owned.IsLiveOwned(-9, -2), "ownership: keys keep both signs apart");
    }

    static void Budget(Check c)
    {
        long column = LodDirectImportBudget.ColumnBytes(8);
        c.True(column >= 1_500_000 && column <= 2_200_000, "budget: an 8-chunk column is about 2 MiB, as measured");
        c.True(LodDirectImportBudget.ColumnBytes(16) == 2 * column, "budget: and grows with world height");
        c.True(LodDirectImportBudget.MaxInFlight(8) >= 2 && LodDirectImportBudget.MaxInFlight(8) <= 8, "budget: a few tickets in flight");
        c.True(LodDirectImportBudget.MaxInFlight(64) <= LodDirectImportBudget.MaxInFlight(8), "budget: fewer for a tall world");
        long budget = LodDirectImportBudget.BudgetBytes(8);
        c.True(LodDirectImportBudget.AdmissionAllowed(0, 0, 0, 128 << 20, 0, 0, budget), "budget: idle admits");
        c.False(LodDirectImportBudget.AdmissionAllowed(budget, 1, 0, 128 << 20, 0, 0, budget),
            "budget: import bytes plus frozen snapshots over the budget hold admission");
        c.False(LodDirectImportBudget.AdmissionAllowed(0, 0, 300L << 20, 128 << 20, 0, 0, budget),
            "budget: resident bytes eviction cannot reach hold admission");
        c.False(LodDirectImportBudget.AdmissionAllowed(0, 0, 0, 128 << 20, LodDirectImportBudget.MaxDirtySections, 0, budget),
            "budget: a backed-up dirty set holds admission");
        c.False(LodDirectImportBudget.AdmissionAllowed(0, 0, 0, 128 << 20, 0, LodPipeline.MaxStorageBacklog / 2, budget),
            "budget: a backed-up storage queue holds admission");
    }

    // ---- Provenance ----

    static void Provenance(Check c)
    {
        LodPipeline pipeline = NewPipeline(TestApi.Create(null));
        int snowCalls = 0, observedCalls = 0, capturedCalls = 0, sequenceCalls = 0;
        pipeline.SnowStateCaptured = (_, _, _, _) => snowCalls++;
        pipeline.CaptureObserved = (_, _, _, _, _, _) => observedCalls++;
        pipeline.ColumnCaptured = (_, _) => capturedCalls++;
        pipeline.ColumnCapturedSequence = (_, _, _) => sequenceCalls++;
        MethodInfo apply = typeof(LodPipeline).GetMethod("ApplyOneCaptureResult", BindingFlags.NonPublic | BindingFlags.Instance)!;

        long liveKey = LodWorld.SectionKey(0, 0, 0);
        apply.Invoke(pipeline, new object[] { Capture(0, 0, Rock, 50, EnumCaptureSource.Live, observed: true, light: 0x123) });
        LodSection live = pipeline.World.Sections[liveKey];
        int col = LodSection.ColumnIndex(1, 1);
        c.True(live.IsSnowStateObserved(col) && live.BlockLight?[col] == 0x123, "provenance: live writes snow and block light");
        c.True(snowCalls == 1 && observedCalls == 1 && capturedCalls == 1 && sequenceCalls == 1,
            "provenance: and fires every live callback");

        long importKey = LodWorld.SectionKey(0, 1, 0);
        apply.Invoke(pipeline, new object[] { Capture(2, 0, Rock, 50, EnumCaptureSource.DirectSavegameImport, light: 0x77) });
        LodSection imported = pipeline.World.Sections[importKey];
        c.True(imported.IsSnowStateObserved(col) && imported.BlockLight?[col] == 0x77,
            "provenance: an import writes its saved snow and block light");
        c.True(snowCalls == 1 && observedCalls == 1 && capturedCalls == 1 && sequenceCalls == 1,
            "provenance: but no sighting clock, seen day or world-generation lease");

        long peekKey = LodWorld.SectionKey(0, 2, 0);
        apply.Invoke(pipeline, new object[] { Capture(4, 0, Rock, 50, EnumCaptureSource.TransientPeek, light: 0x55) });
        LodSection peek = pipeline.World.Sections[peekKey];
        c.True(peek.Captured[col] && !peek.IsSnowStateObserved(col) && peek.BlockLight == null,
            "provenance: a peek writes runs only - no snow observation, no light");
        c.True(snowCalls == 1 && observedCalls == 1 && capturedCalls == 1 && sequenceCalls == 1,
            "provenance: and completes no live obligation");

        CaptureResult flagged = Capture(6, 0, Rock, 50, EnumCaptureSource.DirectSavegameImport);
        flagged.SnowStateObserved = true;
        pipeline.ApplyDirectImportGroup(LodWorld.SectionKey(0, 3, 0), new[] { flagged },
            new[] { new LodColumnClaim(6, 0, 1, 1) });
        c.True(snowCalls == 1 && observedCalls == 1, "provenance: the batched import path is never a sighting, whatever the flag says");
    }

    // ---- Level-0 batching ----

    static void GroupApply(Check c)
    {
        LodPipeline grouped = NewPipeline(TestApi.Create(null));
        LodPipeline single = NewPipeline(TestApi.Create(null));
        long key = LodWorld.SectionKey(0, 5, 7);
        (int Cx, int Cz)[] quads = Quadrants(10, 14).ToArray();
        CaptureResult[] results = quads.Select((q, i) => Capture(q.Cx, q.Cz, Rock + i % 2, 60 + i,
            EnumCaptureSource.DirectSavegameImport, light: (ushort)(i + 1))).ToArray();
        long calls = grouped.World.MarkChangedCalls;
        bool changed = grouped.ApplyDirectImportGroup(key, results, Claims(results));
        c.True(changed && grouped.World.MarkChangedCalls - calls == 1, "batching: four quadrants, one change report");
        c.Eq(1L, grouped.World.ContentRevision(key), "batching: one content revision");
        c.Eq(1L, grouped.DirectGroupsApplied, "batching: one group");
        c.Eq(4L, grouped.DirectColumnsApplied, "batching: four columns");
        c.True(results.All(r => r.RunsByColumn.Length == 0), "batching: every pooled batch returned, exactly once");
        c.Eq(4, grouped.StagedClaimCount, "batching: four claims staged for the next row");

        MethodInfo apply = typeof(LodPipeline).GetMethod("ApplyOneCaptureResult", BindingFlags.NonPublic | BindingFlags.Instance)!;
        for (int i = 0; i < quads.Length; i++)
        {
            apply.Invoke(single, new object[] { Capture(quads[i].Cx, quads[i].Cz, Rock + i % 2, 60 + i,
                EnumCaptureSource.DirectSavegameImport, light: (ushort)(i + 1)) });
        }
        LodSection a = grouped.World.Sections[key], b = single.World.Sections[key];
        int sectionColumns = LodSection.GridSize * LodSection.GridSize;
        bool same = a.CapturedColumns == sectionColumns && b.CapturedColumns == sectionColumns;
        for (int col = 0; col < sectionColumns && same; col++)
        {
            same = a.ColumnRuns(col).SequenceEqual(b.ColumnRuns(col))
                && a.IsSnowStateObserved(col) == b.IsSnowStateObserved(col)
                && (a.BlockLight?[col] ?? 0) == (b.BlockLight?[col] ?? 0);
        }
        c.True(same, "batching: the merged pass leaves exactly what four separate applies leave");
        c.Eq(4L, single.World.ContentRevision(key), "batching: (four separate applies report four changes)");

        grouped.World.SaveDirty.Remove(key);
        long revision = grouped.World.PersistenceRevision(key);
        CaptureResult changedPalette = Capture(10, 14, Grass, 60, EnumCaptureSource.DirectSavegameImport);
        CaptureResult wrongSection = Capture(12, 14, Rock, 60, EnumCaptureSource.DirectSavegameImport);
        bool threw = false;
        try { grouped.ApplyDirectImportGroup(key, new[] { changedPalette, wrongSection }, Array.Empty<LodColumnClaim>()); }
        catch (ArgumentException) { threw = true; }
        c.True(threw && grouped.World.Sections[key].Palette.Any(p => p.BlockId == Grass),
            "batching: the first remap mutates the palette before the second capture fails");
        c.True(grouped.World.SaveDirty.Contains(key) && grouped.World.PersistenceRevision(key) > revision,
            "batching: a partial publication leaves the mutated section dirty");
        c.True(changedPalette.RunsByColumn.Length == 0 && wrongSection.RunsByColumn.Length == 0,
            "batching: the failed group's pooled batches were returned");
    }

    static void InvertedCompletionAndBatching(Check c)
    {
        var rig = new Rig();
        foreach ((int cx, int cz) in Quadrants(10, 10)) Admit(c, rig, cx, cz);
        rig.Import.Tick();
        List<LodDirectImportTicket> tickets = rig.TakeTickets();
        c.Eq(4, tickets.Count, "batching: one level-0 group dispatched together");
        // Completed in the reverse order they were read in: only grouping decides publication.
        for (int i = tickets.Count - 1; i >= 0; i--)
        {
            rig.Complete(tickets[i]);
            rig.Import.Tick();
            if (i > 0)
            {
                rig.Import.ApplyReady();
                c.Eq(0, rig.Host.Groups.Count, $"batching: held while siblings are still being read ({tickets.Count - i} ready)");
            }
        }
        rig.Import.ApplyReady();
        c.Eq(1, rig.Host.Groups.Count, "batching: inverted completions still publish as one group");
        rig.Now += LodDirectImport.CheckpointPaceMs;
        rig.Import.Tick();
        c.Eq(1, rig.Host.Checkpoints, "pacing: a tick with staged claims asks for a checkpoint");
        rig.Now += 999;
        rig.Import.NoteDraining();
        c.Eq(1, rig.Host.Checkpoints, "pacing: drain waits for a full second after the last checkpoint");
        rig.Now++;
        rig.Import.NoteDraining();
        c.Eq(2, rig.Host.Checkpoints, "pacing: drain requests the next checkpoint at one second on the same clock");
        c.Eq(4, rig.Host.Groups[0].Count, "batching: of all four quadrants");
        c.Eq(1L, rig.Pipeline.World.MarkChangedCalls, "batching: one change report for the group");

        LodColumnClaim[] staged = rig.Pipeline.ClaimsForSnapshot(LodWorld.SectionKey(0, 5, 5))!;
        rig.Import.OnClaimsCommitted(staged);
        List<LodDirectImportOutcome> outcomes = rig.Outcomes();
        c.True(outcomes.Count == 4 && outcomes.All(o => o.Outcome == EnumDirectImportOutcome.Committed),
            "batching: every column commits once its claim is durable");
        c.True(outcomes.All(o => o.Fingerprint == Fingerprint(LodColumnMap.KeyCx(o.Key), LodColumnMap.KeyCz(o.Key))),
            "batching: each with the fingerprint of the rows it read");
        c.Eq(0, rig.Import.Outstanding, "batching: nothing left outstanding");
    }

    static void RingOrder(Check c)
    {
        const int radius = 50;
        static long SectionOf(long key) => new LodColumnClaim(LodColumnMap.KeyCx(key), LodColumnMap.KeyCz(key), 0).SectionKey;
        static long Distance(long key) => (long)LodColumnMap.KeyCx(key) * LodColumnMap.KeyCx(key)
            + (long)LodColumnMap.KeyCz(key) * LodColumnMap.KeyCz(key);

        long[] sections = Enumerable.Range(0, radius * 8)
            .Select(i => i * Math.Tau / (radius * 8))
            .Select(angle => LodWorldGenSections.KeyForChunk(
                (int)Math.Round(radius * Math.Cos(angle)), (int)Math.Round(radius * Math.Sin(angle))))
            .Distinct()
            .ToArray();
        long[] ring = Enumerable.Range(0, 4).SelectMany(q => sections.Select(key => LodColumnMap.Key(
            LodWorld.KeySx(key) * 2 + q % 2, LodWorld.KeySz(key) * 2 + q / 2))).ToArray();
        long[] ordered = LodSweepOrder.SortRemaining(ring, 0, null, new[] { (0, 0) });
        c.Eq(LodWorld.SectionKey(0, -1, -2), SectionOf(LodColumnMap.Key(-1, -3)),
            "ring: claims and ordering floor negative chunk coordinates to the same section");
        c.True(sections.Length > 100 && ordered.Chunk(4).All(group => group.Length == 4
                && group.Select(SectionOf).Distinct().Count() == 1),
            "ring: all four siblings at radius 50 are consecutive");

        // Remove the nearest eligible member of one group and verify its priority is recomputed.
        long[] nearestGroup = ordered.Take(4).ToArray();
        long visited = nearestGroup.MinBy(Distance);
        var targets = new[] { (0, 0) };
        long[] remaining = LodSweepOrder.SortRemaining(ring, 0, new HashSet<long> { visited }, targets);
        long[] expected = ring.Where(key => key != visited).GroupBy(SectionOf)
            .OrderBy(group => group.Min(Distance)).ThenBy(group => group.Key)
            .SelectMany(group => group.Order()).ToArray();
        c.SeqEq(expected, remaining, "ring: sections sort by the nearest remaining member, then section and column keys");
    }

    static void PartialGroups(Check c)
    {
        var rig = new Rig();
        (int Cx, int Cz)[] q = Quadrants(20, 20).ToArray();
        foreach ((int cx, int cz) in q) Admit(c, rig, cx, cz);
        rig.Import.Tick();
        List<LodDirectImportTicket> tickets = rig.TakeTickets();
        rig.Complete(tickets[0]);
        rig.Complete(tickets[1], EnumDirectImportRead.Missing);
        rig.Import.Tick();
        rig.Import.ApplyReady();
        c.Eq(0, rig.Host.Groups.Count, "partial: a ready column waits briefly for a sibling still being read");
        rig.Now += LodDirectImport.SiblingHoldMs;
        rig.Import.ApplyReady();
        c.True(rig.Host.Groups.Count == 1 && rig.Host.Groups[0].Count == 1,
            "partial: but publishes alone once the hold expires");
        List<LodDirectImportOutcome> outcomes = rig.Outcomes();
        c.True(outcomes.Any(o => o.Key == LodColumnMap.Key(tickets[1].Cx, tickets[1].Cz) && o.Outcome == EnumDirectImportOutcome.Deferred),
            "partial: an absent column is deferred, never filled");

        rig.Complete(tickets[2]);
        rig.Complete(tickets[3]);
        rig.Import.Tick();
        rig.Import.ApplyReady();
        c.True(rig.Host.Groups.Count == 2 && rig.Host.Groups[1].Count == 2,
            "partial: with no sibling left in flight the rest publishes promptly");
        long key = LodWorld.SectionKey(0, 10, 10);
        c.Eq(3 * 1024, rig.Pipeline.World.Sections[key].CapturedColumns, "partial: three quadrants hold terrain, the missing one none");
    }

    static void ApplyTimeVeto(Check c)
    {
        // Independent liveness inside a batch: one sibling goes live after it was read.
        var rig = new Rig();
        (int Cx, int Cz)[] q = Quadrants(30, 30).ToArray();
        foreach ((int cx, int cz) in q) Admit(c, rig, cx, cz);
        rig.Import.Tick();
        List<LodDirectImportTicket> tickets = rig.TakeTickets();
        List<CaptureResult> captures = tickets.Select(t => rig.Complete(t)!).ToList();
        rig.Import.Tick();
        rig.Ownership.Touch(q[2].Cx, q[2].Cz); // loaded, edited, then unloaded: still live-owned
        rig.Import.ApplyReady();
        c.True(rig.Host.Groups.Count == 1 && rig.Host.Groups[0].Count == 3, "veto: the live sibling is dropped, the others publish");
        CaptureResult vetoed = captures[tickets.FindIndex(t => t.Cx == q[2].Cx && t.Cz == q[2].Cz)];
        c.True(vetoed.RunsByColumn.Length == 0, "veto: its pooled batch was returned");
        int col = LodSection.ColumnIndex((q[2].Cx & 1) * 32, (q[2].Cz & 1) * 32);
        c.False(rig.Pipeline.World.Sections[LodWorld.SectionKey(0, 15, 15)].Captured[col], "veto: its terrain never reached the section");
        List<LodDirectImportOutcome> outcomes = rig.Outcomes();
        c.True(outcomes.Count(o => o.Outcome == EnumDirectImportOutcome.Deferred) == 1, "veto: deferred to the next sweep, leaving the drain");
        c.Eq(3, rig.Pipeline.StagedClaimCount, "veto: and no claim was staged for it");

        // Each kind of live ownership vetoes at apply time, after a deferred reload too.
        var reload = new Rig();
        foreach ((int cx, int cz) in Quadrants(40, 40)) Admit(c, reload, cx, cz);
        reload.Import.Tick();
        foreach (LodDirectImportTicket t in reload.TakeTickets()) reload.Complete(t);
        reload.Import.Tick();
        long section = LodWorld.SectionKey(0, 20, 20);
        reload.Host.Reloading.Add(section);
        reload.Import.ApplyReady();
        c.Eq(0, reload.Host.Groups.Count, "veto: a group whose section is reloading waits");
        reload.Host.Resident.Add((40, 40));
        reload.Host.Queued.Add((41, 40));
        reload.Host.WorldGen.Add((40, 41));
        reload.Host.Reloading.Clear();
        reload.Import.ApplyReady();
        c.True(reload.Host.Groups.Count == 1 && reload.Host.Groups[0].Count == 1,
            "veto: after the reload, resident, queued and world-generation columns are refused again");

        // A world switch invalidates everything in flight.
        var epoch = new Rig();
        Admit(c, epoch, 60, 60);
        epoch.Import.Tick();
        LodDirectImportTicket ticket = epoch.TakeTickets()[0];
        CaptureResult stale = epoch.Complete(ticket)!;
        epoch.Host.Epoch++;
        epoch.Ownership.Reset(epoch.Host.Epoch);
        epoch.Import.Tick();
        epoch.Import.ApplyReady();
        c.True(epoch.Host.Groups.Count == 0 && stale.RunsByColumn.Length == 0,
            "veto: a result for the previous world is discarded and its batch returned");
        c.True(epoch.Outcomes().Single().Outcome == EnumDirectImportOutcome.Deferred, "veto: and deferred");

        // A cross-thread live touch landing between EnsureSectionResident and final publication
        // is serialized against WithPublishLock so only the still-dormant siblings enter the cache.
        using var race = new Rig();
        (int Cx, int Cz)[] raceQuads = Quadrants(64, 64).ToArray();
        foreach ((int cx, int cz) in raceQuads) Admit(c, race, cx, cz);
        race.Import.Tick();
        List<LodDirectImportTicket> raceTickets = race.TakeTickets();
        List<CaptureResult> raceCaptures = raceTickets.Select(t => race.Complete(t)!).ToList();
        race.Import.Tick();
        race.Import.BeforeFinalPublishForChecks = _ =>
        {
            Task.Run(() => race.Ownership.Touch(raceQuads[1].Cx, raceQuads[1].Cz)).Wait(2_000);
        };
        race.Import.ApplyReady();
        race.Import.BeforeFinalPublishForChecks = null;
        c.True(race.Host.Groups.Count == 1 && race.Host.Groups[0].Count == 3,
            "veto: a cross-thread touch after residency drops only that sibling before publication");
        CaptureResult raced = raceCaptures[raceTickets.FindIndex(t => t.Cx == raceQuads[1].Cx && t.Cz == raceQuads[1].Cz)];
        c.Eq(0, raced.RunsByColumn.Length, "veto: the late-touched sibling's pooled batch is returned once");
        LodSection raceSection = race.Pipeline.World.Sections[LodWorldGenSections.KeyForChunk(64, 64)];
        int racedCol = LodSection.ColumnIndex(LodWorldGenSections.ChunkColumnOffset(raceQuads[1].Cx),
            LodWorldGenSections.ChunkColumnOffset(raceQuads[1].Cz));
        c.False(raceSection.Captured[racedCol], "veto: the late-touched sibling's dormant terrain never reaches the cache");
        int siblingCol = LodSection.ColumnIndex(LodWorldGenSections.ChunkColumnOffset(raceQuads[0].Cx),
            LodWorldGenSections.ChunkColumnOffset(raceQuads[0].Cz));
        c.True(raceSection.Captured[siblingCol], "veto: the still-dormant siblings publish normally");
        c.Eq(3, race.Pipeline.StagedClaimCount, "veto: only the three dormant siblings stage claims");
        c.Eq(1, race.Outcomes().Count(o => o.Outcome == EnumDirectImportOutcome.Deferred),
            "veto: the late-touched sibling is deferred cleanly");

        // Seeded, loaded, queued or world-generation columns never get a ticket at all.
        var admission = new Rig();
        admission.Ownership.Touch(70, 70);
        admission.Host.Resident.Add((71, 70));
        admission.Host.Queued.Add((70, 71));
        admission.Host.WorldGen.Add((71, 71));
        c.True(Quadrants(70, 70).All(p => admission.Import.Check(p.Cx, p.Cz) == EnumDirectAdmit.Live),
            "admission: every live-owned column goes the engine way");

        // A column that goes live while queued is handed to the engine path at dispatch.
        var dispatch = new Rig();
        Admit(c, dispatch, 80, 80);
        dispatch.Ownership.Touch(80, 80);
        dispatch.Import.Tick();
        c.Eq(0, dispatch.TakeTickets().Count, "dispatch: no ticket for a column that went live while queued");
        c.Eq(EnumDirectImportOutcome.Fallback, dispatch.Outcomes().Single().Outcome, "dispatch: the live path serves it");

        // Staged claims die with a later live touch, before any snapshot carries them.
        var staged = new Rig();
        foreach ((int cx, int cz) in Quadrants(90, 90)) Admit(c, staged, cx, cz);
        staged.Import.Tick();
        foreach (LodDirectImportTicket t in staged.TakeTickets()) staged.Complete(t);
        staged.Import.Tick();
        staged.Import.ApplyReady();
        staged.Pipeline.DirectClaimInvalidated = staged.Import.OnClaimInvalidated;
        staged.Pipeline.QueueColumn(91, 91);
        LodColumnClaim[] carried = staged.Pipeline.ClaimsForSnapshot(LodWorld.SectionKey(0, 45, 45))!;
        c.True(carried.Length == 3 && carried.All(cl => !(cl.Cx == 91 && cl.Cz == 91)),
            "veto: a live capture request drops the column's uncommitted claim from the next snapshot");
        c.True(staged.Outcomes().Single().Outcome == EnumDirectImportOutcome.Deferred, "veto: and the column leaves the import");
    }

    static void ReadOutcomes(Check c)
    {
        var rig = new Rig();
        Admit(c, rig, 100, 100);
        Admit(c, rig, 102, 100);
        Admit(c, rig, 104, 100);
        Admit(c, rig, 106, 100);
        rig.Import.Tick();
        List<LodDirectImportTicket> tickets = rig.TakeTickets();
        rig.Complete(tickets[0], EnumDirectImportRead.Fallback);
        rig.Complete(tickets[1], EnumDirectImportRead.Shadowed);
        rig.Complete(tickets[2], EnumDirectImportRead.Transient);
        rig.Complete(tickets[3], EnumDirectImportRead.Corrupt);
        rig.Import.Tick();
        List<LodDirectImportOutcome> first = rig.Outcomes();
        c.True(first.Count == 2 && first.All(o => o.Outcome == EnumDirectImportOutcome.Fallback),
            "outcomes: oversized/unsupported and shadowed columns go to the game's loader");
        c.Eq(2, rig.Import.Outstanding, "outcomes: busy and corrupt columns stay, to be retried");

        for (int attempt = 0; attempt < 20 && rig.Import.Outstanding > 0; attempt++)
        {
            rig.Now += 5_000;
            rig.Import.Tick();
            foreach (LodDirectImportTicket t in rig.TakeTickets())
                rig.Complete(t, t.Cx == 104 ? EnumDirectImportRead.Transient : EnumDirectImportRead.Corrupt);
            rig.Import.Tick();
        }
        List<LodDirectImportOutcome> later = rig.Outcomes();
        c.True(later.Single(o => LodColumnMap.KeyCx(o.Key) == 104).Outcome == EnumDirectImportOutcome.Fallback,
            "outcomes: a column busy through every retry goes to the game's loader");
        c.True(later.Single(o => LodColumnMap.KeyCx(o.Key) == 106).Outcome == EnumDirectImportOutcome.Failed,
            "outcomes: a column corrupt through every retry fails unclaimed");
        c.Eq((long)LodDirectImport.MaxTransientAttempts, rig.Import.TransientRetries,
            "outcomes: busy answers retried up to their bound");
        c.Eq((long)LodDirectImport.MaxCorruptAttempts, rig.Import.Corrupt, "outcomes: corrupt answers retried up to theirs");
        c.Eq(0, rig.Pipeline.StagedClaimCount, "outcomes: no claim staged for any of them");
        c.False(rig.Import.Disabled, "outcomes: busy and corrupt answers never turn the reader off");

        var gone = new Rig();
        Admit(c, gone, 200, 200);
        Admit(c, gone, 210, 200);
        gone.Import.Tick();
        List<LodDirectImportTicket> both = gone.TakeTickets();
        gone.Complete(both[0], EnumDirectImportRead.Unavailable);
        gone.Import.Tick();
        c.True(gone.Import.Disabled && !gone.Import.Accepting, "outcomes: an unavailable reader disables the import for the session");
        c.Eq(EnumDirectAdmit.Off, gone.Import.Check(300, 300), "outcomes: and the sweep stops admitting");
        gone.Complete(both[1]);
        gone.Import.Tick();
        gone.Import.ApplyReady();
        c.Eq(1, gone.Host.Groups.Count, "outcomes: a column already captured before the failure still publishes");
    }

    static void Backpressure(Check c)
    {
        var rig = new Rig();
        c.Eq(EnumDirectAdmit.Admit, rig.Import.Check(1, 1), "backpressure: idle admits");
        rig.Host.Dirty = LodDirectImportBudget.MaxDirtySections;
        c.Eq(EnumDirectAdmit.Full, rig.Import.Check(1, 1), "backpressure: a backed-up dirty set holds admission");
        rig.Host.Dirty = 0;
        rig.Host.PendingSave = LodDirectImportBudget.BudgetBytes(8) + 1;
        c.Eq(EnumDirectAdmit.Full, rig.Import.Check(1, 1), "backpressure: frozen snapshot bytes hold admission");
        rig.Host.PendingSave = 0;
        rig.Host.Backlog = LodPipeline.MaxStorageBacklog;
        c.Eq(EnumDirectAdmit.Full, rig.Import.Check(1, 1), "backpressure: a long storage queue holds admission");
        rig.Host.Backlog = 0;
        int admitted = 0;
        for (int i = 0; i < 1000 && rig.Import.Check(i * 2, 500) == EnumDirectAdmit.Admit; i++)
        {
            rig.Import.Admit(i * 2, 500, null);
            admitted++;
        }
        c.True(admitted > 0 && admitted < 1000, "backpressure: the rate and queue bound admission within a tick");

        var live = new Rig();
        Admit(c, live, 2, 2);
        live.Import.Tick();
        live.Complete(live.TakeTickets()[0]);
        live.Import.Tick();
        live.Host.LiveWaiting = 3;
        live.Import.ApplyReady();
        c.Eq(0, live.Host.Groups.Count, "preemption: imports wait while live capture results are still waiting");
        live.Host.LiveWaiting = 0;
        live.Import.ApplyReady();
        c.Eq(1, live.Host.Groups.Count, "preemption: and publish once they are applied");

        using var waiting = new Rig();
        long columnBytes = LodDirectImportBudget.ColumnBytes(8);
        long budget = LodDirectImportBudget.BudgetBytes(8);
        int queueSize = LodDirectImport.MaxQueued + LodDirectImportBudget.MaxInFlight(8);
        int queued = 0;
        for (int i = 0; i < queueSize; i++)
        {
            waiting.Now += 1_000;
            if (waiting.Import.Check(i * 2, 500) != EnumDirectAdmit.Admit) break;
            waiting.Import.Admit(i * 2, 500, null);
            queued++;
        }
        c.Eq(queueSize, queued, "backpressure: the full admission queue is ready before dispatch starts");
        waiting.Host.LiveWaiting = 1;
        waiting.Import.Tick();
        for (int i = 0; i < queueSize; i++)
        {
            List<LodDirectImportTicket> batch = waiting.TakeTickets();
            if (batch.Count == 0) break;
            foreach (var ticket in batch) waiting.Complete(ticket)!.EstimatedBytes = columnBytes;
            waiting.Import.Tick();
            waiting.Import.ApplyReady();
        }
        c.Eq(0, waiting.Host.Groups.Count, "backpressure: live captures block publishing throughout the batch");
        c.Eq(budget, waiting.Import.HeldBytes, "backpressure: waiting captures reach the byte watermark");
        c.Eq(budget / columnBytes, waiting.Import.Dispatched, "backpressure: dispatch stops at the watermark with tickets still waiting");
        c.Eq(0, waiting.TakeTickets().Count, "backpressure: no extra tickets reached the worker");
        waiting.Host.LiveWaiting = 0;
        waiting.Import.ApplyReady();
        waiting.Import.Tick();
        c.True(waiting.TakeTickets().Count > 0, "backpressure: dispatch resumes when publishing frees bytes");

        using var single = new Rig();
        Admit(c, single, 0, 0);
        Admit(c, single, 2, 0);
        single.Host.PendingSave = budget;
        single.Import.Tick();
        c.Eq(1, single.TakeTickets().Count, "backpressure: an idle importer can dispatch one column during a full checkpoint");
    }

    // ---- Claims in the row's transaction ----

    static void StoreClaimsAtomic(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "cache.db");
        using (var store = new LodStore(new CaptureLogger(), versionSections: true))
        {
            c.True(store.Open(path), "store claims: the cache opens");
            LodSaveSnapshot good = Fixtures.Snapshot(Fixtures.SolidSection(), sx: 3, sz: 4, codes: new[] { "game:rock" });
            good.ColumnClaims = new[] { new LodColumnClaim(6, 8, 0xAAUL, 1), new LodColumnClaim(7, 9, 0xBBUL, 2) };
            LodSaveSnapshot skipped = Fixtures.Snapshot(Fixtures.SolidSection(), sx: 9, sz: 9, codes: new[] { "game:rock" });
            skipped.PaletteCodes = new string[ushort.MaxValue + 1];
            skipped.PaletteColors = new int[ushort.MaxValue + 1];
            skipped.PaletteFlags = new byte[ushort.MaxValue + 1];
            skipped.ColumnClaims = new[] { new LodColumnClaim(18, 18, 0xCCUL, 3) };
            string?[] errors = store.SaveBatch(new[] { good, skipped });
            c.True(errors[0] == null && errors[1] != null, "store claims: one row commits, one is refused");
            Dictionary<long, ulong> claims = store.LoadColumnFingerprints();
            c.True(claims.TryGetValue(LodColumnMap.Key(6, 8), out ulong a) && a == 0xAA
                && claims.TryGetValue(LodColumnMap.Key(7, 9), out ulong b) && b == 0xBB,
                "store claims: the committed row's claims are durable with it");
            c.False(claims.ContainsKey(LodColumnMap.Key(18, 18)), "store claims: a refused row writes no claim");

            c.True(store.SaveColumnClaims(new[]
            {
                new LodColumnClaimWrite(new[] { new LodColumnClaim(1, 1, 5) }, Forget: false, Confirm: false),
                new LodColumnClaimWrite(new[] { new LodColumnClaim(1, 1, 0) }, Forget: true, Confirm: false),
                new LodColumnClaimWrite(new[] { new LodColumnClaim(2, 2, 6) }, Forget: false, Confirm: false),
            }), "store claims: claim writes commit as one transaction");
            claims = store.LoadColumnFingerprints();
            c.True(!claims.ContainsKey(LodColumnMap.Key(1, 1)) && claims[LodColumnMap.Key(2, 2)] == 6,
                "store claims: in order - a forget after a record leaves nothing");

            // The neighbour section's claims survive the corrupt row's deletion.
            store.SaveBatch(new[] { WithClaims(Fixtures.Snapshot(Fixtures.SolidSection(), sx: 4, sz: 4, codes: new[] { "game:rock" }),
                new LodColumnClaim(8, 8, 0xDD), new LodColumnClaim(9, 9, 0xEE)) });
        }

        // A corrupt level-0 row is deleted on sight, and its four claims with it, in one transaction.
        using (SqliteConnection conn = SavegameDecoderChecks.OpenWritable(path))
        {
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Section SET Data = X'05FFFFFFFF00' WHERE Detail = 0 AND SX = 3 AND SZ = 4";
            c.Eq(1, cmd.ExecuteNonQuery(), "store claims: the fixture row is damaged");
        }
        using (var store = new LodStore(new CaptureLogger(), versionSections: true))
        {
            store.Open(path);
            c.True(store.LoadSection(0, 3, 4, TestApi.World(), resolveBlockIds: false) == null, "store claims: the damaged row reads as nothing");
            Dictionary<long, ulong> claims = store.LoadColumnFingerprints();
            c.False(claims.ContainsKey(LodColumnMap.Key(6, 8)) || claims.ContainsKey(LodColumnMap.Key(7, 9)),
                "store claims: its columns' claims went with it");
            c.True(claims.ContainsKey(LodColumnMap.Key(8, 8)) && claims.ContainsKey(LodColumnMap.Key(9, 9)),
                "store claims: a neighbouring section's claims stay");
            c.True(claims.ContainsKey(LodColumnMap.Key(2, 2)), "store claims: and so do claims outside its four columns");
        }

        // Coalescing: a newer snapshot replacing a pending one keeps the earlier claim because it carries it.
        using (var store = new LodStore(new CaptureLogger(), versionSections: true))
        {
            store.Open(path);
            using var worker = new LodStorageThread(store, autoCommitSaves: false);
            LodSaveSnapshot r1 = WithClaims(Fixtures.Snapshot(Fixtures.SolidSection(), sx: 30, sz: 30, codes: new[] { "game:rock" }, revision: 1),
                new LodColumnClaim(60, 60, 1, 1));
            LodSaveSnapshot r2 = WithClaims(Fixtures.Snapshot(Fixtures.SolidSection(), sx: 30, sz: 30, codes: new[] { "game:rock" }, revision: 2),
                new LodColumnClaim(60, 60, 1, 1), new LodColumnClaim(61, 61, 2, 2));
            worker.Enqueue(r1);
            long held = worker.PendingSaveSnapshotBytes;
            c.True(held == r1.EstimatedBytes && held > 0, "storage: pending snapshot bytes are counted");
            worker.Enqueue(r2);
            c.Eq(r2.EstimatedBytes, worker.PendingSaveSnapshotBytes, "storage: a replaced snapshot gives its bytes back");
            c.True(worker.Drain(5000), "storage: the coalesced checkpoint commits");
            c.Eq(0L, worker.PendingSaveSnapshotBytes, "storage: and nothing is held after");
            var completions = new List<LodSaveCompletion>();
            while (worker.TryTakeSaveCompletion(out LodSaveCompletion done)) completions.Add(done);
            c.True(completions.Count == 1 && completions[0].Revision == 2 && completions[0].Succeeded
                && completions[0].Claims!.Length == 2, "storage: one acknowledgement, carrying every claim of the row");
            Dictionary<long, ulong> claims = store.LoadColumnFingerprints();
            c.True(claims.ContainsKey(LodColumnMap.Key(60, 60)) && claims.ContainsKey(LodColumnMap.Key(61, 61)),
                "storage: the earlier quadrant's claim survived the coalesced write");

            worker.EnqueueClaimWrite(new LodColumnClaimWrite(new[] { new LodColumnClaim(70, 70, 9, 5) }, Forget: false, Confirm: true));
            var watch = Stopwatch.StartNew();
            LodClaimWriteCompletion confirmed = default;
            while (watch.ElapsedMilliseconds < 5000 && !worker.TryTakeClaimCompletion(out confirmed)) Thread.Sleep(5);
            c.True(confirmed.Succeeded && confirmed.Claims?.Single().Cx == 70, "storage: a claim alone is written off-thread and acknowledged");
            c.True(store.LoadColumnFingerprints().ContainsKey(LodColumnMap.Key(70, 70)), "storage: and is durable");
        }

        // A failed transaction acknowledges failure and records nothing.
        using (var store = new LodStore(new CaptureLogger(), versionSections: true))
        {
            store.Open(path);
            using var worker = new LodStorageThread(store, autoCommitSaves: false);
            store.Close();
            worker.Enqueue(WithClaims(Fixtures.Snapshot(Fixtures.SolidSection(), sx: 40, sz: 40, codes: new[] { "game:rock" }),
                new LodColumnClaim(80, 80, 1, 1)));
            worker.Drain(5000);
            c.True(worker.TryTakeSaveCompletion(out LodSaveCompletion failed) && !failed.Succeeded,
                "storage: a failed checkpoint says so");
        }
        using (var store = new LodStore(new CaptureLogger(), versionSections: true))
        {
            store.Open(path);
            c.False(store.LoadColumnFingerprints().ContainsKey(LodColumnMap.Key(80, 80)), "storage: and wrote no claim");
        }
    }

    static void PipelineClaims(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        var api = TestApi.Create(dir);
        LodPipeline pipeline = OpenPipeline(api);
        var committed = new List<LodColumnClaim>();
        var invalidated = new List<(int, int)>();
        pipeline.DirectClaimsCommitted = claims => committed.AddRange(claims);
        pipeline.DirectClaimInvalidated = (cx, cz) => invalidated.Add((cx, cz));
        long key = LodWorld.SectionKey(0, 2, 3);
        (int Cx, int Cz)[] q = Quadrants(4, 6).ToArray();

        // Staged claims ride every snapshot of the key until committed.
        pipeline.ApplyDirectImportGroup(key, new[] { Capture(q[0].Cx, q[0].Cz, Rock, 40, EnumCaptureSource.DirectSavegameImport) },
            new[] { new LodColumnClaim(q[0].Cx, q[0].Cz, 11, 1) });
        c.Eq(1, pipeline.ClaimsForSnapshot(key)!.Length, "pipeline claims: the first quadrant's claim rides the next snapshot");
        pipeline.ApplyDirectImportGroup(key, new[] { Capture(q[1].Cx, q[1].Cz, Rock, 40, EnumCaptureSource.DirectSavegameImport) },
            new[] { new LodColumnClaim(q[1].Cx, q[1].Cz, 12, 2) });
        c.Eq(2, pipeline.ClaimsForSnapshot(key)!.Length,
            "pipeline claims: a later snapshot still carries the earlier, uncommitted one (a coalesced write keeps it)");

        // A live capture of a column invalidates its uncommitted claim at once.
        MethodInfo apply = typeof(LodPipeline).GetMethod("ApplyOneCaptureResult", BindingFlags.NonPublic | BindingFlags.Instance)!;
        apply.Invoke(pipeline, new object[] { Capture(q[1].Cx, q[1].Cz, Dirt, 41, EnumCaptureSource.Live, observed: true) });
        c.True(invalidated.SequenceEqual(new[] { (q[1].Cx, q[1].Cz) }), "pipeline claims: a live capture drops the column's staged claim");
        c.Eq(1, pipeline.StagedClaimCount, "pipeline claims: leaving the other");

        Persist(pipeline);
        c.True(committed.Count == 1 && committed[0].Cx == q[0].Cx && committed[0].Fingerprint == 11,
            "pipeline claims: the remaining claim commits with the row and is confirmed once");
        c.Eq(0, pipeline.StagedClaimCount, "pipeline claims: nothing left staged");

        // Already durable and unchanged: rewrite the row with the new claim.
        committed.Clear();
        c.False(pipeline.World.SaveDirty.Contains(key), "pipeline claims: the section is clean and durable");
        long revision = pipeline.World.PersistenceRevision(key);
        pipeline.ApplyDirectImportGroup(key, new[] { Capture(q[0].Cx, q[0].Cz, Rock, 40, EnumCaptureSource.DirectSavegameImport) },
            new[] { new LodColumnClaim(q[0].Cx, q[0].Cz, 21, 3) });
        c.Eq(revision + 1, pipeline.World.PersistenceRevision(key), "pipeline claims: an unchanged import saves its row with the claim");
        Pump(pipeline, () => committed.Count > 0);
        c.True(committed.Count == 1 && committed[0].Fingerprint == 21, "pipeline claims: its claim is confirmed asynchronously");

        // A failed or stale acknowledgement confirms nothing.
        committed.Clear();
        pipeline.ApplyDirectImportGroup(key, new[] { Capture(q[2].Cx, q[2].Cz, Grass, 44, EnumCaptureSource.DirectSavegameImport) },
            new[] { new LodColumnClaim(q[2].Cx, q[2].Cz, 31, 4) });
        MethodInfo confirm = typeof(LodPipeline).GetMethod("ConfirmClaims", BindingFlags.NonPublic | BindingFlags.Instance)!;
        confirm.Invoke(pipeline, new object[] { new[] { new LodColumnClaim(q[2].Cx, q[2].Cz, 31, 99) } });
        c.Eq(0, committed.Count, "pipeline claims: an acknowledgement for another attempt confirms nothing");
        pipeline.InvalidateStagedClaim(q[2].Cx, q[2].Cz);
        confirm.Invoke(pipeline, new object[] { new[] { new LodColumnClaim(q[2].Cx, q[2].Cz, 31, 4) } });
        c.Eq(0, committed.Count, "pipeline claims: nor one for a claim the live game invalidated first");
        var liveBeforeConfirm = new LodColumnClaim(q[3].Cx, q[3].Cz, 41, 5);
        pipeline.ApplyDirectImportGroup(key,
            new[] { Capture(q[3].Cx, q[3].Cz, Dirt, 42, EnumCaptureSource.DirectSavegameImport) },
            new[] { liveBeforeConfirm });
        pipeline.LiveOwnership.Touch(q[3].Cx, q[3].Cz);
        confirm.Invoke(pipeline, new object[] { new[] { liveBeforeConfirm } });
        c.True(committed.Count == 0 && pipeline.StagedClaimCount == 0,
            "pipeline claims: confirmation itself checks liveness even before the next tick");

        string? path = pipeline.DbPath;
        pipeline.Close();
        using var store = new LodStore(new CaptureLogger(), versionSections: true);
        store.Open(path!);
        Dictionary<long, ulong> claims = store.LoadColumnFingerprints();
        c.True(claims.TryGetValue(LodColumnMap.Key(q[0].Cx, q[0].Cz), out ulong print) && print == 21,
            "pipeline claims: the durable claim survives a restart");
        c.False(claims.ContainsKey(LodColumnMap.Key(q[1].Cx, q[1].Cz)), "pipeline claims: the invalidated column was never claimed");
        pipeline.Dispose();
    }

    static void InFlightClaimInvalidation(Check c, string dir)
    {
        foreach (bool rewriteLive in new[] { true, false })
        {
            string label = rewriteLive ? "in-flight changed row" : "in-flight unchanged row";
            string cache = Path.Combine(dir, rewriteLive ? "changed" : "unchanged");
            LodPipeline pipeline = OpenPipeline(TestApi.Create(cache));
            const int cx = 2, cz = 2;
            long key = LodWorldGenSections.KeyForChunk(cx, cz);
            long column = LodColumnMap.Key(cx, cz);
            var claim = new LodColumnClaim(cx, cz, 77, 1);
            pipeline.ApplyDirectImportGroup(key, new[] { Capture(cx, cz, Rock, 40, EnumCaptureSource.DirectSavegameImport) },
                new[] { new LodColumnClaim(cx, cz, 66) });
            Persist(pipeline);
            c.Eq(66UL, pipeline.LoadColumnFingerprints().GetValueOrDefault(column), label + ": seeded a durable older claim");

            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var frozen = new System.Collections.Concurrent.ConcurrentQueue<LodSaveSnapshot>();
            LodStorageThread writer = pipeline.StorageThread!;
            writer.BeforeSaveBatchForChecks = batch =>
            {
                foreach (LodSaveSnapshot snapshot in batch.Where(s => s.Key == key)) frozen.Enqueue(snapshot);
                if (!batch.Any(s => s.ColumnClaims?.Contains(claim) == true)) return;
                entered.Set();
                if (!release.Wait(5_000)) throw new TimeoutException("the test did not release the frozen claim snapshot");
            };
            int confirmed = 0;
            pipeline.DirectClaimsCommitted = claims => confirmed += claims.Count;
            bool changed = pipeline.ApplyDirectImportGroup(key,
                new[] { Capture(cx, cz, Rock, rewriteLive ? 51 : 40, EnumCaptureSource.DirectSavegameImport) },
                new[] { claim });
            c.Eq(rewriteLive, changed, label + ": exercising the intended publication path");
            try
            {
                pipeline.RequestPersistenceCheckpoint();
                pipeline.Tick();
                writer.CommitPendingSaves();
                c.True(entered.Wait(3_000), label + ": the writer holds a frozen row with the new claim");
                pipeline.LiveOwnership.Touch(cx, cz);
                if (rewriteLive)
                {
                    MethodInfo apply = typeof(LodPipeline).GetMethod("ApplyOneCaptureResult", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    apply.Invoke(pipeline, new object[] { Capture(cx, cz, Dirt, 62, EnumCaptureSource.Live, observed: true) });
                    pipeline.Tick();
                    c.Eq(66UL, pipeline.LoadColumnFingerprints().GetValueOrDefault(column),
                        label + ": deletion waits behind the snapshot carrying the invalidated claim");
                }
            }
            finally
            {
                release.Set();
            }
            c.True(writer.Drain(5_000), label + ": the old transaction completes before the owning thread handles its acknowledgement");
            c.Eq(77UL, pipeline.LoadColumnFingerprints().GetValueOrDefault(column),
                label + ": the old transaction actually committed the new claim");
            pipeline.Tick();
            c.Eq(0, confirmed, label + ": the invalidated claim never fires DirectClaimsCommitted");
            c.Eq(1L, pipeline.DirectClaimsInvalidated, label + ": the owning thread invalidates the dormant claim");
            string path = pipeline.DbPath!;
            pipeline.Close();
            c.Eq(rewriteLive, frozen.Any(s => s.ColumnClaimDeletions?.Any(d => d.Cx == cx && d.Cz == cz) == true),
                label + ": a newer live row deletes the claim in its transaction, a clean row uses ordered forget");
            using var store = new LodStore(new CaptureLogger(), versionSections: true);
            store.Open(path);
            c.False(store.LoadColumnFingerprints().ContainsKey(column), label + ": no dormant fingerprint survives reopening");
            LodSection? row = store.LoadSection(0, 1, 1, TestApi.World());
            c.Eq(rewriteLive ? 62 : 40, TopAt(row, 0, 0), label + ": reopening preserves the expected terrain");
            pipeline.Dispose();
        }
    }

    // ---- Bounded server residency ----

    static void ServerResidency(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        var api = TestApi.Create(dir);
        LodPipeline pipeline = OpenPipeline(api);
        var keys = new List<long>();
        for (int s = 0; s < 6; s++)
        {
            long key = LodWorld.SectionKey(0, 10 + s * 2, 10);
            keys.Add(key);
            pipeline.ApplyDirectImportGroup(key, new[] { Capture((10 + s * 2) * 2, 20, Rock, 30 + s, EnumCaptureSource.DirectSavegameImport) },
                Array.Empty<LodColumnClaim>());
        }
        long sum = pipeline.World.Sections.Values.Sum(sec => sec.EstimatedContentBytes);
        c.Eq(sum, pipeline.ResidentSectionBytes, "residency: resident bytes match the resident sections");
        c.Eq(0, pipeline.EvictCleanToBudget(0, 64), "residency: nothing dirty or unpersisted is evicted");
        Persist(pipeline);
        // A section with a claim waiting, and one a caller still needs, stay put.
        pipeline.ApplyDirectImportGroup(keys[0], new[] { Capture(20, 21, Dirt, 33, EnumCaptureSource.DirectSavegameImport) },
            new[] { new LodColumnClaim(20, 21, 5, 1) });
        List<long> top = pipeline.World.Sections.Keys.Where(k => LodWorld.KeyLevel(k) == LodWorld.MaxLevel).ToList();
        int evicted = pipeline.EvictCleanToBudget(0, 64, key => key == keys[1]);
        c.True(evicted > 0, "residency: clean durable sections are evicted over the budget");
        c.True(pipeline.World.Sections.ContainsKey(keys[0]), "residency: a section with a staged claim stays");
        c.True(pipeline.World.Sections.ContainsKey(keys[1]), "residency: so does one a caller still needs");
        c.False(pipeline.World.Sections.ContainsKey(keys[2]), "residency: an ordinary clean one goes");
        c.True(keys.All(k => pipeline.World.HasDataSet.Contains(k) && pipeline.World.AvailableDataSet.Contains(k)),
            "residency: evicted keys stay known, so they reload");
        c.Eq(pipeline.World.Sections.Values.Sum(sec => sec.EstimatedContentBytes), pipeline.ResidentSectionBytes,
            "residency: resident bytes follow evictions");
        c.True(top.Count > 0 && top.All(pipeline.World.Sections.ContainsKey), "residency: top-level sections are never evicted");

        // A late quadrant for an evicted section reloads it first and merges without clobbering.
        long late = keys[2];
        int sx = LodWorld.KeySx(late), sz = LodWorld.KeySz(late);
        var host = new PipelineHost(pipeline);
        c.False(host.EnsureSectionResident(late), "residency: a late quadrant's section is reloaded asynchronously first");
        Pump(pipeline, () => pipeline.World.Sections.ContainsKey(late));
        c.True(host.EnsureSectionResident(late), "residency: and is resident once the reload lands");
        pipeline.ApplyDirectImportGroup(late, new[] { Capture(sx * 2 + 1, sz * 2 + 1, Grass, 36, EnumCaptureSource.DirectSavegameImport) },
            new[] { new LodColumnClaim(sx * 2 + 1, sz * 2 + 1, 7, 2) });
        LodSection merged = pipeline.World.Sections[late];
        c.True(merged.Captured[LodSection.ColumnIndex(0, 0)] && merged.Captured[LodSection.ColumnIndex(31, 31)],
            "residency: the earlier quadrant survived the late one's merge");

        // A parent evicted while its child changes is reloaded for the propagation.
        Persist(pipeline);
        pipeline.EvictCleanToBudget(0, 256);
        long parent = LodWorld.ParentKey(late);
        c.False(pipeline.World.Sections.ContainsKey(parent), "residency: the parent was evicted too");
        pipeline.ApplyDirectImportGroup(late, new[] { Capture(sx * 2, sz * 2 + 1, Dirt, 38, EnumCaptureSource.DirectSavegameImport) },
            Array.Empty<LodColumnClaim>());
        Pump(pipeline, () => !pipeline.World.MipDirty.Contains(late) && pipeline.World.Sections.ContainsKey(parent));
        c.True(pipeline.World.Sections.TryGetValue(parent, out LodSection? reloaded) && reloaded.CapturedColumns > 0,
            "residency: the parent came back and absorbed the child");

        // A live capture landing while its section's checkpoint is in flight stays dirty for the next one.
        pipeline.ApplyDirectImportGroup(keys[3], new[] { Capture(LodWorld.KeySx(keys[3]) * 2, 20, Grass, 50, EnumCaptureSource.DirectSavegameImport) },
            Array.Empty<LodColumnClaim>());
        pipeline.RequestPersistenceCheckpoint();
        pipeline.Tick();
        MethodInfo apply = typeof(LodPipeline).GetMethod("ApplyOneCaptureResult", BindingFlags.NonPublic | BindingFlags.Instance)!;
        apply.Invoke(pipeline, new object[] { Capture(LodWorld.KeySx(keys[3]) * 2, 20, Dirt, 52, EnumCaptureSource.Live, observed: true) });
        Persist(pipeline);
        c.False(pipeline.World.SaveDirty.Contains(keys[3]), "residency: the live capture reached disk in a later checkpoint");
        string? path = pipeline.DbPath;
        pipeline.Close();
        pipeline.Dispose();
        using var store = new LodStore(new CaptureLogger(), versionSections: true);
        store.Open(path!);
        LodSection? row = store.LoadSection(0, LodWorld.KeySx(keys[3]), LodWorld.KeySz(keys[3]), TestApi.World(), resolveBlockIds: false);
        c.True(row != null && row.ColumnRuns(LodSection.ColumnIndex(0, 0)).Length == 1
            && LodSection.RunYTop(row.ColumnRuns(LodSection.ColumnIndex(0, 0))[0]) == 52,
            "residency: and the stored row is the live one");
    }

    // ---- Client precedence: Option A convergence ----

    static void ClientConvergence(Check c)
    {
        const int col = 5;
        LodSection Section(int top, bool observed)
        {
            var s = new LodSection();
            s.FindOrAddPaletteEntry(Rock, 0x112233, 0);
            s.SetColumn(col, new[] { LodSection.PackRun(0, top, 1) });
            s.SetSnowStateObserved(col, observed);
            return s;
        }

        // t1: the server commits import C1. t2: the column loads live. t3: the client captures C2.
        LodSection serverV1 = Section(70, observed: true);
        LodSection client = Section(90, observed: true);
        // t4: the client merges the server's C1 (newer-wins, the worst case), briefly regressing.
        client.MergeFrom(serverV1, LodMergeMode.NewerWins);
        c.Eq(70, LodSection.RunYTop(client.ColumnRuns(col)[0]), "convergence: at t4 the client may briefly show the import");
        // The server captured C2 live meanwhile: its own veto never lets C1 overwrite that.
        LodSection server = Section(70, observed: true);
        server.MergeFrom(Section(90, observed: true), LodMergeMode.NewerWins);
        // Its next live checkpoint commits C2 as v2, and the client merges it.
        client.MergeFrom(server, LodMergeMode.NewerWins);
        c.Eq(90, LodSection.RunYTop(client.ColumnRuns(col)[0]), "convergence: v2 heals the client to the live capture");
        // With the revision check in play the client keeps its newer capture outright.
        LodSection kept = Section(90, observed: true);
        kept.MergeFrom(serverV1, LodMergeMode.FillMissing);
        c.Eq(90, LodSection.RunYTop(kept.ColumnRuns(col)[0]), "convergence: a capture newer than the request is never overwritten");
    }

    // ---- The sweep's accounting ----

    static void SweepAccounting(Check c)
    {
        ICoreServerAPI sapi = TestApi.CreateServer();
        var sweep = new LodSavegameSweep(sapi, new CaptureLogger(), 16, 0, null, (_, _) => { }, () => 0,
            columnDurable: (_, _) => false, rememberFingerprint: (_, _, _) => { });
        var rig = new Rig();
        sweep.DirectImport = rig.Import;
        typeof(LodSavegameSweep).GetProperty("Probing")!.SetValue(sweep, false);
        var tally = (LodImportTally)typeof(LodSavegameSweep).GetField("importTally", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sweep)!;
        MethodInfo drainOutcomes = typeof(LodSavegameSweep).GetMethod("DrainDirectOutcomes", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo stepDrain = typeof(LodSavegameSweep).GetMethod("StepDrain", BindingFlags.NonPublic | BindingFlags.Instance)!;

        foreach ((int cx, int cz) in Quadrants(300, 300)) { tally.Add(LodColumnMap.Key(cx, cz)); Admit(c, rig, cx, cz); }
        c.False((bool)stepDrain.Invoke(sweep, new object[] { 1_000L })!, "sweep: the drain waits for direct imports");
        rig.Import.Tick();
        List<LodDirectImportTicket> tickets = rig.TakeTickets();
        rig.Complete(tickets[0]);
        rig.Complete(tickets[1], EnumDirectImportRead.Fallback);
        rig.Complete(tickets[2], EnumDirectImportRead.Missing);
        rig.Complete(tickets[3]);
        rig.Import.Tick();
        rig.Import.ApplyReady();
        rig.Import.OnClaimsCommitted(rig.Pipeline.ClaimsForSnapshot(LodWorld.SectionKey(0, 150, 150))!);
        drainOutcomes.Invoke(sweep, null);
        c.Eq(2L, sweep.DirectCommitted, "sweep: committed imports are counted");
        c.Eq(2L, sweep.ImportCompleted, "sweep: and complete the import");
        c.Eq(1L, sweep.DirectDeferred, "sweep: a deferred column leaves the count");
        c.Eq(1, sweep.ImportPending, "sweep: only the fallback column is still pending");
        c.Eq(2L, sweep.FingerprintsRecorded, "sweep: committed claims enter the ledger without a second write");
        c.True(sweep.HoldsSection(LodWorld.SectionKey(0, 150, 150)) == false, "sweep: nothing of the finished group is held");
        c.False((bool)stepDrain.Invoke(sweep, new object[] { 2_000L })!, "sweep: the drain waits for the fallback load");
        c.True(sweep.Status.Contains("direct import enabled", StringComparison.Ordinal), "sweep: the status names the direct import");

        var failedSweep = new LodSavegameSweep(sapi, new CaptureLogger(), 16, 0, null, (_, _) => { }, () => 0,
            columnDurable: (_, _) => false, rememberFingerprint: (_, _, _) => { });
        using var failed = new Rig();
        failedSweep.DirectImport = failed.Import;
        var failedTally = (LodImportTally)typeof(LodSavegameSweep)
            .GetField("importTally", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(failedSweep)!;
        failedTally.Add(LodColumnMap.Key(400, 400));
        Admit(c, failed, 400, 400);
        for (int i = 0; i < LodDirectImport.MaxCorruptAttempts; i++)
        {
            failed.Now += 5_000;
            failed.Import.Tick();
            failed.Complete(failed.TakeTickets().Single(), EnumDirectImportRead.Corrupt);
            failed.Import.Tick();
        }
        drainOutcomes.Invoke(failedSweep, null);
        c.Eq(1L, failedSweep.DirectFailed, "sweep: exhausted corrupt reads count as one terminal failure");
        c.Eq(1, failedSweep.ImportIncomplete, "sweep: failure is counted as incomplete");
        c.Eq(0, failedSweep.ImportPending, "sweep: the failed key leaves the import tally");
        c.True((bool)stepDrain.Invoke(failedSweep, new object[] { failed.Now })!, "sweep: failures drain immediately");
        typeof(LodSavegameSweep).GetProperty("Done")!.SetValue(failedSweep, true);
        c.False(failedSweep.ImportFinished, "sweep: a drained import with failures is never reported as finished");
        c.False(failedSweep.ImportCompletedCleanly, "sweep: a drained import with failures is not clean");
        c.Eq(0, failed.Pipeline.StagedClaimCount, "sweep: a terminal failure stages no negative claim");

        failedTally.Add(LodColumnMap.Key(402, 400));
        Admit(c, failed, 402, 400);
        failed.Import.Tick();
        var capture = failed.Complete(failed.TakeTickets().Single())!;
        capture.SectionKey = LodWorld.SectionKey(0, 0, 0); // The real pipeline rejects this group.
        failed.Import.Tick();
        failed.Import.ApplyReady();
        drainOutcomes.Invoke(failedSweep, null);
        c.Eq(2L, failedSweep.DirectFailed, "sweep: an apply exception is also a terminal failure");
        c.Eq(2, failedSweep.ImportIncomplete, "sweep: failure counts accumulate");
        c.Eq(0, capture.RunsByColumn.Length, "sweep: failed publication returns its pooled batch");

        var failedLedger = (LodCaptureLedger)typeof(LodSavegameSweep)
            .GetField("ledger", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(failedSweep)!;
        failedLedger.Submitted(LodColumnMap.Key(404, 400));
        c.False((bool)stepDrain.Invoke(failedSweep, new object[] { failed.Now })!, "sweep: a later pending capture can still wait");
        c.True((bool)stepDrain.Invoke(failedSweep, new object[] { failed.Now + LodSavegameSweep.DrainStallTimeoutMs })!,
            "sweep: the later capture can time out");
        c.Eq(3, failedSweep.ImportIncomplete, "sweep: drain timeout adds to prior terminal failures");
    }

    // ---- Real SQLite: restart recovery ----

    static void EndToEndRestart(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "world.vcdbs");
        SavegameDecoderChecks.FixtureWorld world = SavegameDecoderChecks.SmallWorld();
        (int Cx, int Cz)[] good = Quadrants(0, 0).Concat(Quadrants(2, 0)).ToArray();
        SavegameDecoderChecks.WriteWorld(save, world, good, journal: "DELETE");
        (int Cx, int Cz)[] columns = good.Concat(new[] { (6, 0), (7, 0) }).ToArray();
        // One column with an unfinished pass, one whose chunk row is damaged.
        using (SqliteConnection conn = SavegameDecoderChecks.OpenWritable(save))
        {
            var unfinished = SavegameDecoderChecks.SmallWorld();
            unfinished.Pass = Vintagestory.API.Server.EnumWorldGenPass.Vegetation;
            (byte[] map, _) = SavegameDecoderChecks.BuildColumn(unfinished, 6, 0);
            SavegameDecoderChecks.Insert(conn, "mapchunk", LodSavegameScan.Index(6, 0, 0), map);
            (byte[] map7, byte[][] rows7) = SavegameDecoderChecks.BuildColumn(world, 7, 0);
            SavegameDecoderChecks.Insert(conn, "mapchunk", LodSavegameScan.Index(7, 0, 0), map7);
            SavegameDecoderChecks.Insert(conn, "chunk", LodSavegameScan.Index(7, 0, 0), rows7[0]);
            SavegameDecoderChecks.Insert(conn, "chunk", LodSavegameScan.Index(7, 1, 0), new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
            for (int y = 0; y < rows7.Length; y++)
                SavegameDecoderChecks.Insert(conn, "chunk", LodSavegameScan.Index(6, y, 0), rows7[y]);
        }
        var prints = new Dictionary<long, ulong>();
        using (var probe = new LodSavegameImportReader(new CaptureLogger(), save))
        {
            probe.Open();
            foreach ((int cx, int cz) in columns)
            {
                probe.ReadColumn(cx, cz, world.ChunksY, out LodSavegameColumnRows? rows);
                prints[LodColumnMap.Key(cx, cz)] = rows!.SealedFingerprint;
            }
        }

        string cacheDir = Path.Combine(dir, "cache");
        Directory.CreateDirectory(cacheDir);

        // Run 1, interrupted: the first section publishes and commits, then the session ends
        // before the second section is read.
        var run1 = Session.Open(cacheDir, save, world.ChunksY);
        foreach ((int cx, int cz) in Quadrants(0, 0)) run1.Import.Admit(cx, cz, prints[LodColumnMap.Key(cx, cz)]);
        run1.RunUntil(() => run1.Committed.Count == 4, c, "restart: the first section commits");
        run1.Close();
        Dictionary<long, ulong> afterRun1 = Session.Claims(cacheDir);
        c.True(Quadrants(0, 0).All(q => afterRun1.TryGetValue(LodColumnMap.Key(q.Cx, q.Cz), out ulong p) && p == prints[LodColumnMap.Key(q.Cx, q.Cz)]),
            "restart: the committed section's claims match the savegame's fingerprints");
        c.True(Quadrants(2, 0).All(q => !afterRun1.ContainsKey(LodColumnMap.Key(q.Cx, q.Cz))), "restart: unread columns stay unproven");

        // Run 2 recovers every unproven column; the proven ones are skipped by the ledger.
        var ledger = new LodCaptureLedger(afterRun1);
        ledger.SetSavegame(new Dictionary<long, ulong>(prints));
        List<(int Cx, int Cz)> todo = columns.Where(q => !ledger.AlreadyCaptured(LodColumnMap.Key(q.Cx, q.Cz))).ToList();
        c.True(todo.Count == 6 && todo.All(q => q.Cx >= 2), "restart: a second run examines exactly the unproven columns");
        var run2 = Session.Open(cacheDir, save, world.ChunksY);
        foreach ((int cx, int cz) in todo) run2.Import.Admit(cx, cz, prints[LodColumnMap.Key(cx, cz)]);
        run2.RunUntil(() => run2.Import.Outstanding == 0, c, "restart: the second run finishes");
        List<LodDirectImportOutcome> outcomes2 = run2.Outcomes;
        c.True(outcomes2.Single(o => o.Key == LodColumnMap.Key(6, 0)).Outcome == EnumDirectImportOutcome.Fallback,
            "restart: an unfinished generation pass goes to the game's loader");
        c.True(outcomes2.Single(o => o.Key == LodColumnMap.Key(7, 0)).Outcome == EnumDirectImportOutcome.Failed,
            "restart: a damaged row fails after its retries");
        c.Eq(4, outcomes2.Count(o => o.Outcome == EnumDirectImportOutcome.Committed), "restart: the rest commit");
        run2.Close();
        Dictionary<long, ulong> afterRun2 = Session.Claims(cacheDir);
        c.False(afterRun2.ContainsKey(LodColumnMap.Key(7, 0)), "restart: a corrupt column never records a claim");
        c.False(afterRun2.ContainsKey(LodColumnMap.Key(6, 0)), "restart: nor does one left to the game");

        // Run 3, warm: every proven column is skipped.
        var warm = new LodCaptureLedger(afterRun2);
        warm.SetSavegame(new Dictionary<long, ulong>(prints));
        c.True(columns.Where(q => q.Cx < 6).All(q => warm.AlreadyCaptured(LodColumnMap.Key(q.Cx, q.Cz))),
            "restart: a warm run skips every unchanged, proven column");

        // Busy savegame: retried without turning the reader off.
        var busy = Session.Open(Path.Combine(dir, "busycache"), save, world.ChunksY, busyTimeoutSeconds: 1);
        using (SqliteConnection holder = SavegameDecoderChecks.OpenWritable(save))
        {
            SavegameDecoderChecks.Execute(holder, "BEGIN EXCLUSIVE;");
            busy.Import.Admit(0, 0, prints[LodColumnMap.Key(0, 0)]);
            busy.RunUntil(() => busy.Import.TransientRetries > 0, c, "busy: the held file answers busy");
            c.True(busy.Import.Accepting && !busy.Import.Disabled, "busy: the reader stays on");
            SavegameDecoderChecks.Execute(holder, "COMMIT;");
        }
        busy.RunUntil(() => busy.Committed.Count == 1, c, "busy: once the game lets go, the column imports");
        busy.Close();

        // Oversized rows go to the game's loader; shadow mode leaves the cache untouched.
        var oversized = Session.Open(Path.Combine(dir, "oversized"), save, world.ChunksY, maxChunkRowBytes: 16);
        oversized.Import.Admit(0, 0, null);
        oversized.RunUntil(() => oversized.Import.Outstanding == 0, c, "oversized: answered");
        c.Eq(EnumDirectImportOutcome.Fallback, oversized.Outcomes.Single().Outcome, "oversized: routed to the game's loader");
        oversized.Close();

        var shadow = Session.Open(Path.Combine(dir, "shadow"), save, world.ChunksY, mode: EnumDirectImportMode.Shadow);
        foreach ((int cx, int cz) in Quadrants(0, 0).Concat(new[] { (7, 0), (8, 0) }))
            shadow.Import.Admit(cx, cz, null);
        shadow.RunUntil(() => shadow.Import.Outstanding == 0, c, "shadow: every column measured");
        c.True(shadow.Outcomes.Count == 6 && shadow.Outcomes.All(o => o.Outcome == EnumDirectImportOutcome.Fallback),
            "shadow: every column goes to the control path, including missing and exhausted corrupt reads");
        c.Eq(1L, shadow.Import.Missing, "shadow: the missing column is measured");
        c.Eq((long)LodDirectImport.MaxCorruptAttempts, shadow.Import.Corrupt, "shadow: the corrupt column is measured through its retry limit");
        c.True(shadow.Import.Shadowed == 4 && shadow.Import.ReadMs > 0, "shadow: with its reads measured");
        c.True(shadow.Pipeline.World.Sections.Count == 0 && shadow.Pipeline.StagedClaimCount == 0,
            "shadow: the cache never sees a shadow capture");
        shadow.Close();
        c.Eq(0, Session.Claims(Path.Combine(dir, "shadow")).Count, "shadow: and no claim is written");
    }

    static void ShutdownWhileBusy(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "world.vcdbs");
        SavegameDecoderChecks.FixtureWorld world = SavegameDecoderChecks.SmallWorld();
        SavegameDecoderChecks.WriteWorld(save, world, Quadrants(0, 0).Concat(new[] { (4, 4) }).ToArray(), journal: "DELETE");

        var session = Session.Open(Path.Combine(dir, "cache"), save, world.ChunksY, busyTimeoutSeconds: 2);
        foreach ((int cx, int cz) in Quadrants(0, 0)) session.Import.Admit(cx, cz, null);
        session.RunUntil(() => session.Committed.Count == 4 || session.Pipeline.StagedClaimCount == 4, c, "shutdown: the first section is published");

        using SqliteConnection holder = SavegameDecoderChecks.OpenWritable(save);
        SavegameDecoderChecks.Execute(holder, "BEGIN EXCLUSIVE;");
        session.Import.Admit(4, 4, null);
        session.Import.Tick();
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 2000 && session.Worker.InFlight == 0) Thread.Sleep(5);
        Thread.Sleep(300); // inside the busy wait now
        var stopping = Stopwatch.StartNew();
        session.Import.Stop();
        long stopMs = stopping.ElapsedMilliseconds;
        c.True(stopMs < 1500, $"shutdown: a read held busy is interrupted promptly ({stopMs} ms, busy timeout 2 s per attempt)");
        c.Eq(0, session.Import.Outstanding, "shutdown: unpublished work is discarded");
        c.Eq(0, session.Worker.PendingResults, "shutdown: and nothing is left queued");
        SavegameDecoderChecks.Execute(holder, "COMMIT;");
        string cache = session.CacheDir;
        session.Close();
        Dictionary<long, ulong> claims = Session.Claims(cache);
        c.True(Quadrants(0, 0).All(q => claims.ContainsKey(LodColumnMap.Key(q.Cx, q.Cz))),
            "shutdown: accepted, published work and its claims still flush on close");
        c.False(claims.ContainsKey(LodColumnMap.Key(4, 4)), "shutdown: the interrupted column stays unclaimed");
    }

    static void PartialCaptureFallsBack(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "partial.vcdbs");
        var world = SavegameDecoderChecks.SmallWorld();
        var originalRain = world.Rain;
        world.Rain = (x, z) => x == 63 && z == 63 ? 0 : originalRain(x, z);
        SavegameDecoderChecks.WriteWorld(save, world, new[] { (1, 1) }, journal: "DELETE");

        foreach (bool warm in new[] { false, true })
        {
            string label = warm ? "incomplete coverage in a warm cache" : "incomplete coverage in a cold cache";
            string cache = Path.Combine(dir, warm ? "warm" : "cold");
            var session = Session.Open(cache, save, world.ChunksY);
            long section = LodWorldGenSections.KeyForChunk(1, 1);
            if (warm)
            {
                session.Pipeline.ApplyDirectImportGroup(section,
                    new[] { Capture(1, 1, Grass, 57, EnumCaptureSource.DirectSavegameImport) },
                    Array.Empty<LodColumnClaim>());
                Persist(session.Pipeline);
            }
            session.Import.Admit(1, 1, null);
            session.RunUntil(() => session.Outcomes.Count > 0, c, label + ": answered");
            c.Eq(EnumDirectImportOutcome.Fallback, session.Outcomes.Single().Outcome, label + ": goes to the engine loader");
            c.Eq(0L, session.Import.Published, label + ": no partial capture is published");
            c.Eq(0, session.Committed.Count, label + ": no claim is confirmed");
            string path = session.Pipeline.DbPath!;
            session.Close();
            using var store = new LodStore(new CaptureLogger(), versionSections: true);
            store.Open(path);
            c.Eq(0, store.LoadColumnFingerprints().Count, label + ": reopening finds no column claim");
            LodSection? row = store.LoadSection(0, 0, 0, TestApi.World());
            c.Eq(warm ? 57 : -1, TopAt(row, 63, 63), label + ": the skipped sample keeps its original terrain");
            c.Eq(warm ? 57 : -1, TopAt(row, 32, 32), label + ": a captured sample was not partially applied either");
        }
    }

    static void ScratchCacheIsolation(Check c, string dir)
    {
        var logger = new CaptureLogger();
        (string silSubdir, string silSuffix, bool silScratch) = LodServerCaptureSystem.ServerCacheLocation("silhouette-server");
        c.True(silScratch && silSubdir == LodServerCaptureSystem.ScratchCacheSubdir && silSuffix == "-silhouette-server",
            "scratch: a suffix matching the silhouette store still routes to the isolated scratch directory");

        // Place a sentinel at the real production silhouette store path and prove the scratch
        // trial never opens or alters it.
        ICoreAPI api = TestApi.Create(dir);
        string prodDir = api.GetOrCreateDataPath(LodServerCaptureSystem.CacheSubdir);
        string prodSilhouettePath = Path.Combine(prodDir, "direct-import-check-silhouette-server.db");
        byte[] sentinel = { 0x53, 0x49, 0x4C, 0x21 };
        File.WriteAllBytes(prodSilhouettePath, sentinel);

        LodPipeline silPipeline = OpenPipeline(api, silSuffix, silSubdir);
        long key = LodWorldGenSections.KeyForChunk(0, 0);
        silPipeline.ApplyDirectImportGroup(key, new[] { Capture(0, 0, Rock, 40, EnumCaptureSource.DirectSavegameImport) },
            Array.Empty<LodColumnClaim>());
        Persist(silPipeline);
        c.True(!string.Equals(Path.GetFullPath(silPipeline.DbPath!), Path.GetFullPath(prodSilhouettePath),
                StringComparison.OrdinalIgnoreCase),
            "scratch: the scratch DB path is distinct from the production silhouette DB path");
        c.True(File.ReadAllBytes(prodSilhouettePath).SequenceEqual(sentinel),
            "scratch: the production silhouette DB file is completely untouched");
        c.True(silPipeline.StorageThread!.SectionsWritten > 0 && !silPipeline.World.SaveDirty.Contains(key),
            "scratch: a real cached row is available at the scratch path");

        var capture = new LodServerCaptureSystem();
        typeof(LodServerCaptureSystem).GetField("pipeline", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(capture, silPipeline);
        typeof(LodServerCaptureSystem).GetProperty(nameof(LodServerCaptureSystem.IsScratchCache))!
            .SetValue(capture, true);
        var assist = new LodAssistServerSystem();
        c.True(assist.EnsureBlobReader(capture) == null, "scratch: network assist refuses to open the scratch rows");
        assist.Dispose();

        string clientPath = Path.Combine(prodDir, "direct-import-check.db");
        using LodLocalOfferSource? missing = LodLocalOfferSource.TryOpen(clientPath, logger);
        c.True(missing == null, "scratch: integrated delivery ignores the scratch directory");

        (string stdSubdir, string stdSuffix, bool stdScratch) = LodServerCaptureSystem.ServerCacheLocation(null);
        c.True(!stdScratch && stdSubdir == LodServerCaptureSystem.CacheSubdir && stdSuffix == "-server",
            "scratch: null override uses the production directory and default suffix");
        LodPipeline standard = OpenPipeline(api, stdSuffix, stdSubdir);
        using LodLocalOfferSource? local = LodLocalOfferSource.TryOpen(clientPath, logger);
        c.True(local != null, "scratch: integrated delivery still opens the default production sibling");
        standard.Dispose();
        silPipeline.Dispose();
    }

    static void InterruptReadTransactions(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "world.vcdbs");
        var world = SavegameDecoderChecks.SmallWorld();
        SavegameDecoderChecks.WriteWorld(save, world, new[] { (0, 0) }, journal: "DELETE");
        using SqliteConnection writer = SavegameDecoderChecks.OpenWritable(save);
        writer.DefaultTimeout = 1;

        using (var cold = new LodSavegameImportReader(new CaptureLogger(), save, busyTimeoutSeconds: 8))
        using (var probing = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        {
            SavegameDecoderChecks.Execute(writer, "BEGIN EXCLUSIVE;");
            cold.OpenProbeForTest = () => { probing.Set(); release.Wait(3_000); };
            Task<bool> open = Task.Run(cold.Open);
            try
            {
                c.True(probing.Wait(3_000), "interrupt: the cold-open probe reaches SQLite while the writer owns the file");
                cold.Interrupt();
                release.Set();
                c.True(open.Wait(2_000) && !open.Result, "interrupt: cold open stops before the busy timeout with the writer still locked");
                c.Eq(EnumSavegameReadState.Closed, cold.State, "interrupt: stopping during open does not disable the reader");
            }
            finally
            {
                release.Set();
                SavegameDecoderChecks.Execute(writer, "ROLLBACK;");
            }
        }

        using var reader = new LodSavegameImportReader(new CaptureLogger(), save, busyTimeoutSeconds: 8);
        c.True(reader.Open(), "interrupt: reader opened before the rollback test");
        using var selected = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        reader.InsideTransactionForTest = () => { selected.Set(); finish.Wait(5_000); };
        Task<EnumImportReadOutcome> reading = Task.Run(() => reader.ReadColumn(0, 0, world.ChunksY, out _));
        try
        {
            c.True(selected.Wait(3_000), "interrupt: the first SELECT has established a read transaction");
            SavegameDecoderChecks.Execute(writer, "BEGIN IMMEDIATE;");
            SavegameDecoderChecks.Execute(writer, "UPDATE mapchunk SET data = X'01';");
            using var commit = writer.CreateCommand();
            commit.CommandText = "COMMIT;";
            commit.CommandTimeout = -1;
            bool blocked = false;
            try { commit.ExecuteNonQuery(); }
            catch (SqliteException e) when (LodSavegameImportReader.IsTransient(e)) { blocked = true; }
            c.True(blocked, "interrupt: the reader really holds a lock that blocks the writer's commit");
            reader.Interrupt();
            finish.Set();
            c.True(reading.Wait(2_000) && reading.Result == EnumImportReadOutcome.Unavailable,
                "interrupt: the cancelled read returns promptly");
            bool saved = true;
            try { commit.ExecuteNonQuery(); }
            catch (SqliteException e) when (LodSavegameImportReader.IsTransient(e)) { saved = false; }
            c.True(saved, "interrupt: the writer commits immediately while the stopped reader is still alive");
        }
        finally
        {
            finish.Set();
        }
    }

    // ---- Rigs ----

    /// <summary>A coordinator over a fake engine and a real pipeline, with the worker driven by hand.</summary>
    sealed class Rig : IDisposable
    {
        public readonly LodPipeline Pipeline = NewPipeline(TestApi.Create(null));
        public readonly LodLiveColumnOwnership Ownership = new();
        public readonly FakeHost Host;
        public readonly LodDirectImportWorker Worker;
        public readonly LodDirectImport Import;
        public long Now = 100_000;

        public Rig(EnumDirectImportMode mode = EnumDirectImportMode.Enabled)
        {
            Ownership.Reset(1);
            Host = new FakeHost(Pipeline);
            var reader = new LodSavegameImportReader(new CaptureLogger(), Path.Combine(Path.GetTempPath(), "no-such-world.vcdbs"));
            Worker = new LodDirectImportWorker(reader, Tables(8), Ownership, mode == EnumDirectImportMode.Shadow, startThread: false);
            Import = new LodDirectImport(mode, Host, Worker, Ownership, new CaptureLogger(), 8, 256, 128L << 20, () => Now);
        }

        public List<LodDirectImportTicket> TakeTickets()
        {
            var list = new List<LodDirectImportTicket>();
            while (Worker.TryTakeTicketForChecks(out LodDirectImportTicket t)) list.Add(t);
            return list;
        }

        /// <summary>Answer a ticket as the worker would; returns the capture for an Ok answer.</summary>
        public CaptureResult? Complete(LodDirectImportTicket ticket, EnumDirectImportRead kind = EnumDirectImportRead.Ok)
        {
            var result = new LodDirectImportResult { Ticket = ticket, Kind = kind, ReadMs = 1 };
            if (kind == EnumDirectImportRead.Ok)
            {
                result.Capture = Capture(ticket.Cx, ticket.Cz, Rock, 64, EnumCaptureSource.DirectSavegameImport);
                result.Fingerprint = Fingerprint(ticket.Cx, ticket.Cz);
                result.FingerprintValid = true;
            }
            Worker.PublishForChecks(result);
            return result.Capture;
        }

        public List<LodDirectImportOutcome> Outcomes()
        {
            var list = new List<LodDirectImportOutcome>();
            while (Import.TryTakeOutcome(out LodDirectImportOutcome o)) list.Add(o);
            return list;
        }

        public void Dispose()
        {
            Import.Dispose();
            Pipeline.Dispose();
        }
    }

    sealed class FakeHost : ILodDirectImportHost
    {
        readonly LodPipeline pipeline;
        public FakeHost(LodPipeline pipeline) => this.pipeline = pipeline;
        public long Epoch = 1;
        public readonly HashSet<(int, int)> Resident = new(), Queued = new(), WorldGen = new();
        public readonly HashSet<long> Reloading = new();
        public readonly List<List<CaptureResult>> Groups = new();
        public int LiveWaiting, Dirty, Checkpoints;
        public long PendingSave, Backlog;
        public long WorldEpoch => Epoch;
        public bool IsColumnResident(int cx, int cz) => Resident.Contains((cx, cz));
        public bool IsColumnQueued(int cx, int cz) => Queued.Contains((cx, cz));
        public bool IsClaimedByWorldGen(int cx, int cz) => WorldGen.Contains((cx, cz));
        public bool EnsureSectionResident(long key) => !Reloading.Contains(key);
        public void ApplyGroup(long key, IReadOnlyList<CaptureResult> results, IReadOnlyList<LodColumnClaim> claims)
        {
            Groups.Add(results.ToList());
            pipeline.ApplyDirectImportGroup(key, results, claims);
        }
        public int LiveResultsWaiting => LiveWaiting;
        public bool Persisting => true;
        public long PendingSaveSnapshotBytes => PendingSave;
        public long ResidentSectionBytes => 0;
        public int DirtySections => Dirty;
        public long StorageBacklog => Backlog;
        public int StagedClaims => pipeline.StagedClaimCount;
        public void RequestCheckpoint() => Checkpoints++;
    }

    /// <summary>The production host's section rule over a test pipeline.</summary>
    sealed class PipelineHost
    {
        readonly LodPipeline pipeline;
        public PipelineHost(LodPipeline pipeline) => this.pipeline = pipeline;
        public bool EnsureSectionResident(long key) =>
            new LodPipelineDirectImportHost(pipeline, (_, _) => false, (_, _) => false).EnsureSectionResident(key);
    }

    /// <summary>A real reader, worker, coordinator and persistent pipeline over one savegame file.</summary>
    sealed class Session
    {
        public required LodPipeline Pipeline;
        public required LodDirectImport Import;
        public required LodDirectImportWorker Worker;
        public required string CacheDir;
        public readonly List<LodColumnClaim> Committed = new();
        public readonly List<LodDirectImportOutcome> Outcomes = new();

        public static Session Open(string cacheDir, string save, int chunksY,
            EnumDirectImportMode mode = EnumDirectImportMode.Enabled, int busyTimeoutSeconds = 2,
            int maxChunkRowBytes = LodSavegameImportReader.DefaultMaxChunkRowBytes)
        {
            Directory.CreateDirectory(cacheDir);
            LodPipeline pipeline = OpenPipeline(TestApi.Create(cacheDir));
            var reader = new LodSavegameImportReader(new CaptureLogger(), save, busyTimeoutSeconds: busyTimeoutSeconds)
            {
                MaxChunkRowBytes = maxChunkRowBytes,
            };
            var worker = new LodDirectImportWorker(reader, Tables(chunksY), pipeline.LiveOwnership,
                mode == EnumDirectImportMode.Shadow);
            var host = new LodPipelineDirectImportHost(pipeline, (_, _) => false, (_, _) => false);
            var import = new LodDirectImport(mode, host, worker, pipeline.LiveOwnership, new CaptureLogger(), chunksY, 256, 128L << 20);
            var session = new Session { Pipeline = pipeline, Import = import, Worker = worker, CacheDir = cacheDir };
            pipeline.AfterCaptureApply = import.ApplyReady;
            pipeline.DirectClaimsCommitted = claims => { session.Committed.AddRange(claims); import.OnClaimsCommitted(claims); };
            pipeline.DirectClaimInvalidated = import.OnClaimInvalidated;
            return session;
        }

        public void RunUntil(Func<bool> done, Check c, string what)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 20_000 && !done())
            {
                Import.Tick();
                Pipeline.Tick();
                Import.NoteDraining();
                Pipeline.StorageThread?.CommitPendingSaves();
                while (Import.TryTakeOutcome(out LodDirectImportOutcome o)) Outcomes.Add(o);
                Thread.Sleep(10);
            }
            c.True(done(), what);
        }

        public void Close()
        {
            Import.Dispose();
            Pipeline.AfterCaptureApply = null;
            Pipeline.Close();
            Pipeline.Dispose();
        }

        public static Dictionary<long, ulong> Claims(string cacheDir)
        {
            string path = Path.Combine(cacheDir, "ModData", "test", "direct-import-check-server.db");
            using var store = new LodStore(new CaptureLogger(), versionSections: true);
            store.Open(path);
            return store.LoadColumnFingerprints();
        }
    }

    // ---- Helpers ----

    static void Admit(Check c, Rig rig, int cx, int cz)
    {
        EnumDirectAdmit admit = rig.Import.Check(cx, cz);
        if (admit != EnumDirectAdmit.Admit) c.Eq(EnumDirectAdmit.Admit, admit, $"rig: {cx},{cz} is admissible");
        rig.Import.Admit(cx, cz, Fingerprint(cx, cz));
    }

    static ulong Fingerprint(int cx, int cz) => 0x9E3779B97F4A7C15UL ^ (ulong)LodColumnMap.Key(cx, cz);

    static int TopAt(LodSection? section, int x, int z)
    {
        if (section == null) return -1;
        Span<ulong> runs = section.ColumnRuns(LodSection.ColumnIndex(x, z));
        return runs.IsEmpty ? -1 : LodSection.RunYTop(runs[0]);
    }

    static LodSaveSnapshot WithClaims(LodSaveSnapshot snapshot, params LodColumnClaim[] claims)
    {
        snapshot.ColumnClaims = claims;
        return snapshot;
    }

    static LodColumnClaim[] Claims(IEnumerable<CaptureResult> results) =>
        results.Select((r, i) => new LodColumnClaim(r.Cx, r.Cz, (ulong)(i + 1), i + 1)).ToArray();

    /// <summary>The four chunk columns of the level-0 section holding chunk (cx, cz), cx and cz even.</summary>
    static IEnumerable<(int Cx, int Cz)> Quadrants(int cx, int cz)
    {
        yield return (cx, cz);
        yield return (cx + 1, cz);
        yield return (cx, cz + 1);
        yield return (cx + 1, cz + 1);
    }

    /// <summary>A chunk column's capture as the worker hands it over: raw block ids in a pooled batch.</summary>
    static CaptureResult Capture(int cx, int cz, int blockId, int top, EnumCaptureSource source,
        bool observed = false, ushort light = 0)
    {
        ulong[]?[] batch = LodMeshArrays.RentColumnBatch();
        ushort[]? blockLight = light != 0 ? new ushort[LodSection.GridSize * LodSection.GridSize] : null;
        const int width = 32;
        int ox = (cx & 1) * width, oz = (cz & 1) * width;
        for (int z = 0; z < width; z++)
        for (int x = 0; x < width; x++)
        {
            int col = LodSection.ColumnIndex(ox + x, oz + z);
            batch[col] = new[] { LodSection.PackRun(blockId, top, 1) };
            if (blockLight != null) blockLight[col] = light;
        }
        return new CaptureResult
        {
            SectionKey = LodWorld.SectionKey(0, cx >> 1, cz >> 1),
            Cx = cx,
            Cz = cz,
            Source = source,
            SnowStateObserved = observed,
            RunsByColumn = batch,
            EstimatedBytes = width * width * sizeof(ulong),
            BlockLight = blockLight,
            ReadyAtMilliseconds = Environment.TickCount64,
        };
    }

    static LodDirectImportCaptureTables Tables(int chunksY) => new(
        new bool[Blocks], new byte[Blocks], new string?[Blocks], SavegameDecoderChecks.Context(chunksY));

    static LodPipeline NewPipeline(ICoreAPI api) => new(api, new CaptureLogger(), (_, _, _, _) => (0, 0))
    {
        TrackLiveOwnership = true,
    };

    static LodPipeline OpenPipeline(ICoreAPI api, string suffix = "-server", string subdir = "ModData/test")
    {
        LodPipeline pipeline = NewPipeline(api);
        pipeline.VersionSections = true;
        pipeline.Open(subdir, suffix);
        if (!pipeline.Persisting) throw new InvalidOperationException("the test cache did not open");
        return pipeline;
    }

    /// <summary>Tick until every dirty section is durable.</summary>
    static void Persist(LodPipeline pipeline) =>
        Pump(pipeline, () => pipeline.World.SaveDirty.Count == 0 && pipeline.StorageBacklog == 0
            && pipeline.World.MipDirty.Count == 0);

    static void Pump(LodPipeline pipeline, Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 10_000 && !done())
        {
            pipeline.RequestPersistenceCheckpoint();
            pipeline.Tick();
            pipeline.StorageThread?.CommitPendingSaves();
            Thread.Sleep(5);
        }
    }

    /// <summary>
    /// A game API with just enough world for a persistent pipeline: a data folder, a savegame id
    /// and a small block registry whose codes round-trip through the store.
    /// </summary>
    public class TestApi : DispatchProxy
    {
        string? dataRoot;
        static readonly List<Block> Registry = MakeRegistry();

        static List<Block> MakeRegistry()
        {
            var list = new List<Block>();
            for (int i = 0; i < Blocks; i++)
                list.Add(new Block { BlockId = i, Code = new AssetLocation("game", i == 0 ? "air" : "testblock-" + i) });
            return list;
        }

        public static ICoreAPI Create(string? dataRoot) => (ICoreAPI)Make(typeof(ICoreAPI), dataRoot);

        public static ICoreServerAPI CreateServer() => (ICoreServerAPI)Make(typeof(ICoreServerAPI), null);

        public static IWorldAccessor World() => (IWorldAccessor)Make(typeof(IWorldAccessor), null);

        static object Make(Type type, string? dataRoot)
        {
            MethodInfo create = typeof(DispatchProxy).GetMethods()
                .First(m => m.Name == nameof(DispatchProxy.Create) && m.IsGenericMethodDefinition)
                .MakeGenericMethod(type, typeof(TestApi));
            object proxy = create.Invoke(null, null)!;
            ((TestApi)proxy).dataRoot = dataRoot;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Type? result = method?.ReturnType;
            switch (method?.Name)
            {
                case "GetOrCreateDataPath":
                    string path = Path.Combine(dataRoot ?? Path.GetTempPath(), (string)args![0]!);
                    Directory.CreateDirectory(path);
                    return path;
                case "get_SavegameIdentifier": return "direct-import-check";
                case "get_Blocks": return Registry;
                case "GetBlock" when args?.Length == 1 && args[0] is int id:
                    return id >= 0 && id < Registry.Count ? Registry[id] : null;
                case "GetBlock" when args?.Length == 1 && args[0] is AssetLocation code:
                    return Registry.FirstOrDefault(b => b.Code.Equals(code));
                case "get_Side": return EnumAppSide.Server;
            }
            if (result == null || result == typeof(void)) return null;
            if (result.IsInterface) return Make(result, dataRoot);
            return result.IsValueType ? Activator.CreateInstance(result) : null;
        }
    }
}
