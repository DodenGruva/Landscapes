using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Server;
using VintageHorizons.Net;

namespace VintageHorizons;

/// <summary>What the savegame currently holds for one chunk column.</summary>
/// <param name="Fingerprint">Content hash over the column's chunk rows. Never zero when rows exist.</param>
/// <param name="Rows">How many vertical chunks the column holds.</param>
public readonly record struct LodColumnFingerprint(ulong Fingerprint, int Rows);

/// <summary>
/// Reads the savegame's own answers to "which columns exist?" and "has this column
/// changed?" through the private read path (terrain-change plan phase A2).
///
/// A fingerprint is sound here because <c>ServerSystemLoadAndSaveGame</c> writes only
/// chunks whose <c>DirtyForSaving</c> flag is set: an untouched chunk is never rewritten,
/// so its stored bytes stay byte-identical. That means a fingerprint can only produce a
/// false *positive* - reporting change when something the capture cannot see moved -
/// which costs an unnecessary load and never a wrong answer. Nothing here may cause a
/// claim about content; it may only cause work to be skipped, and only once that column's
/// capture has durably succeeded.
///
/// The fingerprint covers the landscape rather than the whole stored row. A chunk row also
/// carries light, creatures, other mods' chunk data and every block entity's private state,
/// none of which reaches a captured section: hashing them made a berry bush's growth timer
/// cost a reload. Measured offline on the owner's world over 25 days of play, dropping them
/// removes 17.8% of all flagged columns (13,754 to 11,307) and 36.7% of the flags a single
/// session produced, with no column flagged that a whole-row hash did not already flag.
///
/// What stays in: every block in the column, fluids, the contents of chiselled blocks - a
/// chisel has no colour of its own, so distant ruins are drawn from its materials - the
/// layer count and the structural markers, and anything the exclusion list does not name.
/// The list is exclusion rather than inclusion on purpose: a field a future game version
/// adds counts as a change until someone decides otherwise.
/// </summary>
public sealed class LodSavegameScan
{
    /// <summary>
    /// Chunk-position layout, shared by every terrain table. Verified against the engine's
    /// own saves: x in bits 0-21, dimension low in 22-26, z in 27-48, dimension high in
    /// 49-53, y in 54-62. <c>mapchunk</c> and <c>mapregion</c> use the same encoding with
    /// y = 0, which is why one decoder serves all three.
    /// </summary>
    const long ChunkMask = 0x3FFFFF;
    const long YMask = 0x1FF;
    const long DimensionLowMask = 0x1F;
    const long DimensionHighMask = 0x3E0;

    /// <summary>Blob bytes read at a time. Large enough to amortise the call, small enough to reuse.</summary>
    const int BlobBufferBytes = 64 * 1024;

    /// <summary>
    /// Protobuf fields of a stored chunk row, as the engine writes them. Only the ones this
    /// file names are interpreted; every other number is hashed without being understood.
    /// </summary>
    const int BlockEntitiesField = 8;
    const int MaxKnownField = 32;

    /// <summary>
    /// Fields dropped from the fingerprint because a captured section cannot show them:
    /// 2 block light, 3 light saturation, 5 entity count, 6 entities, 7 block-entity count,
    /// 9 mod data, 10 light positions, 11 server mod data, 14 decors, 17 blocks placed,
    /// 18 blocks removed.
    ///
    /// Decors are attached to blocks and the capture does not read them; the owner's call on
    /// 2026-09-20 was that ground gaining decor is being worked on for other reasons anyway,
    /// so a decor change alone is not worth a reload. Everything else here is state the
    /// distant view has never drawn.
    /// </summary>
    static readonly bool[] DroppedFields = BuildDroppedFields(2, 3, 5, 6, 7, 9, 10, 11, 14, 17, 18);

    readonly LodSavegameReader reader;

    /// <summary>
    /// Block-entity class codes whose contents the capture reads, as UTF-8 for comparison
    /// against the name each stored entry starts with. Empty means "keep every block entity",
    /// which is the pre-0.4.118 behaviour: without the registry this cannot tell a chiselled
    /// block from a chest, and silently dropping chisels would grey out distant ruins.
    /// </summary>
    readonly byte[][] captureBlockEntities;

    byte[] blobBuffer = new byte[BlobBufferBytes];

    public LodSavegameScan(LodSavegameReader reader,
        IReadOnlyCollection<string>? captureBlockEntityClasses = null)
    {
        this.reader = reader;
        captureBlockEntities = EncodeWatchedClasses(captureBlockEntityClasses);
    }

    /// <summary>
    /// The watched block-entity class codes as UTF-8, the form <see cref="HashRowBytes"/> compares
    /// stored names against. Null or empty means "keep every block entity".
    /// </summary>
    internal static byte[][] EncodeWatchedClasses(IReadOnlyCollection<string>? classes) =>
        classes == null
            ? Array.Empty<byte[]>()
            : classes
                .Where(name => !string.IsNullOrEmpty(name))
                .Select(System.Text.Encoding.UTF8.GetBytes)
                .ToArray();

    /// <summary>
    /// Whether the fingerprint watches a block-entity class: one whose stored contents the
    /// capture draws.
    ///
    /// A chiselled block (<c>BlockEntityMicroBlock</c> and every subclass, a mod's included):
    /// distant ruins are drawn from its materials. A fruit tree's foliage
    /// (<c>BlockEntityFruitTreeFoliage</c>, 0.5.4-dev.39): its state is bare, flowering, ripe or
    /// dead with the same block ids, and its stored attributes are that state, whether it was
    /// picked, its species and shape, nothing that ticks. Branches are left out on purpose: the
    /// trunk carries the tree's root, whose growth and climate timers are rewritten as the tree
    /// lives, and watching them would reload every visited fruit tree's column each session for
    /// nothing. A dead tree's wood follows its foliage, which dies with it.
    /// </summary>
    public static bool FingerprintWatches(Type type) =>
        typeof(Vintagestory.GameContent.BlockEntityMicroBlock).IsAssignableFrom(type)
        || typeof(Vintagestory.GameContent.BlockEntityFruitTreeFoliage).IsAssignableFrom(type);

    /// <summary>
    /// What a direct savegame import must read out of a stored block entity of this class: the
    /// same three kinds the live capture copies (<see cref="LodChiselStandIn.Collect"/>,
    /// <see cref="LodFruitTrees.Collect"/>), subclasses included.
    ///
    /// Deliberately not <see cref="FingerprintWatches"/>: the fingerprint leaves fruit tree
    /// branches out so a trunk's growth timers never cost a reload, but the import has to draw
    /// those trunks and branches, so it reads them. Keeping the two separate leaves the Rule 2
    /// fingerprint exactly as it was.
    /// </summary>
    public static LodCaptureEntityKind CaptureKindOf(Type type)
    {
        if (typeof(Vintagestory.GameContent.BlockEntityMicroBlock).IsAssignableFrom(type))
            return LodCaptureEntityKind.Chisel;
        if (typeof(Vintagestory.GameContent.BlockEntityFruitTreeFoliage).IsAssignableFrom(type))
            return LodCaptureEntityKind.FruitFoliage;
        if (typeof(Vintagestory.GameContent.BlockEntityFruitTreeBranch).IsAssignableFrom(type))
            return LodCaptureEntityKind.FruitBranch;
        return LodCaptureEntityKind.None;
    }

    /// <summary>Whether a direct import reads this block-entity class (<see cref="CaptureKindOf"/>).</summary>
    public static bool CaptureWatches(Type type) => CaptureKindOf(type) != LodCaptureEntityKind.None;

    static bool[] BuildDroppedFields(params int[] numbers)
    {
        var dropped = new bool[MaxKnownField];
        foreach (int number in numbers) dropped[number] = true;
        return dropped;
    }

    public static int PositionX(long position) => (int)(position & ChunkMask);
    public static int PositionZ(long position) => (int)((position >> 27) & ChunkMask);
    public static int PositionY(long position) => (int)((position >> 54) & YMask);

    /// <summary>
    /// Which dimension a row belongs to. Only zero is the ordinary world; the sweep must
    /// never treat another dimension's rows as overworld columns.
    /// </summary>
    public static int PositionDimension(long position) =>
        (int)(((position >> 22) & DimensionLowMask) + ((position >> 44) & DimensionHighMask));

    /// <summary>
    /// Fills <paramref name="into"/> with every column the savegame holds, replacing what
    /// 70,225 paced engine probes answer today. Returns false when the read path is
    /// unavailable or the read failed, and the caller must then fall back to probing.
    /// If requested, records positive evidence of generation completion in <paramref name="finished"/>.
    /// </summary>
    public bool ReadExistence(LodColumnMap into, Func<bool>? shouldStop = null, LodColumnMap? finished = null) =>
        reader.ReadTable("mapchunk", finished == null ? "" : ", data", row =>
        {
            long position = row.GetInt64(0);
            if (PositionDimension(position) != 0) return;
            int cx = PositionX(position), cz = PositionZ(position);
            into.Add(cx, cz);
            if (finished == null || row.IsDBNull(1)
                || row.GetBytes(1, 0, null, 0, 0) > LodSavegameImportReader.DefaultMaxChunkRowBytes) return;

            int length = ReadBlob(row);
            if (LodSavegameColumnDecoder.TryReadMapChunkPass(blobBuffer.AsSpan(0, length), out int pass)
                && pass == (int)EnumWorldGenPass.Done)
                finished.Add(cx, cz);
        }, shouldStop);

    /// <summary>
    /// Accumulates one fingerprint per chunk column over the whole <c>chunk</c> table.
    ///
    /// Each row's hash is mixed with its own y before being combined into the column, and
    /// the rows are counted, so the result is sensitive to which layers are present without
    /// needing them in order. That matters: position order is y-major and scatters each
    /// column's rows across the whole table. It is also the table's own row order, so the
    /// batched read (<see cref="LodSavegameReader.ReadTable"/>) is still one sequential pass.
    /// </summary>
    public bool ReadFingerprints(Dictionary<long, LodColumnFingerprint> into,
        Func<bool>? shouldStop = null)
    {
        return reader.ReadTable("chunk", ", data", row =>
        {
            long position = row.GetInt64(0);
            if (PositionDimension(position) != 0) return;

            // Mixing y in makes the per-column combination order-independent while still
            // distinguishing a column that gained or lost a layer at a particular height.
            ulong rowHash = MixRowIntoColumn(position, HashRow(row));

            long key = LodColumnMap.Key(PositionX(position), PositionZ(position));
            if (into.TryGetValue(key, out LodColumnFingerprint existing))
            {
                into[key] = new LodColumnFingerprint(
                    existing.Fingerprint ^ rowHash, existing.Rows + 1);
            }
            else
            {
                into[key] = new LodColumnFingerprint(rowHash, 1);
            }
        }, shouldStop);
    }

    /// <summary>
    /// Fingerprints one column by asking for its rows directly, for the background audit.
    ///
    /// A column's chunk rows are scattered through the table because y occupies the high
    /// bits of the position, so this asks for each of its vertical positions by primary key
    /// rather than scanning. Random point lookups measured 13,990/s against a sequential
    /// scan's 12,536/s, so a handful of keyed lookups is the cheap way to re-examine a few
    /// columns without re-reading the world.
    ///
    /// The accumulation is identical to <see cref="ReadFingerprints"/>, so the two are
    /// directly comparable - which is the entire point of an audit.
    /// </summary>
    public bool FingerprintColumn(int cx, int cz, int chunksY, out LodColumnFingerprint print)
    {
        print = default;
        if (chunksY <= 0) return false;

        var positions = new List<string>(chunksY);
        var parameters = new List<(string Name, long Value)>(chunksY);
        for (int y = 0; y < chunksY; y++)
        {
            string name = "$p" + y;
            positions.Add(name);
            parameters.Add((name, Index(cx, y, cz)));
        }

        ulong accumulated = 0;
        int rows = 0;
        bool ok = reader.Read(
            "SELECT position, data FROM chunk WHERE position IN (" + string.Join(",", positions) + ");",
            row =>
            {
                long position = row.GetInt64(0);
                if (PositionDimension(position) != 0) return;
                accumulated ^= MixRowIntoColumn(position, HashRow(row));
                rows++;
            },
            parameters: parameters);

        if (!ok) return false;
        print = new LodColumnFingerprint(accumulated, rows);
        return true;
    }

    /// <summary>The engine's packed chunk position for dimension zero.</summary>
    public static long Index(int x, int y, int z) =>
        ((long)x & ChunkMask) | (((long)z & ChunkMask) << 27) | (((long)y & YMask) << 54);

    /// <summary>
    /// Folds the row count into the accumulated hash. Callers compare this, not the raw
    /// accumulator, so two columns whose rows happened to cancel under XOR still differ
    /// when their layer counts do.
    /// </summary>
    public static ulong Seal(LodColumnFingerprint column) =>
        Mix(column.Fingerprint ^ Mix((ulong)column.Rows + 0xD6E8FEB86659FD93UL));

    /// <summary>
    /// Hashes one stored chunk row's landscape: every field except the ones a captured
    /// section cannot show, with the block-entity list reduced to the classes the capture
    /// actually reads.
    ///
    /// A row that does not parse as the shape described here is hashed whole. That is both
    /// the old behaviour and the safe direction: an unreadable row then reports change on
    /// every pass, which costs loads rather than correctness.
    /// </summary>
    ulong HashRow(SqliteDataReader row)
    {
        if (row.IsDBNull(1)) return NullRowHash;

        int length = ReadBlob(row);
        return HashRowBytes(blobBuffer.AsSpan(0, length), captureBlockEntities);
    }

    /// <summary>What a stored row whose data is SQL NULL hashes to.</summary>
    internal static ulong NullRowHash => Mix(0xC2B2AE3D27D4EB4FUL);

    /// <summary>
    /// One stored chunk row's landscape hash, from bytes already in hand. The same function the
    /// whole-table and per-column fingerprints use, so a reader that has the row's bytes for
    /// another reason (the direct import) arrives at the identical value without asking the
    /// savegame twice.
    /// </summary>
    internal static ulong HashRowBytes(ReadOnlySpan<byte> blob, byte[][] watched)
    {
        var hash = new LodBlobHash();
        if (TryHashLandscape(blob, ref hash, watched)) return hash.Value;

        var whole = new LodBlobHash();
        whole.Add(blob);
        return whole.Value;
    }

    /// <summary>
    /// A row's hash as it joins its column: mixed with its own y, so the column's XOR is
    /// order-independent while still telling which layer changed.
    /// </summary>
    internal static ulong MixRowIntoColumn(long position, ulong rowHash) =>
        Mix(rowHash ^ Mix((ulong)PositionY(position) + 0x9E3779B97F4A7C15UL));

    /// <summary>
    /// The column contribution of one stored row: <see cref="HashRowBytes"/> (or the NULL hash)
    /// mixed with its y. XOR every contribution and count the rows to get the column's
    /// <see cref="LodColumnFingerprint"/>, exactly as <see cref="FingerprintColumn"/> does.
    /// </summary>
    internal static ulong RowContribution(long position, ReadOnlySpan<byte> blob, bool isNull, byte[][] watched) =>
        MixRowIntoColumn(position, isNull ? NullRowHash : HashRowBytes(blob, watched));

    /// <summary>Reads the whole blob into the reusable buffer and returns its length.</summary>
    int ReadBlob(SqliteDataReader row)
    {
        using Stream blob = row.GetStream(1);
        int length = 0;
        while (true)
        {
            if (length == blobBuffer.Length) Array.Resize(ref blobBuffer, blobBuffer.Length * 2);
            int read = blob.Read(blobBuffer, length, blobBuffer.Length - length);
            if (read <= 0) return length;
            length += read;
        }
    }

    /// <summary>
    /// Walks the row's top-level fields, adding the ones that describe the landscape. Returns
    /// false the moment the bytes stop making sense, leaving the caller to hash them whole;
    /// a partially fed hash is discarded rather than trusted.
    /// </summary>
    static bool TryHashLandscape(ReadOnlySpan<byte> blob, ref LodBlobHash hash, byte[][] watched)
    {
        int offset = 0;
        while (offset < blob.Length)
        {
            int start = offset;
            if (!TryReadVarint(blob, ref offset, out ulong tag)) return false;

            int number = (int)(tag >> 3);
            int wire = (int)(tag & 7);
            if (number == 0) return false;

            int payloadStart = offset;
            int payloadLength = 0;
            switch (wire)
            {
                case 0:
                    if (!TryReadVarint(blob, ref offset, out _)) return false;
                    break;
                case 1:
                    if (offset + 8 > blob.Length) return false;
                    offset += 8;
                    break;
                case 2:
                    if (!TryReadVarint(blob, ref offset, out ulong size)) return false;
                    if (size > (ulong)(blob.Length - offset)) return false;
                    payloadStart = offset;
                    payloadLength = (int)size;
                    offset += payloadLength;
                    break;
                case 5:
                    if (offset + 4 > blob.Length) return false;
                    offset += 4;
                    break;
                default:
                    // Groups and unassigned wire types. The engine writes none of them, and
                    // guessing at a length here would silently skip real content.
                    return false;
            }

            if (number < MaxKnownField && DroppedFields[number]) continue;

            if (number == BlockEntitiesField && wire == 2
                && !CaptureReads(blob.Slice(payloadStart, payloadLength), watched))
            {
                continue;
            }

            hash.Add(blob[start..offset]);
        }
        return true;
    }

    /// <summary>
    /// True when this stored block entity is one whose contents reach a captured section.
    ///
    /// The engine writes a block entity as its class code - a 7-bit encoded length then
    /// UTF-8, the shape <c>BinaryWriter.Write(string)</c> produces - followed by its tree
    /// attributes. Only the name is read here. An entry whose name cannot be read is kept,
    /// because the alternative is dropping something the capture may depend on.
    /// </summary>
    static bool CaptureReads(ReadOnlySpan<byte> entry, byte[][] watched)
    {
        if (watched.Length == 0) return true;
        if (!TryReadSevenBitLength(entry, out int nameStart, out int nameLength)) return true;

        ReadOnlySpan<byte> name = entry.Slice(nameStart, nameLength);
        foreach (byte[] candidate in watched)
        {
            if (name.SequenceEqual(candidate)) return true;
        }
        return false;
    }

    /// <summary>The length prefix .NET's BinaryWriter puts in front of a string.</summary>
    internal static bool TryReadSevenBitLength(ReadOnlySpan<byte> entry, out int start, out int length)
    {
        start = 0;
        length = 0;
        int value = 0, shift = 0, offset = 0;
        while (offset < entry.Length && shift <= 28)
        {
            byte piece = entry[offset++];
            value |= (piece & 0x7F) << shift;
            if (piece < 0x80)
            {
                if (value < 0 || value > entry.Length - offset) return false;
                start = offset;
                length = value;
                return true;
            }
            shift += 7;
        }
        return false;
    }

    internal static bool TryReadVarint(ReadOnlySpan<byte> blob, ref int offset, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (offset < blob.Length && shift <= 63)
        {
            byte piece = blob[offset++];
            if (shift == 63 && piece > 1) return false;
            value |= (ulong)(piece & 0x7F) << shift;
            if (piece < 0x80) return true;
            shift += 7;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Mix(ulong value)
    {
        // splitmix64's finaliser. Change detection, not security: what it has to do is
        // spread a one-bit input difference across the whole word, which it does.
        value ^= value >> 30;
        value *= 0xBF58476D1CE4E5B9UL;
        value ^= value >> 27;
        value *= 0x94D049BB133111EBUL;
        return value ^ (value >> 31);
    }
}

/// <summary>
/// A 64-bit content hash fed in arbitrary pieces, so a blob can be hashed while it streams
/// rather than after it has been copied into one array. Carries up to seven bytes between
/// calls so the result never depends on how the reads happened to split.
/// </summary>
internal struct LodBlobHash
{
    const ulong Prime = 0x9E3779B97F4A7C15UL;

    ulong state = 0xCBF29CE484222325UL;
    ulong carry;
    int carried;
    long length;

    public LodBlobHash() { }

    public void Add(ReadOnlySpan<byte> bytes)
    {
        length += bytes.Length;

        // Finish any partial word left by the previous piece first.
        while (carried > 0 && bytes.Length > 0)
        {
            carry |= (ulong)bytes[0] << (carried * 8);
            carried++;
            bytes = bytes[1..];
            if (carried == 8)
            {
                Absorb(carry);
                carry = 0;
                carried = 0;
            }
        }

        // The loop above only leaves a carry when this piece ran out mid-word. Falling
        // through would reset `carried` to the empty remainder below and silently drop
        // those bytes, which is exactly what feeding one byte at a time used to do.
        if (carried > 0) return;

        while (bytes.Length >= 8)
        {
            Absorb(BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            bytes = bytes[8..];
        }

        for (int i = 0; i < bytes.Length; i++)
        {
            carry |= (ulong)bytes[i] << (i * 8);
        }
        carried = bytes.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void Absorb(ulong word)
    {
        state ^= LodSavegameScan.Mix(word);
        state = BitOperations.RotateLeft(state, 27) * Prime + 0xFF51AFD7ED558CCDUL;
    }

    /// <summary>The hash of everything added so far, including a trailing partial word.</summary>
    public readonly ulong Value
    {
        get
        {
            ulong final = state;
            if (carried > 0)
            {
                // The partial word carries its own length, so trailing zero bytes cannot be
                // confused with a shorter blob.
                final ^= LodSavegameScan.Mix(carry ^ (ulong)carried);
            }
            return LodSavegameScan.Mix(final ^ (ulong)length);
        }
    }
}
