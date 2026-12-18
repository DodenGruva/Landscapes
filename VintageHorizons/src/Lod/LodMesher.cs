using System.Runtime.CompilerServices;

namespace VintageHorizons;

/// <summary>
/// Turns a section snapshot into raw vertex data (worker thread). Every run is a box;
/// faces are collected first, then greedy-merged before emission:
///
/// - Horizontal faces (tops/bottoms) group into Y-planes per (y, palette, side) and
///   merge into maximal rectangles with a standard 2D greedy sweep - ocean surfaces
///   and plains collapse from thousands of quads to a handful.
/// - Vertical faces (walls) merge along their strip axis where adjacent columns
///   expose identical (span, palette) segments - cliffs and frontier walls collapse
///   into long ribbons.
///
/// Coverage rules (unchanged from the non-greedy mesher): solid faces are only
/// culled by solid neighbors so terrain shows through translucent water; water
/// faces are culled by any coverage. A missing neighbor section is the frontier
/// of explored space and renders as a wall - unless the job says that side only
/// LOOKS missing because the section has not been loaded yet, in which case water
/// leaves the edge open; see CollectSide.
///
/// HEIGHTS INSIDE THIS FILE ARE IN HALF BLOCKS. Stored runs are whole blocks, but a
/// block flagged <see cref="LodPaletteEntry.FlagHalf"/> - a terrain slab - fills only the
/// lower half of its cell, and the surface, the walls and every coverage test have to
/// agree about that or a slab opens a half-block hole into the solid ground beside it.
/// Doubling once, at the two accessors below, is what keeps the rest of the file integer
/// interval arithmetic; only the emission points divide by two. The packed quad format
/// stores Y in quarter blocks, so a half-block plane is exactly representable there.
/// </summary>
public static class LodMesher
{
    const int W = 0, E = 1, N = 2, S = 3;

    // The tint slot rides in the alpha byte, so the vertex format stays position+colour:
    //   0..63    opaque,       tint slot = alpha
    //   64..127  water,        tint slot = alpha - 64
    //   128..191 thin plant,   tint slot = alpha - 128
    //   192..255 observed snow tint slot = alpha - 192
    // Slot 0 is the identity tint. The band picks the blend factor in the shader, so
    // water and flowers can be see-through by different amounts.
    const byte WaterBase = LodTintRegistry.MaxSlots;
    const byte ThinBase = LodTintRegistry.MaxSlots * 2;
    // The packed renderer uses the fourth band for authoritative snow on an existing
    // surface. The retired expanded comparison stream historically used the same band
    // as a texture marker: RGB carries the 24-bit block texture slot and alpha - 192
    // recovers its opaque tint slot. Snow therefore takes a safe flat-colour fallback
    // only in that diagnostic stream; the packed renderer is the visible authority.
    public const byte LegacyTextureBase = LodTintRegistry.MaxSlots * 3;
    const byte SnowBase = LegacyTextureBase;
    const int SnowColor = 0x00F7F3ED;

    static byte AlphaFor(byte paletteFlags, byte tintSlot, bool snowCovered = false)
    {
        byte slot = tintSlot < LodTintRegistry.MaxSlots ? tintSlot : (byte)LodTintRegistry.SlotNone;
        if ((paletteFlags & LodPaletteEntry.FlagWater) != 0) return (byte)(WaterBase + slot);
        if ((paletteFlags & LodPaletteEntry.FlagThin) != 0) return (byte)(ThinBase + slot);
        if (snowCovered) return (byte)(SnowBase + slot);
        return slot;
    }

    /// <summary>
    /// How much darker a surface is for the water standing above it, in WHOLE blocks, capped
    /// where the light ramp has bottomed out and further depth cannot be told apart.
    ///
    /// Water carries <c>lightAbsorption: 1</c>, and the engine's illuminator settles a directly
    /// lit column at <c>defaultSunLight - (summed absorption above)</c> with no per-block travel
    /// penalty - so a bed under d blocks of water is exactly d light levels darker than the
    /// shore beside it. Cached terrain has no per-position light of any kind, so it draws a
    /// lakebed as brightly as an open field; owner screenshots measure vanilla water covering a
    /// 2.2x brightness range for this reason against one flat value for ours.
    ///
    /// Baking the ratio into the stored colour is exact rather than a shortcut. `SunBrightness`
    /// is the world's MAXIMUM sun level, not the time of day - the clock arrives separately as
    /// the ambient colour, which multiplies afterwards - and with no block light vanilla's own
    /// light maths collapses to `lightColor.a * ambientColor`, linear in the level. So a
    /// constant factor here is arithmetically identical to drawing the surface at a lower light
    /// level, at every hour, with nothing to recompute when the sun moves.
    /// </summary>
    public const int MaxSubmergedDepth = 24;

    static int SubmergedColor(int color, int depth, float[]? absorption)
    {
        if (depth <= 0 || absorption == null || absorption.Length == 0) return color;
        float factor = absorption[Math.Min(depth, absorption.Length - 1)];
        if (factor >= 0.999f) return color;
        int r = (int)((color & 0xFF) * factor + 0.5f);
        int g = (int)(((color >> 8) & 0xFF) * factor + 0.5f);
        int b = (int)(((color >> 16) & 0xFF) * factor + 0.5f);
        return Math.Clamp(r, 0, 255)
            | (Math.Clamp(g, 0, 255) << 8)
            | (Math.Clamp(b, 0, 255) << 16);
    }

    /// <summary>
    /// A key that keeps a water column from merging with its neighbours, or 0 to merge freely.
    ///
    /// Vanilla warps its water surface downward with noise - 0.10 blocks on an inland lake and
    /// up to 0.96 on open ocean in wind - while ours is flat, so where the two meet vanilla's
    /// surface dips below ours and nothing fills the wedge. Carrying the same wave needs
    /// vertices fine enough to hold it, and the wave's own wavelength is about three blocks.
    ///
    /// It does NOT need them everywhere. Ownership is decided per 32-BLOCK VANILLA CHUNK, so
    /// the seam can land nowhere except a 32-block plane - a static grid, section-local, known
    /// here rather than needing the view. Measured against a real cache: per-block water
    /// everywhere costs +16.32% of the whole mesh, and a one-block strip either side of that
    /// grid costs +1.02% for the same fidelity in the only place a seam can be.
    ///
    /// Sections are 64 blocks and 64-aligned, so the planes inside one land at local 0 and 32.
    /// </summary>
    static short SeamCellFor(int cx, int cz, int stripBlocks, int step, bool isTranslucent)
    {
        if (stripBlocks <= 0 || step != 1 || !isTranslucent) return 0;
        int dx = Math.Min(cx % 32, 32 - cx % 32);
        int dz = Math.Min(cz % 32, 32 - cz % 32);
        if (dx >= stripBlocks && dz >= stripBlocks) return 0;
        return (short)(cz * LodSection.GridSize + cx + 1);
    }

    /// <summary>
    /// Half-block extent to whole blocks of water, clamped to the useful range. Half a block of
    /// water - a slab at the waterline (LodWetSlab) - is still under water: the shallowest step.
    /// </summary>
    static short SubmergedBlocks(int halfBlocks) =>
        (short)Math.Clamp(halfBlocks == 1 ? 1 : halfBlocks / 2, 0, MaxSubmergedDepth);

    /// <summary>
    /// A wall's depth, taken at its TOP - the shallowest, brightest end of it. One value per
    /// merged segment is a simplification of a gradient, and erring toward the light end keeps
    /// a submerged cliff from reading as a black band against the bed beside it.
    ///
    /// Water's own walls take none. A lake's edge outlined in shadow is not something vanilla
    /// draws, and the surface above it already carries the depth.
    /// </summary>
    static short WallSubmerged(bool isTranslucent, int waterSurface, int wallTop) =>
        isTranslucent || waterSurface == short.MinValue
            ? (short)0
            : SubmergedBlocks(waterSurface - wallTop);

    class Buffers
    {
        public readonly List<float> Xyz;
        public readonly List<byte> Rgba;
        public readonly List<int> Indices;
        public readonly List<uint> Packed;
        public readonly LodPackedClusterBuilder? ClusteredPacked;
        public bool EmitExpanded;
        public bool EmitFlatPacked;
        public bool EmitClusteredPacked;
        public int QuadCount;
        public bool HasTextureSlots;

        public Buffers(bool pack)
        {
            if (pack)
            {
                // In default production only ClusteredPacked is emitted, so avoid
                // preallocating unused expanded/flat lists on every worker thread.
                Xyz = new List<float>();
                Rgba = new List<byte>();
                Indices = new List<int>();
                Packed = new List<uint>();
                ClusteredPacked = new LodPackedClusterBuilder();
            }
            else
            {
                Xyz = new List<float>(16384);
                Rgba = new List<byte>(8192);
                Indices = new List<int>(12288);
                Packed = new List<uint>();
            }
        }

        public void Configure(LodGpuGeometryRetention output)
        {
            EmitExpanded = output.HasFlag(LodGpuGeometryRetention.Expanded);
            EmitFlatPacked = output.HasFlag(LodGpuGeometryRetention.Packed);
            EmitClusteredPacked = ClusteredPacked != null
                && output.HasFlag(LodGpuGeometryRetention.ClusteredPacked);
        }

        // Running vertical extent of everything emitted into this pass. Free: every Y
        // here was computed anyway, and AddQuad is the single funnel every quad passes
        // through, so no emission path can forget to contribute.
        public float MinY = float.PositiveInfinity;
        public float MaxY = float.NegativeInfinity;

        public LodHeightSpan Span => LodHeightSpan.Of(MinY, MaxY);

        public void Clear()
        {
            Xyz.Clear();
            Rgba.Clear();
            Indices.Clear();
            Packed.Clear();
            ClusteredPacked?.Clear();
            QuadCount = 0;
            HasTextureSlots = false;
            MinY = float.PositiveInfinity;
            MaxY = float.NegativeInfinity;
        }
    }

    /// <summary>
    /// One exposed horizontal face: column cell + plane y + palette. Y and YBottom are in
    /// HALF blocks. A short holds every height a 14-bit run can carry for any world height
    /// up to 8,191 blocks, which is far past what the game builds.
    /// </summary>
    readonly record struct HFace(short Cx, short Cz, short Y, short Pid, bool Bottom,
        bool Water, bool Thin, bool SnowCovered, short YBottom, short Submerged, short SeamCell,
        bool LeafTop = false, byte Profile = 0, bool Snowable = false, bool SnowObserved = false,
        bool LowerWaterTop = false);

    /// <summary>One exposed wall segment on a column edge. YTop and YBottom are half blocks.</summary>
    readonly record struct VFace(byte Dir, short Fixed, short Along, short YTop, short YBottom, short Pid, bool Water,
        short Submerged, byte Profile = 0, bool LowerWaterTop = false, bool LowerWaterBottom = false);

    /// <summary>Vanilla level-7 exposed liquid top sits 1/8 block below the cell ceiling (7/8).</summary>
    const float LoweredWaterInsetBlocks = 0.125f;

    /// <summary>A pass's finished output: rented when the result is pooled, exact otherwise.</summary>
    static T[] Output<T>(List<T> list, bool pooled) =>
        pooled ? LodMeshArrays.Rent(list) : list.ToArray();

    [ThreadStatic] static List<HFace>? hFaces;
    [ThreadStatic] static List<VFace>? vFaces;
    [ThreadStatic] static List<LeafCell>? leafCells;

    // Pooled per thread for the same reason the face lists are, and missed when they were
    // done: a fresh pair cost 240 KB per mesh job even for a section that emits five
    // quads, and their lists grew past the 85 KB large-object threshold and back on every
    // job for a dense one. Reused, they grow once per thread and stay grown.
    [ThreadStatic] static Buffers? opaqueBuffers;
    [ThreadStatic] static Buffers? waterBuffers;

    /// <summary>
    /// Vertices this thread would have emitted with and without cave culling, when the audit
    /// is switched on. The offline harness says the rule removes a third of the geometry and
    /// the game says it ADDS a fiftieth, so one of them is not measuring the real thing -
    /// and the only way to settle that is to build both meshes from inside the game, on the
    /// real sections, with the real neighbours.
    /// </summary>
    public static long AuditVerticesWithCulling;
    public static long AuditVerticesWithout;
    public static long AuditSections;

    // Worker cost of the cave classification itself, separated from ordinary face
    // collection/merging. The refined passage graph does more reasoning to emit less
    // geometry; this makes that CPU side of the trade visible in the same command that
    // reports the geometry saving.
    static long caveCullCalls;
    static long caveCullElapsedTicks;
    static long caveCullMaxTicks;

    public static string DescribeCaveCullTiming()
    {
        long calls = Interlocked.Read(ref caveCullCalls);
        long total = Interlocked.Read(ref caveCullElapsedTicks);
        long maximum = Interlocked.Read(ref caveCullMaxTicks);
        double toMilliseconds = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        return calls == 0
            ? "cull worker timing: no completed sections"
            : $"cull worker timing: {calls:n0} sections, "
                + $"{total * toMilliseconds / calls:0.000} ms mean, "
                + $"{maximum * toMilliseconds:0.000} ms max";
    }

    public static void ResetCaveCullTiming()
    {
        Interlocked.Exchange(ref caveCullCalls, 0);
        Interlocked.Exchange(ref caveCullElapsedTicks, 0);
        Interlocked.Exchange(ref caveCullMaxTicks, 0);
    }

    static readonly bool AuditEnabled =
        Environment.GetEnvironmentVariable("VINTAGEHORIZONS_CAVE_AUDIT") == "1";

    /// <param name="pooledOutput">
    /// Rent the output arrays (<see cref="MeshResult.ArraysPooled"/>) instead of allocating
    /// exact ones. The game's mesh threads do; everything else keeps exact arrays it may hold.
    /// </param>
    public static MeshResult BuildMesh(MeshJob job, bool pooledOutput = false)
    {
        if (job.IsSuperseded) return LodWorker.SupersededMeshResult(job);
        // Every job works its sub-block columns out afresh (HoldsSubBlock).
        subBlockColumnsOf = null;
        // Where this level draws no half blocks, a slab at the waterline is its water, whole, as
        // the cache held it before 0.5.4-dev.26: drawn whole it would stand the shore ring as dry
        // ground at the water's height. Neighbours too, since they answer what covers what.
        if (LodWorld.KeyLevel(job.Key) >= job.HalfBlockLevels)
        {
            job.Self = WetAsWater(job.Self);
            SectionSnapshot?[]? neighbours = null;
            for (int d = 0; d < job.Neighbors.Length; d++)
            {
                if (job.Neighbors[d] is not { } nb || nb.PaletteWetWater.Length == 0) continue;
                neighbours ??= (SectionSnapshot?[])job.Neighbors.Clone();
                neighbours[d] = WetAsWater(nb);
            }
            if (neighbours != null) job.Neighbors = neighbours;
        }

        // Before any buffer is touched, so the probe can borrow the same pooled buffers and
        // be completely finished with them before the real build starts clearing them.
        if (AuditEnabled && job.CaveCullReach > 0)
        {
            MeshResult plain = BuildMesh(new MeshJob
            {
                WorldEpoch = job.WorldEpoch,
                Key = job.Key,
                JobId = job.JobId,
                ContentRevision = job.ContentRevision,
                RenderRevision = job.RenderRevision,
                Self = job.Self,
                Neighbors = job.Neighbors,
                AssumedCoveredSides = job.AssumedCoveredSides,
                CaveCullReach = 0,
                HalfBlockLevels = job.HalfBlockLevels,
                SurfaceHalfBlocksOnly = job.SurfaceHalfBlocksOnly,
                CutoutBlocksCover = job.CutoutBlocksCover,
                WaterAbsorption = job.WaterAbsorption,
                WaterSeamStripBlocks = job.WaterSeamStripBlocks,
                SuppressUnknownWaterWalls = job.SuppressUnknownWaterWalls,
                EmitTextureSlots = job.EmitTextureSlots,
                TextureModeRevision = job.TextureModeRevision,
                DemandGeneration = job.DemandGeneration,
                LeafShape = job.LeafShape,
                OpaqueOutput = job.OpaqueOutput,
            });
            Interlocked.Add(ref AuditVerticesWithout, plain.VertexCount);
            Interlocked.Increment(ref AuditSections);
        }

        if (job.IsSuperseded) return LodWorker.SupersededMeshResult(job);
        int level = LodWorld.KeyLevel(job.Key);
        int step = LodSection.ColumnStepBlocks << level;
        int gs = LodSection.GridSize;
        // Before anything is measured or emitted: cavities daylight cannot reach become
        // rock, so their floors, ceilings and walls are never built at all. Returns the same
        // instance when there is nothing to fill, which is the common case for a column of
        // open hillside.
        long caveStarted = job.CaveCullReach > 0
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0;
        // Join telemetry: the worker's busy span switches to a cave span for exactly this call,
        // and back to mesh even if it throws.
        if (caveStarted != 0) LodWorker.BeginCurrentJobCave(caveStarted);
        LodCaveCull.Prepared cave;
        long caveEnded = 0;
        try
        {
            cave = LodCaveCull.Prepare(job.Self, job.Neighbors, level, job.CaveCullReach);
        }
        finally
        {
            if (caveStarted != 0)
            {
                caveEnded = System.Diagnostics.Stopwatch.GetTimestamp();
                LodWorker.EndCurrentJobCave(caveEnded);
            }
        }
        if (caveStarted != 0)
        {
            long elapsed = caveEnded - caveStarted;
            Interlocked.Increment(ref caveCullCalls);
            Interlocked.Add(ref caveCullElapsedTicks, elapsed);
            long previous = Interlocked.Read(ref caveCullMaxTicks);
            while (elapsed > previous)
            {
                long observed = Interlocked.CompareExchange(
                    ref caveCullMaxTicks, elapsed, previous);
                if (observed == previous) break;
                previous = observed;
            }
        }
        SectionSnapshot self = cave.Self;
        if (job.IsSuperseded) return LodWorker.SupersededMeshResult(job);

        // Whether slabs are drawn at their real half height here. Off at coarse levels by
        // default: a column already merges a whole neighbourhood, so half a block of
        // vertical detail buys nothing and the extra walls it needs are not free.
        bool half = level < job.HalfBlockLevels;
        bool surfaceHalfOnly = job.SurfaceHalfBlocksOnly;
        // Whether a block the game draws see-through may still act as cover here. Off is the
        // fix; on is the established behaviour, kept switchable because the cost is geometry.
        bool cutoutsCover = job.CutoutBlocksCover;
        // Ownership is a level-0 matter, and so are the faces that close it (SeeThroughAtSeam).
        bool seamFaces = level == 0;

        var opaque = opaqueBuffers ??= new Buffers(pack: true);
        var water = waterBuffers ??= new Buffers(pack: false);
        var hf = hFaces ??= new List<HFace>(8192);
        var vf = vFaces ??= new List<VFace>(8192);
        var cells = leafCells ??= new List<LeafCell>(1024);
        Span<ulong> opaqueTopColumns = stackalloc ulong[
            LodSection.GridSize * LodSection.GridSize / 64];
        opaqueTopColumns.Clear();
        // Terrain shadows (LodShadowHeightField): bare-earth solid terrain tops for Coarse
        // (mountain/ridge peaks with trees, bushes and trunks excluded) and leaves-included tops
        // for Fine (level-0 fallback when the 3D shadow map is off).
        bool shadowTops = step <= LodShadowHeightField.Coarse.CellBlocks;
        bool fineShadowTops = shadowTops && level <= LodShadowHeightField.Fine.MaxLevel;
        Span<short> terrainTops = shadowTops ? stackalloc short[gs * gs] : Span<short>.Empty;
        Span<short> columnTops = fineShadowTops ? stackalloc short[gs * gs] : Span<short>.Empty;
        terrainTops.Fill(-1);
        columnTops.Fill(-1);
        opaque.Clear();
        opaque.Configure(job.OpaqueOutput);
        water.Clear();
        water.Configure(LodGpuGeometryRetention.Expanded);
        hf.Clear();
        vf.Clear();
        cells.Clear();

        // ---- Phase 1: collect exposed faces ----

        for (int cz = 0; cz < gs; cz++)
        {
            if (job.IsSuperseded) return LodWorker.SupersededMeshResult(job);
            for (int cx = 0; cx < gs; cx++)
            {
                int col = LodSection.ColumnIndex(cx, cz);
                if (!self.Captured[col]) continue;

                Span<ulong> runs = self.ColumnRuns(col);
                bool snowCovered = IsBitSet(self.SnowStateObservedBits, col)
                    && IsBitSet(self.SnowCoveredBits, col);
                int topSurfaceRun = -1;
                for (int r = 0; r < runs.Length; r++)
                {
                    if (IsSnowLayerRun(self, runs[r])) continue;
                    if (IsCrossedRun(self, runs[r]) && !IsLeafPlaneRun(self, runs[r])) continue;
                    topSurfaceRun = r;
                    break;
                }
                int snowSurfaceRun = snowCovered ? topSurfaceRun : -1;

                // The water surface standing over this column, in half blocks, or a sentinel
                // where there is none. Runs are stored top-down, so the first translucent one
                // is the surface and everything below it is under that much water.
                int waterSurface = short.MinValue;
                if (job.WaterAbsorption != null)
                {
                    for (int r = 0; r < runs.Length; r++)
                    {
                        // WATER, not merely translucent. Thin ground cover is translucent too,
                        // and taking a flower as the water surface would call the soil beneath
                        // it submerged - a whole meadow shaded for standing under a buttercup.
                        int rpid = LodSection.RunPaletteId(runs[r]);
                        if (WetTop(self, runs, r, half, surfaceHalfOnly, cave, cx, cz) is int wetTop and >= 0)
                        {
                            waterSurface = wetTop;
                            break;
                        }
                        if ((self.PaletteFlags[rpid] & LodPaletteEntry.FlagWater) == 0) continue;
                        waterSurface = TopHalf(self, runs, r, half, surfaceHalfOnly, cave, cx, cz);
                        break;
                    }
                }

                if (shadowTops)
                {
                    for (int r = 0; r < runs.Length; r++)
                    {
                        ulong run = runs[r];
                        if (IsSnowLayerRun(self, run)) continue;
                        if (IsThinRun(self, run) && !IsLeafPlaneRun(self, run)) continue;
                        // A trunk, a boulder or a row of stakes fills a sliver of its column; the
                        // ground under it is the top. A slab in the top half is a whole top.
                        if (IsSubBlockRun(self, run) && !SubBlockFullTop(self, run)) continue;
                        // A slab at the waterline stands as high as its water, as it did when the
                        // cache held it as water.
                        int wetTop = WetTop(self, runs, r, half, surfaceHalfOnly, cave, cx, cz);
                        short top = (short)(wetTop >= 0 ? wetTop
                            : TopHalf(self, runs, r, half, surfaceHalfOnly, cave, cx, cz));
                        if (fineShadowTops && columnTops[col] < 0)
                            columnTops[col] = top;
                        int rpid = LodSection.RunPaletteId(run);
                        if (self.IsNonTerrainShadow(rpid) || IsLeafPlaneRun(self, run)
                            || self.IsBushSheet(rpid) || self.IsCanopyWood(rpid)
                            || (self.PaletteFlags[rpid] & LodPaletteEntry.FlagCutout) != 0)
                            continue;
                        terrainTops[col] = top;
                        break;
                    }
                }

                for (int r = 0; r < runs.Length; r++)
                {
                    ulong run = runs[r];
                    // Snow is retained in durable runs for older readers, but the current
                    // LOD represents it by marking the real surface below. No extra slab,
                    // cube, wall or coverage geometry is emitted for the snow itself.
                    if (IsSnowLayerRun(self, run)) continue;
                    // Half blocks from here down. A slab's run still ends on a whole-block
                    // boundary in storage; its SURFACE is half a block lower.
                    int yTop = TopHalf(self, runs, r, half, surfaceHalfOnly, cave, cx, cz);
                    int yBottom = BottomHalf(run);
                    int pid = LodSection.RunPaletteId(run);
                    bool isTranslucent = IsTranslucent(self.PaletteFlags[pid]);

                    // A bare fruit tree crown's twigs: the game's own cards at level 0, and past it
                    // nothing, as a vine is (LodFruitTwigs).
                    if (LodBlockPolicy.IsTwigShape(self.CrossedShape(pid)))
                    {
                        if (step == 1) AddTwigCards(job, opaque, self, pid, cx, cz, run);
                        continue;
                    }

                    bool isThin = (self.PaletteFlags[pid] & LodPaletteEntry.FlagThin) != 0;

                    // Smaller than its cell in the game: drawn as its own box, covering only what
                    // that box touches (LodSubBlockProfiles). A fruit tree's wood is its slim trunk
                    // only from the ground up; the rest of it draws as before (Sol: the same block
                    // is also a sideways branch).
                    if (step == 1 && self.SubBlock(pid) != 0
                        && (LodSubBlockProfiles.First(self.SubBlock(pid)) != LodSubBlockProfiles.FruitPole
                            || StandsOnGround(self, runs, r, half, surfaceHalfOnly, cave, cx, cz)))
                    {
                        CollectSubBlock(job, self, cave, hf, vf, opaqueTopColumns, runs, r, cx, cz, half,
                            surfaceHalfOnly, cutoutsCover, waterSurface, seamFaces, r == snowSurfaceRun,
                            r == topSurfaceRun);
                        if (LodSubBlockProfiles.First(self.SubBlock(pid)) == LodSubBlockProfiles.FruitStem)
                        {
                            CollectFruitJoins(job, self, cave, hf, vf, opaqueTopColumns, runs, r, cx, cz, half,
                                surfaceHalfOnly, cutoutsCover, waterSurface, seamFaces);
                        }
                        continue;
                    }

                    if (self.IsBushSheet(pid))
                    {
                        AddBushSheets(job, opaque, self, pid, cx, cz, run);
                        continue;
                    }

                    if (self.IsCanopyWood(pid))
                    {
                        int canopy = CanopyStart(job, self, cx, cz, runs, r);
                        if (canopy * 2 <= yBottom) continue;
                        yTop = Math.Min(yTop, canopy * 2);
                    }

                    if (IsLeafPlaneRun(self, run))
                    {
                        CollectLeafPlanes(job, self, opaque, hf, cells, cx, cz, runs, r,
                            r == snowSurfaceRun);
                        continue;
                    }

                    // Past level 0 a reed is under two pixels wide, so its colour on the ground
                    // says everything the planes would. It takes the mat's height, opaque. A
                    // fern is thin cover out there, and takes the path below. Switched off, a
                    // crossed plant draws that way at level 0 too.
                    // A flower with no sheet to wear stays the patch it has always been.
                    bool planes = step == 1 && IsCrossedRun(self, run)
                        && self.CrossedShape(pid) != LodBlockPolicy.CrossedShapeAsMat
                        && (!LodBlockPolicy.IsFlowerShape(self.CrossedShape(pid))
                            || FlowerSheet(job, self, pid) != 0);
                    // A vine is a sheet on what holds it, which past level 0 is under a voxel of
                    // nothing, so there it draws nothing at all.
                    if (IsCrossedRun(self, run) && LodBlockPolicy.IsVineShape(self.CrossedShape(pid)))
                    {
                        if (planes) AddVinePlane(job, opaque, self, pid, cx, cz, run);
                        continue;
                    }
                    if (IsCrossedRun(self, run) && (planes || !isThin))
                    {
                        if (planes && LodBlockPolicy.IsMarkerShape(self.CrossedShape(pid)))
                        {
                            AddMarker(opaque, self, pid, cx, cz, yBottom);
                        }
                        else if (planes)
                        {
                            bool onWater = r + 1 < runs.Length && IsWaterRun(self, runs[r + 1]);
                            AddCrossedPlanes(opaque, self, pid, cx, cz, yBottom, onWater,
                                job.EmitTextureSlots);
                        }
                        else
                        {
                            hf.Add(new HFace((short)cx, (short)cz, (short)yTop, (short)pid,
                                false, false, true, false, (short)yBottom, 0, 0));
                        }
                        continue;
                    }

                    // Ground cover is a few centimetres of plant in a one-block cell, so
                    // it is drawn as a low mat: top face only, dropped to just above the
                    // soil. Rendering it as a full cube turned meadows into fields of
                    // solid blocks, which was the real problem -- most flowers store
                    // perfectly good colour.
                    if (isThin)
                    {
                        hf.Add(new HFace((short)cx, (short)cz, (short)yTop, (short)pid,
                            false, true, true, r == snowSurfaceRun, (short)yBottom, 0, 0));
                        continue;
                    }

                    // A slab's own top is half a block below the run above it, so this
                    // comparison also answers "is there a half-block gap here" without a
                    // second test: 2y-1 never equals 2y.
                    bool topCovered = r > 0
                        && BottomHalf(runs[r - 1]) == yTop
                        && !IsThinRun(self, runs[r - 1])
                        && !IsSnowLayerRun(self, runs[r - 1])
                        && !IsCutoutRun(self, runs[r - 1], cutoutsCover)
                        && (!IsSubBlockRun(self, runs[r - 1])
                            || SubBlockCapCovers(self, cave, runs[r - 1], cx, cz, yTop / 2, fromAbove: true,
                                seamFaces, 0, 16, 0, 16))
                        && IsTranslucentRun(self, runs[r - 1]) == isTranslucent;
                    // Water under a slab at the waterline meets that slab's own water: no surface
                    // between them (LodWetSlab).
                    if (!topCovered && isTranslucent && r > 0 && BottomHalf(runs[r - 1]) == yTop
                        && self.WetWater(LodSection.RunPaletteId(runs[r - 1])) >= 0)
                    {
                        topCovered = true;
                    }
                    // Ice above, on a chunk plane. Ground coverage is per column, and the ice's
                    // own top (or whatever lies on it) already marks this one.
                    if (topCovered && seamFaces && !isTranslucent && OnSeamPlaneHalf(yTop)
                        && SeeThroughCell(cave, self, runs[r - 1], cx, cz, yTop / 2))
                    {
                        topCovered = false;
                    }
                    // YBottom is carried for thin cover only, which is the one face that
                    // reads it (it sits a quarter block above its own base). A surface
                    // face is drawn at its own y whatever depth the run beneath it
                    // reaches, so recording that depth here only splits the plane: a flat
                    // sea would break up along the contour of the seabed under it.
                    //
                    // Submerged depth is the exception to that, and it is deliberate. A flat
                    // sea DOES break up along the contour of the seabed under it now, because
                    // that contour is what the eye reads as depth - and it was measured before
                    // it was written: over 481,287 columns of the owner's cache the exact
                    // per-block gradient costs +0.24% vertices, because a bed that changes
                    // depth is a bed that changes height and those quads were not merging
                    // anyway. A water SURFACE takes its own thickness instead, standing in for
                    // the darkened bed it is too opaque at this range to show.
                    //
                    // The WATER SURFACE is deliberately not one of them, and it was measured
                    // before that was decided: shading the surface by its own thickness costs
                    // +75% of the water buffer, because it breaks a lake into one quad per
                    // depth step exactly as the paragraph above warns. The bed underneath now
                    // carries the depth for free, so the cheaper and truer way to show it is to
                    // let the water be seen through rather than to paint the gradient twice.
                    short submerged =
                        job.WaterAbsorption == null || isTranslucent || waterSurface == short.MinValue
                            ? (short)0
                            : SubmergedBlocks(waterSurface - yTop);
                    bool lowerWaterTop = isTranslucent && !topCovered && IsWaterRun(self, run)
                        && self.IsLoweredWater(pid);
                    if (!topCovered)
                    {
                        bool snowable = !isTranslucent && r == topSurfaceRun && self.AllowsSnow(pid);
                        bool snowObserved = !isTranslucent && IsBitSet(self.SnowStateObservedBits, col);
                        hf.Add(new HFace((short)cx, (short)cz, (short)yTop, (short)pid, false,
                            isTranslucent, false, r == snowSurfaceRun, 0, submerged,
                            SeamCellFor(cx, cz, job.WaterSeamStripBlocks, step, isTranslucent),
                            Snowable: snowable, SnowObserved: snowObserved,
                            LowerWaterTop: lowerWaterTop));
                        if (!isTranslucent)
                        {
                            int coverageBit = col;
                            opaqueTopColumns[coverageBit >> 6] |= 1UL << (coverageBit & 63);
                        }
                    }

                    bool bottomCovered = r < runs.Length - 1
                        && TopHalf(self, runs, r + 1, half, surfaceHalfOnly, cave, cx, cz) == yBottom
                        && !IsThinRun(self, runs[r + 1])
                        && !IsSnowLayerRun(self, runs[r + 1])
                        && !IsCutoutRun(self, runs[r + 1], cutoutsCover)
                        && (!IsSubBlockRun(self, runs[r + 1])
                            || SubBlockCapCovers(self, cave, runs[r + 1], cx, cz, yBottom / 2 - 1, fromAbove: false,
                                seamFaces, 0, 16, 0, 16))
                        && IsTranslucentRun(self, runs[r + 1]) == isTranslucent
                        && !(seamFaces && !isTranslucent && OnSeamPlaneHalf(yBottom)
                            && (SeeThroughCell(cave, self, runs[r + 1], cx, cz, yBottom / 2 - 1)
                                || ShortInVanilla(cave, self, runs[r + 1], cx, cz, yBottom / 2 - 1)));
                    if (!bottomCovered && yBottom > 2 && !isTranslucent)
                    {
                        // A floor's own plane IS the run's bottom, so Y already carries it.
                        hf.Add(new HFace((short)cx, (short)cz, (short)yBottom, (short)pid,
                            true, false, false, false, 0, 0, 0));
                    }

                    // One run of ice crossing a chunk plane: capture merges identical blocks
                    // across it, so there is no run edge there, yet vanilla may own one side and
                    // be seen through into the other. A lid at the plane facing each side whose
                    // cell is real ice, sealed inside the ice while both sides are cached. Cave
                    // culling can merge filled air into the run, so each side is asked by cell.
                    if (seamFaces && !isTranslucent && SeeThroughAtSeam(self, run))
                    {
                        int plane = (yBottom / SeamPlaneHalfBlocks + 1) * SeamPlaneHalfBlocks;
                        for (; plane < yTop; plane += SeamPlaneHalfBlocks)
                        {
                            int block = plane / 2;
                            if (!cave.Fills(cx, cz, block))
                            {
                                hf.Add(new HFace((short)cx, (short)cz, (short)plane, (short)pid,
                                    false, false, false, false, 0, 0, 0));
                            }
                            if (!cave.Fills(cx, cz, block - 1))
                            {
                                hf.Add(new HFace((short)cx, (short)cz, (short)plane, (short)pid,
                                    true, false, false, false, 0, 0, 0));
                            }
                        }
                    }

                    // A real slab under cave fill in one run crossing a chunk plane: cave culling
                    // carried the slab's palette id up a sealed pocket, so there is no run edge
                    // at the plane, yet vanilla may own the slab, drawn half a block tall, and see
                    // into the cache above. A floor at the plane over the slab's empty half.
                    if (seamFaces && !isTranslucent && IsHalfRun(self, run) && !SeeThroughAtSeam(self, run))
                    {
                        int plane = (yBottom / SeamPlaneHalfBlocks + 1) * SeamPlaneHalfBlocks;
                        for (; plane < yTop; plane += SeamPlaneHalfBlocks)
                        {
                            int block = plane / 2;
                            if (cave.Fills(cx, cz, block) && !cave.Fills(cx, cz, block - 1))
                            {
                                hf.Add(new HFace((short)cx, (short)cz, (short)plane, (short)pid,
                                    true, false, false, false, 0, 0, 0));
                            }
                        }
                    }

                    bool solidCoverOnly = !isTranslucent;
                    // Water resting on a slab drawn half a block tall fills the slab's empty top
                    // half, as vanilla's does, so its side walls reach down to the slab's top;
                    // neighbours decide as ever which parts of that show (UnderWater).
                    int sideBottom = yBottom;
                    if (r + 1 < runs.Length && IsWaterRun(self, run) && UnderWater(self, runs, r + 1)
                        && TopHalf(self, runs, r + 1, half, surfaceHalfOnly, cave, cx, cz) == yBottom - 1)
                    {
                        sideBottom = yBottom - 1;
                    }
                    bool hasLiquidBelow = isTranslucent && r + 1 < runs.Length
                        && LodSection.RunYTop(runs[r + 1]) * 2 == sideBottom
                        && (IsTranslucentRun(self, runs[r + 1])
                            || self.WetWater(LodSection.RunPaletteId(runs[r + 1])) >= 0);
                    CollectSide(vf, job, self, cave, W, cx, cz, cx - 1, cz,
                        yTop, sideBottom, pid, isTranslucent, solidCoverOnly, half, surfaceHalfOnly,
                        cutoutsCover, waterSurface, seamFaces, lowerWaterTop: lowerWaterTop,
                        hasLiquidBelow: hasLiquidBelow);
                    CollectSide(vf, job, self, cave, E, cx, cz, cx + 1, cz,
                        yTop, sideBottom, pid, isTranslucent, solidCoverOnly, half, surfaceHalfOnly,
                        cutoutsCover, waterSurface, seamFaces, lowerWaterTop: lowerWaterTop,
                        hasLiquidBelow: hasLiquidBelow);
                    CollectSide(vf, job, self, cave, N, cx, cz, cx, cz - 1,
                        yTop, sideBottom, pid, isTranslucent, solidCoverOnly, half, surfaceHalfOnly,
                        cutoutsCover, waterSurface, seamFaces, lowerWaterTop: lowerWaterTop,
                        hasLiquidBelow: hasLiquidBelow);
                    CollectSide(vf, job, self, cave, S, cx, cz, cx, cz + 1,
                        yTop, sideBottom, pid, isTranslucent, solidCoverOnly, half, surfaceHalfOnly,
                        cutoutsCover, waterSurface, seamFaces, lowerWaterTop: lowerWaterTop,
                        hasLiquidBelow: hasLiquidBelow);
                    if (step == 1 && self.IsResinLog(pid)) AddResinMarkers(opaque, cx, cz, run);

                    // A slab at the waterline: its liquid fills the top half, as vanilla's does.
                    // A surface at the cell's top, and walls over the top half that neighbours
                    // cull as ever: water, a wet slab or ground beside it hides them.
                    if (WetTop(self, runs, r, half, surfaceHalfOnly, cave, cx, cz) is int wetSurface and >= 0)
                    {
                        int wetPid = self.WetWater(pid);
                        bool wetTopCovered = r > 0
                            && BottomHalf(runs[r - 1]) == wetSurface
                            && !IsThinRun(self, runs[r - 1])
                            && !IsSnowLayerRun(self, runs[r - 1])
                            && !IsCutoutRun(self, runs[r - 1], cutoutsCover)
                            && !IsSubBlockRun(self, runs[r - 1])
                            && IsTranslucentRun(self, runs[r - 1]);
                        bool lowerWetTop = !wetTopCovered && self.IsLoweredWater(wetPid);
                        if (!wetTopCovered)
                        {
                            hf.Add(new HFace((short)cx, (short)cz, (short)wetSurface, (short)wetPid, false,
                                true, false, false, 0, 0,
                                SeamCellFor(cx, cz, job.WaterSeamStripBlocks, step, true),
                                LowerWaterTop: lowerWetTop));
                        }
                        CollectSide(vf, job, self, cave, W, cx, cz, cx - 1, cz,
                            wetSurface, yTop, wetPid, true, false, half, surfaceHalfOnly,
                            cutoutsCover, waterSurface, seamFaces, lowerWaterTop: lowerWetTop);
                        CollectSide(vf, job, self, cave, E, cx, cz, cx + 1, cz,
                            wetSurface, yTop, wetPid, true, false, half, surfaceHalfOnly,
                            cutoutsCover, waterSurface, seamFaces, lowerWaterTop: lowerWetTop);
                        CollectSide(vf, job, self, cave, N, cx, cz, cx, cz - 1,
                            wetSurface, yTop, wetPid, true, false, half, surfaceHalfOnly,
                            cutoutsCover, waterSurface, seamFaces, lowerWaterTop: lowerWetTop);
                        CollectSide(vf, job, self, cave, S, cx, cz, cx, cz + 1,
                            wetSurface, yTop, wetPid, true, false, half, surfaceHalfOnly,
                            cutoutsCover, waterSurface, seamFaces, lowerWaterTop: lowerWetTop);

                        // A slab in the water beneath it, drawn half a block tall: the water fills
                        // the half-block gap between the two, walled like any water.
                        int floorTop = BottomHalf(run);
                        if (r + 1 < runs.Length && UnderWater(self, runs, r + 1)
                            && TopHalf(self, runs, r + 1, half, surfaceHalfOnly, cave, cx, cz) == floorTop - 1)
                        {
                            CollectSide(vf, job, self, cave, W, cx, cz, cx - 1, cz,
                                floorTop, floorTop - 1, wetPid, true, false, half, surfaceHalfOnly,
                                cutoutsCover, waterSurface, seamFaces);
                            CollectSide(vf, job, self, cave, E, cx, cz, cx + 1, cz,
                                floorTop, floorTop - 1, wetPid, true, false, half, surfaceHalfOnly,
                                cutoutsCover, waterSurface, seamFaces);
                            CollectSide(vf, job, self, cave, N, cx, cz, cx, cz - 1,
                                floorTop, floorTop - 1, wetPid, true, false, half, surfaceHalfOnly,
                                cutoutsCover, waterSurface, seamFaces);
                            CollectSide(vf, job, self, cave, S, cx, cz, cx, cz + 1,
                                floorTop, floorTop - 1, wetPid, true, false, half, surfaceHalfOnly,
                                cutoutsCover, waterSurface, seamFaces);
                        }
                    }
                }
            }
        }

        if (job.IsSuperseded) return LodWorker.SupersededMeshResult(job);

        // ---- Phase 2: greedy-merge and emit ----

        EmitLeafCells(job, cells, self, opaque, job.LeafShape == LodLeafShape.ClustersWithTops);
        EmitHorizontalGreedy(hf, self, opaque, water, step, job.EmitTextureSlots,
            job.WaterAbsorption);
        EmitVerticalMerged(vf, self, opaque, water, step, job.EmitTextureSlots,
            job.WaterAbsorption);
        uint[] clusteredPackedQuads = Array.Empty<uint>();
        int clusteredPackedQuadCount = 0;
        LodPackedCluster[] packedClusters = Array.Empty<LodPackedCluster>();
        if (opaque.EmitClusteredPacked)
        {
            opaque.ClusteredPacked!.Finish(
                out clusteredPackedQuads,
                out clusteredPackedQuadCount,
                out packedClusters,
                pooledOutput);
        }

        if (AuditEnabled && job.CaveCullReach > 0)
        {
            Interlocked.Add(ref AuditVerticesWithCulling, opaque.QuadCount * 4L);
        }

        int sectionTopsSide = 0;
        ushort[]? sectionTops = shadowTops
            ? LodShadowHeightField.FromColumnTops(terrainTops, gs, step, LodShadowHeightField.Coarse, out sectionTopsSide)
            : null;
        // The fine map: the highest top per 2-block cell, level 0 only (dev.18).
        int fineTopsSide = 0;
        ushort[]? fineTops = fineShadowTops
            ? LodShadowHeightField.FromColumnTops(columnTops, gs, step, LodShadowHeightField.Fine, out fineTopsSide)
            : null;

        return new MeshResult
        {
            WorldEpoch = job.WorldEpoch,
            Key = job.Key,
            JobId = job.JobId,
            ContentRevision = job.ContentRevision,
            RenderRevision = job.RenderRevision,
            Xyz = opaque.EmitExpanded ? Output(opaque.Xyz, pooledOutput) : Array.Empty<float>(),
            Rgba = opaque.EmitExpanded ? Output(opaque.Rgba, pooledOutput) : Array.Empty<byte>(),
            Indices = opaque.EmitExpanded ? Output(opaque.Indices, pooledOutput) : Array.Empty<int>(),
            ArraysPooled = pooledOutput,
            OpaqueOutput = job.OpaqueOutput,
            VertexCount = opaque.QuadCount * 4,
            IndexCount = opaque.QuadCount * 6,
            OpaqueGroundCoverage = LodMeshGroundCoverage.Build(level, opaqueTopColumns),
            ShadowTops = sectionTops,
            ShadowTopsSide = sectionTopsSide,
            FineShadowTops = fineTops,
            FineShadowTopsSide = fineTopsSide,
            PackedOpaqueQuads = opaque.EmitFlatPacked ? Output(opaque.Packed, pooledOutput) : Array.Empty<uint>(),
            PackedOpaqueQuadCount = opaque.EmitFlatPacked ? opaque.Packed.Count / LodPackedQuadFormat.WordsPerQuad : 0,
            HasTextureSlots = opaque.HasTextureSlots,
            TextureModeRevision = job.TextureModeRevision,
            DemandGeneration = job.DemandGeneration,
            ClusteredPackedOpaqueQuads = clusteredPackedQuads,
            ClusteredPackedOpaqueQuadCount = clusteredPackedQuadCount,
            PackedOpaqueClusters = packedClusters,
            WaterXyz = water.Xyz.Count > 0 ? Output(water.Xyz, pooledOutput) : null,
            WaterRgba = water.Xyz.Count > 0 ? Output(water.Rgba, pooledOutput) : null,
            WaterIndices = water.Xyz.Count > 0 ? Output(water.Indices, pooledOutput) : null,
            WaterVertexCount = water.Xyz.Count / 3,
            WaterIndexCount = water.Indices.Count,
            Heights = new LodSectionHeights(opaque.Span, water.Span),
            ReadyAtMilliseconds = Environment.TickCount64,
            AssumedCoveredSides = job.AssumedCoveredSides,
        };
    }

    // ---- Horizontal faces: per-plane 2D greedy rectangles ----

    [ThreadStatic] static int[]? planeGrid;
    [ThreadStatic] static int planeGridStamp;

    // The sort order EmitHorizontalGreedy's plane scan depends on; see the comment there.
    // A named static method (not a lambda) so it carries AggressiveOptimization.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static int CompareHorizontalFaces(HFace a, HFace b)
    {
        int c = a.Y.CompareTo(b.Y);
        if (c != 0) return c;
        c = a.Pid.CompareTo(b.Pid);
        if (c != 0) return c;
        c = a.Bottom.CompareTo(b.Bottom);
        if (c != 0) return c;
        c = a.Thin.CompareTo(b.Thin);
        if (c != 0) return c;
        c = a.SnowCovered.CompareTo(b.SnowCovered);
        if (c != 0) return c;
        c = a.YBottom.CompareTo(b.YBottom);
        if (c != 0) return c;
        c = a.Submerged.CompareTo(b.Submerged);
        if (c != 0) return c;
        c = a.SeamCell.CompareTo(b.SeamCell);
        if (c != 0) return c;
        c = a.LeafTop.CompareTo(b.LeafTop);
        if (c != 0) return c;
        c = a.Profile.CompareTo(b.Profile);
        if (c != 0) return c;
        c = a.Snowable.CompareTo(b.Snowable);
        if (c != 0) return c;
        c = a.SnowObserved.CompareTo(b.SnowObserved);
        if (c != 0) return c;
        c = a.LowerWaterTop.CompareTo(b.LowerWaterTop);
        if (c != 0) return c;
        c = a.Cz.CompareTo(b.Cz);
        return c != 0 ? c : a.Cx.CompareTo(b.Cx);
    }

    // The sort order EmitVerticalMerged's strip scan depends on.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static int CompareVerticalFaces(VFace a, VFace b)
    {
        int c = a.Dir.CompareTo(b.Dir);
        if (c != 0) return c;
        c = a.Fixed.CompareTo(b.Fixed);
        if (c != 0) return c;
        c = a.YTop.CompareTo(b.YTop);
        if (c != 0) return c;
        c = a.YBottom.CompareTo(b.YBottom);
        if (c != 0) return c;
        c = a.Pid.CompareTo(b.Pid);
        if (c != 0) return c;
        c = a.Submerged.CompareTo(b.Submerged);
        if (c != 0) return c;
        c = a.Profile.CompareTo(b.Profile);
        if (c != 0) return c;
        c = a.LowerWaterTop.CompareTo(b.LowerWaterTop);
        if (c != 0) return c;
        c = a.LowerWaterBottom.CompareTo(b.LowerWaterBottom);
        return c != 0 ? c : a.Along.CompareTo(b.Along);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static void EmitHorizontalGreedy(List<HFace> faces, SectionSnapshot self, Buffers opaque,
        Buffers water, int step, bool emitTextureSlots, float[]? absorption)
    {
        if (faces.Count == 0) return;
        int gs = LodSection.GridSize;

        // Group faces into planes by (y, pid, side, thin, run bottom); grid cells hold a
        // stamp so we never clear the array between planes.
        //
        // Every field the group scan below tests must appear here, ahead of Cz/Cx. The
        // scan walks a contiguous span of this order, so a field it tests but the sort
        // ignores ends the plane at the first cell that differs, wherever that lands.
        // Thin and YBottom were both missing, and a flat surface over an uneven base
        // split into one strip per row as a result.
        //
        // Sorting on them is only half of it. The other half is not recording a value a
        // face never reads: see the top and floor faces above, which now carry YBottom 0.
        // Otherwise the plane still breaks once per distinct depth underneath it.
        faces.Sort(CompareHorizontalFaces);

        var grid = planeGrid ??= new int[gs * gs];

        int start = 0;
        while (start < faces.Count)
        {
            HFace first = faces[start];
            int end = start;
            while (end < faces.Count
                && faces[end].Y == first.Y
                && faces[end].Pid == first.Pid
                && faces[end].Bottom == first.Bottom
                && faces[end].Thin == first.Thin
                && faces[end].SnowCovered == first.SnowCovered
                && faces[end].YBottom == first.YBottom
                && faces[end].Submerged == first.Submerged
                && faces[end].SeamCell == first.SeamCell
                && faces[end].LeafTop == first.LeafTop
                && faces[end].Profile == first.Profile
                && faces[end].Snowable == first.Snowable
                && faces[end].SnowObserved == first.SnowObserved
                && faces[end].LowerWaterTop == first.LowerWaterTop)
            {
                end++;
            }

            int stamp = ++planeGridStamp;
            for (int i = start; i < end; i++)
            {
                grid[faces[i].Cz * gs + faces[i].Cx] = stamp;
            }

            Buffers buf = first.Water ? water : opaque;
            int color = SubmergedColor(
                self.PaletteColors[first.Pid], first.Submerged, absorption);
            byte alpha = AlphaFor(self.PaletteFlags[first.Pid],
                self.PaletteTintSlots[first.Pid], first.SnowCovered);
            int textureSlot = TextureSlotFor(self, first.Pid, step, emitTextureSlots,
                first.Submerged, absorption);
            // A sub-block's top or floor joins its neighbour's only along an axis its box fills:
            // a palisade's along its length, two trunks never.
            LodSubBlockProfiles.Box box = LodSubBlockProfiles.Get(first.Profile);
            bool mergeX = first.Profile == 0 || box.FullX;
            bool mergeZ = first.Profile == 0 || box.FullZ;

            for (int i = start; i < end; i++)
            {
                int cx = faces[i].Cx;
                int cz = faces[i].Cz;
                if (grid[cz * gs + cx] != stamp) continue; // already consumed

                // Extend width along +X, then height along +Z while the full row matches.
                int wRect = 1;
                while (mergeX && cx + wRect < gs && grid[cz * gs + cx + wRect] == stamp) wRect++;

                int hRect = 1;
                while (mergeZ && cz + hRect < gs)
                {
                    bool rowOk = true;
                    for (int dx = 0; dx < wRect; dx++)
                    {
                        if (grid[(cz + hRect) * gs + cx + dx] != stamp) { rowOk = false; break; }
                    }
                    if (!rowOk) break;
                    hRect++;
                }

                for (int dz = 0; dz < hRect; dz++)
                {
                    for (int dx = 0; dx < wRect; dx++)
                    {
                        grid[(cz + dz) * gs + cx + dx] = 0;
                    }
                }

                float x0 = cx * step;
                float x1 = (cx + wRect) * step;
                float z0 = cz * step;
                float z1 = (cz + hRect) * step;
                // Ground cover sits a quarter block above the soil it stands on: clear
                // of z-fighting, invisible as a step. Measured UP from the run's bottom,
                // never down from its top -- mip merging fuses adjacent thin runs, so at
                // coarse levels one run spans several blocks and a fixed drop from the
                // top left the mat floating in mid-air. Clamped so it can never rise
                // above the run it represents.
                // Y is absolute (half blocks) and is NOT scaled by step, so neither is
                // the offset; the halving back to world blocks happens here.
                float top = first.Y * 0.5f;
                float y = first.Thin ? Math.Min(first.YBottom * 0.5f + 0.25f, top)
                    : (first.LowerWaterTop ? top - LoweredWaterInsetBlocks : top);

                // Counter-clockwise from outside the run, matching OpenGL's front-face
                // default. The renderer may then reject opaque back faces without losing
                // a surface. This was not true for the old two-sided meshes: top/bottom
                // happened to oppose one another, but both X walls and both Z walls used
                // the same winding.
                if (first.LeafTop)
                {
                    AddFlatPlane(buf, color, alpha, x0, y, z0, x1, z1, textureSlot);
                }
                else if (first.Bottom)
                {
                    AddQuad(buf, LodPackedFace.Bottom, step, color, alpha,
                        x0, y, z0, x1, y, z0, x1, y, z1, x0, y, z1, textureSlot, profile: first.Profile);
                }
                else
                {
                    AddQuad(buf, LodPackedFace.Top, step, color, alpha,
                        x0, y, z0, x0, y, z1, x1, y, z1, x1, y, z0, textureSlot, profile: first.Profile,
                        snowable: first.Snowable, snowObserved: first.SnowObserved);
                }
            }

            start = end;
        }
    }

    // ---- Vertical faces: merge along the strip axis ----

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static void EmitVerticalMerged(List<VFace> faces, SectionSnapshot self, Buffers opaque,
        Buffers water, int step, bool emitTextureSlots, float[]? absorption)
    {
        if (faces.Count == 0) return;

        faces.Sort(CompareVerticalFaces);

        int i = 0;
        while (i < faces.Count)
        {
            VFace seg = faces[i];
            int alongEnd = seg.Along + 1;
            int j = i + 1;
            // A sub-block's wall joins the next cell's only where its box runs the full length.
            LodSubBlockProfiles.Box box = LodSubBlockProfiles.Get(seg.Profile);
            bool merges = seg.Profile == 0 || (seg.Dir is W or E ? box.FullZ : box.FullX);
            while (merges && j < faces.Count)
            {
                VFace next = faces[j];
                if (next.Dir != seg.Dir || next.Fixed != seg.Fixed || next.YTop != seg.YTop
                    || next.YBottom != seg.YBottom || next.Pid != seg.Pid
                    || next.Submerged != seg.Submerged || next.Profile != seg.Profile
                    || next.LowerWaterTop != seg.LowerWaterTop
                    || next.LowerWaterBottom != seg.LowerWaterBottom
                    || next.Along != alongEnd)
                {
                    break;
                }
                alongEnd++;
                j++;
            }

            // W/E walls run along Z at fixed X; N/S walls run along X at fixed Z.
            bool xWall = seg.Dir is W or E;

            // The wall's own colour, not the block's: a block's colour is its top, and a
            // standing log's top is the cut end, so its bark drew at the colour of its rings.
            Buffers buf = seg.Water ? water : opaque;
            int color = SubmergedColor(self.WallColor(seg.Pid, xWall), seg.Submerged, absorption);
            byte alpha = AlphaFor(self.PaletteFlags[seg.Pid], self.PaletteTintSlots[seg.Pid]);
            int textureSlot = TextureSlotFor(self, seg.Pid, step, emitTextureSlots,
                seg.Submerged, absorption);
            float fixedCoord = seg.Dir switch
            {
                W => seg.Fixed * step,
                E => (seg.Fixed + 1) * step,
                N => seg.Fixed * step,
                _ => (seg.Fixed + 1) * step,
            };
            float a0 = seg.Along * step;
            float a1 = alongEnd * step;
            // Half blocks back to world blocks. Y is absolute and is NOT scaled by step.
            float yTop = seg.LowerWaterTop ? seg.YTop * 0.5f - LoweredWaterInsetBlocks : seg.YTop * 0.5f;
            float yBottom = seg.LowerWaterBottom ? seg.YBottom * 0.5f - LoweredWaterInsetBlocks : seg.YBottom * 0.5f;
            if (yTop <= yBottom)
            {
                i = j;
                continue;
            }

            // What cover left of a part-height box's wall may lie wholly outside the box: nothing
            // would be drawn, so emit nothing (the vertex stage would collapse it to a line).
            if (seg.Profile != 0 && !box.FullY)
            {
                float cell = MathF.Floor(yBottom);
                if (MathF.Max(yBottom, cell + box.MinY / 16f) >= MathF.Min(yTop, cell + box.MaxY / 16f) - 0.0001f)
                {
                    i = j;
                    continue;
                }
            }

            if (seg.Dir == W)
            {
                AddQuad(buf, LodPackedFace.West, step, color, alpha,
                    fixedCoord, yBottom, a0, fixedCoord, yBottom, a1,
                    fixedCoord, yTop, a1, fixedCoord, yTop, a0, textureSlot, profile: seg.Profile);
            }
            else if (seg.Dir == E)
            {
                AddQuad(buf, LodPackedFace.East, step, color, alpha,
                    fixedCoord, yBottom, a0, fixedCoord, yTop, a0,
                    fixedCoord, yTop, a1, fixedCoord, yBottom, a1, textureSlot, profile: seg.Profile);
            }
            else if (seg.Dir == N)
            {
                AddQuad(buf, LodPackedFace.North, step, color, alpha,
                    a0, yBottom, fixedCoord, a0, yTop, fixedCoord,
                    a1, yTop, fixedCoord, a1, yBottom, fixedCoord, textureSlot, profile: seg.Profile);
            }
            else
            {
                AddQuad(buf, LodPackedFace.South, step, color, alpha,
                    a0, yBottom, fixedCoord, a1, yBottom, fixedCoord,
                    a1, yTop, fixedCoord, a0, yTop, fixedCoord, textureSlot, profile: seg.Profile);
            }

            i = j;
        }
    }

    // ---- Face collection helpers ----

    static bool IsTranslucent(byte flags) =>
        (flags & (LodPaletteEntry.FlagWater | LodPaletteEntry.FlagThin)) != 0;

    static bool IsTranslucentRun(SectionSnapshot s, ulong run) =>
        IsTranslucent(s.PaletteFlags[LodSection.RunPaletteId(run)]);

    /// <summary>
    /// Thin ground cover is drawn as a mat a quarter block tall, so it fills almost none
    /// of its cell and must never occlude anything. Without this a fern on a shoreline
    /// counted as cover for the water beside it and deleted the water's wall, letting you
    /// see through the edge of the pond. Crossed planes fill no more of their cell than a mat.
    /// </summary>
    static bool IsThinRun(SectionSnapshot s, ulong run) =>
        (s.PaletteFlags[LodSection.RunPaletteId(run)]
            & (LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed)) != 0;

    static bool IsCrossedRun(SectionSnapshot s, ulong run) =>
        (s.PaletteFlags[LodSection.RunPaletteId(run)] & LodPaletteEntry.FlagCrossed) != 0;

    /// <summary>Leaves this level draws as planes (<see cref="SectionSnapshot.Of"/>).</summary>
    static bool IsLeafPlaneRun(SectionSnapshot s, ulong run) =>
        s.CrossedShape(LodSection.RunPaletteId(run)) == LodBlockPolicy.CrossedShapeLeaf;

    static bool IsWaterRun(SectionSnapshot s, ulong run) =>
        (s.PaletteFlags[LodSection.RunPaletteId(run)] & LodPaletteEntry.FlagWater) != 0;

    static bool IsSnowLayerRun(SectionSnapshot s, ulong run) =>
        (s.PaletteFlags[LodSection.RunPaletteId(run)] & LodPaletteEntry.FlagSnowLayer) != 0;

    static bool IsBitSet(ulong[] bits, int col) =>
        (uint)(col >> 6) < (uint)bits.Length
        && (bits[col >> 6] & (1UL << (col & 63))) != 0;

    /// <summary>
    /// A run this mesher draws as a solid cube that the GAME draws as a see-through cutout -
    /// a crop, tall grass, a vine (<see cref="LodPaletteEntry.FlagCutout"/>). It covers
    /// nothing, for the same reason a mat covers nothing.
    ///
    /// The difference only shows at the vanilla seam, and it shows as a hole. Inside our own
    /// terrain a crop cube really does hide the soil's top face and its neighbour's wall, so
    /// dropping them was correct and free. Where the game draws instead of us, the game's
    /// crop is a transparent tuft, and those two dropped faces become a window through the
    /// hollow shell of the cached terrain and out to the sky. Reported in play at a seam
    /// running through a flax field.
    ///
    /// The cost is walls between neighbouring crops and a top face under each one, all of it
    /// sealed inside solid geometry and invisible everywhere except the seam that needs it.
    /// That is why it is a switch: see MeshJob.CutoutBlocksCover and `.dlcutout`.
    /// </summary>
    static bool IsCutoutRun(SectionSnapshot s, ulong run, bool cutoutsCover) =>
        !cutoutsCover
        && (s.PaletteFlags[LodSection.RunPaletteId(run)] & LodPaletteEntry.FlagCutout) != 0;

    /// <summary>
    /// Vanilla's ownership cells are 32-block chunks on every axis (<see cref="VanillaReadinessMask"/>),
    /// and sections are 64-aligned, so a face can sit between a vanilla-owned cell and a cached one
    /// only on a section-local or world-Y multiple of 32 - in half blocks here, 64.
    /// </summary>
    const int SeamPlaneHalfBlocks = VanillaReadinessMask.ChunkBlocks * 2;

    static bool OnSeamPlane(int blocks) => blocks % VanillaReadinessMask.ChunkBlocks == 0;

    static bool OnSeamPlaneHalf(int halfBlocks) => halfBlocks % SeamPlaneHalfBlocks == 0;

    /// <summary>
    /// A block the game draws see-through - glacier ice - that this mod draws as a solid cube
    /// (<see cref="SectionSnapshot.PaletteSeeThroughInVanilla"/>) covers nothing on a chunk plane.
    ///
    /// The cutout rule's reasoning (<see cref="IsCutoutRun"/>), held to the one place it is
    /// needed. Ownership hides cached cells chunk by chunk, so beside a chunk vanilla owns the
    /// eye looks through vanilla's ice into the next, cached chunk below its surface: into the
    /// hollow inside of solid cached ground, out to far terrain or sky (owner's clip,
    /// 2026-12-02). A face on the plane keeps drawing while either cell is cached
    /// (lodownershiptest.fsh), so the cached cell's own face closes the view; while both are
    /// cached it is sealed inside solid ice. Only on the plane: everywhere else ice keeps
    /// covering, which keeps the cost to strips 1-3 blocks deep along the chunk grid.
    /// </summary>
    static bool SeeThroughAtSeam(SectionSnapshot s, ulong run) =>
        s.IsSeeThroughInVanilla(LodSection.RunPaletteId(run));

    /// <summary>
    /// The cell at (cx, y, cz) of this section is ice the game draws see-through: in a marked run
    /// and not cave air that cave culling filled. A filled cave takes a neighbouring block's
    /// palette entry, which may be the ice's, but in the game it is dark air, not ice.
    /// </summary>
    static bool SeeThroughCell(LodCaveCull.Prepared cave, SectionSnapshot self, ulong run, int cx, int cz, int y) =>
        SeeThroughAtSeam(self, run) && !cave.Fills(cx, cz, y);

    /// <summary>
    /// The cell at (cx, y, cz), the top of this run, is a slab, which vanilla always draws half a block tall
    /// while this mesher may draw it whole (a slab under a tree or a plant is not a surface slab,
    /// <see cref="IsSurfaceHalfRun"/>). Across a chunk plane vanilla may own the slab and the cache
    /// the block beside or above it, and the cache's face over the slab's empty top half must exist,
    /// or the eye passes through that half into the cache's hollow inside (owner's shots,
    /// 2026-12-02: half-block holes over slab steps along the vanilla edge). A filled cave cell is
    /// air in the game, not a slab.
    /// </summary>
    static bool ShortInVanilla(LodCaveCull.Prepared cave, SectionSnapshot self, ulong run, int cx, int cz, int y) =>
        IsHalfRun(self, run) && !cave.Fills(cx, cz, y);

    /// <summary>
    /// A slab with water resting on it. Vanilla fills the slab's empty top half with the
    /// water, so to a water wall beside it the slab and the water are one: no thin sheet of
    /// water surface stands on the sea floor along each slab's edge.
    ///
    /// A slab at the waterline (<see cref="LodWetSlab"/>) holds its own water in that half, drawn
    /// by <see cref="WetTop"/> wherever the slab is drawn half; drawn whole it covers the cell anyway.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static bool UnderWater(SectionSnapshot s, Span<ulong> runs, int at) =>
        LodBlockPolicy.IsTerrainHalf(s.PaletteFlags[LodSection.RunPaletteId(runs[at])])
        && (s.WetWater(LodSection.RunPaletteId(runs[at])) >= 0
            || (at > 0 && (IsWaterRun(s, runs[at - 1]) || s.WetWater(LodSection.RunPaletteId(runs[at - 1])) >= 0)
                && LodSection.RunYBottom(runs[at - 1]) == LodSection.RunYTop(runs[at])));

    /// <summary>
    /// The water surface over a slab at the waterline, in half blocks: the top of its cell, where
    /// this level draws the slab half a block tall and no water run rests on it (that water fills
    /// the half itself). -1 otherwise.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static int WetTop(SectionSnapshot s, Span<ulong> runs, int at, bool half, bool surfaceHalfOnly,
        LodCaveCull.Prepared cave, int cx, int cz)
    {
        ulong run = runs[at];
        if (s.WetWater(LodSection.RunPaletteId(run)) < 0) return -1;
        int cellTop = LodSection.RunYTop(run) * 2;
        if (TopHalf(s, runs, at, half, surfaceHalfOnly, cave, cx, cz) != cellTop - 1) return -1;
        if (at > 0 && IsWaterRun(s, runs[at - 1]) && BottomHalf(runs[at - 1]) == cellTop) return -1;
        return cellTop;
    }

    /// <summary>
    /// The snapshot with every wet slab's run turned into its liquid's (<see cref="LodWetSlab"/>), for
    /// a level that draws no half blocks; the same instance where it holds none. The runs take the
    /// liquid's own palette id, and a wet run touching a run of that liquid joins it, so the column
    /// is the one run of water the cache held before 0.5.4-dev.26: numbered apart, or stacked as
    /// two, the water would not merge into one surface or one wall (Sol, rounds 6-7: a 64 x 64
    /// checkerboard drew 4,096 water tops where all water draws one; a row over deeper water drew
    /// 192 walls instead of 2). Cave culling then reads those cells as water too, as it read them
    /// before, and carries nothing from them. No run names a wet entry any more, so the palette is
    /// shared as it is.
    /// </summary>
    static SectionSnapshot WetAsWater(SectionSnapshot s)
    {
        if (s.PaletteWetWater.Length == 0) return s;
        var runs = new List<ulong>(s.Runs.Length);
        int[] columnStart = new int[s.ColumnStart.Length];
        for (int col = 0; col + 1 < s.ColumnStart.Length; col++)
        {
            columnStart[col] = runs.Count;
            bool lastWet = false;
            for (int i = s.ColumnStart[col]; i < s.ColumnStart[col + 1]; i++)
            {
                ulong run = s.Runs[i];
                int water = s.WetWater(LodSection.RunPaletteId(run));
                bool wet = water >= 0;
                if (wet) run = LodSection.PackRun(water, LodSection.RunYTop(run), LodSection.RunYBottom(run));
                int last = runs.Count - 1;
                if ((wet || lastWet) && last >= columnStart[col]
                    && LodSection.RunPaletteId(runs[last]) == LodSection.RunPaletteId(run)
                    && LodSection.RunYBottom(runs[last]) == LodSection.RunYTop(run))
                {
                    // Runs go top down: the one above reaches down to this one's floor.
                    runs[last] = LodSection.PackRun(LodSection.RunPaletteId(run),
                        LodSection.RunYTop(runs[last]), LodSection.RunYBottom(run));
                }
                else
                {
                    runs.Add(run);
                }
                lastWet = wet;
            }
        }
        columnStart[^1] = runs.Count;
        return new SectionSnapshot
        {
            Runs = runs.ToArray(),
            ColumnStart = columnStart,
            Captured = s.Captured,
            SnowStateObservedBits = s.SnowStateObservedBits,
            SnowCoveredBits = s.SnowCoveredBits,
            PaletteColors = s.PaletteColors,
            PaletteFlags = s.PaletteFlags,
            PaletteTintSlots = s.PaletteTintSlots,
            PaletteTextureSlots = s.PaletteTextureSlots,
            PaletteWallXColors = s.PaletteWallXColors,
            PaletteWallZColors = s.PaletteWallZColors,
            PaletteCrossedShapes = s.PaletteCrossedShapes,
            PaletteCanopy = s.PaletteCanopy,
            PaletteSeeThroughInVanilla = s.PaletteSeeThroughInVanilla,
            PaletteSubBlock = s.PaletteSubBlock,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static bool HoldsHalf(SectionSnapshot s, Span<ulong> runs)
    {
        foreach (ulong run in runs)
            if (IsHalfRun(s, run)) return true;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static bool HoldsSeeThrough(SectionSnapshot s, Span<ulong> runs)
    {
        foreach (ulong run in runs)
            if (SeeThroughAtSeam(s, run)) return true;
        return false;
    }

    /// <summary>
    /// The block only fills the lower half of its cell (a terrain slab, a shallow snow
    /// layer). The flag is a property of the palette entry, so a run of them shortens once,
    /// at its top: two slabs cannot actually stack without air between them, and a run that
    /// merged them anyway is already an approximation of that column.
    /// </summary>
    static bool IsHalfRun(SectionSnapshot s, ulong run) =>
        (s.PaletteFlags[LodSection.RunPaletteId(run)] & LodPaletteEntry.FlagHalf) != 0;

    /// <summary>
    /// This run's top surface, in half blocks. The single place slabs shorten, and the one
    /// switch that turns the whole behaviour off for a level.
    /// </summary>
    ///
    /// A run whose top cell is cave fill is whole: cave culling can carry a slab's palette id up
    /// through a sealed pocket, but the fill is rock standing in for dark air, not a slab, and the
    /// seam walk (CollectSideWithCaveCoverage) counts filled cells whole.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static int TopHalf(SectionSnapshot s, Span<ulong> runs, int at, bool half,
        bool surfaceOnly, LodCaveCull.Prepared cave, int cx, int cz)
    {
        ulong run = runs[at];
        int top = LodSection.RunYTop(run);
        return top * 2
            - (half && IsHalfRun(s, runs[at])
                && (!surfaceOnly || IsSurfaceHalfRun(s, runs, at))
                && !cave.Fills(cx, cz, top - 1) ? 1 : 0);
    }

    /// <summary>
    /// Half-block detail is landscape detail. Preserve it on the highest solid terrain in
    /// a column (including under water or thin cover), while distant cave/overhang slabs
    /// keep the established full-block approximation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static bool IsSurfaceHalfRun(SectionSnapshot s, Span<ulong> runs, int at)
    {
        if (!IsHalfRun(s, runs[at])) return false;
        // A slab at the waterline is the water's surface wherever nothing rests on it: under a
        // bridge or an overhang it keeps its half and its water, or a shore would turn into dry
        // ground at the water's height beneath every overhang (LodWetSlab). A plant on it - a vine
        // hanging to the water, a crossed plant, a crop or tall grass the game draws see-through -
        // is not a lid either: only what the side walk counts as solid cover is. Cutouts are never
        // a lid here, whatever `.dlcutout` says: that switch only adds faces sealed inside the
        // cutout's cube, which would hide this slab's water top just the same.
        if (s.WetWater(LodSection.RunPaletteId(runs[at])) >= 0)
        {
            return at == 0
                || LodSection.RunYBottom(runs[at - 1]) != LodSection.RunYTop(runs[at])
                || !CoversWall(s, runs[at - 1], solidCoverOnly: true, cutoutsCover: false)
                || s.WetWater(LodSection.RunPaletteId(runs[at - 1])) >= 0;
        }
        for (int i = 0; i < at; i++)
        {
            // A slab at the waterline above (LodWetSlab) stands in water like the water itself:
            // a slab under it, in that water, still shows its half-block top.
            if (!IsTranslucentRun(s, runs[i]) && !IsSnowLayerRun(s, runs[i])
                && s.WetWater(LodSection.RunPaletteId(runs[i])) < 0) return false;
        }
        return true;
    }

    /// <summary>This run's floor, in half blocks. A run always starts on a block boundary.</summary>
    static int BottomHalf(ulong run) => LodSection.RunYBottom(run) * 2;

    static (SectionSnapshot? snap, int col) NeighborColumn(
        MeshJob job, SectionSnapshot self, int cx, int cz)
    {
        int gs = LodSection.GridSize;

        if (cx >= 0 && cx < gs && cz >= 0 && cz < gs)
        {
            // The current column came from the post-cull snapshot, so its in-section
            // neighbour must come from that same snapshot. Reading job.Self here compares
            // invented rock with the old cave air and emits two walls across every internal
            // cave-cell boundary.
            return (self, LodSection.ColumnIndex(cx, cz));
        }

        SectionSnapshot? nb;
        int ncx = cx, ncz = cz;
        if (cx < 0) { nb = job.Neighbors[W]; ncx = gs - 1; }
        else if (cx >= gs) { nb = job.Neighbors[E]; ncx = 0; }
        else if (cz < 0) { nb = job.Neighbors[N]; ncz = gs - 1; }
        else { nb = job.Neighbors[S]; ncz = 0; }

        return (nb, nb == null ? 0 : LodSection.ColumnIndex(ncx, ncz));
    }

    /// <summary>
    /// Collect exposed wall segments for [yBottom, yTop) minus the neighbor's covered
    /// intervals. Every height here is in HALF blocks, including the neighbour's, so a
    /// slab beside a full block leaves the top half of that block's wall exposed instead
    /// of culling it and opening a see-through notch into the ground.
    /// </summary>
    /// <summary>
    /// Whether the neighbour run at <paramref name="runIndex"/> presents an exposed level-7 liquid
    /// surface lowered by 1/8 block at <paramref name="topHalf"/> (in half blocks). Used to keep
    /// adjacent water walls watertight across terraced steps and mixed liquid heights.
    /// </summary>
    static bool NeighborHasExposedLoweredWaterTop(SectionSnapshot neighbor, Span<ulong> runs,
        int runIndex, int topHalf, bool half, bool surfaceHalfOnly, bool cutoutsCover,
        LodCaveCull.Prepared cave, int ncx, int ncz)
    {
        if ((topHalf & 1) != 0) return false;
        ulong run = runs[runIndex];
        int pid = LodSection.RunPaletteId(run);
        if (IsWaterRun(neighbor, run))
        {
            if (LodSection.RunYTop(run) * 2 != topHalf || !neighbor.IsLoweredWater(pid))
                return false;
            bool covered = runIndex > 0
                && BottomHalf(runs[runIndex - 1]) == topHalf
                && !IsThinRun(neighbor, runs[runIndex - 1])
                && !IsSnowLayerRun(neighbor, runs[runIndex - 1])
                && !IsCutoutRun(neighbor, runs[runIndex - 1], cutoutsCover)
                && !IsSubBlockRun(neighbor, runs[runIndex - 1])
                && (IsTranslucentRun(neighbor, runs[runIndex - 1])
                    || neighbor.WetWater(LodSection.RunPaletteId(runs[runIndex - 1])) >= 0);
            return !covered;
        }
        if (WetTop(neighbor, runs, runIndex, half, surfaceHalfOnly, cave, ncx, ncz) == topHalf)
        {
            int wetPid = neighbor.WetWater(pid);
            if (!neighbor.IsLoweredWater(wetPid)) return false;
            bool covered = runIndex > 0
                && BottomHalf(runs[runIndex - 1]) == topHalf
                && !IsThinRun(neighbor, runs[runIndex - 1])
                && !IsSnowLayerRun(neighbor, runs[runIndex - 1])
                && !IsCutoutRun(neighbor, runs[runIndex - 1], cutoutsCover)
                && !IsSubBlockRun(neighbor, runs[runIndex - 1])
                && IsTranslucentRun(neighbor, runs[runIndex - 1]);
            return !covered;
        }
        return false;
    }

    /// <summary>
    /// Whether the neighbour column holds an exposed lowered level-7 liquid top at
    /// <paramref name="topHalf"/> (in half blocks), used when a shallow upper water run ends
    /// exactly on that integer ceiling so the terminal wall meets the lowered surface below.
    /// </summary>
    static bool NeighborHasExposedLoweredWaterAt(SectionSnapshot? neighbor, Span<ulong> neighborRuns,
        int topHalf, bool half, bool surfaceHalfOnly, bool cutoutsCover,
        LodCaveCull.Prepared cave, int ncx, int ncz)
    {
        if (neighbor == null || neighborRuns.Length == 0 || topHalf <= 0 || (topHalf & 1) != 0)
            return false;
        for (int i = 0; i < neighborRuns.Length; i++)
        {
            int runTop = LodSection.RunYTop(neighborRuns[i]) * 2;
            if (runTop > topHalf) continue;
            if (runTop < topHalf) break;
            if (NeighborHasExposedLoweredWaterTop(neighbor, neighborRuns, i, topHalf,
                    half, surfaceHalfOnly, cutoutsCover, cave, ncx, ncz))
            {
                return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static void CollectSide(List<VFace> vf, MeshJob job, SectionSnapshot self,
        LodCaveCull.Prepared cave, int dir, int cx, int cz, int ncx, int ncz,
        int yTop, int yBottom, int pid, bool isTranslucent, bool solidCoverOnly, bool half,
        bool surfaceHalfOnly, bool cutoutsCover, int waterSurface, bool seamFaces, byte profile = 0,
        bool lowerWaterTop = false, bool hasLiquidBelow = false)
    {
        var (nb, ncol) = NeighborColumn(job, self, ncx, ncz);

        // The face lies on x = cx (west), cx + 1 (east), z = cz (north) or cz + 1 (south).
        bool seamPlane = seamFaces && !isTranslucent && OnSeamPlane(dir switch
        {
            W => cx,
            E => cx + 1,
            N => cz,
            _ => cz + 1,
        });

        // The neighbour section is absent from RAM but the cache holds data for it, so
        // this is not the edge of explored space and there is nothing here to wall off.
        //
        // Water only. A spurious water wall is the worst artefact this mesher can
        // produce: an ocean edge is a 64-column, seabed-deep sheet at 66% opacity that
        // shows straight through the flat surface as a dark line down every section
        // boundary, and sections are meshed nearest-first so the outward side of nearly
        // every one of them was built before its neighbour had loaded. The same wall on
        // solid ground is hidden by the neighbouring terrain and is left alone: dropping
        // it would open a see-through gap at a cliff for as long as the repair takes.
        if (isTranslucent && nb == null && (job.AssumedCoveredSides & (1 << dir)) != 0) return;

        // The same argument, taken one step further, behind a switch.
        //
        // The guard above answers the case where a whole neighbouring SECTION is absent from
        // RAM but the cache holds it. It does not answer the neighbouring COLUMN that was
        // never captured - and the line below turns that into an empty run list, which the
        // wall loop reads as "nothing covers this" and answers with a seabed-deep sheet of
        // translucent water. That case is not restricted to section edges: a column inside
        // this very section can be uncaptured, and NeighborColumn hands back `self` for it.
        //
        // Whether that is what the owner is seeing at the seam is not established. It is a
        // mechanism that produces the artefact he describes - the drawn side of a water
        // sheet, on the column grid, immune to every shader switch because it is geometry -
        // and this exists so the question can be answered by flipping it rather than by
        // reasoning. Default is the established behaviour: walls where nothing is known.
        if (isTranslucent && job.SuppressUnknownWaterWalls
            && (nb == null || !nb.Captured[ncol]))
        {
            return;
        }

        Span<ulong> neighborRuns = nb != null && nb.Captured[ncol] ? nb.ColumnRuns(ncol) : Span<ulong>.Empty;

        // For W/E walls the strip axis is Z (fixed = cx); for N/S it's X (fixed = cz).
        short fix = (short)(dir is W or E ? cx : cz);
        short along = (short)(dir is W or E ? cz : cx);

        // Cave filling is local to the mesh job: the neighbour snapshot still contains
        // its original cave. The shared 3x3 classification already knows which air in the
        // immediately adjacent boundary column is effectively rock, so fold that coverage
        // into this side without rebuilding four complete neighbour sections. This also
        // makes the two sides of a cross-section cave agree without another flood pass.
        bool external = ncx < 0 || ncx >= LodSection.GridSize
            || ncz < 0 || ncz >= LodSection.GridSize;
        // On a chunk plane beside ice or a slab, an internal neighbour is walked cell by cell
        // too, from its ORIGINAL runs with the filled cells laid over them, exactly as a
        // section edge is. Cave culling may have merged filled air into the ice's or the
        // slab's run, which moves the run's top (a slab's half-block strip would follow it
        // up the filled pocket), while the filled air itself still covers.
        // So is any internal neighbour holding a sub-block (Sol): a filled cell merged into its run
        // covers as a cube, while the real cells cover only what their box does.
        if (!external && cave.HasBoundaryCoverage && job.Self.Captured[ncol])
        {
            Span<ulong> original = job.Self.ColumnRuns(ncol);
            if (original.Length > 0
                && ((seamPlane && (HoldsSeeThrough(job.Self, original) || HoldsHalf(job.Self, original)))
                    || HoldsSubBlock(job.Self, ncol)))
            {
                CollectSideWithCaveCoverage(vf, cave, original, job.Self, dir, fix, along,
                    ncx, ncz, yTop, yBottom, pid, isTranslucent, solidCoverOnly, half,
                    surfaceHalfOnly, cutoutsCover, waterSurface, seamPlane, profile, lowerWaterTop,
                    hasLiquidBelow);
                return;
            }
        }
        if (external && cave.HasBoundaryCoverage && neighborRuns.Length > 0)
        {
            CollectSideWithCaveCoverage(vf, cave, neighborRuns, nb!, dir, fix, along,
                ncx, ncz, yTop, yBottom, pid, isTranslucent, solidCoverOnly, half,
                surfaceHalfOnly, cutoutsCover, waterSurface, seamPlane, profile, lowerWaterTop,
                hasLiquidBelow);
            return;
        }

        int cur = yTop;

        // This face's width in sixteenths of its cell, which a neighbouring sub-block must span.
        LodSubBlockProfiles.Box own = profile == 0 ? FullCell : LodSubBlockProfiles.Get(profile);
        (int along0, int along1) = dir is W or E ? (own.MinZ, own.MaxZ) : (own.MinX, own.MaxX);

        for (int i = 0; i < neighborRuns.Length && cur > yBottom; i++)
        {
            // Conservative half-block upper bound: neither TopHalf nor SubBlockSideCover can
            // drop below RunYBottom*2. Skip positive-height runs strictly above cur before
            // palette/flag checks; the lower-bound break stays after cover filters so an
            // out-of-order non-covering run below yBottom cannot hide a solid cover after it.
            ulong nRun = neighborRuns[i];
            int rawTop = LodSection.RunYTop(nRun) * 2;
            int rawBottom = LodSection.RunYBottom(nRun) * 2;
            if (rawBottom >= cur && rawBottom < rawTop) continue;

            int nTop, nBottom;
            if (IsSubBlockRun(nb!, neighborRuns[i]))
            {
                // Smaller than its cell: it hides only what its box touches and spans (Sol), and on
                // a chunk plane nothing, since vanilla may own it and its stakes stand apart.
                if (seamPlane || !SubBlockSideCover(nb!, neighborRuns[i], dir, along0, along1,
                        own.MinY, own.MaxY, out nTop, out nBottom))
                    continue;
            }
            else
            {
                // A mat never covers anything; beyond that, solid faces are only culled by
                // solid neighbours so terrain stays visible through water.
                if (IsThinRun(nb!, neighborRuns[i])) continue;
                if (IsSnowLayerRun(nb!, neighborRuns[i])) continue;
                if (IsCutoutRun(nb!, neighborRuns[i], cutoutsCover)) continue;
                if (solidCoverOnly && IsTranslucentRun(nb!, nRun)) continue;
                if (seamPlane && SeeThroughAtSeam(nb!, nRun)) continue;
                if (rawTop <= yBottom) break;

                nTop = TopHalf(nb!, neighborRuns, i, half, surfaceHalfOnly, cave, ncx, ncz);
                // A slab covers only its lower half on a chunk plane, whatever this level draws:
                // vanilla, which may own it, always draws it half a block tall (ShortInVanilla).
                if (seamPlane && IsHalfRun(nb!, neighborRuns[i]))
                {
                    nTop = LodSection.RunYTop(neighborRuns[i]) * 2 - 1;
                }
                if (isTranslucent && UnderWater(nb!, neighborRuns, i))
                {
                    nTop = LodSection.RunYTop(neighborRuns[i]) * 2;
                }
                nBottom = BottomHalf(neighborRuns[i]);
            }
            if (nTop <= yBottom) break;
            if (nBottom >= cur) continue;

            int coverTop = Math.Min(nTop, cur);
            bool lowerCoverBottom = isTranslucent && coverTop == nTop
                && NeighborHasExposedLoweredWaterTop(nb!, neighborRuns, i, nTop,
                    half, surfaceHalfOnly, cutoutsCover, cave, ncx, ncz);
            if (coverTop < cur)
            {
                vf.Add(new VFace((byte)dir, fix, along, (short)cur, (short)coverTop, (short)pid, isTranslucent,
                    WallSubmerged(isTranslucent, waterSurface, cur), profile,
                    LowerWaterTop: lowerWaterTop && cur == yTop,
                    LowerWaterBottom: lowerCoverBottom));
            }
            else if (isTranslucent && !lowerWaterTop && cur == yTop && lowerCoverBottom)
            {
                // Non-lowered liquid at the same cell height beside lowered level-7 liquid:
                // close the 1/8-block vertical lip between 1.0 and 0.875.
                vf.Add(new VFace((byte)dir, fix, along, (short)cur, (short)cur, (short)pid, true,
                    WallSubmerged(true, waterSurface, cur), profile,
                    LowerWaterTop: false,
                    LowerWaterBottom: true));
            }
            cur = Math.Max(nBottom, yBottom);
        }

        if (cur > yBottom)
        {
            bool lowerTerminalBottom = isTranslucent && !hasLiquidBelow
                && NeighborHasExposedLoweredWaterAt(nb, neighborRuns, yBottom,
                    half, surfaceHalfOnly, cutoutsCover, cave, ncx, ncz);
            vf.Add(new VFace((byte)dir, fix, along, (short)cur, (short)yBottom, (short)pid, isTranslucent,
                WallSubmerged(isTranslucent, waterSurface, cur), profile,
                LowerWaterTop: lowerWaterTop && cur == yTop,
                LowerWaterBottom: lowerTerminalBottom));
        }
    }

    /// <summary>
    /// Subtract the effective post-cull coverage of one external neighbour column. The
    /// original runs retain water/thin semantics; dark air selected by the cave pass adds
    /// opaque coverage only within the vertical extent that neighbour could rebuild.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static void CollectSideWithCaveCoverage(List<VFace> vf, LodCaveCull.Prepared cave,
        Span<ulong> neighborRuns, SectionSnapshot neighbor, int dir, short fix, short along,
        int ncx, int ncz, int yTop, int yBottom, int pid, bool isTranslucent,
        bool solidCoverOnly, bool half, bool surfaceHalfOnly, bool cutoutsCover,
        int waterSurface, bool seamPlane, byte profile = 0, bool lowerWaterTop = false,
        bool hasLiquidBelow = false)
    {
        LodSubBlockProfiles.Box own = profile == 0 ? FullCell : LodSubBlockProfiles.Get(profile);
        (int along0, int along1) = dir is W or E ? (own.MinZ, own.MaxZ) : (own.MinX, own.MaxX);

        // yTop/yBottom arrive in half blocks; the cave classification is per whole block,
        // so the walk stays on whole cells and each cell reports how much of itself it
        // covers. Only a neighbouring slab's own top cell covers a half.
        int columnTop = LodSection.RunYTop(neighborRuns[0]);
        int columnBottom = LodSection.RunYBottom(neighborRuns[^1]);
        int runAt = 0;
        int openTop = -1;

        for (int y = (yTop + 1) / 2 - 1; y >= yBottom / 2; y--)
        {
            // This cell clipped to the run being walled, again in half blocks. The top
            // cell is short by half when the run itself is a slab.
            int cellTop = Math.Min((y + 1) * 2, yTop);
            int cellBottom = Math.Max(y * 2, yBottom);
            if (cellTop <= cellBottom) continue;

            while (runAt < neighborRuns.Length
                && LodSection.RunYBottom(neighborRuns[runAt]) > y)
            {
                runAt++;
            }

            // Where the neighbour's cover reaches inside this cell, or -1 for none. Cover
            // always starts at the cell floor, so one number describes it.
            int coverTop = -1;
            bool coveredByLoweredWater = false;
            if (runAt < neighborRuns.Length)
            {
                ulong run = neighborRuns[runAt];
                // A sub-block hides what its box touches, from the cell's floor up; a box that
                // starts higher up (a slab in the top half) is left uncounted here.
                if (LodSection.RunYTop(run) > y && LodSection.RunYBottom(run) <= y
                    && IsSubBlockRun(neighbor, run) && !seamPlane)
                {
                    var (lo, hi) = LodSubBlockProfiles.SideCover(
                        neighbor.SubBlock(LodSection.RunPaletteId(run)), dir, along0, along1, own.MinY, own.MaxY);
                    if (lo == 0 && hi > 0) coverTop = y * 2 + hi;
                }
                else if (LodSection.RunYTop(run) > y && LodSection.RunYBottom(run) <= y
                    && CoversWall(neighbor, run, solidCoverOnly, cutoutsCover)
                    && !(seamPlane && SeeThroughAtSeam(neighbor, run)))
                {
                    coverTop = IsHalfRun(neighbor, run)
                        && LodSection.RunYTop(run) == y + 1
                        && !(isTranslucent && UnderWater(neighbor, neighborRuns, runAt))
                        && ((half && (!surfaceHalfOnly
                                || IsSurfaceHalfRun(neighbor, neighborRuns, runAt)))
                            || seamPlane)
                        ? y * 2 + 1
                        : y * 2 + 2;
                    if (isTranslucent && coverTop == y * 2 + 2)
                    {
                        coveredByLoweredWater = NeighborHasExposedLoweredWaterTop(
                            neighbor, neighborRuns, runAt, coverTop, half, surfaceHalfOnly,
                            cutoutsCover, cave, ncx, ncz);
                    }
                }
            }

            if (coverTop < 0 && y >= columnBottom && y < columnTop && cave.Fills(ncx, ncz, y)
                && FillCovers(neighbor, neighborRuns, y, solidCoverOnly, cutoutsCover))
            {
                coverTop = y * 2 + 2;
            }

            if (coverTop < 0)
            {
                if (openTop < 0) openTop = cellTop;
                continue;
            }

            int openBottom = Math.Max(coverTop, cellBottom);
            if (openBottom >= cellTop)
            {
                // Fully covered: close whatever was open above it.
                bool lowerBottom = coveredByLoweredWater && cellTop == y * 2 + 2;
                if (openTop >= 0)
                {
                    vf.Add(new VFace((byte)dir, fix, along,
                        (short)openTop, (short)cellTop, (short)pid, isTranslucent,
                        WallSubmerged(isTranslucent, waterSurface, openTop), profile,
                        LowerWaterTop: lowerWaterTop && openTop == yTop,
                        LowerWaterBottom: lowerBottom));
                    openTop = -1;
                }
                else if (isTranslucent && !lowerWaterTop && cellTop == yTop && lowerBottom)
                {
                    vf.Add(new VFace((byte)dir, fix, along,
                        (short)cellTop, (short)cellTop, (short)pid, true,
                        WallSubmerged(true, waterSurface, cellTop), profile,
                        LowerWaterTop: false,
                        LowerWaterBottom: true));
                }
                continue;
            }

            // Half covered: the wall runs down to the slab's top and stops there.
            if (openTop < 0) openTop = cellTop;
            vf.Add(new VFace((byte)dir, fix, along,
                (short)openTop, (short)openBottom, (short)pid, isTranslucent,
                WallSubmerged(isTranslucent, waterSurface, openTop), profile,
                LowerWaterTop: lowerWaterTop && openTop == yTop));
            openTop = -1;
        }

        if (openTop >= 0)
        {
            bool lowerTerminalBottom = isTranslucent && !hasLiquidBelow
                && NeighborHasExposedLoweredWaterAt(neighbor, neighborRuns, yBottom,
                    half, surfaceHalfOnly, cutoutsCover, cave, ncx, ncz);
            vf.Add(new VFace((byte)dir, fix, along,
                (short)openTop, (short)yBottom, (short)pid, isTranslucent,
                WallSubmerged(isTranslucent, waterSurface, openTop), profile,
                LowerWaterTop: lowerWaterTop && openTop == yTop,
                LowerWaterBottom: lowerTerminalBottom));
        }
    }

    /// <summary>
    /// Whether a cave-filled cell at y covers a wall, judged by the material cave culling fills
    /// it with (LodCaveCull's carry): the nearest run above that is not water, thin, skipped or a
    /// snow layer, else the nearest such run below. A vine over a sealed pocket lends the fill its
    /// palette, and the mesh draws that fill as a vine, which covers nothing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static bool FillCovers(SectionSnapshot s, Span<ulong> runs, int y, bool solidCoverOnly,
        bool cutoutsCover)
    {
        int found = -1;
        for (int i = 0; i < runs.Length; i++)
        {
            if ((s.PaletteFlags[LodSection.RunPaletteId(runs[i])] & LodCaveCull.NoCarryFlags) != 0) continue;
            if (LodSection.RunYBottom(runs[i]) > y) { found = i; continue; }
            if (found < 0) found = i;
            break;
        }
        // No material to carry: cave culling leaves the cell empty.
        if (found < 0) return false;
        // Fill exists only in the cache, so vanilla's see-through ice does not matter here
        // (fill carrying an ice palette is still solid: CaveFillIsNotIce).
        // Fill carrying a sub-block's palette entry is drawn as a whole cube (CollectSubBlock).
        return CoversWall(s, runs[found], solidCoverOnly, cutoutsCover, subBlocksCover: true);
    }

    /// <summary>Whether a neighbouring run's material hides a wall beside it (the walk's own test).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static bool CoversWall(SectionSnapshot s, ulong run, bool solidCoverOnly, bool cutoutsCover,
        bool subBlocksCover = false) =>
        !IsThinRun(s, run)
        && !IsSnowLayerRun(s, run)
        && !IsCutoutRun(s, run, cutoutsCover)
        && (subBlocksCover || !IsSubBlockRun(s, run))
        && (!solidCoverOnly || !IsTranslucentRun(s, run));

    // ---- Sub-blocks (LodSubBlockProfiles) ----

    static readonly LodSubBlockProfiles.Box FullCell = new(0, 0, 0, 16, 16, 16);

    /// <summary>
    /// Whether column <paramref name="col"/> of <paramref name="s"/> holds a sub-block. Asked for
    /// every wall beside an internal column, so the answer for a whole section is worked out once
    /// per thread and kept while the same snapshot is being meshed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static bool HoldsSubBlock(SectionSnapshot s, int col)
    {
        if (s.PaletteSubBlock.Length == 0) return false;
        if (!ReferenceEquals(subBlockColumnsOf, s))
        {
            subBlockColumns ??= new ulong[LodSection.GridSize * LodSection.GridSize / 64];
            Array.Clear(subBlockColumns);
            for (int c = 0; c < LodSection.GridSize * LodSection.GridSize; c++)
            {
                if (!s.Captured[c]) continue;
                foreach (ulong run in s.ColumnRuns(c))
                {
                    if (!IsSubBlockRun(s, run)) continue;
                    subBlockColumns[c >> 6] |= 1UL << (c & 63);
                    break;
                }
            }
            subBlockColumnsOf = s;
        }
        return (subBlockColumns![col >> 6] & (1UL << (col & 63))) != 0;
    }

    [ThreadStatic] static SectionSnapshot? subBlockColumnsOf;
    [ThreadStatic] static ulong[]? subBlockColumns;

    /// <summary>A run whose block this level draws as a box smaller than its cell.</summary>
    static bool IsSubBlockRun(SectionSnapshot s, ulong run) => s.SubBlock(LodSection.RunPaletteId(run)) != 0;

    /// <summary>A sub-block whose box fills its cell's top plane: a slab in the top half.</summary>
    static bool SubBlockFullTop(SectionSnapshot s, ulong run) =>
        LodSubBlockProfiles.CapCover(s.SubBlock(LodSection.RunPaletteId(run)), top: true, 0, 16, 0, 16);

    /// <summary>
    /// The interval, in half blocks, that a neighbouring sub-block run hides of a wall facing
    /// <paramref name="dir"/> and spanning <paramref name="along0"/>..<paramref name="along1"/>
    /// sixteenths: its whole run where its box fills its height, one cell's part where the run is
    /// one cell, and nothing for a part-height box in a taller run (left whole, never a hole).
    /// </summary>
    static bool SubBlockSideCover(SectionSnapshot s, ulong run, int dir, int along0, int along1,
        int ownMinY, int ownMaxY, out int top, out int bottom)
    {
        top = bottom = 0;
        var (lo, hi) = LodSubBlockProfiles.SideCover(s.SubBlock(LodSection.RunPaletteId(run)), dir, along0, along1,
            ownMinY, ownMaxY);
        if (lo >= hi) return false;
        int runTop = LodSection.RunYTop(run) * 2, runBottom = BottomHalf(run);
        if (lo == 0 && hi == 2) (top, bottom) = (runTop, runBottom);
        else if (runTop - runBottom == 2) (top, bottom) = (runBottom + hi, runBottom + lo);
        else return false;
        return true;
    }

    /// <summary>
    /// Whether the sub-block run beside a cap hides it: the cap at the floor (<paramref name="fromAbove"/>)
    /// or top of cell <paramref name="cell"/> of that run, over the footprint given in sixteenths. A
    /// cave-filled cell is drawn whole and hides it; on a chunk plane nothing does, since vanilla may
    /// own the cell (Sol).
    /// </summary>
    static bool SubBlockCapCovers(SectionSnapshot s, LodCaveCull.Prepared cave, ulong run, int cx, int cz,
        int cell, bool fromAbove, bool seamFaces, int x0, int x1, int z0, int z1)
    {
        int plane = fromAbove ? cell * 2 : cell * 2 + 2;
        if (seamFaces && OnSeamPlaneHalf(plane)) return false;
        if (cave.Fills(cx, cz, cell)) return true;
        return LodSubBlockProfiles.CapCover(s.SubBlock(LodSection.RunPaletteId(run)), top: !fromAbove,
            x0, x1, z0, z1);
    }

    /// <summary>
    /// A fruit tree's wood standing on the ground: the stem and the wood straight above it, which
    /// the game draws as a slim pole, followed down through touching fruit-wood runs (a stem and a
    /// branch are separate blocks, so one trunk may be several runs; Sol). Wood anywhere else may
    /// be a sideways branch.
    /// </summary>
    static bool StandsOnGround(SectionSnapshot s, Span<ulong> runs, int r, bool half, bool surfaceHalfOnly,
        LodCaveCull.Prepared cave, int cx, int cz)
    {
        for (; r + 1 < runs.Length; r++)
        {
            if (TopHalf(s, runs, r + 1, half, surfaceHalfOnly, cave, cx, cz) != BottomHalf(runs[r])) return false;
            ulong below = runs[r + 1];
            if (!LodSubBlockProfiles.IsFruitWood(LodSubBlockProfiles.First(s.SubBlock(LodSection.RunPaletteId(below)))))
                return CoversWall(s, below, solidCoverOnly: true, cutoutsCover: true);
        }
        return false;
    }

    /// <summary>
    /// The stubs the game draws on a fruit tree's pole toward the branches growing out of it
    /// (LodSubBlockProfiles.FruitJoinWest): cell by cell, wherever the neighbour at the same height
    /// is a bar along the way to this pole. Vanilla reads the pole's SideGrowth; a bar beside a pole
    /// is the same thing, since a branch grows straight out of the block it starts at.
    /// </summary>
    static void CollectFruitJoins(MeshJob job, SectionSnapshot self, LodCaveCull.Prepared cave,
        List<HFace> hf, List<VFace> vf, Span<ulong> opaqueTopColumns, Span<ulong> runs, int r,
        int cx, int cz, bool half, bool surfaceHalfOnly, bool cutoutsCover, int waterSurface, bool seamFaces)
    {
        ulong run = runs[r];
        (SectionSnapshot? snap, int col) west = NeighborColumn(job, self, cx - 1, cz);
        (SectionSnapshot? snap, int col) east = NeighborColumn(job, self, cx + 1, cz);
        (SectionSnapshot? snap, int col) north = NeighborColumn(job, self, cx, cz - 1);
        (SectionSnapshot? snap, int col) south = NeighborColumn(job, self, cx, cz + 1);
        for (int y = LodSection.RunYBottom(run); y < LodSection.RunYTop(run); y++)
        {
            if (cave.Fills(cx, cz, y)) continue;
            for (int dir = 0; dir < 4; dir++)
            {
                var (snap, col) = dir switch { 0 => west, 1 => east, 2 => north, _ => south };
                int bar = dir < 2 ? LodSubBlockProfiles.FruitBarX : LodSubBlockProfiles.FruitBarZ;
                if (FruitBoxAt(snap, col, y) != bar) continue;
                CollectBox(job, self, cave, hf, vf, opaqueTopColumns, runs, r, cx, cz,
                    LodSubBlockProfiles.FruitJoinWest + dir, y + 1, y,
                    half, surfaceHalfOnly, cutoutsCover, waterSurface, seamFaces, snowSurface: false, topSurface: false);
            }
        }
    }

    /// <summary>The first box of whatever stands in a column at height y, or 0.</summary>
    static int FruitBoxAt(SectionSnapshot? s, int col, int y)
    {
        if (s == null || col < 0 || !s.Captured[col]) return 0;
        foreach (ulong run in s.ColumnRuns(col))
        {
            if (LodSection.RunYTop(run) <= y || LodSection.RunYBottom(run) > y) continue;
            return LodSubBlockProfiles.First(s.SubBlock(LodSection.RunPaletteId(run)));
        }
        return 0;
    }

    /// <summary>
    /// A run of a block the game draws smaller than its cell. Each of its boxes draws its own faces
    /// at the cell's grid lines, tagged with the box's number, and the vertex stage moves them in
    /// (LodPackedQuadFormat.Inset). A face is left out only where what touches it really hides it.
    /// Cells cave culling has filled are rock standing in for dark air under the same palette entry:
    /// they draw as whole cubes and cover as rock does (Sol).
    /// </summary>
    static void CollectSubBlock(MeshJob job, SectionSnapshot self, LodCaveCull.Prepared cave,
        List<HFace> hf, List<VFace> vf, Span<ulong> opaqueTopColumns, Span<ulong> runs, int r,
        int cx, int cz, bool half, bool surfaceHalfOnly, bool cutoutsCover, int waterSurface,
        bool seamFaces, bool snowSurface, bool topSurface)
    {
        ulong run = runs[r];
        ushort packed = self.SubBlock(LodSection.RunPaletteId(run));
        int runBottom = LodSection.RunYBottom(run);
        for (int y = LodSection.RunYTop(run) - 1; y >= runBottom;)
        {
            bool filled = cave.Fills(cx, cz, y);
            int segTop = y + 1;
            while (y >= runBottom && cave.Fills(cx, cz, y) == filled) y--;
            int segBottom = y + 1;
            if (filled)
            {
                CollectBox(job, self, cave, hf, vf, opaqueTopColumns, runs, r, cx, cz, 0, segTop, segBottom,
                    half, surfaceHalfOnly, cutoutsCover, waterSurface, seamFaces, snowSurface, topSurface);
                continue;
            }
            CollectBox(job, self, cave, hf, vf, opaqueTopColumns, runs, r, cx, cz,
                LodSubBlockProfiles.First(packed), segTop, segBottom,
                half, surfaceHalfOnly, cutoutsCover, waterSurface, seamFaces, snowSurface, topSurface);
            if (LodSubBlockProfiles.Second(packed) != 0)
            {
                CollectBox(job, self, cave, hf, vf, opaqueTopColumns, runs, r, cx, cz,
                    LodSubBlockProfiles.Second(packed), segTop, segBottom,
                    half, surfaceHalfOnly, cutoutsCover, waterSurface, seamFaces, snowSurface, topSurface);
            }
        }
    }

    /// <summary>
    /// One box of a sub-block run over cells <paramref name="segBottom"/>..<paramref name="segTop"/>
    /// (whole blocks), or the whole cell for profile 0. A box that fills its cell's height draws
    /// the span as one; any other draws cell by cell, since the vertex stage places its top and
    /// floor within one cell.
    /// </summary>
    static void CollectBox(MeshJob job, SectionSnapshot self, LodCaveCull.Prepared cave,
        List<HFace> hf, List<VFace> vf, Span<ulong> opaqueTopColumns, Span<ulong> runs, int r,
        int cx, int cz, int profile, int segTop, int segBottom, bool half, bool surfaceHalfOnly,
        bool cutoutsCover, int waterSurface, bool seamFaces, bool snowSurface, bool topSurface)
    {
        ulong run = runs[r];
        int pid = LodSection.RunPaletteId(run);
        ushort packed = self.SubBlock(pid);
        int runTop = LodSection.RunYTop(run), runBottom = LodSection.RunYBottom(run);
        LodSubBlockProfiles.Box box = profile == 0 ? FullCell : LodSubBlockProfiles.Get(profile);
        // A palisade's stakes stand apart in the game, so where vanilla owns the cells on one side
        // of a horizontal chunk plane its gaps show the cached strip's end: cut a tall run there and
        // give each part its cap (Sol).
        bool capsAtPlanes = seamFaces && LodSubBlockProfiles.IsPalisade(profile);
        // A filled cell is air in vanilla, which may own it across a chunk plane, so it hides no
        // real sub-block's cap there (Sol); filled cubes among themselves keep hiding theirs.
        bool fillGuard = seamFaces && profile != 0;
        for (int top = segTop; top > segBottom;)
        {
            int bottom = !box.FullY ? top - 1
                : capsAtPlanes ? Math.Max(segBottom, (top - 1) / VanillaReadinessMask.ChunkBlocks * VanillaReadinessMask.ChunkBlocks)
                : segBottom;
            int topHalf = top * 2, bottomHalf = bottom * 2;

            // The top: hidden only by what rests on it across the whole of the box.
            bool topHidden = false;
            if (box.TouchesTop)
            {
                if (top < runTop)
                {
                    // A filled cell above is judged as fill alone, never by the profile it inherited (Sol).
                    topHidden = cave.Fills(cx, cz, top)
                        ? !(fillGuard && OnSeamPlaneHalf(topHalf))
                        : !(capsAtPlanes && OnSeamPlaneHalf(topHalf))
                            && LodSubBlockProfiles.CapCover(packed, top: false, box.MinX, box.MaxX, box.MinZ, box.MaxZ);
                }
                else if (r > 0 && BottomHalf(runs[r - 1]) == topHalf)
                {
                    ulong above = runs[r - 1];
                    topHidden = IsSubBlockRun(self, above)
                        ? SubBlockCapCovers(self, cave, above, cx, cz, top, fromAbove: true, seamFaces,
                            box.MinX, box.MaxX, box.MinZ, box.MaxZ)
                        : !IsThinRun(self, above) && !IsSnowLayerRun(self, above)
                            && !IsCutoutRun(self, above, cutoutsCover) && !IsTranslucentRun(self, above)
                            && !(seamFaces && OnSeamPlaneHalf(topHalf) && SeeThroughCell(cave, self, above, cx, cz, top));
                }
            }
            if (!topHidden)
            {
                short submerged = job.WaterAbsorption == null || waterSurface == short.MinValue
                    ? (short)0 : SubmergedBlocks(waterSurface - topHalf);
                int topCol = LodSection.ColumnIndex(cx, cz);
                hf.Add(new HFace((short)cx, (short)cz, (short)topHalf, (short)pid, false, false, false,
                    snowSurface && top == runTop, 0, submerged, 0, Profile: (byte)profile,
                    Snowable: topSurface && top == runTop && self.AllowsSnow(pid),
                    SnowObserved: IsBitSet(self.SnowStateObservedBits, topCol)));
                if (box.TouchesTop && box.FullX && box.FullZ)
                {
                    int col = LodSection.ColumnIndex(cx, cz);
                    opaqueTopColumns[col >> 6] |= 1UL << (col & 63);
                }
            }

            // The floor, likewise; never at the bottom of the world.
            bool bottomHidden = false;
            if (box.TouchesBottom)
            {
                if (bottom > runBottom)
                {
                    bottomHidden = cave.Fills(cx, cz, bottom - 1)
                        ? !(fillGuard && OnSeamPlaneHalf(bottomHalf))
                        : !(capsAtPlanes && OnSeamPlaneHalf(bottomHalf))
                            && LodSubBlockProfiles.CapCover(packed, top: true, box.MinX, box.MaxX, box.MinZ, box.MaxZ);
                }
                else if (r + 1 < runs.Length
                    && TopHalf(self, runs, r + 1, half, surfaceHalfOnly, cave, cx, cz) == bottomHalf)
                {
                    ulong below = runs[r + 1];
                    bottomHidden = IsSubBlockRun(self, below)
                        ? SubBlockCapCovers(self, cave, below, cx, cz, bottom - 1, fromAbove: false, seamFaces,
                            box.MinX, box.MaxX, box.MinZ, box.MaxZ)
                        : !IsThinRun(self, below) && !IsSnowLayerRun(self, below)
                            && !IsCutoutRun(self, below, cutoutsCover) && !IsTranslucentRun(self, below)
                            && !(seamFaces && OnSeamPlaneHalf(bottomHalf)
                                && (SeeThroughCell(cave, self, below, cx, cz, bottom - 1)
                                    || ShortInVanilla(cave, self, below, cx, cz, bottom - 1)));
                }
            }
            if (!bottomHidden && bottomHalf > 2)
            {
                hf.Add(new HFace((short)cx, (short)cz, (short)bottomHalf, (short)pid, true, false, false,
                    false, 0, 0, 0, Profile: (byte)profile));
            }

            // The sides: one on the cell's edge meets the neighbour and is cut where it is hidden;
            // one inside the cell faces open air.
            for (int dir = W; dir <= S; dir++)
            {
                bool onEdge = dir switch
                {
                    W => box.TouchesWest,
                    E => box.TouchesEast,
                    N => box.TouchesNorth,
                    _ => box.TouchesSouth,
                };
                if (onEdge)
                {
                    int ncx = dir == W ? cx - 1 : dir == E ? cx + 1 : cx;
                    int ncz = dir == N ? cz - 1 : dir == S ? cz + 1 : cz;
                    CollectSide(vf, job, self, cave, dir, cx, cz, ncx, ncz, topHalf, bottomHalf, pid,
                        false, true, half, surfaceHalfOnly, cutoutsCover, waterSurface, seamFaces, (byte)profile);
                }
                else
                {
                    vf.Add(new VFace((byte)dir, (short)(dir is W or E ? cx : cz), (short)(dir is W or E ? cz : cx),
                        (short)topHalf, (short)bottomHalf, (short)pid, false,
                        WallSubmerged(false, waterSurface, topHalf), (byte)profile));
                }
            }
            top = bottom;
        }
    }

    // ---- Emission primitives ----

    // How tall the game's far models stand: about 2.8 blocks for cattails, 3 for papyrus and
    // tule, 1.5 for sedge. Exact quarter blocks, which is all a packed height can hold.
    const float TallReedBlocks = 2.75f;
    const float ShortReedBlocks = 1.25f;

    /// <summary>
    /// A plant as two planes crossing corner to corner, the layout of the game's own far model.
    /// One quad per plane: the packed vertex stage turns each toward the camera, so neither needs
    /// a back. Their texture slot names the sheet the game's far model wears, and with no slot
    /// they draw plain. A reed sinks half a block so a slab beneath leaves no gap. A crop does
    /// not: its sheet is one picture of the plant from the ground up, and a seedling is the
    /// bottom few rows of it. A reed standing in water keeps its true height above the bed, a
    /// block below its run.
    /// </summary>
    static void AddCrossedPlanes(Buffers buf, SectionSnapshot self, int pid, int cx, int cz,
        int yBottom, bool onWater, bool emitTextureSlots)
    {
        // Opaque however the plant draws past level 0: thin cover's alpha band blends.
        byte flags = (byte)(self.PaletteFlags[pid] & ~LodPaletteEntry.FlagThin);
        int color = self.WallColor(pid, true);
        byte alpha = AlphaFor(flags, self.PaletteTintSlots[pid]);
        byte shape = self.CrossedShape(pid);
        float height = shape != LodBlockPolicy.CrossedShapeByFlags
            ? shape / (float)LodBlockPolicy.CrossedQuartersPerBlock
            : (flags & LodPaletteEntry.FlagHalf) != 0 ? ShortReedBlocks : TallReedBlocks;
        float y0 = yBottom * 0.5f - (shape == LodBlockPolicy.CrossedShapeByFlags ? 0.5f : 0f);
        float y1 = yBottom * 0.5f + height - (onWater ? 1f : 0f);
        float x0 = cx, x1 = cx + 1, z0 = cz, z1 = cz + 1;
        int textureSlot = emitTextureSlots && (uint)pid < (uint)self.PaletteTextureSlots.Length
            ? self.PaletteTextureSlots[pid]
            : 0;
        AddQuad(buf, LodPackedFace.DiagonalRising, 1, color, alpha,
            x0, y0, z0, x1, y0, z1, x1, y1, z1, x0, y1, z0, textureSlot);
        AddQuad(buf, LodPackedFace.DiagonalFalling, 1, color, alpha,
            x0, y0, z1, x1, y0, z0, x1, y1, z0, x0, y1, z1, textureSlot);
    }

    /// <summary>
    /// A bare fruit tree crown's twig cards, cell by cell (LodFruitTwigs): one record per card,
    /// which the vertex stage turns into the game's corners. With no picture to wear there is
    /// nothing to draw: a card without its cut-out would be a solid square (Sol).
    /// </summary>
    static void AddTwigCards(MeshJob job, Buffers buf, SectionSnapshot self, int pid, int cx, int cz, ulong run)
    {
        int textureSlot = job.EmitTextureSlots && (uint)pid < (uint)self.PaletteTextureSlots.Length
            ? self.PaletteTextureSlots[pid]
            : 0;
        if (textureSlot == 0) return;
        int direction = self.CrossedShape(pid) - LodBlockPolicy.CrossedShapeTwigs;
        byte alpha = AlphaFor((byte)(self.PaletteFlags[pid] & ~LodPaletteEntry.FlagThin), self.PaletteTintSlots[pid]);
        int color = self.PaletteColors[pid];
        int footprint = LodWorld.KeyFootprintBlocks(job.Key);
        int worldX = LodWorld.KeySx(job.Key) * footprint + cx;
        int worldZ = LodWorld.KeySz(job.Key) * footprint + cz;
        float reach = LodFruitTwigs.Reach;
        for (int y = LodSection.RunYBottom(run); y < LodSection.RunYTop(run); y++)
        {
            for (int card = 0; card < LodFruitTwigs.CardCount(direction); card++)
            {
                int code = LodFruitTwigs.CodeOf(direction, card);
                buf.QuadCount++;
                buf.HasTextureSlots = true;
                if (y - reach < buf.MinY) buf.MinY = y - reach;
                if (y + 1 + reach > buf.MaxY) buf.MaxY = y + 1 + reach;
                if (buf.EmitExpanded)
                {
                    int baseVert = buf.Xyz.Count / 3;
                    for (int corner = 0; corner < 4; corner++)
                    {
                        var p = LodFruitTwigs.Corner(code, corner, worldX, y, worldZ);
                        AddVert(buf, color, alpha, textureSlot, cx + p.X, y + p.Y, cz + p.Z);
                    }
                    buf.Indices.Add(baseVert);
                    buf.Indices.Add(baseVert + 1);
                    buf.Indices.Add(baseVert + 2);
                    buf.Indices.Add(baseVert);
                    buf.Indices.Add(baseVert + 2);
                    buf.Indices.Add(baseVert + 3);
                }
                if (buf.EmitFlatPacked) LodPackedQuadFormat.AppendTwig(buf.Packed, cx, cz, y, code, alpha, textureSlot);
                if (buf.EmitClusteredPacked) buf.ClusteredPacked!.AppendTwig(cx, cz, y, code, alpha, textureSlot);
            }
        }
    }

    /// <summary>
    /// A run of vine as one flat sheet down the edge of its column, on the side that holds it up,
    /// as the game draws it. It is a plane along a block edge rather than across a block, which is
    /// how the vertex stage knows to stand it just off that edge.
    /// </summary>
    static void AddVinePlane(MeshJob job, Buffers buf, SectionSnapshot self, int pid, int cx, int cz,
        ulong run)
    {
        int textureSlot = self.PaletteTextureSlots.Length > pid ? self.PaletteTextureSlots[pid] : 0;
        if (textureSlot == 0) return;

        int y0 = LodSection.RunYBottom(run), y1 = LodSection.RunYTop(run);
        (int x0, int z0, int x1, int z1) = self.CrossedShape(pid) switch
        {
            LodBlockPolicy.CrossedShapeVineNorth => (cx, cz + 1, cx + 1, cz + 1),
            LodBlockPolicy.CrossedShapeVineSouth => (cx, cz, cx + 1, cz),
            LodBlockPolicy.CrossedShapeVineEast => (cx, cz, cx, cz + 1),
            _ => (cx + 1, cz, cx + 1, cz + 1),
        };
        AddQuad(buf, LodPackedFace.DiagonalRising, 1, self.WallColor(pid, true),
            AlphaFor(self.PaletteFlags[pid], self.PaletteTintSlots[pid]),
            x0, y0, z0, x1, y0, z1, x1, y1, z1, x0, y1, z0, textureSlot,
            LeafBuried(job, self, cx, cz, 1, y0, y1));
    }

    /// <summary>
    /// A small thing on the ground as one quad: a record with no footprint, which is how the vertex
    /// stage knows to raise a square at the middle of the column and turn it to the camera. Its
    /// height is the square's size. Opaque, as a crossed plant is.
    /// </summary>
    static void AddMarker(Buffers buf, SectionSnapshot self, int pid, int cx, int cz, int yBottom)
    {
        byte flags = (byte)(self.PaletteFlags[pid] & ~LodPaletteEntry.FlagThin);
        byte shape = self.CrossedShape(pid);
        float y0 = yBottom * 0.5f;
        float y1 = y0 + shape switch
        {
            LodBlockPolicy.CrossedShapeMushroom => 0.5f,
            LodBlockPolicy.CrossedShapeFlower => 1f,
            LodBlockPolicy.CrossedShapeTallFlower => 1.5f,
            _ => 0.25f,
        };
        AddQuad(buf, LodPackedFace.DiagonalRising, 1, self.PaletteColors[pid],
            AlphaFor(flags, self.PaletteTintSlots[pid]), cx, y0, cz, cx, y0, cz, cx, y1, cz, cx, y1, cz,
            LodBlockPolicy.IsFlowerShape(shape) ? self.PaletteTextureSlots[pid] : 0);
    }

    static int FlowerSheet(MeshJob job, SectionSnapshot self, int pid) =>
        job.EmitTextureSlots && (uint)pid < (uint)self.PaletteTextureSlots.Length
            ? self.PaletteTextureSlots[pid]
            : 0;

    /// <summary>Resin's amber, as colours are stored: blue, green, red.</summary>
    const int ResinColor = 0x1E96EB;

    /// <summary>
    /// Each block of a resin log wears a marker of amber, in no colour of the block's own. The other
    /// diagonal says it stands out in front of its log, on the camera's side, so a tree with resin
    /// shows it from every direction. Logs are already stored, so this needs no new capture.
    /// </summary>
    static void AddResinMarkers(Buffers buf, int cx, int cz, ulong run)
    {
        int top = LodSection.RunYTop(run);
        for (int y = LodSection.RunYBottom(run); y < top; y++)
        {
            AddQuad(buf, LodPackedFace.DiagonalFalling, 1, ResinColor, AlphaFor(0, LodTintRegistry.SlotNone),
                cx, y + 0.25f, cz, cx, y + 0.25f, cz, cx, y + 0.75f, cz, cx, y + 0.75f, cz);
        }
    }

    /// <summary>One cell of a coarser leaf grid (<see cref="LodLeafShape.Clusters"/>), by cell index.</summary>
    readonly record struct LeafCell(short X, short Z, short Y, short Pid);

    const int LeafCellBlocks = 2;

    /// <summary>
    /// A leaf run as planes. A block every side of which is more tree draws nothing, and the rest
    /// merge up the column, so a run costs two quads for each unbroken stretch of it rather than
    /// two per block; the sheet tiles once per block up the plane. Its open top is merged across
    /// the canopy like any top, except that it is cut out like the planes.
    /// </summary>
    static void CollectLeafPlanes(MeshJob job, SectionSnapshot self, Buffers opaque,
        List<HFace> hf, List<LeafCell> cells, int cx, int cz, Span<ulong> runs, int r,
        bool snowCovered)
    {
        ulong run = runs[r];
        int pid = LodSection.RunPaletteId(run);
        int top = LodSection.RunYTop(run);
        int bottom = LodSection.RunYBottom(run);
        int col = LodSection.ColumnIndex(cx, cz);
        bool clusters = job.LeafShape is LodLeafShape.Clusters or LodLeafShape.ClustersWithTops;
        bool openAbove = !CellFilled(self, col, top);
        bool openBelow = !CellFilled(self, col, bottom - 1);
        (SectionSnapshot? snap, int col) west = NeighborColumn(job, self, cx - 1, cz);
        (SectionSnapshot? snap, int col) east = NeighborColumn(job, self, cx + 1, cz);
        (SectionSnapshot? snap, int col) north = NeighborColumn(job, self, cx, cz - 1);
        (SectionSnapshot? snap, int col) south = NeighborColumn(job, self, cx, cz + 1);

        int spanTop = -1;
        for (int y = top - 1; y >= bottom - 1; y--)
        {
            bool visible = y >= bottom
                && ((y == top - 1 && openAbove) || (y == bottom && openBelow)
                    || !CellFilled(west.snap, west.col, y) || !CellFilled(east.snap, east.col, y)
                    || !CellFilled(north.snap, north.col, y) || !CellFilled(south.snap, south.col, y));
            if (visible)
            {
                if (job.LeafShape == LodLeafShape.VanillaStyle)
                {
                    AddVanillaLeafPlanes(job, opaque, self, pid, cx, cz, y);
                    continue;
                }
                if (spanTop < 0) spanTop = y + 1;
                if (clusters)
                {
                    cells.Add(new LeafCell((short)(cx / LeafCellBlocks), (short)(cz / LeafCellBlocks),
                        (short)(y / LeafCellBlocks), (short)pid));
                }
                continue;
            }
            if (spanTop < 0) continue;
            if (!clusters) AddLeafPlanes(job, opaque, self, pid, cx, cz, 1, y + 1, spanTop);
            spanTop = -1;
        }

        if (openAbove && job.LeafShape == LodLeafShape.PlanesWithTops)
        {
            hf.Add(new HFace((short)cx, (short)cz, (short)(top * 2), (short)pid, false, false, false,
                snowCovered, 0, 0, 0, LeafTop: true));
        }
    }

    /// <summary>
    /// Whether anything but air or a mat fills this block: a side it touches cannot be seen. An
    /// absent or uncaptured column fills nothing, so the edge of explored space keeps its planes.
    /// </summary>
    static bool CellFilled(SectionSnapshot? s, int col, int y)
    {
        if (s == null || !s.Captured[col]) return false;
        foreach (ulong run in s.ColumnRuns(col))
        {
            if (LodSection.RunYTop(run) <= y) continue;
            if (LodSection.RunYBottom(run) > y) continue;
            return (s.PaletteFlags[LodSection.RunPaletteId(run)]
                & (LodPaletteEntry.FlagWater | LodPaletteEntry.FlagThin | LodPaletteEntry.FlagSnowLayer)) == 0;
        }
        return false;
    }

    /// <summary>
    /// Where a fruit tree's wood meets its foliage: the lowest block of the run with a leaf plane
    /// beside it, or the run's top if none has. From there up it draws nothing. Foliage hides the
    /// game's thin branches, but planes do not hide a whole block of wood, which stood as a black
    /// slot down the middle of the tree.
    ///
    /// A trunk can be several touching runs: the stem and branch blocks, or since 0.5.4-dev.34 a
    /// tree whose wood carries its species beside a block that has none yet. The search starts at
    /// the foot of that stack, so foliage that stopped the wood below stops this run too (Sol,
    /// review of dev.34); the answer is then at or under this run's bottom, and it draws nothing.
    /// The runs below follow in the column's top-down order; the walk stops at a gap, at anything
    /// but wood, and at a run that does not move the foot down, which a damaged blob of zero
    /// height could otherwise hold forever (Sol, round 2).
    /// </summary>
    static int CanopyStart(MeshJob job, SectionSnapshot self, int cx, int cz, Span<ulong> runs, int r)
    {
        ulong run = runs[r];
        int foot = LodSection.RunYBottom(run);
        for (int below = r + 1; below < runs.Length; below++)
        {
            ulong next = runs[below];
            int nextBottom = LodSection.RunYBottom(next);
            if (LodSection.RunYTop(next) != foot || nextBottom >= foot
                || !self.IsCanopyWood(LodSection.RunPaletteId(next))) break;
            foot = nextBottom;
        }

        (SectionSnapshot? snap, int col) west = NeighborColumn(job, self, cx - 1, cz);
        (SectionSnapshot? snap, int col) east = NeighborColumn(job, self, cx + 1, cz);
        (SectionSnapshot? snap, int col) north = NeighborColumn(job, self, cx, cz - 1);
        (SectionSnapshot? snap, int col) south = NeighborColumn(job, self, cx, cz + 1);

        int top = LodSection.RunYTop(run);
        for (int y = foot; y < top; y++)
        {
            if (LeafAt(west.snap, west.col, y) || LeafAt(east.snap, east.col, y)
                || LeafAt(north.snap, north.col, y) || LeafAt(south.snap, south.col, y))
            {
                return y;
            }
        }
        return top;
    }

    static bool LeafAt(SectionSnapshot? s, int col, int y)
    {
        if (s == null || !s.Captured[col]) return false;
        foreach (ulong run in s.ColumnRuns(col))
        {
            if (LodSection.RunYTop(run) <= y || LodSection.RunYBottom(run) > y) continue;
            return s.IsLeafPlane(LodSection.RunPaletteId(run));
        }
        return false;
    }

    /// <summary>How wide the game draws a bush, whatever its size.</summary>
    const int BushSheetBlocks = 2;

    /// <summary>
    /// How tall a bush stands. The model's planes say two blocks, but a bush in the game stands
    /// about this tall beside its selection box (owner's screenshots, 2026-11-01), and at two it
    /// floated as a crown over bare ground. A plane this short wears the top of the picture.
    /// </summary>
    const float BushSheetHeight = 1.25f;

    /// <summary>
    /// A bush as the game builds one, from planes of leaves: two crossing and one lying through
    /// them, three faces against a cube's five, in a leaf's shade. Packed coordinates are whole
    /// blocks and end at the section's edge, so it stands up to half a block off centre, which
    /// nothing at this distance shows.
    /// </summary>
    static void AddBushSheets(MeshJob job, Buffers buf, SectionSnapshot self, int pid, int cx, int cz, ulong run)
    {
        int x = Math.Min(cx, LodSection.GridSize - BushSheetBlocks);
        int z = Math.Min(cz, LodSection.GridSize - BushSheetBlocks);
        int y0 = LodSection.RunYBottom(run);
        int color = self.WallColor(pid, true);
        byte alpha = AlphaFor(self.PaletteFlags[pid], self.PaletteTintSlots[pid]);
        int textureSlot = self.PaletteTextureSlots[pid];
        int shade = LeafBuried(job, self, x, z, BushSheetBlocks, y0, y0 + 1);
        int x1 = x + BushSheetBlocks, z1 = z + BushSheetBlocks;
        float y1 = y0 + BushSheetHeight;
        AddCanopyDiagonalPlane(buf, false, color, alpha, x, x1, z, z1, y0, y1, textureSlot, shade);
        AddCanopyDiagonalPlane(buf, true, color, alpha, x, x1, z, z1, y0, y1, textureSlot, shade);
        AddFlatPlane(buf, color, alpha, x, y0 + 0.75f, z, x1, z1, textureSlot, shade);
    }

    /// <summary>How far to each side a stack of leaves looks for more of the tree.</summary>
    const int LeafShadeReach = 3;

    /// <summary>What having more of the tree overhead adds to the sides' count of eight.</summary>
    const int LeafShadeRoof = 3;

    /// <summary>
    /// How buried a stack of leaves is: of the eight spots around it, how many are filled, and
    /// whether more stands over it. Planes draw every stack the same otherwise, and it is the
    /// shade of leaves under other leaves that lets the eye tell one tree from the next. Read when
    /// the mesh is built and carried in the quad, so it costs the frame nothing.
    /// </summary>
    static int LeafBuried(MeshJob job, SectionSnapshot self, int x, int z, int size, int y0, int y1)
    {
        int cx = x + size / 2, cz = z + size / 2;
        int middle = (y0 + y1) / 2;
        int buried = 0;
        for (int dz = -1; dz <= 1; dz++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if ((dx != 0 || dz != 0)
                    && FilledNear(job, self, cx + dx * LeafShadeReach, middle, cz + dz * LeafShadeReach))
                {
                    buried++;
                }
            }
        }
        if (FilledNear(job, self, cx, y1, cz) || FilledNear(job, self, cx, y1 + 2, cz)
            || FilledNear(job, self, cx, y1 + 4, cz))
        {
            buried += LeafShadeRoof;
        }
        return buried;
    }

    /// <summary>
    /// <see cref="CellFilled"/> a few blocks away, over the edge of the section if need be. Past a
    /// corner it reads the nearest edge instead: this is a shade, and corners are not in a job's
    /// four sides.
    /// </summary>
    static bool FilledNear(MeshJob job, SectionSnapshot self, int x, int y, int z)
    {
        int gs = LodSection.GridSize;
        SectionSnapshot? s = self;
        if (x < 0 || x >= gs)
        {
            s = job.Neighbors[x < 0 ? W : E];
            x = (x + gs) % gs;
            z = Math.Clamp(z, 0, gs - 1);
        }
        else if (z < 0 || z >= gs)
        {
            s = job.Neighbors[z < 0 ? N : S];
            z = (z + gs) % gs;
        }
        return s != null && CellFilled(s, LodSection.ColumnIndex(x, z), y);
    }

    /// <summary>
    /// The coarser grid: two planes across each two-block cell that holds a visible leaf, merged up
    /// each stack of cells, and with tops a flat plane through the highest cell of a stack.
    /// </summary>
    static void EmitLeafCells(MeshJob job, List<LeafCell> cells, SectionSnapshot self, Buffers opaque,
        bool tops)
    {
        if (cells.Count == 0) return;
        cells.Sort((a, b) =>
        {
            int c = a.X.CompareTo(b.X);
            if (c != 0) return c;
            c = a.Z.CompareTo(b.Z);
            if (c != 0) return c;
            c = a.Pid.CompareTo(b.Pid);
            return c != 0 ? c : a.Y.CompareTo(b.Y);
        });

        int i = 0;
        while (i < cells.Count)
        {
            LeafCell first = cells[i];
            int lastY = first.Y;
            int j = i + 1;
            while (j < cells.Count && cells[j].X == first.X && cells[j].Z == first.Z
                && cells[j].Pid == first.Pid && cells[j].Y <= lastY + 1)
            {
                lastY = cells[j].Y;
                j++;
            }

            int x = first.X * LeafCellBlocks;
            int z = first.Z * LeafCellBlocks;
            int y1 = (lastY + 1) * LeafCellBlocks;
            int shade = AddLeafPlanes(job, opaque, self, first.Pid, x, z, LeafCellBlocks,
                first.Y * LeafCellBlocks, y1);
            if (tops)
            {
                AddFlatPlane(opaque, self.WallColor(first.Pid, true),
                    AlphaFor(self.PaletteFlags[first.Pid], self.PaletteTintSlots[first.Pid]),
                    x, y1 - LeafCellBlocks / 2f, z, x + LeafCellBlocks, z + LeafCellBlocks,
                    self.PaletteTextureSlots[first.Pid], shade);
            }
            i = j;
        }
    }

    /// <summary>
    /// Two planes corner to corner across a square of leaves. The vertex stage turns each toward
    /// the camera and tiles the sheet up it, the block table saying which sheets tile. Returns the
    /// stack's shade.
    /// </summary>
    static int AddLeafPlanes(MeshJob job, Buffers buf, SectionSnapshot self, int pid, int x, int z,
        int size, int y0, int y1)
    {
        int color = self.WallColor(pid, true);
        byte alpha = AlphaFor(self.PaletteFlags[pid], self.PaletteTintSlots[pid]);
        int textureSlot = self.PaletteTextureSlots[pid];
        int shade = LeafBuried(job, self, x, z, size, y0, y1);
        AddCanopyDiagonalPlane(buf, false, color, alpha, x, x + size, z, z + size, y0, y1, textureSlot, shade);
        AddCanopyDiagonalPlane(buf, true, color, alpha, x, x + size, z, z + size, y0, y1, textureSlot, shade);
        return shade;
    }

    /// <summary>
    /// One leaf block as the game draws it from afar (<see cref="LodLeafShape.VanillaStyle"/>): two
    /// planes square to each other, two blocks tall from half a block below it, each about two blocks
    /// across, so neighbours overlap in a jumble rather than a lattice. A plane runs corner to corner of
    /// a box on whole-block corners (<see cref="LodPackedQuadFormat"/>), so where the game's is two
    /// blocks wide at seven angles, this one runs the diagonal of a two-by-one box: 2.24 blocks at 27
    /// or 63 degrees, its long side reaching one block either way. Which, from the block's position,
    /// so a remesh draws the same tree.
    /// </summary>
    static void AddVanillaLeafPlanes(MeshJob job, Buffers buf, SectionSnapshot self, int pid,
        int cx, int cz, int y)
    {
        int color = self.WallColor(pid, true);
        byte alpha = AlphaFor(self.PaletteFlags[pid], self.PaletteTintSlots[pid]);
        int textureSlot = self.PaletteTextureSlots[pid];
        int shade = LeafBuried(job, self, cx, cz, 1, y, y + 1);

        uint hash = (uint)job.Key ^ (uint)(job.Key >> 32)
            ^ (uint)cx * 73856093u ^ (uint)y * 19349663u ^ (uint)cz * 83492791u;
        hash ^= hash >> 13;
        hash *= 0x5bd1e995u;
        hash ^= hash >> 15;

        int gs = LodSection.GridSize;
        int x0 = Math.Clamp(cx - (int)(hash & 1u), 0, gs - 2);
        int z0 = Math.Clamp(cz - (int)((hash >> 1) & 1u), 0, gs - 2);
        float y0 = Math.Max(0f, y - 0.5f), y1 = y + 1.5f;
        // A rising plane long in X meets a falling one long in Z square on, and the other way round.
        bool turned = (hash & 4u) != 0;
        AddCanopyDiagonalPlane(buf, turned, color, alpha, x0, x0 + 2, cz, cz + 1, y0, y1, textureSlot, shade);
        AddCanopyDiagonalPlane(buf, !turned, color, alpha, cx, cx + 1, z0, z0 + 2, y0, y1, textureSlot, shade);
    }

    static void AddCanopyDiagonalPlane(Buffers buf, bool falling, int color, byte alpha,
        int x0, int x1, int z0, int z1, float y0, float y1, int textureSlot, int leafShade)
    {
        bool canopyShadow = textureSlot > 0;
        if (falling)
        {
            AddQuad(buf, LodPackedFace.DiagonalFalling, 1, color, alpha,
                x0, y0, z1, x1, y0, z0, x1, y1, z0, x0, y1, z1, textureSlot, leafShade, canopyShadow: canopyShadow);
        }
        else
        {
            AddQuad(buf, LodPackedFace.DiagonalRising, 1, color, alpha,
                x0, y0, z0, x1, y0, z1, x1, y1, z1, x0, y1, z0, textureSlot, leafShade, canopyShadow: canopyShadow);
        }
    }

    /// <summary>
    /// A cut-out plane lying flat. It is a crossed plane with no height, which is how the vertex
    /// stage knows it, so it faces the camera from above and below alike.
    /// </summary>
    static void AddFlatPlane(Buffers buf, int color, byte alpha, float x0, float y, float z0,
        float x1, float z1, int textureSlot, int leafShade = 0) =>
        AddQuad(buf, LodPackedFace.DiagonalRising, 1, color, alpha,
            x0, y, z0, x0, y, z1, x1, y, z1, x1, y, z0, textureSlot, leafShade);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static void AddQuad(Buffers buf, LodPackedFace face, int columnBlocks, int color, byte alpha,
        float x0, float y0, float z0, float x1, float y1, float z1,
        float x2, float y2, float z2, float x3, float y3, float z3,
        int textureSlot = 0, int leafShade = 0, int profile = 0, bool snowable = false, bool snowObserved = false,
        bool canopyShadow = false)
    {
        buf.QuadCount++;
        float minY = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3));
        float maxY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));
        // The record holds the face's own plane; the vertex stage moves a sub-block's in, and a
        // sub-block's top is drawn lower than its cell's (LodSubBlockProfiles).
        float planeMinY = minY, planeMaxY = maxY;
        if (profile != 0 && face == LodPackedFace.Top) minY -= 1f;
        if (minY < buf.MinY) buf.MinY = minY;
        if (maxY > buf.MaxY) buf.MaxY = maxY;

        if (buf.EmitExpanded)
        {
            // The expanded stream has no vertex stage of its own to move a sub-block's face, so
            // its corners move here, exactly as the packed decoders move theirs. Copies: the
            // packed record below is written from the face's own plane.
            float ex0 = x0, ey0 = y0, ez0 = z0, ex1 = x1, ey1 = y1, ez1 = z1;
            float ex2 = x2, ey2 = y2, ez2 = z2, ex3 = x3, ey3 = y3, ez3 = z3;
            if (profile != 0)
            {
                InsetCorners(face, profile, ref ex0, ref ey0, ref ez0, ref ex1, ref ey1, ref ez1,
                    ref ex2, ref ey2, ref ez2, ref ex3, ref ey3, ref ez3);
            }
            int baseVert = buf.Xyz.Count / 3;
            AddVert(buf, color, alpha, textureSlot, ex0, ey0, ez0);
            AddVert(buf, color, alpha, textureSlot, ex1, ey1, ez1);
            AddVert(buf, color, alpha, textureSlot, ex2, ey2, ez2);
            AddVert(buf, color, alpha, textureSlot, ex3, ey3, ez3);
            buf.Indices.Add(baseVert);
            buf.Indices.Add(baseVert + 1);
            buf.Indices.Add(baseVert + 2);
            buf.Indices.Add(baseVert);
            buf.Indices.Add(baseVert + 2);
            buf.Indices.Add(baseVert + 3);
        }

        if (textureSlot > 0) buf.HasTextureSlots = true;
        if (buf.EmitFlatPacked || buf.EmitClusteredPacked)
        {
            float minX = Math.Min(Math.Min(x0, x1), Math.Min(x2, x3));
            float maxX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3));
            float minZ = Math.Min(Math.Min(z0, z1), Math.Min(z2, z3));
            float maxZ = Math.Max(Math.Max(z0, z1), Math.Max(z2, z3));
            int gx0 = (int)MathF.Round(minX / columnBlocks);
            int gx1 = (int)MathF.Round(maxX / columnBlocks);
            int gz0 = (int)MathF.Round(minZ / columnBlocks);
            int gz1 = (int)MathF.Round(maxZ / columnBlocks);
            int packedSlot = textureSlot | leafShade << LodPackedQuadFormat.LeafShadeShift;
            if (canopyShadow) packedSlot |= (int)LodPackedQuadFormat.CanopyShadowFlag;
            if (buf.EmitFlatPacked)
            {
                LodPackedQuadFormat.Append(
                    buf.Packed, face, gx0, gx1, planeMinY, planeMaxY, gz0, gz1, color, alpha, packedSlot,
                    profile, snowable, snowObserved);
            }
            if (buf.EmitClusteredPacked)
            {
                buf.ClusteredPacked!.Append(
                    face, gx0, gx1, planeMinY, planeMaxY, gz0, gz1, columnBlocks, color, alpha, packedSlot,
                    profile, snowable, snowObserved);
            }
        }
    }

    /// <summary>
    /// A whole-cell quad's corners moved in to its sub-block box, as
    /// <see cref="LodPackedQuadFormat.Inset"/> moves a packed face's: the quad's bounding ranges
    /// shrink, and each corner keeps its side of each range.
    /// </summary>
    static void InsetCorners(LodPackedFace face, int profile,
        ref float x0, ref float y0, ref float z0, ref float x1, ref float y1, ref float z1,
        ref float x2, ref float y2, ref float z2, ref float x3, ref float y3, ref float z3)
    {
        float minX = Math.Min(Math.Min(x0, x1), Math.Min(x2, x3)), maxX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3));
        float minY = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3)), maxY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));
        float minZ = Math.Min(Math.Min(z0, z1), Math.Min(z2, z3)), maxZ = Math.Max(Math.Max(z0, z1), Math.Max(z2, z3));
        float nx0 = minX, nx1 = maxX, ny0 = minY, ny1 = maxY, nz0 = minZ, nz1 = maxZ;
        LodPackedQuadFormat.Inset(face, LodSubBlockProfiles.Get(profile),
            ref nx0, ref nx1, ref ny0, ref ny1, ref nz0, ref nz1);
        // A face's own plane (min == max on its axis) moves the way its face points.
        if (minX == maxX && face == LodPackedFace.East) nx0 = nx1;
        if (minZ == maxZ && face == LodPackedFace.South) nz0 = nz1;
        static float Move(float v, float min, float max, float nMin, float nMax) =>
            v <= min ? nMin : v >= max ? nMax : v;
        x0 = Move(x0, minX, maxX, nx0, nx1); x1 = Move(x1, minX, maxX, nx0, nx1);
        x2 = Move(x2, minX, maxX, nx0, nx1); x3 = Move(x3, minX, maxX, nx0, nx1);
        y0 = Move(y0, minY, maxY, ny0, ny1); y1 = Move(y1, minY, maxY, ny0, ny1);
        y2 = Move(y2, minY, maxY, ny0, ny1); y3 = Move(y3, minY, maxY, ny0, ny1);
        z0 = Move(z0, minZ, maxZ, nz0, nz1); z1 = Move(z1, minZ, maxZ, nz0, nz1);
        z2 = Move(z2, minZ, maxZ, nz0, nz1); z3 = Move(z3, minZ, maxZ, nz0, nz1);
    }

    /// <summary>
    /// The block texture slot this quad may carry, or 0 for none.
    ///
    /// Level 0 only - `step` is one block there. A coarse section merges a whole
    /// neighbourhood into a single colour, so no one block stands behind the quad for a
    /// texture to belong to, and the colour form stays exactly as it is today.
    ///
    /// Solid land only. Water and thin cover draw translucent and were never the complaint.
    /// </summary>
    /// <summary>
    /// The block texture this quad draws inside the blend band, with the water above it, or 0
    /// for none.
    ///
    /// A textured quad spends word 2 of its packed record on the texture slot INSTEAD of a
    /// colour, and the vertex shader recovers the colour from the block table by that slot -
    /// so a darkened colour written there would be read as an index and discarded. That was
    /// reported in play (2026-09-04) as depth shading that worked beyond the L0/L1 threshold
    /// and nowhere inside it, and from then until 0.5.3-dev.62 a submerged quad gave its slot
    /// up. The cost showed once the band matched vanilla: every lakebed and sea floor inside
    /// the band drew one flat colour where the game draws it textured (owner, 2026-11-22).
    ///
    /// So the depth now rides in the spare bits above the slot (a slot is twelve bits of the
    /// twenty-four), as the darkening the colour form would have baked in, and the vertex stage
    /// applies it after the table lookup. Quads in open air carry zero there and are unchanged.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static int TextureSlotFor(SectionSnapshot self, int pid, int step, bool emitTextureSlots,
        int submerged, float[]? absorption)
    {
        if (!emitTextureSlots || step != 1 || IsTranslucent(self.PaletteFlags[pid])
            || (uint)pid >= (uint)self.PaletteTextureSlots.Length)
            return 0;
        int slot = self.PaletteTextureSlots[pid];
        return slot <= 0 ? 0
            : slot | SubmergedShade(submerged, absorption) << LodPackedQuadFormat.DepthShadeShift;
    }

    /// <summary>
    /// <see cref="SubmergedColor"/>'s factor as the byte a textured quad carries: 0 is no
    /// darkening, 255 is black. Rounded the way the colour form rounds each channel.
    /// </summary>
    internal static int SubmergedShade(int depth, float[]? absorption)
    {
        if (depth <= 0 || absorption == null || absorption.Length == 0) return 0;
        float factor = absorption[Math.Min(depth, absorption.Length - 1)];
        if (factor >= 0.999f) return 0;
        return Math.Clamp((int)((1f - factor) * 255f + 0.5f), 0, LodPackedQuadFormat.MaximumDepthShade);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static void AddVert(Buffers buf, int color, byte alpha, int textureSlot,
        float x, float y, float z)
    {
        if (y < buf.MinY) buf.MinY = y;
        if (y > buf.MaxY) buf.MaxY = y;
        buf.Xyz.Add(x);
        buf.Xyz.Add(y);
        buf.Xyz.Add(z);

        // Packed terrain can use the fourth material band directly because its texture
        // identity has a dedicated geometry bit. The retired expanded comparison stream
        // already uses that band as its texture marker, so give it a safe snow-coloured,
        // untextured fallback rather than letting it decode RGB as a bogus table index.
        if (alpha >= SnowBase)
        {
            color = SnowColor;
            alpha = LodTintRegistry.SlotNone;
            textureSlot = 0;
        }
        // The retired expanded stream has no room for the water's darkening beside a slot, so a
        // submerged face keeps the darkened colour it was handed there, as every build before
        // 0.5.3-dev.63 drew it.
        if ((textureSlot >> LodPackedQuadFormat.DepthShadeShift) != 0) textureSlot = 0;
        if (textureSlot > 0 && alpha < SnowBase)
        {
            // TextureSlotFor admits only opaque L0 faces, whose alpha is 0..63.
            // 192..255 can therefore mark the alternate RGB payload without losing
            // any material band or tint information.
            if (alpha >= WaterBase || textureSlot > LodPackedQuadFormat.MaximumTextureSlot)
                throw new InvalidOperationException("legacy texture payload is out of range");
            buf.Rgba.Add((byte)(textureSlot & 0xFF));
            buf.Rgba.Add((byte)((textureSlot >> 8) & 0xFF));
            buf.Rgba.Add((byte)((textureSlot >> 16) & 0xFF));
            buf.Rgba.Add((byte)(LegacyTextureBase + alpha));
        }
        else
        {
            buf.Rgba.Add((byte)(color & 0xFF));
            buf.Rgba.Add((byte)((color >> 8) & 0xFF));
            buf.Rgba.Add((byte)((color >> 16) & 0xFF));
            buf.Rgba.Add(alpha);
        }
    }
}
