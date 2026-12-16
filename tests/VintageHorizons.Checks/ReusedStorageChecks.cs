using System.Diagnostics;

namespace VintageHorizons.Checks;

/// <summary>
/// The storage thread's split read: SQL on the one storage thread, decompression on two decode
/// workers. Parity with the inline load, corrupt rows deleted only by the storage thread and only
/// in the session that read them, every request answered, and a clean shutdown mid-decode.
/// </summary>
public static class ReusedStorageChecks
{
    public static void Run(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-split-decode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            ParallelDecodeMatchesInlineLoad(c, Path.Combine(dir, "parity.db"));
            LegacyV4BulkDecodeParityAndBounds(c, Path.Combine(dir, "v4-bulk.db"));
            CorruptRowsAreDeletedOnlyInTheirSession(c, Path.Combine(dir, "corrupt.db"));
            DisposeWhileDecoding(c, Path.Combine(dir, "dispose.db"));
            ShutdownFlushesWhileDecodeIsHeld(c, Path.Combine(dir, "flush.db"));
            DecodeReservationsPauseReadAhead(c, Path.Combine(dir, "read-ahead.db"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    const int SectionCount = 32;
    static readonly byte[] CorruptBlob = { 0x05, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 };

    static LodStore OpenStore(string path)
    {
        var store = new LodStore(new CaptureLogger());
        if (!store.Open(path)) throw new InvalidOperationException("Could not open split-decode fixture " + path);
        return store;
    }

    static long[] SaveSections(LodStore store, int count)
    {
        var keys = new long[count];
        for (int i = 0; i < count; i++)
        {
            LodSection section = Fixtures.SolidSection(yTop: 2 + i % 12, yBottom: i % 2);
            store.SaveBlob(0, i, 7, LodStore.Serialize(Fixtures.Snapshot(section, sx: i, sz: 7)), false);
            keys[i] = LodWorld.SectionKey(0, i, 7);
        }
        return keys;
    }

    static bool SameSection(LodSection a, LodSection b)
    {
        if (!a.Runs.SequenceEqual(b.Runs) || !a.ColumnStart.SequenceEqual(b.ColumnStart)
            || !a.Captured.SequenceEqual(b.Captured) || a.Palette.Count != b.Palette.Count
            || a.EstimatedContentBytes != b.EstimatedContentBytes
            || !(a.PendingPaletteCodes ?? Array.Empty<string>()).SequenceEqual(b.PendingPaletteCodes ?? Array.Empty<string>()))
            return false;
        for (int i = 0; i < a.Palette.Count; i++)
        {
            if (a.Palette[i].Color != b.Palette[i].Color || a.Palette[i].Flags != b.Palette[i].Flags) return false;
        }
        return true;
    }

    static List<LodLoadResult> TakeResults(LodStorageThread worker, int expected, int timeoutMs = 10000)
    {
        var results = new List<LodLoadResult>();
        var clock = Stopwatch.StartNew();
        while (results.Count < expected && clock.ElapsedMilliseconds < timeoutMs)
        {
            if (worker.TryTakeLoadResult(out LodLoadResult result)) results.Add(result);
            else Thread.Sleep(1);
        }
        return results;
    }

    static void ParallelDecodeMatchesInlineLoad(Check c, string path)
    {
        using LodStore store = OpenStore(path);
        long[] keys = SaveSections(store, SectionCount);
        long missing = LodWorld.SectionKey(0, 900, 900);

        using var worker = new LodStorageThread(store, autoCommitSaves: false);
        worker.UseParallelStoreDecode();
        for (int i = 0; i < keys.Length; i++) worker.RequestLoad(keys[i], 1000 + i);
        worker.RequestLoad(missing, 77);

        List<LodLoadResult> results = TakeResults(worker, keys.Length + 1);
        c.Eq(keys.Length + 1, results.Count, "split decode: every request is answered, the missing row too");
        c.Eq(keys.Length + 1, results.Select(r => r.Key).Distinct().Count(), "split decode: each request answered exactly once");

        bool allMatch = true, idsKept = true, bytesKept = true;
        bool blockIdsResolved = true;
        var world = LoadingCorrectnessChecks.CheckBlockApi.Create((17, "game:testblock-0")).World;
        for (int i = 0; i < keys.Length; i++)
        {
            LodLoadResult result = results.FirstOrDefault(r => r.Key == keys[i]);
            LodSection? inline = store.LoadSection(0, i, 7, world: null!, resolveBlockIds: false);
            if (result.Section == null || inline == null || !SameSection(inline, result.Section)) allMatch = false;
            if (result.RequestId != 1000 + i) idsKept = false;
            if (result.Section != null && result.EstimatedBytes != result.Section.EstimatedContentBytes) bytesKept = false;
            if (result.Section is { PendingPaletteCodes: not null } section)
            {
                store.ResolvePendingPalette(section, world);
                blockIdsResolved &= section.Palette[0].BlockId == 17;
            }
            else blockIdsResolved = false;
        }
        c.True(allMatch, $"split decode: all {keys.Length} sections decoded on the workers match the inline load");
        c.True(idsKept, "split decode: each answer carries its own request id");
        c.True(bytesKept, "split decode: each answer carries its decoded section's byte estimate");
        c.True(blockIdsResolved, "split decode: the owner resolves each on-disk worker result to its live block ID");
        LodLoadResult miss = results.FirstOrDefault(r => r.Key == missing);
        c.True(miss.Key == missing && miss.Section == null && miss.RequestId == 77,
            "split decode: a row that is not stored is answered with nothing");

        (long sqlReads, long sqlTicks, long decodes, long decodeTicks) = worker.ReadDecodeSplit;
        c.Eq((long)keys.Length + 1, sqlReads, "split decode: one SQL read per request");
        c.Eq((long)keys.Length, decodes, "split decode: one decode per stored row");
        c.True(sqlTicks > 0, "split decode: SQL read time is measured");
        c.True(decodeTicks > 0, "split decode: decode time is measured");
        c.Eq((long)keys.Length + 1, worker.ReadDecodeTotals.Reads, "split decode: the join timeline still counts every read");
        c.Eq((long)keys.Length, worker.SectionsRead, "split decode: sections read counts the decoded rows");
        c.True(SpinWait.SpinUntil(() => worker.PendingLoadRequests == 0, 5000), "split decode: nothing is left pending");
        c.Eq(0, worker.DecodesInFlight, "split decode: nothing is left in flight");
        c.Eq(0L, worker.PendingLoadResultBytes, "split decode: taken results give their bytes back");
        c.Eq(0, worker.LoadErrors, "split decode: no load errors");
    }

    static void CorruptRowsAreDeletedOnlyInTheirSession(Check c, string path)
    {
        using LodStore store = OpenStore(path);
        long good = SaveSections(store, 1)[0];
        long bad = LodWorld.SectionKey(0, 40, 7);
        store.SaveBlob(0, 40, 7, CorruptBlob, false);

        // Store level: the decode reports corruption; a stale session cannot delete the row.
        LodSectionBlobRead read = store.ReadSectionBlob(bad);
        c.True(read.Found && read.Blob != null, "corrupt row: the raw row is read without decoding");
        c.True(store.DecodeSectionBlob(bad, read.Blob!, out bool corrupt) == null && corrupt,
            "corrupt row: decoding flags it as corrupt");
        LodSectionBlobRead goodRead = store.ReadSectionBlob(good);
        c.True(store.DecodeSectionBlob(good, goodRead.Blob!, out bool goodCorrupt) != null && !goodCorrupt,
            "corrupt row: a readable row decodes and is not flagged");

        store.Close();
        store.Open(path);
        c.False(store.DeleteCorruptSectionIfCurrent(bad, read.OpenGeneration, read.Rowid, read.Blob!),
            "corrupt row: a delete from the session before a reopen is refused");
        LodSectionBlobRead reread = store.ReadSectionBlob(bad);
        c.True(reread.Found, "corrupt row: the reopened database keeps its row");
        c.True(reread.OpenGeneration != read.OpenGeneration, "corrupt row: the reopen advanced the generation");

        // Thread level: the worker answers with nothing, and the storage thread deletes the row.
        using var worker = new LodStorageThread(store, autoCommitSaves: false);
        worker.UseParallelStoreDecode();
        worker.RequestLoad(bad, 5);
        worker.RequestLoad(good, 6);
        List<LodLoadResult> results = TakeResults(worker, 2);
        LodLoadResult badResult = results.FirstOrDefault(r => r.Key == bad);
        c.True(results.Count == 2 && badResult.Key == bad && badResult.Section == null && badResult.RequestId == 5,
            "corrupt row: the request still gets a terminal empty answer");
        c.True(results.Any(r => r.Key == good && r.Section != null), "corrupt row: its neighbour decodes normally");
        c.True(SpinWait.SpinUntil(() => Interlocked.Read(ref worker.CorruptRowsDeleted) == 1, 5000),
            "corrupt row: the storage thread deletes it");
        c.False(store.ReadSectionBlob(bad).Found, "corrupt row: the row is gone");
        c.True(store.ReadSectionBlob(good).Found, "corrupt row: the readable row stays");
        c.True(SpinWait.SpinUntil(() => worker.PendingLoadRequests == 0, 5000), "corrupt row: nothing is left pending");
        c.Eq(0, worker.DecodesInFlight, "corrupt row: nothing is left in flight");
    }

    static void DisposeWhileDecoding(Check c, string path)
    {
        using LodStore store = OpenStore(path);
        long[] keys = SaveSections(store, SectionCount);

        var worker = new LodStorageThread(store, autoCommitSaves: false);
        worker.UseParallelStoreDecode();
        foreach (long key in keys) worker.RequestLoad(key);
        SpinWait.SpinUntil(() => worker.DecodesInFlight > 0 || worker.PendingLoadResults > 0, 2000);

        var clock = Stopwatch.StartNew();
        c.NoThrow(worker.Dispose, "dispose mid-decode: no exception");
        c.True(clock.ElapsedMilliseconds < 10000, "dispose mid-decode: no hang");
        c.Eq(0, worker.DecodesInFlight, "dispose mid-decode: every dispatched row was answered before it returned");
        int after = worker.PendingLoadResults;
        Thread.Sleep(50);
        c.Eq(after, worker.PendingLoadResults, "dispose mid-decode: nothing is published after it returns");
        c.Eq(0, worker.LoadErrors, "dispose mid-decode: no load errors");
    }

    static void ShutdownFlushesWhileDecodeIsHeld(Check c, string path)
    {
        using LodStore store = OpenStore(path);
        long key = SaveSections(store, 1)[0];
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        store.BeforeLoadDeserialize = () =>
        {
            started.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };

        using var worker = new LodStorageThread(store, autoCommitSaves: false);
        bool flushedBeforeJoin = false;
        worker.BeforeDecodeJoinForChecks = () => flushedBeforeJoin = worker.Backlog == 0;
        worker.UseParallelStoreDecode();
        Task? shutdown = null;
        try
        {
            worker.RequestLoad(key);
            c.True(started.Task.Wait(5000), "shutdown flush: the decoder is held off the SQLite thread");
            LodSaveSnapshot save = Fixtures.Snapshot(Fixtures.SolidSection(), sx: 50, sz: 7);
            c.True(worker.Enqueue(save) && worker.Backlog == 1, "shutdown flush: a save is still pending");

            shutdown = Task.Run(worker.Dispose);
            c.True(shutdown.Wait(5000), "shutdown flush: shutdown returns while the decoder is still held");
            c.True(flushedBeforeJoin, "shutdown flush: the writer finished before waiting on decode workers");
            c.Eq(1, worker.DecodesInFlight, "shutdown flush: the held decode did not finish before shutdown returned");
            c.True(worker.TryTakeSaveCompletion(out LodSaveCompletion completion)
                && completion.Key == save.Key && completion.Succeeded,
                "shutdown flush: the pending save committed before the decoder was released");
            store.Close();
            using LodStore reopened = OpenStore(path);
            c.True(reopened.ReadSectionBlob(save.Key).Found, "shutdown flush: the saved row survives reopening SQLite");
        }
        finally
        {
            release.TrySetResult();
            shutdown?.GetAwaiter().GetResult();
        }
        c.True(SpinWait.SpinUntil(() => worker.DecodesInFlight == 0, 5000), "shutdown flush: the late decoder finishes cleanly");
    }

    static void DecodeReservationsPauseReadAhead(Check c, string path)
    {
        using LodStore store = OpenStore(path);
        const int rows = LodStorageThread.MaxDecodeInFlight;
        const int runsPerColumn = 192;
        // Each decoded row occupies just over 6 MiB. Vary run thickness so a valid V5 frame
        // stays within the decoder's compression-ratio limit.
        var snapshot = new LodSaveSnapshot
        {
            PaletteCodes = new[] { "game:testblock-0" },
            PaletteColors = new[] { 0x00806040 },
            PaletteFlags = new byte[1],
            Runs = new ulong[Fixtures.Total * runsPerColumn],
            ColumnStart = new int[Fixtures.Total + 1],
            Captured = new bool[Fixtures.Total],
        };
        var random = new Random(719);
        for (int col = 0; col < Fixtures.Total; col++)
        {
            int start = col * runsPerColumn;
            snapshot.ColumnStart[col] = start;
            snapshot.Captured[col] = true;
            int top = 1024;
            for (int run = 0; run < runsPerColumn; run++)
            {
                int bottom = top - random.Next(1, 5);
                snapshot.Runs[start + run] = LodSection.PackRun(0, top, bottom);
                top = bottom - 1;
            }
        }
        snapshot.ColumnStart[Fixtures.Total] = snapshot.Runs.Length;
        byte[] blob = LodStore.SerializeV5(snapshot) ?? throw new InvalidOperationException("Could not serialize large V5 fixture");
        for (int sx = 0; sx < rows; sx++) store.SaveBlob(0, sx, 7, blob, false);

        var release = new TaskCompletionSource();
        store.BeforeLoadDeserialize = () => release.Task.GetAwaiter().GetResult();
        using var worker = new LodStorageThread(store, autoCommitSaves: false);
        var idleAfterReads = new TaskCompletionSource();
        worker.BeforeIdleWaitForChecks = () =>
        {
            if (worker.PendingLoadRequests == rows && worker.ReadDecodeSplit.SqlReads >= 2)
                idleAfterReads.TrySetResult();
        };
        worker.UseParallelStoreDecode();
        try
        {
            for (int sx = 0; sx < rows; sx++) worker.RequestLoad(LodWorld.SectionKey(0, sx, 7));
            c.True(idleAfterReads.Task.Wait(5000), "decode reservation: read-ahead quickly idles with decoders held");
            c.Eq(0L, worker.PendingLoadResultBytes, "decode reservation: no actual result bytes have been published yet");
            c.Eq(2, worker.DecodesInFlight, "decode reservation: only two large rows fit before any decoder completes");
            c.True(worker.ReadDecodeSplit.SqlReads <= 3, "decode reservation: at most one extra raw row is read to estimate its size");
        }
        finally
        {
            release.TrySetResult();
        }

        c.True(SpinWait.SpinUntil(() => worker.PendingLoadResults >= 2 && worker.DecodesInFlight == 0, 5000),
            "decode reservation: completions replace reserved bytes with actual bytes while the consumer is stalled");
        c.Eq(2, worker.PendingLoadResults, "decode reservation: the next large row waits for the consumer");
        List<LodLoadResult> results = TakeResults(worker, rows);
        c.Eq(rows, results.Count, "decode reservation: draining results resumes all remaining reads");
        c.True(results.All(r => r.Section?.Runs.Length == snapshot.Runs.Length), "decode reservation: all large rows decode successfully");
        c.True(worker.PeakLoadResultBytes <= LodStorageThread.MaxPendingLoadResultBytes,
            "decode reservation: the stalled consumer never accumulates more than 16 MiB of large results");
    }

    static void LegacyV4BulkDecodeParityAndBounds(Check c, string path)
    {
        using LodStore store = OpenStore(path);

        // Rich multi-run section with snow masks, variants, and block light, plus an empty-run section.
        var rich = new LodSection();
        rich.Palette.Add(new LodPaletteEntry { BlockId = 1, Color = unchecked((int)0xFF336699), Flags = 1 });
        rich.Palette.Add(new LodPaletteEntry { BlockId = 2, Color = unchecked((int)0xFF88AA44), Flags = 2, Variant = "pinkapple:flowering" });
        var richRuns = new List<ulong>(Fixtures.Total * 6);
        var rng = new Random(2323);
        for (int col = 0; col < Fixtures.Total; col++)
        {
            rich.ColumnStart[col] = richRuns.Count;
            rich.Captured[col] = (col % 3) != 0;
            if (rich.Captured[col]) rich.CapturedColumns++;
            int count = (col % 5) + 1;
            int top = 220;
            for (int r = 0; r < count; r++)
            {
                int bottom = top - rng.Next(1, 8);
                richRuns.Add(LodSection.PackRun(r & 1, top, bottom));
                top = bottom - 2;
            }
            if ((col & 7) == 0)
            {
                rich.SetSnowStateObserved(col, true);
                rich.SetSnowCovered(col, (col & 15) == 0);
            }
        }
        rich.ColumnStart[Fixtures.Total] = richRuns.Count;
        rich.Runs = richRuns.ToArray();
        rich.BlockLight = new ushort[Fixtures.Total];
        rich.BlockLight[17] = 0x1234;
        rich.BlockLight[4095] = 0x0ABC;

        var empty = new LodSection();
        empty.Palette.Add(new LodPaletteEntry { BlockId = 1, Color = unchecked((int)0xFF112233), Flags = 0 });
        empty.Runs = Array.Empty<ulong>();
        Array.Fill(empty.ColumnStart, 0);

        byte[] richV4 = LodStore.SerializeV4(Fixtures.Snapshot(rich, sx: 1, sz: 2));
        byte[] richV5 = LodStore.SerializeV5(Fixtures.Snapshot(rich, sx: 1, sz: 2))!;
        byte[] emptyV4 = LodStore.SerializeV4(Fixtures.Snapshot(empty, sx: 2, sz: 2));
        byte[] truncatedV4 = richV4[..(richV4.Length / 2)];
        c.Eq(LodStore.LegacyBlobFormatVersion, richV4[0], "v4 bulk decode: fixture uses legacy v4 header");
        c.Eq(LodStore.CurrentBlobFormatVersion, richV5[0], "v4 bulk decode: comparison fixture uses v5 header");

        long kRichV4 = LodWorld.SectionKey(0, 1, 2);
        long kRichV5 = LodWorld.SectionKey(0, 3, 2);
        long kEmptyV4 = LodWorld.SectionKey(0, 2, 2);
        long kTruncV4 = LodWorld.SectionKey(0, 4, 2);
        store.SaveBlob(0, 1, 2, richV4, false);
        store.SaveBlob(0, 3, 2, richV5, false);
        store.SaveBlob(0, 2, 2, emptyV4, false);
        store.SaveBlob(0, 4, 2, truncatedV4, false);

        using var worker = new LodStorageThread(store, autoCommitSaves: false);
        worker.UseParallelStoreDecode();
        worker.RequestLoad(kRichV4, 1);
        worker.RequestLoad(kRichV5, 2);
        worker.RequestLoad(kEmptyV4, 3);
        worker.RequestLoad(kTruncV4, 4);
        List<LodLoadResult> results = TakeResults(worker, 4);
        c.Eq(4, results.Count, "v4 bulk decode: all four requests answered");

        LodSection? secV4 = results.First(r => r.Key == kRichV4).Section;
        LodSection? secV5 = results.First(r => r.Key == kRichV5).Section;
        LodSection? secEmpty = results.First(r => r.Key == kEmptyV4).Section;
        LodSection? secTrunc = results.First(r => r.Key == kTruncV4).Section;

        c.True(secV4 != null && secV5 != null, "v4 bulk decode: rich v4 and v5 both decode");
        c.True(secV4 != null && secV5 != null && SameSection(secV4, secV5),
            "v4 bulk decode: bulk-read v4 runs/columns/captured/palette match v5 bit-for-bit");
        c.True(secV4 != null && secV5 != null
            && secV4.SnowStateObservedBits.SequenceEqual(secV5.SnowStateObservedBits)
            && secV4.SnowCoveredBits.SequenceEqual(secV5.SnowCoveredBits),
            "v4 bulk decode: snow masks match v5");
        c.True(secV4 != null && secV5 != null && secV4.Palette[1].Variant == secV5.Palette[1].Variant,
            "v4 bulk decode: palette variant tail matches v5");
        c.True(secV4 != null && secV5 != null && secV4.BlockLight != null && secV5.BlockLight != null
            && secV4.BlockLight.SequenceEqual(secV5.BlockLight),
            "v4 bulk decode: block light tail matches v5");
        c.True(secEmpty != null && secEmpty.Runs.Length == 0 && secEmpty.CapturedColumns == 0,
            "v4 bulk decode: zero-run v4 section decodes cleanly");
        c.True(secTrunc == null, "v4 bulk decode: truncated v4 blob is rejected cleanly as null");
        (long v4Count, long v5Count) = worker.DecodeFormatCounts;
        c.Eq(3L, v4Count, "v4 bulk decode: format counter tracks all 3 v4 decode attempts");
        c.Eq(1L, v5Count, "v4 bulk decode: format counter tracks the 1 v5 decode attempt");
    }
}
