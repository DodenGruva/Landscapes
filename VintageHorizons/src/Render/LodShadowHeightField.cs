using OpenTK.Graphics.OpenGL4;

namespace VintageHorizons;

/// <summary>
/// Terrain shadows (0.5.3-dev.17): the height of the land and its tree canopy around the player,
/// one value per 8-block cell, so distant terrain can tell whether higher ground or a forest
/// stands between it and the sun (owner, 2026-11-17: "very cheap shadows", the finer height map
/// that also shades forests).
///
/// <para>Each cell is the MEAN top of its 8x8 columns, leaves included (<see cref="LodMesher"/>'s
/// shadow tops): a forest stands up as a mass and shades the ground beside it, while one tree
/// in a cell of grass barely raises it, so it casts nothing. Only levels 0-3 contribute, whose
/// columns are 8 blocks or finer; coarser land is far enough that its shadows would be a pixel.
/// Where two levels cover a cell, the finer one wins.</para>
///
/// <para>Storage is a ring of <see cref="Size"/> x <see cref="Size"/> texels addressed by world
/// cell modulo the size, so the texture repeats and the shader samples it with plain wrapped,
/// linearly filtered coordinates. The window follows the player in steps of
/// <see cref="RecentreCells"/>: the strips that enter are cleared and filled again from the
/// stamps kept per section. Changed rows go up a few at a time, within a per-frame budget.</para>
///
/// <para>Values are unsigned normalised 16-bit, the height in blocks times 16 (so 4,095 blocks fit
/// and the shader multiplies by 4,096); 0 means unknown and never shades anything.</para>
/// </summary>
internal sealed class LodShadowHeightField
{
    internal const int CellBlocks = 8;
    internal const int Size = 1024;
    internal const int Mask = Size - 1;
    internal const int SpanBlocks = Size * CellBlocks;
    internal const int RecentreCells = 64;
    internal const int MaxLevel = 3;
    internal const int UploadRowsPerFrame = 64;

    /// <summary>
    /// How far from the camera the field is always valid, in blocks: half the ring less the
    /// recentre slack and a cell. The shader stops its march there.
    /// </summary>
    internal const float ReachBlocks = (Size / 2 - RecentreCells - 2) * CellBlocks;

    /// <summary>One section's tops: <see cref="Side"/> x <see cref="Side"/> cells from its origin cell.</summary>
    internal sealed record Stamp(int Level, int OriginCellX, int OriginCellZ, int Side, ushort[] Values);

    readonly ushort[] values = new ushort[Size * Size];
    readonly byte[] levels = new byte[Size * Size];
    readonly bool[] dirtyRows = new bool[Size];
    readonly ushort[] staging = new ushort[Size * UploadRowsPerFrame];
    readonly Dictionary<long, Stamp> stamps = new();
    int dirtyCount;
    int uploadCursor;
    bool windowSet;
    int minCellX, minCellZ;
    readonly int unit;

    internal LodShadowHeightField(int unit) => this.unit = unit;

    internal int TextureId { get; private set; }
    internal int StampCount => stamps.Count;
    internal int DirtyRows => dirtyCount;
    internal bool HasWindow => windowSet;

    /// <summary>The cell a world block coordinate lies in.</summary>
    internal static int CellOf(double block) => (int)Math.Floor(block / CellBlocks);

    /// <summary>The ring index of a world cell.</summary>
    internal static int Index(int cellX, int cellZ) => (cellZ & Mask) * Size + (cellX & Mask);

    /// <summary>A height in blocks as the texture stores it.</summary>
    internal static ushort Encode(float heightBlocks) =>
        heightBlocks <= 0f ? (ushort)0 : (ushort)Math.Clamp((int)MathF.Round(heightBlocks * 16f), 1, 65535);

    internal ushort ValueAt(int cellX, int cellZ) => InWindow(cellX, cellZ) ? values[Index(cellX, cellZ)] : (ushort)0;

    bool InWindow(int cellX, int cellZ) =>
        windowSet && cellX >= minCellX && cellX < minCellX + Size && cellZ >= minCellZ && cellZ < minCellZ + Size;

    /// <summary>
    /// A section's tops arrived with its mesh: keep them and write them in. Sections coarser than
    /// <see cref="MaxLevel"/> and meshes without tops are ignored.
    /// </summary>
    internal void Put(long key, int level, int originBlockX, int originBlockZ, ushort[]? tops, int side)
    {
        if (level > MaxLevel || tops == null || side <= 0 || tops.Length < side * side) return;
        var stamp = new Stamp(level, originBlockX / CellBlocks, originBlockZ / CellBlocks, side, tops);
        stamps[key] = stamp;
        Apply(stamp, int.MinValue, int.MaxValue, int.MinValue, int.MaxValue);
    }

    /// <summary>A section's mesh went away: forget its stamp. What it wrote stays until replaced.</summary>
    internal void Remove(long key) => stamps.Remove(key);

    /// <summary>Writes a stamp's known cells inside the window and the given cell range; the finer level wins.</summary>
    void Apply(Stamp s, int fromX, int toX, int fromZ, int toZ)
    {
        if (!windowSet) return;
        byte rank = (byte)(s.Level + 1);
        int x0 = Math.Max(Math.Max(s.OriginCellX, minCellX), fromX);
        int x1 = Math.Min(Math.Min(s.OriginCellX + s.Side, minCellX + Size), toX);
        int z0 = Math.Max(Math.Max(s.OriginCellZ, minCellZ), fromZ);
        int z1 = Math.Min(Math.Min(s.OriginCellZ + s.Side, minCellZ + Size), toZ);
        for (int cz = z0; cz < z1; cz++)
        {
            bool wrote = false;
            int row = (cz - s.OriginCellZ) * s.Side;
            for (int cx = x0; cx < x1; cx++)
            {
                ushort v = s.Values[row + cx - s.OriginCellX];
                if (v == 0) continue;
                int i = Index(cx, cz);
                byte held = levels[i];
                if (held != 0 && held < rank) continue;
                if (values[i] == v && held == rank) continue;
                values[i] = v;
                levels[i] = rank;
                wrote = true;
            }
            if (wrote) MarkRow(cz & Mask);
        }
    }

    void MarkRow(int row)
    {
        if (dirtyRows[row]) return;
        dirtyRows[row] = true;
        dirtyCount++;
    }

    /// <summary>
    /// Keeps the window around the camera: the first call places it, later ones move it once the
    /// camera is <see cref="RecentreCells"/> from its centre, clearing and refilling what entered.
    /// </summary>
    internal void Follow(double cameraX, double cameraZ)
    {
        int camX = CellOf(cameraX), camZ = CellOf(cameraZ);
        int wantX = camX - Size / 2, wantZ = camZ - Size / 2;
        if (!windowSet)
        {
            minCellX = wantX;
            minCellZ = wantZ;
            windowSet = true;
            foreach (Stamp s in stamps.Values) Apply(s, int.MinValue, int.MaxValue, int.MinValue, int.MaxValue);
            return;
        }
        if (Math.Abs(wantX - minCellX) < RecentreCells && Math.Abs(wantZ - minCellZ) < RecentreCells) return;

        int oldX = minCellX, oldZ = minCellZ;
        minCellX = wantX;
        minCellZ = wantZ;
        // The cells that entered along X, then along Z: the texels they take over are cleared and
        // every stamp over them writes again.
        if (Math.Abs(wantX - oldX) >= Size || Math.Abs(wantZ - oldZ) >= Size)
        {
            Array.Clear(values);
            Array.Clear(levels);
            for (int r = 0; r < Size; r++) MarkRow(r);
            foreach (Stamp s in stamps.Values) Apply(s, int.MinValue, int.MaxValue, int.MinValue, int.MaxValue);
        }
        else
        {
            if (wantX != oldX)
            {
                (int from, int to) = wantX > oldX ? (oldX + Size, wantX + Size) : (wantX, oldX);
                for (int cz = minCellZ; cz < minCellZ + Size; cz++)
                    for (int cx = from; cx < to; cx++)
                    {
                        int i = Index(cx, cz);
                        values[i] = 0;
                        levels[i] = 0;
                    }
                for (int r = 0; r < Size; r++) MarkRow(r);
                foreach (Stamp s in stamps.Values) Apply(s, from, to, int.MinValue, int.MaxValue);
            }
            if (wantZ != oldZ)
            {
                (int from, int to) = wantZ > oldZ ? (oldZ + Size, wantZ + Size) : (wantZ, oldZ);
                for (int cz = from; cz < to; cz++)
                {
                    int row = (cz & Mask) * Size;
                    Array.Clear(values, row, Size);
                    Array.Clear(levels, row, Size);
                    MarkRow(cz & Mask);
                }
                foreach (Stamp s in stamps.Values) Apply(s, int.MinValue, int.MaxValue, from, to);
            }
        }
        Prune();
    }

    /// <summary>Stamps a whole window or more away can never be written again before they are replaced.</summary>
    void Prune()
    {
        List<long>? gone = null;
        foreach ((long key, Stamp s) in stamps)
        {
            if (s.OriginCellX + s.Side < minCellX - Size || s.OriginCellX > minCellX + 2 * Size
                || s.OriginCellZ + s.Side < minCellZ - Size || s.OriginCellZ > minCellZ + 2 * Size)
                (gone ??= new List<long>()).Add(key);
        }
        if (gone != null) foreach (long key in gone) stamps.Remove(key);
    }

    /// <summary>
    /// Main thread, GL context current: creates the texture once and sends up to
    /// <see cref="UploadRowsPerFrame"/> changed rows. Leaves the texture bound on its own unit,
    /// which only the terrain programs sample.
    /// </summary>
    internal void Upload()
    {
        if (TextureId == 0)
        {
            GL.ActiveTexture(TextureUnit.Texture0 + unit);
            TextureId = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, TextureId);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.R16, Size, Size, 0,
                PixelFormat.Red, PixelType.UnsignedShort, values);
            Array.Clear(dirtyRows);
            dirtyCount = 0;
            return;
        }
        if (dirtyCount == 0) return;

        GL.ActiveTexture(TextureUnit.Texture0 + unit);
        GL.BindTexture(TextureTarget.Texture2D, TextureId);
        int budget = UploadRowsPerFrame;
        for (int scanned = 0; scanned < Size && budget > 0 && dirtyCount > 0; )
        {
            int row = uploadCursor;
            if (!dirtyRows[row])
            {
                uploadCursor = (uploadCursor + 1) & Mask;
                scanned++;
                continue;
            }
            // A run of dirty rows, in one call, never past the ring's last row.
            int count = 0;
            while (count < budget && row + count < Size && dirtyRows[row + count])
            {
                dirtyRows[row + count] = false;
                count++;
            }
            Array.Copy(values, row * Size, staging, 0, count * Size);
            GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, row, Size, count,
                PixelFormat.Red, PixelType.UnsignedShort, staging);
            dirtyCount -= count;
            budget -= count;
            scanned += count;
            uploadCursor = (row + count) & Mask;
        }
    }

    internal void Dispose()
    {
        if (TextureId != 0) GL.DeleteTexture(TextureId);
        TextureId = 0;
    }

    /// <summary>
    /// The mesher's side of it: a section's mean top per 8-block cell, from its columns' tops in
    /// half blocks (or a negative number where a column has none). Null above <see cref="MaxLevel"/>.
    /// </summary>
    internal static ushort[]? FromColumnTops(ReadOnlySpan<short> columnTopsHalf, int gridSize, int columnBlocks,
        out int side)
    {
        side = 0;
        if (columnBlocks <= 0 || columnBlocks > CellBlocks || CellBlocks % columnBlocks != 0) return null;
        int perCell = CellBlocks / columnBlocks;
        side = gridSize / perCell;
        var tops = new ushort[side * side];
        for (int j = 0; j < side; j++)
        for (int i = 0; i < side; i++)
        {
            int sum = 0, count = 0;
            for (int dz = 0; dz < perCell; dz++)
            for (int dx = 0; dx < perCell; dx++)
            {
                short top = columnTopsHalf[(j * perCell + dz) * gridSize + i * perCell + dx];
                if (top < 0) continue;
                sum += top;
                count++;
            }
            tops[j * side + i] = count == 0 ? (ushort)0 : Encode(sum / (2f * count));
        }
        return tops;
    }
}
