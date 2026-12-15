using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Vintagestory.Server;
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
            ApplyReadyBudget(c);
            StoreClaimsAtomic(c, Path.Combine(dir, "store"));
            PipelineClaims(c, Path.Combine(dir, "pipeline"));
            FrozenTerrainArrays(c);
            InFlightTerrainSnapshot(c, Path.Combine(dir, "in-flight-terrain"));
            InFlightClaimInvalidation(c, Path.Combine(dir, "in-flight"));
            MultiSnapshotCheckpoint(c, Path.Combine(dir, "multi-snapshot"));
            ServerResidency(c, Path.Combine(dir, "residency"));
            WarmCacheReloadBudget(c, Path.Combine(dir, "warm-cache"));
            ClientConvergence(c);
            SweepAccounting(c);
            EndToEndRestart(c, Path.Combine(dir, "e2e"));
            FrontierRecovery(c, Path.Combine(dir, "frontier"));
            FrontierWorkerSafety(c, Path.Combine(dir, "frontier-safety"));
            FrontierFailureOutcomes(c);
            FrontierAuditRecapture(c, Path.Combine(dir, "frontier-audit"));
            FrontierAuditQueueBounds(c);
            LiveColumnDoesNotHeadOfLineBlockDirectImport(c);
            FrontierPoolMeasurement(c, Path.Combine(dir, "frontier-pool"));
            ZeroRainHeightRecoversHiddenTerrain(c, Path.Combine(dir, "partial"));
            ScratchCacheIsolation(c, Path.Combine(dir, "scratch"));
            InterruptReadTransactions(c, Path.Combine(dir, "interrupt"));
            ShutdownWhileBusy(c, Path.Combine(dir, "busy"));
            PausedPumpEligibility(c);
            PausedDirectImportStep(c, Path.Combine(dir, "paused"));
            PausedWorldGenLeaseDeferredUntilResume(c, Path.Combine(dir, "paused-lease"));
            UnfinishedPassIsTerminal(c);
            IndexedPassAdmission(c, Path.Combine(dir, "indexed-pass"));
            PausedIndexHandoff(c, Path.Combine(dir, "paused-index"));
            PausedRateBoostClampsOnResume(c);
            CompleteCoverageRule(c);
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
        c.Eq("enabled", new LodServerConfig().DirectSavegameImport, "switch: enabled by default");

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
        for (int chunksY = 4; chunksY <= 16; chunksY++)
        {
            int tickets = LodDirectImportBudget.MaxInFlight(chunksY);
            c.True(tickets is >= 2 and <= 16, $"budget: {chunksY} chunks stays within the ticket bounds");
            c.True(tickets * LodDirectImportBudget.ColumnBytes(chunksY) <= LodDirectImportBudget.BudgetBytes(chunksY),
                $"budget: {chunksY} chunks stays within the byte bounds");
        }
        c.Eq(12, LodDirectImportBudget.MaxInFlight(12), "budget: a 384-block world admits twelve tickets in flight");
        c.True(LodDirectImportBudget.MaxInFlight(64) <= LodDirectImportBudget.MaxInFlight(8), "budget: fewer for a tall world");
        long budget = LodDirectImportBudget.BudgetBytes(8);
        c.True(LodDirectImportBudget.AdmissionAllowed(0, 0, 0, 128 << 20, 0, 0, budget), "budget: idle admits");
        c.False(LodDirectImportBudget.AdmissionAllowed(budget, 1, 0, 128 << 20, 0, 0, budget),
            "budget: import bytes plus frozen snapshots over the budget hold admission");
        c.False(LodDirectImportBudget.AdmissionAllowed(0, 0, 300L << 20, 128 << 20, 0, 0, budget),
            "budget: resident bytes eviction cannot reach hold admission");
        c.False(LodDirectImportBudget.AdmissionAllowed(0, 0, 0, 128 << 20, LodDirectImportBudget.MaxDirtySections, 0, budget),
            "budget: a backed-up dirty set holds admission");
        c.True(LodDirectImportBudget.AdmissionAllowed(0, 0, 0, 128 << 20, 0, LodPipeline.MaxStorageBacklog - 1, budget),
            "budget: a normal checkpoint below MaxStorageBacklog still admits");
        c.False(LodDirectImportBudget.AdmissionAllowed(0, 0, 0, 128 << 20, 0, LodPipeline.MaxStorageBacklog, budget),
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

    static void ApplyReadyBudget(Check c)
    {
        using var rig = new Rig(chunksY: 12);
        LodPipelineTickBudgets preset = LodPipelineTickBudgets.ServerLiveSingleplayer;
        long now = 0;
        long deadline = (long)(preset.DirectApplyMaxMs * 1_000);
        LodDrainBudget ApplyBudget() => new(preset.DirectApplyMaxBytes, now, deadline, () => now);

        // Four partial groups of 768 KiB each. Two fit under 2 MiB, and each exceeds 512 KiB.
        for (int group = 0; group < 4; group++)
        foreach ((int cx, int cz) in Quadrants(2 * group, 0).Take(3))
            Admit(c, rig, cx, cz);
        rig.Import.Tick();
        foreach (LodDirectImportTicket ticket in rig.TakeTickets())
            rig.Complete(ticket)!.EstimatedBytes = 256 * 1024;
        rig.Import.Tick();
        c.Eq(3L << 20, rig.Import.HeldBytes, "apply budget: all four tall-world groups are ready");

        rig.Host.LiveWaiting = 1;
        rig.Import.ApplyReady(preset.DirectApplyMaxBytes, preset.DirectApplyMaxMs);
        c.Eq(0, rig.Host.Groups.Count, "apply budget: a pending live result preempts even the larger server drain");
        rig.Host.LiveWaiting = 0;

        for (int group = 0; group < 4; group++)
            rig.Host.Reloading.Add(LodWorld.SectionKey(0, group, 0));
        var checkedSections = new List<long>();
        rig.Host.OnEnsureResident = key =>
        {
            checkedSections.Add(key);
            now = deadline;
        };
        rig.Import.ApplyReady(ApplyBudget());
        c.Eq(1, checkedSections.Count, "apply budget: a blocked reload can consume the whole time budget");
        c.Eq(0, rig.Host.Groups.Count, "apply budget: the blocked group was checked without being published");

        rig.Host.Reloading.Clear();
        rig.Host.OnEnsureResident = null;
        rig.Import.ApplyReady(ApplyBudget());
        c.Eq(2, rig.Host.Groups.Count, "apply budget: two groups fit within 2 MiB in one tick");
        c.Eq(1536L * 1024, rig.Import.HeldBytes, "apply budget: later groups retain their bytes until the next tick");
        rig.Import.ApplyReady(ApplyBudget());
        c.Eq(4, rig.Host.Groups.Count, "apply budget: all four groups publish over two ticks");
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

    static void FrozenTerrainArrays(Check c)
    {
        var section = new LodSection();
        int rock = section.FindOrAddPaletteEntry(Rock, 0x808080, 0);
        int thin = section.FindOrAddPaletteEntry(Grass, 0x408040, LodPaletteEntry.FlagThin);
        ulong original = LodSection.PackRun(rock, 20, 0);
        ulong flagged = LodSection.PackRun(thin, 30, 25);
        ulong edit = LodSection.PackRun(rock, 24, 0);
        section.SetColumn(0, [original]);
        section.SetColumn(5, [original]);

        var world = TestApi.World();
        MipJob mip = LodMip.CreateJob(0, 0, 1, section, 0, 0);
        ulong[] mipRuns = (ulong[])section.Runs.Clone();
        int[] mipStarts = (int[])section.ColumnStart.Clone();

        CheckEdit("equal-length SetColumn", false,
            () => c.True(section.SetColumn(0, [edit]), "the equal-length edit changes terrain"));
        CheckEdit("growing SetColumn", true,
            () => c.True(section.SetColumn(0, [flagged, edit]), "the column grows by a run"));
        CheckEdit("shrinking SetColumn", true,
            () => c.True(section.SetColumn(0, [edit]), "the column shrinks by a run"));

        var replacement = new ulong[]?[Fixtures.Total];
        replacement[5] = [flagged, original];
        CheckEdit("ReplaceColumns", true, () =>
        {
            section.ReplaceColumns(replacement, out bool changed);
            c.True(changed, "the batch replacement adds a flagged run");
        });
        CheckEdit("RemoveRunsWithFlag", true, () => section.RemoveRunsWithFlag(LodPaletteEntry.FlagThin));
        c.True(section.ColumnRuns(5).SequenceEqual(new[] { original }), "the flagged run is removed from live terrain");

        void CheckEdit(string name, bool offsetsChange, Action mutate)
        {
            LodSaveSnapshot snapshot = LodSaveSnapshot.Of(0, 0, 0, 1, section, world, applyToParent: false);
            c.True(ReferenceEquals(snapshot.Runs, section.Runs), $"{name}: snapshot shares runs at capture");
            c.True(ReferenceEquals(snapshot.ColumnStart, section.ColumnStart), $"{name}: snapshot shares offsets at capture");
            c.False(ReferenceEquals(snapshot.Captured, section.Captured), $"{name}: snapshot owns its capture mask");
            c.False(ReferenceEquals(snapshot.SnowStateObservedBits, section.SnowStateObservedBits), $"{name}: snapshot owns its snow observation mask");
            c.False(ReferenceEquals(snapshot.SnowCoveredBits, section.SnowCoveredBits), $"{name}: snapshot owns its snow coverage mask");
            ulong[] runs = (ulong[])section.Runs.Clone();
            int[] starts = (int[])section.ColumnStart.Clone();

            mutate();

            c.False(ReferenceEquals(snapshot.Runs, section.Runs), $"{name}: the live runs are replaced");
            c.Eq(!offsetsChange, ReferenceEquals(snapshot.ColumnStart, section.ColumnStart), $"{name}: live offset array identity");
            c.Eq(offsetsChange, !starts.AsSpan().SequenceEqual(section.ColumnStart), $"{name}: live offset values");
            c.SeqEq(runs, snapshot.Runs, $"{name}: snapshot keeps the exact old runs");
            c.SeqEq(starts, snapshot.ColumnStart, $"{name}: snapshot keeps the exact old offsets");
            c.SeqEq(mipRuns, mip.Runs, $"{name}: mip keeps the exact original runs");
            c.SeqEq(mipStarts, mip.ColumnStart, $"{name}: mip keeps the exact original offsets");
        }
    }

    static void InFlightTerrainSnapshot(Check c, string dir)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        LodPipeline pipeline = OpenPipeline(TestApi.Create(dir));
        try
        {
            const int cx = 2, cz = 2;
            long key = LodWorldGenSections.KeyForChunk(cx, cz);
            pipeline.ApplyDirectImportGroup(key,
                [Capture(cx, cz, Rock, 40, EnumCaptureSource.DirectSavegameImport)], Array.Empty<LodColumnClaim>());
            LodSection section = pipeline.World.Sections[key];
            pipeline.World.MipDirty.Clear();
            long originalRevision = pipeline.World.PersistenceRevision(key);
            ulong[] originalRuns = (ulong[])section.Runs.Clone();
            int[] originalStarts = (int[])section.ColumnStart.Clone();
            bool[] originalCaptured = (bool[])section.Captured.Clone();

            LodStorageThread writer = pipeline.StorageThread!;
            writer.BeforeSaveBatchForChecks = batch =>
            {
                if (!batch.Any(snapshot => snapshot.Key == key && snapshot.Revision == originalRevision)) return;
                entered.Set();
                if (!release.Wait(5_000)) throw new TimeoutException("the test did not release the frozen terrain snapshot");
            };

            try
            {
                pipeline.RequestPersistenceCheckpoint();
                pipeline.Tick(scheduleLiveCaptures: false);
                bool held = entered.Wait(5_000);
                c.True(held, "the storage thread holds the original revision before encoding");
                if (!held) return;

                int paletteId = LodSection.RunPaletteId(section.ColumnRuns(0)[0]);
                ulong edit = LodSection.PackRun(paletteId, 55, 0);
                c.True(section.SetColumn(0, [edit]), "the owner edits a column without changing its run count");
                var replacement = new ulong[]?[Fixtures.Total];
                replacement[1] = [LodSection.PackRun(paletteId, 65, 60), edit];
                section.ReplaceColumns(replacement, out bool changed);
                c.True(changed, "the owner replaces another column and shifts the offsets");
                pipeline.World.MarkChanged(key);
                pipeline.World.MipDirty.Clear();
            }
            finally
            {
                release.Set();
            }

            c.True(writer.Drain(5_000), "the held checkpoint finishes");
            pipeline.Tick(scheduleLiveCaptures: false);
            c.Eq(0L, pipeline.World.QueuedSaveRevision(key), "the old checkpoint acknowledgement is processed");
            c.True(pipeline.World.PersistenceRevision(key) > originalRevision && pipeline.World.SaveDirty.Contains(key),
                "acknowledging the old write leaves the newer terrain dirty for the next checkpoint");

            LodSection? row = pipeline.World.LoadFromStore!(key);
            c.True(row != null, "the held checkpoint commits a decodable row");
            if (row != null)
            {
                c.SeqEq(originalRuns, row.Runs, "the row contains the exact pre-edit runs");
                c.SeqEq(originalStarts, row.ColumnStart, "the row contains the exact pre-edit offsets");
                c.SeqEq(originalCaptured, row.Captured, "the row contains the exact pre-edit capture mask");
            }

            Persist(pipeline);
            c.False(pipeline.World.SaveDirty.Contains(key), "the next checkpoint persists the newer revision");
            LodSection? updated = pipeline.World.LoadFromStore!(key);
            c.True(updated != null && section.Runs.AsSpan().SequenceEqual(updated.Runs)
                && section.ColumnStart.AsSpan().SequenceEqual(updated.ColumnStart),
                "the next checkpoint contains the edited terrain");
        }
        finally
        {
            pipeline.Dispose();
        }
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

    static void MultiSnapshotCheckpoint(Check c, string dir)
    {
        LodPipeline pipeline = OpenPipeline(TestApi.Create(dir));
        try
        {
            pipeline.DefaultBudgets = LodPipelineTickBudgets.ServerLiveSingleplayer;
            LodStorageThread writer = pipeline.StorageThread!;
            var committed = new List<LodColumnClaim>();
            pipeline.DirectClaimsCommitted = claims => committed.AddRange(claims);

            const int firstCx = 2, secondCx = 4;
            long first = LodWorldGenSections.KeyForChunk(firstCx, 0);
            long second = LodWorldGenSections.KeyForChunk(secondCx, 0);
            var denseRuns = Enumerable.Range(0, 46)
                .Select(i => LodSection.PackRun(i % 2 == 0 ? Rock : Dirt, 92 - 2 * i, 91 - 2 * i))
                .ToArray();
            foreach (int cx in new[] { firstCx, secondCx })
            {
                long key = LodWorldGenSections.KeyForChunk(cx, 0);
                CaptureResult capture = Capture(cx, 0, Rock, 40, EnumCaptureSource.DirectSavegameImport);
                for (int col = 0; col < capture.RunsByColumn.Length; col++)
                {
                    if (capture.RunsByColumn[col] != null) capture.RunsByColumn[col] = (ulong[])denseRuns.Clone();
                }
                pipeline.ApplyDirectImportGroup(key, new[] { capture }, new[] { new LodColumnClaim(cx, 0, 77, cx) });
                long bytes = pipeline.World.Sections[key].EstimatedContentBytes;
                c.True(bytes is > (384 * 1024) and < (404 * 1024), "checkpoint: fixture is approximately 394 KiB");
            }

            // Keep mip acknowledgements from adding competing revisions to this checkpoint.
            pipeline.World.MipDirty.Clear();
            pipeline.RequestPersistenceCheckpoint();
            pipeline.Tick(scheduleLiveCaptures: false);
            long frozenRevision = pipeline.World.QueuedSaveRevision(first);
            c.True(frozenRevision > 0 && pipeline.World.QueuedSaveRevision(second) > 0,
                "checkpoint: the live singleplayer preset freezes both large sections in one tick");

            MethodInfo apply = typeof(LodPipeline).GetMethod("ApplyOneCaptureResult", BindingFlags.NonPublic | BindingFlags.Instance)!;
            apply.Invoke(pipeline, new object[] { Capture(firstCx + 1, 0, Grass, 107, EnumCaptureSource.Live, observed: true) });
            pipeline.World.MipDirty.Clear();
            c.True(writer.Drain(5_000), "checkpoint: the initial frozen batch becomes durable");
            pipeline.Tick(scheduleLiveCaptures: false);
            c.Eq(2, committed.Count, "checkpoint: both original claims commit with their rows");
            c.True(pipeline.World.PersistenceRevision(first) > frozenRevision && pipeline.World.SaveDirty.Contains(first),
                "checkpoint: acknowledging the old snapshot leaves the live edit dirty");
            c.False(pipeline.World.SaveDirty.Contains(second), "checkpoint: the unedited section becomes clean");
            Persist(pipeline);
            c.False(pipeline.World.SaveDirty.Contains(first), "checkpoint: the next checkpoint saves the live edit");

            const int failedCx = 6;
            long failedKey = LodWorldGenSections.KeyForChunk(failedCx, 0);
            var failedClaim = new LodColumnClaim(failedCx, 0, 88, 3);
            pipeline.ApplyDirectImportGroup(failedKey,
                new[] { Capture(failedCx, 0, Rock, 40, EnumCaptureSource.DirectSavegameImport) }, new[] { failedClaim });
            pipeline.World.MipDirty.Clear();
            writer.BeforeSaveBatchForChecks = _ => throw new IOException("injected checkpoint failure");
            try
            {
                pipeline.RequestPersistenceCheckpoint();
                pipeline.Tick(scheduleLiveCaptures: false);
                c.True(writer.Drain(5_000), "checkpoint: the failed write returns an acknowledgement");
                pipeline.Tick(scheduleLiveCaptures: false);
                c.Eq(1, writer.SaveErrors, "checkpoint: the writer reported the injected error");
                c.Eq(2, committed.Count, "checkpoint: the failed writer confirms no extra claims");
                c.True(pipeline.World.SaveDirty.Contains(failedKey), "checkpoint: the failed section stays dirty for retry");
                c.False(pipeline.LoadColumnFingerprints().ContainsKey(LodColumnMap.Key(failedCx, 0)),
                    "checkpoint: the failed claim never reaches the database");
            }
            finally
            {
                writer.BeforeSaveBatchForChecks = null;
            }
        }
        finally
        {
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

    static void WarmCacheReloadBudget(Check c, string dir)
    {
        var cases = new[]
        {
            ("client", LodPipelineTickBudgets.ClientDefault, 2),
            ("live singleplayer", LodPipelineTickBudgets.ServerLiveSingleplayer, 2),
            ("paused", LodPipelineTickBudgets.ServerPaused, 2),
        };

        const int sectionCount = 2;
        // One detailed quadrant gives each cached section about 380 KiB of decoded content.
        ulong[] cachedRuns = Enumerable.Range(0, 45).Reverse()
            .Select(y => LodSection.PackRun(Rock, y * 2, y * 2)).ToArray();
        foreach (var (label, budgets, expected) in cases)
        {
            string context = $"warm-cache {label}";
            Session session = Session.Open(Path.Combine(dir, label), Path.Combine(dir, "unused.vcdbs"),
                chunksY: 8, clock: () => 100_000, startThread: false);
            try
            {
                LodPipeline pipeline = session.Pipeline;
                // Keep the production load-install limits. Freeze the separate publication
                // clock so time spent merging the first group cannot mask the load limit.
                pipeline.AfterCaptureApply = (maxBytes, maxMs) => session.Import.ApplyReady(
                    new LodDrainBudget(maxBytes, 0, (long)(maxMs * 1_000), () => 0));
                var keys = new long[sectionCount];
                for (int index = 0; index < keys.Length; index++)
                {
                    int cx = 20 + index * 4;
                    CaptureResult cached = Capture(cx, 20, Rock, 88, EnumCaptureSource.DirectSavegameImport);
                    for (int col = 0; col < cached.RunsByColumn.Length; col++)
                    {
                        if (cached.RunsByColumn[col] != null) cached.RunsByColumn[col] = cachedRuns.ToArray();
                    }
                    keys[index] = cached.SectionKey;
                    pipeline.ApplyDirectImportGroup(cached.SectionKey, new[] { cached }, Array.Empty<LodColumnClaim>());
                }
                Persist(pipeline);
                c.Eq(0, pipeline.LoadColumnFingerprints().Count, $"{context}: the existing cache has no fingerprints");
                pipeline.EvictCleanToBudget(0, 256);
                c.True(keys.All(key => !pipeline.World.Sections.ContainsKey(key)),
                    $"{context}: both durable sections were evicted");

                foreach (long key in keys)
                {
                    int cx = LodWorld.KeySx(key) * 2 + 1, cz = LodWorld.KeySz(key) * 2;
                    c.Eq(EnumDirectAdmit.Admit, session.Import.Check(cx, cz), $"{context}: missing quadrant admitted");
                    session.Import.Admit(cx, cz, expected: null);
                }
                session.Import.Tick();
                while (session.Worker.TryTakeTicketForChecks(out LodDirectImportTicket ticket))
                {
                    session.Worker.PublishForChecks(new LodDirectImportResult
                    {
                        Ticket = ticket,
                        Kind = EnumDirectImportRead.Ok,
                        Capture = Capture(ticket.Cx, ticket.Cz, Grass, 91, EnumCaptureSource.DirectSavegameImport),
                        Fingerprint = Fingerprint(ticket.Cx, ticket.Cz),
                        FingerprintValid = true,
                        PassFinished = true,
                    });
                }
                session.Import.Tick();

                // Ready groups request their missing sections. Wait for storage without ticking
                // the pipeline, so the measured tick starts with both reloads already queued.
                var storage = pipeline.StorageThread!;
                session.Import.ApplyReady(new LodDrainBudget(LodDrainBudget.DefaultMaxBytes, 0, 1, () => 0));
                c.Eq(0L, session.Import.GroupsPublished, $"{context}: groups wait for their disk reloads");
                c.True(SpinWait.SpinUntil(() => storage.PendingLoadResults == sectionCount, 5000),
                    $"{context}: both reload results are queued before the tick");
                c.True(storage.TryPeekLoadResult(out LodLoadResult first)
                    && first.EstimatedBytes is >= 350 * 1024 and <= 400 * 1024
                    && storage.PendingLoadResultBytes - first.EstimatedBytes is >= 350 * 1024 and <= 400 * 1024,
                    $"{context}: each decoded reload is 350–400 KiB");

                pipeline.Tick(scheduleLiveCaptures: false, budgets);

                c.Eq(expected, keys.Count(pipeline.World.Sections.ContainsKey),
                    $"{context}: sections installed in one tick");
                c.Eq((long)expected, session.Import.GroupsPublished, $"{context}: groups published in that same tick");
            }
            finally
            {
                session.Close();
            }
        }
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
        // One column with an unfinished pass and missing vertical terrain, one damaged.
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
            SavegameDecoderChecks.Insert(conn, "chunk", LodSavegameScan.Index(6, 0, 0), rows7[0]);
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
        c.Eq(EnumDirectImportOutcome.Unfinished, outcomes2.Single(o => o.Key == LodColumnMap.Key(6, 0)).Outcome,
            "restart: an unfinished generation pass is still terminal with a missing vertical chunk");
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

    static void FrontierRecovery(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "world.vcdbs");
        var world = FlatWorld();
        var square = Rectangle(9, 9).ToArray();
        var columns = square.Concat(new[] { (40, 0), (80, 0), (120, 0) }).ToArray();
        SavegameDecoderChecks.WriteWorld(save, world, columns, journal: "DELETE");
        using (var conn = SavegameDecoderChecks.OpenWritable(save))
        {
            WriteColumn(conn, FlatWorld(pass: EnumWorldGenPass.Vegetation), 80, 0);
            SavegameDecoderChecks.Execute(conn, $"DELETE FROM chunk WHERE position = {LodSavegameScan.Index(120, 1, 0)};");
        }

        long interior = LodColumnMap.Key(4, 4), finished = LodColumnMap.Key(40, 0);
        long unfinished = LodColumnMap.Key(80, 0), missing = LodColumnMap.Key(120, 0);
        var rim = square.Select(p => LodColumnMap.Key(p.Cx, p.Cz)).Where(k => k != interior).ToHashSet();
        Dictionary<long, ulong> prints = SavegamePrints(save);
        Dictionary<long, ulong> RimClaims() => rim.ToDictionary(k => k, k => prints[k]);

        using (var off = new FrontierSweepFixture(Path.Combine(dir, "off"), save, world.ChunksY, columns,
            allowFrontier: false, captured: RimClaims()))
        {
            off.RunUntil(c, () => off.Sweep.Done, "frontier off: startup finishes");
            c.True(off.Reads.SequenceEqual(new[] { interior }), "frontier off: the one interior column still imports");
            c.Eq(0L, off.Sweep.FrontierAdmitted, "frontier off: zero frontier admissions");
            c.Eq(0L, off.Sweep.FrontierCommitted, "frontier off: zero frontier commits");
            c.Eq(82, off.Sweep.SkippedEdge, "frontier off: finished edges still skip regardless of existing claims");
            c.Eq(0, off.EngineLoads.Count, "frontier off: no frontier load requests reach the engine");
        }

        string cache = Path.Combine(dir, "on");
        using (var on = new FrontierSweepFixture(cache, save, world.ChunksY, columns, captured: RimClaims()))
        {
            on.RunUntil(c, () => on.Sweep.ImportPending > 0, "frontier on: the startup tally is ready");
            c.Eq(3, on.Sweep.ImportPending, "frontier on: the plan counts one interior and two eligible frontier columns");
            on.RunUntil(c, () => on.Sweep.Done, "frontier on: import and absence verification finish");
            c.True(on.Reads.ToHashSet().SetEquals(new[] { interior, finished, missing }) && on.Reads.Count == 3,
                "frontier on: the worker reads each eligible unclaimed column once");
            c.False(on.Reads.Contains(unfinished), "frontier on: the known unfinished column has no ticket");
            c.Eq(2L, on.Sweep.FrontierAdmitted, "frontier on: both eligible unclaimed frontier columns admitted");
            c.Eq(1L, on.Sweep.FrontierCommitted, "frontier on: only the finished frontier column commits");
            c.Eq(0L, on.Sweep.FrontierUnfinishedPass, "frontier on: admission filters the unfinished pass before the worker");
            c.Eq(1L, on.Session.Import.Missing, "frontier on: exactly one lacks a vertical row");
            c.Eq(1L, on.Sweep.FrontierDeferred, "frontier on: the missing vertical row defers");
            c.Eq(0, on.Sweep.ImportPending, "frontier on: deferrals leave the ETA and drain");
            c.Eq(0, on.Sweep.ImportIncomplete, "frontier on: expected skips do not mark the sweep incomplete");
            c.Eq(80, on.Sweep.SkippedUnchanged, "frontier on: claimed rim skips without private reads");
            c.Eq(columns.Length - 1, on.Sweep.RefreshCandidates, "frontier on: finished map chunks stay snow candidates");
            NoFrontierFallback(c, on.Sweep, on.EngineLoads, "frontier on");

            var seen = SweepField<List<long>>(on.Sweep, "frontierSeen");
            c.True(seen.ToHashSet().SetEquals(rim.Concat(new[] { finished, missing })),
                "frontier on: admitted, deferred and already captured frontier keys feed the absence verifier");
            c.True(on.AbsenceProbes.Any(k => Math.Abs(LodColumnMap.KeyCx(k) - 40) <= 4),
                "frontier on: the verifier actually probes absent neighbours beside the imported column");
            c.True(on.AbsenceProbes.Count > 0 && on.Log.Contains($"Verified {on.AbsenceProbes.Count}/{on.AbsenceProbes.Count}"),
                "frontier on: every sampled absent neighbour remained absent");
        }

        Dictionary<long, ulong> committed = Session.Claims(cache);
        c.True(committed.Count == 2 && committed.GetValueOrDefault(finished) == prints[finished]
            && committed.GetValueOrDefault(interior) == prints[interior], "frontier on: only captured terrain carries durable Rule 2 claims");
        using (var store = new LodStore(new CaptureLogger(), versionSections: true))
        {
            store.Open(Path.Combine(cache, "ModData/test/direct-import-check-server.db"));
            c.Eq(41, TopAt(store.LoadSection(0, 20, 0, TestApi.World()), 0, 0),
                "frontier on: reopening also finds the captured terrain row");
        }

        using (var warm = new FrontierSweepFixture(cache, save, world.ChunksY, columns,
            captured: RimClaims().Concat(committed).ToDictionary(kv => kv.Key, kv => kv.Value)))
        {
            warm.RunUntil(c, () => warm.Sweep.Done, "frontier warm: startup finishes");
            c.Eq(82, warm.Sweep.SkippedUnchanged, "frontier warm: the newly claimed frontier and interior also skip");
            c.True(warm.Reads.SequenceEqual(new[] { missing }),
                "frontier warm: only the column with a missing vertical row is privately re-read");
            c.Eq(0L, warm.Sweep.FrontierCommitted, "frontier warm: no unchanged terrain is republished");
            NoFrontierFallback(c, warm.Sweep, warm.EngineLoads, "frontier warm");
        }

        string shadowCache = Path.Combine(dir, "shadow");
        var shadowClaims = RimClaims();
        shadowClaims.Add(interior, prints[interior]);
        using (var shadow = new FrontierSweepFixture(shadowCache, save, world.ChunksY, columns,
            mode: EnumDirectImportMode.Shadow, captured: shadowClaims))
        {
            shadow.RunUntil(c, () => shadow.Sweep.FrontierAdmitted > 0, "frontier shadow: the sweep starts measuring");
            c.Eq(0, shadow.Sweep.ImportPending, "frontier shadow: in-flight measurements are excluded from the ETA");
            shadow.RunUntil(c, () => shadow.Sweep.Done, "frontier shadow: measurements drain");
            c.Eq(1L, shadow.Sweep.FrontierShadowed, "frontier shadow: the finished read is measured");
            c.Eq(0L, shadow.Sweep.FrontierUnfinishedPass, "frontier shadow: the unfinished pass is filtered at admission");
            c.Eq(2L, shadow.Sweep.FrontierDeferred, "frontier shadow: both measured frontier columns end deferred");
            c.Eq(0, shadow.Session.Pipeline.World.Sections.Count, "frontier shadow: the cache is untouched");
            NoFrontierFallback(c, shadow.Sweep, shadow.EngineLoads, "frontier shadow");
        }
        c.Eq(0, Session.Claims(shadowCache).Count, "frontier shadow: no claims reached disk");
    }

    static void FrontierWorkerSafety(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "world.vcdbs");
        var world = FlatWorld();
        (int Cx, int Cz)[] columns = { (10, 0), (20, 0), (30, 0), (40, 0), (50, 0) };
        SavegameDecoderChecks.WriteWorld(save, world, columns, journal: "DELETE");
        const int rowCap = 16 * 1024;
        using (var conn = SavegameDecoderChecks.OpenWritable(save))
        {
            SavegameDecoderChecks.Insert(conn, "chunk", LodSavegameScan.Index(40, 1, 0), new byte[rowCap + 1]);
            world.Rain = (x, z) => (x & 31) == 31 && (z & 31) == 31 ? 0 : 40;
            WriteColumn(conn, world, 50, 0);
        }
        using var run = new FrontierSweepFixture(Path.Combine(dir, "cache"), save, world.ChunksY, columns,
            maxChunkRowBytes: rowCap);
        var ownership = run.Session.Pipeline.LiveOwnership;
        ownership.Touch(10, 0);
        run.BeforeRead = ticket => run.Session.Worker.Reader.InsideTransactionForTest = ticket.Cx == 20
            ? () => ownership.Touch(20, 0) : null;
        run.Session.Import.BeforeFinalPublishForChecks = key =>
        {
            if (key == LodWorldGenSections.KeyForChunk(30, 0)) ownership.Touch(30, 0);
        };
        run.RunUntil(c, () => run.Sweep.Done, "frontier safety: every live or unsuitable column terminates");
        c.False(run.Reads.Contains(LodColumnMap.Key(10, 0)), "frontier safety: a column already live at admission is skipped");
        c.Eq(1, run.Sweep.SkippedEdge, "frontier safety: a live admission refusal counts as an edge skip");
        c.Eq(2L, run.Session.Import.Vetoed, "frontier safety: the read-time and locked apply-time touches both veto");
        c.Eq(1L, run.Session.Worker.Reader.OversizedColumns, "frontier safety: the real reader rejects the oversized row");
        c.Eq(2L, run.Session.Worker.Decoder.ColumnsDecoded, "frontier safety: the last case decodes and, its rain height 0 hiding real terrain, captures full coverage");
        c.Eq(3L, run.Sweep.FrontierDeferred, "frontier safety: the three unsuitable tickets defer cleanly");
        c.Eq(1L, run.Session.Import.Published, "frontier safety: only the recovered rain-height-0 column reaches the cache");
        c.Eq(0, run.Sweep.ImportPending, "frontier safety: the live skips and deferrals leave the tally");
        NoFrontierFallback(c, run.Sweep, run.EngineLoads, "frontier safety");

        using var disabled = new FrontierSweepFixture(Path.Combine(dir, "disabled"), save, world.ChunksY, columns,
            directRate: 1);
        disabled.Session.Worker.Reader.OpenProbeForTest = () => throw new InvalidOperationException("reader unavailable in fixture");
        disabled.RunUntil(c, () => disabled.Sweep.ImportPending > 0, "reader disable: the original frontier estimate is ready");
        c.Eq(5, disabled.Sweep.ImportPending, "reader disable: the plan counts the entire unclaimed frontier");
        disabled.RunUntil(c, () => disabled.Sweep.Done, "reader disable: startup drains after the reader fails");
        c.True(disabled.Session.Import.Disabled && disabled.Sweep.FrontierAdmitted == 1 && disabled.Sweep.FrontierDeferred == 1,
            "reader disable: only the first frontier ticket reaches the unavailable reader");
        c.Eq(4, disabled.Sweep.SkippedEdge, "reader disable: the remaining frontier columns are skipped");
        c.Eq(0, disabled.Sweep.ImportPending, "reader disable: skipped frontier keys leave the ETA and drain");
        NoFrontierFallback(c, disabled.Sweep, disabled.EngineLoads, "reader disable");
    }

    static void FrontierFailureOutcomes(Check c)
    {
        using (var off = new Rig())
        {
            off.Import.Admit(10, 10, null, isFrontier: true);
            c.Eq(0, off.Import.Outstanding, "frontier disabled: the coordinator refuses even an explicit frontier ticket");
        }

        foreach (EnumDirectImportMode mode in new[] { EnumDirectImportMode.Enabled, EnumDirectImportMode.Shadow })
        {
            using var rig = new Rig(mode, allowFrontier: true);
            var kinds = new[] { EnumDirectImportRead.UnfinishedPass, EnumDirectImportRead.Fallback,
                EnumDirectImportRead.Missing, EnumDirectImportRead.Transient, EnumDirectImportRead.Corrupt,
                EnumDirectImportRead.Vetoed, EnumDirectImportRead.Stopped };
            for (int i = 0; i < kinds.Length; i++) rig.Import.Admit(i, 0, null, isFrontier: true);
            rig.Import.Admit(30, 0, null, isFrontier: true);
            rig.Ownership.Touch(30, 0);

            for (int attempt = 0; attempt < 8 && rig.Import.Outstanding > 0; attempt++)
            {
                rig.Now += 5_000;
                rig.Import.Tick();
                foreach (LodDirectImportTicket ticket in rig.TakeTickets()) rig.Complete(ticket, kinds[ticket.Cx]);
                rig.Import.Tick();
            }
            var outcomes = rig.Outcomes();
            c.Eq(kinds.Length + 1, outcomes.Count, $"{mode}: every frontier ticket ends, including live before dispatch");
            c.True(outcomes.All(o => o.IsFrontier && o.Outcome != EnumDirectImportOutcome.Fallback),
                $"{mode}: all read exits and retry exhaustion stay off the engine path");
            c.Eq(EnumDirectImportOutcome.Unfinished, outcomes.Single(o => o.Key == LodColumnMap.Key(0, 0)).Outcome,
                $"{mode}: an unfinished frontier read has its own terminal outcome");
            c.Eq(mode == EnumDirectImportMode.Enabled ? EnumDirectImportOutcome.Failed : EnumDirectImportOutcome.Deferred,
                outcomes.Single(o => o.Key == LodColumnMap.Key(4, 0)).Outcome, $"{mode}: the corrupt exit keeps its retry policy");
            c.Eq((long)LodDirectImport.MaxTransientAttempts, rig.Import.TransientRetries, $"{mode}: all transient retries were exercised");
            c.Eq((long)LodDirectImport.MaxCorruptAttempts, rig.Import.Corrupt, $"{mode}: all corrupt retries were exercised");
            c.Eq(1L, rig.Import.FrontierUnfinishedPass, $"{mode}: the unfinished-pass reason is counted separately from other exits");
        }

        using (var live = new Rig(allowFrontier: true))
        {
            live.Import.Admit(10, 0, null, isFrontier: true);
            live.Import.Tick();
            live.Complete(live.TakeTickets().Single(), EnumDirectImportRead.Transient);
            live.Import.Tick();
            live.Ownership.Touch(10, 0);
            live.Now += 5_000;
            live.Import.Tick();
            c.Eq(0, live.TakeTickets().Count, "frontier retry: live ownership stops redispatch");
            c.Eq(EnumDirectImportOutcome.Deferred, live.Outcomes().Single().Outcome, "frontier retry: the live retry never falls back");

            live.Import.Admit(20, 0, null, isFrontier: true);
            live.Import.Admit(22, 0, null, isFrontier: true);
            live.Import.Tick();
            List<LodDirectImportTicket> tickets = live.TakeTickets();
            var noPass = live.Complete(tickets.Single(t => t.Cx == 20), passFinished: false)!;
            var badApply = live.Complete(tickets.Single(t => t.Cx == 22))!;
            badApply.SectionKey = LodWorldGenSections.KeyForChunk(0, 0);
            live.Import.Tick();
            live.Import.ApplyReady();
            var ends = live.Outcomes().ToDictionary(o => o.Key, o => o.Outcome);
            c.Eq(EnumDirectImportOutcome.Deferred, ends[LodColumnMap.Key(20, 0)], "frontier apply: Ok without pass proof is deferred");
            c.Eq(EnumDirectImportOutcome.Failed, ends[LodColumnMap.Key(22, 0)], "frontier apply: an exception fails without fallback");
            c.Eq(0, noPass.RunsByColumn.Length + badApply.RunsByColumn.Length, "frontier apply: both captures are returned");
            c.Eq(0, live.Pipeline.StagedClaimCount, "frontier apply: neither exit stages a claim");
            long deferredBefore = live.Import.Deferred, frontierDeferredBefore = live.Import.FrontierDeferred;
            live.Import.Admit(24, 0, null, isFrontier: true);
            c.Eq(1, live.Import.Abandon(), "frontier drain timeout: the remaining ticket is abandoned");
            c.Eq(0, live.Import.Outstanding, "frontier drain timeout: abandoned entries leave the coordinator");
            c.Eq(deferredBefore + 1, live.Import.Deferred, "frontier drain timeout: deferred counter accounts for the abandonment");
            c.Eq(frontierDeferredBefore + 1, live.Import.FrontierDeferred, "frontier drain timeout: frontier deferred counter accounts for it");
            c.Eq(0, live.Outcomes().Count, "frontier drain timeout: abandon does not enqueue synthetic post-timeout outcomes");
        }

        using var gone = new Rig(allowFrontier: true);
        gone.Import.Admit(10, 0, null, isFrontier: true);
        gone.Import.Tick();
        var unavailable = gone.TakeTickets().Single();
        gone.Import.Admit(20, 0, null);
        gone.Import.Admit(30, 0, null, isFrontier: true);
        gone.Complete(unavailable, EnumDirectImportRead.Unavailable);
        gone.Import.Tick();
        c.True(gone.Import.Disabled && !gone.Import.Accepting, "reader unavailable: the coordinator stops taking columns");
        var returned = gone.Outcomes().ToDictionary(o => o.Key, o => o.Outcome);
        c.Eq(EnumDirectImportOutcome.Fallback, returned[LodColumnMap.Key(20, 0)], "reader unavailable: waiting interior falls back");
        c.Eq(EnumDirectImportOutcome.Deferred, returned[LodColumnMap.Key(10, 0)], "reader unavailable: in-flight frontier defers");
        c.Eq(EnumDirectImportOutcome.Deferred, returned[LodColumnMap.Key(30, 0)], "reader unavailable: waiting frontier defers");
        c.Eq(1L, gone.Import.Fallbacks, "reader unavailable: only the interior reports fallback");
    }

    static void FrontierAuditRecapture(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "world.vcdbs"), cache = Path.Combine(dir, "cache");
        var world = FlatWorld();
        (int Cx, int Cz)[] columns = { (10, 10) };
        long key = LodColumnMap.Key(10, 10), section = LodWorldGenSections.KeyForChunk(10, 10);
        SavegameDecoderChecks.WriteWorld(save, world, columns, journal: "DELETE");
        ulong first = SavegamePrints(save)[key];
        using var run = new FrontierSweepFixture(cache, save, world.ChunksY, columns, auditRate: 20, directRate: 1);
        run.RunUntil(c, () => run.Sweep.Done, "frontier audit: the original capture commits");
        c.Eq(first, run.Session.Pipeline.LoadColumnFingerprints().GetValueOrDefault(key),
            "frontier audit: starts with a real durable claim");
        var savedClaims = new System.Collections.Concurrent.ConcurrentQueue<ulong>();
        run.Session.Pipeline.StorageThread!.BeforeSaveBatchForChecks = batch =>
        {
            foreach (LodSaveSnapshot snapshot in batch.Where(s => s.Key == section && s.ColumnClaims != null))
            foreach (LodColumnClaim claim in snapshot.ColumnClaims!)
                savedClaims.Enqueue(claim.Fingerprint);
        };

        run.AdvanceDirectClock = false;
        run.DirectNow += 1_000;
        for (int edit = 1; edit <= 2; edit++)
        {
            int top = 40 + edit * 3;
            using (var conn = SavegameDecoderChecks.OpenWritable(save)) WriteColumn(conn, FlatWorld(top), 10, 10);
            ulong expected = SavegamePrints(save)[key];
            c.True(expected != first, "frontier audit: the on-disk terrain change alters Rule 2");
            run.RunUntil(c, () => run.Sweep.AuditMismatches == edit, "frontier audit: the real background scan detects the edit");
            var ledger = SweepField<LodCaptureLedger>(run.Sweep, "ledger");
            c.Eq((ulong?)expected, ledger.SavegamePrint(key), "frontier audit: the index records the updated fingerprint");
            c.False(ledger.CapturedKeys().Contains(key), "frontier audit: the stale claim is gone before recapture");
            c.Eq(edit, run.Forgotten.Count, "frontier audit: one forget callback for each mismatch");
            var queue = SweepField<Queue<long>>(run.Sweep, "auditFrontierQueue");
            if (edit == 1)
            {
                c.Eq(0, queue.Count, "frontier audit: credit available, so admission is immediate");
                c.Eq(2L, run.Sweep.FrontierAdmitted, "frontier audit: the first recapture is already admitted");
            }
            else
            {
                c.True(queue.SequenceEqual(new[] { key }), "frontier audit: Full queues the second mismatch exactly once");
                c.Eq(2L, run.Sweep.FrontierAdmitted, "frontier audit: a queued recapture spends no credit early");
                run.RunUntil(c, () => run.Session.Pipeline.StorageBacklog == 0, "frontier audit: the forget write drains");
                c.False(run.Session.Pipeline.LoadColumnFingerprints().ContainsKey(key),
                    "frontier audit: the old claim is removed from disk while queued");
                c.Eq(44, TopAt(run.Session.Pipeline.World.Sections.GetValueOrDefault(section), 0, 0),
                    "frontier audit: the cache still has the previous terrain before new credit");
                run.DirectNow += 1_000;
            }

            run.RunUntil(c, () => run.Sweep.FrontierCommitted == edit + 1, "frontier audit: the replacement claim commits with the row");
            c.Eq(0, queue.Count, "frontier audit: the deferred admission queue drains");
            c.Eq((long)edit + 1, run.Sweep.FrontierAdmitted, "frontier audit: exactly one direct ticket per edit");
            c.Eq(expected, run.Session.Pipeline.LoadColumnFingerprints().GetValueOrDefault(key),
                "frontier audit: the durable claim matches the new disk bytes");
            c.True(savedClaims.Contains(expected), "frontier audit: the new fingerprint is written with the section snapshot");
            c.Eq(top + 1, TopAt(run.Session.Pipeline.World.Sections.GetValueOrDefault(section), 0, 0),
                "frontier audit: the cached row now holds the replacement terrain");
        }
        c.True(run.Sweep.Status.Contains("startup frontier 1/1 committed", StringComparison.Ordinal),
            "frontier audit: recaptures do not inflate the startup recovery share");
        NoFrontierFallback(c, run.Sweep, run.EngineLoads, "frontier audit");
    }

    static void FrontierAuditQueueBounds(Check c)
    {
        const int cap = LodSavegameSweep.MaxAuditFrontierQueue;
        var columns = Enumerable.Range(1, cap + 2).Select(i => LodColumnMap.Key(i * 10, 0)).ToArray();
        var forgotten = new List<long>();
        var loadedAfterStartup = new List<long>();
        long sweepNow = 10_000;
        var server = TestApi.CreateServer((method, args) =>
        {
            if (method.Name == "get_ElapsedMilliseconds") return sweepNow;
            if (method.Name == "LoadChunkColumnPriority")
                loadedAfterStartup.Add(LodColumnMap.Key((int)args[0]!, (int)args[1]!));
            return null;
        });
        var sweep = new LodSavegameSweep(server, new CaptureLogger(), 16, 0, null,
            (_, _) => { }, () => 0, capturedFingerprints: columns.ToDictionary(k => k, _ => 1UL),
            forgetFingerprint: (cx, cz) => forgotten.Add(LodColumnMap.Key(cx, cz)));
        var exists = SweepField<LodColumnMap>(sweep, "exists");
        var ledger = SweepField<LodCaptureLedger>(sweep, "ledger");
        var scratch = SweepField<List<LodAuditedColumn>>(sweep, "auditScratch");
        var queue = SweepField<Queue<long>>(sweep, "auditFrontierQueue");
        foreach (long key in columns) exists.Add(LodColumnMap.KeyCx(key), 0);

        using (var off = new Rig())
        using (var shadow = new Rig(EnumDirectImportMode.Shadow, allowFrontier: true))
        {
            foreach (var direct in new[] { off.Import, shadow.Import })
            {
                sweep.DirectImport = direct;
                scratch.Add(new LodAuditedColumn(columns[0], 2, 2));
                SweepCall(sweep, "ApplyAuditResults");
            }
            c.Eq(0L, sweep.AuditMismatches, "frontier audit: disabled recovery and shadow mode leave frontier claims alone");
            c.Eq(0, forgotten.Count, "frontier audit: neither mode requests a stale claim removal");
        }

        using var rig = new Rig(allowFrontier: true);
        sweep.DirectImport = rig.Import;
        rig.Ownership.Touch(LodColumnMap.KeyCx(columns[^1]), 0);
        scratch.Add(new LodAuditedColumn(columns[^1], 2, 2));
        SweepCall(sweep, "ApplyAuditResults");
        c.True(forgotten.SequenceEqual(new[] { columns[^1] }) && queue.Count == 0 && rig.Import.Outstanding == 0,
            "frontier audit: a mismatch that is already live is forgotten and left to live capture");
        rig.Host.Dirty = LodDirectImportBudget.MaxDirtySections;
        foreach (long key in columns.Prepend(columns[0])) scratch.Add(new LodAuditedColumn(key, 2, 2));
        SweepCall(sweep, "ApplyAuditResults");
        c.True(queue.SequenceEqual(columns.Take(cap)), "frontier audit: Full keeps a bounded, deduplicated FIFO");
        c.Eq(cap + 1, forgotten.Count, "frontier audit: queued and live mismatches forget their stale claims");
        long overflowKey = columns[cap];
        c.True(ledger.CapturedKeys().Contains(overflowKey),
            "frontier audit: overflow mismatch stays discoverable in the audit rotation");
        rig.Ownership.Touch(LodColumnMap.KeyCx(columns[0]), 0);
        SweepCall(sweep, "StepAuditFrontierQueue");
        c.Eq(cap - 1, queue.Count, "frontier audit: a queued column that went live is dropped even under backpressure");

        // Release pressure, drain queued items, then verify the overflow column is rediscovered
        // on the next audit pass and recaptured.
        rig.Host.Dirty = 0;
        queue.Clear();
        rig.Now += 1_000;
        scratch.Add(new LodAuditedColumn(overflowKey, 2, 2));
        SweepCall(sweep, "ApplyAuditResults");
        c.False(ledger.CapturedKeys().Contains(overflowKey),
            "frontier audit: once pressure clears, the next audit pass forgets the overflow claim");
        c.Eq(1, rig.Import.Outstanding, "frontier audit: and admits the overflow column for recapture");
        rig.Import.Tick();
        rig.Complete(rig.TakeTickets().Single());
        rig.Import.Tick();
        rig.Import.ApplyReady();
        rig.Import.OnClaimsCommitted(rig.Pipeline.ClaimsForSnapshot(LodWorldGenSections.KeyForChunk(
            LodColumnMap.KeyCx(overflowKey), LodColumnMap.KeyCz(overflowKey)))!);
        SweepCall(sweep, "DrainDirectOutcomes");
        c.True(ledger.CapturedKeys().Contains(overflowKey),
            "frontier audit: the overflow column commits its replacement claim");
        NoFrontierFallback(c, sweep, loadedAfterStartup, "frontier audit queue");

        // Completing a queued frontier column's 9x9 neighbourhood after startup keeps it read-only
        // first, and if the read-only path hits an unsupported read, drains it via post-startup fallback.
        typeof(LodSavegameSweep).GetProperty("Done")!.SetValue(sweep, true);
        long completedKey = columns[1];
        int ccx = LodColumnMap.KeyCx(completedKey), ccz = LodColumnMap.KeyCz(completedKey);
        queue.Enqueue(completedKey);
        for (int dz = -LodColumnMap.SafeNeighbourhood; dz <= LodColumnMap.SafeNeighbourhood; dz++)
        for (int dx = -LodColumnMap.SafeNeighbourhood; dx <= LodColumnMap.SafeNeighbourhood; dx++)
            exists.Add(ccx + dx, ccz + dz);
        rig.Now += 1_000;
        SweepCall(sweep, "StepAuditFrontierQueue");
        rig.Import.Tick();
        LodDirectImportTicket completedTicket = rig.TakeTickets().Single();
        c.True(completedTicket.IsFrontier, "frontier audit: queued recapture stays read-only on first attempt");
        rig.Complete(completedTicket, EnumDirectImportRead.Fallback);
        rig.Import.Tick();
        SweepCall(sweep, "DrainDirectOutcomes");
        typeof(LodSavegameSweep).GetMethod("StepPostStartupFallback", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(sweep, new object[] { 1_000L });
        c.True(loadedAfterStartup.SequenceEqual(new[] { completedKey }),
            "frontier audit: an unsupported read on a now-interior column drains through safe post-startup fallback");
        c.Eq(0, SweepField<Queue<long>>(sweep, "fallbackQueue").Count,
            "frontier audit: post-startup fallback queue drains cleanly");

        // Post-startup audit failure (exhausted corrupt read) counts in DirectFailed without
        // undoing startup ImportFinished.
        long failedKey = columns[2];
        int fcx = LodColumnMap.KeyCx(failedKey), fcz = LodColumnMap.KeyCz(failedKey);
        c.True(sweep.ImportFinished && sweep.ImportIncomplete == 0,
            "frontier audit: startup finished cleanly before post-startup failure test");
        rig.Import.Admit(fcx, fcz, 2UL, isFrontier: true);
        for (int i = 0; i < LodDirectImport.MaxCorruptAttempts; i++)
        {
            rig.Now += 5_000;
            rig.Import.Tick();
            rig.Complete(rig.TakeTickets().Single(), EnumDirectImportRead.Corrupt);
            rig.Import.Tick();
        }
        SweepCall(sweep, "DrainDirectOutcomes");
        c.Eq(1L, sweep.DirectFailed, "frontier audit: post-startup corrupt exhaustion increments DirectFailed");
        c.Eq(0, sweep.ImportIncomplete, "frontier audit: post-startup failure does not increment startup ImportIncomplete");
        c.True(sweep.ImportFinished, "frontier audit: ImportFinished stays true after a post-startup audit failure");

        // A post-startup frontier recapture that exhausts transient read retries while still
        // frontier schedules a delayed retry and commits once the fault clears, with zero engine loads.
        long retryKey = columns[3];
        int rcx = LodColumnMap.KeyCx(retryKey), rcz = LodColumnMap.KeyCz(retryKey);
        int loadsBeforeRetry = loadedAfterStartup.Count;
        rig.Import.Admit(rcx, rcz, 2UL, isFrontier: true);
        for (int i = 0; i < LodDirectImport.MaxTransientAttempts; i++)
        {
            rig.Now += 5_000;
            rig.Import.Tick();
            rig.Complete(rig.TakeTickets().Single(), EnumDirectImportRead.Transient);
            rig.Import.Tick();
        }
        SweepCall(sweep, "DrainDirectOutcomes");
        c.False(ledger.CapturedKeys().Contains(retryKey),
            "frontier audit: transient exhaustion leaves the frontier column unclaimed while waiting to retry");
        sweepNow += LodSavegameSweep.AuditFrontierRetryDelayMs;
        rig.Now += 5_000;
        SweepCall(sweep, "StepAuditFrontierQueue");
        rig.Import.Tick();
        List<LodDirectImportTicket> retryTickets = rig.TakeTickets();
        LodDirectImportTicket retryTicket = retryTickets.Single(t => t.Cx == rcx && t.Cz == rcz);
        c.True(retryTicket.IsFrontier, "frontier audit: delayed retry stays read-only on the frontier");
        rig.Complete(retryTicket);
        foreach (LodDirectImportTicket other in retryTickets.Where(t => t != retryTicket))
            rig.Complete(other, EnumDirectImportRead.UnfinishedPass);
        rig.Import.Tick();
        rig.Import.ApplyReady();
        rig.Import.OnClaimsCommitted(rig.Pipeline.ClaimsForSnapshot(LodWorldGenSections.KeyForChunk(rcx, rcz))!);
        SweepCall(sweep, "DrainDirectOutcomes");
        c.True(ledger.CapturedKeys().Contains(retryKey),
            "frontier audit: once the transient fault clears, the delayed retry commits its replacement claim");
        c.Eq(loadsBeforeRetry, loadedAfterStartup.Count,
            "frontier audit: the delayed frontier retry uses zero engine loads");

        rig.Import.Admit(1, 1, null, isFrontier: true);
        rig.Import.Tick();
        rig.Complete(rig.TakeTickets().Single(), EnumDirectImportRead.Unavailable);
        rig.Import.Tick();
        SweepCall(sweep, "StepAuditFrontierQueue");
        SweepCall(sweep, "DrainDirectOutcomes");
        c.Eq(0, queue.Count, "frontier audit: disabling the reader empties its audit queue");
        c.Eq(loadsBeforeRetry, loadedAfterStartup.Count,
            "frontier audit: disabling the reader triggers no frontier engine loads");
    }

    static void LiveColumnDoesNotHeadOfLineBlockDirectImport(Check c)
    {
        var loaded = new List<long>();
        long sweepNow = 10_000;
        int generatingChunks = LodSavegameSweep.YieldGeneratingChunks;
        var server = TestApi.CreateServer((method, args) =>
        {
            if (method.Name == "get_ElapsedMilliseconds") return sweepNow;
            if (method.Name == "get_CurrentGeneratingChunkCount") return generatingChunks;
            if (method.Name == "get_AllOnlinePlayers") return Array.Empty<IPlayer>();
            if (method.Name == "get_DefaultSpawnPosition") return new EntityPos(0, 0, 0);
            if (method.Name == "LoadChunkColumnPriority")
                loaded.Add(LodColumnMap.Key((int)args[0]!, (int)args[1]!));
            return null;
        });

        var sweep = new LodSavegameSweep(server, new CaptureLogger(), 16, 0, null,
            (_, _) => { }, () => 0);
        var exists = SweepField<LodColumnMap>(sweep, "exists");
        // Build a 13x9 block of columns so (0,0) and (2,0) both have a full 9x9 interior neighbourhood.
        for (int dz = -LodColumnMap.SafeNeighbourhood; dz <= LodColumnMap.SafeNeighbourhood; dz++)
        for (int dx = -LodColumnMap.SafeNeighbourhood; dx <= LodColumnMap.SafeNeighbourhood + 2; dx++)
            exists.Add(dx, dz);

        long liveKey = LodColumnMap.Key(0, 0);
        long dormantKey = LodColumnMap.Key(2, 0);
        var loadOrder = SweepField<LodSweepOrder>(sweep, "loadOrder");
        loadOrder.Begin(new[] { liveKey, dormantKey }, new[] { (0, 0) });
        for (int wait = 0; wait < 200 && !loadOrder.TryPeek(out _); wait++)
        {
            loadOrder.Collect();
            Thread.Sleep(5);
        }

        using var rig = new Rig();
        rig.Ownership.Touch(0, 0);
        sweep.DirectImport = rig.Import;

        // While engine terrain demand holds load allowance at 0, the live column at the head of
        // loadOrder must park on fallbackQueue rather than stalling dormant columns behind it.
        var stepLoad = typeof(LodSavegameSweep).GetMethod("StepLoad",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        stepLoad.Invoke(sweep, new object[] { sweepNow });

        var fallbackQueue = SweepField<Queue<long>>(sweep, "fallbackQueue");
        c.Eq(1, fallbackQueue.Count, "live head-of-line: live column parked in fallbackQueue under zero engine allowance");
        c.Eq(liveKey, fallbackQueue.Peek(), "live head-of-line: parked key is the live interior column");
        c.Eq(1L, sweep.DirectAdmitted, "live head-of-line: dormant column behind it still admitted to direct import");
        c.Eq(0, loaded.Count, "live head-of-line: zero engine loads while engine terrain demand is active");

        // Once engine demand clears, StepFallback drains the parked live column through the loader.
        generatingChunks = 0;
        sweepNow += 1_000;
        stepLoad.Invoke(sweep, new object[] { sweepNow });
        c.Eq(0, fallbackQueue.Count, "live head-of-line: parked live column drains once engine demand clears");
        c.True(loaded.SequenceEqual(new[] { liveKey }), "live head-of-line: engine loader receives the parked live column");
    }

    static void FrontierPoolMeasurement(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "world.vcdbs"), cache = Path.Combine(dir, "cache");
        // A warm four-column rim gives the 4 x 29 interior its real 9x9 neighbourhoods.
        // The 150 unclaimed rows include 13 unfinished frontier columns.
        var square = Rectangle(12, 37).ToArray();
        var frontier = Enumerable.Range(0, 34).Select(i => (Cx: 50 + i * 10, Cz: 0)).ToArray();
        var columns = square.Concat(frontier).ToArray();
        var world = FlatWorld();
        using (var conn = SavegameDecoderChecks.OpenWritable(save))
        {
            SavegameDecoderChecks.CreateSchema(conn);
            SavegameDecoderChecks.Execute(conn, "BEGIN;");
            var done = SavegameDecoderChecks.BuildColumn(world, 0, 0);
            var early = SavegameDecoderChecks.BuildColumn(FlatWorld(pass: EnumWorldGenPass.Vegetation), 0, 0);
            foreach ((int cx, int cz) in square.Concat(frontier.Take(21))) WriteRows(conn, cx, cz, done);
            foreach ((int cx, int cz) in frontier.Skip(21)) WriteRows(conn, cx, cz, early);
            SavegameDecoderChecks.Execute(conn, "COMMIT;");
        }
        Dictionary<long, ulong> prints = SavegamePrints(save);
        var captured = square.Where(p => p.Cx < 4 || p.Cx >= 8 || p.Cz < 4 || p.Cz >= 33)
            .Select(p => LodColumnMap.Key(p.Cx, p.Cz)).ToDictionary(k => k, k => prints[k]);
        using var run = new FrontierSweepFixture(cache, save, world.ChunksY, columns, captured: captured);
        run.RunUntil(c, () => run.Sweep.ImportPending > 0, "Dec 9 fixture: initial estimate ready");
        c.Eq(137, run.Sweep.ImportPending, "Dec 9 fixture: 116 interior plus 21 finished frontier candidates");
        c.True(run.Sweep.DirectAdmitted < 137, "Dec 9 fixture: Full holds the remaining candidates for the next tick");
        run.RunUntil(c, () => run.Sweep.Done, "Dec 9 fixture: the sweep drains");
        c.Eq(116L, run.Sweep.DirectCommitted - run.Sweep.FrontierCommitted, "Dec 9 fixture: 116 interior commits");
        c.Eq(21L, run.Sweep.FrontierAdmitted, "Dec 9 fixture: all 21 eligible frontier candidates are examined");
        c.Eq(21L, run.Sweep.FrontierCommitted, "Dec 9 fixture: 21 finished frontier commits");
        c.Eq(0L, run.Sweep.FrontierUnfinishedPass, "Dec 9 fixture: unfinished passes are filtered at admission");
        c.Eq(0L, run.Sweep.FrontierDeferred, "Dec 9 fixture: every admitted frontier column commits");
        c.True(run.Sweep.Status.Contains("startup frontier 21/21 committed", StringComparison.Ordinal)
            && run.Log.Contains("startup frontier 21/21 committed"), "Dec 9 fixture: status and finish log report the eligible share");
        NoFrontierFallback(c, run.Sweep, run.EngineLoads, "Dec 9 fixture");
    }

    static SavegameDecoderChecks.FixtureWorld FlatWorld(int height = 40, EnumWorldGenPass pass = EnumWorldGenPass.Done) => new()
    {
        ChunksY = 2,
        Solid = (_, y, _) => y <= height ? Rock : 0,
        Fluid = (_, _, _) => 0,
        Light = (_, _, _) => 0,
        Rain = (_, _) => height,
        Pass = pass,
    };

    static IEnumerable<(int Cx, int Cz)> Rectangle(int width, int depth) =>
        from z in Enumerable.Range(0, depth) from x in Enumerable.Range(0, width) select (x, z);

    static void WriteColumn(SqliteConnection conn, SavegameDecoderChecks.FixtureWorld world, int cx, int cz) =>
        WriteRows(conn, cx, cz, SavegameDecoderChecks.BuildColumn(world, cx, cz));

    static void WriteRows(SqliteConnection conn, int cx, int cz, (byte[] Map, byte[][] Rows) column)
    {
        SavegameDecoderChecks.Insert(conn, "mapchunk", LodSavegameScan.Index(cx, 0, cz), column.Map);
        for (int y = 0; y < column.Rows.Length; y++)
            SavegameDecoderChecks.Insert(conn, "chunk", LodSavegameScan.Index(cx, y, cz), column.Rows[y]);
    }

    static Dictionary<long, ulong> SavegamePrints(string save)
    {
        using var reader = new LodSavegameReader(new CaptureLogger(), save);
        var prints = new Dictionary<long, LodColumnFingerprint>();
        if (!reader.Open() || !new LodSavegameScan(reader).ReadFingerprints(prints))
            throw new InvalidOperationException("could not read the fixture's fingerprints");
        return prints.ToDictionary(p => p.Key, p => LodSavegameScan.Seal(p.Value));
    }

    static T SweepField<T>(LodSavegameSweep sweep, string name) =>
        (T)typeof(LodSavegameSweep).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sweep)!;

    static void SetSweepField(LodSavegameSweep sweep, string name, object value) =>
        typeof(LodSavegameSweep).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(sweep, value);

    static void SweepCall(LodSavegameSweep sweep, string name, params object[] args) =>
        typeof(LodSavegameSweep).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(sweep, args);

    static void NoFrontierFallback(Check c, LodSavegameSweep sweep, IReadOnlyCollection<long> loads, string label)
    {
        c.Eq(0L, sweep.DirectImport!.Fallbacks, label + ": no fallback outcomes");
        c.Eq(0, SweepField<Queue<long>>(sweep, "fallbackQueue").Count, label + ": nothing reaches the fallback queue");
        c.Eq(0, sweep.Loaded, label + ": zero sweep loads");
        c.Eq(0, loads.Count, label + ": zero requests to the engine loader, including audit");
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

    static void ZeroRainHeightRecoversHiddenTerrain(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "partial.vcdbs");
        var world = SavegameDecoderChecks.SmallWorld();
        // A rain height of 0 over real terrain is no longer an incomplete column: capture scans the
        // stack and recovers it, so this one imports whole instead of falling back.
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
            c.Eq(EnumDirectImportOutcome.Committed, session.Outcomes.Single().Outcome, label + ": the recovered column imports whole");
            c.Eq(1L, session.Import.Published, label + ": it is published");
            c.Eq(1, session.Committed.Count, label + ": and its claim is confirmed");
            string path = session.Pipeline.DbPath!;
            session.Close();
            using var store = new LodStore(new CaptureLogger(), versionSections: true);
            store.Open(path);
            LodSection? row = store.LoadSection(0, 0, 0, TestApi.World());
            int hidden = TopAt(row, 63, 63);
            c.True(hidden > 0 && hidden == TopAt(row, 32, 32), label + ": the rain-height-0 sample holds its terrain like its neighbours (" + hidden + ")");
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

    // ---- Singleplayer pause: the pump's guards, the paused step, unfinished-pass telemetry ----

    static void PausedPumpEligibility(Check c)
    {
        const EnumServerRunPhase Run = EnumServerRunPhase.RunGame;
        c.True(PausedDirectImportPump.ShouldPump(true, true, false, false, Run, true, 1_000, 1_000),
            "pause pump: every guard holding pumps");
        c.False(PausedDirectImportPump.ShouldPump(false, true, false, false, Run, true, 1_000, 0),
            "pause pump: another server instance never pumps");
        c.False(PausedDirectImportPump.ShouldPump(true, false, false, false, Run, true, 1_000, 0),
            "pause pump: a running (not suspended) server never pumps");
        c.False(PausedDirectImportPump.ShouldPump(true, true, true, false, Run, true, 1_000, 0),
            "pause pump: a suspension for an autosave never pumps");
        c.False(PausedDirectImportPump.ShouldPump(true, true, false, true, Run, true, 1_000, 0),
            "pause pump: a stopping server never pumps");
        c.False(PausedDirectImportPump.ShouldPump(true, true, false, false, EnumServerRunPhase.Shutdown, true, 1_000, 0),
            "pause pump: outside the game phase never pumps");
        c.False(PausedDirectImportPump.ShouldPump(true, true, false, false, Run, false, 1_000, 0),
            "pause pump: the bridge refusing never pumps");
        c.False(PausedDirectImportPump.ShouldPump(true, true, false, false, Run, true, 1_000, 1_000 + PausedDirectImportPump.PumpIntervalMs - 1),
            "pause pump: inside the throttle it waits");
        c.Eq(50L, PausedDirectImportPump.PumpIntervalMs, "pause pump: 20 steps a second at most");

        try
        {
            LodSingleplayerPauseBridge.Reset();
            c.False(LodSingleplayerPauseBridge.CanPumpPausedImport(1_000_000), "pause bridge: not paused at start");
            LodSingleplayerPauseBridge.SetClientPaused(true, 10_000);
            c.False(LodSingleplayerPauseBridge.CanPumpPausedImport(10_050), "pause bridge: 50 ms into a pause is inside the grace");
            c.True(LodSingleplayerPauseBridge.CanPumpPausedImport(10_000 + LodSingleplayerPauseBridge.PauseSettleGraceMs),
                "pause bridge: 100 ms into a pause may pump");
            c.False(LodSingleplayerPauseBridge.CanPumpPausedImport(9_000), "pause bridge: a clock earlier than the pause never passes");
            LodSingleplayerPauseBridge.SetClientPaused(true, 20_000);
            c.Eq(10_000L, LodSingleplayerPauseBridge.PausedSinceMs, "pause bridge: a repeated pause keeps its first moment");
            LodSingleplayerPauseBridge.SetLoadWhilePaused(false);
            c.False(LodSingleplayerPauseBridge.CanPumpPausedImport(30_000), "pause bridge: Load Terrain while Paused off never pumps");
            LodSingleplayerPauseBridge.SetLoadWhilePaused(true);
            c.True(LodSingleplayerPauseBridge.CanPumpPausedImport(30_000), "pause bridge: switched back on, it pumps again");

            var first = new AssistImportStatus { Active = true, PendingTotal = 7 };
            var second = new AssistImportStatus { Active = true, PendingTotal = 5 };
            LodSingleplayerPauseBridge.PublishPausedImportStatus(first);
            LodSingleplayerPauseBridge.PublishPausedImportStatus(second);
            c.True(LodSingleplayerPauseBridge.TryTakePausedImportStatus(out AssistImportStatus? taken) && ReferenceEquals(taken, second),
                "pause bridge: the newest snapshot replaces an untaken one");
            c.False(LodSingleplayerPauseBridge.TryTakePausedImportStatus(out _), "pause bridge: a snapshot is taken once");

            LodSingleplayerPauseBridge.PublishPausedImportStatus(first);
            LodSingleplayerPauseBridge.SetClientPaused(false, 0);
            c.False(LodSingleplayerPauseBridge.ClientPaused, "pause bridge: resume clears the pause");
            c.False(LodSingleplayerPauseBridge.CanPumpPausedImport(1_000_000), "pause bridge: resumed never pumps");
            c.False(LodSingleplayerPauseBridge.TryTakePausedImportStatus(out _), "pause bridge: resume drops an untaken snapshot");

            LodSingleplayerPauseBridge.SetClientPaused(true, 40_000);
            c.Eq(40_000L, LodSingleplayerPauseBridge.PausedSinceMs, "pause bridge: a new pause records its own moment");
            c.False(LodSingleplayerPauseBridge.CanPumpPausedImport(40_050), "pause bridge: and its own grace");
            LodSingleplayerPauseBridge.PublishPausedImportStatus(first);
            LodSingleplayerPauseBridge.Reset();
            c.False(LodSingleplayerPauseBridge.ClientPaused || LodSingleplayerPauseBridge.TryTakePausedImportStatus(out _),
                "pause bridge: leaving the world clears the pause and the snapshot");
        }
        finally
        {
            LodSingleplayerPauseBridge.Reset();
        }
    }

    static void PausedDirectImportStep(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "world.vcdbs"), cache = Path.Combine(dir, "cache");
        // A 12 x 12 block: the 4 x 4 in its middle (cx, cz 4..7) has full 9x9 neighbourhoods.
        var columns = Rectangle(12, 12).ToArray();
        var world = FlatWorld();
        using (var conn = SavegameDecoderChecks.OpenWritable(save))
        {
            SavegameDecoderChecks.CreateSchema(conn);
            SavegameDecoderChecks.Execute(conn, "BEGIN;");
            var done = SavegameDecoderChecks.BuildColumn(world, 0, 0);
            foreach ((int cx, int cz) in columns) WriteRows(conn, cx, cz, done);
            SavegameDecoderChecks.Execute(conn, "COMMIT;");
        }

        long directNow = 100_000, mono = 100_000, gameNow = 10_000_000;
        var engineLoads = new List<long>();
        var api = TestApi.CreateServer((method, args) =>
        {
            switch (method.Name)
            {
                case "get_ElapsedMilliseconds": return gameNow;
                case "get_AllOnlinePlayers": return Array.Empty<IPlayer>();
                case "get_DefaultSpawnPosition": return new EntityPos();
                case "LoadChunkColumnPriority": engineLoads.Add(LodColumnMap.Key((int)args[0]!, (int)args[1]!)); break;
            }
            return null;
        });
        Session session = Session.Open(cache, save, world.ChunksY, clock: () => directNow, startThread: false);
        bool closed = false;
        try
        {
            LodPipeline pipeline = session.Pipeline;

            // An earlier quadrant of the (6..7, 6..7) group is durable and evicted, so publishing
            // that group must reload it through InstallLoadedSections while paused.
            long evictedGroup = LodWorldGenSections.KeyForChunk(6, 6);
            pipeline.ApplyDirectImportGroup(evictedGroup,
                new[] { Capture(6, 6, Dirt, 20, EnumCaptureSource.DirectSavegameImport) }, Array.Empty<LodColumnClaim>());
            Persist(pipeline);
            pipeline.EvictCleanToBudget(0, 256);
            c.False(pipeline.World.Sections.ContainsKey(evictedGroup), "paused step: the target section starts evicted");

            // A live capture result already waiting (it would hold direct publication back), and a
            // live column queued for capture, which no paused tick may schedule.
            ConcurrentQueue<CaptureResult> liveResults = (ConcurrentQueue<CaptureResult>)typeof(LodWorker)
                .GetField("captureResults", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pipeline.Worker)!;
            CaptureResult live = Capture(40, 40, Grass, 30, EnumCaptureSource.Live, observed: true);
            live.Epoch = pipeline.WorldEpoch;
            liveResults.Enqueue(live);
            pipeline.QueueColumn(50, 50);
            c.Eq(1, pipeline.LiveCaptureResultsWaiting, "paused step: a live result is waiting before the pause");

            var sweep = new LodSavegameSweep(api, new CaptureLogger(), 16, 0, null, (_, _) => { }, () => 0,
                capturedFingerprints: pipeline.LoadColumnFingerprints(), columnDurable: (_, _) => false,
                rememberFingerprint: pipeline.RememberColumnFingerprint, monotonicClock: () => mono)
            { DirectImport = session.Import };
            typeof(LodSavegameSweep).GetField("active", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(sweep, true);
            typeof(LodSavegameSweep).GetProperty("Probing")!.SetValue(sweep, false);
            var exists = SweepField<LodColumnMap>(sweep, "exists");
            foreach ((int cx, int cz) in columns) exists.Add(cx, cz);

            // The live interior column sorts first, nearest its own target.
            long liveKey = LodColumnMap.Key(4, 4);
            pipeline.LiveOwnership.Touch(4, 4);
            var loadOrder = SweepField<LodSweepOrder>(sweep, "loadOrder");
            loadOrder.Begin(columns.Select(p => LodColumnMap.Key(p.Cx, p.Cz)).ToArray(), new[] { (4, 4) });
            for (int wait = 0; wait < 400 && !loadOrder.TryPeek(out _); wait++)
            {
                loadOrder.Collect();
                Thread.Sleep(5);
            }
            c.True(loadOrder.TryPeek(out long head) && head == liveKey, "paused step: the live interior column heads the order");

            var dormant = columns.Where(p => p.Cx is >= 4 and <= 7 && p.Cz is >= 4 and <= 7 && !(p.Cx == 4 && p.Cz == 4))
                .Select(p => LodColumnMap.Key(p.Cx, p.Cz)).ToHashSet();
            var fallbackQueue = SweepField<Queue<long>>(sweep, "fallbackQueue");
            long firstMono = mono;
            bool sawLiveDrained = false, queuedThroughout = true;
            var timeout = Stopwatch.StartNew();
            // The order TickPausedDirectImport runs, with the worker answered by hand.
            while (timeout.ElapsedMilliseconds < 15_000 && sweep.DirectCommitted < dormant.Count)
            {
                session.Import.Tick();
                sweep.StepPausedDirectImport();
                while (session.Worker.TryTakeTicketForChecks(out LodDirectImportTicket ticket))
                    session.Worker.PublishForChecks(session.Worker.Process(ticket));
                pipeline.Tick(scheduleLiveCaptures: false);
                if (pipeline.LiveCaptureResultsWaiting == 0 && pipeline.World.Sections.ContainsKey(LodWorldGenSections.KeyForChunk(40, 40)))
                    sawLiveDrained = true;
                queuedThroughout &= pipeline.IsColumnQueued(50, 50);
                pipeline.StorageThread?.CommitPendingSaves();
                mono += 50;
                directNow += 50;
                Thread.Sleep(2);
            }
            c.Eq((long)dormant.Count, sweep.DirectCommitted, "paused step: every dormant interior column commits while paused | " + sweep.Status);
            c.True(sawLiveDrained, "paused step: the waiting live result is applied, so it cannot hold direct publication back");
            c.True(pipeline.World.Sections.ContainsKey(evictedGroup), "paused step: the evicted section was reloaded and published into");
            c.True(fallbackQueue.SequenceEqual(new[] { liveKey }), "paused step: the live interior column is parked for the unpaused loader");
            c.False(dormant.Contains(liveKey) || session.Committed.Any(cl => LodColumnMap.Key(cl.Cx, cl.Cz) == liveKey),
                "paused step: the live column is never imported");
            c.Eq(0, engineLoads.Count, "paused step: zero engine loads while paused");
            c.True(queuedThroughout, "paused step: no live capture is scheduled while paused");

            // A single staged claim flushes automatically via PaceCheckpoints after CheckpointPaceMs
            // without any manual RequestPersistenceCheckpoint() call.
            session.Import.Admit(3, 4, null);
            directNow += LodDirectImport.CheckpointPaceMs;
            timeout.Restart();
            while (timeout.ElapsedMilliseconds < 10_000
                && !session.Committed.Any(cl => cl.Cx == 3 && cl.Cz == 4))
            {
                session.Import.Tick();
                while (session.Worker.TryTakeTicketForChecks(out LodDirectImportTicket ticket))
                    session.Worker.PublishForChecks(session.Worker.Process(ticket));
                pipeline.Tick(scheduleLiveCaptures: false);
                pipeline.StorageThread?.CommitPendingSaves();
                Thread.Sleep(2);
            }
            c.True(session.Committed.Any(cl => cl.Cx == 3 && cl.Cz == 4),
                "paused step: baseline single claim flushed at exact directNow");

            // Now lastCheckpointMs == directNow. Admit one more dormant column and stage it.
            session.Import.Admit(3, 3, null);
            timeout.Restart();
            while (timeout.ElapsedMilliseconds < 10_000 && pipeline.StagedClaimCount == 0)
            {
                session.Import.Tick();
                while (session.Worker.TryTakeTicketForChecks(out LodDirectImportTicket ticket))
                    session.Worker.PublishForChecks(session.Worker.Process(ticket));
                pipeline.Tick(scheduleLiveCaptures: false);
                Thread.Sleep(2);
            }
            c.Eq(1, pipeline.StagedClaimCount, "paused step: single claim is staged");

            directNow += LodDirectImport.CheckpointPaceMs - 1;
            session.Import.Tick();
            pipeline.Tick(scheduleLiveCaptures: false);
            pipeline.StorageThread?.CommitPendingSaves();
            Thread.Sleep(20);
            pipeline.Tick(scheduleLiveCaptures: false);
            c.Eq(1, pipeline.StagedClaimCount, "paused step: single claim waits before CheckpointPaceMs");

            directNow += 1;
            timeout.Restart();
            while (timeout.ElapsedMilliseconds < 10_000
                && !session.Committed.Any(cl => cl.Cx == 3 && cl.Cz == 3))
            {
                session.Import.Tick();
                pipeline.Tick(scheduleLiveCaptures: false);
                pipeline.StorageThread?.CommitPendingSaves();
                Thread.Sleep(2);
            }
            c.True(session.Committed.Any(cl => cl.Cx == 3 && cl.Cz == 3) && pipeline.StagedClaimCount == 0,
                "paused step: single staged claim flushes automatically via PaceCheckpoints at CheckpointPaceMs");
            while (session.Import.TryTakeOutcome(out _)) { }

            Dictionary<long, ulong> claims = pipeline.LoadColumnFingerprints();
            c.True(dormant.All(claims.ContainsKey), "paused step: every committed claim is in the cache file's claims");
            Persist(pipeline);
            LodSection quadrants = pipeline.World.Sections[evictedGroup];
            c.True(quadrants.Captured[LodSection.ColumnIndex(0, 0)] && quadrants.Captured[LodSection.ColumnIndex(63, 63)],
                "paused step: the reloaded section holds the imported group");

            // The import rate is measured on the monotonic clock in paused and unpaused steps alike.
            while (mono < firstMono + 40_000)
            {
                mono += 5_000;
                sweep.StepPausedDirectImport();
            }
            double paused = sweep.ImportColumnsPerSecond;
            c.True(paused > 0, "paused step: the import rate advances while the game clock stands still (" + paused + ")");
            mono += 5_000;
            MethodInfo stepLoad = typeof(LodSavegameSweep).GetMethod("StepLoad", BindingFlags.NonPublic | BindingFlags.Instance)!;
            stepLoad.Invoke(sweep, new object[] { gameNow });
            double expected = dormant.Count * 1000.0 / (mono - firstMono);
            c.Near(expected, sweep.ImportColumnsPerSecond, 1e-9,
                "paused step: an unpaused sample lands on the same clock (" + sweep.ImportColumnsPerSecond + " vs " + expected + ")");
            gameNow += 1_000;
            stepLoad.Invoke(sweep, new object[] { gameNow });
            c.True(engineLoads.SequenceEqual(new[] { liveKey }),
                "paused step: unpaused, the parked live column goes to the game's loader");

            pipeline.Tick();
            c.False(pipeline.IsColumnQueued(50, 50), "paused step: an unpaused tick schedules the queued live capture");

            session.Close();
            closed = true;
            Dictionary<long, ulong> durable = Session.Claims(cache);
            c.True(dormant.All(durable.ContainsKey) && !durable.ContainsKey(liveKey),
                "paused step: the claims are durable in SQLite, the live column's is not");
        }
        finally
        {
            if (!closed) session.Close();
        }
    }

    static void PausedWorldGenLeaseDeferredUntilResume(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        LodPipeline pipeline = OpenPipeline(TestApi.Create(dir));
        pipeline.DefaultBudgets = LodPipelineTickBudgets.ServerLiveSingleplayer;
        var applyBudgets = new List<(long Bytes, double Milliseconds)>();
        pipeline.AfterCaptureApply = (bytes, ms) => applyBudgets.Add((bytes, ms));
        var reader = new LodSavegameImportReader(new CaptureLogger(), Path.Combine(dir, "unused.vcdbs"));
        var worker = new LodDirectImportWorker(reader, Tables(8), pipeline.LiveOwnership, shadow: false, startThread: false);
        var host = new LodPipelineDirectImportHost(pipeline, (_, _) => false, (_, _) => false);
        using var import = new LodDirectImport(EnumDirectImportMode.Enabled, host, worker, pipeline.LiveOwnership,
            new CaptureLogger(), 8, 256, 128L << 20);
        try
        {
            ICoreServerAPI api = TestApi.CreateServer((method, _) => method.Name switch
            {
                "get_ElapsedMilliseconds" => 10_000L,
                "get_AllOnlinePlayers" => Array.Empty<IPlayer>(),
                "get_DefaultSpawnPosition" => new EntityPos(),
                _ => null,
            });
            var sweep = new LodSavegameSweep(api, new CaptureLogger(), 16, 0, null, (_, _) => { }, () => 0)
            {
                DirectImport = import,
            };
            var system = new LodServerCaptureSystem();
            var observed = new List<(int Cx, int Cz)>();
            system.ObserveWorldGenCapturedForChecks = (cx, cz) => observed.Add((cx, cz));

            BindingFlags priv = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(LodServerCaptureSystem).GetField("sapi", priv)!.SetValue(system, api);
            typeof(LodServerCaptureSystem).GetField("pipeline", priv)!.SetValue(system, pipeline);
            typeof(LodServerCaptureSystem).GetField("sweep", priv)!.SetValue(system, sweep);
            typeof(LodServerCaptureSystem).GetField("directImport", priv)!.SetValue(system, import);
            typeof(LodServerCaptureSystem).GetField("nextActiveWorkStatusLogMs", priv)!.SetValue(system, long.MaxValue);
            c.False((bool)typeof(LodServerCaptureSystem).GetField("allocationTelemetryEnabled", priv)!.GetValue(system)!,
                "paused worldgen lease: allocation telemetry is off");

            MethodInfo onCaptured = typeof(LodServerCaptureSystem).GetMethod("OnPipelineColumnCaptured", priv)!;
            pipeline.ColumnCaptured = (cx, cz) => onCaptured.Invoke(system, new object[] { cx, cz });

            ConcurrentQueue<CaptureResult> liveResults = (ConcurrentQueue<CaptureResult>)typeof(LodWorker)
                .GetField("captureResults", priv)!.GetValue(pipeline.Worker)!;
            CaptureResult live = Capture(12, 14, Grass, 35, EnumCaptureSource.Live, observed: true);
            live.Epoch = pipeline.WorldEpoch;
            liveResults.Enqueue(live);

            // Paused tick applies the queued live capture so direct import can publish,
            // but defers worldGen.ObserveCaptured so no engine lease is released while suspended.
            typeof(LodServerCaptureSystem).GetMethod("TickPausedDirectImport", priv)!.Invoke(system, null);
            c.True(pipeline.World.Sections.ContainsKey(LodWorldGenSections.KeyForChunk(12, 14)),
                "paused worldgen lease: queued live capture still applies during pause");
            c.Eq(0, observed.Count, "paused worldgen lease: lease release is deferred while paused");

            // First resumed TickPipeline (with telemetry off) replays the deferred capture immediately.
            typeof(LodServerCaptureSystem).GetMethod("TickPipeline", priv)!.Invoke(system, null);
            c.True(observed.SequenceEqual(new[] { (12, 14) }),
                "paused worldgen lease: first resumed tick releases the deferred lease with telemetry off");

            // Unpaused captures still forward immediately on the same tick.
            observed.Clear();
            CaptureResult live2 = Capture(16, 18, Rock, 42, EnumCaptureSource.Live, observed: true);
            live2.Epoch = pipeline.WorldEpoch;
            liveResults.Enqueue(live2);
            typeof(LodServerCaptureSystem).GetMethod("TickPipeline", priv)!.Invoke(system, null);
            c.True(observed.SequenceEqual(new[] { (16, 18) }),
                "paused worldgen lease: unpaused captures still release immediately");
            c.SeqEq(new[] { (6L << 20, 4.0), (2L << 20, 2.0), (2L << 20, 2.0) }, applyBudgets.ToArray(),
                "paused tick forwards the paused apply budget and resumed ticks use the live preset");
        }
        finally
        {
            pipeline.Close();
            pipeline.Dispose();
        }
    }

    static void UnfinishedPassIsTerminal(Check c)
    {
        using var rig = new Rig(allowFrontier: true);
        var engineLoads = new List<long>();
        var server = TestApi.CreateServer((method, args) =>
        {
            if (method.Name == "get_ElapsedMilliseconds") return 10_000L;
            if (method.Name == "LoadChunkColumnPriority")
                engineLoads.Add(LodColumnMap.Key((int)args[0]!, (int)args[1]!));
            return null;
        });
        var sweep = new LodSavegameSweep(server, new CaptureLogger(), 16, 0, null, (_, _) => { }, () => 0)
        {
            DirectImport = rig.Import,
        };
        var exists = SweepField<LodColumnMap>(sweep, "exists");
        var tally = SweepField<LodImportTally>(sweep, "importTally");
        long interior = LodColumnMap.Key(4, 4), frontier = LodColumnMap.Key(24, 24);
        foreach ((int cx, int cz) in Rectangle(9, 9)) exists.Add(cx, cz);
        exists.Add(24, 24);
        tally.Add(interior);
        tally.Add(frontier);
        Admit(c, rig, 4, 4);
        rig.Import.Admit(24, 24, null, isFrontier: true);
        rig.Import.Tick();
        var tickets = rig.TakeTickets();
        c.Eq(2, tickets.Count, "unfinished pass: both the interior and frontier reads are in flight");

        // While the audit's frontier read is in flight, normal play fills its neighbourhood.
        // A plain Deferred here would send this newly interior column to the engine.
        typeof(LodSavegameSweep).GetProperty("Done")!.SetValue(sweep, true);
        foreach ((int cx, int cz) in Rectangle(9, 9)) exists.Add(cx + 20, cz + 20);
        c.Eq(EnumColumnAction.Load, exists.Classify(24, 24), "unfinished pass: the audit target is now interior");
        var retries = SweepField<Dictionary<long, (int Attempts, long NotBeforeMs)>>(sweep, "auditFrontierRetries");
        retries.Add(frontier, (1, long.MaxValue));
        foreach (LodDirectImportTicket ticket in tickets) rig.Complete(ticket, EnumDirectImportRead.UnfinishedPass);
        rig.Import.Tick();
        c.Eq(2L, rig.Import.UnfinishedPassDeferred, "unfinished pass: both reads count as unfinished");
        c.Eq(1L, rig.Import.FrontierUnfinishedPass, "unfinished pass: the frontier outcome has its own counter");
        c.True(rig.Import.Status.Contains("0 to the game's loader", StringComparison.Ordinal)
            && rig.Import.Status.Contains("2 skipped with unfinished generation", StringComparison.Ordinal),
            "unfinished pass: status reports deferrals separately from loader fallbacks");
        SweepCall(sweep, "DrainDirectOutcomes");
        c.Eq(0, tally.Pending, "unfinished pass: both keys leave the import tally");
        c.Eq(0, retries.Count, "unfinished pass: the audit retry state is cleared");
        c.Eq(0, SweepField<Queue<long>>(sweep, "fallbackQueue").Count,
            "unfinished pass: neither key enters the fallback queue");
        SweepCall(sweep, "StepPostStartupFallback", 10_000L);
        NoFrontierFallback(c, sweep, engineLoads, "unfinished pass, including a post-startup audit");
    }

    static void IndexedPassAdmission(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "world.vcdbs");
        var world = FlatWorld();
        var columns = Rectangle(10, 9).ToArray();
        long preDone = LodColumnMap.Key(4, 4), unknown = LodColumnMap.Key(5, 4);
        SavegameDecoderChecks.WriteWorld(save, world, columns, journal: "DELETE");
        using (var conn = SavegameDecoderChecks.OpenWritable(save))
        {
            WriteColumn(conn, FlatWorld(pass: (EnumWorldGenPass)5), 4, 4);
            SavegameDecoderChecks.Insert(conn, "mapchunk", LodSavegameScan.Index(5, 0, 4), null);
        }
        var claims = SavegamePrints(save).Where(pair => pair.Key != preDone && pair.Key != unknown)
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        foreach (EnumDirectImportMode mode in new[] { EnumDirectImportMode.Enabled, EnumDirectImportMode.Off, EnumDirectImportMode.Shadow })
        {
            using var run = new FrontierSweepFixture(Path.Combine(dir, mode.ToString()), save, world.ChunksY, columns,
                mode: mode, captured: claims);
            run.RunUntil(c, () => run.Sweep.Done, $"{mode} pass gate: indexed startup finishes");
            c.True(run.Sweep.UsedSavegameIndex, $"{mode} pass gate: the real savegame index was used");
            c.Eq(0, run.Reads.Count, $"{mode} pass gate: no private reads for Pass 5 or unknown");
            c.Eq(0, run.EngineLoads.Count, $"{mode} pass gate: no startup engine loads for Pass 5 or unknown");
            c.Eq(columns.Length - 2, run.Sweep.RefreshCandidates,
                $"{mode} pass gate: Pass 5 and unknown are excluded from plan snow registration");
            c.Eq(0, run.Sweep.ImportPending, $"{mode} pass gate: excluded rows never inflate the tally");
            var exists = SweepField<LodColumnMap>(run.Sweep, "exists");
            c.True(exists.Classify(4, 4) == EnumColumnAction.Load && exists.Classify(5, 4) == EnumColumnAction.Load,
                $"{mode} pass gate: both neighborhoods are otherwise safe to load");

            VerifyPassGatesAfterStartup(c, run.Session.Import, exists, SweepField<LodColumnMap>(run.Sweep, "finished"));
        }
    }

    static void VerifyPassGatesAfterStartup(Check c, LodDirectImport direct, LodColumnMap exists, LodColumnMap finished)
    {
        EnumDirectImportMode mode = direct.Mode;
        long preDone = LodColumnMap.Key(4, 4), unknown = LodColumnMap.Key(5, 4);
        long now = 100_000;
        var engineLoads = new List<long>();
        var server = TestApi.CreateServer((method, args) =>
        {
            switch (method.Name)
            {
                case "get_ElapsedMilliseconds": return now;
                case "get_RegionSize": return GlobalConstants.ChunkSize * 16;
                case "get_AllOnlinePlayers": return Array.Empty<IPlayer>();
                case "GetBool" when Equals(args[0], "snowAccum"): return true;
                case "LoadChunkColumnPriority": engineLoads.Add(LodColumnMap.Key((int)args[0]!, (int)args[1]!)); break;
            }
            return null;
        });
        // Run the actual maintenance dispatchers without ticking vanilla's weather simulation.
        var sweep = new LodSavegameSweep(server, new CaptureLogger(), 256, 256, new WeatherSystemServer(),
            (_, _) => { }, () => 0, capturedFingerprints: new Dictionary<long, ulong> { [preDone] = 1, [unknown] = 1 })
        {
            DirectImport = direct,
        };
        SetSweepField(sweep, "active", true);
        SetSweepField(sweep, "exists", exists);
        SetSweepField(sweep, "finished", finished);
        sweep.ObserveLoadedColumn(4, 4);
        sweep.ObserveLoadedColumn(5, 4);
        c.Eq(0, sweep.RefreshCandidates, $"{mode} pass gate: load observations do not register unfinished snow candidates");

        var fallback = SweepField<Queue<long>>(sweep, "fallbackQueue");
        var tally = SweepField<LodImportTally>(sweep, "importTally");
        foreach (long key in new[] { preDone, unknown })
        {
            tally.Add(key);
            fallback.Enqueue(key);
        }
        SweepCall(sweep, "StepFallback", 2, new LodWorkBudget(1000));
        c.Eq(0, tally.Pending, $"{mode} pass gate: stale fallback entries leave the tally");
        c.Eq(0, fallback.Count, $"{mode} pass gate: stale fallback entries are drained");
        c.Eq(0, engineLoads.Count, $"{mode} pass gate: stale fallback entries cause no engine loads");

        var snow = SweepField<LodSnowRefreshScheduler>(sweep, "snowRefresh");
        snow.Add(4, 4, chunksPerRegion: 16);
        snow.Add(5, 4, chunksPerRegion: 16);
        SweepCall(sweep, "TryWakeOneDormantRegion", now);
        c.Eq(0, engineLoads.Count, $"{mode} pass gate: a stale snow canary cannot load unfinished terrain");
        c.Eq(2, snow.Signal(0, 0, EnumLodSnowChange.Accumulating),
            $"{mode} pass gate: both stale snow candidates enter the weather campaign");
        for (int step = 0; step < 20 && snow.Pending > 0; step++)
        {
            now += 50;
            SweepCall(sweep, "StepRefresh");
        }
        c.Eq(0, snow.Pending, $"{mode} pass gate: the weather campaign visits both unfinished candidates");
        c.Eq(0, engineLoads.Count, $"{mode} pass gate: weather recapture cannot load unfinished terrain");

        var audit = SweepField<List<LodAuditedColumn>>(sweep, "auditScratch");
        audit.Add(new LodAuditedColumn(preDone, 2, 2));
        audit.Add(new LodAuditedColumn(unknown, 2, 2));
        SweepCall(sweep, "ApplyAuditResults");
        c.Eq(0, engineLoads.Count, $"{mode} pass gate: audit mismatch cannot load unfinished terrain");
        c.Eq(0L, sweep.AuditMismatches, $"{mode} pass gate: ineligible mismatched claims remain eligible for future audit");

        // A real capture provides completion evidence during this session. The same queued
        // maintenance paths should now be able to act on this column.
        sweep.ObserveCaptured(4, 4);
        c.True(finished.Contains(4, 4), $"{mode} pass gate: live capture promotes Pass 5");
        snow.BeginPriorityRound();
        now += 50;
        SweepCall(sweep, "TryWakeOneDormantRegion", now);
        c.True(engineLoads.SequenceEqual(new[] { preDone }),
            $"{mode} pass gate: the promoted column is now eligible as a snow canary");
        snow.Signal(0, 0, EnumLodSnowChange.Accumulating);
        for (int step = 0; step < 20 && snow.Pending > 0; step++)
        {
            now += 50;
            SweepCall(sweep, "StepRefresh");
        }
        c.True(engineLoads.SequenceEqual(new[] { preDone, preDone }),
            $"{mode} pass gate: weather refresh loads the promoted column only");
        audit.Add(new LodAuditedColumn(preDone, 2, 2));
        audit.Add(new LodAuditedColumn(unknown, 2, 2));
        SweepCall(sweep, "ApplyAuditResults");
        c.True(engineLoads.SequenceEqual(new[] { preDone, preDone, preDone }),
            $"{mode} pass gate: the audit can now recapture the promoted column");
    }

    static void PausedIndexHandoff(Check c, string dir)
    {
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, "world.vcdbs");
        var world = FlatWorld();
        var columns = Rectangle(14, 9).ToArray();
        long unfinished = LodColumnMap.Key(4, 4), nearSpawn = LodColumnMap.Key(5, 4);
        SavegameDecoderChecks.WriteWorld(save, world, columns, journal: "DELETE");
        using (var conn = SavegameDecoderChecks.OpenWritable(save))
            WriteColumn(conn, FlatWorld(pass: (EnumWorldGenPass)5), 4, 4);

        bool paused = false;
        int pausedEntityOrEngineReads = 0, onlinePlayerListsRead = 0, engineLoads = 0;
        var playerData = ServerWorldPlayerData.CreateNew("Paused handoff", "paused-index-player");
        EntityPlayer playerEntity = playerData.EntityPlayer;
        playerEntity.Pos.X = 30 * GlobalConstants.ChunkSize;
        playerEntity.Pos.Z = 7 * GlobalConstants.ChunkSize;
        var player = (ServerPlayer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ServerPlayer));
        typeof(ServerPlayer).GetField("worlddata", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(player, playerData);
        Action<float>? tick = null;
        var server = TestApi.CreateServer((method, args) =>
        {
            if (paused && (method.Name is "get_World" or "get_WorldManager" or "get_AllOnlinePlayers"))
                pausedEntityOrEngineReads++;
            switch (method.Name)
            {
                case "get_ElapsedMilliseconds": return 100_000L;
                case "get_DefaultSpawnPosition": return new EntityPos(4 * GlobalConstants.ChunkSize, 0, 4 * GlobalConstants.ChunkSize);
                case "get_AllOnlinePlayers": onlinePlayerListsRead++; return new IPlayer[] { player };
                case "RegisterGameTickListener": tick = (Action<float>)args[0]!; return 1L;
                case "TestMapChunkExists": ((Action<bool>)args[2]!)(false); break;
                case "LoadChunkColumnPriority": engineLoads++; break;
            }
            return null;
        });
        using var rig = new Rig(perSecond: 1);
        using var index = new LodSavegameIndex(new CaptureLogger(), save);
        var sweep = new LodSavegameSweep(server, new CaptureLogger(), 16, 0, null, (_, _) => { }, () => 0, index)
        {
            DirectImport = rig.Import,
        };
        sweep.Start();
        try
        {
            c.True(sweep.AwaitingSavegameIndex, "paused handoff: pause begins while the index is awaiting adoption");
            paused = true;
            var timeout = Stopwatch.StartNew();
            while (sweep.DirectAdmitted == 0 && timeout.ElapsedMilliseconds < 10_000)
            {
                sweep.StepPausedDirectImport();
                rig.Import.Tick();
                Thread.Sleep(2);
            }
            c.True(sweep.UsedSavegameIndex && !sweep.AwaitingSavegameIndex,
                "paused handoff: the paused pump consumes the finished index");
            c.Eq(1L, sweep.DirectAdmitted, "paused handoff: the paused pump starts direct import");
            var tickets = rig.TakeTickets();
            c.True(tickets.Count == 1 && LodColumnMap.Key(tickets[0].Cx, tickets[0].Cz) == nearSpawn,
                "paused handoff: cached spawn targets the closest eligible column and skips Pass 5");
            c.False(SweepField<LodColumnMap>(sweep, "finished").Contains(4, 4),
                "paused handoff: the index's pass proof is used while paused");
            c.True(SweepField<LodCaptureLedger>(sweep, "ledger").SavegamePrint(unfinished).HasValue,
                "paused handoff: even an unfinished column's fingerprint is adopted");
            c.Eq(0, pausedEntityOrEngineReads, "paused handoff: no entity or engine reads while paused");
            c.Eq(0, onlinePlayerListsRead, "paused handoff: no online player enumeration until resume");
            c.Eq(0, engineLoads, "paused handoff: no engine load requests while paused");

            paused = false;
            tick?.Invoke(0.05f);
            c.True(onlinePlayerListsRead > 0, "paused handoff: targets are read on the first unpaused tick");
            var order = SweepField<LodSweepOrder>(sweep, "loadOrder");
            var sortedFor = ((int Cx, int Cz)[])typeof(LodSweepOrder)
                .GetField("sortedFor", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(order)!;
            c.True(sortedFor.SequenceEqual(new[] { (30, 7) }),
                "paused handoff: the first unpaused tick initiates a resort around the live player");
            timeout.Restart();
            while (order.Sorts < 2 && timeout.ElapsedMilliseconds < 10_000)
            {
                tick?.Invoke(0.05f);
                Thread.Sleep(2);
            }
            rig.Now += 1_000;
            tick?.Invoke(0.05f);
            rig.Import.Tick();
            var resumed = rig.TakeTickets();
            c.True(resumed.Count == 1 && resumed[0].Cx == 8 && resumed[0].Cz == 4,
                "paused handoff: the next ticket comes from the player's nearest remaining section");
            c.Eq(0, engineLoads, "paused handoff: no engine loads are needed when resuming direct import");
        }
        finally
        {
            sweep.Stop();
        }
    }

    static void PausedRateBoostClampsOnResume(Check c)
    {
        c.Eq(256, LodDirectImport.PausedRateFor(64), "paused boost: default 64/s boosts to 256/s while paused");
        c.Eq(64, LodDirectImport.PausedRateFor(16), "paused boost: explicit 16/s throttle boosts proportionally to 64/s");
        c.Eq(512, LodDirectImport.PausedRateFor(512), "paused boost: live rates above 256/s stay unchanged");

        using var rig = new Rig(perSecond: 64, pausedPerSecond: LodDirectImport.PausedRateFor(64));
        int expectedPausedCap = LodTickAllowance.MaxPerTick(256, LodDirectImport.DirectImportBurstMilliseconds);
        int expectedLiveCap = LodTickAllowance.MaxPerTick(64, LodDirectImport.DirectImportBurstMilliseconds);

        // Drain the full paused burst cap (39 columns at 256/s over 150ms).
        int pausedBurst = 0;
        for (int i = 0; i < 50 && rig.Import.Check(i, 0, paused: true) == EnumDirectAdmit.Admit; i++)
        {
            rig.Import.Admit(i, 0, null, paused: true);
            pausedBurst++;
        }
        c.Eq(expectedPausedCap, pausedBurst, "paused boost: admits at the 256/s paused burst cap");

        // Refill while paused (admit 1 so 38 paused tokens remain), then immediately resume at the same tick:
        // leftover paused credit must clamp straight down to the 64/s live cap (10).
        rig.Now += 1_000;
        c.Eq(EnumDirectAdmit.Admit, rig.Import.Check(0, 1, paused: true), "paused boost: refilled after 1s");
        rig.Import.Admit(0, 1, null, paused: true);
        int liveBurst = 0;
        for (int i = 1; i < 50 && rig.Import.Check(i, 1, paused: false) == EnumDirectAdmit.Admit; i++)
        {
            rig.Import.Admit(i, 1, null, paused: false);
            liveBurst++;
        }
        c.Eq(expectedLiveCap, liveBurst, "paused boost: resuming mid-burst clamps leftover paused credit to the 64/s live cap");
    }

    static void CompleteCoverageRule(Check c)
    {
        MethodInfo rule = typeof(LodDirectImportWorker).GetMethod("HasCompleteCoverage", BindingFlags.NonPublic | BindingFlags.Static)!;
        CaptureResult capture = Capture(3, 5, Rock, 40, EnumCaptureSource.DirectSavegameImport);
        try
        {
            int ox = LodWorldGenSections.ChunkColumnOffset(3), oz = LodWorldGenSections.ChunkColumnOffset(5);
            c.True((bool)rule.Invoke(null, new object[] { capture })!, "coverage: all 1,024 columns present is complete");
            for (int z = 0; z < LodWorldGenSections.ChunkBlocks; z++)
            for (int x = 0; x < LodWorldGenSections.ChunkBlocks; x++)
                if ((x + z) % 2 == 0) capture.RunsByColumn[LodSection.ColumnIndex(ox + x, oz + z)] = Array.Empty<ulong>();
            c.True((bool)rule.Invoke(null, new object[] { capture })!, "coverage: empty (all-air) columns count as present");
            int last = LodSection.ColumnIndex(ox + LodWorldGenSections.ChunkBlocks - 1, oz + LodWorldGenSections.ChunkBlocks - 1);
            capture.RunsByColumn[last] = null;
            c.False((bool)rule.Invoke(null, new object[] { capture })!, "coverage: one missing column of 1,024 is incomplete");
            capture.RunsByColumn[last] = Array.Empty<ulong>();
            capture.RunsByColumn[LodSection.ColumnIndex(ox, oz)] = null;
            c.False((bool)rule.Invoke(null, new object[] { capture })!, "coverage: so is a missing first column");
        }
        finally
        {
            LodMeshArrays.ReturnColumnBatch(capture.RunsByColumn);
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

        public Rig(EnumDirectImportMode mode = EnumDirectImportMode.Enabled, bool allowFrontier = false,
            int perSecond = 256, int chunksY = 8, int pausedPerSecond = 0)
        {
            Ownership.Reset(1);
            Host = new FakeHost(Pipeline);
            var reader = new LodSavegameImportReader(new CaptureLogger(), Path.Combine(Path.GetTempPath(), "no-such-world.vcdbs"));
            Worker = new LodDirectImportWorker(reader, Tables(chunksY), Ownership, mode == EnumDirectImportMode.Shadow, startThread: false);
            Import = new LodDirectImport(mode, Host, Worker, Ownership, new CaptureLogger(), chunksY, perSecond, 128L << 20,
                () => Now, allowFrontier, pausedPerSecond);
        }

        public List<LodDirectImportTicket> TakeTickets()
        {
            var list = new List<LodDirectImportTicket>();
            while (Worker.TryTakeTicketForChecks(out LodDirectImportTicket t)) list.Add(t);
            return list;
        }

        /// <summary>Answer a ticket as the worker would; returns the capture for an Ok answer.</summary>
        public CaptureResult? Complete(LodDirectImportTicket ticket, EnumDirectImportRead kind = EnumDirectImportRead.Ok,
            bool passFinished = true)
        {
            var result = new LodDirectImportResult { Ticket = ticket, Kind = kind, ReadMs = 1 };
            if (kind == EnumDirectImportRead.Ok)
            {
                result.Capture = Capture(ticket.Cx, ticket.Cz, Rock, 64, EnumCaptureSource.DirectSavegameImport);
                result.Fingerprint = Fingerprint(ticket.Cx, ticket.Cz);
                result.FingerprintValid = true;
                result.PassFinished = passFinished;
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
        public Action<long>? OnEnsureResident;
        public long PendingSave, Backlog;
        public long WorldEpoch => Epoch;
        public bool IsColumnResident(int cx, int cz) => Resident.Contains((cx, cz));
        public bool IsColumnQueued(int cx, int cz) => Queued.Contains((cx, cz));
        public bool IsClaimedByWorldGen(int cx, int cz) => WorldGen.Contains((cx, cz));
        public bool EnsureSectionResident(long key)
        {
            OnEnsureResident?.Invoke(key);
            return !Reloading.Contains(key);
        }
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
            int maxChunkRowBytes = LodSavegameImportReader.DefaultMaxChunkRowBytes,
            bool allowFrontier = false, Func<long>? clock = null, bool startThread = true, int perSecond = 256)
        {
            Directory.CreateDirectory(cacheDir);
            LodPipeline pipeline = OpenPipeline(TestApi.Create(cacheDir));
            var reader = new LodSavegameImportReader(new CaptureLogger(), save, busyTimeoutSeconds: busyTimeoutSeconds)
            {
                MaxChunkRowBytes = maxChunkRowBytes,
            };
            var worker = new LodDirectImportWorker(reader, Tables(chunksY), pipeline.LiveOwnership,
                mode == EnumDirectImportMode.Shadow, startThread);
            var host = new LodPipelineDirectImportHost(pipeline, (_, _) => false, (_, _) => false);
            var import = new LodDirectImport(mode, host, worker, pipeline.LiveOwnership, new CaptureLogger(), chunksY,
                perSecond, 128L << 20, clock, allowFrontier);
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

    /// <summary>Runs the real sweep listener, index, decoder and storage without an engine process.</summary>
    sealed class FrontierSweepFixture : IDisposable
    {
        public readonly CaptureLogger Log = new();
        public readonly List<long> EngineLoads = new(), AbsenceProbes = new(), Reads = new(), Forgotten = new();
        public readonly LodSavegameIndex Index;
        public readonly LodSavegameSweep Sweep;
        public readonly Session Session;
        public long Now = 100_000, DirectNow = 100_000;
        public bool AdvanceDirectClock = true;
        public Action<LodDirectImportTicket>? BeforeRead;
        public Action<float>? SweepTick;

        public FrontierSweepFixture(string cache, string save, int chunksY, IEnumerable<(int Cx, int Cz)> columns,
            bool allowFrontier = true, EnumDirectImportMode mode = EnumDirectImportMode.Enabled,
            Dictionary<long, ulong>? captured = null, int auditRate = 0, int directRate = 256,
            int maxChunkRowBytes = LodSavegameImportReader.DefaultMaxChunkRowBytes)
        {
            Session = Session.Open(cache, save, chunksY, mode, maxChunkRowBytes: maxChunkRowBytes,
                allowFrontier: allowFrontier, clock: () => DirectNow, startThread: false, perSecond: directRate);
            Index = new LodSavegameIndex(Log, save);
            Index.SetWorldHeight(chunksY);
            var present = columns.Select(p => LodColumnMap.Key(p.Cx, p.Cz)).ToHashSet();
            ICoreServerAPI api = TestApi.CreateServer((method, args) =>
            {
                switch (method.Name)
                {
                    case "get_ElapsedMilliseconds": return Now;
                    case "get_AllOnlinePlayers": return Array.Empty<IPlayer>();
                    case "get_DefaultSpawnPosition": return new EntityPos();
                    case "RegisterGameTickListener": SweepTick = (Action<float>)args[0]!; return 1L;
                    case "UnregisterGameTickListener": SweepTick = null; break;
                    case "EnqueueMainThreadTask": ((Action)args[0]!)(); break;
                    case "LoadChunkColumnPriority": EngineLoads.Add(LodColumnMap.Key((int)args[0]!, (int)args[1]!)); break;
                    case "TestMapChunkExists":
                        long key = LodColumnMap.Key((int)args[0]!, (int)args[1]!);
                        AbsenceProbes.Add(key);
                        ((Action<bool>)args[2]!)(present.Contains(key));
                        break;
                }
                return null;
            });
            Sweep = new LodSavegameSweep(api, Log, 256, 0, null, (_, _) => { }, () => 0, Index,
                captured ?? Session.Pipeline.LoadColumnFingerprints(), (_, _) => false,
                Session.Pipeline.RememberColumnFingerprint, (cx, cz) =>
                {
                    Forgotten.Add(LodColumnMap.Key(cx, cz));
                    Session.Pipeline.ForgetColumnFingerprint(cx, cz);
                }, auditPerSecond: auditRate)
            { DirectImport = Session.Import };
            Sweep.Start();
        }

        public void RunUntil(Check c, Func<bool> done, string what)
        {
            var timeout = Stopwatch.StartNew();
            while (!done() && timeout.ElapsedMilliseconds < 15_000)
            {
                Now += 50;
                if (AdvanceDirectClock) DirectNow += 50;
                Session.Import.Tick();
                while (Session.Worker.TryTakeTicketForChecks(out LodDirectImportTicket ticket))
                {
                    Reads.Add(LodColumnMap.Key(ticket.Cx, ticket.Cz));
                    BeforeRead?.Invoke(ticket);
                    Session.Worker.PublishForChecks(Session.Worker.Process(ticket));
                }
                if (Session.Pipeline.StagedClaimCount > 0) Session.Pipeline.RequestPersistenceCheckpoint();
                Session.Pipeline.Tick();
                Session.Pipeline.StorageThread?.CommitPendingSaves();
                SweepTick?.Invoke(0.05f);
                Thread.Sleep(2);
            }
            c.True(done(), what + " | " + Sweep.Status);
        }

        public void Dispose()
        {
            Sweep.Stop();
            Index.Dispose();
            Session.Close();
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
        ReadOnlySpan<ulong> runs = section.ColumnRuns(LodSection.ColumnIndex(x, z));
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
        System.Func<MethodInfo, object?[], object?>? intercept;
        static readonly List<Block> Registry = MakeRegistry();

        static List<Block> MakeRegistry()
        {
            var list = new List<Block>();
            for (int i = 0; i < Blocks; i++)
                list.Add(new Block { BlockId = i, Code = new AssetLocation("game", i == 0 ? "air" : "testblock-" + i) });
            return list;
        }

        public static ICoreAPI Create(string? dataRoot) => (ICoreAPI)Make(typeof(ICoreAPI), dataRoot);

        public static ICoreServerAPI CreateServer(System.Func<MethodInfo, object?[], object?>? intercept = null) =>
            (ICoreServerAPI)Make(typeof(ICoreServerAPI), null, intercept);

        public static IWorldAccessor World() => (IWorldAccessor)Make(typeof(IWorldAccessor), null);

        static object Make(Type type, string? dataRoot, System.Func<MethodInfo, object?[], object?>? intercept = null)
        {
            MethodInfo create = typeof(DispatchProxy).GetMethods()
                .First(m => m.Name == nameof(DispatchProxy.Create) && m.IsGenericMethodDefinition)
                .MakeGenericMethod(type, typeof(TestApi));
            object proxy = create.Invoke(null, null)!;
            ((TestApi)proxy).dataRoot = dataRoot;
            ((TestApi)proxy).intercept = intercept;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method != null && intercept?.Invoke(method, args ?? Array.Empty<object?>()) is { } value)
                return value;
            Type? result = method?.ReturnType;
            switch (method?.Name)
            {
                case "GetOrCreateDataPath":
                    string path = Path.Combine(dataRoot ?? Path.GetTempPath(), (string)args![0]!);
                    Directory.CreateDirectory(path);
                    return path;
                case "get_SavegameIdentifier": return "direct-import-check";
                case "GetMapRegion":
                case "GetMapChunk": return null;
                case "get_Blocks": return Registry;
                case "GetBlock" when args?.Length == 1 && args[0] is int id:
                    return id >= 0 && id < Registry.Count ? Registry[id] : null;
                case "GetBlock" when args?.Length == 1 && args[0] is AssetLocation code:
                    return Registry.FirstOrDefault(b => b.Code.Equals(code));
                case "get_Side": return EnumAppSide.Server;
            }
            if (result == null || result == typeof(void)) return null;
            if (result.IsInterface) return Make(result, dataRoot, intercept);
            return result.IsValueType ? Activator.CreateInstance(result) : null;
        }
    }
}
