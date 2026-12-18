using System.Collections.Concurrent;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using VintageHorizons.Net;

namespace VintageHorizons.Silhouette;

/// <summary>What silhouette previews are waiting for on a held tick.</summary>
internal enum EnumSilhouetteYield
{
    None,
    GenerationJob,
    EngineChunks,
    ServerLoad,
    CacheBacklog,
}

/// <summary>
/// Server half of horizon silhouettes (PLAN_HORIZON_SILHOUETTES_AND_FRONTIER P1-P3).
///
/// Heights come from three places, in quality order. Captured terrain and engine previews outrank
/// an accepted optional accelerator. Watersheds is preferred when both supported accelerators are
/// installed; Algernon's Terrain Sampler is used when it is the one present. An accelerator fills
/// each tile every 64 blocks on a bounded worker pool, then one engine preview refines low or
/// coastal ground. If the selected accelerator fails, it is disabled for the session and the
/// same positions fall back to previews. A preview writes nothing to the savegame.
///
/// Tiles persist in <see cref="LodSilhouetteStore"/>, so each area is paid for once per world.
/// A world that has never used silhouettes gets its store with the first request. Changed tiles
/// are written at every world save and at shutdown. A stored tile is read back before the
/// builder previews anything in it, and RAM lets go of saved tiles nobody's reach covers once it
/// holds more than <see cref="SoftTileCap"/>.
///
/// It is an automatic producer, so it never takes the world-generation authority. It holds new
/// work while an explicit job holds that authority, or while the engine is generating real
/// chunks for someone (settled decision 39). With no requesting player it registers no tick work.
///
/// Every probe and preview is served by the engine's one world-generation thread. New work pauses
/// while that thread is silent on work it owes and resumes once it answers again
/// (<see cref="LodPreviewAdmission"/>); nothing planned is dropped (<see cref="LodPreviewQueue"/>).
/// Previews stop for the rest of the session if the server logs errors while previews are being
/// generated (<see cref="LodWorldgenErrorBrake"/>); the log and chat say so.
/// </summary>
internal sealed class LodSilhouetteBuilder
{
    public const int DefaultReachBlocks = 8192;
    public const int MinReachBlocks = 1024;

    /// <summary>The distance scale's end; no server ceiling in singleplayer (plan A7).</summary>
    public const int MaxReachBlocks = 32768;

    public const int PreviewsPerSecond = 16;

    /// <summary>
    /// Previews waiting on the generator at once. The engine works one at a time, so a short
    /// queue costs no speed, and a stop leaves at most this many behind.
    /// </summary>
    public const int MaxPeeksInFlight = 4;

    /// <summary>
    /// Tiles queued off-thread at once. Calls themselves are serialized until sampling beside real
    /// generation has been measured; one caller already answered 270,000 cells in about a second.
    /// </summary>
    public const int MaxAcceleratorJobsInFlight = 4;

    public const int MaxProbesInFlight = 32;
    public const int MaxProbeIssuesPerTick = 4;

    /// <summary>
    /// Real chunk generation pending for someone: hold new previews. The engine's counter never
    /// sees peeks, so this measures only real loads. P0 sets the final value (plan 4.5).
    /// </summary>
    public const int YieldGeneratingChunks = 8;

    public const int TilesPerSecondPerPlayer = LodAssist.MaxSilhouetteTilesPerSecondPerPlayer;

    /// <summary>
    /// Tiles held in RAM above which saved tiles no reach covers are let go. An 8,192-block reach
    /// covers about 900 tiles.
    /// </summary>
    public const int SoftTileCap = 2048;

    const double TickWorkBudgetMs = 1.0;
    const long StatusLogIntervalMs = 300_000;
    string? lastLoggedSummary;
    const int MaxSkipsPerProbe = 4096;

    readonly ICoreServerAPI sapi;
    readonly ILogger logger;
    readonly Func<EnumWorldGenAuthority> generationAuthority;
    readonly Func<EnumWorldGenGate> generationGate;
    readonly System.Func<IServerPlayer, AssistSilhouetteManifest, bool> sendManifest;
    readonly System.Func<IServerPlayer, AssistSilhouetteTile, bool> sendTile;
    readonly ILodHeightAccelerator? accelerator;
    readonly int seaLevel;
    readonly int maxReachBlocks;
    readonly int previewsPerSecond;
    readonly SemaphoreSlim acceleratorCallGate = new(1, 1);
    LodSilhouetteStore? store;
    Func<LodSilhouetteStore?>? openStore;

    sealed class Demand
    {
        public required IServerPlayer Player;
        public int ReachBlocks;
        public double CentreX, CentreZ;
        public int CentreI, CentreJ;
        public int SpiralIndex, SpiralTotal;
        public bool Exhausted;
        public int TransportVersion;
        public long SessionId;
        public int ManifestSequence;
        public bool ManifestPending;
        public readonly Dictionary<long, int> Offered = new();
        public readonly HashSet<long> Queued = new();
        public readonly Queue<(long Key, long SessionId)> Requests = new();
        public readonly LodTickAllowance SendAllowance = new();
        public long LastRequestMs = long.MinValue;
        /// <summary>The reach the client asked for, before this server's clamp.</summary>
        public int AskedReachBlocks;
    }

    /// <summary>
    /// Tile keys one request may carry, and keys one player may have waiting (pre-release review
    /// S5, matching the section limits in LodAssistAdmission). The honest client sends at most
    /// <see cref="LodAssist.MaxSilhouetteTilesInFlight"/> at a time and holds no more than that.
    /// Past these a request goes unanswered: refusing each key at once is the flood being prevented.
    /// </summary>
    internal const int MaxTileKeysPerRequest = 4 * LodAssist.MaxSilhouetteTilesInFlight;
    internal const int MaxTileRequestsQueued = 16 * LodAssist.MaxSilhouetteTilesInFlight;

    /// <summary>An unchanged repeat of a player's silhouette request within this long is ignored.</summary>
    internal const long RepeatRequestIgnoreMs = 5000;

    /// <summary>
    /// Whether a request is an unchanged repeat to turn away. The window runs from the last
    /// request that was acted on, never from an ignored one, so a client repeating itself is
    /// heard again within five seconds however often it sends: nothing is ignored for good.
    /// </summary>
    internal static bool IsUnchangedRepeat(bool unchanged, long lastActedOnMs, long now) =>
        unchanged && lastActedOnMs != long.MinValue && now - lastActedOnMs < RepeatRequestIgnoreMs;

    /// <summary>Players warned about this connection, so a flood logs one line.</summary>
    readonly HashSet<string> warnedRequestFlood = new(StringComparer.Ordinal);

    void WarnRequestFlood(IServerPlayer player, string what)
    {
        if (!warnedRequestFlood.Add(player.PlayerUID)) return;
        logger.Warning("Horizon silhouettes: {0} {1}. Requests like this are ignored; only a modified "
            + "client sends them. Further ones from this connection are not logged.", player.PlayerName, what);
    }

    enum EnumProbeStep { Probed, Exhausted, Paused }

    readonly record struct AcceleratorResult(int TileX, int TileZ, int FallbackCx, int FallbackCz,
        int[]? Heights, string? Error);

    readonly Dictionary<string, Demand> demands = new();
    readonly List<string> demandOrder = new();
    int nextDemand;
    readonly Dictionary<long, LodSilhouetteTile> tiles = new();
    readonly HashSet<long> attempted = new();
    readonly HashSet<long> claimedTiles = new();
    readonly LodPreviewQueue previews = new();
    /// <summary>
    /// Existence checks waiting for ordinary admission: accelerator fallbacks and refinements, and
    /// previews that expired once (with <c>Retries</c> 1). Claims are held.
    /// </summary>
    readonly Queue<LodPreviewCandidate> deferredProbes = new();
    /// <summary>
    /// Optional coastline refinements of accelerator tiles, probed only with the budget discovery
    /// leaves; kept through a pause, since an accelerator tile never asks for one again.
    /// </summary>
    readonly Queue<LodPreviewCandidate> coastProbes = new();
    readonly List<LodPreviewCandidate> droppedRetries = new();
    readonly List<LodPreviewCandidate> laterRetries = new();
    /// <summary>
    /// Candidates the engine dropped <see cref="LodPreviewQueue.MaxDrops"/> times, waiting until
    /// their time to be checked again (oldest first), so a player standing still still gets them.
    /// </summary>
    readonly Queue<(long DueMs, LodPreviewCandidate Candidate)> delayedProbes = new();
    readonly List<(int Cx, int Cz)> released = new();
    readonly List<LodPreviewCandidate> retries = new();
    readonly List<LodPreviewCandidate> recheck = new();
    readonly List<long> retiredAttempts = new();
    readonly HashSet<long> acceleratorInFlight = new();
    readonly ConcurrentQueue<AcceleratorResult> acceleratorResults = new();
    readonly LodTickAllowance previewAllowance = new();
    readonly LodTickAllowance tileSendAllowance = new();
    readonly LodPreviewAdmission admission = new();
    ChunkThreadRest.Counts? countsAtAnswer;
    readonly LodWorldgenErrorBrake errorBrake;
    LogEntryDelegate? logWatcher;
    int probesInFlight;
    int nextSendDemand;
    long listenerId;
    bool listening;
    bool firstPeekReported;
    bool acceleratorFailed;
    long nextStatusLogMs;
    long lastLandedMs = -1;
    int lastLandedCx, lastLandedCz;

    // The store's side. A tile is "ready" when RAM holds everything the store holds for it:
    // never stored, or its stored copy merged in. Nothing is previewed in a tile until it is.
    HashSet<long>? storedBeforeSession;
    readonly HashSet<long> savedThisSession = new();
    readonly HashSet<long> storeMerged = new();
    readonly HashSet<long> loadWanted = new();
    readonly HashSet<long> loading = new();
    readonly HashSet<long> dirtyTiles = new();
    readonly List<long> evictable = new();

    public int Probed, Existing, Peeked, Landed, Empty, TilesSent;
    readonly int[] yieldTicks = new int[Enum.GetValues<EnumSilhouetteYield>().Length];
    public int ManifestsSent, TilesRequested, TilesRefused, TilesRetryable;
    public int AcceleratorTilesIssued, AcceleratorTilesLanded, AcceleratorCells, AcceleratorFailures,
        CoastPreviews;
    public int CapturedColumns, RainColumns, StoreReads, TilesSaved, Evicted;
    public long BytesSent;

    /// <param name="store">The world's tile store, when its file already exists.</param>
    /// <param name="openStore">Creates the store on the first request, for a world that has none.</param>
    /// <param name="ownLogMarker">Marks the mod's own log lines, which never count as worldgen errors.</param>
    public LodSilhouetteBuilder(ICoreServerAPI sapi, ILogger logger,
        Func<EnumWorldGenAuthority> generationAuthority, Func<EnumWorldGenGate> generationGate,
        System.Func<IServerPlayer, AssistSilhouetteManifest, bool> sendManifest,
        System.Func<IServerPlayer, AssistSilhouetteTile, bool> sendTile, LodSilhouetteStore? store,
        Func<LodSilhouetteStore?>? openStore, string? ownLogMarker,
        ILodHeightAccelerator? accelerator = null, int? seaLevel = null,
        int maxReachBlocks = MaxReachBlocks, int previewsPerSecond = PreviewsPerSecond)
    {
        this.sapi = sapi;
        this.logger = logger;
        this.generationAuthority = generationAuthority;
        this.generationGate = generationGate;
        this.sendManifest = sendManifest;
        this.sendTile = sendTile;
        this.accelerator = accelerator;
        this.seaLevel = seaLevel ?? sapi.World.SeaLevel;
        this.maxReachBlocks = Math.Clamp(maxReachBlocks, MinReachBlocks, MaxReachBlocks);
        this.previewsPerSecond = Math.Clamp(previewsPerSecond, 1, 64);
        this.store = store;
        this.openStore = store == null ? openStore : null;
        errorBrake = new LodWorldgenErrorBrake(ownLogMarker);
    }

    public int TileCount => tiles.Count;
    public int PlayerCount => demands.Count;

    /// <summary>Main thread.</summary>
    public void Request(IServerPlayer player, AssistSilhouetteRequest request)
    {
        if (!request.Enabled)
        {
            if (Forget(player.PlayerUID))
                logger.Detail("Horizon silhouettes: {0} switched them off; demand dropped.",
                    player.PlayerName);
            return;
        }

        if (store == null && openStore != null)
        {
            // A world that has never used silhouettes gets its store with the first request.
            store = openStore();
            openStore = null;
        }

        int askedReach = request.ReachBlocks <= 0 ? DefaultReachBlocks : request.ReachBlocks;
        int reach = Math.Clamp(askedReach, MinReachBlocks, maxReachBlocks);
        long now = sapi.World.ElapsedMilliseconds;
        if (!demands.TryGetValue(player.PlayerUID, out Demand? demand))
        {
            demand = new Demand { Player = player };
            demands[player.PlayerUID] = demand;
            demandOrder.Add(player.PlayerUID);
        }
        else if (IsUnchangedRepeat(demand.SessionId == request.SessionId
                && demand.TransportVersion == request.TransportVersion
                && demand.AskedReachBlocks == askedReach, demand.LastRequestMs, now))
        {
            // The client sends this once and on change. An identical repeat seconds later asks for
            // nothing new, and answering it re-plans the player's whole reach and writes two log
            // lines - per packet, for a client that sends them in a loop (review S5). Nothing here
            // is needed for a moving player: Tick re-centres every demand on the player's live
            // position and offers the new tiles itself.
            WarnRequestFlood(player, "repeated an unchanged silhouette request");
            return;
        }
        demand.LastRequestMs = now;
        demand.AskedReachBlocks = askedReach;
        demand.Player = player;
        bool newSession = demand.SessionId != request.SessionId
            || demand.TransportVersion != request.TransportVersion;
        demand.TransportVersion = request.TransportVersion;
        demand.SessionId = request.SessionId;
        if (newSession)
        {
            demand.ManifestSequence = 0;
            demand.Offered.Clear();
            demand.Queued.Clear();
        }
        demand.ReachBlocks = reach;
        Recentre(demand, force: true);
        demand.ManifestPending = demand.TransportVersion >= LodAssist.SilhouetteTransportVersion;
        string source = accelerator == null
            ? "engine previews"
            : $"{accelerator.Name} ({LodSilhouetteAcceleratorSampling.CoarseSpacingBlocks}-block grid)";
        logger.Detail("Horizon silhouettes: {0} requested {1:N0}-block reach ({2}).",
            player.PlayerName, reach, source);
        if (reach != askedReach)
            logger.Detail("Horizon silhouettes: {0}'s reach clamped from {1:N0} to {2:N0} blocks.",
                player.PlayerName, askedReach, reach);
        EnsureListening();
    }

    /// <summary>Main thread: retain every accepted key until it receives one explicit answer.</summary>
    public void RequestTiles(IServerPlayer player, AssistSilhouetteTileRequest request)
    {
        long[] keys = request.Keys ?? Array.Empty<long>();
        if (keys.Length > MaxTileKeysPerRequest)
        {
            WarnRequestFlood(player, $"asked for {keys.Length} silhouette tiles in one message; the mod "
                + $"never asks for more than {LodAssist.MaxSilhouetteTilesInFlight}");
            return;
        }
        if (!demands.TryGetValue(player.PlayerUID, out Demand? demand))
        {
            // A late request from a client that has just switched silhouettes off: answered, and
            // bounded by the per-message limit above.
            foreach (long key in keys) SendRefusal(player, key, request.SessionId, retryable: false);
            return;
        }
        int room = Math.Clamp(MaxTileRequestsQueued - demand.Requests.Count, 0, keys.Length);
        for (int i = 0; i < room; i++)
        {
            demand.Requests.Enqueue((keys[i], request.SessionId));
            TilesRequested++;
        }
        if (room < keys.Length)
            WarnRequestFlood(player, $"held {demand.Requests.Count} silhouette tile requests, far past the "
                + $"mod's own limit of {LodAssist.MaxSilhouetteTilesInFlight}; {keys.Length - room} more were ignored");
        if (room > 0) EnsureListening();
    }

    /// <summary>Main thread. True when the player had a demand.</summary>
    public bool Forget(string playerUid)
    {
        warnedRequestFlood.Remove(playerUid);
        if (!demands.Remove(playerUid)) return false;
        demandOrder.Remove(playerUid);
        if (demands.Count == 0) StopListening();
        return true;
    }

    /// <summary>
    /// Main thread. The worldgen heights of a column the server loaded, or previewed for its own
    /// cache (plan 4.4). They are kept whether or not anyone is asking yet, they outrank the
    /// builder's own previews, and the builder never previews in a tile that holds heights.
    /// </summary>
    public void OfferCapturedHeights(int cx, int cz, ReadOnlySpan<ushort> heights, bool rainHeights)
    {
        if (heights.Length < LodSilhouetteTile.HeightMapLength) return;
        CapturedColumns++;
        if (rainHeights) RainColumns++;
        (int tileX, int tileZ) = LodSilhouetteTile.TileOfChunk(cx, cz);
        long key = LodSilhouetteTile.KeyOf(tileX, tileZ);
        if (!tiles.TryGetValue(key, out LodSilhouetteTile? tile))
            tiles[key] = tile = new LodSilhouetteTile(tileX, tileZ);
        if (!tile.SetChunk(cx, cz, heights, EnumSilhouetteOrigin.Captured)) return;
        dirtyTiles.Add(key);
        foreach (Demand demand in demands.Values)
            if (Covers(demand, tile)) demand.Queued.Add(key);
    }

    /// <summary>
    /// Main thread, at every world save and at shutdown: hand a copy of every changed tile to the
    /// store, then let go of saved tiles nobody's reach covers when RAM holds too many.
    /// </summary>
    public void SaveDirty()
    {
        if (store == null) return;
        TakeStoredIndex();
        foreach (long key in dirtyTiles)
        {
            if (!tiles.TryGetValue(key, out LodSilhouetteTile? tile)) continue;
            // RAM holds all the store has for this tile only if its stored copy was merged in,
            // or there never was one. The store merges on write either way; this only decides
            // whether the tile may later be let go of and read back without loss.
            bool complete = storeMerged.Contains(key) || storedBeforeSession != null && !IsStored(key);
            if (!store.Save(tile.Snapshot())) return;
            savedThisSession.Add(key);
            if (complete) storeMerged.Add(key);
            TilesSaved++;
        }
        dirtyTiles.Clear();
        Evict();
    }

    /// <summary>Main thread, at shutdown: saves what changed, then closes the store.</summary>
    public void Dispose()
    {
        if (listening)
        {
            sapi.Event.UnregisterGameTickListener(listenerId);
            listening = false;
        }
        if (logWatcher != null)
        {
            sapi.Logger.EntryAdded -= logWatcher;
            logWatcher = null;
        }
        SaveDirty();
        store?.Dispose();
    }

    void EnsureListening()
    {
        if (listening) return;
        listenerId = sapi.Event.RegisterGameTickListener(
            LodHitchActivity.Measured("silhouette server tick", _ => Tick()), LodTickAllowance.TickMilliseconds);
        listening = true;
        nextStatusLogMs = sapi.World.ElapsedMilliseconds + StatusLogIntervalMs;
        // The error brake reads the server log only while someone asks for silhouettes.
        logWatcher ??= errorBrake.Observe;
        sapi.Logger.EntryAdded += logWatcher;
    }

    void StopListening()
    {
        if (!listening) return;
        sapi.Event.UnregisterGameTickListener(listenerId);
        listening = false;
        if (logWatcher != null) sapi.Logger.EntryAdded -= logWatcher;
        ReleaseWaitingWork();
        loadWanted.Clear();
        LogStatus("idle, no player is asking");
    }

    void Tick()
    {
        long now = sapi.World.ElapsedMilliseconds;
        PumpStore();
        PumpAccelerators();
        // The brake first, so a recovery check is never sent on the tick it trips.
        BrakeOnErrors();
        WatchGenerator(now);
        ExpireStuckPeeks(now);
        foreach (Demand demand in demands.Values) Recentre(demand, force: false);
        IssueWork(now);
        SendOffers();
        ServeTiles(now);
        if (now >= nextStatusLogMs)
        {
            nextStatusLogMs = now + StatusLogIntervalMs;
            LogStatus("working", skipIfUnchanged: true);
        }
    }

    static long TileKeyOfChunk(int cx, int cz)
    {
        (int tileX, int tileZ) = LodSilhouetteTile.TileOfChunk(cx, cz);
        return LodSilhouetteTile.KeyOf(tileX, tileZ);
    }

    bool IsStored(long key) => storedBeforeSession?.Contains(key) == true || savedThisSession.Contains(key);

    /// <summary>RAM holds everything the store holds for this tile, so previewing in it is safe.</summary>
    bool TileReady(long key) =>
        store == null || storedBeforeSession != null && (!IsStored(key) || storeMerged.Contains(key));

    /// <summary>The tile already has heights, captured, stored or previewed.</summary>
    bool TileHasHeights(long key) => tiles.TryGetValue(key, out LodSilhouetteTile? tile) && tile.KnownCells > 0;

    /// <summary>Main thread: the preview count the error brake watches follows the in-flight set.</summary>
    void PeeksChanged() => errorBrake.SetPreviewsOutstanding(previews.InFlightCount);

    void TakeStoredIndex()
    {
        if (store == null || storedBeforeSession != null || !store.TryTakeIndex(out HashSet<long> keys))
            return;
        storedBeforeSession = keys;
        logger.Detail("Horizon silhouettes: the tile store holds {0} tiles from earlier sessions ({1}).",
            keys.Count, System.IO.Path.GetFileName(store.Path));
        foreach (Demand demand in demands.Values) WantStoredTiles(demand);
    }

    void WantLoad(long key)
    {
        if (!IsStored(key) || storeMerged.Contains(key) || loading.Contains(key)) return;
        loadWanted.Add(key);
    }

    /// <summary>Every stored tile within the demand's reach that RAM does not hold in full.</summary>
    void WantStoredTiles(Demand demand)
    {
        if (storedBeforeSession == null) return;
        foreach (long key in storedBeforeSession)
            if (CoversTile(demand, LodWorld.KeySx(key), LodWorld.KeySz(key))) WantLoad(key);
        foreach (long key in savedThisSession)
            if (CoversTile(demand, LodWorld.KeySx(key), LodWorld.KeySz(key))) WantLoad(key);
    }

    /// <summary>Main thread: take what the store answered, then ask for the tiles demands need, nearest first.</summary>
    void PumpStore()
    {
        if (store == null) return;
        TakeStoredIndex();
        while (store.TryTakeLoaded(out LodSilhouetteStoredTile result))
        {
            long key = LodSilhouetteTile.KeyOf(result.TileX, result.TileZ);
            loading.Remove(key);
            storeMerged.Add(key);
            if (result.Tile == null) continue;
            StoreReads++;
            if (tiles.TryGetValue(key, out LodSilhouetteTile? held))
            {
                if (!held.MergeFrom(result.Tile)) continue;
            }
            else
            {
                tiles[key] = held = result.Tile;
            }
            foreach (Demand demand in demands.Values)
                if (Covers(demand, held)) demand.Queued.Add(key);
        }
        while (loadWanted.Count > 0)
        {
            long key = NearestTo(loadWanted);
            if (!store.TryRequestLoad(LodWorld.KeySx(key), LodWorld.KeySz(key))) break;
            loadWanted.Remove(key);
            loading.Add(key);
        }
    }

    /// <summary>After a save, let go of saved tiles nobody's reach covers, if RAM holds too many.</summary>
    void Evict()
    {
        if (tiles.Count <= SoftTileCap) return;
        evictable.Clear();
        foreach (KeyValuePair<long, LodSilhouetteTile> entry in tiles)
        {
            if (dirtyTiles.Contains(entry.Key) || !IsStored(entry.Key)) continue;
            bool wanted = false;
            foreach (Demand demand in demands.Values) wanted |= Covers(demand, entry.Value);
            if (!wanted) evictable.Add(entry.Key);
        }
        foreach (long key in evictable)
        {
            tiles.Remove(key);
            storeMerged.Remove(key);
        }
        Evicted += evictable.Count;
    }

    /// <summary>
    /// Pause new work while the world-generation thread is silent on work it owes, and reopen
    /// once it is heard from again (<see cref="LodPreviewAdmission"/>). Nothing outstanding is
    /// cancelled and nothing planned is dropped. No chat: previews come back by themselves, and
    /// the log line says what the thread was doing.
    /// </summary>
    void WatchGenerator(long now)
    {
        switch (admission.Tick(now))
        {
            case LodAdmissionEvent.Paused:
                LogAdmission(admission.Pauses, "Horizon silhouettes: the world generator has not answered for {0} s "
                    + "(pause {1} this session), so new previews and probes wait {2} s before trying again; "
                    + "nothing is cancelled. {3}",
                    (now - admission.SilentSinceMs) / 1000, admission.Pauses, admission.CooldownMs / 1000,
                    DescribeGeneratorWait(now));
                break;
            case LodAdmissionEvent.CheckDue:
                if (!errorBrake.Tripped) SubmitRecoveryCheck(now);
                break;
            case LodAdmissionEvent.CheckTimedOut:
                LogAdmission(admission.ChecksTimedOut, "Horizon silhouettes: the world generator has not answered a "
                    + "recovery check for {0} s either; the next try waits {1} s. {2}",
                    LodPreviewAdmission.SilenceMs / 1000, admission.CooldownMs / 1000, DescribeGeneratorWait(now));
                break;
            case LodAdmissionEvent.Reopened:
                LogAdmission(admission.Reopens, "Horizon silhouettes: the world generator is answering again; "
                    + "previews resume after a {0} s pause.", (now - admission.PausedAtMs) / 1000);
                RecheckHeldPreviews();
                break;
        }
    }

    /// <summary>The first few admission lines go to the main log, the rest to the debug log.</summary>
    void LogAdmission(int occurrence, string format, params object[] args)
    {
        logger.Detail(format, args);
    }

    /// <summary>What the builder is waiting on, for the pause lines: an observation, not a cause.</summary>
    string DescribeGeneratorWait(long now)
    {
        var waiting = new List<string>();
        foreach (LodPreviewAttempt peek in previews.InFlight.OrderBy(p => p.IssuedMs))
        {
            waiting.Add($"{peek.Cx},{peek.Cz} (blocks {peek.Cx * LodSilhouetteTile.ChunkBlocks},"
                + $"{peek.Cz * LodSilhouetteTile.ChunkBlocks}, waiting {(now - peek.IssuedMs) / 1000} s)");
        }
        string last = lastLandedMs < 0
            ? "none this session"
            : $"chunk {lastLandedCx},{lastLandedCz}, {(now - lastLandedMs) / 1000} s ago";
        string thread = "chunk thread passes not visible (rest not installed)";
        if (ChunkThreadRest.Installed)
        {
            ChunkThreadRest.Counts counts = ChunkThreadRest.Read();
            thread = countsAtAnswer is ChunkThreadRest.Counts before && before.Epoch == counts.Epoch
                ? $"chunk thread since the last answer: {counts.Passes - before.Passes} passes, "
                    + $"{counts.PassesWithWork - before.PassesWithWork} of them generating"
                : $"chunk thread: {counts.Passes} passes this session";
        }
        return $"Previews out, oldest first (chunk x,z): {(waiting.Count == 0 ? "none" : string.Join("; ", waiting))}; "
            + $"{probesInFlight} existence checks out; game chunks generating: "
            + $"{sapi.WorldManager.CurrentGeneratingChunkCount}; {thread}; last preview that came back: {last}.";
    }

    /// <summary>
    /// One existence check at the first asking player's own column. Either answer shows the
    /// world-generation thread is turning over again; the result itself is not used.
    /// </summary>
    void SubmitRecoveryCheck(long now)
    {
        int cx = 0, cz = 0;
        if (demandOrder.Count > 0 && demands.TryGetValue(demandOrder[0], out Demand? demand))
        {
            EntityPos? pos = demand.Player.Entity?.Pos;
            double x = pos?.X ?? demand.CentreX, z = pos?.Z ?? demand.CentreZ;
            cx = (int)Math.Floor(x / LodSilhouetteTile.ChunkBlocks);
            cz = (int)Math.Floor(z / LodSilhouetteTile.ChunkBlocks);
        }
        admission.CheckSubmitted(now);
        sapi.WorldManager.TestMapChunkExists(cx, cz, _ =>
            sapi.Event.EnqueueMainThreadTask(() =>
            {
                long answeredMs = sapi.World.ElapsedMilliseconds;
                admission.CheckAnswered(answeredMs);
                NoteThreadAtAnswer();
            }, "vh-silhouette-recovery-check"));
    }

    /// <summary>
    /// Stop previews for the session once the server has logged a few errors while they were
    /// being generated (<see cref="LodWorldgenErrorBrake"/>). Tiles already built and captured
    /// heights stay; planned positions are released.
    /// </summary>
    void BrakeOnErrors()
    {
        if (!errorBrake.Tick()) return;
        ReleaseWaitingWork();
        logger.Warning(
            "Horizon silhouettes: the server logged {0} errors while silhouette previews were being "
            + "generated, so previews stop for the rest of this session; tiles already built and "
            + "captured heights stay. On the owner's world such errors came just before the world "
            + "generator stalled for minutes. The first: {1}",
            errorBrake.ErrorsDuringPreviews, errorBrake.FirstError ?? "(no text)");
        foreach (Demand demand in demands.Values)
        {
            demand.Player.SendMessage(GlobalConstants.GeneralChatGroup,
                "[Landscapes] The world generator reported errors during horizon silhouette "
                + "previews, so they are stopped for this session. Silhouettes already built stay; "
                + "the server log has the details.", EnumChatType.Notification);
        }
    }

    /// <summary>Main thread: a probe or a preview came back from the world-generation thread.</summary>
    void GeneratorAnswered(long sequence)
    {
        admission.Answered(sequence, sapi.World.ElapsedMilliseconds);
        NoteThreadAtAnswer();
    }

    void NoteThreadAtAnswer()
    {
        if (ChunkThreadRest.Installed) countsAtAnswer = ChunkThreadRest.Read();
    }

    /// <summary>
    /// A planned position will not be previewed after all: let go of its tile and forget that
    /// it was tried, so discovery may offer it again.
    /// </summary>
    void ReleaseCandidate(int cx, int cz)
    {
        claimedTiles.Remove(TileKeyOfChunk(cx, cz));
        attempted.Remove(LodColumnMap.Key(cx, cz));
    }

    /// <summary>
    /// A "missing" answer held through a pause may be stale: the game may have generated the
    /// column meanwhile. Each waiting preview is checked for existence again before it is sent,
    /// once: a candidate checked since a pause is not checked again on the next reopening.
    /// </summary>
    void RecheckHeldPreviews()
    {
        recheck.Clear();
        previews.TakeUnchecked(recheck);
        foreach (LodPreviewCandidate held in recheck) deferredProbes.Enqueue(held);
        recheck.Clear();
    }

    /// <summary>Release every planned position not yet handed to the engine.</summary>
    void ReleaseWaitingWork()
    {
        released.Clear();
        previews.DrainPending(released);
        while (deferredProbes.TryDequeue(out LodPreviewCandidate probe)) released.Add((probe.Cx, probe.Cz));
        while (coastProbes.TryDequeue(out LodPreviewCandidate coast)) released.Add((coast.Cx, coast.Cz));
        while (delayedProbes.TryDequeue(out (long DueMs, LodPreviewCandidate Candidate) later))
            released.Add((later.Candidate.Cx, later.Candidate.Cz));
        foreach ((int cx, int cz) in released) ReleaseCandidate(cx, cz);
        released.Clear();
    }

    void IssueAccelerator(int tileX, int tileZ, int fallbackCx, int fallbackCz)
    {
        ILodHeightAccelerator selected = accelerator!;
        long key = LodSilhouetteTile.KeyOf(tileX, tileZ);
        acceleratorInFlight.Add(key);
        AcceleratorTilesIssued++;
        (int X, int Z)[] positions = LodSilhouetteAcceleratorSampling.Positions(tileX, tileZ);
        Task.Run(() =>
        {
            long allocationStart = LodHitchActivity.StartJob();
            acceleratorCallGate.Wait();
            try
            {
                int[] heights = selected.Sample(positions);
                if (heights.Length != positions.Length)
                    throw new InvalidOperationException(
                        $"it returned {heights.Length} heights for {positions.Length} positions");
                acceleratorResults.Enqueue(new AcceleratorResult(
                    tileX, tileZ, fallbackCx, fallbackCz, heights, null));
            }
            catch (Exception e)
            {
                acceleratorResults.Enqueue(new AcceleratorResult(
                    tileX, tileZ, fallbackCx, fallbackCz, null, e.GetBaseException().Message));
            }
            finally
            {
                acceleratorCallGate.Release();
                LodHitchActivity.EndJob("silhouette accelerator sampling", allocationStart);
            }
        });
    }

    /// <summary>Main thread: publish bounded worker results and turn failures into previews.</summary>
    void PumpAccelerators()
    {
        while (acceleratorResults.TryDequeue(out AcceleratorResult result))
        {
            long key = LodSilhouetteTile.KeyOf(result.TileX, result.TileZ);
            if (!acceleratorInFlight.Remove(key)) continue;
            claimedTiles.Remove(key);

            if (acceleratorFailed || result.Error != null || result.Heights == null)
            {
                if (!acceleratorFailed)
                {
                    acceleratorFailed = true;
                    AcceleratorFailures++;
                    logger.Warning(
                        "Horizon silhouettes: {0} failed ({1}), so it is disabled for this session; "
                        + "engine previews take over.", accelerator?.Name ?? "the height accelerator",
                        result.Error ?? "no heights returned");
                }
                QueuePreview(result.FallbackCx, result.FallbackCz, onlyIfEmpty: true);
                continue;
            }

            if (!tiles.TryGetValue(key, out LodSilhouetteTile? tile))
                tiles[key] = tile = new LodSilhouetteTile(result.TileX, result.TileZ);
            try
            {
                if (LodSilhouetteAcceleratorSampling.Apply(tile, result.Heights))
                {
                    AcceleratorTilesLanded++;
                    AcceleratorCells += result.Heights.Length;
                    dirtyTiles.Add(key);
                    foreach (Demand demand in demands.Values)
                        if (Covers(demand, tile)) demand.Queued.Add(key);
                }
            }
            catch (Exception e)
            {
                acceleratorFailed = true;
                AcceleratorFailures++;
                logger.Warning(
                    "Horizon silhouettes: {0} returned unusable heights ({1}), so it is disabled "
                    + "for this session; engine previews take over.", accelerator?.Name ?? "the height accelerator",
                    e.GetBaseException().Message);
                QueuePreview(result.FallbackCx, result.FallbackCz, onlyIfEmpty: true);
                continue;
            }

            // The accepted accelerator is the broad cheap source. A real Terrain-pass preview
            // remains the better source at a likely coastline or lake and replaces these cells.
            if (LodSilhouetteAcceleratorSampling.TryCoastPreview(result.TileX, result.TileZ,
                    result.Heights, seaLevel, out int cx, out int cz))
            {
                if (QueuePreview(cx, cz, onlyIfEmpty: false)) CoastPreviews++;
            }
        }
    }

    /// <summary>
    /// An accelerator asks for an engine preview: a fallback for a tile it could not fill
    /// (<paramref name="onlyIfEmpty"/>), or a coastline refinement. Either waits, claim kept, for
    /// an ordinary existence check that <see cref="IssueWork"/> sends under the same gates as
    /// discovery, so nothing reaches the engine on a tick that pauses admission or trips the brake.
    /// Both are kept through a pause: an accelerator tile never asks again. Refinements wait in
    /// their own queue, behind fallbacks and discovery.
    /// </summary>
    bool QueuePreview(int cx, int cz, bool onlyIfEmpty)
    {
        if (errorBrake.Tripped) return false;
        long tileKey = TileKeyOfChunk(cx, cz);
        if (onlyIfEmpty && TileHasHeights(tileKey) || !claimedTiles.Add(tileKey)) return false;
        if (onlyIfEmpty) deferredProbes.Enqueue(new LodPreviewCandidate(cx, cz));
        else coastProbes.Enqueue(new LodPreviewCandidate(cx, cz));
        return true;
    }

    void Recentre(Demand demand, bool force)
    {
        EntityPos? pos = demand.Player.Entity?.Pos;
        if (pos == null) return;
        double dx = pos.X - demand.CentreX, dz = pos.Z - demand.CentreZ;
        if (!force && dx * dx + dz * dz < LodSilhouetteField.LatticeBlocks * LodSilhouetteField.LatticeBlocks)
            return;

        demand.CentreX = pos.X;
        demand.CentreZ = pos.Z;
        demand.CentreI = NearestNode(pos.X);
        demand.CentreJ = NearestNode(pos.Z);
        int radius = (demand.ReachBlocks + LodSilhouetteTile.TileBlocks) / LodSilhouetteField.LatticeBlocks + 2;
        demand.SpiralTotal = (2 * radius + 1) * (2 * radius + 1);
        demand.SpiralIndex = 0;
        demand.Exhausted = false;

        // An offer is a statement about the current reach, not a permanent map grant. Forget old
        // directions so returning later re-offers them after the client has pruned its RAM set.
        foreach (long key in demand.Offered.Keys
            .Where(key => !CoversTile(demand, LodWorld.KeySx(key), LodWorld.KeySz(key))).ToArray())
            demand.Offered.Remove(key);
        demand.Queued.RemoveWhere(key =>
            !CoversTile(demand, LodWorld.KeySx(key), LodWorld.KeySz(key)));

        // Anything already built that the player now reaches and does not hold goes out again,
        // and stored tiles they now reach are read back.
        foreach (KeyValuePair<long, LodSilhouetteTile> entry in tiles)
        {
            if (!Covers(demand, entry.Value)) continue;
            if (demand.Offered.TryGetValue(entry.Key, out int revision) && revision == entry.Value.Revision)
                continue;
            demand.Queued.Add(entry.Key);
        }
        WantStoredTiles(demand);
    }

    static int NearestNode(double blockCoordinate) => (int)Math.Round(
        (blockCoordinate - LodSilhouetteField.NodeOriginBlocks) / LodSilhouetteField.LatticeBlocks);

    static bool Covers(Demand demand, LodSilhouetteTile tile) => CoversTile(demand, tile.TileX, tile.TileZ);

    bool AnyDemandCovers(long tileKey)
    {
        foreach (Demand demand in demands.Values)
            if (CoversTile(demand, LodWorld.KeySx(tileKey), LodWorld.KeySz(tileKey))) return true;
        return false;
    }

    /// <summary>The tile's nearest point lies within the reach plus the one-tile margin.</summary>
    static bool CoversTile(Demand demand, int tileX, int tileZ)
    {
        double blockX = tileX * (double)LodSilhouetteTile.TileBlocks;
        double blockZ = tileZ * (double)LodSilhouetteTile.TileBlocks;
        double nearestX = Math.Clamp(demand.CentreX, blockX, blockX + LodSilhouetteTile.TileBlocks);
        double nearestZ = Math.Clamp(demand.CentreZ, blockZ, blockZ + LodSilhouetteTile.TileBlocks);
        double dx = nearestX - demand.CentreX, dz = nearestZ - demand.CentreZ;
        double limit = demand.ReachBlocks + LodSilhouetteTile.TileBlocks;
        return dx * dx + dz * dz <= limit * limit;
    }

    void IssueWork(long now)
    {
        // Until the store has said what it holds, any preview might repeat one already paid for.
        if (store != null && storedBeforeSession == null) return;
        EnumSilhouetteYield hold = YieldReason(generationAuthority(), generationGate(),
            sapi.WorldManager.CurrentGeneratingChunkCount);
        if (hold != EnumSilhouetteYield.None)
        {
            yieldTicks[(int)hold]++;
            return;
        }

        bool previewsAvailable = admission.IsOpen && !errorBrake.Tripped;
        // Only previews spend the rate: they are the worldgen cost. Probes are existence reads,
        // bounded by their own in-flight cap and by the short queue of empty positions. A paused
        // or stopped generator does not stop the independent accelerator path.
        int allowance = previewAllowance.Available(now, previewsPerSecond);
        var budget = new LodWorkBudget(TickWorkBudgetMs);
        int peeks = 0;
        while (previewsAvailable && peeks < allowance && previews.PendingCount > 0
            && previews.InFlightCount < MaxPeeksInFlight && !budget.Expired
            && previews.TryIssueNext(now, admission.Issued(), out LodPreviewAttempt attempt))
        {
            IssuePeek(attempt);
            peeks++;
        }
        previewAllowance.Spend(peeks);

        // Accelerator requests, once-expired previews and previews held through a pause are
        // checked before discovery goes on, under the same probe and backlog limits.
        int probes = 0;
        while (previewsAvailable && probes < MaxProbeIssuesPerTick && probesInFlight < MaxProbesInFlight
            && previews.PendingCount < MaxPeeksInFlight && !budget.Expired
            && deferredProbes.TryDequeue(out LodPreviewCandidate deferred))
        {
            Probe(deferred);
            probes++;
        }

        // Then probe further out, players in turn.
        int idle = 0;
        while (probes < MaxProbeIssuesPerTick && idle < demandOrder.Count && !budget.Expired)
        {
            Demand demand = demands[demandOrder[nextDemand++ % demandOrder.Count]];
            if (ProbeNext(demand, previewsAvailable) == EnumProbeStep.Probed)
            {
                probes++;
                idle = 0;
            }
            else
            {
                idle++;
            }
        }

        // Coastline refinements last, with what is left; one nobody's reach covers is let go.
        while (previewsAvailable && probes < MaxProbeIssuesPerTick && probesInFlight < MaxProbesInFlight
            && previews.PendingCount < MaxPeeksInFlight && !budget.Expired
            && coastProbes.TryDequeue(out LodPreviewCandidate coast))
        {
            if (!AnyDemandCovers(TileKeyOfChunk(coast.Cx, coast.Cz)))
            {
                ReleaseCandidate(coast.Cx, coast.Cz);
                continue;
            }
            Probe(coast);
            probes++;
        }
    }

    /// <summary>
    /// Why previews wait this tick, so a log can say what held them rather than one total. The
    /// game's own chunks come before our gate: both can be true, and they are what a player feels.
    /// </summary>
    internal static EnumSilhouetteYield YieldReason(EnumWorldGenAuthority authority,
        EnumWorldGenGate gate, int generatingChunks)
    {
        if (authority != EnumWorldGenAuthority.None) return EnumSilhouetteYield.GenerationJob;
        if (generatingChunks >= YieldGeneratingChunks || gate == EnumWorldGenGate.EngineQueue)
            return EnumSilhouetteYield.EngineChunks;
        return gate switch
        {
            EnumWorldGenGate.None => EnumSilhouetteYield.None,
            EnumWorldGenGate.ServerOverload => EnumSilhouetteYield.ServerLoad,
            _ => EnumSilhouetteYield.CacheBacklog,
        };
    }

    EnumProbeStep ProbeNext(Demand demand, bool previewsAvailable)
    {
        double limit = demand.ReachBlocks + LodSilhouetteTile.TileBlocks;
        int skipped = 0;
        while (demand.SpiralIndex < demand.SpiralTotal)
        {
            if (++skipped > MaxSkipsPerProbe) return EnumProbeStep.Paused;
            (int di, int dj) = LodColumnMap.SpiralAt(demand.SpiralIndex++);
            int i = demand.CentreI + di, j = demand.CentreJ + dj;
            double nx = LodSilhouetteField.NodeBlockX(i) - demand.CentreX;
            double nz = LodSilhouetteField.NodeBlockX(j) - demand.CentreZ;
            if (nx * nx + nz * nz > limit * limit) continue;
            int cx = LodSilhouetteField.LatticeChunkOfNode(i);
            int cz = LodSilhouetteField.LatticeChunkOfNode(j);
            long tileKey = TileKeyOfChunk(cx, cz);
            if (!TileReady(tileKey))
            {
                // Its stored copy may hold these heights already: read it before previewing.
                WantLoad(tileKey);
                demand.SpiralIndex--;
                return EnumProbeStep.Paused;
            }
            LodSilhouetteTile? tile = tiles.GetValueOrDefault(tileKey);
            bool useAccelerator = accelerator != null && !acceleratorFailed
                && LodSilhouetteAcceleratorSampling.NeedsSamples(tile);
            // Without an accelerator this preserves P2's one-preview-per-region rule. With one,
            // an older sparse stored tile is completed at the accepted 64-block spacing.
            if (!useAccelerator && TileHasHeights(tileKey)) continue;
            // The engine's caps bind only engine probes, so a full preview queue during a pause
            // never holds up the independent accelerator.
            if (useAccelerator && acceleratorInFlight.Count >= MaxAcceleratorJobsInFlight
                || !useAccelerator && (!previewsAvailable || probesInFlight >= MaxProbesInFlight
                    || previews.PendingCount >= MaxPeeksInFlight))
            {
                demand.SpiralIndex--;
                return EnumProbeStep.Paused;
            }
            if (!attempted.Add(LodColumnMap.Key(cx, cz))) continue;
            if (!claimedTiles.Add(tileKey)) continue;
            if (useAccelerator) IssueAccelerator(LodWorld.KeySx(tileKey), LodWorld.KeySz(tileKey), cx, cz);
            else Probe(cx, cz);
            return EnumProbeStep.Probed;
        }

        if (!demand.Exhausted)
        {
            demand.Exhausted = true;
        }
        return EnumProbeStep.Exhausted;
    }

    void Probe(int cx, int cz) => Probe(new LodPreviewCandidate(cx, cz));

    void Probe(LodPreviewCandidate candidate)
    {
        int cx = candidate.Cx, cz = candidate.Cz;
        probesInFlight++;
        Probed++;
        long sequence = admission.Issued();
        long tileKey = TileKeyOfChunk(cx, cz);
        sapi.WorldManager.TestMapChunkExists(cx, cz, exists =>
        {
            // The callback need not be on the main thread; every field here is main-thread state.
            sapi.Event.EnqueueMainThreadTask(() =>
            {
                probesInFlight--;
                GeneratorAnswered(sequence);
                if (exists)
                {
                    // Existing terrain is never previewed: its heights arrive when the server
                    // loads it, and the client draws its cached terrain there anyway. Another
                    // lattice chunk of the tile may still be previewed.
                    Existing++;
                    claimedTiles.Remove(tileKey);
                }
                else if (listening && !errorBrake.Tripped && AnyDemandCovers(tileKey))
                {
                    // Kept through a pause: it is checked again and previewed once admission reopens.
                    previews.Enqueue(candidate);
                }
                else
                {
                    // Nobody asking covers it any more, or previews are stopped: let it go.
                    ReleaseCandidate(cx, cz);
                }
            }, "vh-silhouette-probe");
        });
    }

    void IssuePeek(LodPreviewAttempt attempt)
    {
        PeeksChanged();
        Peeked++;
        int cx = attempt.Cx, cz = attempt.Cz;
        long number = attempt.Attempt;
        sapi.WorldManager.PeekChunkColumn(cx, cz, new ChunkPeekOptions
        {
            UntilPass = EnumWorldGenPass.Terrain,
            OnGenerated = columns => OnPeeked(cx, cz, number, columns),
        });
    }

    void OnPeeked(int cx, int cz, long attempt, Dictionary<Vec2i, IServerChunk[]>? columns)
    {
        // Copy on whatever thread this is, then publish on the main thread.
        ushort[]? heights = null;
        int zeros = 0;
        bool forestMap = false;
        if (columns != null
            && columns.TryGetValue(new Vec2i(cx, cz), out IServerChunk[]? column)
            && column is { Length: > 0 })
        {
            IMapChunk? map = column[0].MapChunk;
            ushort[]? source = map?.WorldGenTerrainHeightMap;
            if (source != null && source.Length >= LodSilhouetteTile.HeightMapLength)
            {
                heights = new ushort[LodSilhouetteTile.HeightMapLength];
                Array.Copy(source, heights, heights.Length);
                foreach (ushort h in heights)
                    if (h == 0) zeros++;
            }
            forestMap = map?.MapRegion?.ForestMap != null;
        }
        sapi.Event.EnqueueMainThreadTask(() => Land(cx, cz, attempt, heights, zeros, forestMap),
            "vh-silhouette-peeked");
    }

    void Land(int cx, int cz, long attempt, ushort[]? heights, int zeros, bool forestMap)
    {
        // Even a preview already given up on shows the generator is still answering.
        GeneratorAnswered(attempt);
        // Even an empty or stale answer proves every older preview of ours has left the engine.
        RetireDroppedBefore(attempt);
        (int tileX, int tileZ) = LodSilhouetteTile.TileOfChunk(cx, cz);
        long key = LodSilhouetteTile.KeyOf(tileX, tileZ);
        if (previews.TryLand(cx, cz, attempt))
        {
            PeeksChanged();
            // The tile's one preview is over. With heights it needs no other; without, another may try.
            claimedTiles.Remove(key);
        }
        else if (heights == null)
        {
            // An expired or replaced attempt: its retry owns the tile's claim.
            return;
        }
        // A late answer from an expired attempt still carries good heights; keep them.
        lastLandedMs = sapi.World.ElapsedMilliseconds;
        lastLandedCx = cx;
        lastLandedCz = cz;
        if (heights == null)
        {
            if (++Empty == 1)
            {
                logger.Warning(
                    "Horizon silhouettes: the preview of chunk {0},{1} carried no worldgen terrain "
                    + "height map, so it gave no heights. If every preview reports this, silhouettes "
                    + "stay empty and the worldgen pass is the thing to investigate.", cx, cz);
            }
            return;
        }

        if (!firstPeekReported)
        {
            // P0.1: the heights are source-traced as populated with the owner's worldgen mods;
            // this line is the runtime confirmation, and ForestMap is the later canopy's input.
            firstPeekReported = true;
            logger.Detail(
                "Horizon silhouettes: first preview landed (chunk {0},{1}): {2}/1024 zero heights, forest {3}.",
                cx, cz, zeros, forestMap ? "present" : "absent");
        }

        if (!tiles.TryGetValue(key, out LodSilhouetteTile? tile))
            tiles[key] = tile = new LodSilhouetteTile(tileX, tileZ);
        if (!tile.SetChunk(cx, cz, heights, EnumSilhouetteOrigin.Preview)) return;
        Landed++;
        dirtyTiles.Add(key);
        foreach (Demand demand in demands.Values)
            if (Covers(demand, tile)) demand.Queued.Add(key);
    }

    /// <summary>
    /// Older previews still in flight when a younger one comes back were dropped by the engine
    /// (G273: one dequeued in the first chunk-thread tick after a pause gets no callback). Each is
    /// checked for existence again and previewed once more at once, instead of holding its slot
    /// until expiry; <see cref="LodPreviewQueue.MaxDrops"/> bounds the repeats.
    /// </summary>
    void RetireDroppedBefore(long landedAttempt)
    {
        droppedRetries.Clear();
        laterRetries.Clear();
        released.Clear();
        retiredAttempts.Clear();
        int dropped = previews.TakeDropped(landedAttempt, droppedRetries, laterRetries, released, retiredAttempts);
        if (dropped == 0) return;
        foreach (long attempt in retiredAttempts) admission.Retired(attempt);
        PeeksChanged();
        foreach ((int cx, int cz) in released) ReleaseCandidate(cx, cz);
        foreach (LodPreviewCandidate retry in droppedRetries) deferredProbes.Enqueue(retry);
        long dueMs = sapi.World.ElapsedMilliseconds + LodPreviewQueue.ExpiryMs;
        foreach (LodPreviewCandidate later in laterRetries) delayedProbes.Enqueue((dueMs, later));
        if (!listening || errorBrake.Tripped) ReleaseWaitingWork();
        LogAdmission(previews.Dropped, "Horizon silhouettes: {0} previews were dropped by the engine (a younger "
            + "one came back first); {1} will be asked for again at once, {2} in {3} min, and {4} were let go "
            + "({5} dropped this session).", dropped, droppedRetries.Count, laterRetries.Count,
            LodPreviewQueue.ExpiryMs / 60_000, released.Count, previews.Dropped);
        droppedRetries.Clear();
        laterRetries.Clear();
        released.Clear();
    }

    /// <summary>
    /// A preview unanswered for five minutes is checked for existence again and, if the column is
    /// still missing, previewed once more, all through ordinary admission (the engine drops a
    /// preview that waits across a pause, G273); a second expiry lets the position go, so
    /// discovery may offer it again.
    /// </summary>
    void ExpireStuckPeeks(long now)
    {
        // Candidates dropped too often come back for one more check once their wait is over,
        // while someone's reach still covers them.
        while (delayedProbes.TryPeek(out (long DueMs, LodPreviewCandidate Candidate) later) && later.DueMs <= now)
        {
            delayedProbes.Dequeue();
            if (AnyDemandCovers(TileKeyOfChunk(later.Candidate.Cx, later.Candidate.Cz)))
                deferredProbes.Enqueue(later.Candidate);
            else
                ReleaseCandidate(later.Candidate.Cx, later.Candidate.Cz);
        }
        if (previews.InFlightCount == 0) return;
        released.Clear();
        retries.Clear();
        retiredAttempts.Clear();
        int expired = previews.Expire(now, retries, released, retiredAttempts);
        if (expired == 0) return;
        foreach (long attempt in retiredAttempts) admission.Retired(attempt);
        PeeksChanged();
        foreach ((int cx, int cz) in released) ReleaseCandidate(cx, cz);
        // Checked again first: the player may have explored the column meanwhile.
        foreach (LodPreviewCandidate retry in retries) deferredProbes.Enqueue(retry);
        if (!listening || errorBrake.Tripped) ReleaseWaitingWork();
        logger.Detail("Horizon silhouettes: {0} previews timed out ({1}m); {2} retried, {3} dropped ({4} total retried, {5} dropped).",
            expired, LodPreviewQueue.ExpiryMs / 60_000, expired - released.Count, released.Count,
            previews.Retried, previews.GivenUp);
        released.Clear();
    }

    /// <summary>
    /// Offer current revisions without encoding their payloads. One protocol-sized manifest per
    /// player per tick bounds the owner-thread work; later tile changes are ordinary delta chunks.
    /// The direct-push branch exists only for clients from before the final transport landed.
    /// </summary>
    void SendOffers()
    {
        foreach (Demand demand in demands.Values)
        {
            if (demand.TransportVersion < LodAssist.SilhouetteTransportVersion) continue;
            if (demand.Queued.Count == 0 && !demand.ManifestPending) continue;

            long[] ordered = demand.Queued
                .OrderBy(key => DistanceSq(demand, key))
                .Take(LodAssist.ManifestKeysPerMessage)
                .ToArray();
            var keys = new List<long>(ordered.Length);
            var revisions = new List<int>(ordered.Length);
            foreach (long key in ordered)
            {
                if (!tiles.TryGetValue(key, out LodSilhouetteTile? tile)) continue;
                if (demand.Offered.TryGetValue(key, out int revision) && revision == tile.Revision) continue;
                keys.Add(key);
                revisions.Add(tile.Revision);
            }
            bool last = ordered.Length == demand.Queued.Count;
            var message = new AssistSilhouetteManifest
            {
                Sequence = demand.ManifestSequence,
                Last = last,
                Keys = keys.ToArray(),
                Revisions = revisions.ToArray(),
                SessionId = demand.SessionId,
            };
            if (!sendManifest(demand.Player, message)) continue;
            foreach (long key in ordered) demand.Queued.Remove(key);
            for (int i = 0; i < keys.Count; i++) demand.Offered[keys[i]] = revisions[i];
            demand.ManifestSequence++;
            demand.ManifestPending = !last;
            ManifestsSent++;
        }
    }

    /// <summary>
    /// Serve at most one reply per player per tick, rotating who starts. The independent global
    /// allowance caps aggregate work while the per-player allowances prevent one client taking it.
    /// Legacy pushes use the same caps.
    /// </summary>
    void ServeTiles(long now)
    {
        if (demandOrder.Count == 0) return;
        int global = tileSendAllowance.Available(now, LodAssist.MaxSilhouetteTilesPerSecondTotal);
        int sent = 0;
        int visited = 0;
        int start = nextSendDemand % demandOrder.Count;
        while (sent < global && visited < demandOrder.Count)
        {
            int index = (start + visited++) % demandOrder.Count;
            if (!demands.TryGetValue(demandOrder[index], out Demand? demand)) continue;
            int allowance = demand.SendAllowance.Available(now, TilesPerSecondPerPlayer);
            if (allowance <= 0) continue;

            bool used = demand.TransportVersion < LodAssist.SilhouetteTransportVersion
                ? SendLegacyTile(demand)
                : SendRequestedTile(demand);
            if (!used) continue;
            demand.SendAllowance.Spend(1);
            sent++;
        }
        tileSendAllowance.Spend(sent);
        nextSendDemand = (start + 1) % Math.Max(1, demandOrder.Count);
    }

    bool SendLegacyTile(Demand demand)
    {
        while (demand.Queued.Count > 0)
        {
            long key = NearestQueued(demand);
            if (!tiles.TryGetValue(key, out LodSilhouetteTile? tile))
            {
                demand.Queued.Remove(key);
                continue;
            }
            if (demand.Offered.TryGetValue(key, out int revision) && revision == tile.Revision)
            {
                demand.Queued.Remove(key);
                continue;
            }
            byte[] payload = tile.Encode();
            if (!sendTile(demand.Player, TileMessage(tile, payload, sessionId: 0))) return false;
            demand.Queued.Remove(key);
            demand.Offered[key] = tile.Revision;
            TilesSent++;
            BytesSent += payload.Length;
            return true;
        }
        return false;
    }

    bool SendRequestedTile(Demand demand)
    {
        if (demand.Requests.Count == 0) return false;
        (long key, long sessionId) = demand.Requests.Peek();
        if (sessionId != demand.SessionId || LodWorld.KeyLevel(key) != LodSilhouetteTile.Level
            || !demand.Offered.ContainsKey(key)
            || !CoversTile(demand, LodWorld.KeySx(key), LodWorld.KeySz(key)))
        {
            if (!SendRefusal(demand.Player, key, sessionId, retryable: false)) return false;
            demand.Requests.Dequeue();
            return true;
        }
        if (!tiles.TryGetValue(key, out LodSilhouetteTile? tile))
        {
            if (IsStored(key)) WantLoad(key);
            if (!SendRefusal(demand.Player, key, sessionId, retryable: IsStored(key))) return false;
            demand.Requests.Dequeue();
            return true;
        }

        byte[] payload = tile.Encode();
        if (!sendTile(demand.Player, TileMessage(tile, payload, sessionId))) return false;
        demand.Requests.Dequeue();
        TilesSent++;
        BytesSent += payload.Length;
        return true;
    }

    static AssistSilhouetteTile TileMessage(LodSilhouetteTile tile, byte[] payload, long sessionId) => new()
    {
        TileX = tile.TileX,
        TileZ = tile.TileZ,
        Revision = tile.Revision,
        Payload = payload,
        SessionId = sessionId,
        Key = tile.Key,
    };

    bool SendRefusal(IServerPlayer player, long key, long sessionId, bool retryable)
    {
        int tileX = LodWorld.KeyLevel(key) == LodSilhouetteTile.Level ? LodWorld.KeySx(key) : 0;
        int tileZ = LodWorld.KeyLevel(key) == LodSilhouetteTile.Level ? LodWorld.KeySz(key) : 0;
        if (!sendTile(player, new AssistSilhouetteTile
        {
            TileX = tileX,
            TileZ = tileZ,
            Payload = Array.Empty<byte>(),
            Retryable = retryable,
            SessionId = sessionId,
            Key = key,
        })) return false;
        if (retryable) TilesRetryable++;
        else TilesRefused++;
        return true;
    }

    long NearestQueued(Demand demand)
    {
        long best = 0;
        double bestDistance = double.MaxValue;
        foreach (long key in demand.Queued)
        {
            double x = (LodWorld.KeySx(key) + 0.5) * LodSilhouetteTile.TileBlocks - demand.CentreX;
            double z = (LodWorld.KeySz(key) + 0.5) * LodSilhouetteTile.TileBlocks - demand.CentreZ;
            double distance = x * x + z * z;
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = key;
        }
        return best;
    }

    static double DistanceSq(Demand demand, long key)
    {
        double x = (LodWorld.KeySx(key) + 0.5) * LodSilhouetteTile.TileBlocks - demand.CentreX;
        double z = (LodWorld.KeySz(key) + 0.5) * LodSilhouetteTile.TileBlocks - demand.CentreZ;
        return x * x + z * z;
    }

    /// <summary>The key nearest to any requesting player.</summary>
    long NearestTo(HashSet<long> keys)
    {
        long best = 0;
        double bestDistance = double.MaxValue;
        foreach (long key in keys)
        {
            foreach (Demand demand in demands.Values)
            {
                double x = (LodWorld.KeySx(key) + 0.5) * LodSilhouetteTile.TileBlocks - demand.CentreX;
                double z = (LodWorld.KeySz(key) + 0.5) * LodSilhouetteTile.TileBlocks - demand.CentreZ;
                double distance = x * x + z * z;
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                best = key;
            }
        }
        return best;
    }

    /// <summary>
    /// Main thread: every cell where the builder holds a real height (captured or previewed) in the
    /// square of (2r+1) chunks a side centred on a chunk. For the accelerator comparison (plan P0.3).
    /// </summary>
    public List<LodRealHeight> RealHeightCells(int centreCx, int centreCz, int radiusChunks)
    {
        var cells = new List<LodRealHeight>();
        for (int cz = centreCz - radiusChunks; cz <= centreCz + radiusChunks; cz++)
        {
            for (int cx = centreCx - radiusChunks; cx <= centreCx + radiusChunks; cx++)
            {
                (int tileX, int tileZ) = LodSilhouetteTile.TileOfChunk(cx, cz);
                if (!tiles.TryGetValue(LodSilhouetteTile.KeyOf(tileX, tileZ), out LodSilhouetteTile? tile)) continue;
                int cellX0 = (cx - tileX * LodSilhouetteTile.ChunksPerEdge) * LodSilhouetteTile.CellsPerChunk;
                int cellZ0 = (cz - tileZ * LodSilhouetteTile.ChunksPerEdge) * LodSilhouetteTile.CellsPerChunk;
                for (int cellZ = cellZ0; cellZ < cellZ0 + LodSilhouetteTile.CellsPerChunk; cellZ++)
                {
                    for (int cellX = cellX0; cellX < cellX0 + LodSilhouetteTile.CellsPerChunk; cellX++)
                    {
                        EnumSilhouetteOrigin origin = tile.OriginAt(cellX, cellZ);
                        if (origin != EnumSilhouetteOrigin.Captured && origin != EnumSilhouetteOrigin.Preview) continue;
                        if (!tile.TryGetHeight(cellX, cellZ, out ushort height)) continue;
                        cells.Add(new LodRealHeight(tile.BlockX + cellX * LodSilhouetteTile.CellBlocks,
                            tile.BlockZ + cellZ * LodSilhouetteTile.CellBlocks, height, origin));
                    }
                }
            }
        }
        return cells;
    }

    /// <summary>Main thread: the chunks of that square for which the builder holds real heights now.</summary>
    public HashSet<long> HeldChunks(int centreCx, int centreCz, int radiusChunks)
    {
        var held = new HashSet<long>();
        foreach (LodRealHeight cell in RealHeightCells(centreCx, centreCz, radiusChunks))
            held.Add(LodAcceleratorPresampleRun.ChunkKey(cell.X >> 5, cell.Z >> 5));
        return held;
    }

    public string Describe()
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder(256);
        sb.Append(string.Format(culture, "{0} player(s), {1} tiles, {2} cols",
            demands.Count, tiles.Count, CapturedColumns));
        if (RainColumns > 0) sb.Append(string.Format(culture, " ({0} rain-matched)", RainColumns));
        if (Probed > 0) sb.Append(string.Format(culture, "; {0} probes ({1} existing)", Probed, Existing));
        if (Peeked > 0 || Landed > 0 || previews.InFlightCount > 0 || previews.GivenUp > 0)
        {
            sb.Append(string.Format(culture, "; previews {0}/{1}", Landed, Peeked));
            if (previews.InFlightCount > 0) sb.Append(string.Format(culture, " ({0} in flight)", previews.InFlightCount));
            if (Empty > 0) sb.Append(string.Format(culture, ", {0} empty", Empty));
            if (previews.Retried > 0) sb.Append(string.Format(culture, ", {0} retried", previews.Retried));
            if (previews.GivenUp > 0) sb.Append(string.Format(culture, ", {0} dropped", previews.GivenUp));
        }
        long heldGen = yieldTicks[(int)EnumSilhouetteYield.GenerationJob];
        long heldEng = yieldTicks[(int)EnumSilhouetteYield.EngineChunks];
        long heldSrv = yieldTicks[(int)EnumSilhouetteYield.ServerLoad];
        long heldCache = yieldTicks[(int)EnumSilhouetteYield.CacheBacklog];
        if (heldGen + heldEng + heldSrv + heldCache > 0)
        {
            sb.Append(string.Format(culture, "; held ticks gen={0}/eng={1}/srv={2}/cache={3}",
                heldGen, heldEng, heldSrv, heldCache));
        }
        sb.Append(string.Format(culture, "; sent {0} tiles ({1:0.0} KB), {2} manifests",
            TilesSent, BytesSent / 1024.0, ManifestsSent));
        if (TilesRefused > 0 || TilesRetryable > 0)
            sb.Append(string.Format(culture, ", {0} refused, {1} retryable", TilesRefused, TilesRetryable));
        if (accelerator != null)
        {
            sb.Append(string.Format(culture, "; accel {0} ({1})",
                accelerator.Name, acceleratorFailed ? "FAILED" : "ok"));
            if (AcceleratorTilesIssued > 0 || AcceleratorTilesLanded > 0 || acceleratorInFlight.Count > 0)
            {
                sb.Append(string.Format(culture, " {0}/{1} tiles ({2:N0} cells",
                    AcceleratorTilesLanded, AcceleratorTilesIssued, AcceleratorCells));
                if (acceleratorInFlight.Count > 0) sb.Append(string.Format(culture, ", {0} in flight", acceleratorInFlight.Count));
                if (CoastPreviews > 0) sb.Append(string.Format(culture, ", {0} coast", CoastPreviews));
                sb.Append(')');
            }
        }
        if (store == null)
        {
            sb.Append(openStore != null ? "; store pending" : "; store off");
        }
        else
        {
            sb.Append(string.Format(culture, "; store {0}: {1} stored, {2} read, {3} saved, {4:0.0} MiB",
                store.OpenFailed ? "FAILED" : "open",
                Math.Max(store.StoredTiles, storedBeforeSession?.Count ?? 0),
                StoreReads, TilesSaved, store.FileBytes / (1024.0 * 1024.0)));
            if (dirtyTiles.Count > 0 || store.PendingSaves > 0)
                sb.Append(string.Format(culture, " ({0} dirty, {1} writing)", dirtyTiles.Count, store.PendingSaves));
            if (Evicted > 0) sb.Append(string.Format(culture, ", {0} evicted", Evicted));
            if (store.SaveErrors + store.ReadErrors + store.Undecodable > 0)
                sb.Append(string.Format(culture, ", errors save={0}/read={1}/bad={2}",
                    store.SaveErrors, store.ReadErrors, store.Undecodable));
        }
        if (errorBrake.Tripped)
        {
            sb.Append(string.Format(culture, "; previews STOPPED ({0} server errors)",
                errorBrake.ErrorsDuringPreviews));
        }
        else if (errorBrake.ErrorsDuringPreviews > 0)
        {
            sb.Append(string.Format(culture, "; {0} server errors during previews",
                errorBrake.ErrorsDuringPreviews));
        }
        if (admission.Pauses > 0)
        {
            sb.Append(string.Format(culture,
                "; previews {0}: {1} pauses, {2} checks ({3} timed out), {4} pending",
                admission.IsOpen ? "open" : "PAUSED", admission.Pauses, admission.ChecksSent,
                admission.ChecksTimedOut,
                previews.PendingCount + deferredProbes.Count + coastProbes.Count + delayedProbes.Count));
        }
        return sb.ToString();
    }

    void LogStatus(string phase, bool skipIfUnchanged = false)
    {
        string summary = Describe();
        if (skipIfUnchanged && string.Equals(summary, lastLoggedSummary, StringComparison.Ordinal))
            return;
        lastLoggedSummary = summary;
        logger.Detail("Horizon silhouettes ({0}): {1}.", phase, summary);
    }
}
