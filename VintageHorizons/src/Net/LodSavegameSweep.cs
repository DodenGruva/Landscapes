using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace VintageHorizons.Net;

/// <summary>
/// Builds the LOD cache from terrain the world already has, by loading chunk columns that
/// were generated in some earlier session.
///
/// This is the cheap half of pre-generation and the one worth having on by default. A
/// savegame accumulates terrain for as long as anyone plays, while the LOD cache only ever
/// saw the fraction that happened to stream past a player running this mod - measured on a
/// test world at 12,632 generated columns against 620 captured sections, and a world played
/// for weeks skews far harder than that. All of it is already on disk, already paid for.
///
/// The distinction from pre-generation (<see cref="LodPlayerPregen"/>) is the whole
/// point: that creates terrain nobody has visited, and reveals places no player has
/// been. Sweeping creates nothing. It indexes what exists, so it is safe to default on
/// where pre-generation is not.
///
/// Keeping that promise takes more than checking the target column, which is what the first
/// version did and why this does two passes now. Loading a column whose surroundings are
/// absent makes the engine generate them, because worldgen runs in passes and finishing one
/// column requires its neighbours to have reached an earlier pass - which requires theirs.
/// A one-pass sweep of 8,464 existing columns added 1,460 brand new ones to the savegame.
/// Sweeping the same world with a radius that fell entirely inside generated terrain added
/// exactly zero, which is what identified the cause as the frontier rather than the loads.
///
/// So: probe everything first, then load only columns whose whole neighbourhood is already
/// on disk. The cost is a border of real terrain going uncaptured, which for any world worth
/// sweeping is a rounding error against not generating anything at all.
/// </summary>
public class LodSavegameSweep
{
    readonly ICoreServerAPI sapi;
    readonly ILogger logger;
    readonly int perSecond;
    readonly int refreshPerSecond;
    readonly Action<int, int> queueColumn;
    readonly WeatherSystemBase? weather;
    readonly int chunksPerRegion;
    readonly bool snowAccumulationEnabled;

    /// <summary>
    /// Probes outstanding with the engine. Bounded because the spiral would otherwise queue
    /// every position on the first tick - 66k callbacks for the default radius, all landing
    /// before anything useful had happened.
    /// </summary>
    const int MaxProbesInFlight = 256;
    const int MaxProbeIssuesPerTick = 16;
    const int MaxSnowSnapshotsPerPoll = 480;
    const int MaxCanarySafetyChecksPerTick = 64;
    const int MaxRefreshDiscardsPerTick = 64;
    const double SnowCalendarJumpHours = 12.0;
    const double TickWorkBudgetMs = 1.0;
    const long SnowPollIntervalMs = 30_000;

    /// <summary>Which positions hold generated terrain, and the safety rule over them.</summary>
    LodColumnMap exists = new();
    LodColumnMap? finished;
    LodColumnMap? capturedWhileIndexing;

    bool IsPassFinished(int cx, int cz) => finished == null || finished.Contains(cx, cz);

    /// <summary>Which columns may be skipped, and when a capture has earned its fingerprint.</summary>
    readonly LodCaptureLedger ledger;

    /// <summary>The audit's rotation over the claims this cache makes, and where it is.</summary>
    readonly LodTickAllowance auditAllowance = new();
    readonly List<LodAuditedColumn> auditScratch = new();
    readonly List<long> auditRequestScratch = new();
    List<long> auditOrder = new();
    int auditCursor;
    readonly LodTickAllowance loadAllowance = new();
    readonly LodTickAllowance refreshAllowance = new();
    readonly LodTickAllowance floorAllowance = new();
    readonly LodPlayerTerrainActivity playerTerrainActivity = new();
    readonly LodSnowRefreshScheduler snowRefresh = new();
    readonly LodSnowActivityTracker snowActivity = new();
    readonly Queue<long> weatherPollQueue = new();
    readonly HashSet<long> weatherPollPending = new();
    readonly List<SnowAccumSnapshot> snapshotScratch = new();

    /// <summary>Owning-thread sweep costs since the last server telemetry report.</summary>
    public LodPhaseCost ProbeIssueCost, ProbePublishCost, LoadIssueCost, RefreshIssueCost;

    /// <summary>Allocation sampling is opt-in; elapsed timing remains always active.</summary>
    public bool TrackPhaseAllocations { get; set; }

    int probeIndex;
    int probesInFlight;
    int reported;
    int otherGenerationQueuePeak;
    long nextSnowPollMs;
    double lastSnowCalendarHours = double.NaN;
    bool canaryWakeDue;
    long listenerId;
    bool listenerRegistered;
    bool active;
    bool verifying;
    bool issuedSweepLoad;

    int spawnCx;
    int spawnCz;
    internal (int Cx, int Cz) SpawnChunk => (spawnCx, spawnCz);

    /// <summary>Every explored column, nearest a player first. See <see cref="LodSweepOrder"/>.</summary>
    readonly LodSweepOrder loadOrder = new();
    long nextResortCheckMs;
    bool needsUnpausedResort;

    /// <summary>How often the load pass asks whether the players have moved enough to re-sort.</summary>
    const long ResortCheckMs = 5_000;

    /// <summary>
    /// How far a player must be from every position the order was sorted for before it is
    /// sorted again. Eight chunks is 256 blocks: much less and a walking player would keep a
    /// sort running all the time, for an order that barely changes.
    /// </summary>
    const int ResortMoveChunks = 8;

    /// <summary>Frontier columns the load pass skipped; the absence check samples beside them.</summary>
    readonly List<long> frontierSeen = new();

    /// <summary>What is still to import, by area, for each player's import status.</summary>
    readonly LodImportTally importTally = new();
    readonly LodRateMeter importRate = new();

    /// <summary>
    /// The one clock every <see cref="importRate"/> sample is taken on. Monotonic, not the game's
    /// elapsed time, which stands still while singleplayer is paused and would mix with the pause
    /// pump's samples.
    /// </summary>
    readonly Func<long> monotonicClock;

    /// <summary>
    /// Imports that finished, counted once each: a durable capture of a column that was pending
    /// (or, with no store to ask, a load submitted). This is what the pace is measured over.
    /// </summary>
    long importCompleted;

    /// <summary>
    /// True when a submitted load can be followed to a durable row. Without it (no store, or no
    /// fingerprint hooks) the sweep cannot learn a column completed, so a load counts as done
    /// when it is submitted; otherwise progress would never finish.
    /// </summary>
    bool TracksCompletion => columnDurable != null && rememberFingerprint != null;

    /// <summary>True while the load pass is importing: after its first order, until it finishes.</summary>
    public bool ImportActive => !Probing && !AwaitingSavegameIndex && !Done && !verifying
        && importTally.Started > 0;

    /// <summary>True once the load pass has finished, for the last status a player is sent.</summary>
    public bool ImportFinished => (Done || verifying) && ImportIncomplete == 0;

    /// <summary>
    /// Submitted imports abandoned because their captures never became durable (drain timeout).
    /// They stay unclaimed, so the next session retries them. Non-zero means the import did not
    /// finish cleanly, and no player is told it did.
    /// </summary>
    public int ImportIncomplete { get; private set; }

    /// <summary>True if no direct import failed and no pending capture was abandoned during drain.</summary>
    public bool ImportCompletedCleanly => ImportIncomplete == 0;

    /// <summary>
    /// How long the load pass waits, once its order is exhausted, for captures still outstanding
    /// to become durable while nothing completes and the capture queue is empty.
    /// </summary>
    internal const long DrainStallTimeoutMs = 60_000;

    internal enum EnumDrain { Waiting, Drained, TimedOut }

    /// <summary>
    /// Where the end-of-order drain stands. Drained when nothing is outstanding, or when
    /// completion cannot be followed at all; timed out when captures are outstanding, none has
    /// completed for <see cref="DrainStallTimeoutMs"/> and no capture is queued that could still
    /// produce one; otherwise still waiting.
    /// </summary>
    internal static EnumDrain EvaluateDrain(bool tracksCompletion, int pending, int captureBacklog,
        long nowMs, long lastProgressMs)
    {
        if (!tracksCompletion || pending <= 0) return EnumDrain.Drained;
        return captureBacklog <= 0 && nowMs - lastProgressMs >= DrainStallTimeoutMs
            ? EnumDrain.TimedOut
            : EnumDrain.Waiting;
    }

    /// <summary>
    /// Whether the tick listener may end now: the startup sweep is done, neither background arm
    /// needs it, and nothing is still being captured or waiting to be claimed.
    /// </summary>
    internal static bool ShouldStopNow(bool done, bool automaticSnowRefresh, int auditPerSecond,
        bool usedSavegameIndex, int pendingCaptures, int settlingClaims, int pendingFrontierAudits = 0) =>
        done && pendingCaptures == 0 && settlingClaims == 0 && pendingFrontierAudits == 0
        && ShouldStopAfterStartup(automaticSnowRefresh, auditPerSecond, usedSavegameIndex);

    /// <summary>The classification running off-thread, and what it was started for.</summary>
    Task<(LodSweepPlan Plan, long Ms)>? planning;
    int planningColumns;

    /// <summary>Every real column's snow registration, spread over ticks after the plan lands.</summary>
    List<long>? snowPending;
    int snowPendingCursor;

    long drainProgressMs = -1;
    int drainLastPending;

    /// <summary>Columns still to import across the whole world.</summary>
    public int ImportPending => importTally.Pending;

    /// <summary>
    /// Measured import pace in completed columns per second, or 0 before one is measured or
    /// while nothing is completing.
    /// </summary>
    public double ImportColumnsPerSecond => importRate.PerSecond;

    /// <summary>Imports that completed (reached the durable row) since the load pass began.</summary>
    public long ImportCompleted => importCompleted;

    /// <summary>One pending import is done. Counts it only if it was still pending.</summary>
    void NoteImportCompleted(long key)
    {
        if (importTally.Remove(key)) importCompleted++;
    }

    /// <summary>Columns still to import by distance from a block position, in status bands.</summary>
    public int[] ImportHistogram(double x, double z) => importTally.Histogram(x, z);

    /// <summary>
    /// The probe fallback's reach, in chunks: 4,096 blocks. The savegame read lists the whole
    /// world, but the fallback can only ask the engine one position at a time, so it needs a
    /// square to ask about. It is centred on the first player to join rather than on spawn,
    /// because that is where somebody is actually looking.
    /// </summary>
    internal const int FallbackRadiusChunks = 128;

    int probeCx;
    int probeCz;
    bool probeCentreChosen;
    string probeCentreName = "";

    /// <summary>
    /// Probing reaches past the fallback square by the neighbourhood width, so a column on its
    /// edge still has known neighbours rather than being skipped for want of information about
    /// positions nobody looked at.
    /// </summary>
    static int ProbeRadius => FallbackRadiusChunks + LodColumnMap.SafeNeighbourhood;
    static int ProbeTotal => (2 * ProbeRadius + 1) * (2 * ProbeRadius + 1);

    public bool Probing { get; private set; } = true;
    public bool Done { get; private set; }

    /// <summary>Positions that held generated terrain. Not all of them get loaded.</summary>
    public int Found => exists.Count;

    /// <summary>Columns actually loaded - those with a complete neighbourhood.</summary>
    public int Loaded { get; private set; }

    /// <summary>Existing columns skipped because a neighbour was missing.</summary>
    public int SkippedEdge { get; private set; }

    /// <summary>Campaign recaptures requested since the startup sweep completed.</summary>
    public long Refreshed { get; private set; }

    /// <summary>Load-phase ticks held so real engine terrain demand can drain first.</summary>
    public long EnginePressureYieldTicks { get; private set; }

    /// <summary>Largest real engine terrain queue observed during the load phase.</summary>
    public int LoadEngineQueuePeak { get; private set; }

    /// <summary>Load-phase ticks held while a player was introducing new terrain demand.</summary>
    public long PlayerActivityYieldTicks { get; private set; }

    /// <summary>Columns the floor rate still issued while a player hold was in force.</summary>
    public long PlayerHoldFloorLoads { get; private set; }

    /// <summary>Columns skipped because the cache already holds this exact savegame content.</summary>
    public int SkippedUnchanged { get; private set; }

    /// <summary>Columns whose capture reached the durable row and were fingerprinted.</summary>
    public long FingerprintsRecorded { get; private set; }

    /// <summary>True while the whole-world savegame index is still being read.</summary>
    public bool AwaitingSavegameIndex { get; private set; }

    /// <summary>True when existence came from the savegame rather than from engine probes.</summary>
    public bool UsedSavegameIndex { get; private set; }

    /// <summary>Columns the background audit has asked the savegame about.</summary>
    public long AuditsRequested { get; private set; }

    /// <summary>Audited columns whose savegame content no longer matched this cache.</summary>
    public long AuditMismatches { get; private set; }

    /// <summary>Completed rotations through everything this cache claims to hold.</summary>
    public long AuditPasses { get; private set; }

    /// <summary>Dormant map regions woken since startup to reveal new vanilla snapshots.</summary>
    public long SnowProbes { get; private set; }

    public int RefreshCandidates => snowRefresh.Count;
    public int PendingRefreshes => snowRefresh.Pending;
    public long RefreshCampaigns => snowRefresh.Campaigns;
    bool AutomaticSnowRefresh => refreshPerSecond > 0 && weather != null && snowAccumulationEnabled;

    /// <summary>
    /// Loads wait while this many columns are queued for capture or being captured. A swept
    /// column is not kept loaded: the engine unloads it again within seconds, and a column
    /// still queued for capture by then is dropped. Loading at the configured rate regardless
    /// let the queue reach 792 and dropped 4,043 columns in the owner's first 0.4.68 session.
    /// Near the capture worker's own depth, every load is captured before it can unload.
    /// </summary>
    internal const int MaxCaptureBacklogForLoads = 32;

    /// <summary>
    /// Real chunk generation already pending in the engine before the background sweep yields.
    /// Existing saved-column loads do not remain visible in this counter long enough to schedule
    /// against, but yielding at the first request still gives actual generation priority.
    /// </summary>
    internal const int YieldGeneratingChunks = 1;

    /// <summary>
    /// The share of the configured rate a held sweep may still use, as a divisor. A player
    /// hold must slow the sweep, not stop it forever: the hold is renewed by every
    /// chunk-boundary crossing, so above 32 blocks per <see cref="LodPlayerTerrainActivity
    /// .QuietMilliseconds"/> - 6.4 blocks/s - each crossing lands inside the previous
    /// window and an ordinary moving player would suspend the sweep for as long as they
    /// keep walking. Measured 2026-09-19 on a virgin frontier: 880 sections/min ungated,
    /// 110/min held at 5.33 blocks/s, and one whole minute at 7/min at 6.67 blocks/s.
    /// One eighth of the configured rate is 2/s at the default 16/s, close to what the
    /// below-threshold case already delivered at a 4% cost to the 1% low.
    /// </summary>
    internal const int PlayerHoldRateDivisor = 8;

    internal static int FloorPerSecond(int perSecond) =>
        Math.Max(1, Math.Max(1, perSecond) / PlayerHoldRateDivisor);

    /// <summary>
    /// Loads one tick may issue: the rate allowance, held back by engine and capture pressure.
    /// </summary>
    internal static int LoadsAllowed(int allowance, int captureBacklog, int generatingChunks) =>
        generatingChunks >= YieldGeneratingChunks
            ? 0
            : Math.Max(0, Math.Min(allowance, MaxCaptureBacklogForLoads - captureBacklog));

    /// <summary>Columns queued for capture or in the capture worker; see MaxCaptureBacklogForLoads.</summary>
    readonly Func<int> captureBacklog;

    /// <summary>
    /// Whether this column's capture is now in the durable level-0 row. Null leaves the
    /// sweep exactly as it was: nothing is skipped and no fingerprint is ever written.
    /// </summary>
    readonly System.Func<int, int, bool>? columnDurable;

    /// <summary>Records a proven capture. Paired with <see cref="columnDurable"/>.</summary>
    readonly Action<int, int, ulong>? rememberFingerprint;

    /// <summary>The whole-world savegame index, when the read path is available.</summary>
    readonly LodSavegameIndex? savegameIndex;

    /// <summary>Drops a column's stored fingerprint when the audit disproves it.</summary>
    readonly Action<int, int>? forgetFingerprint;

    /// <summary>Columns per second the background audit re-reads. 0 disables it entirely.</summary>
    readonly int auditPerSecond;

    /// <summary>True while a column still has a capture queued, so nothing may be claimed for it.</summary>
    readonly System.Func<int, int, bool>? columnQueued;

    /// <summary>Monotonic capture-schedule sequence on the pipeline, to reject pre-submission captures.</summary>
    readonly Func<long>? captureSequence;

    /// <summary>
    /// Columns whose capture is durable but whose claim is waiting for the world to save.
    ///
    /// A fingerprint read during the startup index describes the file as it was before the
    /// column was loaded - and loading a dormant column is itself what changes it, because
    /// the engine catches up its transient blocks, its snow and its block entities on the
    /// way in. Claiming that pre-load fingerprint records a file state this cache never
    /// captured, so the next start finds a mismatch and loads the column again although
    /// nothing it can draw has changed. Measured on the owner's world on 2026-09-20: 399 of
    /// 10,439 columns, 3.8%, and 7.0% on 0.4.116 before the landscape-only rule.
    ///
    /// So the claim waits for the save that writes those engine changes, and is then taken
    /// from a fresh read of the file. Each entry keeps the index-time fingerprint as the
    /// fallback for a session that ends before the next save.
    /// </summary>
    readonly Dictionary<long, ulong?> settling = new();

    /// <summary>Settling columns the read path is currently re-reading.</summary>
    readonly HashSet<long> rereading = new();
    readonly List<long> rereadScratch = new();

    /// <summary>
    /// When the file is expected to hold this save's writes. <c>GameWorldSave</c> fires
    /// *before* the engine writes (plan section 4.1.4), and there is no event for "finished",
    /// so the re-read waits a few seconds rather than racing it. Reading early is not unsafe:
    /// it records the pre-save bytes exactly as today's code does, and the audit still catches
    /// the difference later.
    /// </summary>
    long claimRefreshDueMs = long.MaxValue;
    const int SaveSettleMs = 5000;
    const int MaxClaimRereadsPerPass = 64;

    /// <summary>
    /// How long a batch of re-reads may be outstanding before it is assumed lost.
    ///
    /// The read path can stop answering mid-session - it disables itself on any failure. A
    /// thread that has stopped is caught at once through CanReread; this timeout is the
    /// backstop for one that is alive but not answering. Waiting for an answer that
    /// is never coming would stop every claim for the rest of the session without a word,
    /// which is precisely the kind of silent stop this mod has been bitten by before (G237).
    /// After a few lost batches the sweep says so once and goes back to claiming from the
    /// startup reading, which is what it did before claims were settled at all.
    /// </summary>
    const long ClaimRereadTimeoutMs = 60_000;
    const int MaxLostClaimRereadBatches = 3;
    long rereadingSinceMs;
    bool serverThreadNamed;
    int lostClaimRereadBatches;
    bool claimRefreshUnavailable;

    /// <summary>
    /// The direct savegame import (plan phase 3), when the server runs one: dormant columns are
    /// read straight out of the savegame instead of loaded through the engine. Null keeps the
    /// engine-loading sweep exactly as it was.
    /// </summary>
    internal LodDirectImport? DirectImport { get; set; }

    /// <summary>
    /// Columns the direct import handed back for the game's own loader: oversized, an earlier
    /// generation pass, unsupported data, shadow mode, a busy file, or a reader that went away.
    /// They load under every gate an ordinary sweep load obeys, before the order moves on.
    /// </summary>
    readonly Queue<long> fallbackQueue = new();
    readonly HashSet<long> fallbackQueued = new();

    /// <summary>
    /// Fallback columns held at once; the import admits nothing more past it. Each entry is
    /// only an 8-byte key (zero chunk memory), so a generous ceiling lets worlds with an
    /// unfinished-pass or rain-zero fallback tail finish fast direct imports instead of
    /// throttling down to the engine-load drain rate.
    /// </summary>
    internal const int MaxFallbackQueue = 8_192;

    // A mismatch drops its stale claim immediately. At capacity, leave the excess unclaimed
    // for live capture or the next startup sweep rather than growing the queue.
    internal const int MaxAuditFrontierQueue = 64;
    internal const int MaxAuditFrontierRetries = 3;
    internal const long AuditFrontierRetryDelayMs = 30_000;
    readonly Queue<long> auditFrontierQueue = new();
    readonly Dictionary<long, (int Attempts, long NotBeforeMs)> auditFrontierRetries = new();
    readonly List<long> auditFrontierRetryScratch = new();

    /// <summary>Columns admitted to the direct import, and how each one ended.</summary>
    public long DirectAdmitted { get; private set; }
    public long DirectCommitted { get; private set; }
    public long DirectFallbackLoads { get; private set; }
    public long DirectDeferred { get; private set; }
    public long DirectFailed { get; private set; }

    public long FrontierAdmitted => DirectImport?.FrontierAdmitted ?? 0;
    public long FrontierCommitted => DirectImport?.FrontierCommitted ?? 0;
    public long FrontierShadowed => DirectImport?.FrontierShadowed ?? 0;
    public long FrontierUnfinishedPass => DirectImport?.FrontierUnfinishedPass ?? 0;
    public long FrontierDeferred => DirectImport?.FrontierDeferred ?? 0;

    int frontierPool;
    long frontierStartupCommitted;

    /// <summary>
    /// Optional live revision of a column (<see cref="LodLiveColumnOwnership"/>). When set, a
    /// settling claim is recorded only if the column was not touched live again after its capture
    /// became durable; otherwise the next start examines it, the safe direction.
    /// </summary>
    internal System.Func<int, int, long>? LiveRevision { get; set; }
    readonly Dictionary<long, long> settlingRevision = new();

    /// <summary>Claims taken from a fresh read after a world save, rather than at index time.</summary>
    public long ClaimsRefreshedAfterSave { get; private set; }

    /// <summary>Claims that fell back to the index-time fingerprint because the session ended.</summary>
    public long ClaimsCommittedUnsettled { get; private set; }

    public LodSavegameSweep(ICoreServerAPI sapi, ILogger logger, int perSecond,
        int refreshPerSecond, WeatherSystemBase? weather, Action<int, int> queueColumn,
        Func<int> captureBacklog, LodSavegameIndex? savegameIndex = null,
        Dictionary<long, ulong>? capturedFingerprints = null,
        System.Func<int, int, bool>? columnDurable = null,
        Action<int, int, ulong>? rememberFingerprint = null,
        Action<int, int>? forgetFingerprint = null, int auditPerSecond = 0,
        System.Func<int, int, bool>? columnQueued = null,
        Func<long>? captureSequence = null, Func<long>? monotonicClock = null)
    {
        this.monotonicClock = monotonicClock ?? (() => Environment.TickCount64);
        this.columnQueued = columnQueued;
        this.captureSequence = captureSequence;
        this.forgetFingerprint = forgetFingerprint;
        this.auditPerSecond = Math.Max(0, auditPerSecond);
        this.sapi = sapi;
        this.logger = logger;
        this.perSecond = Math.Max(1, perSecond);
        this.refreshPerSecond = Math.Max(0, refreshPerSecond);
        this.weather = weather;
        this.queueColumn = queueColumn;
        this.captureBacklog = captureBacklog;
        this.savegameIndex = savegameIndex;
        this.columnDurable = columnDurable;
        this.rememberFingerprint = rememberFingerprint;
        ledger = new LodCaptureLedger(capturedFingerprints);
        chunksPerRegion = Math.Max(1, sapi.WorldManager.RegionSize / GlobalConstants.ChunkSize);
        snowAccumulationEnabled = sapi.World.Config.GetBool("snowAccum", true);
    }

    /// <summary>
    /// Waits for the whole-world savegame index instead of probing the engine.
    ///
    /// Nothing else runs while it is pending. Probing in parallel would pay the cost this
    /// exists to remove, and the read either succeeds in tens of seconds or fails almost
    /// immediately - a file that cannot be opened says so at once.
    /// </summary>
    void StepSavegameIndex()
    {
        if (savegameIndex == null)
        {
            AwaitingSavegameIndex = false;
            return;
        }

        if (savegameIndex.TryTake(out LodSavegameIndexResult? indexed) && indexed != null)
        {
            AdoptSavegameIndex(indexed);
            BeginLoadOrder();
            return;
        }

        if (!savegameIndex.Finished) return;

        // Failed. The probe pass below is what every build did before the read path existed,
        // which is the point of it being an accelerator - except for where it is centred.
        AwaitingSavegameIndex = false;
        capturedWhileIndexing = null;
        Probing = true;
        logger.Notification(
            "Savegame sweep: reading the savegame directly was not available, so the engine is "
            + "asked about each position instead. That can only cover a bounded area: {0} blocks "
            + "around the first player to join.", FallbackRadiusChunks * GlobalConstants.ChunkSize);
    }

    void AdoptSavegameIndex(LodSavegameIndexResult indexed)
    {
        // Keep live observations made while the index was reading its snapshot.
        LodSweepPlan.MergeObserved(indexed.Exists, exists);
        exists = indexed.Exists;
        finished = indexed.Finished;
        if (finished != null && capturedWhileIndexing != null)
            LodSweepPlan.MergeObserved(finished, capturedWhileIndexing);
        capturedWhileIndexing = null;
        ledger.SetSavegame(indexed.Fingerprints);
        AwaitingSavegameIndex = false;
        UsedSavegameIndex = true;
        Probing = false;
        reported = 0;

        auditOrder = ledger.CapturedKeys();
        auditCursor = 0;

        logger.Detail(
            "Savegame sweep: {0} columns read directly from the savegame. "
            + "{1} have matching cache fingerprints. Loading finished columns with a complete neighbourhood.{2}",
            exists.Count, ledger.AlreadyCapturedCount,
            auditPerSecond > 0
                ? $" Afterwards {auditPerSecond} columns/s are re-read in the background and "
                    + "compared against what this cache proved it captured."
                : "");
    }

    /// <summary>
    /// Where the load pass should start from: every online player, or spawn while nobody is
    /// online. Allocates, so it is called every few seconds rather than every tick.
    /// </summary>
    (int Cx, int Cz)[] LoadTargets()
    {
        var targets = new List<(int, int)>();
        foreach (IPlayer player in sapi.World.AllOnlinePlayers)
        {
            if (player.Entity == null) continue;
            targets.Add((
                (int)Math.Floor(player.Entity.Pos.X / GlobalConstants.ChunkSize),
                (int)Math.Floor(player.Entity.Pos.Z / GlobalConstants.ChunkSize)));
        }
        if (targets.Count == 0) targets.Add((spawnCx, spawnCz));
        return targets.ToArray();
    }

    /// <summary>Hands every known explored column to the load pass, ordered off-thread.</summary>
    void BeginLoadOrder()
    {
        long[] keys = BeginPlan();
        loadOrder.Begin(keys, LoadTargets());
        nextResortCheckMs = sapi.World.ElapsedMilliseconds + ResortCheckMs;
    }

    long[] BeginPlan()
    {
        long[] keys = exists.KeysSnapshot();
        long[]? finishedKeys = finished?.KeysSnapshot();

        // Every column is classified once, by the same rule the load pass applies at dispatch,
        // but off the server thread: a long-played world holds tens of thousands of columns and
        // each needs up to 81 lookups. Only the two ledger lookups per column happen here; the
        // snapshot array is read-only for both this task and the sorting thread. The load pass
        // does not start until the plan lands (StepPlanning). Only real work is counted for the
        // import status: unchanged columns are excluded, and frontier columns count only when
        // read-only recovery can publish them. The load pass adjusts the tally at dispatch.
        var already = new bool[keys.Length];
        for (int i = 0; i < keys.Length; i++) already[i] = ledger.AlreadyCaptured(keys[i]);
        importTally.Clear();
        snowPending = null;
        snowPendingCursor = 0;
        planningColumns = keys.Length;
        planning = Task.Run(() =>
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var local = new LodColumnMap();
            foreach (long key in keys) local.Add(LodColumnMap.KeyCx(key), LodColumnMap.KeyCz(key));
            LodColumnMap? localFinished = null;
            if (finishedKeys != null)
            {
                localFinished = new LodColumnMap();
                foreach (long key in finishedKeys)
                    localFinished.Add(LodColumnMap.KeyCx(key), LodColumnMap.KeyCz(key));
            }
            LodSweepPlan plan = LodSweepPlan.Classify(keys, local, already, localFinished);
            return (plan, (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        });
        importRate.Clear();
        importCompleted = 0;

        return keys;
    }

    /// <summary>
    /// Takes the finished classification on the server thread. False while it is still running,
    /// which holds the load pass back; a failed one is replaced by an empty plan, so the load
    /// pass still runs and counts each column as it dispatches it.
    /// </summary>
    bool StepPlanning()
    {
        if (planning == null) return true;
        if (!planning.IsCompleted) return false;

        LodSweepPlan plan;
        long ms = 0;
        if (planning.IsCompletedSuccessfully)
        {
            (plan, ms) = planning.Result;
        }
        else
        {
            plan = new LodSweepPlan();
            logger.Warning("Savegame sweep: classifying the explored columns failed ({0}); the "
                + "import is counted as columns are loaded instead.",
                planning.Exception?.GetBaseException().Message ?? "unknown");
        }
        planning = null;

        foreach (long key in plan.LoadKeys) importTally.Add(key);
        if (DirectImport is { Accepting: true, AllowFrontier: true, Mode: EnumDirectImportMode.Enabled })
            foreach (long key in plan.FrontierKeys) importTally.Add(key);
        // Registered across the next ticks under the tick budget, not in one go: the load pass
        // registers again at each visit, which is a no-op, so nothing waits on this.
        snowPending = plan.ExistingKeys;
        snowPendingCursor = 0;
        logger.Detail(
            "Savegame sweep plan: {0} eligible columns of {1}; {2} to import, {3} on the frontier, "
            + "{4} already captured, {5} unfinished or unknown; classified off-thread in {6} ms.",
            plan.ExistingKeys.Count, planningColumns, importTally.Pending, plan.FrontierKeys.Count,
            plan.AlreadyCapturedCount, plan.UnfinishedCount, ms);
        return true;
    }

    /// <summary>Registers the plan's snow candidates a slice per tick.</summary>
    void StepSnowRegistration()
    {
        if (snowPending == null) return;

        var budget = new LodWorkBudget(TickWorkBudgetMs);
        int n = 0;
        while (snowPendingCursor < snowPending.Count)
        {
            long key = snowPending[snowPendingCursor++];
            int cx = LodColumnMap.KeyCx(key), cz = LodColumnMap.KeyCz(key);
            if (IsPassFinished(cx, cz)) snowRefresh.Add(cx, cz, chunksPerRegion);
            if ((++n & 63) == 0 && budget.Expired) break;
        }
        if (snowPendingCursor >= snowPending.Count) snowPending = null;
    }

    /// <summary>
    /// Loads the columns the direct import handed back, before the order moves on, under exactly
    /// the gates an ordinary sweep load obeys: the rate allowance already held back by engine,
    /// capture and player pressure, and the complete-neighbourhood rule, proved again here.
    /// Returns the loads issued.
    /// </summary>
    int StepFallback(int allowance, LodWorkBudget tickBudget)
    {
        int loaded = 0;
        while (loaded < allowance && !tickBudget.Expired && fallbackQueue.TryDequeue(out long key))
        {
            fallbackQueued.Remove(key);
            int cx = LodColumnMap.KeyCx(key), cz = LodColumnMap.KeyCz(key);
            if (!IsPassFinished(cx, cz) || exists.Classify(cx, cz) != EnumColumnAction.Load
                || ledger.AlreadyCaptured(key))
            {
                importTally.Remove(key);
                continue;
            }
            issuedSweepLoad = true;
            if (rememberFingerprint != null) ledger.Submitted(key, captureSequence?.Invoke() ?? 0);
            RequestSweepColumn(cx, cz);
            LodHitchActivity.CountSweepLoad();
            Loaded++;
            loaded++;
            DirectFallbackLoads++;
            if (!TracksCompletion) NoteImportCompleted(key);
        }
        return loaded;
    }

    /// <summary>
    /// Drains any post-startup fallback recaptures (e.g. an audited frontier column whose
    /// neighbourhood completed before an unsupported private read) under the same load gates.
    /// </summary>
    void StepPostStartupFallback(long now)
    {
        if (fallbackQueue.Count == 0) return;
        int rate = auditPerSecond > 0 ? auditPerSecond : perSecond;
        int allowance = LoadsAllowed(
            loadAllowance.Available(now, rate),
            captureBacklog(), sapi.WorldManager.CurrentGeneratingChunkCount);
        bool playerHeld = playerTerrainActivity.MustYield(now);
        if (playerHeld)
            allowance = Math.Min(allowance, floorAllowance.Available(now, FloorPerSecond(rate)));
        if (allowance <= 0) return;

        int loaded = StepFallback(allowance, new LodWorkBudget(TickWorkBudgetMs));
        loadAllowance.Spend(loaded);
        if (playerHeld) floorAllowance.Spend(loaded);
    }

    /// <summary>Accounts for every column the direct import has finished with since the last tick.</summary>
    void DrainDirectOutcomes()
    {
        if (DirectImport == null) return;
        while (DirectImport.TryTakeOutcome(out LodDirectImportOutcome outcome))
        {
            int cx = LodColumnMap.KeyCx(outcome.Key), cz = LodColumnMap.KeyCz(outcome.Key);
            switch (outcome.Outcome)
            {
                case EnumDirectImportOutcome.Committed:
                    // Durable with its row, in one transaction: the claim is already on disk, so
                    // only the ledger learns it here (never rememberFingerprint, which would write
                    // it a second time).
                    auditFrontierRetries.Remove(outcome.Key);
                    ledger.Claim(outcome.Key, outcome.Fingerprint);
                    FingerprintsRecorded++;
                    DirectCommitted++;
                    if (outcome.IsFrontier && !Done) frontierStartupCommitted++;
                    NoteImportCompleted(outcome.Key);
                    break;
                case EnumDirectImportOutcome.Fallback:
                    if (outcome.IsFrontier) goto case EnumDirectImportOutcome.Deferred;
                    if (!IsPassFinished(cx, cz))
                    {
                        importTally.Remove(outcome.Key);
                        break;
                    }
                    if (fallbackQueued.Add(outcome.Key)) fallbackQueue.Enqueue(outcome.Key);
                    break;
                case EnumDirectImportOutcome.Failed:
                    bool wasPending = importTally.Remove(outcome.Key);
                    DirectFailed++;
                    // Post-startup audit recapture failures were never part of the startup tally
                    // and must not flip startup ImportFinished back to false.
                    if (!Done || wasPending) ImportIncomplete++;
                    else ScheduleAuditFrontierRetry(outcome);
                    break;
                case EnumDirectImportOutcome.Unfinished:
                    importTally.Remove(outcome.Key);
                    auditFrontierRetries.Remove(outcome.Key);
                    if (auditFrontierQueue.Contains(outcome.Key))
                    {
                        int queued = auditFrontierQueue.Count;
                        for (int i = 0; i < queued; i++)
                        {
                            long key = auditFrontierQueue.Dequeue();
                            if (key != outcome.Key) auditFrontierQueue.Enqueue(key);
                        }
                    }
                    break;
                case EnumDirectImportOutcome.Deferred:
                    // Unclaimed and left for the next sweep or audit; no longer this import's work.
                    importTally.Remove(outcome.Key);
                    DirectDeferred++;
                    // If a post-startup frontier recapture deferred after its missing neighbours
                    // arrived, it is now safely interior and the engine loader can finish it.
                    if (Done && outcome.IsFrontier && IsPassFinished(cx, cz) && !ledger.AlreadyCaptured(outcome.Key))
                    {
                        EnumColumnAction current = exists.Classify(cx, cz);
                        if (current == EnumColumnAction.Load)
                        {
                            auditFrontierRetries.Remove(outcome.Key);
                            if (fallbackQueued.Add(outcome.Key)) fallbackQueue.Enqueue(outcome.Key);
                        }
                        else
                        {
                            ScheduleAuditFrontierRetry(outcome);
                        }
                    }
                    break;
            }
        }
        importRate.Note(monotonicClock(), importCompleted);
    }

    /// <summary>
    /// Whether a level-0 section still holds a column this sweep is following: a load waiting to
    /// become durable, a claim settling, or a direct import. The server keeps such a section in
    /// RAM, because durability is read from the resident copy.
    /// </summary>
    internal bool HoldsSection(long sectionKey)
    {
        if (LodWorld.KeyLevel(sectionKey) != 0) return false;
        if (DirectImport?.HoldsSection(sectionKey) == true) return true;
        int sx = LodWorld.KeySx(sectionKey), sz = LodWorld.KeySz(sectionKey);
        for (int dz = 0; dz < 2; dz++)
        for (int dx = 0; dx < 2; dx++)
        {
            long key = LodColumnMap.Key(sx * 2 + dx, sz * 2 + dz);
            if (ledger.IsAwaiting(key) || settling.ContainsKey(key)) return true;
        }
        return false;
    }

    /// <summary>
    /// After the load order is exhausted: waits for captures still outstanding to become durable,
    /// so the sweep neither claims, finishes nor stops with work in flight. True once it may go
    /// on to verification. A stall - nothing completing, nothing queued - gives up with a
    /// warning: those columns stay unclaimed for the next session and the import is reported
    /// as incomplete, never as finished.
    /// </summary>
    bool StepDrain(long now)
    {
        // Both paths drain here: engine loads waiting to become durable, columns waiting for the
        // engine's loader, and direct imports queued, being read, ready, or waiting for the
        // checkpoint that commits their claims - which is asked for while any are waiting.
        int direct = DirectImport?.Outstanding ?? 0;
        int pending = ledger.Pending + fallbackQueue.Count + direct;
        if (drainProgressMs < 0 || pending < drainLastPending) drainProgressMs = now;
        drainLastPending = pending;
        if (direct > 0) DirectImport!.NoteDraining();

        int backlog = captureBacklog() + fallbackQueue.Count + (DirectImport?.ActiveWork ?? 0);
        switch (EvaluateDrain(TracksCompletion, pending, backlog, now, drainProgressMs))
        {
            case EnumDrain.Waiting:
                return false;
            case EnumDrain.TimedOut:
                int abandoned = ledger.AbandonAwaiting() + fallbackQueue.Count
                    + (DirectImport?.Abandon() ?? 0);
                ImportIncomplete += abandoned;
                fallbackQueue.Clear();
                fallbackQueued.Clear();
                logger.Warning(
                    "Savegame sweep: {0} imported columns never reached the cache within {1} "
                    + "seconds, so the import is reported as incomplete and those columns will be "
                    + "tried again next session.", abandoned, DrainStallTimeoutMs / 1000);
                return true;
            default:
                return true;
        }
    }

    /// <summary>
    /// A fresh capture of this column was applied at <paramref name="sequence"/>. Lets a
    /// submitted recapture be satisfied only by a capture scheduled after submission.
    /// </summary>
    public void ObserveCaptured(int cx, int cz, long sequence = long.MaxValue)
    {
        ledger.MarkCaptured(LodColumnMap.Key(cx, cz), sequence);
        if (AwaitingSavegameIndex)
            (capturedWhileIndexing ??= new LodColumnMap()).Add(cx, cz);
        if (finished?.Add(cx, cz) == true && active)
            snowRefresh.Add(cx, cz, chunksPerRegion);
    }

    /// <summary>
    /// The background audit: re-read a rotating slice of the world from the savegame and
    /// compare it against what this cache proved it captured.
    ///
    /// Continuous watching is not airtight. The owner's 2026-09-17 log shows three columns
    /// that unloaded before the capture queue reached them, and a crash, a capture error or
    /// terrain edited while the mod was disabled does the same. Those failures are silent:
    /// the cache simply holds terrain that is no longer true, and nothing else in the design
    /// would ever notice. This is what notices.
    ///
    /// It yields to exactly the same gates as the load pass, because its recaptures are the
    /// same priority loads for the interior. Frontier mismatches can only use the private importer.
    /// </summary>
    void StepAudit(long now)
    {
        if (savegameIndex == null || auditPerSecond <= 0 || !UsedSavegameIndex) return;

        int allowance = LoadsAllowed(
            auditAllowance.Available(now, auditPerSecond),
            captureBacklog(), sapi.WorldManager.CurrentGeneratingChunkCount);
        if (playerTerrainActivity.MustYield(now))
        {
            allowance = Math.Min(allowance,
                floorAllowance.Available(now, FloorPerSecond(auditPerSecond)));
        }
        if (allowance <= 0) return;

        if (auditOrder.Count == 0)
        {
            // Nothing proven yet, or the previous pass ended. Rebuilding here is what makes
            // the rotation cover columns this session captured after it was first built.
            auditOrder = ledger.CapturedKeys();
            auditCursor = 0;
            if (auditOrder.Count == 0) return;
        }

        auditRequestScratch.Clear();
        while (auditRequestScratch.Count < allowance && auditCursor < auditOrder.Count)
        {
            auditRequestScratch.Add(auditOrder[auditCursor++]);
        }

        if (auditCursor >= auditOrder.Count)
        {
            // One pass complete. The world keeps changing, so an audit that ran once is a
            // one-off check rather than a safety net: start again, over whatever the cache
            // claims by then.
            AuditPasses++;
            auditOrder = new List<long>();
            auditCursor = 0;
        }

        if (auditRequestScratch.Count == 0) return;
        savegameIndex.RequestAudit(auditRequestScratch);
        auditAllowance.Spend(auditRequestScratch.Count);
        AuditsRequested += auditRequestScratch.Count;
    }

    /// <summary>
    /// Collects whatever the read path answered since the last tick, every tick and in every
    /// phase. This used to happen inside the audit step, which runs only once the load pass
    /// is done and only while the audit is enabled; claim re-reads requested after a world
    /// save during the load pass were answered but never collected, timed out three times
    /// and turned claim refresh off for the session (Session 110, the owner's 2026-09-21 log).
    /// </summary>
    void CollectReadPathResults()
    {
        if (savegameIndex == null || !UsedSavegameIndex) return;
        auditScratch.Clear();
        if (savegameIndex.TakeAudited(auditScratch) > 0) ApplyAuditResults();
    }

    /// <summary>
    /// Acts on what the audit read back. A column whose savegame content no longer matches
    /// the capture this cache proved is queued for recapture through the ordinary load path,
    /// and its stale fingerprint is dropped so nothing skips it in the meantime.
    /// </summary>
    void ApplyAuditResults()
    {
        foreach (LodAuditedColumn audited in auditScratch)
        {
            // The same read path serves both jobs. A column waiting for its first claim is
            // being settled, not audited: there is no claim yet to disagree with. An answer to
            // a batch that already timed out is dropped rather than audited: it was read for a
            // claim that has since been taken another way.
            if (audited.ForClaim)
            {
                if (rereading.Remove(audited.Key)) RefreshSettlingClaim(audited);
                continue;
            }

            if (!ledger.Disagrees(audited.Key, audited.Fingerprint)) continue;

            int cx = LodColumnMap.KeyCx(audited.Key);
            int cz = LodColumnMap.KeyCz(audited.Key);
            if (!IsPassFinished(cx, cz)) continue;
            EnumColumnAction action = exists.Classify(cx, cz);

            // Frontier recapture may only use the read-only path. The engine still needs the
            // complete neighbourhood for every audit load.
            if (action == EnumColumnAction.SkipFrontier
                && DirectImport is { Accepting: true, AllowFrontier: true, Mode: EnumDirectImportMode.Enabled } direct)
            {
                EnumDirectAdmit admit = direct.Check(cx, cz);
                // When the bounded audit queue is already full, leave overflow mismatches in the
                // ledger so the next audit rotation discovers and retries them once pressure clears.
                if (admit == EnumDirectAdmit.Full
                    && auditFrontierQueue.Count + auditFrontierRetries.Count >= MaxAuditFrontierQueue
                    && !auditFrontierQueue.Contains(audited.Key))
                {
                    continue;
                }

                ledger.UpdateSavegame(audited.Key, audited.Fingerprint);
                ledger.Forget(audited.Key);
                forgetFingerprint?.Invoke(cx, cz);
                AuditMismatches++;

                switch (admit)
                {
                    case EnumDirectAdmit.Admit:
                        direct.Admit(cx, cz, audited.Fingerprint, isFrontier: true);
                        DirectAdmitted++;
                        break;
                    case EnumDirectAdmit.Full:
                        if (!auditFrontierQueue.Contains(audited.Key))
                            auditFrontierQueue.Enqueue(audited.Key);
                        break;
                }
                continue;
            }
            if (action != EnumColumnAction.Load) continue;

            // LoadChunkColumnPriority with OnLoaded invokes immediately when the column is already
            // fully loaded and waits for vertical terrain chunks when it is metadata-only or cold.
            // Record submission + current capture sequence first so an older in-flight capture
            // cannot satisfy this request.
            ledger.UpdateSavegame(audited.Key, audited.Fingerprint);
            ledger.Forget(audited.Key);
            forgetFingerprint?.Invoke(cx, cz);
            ledger.Submitted(audited.Key, captureSequence?.Invoke() ?? 0);
            RequestSweepColumn(cx, cz);
            LodHitchActivity.CountAuditRecapture();
            AuditMismatches++;
        }
        auditScratch.Clear();
    }

    void ScheduleAuditFrontierRetry(LodDirectImportOutcome outcome)
    {
        if (!Done || !outcome.IsFrontier || !outcome.Retryable
            || DirectImport is not { Accepting: true, AllowFrontier: true, Mode: EnumDirectImportMode.Enabled }
            || ledger.AlreadyCaptured(outcome.Key))
        {
            auditFrontierRetries.Remove(outcome.Key);
            return;
        }

        int prior = auditFrontierRetries.TryGetValue(outcome.Key, out var state) ? state.Attempts : 0;
        if (prior >= MaxAuditFrontierRetries)
        {
            auditFrontierRetries.Remove(outcome.Key);
            return;
        }
        if (prior == 0 && auditFrontierQueue.Count + auditFrontierRetries.Count >= MaxAuditFrontierQueue)
        {
            auditFrontierRetries.Remove(outcome.Key);
            return;
        }

        long dueMs = sapi.World.ElapsedMilliseconds + AuditFrontierRetryDelayMs;
        auditFrontierRetries[outcome.Key] = (prior + 1, dueMs);
    }

    void StepAuditFrontierQueue()
    {
        if (auditFrontierQueue.Count == 0 && auditFrontierRetries.Count == 0) return;
        if (DirectImport is not { Accepting: true, AllowFrontier: true, Mode: EnumDirectImportMode.Enabled } direct)
        {
            auditFrontierQueue.Clear();
            auditFrontierRetries.Clear();
            return;
        }

        if (auditFrontierRetries.Count > 0)
        {
            long now = sapi.World.ElapsedMilliseconds;
            auditFrontierRetryScratch.Clear();
            foreach ((long key, (int Attempts, long NotBeforeMs) state) in auditFrontierRetries)
            {
                if (now >= state.NotBeforeMs) auditFrontierRetryScratch.Add(key);
            }
            foreach (long key in auditFrontierRetryScratch)
            {
                if (ledger.AlreadyCaptured(key))
                {
                    auditFrontierRetries.Remove(key);
                    continue;
                }
                if (auditFrontierQueue.Contains(key)) continue;
                if (auditFrontierQueue.Count >= MaxAuditFrontierQueue) break;
                auditFrontierQueue.Enqueue(key);
            }
        }

        var budget = new LodWorkBudget(TickWorkBudgetMs);
        while (!budget.Expired && auditFrontierQueue.TryPeek(out long key))
        {
            int cx = LodColumnMap.KeyCx(key), cz = LodColumnMap.KeyCz(key);
            if (!IsPassFinished(cx, cz))
            {
                auditFrontierQueue.Dequeue();
                auditFrontierRetries.Remove(key);
                continue;
            }
            EnumDirectAdmit admit = direct.Check(cx, cz);
            if (admit == EnumDirectAdmit.Full) break;
            auditFrontierQueue.Dequeue();
            if (admit != EnumDirectAdmit.Admit || ledger.AlreadyCaptured(key))
            {
                auditFrontierRetries.Remove(key);
                continue;
            }
            // Keep the attempt count until the column commits or exhausts retries, but push
            // NotBeforeMs to MaxValue while in flight so it isn't re-enqueued mid-read.
            if (auditFrontierRetries.TryGetValue(key, out var retryState))
                auditFrontierRetries[key] = (retryState.Attempts, long.MaxValue);
            direct.Admit(cx, cz, ledger.SavegamePrint(key), isFrontier: true);
            DirectAdmitted++;
        }
    }

    /// <summary>
    /// Moves every submitted column whose capture has since reached the durable row into the
    /// settling set, to be claimed once the world has saved. Bounded per tick, and the wait is
    /// unbounded on purpose: a column that never becomes durable is never recorded, so the
    /// next start examines it again.
    ///
    /// Without a read path there is nothing to re-read with, so the claim is written straight
    /// away from the index-time fingerprint - exactly what every build before 0.4.119 did.
    /// </summary>
    void CommitDurableFingerprints()
    {
        if (columnDurable == null || rememberFingerprint == null || ledger.Pending == 0) return;

        const int MaxCommitsPerTick = 32;
        bool canRefresh = savegameIndex != null && UsedSavegameIndex && savegameIndex.CanReread;

        ledger.TakeDurableEntries(
            key => columnDurable(LodColumnMap.KeyCx(key), LodColumnMap.KeyCz(key)),
            MaxCommitsPerTick,
            (key, print) =>
            {
                // The import is finished when its capture is durable, not when the load was
                // submitted. A recapture the audit asked for was never pending, so it is not
                // counted here.
                NoteImportCompleted(key);

                // A column with no index-time fingerprint (the column was not in the startup
                // read) can only be claimed from a fresh read after a save; with no read
                // path it is simply examined again next start.
                if (canRefresh) settling[key] = print;
                else if (print is ulong held) Claim(key, held, refreshed: false);
                // Its live revision now, so the claim is refused if the live game touches it again.
                if (canRefresh && LiveRevision != null)
                    settlingRevision[key] = LiveRevision(LodColumnMap.KeyCx(key), LodColumnMap.KeyCz(key));
            });
    }

    /// <summary>
    /// Records that this cache holds the column at that savegame content, in memory and on
    /// disk. The one place a claim is created, so the rule that a claim needs a durable
    /// capture is stated once.
    /// </summary>
    void Claim(long key, ulong print, bool refreshed)
    {
        ledger.Claim(key, print);
        rememberFingerprint?.Invoke(LodColumnMap.KeyCx(key), LodColumnMap.KeyCz(key), print);
        FingerprintsRecorded++;
        if (refreshed) ClaimsRefreshedAfterSave++;
        else ClaimsCommittedUnsettled++;
    }

    /// <summary>The world has saved; the settling claims may be taken from the file shortly.</summary>
    public void NoteWorldSave() =>
        claimRefreshDueMs = sapi.World.ElapsedMilliseconds + SaveSettleMs;

    /// <summary>
    /// Asks the read path to re-read settling columns, once the save that follows their
    /// capture has had time to land.
    ///
    /// One batch at a time. These go ahead of every audit request in a queue of their own,
    /// so waiting for one small batch before sending the next is what keeps that queue from
    /// growing; they used to share the audit's capped queue and wait behind its 16/s stream.
    /// </summary>
    void StepClaimRefresh(long now)
    {
        if (settling.Count == 0) return;

        if (savegameIndex == null || !savegameIndex.CanReread || !UsedSavegameIndex
            || claimRefreshUnavailable)
        {
            // The read path went away mid-session. Claim what is already durable rather than
            // losing it: the index-time fingerprint is what this had before 0.4.119.
            FlushSettling();
            return;
        }

        if (rereading.Count > 0)
        {
            if (now - rereadingSinceMs < ClaimRereadTimeoutMs) return;
            rereading.Clear();
            if (++lostClaimRereadBatches < MaxLostClaimRereadBatches) return;

            claimRefreshUnavailable = true;
            logger.Notification(
                "[Landscapes] The savegame read path stopped answering requests to "
                + "re-read captured columns, so their fingerprints are recorded from the "
                + "startup reading instead. Those columns are examined again on the next "
                + "world start; nothing captured is lost.");
            FlushSettling();
            return;
        }

        if (now < claimRefreshDueMs) return;

        rereadScratch.Clear();
        foreach ((long key, ulong? _) in settling)
        {
            if (rereadScratch.Count >= MaxClaimRereadsPerPass) break;
            rereadScratch.Add(key);
        }
        foreach (long key in rereadScratch) rereading.Add(key);
        rereadingSinceMs = now;
        savegameIndex.RequestClaimReread(rereadScratch);
    }

    /// <summary>
    /// Takes a settling column's claim from what the savegame holds now.
    ///
    /// Refused while anything about the column is still in flight: a queued capture means the
    /// cache is about to change, and a column that is no longer durable has nothing to claim.
    /// Both leave it settling, so the next save tries again and a session that ends first
    /// simply examines it next time.
    /// </summary>
    void RefreshSettlingClaim(LodAuditedColumn audited)
    {
        if (!settling.Remove(audited.Key)) return;
        settlingRevision.Remove(audited.Key, out long revisionAtCapture);

        int cx = LodColumnMap.KeyCx(audited.Key);
        int cz = LodColumnMap.KeyCz(audited.Key);
        if (columnDurable?.Invoke(cx, cz) != true || columnQueued?.Invoke(cx, cz) == true) return;
        // Touched live again since the capture became durable: the cache may no longer hold what
        // the file now says. Left unclaimed, the next start examines it.
        if (LiveRevision != null && LiveRevision(cx, cz) != revisionAtCapture) return;

        Claim(audited.Key, audited.Fingerprint, refreshed: true);
    }

    /// <summary>
    /// Claims everything still settling from its index-time fingerprint.
    ///
    /// For the end of a session: the engine's final save fires the save event and then stops,
    /// so those columns would otherwise never be claimed at all and the next start would load
    /// every column captured since the last save. That is strictly worse than the stale claim
    /// this feature exists to avoid, so the fallback keeps the old behaviour for the tail.
    /// </summary>
    void FlushSettling()
    {
        if (settling.Count == 0) return;
        foreach ((long key, ulong? print) in settling)
        {
            // No index-time fingerprint means there is nothing true to record: a made-up hash
            // would claim a file state this cache never saw. The column is examined next start.
            if (print is not ulong held) continue;
            int cx = LodColumnMap.KeyCx(key);
            int cz = LodColumnMap.KeyCz(key);
            if (columnDurable?.Invoke(cx, cz) != true) continue;
            Claim(key, held, refreshed: false);
        }
        settling.Clear();
        settlingRevision.Clear();
        rereading.Clear();
    }

    public void Start()
    {
        active = true;
        var spawn = sapi.World.DefaultSpawnPosition;
        spawnCx = (int)Math.Floor((spawn?.X ?? 0) / GlobalConstants.ChunkSize);
        spawnCz = (int)Math.Floor((spawn?.Z ?? 0) / GlobalConstants.ChunkSize);
        ObserveOtherGenerationQueue();

        if (savegameIndex != null)
        {
            AwaitingSavegameIndex = true;
            savegameIndex.Start();
        }
        else
        {
            logger.Notification(
                "Savegame sweep: this world's savegame file could not be named, so the engine is "
                + "asked about each position instead. That can only cover a bounded area: {0} "
                + "blocks around the first player to join.",
                FallbackRadiusChunks * GlobalConstants.ChunkSize);
        }

        logger.Notification(
            "Sweeping the savegame for terrain that already exists: every explored column, "
            + "nearest a player first, or nearest spawn while nobody is online. Nothing is "
            + "generated: engine loads require a complete 9×9 neighbourhood. Set SweepSavegame "
            + "to false to disable. Progress every 10%. Afterward, {0}.",
            AutomaticSnowRefresh
                ? $"snow changes will start finite regional refreshes at up to {refreshPerSecond}/s"
                : "automatic snow refresh is disabled");

        listenerId = sapi.Event.RegisterGameTickListener(
            LodHitchActivity.Measured("savegame sweep tick", _ => Step()), LodTickAllowance.TickMilliseconds);
        listenerRegistered = true;
    }

    void Step()
    {
        if (!serverThreadNamed)
        {
            // The game leaves its server thread unnamed; the hitch recorder's allocation
            // sampler needs a name for it in singleplayer, where it shares the process.
            serverThreadNamed = true;
            LodAllocationSampler.RegisterCurrentThread("server main thread");
        }
        if (!active) return;
        long now = sapi.World.ElapsedMilliseconds;

        StepAuditFrontierQueue();
        // These three drain work already in flight, so they run in every phase - absence
        // verification included. Returning before them while `verifying` left claim re-read
        // answers uncollected and durable captures unclaimed for as long as the verifier took.
        CollectReadPathResults();
        CommitDurableFingerprints();
        StepClaimRefresh(now);
        // Direct-import ends too: committed claims, deferrals and fallbacks keep arriving during
        // verification, and a claim confirmed then must still be counted.
        DrainDirectOutcomes();
        if (verifying) return;

        ObservePlayerTerrainActivity(now);
        ObserveOtherGenerationQueue();
        StepSnowRegistration();
        LodPhaseStart phaseStart = LodPhaseCost.Start(TrackPhaseAllocations);
        if (Done)
        {
            // Not from Finish: stopping drops the listener the captures and claims still need.
            if (ShouldStopNow(Done, AutomaticSnowRefresh, auditPerSecond, UsedSavegameIndex,
                    ledger.Pending + fallbackQueue.Count + (DirectImport?.Outstanding ?? 0),
                    settling.Count, auditFrontierQueue.Count + auditFrontierRetries.Count))
            {
                Stop();
                return;
            }
            StepPostStartupFallback(now);
            StepSnowSignals();
            StepRefresh();
            StepAudit(now);
            RefreshIssueCost.Add(phaseStart);
        }
        else if (AwaitingSavegameIndex)
        {
            StepSavegameIndex();
            ProbeIssueCost.Add(phaseStart);
        }
        else if (Probing)
        {
            StepProbe();
            ProbeIssueCost.Add(phaseStart);
        }
        else
        {
            if (StepPlanning()) StepLoad(now);
            LoadIssueCost.Add(phaseStart);
        }
    }

    void ObservePlayerTerrainActivity(long now)
    {
        playerTerrainActivity.BeginSample();
        foreach (IPlayer player in sapi.World.AllOnlinePlayers)
        {
            if (player.Entity == null) continue;
            playerTerrainActivity.Observe(player.PlayerUID,
                (int)Math.Floor(player.Entity.Pos.X / GlobalConstants.ChunkSize),
                (int)Math.Floor(player.Entity.Pos.Z / GlobalConstants.ChunkSize), now);
        }
    }

    /// <summary>
    /// Centres the probe fallback on the first online player. False while nobody is online:
    /// a dedicated server can sit empty for hours, and probing around spawn in the meantime
    /// would spend the whole bounded square somewhere nobody may ever look.
    /// </summary>
    bool TryChooseProbeCentre()
    {
        if (probeCentreChosen) return true;
        foreach (IPlayer player in sapi.World.AllOnlinePlayers)
        {
            if (player.Entity == null) continue;
            probeCx = (int)Math.Floor(player.Entity.Pos.X / GlobalConstants.ChunkSize);
            probeCz = (int)Math.Floor(player.Entity.Pos.Z / GlobalConstants.ChunkSize);
            probeCentreName = player.PlayerName;
            probeCentreChosen = true;
            logger.Notification(
                "Savegame sweep: probing {0} positions within {1} blocks of {2}.",
                ProbeTotal, FallbackRadiusChunks * GlobalConstants.ChunkSize, probeCentreName);
            return true;
        }
        return false;
    }

    void StepProbe()
    {
        if (!TryChooseProbeCentre()) return;

        // Refill the outstanding cap in small pieces. The old one-second callback could
        // issue all 256 probes together and their main-thread publications could land as
        // the same periodic burst.
        var tickBudget = new LodWorkBudget(TickWorkBudgetMs);
        int issued = 0;
        while (probeIndex < ProbeTotal && probesInFlight < MaxProbesInFlight
            && issued < MaxProbeIssuesPerTick && !tickBudget.Expired)
        {
            (int dx, int dz) = LodColumnMap.SpiralAt(probeIndex++);
            int cx = probeCx + dx;
            int cz = probeCz + dz;

            probesInFlight++;
            issued++;
            sapi.WorldManager.TestMapChunkExists(cx, cz, hit =>
            {
                // The callback need not be on the main thread, and HashSet is not safe.
                sapi.Event.EnqueueMainThreadTask(() =>
                {
                    LodPhaseStart publishStart = LodPhaseCost.Start(TrackPhaseAllocations);
                    probesInFlight--;
                    if (hit) exists.Add(cx, cz);
                    ProbePublishCost.Add(publishStart);
                }, "vh-sweep-probe");
            });
        }

        int percent = probeIndex * 100 / ProbeTotal;
        if (percent >= reported + 10)
        {
            reported = percent - percent % 10;
            logger.Notification("Savegame sweep: examined {0}% ({1}/{2}), {3} hold terrain",
                reported, probeIndex, ProbeTotal, exists.Count);
        }

        if (probeIndex < ProbeTotal || probesInFlight > 0) return;

        Probing = false;
        reported = 0;
        BeginLoadOrder();
        logger.Notification(
            "Savegame sweep: {0} of {1} positions hold generated terrain. Loading those with a "
            + "complete neighbourhood, nearest a player first.", exists.Count, ProbeTotal);
    }

    void StepLoad(long now)
    {
        int generatingChunks = sapi.WorldManager.CurrentGeneratingChunkCount;
        LoadEngineQueuePeak = Math.Max(LoadEngineQueuePeak, generatingChunks);
        int allowance = LoadsAllowed(
            loadAllowance.Available(now, perSecond),
            captureBacklog(), generatingChunks);
        if (generatingChunks >= YieldGeneratingChunks) EnginePressureYieldTicks++;

        // A held sweep is slowed to a floor rather than stopped. The engine gate above stays
        // absolute: it means real generation is in flight and there is nothing to be polite
        // about. This one means a player is streaming saved terrain, which the engine counter
        // cannot see (G229), and which a walking player renews indefinitely (G234).
        bool playerHeld = playerTerrainActivity.MustYield(now);
        if (playerHeld)
        {
            PlayerActivityYieldTicks++;
            allowance = Math.Min(allowance,
                floorAllowance.Available(now, FloorPerSecond(perSecond)));
        }

        loadOrder.Collect();
        if (loadOrder.LastError is { } sortError)
        {
            logger.Warning("Savegame sweep: re-sorting by player distance failed ({0}); the "
                + "sweep carries on in its previous order.", sortError.Message);
            loadOrder.ClearError();
        }
        if (needsUnpausedResort || now >= nextResortCheckMs)
        {
            nextResortCheckMs = now + ResortCheckMs;
            (int Cx, int Cz)[] targets = LoadTargets();
            if (needsUnpausedResort || loadOrder.WantsResort(targets, ResortMoveChunks))
                loadOrder.Resort(targets);
            needsUnpausedResort = false;
        }

        var tickBudget = new LodWorkBudget(TickWorkBudgetMs);
        int loaded = StepFallback(allowance, tickBudget);
        // The visit removes skips from the tally. Engine loads and publishing imports stay
        // counted until they are durable or end without a claim.
        // The rate allowance bounds loads, not decisions. Deciding that a column needs
        // nothing costs a dictionary lookup, and gating that behind the load rate would
        // leave a world where nothing changed still crawling through its order one
        // allowance at a time - which is the whole cost this is meant to remove.
        while (!tickBudget.Expired && loadOrder.TryPeek(out long key))
        {
            int cx = LodColumnMap.KeyCx(key);
            int cz = LodColumnMap.KeyCz(key);
            if (!IsPassFinished(cx, cz))
            {
                loadOrder.Advance();
                importTally.Remove(key);
                continue;
            }
            bool alreadyCaptured = ledger.AlreadyCaptured(key);
            EnumSweepColumnAction action = LodSweepDecision.Decide(exists.Classify(cx, cz), alreadyCaptured);
            bool frontier = action == EnumSweepColumnAction.Frontier;
            bool recoverFrontier = frontier && DirectImport is { AllowFrontier: true, Accepting: true };

            // A direct admission costs no engine load allowance. A live interior column can
            // still use the loader; a live frontier column is skipped. Full holds the order.
            EnumDirectAdmit admit = EnumDirectAdmit.Off;
            if ((action == EnumSweepColumnAction.Load || (recoverFrontier && !alreadyCaptured))
                && DirectImport is { Accepting: true } direct)
            {
                admit = !frontier && fallbackQueue.Count >= MaxFallbackQueue
                    ? EnumDirectAdmit.Full
                    : direct.Check(cx, cz);
                if (admit == EnumDirectAdmit.Full) break;
            }

            if (LodSweepDecision.CostsAllowance(action) && admit != EnumDirectAdmit.Admit
                && loaded >= allowance)
            {
                // When direct import is active and refused this column only because the live
                // game owns it, park it in fallbackQueue (paced by engine allowance) rather than
                // head-of-line blocking every dormant column behind it in loadOrder.
                if (admit == EnumDirectAdmit.Live && fallbackQueue.Count < MaxFallbackQueue)
                {
                    loadOrder.Advance();
                    importTally.Add(key);
                    if (LodSweepDecision.RegistersSnowCandidate(action))
                        snowRefresh.Add(cx, cz, chunksPerRegion);
                    if (fallbackQueued.Add(key)) fallbackQueue.Enqueue(key);
                    continue;
                }
                // This column needs a real load and the rate has none left. Leave it unvisited
                // so the next tick starts here, and stop: everything after it is further from
                // the players and can wait its turn.
                break;
            }
            loadOrder.Advance();

            // Reconcile the estimate with the current neighbourhood and the chosen path.
            // Add is idempotent for columns already counted by the plan.
            if (action == EnumSweepColumnAction.Load) importTally.Add(key);
            else if (!frontier) importTally.Remove(key);

            // One registration for every outcome that owns real terrain, driven by the rule
            // rather than repeated down each branch. A branch that forgot it would silently
            // stop distant snow maintenance reaching that ground.
            if (LodSweepDecision.RegistersSnowCandidate(action))
                snowRefresh.Add(cx, cz, chunksPerRegion);

            // Not in the savegame: the sweep indexes what exists and creates nothing, so
            // there is no work here. Generation (/dlgen) is the feature that acts on this.
            if (action == EnumSweepColumnAction.Nothing) continue;

            // On the frontier of explored terrain. A load here would generate whatever is
            // missing beside it - the one thing this must not do. Ordinary exploration may
            // fill that neighbourhood later, and its load event then captures it.
            if (frontier)
            {
                frontierSeen.Add(key);
                if (!alreadyCaptured) frontierPool++;
                if (admit == EnumDirectAdmit.Admit)
                {
                    if (DirectImport!.Mode == EnumDirectImportMode.Enabled) importTally.Add(key);
                    else importTally.Remove(key);
                    DirectImport.Admit(cx, cz, ledger.SavegamePrint(key), isFrontier: true);
                    DirectAdmitted++;
                }
                else
                {
                    importTally.Remove(key);
                    if (recoverFrontier && alreadyCaptured) SkippedUnchanged++;
                    else SkippedEdge++;
                }
                continue;
            }

            // The savegame holds exactly what this cache already proved it captured, so
            // there is nothing to load. This does not consume the rate allowance: a skip
            // costs a dictionary lookup, not a chunk load.
            if (action == EnumSweepColumnAction.AlreadyCaptured)
            {
                SkippedUnchanged++;
                continue;
            }

            if (admit == EnumDirectAdmit.Admit)
            {
                // Read privately; nothing is loaded. Counted until its claim commits with its row.
                DirectImport!.Admit(cx, cz, ledger.SavegamePrint(key));
                DirectAdmitted++;
                continue;
            }

            // Not KeepLoaded: each column needs to pass through capture once, not stay
            // resident. A world worth sweeping is far more terrain than fits in memory.
            // ChunkLoadOptions.OnLoaded invokes immediately when already fully loaded and waits
            // for all vertical chunks when metadata-only or cold, so every submission gets a fresh
            // capture without racing GetMapChunk.
            issuedSweepLoad = true;
            if (rememberFingerprint != null) ledger.Submitted(key, captureSequence?.Invoke() ?? 0);
            RequestSweepColumn(cx, cz);
            LodHitchActivity.CountSweepLoad();
            Loaded++;
            loaded++;

            // Counted when the capture is durable (CommitDurableFingerprints). With nothing to
            // follow it to, the submitted load is the only completion there will be.
            if (!TracksCompletion) NoteImportCompleted(key);
        }
        loadAllowance.Spend(loaded);
        importRate.Note(monotonicClock(), importCompleted);
        // Only a held tick draws on the floor. Leaving it untouched otherwise keeps its own
        // credit capped at one tick's share, so resuming after a long hold cannot burst.
        if (playerHeld)
        {
            floorAllowance.Spend(loaded);
            PlayerHoldFloorLoads += loaded;
        }

        ReportLoadProgress();

        if (!loadOrder.Finished || snowPending != null) return;
        if (!StepDrain(now)) return;

        // The promise gets measured before it gets announced: re-probe a sample of the
        // positions that did not exist, and report the result on the finish line. The sample
        // sits beside the frontier, which is where a load that reached too far would show.
        verifying = true;
        new LodAbsenceVerifier(sapi,
            exists.AbsentBesideFrontier(frontierSeen, LodAbsenceVerifier.MaxSample,
                LodAbsenceVerifier.AwayFromPlayers(sapi)),
            Finish).Start();
    }

    void ReportLoadProgress()
    {
        int percent = loadOrder.Total == 0 ? 100 : loadOrder.Visited * 100 / loadOrder.Total;
        if (percent < reported + 10) return;
        reported = percent - percent % 10;
        logger.Detail("Savegame sweep: loaded {0}% ({1} columns, {2} skipped as edge)",
            reported, Loaded, SkippedEdge);
    }

    /// <summary>
    /// The load pass's direct-import half, for the singleplayer pause pump (server main thread,
    /// game suspended). It takes direct-import outcomes, walks the order exactly as
    /// <see cref="StepLoad"/> does and admits dormant columns, but never asks the engine for
    /// anything: no load, no fallback load, no player or world-generation reads, no absence
    /// verification, snow, audit or claim-refresh work. A live interior column is parked on the
    /// fallback queue for the unpaused sweep to load; any other column that would need the
    /// engine, or a full import, holds the order where it is. Draining and finishing are left to
    /// the ordinary tick after unpausing.
    /// </summary>
    internal void StepPausedDirectImport()
    {
        if (!active || Done || verifying
            || DirectImport is not { Accepting: true } direct) return;

        if (AwaitingSavegameIndex)
        {
            if (savegameIndex?.TryTake(out LodSavegameIndexResult? indexed) != true || indexed == null) return;
            AdoptSavegameIndex(indexed);
            loadOrder.Begin(BeginPlan(), new[] { (spawnCx, spawnCz) });
            needsUnpausedResort = true;
        }
        if (Probing) return;

        DrainDirectOutcomes();
        if (!StepPlanning()) return;
        loadOrder.Collect();

        var tickBudget = new LodWorkBudget(TickWorkBudgetMs);
        while (!tickBudget.Expired && loadOrder.TryPeek(out long key))
        {
            int cx = LodColumnMap.KeyCx(key);
            int cz = LodColumnMap.KeyCz(key);
            if (!IsPassFinished(cx, cz))
            {
                loadOrder.Advance();
                importTally.Remove(key);
                continue;
            }
            bool alreadyCaptured = ledger.AlreadyCaptured(key);
            EnumSweepColumnAction action = LodSweepDecision.Decide(exists.Classify(cx, cz), alreadyCaptured);
            bool frontier = action == EnumSweepColumnAction.Frontier;
            bool recoverFrontier = frontier && direct.AllowFrontier;

            EnumDirectAdmit admit = EnumDirectAdmit.Off;
            if (action == EnumSweepColumnAction.Load || (recoverFrontier && !alreadyCaptured))
            {
                admit = !frontier && fallbackQueue.Count >= MaxFallbackQueue
                    ? EnumDirectAdmit.Full
                    : direct.Check(cx, cz, paused: true);
                if (admit == EnumDirectAdmit.Full) break;
            }

            if (action == EnumSweepColumnAction.Load && admit == EnumDirectAdmit.Live)
            {
                // Parked for the unpaused sweep's loader; never loaded from here.
                if (fallbackQueue.Count >= MaxFallbackQueue) break;
                loadOrder.Advance();
                importTally.Add(key);
                if (LodSweepDecision.RegistersSnowCandidate(action))
                    snowRefresh.Add(cx, cz, chunksPerRegion);
                if (fallbackQueued.Add(key)) fallbackQueue.Enqueue(key);
                continue;
            }
            // Anything else a load would need waits for the engine, after unpausing.
            if (action == EnumSweepColumnAction.Load && admit != EnumDirectAdmit.Admit) break;
            loadOrder.Advance();

            if (action == EnumSweepColumnAction.Load) importTally.Add(key);
            else if (!frontier) importTally.Remove(key);
            if (LodSweepDecision.RegistersSnowCandidate(action))
                snowRefresh.Add(cx, cz, chunksPerRegion);

            if (action == EnumSweepColumnAction.Nothing) continue;

            if (frontier)
            {
                frontierSeen.Add(key);
                if (!alreadyCaptured) frontierPool++;
                if (admit == EnumDirectAdmit.Admit)
                {
                    if (direct.Mode == EnumDirectImportMode.Enabled) importTally.Add(key);
                    else importTally.Remove(key);
                    direct.Admit(cx, cz, ledger.SavegamePrint(key), isFrontier: true, paused: true);
                    DirectAdmitted++;
                }
                else
                {
                    importTally.Remove(key);
                    if (recoverFrontier && alreadyCaptured) SkippedUnchanged++;
                    else SkippedEdge++;
                }
                continue;
            }

            if (action == EnumSweepColumnAction.AlreadyCaptured)
            {
                SkippedUnchanged++;
                continue;
            }

            // Only an admitted Load reaches here.
            direct.Admit(cx, cz, ledger.SavegamePrint(key), paused: true);
            DirectAdmitted++;
        }
        importRate.Note(monotonicClock(), importCompleted);
        ReportLoadProgress();
    }

    void Finish(LodAbsenceVerifier verified)
    {
        // Set when the absence verifier started, and until 2026-09-20 never cleared. Step()
        // begins with `if (!active || verifying) return;`, so every tick after the startup
        // sweep returned immediately and forever: automatic dormant-terrain snow refresh,
        // its canary and its regional campaigns have never run once in any released build
        // (introduced 0596d30, 2026-08-02, and present in the accepted 0.4.64 baseline).
        // Nothing logged it, because the status line reads state rather than work.
        verifying = false;
        Done = true;
        PrimeSnowActivity();
        nextSnowPollMs = sapi.World.ElapsedMilliseconds + SnowPollIntervalMs;

        EnumSweepAbsenceResult absenceResult = ClassifyAbsenceResult(
            verified.Regrown, otherGenerationQueuePeak);
        if (absenceResult == EnumSweepAbsenceResult.Unsafe)
        {
            logger.Warning(
                "Savegame sweep: {0} of {1} sampled positions that did not exist before the "
                + "sweep now exist. The sweep must generate nothing, so worldgen on this "
                + "server reaches further than the measured safe neighbourhood - a worldgen "
                + "mod is the likely cause. Consider SweepSavegame: false here, and please "
                + "report this.", verified.Regrown, verified.Checked);
        }

        string absenceDescription = absenceResult == EnumSweepAbsenceResult.Inconclusive
            ? $"Absence check inconclusive: {verified.Regrown} of {verified.Checked} sampled "
                + "positions that were absent now exist, but the engine's generation/load queue "
                + $"was already active before the sweep issued any loads (peak {otherGenerationQueuePeak})"
            : verified.Describe();
        string generationDescription = absenceResult == EnumSweepAbsenceResult.Inconclusive
            ? "the sweep requested only terrain that already existed"
            : "nothing generated";

        logger.Notification(
            "Savegame sweep finished: {0} columns loaded from terrain that already existed, "
            + "{1} skipped on the frontier, {2}. {3}. Capture continues in the background; "
            + "the cache is complete once no columns remain queued. {4}",
            Loaded, SkippedEdge, generationDescription, absenceDescription,
            AutomaticSnowRefresh
                ? $"Automatic snow refresh is watching {snowRefresh.Count} existing columns "
                    + $"in {snowRefresh.RegionCount} map regions; weather changes create finite "
                    + $"regional campaigns at up to {refreshPerSecond}/s."
                : "Automatic snow refresh is disabled.");
        if (DirectImport is { AllowFrontier: true } direct)
            logger.Detail("Savegame sweep frontier recovery: {0}; {1}", FrontierRecoveryStatus, direct.Status);

        // The listener is not stopped here. Stopping ends it, and with it the audit, the claim
        // refresh and the capture tracking: Step stops it once ShouldStopAfterStartup(
        // AutomaticSnowRefresh, auditPerSecond, UsedSavegameIndex) holds and nothing is pending.
    }

    /// <summary>
    /// Whether the sweep's tick listener ends once the startup sweep is finished: only when
    /// neither background arm has anything left to do. Snow refresh runs on that listener, and so
    /// does the audit, which exists only when the savegame was read directly.
    /// </summary>
    internal static bool ShouldStopAfterStartup(
        bool automaticSnowRefresh, int auditPerSecond, bool usedSavegameIndex) =>
        !automaticSnowRefresh && !(auditPerSecond > 0 && usedSavegameIndex);

    /// <summary>
    /// The engine's public count contains both loads and generation requests. It is therefore
    /// independent evidence only until this sweep submits its first load. During the probe pass
    /// the sweep submits database-existence tests, not chunk-column requests, so a non-zero value
    /// then proves some other activity had the engine queue in use. That makes later growth
    /// impossible to attribute to the sweep and turns a warning into an inconclusive result.
    /// </summary>
    void ObserveOtherGenerationQueue()
    {
        if (issuedSweepLoad) return;
        otherGenerationQueuePeak = Math.Max(
            otherGenerationQueuePeak, sapi.WorldManager.CurrentGeneratingChunkCount);
    }

    internal static EnumSweepAbsenceResult ClassifyAbsenceResult(
        int regrown, int otherGenerationQueuePeak)
    {
        if (regrown <= 0) return EnumSweepAbsenceResult.Verified;
        return otherGenerationQueuePeak > 0
            ? EnumSweepAbsenceResult.Inconclusive
            : EnumSweepAbsenceResult.Unsafe;
    }

    /// <summary>
    /// Learn about terrain generated or loaded after the initial probe. Chunk-load events are
    /// on the server thread, the same owner as Step, so both collections stay single-threaded.
    /// Unbounded since the sweep stopped being a square around spawn: a loaded column exists
    /// wherever it is, and the safety rule still treats any neighbour nobody has seen as missing.
    /// </summary>
    public void ObserveLoadedColumn(int cx, int cz)
    {
        if (!active) return;
        exists.Add(cx, cz);
        if (!AwaitingSavegameIndex && IsPassFinished(cx, cz)) snowRefresh.Add(cx, cz, chunksPerRegion);
        if (Done && weather != null)
        {
            QueueWeatherPoll(LodColumnMap.Key(
                FloorDiv(cx, chunksPerRegion), FloorDiv(cz, chunksPerRegion)));
        }
    }

    /// <summary>
    /// Learn the authoritative result of a loaded-column capture. This is not a capability
    /// test: zero covered columns simply means bare right now, not "cannot ever snow".
    /// </summary>
    public void ObserveSnowState(int cx, int cz, int observedColumns, int coveredColumns)
    {
        if (!active) return;
        snowRefresh.Observe(cx, cz, observedColumns, coveredColumns);
    }

    void StepSnowSignals()
    {
        if (!AutomaticSnowRefresh) return;

        long now = sapi.World.ElapsedMilliseconds;
        double nowHours = sapi.World.Calendar.TotalHours;
        if (!double.IsNaN(lastSnowCalendarHours))
        {
            double deltaHours = nowHours - lastSnowCalendarHours;
            if (deltaHours > SnowCalendarJumpHours)
            {
                // Sleeping or /time set forward: start a fresh equal-priority wake round so
                // dormant regions nearest online players are woken first, and poll right away.
                snowRefresh.BeginPriorityRound();
                nextSnowPollMs = now;
                canaryWakeDue = true;
                logger.Detail(
                    "Savegame sweep: calendar advanced {0:F1}h (sleep or /time set); re-prioritising snow refresh nearest players.",
                    deltaHours);
            }
            else if (deltaHours < -1.0)
            {
                // Keep the consumed weather snapshot watermark on rewind: lowering it while
                // retaining Levels would replay already-counted snapshots in vanilla's ring.
                logger.Detail(
                    "Savegame sweep: calendar rewound {0:F1}h; keeping weather snapshot watermark.",
                    -deltaHours);
            }
        }
        lastSnowCalendarHours = nowHours;

        if (now >= nextSnowPollMs)
        {
            nextSnowPollMs = now + SnowPollIntervalMs;
            ScheduleActiveWeatherPolls();
            canaryWakeDue = true;
        }

        snowRefresh.PollInFlightWakes(
            now,
            SnowWakeLoadTimeoutMs,
            regionKey => sapi.WorldManager.GetMapRegion(regionKey) != null,
            QueueWeatherPoll,
            () => canaryWakeDue = true);

        if (canaryWakeDue)
        {
            TryWakeOneDormantRegion(now);
        }

        PollOneWeatherRegion();
    }

    int SnowRefreshAllowance(long now, out bool playerHeld)
    {
        int allowance = LoadsAllowed(
            refreshAllowance.Available(now, refreshPerSecond),
            captureBacklog(), sapi.WorldManager.CurrentGeneratingChunkCount);
        playerHeld = playerTerrainActivity.MustYield(now);
        if (playerHeld)
        {
            allowance = Math.Min(allowance,
                floorAllowance.Available(now, FloorPerSecond(refreshPerSecond)));
        }
        return allowance;
    }

    void SpendSnowRefreshAllowance(int count, bool playerHeld)
    {
        if (count <= 0) return;
        refreshAllowance.Spend(count);
        if (playerHeld) floorAllowance.Spend(count);
    }

    void PrimeSnowActivity()
    {
        if (!AutomaticSnowRefresh) return;

        double now = sapi.World.Calendar.TotalHours;
        for (int i = 0; i < snowRefresh.RegionCount; i++)
        {
            if (!snowRefresh.TryRegionAt(i, out int rx, out int rz, out _, out _)) continue;
            long key = LodColumnMap.Key(rx, rz);
            double latest = weather!.weatherSimByMapRegion.TryGetValue(key, out WeatherSimulationRegion? sim)
                ? LatestSnapshotHours(sim, now)
                : now;
            snowActivity.Prime(key, latest);
        }
    }

    void ScheduleActiveWeatherPolls()
    {
        // The weather dictionary retains stale simulations until the next world save.
        // AllLoadedMapRegions is the set vanilla actually advances every 200 ms.
        foreach (long key in sapi.WorldManager.AllLoadedMapRegions.Keys)
        {
            if (snowRefresh.ContainsRegion(key)
                && weather!.weatherSimByMapRegion.ContainsKey(key)) QueueWeatherPoll(key);
        }
    }

    /// <summary>
    /// Vanilla advances snow history only for loaded map regions. One safe canary column per
    /// poll wakes the nearest unloaded dormant region in the current wake round, sharing the
    /// snow refresh admission allowance with recaptures so a canary never stacks onto worldgen
    /// or player streaming. If admission is currently denied, <see cref="canaryWakeDue"/> stays
    /// armed and retries as soon as credit returns instead of waiting another 30 seconds.
    /// </summary>
    const long SnowWakePendingTimeoutMs = 60_000;
    const long SnowWakeLoadTimeoutMs = 15_000;

    void TryWakeOneDormantRegion(long now)
    {
        if (SnowRefreshAllowance(now, out bool playerHeld) <= 0) return;

        (int Cx, int Cz)[] targets = LoadTargets();
        DormantPickResult picked = snowRefresh.TryPickDormantRegion(
            targets,
            regionKey => sapi.WorldManager.GetMapRegion(regionKey) != null,
            (candidateX, candidateZ) =>
                IsPassFinished(candidateX, candidateZ)
                && exists.Classify(candidateX, candidateZ) == EnumColumnAction.Load,
            QueueWeatherPoll,
            MaxCanarySafetyChecksPerTick,
            now,
            SnowWakePendingTimeoutMs,
            out long pickedRegion, out int cx, out int cz);
        if (picked != DormantPickResult.Picked)
        {
            // Keep canaryWakeDue armed when the per-tick safety check cap hit mid-region so the
            // next tick resumes from the saved scan cursor without waiting another 30 seconds.
            if (picked == DormantPickResult.NoEligibleRegions) canaryWakeDue = false;
            return;
        }

        canaryWakeDue = false;
        if (sapi.WorldManager.GetMapChunk(cx, cz) != null)
        {
            // Already resident in chunk memory; let PollInFlightWakes transition Requested -> Resident.
            return;
        }

        // Do NOT queue PollOneWeatherRegion synchronously here: the load is asynchronous, so
        // PollInFlightWakes watches Requested -> Resident and queues the poll once resident.
        sapi.WorldManager.LoadChunkColumnPriority(cx, cz);
        LodHitchActivity.CountSnowRefreshLoad();
        SpendSnowRefreshAllowance(1, playerHeld);
        SnowProbes++;
    }

    void QueueWeatherPoll(long regionKey)
    {
        if (weatherPollPending.Add(regionKey)) weatherPollQueue.Enqueue(regionKey);
    }

    void PollOneWeatherRegion()
    {
        if (!weatherPollQueue.TryDequeue(out long regionKey)) return;
        weatherPollPending.Remove(regionKey);
        if (!weather!.weatherSimByMapRegion.TryGetValue(
                regionKey, out WeatherSimulationRegion? sim))
        {
            // Canary load is still in flight if the map region is absent; let timeout handle a drop.
            if (sapi.WorldManager.GetMapRegion(regionKey) != null) QueueWeatherPoll(regionKey);
            return;
        }

        // A newly woken region advances at most 480 missed game-hours per vanilla weather
        // tick. Do not launch loads from a partial history: vanilla's immediate chunk snow
        // update also refuses while this gap exceeds one hour. Revisit on a later 50 ms tick
        // only while the map region is still resident and therefore making progress; if it
        // unloaded mid-catchup, clear its wake-pending flag so it wakes again in this round.
        if (sapi.World.Calendar.TotalHours - sim.LastUpdateTotalHours > 1)
        {
            if (sapi.WorldManager.GetMapRegion(regionKey) != null)
            {
                QueueWeatherPoll(regionKey);
            }
            else if (snowRefresh.IsWakeResident(regionKey))
            {
                snowRefresh.ClearRegionWakePending(regionKey, sapi.World.ElapsedMilliseconds);
                canaryWakeDue = true;
            }
            return;
        }

        // Region caught up to within 1 game-hour: advance its wake round only if it was woken.
        snowRefresh.MarkRegionCaughtUp(regionKey);

        double lastHours = snowActivity.LastSnapshotHours(regionKey);
        snapshotScratch.Clear();
        bool historyTruncated = false;
        lock (WeatherSimulationRegion.snowAccumSnapshotLock)
        {
            int length = sim.SnowAccumSnapshots.Length;
            int index = sim.SnowAccumSnapshots.EndPosition - 1;
            if (index < 0) index += length;
            for (int n = 0; n < length; n++)
            {
                SnowAccumSnapshot? snapshot = sim.SnowAccumSnapshots[index];
                if (snapshot == null || snapshot.TotalHours <= lastHours) break;
                if (snapshotScratch.Count >= MaxSnowSnapshotsPerPoll)
                {
                    historyTruncated = true;
                    break;
                }
                snapshotScratch.Add(snapshot);
                if (--index < 0) index += length;
            }
        }

        float limit = Math.Max(1, weather.GeneralConfig.SnowLayerBlocks.Count) + 0.6f;
        // A time jump larger than vanilla's own 480-hour update slice is rare. One
        // conservative reconciliation in both directions is cheaper and safer than
        // processing a game-year ring in one server tick or guessing what was skipped.
        EnumLodSnowChange change = historyTruncated
            ? EnumLodSnowChange.Accumulating | EnumLodSnowChange.Melting
            : EnumLodSnowChange.None;
        for (int i = snapshotScratch.Count - 1; i >= 0; i--)
        {
            SnowAccumSnapshot snapshot = snapshotScratch[i];
            change |= snowActivity.Observe(regionKey, snapshot.TotalHours,
                snapshot.SnowAccumulationByRegionCorner.Data, limit);
        }

        if (change != EnumLodSnowChange.None)
        {
            snowRefresh.Signal(LodColumnMap.KeyCx(regionKey),
                LodColumnMap.KeyCz(regionKey), change);
        }
    }

    static double LatestSnapshotHours(WeatherSimulationRegion sim, double fallback)
    {
        lock (WeatherSimulationRegion.snowAccumSnapshotLock)
        {
            int length = sim.SnowAccumSnapshots.Length;
            int index = sim.SnowAccumSnapshots.EndPosition - 1;
            if (index < 0) index += length;
            SnowAccumSnapshot? latest = sim.SnowAccumSnapshots[index];
            return latest?.TotalHours ?? fallback;
        }
    }

    void StepRefresh()
    {
        if (!AutomaticSnowRefresh || snowRefresh.Pending == 0) return;

        // The same gates as the load pass, and for the same reason: these are the same
        // engine priority loads, in the same fast lane, competing with the same player
        // terrain. This arm was never gated because it had never run - the bug fixed in
        // Finish meant it could not - so enabling it without these would put an unmeasured
        // ungated load path into the world (G227, G229).
        long now = sapi.World.ElapsedMilliseconds;
        int allowance = SnowRefreshAllowance(now, out bool playerHeld);
        if (allowance <= 0) return;

        (int Cx, int Cz)[] targets = LoadTargets();
        var tickBudget = new LodWorkBudget(TickWorkBudgetMs);
        int examined = 0;
        while (examined < allowance && !tickBudget.Expired
            && snowRefresh.TryNextNearest(targets, MaxRefreshDiscardsPerTick, out int cx, out int cz, out _))
        {
            examined++;

            // Re-prove the neighbourhood for every campaign. A candidate may have been a frontier
            // column at startup, and loading it before ordinary exploration filled the edge
            // would violate the sweep's central promise by invoking worldgen.
            if (!IsPassFinished(cx, cz) || exists.Classify(cx, cz) != EnumColumnAction.Load) continue;

            if (sapi.WorldManager.GetMapChunk(cx, cz) != null)
            {
                // Vanilla already scans resident columns for snow every three seconds. A
                // direct recapture is cheaper and avoids asking the loader for a no-op.
                QueueRefreshCapture(cx, cz);
            }
            else
            {
                // Vanilla's snow accumulator performs its immediate catch-up during the
                // begin-load event, before this completion callback. KeepLoaded stays false
                // so a regional campaign cannot grow RAM.
                sapi.WorldManager.LoadChunkColumnPriority(cx, cz, new ChunkLoadOptions
                {
                    OnLoaded = () => QueueRefreshCapture(cx, cz),
                });
                LodHitchActivity.CountSnowRefreshLoad();
            }
            Refreshed++;
        }
        SpendSnowRefreshAllowance(examined, playerHeld);
    }

    void QueueRefreshCapture(int cx, int cz)
    {
        if (active) queueColumn(cx, cz);
    }

    void RequestSweepColumn(int cx, int cz) =>
        sapi.WorldManager.LoadChunkColumnPriority(cx, cz, new ChunkLoadOptions
        {
            OnLoaded = () => { if (active) queueColumn(cx, cz); },
        });

    static int FloorDiv(int value, int divisor)
    {
        int quotient = value / divisor;
        int remainder = value % divisor;
        return remainder < 0 ? quotient - 1 : quotient;
    }

    /// <summary>Stop the persistent listener before its capture pipeline closes.</summary>
    public void Stop()
    {
        // Before the listener goes: the engine's final save has already been announced, and
        // these columns are captured and durable. Claiming them from the index-time
        // fingerprint is what happened before claims were settled at all, and it beats
        // dropping a whole save interval's worth of proven captures on the floor.
        FlushSettling();
        DirectImport?.Stop();
        auditFrontierQueue.Clear();
        auditFrontierRetries.Clear();

        active = false;
        if (!listenerRegistered) return;
        sapi.Event.UnregisterGameTickListener(listenerId);
        listenerRegistered = false;
    }

    /// <summary>
    /// Everything the sweep's background arms have done, as one number that changes whenever
    /// one of them moves.
    ///
    /// The audit and the dormant-terrain snow refresh only start once the startup sweep is
    /// finished - and the status line used to stop at exactly that point, because the server
    /// only printed one while a job was unfinished. So on 2026-09-20 both ran for nine minutes
    /// on the owner's world and the log recorded nothing at all about either. That is the same
    /// shape as G237, where the snow refresh was dead for six weeks with nothing to say so:
    /// an arm with no voice cannot be checked. The caller prints the status when this moves.
    /// </summary>
    public long BackgroundWorkSignature => AuditsRequested + AuditMismatches + AuditPasses
        + Refreshed + SnowProbes + snowRefresh.Campaigns + snowRefresh.Pending + FrontierCommitted + FrontierDeferred;

    /// <summary>One line for /dlserver; null when no sweep was configured.</summary>
    public string Status => AwaitingSavegameIndex
        ? "sweeping savegame: reading the savegame directly instead of probing the engine"
        : Done
        ? AutomaticSnowRefresh
            ? $"savegame sweep complete ({Loaded} columns loaded, {SkippedUnchanged} already "
                + $"captured, {SkippedEdge} skipped on the frontier); "
                + $"snow refresh {Refreshed} recaptures, {snowRefresh.Pending} pending from "
                + $"{snowRefresh.Campaigns} regional campaigns, {SnowProbes} dormant-region "
                + $"probes over {snowRefresh.Count} candidates at {refreshPerSecond}/s; "
                + AuditStatus + "; " + ClaimStatus + DirectStatus
            : $"savegame sweep complete ({Loaded} columns loaded, {SkippedUnchanged} already captured, {SkippedEdge} skipped on the frontier); {AuditStatus}; {ClaimStatus}{DirectStatus}"
        : verifying
            ? $"savegame sweep verifying: re-probing {Loaded} loads' surroundings" + DirectStatus
        : planning != null
            ? $"sweeping savegame: classifying {planningColumns} explored columns"
        : Probing
            ? probeCentreChosen
                ? $"sweeping savegame: examined {probeIndex}/{ProbeTotal} around {probeCentreName}, {exists.Count} hold terrain"
                : "sweeping savegame: the savegame cannot be read directly, so the engine will be "
                    + "probed around the first player to join; waiting for one"
            : $"sweeping savegame: {loadOrder.Visited}/{loadOrder.Total} explored columns examined, nearest a player first "
                + $"({loadOrder.Sorts} orderings); loaded {Loaded}, {SkippedUnchanged} already captured, {SkippedEdge} skipped on the frontier; "
                + $"held {PlayerActivityYieldTicks} ticks for player movement "
                + $"({PlayerHoldFloorLoads} columns still loaded at the "
                + $"{FloorPerSecond(perSecond)}/s floor) and "
                + $"{EnginePressureYieldTicks} for engine terrain demand; {ClaimStatus}{DirectStatus}";

    /// <summary>One clause for the direct import, empty when it is off.</summary>
    string DirectStatus => DirectImport == null
        ? ""
        : $"; {DirectImport.Status}; sweep saw {DirectAdmitted} admitted, {DirectCommitted} committed, "
            + $"{DirectFallbackLoads} loaded by the game instead, {DirectDeferred} deferred, {DirectFailed} failed, "
            + $"{fallbackQueue.Count} waiting for the game's loader"
            + (DirectImport.AllowFrontier ? $"; {FrontierRecoveryStatus}" : "");

    string FrontierRecoveryStatus => $"startup frontier {frontierStartupCommitted}/{frontierPool} committed, "
        + $"{auditFrontierQueue.Count} audit recaptures queued";

    /// <summary>One clause for the status line; says plainly when the audit is off.</summary>
    string AuditStatus => auditPerSecond <= 0
        ? "background audit off"
        : !UsedSavegameIndex
            ? "background audit unavailable: the savegame read path is not in use"
            : !Done
            // Deliberate: during first adoption almost nothing is captured yet, so there is
            // little to audit and the load pass is doing the real work. Every later start
            // skips most columns and reaches this point in minutes.
            ? "background audit waiting for the startup sweep to finish"
            : $"background audit {AuditsRequested} columns re-read at {auditPerSecond}/s, "
                + $"{AuditMismatches} no longer matched and were queued for recapture, "
                + $"{AuditPasses} full passes over {auditOrder.Count} claims";

    /// <summary>
    /// One clause for how claims are being recorded. Worth its own words because a claim that
    /// describes the wrong moment is invisible otherwise: it costs a reload next start and
    /// nothing says why.
    /// </summary>
    string ClaimStatus =>
        $"claims {FingerprintsRecorded} recorded ({ClaimsRefreshedAfterSave} read back after a "
        + $"world save, {ClaimsCommittedUnsettled} from the startup reading), "
        + $"{settling.Count} waiting for the next save";

    public void ResetPhaseCosts()
    {
        ProbeIssueCost.Reset();
        ProbePublishCost.Reset();
        LoadIssueCost.Reset();
        RefreshIssueCost.Reset();
    }
}

/// <summary>What the sweep's load pass does at one column.</summary>
internal enum EnumSweepColumnAction
{
    /// <summary>Not in the savegame. The sweep creates nothing, so there is no work.</summary>
    Nothing,

    /// <summary>On the frontier of explored terrain; loading it would generate its neighbours.</summary>
    Frontier,

    /// <summary>Held, and the cache already proved it captured exactly this content.</summary>
    AlreadyCaptured,

    /// <summary>Held, and the cache needs it.</summary>
    Load,
}

/// <summary>
/// The load pass's per-column decision, separated from the sweep so the one invariant that
/// fails silently can be tested without a game process.
///
/// That invariant is snow. The dormant-terrain snow candidate set is built from this arm, so
/// any outcome that leaves a column out of it stops distant snow maintenance ever reaching
/// that ground - no error, no log line, just no snow in the distance months later. Adding a
/// skip outcome is exactly how that regression gets introduced, which is why the rule lives
/// here with a check on it rather than as an ordering inside a loop.
/// </summary>
internal static class LodSweepDecision
{
    public static EnumSweepColumnAction Decide(EnumColumnAction classified, bool alreadyCaptured) =>
        classified switch
        {
            EnumColumnAction.Peek => EnumSweepColumnAction.Nothing,
            EnumColumnAction.SkipFrontier => EnumSweepColumnAction.Frontier,
            _ => alreadyCaptured ? EnumSweepColumnAction.AlreadyCaptured : EnumSweepColumnAction.Load,
        };

    /// <summary>
    /// Whether this outcome must register the column as a snow-refresh candidate.
    ///
    /// Everything the savegame actually holds must, including the frontier columns the sweep
    /// refuses to load - ordinary exploration may fill their missing neighbours later - and
    /// including columns skipped because they are already captured, which are precisely the
    /// ground distant snow has to keep reaching.
    /// </summary>
    public static bool RegistersSnowCandidate(EnumSweepColumnAction action) =>
        action != EnumSweepColumnAction.Nothing;

    /// <summary>Whether this outcome spends a column from the rate allowance.</summary>
    public static bool CostsAllowance(EnumSweepColumnAction action) =>
        action == EnumSweepColumnAction.Load;
}

/// <summary>
/// One classification of every column the savegame holds, made before the load pass starts.
///
/// It is the initial estimate's single source of truth and applies the same rule the load pass
/// applies again at dispatch (<see cref="LodSweepDecision"/>), so the two cannot disagree about
/// what counts as work. Only <see cref="LoadKeys"/> is import work; the other lists exist so the
/// things that are not work are not lost: frontier columns feed the absence check, and every real
/// finished column, including matches and edges, stays a snow-maintenance candidate. Game-free.
/// </summary>
internal sealed class LodSweepPlan
{
    /// <summary>Complete neighbourhood and not already captured: the work. In input order.</summary>
    public List<long> LoadKeys { get; } = new();

    /// <summary>Held columns with a missing neighbour; the sweep will refuse to load these.</summary>
    public List<long> FrontierKeys { get; } = new();

    /// <summary>Every eligible snow candidate the savegame holds.</summary>
    public List<long> ExistingKeys { get; } = new();

    /// <summary>Columns skipped because the cache already proved it holds this content.</summary>
    public int AlreadyCapturedCount { get; private set; }

    public int UnfinishedCount { get; private set; }

    /// <summary>
    /// Classifies each key once. A key the map does not hold is ignored: it is not in the
    /// savegame, so it is neither work nor something to maintain.
    /// </summary>
    public static LodSweepPlan Classify(IReadOnlyList<long> keys, LodColumnMap exists,
        LodCaptureLedger ledger, LodColumnMap? finished = null) =>
        Classify(keys, exists, i => ledger.AlreadyCaptured(keys[i]), finished);

    /// <summary>
    /// As above, over a captured-flag array taken beside <paramref name="keys"/> (same index),
    /// so a background thread can classify without touching the owner thread's ledger.
    /// </summary>
    public static LodSweepPlan Classify(IReadOnlyList<long> keys, LodColumnMap exists,
        bool[] alreadyCaptured, LodColumnMap? finished = null) =>
        Classify(keys, exists, i => alreadyCaptured[i], finished);

    static LodSweepPlan Classify(IReadOnlyList<long> keys, LodColumnMap exists,
        System.Func<int, bool> alreadyCaptured, LodColumnMap? finished)
    {
        var plan = new LodSweepPlan();
        for (int i = 0; i < keys.Count; i++)
        {
            long key = keys[i];
            int cx = LodColumnMap.KeyCx(key), cz = LodColumnMap.KeyCz(key);
            if (!exists.Contains(cx, cz)) continue;
            if (finished != null && !finished.Contains(cx, cz))
            {
                plan.UnfinishedCount++;
                continue;
            }

            // Asked first: a column the cache already holds needs no neighbourhood test, which
            // is 81 lookups, and it can never be work either way. Its frontier status is not
            // recorded here; the load pass classifies again at its visit.
            if (alreadyCaptured(i))
            {
                plan.ExistingKeys.Add(key);
                plan.AlreadyCapturedCount++;
                continue;
            }

            EnumSweepColumnAction action = LodSweepDecision.Decide(exists.Classify(cx, cz), false);
            plan.ExistingKeys.Add(key);
            if (action == EnumSweepColumnAction.Load) plan.LoadKeys.Add(key);
            else plan.FrontierKeys.Add(key);
        }
        return plan;
    }

    /// <summary>
    /// Adds every column in <paramref name="observed"/> - columns the game loaded while the
    /// savegame was still being indexed - to <paramref name="indexed"/>, which the index read
    /// before they existed. Returns how many were new to it. The read is a snapshot; replacing
    /// the observed map with it would forget terrain the world has since produced.
    /// </summary>
    public static int MergeObserved(LodColumnMap indexed, LodColumnMap observed)
    {
        int added = 0;
        foreach (long key in observed.KeysSnapshot())
        {
            if (indexed.Add(LodColumnMap.KeyCx(key), LodColumnMap.KeyCz(key))) added++;
        }
        return added;
    }
}

/// <summary>
/// Decides which columns the sweep may skip, and when a submitted column has earned its
/// fingerprint. Deliberately free of game types so the rule is testable without a game
/// process, for the same reason <see cref="LodColumnMap"/> is: both of its mistakes are
/// silent, and both would be discovered as missing distant terrain months later.
///
/// The two fingerprints it compares are different facts. One is what the savegame holds
/// now; the other is what this cache last *proved* it captured. Skipping needs both, and a
/// column earns the second only when its capture reached the durable row - never when its
/// savegame row was read (G232).
/// </summary>
internal sealed class LodCaptureLedger
{
    readonly Dictionary<long, ulong> captured;
    // The savegame fingerprint read at index time, or null for a column that had none (it was
    // not in the startup read, or the read path never ran). Null is "unknown", never zero.
    // Captured is false from submission until a fresh capture of that column has been applied
    // (MarkCaptured): a durable row seen before then is the previous capture, not this one.
    readonly Dictionary<long, AwaitedColumn> awaiting = new();
    readonly List<long> scratch = new();

    readonly record struct AwaitedColumn(ulong? Print, bool Captured, long SubmittedAfterSequence);
    Dictionary<long, ulong> savegame = new();

    public LodCaptureLedger(Dictionary<long, ulong>? captured = null) =>
        this.captured = captured ?? new Dictionary<long, ulong>();

    /// <summary>Adopt the whole-world savegame index once it has been read.</summary>
    public void SetSavegame(Dictionary<long, ulong> prints) => savegame = prints;

    /// <summary>Columns submitted for capture that have not yet proved durable.</summary>
    public int Pending => awaiting.Count;

    /// <summary>Whether this column was submitted for capture and is not yet durable.</summary>
    public bool IsAwaiting(long key) => awaiting.ContainsKey(key);

    /// <summary>The savegame fingerprint the index read for this column, or null when unknown.</summary>
    public ulong? SavegamePrint(long key) => savegame.TryGetValue(key, out ulong print) ? print : null;

    /// <summary>How many columns the savegame holds that this cache has already captured.</summary>
    public int AlreadyCapturedCount
    {
        get
        {
            int matched = 0;
            foreach ((long key, ulong print) in savegame)
            {
                if (captured.TryGetValue(key, out ulong held) && held == print) matched++;
            }
            return matched;
        }
    }

    /// <summary>
    /// True when the cache holds exactly this savegame content. Either fingerprint being
    /// unknown means "assume changed", which is the behaviour that existed before any of
    /// this: an unread savegame or an unproven capture may never cause a skip.
    /// </summary>
    public bool AlreadyCaptured(long key) =>
        savegame.TryGetValue(key, out ulong current)
        && captured.TryGetValue(key, out ulong held)
        && held == current;

    /// <summary>
    /// Remember that a column was submitted for capture, at its savegame content when that is
    /// known. A column with no index-time fingerprint is tracked all the same - so its
    /// durability is seen and it can settle through a post-save re-read - but it carries no hash,
    /// and is never fingerprinted from thin air: nothing is claimed from it unless a fresh read
    /// supplies one.
    /// </summary>
    public void Submitted(long key, long afterSequence = 0) =>
        awaiting[key] = new AwaitedColumn(
            savegame.TryGetValue(key, out ulong print) ? print : null, false, afterSequence);

    /// <summary>
    /// A fresh capture of this column has been applied by the pipeline at
    /// <paramref name="sequence"/>. Only a capture scheduled strictly after the submission
    /// (<c>sequence &gt; SubmittedAfterSequence</c>) may satisfy it: an older in-flight capture
    /// landing after submission must never credit a stale row. A key that was not submitted is
    /// ignored.
    /// </summary>
    public void MarkCaptured(long key, long sequence = long.MaxValue)
    {
        if (awaiting.TryGetValue(key, out AwaitedColumn held) && !held.Captured
            && sequence > held.SubmittedAfterSequence)
        {
            awaiting[key] = held with { Captured = true };
        }
    }

    /// <summary>
    /// Gives up on every submission still waiting, leaving each unclaimed and so retried by the
    /// next session. Returns how many were dropped.
    /// </summary>
    public int AbandonAwaiting()
    {
        int dropped = awaiting.Count;
        awaiting.Clear();
        return dropped;
    }

    /// <summary>
    /// Columns this cache currently claims to hold, in a stable order. These are exactly
    /// the claims an audit exists to check: a column with no claim has nothing to disprove.
    /// </summary>
    public List<long> CapturedKeys()
    {
        var keys = new List<long>(captured.Keys);
        keys.Sort();
        return keys;
    }

    /// <summary>
    /// True when this cache claims a proven capture and the savegame no longer agrees.
    ///
    /// A column with no claim is not a mismatch. It is simply uncaptured, which the ordinary
    /// load pass already handles, and treating it as an audit failure would make the audit
    /// re-report the entire uncaptured world forever.
    /// </summary>
    public bool Disagrees(long key, ulong current) =>
        captured.TryGetValue(key, out ulong held) && held != current;

    /// <summary>Record what the savegame holds now, after the audit re-read it.</summary>
    public void UpdateSavegame(long key, ulong current) => savegame[key] = current;

    /// <summary>
    /// Drop a claim. The column stops being skippable immediately, so nothing relies on the
    /// stale capture while its recapture is in flight.
    /// </summary>
    public void Forget(long key) => captured.Remove(key);

    /// <summary>
    /// Hands up to <paramref name="max"/> submitted columns whose capture is now durable to
    /// <paramref name="take"/>, with the savegame fingerprint read when they were submitted.
    /// A column that never becomes durable is never handed over and simply waits; the next
    /// world start examines it again, which is the safe direction.
    ///
    /// Taking is not claiming. The caller decides which fingerprint the claim should carry -
    /// the one read at index time, or a fresher one read after the world saved - and calls
    /// <see cref="Claim"/> when it has it.
    /// </summary>
    public int TakeDurable(System.Func<long, bool> durable, int max, Action<long, ulong> take) =>
        TakeDurableEntries(durable, max, (key, print) =>
        {
            // A column without an index-time fingerprint has nothing for this form to claim.
            if (print is ulong held) take(key, held);
        });

    /// <summary>
    /// As <see cref="TakeDurable"/>, but hands over every durable column, with a null
    /// fingerprint for one that was submitted without an index-time reading. Returns how many
    /// columns left the waiting set.
    /// </summary>
    public int TakeDurableEntries(System.Func<long, bool> durable, int max, Action<long, ulong?> take)
    {
        if (awaiting.Count == 0) return 0;

        scratch.Clear();
        foreach ((long key, AwaitedColumn column) in awaiting)
        {
            if (scratch.Count >= max) break;
            if (column.Captured && durable(key)) scratch.Add(key);
        }

        foreach (long key in scratch)
        {
            ulong? print = awaiting[key].Print;
            awaiting.Remove(key);
            take(key, print);
        }
        return scratch.Count;
    }

    /// <summary>
    /// Records that this cache holds the column at exactly that savegame content, so the
    /// sweep may skip it while the savegame still says the same thing.
    ///
    /// Both halves move together on purpose: the skip test compares what the savegame says
    /// against what this cache claims, and leaving the savegame side at an older reading
    /// would make the column look changed for the rest of the session.
    /// </summary>
    public void Claim(long key, ulong print)
    {
        savegame[key] = print;
        captured[key] = print;
    }
}

/// <summary>
/// The order the sweep's load pass visits explored columns in: nearest an online player first,
/// or nearest spawn while nobody is online, re-sorted as players move.
///
/// Until 0.5.1 the pass walked a fixed square around spawn, 4,096 blocks out, and stopped at its
/// edge - so land explored further away never reached the cache at all, however long the server
/// ran (a player report, 2026-10-21). It now visits every column the savegame holds, and the
/// order is what keeps that useful: the land somebody can see arrives first.
///
/// The sort runs off the server thread. A world played for years can hold hundreds of thousands
/// of columns, and sorting that many is tens of milliseconds the tick cannot spare. While a sort
/// is running the pass carries on in the old order; whatever it visits in the meantime is
/// remembered and skipped when the new order arrives, so nothing is visited twice. Game-free so
/// that rule can be checked without a game process.
/// </summary>
internal sealed class LodSweepOrder
{
    long[] order = Array.Empty<long>();
    int cursor;

    /// <summary>Visited before the current order was swapped in; read by the sorting thread too.</summary>
    HashSet<long>? skip;
    HashSet<long>? visitedWhileSorting;
    Task<long[]>? sorting;
    long[]? initialKeys;
    (int Cx, int Cz)[] sortedFor = Array.Empty<(int, int)>();

    /// <summary>Columns in the pass when it started.</summary>
    public int Total { get; private set; }

    /// <summary>Columns the pass has decided about so far.</summary>
    public int Visited { get; private set; }

    /// <summary>Orders swapped in, the first one included.</summary>
    public long Sorts { get; private set; }

    /// <summary>Why the last sort failed, if one did; the pass then keeps its previous order.</summary>
    public Exception? LastError { get; private set; }

    /// <summary>Marks <see cref="LastError"/> as reported.</summary>
    public void ClearError() => LastError = null;

    /// <summary>True when nothing is left to visit and no sort is still running.</summary>
    public bool Finished => sorting == null && !TryPeek(out _);

    /// <summary>Starts the pass over <paramref name="keys"/>, which the sorting thread then owns.</summary>
    public void Begin(long[] keys, (int Cx, int Cz)[] targets)
    {
        Total = keys.Length;
        Visited = 0;
        order = Array.Empty<long>();
        cursor = 0;
        skip = null;
        initialKeys = keys;
        StartSort(keys, 0, null, targets);
    }

    /// <summary>
    /// True when the targets have changed enough to be worth a new order: someone joined or
    /// left, or someone is now more than <paramref name="moveChunks"/> from every position the
    /// current order was sorted for.
    /// </summary>
    public bool WantsResort((int Cx, int Cz)[] targets, int moveChunks)
    {
        if (sorting != null) return false;
        if (targets.Length != sortedFor.Length) return true;
        foreach ((int cx, int cz) in targets)
        {
            bool near = false;
            foreach ((int sx, int sz) in sortedFor)
            {
                if (Math.Abs((long)cx - sx) <= moveChunks && Math.Abs((long)cz - sz) <= moveChunks)
                {
                    near = true;
                    break;
                }
            }
            if (!near) return true;
        }
        return false;
    }

    /// <summary>Sorts what is left for new targets; the current order serves until it is ready.</summary>
    public void Resort((int Cx, int Cz)[] targets)
    {
        // Resuming before the spawn sort lands can replace it immediately.
        if (initialKeys != null) StartSort(initialKeys, 0, null, targets);
        else if (sorting == null) StartSort(order, cursor, skip, targets);
    }

    void StartSort(long[] from, int start, HashSet<long>? alreadyVisited, (int Cx, int Cz)[] targets)
    {
        sortedFor = targets;
        visitedWhileSorting = new HashSet<long>();
        sorting = Task.Run(() => SortRemaining(from, start, alreadyVisited, targets));
    }

    /// <summary>Swaps in a finished sort. Call once per tick, before visiting anything.</summary>
    public void Collect()
    {
        if (sorting == null || !sorting.IsCompleted) return;

        if (sorting.IsCompletedSuccessfully)
        {
            order = sorting.Result;
            cursor = 0;
            skip = visitedWhileSorting;
            Sorts++;
        }
        else
        {
            LastError = sorting.Exception?.GetBaseException();
        }
        sorting = null;
        initialKeys = null;
        visitedWhileSorting = null;
    }

    /// <summary>The next column to decide about, without consuming it.</summary>
    public bool TryPeek(out long key)
    {
        while (cursor < order.Length)
        {
            key = order[cursor];
            if (skip == null || !skip.Contains(key)) return true;
            cursor++;
        }
        key = 0;
        return false;
    }

    /// <summary>Consumes the column <see cref="TryPeek"/> returned.</summary>
    public void Advance()
    {
        visitedWhileSorting?.Add(order[cursor]);
        cursor++;
        Visited++;
    }

    /// <summary>
    /// What is left of <paramref name="from"/> after <paramref name="start"/>, without the
    /// already-visited columns, with every section's columns adjacent. Each section's closest
    /// remaining column to any target sets its priority.
    /// </summary>
    internal static long[] SortRemaining(long[] from, int start, HashSet<long>? alreadyVisited,
        (int Cx, int Cz)[] targets)
    {
        var remaining = new List<(long Section, long Column)>(Math.Max(0, from.Length - start));
        var sectionDistances = new Dictionary<long, long>();
        for (int i = start; i < from.Length; i++)
        {
            long column = from[i];
            if (alreadyVisited?.Contains(column) == true) continue;
            int cx = LodColumnMap.KeyCx(column), cz = LodColumnMap.KeyCz(column);
            long section = LodWorldGenSections.KeyForChunk(cx, cz);
            remaining.Add((section, column));
            long nearest = sectionDistances.GetValueOrDefault(section, long.MaxValue);
            foreach ((int tx, int tz) in targets)
            {
                long dx = (long)cx - tx, dz = (long)cz - tz;
                nearest = Math.Min(nearest, dx * dx + dz * dz);
            }
            sectionDistances[section] = nearest;
        }
        return remaining.OrderBy(entry => sectionDistances[entry.Section])
            .ThenBy(entry => entry.Section)
            .ThenBy(entry => entry.Column)
            .Select(entry => entry.Column)
            .ToArray();
    }
}

/// <summary>
/// Tracks terrain-streaming activity without allocating per tick. A new/rejoining player or a
/// chunk-boundary crossing gets a short quiet window in which the background sweep issues no
/// priority loads. Multiple players naturally extend the window whenever any one keeps moving.
/// </summary>
internal sealed class LodPlayerTerrainActivity
{
    public const long QuietMilliseconds = 5_000;

    readonly Dictionary<string, Observation> players = new();
    long sample;
    long lastActivityMilliseconds = long.MinValue;

    public void BeginSample() => sample++;

    public void Observe(string playerUid, int cx, int cz, long nowMilliseconds)
    {
        bool continuouslyPresent = players.TryGetValue(playerUid, out Observation previous)
            && previous.Sample == sample - 1;
        if (!continuouslyPresent || previous.Cx != cx || previous.Cz != cz)
            lastActivityMilliseconds = nowMilliseconds;

        players[playerUid] = new Observation(cx, cz, sample);
    }

    public bool MustYield(long nowMilliseconds)
    {
        if (lastActivityMilliseconds == long.MinValue) return false;
        long elapsed = nowMilliseconds - lastActivityMilliseconds;
        return elapsed >= 0 && elapsed < QuietMilliseconds;
    }

    readonly record struct Observation(int Cx, int Cz, long Sample);
}
