using System.Diagnostics;
using System.Runtime.CompilerServices;
using VintageHorizons.Silhouette;

namespace VintageHorizons;

/// <summary>One unique 32-block edge on the Farseer/real-terrain ownership frontier.</summary>
internal readonly record struct LodSilhouetteBoundaryEdge(
    int StartGridX, int StartGridZ, int EndGridX, int EndGridZ);

/// <summary>
/// One byte per 32-block Farseer ownership cell in a reusable flat grid.
///
/// Bit zero says a drawable Farseer tile describes the cell, bit one says ready real terrain
/// replaces it, and bits two through five mark a west/east/north/south edge against the other
/// owner. The unique edge list is the centreline for the continuous fog field; ownership remains
/// exact while the visible medium can spill softly and irregularly beyond the chunk grid.
/// </summary>
internal sealed class LodSilhouetteSeamMask
{
    public const int CellBlocks = LodSilhouetteField.CoverageCellBlocks;
    public const byte Available = 1 << 0;
    public const byte Replaced = 1 << 1;
    public const byte WestEdge = 1 << 2;
    public const byte EastEdge = 1 << 3;
    public const byte NorthEdge = 1 << 4;
    public const byte SouthEdge = 1 << 5;
    public const byte EdgeMask = WestEdge | EastEdge | NorthEdge | SouthEdge;
    const byte OwnerMask = Available | Replaced;

    readonly record struct TileEntry(int CellX, int CellZ, bool Uniform);

    byte[] cells = Array.Empty<byte>();
    readonly List<TileEntry> tiles = new();
    readonly List<LodSilhouetteBoundaryEdge> boundaries = new();
    ulong signature;
    bool hasSignature;

    public int MinCellX { get; private set; }
    public int MinCellZ { get; private set; }
    public int WidthCells { get; private set; }
    public int DepthCells { get; private set; }
    public bool Active { get; private set; }
    public int BoundaryCells { get; private set; }
    public IReadOnlyList<LodSilhouetteBoundaryEdge> Boundaries => boundaries;
    public bool HasEdges => boundaries.Count > 0;

    /// <summary>
    /// Starts a complete visible-window rebuild. False means the exact same tile set and
    /// replacement coverage are already live, so the CPU table does not need touching this frame.
    /// </summary>
    public bool BeginBuild(int minTileX, int minTileZ, int maxTileX, int maxTileZ,
        ulong contentSignature)
    {
        if (maxTileX < minTileX || maxTileZ < minTileZ)
            throw new ArgumentOutOfRangeException(nameof(maxTileX));

        int cellsPerTile = LodSilhouetteField.CoverageCellsPerEdge;
        int minCellX = checked(minTileX * cellsPerTile);
        int minCellZ = checked(minTileZ * cellsPerTile);
        int widthCells = checked((maxTileX - minTileX + 1) * cellsPerTile);
        int depthCells = checked((maxTileZ - minTileZ + 1) * cellsPerTile);

        bool unchanged = Active && hasSignature && signature == contentSignature
            && MinCellX == minCellX && MinCellZ == minCellZ
            && WidthCells == widthCells && DepthCells == depthCells;
        if (unchanged) return false;

        int cellCount = checked(widthCells * depthCells);
        if (cells.Length < cellCount)
        {
            cells = new byte[cellCount];
        }
        else
        {
            Array.Clear(cells, 0, cellCount);
        }

        MinCellX = minCellX;
        MinCellZ = minCellZ;
        WidthCells = widthCells;
        DepthCells = depthCells;
        signature = contentSignature;
        hasSignature = true;
        tiles.Clear();
        boundaries.Clear();
        BoundaryCells = 0;
        Active = true;
        return true;
    }

    /// <summary>
    /// Adds one 512-block tile after <see cref="BeginBuild"/>. <paramref name="available"/>
    /// limits it to the cells inside the fog's reach - the cached-terrain fog's disc ends partway
    /// through a tile - and a cell outside it is no owner at all, so no edge forms against it.
    /// A Farseer tile is available everywhere it describes.
    /// </summary>
    public void SetTile(int tileX, int tileZ, LodSilhouetteCoverage replacements,
        LodSilhouetteCoverage? available = null)
    {
        if (!Active) throw new InvalidOperationException("The Farseer seam mask has no active build.");
        if (available is { IsEmpty: true }) return;

        int cellsPerTile = LodSilhouetteField.CoverageCellsPerEdge;
        Debug.Assert(cellsPerTile == 16, "ShortWord row fast path assumes 16 coverage cells per tile edge.");
        int tileCellX = checked(tileX * cellsPerTile);
        int tileCellZ = checked(tileZ * cellsPerTile);
        int localX = tileCellX - MinCellX;
        int localZ = tileCellZ - MinCellZ;
        if ((uint)localX > (uint)(WidthCells - cellsPerTile)
            || (uint)localZ > (uint)(DepthCells - cellsPerTile))
            throw new ArgumentOutOfRangeException(nameof(tileX));

        int width = WidthCells;
        if (available == null || available.Value.IsFull)
        {
            if (replacements.IsEmpty)
            {
                FillTile(localX, localZ, cellsPerTile, width, Available);
                tiles.Add(new TileEntry(tileCellX, tileCellZ, Uniform: true));
                return;
            }
            if (replacements.IsFull)
            {
                FillTile(localX, localZ, cellsPerTile, width, OwnerMask);
                tiles.Add(new TileEntry(tileCellX, tileCellZ, Uniform: true));
                return;
            }

            for (int z = 0; z < cellsPerTile; z++)
            {
                int rowStart = (localZ + z) * width + localX;
                ushort repRow = replacements.ShortWord(z);
                if (repRow == 0)
                {
                    cells.AsSpan(rowStart, cellsPerTile).Fill(Available);
                }
                else if (repRow == ushort.MaxValue)
                {
                    cells.AsSpan(rowStart, cellsPerTile).Fill(OwnerMask);
                }
                else
                {
                    for (int x = 0; x < cellsPerTile; x++)
                        cells[rowStart + x] = (repRow & (1 << x)) != 0 ? OwnerMask : Available;
                }
            }
            tiles.Add(new TileEntry(tileCellX, tileCellZ, Uniform: false));
            return;
        }

        LodSilhouetteCoverage within = available.Value;
        for (int z = 0; z < cellsPerTile; z++)
        {
            ushort availRow = within.ShortWord(z);
            if (availRow == 0) continue;
            int rowStart = (localZ + z) * width + localX;
            ushort repRow = replacements.ShortWord(z);
            if (availRow == ushort.MaxValue)
            {
                if (repRow == 0)
                {
                    cells.AsSpan(rowStart, cellsPerTile).Fill(Available);
                    continue;
                }
                if (repRow == ushort.MaxValue)
                {
                    cells.AsSpan(rowStart, cellsPerTile).Fill(OwnerMask);
                    continue;
                }
            }
            for (int x = 0; x < cellsPerTile; x++)
            {
                int bit = 1 << x;
                if ((availRow & bit) == 0) continue;
                cells[rowStart + x] = (repRow & bit) != 0 ? OwnerMask : Available;
            }
        }
        tiles.Add(new TileEntry(tileCellX, tileCellZ, Uniform: false));
    }

    void FillTile(int localX, int localZ, int cellsPerTile, int width, byte state)
    {
        for (int z = 0; z < cellsPerTile; z++)
            cells.AsSpan((localZ + z) * width + localX, cellsPerTile).Fill(state);
    }

    /// <summary>
    /// Marks only shared edges whose two drawable Farseer cells have opposite live owners.
    /// Missing neighbouring tiles are not a Farseer/LOD seam and deliberately create no fog.
    /// </summary>
    public void CompleteBuild()
    {
        if (!Active) return;
        int cellsPerTile = LodSilhouetteField.CoverageCellsPerEdge;
        int minX = MinCellX;
        int minZ = MinCellZ;
        int width = WidthCells;
        int depth = DepthCells;
        int last = cellsPerTile - 1;

        foreach (TileEntry tile in tiles)
        {
            int tileCellX = tile.CellX;
            int tileCellZ = tile.CellZ;
            int tileLocalX = tileCellX - minX;
            int tileLocalZ = tileCellZ - minZ;

            if (tile.Uniform)
            {
                // Interior cells of a uniform tile share their owner with all four neighbours and
                // can never carry an edge. Visit the perimeter in exact row-major (z, x) order so
                // Boundaries matches a full scan bit-for-bit.
                for (int x = 0; x < cellsPerTile; x++)
                    ProcessCell(tileLocalX + x, tileLocalZ, tileCellX + x, tileCellZ, width, depth);
                for (int z = 1; z < last; z++)
                {
                    int localZ = tileLocalZ + z;
                    int cellZ = tileCellZ + z;
                    ProcessCell(tileLocalX, localZ, tileCellX, cellZ, width, depth);
                    ProcessCell(tileLocalX + last, localZ, tileCellX + last, cellZ, width, depth);
                }
                for (int x = 0; x < cellsPerTile; x++)
                    ProcessCell(tileLocalX + x, tileLocalZ + last, tileCellX + x, tileCellZ + last, width, depth);
                continue;
            }

            for (int z = 0; z < cellsPerTile; z++)
            {
                int localZ = tileLocalZ + z;
                int cellZ = tileCellZ + z;
                for (int x = 0; x < cellsPerTile; x++)
                    ProcessCell(tileLocalX + x, localZ, tileCellX + x, cellZ, width, depth);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void ProcessCell(int localX, int localZ, int cellX, int cellZ, int width, int depth)
    {
        int idx = localZ * width + localX;
        byte state = cells[idx];
        if ((state & Available) == 0) return;
        bool replaced = (state & Replaced) != 0;
        byte want = replaced ? Available : OwnerMask;
        if (localX > 0 && (cells[idx - 1] & OwnerMask) == want) state |= WestEdge;
        if (localX + 1 < width && (cells[idx + 1] & OwnerMask) == want) state |= EastEdge;
        if (localZ > 0 && (cells[idx - width] & OwnerMask) == want) state |= NorthEdge;
        if (localZ + 1 < depth && (cells[idx + width] & OwnerMask) == want) state |= SouthEdge;
        if ((state & EdgeMask) != 0) BoundaryCells++;
        cells[idx] = state;
        // Keep one copy of each shared edge. Its opposite cell carries the matching
        // west/north flag, so east and south are sufficient for the complete set.
        // Direct every edge so its right-hand normal points into Farseer terrain.
        // The fog path builder can then widen that side without re-reading ownership.
        if ((state & EastEdge) != 0)
            boundaries.Add(replaced
                ? new LodSilhouetteBoundaryEdge(
                    cellX + 1, cellZ + 1, cellX + 1, cellZ)
                : new LodSilhouetteBoundaryEdge(
                    cellX + 1, cellZ, cellX + 1, cellZ + 1));
        if ((state & SouthEdge) != 0)
            boundaries.Add(replaced
                ? new LodSilhouetteBoundaryEdge(
                    cellX, cellZ + 1, cellX + 1, cellZ + 1)
                : new LodSilhouetteBoundaryEdge(
                    cellX + 1, cellZ + 1, cellX, cellZ + 1));
    }

    public byte StateAt(int cellX, int cellZ)
    {
        int x = cellX - MinCellX;
        int z = cellZ - MinCellZ;
        if ((uint)x >= (uint)WidthCells || (uint)z >= (uint)DepthCells) return 0;
        return cells[z * WidthCells + x];
    }

    public void Deactivate()
    {
        Active = false;
        hasSignature = false;
        tiles.Clear();
        boundaries.Clear();
    }

    public void Clear()
    {
        Deactivate();
        cells = Array.Empty<byte>();
        MinCellX = MinCellZ = WidthCells = DepthCells = 0;
        BoundaryCells = 0;
    }
}
