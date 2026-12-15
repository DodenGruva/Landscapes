namespace VintageHorizons;

/// <summary>
/// The owning-thread render-dirty set plus the additions the renderer has not indexed
/// yet. Removals need no matching queue entry: the priority scheduler validates set
/// membership when an old entry reaches its head.
/// </summary>
public sealed class LodRenderDirtySet : IEnumerable<long>
{
    readonly HashSet<long> keys = new();
    readonly Queue<long> additions = new();
    readonly Dictionary<long, long> revisions = new();
    readonly Dictionary<long, long> inputRevisions = new();

    public int Count => keys.Count;
    internal long Generation { get; private set; }

    public bool Add(long key)
    {
        // Counts every genuine invalidation, including one coalesced onto an already-queued
        // retry, so a real change always gives a failing build a fresh retry budget.
        inputRevisions[key] = inputRevisions.GetValueOrDefault(key) + 1;
        if (!keys.Add(key)) return false;
        // This is the identity of the mesh obligation, not merely set membership. A key is
        // removed when a worker snapshots it; if capture, a neighbour edge, or a render-mode
        // change dirties it again while that worker is busy, the new Add receives a new
        // revision. The completed worker result can then be rejected without ever replacing
        // the still-live older mesh with an obsolete intermediate one.
        revisions[key] = revisions.GetValueOrDefault(key) + 1;
        additions.Enqueue(key);
        return true;
    }

    /// <summary>
    /// Puts an unchanged obligation back into the pending set without advancing either
    /// <see cref="Revision"/> or <see cref="InputRevision"/>. Used for budget deferral and
    /// unchanged-input failure retries so neither defeats revision-keyed retry caps.
    /// </summary>
    internal bool Restore(long key)
    {
        if (!keys.Add(key)) return false;
        additions.Enqueue(key);
        return true;
    }

    public bool Remove(long key) => keys.Remove(key);
    public bool Contains(long key) => keys.Contains(key);
    public long Revision(long key) => revisions.GetValueOrDefault(key);
    internal long InputRevision(long key) => inputRevisions.GetValueOrDefault(key);

    public void Clear()
    {
        keys.Clear();
        additions.Clear();
        revisions.Clear();
        inputRevisions.Clear();
        Generation++;
    }

    internal bool TryTakeAddition(out long key) => additions.TryDequeue(out key);
    internal void DiscardAdditions() => additions.Clear();

    public HashSet<long>.Enumerator GetEnumerator() => keys.GetEnumerator();
    IEnumerator<long> IEnumerable<long>.GetEnumerator() => GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// Nearest-first render-dirty index. Existing entries are re-ranked only when the
/// camera crosses a coarse cell (or detail policy/world generation changes), while
/// new dirty keys enter incrementally. Ordinary stationary frames therefore do no
/// work proportional to the complete explored/dirty history.
/// </summary>
internal sealed class LodRenderDirtyScheduler
{
    internal const int PriorityCellBlocks = 256;

    readonly PriorityQueue<long, double> queue = new();
    readonly List<long> prune = new();
    readonly List<(long Key, double Priority)> blocked = new();
    readonly List<(long Key, double Priority)> softBlocked = new();

    int cellX = int.MinValue;
    int cellZ = int.MinValue;
    double anchorX;
    double anchorZ;
    double detailPolicy = double.NaN;
    long dirtyGeneration = -1;

    internal int RebuildCount { get; private set; }
    internal int IndexedCount => queue.Count;

    internal void Refresh(LodRenderDirtySet dirty, double cameraX, double cameraZ,
        double currentDetailPolicy, Predicate<long> keep)
    {
        int nextCellX = CellFor(cameraX);
        int nextCellZ = CellFor(cameraZ);
        bool rebuild = nextCellX != cellX || nextCellZ != cellZ
            || currentDetailPolicy != detailPolicy || dirty.Generation != dirtyGeneration;

        if (rebuild)
        {
            cellX = nextCellX;
            cellZ = nextCellZ;
            anchorX = CellCenter(cellX);
            anchorZ = CellCenter(cellZ);
            detailPolicy = currentDetailPolicy;
            dirtyGeneration = dirty.Generation;
            Rebuild(dirty, keep);
            return;
        }

        while (dirty.TryTakeAddition(out long key))
        {
            // The key may have been removed after it entered the delta queue.
            if (!dirty.Contains(key)) continue;
            if (!keep(key))
            {
                dirty.Remove(key);
                continue;
            }
            queue.Enqueue(key, Priority(key));
        }
    }

    void Rebuild(LodRenderDirtySet dirty, Predicate<long> keep)
    {
        queue.Clear();
        blocked.Clear();
        softBlocked.Clear();
        prune.Clear();
        dirty.DiscardAdditions();

        foreach (long key in dirty)
        {
            if (keep(key)) queue.Enqueue(key, Priority(key));
            else prune.Add(key);
        }
        foreach (long key in prune) dirty.Remove(key);

        RebuildCount++;
    }

    /// <summary>
    /// Remove and return the nearest key that can start work. Busy keys retain both
    /// their dirty obligation and priority. When <paramref name="softDeferred"/> is given,
    /// deferred keys are bypassed in favour of ready work within the same bounded scan;
    /// if no ready work is found and <paramref name="allowSoftFallback"/> is true, the
    /// nearest soft-deferred key is returned so workers never idle behind a preference.
    /// </summary>
    internal bool TryTake(LodRenderDirtySet dirty, Predicate<long> keep,
        Predicate<long> isBlocked, int examinationBudget, out long key,
        Predicate<long>? softDeferred = null, bool allowSoftFallback = false)
    {
        blocked.Clear();
        softBlocked.Clear();
        int examined = 0;
        bool hasSoftFallback = false;
        long softFallbackKey = default;
        double softFallbackPriority = 0;

        while (examined++ < examinationBudget && queue.TryDequeue(out long candidate, out double priority))
        {
            if (!dirty.Contains(candidate)) continue;
            if (!keep(candidate))
            {
                dirty.Remove(candidate);
                continue;
            }
            if (isBlocked(candidate))
            {
                blocked.Add((candidate, priority));
                continue;
            }
            if (softDeferred != null && softDeferred(candidate))
            {
                if (!hasSoftFallback)
                {
                    hasSoftFallback = true;
                    softFallbackKey = candidate;
                    softFallbackPriority = priority;
                }
                else
                {
                    softBlocked.Add((candidate, priority));
                }
                continue;
            }

            dirty.Remove(candidate);
            if (hasSoftFallback) queue.Enqueue(softFallbackKey, softFallbackPriority);
            RestoreBlocked();
            key = candidate;
            return true;
        }

        if (hasSoftFallback)
        {
            if (allowSoftFallback)
            {
                dirty.Remove(softFallbackKey);
                RestoreBlocked();
                key = softFallbackKey;
                return true;
            }
            queue.Enqueue(softFallbackKey, softFallbackPriority);
        }

        RestoreBlocked();
        key = default;
        return false;
    }

    void RestoreBlocked()
    {
        foreach ((long key, double priority) in blocked) queue.Enqueue(key, priority);
        blocked.Clear();
        foreach ((long key, double priority) in softBlocked) queue.Enqueue(key, priority);
        softBlocked.Clear();
    }

    double Priority(long key) => LodWorld.NearestDistanceSqTo(key, anchorX, anchorZ);

    static int CellFor(double coordinate) => (int)Math.Floor(coordinate / PriorityCellBlocks);
    static double CellCenter(int cell) => (cell + 0.5) * PriorityCellBlocks;
}
