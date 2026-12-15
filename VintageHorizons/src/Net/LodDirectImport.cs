using System.Text;
using Vintagestory.API.Common;

namespace VintageHorizons.Net;

/// <summary>What the direct import hands back to the savegame sweep about one admitted column.</summary>
internal enum EnumDirectImportOutcome
{
    /// <summary>Published, and its claim committed in the level-0 row's transaction: the import is done.</summary>
    Committed,

    /// <summary>The game's loader must handle it: route it to the paced engine-loading path.</summary>
    Fallback,

    /// <summary>Not imported this session and left unclaimed, so the next sweep or audit examines it.</summary>
    Deferred,

    /// <summary>The saved generation pass is unfinished. No engine fallback or retry.</summary>
    Unfinished,

    /// <summary>The direct import failed; the sweep must report an incomplete import.</summary>
    Failed,
}

/// <summary>Whether the sweep may give a column to the direct import right now.</summary>
internal enum EnumDirectAdmit
{
    /// <summary>The direct import is off, disabled or stopping: use the engine path.</summary>
    Off,

    /// <summary>The live game owns the column: use the engine path, which reuses or requests its capture.</summary>
    Live,

    /// <summary>No room now (rate, queue or memory): leave the column for a later tick.</summary>
    Full,

    /// <summary>Admit it.</summary>
    Admit,
}

internal readonly record struct LodDirectImportOutcome(long Key, EnumDirectImportOutcome Outcome,
    ulong Fingerprint = 0, bool IsFrontier = false, bool Retryable = false);

/// <summary>
/// What the direct import needs from the pipeline and the engine, on the owning thread. An
/// interface so the publication rules can be checked without a game process.
/// </summary>
internal interface ILodDirectImportHost
{
    /// <summary>The pipeline's world epoch; work for any other epoch is discarded.</summary>
    long WorldEpoch { get; }

    /// <summary>Whether the engine holds the column in memory right now.</summary>
    bool IsColumnResident(int cx, int cz);

    /// <summary>Whether a live capture of the column is queued.</summary>
    bool IsColumnQueued(int cx, int cz);

    /// <summary>Whether a world-generation job holds the column.</summary>
    bool IsClaimedByWorldGen(int cx, int cz);

    /// <summary>True when the section is in RAM or has nothing to load; false starts a reload.</summary>
    bool EnsureSectionResident(long key);

    /// <summary>Publish one level-0 group (<see cref="LodPipeline.ApplyDirectImportGroup"/>).</summary>
    void ApplyGroup(long key, IReadOnlyList<CaptureResult> results, IReadOnlyList<LodColumnClaim> claims);

    /// <summary>Live capture results the pipeline has not applied yet; the import waits for them.</summary>
    int LiveResultsWaiting { get; }

    /// <summary>Whether claims can become durable at all (an open, persistent cache).</summary>
    bool Persisting { get; }

    long PendingSaveSnapshotBytes { get; }
    long ResidentSectionBytes { get; }
    int DirtySections { get; }
    long StorageBacklog { get; }
    int StagedClaims { get; }

    /// <summary>Ask for a persistence checkpoint now rather than at the ordinary cadence.</summary>
    void RequestCheckpoint();
}

/// <summary>The direct import's memory and backpressure rules, game-free so they can be checked.</summary>
internal static class LodDirectImportBudget
{
    /// <summary>
    /// What one column holds while it is read, decoded and captured: about 2 MiB for a world 8
    /// chunks (256 blocks) tall, the plan's measurement, and proportionally more for taller ones.
    /// </summary>
    public static long ColumnBytes(int chunksY) => Math.Max(1, chunksY) * 256L * 1024;

    /// <summary>Bytes the import may hold in flight and ready, together with frozen snapshots.</summary>
    public static long BudgetBytes(int chunksY) =>
        Math.Clamp(ColumnBytes(chunksY) * 24, 32L * 1024 * 1024, 384L * 1024 * 1024);

    /// <summary>Tickets the worker may hold at once.</summary>
    public static int MaxInFlight(int chunksY) =>
        (int)Math.Clamp(BudgetBytes(chunksY) / ColumnBytes(chunksY) / 2, 2, 16);

    /// <summary>Dirty sections at which admission waits for the disk.</summary>
    public const int MaxDirtySections = 512;

    /// <summary>
    /// Whether the import may admit more: its own in-flight and ready bytes plus the snapshots
    /// waiting to be written stay inside the budget, the resident sections stay near their bound
    /// (beyond twice it, what is left is dirty or pinned and eviction cannot help), and neither
    /// the dirty set nor the storage queue is backed up.
    /// </summary>
    public static bool AdmissionAllowed(long directBytes, long pendingSaveBytes, long residentBytes,
        long residentBudgetBytes, int dirtySections, long storageBacklog, long budgetBytes) =>
        directBytes + pendingSaveBytes <= budgetBytes
        && residentBytes <= residentBudgetBytes * 2
        && dirtySections < MaxDirtySections
        && storageBacklog < LodPipeline.MaxStorageBacklog;
}

/// <summary>
/// The owning-thread half of the direct savegame import (plan phase 3). The sweep admits dormant
/// columns here instead of loading them through the engine; this hands them to the private
/// <see cref="LodDirectImportWorker"/>, collects what it read, publishes ready results grouped by
/// level-0 section after every live result, and reports each column's end back to the sweep:
/// committed (its claim is durable with its row), routed to the engine's loader, deferred, or failed.
///
/// The live game always wins. A column the live game has touched this session, or that the
/// engine holds, has queued, or a world-generation job holds, is refused at admission (the
/// engine path serves it), dropped by the worker, and vetoed once more right before publication.
/// A vetoed column's pooled capture is returned exactly once, and it leaves the import's count
/// so the sweep's drain never waits on it.
/// </summary>
internal sealed class LodDirectImport : IDisposable
{
    /// <summary>How long a ready result waits for a sibling still being read before it publishes alone.</summary>
    public const long SiblingHoldMs = 400;

    /// <summary>Attempts before a corrupt read is terminal: a torn read or a failed allocation can look corrupt once.</summary>
    public const int MaxCorruptAttempts = 3;

    /// <summary>Busy answers requeued before the column goes to the engine's loader instead.</summary>
    public const int MaxTransientAttempts = 6;

    /// <summary>Admitted columns waiting for the worker.</summary>
    public const int MaxQueued = 64;

    /// <summary>Published columns after which the first checkpoint is asked for, so nearby land is durable early.</summary>
    public const int EarlyFlushColumns = 32;

    /// <summary>The steady checkpoint cadence while claims are waiting for their rows.</summary>
    public const long CheckpointPaceMs = 5_000;

    /// <summary>Dirty sections past which checkpoints come every second, so dirty rows commit steadily.</summary>
    public const int DirtyFlushSections = 128;

    enum EnumState : byte { Waiting, InFlight, Ready, Retry, Staged }

    sealed class Entry
    {
        public required LodDirectImportTicket Ticket;
        public EnumState State;
        public int Attempts;
        public long NotBeforeMs;
        public long ReadyAtMs;
        public LodDirectImportResult? Result;
        public ulong ClaimedFingerprint;
    }

    readonly ILodDirectImportHost host;
    readonly LodDirectImportWorker worker;
    readonly LodLiveColumnOwnership ownership;
    readonly ILogger logger;
    readonly Func<long> clock;
    readonly int perSecond;
    readonly int pausedPerSecond;
    readonly long residentBudgetBytes;
    readonly long budgetBytes;
    readonly int maxInFlight;
    /// <summary>Burst window: 32/s then holds 5 columns, so 66-100 ms ticks still average 32/s.</summary>
    internal const int DirectImportBurstMilliseconds = 150;
    readonly LodTickAllowance allowance = new(DirectImportBurstMilliseconds);
    readonly Dictionary<long, Entry> entries = new();
    readonly LinkedList<long> waitingGroups = new();
    readonly Dictionary<long, List<long>> waitingByGroup = new();
    readonly List<long> retrying = new();
    readonly List<long> readyOrder = new();
    readonly Dictionary<long, List<long>> readyByGroup = new();
    readonly Queue<LodDirectImportOutcome> outcomes = new();
    readonly List<CaptureResult> groupResults = new(4);
    readonly List<LodColumnClaim> groupClaims = new(4);
    readonly List<long> scratch = new();
    long nextAttempt;
    int inFlight;
    long readyBytes;
    int applyFailures;
    long lastCheckpointMs;
    bool earlyFlushRequested;

    public EnumDirectImportMode Mode { get; }
    public bool AllowFrontier { get; }

    /// <summary>The reader went away for the session.</summary>
    public bool Disabled { get; private set; }
    public bool Stopped { get; private set; }

    /// <summary>Whether the sweep should offer columns at all.</summary>
    public bool Accepting => Mode != EnumDirectImportMode.Off && !Disabled && !Stopped && host.Persisting;

    // Counters for the status line and the harness.
    public long Admitted, Dispatched, Published, Committed, Fallbacks, Shadowed, Vetoed, Deferred,
        Failed, Missing, Corrupt, TransientRetries, LiveAtAdmission, GroupsPublished, StoredBytes;
    public long FrontierAdmitted, FrontierCommitted, FrontierShadowed, FrontierUnfinishedPass, FrontierDeferred;

    /// <summary>Columns left for live play because their saved generation pass is unfinished.</summary>
    public long UnfinishedPassDeferred;
    public double ReadMs, DecodeMs, CaptureMs;

    public LodDirectImport(EnumDirectImportMode mode, ILodDirectImportHost host, LodDirectImportWorker worker,
        LodLiveColumnOwnership ownership, ILogger logger, int chunksY, int perSecond, long residentBudgetBytes,
        Func<long>? clock = null, bool allowFrontier = false, int pausedPerSecond = 0)
    {
        Mode = mode;
        AllowFrontier = allowFrontier;
        this.host = host;
        this.worker = worker;
        this.ownership = ownership;
        this.logger = logger;
        this.clock = clock ?? (() => Environment.TickCount64);
        this.perSecond = Math.Max(1, perSecond);
        this.pausedPerSecond = pausedPerSecond > 0 ? Math.Max(this.perSecond, pausedPerSecond) : this.perSecond;
        this.residentBudgetBytes = residentBudgetBytes;
        budgetBytes = LodDirectImportBudget.BudgetBytes(chunksY);
        maxInFlight = LodDirectImportBudget.MaxInFlight(chunksY);
        columnBytes = LodDirectImportBudget.ColumnBytes(chunksY);
    }

    readonly long columnBytes;

    /// <summary>Columns admitted and not yet ended: queued, being read, ready, or waiting for their claim.</summary>
    public int Outstanding => entries.Count;

    /// <summary>
    /// Columns still moving through the import (queued, being read, retried or ready to publish),
    /// as opposed to published and waiting for the disk, which only a stalled writer can hold up.
    /// </summary>
    public int ActiveWork => entries.Count - CountState(EnumState.Staged);

    /// <summary>Bytes the import holds: tickets being read at their per-column estimate, and ready captures.</summary>
    public long HeldBytes => inFlight * columnBytes + readyBytes;

    /// <summary>Default paused ceiling when boosting singleplayer's configured live rate (4x, up to 256/s).</summary>
    public const int PausedBoostCeiling = 256;

    /// <summary>Proportional paused rate for integrated singleplayer: 4x the live rate up to 256/s, never below live.</summary>
    public static int PausedRateFor(int livePerSecond) =>
        Math.Max(Math.Max(1, livePerSecond), Math.Min(PausedBoostCeiling, Math.Max(1, livePerSecond) * 4));

    int EffectivePerSecond(bool paused) => paused ? pausedPerSecond : perSecond;

    /// <summary>Whether the sweep may admit right now. Spends nothing.</summary>
    public EnumDirectAdmit Check(int cx, int cz, bool paused = false)
    {
        if (!Accepting) return EnumDirectAdmit.Off;
        if (IsLive(cx, cz)) return EnumDirectAdmit.Live;
        if (entries.Count - CountState(EnumState.Staged) >= MaxQueued + maxInFlight) return EnumDirectAdmit.Full;
        if (allowance.Available(clock(), EffectivePerSecond(paused)) <= 0) return EnumDirectAdmit.Full;
        if (!LodDirectImportBudget.AdmissionAllowed(HeldBytes, host.PendingSaveSnapshotBytes,
                host.ResidentSectionBytes, residentBudgetBytes, host.DirtySections, host.StorageBacklog,
                budgetBytes)) return EnumDirectAdmit.Full;
        return EnumDirectAdmit.Admit;
    }

    int CountState(EnumState state)
    {
        int n = 0;
        foreach (Entry entry in entries.Values) if (entry.State == state) n++;
        return n;
    }

    bool IsLive(int cx, int cz) =>
        ownership.IsLiveOwned(cx, cz) || host.IsColumnResident(cx, cz)
        || host.IsColumnQueued(cx, cz) || host.IsClaimedByWorldGen(cx, cz);

    /// <summary>Admit a column <see cref="Check"/> accepted. <paramref name="expected"/> is the index-time fingerprint, if any.</summary>
    public void Admit(int cx, int cz, ulong? expected, bool isFrontier = false, bool paused = false)
    {
        if (isFrontier && (!AllowFrontier || !Accepting)) return;
        long key = LodColumnMap.Key(cx, cz);
        if (entries.ContainsKey(key)) return;
        var ticket = new LodDirectImportTicket(host.WorldEpoch, ++nextAttempt, cx, cz,
            LodWorldGenSections.KeyForChunk(cx, cz), expected, IsFrontier: isFrontier);
        entries[key] = new Entry { Ticket = ticket, State = EnumState.Waiting };
        AddWaiting(key, ticket.SectionKey);
        // Check found credit; a caller that admits without asking spends none it does not have.
        if (allowance.Available(clock(), EffectivePerSecond(paused)) > 0) allowance.Spend(1);
        Admitted++;
        if (isFrontier) FrontierAdmitted++;
    }

    void AddWaiting(long key, long sectionKey)
    {
        if (!waitingByGroup.TryGetValue(sectionKey, out List<long>? members))
        {
            waitingByGroup[sectionKey] = members = new List<long>(4);
            waitingGroups.AddLast(sectionKey);
        }
        members.Add(key);
    }

    /// <summary>The next end the sweep must account for.</summary>
    public bool TryTakeOutcome(out LodDirectImportOutcome outcome) => outcomes.TryDequeue(out outcome);

    void End(long key, EnumDirectImportOutcome outcome, ulong fingerprint = 0, bool retryable = false)
    {
        if (!entries.Remove(key, out Entry? entry)) return;
        entry.Result?.Discard();
        entry.Result = null;
        bool frontier = entry.Ticket.IsFrontier;
        // No direct-import exit may send a frontier ticket to the game's loader.
        if (frontier && outcome == EnumDirectImportOutcome.Fallback) outcome = EnumDirectImportOutcome.Deferred;
        outcomes.Enqueue(new LodDirectImportOutcome(key, outcome, fingerprint, frontier, retryable));
        switch (outcome)
        {
            case EnumDirectImportOutcome.Committed:
                Committed++;
                if (frontier) FrontierCommitted++;
                break;
            case EnumDirectImportOutcome.Fallback: Fallbacks++; break;
            case EnumDirectImportOutcome.Unfinished:
                UnfinishedPassDeferred++;
                if (frontier) FrontierUnfinishedPass++;
                break;
            case EnumDirectImportOutcome.Failed: Failed++; break;
            default:
                Deferred++;
                if (frontier) FrontierDeferred++;
                break;
        }
    }

    /// <summary>
    /// One owning-thread step before the pipeline ticks: collect the worker's answers, requeue
    /// what is due, dispatch whole level-0 groups to the worker, and pace checkpoints.
    /// </summary>
    public void Tick()
    {
        if (Stopped) return;
        long nowMs = clock();
        CollectResults(nowMs);
        RequeueDue(nowMs);
        Dispatch();
        PaceCheckpoints(nowMs);
    }

    void CollectResults(long nowMs)
    {
        while (worker.TryTakeResult(out LodDirectImportResult result))
        {
            long key = LodColumnMap.Key(result.Ticket.Cx, result.Ticket.Cz);
            if (!entries.TryGetValue(key, out Entry? entry) || entry.Ticket.AttemptId != result.Ticket.AttemptId
                || entry.State != EnumState.InFlight)
            {
                // An answer to an attempt that has since ended: nothing may use it.
                result.Discard();
                continue;
            }
            // Reserve the ticket's bytes until collection, including time in the result queue.
            inFlight--;
            ReadMs += result.ReadMs;
            DecodeMs += result.DecodeMs;
            CaptureMs += result.CaptureMs;
            StoredBytes += result.StoredBytes;
            entry.Attempts++;

            if (result.Ticket.WorldEpoch != host.WorldEpoch)
            {
                Vetoed++;
                End(key, EnumDirectImportOutcome.Deferred);
                result.Discard();
                continue;
            }

            switch (result.Kind)
            {
                case EnumDirectImportRead.Ok:
                    entry.State = EnumState.Ready;
                    entry.Result = result;
                    entry.ReadyAtMs = nowMs;
                    readyBytes += result.EstimatedBytes;
                    if (!readyByGroup.TryGetValue(entry.Ticket.SectionKey, out List<long>? ready))
                    {
                        readyByGroup[entry.Ticket.SectionKey] = ready = new List<long>(4);
                        readyOrder.Add(entry.Ticket.SectionKey);
                    }
                    ready.Add(key);
                    break;
                case EnumDirectImportRead.Shadowed:
                    Shadowed++;
                    if (entry.Ticket.IsFrontier) FrontierShadowed++;
                    End(key, EnumDirectImportOutcome.Fallback);
                    break;
                case EnumDirectImportRead.UnfinishedPass:
                    End(key, EnumDirectImportOutcome.Unfinished);
                    break;
                case EnumDirectImportRead.Fallback:
                    End(key, EnumDirectImportOutcome.Fallback);
                    break;
                case EnumDirectImportRead.Missing:
                    Missing++;
                    End(key, Mode == EnumDirectImportMode.Shadow
                        ? EnumDirectImportOutcome.Fallback : EnumDirectImportOutcome.Deferred);
                    break;
                case EnumDirectImportRead.Corrupt:
                    // Never a negative claim: a torn write or a failed allocation reads as corrupt
                    // once. Retry a little later, then leave it unclaimed for the next session.
                    Corrupt++;
                    if (entry.Attempts < MaxCorruptAttempts) Retry(key, entry, nowMs + 1_000L * entry.Attempts);
                    else End(key, Mode == EnumDirectImportMode.Shadow
                        ? EnumDirectImportOutcome.Fallback : EnumDirectImportOutcome.Failed, retryable: true);
                    break;
                case EnumDirectImportRead.Transient:
                    TransientRetries++;
                    if (entry.Attempts < MaxTransientAttempts)
                        Retry(key, entry, nowMs + LodSavegameImportReader.RetryDelayMilliseconds(entry.Attempts + 3));
                    else End(key, EnumDirectImportOutcome.Fallback, retryable: true);
                    break;
                case EnumDirectImportRead.Vetoed:
                    Vetoed++;
                    End(key, Mode == EnumDirectImportMode.Shadow
                        ? EnumDirectImportOutcome.Fallback : EnumDirectImportOutcome.Deferred);
                    break;
                case EnumDirectImportRead.Unavailable:
                    End(key, EnumDirectImportOutcome.Fallback);
                    Disable(result.Reason);
                    break;
                default:
                    End(key, EnumDirectImportOutcome.Deferred);
                    break;
            }
        }
    }

    void Retry(long key, Entry entry, long notBeforeMs)
    {
        entry.State = EnumState.Retry;
        entry.NotBeforeMs = notBeforeMs;
        retrying.Add(key);
    }

    void RequeueDue(long nowMs)
    {
        for (int i = retrying.Count - 1; i >= 0; i--)
        {
            long key = retrying[i];
            if (!entries.TryGetValue(key, out Entry? entry) || entry.State != EnumState.Retry)
            {
                retrying.RemoveAt(i);
                continue;
            }
            if (nowMs < entry.NotBeforeMs) continue;
            retrying.RemoveAt(i);
            if (IsLive(entry.Ticket.Cx, entry.Ticket.Cz))
            {
                // The live game reached it while it waited: its own path serves it now.
                End(key, EnumDirectImportOutcome.Fallback);
                continue;
            }
            // A fresh attempt id, so an answer to the old one can never be mistaken for it.
            entry.Ticket = entry.Ticket with { AttemptId = ++nextAttempt, WorldEpoch = host.WorldEpoch };
            entry.State = EnumState.Waiting;
            AddWaiting(key, entry.Ticket.SectionKey);
        }
    }

    /// <summary>
    /// Hands waiting columns to the worker a whole level-0 group at a time, oldest group first
    /// (the sweep admits nearest-first, so that is nearest-first too). Each is re-proved dormant
    /// at dispatch; one that went live meanwhile goes to the engine path, which serves it.
    /// </summary>
    void Dispatch()
    {
        while (waitingGroups.First is { } node)
        {
            long sectionKey = node.Value;
            List<long> members = waitingByGroup[sectionKey];
            while (members.Count > 0)
            {
                if (inFlight >= maxInFlight || ((inFlight != 0 || readyBytes != 0)
                    && HeldBytes + host.PendingSaveSnapshotBytes + columnBytes > budgetBytes)) return;
                long key = members[0];
                members.RemoveAt(0);
                if (!entries.TryGetValue(key, out Entry? entry) || entry.State != EnumState.Waiting) continue;
                if (IsLive(entry.Ticket.Cx, entry.Ticket.Cz))
                {
                    LiveAtAdmission++;
                    End(key, EnumDirectImportOutcome.Fallback);
                    continue;
                }
                entry.State = EnumState.InFlight;
                inFlight++;
                worker.Enqueue(entry.Ticket);
                Dispatched++;
            }
            waitingByGroup.Remove(sectionKey);
            waitingGroups.RemoveFirst();
        }
    }

    /// <summary>Whether any member of a level-0 section is still waiting, being read or due a retry.</summary>
    bool SiblingsInFlight(long sectionKey)
    {
        int sx = LodWorld.KeySx(sectionKey), sz = LodWorld.KeySz(sectionKey);
        for (int dz = 0; dz < 2; dz++)
        for (int dx = 0; dx < 2; dx++)
        {
            if (entries.TryGetValue(LodColumnMap.Key(sx * 2 + dx, sz * 2 + dz), out Entry? e)
                && e.State is EnumState.Waiting or EnumState.InFlight or EnumState.Retry) return true;
        }
        return false;
    }

    /// <summary>Checks only: runs right after residency is ensured and before the locked final check/publish.</summary>
    internal Action<long>? BeforeFinalPublishForChecks;

    /// <summary>
    /// Publishes ready results on the owning thread, after every live capture result, within the
    /// pipeline's drain budget (plan phase 3). Up to four columns of one level-0 section go in one
    /// pass. A ready column waits for a sibling only while that sibling is being read and only
    /// for <see cref="SiblingHoldMs"/>. Each column is proved dormant right here, after any
    /// reload its section needed and serialized with <see cref="LodLiveColumnOwnership.Touch"/>;
    /// one that is not is discarded and deferred.
    /// </summary>
    public void ApplyReady(long maxBytes = LodDrainBudget.DefaultMaxBytes,
        double maxMs = LodDrainBudget.DefaultMaxMilliseconds)
    {
        if (readyOrder.Count == 0) return;
        ApplyReady(new LodDrainBudget(maxBytes, maxMs));
    }

    internal void ApplyReady(LodDrainBudget budget)
    {
        if (Stopped || host.LiveResultsWaiting > 0) return;
        long nowMs = clock();

        for (int g = 0, groupsChecked = 0; g < readyOrder.Count; groupsChecked++)
        {
            // Held and reload-blocked groups do work before TryStart, even if none can publish.
            if (groupsChecked > 0 && budget.Expired) break;
            long sectionKey = readyOrder[g];
            List<long> members = readyByGroup[sectionKey];

            // Liveness first, every time: a group waiting on a reload is proved again after it.
            PruneUnpublishable(members);
            if (members.Count == 0)
            {
                RemoveReadyGroup(g, sectionKey);
                continue;
            }

            long oldest = long.MaxValue;
            long bytes = 0;
            foreach (long key in members)
            {
                oldest = Math.Min(oldest, entries[key].ReadyAtMs);
                bytes += entries[key].Result!.EstimatedBytes;
            }
            if (members.Count < 4 && SiblingsInFlight(sectionKey) && nowMs - oldest < SiblingHoldMs)
            {
                g++;
                continue;
            }
            if (!host.EnsureSectionResident(sectionKey))
            {
                g++;
                continue;
            }
            if (!budget.TryStart(bytes)) break;

            BeforeFinalPublishForChecks?.Invoke(sectionKey);

            // Serialize the final ownership check and terrain publication against cross-thread
            // Touch calls (e.g. QueueColumn from another thread), so a live touch arriving after
            // EnsureSectionResident can never let dormant terrain slip into the resident section.
            Exception? failed = null;
            bool publishedAny = false;
            ownership.WithPublishLock(() =>
            {
                PruneUnpublishable(members);
                if (members.Count == 0) return;

                foreach (long key in members)
                {
                    Entry entry = entries[key];
                    LodDirectImportResult result = entry.Result!;
                    groupResults.Add(result.Capture!);
                    groupClaims.Add(new LodColumnClaim(entry.Ticket.Cx, entry.Ticket.Cz, result.Fingerprint, entry.Ticket.AttemptId));
                    entry.ClaimedFingerprint = result.Fingerprint;
                    readyBytes -= result.EstimatedBytes;
                }
                publishedAny = true;
                try
                {
                    host.ApplyGroup(sectionKey, groupResults, groupClaims);
                }
                catch (Exception e)
                {
                    failed = e;
                }
                finally
                {
                    groupResults.Clear();
                    groupClaims.Clear();
                }
            });

            if (!publishedAny)
            {
                RemoveReadyGroup(g, sectionKey);
                continue;
            }
            // The pipeline returned every batch either way; nothing here may return them again.
            foreach (long key in members) entries[key].Result!.Capture = null;
            RemoveReadyGroup(g, sectionKey);
            if (failed != null)
            {
                if (++applyFailures == 1)
                    logger.Warning("[Landscapes] Publishing a savegame import failed; those columns stay "
                        + "unclaimed for the next session. {0}", failed);
                foreach (long key in members) End(key, EnumDirectImportOutcome.Failed);
                continue;
            }
            foreach (long key in members)
            {
                Entry entry = entries[key];
                entry.Result = null;
                entry.State = EnumState.Staged;
            }
            Published += members.Count;
            GroupsPublished++;

            if (!earlyFlushRequested && Published >= EarlyFlushColumns)
            {
                earlyFlushRequested = true;
                RequestCheckpoint(nowMs);
            }
        }
    }

    void PruneUnpublishable(List<long> members)
    {
        for (int i = members.Count - 1; i >= 0; i--)
        {
            long key = members[i];
            Entry entry = entries[key];
            if (StillPublishable(entry)) continue;
            members.RemoveAt(i);
            readyBytes -= entry.Result?.EstimatedBytes ?? 0;
            Vetoed++;
            End(key, EnumDirectImportOutcome.Deferred);
        }
    }

    void RemoveReadyGroup(int index, long sectionKey)
    {
        readyOrder.RemoveAt(index);
        readyByGroup.Remove(sectionKey);
    }

    /// <summary>The apply-time veto: same world, never touched live, not resident, not queued, not held by world generation.</summary>
    bool StillPublishable(Entry entry)
    {
        LodDirectImportTicket ticket = entry.Ticket;
        return Mode == EnumDirectImportMode.Enabled
            && entry.Result is { PassFinished: true }
            && ticket.WorldEpoch == host.WorldEpoch
            && ownership.StillDormant(ticket.WorldEpoch, ticket.Cx, ticket.Cz, ticket.LiveRevision)
            && !host.IsColumnResident(ticket.Cx, ticket.Cz)
            && !host.IsColumnQueued(ticket.Cx, ticket.Cz)
            && !host.IsClaimedByWorldGen(ticket.Cx, ticket.Cz);
    }

    void PaceCheckpoints(long nowMs)
    {
        if (Published == 0) return;
        bool manyDirty = host.DirtySections >= DirtyFlushSections;
        if (host.StagedClaims == 0 && !manyDirty) return;
        if (nowMs - lastCheckpointMs >= (manyDirty ? 1_000 : CheckpointPaceMs)) RequestCheckpoint(nowMs);
    }

    void RequestCheckpoint(long nowMs)
    {
        lastCheckpointMs = nowMs;
        host.RequestCheckpoint();
    }

    /// <summary>The sweep is draining: ask for the final checkpoint whenever claims are still waiting.</summary>
    public void NoteDraining()
    {
        long nowMs = clock();
        if (host.StagedClaims > 0 && nowMs - lastCheckpointMs >= 1_000) RequestCheckpoint(nowMs);
    }

    /// <summary>The pipeline committed these claims with their rows.</summary>
    public void OnClaimsCommitted(IReadOnlyList<LodColumnClaim> claims)
    {
        foreach (LodColumnClaim claim in claims)
        {
            long key = LodColumnMap.Key(claim.Cx, claim.Cz);
            if (!entries.TryGetValue(key, out Entry? entry) || entry.State != EnumState.Staged
                || entry.Ticket.AttemptId != claim.AttemptId) continue;
            End(key, EnumDirectImportOutcome.Committed, claim.Fingerprint);
        }
    }

    /// <summary>The live game reached a column before its claim committed: the import of it did not finish.</summary>
    public void OnClaimInvalidated(int cx, int cz)
    {
        long key = LodColumnMap.Key(cx, cz);
        if (!entries.TryGetValue(key, out Entry? entry) || entry.State != EnumState.Staged) return;
        Vetoed++;
        End(key, EnumDirectImportOutcome.Deferred);
    }

    /// <summary>Whether this level-0 section still has a column on its way through the import.</summary>
    public bool HoldsSection(long sectionKey)
    {
        if (LodWorld.KeyLevel(sectionKey) != 0 || entries.Count == 0) return false;
        int sx = LodWorld.KeySx(sectionKey), sz = LodWorld.KeySz(sectionKey);
        for (int dz = 0; dz < 2; dz++)
        for (int dx = 0; dx < 2; dx++)
        {
            if (entries.ContainsKey(LodColumnMap.Key(sx * 2 + dx, sz * 2 + dz))) return true;
        }
        return false;
    }

    /// <summary>
    /// The reader is off for the session. Defer waiting frontier columns and route waiting
    /// interior columns to the engine. Results already captured may still publish.
    /// </summary>
    void Disable(string reason)
    {
        if (Disabled) return;
        Disabled = true;
        logger.Notification("[Landscapes] Direct savegame import off for this session ({0}); "
            + "the game handles remaining loads with a complete neighbourhood.",
            reason.Length > 0 ? reason : "the reader stopped");
        scratch.Clear();
        foreach ((long key, Entry entry) in entries)
        {
            if (entry.State is EnumState.Waiting or EnumState.Retry) scratch.Add(key);
        }
        foreach (long key in scratch) End(key, EnumDirectImportOutcome.Fallback);
        waitingGroups.Clear();
        waitingByGroup.Clear();
        retrying.Clear();
    }

    /// <summary>
    /// The sweep's drain gave up. Every column still on its way is dropped unclaimed for the next
    /// session; captures not yet published are discarded. Returns how many.
    /// </summary>
    public int Abandon()
    {
        int dropped = entries.Count;
        int frontierDropped = 0;
        foreach (Entry entry in entries.Values)
        {
            if (entry.Ticket.IsFrontier) frontierDropped++;
            entry.Result?.Discard();
            entry.Result = null;
        }
        entries.Clear();
        waitingGroups.Clear();
        waitingByGroup.Clear();
        retrying.Clear();
        readyOrder.Clear();
        readyByGroup.Clear();
        readyBytes = 0;
        inFlight = 0;
        Deferred += dropped;
        FrontierDeferred += frontierDropped;
        return dropped;
    }

    /// <summary>
    /// Shutdown: admit nothing more, interrupt the reader, join the worker and discard everything
    /// not yet published, returning every pooled batch. Accepted, published work stays with the
    /// pipeline, whose close flushes its rows and their claims.
    /// </summary>
    public void Stop()
    {
        if (Stopped) return;
        Stopped = true;
        worker.Stop();
        foreach (Entry entry in entries.Values) entry.Result?.Discard();
        entries.Clear();
        waitingGroups.Clear();
        waitingByGroup.Clear();
        retrying.Clear();
        readyOrder.Clear();
        readyByGroup.Clear();
        readyBytes = 0;
        inFlight = 0;
        outcomes.Clear();
    }

    public void Dispose()
    {
        Stop();
        worker.Dispose();
    }

    /// <summary>One clause for the sweep's status line.</summary>
    public string Status
    {
        get
        {
            var line = new StringBuilder();
            line.Append("direct import ").Append(Mode.ToString().ToLowerInvariant());
            if (Disabled) line.Append(" (reader off)");
            line.Append(": ").Append(Admitted).Append(" admitted, ").Append(Published).Append(" published, ")
                .Append(Committed).Append(" committed, ").Append(Shadowed).Append(" shadowed, ")
                .Append(Fallbacks).Append(" to the game's loader");
            line.Append(", ").Append(Vetoed).Append(" vetoed live, ")
                .Append(Deferred).Append(" deferred, ").Append(Failed).Append(" failed (").Append(Missing).Append(" missing, ")
                .Append(Corrupt).Append(" corrupt reads, ").Append(TransientRetries).Append(" busy retries); ")
                .Append(entries.Count).Append(" outstanding, ").Append(worker.InFlight).Append(" reading, ")
                .Append(readyOrder.Count).Append(" groups ready, ").Append(host.StagedClaims).Append(" claims waiting; ");
            if (UnfinishedPassDeferred > 0)
                line.Append(UnfinishedPassDeferred).Append(" skipped with unfinished generation, ");
            double columns = Math.Max(1, Dispatched);
            line.Append(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:0.00}/{1:0.00}/{2:0.00} ms read/decode/capture per column, {3:0.0} MiB read",
                ReadMs / columns, DecodeMs / columns, CaptureMs / columns, StoredBytes / (1024.0 * 1024.0)));
            if (AllowFrontier)
                line.Append("; frontier ").Append(FrontierAdmitted).Append(" admitted, ")
                    .Append(FrontierCommitted).Append(" committed, ").Append(FrontierShadowed).Append(" shadowed, ")
                    .Append(FrontierUnfinishedPass).Append(" unfinished pass, ").Append(FrontierDeferred).Append(" deferred");
            return line.ToString();
        }
    }
}

/// <summary>The production host: a live pipeline and the engine around it.</summary>
internal sealed class LodPipelineDirectImportHost : ILodDirectImportHost
{
    readonly LodPipeline pipeline;
    readonly System.Func<int, int, bool> resident;
    readonly System.Func<int, int, bool> worldGenHolds;

    public LodPipelineDirectImportHost(LodPipeline pipeline, System.Func<int, int, bool> resident,
        System.Func<int, int, bool> worldGenHolds)
    {
        this.pipeline = pipeline;
        this.resident = resident;
        this.worldGenHolds = worldGenHolds;
    }

    public long WorldEpoch => pipeline.WorldEpoch;
    public bool IsColumnResident(int cx, int cz) => resident(cx, cz);
    public bool IsColumnQueued(int cx, int cz) => pipeline.IsColumnQueued(cx, cz);
    public bool IsClaimedByWorldGen(int cx, int cz) => worldGenHolds(cx, cz);
    public bool EnsureSectionResident(long key) => pipeline.World.EnsureResident(key);
    public void ApplyGroup(long key, IReadOnlyList<CaptureResult> results, IReadOnlyList<LodColumnClaim> claims) =>
        pipeline.ApplyDirectImportGroup(key, results, claims);
    public int LiveResultsWaiting => pipeline.LiveCaptureResultsWaiting;
    public bool Persisting => pipeline.Active && pipeline.Persisting;
    public long PendingSaveSnapshotBytes => pipeline.PendingSaveSnapshotBytes;
    public long ResidentSectionBytes => pipeline.ResidentSectionBytes;
    public int DirtySections => pipeline.DirtySections;
    public long StorageBacklog => pipeline.StorageBacklog;
    public int StagedClaims => pipeline.StagedClaimCount;
    public void RequestCheckpoint() => pipeline.RequestPersistenceCheckpoint();
}
