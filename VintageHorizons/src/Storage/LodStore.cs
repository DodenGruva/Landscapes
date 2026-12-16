using System.IO.Compression;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;

namespace VintageHorizons;

/// <summary>
/// One section row read without decoding (<see cref="LodStore.ReadSectionBlob"/>). The rowid and
/// open generation let a later corrupt-row delete prove it still targets the same row.
/// </summary>
internal readonly record struct LodSectionBlobRead(bool Found, byte[]? Blob, long Rowid, long OpenGeneration);

/// <summary>
/// Per-world SQLite cache for LOD sections, built on the game's own SQLiteDBConnection
/// (bundled Microsoft.Data.Sqlite - no external dependencies). One row per
/// (detail level, section). Palettes store block CODES, not ids - ids are savegame-
/// local and can shift across game/mod updates (DH's lesson). The ApplyToParent flag
/// persists the mip-propagation queue so pyramid consistency survives crashes.
/// </summary>
public class LodStore : SQLiteDBConnection
{
    internal const byte LegacyBlobFormatVersion = 4;
    internal const byte CurrentBlobFormatVersion = 5;
    internal const int V5HeaderBytes = 1 + sizeof(uint);
    const int MaxRunHeight = 0x3FFF;
    internal const int MaxToleratedTrailingBytes = 4096;
    const long MaxDecompressionRatio = 2048;
    const long DecompressionRatioAllowanceBytes = 512 * 1024;

    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static readonly bool ForceV4FromEnv =
        string.Equals(Environment.GetEnvironmentVariable("VINTAGEHORIZONS_BLOB_FORMAT"), "4",
            StringComparison.Ordinal);

    /// <summary>Optional test override to force format-4 writes without mutating process env.</summary>
    internal static bool ForceV4ForTest;

    /// <summary>Highest blob format this runtime can decode (5 when native Zstd is available, else 4).</summary>
    internal static int SupportedMaxBlobFormat =>
        LodZstdCodec.Available ? CurrentBlobFormatVersion : LegacyBlobFormatVersion;

    static bool ShouldWriteV4() => ForceV4FromEnv || ForceV4ForTest || !LodZstdCodec.Available;

    /// <summary>Bump when stored data SEMANTICS change; old rows are purged.</summary>
    const string SchemaVersion = "6"; // v6: palette colors are now UNTINTED + tint-class flags (v5: 1-block leaves)

    /// <summary>
    /// Bump when the MEANING of a stored column fingerprint changes; old claims are dropped.
    ///
    /// Separate from <see cref="SchemaVersion"/> because it says nothing about the sections:
    /// a fingerprint rule change makes the sweep examine columns it would have skipped, while
    /// every captured section stays exactly as valid as it was. Bumping the schema for it
    /// would throw away the cache for no reason.
    /// </summary>
    const string FingerprintRule = "2"; // v2: landscape-only rows (v1: whole stored chunk rows)

    public override string DBTypeCode => "vintagehorizons lod cache";

    SqliteCommand? upsertCmd;
    SqliteCommand? sectionVersionCmd;
    bool closed;
    long openGeneration;

    /// <summary>
    /// Whether every row this store writes carries a section version (the terrain-change plan's
    /// Phase B). Server caches only: a client holds its own captures, which no one asks about by
    /// version, and adding the column and its index there would cost a one-time index build and
    /// a second index write per save for nothing.
    /// </summary>
    readonly bool versionSections;

    /// <summary>
    /// The newest version any committed row carries, or the baseline 1 on a cache whose rows all
    /// predate versions (they read as version 0). Guarded by the transaction lock, and written to
    /// Meta in the same transaction as the rows it numbers, so a reader that sees the counter
    /// also sees every row at or below it.
    /// </summary>
    long sectionVersion;

    /// <summary>
    /// <see cref="sectionVersion"/> as of the last commit, published without the lock so the game
    /// thread can read it without waiting behind a checkpoint's transaction.
    /// </summary>
    long committedSectionVersion;

    /// <summary>
    /// This cache's identity, minted when it is first versioned and again whenever its rows can
    /// no longer be trusted to carry versions in order: a format purge, or a write by a build that
    /// did not stamp them. A client whose record names another generation re-checks from zero.
    /// Empty on a store that does not version its sections.
    /// </summary>
    public string SectionGeneration { get; private set; } = "";

    /// <summary>
    /// The newest committed section version; every row at or below it is durable. Zero on a store
    /// that does not version. Any thread, lock-free.
    /// </summary>
    public long SectionVersion => Volatile.Read(ref committedSectionVersion);

    public LodStore(ILogger logger, bool versionSections = false) : base(logger)
    {
        this.versionSections = versionSections;
    }

    public bool Open(string filePath)
    {
        string error = "";
        bool ok = OpenOrCreate(filePath, ref error, true, true, false);
        if (ok)
        {
            lock (transactionLock)
            {
                Volatile.Write(ref closed, false);
                Volatile.Write(ref openGeneration, openGeneration + 1);
            }
        }
        else logger.Error("[Landscapes] Could not open LOD cache {0}: {1}", filePath, error);
        return ok;
    }

    protected override void CreateTablesIfNotExists(SqliteConnection sqliteConn)
    {
        using (var cmd = sqliteConn.CreateCommand())
        {
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS Meta (Key TEXT PRIMARY KEY, Value TEXT);
                CREATE TABLE IF NOT EXISTS Section (
                    Detail INTEGER NOT NULL,
                    SX INTEGER NOT NULL,
                    SZ INTEGER NOT NULL,
                    Data BLOB NOT NULL,
                    ApplyToParent INTEGER NOT NULL DEFAULT 0,
                    ModifiedMs INTEGER NOT NULL,
                    PRIMARY KEY (Detail, SX, SZ)
                );
                CREATE INDEX IF NOT EXISTS SectionKeys ON Section (Detail, SX, SZ, ApplyToParent);
                CREATE TABLE IF NOT EXISTS SiblingMerge (
                    Detail INTEGER NOT NULL,
                    SX INTEGER NOT NULL,
                    SZ INTEGER NOT NULL,
                    SourceRowid INTEGER NOT NULL,
                    PRIMARY KEY (Detail, SX, SZ)
                );
                CREATE TABLE IF NOT EXISTS ColumnFingerprint (
                    CX INTEGER NOT NULL,
                    CZ INTEGER NOT NULL,
                    Fingerprint INTEGER NOT NULL,
                    Rows INTEGER NOT NULL,
                    ModifiedMs INTEGER NOT NULL,
                    PRIMARY KEY (CX, CZ)
                );
                CREATE TABLE IF NOT EXISTS Climate (
                    PX INTEGER NOT NULL,
                    PZ INTEGER NOT NULL,
                    Data BLOB NOT NULL,
                    ModifiedMs INTEGER NOT NULL,
                    PRIMARY KEY (PX, PZ)
                );
                CREATE TABLE IF NOT EXISTS AssistOwed (
                    Detail INTEGER NOT NULL,
                    SX INTEGER NOT NULL,
                    SZ INTEGER NOT NULL,
                    Version INTEGER NOT NULL,
                    PRIMARY KEY (Detail, SX, SZ)
                );
                CREATE TABLE IF NOT EXISTS SeenDay (
                    Detail INTEGER NOT NULL,
                    SX INTEGER NOT NULL,
                    SZ INTEGER NOT NULL,
                    Quadrant INTEGER NOT NULL,
                    Look TEXT NOT NULL,
                    Day REAL NOT NULL,
                    Runs BLOB NOT NULL,
                    PRIMARY KEY (Detail, SX, SZ, Quadrant, Look)
                );
                DROP TABLE IF EXISTS Region;
                DROP TABLE IF EXISTS Region2;";
            cmd.ExecuteNonQuery();
        }

        PurgeOutdatedData(sqliteConn);
        PurgeOutdatedFingerprints(sqliteConn);
        if (versionSections) EnsureSectionVersions(sqliteConn);
    }

    /// <summary>
    /// Give the Section table its version column, the index that answers "what changed since",
    /// and this cache's generation (the terrain-change plan's section 4.2).
    ///
    /// The column is added in place rather than by a schema bump, for the reason the fingerprint
    /// table was: a bump wipes the cache. Rows written before it read as version 0, below every
    /// version this store assigns, so a client that has never caught up asks for them and one that
    /// has does not.
    ///
    /// A build that predates versions writes rows at version 0 too, and nothing it does could
    /// otherwise be told apart from a row that was always there: a client already past 0 would
    /// never hear of the change. The trigger marks any such write, which costs that older build one
    /// tiny Meta write per row and this one nothing, and the next open here re-mints the generation
    /// so every client re-checks. SQLite runs the trigger for any writer, which is the point.
    /// </summary>
    void EnsureSectionVersions(SqliteConnection conn)
    {
        bool hasColumn;
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Section') WHERE name='Version'";
            hasColumn = (long)(check.ExecuteScalar() ?? 0L) > 0;
        }

        if (!hasColumn)
        {
            long rows;
            using (var count = conn.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM Section";
                rows = (long)(count.ExecuteScalar() ?? 0L);
            }
            // Building the index reads every row once, so a large cache opens a little slower
            // this one time. Said out loud so a slow first start has an explanation in the log.
            if (rows > 0)
            {
                logger.Notification(
                    "[Landscapes] Adding section versions to this server cache ({0} sections, "
                    + "one time only). Clients can then be told exactly what changed while they were away.",
                    rows);
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                (hasColumn ? "" : "ALTER TABLE Section ADD COLUMN Version INTEGER NOT NULL DEFAULT 0; ")
                // Level first: every question asked of versions is about one level, and a planner
                // offered SectionKeys' equality on Detail takes it over a bare range on Version -
                // then reads each row's version from the row itself, which sits after the blob.
                + "CREATE INDEX IF NOT EXISTS SectionVersions ON Section (Detail, Version, SX, SZ); "
                + "CREATE TRIGGER IF NOT EXISTS SectionLegacyWrite AFTER INSERT ON Section "
                + "WHEN NEW.Version = 0 BEGIN "
                + "INSERT OR REPLACE INTO Meta (Key, Value) VALUES ('LegacyWrite', '1'); END;";
            cmd.ExecuteNonQuery();
        }

        string? generation = ReadMeta(conn, "SectionGeneration");
        bool legacyWrite = ReadMeta(conn, "LegacyWrite") == "1";
        long stored = ParseMetaLong(ReadMeta(conn, "SectionVersion")) ?? 0;
        long highest;
        using (var max = conn.CreateCommand())
        {
            // Through the index, never the table: a row's version is stored after its blob, so
            // reading it from the table reads the blob's overflow pages too.
            max.CommandText = "SELECT COALESCE(MAX(Version), 0) FROM Section INDEXED BY SectionVersions";
            highest = (long)(max.ExecuteScalar() ?? 0L);
        }
        sectionVersion = Math.Max(1, Math.Max(stored, highest));

        if (legacyWrite && !string.IsNullOrEmpty(generation))
        {
            logger.Notification(
                "[Landscapes] An older build wrote to this server cache without section versions, "
                + "so no client can trust its record of what changed. Every client re-checks the "
                + "sections it holds against this cache the next time it joins.");
        }
        if (string.IsNullOrEmpty(generation) || legacyWrite)
            generation = Guid.NewGuid().ToString("N");

        using (var write = conn.CreateCommand())
        {
            write.CommandText =
                "INSERT OR REPLACE INTO Meta (Key, Value) VALUES ('SectionGeneration', @generation); "
                + "INSERT OR REPLACE INTO Meta (Key, Value) VALUES ('SectionVersion', @version); "
                + "DELETE FROM Meta WHERE Key='LegacyWrite';";
            write.Parameters.AddWithValue("@generation", generation);
            write.Parameters.AddWithValue("@version",
                sectionVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
            write.ExecuteNonQuery();
        }
        SectionGeneration = generation;
        Volatile.Write(ref committedSectionVersion, sectionVersion);
    }

    static string? ReadMeta(SqliteConnection conn, string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM Meta WHERE Key=@key";
        cmd.Parameters.AddWithValue("@key", key);
        return cmd.ExecuteScalar() as string;
    }

    static long? ParseMetaLong(string? value) =>
        long.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out long parsed) ? parsed : null;

    /// <summary>
    /// Drops every stored column fingerprint when the rule that produced them changed.
    ///
    /// A fingerprint is a claim that this cache holds what the savegame held at a particular
    /// moment, expressed as one number. Change what that number covers and the old ones no
    /// longer answer any question: they cannot match, so they would report every column as
    /// changed - the safe direction, but silently and forever, since nothing rewrites a
    /// fingerprint except a capture. Dropping them says it once and recovers in one pass.
    /// </summary>
    void PurgeOutdatedFingerprints(SqliteConnection sqliteConn)
    {
        string? existing;
        using (var check = sqliteConn.CreateCommand())
        {
            check.CommandText = "SELECT Value FROM Meta WHERE Key='FingerprintRule'";
            existing = check.ExecuteScalar() as string;
        }
        if (existing == FingerprintRule) return;

        // Counted before the delete and announced whenever claims really go, rather than only
        // when a rule marker was already there. The first cache to meet a rule version has no
        // marker and every claim it holds is about to be dropped, which is exactly the run
        // worth announcing - and the run where 0.4.118 said nothing.
        {
            long dropped = 0;
            using (var count = sqliteConn.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM ColumnFingerprint";
                dropped = (long)(count.ExecuteScalar() ?? 0L);
            }
            if (dropped > 0)
            {
                logger.Notification(
                    "[Landscapes] The savegame fingerprint now covers the landscape only, "
                    + "so {0} older column claims no longer mean anything and were dropped. The "
                    + "next world start examines those columns once and records them again; no "
                    + "captured terrain is lost.", dropped);
            }
        }

        using var cmd = sqliteConn.CreateCommand();
        cmd.CommandText =
            "DELETE FROM ColumnFingerprint; "
            + "INSERT OR REPLACE INTO Meta (Key, Value) VALUES ('FingerprintRule', '"
            + FingerprintRule + "');";
        cmd.ExecuteNonQuery();
    }

    void PurgeOutdatedData(SqliteConnection sqliteConn)
    {
        string? existing;
        using (var check = sqliteConn.CreateCommand())
        {
            check.CommandText = "SELECT Value FROM Meta WHERE Key='FormatVersion'";
            existing = check.ExecuteScalar() as string;
        }
        if (existing == SchemaVersion) return;

        // Only say this when a cache really did hold an older format. A brand new
        // database has no FormatVersion row at all, so the check below is unequal on a
        // first-ever run too - and announcing that we are discarding someone's data
        // before they have any is alarming and untrue. The write still happens either
        // way; it is the claim that is conditional.
        //
        // With a count, because this is the one place the mod deletes data a player
        // accumulated. Deliberate destruction is fine; silent destruction is not.
        if (existing != null)
        {
            long discarded = 0;
            using (var count = sqliteConn.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM Section";
                discarded = (long)(count.ExecuteScalar() ?? 0L);
            }
            logger.Notification(
                "[Landscapes] LOD cache format {0} is not ours ({1}); discarding {2} cached "
                + "sections from the old format. They rebuild from capture as you play.",
                existing, SchemaVersion, discarded);
        }
        // Sections only, with the merge records that describe them. Remembered climate is
        // worldgen, not our format: it does not go stale when the way we store TERRAIN
        // changes, and throwing it away would cost the player the exploration that filled it
        // for no reason. It carries its own format byte and a blob that does not match is
        // ignored rather than parsed.
        //
        // The column fingerprints go with them. Each one claims this cache holds a proven
        // capture of a column, and the sweep skips a column whose claim matches the savegame;
        // leaving them behind after deleting the sections they describe would make the sweep
        // skip terrain it no longer has, permanently, with nothing to notice it.
        //
        // So do the days its looks were seen (LodSeenDays): they describe the deleted sections.
        //
        // So do both halves of the server-sync record. A client's owed sections and its caught-up
        // version describe copies this purge just deleted. A server's generation names a lineage
        // of rows that no longer exists, and a client still holding that name would take the
        // rebuilt cache's versions as a continuation of the old one's.
        using var cmd = sqliteConn.CreateCommand();
        cmd.CommandText = "DELETE FROM Section; DELETE FROM SiblingMerge; DELETE FROM ColumnFingerprint; "
            + "DELETE FROM AssistOwed; DELETE FROM SeenDay; "
            + "DELETE FROM Meta WHERE Key IN ('AssistGeneration', 'AssistVersion', 'SectionGeneration'); "
            + "INSERT OR REPLACE INTO Meta (Key, Value) VALUES ('FormatVersion', '" + SchemaVersion + "');";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// One remembered climate patch, or null when the player has never been there. Called on
    /// the storage thread; the render path never touches SQLite for this.
    /// </summary>
    public byte[]? LoadClimatePatch(int px, int pz)
    {
        try
        {
            using var cmd = sqliteConn.CreateCommand();
            cmd.CommandText = "SELECT Data FROM Climate WHERE PX=@px AND PZ=@pz";
            cmd.Parameters.AddWithValue("@px", px);
            cmd.Parameters.AddWithValue("@pz", pz);
            return cmd.ExecuteScalar() as byte[];
        }
        catch (Exception e)
        {
            logger.Warning("[Landscapes] could not read remembered climate at {0},{1}: {2}",
                px, pz, e.Message);
            return null;
        }
    }

    /// <summary>
    /// Write one remembered climate patch. Failure is logged and dropped: the cells are relearned
    /// the next time the player is there, so there is nothing to retry and nothing to acknowledge.
    /// </summary>
    public void SaveClimatePatch(int px, int pz, byte[] data)
    {
        try
        {
            using var cmd = sqliteConn.CreateCommand();
            cmd.CommandText =
                "INSERT OR REPLACE INTO Climate (PX, PZ, Data, ModifiedMs) "
                + "VALUES (@px, @pz, @data, @ms)";
            cmd.Parameters.AddWithValue("@px", px);
            cmd.Parameters.AddWithValue("@pz", pz);
            cmd.Parameters.AddWithValue("@data", data);
            cmd.Parameters.AddWithValue("@ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
        }
        catch (Exception e)
        {
            logger.Warning("[Landscapes] could not store remembered climate at {0},{1}: {2}",
                px, pz, e.Message);
        }
    }

    /// <summary>
    /// Every day a look in a cached chunk column was last seen, with the runs it was seen in (eight
    /// bytes a run, LodSeenDays.Pack)
    /// (LodSeenDays, 0.5.4-dev.42). An older cache gains the
    /// table empty, and a look with no day is drawn as before; so, as for the fingerprints, a new
    /// table and no format bump. Read once at world start; a few hundred rows today.
    /// </summary>
    public List<(long Key, int Quadrant, string Look, double Day, ulong[] Runs)> LoadSeenDays()
    {
        var found = new List<(long, int, string, double, ulong[])>();
        try
        {
            lock (transactionLock)
            {
                using var cmd = sqliteConn.CreateCommand();
                cmd.CommandText = "SELECT Detail, SX, SZ, Quadrant, Look, Day, Runs FROM SeenDay";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    found.Add((LodWorld.SectionKey(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)),
                        reader.GetInt32(3), reader.GetString(4), reader.GetDouble(5), LodSeenDays.Unpack(reader[6] as byte[])));
                }
            }
        }
        catch (Exception e)
        {
            logger.Warning("[Landscapes] could not read the days cached looks were seen, so distant "
                + "fruit trees show the season's estimate until seen again: {0}", e.Message);
            found.Clear();
        }
        return found;
    }

    /// <summary>
    /// Write sightings in one transaction; a NaN day deletes the look. Called on the storage
    /// thread. A failure is logged and dropped: the look is drawn by the season's estimate until
    /// it is seen again, which is how a cache with no record behaves.
    /// </summary>
    public void SaveSeenDays(IReadOnlyList<(long Key, int Quadrant, string Look, double Day, ulong[] Runs)> rows)
    {
        if (rows.Count == 0) return;
        try
        {
            lock (transactionLock)
            {
                using SqliteTransaction transaction = sqliteConn.BeginTransaction();
                using var upsert = sqliteConn.CreateCommand();
                upsert.Transaction = transaction;
                upsert.CommandText = "INSERT OR REPLACE INTO SeenDay (Detail, SX, SZ, Quadrant, Look, Day, Runs) "
                    + "VALUES (@d, @x, @z, @q, @look, @day, @runs)";
                using var delete = sqliteConn.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM SeenDay WHERE Detail=@d AND SX=@x AND SZ=@z AND Quadrant=@q AND Look=@look";
                foreach (var (key, quadrant, look, day, runs) in rows)
                {
                    SqliteCommand cmd = double.IsNaN(day) ? delete : upsert;
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@d", LodWorld.KeyLevel(key));
                    cmd.Parameters.AddWithValue("@x", LodWorld.KeySx(key));
                    cmd.Parameters.AddWithValue("@z", LodWorld.KeySz(key));
                    cmd.Parameters.AddWithValue("@q", quadrant);
                    cmd.Parameters.AddWithValue("@look", look);
                    if (!double.IsNaN(day))
                    {
                        cmd.Parameters.AddWithValue("@day", day);
                        cmd.Parameters.Add("@runs", SqliteType.Blob).Value = LodSeenDays.Pack(runs);
                    }
                    cmd.ExecuteNonQuery();
                }
                transaction.Commit();
            }
        }
        catch (Exception e)
        {
            logger.Warning("[Landscapes] could not store {0} days cached looks were seen: {1}", rows.Count, e.Message);
        }
    }

    /// <summary>
    /// Every column fingerprint this cache remembers, keyed by <see cref="Net.LodColumnMap.Key"/>.
    ///
    /// An old cache gains the table empty on first open, and a missing entry reads as
    /// "assume changed", which is exactly today's behaviour. That is why this is a new table
    /// rather than a schema bump: a bump would wipe the cache, and the cache is the baseline
    /// any measurement of this feature has to be made against.
    /// </summary>
    public Dictionary<long, ulong> LoadColumnFingerprints()
    {
        var found = new Dictionary<long, ulong>();
        try
        {
            // Unlike the climate accessors above, these are reached from the server tick
            // thread and from startup while the storage thread may be writing, so they take
            // the same transaction lock the bulk key load does.
            lock (transactionLock)
            {
                using var cmd = sqliteConn.CreateCommand();
                cmd.CommandText = "SELECT CX, CZ, Fingerprint FROM ColumnFingerprint";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    found[Net.LodColumnMap.Key(reader.GetInt32(0), reader.GetInt32(1))] =
                        unchecked((ulong)reader.GetInt64(2));
                }
            }
        }
        catch (Exception e)
        {
            logger.Warning("[Landscapes] could not read column fingerprints, so the sweep "
                + "will examine every column as it did before: {0}", e.Message);
            found.Clear();
        }
        return found;
    }

    /// <summary>
    /// Remember that this column's savegame content is now captured.
    ///
    /// **Call this only once the column's capture has durably succeeded.** The fingerprint
    /// records "we hold a correct capture of this", not "we have looked at this", and only
    /// the first may cause a later sweep to skip the column. Writing it when the row was
    /// merely read creates a permanent silent hole: a column whose capture then failed keeps
    /// a fingerprint that still matches an unchanged file forever, so neither the next sweep
    /// nor a background audit ever has a mismatch to act on.
    /// </summary>
    public void SaveColumnFingerprint(int cx, int cz, ulong fingerprint, int rows)
    {
        try
        {
            lock (transactionLock)
            {
                using var cmd = sqliteConn.CreateCommand();
                cmd.CommandText =
                    "INSERT OR REPLACE INTO ColumnFingerprint "
                    + "(CX, CZ, Fingerprint, Rows, ModifiedMs) "
                    + "VALUES (@cx, @cz, @fp, @rows, @ms)";
                cmd.Parameters.AddWithValue("@cx", cx);
                cmd.Parameters.AddWithValue("@cz", cz);
                cmd.Parameters.AddWithValue("@fp", unchecked((long)fingerprint));
                cmd.Parameters.AddWithValue("@rows", rows);
                cmd.Parameters.AddWithValue("@ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
        }
        catch (Exception e)
        {
            // Dropping one is safe in the direction that costs work rather than correctness:
            // the column simply gets examined again next time.
            logger.Warning("[Landscapes] could not store the column fingerprint at {0},{1}: "
                + "{2}", cx, cz, e.Message);
        }
    }

    /// <summary>
    /// Forget a column's fingerprint, so the next sweep examines it again. Used when a
    /// capture is known to have failed after its fingerprint was already recorded.
    /// </summary>
    public void ForgetColumnFingerprint(int cx, int cz)
    {
        try
        {
            lock (transactionLock)
            {
                using var cmd = sqliteConn.CreateCommand();
                cmd.CommandText = "DELETE FROM ColumnFingerprint WHERE CX=@cx AND CZ=@cz";
                cmd.Parameters.AddWithValue("@cx", cx);
                cmd.Parameters.AddWithValue("@cz", cz);
                cmd.ExecuteNonQuery();
            }
        }
        catch (Exception e)
        {
            logger.Warning("[Landscapes] could not clear the column fingerprint at {0},{1}: "
                + "{2}", cx, cz, e.Message);
        }
    }

    public override void OnOpened()
    {
        base.OnOpened();

        upsertCmd = sqliteConn.CreateCommand();
        upsertCmd.CommandText = versionSections
            ? "INSERT OR REPLACE INTO Section (Detail, SX, SZ, Data, ApplyToParent, ModifiedMs, Version) "
                + "VALUES (@detail, @sx, @sz, @data, @atp, @ms, @version)"
            : "INSERT OR REPLACE INTO Section (Detail, SX, SZ, Data, ApplyToParent, ModifiedMs) "
                + "VALUES (@detail, @sx, @sz, @data, @atp, @ms)";
        upsertCmd.Parameters.Add("@detail", SqliteType.Integer);
        upsertCmd.Parameters.Add("@sx", SqliteType.Integer);
        upsertCmd.Parameters.Add("@sz", SqliteType.Integer);
        upsertCmd.Parameters.Add("@data", SqliteType.Blob);
        upsertCmd.Parameters.Add("@atp", SqliteType.Integer);
        upsertCmd.Parameters.Add("@ms", SqliteType.Integer);
        if (versionSections) upsertCmd.Parameters.Add("@version", SqliteType.Integer);
        upsertCmd.Prepare();

        if (versionSections)
        {
            sectionVersionCmd = sqliteConn.CreateCommand();
            sectionVersionCmd.CommandText =
                "INSERT OR REPLACE INTO Meta (Key, Value) VALUES ('SectionVersion', @version)";
            sectionVersionCmd.Parameters.Add("@version", SqliteType.Text);
            sectionVersionCmd.Prepare();
        }
    }

    /// <summary>
    /// Write an already-serialized section. Deflate happens in Serialize (outside any
    /// lock, on the storage thread); the lock is held only for the row write, so a
    /// main-thread demand load never waits behind compression.
    /// </summary>
    public void SaveBlob(int level, int sx, int sz, byte[] data, bool applyToParent)
    {
        lock (transactionLock)
        {
            if (closed) throw new ObjectDisposedException(nameof(LodStore));
            if (upsertCmd == null) return;
            if (!versionSections)
            {
                ExecuteUpsert(level, sx, sz, data, applyToParent, 0);
                return;
            }

            // The row and the counter that numbers it commit together, as in SaveBatch.
            using SqliteTransaction transaction = sqliteConn.BeginTransaction();
            upsertCmd.Transaction = transaction;
            sectionVersionCmd!.Transaction = transaction;
            try
            {
                long version = NextSectionVersion();
                ExecuteUpsert(level, sx, sz, data, applyToParent, version);
                RecordSectionVersion(version);
                transaction.Commit();
                Volatile.Write(ref committedSectionVersion, version);
            }
            finally
            {
                upsertCmd.Transaction = null;
                sectionVersionCmd.Transaction = null;
            }
        }
    }

    /// <summary>
    /// The version for the next transaction. Held under the transaction lock. A rolled-back
    /// transaction leaves a gap in the numbering, which costs nothing: versions only have to
    /// grow, not be consecutive.
    /// </summary>
    long NextSectionVersion() => ++sectionVersion;

    void RecordSectionVersion(long version)
    {
        sectionVersionCmd!.Parameters["@version"].Value =
            version.ToString(System.Globalization.CultureInfo.InvariantCulture);
        sectionVersionCmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Serialize a checkpoint outside the database lock, then commit every valid row in one
    /// SQLite transaction. Returns per-index skip/error strings (null means that row committed
    /// durably) so the storage worker only acknowledges rows that were actually persisted.
    /// </summary>
    public string?[] SaveBatch(IReadOnlyList<LodSaveSnapshot> snapshots)
    {
        if (snapshots.Count == 0) return Array.Empty<string?>();
        if (Volatile.Read(ref closed)) throw new ObjectDisposedException(nameof(LodStore));

        var blobs = new byte[snapshots.Count][];
        var errors = new string?[snapshots.Count];
        bool hasAnyValid = false;
        for (int i = 0; i < snapshots.Count; i++)
        {
            LodSaveSnapshot snap = snapshots[i];
            if (!TryValidateReadableLimits(snap, out string? reason))
            {
                errors[i] = reason ?? "invalid snapshot";
                logger?.Warning(
                    "[Landscapes] Skipping save of unreadable section L{0} {1},{2} ({3}); keeping previous cached row.",
                    snap.Level, snap.SX, snap.SZ, errors[i]);
                continue;
            }
            try
            {
                blobs[i] = Serialize(snap);
                hasAnyValid = true;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                errors[i] = e.Message;
                logger?.Warning(
                    "[Landscapes] Failed to serialize section L{0} {1},{2}: {3}; keeping previous cached row.",
                    snap.Level, snap.SX, snap.SZ, e.Message);
            }
        }

        if (!hasAnyValid) return errors;

        lock (transactionLock)
        {
            if (closed) throw new ObjectDisposedException(nameof(LodStore));
            if (upsertCmd == null)
            {
                for (int i = 0; i < errors.Length; i++) errors[i] ??= "store not open";
                return errors;
            }
            using SqliteTransaction transaction = sqliteConn.BeginTransaction();
            SqliteCommand? deleteClaims = null;
            upsertCmd.Transaction = transaction;
            if (sectionVersionCmd != null) sectionVersionCmd.Transaction = transaction;
            try
            {
                // One version per checkpoint: every row in it became durable at the same moment,
                // and "what changed since" only needs versions to grow, not to be distinct.
                long version = versionSections ? NextSectionVersion() : 0;
                for (int i = 0; i < snapshots.Count; i++)
                {
                    if (blobs[i] == null) continue;
                    LodSaveSnapshot snapshot = snapshots[i];
                    ExecuteUpsert(snapshot.Level, snapshot.SX, snapshot.SZ, blobs[i],
                        snapshot.ApplyToParent, version);
                    // A direct import's claims ride the row they describe: both commit here, or
                    // neither does (plan phase 3). A skipped or failed row never reaches this.
                    if (snapshot.Level == 0)
                    {
                        if (snapshot.ColumnClaimDeletions is { Length: > 0 } deletions)
                            DeleteClaims(deleteClaims ??= ClaimDeleteCommand(transaction), deletions);
                        if (snapshot.ColumnClaims is { Length: > 0 } claims)
                            UpsertClaims(transaction, claims);
                    }
                }
                if (versionSections) RecordSectionVersion(version);
                transaction.Commit();
                if (versionSections) Volatile.Write(ref committedSectionVersion, version);
            }
            finally
            {
                deleteClaims?.Dispose();
                upsertCmd.Transaction = null;
                if (sectionVersionCmd != null) sectionVersionCmd.Transaction = null;
            }
        }

        return errors;
    }

    SqliteCommand ClaimDeleteCommand(SqliteTransaction transaction)
    {
        var cmd = sqliteConn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM ColumnFingerprint WHERE CX=@cx AND CZ=@cz";
        cmd.Parameters.Add("@cx", SqliteType.Integer);
        cmd.Parameters.Add("@cz", SqliteType.Integer);
        return cmd;
    }

    static void DeleteClaims(SqliteCommand cmd, IReadOnlyList<LodColumnClaim> claims)
    {
        SqliteParameter cx = cmd.Parameters["@cx"];
        SqliteParameter cz = cmd.Parameters["@cz"];
        foreach (LodColumnClaim claim in claims)
        {
            cx.Value = claim.Cx;
            cz.Value = claim.Cz;
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Claim rows inside an open transaction. Transaction lock held by the caller.</summary>
    void UpsertClaims(SqliteTransaction transaction, IReadOnlyList<LodColumnClaim> claims)
    {
        using var cmd = sqliteConn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "INSERT OR REPLACE INTO ColumnFingerprint (CX, CZ, Fingerprint, Rows, ModifiedMs) "
            + "VALUES (@cx, @cz, @fp, 0, @ms)";
        SqliteParameter cx = cmd.Parameters.Add("@cx", SqliteType.Integer);
        SqliteParameter cz = cmd.Parameters.Add("@cz", SqliteType.Integer);
        SqliteParameter fp = cmd.Parameters.Add("@fp", SqliteType.Integer);
        cmd.Parameters.AddWithValue("@ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        foreach (LodColumnClaim claim in claims)
        {
            cx.Value = claim.Cx;
            cz.Value = claim.Cz;
            fp.Value = unchecked((long)claim.Fingerprint);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Claim rows recorded or dropped outside a section snapshot, in order and in one
    /// transaction, on the storage thread: the sweep's settled claims and invalidations for
    /// which no newer row is pending. False when nothing committed.
    /// </summary>
    public bool SaveColumnClaims(IReadOnlyList<LodColumnClaimWrite> writes)
    {
        if (writes.Count == 0) return true;
        try
        {
            lock (transactionLock)
            {
                if (closed || sqliteConn == null || sqliteConn.State != System.Data.ConnectionState.Open)
                    return false;
                using SqliteTransaction transaction = sqliteConn.BeginTransaction();
                using SqliteCommand forget = ClaimDeleteCommand(transaction);
                foreach (LodColumnClaimWrite write in writes)
                {
                    if (write.Forget) DeleteClaims(forget, write.Claims);
                    else UpsertClaims(transaction, write.Claims);
                }
                transaction.Commit();
                return true;
            }
        }
        catch (Exception e)
        {
            logger?.Warning("[Landscapes] could not store {0} column claim changes: {1}", writes.Count, e.Message);
            return false;
        }
    }

    void ExecuteUpsert(int level, int sx, int sz, byte[] data, bool applyToParent, long version)
    {
        upsertCmd!.Parameters["@detail"].Value = level;
        upsertCmd.Parameters["@sx"].Value = sx;
        upsertCmd.Parameters["@sz"].Value = sz;
        upsertCmd.Parameters["@data"].Value = data;
        upsertCmd.Parameters["@atp"].Value = applyToParent ? 1 : 0;
        upsertCmd.Parameters["@ms"].Value = Environment.TickCount64;
        if (versionSections) upsertCmd.Parameters["@version"].Value = version;
        upsertCmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Block code -> id. Per-store on purpose: block ids are savegame-local, so a
    /// cache shared between worlds would resolve the previous world's ids. Concurrent
    /// because sections deserialize on both the main and storage threads.
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> blockIdByCode = new();

    SqliteCommand? loadOneCmd;
    int loggedZstdUnavailable;

    /// <summary>Test hook invoked after releasing the DB lock and before deserializing a loaded blob.</summary>
    internal Action? BeforeLoadDeserialize;

    // Both read paths hold transactionLock and have checked the connection before binding it.
    SqliteCommand EnsureLoadOneCommand(int level, int sx, int sz)
    {
        if (loadOneCmd == null)
        {
            loadOneCmd = sqliteConn!.CreateCommand();
            loadOneCmd.CommandText = "SELECT rowid, Data FROM Section WHERE Detail=@detail AND SX=@sx AND SZ=@sz";
            loadOneCmd.Parameters.Add("@detail", SqliteType.Integer);
            loadOneCmd.Parameters.Add("@sx", SqliteType.Integer);
            loadOneCmd.Parameters.Add("@sz", SqliteType.Integer);
            loadOneCmd.Prepare();
        }

        loadOneCmd.Parameters["@detail"].Value = level;
        loadOneCmd.Parameters["@sx"].Value = sx;
        loadOneCmd.Parameters["@sz"].Value = sz;
        return loadOneCmd;
    }

    /// <summary>Load a single section row, or null if absent/unreadable. Used for demand reload after RAM eviction.</summary>
    /// <param name="resolveBlockIds">
    /// False when called from the storage thread: palette codes are kept on the
    /// section and resolved later on the main thread, so the block registry is never
    /// read off-thread.
    /// </param>
    public LodSection? LoadSection(int level, int sx, int sz, IWorldAccessor world, bool resolveBlockIds = true)
    {
        byte[] bytes;
        long rowid;
        long generation;
        lock (transactionLock)
        {
            if (closed || sqliteConn == null || sqliteConn.State != System.Data.ConnectionState.Open)
                return null;
            generation = openGeneration;
            using SqliteDataReader reader = EnsureLoadOneCommand(level, sx, sz).ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(1)) return null;
            rowid = reader.GetInt64(0);
            if (reader.GetValue(1) is not byte[] blob) return null;
            bytes = blob;
        }

        BeforeLoadDeserialize?.Invoke();

        // Decompress off-lock so concurrent checkpoint writes and reads never stall behind compression.
        if (bytes.Length > 0 && bytes[0] == CurrentBlobFormatVersion && !LodZstdCodec.Available)
        {
            // Never treat codec unavailability as row corruption: preserve the cached v5 row.
            if (Interlocked.Exchange(ref loggedZstdUnavailable, 1) == 0)
            {
                logger?.Warning(
                    "[Landscapes] Native Zstd codec is unavailable; skipping cached format-5 sections without deleting them.");
            }
            return null;
        }

        LodSection? section;
        try
        {
            section = Deserialize(bytes, resolveBlockIds ? world : null);
        }
        catch (OutOfMemoryException e)
        {
            // Never treat transient managed or native allocation failure as row corruption.
            logger?.Warning(
                "[Landscapes] Skipping cached section L{0} {1},{2} after allocation failure ({3}); keeping row on disk.",
                level, sx, sz, e.Message);
            return null;
        }
        if (section != null)
            return Volatile.Read(ref openGeneration) == generation ? section : null;

        if (DeleteSectionIfMatching(level, sx, sz, rowid, bytes, generation))
        {
            // Unreadable data must never linger to slow down or confuse future
            // sessions - delete on sight; the area recaptures on exploration.
            logger.Warning("[Landscapes] Deleting unreadable cached section L{0} {1},{2}", level, sx, sz);
        }
        return null;
    }

    /// <summary>
    /// The SQL half of <see cref="LoadSection"/>: the indexed row read under the transaction lock,
    /// returning the raw blob undecoded. Storage thread only (SQLite stays single-threaded).
    /// </summary>
    internal LodSectionBlobRead ReadSectionBlob(long key)
    {
        int level = LodWorld.KeyLevel(key), sx = LodWorld.KeySx(key), sz = LodWorld.KeySz(key);
        lock (transactionLock)
        {
            if (closed || sqliteConn == null || sqliteConn.State != System.Data.ConnectionState.Open)
                return default;
            long generation = openGeneration;
            using SqliteDataReader reader = EnsureLoadOneCommand(level, sx, sz).ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(1)) return new LodSectionBlobRead(false, null, 0, generation);
            long rowid = reader.GetInt64(0);
            if (reader.GetValue(1) is not byte[] blob) return new LodSectionBlobRead(false, null, 0, generation);
            return new LodSectionBlobRead(true, blob, rowid, generation);
        }
    }

    /// <summary>
    /// The decode half of <see cref="LoadSection"/>, stateless and safe on any thread: palette codes
    /// stay pending (world null). <paramref name="corrupt"/> is true exactly when LoadSection would
    /// delete the row; codec unavailability and allocation failure keep the row, as there.
    /// </summary>
    internal LodSection? DecodeSectionBlob(long key, byte[] blob, out bool corrupt)
    {
        BeforeLoadDeserialize?.Invoke();
        corrupt = false;
        if (blob.Length > 0 && blob[0] == CurrentBlobFormatVersion && !LodZstdCodec.Available)
        {
            if (Interlocked.Exchange(ref loggedZstdUnavailable, 1) == 0)
            {
                logger?.Warning(
                    "[Landscapes] Native Zstd codec is unavailable; skipping cached format-5 sections without deleting them.");
            }
            return null;
        }

        LodSection? section;
        try
        {
            section = Deserialize(blob, null);
        }
        catch (OutOfMemoryException e)
        {
            logger?.Warning(
                "[Landscapes] Skipping cached section L{0} {1},{2} after allocation failure ({3}); keeping row on disk.",
                LodWorld.KeyLevel(key), LodWorld.KeySx(key), LodWorld.KeySz(key), e.Message);
            return null;
        }
        corrupt = section == null;
        return section;
    }

    /// <summary>True while the store is still the open session a blob was read from.</summary>
    internal bool IsOpenGeneration(long generation) => Volatile.Read(ref openGeneration) == generation;

    /// <summary>
    /// Delete an unreadable row found by <see cref="DecodeSectionBlob"/>. Storage thread only, and
    /// only while the store is the session that read it and the row is still the exact bytes that
    /// failed: a reopened database, or a save that replaced the row meanwhile, keeps its row.
    /// </summary>
    internal bool DeleteCorruptSectionIfCurrent(long key, long expectedOpenGeneration, long expectedRowid, byte[] expectedBytes)
    {
        int level = LodWorld.KeyLevel(key), sx = LodWorld.KeySx(key), sz = LodWorld.KeySz(key);
        if (!DeleteSectionIfMatching(level, sx, sz, expectedRowid, expectedBytes, expectedOpenGeneration)) return false;
        logger?.Warning("[Landscapes] Deleting unreadable cached section L{0} {1},{2}", level, sx, sz);
        return true;
    }

    /// <summary>
    /// Parse a blob that did not come from this database - i.e. one off the network.
    /// Same reader as the disk path, so a section that survives the wire is
    /// indistinguishable from one that was stored locally.
    /// </summary>
    public LodSection? DeserializeForeign(byte[] blob, IWorldAccessor? world) => Deserialize(blob, world);

    /// <summary>
    /// Finish a section that was deserialized off-thread by resolving its palette
    /// block ids. MUST run on the main thread - it reads the block registry.
    /// </summary>
    /// <summary>
    /// Recompute a palette entry's flags, tint slot and colour from the live block. Set
    /// by the coordinator; runs on the main thread only. A zero colour means "keep what
    /// is stored" - see LodStableColorResolver.
    /// </summary>
    public System.Func<int, (byte Flags, byte TintSlot, int Color, ushort TextureSlot)>? ClassifyBlock;

    /// <summary>
    /// The look of a palette entry that carries a variant, in place of its block's. Set by the
    /// coordinator on a client, which alone holds the atlas; main thread only. Null keeps the block's.
    /// </summary>
    public System.Func<int, string, (byte TintSlot, int Color, ushort TextureSlot)>? ClassifyVariant;

    /// <summary>
    /// A block code to a live block id, or 0 when the registry does not know it.
    ///
    /// Only a SUCCESS is cached. Caching the failure too was the obvious thing, and it is
    /// wrong: this runs on the storage thread against whatever the registry holds at that
    /// moment, and sections start loading from cache before a world has finished coming up.
    /// A lookup that lost that race used to answer 0 for that code for the rest of the
    /// session, however many times it was asked and however ready the registry became. A
    /// miss costs an AssetLocation parse and a registry lookup, which is the price of not
    /// being permanently wrong; the hit path, which is nearly all of them, is unchanged.
    /// </summary>
    int LookUpBlockId(string code, System.Func<string, int> lookUp)
    {
        int blockId = lookUp(code);
        if (blockId <= 0)
        {
            unresolvedCodes.TryAdd(code, 0);
            return 0;
        }

        unresolvedCodes.TryRemove(code, out _);
        blockIdByCode[code] = blockId;
        return blockId;
    }

    /// <summary>The registry lookup, as a seam: a test needs to fail one and then succeed.</summary>
    static System.Func<string, int> RegistryLookup(IWorldAccessor world) =>
        code => world.GetBlock(new Vintagestory.API.Common.AssetLocation(code))?.BlockId ?? 0;

    /// <summary>
    /// Codes no lookup has ever resolved. Held so the count and the names can be reported
    /// rather than guessed at: an unresolved code becomes terrain with no colour, and the
    /// only previous symptom was black ground in a screenshot.
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> unresolvedCodes = new();

    /// <summary>Codes that never resolved, for the status commands. Empty is the norm.</summary>
    public string[] UnresolvedCodes() => unresolvedCodes.Keys.ToArray();

    void Reclassify(LodSection section, int index, int blockId)
    {
        if (ClassifyBlock == null || blockId <= 0) return;

        (byte flags, byte slot, int color, ushort textureSlot) = ClassifyBlock(blockId);
        LodPaletteEntry e = section.Palette[index];
        e.Flags = LodBlockPolicy.VariantFlags(flags, e.Variant);
        e.TintSlot = slot;
        e.TextureSlot = textureSlot;
        if (e.Variant != null && ClassifyVariant != null)
            (e.TintSlot, color, e.TextureSlot) = ClassifyVariant(blockId, e.Variant);

        // Colours captured before they were section-independent were a random pixel of
        // the block's texture, redrawn for every section, which put a hard green/brown
        // step on every section edge (G46). The live block is the authority here for the
        // same reason it already is for flags, and correcting on load repairs a cache
        // that already exists instead of discarding it.
        if (color != 0) e.Color = color;
        section.Palette[index] = e;
    }

    public void ResolvePendingPalette(LodSection section, IWorldAccessor world) =>
        ResolvePendingPalette(section, RegistryLookup(world));

    public void ResolvePendingPalette(LodSection section, System.Func<string, int> lookUp)
    {
        string[]? codes = section.PendingPaletteCodes;
        if (codes == null) return;

        for (int i = 0; i < codes.Length && i < section.Palette.Count; i++)
        {
            string code = codes[i];
            if (code.Length == 0) continue;

            if (!blockIdByCode.TryGetValue(code, out int blockId))
            {
                blockId = LookUpBlockId(code, lookUp);
            }

            LodPaletteEntry e = section.Palette[i];
            e.BlockId = blockId;
            section.Palette[i] = e;
            Reclassify(section, i, blockId);
        }

        section.PendingPaletteCodes = null;
    }

    /// <summary>
    /// True when <paramref name="section"/> has at least one pending block code or non-wet
    /// palette variant that has not been resolved and classified yet this session (and is not
    /// already known to be missing from the registry). Used by the per-frame install pump so
    /// cold PNG/atlas decodes only run as a frame's first item rather than stacking onto warm work.
    /// </summary>
    internal bool HasUncachedPaletteBlock(LodSection section, System.Predicate<int> isClassified,
        System.Func<int, string, bool>? isVariantCached = null)
    {
        string[]? codes = section.PendingPaletteCodes;
        if (codes == null) return false;

        for (int i = 0; i < codes.Length && i < section.Palette.Count; i++)
        {
            string code = codes[i];
            if (code.Length == 0) continue;

            if (!blockIdByCode.TryGetValue(code, out int blockId))
            {
                if (!unresolvedCodes.ContainsKey(code)) return true;
                continue;
            }
            if (!isClassified(blockId)) return true;

            string? variant = section.Palette[i].Variant;
            if (variant != null && !LodWetSlab.IsWet(variant)
                && isVariantCached != null && !isVariantCached(blockId, variant))
            {
                return true;
            }
        }

        return false;
    }

    bool DeleteSectionIfMatching(int level, int sx, int sz, long expectedRowid, byte[] expectedBytes,
        long expectedGeneration)
    {
        lock (transactionLock)
        {
            if (closed || openGeneration != expectedGeneration
                || sqliteConn == null || sqliteConn.State != System.Data.ConnectionState.Open)
                return false;
            using SqliteTransaction transaction = sqliteConn.BeginTransaction();
            int deleted;
            using (var cmd = sqliteConn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM Section WHERE Detail=@detail AND SX=@sx AND SZ=@sz"
                    + " AND rowid=@rowid AND Data=@data";
                cmd.Parameters.AddWithValue("@detail", level);
                cmd.Parameters.AddWithValue("@sx", sx);
                cmd.Parameters.AddWithValue("@sz", sz);
                cmd.Parameters.AddWithValue("@rowid", expectedRowid);
                cmd.Parameters.Add("@data", SqliteType.Blob).Value = expectedBytes;
                deleted = cmd.ExecuteNonQuery();
            }
            if (deleted > 0)
            {
                // Its merge record goes with it: the record describes a copy that no longer exists.
                using var mergeCmd = sqliteConn.CreateCommand();
                mergeCmd.Transaction = transaction;
                mergeCmd.CommandText = "DELETE FROM SiblingMerge WHERE Detail=@detail AND SX=@sx AND SZ=@sz";
                mergeCmd.Parameters.AddWithValue("@detail", level);
                mergeCmd.Parameters.AddWithValue("@sx", sx);
                mergeCmd.Parameters.AddWithValue("@sz", sz);
                mergeCmd.ExecuteNonQuery();

                // So do the claims of its four chunk columns: a claim says this cache holds the
                // column, and an unreadable row deleted here no longer holds it (plan phase 3).
                if (level == 0)
                {
                    using var claimCmd = sqliteConn.CreateCommand();
                    claimCmd.Transaction = transaction;
                    claimCmd.CommandText = "DELETE FROM ColumnFingerprint WHERE CX BETWEEN @x0 AND @x1"
                        + " AND CZ BETWEEN @z0 AND @z1";
                    claimCmd.Parameters.AddWithValue("@x0", sx * 2);
                    claimCmd.Parameters.AddWithValue("@x1", sx * 2 + 1);
                    claimCmd.Parameters.AddWithValue("@z0", sz * 2);
                    claimCmd.Parameters.AddWithValue("@z1", sz * 2 + 1);
                    claimCmd.ExecuteNonQuery();
                }
            }
            else
            {
                logger.Detail("[Landscapes] Skipped deleting unreadable cached section L{0} {1},{2}; row changed while decoding",
                    level, sx, sz);
            }
            transaction.Commit();
            return deleted > 0;
        }
    }

    /// <summary>
    /// Every sibling merge record: for a key, the rowid of the server-side cache row whose
    /// content this cache's stored copy already contains (see LodRemoteKeySet). Read once at
    /// open, so a restart does not merge the same rows again. An additive table: an older
    /// build never reads it, and the Section table's meaning is unchanged.
    /// </summary>
    public int LoadSiblingMerges(Action<long, long> onRecord)
    {
        int count = 0;
        lock (transactionLock)
        {
            using var cmd = sqliteConn.CreateCommand();
            cmd.CommandText = "SELECT Detail, SX, SZ, SourceRowid FROM SiblingMerge";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                onRecord(LodWorld.SectionKey(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)),
                    reader.GetInt64(3));
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Write merge records in one transaction, on the storage thread. A failure is logged and
    /// dropped: the only cost is that those merges run again next session.
    /// </summary>
    public void SaveSiblingMerges(IReadOnlyList<(long Key, long Rowid)> records)
    {
        if (records.Count == 0) return;
        try
        {
            lock (transactionLock)
            {
                using SqliteTransaction transaction = sqliteConn.BeginTransaction();
                using var cmd = sqliteConn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "INSERT OR REPLACE INTO SiblingMerge (Detail, SX, SZ, SourceRowid) "
                    + "VALUES (@detail, @sx, @sz, @rowid)";
                SqliteParameter detail = cmd.Parameters.Add("@detail", SqliteType.Integer);
                SqliteParameter sx = cmd.Parameters.Add("@sx", SqliteType.Integer);
                SqliteParameter sz = cmd.Parameters.Add("@sz", SqliteType.Integer);
                SqliteParameter rowid = cmd.Parameters.Add("@rowid", SqliteType.Integer);
                foreach ((long key, long sourceRowid) in records)
                {
                    detail.Value = LodWorld.KeyLevel(key);
                    sx.Value = LodWorld.KeySx(key);
                    sz.Value = LodWorld.KeySz(key);
                    rowid.Value = sourceRowid;
                    cmd.ExecuteNonQuery();
                }
                transaction.Commit();
            }
        }
        catch (Exception e)
        {
            logger.Warning("[Landscapes] could not record {0} merged server-cache rows; "
                + "they merge again next session: {1}", records.Count, e.Message);
        }
    }

    /// <summary>
    /// How far this client has caught up with its server's section cache: the generation and
    /// version it last confirmed, and the held sections the server has announced as changed that
    /// this client has not yet merged. Read once at open. A cache with no record reads as an
    /// empty generation and version -1, which the server answers with a full re-check.
    /// </summary>
    public Net.LodAssistSyncState LoadAssistSync()
    {
        var owed = new List<(long Key, long Version)>();
        try
        {
            lock (transactionLock)
            {
                string generation = ReadMeta(sqliteConn, "AssistGeneration") ?? "";
                long version = ParseMetaLong(ReadMeta(sqliteConn, "AssistVersion")) ?? Net.LodAssistSync.NoRecord;
                using var cmd = sqliteConn.CreateCommand();
                cmd.CommandText = "SELECT Detail, SX, SZ, Version FROM AssistOwed";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    owed.Add((LodWorld.SectionKey(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)),
                        reader.GetInt64(3)));
                }
                return new Net.LodAssistSyncState(generation, version, owed);
            }
        }
        catch (Exception e)
        {
            // No record is the safe reading: the server answers it with a full re-check.
            logger.Warning("[Landscapes] could not read this cache's server-sync record, so it "
                + "will re-check every section it holds against the server: {0}", e.Message);
            return new Net.LodAssistSyncState("", Net.LodAssistSync.NoRecord, new());
        }
    }

    /// <summary>
    /// Apply one server-sync change in one transaction, on the storage thread. A span's owed
    /// sections and the version it reaches are always written together, so a crash can never
    /// record the version without the sections still owed below it. A failure is logged and
    /// dropped: the record stays at its previous state, which only means the server announces
    /// the same changes again next time. Returns whether it committed, so the storage worker can
    /// stop later writes from recording a version this failure left owed sections below.
    /// </summary>
    public bool SaveAssistSync(Net.LodAssistSyncWrite write)
    {
        try
        {
            lock (transactionLock)
            {
                using SqliteTransaction transaction = sqliteConn.BeginTransaction();
                using var cmd = sqliteConn.CreateCommand();
                cmd.Transaction = transaction;

                if (write.ResetOwed)
                {
                    cmd.CommandText = "DELETE FROM AssistOwed";
                    cmd.ExecuteNonQuery();
                }

                if (write.Settled.Count > 0)
                {
                    cmd.CommandText = "DELETE FROM AssistOwed WHERE Detail=@detail AND SX=@sx AND SZ=@sz";
                    cmd.Parameters.Clear();
                    SqliteParameter detail = cmd.Parameters.Add("@detail", SqliteType.Integer);
                    SqliteParameter sx = cmd.Parameters.Add("@sx", SqliteType.Integer);
                    SqliteParameter sz = cmd.Parameters.Add("@sz", SqliteType.Integer);
                    foreach (long key in write.Settled)
                    {
                        detail.Value = LodWorld.KeyLevel(key);
                        sx.Value = LodWorld.KeySx(key);
                        sz.Value = LodWorld.KeySz(key);
                        cmd.ExecuteNonQuery();
                    }
                }

                if (write.Owed.Count > 0)
                {
                    cmd.CommandText = "INSERT OR REPLACE INTO AssistOwed (Detail, SX, SZ, Version) "
                        + "VALUES (@detail, @sx, @sz, @version)";
                    cmd.Parameters.Clear();
                    SqliteParameter detail = cmd.Parameters.Add("@detail", SqliteType.Integer);
                    SqliteParameter sx = cmd.Parameters.Add("@sx", SqliteType.Integer);
                    SqliteParameter sz = cmd.Parameters.Add("@sz", SqliteType.Integer);
                    SqliteParameter version = cmd.Parameters.Add("@version", SqliteType.Integer);
                    foreach ((long key, long owedVersion) in write.Owed)
                    {
                        detail.Value = LodWorld.KeyLevel(key);
                        sx.Value = LodWorld.KeySx(key);
                        sz.Value = LodWorld.KeySz(key);
                        version.Value = owedVersion;
                        cmd.ExecuteNonQuery();
                    }
                }

                if (write.Generation != null || write.Version != null)
                {
                    cmd.CommandText = "INSERT OR REPLACE INTO Meta (Key, Value) VALUES (@key, @value)";
                    cmd.Parameters.Clear();
                    SqliteParameter metaKey = cmd.Parameters.Add("@key", SqliteType.Text);
                    SqliteParameter metaValue = cmd.Parameters.Add("@value", SqliteType.Text);
                    if (write.Generation != null)
                    {
                        metaKey.Value = "AssistGeneration";
                        metaValue.Value = write.Generation;
                        cmd.ExecuteNonQuery();
                    }
                    if (write.Version is long reached)
                    {
                        metaKey.Value = "AssistVersion";
                        metaValue.Value = reached.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        cmd.ExecuteNonQuery();
                    }
                }

                transaction.Commit();
                return true;
            }
        }
        catch (Exception e)
        {
            logger.Warning("[Landscapes] could not update this cache's server-sync record; the "
                + "server will announce the same changes again next time: {0}", e.Message);
            return false;
        }
    }

    /// <summary>
    /// Enumerate stored section KEYS only - no blob parsing. Join-time cost stays
    /// proportional to explored area count, not data size; section data itself is
    /// demand-loaded when the renderer or pipeline first needs it.
    ///
    /// The SectionKeys index is what makes that true in practice. Without it this is a
    /// table scan, and the table's leaf pages are spread through a file that is hundreds
    /// of megabytes of section blobs, so the reads are scattered over the whole cache
    /// even though not one blob is wanted. The index holds the four columns alone, a few
    /// hundred KB read in order.
    ///
    /// Measured on ext4 with the page cache dropped between runs, which is the state at
    /// world join:
    ///
    ///    5581 sections (257 MB)   173.4 ms -> 4.6 ms
    ///   15000 sections (691 MB)   931.1 ms -> 12.6 ms
    ///
    /// The same test against tmpfs shows only 2.1x, so a measurement taken in RAM will
    /// say this does not matter. It does; the cache lives on a disk.
    /// </summary>
    public int LoadAllKeys(Action<int, int, int, bool> onKey)
    {
        int count = 0;
        lock (transactionLock)
        {
            using var cmd = sqliteConn.CreateCommand();
            cmd.CommandText = "SELECT Detail, SX, SZ, ApplyToParent FROM Section";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                onKey(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3) != 0);
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Thread-safe: reads only the snapshot's private arrays, never live world state.
    /// Writes self-contained SoA delta + native Zstd (format 5) by default, falling back to
    /// format 4 when <c>VINTAGEHORIZONS_BLOB_FORMAT=4</c> is set, when native Zstd is
    /// unavailable, or when a section cannot be represented losslessly in format 5.
    /// </summary>
    public static byte[] Serialize(LodSaveSnapshot snap)
    {
        if (!ShouldWriteV4() && SerializeV5(snap) is { } v5)
            return v5;
        return SerializeV4(snap);
    }

    /// <summary>Legacy Deflate format-4 serializer, retained for fallback, transcoding, and compatibility tests.</summary>
    internal static byte[] SerializeV4(LodSaveSnapshot snap)
    {
        if (snap.PaletteCodes.Length > ushort.MaxValue)
            throw new InvalidOperationException($"Section palette count {snap.PaletteCodes.Length} exceeds format-4 limit {ushort.MaxValue}.");
        using var ms = new MemoryStream();
        ms.WriteByte(LegacyBlobFormatVersion);

        using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new BinaryWriter(deflate, Encoding.UTF8))
        {
            w.Write((ushort)snap.PaletteCodes.Length);
            for (int i = 0; i < snap.PaletteCodes.Length; i++)
            {
                w.Write(snap.PaletteCodes[i]);
                w.Write(snap.PaletteColors[i]);
                w.Write(snap.PaletteFlags[i]);
            }

            int total = LodSection.GridSize * LodSection.GridSize;
            for (int col = 0; col < total; col++)
            {
                w.Write((ushort)snap.RunCount(col));
            }
            foreach (ulong run in snap.Runs) w.Write(run);

            var capturedBits = new byte[total / 8];
            for (int i = 0; i < total; i++)
            {
                if (snap.Captured[i]) capturedBits[i >> 3] |= (byte)(1 << (i & 7));
            }
            w.Write(capturedBits);

            // Append-compatible format-4 extension. Old readers stop after Captured and
            // safely ignore this tail; new readers treat a missing tail as legacy data
            // whose snow source is unknown, so the existing cache does not need a purge.
            var snowStateBits = new byte[LodSection.SnowStateObservedByteCount];
            int words = Math.Min(
                snap.SnowStateObservedBits.Length, LodSection.SnowStateObservedWordCount);
            for (int i = 0; i < words; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(
                    snowStateBits.AsSpan(i * sizeof(ulong), sizeof(ulong)),
                    snap.SnowStateObservedBits[i]);
            }
            w.Write(snowStateBits);

            // Second append-compatible format-4 tail: the answer paired with the
            // provenance above. A reader must have both before it may suppress climate
            // fallback; 0.4.43 rows carried only provenance and could otherwise claim a
            // downsampled-away snow layer was authoritative bare ground.
            var snowCoveredBits = new byte[LodSection.SnowStateObservedByteCount];
            words = Math.Min(
                snap.SnowCoveredBits.Length, LodSection.SnowStateObservedWordCount);
            for (int i = 0; i < words; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(
                    snowCoveredBits.AsSpan(i * sizeof(ulong), sizeof(ulong)),
                    snap.SnowCoveredBits[i]);
            }
            w.Write(snowCoveredBits);

            // Third append-compatible format-4 tail: what the entries that have one are showing
            // (LodPaletteEntry.Variant). A section with no fruit tree spends two bytes on it.
            int variants = 0;
            foreach (string? variant in snap.PaletteVariants)
            {
                if (variant != null) variants++;
            }
            w.Write((ushort)variants);
            for (int i = 0; i < snap.PaletteVariants.Length; i++)
            {
                if (snap.PaletteVariants[i] is not { } variant) continue;
                w.Write((ushort)i);
                w.Write(variant);
            }

            // Fourth append-compatible format-4 tail: the columns block light reaches, as
            // column and value pairs. Nearly every section has none and spends two bytes.
            int lit = 0;
            if (snap.BlockLight is { } light)
            {
                foreach (ushort value in light)
                {
                    if (value != 0) lit++;
                }
            }
            w.Write((ushort)lit);
            if (lit > 0)
            {
                for (int col = 0; col < snap.BlockLight!.Length; col++)
                {
                    if (snap.BlockLight[col] == 0) continue;
                    w.Write((ushort)col);
                    w.Write(snap.BlockLight[col]);
                }
            }
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Encode a snapshot in self-contained format 5 (SoA column counts, width-adaptive palette
    /// ids, zigzag delta-coded top heights and thicknesses, native Zstd level 3). Returns null
    /// if the snapshot is ineligible for lossless v5 encoding or exceeds the 64 MiB v4/v5 cap,
    /// in which case callers fall back to <see cref="SerializeV4"/>.
    /// </summary>
    internal static byte[]? SerializeV5(LodSaveSnapshot snap)
    {
        if (!LodZstdCodec.Available) return null;

        int total = LodSection.GridSize * LodSection.GridSize;
        int paletteCount = snap.PaletteCodes.Length;
        if (paletteCount > ushort.MaxValue
            || snap.PaletteColors.Length < paletteCount
            || snap.PaletteFlags.Length < paletteCount
            || snap.ColumnStart.Length < total + 1
            || snap.Captured.Length < total)
        {
            return null;
        }

        int runTotal = 0;
        int colCountBytes = 0;
        for (int col = 0; col < total; col++)
        {
            if (snap.ColumnStart[col] != runTotal) return null;
            int count = snap.RunCount(col);
            if (count < 0 || count > MaxRunsPerColumn) return null;
            runTotal += count;
            colCountBytes += count < 255 ? 1 : 3;
        }
        if (snap.ColumnStart[total] != runTotal || snap.Runs.Length != runTotal) return null;
        if (runTotal > 0 && paletteCount == 0) return null;

        for (int i = 0; i < runTotal; i++)
        {
            if ((snap.Runs[i] >> 28) >= (ulong)(uint)paletteCount) return null;
        }

        long paletteBytes = sizeof(ushort);
        for (int i = 0; i < paletteCount; i++)
        {
            int utf8Len = Encoding.UTF8.GetByteCount(snap.PaletteCodes[i]);
            if (utf8Len > MaxBlockCodeBytes) return null;
            paletteBytes += VarintByteLength((uint)utf8Len) + utf8Len + sizeof(int) + 1;
        }

        int variantCount = 0;
        long variantBytes = sizeof(ushort);
        for (int i = 0; i < snap.PaletteVariants.Length; i++)
        {
            if (snap.PaletteVariants[i] is not { } variant) continue;
            if (i >= paletteCount) return null;
            int utf8Len = Encoding.UTF8.GetByteCount(variant);
            if (utf8Len <= 0 || utf8Len > MaxVariantBytes) return null;
            variantCount++;
            variantBytes += sizeof(ushort) + VarintByteLength((uint)utf8Len) + utf8Len;
        }

        int litCount = 0;
        if (snap.BlockLight is { } light)
        {
            int lightLen = Math.Min(light.Length, total);
            for (int col = 0; col < lightLen; col++)
                if (light[col] != 0) litCount++;
        }
        long litBytes = sizeof(ushort) + litCount * 4L;

        int capturedBytes = total / 8;
        long bitmaskBytes = capturedBytes + 2L * LodSection.SnowStateObservedByteCount;

        // Guarantee every written v5 section also fits inside a 0.5.3 client's 64 MiB v4 cap.
        long projectedV4 = paletteBytes
            + total * (long)sizeof(ushort)
            + (long)runTotal * sizeof(ulong)
            + bitmaskBytes
            + variantBytes
            + litBytes;
        if (projectedV4 > MaxUnpackedSectionBytes) return null;

        int paletteWidth = paletteCount <= 256 ? 1 : 2;
        long topDeltaBytes = 0;
        long thicknessBytes = 0;
        int prevFirstTop = 0;
        for (int col = 0; col < total; col++)
        {
            int start = snap.ColumnStart[col];
            int end = snap.ColumnStart[col + 1];
            int prevBottom = 0;
            for (int r = start; r < end; r++)
            {
                ulong run = snap.Runs[r];
                int yTop = LodSection.RunYTop(run);
                int yBottom = LodSection.RunYBottom(run);
                int deltaTop = r == start ? yTop - prevFirstTop : yTop - prevBottom;
                if (r == start) prevFirstTop = yTop;
                prevBottom = yBottom;
                topDeltaBytes += VarintByteLength(ZigZagEncode(deltaTop));
                thicknessBytes += VarintByteLength(ZigZagEncode(yTop - yBottom));
            }
        }

        long v5Unpacked = paletteBytes
            + colCountBytes
            + (long)runTotal * paletteWidth
            + sizeof(uint)
            + topDeltaBytes
            + thicknessBytes
            + bitmaskBytes
            + variantBytes
            + litBytes;
        if (v5Unpacked <= 0 || v5Unpacked > MaxUnpackedSectionBytes) return null;

        int payloadLen = (int)v5Unpacked;
        byte[] scratch = LodZstdCodec.RentEncodeScratch(payloadLen);
        Span<byte> buf = scratch.AsSpan(0, payloadLen);
        int pos = 0;

        // 1. Palette
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, sizeof(ushort)), (ushort)paletteCount);
        pos += sizeof(ushort);
        for (int i = 0; i < paletteCount; i++)
        {
            string code = snap.PaletteCodes[i];
            int utf8Len = Encoding.UTF8.GetByteCount(code);
            WriteVarint(buf, ref pos, (uint)utf8Len);
            if (utf8Len > 0)
            {
                Encoding.UTF8.GetBytes(code, buf.Slice(pos, utf8Len));
                pos += utf8Len;
            }
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, sizeof(int)), snap.PaletteColors[i]);
            pos += sizeof(int);
            buf[pos++] = snap.PaletteFlags[i];
        }

        // 2. Column run counts (1 byte for 0..254, 0xFF + uint16 LE for 255..4096)
        for (int col = 0; col < total; col++)
        {
            int count = snap.RunCount(col);
            if (count < 255)
            {
                buf[pos++] = (byte)count;
            }
            else
            {
                buf[pos++] = 255;
                BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, sizeof(ushort)), (ushort)count);
                pos += sizeof(ushort);
            }
        }

        // 3. SoA run streams: paletteIds | uint32 topDeltaBytes | topDelta | thickness
        int palOff = pos;
        int topLenOff = palOff + runTotal * paletteWidth;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(topLenOff, sizeof(uint)), (uint)topDeltaBytes);
        int topOff = topLenOff + sizeof(uint);
        int thickOff = topOff + (int)topDeltaBytes;

        prevFirstTop = 0;
        for (int col = 0; col < total; col++)
        {
            int start = snap.ColumnStart[col];
            int end = snap.ColumnStart[col + 1];
            int prevBottom = 0;
            for (int r = start; r < end; r++)
            {
                ulong run = snap.Runs[r];
                int palId = (int)(run >> 28);
                if (paletteWidth == 1)
                {
                    buf[palOff++] = (byte)palId;
                }
                else
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(palOff, sizeof(ushort)), (ushort)palId);
                    palOff += sizeof(ushort);
                }

                int yTop = LodSection.RunYTop(run);
                int yBottom = LodSection.RunYBottom(run);
                int deltaTop = r == start ? yTop - prevFirstTop : yTop - prevBottom;
                if (r == start) prevFirstTop = yTop;
                prevBottom = yBottom;

                WriteVarint(buf, ref topOff, ZigZagEncode(deltaTop));
                WriteVarint(buf, ref thickOff, ZigZagEncode(yTop - yBottom));
            }
        }
        pos = thickOff;

        // 4. Bitmasks (captured, snowStateObserved, snowCovered)
        Span<byte> capturedSpan = buf.Slice(pos, capturedBytes);
        capturedSpan.Clear();
        for (int i = 0; i < total; i++)
        {
            if (snap.Captured[i]) capturedSpan[i >> 3] |= (byte)(1 << (i & 7));
        }
        pos += capturedBytes;

        Span<byte> snowObservedSpan = buf.Slice(pos, LodSection.SnowStateObservedByteCount);
        snowObservedSpan.Clear();
        int obsWords = Math.Min(snap.SnowStateObservedBits.Length, LodSection.SnowStateObservedWordCount);
        for (int i = 0; i < obsWords; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(
                snowObservedSpan.Slice(i * sizeof(ulong), sizeof(ulong)),
                snap.SnowStateObservedBits[i]);
        }
        pos += LodSection.SnowStateObservedByteCount;

        Span<byte> snowCoveredSpan = buf.Slice(pos, LodSection.SnowStateObservedByteCount);
        snowCoveredSpan.Clear();
        int covWords = Math.Min(snap.SnowCoveredBits.Length, LodSection.SnowStateObservedWordCount);
        for (int i = 0; i < covWords; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(
                snowCoveredSpan.Slice(i * sizeof(ulong), sizeof(ulong)),
                snap.SnowCoveredBits[i]);
        }
        pos += LodSection.SnowStateObservedByteCount;

        // 5. Palette variants
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, sizeof(ushort)), (ushort)variantCount);
        pos += sizeof(ushort);
        for (int i = 0; i < snap.PaletteVariants.Length; i++)
        {
            if (snap.PaletteVariants[i] is not { } variant) continue;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, sizeof(ushort)), (ushort)i);
            pos += sizeof(ushort);
            int utf8Len = Encoding.UTF8.GetByteCount(variant);
            WriteVarint(buf, ref pos, (uint)utf8Len);
            if (utf8Len > 0)
            {
                Encoding.UTF8.GetBytes(variant, buf.Slice(pos, utf8Len));
                pos += utf8Len;
            }
        }

        // 6. Block light
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, sizeof(ushort)), (ushort)litCount);
        pos += sizeof(ushort);
        if (litCount > 0 && snap.BlockLight is { } blockLight)
        {
            int lightLen = Math.Min(blockLight.Length, total);
            for (int col = 0; col < lightLen; col++)
            {
                ushort value = blockLight[col];
                if (value == 0) continue;
                BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, sizeof(ushort)), (ushort)col);
                pos += sizeof(ushort);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, sizeof(ushort)), value);
                pos += sizeof(ushort);
            }
        }

        if (pos != payloadLen) return null;
        byte[]? v5 = LodZstdCodec.TryCompressV5Blob(buf);
        // Enforce the exact same decompression-ratio limit on write that DeserializeV5Core
        // enforces on read, so a highly repetitive section never writes a row its own reader refuses.
        if (v5 == null || ExceedsDecompressionRatio(payloadLen, v5.Length - V5HeaderBytes))
            return null;
        return v5;
    }

    static bool ExceedsDecompressionRatio(long unpackedBytes, int compressedFrameBytes) =>
        unpackedBytes > (long)compressedFrameBytes * MaxDecompressionRatio + DecompressionRatioAllowanceBytes;

    /// <summary>
    /// Validate limits shared by both the format-4 and format-5 readers before committing a row
    /// in <see cref="SaveBatch"/>, so an invalid snapshot can neither overwrite a readable row
    /// nor abort the rest of a checkpoint batch.
    /// </summary>
    internal static bool TryValidateReadableLimits(LodSaveSnapshot snap, out string? reason)
    {
        reason = null;
        int total = LodSection.GridSize * LodSection.GridSize;
        int paletteCount = snap.PaletteCodes.Length;
        if (paletteCount > ushort.MaxValue)
        {
            reason = $"palette count {paletteCount} exceeds {ushort.MaxValue}";
            return false;
        }
        if (snap.PaletteColors.Length < paletteCount
            || snap.PaletteFlags.Length < paletteCount
            || snap.ColumnStart.Length < total + 1
            || snap.Captured.Length < total)
        {
            reason = "snapshot arrays are truncated";
            return false;
        }

        long paletteBytes = sizeof(ushort);
        for (int i = 0; i < paletteCount; i++)
        {
            int utf8Len = Encoding.UTF8.GetByteCount(snap.PaletteCodes[i]);
            if (utf8Len > MaxBlockCodeBytes)
            {
                reason = $"palette code {i} ({utf8Len} bytes) exceeds {MaxBlockCodeBytes}";
                return false;
            }
            paletteBytes += VarintByteLength((uint)utf8Len) + utf8Len + sizeof(int) + 1;
        }

        int runTotal = 0;
        for (int col = 0; col < total; col++)
        {
            int count = snap.RunCount(col);
            if (count < 0 || count > MaxRunsPerColumn)
            {
                reason = $"column {col} run count {count} outside 0..{MaxRunsPerColumn}";
                return false;
            }
            runTotal += count;
        }
        if (snap.Runs.Length != runTotal)
        {
            reason = "run array length disagrees with column counts";
            return false;
        }

        long variantBytes = sizeof(ushort);
        for (int i = 0; i < snap.PaletteVariants.Length; i++)
        {
            if (snap.PaletteVariants[i] is not { } variant) continue;
            if (i >= paletteCount)
            {
                reason = $"variant index {i} outside palette size {paletteCount}";
                return false;
            }
            int utf8Len = Encoding.UTF8.GetByteCount(variant);
            if (utf8Len <= 0 || utf8Len > MaxVariantBytes)
            {
                reason = $"variant {i} ({utf8Len} bytes) outside 1..{MaxVariantBytes}";
                return false;
            }
            variantBytes += sizeof(ushort) + VarintByteLength((uint)utf8Len) + utf8Len;
        }

        int litCount = 0;
        if (snap.BlockLight is { } light)
        {
            int lightLen = Math.Min(light.Length, total);
            for (int col = 0; col < lightLen; col++)
                if (light[col] != 0) litCount++;
        }
        long litBytes = sizeof(ushort) + litCount * 4L;
        long bitmaskBytes = (total / 8) + 2L * LodSection.SnowStateObservedByteCount;
        long projectedV4 = paletteBytes
            + total * (long)sizeof(ushort)
            + (long)runTotal * sizeof(ulong)
            + bitmaskBytes
            + variantBytes
            + litBytes;
        if (projectedV4 > MaxUnpackedSectionBytes)
        {
            reason = $"unpacked section size {projectedV4} exceeds {MaxUnpackedSectionBytes}";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Transcode a format-5 blob into a format-4 blob without touching the block registry.
    /// Used by the server-assist reader thread when serving 0.5.3 clients that only understand
    /// format 4. Returns null if the input is not a valid format-5 blob.
    /// </summary>
    public static byte[]? TranscodeV5ToV4(byte[] v5Blob)
    {
        if (v5Blob == null || v5Blob.Length < V5HeaderBytes || v5Blob[0] != CurrentBlobFormatVersion)
            return null;

        LodSection? section = DeserializeV5Core(v5Blob, world: null, store: null);
        if (section == null) return null;

        int count = section.Palette.Count;
        string[] codes = section.PendingPaletteCodes ?? Array.Empty<string>();
        if (codes.Length != count) return null;

        var colors = new int[count];
        var flags = new byte[count];
        string?[] variants = Array.Empty<string?>();
        for (int i = 0; i < count; i++)
        {
            LodPaletteEntry e = section.Palette[i];
            colors[i] = e.Color;
            flags[i] = e.Flags;
            if (e.Variant != null)
            {
                if (variants.Length == 0) variants = new string?[count];
                variants[i] = e.Variant;
            }
        }

        var snap = new LodSaveSnapshot
        {
            PaletteCodes = codes,
            PaletteColors = colors,
            PaletteFlags = flags,
            PaletteVariants = variants,
            Runs = section.Runs,
            ColumnStart = section.ColumnStart,
            Captured = section.Captured,
            SnowStateObservedBits = section.SnowStateObservedBits,
            SnowCoveredBits = section.SnowCoveredBits,
            BlockLight = section.BlockLight,
        };
        return SerializeV4(snap);
    }

    static uint ZigZagEncode(int value) => (uint)((value << 1) ^ (value >> 31));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int ZigZagDecode(uint value) => (int)(value >> 1) ^ -(int)(value & 1u);

    static int VarintByteLength(uint value)
    {
        int len = 1;
        while (value >= 0x80u)
        {
            value >>= 7;
            len++;
        }
        return len;
    }

    static void WriteVarint(Span<byte> dst, ref int pos, uint value)
    {
        while (value >= 0x80u)
        {
            dst[pos++] = (byte)(value | 0x80u);
            value >>= 7;
        }
        dst[pos++] = (byte)value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool TryReadCanonicalVarint(ReadOnlySpan<byte> src, ref int pos, int maxBytes, out uint value)
    {
        value = 0;
        int shift = 0;
        for (int i = 0; i < maxBytes; i++)
        {
            if (pos >= src.Length) return false;
            byte b = src[pos++];
            if (i == 4 && (b & 0xF0) != 0) return false;
            value |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return i == 0 || b != 0;
            }
            shift += 7;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool TryReadCanonicalZigZag3(ReadOnlySpan<byte> src, ref int pos, out int value)
    {
        if (!TryReadCanonicalVarint(src, ref pos, maxBytes: 3, out uint raw))
        {
            value = 0;
            return false;
        }
        value = ZigZagDecode(raw);
        return true;
    }

    /// <summary>
    /// What one section may unpack to. Real sections come to a few MB at most (a busy level-0
    /// section holds well under a million runs); these bounds only refuse a blob that claims
    /// more, as one crafted by a hostile server would (pre-release review S4). Before them the
    /// run array was allocated from the blob's own counts, up to 268 million entries (2 GB),
    /// before a byte of it had been read.
    /// </summary>
    internal const int MaxUnpackedSectionBytes = 64 * 1024 * 1024;

    /// <summary>Runs one column may claim: each covers at least one block of height.</summary>
    internal const int MaxRunsPerColumn = 4096;

    /// <summary>Bytes one palette block code may claim; real codes such as "game:soil-medium-normal" are tens.</summary>
    internal const int MaxBlockCodeBytes = 1024;

    /// <summary>Bytes one palette variant may claim; real ones such as "pinkapple:flowering" are tens.</summary>
    internal const int MaxVariantBytes = 128;

    /// <param name="world">Null to defer block-id resolution to the main thread.</param>
    LodSection? Deserialize(byte[] blob, IWorldAccessor? world)
    {
        if (blob == null || blob.Length < 2) return null;
        return blob[0] switch
        {
            LegacyBlobFormatVersion => DeserializeV4(blob, world),
            CurrentBlobFormatVersion => DeserializeV5Core(blob, world, this),
            _ => null,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static LodSection? DeserializeV5Core(byte[] blob, IWorldAccessor? world, LodStore? store)
    {
        if (blob.Length < V5HeaderBytes || blob[0] != CurrentBlobFormatVersion) return null;

        uint uncompressedLenU = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(1, sizeof(uint)));
        if (uncompressedLenU == 0 || uncompressedLenU > MaxUnpackedSectionBytes) return null;

        ReadOnlySpan<byte> frame = blob.AsSpan(V5HeaderBytes);
        if (ExceedsDecompressionRatio(uncompressedLenU, frame.Length)) return null;
        if (!LodZstdCodec.TryPeekFrameContentSize(frame, out ulong frameSize)
            || frameSize != uncompressedLenU)
            return null;

        int payloadLen = (int)uncompressedLenU;
        byte[] scratch = LodZstdCodec.RentDecodeScratch(payloadLen);
        Span<byte> payloadBuf = scratch.AsSpan(0, payloadLen);
        if (!LodZstdCodec.TryDecompressExact(frame, payloadBuf)) return null;

        try
        {
            ReadOnlySpan<byte> payload = payloadBuf;
            int pos = 0;

            if (pos + sizeof(ushort) > payload.Length) return null;
            int paletteCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos, sizeof(ushort)));
            pos += sizeof(ushort);

            var section = new LodSection();
            string[]? deferredCodes = world == null ? new string[paletteCount] : null;
            long projectedV4 = sizeof(ushort);

            for (int i = 0; i < paletteCount; i++)
            {
                if (!TryReadCanonicalVarint(payload, ref pos, maxBytes: 5, out uint codeBytesU)
                    || codeBytesU > MaxBlockCodeBytes)
                    return null;

                int codeBytes = (int)codeBytesU;
                if (codeBytes > payload.Length - pos - (sizeof(int) + 1)) return null;

                string code = codeBytes == 0
                    ? ""
                    : StrictUtf8.GetString(payload.Slice(pos, codeBytes));
                pos += codeBytes;

                int color = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(pos, sizeof(int)));
                pos += sizeof(int);
                byte flags = payload[pos++];
                projectedV4 += VarintByteLength(codeBytesU) + codeBytes + sizeof(int) + 1;

                int blockId = 0;
                if (deferredCodes != null)
                {
                    deferredCodes[i] = code;
                }
                else if (code.Length > 0 && store != null && !store.blockIdByCode.TryGetValue(code, out blockId))
                {
                    blockId = store.LookUpBlockId(code, RegistryLookup(world!));
                }

                section.Palette.Add(new LodPaletteEntry { BlockId = blockId, Color = color, Flags = flags });
                if (deferredCodes == null) store?.Reclassify(section, section.Palette.Count - 1, blockId);
            }

            section.PendingPaletteCodes = deferredCodes;

            int total = LodSection.GridSize * LodSection.GridSize;
            int runTotal = 0;
            for (int col = 0; col < total; col++)
            {
                if (pos >= payload.Length) return null;
                int count = payload[pos++];
                if (count == 255)
                {
                    if (pos + sizeof(ushort) > payload.Length) return null;
                    count = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos, sizeof(ushort)));
                    pos += sizeof(ushort);
                    if (count < 255 || count > MaxRunsPerColumn) return null;
                }
                else if (count > MaxRunsPerColumn)
                {
                    return null;
                }

                section.ColumnStart[col] = runTotal;
                runTotal += count;
            }
            section.ColumnStart[total] = runTotal;

            if (runTotal > 0 && paletteCount == 0) return null;

            int paletteWidth = paletteCount <= 256 ? 1 : 2;
            int capturedByteCount = total / 8;
            long fixedTailMin = sizeof(uint)
                + capturedByteCount
                + 2L * LodSection.SnowStateObservedByteCount
                + 2L * sizeof(ushort);
            long minRunBytes = (long)runTotal * (paletteWidth + 2L);
            if (minRunBytes + fixedTailMin > payload.Length - pos) return null;

            projectedV4 += total * (long)sizeof(ushort)
                + (long)runTotal * sizeof(ulong)
                + capturedByteCount
                + 2L * LodSection.SnowStateObservedByteCount
                + 2L * sizeof(ushort);
            if ((long)runTotal * sizeof(ulong) > MaxUnpackedSectionBytes
                || projectedV4 > MaxUnpackedSectionBytes)
                return null;

            int paletteStreamBytes = runTotal * paletteWidth;
            ReadOnlySpan<byte> paletteSpan = payload.Slice(pos, paletteStreamBytes);
            pos += paletteStreamBytes;

            uint topDeltaBytesU = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(pos, sizeof(uint)));
            pos += sizeof(uint);
            long minAfterTopDelta = (long)runTotal
                + capturedByteCount
                + 2L * LodSection.SnowStateObservedByteCount
                + 2L * sizeof(ushort);
            if (topDeltaBytesU < (uint)runTotal
                || (long)topDeltaBytesU + minAfterTopDelta > payload.Length - pos)
                return null;

            ReadOnlySpan<byte> topDeltaSpan = payload.Slice(pos, (int)topDeltaBytesU);
            pos += (int)topDeltaBytesU;

            ulong[] runs = runTotal == 0 ? Array.Empty<ulong>() : new ulong[runTotal];
            int topPos = 0;
            int prevFirstTop = 0;
            for (int col = 0; col < total; col++)
            {
                int start = section.ColumnStart[col];
                int end = section.ColumnStart[col + 1];
                int prevBottom = 0;
                for (int r = start; r < end; r++)
                {
                    int palId = paletteWidth == 1
                        ? paletteSpan[r]
                        : BinaryPrimitives.ReadUInt16LittleEndian(paletteSpan.Slice(r * sizeof(ushort), sizeof(ushort)));
                    if (palId >= paletteCount) return null;

                    if (!TryReadCanonicalZigZag3(topDeltaSpan, ref topPos, out int deltaTop)) return null;
                    if (!TryReadCanonicalZigZag3(payload, ref pos, out int thickness)) return null;

                    int yTop = r == start ? prevFirstTop + deltaTop : prevBottom + deltaTop;
                    if ((uint)yTop > MaxRunHeight) return null;
                    int yBottom = yTop - thickness;
                    if ((uint)yBottom > MaxRunHeight) return null;

                    if (r == start) prevFirstTop = yTop;
                    prevBottom = yBottom;
                    runs[r] = LodSection.PackRun(palId, yTop, yBottom);
                }
            }
            if (topPos != topDeltaSpan.Length) return null;
            section.Runs = runs;

            if (pos + capturedByteCount + 2 * LodSection.SnowStateObservedByteCount + 2 * sizeof(ushort) > payload.Length)
                return null;

            ReadOnlySpan<byte> capturedBits = payload.Slice(pos, capturedByteCount);
            pos += capturedByteCount;
            for (int i = 0; i < total; i++)
            {
                if ((capturedBits[i >> 3] & (1 << (i & 7))) != 0)
                {
                    section.Captured[i] = true;
                    section.CapturedColumns++;
                }
            }

            ReadOnlySpan<byte> snowObservedBits = payload.Slice(pos, LodSection.SnowStateObservedByteCount);
            pos += LodSection.SnowStateObservedByteCount;
            for (int i = 0; i < LodSection.SnowStateObservedWordCount; i++)
            {
                section.SnowStateObservedBits[i] = BinaryPrimitives.ReadUInt64LittleEndian(
                    snowObservedBits.Slice(i * sizeof(ulong), sizeof(ulong)));
            }

            ReadOnlySpan<byte> snowCoveredBits = payload.Slice(pos, LodSection.SnowStateObservedByteCount);
            pos += LodSection.SnowStateObservedByteCount;
            for (int i = 0; i < LodSection.SnowStateObservedWordCount; i++)
            {
                section.SnowCoveredBits[i] = BinaryPrimitives.ReadUInt64LittleEndian(
                    snowCoveredBits.Slice(i * sizeof(ulong), sizeof(ulong)));
            }

            int variants = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos, sizeof(ushort)));
            pos += sizeof(ushort);
            if (variants > paletteCount) return null;
            if (variants > 0)
            {
                var seenVariants = new HashSet<int>(variants);
                for (int i = 0; i < variants; i++)
                {
                    if (pos + sizeof(ushort) > payload.Length) return null;
                    int index = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos, sizeof(ushort)));
                    pos += sizeof(ushort);
                    if (index >= paletteCount || !seenVariants.Add(index)) return null;

                    if (!TryReadCanonicalVarint(payload, ref pos, maxBytes: 5, out uint variantBytesU)
                        || variantBytesU == 0 || variantBytesU > MaxVariantBytes)
                        return null;

                    int variantBytes = (int)variantBytesU;
                    if (variantBytes > payload.Length - pos) return null;
                    string variant = StrictUtf8.GetString(payload.Slice(pos, variantBytes));
                    pos += variantBytes;
                    projectedV4 += sizeof(ushort) + VarintByteLength(variantBytesU) + variantBytes;

                    LodPaletteEntry e = section.Palette[index];
                    e.Variant = variant;
                    section.Palette[index] = e;
                    if (deferredCodes == null) store?.Reclassify(section, index, e.BlockId);
                }
            }

            if (pos + sizeof(ushort) > payload.Length) return null;
            int lit = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos, sizeof(ushort)));
            pos += sizeof(ushort);
            if (lit > total || (long)lit * 4 > payload.Length - pos) return null;
            projectedV4 += lit * 4L;
            if (projectedV4 > MaxUnpackedSectionBytes) return null;

            if (lit > 0)
            {
                Span<ulong> seenCols = stackalloc ulong[total / 64];
                seenCols.Clear();
                var light = new ushort[total];
                for (int i = 0; i < lit; i++)
                {
                    int col = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos, sizeof(ushort)));
                    pos += sizeof(ushort);
                    ushort value = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos, sizeof(ushort)));
                    pos += sizeof(ushort);
                    if (col >= total) return null;
                    ulong bit = 1UL << (col & 63);
                    if ((seenCols[col >> 6] & bit) != 0) return null;
                    seenCols[col >> 6] |= bit;
                    light[col] = value;
                }
                section.BlockLight = light;
            }

            // Optional trailing bytes within uncompressedLen are tolerated up to a bounded ceiling
            // for forward-compatible tails while rejecting zero-padded decompression bombs.
            if (payload.Length - pos > MaxToleratedTrailingBytes) return null;
            return section;
        }
        catch (DecoderFallbackException)
        {
            // StrictUtf8 throws on malformed UTF-8 in palette codes or variants.
            // Let runtime resource failures (such as OutOfMemoryException) propagate so
            // callers never mistake allocation failure for on-disk corruption.
            return null;
        }
    }

    LodSection? DeserializeV4(byte[] blob, IWorldAccessor? world)
    {
        if (blob.Length < 2 || blob[0] != LegacyBlobFormatVersion) return null;

        try
        {
            using var ms = new MemoryStream(blob, 1, blob.Length - 1);
            using var deflate = new DeflateStream(ms, CompressionMode.Decompress);
            using var bounded = new LodBoundedReadStream(deflate, MaxUnpackedSectionBytes);
            using var r = new BinaryReader(bounded, Encoding.UTF8);

            var section = new LodSection();

            int paletteCount = r.ReadUInt16();
            string[]? deferredCodes = world == null ? new string[paletteCount] : null;

            for (int i = 0; i < paletteCount; i++)
            {
                // BinaryWriter.Write(string)'s own layout, read with a ceiling: the length
                // prefix is the blob's claim, and ReadString would believe a gigabyte of it.
                int codeBytes = r.Read7BitEncodedInt();
                if (codeBytes < 0 || codeBytes > MaxBlockCodeBytes) return null;
                byte[] codeUtf8 = r.ReadBytes(codeBytes);
                if (codeUtf8.Length != codeBytes) return null;
                string code = Encoding.UTF8.GetString(codeUtf8);
                int color = r.ReadInt32();
                byte flags = r.ReadByte();

                int blockId = 0;
                if (deferredCodes != null)
                {
                    deferredCodes[i] = code;
                }
                else if (code.Length > 0 && !blockIdByCode.TryGetValue(code, out blockId))
                {
                    blockId = LookUpBlockId(code, RegistryLookup(world!));
                }
                section.Palette.Add(new LodPaletteEntry { BlockId = blockId, Color = color, Flags = flags });

                // Stored flags predate per-species tint slots (and can go stale if a game
                // update moves a block to a different colour map), so the live block is
                // the authority whenever we can resolve it here.
                if (deferredCodes == null) Reclassify(section, section.Palette.Count - 1, blockId);
            }

            section.PendingPaletteCodes = deferredCodes;

            int total = LodSection.GridSize * LodSection.GridSize;
            var counts = new ushort[total];
            bounded.ReadExactly(MemoryMarshal.AsBytes(counts.AsSpan()));
            if (!BitConverter.IsLittleEndian)
            {
                for (int col = 0; col < total; col++)
                    counts[col] = BinaryPrimitives.ReverseEndianness(counts[col]);
            }
            int runTotal = 0;
            for (int col = 0; col < total; col++)
            {
                if (counts[col] > MaxRunsPerColumn) return null;
                runTotal += counts[col];
            }

            // Checked before the array exists, against what the stream may still deliver.
            if ((long)runTotal * sizeof(ulong) > MaxUnpackedSectionBytes - bounded.Consumed) return null;
            section.Runs = runTotal == 0 ? Array.Empty<ulong>() : new ulong[runTotal];
            if (runTotal > 0)
            {
                bounded.ReadExactly(MemoryMarshal.AsBytes(section.Runs.AsSpan()));
                if (!BitConverter.IsLittleEndian)
                {
                    for (int i = 0; i < runTotal; i++)
                        section.Runs[i] = BinaryPrimitives.ReverseEndianness(section.Runs[i]);
                }
            }

            int offset = 0;
            for (int col = 0; col < total; col++)
            {
                section.ColumnStart[col] = offset;
                offset += counts[col];
            }
            section.ColumnStart[total] = offset;

            var capturedBits = r.ReadBytes(total / 8);
            if (capturedBits.Length != total / 8) return null;
            for (int i = 0; i < total; i++)
            {
                if ((capturedBits[i >> 3] & (1 << (i & 7))) != 0)
                {
                    section.Captured[i] = true;
                    section.CapturedColumns++;
                }
            }

            byte[] snowStateBits = r.ReadBytes(LodSection.SnowStateObservedByteCount);
            if (snowStateBits.Length != 0
                && snowStateBits.Length != LodSection.SnowStateObservedByteCount)
                return null;

            for (int i = 0; i < snowStateBits.Length / sizeof(ulong); i++)
            {
                section.SnowStateObservedBits[i] = BinaryPrimitives.ReadUInt64LittleEndian(
                    snowStateBits.AsSpan(i * sizeof(ulong), sizeof(ulong)));
            }

            byte[] snowCoveredBits = r.ReadBytes(LodSection.SnowStateObservedByteCount);
            if (snowCoveredBits.Length != 0
                && snowCoveredBits.Length != LodSection.SnowStateObservedByteCount)
                return null;

            if (snowCoveredBits.Length == 0)
            {
                // The 0.4.43 extension knew only that vanilla had been sampled. At mip
                // levels that bit could survive after the thin snow material vanished,
                // so it is not enough to assert bare ground. Retain terrain and fall back
                // to climate until a rolling authoritative recapture upgrades it.
                Array.Clear(section.SnowStateObservedBits);
            }
            else
            {
                for (int i = 0; i < snowCoveredBits.Length / sizeof(ulong); i++)
                {
                    section.SnowCoveredBits[i] = BinaryPrimitives.ReadUInt64LittleEndian(
                        snowCoveredBits.AsSpan(i * sizeof(ulong), sizeof(ulong)));
                }
            }

            // Absent on a row written before fruit trees had variants: its entries keep the
            // block's own look until the tree is next captured.
            byte[] variantCount = r.ReadBytes(sizeof(ushort));
            if (variantCount.Length == sizeof(ushort))
            {
                int variants = BinaryPrimitives.ReadUInt16LittleEndian(variantCount);
                if (variants > paletteCount) return null;
                for (int i = 0; i < variants; i++)
                {
                    int index = r.ReadUInt16();
                    int variantBytes = r.Read7BitEncodedInt();
                    if (index >= paletteCount || variantBytes <= 0 || variantBytes > MaxVariantBytes) return null;
                    byte[] variantUtf8 = r.ReadBytes(variantBytes);
                    if (variantUtf8.Length != variantBytes) return null;

                    LodPaletteEntry e = section.Palette[index];
                    e.Variant = Encoding.UTF8.GetString(variantUtf8);
                    section.Palette[index] = e;
                    if (deferredCodes == null) Reclassify(section, index, e.BlockId);
                }
            }

            // Absent on a row written before block light: its ground stays unlit until the
            // column is next captured.
            byte[] litCount = r.ReadBytes(sizeof(ushort));
            if (litCount.Length == sizeof(ushort))
            {
                int lit = BinaryPrimitives.ReadUInt16LittleEndian(litCount);
                if (lit > total) return null;
                if (lit > 0)
                {
                    var light = new ushort[total];
                    for (int i = 0; i < lit; i++)
                    {
                        int col = r.ReadUInt16();
                        if (col >= total) return null;
                        light[col] = r.ReadUInt16();
                    }
                    section.BlockLight = light;
                }
            }

            return section;
        }
        catch
        {
            return null;
        }
    }

    public override void Close()
    {
        lock (transactionLock)
        {
            Volatile.Write(ref closed, true);
            Volatile.Write(ref openGeneration, openGeneration + 1);
            upsertCmd?.Dispose();
            upsertCmd = null;
            sectionVersionCmd?.Dispose();
            sectionVersionCmd = null;
            loadOneCmd?.Dispose();
            loadOneCmd = null;
        }
        base.Close();
    }
}
