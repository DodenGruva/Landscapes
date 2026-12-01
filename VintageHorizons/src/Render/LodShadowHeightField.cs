using OpenTK.Graphics.OpenGL4;

namespace VintageHorizons;

/// <summary>
/// Terrain shadows (0.5.3-dev.17): the height of the land and its tree canopy around the player in
/// a ring of cells, so distant terrain can tell whether higher ground or trees stand between it and
/// the sun (owner, 2026-11-17: "very cheap shadows").
///
/// <para>Two of these run (<see cref="Coarse"/> and <see cref="Fine"/>):</para>
/// <list type="bullet">
/// <item><b>Coarse</b>, 8-block cells about 4 km each way, levels 0-3: each cell is the HIGHEST
/// bare-earth solid terrain column (trees, bushes and trunks excluded by <see cref="LodMesher"/>),
/// so razor-sharp alpine peaks keep 100% of their true elevation for long-distance mountain shadows
/// without tree/bush canopy inflation.</item>
/// <item><b>Fine</b> (dev.18), 2-block cells about 1 km each way, level 0 only: each cell is the
/// HIGHEST top of its columns, so small hills keep their shape and a 1-block trunk raises its cell
/// to its tree's canopy: every tree casts a canopy-sized shadow (owner: "smaller stuff, like tiny
/// hills ... need shadows too"). A height map holds one top per cell, so a tree is a solid column to
/// its canopy; at level-0 distances a block is one to three pixels, and the blob is what reads.</item>
/// </list>
///
/// <para>Where two levels cover a cell, the finer one wins. Storage is a ring of
/// <see cref="Size"/> x <see cref="Size"/> texels addressed by world cell modulo the size, so the
/// texture repeats and the shader samples it with plain wrapped, linearly filtered coordinates.
/// The window follows the player in steps of <see cref="RecentreCells"/>: the strips that enter are
/// cleared and filled again from the stamps kept per section. Changed rows go up a few at a time,
/// within a per-frame budget.</para>
///
/// <para>Values are unsigned normalised 16-bit, the height in blocks times 16 (so 4,095 blocks fit
/// and the shader multiplies by 4,096); 0 means unknown and never shades anything.</para>
/// </summary>
internal sealed class LodShadowHeightField
{
    internal const int UploadRowsPerFrame = 64;

    /// <summary>Cell size, ring size, coarsest level, recentre step and how cells combine columns.</summary>
    internal sealed record Shape(int CellBlocks, int Size, int MaxLevel, int RecentreCells, bool Highest)
    {
        internal int SpanBlocks => Size * CellBlocks;

        /// <summary>
        /// How far from the camera the field is always valid, in blocks: half the ring less the
        /// recentre slack and two cells. The shader stops its march there.
        /// </summary>
        internal float ReachBlocks => (Size / 2 - RecentreCells - 2) * CellBlocks;
    }

    internal static readonly Shape Coarse = new(8, 1024, 3, 64, Highest: true);
    internal static readonly Shape Fine = new(2, 1024, 0, 32, Highest: true);

    /// <summary>One section's tops: <see cref="Side"/> x <see cref="Side"/> cells from its origin cell.</summary>
    internal sealed record Stamp(int Level, int OriginCellX, int OriginCellZ, int Side, ushort[] Values);

    readonly ushort[] values;
    readonly byte[] levels;
    readonly bool[] dirtyRows;
    readonly ushort[] staging;
    readonly Dictionary<long, Stamp> stamps = new();
    readonly int size, mask, cellBlocks, recentre, maxLevel;
    int dirtyCount;
    int uploadCursor;
    bool windowSet;
    int minCellX, minCellZ;
    readonly int unit;

    internal LodShadowHeightField(int unit, Shape shape)
    {
        this.unit = unit;
        ShapeOf = shape;
        size = shape.Size;
        mask = size - 1;
        cellBlocks = shape.CellBlocks;
        recentre = shape.RecentreCells;
        maxLevel = shape.MaxLevel;
        values = new ushort[size * size];
        levels = new byte[size * size];
        dirtyRows = new bool[size];
        staging = new ushort[size * UploadRowsPerFrame];
    }

    internal Shape ShapeOf { get; }
    internal int TextureId { get; private set; }
    internal int StampCount => stamps.Count;
    internal int DirtyRows => dirtyCount;
    internal bool NeedsUpload => TextureId == 0 || dirtyCount > 0;
    internal bool HasWindow => windowSet;
    internal long UploadGeneration { get; private set; }

    /// <summary>The cell a world block coordinate lies in.</summary>
    internal int CellOf(double block) => (int)Math.Floor(block / cellBlocks);

    /// <summary>The ring index of a world cell.</summary>
    internal int Index(int cellX, int cellZ) => (cellZ & mask) * size + (cellX & mask);

    /// <summary>A height in blocks as the texture stores it.</summary>
    internal static ushort Encode(float heightBlocks) =>
        heightBlocks <= 0f ? (ushort)0 : (ushort)Math.Clamp((int)MathF.Round(heightBlocks * 16f), 1, 65535);

    internal ushort ValueAt(int cellX, int cellZ) => InWindow(cellX, cellZ) ? values[Index(cellX, cellZ)] : (ushort)0;

    bool InWindow(int cellX, int cellZ) =>
        windowSet && cellX >= minCellX && cellX < minCellX + size && cellZ >= minCellZ && cellZ < minCellZ + size;

    /// <summary>
    /// A section's tops arrived with its mesh: keep them and write them in. Sections coarser than
    /// this field's level and meshes without tops are ignored.
    /// </summary>
    internal void Put(long key, int level, int originBlockX, int originBlockZ, ushort[]? tops, int side)
    {
        if (level > maxLevel || tops == null || side <= 0 || tops.Length < side * side) return;
        var stamp = new Stamp(level, originBlockX / cellBlocks, originBlockZ / cellBlocks, side, tops);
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
        int x1 = Math.Min(Math.Min(s.OriginCellX + s.Side, minCellX + size), toX);
        int z0 = Math.Max(Math.Max(s.OriginCellZ, minCellZ), fromZ);
        int z1 = Math.Min(Math.Min(s.OriginCellZ + s.Side, minCellZ + size), toZ);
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
            if (wrote) MarkRow(cz & mask);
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
    /// camera is <see cref="Shape.RecentreCells"/> from its centre, clearing and refilling what entered.
    /// </summary>
    internal void Follow(double cameraX, double cameraZ)
    {
        int camX = CellOf(cameraX), camZ = CellOf(cameraZ);
        int wantX = camX - size / 2, wantZ = camZ - size / 2;
        if (!windowSet)
        {
            minCellX = wantX;
            minCellZ = wantZ;
            windowSet = true;
            foreach (Stamp s in stamps.Values) Apply(s, int.MinValue, int.MaxValue, int.MinValue, int.MaxValue);
            return;
        }
        if (Math.Abs(wantX - minCellX) < recentre && Math.Abs(wantZ - minCellZ) < recentre) return;

        int oldX = minCellX, oldZ = minCellZ;
        minCellX = wantX;
        minCellZ = wantZ;
        // The cells that entered along X, then along Z: the texels they take over are cleared and
        // every stamp over them writes again.
        if (Math.Abs(wantX - oldX) >= size || Math.Abs(wantZ - oldZ) >= size)
        {
            Array.Clear(values);
            Array.Clear(levels);
            for (int r = 0; r < size; r++) MarkRow(r);
            foreach (Stamp s in stamps.Values) Apply(s, int.MinValue, int.MaxValue, int.MinValue, int.MaxValue);
        }
        else
        {
            if (wantX != oldX)
            {
                (int from, int to) = wantX > oldX ? (oldX + size, wantX + size) : (wantX, oldX);
                for (int cz = minCellZ; cz < minCellZ + size; cz++)
                    for (int cx = from; cx < to; cx++)
                    {
                        int i = Index(cx, cz);
                        values[i] = 0;
                        levels[i] = 0;
                    }
                for (int r = 0; r < size; r++) MarkRow(r);
                foreach (Stamp s in stamps.Values) Apply(s, from, to, int.MinValue, int.MaxValue);
            }
            if (wantZ != oldZ)
            {
                (int from, int to) = wantZ > oldZ ? (oldZ + size, wantZ + size) : (wantZ, oldZ);
                for (int cz = from; cz < to; cz++)
                {
                    int row = (cz & mask) * size;
                    Array.Clear(values, row, size);
                    Array.Clear(levels, row, size);
                    MarkRow(cz & mask);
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
            if (s.OriginCellX + s.Side < minCellX - size || s.OriginCellX > minCellX + 2 * size
                || s.OriginCellZ + s.Side < minCellZ - size || s.OriginCellZ > minCellZ + 2 * size)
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
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.R16, size, size, 0,
                PixelFormat.Red, PixelType.UnsignedShort, values);
            Array.Clear(dirtyRows);
            dirtyCount = 0;
            UploadGeneration++;
            return;
        }
        if (dirtyCount == 0) return;

        GL.ActiveTexture(TextureUnit.Texture0 + unit);
        GL.BindTexture(TextureTarget.Texture2D, TextureId);
        int budget = UploadRowsPerFrame;
        int uploaded = 0;
        for (int scanned = 0; scanned < size && budget > 0 && dirtyCount > 0; )
        {
            int row = uploadCursor;
            if (!dirtyRows[row])
            {
                uploadCursor = (uploadCursor + 1) & mask;
                scanned++;
                continue;
            }
            // A run of dirty rows, in one call, never past the ring's last row.
            int count = 0;
            while (count < budget && row + count < size && dirtyRows[row + count])
            {
                dirtyRows[row + count] = false;
                count++;
            }
            Array.Copy(values, row * size, staging, 0, count * size);
            GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, row, size, count,
                PixelFormat.Red, PixelType.UnsignedShort, staging);
            dirtyCount -= count;
            budget -= count;
            scanned += count;
            uploaded += count;
            uploadCursor = (row + count) & mask;
        }
        if (uploaded > 0) UploadGeneration++;
    }

    internal void Dispose()
    {
        if (TextureId != 0) GL.DeleteTexture(TextureId);
        TextureId = 0;
    }

    /// <summary>
    /// The mesher's side of it: a section's tops per cell of <paramref name="shape"/>, from its
    /// columns' tops in half blocks (or a negative number where a column has none), the mean or the
    /// highest as the shape says. Null when the columns are wider than a cell.
    /// </summary>
    internal static ushort[]? FromColumnTops(ReadOnlySpan<short> columnTopsHalf, int gridSize, int columnBlocks,
        Shape shape, out int side)
    {
        side = 0;
        int cell = shape.CellBlocks;
        if (columnBlocks <= 0 || columnBlocks > cell || cell % columnBlocks != 0) return null;
        int perCell = cell / columnBlocks;
        side = gridSize / perCell;
        var tops = new ushort[side * side];
        for (int j = 0; j < side; j++)
        for (int i = 0; i < side; i++)
        {
            int sum = 0, count = 0, highest = -1;
            for (int dz = 0; dz < perCell; dz++)
            for (int dx = 0; dx < perCell; dx++)
            {
                short top = columnTopsHalf[(j * perCell + dz) * gridSize + i * perCell + dx];
                if (top < 0) continue;
                sum += top;
                count++;
                if (top > highest) highest = top;
            }
            tops[j * side + i] = count == 0 ? (ushort)0
                : Encode(shape.Highest ? highest / 2f : sum / (2f * count));
        }
        return tops;
    }
}
