namespace VintageHorizons;

/// <summary>
/// Admits persisted mesh demand as an orientation-independent outward refinement wave.
/// Each exact data key belongs to one radial lane. Nearby coarse coverage begins first;
/// nearby refinement and the next band's coarse coverage then advance together.
/// </summary>
internal sealed class LodRadialDemandPlanner
{
    internal const int DefaultSectorCount = 8;
    internal const int DefaultOutstandingLimit = 32;
    internal const int DefaultRequestsPerFrame = 8;
    internal const long DefaultWaveLookAheadDelayMs = 150;
    internal const int LookAheadReservedSlots = 2;
    internal const int AnchorBlocks = LodRenderDirtyScheduler.PriorityCellBlocks;
    internal const int UnlimitedPlanningRadius = LodWorld.MaxLevelThreshold;

    /// <summary>
    /// The farthest distance a cached join can plan for: the player's far-view cap
    /// (<c>.dlfar</c>, 0 = unlimited), never past the coarsest level's threshold. Shared with
    /// the loading telemetry so its measured footprint is the planner's footprint. A cap above
    /// <see cref="LodWorld.MaxLevelThreshold"/> is clamped here; the renderer's PlanRadialDemand
    /// still passes the raw cap to the outward planner, so the telemetry reports such a cap as
    /// truncated rather than silently changing scheduling.
    /// </summary>
    internal static int EffectivePlanningRadius(int farViewDistanceCap) =>
        farViewDistanceCap > 0
            ? Math.Min(farViewDistanceCap, LodWorld.MaxLevelThreshold)
            : LodWorld.MaxLevelThreshold;

    readonly int sectorCount;
    readonly int outstandingLimit;
    readonly int requestsPerFrame;
    readonly List<Candidate>[] lanes;
    readonly HashSet<long> candidateKeys = new();
    readonly Dictionary<long, int> admitted = new();
    readonly List<long> completedAdmissions = new();

    int sourceRevision = int.MinValue;
    int detailRevision = int.MinValue;
    int anchorX = int.MinValue;
    int anchorZ = int.MinValue;
    int innerRadius = int.MinValue;
    int outerRadius = int.MinValue;
    int nextSector;
    int stalledWave = -1;
    long stalledSinceMs = -1;

    readonly record struct Candidate(long Key, int Wave, double DistanceSq);

    internal LodRadialDemandPlanner(
        int sectorCount = DefaultSectorCount,
        int outstandingLimit = DefaultOutstandingLimit,
        int requestsPerFrame = DefaultRequestsPerFrame)
    {
        this.sectorCount = Math.Max(1, sectorCount);
        this.outstandingLimit = Math.Max(1, outstandingLimit);
        this.requestsPerFrame = Math.Max(1, requestsPerFrame);
        lanes = Enumerable.Range(0, this.sectorCount).Select(_ => new List<Candidate>()).ToArray();
    }

    internal int RequiredCount { get; private set; }
    internal int ReadyCount { get; private set; }
    internal int PendingCount => admitted.Count;
    internal bool ContainsCandidate(long key) => candidateKeys.Contains(key);
    internal int RequestsStarted { get; private set; }
    internal int RebuildCount { get; private set; }
    internal int CurrentWave { get; private set; } = -1;
    // Read-only stall diagnostics for wave-barrier look-ahead (zero scheduling effect).
    internal long LookAheadWaitFrames { get; private set; }
    internal long LookAheadBudgetBlocked { get; private set; }
    internal long LookAheadSameLaneBlocked { get; private set; }
    internal long LookAheadNoNextWave { get; private set; }
    internal long LookAheadAdmitted { get; private set; }

    /// <summary>
    /// Rebuilds the lane index if inputs changed and retires completed/terminal admissions
    /// without starting new work. Call on both planners before computing shared-budget loans
    /// so freshly freed outward slots are immediately claimable by foundation demand.
    /// </summary>
    internal void PrepareAdmissions(
        IEnumerable<long> availableData,
        int currentSourceRevision,
        int currentDetailRevision,
        double cameraX,
        double cameraZ,
        int requestedInnerRadius,
        int requestedOuterRadius,
        Predicate<long> ready,
        Predicate<long> pending,
        Predicate<long> terminal)
    {
        int nextAnchorX = CellFor(cameraX);
        int nextAnchorZ = CellFor(cameraZ);
        int boundedInner = Math.Max(0, requestedInnerRadius);
        int boundedOuter = Math.Max(boundedInner + LodSection.SectionBlocks, requestedOuterRadius);
        if (currentSourceRevision != sourceRevision
            || currentDetailRevision != detailRevision
            || nextAnchorX != anchorX
            || nextAnchorZ != anchorZ
            || boundedInner != innerRadius
            || boundedOuter != outerRadius)
        {
            Rebuild(availableData, currentSourceRevision, currentDetailRevision,
                cameraX, cameraZ, nextAnchorX, nextAnchorZ, boundedInner, boundedOuter);
        }

        RefreshAdmissions(ready, pending, terminal);
    }

    internal void Pump(
        IEnumerable<long> availableData,
        int currentSourceRevision,
        int currentDetailRevision,
        double cameraX,
        double cameraZ,
        int requestedInnerRadius,
        int requestedOuterRadius,
        Predicate<long> ready,
        Predicate<long> pending,
        Predicate<long> terminal,
        Func<long, bool> request,
        long nowMs = 0,
        int? outstandingLimitOverride = null,
        int? requestsPerFrameOverride = null,
        bool collectStallDiagnostics = false)
    {
        PrepareAdmissions(availableData, currentSourceRevision, currentDetailRevision,
            cameraX, cameraZ, requestedInnerRadius, requestedOuterRadius,
            ready, pending, terminal);

        int effectiveOutstanding = Math.Max(0, outstandingLimitOverride ?? outstandingLimit);
        int effectiveRequestsPerFrame = Math.Max(0, requestsPerFrameOverride ?? requestsPerFrame);
        int capacity = Math.Max(0, effectiveOutstanding - admitted.Count);
        int requestBudget = Math.Min(effectiveRequestsPerFrame, capacity);

        int minimumWave = MinimumUnresolvedWave(ready, terminal);
        CurrentWave = minimumWave == int.MaxValue ? -1 : minimumWave;
        if (minimumWave == int.MaxValue)
        {
            stalledWave = -1;
            stalledSinceMs = -1;
        }
        else if (requestBudget > 0)
        {
            bool sawRequestableAtMin = false;
            while (requestBudget > 0)
            {
                minimumWave = MinimumUnresolvedWave(ready, terminal);
                CurrentWave = minimumWave == int.MaxValue ? -1 : minimumWave;
                if (minimumWave == int.MaxValue) break;

                bool startedAny = false;
                for (int offset = 0; offset < sectorCount && requestBudget > 0; offset++)
                {
                    int sector = (nextSector + offset) % sectorCount;
                    if (!TryFindRequestable(sector, minimumWave,
                        ready, pending, terminal, out long key, out int keyWave)) continue;
                    sawRequestableAtMin = true;
                    if (!request(key)) continue;

                    admitted[key] = keyWave;
                    RequestsStarted++;
                    requestBudget--;
                    startedAny = true;
                }

                nextSector = (nextSector + 1) % sectorCount;
                if (!startedAny) break;
            }

            if (sawRequestableAtMin || minimumWave == int.MaxValue)
            {
                stalledWave = -1;
                stalledSinceMs = -1;
            }
            else
            {
                // Every unresolved item at minimumWave is pending (not rejected): track continuous
                // stall and allow bounded one-wave look-ahead in other lanes after 150 ms while
                // keeping two slots reserved for minimumWave retries.
                if (stalledWave != minimumWave)
                {
                    stalledWave = minimumWave;
                    stalledSinceMs = nowMs;
                    if (collectStallDiagnostics) LookAheadWaitFrames++;
                }
                else if (nowMs - stalledSinceMs < DefaultWaveLookAheadDelayMs)
                {
                    if (collectStallDiagnostics) LookAheadWaitFrames++;
                }
                else
                {
                    int lookAheadBudget = Math.Min(requestBudget,
                        Math.Max(0, effectiveOutstanding - admitted.Count - LookAheadReservedSlots));
                    int lookAheadWave = minimumWave + 1;
                    if (lookAheadBudget <= 0)
                    {
                        if (collectStallDiagnostics) LookAheadBudgetBlocked++;
                    }
                    else
                    {
                        int admittedNow = 0;
                        while (lookAheadBudget > 0)
                        {
                            bool startedAny = false;
                            for (int offset = 0; offset < sectorCount && lookAheadBudget > 0; offset++)
                            {
                                int sector = (nextSector + offset) % sectorCount;
                                if (!TryFindRequestable(sector, lookAheadWave,
                                    ready, pending, terminal, out long key, out int keyWave)) continue;
                                if (!request(key)) continue;

                                admitted[key] = keyWave;
                                RequestsStarted++;
                                admittedNow++;
                                lookAheadBudget--;
                                startedAny = true;
                            }

                            nextSector = (nextSector + 1) % sectorCount;
                            if (!startedAny) break;
                        }
                        if (collectStallDiagnostics)
                        {
                            if (admittedNow > 0)
                            {
                                LookAheadAdmitted += admittedNow;
                            }
                            else if (HasBlockedCandidateAtWave(lookAheadWave, ready, pending, terminal))
                            {
                                LookAheadSameLaneBlocked++;
                            }
                            else
                            {
                                LookAheadNoNextWave++;
                            }
                        }
                    }
                }
            }
        }

        CountReady(ready, terminal);
    }

    void Rebuild(
        IEnumerable<long> availableData,
        int currentSourceRevision,
        int currentDetailRevision,
        double cameraX,
        double cameraZ,
        int nextAnchorX,
        int nextAnchorZ,
        int boundedInner,
        int boundedOuter)
    {
        foreach (List<Candidate> lane in lanes) lane.Clear();
        candidateKeys.Clear();

        double innerSq = boundedInner * (double)boundedInner;
        double outerSq = boundedOuter * (double)boundedOuter;
        foreach (long key in availableData)
        {
            int level = LodWorld.KeyLevel(key);
            double distanceSq = LodWorld.NearestDistanceSqTo(key, cameraX, cameraZ);
            if (distanceSq > outerSq || FarthestDistanceSqTo(key, cameraX, cameraZ) < innerSq) continue;

            int wanted = LodWorld.WantedLevelForSq(distanceSq);
            if (level < wanted) continue;

            int wave = wanted + (LodWorld.MaxLevel - level);
            int sector = SectorFor(key, cameraX, cameraZ, sectorCount);
            lanes[sector].Add(new Candidate(key, wave, distanceSq));
            candidateKeys.Add(key);
        }

        foreach (List<Candidate> lane in lanes)
        {
            lane.Sort(static (left, right) =>
            {
                int wave = left.Wave.CompareTo(right.Wave);
                if (wave != 0) return wave;
                int distance = left.DistanceSq.CompareTo(right.DistanceSq);
                return distance != 0 ? distance : left.Key.CompareTo(right.Key);
            });
        }

        completedAdmissions.Clear();
        foreach (long key in admitted.Keys)
        {
            if (!candidateKeys.Contains(key)) completedAdmissions.Add(key);
        }
        foreach (long key in completedAdmissions) admitted.Remove(key);
        // Keep admitted wave tags synced to the rebuilt camera/detail policy.
        foreach (List<Candidate> lane in lanes)
        {
            foreach (Candidate candidate in lane)
            {
                if (admitted.ContainsKey(candidate.Key)) admitted[candidate.Key] = candidate.Wave;
            }
        }

        sourceRevision = currentSourceRevision;
        detailRevision = currentDetailRevision;
        anchorX = nextAnchorX;
        anchorZ = nextAnchorZ;
        innerRadius = boundedInner;
        outerRadius = boundedOuter;
        stalledWave = -1;
        stalledSinceMs = -1;
        RequiredCount = candidateKeys.Count;
        RebuildCount++;
    }

    void RefreshAdmissions(Predicate<long> ready, Predicate<long> pending, Predicate<long> terminal)
    {
        completedAdmissions.Clear();
        foreach (long key in admitted.Keys)
        {
            if (ready(key) || terminal(key) || !candidateKeys.Contains(key) || !pending(key))
                completedAdmissions.Add(key);
        }
        foreach (long key in completedAdmissions) admitted.Remove(key);
    }

    int MinimumUnresolvedWave(Predicate<long> ready, Predicate<long> terminal)
    {
        int minimum = int.MaxValue;
        foreach (List<Candidate> lane in lanes)
        {
            foreach (Candidate candidate in lane)
            {
                if (ready(candidate.Key) || terminal(candidate.Key)) continue;
                if (candidate.Wave < minimum) minimum = candidate.Wave;
                break;
            }
        }
        return minimum;
    }

    bool TryFindRequestable(int sector, int maximumWave,
        Predicate<long> ready, Predicate<long> pending, Predicate<long> terminal,
        out long key, out int keyWave)
    {
        key = 0;
        keyWave = 0;
        List<Candidate> lane = lanes[sector];
        int laneWave = int.MaxValue;
        bool haveFallback = false;
        long fallbackKey = 0;
        foreach (Candidate candidate in lane)
        {
            if (ready(candidate.Key) || terminal(candidate.Key)) continue;
            if (laneWave == int.MaxValue) laneWave = candidate.Wave;
            if (candidate.Wave != laneWave || laneWave > maximumWave) break;
            if (pending(candidate.Key)) continue;
            if (!haveFallback)
            {
                haveFallback = true;
                fallbackKey = candidate.Key;
                if (admitted.Count == 0) break;
            }
            // Prefer an in-range same-wave cardinal neighbour of an already-admitted section
            // within this sector's turn so adjacent rows load together without pulling outer rings
            // or borrowing adjacency across waves during look-ahead.
            if (IsAdjacentToAdmittedInWave(candidate.Key, laneWave))
            {
                key = candidate.Key;
                keyWave = laneWave;
                return true;
            }
        }
        if (!haveFallback) return false;
        key = fallbackKey;
        keyWave = laneWave;
        return true;
    }

    bool HasBlockedCandidateAtWave(int wave,
        Predicate<long> ready, Predicate<long> pending, Predicate<long> terminal)
    {
        foreach (List<Candidate> lane in lanes)
        {
            foreach (Candidate candidate in lane)
            {
                if (candidate.Wave > wave) break;
                if (candidate.Wave != wave) continue;
                if (!ready(candidate.Key) && !terminal(candidate.Key) && !pending(candidate.Key))
                    return true;
            }
        }
        return false;
    }

    bool IsAdjacentToAdmittedInWave(long key, int wave)
    {
        if (admitted.Count == 0) return false;
        return (admitted.TryGetValue(LodWorld.NeighborKey(key, -1, 0), out int w0) && w0 == wave)
            || (admitted.TryGetValue(LodWorld.NeighborKey(key, 1, 0), out int w1) && w1 == wave)
            || (admitted.TryGetValue(LodWorld.NeighborKey(key, 0, -1), out int w2) && w2 == wave)
            || (admitted.TryGetValue(LodWorld.NeighborKey(key, 0, 1), out int w3) && w3 == wave);
    }

    void CountReady(Predicate<long> ready, Predicate<long> terminal)
    {
        int count = 0;
        foreach (long key in candidateKeys)
        {
            if (ready(key) || terminal(key)) count++;
        }
        ReadyCount = count;
    }

    internal string Describe() => RequiredCount == 0
        ? "wave has no exact cached rows in range"
        : $"wave {CurrentWave}, {ReadyCount}/{RequiredCount} ready, "
            + $"{PendingCount} admitted, {RequestsStarted} requests";

    internal static int WaveFor(long key, double cameraX, double cameraZ)
    {
        int wanted = LodWorld.WantedLevelForSq(
            LodWorld.NearestDistanceSqTo(key, cameraX, cameraZ));
        return wanted + (LodWorld.MaxLevel - LodWorld.KeyLevel(key));
    }

    internal static int SectorFor(long key, double cameraX, double cameraZ, int sectors)
    {
        int footprint = LodWorld.KeyFootprintBlocks(key);
        double centerX = LodWorld.KeySx(key) * (double)footprint + footprint * 0.5;
        double centerZ = LodWorld.KeySz(key) * (double)footprint + footprint * 0.5;
        double angle = Math.Atan2(centerZ - cameraZ, centerX - cameraX);
        // Rotate half a lane so the cardinal/diagonal axes sit at lane centres rather
        // than boundaries. Wrap explicitly because Atan2 may return positive PI.
        double normalized = (angle + Math.PI + Math.PI / sectors) / (Math.PI * 2.0);
        int sector = (int)Math.Floor(normalized * sectors) % sectors;
        return sector < 0 ? sector + sectors : sector;
    }

    static double FarthestDistanceSqTo(long key, double cameraX, double cameraZ)
    {
        int footprint = LodWorld.KeyFootprintBlocks(key);
        double minX = LodWorld.KeySx(key) * (double)footprint;
        double minZ = LodWorld.KeySz(key) * (double)footprint;
        double dx = Math.Max(Math.Abs(cameraX - minX), Math.Abs(cameraX - (minX + footprint)));
        double dz = Math.Max(Math.Abs(cameraZ - minZ), Math.Abs(cameraZ - (minZ + footprint)));
        return dx * dx + dz * dz;
    }

    static int CellFor(double coordinate) => (int)Math.Floor(coordinate / AnchorBlocks);
}
