using System.Collections.Concurrent;
using System.Diagnostics;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace VintageHorizons.Net;

/// <summary>
/// The world tables a savegame import's capture reads, fixed once the world's blocks are final
/// and shared read-only with the worker (<see cref="LodPipeline.DirectImportTables"/>).
/// </summary>
internal sealed record LodDirectImportCaptureTables(
    bool[] Reeds, byte[] SubmergedSlabs, string?[] WetVariants, LodSavegameDecodeContext DecodeContext);

/// <summary>
/// One request to import one chunk column straight out of the savegame (plan phase 3). Carries
/// everything publication must re-prove: the world it was issued for, a unique attempt, the
/// column and its level-0 section, the fingerprint the startup index read, and the column's
/// live revision when it was issued - always 0, because a live-owned column never gets one.
/// </summary>
internal sealed record LodDirectImportTicket(
    long WorldEpoch, long AttemptId, int Cx, int Cz, long SectionKey,
    ulong? ExpectedFingerprint, long LiveRevision = 0, bool IsFrontier = false);

/// <summary>What the worker made of one ticket.</summary>
internal enum EnumDirectImportRead
{
    /// <summary>Read, decoded and captured: <see cref="LodDirectImportResult.Capture"/> is ready to publish.</summary>
    Ok,

    /// <summary>Read, decoded and captured for measurement only (shadow mode); the capture is already discarded.</summary>
    Shadowed,

    /// <summary>Cannot be captured privately: oversized, unsupported, or incomplete coverage.</summary>
    Fallback,

    /// <summary>The map chunk reports an unfinished generation pass.</summary>
    UnfinishedPass,

    /// <summary>The map chunk or a chunk row is absent. Defer; never fill the gap.</summary>
    Missing,

    /// <summary>The bytes did not decode, or decoding failed. Retry a bounded number of times.</summary>
    Corrupt,

    /// <summary>The game held the file through every retry. Requeue; the reader stays on.</summary>
    Transient,

    /// <summary>The reader is off for the session.</summary>
    Unavailable,

    /// <summary>The live game touched the column, or the world changed, while it was being read.</summary>
    Vetoed,

    /// <summary>The worker is shutting down; the ticket was not read.</summary>
    Stopped,
}

/// <summary>One ticket's outcome, with what it cost, handed back to the owning thread.</summary>
internal sealed class LodDirectImportResult
{
    public required LodDirectImportTicket Ticket;
    public EnumDirectImportRead Kind;

    /// <summary>Set only for <see cref="EnumDirectImportRead.Ok"/>; holds a pooled batch until applied or discarded.</summary>
    public CaptureResult? Capture;

    /// <summary>The sealed Rule 2 fingerprint of the rows actually read, when they had one.</summary>
    public ulong Fingerprint;
    public bool FingerprintValid;
    public bool PassFinished;
    public long StoredBytes;
    public double ReadMs, DecodeMs, CaptureMs;
    public string Reason = "";

    /// <summary>Bytes the result retains until it is published.</summary>
    public long EstimatedBytes => Capture?.EstimatedBytes ?? 0;

    /// <summary>Give the capture's pooled batch back, exactly once. Safe to call again.</summary>
    public void Discard()
    {
        if (Capture is { } capture && capture.RunsByColumn.Length > 0)
        {
            LodMeshArrays.ReturnColumnBatch(capture.RunsByColumn);
            capture.RunsByColumn = Array.Empty<ulong[]?>();
        }
        Capture = null;
    }
}

/// <summary>
/// The direct import's one private worker (plan phase 3): it owns the savegame import reader,
/// the column decoder and the capture of what they produce, on a thread of its own. Nothing it
/// does goes through <see cref="LodWorker"/>'s capture queue, whose 24-deep backlog would stall
/// live captures behind an import; its results wait in a queue of their own, which the owning
/// thread drains only after every live result (<see cref="LodDirectImport.ApplyReady(long, double)"/>).
///
/// It reads the live-ownership tracker between reading and decoding and again after capture, so
/// a column the game touches meanwhile is dropped as early as possible; publication proves it
/// again on the owning thread, because only there is the answer final.
/// </summary>
internal sealed class LodDirectImportWorker : IDisposable
{
    readonly LodSavegameImportReader reader;
    readonly LodSavegameColumnDecoder decoder;
    readonly LodDirectImportCaptureTables tables;
    readonly LodLiveColumnOwnership ownership;
    readonly bool shadow;
    readonly int chunksY;
    readonly ConcurrentQueue<LodDirectImportTicket> tickets = new();
    readonly ConcurrentQueue<LodDirectImportResult> results = new();
    readonly AutoResetEvent signal = new(false);
    readonly ManualResetEventSlim stopEvent = new(false);
    readonly Thread? thread;
    volatile bool stopping;
    int executing;
    bool disposed;

    /// <summary>Errors the worker swallowed while processing, and the first of them.</summary>
    public int Errors;
    public string? FirstError;

    public LodDirectImportWorker(LodSavegameImportReader reader, LodDirectImportCaptureTables tables,
        LodLiveColumnOwnership ownership, bool shadow, bool startThread = true)
    {
        this.reader = reader;
        this.tables = tables;
        this.ownership = ownership;
        this.shadow = shadow;
        chunksY = tables.DecodeContext.ChunksY;
        decoder = new LodSavegameColumnDecoder(tables.DecodeContext);
        if (!startThread) return;
        thread = new Thread(Loop)
        {
            Name = "dodenslandscapes-import",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        thread.Start();
    }

    /// <summary>Tickets queued or being read.</summary>
    public int InFlight => tickets.Count + Volatile.Read(ref executing);

    /// <summary>Results waiting for the owning thread.</summary>
    public int PendingResults => results.Count;

    public bool Stopping => stopping;
    public LodSavegameImportReader Reader => reader;
    public LodSavegameColumnDecoder Decoder => decoder;

    public void Enqueue(LodDirectImportTicket ticket)
    {
        tickets.Enqueue(ticket);
        signal.Set();
    }

    public bool TryTakeResult(out LodDirectImportResult result) => results.TryDequeue(out result!);

    /// <summary>Checks only: take the next queued ticket without processing it, to reorder completions.</summary>
    internal bool TryTakeTicketForChecks(out LodDirectImportTicket ticket) => tickets.TryDequeue(out ticket!);

    /// <summary>Checks only: hand back a result as the worker thread would.</summary>
    internal void PublishForChecks(LodDirectImportResult result) => results.Enqueue(result);

    void Loop()
    {
        while (!stopping)
        {
            if (!tickets.TryDequeue(out LodDirectImportTicket? ticket))
            {
                signal.WaitOne(250);
                continue;
            }
            Interlocked.Increment(ref executing);
            try
            {
                LodDirectImportResult result = Process(ticket);
                if (stopping) result.Discard();
                results.Enqueue(result);
            }
            finally
            {
                Interlocked.Decrement(ref executing);
            }
        }
    }

    /// <summary>
    /// Reads, decodes and captures one ticket on the calling thread. The worker thread calls
    /// this; the fast checks call it directly. Never throws: a failure is an outcome.
    /// </summary>
    public LodDirectImportResult Process(LodDirectImportTicket ticket)
    {
        var result = new LodDirectImportResult { Ticket = ticket };
        if (stopping)
        {
            result.Kind = EnumDirectImportRead.Stopped;
            return result;
        }
        if (!Dormant(ticket))
        {
            result.Kind = EnumDirectImportRead.Vetoed;
            result.Reason = "the live game touched the column before it was read";
            return result;
        }

        try
        {
            // Opened lazily, here: a file the game holds while it is opened leaves the reader
            // closed, which is busy, not broken, so the column comes back to be retried.
            if (reader.State == EnumSavegameReadState.Closed && !reader.Stopping && !reader.Open()
                && reader.State == EnumSavegameReadState.Closed)
            {
                result.Kind = stopping ? EnumDirectImportRead.Stopped : EnumDirectImportRead.Transient;
                result.Reason = "the savegame was busy when the import opened it";
                return result;
            }
            long started = Stopwatch.GetTimestamp();
            EnumImportReadOutcome read = reader.ReadColumnWithRetry(ticket.Cx, ticket.Cz, chunksY,
                out LodSavegameColumnRows? rows, () => stopping, ms => stopEvent.Wait(ms));
            result.ReadMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (rows != null)
            {
                result.StoredBytes = rows.StoredBytes;
                result.FingerprintValid = rows.FingerprintValid;
                if (rows.FingerprintValid) result.Fingerprint = rows.SealedFingerprint;
                result.Reason = rows.Reason;
            }

            // A usable map row can prove unfinished generation even when a missing or
            // unhashable vertical row would prevent the column from reaching the decoder.
            if (rows is { MapChunk: { } map } && (read == EnumImportReadOutcome.Missing || !rows.FingerprintValid)
                && LodSavegameColumnDecoder.TryReadMapChunkPass(map, out int pass)
                && pass != (int)EnumWorldGenPass.Done)
            {
                result.Kind = EnumDirectImportRead.UnfinishedPass;
                result.Reason = $"the column stopped at generation pass {pass}, not {(int)EnumWorldGenPass.Done}";
                return result;
            }

            switch (read)
            {
                case EnumImportReadOutcome.Transient:
                    result.Kind = EnumDirectImportRead.Transient;
                    return result;
                case EnumImportReadOutcome.Missing:
                    result.Kind = EnumDirectImportRead.Missing;
                    return result;
                case EnumImportReadOutcome.Oversized:
                    result.Kind = EnumDirectImportRead.Fallback;
                    return result;
                case EnumImportReadOutcome.Unavailable:
                    result.Kind = stopping || reader.Stopping ? EnumDirectImportRead.Stopped : EnumDirectImportRead.Unavailable;
                    result.Reason = reader.DisabledReason;
                    return result;
            }

            if (rows == null || !rows.FingerprintValid)
            {
                // Nothing true could be claimed for it, so the game's loader handles it.
                result.Kind = EnumDirectImportRead.Fallback;
                result.Reason = "the rows read carry no fingerprint";
                return result;
            }
            if (!Dormant(ticket))
            {
                result.Kind = EnumDirectImportRead.Vetoed;
                result.Reason = "the live game touched the column while it was read";
                return result;
            }

            started = Stopwatch.GetTimestamp();
            EnumColumnDecodeOutcome decoded = decoder.Decode(rows, out LodDecodedColumn? column,
                out string reason, out bool unfinishedPass);
            result.DecodeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            result.Reason = reason;
            switch (decoded)
            {
                case EnumColumnDecodeOutcome.FallbackRequired:
                    result.Kind = unfinishedPass ? EnumDirectImportRead.UnfinishedPass : EnumDirectImportRead.Fallback;
                    return result;
                case EnumColumnDecodeOutcome.Missing:
                    result.Kind = EnumDirectImportRead.Missing;
                    return result;
                case EnumColumnDecodeOutcome.Corrupt:
                    result.Kind = EnumDirectImportRead.Corrupt;
                    return result;
            }
            // A successful decode proved Done on the same map chunk as the captured rows.
            result.PassFinished = decoded == EnumColumnDecodeOutcome.Ok;

            started = Stopwatch.GetTimestamp();
            CaptureResult? capture = LodWorker.Capture(Job(ticket, column!));
            result.CaptureMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (capture == null)
            {
                result.Kind = EnumDirectImportRead.Fallback;
                result.Reason = "the column captured nothing";
                return result;
            }
            result.Capture = capture;

            if (stopping || !Dormant(ticket))
            {
                result.Discard();
                result.Kind = stopping ? EnumDirectImportRead.Stopped : EnumDirectImportRead.Vetoed;
                result.Reason = "the live game touched the column while it was captured";
                return result;
            }
            if (!HasCompleteCoverage(capture))
            {
                result.Discard();
                result.Kind = EnumDirectImportRead.Fallback;
                result.Reason = "the capture did not cover all 1,024 block columns in the chunk";
                return result;
            }
            if (shadow)
            {
                // Comparison mode: measured, then thrown away. The cache never sees it.
                result.Discard();
                result.Kind = EnumDirectImportRead.Shadowed;
                return result;
            }
            result.Kind = EnumDirectImportRead.Ok;
            return result;
        }
        catch (Exception e)
        {
            result.Discard();
            if (Interlocked.Increment(ref Errors) == 1) FirstError = e.ToString();
            result.Kind = stopping ? EnumDirectImportRead.Stopped : EnumDirectImportRead.Corrupt;
            result.Reason = e.Message;
            return result;
        }
    }

    bool Dormant(LodDirectImportTicket ticket) =>
        ownership.StillDormant(ticket.WorldEpoch, ticket.Cx, ticket.Cz, ticket.LiveRevision);

    static bool HasCompleteCoverage(CaptureResult capture)
    {
        const int width = LodWorldGenSections.ChunkBlocks;
        int startX = LodWorldGenSections.ChunkColumnOffset(capture.Cx);
        int startZ = LodWorldGenSections.ChunkColumnOffset(capture.Cz);
        for (int z = startZ; z < startZ + width; z++)
        for (int x = startX; x < startX + width; x++)
        {
            if (capture.RunsByColumn[LodSection.ColumnIndex(x, z)] == null) return false;
        }
        return true;
    }

    /// <summary>The capture job for a decoded column: never a sighting, as the decoder checks require.</summary>
    CaptureJob Job(LodDirectImportTicket ticket, LodDecodedColumn column) => new()
    {
        Epoch = ticket.WorldEpoch,
        Cx = ticket.Cx,
        Cz = ticket.Cz,
        SnowStateObserved = false,
        Source = EnumCaptureSource.DirectSavegameImport,
        Decoded = column,
        Chunks = Array.Empty<Vintagestory.API.Common.IWorldChunk?>(),
        RainMap = column.RainHeights,
        Chisels = column.Chisels,
        Foliage = column.Foliage,
        Reeds = tables.Reeds,
        SubmergedSlabs = tables.SubmergedSlabs,
        WetVariants = tables.WetVariants,
    };

    /// <summary>
    /// Stop promptly: no new ticket starts, a read waiting on the game's lock or running a query
    /// is interrupted, and the thread is joined. Results still queued are discarded here, their
    /// pooled batches returned. Idempotent.
    /// </summary>
    public bool Stop(int joinTimeoutMs = 2000)
    {
        stopping = true;
        stopEvent.Set();
        reader.Interrupt();
        signal.Set();
        bool joined = thread == null || thread.Join(joinTimeoutMs);
        while (tickets.TryDequeue(out _)) { }
        DiscardResults();
        return joined;
    }

    /// <summary>Return every queued result's pooled batch; for shutdown and world changes.</summary>
    public int DiscardResults()
    {
        int discarded = 0;
        while (results.TryDequeue(out LodDirectImportResult? result))
        {
            result.Discard();
            discarded++;
        }
        return discarded;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        bool joined = Stop();
        reader.Dispose();
        // A thread that did not join in time still holds these; leave them to the finalizer
        // rather than dispose an event it may yet wait on.
        if (!joined) return;
        signal.Dispose();
        stopEvent.Dispose();
    }
}
