using System.Buffers.Binary;
using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace VintageHorizons;

/// <summary>Which of the block entities the capture reads a stored entry is (<see cref="LodSavegameScan.CaptureKindOf"/>).</summary>
public enum LodCaptureEntityKind : byte
{
    None,

    /// <summary><c>BlockEntityMicroBlock</c> or a subclass: drawn as its most visible material.</summary>
    Chisel,

    /// <summary><c>BlockEntityFruitTreeFoliage</c>: its season state picks the crown's look.</summary>
    FruitFoliage,

    /// <summary><c>BlockEntityFruitTreeBranch</c>: a trunk or branch, drawn as its species' bark.</summary>
    FruitBranch,
}

/// <summary>What decoding one stored column came to.</summary>
public enum EnumColumnDecodeOutcome
{
    /// <summary>Decoded completely; the column can be captured privately.</summary>
    Ok,

    /// <summary>
    /// Valid, but something here needs the game's own interpretation: an earlier generation
    /// pass, an older or newer compression version, or a block entity the capture reads whose
    /// stored form this decoder does not know. The game's loader handles the column.
    /// </summary>
    FallbackRequired,

    /// <summary>The map chunk or a chunk row is absent. Defer; never fill the gap.</summary>
    Missing,

    /// <summary>The bytes do not decode as the game writes them. Read again later, or defer.</summary>
    Corrupt,
}

/// <summary>
/// What a decoder needs to know about the world, fixed when the world's blocks are final and
/// shared read-only between decoders.
/// </summary>
public sealed class LodSavegameDecodeContext
{
    /// <summary>Vertical chunks in the world.</summary>
    public required int ChunksY;

    /// <summary>
    /// Stored block-entity class codes the capture reads, by kind, from the game's registry
    /// (<see cref="LodSavegameScan.CaptureKindOf"/>). Anything not named here is not read.
    /// </summary>
    public required IReadOnlyDictionary<string, LodCaptureEntityKind> EntityClasses;

    /// <summary>Whether a block id is a chisel block (the live capture's <c>IsChiselBlock</c>).</summary>
    public required System.Func<int, bool> IsChisel;

    /// <summary>Whether a material may stand in for a chisel (the live capture's <c>StandsInForChisel</c>).</summary>
    public required System.Func<int, bool> StandsInForChisel;
}

/// <summary>
/// One decoded palette layer, exactly as the game's <c>ChunkDataLayer</c> holds it: a palette
/// and <see cref="Bits"/> bit planes of 1,024 ints, read the way <c>GetUnsafe</c> reads them.
/// Private to the decoder that made it; nothing else ever writes it.
/// </summary>
public sealed class LodDecodedLayer
{
    public const int PlaneInts = 1024;

    readonly int[] palette;
    readonly int[] planes;

    /// <summary>Bits per entry. Zero reads as 0 everywhere, as the game's zero-bit layer does.</summary>
    public readonly int Bits;

    internal LodDecodedLayer(int[] palette, int bits, int[] planes)
    {
        this.palette = palette;
        Bits = bits;
        this.planes = planes;
    }

    /// <summary>The value at a chunk-local index ((y * 32 + z) * 32 + x).</summary>
    public int Get(int index3d)
    {
        int bits = Bits;
        if (bits == 0) return 0;
        int word = (index3d & 0x7FFF) >> 5;
        int shift = index3d & 31;
        int entry = 0;
        for (int i = 0, offset = word; i < bits; i++, offset += PlaneInts)
        {
            entry |= ((planes[offset] >> shift) & 1) << i;
        }
        return palette[entry];
    }

    internal long EstimatedBytes => (long)palette.Length * sizeof(int) + (long)planes.Length * sizeof(int);
}

/// <summary>One decoded 32³ chunk: its solid blocks, fluids and light, any of which may be absent.</summary>
public sealed class LodDecodedChunk
{
    public LodDecodedLayer? Blocks;
    public LodDecodedLayer? Fluids;
    public LodDecodedLayer? Light;

    /// <summary>The stored <c>EmptyBeforeSave</c> flag; informational, reads do not depend on it.</summary>
    public bool EmptyBeforeSave;

    public int Solid(int index3d) => Blocks?.Get(index3d) ?? 0;

    /// <summary><c>BlockLayersAccess.FluidOrSolid</c>: the fluid where there is one, else the solid block.</summary>
    public int FluidOrSolid(int index3d)
    {
        int fluid = Fluids?.Get(index3d) ?? 0;
        return fluid != 0 ? fluid : Solid(index3d);
    }

    /// <summary>The game's <c>ChunkData.ReadLight</c>: the low 16 bits, and saturation from bits 16-18.</summary>
    public ushort ReadLight(int index3d, out int saturation)
    {
        if (Light == null)
        {
            saturation = 0;
            return 0;
        }
        uint value = (uint)Light.Get(index3d);
        saturation = (int)((value >> 16) & 7);
        return (ushort)value;
    }
}

/// <summary>A stored chunk column decoded into private arrays, ready for <see cref="LodWorker.Capture"/>.</summary>
public sealed class LodDecodedColumn
{
    public int Cx, Cz;
    public required int ChunksY;
    public required ushort[] RainHeights;
    public required LodDecodedChunk[] Chunks;

    /// <summary>Chiselled blocks, as <see cref="LodChiselStandIn.Collect"/> would copy them; null when none.</summary>
    public List<LodChiselRecord>? Chisels;

    /// <summary>Fruit tree variants, as <see cref="LodFruitTrees.Collect"/> would copy them; null when none.</summary>
    public Dictionary<int, (int BlockId, string? Variant)>? Foliage;

    /// <summary>The Rule 2 fingerprint of the rows this was decoded from, when the reader had one.</summary>
    public LodColumnFingerprint Fingerprint;
    public bool FingerprintValid;

    public long EstimatedBytes;
}

/// <summary>
/// Decodes one stored chunk column - its <c>mapchunk</c> row and every vertical <c>chunk</c>
/// row - into private arrays, without the game's chunk objects (plan phase 2).
///
/// It reproduces what the game's own loader would hand the live capture, and nothing more:
/// the rain map and generation pass of <c>ServerMapChunk</c>; the solid, fluid and light layers
/// of <c>ServerChunk</c> as <c>ChunkData.DecompressFrom</c> builds them; and the stored state of
/// the three block-entity kinds capture reads. Where the bytes say something only the game can
/// interpret, the answer is <see cref="EnumColumnDecodeOutcome.FallbackRequired"/>, never a
/// guess.
///
/// Thread safety, from the decompiled 1.22.7 engine: <c>Compression</c>, <c>CompressionZSTD</c>
/// and <c>ChunkData</c> keep [ThreadStatic] scratch buffers and decompressor contexts, and
/// <c>ChunkDataLayer</c> draws its bit planes from the shared <c>ChunkDataPool</c>. None of that
/// is touched here. Frames go through <see cref="LodZstdCodec"/>, which checks a frame's declared
/// size before allocating and uses its own pooled native contexts, into this decoder's own
/// scratch. An instance belongs to one worker thread; decoders do not share state.
/// </summary>
public sealed class LodSavegameColumnDecoder
{
    const int ChunkSize = 32;
    const int ChunkCells = ChunkSize * ChunkSize * ChunkSize;
    const int ColumnCells = ChunkSize * ChunkSize;

    /// <summary>The compression version this decodes: the game writes 2 since 1.18 (<c>ServerChunk.ToBytes</c>).</summary>
    public const int SupportedCompressionVersion = 2;

    /// <summary>
    /// The game's own ceiling on bit planes per layer (<c>ChunkDataLayer.DATASLICES</c>): a
    /// palette of 2^15 entries.
    /// </summary>
    public const int MaxPlanes = 15;
    const int PlaneBytes = LodDecodedLayer.PlaneInts * sizeof(int);
    const int MaxPlaneBytes = MaxPlanes * PlaneBytes;
    const int MaxPaletteEntries = 1 << MaxPlanes;
    const int MaxPaletteBytes = MaxPaletteEntries * sizeof(int);

    /// <summary>Stored chunk fields, as <c>ServerChunk</c> declares them.</summary>
    const int BlocksField = 1, LightField = 2, LightSatField = 3, BlockEntitiesField = 8,
        EmptyBeforeSaveField = 13, CompressionVersionField = 15, LiquidsField = 16;

    /// <summary>Stored map chunk fields, as <c>ServerMapChunk</c> declares them.</summary>
    const int RainHeightMapField = 3, CurrentPassField = 4;

    /// <summary>The game's depth limit for nested attribute trees (<c>TreeAttribute.FromBytes</c>).</summary>
    const int MaxTreeDepth = 30;

    /// <summary>
    /// Geometry-derived chisel bounds: the cuboid format addresses at most 256 material slots
    /// (top byte) and a 16³ microblock holds at most 4,096 non-overlapping cuboids. Exceeding
    /// either falls back instead of allocating unbounded arrays or running quadratic scans.
    /// </summary>
    public const int MaxChiselMaterials = 256;
    public const int MaxChiselCuboids = 16 * 16 * 16;

    /// <summary>
    /// Maximum UTF-8 byte length a persisted palette variant survives in <see cref="LodStore"/>
    /// (128 bytes). Validated before caching in <see cref="LodFruitTrees"/>'s static table.
    /// </summary>
    public const int MaxVariantUtf8Bytes = 128;
    const int MaxFruitVariantSuffixBytes = 16; // ":flowering" / "twigs:n:" + axis

    /// <summary>Class codes that are not valid UTF-8 cannot name a registered class; they are skipped.</summary>
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    readonly LodSavegameDecodeContext context;
    readonly Dictionary<string, LodCaptureEntityKind> kinds;

    // This decoder's own scratch for decompressed frames: a layer's planes or palette.
    byte[] scratch = new byte[MaxPaletteBytes];

    public long ColumnsDecoded, Fallbacks, Corrupt, Missing;

    public LodSavegameColumnDecoder(LodSavegameDecodeContext context)
    {
        this.context = context;
        kinds = new Dictionary<string, LodCaptureEntityKind>(context.EntityClasses, StringComparer.Ordinal);
    }

    /// <summary>
    /// Decodes <paramref name="rows"/>. <paramref name="column"/> is set only for
    /// <see cref="EnumColumnDecodeOutcome.Ok"/>; <paramref name="reason"/> names anything else.
    /// </summary>
    public EnumColumnDecodeOutcome Decode(LodSavegameColumnRows rows, out LodDecodedColumn? column, out string reason) =>
        Decode(rows, out column, out reason, out _);

    internal EnumColumnDecodeOutcome Decode(LodSavegameColumnRows rows, out LodDecodedColumn? column,
        out string reason, out bool unfinishedPass)
    {
        EnumColumnDecodeOutcome outcome = DecodeCore(rows, out column, out reason, out unfinishedPass);
        switch (outcome)
        {
            case EnumColumnDecodeOutcome.Ok: ColumnsDecoded++; break;
            case EnumColumnDecodeOutcome.FallbackRequired: Fallbacks++; break;
            case EnumColumnDecodeOutcome.Corrupt: Corrupt++; break;
            case EnumColumnDecodeOutcome.Missing: Missing++; break;
        }
        if (outcome != EnumColumnDecodeOutcome.Ok) column = null;
        return outcome;
    }

    EnumColumnDecodeOutcome DecodeCore(LodSavegameColumnRows rows, out LodDecodedColumn? column,
        out string reason, out bool unfinishedPass)
    {
        column = null;
        unfinishedPass = false;
        int chunksY = context.ChunksY;
        if (rows.ChunksY != chunksY || rows.Chunks.Length != chunksY)
        {
            reason = $"the rows were read for a world {rows.ChunksY} chunks tall, not {chunksY}";
            return EnumColumnDecodeOutcome.Corrupt;
        }
        if (rows.MapChunk == null)
        {
            reason = "the column has no map chunk";
            return EnumColumnDecodeOutcome.Missing;
        }
        if (TryReadMapChunkPass(rows.MapChunk, out int quickPass) && quickPass != (int)EnumWorldGenPass.Done)
        {
            unfinishedPass = true;
            reason = $"the column stopped at generation pass {quickPass}, not {(int)EnumWorldGenPass.Done}";
            return EnumColumnDecodeOutcome.FallbackRequired;
        }
        for (int y = 0; y < chunksY; y++)
        {
            if (rows.Chunks[y] == null)
            {
                reason = $"chunk row {y} is missing";
                return EnumColumnDecodeOutcome.Missing;
            }
        }
        if (!LodZstdCodec.Available)
        {
            reason = "the game's zstd library is not available to the decoder";
            return EnumColumnDecodeOutcome.FallbackRequired;
        }

        EnumColumnDecodeOutcome map = DecodeMapChunk(rows.MapChunk, out ushort[]? rain, out int pass, out reason);
        if (map != EnumColumnDecodeOutcome.Ok) return map;
        if (pass != (int)EnumWorldGenPass.Done)
        {
            unfinishedPass = true;
            reason = $"the column stopped at generation pass {pass}, not {(int)EnumWorldGenPass.Done}";
            return EnumColumnDecodeOutcome.FallbackRequired;
        }

        var chunks = new LodDecodedChunk[chunksY];
        var entities = new List<(int ChunkY, int Offset, int Length)>();
        long bytes = rain!.Length * sizeof(ushort);
        for (int y = 0; y < chunksY; y++)
        {
            byte[] row = rows.Chunks[y]!;
            EnumColumnDecodeOutcome chunk = DecodeChunk(row, y, entities, out LodDecodedChunk? decoded, out reason);
            if (chunk != EnumColumnDecodeOutcome.Ok)
            {
                reason = $"chunk row {y}: {reason}";
                return chunk;
            }
            chunks[y] = decoded!;
            bytes += (decoded!.Blocks?.EstimatedBytes ?? 0) + (decoded.Fluids?.EstimatedBytes ?? 0)
                + (decoded.Light?.EstimatedBytes ?? 0);
        }

        var result = new LodDecodedColumn
        {
            Cx = rows.Cx,
            Cz = rows.Cz,
            ChunksY = chunksY,
            RainHeights = rain,
            Chunks = chunks,
            Fingerprint = rows.Fingerprint,
            FingerprintValid = rows.FingerprintValid,
        };

        EnumColumnDecodeOutcome found = CollectEntities(rows, entities, result, out reason);
        if (found != EnumColumnDecodeOutcome.Ok) return found;

        result.EstimatedBytes = bytes;
        column = result;
        reason = "";
        return EnumColumnDecodeOutcome.Ok;
    }

    // ---- ServerMapChunk ----

    /// <summary>Reads the generation pass from a well-framed map chunk. The last value wins.</summary>
    public static bool TryReadMapChunkPass(ReadOnlySpan<byte> blob, out int pass)
    {
        pass = 0;
        int offset = 0;
        while (offset < blob.Length)
        {
            if (!LodSavegameScan.TryReadVarint(blob, ref offset, out ulong tag)
                || (tag >> 3) == 0 || (tag >> 3) > 0x1FFFFFFF) return false;

            int wire = (int)(tag & 7);
            if ((tag >> 3) == CurrentPassField)
            {
                if (wire != 0 || !LodSavegameScan.TryReadVarint(blob, ref offset, out ulong value))
                    return false;
                pass = (int)value; // protobuf int32: the low 32 bits
            }
            else if (!TrySkipField(blob, ref offset, wire))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The rain map (field 3, exactly 1,024 heights) and generation pass (field 4; absent is 0,
    /// the protobuf default) of a stored map chunk. The game writes the heights as one varint
    /// each (<c>FastSerializer</c>); a packed run, which protobuf-net also accepts, is read too.
    /// </summary>
    public static EnumColumnDecodeOutcome DecodeMapChunk(ReadOnlySpan<byte> blob, out ushort[]? rain, out int pass,
        out string reason)
    {
        rain = null;
        pass = 0;
        var heights = new ushort[ColumnCells];
        int count = 0;
        bool overflow = false;
        int offset = 0;
        while (offset < blob.Length)
        {
            if (!LodSavegameScan.TryReadVarint(blob, ref offset, out ulong tag) || (tag >> 3) == 0 || (tag >> 3) > int.MaxValue)
            {
                reason = "the map chunk is not a protobuf message";
                return EnumColumnDecodeOutcome.Corrupt;
            }
            int number = (int)(tag >> 3);
            int wire = (int)(tag & 7);

            if (number == RainHeightMapField && wire == 0)
            {
                if (!LodSavegameScan.TryReadVarint(blob, ref offset, out ulong value) || value > ushort.MaxValue)
                {
                    reason = "a rain height is not a 16-bit value";
                    return EnumColumnDecodeOutcome.Corrupt;
                }
                if (count < ColumnCells) heights[count] = (ushort)value;
                else overflow = true;
                count++;
                continue;
            }
            if (number == RainHeightMapField && wire == 2)
            {
                if (!TryReadLength(blob, ref offset, out int length))
                {
                    reason = "the rain map's length runs past the row";
                    return EnumColumnDecodeOutcome.Corrupt;
                }
                ReadOnlySpan<byte> packed = blob.Slice(offset, length);
                offset += length;
                int inner = 0;
                while (inner < packed.Length)
                {
                    if (!LodSavegameScan.TryReadVarint(packed, ref inner, out ulong value) || value > ushort.MaxValue)
                    {
                        reason = "a packed rain height is not a 16-bit value";
                        return EnumColumnDecodeOutcome.Corrupt;
                    }
                    if (count < ColumnCells) heights[count] = (ushort)value;
                    else overflow = true;
                    count++;
                }
                continue;
            }
            if (number == CurrentPassField)
            {
                if (wire != 0 || !LodSavegameScan.TryReadVarint(blob, ref offset, out ulong value))
                {
                    reason = "the generation pass is not a varint";
                    return EnumColumnDecodeOutcome.Corrupt;
                }
                pass = (int)value; // protobuf int32: the low 32 bits
                continue;
            }
            if (!TrySkipField(blob, ref offset, wire))
            {
                reason = $"map chunk field {number} does not parse";
                return EnumColumnDecodeOutcome.Corrupt;
            }
        }

        if (count != ColumnCells || overflow)
        {
            reason = $"the map chunk holds {count} rain heights, not {ColumnCells}";
            return EnumColumnDecodeOutcome.Corrupt;
        }
        rain = heights;
        reason = "";
        return EnumColumnDecodeOutcome.Ok;
    }

    // ---- ServerChunk ----

    EnumColumnDecodeOutcome DecodeChunk(byte[] row, int chunkY, List<(int ChunkY, int Offset, int Length)> entities,
        out LodDecodedChunk? chunk, out string reason)
    {
        chunk = null;
        ReadOnlySpan<byte> blob = row;
        (int Offset, int Length) blocks = (-1, 0), light = (-1, 0), lightSat = (-1, 0), liquids = (-1, 0);
        int version = 0;
        bool emptyBeforeSave = false;
        int entityStart = entities.Count;

        int offset = 0;
        while (offset < blob.Length)
        {
            if (!LodSavegameScan.TryReadVarint(blob, ref offset, out ulong tag) || (tag >> 3) == 0 || (tag >> 3) > int.MaxValue)
            {
                reason = "the row is not a protobuf message";
                return EnumColumnDecodeOutcome.Corrupt;
            }
            int number = (int)(tag >> 3);
            int wire = (int)(tag & 7);

            switch (number)
            {
                case BlocksField or LightField or LightSatField or LiquidsField or BlockEntitiesField:
                {
                    if (wire != 2 || !TryReadLength(blob, ref offset, out int length))
                    {
                        reason = $"field {number} is not a length-delimited field inside the row";
                        return EnumColumnDecodeOutcome.Corrupt;
                    }
                    var slice = (offset, length);
                    offset += length;
                    // A repeated scalar field is last-wins in protobuf; block entities are a list.
                    switch (number)
                    {
                        case BlocksField: blocks = slice; break;
                        case LightField: light = slice; break;
                        case LightSatField: lightSat = slice; break;
                        case LiquidsField: liquids = slice; break;
                        default: entities.Add((chunkY, slice.offset, slice.length)); break;
                    }
                    continue;
                }
                case EmptyBeforeSaveField or CompressionVersionField:
                {
                    if (wire != 0 || !LodSavegameScan.TryReadVarint(blob, ref offset, out ulong value))
                    {
                        reason = $"field {number} is not a varint";
                        return EnumColumnDecodeOutcome.Corrupt;
                    }
                    if (number == EmptyBeforeSaveField) emptyBeforeSave = value != 0;
                    else version = (int)value;
                    continue;
                }
                default:
                    if (!TrySkipField(blob, ref offset, wire))
                    {
                        reason = $"field {number} does not parse";
                        return EnumColumnDecodeOutcome.Corrupt;
                    }
                    continue;
            }
        }

        // Absent is 0, the protobuf default: the oldest, deflate-era layout.
        if (version != SupportedCompressionVersion)
        {
            entities.RemoveRange(entityStart, entities.Count - entityStart);
            reason = $"compression version {version} needs the game's own conversion";
            return EnumColumnDecodeOutcome.FallbackRequired;
        }
        // ServerChunk.ToBytes always writes the block layer, even an empty one. A row without
        // it is not one the game wrote, whatever its loader would make of it.
        if (blocks.Offset < 0)
        {
            reason = "the row has no block layer";
            return EnumColumnDecodeOutcome.FallbackRequired;
        }

        var decoded = new LodDecodedChunk { EmptyBeforeSave = emptyBeforeSave };
        EnumColumnDecodeOutcome layer = DecodeCombinedLayer(blob.Slice(blocks.Offset, blocks.Length), out decoded.Blocks, out reason);
        if (layer != EnumColumnDecodeOutcome.Ok)
        {
            reason = "solid blocks: " + reason;
            return layer;
        }
        if (liquids.Offset >= 0)
        {
            layer = DecodeCombinedLayer(blob.Slice(liquids.Offset, liquids.Length), out decoded.Fluids, out reason);
            if (layer != EnumColumnDecodeOutcome.Ok)
            {
                reason = "fluids: " + reason;
                return layer;
            }
        }
        if (light.Offset >= 0 && lightSat.Offset >= 0)
        {
            layer = DecodeSeparateLayer(blob.Slice(light.Offset, light.Length),
                blob.Slice(lightSat.Offset, lightSat.Length), out decoded.Light, out reason);
            if (layer != EnumColumnDecodeOutcome.Ok)
            {
                reason = "light: " + reason;
                return layer;
            }
        }

        chunk = decoded;
        reason = "";
        return EnumColumnDecodeOutcome.Ok;
    }

    /// <summary>
    /// A block or fluid layer as <c>Compression.DecompressCombined</c> stores it: a little-endian
    /// int, then the palette - raw ints when the int is negative (minus their byte count), a zstd
    /// frame of that many bytes when positive, nothing when zero - then one zstd frame of bit planes.
    /// </summary>
    EnumColumnDecodeOutcome DecodeCombinedLayer(ReadOnlySpan<byte> stored, out LodDecodedLayer? layer, out string reason)
    {
        layer = null;
        if (stored.Length < 4)
        {
            reason = "the layer is shorter than its header";
            return EnumColumnDecodeOutcome.Corrupt;
        }
        int header = BinaryPrimitives.ReadInt32LittleEndian(stored);
        if (header == 0)
        {
            // ChunkDataLayer's emptyCompressed: no palette, every cell air.
            reason = "";
            return EnumColumnDecodeOutcome.Ok;
        }

        int[] palette;
        int paletteEnd;
        int entries;
        if (header < 0)
        {
            if (header == int.MinValue || -header > stored.Length - 4)
            {
                reason = "the raw palette runs past the layer";
                return EnumColumnDecodeOutcome.Corrupt;
            }
            int byteCount = -header;
            entries = byteCount / 4;
            paletteEnd = 4 + byteCount;
            // One entry is air alone; the game reads no layer at all (DecompressCombined returns null).
            if (entries <= 1)
            {
                reason = "";
                return EnumColumnDecodeOutcome.Ok;
            }
            if (entries > MaxPaletteEntries)
            {
                reason = $"a palette of {entries} entries is more than the game's {MaxPaletteEntries}";
                return EnumColumnDecodeOutcome.Corrupt;
            }
            palette = new int[RoundUpToPowerOfTwo(entries)];
            for (int i = 0; i < entries; i++)
                palette[i] = BinaryPrimitives.ReadInt32LittleEndian(stored.Slice(4 + i * 4));
        }
        else
        {
            if (header > stored.Length - 4)
            {
                reason = "the compressed palette runs past the layer";
                return EnumColumnDecodeOutcome.Corrupt;
            }
            paletteEnd = 4 + header;
            EnumColumnDecodeOutcome frame = Decompress(stored.Slice(4, header), MaxPaletteBytes, out int size, out reason);
            if (frame != EnumColumnDecodeOutcome.Ok) return frame;
            entries = size / 4;
            if (entries <= 1)
            {
                reason = "";
                return EnumColumnDecodeOutcome.Ok;
            }
            palette = new int[RoundUpToPowerOfTwo(entries)];
            for (int i = 0; i < entries; i++)
                palette[i] = BinaryPrimitives.ReadInt32LittleEndian(scratch.AsSpan(i * 4));
        }

        int bits = Log2(palette.Length);
        EnumColumnDecodeOutcome data = Decompress(stored[paletteEnd..], MaxPlaneBytes, out int dataBytes, out reason);
        if (data != EnumColumnDecodeOutcome.Ok) return data;
        if (dataBytes < bits * PlaneBytes)
        {
            reason = $"{dataBytes} bytes of bit planes for a {bits}-bit palette";
            return EnumColumnDecodeOutcome.Corrupt;
        }

        var planes = new int[bits * LodDecodedLayer.PlaneInts];
        Buffer.BlockCopy(scratch, 0, planes, 0, bits * PlaneBytes);
        layer = new LodDecodedLayer(palette, bits, planes);
        reason = "";
        return EnumColumnDecodeOutcome.Ok;
    }

    /// <summary>
    /// The light layer as <c>ChunkDataLayer.DecompressSeparate</c> reads it: a zstd frame of
    /// palette ints and a zstd frame of whole bit planes. A plane count short of the palette is
    /// filled with zero planes and an extra one ignored, as the game does. An empty pair, or the
    /// four zero bytes the game writes for a layer with no bits, is no light at all.
    /// </summary>
    EnumColumnDecodeOutcome DecodeSeparateLayer(ReadOnlySpan<byte> dataStored, ReadOnlySpan<byte> paletteStored,
        out LodDecodedLayer? layer, out string reason)
    {
        layer = null;
        if (dataStored.Length == 0 || paletteStored.Length == 0 || IsEmptyCompressed(paletteStored))
        {
            reason = "";
            return EnumColumnDecodeOutcome.Ok;
        }

        EnumColumnDecodeOutcome frame = Decompress(paletteStored, MaxPaletteBytes, out int paletteBytes, out reason);
        if (frame != EnumColumnDecodeOutcome.Ok) return frame;
        int entries = paletteBytes / 4;
        if (entries == 0)
        {
            reason = "";
            return EnumColumnDecodeOutcome.Ok;
        }
        var palette = new int[RoundUpToPowerOfTwo(entries)];
        for (int i = 0; i < entries; i++)
            palette[i] = BinaryPrimitives.ReadInt32LittleEndian(scratch.AsSpan(i * 4));
        int bits = Log2(palette.Length);

        frame = Decompress(dataStored, MaxPlaneBytes, out int dataBytes, out reason);
        if (frame != EnumColumnDecodeOutcome.Ok) return frame;
        if (dataBytes % PlaneBytes != 0)
        {
            reason = $"{dataBytes} bytes is not a whole number of light planes";
            return EnumColumnDecodeOutcome.Corrupt;
        }
        int stored = dataBytes / PlaneBytes;

        var planes = new int[bits * LodDecodedLayer.PlaneInts];
        Buffer.BlockCopy(scratch, 0, planes, 0, Math.Min(stored, bits) * PlaneBytes);
        layer = new LodDecodedLayer(palette, bits, planes);
        reason = "";
        return EnumColumnDecodeOutcome.Ok;
    }

    /// <summary>
    /// Decompresses one whole zstd frame into <see cref="scratch"/>, refusing a frame whose
    /// declared size is unknown or above <paramref name="maxBytes"/> before allocating anything.
    /// </summary>
    EnumColumnDecodeOutcome Decompress(ReadOnlySpan<byte> frame, int maxBytes, out int size, out string reason)
    {
        size = 0;
        if (!LodZstdCodec.TryPeekFrameContentSize(frame, out ulong declared))
        {
            reason = "a layer is not one whole zstd frame with a declared size";
            return EnumColumnDecodeOutcome.Corrupt;
        }
        if (declared > (ulong)maxBytes)
        {
            reason = $"a layer declares {declared} bytes, more than the {maxBytes} the game ever writes";
            return EnumColumnDecodeOutcome.Corrupt;
        }
        size = (int)declared;
        if (size == 0)
        {
            reason = "";
            return EnumColumnDecodeOutcome.Ok;
        }
        if (scratch.Length < size) scratch = new byte[Math.Max(size, MaxPaletteBytes)];
        if (!LodZstdCodec.TryDecompressExact(frame, scratch.AsSpan(0, size)))
        {
            reason = "a layer's zstd frame does not decompress to its declared size";
            return EnumColumnDecodeOutcome.Corrupt;
        }
        reason = "";
        return EnumColumnDecodeOutcome.Ok;
    }

    static bool IsEmptyCompressed(ReadOnlySpan<byte> stored) =>
        stored.Length == 4 && BinaryPrimitives.ReadInt32LittleEndian(stored) == 0;

    /// <summary>The game's <c>ArrayConvert.GetRoundedUpSize</c>: the next power of two, 1 for 1.</summary>
    static int RoundUpToPowerOfTwo(int value)
    {
        int v = value - 1;
        v |= v >> 1;
        v |= v >> 2;
        v |= v >> 4;
        v |= v >> 8;
        v |= v >> 16;
        return v + 1;
    }

    /// <summary>The game's bit count for a palette of this (power-of-two) length.</summary>
    static int Log2(int length)
    {
        int bits = 0;
        while ((length >>= 1) > 0) bits++;
        return bits;
    }

    static bool TryReadLength(ReadOnlySpan<byte> blob, ref int offset, out int length)
    {
        length = 0;
        if (!LodSavegameScan.TryReadVarint(blob, ref offset, out ulong size)) return false;
        if (size > (ulong)(blob.Length - offset)) return false;
        length = (int)size;
        return true;
    }

    static bool TrySkipField(ReadOnlySpan<byte> blob, ref int offset, int wire)
    {
        switch (wire)
        {
            case 0: return LodSavegameScan.TryReadVarint(blob, ref offset, out _);
            case 1:
                if (blob.Length - offset < 8) return false;
                offset += 8;
                return true;
            case 2:
                if (!TryReadLength(blob, ref offset, out int length)) return false;
                offset += length;
                return true;
            case 5:
                if (blob.Length - offset < 4) return false;
                offset += 4;
                return true;
            default:
                // Groups and unassigned wire types: the game writes none of them.
                return false;
        }
    }

    // ---- Block entities ----

    /// <summary>
    /// Reads the stored block entities the capture uses and applies the live capture's rules to
    /// them: <see cref="LodChiselStandIn.Collect"/> for chisels, <see cref="LodFruitTrees.Collect"/>
    /// for fruit trees. An entry whose class code cannot be read is skipped, as the game skips it
    /// ("Badly corrupted BlockEntity data"); a class the capture does not read is never parsed.
    /// </summary>
    EnumColumnDecodeOutcome CollectEntities(LodSavegameColumnRows rows,
        List<(int ChunkY, int Offset, int Length)> entries, LodDecodedColumn column, out string reason)
    {
        Dictionary<int, LodChiselRecord>? chisels = null;
        List<int>? chiselOrder = null;
        int baseX = column.Cx * ChunkSize;
        int baseZ = column.Cz * ChunkSize;

        foreach ((int chunkY, int offset, int length) in entries)
        {
            ReadOnlySpan<byte> entry = rows.Chunks[chunkY].AsSpan(offset, length);
            if (!LodSavegameScan.TryReadSevenBitLength(entry, out int nameStart, out int nameLength)) continue;
            string className;
            try
            {
                className = StrictUtf8.GetString(entry.Slice(nameStart, nameLength));
            }
            catch (ArgumentException)
            {
                continue;
            }
            if (!kinds.TryGetValue(className, out LodCaptureEntityKind kind) || kind == LodCaptureEntityKind.None) continue;

            var fields = new StoredEntityFields();
            if (!TryReadTree(entry[(nameStart + nameLength)..], ref fields, out reason))
            {
                reason = $"a stored {className} in chunk row {chunkY}: {reason}";
                return EnumColumnDecodeOutcome.FallbackRequired;
            }
            if (fields.PosX is not int x || fields.PosY is not int y || fields.PosZ is not int z)
            {
                reason = $"a stored {className} in chunk row {chunkY} has no position";
                return EnumColumnDecodeOutcome.FallbackRequired;
            }

            int lx = x - baseX;
            int lz = z - baseZ;
            bool inChunk = lx >= 0 && lx < ChunkSize && lz >= 0 && lz < ChunkSize && y >= 0 && y / ChunkSize == chunkY;

            if (kind == LodCaptureEntityKind.Chisel)
            {
                if (fields.MaterialsUnsupported || fields.Materials == null)
                {
                    reason = $"a stored {className} in chunk row {chunkY} names its materials in a form only the game can resolve";
                    return EnumColumnDecodeOutcome.FallbackRequired;
                }
                if (fields.CuboidsUnsupported || fields.Cuboids == null)
                {
                    reason = $"a stored {className} in chunk row {chunkY} has no cuboids this decoder can read";
                    return EnumColumnDecodeOutcome.FallbackRequired;
                }
                // LodChiselStandIn.Collect's own rules from here.
                if (fields.Cuboids.Length == 0 || fields.Materials.Length == 0 || !inChunk) continue;
                int blockId = column.Chunks[chunkY].FluidOrSolid(((y % ChunkSize) * ChunkSize + lz) * ChunkSize + lx);
                if (blockId <= 0 || !context.IsChisel(blockId)) continue;

                var materials = new int[fields.Materials.Length];
                for (int i = 0; i < materials.Length; i++)
                {
                    int id = fields.Materials[i];
                    materials[i] = id > 0 && context.StandsInForChisel(id) ? id : 0;
                }
                var cuboids = new uint[fields.Cuboids.Length];
                long voxelVolume = 0;
                for (int i = 0; i < cuboids.Length; i++)
                {
                    uint packed = unchecked((uint)fields.Cuboids[i]);
                    cuboids[i] = packed;
                    if (LodChiselStandIn.Decode(packed, out int x1, out int y1, out int z1,
                        out int x2, out int y2, out int z2, out _))
                    {
                        voxelVolume += (long)(x2 - x1) * (y2 - y1) * (z2 - z1);
                        if (voxelVolume > MaxChiselCuboids)
                        {
                            reason = $"a stored {className} in chunk row {chunkY} has overlapping cuboids exceeding a 16^3 block's volume";
                            return EnumColumnDecodeOutcome.FallbackRequired;
                        }
                    }
                }

                int index = LodChiselStandIn.IndexOf(lx, y, lz);
                chisels ??= new Dictionary<int, LodChiselRecord>();
                chiselOrder ??= new List<int>();
                // The game's block-entity table keeps one entry per position, the last stored.
                if (!chisels.ContainsKey(index)) chiselOrder.Add(index);
                chisels[index] = new LodChiselRecord(index, blockId, cuboids, materials);
                continue;
            }

            // A fruit tree part: every field its look depends on must be there, in the form
            // BlockEntityFruitTreePart.ToTreeAttributes writes it.
            if (fields.TreeTypeUnsupported
                || fields.PartType is not int partType || fields.FoliageState is not int foliageState
                || fields.GrowthDir is not int growthDir || fields.TreeType == null)
            {
                reason = $"a stored {className} in chunk row {chunkY} is missing or exceeds limits on a field its look depends on";
                return EnumColumnDecodeOutcome.FallbackRequired;
            }
            if (growthDir < 0 || growthDir >= BlockFacing.ALLFACES.Length
                || !Enum.IsDefined(typeof(EnumFoliageState), foliageState)
                || !Enum.IsDefined(typeof(EnumTreePartType), partType))
            {
                reason = $"a stored {className} in chunk row {chunkY} holds a state this build does not know";
                return EnumColumnDecodeOutcome.FallbackRequired;
            }

            // Validate position and solid block first, and check the persisted variant length
            // before calling PartVariantOf (which caches strings in LodFruitTrees's static tables).
            if (!inChunk) continue;
            int solid = column.Chunks[chunkY].Solid(((y % ChunkSize) * ChunkSize + lz) * ChunkSize + lx);
            if (solid <= 0) continue;
            if (Encoding.UTF8.GetByteCount(fields.TreeType) + MaxFruitVariantSuffixBytes > MaxVariantUtf8Bytes)
            {
                reason = $"a stored {className} in chunk row {chunkY} has a species name too long for cache persistence";
                return EnumColumnDecodeOutcome.FallbackRequired;
            }
            string? variant = LodFruitTrees.PartVariantOf(kind == LodCaptureEntityKind.FruitFoliage, fields.TreeType,
                (EnumFoliageState)foliageState, (EnumTreePartType)partType, BlockFacing.ALLFACES[growthDir]);
            if (variant == null) continue;
            (column.Foliage ??= new Dictionary<int, (int, string?)>())[LodChiselStandIn.IndexOf(lx, y, lz)] = (solid, variant);
        }

        if (chisels != null)
        {
            var list = new List<LodChiselRecord>(chiselOrder!.Count);
            foreach (int index in chiselOrder) list.Add(chisels[index]);
            column.Chisels = list;
        }
        reason = "";
        return EnumColumnDecodeOutcome.Ok;
    }

    /// <summary>The stored attributes the capture's two rules read, and whether each was in a readable form.</summary>
    struct StoredEntityFields
    {
        public int? PosX, PosY, PosZ;
        public int[]? Materials;
        public bool MaterialsUnsupported;
        public int[]? Cuboids;
        public bool CuboidsUnsupported;
        public int? PartType, FoliageState, GrowthDir;
        public string? TreeType;
        public bool TreeTypeUnsupported;
    }

    /// <summary>
    /// Walks a stored <c>TreeAttribute</c> (<c>TreeAttribute.ToBytes</c>: a type byte, a key,
    /// the value, ..., a zero byte), keeping the top-level keys the capture reads and stepping
    /// over everything else by its type's own layout. Every length and count is checked against
    /// the bytes left before anything is allocated (G291). An attribute type the decoder cannot
    /// step over - an item stack, or a type a mod registered - fails the read.
    /// </summary>
    static bool TryReadTree(ReadOnlySpan<byte> blob, ref StoredEntityFields fields, out string reason)
    {
        int offset = 0;
        if (!TryReadTreeLevel(blob, ref offset, 0, ref fields, out reason)) return false;
        reason = "";
        return true;
    }

    static bool TryReadTreeLevel(ReadOnlySpan<byte> blob, ref int offset, int depth, ref StoredEntityFields fields,
        out string reason)
    {
        if (depth > MaxTreeDepth)
        {
            reason = "attributes nested deeper than the game reads";
            return false;
        }
        while (true)
        {
            if (offset >= blob.Length)
            {
                reason = "the attributes end without their terminator";
                return false;
            }
            byte type = blob[offset++];
            if (type == 0) break;
            if (!TryReadString(blob, ref offset, out int keyStart, out int keyLength))
            {
                reason = "an attribute name runs past the entry";
                return false;
            }
            ReadOnlySpan<byte> key = blob.Slice(keyStart, keyLength);
            bool top = depth == 0;

            switch (type)
            {
                case 1: // IntAttribute
                    if (!TryReadInt32(blob, ref offset, out int value))
                    {
                        reason = "an int attribute is cut short";
                        return false;
                    }
                    if (top) KeepInt(key, value, ref fields);
                    break;
                case 2: // LongAttribute
                case 3: // DoubleAttribute
                    if (!Skip(blob, ref offset, 8)) { reason = "an attribute is cut short"; return false; }
                    if (top) NoteWrongType(key, ref fields);
                    break;
                case 4: // FloatAttribute
                    if (!Skip(blob, ref offset, 4)) { reason = "an attribute is cut short"; return false; }
                    if (top) NoteWrongType(key, ref fields);
                    break;
                case 5: // StringAttribute
                    if (!TryReadString(blob, ref offset, out int start, out int length))
                    {
                        reason = "a string attribute runs past the entry";
                        return false;
                    }
                    if (top)
                    {
                        if (key.SequenceEqual("treeType"u8))
                        {
                            if (length > MaxVariantUtf8Bytes)
                            {
                                fields.TreeType = null;
                                fields.TreeTypeUnsupported = true;
                            }
                            else
                            {
                                fields.TreeType = Encoding.UTF8.GetString(blob.Slice(start, length));
                                fields.TreeTypeUnsupported = false;
                            }
                        }
                        else NoteWrongType(key, ref fields);
                    }
                    break;
                case 6: // TreeAttribute
                    if (!TryReadNestedTree(blob, ref offset, depth + 1, out reason)) return false;
                    if (top) NoteWrongType(key, ref fields);
                    break;
                case 8: // ByteArrayAttribute: the game reads a signed 16-bit count
                {
                    if (offset + 2 > blob.Length) { reason = "a byte array is cut short"; return false; }
                    short count = BinaryPrimitives.ReadInt16LittleEndian(blob.Slice(offset));
                    offset += 2;
                    if (count < 0 || !Skip(blob, ref offset, count)) { reason = "a byte array is cut short"; return false; }
                    if (top) NoteWrongType(key, ref fields);
                    break;
                }
                case 9: // BoolAttribute
                    if (!Skip(blob, ref offset, 1)) { reason = "a bool attribute is cut short"; return false; }
                    if (top) NoteWrongType(key, ref fields);
                    break;
                case 10: // StringArrayAttribute
                {
                    if (!TryReadCount(blob, ref offset, 1, out int count)) { reason = "a string array is cut short"; return false; }
                    for (int i = 0; i < count; i++)
                    {
                        if (!TryReadString(blob, ref offset, out _, out _)) { reason = "a string array is cut short"; return false; }
                    }
                    if (top)
                    {
                        if (key.SequenceEqual("materials"u8)) { fields.Materials = null; fields.MaterialsUnsupported = true; }
                        else NoteWrongType(key, ref fields);
                    }
                    break;
                }
                case 11: // IntArrayAttribute
                {
                    if (!TryReadCount(blob, ref offset, 4, out int count)) { reason = "an int array is cut short"; return false; }
                    if (top && key.SequenceEqual("materials"u8))
                    {
                        if (count > MaxChiselMaterials)
                        {
                            fields.Materials = null;
                            fields.MaterialsUnsupported = true;
                        }
                        else
                        {
                            var values = new int[count];
                            for (int i = 0; i < count; i++)
                                values[i] = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(offset + i * 4));
                            fields.Materials = values;
                            fields.MaterialsUnsupported = false;
                        }
                    }
                    else if (top && key.SequenceEqual("cuboids"u8))
                    {
                        if (count > MaxChiselCuboids)
                        {
                            fields.Cuboids = null;
                            fields.CuboidsUnsupported = true;
                        }
                        else
                        {
                            var values = new int[count];
                            for (int i = 0; i < count; i++)
                                values[i] = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(offset + i * 4));
                            fields.Cuboids = values;
                            fields.CuboidsUnsupported = false;
                        }
                    }
                    else if (top) NoteWrongType(key, ref fields);
                    offset += count * 4;
                    break;
                }
                case 12: // FloatArrayAttribute
                case 16: // BoolArrayAttribute
                case 13: // DoubleArrayAttribute
                case 15: // LongArrayAttribute
                {
                    int size = type switch { 12 => 4, 16 => 1, _ => 8 };
                    if (!TryReadCount(blob, ref offset, size, out int count)) { reason = "an array attribute is cut short"; return false; }
                    offset += count * size;
                    if (top)
                    {
                        // BlockEntityMicroBlock.GetVoxelCuboids converts a long array; this does not.
                        if (key.SequenceEqual("cuboids"u8)) { fields.Cuboids = null; fields.CuboidsUnsupported = true; }
                        else NoteWrongType(key, ref fields);
                    }
                    break;
                }
                case 14: // TreeArrayAttribute
                {
                    if (!TryReadCount(blob, ref offset, 1, out int count)) { reason = "a tree array is cut short"; return false; }
                    for (int i = 0; i < count; i++)
                    {
                        if (!TryReadNestedTree(blob, ref offset, depth + 1, out reason)) return false;
                    }
                    if (top) NoteWrongType(key, ref fields);
                    break;
                }
                default:
                    // 7 is an item stack, whose layout depends on the item registry; anything
                    // higher is a type a mod registered. Neither can be stepped over safely.
                    reason = $"attribute type {type} cannot be read outside the game";
                    return false;
            }
        }
        reason = "";
        return true;
    }

    static bool TryReadNestedTree(ReadOnlySpan<byte> blob, ref int offset, int depth, out string reason)
    {
        var ignored = new StoredEntityFields();
        return TryReadTreeLevel(blob, ref offset, depth, ref ignored, out reason);
    }

    static void KeepInt(ReadOnlySpan<byte> key, int value, ref StoredEntityFields fields)
    {
        if (key.SequenceEqual("posx"u8)) fields.PosX = value;
        else if (key.SequenceEqual("posy"u8)) fields.PosY = value;
        else if (key.SequenceEqual("posz"u8)) fields.PosZ = value;
        else if (key.SequenceEqual("partType"u8)) fields.PartType = value;
        else if (key.SequenceEqual("foliageState"u8)) fields.FoliageState = value;
        else if (key.SequenceEqual("growthDir"u8)) fields.GrowthDir = value;
        else NoteWrongType(key, ref fields);
    }

    /// <summary>
    /// A key the capture reads stored as a type the game would not read it as: forget any
    /// earlier value (the game's table is last-wins) so the entity falls back.
    /// </summary>
    static void NoteWrongType(ReadOnlySpan<byte> key, ref StoredEntityFields fields)
    {
        if (key.SequenceEqual("posx"u8)) fields.PosX = null;
        else if (key.SequenceEqual("posy"u8)) fields.PosY = null;
        else if (key.SequenceEqual("posz"u8)) fields.PosZ = null;
        else if (key.SequenceEqual("partType"u8)) fields.PartType = null;
        else if (key.SequenceEqual("foliageState"u8)) fields.FoliageState = null;
        else if (key.SequenceEqual("growthDir"u8)) fields.GrowthDir = null;
        else if (key.SequenceEqual("treeType"u8)) fields.TreeType = null;
        else if (key.SequenceEqual("materials"u8)) { fields.Materials = null; fields.MaterialsUnsupported = true; }
        else if (key.SequenceEqual("cuboids"u8)) { fields.Cuboids = null; fields.CuboidsUnsupported = true; }
    }

    static bool TryReadString(ReadOnlySpan<byte> blob, ref int offset, out int start, out int length)
    {
        start = 0;
        length = 0;
        if (offset > blob.Length) return false;
        if (!LodSavegameScan.TryReadSevenBitLength(blob[offset..], out int relative, out length)) return false;
        start = offset + relative;
        offset = start + length;
        return true;
    }

    static bool TryReadInt32(ReadOnlySpan<byte> blob, ref int offset, out int value)
    {
        value = 0;
        if (offset + 4 > blob.Length) return false;
        value = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(offset));
        offset += 4;
        return true;
    }

    /// <summary>An array's count, refused when negative or when its elements cannot fit in what is left.</summary>
    static bool TryReadCount(ReadOnlySpan<byte> blob, ref int offset, int elementBytes, out int count)
    {
        if (!TryReadInt32(blob, ref offset, out count)) return false;
        return count >= 0 && (long)count * elementBytes <= blob.Length - offset;
    }

    static bool Skip(ReadOnlySpan<byte> blob, ref int offset, int bytes)
    {
        if (bytes < 0 || offset + bytes > blob.Length) return false;
        offset += bytes;
        return true;
    }
}
