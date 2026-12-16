using Vintagestory.API.MathTools;

namespace VintageHorizons;

/// <summary>
/// Exact persistence obligations in first-dirtied order. Re-dirtying a key advances its
/// revision in <see cref="LodWorld"/> but deliberately leaves its original queue position
/// and age intact, so a continuous stream of new terrain cannot overtake old unsaved rows.
/// Only a successful write of an older revision moves a key on (<see cref="Saved"/>), so an
/// age is how long a key has gone without reaching the disk.
/// </summary>
public sealed class LodSaveDirtySet : IEnumerable<long>
{
    readonly LinkedList<(long Key, long FirstDirtyMs)> order = new();
    readonly Dictionary<long, LinkedListNode<(long Key, long FirstDirtyMs)>> nodes = new();
    readonly Func<long> clock;

    public LodSaveDirtySet()
        : this(() => Environment.TickCount64)
    {
    }

    /// <summary>Deterministic clock seam for the fast tier.</summary>
    internal LodSaveDirtySet(Func<long> clock)
    {
        this.clock = clock;
    }

    public int Count => nodes.Count;

    public long OldestAgeMilliseconds => order.First == null
        ? 0
        : Math.Max(0, clock() - order.First.Value.FirstDirtyMs);

    public bool Add(long key)
    {
        if (nodes.ContainsKey(key)) return false;
        LinkedListNode<(long Key, long FirstDirtyMs)> node =
            order.AddLast((key, clock()));
        nodes.Add(key, node);
        return true;
    }

    public bool Contains(long key) => nodes.ContainsKey(key);

    /// <summary>
    /// A write of this key landed, but the key has changed since and stays dirty. It goes to
    /// the back with a fresh clock: nothing of it older than that write is at risk now, and
    /// everything else has waited longer. Without this a section that keeps changing aged for
    /// as long as it kept changing, and stopped generation behind a gate meant for a stuck disk
    /// while every save was succeeding (G238, crystalkiori).
    /// </summary>
    public void Saved(long key)
    {
        if (!Remove(key)) return;
        Add(key);
    }

    public bool Remove(long key)
    {
        if (!nodes.Remove(key, out LinkedListNode<(long Key, long FirstDirtyMs)>? node))
            return false;
        order.Remove(node);
        return true;
    }

    public void Clear()
    {
        order.Clear();
        nodes.Clear();
    }

    public IEnumerator<long> GetEnumerator()
    {
        for (LinkedListNode<(long Key, long FirstDirtyMs)>? node = order.First;
            node != null; node = node.Next)
        {
            yield return node.Value.Key;
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// The in-memory section pyramid: all detail levels of LodSections, dirty tracking,
/// and child→parent mip propagation. All mutation happens on the main thread; the
/// worker thread only ever reads immutable snapshots (Runs/ColumnStart arrays are
/// replaced wholesale, never edited in place).
/// </summary>
public class LodWorld
{
    public const int MaxLevel = 6; // L6 sections span 4096 blocks (64-block columns at the horizon)

    /// <summary>Default distance at which each level L1-L6 begins.</summary>
    public static readonly int[] DefaultLevelThresholds = { 512, 1024, 2048, 4096, 8192, 16384 };

    /// <summary>Smallest configurable transition and drag increment in blocks.</summary>
    public const int MinDetailDistance = 256;
    public const int ThresholdStepBlocks = 64;

    /// <summary>Largest transition exposed by the shared configuration scale.</summary>
    public const int MaxLevelThreshold = 32768;

    /// <summary>Legacy/base-distance command range; L2-L6 double from this value.</summary>
    public const int MaxDetailDistance = 1024;

    static readonly double[] levelThresholds = DefaultLevelThresholds.Select(value => (double)value).ToArray();

    /// <summary>
    /// Compatibility shorthand for the first transition. Setting it rebuilds the
    /// traditional doubling sequence, which keeps .dldetail and older configuration
    /// files meaningful while .dlconfig can edit every threshold independently.
    /// </summary>
    public static double DetailDistance
    {
        get => levelThresholds[0];
        set => SetDoublingThresholds(value);
    }

    /// <summary>
    /// Changes whenever any threshold changes. Distance-sensitive indexes use this
    /// identity rather than only L1, because moving L4 must refresh them too.
    /// </summary>
    public static int DetailPolicyRevision { get; private set; }

    public static int[] GetLevelThresholds() =>
        levelThresholds.Select(value => (int)Math.Round(value)).ToArray();

    public static double ThresholdForLevel(int level)
    {
        if (level < 1 || level > MaxLevel) throw new ArgumentOutOfRangeException(nameof(level));
        return levelThresholds[level - 1];
    }

    public static void SetLevelThresholds(IReadOnlyList<int> thresholds)
    {
        int[] normalized = NormalizeLevelThresholds(thresholds, DefaultLevelThresholds[0]);
        bool changed = false;
        for (int i = 0; i < MaxLevel; i++)
        {
            if (levelThresholds[i] == normalized[i]) continue;
            levelThresholds[i] = normalized[i];
            changed = true;
        }
        if (changed) DetailPolicyRevision++;
    }

    public static int[] NormalizeLevelThresholds(IReadOnlyList<int>? thresholds, int legacyDetailDistance)
    {
        int[] values;
        if (thresholds == null || thresholds.Count != MaxLevel)
        {
            int first = Math.Clamp(legacyDetailDistance, MinDetailDistance, MaxDetailDistance);
            values = Enumerable.Range(0, MaxLevel).Select(i => first * (1 << i)).ToArray();
        }
        else
        {
            values = thresholds.ToArray();
        }

        // Preserve room for every later marker, then walk left-to-right. This makes a
        // malformed hand-edited config deterministic without letting markers overlap.
        for (int i = 0; i < MaxLevel; i++)
        {
            int min = MinDetailDistance + i * ThresholdStepBlocks;
            if (i > 0) min = Math.Max(min, values[i - 1] + ThresholdStepBlocks);
            int max = MaxLevelThreshold - (MaxLevel - 1 - i) * ThresholdStepBlocks;
            values[i] = Math.Clamp(values[i], min, max);
        }
        return values;
    }

    static void SetDoublingThresholds(double first)
    {
        first = Math.Clamp(first, MinDetailDistance, MaxDetailDistance);
        bool changed = false;
        for (int i = 0; i < MaxLevel; i++)
        {
            double value = first * (1 << i);
            if (levelThresholds[i] == value) continue;
            levelThresholds[i] = value;
            changed = true;
        }
        if (changed) DetailPolicyRevision++;
    }

    public readonly Dictionary<long, LodSection> Sections = new();
    readonly Queue<long> residentEvictionOrder = new();
    readonly HashSet<long> residentEvictionQueued = new();

    /// <summary>Set by the coordinator when persistence is available: reload an evicted section from disk.</summary>
    public Func<long, LodSection?>? LoadFromStore;

    public int EvictedSectionsTotal { get; private set; }

    /// <summary>
    /// Estimated bytes of every resident section (<see cref="LodSection.EstimatedContentBytes"/>),
    /// kept incrementally: a section's size is taken again when it arrives and whenever its
    /// content is reported changed, and given back when it leaves. The server bounds its RAM by
    /// this (<see cref="EvictCleanSectionsToBudget"/>).
    /// </summary>
    public long ResidentSectionBytes { get; private set; }
    readonly Dictionary<long, long> residentBytes = new();

    /// <summary>Clean sections the budgeted eviction has dropped since the world opened.</summary>
    public long BudgetEvictions { get; private set; }

    void MeasureResident(long key)
    {
        if (!Sections.TryGetValue(key, out LodSection? section)) return;
        long bytes = section.EstimatedContentBytes;
        ResidentSectionBytes += bytes - residentBytes.GetValueOrDefault(key);
        residentBytes[key] = bytes;
    }

    void ForgetResident(long key)
    {
        if (residentBytes.Remove(key, out long bytes)) ResidentSectionBytes -= bytes;
    }

    /// <summary>
    /// How many times a real content change was reported, against how many section meshes
    /// that made stale. The amplification between them was inferred from a stationary run
    /// (about 145 change events against 5,057 mesh replacements) and never counted, so it
    /// could not be quoted as measured. These two count it.
    /// </summary>
    public long MarkChangedCalls { get; private set; }
    public long MarkChangedRenderDirtied { get; private set; }

    /// <summary>
    /// Neighbour rebuilds an interior change did not have to ask for. This is the saving,
    /// stated rather than estimated: a run where it stays near zero means real changes
    /// land on section edges and the conservative refresh was never the waste.
    /// </summary>
    public long MarkChangedNeighborsSkipped { get; private set; }

    /// <summary>Sections whose mesh is stale.</summary>
    public readonly LodRenderDirtySet RenderDirty = new();

    /// <summary>Sections whose DB row is stale, oldest first by initial dirty time.</summary>
    public readonly LodSaveDirtySet SaveDirty = new();

    /// <summary>Sections whose parent still needs to absorb their content (persisted as ApplyToParent).</summary>
    public readonly HashSet<long> MipDirty = new();

    // A job keeps its child dirty until a revision-valid result commits. Parent pins
    // stop the resident section receiving that result from disappearing meanwhile.
    readonly Dictionary<long, long> mipInFlight = new();
    readonly Dictionary<long, int> mipParentPins = new();
    readonly Dictionary<long, long> contentRevisions = new();
    readonly Dictionary<long, long> persistenceRevisions = new();
    readonly Dictionary<long, long> queuedSaveRevisions = new();

    public int MipInFlightCount => mipInFlight.Count;
    public long ContentRevision(long key) => contentRevisions.GetValueOrDefault(key);
    public long PersistenceRevision(long key) => persistenceRevisions.GetValueOrDefault(key);
    public long QueuedSaveRevision(long key) => queuedSaveRevisions.GetValueOrDefault(key);

    /// <summary>Every key (all levels) that holds data or has any descendant with data. Drives quadtree descent.</summary>
    public readonly HashSet<long> HasDataSet = new();

    /// <summary>Changes only when section presence in <see cref="HasDataSet"/> changes.</summary>
    public long HasDataRevision { get; private set; }

    /// <summary>
    /// Keys that name an actual resident, local-store, or offered remote section.
    /// Structural ancestors synthesised only for quadtree descent are deliberately absent.
    /// </summary>
    public readonly HashSet<long> AvailableDataSet = new();

    /// <summary>Changes only when exact section availability changes.</summary>
    public int AvailableDataRevision { get; private set; }

    /// <summary>
    /// Changes when authoritative snow provenance arrives or changes in resident terrain.
    /// The renderer uses it only to coalesce an early climate-field refresh; no frame path
    /// scans sections looking for changes.
    /// </summary>
    public long SnowStateObservationRevision { get; private set; }
    public long LastSnowStateObservationChangeMs { get; private set; }

    /// <summary>Top-level (MaxLevel) ancestor keys - the quadtree roots.</summary>
    public readonly HashSet<long> TopLevelKeys = new();

    // ---- Key packing: level(4) | sz(30) | sx(30). VS world coords are non-negative. ----

    public static long SectionKey(int level, int sx, int sz) =>
        ((long)level << 60) | ((long)(sz & 0x3FFFFFFF) << 30) | (uint)(sx & 0x3FFFFFFF);

    public static int KeyLevel(long key) => (int)(key >>> 60);
    public static int KeySx(long key) => (int)(key & 0x3FFFFFFF);
    public static int KeySz(long key) => (int)((key >> 30) & 0x3FFFFFFF);

    public static long ParentKey(long key) =>
        SectionKey(KeyLevel(key) + 1, KeySx(key) >> 1, KeySz(key) >> 1);

    public static long ChildKey(long key, int qx, int qz) =>
        SectionKey(KeyLevel(key) - 1, (KeySx(key) << 1) + qx, (KeySz(key) << 1) + qz);

    public static long NeighborKey(long key, int dx, int dz) =>
        SectionKey(KeyLevel(key), KeySx(key) + dx, KeySz(key) + dz);

    /// <summary>Section footprint in blocks at this key's level.</summary>
    public static int KeyFootprintBlocks(long key) => LodSection.SectionBlocks << KeyLevel(key);

    /// <summary>
    /// Distance from a point to the nearest edge of a section's footprint, squared.
    /// Nearest-edge rather than centre: an L6 section spans 4096 blocks, so centre distance
    /// would rank a section the viewer is standing inside as far away.
    /// </summary>
    public static double NearestDistanceSqTo(long key, double x, double z)
    {
        int footprint = KeyFootprintBlocks(key);
        double minX = KeySx(key) * (double)footprint;
        double minZ = KeySz(key) * (double)footprint;
        double dx = Math.Max(0, Math.Max(minX - x, x - (minX + footprint)));
        double dz = Math.Max(0, Math.Max(minZ - z, z - (minZ + footprint)));
        return dx * dx + dz * dz;
    }

    public static int ColumnStepBlocks(int level) => LodSection.ColumnStepBlocks << level;

    /// <summary>
    /// Whether the finest resident terrain answer at this position came from loaded
    /// client/server chunks and therefore already contains vanilla's actual snow blocks.
    /// This performs resident dictionary lookups only; climate refresh must never pull
    /// sections from disk or scan block columns on the render thread.
    /// </summary>
    public bool HasObservedSnowStateAt(int blockX, int blockZ)
    {
        if (blockX < 0 || blockZ < 0) return false;

        for (int level = 0; level <= MaxLevel; level++)
        {
            int footprint = LodSection.SectionBlocks << level;
            int step = LodSection.ColumnStepBlocks << level;
            long key = SectionKey(level, blockX / footprint, blockZ / footprint);
            if (!Sections.TryGetValue(key, out LodSection? section)) continue;

            int localX = (blockX % footprint) / step;
            int localZ = (blockZ % footprint) / step;
            int col = LodSection.ColumnIndex(localX, localZ);
            if (!section.Captured[col]) continue;

            // A captured generated column is an explicit unknown, so a coarser sibling
            // aggregate must not override the finer source at this position.
            return section.IsSnowStateObserved(col);
        }

        return false;
    }

    public LodSection GetOrCreateSection(long key)
    {
        if (Sections.TryGetValue(key, out LodSection? section)) return section;

        // A previously-evicted section must come back from disk, not start empty -
        // capture merges and mip propagation would otherwise clobber stored data.
        //
        // Only a key some store actually holds can have a row. An ancestor that exists only
        // because a finer key was registered under it (see RegisterInTree) has none, so
        // asking the store for it is a synchronous miss on the game tick, paid once per
        // level every time new ground gets its first data.
        if (AvailableDataSet.Contains(key))
        {
            section = LoadFromStore?.Invoke(key);
            if (section != null)
            {
                Sections[key] = section;
                TrackResident(key);
                NoteObservedSnowStateArrival(section);
                SectionBecameResident?.Invoke(key);
                return section;
            }
        }

        Sections[key] = section = new LodSection();
        TrackResident(key);
        LoadFailed.Remove(key); // it has data again; a past miss must not block reloads
        RegisterAvailableData(key);
        RegisterInTree(key);
        return section;
    }

    /// <summary>Get a section from RAM or disk without creating an empty one. For mesh scheduling.</summary>
    public bool TryGetOrLoad(long key, out LodSection section)
    {
        if (Sections.TryGetValue(key, out section!)) return true;
        if (!HasDataSet.Contains(key)) return false;

        LodSection? loaded = LoadFromStore?.Invoke(key);
        if (loaded == null) return false;

        Sections[key] = section = loaded;
        TrackResident(key);
        NoteObservedSnowStateArrival(section);
        SectionBecameResident?.Invoke(key);
        return true;
    }

    /// <summary>Ask the storage thread to reload an evicted section; null when unavailable.</summary>
    public Action<long>? RequestAsyncLoad;

    /// <summary>
    /// A section arrived in RAM carrying stored data. Neighbouring meshes may have been
    /// built while it was absent, and a mesher cannot tell "no data here" from "not
    /// loaded yet" - the renderer subscribes to repair the sides that guessed. Not the
    /// same as MarkChanged: nothing about the world changed, only what is in memory, so
    /// this must not dirty saves, mips, or the arriving section itself.
    /// </summary>
    public Action<long>? SectionBecameResident;

    /// <summary>Keys with a reload in flight, so the render path stops re-requesting them.</summary>
    public readonly HashSet<long> LoadsInFlight = new();

    /// <summary>
    /// Subset of <see cref="LoadsInFlight"/> requested by non-renderer owners (mip propagation,
    /// deferred live captures, eager fills, direct imports) via <see cref="EnsureResident"/>.
    /// Travel cleanup never discards a required load. Invariant: RequiredLoads ⊆ LoadsInFlight.
    /// </summary>
    public readonly HashSet<long> RequiredLoads = new();

    readonly Dictionary<long, (long RequestId, long DemandGeneration)> localLoadAttempts = new();
    long nextLocalLoadRequestId;

    /// <summary>
    /// Owning-thread travel demand generation bumped on large horizontal jumps, independent of
    /// world epochs and content revisions. Stamped onto outgoing local storage reads so post-jump
    /// reads are never mistaken for pre-jump speculative reads.
    /// </summary>
    public long CurrentDemandGeneration;

    /// <summary>Record a newly queued local storage read and return its monotonic attempt id.</summary>
    public long RegisterLocalLoadRequest(long key)
    {
        long id = ++nextLocalLoadRequestId;
        localLoadAttempts[key] = (id, CurrentDemandGeneration);
        return id;
    }

    /// <summary>
    /// True when <paramref name="requestId"/> matches the active local storage attempt for
    /// <paramref name="key"/> (or when <paramref name="requestId"/> is 0 for legacy/untracked callers).
    /// A stale local completion after a remote reroute or newer attempt returns false so it can
    /// be dropped without touching the newer attempt's in-flight state.
    /// </summary>
    public bool TryGetLocalLoadAttempt(long key, long requestId, out long requestDemandGeneration)
    {
        if (requestId == 0)
        {
            requestDemandGeneration = localLoadAttempts.TryGetValue(key, out var untracked)
                ? untracked.DemandGeneration
                : 0;
            return true;
        }
        if (localLoadAttempts.TryGetValue(key, out var entry) && entry.RequestId == requestId)
        {
            requestDemandGeneration = entry.DemandGeneration;
            return true;
        }
        requestDemandGeneration = 0;
        return false;
    }

    /// <summary>
    /// Central release for any completed, failed, retried, or rerouted in-flight load.
    /// Maintains the RequiredLoads ⊆ LoadsInFlight invariant across both local and remote paths.
    /// </summary>
    public void ReleaseInFlight(long key)
    {
        LoadsInFlight.Remove(key);
        RequiredLoads.Remove(key);
        localLoadAttempts.Remove(key);
    }

    /// <summary>
    /// Discard an obsolete pre-jump speculative load on the owning thread without resolving its
    /// palette or poisoning <see cref="LoadFailed"/>. Leaves the key retryable on a return visit.
    /// </summary>
    public void CancelLoaded(long key)
    {
        System.Diagnostics.Debug.Assert(!RequiredLoads.Contains(key),
            "Required loads must never be cancelled by travel cleanup.");
        LoadsInFlight.Remove(key);
        localLoadAttempts.Remove(key);
    }

    /// <summary>
    /// Keys whose reload came back empty (row missing, or deleted as unreadable).
    /// Without this the demand planner would re-request them every frame forever,
    /// since the section never becomes resident.
    /// </summary>
    public readonly HashSet<long> LoadFailed = new();

    /// <summary>
    /// Non-blocking variant for the render path: returns false and starts a background
    /// reload rather than stalling the frame on a decompress. Exact dirty ownership or
    /// the radial demand planner re-requests the mesh once the section lands.
    /// </summary>
    public bool TryGetForRender(long key, out LodSection section)
    {
        if (Sections.TryGetValue(key, out section!)) return true;
        if (!HasDataSet.Contains(key) || LoadFailed.Contains(key)) return false;

        if (RequestAsyncLoad == null)
        {
            // No storage thread (no persistence this session): fall back to inline.
            return TryGetOrLoad(key, out section);
        }

        if (LoadsInFlight.Add(key)) RequestAsyncLoad(key);
        return false;
    }

    /// <summary>
    /// Install a section that finished loading in the background. A section that
    /// became resident while the read was in flight (a capture created or reloaded it
    /// inline) is strictly newer, so the arriving copy is discarded.
    /// Returns whether <paramref name="section"/> was actually adopted, so a caller that
    /// changed the arriving copy (a palette repair) does not report or dirty a discarded one.
    /// </summary>
    public bool InstallLoaded(long key, LodSection? section)
    {
        ReleaseInFlight(key);
        // Live data already in RAM (a capture created or reloaded it while the read was in
        // flight) is strictly newer; check this before recording a null miss so a racing
        // empty read can never poison LoadFailed for a live section.
        if (Sections.ContainsKey(key)) return false;
        if (section == null)
        {
            LoadFailed.Add(key);
            return false;
        }

        Sections[key] = section;
        TrackResident(key);
        RegisterAvailableData(key);
        NoteObservedSnowStateArrival(section);

        // Deliberately not marked render-dirty: reloads are requested by rendering AND
        // by mip propagation, and the radial planner re-requests a mesh if it still owns
        // demand here. Marking every arrival would mesh sections that only propagation
        // asked for.
        //
        // Neighbours are a different question, and the answer is not "all four" for the
        // same reason. Only a neighbour that actually built a mesh against our absence
        // needs one, which is a question about meshes and so belongs to the renderer.
        SectionBecameResident?.Invoke(key);
        return true;
    }

    /// <summary>
    /// Sections that must stay in RAM for work the eviction sweep cannot see: an eager fill
    /// loads its target and needs it still resident when the server's copy arrives to be
    /// merged. Owned by LodRemoteKeySet, which bounds it and releases every pin it takes.
    /// </summary>
    public readonly HashSet<long> EvictionPins = new();

    /// <summary>
    /// Drop cold sections from RAM (their rows stay on disk; HasDataSet keeps the
    /// quadtree semantics intact). Cold = the walk wants this area at least two
    /// levels coarser than this section, and nothing dirty references it.
    /// </summary>
    public int LastSweepChecked { get; private set; }
    public int LastSweepPinned { get; private set; }
    public int LastSweepCold { get; private set; }

    public void EvictColdSections(double camX, double camZ, int budget)
    {
        LastSweepChecked = 0;
        LastSweepPinned = 0;
        LastSweepCold = 0;
        if (budget <= 0) return;

        // Sections normally enter through the methods above. Seed only as a defensive
        // fallback for diagnostic/tests that populate the public dictionary directly.
        if (residentEvictionOrder.Count == 0 && Sections.Count > 0)
            foreach (long key in Sections.Keys) TrackResident(key);

        int available = residentEvictionOrder.Count;
        for (int n = 0; n < budget && n < available; n++)
        {
            long key = residentEvictionOrder.Dequeue();
            LastSweepChecked++;
            if (!Sections.ContainsKey(key))
            {
                residentEvictionQueued.Remove(key);
                continue;
            }

            int level = KeyLevel(key);
            if (level >= MaxLevel)
            {
                residentEvictionOrder.Enqueue(key);
                continue;
            }
            // Unsaved or unpropagated data pins a section, as does a fill waiting to merge
            // into it; a pending mesh rebuild does NOT - the scheduler demand-reloads from
            // disk when its turn comes.
            if (SaveDirty.Contains(key) || MipDirty.Contains(key) || mipParentPins.ContainsKey(key)
                || EvictionPins.Contains(key))
            {
                LastSweepPinned++;
                residentEvictionOrder.Enqueue(key);
                continue;
            }

            int footprint = KeyFootprintBlocks(key);
            double minX = KeySx(key) * (double)footprint;
            double minZ = KeySz(key) * (double)footprint;
            double dx = Math.Max(0, Math.Max(minX - camX, camX - (minX + footprint)));
            double dz = Math.Max(0, Math.Max(minZ - camZ, camZ - (minZ + footprint)));
            double distSq = dx * dx + dz * dz;

            if (WantedLevelForSq(distSq) < level + 2)
            {
                residentEvictionOrder.Enqueue(key);
                continue;
            }

            LastSweepCold++;
            Sections.Remove(key);
            residentEvictionQueued.Remove(key);
            ForgetResident(key);
            EvictedSectionsTotal++;
        }
    }

    /// <summary>
    /// The server's bound on RAM: while resident sections exceed <paramref name="maxResidentBytes"/>,
    /// drop clean ones in the order they became resident (import order, for an import), examining
    /// at most <paramref name="maxChecksPerTick"/>. Their keys stay in <see cref="HasDataSet"/> and
    /// <see cref="AvailableDataSet"/>, so a later capture or propagation reloads them from disk.
    ///
    /// Never drops what would lose or stall work: an unsaved or unpropagated section, one a mip job
    /// or result is pinned to, a pinned fill target, a top-level section, or anything
    /// <paramref name="canEvict"/> refuses - the server's caller refuses sections that are not yet
    /// durable on disk and sections an import, a claim or a deferred capture still needs.
    /// </summary>
    /// <returns>Sections evicted.</returns>
    public int EvictCleanSectionsToBudget(long maxResidentBytes, int maxChecksPerTick,
        Func<long, bool>? canEvict = null)
    {
        if (ResidentSectionBytes <= maxResidentBytes || maxChecksPerTick <= 0) return 0;
        if (residentEvictionOrder.Count == 0 && Sections.Count > 0)
            foreach (long key in Sections.Keys) TrackResident(key);

        int evicted = 0;
        int available = residentEvictionOrder.Count;
        for (int n = 0; n < maxChecksPerTick && n < available && ResidentSectionBytes > maxResidentBytes; n++)
        {
            long key = residentEvictionOrder.Dequeue();
            if (!Sections.ContainsKey(key))
            {
                residentEvictionQueued.Remove(key);
                continue;
            }
            if (KeyLevel(key) >= MaxLevel || SaveDirty.Contains(key) || MipDirty.Contains(key)
                || mipInFlight.ContainsKey(key) || mipParentPins.ContainsKey(key)
                || EvictionPins.Contains(key) || QueuedSaveRevision(key) != 0
                || canEvict?.Invoke(key) == false)
            {
                residentEvictionOrder.Enqueue(key);
                continue;
            }

            Sections.Remove(key);
            residentEvictionQueued.Remove(key);
            ForgetResident(key);
            EvictedSectionsTotal++;
            BudgetEvictions++;
            evicted++;
        }
        return evicted;
    }

    void TrackResident(long key)
    {
        MeasureResident(key);
        if (!residentEvictionQueued.Add(key)) return;
        residentEvictionOrder.Enqueue(key);
    }

    public static int WantedLevelFor(double distance)
    {
        // DetailDistance names the first actual transition: L0 below it, L1 at it.
        // Each later level begins twice as far away as the previous one.
        for (int level = MaxLevel; level > 0; level--)
        {
            if (distance >= levelThresholds[level - 1]) return level;
        }
        return 0;
    }

    /// <summary>
    /// The same answer as <see cref="WantedLevelFor"/>, from the SQUARED distance.
    ///
    /// The quadtree walk asks this once per visited node, and every caller had to take a
    /// square root to ask. That is avoidable: level L (for L &gt; 0) is wanted from
    /// its configured threshold outward, so the question is a comparison against a fixed
    /// radius per level, and comparisons survive squaring.
    ///
    /// Measured at 951 resident sections, the walk cost 387us a frame and the prune pass
    /// runs the same test over the whole dirty set on top of that.
    ///
    /// The table is rebuilt when any threshold changes, which .dlconfig can do live.
    /// Callers are the render frame and the eviction sweep, both on the main thread, so
    /// no lock is needed; a worker must not call this.
    /// </summary>
    public static int WantedLevelForSq(double distanceSq)
    {
        if (wantedTableRevision != DetailPolicyRevision) RebuildWantedTable();

        for (int level = MaxLevel; level > 0; level--)
        {
            if (distanceSq >= wantedThresholdSq[level]) return level;
        }
        return 0;
    }

    static int wantedTableRevision = -1;
    static readonly double[] wantedThresholdSq = new double[MaxLevel + 1];

    static void RebuildWantedTable()
    {
        wantedThresholdSq[0] = 0;
        for (int level = 1; level <= MaxLevel; level++)
        {
            double radius = levelThresholds[level - 1];
            wantedThresholdSq[level] = radius * radius;
        }
        wantedTableRevision = DetailPolicyRevision;
    }

    void RegisterInTree(long key)
    {
        while (true)
        {
            if (HasDataSet.Add(key)) HasDataRevision++;
            if (KeyLevel(key) == MaxLevel)
            {
                TopLevelKeys.Add(key);
                return;
            }
            key = ParentKey(key);
        }
    }

    void RegisterAvailableData(long key)
    {
        if (AvailableDataSet.Add(key)) AvailableDataRevision++;
    }

    /// <summary>
    /// Record that a section's content changed.
    ///
    /// A neighbour's mesh hides its faces against our edge columns, so a change on a
    /// shared edge really does make the neighbour's mesh wrong. A change in the interior
    /// does not, and every caller used to claim all four anyway - which is where a
    /// stationary world turned 64 changed sections into 5,057 mesh rebuilds, because the
    /// same five-way fan-out repeats at every level of the mip pyramid.
    ///
    /// <paramref name="touchedEdges"/> defaults to every edge, so a caller that genuinely
    /// does not know - a whole-section install, a palette repair - keeps the old
    /// conservative behaviour by saying nothing. Only callers holding a real answer
    /// narrow it.
    /// </summary>
    public void MarkChanged(long key, int touchedEdges = LodSection.EdgeAll)
    {
        MarkChangedCalls++;
        MeasureResident(key);
        contentRevisions[key] = ContentRevision(key) + 1;
        RenderDirty.Add(key);
        MarkChangedRenderDirtied++;
        MarkSaveDirty(key);
        if (KeyLevel(key) < MaxLevel) MipDirty.Add(key);

        for (int d = 0; d < 4; d++)
        {
            long nk = NeighborKey(key, d == 0 ? -1 : d == 1 ? 1 : 0, d == 2 ? -1 : d == 3 ? 1 : 0);
            if (!Sections.ContainsKey(nk)) continue;

            // Bit order matches the neighbour order above: -X, +X, -Z, +Z.
            if ((touchedEdges & (1 << d)) == 0)
            {
                MarkChangedNeighborsSkipped++;
                continue;
            }

            RenderDirty.Add(nk);
            MarkChangedRenderDirtied++;
        }
    }

    /// <summary>
    /// Record an observed snow answer change. Provenance always becomes durable and
    /// propagates outward, but only an effective bare/snow transition changes the material
    /// marker in the mesh payload. Upgrading unknown bare terrain to observed bare terrain
    /// therefore does not rebuild an otherwise identical mesh.
    /// </summary>
    public void MarkSnowStateObservationChanged(long key, bool appearanceChanged = true)
    {
        MeasureResident(key);
        if (KeyLevel(key) == 0) NoteSnowStateObservationChanged();
        contentRevisions[key] = ContentRevision(key) + 1;
        if (appearanceChanged) RenderDirty.Add(key);
        MarkSaveDirty(key);
        if (KeyLevel(key) < MaxLevel) MipDirty.Add(key);
    }

    /// <summary>Tell climate refresh that new authoritative coverage is available.</summary>
    public void NoteSnowStateObservationChanged()
    {
        SnowStateObservationRevision++;
        LastSnowStateObservationChangeMs = Environment.TickCount64;
    }

    void NoteObservedSnowStateArrival(LodSection section)
    {
        if (section.HasAnyObservedSnowState) NoteSnowStateObservationChanged();
    }

    /// <summary>
    /// Record a change to the row that must become durable. Kept separate from content
    /// revisions because clearing ApplyToParent changes the stored row without changing
    /// terrain content.
    /// </summary>
    public void MarkSaveDirty(long key)
    {
        persistenceRevisions[key] = PersistenceRevision(key) + 1;
        SaveDirty.Add(key);
    }

    /// <summary>
    /// Reserve the current row revision for a background snapshot. Dirty state remains
    /// set until the storage thread acknowledges this exact revision.
    /// </summary>
    public bool TryQueueSave(long key, out long revision)
    {
        revision = PersistenceRevision(key);
        if (!SaveDirty.Contains(key) || revision == 0) return false;
        if (queuedSaveRevisions.GetValueOrDefault(key) >= revision) return false;
        queuedSaveRevisions[key] = revision;
        return true;
    }

    /// <summary>Undo a reservation that the storage queue could not accept.</summary>
    public void CancelQueuedSave(long key, long revision)
    {
        if (queuedSaveRevisions.GetValueOrDefault(key) == revision)
            queuedSaveRevisions.Remove(key);
    }

    /// <summary>
    /// Apply one storage acknowledgement. Success clears dirty state only when it names
    /// the newest row revision; a failure or stale success leaves the obligation intact,
    /// and a stale success restarts its age (<see cref="LodSaveDirtySet.Saved"/>).
    /// </summary>
    /// <returns>True only when the newest revision became durable.</returns>
    public bool CompleteSave(long key, long revision, bool succeeded)
    {
        if (queuedSaveRevisions.GetValueOrDefault(key) == revision)
            queuedSaveRevisions.Remove(key);

        if (!succeeded) return false;
        if (PersistenceRevision(key) != revision)
        {
            SaveDirty.Saved(key);
            return false;
        }
        SaveDirty.Remove(key);
        return true;
    }

    /// <summary>
    /// Registers a stored section KEY from the persistent cache - no data attached.
    /// The quadtree skeleton (HasDataSet/TopLevelKeys) and pending-mip flags come
    /// from keys alone; section data demand-loads when first needed, so join time
    /// and RAM stay independent of how much was ever explored.
    /// </summary>
    public void InstallStoredKey(int level, int sx, int sz, bool applyToParent)
    {
        long key = SectionKey(level, sx, sz);
        RegisterAvailableData(key);
        RegisterInTree(key);
        if (applyToParent && level < MaxLevel) MipDirty.Add(key);
    }

    // ---- Mip propagation (child → parent), worker-built and revision-validated ----

    /// <summary>
    /// Freeze a bounded set of pending children for the mip worker. Dirty state is not
    /// cleared here: it is the durable rerun obligation until a matching result commits.
    /// </summary>
    public List<MipJob> CreatePropagationJobs(long epoch, int maxSections,
        IReadOnlyDictionary<string, int>? wetLiquids = null)
    {
        var jobs = new List<MipJob>(maxSections);
        if (MipDirty.Count == 0 || maxSections <= 0) return jobs;

        var batch = new List<long>(maxSections);
        foreach (long key in MipDirty)
        {
            if (mipInFlight.ContainsKey(key)) continue;
            batch.Add(key);
            if (batch.Count >= maxSections) break;
        }

        foreach (long childKey in batch)
        {
            // Both sides must be in RAM before the flag may be cleared. Clearing it
            // while a section is still on disk would drop the propagation on the
            // floor, so a section awaiting a reload simply stays pending and is
            // retried on a later tick.
            long parentKey = ParentKey(childKey);
            if (!EnsureResident(childKey)) continue;
            if (!EnsureResident(parentKey)) continue;

            if (!Sections.TryGetValue(childKey, out LodSection? child) || child.CapturedColumns == 0)
            {
                MipDirty.Remove(childKey);
                MarkSaveDirty(childKey); // persist the cleared ApplyToParent flag
                continue;
            }

            long revision = ContentRevision(childKey);
            mipInFlight[childKey] = revision;
            mipParentPins[parentKey] = mipParentPins.GetValueOrDefault(parentKey) + 1;
            jobs.Add(LodMip.CreateJob(epoch, childKey, revision, child,
                KeySx(childKey) & 1, KeySz(childKey) & 1, wetLiquids));
        }

        return jobs;
    }

    /// <summary>
    /// Publish one worker result if the child still has exactly the revision that was
    /// snapshotted. A stale or failed result releases its slot but leaves MipDirty set,
    /// so the newest content is scheduled again rather than overwritten.
    /// </summary>
    public bool CompletePropagation(MipResult result)
    {
        if (!mipInFlight.TryGetValue(result.ChildKey, out long expectedRevision)
            || expectedRevision != result.ChildRevision) return false;

        mipInFlight.Remove(result.ChildKey);
        long parentKey = ParentKey(result.ChildKey);
        if (mipParentPins.TryGetValue(parentKey, out int pins))
        {
            if (pins <= 1) mipParentPins.Remove(parentKey);
            else mipParentPins[parentKey] = pins - 1;
        }

        if (result.Failed || ContentRevision(result.ChildKey) != result.ChildRevision)
        {
            return false;
        }

        MipDirty.Remove(result.ChildKey);
        MarkSaveDirty(result.ChildKey); // persist the cleared ApplyToParent flag

        LodSection parent = GetOrCreateSection(parentKey);
        // Content change and touched edges are separate answers here for the same reason they
        // are in the capture path: a mip that rewrites only the parent's interior touches no
        // edge, and skipping MarkChanged on that would leave the parent's own mesh, save row
        // and mip obligation stale. See G138.
        int parentEdges = LodMip.ApplyToParent(
            result, parent, out bool parentChanged, out bool snowStateChanged,
            out bool snowAppearanceChanged);
        if (parentChanged) MarkChanged(parentKey, parentEdges);
        else if (snowStateChanged)
            MarkSnowStateObservationChanged(parentKey, snowAppearanceChanged);
        return true;
    }

    /// <summary>
    /// True when the section is in RAM, or when there is nothing to load for it so the
    /// caller may proceed. False means a background reload was started and the caller
    /// must leave its pending work alone and retry later.
    ///
    /// This is how mip propagation avoids blocking the frame on a decompress without
    /// ever creating an empty section that would shadow -- and then overwrite -- a
    /// stored row. It is TryGetForRender's policy with one difference: a key with
    /// nothing to load is "proceed" here, rather than "no mesh".
    ///
    /// An ancestor that only the quadtree skeleton holds - synthesised when a finer key was
    /// registered, never stored anywhere - also has nothing to load. It used to start a
    /// background read anyway, which came back empty a tick or more later, once per level.
    /// That wait sat directly in front of the first mesh for brand-new ground: until the
    /// ancestors hold data their parent stands in for them, coarsely, over its whole area.
    /// </summary>
    public bool EnsureResident(long key)
    {
        if (!Sections.ContainsKey(key) && !AvailableDataSet.Contains(key)) return true;
        if (TryGetForRender(key, out _) || !LoadsInFlight.Contains(key)) return true;
        // Promote an already-pending speculative load (or mark the newly started one) as
        // required so travel cleanup never discards it before this caller retries.
        RequiredLoads.Add(key);
        return false;
    }

    public string DescribeLevels()
    {
        var counts = new int[MaxLevel + 1];
        foreach (long key in Sections.Keys) counts[KeyLevel(key)]++;
        return string.Join(" ", counts.Select((c, i) => $"L{i}:{c}"));
    }

    public void Clear()
    {
        Sections.Clear();
        residentBytes.Clear();
        ResidentSectionBytes = 0;
        BudgetEvictions = 0;
        residentEvictionOrder.Clear();
        residentEvictionQueued.Clear();
        RenderDirty.Clear();
        SaveDirty.Clear();
        MipDirty.Clear();
        mipInFlight.Clear();
        mipParentPins.Clear();
        contentRevisions.Clear();
        persistenceRevisions.Clear();
        queuedSaveRevisions.Clear();
        HasDataSet.Clear();
        HasDataRevision++;
        AvailableDataSet.Clear();
        AvailableDataRevision++;
        SnowStateObservationRevision = 0;
        LastSnowStateObservationChangeMs = 0;
        TopLevelKeys.Clear();
        LoadsInFlight.Clear();
        RequiredLoads.Clear();
        localLoadAttempts.Clear();
        CurrentDemandGeneration = 0;
        LoadFailed.Clear();
        EvictionPins.Clear();
    }
}
