using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using VintageHorizons.Net;

namespace VintageHorizons;

/// <summary>
/// Colour and tint slot for a captured block. The only part of capture that is not
/// side-agnostic: block colour comes from <c>capi.BlockTextureAtlas</c>, which a
/// dedicated server does not have. See DESIGN.md §10.4.
/// </summary>
/// <param name="blockId">Live block id from the capture.</param>
/// <param name="cx">Chunk column X, for sampling position.</param>
/// <param name="cz">Chunk column Z, for sampling position.</param>
/// <param name="sampleY">Y of the run's top, for sampling position.</param>
public delegate (int Color, byte TintSlot) LodPaletteDescriber(int blockId, int blockX, int blockY, int blockZ);

/// <summary>Which live tint applies to a block. The server has none and answers 0.</summary>
public delegate byte LodTintSlotResolver(Block block);

/// <summary>
/// The colour a stored palette entry should hold now, or 0 for a block whose colour
/// genuinely depends on where it stands and must keep whatever was captured. Sections
/// already on disk were written before the colour became section-independent, so they
/// are corrected as they load rather than discarded - see G46.
/// </summary>
public delegate int LodStableColorResolver(Block block);

/// <summary>
/// The block's slot in the texture table, or 0 for none. Client-side only: it reads the block
/// texture atlas, which a server does not have. Resolved on load like the tint slot and never
/// persisted, so an existing cache gains textures with no re-exploration.
/// </summary>
public delegate ushort LodTextureSlotResolver(Block block);

/// <summary>
/// Bounded owning-thread repair for resident palettes created while block textures were off.
/// New capture/load work resolves slots directly once the feature is enabled; this queue covers
/// only the sections that were already resident at that transition.
/// </summary>
public sealed class LodTextureSlotBackfill
{
    readonly Queue<long> pending = new();
    long currentKey;
    int nextPaletteIndex;
    bool hasCurrent;

    public bool Complete { get; private set; } = true;
    public int PendingSections => pending.Count + (hasCurrent ? 1 : 0);

    public void Begin(IEnumerable<long> keys)
    {
        pending.Clear();
        foreach (long key in keys) pending.Enqueue(key);
        currentKey = 0;
        nextPaletteIndex = 0;
        hasCurrent = false;
        Complete = pending.Count == 0;
    }

    public void Cancel()
    {
        pending.Clear();
        currentKey = 0;
        nextPaletteIndex = 0;
        hasCurrent = false;
        Complete = true;
    }

    /// <summary>
    /// Resolve at most <paramref name="maxEntries"/> palette entries and stop at an entry
    /// boundary after the elapsed allowance. One first entry always progresses.
    /// </summary>
    public int Pump(IReadOnlyDictionary<long, LodSection> sections,
        System.Func<LodPaletteEntry, ushort> resolve, int maxEntries, double maxMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(sections);
        ArgumentNullException.ThrowIfNull(resolve);
        if (maxEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxEntries));

        if (Complete) return 0;
        long started = Stopwatch.GetTimestamp();
        int examined = 0;

        while (examined < maxEntries)
        {
            if (!hasCurrent)
            {
                if (!pending.TryDequeue(out currentKey))
                {
                    Complete = true;
                    break;
                }
                nextPaletteIndex = 0;
                hasCurrent = true;
            }

            if (!sections.TryGetValue(currentKey, out LodSection? section))
            {
                hasCurrent = false;
                continue;
            }

            if (nextPaletteIndex >= section.Palette.Count)
            {
                hasCurrent = false;
                continue;
            }

            LodPaletteEntry entry = section.Palette[nextPaletteIndex];
            if (entry.BlockId > 0 && entry.TextureSlot == 0)
            {
                entry.TextureSlot = resolve(entry);
                section.Palette[nextPaletteIndex] = entry;
            }
            nextPaletteIndex++;
            examined++;

            if (examined > 0 && maxMilliseconds >= 0
                && (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency
                    >= maxMilliseconds)
            {
                break;
            }
        }

        if (hasCurrent && sections.TryGetValue(currentKey, out LodSection? current)
            && nextPaletteIndex >= current.Palette.Count)
        {
            hasCurrent = false;
        }
        if (!hasCurrent && pending.Count == 0) Complete = true;
        return examined;
    }
}

public enum LodForeignQueueOutcome
{
    Queued,
    Retryable,
    Unavailable,
}

/// <param name="Retryable">
/// Not installed, but not refused either: a merge whose target had left RAM. The source's
/// offer stays open and the pipeline asks again.
/// </param>
public readonly record struct LodForeignInstallCompletion(
    long Key, LodForeignSource Source, bool Installed, bool Retryable = false);

/// <summary>
/// Everything between "a chunk column arrived" and "a section is on disk": capture
/// scheduling, palette registration, mip propagation and persistence. Owns all mutation
/// of the <see cref="LodWorld"/>; the worker thread only reads immutable snapshots.
///
/// Side-agnostic on purpose. The client drives it from `ChunkDirty` and also renders from
/// the same LodWorld; a server drives it from `ChunkColumnLoaded` and never renders. What
/// differs between them is which chunks arrive and what a palette entry's colour is, so
/// those are the two things injected rather than branched on - a copy of this per side
/// would drift, and the mip and persistence rules are exactly what must not.
///
/// Every method here must be called from the thread that owns the world (the game tick).
/// </summary>
public class LodPipeline
{
    const int CaptureSchedulesPerTick = 8;
    const int CaptureAppliesPerTick = 8;
    internal const int PropagationsPerTick = 3;
    internal const int MaxMipBacklog = 12;
    internal const int PersistenceSnapshotsPerTick = 8;
    internal LodPipelineTickBudgets DefaultBudgets { get; set; } = LodPipelineTickBudgets.ClientDefault;
    internal const long PersistenceCheckpointIntervalMs = 30_000;
    const int MaxWorkerCaptureBacklog = 24;
    const int TextureSlotBackfillEntriesPerTick = 256;
    const double TextureSlotBackfillMaxMillisecondsPerTick = 1.0;
    const int ChunkSize = GlobalConstants.ChunkSize;

    /// <summary>
    /// Queued snapshots hold copies of their section's run data, so an unbounded queue
    /// is an unbounded memory leak if the disk can't keep up. Past this depth the
    /// sections simply stay dirty (and therefore RAM-resident) and retry later.
    /// </summary>
    internal const int MaxStorageBacklog = 256;
    const int StorageShutdownTimeoutMs = 15000;

    readonly ICoreAPI api;
    readonly ILogger logger;
    readonly LodPaletteDescriber describePalette;

    /// <summary>Tint slot for a block; the server has no tints and leaves it 0.</summary>
    readonly LodTintSlotResolver tintSlotFor;

    /// <summary>Section-independent colour for a block; the server has no atlas and leaves it 0.</summary>
    readonly LodStableColorResolver stableColorFor;
    readonly LodTextureSlotResolver textureSlotFor;
    readonly LodTextureSlotBackfill textureSlotBackfill = new();

    public bool TextureSlotsEnabled { get; private set; }
    public bool TextureSlotsPrepared => TextureSlotsEnabled && textureSlotBackfill.Complete;
    public int PendingTextureSlotBackfillSections => textureSlotBackfill.PendingSections;

    public LodWorld World { get; }
    public LodWorker Worker { get; }

    LodStore? store;
    LodStorageThread? storageThread;

    /// <summary>Block codes the registry never answered for; empty is the norm.</summary>
    public string[] UnresolvedBlockCodes() => store?.UnresolvedCodes() ?? Array.Empty<string>();

    /// <summary>
    /// Colours palette entries that were saved without one. Set by the client, which has
    /// the texture atlas; a server leaves it null, because storing 0 is what a server is
    /// supposed to do. See LodPaletteRepair for why an existing cache needs this.
    /// </summary>
    public System.Func<LodSection, int>? RepairUncoloredPalette;

    /// <summary>
    /// Gives server-authored palette entries client atlas colours after their structural
    /// decode and live block resolution. Client-only; a dedicated server leaves it null.
    /// </summary>
    public Action<LodSection>? RecolorForeignSection;

    /// <summary>Palette entries given a colour on load because the cache had none.</summary>
    public int PaletteEntriesRepaired { get; private set; }

    /// <summary>
    /// Chiselled blocks captured as their most visible material, and chisels whose contents
    /// were read but held no material that can stand in. See LodChiselStandIn.
    /// </summary>
    public long ChiselStandIns { get; private set; }
    public long ChiselsWithoutMaterial { get; private set; }

    /// <summary>Columns whose chisel contents could not be copied; they capture as before.</summary>
    public int ChiselCollectErrors => Volatile.Read(ref chiselCollectErrors);
    int chiselCollectErrors;

    readonly LodColumnQueue columnQueue = new();
    readonly BlockPos paletteSamplePos = new(0, 0, 0);
    long captureScheduleSequence;

    /// <summary>Monotonic sequence of the last capture job scheduled on this pipeline.</summary>
    public long CurrentCaptureSequence => captureScheduleSequence;

    /// <summary>
    /// False until the store exists. Nothing may touch sections before then: applying a
    /// capture to a freshly-created empty section would shadow (and later overwrite) the
    /// stored row. The column queue holds work until it flips.
    /// </summary>
    public bool Active { get; private set; }

    public bool Persisting => store != null;
    public int CachedSectionsLoaded { get; private set; }
    public int ColumnsCaptured { get; private set; }
    public int PendingColumns => columnQueue.Count;
    public int CaptureBacklogTotal => PendingColumns + CaptureBacklog;
    public long CaptureDropsUnloaded { get; private set; }
    public int CaptureErrors => Volatile.Read(ref Worker.CaptureErrors);
    public int DirtySections => World.SaveDirty.Count;
    /// <summary>
    /// How long the longest-waiting dirty section has gone without a successful write.
    ///
    /// A section stays in the dirty set while it keeps changing - `CompleteSave` clears it
    /// only when the completed revision is still the newest - but each write that lands
    /// restarts its clock, so a coarse parent re-dirtied through a whole sweep stays young
    /// while the writes keep up. This climbs when writes fail or starve, which is what the
    /// generation gate on it is for. <see cref="StorageBacklog"/> is the queue's own depth.
    /// </summary>
    public long OldestDirtyAgeMs => World.SaveDirty.OldestAgeMilliseconds;

    /// <summary>
    /// Section writes actually queued or in flight on the storage thread. This is the real
    /// save backlog, and it is already bounded: <see cref="SaveSomeDirtySections"/> stops
    /// feeding the queue at <see cref="MaxStorageBacklog"/>, so it cannot run away.
    /// </summary>
    public long StorageBacklog => storageThread?.Backlog ?? 0;
    public long SectionsSaved => storageThread == null
        ? 0
        : Math.Max(0, Interlocked.Read(ref storageThread.SectionsWritten));
    public double SavesPerSecond
    {
        get
        {
            long elapsedMs = Math.Max(0, Environment.TickCount64 - persistenceStartedMs);
            return persistenceStartedMs == 0 || elapsedMs == 0
                ? 0
                : SectionsSaved * 1000.0 / elapsedMs;
        }
    }
    public string? DbPath { get; private set; }

    // Main-thread storage cost, measured to decide whether moving SQLite work to a
    // background thread is worth its complexity.
    readonly System.Diagnostics.Stopwatch storageClock = new();
    public double SaveMsMax { get; private set; }
    public double SaveMsTotal { get; private set; }
    public int SaveCalls { get; private set; }
    public double LoadMsMax { get; private set; }
    public double LoadMsTotal { get; private set; }
    public int LoadCalls { get; private set; }
    public LodStorageThread? StorageThread => storageThread;

    /// <summary>
    /// Stamp every section row this pipeline writes with a version (terrain-change plan Phase B).
    /// Set by the server half before <see cref="Open"/>; a client cache never versions.
    /// </summary>
    public bool VersionSections { get; set; }

    /// <summary>The open cache's generation, or empty when it does not version its sections.</summary>
    public string SectionGeneration => store?.SectionGeneration ?? "";

    /// <summary>The open cache's newest committed section version, or 0.</summary>
    public long SectionVersion => store?.SectionVersion ?? 0;

    /// <summary>
    /// This client cache's record of its server's cache (see Net.LodAssistSync). Read on the
    /// owning thread at join, beside the key scan; empty when no cache is open.
    /// </summary>
    public Net.LodAssistSyncState LoadAssistSync() => store?.LoadAssistSync()
        ?? new Net.LodAssistSyncState("", Net.LodAssistSync.NoRecord, new());

    /// <summary>Owning-thread pipeline phases since the last telemetry report.</summary>
    public LodPhaseCost LoadInstallCost, FrameLoadInstallCost, FillPumpCost, ForeignInstallCost,
        CaptureScheduleCost, CaptureApplyCost, MipApplyCost, MipScheduleCost, SaveSnapshotCost,
        DirectImportApplyCost;
    public bool TrackPhaseAllocations { get; set; }

    /// <summary>Completed background-load publications since the last telemetry reset.</summary>
    public int LoadInstallItems { get; private set; }
    public long LoadInstallBytes { get; private set; }
    public int FrameLoadInstallItems { get; private set; }
    public long FrameLoadInstallBytes { get; private set; }
    /// <summary>Legacy cold-only yield counter retained for the stats and join timeline formats.</summary>
    public long FrameLoadInstallColdYields { get; private set; }
    public long TravelDiscardedLoads { get; private set; }
    public long StaleLoadResultsDropped { get; private set; }
    internal LodDrainStopStats TravelLoadDiscardStops { get; private set; }

    /// <summary>
    /// Optional owning-thread keep-check for decoded background loads requested before the
    /// latest large jump. Null on dedicated servers and tests without travel cleanup (keep all).
    /// </summary>
    public System.Func<long, bool>? ShouldKeepTravelDecodedLoad { get; set; }

    internal const int MaxTravelLoadDiscardsPerFrame = 64;
    internal const int MaxTravelLoadDiscardsPerTick = 256;
    internal const double MaxTravelLoadDiscardMillisecondsPerFrame = 0.5;
    public long ClassifyCacheHits => classifyCache.Hits;
    public long ClassifyCacheMisses => classifyCache.Misses;
    public long ClassifyCacheClears => classifyCache.Clears;
    /// <summary>
    /// Optional owning-thread check for whether a non-wet palette variant (e.g. fruit-tree
    /// species/season look) is already warm in the client's look caches.
    /// </summary>
    public System.Func<int, string, bool>? IsVariantLookCached { get; set; }
    readonly LodBlockClassificationCache classifyCache = new();
    readonly System.Func<int, (bool Valid, LodBlockClassification Value)> resolveBlockClassification;
    readonly System.Predicate<int> isBlockClassified;
    /// <summary>
    /// When a frame install pump last ran or deliberately yielded (milliseconds on
    /// <see cref="FrameInstallPumpClockMs"/>); 0 means never, which allows the tick fallback at once.
    /// </summary>
    long lastFrameInstallPumpTickMs;
    /// <summary>
    /// How long after a frame pump ran or yielded the 20 Hz tick fallback stays off. Longer than
    /// one or two catch-up ticks after a long frame, so they cannot pull a cold install onto the game
    /// tick; short enough that a paused, minimized or headless client resumes installs promptly.
    /// </summary>
    internal const long FrameInstallPumpFallbackMs = 250;
    /// <summary>Monotonic milliseconds for the fallback guard; replaceable by checks.</summary>
    internal System.Func<long> FrameInstallPumpClockMs { get; set; } = static () => Environment.TickCount64;
    /// <summary>
    /// One-shot latch (1 = set) raised by every frame pump or yield and consumed by the next tick.
    /// The tick straight after a frame pump always skips, even when a hitch frame made the wall
    /// clock jump past the fallback window; the timestamp window then covers later catch-up ticks.
    /// </summary>
    int frameInstallPumpRanSinceLastTick;
    void NoteFrameInstallPump()
    {
        Volatile.Write(ref lastFrameInstallPumpTickMs, Math.Max(1, FrameInstallPumpClockMs()));
        Volatile.Write(ref frameInstallPumpRanSinceLastTick, 1);
    }
    void ResetFrameInstallPumpGuard()
    {
        Volatile.Write(ref lastFrameInstallPumpTickMs, 0);
        Volatile.Write(ref frameInstallPumpRanSinceLastTick, 0);
    }
    /// <summary>Non-consuming view of <see cref="TryTakeTickInstallFallback"/>; checks and diagnostics only.</summary>
    internal bool TickInstallFallbackAllowed =>
        Volatile.Read(ref frameInstallPumpRanSinceLastTick) == 0 && FrameInstallPumpWindowElapsed();

    /// <summary>Consume the one-shot skip before checking the window for later catch-up ticks.</summary>
    internal bool TryTakeTickInstallFallback() =>
        Interlocked.Exchange(ref frameInstallPumpRanSinceLastTick, 0) == 0 && FrameInstallPumpWindowElapsed();

    bool FrameInstallPumpWindowElapsed()
    {
        long last = Volatile.Read(ref lastFrameInstallPumpTickMs);
        return last == 0 || FrameInstallPumpClockMs() - last > FrameInstallPumpFallbackMs;
    }
    public int PendingLoadRequests => storageThread?.PendingLoadRequests ?? 0;
    public int PendingLoadResults => storageThread?.PendingLoadResults ?? 0;
    public long PendingLoadResultBytes => storageThread?.PendingLoadResultBytes ?? 0;
    public long OldestLoadResultAgeMs => storageThread?.OldestLoadResultAgeMs ?? 0;
    public int ForeignInstallItems { get; private set; }
    public long ForeignInstallBytes { get; private set; }
    public int PendingForeignResults => storageThread?.PendingForeignResults ?? 0;
    public long PendingForeignResultBytes => storageThread?.PendingForeignResultBytes ?? 0;
    public long OldestForeignResultAgeMs => storageThread?.OldestForeignResultAgeMs ?? 0;
    public int CaptureApplyItems { get; private set; }
    public long CaptureApplyBytes { get; private set; }
    public int PendingCaptureResults => Worker.PendingCaptureResults + deferredCaptures.Count;
    public long PendingCaptureResultBytes => Worker.PendingCaptureResultBytes
        + deferredCaptures.Sum(result => result.EstimatedBytes);
    public long OldestCaptureResultAgeMs => Math.Max(Worker.OldestCaptureResultAgeMs,
        deferredCaptures.Count > 0
            ? Math.Max(0, Environment.TickCount64 - deferredCaptures[0].ReadyAtMilliseconds)
            : 0);

    readonly Queue<LodForeignInstallCompletion> foreignInstallCompletions = new();
    readonly Dictionary<long, SaveRetryState> saveRetries = new();
    readonly Queue<long> persistenceCheckpointKeys = new();
    bool persistenceCheckpointActive;
    long nextPersistenceCheckpointMs;
    long persistenceStartedMs;

    readonly record struct SaveRetryState(long Revision, int Failures, long NotBeforeMs);

    int tickCounter;
    long worldEpoch;
    public long WorldEpoch => worldEpoch;

    /// <summary>
    /// The look of a palette entry that carries a variant (LodFruitTrees): a client's answer, from
    /// its atlas. Null on a server, which stores the variant and no colour.
    /// </summary>
    public System.Func<int, string, (byte TintSlot, int Color, ushort TextureSlot)>? VariantLook { get; set; }

    /// <summary>
    /// Called after every capture of loaded chunks is applied, with the section, the chunk column,
    /// the in-game day the chunks were read, each (block, variant) the capture recorded and which of
    /// the section's columns it read: a sighting (LodSeenDays, 0.5.4-dev.42). Every observed capture calls it, looks or none, so a
    /// caller that one day stamps all terrain needs nothing more from here. Owning thread.
    /// </summary>
    public System.Action<long, int, int, double, IReadOnlyCollection<(int BlockId, string Variant)>, bool[]>? CaptureObserved { get; set; }

    /// <summary>Returns the client's current calendar-jump generation when a capture is acquired.</summary>
    public Func<int>? CurrentJumpGeneration { get; set; }

    /// <summary>Returns whether a capture acquired right now is outside the post-jump grace window.</summary>
    public Func<bool>? ShouldAllowFreshSnow { get; set; }

    /// <summary>The capture-time jump generation of the result currently invoking <see cref="CaptureObserved"/>.</summary>
    public int LastObservedJumpGeneration { get; private set; }

    /// <summary>Acquisition-time grace eligibility of the capture currently invoking <see cref="CaptureObserved"/>.</summary>
    public bool LastObservedAllowFreshSnow { get; private set; } = true;

    /// <summary>4-bit quadrant mask of columns modified by the foreign install/merge invoking <see cref="ForeignContentChanged"/>.</summary>
    public byte LastForeignChangedQuadrants { get; private set; } = 0x0F;

    /// <summary>The columns of the section the observed capture read (the worker skips one it cannot).</summary>
    readonly bool[] observedColumns = new bool[LodSection.GridSize * LodSection.GridSize];

    /// <summary>
    /// Called when a copy from elsewhere (a server or a sibling cache) changed a resident section,
    /// or became it: whatever was seen there may no longer stand (LodSightings.Validate). Owning
    /// thread.
    /// </summary>
    public System.Action<long, LodSection>? ForeignContentChanged { get; set; }
    readonly HashSet<(int, string)> observedLooks = new();

    public LodPipeline(ICoreAPI api, ILogger logger, LodPaletteDescriber describePalette,
        LodTintSlotResolver? tintSlotFor = null, LodStableColorResolver? stableColorFor = null,
        LodTextureSlotResolver? textureSlotFor = null, bool textureSlotsEnabled = true)
    {
        this.api = api;
        this.logger = logger;
        this.describePalette = describePalette;
        this.tintSlotFor = tintSlotFor ?? (_ => 0);
        this.stableColorFor = stableColorFor ?? (_ => 0);
        this.textureSlotFor = textureSlotFor ?? (_ => 0);
        TextureSlotsEnabled = textureSlotsEnabled;
        resolveBlockClassification = ResolveBlockClassification;
        isBlockClassified = classifyCache.Contains;
        World = new LodWorld();
        bool isClient = api is ICoreClientAPI;
        Worker = new LodWorker(isClient);
        if (isClient) logger.Detail("[Landscapes] Mesh workers: {0}", Worker.MeshThreads);
        Remote = new LodRemoteKeySet(World);
    }

    /// <summary>
    /// Change whether palette work may resolve block textures. Enabling starts a bounded
    /// resident-L0 backfill; capture and cache loads arriving afterward resolve directly.
    /// </summary>
    public int SetTextureSlotsEnabled(bool enabled)
    {
        if (TextureSlotsEnabled == enabled) return textureSlotBackfill.PendingSections;

        TextureSlotsEnabled = enabled;
        classifyCache.Clear();
        if (!enabled)
        {
            textureSlotBackfill.Cancel();
            return 0;
        }

        textureSlotBackfill.Begin(World.Sections.Keys.Where(key => LodWorld.KeyLevel(key) == 0));
        return textureSlotBackfill.PendingSections;
    }

    ushort ResolveTextureSlot(Block? block) =>
        TextureSlotsEnabled && block != null ? textureSlotFor(block) : (ushort)0;

    ushort ResolveTextureSlot(LodPaletteEntry entry) => entry.Variant != null
        ? VariantLookOf(entry.BlockId, entry.Variant).TextureSlot
        : ResolveTextureSlot(entry.BlockId > 0 ? api.World.GetBlock(entry.BlockId) : null);

    public void ResetStorageStats()
    {
        SaveMsMax = SaveMsTotal = LoadMsMax = LoadMsTotal = 0;
        SaveCalls = LoadCalls = 0;
    }

    public void ResetPhaseCosts()
    {
        LoadInstallCost.Reset();
        FrameLoadInstallCost.Reset();
        FillPumpCost.Reset();
        ForeignInstallCost.Reset();
        CaptureScheduleCost.Reset();
        CaptureApplyCost.Reset();
        MipApplyCost.Reset();
        MipScheduleCost.Reset();
        SaveSnapshotCost.Reset();
        DirectImportApplyCost.Reset();
        LoadInstallItems = 0;
        LoadInstallBytes = 0;
        LoadInstallStops = default;
        FrameLoadInstallItems = 0;
        FrameLoadInstallBytes = 0;
        FrameLoadInstallStops = default;
        totalColdYields += FrameLoadInstallColdYields;
        FrameLoadInstallColdYields = 0;
        totalTravelDiscardedLoads += TravelDiscardedLoads;
        TravelDiscardedLoads = 0;
        StaleLoadResultsDropped = 0;
        TravelLoadDiscardStops = default;
        ForeignInstallItems = 0;
        ForeignInstallBytes = 0;
        CaptureApplyItems = 0;
        CaptureApplyBytes = 0;
    }

    /// <summary>Note a chunk column as needing (re)capture. Safe from any thread.</summary>
    public void QueueColumn(int cx, int cz) => QueueColumn(cx, cz, urgent: false);

    public void QueueColumn(int cx, int cz, bool urgent)
    {
        // A live capture request is a live touch: no savegame import may publish this column
        // after it (plan phase 3). Before the queue add, so no capture can run untouched.
        if (TrackLiveOwnership) LiveOwnership.Touch(cx, cz);
        columnQueue.Add(((long)cz << 32) | (uint)cx, urgent);
    }

    /// <summary>
    /// Columns the live game has touched this session (plan phase 3). Reset with the world epoch.
    /// Only maintained with <see cref="TrackLiveOwnership"/>, which the server half sets.
    /// </summary>
    public LodLiveColumnOwnership LiveOwnership { get; } = new();

    /// <summary>Record live touches in <see cref="LiveOwnership"/>; the server's direct import needs them.</summary>
    public bool TrackLiveOwnership { get; set; }

    bool TryTakeColumn(out long key) => columnQueue.TryTake(out key);

    /// <summary>
    /// Whether this exact chunk's authoritative capture is already in the durable L0 row.
    /// Called immediately after a real loaded-column capture applies. A generated peek has
    /// no snow-observed provenance, and a changed authoritative capture remains SaveDirty,
    /// so neither can finish a resumable real-world generation obligation early.
    /// </summary>
    internal bool IsAuthoritativeChunkDurable(int cx, int cz)
    {
        long key = LodWorldGenSections.KeyForChunk(cx, cz);
        if (!Remote.IsHeldLocally(key) || World.SaveDirty.Contains(key)
            || !World.Sections.TryGetValue(key, out LodSection? section)) return false;
        return LodWorldGenSections.HasAuthoritativeColumns(section, cx, cz);
    }

    /// <summary>
    /// Whether a capture for this column is queued and has not run yet. A claim about a
    /// column must never be recorded while one is outstanding: the cache is about to change.
    /// </summary>
    internal bool IsColumnQueued(int cx, int cz) =>
        columnQueue.Contains(((long)cz << 32) | (uint)cx);

    internal bool IsChunkAwaitingPersistence(int cx, int cz) =>
        World.SaveDirty.Contains(LodWorldGenSections.KeyForChunk(cx, cz));

    /// <summary>
    /// Column fingerprints this cache has proved it captured. Empty when there is no store,
    /// which reads as "assume every column changed" - the behaviour before fingerprints.
    /// </summary>
    /// <summary>Every remembered sighting (LodSeenDays); empty without a store.</summary>
    public List<(long Key, int Quadrant, string Look, double Day, ulong[] Runs)> LoadSeenDays() =>
        store?.LoadSeenDays() ?? new List<(long, int, string, double, ulong[])>();

    public Dictionary<long, ulong> LoadColumnFingerprints() =>
        store?.LoadColumnFingerprints() ?? new Dictionary<long, ulong>();

    /// <summary>
    /// Record that this column's savegame content is captured. Callers must already have
    /// proved durability with <see cref="IsAuthoritativeChunkDurable"/>; this only writes.
    /// </summary>
    public void RememberColumnFingerprint(int cx, int cz, ulong fingerprint)
    {
        // On the storage thread when there is one: a synchronous write here waited on the
        // store's transaction lock on the server tick, behind whatever checkpoint was committing.
        if (storageThread != null)
            storageThread.EnqueueClaimWrite(new LodColumnClaimWrite(
                new[] { new LodColumnClaim(cx, cz, fingerprint) }, Forget: false, Confirm: false));
        else store?.SaveColumnFingerprint(cx, cz, fingerprint, 0);
    }

    /// <summary>
    /// Drop a column's claim, so nothing skips it until it has been captured again. Used
    /// when the background audit finds the savegame no longer matches what was recorded.
    /// </summary>
    public void ForgetColumnFingerprint(int cx, int cz)
    {
        if (storageThread != null)
            storageThread.EnqueueClaimWrite(new LodColumnClaimWrite(
                new[] { new LodColumnClaim(cx, cz, 0) }, Forget: true, Confirm: false));
        else store?.ForgetColumnFingerprint(cx, cz);
    }

    /// <summary>
    /// Capture a chunk column the caller already holds, rather than one the world can
    /// be asked for. <see cref="QueueColumn"/> cannot serve a peeked column: a peek
    /// puts nothing in the loaded chunk list, so the BlockAccessor lookup in
    /// ScheduleCaptures finds nothing - or, for a coordinate that also exists on disk,
    /// finds the savegame's version instead.
    ///
    /// Safe from any thread. The chunk array is copied and the rain map is cloned, so
    /// the caller can drop its references as soon as this returns. Deliberately not
    /// routed through the queued-column dedup dictionaries: that keeps this lock-free,
    /// and a duplicate capture of identical data is idempotent at apply time.
    /// </summary>
    /// <returns>False when the pipeline is closed or the inputs cannot describe a column.</returns>
    public bool CaptureColumn(int cx, int cz, IWorldChunk?[] chunks, ushort[] rainMap)
    {
        if (!Active) return false;
        if (chunks.Length == 0 || rainMap.Length < ChunkSize * ChunkSize) return false;

        var refs = new IWorldChunk?[chunks.Length];
        Array.Copy(chunks, refs, chunks.Length);

        Worker.EnqueueCapture(new CaptureJob
        {
            Epoch = worldEpoch,
            Cx = cx,
            Cz = cz,
            // This overload is used by transient worldgen peeks. It has generated
            // terrain, not the savegame's current snow accumulation.
            SnowStateObserved = false,
            Source = EnumCaptureSource.TransientPeek,
            Chunks = refs,
            RainMap = (ushort[])rainMap.Clone(),
            Chisels = CollectChisels(refs, cx, cz),
            Reeds = Reeds,
            SubmergedSlabs = SubmergedSlabs,
            WetVariants = WetVariants,
        });
        if (PreviewHeightsCaptured is { } heightsCaptured
            && refs[0]?.MapChunk?.WorldGenTerrainHeightMap is { Length: >= ChunkSize * ChunkSize } heights)
        {
            heightsCaptured(cx, cz, (ushort[])heights.Clone());
        }
        return true;
    }

    /// <summary>
    /// Server-only and optional: a previewed column's worldgen terrain heights, copied as its
    /// capture job is created, for horizon silhouettes (PLAN_HORIZON_SILHOUETTES_AND_FRONTIER
    /// 4.4). Called on whatever thread called <see cref="CaptureColumn"/>. Loaded columns do not
    /// come through here: the silhouette side reads those from the chunk-loaded event itself.
    /// </summary>
    public Action<int, int, ushort[]>? PreviewHeightsCaptured;

    /// <summary>
    /// Combined capture jobs and completed/deferred results retained by the pipeline.
    /// A producer that can throttle itself (chunk generation) must stop at the source:
    /// jobs hold unpacked chunk columns, while results retain their converted run arrays.
    /// </summary>
    public int CaptureBacklog => Worker.PendingCaptures + PendingCaptureResults;
    public bool CaptureBacklogFull => CaptureBacklog >= MaxWorkerCaptureBacklog;

    /// <summary>
    /// Open (or create) the LOD cache for the current world and adopt its key set.
    /// Failing to open is not fatal: capture and rendering work without persistence.
    /// </summary>
    /// <param name="subdir">ModData-relative directory for the cache file.</param>
    /// <param name="suffix">
    /// Appended to the world key. Belt and braces after a real bug: client and server
    /// resolve the same ModData path from the same savegame identifier, so in one process
    /// they opened one file through two connections. Naming them apart means that class of
    /// mistake cannot silently corrupt a cache even if the two ever coexist again.
    /// </param>
    public void Open(string subdir, string suffix = "")
    {
        worldEpoch++;
        classifyCache.Clear();
        ResetFrameInstallPumpGuard();
        LiveOwnership.Reset(worldEpoch);
        ClearStagedClaims();
        textureSlotBackfill.Cancel();
        string worldKey = api.World.SavegameIdentifier;
        if (string.IsNullOrEmpty(worldKey)) worldKey = "seed-" + api.World.Seed;
        worldKey = Regex.Replace(worldKey, "[^A-Za-z0-9_-]", "_");

        string dir = api.GetOrCreateDataPath(subdir);
        string dbPath = Path.Combine(dir, worldKey + suffix + ".db");

        var newStore = new LodStore(logger, VersionSections);
        if (!newStore.Open(dbPath))
        {
            newStore.Dispose();
            Active = true; // no persistence this session; everything else still works
            return;
        }

        store = newStore;
        DbPath = dbPath;
        if (VariantLook != null) newStore.ClassifyVariant = VariantLookOf;
        newStore.ClassifyBlock = ClassifyBlockCached;
        // In integrated singleplayer both pipelines share one process and therefore one
        // environment. The guarded crash hook belongs to the client cache only; a server
        // row winning the marker race would not prove client recovery on restart.
        storageThread = new LodStorageThread(
            newStore, enableMipInterruptionHook: string.IsNullOrEmpty(suffix),
            autoCommitSaves: false);
        persistenceStartedMs = Environment.TickCount64;
        nextPersistenceCheckpointMs = persistenceStartedMs + PersistenceCheckpointIntervalMs;

        // Background reloads for the render path. The loader runs on the storage
        // thread; results are installed on the world thread in Tick. The SQL read stays on the
        // storage thread, and decompression runs on its two decode workers (palette codes stay
        // pending, so the block registry is never read off-thread).
        storageThread.UseParallelStoreDecode();
        // Routing, not just loading: a key the server offered and local disk has never
        // held would come back empty from the store and land in LoadFailed, which is
        // permanent. Those go to the network instead, and the quadtree's own
        // LoadsInFlight bookkeeping covers both paths unchanged.
        World.RequestAsyncLoad = key =>
        {
            if (!Remote.WantFromRemote(key))
            {
                long requestId = World.RegisterLocalLoadRequest(key);
                storageThread?.RequestLoad(key, requestId);
            }
        };

        World.LoadFromStore = key =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            LodSection? loaded = store?.LoadSection(
                LodWorld.KeyLevel(key), LodWorld.KeySx(key), LodWorld.KeySz(key), api.World);
            double ms = clock.Elapsed.TotalMilliseconds;
            LoadCalls++;
            LoadMsTotal += ms;
            if (ms > LoadMsMax) LoadMsMax = ms;
            return loaded;
        };
        CachedSectionsLoaded = store.LoadAllKeys((level, sx, sz, applyToParent) =>
        {
            Remote.AddLocalKey(LodWorld.SectionKey(level, sx, sz));
            World.InstallStoredKey(level, sx, sz, applyToParent);
        });
        // Server-cache rows this cache's copies already contain, so a restart does not merge
        // them again. Always empty on the server half, which never merges.
        int mergeRecords = store.LoadSiblingMerges(Remote.AddMergeRecord);
        Active = true;
        logger.Notification("LOD cache: {0} ({1} persisted mip obligations)",
            dbPath, World.MipDirty.Count);
        if (mergeRecords > 0)
            logger.Detail("LOD cache: {0} server-cache rows already merged into this cache",
                mergeRecords);
    }

    /// <summary>
    /// Transfer one foreign compressed blob to the storage-owned decoder. The worker
    /// retains block codes and stored flags only; registry resolution and publication
    /// happen later on this pipeline's owning thread. A copy already in RAM is merged into,
    /// never replaced, and only when there is a reason to: a pending fill, or an offer the
    /// client wrote its own content into first. Otherwise local data has won.
    /// </summary>
    /// <param name="sourceRowid">The sibling-cache rowid the blob was read from; 0 off the network.</param>
    public LodForeignQueueOutcome QueueForeignBlob(
        long key, byte[] blob, LodForeignSource source, long sourceRowid = 0)
    {
        if (store == null || storageThread == null || blob.Length == 0)
            return LodForeignQueueOutcome.Unavailable;
        if (World.Sections.ContainsKey(key) && !Remote.CanMergeInto(key))
            return LodForeignQueueOutcome.Unavailable;
        long expectedContentRevision = World.ContentRevision(key);
        return storageThread.TryEnqueueForeign(
            worldEpoch, key, source, blob, sourceRowid, expectedContentRevision)
            ? LodForeignQueueOutcome.Queued
            : LodForeignQueueOutcome.Retryable;
    }

    public bool CanQueueForeignBlob(LodForeignSource source) =>
        storageThread?.CanEnqueueForeign(source) == true;

    public bool TryTakeForeignInstallCompletion(out LodForeignInstallCompletion completion) =>
        foreignInstallCompletions.TryDequeue(out completion);

    public int ForeignSectionsInstalled { get; private set; }

    /// <summary>
    /// Which keys a remote source can supply and which the view is waiting on. Its own
    /// class so the set logic can be tested without a game API - see LodRemoteKeySet.
    /// Private, and reached only through the delegating members below: the pipeline is
    /// the facade the mod system talks to, and two doors to the same state is how they
    /// drift apart.
    /// </summary>
    readonly LodRemoteKeySet Remote;

    /// <inheritdoc cref="LodRemoteKeySet.RemoteOnly"/>
    public HashSet<long> RemoteOnly => Remote.RemoteOnly;

    /// <inheritdoc cref="LodRemoteKeySet.MarkUnavailable"/>
    public void MarkRemoteUnavailable(long key) => Remote.MarkUnavailable(key);

    /// <inheritdoc cref="LodRemoteKeySet.AddRemoteKeys"/>
    public int AddRemoteKeys(IEnumerable<long> keys) => Remote.AddRemoteKeys(keys);

    /// <inheritdoc cref="LodRemoteKeySet.AddRemoteUpdates"/>
    public int AddRemoteUpdates(IEnumerable<long> keys) => Remote.AddRemoteUpdates(keys);

    /// <inheritdoc cref="LodRemoteKeySet.AddSiblingRows"/>
    public LodSiblingDelta AddSiblingRows(IEnumerable<LodSiblingRow> rows) =>
        Remote.AddSiblingRows(rows);

    /// <inheritdoc cref="LodRemoteKeySet.FillWanted"/>
    public long[] FillWanted() => Remote.FillWanted();

    /// <summary>Held sections still waiting for a merge from a source that has more of them.</summary>
    public int PendingFills => Remote.PendingFills;

    /// <summary>Foreign copies merged into a resident copy, and what those merges moved.</summary>
    public long ForeignMerges { get; private set; }
    public long ColumnsFilled { get; private set; }
    public long ColumnsReplaced { get; private set; }
    public long ColumnsKeptObserved { get; private set; }

    /// <summary>
    /// Newer-wins merges applied as plain fills because the client captured the section after
    /// the server's copy was read (G7): that capture is the newer of the two.
    /// </summary>
    public long MergesKeptNewerCapture { get; private set; }

    /// <summary>One line for the log: how far merging into held sections has got.</summary>
    public string DescribeFills() =>
        $"{Remote.PendingFills} fills pending ({Remote.FillsWantedNow} ready to read, "
        + $"{Remote.FillsInFlight} reading, {Remote.EagerFillsActive} loading for a level-0 rewrite), "
        + $"{ForeignMerges} merged: {ColumnsFilled} columns filled, {ColumnsReplaced} replaced by a "
        + $"newer save, {ColumnsKeptObserved} kept because only ours was observed, "
        + $"{MergesKeptNewerCapture} kept a newer capture; {Remote.FillsAlreadyComplete} already "
        + $"complete, {Remote.FillsDeferred} deferred, {Remote.FillsAbandoned} unreadable, "
        + $"{Remote.MergeRecordsAwaitingSave} records waiting for their save";

    /// <inheritdoc cref="LodRemoteKeySet.Wanted"/>
    public long[] RemoteWanted() => Remote.Wanted();

    /// <summary>The wanted remote keys and, optionally, the pending fills, added to a reused list.</summary>
    public void AppendRequestable(List<long> into, bool fills)
    {
        Remote.AppendWanted(into);
        if (fills) Remote.AppendFillWanted(into);
    }

    /// <inheritdoc cref="LodRemoteKeySet.MarkRequested"/>
    public void MarkRemoteRequested(IEnumerable<long> sent) => Remote.MarkRequested(sent);

    /// <inheritdoc cref="LodRemoteKeySet.CompleteLocalOffer"/>
    public void CompleteLocalOffer(long key, LodLocalOfferOutcome outcome) =>
        Remote.CompleteLocalOffer(key, outcome);

    /// <inheritdoc cref="LodRemoteKeySet.MarkLocalOfferAccepted"/>
    public void MarkLocalOfferAccepted(long key) => Remote.MarkLocalOfferAccepted(key);

    /// <inheritdoc cref="LodRemoteKeySet.MarkRetryable"/>
    public void MarkRemoteRetryable(long key) => Remote.MarkRetryable(key);

    /// <inheritdoc cref="LodRemoteKeySet.QueueNetworkRefresh"/>
    public bool QueueNetworkRefresh(long key, long version) => Remote.QueueNetworkRefresh(key, version);

    /// <inheritdoc cref="LodRemoteKeySet.HoldsSection"/>
    public bool HoldsSection(long key) => Remote.HoldsSection(key);

    /// <inheritdoc cref="LodRemoteKeySet.TakeNetworkRefreshOutcomes"/>
    public List<LodNetworkRefreshOutcome>? TakeNetworkRefreshOutcomes() => Remote.TakeNetworkRefreshOutcomes();

    /// <summary>
    /// Pending fills examined per tick, a dictionary lookup each. The cap only stops a first
    /// session with tens of thousands of held keys from examining all of them in one tick.
    /// </summary>
    const int FillChecksPerTick = 256;

    /// <summary>
    /// One step of the whole pipeline. Call once per game tick. <paramref name="scheduleLiveCaptures"/>
    /// false (the singleplayer pause pump) skips only new live capture scheduling, which reads the
    /// engine's chunks; results already captured, section reloads, direct-import publication, mips,
    /// saves, checkpoints and claim handling all still run, so a paused import never stalls on them.
    /// </summary>
    public void Tick(bool scheduleLiveCaptures = true) => Tick(scheduleLiveCaptures, DefaultBudgets);

    internal void Tick(bool scheduleLiveCaptures, LodPipelineTickBudgets budgets)
    {
        if (!Active) return;

        InvalidateLiveOwnedClaims();
        ApplySaveCompletions();
        DrainMergeRecords();

        LodPhaseStart phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
        InstallForeignSections();
        ForeignInstallCost.Add(phaseStart);

        phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
        InstallLoadedSections(budgets);
        LoadInstallCost.Add(phaseStart);

        // Right after loads land, so a fill whose target just arrived is wanted this tick;
        // timed in its own FillPumpCost bucket so LoadInstallCost reflects section installs only.
        phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
        Remote.PumpFills(FillChecksPerTick);
        FillPumpCost.Add(phaseStart);

        if (scheduleLiveCaptures)
        {
            phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
            ScheduleCaptures();
            CaptureScheduleCost.Add(phaseStart);
        }

        phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
        ApplyCaptureResults();
        CaptureApplyCost.Add(phaseStart);

        // Live results first, always: a savegame import publishes only after them (plan phase 3).
        if (AfterCaptureApply != null)
        {
            phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
            AfterCaptureApply(budgets.DirectApplyMaxBytes, budgets.DirectApplyMaxMs);
            DirectImportApplyCost.Add(phaseStart);
        }
        InvalidateLiveOwnedClaims();
        QueueClaimDeletionsForCleanSections();

        if (TextureSlotsEnabled && !textureSlotBackfill.Complete)
        {
            textureSlotBackfill.Pump(World.Sections, ResolveTextureSlot,
                TextureSlotBackfillEntriesPerTick, TextureSlotBackfillMaxMillisecondsPerTick);
        }

        phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
        ApplyMipResults(budgets);
        MipApplyCost.Add(phaseStart);

        phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
        ScheduleMipJobs(budgets);
        MipScheduleCost.Add(phaseStart);

        phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
        PumpPersistenceCheckpoint(budgets);
        SaveSnapshotCost.Add(phaseStart);
        tickCounter++;
    }

    /// <summary>
    /// Finish decoded foreign sections on the owning thread. Palette lookup, live policy
    /// classification, atlas recolouring, skip filtering, and publication all remain
    /// here and share the same elapsed-time/byte policy as other section installs.
    ///
    /// A key with no copy in RAM or on local disk is adopted whole. A key with a copy in RAM
    /// is merged into it (MergeForeign). A key whose only copy is on local disk cannot be
    /// merged yet, so its fill waits for that copy to load.
    /// </summary>
    void InstallForeignSections()
    {
        if (storageThread == null || store == null) return;

        var budget = new LodDrainBudget();
        while (storageThread.TryPeekForeignResult(out LodForeignDecodeResult waiting)
            && budget.TryStart(waiting.EstimatedBytes))
        {
            if (!storageThread.TryTakeForeignResult(out LodForeignDecodeResult result)) break;
            if (result.Epoch != worldEpoch) continue;

            LodSection? section = result.Section;
            bool installed = false;
            bool retryable = false;
            if (section == null)
            {
                // Corruption is terminal for this offered copy. MarkUnavailable leaves a
                // resident or locally stored copy alone, without poisoning its future reload.
                Remote.MarkUnavailable(result.Key);
            }
            else
            {
                store.ResolvePendingPalette(section, api.World);
                RecolorForeignSection?.Invoke(section);
                section.RemoveRunsWithFlag(LodPaletteEntry.FlagSkip);

                // Residency is decided here, after the callbacks above and beside the
                // mutation, so no worker result can overwrite data that became
                // authoritative after submission.
                if (World.Sections.TryGetValue(result.Key, out LodSection? held))
                {
                    MergeForeign(result, held, section);
                    installed = true;
                }
                else if (Remote.IsHeldLocally(result.Key))
                {
                    Remote.DeferFill(result.Key);
                    retryable = true;
                }
                else
                {
                    World.InstallLoaded(result.Key, section);
                    // Persist it: re-fetching a mean 45.9 KB a section every session is not
                    // an option, so a foreign section becomes local cache data after adoption.
                    World.MarkChanged(result.Key);
                    LastForeignChangedQuadrants = 0x0F;
                    ForeignContentChanged?.Invoke(result.Key, section);
                    Remote.MarkInstalled(result.Key);
                    NoteForeignMerged(result);
                    ForeignSectionsInstalled++;
                    installed = true;
                }
            }

            foreignInstallCompletions.Enqueue(new LodForeignInstallCompletion(
                result.Key, result.Source, installed, retryable));
        }

        ForeignInstallItems += budget.Items;
        ForeignInstallBytes += budget.Bytes;
    }

    /// <summary>
    /// Merge a decoded foreign copy into the resident one. The only asynchronous step was
    /// decoding the source; the merge reads and writes the live section in this one step, so
    /// no stale snapshot of the client's copy can be published (G7). A newer-wins merge also
    /// needs the client's copy unchanged since the source was handed to the decoder: anything
    /// captured after that is newer than the server's row, so it is filled around but never
    /// overwritten.
    /// </summary>
    void MergeForeign(LodForeignDecodeResult result, LodSection held, LodSection source)
    {
        LodMergeMode mode = Remote.MergeModeFor(result.Key);
        if (mode == LodMergeMode.NewerWins
            && World.ContentRevision(result.Key) != result.ExpectedContentRevision)
        {
            mode = LodMergeMode.FillMissing;
            MergesKeptNewerCapture++;
        }

        LodMergeResult merged = held.MergeFrom(source, mode);
        if (merged.ContentChanged)
        {
            World.MarkChanged(result.Key, merged.TouchedEdges);
            LastForeignChangedQuadrants = merged.ChangedQuadrants;
            ForeignContentChanged?.Invoke(result.Key, held);
            if (merged.SnowStateChanged) World.NoteSnowStateObservationChanged();
        }
        else if (merged.SnowStateChanged)
        {
            World.MarkSnowStateObservationChanged(result.Key, merged.SnowAppearanceChanged);
            LastForeignChangedQuadrants = merged.ChangedQuadrants;
            ForeignContentChanged?.Invoke(result.Key, held);
        }

        ForeignMerges++;
        ColumnsFilled += merged.ColumnsFilled;
        ColumnsReplaced += merged.ColumnsReplaced;
        ColumnsKeptObserved += merged.ColumnsKeptObserved;
        Remote.MarkInstalled(result.Key);
        NoteForeignMerged(result);
    }

    /// <summary>
    /// A sibling blob's SourceRowid is that cache's rowid; a network blob's is the server's section
    /// version. The two answer the same question for different sources and are never compared.
    /// </summary>
    void NoteForeignMerged(LodForeignDecodeResult result)
    {
        if (result.Source == LodForeignSource.ServerAssist) Remote.NoteNetworkMerged(result.Key, result.SourceRowid);
        else Remote.NoteMerged(result.Key, result.SourceRowid);
    }

    /// <summary>Hand merge records whose merged copy is now durable to the storage worker.</summary>
    void DrainMergeRecords()
    {
        if (storageThread == null) return;
        List<(long Key, long Rowid)>? ready = Remote.TakeReadyMergeRecords();
        if (ready != null) storageThread.SaveSiblingMerges(ready);
    }

    void ApplyMipResults(LodPipelineTickBudgets budgets)
    {
        for (int n = 0; n < budgets.MipPropagationsPerTick && Worker.MipResults.TryDequeue(out MipResult? result); n++)
        {
            if (result.Epoch == worldEpoch) World.CompletePropagation(result);
        }
    }

    void ScheduleMipJobs(LodPipelineTickBudgets budgets)
    {
        int capacity = budgets.MipMaxBacklog - World.MipInFlightCount;
        if (capacity <= 0) return;
        // A parent votes a wet slab as its liquid, which needs this world's liquid ids.
        foreach (MipJob job in World.CreatePropagationJobs(
            worldEpoch, Math.Min(budgets.MipPropagationsPerTick, capacity),
            api.World.Blocks.Count > 0 ? WetLiquids : null))
        {
            Worker.EnqueueMip(job);
        }
    }

    /// <summary>
    /// Drop a few cold sections from RAM around an anchor. The world keeps a rolling queue,
    /// so this never turns one game tick into a full resident-section scan.
    /// </summary>
    public bool MaybeEvictAround(double x, double z)
    {
        if (World.LoadFromStore == null) return false;
        World.EvictColdSections(x, z, 2);
        return tickCounter % 1200 == 0;
    }

    (bool Valid, LodBlockClassification Value) ResolveBlockClassification(int blockId)
    {
        Block? block = api.World.GetBlock(blockId);
        if (block == null) return (false, default);
        return (true, new LodBlockClassification(
            LodBlockPolicy.FlagsFor(block), tintSlotFor(block), stableColorFor(block),
            ResolveTextureSlot(block)));
    }

    (byte Flags, byte TintSlot, int Color, ushort TextureSlot) ClassifyBlockCached(int blockId)
    {
        LodBlockClassification classified = classifyCache.GetOrAdd(blockId, resolveBlockClassification);
        return (classified.Flags, classified.TintSlot, classified.Color, classified.TextureSlot);
    }

    int PrepareLoadedSection(LodSection? section)
    {
        if (section == null || store == null) return 0;
        store.ResolvePendingPalette(section, api.World);
        // Reclassify has just refreshed flags from the live blocks, so this drops
        // runs for anything that is no longer terrain (fire, meta) from sections
        // captured under an older policy, without needing a re-explore.
        section.RemoveRunsWithFlag(LodPaletteEntry.FlagSkip);
        return RepairUncoloredPalette?.Invoke(section) ?? 0;
    }

    enum DecodedLoadDisposition
    {
        Keep,
        StaleAttempt,
        TravelObsolete,
    }

    DecodedLoadDisposition ClassifyDecodedLoad(in LodLoadResult waiting)
    {
        if (!World.TryGetLocalLoadAttempt(waiting.Key, waiting.RequestId, out long requestDemandGeneration))
            return DecodedLoadDisposition.StaleAttempt;
        if (ShouldKeepTravelDecodedLoad == null)
            return DecodedLoadDisposition.Keep;
        if (World.CurrentDemandGeneration == 0 || requestDemandGeneration == World.CurrentDemandGeneration)
            return DecodedLoadDisposition.Keep;
        if (World.RequiredLoads.Contains(waiting.Key) || World.Sections.ContainsKey(waiting.Key))
            return DecodedLoadDisposition.Keep;
        return ShouldKeepTravelDecodedLoad(waiting.Key)
            ? DecodedLoadDisposition.Keep
            : DecodedLoadDisposition.TravelObsolete;
    }

    /// <summary>
    /// Adopt sections the storage thread finished reading. Decompression already happened
    /// off-thread, but palette resolution and policy repair still touch the live registry
    /// here, so publication is bounded by both elapsed time and estimated section bytes.
    /// </summary>
    void InstallLoadedSections(LodPipelineTickBudgets budgets)
    {
        // Frames own installs while they run; the tick takes over only once frames have stopped
        // pumping for a while (paused, minimized, headless), never on back-to-back catch-up ticks.
        if (!TryTakeTickInstallFallback()) return;
        if (storageThread == null) return;

        var budget = new LodDrainBudget(budgets.LoadInstallMaxBytes, budgets.LoadInstallMaxMs);
        int discards = 0;
        bool stoppedByDiscardCount = false;
        bool stoppedByDiscardTime = false;
        while (storageThread.TryPeekLoadResult(out LodLoadResult waiting))
        {
            DecodedLoadDisposition disposition = ClassifyDecodedLoad(in waiting);
            if (disposition != DecodedLoadDisposition.Keep)
            {
                if (discards >= MaxTravelLoadDiscardsPerTick)
                {
                    stoppedByDiscardCount = true;
                    break;
                }
                if (discards > 0 && budget.Expired)
                {
                    stoppedByDiscardTime = true;
                    break;
                }
                if (!storageThread.TryTakeLoadResult(out LodLoadResult discarded)) break;
                if (disposition == DecodedLoadDisposition.StaleAttempt)
                {
                    StaleLoadResultsDropped++;
                }
                else
                {
                    World.CancelLoaded(discarded.Key);
                    TravelDiscardedLoads++;
                }
                discards++;
                continue;
            }
            if (budget.Items == 0 && discards > 0 && budget.Expired)
            {
                stoppedByDiscardTime = true;
                break;
            }
            if (!budget.TryStart(waiting.EstimatedBytes)) break;

            // Single owning-thread consumer: after the successful peek this can fail only
            // during teardown, in which case no live world remains to publish into.
            if (!storageThread.TryTakeLoadResult(out LodLoadResult result)) break;

            // Palette ids are resolved here, on the world thread, before anything can
            // read them: the storage thread must not touch the block registry.
            // The classification scan is timed with the install, as on the frame pump.
            long installStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            bool cold = IsColdInstall(result.Section);
            int repaired = PrepareLoadedSection(result.Section);
            PaletteEntriesRepaired += AdoptLoadedSection(World, result.Key, result.Section, repaired);
            NoteInstallTiming(cold, installStarted);
        }

        LoadInstallItems += budget.Items;
        LoadInstallBytes += budget.Bytes;

        // Why the drain stopped. Idle ticks (nothing admitted, nothing waiting) count nothing.
        var stops = LoadInstallStops;
        var discardStops = TravelLoadDiscardStops;
        if (storageThread.TryPeekLoadResult(out _))
        {
            if (stoppedByDiscardCount) discardStops.Count++;
            else if (stoppedByDiscardTime) discardStops.Time++;
            else stops.Record(budget.LastRefusal);
        }
        else
        {
            if (budget.Items > 0) stops.Drained++;
            else if (discards > 0) discardStops.Drained++;
        }
        LoadInstallStops = stops;
        TravelLoadDiscardStops = discardStops;
    }

    /// <summary>Record that the frame install pump deliberately yielded this frame (e.g. overrun debt)
    /// so the 20 Hz tick fallback does not override that yield within the fallback window.
    /// </summary>
    internal void MarkFrameInstallPumpSkipped() => NoteFrameInstallPump();

    /// <summary>Test seam: attach an isolated store and storage thread without touching disk paths.</summary>
    internal void AttachStorageForChecks(LodStore testStore, LodStorageThread testStorage)
    {
        classifyCache.Clear();
        ResetFrameInstallPumpGuard();
        store = testStore;
        storageThread = testStorage;
        if (VariantLook != null) testStore.ClassifyVariant = VariantLookOf;
        testStore.ClassifyBlock = ClassifyBlockCached;
        Active = true;
    }

    /// <summary>
    /// Adopt ready background loads on a rendered client frame under a tight time, byte, and
    /// item ceiling. Cold and warm installs share the same deadline.
    /// </summary>
    internal int PumpReadyLoadInstalls(long maxBytes, double maxMs, int maxItems,
        System.Func<long>? timestamp = null)
    {
        if (!Active || storageThread == null || maxItems <= 0 || maxMs <= 0.0) return 0;
        NoteFrameInstallPump();

        LodPhaseStart phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
        long durationTicks = Math.Max(1,
            (long)Math.Ceiling(maxMs * System.Diagnostics.Stopwatch.Frequency / 1000.0));
        long maxDiscardTicks = Math.Max(1,
            (long)Math.Ceiling(MaxTravelLoadDiscardMillisecondsPerFrame * System.Diagnostics.Stopwatch.Frequency / 1000.0));
        System.Func<long> clock = timestamp ?? System.Diagnostics.Stopwatch.GetTimestamp;
        var budget = new LodDrainBudget(maxBytes, clock(), durationTicks, clock);
        bool stoppedByCount = false;
        bool stoppedByDiscardCount = false;
        bool stoppedByDiscardTime = false;
        int discards = 0;
        long discardStartTicks = 0;

        while (storageThread.TryPeekLoadResult(out LodLoadResult waiting))
        {
            // Classify stale/obsolete heads before install budget checks so an
            // obsolete cold section from the departure site can never stall destination installs.
            DecodedLoadDisposition disposition = ClassifyDecodedLoad(in waiting);
            if (disposition != DecodedLoadDisposition.Keep)
            {
                if (discards >= MaxTravelLoadDiscardsPerFrame)
                {
                    stoppedByDiscardCount = true;
                    break;
                }
                if (discards > 0 && (budget.Expired || clock() - discardStartTicks >= maxDiscardTicks))
                {
                    stoppedByDiscardTime = true;
                    break;
                }
                if (discards == 0) discardStartTicks = clock();
                if (!storageThread.TryTakeLoadResult(out LodLoadResult discarded)) break;
                if (disposition == DecodedLoadDisposition.StaleAttempt)
                {
                    StaleLoadResultsDropped++;
                }
                else
                {
                    World.CancelLoaded(discarded.Key);
                    TravelDiscardedLoads++;
                }
                discards++;
                continue;
            }
            if (budget.Items == 0 && discards > 0 && budget.Expired)
            {
                stoppedByDiscardTime = true;
                break;
            }
            if (budget.Items >= maxItems)
            {
                stoppedByCount = true;
                break;
            }
            if (!budget.TryStart(waiting.EstimatedBytes)) break;
            if (!storageThread.TryTakeLoadResult(out LodLoadResult result)) break;

            long installStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            bool cold = IsColdInstall(result.Section);
            int repaired = PrepareLoadedSection(result.Section);
            PaletteEntriesRepaired += AdoptLoadedSection(World, result.Key, result.Section, repaired);
            NoteInstallTiming(cold, installStarted);
        }

        FrameLoadInstallItems += budget.Items;
        FrameLoadInstallBytes += budget.Bytes;

        var stops = FrameLoadInstallStops;
        var discardStops = TravelLoadDiscardStops;
        if (storageThread.TryPeekLoadResult(out _))
        {
            if (stoppedByDiscardCount) discardStops.Count++;
            else if (stoppedByDiscardTime) discardStops.Time++;
            else if (stoppedByCount) stops.Count++;
            else stops.Record(budget.LastRefusal);
        }
        else
        {
            if (budget.Items > 0) stops.Drained++;
            else if (discards > 0) discardStops.Drained++;
        }
        FrameLoadInstallStops = stops;
        TravelLoadDiscardStops = discardStops;

        if (budget.Items > 0 || discards > 0) FrameLoadInstallCost.Add(phaseStart);
        return budget.Items;
    }

    /// <summary>
    /// A section that still holds a block (or variant look) not yet classified this session:
    /// installing it can pay for a cold texture/atlas decode. Used for install telemetry.
    /// </summary>
    bool IsColdInstall(LodSection? section) =>
        section != null && store != null
        && store.HasUncachedPaletteBlock(section, isBlockClassified, IsVariantLookCached);

    long coldInstallItems, coldInstallTicks, warmInstallItems, warmInstallTicks;

    void NoteInstallTiming(bool cold, long startedTimestamp)
    {
        long elapsed = Math.Max(0, System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp);
        if (cold)
        {
            coldInstallItems++;
            coldInstallTicks += elapsed;
        }
        else
        {
            warmInstallItems++;
            warmInstallTicks += elapsed;
        }
    }

    /// <summary>
    /// Monotonic, never-reset install totals (owning thread) for the join timeline, which diffs
    /// consecutive readings: cold vs warm items and Stopwatch ticks, travel discards, stale drops.
    /// </summary>
    internal LodInstallTotals InstallTotals => new(
        coldInstallItems, coldInstallTicks, warmInstallItems, warmInstallTicks,
        totalTravelDiscardedLoads + TravelDiscardedLoads, totalColdYields + FrameLoadInstallColdYields);

    // ResetPhaseCosts zeroes the interval counters; fold them into these first so totals stay monotonic.
    long totalTravelDiscardedLoads;
    long totalColdYields;

    /// <summary>Why load installs stopped each tick (telemetry only).</summary>
    internal LodDrainStopStats LoadInstallStops { get; private set; }

    /// <summary>Why per-frame load installs stopped (telemetry only).</summary>
    internal LodDrainStopStats FrameLoadInstallStops { get; private set; }

    /// <summary>
    /// Installs a background read and returns how many palette repairs it may credit.
    /// A repaired copy is written back (marked changed), so the repair is done once rather
    /// than on every load for the rest of the world's life - but only when the copy was
    /// actually adopted. A live section that won the race is newer and was not repaired;
    /// crediting or dirtying it for the discarded copy's repair would be wrong.
    /// </summary>
    internal static int AdoptLoadedSection(LodWorld world, long key, LodSection? section, int repaired)
    {
        bool adopted = world.InstallLoaded(key, section);
        if (!adopted || repaired <= 0) return 0;
        world.MarkChanged(key);
        return repaired;
    }

    // ---- Capture scheduling (world thread gathers refs, worker reads blocks) ----

    void ScheduleCaptures()
    {
        int capacity = MaxWorkerCaptureBacklog - CaptureBacklog;
        if (capacity <= 0) return;

        int chunkYCount = api.World.BlockAccessor.MapSizeY / ChunkSize;

        int scheduleBudget = Math.Min(CaptureSchedulesPerTick, capacity);
        for (int n = 0; n < scheduleBudget && TryTakeColumn(out long key); n++)
        {
            int cx = (int)(key & 0xFFFFFFFF);
            int cz = (int)(key >> 32);

            IMapChunk? mapChunk = api.World.BlockAccessor.GetMapChunk(cx, cz);
            ushort[]? rainMap = mapChunk?.RainHeightMap;
            if (rainMap == null)
            {
                CaptureDropsUnloaded++;
                continue;
            }

            var chunks = new IWorldChunk?[chunkYCount];
            for (int cy = 0; cy < chunkYCount; cy++)
            {
                chunks[cy] = api.World.BlockAccessor.GetChunk(cx, cy, cz);
            }

            Worker.EnqueueCapture(new CaptureJob
            {
                Epoch = worldEpoch,
                CaptureSequence = ++captureScheduleSequence,
                Cx = cx,
                Cz = cz,
                // Loaded client/server chunks contain the actual snow layers and
                // snow-covered block variants that vanilla is drawing.
                SnowStateObserved = true,
                ObservedDay = api.World.Calendar?.TotalDays ?? double.NaN,
                JumpGeneration = CurrentJumpGeneration?.Invoke() ?? 0,
                AllowFreshSnow = ShouldAllowFreshSnow?.Invoke() ?? true,
                Chunks = chunks,
                RainMap = (ushort[])rainMap.Clone(),
                Chisels = CollectChisels(chunks, cx, cz),
                Reeds = Reeds,
                SubmergedSlabs = SubmergedSlabs,
                WetVariants = WetVariants,
                Foliage = CollectFoliage(chunks, cx, cz),
            });
        }
    }

    // Built on first use, when the world's blocks are final. Two threads may race to build it;
    // both get the same answer, and nothing writes to it afterwards.
    bool[]? reeds;
    bool[] Reeds => reeds ??= LodBlockPolicy.ReedTable(api.World.Blocks);
    byte[]? submergedSlabs;
    byte[] SubmergedSlabs => submergedSlabs ??= LodBlockPolicy.SubmergedSlabTable(api.World.Blocks);
    string?[]? wetVariants;
    string?[] WetVariants
    {
        get
        {
            return wetVariants ??= LodWetSlab.VariantTable(api.World.Blocks, SubmergedSlabs);
        }
    }

    /// <summary>
    /// What a savegame import's capture job and decoder need from this world, built here on the
    /// owning thread so the import reads exactly the tables and chisel rules live capture does.
    /// The rule delegates are the ones <see cref="CaptureColumn"/> already calls from any thread.
    /// </summary>
    internal LodDirectImportCaptureTables DirectImportTables(int chunksY,
        IReadOnlyDictionary<string, LodCaptureEntityKind> entityClasses) => new(
        Reeds, SubmergedSlabs, WetVariants,
        new LodSavegameDecodeContext
        {
            ChunksY = chunksY,
            EntityClasses = entityClasses,
            IsChisel = IsChiselBlock,
            StandsInForChisel = StandsInForChisel,
        });

    // This pipeline's own, for its own world: handed to the jobs that read wet slabs (LodWetSlab).
    IReadOnlyDictionary<string, int>? wetLiquids;
    IReadOnlyDictionary<string, int> WetLiquids => wetLiquids ??= LodWetSlab.LiquidIds(WetVariants);

    /// <summary>
    /// Copy what the column's chiselled blocks are made of, on the thread creating the job
    /// (LodChiselStandIn.Collect). A failure costs the column its stand-ins, never its
    /// capture: its chisels are then recorded exactly as they were before 0.4.62.
    /// </summary>
    List<LodChiselRecord>? CollectChisels(IWorldChunk?[] chunks, int cx, int cz)
    {
        try
        {
            return LodChiselStandIn.Collect(chunks, cx, cz, IsChiselBlock, StandsInForChisel);
        }
        catch (Exception e)
        {
            if (Interlocked.Increment(ref chiselCollectErrors) == 1)
            {
                logger.Warning("Could not read a chiselled block's contents; that column records its "
                    + "chisels as plain blocks. {0}", e);
            }
            return null;
        }
    }

    /// <summary>
    /// Copy what the column's fruit trees are showing (LodFruitTrees.Collect). A failure costs the
    /// column its variants, never its capture: its trees then keep the block's own look.
    /// </summary>
    Dictionary<int, (int BlockId, string? Variant)>? CollectFoliage(IWorldChunk?[] chunks, int cx, int cz)
    {
        try
        {
            return LodFruitTrees.Collect(chunks, cx, cz);
        }
        catch (Exception e)
        {
            if (Interlocked.Increment(ref foliageCollectErrors) == 1)
            {
                logger.Warning("Could not read a fruit tree's species; that column records its trees "
                    + "without one. {0}", e);
            }
            return null;
        }
    }

    int foliageCollectErrors;

    /// <summary>A chisel: the engine's own block class, whichever mod registered the code.</summary>
    bool IsChiselBlock(int blockId) =>
        chiselByBlockId.GetOrAdd(blockId, id => BlockOrNull(id) is Vintagestory.GameContent.BlockMicroBlock);

    /// <summary>
    /// Whether a material may stand in for a chisel: something the distant terrain draws as
    /// ground. Snow, liquid, markers and flowers would turn a carved block into a snow layer,
    /// water or nothing at all, and a block with its own entity has no fixed colour either,
    /// so each of those gives way to the next most visible material.
    /// </summary>
    bool StandsInForChisel(int blockId) =>
        standInByBlockId.GetOrAdd(blockId, id =>
        {
            Block? block = BlockOrNull(id);
            if (block == null || block.BlockId <= 0 || block.EntityClass != null) return false;
            const byte notGround = LodPaletteEntry.FlagSkip | LodPaletteEntry.FlagSnowLayer
                | LodPaletteEntry.FlagWater | LodPaletteEntry.FlagThin;
            return (LodBlockPolicy.FlagsFor(block) & notGround) == 0;
        });

    Block? BlockOrNull(int blockId) =>
        blockId > 0 && blockId < api.World.Blocks.Count ? api.World.Blocks[blockId] : null;

    // Concurrent because CaptureColumn may create jobs from any thread.
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> chiselByBlockId = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> standInByBlockId = new();

    // ---- Applying capture results: block ids → section palette ids ----

    /// <summary>
    /// Capture results whose section was evicted and is being reloaded. Bounded, and the
    /// bound is not decoration: past it the tick takes the blocking load rather than let
    /// this grow without limit, because throwing a result away loses captured terrain.
    /// </summary>
    readonly List<CaptureResult> deferredCaptures = new();

    const int MaxDeferredCaptures = 64;

    void ApplyCaptureResults()
    {
        int remaining = CaptureAppliesPerTick;
        var drain = new LodDrainBudget();

        // Results waiting on a reload get first refusal, so a section that has come back
        // is merged before anything newer touches it.
        for (int i = 0; i < deferredCaptures.Count && remaining > 0;)
        {
            if (!World.EnsureResident(deferredCaptures[i].SectionKey)) { i++; continue; }
            if (!drain.TryStart(deferredCaptures[i].EstimatedBytes)) break;
            ApplyOneCaptureResult(deferredCaptures[i]);
            deferredCaptures.RemoveAt(i);
            remaining--;
        }

        while (remaining > 0 && Worker.TryPeekCaptureResult(out CaptureResult result))
        {
            if (result.Epoch != worldEpoch)
            {
                if (!Worker.TryTakeCaptureResult(out _)) break;
                remaining--;
                continue;
            }

            // An evicted section has to come back from disk before capture may merge into
            // it, or the merge writes into an empty section that then overwrites the
            // stored row. That was solved for mip propagation and not here, so this path
            // still paid a synchronous SQLite read and a Deflate on the game tick:
            // measured at 10.60ms average and 112.98ms worst, in a 50ms tick.
            //
            // EnsureResident starts the background reload and says "not yet". The result
            // waits a tick or two, which is invisible, instead of the whole world waiting
            // on a decompress.
            if (!World.EnsureResident(result.SectionKey))
            {
                // Room is made by forcing the OLDEST result through, blocking load and
                // all, never by letting this one past. A newer result that overtook an
                // older one for the same section would leave the older one landing last,
                // writing columns that have already been superseded. The list is a queue
                // for that reason, and the bound is enforced from its head.
                if (deferredCaptures.Count >= MaxDeferredCaptures)
                {
                    if (!drain.TryStart(deferredCaptures[0].EstimatedBytes)) break;
                    if (!Worker.TryTakeCaptureResult(out result)) break;
                    ApplyOneCaptureResult(deferredCaptures[0]);
                    deferredCaptures.RemoveAt(0);
                }
                else if (!Worker.TryTakeCaptureResult(out result)) break;
                deferredCaptures.Add(result);
                remaining--;
                continue;
            }

            if (!drain.TryStart(result.EstimatedBytes)) break;
            if (!Worker.TryTakeCaptureResult(out result)) break;
            ApplyOneCaptureResult(result);
            remaining--;
        }

        CaptureApplyItems += drain.Items;
        CaptureApplyBytes += drain.Bytes;
    }

    /// <summary>Block id to palette id for the capture being applied; owning thread only.</summary>
    readonly Dictionary<int, int> capturePaletteIds = new();

    /// <summary>What remapping a capture's columns learned about snow, for the one change report.</summary>
    struct CaptureSnowTally
    {
        public bool StateChanged;
        public bool AppearanceChanged;
        public int ObservedColumns;
        public int CoveredColumns;
    }

    /// <summary>
    /// Which captures write saved state beyond their runs (plan phase 3). A live capture of loaded
    /// chunks writes block light and its observed snow; a savegame import writes the light and snow
    /// it was saved with; a generated peek writes runs only, because it has neither. Keyed to the
    /// source, not to <see cref="CaptureResult.SnowStateObserved"/>, which only a live sighting sets.
    /// </summary>
    internal static bool WritesSavedState(CaptureResult result) => result.Source switch
    {
        EnumCaptureSource.Live => result.SnowStateObserved,
        EnumCaptureSource.DirectSavegameImport => true,
        _ => false,
    };

    /// <summary>
    /// Whether a capture is a sighting: loaded chunks read right now. Only a sighting may advance
    /// live clocks - the sweep's snow observation, seen days (LodSeenDays) - or complete a live
    /// obligation such as a world-generation lease.
    /// </summary>
    internal static bool IsSighting(CaptureResult result) =>
        result.Source == EnumCaptureSource.Live && result.SnowStateObserved;

    /// <summary>
    /// Raw block ids to this section's palette ids, column by column, writing the kept runs back
    /// into <paramref name="batch"/> and, when <paramref name="writesSnow"/>, each column's snow.
    /// </summary>
    void RemapCaptureColumns(LodSection section, CaptureResult result, ulong[]?[] batch,
        bool writesSnow, ref CaptureSnowTally snow)
    {
        Dictionary<int, int> pidByBlockId = capturePaletteIds;
        pidByBlockId.Clear();

        for (int col = 0; col < batch.Length; col++)
        {
            ulong[]? runs = batch[col];
            if (runs == null) continue;

            int kept = 0;
            bool snowCovered = false;
            bool foundSurface = false;
            for (int i = 0; i < runs.Length; i++)
            {
                int blockId = LodSection.RunPaletteId(runs[i]); // raw block id from capture
                string? variant = null;
                result.RunVariants?.TryGetValue(
                    LodChiselStandIn.RunKey(col, LodSection.RunYTop(runs[i])), out variant);
                int pid;
                if (variant != null)
                {
                    // Few and far between, so the palette's own search answers these. Only a live
                    // sighting sets SnowStateObserved: a peek and a savegame import never do.
                    pid = RegisterVariantEntry(section, result.SectionKey, blockId, variant, col, runs[i]);
                    if (result.SnowStateObserved) observedLooks.Add((blockId, variant));
                }
                else if (!pidByBlockId.TryGetValue(blockId, out pid))
                {
                    // One palette entry per block id per section, coloured from the first
                    // run seen. Chiselled blocks arrive already recorded as the material that
                    // shows most (LodChiselStandIn), so they share that material's entry; only
                    // a chisel whose contents could not be read is still a chisel here, and
                    // one such chisel's answer then stands in for the whole section.
                    pid = RegisterPaletteEntry(section, result.SectionKey, blockId, col, runs[i]);
                    pidByBlockId[blockId] = pid;
                }

                // Decorative ground cover never becomes terrain: a flower would
                // otherwise be a solid, pale-grey 1-block cube.
                if ((section.Palette[pid].Flags & LodPaletteEntry.FlagSkip) != 0) continue;

                // Runs are top-down. Vanilla snow blocks are appearance layered over
                // the first real surface below them; a snow-covered block variant is
                // already that surface. Only the first retained surface answers the
                // column, so buried snow cannot repaint the landscape above it.
                // A bare crown's twigs (LodFruitTwigs) stand over the ground as air does: the snow
                // under the tree is the ground's (Sol).
                if (!foundSurface && !LodFruitTwigs.IsTwigs(section.Palette[pid].Variant))
                {
                    byte flags = section.Palette[pid].Flags;

                    // A chisel recorded as its material keeps the chisel's own snow: a
                    // snow-covered chisel variant is a different block from its planks.
                    if (result.StandInOriginals != null
                        && result.StandInOriginals.TryGetValue(
                            LodChiselStandIn.RunKey(col, LodSection.RunYTop(runs[i])), out int chisel))
                    {
                        flags = LodBlockPolicy.FlagsFor(api.World.Blocks[chisel]);
                    }

                    if ((flags & LodPaletteEntry.FlagSnowLayer) != 0)
                    {
                        snowCovered = true;
                    }
                    else
                    {
                        snowCovered |= (flags & LodPaletteEntry.FlagSnowCovered) != 0;
                        foundSurface = true;
                    }
                }

                runs[kept++] = LodSection.PackRun(pid, LodSection.RunYTop(runs[i]), LodSection.RunYBottom(runs[i]));
            }

            // An authoritative recapture upgrades generated/legacy data and can clear
            // snow that melted. A later generated peek can never erase that stronger
            // provenance or its paired coverage answer. A savegame import's snow is as saved.
            if (writesSnow)
            {
                snow.ObservedColumns++;
                if (snowCovered) snow.CoveredColumns++;
                bool wasEffectivelyCovered = section.IsSnowStateObserved(col)
                    && section.IsSnowCovered(col);
                bool coveredChanged = section.SetSnowCovered(col, snowCovered);
                bool observedChanged = section.SetSnowStateObserved(col, observed: true);
                snow.StateChanged |= coveredChanged || observedChanged;
                bool isEffectivelyCovered = section.IsSnowStateObserved(col)
                    && section.IsSnowCovered(col);
                // Packed top caps encode per-face ObservedCapBit (bit 14), so upgrading an
                // unobserved bare column to observed bare also changes the packed mesh words.
                snow.AppearanceChanged |= wasEffectivelyCovered != isEffectivelyCovered || observedChanged;
            }

            if (kept != runs.Length) batch[col] = runs[..kept];
        }
    }

    void ApplyOneCaptureResult(CaptureResult result)
    {
        LodSection section = World.GetOrCreateSection(result.SectionKey);
        ulong[]?[] batch = result.RunsByColumn;
        bool writesSavedState = WritesSavedState(result);
        bool sighting = IsSighting(result);
        var snow = new CaptureSnowTally();
        RemapCaptureColumns(section, result, batch, writesSavedState, ref snow);

        ColumnsCaptured++;
        ChiselStandIns += result.ChiselStandIns;
        ChiselsWithoutMaterial += result.ChiselsWithoutMaterial;

        // Whether anything changed and which edges it touched are two different questions.
        // A block placed in the middle of a section changes it and touches no edge, so the
        // edge mask alone is EdgeNone - and treating that as "nothing happened" let the new
        // runs into resident RAM without dirtying the L0 mesh, the persistent row or the mip
        // obligation. MarkChanged already does the right thing with EdgeNone: it advances the
        // revisions and skips all four neighbours. See G138.
        // Light moves no block, so it joins the same answer: the mesh keeps its geometry, and the
        // row, the mip and the section's light tile all still have to hear about it.
        // The columns this capture read, taken before ReplaceColumns empties the slot of every
        // column it finds unchanged: a column read again exactly as cached was still seen. Read
        // after it, a tree already cached was never seen at all (owner's report, 2026-12-05).
        if (sighting && CaptureObserved != null)
            for (int col = 0; col < observedColumns.Length; col++) observedColumns[col] = batch[col] != null;
        bool lightChanged = writesSavedState && section.SetLight(batch, result.BlockLight);
        int touchedEdges = section.ReplaceColumns(batch, out bool contentChanged);
        contentChanged |= lightChanged;
        if (contentChanged)
        {
            World.MarkChanged(result.SectionKey, touchedEdges);
            if (snow.StateChanged) World.NoteSnowStateObservationChanged();

            // A capture forced into a key only a source offered leaves a partial copy in front
            // of the source's complete one; this asks for the source's other columns.
            Remote.NoteLocalContent(result.SectionKey);
        }
        else if (snow.StateChanged)
        {
            // Both effective coverage changes and unobserved-to-observed upgrades flip bits baked
            // into packed top caps (band 3 / ObservedCapBit), so rebuild only this section's mesh;
            // snow adds no geometry and neighbours are unaffected.
            World.MarkSnowStateObservationChanged(
                result.SectionKey, snow.AppearanceChanged);
        }

        if (sighting)
        {
            SnowStateCaptured?.Invoke(result.Cx, result.Cz,
                snow.ObservedColumns, snow.CoveredColumns);
            LastObservedJumpGeneration = result.JumpGeneration;
            LastObservedAllowFreshSnow = result.AllowFreshSnow;
            try { CaptureObserved?.Invoke(result.SectionKey, result.Cx, result.Cz, result.ObservedDay, observedLooks, observedColumns); }
            finally { observedLooks.Clear(); }
        }
        observedLooks.Clear();

        if (result.Source == EnumCaptureSource.Live)
        {
            // The live capture is newer than anything a savegame import read: a claim the import
            // staged for this column no longer describes what the cache holds (plan phase 3).
            InvalidateStagedClaim(result.Cx, result.Cz);

            // Owning-thread completion for jobs that keep real engine columns resident
            // until capture has actually consumed them. This is intentionally after every
            // result, including an idempotent one: unchanged content is still a completed
            // capture obligation and its force-loaded lease must be released. A peek or an
            // import loaded nothing, so neither completes one.
            ColumnCaptured?.Invoke(result.Cx, result.Cz);
            ColumnCapturedSequence?.Invoke(result.Cx, result.Cz, result.CaptureSequence);
        }

        // ReplaceColumns copied every column it kept, and each result is applied exactly once
        // (the deferral queue removes what it applies), so the batch goes back to the pool.
        LodMeshArrays.ReturnColumnBatch(batch);
        result.RunsByColumn = Array.Empty<ulong[]?>();
    }

    // ---- Direct savegame import: batched level-0 publication and atomic claims ----

    /// <summary>
    /// Direct-import claims waiting for their level-0 row to commit, by section key. Every
    /// snapshot of the key carries all of them (<see cref="LodSaveSnapshot.ColumnClaims"/>) until
    /// a successful save acknowledges them, so a coalesced write can never drop one.
    /// </summary>
    readonly Dictionary<long, List<LodColumnClaim>> stagedClaims = new();
    readonly Dictionary<long, HashSet<LodColumnClaim>> pendingClaimDeletions = new();
    readonly HashSet<long> queuedClaimDeletions = new();

    /// <summary>Claims staged and not yet durable.</summary>
    public int StagedClaimCount { get; private set; }

    void ClearStagedClaims()
    {
        stagedClaims.Clear();
        pendingClaimDeletions.Clear();
        queuedClaimDeletions.Clear();
        StagedClaimCount = 0;
    }

    /// <summary>Whether a level-0 section still has claims waiting for its row to commit.</summary>
    public bool HasStagedClaims(long key) => stagedClaims.ContainsKey(key);

    /// <summary>
    /// Owning-thread notification that direct-import claims are durable, together with the row
    /// they describe. Never raised for a claim the live game invalidated first.
    /// </summary>
    public Action<IReadOnlyList<LodColumnClaim>>? DirectClaimsCommitted;

    /// <summary>A staged claim was dropped because the live game touched its column first.</summary>
    public Action<int, int>? DirectClaimInvalidated;

    /// <summary>Called after live capture results are applied each tick; the direct import publishes here.</summary>
    internal Action<long, double>? AfterCaptureApply;

    public long DirectColumnsApplied { get; private set; }
    public long DirectGroupsApplied { get; private set; }
    public long DirectClaimsConfirmed { get; private set; }
    public long DirectClaimsInvalidated { get; private set; }

    /// <summary>Live capture results still waiting to be applied; the direct import yields to them.</summary>
    public int LiveCaptureResultsWaiting => Worker.PendingCaptureResults;

    /// <summary>Estimated bytes of every resident section.</summary>
    public long ResidentSectionBytes => World.ResidentSectionBytes;

    /// <summary>Frozen snapshot bytes queued or being written on the storage thread.</summary>
    public long PendingSaveSnapshotBytes => storageThread?.PendingSaveSnapshotBytes ?? 0;

    /// <summary>
    /// Publish up to four savegame-import captures of one level-0 section in one pass: one
    /// palette remap per capture, one <see cref="LodSection.SetLight"/>, one
    /// <see cref="LodSection.ReplaceColumns"/>, one change report and one claim staging, instead
    /// of four full-array rebuilds, four rows and four mip obligations (plan phase 3).
    ///
    /// The caller has already proved, on this thread and just now, that the section is resident
    /// (or has nothing to load) and that every result's column is still dormant. Each result's
    /// pooled batch is returned here, exactly once. Returns whether the section changed.
    /// </summary>
    internal bool ApplyDirectImportGroup(long sectionKey, IReadOnlyList<CaptureResult> results,
        IReadOnlyList<LodColumnClaim> claims)
    {
        ulong[]?[]? combined = null;
        ushort[]? light = null;
        var snow = new CaptureSnowTally();
        bool mayHaveMutated = false;
        try
        {
            LodSection section = World.GetOrCreateSection(sectionKey);
            combined = LodMeshArrays.RentColumnBatch();
            foreach (CaptureResult result in results)
            {
                if (result.SectionKey != sectionKey)
                    throw new ArgumentException("a grouped import result belongs to another section", nameof(results));
                // Never a sighting, whatever a caller set: a saved column's snow and light are
                // written below, its looks and clocks are not.
                result.SnowStateObserved = false;
                ulong[]?[] batch = result.RunsByColumn;
                mayHaveMutated = true;
                RemapCaptureColumns(section, result, batch, writesSnow: true, ref snow);
                for (int col = 0; col < LodSection.GridSize * LodSection.GridSize && col < batch.Length; col++)
                {
                    if (batch[col] is not { } runs) continue;
                    combined[col] = runs;
                    if (result.BlockLight is { } saved && saved[col] != 0)
                        (light ??= new ushort[LodSection.GridSize * LodSection.GridSize])[col] = saved[col];
                }
                ColumnsCaptured++;
                ChiselStandIns += result.ChiselStandIns;
                ChiselsWithoutMaterial += result.ChiselsWithoutMaterial;
            }
            mayHaveMutated = true;
            bool lightChanged = section.SetLight(combined, light);
            int edges = section.ReplaceColumns(combined, out bool contentChanged);
            contentChanged |= lightChanged;
            if (contentChanged)
            {
                World.MarkChanged(sectionKey, edges);
                if (snow.StateChanged) World.NoteSnowStateObservationChanged();
                Remote.NoteLocalContent(sectionKey);
            }
            else if (snow.StateChanged)
            {
                World.MarkSnowStateObservationChanged(sectionKey, snow.AppearanceChanged);
            }

            DirectColumnsApplied += results.Count;
            DirectGroupsApplied++;
            bool changed = contentChanged || snow.StateChanged;
            StageClaims(sectionKey, claims, changed);
            return changed;
        }
        catch
        {
            if (mayHaveMutated) World.MarkSaveDirty(sectionKey);
            throw;
        }
        finally
        {
            observedLooks.Clear();
            foreach (CaptureResult result in results)
            {
                if (result.RunsByColumn.Length == 0) continue;
                LodMeshArrays.ReturnColumnBatch(result.RunsByColumn);
                result.RunsByColumn = Array.Empty<ulong[]?>();
            }
            if (combined != null) LodMeshArrays.ReturnColumnBatch(combined);
        }
    }

    /// <summary>
    /// Hold claims for the section's next committed row. An unchanged section gets a new
    /// persistence revision too, so every direct claim rides a row transaction.
    /// </summary>
    void StageClaims(long key, IReadOnlyList<LodColumnClaim> claims, bool changed)
    {
        if (claims.Count == 0) return;
        if (!stagedClaims.TryGetValue(key, out List<LodColumnClaim>? list))
            stagedClaims[key] = list = new List<LodColumnClaim>(4);
        foreach (LodColumnClaim claim in claims)
        {
            StagedClaimCount -= list.RemoveAll(c => c.Cx == claim.Cx && c.Cz == claim.Cz);
            list.Add(claim);
            StagedClaimCount++;
        }
        if (!changed) World.MarkSaveDirty(key);
    }

    /// <summary>
    /// Drop a staged claim for a live column. A frozen snapshot can still write the claim.
    /// Carry its deletion on the next dirty row, or issue an ordered forget after that save.
    /// </summary>
    internal bool InvalidateStagedClaim(int cx, int cz)
    {
        long key = LodWorldGenSections.KeyForChunk(cx, cz);
        if (!stagedClaims.TryGetValue(key, out List<LodColumnClaim>? list)) return false;
        int removed = list.RemoveAll(c => c.Cx == cx && c.Cz == cz);
        if (list.Count == 0) stagedClaims.Remove(key);
        if (removed == 0) return false;
        StagedClaimCount -= removed;
        if (storageThread != null)
        {
            if (!pendingClaimDeletions.TryGetValue(key, out HashSet<LodColumnClaim>? deletions))
                pendingClaimDeletions[key] = deletions = new();
            deletions.Add(new LodColumnClaim(cx, cz, 0));
            if (World.SaveDirty.Contains(key)) RequestPersistenceCheckpoint();
        }
        DirectClaimsInvalidated += removed;
        DirectClaimInvalidated?.Invoke(cx, cz);
        return true;
    }

    /// <summary>Drop every staged claim of <paramref name="key"/> (or of all keys) whose column is live-owned now.</summary>
    void InvalidateLiveOwnedClaims(long? key = null)
    {
        if (!TrackLiveOwnership || stagedClaims.Count == 0) return;
        List<(int, int)>? dropped = null;
        foreach ((long sectionKey, List<LodColumnClaim> list) in stagedClaims)
        {
            if (key != null && sectionKey != key.Value) continue;
            foreach (LodColumnClaim claim in list)
            {
                if (LiveOwnership.IsLiveOwned(claim.Cx, claim.Cz)) (dropped ??= new()).Add((claim.Cx, claim.Cz));
            }
        }
        if (dropped == null) return;
        foreach ((int cx, int cz) in dropped) InvalidateStagedClaim(cx, cz);
    }

    /// <summary>The claims a snapshot of this key must carry, after dropping live-owned ones.</summary>
    internal LodColumnClaim[]? ClaimsForSnapshot(long key)
    {
        if (LodWorld.KeyLevel(key) != 0 || !stagedClaims.ContainsKey(key)) return null;
        InvalidateLiveOwnedClaims(key);
        return stagedClaims.TryGetValue(key, out List<LodColumnClaim>? list) && list.Count > 0
            ? list.ToArray()
            : null;
    }

    /// <summary>Claims are durable: hand the ones still staged to the import, and stop staging them.</summary>
    void ConfirmClaims(LodColumnClaim[] claims)
    {
        List<LodColumnClaim>? confirmed = null;
        foreach (LodColumnClaim claim in claims)
        {
            if (TrackLiveOwnership && LiveOwnership.IsLiveOwned(claim.Cx, claim.Cz))
            {
                InvalidateStagedClaim(claim.Cx, claim.Cz);
                continue;
            }
            long key = claim.SectionKey;
            if (!stagedClaims.TryGetValue(key, out List<LodColumnClaim>? list) || !list.Remove(claim)) continue;
            StagedClaimCount--;
            if (list.Count == 0) stagedClaims.Remove(key);
            (confirmed ??= new List<LodColumnClaim>()).Add(claim);
        }
        if (confirmed == null) return;
        DirectClaimsConfirmed += confirmed.Count;
        DirectClaimsCommitted?.Invoke(confirmed);
    }

    void AttachClaimChanges(LodSaveSnapshot snapshot)
    {
        long key = snapshot.Key;
        snapshot.ColumnClaims = ClaimsForSnapshot(key);
        if (!queuedClaimDeletions.Contains(key) && pendingClaimDeletions.TryGetValue(key, out var deletions))
            snapshot.ColumnClaimDeletions = deletions.ToArray();
    }

    void QueueClaimDeletionsForCleanSections()
    {
        if (storageThread == null) return;
        foreach ((long key, HashSet<LodColumnClaim> deletions) in pendingClaimDeletions)
        {
            // The storage thread can prefer claim-only work over saves. Wait until the older
            // row has acknowledged before using that queue, and let newer dirty rows delete
            // the claim in their own transaction.
            if (World.QueuedSaveRevision(key) != 0 || World.SaveDirty.Contains(key)
                || !queuedClaimDeletions.Add(key)) continue;
            storageThread.EnqueueClaimWrite(new LodColumnClaimWrite(deletions.ToArray(), Forget: true, Confirm: true));
        }
    }

    void CompleteClaimDeletions(long key, LodColumnClaim[] deletions)
    {
        if (!pendingClaimDeletions.TryGetValue(key, out var pending)) return;
        pending.ExceptWith(deletions);
        if (pending.Count == 0) pendingClaimDeletions.Remove(key);
    }

    /// <summary>
    /// Drop clean resident sections over the server's byte budget (<see cref="LodWorld.EvictCleanSectionsToBudget"/>).
    /// A section is kept while it is not yet durable on disk, holds staged claims, has a capture
    /// waiting for it, or <paramref name="alsoKeep"/> says a caller still needs it.
    /// </summary>
    public int EvictCleanToBudget(long maxResidentBytes, int maxChecks, System.Func<long, bool>? alsoKeep = null)
    {
        if (World.ResidentSectionBytes <= maxResidentBytes || World.LoadFromStore == null) return 0;
        HashSet<long>? deferredKeys = null;
        if (deferredCaptures.Count > 0)
        {
            deferredKeys = new HashSet<long>();
            foreach (CaptureResult deferred in deferredCaptures) deferredKeys.Add(deferred.SectionKey);
        }
        return World.EvictCleanSectionsToBudget(maxResidentBytes, maxChecks, key =>
            Remote.IsHeldLocally(key)
            && !stagedClaims.ContainsKey(key)
            && deferredKeys?.Contains(key) != true
            && alsoKeep?.Invoke(key) != true);
    }

    /// <summary>
    /// World position of the top block of a run. The describer must get the block's own
    /// position, not a stand-in: chiselled blocks answer GetColorWithoutTint from the
    /// block entity at that exact position, and a probe at the chunk-column centre made
    /// every chisel average unknown.png instead - a real cache held that near-white
    /// (0x00FCFCFC) 8319 times. Capture results are always level 0, where a column is
    /// one block wide, and yTop is exclusive (a run spans [yBottom, yTop)).
    /// </summary>
    public static (int X, int Y, int Z) CaptureBlockPos(long sectionKey, int col, ulong run)
    {
        int localX = col % LodSection.GridSize;
        int localZ = col / LodSection.GridSize;
        return (LodWorld.KeySx(sectionKey) * LodSection.SectionBlocks + localX,
                LodSection.RunYTop(run) - 1,
                LodWorld.KeySz(sectionKey) * LodSection.SectionBlocks + localZ);
    }

    int RegisterPaletteEntry(LodSection section, long sectionKey, int blockId, int col, ulong run)
    {
        Block block = api.World.Blocks[blockId];
        (int x, int y, int z) = CaptureBlockPos(sectionKey, col, run);
        (int color, byte tintSlot) = describePalette(blockId, x, y, z);
        return section.FindOrAddPaletteEntry(blockId, color, LodBlockPolicy.FlagsFor(block),
            tintSlot, ResolveTextureSlot(block));
    }

    int RegisterVariantEntry(LodSection section, long sectionKey, int blockId, string variant,
        int col, ulong run)
    {
        (byte tintSlot, int color, ushort textureSlot) = VariantLookOf(blockId, variant);
        int pid = section.FindOrAddPaletteEntry(blockId, color,
            LodBlockPolicy.VariantFlags(LodBlockPolicy.FlagsFor(api.World.Blocks[blockId]), variant),
            tintSlot, textureSlot, variant);
        // A wet slab draws its liquid's entry over its top half, so the section must hold one
        // even where the slab is its only water.
        if (LodWetSlab.IsWet(variant)
            && WetLiquids.TryGetValue(variant, out int liquid) && liquid > 0
            && !section.Palette.Exists(e => e.BlockId == liquid && e.Variant == null))
        {
            RegisterPaletteEntry(section, sectionKey, liquid, col, run);
        }
        return pid;
    }

    /// <summary>
    /// The palette entry a capture would register for a block showing a variant: its look as
    /// <see cref="VariantLookOf"/> gives it and its flags (0.5.4-dev.40: the season's stand-in for a
    /// distant fruit tree's crown, LodFruitSeasonView). Owning thread: the look reads the atlas.
    /// </summary>
    public LodPaletteEntry VariantEntry(int blockId, string variant)
    {
        (byte tintSlot, int color, ushort textureSlot) = VariantLookOf(blockId, variant);
        return new LodPaletteEntry
        {
            BlockId = blockId,
            Color = color,
            Flags = LodBlockPolicy.VariantFlags(LodBlockPolicy.FlagsFor(api.World.Blocks[blockId]), variant),
            TintSlot = tintSlot,
            TextureSlot = textureSlot,
            Variant = variant,
        };
    }

    /// <summary>
    /// A variant's look; a server has no atlas, and stores no colour for anything. A wet slab
    /// looks like any slab of its block (LodWetSlab).
    /// </summary>
    (byte TintSlot, int Color, ushort TextureSlot) VariantLookOf(int blockId, string variant)
    {
        if (LodWetSlab.IsWet(variant))
        {
            if (blockId <= 0) return default;
            (_, byte wetTint, int wetColor, ushort wetTex) = ClassifyBlockCached(blockId);
            return (wetTint, wetColor, wetTex);
        }
        if (VariantLook == null) return ServerVariantLook(blockId > 0 ? api.World.GetBlock(blockId) : null);
        (byte tintSlot, int color, ushort textureSlot) = VariantLook(blockId, variant);
        return (tintSlot, color, TextureSlotsEnabled ? textureSlot : (ushort)0);
    }

    /// <summary>
    /// What a server, which has no atlas, stores for a variant: nothing for foliage, which every
    /// client since variants resolves itself, but every species' mean bark on a trunk. A 0.5.3
    /// client asks its foliage resolver about a trunk's variant, gets no colour back, and keeps the
    /// stored one, which as zero drew the trunk black (Sol, review of 0.5.4-dev.34).
    /// </summary>
    internal static (byte TintSlot, int Color, ushort TextureSlot) ServerVariantLook(Block? block) =>
        block != null && LodBlockPolicy.IsFruitWood(block)
            ? ((byte)LodTintRegistry.SlotNone, LodFruitTrees.FallbackBarkColor, (ushort)0)
            : default;

    /// <summary>
    /// Put every resident entry with a variant back through its look: the Fruit Tree Colors switch
    /// changes the answer, and nothing else asks again until a section is next loaded.
    /// </summary>
    public void RefreshVariantLooks()
    {
        classifyCache.Clear();
        foreach (LodSection section in World.Sections.Values)
        {
            for (int i = 0; i < section.Palette.Count; i++)
            {
                LodPaletteEntry e = section.Palette[i];
                if (e.Variant == null || e.BlockId <= 0) continue;
                (e.TintSlot, int color, e.TextureSlot) = VariantLookOf(e.BlockId, e.Variant);
                if (color != 0) e.Color = color;
                section.Palette[i] = e;
            }
        }
    }

    // ---- Persistence ----

    void ApplySaveCompletions()
    {
        if (storageThread == null) return;

        while (storageThread.TryTakeClaimCompletion(out LodClaimWriteCompletion claimWrite))
        {
            // Only ordered forgets request acknowledgements. Failed deletions stay pending.
            long key = claimWrite.Claims[0].SectionKey;
            queuedClaimDeletions.Remove(key);
            if (claimWrite.Succeeded) CompleteClaimDeletions(key, claimWrite.Claims);
        }

        while (storageThread.TryTakeSaveCompletion(out LodSaveCompletion completion))
        {
            bool newestBecameDurable = World.CompleteSave(
                completion.Key, completion.Revision, completion.Succeeded);

            if (completion.Succeeded)
            {
                if (completion.ClaimDeletions is { } deletions)
                    CompleteClaimDeletions(completion.Key, deletions);
                if (completion.Claims is { } claims) ConfirmClaims(claims);
                if (World.SaveDirty.Contains(completion.Key) && pendingClaimDeletions.ContainsKey(completion.Key))
                    RequestPersistenceCheckpoint();

                // A durable row is now a valid local fallback even when a still-newer
                // revision remains dirty.
                Remote.MarkPersisted(completion.Key, completion.Revision);
                if (newestBecameDurable)
                {
                    saveRetries.Remove(completion.Key);
                    SectionPersisted?.Invoke(completion.Key);
                }
                continue;
            }

            // A stale failure must not delay a newer snapshot already in flight.
            if (World.PersistenceRevision(completion.Key) != completion.Revision
                || World.QueuedSaveRevision(completion.Key) != 0) continue;

            int failures = 1;
            if (saveRetries.TryGetValue(completion.Key, out SaveRetryState prior)
                && prior.Revision == completion.Revision)
            {
                failures = prior.Failures + 1;
            }
            saveRetries[completion.Key] = new SaveRetryState(
                completion.Revision, failures,
                Environment.TickCount64 + LodSaveRetry.DelayMilliseconds(failures));
        }
    }

    /// <summary>
    /// Owning-thread notification that the newest row for a key became durable. The server
    /// uses level-zero notifications to tell clients about refreshed terrain only after the
    /// blob reader can actually serve it.
    /// </summary>
    public Action<long>? SectionPersisted;

    /// <summary>Owning-thread notification that a queued column capture was applied.</summary>
    public Action<int, int>? ColumnCaptured;

    /// <summary>Owning-thread notification with the job's schedule sequence, so callers can reject pre-submission captures.</summary>
    public Action<int, int, long>? ColumnCapturedSequence;

    /// <summary>
    /// Owning-thread summary of an authoritative loaded-column snow observation. Used by
    /// the server's finite snow scheduler; zero covered means bare now, never incapable.
    /// </summary>
    public Action<int, int, int, int>? SnowStateCaptured;

    void SaveSomeDirtySections(int budget)
    {
        if (store == null || storageThread == null || World.SaveDirty.Count == 0 || budget <= 0) return;

        storageClock.Restart();
        foreach (long key in World.SaveDirty)
        {
            if (storageThread.Backlog >= MaxStorageBacklog) break;
            long revision = World.PersistenceRevision(key);
            if (saveRetries.TryGetValue(key, out SaveRetryState retry)
                && retry.Revision == revision && Environment.TickCount64 < retry.NotBeforeMs)
                continue;
            if (!World.Sections.TryGetValue(key, out LodSection? section)) continue;
            if (World.QueuedSaveRevision(key) != 0) continue;
            if (!World.TryQueueSave(key, out revision)) continue;

            // Freeze on this thread (the section keeps mutating), compress and
            // write on the storage thread.
            var snap = LodSaveSnapshot.Of(LodWorld.KeyLevel(key), LodWorld.KeySx(key), LodWorld.KeySz(key),
                revision, section, api.World, World.MipDirty.Contains(key));
            AttachClaimChanges(snap);
            if (!storageThread.Enqueue(snap))
            {
                World.CancelQueuedSave(key, revision);
                break;
            }
            if (--budget <= 0) break;
        }

        double ms = storageClock.Elapsed.TotalMilliseconds;
        SaveCalls++;
        SaveMsTotal += ms;
        if (ms > SaveMsMax) SaveMsMax = ms;
    }

    /// <summary>
    /// Freeze one fixed RAM checkpoint over several ticks, then publish it to SQLite as
    /// one transaction. Newer mutations remain dirty and belong to the next checkpoint.
    /// Snapshot creation must stay on this thread because sections mutate in place, but
    /// its elapsed time, bytes and item count are bounded; compression and I/O are not.
    /// </summary>
    void PumpPersistenceCheckpoint(LodPipelineTickBudgets budgets)
    {
        if (store == null || storageThread == null) return;

        long now = Environment.TickCount64;
        if (!persistenceCheckpointActive)
        {
            // Do not overlap transactions. An immediate follow-up begins on the first
            // tick after the previous batch is durable and its acknowledgements apply.
            if (now < nextPersistenceCheckpointMs || storageThread.Backlog > 0) return;

            // Cap one checkpoint's frozen copies. Anything beyond the cap remains dirty
            // in authoritative RAM for the next checkpoint instead of forcing extra disk
            // transactions or an unbounded snapshot allocation burst.
            foreach (long key in World.SaveDirty)
            {
                if (!ReadyForPersistenceSnapshot(key, now)) continue;
                persistenceCheckpointKeys.Enqueue(key);
                if (persistenceCheckpointKeys.Count >= MaxStorageBacklog) break;
            }
            persistenceCheckpointActive = persistenceCheckpointKeys.Count > 0;
            if (!persistenceCheckpointActive)
            {
                nextPersistenceCheckpointMs = now + PersistenceCheckpointIntervalMs;
                return;
            }
        }

        storageClock.Restart();
        var drain = new LodDrainBudget(budgets.SnapshotMaxBytes, budgets.SnapshotMaxMs);
        int remaining = budgets.SnapshotsPerTick;
        while (remaining > 0 && persistenceCheckpointKeys.TryDequeue(out long key))
        {
            long revision = World.PersistenceRevision(key);
            if (saveRetries.TryGetValue(key, out SaveRetryState retry)
                && retry.Revision == revision && now < retry.NotBeforeMs)
                continue;
            if (!World.Sections.TryGetValue(key, out LodSection? section)) continue;
            if (World.QueuedSaveRevision(key) != 0) continue;
            if (!drain.TryStart(section.EstimatedContentBytes))
            {
                persistenceCheckpointKeys.Enqueue(key);
                break;
            }
            if (!World.TryQueueSave(key, out revision)) continue;

            var snapshot = LodSaveSnapshot.Of(
                LodWorld.KeyLevel(key), LodWorld.KeySx(key), LodWorld.KeySz(key),
                revision, section, api.World, World.MipDirty.Contains(key));
            AttachClaimChanges(snapshot);
            if (!storageThread.Enqueue(snapshot))
            {
                World.CancelQueuedSave(key, revision);
                persistenceCheckpointKeys.Enqueue(key);
                break;
            }
            remaining--;
        }

        if (drain.Items > 0)
        {
            double ms = storageClock.Elapsed.TotalMilliseconds;
            SaveCalls++;
            SaveMsTotal += ms;
            if (ms > SaveMsMax) SaveMsMax = ms;
        }

        if (persistenceCheckpointKeys.Count == 0)
        {
            // Snapshot keys still have queued revisions until this transaction finishes,
            // so any ready key here belongs to later work. Keep draining such a backlog
            // checkpoint-by-checkpoint without inserting the ordinary 30-second pause.
            bool readyFollowUp = HasReadyPersistenceSnapshot(now);
            storageThread.CommitPendingSaves();
            persistenceCheckpointActive = false;
            nextPersistenceCheckpointMs = NextPersistenceCheckpointStart(now, readyFollowUp);
        }
    }

    internal static long NextPersistenceCheckpointStart(long now, bool readyFollowUp) =>
        readyFollowUp ? now : now + PersistenceCheckpointIntervalMs;

    /// <summary>
    /// Let a bounded real-world generation tile request durability without waiting for the
    /// ordinary 30-second cache cadence. Snapshot creation and storage remain under the same
    /// per-tick budgets and transaction path.
    /// </summary>
    internal void RequestPersistenceCheckpoint() => nextPersistenceCheckpointMs = 0;

    bool ReadyForPersistenceSnapshot(long key, long now)
    {
        if (!World.Sections.ContainsKey(key) || World.QueuedSaveRevision(key) != 0) return false;
        long revision = World.PersistenceRevision(key);
        return !saveRetries.TryGetValue(key, out SaveRetryState retry)
            || retry.Revision != revision
            || now >= retry.NotBeforeMs;
    }

    bool HasReadyPersistenceSnapshot(long now)
    {
        foreach (long key in World.SaveDirty)
        {
            if (ReadyForPersistenceSnapshot(key, now)) return true;
        }
        return false;
    }

    bool FlushPersistence(int timeoutMs)
    {
        if (storageThread == null) return World.SaveDirty.Count == 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            InvalidateLiveOwnedClaims();
            ApplySaveCompletions();
            QueueClaimDeletionsForCleanSections();
            SaveSomeDirtySections(int.MaxValue);
            if (World.SaveDirty.Count == 0 && storageThread.Backlog == 0 && pendingClaimDeletions.Count == 0)
                return true;

            int remaining = timeoutMs - (int)clock.ElapsedMilliseconds;
            if (remaining <= 0) break;
            if (storageThread.Backlog > 0) storageThread.Drain(Math.Min(100, remaining));
            else Thread.Sleep(Math.Min(10, remaining));
        }

        ApplySaveCompletions();
        return World.SaveDirty.Count == 0 && storageThread.Backlog == 0 && pendingClaimDeletions.Count == 0;
    }

    string DescribeUnresolvedSaves() => string.Join(", ", World.SaveDirty
        .OrderBy(key => key)
        .Select(key => $"{LodWorld.KeyLevel(key)}:{LodWorld.KeySx(key)}:{LodWorld.KeySz(key)}"
            + $"@r{World.PersistenceRevision(key)}"
            + (World.QueuedSaveRevision(key) == 0 ? "" : $"(queued-r{World.QueuedSaveRevision(key)})")));

    /// <summary>
    /// Flush and shut the cache down. Order matters: queue everything, let the writer
    /// finish, stop the thread, and only then close the connection it was writing through.
    /// </summary>
    public void Close()
    {
        Active = false;
        worldEpoch++;
        classifyCache.Clear();
        ResetFrameInstallPumpGuard();
        World.LoadFromStore = null;
        World.RequestAsyncLoad = null;

        if (store != null)
        {
            if (storageThread != null)
            {
                FlushPersistence(StorageShutdownTimeoutMs);
                // Records whose merged copy the flush made durable reach the worker before it
                // stops, and its shutdown writes them. One released after this is lost, which
                // only means that merge runs again next session.
                DrainMergeRecords();
                storageThread.Dispose();
                ApplySaveCompletions();
                if (World.SaveDirty.Count > 0 || storageThread.Backlog > 0 || pendingClaimDeletions.Count > 0)
                    logger.Warning("Storage shutdown left unresolved saves: {0}; writer backlog: {1}; "
                        + "sections with pending claim deletions: {2}",
                        DescribeUnresolvedSaves(), storageThread.Backlog, pendingClaimDeletions.Count);
                storageThread = null;
            }
            store.Close();
            store.Dispose();
            store = null;
        }

        columnQueue.Clear();
        Remote.Clear();
        saveRetries.Clear();
        persistenceCheckpointKeys.Clear();
        persistenceCheckpointActive = false;
        nextPersistenceCheckpointMs = 0;
        persistenceStartedMs = 0;
        foreignInstallCompletions.Clear();
        // Results for the world we are leaving must not be applied to the next one.
        // Both queues, or a result held back for a reload would cross worlds.
        Worker.ClearCaptureResults();
        Worker.ClearMeshWork();
        Worker.ClearMipWork();
        textureSlotBackfill.Cancel();
        // A result waiting for a reload holds a pooled batch; give it back before forgetting it.
        foreach (CaptureResult deferred in deferredCaptures)
        {
            if (deferred.RunsByColumn.Length == 0) continue;
            LodMeshArrays.ReturnColumnBatch(deferred.RunsByColumn);
            deferred.RunsByColumn = Array.Empty<ulong[]?>();
        }
        deferredCaptures.Clear();
        // After the final flush, which still needed to know which staged claims had gone live.
        ClearStagedClaims();
        LiveOwnership.Reset(worldEpoch);
        World.Clear();
        CachedSectionsLoaded = 0;
        ColumnsCaptured = 0;
        CaptureDropsUnloaded = 0;
        ForeignMerges = 0;
        ColumnsFilled = 0;
        ColumnsReplaced = 0;
        ColumnsKeptObserved = 0;
        MergesKeptNewerCapture = 0;
        DbPath = null;
    }

    public void Dispose()
    {
        Close();
        Worker.Dispose();
    }
}

/// <summary>
/// Chunk columns waiting for capture, in order, each once. A column queued urgent goes ahead of
/// the rest (0.5.4-dev.42): a change the cached copy must match the moment the game stops drawing
/// it, such as a seen fruit tree changing its look, then waits behind no backlog. Queued both
/// ways, it is captured once, at the earlier place.
/// </summary>
public sealed class LodColumnQueue
{
    // One node per queued column, in one list or the other: promotion moves it, so however often a
    // column is noticed, promoted or taken, the queue holds exactly the columns waiting (Sol,
    // rounds 22 and 23).
    readonly object gate = new();
    readonly Dictionary<long, (LinkedListNode<long> Node, bool Urgent)> queued = new();
    readonly LinkedList<long> pending = new();
    readonly LinkedList<long> urgent = new();

    public int Count
    {
        get { lock (gate) return queued.Count; }
    }

    /// <summary>Entries held: always exactly the columns queued.</summary>
    public int Entries
    {
        get { lock (gate) return pending.Count + urgent.Count; }
    }

    public void Add(long key, bool isUrgent)
    {
        lock (gate)
        {
            if (queued.TryGetValue(key, out var held))
            {
                if (!isUrgent || held.Urgent) return;
                pending.Remove(held.Node);
                urgent.AddLast(held.Node);
                queued[key] = (held.Node, true);
                return;
            }
            queued[key] = ((isUrgent ? urgent : pending).AddLast(key), isUrgent);
        }
    }

    public bool TryTake(out long key)
    {
        lock (gate)
        {
            LinkedList<long> from = urgent.Count > 0 ? urgent : pending;
            if (from.First is not LinkedListNode<long> first)
            {
                key = 0;
                return false;
            }
            from.RemoveFirst();
            key = first.Value;
            queued.Remove(key);
            return true;
        }
    }

    public bool Contains(long key)
    {
        lock (gate) return queued.ContainsKey(key);
    }

    public void Clear()
    {
        lock (gate)
        {
            queued.Clear();
            pending.Clear();
            urgent.Clear();
        }
    }
}

internal readonly record struct LodBlockClassification(
    byte Flags, byte TintSlot, int Color, ushort TextureSlot);

/// <summary>
/// Owning-thread per-world cache of derived block classification tuples used when reclassifying
/// decoded palettes. Invalidated on world open/close, texture-slot mode toggles, and variant
/// look refreshes. Never caches non-positive or unresolved block ids.
/// </summary>
internal sealed class LodBlockClassificationCache
{
    readonly Dictionary<int, LodBlockClassification> entries = new();

    public long Hits { get; private set; }
    public long Misses { get; private set; }
    public long Clears { get; private set; }
    public int Count => entries.Count;

    public bool Contains(int blockId) => blockId > 0 && entries.ContainsKey(blockId);

    public LodBlockClassification GetOrAdd(
        int blockId, System.Func<int, (bool Valid, LodBlockClassification Value)> resolve)
    {
        if (blockId <= 0) return default;
        if (entries.TryGetValue(blockId, out LodBlockClassification cached))
        {
            Hits++;
            return cached;
        }

        Misses++;
        (bool valid, LodBlockClassification value) = resolve(blockId);
        if (valid) entries[blockId] = value;
        return value;
    }

    public void Clear()
    {
        entries.Clear();
        Clears++;
    }
}
