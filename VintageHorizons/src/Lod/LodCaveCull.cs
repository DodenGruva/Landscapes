using System.Runtime.CompilerServices;

namespace VintageHorizons;

/// <summary>
/// Fills cave systems that daylight never reaches, so their walls are never built.
///
/// WHY. The mesher emits a face for every run boundary nothing rests against, and a cave is
/// exactly a gap between two runs in a column. Buried caverns therefore get a floor, a
/// ceiling and walls, all of them sealed inside rock. Measured against the owner's cache,
/// that is about 30% of every vertex this mod produces - built, stored, uploaded and drawn
/// for an audience of nobody. The offline `cavefield` harness in the checks project is where
/// that figure comes from and is the place to re-measure it.
///
/// THE RULE.
///
/// Daylight, because connectivity alone is far too generous: this game's caves are long and
/// interconnected, so most of them touch the sky SOMEWHERE, and a rule that keeps anything
/// merely connected keeps nearly all of them. Skylight is a flood fill with a budget - full
/// strength falls straight down an open column, every other step costs distance - so asking
/// "is this lit" is the same walk as asking "is this connected", stopped early. It separates
/// a cave MOUTH, which daylight reaches, from the tunnel behind it, which does not. Nothing
/// needs to be stored for it: the game's own light values are not in the cache, but the rule
/// that produces them is a property of the shape, and the shape is what we have.
///
/// Underground connectivity is deliberately irrelevant. The owner wants cached terrain for
/// surface views only, so a dark tunnel is removable even when it eventually reaches another
/// entrance. Surface mouths, cliffs and overhangs are protected by the daylight reach.
///
/// WHY IT IS SAFE. Diffuse light spreads along every path, straight ones included, so
/// anything a straight line of sight could reach within the budget is lit and kept. Sight
/// travels only in straight lines; light reaches at least as far within that budget. Every
/// unknown is resolved toward keeping geometry - an absent neighbour counts as open air, an uncaptured column
/// counts as air, and the window's outer edge is treated as open sky - so the failure
/// direction is drawing something invisible, never removing something visible.
///
/// Straight surface sight survives beyond the diffuse-light budget. After the flood, a small
/// direction-independent line pass keeps dark air that shares an unobstructed lattice line with
/// exterior air above the captured terrain surface. A clear line crossing the complete local
/// window also fails open, because its real mouths may lie beyond the available snapshots. It does
/// not turn around corners and therefore does not restore the underground network rule the owner
/// rejected.
/// </summary>
public static class LodCaveCull
{
    /// <summary>Materials cave fill never carries; LodMesher.FillCovers reads the same rule.</summary>
    public const byte NoCarryFlags = LodPaletteEntry.FlagWater | LodPaletteEntry.FlagThin
        | LodPaletteEntry.FlagSkip | LodPaletteEntry.FlagSnowLayer;

    /// <summary>
    /// How far the conservative surface envelope spreads, in world blocks. Reach 64 protects
    /// the owner's deep-overhang fixture while keeping the measured surface-only removal near
    /// the 60% target. The 3x3 window's margin is exactly 64 columns at L0; zero-budget light
    /// arriving at the centre boundary is rejected.
    /// </summary>
    public const int DefaultReach = 64;

    /// <summary>
    /// Fewest column steps of spread used at every level.
    ///
    /// Light is measured in blocks but travels between COLUMNS, and a column covers more
    /// ground at every coarser level - 64 blocks at L6. A fixed block budget therefore
    /// cannot even leave one coarse column. Coarse snapshots have already discarded the
    /// sub-column openings they cannot represent, so culling only their still-enclosed air
    /// cannot remove an opening from that mesh. We preserve a useful lateral safety envelope
    /// by scaling the working budget to about four represented columns. This is strictly more
    /// conservative than pretending the original 32 blocks still describe coarse space, and
    /// lets the same rule operate at every rendered LOD without changing or duplicating the
    /// canonical cache hierarchy.
    /// </summary>
    const int MinimumColumnReach = 4;
    // Cell values reserve 254/255 for kept/solid. The coarsest level needs 256 world
    // blocks for exactly four columns; 253 is the byte-safe conservative equivalent and
    // still reaches every immediately adjacent represented column.
    const int MaximumReach = 253;

    // Pooled per thread, for the reason the mesher pools its own buffers: this is millions
    // of cells, it runs on every mesh build, and a fresh pair per job would churn the large
    // object heap continuously during streaming.
    [ThreadStatic] static Workspace? workspace;

    sealed class Workspace
    {
        public byte[] Cells = Array.Empty<byte>();
        // Target-region surface-sight halo marks: (GridSize + 2) x (GridSize + 2) x worldHeight,
        // allocated and cleared only when surface sightlines are enabled (~8.5x smaller than the
        // full 3x3 window).
        public byte[] Marks = Array.Empty<byte>();
        public int[] SurfaceTop = Array.Empty<int>();
        public ulong[] SightSolid = Array.Empty<ulong>();
        public ulong[] SightVisible = Array.Empty<ulong>();
        public ulong[] SightStateA = Array.Empty<ulong>();
        public ulong[] SightStateB = Array.Empty<ulong>();
        public int[] SightColumns = Array.Empty<int>();
        public List<int>[] Buckets = Array.Empty<List<int>>();
        public readonly List<int> Pocket = new();
        public readonly List<ulong> Runs = new();

        // The rebuilt section's arrays when the mesher borrows the result (0.4.131): the
        // column offsets were a fresh 16 KB on every mesh job, filled or not.
        public int[] Starts = Array.Empty<int>();
        public ulong[] RebuiltRuns = Array.Empty<ulong>();

        public void Ensure(int cells, int targetCells, int buckets, int columns, int worldHeight,
            int horizontalSpan, bool prepareSurfaceSight)
        {
            if (Cells.Length < cells)
                Cells = new byte[cells];
            else
                Array.Clear(Cells, 0, cells);

            if (prepareSurfaceSight)
            {
                if (Marks.Length < targetCells) Marks = new byte[targetCells];
                else Array.Clear(Marks, 0, targetCells);
                if (SurfaceTop.Length < columns) SurfaceTop = new int[columns];
                else Array.Clear(SurfaceTop, 0, columns);
                int words = (worldHeight + 63) >> 6;
                int sightWords = columns * words;
                if (SightSolid.Length < sightWords) SightSolid = new ulong[sightWords];
                else Array.Clear(SightSolid, 0, sightWords);
                if (SightVisible.Length < sightWords) SightVisible = new ulong[sightWords];
                else Array.Clear(SightVisible, 0, sightWords);
                if (SightStateA.Length < words) SightStateA = new ulong[words];
                if (SightStateB.Length < words) SightStateB = new ulong[words];
                if (SightColumns.Length < horizontalSpan) SightColumns = new int[horizontalSpan];
            }

            if (Buckets.Length < buckets + 1)
            {
                Buckets = new List<int>[buckets + 1];
                for (int i = 0; i <= buckets; i++) Buckets[i] = new List<int>();
            }
            else
            {
                for (int i = 0; i <= buckets; i++) Buckets[i].Clear();
            }
        }
    }

    const byte Solid = 255;
    const byte Kept = 254;      // dark, but kept by an unobstructed straight surface sightline
    const byte Dark = 0;

    // Surface-sight halo visit bit, kept in target-region Marks beside the 1..253 light levels.
    const byte MarkSurfaceSight = 4;

    sealed class RetentionCounters
    {
        public long SectionsAccounted;
        public long UncapturedColumns;
        public long LitCells, LitFaces;                 // daylight reached it within the budget
        public long SightCells, SightFaces;             // straight surface sight reached it
        public long RouteCells, RouteFaces;             // dark, kept as backbone between known terminals
        public long UnknownCells, UnknownFaces;         // dark, kept by a terminal from unknown territory
        public long NoFillCells, NoFillFaces;           // dark and removable, but the column has no rock
        public long WaterCells, WaterFaces;             // fluid: never classified at all
        public long RemovedCells, RemovedFaces;         // dark, filled - the success case
    }

    static RetentionCounters? activeRetention =
        string.Equals(Environment.GetEnvironmentVariable("VINTAGEHORIZONS_CAVE_TELEMETRY"),
            "1", StringComparison.Ordinal)
            ? new RetentionCounters()
            : null;

    /// <summary>
    /// Diagnostic switch for the per-section subterranean face-counting sweep (<see cref="Account"/>).
    /// Off by default in normal play; opt in via VINTAGEHORIZONS_CAVE_TELEMETRY=1 or `.dlcavecull stats on`.
    /// </summary>
    public static bool RetentionTelemetryEnabled
    {
        get => Volatile.Read(ref activeRetention) != null;
        set
        {
            if (value)
            {
                if (Volatile.Read(ref activeRetention) == null)
                    Interlocked.CompareExchange(ref activeRetention, new RetentionCounters(), null);
            }
            else
            {
                Volatile.Write(ref activeRetention, null);
            }
        }
    }

    /// <summary>Atomically enables telemetry on a fresh accumulator so an in-flight worker cannot split a tally.</summary>
    public static void EnableFreshRetention() =>
        Volatile.Write(ref activeRetention, new RetentionCounters());

    // ---------------------------------------------------------------------------------
    // RETENTION TELEMETRY
    //
    // A screenshot can show a cave that survived; it cannot say which safety rule saved
    // it. The rule fails open in six distinguishable ways and they imply completely
    // different fixes - more reach, a global graph, a portal identity, a fluid pass, or
    // nothing at all - so guessing between them is how a large piece of work gets funded
    // on the wrong diagnosis.
    //
    // Counted over the CENTRE section of each classification window only. The window is a
    // 3x3 and recentres for every mesh job, so counting the margin would count the same
    // terrain nine times.
    //
    // "Faces" is the count of unit cell-faces where a counted cell meets solid (for air)
    // or meets air (for water). The mesher merges those greedily before emitting, so
    // faces x 4 is an UPPER bound on vertices, not a prediction - it is here to weight
    // cells by roughly how much geometry they are responsible for.
    // ---------------------------------------------------------------------------------

    public static void ResetRetention()
    {
        if (Volatile.Read(ref activeRetention) != null)
            Volatile.Write(ref activeRetention, new RetentionCounters());
    }

    /// <summary>One reason's tally: cells, and the cell-faces they are responsible for.</summary>
    public readonly record struct Reason(long Cells, long Faces);

    /// <summary>
    /// The whole breakdown, readable by a check rather than only by a person squinting at
    /// a log line. Telemetry that nothing can assert on is telemetry that can quietly
    /// start counting zero.
    /// </summary>
    public readonly record struct Retention(
        long Sections, long UncapturedColumns,
        Reason Removed, Reason Lit, Reason Sight, Reason Route,
        Reason Unknown, Reason NoFill, Reason Water)
    {
        public long SubterraneanCells =>
            Removed.Cells + Lit.Cells + Sight.Cells + Route.Cells
            + Unknown.Cells + NoFill.Cells + Water.Cells;
    }

    public static Retention CurrentRetention()
    {
        RetentionCounters? c = Volatile.Read(ref activeRetention);
        if (c == null) return default;
        return new(
            Interlocked.Read(ref c.SectionsAccounted),
            Interlocked.Read(ref c.UncapturedColumns),
            new Reason(Interlocked.Read(ref c.RemovedCells), Interlocked.Read(ref c.RemovedFaces)),
            new Reason(Interlocked.Read(ref c.LitCells), Interlocked.Read(ref c.LitFaces)),
            new Reason(Interlocked.Read(ref c.SightCells), Interlocked.Read(ref c.SightFaces)),
            new Reason(Interlocked.Read(ref c.RouteCells), Interlocked.Read(ref c.RouteFaces)),
            new Reason(Interlocked.Read(ref c.UnknownCells), Interlocked.Read(ref c.UnknownFaces)),
            new Reason(Interlocked.Read(ref c.NoFillCells), Interlocked.Read(ref c.NoFillFaces)),
            new Reason(Interlocked.Read(ref c.WaterCells), Interlocked.Read(ref c.WaterFaces)));
    }

    /// <summary>
    /// One block of lines, one reason per line, for the client log. Multi-line on purpose:
    /// the owner cannot copy game chat, so the readable form has to be the logged one.
    /// </summary>
    public static string DescribeRetention()
    {
        Retention r = CurrentRetention();
        if (r.Sections == 0)
        {
            return RetentionTelemetryEnabled
                ? "cull reasons: no completed sections"
                : "cull reasons: off by default (run .dlcavecull stats on to record)";
        }
        long total = r.SubterraneanCells;

        string Line(string name, Reason reason) =>
            $"\n    {name,-28} {reason.Cells,14:n0} cells {Share(reason.Cells, total),6:0.0}%"
            + $" ~{reason.Faces * 4,14:n0} vertices"
            + $"  ({reason.Cells / (double)r.Sections:0.0} cells/section)";

        return $"cull reasons over {r.Sections:n0} completed sections"
            + $" ({total:n0} subterranean cells,"
            + $" {r.UncapturedColumns:n0} uncaptured columns)"
            + Line("REMOVED dark and filled", r.Removed)
            + Line("kept lit by daylight", r.Lit)
            + Line("kept by surface sight", r.Sight)
            + Line("kept dark route (legacy)", r.Route)
            + Line("kept dark unknown (legacy)", r.Unknown)
            + Line("kept no opaque fill", r.NoFill)
            + Line("water never classified", r.Water);
    }

    static double Share(long part, long whole) => whole > 0 ? part * 100.0 / whole : 0.0;

    /// <summary>
    /// One internally consistent view of the cave-cull result for a mesh build. The
    /// rebuilt section supplies the geometry, while the borrowed classification supplies
    /// the effective filled state immediately across its four edges. Both must come from
    /// the same pass: comparing a filled column with the original unfilled neighbour is
    /// exactly how the first implementation manufactured walls through every cavern.
    /// </summary>
    internal readonly struct Prepared
    {
        readonly byte[]? cells;
        readonly int span;
        readonly int margin;
        readonly int worldHeight;

        public SectionSnapshot Self { get; }
        public bool HasBoundaryCoverage => cells != null;
        internal int WorldHeight => worldHeight;
        internal ReadOnlySpan<byte> CellsSpan => cells == null
            ? ReadOnlySpan<byte>.Empty
            : cells.AsSpan(0, span * span * worldHeight);

        public Prepared(SectionSnapshot self)
        {
            Self = self;
            cells = null;
            span = margin = worldHeight = 0;
        }

        public Prepared(SectionSnapshot self, byte[] cells,
            int span, int margin, int worldHeight)
        {
            Self = self;
            this.cells = cells;
            this.span = span;
            this.margin = margin;
            this.worldHeight = worldHeight;
        }

        /// <summary>
        /// Whether air at a column relative to the section was classified for filling.
        /// The mesher asks for x=-1/x=Grid or z=-1/z=Grid, the immediately adjacent neighbour
        /// columns, and for the section's own columns beside glacier ice on a chunk plane
        /// (LodMesher.SeeThroughCell); all lie inside the same 3x3 classification window.
        /// </summary>
        public bool Fills(int cx, int cz, int y)
        {
            if (cells == null || y < 0 || y >= worldHeight) return false;
            int wx = cx + margin;
            int wz = cz + margin;
            if (wx < 0 || wx >= span || wz < 0 || wz >= span) return false;
            return cells[Index(wx, wz, y, span, worldHeight)] == Dark;
        }
    }

    /// <summary>
    /// The section with unreachable cavities filled, or the same instance when there was
    /// nothing to fill. Neighbours are read for context only and are never modified.
    /// </summary>
    /// <param name="reach">Daylight reach in world blocks; zero or less disables the pass.</param>
    public static SectionSnapshot FillUnseen(
        SectionSnapshot self, SectionSnapshot?[] neighbors, int level, int reach)
        => Prepare(self, neighbors, level, reach, preserveSurfaceSight: true,
            borrowRebuild: false).Self;

    /// <summary>Measurement-only switch used by the offline cache harness for a paired baseline.</summary>
    internal static SectionSnapshot FillUnseen(
        SectionSnapshot self, SectionSnapshot?[] neighbors, int level, int reach,
        bool preserveSurfaceSight)
        => Prepare(self, neighbors, level, reach, preserveSurfaceSight, borrowRebuild: false).Self;

    /// <summary>
    /// Prepare the filled section and the matching edge classification for one immediate
    /// mesh build. Both borrow the thread-local workspace - since 0.4.131 the filled section's
    /// runs and column offsets too - and must not be retained after another cave-cull call on
    /// this thread.
    /// </summary>
    internal static Prepared Prepare(
        SectionSnapshot self, SectionSnapshot?[] neighbors, int level, int reach)
        => Prepare(self, neighbors, level, reach, preserveSurfaceSight: true, borrowRebuild: true);

    /// <summary>Checks seam: force the original daylight seeding path for raw-byte A/B verification.</summary>
    internal static bool ForceLegacyDaylightForChecks;

    /// <summary>Checks seam: inspect <see cref="Prepared"/> with surface sight on or off.</summary>
    internal static Prepared Prepare(
        SectionSnapshot self, SectionSnapshot?[] neighbors, int level, int reach,
        bool preserveSurfaceSight, bool borrowRebuild)
    {
        if (reach <= 0) return new Prepared(self);

        int step = LodWorld.ColumnStepBlocks(level);
        int effectiveReach = Math.Min(MaximumReach,
            Math.Max(reach, MinimumColumnReach * step));

        int grid = LodSection.GridSize;

        // The whole neighbour, not just as far as the light can travel.
        //
        // The window's outer wall is treated as open sky, because what lies beyond it is
        // unknown and keeping geometry is the safe answer. That makes the wall a light
        // SOURCE, so it has to stand further off than the light can reach or it floods the
        // section it was meant to protect and rescues caves that are genuinely dark. A
        // margin equal to the reach puts it exactly in range; a margin of a full section
        // puts it out of range, and costs nothing extra because the neighbour snapshot is
        // already in hand. Measured against the owner's cache this is the difference
        // between removing 15% of the geometry and removing about 30%.
        int margin = grid;
        int span = grid + margin * 2;

        int worldHeight = HighestBlock(self, neighbors) + 2;
        if (worldHeight <= 2) return new Prepared(self);

        int targetSpan = grid + 2;
        Workspace work = workspace ??= new Workspace();
        work.Ensure(span * span * worldHeight, targetSpan * targetSpan * worldHeight,
            effectiveReach, span * span, worldHeight, span, preserveSurfaceSight);

        bool surfaceMatchesOccupancy = BuildOccupancy(work, self, neighbors, span, margin,
            worldHeight, preserveSurfaceSight);
        bool useBulkSky = preserveSurfaceSight && surfaceMatchesOccupancy && !ForceLegacyDaylightForChecks;
        SpreadDaylight(work, span, worldHeight, effectiveReach, step, useBulkSky);
        if (preserveSurfaceSight) KeepSurfaceSightlines(work, span, margin, worldHeight);

        SectionSnapshot filled = Rebuild(work, self, span, margin, worldHeight, borrowRebuild);
        RetentionCounters? counters = Volatile.Read(ref activeRetention);
        if (counters != null)
            Account(counters, work, self, span, margin, worldHeight, preserveSurfaceSight);
        return new Prepared(filled, work.Cells, span, margin, worldHeight);
    }

    static int Index(int x, int z, int y, int span, int worldHeight) =>
        (z * span + x) * worldHeight + y;

    static int TargetMarkIndex(int x, int z, int y, int targetMin, int targetSpan, int worldHeight) =>
        ((z - targetMin) * targetSpan + (x - targetMin)) * worldHeight + y;

    static int HighestBlock(SectionSnapshot self, SectionSnapshot?[] neighbors)
    {
        int top = HighestBlock(self);
        foreach (SectionSnapshot? nb in neighbors)
        {
            if (nb != null) top = Math.Max(top, HighestBlock(nb));
        }
        return top;
    }

    static int HighestBlock(SectionSnapshot section)
    {
        int top = 0;
        int columns = LodSection.GridSize * LodSection.GridSize;
        for (int col = 0; col < columns; col++)
        {
            if (!section.Captured[col]) continue;
            Span<ulong> runs = section.ColumnRuns(col);
            if (runs.Length > 0) top = Math.Max(top, LodSection.RunYTop(runs[0]));
        }
        return top;
    }

    /// <summary>
    /// Which snapshot owns a window column, and its index within it. Only the four edge
    /// neighbours are supplied to a mesh job, so a diagonal corner has no source and is left
    /// as air - one more place the unknown is resolved toward keeping geometry.
    /// </summary>
    static bool Locate(SectionSnapshot self, SectionSnapshot?[] neighbors,
        int wx, int wz, int margin, out SectionSnapshot section, out int column)
    {
        int grid = LodSection.GridSize;
        int lx = wx - margin;
        int lz = wz - margin;

        SectionSnapshot? found;
        if (lx >= 0 && lx < grid && lz >= 0 && lz < grid) found = self;
        else if (lz >= 0 && lz < grid) found = lx < 0 ? neighbors[0] : neighbors[1];
        else if (lx >= 0 && lx < grid) found = lz < 0 ? neighbors[2] : neighbors[3];
        else if (neighbors.Length > 7)
        {
            // Corner. Supplied for light only; nothing here answers a side-covered question.
            found = lz < 0
                ? (lx < 0 ? neighbors[4] : neighbors[5])
                : (lx < 0 ? neighbors[6] : neighbors[7]);
        }
        else found = null;                       // nothing supplies it: treated as open air

        if (found == null) { section = self; column = 0; return false; }

        column = LodSection.ColumnIndex((lx + grid) % grid, (lz + grid) % grid);
        section = found;
        return true;
    }

    static bool BuildOccupancy(Workspace work, SectionSnapshot self, SectionSnapshot?[] neighbors,
        int span, int margin, int worldHeight, bool prepareSurfaceSight)
    {
        byte[] cells = work.Cells;
        int[] surfaceTop = work.SurfaceTop;
        ulong[] solidBits = work.SightSolid;
        int words = (worldHeight + 63) >> 6;
        bool surfaceMatchesOccupancy = true;

        for (int wz = 0; wz < span; wz++)
        {
            int rowCol = wz * span;
            for (int wx = 0; wx < span; wx++)
            {
                if (!Locate(self, neighbors, wx, wz, margin, out SectionSnapshot section, out int col))
                    continue; // absent: all air (fail-open)
                if (!section.Captured[col])
                    continue; // uncaptured: all air (fail-open)

                Span<ulong> columnRuns = section.ColumnRuns(col);
                int colIdx = rowCol + wx;
                int topForSight = columnRuns.Length == 0
                    ? 0 : Math.Clamp(LodSection.RunYTop(columnRuns[0]), 0, worldHeight);
                if (prepareSurfaceSight) surfaceTop[colIdx] = topForSight;

                int colBase = colIdx * worldHeight;
                int bitBase = colIdx * words;
                int occupiedTop = 0;
                foreach (ulong run in columnRuns)
                {
                    int yTop = Math.Min(worldHeight, LodSection.RunYTop(run));
                    int yBottom = Math.Max(0, LodSection.RunYBottom(run));
                    if (yTop <= yBottom) continue;

                    if (yTop > occupiedTop) occupiedTop = yTop;
                    cells.AsSpan(colBase + yBottom, yTop - yBottom).Fill(Solid);
                    if (prepareSurfaceSight)
                    {
                        int first = yBottom >> 6;
                        int last = (yTop - 1) >> 6;
                        ulong head = ulong.MaxValue << (yBottom & 63);
                        ulong tail = ulong.MaxValue >> (63 - ((yTop - 1) & 63));
                        if (first == last)
                        {
                            solidBits[bitBase + first] |= head & tail;
                        }
                        else
                        {
                            solidBits[bitBase + first] |= head;
                            for (int w = first + 1; w < last; w++) solidBits[bitBase + w] = ulong.MaxValue;
                            solidBits[bitBase + last] |= tail;
                        }
                    }
                }
                if (occupiedTop != topForSight) surfaceMatchesOccupancy = false;
            }
        }
        return surfaceMatchesOccupancy;
    }

    // Horizontal projections for the 26-neighbour direction set. Each is combined with vertical
    // deltas -1, 0 and +1 below. The remaining pure-vertical pair is already covered exactly by
    // the daylight flood's free downward propagation.
    static readonly (int X, int Z)[] SurfaceSightDirections =
    {
        (1, 0), (0, 1), (1, 1), (1, -1),
    };
    const int SurfaceSightClearance = 4;

    /// <summary>
    /// Keep dark cells that lie on an unobstructed straight lattice line containing real exterior
    /// air. Exterior is derived independently for every captured column from its highest stored
    /// run; it has no sea-level assumption. Unknown columns have top zero and therefore fail open.
    /// A second, deliberately conservative case keeps a line that crosses the complete local
    /// window without obstruction. The middle section of a long mountain tunnel cannot see either
    /// real mouth in its 3x3 input, so requiring an in-window exterior seed would plug it.
    ///
    /// Vertical occupancy is packed into 64-bit words. One operation advances 64 independent rays
    /// to the next horizontal column, shifting the word for a rising or falling sightline. Only
    /// lines intersecting the centre section or its one-cell mesh boundary are scanned. Direction
    /// state is cleared for every line, and accumulated results are never used as seeds, so two
    /// directions cannot combine into an unbounded turn around a corner. A four-block, 26-way air
    /// halo around a proven ray preserves the nearby floor, ceiling, sidewalls and diagonal tunnel
    /// contour, but is stopped by solid terrain and by the fixed distance rather than following the
    /// cave network.
    /// </summary>
    static void KeepSurfaceSightlines(Workspace work, int span, int margin, int worldHeight)
    {
        byte[] cells = work.Cells;
        byte[] marks = work.Marks;
        int[] surfaceTop = work.SurfaceTop;
        ulong[] solid = work.SightSolid;
        ulong[] visible = work.SightVisible;
        ulong[] stateA = work.SightStateA;
        ulong[] stateB = work.SightStateB;
        int[] columns = work.SightColumns;
        int grid = LodSection.GridSize;
        int targetMin = margin - 1;
        int targetMax = margin + grid;
        int targetSpan = grid + 2;
        int words = (worldHeight + 63) >> 6;

        foreach ((int dx, int dz) in SurfaceSightDirections)
        {
            int xEntry = dx > 0 ? 0 : span - 1;
            int zEntry = dz > 0 ? 0 : span - 1;

            if (dx != 0)
            {
                for (int z = 0; z < span; z++)
                    ScanLine(xEntry, z, dx, dz);
            }
            if (dz != 0)
            {
                for (int x = 0; x < span; x++)
                {
                    if (dx != 0 && x == xEntry) continue;
                    ScanLine(x, zEntry, dx, dz);
                }
            }
        }

        List<int> halo = work.Pocket;
        halo.Clear();
        for (int z = targetMin; z <= targetMax; z++)
        {
            for (int x = targetMin; x <= targetMax; x++)
            {
                int column = z * span + x;
                int bitBase = column * words;
                for (int word = 0; word < words; word++)
                {
                    ulong bits = visible[bitBase + word];
                    while (bits != 0)
                    {
                        int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                        int y = (word << 6) + bit;
                        int i = Index(x, z, y, span, worldHeight);
                        if (cells[i] == Dark)
                        {
                            cells[i] = Kept;
                            marks[TargetMarkIndex(x, z, y, targetMin, targetSpan, worldHeight)] |= MarkSurfaceSight;
                            halo.Add(i);
                        }
                        bits &= bits - 1;
                    }
                }
            }
        }

        int layerStart = 0;
        int layerEnd = halo.Count;
        for (int distance = 1; distance <= SurfaceSightClearance; distance++)
        {
            for (int at = layerStart; at < layerEnd; at++)
            {
                int i = halo[at];
                int y = i % worldHeight;
                int column = i / worldHeight;
                int x = column % span;
                int z = column / span;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0 && dz == 0) continue;
                            KeepNearby(x + dx, z + dz, y + dy);
                        }
                    }
                }
            }
            layerStart = layerEnd;
            layerEnd = halo.Count;
            if (layerStart == layerEnd) break;
        }

        void KeepNearby(int x, int z, int y)
        {
            if (x < targetMin || x > targetMax || z < targetMin || z > targetMax
                || y < 0 || y >= worldHeight) return;
            int nearby = Index(x, z, y, span, worldHeight);
            int markIndex = TargetMarkIndex(x, z, y, targetMin, targetSpan, worldHeight);
            if (cells[nearby] == Solid || (marks[markIndex] & MarkSurfaceSight) != 0) return;
            marks[markIndex] |= MarkSurfaceSight;
            if (cells[nearby] == Dark) cells[nearby] = Kept;
            halo.Add(nearby);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        void ScanLine(int sx, int sz, int dx, int dz)
        {
            int count = 0;
            int firstTarget = -1;
            int lastTarget = -1;
            for (int x = sx, z = sz;
                 x >= 0 && x < span && z >= 0 && z < span;
                 x += dx, z += dz)
            {
                columns[count] = z * span + x;
                if (x >= targetMin && x <= targetMax && z >= targetMin && z <= targetMax)
                {
                    if (firstTarget < 0) firstTarget = count;
                    lastTarget = count;
                }
                count++;
            }
            if (firstTarget < 0) return;

            for (int dy = -1; dy <= 1; dy++)
            {
                Sweep(count, dy, reverse: false, firstTarget, lastTarget);
                Sweep(count, -dy, reverse: true, firstTarget, lastTarget);
                SweepThroughWindow(count, dy, firstTarget, lastTarget);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        void Sweep(int count, int dy, bool reverse, int firstTarget, int lastTarget)
        {
            Array.Clear(stateA, 0, words);
            ulong[] prior = stateA;
            ulong[] next = stateB;
            int steps = reverse ? count - firstTarget : lastTarget + 1;

            for (int stepAt = 0; stepAt < steps; stepAt++)
            {
                int idx = reverse ? count - 1 - stepAt : stepAt;
                int column = columns[idx];
                int bitBase = column * words;
                int top = surfaceTop[column];

                for (int word = 0; word < words; word++)
                {
                    int bottom = word << 6;
                    int validBits = Math.Min(64, worldHeight - bottom);
                    ulong valid = validBits == 64
                        ? ulong.MaxValue : (1UL << validBits) - 1;
                    int localTop = top - bottom;
                    ulong exterior = localTop <= 0
                        ? valid
                        : localTop >= validBits ? 0 : (ulong.MaxValue << localTop) & valid;

                    ulong shifted = dy switch
                    {
                        > 0 => (prior[word] << 1)
                            | (word > 0 ? prior[word - 1] >> 63 : 0),
                        < 0 => (prior[word] >> 1)
                            | (word + 1 < words ? prior[word + 1] << 63 : 0),
                        _ => prior[word],
                    };
                    next[word] = (shifted | exterior) & ~solid[bitBase + word] & valid;
                }

                if (reverse ? idx <= lastTarget : idx >= firstTarget)
                {
                    for (int word = 0; word < words; word++)
                        visible[bitBase + word] |= next[word];
                }

                (prior, next) = (next, prior);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        void SweepThroughWindow(int count, int dy, int firstTarget, int lastTarget)
        {
            // A straight ray across the complete window survives iff every column along
            // 0..count-1 is air at height y(at) = y0 + at * dy inside [0, worldHeight).
            if (dy == 0)
            {
                for (int word = 0; word < words; word++)
                {
                    int validBits = Math.Min(64, worldHeight - (word << 6));
                    ulong open = validBits == 64 ? ulong.MaxValue : (1UL << validBits) - 1;
                    for (int at = 0; at < count && open != 0; at++)
                        open &= ~solid[columns[at] * words + word];
                    if (open == 0) continue;
                    for (int at = firstTarget; at <= lastTarget; at++)
                        visible[columns[at] * words + word] |= open;
                }
                return;
            }

            // A sloped ray moves by count - 1 blocks vertically; none can stay in [0, worldHeight)
            // when count > worldHeight.
            if (count > worldHeight) return;
            int maxStart = worldHeight - count;
            for (int baseY = 0; baseY <= maxStart; baseY += 64)
            {
                int groupLen = Math.Min(64, maxStart - baseY + 1);
                ulong open = groupLen == 64 ? ulong.MaxValue : (1UL << groupLen) - 1;
                for (int at = 0; at < count && open != 0; at++)
                {
                    int y = dy > 0 ? baseY + at : baseY + (count - 1 - at);
                    int w = y >> 6;
                    int b = y & 63;
                    int bitBase = columns[at] * words;
                    ulong s = b == 0
                        ? solid[bitBase + w]
                        : (solid[bitBase + w] >> b)
                            | (w + 1 < words ? solid[bitBase + w + 1] << (64 - b) : 0UL);
                    open &= ~s;
                }
                if (open == 0) continue;

                for (int at = firstTarget; at <= lastTarget; at++)
                {
                    int y = dy > 0 ? baseY + at : baseY + (count - 1 - at);
                    int w = y >> 6;
                    int b = y & 63;
                    int bitBase = columns[at] * words;
                    if (b == 0)
                    {
                        visible[bitBase + w] |= open;
                    }
                    else
                    {
                        visible[bitBase + w] |= open << b;
                        if (w + 1 < words) visible[bitBase + w + 1] |= open >> (64 - b);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Daylight from the sky and from the window's outer wall. Full strength falls straight
    /// down an open column for free, the way sunlight does; a sideways step costs the width
    /// of a column and any other step costs one block.
    ///
    /// Buckets are drained brightest first, so a cell settles at its true value the first
    /// time it is written and nothing is ever revisited: the free downward step lands back
    /// in the bucket being drained, and every dimmer step lands in a later one.
    /// </summary>
    static void SpreadDaylight(Workspace work, int span, int worldHeight, int reach, int step,
        bool useBulkSky)
    {
        byte[] cells = work.Cells;
        List<int>[] buckets = work.Buckets;

        void Seed(int x, int z, int y)
        {
            int i = Index(x, z, y, span, worldHeight);
            if (cells[i] != Dark) return;
            cells[i] = (byte)reach;
            buckets[reach].Add(i);
        }

        if (useBulkSky)
        {
            int[] surfaceTop = work.SurfaceTop;
            byte reachByte = (byte)reach;
            int totalCols = span * span;

            // 1. Bulk-mark unobstructed sky [surfaceTop[col], worldHeight) at full daylight without
            // queuing it: free downward fall already reaches every cell in that range and stops at
            // solid surfaceTop[col] - 1, upward moves stay in sky, and horizontal exits can improve
            // only sub-surface air in a taller neighbour (seeded in step 3 below).
            for (int col = 0; col < totalCols; col++)
            {
                int top = surfaceTop[col];
                if (top < worldHeight)
                    cells.AsSpan(col * worldHeight + top, worldHeight - top).Fill(reachByte);
            }

            // 2. Seed subterranean air on the four exterior walls at full daylight before side
            // openings so wall cavities always retain reach rather than reach - step.
            for (int t = 0; t < span; t++)
            {
                SeedWallColumn(0, t);
                SeedWallColumn(span - 1, t);
                SeedWallColumn(t, 0);
                SeedWallColumn(t, span - 1);
            }

            void SeedWallColumn(int x, int z)
            {
                int col = z * span + x;
                int top = surfaceTop[col];
                int colBase = col * worldHeight;
                for (int y = 0; y < top; y++)
                {
                    int i = colBase + y;
                    if (cells[i] != Dark) continue;
                    cells[i] = reachByte;
                    buckets[reach].Add(i);
                }
            }

            // 3. Seed sub-surface horizontal openings beside shorter columns at reach - step.
            // Must run after step 2 (exterior wall seeding) and before the bucket drain.
            if (reach > step)
            {
                int sideLevel = reach - step;
                byte sideByte = (byte)sideLevel;
                List<int> sideBucket = buckets[sideLevel];

                void SeedSideOpening(int colBase, int yFrom, int yTo)
                {
                    for (int y = yFrom; y < yTo; y++)
                    {
                        int i = colBase + y;
                        if (cells[i] != Dark) continue;
                        cells[i] = sideByte;
                        sideBucket.Add(i);
                    }
                }

                for (int z = 0; z < span; z++)
                {
                    int rowCol = z * span;
                    for (int x = 0; x < span; x++)
                    {
                        int col = rowCol + x;
                        int top = surfaceTop[col];
                        if (x + 1 < span)
                        {
                            int eastCol = col + 1;
                            int eastTop = surfaceTop[eastCol];
                            if (eastTop > top) SeedSideOpening(eastCol * worldHeight, top, eastTop);
                            else if (top > eastTop) SeedSideOpening(col * worldHeight, eastTop, top);
                        }
                        if (z + 1 < span)
                        {
                            int southCol = col + span;
                            int southTop = surfaceTop[southCol];
                            if (southTop > top) SeedSideOpening(southCol * worldHeight, top, southTop);
                            else if (top > southTop) SeedSideOpening(col * worldHeight, southTop, top);
                        }
                    }
                }
            }
        }
        else
        {
            // Original seeding path: retained when surface sight / surfaceTop data is unavailable
            // or when a column's first run differs from its occupied top.
            for (int y = 0; y < worldHeight; y++)
            {
                for (int t = 0; t < span; t++)
                {
                    Seed(0, t, y);
                    Seed(span - 1, t, y);
                    Seed(t, 0, y);
                    Seed(t, span - 1, y);
                }
            }
            for (int z = 0; z < span; z++)
            {
                for (int x = 0; x < span; x++) Seed(x, z, worldHeight - 1);
            }
        }

        void Spread(int x, int z, int y, int value)
        {
            if (value <= 0) return;
            if (x < 0 || x >= span || z < 0 || z >= span || y < 0 || y >= worldHeight) return;
            int i = Index(x, z, y, span, worldHeight);
            if (cells[i] == Solid || cells[i] >= value) return;
            cells[i] = (byte)value;
            buckets[value].Add(i);
        }

        for (int level = reach; level >= 1; level--)
        {
            List<int> bucket = buckets[level];

            // Indexed rather than foreach: a free downward step appends to this same bucket
            // while it is being drained, and those cells have to be drained too.
            for (int at = 0; at < bucket.Count; at++)
            {
                int i = bucket[at];
                if (cells[i] != level) continue;              // a brighter path got here first

                int column = Math.DivRem(i, worldHeight, out int y);
                int z = Math.DivRem(column, span, out int x);

                Spread(x, z, y - 1, level == reach ? reach : level - 1);
                Spread(x, z, y + 1, level - 1);
                Spread(x - 1, z, y, level - step);
                Spread(x + 1, z, y, level - step);
                Spread(x, z - 1, y, level - step);
                Spread(x, z + 1, y, level - step);
            }
        }
    }

    /// <summary>
    /// The section's runs with unreachable cavities turned to rock. A column with nothing to
    /// fill keeps its stored runs unchanged, so an untouched column cannot drift through a
    /// rebuild; a section with nothing to fill anywhere returns the original snapshot and
    /// allocates nothing at all.
    /// </summary>
    /// <param name="borrow">
    /// Build the filled section in the workspace's own arrays rather than new ones. Its runs
    /// array is then longer than its content, which readers never see: they go through the
    /// column offsets. Only for a result that dies with the calling mesh job.
    /// </param>
    static SectionSnapshot Rebuild(Workspace work, SectionSnapshot self,
        int span, int margin, int worldHeight, bool borrow)
    {
        byte[] cells = work.Cells;
        int grid = LodSection.GridSize;
        List<ulong> runs = work.Runs;
        runs.Clear();

        // Every entry is written below: each column's offset first, then the end.
        int[] starts = borrow
            ? (work.Starts.Length == grid * grid + 1 ? work.Starts : work.Starts = new int[grid * grid + 1])
            : new int[grid * grid + 1];
        bool changed = false;

        for (int cz = 0; cz < grid; cz++)
        {
            for (int cx = 0; cx < grid; cx++)
            {
                int col = LodSection.ColumnIndex(cx, cz);
                starts[col] = runs.Count;
                if (!self.Captured[col]) continue;

                Span<ulong> source = self.ColumnRuns(col);
                if (source.Length == 0) continue;

                int wx = cx + margin;
                int wz = cz + margin;
                int columnTop = Math.Min(worldHeight, LodSection.RunYTop(source[0]));
                int columnBottom = Math.Max(0, LodSection.RunYBottom(source[^1]));
                if (columnTop <= columnBottom)
                {
                    foreach (ulong run in source) runs.Add(run);
                    continue;
                }

                bool anyFilled = cells.AsSpan(Index(wx, wz, columnBottom, span, worldHeight),
                    columnTop - columnBottom).IndexOf(Dark) >= 0;
                if (!anyFilled)
                {
                    foreach (ulong run in source) runs.Add(run);
                    continue;
                }

                // A coarse column can contain water or thin cover beside a cavity without
                // containing any opaque terrain at all. Such a column has no honest rock
                // material to extend into the gap. Leaving it unchanged is the fail-open
                // answer; borrowing water creates translucent cave plugs, while borrowing
                // another column changes terrain identity.
                bool hasOpaqueFill = false;
                foreach (ulong run in source)
                {
                    int pid = LodSection.RunPaletteId(run);
                    byte flags = self.PaletteFlags[pid];
                    if ((flags & (LodPaletteEntry.FlagWater | LodPaletteEntry.FlagThin
                        | LodPaletteEntry.FlagSkip | LodPaletteEntry.FlagSnowLayer)) == 0)
                    {
                        hasOpaqueFill = true;
                        break;
                    }
                }
                if (!hasOpaqueFill)
                {
                    foreach (ulong run in source) runs.Add(run);
                    continue;
                }

                changed = true;
                RebuildColumn(cells, source, runs, wx, wz,
                    columnBottom, columnTop, span, worldHeight, self.PaletteFlags);
            }
        }
        starts[grid * grid] = runs.Count;

        if (!changed) return self;

        ulong[] rebuiltRuns;
        if (borrow)
        {
            if (work.RebuiltRuns.Length < runs.Count)
                work.RebuiltRuns = new ulong[LodMeshArrays.PooledLength(runs.Count)];
            runs.CopyTo(work.RebuiltRuns);
            rebuiltRuns = work.RebuiltRuns;
        }
        else
        {
            rebuiltRuns = runs.ToArray();
        }

        return new SectionSnapshot
        {
            Runs = rebuiltRuns,
            ColumnStart = starts,
            Captured = self.Captured,
            SnowStateObservedBits = self.SnowStateObservedBits,
            SnowCoveredBits = self.SnowCoveredBits,
            PaletteColors = self.PaletteColors,
            PaletteFlags = self.PaletteFlags,
            PaletteTintSlots = self.PaletteTintSlots,
            PaletteTextureSlots = self.PaletteTextureSlots,
            PaletteWallXColors = self.PaletteWallXColors,
            PaletteWallZColors = self.PaletteWallZColors,
            PaletteCrossedShapes = self.PaletteCrossedShapes,
            PaletteCanopy = self.PaletteCanopy,
            PaletteSeeThroughInVanilla = self.PaletteSeeThroughInVanilla,
            PaletteWetWater = self.PaletteWetWater,
            PaletteSubBlock = self.PaletteSubBlock,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static void RebuildColumn(byte[] cells, Span<ulong> source, List<ulong> runs,
        int wx, int wz, int columnBottom, int columnTop, int span, int worldHeight,
        byte[] paletteFlags)
    {
        int height = columnTop - columnBottom;
        Span<bool> occupied = height <= 512 ? stackalloc bool[height] : new bool[height];
        Span<int> palette = height <= 512 ? stackalloc int[height] : new int[height];
        Span<bool> known = height <= 512 ? stackalloc bool[height] : new bool[height];

        for (int y = columnBottom; y < columnTop; y++)
        {
            int at = y - columnBottom;
            byte value = cells[Index(wx, wz, y, span, worldHeight)];
            occupied[at] = value == Solid || value == Dark;
            palette[at] = 0;
            known[at] = false;
        }
        foreach (ulong run in source)
        {
            int top = Math.Min(columnTop, LodSection.RunYTop(run));
            int bottom = Math.Max(columnBottom, LodSection.RunYBottom(run));
            int pid = LodSection.RunPaletteId(run);
            for (int y = bottom; y < top; y++)
            {
                palette[y - columnBottom] = pid;
                known[y - columnBottom] = true;
            }
        }

        // A filled cell takes the material below it, then the one above for a pocket that
        // bottoms out the column with nothing beneath it to inherit from.
        int carried = -1;
        for (int at = 0; at < height; at++)
        {
            if (!occupied[at]) continue;
            if (known[at])
            {
                byte flags = paletteFlags[palette[at]];
                if ((flags & NoCarryFlags) == 0) carried = palette[at];
            }
            else if (carried >= 0) palette[at] = carried;
        }
        carried = -1;
        for (int at = height - 1; at >= 0; at--)
        {
            if (!occupied[at]) continue;
            if (known[at])
            {
                byte flags = paletteFlags[palette[at]];
                if ((flags & NoCarryFlags) == 0) carried = palette[at];
            }
            else if (carried >= 0) palette[at] = carried;
        }

        int runTop = -1;
        int runPid = -1;
        for (int y = columnTop - 1; y >= columnBottom; y--)
        {
            int at = y - columnBottom;
            if (occupied[at])
            {
                if (runTop < 0) { runTop = y + 1; runPid = palette[at]; }
                else if (palette[at] != runPid)
                {
                    runs.Add(LodSection.PackRun(runPid, runTop, y + 1));
                    runTop = y + 1;
                    runPid = palette[at];
                }
            }
            else if (runTop >= 0)
            {
                runs.Add(LodSection.PackRun(runPid, runTop, y + 1));
                runTop = -1;
            }
        }
        if (runTop >= 0) runs.Add(LodSection.PackRun(runPid, runTop, columnBottom));
    }

    /// <summary>
    /// Tally why every subterranean cell of the CENTRE section survived or did not.
    ///
    /// The classification has already happened; this reads it and adds nothing to the
    /// decision. It walks only the centre section because the 3x3 window recentres for
    /// every mesh job, so a margin column belongs to some other section's tally.
    ///
    /// "Subterranean" is the same range the rebuild can touch: from the bottom of a
    /// column's lowest stored run to the top of its highest. Above that is sky and below
    /// it is nothing at all, and neither is a cave the rule could ever have removed.
    /// </summary>
    static void Account(RetentionCounters counters, Workspace work, SectionSnapshot self,
        int span, int margin, int worldHeight, bool preserveSurfaceSight)
    {
        byte[] cells = work.Cells;
        byte[] marks = work.Marks;
        int grid = LodSection.GridSize;
        int targetMin = margin - 1;
        int targetSpan = grid + 2;
        const byte NotFill = LodPaletteEntry.FlagWater
            | LodPaletteEntry.FlagThin | LodPaletteEntry.FlagSkip
            | LodPaletteEntry.FlagSnowLayer;

        long lit = 0, litF = 0, sight = 0, sightF = 0;
        long route = 0, routeF = 0, unknown = 0, unknownF = 0;
        long noFill = 0, noFillF = 0, water = 0, waterF = 0, removed = 0, removedF = 0;
        long uncaptured = 0;

        for (int cz = 0; cz < grid; cz++)
        {
            for (int cx = 0; cx < grid; cx++)
            {
                int col = LodSection.ColumnIndex(cx, cz);
                if (!self.Captured[col]) { uncaptured++; continue; }

                Span<ulong> runs = self.ColumnRuns(col);
                if (runs.Length == 0) continue;

                int wx = cx + margin;
                int wz = cz + margin;

                bool hasOpaqueFill = false;
                foreach (ulong run in runs)
                {
                    if ((self.PaletteFlags[LodSection.RunPaletteId(run)] & NotFill) != 0) continue;
                    hasOpaqueFill = true;
                    break;
                }

                foreach (ulong run in runs)
                {
                    byte flags = self.PaletteFlags[LodSection.RunPaletteId(run)];
                    if ((flags & LodPaletteEntry.FlagWater) == 0) continue;
                    int top = Math.Min(worldHeight, LodSection.RunYTop(run));
                    int bottom = Math.Max(0, LodSection.RunYBottom(run));
                    for (int y = bottom; y < top; y++)
                    {
                        water++;
                        waterF += Faces(cells, wx, wz, y, span, worldHeight, wantSolid: false);
                    }
                }

                int columnTop = Math.Min(worldHeight, LodSection.RunYTop(runs[0]));
                int columnBottom = Math.Max(0, LodSection.RunYBottom(runs[^1]));

                for (int y = columnBottom; y < columnTop; y++)
                {
                    int i = Index(wx, wz, y, span, worldHeight);
                    byte value = cells[i];
                    if (value == Solid) continue;

                    long faces = Faces(cells, wx, wz, y, span, worldHeight, wantSolid: true);
                    if (value == Dark)
                    {
                        if (hasOpaqueFill) { removed++; removedF += faces; }
                        else { noFill++; noFillF += faces; }
                    }
                    else if (value == Kept)
                    {
                        if (preserveSurfaceSight
                            && (marks[TargetMarkIndex(wx, wz, y, targetMin, targetSpan, worldHeight)] & MarkSurfaceSight) != 0)
                        {
                            sight++; sightF += faces;
                        }
                        else { route++; routeF += faces; }
                    }
                    else { lit++; litF += faces; }
                }
            }
        }

        Interlocked.Increment(ref counters.SectionsAccounted);
        Interlocked.Add(ref counters.UncapturedColumns, uncaptured);
        Interlocked.Add(ref counters.LitCells, lit);
        Interlocked.Add(ref counters.LitFaces, litF);
        Interlocked.Add(ref counters.SightCells, sight);
        Interlocked.Add(ref counters.SightFaces, sightF);
        Interlocked.Add(ref counters.RouteCells, route);
        Interlocked.Add(ref counters.RouteFaces, routeF);
        Interlocked.Add(ref counters.UnknownCells, unknown);
        Interlocked.Add(ref counters.UnknownFaces, unknownF);
        Interlocked.Add(ref counters.NoFillCells, noFill);
        Interlocked.Add(ref counters.NoFillFaces, noFillF);
        Interlocked.Add(ref counters.WaterCells, water);
        Interlocked.Add(ref counters.WaterFaces, waterF);
        Interlocked.Add(ref counters.RemovedCells, removed);
        Interlocked.Add(ref counters.RemovedFaces, removedF);
    }

    /// <summary>
    /// How many of a cell's six faces meet solid (for air) or meet air (for water).
    /// Outside the window counts as air, matching every other unknown in this pass.
    /// </summary>
    static int Faces(byte[] cells, int x, int z, int y,
        int span, int worldHeight, bool wantSolid)
    {
        int count = 0;
        Look(x, z, y - 1);
        Look(x, z, y + 1);
        Look(x - 1, z, y);
        Look(x + 1, z, y);
        Look(x, z - 1, y);
        Look(x, z + 1, y);
        return count;

        void Look(int nx, int nz, int ny)
        {
            bool solid = nx >= 0 && nx < span && nz >= 0 && nz < span
                && ny >= 0 && ny < worldHeight
                && cells[Index(nx, nz, ny, span, worldHeight)] == Solid;
            if (solid == wantSolid) count++;
        }
    }
}
