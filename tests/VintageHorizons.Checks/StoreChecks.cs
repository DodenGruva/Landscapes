using VintageHorizons.Net;
using System.IO.Compression;

namespace VintageHorizons.Checks;

/// <summary>
/// The on-disk blob format, round-tripped with no database.
///
/// LodStore extends the game's SQLite base class, but Serialize is static and the base
/// constructor only stores its logger - so the format can be exercised without opening a
/// file, and DeserializeForeign explicitly accepts a null world to defer block-id lookup
/// to the main thread. That same door is what the network path uses for foreign sections.
/// </summary>
public static class StoreChecks
{
    public static void Run(Check c)
    {
        RoundTrip(c);
        LegacySnowProvenanceTail(c);
        DeferredPalette(c);
        AFailedLookupIsNotRemembered(c);
        AColourlessCacheIsRepaired(c);
        AStoredColourIsRefreshedFromTheLiveBlock(c);
        AServedTrunkKeepsABarkColourOnAnOlderClient(c);
        ImportedFruitTreesKeepTheirSpecies(c);
        DisposingTheOfferReaderReleasesItsFileHandle(c);
        AStoreRewriteGetsANewRowid(c);
        SiblingMergeRecordsFollowTheirSections(c);
        LocalOfferMissHookRetriesTheSameBlob(c);
        AssistBlobReaderIsBoundedOrderedAndReadOnly(c);
        BackgroundForeignDecodeIsBoundedAndIsolated(c);
        InterruptionMarkerFollowsDurableMipWrite(c);
        Rejection(c);
        LoadSectionUnlocksDuringDeserializeAndGuardsCorruptDelete(c);
        PurgeKeepsMatchingData(c);
        ColumnFingerprintsSurviveAReopen(c);
        SeenDaysSurviveAReopenAndGoWithAnOldFormat(c);
        FormatV5RoundTripAndEdgeCases(c);
        FormatV5HostileBlobsAreRejected(c);
        AssistBlobReaderTranscodesV5ForLegacyClients(c);
        CodecUnavailablePreservesRowsAndFallsBackToV4(c);
        ZstdScratchReuseIsBoundedOnOutliers(c);
    }

    /// <summary>
    /// The fingerprint table is a new table rather than a schema bump, so an existing cache
    /// gains it empty and keeps everything it already held. A missing entry means "assume
    /// changed", which is today's behaviour, so there is no migration and nothing to undo.
    /// </summary>
    static void ColumnFingerprintsSurviveAReopen(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-fingerprint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "cache.db");
            var logger = new CaptureLogger();
            var store = new LodStore(logger);
            c.True(store.Open(path), "a cache with the fingerprint table opens");
            c.Eq(0, store.LoadColumnFingerprints().Count,
                "a new cache has no fingerprints, so every column reads as changed");

            store.SaveColumnFingerprint(100, 200, 0xDEADBEEFCAFEF00DUL, 12);
            store.SaveColumnFingerprint(-3, -4, 1, 1);
            store.Dispose();

            var reopenLogger = new CaptureLogger();
            var reopened = new LodStore(reopenLogger);
            c.True(reopened.Open(path), "the cache reopens");
            Dictionary<long, ulong> found = reopened.LoadColumnFingerprints();
            c.Eq(2, found.Count, "both fingerprints survived the reopen");
            // A fingerprint uses the whole 64-bit range, and SQLite integers are signed, so
            // the value has to survive the round trip through a negative stored number.
            c.Eq(0xDEADBEEFCAFEF00DUL, found[LodColumnMap.Key(100, 200)],
                "a fingerprint above long.MaxValue round-trips unchanged");
            c.Eq(1UL, found[LodColumnMap.Key(-3, -4)],
                "negative column coordinates key correctly");

            reopened.ForgetColumnFingerprint(100, 200);
            c.Eq(1, reopened.LoadColumnFingerprints().Count,
                "forgetting a column removes exactly its own fingerprint");
            c.False(reopened.LoadColumnFingerprints().ContainsKey(LodColumnMap.Key(100, 200)),
                "the forgotten column is the one that went");
            reopened.Dispose();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* a temp directory */ }
        }
    }

    /// <summary>
    /// The days cached looks were seen (LodSeenDays, 0.5.4-dev.42) are a new table, like the
    /// fingerprints: an existing cache gains it empty, the rows survive a reopen with their exact
    /// day, a NaN day deletes one look, a whole-section row sits beside its looks, and a purge of
    /// an older format takes them with the sections they describe.
    /// </summary>
    static void SeenDaysSurviveAReopenAndGoWithAnOldFormat(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-seenday-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "cache.db");
            long a = LodWorld.SectionKey(0, 8000, 7990), b = LodWorld.SectionKey(0, 3, 4);
            var store = new LodStore(new CaptureLogger());
            c.True(store.Open(path), "seen days: a cache opens with the table");
            c.Eq(0, store.LoadSeenDays().Count, "a new cache remembers no sighting");
            ulong[] runs = { 7, 0x0000FFF0000ABCDEUL, 0xFEEDFACECAFEBEEFUL };
            store.SaveSeenDays(new List<(long, int, string, double, ulong[])>
            {
                (a, 0, "cherry:flowering", 1234.567, runs),
                (a, 3, "cherry:flowering", 1200.25, new ulong[] { 7 }),
                (a, 0, LodSeenDays.WholeColumn, 1234.6, Array.Empty<ulong>()),
                (b, 1, "pear:ripe", 3.0, new ulong[] { 9 }),
            });
            store.SaveSeenDays(new List<(long, int, string, double, ulong[])> { (a, 0, "cherry:flowering", 1300.125, runs) });
            store.Dispose();

            var reopened = new LodStore(new CaptureLogger());
            c.True(reopened.Open(path), "the cache reopens");
            var seen = new LodSeenDays();
            seen.Load(reopened.LoadSeenDays());
            c.True(seen.TryGet(a, 0, "cherry:flowering", out var flowering) && flowering.Day == 1300.125
                    && flowering.Runs.AsSpan().SequenceEqual(runs),
                $"a sighting survives a reopen with its latest day and every run it names, in order ({flowering.Day})");
            c.True(seen.TryGet(a, 3, "cherry:flowering", out var other) && other.Day == 1200.25
                    && seen.TryGet(b, 1, "pear:ripe", out var ripe) && ripe.Day == 3.0,
                "each look in each chunk column keeps its own day");
            c.True(seen.TryGet(a, 0, LodSeenDays.WholeColumn, out var whole) && whole.Day == 1234.6 && whole.Runs.Length == 0,
                "a whole-column day sits beside its looks, bound to no runs, ready for stamping all terrain");
            reopened.SaveSeenDays(new List<(long, int, string, double, ulong[])> { (b, 1, "pear:ripe", double.NaN, Array.Empty<ulong>()) });
            c.Eq(3, reopened.LoadSeenDays().Count, "a NaN day deletes exactly its look");
            reopened.Dispose();

            var editOptions = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(editOptions.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE Meta SET Value='1' WHERE Key='FormatVersion'";
                cmd.ExecuteNonQuery();
            }
            var stale = new LodStore(new CaptureLogger());
            c.True(stale.Open(path), "an older format opens");
            c.Eq(0, stale.LoadSeenDays().Count, "and its sightings go with its sections");
            stale.Dispose();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* a temp directory */ }
        }
    }

    /// <summary>
    /// Reopening a cache at the same format version must keep every row.
    ///
    /// This is the one place the mod deletes data a player accumulated over weeks, so it
    /// gets a check that opens a real file rather than reasoning about the SQL. The
    /// nearby bug was the reverse of this: a brand-new cache announced that it was
    /// discarding data it never had, because a missing FormatVersion row compares
    /// unequal to the current version.
    /// </summary>
    static void PurgeKeepsMatchingData(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-purge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "cache.db");
        try
        {
            var logger = new CaptureLogger();
            var store = new LodStore(logger);
            c.True(store.Open(path), "a new cache file opens");

            // A first-ever cache holds nothing, so it must not claim to discard anything.
            c.False(logger.Contains("discarding"),
                "a brand new cache does not announce that it is discarding data");

            store.SaveBlob(0, 1, 1, new byte[] { 1, 2, 3, 4 }, applyToParent: false);
            store.SaveBlob(0, 2, 2, new byte[] { 5, 6, 7, 8 }, applyToParent: true);
            store.Dispose();

            // Reopen at the SAME version. Every row survives.
            var reopenLogger = new CaptureLogger();
            var reopened = new LodStore(reopenLogger);
            c.True(reopened.Open(path), "an existing cache reopens");
            int kept = reopened.LoadAllKeys((_, _, _, _) => { });
            c.Eq(2, kept, "reopening at the same format version keeps every section");
            c.False(reopenLogger.Contains("discarding"),
                "reopening at the same version does not discard anything");
            reopened.Dispose();

            // Now make the stored version disagree. The purge must fire, and say how
            // much it took - silent destruction of a player's cache is the thing to
            // avoid, not the destruction itself.
            // Pooling is deliberately off. Dispose on a pooled connection only returns
            // its native handle to the process-wide pool; on Windows that keeps this
            // temporary file open and makes LodStore's writable reopen fail. The fixture
            // is testing schema invalidation, not connection-pool lifetime.
            var editOptions = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false,
            };
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(editOptions.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE Meta SET Value='1' WHERE Key='FormatVersion'";
                cmd.ExecuteNonQuery();
            }

            var staleLogger = new CaptureLogger();
            var stale = new LodStore(staleLogger);
            c.True(stale.Open(path), "a cache in an older format still opens");
            c.Eq(0, stale.LoadAllKeys((_, _, _, _) => { }),
                "an older format is discarded, not read");
            c.True(staleLogger.Contains("discarding"), "the purge says that it discarded data");
            c.True(staleLogger.Contains("2"), "the purge reports how many sections it took");
            stale.Dispose();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp dir */ }
        }
    }

    static void RoundTrip(Check c)
    {
        var section = new LodSection();
        int stone = section.FindOrAddPaletteEntry(blockId: 11, color: 0x00445566, flags: 0);
        int water = section.FindOrAddPaletteEntry(blockId: 22, color: 0x00112233,
            flags: LodPaletteEntry.FlagWater, tintSlot: 9);

        section.SetColumn(0, new[] { LodSection.PackRun(stone, 30, 0) });
        section.SetColumn(1, new[] { LodSection.PackRun(water, 40, 30), LodSection.PackRun(stone, 30, 0) });
        section.SetColumn(Fixtures.Total - 1, new[] { LodSection.PackRun(stone, 12, 0) });
        section.SetSnowStateObserved(0, observed: true);
        section.SetSnowStateObserved(Fixtures.Total - 1, observed: true);
        section.SetSnowCovered(0, covered: true);

        LodSection back = Restore(c, section);
        if (back == null!) return;

        c.SeqEq(section.Runs, back.Runs, "runs survive the round trip");
        c.SeqEq(section.ColumnStart, back.ColumnStart, "column offsets survive the round trip");
        c.SeqEq(section.Captured, back.Captured, "the captured bitmask survives the round trip");
        c.SeqEq(section.SnowStateObservedBits, back.SnowStateObservedBits,
            "the observed-snow-state bitmask survives the round trip");
        c.SeqEq(section.SnowCoveredBits, back.SnowCoveredBits,
            "the observed snow-coverage bitmask survives the round trip");
        c.Eq(section.CapturedColumns, back.CapturedColumns, "the captured count is rebuilt");
        c.Eq(section.Palette.Count, back.Palette.Count, "the palette keeps its length");

        for (int i = 0; i < section.Palette.Count; i++)
        {
            c.Eq(section.Palette[i].Color, back.Palette[i].Color, $"palette[{i}] colour survives");
            c.Eq(section.Palette[i].Flags, back.Palette[i].Flags, $"palette[{i}] flags survive");
        }

        // The last column is the one an off-by-one in the 4096 run counts or the 512-byte
        // captured bitmask would lose, and losing it is invisible until terrain has a seam.
        c.True(back.Captured[Fixtures.Total - 1], "the final column survives the bitmask");
        c.SeqEq(section.ColumnRuns(Fixtures.Total - 1).ToArray(),
            back.ColumnRuns(Fixtures.Total - 1).ToArray(), "the final column's runs survive");
    }

    /// <summary>
    /// The provenance bitset is an optional tail inside format 4, so months of existing
    /// terrain remain readable. Missing means unknown, which safely retains climate snow
    /// until a real chunk recapture upgrades the column.
    /// </summary>
    static void LegacySnowProvenanceTail(Check c)
    {
        LodSection section = Fixtures.SolidSection();
        section.SetSnowStateObserved(0, observed: true);
        byte[] current = LodStore.SerializeV4(Fixtures.Snapshot(section));

        byte[] payload;
        using (var input = new MemoryStream(current, 1, current.Length - 1))
        using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
        using (var output = new MemoryStream())
        {
            deflate.CopyTo(output);
            payload = output.ToArray();
        }
        // The second snow map, and the empty variant and block light counts after it.
        payload = payload[..^(LodSection.SnowStateObservedByteCount + 2 * sizeof(ushort))];

        byte[] legacy;
        using (var output = new MemoryStream())
        {
            output.WriteByte(current[0]);
            using (var deflate = new DeflateStream(
                output, CompressionLevel.Fastest, leaveOpen: true))
                deflate.Write(payload);
            legacy = output.ToArray();
        }

        LodSection? back = new LodStore(null!).DeserializeForeign(legacy, null);
        c.True(back != null, "a format-4 blob without the provenance tail still loads");
        c.True(back != null && back.CapturedColumns == Fixtures.Total,
            "legacy terrain keeps all captured columns");
        c.True(back != null && back.SnowStateObservedBits.All(word => word == 0),
            "legacy terrain safely treats snow state as unknown");
    }

    /// <summary>
    /// Two fields deliberately do NOT round-trip, and asserting full equality would lock in
    /// the wrong thing:
    ///   - TintSlot is never written, so an existing cache picks up corrected per-species
    ///     tints without re-capturing, and stays right when a game update remaps them.
    ///   - BlockId cannot be resolved off the main thread, so a null world defers the codes
    ///     into PendingPaletteCodes for the main thread to resolve on install.
    /// </summary>
    static void DeferredPalette(Check c)
    {
        var section = new LodSection();
        section.FindOrAddPaletteEntry(blockId: 11, color: 0x00445566, flags: 0, tintSlot: 5);
        section.SetColumn(0, new[] { LodSection.PackRun(0, 10, 0) });

        string[] codes = { "game:rock-granite" };
        LodSection back = Restore(c, section, codes);
        if (back == null!) return;

        c.True(back.PendingPaletteCodes != null, "a null world defers palette codes for the main thread");
        c.SeqEq(codes, back.PendingPaletteCodes!, "the deferred codes are the ones written");
        c.Eq(0, back.Palette[0].BlockId, "block ids stay unresolved until the main thread runs");
        c.Eq((byte)0, back.Palette[0].TintSlot, "tint slots are re-derived, never persisted");
        c.Eq(0x00445566, back.Palette[0].Color, "colour is persisted and comes back");
    }

    /// <summary>
    /// A block code that does not resolve must not become a permanent answer.
    ///
    /// The lookup runs on the storage thread against whatever the registry holds at that
    /// moment, and sections start loading from cache before a world has finished coming
    /// up. Caching the failure alongside the successes meant a code that lost that race
    /// answered 0 for the rest of the session, and an entry with no block id keeps the
    /// flags the capturing side worked out - so it was still drawn, as terrain, with the
    /// colour a server leaves at zero. Black ground, correctly shaped, and nothing logged.
    /// </summary>
    static void AFailedLookupIsNotRemembered(Check c)
    {
        var section = new LodSection();
        section.FindOrAddPaletteEntry(blockId: 0, color: 0, flags: 0, tintSlot: 0);
        section.SetColumn(0, new[] { LodSection.PackRun(0, 10, 0) });
        section.PendingPaletteCodes = new[] { "game:rock-granite" };

        var store = new LodStore(null!);

        // The registry is not ready yet, which is the race.
        int calls = 0;
        store.ResolvePendingPalette(section, _ => { calls++; return 0; });
        c.Eq(1, calls, "the first resolve asks the registry");
        c.Eq(0, section.Palette[0].BlockId, "and gets nothing, because nothing is registered yet");
        c.SeqEq(new[] { "game:rock-granite" }, store.UnresolvedCodes(),
            "the code that did not resolve is recorded, so it can be named rather than guessed at");

        // Same code, same store, registry now up. Asking again is the whole point.
        section.PendingPaletteCodes = new[] { "game:rock-granite" };
        store.ResolvePendingPalette(section, _ => { calls++; return 42; });
        c.Eq(2, calls, "a code that failed is asked again rather than answered from cache");
        c.Eq(42, section.Palette[0].BlockId, "and resolves once the registry has it");
        c.Eq(0, store.UnresolvedCodes().Length, "and stops being reported as unresolved");

        // A code that DID resolve is cached, because that is the hot path.
        section.PendingPaletteCodes = new[] { "game:rock-granite" };
        store.ResolvePendingPalette(section, _ => { calls++; return 99; });
        c.Eq(2, calls, "a code that resolved is answered from cache and not looked up again");
        c.Eq(42, section.Palette[0].BlockId, "keeping the id it first resolved to");
    }

    static void AServedTrunkKeepsABarkColourOnAnOlderClient(Check c)
    {
        // What a server stores on a trunk's variant (0.5.4-dev.34): every species' mean bark, where
        // foliage keeps the zero every client since variants resolves for itself.
        var stored = LodPipeline.ServerVariantLook(new Vintagestory.GameContent.BlockFruitTreeBranch());
        c.Eq(LodFruitTrees.FallbackBarkColor, stored.Color, "a server stores a bark colour on a trunk's variant");
        c.True(LodPipeline.ServerVariantLook(new Vintagestory.GameContent.BlockFruitTreeFoliage()) == default,
            "and nothing on foliage, as before");

        // Served as a format-4 row, read by a 0.5.3 client: its block answer is the one trunk colour,
        // and its variant resolver, built for foliage, answers a trunk with nothing. Zero keeps what
        // is stored, so the stored colour is what it draws (Sol, review of dev.34: black trunks).
        LodSection section = Fixtures.SolidSection();
        LodPaletteEntry e = section.Palette[0];
        e.Color = stored.Color;
        e.Variant = "cherry:plain";
        section.Palette[0] = e;
        LodSaveSnapshot snap = Fixtures.Snapshot(section, codes: new[] { "game:fruittree-branch" });
        snap.PaletteVariants = new string?[] { "cherry:plain" };
        LodSection? back = new LodStore(null!).DeserializeForeign(LodStore.Serialize(snap), null);
        c.True(back != null && back.Palette[0].Variant == "cherry:plain", "the trunk's variant is served");

        var legacy = new LodStore(null!)
        {
            ClassifyBlock = _ => ((byte)0, (byte)0, unchecked((int)0xFF435C74), (ushort)0),
            ClassifyVariant = (_, _) => default,
        };
        if (back != null) legacy.ResolvePendingPalette(back, _ => 7);
        c.Eq(LodFruitTrees.FallbackBarkColor, back?.Palette[0].Color ?? 0,
            "and an older client draws it in bark, not black");
    }

    /// <summary>
    /// An imported section is recoloured from the live blocks; a fruit tree's variant must keep
    /// its own look through that, or every species draws alike (Sol, review of 0.5.4-dev.34). This
    /// runs the real pass (RecolorForeignPalette) with the lookups handed in. Texture slots are
    /// zero throughout: the colour must not depend on them.
    /// </summary>
    static void ImportedFruitTreesKeepTheirSpecies(Check c)
    {
        const int Trunk = 10, Foliage = 11, Slab = 12, Stone = 13;
        int bark = LodFruitTrees.FallbackBarkColor;
        int leafPlain = unchecked((int)0xFF55AA55), stoneColor = unchecked((int)0xFF808080);
        int cherry = unchecked((int)0xFF3E4854), apple = unchecked((int)0xFF041B3A);
        int cherryBloom = unchecked((int)0xFFD0B0F0), slabColor = unchecked((int)0xFF607080);

        var section = new LodSection();
        int cherryTrunk = section.FindOrAddPaletteEntry(Trunk, 0, 0, variant: "cherry:plain");
        int appleTrunk = section.FindOrAddPaletteEntry(Trunk, 0, 0, variant: "redapple:plain");
        int plainTrunk = section.FindOrAddPaletteEntry(Trunk, 0, 0);
        int bloom = section.FindOrAddPaletteEntry(Foliage, 0, 0, variant: "cherry:flowering");
        int wet = section.FindOrAddPaletteEntry(Slab, 0, 0, variant: "wet:game:water-still-7");
        int stone = section.FindOrAddPaletteEntry(Stone, 0, 0);
        int unknown = section.FindOrAddPaletteEntry(0, 0, 0);

        int Stable(int id) => id switch
        {
            Trunk => bark, Foliage => leafPlain, Slab => slabColor, _ => stoneColor,
        };
        int Variant(int id, string v) => (id, v) switch
        {
            (Trunk, "cherry:plain") => cherry,
            (Trunk, "redapple:plain") => apple,
            (Foliage, "cherry:flowering") => cherryBloom,
            (Slab, _) => cherry, // whatever a wet slab's variant might answer, it is not asked
            _ => 0,
        };

        int uncolored = VintageHorizonsModSystem.RecolorForeignPalette(section, Stable, Variant);

        c.Eq(cherry, section.Palette[cherryTrunk].Color, "an imported cherry trunk keeps cherry bark");
        c.Eq(apple, section.Palette[appleTrunk].Color, "and an apple trunk beside it keeps apple bark");
        c.Eq(bark, section.Palette[plainTrunk].Color, "a trunk with no species takes every bark's mean");
        c.Eq(cherryBloom, section.Palette[bloom].Color, "foliage keeps its species and season");
        c.Eq(slabColor, section.Palette[wet].Color, "a wet slab looks like its block");
        c.Eq(stoneColor, section.Palette[stone].Color, "an ordinary block takes its stable colour");
        c.Eq(LodPaletteRepair.UnknownBlockColor, section.Palette[unknown].Color, "an unknown block is grey");
        c.Eq(1, uncolored, "and is counted");
        c.True(section.Palette.All(e => e.TextureSlot == 0), "with no texture slot anywhere");
    }

    /// <summary>
    /// A colour captured before it was section-independent must be corrected on load.
    ///
    /// Block.GetColorWithoutTint is not a function of the block: grass-covered ground
    /// answers it with a RANDOM pixel of the grass texture, and a palette entry is
    /// registered once per section. Every 64-block section therefore drew its whole
    /// surface with a different random pixel - measured at 38 stored colours for
    /// soil-low-normal alone across 1,041 cached sections - which reads in game as flat
    /// green and flat brown tiles meeting at a hard edge. Fixing capture reaches no cache
    /// that already exists, and those caches are worth weeks of exploration, so the live
    /// block is the authority on load for colour exactly as it already is for flags.
    ///
    /// Zero means "keep what is stored", and that is not a spare value: it is how a block
    /// whose colour genuinely depends on where it stands - a chiselled block averaging the
    /// materials in its block entity - keeps the colour capture worked out for it, which
    /// nothing on the load path has the position to recompute.
    /// </summary>
    static void AStoredColourIsRefreshedFromTheLiveBlock(Check c)
    {
        var section = new LodSection();
        section.FindOrAddPaletteEntry(blockId: 7, color: 0x00112233, flags: 0, tintSlot: 0);
        section.FindOrAddPaletteEntry(blockId: 8, color: 0x00445566, flags: 0, tintSlot: 0);
        section.PendingPaletteCodes = new[] { "game:soil-low-normal", "game:microblock" };

        var store = new LodStore(null!);
        store.ClassifyBlock = blockId => blockId == 7
            ? ((byte)LodPaletteEntry.FlagWater, (byte)3, 0x00AABBCC, (ushort)11)  // ordinary block
            : ((byte)0, (byte)5, 0, (ushort)0);                                   // colour is positional

        store.ResolvePendingPalette(section, code => code.EndsWith("soil-low-normal") ? 7 : 8);

        c.Eq(0x00AABBCC, section.Palette[0].Color,
            "an ordinary block takes the live colour, so every section agrees on it");
        c.Eq((byte)LodPaletteEntry.FlagWater, section.Palette[0].Flags, "flags still refresh");
        c.Eq((byte)3, section.Palette[0].TintSlot, "and so does the tint slot");

        c.Eq(0x00445566, section.Palette[1].Color,
            "a block whose colour is positional keeps what capture stored for it");
        c.Eq((byte)5, section.Palette[1].TintSlot,
            "while still re-deriving everything that is not the colour");
    }

    /// <summary>
    /// A cache holding sections with no palette colour must repair itself as it loads.
    ///
    /// A capturing server stores 0 for every colour, because it has no texture atlas, and
    /// the receiving client fills them in. A client also PERSISTS what it received, so
    /// anything that stopped the fill-in was written to disk and stayed there. Measured on
    /// a real world afterwards: 7 sections entirely uncoloured and 59 partly, on ground as
    /// ordinary as soil-low-normal and rock-slate. Colour 0 draws as pure black, and no
    /// amount of fixing the cause reaches a cache that already has it.
    /// </summary>
    static void AColourlessCacheIsRepaired(Check c)
    {
        c.True(LodPaletteRepair.NeedsColor(0), "colour 0 is what a writer leaves when it cannot answer");
        c.False(LodPaletteRepair.NeedsColor(unchecked((int)0xFF000000)),
            "opaque black is a real colour and is left alone");
        c.False(LodPaletteRepair.NeedsColor(1), "so is anything else");

        var section = new LodSection();
        section.FindOrAddPaletteEntry(blockId: 11, color: 0, flags: 0, tintSlot: 0);
        section.FindOrAddPaletteEntry(blockId: 12, color: unchecked((int)0xFF336699), flags: 0, tintSlot: 0);
        section.FindOrAddPaletteEntry(blockId: 0, color: 0, flags: 0, tintSlot: 0);

        int asked = 0;
        int repaired = LodPaletteRepair.Fill(section, id =>
        {
            asked++;
            return id == 11 ? unchecked((int)0xFF112233) : 0;
        });

        c.Eq(2, repaired, "both uncoloured entries are repaired");
        c.Eq(2, asked, "and the entry that already had a colour is not asked about");
        c.Eq(unchecked((int)0xFF112233), section.Palette[0].Color, "a known block takes its real colour");
        c.Eq(unchecked((int)0xFF336699), section.Palette[1].Color, "an already-coloured entry is untouched");

        // The provider answered 0 for the unknown block. Storing that would leave the
        // entry needing repair for ever, and repairing marks the section dirty, so the
        // cache would be rewritten on every single load.
        c.Eq(LodPaletteRepair.UnknownBlockColor, section.Palette[2].Color,
            "a block nothing can colour becomes grey rather than staying black");
        c.False(LodPaletteRepair.NeedsColor(section.Palette[2].Color),
            "so the repair finishes instead of running again every load");

        c.Eq(0, LodPaletteRepair.Fill(section, _ => 0), "a repaired section needs no second pass");
    }

    /// <summary>
    /// Disposing the local offer reader must release its file handle, not park it.
    ///
    /// Microsoft.Data.Sqlite pools connections by default: Dispose returns the native
    /// handle to a process-wide pool keyed by connection string, and the file stays open
    /// until the process exits. In singleplayer that handle points at the server side's
    /// cache, and it survived leaving the world - so the next load of the same world had
    /// the integrated server's LodStore.Open refused with "it seems to be not writable",
    /// every time, on the platform whose file sharing blocks it. Reported from the field
    /// against 0.2.0, the release that introduced this reader; 0.1.0 had nothing to leak.
    ///
    /// Proven through /proc/self/fd, which is why the assertion is Linux-only: the leak is
    /// a handle held by this process, and that is where a process's handles are listed.
    /// </summary>
    static void DisposingTheOfferReaderReleasesItsFileHandle(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-offer-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string clientDb = Path.Combine(dir, "world.db");
            string serverDb = Path.Combine(dir, "world-server.db");

            // A throwaway unpooled writer builds the fixture file with the store's real Section
            // schema, so INSERT OR REPLACE behaves as the store's own writes do. The only
            // connection that can linger afterwards is the one under test.
            var writer = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = serverDb,
                Pooling = false,
            };
            using (var w = new Microsoft.Data.Sqlite.SqliteConnection(writer.ToString()))
            {
                w.Open();
                using var cmd = w.CreateCommand();
                cmd.CommandText =
                    "CREATE TABLE Section (Detail INTEGER NOT NULL, SX INTEGER NOT NULL, "
                    + "SZ INTEGER NOT NULL, Data BLOB NOT NULL, ApplyToParent INTEGER NOT NULL "
                    + "DEFAULT 0, ModifiedMs INTEGER NOT NULL, PRIMARY KEY (Detail, SX, SZ));"
                    + "INSERT OR REPLACE INTO Section VALUES (0, 1, 2, x'00', 0, 0);";
                cmd.ExecuteNonQuery();
            }

            var logger = new CaptureLogger();
            LodLocalOfferSource? offers = LodLocalOfferSource.TryOpen(clientDb, logger);
            c.True(offers != null, "the server-side cache beside a client path opens");
            if (offers == null) return;

            long first = LodWorld.SectionKey(0, 1, 2);
            LodSiblingRow[] initial = WaitForRows(offers);
            c.SeqEq(new[] { first }, initial.Select(row => row.Key).ToArray(),
                "the reader publishes its initial key scan from the worker");
            long firstRowid = initial.Length > 0 ? initial[0].Rowid : -1;
            c.True(offers.RequestBlob(first),
                "a sibling-cache blob read is accepted by the I/O worker");
            LodLocalOfferSource.BlobResult asyncBlob = WaitForBlobResult(offers);
            c.Eq(first, asyncBlob.Key, "the background blob result retains its section key");
            c.SeqEq(new byte[] { 0 }, asyncBlob.Blob ?? Array.Empty<byte>(),
                "the background worker returns the stored blob without a game-thread query");
            c.Eq(firstRowid, asyncBlob.Rowid,
                "a blob read reports the rowid it was read from, for the merge record");

            // A new parent and a rewrite of the level-0 row, in one transaction as the store
            // writes a checkpoint. Both are published at their own levels, in write order,
            // the rewrite under a rowid above everything seen, which is how it is recognised.
            using (var w = new Microsoft.Data.Sqlite.SqliteConnection(writer.ToString()))
            {
                w.Open();
                using var cmd = w.CreateCommand();
                cmd.CommandText = "BEGIN;"
                    + "INSERT OR REPLACE INTO Section VALUES (1, 3, 4, x'00', 0, 1);"
                    + "INSERT OR REPLACE INTO Section VALUES (0, 1, 2, x'01', 0, 2);"
                    + "COMMIT;";
                cmd.ExecuteNonQuery();
            }

            LodSiblingRow[] changed = WaitForRows(offers);
            c.SeqEq(new[] { LodWorld.SectionKey(1, 3, 4), first },
                changed.Select(row => row.Key).ToArray(),
                "a new parent and a rewritten level-0 row are both published, in write order");
            c.True(changed.Length == 2 && changed[1].Rowid > firstRowid,
                "the rewritten row carries a new, higher rowid");

            offers.RequestDiscovery();
            Thread.Sleep(100);
            c.False(offers.TryTakeChangedRows(out _),
                "an unchanged table publishes no owning-thread work");
            c.True(offers.FullScans >= 1 && offers.IncrementalScans >= 1,
                "the first scan read every key and the later one only the new rows");
            offers.Dispose();

            if (OperatingSystem.IsLinux())
            {
                c.False(ProcessHoldsHandleTo(serverDb),
                    "Dispose releases the file handle instead of pooling it for the rest of the process");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp dir; best effort */ }
        }
    }

    static void InterruptionMarkerFollowsDurableMipWrite(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-mip-interrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "cache.db");
        string marker = Path.Combine(dir, "persisted.marker");
        string release = Path.Combine(dir, "release.marker");
        string? oldMarker = Environment.GetEnvironmentVariable("VINTAGEHORIZONS_INTERRUPT_MIP_MARKER");
        string? oldRelease = Environment.GetEnvironmentVariable("VINTAGEHORIZONS_INTERRUPT_MIP_RELEASE");

        try
        {
            Environment.SetEnvironmentVariable("VINTAGEHORIZONS_INTERRUPT_MIP_MARKER", marker);
            Environment.SetEnvironmentVariable("VINTAGEHORIZONS_INTERRUPT_MIP_RELEASE", release);

            using var store = new LodStore(new CaptureLogger());
            c.True(store.Open(path), "the interruption fixture cache opens");
            using var worker = new LodStorageThread(store);
            worker.Enqueue(Fixtures.Snapshot(Fixtures.SolidSection(),
                level: 0, sx: 7, sz: 9, applyToParent: true));

            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(marker) && clock.ElapsedMilliseconds < 5000) Thread.Sleep(10);
            c.True(File.Exists(marker),
                "the storage worker publishes its interruption marker after a flagged row write");
            c.Eq(1L, worker.Backlog,
                "the marked write stays outstanding until the harness releases it");

            File.WriteAllText(release, "release");
            worker.Drain();

            bool restoredObligation = false;
            store.LoadAllKeys((level, sx, sz, applyToParent) =>
            {
                if (level == 0 && sx == 7 && sz == 9) restoredObligation = applyToParent;
            });
            c.True(restoredObligation,
                "the row named by the interruption marker carries ApplyToParent on disk");

            File.Delete(marker);
            using var serverStore = new LodStore(new CaptureLogger());
            c.True(serverStore.Open(Path.Combine(dir, "server-cache.db")),
                "the integrated-server interruption fixture opens");
            using var serverWorker = new LodStorageThread(
                serverStore, enableMipInterruptionHook: false);
            serverWorker.Enqueue(Fixtures.Snapshot(Fixtures.SolidSection(),
                level: 0, sx: 10, sz: 11, applyToParent: true));
            serverWorker.Drain();
            c.False(File.Exists(marker),
                "an integrated-server write cannot win the client interruption marker race");
        }
        finally
        {
            Environment.SetEnvironmentVariable("VINTAGEHORIZONS_INTERRUPT_MIP_MARKER", oldMarker);
            Environment.SetEnvironmentVariable("VINTAGEHORIZONS_INTERRUPT_MIP_RELEASE", oldRelease);
            try { File.WriteAllText(release, "cleanup"); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    static void LocalOfferMissHookRetriesTheSameBlob(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-offer-miss-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string clientDb = Path.Combine(dir, "world.db");
        string serverDb = Path.Combine(dir, "world-server.db");
        string marker = Path.Combine(dir, "miss.marker");
        string? oldMarker = Environment.GetEnvironmentVariable(
            "VINTAGEHORIZONS_TEST_LOCAL_OFFER_MISS_MARKER");

        try
        {
            var writer = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = serverDb,
                Pooling = false,
            };
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(writer.ToString()))
            {
                connection.Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText =
                    "CREATE TABLE Section (Detail INTEGER, SX INTEGER, SZ INTEGER, "
                    + "Data BLOB, ApplyToParent INTEGER, ModifiedMs INTEGER);"
                    + "INSERT INTO Section VALUES (0, 11, 12, x'010203', 0, 0);";
                cmd.ExecuteNonQuery();
            }

            Environment.SetEnvironmentVariable(
                "VINTAGEHORIZONS_TEST_LOCAL_OFFER_MISS_MARKER", marker);
            using LodLocalOfferSource? offers = LodLocalOfferSource.TryOpen(clientDb, new CaptureLogger());
            c.True(offers != null, "the forced-miss sibling fixture opens");
            if (offers == null) return;

            long key = LodWorld.SectionKey(0, 11, 12);
            c.True(offers.RequestBlob(key), "the forced-miss blob read is queued");
            c.True(WaitForBlobResult(offers).Blob == null,
                "the integration hook forces exactly one retryable sibling-cache miss");
            c.Eq(LodLocalOfferSource.DescribeKey(key), File.ReadAllText(marker).Trim(),
                "the miss marker identifies the exact section that must retry");

            Thread.Sleep(1100);
            c.True(offers.RequestBlob(key), "the same key can retry after its cooldown");
            c.SeqEq(new byte[] { 1, 2, 3 },
                WaitForBlobResult(offers).Blob ?? Array.Empty<byte>(),
                "the same sibling-cache key succeeds after the normal retry cooldown");
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                "VINTAGEHORIZONS_TEST_LOCAL_OFFER_MISS_MARKER", oldMarker);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    static LodSiblingRow[] WaitForRows(LodLocalOfferSource offers)
    {
        offers.RequestDiscovery();
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (timeout.ElapsedMilliseconds < 5000)
        {
            if (offers.TryTakeChangedRows(out LodSiblingRow[] rows)) return rows;
            Thread.Sleep(10);
        }
        return Array.Empty<LodSiblingRow>();
    }

    /// <summary>
    /// The premise of the incremental offer scan, proven against the real store on a real
    /// file: rewriting a key numbers its row above every row that existed, and an untouched
    /// row keeps its rowid. Also the reason the scan is not incremental alone: once the
    /// highest row is deleted - as the store deletes an unreadable one - SQLite hands that
    /// rowid out again, below what the scanner has already seen.
    /// </summary>
    static void AStoreRewriteGetsANewRowid(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-rowid-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "server.db");
        long a = LodWorld.SectionKey(0, 1, 1);
        long parent = LodWorld.SectionKey(3, 2, 2);
        long b = LodWorld.SectionKey(0, 3, 3);
        long late = LodWorld.SectionKey(0, 9, 9);
        try
        {
            WithStore(path, store =>
            {
                store.SaveBlob(0, 1, 1, new byte[] { 1 }, applyToParent: false);
                store.SaveBlob(3, 2, 2, new byte[] { 2 }, applyToParent: false);
                store.SaveBlob(0, 3, 3, new byte[] { 3 }, applyToParent: false);
            });
            Dictionary<long, long> before = ReadRowids(path);

            WithStore(path, store => store.SaveBlob(3, 2, 2, new byte[] { 4 }, applyToParent: false));
            Dictionary<long, long> after = ReadRowids(path);
            c.True(after[parent] > before.Values.Max(),
                "a rewritten row is numbered above every row that existed before it");
            c.Eq(before[a], after[a], "an untouched row keeps its rowid");
            c.Eq(before[b], after[b], "and so does every other untouched row");

            ExecuteRaw(path, "DELETE FROM Section WHERE Detail=3 AND SX=2 AND SZ=2");
            WithStore(path, store => store.SaveBlob(0, 9, 9, new byte[] { 5 }, applyToParent: false));
            c.Eq(after[parent], ReadRowids(path)[late],
                "after the highest row is deleted its rowid is reused, which only a full scan sees");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp dir */ }
        }
    }

    /// <summary>
    /// Merge records are the client's memory of which server-cache rows its copies already
    /// contain. They must survive a restart, leave with the section row they describe when
    /// the store deletes an unreadable one, and leave with every section on a format purge.
    /// </summary>
    static void SiblingMergeRecordsFollowTheirSections(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-merge-records-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "cache.db");
        long kept = LodWorld.SectionKey(0, 4, 4);
        long unreadable = LodWorld.SectionKey(1, 5, 5);
        byte[] good = LodStore.Serialize(Fixtures.Snapshot(Fixtures.SolidSection()));
        try
        {
            WithStore(path, store =>
            {
                store.SaveBlob(0, 4, 4, good, applyToParent: false);
                store.SaveBlob(1, 5, 5, new byte[] { 4, 0xFF, 0x00 }, applyToParent: false);
                store.SaveSiblingMerges(new[] { (unreadable, 12L) });

                // The path the pipeline uses: queued on the storage worker, written as it stops.
                using var worker = new LodStorageThread(store);
                worker.SaveSiblingMerges(new[] { (kept, 11L) });
            });

            var records = new Dictionary<long, long>();
            WithStore(path, store =>
            {
                c.Eq(2, store.LoadSiblingMerges((key, rowid) => records[key] = rowid),
                    "records written directly and through the storage worker both survive a reopen");
                c.Eq(11L, records.GetValueOrDefault(kept), "each keeps the rowid it named");
                c.True(store.LoadSection(1, 5, 5, null!, resolveBlockIds: false) == null,
                    "the unreadable row reads as missing");
                records.Clear();
                store.LoadSiblingMerges((key, rowid) => records[key] = rowid);
                c.False(records.ContainsKey(unreadable),
                    "deleting an unreadable row deletes its merge record with it");
                c.True(records.ContainsKey(kept), "and no other record");
            });

            ExecuteRaw(path, "UPDATE Meta SET Value='1' WHERE Key='FormatVersion'");
            WithStore(path, store =>
                c.Eq(0, store.LoadSiblingMerges((_, _) => { }),
                    "a format purge discards the merge records with the sections they describe"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp dir */ }
        }
    }

    static void WithStore(string path, Action<LodStore> use)
    {
        using var store = new LodStore(new CaptureLogger());
        if (!store.Open(path)) throw new InvalidOperationException("fixture cache did not open: " + path);
        use(store);
    }

    /// <summary>An edit behind the store's back, unpooled so no handle outlives it (G13).</summary>
    static void ExecuteRaw(string path, string sql)
    {
        var options = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
        };
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(options.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static Dictionary<long, long> ReadRowids(string path)
    {
        var options = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
        };
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(options.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT rowid, Detail, SX, SZ FROM Section";
        var rowids = new Dictionary<long, long>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rowids[LodWorld.SectionKey(reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3))] =
                reader.GetInt64(0);
        }
        return rowids;
    }

    static LodLocalOfferSource.BlobResult WaitForBlobResult(LodLocalOfferSource offers)
    {
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (timeout.ElapsedMilliseconds < 5000)
        {
            if (offers.TryTakeBlobResult(out LodLocalOfferSource.BlobResult result)) return result;
            Thread.Sleep(10);
        }
        return default;
    }

    static bool ProcessHoldsHandleTo(string path)
    {
        foreach (string fd in Directory.EnumerateFiles("/proc/self/fd"))
        {
            try
            {
                if (new FileInfo(fd).LinkTarget == path) return true;
            }
            catch
            {
                // A descriptor can close between listing and reading; not this check's business.
            }
        }
        return false;
    }

    /// <summary>
    /// Server assist must never borrow the writable LodStore connection on the owning
    /// thread. Its dedicated reader owns one unpooled read-only connection, preserves
    /// FIFO result order, and counts completed blobs against the same bounded allowance
    /// as queued and executing reads.
    /// </summary>
    static void AssistBlobReaderIsBoundedOrderedAndReadOnly(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-assist-reader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "server.db");
        try
        {
            var writerOptions = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false,
            };
            using (var writer = new Microsoft.Data.Sqlite.SqliteConnection(writerOptions.ToString()))
            {
                writer.Open();
                using var create = writer.CreateCommand();
                create.CommandText =
                    "CREATE TABLE Section (Detail INTEGER NOT NULL, SX INTEGER NOT NULL, "
                    + "SZ INTEGER NOT NULL, Data BLOB NOT NULL, PRIMARY KEY (Detail, SX, SZ));";
                create.ExecuteNonQuery();

                for (int i = 0; i < LodAssistBlobReader.MaxOutstanding; i++)
                {
                    using var insert = writer.CreateCommand();
                    insert.CommandText =
                        "INSERT INTO Section (Detail, SX, SZ, Data) VALUES (0, @x, 7, @data)";
                    insert.Parameters.AddWithValue("@x", i + 1);
                    insert.Parameters.AddWithValue("@data", new byte[] { (byte)(i + 1), 0x5a });
                    insert.ExecuteNonQuery();
                }
            }

            var logger = new CaptureLogger();
            using (var reader = new LodAssistBlobReader(path, logger, trackAllocations: true))
            {
                var expected = new List<long>();
                for (int i = 0; i < LodAssistBlobReader.MaxOutstanding; i++)
                {
                    long key = LodWorld.SectionKey(0, i + 1, 7);
                    expected.Add(key);
                    c.True(reader.TryEnqueue(new LodAssistBlobReadRequest(
                        i % 2 == 0 ? "alice" : "bob", 4, key, Environment.TickCount64)),
                        "a read within the total outstanding cap is accepted");
                }

                c.False(reader.TryEnqueue(new LodAssistBlobReadRequest(
                    "carol", 9, LodWorld.SectionKey(0, 99, 7), Environment.TickCount64)),
                    "queued and completed reads together enforce the outstanding cap");

                LodAssistBlobReadResult[] results = WaitForAssistReadResults(
                    reader, LodAssistBlobReader.MaxOutstanding);
                c.Eq(LodAssistBlobReader.MaxOutstanding, results.Length,
                    "every accepted read publishes one result");
                c.SeqEq(expected, results.Select(result => result.Key).ToArray(),
                    "the single reader publishes results in request order");
                c.True(results.All(result => !result.ReadFailed),
                    "ordinary reads do not report failures");
                c.True(results.Select((result, i) =>
                        result.Blob.SequenceEqual(new byte[] { (byte)(i + 1), 0x5a })).All(ok => ok),
                    "each result carries the exact stored blob");
                c.Eq(0, reader.Outstanding,
                    "taking every result releases the complete outstanding allowance");

                long missing = LodWorld.SectionKey(0, 999, 7);
                c.True(reader.TryEnqueue(new LodAssistBlobReadRequest(
                    "alice", 4, missing, Environment.TickCount64)),
                    "a later read is accepted after results release the cap");
                LodAssistBlobReadResult[] miss = WaitForAssistReadResults(reader, 1);
                c.Eq(1, miss.Length, "a missing row still publishes one terminal result");
                c.Eq(0, miss[0].Blob.Length, "a missing row is represented by an empty blob");
                c.False(miss[0].ReadFailed, "an ordinary row miss is not a database failure");
            }

            using (var failedReader = new LodAssistBlobReader(
                Path.Combine(dir, "absent.db"), logger, trackAllocations: false))
            {
                long key = LodWorld.SectionKey(0, 1, 7);
                c.True(failedReader.TryEnqueue(new LodAssistBlobReadRequest(
                    "alice", 4, key, Environment.TickCount64)),
                    "a read is accepted before a lazy connection failure is known");
                LodAssistBlobReadResult[] failed = WaitForAssistReadResults(failedReader, 1);
                c.Eq(1, failed.Length, "a database failure still publishes one result");
                c.True(failed[0].ReadFailed, "a database failure is explicit and retryable upstream");
                c.Eq(1, failedReader.ReadErrors, "the reader counts the failed query");
                c.True(failedReader.FirstReadError != null,
                    "the reader retains the first failure for diagnostics");
            }

            if (OperatingSystem.IsLinux())
            {
                c.False(ProcessHoldsHandleTo(path),
                    "disposing the assist reader closes rather than pools its file handle");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp dir */ }
        }
    }

    static LodAssistBlobReadResult[] WaitForAssistReadResults(
        LodAssistBlobReader reader, int count)
    {
        var results = new List<LodAssistBlobReadResult>(count);
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (results.Count < count && timeout.ElapsedMilliseconds < 5000)
        {
            while (reader.TryTakeResult(out LodAssistBlobReadResult result))
                results.Add(result);
            if (results.Count < count) Thread.Sleep(10);
        }
        return results.ToArray();
    }

    /// <summary>
    /// Bad input must come back null, never throw. The storage thread deserializes rows off
    /// the main thread and the network path deserializes whatever a server sent; an
    /// exception on either takes down more than the one bad section.
    /// </summary>
    static void Rejection(Check c)
    {
        var store = new LodStore(null!);
        byte[] good = LodStore.Serialize(Fixtures.Snapshot(Fixtures.SolidSection()));

        c.NoThrow(() => store.DeserializeForeign(Array.Empty<byte>(), null), "an empty blob does not throw");
        c.Eq(null, store.DeserializeForeign(Array.Empty<byte>(), null), "an empty blob returns null");

        c.Eq(null, store.DeserializeForeign(new byte[] { 4 }, null), "a one-byte blob returns null");

        byte[] wrongVersion = (byte[])good.Clone();
        wrongVersion[0] = 99;
        c.Eq(null, store.DeserializeForeign(wrongVersion, null), "a blob from a future format returns null");

        // Truncation is the realistic corruption: a partial write, or a section cut short
        // in transit.
        byte[] truncated = good[..(good.Length / 2)];
        c.NoThrow(() => store.DeserializeForeign(truncated, null), "a truncated blob does not throw");
        c.Eq(null, store.DeserializeForeign(truncated, null), "a truncated blob returns null");

        byte[] garbage = (byte[])good.Clone();
        for (int i = 1; i < garbage.Length; i += 3) garbage[i] ^= 0xA5;
        c.NoThrow(() => store.DeserializeForeign(garbage, null), "a corrupted blob does not throw");

        c.True(store.DeserializeForeign(good, null) != null, "a good blob still deserializes");

        OversizedClaimsAreRefusedBeforeAllocating(c, store);
    }

    /// <summary>
    /// Pre-release review S4: a blob states its own sizes, and the reader used to believe them
    /// - up to 2 GB of runs allocated before a byte was read, or a palette name of any length.
    /// A server sends these blobs, so a hostile one could freeze or crash a client.
    /// </summary>
    static void OversizedClaimsAreRefusedBeforeAllocating(Check c, LodStore store)
    {
        int columns = LodSection.GridSize * LodSection.GridSize;

        // Every column claims the per-column maximum: 16.7 million runs, 134 MB, from a blob
        // of a few kilobytes.
        byte[] manyRuns = CraftedBlob(w =>
        {
            w.Write((ushort)0);
            for (int col = 0; col < columns; col++) w.Write((ushort)LodStore.MaxRunsPerColumn);
        });
        long before = GC.GetAllocatedBytesForCurrentThread();
        c.Eq(null, store.DeserializeForeign(manyRuns, null),
            "a section claiming more runs than it may unpack to is refused");
        c.True(GC.GetAllocatedBytesForCurrentThread() - before < 8L * 1024 * 1024,
            "and refused before the run array is allocated");

        byte[] tallColumn = CraftedBlob(w =>
        {
            w.Write((ushort)0);
            w.Write((ushort)(LodStore.MaxRunsPerColumn + 1));
        });
        c.Eq(null, store.DeserializeForeign(tallColumn, null),
            "one column taller than any world is refused");

        // A palette name claiming a gigabyte.
        byte[] longName = CraftedBlob(w =>
        {
            w.Write((ushort)1);
            w.Write7BitEncodedInt(1 << 30);
            w.Write(new byte[64]);
        });
        before = GC.GetAllocatedBytesForCurrentThread();
        c.Eq(null, store.DeserializeForeign(longName, null), "a palette name claiming a gigabyte is refused");
        c.True(GC.GetAllocatedBytesForCurrentThread() - before < 8L * 1024 * 1024,
            "without reading it in");

        // The stream itself stops at the ceiling, whatever the format around it claims.
        using var zeros = new MemoryStream(new byte[4096]);
        using var bounded = new LodBoundedReadStream(zeros, 1000);
        var sink = new byte[600];
        c.Eq(600, bounded.Read(sink, 0, 600), "a bounded stream delivers up to its limit");
        c.Eq(400, bounded.Read(sink, 0, 600), "and stops exactly there");
        c.Throws<InvalidDataException>(() => bounded.Read(sink, 0, 1),
            "asking for more than the limit fails instead of unpacking it");
    }

    static byte[] CraftedBlob(Action<BinaryWriter> body)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(4);
        using (var deflate = new System.IO.Compression.DeflateStream(ms,
            System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new BinaryWriter(deflate, System.Text.Encoding.UTF8))
        {
            body(w);
        }
        return ms.ToArray();
    }

    static void BackgroundForeignDecodeIsBoundedAndIsolated(Check c)
    {
        using var store = new LodStore(null!);
        using var worker = new LodStorageThread(store);
        byte[] good = LodStore.Serialize(Fixtures.Snapshot(Fixtures.SolidSection()));

        // Local sibling-cache work has its own cap. Completed results still count until
        // the owning thread takes them, so a fast decoder cannot make this race flaky.
        for (int i = 0; i < 8; i++)
        {
            c.True(worker.TryEnqueueForeign(
                7, i, LodForeignSource.LocalOffer, good),
                $"local foreign decode {i} enters the bounded queue");
        }
        c.False(worker.TryEnqueueForeign(
            7, 99, LodForeignSource.LocalOffer, good),
            "a ninth local foreign decode is rejected before retaining its blob");

        for (int i = 0; i < 8; i++)
        {
            LodForeignDecodeResult result = WaitForForeign(worker, c);
            c.Eq(7L, result.Epoch, "the decoded result retains its world epoch");
            c.Eq((long)i, result.Key, "the foreign decoder preserves FIFO identity");
            c.True(result.Section != null, "a valid foreign blob decodes on the worker");
            c.True(result.Section?.PendingPaletteCodes != null,
                "worker decode retains codes for owning-thread registry resolution");
            c.True(result.Section == null || result.Section.Palette.All(e => e.BlockId == 0),
                "worker decode never resolves live block ids");
        }
        c.True(worker.CanEnqueueForeign(LodForeignSource.LocalOffer),
            "taking results releases local decoder capacity");

        byte[] future = (byte[])good.Clone();
        future[0] = 99;
        c.True(worker.TryEnqueueForeign(
            8, 100, LodForeignSource.ServerAssist, future),
            "a future blob is isolated to one server decode job");
        c.True(worker.TryEnqueueForeign(
            8, 101, LodForeignSource.ServerAssist, good,
            sourceRowid: 77, expectedContentRevision: 42),
            "valid work can queue behind a rejected blob");
        c.Eq(null, WaitForForeign(worker, c).Section,
            "a future blob returns one failed result rather than throwing");
        LodForeignDecodeResult merge = WaitForForeign(worker, c);
        c.True(merge.Section != null,
            "the decoder remains alive after rejecting a future blob");
        c.Eq(77L, merge.SourceRowid,
            "the decoder preserves the rowid a merge record will name");
        c.Eq(42L, merge.ExpectedContentRevision,
            "the decoder preserves the revision that guards a newer-wins merge");
    }

    static void LoadSectionUnlocksDuringDeserializeAndGuardsCorruptDelete(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-store-unlock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "cache.db");
            var logger = new CaptureLogger();
            byte[] good = LodStore.Serialize(Fixtures.Snapshot(Fixtures.SolidSection()));
            byte[] bad = new byte[] { 4, 0xFF, 0xFE, 0xFD };

            using (var store = new LodStore(logger))
            {
                c.True(store.Open(path), "the test store opens");

                // 1. Lock is released before Deserialize: another thread can write while LoadSection is off-lock.
                store.SaveBlob(0, 1, 0, good, applyToParent: false);
                bool concurrentWriteCompleted = false;
                store.BeforeLoadDeserialize = () =>
                {
                    Task writer = Task.Run(() => store.SaveBlob(0, 10, 0, good, applyToParent: false));
                    concurrentWriteCompleted = writer.Wait(3000);
                };
                LodSection? loaded = store.LoadSection(0, 1, 0, null!, resolveBlockIds: false);
                store.BeforeLoadDeserialize = null;
                c.True(loaded != null && concurrentWriteCompleted,
                    "LoadSection releases the database lock before decompressing so concurrent writes do not stall");

                // 2. Unraced corrupt row is deleted along with its SiblingMerge record.
                long key2 = LodWorld.SectionKey(0, 2, 0);
                store.SaveBlob(0, 2, 0, bad, applyToParent: false);
                store.SaveSiblingMerges(new[] { (key2, 102L) });
                c.Eq(null, store.LoadSection(0, 2, 0, null!, resolveBlockIds: false),
                    "an unreadable row returns null");
                var mergesAfterUnraced = new Dictionary<long, long>();
                store.LoadSiblingMerges((k, r) => mergesAfterUnraced[k] = r);
                c.False(mergesAfterUnraced.ContainsKey(key2),
                    "deleting an unraced unreadable row also deletes its SiblingMerge record");
                {
                    var csb = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    {
                        DataSource = path, Pooling = false,
                    };
                    using var verifyConn = new Microsoft.Data.Sqlite.SqliteConnection(csb.ToString());
                    verifyConn.Open();
                    using var countCmd = verifyConn.CreateCommand();
                    countCmd.CommandText = "SELECT COUNT(*) FROM Section WHERE Detail=0 AND SX=2 AND SZ=0";
                    c.Eq(0L, (long)(countCmd.ExecuteScalar() ?? -1L),
                        "the unraced unreadable row was actually deleted from Section");
                }

                // 3. TOCTOU race (INSERT OR REPLACE): fresher row + SiblingMerge survive when replaced off-lock.
                long key3 = LodWorld.SectionKey(0, 3, 0);
                store.SaveBlob(0, 3, 0, bad, applyToParent: false);
                store.SaveSiblingMerges(new[] { (key3, 103L) });
                store.BeforeLoadDeserialize = () =>
                {
                    Task.Run(() =>
                    {
                        store.SaveBlob(0, 3, 0, good, applyToParent: false);
                        store.SaveSiblingMerges(new[] { (key3, 203L) });
                    }).Wait(3000);
                };
                c.Eq(null, store.LoadSection(0, 3, 0, null!, resolveBlockIds: false),
                    "the stale load that read corrupt bytes still returns null");
                store.BeforeLoadDeserialize = null;
                LodSection? survived = store.LoadSection(0, 3, 0, null!, resolveBlockIds: false);
                c.True(survived != null,
                    "a fresher row written while the stale load was decompressing is NOT deleted");
                var mergesAfterRace = new Dictionary<long, long>();
                store.LoadSiblingMerges((k, r) => mergesAfterRace[k] = r);
                c.True(mergesAfterRace.TryGetValue(key3, out long survivedRowid) && survivedRowid == 203L,
                    "the fresher row's SiblingMerge record survives the stale load's guarded delete");

                // 4. Same-rowid in-place UPDATE race: Data=@data guard still protects the fresher row.
                long key4 = LodWorld.SectionKey(0, 4, 0);
                store.SaveBlob(0, 4, 0, bad, applyToParent: false);
                store.SaveSiblingMerges(new[] { (key4, 104L) });
                store.BeforeLoadDeserialize = () =>
                {
                    var csb = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    {
                        DataSource = path, Pooling = false,
                    };
                    using var ext = new Microsoft.Data.Sqlite.SqliteConnection(csb.ToString());
                    ext.Open();
                    using var cmd = ext.CreateCommand();
                    cmd.CommandText = "UPDATE Section SET Data=@good WHERE Detail=0 AND SX=4 AND SZ=0";
                    cmd.Parameters.Add("@good", Microsoft.Data.Sqlite.SqliteType.Blob).Value = good;
                    cmd.ExecuteNonQuery();
                };
                c.Eq(null, store.LoadSection(0, 4, 0, null!, resolveBlockIds: false),
                    "the stale load returns null after an in-place same-rowid replacement");
                store.BeforeLoadDeserialize = null;
                c.True(store.LoadSection(0, 4, 0, null!, resolveBlockIds: false) != null,
                    "the Data=@data predicate protects even a same-rowid in-place update from stale deletion");
                var mergesAfterInPlace = new Dictionary<long, long>();
                store.LoadSiblingMerges((k, r) => mergesAfterInPlace[k] = r);
                c.True(mergesAfterInPlace.TryGetValue(key4, out long inPlaceRowid) && inPlaceRowid == 104L,
                    "the in-place updated row's SiblingMerge record also survives");

                // 5. Concurrent Close() + Open(secondDb) while off-lock decoding a corrupt row does not touch the reopened DB,
                //    even when both DBs hold the EXACT same (Detail, SX, SZ, rowid=1, Data) row.
                string pathA = Path.Combine(dir, "cacheA.db");
                string pathB = Path.Combine(dir, "cacheB.db");
                using (var reopenStore = new LodStore(logger))
                {
                    c.True(reopenStore.Open(pathA), "fresh cacheA opens for isolated generation check");
                    reopenStore.SaveBlob(0, 5, 0, bad, applyToParent: false); // rowid 1 in cacheA
                    reopenStore.BeforeLoadDeserialize = () =>
                    {
                        reopenStore.Close();
                        reopenStore.Open(pathB);
                        reopenStore.SaveBlob(0, 5, 0, bad, applyToParent: false); // rowid 1 in cacheB, identical key + bytes
                    };
                    LodSection? afterReopen = null;
                    c.NoThrow(() => afterReopen = reopenStore.LoadSection(0, 5, 0, null!, resolveBlockIds: false),
                        "closing and reopening the store mid-deserialize does not throw");
                    reopenStore.BeforeLoadDeserialize = null;
                    c.Eq(null, afterReopen, "a corrupt load across a close/reopen returns null");
                }
                {
                    var csb2 = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    {
                        DataSource = pathB, Pooling = false,
                    };
                    using var verifyConn2 = new Microsoft.Data.Sqlite.SqliteConnection(csb2.ToString());
                    verifyConn2.Open();
                    using var countCmd2 = verifyConn2.CreateCommand();
                    countCmd2.CommandText = "SELECT rowid FROM Section WHERE Detail=0 AND SX=5 AND SZ=0";
                    c.Eq(1L, (long)(countCmd2.ExecuteScalar() ?? -1L),
                        "openGeneration alone protects an identical rowid=1 row in a reopened database");
                }

                // 6. Concurrent Close() while off-lock decoding a VALID blob returns null.
                store.SaveBlob(0, 6, 0, good, applyToParent: false);
                store.BeforeLoadDeserialize = () => store.Close();
                LodSection? validAfterClose = null;
                c.NoThrow(() => validAfterClose = store.LoadSection(0, 6, 0, null!, resolveBlockIds: false),
                    "closing the store while a valid row is decompressing off-lock does not throw");
                store.BeforeLoadDeserialize = null;
                c.Eq(null, validAfterClose,
                    "a valid load whose store closed mid-deserialize returns null instead of publishing stale state");

                // 7. Writes after Close() throw instead of silently reporting success as durable.
                c.Throws<ObjectDisposedException>(() => store.SaveBlob(0, 7, 0, good, applyToParent: false),
                    "SaveBlob after Close throws instead of silently dropping the write");
                c.Throws<ObjectDisposedException>(() => store.SaveBatch(new[]
                {
                    Fixtures.Snapshot(Fixtures.SolidSection()),
                }), "SaveBatch after Close throws so the storage worker never marks a skipped batch durable");
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* a temp directory */ }
        }
    }

    static LodForeignDecodeResult WaitForForeign(LodStorageThread worker, Check c)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 5000)
        {
            if (worker.TryTakeForeignResult(out LodForeignDecodeResult result)) return result;
            Thread.Sleep(1);
        }

        c.True(false, "the foreign decoder publishes a result within five seconds");
        return default;
    }

    static LodSection Restore(Check c, LodSection section, string[]? codes = null)
    {
        byte[] blob = LodStore.Serialize(Fixtures.Snapshot(section, codes: codes));
        LodSection? back = new LodStore(null!).DeserializeForeign(blob, null);
        c.True(back != null, "the blob deserializes");
        return back!;
    }

    static void FormatV5RoundTripAndEdgeCases(Check c)
    {
        c.True(LodZstdCodec.Available, "Vintage Story's bundled native libzstd loads and passes self-test");

        // Default Serialize emits v5; ForceV4ForTest falls back to v4.
        LodSection basic = Fixtures.SolidSection();
        byte[] v5Basic = LodStore.Serialize(Fixtures.Snapshot(basic));
        c.Eq(LodStore.CurrentBlobFormatVersion, v5Basic[0], "default Serialize emits format 5");

        try
        {
            LodStore.ForceV4ForTest = true;
            byte[] forcedV4 = LodStore.Serialize(Fixtures.Snapshot(basic));
            c.Eq(LodStore.LegacyBlobFormatVersion, forcedV4[0], "v4 override emits format 4");
        }
        finally
        {
            LodStore.ForceV4ForTest = false;
        }

        var store = new LodStore(null!);

        // 1. Empty section (0 palette, 0 runs, 0 captured).
        var empty = new LodSection();
        byte[] emptyBlob = LodStore.Serialize(Fixtures.Snapshot(empty, codes: Array.Empty<string>()));
        c.Eq(LodStore.CurrentBlobFormatVersion, emptyBlob[0], "empty section serializes as format 5");
        LodSection? emptyBack = store.DeserializeForeign(emptyBlob, null);
        c.True(emptyBack != null && emptyBack.Palette.Count == 0 && emptyBack.Runs.Length == 0
            && emptyBack.CapturedColumns == 0, "empty section round-trips cleanly in format 5");

        // 2. Boundary palette sizes: 256 (1-byte palette ids) and 257 (2-byte palette ids),
        //    plus sparse empty columns, extreme heights, inverted run (yBottom > yTop),
        //    254 / 255 / 256 / 4096 runs in a column, variants, snow masks, and block light.
        foreach (int palSize in new[] { 256, 257 })
        {
            var sec = new LodSection();
            var codes = new string[palSize];
            for (int i = 0; i < palSize; i++)
            {
                sec.FindOrAddPaletteEntry(blockId: i + 1, color: unchecked((int)(0xFF000000u | (uint)(i * 997))),
                    flags: (byte)(i & 0x7F));
                codes[i] = i == 0 ? "" : $"game:block-{i}";
            }

            // Col 0: single run with max height 16383..0
            sec.SetColumn(0, new[] { LodSection.PackRun(palSize - 1, 16383, 0) });
            // Col 1: left empty to test prevFirstTop predictor across empty columns
            // Col 2: inverted run (yBottom > yTop) + zero-height run
            sec.SetColumn(2, new[]
            {
                LodSection.PackRun(0, 5, 16380),
                LodSection.PackRun(palSize - 1, 0, 0),
            });
            // Col 3: 254 runs (1-byte count boundary)
            sec.SetColumn(3, MakeColumnRuns(254, palSize));
            // Col 4: 255 runs (escape byte 255 + uint16 255 boundary)
            sec.SetColumn(4, MakeColumnRuns(255, palSize));
            // Col 5: 4096 runs (MaxRunsPerColumn)
            sec.SetColumn(5, MakeColumnRuns(LodStore.MaxRunsPerColumn, palSize));
            // Last col: normal run
            sec.SetColumn(Fixtures.Total - 1, new[] { LodSection.PackRun(palSize / 2, 120, 64) });

            sec.SetSnowStateObserved(0, true);
            sec.SetSnowCovered(0, true);
            sec.SetSnowStateObserved(Fixtures.Total - 1, true);
            sec.SetSnowCovered(Fixtures.Total - 1, false);

            var light = new ushort[Fixtures.Total];
            light[0] = 0x1234;
            light[42] = 0xBEEF;
            light[Fixtures.Total - 1] = 0xFFFF;
            sec.BlockLight = light;

            LodSaveSnapshot snap = Fixtures.Snapshot(sec, codes: codes);
            snap.PaletteVariants = new string?[palSize];
            snap.PaletteVariants[1] = "pinkapple:flowering";
            snap.PaletteVariants[palSize - 1] = "cherry:ripe";

            byte[] v5 = LodStore.Serialize(snap);
            c.Eq(LodStore.CurrentBlobFormatVersion, v5[0], $"palSize={palSize} serializes as v5");

            LodSection? back = store.DeserializeForeign(v5, null);
            AssertSectionMatchesSnapshot(c, snap, back, $"v5 round-trip palSize={palSize}");

            // TranscodeV5ToV4 must yield a valid v4 blob with identical decoded content.
            byte[]? v4 = LodStore.TranscodeV5ToV4(v5);
            c.True(v4 != null && v4.Length > 2 && v4[0] == LodStore.LegacyBlobFormatVersion,
                $"TranscodeV5ToV4 produces format-4 blob for palSize={palSize}");
            if (v4 != null)
            {
                LodSection? backFromV4 = store.DeserializeForeign(v4, null);
                AssertSectionMatchesSnapshot(c, snap, backFromV4, $"transcoded v4 palSize={palSize}");
            }
        }

        // 3. Out-of-range paletteId in a run falls back to v4 so nothing is lost.
        var badPalSec = new LodSection();
        badPalSec.FindOrAddPaletteEntry(blockId: 1, color: 0x00112233, flags: 0);
        badPalSec.SetColumn(0, new[] { LodSection.PackRun(5, 80, 60) });
        LodSaveSnapshot badPalSnap = Fixtures.Snapshot(badPalSec, codes: new[] { "game:rock-granite" });
        c.Eq(null, LodStore.SerializeV5(badPalSnap),
            "SerializeV5 declines a snapshot whose run references paletteId >= paletteCount");
        byte[] fallbackBlob = LodStore.Serialize(badPalSnap);
        c.Eq(LodStore.LegacyBlobFormatVersion, fallbackBlob[0],
            "Serialize falls back to format 4 when a run has an out-of-range paletteId");
        LodSection? fallbackBack = store.DeserializeForeign(fallbackBlob, null);
        c.True(fallbackBack != null && fallbackBack.Runs.Length == 1
            && LodSection.RunPaletteId(fallbackBack.Runs[0]) == 5,
            "the format-4 fallback preserves the out-of-range paletteId losslessly");

        // 4. TranscodeV5ToV4 rejects non-v5 inputs.
        c.Eq(null, LodStore.TranscodeV5ToV4(Array.Empty<byte>()), "TranscodeV5ToV4 rejects empty input");
        c.Eq(null, LodStore.TranscodeV5ToV4(LodStore.SerializeV4(Fixtures.Snapshot(basic))),
            "TranscodeV5ToV4 rejects format-4 input");

        // 5. Forward-compatible trailing bytes inside uncompressedLength are tolerated.
        byte[] v5WithTail = AppendBytesToV5Payload(v5Basic, new byte[] { 0x01, 0x02, 0x03, 0x04 });
        LodSection? backTail = store.DeserializeForeign(v5WithTail, null);
        c.True(backTail != null && backTail.CapturedColumns == Fixtures.Total,
            "v5 tolerates optional append-compatible trailing bytes inside uncompressedLength");

        // 6. Mixed v4 and v5 rows coexist in the same SQLite database, and a highly repetitive
        //    4096x128 section that exceeds v5's decompression-ratio limit falls back to v4 and
        //    reloads cleanly through LoadSection instead of being deleted on read.
        var rep = new LodSection();
        rep.FindOrAddPaletteEntry(blockId: 1, color: 0x00112233, flags: 0);
        rep.FindOrAddPaletteEntry(blockId: 2, color: 0x00445566, flags: 0);
        var repCol = new ulong[128];
        for (int i = 0; i < 128; i++)
            repCol[i] = LodSection.PackRun(i & 1, 256 - i * 2, 255 - i * 2);
        for (int col = 0; col < Fixtures.Total; col++)
            rep.SetColumn(col, repCol);
        LodSaveSnapshot repSnap = Fixtures.Snapshot(rep, codes: new[] { "game:rock-granite", "game:rock-basalt" });
        c.Eq(null, LodStore.SerializeV5(repSnap),
            "SerializeV5 declines a hyper-repetitive 4096x128 section whose ratio exceeds the reader limit");
        byte[] repBlob = LodStore.Serialize(repSnap);
        c.Eq(LodStore.LegacyBlobFormatVersion, repBlob[0],
            "Serialize falls back to format 4 when a section exceeds the v5 decompression-ratio limit");

        string dir = Path.Combine(Path.GetTempPath(), "vh-mixed-v4v5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string dbPath = Path.Combine(dir, "mixed.db");
            using var db = new LodStore(new CaptureLogger());
            c.True(db.Open(dbPath), "mixed v4/v5 store opens");
            LodSaveSnapshot snapA = Fixtures.Snapshot(basic, codes: new[] { "game:rock-granite" });
            db.SaveBlob(0, 0, 0, LodStore.SerializeV4(snapA), applyToParent: false);
            db.SaveBlob(0, 1, 0, LodStore.Serialize(snapA), applyToParent: false);
            db.SaveBlob(0, 2, 0, repBlob, applyToParent: false);

            LodSection? loadedV4 = db.LoadSection(0, 0, 0, null!, resolveBlockIds: false);
            LodSection? loadedV5 = db.LoadSection(0, 1, 0, null!, resolveBlockIds: false);
            LodSection? loadedRep = db.LoadSection(0, 2, 0, null!, resolveBlockIds: false);
            c.True(loadedV4 != null && loadedV5 != null, "both v4 and v5 rows load from the same SQLite DB");
            c.SeqEq(loadedV4!.Runs, loadedV5!.Runs, "v4 and v5 rows decode to identical runs");
            c.True(loadedRep != null && loadedRep.Runs.SequenceEqual(rep.Runs),
                "hyper-repetitive 4096x128 fallback row reloads cleanly through LoadSection without deletion");

            // 7. SaveBatch and LodStorageThread validate shared reader limits per section:
            //    unreadable snapshots neither overwrite a readable row nor abort valid siblings,
            //    and the storage worker only reports Succeeded=true for rows that actually committed.
            LodSaveSnapshot goodPrev = Fixtures.Snapshot(basic, codes: new[] { "game:rock-granite" });
            goodPrev.SX = 10;
            db.SaveBatch(new[] { goodPrev });

            LodSaveSnapshot badCode = Fixtures.Snapshot(basic, codes: new[] { new string('a', LodStore.MaxBlockCodeBytes + 1) });
            badCode.SX = 10; badCode.Revision = 101;
            LodSaveSnapshot badEmptyVar = Fixtures.Snapshot(basic, codes: new[] { "game:rock-granite" });
            badEmptyVar.SX = 11; badEmptyVar.Revision = 102;
            badEmptyVar.PaletteVariants = new string?[] { "" };
            LodSaveSnapshot badLongVar = Fixtures.Snapshot(basic, codes: new[] { "game:rock-granite" });
            badLongVar.SX = 12; badLongVar.Revision = 103;
            badLongVar.PaletteVariants = new string?[] { new string('v', LodStore.MaxVariantBytes + 1) };
            LodSaveSnapshot goodSibling = Fixtures.Snapshot(basic, codes: new[] { "game:rock-granite" });
            goodSibling.SX = 13; goodSibling.Revision = 104;

            using (var worker = new LodStorageThread(db))
            {
                c.True(worker.Enqueue(badCode), "badCode enqueues on storage worker");
                c.True(worker.Enqueue(badEmptyVar), "badEmptyVar enqueues on storage worker");
                c.True(worker.Enqueue(badLongVar), "badLongVar enqueues on storage worker");
                c.True(worker.Enqueue(goodSibling), "goodSibling enqueues on storage worker");
                worker.CommitPendingSaves();

                var acks = new Dictionary<long, LodSaveCompletion>();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (acks.Count < 4 && sw.ElapsedMilliseconds < 5000)
                {
                    while (worker.TryTakeSaveCompletion(out LodSaveCompletion comp))
                        acks[comp.Key] = comp;
                    if (acks.Count < 4) Thread.Sleep(1);
                }
                c.Eq(4, acks.Count, "storage worker publishes one completion per snapshot in the mixed batch");
                c.True(acks.TryGetValue(badCode.Key, out var ackBadCode) && !ackBadCode.Succeeded && !string.IsNullOrEmpty(ackBadCode.Error),
                    "skipped oversized-code snapshot is acknowledged as failed so its dirty revision is retained");
                c.True(acks.TryGetValue(badEmptyVar.Key, out var ackEmptyVar) && !ackEmptyVar.Succeeded && !string.IsNullOrEmpty(ackEmptyVar.Error),
                    "skipped empty-variant snapshot is acknowledged as failed");
                c.True(acks.TryGetValue(badLongVar.Key, out var ackLongVar) && !ackLongVar.Succeeded && !string.IsNullOrEmpty(ackLongVar.Error),
                    "skipped oversized-variant snapshot is acknowledged as failed");
                c.True(acks.TryGetValue(goodSibling.Key, out var ackGood) && ackGood.Succeeded && ackGood.Error == null && ackGood.Revision == 104,
                    "valid sibling in the mixed batch is acknowledged as durably saved");
                c.Eq(1, worker.SectionsWritten, "SectionsWritten counts only the committed sibling");
                c.Eq(3, worker.SaveErrors, "SaveErrors counts the three skipped unreadable snapshots");
            }

            LodSection? keptPrev = db.LoadSection(0, 10, 0, null!, resolveBlockIds: false);
            c.True(keptPrev != null && keptPrev.Runs.SequenceEqual(basic.Runs),
                "an invalid snapshot in SaveBatch does not overwrite a readable row on disk");
            c.Eq(null, db.LoadSection(0, 11, 0, null!, resolveBlockIds: false),
                "empty-variant snapshot is skipped rather than written unreadable");
            c.Eq(null, db.LoadSection(0, 12, 0, null!, resolveBlockIds: false),
                "oversized-variant snapshot is skipped rather than written unreadable");
            LodSection? savedSibling = db.LoadSection(0, 13, 0, null!, resolveBlockIds: false);
            c.True(savedSibling != null && savedSibling.Runs.SequenceEqual(basic.Runs),
                "valid siblings in the same SaveBatch still commit cleanly");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp dir */ }
        }
    }

    static ulong[] MakeColumnRuns(int count, int palSize)
    {
        var runs = new ulong[count];
        for (int i = 0; i < count; i++)
        {
            int yTop = Math.Min(16383, (count - i) * 3);
            int yBottom = Math.Max(0, yTop - 2);
            runs[i] = LodSection.PackRun(i % palSize, yTop, yBottom);
        }
        return runs;
    }

    static void AssertSectionMatchesSnapshot(Check c, LodSaveSnapshot expected, LodSection? actual, string label)
    {
        c.True(actual != null, $"{label}: deserialized non-null");
        if (actual == null) return;
        c.Eq(expected.PaletteCodes.Length, actual.Palette.Count, $"{label}: palette count");
        c.SeqEq(expected.PaletteCodes, actual.PendingPaletteCodes ?? Array.Empty<string>(), $"{label}: palette codes");
        for (int i = 0; i < expected.PaletteCodes.Length; i++)
        {
            c.Eq(expected.PaletteColors[i], actual.Palette[i].Color, $"{label}: color {i}");
            c.Eq(expected.PaletteFlags[i], actual.Palette[i].Flags, $"{label}: flags {i}");
            string? expectedVar = i < expected.PaletteVariants.Length ? expected.PaletteVariants[i] : null;
            c.Eq(expectedVar, actual.Palette[i].Variant, $"{label}: variant {i}");
        }
        c.SeqEq(expected.ColumnStart, actual.ColumnStart, $"{label}: column offsets");
        c.SeqEq(expected.Runs, actual.Runs, $"{label}: exact 64-bit runs");
        c.SeqEq(expected.Captured, actual.Captured, $"{label}: captured mask");
        c.SeqEq(expected.SnowStateObservedBits, actual.SnowStateObservedBits, $"{label}: snow observed");
        c.SeqEq(expected.SnowCoveredBits, actual.SnowCoveredBits, $"{label}: snow covered");
        if (expected.BlockLight == null)
            c.True(actual.BlockLight == null, $"{label}: null block light");
        else
            c.SeqEq(expected.BlockLight, actual.BlockLight ?? Array.Empty<ushort>(), $"{label}: block light");
    }

    static byte[] AppendBytesToV5Payload(byte[] v5Blob, byte[] extra)
    {
        uint origLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(v5Blob.AsSpan(1, 4));
        var combined = new byte[origLen + extra.Length];
        bool ok = LodZstdCodec.TryDecompressExact(v5Blob.AsSpan(5), combined.AsSpan(0, (int)origLen));
        if (!ok) throw new InvalidOperationException("failed to decompress v5 blob in test helper");
        extra.CopyTo(combined, (int)origLen);
        return LodZstdCodec.TryCompressV5Blob(combined)!;
    }

    static byte[] WrapV5Payload(byte[] payload, uint? headerLengthOverride = null)
    {
        byte[]? frame = LodZstdCodec.TryCompressRaw(payload);
        if (frame == null) throw new InvalidOperationException("TryCompressRaw failed in test helper");
        var blob = new byte[5 + frame.Length];
        blob[0] = LodStore.CurrentBlobFormatVersion;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(
            blob.AsSpan(1, 4), headerLengthOverride ?? (uint)payload.Length);
        frame.CopyTo(blob, 5);
        return blob;
    }

    static byte[] BuildMinimalV5Payload(Action<MemoryStream> writeAfterColumnCounts,
        int paletteCount = 1, Action<MemoryStream>? writeColumnCounts = null)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write((ushort)paletteCount);
        for (int i = 0; i < paletteCount; i++)
        {
            w.Write($"game:p{i}");
            w.Write(0x00112233);
            w.Write((byte)0);
        }
        w.Flush();
        if (writeColumnCounts != null)
        {
            writeColumnCounts(ms);
        }
        else
        {
            ms.Write(new byte[Fixtures.Total]);
        }
        writeAfterColumnCounts(ms);
        return ms.ToArray();
    }

    static void FormatV5HostileBlobsAreRejected(Check c)
    {
        var store = new LodStore(null!);
        LodSection basic = Fixtures.SolidSection();
        byte[] validV5 = LodStore.Serialize(Fixtures.Snapshot(basic));

        // 1. Header / frame-level hostility
        c.Eq(null, store.DeserializeForeign(new byte[] { 5, 1, 0, 0 }, null), "v5 header < 5 bytes rejected");
        c.Eq(null, store.DeserializeForeign(new byte[] { 5, 0, 0, 0, 0, 0x28, 0xB5, 0x2F, 0xFD }, null),
            "v5 header claiming 0 bytes rejected");

        byte[] overCap = (byte[])validV5.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(
            overCap.AsSpan(1, 4), (uint)(LodStore.MaxUnpackedSectionBytes + 1));
        c.Eq(null, store.DeserializeForeign(overCap, null), "v5 header > 64 MiB rejected");

        // Forged 64 MiB header over a tiny frame must reject BEFORE allocating a 64 MiB buffer.
        byte[] forged64M = WrapV5Payload(new byte[32], headerLengthOverride: (uint)LodStore.MaxUnpackedSectionBytes);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        c.Eq(null, store.DeserializeForeign(forged64M, null), "v5 header != Zstd frame size rejected");
        c.True(GC.GetAllocatedBytesForCurrentThread() - allocBefore < 64 * 1024,
            "forged 64 MiB header allocates nothing before rejecting on frame content size mismatch");

        // Skippable frame (magic 0x184D2A50, size 4, 4 payload bytes)
        byte[] skippable = new byte[] { 5, 4, 0, 0, 0, 0x50, 0x2A, 0x4D, 0x18, 4, 0, 0, 0, 1, 2, 3, 4 };
        c.Eq(null, store.DeserializeForeign(skippable, null), "v5 skippable Zstd frame rejected");

        // Multi-frame Zstd blob (two frames concatenated summing to header length)
        byte[] frameA = LodZstdCodec.TryCompressRaw(new byte[32])!;
        byte[] frameB = LodZstdCodec.TryCompressRaw(new byte[32])!;
        byte[] multiSum = new byte[5 + frameA.Length + frameB.Length];
        multiSum[0] = 5;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(multiSum.AsSpan(1, 4), 64u);
        frameA.CopyTo(multiSum, 5);
        frameB.CopyTo(multiSum, 5 + frameA.Length);
        c.Eq(null, store.DeserializeForeign(multiSum, null), "v5 multi-frame (sum == header) rejected");

        // Multi-frame Zstd blob (frame 1 == header, extra non-empty frame 2 appended)
        byte[] multiExtra = new byte[validV5.Length + frameB.Length];
        validV5.CopyTo(multiExtra, 0);
        frameB.CopyTo(multiExtra, validV5.Length);
        c.Eq(null, store.DeserializeForeign(multiExtra, null), "v5 multi-frame with trailing frame rejected");

        // Appended skippable frame after a valid Zstd frame (ChatGPT Round-1 catch)
        byte[] skippableTail = new byte[] { 0x50, 0x2A, 0x4D, 0x18, 4, 0, 0, 0, 1, 2, 3, 4 };
        byte[] withSkippableTail = new byte[validV5.Length + skippableTail.Length];
        validV5.CopyTo(withSkippableTail, 0);
        skippableTail.CopyTo(withSkippableTail, validV5.Length);
        c.Eq(null, store.DeserializeForeign(withSkippableTail, null),
            "v5 valid frame with appended skippable frame rejected");

        // Appended empty 0-byte Zstd frame after a valid Zstd frame
        byte[] emptyFrame = LodZstdCodec.TryCompressRaw(ReadOnlySpan<byte>.Empty)!;
        byte[] withEmptyFrameTail = new byte[validV5.Length + emptyFrame.Length];
        validV5.CopyTo(withEmptyFrameTail, 0);
        emptyFrame.CopyTo(withEmptyFrameTail, validV5.Length);
        c.Eq(null, store.DeserializeForeign(withEmptyFrameTail, null),
            "v5 valid frame with appended empty Zstd frame rejected");

        // Single trailing garbage byte after a valid Zstd frame
        byte[] withGarbageTail = new byte[validV5.Length + 1];
        validV5.CopyTo(withGarbageTail, 0);
        withGarbageTail[^1] = 0x42;
        c.Eq(null, store.DeserializeForeign(withGarbageTail, null),
            "v5 valid frame with trailing garbage byte rejected");

        // Real Zstd zero-bomb (tiny compressed frame declaring 64 MiB of zeros) must reject BEFORE allocating.
        byte[] zeroBombPayload = new byte[LodStore.MaxUnpackedSectionBytes];
        byte[] zeroBombBlob = WrapV5Payload(zeroBombPayload);
        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        c.Eq(null, store.DeserializeForeign(zeroBombBlob, null),
            "v5 real Zstd 64 MiB zero-bomb rejected");
        c.True(GC.GetAllocatedBytesForCurrentThread() - allocBefore < 64 * 1024,
            "v5 real Zstd 64 MiB zero-bomb allocates nothing before rejecting on ratio ceiling");

        // Trailing forward-compatible padding past MaxToleratedTrailingBytes (4 KiB) is rejected
        byte[] overPadded = AppendBytesToV5Payload(validV5, new byte[LodStore.MaxToleratedTrailingBytes + 1]);
        c.Eq(null, store.DeserializeForeign(overPadded, null),
            "v5 payload with > 4 KiB trailing padding rejected");

        // Truncated Zstd frame
        c.Eq(null, store.DeserializeForeign(validV5[..^4], null), "v5 truncated Zstd frame rejected");

        // 2. Payload-level hostility: 16.7M claimed runs must reject before allocating ulong[16.7M]
        byte[] bomb16M = WrapV5Payload(BuildMinimalV5Payload(
            writeColumnCounts: ms =>
            {
                using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
                for (int i = 0; i < Fixtures.Total; i++)
                {
                    w.Write((byte)255);
                    w.Write((ushort)LodStore.MaxRunsPerColumn);
                }
            },
            writeAfterColumnCounts: ms => ms.Write(new byte[32])));
        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        c.Eq(null, store.DeserializeForeign(bomb16M, null), "v5 16.7M run-count bomb rejected");
        c.True(GC.GetAllocatedBytesForCurrentThread() - allocBefore < 4L * 1024 * 1024,
            "v5 16.7M run-count bomb rejected without allocating run array");

        // Non-canonical column count escape (255 followed by 10 < 255)
        byte[] nonCanonCount = WrapV5Payload(BuildMinimalV5Payload(
            writeColumnCounts: ms =>
            {
                ms.WriteByte(255);
                ms.WriteByte(10);
                ms.WriteByte(0);
                ms.Write(new byte[Fixtures.Total - 1]);
            },
            writeAfterColumnCounts: ms => ms.Write(new byte[4 + 512 * 3 + 4])));
        c.Eq(null, store.DeserializeForeign(nonCanonCount, null), "v5 non-canonical column count escape rejected");

        // runTotal > 0 with paletteCount == 0
        byte[] noPalette = WrapV5Payload(BuildMinimalV5Payload(
            paletteCount: 0,
            writeColumnCounts: ms =>
            {
                ms.WriteByte(1);
                ms.Write(new byte[Fixtures.Total - 1]);
            },
            writeAfterColumnCounts: ms =>
            {
                ms.WriteByte(0); // palId
                ms.Write(new byte[] { 1, 0, 0, 0 }); // topDeltaBytes=1
                ms.WriteByte(0); // topDelta
                ms.WriteByte(0); // thickness
                ms.Write(new byte[512 * 3 + 4]);
            }));
        c.Eq(null, store.DeserializeForeign(noPalette, null), "v5 runs with empty palette rejected");

        // Helper for 1-run payloads with custom palId, topDelta bytes, thickness bytes, and tail
        byte[] OneRunV5(byte palId, byte[] topBytes, byte[] thickBytes, Action<MemoryStream>? writeTail = null) =>
            WrapV5Payload(BuildMinimalV5Payload(
                paletteCount: 1,
                writeColumnCounts: ms =>
                {
                    ms.WriteByte(1);
                    ms.Write(new byte[Fixtures.Total - 1]);
                },
                writeAfterColumnCounts: ms =>
                {
                    ms.WriteByte(palId);
                    Span<byte> len4 = stackalloc byte[4];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(len4, (uint)topBytes.Length);
                    ms.Write(len4);
                    ms.Write(topBytes);
                    ms.Write(thickBytes);
                    ms.Write(new byte[512 * 3]); // bitmasks
                    if (writeTail != null) writeTail(ms);
                    else ms.Write(new byte[4]); // 0 variants, 0 lit
                }));

        // Sanity check that the helper produces a valid v5 blob when given clean values
        c.True(store.DeserializeForeign(OneRunV5(0, new byte[] { 20 }, new byte[] { 10 }), null) != null,
            "OneRunV5 helper produces a valid baseline v5 blob");

        // Out-of-range paletteId (1 when paletteCount == 1)
        c.Eq(null, store.DeserializeForeign(OneRunV5(1, new byte[] { 20 }, new byte[] { 10 }), null),
            "v5 out-of-range paletteId rejected");

        // 4-byte varint in topDelta and thickness
        c.Eq(null, store.DeserializeForeign(OneRunV5(0, new byte[] { 0x80, 0x80, 0x80, 0x01 }, new byte[] { 10 }), null),
            "v5 4-byte varint in topDelta rejected");
        c.Eq(null, store.DeserializeForeign(OneRunV5(0, new byte[] { 20 }, new byte[] { 0x80, 0x80, 0x80, 0x01 }), null),
            "v5 4-byte varint in thickness rejected");

        // Non-canonical overlong varint (0x80, 0x00) in topDelta and thickness
        c.Eq(null, store.DeserializeForeign(OneRunV5(0, new byte[] { 0x80, 0x00 }, new byte[] { 10 }), null),
            "v5 non-canonical overlong varint in topDelta rejected");
        c.Eq(null, store.DeserializeForeign(OneRunV5(0, new byte[] { 20 }, new byte[] { 0x80, 0x00 }), null),
            "v5 non-canonical overlong varint in thickness rejected");

        // Extra unconsumed byte inside topDeltaSpan
        c.Eq(null, store.DeserializeForeign(OneRunV5(0, new byte[] { 20, 0 }, new byte[] { 10 }), null),
            "v5 unconsumed bytes in topDelta stream rejected");

        // Height out of range: yTop = -1 (zigzag 1) and yTop = 16384 (zigzag 32768 = 0x80, 0x80, 0x02)
        c.Eq(null, store.DeserializeForeign(OneRunV5(0, new byte[] { 1 }, new byte[] { 0 }), null),
            "v5 negative yTop rejected");
        c.Eq(null, store.DeserializeForeign(OneRunV5(0, new byte[] { 0x80, 0x80, 0x02 }, new byte[] { 0 }), null),
            "v5 yTop > 16383 rejected");

        // yBottom out of range: yTop = 0, thickness = 1 (zigzag 2) => yBottom = -1
        c.Eq(null, store.DeserializeForeign(OneRunV5(0, new byte[] { 0 }, new byte[] { 2 }), null),
            "v5 negative yBottom rejected");

        // Duplicate variant index and out-of-range variant index
        byte[] dupVariant = WrapV5Payload(BuildMinimalV5Payload(
            paletteCount: 2,
            writeAfterColumnCounts: ms =>
            {
                using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
                w.Write(0u); // topDeltaBytes = 0
                w.Write(new byte[512 * 3]);
                w.Write((ushort)2); // 2 variants, both on index 0
                w.Write((ushort)0); w.Write("a:b");
                w.Write((ushort)0); w.Write("c:d");
                w.Write((ushort)0); // 0 lit
            }));
        c.Eq(null, store.DeserializeForeign(dupVariant, null), "v5 duplicate variant index rejected");

        byte[] badVariantIndex = WrapV5Payload(BuildMinimalV5Payload(
            paletteCount: 1,
            writeAfterColumnCounts: ms =>
            {
                using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
                w.Write(0u);
                w.Write(new byte[512 * 3]);
                w.Write((ushort)1);
                w.Write((ushort)1); w.Write("a:b"); // index 1 >= paletteCount 1
                w.Write((ushort)0);
            }));
        c.Eq(null, store.DeserializeForeign(badVariantIndex, null), "v5 out-of-range variant index rejected");

        // Duplicate block-light column and out-of-range block-light column
        byte[] dupLit = WrapV5Payload(BuildMinimalV5Payload(
            paletteCount: 1,
            writeAfterColumnCounts: ms =>
            {
                using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
                w.Write(0u);
                w.Write(new byte[512 * 3]);
                w.Write((ushort)0); // 0 variants
                w.Write((ushort)2);
                w.Write((ushort)5); w.Write((ushort)100);
                w.Write((ushort)5); w.Write((ushort)200);
            }));
        c.Eq(null, store.DeserializeForeign(dupLit, null), "v5 duplicate block-light column rejected");

        byte[] badLitCol = WrapV5Payload(BuildMinimalV5Payload(
            paletteCount: 1,
            writeAfterColumnCounts: ms =>
            {
                using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
                w.Write(0u);
                w.Write(new byte[512 * 3]);
                w.Write((ushort)0);
                w.Write((ushort)1);
                w.Write((ushort)Fixtures.Total); w.Write((ushort)100);
            }));
        c.Eq(null, store.DeserializeForeign(badLitCol, null), "v5 out-of-range block-light column rejected");

        // Declared topDeltaBytes leaving insufficient bytes for thickness + fixed tail rejects before run alloc
        byte[] oversizedTopLen = WrapV5Payload(BuildMinimalV5Payload(
            paletteCount: 1,
            writeColumnCounts: ms =>
            {
                ms.WriteByte(10);
                ms.Write(new byte[Fixtures.Total - 1]);
            },
            writeAfterColumnCounts: ms =>
            {
                ms.Write(new byte[10]); // paletteIds
                Span<byte> len4 = stackalloc byte[4];
                // Claim topDeltaBytes consumes almost everything, leaving fewer bytes than thickness + fixed tail
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(len4, 1540u);
                ms.Write(len4);
                ms.Write(new byte[1550]);
            }));
        c.Eq(null, store.DeserializeForeign(oversizedTopLen, null),
            "v5 topDeltaBytes leaving insufficient bytes for thickness and tail rejected");

        // Malformed UTF-8 in palette code and variant must be rejected (never expanded into U+FFFD)
        byte[] badUtf8Code = WrapV5Payload(new Func<byte[]>(() =>
        {
            using var ms = new MemoryStream();
            ms.Write(new byte[] { 1, 0 }); // paletteCount = 1
            ms.WriteByte(2); // codeBytes = 2
            ms.Write(new byte[] { 0xFF, 0xFE }); // invalid UTF-8
            ms.Write(new byte[5]); // color + flags
            ms.Write(new byte[Fixtures.Total]);
            ms.Write(new byte[4 + 512 * 3 + 4]);
            return ms.ToArray();
        })());
        c.Eq(null, store.DeserializeForeign(badUtf8Code, null), "v5 invalid UTF-8 in palette code rejected");

        byte[] badUtf8Variant = WrapV5Payload(BuildMinimalV5Payload(
            paletteCount: 1,
            writeAfterColumnCounts: ms =>
            {
                ms.Write(new byte[4 + 512 * 3]); // topDeltaBytes=0 + bitmasks
                ms.Write(new byte[] { 1, 0 }); // variantCount = 1
                ms.Write(new byte[] { 0, 0 }); // index = 0
                ms.WriteByte(2); // len = 2
                ms.Write(new byte[] { 0xFF, 0xFE }); // invalid UTF-8
                ms.Write(new byte[] { 0, 0 }); // litCount = 0
            }));
        c.Eq(null, store.DeserializeForeign(badUtf8Variant, null), "v5 invalid UTF-8 in palette variant rejected");

        // SerializeV4 refuses > ushort.MaxValue palette entries rather than silently wrapping to 0
        var hugePalSnap = new LodSaveSnapshot
        {
            PaletteCodes = new string[ushort.MaxValue + 1],
            PaletteColors = new int[ushort.MaxValue + 1],
            PaletteFlags = new byte[ushort.MaxValue + 1],
        };
        c.Throws<InvalidOperationException>(() => LodStore.SerializeV4(hugePalSnap),
            "SerializeV4 refuses > 65535 palette entries instead of truncating count to 0");
    }

    static void CodecUnavailablePreservesRowsAndFallsBackToV4(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-zstd-unavail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string dbPath = Path.Combine(dir, "cache.db");
            var logger = new CaptureLogger();
            LodSection sec = Fixtures.SolidSection();
            LodSaveSnapshot snap = Fixtures.Snapshot(sec, codes: new[] { "game:rock-granite" });
            byte[] v5Blob = LodStore.Serialize(snap);
            c.Eq(LodStore.CurrentBlobFormatVersion, v5Blob[0], "baseline row is format 5");

            using (var store = new LodStore(logger))
            {
                c.True(store.Open(dbPath), "store opens for unavailable-codec test");
                store.SaveBlob(0, 0, 0, v5Blob, applyToParent: false);
            }

            try
            {
                LodZstdCodec.ForceUnavailableForTest = true;

                c.False(LodZstdCodec.Available, "ForceUnavailableForTest disables native Zstd");
                c.Eq((int)LodStore.LegacyBlobFormatVersion, LodStore.SupportedMaxBlobFormat,
                    "SupportedMaxBlobFormat advertises 4 when native Zstd is unavailable");

                byte[] fallbackWrite = LodStore.Serialize(snap);
                c.Eq(LodStore.LegacyBlobFormatVersion, fallbackWrite[0],
                    "Serialize falls back cleanly to format 4 when native Zstd is unavailable");

                // LoadSection must skip v5 rows WITHOUT deleting them from SQLite.
                using (var store = new LodStore(logger))
                {
                    c.True(store.Open(dbPath), "store reopens with codec unavailable");
                    c.Eq(null, store.LoadSection(0, 0, 0, null!, resolveBlockIds: false),
                        "LoadSection returns null for v5 row when codec is unavailable");
                }

                // Server reader attempting to transcode v5 for a legacy client marks ReadFailed (not TerminalRefusal).
                using (var reader = new LodAssistBlobReader(dbPath, logger, trackAllocations: false))
                {
                    long key = LodWorld.SectionKey(0, 0, 0);
                    c.True(reader.TryEnqueue(new LodAssistBlobReadRequest(
                        "legacy-player", 1, key, 100, LodStore.LegacyBlobFormatVersion)),
                        "legacy read enqueues while codec is unavailable");
                    LodAssistBlobReadResult res = WaitForAssistReadResults(reader, 1)[0];
                    c.Eq(0, res.Blob.Length, "unavailable codec returns empty blob");
                    c.True(res.ReadFailed, "unavailable codec sets ReadFailed rather than pretending corruption");
                    c.False(res.TerminalRefusal, "unavailable codec does not set TerminalRefusal");
                }
            }
            finally
            {
                LodZstdCodec.ForceUnavailableForTest = false;
            }

            // Re-enabling the codec proves the cached v5 row was preserved intact in SQLite.
            using (var verifyStore = new LodStore(logger))
            {
                c.True(verifyStore.Open(dbPath), "store reopens after codec recovery");
                LodSection? recovered = verifyStore.LoadSection(0, 0, 0, null!, resolveBlockIds: false);
                c.True(recovered != null && recovered.Runs.SequenceEqual(sec.Runs),
                    "existing v5 row survived codec unavailability without being deleted");

                // Post-probe native context allocation failure (ZSTD_createDCtx returning null)
                // must also preserve the valid v5 row and produce a retryable assist reply.
                try
                {
                    LodZstdCodec.ForceNativeContextAllocFailureForTest = true;
                    c.True(LodZstdCodec.Available, "post-probe native alloc fault leaves Available=true");
                    c.Eq(null, verifyStore.LoadSection(0, 0, 0, null!, resolveBlockIds: false),
                        "LoadSection returns null on post-probe native context alloc failure");

                    using var faultReader = new LodAssistBlobReader(dbPath, logger, trackAllocations: false);
                    long key = LodWorld.SectionKey(0, 0, 0);
                    c.True(faultReader.TryEnqueue(new LodAssistBlobReadRequest(
                        "legacy-player", 2, key, 200, LodStore.LegacyBlobFormatVersion)),
                        "legacy read enqueues under post-probe native context alloc fault");
                    LodAssistBlobReadResult faultRes = WaitForAssistReadResults(faultReader, 1)[0];
                    c.Eq(0, faultRes.Blob.Length, "native context alloc fault returns empty blob");
                    c.True(faultRes.ReadFailed, "native context alloc fault sets ReadFailed (retryable)");
                    c.False(faultRes.TerminalRefusal, "native context alloc fault never sets TerminalRefusal");
                }
                finally
                {
                    LodZstdCodec.ForceNativeContextAllocFailureForTest = false;
                }

                LodSection? stillIntact = verifyStore.LoadSection(0, 0, 0, null!, resolveBlockIds: false);
                c.True(stillIntact != null && stillIntact.Runs.SequenceEqual(sec.Runs),
                    "valid v5 row survived post-probe native context allocation failure without deletion");
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp dir */ }
        }
    }

    static void AssistBlobReaderTranscodesV5ForLegacyClients(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-assist-transcode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "server.db");
            var logger = new CaptureLogger();

            LodSection sec = Fixtures.SolidSection();
            sec.SetSnowStateObserved(3, true);
            sec.SetSnowCovered(3, true);
            var light = new ushort[Fixtures.Total];
            light[7] = 0x0505;
            sec.BlockLight = light;
            LodSaveSnapshot snap = Fixtures.Snapshot(sec, codes: new[] { "game:rock-granite" });
            snap.PaletteVariants = new string?[] { "pinkapple:flowering" };

            byte[] v5Blob = LodStore.Serialize(snap);
            byte[] v4Blob = LodStore.SerializeV4(snap);
            byte[] corruptV5 = new byte[] { LodStore.CurrentBlobFormatVersion, 16, 0, 0, 0, 0xDE, 0xAD, 0xBE, 0xEF };
            c.Eq(LodStore.CurrentBlobFormatVersion, v5Blob[0], "stored server row is format 5");

            long keyV5 = LodWorld.SectionKey(0, 1, 2);
            long keyV4 = LodWorld.SectionKey(0, 2, 2);
            long keyCorrupt = LodWorld.SectionKey(0, 3, 2);
            long savedVersion;

            using (var store = new LodStore(logger, versionSections: true))
            {
                c.True(store.Open(path), "versioned server store opens");
                store.SaveBlob(0, 1, 2, v5Blob, applyToParent: false);
                savedVersion = store.SectionVersion;
                store.SaveBlob(0, 2, 2, v4Blob, applyToParent: false);
                store.SaveBlob(0, 3, 2, corruptV5, applyToParent: false);
            }

            using var reader = new LodAssistBlobReader(path, logger, trackAllocations: true);

            // 1. Legacy 0.5.3 client (MaxBlobFormat = 4) receives transcoded v4 blob with version & byte accounting.
            c.True(reader.TryEnqueue(new LodAssistBlobReadRequest(
                "legacy-player", 1, keyV5, 100, LodStore.LegacyBlobFormatVersion)),
                "legacy read enqueues");
            WaitUntilResults(reader, 1, c);
            long pendingBeforeTake = reader.PendingResultBytes;
            c.True(reader.TryTakeResult(out LodAssistBlobReadResult legacyRes), "legacy result dequeues");
            c.Eq((long)legacyRes.Blob.Length, pendingBeforeTake,
                "PendingResultBytes accounts for the transcoded v4 byte length, not raw v5 length");
            c.Eq(0L, reader.PendingResultBytes, "PendingResultBytes returns to 0 after take");
            c.False(legacyRes.ReadFailed, "transcoded read does not set ReadFailed");
            c.False(legacyRes.TerminalRefusal, "valid transcode does not set TerminalRefusal");
            c.Eq(savedVersion, legacyRes.Version, "section version survives v5->v4 transcoding");
            c.True(legacyRes.Blob.Length > 2 && legacyRes.Blob[0] == LodStore.LegacyBlobFormatVersion,
                "legacy client receives a format-4 blob");
            AssertSectionMatchesSnapshot(c, snap, new LodStore(null!).DeserializeForeign(legacyRes.Blob, null),
                "legacy transcoded blob");

            // 2. Modern 0.5.4+ client (MaxBlobFormat = 5) receives raw v5 blob verbatim.
            c.True(reader.TryEnqueue(new LodAssistBlobReadRequest(
                "modern-player", 2, keyV5, 101, LodStore.CurrentBlobFormatVersion)),
                "modern read enqueues");
            LodAssistBlobReadResult modernRes = WaitForAssistReadResults(reader, 1)[0];
            c.Eq(savedVersion, modernRes.Version, "modern client receives matching section version");
            c.SeqEq(v5Blob, modernRes.Blob, "modern client receives raw v5 blob verbatim without transcoding");

            // 3. Legacy client reading an existing v4 row receives it verbatim.
            c.True(reader.TryEnqueue(new LodAssistBlobReadRequest(
                "legacy-player", 1, keyV4, 102, LodStore.LegacyBlobFormatVersion)),
                "legacy read of v4 row enqueues");
            LodAssistBlobReadResult v4Res = WaitForAssistReadResults(reader, 1)[0];
            c.SeqEq(v4Blob, v4Res.Blob, "existing v4 row passes through untouched");

            // 4. Legacy client hitting a corrupt v5 row gets a non-retryable terminal refusal (not an infinite retry loop).
            c.True(reader.TryEnqueue(new LodAssistBlobReadRequest(
                "legacy-player", 1, keyCorrupt, 103, LodStore.LegacyBlobFormatVersion)),
                "corrupt v5 read enqueues");
            LodAssistBlobReadResult corruptRes = WaitForAssistReadResults(reader, 1)[0];
            c.Eq(0, corruptRes.Blob.Length, "corrupt v5 row transcode fails to empty refusal blob");
            c.False(corruptRes.ReadFailed, "corrupt v5 row does not set ReadFailed");
            c.True(corruptRes.TerminalRefusal, "corrupt v5 row sets TerminalRefusal so client stops retrying");
            c.Eq(0L, reader.PendingResultBytes, "PendingResultBytes stays balanced after refusal");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp dir */ }
        }
    }

    static void WaitUntilResults(LodAssistBlobReader reader, int count, Check c)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 5000 && reader.PendingResults < count)
            Thread.Sleep(1);
        c.True(reader.PendingResults >= count, $"reader publishes {count} result(s) within 5 seconds");
    }

    static void ZstdScratchReuseIsBoundedOnOutliers(Check c)
    {
        LodZstdCodec.ClearThreadScratch();
        var store = new LodStore(null!);

        // Warm steady-state path with a normal section.
        LodSection normal = Fixtures.SolidSection();
        LodSaveSnapshot normalSnap = Fixtures.Snapshot(normal);
        byte[] v5Normal = LodStore.Serialize(normalSnap);
        c.True(store.DeserializeForeign(v5Normal, null) != null, "normal v5 section decodes");

        int steadyEncode = LodZstdCodec.EncodeScratchCapacityForCurrentThread;
        int steadyDecode = LodZstdCodec.DecodeScratchCapacityForCurrentThread;
        c.True(steadyEncode > 0 && steadyEncode <= LodZstdCodec.RetainScratchMaxBytes,
            $"steady-state encode scratch ({steadyEncode} B) stays within 256 KiB cap");
        c.True(steadyDecode > 0 && steadyDecode <= LodZstdCodec.RetainScratchMaxBytes,
            $"steady-state decode scratch ({steadyDecode} B) stays within 256 KiB cap");

        // Build an outlier section whose unpacked v5 payload exceeds RetainScratchMaxBytes (256 KiB):
        // 4096 columns * 32 runs = 131,072 runs => > 390 KiB unpacked payload.
        var big = new LodSection();
        for (int i = 0; i < 16; i++)
            big.FindOrAddPaletteEntry(blockId: i + 1, color: 0x00112233 + i, flags: 0);
        ulong[] colRuns = MakeColumnRuns(32, 16);
        for (int col = 0; col < Fixtures.Total; col++)
            big.SetColumn(col, colRuns);

        string[] bigCodes = Enumerable.Range(0, 16).Select(i => $"game:rock-{i}").ToArray();
        LodSaveSnapshot bigSnap = Fixtures.Snapshot(big, codes: bigCodes);
        byte[] v5Big = LodStore.Serialize(bigSnap);
        uint bigUnpacked = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(v5Big.AsSpan(1, 4));
        c.True(bigUnpacked > LodZstdCodec.RetainScratchMaxBytes,
            $"outlier section unpacked size ({bigUnpacked} B) exceeds 256 KiB retention ceiling");
        LodSection? bigBack = store.DeserializeForeign(v5Big, null);
        c.True(bigBack != null && bigBack.Runs.Length == Fixtures.Total * 32,
            "outlier v5 section round-trips cleanly");

        c.True(LodZstdCodec.EncodeScratchCapacityForCurrentThread <= LodZstdCodec.RetainScratchMaxBytes,
            "outlier encode never pins > 256 KiB in thread scratch");
        c.True(LodZstdCodec.CompressScratchCapacityForCurrentThread <= LodZstdCodec.RetainScratchMaxBytes,
            "outlier compress never pins > 256 KiB in thread scratch");
        c.True(LodZstdCodec.DecodeScratchCapacityForCurrentThread <= LodZstdCodec.RetainScratchMaxBytes,
            "outlier decode never pins > 256 KiB in thread scratch");
    }
}
