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
        MeshWorkerCountAndPendingCap(c);
        WorkerPublishesTerminalFailure(c);
        WorkerAccountsForQueuedAndLateMeshes(c);
        CooperativeCancellationAccounting(c);
        EightWorkerSaturatedCancellation(c);
        EightWorkerShutdownWithPendingMeshes(c);
        SoftDeferredReadyOvertakeAndSideWait(c);
        MixedUploadAllowances(c);
        UploadCountTimeAndByteCeilings(c);
        FailureRetriesThenHalts(c);
        FailureAfterNewerRevision(c);
        EditPruneReturnUnhalts(c);
        SnapshotDeferralKeepsRetryCap(c);
        EditWhileRetryQueuedRefreshesBudget(c);
        HaltedMarkerWiring(c);
        OldCompletionCannotReleaseNewerJob(c);
        InstallLoadedReportsAdoption(c);
        RepairCreditedOnlyWhenAdopted(c);
        BlockClassificationCacheBehavior(c);
        ColdPaletteBlockDetection(c);
        FrameLoadingBudgetAndOverrunDebt(c);
        SharedUploadDeadlineBlocksFreshUploadAfterDiscardOverrun(c);
        FrameInstallPumpAndTickFallbackBehavior(c);
        CardinalPreloadEligibilityAndBounds(c);
        SidePreloadPumpBackpressureAndResume(c);
        SidePreloadDoesNotSuppressRadialAdmission(c);
        EvictedDirtyKeyRestoresSingleTripOnReload(c);
        LargeJumpDetectionAndWobbleNoOp(c);
        TravelPolicyMarginParentGateAndCap(c);
        RequiredLoadsPromotionAndRemoteReleaseInvariant(c);
        SaturatedAbaTeleportLoadDrainAndNullMatrix(c);
        TravelMeshCancellationPreUploadRejectAndLiveRepair(c);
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
        var worker = new LodWorker(job => job.JobId == 42
            ? throw new InvalidOperationException("mesher fixture failure")
            : LodMesher.BuildMesh(job, pooledOutput: true), meshThreadCount: 1);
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
                EstimatedRetainedBytes = 123,
            };

            worker.EnqueueMesh(job);
            WaitFor(() => worker.PendingMeshResults == 1 && worker.ActiveOrQueuedMeshes == 0);
            c.Eq(1, worker.MeshErrors, "the error is still counted");
            c.True(worker.FirstMeshError?.Contains("mesher fixture failure") == true,
                "and the first error is still kept for the log");
            c.Eq(1, worker.MeshResults.Count, "exactly one result is published for the failed job");
            worker.TryTakeMeshResult(out MeshResult? failed);
            c.True(failed != null && failed.Failed, "and it is a terminal failure");
            c.Eq((7L, A, 42L, 3L, 5L, 9L),
                (failed!.WorldEpoch, failed.Key, failed.JobId, failed.ContentRevision,
                    failed.RenderRevision, failed.TextureModeRevision),
                "carrying the job's epoch, key, id and revisions");
            c.True(!failed.ArraysPooled && failed.Xyz.Length == 0 && failed.Indices.Length == 0
                && failed.VertexCount == 0 && failed.IndexCount == 0 && failed.WaterIndexCount == 0,
                "with empty unpooled geometry");
            c.Eq(0L, worker.OutstandingMeshBytes, "failed jobs exchange their snapshot bytes for zero");
            worker.ReleaseMeshResult(failed);
            c.True(failed.Xyz.Length == 0, "returning its arrays is a safe no-op");

            job.JobId = 43;
            worker.EnqueueMesh(job);
            WaitFor(() => worker.PendingMeshResults == 1 && worker.ActiveOrQueuedMeshes == 0);
            worker.TryTakeMeshResult(out MeshResult? built);
            c.True(built != null && !built.Failed && built.JobId == 43 && built.Key == A,
                "a successful build carries the job id and is not failed");
            c.Eq(built!.ComputeRetainedBytes(), worker.OutstandingMeshBytes,
                "a taken result retains its bytes until the consumer finishes with it");
            c.Eq(0L, worker.PendingMeshResultBytes, "taking the result removes its queued upload estimate");
            worker.ReleaseMeshResult(built);
            c.Eq(1, worker.MeshErrors, "and counts no error");
        }
        finally
        {
            worker.Dispose();
        }
    }

    static void WaitFor(Func<bool> ready)
    {
        if (!SpinWait.SpinUntil(ready, 5000)) throw new TimeoutException("Mesh fixture did not finish");
    }

    static void WorkerAccountsForQueuedAndLateMeshes(Check c)
    {
        using var building = new AutoResetEvent(false);
        using var finish = new AutoResetEvent(false);
        SectionSnapshot snapshot = SectionSnapshot.Of(Fixtures.SolidSection());
        MeshJob Job() => new()
        {
            WorldEpoch = 7, Key = A, Self = snapshot, Neighbors = new SectionSnapshot?[8],
            EstimatedRetainedBytes = snapshot.EstimatedRetainedBytes,
        };

        MeshResult? last = null;
        var worker = new LodWorker(job =>
        {
            building.Set();
            if (!finish.WaitOne(5000)) throw new TimeoutException("Mesh fixture was not released");
            return last = LodMesher.BuildMesh(job, pooledOutput: true);
        }, meshThreadCount: 1);
        Task? shutdown = null;
        try
        {
            long snapshotBytes = snapshot.EstimatedRetainedBytes;
            worker.EnqueueMesh(Job());
            if (!building.WaitOne(5000)) throw new TimeoutException("Mesh fixture did not start");
            worker.EnqueueMesh(Job());
            c.Eq(2, worker.ActiveOrQueuedMeshes, "one building job and one queued job retain snapshots");
            c.Eq(snapshotBytes * 2, worker.OutstandingMeshBytes, "both snapshots count while the build is paused");
            c.Eq(snapshotBytes, worker.PendingMeshBytes, "queued snapshot telemetry excludes the active job");

            worker.ClearMeshWork();
            c.Eq(1, worker.ActiveOrQueuedMeshes, "reset removes queued jobs and keeps the old active job counted");
            c.Eq(snapshotBytes, worker.OutstandingMeshBytes, "reset releases exactly the queued snapshot bytes");
            c.Eq(0L, worker.PendingMeshBytes, "reset empties the queued snapshot telemetry");
            finish.Set();
            WaitFor(() => worker.PendingMeshResults == 1 && worker.ActiveOrQueuedMeshes == 0);
            c.True(last!.ArraysPooled, "the old-epoch result is still pooled while waiting to be discarded");
            c.True(worker.OutstandingMeshBytes > 0, "the late result keeps its allocation counted after reset");
            worker.ClearMeshWork();
            c.False(last.ArraysPooled, "a subsequent clear returns the old-epoch arrays");
            c.Eq(0L, worker.OutstandingMeshBytes, "clearing queued results releases their allocations");

            worker.EnqueueMesh(Job());
            if (!building.WaitOne(5000)) throw new TimeoutException("Shutdown mesh fixture did not start");
            worker.EnqueueMesh(Job());
            shutdown = Task.Run(worker.Dispose);
            WaitFor(() => worker.ActiveOrQueuedMeshes == 1);
            c.Eq(snapshotBytes, worker.OutstandingMeshBytes, "shutdown drops queued snapshots before the active build ends");
            finish.Set();
            c.True(shutdown.Wait(5000), "shutdown completes with a mesh finishing after output closes");
            c.False(last!.ArraysPooled, "publication after shutdown returns the late result's arrays");
            c.Eq(0, worker.PendingMeshResults, "publication cannot refill a closed queue");
            c.Eq(0L, worker.OutstandingMeshBytes, "late shutdown publication releases all remaining bytes");
            c.Eq(0, worker.ActiveOrQueuedMeshes, "the late shutdown build releases the active slot");
        }
        finally
        {
            finish.Set();
            if (shutdown == null) worker.Dispose();
            else shutdown.Wait(5000);
        }
    }

    static void CooperativeCancellationAccounting(Check c)
    {
        // 1. Pre-build cancellation skips build(job) completely, publishes one zero-byte
        //    Superseded result, never increments MeshErrors, and drains OutstandingMeshBytes to 0.
        int buildCalls = 0;
        SectionSnapshot snapshot = SectionSnapshot.Of(Fixtures.SolidSection());
        using (var worker = new LodWorker(job =>
        {
            Interlocked.Increment(ref buildCalls);
            return LodMesher.BuildMesh(job, pooledOutput: true);
        }, meshThreadCount: 1))
        {
            var cancel = new MeshCancellation();
            cancel.MarkSuperseded();
            worker.EnqueueMesh(new MeshJob
            {
                WorldEpoch = 7, Key = A, JobId = 101, RenderRevision = 2, TextureModeRevision = 3,
                Cancellation = cancel, Self = snapshot, Neighbors = new SectionSnapshot?[8],
                EstimatedRetainedBytes = snapshot.EstimatedRetainedBytes,
            });
            WaitFor(() => worker.PendingMeshResults == 1 && worker.ActiveOrQueuedMeshes == 0);
            c.Eq(0, buildCalls, "a pre-cancelled job skips the mesher callback completely");
            c.Eq(0, worker.MeshErrors, "cooperative cancellation never increments MeshErrors");
            c.Eq(0L, worker.OutstandingMeshBytes, "a superseded result releases all snapshot bytes");
            c.True(worker.TryTakeMeshResult(out MeshResult? cancelled) && cancelled != null,
                "a superseded job still publishes one terminal outcome to release its slot");
            c.True(cancelled!.Superseded && !cancelled.Failed && !cancelled.ArraysPooled
                && cancelled.ComputeRetainedBytes() == 0 && cancelled.EstimatedUploadBytes == 0,
                "the superseded outcome is zero-byte, non-failed, and carries empty unpooled arrays");
            c.Eq((7L, A, 101L, 2L, 3L),
                (cancelled.WorldEpoch, cancelled.Key, cancelled.JobId,
                    cancelled.RenderRevision, cancelled.TextureModeRevision),
                "and preserves exact job identity for safe slot release");

            var inFlight = new Dictionary<long, long> { [A] = 101 };
            var dirty = new LodRenderDirtySet();
            dirty.Add(A);
            c.True(LodTerrainRenderer.IsPreUploadDiscard(cancelled, 7, inFlight, dirty, 3),
                "a superseded result drains on the zero-GPU discard allowance");
            worker.ReleaseMeshResult(cancelled);
            c.Eq(0L, worker.OutstandingMeshBytes, "releasing the superseded result leaves zero bytes");
        }

        // 2. Direct LodMesher.BuildMesh checkpoint returns a zero-byte Superseded result.
        long keyB = LodWorld.NeighborKey(A, 1, 0);
        var midCancel = new MeshCancellation();
        midCancel.MarkSuperseded();
        MeshResult midResult = LodMesher.BuildMesh(new MeshJob
        {
            WorldEpoch = 9, Key = keyB, JobId = 202, RenderRevision = 4, TextureModeRevision = 5,
            Cancellation = midCancel, Self = snapshot, Neighbors = new SectionSnapshot?[8],
            CaveCullReach = LodCaveCull.DefaultReach,
        }, pooledOutput: true);
        c.True(midResult.Superseded && !midResult.Failed && !midResult.ArraysPooled
            && midResult.VertexCount == 0 && midResult.ComputeRetainedBytes() == 0,
            "LodMesher.BuildMesh exits cleanly with an unpooled zero-byte Superseded result");

        // 3. Cancel queued + active jobs, clear work, and verify counters return to zero cleanly.
        using var started = new ManualResetEventSlim(false);
        using var gate = new ManualResetEventSlim(false);
        var activeCancel = new MeshCancellation();
        var queuedCancel = new MeshCancellation();
        using (var worker = new LodWorker(job =>
        {
            started.Set();
            gate.Wait(5000);
            return LodMesher.BuildMesh(job, pooledOutput: true);
        }, meshThreadCount: 1))
        {
            worker.EnqueueMesh(new MeshJob
            {
                WorldEpoch = 7, Key = A, JobId = 301, Cancellation = activeCancel,
                Self = snapshot, Neighbors = new SectionSnapshot?[8],
                EstimatedRetainedBytes = snapshot.EstimatedRetainedBytes,
            });
            c.True(started.Wait(5000), "active job enters worker");
            worker.EnqueueMesh(new MeshJob
            {
                WorldEpoch = 7, Key = keyB, JobId = 302, Cancellation = queuedCancel,
                Self = snapshot, Neighbors = new SectionSnapshot?[8],
                EstimatedRetainedBytes = snapshot.EstimatedRetainedBytes,
            });
            activeCancel.MarkSuperseded();
            queuedCancel.MarkSuperseded();
            worker.ClearMeshWork();
            gate.Set();
            WaitFor(() => worker.ActiveOrQueuedMeshes == 0);
            while (worker.TryTakeMeshResult(out MeshResult? late))
                worker.ReleaseMeshResult(late);
            c.Eq(0L, worker.OutstandingMeshBytes, "cancelling and clearing returns outstanding bytes to zero");
            c.Eq(0L, worker.PendingMeshBytes, "and pending snapshot bytes to zero");
            c.Eq(0L, worker.PendingMeshResultBytes, "and pending result bytes to zero");
            c.Eq(0, worker.ActiveOrQueuedMeshes, "and active/queued count to zero");
        }
    }

    static void MeshWorkerCountAndPendingCap(Check c)
    {
        (int Processors, int Client, int Server)[] defaults =
        {
            (1, 1, 1), (4, 1, 1), (8, 4, 4), (10, 6, 6),
            (12, 6, 6), (16, 8, 6), (24, 8, 6),
        };
        foreach (var (processors, client, server) in defaults)
        {
            c.Eq(client, LodWorker.ResolveMeshWorkerCount(processors, isClient: true),
                $"client workers on {processors} threads");
            c.Eq(server, LodWorker.ResolveMeshWorkerCount(processors, isClient: false),
                $"server workers on {processors} threads");
        }

        (int Processors, bool IsClient, int Override, int Expected)[] overrides =
        {
            (16, true, 6, 6), (12, false, 3, 3), (1, true, 8, 1), (4, true, 8, 4),
            (24, true, 24, 16), (16, true, 0, 8), (16, true, -1, 8), (24, false, -1, 6),
        };
        foreach (var (processors, isClient, count, expected) in overrides)
            c.Eq(expected, LodWorker.ResolveMeshWorkerCount(processors, isClient, count),
                $"override {count} on {processors} threads (client={isClient})");

        int[] pendingCaps = { 4, 8, 12, 16, 20, 24, 24, 24 };
        for (int i = 0; i < pendingCaps.Length; i++)
            c.Eq(pendingCaps[i], LodTerrainRenderer.MaxPendingMeshJobsFor(i + 1), $"pending cap for {i + 1} workers");
    }

    static MeshJob MeshQueueJob(SectionSnapshot snapshot, int index, long demandGeneration = 0) => new()
    {
        WorldEpoch = 7,
        Key = LodWorld.SectionKey(0, index, 5),
        JobId = index + 1,
        DemandGeneration = demandGeneration,
        Cancellation = new MeshCancellation(),
        Self = snapshot,
        Neighbors = new SectionSnapshot?[8],
        EstimatedRetainedBytes = snapshot.EstimatedRetainedBytes,
    };

    static void EightWorkerSaturatedCancellation(Check c)
    {
        const int meshWorkers = 8;
        int queuedCount = LodTerrainRenderer.MaxPendingMeshJobsFor(meshWorkers);
        int jobCount = meshWorkers + queuedCount;
        SectionSnapshot snapshot = SectionSnapshot.Of(Fixtures.SolidSection());
        using var started = new CountdownEvent(meshWorkers);
        using var finish = new ManualResetEventSlim(false);
        int buildCalls = 0;
        using var worker = new LodWorker(job =>
        {
            Interlocked.Increment(ref buildCalls);
            if (job.JobId <= meshWorkers)
            {
                started.Signal();
                if (!finish.Wait(5000)) throw new TimeoutException("Cancellation fixture was not released");
            }
            return LodMesher.BuildMesh(job, pooledOutput: true);
        }, meshThreadCount: meshWorkers);

        var active = new Dictionary<long, LodTerrainRenderer.ActiveMeshJobState>();
        var inFlight = new Dictionary<long, long>();
        long currentJobId = jobCount;
        try
        {
            for (int i = 0; i < jobCount; i++)
            {
                MeshJob job = MeshQueueJob(snapshot, i, demandGeneration: i == jobCount - 1 ? 1 : 0);
                inFlight.Add(job.Key, job.JobId);
                active.Add(job.Key, new(job.JobId, job.WorldEpoch, job.RenderRevision,
                    job.TextureModeRevision, job.DemandGeneration, job.Cancellation!));
                worker.EnqueueMesh(job);
            }
            if (!started.Wait(5000)) throw new TimeoutException("The eight mesh workers did not all start");
            c.Eq(queuedCount, worker.PendingMeshes, "the capped queue is full behind eight active jobs");
            c.Eq(jobCount, worker.ActiveOrQueuedMeshes, "every submitted job is accepted");
            c.Eq(jobCount * snapshot.EstimatedRetainedBytes, worker.OutstandingMeshBytes,
                "all accepted snapshots are accounted for before cancellation");

            active[LodWorld.SectionKey(0, 0, 5)].Cancellation.MarkSuperseded();
            c.Eq(jobCount - 2, LodTerrainRenderer.CancelObsoleteMeshJobsCore(active, 1, _ => false),
                "travel cancels remaining obsolete active and queued jobs and keeps the current job");
            c.Eq(0, LodTerrainRenderer.CancelObsoleteMeshJobsCore(active, 1, _ => false),
                "a repeated travel scan reports no new cancellations");
        }
        finally
        {
            finish.Set();
        }

        WaitFor(() => worker.ActiveOrQueuedMeshes == 0);
        c.Eq(jobCount, worker.PendingMeshResults, "every accepted job publishes one terminal outcome");
        c.Eq(meshWorkers + 1, buildCalls, "cancelled queued jobs skip the build callback");
        while (worker.TryTakeMeshResult(out MeshResult? result))
        {
            c.True(LodTerrainRenderer.TryReleaseMeshJob(inFlight, result.Key, result.JobId),
                $"job {result.JobId} releases its own slot exactly once");
            c.False(result.Failed, $"job {result.JobId} did not fault");
            c.Eq(result.JobId != currentJobId, result.Superseded, $"job {result.JobId} cancellation outcome");
            c.Eq(result.JobId == currentJobId, result.ArraysPooled, $"job {result.JobId} pooled output before release");
            worker.ReleaseMeshResult(result);
            c.False(result.ArraysPooled, $"job {result.JobId} retains no pooled arrays after release");
        }
        c.Eq(0, inFlight.Count, "cancellation strands no accepted slots");
        c.Eq(0, worker.MeshErrors, "cancellation raises no mesh errors");
        c.Eq(0L, worker.PendingMeshBytes, "no cancelled snapshots remain queued");
        c.Eq(0L, worker.PendingMeshResultBytes, "no outcome upload bytes remain queued");
        c.Eq(0L, worker.OutstandingMeshBytes, "all accepted jobs and outcomes released their retained bytes");
    }

    static void EightWorkerShutdownWithPendingMeshes(Check c)
    {
        const int meshWorkers = 8;
        int queuedCount = LodTerrainRenderer.MaxPendingMeshJobsFor(meshWorkers);
        SectionSnapshot snapshot = SectionSnapshot.Of(Fixtures.SolidSection());
        using var started = new CountdownEvent(meshWorkers);
        using var finish = new ManualResetEventSlim(false);
        var results = new MeshResult?[meshWorkers + queuedCount];
        int pooledBuilds = 0;
        var worker = new LodWorker(job =>
        {
            if (job.JobId <= meshWorkers)
            {
                started.Signal();
                if (!finish.Wait(5000)) throw new TimeoutException("Shutdown fixture was not released");
            }
            MeshResult result = LodMesher.BuildMesh(job, pooledOutput: true);
            if (result.ArraysPooled) Interlocked.Increment(ref pooledBuilds);
            results[(int)job.JobId - 1] = result;
            return result;
        }, meshThreadCount: meshWorkers);
        Task? shutdown = null;
        try
        {
            for (int i = 0; i < results.Length; i++) worker.EnqueueMesh(MeshQueueJob(snapshot, i));
            if (!started.Wait(5000)) throw new TimeoutException("The eight mesh workers did not all start");
            c.Eq(queuedCount, worker.PendingMeshes, "shutdown starts with a full queue");

            shutdown = Task.Run(worker.Dispose);
            WaitFor(() => worker.ActiveOrQueuedMeshes == meshWorkers && worker.PendingMeshBytes == 0);
            c.Eq(meshWorkers * snapshot.EstimatedRetainedBytes, worker.OutstandingMeshBytes,
                "shutdown releases queued snapshots while all eight builds are still active");
        }
        finally
        {
            finish.Set();
            if (shutdown == null) worker.Dispose();
            else shutdown.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }

        c.Eq(meshWorkers, pooledBuilds, "all eight late builds produced pooled buffers");
        for (int i = 0; i < meshWorkers; i++)
            c.True(results[i] is { ArraysPooled: false, trackedRetainedBytes: 0 },
                $"shutdown releases late result {i + 1} immediately");
        c.True(results.Skip(meshWorkers).All(result => result == null), "shutdown never builds dropped jobs");
        c.Eq(0, worker.MeshErrors, "shutdown raises no mesh errors");
        c.Eq(0, worker.ActiveOrQueuedMeshes, "shutdown leaves no active or queued jobs");
        c.Eq(0, worker.PendingMeshResults, "late results cannot refill the closed queue");
        c.Eq(0L, worker.OutstandingMeshBytes, "shutdown releases every retained byte");
    }

    static void SoftDeferredReadyOvertakeAndSideWait(Check c)
    {
        // 1. Soft-preference overtake in LodRenderDirtyScheduler.TryTake
        // Scheduler snaps priorities to cell center (128, 128), so (2, 2) is nearest.
        var dirty = new LodRenderDirtySet();
        long nearKey = LodWorld.SectionKey(0, 2, 2);
        long midKey = LodWorld.SectionKey(0, 4, 2);
        long farKey = LodWorld.SectionKey(0, 6, 2);
        dirty.Add(nearKey);
        dirty.Add(midKey);
        dirty.Add(farKey);
        long nearRevBefore = dirty.Revision(nearKey);

        var scheduler = new LodRenderDirtyScheduler();
        scheduler.Refresh(dirty, 32, 32, 1.0, _ => true);

        // Near and mid are soft-deferred; far is ready -> far overtakes both without advancing revisions.
        var soft = new HashSet<long> { nearKey, midKey };
        c.True(scheduler.TryTake(dirty, _ => true, _ => false, examinationBudget: 16,
            out long picked, softDeferred: soft.Contains, allowSoftFallback: false),
            "ready work deeper in the heap overtakes soft-deferred heads");
        c.Eq(farKey, picked, "the ready section is picked ahead of soft-deferred closer sections");
        c.True(dirty.Contains(nearKey) && dirty.Contains(midKey),
            "soft-deferred keys stay in RenderDirty");
        c.Eq(nearRevBefore, dirty.Revision(nearKey),
            "soft deferral does not advance RenderDirty revision");

        // Even with a free worker, keep the hold while meshing or installation can make progress.
        foreach (var (meshes, results, inFlight) in new[] { (8, 0, 0), (7, 0, 0), (1, 0, 0), (0, 1, 0), (0, 0, 1) })
        {
            bool allowFallback = LodTerrainRenderer.CanUseSoftMeshFallback(meshes, results, inFlight);
            c.False(allowFallback, $"soft fallback disabled with {meshes} meshes, {results} decoded loads and {inFlight} active loads");
            c.False(scheduler.TryTake(dirty, _ => true, _ => false, examinationBudget: 16,
                out _, softDeferred: soft.Contains, allowSoftFallback: allowFallback),
                "deferred sections stay queued while mesh or load work exists");
        }
        bool idleFallback = LodTerrainRenderer.CanUseSoftMeshFallback(0, 0, 0);
        c.True(idleFallback, "fully idle workers with no load work can fall back immediately");
        c.True(scheduler.TryTake(dirty, _ => true, _ => false, examinationBudget: 16,
            out long fallback, softDeferred: soft.Contains, allowSoftFallback: idleFallback),
            "when fully idle, the scheduler can take the nearest soft-deferred section");
        c.Eq(nearKey, fallback, "idle fallback picks the nearest deferred key");

        // 2. Side holds expire after 250 ms and apply only to resident fine sections.
        var world = new LodWorld();
        long center = LodWorld.SectionKey(0, 10, 10);
        long east = LodWorld.NeighborKey(center, 1, 0);
        long coarse = LodWorld.SectionKey(4, 1, 1);
        long coarseEast = LodWorld.NeighborKey(coarse, 1, 0);
        world.InstallLoaded(center, Fixtures.SolidSection());
        world.InstallStoredKey(0, 11, 10, applyToParent: false);
        world.InstallLoaded(coarse, Fixtures.SolidSection());
        world.InstallStoredKey(4, 2, 1, applyToParent: false);
        world.LoadsInFlight.Add(east);
        world.LoadsInFlight.Add(coarseEast);

        var waits = new Dictionary<long, long>();
        c.True(LodTerrainRenderer.ShouldDeferForLoadingSides(center, world, waits, nowMs: 1000),
            "resident L0 with an in-flight cardinal side defers on first check");
        c.True(LodTerrainRenderer.ShouldDeferForLoadingSides(center, world, waits, nowMs: 1249),
            "stays deferred at 249 ms while the neighbour is still in flight");
        c.False(LodTerrainRenderer.ShouldDeferForLoadingSides(center, world, waits, nowMs: 1250),
            "expires at the 250 ms non-renewing deadline");
        c.True(waits.ContainsKey(center),
            "expired timestamp stays recorded through a budget restore so the same obligation cannot restart the wait");
        c.False(LodTerrainRenderer.ShouldDeferForLoadingSides(center, world, waits, nowMs: 1255),
            "re-examining after a budget restore stays expired rather than restarting the wait");
        waits.Remove(center); // simulates submission clearing the entry

        // Coarse L4 gate never defers even when its side is loading.
        c.False(LodTerrainRenderer.ShouldDeferForLoadingSides(coarse, world, waits, nowMs: 2000),
            "coarse L4-L6 panorama gates never defer behind loading sides");

        // Non-resident section never defers (must start its own disk load).
        long missing = LodWorld.SectionKey(0, 12, 10);
        world.InstallStoredKey(0, 12, 10, applyToParent: false);
        c.False(LodTerrainRenderer.ShouldDeferForLoadingSides(missing, world, waits, nowMs: 2000),
            "non-resident keys never defer so their own disk read starts immediately");

        // The scheduler leaves the mesh obligation untouched until the delayed neighbour lands.
        var delayedDirty = new LodRenderDirtySet();
        delayedDirty.Add(center);
        long delayedRevision = delayedDirty.Revision(center);
        var delayedScheduler = new LodRenderDirtyScheduler();
        delayedScheduler.Refresh(delayedDirty, 32, 32, 1.0, _ => true);
        bool TryTakeCenter(long nowMs) => delayedScheduler.TryTake(delayedDirty, _ => true, _ => false,
            examinationBudget: 16, out _,
            softDeferred: key => LodTerrainRenderer.ShouldDeferForLoadingSides(key, world, waits, nowMs),
            allowSoftFallback: LodTerrainRenderer.CanUseSoftMeshFallback(
                activeOrQueuedMeshes: 0, pendingLoadResults: 0, loadsInFlight: world.LoadsInFlight.Count));
        c.False(TryTakeCenter(2000), "starts a fresh deferral while east is loading, even with idle mesh workers");
        c.False(TryTakeCenter(2219), "idle workers still wait after 219 ms while east is loading");
        c.Eq(delayedRevision, delayedDirty.Revision(center), "the held mesh obligation keeps its revision");
        world.InstallLoaded(east, Fixtures.SolidSection());
        world.LoadsInFlight.Remove(east);
        c.True(TryTakeCenter(2220), "neighbour arrival at 220 ms makes the held section schedulable immediately");
        c.False(waits.ContainsKey(center), "arrival clears the hold timestamp");

        long west = LodWorld.NeighborKey(center, -1, 0);
        world.InstallStoredKey(0, 9, 10, applyToParent: false);
        c.False(LodTerrainRenderer.ShouldDeferForLoadingSides(center, world, waits, nowMs: 2990),
            "a missing neighbour with no in-flight load does not hold the section");
        world.LoadsInFlight.Add(west);
        c.True(LodTerrainRenderer.ShouldDeferForLoadingSides(center, world, waits, nowMs: 3000),
            "defers while west is loading");
        world.LoadFailed.Add(west);
        c.False(LodTerrainRenderer.ShouldDeferForLoadingSides(center, world, waits, nowMs: 3010),
            "failed neighbour immediately clears deferral");
    }

    static void UploadCountTimeAndByteCeilings(Check c)
    {
        long now = 0;
        long duration = (long)(LodTerrainRenderer.MeshUploadMaxMillisecondsPerFrame * 1000);
        var budget = new LodDrainBudget(LodTerrainRenderer.MeshUploadMaxBytesPerFrame, 0, duration, () => now);

        bool TryUpload(long bytes) => LodTerrainRenderer.TryStartMeshDrainItem(
            discard: false, discardBudget: 0, discardTicks: 0,
            itemBudget: LodTerrainRenderer.MeshUploadsPerFrame - budget.Items,
            uploadBytes: bytes, ref budget);

        for (int i = 0; i < LodTerrainRenderer.MeshUploadsPerFrame; i++)
            c.True(TryUpload(4096), $"cheap upload {i + 1} fits inside the frame budget");
        c.False(TryUpload(4096), "a cheap upload beyond the count cap waits for the next frame");

        budget = new LodDrainBudget(LodTerrainRenderer.MeshUploadMaxBytesPerFrame, 0, duration, () => now);
        c.True(TryUpload(4096), "the first upload starts before the deadline");
        now = 1999;
        c.True(TryUpload(4096), "a cheap upload still starts just before 2 ms");
        now = 2000; // Fake clock has 1,000 ticks per millisecond.
        c.False(TryUpload(4096), "the next upload stops at 2 ms with count and bytes to spare");
        c.Eq(LodDrainRefusal.Time, budget.LastRefusal, "the 2 ms ceiling refused the upload");

        now = 0;
        budget = new LodDrainBudget(LodTerrainRenderer.MeshUploadMaxBytesPerFrame, 0, duration, () => now);
        c.True(TryUpload(2L * 1024 * 1024), "the first 2 MiB upload fits");
        c.True(TryUpload(2L * 1024 * 1024), "the second upload exactly fills the 4 MiB allowance");
        c.False(TryUpload(1), "the next upload stops at 4 MiB with count and time to spare");
        c.Eq(LodDrainRefusal.Bytes, budget.LastRefusal, "the 4 MiB ceiling refused the upload");
    }

    static void MixedUploadAllowances(Check c)
    {
        const long epoch = 7, textureRevision = 3;
        SectionSnapshot snapshot = SectionSnapshot.Of(Fixtures.SolidSection());
        var dirty = new LodRenderDirtySet();
        var inFlight = new Dictionary<long, long>();
        using var worker = new LodWorker(job => job.JobId == 3
            ? LodWorker.FailedMeshResult(job)
            : LodMesher.BuildMesh(job, pooledOutput: true), meshThreadCount: 1);
        for (int id = 1; id <= 8; id++)
        {
            long key = LodWorld.SectionKey(0, id, 0);
            dirty.Add(key);
            inFlight[key] = id == 4 ? 50 : id;
            worker.EnqueueMesh(new MeshJob
            {
                WorldEpoch = id == 1 ? epoch - 1 : epoch,
                Key = key, JobId = id,
                RenderRevision = dirty.Revision(key) - (id == 6 ? 1 : 0),
                TextureModeRevision = id == 7 ? textureRevision - 1 : textureRevision,
                Self = snapshot, Neighbors = new SectionSnapshot?[8],
                EstimatedRetainedBytes = snapshot.EstimatedRetainedBytes,
            });
        }
        WaitFor(() => worker.PendingMeshResults == 8 && worker.ActiveOrQueuedMeshes == 0);
        c.True(worker.PendingMeshResultBytes > 0, "queued meshes expose live upload bytes separately");
        c.True(worker.OutstandingMeshBytes > worker.PendingMeshResultBytes,
            "outstanding result bytes include pooled slack and other retained arrays");

        var uploaded = new List<long>();
        var discarded = new List<long>();
        var uploadBudget = new LodDrainBudget(long.MaxValue, 0, 1, () => 0);
        int uploadsRemaining = 2, discardsRemaining = LodTerrainRenderer.MaxPreUploadDiscardsPerFrame;
        long uploadBytes = 0;
        while (worker.MeshResults.TryPeek(out MeshResult? head))
        {
            bool discard = LodTerrainRenderer.IsPreUploadDiscard(head, epoch, inFlight, dirty, textureRevision);
            if (!LodTerrainRenderer.TryStartMeshDrainItem(discard, discardsRemaining, 0,
                uploadsRemaining, head.EstimatedUploadBytes, ref uploadBudget)) break;
            if (!worker.TryTakeMeshResult(out MeshResult? result)) throw new InvalidOperationException("Missing FIFO head");
            if (discard)
            {
                discarded.Add(result.JobId);
                discardsRemaining--;
            }
            else
            {
                uploaded.Add(result.JobId);
                uploadBytes += result.EstimatedUploadBytes;
                uploadsRemaining--;
            }
            long expectedRemaining = worker.OutstandingMeshBytes - result.ComputeRetainedBytes();
            worker.ReleaseMeshResult(result);
            worker.ReleaseMeshResult(result);
            c.False(result.ArraysPooled, "discarded and uploaded results both return their pooled arrays");
            c.Eq(expectedRemaining, worker.OutstandingMeshBytes, "double release subtracts retained bytes only once");
        }
        c.SeqEq(new long[] { 1, 3, 4, 6, 7 }, discarded, "discard guards and allowances preserve FIFO order");
        c.SeqEq(new long[] { 2, 5 }, uploaded, "discards leave both upload slots available");
        c.Eq(uploadBytes, uploadBudget.Bytes, "only GPU candidates charge upload bytes");
        c.Eq(2, uploadBudget.Items, "only GPU candidates charge the upload allowance");
        c.True(worker.MeshResults.TryPeek(out MeshResult? waiting) && waiting.JobId == 8,
            "the first GPU candidate beyond the allowance remains at the head");
        c.False(LodTerrainRenderer.TryStartMeshDrainItem(true, 0, 0, 1, 0, ref uploadBudget),
            "the discard count limit holds even when uploads could proceed");
        c.False(LodTerrainRenderer.TryStartMeshDrainItem(true, 1, System.Diagnostics.Stopwatch.Frequency,
            1, 0, ref uploadBudget), "the discard time limit holds independently of the upload clock");
        worker.ClearMeshWork();
        c.Eq(0L, worker.OutstandingMeshBytes, "clearing the last result releases its remaining bytes");
        c.Eq(0L, worker.PendingMeshResultBytes, "clearing the last result empties queued upload telemetry");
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
        int loadRoute = schedule.IndexOf("world.TryGetForRender(best", StringComparison.Ordinal);
        int retainedCap = schedule.IndexOf("worker.OutstandingMeshBytes >= MaxInFlightMeshRetainedBytes", StringComparison.Ordinal);
        int copyBudget = schedule.IndexOf("snapshotBudget.TryStart(copiedBytes)", StringComparison.Ordinal);
        c.True(loadRoute >= 0 && loadRoute < retainedCap && retainedCap < copyBudget
            && schedule.Contains("worker.ActiveOrQueuedMeshes > 0 || worker.PendingMeshResults > 0", StringComparison.Ordinal),
            "retained-byte backpressure leaves disk routing eligible and includes worker-owned old-epoch work");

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
        int next = upload.IndexOf("continue;", halted < 0 ? 0 : halted, StringComparison.Ordinal);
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
        int texture = upload.IndexOf("result.TextureModeRevision != textureModeRevision", StringComparison.Ordinal);
        int firstUpload = upload.IndexOf("Upload(result.WaterXyz", StringComparison.Ordinal);
        c.True(epoch >= 0 && epoch < release && release < failed && failed < stale && stale < texture && texture < firstUpload,
            "upload checks epoch, ownership, failure and both revisions before any GPU work");
        string failedBranch = upload.Substring(failed, stale - failed);
        c.True(failedBranch.Contains("HandleMeshBuildFailure(", StringComparison.Ordinal)
            && failedBranch.Contains("continue;", StringComparison.Ordinal)
            && !failedBranch.Contains("TryPublish", StringComparison.Ordinal)
            && !failedBranch.Contains("RemoveMeshes", StringComparison.Ordinal),
            "a failed result decides its retry and leaves the live mesh alone");
        c.True(upload.Contains("finally", StringComparison.Ordinal)
            && upload.Contains("worker.ReleaseMeshResult(result)", StringComparison.Ordinal),
            "every taken result releases its arrays and tracked bytes through the common finally");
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
            && renderer.Contains("meshJobInFlight[best] = jobId;", StringComparison.Ordinal)
            && renderer.Contains("activeMeshJobs[best] = new ActiveMeshJobState(", StringComparison.Ordinal),
            "scheduling records the id and lightweight cancellation handle without retaining snapshots");
        c.True(reset.Contains("CancelInFlightMeshJobs()", StringComparison.Ordinal)
            && reset.Contains("activeMeshJobs.Clear()", StringComparison.Ordinal)
            && reset.Contains("sideWaitFirstMs.Clear()", StringComparison.Ordinal),
            "a world reset cancels active mesh jobs and clears tracking tables");

        string modSystem = Source("VintageHorizonsModSystem.cs");
        int cancelIdx = modSystem.IndexOf("renderer.CancelInFlightMeshJobs();", StringComparison.Ordinal);
        int closeIdx = modSystem.IndexOf("pipeline.Close();", StringComparison.Ordinal);
        c.True(cancelIdx >= 0 && closeIdx > cancelIdx,
            "world leave signals mesh cancellation before pipeline.Close() drains persistence");

        string pipeline = Source("Lod", "LodPipeline.cs");
        string install = Body(pipeline, "void InstallLoadedSections(LodPipelineTickBudgets budgets)");
        c.True(install.Contains("AdoptLoadedSection(World, result.Key, result.Section, repaired)", StringComparison.Ordinal)
            && !install.Contains("World.MarkChanged(", StringComparison.Ordinal),
            "background installs credit and dirty repairs only through the adoption gate");

        string worker = Source("Lod", "LodWorker.cs");
        string loop = Body(worker, "void MeshLoop()");
        c.True(loop.Contains("ProcessMeshJob(job, buildMesh)", StringComparison.Ordinal),
            "the mesh threads go through the checked failure path");

        // Phase 2A/2B wiring: per-frame install pump placement, pause gate, explicit 0-budget
        // guards, classify cache invalidation, and single TryTopSoilColor evaluation.
        string prepare = Body(renderer, "void PrepareRenderFrame(float deltaTime)");
        int frameWidthGuard = prepare.IndexOf("rapi.FrameWidth == 0", StringComparison.Ordinal);
        int installCall = prepare.IndexOf("ReadyLoadInstallPump(", StringComparison.Ordinal);
        int publishTable = prepare.IndexOf("PublishBlockTextureTable();", StringComparison.Ordinal);
        int shaderGuard = prepare.IndexOf("if (prog == null || !shaderOk || prog.LoadError) return;", StringComparison.Ordinal);
        c.True(frameWidthGuard >= 0 && installCall > frameWidthGuard
            && publishTable > installCall && shaderGuard > publishTable,
            "per-frame ready-load installs run after FrameWidth==0 and before texture table publish and shader early return");
        c.True(prepare.Contains("!capi.IsGamePaused || ContinueLoadingWhilePaused", StringComparison.Ordinal)
            && prepare.Contains("FrameInstallSkipped?.Invoke()", StringComparison.Ordinal),
            "per-frame ready-load installs respect pause settings and report overrun-debt skips");
        int claimVisiblePaused = prepare.IndexOf("if (rapi.FrameWidth > 0 && ReadyLoadInstallPump != null) FrameInstallSkipped?.Invoke();", StringComparison.Ordinal);
        int pausedPumpCall = prepare.IndexOf("PausedLoadingPump?.Invoke();", StringComparison.Ordinal);
        c.True(claimVisiblePaused >= 0 && pausedPumpCall > claimVisiblePaused,
            "visible paused frames claim ready-load ownership before PausedLoadingPump ticks");

        string scheduleBody = Body(renderer, "void ScheduleMeshJobs()");
        int schedZeroGuard = scheduleBody.IndexOf("if (frameScheduleMaxMs <= 0.0)", StringComparison.Ordinal);
        int schedBudgetCtor = scheduleBody.IndexOf("new LodDrainBudget(", StringComparison.Ordinal);
        c.True(schedZeroGuard >= 0 && schedBudgetCtor > schedZeroGuard,
            "ScheduleMeshJobs gates zero remaining frame time before constructing LodDrainBudget");
        string scheduleLoop = Body(scheduleBody, "while (meshBudget > 0");
        int queueCap = scheduleLoop.IndexOf("worker.PendingMeshes >= maxWorkerMeshBacklog", StringComparison.Ordinal);
        int takeDirty = scheduleLoop.IndexOf("dirtyScheduler.TryTake(", StringComparison.Ordinal);
        c.True(queueCap >= 0 && takeDirty > queueCap
            && renderer.Contains("maxWorkerMeshBacklog = MaxPendingMeshJobsFor(worker.MeshThreads);", StringComparison.Ordinal),
            "the worker-specific pending cap is checked before taking each dirty obligation");

        int uploadZeroGuard = upload.IndexOf("if (frameUploadMaxMs <= 0.0 && !frameUploadProgressOnly)", StringComparison.Ordinal);
        int uploadBudgetCtor = upload.IndexOf("new LodDrainBudget(", StringComparison.Ordinal);
        c.True(uploadZeroGuard >= 0 && uploadBudgetCtor > uploadZeroGuard,
            "UploadFinishedMeshes gates zero remaining frame time before constructing LodDrainBudget");
        c.True(upload.Contains("int itemBudget = frameUploadProgressOnly ? 1 : MeshUploadsPerFrame;", StringComparison.Ordinal),
            "the frame drain uses the mesh upload count ceiling and keeps the single-head progress rule");

        c.True(Body(pipeline, "public void Open(string subdir, string suffix = \"\")")
                .Contains("classifyCache.Clear()", StringComparison.Ordinal)
            && Body(pipeline, "public void Close()")
                .Contains("classifyCache.Clear()", StringComparison.Ordinal)
            && Body(pipeline, "public int SetTextureSlotsEnabled(bool enabled)")
                .Contains("classifyCache.Clear()", StringComparison.Ordinal)
            && Body(pipeline, "public void RefreshVariantLooks()")
                .Contains("classifyCache.Clear()", StringComparison.Ordinal),
            "classify cache is cleared on Open, Close, texture-slot toggle, and variant look refresh");

        string tickBody = Body(pipeline, "internal void Tick(bool scheduleLiveCaptures, LodPipelineTickBudgets budgets)");
        int tickInstallEnd = tickBody.IndexOf("LoadInstallCost.Add(phaseStart);", StringComparison.Ordinal);
        int tickFills = tickBody.IndexOf("Remote.PumpFills(FillChecksPerTick);", StringComparison.Ordinal);
        int tickFillCost = tickBody.IndexOf("FillPumpCost.Add(phaseStart);", StringComparison.Ordinal);
        c.True(tickInstallEnd >= 0 && tickFills > tickInstallEnd && tickFillCost > tickFills,
            "Remote.PumpFills is timed in its own FillPumpCost bucket outside LoadInstallCost");
        c.True(install.Contains("if (!TryTakeTickInstallFallback()) return;", StringComparison.Ordinal),
            "tick InstallLoadedSections yields while the frame pump owns installs");
        c.True(prepare.Contains("wholeParentStandInsThisFrame * 4", StringComparison.Ordinal),
            "stand-in telemetry counts whole-parent stand-in cover as well as partial quarters");

        string tintSlotBody = Body(modSystem, "int TintSlotOf(Block block)");
        int firstTopSoil = tintSlotBody.IndexOf("TryTopSoilColor(", StringComparison.Ordinal);
        int secondTopSoil = firstTopSoil >= 0
            ? tintSlotBody.IndexOf("TryTopSoilColor(", firstTopSoil + 1, StringComparison.Ordinal)
            : -1;
        c.True(firstTopSoil >= 0 && secondTopSoil < 0
            && tintSlotBody.Contains("tintSlotByBlockId", StringComparison.Ordinal)
            && modSystem.Contains("tintSlotByBlockId.Clear();", StringComparison.Ordinal),
            "TintSlotOf evaluates TryTopSoilColor at most once, caches by block id, and clears on world leave");

        // dev.15 read-ahead wiring: admission self-reads, decoupled side pre-load before mesh backlog,
        // single-trip Restore on LoadsInFlight, side-only LoadsInFlight decoupled from RadialDemandPending,
        // and 4-bucket assumed-side telemetry.
        string requestMeshBody = Body(renderer, "bool RequestMesh(long key)");
        c.True(requestMeshBody.Contains("world.RequestAsyncLoad != null", StringComparison.Ordinal)
            && requestMeshBody.Contains("world.AvailableDataSet.Contains(key)", StringComparison.Ordinal)
            && requestMeshBody.Contains("world.TryGetForRender(key, out _)", StringComparison.Ordinal)
            && requestMeshBody.Contains("EnqueueSidePreloadSeed(key)", StringComparison.Ordinal),
            "RequestMesh starts non-resident async reads for exact rows and enqueues L0-L3 side preload seeds");

        int pendingAt = renderer.IndexOf("bool RadialDemandPending(long key)", StringComparison.Ordinal);
        int pendingEnd = renderer.IndexOf("bool RadialDemandTerminal(long key)", pendingAt, StringComparison.Ordinal);
        string pendingExpr = pendingAt >= 0 && pendingEnd > pendingAt
            ? renderer.Substring(pendingAt, pendingEnd - pendingAt) : "";
        c.True(pendingExpr.Contains("world.RenderDirty.Contains(key)", StringComparison.Ordinal)
            && pendingExpr.Contains("meshJobInFlight.ContainsKey(key)", StringComparison.Ordinal)
            && !pendingExpr.Contains("LoadsInFlight", StringComparison.Ordinal),
            "RadialDemandPending tracks actual mesh obligations so side-only LoadsInFlight never suppresses admission");

        int pruneCall = prepare.IndexOf("PruneRenderDirty();", StringComparison.Ordinal);
        int preloadCall = prepare.IndexOf("PumpSidePreloads();", StringComparison.Ordinal);
        int scheduleCall = prepare.IndexOf("ScheduleMeshJobs();", StringComparison.Ordinal);
        c.True(pruneCall >= 0 && preloadCall > pruneCall && scheduleCall > preloadCall,
            "PumpSidePreloads runs after PruneRenderDirty and before ScheduleMeshJobs (decoupled from mesh backlog)");

        c.True(scheduleBody.Contains("AssumedSidesInFlight +=", StringComparison.Ordinal)
            && scheduleBody.Contains("AssumedSidesCandidateUnrequested +=", StringComparison.Ordinal)
            && scheduleBody.Contains("AssumedSidesRemote +=", StringComparison.Ordinal)
            && scheduleBody.Contains("AssumedSidesNonCandidate +=", StringComparison.Ordinal),
            "ScheduleMeshJobs commits assumed-side attribution only after snapshotBudget accepts the job");

        c.True(modSystem.Contains("renderer.IsRemoteOnly = pipeline.RemoteOnly.Contains;", StringComparison.Ordinal)
            && modSystem.Contains("renderer.ReadAheadBackpressure =", StringComparison.Ordinal),
            "ModSystem wires RemoteOnly exclusion and storage backpressure into the renderer");

        // Phase 5A travel cleanup wiring: large-jump check before installs/demand, owning-thread
        // decoded-load discard hook, travel-obsolete pre-upload reject, live-repair Restore, and reset.
        int autoThresh = prepare.IndexOf("UpdateAutoThresholds();", StringComparison.Ordinal);
        int jumpCheck = prepare.IndexOf("CheckLargeJump(playerReady, playerEntity);", StringComparison.Ordinal);
        c.True(autoThresh >= 0 && jumpCheck > autoThresh && installCall > jumpCheck,
            "CheckLargeJump runs after UpdateAutoThresholds and before ReadyLoadInstallPump");
        string checkJumpBody = Body(renderer, "void CheckLargeJump(bool playerReady, EntityPlayer? playerEntity)");
        c.True(checkJumpBody.Contains("playerEntity.Pos.X", StringComparison.Ordinal)
            && checkJumpBody.Contains("playerEntity.Pos.Z", StringComparison.Ordinal),
            "CheckLargeJump reads uninterpolated Entity.Pos so sub-tick CameraPos interpolation never hides a /tp");

        int travelRejectAt = upload.IndexOf("if (travelObsolete)", StringComparison.Ordinal);
        int discardRestoreAt = upload.IndexOf("A discard that passes fresh validation", StringComparison.Ordinal);
        int releaseAt = upload.IndexOf("worker.ReleaseMeshResult(result);", StringComparison.Ordinal);
        c.True(upload.Contains("IsTravelObsoleteMeshResult(", StringComparison.Ordinal)
            && travelRejectAt >= 0 && discardRestoreAt > travelRejectAt && releaseAt > discardRestoreAt,
            "UploadFinishedMeshes rejects travel-obsolete results before generic discard restore and always releases pooled buffers");
        string keepMeshExpr = renderer.Substring(
            renderer.IndexOf("bool ShouldKeepMeshForTravel(long key)", StringComparison.Ordinal), 260);
        c.True(keepMeshExpr.Contains("IsTravelExemptObligation(", StringComparison.Ordinal)
            && keepMeshExpr.Contains("HasAnyMesh(key)", StringComparison.Ordinal)
            && keepMeshExpr.Contains("opaqueWithheld.Contains(key)", StringComparison.Ordinal)
            && keepMeshExpr.Contains("arenaUploadFailed.Contains(key)", StringComparison.Ordinal),
            "ShouldKeepMeshForTravel exempts live-mesh repairs, opaqueWithheld backfills, and arenaUploadFailed retries");
        string keepKeyBody = Body(renderer, "bool ShouldKeepKeyForTravel(long key)");
        c.True(keepKeyBody.Contains("travelDemand.AnchorX, travelDemand.AnchorZ", StringComparison.Ordinal)
            && !keepKeyBody.Contains("camPos.", StringComparison.Ordinal),
            "ShouldKeepKeyForTravel uses the last accepted valid anchor rather than raw camPos");
        c.True(reset.Contains("travelDemand.Reset();", StringComparison.Ordinal)
            && reset.Contains("world.CurrentDemandGeneration = 0;", StringComparison.Ordinal),
            "world reset clears travel demand anchor and generation");
        c.True(modSystem.Contains("pipeline.ShouldKeepTravelDecodedLoad = renderer.ShouldKeepDecodedLoadForTravel;",
                StringComparison.Ordinal),
            "ModSystem wires owning-thread travel decoded-load eligibility into LodPipeline");
        string srcRoot = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src");
        var directRemoves = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith("LodWorld.cs", StringComparison.OrdinalIgnoreCase)
                && File.ReadAllText(path).Contains("LoadsInFlight.Remove(", StringComparison.Ordinal))
            .ToArray();
        c.Eq(0, directRemoves.Length,
            "no source file outside LodWorld.cs calls LoadsInFlight.Remove directly (preserving RequiredLoads ⊆ LoadsInFlight)");
    }

    static void BlockClassificationCacheBehavior(Check c)
    {
        var cache = new LodBlockClassificationCache();
        int resolveCalls = 0;

        // Non-positive and missing/unresolved block ids are never cached.
        var zero = cache.GetOrAdd(0, _ => { resolveCalls++; return (true, new LodBlockClassification(1, 2, 3, 4)); });
        c.Eq(default(LodBlockClassification), zero, "blockId 0 returns default without invoking resolver");
        c.Eq(0, resolveCalls, "blockId 0 does not call resolver");

        var missing = cache.GetOrAdd(7, _ => { resolveCalls++; return (false, default); });
        c.Eq(default(LodBlockClassification), missing, "invalid lookup returns default");
        c.False(cache.Contains(7), "unresolved block id is not cached");

        // Later resolution succeeds and is cached across repeated calls.
        ushort currentTexSlot = 12;
        LodBlockClassification first = cache.GetOrAdd(7, _ =>
        {
            resolveCalls++;
            return (true, new LodBlockClassification(LodPaletteEntry.FlagHalf, 5, 0x112233, currentTexSlot));
        });
        LodBlockClassification second = cache.GetOrAdd(7, _ =>
        {
            resolveCalls++;
            return (true, new LodBlockClassification(0, 0, 0, 999));
        });
        c.Eq(2, resolveCalls, "second lookup for a valid block hits cache");
        c.Eq(first, second, "cached tuple matches first resolved classification");
        c.Eq(1L, cache.Hits, "hit counter incremented");
        c.Eq(2L, cache.Misses, "miss counter includes initial unresolved miss plus valid fill");

        // Texture-slot toggle / world reset clears cache so updated values are picked up.
        currentTexSlot = 0;
        cache.Clear();
        c.Eq(1L, cache.Clears, "clear counter incremented");
        c.False(cache.Contains(7), "clear removes prior entries");
        LodBlockClassification afterToggle = cache.GetOrAdd(7, _ =>
        {
            resolveCalls++;
            return (true, new LodBlockClassification(LodPaletteEntry.FlagHalf, 5, 0x112233, currentTexSlot));
        });
        c.Eq((ushort)0, afterToggle.TextureSlot, "after Clear(), updated texture slot 0 is resolved");

        // Color == 0 (entity/chiselled blocks) must preserve each section's distinct stored colour.
        var store = new LodStore(null!);
        int classifyCalls = 0;
        store.ClassifyBlock = id =>
        {
            LodBlockClassification value = cache.GetOrAdd(id, _ =>
            {
                classifyCalls++;
                return (true, new LodBlockClassification(0, 3, 0, 0));
            });
            return (value.Flags, value.TintSlot, value.Color, value.TextureSlot);
        };

        var s1 = new LodSection();
        s1.FindOrAddPaletteEntry(blockId: 0, color: 0x00AA1122, flags: 0, tintSlot: 0);
        s1.PendingPaletteCodes = new[] { "game:chiseledblock" };
        var s2 = new LodSection();
        s2.FindOrAddPaletteEntry(blockId: 0, color: 0x003344BB, flags: 0, tintSlot: 0);
        s2.PendingPaletteCodes = new[] { "game:chiseledblock" };

        store.ResolvePendingPalette(s1, _ => 55);
        store.ResolvePendingPalette(s2, _ => 55);
        c.Eq(1, classifyCalls, "repeated entity block across sections classifies once");
        c.Eq(0x00AA1122, s1.Palette[0].Color, "section 1 keeps its own stored entity colour when cached Color==0");
        c.Eq(0x003344BB, s2.Palette[0].Color, "section 2 keeps its own stored entity colour when cached Color==0");
        c.Eq((byte)3, s2.Palette[0].TintSlot, "while still applying the cached tint slot");
    }

    static void ColdPaletteBlockDetection(Check c)
    {
        var store = new LodStore(null!);
        var cache = new LodBlockClassificationCache();
        store.ClassifyBlock = id =>
        {
            var v = cache.GetOrAdd(id, _ => (true, new LodBlockClassification(0, 1, 0x00556677, 2)));
            return (v.Flags, v.TintSlot, v.Color, v.TextureSlot);
        };

        var section = new LodSection();
        section.FindOrAddPaletteEntry(blockId: 0, color: 0, flags: 0, tintSlot: 0);
        section.PendingPaletteCodes = new[] { "game:rock-granite" };

        c.True(store.HasUncachedPaletteBlock(section, cache.Contains),
            "unseen block code is treated as cold");

        // Resolve and classify the block: a second section with the same code is now warm.
        store.ResolvePendingPalette(section, _ => 10);
        var warmSection = new LodSection();
        warmSection.FindOrAddPaletteEntry(blockId: 0, color: 0, flags: 0, tintSlot: 0);
        warmSection.PendingPaletteCodes = new[] { "game:rock-granite" };
        c.False(store.HasUncachedPaletteBlock(warmSection, cache.Contains),
            "block code already resolved and classified is warm");

        // Clearing the classify cache makes the known block id cold again until re-classified.
        cache.Clear();
        c.True(store.HasUncachedPaletteBlock(warmSection, cache.Contains),
            "known block id whose classify cache was cleared is detected as cold");

        // A missing/removed-mod block already recorded as unresolved must not perpetually look cold.
        var missingSection = new LodSection();
        missingSection.FindOrAddPaletteEntry(blockId: 0, color: 0, flags: 0, tintSlot: 0);
        missingSection.PendingPaletteCodes = new[] { "removedmod:ghostblock" };
        c.True(store.HasUncachedPaletteBlock(missingSection, cache.Contains),
            "first sight of an unknown code is cold");
        store.ResolvePendingPalette(missingSection, _ => 0);
        missingSection.PendingPaletteCodes = new[] { "removedmod:ghostblock" };
        c.False(store.HasUncachedPaletteBlock(missingSection, cache.Contains),
            "already-recorded unresolved code is no longer classified as cold");

        // A warm block id carrying an unseen non-wet variant (e.g. fruit-tree species/state) is cold.
        store.ResolvePendingPalette(warmSection, _ => 10);
        var variantSection = new LodSection();
        variantSection.FindOrAddPaletteEntry(blockId: 0, color: 0, flags: 0, tintSlot: 0, variant: "cherry:flowering");
        variantSection.PendingPaletteCodes = new[] { "game:rock-granite" };
        var warmVariants = new HashSet<(int, string)>();
        c.True(store.HasUncachedPaletteBlock(variantSection, cache.Contains,
                (id, v) => warmVariants.Contains((id, v))),
            "warm block id with an unseen non-wet variant is detected as cold");
        warmVariants.Add((10, "cherry:flowering"));
        c.False(store.HasUncachedPaletteBlock(variantSection, cache.Contains,
                (id, v) => warmVariants.Contains((id, v))),
            "once the variant look is cached, the section is warm");

        // Wet-slab variants reuse the base block look and never count as an uncached variant.
        var wetSection = new LodSection();
        wetSection.FindOrAddPaletteEntry(blockId: 0, color: 0, flags: 0, tintSlot: 0, variant: LodWetSlab.Prefix + "game:water-still-7");
        wetSection.PendingPaletteCodes = new[] { "game:rock-granite" };
        c.False(store.HasUncachedPaletteBlock(wetSection, cache.Contains, (_, _) => false),
            "wet-slab variant does not trigger a cold variant check");
    }

    static void FrameLoadingBudgetAndOverrunDebt(Check c)
    {
        var budget = new LodFrameLoadingBudget();

        // Warm frame: install runs, zero overrun debt, downstream stages keep full caps.
        c.True(budget.TryConsumeInstallTurn(hasDownstreamWork: true), "warm frame allows install");
        budget.RecordInstallElapsedMs(0.6);
        c.Eq(0, budget.PendingInstallSkipFrames, "sub-2ms install incurs no skip debt");
        c.True(Math.Abs(LodFrameLoadingBudget.RemainingStageBudgetMs(0.6, 1.0) - 1.0) < 1e-6,
            "schedule keeps its full 1 ms allowance inside the 3 ms ceiling");
        c.True(Math.Abs(LodFrameLoadingBudget.RemainingStageBudgetMs(1.1, 2.0) - 1.9) < 1e-6,
            "upload receives remaining frame ceiling up to its 2 ms cap");

        // Cold PNG spike (69 ms): zeroes remaining stage budgets for this frame and caps skip debt at 4.
        budget.RecordInstallElapsedMs(69.0);
        c.Eq(LodFrameLoadingBudget.DefaultMaxInstallSkipFrames, budget.PendingInstallSkipFrames,
            "large cold-PNG spike caps install skip debt at 4 frames");
        c.Eq(0.0, LodFrameLoadingBudget.RemainingStageBudgetMs(69.0, 1.0),
            "schedule receives 0 ms on the spike frame itself");
        c.Eq(0.0, LodFrameLoadingBudget.RemainingStageBudgetMs(69.0, 2.0),
            "upload receives 0 ms on the spike frame itself");

        // Next 4 frames yield install so schedule and upload get uncontested full budgets.
        for (int f = 0; f < LodFrameLoadingBudget.DefaultMaxInstallSkipFrames; f++)
        {
            c.False(budget.TryConsumeInstallTurn(hasDownstreamWork: true),
                $"skip frame {f + 1} yields install to downstream stages");
            c.Eq(LodFrameLoadingBudget.DefaultMaxInstallSkipFrames - f - 1, budget.PendingInstallSkipFrames,
                "a skipped frame consumes exactly one frame of debt");
            c.True(Math.Abs(LodFrameLoadingBudget.RemainingStageBudgetMs(0.0, 1.0) - 1.0) < 1e-6,
                "yielded frame gives schedule full 1 ms");
            c.True(Math.Abs(LodFrameLoadingBudget.RemainingStageBudgetMs(0.4, 2.0) - 2.0) < 1e-6,
                "yielded frame gives upload full 2 ms");
        }
        c.True(budget.TryConsumeInstallTurn(hasDownstreamWork: true), "install resumes immediately after skip debt clears");

        budget.RecordInstallElapsedMs(69.0);
        c.True(budget.TryConsumeInstallTurn(hasDownstreamWork: false),
            "pending debt never stalls installs when no downstream work exists");
        c.Eq(0, budget.PendingInstallSkipFrames, "waiving the turn clears the accumulated debt");
        c.True(budget.TryConsumeInstallTurn(hasDownstreamWork: true),
            "new downstream work does not revive the waived debt");

        // Mild 2.2 ms overrun charges exactly 1 skip frame, and Reset clears pending debt.
        budget.RecordInstallElapsedMs(2.2);
        c.Eq(1, budget.PendingInstallSkipFrames, "2.2 ms overrun charges 1 skip frame");
        budget.Reset();
        c.Eq(0, budget.PendingInstallSkipFrames, "world reset clears pending skip debt");

        // Dynamic install borrowing: starving workers with empty upload queue borrow up to 2 ms / 16 items
        // inside the unchanged 3 ms ceiling, while saturated workers or pending uploads stay at 1 ms / 8 items.
        LodInstallFrameAllowance starving = LodFrameLoadingBudget.InstallBudgetForFrame(
            activeOrQueuedMeshes: 2, meshWorkerCount: 8, pendingMeshResults: 0);
        c.True(starving.Borrowed, "starving workers with no pending uploads enter borrowed install mode");
        c.Eq(LodFrameLoadingBudget.StarvingInstallMaxMilliseconds, starving.MaxMilliseconds,
            "borrowed install cap is 2.0 ms");
        c.Eq(LodFrameLoadingBudget.StarvingInstallMaxItems, starving.MaxItems,
            "borrowed install item cap is 16");
        c.Eq(LodFrameLoadingBudget.DefaultFrameLoadMaxMilliseconds, starving.OverrunThresholdMilliseconds,
            "borrowed overrun threshold never exceeds the 3.0 ms shared frame ceiling");

        LodInstallFrameAllowance saturated = LodFrameLoadingBudget.InstallBudgetForFrame(
            activeOrQueuedMeshes: 8, meshWorkerCount: 8, pendingMeshResults: 0);
        c.False(saturated.Borrowed, "saturated workers stay at the default 1 ms install cap");
        c.Eq(LodFrameLoadingBudget.DefaultInstallMaxMilliseconds, saturated.MaxMilliseconds,
            "saturated install cap stays 1.0 ms");
        c.Eq(LodFrameLoadingBudget.DefaultInstallMaxItems, saturated.MaxItems,
            "saturated install item cap stays 8");

        LodInstallFrameAllowance uploadWaiting = LodFrameLoadingBudget.InstallBudgetForFrame(
            activeOrQueuedMeshes: 0, meshWorkerCount: 8, pendingMeshResults: 1);
        c.False(uploadWaiting.Borrowed, "pending GPU uploads keep installs at the default 1 ms cap");
        c.Eq(LodFrameLoadingBudget.DefaultInstallMaxMilliseconds, uploadWaiting.MaxMilliseconds,
            "upload-waiting install cap stays 1.0 ms");

        // A 2.4 ms borrowed pass incurs zero skip debt and still leaves 0.6 ms inside the 3 ms
        // ceiling for pre-schedule side preloads + mesh scheduling.
        budget.RecordInstallElapsedMs(2.4, starving.OverrunThresholdMilliseconds);
        c.Eq(0, budget.PendingInstallSkipFrames, "2.4 ms borrowed install stays below the 3.0 ms debt threshold");
        c.True(LodFrameLoadingBudget.RemainingStageBudgetMs(2.4, 1.0) > 0.5,
            "starving borrowed frame leaves positive scheduling budget inside the 3 ms ceiling");

        // An install breaching the 3.0 ms ceiling (3.05 ms) immediately charges debt even in borrowed mode,
        // so any upload arriving during the install gets an uncontested frame next turn.
        budget.RecordInstallElapsedMs(3.05, starving.OverrunThresholdMilliseconds);
        c.Eq(1, budget.PendingInstallSkipFrames,
            "3.05 ms borrowed install breaching the 3 ms frame ceiling charges 1 skip frame");
        c.False(budget.TryConsumeInstallTurn(hasDownstreamWork: true),
            "next frame yields install when an upload arrived during the 3.05 ms overrun");
        c.True(budget.TryConsumeInstallTurn(hasDownstreamWork: true),
            "install resumes after the single skip frame clears");
    }

    static void SharedUploadDeadlineBlocksFreshUploadAfterDiscardOverrun(Check c)
    {
        // Fake clock with a tight shared deadline (20 ticks).
        long now = 0;
        var uploadBudget = new LodDrainBudget(long.MaxValue, started: 0, durationTicks: 20, () => now);

        // Stale discard #1 is admitted before the deadline expires.
        c.True(LodTerrainRenderer.TryStartMeshDrainItem(
                discard: true, discardBudget: 32, discardTicks: 0,
                itemBudget: 4, uploadBytes: 0, ref uploadBudget, discardsProcessed: 0),
            "stale discard starts while shared upload deadline has time remaining");

        // Discard #1 exhausts the shared deadline (now = 25 >= 20).
        now = 25;
        c.False(LodTerrainRenderer.TryStartMeshDrainItem(
                discard: true, discardBudget: 31, discardTicks: 1,
                itemBudget: 4, uploadBytes: 0, ref uploadBudget, discardsProcessed: 1),
            "subsequent stale discard stops once the shared upload deadline expires");
        c.False(LodTerrainRenderer.TryStartMeshDrainItem(
                discard: false, discardBudget: 31, discardTicks: 1,
                itemBudget: 4, uploadBytes: 4096, ref uploadBudget, discardsProcessed: 1),
            "fresh upload cannot bypass an expired deadline after discards already ran");

        // Progress-only two-frame [stale, valid] queue: retires exactly one queue head per frame
        // (discarding the stale head on frame 1, then uploading the valid item on frame 2).
        var queue = new Queue<bool>(new[] { true, false }); // true = stale, false = valid
        int dequeuedFrame1 = 0, dequeuedFrame2 = 0;
        for (int frame = 0; frame < 2; frame++)
        {
            var progressBudget = new LodDrainBudget(long.MaxValue, started: 0, durationTicks: 1, () => now);
            int itemsLeft = 1, discardsLeft = 1, frameDiscards = 0;
            while (queue.TryPeek(out bool isStale))
            {
                if (!LodTerrainRenderer.TryStartMeshDrainItem(
                    isStale, discardsLeft, discardTicks: 0,
                    itemsLeft, isStale ? 0 : 4096, ref progressBudget, frameDiscards))
                {
                    break;
                }
                queue.Dequeue();
                if (isStale) { discardsLeft--; frameDiscards++; }
                else { itemsLeft--; }
                if (frame == 0) dequeuedFrame1++;
                else dequeuedFrame2++;
            }
        }
        c.Eq(1, dequeuedFrame1, "progress-only frame 1 retires the stale queue head and stops");
        c.Eq(1, dequeuedFrame2, "progress-only frame 2 uploads the valid mesh now at the head");
        c.Eq(0, queue.Count, "both [stale, valid] entries retire cleanly across two progress-only frames");
    }

    public class CheckBlockApi : System.Reflection.DispatchProxy
    {
        Dictionary<string, Vintagestory.API.Common.Block> byCode = new();
        Dictionary<int, Vintagestory.API.Common.Block> byId = new();

        public static Vintagestory.API.Common.ICoreAPI Create(params (int Id, string Code)[] blocks)
        {
            var codeMap = new Dictionary<string, Vintagestory.API.Common.Block>();
            var idMap = new Dictionary<int, Vintagestory.API.Common.Block>();
            foreach ((int id, string code) in blocks)
            {
                var b = new Vintagestory.API.Common.Block
                {
                    BlockId = id,
                    Code = new Vintagestory.API.Common.AssetLocation(code),
                };
                codeMap[code] = b;
                idMap[id] = b;
            }
            return (Vintagestory.API.Common.ICoreAPI)Make(typeof(Vintagestory.API.Common.ICoreAPI), codeMap, idMap);
        }

        static object Make(Type type,
            Dictionary<string, Vintagestory.API.Common.Block> codeMap,
            Dictionary<int, Vintagestory.API.Common.Block> idMap)
        {
            var create = typeof(System.Reflection.DispatchProxy).GetMethods()
                .First(m => m.Name == nameof(System.Reflection.DispatchProxy.Create) && m.IsGenericMethodDefinition)
                .MakeGenericMethod(type, typeof(CheckBlockApi));
            object proxy = create.Invoke(null, null)!;
            var p = (CheckBlockApi)proxy;
            p.byCode = codeMap;
            p.byId = idMap;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            string? name = targetMethod?.Name;
            if (name == "get_Side") return Vintagestory.API.Common.EnumAppSide.Client;
            if (name == "GetBlock" && args is { Length: 1 })
            {
                if (args[0] is int id) return byId.GetValueOrDefault(id);
                if (args[0] is Vintagestory.API.Common.AssetLocation loc)
                    return byCode.GetValueOrDefault(loc.ToString());
            }
            Type? result = targetMethod?.ReturnType;
            if (result == null || result == typeof(void)) return null;
            if (result.IsInterface) return Make(result, byCode, byId);
            return result.IsValueType ? Activator.CreateInstance(result) : null;
        }
    }

    static void FrameInstallPumpAndTickFallbackBehavior(Check c)
    {
        const long maxBytes = LodFrameLoadingBudget.DefaultInstallMaxBytes;
        const double maxMs = LodFrameLoadingBudget.DefaultInstallMaxMilliseconds;
        const int maxItems = LodFrameLoadingBudget.DefaultInstallMaxItems;
        long frequency = System.Diagnostics.Stopwatch.Frequency;
        long fakeClock = 0;
        long frameClockMs = 1000;
        var api = CheckBlockApi.Create((10, "game:rock-granite"), (20, "game:soil-medium-none"),
            (30, "game:rock-basalt"));
        var pipeline = new LodPipeline(api, new CaptureLogger(), (_, _, _, _) => (0, 0),
            tintSlotFor: b => (byte)(b.BlockId == 10 ? 1 : 2),
            stableColorFor: b =>
            {
                // Cache misses simulate 0.5 ms of classification or a 75 ms atlas decode.
                fakeClock += b.BlockId == 30 ? 75 * frequency / 1000 : frequency / 2000;
                return 0x00111111;
            });
        pipeline.FrameInstallPumpClockMs = () => frameClockMs;

        using var store = new LodStore(new CaptureLogger());
        var sectionsByKey = new Dictionary<long, LodSection>();
        static LodSection MakeDeferred(string code)
        {
            var s = new LodSection();
            s.FindOrAddPaletteEntry(blockId: 0, color: 0, flags: 0, tintSlot: 0);
            s.SetColumn(0, new[] { LodSection.PackRun(0, 10, 0) });
            s.PendingPaletteCodes = new[] { code };
            return s;
        }

        long kCold1 = LodWorld.SectionKey(0, 1, 1);
        long kCold2 = LodWorld.SectionKey(0, 2, 1);
        long kWarm3 = LodWorld.SectionKey(0, 3, 1);
        long kSlow4 = LodWorld.SectionKey(0, 4, 1);
        long kWarm5 = LodWorld.SectionKey(0, 5, 1);
        long kPaused1 = LodWorld.SectionKey(0, 6, 1);
        long kPaused2 = LodWorld.SectionKey(0, 7, 1);
        sectionsByKey[kCold1] = MakeDeferred("game:rock-granite");
        sectionsByKey[kCold2] = MakeDeferred("game:soil-medium-none");
        sectionsByKey[kWarm3] = MakeDeferred("game:rock-granite");
        sectionsByKey[kSlow4] = MakeDeferred("game:rock-basalt");
        sectionsByKey[kWarm5] = MakeDeferred("game:rock-granite");
        sectionsByKey[kPaused1] = MakeDeferred("game:rock-granite");
        sectionsByKey[kPaused2] = MakeDeferred("game:rock-granite");

        using var storage = new LodStorageThread(store, _ => { });
        storage.SetLoader(key => sectionsByKey[key]);
        pipeline.AttachStorageForChecks(store, storage);

        storage.RequestLoad(kCold1);
        storage.RequestLoad(kCold2);
        storage.RequestLoad(kWarm3);
        storage.RequestLoad(kSlow4);
        storage.RequestLoad(kWarm5);
        WaitFor(() => storage.PendingLoadResults == 5);

        int installed = pipeline.PumpReadyLoadInstalls(maxBytes, maxMs, maxItems: 2, () => fakeClock);
        c.Eq(2, installed, "two cheap cold installs fit the same 1 ms frame");
        c.True(pipeline.World.Sections.ContainsKey(kCold1) && pipeline.World.Sections.ContainsKey(kCold2),
            "both cold sections are resident in the same frame");
        c.Eq(2 * (frequency / 2000), fakeClock, "both cold palettes incur their simulated classification cost");
        c.Eq(2L, pipeline.InstallTotals.ColdItems, "both uncached palettes count as cold installs");
        c.Eq(0L, pipeline.InstallTotals.WarmItems, "no warm items run before the item cap");
        c.Eq(0L, pipeline.FrameLoadInstallColdYields, "batched cold installs do not report a cold-only yield");
        c.Eq(1L, pipeline.FrameLoadInstallStops.Count, "item cap records a Count stop");

        // Allow only the cached section's bytes, so the next cold result stays queued.
        long warmBytes = sectionsByKey[kWarm3].EstimatedContentBytes;
        installed = pipeline.PumpReadyLoadInstalls(warmBytes, maxMs, maxItems, () => fakeClock);
        c.Eq(1, installed, "byte cap admits only the cached palette section");
        c.Eq(1L, pipeline.FrameLoadInstallStops.Bytes, "byte cap records a Bytes stop");
        c.Eq(1L, pipeline.InstallTotals.WarmItems, "reused palette counts as a warm install");

        var frameBudget = new LodFrameLoadingBudget();
        c.True(frameBudget.TryConsumeInstallTurn(hasDownstreamWork: true), "the slow cold install starts with no skip debt");
        long frameStart = fakeClock;
        installed = pipeline.PumpReadyLoadInstalls(maxBytes, maxMs, maxItems, () => fakeClock);
        frameBudget.RecordInstallElapsedMs((fakeClock - frameStart) * 1000.0 / frequency);
        c.Eq(1, installed, "the slow cold install exhausts the frame before a second install starts");
        c.True(pipeline.World.Sections.ContainsKey(kSlow4), "the slow cold section is still adopted");
        c.False(pipeline.World.Sections.ContainsKey(kWarm5), "the next warm result waits after the overrun");
        c.Eq(1, storage.PendingLoadResults, "the next result stays queued after the overrun");
        c.Eq(3L, pipeline.InstallTotals.ColdItems, "the slow cold install is included in telemetry");
        c.Eq(1L, pipeline.FrameLoadInstallStops.Time, "time cap records a Time stop");
        c.Eq(LodFrameLoadingBudget.DefaultMaxInstallSkipFrames, frameBudget.PendingInstallSkipFrames,
            "the 75 ms install charges bounded skip debt");
        for (int f = 0; f < LodFrameLoadingBudget.DefaultMaxInstallSkipFrames; f++)
        {
            c.False(frameBudget.TryConsumeInstallTurn(hasDownstreamWork: true), $"skip frame {f + 1} pays down install debt");
            pipeline.MarkFrameInstallPumpSkipped();
            pipeline.Tick(scheduleLiveCaptures: false);
        }
        c.Eq(1, storage.PendingLoadResults, "tick fallback leaves the result queued while paying down debt");
        c.True(frameBudget.TryConsumeInstallTurn(hasDownstreamWork: true), "installs resume immediately after debt is paid");
        c.Eq(1, pipeline.PumpReadyLoadInstalls(maxBytes, maxMs, maxItems, () => fakeClock),
            "the queued warm result installs on the first eligible frame");
        c.Eq(1L, pipeline.FrameLoadInstallStops.Drained, "draining the queue records a Drained stop");

        // Minimized-to-visible paused-frame ownership and tick fallback.
        // Simulate minimized: no frame pump runs through the tick-fallback window.
        frameClockMs += LodPipeline.FrameInstallPumpFallbackMs + 1;
        storage.RequestLoad(kPaused1);
        storage.RequestLoad(kPaused2);
        WaitFor(() => storage.PendingLoadResults == 2);

        // Restoring to visible while paused claims ownership BEFORE PausedLoadingPump ticks.
        pipeline.MarkFrameInstallPumpSkipped();
        pipeline.Tick(scheduleLiveCaptures: false);
        c.False(pipeline.World.Sections.ContainsKey(kPaused1),
            "paused tick does not double-drain when the visible frame claimed ready-load ownership");
        c.Eq(2, storage.PendingLoadResults, "both queued results remain for the visible frame pump");

        // Frame pump drains one (capped at maxItems=1); then the window minimizes again.
        c.Eq(1, pipeline.PumpReadyLoadInstalls(maxBytes, maxMs, maxItems: 1, () => fakeClock),
            "visible frame pump installs under its own cap");
        pipeline.Tick(scheduleLiveCaptures: false);
        c.Eq(1, storage.PendingLoadResults, "tick right after a frame pump skips double-drain");
        frameClockMs += LodPipeline.FrameInstallPumpFallbackMs;
        pipeline.Tick(scheduleLiveCaptures: false);
        c.Eq(1, storage.PendingLoadResults, "another tick within the fallback window also leaves the queue alone");
        frameClockMs++;
        pipeline.Tick(scheduleLiveCaptures: false);
        c.True(pipeline.World.Sections.ContainsKey(kPaused2),
            "when frame rendering stops (minimized), tick fallback installs the remaining section");
    }

    static void CardinalPreloadEligibilityAndBounds(Check c)
    {
        var world = new LodWorld();
        double camX = 5 * 64 + 32, camZ = 5 * 64 + 32;
        long nk = LodWorld.SectionKey(0, 6, 5);
        world.InstallStoredKey(0, 6, 5, applyToParent: false);

        var candidates = new HashSet<long> { nk };
        var remoteOnly = new HashSet<long>();

        c.True(LodTerrainRenderer.IsEligibleLocalCardinalPreload(
                nk, world, camX, camZ, farViewDistanceCap: 4096, candidates.Contains, remoteOnly.Contains),
            "non-resident local in-range candidate side is eligible");

        // RemoteOnly excluded.
        remoteOnly.Add(nk);
        c.False(LodTerrainRenderer.IsEligibleLocalCardinalPreload(
                nk, world, camX, camZ, farViewDistanceCap: 4096, candidates.Contains, remoteOnly.Contains),
            "RemoteOnly neighbor is excluded from local speculative pre-load");
        remoteOnly.Clear();

        // Synthetic HasDataSet-only ancestor (absent from AvailableDataSet) excluded.
        long synthetic = LodWorld.SectionKey(1, 3, 2);
        world.HasDataSet.Add(synthetic);
        candidates.Add(synthetic);
        c.False(LodTerrainRenderer.IsEligibleLocalCardinalPreload(
                synthetic, world, camX, camZ, farViewDistanceCap: 4096, candidates.Contains, remoteOnly.Contains),
            "HasDataSet-only synthetic ancestor is never eligible (cannot poison LoadFailed)");

        // Outside active planner candidates excluded.
        long nonCand = LodWorld.SectionKey(0, 4, 5);
        world.InstallStoredKey(0, 4, 5, applyToParent: false);
        c.False(LodTerrainRenderer.IsEligibleLocalCardinalPreload(
                nonCand, world, camX, camZ, farViewDistanceCap: 4096, candidates.Contains, remoteOnly.Contains),
            "neighbor outside active planner candidates is excluded");

        // Mid-cell camera movement beyond FarViewDistanceCap or detail policy excluded even if still in candidates.
        long farL0 = LodWorld.SectionKey(0, 100, 5);
        world.InstallStoredKey(0, 100, 5, applyToParent: false);
        candidates.Add(farL0);
        c.False(LodTerrainRenderer.IsEligibleLocalCardinalPreload(
                farL0, world, camX, camZ, farViewDistanceCap: 500, candidates.Contains, remoteOnly.Contains),
            "neighbor beyond live FarViewDistanceCap is excluded even if still in cached candidates");
        c.False(LodTerrainRenderer.IsEligibleLocalCardinalPreload(
                farL0, world, camX, camZ, farViewDistanceCap: 0, candidates.Contains, remoteOnly.Contains),
            "L0 neighbor finer than live WantedLevelForSq is excluded even without a far cap");

        // Already in-flight, failed, or resident excluded.
        world.LoadsInFlight.Add(nk);
        c.False(LodTerrainRenderer.IsEligibleLocalCardinalPreload(
                nk, world, camX, camZ, farViewDistanceCap: 4096, candidates.Contains, remoteOnly.Contains),
            "already in-flight neighbor is skipped");
        world.LoadsInFlight.Remove(nk);

        world.LoadFailed.Add(nk);
        c.False(LodTerrainRenderer.IsEligibleLocalCardinalPreload(
                nk, world, camX, camZ, farViewDistanceCap: 4096, candidates.Contains, remoteOnly.Contains),
            "load-failed neighbor is skipped");
        world.LoadFailed.Remove(nk);

        world.Sections[nk] = Fixtures.SolidSection();
        c.False(LodTerrainRenderer.IsEligibleLocalCardinalPreload(
                nk, world, camX, camZ, farViewDistanceCap: 4096, candidates.Contains, remoteOnly.Contains),
            "already resident neighbor is skipped");
    }

    static void SidePreloadPumpBackpressureAndResume(Check c)
    {
        var world = new LodWorld();
        var requested = new List<long>();
        world.RequestAsyncLoad = key => requested.Add(key);

        long seed = LodWorld.SectionKey(0, 5, 5);
        long west = LodWorld.NeighborKey(seed, -1, 0);
        long east = LodWorld.NeighborKey(seed, 1, 0);
        long north = LodWorld.NeighborKey(seed, 0, -1);
        long south = LodWorld.NeighborKey(seed, 0, 1);
        long diag = LodWorld.NeighborKey(seed, 1, 1);
        double camX = 5 * 64 + 32, camZ = 5 * 64 + 32;

        world.InstallStoredKey(0, 5, 5, applyToParent: false);
        world.InstallStoredKey(0, 4, 5, applyToParent: false); // west: eligible local
        world.InstallStoredKey(0, 6, 5, applyToParent: false); // east: eligible local
        world.InstallStoredKey(0, 5, 4, applyToParent: false); // north: RemoteOnly
        world.HasDataSet.Add(south);                           // south: synthetic ancestor only
        world.InstallStoredKey(0, 6, 6, applyToParent: false); // diag: must NOT be pre-loaded

        var candidates = new HashSet<long> { seed, west, east, north, south, diag };
        var remoteOnly = new HashSet<long> { north };

        world.RenderDirty.Add(seed);
        var seeds = new Queue<long>(new[] { seed });
        var seedSet = new HashSet<long> { seed };

        // 1. Backpressure on queued requests blocks without dropping seed.
        int qDepth = LodTerrainRenderer.MaxReadAheadQueuedRequests;
        int rItems = 0;
        long rBytes = 0;
        var res = LodTerrainRenderer.PumpSidePreloadsCore(
            seeds, seedSet, world, camX, camZ, 4096, candidates.Contains, remoteOnly.Contains,
            () => (qDepth, rItems, rBytes));
        c.Eq(0, res.Started, "queued-request cap stops speculative pre-loads");
        c.Eq(1, res.StoppedQueue, "records queue backpressure stop");
        c.Eq(1, seeds.Count, "seed stays queued to resume when queue pressure clears");

        // 2. Byte and item backpressure stop without dropping seed.
        qDepth = 0;
        rBytes = LodTerrainRenderer.MaxReadAheadPendingBytes;
        res = LodTerrainRenderer.PumpSidePreloadsCore(
            seeds, seedSet, world, camX, camZ, 4096, candidates.Contains, remoteOnly.Contains,
            () => (qDepth, rItems, rBytes));
        c.Eq(0, res.Started, "result-byte cap stops speculative pre-loads");
        c.Eq(1, res.StoppedBytes, "records byte backpressure stop");
        c.Eq(1, seeds.Count, "seed stays queued under byte pressure");

        rBytes = 0;
        rItems = LodTerrainRenderer.MaxReadAheadPendingItems;
        res = LodTerrainRenderer.PumpSidePreloadsCore(
            seeds, seedSet, world, camX, camZ, 4096, candidates.Contains, remoteOnly.Contains,
            () => (qDepth, rItems, rBytes));
        c.Eq(0, res.Started, "result-item cap stops speculative pre-loads");
        c.Eq(1, res.StoppedBytes, "records result-queue backpressure stop on item cap");
        c.Eq(1, seeds.Count, "seed stays queued under result-item pressure");
        rItems = 0;

        // 3. Per-frame count cap (maxStarts=1) starts west, keeps seed, then next frame starts east & dequeues seed.
        rBytes = 0;
        res = LodTerrainRenderer.PumpSidePreloadsCore(
            seeds, seedSet, world, camX, camZ, 4096, candidates.Contains, remoteOnly.Contains,
            () => (qDepth, rItems, rBytes), maxStarts: 1);
        c.Eq(1, res.Started, "maxStarts=1 starts first eligible cardinal side");
        c.Eq(1, res.StoppedCount, "records per-frame count stop");
        c.Eq(1, seeds.Count, "seed stays at head until remaining sides finish");

        res = LodTerrainRenderer.PumpSidePreloadsCore(
            seeds, seedSet, world, camX, camZ, 4096, candidates.Contains, remoteOnly.Contains,
            () => (qDepth, rItems, rBytes), maxStarts: 1);
        c.Eq(1, res.Started, "next frame starts second eligible cardinal side");
        c.Eq(0, seeds.Count, "seed dequeues once all eligible sides are started");
        c.Eq(0, seedSet.Count, "seed set stays in sync with queue");

        c.SeqEq(new[] { west, east }, requested, "only eligible local cardinal sides requested (no RemoteOnly, synthetic, or diagonal)");
        c.False(world.RenderDirty.Contains(west) || world.RenderDirty.Contains(east),
            "side pre-load is RAM-only and never adds neighbors to RenderDirty");
        c.Eq(0, world.LoadFailed.Count, "synthetic ancestor was never requested and did not poison LoadFailed");

        // 4. Pruned seed and coarse L4 seed dequeue cleanly with zero reads; null RequestAsyncLoad does nothing.
        long coarse = LodWorld.SectionKey(4, 0, 0);
        world.RenderDirty.Add(coarse);
        seeds.Enqueue(coarse);
        seedSet.Add(coarse);
        long pruned = LodWorld.SectionKey(0, 9, 9);
        seeds.Enqueue(pruned);
        seedSet.Add(pruned);
        res = LodTerrainRenderer.PumpSidePreloadsCore(
            seeds, seedSet, world, camX, camZ, 4096, _ => true, null, null);
        c.Eq(0, res.Started, "coarse L4 and non-dirty pruned seeds issue no side pre-loads");
        c.Eq(0, seeds.Count, "and both are cleaned out of the seed queue");

        world.RequestAsyncLoad = null;
        seeds.Enqueue(seed);
        seedSet.Add(seed);
        res = LodTerrainRenderer.PumpSidePreloadsCore(
            seeds, seedSet, world, camX, camZ, 4096, _ => true, null, null);
        c.Eq(0, res.Started, "without RequestAsyncLoad, PumpSidePreloadsCore never triggers inline I/O");
    }

    static void SidePreloadDoesNotSuppressRadialAdmission(Check c)
    {
        var world = new LodWorld();
        var diskReads = new List<long>();
        world.RequestAsyncLoad = key => diskReads.Add(key);

        long kA = LodWorld.SectionKey(0, 5, 5);
        long kB = LodWorld.SectionKey(0, 6, 5);
        world.InstallStoredKey(0, 5, 5, applyToParent: false);
        world.InstallStoredKey(0, 6, 5, applyToParent: false);
        double camX = 5 * 64 + 32, camZ = 5 * 64 + 32;

        // Simulate kB already pre-loaded into LoadsInFlight (RAM-only, NOT in RenderDirty).
        world.TryGetForRender(kB, out _);
        c.True(world.LoadsInFlight.Contains(kB) && !world.RenderDirty.Contains(kB),
            "pre-loaded neighbor starts in LoadsInFlight without a RenderDirty entry");

        var planner = new LodRadialDemandPlanner(sectorCount: 1, outstandingLimit: 8, requestsPerFrame: 8);
        var liveMeshes = new HashSet<long>();
        var inFlightMeshes = new HashSet<long>();
        Predicate<long> ready = liveMeshes.Contains;
        // Exact renderer pending predicate: mesh obligations only, not side-only LoadsInFlight.
        Predicate<long> pending = k => world.RenderDirty.Contains(k) || inFlightMeshes.Contains(k);
        Predicate<long> terminal = world.LoadFailed.Contains;
        Func<long, bool> request = k =>
        {
            bool added = world.RenderDirty.Add(k);
            if (!world.Sections.ContainsKey(k) && world.RequestAsyncLoad != null
                && world.AvailableDataSet.Contains(k)
                && !world.LoadFailed.Contains(k) && !world.LoadsInFlight.Contains(k))
            {
                world.TryGetForRender(k, out _);
            }
            return added;
        };

        planner.Pump(world.AvailableDataSet, world.AvailableDataRevision, LodWorld.DetailPolicyRevision,
            camX, camZ, 0, 2048, ready, pending, terminal, request, nowMs: 1000);
        c.True(planner.ContainsCandidate(kA) && planner.ContainsCandidate(kB),
            "planner exposes active candidate membership in O(1)");
        c.True(world.RenderDirty.Contains(kA) && world.RenderDirty.Contains(kB),
            "side-only pre-load does not suppress radial admission of kB");
        c.Eq(2, planner.RequestsStarted, "both kA and kB admitted on the first pass");
        c.Eq(2, diskReads.Count, "kB reuses its in-flight read with no duplicate disk request");

        // Install both sections and verify single-trip completion + eviction safety.
        world.InstallLoaded(kA, Fixtures.SolidSection());
        world.InstallLoaded(kB, Fixtures.SolidSection());
        world.EvictColdSections(camX, camZ, budget: 16);
        c.True(world.Sections.ContainsKey(kA) && world.Sections.ContainsKey(kB),
            "EvictColdSections never evicts in-range pre-loaded candidates");

        // Pumping again while both are still in RenderDirty does NOT re-admit them (single trip).
        planner.Pump(world.AvailableDataSet, world.AvailableDataRevision, LodWorld.DetailPolicyRevision,
            camX, camZ, 0, 2048, ready, pending, terminal, request, nowMs: 1050);
        c.Eq(2, planner.RequestsStarted, "no second admission trip after install");
    }

    static void EvictedDirtyKeyRestoresSingleTripOnReload(Check c)
    {
        // Direct behavioral check for ScheduleMeshJobs's Restore(best) fallback when a dirty key
        // was evicted from RAM before scheduling: TryTake pops it, TryGetForRender starts the async
        // reload, Restore preserves the dirty obligation and input revision, and after InstallLoaded
        // the scheduler takes it again without a second admission trip.
        var world = new LodWorld();
        var asyncLoads = new List<long>();
        world.RequestAsyncLoad = k => asyncLoads.Add(k);

        long key = LodWorld.SectionKey(0, 4, 4);
        world.InstallStoredKey(0, 4, 4, applyToParent: false);
        world.RenderDirty.Add(key);
        long initialInputRev = world.RenderDirty.InputRevision(key);
        long initialRenderRev = world.RenderDirty.Revision(key);

        var scheduler = new LodRenderDirtyScheduler();
        double camX = 4 * 64 + 32, camZ = 4 * 64 + 32;
        Predicate<long> keep = _ => true;
        Predicate<long> blocked = k => world.LoadsInFlight.Contains(k);

        scheduler.Refresh(world.RenderDirty, camX, camZ, LodWorld.DetailPolicyRevision, keep);
        c.True(scheduler.TryTake(world.RenderDirty, keep, blocked, 8, out long best) && best == key,
            "scheduler pops the evicted dirty key");
        c.False(world.TryGetForRender(best, out _), "evicted section is not resident yet");
        c.True(world.LoadsInFlight.Contains(best), "TryGetForRender started an async load");
        c.Eq(1, asyncLoads.Count, "exactly one async load issued");

        world.RenderDirty.Restore(best);
        c.True(world.RenderDirty.Contains(best), "Restore keeps the exact dirty obligation queued");
        c.Eq(initialInputRev, world.RenderDirty.InputRevision(best), "Restore preserves input revision");
        c.Eq(initialRenderRev, world.RenderDirty.Revision(best), "Restore preserves render revision");

        // While loading, RenderDirtyBlocked prevents re-popping even after next-frame Refresh.
        scheduler.Refresh(world.RenderDirty, camX, camZ, LodWorld.DetailPolicyRevision, keep);
        c.False(scheduler.TryTake(world.RenderDirty, keep, blocked, 8, out _),
            "scheduler skips key while its reload is in flight");

        // Once installed, next-frame Refresh + TryTake pops the same obligation immediately without any re-Add.
        world.InstallLoaded(best, Fixtures.SolidSection());
        scheduler.Refresh(world.RenderDirty, camX, camZ, LodWorld.DetailPolicyRevision, keep);
        c.True(scheduler.TryTake(world.RenderDirty, keep, blocked, 8, out long readyKey) && readyKey == key,
            "scheduler immediately takes the restored obligation after InstallLoaded");
        c.True(world.TryGetForRender(readyKey, out _), "section is now resident on the first scheduling pass");
        c.Eq(1, asyncLoads.Count, "no duplicate disk read");
    }

    static void LargeJumpDetectionAndWobbleNoOp(Check c)
    {
        LodTravelDemandState state = default;

        // 1. Frame-1 (0,0,0) with playerReady=false and non-finite coordinates never anchor or jump.
        c.False(state.ObserveCamera(playerReady: false, 0, 0, out _), "unready Frame-1 pose ignored");
        c.False(state.HasValidAnchor, "anchor stays unset while playerReady is false");
        c.False(state.ObserveCamera(playerReady: true, double.NaN, 100, out _), "NaN pose ignored");
        c.False(state.HasValidAnchor, "NaN pose never sets anchor");

        // 2. First valid pose sets baseline with 0 jumps.
        c.False(state.ObserveCamera(playerReady: true, 512_000, 512_000, out _),
            "first valid pose establishes baseline without jumping");
        c.True(state.HasValidAnchor, "valid pose sets anchor");
        c.Eq(0L, state.DemandGeneration, "baseline starts at demandGeneration 0");

        // 3. 1000 frames of +-1-block camera wobble + 1000 frames of 20-block/frame walking (20,000 blocks total).
        for (int i = 0; i < 1000; i++)
        {
            double wobble = (i & 1) == 0 ? 1.0 : -1.0;
            c.False(state.ObserveCamera(true, 512_000 + wobble, 512_000 - wobble, out _),
                "wobble never triggers a large jump");
        }
        double walkX = 512_000;
        for (int i = 0; i < 1000; i++)
        {
            walkX += 20.0;
            c.False(state.ObserveCamera(true, walkX, 512_000, out _),
                "continuous flight never accumulates into a fake jump");
        }
        c.Eq(0L, state.DemandGeneration, "zero demand generation bumps across wobble and flight");
        c.Eq(0L, state.LargeJumpCount, "zero jumps recorded across wobble and flight");

        // 4. Fast flight (60 blocks/frame < 64) never accumulates into a jump,
        //    and exact threshold boundary: 2047.9 does not jump; 2048.0 does.
        double fastX = state.AnchorX;
        for (int i = 0; i < 100; i++)
        {
            fastX += 60.0;
            c.False(state.ObserveCamera(true, fastX, 512_000, out _),
                "fast flight below 64 blocks/frame never triggers a teleport burst");
        }
        c.Eq(0L, state.DemandGeneration, "fast flight leaves demandGeneration at 0");

        double baseX = state.AnchorX;
        c.False(state.ObserveCamera(true, baseX + 2047.9, 512_000, out _),
            "displacement just below 2048 blocks does not trigger");
        c.Eq(0L, state.DemandGeneration, "generation unchanged below threshold");
        // One normal frame resets any pending burst origin before the exact 2048 test.
        c.False(state.ObserveCamera(true, state.AnchorX, 512_000, out _), "steady frame resets burst origin");

        baseX = state.AnchorX;
        c.True(state.ObserveCamera(true, baseX + 2048.0, 512_000, out double jumpDist),
            "exactly 2048-block displacement triggers a large jump");
        c.Eq(1L, state.DemandGeneration, "jump bumps demandGeneration to 1");
        c.Eq(1L, state.LargeJumpCount, "jump increments LargeJumpCount");
        c.True(Math.Abs(jumpDist - 2048.0) < 1e-6, "reports accurate jump distance");

        // 5. Sub-tick interpolated 2,100-block teleport across 4 consecutive frames (525 blocks/frame)
        //    still triggers cleanly on frame 4 with total displacement 2,100.
        double interpStartZ = state.AnchorZ;
        c.False(state.ObserveCamera(true, state.AnchorX, interpStartZ + 525.0, out _), "interp frame 1/4");
        c.False(state.ObserveCamera(true, state.AnchorX, interpStartZ + 1050.0, out _), "interp frame 2/4");
        c.False(state.ObserveCamera(true, state.AnchorX, interpStartZ + 1575.0, out _), "interp frame 3/4");
        c.True(state.ObserveCamera(true, state.AnchorX, interpStartZ + 2100.0, out double interpDist),
            "4-frame interpolated 2,100-block teleport triggers on frame 4");
        c.True(Math.Abs(interpDist - 2100.0) < 1e-6, "interpolated jump reports full 2,100-block displacement");
        c.Eq(2L, state.DemandGeneration, "interpolated jump bumps demandGeneration to 2");

        // 6. Invalid/unsynced pose between B and return-to-A preserves last valid anchor at B,
        //    and immediate A->B->A return triggers without any artificial cooldown.
        double anchorBX = state.AnchorX;
        double anchorBZ = state.AnchorZ;
        c.False(state.ObserveCamera(playerReady: false, 0, 0, out _),
            "transient invalid (0,0,0) pose after jump does not trigger or corrupt anchor");
        c.True(state.HasValidAnchor && state.AnchorX == anchorBX && state.AnchorZ == anchorBZ,
            "last accepted valid coordinates at B stay intact across an invalid frame");
        c.True(state.ObserveCamera(true, baseX, interpStartZ, out _),
            "immediate return jump B->A triggers with no cooldown");
        c.Eq(3L, state.DemandGeneration, "return jump bumps demandGeneration to 3");

        // 6. Reset clears anchor and generation.
        state.Reset();
        c.False(state.HasValidAnchor, "Reset clears HasValidAnchor");
        c.Eq(0L, state.DemandGeneration, "Reset clears DemandGeneration");
        c.Eq(0L, state.LargeJumpCount, "Reset clears LargeJumpCount");
    }

    static void TravelPolicyMarginParentGateAndCap(Check c)
    {
        double camX = 512_000.0;
        double camZ = 512_000.0;
        double l1Threshold = LodWorld.ThresholdForLevel(1);
        int foundationRadius = (int)Math.Ceiling(l1Threshold);

        // 1. L0 section inside 1.15x transition margin is kept; far-away L0 is rejected.
        int nearSx = (int)((camX + l1Threshold * 1.10) / 64.0);
        long nearL0 = LodWorld.SectionKey(0, nearSx, (int)(camZ / 64.0));
        c.True(LodTravelDemandPolicy.ShouldKeepKey(nearL0, camX, camZ, 4096, foundationRadius),
            "L0 within 1.15x transition margin stays eligible");

        int farSx = (int)((camX + l1Threshold * 3.0) / 64.0);
        long farL0 = LodWorld.SectionKey(0, farSx, (int)(camZ / 64.0));
        c.False(LodTravelDemandPolicy.ShouldKeepKey(farL0, camX, camZ, 4096, foundationRadius),
            "far-away L0 well outside transition margin is obsolete");

        // 2. Parent-gate edge case: L0 child whose own near edge is slightly past 1.15*threshold,
        //    but whose L1 parent's near edge is inside 1.15*threshold, is kept.
        int parentFootprint = LodWorld.KeyFootprintBlocks(LodWorld.SectionKey(1, 0, 0)); // 128
        int parentSx = 4020;
        int parentSz = (int)Math.Floor(camZ / parentFootprint);
        long parentKey = LodWorld.SectionKey(1, parentSx, parentSz);
        long farChildL0 = LodWorld.ChildKey(parentKey, 1, 0); // +64 blocks farther than parent's near edge
        double parentMinX = parentSx * (double)parentFootprint;
        // Position camera so parent near edge is 32 blocks inside the margin and far child is 32 blocks past it.
        double edgeCamX = parentMinX - (l1Threshold * LodTravelDemandPolicy.TransitionMargin - 32.0);
        double childDist = Math.Sqrt(LodWorld.NearestDistanceSqTo(farChildL0, edgeCamX, camZ));
        double parentDist = Math.Sqrt(LodWorld.NearestDistanceSqTo(parentKey, edgeCamX, camZ));
        c.True(parentDist < l1Threshold * LodTravelDemandPolicy.TransitionMargin
            && childDist > l1Threshold * LodTravelDemandPolicy.TransitionMargin,
            "fixture places parent inside margin and far child slightly beyond it");
        c.True(LodTravelDemandPolicy.ShouldKeepKey(farChildL0, edgeCamX, camZ, 4096, foundationRadius),
            "far immediate child of a descending parent gate is preserved");

        // 3. FarViewDistanceCap=0 (unlimited) preserves distant L6 coarse roots while rejecting distant L0.
        long distantL6 = LodWorld.SectionKey(LodWorld.MaxLevel,
            (int)((camX + 20_000) / LodWorld.KeyFootprintBlocks(LodWorld.SectionKey(LodWorld.MaxLevel, 0, 0))),
            (int)(camZ / LodWorld.KeyFootprintBlocks(LodWorld.SectionKey(LodWorld.MaxLevel, 0, 0))));
        long distantL0 = LodWorld.SectionKey(0, (int)((camX + 20_000) / 64), (int)(camZ / 64));
        c.True(LodTravelDemandPolicy.ShouldKeepKey(distantL6, camX, camZ, 0, foundationRadius),
            "unlimited view cap protects distant L6 coarse roots");
        c.False(LodTravelDemandPolicy.ShouldKeepKey(distantL0, camX, camZ, 0, foundationRadius),
            "unlimited view cap still rejects distant L0");

        // 4. Positive FarViewDistanceCap rejects even L6 beyond cap * 1.15 + SectionBlocks.
        c.False(LodTravelDemandPolicy.ShouldKeepKey(distantL6, camX, camZ, 4096, foundationRadius),
            "finite view cap rejects keys far beyond 1.15x cap");
    }

    static void RequiredLoadsPromotionAndRemoteReleaseInvariant(Check c)
    {
        var world = new LodWorld();
        var loadRequests = new List<long>();
        world.RequestAsyncLoad = k => loadRequests.Add(k);

        long kSpecPromote = LodWorld.SectionKey(0, 10, 10);
        long kDirectReq = LodWorld.SectionKey(0, 11, 10);
        long kResident = LodWorld.SectionKey(0, 12, 10);
        long kFailed = LodWorld.SectionKey(0, 13, 10);
        long kSynthAncestor = LodWorld.ParentKey(kSpecPromote); // synthetic only, not in AvailableDataSet

        world.InstallStoredKey(0, 10, 10, applyToParent: false);
        world.InstallStoredKey(0, 11, 10, applyToParent: false);
        world.InstallStoredKey(0, 12, 10, applyToParent: false);
        world.InstallStoredKey(0, 13, 10, applyToParent: false);
        world.InstallLoaded(kResident, Fixtures.SolidSection());
        world.LoadFailed.Add(kFailed);

        // Resident, synthetic ancestor, and LoadFailed keys never enter RequiredLoads.
        c.True(world.EnsureResident(kResident), "resident key proceeds immediately");
        c.True(world.EnsureResident(kSynthAncestor), "synthetic ancestor proceeds immediately");
        c.True(world.EnsureResident(kFailed), "LoadFailed key proceeds without blocking");
        c.Eq(0, world.RequiredLoads.Count, "none of resident/synthetic/failed leak into RequiredLoads");

        // Direct EnsureResident starts async load and records RequiredLoads.
        c.False(world.EnsureResident(kDirectReq), "non-resident available key awaits load");
        c.True(world.LoadsInFlight.Contains(kDirectReq) && world.RequiredLoads.Contains(kDirectReq),
            "EnsureResident marks newly started load as required");

        // Speculative load promoted to required without duplicate request.
        c.False(world.TryGetForRender(kSpecPromote, out _), "speculative render load starts");
        c.False(world.RequiredLoads.Contains(kSpecPromote), "speculative load is not required yet");
        int countBeforePromote = loadRequests.Count;
        c.False(world.EnsureResident(kSpecPromote), "EnsureResident promotes pending speculative load");
        c.True(world.RequiredLoads.Contains(kSpecPromote), "promoted key is now in RequiredLoads");
        c.Eq(countBeforePromote, loadRequests.Count, "promotion issues no duplicate read");

        // Live-data-won + racing null does NOT poison LoadFailed, and releases RequiredLoads.
        world.Sections[kDirectReq] = Fixtures.SolidSection();
        c.False(world.InstallLoaded(kDirectReq, null), "racing null loses to live resident section");
        c.False(world.LoadFailed.Contains(kDirectReq), "live-data-won prevents LoadFailed poisoning");
        c.False(world.RequiredLoads.Contains(kDirectReq) || world.LoadsInFlight.Contains(kDirectReq),
            "InstallLoaded clears both RequiredLoads and LoadsInFlight");

        // Normal install releases RequiredLoads.
        c.True(world.InstallLoaded(kSpecPromote, Fixtures.SolidSection()), "promoted load installs");
        c.Eq(0, world.RequiredLoads.Count, "RequiredLoads empty after settle");
        c.Eq(0, world.LoadsInFlight.Count, "LoadsInFlight empty after settle");

        // CancelLoaded clears LoadsInFlight ONLY, never touching LoadFailed.
        long kCancel = LodWorld.SectionKey(0, 14, 10);
        world.InstallStoredKey(0, 14, 10, applyToParent: false);
        world.TryGetForRender(kCancel, out _);
        world.CancelLoaded(kCancel);
        c.False(world.LoadsInFlight.Contains(kCancel), "CancelLoaded clears LoadsInFlight");
        c.False(world.LoadFailed.Contains(kCancel), "CancelLoaded never poisons LoadFailed");

        // Every LodRemoteKeySet release path preserves RequiredLoads ⊆ LoadsInFlight.
        var remote = new LodRemoteKeySet(world);
        world.RequestAsyncLoad = k => { remote.WantFromRemote(k); };
        long kOffer = LodWorld.SectionKey(0, 20, 10);
        long kRetryLocal = LodWorld.SectionKey(0, 21, 10);
        long kInstalled = LodWorld.SectionKey(0, 22, 10);
        long kRetryNet = LodWorld.SectionKey(0, 23, 10);
        long kUnavailResident = LodWorld.SectionKey(0, 24, 10);
        long kUnavailMissing = LodWorld.SectionKey(0, 25, 10);

        // Offer clears an existing local in-flight + required marker.
        world.InstallStoredKey(0, 20, 10, applyToParent: false);
        world.EnsureResident(kOffer);
        c.True(world.RequiredLoads.Contains(kOffer), "kOffer starts in RequiredLoads");
        remote.AddRemoteKeys(new[] { kOffer });
        c.True(world.RequiredLoads.IsSubsetOf(world.LoadsInFlight) && !world.RequiredLoads.Contains(kOffer),
            "Offer maintains RequiredLoads ⊆ LoadsInFlight");

        remote.AddRemoteKeys(new[] { kRetryLocal, kInstalled, kRetryNet, kUnavailResident, kUnavailMissing });
        foreach (long k in new[] { kRetryLocal, kInstalled, kRetryNet, kUnavailResident, kUnavailMissing })
            world.EnsureResident(k);
        c.Eq(5, world.RequiredLoads.Count, "all 5 remote-backed EnsureResident calls tracked");

        remote.CompleteLocalOffer(kRetryLocal, LodLocalOfferOutcome.RetryableMiss);
        c.True(world.RequiredLoads.IsSubsetOf(world.LoadsInFlight), "CompleteLocalOffer(RetryableMiss) maintains invariant");
        remote.MarkInstalled(kInstalled);
        c.True(world.RequiredLoads.IsSubsetOf(world.LoadsInFlight), "MarkInstalled maintains invariant");
        remote.MarkRetryable(kRetryNet);
        c.True(world.RequiredLoads.IsSubsetOf(world.LoadsInFlight), "MarkRetryable maintains invariant");
        world.Sections[kUnavailResident] = Fixtures.SolidSection();
        remote.MarkUnavailable(kUnavailResident);
        c.True(world.RequiredLoads.IsSubsetOf(world.LoadsInFlight), "MarkUnavailable(resident) maintains invariant");
        remote.MarkUnavailable(kUnavailMissing);
        c.True(world.RequiredLoads.IsSubsetOf(world.LoadsInFlight), "MarkUnavailable(missing) maintains invariant");
        c.Eq(0, world.RequiredLoads.Count, "RequiredLoads is completely empty after all remote releases");
    }

    static void SaturatedAbaTeleportLoadDrainAndNullMatrix(Check c)
    {
        var api = CheckBlockApi.Create((10, "game:rock-granite"), (20, "game:soil-medium-none"));
        var pipeline = new LodPipeline(api, new CaptureLogger(), (_, _, _, _) => (0, 0),
            tintSlotFor: b => (byte)(b.BlockId == 10 ? 1 : 2),
            stableColorFor: b => b.BlockId == 10 ? 0x00111111 : 0x00222222);

        using var store = new LodStore(new CaptureLogger());
        static LodSection MakeDeferred(string code)
        {
            var s = new LodSection();
            s.FindOrAddPaletteEntry(blockId: 0, color: 0, flags: 0, tintSlot: 0);
            s.SetColumn(0, new[] { LodSection.PackRun(0, 10, 0) });
            s.PendingPaletteCodes = new[] { code };
            return s;
        }

        // Pre-warm rock-granite (id 10); leave soil-medium-none (id 20) cold.
        var sectionsByKey = new Dictionary<long, LodSection?>();
        using var storage = new LodStorageThread(store, _ => { });
        storage.SetLoader(key => sectionsByKey.GetValueOrDefault(key));
        pipeline.AttachStorageForChecks(store, storage);
        pipeline.World.RequestAsyncLoad = key =>
        {
            long reqId = pipeline.World.RegisterLocalLoadRequest(key);
            storage.RequestLoad(key, reqId);
        };
        store.ResolvePendingPalette(MakeDeferred("game:rock-granite"), api.World);

        // Site A around (640, 640); Site B around (64000, 640).
        long kColdObsoleteA = LodWorld.SectionKey(0, 10, 10);
        long kNullObsoleteA = LodWorld.SectionKey(0, 11, 10);
        long kRequiredA = LodWorld.SectionKey(0, 12, 10);
        long kReturnA = LodWorld.SectionKey(0, 13, 10);
        long kValidB = LodWorld.SectionKey(0, 1000, 10);
        long kNullEligibleB = LodWorld.SectionKey(0, 1001, 10);
        long kStaleReroute = LodWorld.SectionKey(0, 1002, 10);
        long kTickObsolete = LodWorld.SectionKey(0, 14, 10);

        foreach (long k in new[] { kColdObsoleteA, kNullObsoleteA, kRequiredA, kReturnA, kValidB, kNullEligibleB, kStaleReroute, kTickObsolete })
            pipeline.World.InstallStoredKey(LodWorld.KeyLevel(k), LodWorld.KeySx(k), LodWorld.KeySz(k), applyToParent: false);

        sectionsByKey[kColdObsoleteA] = MakeDeferred("game:soil-medium-none"); // COLD!
        sectionsByKey[kNullObsoleteA] = null;
        sectionsByKey[kRequiredA] = MakeDeferred("game:rock-granite");
        sectionsByKey[kReturnA] = MakeDeferred("game:rock-granite");
        sectionsByKey[kValidB] = MakeDeferred("game:rock-granite");
        sectionsByKey[kNullEligibleB] = null;
        sectionsByKey[kStaleReroute] = null;
        sectionsByKey[kTickObsolete] = MakeDeferred("game:rock-granite");

        double camX = 10 * 64 + 32, camZ = 10 * 64 + 32;
        int foundationRadius = (int)Math.Ceiling(LodWorld.ThresholdForLevel(1));
        pipeline.ShouldKeepTravelDecodedLoad = key =>
            LodTravelDemandPolicy.ShouldKeepKey(key, camX, camZ, 4096, foundationRadius);

        // Request at site A (gen 0): cold obsolete head, obsolete null, required load (promoted!).
        pipeline.World.TryGetForRender(kColdObsoleteA, out _);
        pipeline.World.TryGetForRender(kNullObsoleteA, out _);
        pipeline.World.TryGetForRender(kRequiredA, out _);
        pipeline.World.EnsureResident(kRequiredA); // promote speculative load to required!
        WaitFor(() => storage.PendingLoadResults == 3);

        // Jump A -> B (gen 1) and also queue a destination valid load + destination null miss.
        camX = 1000 * 64 + 32;
        pipeline.World.CurrentDemandGeneration = 1;
        pipeline.World.TryGetForRender(kValidB, out _);
        pipeline.World.TryGetForRender(kNullEligibleB, out _);
        WaitFor(() => storage.PendingLoadResults == 5);

        // Also test Sol's stale local attempt after remote reroute:
        // local load starts -> ReleaseInFlight + newer remote LoadsInFlight -> late local null arrives.
        pipeline.World.TryGetForRender(kStaleReroute, out _);
        WaitFor(() => storage.PendingLoadResults == 6);
        pipeline.World.ReleaseInFlight(kStaleReroute);
        pipeline.World.LoadsInFlight.Add(kStaleReroute); // simulate newer remote fetch owning the slot

        // Drain on one frame. Discard the obsolete head before palette work, then process
        // required A, valid B, and eligible null B while preserving the remote reroute.
        long fakeClock = 0;
        int installed = pipeline.PumpReadyLoadInstalls(4 * 1024 * 1024, 10.0, 8, () => fakeClock);
        c.Eq(3, installed, "installs required A + valid B + eligible null B in the same pass behind cold obsolete head");
        c.Eq(0L, pipeline.InstallTotals.ColdItems, "cold obsolete head does not count as a cold install");
        c.True(sectionsByKey[kColdObsoleteA]!.PendingPaletteCodes != null,
            "cold obsolete head is discarded without resolving its palette");
        c.Eq(2L, pipeline.TravelDiscardedLoads, "discarded both cold obsolete valid and obsolete null loads");
        c.Eq(1L, pipeline.StaleLoadResultsDropped, "stale rerouted local null dropped without touching newer attempt");
        c.False(pipeline.World.Sections.ContainsKey(kColdObsoleteA), "obsolete cold A was not installed");
        c.False(pipeline.World.LoadFailed.Contains(kColdObsoleteA), "obsolete cold A did not poison LoadFailed");
        c.False(pipeline.World.LoadFailed.Contains(kNullObsoleteA), "obsolete null A did not poison LoadFailed");
        c.False(pipeline.World.LoadsInFlight.Contains(kColdObsoleteA) || pipeline.World.LoadsInFlight.Contains(kNullObsoleteA),
            "discarded obsolete keys cleared from LoadsInFlight and remain retryable");
        c.True(pipeline.World.Sections.ContainsKey(kRequiredA), "promoted RequiredLoads key installed despite jump");
        c.True(pipeline.World.Sections.ContainsKey(kValidB), "destination key installed");
        c.True(pipeline.World.LoadFailed.Contains(kNullEligibleB), "eligible destination null recorded in LoadFailed");
        c.True(pipeline.World.LoadsInFlight.Contains(kStaleReroute), "stale local null preserved newer remote LoadsInFlight");
        c.False(pipeline.World.LoadFailed.Contains(kStaleReroute), "stale local null did not poison LoadFailed");
        pipeline.World.ReleaseInFlight(kStaleReroute);

        // Rapid A -> B -> A return: queue kReturnA at gen 1 (from A), jump to B (gen 2), jump back to A (gen 3)
        // before draining -> live camera is at A, so kReturnA is REUSED and installed cleanly!
        camX = 10 * 64 + 32;
        pipeline.World.TryGetForRender(kReturnA, out _);
        WaitFor(() => storage.PendingLoadResults == 1);
        camX = 1000 * 64 + 32;
        pipeline.World.CurrentDemandGeneration = 2; // A -> B
        camX = 10 * 64 + 32;
        pipeline.World.CurrentDemandGeneration = 3; // B -> A before drain
        installed = pipeline.PumpReadyLoadInstalls(4 * 1024 * 1024, 10.0, 8, () => fakeClock);
        c.Eq(1, installed, "rapid A->B->A reuses queued A decoded result instead of discarding it");
        c.True(pipeline.World.Sections.ContainsKey(kReturnA), "returned-to-A section installed cleanly");

        // Tick fallback InstallLoadedSections also discards obsolete pre-jump results without poisoning LoadFailed.
        pipeline.World.TryGetForRender(kTickObsolete, out _);
        WaitFor(() => storage.PendingLoadResults == 1);
        camX = 1000 * 64 + 32;
        pipeline.World.CurrentDemandGeneration = 4;
        // Simulate frames stopping and verify that the latch still protects the first tick.
        var prevClock = pipeline.FrameInstallPumpClockMs;
        long tickFallbackClockMs = prevClock() + LodPipeline.FrameInstallPumpFallbackMs + 1;
        pipeline.FrameInstallPumpClockMs = () => tickFallbackClockMs;
        // The first tick after the frame pump above only consumes the one-shot latch.
        pipeline.Tick(scheduleLiveCaptures: false);
        c.Eq(1, storage.PendingLoadResults, "the obsolete result remains queued on the latch tick");
        c.True(pipeline.TickInstallFallbackAllowed,
            "once the latch tick has run and the window has lapsed, the fallback is allowed");
        pipeline.Tick(scheduleLiveCaptures: false);
        pipeline.FrameInstallPumpClockMs = prevClock;
        c.False(pipeline.World.Sections.ContainsKey(kTickObsolete), "tick fallback discarded obsolete load");
        c.False(pipeline.World.LoadFailed.Contains(kTickObsolete), "tick fallback did not poison LoadFailed");
        c.Eq(3L, pipeline.TravelDiscardedLoads, "tick fallback incremented TravelDiscardedLoads");
        c.Eq(0, pipeline.World.RequiredLoads.Count, "RequiredLoads is empty after settle");
        c.Eq(0, pipeline.World.LoadsInFlight.Count, "LoadsInFlight is empty after settle");

        // Saturated frame-pump discard caps (64-item count cap and 0.5 ms time cap) + null hook keep-all.
        int capItems = LodPipeline.MaxTravelLoadDiscardsPerFrame + 6;
        storage.LoadResultMaxItems = capItems + 16;
        camX = 10 * 64 + 32; // request at site A
        long[] satKeys = new long[capItems];
        // Populate the entire dictionary BEFORE enqueueing any storage reads so the worker never
        // reads sectionsByKey concurrently with mutations.
        for (int i = 0; i < capItems; i++)
        {
            satKeys[i] = LodWorld.SectionKey(0, 10 + (i % 8), 20 + (i / 8));
            pipeline.World.InstallStoredKey(0, 10 + (i % 8), 20 + (i / 8), applyToParent: false);
            sectionsByKey[satKeys[i]] = MakeDeferred("game:rock-granite");
        }
        for (int i = 0; i < capItems; i++)
            pipeline.World.TryGetForRender(satKeys[i], out _);
        WaitFor(() => storage.PendingLoadResults == capItems);

        camX = 1000 * 64 + 32;
        pipeline.World.CurrentDemandGeneration = 5;
        long beforeDiscards = pipeline.TravelDiscardedLoads;
        long beforeCountStops = pipeline.TravelLoadDiscardStops.Count;
        installed = pipeline.PumpReadyLoadInstalls(4 * 1024 * 1024, 10.0, 8, () => fakeClock);
        c.Eq(0, installed, "count-capped obsolete batch installs nothing");
        c.Eq(LodPipeline.MaxTravelLoadDiscardsPerFrame, (int)(pipeline.TravelDiscardedLoads - beforeDiscards),
            "frame pump caps travel discards at MaxTravelLoadDiscardsPerFrame");
        c.Eq(beforeCountStops + 1, pipeline.TravelLoadDiscardStops.Count,
            "hitting the frame discard cap records a travel discard Count stop");
        c.Eq(6, storage.PendingLoadResults, "remaining 6 obsolete loads stay queued for the next pass");

        // Deterministic 0.5 ms discard time cap: first discard starts at 0, second check sees +2 ms -> stops.
        long discardClockCalls = 0;
        long beforeTimeStops = pipeline.TravelLoadDiscardStops.Time;
        installed = pipeline.PumpReadyLoadInstalls(4 * 1024 * 1024, 10.0, 8, () =>
            ++discardClockCalls <= 2 ? 0 : System.Diagnostics.Stopwatch.Frequency / 500);
        c.Eq(0, installed, "time-capped discard pass installs nothing");
        c.Eq(beforeTimeStops + 1, pipeline.TravelLoadDiscardStops.Time,
            "exceeding 0.5 ms discard cap records a travel discard Time stop");
        c.Eq(5, storage.PendingLoadResults, "exactly one discard ran before time cap tripped");

        // Null ShouldKeepTravelDecodedLoad (dedicated server / no renderer) keeps and installs all remaining loads.
        pipeline.ShouldKeepTravelDecodedLoad = null;
        installed = pipeline.PumpReadyLoadInstalls(4 * 1024 * 1024, 10.0, 8, () => fakeClock);
        c.Eq(5, installed, "null travel-keep hook adopts every remaining load (server/no-renderer keep-all)");
        for (int i = capItems - 5; i < capItems; i++)
            c.True(pipeline.World.Sections.ContainsKey(satKeys[i]), "kept section became resident under null hook");
        c.Eq(0, pipeline.World.LoadsInFlight.Count, "all in-flight loads settled after null-hook drain");
    }

    static void TravelMeshCancellationPreUploadRejectAndLiveRepair(Check c)
    {
        double camX = 10 * 64 + 32, camZ = 10 * 64 + 32;
        int foundationRadius = (int)Math.Ceiling(LodWorld.ThresholdForLevel(1));
        Predicate<long> keep = k => LodTravelDemandPolicy.ShouldKeepKey(k, camX, camZ, 4096, foundationRadius);

        long kObsoleteA = LodWorld.SectionKey(0, 10, 10);
        long kCoarseShared = LodWorld.SectionKey(LodWorld.MaxLevel, 0, 0);
        long kDestB = LodWorld.SectionKey(0, 1000, 10);

        var cObsolete = new MeshCancellation();
        var cCoarse = new MeshCancellation();
        var cDest = new MeshCancellation();
        var active = new Dictionary<long, LodTerrainRenderer.ActiveMeshJobState>
        {
            [kObsoleteA] = new(1, 1, 1, 0, DemandGeneration: 0, cObsolete),
            [kCoarseShared] = new(2, 1, 1, 0, DemandGeneration: 0, cCoarse),
            [kDestB] = new(3, 1, 1, 0, DemandGeneration: 1, cDest),
        };

        // At gen 0 (no jump), zero cancellations even under wobble.
        c.Eq(0, LodTerrainRenderer.CancelObsoleteMeshJobsCore(active, 0, keep),
            "no mesh jobs cancelled before any large jump");

        // Jump A -> B (gen 1): kObsoleteA cancelled, kCoarseShared within cap kept, kDestB at gen 1 untouched.
        camX = 1000 * 64 + 32;
        // Place kCoarseShared near destination so it represents an overlapping coarse gate.
        long kCoarseNearB = LodWorld.SectionKey(LodWorld.MaxLevel,
            (int)(camX / LodWorld.KeyFootprintBlocks(kCoarseShared)), 0);
        active.Remove(kCoarseShared);
        active[kCoarseNearB] = new(2, 1, 1, 0, DemandGeneration: 0, cCoarse);

        int cancelled = LodTerrainRenderer.CancelObsoleteMeshJobsCore(active, 1, keep);
        c.Eq(1, cancelled, "only out-of-range pre-jump job is cancelled");
        c.True(cObsolete.IsSuperseded, "out-of-range job cancellation signalled");
        c.False(cCoarse.IsSuperseded, "overlapping coarse gate is NOT cancelled");
        c.False(cDest.IsSuperseded, "current-generation job is NOT cancelled");
        c.Eq(0, LodTerrainRenderer.CancelObsoleteMeshJobsCore(active, 1, keep),
            "re-running cancellation does not double-count already-superseded jobs");

        // Pre-upload reject check: finished pre-jump result at A is rejected at B,
        // but reused on rapid A->B->A return (gen 2, live camera back at A)!
        c.True(LodTerrainRenderer.IsTravelObsoleteMeshResult(kObsoleteA, 0, 1, keep),
            "finished pre-jump A mesh is travel-obsolete while at B");
        c.False(LodTerrainRenderer.IsTravelObsoleteMeshResult(kDestB, 1, 1, keep),
            "current-generation mesh is never travel-obsolete");
        c.False(LodTerrainRenderer.IsTravelObsoleteMeshResult(kCoarseNearB, 0, 1, keep),
            "overlapping coarse mesh is kept at B");

        camX = 10 * 64 + 32; // B -> A (gen 2)
        c.False(LodTerrainRenderer.IsTravelObsoleteMeshResult(kObsoleteA, 0, 2, keep),
            "finished pre-jump A mesh is reused on rapid A->B->A return");

        // Live-mesh repairs, opaqueWithheld backfills, and explicit arenaUploadFailed retries are
        // travel-exempt so A->B->A never strands an arenaUploadFailed retry or rebuilds a repair twice.
        c.True(LodTerrainRenderer.IsTravelExemptObligation(hasLiveMesh: true, false, false),
            "live-mesh repair is travel-exempt");
        c.True(LodTerrainRenderer.IsTravelExemptObligation(false, isOpaqueWithheld: true, false),
            "opaqueWithheld backfill is travel-exempt");
        c.True(LodTerrainRenderer.IsTravelExemptObligation(false, false, isArenaUploadFailed: true),
            "arenaUploadFailed explicit retry is travel-exempt");
        c.False(LodTerrainRenderer.IsTravelExemptObligation(false, false, false),
            "ordinary first build is NOT travel-exempt");
        Predicate<long> keepWithArenaRetry = k =>
            LodTerrainRenderer.IsTravelExemptObligation(false, false, isArenaUploadFailed: k == kObsoleteA)
            || keep(k);
        camX = 1000 * 64 + 32; // at B
        c.False(LodTerrainRenderer.IsTravelObsoleteMeshResult(kObsoleteA, 0, 1, keepWithArenaRetry),
            "explicit retry for an arenaUploadFailed section survives a jump and publishes cleanly");

        // Verify pooled buffer accounting on worker when a cancelled job returns a terminal result.
        using var worker = new LodWorker();
        var world = new LodWorld();
        var sec = Fixtures.SolidSection();
        var snap = SectionSnapshot.Of(sec, includeTextureSlots: false);
        var cancelFlag = new MeshCancellation();
        cancelFlag.MarkSuperseded();
        worker.EnqueueMesh(new MeshJob
        {
            WorldEpoch = 1,
            Key = kObsoleteA,
            JobId = 99,
            DemandGeneration = 0,
            Cancellation = cancelFlag,
            RenderRevision = 1,
            Self = snap,
            Neighbors = new SectionSnapshot?[8],
            EstimatedRetainedBytes = snap.EstimatedRetainedBytes,
            ReadyAtMilliseconds = Environment.TickCount64,
        });
        WaitFor(() => worker.PendingMeshResults == 1);
        c.True(worker.TryTakeMeshResult(out MeshResult? cancelledRes) && cancelledRes != null,
            "worker produces terminal superseded outcome for travel-cancelled job");
        c.True(cancelledRes!.Superseded, "result carries Superseded=true");
        c.Eq(0L, cancelledRes.DemandGeneration, "result carries originating DemandGeneration");
        worker.ReleaseMeshResult(cancelledRes);
        c.Eq(0L, worker.OutstandingMeshBytes, "outstanding bytes return to zero after release");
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
