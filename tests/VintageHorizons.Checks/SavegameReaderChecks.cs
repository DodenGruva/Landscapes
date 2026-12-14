using Microsoft.Data.Sqlite;
using VintageHorizons;
using VintageHorizons.Net;

namespace VintageHorizons.Checks;

/// <summary>
/// The private savegame read path (terrain-change plan phase A1).
///
/// These build real SQLite files rather than mocking one, because every claim worth making
/// here is a claim about SQLite's behaviour: that the connection cannot write, that the
/// header change counter moves when the file is written and not otherwise, and that an
/// unfamiliar schema is refused instead of guessed at.
/// </summary>
public static class SavegameReaderChecks
{
    public static void Run(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(),
            "vh-savegame-reader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            ReadsASavegameShapedFile(c, Path.Combine(dir, "world.vcdbs"));
            TheGameCanSaveBetweenBatches(c, Path.Combine(dir, "batches.vcdbs"));
            ClosingWaitsForTheRowInHand(c, Path.Combine(dir, "closing.vcdbs"));
            RefusesAnUnfamiliarSchema(c, Path.Combine(dir, "strange.vcdbs"));
            RefusesAMissingFile(c, Path.Combine(dir, "absent.vcdbs"));
            TracksTheChangeCounter(c, Path.Combine(dir, "counter.vcdbs"));
            ShortReadsReleaseTheFile(c, Path.Combine(dir, "short.vcdbs"));
            ImportTransientClassification(c);
            ImportReadsEveryJournalMode(c, dir);
            ImportBusyIsTransient(c, dir);
            ImportLockedIsRetried(c, Path.Combine(dir, "import-locked.vcdbs"));
            ImportSnapshotAgainstAWriter(c, dir);
            ImportRefusesOversizedRows(c, Path.Combine(dir, "import-oversized.vcdbs"));
            ImportIgnoresOtherDimensions(c, Path.Combine(dir, "import-dimension.vcdbs"));
            ImportReportsMissingRows(c, Path.Combine(dir, "import-missing.vcdbs"));
            ImportRefusesStrangeFiles(c, dir);
            RealSavegameIfOffered(c);
        }
        finally
        {
            // Pooling is off in the reader, but the writer connections here are this
            // method's own; clear the pool so Windows will let the directory go.
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { /* a temp directory; not worth failing a check over */ }
        }
    }

    static void ReadsASavegameShapedFile(Check c, string path)
    {
        CreateSavegame(path, chunkRows: 40, mapChunkRows: 12);

        var logger = new CaptureLogger();
        using var reader = new LodSavegameReader(logger, path);

        c.True(reader.Open(), "a savegame-shaped file opens");
        c.Eq(EnumSavegameReadState.Ready, reader.State, "an opened reader reports itself ready");
        c.Eq("delete", reader.JournalMode,
            "the journal mode is detected from the file, and SQLite's default is a rollback journal");
        c.False(reader.IsWal, "a rollback-journal world is not reported as WAL");

        int rows = 0;
        c.True(reader.Read("SELECT position FROM mapchunk;", _ => rows++),
            "a whole-table read succeeds");
        c.Eq(12, rows, "every map-chunk row is handed to the caller exactly once");

        // The batch pacing must not change what a read returns, only how long it takes.
        // 40 rows against a 10ms budget is at least one yield on any machine slow enough
        // to matter and none on a fast one; the row count is the same either way.
        int chunks = 0;
        c.True(reader.Read("SELECT position, data FROM chunk;", _ => chunks++),
            "a paced read of the larger table succeeds");
        c.Eq(40, chunks, "pacing a read into batches does not drop or repeat rows");

        // Stopping early is the caller's, so a world shutting down never waits for a scan.
        int seen = 0;
        c.False(reader.Read("SELECT position FROM chunk;", _ => seen++, () => seen >= 5),
            "a read that was asked to stop reports that it did not complete");
        c.Eq(5, seen, "the stop request is honoured at the row it was raised on");

        // The read-only claim, proven rather than asserted. This is the whole reason the
        // reader exists as a separate connection: it must be incapable of touching the
        // player's world, not merely uninterested in doing so.
        c.False(reader.Read("DELETE FROM mapchunk;", _ => { }),
            "the connection cannot write to the savegame");
        c.Eq(EnumSavegameReadState.Disabled, reader.State,
            "a failed statement disables the reader rather than leaving it half-usable");
        c.True(logger.Contains("Savegame read path off for this session"),
            "disabling says so once, by name");

        using var check = OpenWritable(path);
        using var count = check.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM mapchunk;";
        c.Eq(12L, (long)count.ExecuteScalar()!,
            "the rejected write left every row in place");
    }

    /// <summary>
    /// Pre-release review B3. A query holds SQLite's read lock until it closes, sleeps
    /// included, so a whole-table scan as one query kept the game from saving for as long as
    /// it ran - fatal on a server running without a journal (CorruptionProtection off), where
    /// the game's save gives up after 30 seconds. The fixture uses SQLite's default rollback
    /// journal, which locks the same way.
    /// </summary>
    static void TheGameCanSaveBetweenBatches(Check c, string path)
    {
        CreateSavegame(path, chunkRows: 40, mapChunkRows: 12);
        var logger = new CaptureLogger();
        using var reader = new LodSavegameReader(logger, path);
        c.True(reader.Open(), "the batch fixture opens");

        // The old shape, shown failing: a write attempted while one long query is open.
        bool savedDuringOneQuery = true;
        bool tried = false;
        reader.Read("SELECT position, data FROM chunk;", _ =>
        {
            if (tried) return;
            tried = true;
            savedDuringOneQuery = TryGameSave(path, 5000);
        });
        c.False(savedDuringOneQuery, "while one long query is open the game cannot save at all");

        // The new shape: every batch closes its query, and the game saves in the gap.
        var positions = new List<long>();
        int gaps = 0, saves = 0;
        reader.BetweenBatches = () =>
        {
            gaps++;
            if (gaps == 1 && TryGameSave(path, 6000)) saves++;
        };
        c.True(reader.ReadTable("chunk", ", data", row => positions.Add(row.GetInt64(0)),
                maxRowsPerBatch: 7),
            "a batched whole-table read succeeds");
        reader.BetweenBatches = null;
        c.Eq(1, saves, "between batches the game saves without waiting");
        c.True(gaps >= 5, "forty rows in batches of seven close the query at least five times");
        c.SeqEq(Enumerable.Range(0, 40).Select(i => (long)i).Append(6000).ToList(), positions,
            "every row is read exactly once, in order, including one the game saved mid-read");

        int seen = 0;
        c.False(reader.ReadTable("mapchunk", "", _ => seen++, () => seen >= 5, maxRowsPerBatch: 2),
            "a batched read that was asked to stop reports that it did not complete");
        c.Eq(5, seen, "and stops at the row it was asked to");
        c.Throws<ArgumentException>(() => reader.ReadTable("gamedata", "", _ => { }),
            "only the two terrain tables can be read this way");
    }

    /// <summary>
    /// Shutdown closes the reader from another thread while the index thread can be mid-read, and
    /// one SQLite connection is not safe to close under a running statement. Closing has to wait
    /// for the row in hand, and the file must then open the way the game's world list opens it:
    /// any handle left behind reads as "this world is in use".
    /// </summary>
    static void ClosingWaitsForTheRowInHand(Check c, string path)
    {
        CreateSavegame(path, chunkRows: 40, mapChunkRows: 12);
        var logger = new CaptureLogger();
        var reader = new LodSavegameReader(logger, path);
        c.True(reader.Open(), "the closing fixture opens");

        using var inRow = new ManualResetEventSlim(false);
        int rowsFinished = 0, stopping = 0;
        var read = new Thread(() => reader.ReadTable("chunk", ", data", row =>
        {
            inRow.Set();
            Thread.Sleep(150);
            row.GetFieldValue<byte[]>(1);
            Interlocked.Increment(ref rowsFinished);
        }, () => Volatile.Read(ref stopping) != 0));
        read.Start();

        c.True(inRow.Wait(5000), "the read reaches its first row");
        Volatile.Write(ref stopping, 1);
        reader.Dispose();
        c.Eq(1, Volatile.Read(ref rowsFinished), "closing waited for the row being read");
        c.True(read.Join(5000), "the read then stops");
        c.False(logger.Contains("Savegame read path off"), "and it stopped without a failed statement");

        bool opened = false;
        try
        {
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            opened = true;
        }
        catch (IOException)
        {
        }
        c.True(opened, "nothing is left holding the savegame open");
    }

    /// <summary>One write the way the game makes one, with a one-second patience. True if it committed.</summary>
    static bool TryGameSave(string path, long position)
    {
        try
        {
            using var conn = OpenWritable(path);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 1;
            cmd.CommandText = "INSERT INTO chunk (position, data) VALUES ($p, x'00');";
            cmd.Parameters.AddWithValue("$p", position);
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    static void RefusesAnUnfamiliarSchema(Check c, string path)
    {
        using (var conn = OpenWritable(path))
        using (var cmd = conn.CreateCommand())
        {
            // A game update that reshapes the savegame must turn the feature off, not make
            // this code interpret unfamiliar rows as terrain answers.
            cmd.CommandText = @"
                CREATE TABLE chunk (position INTEGER PRIMARY KEY, data BLOB);
                CREATE TABLE mapchunk (id INTEGER PRIMARY KEY, payload BLOB);";
            cmd.ExecuteNonQuery();
        }

        var logger = new CaptureLogger();
        using var reader = new LodSavegameReader(logger, path);
        c.False(reader.Open(), "a savegame whose tables are keyed differently is refused");
        c.Eq(EnumSavegameReadState.Disabled, reader.State, "refusing the schema disables the reader");
        c.True(reader.DisabledReason.Contains("mapchunk"),
            "the reason names the table that did not match");
        c.False(reader.Available, "a refused reader is not available to callers");
    }

    static void RefusesAMissingFile(Check c, string path)
    {
        var logger = new CaptureLogger();
        using var reader = new LodSavegameReader(logger, path);
        c.False(reader.Open(), "a savegame that is not there is refused");
        c.True(reader.DisabledReason.Contains("not at"), "the reason says the file is absent");
        c.False(reader.Read("SELECT 1;", _ => { }),
            "reads through an unavailable reader fail rather than reopening it");
    }

    static void TracksTheChangeCounter(Check c, string path)
    {
        CreateSavegame(path, chunkRows: 4, mapChunkRows: 4);

        var logger = new CaptureLogger();
        using var reader = new LodSavegameReader(logger, path);
        c.True(reader.Open(), "the counter fixture opens");

        uint? first = reader.ReadChangeCounter();
        c.True(first.HasValue, "a settled savegame has a readable change counter");
        c.Eq(first, reader.ReadChangeCounter(),
            "reading the counter twice without a write in between gives the same answer");

        using (var conn = OpenWritable(path))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO mapchunk (position, data) VALUES (9999, x'00');";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        uint? second = reader.ReadChangeCounter();
        c.True(second.HasValue, "the counter is still readable after a commit");
        c.True(second > first,
            "a commit advances the change counter, which is what makes it a proof of change");
    }

    /// <summary>
    /// G286: a short read never pauses inside its query, so the moment it returns the game can
    /// save. It used to sleep between batches with the statement still open.
    /// </summary>
    static void ShortReadsReleaseTheFile(Check c, string path)
    {
        CreateSavegame(path, chunkRows: 400, mapChunkRows: 4);
        var logger = new CaptureLogger();
        using var reader = new LodSavegameReader(logger, path);
        c.True(reader.Open(), "the short-read fixture opens");
        int rows = 0;
        c.True(reader.Read("SELECT position, data FROM chunk;", _ => { rows++; Thread.SpinWait(2000); }),
            "a read spanning several batch budgets completes");
        c.Eq(400, rows, "every row once");
        c.True(TryGameSave(path, 9000), "and the game saves the moment it returns");
    }

    // ---- The direct import's own reader (plan phase 2) ----

    static void ImportTransientClassification(Check c)
    {
        c.True(LodSavegameImportReader.IsTransient(new SqliteException("busy", 5)), "SQLITE_BUSY is transient");
        c.True(LodSavegameImportReader.IsTransient(new SqliteException("locked", 6)), "SQLITE_LOCKED is transient");
        c.True(LodSavegameImportReader.IsTransient(new SqliteException("busy snapshot", 5, 5 | 2 << 8)),
            "and so are their extended forms");
        c.False(LodSavegameImportReader.IsTransient(new SqliteException("corrupt", 11)), "a corrupt file is not");
        c.False(LodSavegameImportReader.IsTransient(new SqliteException("io", 10)), "an I/O error is not");
        c.False(LodSavegameImportReader.IsTransient(new SqliteException("no such table", 1)), "a schema error is not");
        c.SeqEq(new[] { 50, 100, 200, 400, 800, 1000, 1000 },
            Enumerable.Range(0, 7).Select(LodSavegameImportReader.RetryDelayMilliseconds).ToArray(),
            "retries back off, capped at a second");
    }

    /// <summary>A savegame holding the small decoder world's column 0,0, written by the engine.</summary>
    static void CreateImportSavegame(string path, string? journal, SqliteConnection? keepOpen = null)
    {
        var world = SavegameDecoderChecks.SmallWorld();
        if (keepOpen == null)
        {
            SavegameDecoderChecks.WriteWorld(path, world, new[] { (0, 0) }, journal);
            return;
        }
        if (journal != null) SavegameDecoderChecks.Execute(keepOpen, $"PRAGMA journal_mode={journal};");
        SavegameDecoderChecks.CreateSchema(keepOpen);
        (byte[] map, byte[][] rows) = SavegameDecoderChecks.BuildColumn(world, 0, 0);
        SavegameDecoderChecks.Insert(keepOpen, "mapchunk", LodSavegameScan.Index(0, 0, 0), map);
        for (int y = 0; y < rows.Length; y++)
            SavegameDecoderChecks.Insert(keepOpen, "chunk", LodSavegameScan.Index(0, y, 0), rows[y]);
    }

    static LodSavegameImportReader OpenImport(Check c, string path, CaptureLogger logger, string label)
    {
        var reader = new LodSavegameImportReader(logger, path, SavegameDecoderChecks.WatchedClasses, busyTimeoutSeconds: 1);
        c.True(reader.Open(), label + ": the import reader opens");
        return reader;
    }

    /// <summary>
    /// The import reads a write-ahead-log world while the game holds it open, a rollback-journal
    /// world, and a world whose game connection runs with no journal at all, and changes none of
    /// them. Each read's fingerprint is the audit's.
    /// </summary>
    static void ImportReadsEveryJournalMode(Check c, string dir)
    {
        foreach (string? mode in new[] { "wal", null, "off" })
        {
            string label = "journal " + (mode ?? "default");
            string path = Path.Combine(dir, "import-" + (mode ?? "delete") + ".vcdbs");
            using var game = SavegameDecoderChecks.OpenWritable(path);
            CreateImportSavegame(path, mode, keepOpen: game);

            var logger = new CaptureLogger();
            using LodSavegameImportReader reader = OpenImport(c, path, logger, label);
            c.Eq(mode == "wal" ? "wal" : "delete", reader.JournalMode, label + ": the journal mode is detected, never set");
            c.Eq(EnumImportReadOutcome.Ok, reader.ReadColumn(0, 0, 2, out LodSavegameColumnRows? rows), label + ": a column reads");

            using var index = new LodSavegameReader(logger, path);
            index.Open();
            new LodSavegameScan(index, SavegameDecoderChecks.WatchedClasses).FingerprintColumn(0, 0, 2, out LodColumnFingerprint audit);
            c.True(rows != null && rows.FingerprintValid && rows.SealedFingerprint == LodSavegameScan.Seal(audit),
                label + ": its fingerprint is the audit's");

            using var check = game.CreateCommand();
            check.CommandText = "PRAGMA journal_mode;";
            c.Eq(mode == "wal" ? "wal" : mode == "off" ? "off" : "delete", (string)check.ExecuteScalar()!,
                label + ": the game's journal mode is untouched");
            c.True(TryGameSave(path, 777_000), label + ": and the game can save right after");
        }
    }

    /// <summary>The game mid-save is ordinary: the import says so, and stays usable.</summary>
    static void ImportBusyIsTransient(Check c, string dir)
    {
        foreach (string? mode in new[] { null, "off" })
        {
            string label = "busy, journal " + (mode ?? "default");
            string path = Path.Combine(dir, "import-busy-" + (mode ?? "delete") + ".vcdbs");
            using var game = SavegameDecoderChecks.OpenWritable(path);
            CreateImportSavegame(path, mode, keepOpen: game);
            var logger = new CaptureLogger();
            using LodSavegameImportReader reader = OpenImport(c, path, logger, label);

            SavegameDecoderChecks.Execute(game, "BEGIN EXCLUSIVE;");
            c.Eq(EnumImportReadOutcome.Transient, reader.ReadColumn(0, 0, 2, out _),
                label + ": a read while the game holds the file is transient");
            c.Eq(EnumSavegameReadState.Ready, reader.State, label + ": and the reader stays ready");
            c.Eq(1L, reader.TransientFailures, label + ": counted once");
            SavegameDecoderChecks.Execute(game, "COMMIT;");

            c.Eq(EnumImportReadOutcome.Ok, reader.ReadColumn(0, 0, 2, out _), label + ": once the game lets go the read succeeds");
            c.False(logger.Contains("import reader off"), label + ": nothing was disabled");
        }
    }

    /// <summary>
    /// <c>SQLITE_LOCKED</c> raised inside the read transaction: transient, the transaction rolled
    /// back (the game saves at once), and a bounded retry gets the column.
    /// </summary>
    static void ImportLockedIsRetried(Check c, string path)
    {
        CreateImportSavegame(path, null);
        var logger = new CaptureLogger();
        using LodSavegameImportReader reader = OpenImport(c, path, logger, "locked");

        int failures = 2;
        reader.InsideTransactionForTest = () =>
        {
            if (failures-- > 0) throw new SqliteException("database table is locked", 6);
        };
        c.Eq(EnumImportReadOutcome.Transient, reader.ReadColumn(0, 0, 2, out _), "a locked table is transient");
        c.True(TryGameSave(path, 888_001), "and the failed read left no transaction open");

        var sleeps = new List<int>();
        c.Eq(EnumImportReadOutcome.Ok, reader.ReadColumnWithRetry(0, 0, 2, out LodSavegameColumnRows? rows, sleep: sleeps.Add),
            "a retried read gets the column once the lock clears");
        c.SeqEq(new[] { 50 }, sleeps, "after backing off between attempts, outside any transaction");
        c.True(rows is { RowsPresent: 2 }, "with every row");

        reader.InsideTransactionForTest = () => throw new SqliteException("database table is locked", 6);
        sleeps.Clear();
        c.Eq(EnumImportReadOutcome.Transient, reader.ReadColumnWithRetry(0, 0, 2, out _, sleep: sleeps.Add),
            "a lock that never clears is still transient after the bounded retries");
        c.Eq(LodSavegameImportReader.MaxTransientAttempts - 1, sleeps.Count, "having tried a bounded number of times");
        c.Eq(EnumSavegameReadState.Ready, reader.State, "and the reader is still ready");

        reader.InsideTransactionForTest = () => throw new SqliteException("disk I/O error", 10);
        c.Eq(EnumImportReadOutcome.Unavailable, reader.ReadColumn(0, 0, 2, out _), "a real I/O failure is not transient");
        c.Eq(EnumSavegameReadState.Disabled, reader.State, "and turns the reader off");
        c.True(TryGameSave(path, 888_002), "without leaving the file held");
    }

    /// <summary>
    /// One column is one snapshot. Under WAL a save between the import's statements is not seen
    /// until the next read; under a rollback journal the game cannot commit until the read ends,
    /// and can the moment it does.
    /// </summary>
    static void ImportSnapshotAgainstAWriter(Check c, string dir)
    {
        string walPath = Path.Combine(dir, "import-snapshot-wal.vcdbs");
        using (var game = SavegameDecoderChecks.OpenWritable(walPath))
        {
            CreateImportSavegame(walPath, "wal", keepOpen: game);
            var logger = new CaptureLogger();
            using LodSavegameImportReader reader = OpenImport(c, walPath, logger, "snapshot wal");
            c.Eq(EnumImportReadOutcome.Ok, reader.ReadColumn(0, 0, 2, out LodSavegameColumnRows? before), "snapshot wal: first read");

            byte[] replacement = SavegameDecoderChecks.WithBlockEntities(before!.Chunks[1]!,
                new[] { SavegameDecoderChecks.Entry(SavegameDecoderChecks.FoliageClass, new Vintagestory.API.Datastructures.TreeAttribute()) });
            bool wrote = false;
            reader.InsideTransactionForTest = () =>
            {
                SavegameDecoderChecks.Insert(game, "chunk", LodSavegameScan.Index(0, 1, 0), replacement);
                wrote = true;
            };
            c.Eq(EnumImportReadOutcome.Ok, reader.ReadColumn(0, 0, 2, out LodSavegameColumnRows? during), "snapshot wal: read during a save");
            reader.InsideTransactionForTest = null;
            c.True(wrote, "snapshot wal: the game saved between the import's statements");
            c.True(during!.Chunks[1]!.SequenceEqual(before.Chunks[1]!) && during.SealedFingerprint == before.SealedFingerprint,
                "snapshot wal: that read still saw one consistent snapshot from before the save");
            c.Eq(EnumImportReadOutcome.Ok, reader.ReadColumn(0, 0, 2, out LodSavegameColumnRows? after), "snapshot wal: next read");
            c.True(after!.Chunks[1]!.SequenceEqual(replacement) && after.SealedFingerprint != before.SealedFingerprint,
                "snapshot wal: the next read sees the save, and its fingerprint changes");
        }

        string rollbackPath = Path.Combine(dir, "import-snapshot-rollback.vcdbs");
        CreateImportSavegame(rollbackPath, null);
        var rollbackLogger = new CaptureLogger();
        using LodSavegameImportReader rollback = OpenImport(c, rollbackPath, rollbackLogger, "snapshot rollback");
        bool savedInside = true;
        rollback.InsideTransactionForTest = () => savedInside = TryGameSave(rollbackPath, 999_001);
        c.Eq(EnumImportReadOutcome.Ok, rollback.ReadColumn(0, 0, 2, out _), "snapshot rollback: the read completes");
        rollback.InsideTransactionForTest = null;
        c.False(savedInside, "snapshot rollback: the game cannot commit inside the import's short transaction");
        c.True(TryGameSave(rollbackPath, 999_002), "snapshot rollback: and commits the moment it closes");
    }

    /// <summary>G291: a row larger than the ceiling is never copied, and the column goes to the game.</summary>
    static void ImportRefusesOversizedRows(Check c, string path)
    {
        CreateImportSavegame(path, null);
        var logger = new CaptureLogger();
        using var reader = new LodSavegameImportReader(logger, path, SavegameDecoderChecks.WatchedClasses, 1)
        {
            MaxChunkRowBytes = 64,
        };
        c.True(reader.Open(), "oversized: opens");
        c.Eq(EnumImportReadOutcome.Oversized, reader.ReadColumn(0, 0, 2, out LodSavegameColumnRows? rows),
            "a row over the ceiling makes the column oversized");
        c.True(rows != null && rows.StoredBytes == 0 && rows.Chunks.All(r => r == null) && rows.MapChunk == null,
            "and nothing was copied out of the savegame");
        c.Eq(EnumSavegameReadState.Ready, reader.State, "the reader stays ready");

        // Total column byte budget: every individual row passes its own ceiling, yet the sum exceeds
        // MaxColumnBytes, so the reader still refuses before copying anything.
        using var fullReader = new LodSavegameImportReader(logger, path, SavegameDecoderChecks.WatchedClasses, 1);
        c.True(fullReader.Open(), "oversized-total: baseline opens");
        c.Eq(EnumImportReadOutcome.Ok, fullReader.ReadColumn(0, 0, 2, out LodSavegameColumnRows? measured),
            "oversized-total: baseline reads");
        long maxRow = Math.Max(measured!.MapChunk!.Length, measured.Chunks.Max(r => r!.Length));
        c.True(measured.StoredBytes > maxRow, "oversized-total: total spans multiple rows");

        using var budgetReader = new LodSavegameImportReader(logger, path, SavegameDecoderChecks.WatchedClasses, 1)
        {
            MaxMapChunkRowBytes = (int)maxRow + 1024,
            MaxChunkRowBytes = (int)maxRow + 1024,
            MaxColumnBytes = measured.StoredBytes - 1,
        };
        c.True(budgetReader.Open(), "oversized-total: budgeted reader opens");
        c.Eq(EnumImportReadOutcome.Oversized, budgetReader.ReadColumn(0, 0, 2, out LodSavegameColumnRows? overTotal),
            "a column whose combined rows exceed MaxColumnBytes is rejected even when every row fits its own limit");
        c.True(overTotal != null && overTotal.StoredBytes == 0 && overTotal.Chunks.All(r => r == null) && overTotal.MapChunk == null,
            "oversized-total: nothing copied before budget rejection");
        c.Eq(EnumSavegameReadState.Ready, budgetReader.State, "oversized-total: reader stays ready");
    }

    /// <summary>Rows of another dimension at the same x and z are never read and never hashed.</summary>
    static void ImportIgnoresOtherDimensions(Check c, string path)
    {
        CreateImportSavegame(path, null);
        using (var game = SavegameDecoderChecks.OpenWritable(path))
        {
            const long dimensionOne = 1L << 22;
            SavegameDecoderChecks.Insert(game, "chunk", LodSavegameScan.Index(0, 0, 0) | dimensionOne, new byte[] { 1, 2, 3 });
            SavegameDecoderChecks.Insert(game, "mapchunk", LodSavegameScan.Index(0, 0, 0) | dimensionOne, new byte[] { 4, 5, 6 });
        }
        var logger = new CaptureLogger();
        using LodSavegameImportReader reader = OpenImport(c, path, logger, "dimension");
        c.Eq(EnumImportReadOutcome.Ok, reader.ReadColumn(0, 0, 2, out LodSavegameColumnRows? rows), "dimension: reads");
        using var index = new LodSavegameReader(logger, path);
        index.Open();
        new LodSavegameScan(index, SavegameDecoderChecks.WatchedClasses).FingerprintColumn(0, 0, 2, out LodColumnFingerprint audit);
        c.True(rows!.Fingerprint == audit && audit.Rows == 2, "another dimension's rows are neither read nor hashed");
        var decoder = new LodSavegameColumnDecoder(SavegameDecoderChecks.Context(2));
        c.Eq(EnumColumnDecodeOutcome.Ok, decoder.Decode(rows, out _, out _), "and the overworld column decodes");
    }

    static void ImportReportsMissingRows(Check c, string path)
    {
        CreateImportSavegame(path, null);
        var logger = new CaptureLogger();
        using LodSavegameImportReader reader = OpenImport(c, path, logger, "missing");

        using (var game = SavegameDecoderChecks.OpenWritable(path))
            SavegameDecoderChecks.Insert(game, "chunk", LodSavegameScan.Index(0, 1, 0), null);
        c.Eq(EnumImportReadOutcome.Missing, reader.ReadColumn(0, 0, 2, out LodSavegameColumnRows? rows),
            "a chunk row stored as NULL is missing: the game reads no chunk there");
        using (var index = new LodSavegameReader(logger, path))
        {
            index.Open();
            new LodSavegameScan(index, SavegameDecoderChecks.WatchedClasses).FingerprintColumn(0, 0, 2, out LodColumnFingerprint audit);
            c.True(rows!.FingerprintValid && rows.Fingerprint == audit, "its fingerprint still matches the audit's, NULL row included");
        }

        using (var game = SavegameDecoderChecks.OpenWritable(path))
        {
            SavegameDecoderChecks.Execute(game, $"DELETE FROM chunk WHERE position = {LodSavegameScan.Index(0, 1, 0)};");
        }
        c.Eq(EnumImportReadOutcome.Missing, reader.ReadColumn(0, 0, 2, out rows), "a deleted chunk row is missing");
        c.True(rows!.Reason.Contains("1 of its 2"), "and says how many rows it found");

        using (var game = SavegameDecoderChecks.OpenWritable(path))
            SavegameDecoderChecks.Execute(game, "DELETE FROM mapchunk;");
        c.Eq(EnumImportReadOutcome.Missing, reader.ReadColumn(0, 0, 2, out rows), "a column with no map chunk is missing");
        c.Eq(EnumImportReadOutcome.Missing, reader.ReadColumn(40, 40, 2, out _), "and so is one that was never saved");
        c.Eq(EnumSavegameReadState.Ready, reader.State, "none of which disables the reader");
    }

    static void ImportRefusesStrangeFiles(Check c, string dir)
    {
        var logger = new CaptureLogger();
        using (var absent = new LodSavegameImportReader(logger, Path.Combine(dir, "import-absent.vcdbs")))
        {
            c.False(absent.Open(), "the import refuses a savegame that is not there");
            c.Eq(EnumImportReadOutcome.Unavailable, absent.ReadColumn(0, 0, 2, out _), "and reads nothing");
        }

        string strange = Path.Combine(dir, "import-strange.vcdbs");
        using (var conn = SavegameDecoderChecks.OpenWritable(strange))
            SavegameDecoderChecks.Execute(conn, "CREATE TABLE chunk (position INTEGER PRIMARY KEY, data BLOB);");
        using var reader = new LodSavegameImportReader(logger, strange);
        c.False(reader.Open(), "the import refuses an unfamiliar schema");
        c.Eq(EnumSavegameReadState.Disabled, reader.State, "which disables it");
        c.True(logger.Contains("import reader off"), "by name");
    }

    /// <summary>
    /// Opt-in: point `VH_REAL_SAVEGAME` at a real world to run the reader against it.
    ///
    /// A fixture proves the logic; only a real savegame proves the assumptions about the
    /// engine's schema and journal mode. Skipped silently when the variable is unset, so the
    /// suite never depends on a multi-gigabyte file being present. Read-only throughout,
    /// and the game should be closed.
    /// </summary>
    static void RealSavegameIfOffered(Check c)
    {
        string? path = Environment.GetEnvironmentVariable("VH_REAL_SAVEGAME");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        var logger = new CaptureLogger();
        using var reader = new LodSavegameReader(logger, path);
        c.True(reader.Open(), "the real savegame opens and matches the expected schema");
        c.True(reader.JournalMode.Length > 0, "the real savegame reports a journal mode");
        c.True(reader.ReadChangeCounter().HasValue,
            "the real savegame has a readable, settled change counter");

        var scan = new LodSavegameScan(reader);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var exists = new LodColumnMap();
        c.True(scan.ReadExistence(exists), "the real savegame's existence map reads");
        double existenceSeconds = clock.Elapsed.TotalSeconds;
        c.True(exists.Count > 0, "the real savegame holds map columns");

        // The number that decides whether a scan-skipping fast path is worth its risk. The
        // plan's fast path was designed when a world start cost 5m35s of paced engine
        // probes; this is what a start costs once that pass is gone.
        clock.Restart();
        var prints = new Dictionary<long, LodColumnFingerprint>(exists.Count);
        c.True(scan.ReadFingerprints(prints), "the real savegame fingerprints every column");
        double fingerprintSeconds = clock.Elapsed.TotalSeconds;
        c.True(prints.Count > 0, "the real savegame produced fingerprints");

        Console.WriteLine($"    real savegame: {reader.JournalMode} journal, change counter "
            + $"{reader.ReadChangeCounter()}, {exists.Count} map columns in "
            + $"{existenceSeconds:0.0}s, {prints.Count} fingerprints in {fingerprintSeconds:0.0}s "
            + $"(whole index {existenceSeconds + fingerprintSeconds:0.0}s)");
    }

    static void CreateSavegame(string path, int chunkRows, int mapChunkRows)
    {
        using var conn = OpenWritable(path);
        using var cmd = conn.CreateCommand();
        // The engine's real shape: position is an INTEGER PRIMARY KEY, which in SQLite *is*
        // the row id, which is why a re-saved chunk reuses its number and why this plan
        // needs a content fingerprint rather than a version.
        cmd.CommandText = @"
            CREATE TABLE gamedata (savegameid INTEGER PRIMARY KEY, data BLOB);
            CREATE TABLE chunk (position INTEGER PRIMARY KEY, data BLOB);
            CREATE TABLE mapchunk (position INTEGER PRIMARY KEY, data BLOB);
            CREATE TABLE mapregion (position INTEGER PRIMARY KEY, data BLOB);";
        cmd.ExecuteNonQuery();

        using var tx = conn.BeginTransaction();
        using var insert = conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText =
            "INSERT INTO chunk (position, data) VALUES ($p, $d);";
        var p = insert.CreateParameter();
        p.ParameterName = "$p";
        insert.Parameters.Add(p);
        var d = insert.CreateParameter();
        d.ParameterName = "$d";
        insert.Parameters.Add(d);

        for (int i = 0; i < chunkRows; i++)
        {
            p.Value = i;
            d.Value = new byte[] { (byte)i, 1, 2, 3 };
            insert.ExecuteNonQuery();
        }

        insert.CommandText = "INSERT INTO mapchunk (position, data) VALUES ($p, $d);";
        for (int i = 0; i < mapChunkRows; i++)
        {
            p.Value = i;
            d.Value = new byte[] { (byte)i };
            insert.ExecuteNonQuery();
        }
        tx.Commit();
    }

    static SqliteConnection OpenWritable(string path)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        var conn = new SqliteConnection(builder.ConnectionString);
        conn.Open();
        return conn;
    }
}
