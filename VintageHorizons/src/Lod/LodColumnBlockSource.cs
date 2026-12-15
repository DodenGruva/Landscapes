using System.Runtime.CompilerServices;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace VintageHorizons;

/// <summary>
/// Where a capture's blocks came from (plan phase 2). The default keeps every existing caller's
/// behaviour; the apply step decides what each source may change (phase 3).
/// </summary>
public enum EnumCaptureSource
{
    /// <summary>Chunks the game has loaded: what vanilla is drawing right now.</summary>
    Live = 0,

    /// <summary>
    /// Rows read straight out of the savegame and decoded privately: the terrain, snow and block
    /// light as the column was last saved. Reads block light like a live capture; it is not a
    /// sighting, so it must never advance live-only clocks (phase 3 keys those to this source).
    /// </summary>
    DirectSavegameImport = 1,

    /// <summary>A transient world-generation peek: generated terrain, no lighting, no saved snow.</summary>
    TransientPeek = 2,
}

/// <summary>
/// The block reads <see cref="LodWorker.Capture"/>'s vertical walk makes, over whatever holds the
/// column. Implemented by structs and used as a generic constraint, so the JIT specialises the
/// walk per source and the reads inline. Each Try returns false where the source holds no chunk
/// (or a disposed one) at that height, with the out values zero.
/// </summary>
internal interface IColumnBlockSource
{
    /// <summary>The highest block y the column holds.</summary>
    int MaxY { get; }

    /// <summary>The rain map height at a column-local position.</summary>
    int RainHeight(int lx, int lz);

    bool TryReadSolid(int lx, int y, int lz, out int blockId);

    /// <summary><c>BlockLayersAccess.FluidOrSolid</c>: the fluid where there is one, else the solid block.</summary>
    bool TryReadFluidOrSolid(int lx, int y, int lz, out int blockId);

    /// <summary>The chunk's light word and saturation, as <c>IWorldChunk.Unpack_AndReadLight</c>.</summary>
    bool TryReadLight(int lx, int y, int lz, out ushort lightWord, out int saturation);

    /// <summary>
    /// The highest y &gt;= 1 holding a block or fluid in the column (0 when none). Returns false
    /// when any vertical chunk is missing, disposed or unreadable, so a partial stack is never
    /// taken for air.
    /// </summary>
    bool TryFindHighestOccupiedY(int lx, int lz, out int highestY);
}

/// <summary>Live engine chunks, read exactly as the capture always read them.</summary>
internal readonly struct LiveChunkColumnSource : IColumnBlockSource
{
    const int ChunkSize = GlobalConstants.ChunkSize;

    readonly IWorldChunk?[] chunks;
    readonly ushort[] rainMap;

    public LiveChunkColumnSource(IWorldChunk?[] chunks, ushort[] rainMap)
    {
        this.chunks = chunks;
        this.rainMap = rainMap;
    }

    public int MaxY => chunks.Length * ChunkSize - 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int RainHeight(int lx, int lz) => rainMap[lz * ChunkSize + lx];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Index(int lx, int y, int lz) => ((y % ChunkSize) * ChunkSize + lz) * ChunkSize + lx;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadSolid(int lx, int y, int lz, out int blockId)
    {
        if (chunks[y / ChunkSize] is { Disposed: false } chunk)
        {
            blockId = chunk.UnpackAndReadBlock(Index(lx, y, lz), BlockLayersAccess.Solid);
            return true;
        }
        blockId = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadFluidOrSolid(int lx, int y, int lz, out int blockId)
    {
        if (chunks[y / ChunkSize] is { Disposed: false } chunk)
        {
            blockId = chunk.UnpackAndReadBlock(Index(lx, y, lz), BlockLayersAccess.FluidOrSolid);
            return true;
        }
        blockId = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadLight(int lx, int y, int lz, out ushort lightWord, out int saturation)
    {
        if (chunks[y / ChunkSize] is { Disposed: false } chunk)
        {
            lightWord = chunk.Unpack_AndReadLight(Index(lx, y, lz), out saturation);
            return true;
        }
        lightWord = 0;
        saturation = 0;
        return false;
    }

    public bool TryFindHighestOccupiedY(int lx, int lz, out int highestY)
    {
        highestY = 0;
        if (chunks.Length == 0) return false;
        for (int chunkY = chunks.Length - 1; chunkY >= 0; chunkY--)
        {
            if (chunks[chunkY] is not { Disposed: false } chunk) return false;
            bool empty = chunk.Empty;
            if (chunk.Disposed) return false;
            if (empty) continue;
            int bottom = Math.Max(1, chunkY * ChunkSize);
            for (int y = chunkY * ChunkSize + ChunkSize - 1; y >= bottom; y--)
            {
                if (!TryReadFluidOrSolid(lx, y, lz, out int bid)) return false;
                if (chunk.Disposed) return false;
                if (bid != 0)
                {
                    highestY = y;
                    return true;
                }
            }
        }
        // Re-verify no chunk disposed during the scan before declaring the column proven air:
        // disposal sets Empty = true and swaps to an air sentinel, which could otherwise erase
        // valid cached terrain if it landed mid-scan.
        for (int chunkY = chunks.Length - 1; chunkY >= 0; chunkY--)
        {
            if (chunks[chunkY] is not { Disposed: false }) return false;
        }
        return true;
    }
}

/// <summary>A column decoded from the savegame into private layers (<see cref="LodSavegameColumnDecoder"/>).</summary>
internal readonly struct DecodedColumnSource : IColumnBlockSource
{
    const int ChunkSize = GlobalConstants.ChunkSize;

    readonly LodDecodedColumn column;

    public DecodedColumnSource(LodDecodedColumn column) => this.column = column;

    public int MaxY => column.ChunksY * ChunkSize - 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int RainHeight(int lx, int lz) => column.RainHeights[lz * ChunkSize + lx];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    LodDecodedChunk? ChunkAt(int y) =>
        (uint)y < (uint)(column.ChunksY * ChunkSize) ? column.Chunks[y / ChunkSize] : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Index(int lx, int y, int lz) => ((y % ChunkSize) * ChunkSize + lz) * ChunkSize + lx;

    public bool TryReadSolid(int lx, int y, int lz, out int blockId)
    {
        if (ChunkAt(y) is { } chunk)
        {
            blockId = chunk.Solid(Index(lx, y, lz));
            return true;
        }
        blockId = 0;
        return false;
    }

    public bool TryReadFluidOrSolid(int lx, int y, int lz, out int blockId)
    {
        if (ChunkAt(y) is { } chunk)
        {
            blockId = chunk.FluidOrSolid(Index(lx, y, lz));
            return true;
        }
        blockId = 0;
        return false;
    }

    public bool TryReadLight(int lx, int y, int lz, out ushort lightWord, out int saturation)
    {
        if (ChunkAt(y) is { } chunk)
        {
            lightWord = chunk.ReadLight(Index(lx, y, lz), out saturation);
            return true;
        }
        lightWord = 0;
        saturation = 0;
        return false;
    }

    public bool TryFindHighestOccupiedY(int lx, int lz, out int highestY)
    {
        highestY = 0;
        for (int chunkY = column.ChunksY - 1; chunkY >= 0; chunkY--)
        {
            if (column.Chunks[chunkY] is not { } chunk) return false;
            if ((chunk.Blocks == null || chunk.Blocks.Bits == 0)
                && (chunk.Fluids == null || chunk.Fluids.Bits == 0))
                continue;
            int bottom = Math.Max(1, chunkY * ChunkSize);
            for (int y = chunkY * ChunkSize + ChunkSize - 1; y >= bottom; y--)
            {
                if (chunk.FluidOrSolid(Index(lx, y, lz)) != 0)
                {
                    highestY = y;
                    return true;
                }
            }
        }
        return true;
    }
}
