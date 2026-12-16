using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace VintageHorizons;

/// <summary>A remembered climate patch read back, waiting for owning-thread publication.</summary>
public readonly record struct LodClimateLoadResult(long Key, byte[]? Data);

/// <summary>A completed background read waiting for owning-thread publication.</summary>
public readonly record struct LodLoadResult(
    long Key, LodSection? Section, long EstimatedBytes, long ReadyAtMilliseconds,
    long RequestId = 0);

readonly record struct LodLoadRequest(long Key, long RequestId);

/// <summary>A raw section row handed from the storage thread to a decode worker.</summary>
readonly record struct LodDecodeJob(
    LodLoadRequest Request, byte[] Blob, long Rowid, long OpenGeneration, long SqlTicks, long ReservedBytes);

/// <summary>An unreadable row a decode worker found; deleted back on the storage thread only.</summary>
readonly record struct LodCorruptDelete(long Key, long OpenGeneration, long Rowid, byte[] Blob);

/// <summary>
/// Monotonic owning-thread install totals for the join timeline (telemetry only): cold installs
/// paid a first texture/atlas classification, warm ones did not. Times are Stopwatch ticks.
/// </summary>
internal readonly record struct LodInstallTotals(
    long ColdItems, long ColdTicks, long WarmItems, long WarmTicks,
    long TravelDiscards, long ColdYields);

/// <summary>An exact background-save acknowledgement awaiting owning-thread publication.</summary>
/// <param name="Claims">
/// The direct-import claims the snapshot carried (<see cref="LodSaveSnapshot.ColumnClaims"/>);
/// durable exactly when <paramref name="Succeeded"/>, because they share the row's transaction.
/// </param>
public readonly record struct LodSaveCompletion(
    long Key, long Revision, bool Succeeded, string? Error, LodColumnClaim[]? Claims = null,
    LodColumnClaim[]? ClaimDeletions = null);

/// <summary>Which bounded producer submitted a foreign blob for structural decode.</summary>
public enum LodForeignSource
{
    ServerAssist,
    LocalOffer,
}

/// <summary>A foreign blob decoded without touching the live block registry.</summary>
/// <param name="SourceRowid">The sibling-cache rowid the blob was read from; 0 off the network.</param>
/// <param name="ExpectedContentRevision">
/// The resident copy's content revision when the blob was handed to the decoder. A newer-wins
/// merge applies only while it is unchanged (G7).
/// </param>
public readonly record struct LodForeignDecodeResult(
    long Epoch, long Key, LodForeignSource Source, LodSection? Section,
    long SourceRowid, long ExpectedContentRevision,
    long EstimatedBytes, long ReadyAtMilliseconds);

readonly record struct LodForeignDecodeJob(
    long Epoch, long Key, LodForeignSource Source, byte[] Blob,
    long SourceRowid, long ExpectedContentRevision);

/// <summary>
/// Serializes and writes LOD sections away from the render thread.
///
/// Measured before this existed: save batches cost ~10-22ms of main-thread time on
/// average and peaked near 49ms - an entire game tick - during exploration, which is
/// exactly when the player is moving and a stall is most visible. Deflate happens
/// here, outside the store's transaction lock, so a main-thread demand load waits at
/// most for a row write.
///
/// Ordering: a single consumer writes keys in FIFO order. A newer snapshot replaces an
/// older snapshot for the same key while it is still pending; if the older one is already
/// executing, at most one newer snapshot waits behind it. Every executed revision emits
/// an owning-thread acknowledgement.
/// </summary>
public class LodStorageThread : IDisposable
{
    readonly LodStore store;
    readonly Action<LodSaveSnapshot> saveAction;
    readonly bool usesStoreBatch;
    readonly bool autoCommitSaves;
    readonly object saveGate = new();
    readonly Queue<long> saveOrder = new();
    readonly Dictionary<long, LodSaveSnapshot> pendingSaves = new();
    readonly ConcurrentQueue<LodSaveCompletion> saveCompletions = new();
    readonly AutoResetEvent signal = new(false);
    readonly Thread thread;
    volatile bool running = true;
    bool commitRequested;

    // Demand reloads. Requests come from the render path, which can tolerate a
    // section arriving a few frames late; the capture path still loads inline
    // because it must merge into stored data before it may create anything.
    readonly ConcurrentQueue<LodLoadRequest> loadRequests = new();
    internal const int MaxReadsPerPass = 8;
    internal const long MaxPendingLoadResultBytes = 16L * 1024 * 1024;
    internal const int MaxPendingLoadResults = 64;
    internal int LoadReadsPerPass { get; set; } = MaxReadsPerPass;
    internal long LoadResultMaxBytes { get; set; } = MaxPendingLoadResultBytes;
    internal int LoadResultMaxItems { get; set; } = MaxPendingLoadResults;
    readonly ConcurrentQueue<LodLoadResult> loadResults = new();
    long loadResultBytes;
    long peakLoadResultBytes;
    Func<long, LodSection?>? loadFunc;

    // Foreign blobs already live in bounded transport/read queues. Keep separate caps
    // after responsibility transfers here so local sibling-cache work can never consume
    // the slots reserved for the network client's protocol-bounded in-flight set.
    const int MaxServerForeignOutstanding = Net.LodAssist.MaxSectionsInFlight;
    const int MaxLocalForeignOutstanding = 8;
    // Remembered climate. Tiny rows, read a couple of dozen at a time when the field's window
    // moves and written only when a refresh learned something new, so they ride the section
    // worker rather than justifying a thread or a main-thread read of their own (G2).
    readonly ConcurrentQueue<long> climateLoadRequests = new();
    readonly ConcurrentQueue<LodClimateLoadResult> climateLoadResults = new();
    readonly ConcurrentQueue<(long Key, byte[] Data)> climateSaves = new();
    // Days cached looks were seen (LodSeenDays): a few rows whenever a loaded chunk with fruit
    // trees is captured, written together.
    readonly ConcurrentQueue<(long Key, int Quadrant, string Look, double Day, ulong[] Runs)> seenDaySaves = new();

    readonly ConcurrentQueue<LodForeignDecodeJob> foreignRequests = new();
    readonly ConcurrentQueue<LodForeignDecodeResult> foreignResults = new();
    int serverForeignOutstanding;
    int localForeignOutstanding;
    long foreignResultBytes;

    /// <summary>Set by the coordinator: performs one blocking read, called on this thread.</summary>
    public void SetLoader(Func<long, LodSection?> loader) => loadFunc = loader;

    /// <summary>Ask for one remembered climate patch. Answers arrive out of band.</summary>
    public void RequestClimate(long key)
    {
        climateLoadRequests.Enqueue(key);
        signal.Set();
    }

    public bool TryTakeClimateResult(out LodClimateLoadResult result) =>
        climateLoadResults.TryDequeue(out result);

    /// <summary>Queue one remembered climate patch for writing.</summary>
    public void SaveClimate(long key, byte[] data)
    {
        climateSaves.Enqueue((key, data));
        signal.Set();
    }

    public int PendingClimateWrites => climateSaves.Count;

    /// <summary>Queue one sighting for writing; a NaN day deletes the look.</summary>
    public void SaveSeenDay(long key, int quadrant, string look, double day, ulong[] runs)
    {
        seenDaySaves.Enqueue((key, quadrant, look, day, runs));
        signal.Set();
    }

    void WriteSeenDays()
    {
        if (seenDaySaves.IsEmpty) return;
        var rows = new List<(long, int, string, double, ulong[])>();
        while (seenDaySaves.TryDequeue(out var row)) rows.Add(row);
        store.SaveSeenDays(rows);
    }

    public void RequestLoad(long key) => RequestLoad(key, 0);

    public void RequestLoad(long key, long requestId)
    {
        loadRequests.Enqueue(new LodLoadRequest(key, requestId));
        signal.Set();
    }

    public bool TryPeekLoadResult(out LodLoadResult result) => loadResults.TryPeek(out result);

    public bool TryTakeLoadResult(out LodLoadResult result)
    {
        if (!loadResults.TryDequeue(out result)) return false;
        Interlocked.Add(ref loadResultBytes, -result.EstimatedBytes);
        if (running && !loadRequests.IsEmpty && HasLoadResultCapacity()) WakeStorage();
        return true;
    }

    // Rows dispatched to decode workers count against the result caps as if already queued, so
    // read-ahead stays bounded; with no decode pool this is always 0 and the rule is unchanged.
    bool HasLoadResultCapacity(long bytesToReserve = 0)
    {
        int inFlight = Volatile.Read(ref decodeInFlight);
        if (inFlight >= MaxDecodeInFlight) return false;
        // A single oversized row can still make progress when nothing else is admitted.
        if (loadResults.IsEmpty && inFlight == 0) return true;
        // Read reservations first: a decoder adds the actual bytes before releasing its
        // reservation, so a concurrent transfer can only overcount while admitting work.
        long reserved = Volatile.Read(ref reservedDecodeBytes);
        long remaining = LoadResultMaxBytes - reserved - Volatile.Read(ref loadResultBytes);
        return loadResults.Count + inFlight < LoadResultMaxItems
            && remaining > 0 && bytesToReserve <= remaining;
    }

    // ---- Parallel decode -------------------------------------------------------------------
    // SQLite stays on this thread; decompression of read rows runs on two below-normal workers.
    // Every dispatched request is answered exactly once (decoded, missing or failed), so the
    // requester's in-flight marker can never leak, and corrupt-row deletes come back here.
    internal const int DecodeWorkerCount = 2;
    internal const int MaxDecodeInFlight = 8;
    const int DecodeShutdownTimeoutMs = 1000;
    readonly ConcurrentQueue<LodDecodeJob> decodeJobs = new();
    readonly ConcurrentQueue<LodCorruptDelete> corruptDeletes = new();
    readonly SemaphoreSlim decodeSignal = new(0);
    volatile Thread[]? decodeWorkers;
    volatile bool decodeRunning;
    int liveDecodeWorkers;
    int decodeInFlight;
    long reservedDecodeBytes;
    // At most one raw row waits for enough result space. Its request stays at the head of the FIFO.
    LodDecodeJob? deferredDecode;
    long sqlReadTicks, sqlReadCount, decodeTicks, decodeCount, decodeV4Count, decodeV5Count;
    public long CorruptRowsDeleted;

    /// <summary>
    /// Read through the store's split API: the indexed row read here, decompression on the decode
    /// workers. A loader set with <see cref="SetLoader"/> still takes precedence (checks use it).
    /// </summary>
    public void UseParallelStoreDecode()
    {
        lock (saveGate)
        {
            if (decodeWorkers != null || !running) return;
            decodeRunning = true;
            var workers = new Thread[DecodeWorkerCount];
            liveDecodeWorkers = workers.Length;
            for (int i = 0; i < workers.Length; i++)
            {
                workers[i] = new Thread(DecodeLoop)
                {
                    Name = "dodenslandscapes-decode-" + i,
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal,
                };
                workers[i].Start();
            }
            decodeWorkers = workers;
        }
    }

    /// <summary>Requests not yet answered: queued, or read and still decoding.</summary>
    public int PendingLoadRequests => loadRequests.Count + Volatile.Read(ref decodeInFlight);
    /// <summary>Rows read and handed to the decode workers, not yet answered.</summary>
    public int DecodesInFlight => Volatile.Read(ref decodeInFlight);
    /// <summary>Monotonic SQL-read and decode totals (Stopwatch ticks); telemetry only.</summary>
    internal (long SqlReads, long SqlTicks, long Decodes, long DecodeTicks) ReadDecodeSplit =>
        (Interlocked.Read(ref sqlReadCount), Interlocked.Read(ref sqlReadTicks),
         Interlocked.Read(ref decodeCount), Interlocked.Read(ref decodeTicks));
    internal (long V4, long V5) DecodeFormatCounts =>
        (Interlocked.Read(ref decodeV4Count), Interlocked.Read(ref decodeV5Count));
    public double SqlReadMs => Interlocked.Read(ref sqlReadTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    public double DecodeMs => Interlocked.Read(ref decodeTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    public int PendingLoadResults => loadResults.Count;
    public long PendingLoadResultBytes => Math.Max(0, Interlocked.Read(ref loadResultBytes));
    /// <summary>Highest estimated byte total ever waiting in the load-result queue.</summary>
    public long PeakLoadResultBytes => Volatile.Read(ref peakLoadResultBytes);

    long readDecodeTicks, readDecodeCount;
    /// <summary>Monotonic totals of background section reads (read + decode, Stopwatch ticks) for the join timeline.</summary>
    internal (long Reads, long Ticks) ReadDecodeTotals =>
        (Interlocked.Read(ref readDecodeCount), Interlocked.Read(ref readDecodeTicks));
    public long OldestLoadResultAgeMs => loadResults.TryPeek(out LodLoadResult oldest)
        ? Math.Max(0, Environment.TickCount64 - oldest.ReadyAtMilliseconds)
        : 0;

    public bool CanEnqueueForeign(LodForeignSource source) =>
        Volatile.Read(ref ForeignOutstandingRef(source)) < ForeignLimit(source);

    public bool TryEnqueueForeign(
        long epoch, long key, LodForeignSource source, byte[] blob,
        long sourceRowid = 0, long expectedContentRevision = 0)
    {
        if (blob.Length == 0 || !TryReserveForeign(source)) return false;
        foreignRequests.Enqueue(new LodForeignDecodeJob(
            epoch, key, source, blob, sourceRowid, expectedContentRevision));
        signal.Set();
        return true;
    }

    // Sibling merge records (LodRemoteKeySet). The owning thread releases one only after its
    // merged section is durable; the rows are tiny, so they ride this worker like climate.
    readonly ConcurrentQueue<(long Key, long Rowid)> siblingMergeSaves = new();

    /// <summary>Queue merge records; the worker writes whatever is queued in one transaction.</summary>
    public void SaveSiblingMerges(IEnumerable<(long Key, long Rowid)> records)
    {
        foreach ((long Key, long Rowid) record in records) siblingMergeSaves.Enqueue(record);
        signal.Set();
    }

    void WriteSiblingMerges()
    {
        var batch = new List<(long Key, long Rowid)>();
        while (siblingMergeSaves.TryDequeue(out (long Key, long Rowid) record)) batch.Add(record);
        store.SaveSiblingMerges(batch);
    }

    // The client's server-sync record (Net.LodAssistSync). Each write is its own transaction and
    // they apply strictly in order: a settle queued before a span that owes the same section again
    // must land first.
    readonly ConcurrentQueue<Net.LodAssistSyncWrite> assistSyncSaves = new();
    bool assistSyncFailed;

    /// <summary>Queue server-sync record changes, oldest first.</summary>
    public void SaveAssistSync(IEnumerable<Net.LodAssistSyncWrite> writes)
    {
        foreach (Net.LodAssistSyncWrite write in writes) assistSyncSaves.Enqueue(write);
        signal.Set();
    }

    public int PendingAssistSyncWrites => assistSyncSaves.Count;

    void WriteAssistSync()
    {
        while (assistSyncSaves.TryDequeue(out Net.LodAssistSyncWrite? write))
        {
            // After a failed write the record may be missing owed sections that a later version
            // would claim are behind it. Stop recording versions for the rest of the session; the
            // next join then starts from the last version that was written with its debts, which
            // at worst announces some changes twice.
            if (assistSyncFailed)
            {
                write.Version = null;
                write.Generation = null;
            }
            if (!store.SaveAssistSync(write)) assistSyncFailed = true;
        }
    }

    public bool TryPeekForeignResult(out LodForeignDecodeResult result) =>
        foreignResults.TryPeek(out result);

    public bool TryTakeForeignResult(out LodForeignDecodeResult result)
    {
        if (!foreignResults.TryDequeue(out result)) return false;
        Interlocked.Add(ref foreignResultBytes, -result.EstimatedBytes);
        Interlocked.Decrement(ref ForeignOutstandingRef(result.Source));
        return true;
    }

    public int PendingForeignResults => foreignResults.Count;
    public long PendingForeignResultBytes => Math.Max(0, Interlocked.Read(ref foreignResultBytes));
    public long OldestForeignResultAgeMs => foreignResults.TryPeek(out LodForeignDecodeResult oldest)
        ? Math.Max(0, Environment.TickCount64 - oldest.ReadyAtMilliseconds)
        : 0;

    ref int ForeignOutstandingRef(LodForeignSource source)
    {
        if (source == LodForeignSource.ServerAssist) return ref serverForeignOutstanding;
        return ref localForeignOutstanding;
    }

    static int ForeignLimit(LodForeignSource source) =>
        source == LodForeignSource.ServerAssist
            ? MaxServerForeignOutstanding
            : MaxLocalForeignOutstanding;

    bool TryReserveForeign(LodForeignSource source)
    {
        ref int outstanding = ref ForeignOutstandingRef(source);
        int limit = ForeignLimit(source);
        while (true)
        {
            int current = Volatile.Read(ref outstanding);
            if (current >= limit) return false;
            if (Interlocked.CompareExchange(ref outstanding, current + 1, current) == current)
                return true;
        }
    }

    public int Pending
    {
        get { lock (saveGate) return pendingSaves.Count; }
    }

    // Claim rows written outside a section snapshot, strictly in order (LodColumnClaimWrite).
    readonly ConcurrentQueue<LodColumnClaimWrite> claimWrites = new();
    readonly ConcurrentQueue<LodClaimWriteCompletion> claimCompletions = new();

    /// <summary>Queue claim rows to record or drop; confirmed ones are acknowledged once durable.</summary>
    public void EnqueueClaimWrite(LodColumnClaimWrite write)
    {
        claimWrites.Enqueue(write);
        signal.Set();
    }

    public bool TryTakeClaimCompletion(out LodClaimWriteCompletion completion) =>
        claimCompletions.TryDequeue(out completion);

    public int PendingClaimWrites => claimWrites.Count;

    void WriteClaims()
    {
        var batch = new List<LodColumnClaimWrite>();
        while (claimWrites.TryDequeue(out LodColumnClaimWrite? write)) batch.Add(write);
        if (batch.Count == 0) return;
        bool succeeded = store.SaveColumnClaims(batch);
        foreach (LodColumnClaimWrite write in batch)
        {
            if (write.Confirm) claimCompletions.Enqueue(new LodClaimWriteCompletion(write.Claims, succeeded));
        }
    }

    /// <summary>
    /// Frozen snapshot bytes queued or being written. A replaced pending snapshot gives its bytes
    /// back, so this is what the queue actually holds; the server's import backpressure reads it.
    /// </summary>
    public long PendingSaveSnapshotBytes => Math.Max(0, Interlocked.Read(ref pendingSnapshotBytes));
    long pendingSnapshotBytes;
    public int SaveErrors;
    public string? FirstSaveError;
    public long SectionsWritten;

    // Includes pending and executing writes. A pending same-key replacement does not
    // increase it, which is the memory bound coalescing is meant to preserve.
    long saveOutstanding;
    readonly string? interruptMipMarker;
    readonly string? interruptMipRelease;
    int interruptMipMarked;

    public LodStorageThread(LodStore store, Action<LodSaveSnapshot>? saveAction = null,
        bool enableMipInterruptionHook = true, bool autoCommitSaves = true)
    {
        this.store = store;
        this.autoCommitSaves = autoCommitSaves;
        if (enableMipInterruptionHook)
        {
            interruptMipMarker =
                Environment.GetEnvironmentVariable("VINTAGEHORIZONS_INTERRUPT_MIP_MARKER");
            interruptMipRelease =
                Environment.GetEnvironmentVariable("VINTAGEHORIZONS_INTERRUPT_MIP_RELEASE");
        }
        usesStoreBatch = saveAction == null;
        this.saveAction = saveAction ?? (snapshot => store.SaveBlob(
            snapshot.Level, snapshot.SX, snapshot.SZ, LodStore.Serialize(snapshot),
            snapshot.ApplyToParent));
        thread = new Thread(Loop)
        {
            Name = "dodenslandscapes-storage",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        thread.Start();
    }

    /// <summary>
    /// Queue a frozen row. Newer pending revisions for the same key supersede their
    /// snapshot in place, avoiding unbounded copies while preserving the latest state.
    /// </summary>
    public bool Enqueue(LodSaveSnapshot snapshot)
    {
        lock (saveGate)
        {
            if (!running) return false;
            long key = snapshot.Key;
            if (pendingSaves.TryGetValue(key, out LodSaveSnapshot? pending))
            {
                if (snapshot.Revision > pending.Revision)
                {
                    pendingSaves[key] = snapshot;
                    Interlocked.Add(ref pendingSnapshotBytes, snapshot.EstimatedBytes - pending.EstimatedBytes);
                }
            }
            else
            {
                pendingSaves[key] = snapshot;
                saveOrder.Enqueue(key);
                Interlocked.Increment(ref saveOutstanding);
                Interlocked.Add(ref pendingSnapshotBytes, snapshot.EstimatedBytes);
            }
            if (autoCommitSaves) signal.Set();
        }
        return true;
    }

    /// <summary>Publish the currently coalesced checkpoint to the storage owner.</summary>
    public void CommitPendingSaves()
    {
        lock (saveGate) commitRequested = true;
        signal.Set();
    }

    public bool TryTakeSaveCompletion(out LodSaveCompletion completion) =>
        saveCompletions.TryDequeue(out completion);

    void Loop()
    {
        while (running)
        {
            bool didWork = false;

            // One foreign decode per pass keeps it responsive without letting a burst of
            // compressed network data indefinitely delay ordinary demand loads or saves.
            if (foreignRequests.TryDequeue(out LodForeignDecodeJob foreign))
            {
                didWork = true;
                DecodeForeign(foreign);
            }

            // Loads first: a pending read is blocking terrain from appearing, a
            // pending write is not blocking anything.
            int readsThisPass = 0;
            while (running && readsThisPass < LoadReadsPerPass && HasLoadResultCapacity()
                && loadRequests.TryPeek(out LodLoadRequest request))
            {
                if (!TryReadOne(request)) break;
                loadRequests.TryDequeue(out _); // this is the only reader of the request queue
                didWork = true;
                readsThisPass++;
            }

            if (!corruptDeletes.IsEmpty)
            {
                didWork = true;
                DeleteCorruptRows();
            }

            // Remembered climate, before the section batch: a pending read is holding a
            // patch of the world at a borrowed colour, and these rows are two kilobytes.
            while (climateLoadRequests.TryDequeue(out long climateKey))
            {
                didWork = true;
                climateLoadResults.Enqueue(new LodClimateLoadResult(climateKey,
                    store.LoadClimatePatch(
                        LodClimateMemory.PatchXOf(climateKey),
                        LodClimateMemory.PatchZOf(climateKey))));
            }

            while (climateSaves.TryDequeue(out (long Key, byte[] Data) climateSave))
            {
                didWork = true;
                store.SaveClimatePatch(
                    LodClimateMemory.PatchXOf(climateSave.Key),
                    LodClimateMemory.PatchZOf(climateSave.Key), climateSave.Data);
            }

            if (!seenDaySaves.IsEmpty)
            {
                didWork = true;
                WriteSeenDays();
            }

            if (!siblingMergeSaves.IsEmpty)
            {
                didWork = true;
                WriteSiblingMerges();
            }

            if (!assistSyncSaves.IsEmpty)
            {
                didWork = true;
                WriteAssistSync();
            }

            if (!claimWrites.IsEmpty)
            {
                didWork = true;
                WriteClaims();
            }

            if (ShouldCommit() && TryTakePendingSaveBatch(out List<LodSaveSnapshot> batch))
            {
                didWork = true;
                WriteBatch(batch);
            }

            if (!didWork)
            {
                BeforeIdleWaitForChecks?.Invoke();
                signal.WaitOne(200);
            }
        }

        // Shutting down: never drop queued work — flush queued writes before waiting on any decoder.
        while (climateSaves.TryDequeue(out (long Key, byte[] Data) last))
        {
            store.SaveClimatePatch(
                LodClimateMemory.PatchXOf(last.Key), LodClimateMemory.PatchZOf(last.Key),
                last.Data);
        }
        WriteSeenDays();
        WriteSiblingMerges();
        if (TryTakePendingSaveBatch(out List<LodSaveSnapshot> finalBatch)) WriteBatch(finalBatch);
        WriteClaims();
        // After the final section batch: a settle is only ever queued once its section is
        // durable, and a span write depends on nothing here.
        WriteAssistSync();

        // Persistence must finish before any wait for decoders. Apply completed corrupt-row
        // notices on the SQLite owner; a decoder that misses the deadline can leave the row for
        // the next session to rediscover.
        deferredDecode = null;
        StopDecodeWorkers();
        DeleteCorruptRows();
        lock (saveGate) signal.Dispose();
    }

    bool ShouldCommit()
    {
        lock (saveGate)
        {
            if (!autoCommitSaves && !commitRequested) return false;
            commitRequested = false;
            return true;
        }
    }

    bool TryTakePendingSaveBatch(out List<LodSaveSnapshot> batch)
    {
        batch = new List<LodSaveSnapshot>();
        while (TryTakePendingSave(out LodSaveSnapshot snapshot)) batch.Add(snapshot);
        return batch.Count > 0;
    }

    bool TryTakePendingSave(out LodSaveSnapshot snapshot)
    {
        lock (saveGate)
        {
            while (saveOrder.Count > 0)
            {
                long key = saveOrder.Dequeue();
                if (!pendingSaves.Remove(key, out LodSaveSnapshot? pending) || pending == null) continue;
                snapshot = pending;
                return true;
            }
        }
        snapshot = null!;
        return false;
    }

    bool TryReadOne(LodLoadRequest request)
    {
        if (deferredDecode is { } deferred) return TryDispatchDecode(deferred);
        if (loadFunc == null && decodeWorkers != null) return ReadForDecode(request);

        long key = request.Key;
        LodSection? section = null;
        long readStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            section = loadFunc?.Invoke(key);
        }
        catch (Exception e)
        {
            NoteLoadError(e);
        }
        // Read + decode time, monotonic; the join timeline diffs it (telemetry only).
        Interlocked.Add(ref readDecodeTicks, Math.Max(0, System.Diagnostics.Stopwatch.GetTimestamp() - readStarted));
        Interlocked.Increment(ref readDecodeCount);

        PublishLoadResult(request, section);
        return true;
    }

    void NoteLoadError(Exception e)
    {
        Interlocked.Increment(ref LoadErrors);
        try { FirstLoadError ??= e.ToString(); } catch { /* diagnostics must not kill the thread */ }
    }

    /// <summary>The SQL half, on this thread: read the raw row and hand it to a decode worker.</summary>
    bool ReadForDecode(LodLoadRequest request)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        LodSectionBlobRead read = default;
        try
        {
            read = store.ReadSectionBlob(request.Key);
        }
        catch (Exception e)
        {
            NoteLoadError(e);
        }
        long sql = Math.Max(0, System.Diagnostics.Stopwatch.GetTimestamp() - started);
        Interlocked.Add(ref sqlReadTicks, sql);
        Interlocked.Increment(ref sqlReadCount);

        if (!read.Found || read.Blob == null)
        {
            Interlocked.Add(ref readDecodeTicks, sql);
            Interlocked.Increment(ref readDecodeCount);
            PublishLoadResult(request, null);
            return true;
        }

        return TryDispatchDecode(new LodDecodeJob(request, read.Blob, read.Rowid, read.OpenGeneration,
            sql, EstimateDecodedBytes(read.Blob)));
    }

    static long EstimateDecodedBytes(byte[] blob)
    {
        if (blob.Length < LodStore.V5HeaderBytes || blob[0] != LodStore.CurrentBlobFormatVersion)
            return Math.Max(blob.Length * 4L, 4096L);

        uint unpacked = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(1, sizeof(uint)));
        // A packed run can use three payload bytes and occupies eight in memory. Allow for
        // that expansion plus the section's column offsets and masks.
        return Math.Min(3L * unpacked + 24 * 1024, LodStore.MaxUnpackedSectionBytes);
    }

    bool TryDispatchDecode(LodDecodeJob job)
    {
        if (!HasLoadResultCapacity(job.ReservedBytes))
        {
            deferredDecode = job;
            return false;
        }

        deferredDecode = null;
        Interlocked.Add(ref reservedDecodeBytes, job.ReservedBytes);
        Interlocked.Increment(ref decodeInFlight);
        decodeJobs.Enqueue(job);
        decodeSignal.Release();
        return true;
    }

    void DecodeLoop()
    {
        try
        {
            while (true)
            {
                decodeSignal.Wait();
                if (decodeJobs.TryDequeue(out LodDecodeJob job))
                {
                    try { DecodeOne(job); }
                    catch (Exception e) { NoteLoadError(e); }
                }
                // Released with nothing queued only by StopDecodeWorkers, after the last dispatch.
                else if (!decodeRunning) return;
            }
        }
        finally
        {
            // The last worker may leave after the join deadline. The gate also covers the
            // shutdown Release, so nobody can still be using the semaphore when it is disposed.
            lock (saveGate)
                if (--liveDecodeWorkers == 0) decodeSignal.Dispose();
        }
    }

    /// <summary>The decode half, on a worker: decompress, answer, and route a corrupt row home.</summary>
    void DecodeOne(LodDecodeJob job)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        LodSection? section;
        try
        {
            try
            {
                section = store.DecodeSectionBlob(job.Request.Key, job.Blob, out bool corrupt);
                if (corrupt)
                {
                    corruptDeletes.Enqueue(new LodCorruptDelete(job.Request.Key, job.OpenGeneration, job.Rowid, job.Blob));
                    WakeStorage();
                }
                else if (section != null && !store.IsOpenGeneration(job.OpenGeneration))
                    section = null;
            }
            catch (Exception e)
            {
                section = null;
                NoteLoadError(e);
            }

            long decode = Math.Max(0, System.Diagnostics.Stopwatch.GetTimestamp() - started);
            Interlocked.Add(ref decodeTicks, decode);
            Interlocked.Increment(ref decodeCount);
            if (job.Blob.Length > 0)
            {
                if (job.Blob[0] == LodStore.LegacyBlobFormatVersion) Interlocked.Increment(ref decodeV4Count);
                else if (job.Blob[0] == LodStore.CurrentBlobFormatVersion) Interlocked.Increment(ref decodeV5Count);
            }
            Interlocked.Add(ref readDecodeTicks, job.SqlTicks + decode);
            Interlocked.Increment(ref readDecodeCount);
            // Publish the actual bytes and answer before releasing the reservation and slot.
            PublishLoadResult(job.Request, section);
        }
        finally
        {
            Interlocked.Add(ref reservedDecodeBytes, -job.ReservedBytes);
            Interlocked.Decrement(ref decodeInFlight);
            if (running && !loadRequests.IsEmpty) WakeStorage();
        }
    }

    void WakeStorage()
    {
        try { signal.Set(); } catch (ObjectDisposedException) { /* storage owner exited */ }
    }

    void DeleteCorruptRows()
    {
        while (corruptDeletes.TryDequeue(out LodCorruptDelete bad))
        {
            try
            {
                if (store.DeleteCorruptSectionIfCurrent(bad.Key, bad.OpenGeneration, bad.Rowid, bad.Blob))
                    Interlocked.Increment(ref CorruptRowsDeleted);
            }
            catch (Exception e)
            {
                NoteLoadError(e);
            }
        }
    }

    /// <summary>
    /// Let the workers finish dispatched rows with one shared join deadline. Called by the
    /// storage thread once it has finished saving and can no longer dispatch work.
    /// </summary>
    void StopDecodeWorkers()
    {
        Thread[]? workers = decodeWorkers;
        if (workers == null)
        {
            decodeSignal.Dispose();
            return;
        }
        lock (saveGate)
        {
            decodeRunning = false;
            decodeSignal.Release(workers.Length);
        }
        BeforeDecodeJoinForChecks?.Invoke();
        long deadline = Environment.TickCount64 + DecodeShutdownTimeoutMs;
        foreach (Thread worker in workers)
        {
            int remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0) break;
            worker.Join(remaining);
        }
    }

    void PublishLoadResult(LodLoadRequest request, LodSection? section)
    {
        long key = request.Key;
        if (section != null) Interlocked.Increment(ref SectionsRead);

        // Always answer, even on failure/miss: the requester clears its in-flight
        // marker from this queue and would otherwise never retry the key.
        long estimatedBytes = section?.EstimatedContentBytes ?? 0;
        long queuedBytes = Interlocked.Add(ref loadResultBytes, estimatedBytes);
        long seenPeak = Volatile.Read(ref peakLoadResultBytes);
        while (queuedBytes > seenPeak)
        {
            long previous = Interlocked.CompareExchange(ref peakLoadResultBytes, queuedBytes, seenPeak);
            if (previous == seenPeak) break;
            seenPeak = previous;
        }
        loadResults.Enqueue(new LodLoadResult(
            key, section, estimatedBytes, Environment.TickCount64, request.RequestId));
    }

    void DecodeForeign(LodForeignDecodeJob job)
    {
        LodSection? section = null;
        try
        {
            // Null deliberately defers every registry lookup to the owning thread.
            section = store.DeserializeForeign(job.Blob, null);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref ForeignDecodeErrors);
            try { FirstForeignDecodeError ??= e.ToString(); } catch { /* diagnostics must not kill the thread */ }
        }

        long estimatedBytes = section?.EstimatedContentBytes ?? 0;
        Interlocked.Add(ref foreignResultBytes, estimatedBytes);
        foreignResults.Enqueue(new LodForeignDecodeResult(
            job.Epoch, job.Key, job.Source, section,
            job.SourceRowid, job.ExpectedContentRevision,
            estimatedBytes, Environment.TickCount64));
    }

    public int LoadErrors;
    public string? FirstLoadError;
    public long SectionsRead;
    public int ForeignDecodeErrors;
    public string? FirstForeignDecodeError;

    void WriteOne(LodSaveSnapshot snap)
    {
        bool succeeded = false;
        string? error = null;
        try
        {
            saveAction(snap);
            SectionsWritten++;
            succeeded = true;

            // Sandbox-only crash-recovery hook. The marker is published only after a row
            // carrying the durable propagation flag has been written. Pausing this one
            // writer prevents a later clearing snapshot from overtaking the runner before
            // it interrupts the exact pidfile-verified client. Ordinary processes have no
            // marker path and never enter this branch.
            if (snap.ApplyToParent && !string.IsNullOrEmpty(interruptMipMarker)
                && Interlocked.CompareExchange(ref interruptMipMarked, 1, 0) == 0)
            {
                File.WriteAllText(interruptMipMarker,
                    $"{snap.Level},{snap.SX},{snap.SZ},{DateTime.UtcNow:o}\n");
                while (running && !string.IsNullOrEmpty(interruptMipRelease)
                    && !File.Exists(interruptMipRelease))
                {
                    Thread.Sleep(25);
                }
            }
        }
        catch (Exception e)
        {
            error = e.ToString();
            Interlocked.Increment(ref SaveErrors);
            try { FirstSaveError ??= error; } catch { /* never let diagnostics kill the thread */ }
        }
        finally
        {
            saveCompletions.Enqueue(new LodSaveCompletion(
                snap.Key, snap.Revision, succeeded, error, snap.ColumnClaims, snap.ColumnClaimDeletions));
            Interlocked.Decrement(ref saveOutstanding);
            Interlocked.Add(ref pendingSnapshotBytes, -snap.EstimatedBytes);
        }
    }

    /// <summary>Checks only: runs after the writer takes ownership of a frozen batch.</summary>
    internal Action<IReadOnlyList<LodSaveSnapshot>>? BeforeSaveBatchForChecks;
    internal Action? BeforeIdleWaitForChecks;
    internal Action? BeforeDecodeJoinForChecks;

    void WriteBatch(List<LodSaveSnapshot> batch)
    {
        if (!usesStoreBatch)
        {
            foreach (LodSaveSnapshot snapshot in batch) WriteOne(snapshot);
            return;
        }

        string?[]? rowErrors = null;
        bool batchCommitted = false;
        string? batchError = null;
        try
        {
            BeforeSaveBatchForChecks?.Invoke(batch);
            rowErrors = store.SaveBatch(batch);
            batchCommitted = true;

            for (int i = 0; i < batch.Count; i++)
            {
                if (rowErrors[i] == null)
                {
                    Interlocked.Increment(ref SectionsWritten);
                    PublishMipInterruptionMarker(batch[i]);
                }
                else
                {
                    Interlocked.Increment(ref SaveErrors);
                    try { FirstSaveError ??= rowErrors[i]; } catch { /* never let diagnostics kill the thread */ }
                }
            }
        }
        catch (Exception e)
        {
            batchError = e.ToString();
            Interlocked.Add(ref SaveErrors, batch.Count);
            try { FirstSaveError ??= batchError; } catch { /* never let diagnostics kill the thread */ }
        }
        finally
        {
            for (int i = 0; i < batch.Count; i++)
            {
                bool itemSucceeded = batchCommitted && rowErrors != null && rowErrors[i] == null;
                string? itemError = itemSucceeded ? null : (batchError ?? rowErrors?[i] ?? "save failed");
                saveCompletions.Enqueue(new LodSaveCompletion(
                    batch[i].Key, batch[i].Revision, itemSucceeded, itemError,
                    batch[i].ColumnClaims, batch[i].ColumnClaimDeletions));
                Interlocked.Add(ref pendingSnapshotBytes, -batch[i].EstimatedBytes);
            }
            Interlocked.Add(ref saveOutstanding, -batch.Count);
        }
    }

    void PublishMipInterruptionMarker(LodSaveSnapshot snap)
    {
        if (!snap.ApplyToParent || string.IsNullOrEmpty(interruptMipMarker)
            || Interlocked.CompareExchange(ref interruptMipMarked, 1, 0) != 0) return;

        File.WriteAllText(interruptMipMarker,
            $"{snap.Level},{snap.SX},{snap.SZ},{DateTime.UtcNow:o}\n");
        while (running && !string.IsNullOrEmpty(interruptMipRelease)
            && !File.Exists(interruptMipRelease))
        {
            Thread.Sleep(25);
        }
    }

    /// <summary>
    /// Block until every queued section has been written. Called before the store is
    /// closed on leave-world; without it a crash-free exit could still lose sections.
    /// </summary>
    public bool Drain(int timeoutMs = 15000)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        CommitPendingSaves();
        while (Backlog > 0 && clock.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(10);
        }
        return Backlog == 0;
    }

    /// <summary>Sections enqueued but not yet written - surfaced in the stats line.</summary>
    public long Backlog => Math.Max(0, Interlocked.Read(ref saveOutstanding));

    public void Dispose()
    {
        lock (saveGate)
        {
            if (running)
            {
                running = false;
                signal.Set();
            }
        }
        thread.Join(15000);
    }
}
