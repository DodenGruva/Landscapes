namespace VintageHorizons.Net;

[Flags]
internal enum EnumLodSnowChange : byte
{
    None = 0,
    Accumulating = 1,
    Melting = 2,
}

internal enum DormantPickResult : byte
{
    Picked = 0,
    BudgetExhausted = 1,
    NoEligibleRegions = 2,
}

/// <summary>
/// Finite, region-scoped snow recapture campaigns.
///
/// There is deliberately no "can accept snow" metadata. Every generated column remains a
/// candidate, and the authoritative capture result only records how much of its surface was
/// bare or snow-covered. That is both information we already need for rendering and a safer
/// filter than guessing which collection of modded blocks might accept snow.
/// </summary>
internal sealed class LodSnowRefreshScheduler
{
    sealed class Candidate
    {
        public required int Cx;
        public required int Cz;
        public required long RegionKey;
        public int ObservedColumns;
        public int CoveredColumns;
    }

    enum WakeState : byte
    {
        Idle = 0,
        Requested = 1,
        Resident = 2,
    }

    sealed class RegionBucket
    {
        public required long RegionKey;
        public required int RegionX;
        public required int RegionZ;
        public required int ChunksPerRegion;
        public readonly List<long> Candidates = new();
        public readonly List<long> Pending = new();
        public long WakeGeneration;
        public long WakeRound;
        public int CanaryScanCursor;
        public long CanaryScanGeneration;
        public WakeState WakeStatus;
        public long WakeStateSinceMs;
        public int WakeRetries;
        public long RetryAfterMs;
        public long EnqueuedSequence;
        public bool PendingOrderDirty;
        public int SortedTargetHash;
    }

    const int AgingInterval = 8;
    public const int MaxWakeRetriesPerRound = 3;
    public const long WakeFailureCooldownMs = 30_000;

    readonly Dictionary<long, Candidate> candidates = new();
    readonly Dictionary<long, RegionBucket> bucketsByRegion = new();
    readonly List<RegionBucket> regions = new();
    readonly List<RegionBucket> activeRegions = new();
    readonly List<RegionBucket> inFlightWakes = new();
    readonly List<RegionBucket> cachedDormantOrder = new();
    readonly Dictionary<long, EnumLodSnowChange> pendingDirections = new();
    int cachedDormantCursor;
    int cachedDormantTargetHash;
    bool cachedDormantValid;
    long priorityGeneration;
    long enqueueCounter;
    int dequeueCount;

    public int Count => candidates.Count;
    public int RegionCount => regions.Count;
    public int Pending => pendingDirections.Count;
    public long Campaigns { get; private set; }
    public long PriorityGeneration => priorityGeneration;

    public bool Add(int cx, int cz, int chunksPerRegion)
    {
        long key = LodColumnMap.Key(cx, cz);
        if (candidates.ContainsKey(key)) return false;

        int cpr = Math.Max(1, chunksPerRegion);
        int regionX = FloorDiv(cx, cpr);
        int regionZ = FloorDiv(cz, cpr);
        long regionKey = LodColumnMap.Key(regionX, regionZ);
        candidates.Add(key, new Candidate { Cx = cx, Cz = cz, RegionKey = regionKey });

        if (!bucketsByRegion.TryGetValue(regionKey, out RegionBucket? bucket))
        {
            bucket = new RegionBucket
            {
                RegionKey = regionKey,
                RegionX = regionX,
                RegionZ = regionZ,
                ChunksPerRegion = cpr,
            };
            bucketsByRegion.Add(regionKey, bucket);
            regions.Add(bucket);
            cachedDormantValid = false;
        }
        bucket.Candidates.Add(key);
        return true;
    }

    public void Observe(int cx, int cz, int observedColumns, int coveredColumns)
    {
        if (!candidates.TryGetValue(LodColumnMap.Key(cx, cz), out Candidate? candidate)) return;
        candidate.ObservedColumns = Math.Max(0, observedColumns);
        candidate.CoveredColumns = Math.Clamp(coveredColumns, 0, candidate.ObservedColumns);
    }

    /// <summary>
    /// Start a fresh wake priority round (for example after a forward calendar jump), giving
    /// every eligible region equal round-0 priority so regions nearest online players wake first.
    /// </summary>
    public void BeginPriorityRound()
    {
        priorityGeneration++;
        inFlightWakes.Clear();
        cachedDormantValid = false;
        cachedDormantOrder.Clear();
        cachedDormantCursor = 0;
        foreach (RegionBucket bucket in regions)
        {
            bucket.CanaryScanCursor = 0;
            bucket.CanaryScanGeneration = priorityGeneration;
            bucket.WakeStatus = WakeState.Idle;
            bucket.WakeStateSinceMs = 0;
            bucket.WakeRetries = 0;
            bucket.RetryAfterMs = 0;
        }
    }

    /// <summary>
    /// Enqueue at most one obligation per column for this weather change. Further hourly
    /// snapshots merge into that obligation while the finite campaign drains.
    /// </summary>
    public int Signal(int regionX, int regionZ, EnumLodSnowChange change)
    {
        if (change == EnumLodSnowChange.None) return 0;
        long regionKey = LodColumnMap.Key(regionX, regionZ);
        if (!bucketsByRegion.TryGetValue(regionKey, out RegionBucket? bucket)) return 0;

        bool wasEmpty = bucket.Pending.Count == 0;
        int added = 0;
        foreach (long key in bucket.Candidates)
        {
            Candidate candidate = candidates[key];
            EnumLodSnowChange eligible = Eligible(candidate, change);
            if (eligible == EnumLodSnowChange.None) continue;

            if (pendingDirections.TryGetValue(key, out EnumLodSnowChange existing))
            {
                pendingDirections[key] = existing | eligible;
                continue;
            }

            pendingDirections.Add(key, eligible);
            bucket.Pending.Add(key);
            added++;
        }

        if (added > 0)
        {
            bucket.PendingOrderDirty = true;
            if (wasEmpty)
            {
                bucket.EnqueuedSequence = ++enqueueCounter;
                activeRegions.Add(bucket);
            }
            Campaigns++;
        }
        return added;
    }

    public bool TryNext(out int cx, out int cz, out EnumLodSnowChange change) =>
        TryNextNearest(ReadOnlySpan<(int Cx, int Cz)>.Empty, int.MaxValue, out cx, out cz, out change);

    /// <summary>
    /// Dequeue the next eligible column, prioritizing active regions nearest to any online
    /// player (with a 1-in-8 oldest-region guard so distant work never starves). Bounds
    /// discarded ineligible entries per call so the server tick stays within budget.
    /// </summary>
    public bool TryNextNearest(ReadOnlySpan<(int Cx, int Cz)> targets, int maxDiscards,
        out int cx, out int cz, out EnumLodSnowChange change)
    {
        int discards = 0;
        int limit = Math.Max(1, maxDiscards);
        int targetHash = HashTargets(targets);

        while (activeRegions.Count > 0 && discards < limit)
        {
            int bucketIndex = PickActiveRegionIndex(targets);
            RegionBucket bucket = activeRegions[bucketIndex];

            if (targets.Length > 0 && bucket.Pending.Count > 1
                && (bucket.PendingOrderDirty || bucket.SortedTargetHash != targetHash))
            {
                SortBucketPendingDescending(bucket, targets);
                bucket.PendingOrderDirty = false;
                bucket.SortedTargetHash = targetHash;
            }

            while (bucket.Pending.Count > 0 && discards < limit)
            {
                long key;
                if (targets.Length > 0)
                {
                    int last = bucket.Pending.Count - 1;
                    key = bucket.Pending[last];
                    bucket.Pending.RemoveAt(last);
                }
                else
                {
                    key = bucket.Pending[0];
                    bucket.Pending.RemoveAt(0);
                }

                if (!pendingDirections.Remove(key, out change))
                {
                    discards++;
                    continue;
                }
                Candidate candidate = candidates[key];
                change = Eligible(candidate, change);
                if (change == EnumLodSnowChange.None)
                {
                    discards++;
                    continue;
                }

                if (bucket.Pending.Count == 0) RemoveActiveRegionAt(bucketIndex);
                dequeueCount++;
                cx = candidate.Cx;
                cz = candidate.Cz;
                return true;
            }

            if (bucket.Pending.Count == 0) RemoveActiveRegionAt(bucketIndex);
        }

        cx = cz = 0;
        change = EnumLodSnowChange.None;
        return false;
    }

    /// <summary>
    /// Track in-flight canary loads across their Requested -&gt; Resident -&gt; CaughtUp lifecycle
    /// (O(in-flight wakes), typically 0-1). A requested canary waits until its map region becomes
    /// resident before queueing weather catch-up polls; a resident region that unloads mid-catchup
    /// returns to Idle in the current round so it re-wakes instead of being stranded.
    /// </summary>
    public void PollInFlightWakes(
        long nowMs,
        long loadTimeoutMs,
        Func<long, bool> isRegionLoaded,
        Action<long> onBecameResident,
        Action onNeedsRetry)
    {
        for (int i = inFlightWakes.Count - 1; i >= 0; i--)
        {
            RegionBucket bucket = inFlightWakes[i];
            bool loaded = isRegionLoaded(bucket.RegionKey);
            if (bucket.WakeStatus == WakeState.Requested)
            {
                if (loaded)
                {
                    bucket.WakeStatus = WakeState.Resident;
                    bucket.WakeStateSinceMs = nowMs;
                    onBecameResident(bucket.RegionKey);
                }
                else if (nowMs - bucket.WakeStateSinceMs >= loadTimeoutMs)
                {
                    inFlightWakes.RemoveAt(i);
                    RecordWakeFailure(bucket, nowMs);
                    onNeedsRetry();
                }
            }
            else if (bucket.WakeStatus == WakeState.Resident)
            {
                if (!loaded)
                {
                    inFlightWakes.RemoveAt(i);
                    RecordWakeFailure(bucket, nowMs);
                    onNeedsRetry();
                }
            }
            else
            {
                inFlightWakes.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Pick the highest-priority dormant region to wake: smallest effective wake round first,
    /// then nearest to any online player, with a stable region-key tie-break. Caches the ordered
    /// dormant list across BudgetExhausted continuation ticks so multi-tick scans neither re-sort
    /// all regions nor re-queue loaded-region polls on every slice.
    /// </summary>
    public DormantPickResult TryPickDormantRegion(
        ReadOnlySpan<(int Cx, int Cz)> targets,
        Func<long, bool> isRegionLoaded,
        Func<int, int, bool> canaryEligible,
        Action<long>? onLoadedRegion,
        int maxSafetyChecks,
        long nowMs,
        long wakePendingTimeoutMs,
        out long regionKey,
        out int canaryCx,
        out int canaryCz)
    {
        regionKey = 0;
        canaryCx = canaryCz = 0;
        if (regions.Count == 0) return DormantPickResult.NoEligibleRegions;

        int targetHash = HashTargets(targets);
        if (!cachedDormantValid || cachedDormantTargetHash != targetHash)
        {
            cachedDormantOrder.Clear();
            var ordered = new List<(RegionBucket Bucket, long Round, long DistSq)>(regions.Count);
            foreach (RegionBucket bucket in regions)
            {
                if (isRegionLoaded(bucket.RegionKey))
                {
                    onLoadedRegion?.Invoke(bucket.RegionKey);
                    continue;
                }
                if (bucket.WakeStatus != WakeState.Idle
                    && nowMs - bucket.WakeStateSinceMs < wakePendingTimeoutMs)
                {
                    continue;
                }
                if (bucket.WakeStatus != WakeState.Idle)
                {
                    bucket.WakeStatus = WakeState.Idle;
                    bucket.WakeStateSinceMs = 0;
                    inFlightWakes.Remove(bucket);
                }
                if (bucket.RetryAfterMs != 0 && nowMs < bucket.RetryAfterMs)
                    continue;
                bucket.RetryAfterMs = 0;
                long round = bucket.WakeGeneration == priorityGeneration ? bucket.WakeRound : 0;
                long distSq = RegionDistSq(bucket, targets);
                ordered.Add((bucket, round, distSq));
            }
            ordered.Sort((a, b) =>
            {
                int c = a.Round.CompareTo(b.Round);
                if (c != 0) return c;
                c = a.DistSq.CompareTo(b.DistSq);
                if (c != 0) return c;
                return a.Bucket.RegionKey.CompareTo(b.Bucket.RegionKey);
            });
            foreach (var item in ordered) cachedDormantOrder.Add(item.Bucket);
            cachedDormantCursor = 0;
            cachedDormantTargetHash = targetHash;
            cachedDormantValid = true;
        }

        int checks = 0;
        int checkCap = Math.Max(1, maxSafetyChecks);
        while (cachedDormantCursor < cachedDormantOrder.Count)
        {
            RegionBucket bucket = cachedDormantOrder[cachedDormantCursor];
            if (isRegionLoaded(bucket.RegionKey) || bucket.WakeStatus != WakeState.Idle
                || (bucket.RetryAfterMs != 0 && nowMs < bucket.RetryAfterMs))
            {
                cachedDormantCursor++;
                continue;
            }
            if (bucket.CanaryScanGeneration != priorityGeneration
                || bucket.CanaryScanCursor < 0
                || bucket.CanaryScanCursor >= bucket.Candidates.Count)
            {
                bucket.CanaryScanCursor = 0;
                bucket.CanaryScanGeneration = priorityGeneration;
            }

            for (int i = bucket.CanaryScanCursor; i < bucket.Candidates.Count; i++)
            {
                if (checks >= checkCap)
                {
                    bucket.CanaryScanCursor = i;
                    return DormantPickResult.BudgetExhausted;
                }
                checks++;
                Candidate candidate = candidates[bucket.Candidates[i]];
                if (!canaryEligible(candidate.Cx, candidate.Cz)) continue;
                bucket.CanaryScanCursor = (i + 1) < bucket.Candidates.Count ? i + 1 : 0;
                bucket.WakeStatus = WakeState.Requested;
                bucket.WakeStateSinceMs = nowMs == 0 ? 1 : nowMs;
                if (!inFlightWakes.Contains(bucket)) inFlightWakes.Add(bucket);
                cachedDormantValid = false;
                regionKey = bucket.RegionKey;
                canaryCx = candidate.Cx;
                canaryCz = candidate.Cz;
                return DormantPickResult.Picked;
            }

            // Exhausted every candidate in this region without finding a safe canary; advance its
            // round and reset its cursor so frontier-only regions do not block others.
            bucket.CanaryScanCursor = 0;
            AdvanceWakeRound(bucket);
            cachedDormantCursor++;
        }

        cachedDormantValid = false;
        return DormantPickResult.NoEligibleRegions;
    }

    /// <summary>
    /// Advance a region's wake round only when it was an active woken region completing vanilla's
    /// catch-up (routine polls of already-loaded player regions do not inflate WakeRound).
    /// </summary>
    public bool MarkRegionCaughtUp(long regionKey)
    {
        if (!bucketsByRegion.TryGetValue(regionKey, out RegionBucket? bucket)) return false;
        if (bucket.WakeStatus == WakeState.Idle) return false;
        bucket.WakeStatus = WakeState.Idle;
        bucket.WakeStateSinceMs = 0;
        inFlightWakes.Remove(bucket);
        AdvanceWakeRound(bucket);
        cachedDormantValid = false;
        return true;
    }

    public void MarkRegionWoken(long regionKey)
    {
        if (!bucketsByRegion.TryGetValue(regionKey, out RegionBucket? bucket)) return;
        bucket.WakeStatus = WakeState.Idle;
        bucket.WakeStateSinceMs = 0;
        inFlightWakes.Remove(bucket);
        AdvanceWakeRound(bucket);
        cachedDormantValid = false;
    }

    /// <summary>
    /// Clear an in-flight wake marker when a resident woken region unloads before finishing
    /// vanilla's 480-hour weather catch-up, applying a failure cooldown and retry cap so a
    /// repeatedly unloading region cannot starve other regions in the same round.
    /// </summary>
    public void ClearRegionWakePending(long regionKey, long nowMs = 0)
    {
        if (!bucketsByRegion.TryGetValue(regionKey, out RegionBucket? bucket)) return;
        if (bucket.WakeStatus == WakeState.Idle) return;
        inFlightWakes.Remove(bucket);
        RecordWakeFailure(bucket, nowMs);
    }

    public bool IsWakeResident(long regionKey) =>
        bucketsByRegion.TryGetValue(regionKey, out RegionBucket? bucket)
        && bucket.WakeStatus == WakeState.Resident;

    void RecordWakeFailure(RegionBucket bucket, long nowMs)
    {
        bucket.WakeStatus = WakeState.Idle;
        bucket.WakeStateSinceMs = 0;
        bucket.WakeRetries++;
        if (bucket.WakeRetries >= MaxWakeRetriesPerRound)
            AdvanceWakeRound(bucket);
        // Apply cooldown even when advancing the round so a failing region cannot spin on the
        // next tick when no other region remains in round 0.
        bucket.RetryAfterMs = nowMs > 0 ? nowMs + WakeFailureCooldownMs : WakeFailureCooldownMs;
        cachedDormantValid = false;
    }

    void AdvanceWakeRound(RegionBucket bucket)
    {
        bucket.CanaryScanCursor = 0;
        bucket.CanaryScanGeneration = priorityGeneration;
        bucket.WakeRetries = 0;
        bucket.RetryAfterMs = 0;
        if (bucket.WakeGeneration != priorityGeneration)
        {
            bucket.WakeGeneration = priorityGeneration;
            bucket.WakeRound = 1;
        }
        else
        {
            bucket.WakeRound++;
        }
    }

    public bool TryRegionAt(int index, out int regionX, out int regionZ,
        out int canaryCx, out int canaryCz)
    {
        if ((uint)index >= (uint)regions.Count)
        {
            regionX = regionZ = canaryCx = canaryCz = 0;
            return false;
        }

        RegionBucket bucket = regions[index];
        Candidate candidate = candidates[bucket.Candidates[0]];
        regionX = bucket.RegionX;
        regionZ = bucket.RegionZ;
        canaryCx = candidate.Cx;
        canaryCz = candidate.Cz;
        return true;
    }

    public bool TryRegionCanaryAt(int index, Func<int, int, bool> eligible,
        out int regionX, out int regionZ, out int canaryCx, out int canaryCz)
    {
        if ((uint)index >= (uint)regions.Count)
        {
            regionX = regionZ = canaryCx = canaryCz = 0;
            return false;
        }

        RegionBucket bucket = regions[index];
        regionX = bucket.RegionX;
        regionZ = bucket.RegionZ;
        foreach (long candidateKey in bucket.Candidates)
        {
            Candidate candidate = candidates[candidateKey];
            if (!eligible(candidate.Cx, candidate.Cz)) continue;
            canaryCx = candidate.Cx;
            canaryCz = candidate.Cz;
            return true;
        }

        canaryCx = canaryCz = 0;
        return false;
    }

    public bool ContainsRegion(long regionKey) => bucketsByRegion.ContainsKey(regionKey);

    int PickActiveRegionIndex(ReadOnlySpan<(int Cx, int Cz)> targets)
    {
        // Every AgingInterval dequeues, or when no player is online, pick the oldest active
        // region so distant work continues making progress without starving.
        if (targets.Length == 0 || (dequeueCount > 0 && (dequeueCount % AgingInterval) == 0))
        {
            int oldestIdx = 0;
            long oldestSeq = activeRegions[0].EnqueuedSequence;
            for (int i = 1; i < activeRegions.Count; i++)
            {
                if (activeRegions[i].EnqueuedSequence < oldestSeq)
                {
                    oldestSeq = activeRegions[i].EnqueuedSequence;
                    oldestIdx = i;
                }
            }
            return oldestIdx;
        }

        int bestIdx = 0;
        long bestDist = RegionDistSq(activeRegions[0], targets);
        long bestKey = activeRegions[0].RegionKey;
        for (int i = 1; i < activeRegions.Count; i++)
        {
            RegionBucket b = activeRegions[i];
            long d = RegionDistSq(b, targets);
            if (d < bestDist || (d == bestDist && b.RegionKey < bestKey))
            {
                bestDist = d;
                bestKey = b.RegionKey;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    void RemoveActiveRegionAt(int index)
    {
        int last = activeRegions.Count - 1;
        if (index < last) activeRegions[index] = activeRegions[last];
        activeRegions.RemoveAt(last);
    }

    void SortBucketPendingDescending(RegionBucket bucket, ReadOnlySpan<(int Cx, int Cz)> targets)
    {
        if (targets.Length == 0)
        {
            // Reverse FIFO into pop-from-end order only when newly filled without targets.
            bucket.Pending.Reverse();
            return;
        }

        var copy = targets.ToArray();
        bucket.Pending.Sort((ka, kb) =>
        {
            long da = ColumnDistSq(candidates[ka], copy);
            long db = ColumnDistSq(candidates[kb], copy);
            // Descending so pop-from-end yields nearest first in O(1).
            int c = db.CompareTo(da);
            return c != 0 ? c : kb.CompareTo(ka);
        });
    }

    static long RegionDistSq(RegionBucket bucket, ReadOnlySpan<(int Cx, int Cz)> targets)
    {
        if (targets.Length == 0) return 0;
        long midX = (long)bucket.RegionX * bucket.ChunksPerRegion + bucket.ChunksPerRegion / 2;
        long midZ = (long)bucket.RegionZ * bucket.ChunksPerRegion + bucket.ChunksPerRegion / 2;
        long best = long.MaxValue;
        for (int i = 0; i < targets.Length; i++)
        {
            long dx = midX - targets[i].Cx;
            long dz = midZ - targets[i].Cz;
            long d = dx * dx + dz * dz;
            if (d < best) best = d;
        }
        return best;
    }

    static long ColumnDistSq(Candidate c, (int Cx, int Cz)[] targets)
    {
        long best = long.MaxValue;
        for (int i = 0; i < targets.Length; i++)
        {
            long dx = (long)c.Cx - targets[i].Cx;
            long dz = (long)c.Cz - targets[i].Cz;
            long d = dx * dx + dz * dz;
            if (d < best) best = d;
        }
        return best;
    }

    static int HashTargets(ReadOnlySpan<(int Cx, int Cz)> targets)
    {
        unchecked
        {
            int h = 17;
            for (int i = 0; i < targets.Length; i++)
            {
                // Bucket target movement to 8-chunk cells (matching ResortMoveChunks) so small
                // player steps do not re-sort the same region repeatedly.
                h = h * 31 + (targets[i].Cx >> 3);
                h = h * 31 + (targets[i].Cz >> 3);
            }
            return h;
        }
    }

    static EnumLodSnowChange Eligible(Candidate candidate, EnumLodSnowChange requested)
    {
        // Unknown is eligible in either direction. Once captured, accumulation only needs
        // columns that are not wholly white and melting only needs columns with some white.
        // Permanently mixed surfaces are still allowed to refresh; the bounded weather
        // activity bands, not a guessed snow-capability flag, end their campaigns.
        if (candidate.ObservedColumns == 0) return requested;

        EnumLodSnowChange eligible = EnumLodSnowChange.None;
        if ((requested & EnumLodSnowChange.Accumulating) != 0
            && candidate.CoveredColumns < candidate.ObservedColumns)
            eligible |= EnumLodSnowChange.Accumulating;
        if ((requested & EnumLodSnowChange.Melting) != 0
            && candidate.CoveredColumns > 0)
            eligible |= EnumLodSnowChange.Melting;
        return eligible;
    }

    static int FloorDiv(int value, int divisor)
    {
        divisor = Math.Max(1, divisor);
        int quotient = value / divisor;
        int remainder = value % divisor;
        return remainder < 0 ? quotient - 1 : quotient;
    }
}

/// <summary>
/// Reduces vanilla's hourly eight-corner snow deltas to coarse, bounded visual-change
/// signals. A permanently cold or warm region reaches a clamp and then becomes idle;
/// crossing back through the bands later produces the opposite finite campaign.
/// </summary>
internal sealed class LodSnowActivityTracker
{
    const float AccumulationBand = 1.5f;
    const float MeltBand = 0.5f;

    sealed class RegionActivity
    {
        public readonly float[] Levels = new float[8];
        public double LastSnapshotHours;
    }

    readonly Dictionary<long, RegionActivity> regions = new();

    public void Prime(long regionKey, double lastSnapshotHours)
    {
        if (!regions.TryGetValue(regionKey, out RegionActivity? state))
        {
            state = new RegionActivity();
            regions.Add(regionKey, state);
        }
        state.LastSnapshotHours = Math.Max(state.LastSnapshotHours, lastSnapshotHours);
    }

    public double LastSnapshotHours(long regionKey) =>
        regions.TryGetValue(regionKey, out RegionActivity? state)
            ? state.LastSnapshotHours : double.NegativeInfinity;

    public EnumLodSnowChange Observe(long regionKey, double snapshotHours,
        ReadOnlySpan<float> cornerDeltas, float limit)
    {
        if (!regions.TryGetValue(regionKey, out RegionActivity? state))
        {
            state = new RegionActivity();
            regions.Add(regionKey, state);
        }
        if (snapshotHours <= state.LastSnapshotHours) return EnumLodSnowChange.None;

        limit = Math.Max(AccumulationBand, limit);
        EnumLodSnowChange change = EnumLodSnowChange.None;
        int count = Math.Min(state.Levels.Length, cornerDeltas.Length);
        for (int i = 0; i < count; i++)
        {
            int beforeBand = VisualBand(state.Levels[i]);
            // Vanilla ultimately stores each surface column in [-1, snow-layer-count+0.6].
            // Its intermediate regional sum is symmetric, but carrying that deep negative
            // range here would delay the next winter even though the real column stopped at -1.
            state.Levels[i] = Math.Clamp(state.Levels[i] + cornerDeltas[i], -1f, limit);
            int afterBand = VisualBand(state.Levels[i]);
            if (afterBand > beforeBand) change |= EnumLodSnowChange.Accumulating;
            if (afterBand < beforeBand) change |= EnumLodSnowChange.Melting;
        }
        state.LastSnapshotHours = snapshotHours;
        return change;
    }

    static int VisualBand(float level) => level >= 0
        ? (int)(level / AccumulationBand)
        : (int)(level / MeltBand);
}
