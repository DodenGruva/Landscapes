using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace VintageHorizons.Net;

/// <summary>
/// Builds the server's own LOD cache (DESIGN.md §10, stage 2). Runs the same
/// <see cref="LodPipeline"/> the client does, driven by chunk columns the server loads or
/// generates rather than by ones a player receives, so the cache accumulates terrain from
/// everybody's travels instead of one player's.
///
/// Dedicated servers only. In singleplayer the client side of this same process already
/// captures every chunk that loads, so a second pipeline would duplicate the cache file,
/// the work and the memory for nothing - see StartServerSide.
///
/// Deliberately not merged into <see cref="LodAssistServerSystem"/>: the handshake has to
/// keep answering, and answer honestly, even when capture is off or skipped.
/// </summary>
public class LodServerCaptureSystem : ModSystem
{
    const string ConfigFile = "dodenslandscapes-server.json";
    const long ActiveWorkStatusLogIntervalMs = 60_000;

    ICoreServerAPI sapi = null!;
    LodPipeline? pipeline;
    LodPlayerPregen? pregen;
    LodSavegameSweep? sweep;
    LodSavegameIndex? savegameIndex;
    LodDirectImport? directImport;
    LodPlayerPregen? generate;
    LodPlayerPregen? refresh;
    LodWorldGenJob? worldGen;
    readonly LodWorldGenAuthority worldGenAuthority = new();
    readonly Dictionary<string, PendingWorldGen> pendingWorldGens = new();
    long tickListenerId;
    long statsListenerId;
    bool statsRegistered;
    bool allocationTelemetryEnabled;
    LodPhaseCost pipelineTickCost;
    long nextActiveWorkStatusLogMs;
    ChunkThreadRest.Counts chunkRestAtLastStats;
    long chunkRestStatsAt;

    /// <summary>What the sweep's background arms had done when the last status line printed.</summary>
    long lastBackgroundSweepSignature;
    long lastPipelineTickMs;
    long overloadedUntilMs;

    /// <summary>
    /// Where the first online player last stood on an unpaused tick: the paused import's progress
    /// is measured from here, so the pause pump reads no entity while the game is suspended.
    /// </summary>
    double lastPlayerX, lastPlayerZ;
    bool hasLastPlayerPos;
    long nextPlayerPosMs;

    /// <summary>How often the pause pump hands the client a progress snapshot.</summary>
    const long ImportStatusIntervalMs = 2_000;
    long nextPausedStatusMs;
    bool inPausedTick;
    bool seededLiveOwnership;
    readonly Queue<(int Cx, int Cz)> deferredWorldGenCaptures = new();
    bool columnLoadedSubscribed;

    sealed record PendingWorldGen(
        string CallerKey, string StartedBy, long ExpiresAtMs,
        int CentreCx, int CentreCz, int RadiusChunks, EnumWorldGenShape Shape,
        string Preset, LodWorldGenPlan Plan);

    /// <summary>
    /// Whether chunk loads drive capture on this server. Dedicated: yes, every load.
    /// Singleplayer: only when a sweep needs it - the client side already captures
    /// every column this process shows the player, and capturing them again here
    /// doubles the work and the memory for no gain. Generation never needs this flag:
    /// it feeds the pipeline directly, so the guard has nothing to predict.
    /// </summary>
    bool captureDrivenByLoads;

    /// <summary>Set at RunGame. /dlgen cannot open a cache before the world has a name.</summary>
    bool worldReady;

    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Server;

    /// <summary>Set once the cache is open; the assist handshake reports it.</summary>
    public bool Capturing => pipeline?.Active == true;

    /// <summary>
    /// Keys the server can offer. HasDataSet, not Sections: a section evicted from RAM is
    /// still on disk and still servable, and the count a client is told has to match what
    /// the manifest will actually contain.
    /// </summary>
    public int SectionCount => pipeline?.World.HasDataSet.Count ?? 0;

    public int ColumnsCaptured => pipeline?.ColumnsCaptured ?? 0;

    /// <summary>Persistence and capture health for /dlserver and the active-work minute log.</summary>
    public string CacheWorkStatusLine => FormatCacheWorkStatus(
        pipeline?.DirtySections ?? 0,
        pipeline?.OldestDirtyAgeMs ?? 0,
        pipeline?.StorageBacklog ?? 0,
        pipeline?.SavesPerSecond ?? 0,
        pipeline?.SectionsSaved ?? 0,
        pipeline?.CaptureBacklogTotal ?? 0,
        pipeline?.CaptureDropsUnloaded ?? 0,
        pipeline?.CaptureErrors ?? 0);

    /// <summary>
    /// The age is how long the longest-waiting section has gone without a write landing, which
    /// generation stops for at <see cref="LodServerConfig.WorldGenOldestDirtySeconds"/>. Until
    /// 0.5.2 it never reset while a section kept changing: the owner's 2026-09-20 session
    /// reported 307.6s beside 52 dirty and 7.38 saves/s, figures that cannot describe one queue
    /// (G238). The storage queue depth is printed next to it so the two can be told apart.
    /// </summary>
    internal static string FormatCacheWorkStatus(
        int dirtySections, long oldestDirtyAgeMs, long storageBacklog, double savesPerSecond,
        long sectionsSaved, int captureBacklog, long captureDropsUnloaded,
        int captureErrors) => string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "[Landscapes] Cache work: {0} dirty (oldest unsaved {1:0.0}s), storage queue {2}, "
            + "{3:0.00} saves/s ({4} saved); capture backlog {5}, "
            + "unloaded-before-capture drops {6}, capture errors {7}.",
            dirtySections, oldestDirtyAgeMs / 1000.0, storageBacklog, savesPerSecond,
            sectionsSaved, captureBacklog, captureDropsUnloaded, captureErrors);

    /// <summary>Progress line for /dlserver, or null when no pre-generation is running.</summary>
    public string? PregenStatus => pregen?.Status;

    /// <summary>Progress line for /dlserver, or null when no sweep is running.</summary>
    public string? SweepStatus => sweep?.Status;

    /// <summary>The savegame sweep, for the per-player import status; null when it is off.</summary>
    internal LodSavegameSweep? Sweep => sweep;

    /// <summary>Progress line for /dlserver, or null when /dlgen never ran.</summary>
    public string? GenerateStatus => generate?.Status;

    /// <summary>Progress line for /dlserver, or null when /dlrefresh never ran.</summary>
    public string? RefreshStatus => refresh?.Status;

    /// <summary>Progress line for /dlserver, or null when no real generation job ran.</summary>
    public string? WorldGenStatus => worldGen?.Status;

    /// <summary>Main thread only - the capture pipeline mutates this set every tick.</summary>
    public long[] SnapshotKeys() =>
        pipeline == null ? Array.Empty<long>() : pipeline.World.HasDataSet.ToArray();

    /// <summary>The active server-cache path, used to open the assist's read-only reader.</summary>
    public string? CachePath => pipeline?.DbPath;

    /// <summary>
    /// The open cache's generation (see LodStore.SectionGeneration); empty when none is open. A
    /// client syncing by version records it beside the version it caught up to.
    /// </summary>
    public string CacheGeneration => pipeline?.SectionGeneration ?? "";

    /// <summary>The open cache's newest committed section version. Any thread.</summary>
    public long CacheVersion => pipeline?.SectionVersion ?? 0;

    /// <summary>
    /// True when a key we advertised has no stored row YET, as opposed to having none at
    /// all. SnapshotKeys reports the whole section tree, and RegisterInTree puts every mip
    /// ancestor of a captured section in there the moment the child appears, well before
    /// propagation and the next save have written the parent. A sweep or a /dlgen run is
    /// in this state continuously.
    ///
    /// Answering "not yet" instead of a bare refusal is what stops a client giving that
    /// section up for the rest of the session.
    /// </summary>
    public bool ExpectsToHave(long key) =>
        pipeline != null && pipeline.World.HasDataSet.Contains(key);

    /// <summary>Admin settings, loaded once; both server systems read this copy.</summary>
    public LodServerConfig Config { get; private set; } = new();

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        allocationTelemetryEnabled =
            Environment.GetEnvironmentVariable("VINTAGEHORIZONS_STATS") == "1";

        bool configReadable = true;
        try
        {
            Config = api.LoadModConfig<LodServerConfig>(ConfigFile) ?? new LodServerConfig();
        }
        catch (Exception e)
        {
            // Defaults in memory, and the file stays exactly as the admin wrote it.
            // Writing defaults back here would destroy every hand-edited setting over
            // one bad comma.
            configReadable = false;
            Mod.Logger.Warning(
                "Could not parse {0}: {1}. Using defaults for this session. The file was "
                + "left untouched so you can fix it.", ConfigFile, e.Message);
            Config = new LodServerConfig();
        }
        Config.Sanitize();
        // Written back after every clean load so a new option appears in the file rather
        // than only in the source, and so a sanitised value is visible as the one in force.
        if (configReadable) api.StoreModConfig(Config, ConfigFile);

        // Independent of capture: it changes nothing the cache sees, only whether the game's
        // chunk thread sleeps when a pass over its queue found nothing to do.
        if (Config.RestIdleChunkThread) ChunkThreadRest.Install(Mod.Logger, restOn: true);
        else ChunkThreadRest.NoteDisabledByConfig(ConfigFile);

        // Registered whatever the config says: a command that refuses with the reason
        // beats "no such command", which reads as a broken mod.
        RegisterGenerateCommand();
        RegisterRefreshCommand();
        RegisterWorldGenCommand();
        RegisterChunkRestCommand();

        if (!Config.EnableCapture)
        {
            Mod.Logger.Notification(
                "Server LOD capture disabled in {0}. Clients are unaffected and keep using "
                + "their own captures, exactly as on a server without this mod.", ConfigFile);
            return;
        }

        // Singleplayer (and LAN-hosted) worlds run client and integrated server in one
        // process. Capture from chunk loads has nothing to do there: the server loads
        // exactly the chunks the client is shown, and the client side already captures
        // those. Observed live before this was guarded: a manifest of 3851 keys the
        // client already had, every one redundant. A sweep is the exception - it loads
        // columns the client is never shown, and this event is the only way to see them.
        //
        // Generation is deliberately NOT an exception here. It hands peeked columns to
        // the pipeline itself and routes its loads through an OnLoaded callback, so it
        // needs the cache open but not this event - which is what lets /dlgen work in
        // singleplayer hours after startup without re-running this decision.
        captureDrivenByLoads = api.Server.IsDedicated || Config.SweepEnabled;

        // Not at StartServerSide: the savegame identifier that names the cache file is
        // not known until the world is up.
        api.Event.ServerRunPhase(EnumServerRunPhase.RunGame, OnRunGame);
        api.Event.GameWorldSave += OnGameWorldSave;
    }

    void OnRunGame()
    {
        worldReady = true;

        OfferInterruptedWorldGen();

        if (!captureDrivenByLoads)
        {
            Mod.Logger.Notification(
                "Singleplayer or LAN-hosted world with the sweep off: the server side stays "
                + "idle. The client side already captures everything that this process loads. "
                + "Set SweepSavegame to index terrain from earlier sessions. /dlgen opens a "
                + "server-side cache on demand, for terrain that the client cannot reach itself.");
            return;
        }

        OpenPipeline();

        sapi.Event.ChunkDirty += OnChunkDirty;
        sapi.Event.DidBreakBlock += (_, _, blockSel) => QueueAt(blockSel?.Position);
        sapi.Event.DidPlaceBlock += (_, _, blockSel, _) => QueueAt(blockSel?.Position);
        // A fruit tree changing season or being picked keeps its block ids, so neither event
        // above nor ChunkDirty sees it (FruitTreeStateWatch).
        FruitTreeStateWatch.Install(Mod.Logger, QueueAt);

        // Sweep before pregen, and not only because it is cheaper. Sweeping loads terrain
        // that already exists; pregen makes more. Doing the free work first means an
        // interrupted startup has still indexed everything real before spending a second on
        // inventing anything.
        if (Config.SweepEnabled)
        {
            WeatherSystemBase? weather = null;
            try
            {
                weather = sapi.ModLoader.GetModSystem<WeatherSystemServer>();
            }
            catch (Exception e)
            {
                Mod.Logger.Warning(
                    "Vanilla weather system was unavailable; the startup sweep still runs, "
                    + "but automatic dormant-terrain snow refresh is disabled: {0}", e.Message);
            }
            // Read the savegame ourselves rather than asking the engine 70,225 times through
            // the thread that loads terrain for players. Null when the file cannot be named,
            // and the sweep then probes exactly as it always did.
            LodSavegameIndex? index = null;
            string savegamePath = sapi.WorldManager.CurrentWorldFilepath;
            if (!string.IsNullOrEmpty(savegamePath))
            {
                index = new LodSavegameIndex(Mod.Logger, savegamePath,
                    CaptureBlockEntityClasses());
                index.SetWorldHeight(sapi.WorldManager.MapSizeY / GlobalConstants.ChunkSize);
                savegameIndex = index;
            }

            sweep = new LodSavegameSweep(sapi, Mod.Logger, Config.SweepColumnsPerSecond,
                Config.RefreshColumnsPerSecond, weather, pipeline!.QueueColumn,
                () => pipeline?.CaptureBacklogTotal ?? 0,
                index,
                pipeline!.LoadColumnFingerprints(),
                (cx, cz) => pipeline?.IsAuthoritativeChunkDurable(cx, cz) == true,
                (cx, cz, print) => pipeline?.RememberColumnFingerprint(cx, cz, print),
                (cx, cz) => pipeline?.ForgetColumnFingerprint(cx, cz),
                Config.AuditEnabled ? Config.AuditColumnsPerSecond : 0,
                (cx, cz) => pipeline?.IsColumnQueued(cx, cz) == true,
                () => pipeline?.CurrentCaptureSequence ?? 0)
            {
                TrackPhaseAllocations = allocationTelemetryEnabled,
                // Only beside the direct import: with it off, the engine-loading sweep stays the
                // unchanged control it is compared against.
                LiveRevision = Config.DirectImportMode == EnumDirectImportMode.Off
                    ? null
                    : (cx, cz) => pipeline?.LiveOwnership.LiveRevision(cx, cz) ?? 0,
            };
            sweep.DirectImport = directImport = CreateDirectImport(savegamePath);
            sweep.Start();

            // Integrated singleplayer only: keeps the direct import moving behind the pause menu.
            if (directImport != null && seededLiveOwnership
                && !sapi.Server.IsDedicated && sapi.World is Vintagestory.Server.ServerMain)
                PausedDirectImportPump.Install(sapi, Mod.Logger, TickPausedDirectImport);
        }

        if (Config.PregenRadiusChunks > 0)
        {
            // Pre-generation now runs the same peek generator /dlgen uses, rather than
            // loading columns into the world. The purpose is unchanged - build the LOD
            // cache around spawn without waiting for players - but it no longer writes
            // the terrain it generates to the savegame. That was never the point of the
            // setting, only how the first version happened to work, and it cost worldgen
            // time and disk for terrain nobody had visited.
            var spawn = sapi.World.DefaultSpawnPosition;
            int cs = GlobalConstants.ChunkSize;
            if (!worldGenAuthority.TryAcquire(EnumWorldGenAuthority.StartupPregen,
                "startup LOD pre-generation", out string refusal))
            {
                Mod.Logger.Warning("Startup LOD pre-generation did not start: {0}.", refusal);
            }
            else
            {
                pregen = new LodPlayerPregen(sapi, Mod.Logger, pipeline!,
                    (int)spawn.X / cs, (int)spawn.Z / cs,
                    Config.PregenRadiusChunks, Config, "startup pre-generation",
                    Config.PregenColumnsPerSecond)
                {
                    TrackPhaseAllocations = allocationTelemetryEnabled,
                };
                pregen.Start();
            }
        }
    }

    /// <summary>
    /// The direct savegame import (plan phase 3), or null when <see cref="LodServerConfig.DirectImportMode"/>
    /// is off, the savegame cannot be named or the cache does not persist - each of which leaves
    /// the engine-loading sweep exactly as it was.
    /// </summary>
    LodDirectImport? CreateDirectImport(string savegamePath)
    {
        EnumDirectImportMode mode = Config.DirectImportMode;
        if (mode == EnumDirectImportMode.Off || pipeline == null) return null;
        if (string.IsNullOrEmpty(savegamePath) || !pipeline.Persisting)
        {
            Mod.Logger.Notification("[Landscapes] Direct savegame import ({0}) not started: {1}. The "
                + "sweep loads every column through the game.", mode.ToString().ToLowerInvariant(),
                string.IsNullOrEmpty(savegamePath) ? "the savegame file could not be named" : "the cache is not persistent");
            return null;
        }

        try
        {
            int chunksY = sapi.WorldManager.MapSizeY / GlobalConstants.ChunkSize;
            LodDirectImportCaptureTables tables = pipeline.DirectImportTables(chunksY, CaptureEntityKinds());
            var reader = new LodSavegameImportReader(Mod.Logger, savegamePath, CaptureBlockEntityClasses());
            var worker = new LodDirectImportWorker(reader, tables, pipeline.LiveOwnership,
                shadow: mode == EnumDirectImportMode.Shadow);
            var host = new LodPipelineDirectImportHost(pipeline,
                // The paused pump uses the seeded live-ownership, capture queue and lease vetoes.
                (cx, cz) => !inPausedTick && sapi.WorldManager.GetMapChunk(cx, cz) != null,
                (cx, cz) => worldGen is { Done: false } job && job.HoldsLease(cx, cz));
            int pausedRate = sapi.Server.IsDedicated
                ? Config.DirectImportColumnsPerSecond
                : LodDirectImport.PausedRateFor(Config.DirectImportColumnsPerSecond);
            var import = new LodDirectImport(mode, host, worker, pipeline.LiveOwnership, Mod.Logger, chunksY,
                Config.DirectImportColumnsPerSecond, Config.ServerResidentSectionMiB * 1024L * 1024,
                allowFrontier: Config.DirectImportFrontierEnabled, pausedPerSecond: pausedRate);
            pipeline.AfterCaptureApply = import.ApplyReady;
            pipeline.DirectClaimsCommitted = import.OnClaimsCommitted;
            pipeline.DirectClaimInvalidated = import.OnClaimInvalidated;
            Mod.Logger.Notification("[Landscapes] Direct savegame import: {0}. Dormant columns with a "
                + "complete neighbourhood are read from the savegame on a private worker{1}; the live "
                + "game keeps every column it touches.{2}", mode.ToString().ToLowerInvariant(),
                mode == EnumDirectImportMode.Shadow
                    ? ", measured and discarded, and still loaded through the game"
                    : " and claimed in the same transaction as their cached row",
                import.AllowFrontier ? " Frontier recovery is on for finished columns via read-only import." : "");
            return import;
        }
        catch (Exception e)
        {
            Mod.Logger.Warning("[Landscapes] Direct savegame import could not start ({0}); the sweep "
                + "loads every column through the game.", e.Message);
            return null;
        }
    }

    /// <summary>
    /// The block-entity classes a direct import's decoder reads, by kind, from the game's own
    /// registry (<see cref="LodSavegameScan.CaptureKindOf"/>): chisels and both fruit tree parts,
    /// branches included, which the fingerprint's set deliberately omits.
    /// </summary>
    Dictionary<string, LodCaptureEntityKind> CaptureEntityKinds()
    {
        var kinds = new Dictionary<string, LodCaptureEntityKind>(StringComparer.Ordinal);
        foreach (Block block in sapi.World.Blocks)
        {
            string? code = block?.EntityClass;
            if (string.IsNullOrEmpty(code) || kinds.ContainsKey(code)) continue;
            Type? type = sapi.ClassRegistry.GetBlockEntity(code);
            if (type == null) continue;
            LodCaptureEntityKind kind = LodSavegameScan.CaptureKindOf(type);
            if (kind != LodCaptureEntityKind.None) kinds[code] = kind;
        }
        return kinds;
    }

    /// <summary>
    /// Marks every column the engine already holds as live before anything is indexed or imported,
    /// so nothing resident at startup can be published from the savegame (plan phase 3).
    /// </summary>
    void SeedLiveOwnership(LodPipeline opened)
    {
        int seeded = 0;
        try
        {
            foreach (long index in sapi.WorldManager.AllLoadedMapchunks.Keys.ToArray())
            {
                Vec2i pos = sapi.WorldManager.MapChunkPosFromChunkIndex2D(index);
                opened.LiveOwnership.Touch(pos.X, pos.Y);
                seeded++;
            }
            seededLiveOwnership = true;
        }
        catch (Exception e)
        {
            Mod.Logger.Warning("[Landscapes] Could not list the loaded columns ({0}); they become live "
                + "as soon as the game reports them.", e.Message);
        }
        if (seeded > 0) Mod.Logger.Detail("[Landscapes] {0} columns already loaded are live-owned.", seeded);
    }

    internal const string CacheSubdir = "ModData/dodenslandscapes";
    internal const string ScratchCacheSubdir = "ModData/dodenslandscapes/scratch";

    /// <summary>
    /// The server cache's file suffix. <c>VINTAGEHORIZONS_SERVER_CACHE_SUFFIX</c> points a
    /// development trial at a scratch cache; anything else stays "-server".
    /// </summary>
    internal static string ServerCacheSuffix(string? overrideSuffix)
    {
        if (string.IsNullOrWhiteSpace(overrideSuffix)) return "-server";
        string cleaned = System.Text.RegularExpressions.Regex.Replace(overrideSuffix.Trim(), "[^A-Za-z0-9_-]", "_");
        string suffix = cleaned.StartsWith('-') ? cleaned : "-" + cleaned;
        // On a case-insensitive filesystem, a case-only override would open the real cache.
        return suffix != "-server" && suffix.Equals("-server", StringComparison.OrdinalIgnoreCase)
            ? "-scratch" + suffix
            : suffix;
    }

    /// <summary>
    /// Where the server cache opens: the production directory for the default "-server" cache,
    /// or an isolated scratch subdirectory for any non-default override so a trial can never
    /// collide with the real server cache or the production silhouette store.
    /// </summary>
    internal static (string Subdir, string Suffix, bool IsScratch) ServerCacheLocation(string? overrideSuffix)
    {
        string suffix = ServerCacheSuffix(overrideSuffix);
        return suffix == "-server"
            ? (CacheSubdir, "-server", false)
            : (ScratchCacheSubdir, suffix, true);
    }

    public bool IsScratchCache { get; private set; }

    /// <summary>
    /// Open the cache and start ticking the pipeline. Idempotent; main thread only.
    ///
    /// Split out of OnRunGame because /dlgen can need it at any moment - hours into a
    /// singleplayer session where this side never opened anything - and because opening
    /// a second SQLite file in every singleplayer world, in case someone might type a
    /// command one day, is exactly the cost the startup guard exists to avoid.
    /// </summary>
    LodPipeline OpenPipeline()
    {
        if (pipeline != null) return pipeline;

        // A server has no texture atlas, so it cannot compute a palette colour at all
        // (Block.GetColorWithoutTint takes ICoreClientAPI). Sections are written
        // colour-unresolved and the receiving client fills colour in, which it can do
        // from the block code alone. Tint slots are likewise client-only and stay 0.
        pipeline = new LodPipeline(sapi, Mod.Logger, (_, _, _, _) => (0, 0));
        pipeline.DefaultBudgets = sapi.Server.IsDedicated
            ? LodPipelineTickBudgets.ServerLiveDedicated : LodPipelineTickBudgets.ServerLiveSingleplayer;
        pipeline.TrackPhaseAllocations = allocationTelemetryEnabled;
        pipeline.SectionPersisted = key => worldGen?.ObservePersisted(key);
        pipeline.ColumnCaptured = OnPipelineColumnCaptured;
        pipeline.ColumnCapturedSequence = (cx, cz, sequence) => sweep?.ObserveCaptured(cx, cz, sequence);
        pipeline.SnowStateCaptured = (cx, cz, observed, covered) =>
            sweep?.ObserveSnowState(cx, cz, observed, covered);
        // Previewed columns' heights feed horizon silhouettes. Attached only while the server
        // offers them, so a server that does not pays nothing (plan 4.4).
        if (Config.SilhouettesEnabled(sapi.Server.IsDedicated))
        {
            LodAssistServerSystem? assist = sapi.ModLoader.GetModSystem<LodAssistServerSystem>();
            if (assist != null) pipeline.PreviewHeightsCaptured = assist.OfferSilhouetteHeights;
        }
        // Every row this cache writes carries a version, so a client can be told exactly what
        // changed since it last caught up (terrain-change plan Phase B).
        pipeline.VersionSections = true;
        // The server tracks which columns the live game touched, for the direct import's veto.
        pipeline.TrackLiveOwnership = true;
        (string cacheSubdir, string suffix, bool isScratch) = ServerCacheLocation(
            Environment.GetEnvironmentVariable("VINTAGEHORIZONS_SERVER_CACHE_SUFFIX"));
        IsScratchCache = isScratch;
        if (IsScratchCache)
            Mod.Logger.Notification("[Landscapes] Using scratch cache {0}/*{1}.db for this session. Network terrain serving is paused.",
                cacheSubdir, suffix);
        pipeline.Open(cacheSubdir, suffix);
        if (captureDrivenByLoads) EnsureColumnLoadedSubscription();
        SeedLiveOwnership(pipeline);
        nextActiveWorkStatusLogMs = Environment.TickCount64 + ActiveWorkStatusLogIntervalMs;

        tickListenerId = sapi.Event.RegisterGameTickListener(
            LodHitchActivity.Measured("server capture tick", _ => TickPipeline()), 50);
        if (allocationTelemetryEnabled && !statsRegistered)
        {
            statsRegistered = true;
            statsListenerId = sapi.Event.RegisterGameTickListener(_ => LogStats(), 15000);
        }

        Mod.Logger.Notification("Server LOD capture active ({0} sections from cache). {1}",
            pipeline.CachedSectionsLoaded, Config.Describe());
        return pipeline;
    }

    // ---- /dlgen: build the cache around a player, generating what nobody visited ----

    void RegisterGenerateCommand()
    {
        var parsers = sapi.ChatCommands.Parsers;
        sapi.ChatCommands.Create("dlgen")
            .WithDescription(
                "Build the Doden's Landscapes LOD cache around you. Terrain nobody has visited "
                + "is generated from the world seed and captured, and nothing is written to "
                + "the savegame.")
            .RequiresPrivilege(Privilege.controlserver)
            .HandleWith(_ => TextCommandResult.Success(GenerateStatusLine()))
            .BeginSubCommand("start")
                .WithDescription("Start a run centred on you, or on x z when given (as the game "
                    + "shows coordinates, measured from spawn)")
                .WithArgs(
                    parsers.OptionalIntRange("radius",
                        1, Math.Max(1, Config.GenerateMaxRadiusChunks), Config.GenerateDefaultRadiusChunks),
                    parsers.OptionalInt("x", -1),
                    parsers.OptionalInt("z", -1))
                .HandleWith(OnGenerateStart)
            .EndSubCommand()
            .BeginSubCommand("stop")
                .WithDescription("Cancel the run in progress")
                .HandleWith(OnGenerateStop)
            .EndSubCommand()
            .BeginSubCommand("status")
                .WithDescription("Progress of the current or last run")
                .HandleWith(_ => TextCommandResult.Success(GenerateStatusLine()))
            .EndSubCommand()
            .BeginSubCommand("diff")
                .WithDescription("Measure what a peek produces against a full generation")
                .WithArgs(parsers.OptionalInt("x", -1), parsers.OptionalInt("z", -1))
                .HandleWith(OnGenerateDiff)
            .EndSubCommand();

        // Places a block, so it exists only where someone asked for developer tools.
        // DESIGN.md 14 states the mod writes nothing to the world; that stays literally
        // true on every server that does not set this.
        if (Environment.GetEnvironmentVariable("VINTAGEHORIZONS_DEVTOOLS") != "1") return;

        sapi.ChatCommands.Get("dlgen")
            .BeginSubCommand("edittest")
                .WithDescription("Dev tool: place a marker, then show a peek cannot see it")
                .WithArgs(parsers.OptionalInt("x", -1), parsers.OptionalInt("z", -1))
                .HandleWith(OnGenerateEditTest)
            .EndSubCommand();

        Mod.Logger.Notification(
            "Developer tools on (VINTAGEHORIZONS_DEVTOOLS): /dlgen edittest is registered and "
            + "PLACES BLOCKS in the world when run. Do not set this on a server you care about.");
    }

    /// <summary>
    /// Centre for a diagnostic run: explicit x z, else the caller, else spawn. Null when
    /// only one coordinate was given, which the caller reports as an error.
    /// </summary>
    (int Cx, int Cz)? DiagnosticCentre(TextCommandCallingArgs args)
    {
        var pos = args.Caller.Pos;
        var centre = LodPlayerPregen.ResolveCentre(
            !args.Parsers[0].IsMissing, !args.Parsers[1].IsMissing, pos != null);
        if (centre == LodPlayerPregen.EnumCentre.Incomplete) return null;

        (double bx, double bz) = centre == LodPlayerPregen.EnumCentre.Argument
            ? TypedWorldBlock(args, 0, 1)
            : (pos?.X ?? sapi.World.DefaultSpawnPosition.X, pos?.Z ?? sapi.World.DefaultSpawnPosition.Z);
        return ((int)bx / GlobalConstants.ChunkSize, (int)bz / GlobalConstants.ChunkSize);
    }

    /// <summary>The world spawn's block position, the origin of every coordinate players see.</summary>
    (int X, int Z) SpawnBlock()
    {
        BlockPos spawn = sapi.World.DefaultSpawnPosition.AsBlockPos;
        return (spawn.X, spawn.Z);
    }

    /// <summary>Two typed command arguments, spawn-relative as players read them, as a world position.</summary>
    (int X, int Z) TypedWorldBlock(TextCommandCallingArgs args, int xIndex, int zIndex)
    {
        (int spawnX, int spawnZ) = SpawnBlock();
        return LodSpawnCoordinates.ToWorld((int)args.Parsers[xIndex].GetValue(),
            (int)args.Parsers[zIndex].GetValue(), spawnX, spawnZ);
    }

    /// <summary>The world block position a Generate-page request names, or null for none.</summary>
    internal (int X, int Z)? RequestedWorldGenCentre(AssistWorldGenRequest request)
    {
        (int spawnX, int spawnZ) = SpawnBlock();
        return LodSpawnCoordinates.RequestedCentre(request, spawnX, spawnZ);
    }

    /// <summary>A world block position written the way the game's coordinate display shows it.</summary>
    string Shown(int worldX, int worldZ)
    {
        (int spawnX, int spawnZ) = SpawnBlock();
        return LodSpawnCoordinates.Describe(worldX, worldZ, spawnX, spawnZ);
    }

    const string BothCoordinates =
        "[Landscapes] Give both coordinates or neither. With neither, the run "
        + "centres on you.";

    TextCommandResult OnGenerateDiff(TextCommandCallingArgs args)
    {
        if (!worldReady) return TextCommandResult.Error("[Landscapes] The world is still starting.");

        if (DiagnosticCentre(args) is not (int cx, int cz))
        {
            return TextCommandResult.Error(BothCoordinates);
        }
        new LodPeekDiff(sapi, Mod.Logger).RunDiff(cx, cz,
            line => Mod.Logger.Notification("Peek diff result: {0}", line));

        return TextCommandResult.Success(
            $"[Landscapes] Comparing a peek against a full generation at chunk {cx},{cz}. "
            + "This GENERATES terrain for the reference, so do not run it where that matters. "
            + "The report lands in the server log shortly.");
    }

    TextCommandResult OnGenerateEditTest(TextCommandCallingArgs args)
    {
        if (!worldReady) return TextCommandResult.Error("[Landscapes] The world is still starting.");

        if (DiagnosticCentre(args) is not (int cx, int cz))
        {
            return TextCommandResult.Error(BothCoordinates);
        }
        new LodPeekDiff(sapi, Mod.Logger).RunEditTest(cx, cz,
            line => Mod.Logger.Notification("Edit test result: {0}", line));

        return TextCommandResult.Success(
            $"[Landscapes] Placing a marker at chunk {cx},{cz} and peeking the same "
            + "coordinate. This WRITES BLOCKS to your world. The report lands in the server log.");
    }

    string GenerateStatusLine() => generate != null
        ? "[Landscapes] " + generate.Status
        : "[Landscapes] No generation running. /dlgen start [radius] - default "
          + $"{Config.GenerateDefaultRadiusChunks} chunks, max {Config.GenerateMaxRadiusChunks}.";

    TextCommandResult OnGenerateStart(TextCommandCallingArgs args)
    {
        if (!Config.EnableCapture)
        {
            return TextCommandResult.Error(
                "[Landscapes] Server LOD capture is switched off (EnableCapture in "
                + $"ModConfig/{ConfigFile}), so there is nothing to generate into.");
        }
        if (!Config.GenerateEnabled)
        {
            return TextCommandResult.Error(
                "[Landscapes] Generation is switched off on this server "
                + $"(EnableGenerateCommand or GenerateMaxRadiusChunks in ModConfig/{ConfigFile}).");
        }
        if (!worldReady)
        {
            return TextCommandResult.Error("[Landscapes] The world still starts up. Try again shortly.");
        }
        if (generate is { Done: false })
        {
            return TextCommandResult.Error(
                $"[Landscapes] A run started by {generate.StartedBy} is already going: "
                + generate.Status + ". Use /dlgen stop first.");
        }
        if (refresh is { Done: false })
        {
            return TextCommandResult.Error(
                "[Landscapes] /dlrefresh is already active. Let it finish or stop it "
                + "before starting /dlgen.");
        }
        RefreshWorldGenAuthority();
        if (!worldGenAuthority.TryAcquire(EnumWorldGenAuthority.TransientGeneration,
            "/dlgen transient generation", out string authorityRefusal))
        {
            return TextCommandResult.Error(
                "[Landscapes] Cannot start /dlgen: " + authorityRefusal + ".");
        }

        int radius = (int)args.Parsers[0].GetValue();

        var pos = args.Caller.Pos;
        var centre = LodPlayerPregen.ResolveCentre(
            !args.Parsers[1].IsMissing, !args.Parsers[2].IsMissing, pos != null);
        if (centre == LodPlayerPregen.EnumCentre.Incomplete)
        {
            worldGenAuthority.Release(EnumWorldGenAuthority.TransientGeneration);
            return TextCommandResult.Error(
                "[Landscapes] Give both coordinates or neither: /dlgen start "
                + $"{radius} [x] [z]. With neither, the run centres on you.");
        }

        bool fromSpawn = centre == LodPlayerPregen.EnumCentre.Spawn;
        (double bx, double bz) = centre == LodPlayerPregen.EnumCentre.Argument
            ? TypedWorldBlock(args, 1, 2)
            : (pos?.X ?? sapi.World.DefaultSpawnPosition.X, pos?.Z ?? sapi.World.DefaultSpawnPosition.Z);
        int cs = GlobalConstants.ChunkSize;
        int centreCx = (int)bx / cs;
        int centreCz = (int)bz / cs;
        string startedBy = args.Caller.Player?.PlayerName ?? "the console";

        try
        {
            generate = new LodPlayerPregen(sapi, Mod.Logger, OpenPipeline(),
                centreCx, centreCz, radius, Config, startedBy)
            {
                TrackPhaseAllocations = allocationTelemetryEnabled,
            };
            generate.Start();
        }
        catch (Exception e)
        {
            worldGenAuthority.Release(EnumWorldGenAuthority.TransientGeneration);
            return TextCommandResult.Error(
                "[Landscapes] Generation could not start: " + e.Message);
        }

        int columns = LodPlayerPregen.ColumnsFor(radius);
        int seconds = LodPlayerPregen.EstimateSeconds(columns, Config.GenerateColumnsPerSecond);
        string time = seconds >= 120 ? seconds / 60 + " minutes" : seconds + " seconds";
        return TextCommandResult.Success(
            $"[Landscapes] Generating LOD around {(fromSpawn ? "spawn " : "")}{Shown((int)bx, (int)bz)} "
            + $"out to {radius} chunks ({radius * cs} blocks): {columns} columns, roughly {time} if "
            + "the server keeps up. Terrain that nobody visited is generated from the seed and "
            + "thrown away - nothing is written to the savegame, and no chunk is loaded for any "
            + "player. /dlgen status shows progress. /dlgen stop cancels.");
    }

    TextCommandResult OnGenerateStop(TextCommandCallingArgs args)
    {
        if (generate is not { Done: false })
        {
            return TextCommandResult.Success("[Landscapes] No generation is running.");
        }
        generate.Cancel();
        return TextCommandResult.Success(
            "[Landscapes] Generation stopping. Peeks already issued still get captured - "
            + "that worldgen time is spent either way. The finish line in the server log "
            + "reports what was done and verifies the savegame gained nothing.");
    }

    // ---- /dlworldgen: permanently generate a bounded part of the real savegame ----

    void RegisterWorldGenCommand()
    {
        var parsers = sapi.ChatCommands.Parsers;
        sapi.ChatCommands.Create("dlworldgen")
            .WithDescription(
                "Generate and save real terrain in a bounded square or circle, while "
                + "building the server distant-terrain cache. Requires confirmation.")
            .RequiresPrivilege(Privilege.controlserver)
            .HandleWith(OnWorldGenStatus)
            .BeginSubCommand("start")
                .WithDescription(
                    "Prepare a job: [radius] [circle|square] [here|spawn|coords] [x] [z]; x z as the "
                    + "game shows coordinates, measured from spawn")
                .WithArgs(
                    parsers.OptionalIntRange("radius", 1,
                        Math.Max(1, Config.WorldGenMaxRadiusChunks),
                        Math.Max(1, Config.WorldGenDefaultRadiusChunks)),
                    parsers.OptionalWord("circle|square"),
                    parsers.OptionalWord("here|spawn|coords"),
                    parsers.OptionalInt("x", -1),
                    parsers.OptionalInt("z", -1))
                .HandleWith(OnWorldGenStart)
            .EndSubCommand()
            .BeginSubCommand("confirm")
                .WithDescription("Confirm your pending start after reading its permanent-world warning")
                .HandleWith(OnWorldGenConfirm)
            .EndSubCommand()
            .BeginSubCommand("pause")
                .WithDescription("Pause new generation requests; in-flight work may finish")
                .HandleWith(OnWorldGenPause)
            .EndSubCommand()
            .BeginSubCommand("resume")
                .WithDescription("Resume the paused or interrupted job")
                .HandleWith(OnWorldGenResume)
            .EndSubCommand()
            .BeginSubCommand("stop")
                .WithDescription("Stop the job, release kept columns, and discard resume state")
                .HandleWith(OnWorldGenStop)
            .EndSubCommand()
            .BeginSubCommand("status")
                .WithDescription("Show progress, rate, disk growth, queue depth, and active gate")
                .HandleWith(OnWorldGenStatus)
            .EndSubCommand();
    }

    TextCommandResult OnWorldGenStart(TextCommandCallingArgs args)
    {
        int radius = (int)args.Parsers[0].GetValue();
        string shapeText = Convert.ToString(args.Parsers[1].GetValue())?.Trim() ?? "";
        EnumWorldGenShape shape;
        if (shapeText.Length == 0)
            shape = LodWorldGenPlan.DefaultShape;
        else if (shapeText.Equals("circle", StringComparison.OrdinalIgnoreCase))
            shape = EnumWorldGenShape.Circle;
        else if (shapeText.Equals("square", StringComparison.OrdinalIgnoreCase))
            shape = EnumWorldGenShape.Square;
        else
            return TextCommandResult.Error(
                "[Landscapes] Shape must be circle or square.");

        string centreMode = Convert.ToString(args.Parsers[2].GetValue())?.Trim() ?? "";
        EnumWorldGenCentreMode centre;
        if (centreMode.Length == 0 || centreMode.Equals("here", StringComparison.OrdinalIgnoreCase))
            centre = EnumWorldGenCentreMode.Here;
        else if (centreMode.Equals("spawn", StringComparison.OrdinalIgnoreCase))
            centre = EnumWorldGenCentreMode.Spawn;
        else if (centreMode.Equals("coords", StringComparison.OrdinalIgnoreCase))
            centre = EnumWorldGenCentreMode.Coordinates;
        else
            return TextCommandResult.Error(
                "[Landscapes] Centre must be here, spawn, or coords followed by x z.");

        bool hasX = !args.Parsers[3].IsMissing, hasZ = !args.Parsers[4].IsMissing;
        if (hasX != hasZ)
            return TextCommandResult.Error("[Landscapes] Give both x and z, or neither.");
        (int X, int Z)? typed = hasX ? TypedWorldBlock(args, 3, 4) : null;
        var result = WorldGenPrepare(WorldGenCallerKey(args),
            args.Caller.Player?.PlayerName ?? "the console",
            args.Caller.Pos?.X, args.Caller.Pos?.Z, radius, shape, centre, typed, "Balanced");
        return WorldGenCommandResult(result);
    }

    TextCommandResult OnWorldGenConfirm(TextCommandCallingArgs args)
    {
        return WorldGenCommandResult(WorldGenConfirm(WorldGenCallerKey(args)));
    }

    TextCommandResult OnWorldGenPause(TextCommandCallingArgs args)
    {
        return WorldGenCommandResult(WorldGenPause());
    }

    TextCommandResult OnWorldGenResume(TextCommandCallingArgs args)
    {
        return WorldGenCommandResult(WorldGenResume());
    }

    TextCommandResult OnWorldGenStop(TextCommandCallingArgs args)
    {
        return WorldGenCommandResult(WorldGenStop(WorldGenCallerKey(args)));
    }

    TextCommandResult OnWorldGenStatus(TextCommandCallingArgs args)
    {
        string line = WorldGenStatusLine();
        Mod.Logger.Notification("{0}", line);
        return TextCommandResult.Success(line);
    }

    static TextCommandResult WorldGenCommandResult((bool Success, string Message) result) =>
        result.Success ? TextCommandResult.Success(result.Message) : TextCommandResult.Error(result.Message);

    /// <summary>Shared validation for the command and the Generate page.</summary>
    /// <param name="typedBlock">
    /// The world block position the caller typed, already converted from the spawn-relative
    /// numbers players see (<see cref="LodSpawnCoordinates"/>), or null when none was typed.
    /// </param>
    internal (bool Success, string Message) WorldGenPrepare(
        string callerKey, string startedBy, double? hereX, double? hereZ,
        int radius, EnumWorldGenShape shape, EnumWorldGenCentreMode centreMode,
        (int X, int Z)? typedBlock, string preset)
    {
        if (!Config.EnableCapture)
            return (false, "[Landscapes] Server LOD capture is switched off.");
        if (!Config.WorldGenerationEnabled)
            return (false, "[Landscapes] Savegame world generation is switched off "
                + $"(EnableWorldGeneration or WorldGenMaxRadiusChunks in ModConfig/{ConfigFile}).");
        if (!worldReady)
            return (false, "[Landscapes] The world is still starting.");
        if (radius < 1 || radius > Config.WorldGenMaxRadiusChunks)
            return (false, $"[Landscapes] Radius must be from 1 to {Config.WorldGenMaxRadiusChunks} chunks.");
        if (!Enum.IsDefined(shape))
            return (false, "[Landscapes] Shape must be circle or square.");
        if (!Enum.IsDefined(centreMode))
            return (false, "[Landscapes] Centre must be here, spawn, or coordinates.");
        if (!string.Equals(preset, "Balanced", StringComparison.OrdinalIgnoreCase))
            return (false, "[Landscapes] Only the measured Balanced preset is available until "
                + "the experimental worldgen-thread comparison is complete.");
        if (worldGen is { Done: false })
            return (false, "[Landscapes] A world-generation job is already active. " + worldGen.Status);
        if (refresh is { Done: false })
            return (false, "[Landscapes] /dlrefresh is active. Stop it or let it finish first.");

        RefreshWorldGenAuthority();
        if (worldGenAuthority.Current != EnumWorldGenAuthority.None)
            return (false, "[Landscapes] Cannot prepare the job: "
                + worldGenAuthority.Label + " already has world-generation authority.");

        var stateStore = new LodWorldGenStateStore(LodWorldGenJob.StatePath(sapi));
        if (stateStore.Exists)
            return (false, "[Landscapes] An interrupted job is saved. Resume it or stop it "
                + "to discard that resume state before preparing another area.");

        double bx, bz;
        if (centreMode == EnumWorldGenCentreMode.Here)
        {
            if (typedBlock != null)
                return (false, "[Landscapes] Typed coordinates require Coordinates as the centre.");
            bx = hereX ?? sapi.World.DefaultSpawnPosition.X;
            bz = hereZ ?? sapi.World.DefaultSpawnPosition.Z;
        }
        else if (centreMode == EnumWorldGenCentreMode.Spawn)
        {
            if (typedBlock != null)
                return (false, "[Landscapes] Spawn takes no x z coordinates.");
            bx = sapi.World.DefaultSpawnPosition.X;
            bz = sapi.World.DefaultSpawnPosition.Z;
        }
        else
        {
            if (typedBlock is not (int typedX, int typedZ))
                return (false, "[Landscapes] Coordinates needs an x and a z, as the game shows them.");
            bx = typedX;
            bz = typedZ;
        }

        int cs = GlobalConstants.ChunkSize;
        // Floored, not truncated: a typed position just past the map's edge must not round
        // to chunk 0 and pass the bounds check below.
        int centreCx = (int)Math.Floor(bx / cs);
        int centreCz = (int)Math.Floor(bz / cs);
        int mapChunksX = sapi.WorldManager.MapSizeX / cs;
        int mapChunksZ = sapi.WorldManager.MapSizeZ / cs;
        if (centreCx < 0 || centreCz < 0 || centreCx >= mapChunksX || centreCz >= mapChunksZ)
            return (false, "[Landscapes] The requested centre is outside this world.");

        var plan = new LodWorldGenPlan(centreCx, centreCz, radius, shape, mapChunksX, mapChunksZ);
        if (plan.Count == 0)
            return (false, "[Landscapes] The requested area contains no world columns.");

        pendingWorldGens[callerKey] = new PendingWorldGen(
            callerKey, startedBy, Environment.TickCount64 + 120_000,
            centreCx, centreCz, radius, shape, "Balanced", plan);

        long estimatedBytes = (long)plan.Count * LodWorldGenJob.EstimatedTotalBytesPerColumn;
        long estimatedSeconds = (long)Math.Ceiling(plan.Count / LodWorldGenJob.BaselineColumnsPerSecond);
        return (true, $"[Landscapes] Ready to generate {plan.Count:N0} real columns in a "
            + $"{shape.ToString().ToLowerInvariant()} of radius {radius} chunks ({radius * cs:N0} blocks) "
            + $"around {Shown((int)bx, (int)bz)}. Baseline estimate: "
            + $"{FormatWorldGenDuration(estimatedSeconds)} and up to {FormatWorldGenBytes(estimatedBytes)} "
            + "of savegame plus distant-terrain data. This permanently adds terrain to your "
            + "world; make a backup first if the world matters. Confirm within two minutes to begin.");
    }

    internal (bool Success, string Message) WorldGenConfirm(string callerKey)
    {
        if (!pendingWorldGens.Remove(callerKey, out PendingWorldGen? pending)
            || Environment.TickCount64 > pending.ExpiresAtMs)
            return (false, "[Landscapes] No unexpired start is waiting for your confirmation. "
                + "Prepare the area again.");

        int mapChunksX = sapi.WorldManager.MapSizeX / GlobalConstants.ChunkSize;
        int mapChunksZ = sapi.WorldManager.MapSizeZ / GlobalConstants.ChunkSize;
        var state = LodWorldGenState.Create(pending.Plan,
            pending.CentreCx, pending.CentreCz, pending.RadiusChunks, pending.Shape,
            mapChunksX, mapChunksZ, pending.StartedBy,
            LodWorldGenJob.FileLength(sapi.WorldManager.CurrentWorldFilepath), cacheBytesAtStart: 0);
        state.Preset = pending.Preset;

        if (!TryStartWorldGen(pending.Plan, state, resumed: false, out string refusal))
            return (false, "[Landscapes] World generation did not start: " + refusal);
        return (true, worldGen!.Status);
    }

    internal (bool Success, string Message) WorldGenPause()
    {
        if (worldGen is not { Done: false })
            return (true, "[Landscapes] No world-generation job is active.");
        worldGen.Pause();
        return (true, worldGen.Status);
    }

    internal (bool Success, string Message) WorldGenResume()
    {
        if (!Config.EnableCapture || !Config.WorldGenerationEnabled)
            return (false, "[Landscapes] Savegame world generation is disabled.");
        if (!worldReady)
            return (false, "[Landscapes] The world is still starting.");
        if (worldGen is { Done: false })
        {
            worldGen.Resume();
            return (true, worldGen.Status);
        }
        if (refresh is { Done: false })
            return (false, "[Landscapes] /dlrefresh is active. Stop it or let it finish first.");

        var stateStore = new LodWorldGenStateStore(LodWorldGenJob.StatePath(sapi));
        if (!stateStore.TryLoad(out LodWorldGenState? state, out string reason))
            return (false, "[Landscapes] Could not read the saved job: " + reason);
        if (state == null)
            return (true, "[Landscapes] There is no interrupted job to resume.");
        int currentMapChunksX = sapi.WorldManager.MapSizeX / GlobalConstants.ChunkSize;
        int currentMapChunksZ = sapi.WorldManager.MapSizeZ / GlobalConstants.ChunkSize;
        if (!Enum.IsDefined(state.Shape) || state.RadiusChunks < 0
            || state.RadiusChunks > 256 || state.MapChunksX != currentMapChunksX
            || state.MapChunksZ != currentMapChunksZ || state.CentreCx < 0
            || state.CentreCz < 0 || state.CentreCx >= currentMapChunksX
            || state.CentreCz >= currentMapChunksZ)
            return (false, "[Landscapes] The saved job has invalid area settings.");

        var plan = new LodWorldGenPlan(state.CentreCx, state.CentreCz, state.RadiusChunks,
            state.Shape, state.MapChunksX, state.MapChunksZ);
        if (!state.Matches(plan, currentMapChunksX, currentMapChunksZ))
            return (false, "[Landscapes] The saved job does not match this world's current bounds or plan format.");

        if (!TryStartWorldGen(plan, state, resumed: true, out string refusal))
            return (false, "[Landscapes] Saved world generation did not resume: " + refusal);
        return (true, worldGen!.Status);
    }

    internal (bool Success, string Message) WorldGenStop(string callerKey)
    {
        pendingWorldGens.Remove(callerKey);
        if (worldGen is { Done: false })
        {
            worldGen.Stop();
            return (true, worldGen.Status);
        }

        var store = new LodWorldGenStateStore(LodWorldGenJob.StatePath(sapi));
        if (!store.Exists)
            return (true, "[Landscapes] No world-generation job or resume state exists.");
        if (!store.TryDelete(out string reason))
            return (false, "[Landscapes] Could not discard the resume state: " + reason);
        if (worldGen is { Done: true }) worldGen = null;
        return (true,
            "[Landscapes] The interrupted job's resume state was discarded. Terrain it "
            + "already generated remains permanently in the world.");
    }

    bool TryStartWorldGen(LodWorldGenPlan plan, LodWorldGenState state, bool resumed,
        out string refusal)
    {
        refusal = "";
        RefreshWorldGenAuthority();
        if (worldGen is { Done: false })
        {
            refusal = "another /dlworldgen job is active";
            return false;
        }
        if (worldGenAuthority.Current != EnumWorldGenAuthority.None)
        {
            refusal = worldGenAuthority.Label + " already has world-generation authority";
            return false;
        }

        LodPipeline opened;
        try { opened = OpenPipeline(); }
        catch (Exception e)
        {
            refusal = "the server distant-terrain cache could not open: " + e.Message;
            return false;
        }
        if (!opened.Persisting || string.IsNullOrEmpty(opened.DbPath))
        {
            refusal = "the server distant-terrain cache is not persistent; no terrain was generated";
            return false;
        }
        if (!LodKeptColumnReleaser.TryCreate(sapi.WorldManager,
            out LodKeptColumnReleaser? releaser, out refusal) || releaser == null) return false;

        int remaining = Math.Max(0, plan.Count - state.DoneCount());
        if (!WorldGenDiskFits(sapi.WorldManager.CurrentWorldFilepath,
            opened.DbPath, remaining, out refusal)) return false;

        if (!worldGenAuthority.TryAcquire(EnumWorldGenAuthority.WorldGeneration,
            "/dlworldgen savegame generation", out refusal)) return false;

        // A new state's cache baseline cannot be known until OpenPipeline has selected
        // the exact world-keyed database.
        if (!resumed) state.CacheBytesAtStart = LodWorldGenJob.FileLength(opened.DbPath);
        try
        {
            EnsureColumnLoadedSubscription();
            worldGen = new LodWorldGenJob(sapi, Mod.Logger, opened, plan, state,
                LodWorldGenJob.StatePath(sapi), releaser, Config);
            worldGen.Start(resumed);
            if (sapi.WorldManager.CurrentGeneratingChunkCount >= Config.WorldGenQueueTarget)
            {
                Mod.Logger.Warning("/dlworldgen started while the engine already had {0} "
                    + "columns queued; it will wait at the named engine-queue gate.",
                    sapi.WorldManager.CurrentGeneratingChunkCount);
            }
            return true;
        }
        catch (Exception e)
        {
            worldGen?.Shutdown();
            worldGen = null;
            RemoveJobOnlyColumnLoadedSubscription();
            worldGenAuthority.Release(EnumWorldGenAuthority.WorldGeneration);
            refusal = e.Message;
            return false;
        }
    }

    string WorldGenStatusLine()
    {
        if (worldGen != null) return worldGen.Status;
        if (!worldReady)
            return "[Landscapes] The world is still starting.";

        var store = new LodWorldGenStateStore(LodWorldGenJob.StatePath(sapi));
        if (!store.TryLoad(out LodWorldGenState? state, out string reason))
            return "[Landscapes] An interrupted job state exists but cannot be read: " + reason;
        if (state != null)
            return $"[Landscapes] Interrupted world-generation job available: "
                + $"{state.DoneCount()}/{state.TotalColumns} durable columns around "
                + $"{Shown(state.CentreCx * GlobalConstants.ChunkSize, state.CentreCz * GlobalConstants.ChunkSize)}, "
                + $"radius {state.RadiusChunks} "
                + $"{state.Shape.ToString().ToLowerInvariant()}. Use /dlworldgen resume or stop.";
        return "[Landscapes] No savegame world-generation job has run. Use "
            + $"/dlworldgen start [radius] [circle|square] [here|spawn|coords] [x] [z]; "
            + $"default circle, radius {Config.WorldGenDefaultRadiusChunks}, "
            + $"max radius {Config.WorldGenMaxRadiusChunks}.";
    }

    /// <summary>Structured owning-thread snapshot for the Generate page.</summary>
    internal AssistWorldGenStatus WorldGenPageStatus(
        string callerKey, bool canControl, long requestId = 0,
        bool success = true, string? message = null)
    {
        bool available = Config.EnableCapture && Config.WorldGenerationEnabled && worldReady;
        var status = new AssistWorldGenStatus
        {
            RequestId = requestId,
            Success = success,
            Message = message ?? "",
            Available = available,
            CanControl = canControl,
            State = available ? EnumWorldGenRemoteState.Idle : EnumWorldGenRemoteState.Unavailable,
            MaxRadiusChunks = Config.WorldGenMaxRadiusChunks,
            DefaultRadiusChunks = Config.WorldGenDefaultRadiusChunks,
            QueueTarget = Config.WorldGenQueueTarget,
            MaxInFlight = Config.WorldGenMaxInFlight,
            Shape = LodWorldGenPlan.DefaultShape,
        };

        if (pendingWorldGens.TryGetValue(callerKey, out PendingWorldGen? pending))
        {
            if (Environment.TickCount64 > pending.ExpiresAtMs)
            {
                pendingWorldGens.Remove(callerKey);
            }
            else
            {
                status.State = EnumWorldGenRemoteState.Prepared;
                status.PendingConfirmation = true;
                status.TotalColumns = pending.Plan.Count;
                status.RadiusChunks = pending.RadiusChunks;
                status.Shape = pending.Shape;
                status.CentreCx = pending.CentreCx;
                status.CentreCz = pending.CentreCz;
                status.Preset = pending.Preset;
            }
        }

        if (ShouldReportWorldGenJob(
            worldGen != null, worldGen?.Done == true, status.PendingConfirmation))
        {
            LodWorldGenJob job = worldGen!;
            LodWorldGenProgress progress = job.Snapshot();
            status.State = job.Done
                ? job.Failures > 0
                    ? EnumWorldGenRemoteState.Interrupted
                    : EnumWorldGenRemoteState.Complete
                : job.Faulted ? EnumWorldGenRemoteState.Faulted
                : job.Paused ? EnumWorldGenRemoteState.Paused
                : EnumWorldGenRemoteState.Running;
            status.PendingConfirmation = false;
            status.DoneColumns = progress.DoneColumns;
            status.TotalColumns = progress.TotalColumns;
            status.ColumnsPerSecond = progress.ColumnsPerSecond;
            status.EtaSeconds = progress.EtaSeconds;
            status.SavegameBytes = progress.SavegameBytes;
            status.CacheBytes = progress.CacheBytes;
            status.Gate = progress.Gate;
            status.EngineQueue = progress.EngineQueue;
            status.QueueTarget = progress.QueueTarget;
            status.InFlight = progress.InFlight;
            status.Retries = progress.Retries;
            status.Failures = progress.Failures;
            status.RadiusChunks = job.State.RadiusChunks;
            status.Shape = job.State.Shape;
            status.CentreCx = job.State.CentreCx;
            status.CentreCz = job.State.CentreCz;
            status.Preset = job.State.Preset;
        }
        else if (status.State != EnumWorldGenRemoteState.Prepared)
        {
            var store = new LodWorldGenStateStore(LodWorldGenJob.StatePath(sapi));
            if (store.TryLoad(out LodWorldGenState? saved, out _) && saved != null)
            {
                status.State = EnumWorldGenRemoteState.Interrupted;
                status.DoneColumns = saved.DoneCount();
                status.TotalColumns = saved.TotalColumns;
                status.RadiusChunks = saved.RadiusChunks;
                status.Shape = saved.Shape;
                status.CentreCx = saved.CentreCx;
                status.CentreCz = saved.CentreCz;
                status.Preset = saved.Preset;
            }
        }

        if (status.Message.Length == 0)
        {
            status.Message = status.State == EnumWorldGenRemoteState.Prepared
                ? $"[Landscapes] Ready to generate {status.TotalColumns:N0} real columns "
                    + $"around {Shown(status.CentreCx * GlobalConstants.ChunkSize, status.CentreCz * GlobalConstants.ChunkSize)}. "
                    + "Confirm within two minutes."
                : WorldGenStatusLine();
        }
        return status;
    }

    /// <summary>
    /// An active job is authoritative. A finished job remains available for its final
    /// summary, but cannot hide a newer Prepare response and its Confirm button.
    /// </summary>
    internal static bool ShouldReportWorldGenJob(
        bool jobExists, bool jobDone, bool pendingConfirmation) =>
        jobExists && (!jobDone || !pendingConfirmation);

    void OfferInterruptedWorldGen()
    {
        var store = new LodWorldGenStateStore(LodWorldGenJob.StatePath(sapi));
        if (!store.Exists) return;
        Mod.Logger.Notification("{0}", WorldGenStatusLine());
    }

    static string WorldGenCallerKey(TextCommandCallingArgs args) =>
        args.Caller.Player?.PlayerUID ?? "console";

    static bool WorldGenDiskFits(string savegamePath, string cachePath, int remaining,
        out string reason)
    {
        long saveNeed = (long)remaining * LodWorldGenJob.EstimatedSavegameBytesPerColumn;
        long cacheNeed = (long)remaining * LodWorldGenJob.EstimatedCacheBytesPerColumn;
        try
        {
            string saveRoot = Path.GetPathRoot(Path.GetFullPath(savegamePath))!;
            string cacheRoot = Path.GetPathRoot(Path.GetFullPath(cachePath))!;
            if (string.Equals(saveRoot, cacheRoot, StringComparison.OrdinalIgnoreCase))
            {
                long free = new DriveInfo(saveRoot).AvailableFreeSpace;
                long need = saveNeed + cacheNeed;
                if (free < need)
                {
                    reason = $"the estimate needs {FormatWorldGenBytes(need)}, but {saveRoot} "
                        + $"has {FormatWorldGenBytes(free)} free";
                    return false;
                }
            }
            else
            {
                long saveFree = new DriveInfo(saveRoot).AvailableFreeSpace;
                long cacheFree = new DriveInfo(cacheRoot).AvailableFreeSpace;
                if (saveFree < saveNeed || cacheFree < cacheNeed)
                {
                    reason = "the savegame/cache drive does not have the estimated free space "
                        + $"({FormatWorldGenBytes(saveNeed)} savegame, "
                        + $"{FormatWorldGenBytes(cacheNeed)} cache)";
                    return false;
                }
            }
            reason = "";
            return true;
        }
        catch (Exception e)
        {
            reason = "free disk space could not be checked: " + e.Message;
            return false;
        }
    }

    static string FormatWorldGenBytes(long bytes) => string.Format(
        System.Globalization.CultureInfo.InvariantCulture,
        bytes >= 1024L * 1024 * 1024 ? "{0:0.0} GiB" : "{0:0} MiB",
        bytes >= 1024L * 1024 * 1024
            ? bytes / (1024.0 * 1024 * 1024)
            : bytes / (1024.0 * 1024));

    static string FormatWorldGenDuration(long seconds)
    {
        if (seconds < 120) return seconds + " seconds";
        if (seconds < 7200) return (seconds + 30) / 60 + " minutes";
        return string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{0:0.0} hours", seconds / 3600.0);
    }

    /// <summary>
    /// Which block-entity classes the savegame fingerprint must keep watching, asked of the
    /// game's own registry rather than named here.
    ///
    /// The capture reads two kinds of block entity: a chiselled block, whose materials
    /// stand in for a block that has no colour of its own (<see cref="LodChiselStandIn"/>), and
    /// a fruit tree's foliage, whose state picks its look (<see cref="LodSavegameScan.FingerprintWatches"/>).
    /// Every registered block names the entity class it carries, so a mod's own microblock
    /// subclass is found the same way vanilla's two are - hard-coding "MicroBlock" would drop
    /// it from the fingerprint silently, and its chiselled structures would then stop being
    /// recaptured when someone rebuilt them.
    /// </summary>
    HashSet<string> CaptureBlockEntityClasses()
    {
        var classes = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (Block block in sapi.World.Blocks)
            {
                string? code = block?.EntityClass;
                if (string.IsNullOrEmpty(code) || classes.Contains(code)) continue;
                Type? type = sapi.ClassRegistry.GetBlockEntity(code);
                if (type != null && LodSavegameScan.FingerprintWatches(type))
                {
                    classes.Add(code);
                }
            }
        }
        catch (Exception e)
        {
            // An empty set means "fingerprint every block entity", which is what every build
            // before this one did. Losing the reduction is a cost; losing chisels is a defect.
            Mod.Logger.Warning(
                "[Landscapes] Could not ask which block entities are chiselled blocks "
                + "({0}); the savegame fingerprint keeps watching all of them.", e.Message);
            return new HashSet<string>(StringComparer.Ordinal);
        }
        return classes;
    }

    void OnChunkColumnLoaded(Vec2i chunkCoord, IWorldChunk[] chunks)
    {
        // Live from here on, whatever happens next; QueueColumn below touches it too, but the
        // load itself is what makes the savegame's copy unreliable (plan phase 3).
        if (pipeline?.TrackLiveOwnership == true) pipeline.LiveOwnership.Touch(chunkCoord.X, chunkCoord.Y);
        sweep?.ObserveLoadedColumn(chunkCoord.X, chunkCoord.Y);
        worldGen?.ObserveLoaded(chunkCoord.X, chunkCoord.Y);
        pipeline?.QueueColumn(chunkCoord.X, chunkCoord.Y); // Vec2i.Y is the Z chunk coord
    }

    void EnsureColumnLoadedSubscription()
    {
        if (columnLoadedSubscribed) return;
        sapi.Event.ChunkColumnLoaded += OnChunkColumnLoaded;
        columnLoadedSubscribed = true;
    }

    void RemoveJobOnlyColumnLoadedSubscription()
    {
        if (!columnLoadedSubscribed || captureDrivenByLoads) return;
        sapi.Event.ChunkColumnLoaded -= OnChunkColumnLoaded;
        columnLoadedSubscribed = false;
    }

    /// <summary>
    /// Vanilla snow commits mark the chunks they changed dirty. Capturing that event gives
    /// loaded terrain an exact, immediate path; the regional scheduler is only responsible
    /// for dormant savegame columns. QueueColumn coalesces the vertical chunks in a column.
    /// </summary>
    void OnChunkDirty(Vec3i chunkCoord, IWorldChunk chunk, EnumChunkDirtyReason reason)
    {
        pipeline?.QueueColumn(chunkCoord.X, chunkCoord.Z);
    }

    /// <summary>
    /// Player edits: the column has to be re-captured or the cache keeps showing terrain
    /// that is no longer there. ChunkColumnLoaded does not fire again for a live column.
    /// </summary>
    void QueueAt(BlockPos? pos)
    {
        if (pos == null) return;
        pipeline!.QueueColumn(pos.X / GlobalConstants.ChunkSize, pos.Z / GlobalConstants.ChunkSize);
    }

    /// <summary>
    /// Flush with the world save rather than only at shutdown: a server that is killed
    /// rather than stopped cleanly would otherwise lose everything since it started.
    /// </summary>
    void OnGameWorldSave()
    {
        worldGen?.Checkpoint();
        if (pipeline?.Active == true) TickPipeline();
        // Fires BEFORE the engine writes (plan section 4.1.4), which is exactly what the
        // sweep needs to know: the columns it captured since the last save are about to be
        // written, and their claims should be taken from the file once they have been.
        sweep?.NoteWorldSave();
    }

    // ---- /dlchunkrest: the game's chunk thread rests when it has nothing to do ----

    void RegisterChunkRestCommand()
    {
        sapi.ChatCommands.Create("dlchunkrest")
            .WithDescription(
                "Whether the game's chunk thread sleeps, as its other threads do, after a pass over "
                + "its queue that found nothing to do. on or off for this session; no argument shows "
                + "its state.")
            .RequiresPrivilege(Privilege.controlserver)
            .WithArgs(sapi.ChatCommands.Parsers.OptionalWord("on|off"))
            .HandleWith(OnChunkRestCommand);
    }

    TextCommandResult OnChunkRestCommand(TextCommandCallingArgs args)
    {
        string input = Convert.ToString(args.Parsers[0].GetValue())?.Trim() ?? "";
        if (input.Length == 0)
        {
            if (!ChunkThreadRest.Installed)
            {
                return TextCommandResult.Success("[Landscapes] The chunk thread rest is not installed: "
                    + (ChunkThreadRest.NotInstalledReason ?? "this server has not started it") + ".");
            }
            return TextCommandResult.Success(
                $"[Landscapes] Chunk thread rest is {(ChunkThreadRest.Resting ? "on" : "off")}. "
                + "Each minute's hitch report shows it on its server-work line.");
        }
        bool? on = input.Equals("on", StringComparison.OrdinalIgnoreCase) ? true
            : input.Equals("off", StringComparison.OrdinalIgnoreCase) ? false : null;
        if (on == null)
        {
            return TextCommandResult.Error("[Landscapes] Usage: /dlchunkrest [on|off]");
        }
        string reply = ChunkThreadRest.SetResting(on.Value, args.Caller.Player?.PlayerName ?? "the console");
        return ChunkThreadRest.Installed ? TextCommandResult.Success(reply) : TextCommandResult.Error(reply);
    }

    // ---- /dlrefresh: recapture existing terrain without generating missing columns ----

    const int RefreshDefaultRadiusChunks = 32;
    const int RefreshMaxRadiusChunks = 128;

    void RegisterRefreshCommand()
    {
        sapi.ChatCommands.Create("dlrefresh")
            .WithDescription(
                "Reload and recapture existing Doden's Landscapes LOD terrain around you. "
                + "Missing vanilla terrain is never generated. Use a radius, status, or stop.")
            .RequiresPrivilege(Privilege.controlserver)
            .WithArgs(sapi.ChatCommands.Parsers.OptionalWord("radius|status|stop"))
            .HandleWith(OnRefreshCommand);
    }

    TextCommandResult OnRefreshCommand(TextCommandCallingArgs args)
    {
        string input = Convert.ToString(args.Parsers[0].GetValue())?.Trim() ?? "";
        if (input.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            return TextCommandResult.Success(RefreshStatusLine());
        }
        if (input.Equals("stop", StringComparison.OrdinalIgnoreCase))
        {
            if (refresh is not { Done: false })
                return TextCommandResult.Success("[Landscapes] No refresh is running.");

            refresh.Cancel();
            return TextCommandResult.Success(
                "[Landscapes] Existing-terrain refresh stopping. Already requested "
                + "loads may still complete and be captured.");
        }

        int radius = RefreshDefaultRadiusChunks;
        if (input.Length > 0
            && (!int.TryParse(input, out radius) || radius < 0 || radius > RefreshMaxRadiusChunks))
        {
            return TextCommandResult.Error(
                $"[Landscapes] Usage: /dlrefresh [radius 0-{RefreshMaxRadiusChunks}], "
                + "/dlrefresh status, or /dlrefresh stop.");
        }

        return StartRefresh(args, radius);
    }

    string RefreshStatusLine() => refresh != null
        ? "[Landscapes] " + refresh.Status
        : "[Landscapes] No refresh has run. /dlrefresh [radius] - default "
          + $"{RefreshDefaultRadiusChunks} chunks, max {RefreshMaxRadiusChunks}.";

    TextCommandResult StartRefresh(TextCommandCallingArgs args, int radius)
    {
        if (!Config.EnableCapture)
        {
            return TextCommandResult.Error(
                "[Landscapes] Server LOD capture is switched off (EnableCapture in "
                + $"ModConfig/{ConfigFile}), so there is nothing to refresh into.");
        }
        if (!worldReady)
        {
            return TextCommandResult.Error("[Landscapes] The world still starts up. Try again shortly.");
        }
        if (refresh is { Done: false })
        {
            return TextCommandResult.Error(
                $"[Landscapes] A refresh started by {refresh.StartedBy} is already going: "
                + refresh.Status + ". Use /dlrefresh stop first.");
        }
        if (generate is { Done: false })
        {
            return TextCommandResult.Error(
                "[Landscapes] /dlgen is already running. Let it finish or stop it before "
                + "starting a refresh, so both area walkers do not compete.");
        }
        if (worldGen is { Done: false })
        {
            return TextCommandResult.Error(
                "[Landscapes] /dlworldgen is already active. Let it finish or stop it "
                + "before starting a refresh, so both area walkers do not compete.");
        }

        var pos = args.Caller.Pos;
        double bx = pos?.X ?? sapi.World.DefaultSpawnPosition.X;
        double bz = pos?.Z ?? sapi.World.DefaultSpawnPosition.Z;
        bool fromSpawn = pos == null;
        int cs = GlobalConstants.ChunkSize;
        string startedBy = args.Caller.Player?.PlayerName ?? "the console";

        refresh = new LodPlayerPregen(sapi, Mod.Logger, OpenPipeline(),
            (int)bx / cs, (int)bz / cs, radius, Config, startedBy,
            Config.SweepColumnsPerSecond, LodPlayerPregen.EnumPurpose.RefreshExisting)
        {
            TrackPhaseAllocations = allocationTelemetryEnabled,
        };
        refresh.Start();

        int columns = LodPlayerPregen.ColumnsFor(radius);
        int seconds = Math.Max(1, LodPlayerPregen.EstimateSeconds(columns, Config.SweepColumnsPerSecond));
        string time = seconds >= 120 ? seconds / 60 + " minutes" : seconds + " seconds";
        return TextCommandResult.Success(
            $"[Landscapes] Refreshing existing LOD around {(fromSpawn ? "spawn " : "")}{(int)bx},{(int)bz} "
            + $"out to {radius} chunks ({radius * cs} blocks): examining {columns} columns, "
            + $"roughly {time} if they all exist and the server keeps up. Only safe columns "
            + "already present in the vanilla save are loaded and recaptured; missing terrain "
            + "is never generated. Updated LOD becomes visible after capture, persistence, and "
            + "the next server refresh offer. /dlrefresh status shows progress; /dlrefresh stop cancels.");
    }

    /// <summary>Checks only: observes each capture forwarded to <see cref="LodWorldGenJob.ObserveCaptured"/>.</summary>
    internal Action<int, int>? ObserveWorldGenCapturedForChecks;

    void OnPipelineColumnCaptured(int cx, int cz)
    {
        if (inPausedTick) deferredWorldGenCaptures.Enqueue((cx, cz));
        else ObserveWorldGenCaptured(cx, cz);
    }

    void ObserveWorldGenCaptured(int cx, int cz)
    {
        worldGen?.ObserveCaptured(cx, cz);
        ObserveWorldGenCapturedForChecks?.Invoke(cx, cz);
    }

    void DrainDeferredWorldGenCaptures()
    {
        while (deferredWorldGenCaptures.TryDequeue(out var deferredCapture))
            ObserveWorldGenCaptured(deferredCapture.Cx, deferredCapture.Cz);
    }

    void TickPipeline()
    {
        DrainDeferredWorldGenCaptures();
        long now = Environment.TickCount64;
        if (lastPipelineTickMs != 0 && now - lastPipelineTickMs > 250)
            overloadedUntilMs = now + 1000;
        lastPipelineTickMs = now;
        if (now >= nextPlayerPosMs && sweep is { ImportActive: true })
        {
            nextPlayerPosMs = now + 1_000;
            RememberPlayerPosition();
        }

        LodPhaseStart phaseStart = LodPhaseCost.Start(allocationTelemetryEnabled);
        // Before the pipeline ticks, so results the import collects publish in the same tick,
        // after the live ones (LodPipeline.AfterCaptureApply).
        directImport?.Tick();
        pipeline!.Tick();
        // A server draws nothing, so a clean, durable section is only a disk read away: keep RAM
        // bounded rather than holding every section an import or a long session ever touched.
        pipeline.EvictCleanToBudget(Config.ServerResidentSectionMiB * 1024L * 1024, 64,
            key => sweep?.HoldsSection(key) == true || worldGen?.HoldsSection(key) == true);
        pipelineTickCost.Add(phaseStart);

        worldGen?.Tick(now < overloadedUntilMs);
        RefreshWorldGenAuthority();

        if (HasActiveCacheWork() || BackgroundSweepWorkAdvanced())
        {
            if (now < nextActiveWorkStatusLogMs) return;
            Mod.Logger.Detail("{0}", CacheWorkStatusLine);
            // The sweep's own numbers belong here rather than behind the allocation
            // telemetry switch. The owner cannot copy text out of game chat, so anything
            // needed to answer "what was the mod doing while that happened?" has to reach
            // the log by default. This is one line a minute and only while work is running;
            // the p95/p99 phase dump stays development-only.
            //
            // Including after the sweep finishes, while its audit or snow refresh are still
            // moving: those two only begin at that moment, and printing nothing from there on
            // is how both ran unobserved on the owner's world.
            if (sweep != null) Mod.Logger.Detail("  {0}", sweep.Status);
            lastBackgroundSweepSignature = sweep?.BackgroundWorkSignature ?? 0;
            nextActiveWorkStatusLogMs = now + ActiveWorkStatusLogIntervalMs;
        }
        else
        {
            // A later job gets a full minute before its first coarse progress line.
            nextActiveWorkStatusLogMs = now + ActiveWorkStatusLogIntervalMs;
        }
    }

    void RememberPlayerPosition()
    {
        foreach (IPlayer player in sapi.World.AllOnlinePlayers)
        {
            if (player.Entity == null) continue;
            lastPlayerX = player.Entity.Pos.X;
            lastPlayerZ = player.Entity.Pos.Z;
            hasLastPlayerPos = true;
            return;
        }
    }

    /// <summary>
    /// One step of the direct import while singleplayer is paused (<see cref="PausedDirectImportPump"/>,
    /// server main thread). Only the import's own work: collect and dispatch savegame reads, admit
    /// dormant columns, publish and persist them, keep RAM bounded. No live capture is scheduled,
    /// no column is loaded, and no other job ticks. Every <see cref="ImportStatusIntervalMs"/> the
    /// client is handed a progress snapshot, which network messages cannot carry while paused.
    /// </summary>
    void TickPausedDirectImport()
    {
        if (pipeline == null || sweep == null || directImport is not { Accepting: true } import) return;

        inPausedTick = true;
        try
        {
            import.Tick();
            sweep.StepPausedDirectImport();
            pipeline.Tick(scheduleLiveCaptures: false, budgets: LodPipelineTickBudgets.ServerPaused);
            pipeline.EvictCleanToBudget(Config.ServerResidentSectionMiB * 1024L * 1024, 64,
                key => sweep?.HoldsSection(key) == true || worldGen?.HoldsSection(key) == true);
        }
        finally
        {
            inPausedTick = false;
        }

        long now = Environment.TickCount64;
        if (now < nextPausedStatusMs || !sweep.ImportActive) return;
        nextPausedStatusMs = now + ImportStatusIntervalMs;
        (int spawnCx, int spawnCz) = sweep.SpawnChunk;
        double x = hasLastPlayerPos ? lastPlayerX : spawnCx * (double)GlobalConstants.ChunkSize;
        double z = hasLastPlayerPos ? lastPlayerZ : spawnCz * (double)GlobalConstants.ChunkSize;
        LodSingleplayerPauseBridge.PublishPausedImportStatus(new AssistImportStatus
        {
            Active = true,
            Finished = false,
            BandBlocks = LodImportStatusBands.BandBlocks,
            PendingByBand = sweep.ImportHistogram(x, z),
            ColumnsPerSecond = sweep.ImportColumnsPerSecond,
            PendingTotal = sweep.ImportPending,
        });
    }

    /// <summary>
    /// True when the finished sweep's background arms have moved since the last status line.
    ///
    /// Deliberately a change test rather than "the audit is enabled": a world sitting idle
    /// with nothing to re-read should stay quiet, while a world where the audit is re-reading
    /// or the snow refresh is recapturing says so once a minute.
    /// </summary>
    bool BackgroundSweepWorkAdvanced() =>
        sweep is { Done: true } && sweep.BackgroundWorkSignature != lastBackgroundSweepSignature;

    bool HasActiveCacheWork() =>
        sweep is { Done: false }
        || pregen is { Done: false }
        || generate is { Done: false }
        || refresh is { Done: false }
        || worldGen is { Done: false };

    /// <summary>
    /// True while an explicit or bounded job holds the world-generation authority. Automatic
    /// producers read this and yield; they never acquire it (settled decision 39).
    /// </summary>
    public bool GenerationAuthorityBusy
    {
        get
        {
            RefreshWorldGenAuthority();
            return worldGenAuthority.Current != EnumWorldGenAuthority.None;
        }
    }

    /// <summary>The named authority, so automatic producers can prove they yield to every owner.</summary>
    public EnumWorldGenAuthority GenerationAuthority
    {
        get
        {
            RefreshWorldGenAuthority();
            return worldGenAuthority.Current;
        }
    }

    /// <summary>
    /// Shared pressure gates for automatic preview producers. No job-specific pause, fault, or
    /// kept-column count is invented here; the common server, capture, save, and engine gates are
    /// the ones an independent producer can truthfully observe.
    /// </summary>
    public EnumWorldGenGate AutomaticGenerationGate => pipeline == null
        ? EnumWorldGenGate.None
        : LodWorldGenGates.Select(paused: false, faulted: false,
            serverOverloaded: Environment.TickCount64 < overloadedUntilMs,
            pipeline.CaptureBacklogFull, pipeline.DirtySections,
            Config.WorldGenDirtySectionLimit, pipeline.OldestDirtyAgeMs,
            Config.WorldGenOldestDirtySeconds * 1000L,
            sapi.WorldManager.CurrentGeneratingChunkCount, Config.WorldGenQueueTarget,
            inFlight: 0, maxInFlight: int.MaxValue);

    void RefreshWorldGenAuthority()
    {
        if (pregen is { Done: true })
            worldGenAuthority.Release(EnumWorldGenAuthority.StartupPregen);
        if (generate is { Done: true })
            worldGenAuthority.Release(EnumWorldGenAuthority.TransientGeneration);
        if (worldGen is { Done: true })
        {
            worldGenAuthority.Release(EnumWorldGenAuthority.WorldGeneration);
            RemoveJobOnlyColumnLoadedSubscription();
        }
    }

    void LogStats()
    {
        if (pipeline == null) return;

        Mod.Logger.Notification(
            "Server stats: pipeline tick p95/p99/max {0:0}/{1:0}/{2:0}us over {3} ticks; "
            + "hitches >=25/50/100ms {4}/{5}/{6}",
            pipelineTickCost.P95Us, pipelineTickCost.P99Us, pipelineTickCost.MaxUs,
            pipelineTickCost.Calls, pipelineTickCost.Over25Ms, pipelineTickCost.Over50Ms,
            pipelineTickCost.Over100Ms);

        Mod.Logger.Notification(
            "  server pipeline p95/p99/max us: foreign {0:0}/{1:0}/{2:0} | load {3:0}/{4:0}/{5:0} | "
            + "capture schedule {6:0}/{7:0}/{8:0} | capture apply {9:0}/{10:0}/{11:0} | "
            + "mip apply {12:0}/{13:0}/{14:0} | mip schedule {15:0}/{16:0}/{17:0} | "
            + "save {18:0}/{19:0}/{20:0}",
            pipeline.ForeignInstallCost.P95Us, pipeline.ForeignInstallCost.P99Us, pipeline.ForeignInstallCost.MaxUs,
            pipeline.LoadInstallCost.P95Us, pipeline.LoadInstallCost.P99Us, pipeline.LoadInstallCost.MaxUs,
            pipeline.CaptureScheduleCost.P95Us, pipeline.CaptureScheduleCost.P99Us, pipeline.CaptureScheduleCost.MaxUs,
            pipeline.CaptureApplyCost.P95Us, pipeline.CaptureApplyCost.P99Us, pipeline.CaptureApplyCost.MaxUs,
            pipeline.MipApplyCost.P95Us, pipeline.MipApplyCost.P99Us, pipeline.MipApplyCost.MaxUs,
            pipeline.MipScheduleCost.P95Us, pipeline.MipScheduleCost.P99Us, pipeline.MipScheduleCost.MaxUs,
            pipeline.SaveSnapshotCost.P95Us, pipeline.SaveSnapshotCost.P99Us, pipeline.SaveSnapshotCost.MaxUs);

        LogSweepStats("sweep", sweep);
        LogGenerationStats("startup generation", pregen);
        LogGenerationStats("command generation", generate);
        LogGenerationStats("command refresh", refresh);

        ChunkThreadRest.Counts chunkRestNow = ChunkThreadRest.Read();
        long statsNow = System.Diagnostics.Stopwatch.GetTimestamp();
        if (chunkRestStatsAt != 0)
        {
            Mod.Logger.Notification("  {0}", ChunkThreadRest.Describe(chunkRestAtLastStats, chunkRestNow,
                System.Diagnostics.Stopwatch.GetElapsedTime(chunkRestStatsAt, statsNow).TotalSeconds));
        }
        chunkRestAtLastStats = chunkRestNow;
        chunkRestStatsAt = statsNow;

        Mod.Logger.Notification(
            "  server allocation interval MiB/max KiB: pipeline tick {0:0.00}/{1:0.0}",
            pipelineTickCost.AllocatedBytes / (1024.0 * 1024.0),
            pipelineTickCost.MaxAllocatedBytes / 1024.0);

        Mod.Logger.Notification(
            "  server pipeline allocation interval MiB/max KiB: foreign {0:0.00}/{1:0.0} | "
            + "load {2:0.00}/{3:0.0} | capture schedule {4:0.00}/{5:0.0} | capture apply "
            + "{6:0.00}/{7:0.0} | mip apply {8:0.00}/{9:0.0} | mip schedule "
            + "{10:0.00}/{11:0.0} | save {12:0.00}/{13:0.0}",
            MiB(pipeline.ForeignInstallCost.AllocatedBytes), KiB(pipeline.ForeignInstallCost.MaxAllocatedBytes),
            MiB(pipeline.LoadInstallCost.AllocatedBytes), KiB(pipeline.LoadInstallCost.MaxAllocatedBytes),
            MiB(pipeline.CaptureScheduleCost.AllocatedBytes), KiB(pipeline.CaptureScheduleCost.MaxAllocatedBytes),
            MiB(pipeline.CaptureApplyCost.AllocatedBytes), KiB(pipeline.CaptureApplyCost.MaxAllocatedBytes),
            MiB(pipeline.MipApplyCost.AllocatedBytes), KiB(pipeline.MipApplyCost.MaxAllocatedBytes),
            MiB(pipeline.MipScheduleCost.AllocatedBytes), KiB(pipeline.MipScheduleCost.MaxAllocatedBytes),
            MiB(pipeline.SaveSnapshotCost.AllocatedBytes), KiB(pipeline.SaveSnapshotCost.MaxAllocatedBytes));

        pipelineTickCost.Reset();
        pipeline.ResetPhaseCosts();
        sweep?.ResetPhaseCosts();
        pregen?.ResetPhaseCosts();
        generate?.ResetPhaseCosts();
        refresh?.ResetPhaseCosts();
    }

    void LogSweepStats(string label, LodSavegameSweep? work)
    {
        if (work == null || work.ProbeIssueCost.Calls + work.ProbePublishCost.Calls
            + work.LoadIssueCost.Calls + work.RefreshIssueCost.Calls == 0) return;

        Mod.Logger.Notification(
            "  {0} p95/p99/max us: probe issue {1:0}/{2:0}/{3:0} | probe publish "
            + "{4:0}/{5:0}/{6:0} | load issue {7:0}/{8:0}/{9:0} | refresh issue "
            + "{10:0}/{11:0}/{12:0} | load holds player {13} ({16} loaded at the floor), "
            + "engine {14}, engine peak {15} | {17} loaded, {18} already captured, {19} "
            + "fingerprinted, existence from {20} | audit {21} re-read, {22} mismatched, "
            + "{23} passes",
            label,
            work.ProbeIssueCost.P95Us, work.ProbeIssueCost.P99Us, work.ProbeIssueCost.MaxUs,
            work.ProbePublishCost.P95Us, work.ProbePublishCost.P99Us, work.ProbePublishCost.MaxUs,
            work.LoadIssueCost.P95Us, work.LoadIssueCost.P99Us, work.LoadIssueCost.MaxUs,
            work.RefreshIssueCost.P95Us, work.RefreshIssueCost.P99Us, work.RefreshIssueCost.MaxUs,
            work.PlayerActivityYieldTicks, work.EnginePressureYieldTicks,
            work.LoadEngineQueuePeak, work.PlayerHoldFloorLoads,
            work.Loaded, work.SkippedUnchanged, work.FingerprintsRecorded,
            work.AwaitingSavegameIndex ? "the savegame, still reading"
                : work.UsedSavegameIndex ? "the savegame" : "engine probes",
            work.AuditsRequested, work.AuditMismatches, work.AuditPasses);

        Mod.Logger.Notification(
            "  {0} allocation interval MiB/max KiB: probe issue {1:0.00}/{2:0.0} | "
            + "probe publish {3:0.00}/{4:0.0} | load issue {5:0.00}/{6:0.0} | "
            + "refresh issue {7:0.00}/{8:0.0}",
            label,
            MiB(work.ProbeIssueCost.AllocatedBytes), KiB(work.ProbeIssueCost.MaxAllocatedBytes),
            MiB(work.ProbePublishCost.AllocatedBytes), KiB(work.ProbePublishCost.MaxAllocatedBytes),
            MiB(work.LoadIssueCost.AllocatedBytes), KiB(work.LoadIssueCost.MaxAllocatedBytes),
            MiB(work.RefreshIssueCost.AllocatedBytes), KiB(work.RefreshIssueCost.MaxAllocatedBytes));
    }

    void LogGenerationStats(string label, LodPlayerPregen? work)
    {
        if (work == null || work.ProbeIssueCost.Calls + work.ProbePublishCost.Calls
            + work.WorkIssueCost.Calls == 0) return;

        Mod.Logger.Notification(
            "  {0} p95/p99/max us: probe issue {1:0}/{2:0}/{3:0} | probe publish "
            + "{4:0}/{5:0}/{6:0} | work issue {7:0}/{8:0}/{9:0}",
            label,
            work.ProbeIssueCost.P95Us, work.ProbeIssueCost.P99Us, work.ProbeIssueCost.MaxUs,
            work.ProbePublishCost.P95Us, work.ProbePublishCost.P99Us, work.ProbePublishCost.MaxUs,
            work.WorkIssueCost.P95Us, work.WorkIssueCost.P99Us, work.WorkIssueCost.MaxUs);

        Mod.Logger.Notification(
            "  {0} allocation interval MiB/max KiB: probe issue {1:0.00}/{2:0.0} | "
            + "probe publish {3:0.00}/{4:0.0} | work issue {5:0.00}/{6:0.0}",
            label,
            MiB(work.ProbeIssueCost.AllocatedBytes), KiB(work.ProbeIssueCost.MaxAllocatedBytes),
            MiB(work.ProbePublishCost.AllocatedBytes), KiB(work.ProbePublishCost.MaxAllocatedBytes),
            MiB(work.WorkIssueCost.AllocatedBytes), KiB(work.WorkIssueCost.MaxAllocatedBytes));
    }

    static double MiB(long bytes) => bytes / (1024.0 * 1024.0);
    static double KiB(long bytes) => bytes / 1024.0;

    public override void Dispose()
    {
        // First: no paused step may run against what is torn down below.
        PausedDirectImportPump.Uninstall();
        var logger = Mod?.Logger;
        if (sweep != null && logger != null)
            logger.Detail("Shutdown sweep status: {0}", sweep.Status);
        LodSingleplayerPauseBridge.PublishPausedImportStatus(null);
        deferredWorldGenCaptures.Clear();
        // Before the pipeline closes, or a peek landing during shutdown would enqueue a
        // capture into a closed pipeline. CaptureColumn also refuses once Active drops,
        // as the second layer of the same guard.
        generate?.Cancel();
        refresh?.Cancel();
        sweep?.Stop();
        // Interrupts its reader and joins its worker before the pipeline closes; published
        // columns' rows and claims are flushed by Close below, nothing unpublished survives.
        directImport?.Dispose();
        directImport = null;
        if (pipeline != null)
        {
            pipeline.AfterCaptureApply = null;
            pipeline.DirectClaimsCommitted = null;
            pipeline.DirectClaimInvalidated = null;
        }
        savegameIndex?.Dispose();
        savegameIndex = null;
        worldGen?.Shutdown();

        if (sapi != null)
        {
            if (columnLoadedSubscribed) sapi.Event.ChunkColumnLoaded -= OnChunkColumnLoaded;
            sapi.Event.ChunkDirty -= OnChunkDirty;
            sapi.Event.GameWorldSave -= OnGameWorldSave;
            sapi.Event.UnregisterGameTickListener(tickListenerId);
            if (statsRegistered) sapi.Event.UnregisterGameTickListener(statsListenerId);
        }
        pipeline?.Close();
        pipeline?.Dispose();
        pipeline = null;
        pendingWorldGens.Clear();
        ChunkThreadRest.Uninstall();
        if (Mod != null) FruitTreeStateWatch.Uninstall(Mod.Logger);
        else FruitTreeStateWatch.Uninstall();
    }
}
