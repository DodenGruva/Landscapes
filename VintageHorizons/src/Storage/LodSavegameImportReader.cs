using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;

namespace VintageHorizons;

/// <summary>What one attempt to read a chunk column straight out of the savegame found.</summary>
public enum EnumImportReadOutcome
{
    /// <summary>The map chunk and every vertical chunk row were read, inside one snapshot.</summary>
    Ok,

    /// <summary>
    /// The game held the file (<c>SQLITE_BUSY</c>, <c>SQLITE_LOCKED</c>). Nothing is wrong: try
    /// again after <see cref="LodSavegameImportReader.RetryDelayMilliseconds"/>. The reader stays usable.
    /// </summary>
    Transient,

    /// <summary>
    /// The map chunk or one of the column's chunk rows is absent (or not a blob). The game
    /// discards and regenerates a column it finds partial, so the import must never fill the
    /// gap: defer the column instead.
    /// </summary>
    Missing,

    /// <summary>
    /// A row claims more bytes than the import is willing to hold (G291). The game can still
    /// load it, so the column belongs to the engine's own loader.
    /// </summary>
    Oversized,

    /// <summary>The reader is closed or was disabled by a schema or I/O failure.</summary>
    Unavailable,
}

/// <summary>
/// The stored rows of one chunk column, copied out of one short read transaction into arrays
/// this object owns. Nothing here refers to the database any more.
/// </summary>
public sealed class LodSavegameColumnRows
{
    public int Cx, Cz;

    /// <summary>Vertical chunks the world has; <see cref="Chunks"/> has one slot per chunk y.</summary>
    public int ChunksY;

    /// <summary>The <c>mapchunk</c> row's bytes, or null when it is absent.</summary>
    public byte[]? MapChunk;

    /// <summary>Each chunk row's bytes by chunk y, or null when that row is absent or NULL.</summary>
    public required byte[]?[] Chunks;

    /// <summary>Chunk rows present with data.</summary>
    public int RowsPresent;

    /// <summary>
    /// The Rule 2 landscape fingerprint over exactly the rows read, accumulated the same way
    /// <see cref="LodSavegameScan.FingerprintColumn"/> does. Valid only with
    /// <see cref="FingerprintValid"/>: an oversized row is not read, so it cannot be hashed.
    /// </summary>
    public LodColumnFingerprint Fingerprint;

    public bool FingerprintValid;

    /// <summary>The fingerprint as stored claims compare it (<see cref="LodSavegameScan.Seal"/>).</summary>
    public ulong SealedFingerprint => LodSavegameScan.Seal(Fingerprint);

    /// <summary>Bytes copied out of the savegame for this column.</summary>
    public long StoredBytes;

    /// <summary>Why the read did not come back <see cref="EnumImportReadOutcome.Ok"/>; empty when it did.</summary>
    public string Reason = "";
}

/// <summary>
/// Reads one chunk column at a time straight out of the world's savegame, read-only, for the
/// direct import (plan phase 2). It is deliberately not <see cref="LodSavegameReader"/>: that
/// connection serves the index and the background audit, and import pressure on it could starve
/// claim refreshes. This one has a connection of its own, so the two never queue behind each
/// other.
///
/// Each column is read inside one short explicit read transaction - map chunk sizes, chunk row
/// sizes, then the bytes - so the rows agree with each other, and the transaction is closed
/// before anything is decoded or anyone waits. Sizes are checked before any blob is copied
/// (G291). The game holding the file is ordinary and reported as
/// <see cref="EnumImportReadOutcome.Transient"/>; only a schema surprise or a real I/O failure
/// turns the reader off.
///
/// One thread at a time: every call takes the reader's lock. It never changes the world's
/// journal mode, and reads WAL, rollback-journal and journal-less worlds alike.
/// </summary>
public sealed class LodSavegameImportReader : IDisposable
{
    /// <summary>SQLite result codes the game's own saves cause while it holds the file.</summary>
    public const int SqliteBusy = 5;
    public const int SqliteLocked = 6;

    /// <summary>Attempts <see cref="ReadColumnWithRetry"/> makes before reporting a transient outcome.</summary>
    public const int MaxTransientAttempts = 4;

    /// <summary>Default size ceilings (G291): far above any real row, far below a hostile claim.</summary>
    public const int DefaultMaxChunkRowBytes = 16 * 1024 * 1024;
    public const int DefaultMaxMapChunkRowBytes = 4 * 1024 * 1024;
    public const long DefaultMaxColumnBytes = 32L * 1024 * 1024;

    /// <summary>
    /// How long a statement waits for the game to let go of the file before reporting busy.
    /// Short on purpose: an import that waits ten seconds holds its worker for ten seconds,
    /// where a transient outcome lets it do something else and come back.
    /// </summary>
    public const int DefaultBusyTimeoutSeconds = 2;

    readonly ILogger logger;
    readonly string path;
    readonly object gate = new();
    readonly byte[][] watched;
    readonly int busyTimeoutSeconds;

    // Volatile: Interrupt reads them from another thread, without the lock a running read holds.
    volatile SqliteConnection? connection;
    volatile SqliteCommand? activeCommand;
    volatile bool stopping;

    public EnumSavegameReadState State { get; private set; } = EnumSavegameReadState.Closed;
    public string DisabledReason { get; private set; } = "";
    public string JournalMode { get; private set; } = "";
    public bool Available => State == EnumSavegameReadState.Ready && !stopping;

    /// <summary>True once <see cref="Interrupt"/> has been called: no further read starts.</summary>
    public bool Stopping => stopping;

    /// <summary>
    /// Stop reading, promptly, from any thread (plan phase 3 shutdown). No new read starts; a
    /// running statement is interrupted (<c>sqlite3_interrupt</c>), and a statement waiting out
    /// the game's lock gives up at its next retry instead of after
    /// <see cref="DefaultBusyTimeoutSeconds"/>: Microsoft.Data.Sqlite re-reads the command timeout
    /// between its 150 ms busy retries, and a negative one has always expired. Never takes the
    /// reader's lock, so it cannot wait behind the read it is stopping. The reader stays closed
    /// to new work; <see cref="Dispose"/> still releases the connection.
    /// </summary>
    public void Interrupt()
    {
        stopping = true;
        if (activeCommand is { } running)
        {
            try { running.CommandTimeout = -1; } catch { /* the command already finished */ }
        }
        if (connection is { } live)
        {
            try
            {
                // A SafeHandle: a connection closed meanwhile throws here rather than reaching
                // freed native memory.
                if (live.Handle is { IsInvalid: false, IsClosed: false } handle)
                    SQLitePCL.raw.sqlite3_interrupt(handle);
            }
            catch { /* closed or closing: nothing left to interrupt */ }
        }
    }

    /// <summary>Thrown between statements once <see cref="Interrupt"/> has been called.</summary>
    void ThrowIfStopping()
    {
        if (stopping) throw new OperationCanceledException("the savegame import reader is stopping");
    }

    public int MaxChunkRowBytes { get; init; } = DefaultMaxChunkRowBytes;
    public int MaxMapChunkRowBytes { get; init; } = DefaultMaxMapChunkRowBytes;
    public long MaxColumnBytes { get; init; } = DefaultMaxColumnBytes;

    /// <summary>Counters for status lines and the harness.</summary>
    public long ColumnsRead, TransientFailures, MissingColumns, OversizedColumns, StoredBytesRead;

    /// <summary>Runs after the first SELECT inside the transaction. Checks only.</summary>
    internal Action? InsideTransactionForTest;
    /// <summary>Runs once a cold-open probe is tracked and is about to execute. Checks only.</summary>
    internal Action? OpenProbeForTest;

    /// <param name="fingerprintBlockEntityClasses">
    /// The block-entity class codes the Rule 2 fingerprint keeps
    /// (<see cref="LodSavegameScan.FingerprintWatches"/>), the same set the index's
    /// <see cref="LodSavegameScan"/> was given, so the fingerprint computed here matches it.
    /// </param>
    public LodSavegameImportReader(ILogger logger, string savegamePath,
        IReadOnlyCollection<string>? fingerprintBlockEntityClasses = null,
        int busyTimeoutSeconds = DefaultBusyTimeoutSeconds)
    {
        this.logger = logger;
        path = savegamePath;
        watched = LodSavegameScan.EncodeWatchedClasses(fingerprintBlockEntityClasses);
        this.busyTimeoutSeconds = Math.Max(1, busyTimeoutSeconds);
    }

    /// <summary>
    /// Opens the savegame read-only and proves it has the two tables this reads. A file that
    /// cannot be opened, or has an unfamiliar schema, disables the reader for the session.
    /// </summary>
    public bool Open()
    {
        lock (gate)
        {
            if (stopping) return false;
            if (State != EnumSavegameReadState.Closed) return Available;
            try
            {
                if (!File.Exists(path))
                {
                    Disable($"the savegame is not at {path}");
                    return false;
                }

                var builder = new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                };
                var opened = new SqliteConnection(builder.ConnectionString);
                opened.DefaultTimeout = busyTimeoutSeconds;
                connection = opened;
                opened.Open();

                // Detected, never set: assigning a journal mode would change the player's world.
                JournalMode = LodSavegameReader.ReadJournalMode(opened, TrackOpenProbe);
                if (!LodSavegameReader.SchemaLooksRight(opened, out string missing, TrackOpenProbe))
                {
                    Disable($"the savegame's {missing}; the import will not guess at an unexpected schema");
                    return false;
                }

                ThrowIfStopping();
                State = EnumSavegameReadState.Ready;
                return true;
            }
            catch (Exception e) when (stopping || e is SqliteException sqlite && IsTransient(sqlite))
            {
                // The game was mid-save while we looked at the schema. Not a failure: leave
                // the reader closed so the next Open tries again.
                try { connection?.Dispose(); } catch { /* nothing to salvage */ }
                connection = null;
                return false;
            }
            catch (Exception e)
            {
                Disable($"opening it failed: {e.Message}");
                return false;
            }
            finally
            {
                activeCommand = null;
            }
        }
    }

    /// <summary>
    /// Whether a SQLite failure is the game holding the file rather than something wrong with
    /// it: <c>SQLITE_BUSY</c> or <c>SQLITE_LOCKED</c>, including their extended forms.
    /// </summary>
    public static bool IsTransient(SqliteException e) =>
        (e.SqliteErrorCode & 0xFF) is SqliteBusy or SqliteLocked
        || (e.SqliteExtendedErrorCode & 0xFF) is SqliteBusy or SqliteLocked;

    /// <summary>
    /// Pause before retry <paramref name="attempt"/> (0-based) after a transient outcome:
    /// 50, 100, 200, 400 ms, capped at one second. Never slept inside a transaction.
    /// </summary>
    public static int RetryDelayMilliseconds(int attempt) =>
        Math.Min(1000, 50 << Math.Clamp(attempt, 0, 5));

    /// <summary>
    /// <see cref="ReadColumn"/> with bounded retries on a transient outcome, sleeping between
    /// attempts with no transaction open. Returns the last outcome; a column still busy after
    /// <see cref="MaxTransientAttempts"/> comes back <see cref="EnumImportReadOutcome.Transient"/>
    /// for the caller to requeue.
    /// </summary>
    public EnumImportReadOutcome ReadColumnWithRetry(int cx, int cz, int chunksY,
        out LodSavegameColumnRows? rows, Func<bool>? shouldStop = null, Action<int>? sleep = null)
    {
        rows = null;
        EnumImportReadOutcome outcome = EnumImportReadOutcome.Transient;
        for (int attempt = 0; attempt < MaxTransientAttempts; attempt++)
        {
            if (stopping || shouldStop?.Invoke() == true) return EnumImportReadOutcome.Unavailable;
            outcome = ReadColumn(cx, cz, chunksY, out rows);
            if (outcome != EnumImportReadOutcome.Transient) return outcome;
            if (attempt + 1 < MaxTransientAttempts)
            {
                if (stopping || shouldStop?.Invoke() == true) return EnumImportReadOutcome.Unavailable;
                int delay = RetryDelayMilliseconds(attempt);
                if (sleep != null) sleep(delay);
                else Thread.Sleep(delay);
            }
        }
        return outcome;
    }

    /// <summary>
    /// Reads chunk column (<paramref name="cx"/>, <paramref name="cz"/>) of dimension zero:
    /// its <c>mapchunk</c> row and chunk rows 0 to <paramref name="chunksY"/> - 1, inside one
    /// read transaction that is closed before this returns. <paramref name="rows"/> is filled
    /// whenever anything was read, including for <see cref="EnumImportReadOutcome.Missing"/>.
    /// </summary>
    public EnumImportReadOutcome ReadColumn(int cx, int cz, int chunksY, out LodSavegameColumnRows? rows)
    {
        rows = null;
        if (chunksY <= 0 || chunksY > 512)
            throw new ArgumentOutOfRangeException(nameof(chunksY), chunksY, "a world is 1 to 512 chunks tall");

        lock (gate)
        {
            if (!Available || connection is not { } live) return EnumImportReadOutcome.Unavailable;

            var result = new LodSavegameColumnRows
            {
                Cx = cx,
                Cz = cz,
                ChunksY = chunksY,
                Chunks = new byte[]?[chunksY],
            };

            bool open = false;
            var rowStates = new RowReadState[chunksY];
            bool fingerprintValid = true;
            try
            {
                Execute(live, "BEGIN;");
                open = true;
                EnumImportReadOutcome outcome = ReadInsideTransaction(live, result, rowStates, out fingerprintValid);
                Execute(live, "COMMIT;");
                open = false;

                // Hash the copied bytes after COMMIT so the SQLite read lock is never held during CPU work.
                if (outcome != EnumImportReadOutcome.Oversized)
                    ComputeFingerprint(result, rowStates, fingerprintValid);

                rows = result;
                switch (outcome)
                {
                    case EnumImportReadOutcome.Ok: ColumnsRead++; break;
                    case EnumImportReadOutcome.Missing: MissingColumns++; break;
                    case EnumImportReadOutcome.Oversized: OversizedColumns++; break;
                }
                StoredBytesRead += result.StoredBytes;
                return outcome;
            }
            catch (Exception) when (stopping)
            {
                // Interrupted on purpose: the reader is stopping, not broken. Nothing is
                // disabled or logged, and the column stays unread and unclaimed.
                return EnumImportReadOutcome.Unavailable;
            }
            catch (SqliteException e) when (IsTransient(e))
            {
                TransientFailures++;
                return EnumImportReadOutcome.Transient;
            }
            catch (Exception e)
            {
                DisableLocked($"reading a column failed: {e.Message}");
                return EnumImportReadOutcome.Unavailable;
            }
            finally
            {
                activeCommand = null;
                // Never leave the read lock held: whatever went wrong, the game must be able
                // to save the moment this returns.
                if (open && connection is { } still)
                {
                    try { ExecuteRollback(still); }
                    catch
                    {
                        // If SQLite cannot roll back, closing the connection releases the lock.
                        try { still.Dispose(); } catch { /* already closing */ }
                        connection = null;
                        State = EnumSavegameReadState.Closed;
                    }
                }
            }
        }
    }

    enum RowReadState : byte { Absent, Blob, Null, NonBlob }

    EnumImportReadOutcome ReadInsideTransaction(SqliteConnection live, LodSavegameColumnRows result,
        RowReadState[] rowStates, out bool fingerprintValid)
    {
        fingerprintValid = true;
        int cx = result.Cx, cz = result.Cz, chunksY = result.ChunksY;
        long mapPosition = LodSavegameScan.Index(cx, 0, cz);

        // Sizes first, so nothing larger than either the per-row or whole-column ceiling is ever copied (G291).
        long mapLength = -1;
        bool mapIsBlob = false;
        using (var size = live.CreateCommand())
        {
            size.CommandText = "SELECT position, typeof(data), length(data) FROM mapchunk WHERE position = $p;";
            size.CommandTimeout = busyTimeoutSeconds;
            Track(size);
            size.Parameters.AddWithValue("$p", mapPosition);
            using SqliteDataReader reader = size.ExecuteReader();
            if (reader.Read() && reader.GetInt64(0) == mapPosition)
            {
                mapIsBlob = reader.GetString(1) == "blob";
                mapLength = reader.IsDBNull(2) ? -1 : reader.GetInt64(2);
            }
        }

        InsideTransactionForTest?.Invoke();

        var lengths = new long[chunksY];
        var kinds = new string?[chunksY];
        Array.Fill(lengths, -1);
        string inList = InList(chunksY);
        using (var size = live.CreateCommand())
        {
            size.CommandText = "SELECT position, typeof(data), length(data) FROM chunk WHERE position IN ("
                + inList + ") ORDER BY position;";
            size.CommandTimeout = busyTimeoutSeconds;
            Track(size);
            AddPositions(size, cx, cz, chunksY);
            using SqliteDataReader reader = size.ExecuteReader();
            while (reader.Read())
            {
                int y = ChunkYOf(reader.GetInt64(0), cx, cz, chunksY);
                if (y < 0) throw new InvalidDataException("the savegame answered a position that was not asked for");
                kinds[y] = reader.GetString(1);
                lengths[y] = reader.IsDBNull(2) ? -1 : reader.GetInt64(2);
            }
        }


        bool oversized = mapLength > MaxMapChunkRowBytes;
        long totalBytes = mapIsBlob && mapLength > 0 ? mapLength : 0;
        for (int y = 0; y < chunksY; y++)
        {
            if (lengths[y] > MaxChunkRowBytes) oversized = true;
            if (kinds[y] == "blob" && lengths[y] > 0)
            {
                if (totalBytes > MaxColumnBytes - lengths[y]) oversized = true;
                else totalBytes += lengths[y];
            }
        }
        if (oversized || totalBytes > MaxColumnBytes)
        {
            result.Reason = "a row or the whole column is larger than the import will hold";
            return EnumImportReadOutcome.Oversized;
        }

        if (mapIsBlob && mapLength >= 0)
        {
            using var data = live.CreateCommand();
            data.CommandText = "SELECT data FROM mapchunk WHERE position = $p;";
            data.CommandTimeout = busyTimeoutSeconds;
            Track(data);
            data.Parameters.AddWithValue("$p", mapPosition);
            using SqliteDataReader reader = data.ExecuteReader();
            if (reader.Read() && !reader.IsDBNull(0))
            {
                byte[] bytes = reader.GetFieldValue<byte[]>(0);
                if (bytes.LongLength != mapLength)
                    throw new InvalidDataException("a map chunk changed size inside one read transaction");
                result.MapChunk = bytes;
                result.StoredBytes += bytes.LongLength;
            }
        }

        using (var data = live.CreateCommand())
        {
            data.CommandText = "SELECT position, data FROM chunk WHERE position IN (" + inList + ") ORDER BY position;";
            data.CommandTimeout = busyTimeoutSeconds;
            Track(data);
            AddPositions(data, cx, cz, chunksY);
            using SqliteDataReader reader = data.ExecuteReader();
            while (reader.Read())
            {
                long position = reader.GetInt64(0);
                int y = ChunkYOf(position, cx, cz, chunksY);
                if (y < 0) throw new InvalidDataException("the savegame answered a position that was not asked for");

                if (reader.IsDBNull(1))
                {
                    rowStates[y] = RowReadState.Null;
                    continue;
                }
                if (kinds[y] != "blob")
                {
                    // Not a blob: the game reads it as no chunk at all. Its bytes are not ours to
                    // guess at, so the column has no fingerprint either.
                    rowStates[y] = RowReadState.NonBlob;
                    fingerprintValid = false;
                    continue;
                }

                byte[] bytes = reader.GetFieldValue<byte[]>(1);
                if (bytes.LongLength != lengths[y])
                    throw new InvalidDataException("a chunk row changed size inside one read transaction");
                result.Chunks[y] = bytes;
                rowStates[y] = RowReadState.Blob;
                result.RowsPresent++;
                result.StoredBytes += bytes.LongLength;
            }
        }

        if (result.MapChunk == null)
        {
            result.Reason = "the column has no map chunk";
            return EnumImportReadOutcome.Missing;
        }
        if (result.RowsPresent != chunksY)
        {
            result.Reason = $"the column holds {result.RowsPresent} of its {chunksY} chunk rows";
            return EnumImportReadOutcome.Missing;
        }
        return EnumImportReadOutcome.Ok;
    }

    void ComputeFingerprint(LodSavegameColumnRows result, RowReadState[] rowStates, bool fingerprintValid)
    {
        ulong accumulated = 0;
        int fingerprintRows = 0;
        for (int y = 0; y < result.ChunksY; y++)
        {
            RowReadState state = rowStates[y];
            if (state == RowReadState.Absent) continue;
            fingerprintRows++;
            if (state == RowReadState.NonBlob) continue;
            long position = LodSavegameScan.Index(result.Cx, y, result.Cz);
            if (state == RowReadState.Null)
                accumulated ^= LodSavegameScan.RowContribution(position, default, isNull: true, watched);
            else
                accumulated ^= LodSavegameScan.RowContribution(position, result.Chunks[y]!, isNull: false, watched);
        }
        result.Fingerprint = new LodColumnFingerprint(accumulated, fingerprintRows);
        result.FingerprintValid = fingerprintValid;
    }

    /// <summary>Chunk y of a returned position, or -1 when it is not one of this column's rows.</summary>
    static int ChunkYOf(long position, int cx, int cz, int chunksY)
    {
        if (LodSavegameScan.PositionDimension(position) != 0) return -1;
        if (position != LodSavegameScan.Index(cx, LodSavegameScan.PositionY(position), cz)) return -1;
        int y = LodSavegameScan.PositionY(position);
        return y < chunksY ? y : -1;
    }

    static string InList(int chunksY)
    {
        var names = new string[chunksY];
        for (int y = 0; y < chunksY; y++) names[y] = "$p" + y;
        return string.Join(",", names);
    }

    /// <summary>The column's positions, ascending: y is the top bits, so ascending y is ascending position.</summary>
    static void AddPositions(SqliteCommand command, int cx, int cz, int chunksY)
    {
        for (int y = 0; y < chunksY; y++)
            command.Parameters.AddWithValue("$p" + y, LodSavegameScan.Index(cx, y, cz));
    }

    void Execute(SqliteConnection live, string sql)
    {
        using var command = live.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = busyTimeoutSeconds;
        Track(command);
        command.ExecuteNonQuery();
    }

    static void ExecuteRollback(SqliteConnection live)
    {
        using var command = live.CreateCommand();
        command.CommandText = "ROLLBACK;";
        command.CommandTimeout = 1;
        command.ExecuteNonQuery();
    }

    void TrackOpenProbe(SqliteCommand command)
    {
        Track(command);
        OpenProbeForTest?.Invoke();
    }

    /// <summary>Make <paramref name="command"/> the one <see cref="Interrupt"/> cuts short.</summary>
    void Track(SqliteCommand command)
    {
        activeCommand = command;
        if (stopping)
        {
            command.CommandTimeout = -1;
            ThrowIfStopping();
        }
    }

    void Disable(string reason)
    {
        lock (gate) DisableLocked(reason);
    }

    void DisableLocked(string reason)
    {
        State = EnumSavegameReadState.Disabled;
        DisabledReason = reason;
        try { connection?.Dispose(); } catch { /* already gone */ }
        connection = null;
        logger.Notification(
            "[Landscapes] Savegame import reader off for this session: {0}. Columns it would have "
            + "read are loaded by the game as before.", reason);
    }

    public void Dispose()
    {
        // First, without the lock: a read in progress is cut short, so taking the lock below
        // waits at most one busy retry rather than the whole busy timeout.
        Interrupt();
        lock (gate)
        {
            try { connection?.Dispose(); } catch { /* shutting down anyway */ }
            connection = null;
            if (State == EnumSavegameReadState.Ready) State = EnumSavegameReadState.Closed;
        }
    }
}
