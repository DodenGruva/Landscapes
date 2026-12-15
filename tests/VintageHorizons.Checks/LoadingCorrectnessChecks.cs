namespace VintageHorizons.Checks;

/// <summary>
/// Step 0 of the terrain loading plan: three correctness fixes in how sections load and mesh.
///
/// 1. A neighbour that lands (or fails to load) while a mesh is being built must still owe that
///    mesh one seam repair: the arrival found nothing recorded yet, so publication re-checks.
/// 2. A mesh build that throws must come back as a terminal outcome so the in-flight slot is
///    released, with a bounded retry per input; an old completion must never release a newer job.
/// 3. A background read that loses to a live section must not credit or dirty its palette repair.
///
/// The renderer needs a game client to construct, so its rules are exercised through the
/// internal static helpers it calls, and the call sites are pinned by a source check.
/// </summary>
public static class LoadingCorrectnessChecks
{
    const byte W = 1 << 0, E = 1 << 1, N = 1 << 2, S = 1 << 3;

    public static void Run(Check c)
    {
        NeighbourArrivesWhileBuilding(c);
        NeighbourArrivesAfterPublication(c);
        OlderRecordAndArrivalRepairOnce(c);
        NeighbourFailsWhileBuilding(c);
        ReplacementClearsTracking(c);
        WorkerPublishesTerminalFailure(c);
        FailureRetriesThenHalts(c);
        FailureAfterNewerRevision(c);
        EditPruneReturnUnhalts(c);
        SnapshotDeferralKeepsRetryCap(c);
        EditWhileRetryQueuedRefreshesBudget(c);
        HaltedMarkerWiring(c);
        OldCompletionCannotReleaseNewerJob(c);
        InstallLoadedReportsAdoption(c);
        RepairCreditedOnlyWhenAdopted(c);
        RendererWiring(c);
    }

    static readonly long A = LodWorld.SectionKey(0, 5, 5);
    static long West => LodWorld.NeighborKey(A, -1, 0);
    static long East => LodWorld.NeighborKey(A, 1, 0);
    static long North => LodWorld.NeighborKey(A, 0, -1);

    /// <summary>A world plus the renderer's seam record, wired the way the renderer wires them.</summary>
    sealed class SeamRig
    {
        public readonly LodWorld World = new();
        public readonly Dictionary<long, byte> Record = new();
        public int Repairs;

        public SeamRig(params long[] storedButAbsent)
        {
            foreach (long key in storedButAbsent) World.HasDataSet.Add(key);
            World.SectionBecameResident = key =>
                Repairs += LodTerrainRenderer.QueueSeamRepairsForArrival(Record, key, World.RenderDirty);
        }

        public void Publish(long key, byte assumed) =>
            Repairs += LodTerrainRenderer.RecordPublishedSeamGuesses(Record, key, assumed, World);

        /// <summary>The invariant: every stored side names a neighbour still absent with data.</summary>
        public bool InvariantHolds()
        {
            foreach ((long key, byte sides) in Record)
            {
                if (sides == 0 || (sides & ~0x0F) != 0) return false;
                for (int d = 0; d < 4; d++)
                {
                    if ((sides & (1 << d)) == 0) continue;
                    long nk = LodWorld.NeighborKey(key, d == 0 ? -1 : d == 1 ? 1 : 0, d == 2 ? -1 : d == 3 ? 1 : 0);
                    if (World.Sections.ContainsKey(nk) || World.LoadFailed.Contains(nk)
                        || !World.HasDataSet.Contains(nk)) return false;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// The race the fix exists for: A is scheduled guessing at its east side, B lands while A
    /// builds, then A publishes. Before, A kept the east bit and nothing ever repaired it.
    /// </summary>
    static void NeighbourArrivesWhileBuilding(Check c)
    {
        var rig = new SeamRig(East, West);
        byte assumed = W | E; // decided at scheduling, both absent then

        rig.World.InstallLoaded(East, new LodSection()); // lands mid-build
        c.Eq(0, rig.Repairs, "arrival during the build finds nothing recorded for A yet");

        rig.Publish(A, assumed);
        c.Eq(1, rig.Repairs, "publication queues exactly one repair for the side resolved in flight");
        c.True(rig.World.RenderDirty.Contains(A), "and A is dirty for that repair");
        c.Eq(W, rig.Record.GetValueOrDefault(A), "only the still-absent west guess is recorded");
        c.True(rig.InvariantHolds(), "no recorded side names a resident neighbour");

        // The repair mesh is built with B resident and guesses only west.
        rig.World.RenderDirty.Remove(A);
        rig.Publish(A, W);
        c.Eq(1, rig.Repairs, "the repair's own publication queues nothing further");
        c.False(rig.World.RenderDirty.Contains(A), "and leaves A clean");

        // Every guess resolved in flight: record removed, still one repair.
        var all = new SeamRig(East);
        all.World.InstallLoaded(East, new LodSection());
        all.Publish(A, E);
        c.False(all.Record.ContainsKey(A), "a mesh whose only guess resolved leaves no record");
        c.Eq(1, all.Repairs, "and owes one repair");
    }

    /// <summary>The established path still works, and an arrival repairs once, not per arrival.</summary>
    static void NeighbourArrivesAfterPublication(Check c)
    {
        var rig = new SeamRig(East);
        rig.Publish(A, E);
        c.Eq(0, rig.Repairs, "publishing with the neighbour still absent owes nothing yet");
        c.Eq(E, rig.Record.GetValueOrDefault(A), "and records the east guess");
        c.False(rig.World.RenderDirty.Contains(A), "and does not dirty A");

        rig.World.InstallLoaded(East, new LodSection());
        c.Eq(1, rig.Repairs, "the arrival queues one repair");
        c.True(rig.World.RenderDirty.Contains(A), "for A");
        c.False(rig.Record.ContainsKey(A), "and hands the obligation over by clearing the bit");
        long revision = rig.World.RenderDirty.Revision(A);

        // Evicted and reloaded: nothing recorded, nothing owed.
        rig.World.Sections.Remove(East);
        rig.World.InstallLoaded(East, new LodSection());
        c.Eq(1, rig.Repairs, "a second arrival of the same neighbour does not repair twice");
        c.Eq(revision, rig.World.RenderDirty.Revision(A), "and does not advance A's obligation");

        // The repair publishes with nothing guessed.
        rig.Publish(A, 0);
        c.Eq(1, rig.Repairs, "the repair mesh publishes cleanly");
        c.True(rig.InvariantHolds(), "invariant holds after the repair");
    }

    /// <summary>
    /// A live A already carried the east bit when a replacement was scheduled. The arrival
    /// repairs through the record (making the in-flight result stale, so it never publishes),
    /// and the fresh repair publishes with B resident: one repair in all.
    /// </summary>
    static void OlderRecordAndArrivalRepairOnce(Check c)
    {
        var rig = new SeamRig(East);
        rig.Publish(A, E); // live mesh
        long scheduled = rig.World.RenderDirty.Revision(A); // replacement snapshot taken here

        rig.World.InstallLoaded(East, new LodSection());
        c.Eq(1, rig.Repairs, "the arrival repairs the live mesh's guess");
        c.True(rig.World.RenderDirty.Revision(A) != scheduled,
            "which makes the in-flight replacement stale, so it is rejected unpublished");

        rig.World.RenderDirty.Remove(A);
        rig.Publish(A, 0); // the fresh repair sees B resident
        c.Eq(1, rig.Repairs, "the whole sequence costs one repair");
        c.True(rig.InvariantHolds(), "and leaves the invariant intact");
    }

    /// <summary>A read that came back empty resolves the guess just as an arrival does.</summary>
    static void NeighbourFailsWhileBuilding(Check c)
    {
        var rig = new SeamRig(East, North);
        rig.World.LoadsInFlight.Add(East);
        rig.World.InstallLoaded(East, null); // failed mid-build
        c.True(rig.World.LoadFailed.Contains(East), "setup: east failed to load");
        c.Eq(0, rig.Repairs, "a failed read raises no arrival");

        rig.Publish(A, E | N);
        c.Eq(1, rig.Repairs, "publication repairs the failed side once");
        c.Eq(N, rig.Record.GetValueOrDefault(A), "keeping only the still-pending north guess");
        c.True(rig.InvariantHolds(), "no recorded side names a failed neighbour");

        // Data withdrawn for a neighbour (no HasDataSet) is resolved the same way.
        var lost = new SeamRig(West);
        lost.World.HasDataSet.Remove(West);
        lost.Publish(A, W);
        c.Eq(1, lost.Repairs, "a guessed neighbour that no longer has data owes one repair");
        c.False(lost.Record.ContainsKey(A), "and leaves no record");
    }

    static void ReplacementClearsTracking(Check c)
    {
        var rig = new SeamRig(East, West);
        rig.Publish(A, W | E);
        c.Eq((byte)(W | E), rig.Record.GetValueOrDefault(A), "setup: A records two guesses");

        rig.Publish(A, 0);
        c.False(rig.Record.ContainsKey(A), "a replacement that guessed nothing removes A's record");
        c.Eq(0, rig.Repairs, "and owes nothing, since nothing was resolved");

        rig.Publish(A, E);
        rig.Publish(A, W);
        c.Eq(W, rig.Record.GetValueOrDefault(A),
            "a replacement's record replaces, never merges with, the previous one");
        c.Eq(0, rig.Repairs, "and a dropped guess whose neighbour is still absent is not a repair");

        // Removal and reset are pinned in RendererWiring.
        int before = rig.Repairs;
        rig.World.InstallLoaded(East, new LodSection());
        c.Eq(before, rig.Repairs, "the replaced mesh's old east guess is not repaired again");
    }

    /// <summary>A thrown build publishes one terminal outcome carrying the job's identity.</summary>
    static void WorkerPublishesTerminalFailure(Check c)
    {
        var worker = new LodWorker();
        try
        {
            var job = new MeshJob
            {
                WorldEpoch = 7,
                Key = A,
                JobId = 42,
                ContentRevision = 3,
                RenderRevision = 5,
                TextureModeRevision = 9,
                AssumedCoveredSides = E,
                Self = SectionSnapshot.Of(Fixtures.SolidSection(), includeTextureSlots: false),
                Neighbors = new SectionSnapshot?[8],
            };

            worker.ProcessMeshJob(job, _ => throw new InvalidOperationException("mesher fixture failure"));
            c.Eq(1, worker.MeshErrors, "the error is still counted");
            c.True(worker.FirstMeshError?.Contains("mesher fixture failure") == true,
                "and the first error is still kept for the log");
            c.Eq(1, worker.MeshResults.Count, "exactly one result is published for the failed job");
            worker.MeshResults.TryDequeue(out MeshResult? failed);
            c.True(failed != null && failed.Failed, "and it is a terminal failure");
            c.Eq((7L, A, 42L, 3L, 5L, 9L),
                (failed!.WorldEpoch, failed.Key, failed.JobId, failed.ContentRevision,
                    failed.RenderRevision, failed.TextureModeRevision),
                "carrying the job's epoch, key, id and revisions");
            c.True(!failed.ArraysPooled && failed.Xyz.Length == 0 && failed.Indices.Length == 0
                && failed.VertexCount == 0 && failed.IndexCount == 0 && failed.WaterIndexCount == 0,
                "with empty unpooled geometry");
            failed.ReturnPooledArrays();
            c.True(failed.Xyz.Length == 0, "returning its arrays is a safe no-op");

            worker.ProcessMeshJob(job, j => LodMesher.BuildMesh(j));
            worker.MeshResults.TryDequeue(out MeshResult? built);
            c.True(built != null && !built.Failed && built.JobId == 42 && built.Key == A,
                "a successful build carries the job id and is not failed");
            c.Eq(1, worker.MeshErrors, "and counts no error");
        }
        finally
        {
            worker.Dispose();
        }
    }

    /// <summary>The renderer's scheduling and completion, reduced to its bookkeeping.</summary>
    sealed class JobRig
    {
        public readonly LodRenderDirtySet Dirty = new();
        public readonly Dictionary<long, long> InFlight = new();
        public readonly Dictionary<long, (long InputRevision, int Attempts)> Retries = new();
        long nextId;

        /// <summary>TryTake removes the obligation; the job snapshots its revision.</summary>
        public (long JobId, long Revision) Schedule(long key)
        {
            Dirty.Remove(key);
            long id = ++nextId;
            InFlight[key] = id;
            return (id, Dirty.Revision(key));
        }

        public LodTerrainRenderer.MeshBuildFailureOutcome? Fail(long key, (long JobId, long Revision) job)
        {
            if (!LodTerrainRenderer.TryReleaseMeshJob(InFlight, key, job.JobId)) return null;
            return LodTerrainRenderer.HandleMeshBuildFailure(key, job.Revision, Dirty, Retries);
        }
    }

    static void FailureRetriesThenHalts(Check c)
    {
        var rig = new JobRig();
        rig.Dirty.Add(A);
        int builds = 0;
        LodTerrainRenderer.MeshBuildFailureOutcome? outcome = null;
        while (rig.Dirty.Contains(A) && builds < 20)
        {
            var job = rig.Schedule(A);
            builds++;
            outcome = rig.Fail(A, job);
            c.False(rig.InFlight.ContainsKey(A), $"failure {builds} releases the in-flight slot");
        }

        c.Eq(LodTerrainRenderer.MaxMeshBuildFailureRetries + 1, builds,
            "a build that keeps throwing runs once plus the bounded retries");
        c.Eq(LodTerrainRenderer.MeshBuildFailureOutcome.HaltedNow, outcome,
            "and the last failure halts, which the renderer logs once");
        c.False(rig.Dirty.Contains(A), "a halted key is not queued again, so nothing spins");
        c.True(LodTerrainRenderer.MeshBuildHalted(rig.Retries, A, rig.Dirty.InputRevision(A)),
            "and is marked halted, which the radial planner treats as terminal");

        // A real change advances the revision and earns a fresh budget.
        rig.Dirty.Add(A);
        var edited = rig.Schedule(A);
        c.Eq(LodTerrainRenderer.MeshBuildFailureOutcome.Retried, rig.Fail(A, edited),
            "a failure on new input retries");
        c.False(LodTerrainRenderer.MeshBuildHalted(rig.Retries, A, rig.Dirty.InputRevision(A)),
            "and is no longer halted");
        c.Eq(1, rig.Retries[A].Attempts, "its count starts again");

        // The renderer clears the entry on a successful publication (pinned in RendererWiring).
        var retry = rig.Schedule(A);
        c.True(LodTerrainRenderer.TryReleaseMeshJob(rig.InFlight, A, retry.JobId),
            "a successful retry releases its own slot");
        c.Eq(edited.Revision, retry.Revision, "a retry carries the same render revision as the failed build");
        c.Eq(rig.Dirty.InputRevision(A), rig.Retries[A].InputRevision,
            "and the chain is tracked by the input revision it was built from");
    }

    static void EditPruneReturnUnhalts(Check c)
    {
        var rig = new JobRig();
        rig.Dirty.Add(A);
        LodTerrainRenderer.MeshBuildFailureOutcome? outcome = null;
        while (rig.Dirty.Contains(A))
            outcome = rig.Fail(A, rig.Schedule(A));
        c.Eq(LodTerrainRenderer.MeshBuildFailureOutcome.HaltedNow, outcome, "the key halts first");
        c.True(LodTerrainRenderer.MeshBuildHalted(rig.Retries, A, rig.Dirty.InputRevision(A)),
            "and reads as halted at its current input");

        rig.Dirty.Add(A);    // a real edit
        rig.Dirty.Remove(A); // pruned before it could build (keep() said no)
        c.False(LodTerrainRenderer.MeshBuildHalted(rig.Retries, A, rig.Dirty.InputRevision(A)),
            "an edit that is then pruned still lifts the halt, so a returning section is not stuck");
    }

    static void SnapshotDeferralKeepsRetryCap(Check c)
    {
        var rig = new JobRig();
        rig.Dirty.Add(A);
        long revision = rig.Dirty.Revision(A);
        long input = rig.Dirty.InputRevision(A);
        int builds = 0;
        LodTerrainRenderer.MeshBuildFailureOutcome? outcome = null;
        while (rig.Dirty.Contains(A) && builds < 20)
        {
            // TryTake hands the obligation over, the frame's snapshot budget is spent, and the
            // scheduler restores it before the job really starts.
            rig.Dirty.Remove(A);
            rig.Dirty.Restore(A);
            outcome = rig.Fail(A, rig.Schedule(A));
            builds++;
        }

        c.Eq(LodTerrainRenderer.MaxMeshBuildFailureRetries + 1, builds,
            "budget deferral between retries does not reset the attempt count");
        c.Eq(LodTerrainRenderer.MeshBuildFailureOutcome.HaltedNow, outcome, "the cap still halts the key");
        c.Eq(revision, rig.Dirty.Revision(A), "deferral and retries never advance the render revision");
        c.Eq(input, rig.Dirty.InputRevision(A), "nor the input revision");
        c.True(LodTerrainRenderer.MeshBuildHalted(rig.Retries, A, rig.Dirty.InputRevision(A)),
            "so the halt marker is still valid");
    }

    static void EditWhileRetryQueuedRefreshesBudget(Check c)
    {
        var rig = new JobRig();
        rig.Dirty.Add(A);
        for (int i = 0; i < 2; i++)
            c.Eq(LodTerrainRenderer.MeshBuildFailureOutcome.Retried, rig.Fail(A, rig.Schedule(A)),
                $"failure {i + 1} queues a retry");
        c.True(rig.Dirty.Contains(A), "the third attempt is queued");
        c.Eq(2, rig.Retries[A].Attempts, "after two spent retries");

        long revision = rig.Dirty.Revision(A);
        long input = rig.Dirty.InputRevision(A);
        c.False(rig.Dirty.Add(A), "a real edit coalesces onto the queued retry");
        c.Eq(revision, rig.Dirty.Revision(A), "so the render revision stays unchanged");
        c.Eq(input + 1, rig.Dirty.InputRevision(A), "but the input revision advances");

        c.Eq(LodTerrainRenderer.MeshBuildFailureOutcome.Retried, rig.Fail(A, rig.Schedule(A)),
            "the next failure retries instead of halting");
        c.Eq(1, rig.Retries[A].Attempts, "and starts a fresh budget at attempt 1");
    }

    static void HaltedMarkerWiring(Check c)
    {
        string renderer = Source("Render", "LodTerrainRenderer.cs");
        string schedule = Body(renderer, "void ScheduleMeshJobs()");
        c.True(schedule.Contains("RenderDirty.Restore(best)", StringComparison.Ordinal)
            && !schedule.Contains("RenderDirty.Add(best)", StringComparison.Ordinal),
            "snapshot-budget deferral restores the obligation without advancing revisions");

        int terminalAt = renderer.IndexOf("bool RadialDemandTerminal(long key)", StringComparison.Ordinal);
        int terminalEnd = renderer.IndexOf("void PlanRadialDemand()", terminalAt, StringComparison.Ordinal);
        c.True(terminalAt >= 0 && terminalEnd > terminalAt
            && renderer.Substring(terminalAt, terminalEnd - terminalAt).Contains(
                "MeshBuildHalted(meshBuildFailureRetries, key, world.RenderDirty.InputRevision(key))",
                StringComparison.Ordinal),
            "the radial planner judges a halt against the key's current input revision");

        string upload = Body(renderer, "void UploadFinishedMeshes()");
        int halted = upload.IndexOf("outcome == MeshBuildFailureOutcome.HaltedNow", StringComparison.Ordinal);
        int queued = upload.IndexOf("QueueMeshEvictionCheck(result.Key)", halted < 0 ? 0 : halted, StringComparison.Ordinal);
        int next = upload.IndexOf("result.ReturnPooledArrays();", halted < 0 ? 0 : halted, StringComparison.Ordinal);
        c.True(halted >= 0 && queued > halted && queued < next
            && upload.Substring(halted, next - halted).Contains(
                "lastResidencyMs[result.Key] = Environment.TickCount64;", StringComparison.Ordinal),
            "a fresh halt stamps its residency and queues an eviction check so the marker can age out");

        string evict = Body(renderer, "void EvictStaleMeshes()");
        int marker = evict.IndexOf("bool hasMarker", StringComparison.Ordinal);
        int markerEnd = evict.IndexOf(';', marker < 0 ? 0 : marker);
        c.True(marker >= 0 && markerEnd > marker
            && evict.Substring(marker, markerEnd - marker).Contains("MeshBuildHalted(", StringComparison.Ordinal),
            "eviction counts a halted key as a marker");
    }

    static void FailureAfterNewerRevision(Check c)
    {
        var rig = new JobRig();
        rig.Dirty.Add(A);
        var job = rig.Schedule(A);
        rig.Retries[A] = (job.Revision, 2); // two retries already spent on the old input

        rig.Dirty.Add(A); // an edit lands while the job builds
        long newer = rig.Dirty.Revision(A);
        c.Eq(LodTerrainRenderer.MeshBuildFailureOutcome.Superseded, rig.Fail(A, job),
            "a failure of superseded input is not counted against the new one");
        c.True(rig.Dirty.Contains(A), "the newer obligation stays queued");
        c.Eq(newer, rig.Dirty.Revision(A), "without being re-identified");
        c.False(rig.Retries.ContainsKey(A), "and the retry count is reset");

        // A newer revision whose key somehow is not queued is queued again, not dropped.
        var rig2 = new JobRig();
        rig2.Dirty.Add(A);
        var job2 = rig2.Schedule(A);
        rig2.Dirty.Add(A);
        rig2.Dirty.Remove(A);
        c.Eq(LodTerrainRenderer.MeshBuildFailureOutcome.Superseded, rig2.Fail(A, job2),
            "superseded with the newer obligation missing");
        c.True(rig2.Dirty.Contains(A), "is re-queued rather than stranded");
    }

    static void OldCompletionCannotReleaseNewerJob(Check c)
    {
        var inFlight = new Dictionary<long, long> { [A] = 11 };
        c.False(LodTerrainRenderer.TryReleaseMeshJob(inFlight, A, 10),
            "an older job's completion is refused");
        c.Eq(11L, inFlight.GetValueOrDefault(A), "and the newer job keeps its slot");
        c.False(LodTerrainRenderer.TryReleaseMeshJob(inFlight, East, 11),
            "a key with nothing in flight releases nothing");
        c.True(LodTerrainRenderer.TryReleaseMeshJob(inFlight, A, 11), "the holder releases its slot");
        c.False(inFlight.ContainsKey(A), "which is then free");
        c.False(LodTerrainRenderer.TryReleaseMeshJob(inFlight, A, 11),
            "and a duplicate completion cannot release it twice");

        // An old failure cannot drive the retry state of the newer job either.
        var rig = new JobRig();
        rig.Dirty.Add(A);
        var old = rig.Schedule(A);
        rig.InFlight[A] = old.JobId + 100; // a newer scheduling holds the slot
        c.Eq(null, rig.Fail(A, old), "a stale failure is discarded before any retry decision");
        c.False(rig.Retries.ContainsKey(A), "and records no attempt");
    }

    static void InstallLoadedReportsAdoption(Check c)
    {
        var world = new LodWorld();
        var section = new LodSection();
        c.True(world.InstallLoaded(A, section), "a fresh read is adopted");
        c.True(ReferenceEquals(section, world.Sections[A]), "and installed");

        c.False(world.InstallLoaded(East, null), "a failed read is not adopted");
        c.True(world.LoadFailed.Contains(East), "and is remembered as failed");

        LodSection live = world.GetOrCreateSection(North);
        c.False(world.InstallLoaded(North, new LodSection()), "a read losing to a live section is not adopted");
        c.True(ReferenceEquals(live, world.Sections[North]), "and the live section survives");
    }

    static void RepairCreditedOnlyWhenAdopted(Check c)
    {
        var world = new LodWorld();
        LodSection live = world.GetOrCreateSection(A);
        long calls = world.MarkChangedCalls;
        long revision = world.ContentRevision(A);
        c.Eq(0, LodPipeline.AdoptLoadedSection(world, A, new LodSection(), repaired: 4),
            "a repaired copy that lost to a live section credits no repair");
        c.Eq(calls, world.MarkChangedCalls, "and marks nothing changed");
        c.Eq(revision, world.ContentRevision(A), "so the live section's content revision is untouched");
        c.True(ReferenceEquals(live, world.Sections[A]), "and the live section is kept");

        c.Eq(4, LodPipeline.AdoptLoadedSection(world, East, new LodSection(), repaired: 4),
            "an adopted repaired copy credits its repairs");
        c.Eq(calls + 1, world.MarkChangedCalls, "and is marked changed once so it is written back");
        c.True(world.RenderDirty.Contains(East), "which also queues its mesh");

        long afterAdopt = world.MarkChangedCalls;
        c.Eq(0, LodPipeline.AdoptLoadedSection(world, West, new LodSection(), repaired: 0),
            "an adopted clean copy credits nothing");
        c.True(world.Sections.ContainsKey(West), "but is still installed");
        c.Eq(afterAdopt, world.MarkChangedCalls, "and is not marked changed");

        c.Eq(0, LodPipeline.AdoptLoadedSection(world, North, null, repaired: 0),
            "a failed read credits nothing");
        c.Eq(afterAdopt, world.MarkChangedCalls, "and marks nothing changed");
    }

    /// <summary>
    /// The instance paths that cannot run without a client, pinned by their source: they call
    /// the helpers above and clear per-key tracking on publication, removal and reset.
    /// </summary>
    static void RendererWiring(Check c)
    {
        string renderer = Source("Render", "LodTerrainRenderer.cs");
        string upload = Body(renderer, "void UploadFinishedMeshes()");
        string publish = Body(renderer, "void PublishLegacy(LodRenderPublication publication)");
        string remove = Body(renderer, "void RemoveMeshesLegacy(long worldEpoch, long key)");
        // ClearMeshes hands the reset to the render paths, which call back into this.
        string reset = Body(renderer, "void ClearMeshesLegacy(long worldEpoch)");
        string arrival = Body(renderer, "void OnSectionBecameResident(long key)");

        int epoch = upload.IndexOf("result.WorldEpoch != currentEpoch", StringComparison.Ordinal);
        int release = upload.IndexOf("TryReleaseMeshJob(meshJobInFlight, result.Key, result.JobId)", StringComparison.Ordinal);
        int failed = upload.IndexOf("if (result.Failed)", StringComparison.Ordinal);
        int stale = upload.IndexOf("result.RenderRevision != world.RenderDirty.Revision(result.Key)", StringComparison.Ordinal);
        int firstUpload = upload.IndexOf("Upload(result.WaterXyz", StringComparison.Ordinal);
        c.True(epoch >= 0 && epoch < release && release < failed && failed < stale && stale < firstUpload,
            "upload checks the epoch, then job ownership, then failure, before any GPU work");
        string failedBranch = upload.Substring(failed, stale - failed);
        c.True(failedBranch.Contains("HandleMeshBuildFailure(", StringComparison.Ordinal)
            && failedBranch.Contains("ReturnPooledArrays()", StringComparison.Ordinal)
            && failedBranch.Contains("continue;", StringComparison.Ordinal)
            && !failedBranch.Contains("TryPublish", StringComparison.Ordinal)
            && !failedBranch.Contains("RemoveMeshes", StringComparison.Ordinal),
            "a failed result decides its retry and leaves the live mesh alone");
        c.False(upload.Contains("meshJobInFlight.Remove(", StringComparison.Ordinal),
            "no upload path releases the slot without checking the job id");

        c.True(publish.Contains("RecordPublishedSeamGuesses(", StringComparison.Ordinal)
            && publish.Contains("SeamRepairsQueued +=", StringComparison.Ordinal),
            "publication re-checks its seam guesses");
        c.True(publish.Contains("meshBuildFailureRetries.Remove(key)", StringComparison.Ordinal),
            "a successful publication clears the failure retry count");
        c.True(remove.Contains("meshedWithoutNeighbor.Remove(key)", StringComparison.Ordinal)
            && remove.Contains("meshBuildFailureRetries.Remove(key)", StringComparison.Ordinal),
            "removing a section's meshes clears its seam record and retry count");
        c.True(reset.Contains("meshedWithoutNeighbor.Clear()", StringComparison.Ordinal)
            && reset.Contains("meshBuildFailureRetries.Clear()", StringComparison.Ordinal)
            && reset.Contains("meshJobInFlight.Clear()", StringComparison.Ordinal),
            "a world reset clears seam records, retry counts and in-flight jobs");
        c.True(arrival.Contains("QueueSeamRepairsForArrival(", StringComparison.Ordinal),
            "arrivals use the same repair helper the checks exercise");
        c.True(renderer.Contains("JobId = jobId,", StringComparison.Ordinal)
            && renderer.Contains("meshJobInFlight[best] = jobId;", StringComparison.Ordinal),
            "scheduling records the id it gives the job");

        string pipeline = Source("Lod", "LodPipeline.cs");
        string install = Body(pipeline, "void InstallLoadedSections(LodPipelineTickBudgets budgets)");
        c.True(install.Contains("AdoptLoadedSection(World, result.Key, result.Section, repaired)", StringComparison.Ordinal)
            && !install.Contains("World.MarkChanged(", StringComparison.Ordinal),
            "background installs credit and dirty repairs only through the adoption gate");

        string worker = Source("Lod", "LodWorker.cs");
        string loop = Body(worker, "void MeshLoop()");
        c.True(loop.Contains("ProcessMeshJob(job, BuildPooledMesh)", StringComparison.Ordinal),
            "the mesh threads go through the checked failure path");
    }

    static string Source(params string[] parts) => File.ReadAllText(Path.Combine(
        new[] { GameAssemblies.RepoRoot, "VintageHorizons", "src" }.Concat(parts).ToArray()));

    /// <summary>The brace-balanced body following <paramref name="signature"/>.</summary>
    static string Body(string source, string signature)
    {
        int at = source.IndexOf(signature, StringComparison.Ordinal);
        if (at < 0) return "";
        int open = source.IndexOf('{', at);
        int depth = 0;
        for (int i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0) return source.Substring(open, i - open + 1);
        }
        return "";
    }
}
