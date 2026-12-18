namespace VintageHorizons.Checks;

/// <summary>
/// A slab at the waterline (LodWetSlab, owner's shots 2026-12-03): the game fills the slab's
/// empty top half with the water's surface, and the cache used to keep the water and lose the
/// slab. Capture now keeps the slab, marked with its liquid; these pin what the mesher, merges,
/// parents and storage make of that mark.
/// </summary>
public static class WetSlabChecks
{
    // Palette order of Shore(): block ids 1 packed, 3 water, 5 slab, 7 salt water, 9 vine, 11 crop.
    const int Packed = 0, Water = 1, Slab = 2, WetSlab = 3, SaltWater = 4, Vine = 5, Crop = 6;
    const int PackedId = 1, WaterId = 3, SlabId = 5, SaltId = 7, VineId = 9, CropId = 11;
    const string WetVariant = LodWetSlab.Prefix + "game:water-still-7";

    public static void Run(Check c)
    {
        SnapshotFindsItsOwnLiquid(c);
        ShoreFaces(c);
        OverDeeperWater(c);
        StackedInWater(c);
        AtASectionEdge(c);
        HalfBlocksOff(c);
        UnderAPlantOrBlock(c);
        ParentsVoteItWater(c);
        MergeKeepsTheLiquid(c);
        StorageKeepsBoth(c);
        LiquidUnknown(c);
        LoweredWaterSurface(c);
    }

    static readonly IReadOnlyDictionary<string, int> Liquids = LodWetSlab.LiquidIds(Variants());

    static string?[] Variants()
    {
        var variants = new string?[SaltId + 1];
        variants[WaterId] = WetVariant;
        variants[SaltId] = LodWetSlab.Prefix + "game:saltwater-still-7";
        return variants;
    }

    static SectionSnapshot Snap(LodSection s, bool known = true) =>
        SectionSnapshot.Of(s, wetLiquids: known ? Liquids : null,
            crossedShapes: id => id == VineId ? LodBlockPolicy.CrossedShapeVineNorth : (byte)0);

    static LodSection Shore(params (int X, int Z, ulong[] Runs)[] columns)
    {
        var s = new LodSection();
        s.FindOrAddPaletteEntry(blockId: PackedId, color: 0x00A9988A, flags: 0);
        s.FindOrAddPaletteEntry(blockId: WaterId, color: 0x00804020, flags: LodPaletteEntry.FlagWater);
        s.FindOrAddPaletteEntry(blockId: SlabId, color: 0x00A99881, flags: LodPaletteEntry.FlagHalf);
        s.FindOrAddPaletteEntry(blockId: SlabId, color: 0x00A99881, flags: LodPaletteEntry.FlagHalf,
            variant: WetVariant);
        s.FindOrAddPaletteEntry(blockId: SaltId, color: 0x00704030, flags: LodPaletteEntry.FlagWater);
        s.FindOrAddPaletteEntry(blockId: VineId, color: 0x00336633,
            flags: LodPaletteEntry.FlagCrossed | LodPaletteEntry.FlagCutout);
        s.FindOrAddPaletteEntry(blockId: CropId, color: 0x00557733, flags: LodPaletteEntry.FlagCutout);
        foreach (var (x, z, runs) in columns) s.SetColumn(LodSection.ColumnIndex(x, z), runs);
        return s;
    }

    static ulong[] WetCell() => new[] { LodSection.PackRun(WetSlab, 101, 100), LodSection.PackRun(Packed, 100, 0) };
    static ulong[] DryCell() => new[] { LodSection.PackRun(Slab, 101, 100), LodSection.PackRun(Packed, 100, 0) };
    static ulong[] Deeper() => new[] { LodSection.PackRun(Water, 101, 99), LodSection.PackRun(Packed, 99, 0) };
    static ulong[] Land() => new[] { LodSection.PackRun(Packed, 101, 0) };
    static ulong[] Low() => new[] { LodSection.PackRun(Packed, 99, 0) };

    static MeshResult Mesh(LodSection s, int halfLevels = 1, SectionSnapshot? west = null, bool known = true,
        int caveReach = 0) =>
        LodMesher.BuildMesh(new MeshJob
        {
            CaveCullReach = caveReach,
            Key = LodWorld.SectionKey(0, 0, 0),
            Self = Snap(s, known),
            Neighbors = new SectionSnapshot?[] { west, null, null, null },
            HalfBlockLevels = halfLevels,
            SurfaceHalfBlocksOnly = true,
        });

    static void SnapshotFindsItsOwnLiquid(Check c)
    {
        SectionSnapshot snap = Snap(Shore());
        c.Eq(Water, snap.WetWater(WetSlab), "a wet slab's snapshot names its own liquid's entry, not the salt water beside it");
        c.Eq(-1, snap.WetWater(Slab), "a dry slab names none");
        c.Eq(-1, snap.WetWater(Water), "nor does the water");
        c.Eq(0, Snap(new LodSection()).PaletteWetWater.Length,
            "a section with no shore carries no array");
    }

    /// <summary>
    /// The shore: a wet slab at (10,10) between dry land (9,10), deeper water (11,10), a dry slab
    /// (10,11), and low ground (10,9) below the waterline.
    /// </summary>
    static void ShoreFaces(Check c)
    {
        LodSection s = Shore((10, 10, WetCell()), (9, 10, Land()), (11, 10, Deeper()), (10, 11, DryCell()),
            (10, 9, Low()));
        MeshResult m = Mesh(s);
        c.Eq(1, OpaqueTopsOver(m, 10, 10, 100.5f), "the wet slab is drawn half a block tall");
        c.Eq(1, WaterTopsOver(m, 10, 10, 101f), "its water's surface stands at the cell's top");
        c.Eq(0, OpaqueTopsOver(m, 10, 10, 101f), "and no ground stands there");
        c.Eq(0, WaterWallsOverlapping(m, 0, 11f, 10f, 100.5f, 101f),
            "no water sheet between it and the water beside it, from either side");
        c.True(OpaqueWallsOverlapping(m, 0, 11f, 10f, 99f, 100.5f) > 0,
            "its step down to the deeper floor still shows under the water");
        c.Eq(0, WaterWallsOverlapping(m, 0, 10f, 10f, 100f, 101f), "beside land as tall as the water, no water wall");
        c.Eq(1, WaterWallsCovering(m, 2, 11f, 10f, 100.5f, 101f),
            "beside a dry slab its water walls the slab's open half");
        c.Eq(1, WaterWallsCovering(m, 2, 10f, 10f, 100.5f, 101f),
            "and over low ground its water walls the top half down to the slab");
        c.Eq(1, WaterTopsOver(m, 11, 10, 101f), "the deeper water's own surface is unchanged");

        // Shadow heights stand at the water, as they did when the cache held the cell as water.
        // A lone column, so no taller neighbour sets the cell's height.
        m = Mesh(Shore((20, 20, WetCell())));
        MeshResult before = Mesh(Shore((20, 20, new[] { LodSection.PackRun(Water, 101, 100), LodSection.PackRun(Packed, 100, 0) })));
        MeshResult dry = Mesh(Shore((20, 20, DryCell())));
        c.False(dry.FineShadowTops!.SequenceEqual(before.FineShadowTops!),
            "the lone-column fixture tells a slab's height from the water's");
        c.True(m.FineShadowTops is { Length: > 0 } && m.ShadowTops is { Length: > 0 },
            "the shore fixture reports shadow heights");
        c.True(m.FineShadowTops!.SequenceEqual(before.FineShadowTops ?? Array.Empty<ushort>())
                && m.ShadowTops!.SequenceEqual(before.ShadowTops ?? Array.Empty<ushort>()),
            "a wet slab's shadow height is its water's, unchanged from the cell held as water");
    }

    /// <summary>A waterline slab over deeper water: one surface, at the top, none under the slab.</summary>
    static void OverDeeperWater(Check c)
    {
        ulong[] overDeep = { LodSection.PackRun(WetSlab, 101, 100), LodSection.PackRun(Water, 100, 97),
            LodSection.PackRun(Packed, 97, 0) };
        MeshResult m = Mesh(Shore((30, 30, overDeep)));
        c.Eq(1, WaterTopsOver(m, 30, 30, 101f), "the water's surface stands at the slab cell's top");
        c.Eq(0, WaterTopsOver(m, 30, 30, 100f), "and none inside the water under the slab");
    }

    /// <summary>
    /// Two slabs stacked in water (capture marks only the upper wet): the lower keeps its half-block
    /// top under the half block of water between them, beside deeper water and beside low ground.
    /// </summary>
    static void StackedInWater(Check c)
    {
        ulong[] stacked = { LodSection.PackRun(WetSlab, 101, 100), LodSection.PackRun(Slab, 100, 99),
            LodSection.PackRun(Packed, 99, 0) };
        ulong[] deep = { LodSection.PackRun(Water, 101, 98), LodSection.PackRun(Packed, 98, 0) };
        ulong[] low = { LodSection.PackRun(Packed, 98, 0) };
        MeshResult m = Mesh(Shore((40, 40, stacked), (41, 40, deep), (39, 40, low)));
        c.Eq(1, OpaqueTopsOver(m, 40, 40, 99.5f), "the lower slab keeps its half-block top");
        c.Eq(0, OpaqueWallsOverlapping(m, 0, 41f, 40f, 99.5f, 100f), "no ground walls the water between the slabs");
        c.Eq(0, WaterWallsOverlapping(m, 0, 41f, 40f, 99.5f, 100f), "nor any water sheet beside deeper water");
        c.True(WaterWallsOverlapping(m, 0, 40f, 40f, 99.5f, 100f) > 0, "over low ground the water between them is walled");
    }

    /// <summary>The same coverage across a section edge: water to the west, the wet slab at x = 0.</summary>
    static void AtASectionEdge(Check c)
    {
        LodSection self = Shore((0, 10, WetCell()));
        LodSection west = Shore((63, 10, Deeper()));
        MeshResult m = Mesh(self, west: Snap(west));
        c.Eq(0, WaterWallsOverlapping(m, 0, 0f, 10f, 100.5f, 101f),
            "the wet slab's water meets water across a section edge with no sheet");

        LodSection wetWest = Shore((63, 10, WetCell()));
        MeshResult beside = Mesh(Shore((0, 10, Deeper())), west: Snap(wetWest));
        c.Eq(0, WaterWallsOverlapping(beside, 0, 0f, 10f, 100.5f, 101f),
            "water beside a wet slab in the next section builds no sheet either");
    }

    /// <summary>Where half blocks are not drawn, the cell is its water, whole, as the cache held it.</summary>
    static void HalfBlocksOff(Check c)
    {
        LodSection s = Shore((10, 10, WetCell()), (11, 10, Deeper()), (9, 10, Land()));
        MeshResult m = Mesh(s, halfLevels: 0);
        c.Eq(1, WaterTopsOver(m, 10, 10, 101f), "the wet cell is drawn as water");
        c.Eq(0, OpaqueTopsOver(m, 10, 10, 101f), "not as dry ground at the water's height");
        c.Eq(1, OpaqueTopsOver(m, 10, 10, 100f), "the floor shows under it, as before");
        c.Eq(0, WaterWallsOverlapping(m, 0, 11f, 10f, 99f, 101f), "and it joins the water beside it");

        // A shore of wet slabs and water merges into one surface, as all water does (Sol, round 6).
        var board = new List<(int, int, ulong[])>();
        var plain = new List<(int, int, ulong[])>();
        for (int x = 0; x < LodSection.GridSize; x++)
            for (int z = 0; z < LodSection.GridSize; z++)
            {
                board.Add((x, z, (x + z) % 2 == 0 ? WetCell() : new[] { LodSection.PackRun(Water, 101, 100), LodSection.PackRun(Packed, 100, 0) }));
                plain.Add((x, z, new[] { LodSection.PackRun(Water, 101, 100), LodSection.PackRun(Packed, 100, 0) }));
            }
        MeshResult checker = Mesh(Shore(board.ToArray()), halfLevels: 0);
        MeshResult water = Mesh(Shore(plain.ToArray()), halfLevels: 0);
        c.True(water.WaterVertexCount > 0, "the all-water board draws a surface");
        c.Eq(water.WaterVertexCount, checker.WaterVertexCount,
            "a checkerboard of wet slabs and water draws as few water faces as all water");

        // A row over deeper water, open on both sides: its walls merge too (Sol, round 7).
        ulong[] deepWater = { LodSection.PackRun(Water, 101, 97), LodSection.PackRun(Packed, 97, 0) };
        ulong[] wetOverDeep = { LodSection.PackRun(WetSlab, 101, 100), LodSection.PackRun(Water, 100, 97),
            LodSection.PackRun(Packed, 97, 0) };
        var row = new List<(int, int, ulong[])>();
        var plainRow = new List<(int, int, ulong[])>();
        for (int x = 0; x < LodSection.GridSize; x++)
        {
            row.Add((x, 10, x % 2 == 0 ? deepWater : wetOverDeep));
            plainRow.Add((x, 10, deepWater));
        }
        foreach (int reach in new[] { 0, LodCaveCull.DefaultReach })
        {
            MeshResult mixed = Mesh(Shore(row.ToArray()), halfLevels: 0, caveReach: reach);
            MeshResult allWater = Mesh(Shore(plainRow.ToArray()), halfLevels: 0, caveReach: reach);
            string how = reach == 0 ? "" : ", with cave culling";
            c.True(allWater.WaterVertexCount > 0, "the all-water row draws water" + how);
            c.Eq(allWater.WaterVertexCount, mixed.WaterVertexCount,
                "a row of wet slabs over deeper water draws as few water faces as plain deep water" + how);
            c.Eq(allWater.VertexCount, mixed.VertexCount, "and the same ground under it" + how);
        }
    }

    /// <summary>A wet slab under a block is not a surface slab: drawn whole, with no water over it.</summary>
    static void UnderAPlantOrBlock(Check c)
    {
        ulong[] capped = { LodSection.PackRun(Packed, 102, 101), LodSection.PackRun(WetSlab, 101, 100),
            LodSection.PackRun(Packed, 100, 0) };
        MeshResult m = Mesh(Shore((10, 10, capped)));
        c.Eq(0, WaterTopsOver(m, 10, 10, 101f), "no water surface inside the ground");

        // Under a bridge, with air between: still the water's surface (Sol, round 3). And with a
        // vine hanging from the bridge to the water, or a see-through crop on the slab: not a lid
        // (Sol, rounds 5 and 6).
        ulong[] bridged = { LodSection.PackRun(Packed, 106, 105), LodSection.PackRun(WetSlab, 101, 100),
            LodSection.PackRun(Packed, 100, 0) };
        ulong[] vined = { LodSection.PackRun(Packed, 106, 105), LodSection.PackRun(Vine, 105, 101),
            LodSection.PackRun(WetSlab, 101, 100), LodSection.PackRun(Packed, 100, 0) };
        ulong[] cropped = { LodSection.PackRun(Crop, 102, 101), LodSection.PackRun(WetSlab, 101, 100),
            LodSection.PackRun(Packed, 100, 0) };
        foreach ((ulong[] column, string what) in new[] { (bridged, "a bridge"), (vined, "a vine"), (cropped, "a crop") })
        {
            foreach (int reach in new[] { 0, LodCaveCull.DefaultReach })
            {
                MeshResult under = Mesh(Shore((10, 10, column), (11, 10, Deeper())), caveReach: reach);
                string how = $" (under {what}{(reach == 0 ? "" : ", with cave culling")})";
                c.Eq(1, WaterTopsOver(under, 10, 10, 101f), "the slab keeps its water" + how);
                c.Eq(1, OpaqueTopsOver(under, 10, 10, 100.5f), "and its half-block top" + how);
                c.Eq(0, OpaqueTopsOver(under, 10, 10, 101f), "with no dry ground at the water's height" + how);
            }
        }
    }

    static void ParentsVoteItWater(Check c)
    {
        var child = Shore();
        for (int x = 0; x < 2; x++)
            for (int z = 0; z < 2; z++)
                child.SetColumn(LodSection.ColumnIndex(x, z), WetCell());
        var parent = new LodSection();
        LodMip.DownsampleIntoParent(child, parent, 0, 0, Liquids);
        ReadOnlySpan<ulong> runs = parent.ColumnRuns(0);
        c.True(runs.Length > 0 && parent.Palette[LodSection.RunPaletteId(runs[0])].BlockId == WaterId,
            "a parent takes a shore of wet slabs as its water");
        c.False(parent.Palette.Any(e => LodWetSlab.IsWet(e.Variant)), "and holds no wet slab");
    }

    static void MergeKeepsTheLiquid(Check c)
    {
        LodSection source = Shore((10, 10, WetCell()));
        var into = new LodSection();
        into.FindOrAddPaletteEntry(blockId: SaltId, color: 0x00704030, flags: LodPaletteEntry.FlagWater);
        into.MergeFrom(source, LodMergeMode.FillMissing);
        c.True(into.Palette.Any(e => e.BlockId == WaterId && e.Variant == null),
            "a merge brings the wet slab's liquid though no run of it came along");
        SectionSnapshot snap = Snap(into);
        int wet = into.Palette.FindIndex(e => LodWetSlab.IsWet(e.Variant));
        c.True(wet >= 0 && snap.WetWater(wet) is int liquid && liquid >= 0 && into.Palette[liquid].BlockId == WaterId,
            "and the slab finds its own liquid, not the salt water already there");
    }

    static void StorageKeepsBoth(Check c)
    {
        LodSection s = Shore((10, 10, WetCell()));
        LodSaveSnapshot snapshot = Fixtures.Snapshot(s);
        snapshot.PaletteVariants = s.Palette.Select(e => e.Variant).ToArray();
        foreach (bool v4 in new[] { false, true })
        {
            byte[] blob = v4 ? LodStore.SerializeV4(snapshot) : LodStore.Serialize(snapshot);
            LodSection? back = new LodStore(null!).DeserializeForeign(blob, null);
            string format = v4 ? "format 4" : "the current format";
            c.True(back != null && back.Palette.Count == s.Palette.Count
                    && back.Palette[WetSlab].Variant == WetVariant
                    && (back.Palette[Water].Flags & LodPaletteEntry.FlagWater) != 0,
                $"{format} keeps the wet slab's mark and its liquid's entry, unused by any run");
        }
    }

    /// <summary>A liquid this world does not know is never swapped for another: the slab is dry.</summary>
    static void LiquidUnknown(Check c)
    {
        LodSection s = Shore((10, 10, WetCell()), (11, 10, Deeper()));
        c.Eq(-1, Snap(s, known: false).WetWater(WetSlab), "an unknown liquid names no entry");
        MeshResult m = Mesh(s, known: false);
        c.Eq(0, WaterTopsOver(m, 10, 10, 101f), "and the slab is drawn dry");
        c.True(WaterWallsOverlapping(m, 0, 11f, 10f, 100.5f, 101f) > 0,
            "the water beside it walls the slab's open half, as beside any dry slab");

        var parent = new LodSection();
        var child = Shore();
        for (int x = 0; x < 2; x++)
            for (int z = 0; z < 2; z++)
                child.SetColumn(LodSection.ColumnIndex(x, z), WetCell());
        LodMip.DownsampleIntoParent(child, parent, 0, 0);
        ReadOnlySpan<ulong> runs = parent.ColumnRuns(0);
        c.True(runs.Length > 0 && LodWetSlab.IsWet(parent.Palette[LodSection.RunPaletteId(runs[0])].Variant)
                && parent.Palette.Any(e => e.BlockId == WaterId && e.Variant == null),
            "a parent made without the liquids keeps the wet slab, its liquid's entry beside it");
    }

    static int OpaqueTopsOver(MeshResult m, int x, int z, float y) => Flats(m.Xyz, m.VertexCount, x, z, y);

    static int WaterTopsOver(MeshResult m, int x, int z, float y) =>
        m.WaterXyz is { } xyz ? Flats(xyz, m.WaterVertexCount, x, z, y) : 0;

    static int Flats(float[] xyz, int vertexCount, int x, int z, float y)
    {
        int found = 0;
        for (int q = 0; q < vertexCount / 4; q++)
        {
            int at = q * 12;
            if (!OnPlane(xyz, at, 1, y) || Normal(xyz, at)[1] <= 0) continue;
            Range(xyz, at, 0, out float x0, out float x1);
            Range(xyz, at, 2, out float z0, out float z1);
            if (x0 <= x + 0.001f && x1 >= x + 0.999f && z0 <= z + 0.001f && z1 >= z + 0.999f) found++;
        }
        return found;
    }

    static int WaterWallsCovering(MeshResult m, int axis, float plane, float along, float low, float high) =>
        m.WaterXyz is { } xyz ? Walls(xyz, m.WaterVertexCount, axis, plane, along, low, high, exact: true) : 0;

    static int WaterWallsOverlapping(MeshResult m, int axis, float plane, float along, float low, float high) =>
        m.WaterXyz is { } xyz ? Walls(xyz, m.WaterVertexCount, axis, plane, along, low, high, exact: false) : 0;

    static int OpaqueWallsOverlapping(MeshResult m, int axis, float plane, float along, float low, float high) =>
        Walls(m.Xyz, m.VertexCount, axis, plane, along, low, high, exact: false);

    static int Walls(float[] xyz, int vertexCount, int axis, float plane, float along, float low, float high, bool exact)
    {
        int other = axis == 0 ? 2 : 0;
        int found = 0;
        for (int q = 0; q < vertexCount / 4; q++)
        {
            int at = q * 12;
            if (!OnPlane(xyz, at, axis, plane)) continue;
            Range(xyz, at, other, out float a0, out float a1);
            Range(xyz, at, 1, out float y0, out float y1);
            if (a0 > along + 0.001f || a1 < along + 0.999f) continue;
            if (exact ? Near(y0, low) && Near(y1, high) : y0 < high - 0.001f && y1 > low + 0.001f) found++;
        }
        return found;
    }

    static bool OnPlane(float[] xyz, int at, int axis, float value)
    {
        for (int corner = 0; corner < 4; corner++)
            if (!Near(xyz[at + corner * 3 + axis], value)) return false;
        return true;
    }

    static void Range(float[] xyz, int at, int axis, out float min, out float max)
    {
        min = float.PositiveInfinity;
        max = float.NegativeInfinity;
        for (int corner = 0; corner < 4; corner++)
        {
            float v = xyz[at + corner * 3 + axis];
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }
    }

    static float[] Normal(float[] xyz, int at)
    {
        float ax = xyz[at + 3] - xyz[at], ay = xyz[at + 4] - xyz[at + 1], az = xyz[at + 5] - xyz[at + 2];
        float bx = xyz[at + 6] - xyz[at], by = xyz[at + 7] - xyz[at + 1], bz = xyz[at + 8] - xyz[at + 2];
        return new[] { ay * bz - az * by, az * bx - ax * bz, ax * by - ay * bx };
    }

    static bool Near(float a, float b) => Math.Abs(a - b) < 0.001f;

    /// <summary>
    /// 0.5.5-dev.33: exposed level-7 liquids sit at vanilla's 7/8 block height (0.875) while
    /// keeping shoreline walls, wet slabs, mixed-height neighbours, terraced water steps,
    /// section boundaries, cave-covered scans and L0 WetAsWater watertight.
    /// </summary>
    static void LoweredWaterSurface(Check c)
    {
        var lowered = new bool[CropId + 1];
        lowered[WaterId] = true;
        // Intentionally mark a non-water block too; SectionSnapshot must require FlagWater.
        lowered[PackedId] = true;

        // 1. Snapshot allocation with ONLY loweredWater passed (every other canopy table null).
        LodSection lone = Shore((10, 10, Deeper()));
        SectionSnapshot onlyLowered = SectionSnapshot.Of(lone, loweredWater: lowered);
        c.True(onlyLowered.IsLoweredWater(Water),
            "PaletteCanopy allocates and stores CanopyLoweredWater when only loweredWater is supplied");
        c.False(onlyLowered.IsLoweredWater(SaltWater),
            "unlisted liquid stays unlowered");
        c.False(onlyLowered.IsLoweredWater(Packed),
            "solid block never receives CanopyLoweredWater even if its block id is set in the table");

        SectionSnapshot SnapLowered(LodSection s) =>
            SectionSnapshot.Of(s, wetLiquids: Liquids,
                crossedShapes: id => id == VineId ? LodBlockPolicy.CrossedShapeVineNorth : (byte)0,
                loweredWater: lowered);

        MeshResult MeshLowered(LodSection s, int halfLevels = 1, SectionSnapshot? west = null, int caveReach = 0) =>
            LodMesher.BuildMesh(new MeshJob
            {
                CaveCullReach = caveReach,
                Key = LodWorld.SectionKey(0, 0, 0),
                Self = SnapLowered(s),
                Neighbors = new SectionSnapshot?[] { west, null, null, null },
                HalfBlockLevels = halfLevels,
                SurfaceHalfBlocksOnly = true,
            });

        // 2. Ordinary level-7 water + shoreline wall + wet slab + dry slab + low ground.
        LodSection shore = Shore((10, 10, WetCell()), (9, 10, Land()), (11, 10, Deeper()),
            (10, 11, DryCell()), (10, 9, Low()));
        MeshResult m = MeshLowered(shore);
        c.Eq(1, OpaqueTopsOver(m, 10, 10, 100.5f), "wet slab solid stays at 0.5");
        c.Eq(1, WaterTopsOver(m, 10, 10, 100.875f), "wet slab level-7 water sits at 7/8 (100.875)");
        c.Eq(0, WaterTopsOver(m, 10, 10, 101f), "wet slab no longer emits an integer 101.0 water top");
        c.Eq(1, WaterTopsOver(m, 11, 10, 100.875f), "ordinary exposed level-7 water sits at 7/8");
        c.Eq(0, WaterWallsOverlapping(m, 0, 11f, 10f, 100.5f, 101f),
            "no water wall between adjacent equal-height lowered wet slab and lowered water");
        c.Eq(1, WaterWallsCovering(m, 2, 11f, 10f, 100.5f, 100.875f),
            "wet slab water wall against dry slab lowers its top to 100.875");
        c.Eq(1, WaterWallsCovering(m, 2, 10f, 10f, 100.5f, 100.875f),
            "wet slab water wall over low ground lowers its top to 100.875");
        c.Eq(1, WaterWallsCovering(m, 0, 12f, 10f, 99f, 100.875f),
            "exposed ordinary water shoreline wall lowers its top from 101 to 100.875");

        // 3. HalfBlockLevels = 0 (WetAsWater on L0) preserves the lowered water bit.
        MeshResult noHalf = MeshLowered(Shore((10, 10, WetCell()), (11, 10, Deeper())), halfLevels: 0);
        c.Eq(1, WaterTopsOver(noHalf, 10, 10, 100.875f),
            "WetAsWater preserves CanopyLoweredWater so L0 with half blocks off stays at 7/8");
        c.Eq(1, WaterTopsOver(noHalf, 11, 10, 100.875f),
            "adjacent ordinary water matches at 7/8");

        // 4. Stacked water (covered lower run) does not lower its covered boundary.
        ulong[] stackedLiquid = { LodSection.PackRun(SaltWater, 102, 101), LodSection.PackRun(Water, 101, 99),
            LodSection.PackRun(Packed, 99, 0) };
        MeshResult stackedM = MeshLowered(Shore((10, 10, stackedLiquid)));
        c.Eq(0, WaterTopsOver(stackedM, 10, 10, 100.875f), "covered lower water emits no exposed 7/8 top");
        c.Eq(1, WaterTopsOver(stackedM, 10, 10, 102f), "unlowered upper salt water stays at 102.0");
        c.Eq(1, WaterWallsCovering(stackedM, 0, 11f, 10f, 99f, 101f),
            "covered lower water wall keeps its exact integer 101.0 top");

        // 5. Equal-height mixed liquid variants (unlowered 101.0 beside lowered 100.875):
        // bridging wall closes [100.875, 101.0] both internally and across a section boundary,
        // under both ordinary and cave-coverage side scanners.
        ulong[] saltCol = { LodSection.PackRun(SaltWater, 101, 99), LodSection.PackRun(Packed, 99, 0) };
        foreach (int caveReach in new[] { 0, 1 })
        {
            MeshResult mixed = MeshLowered(Shore((10, 10, saltCol), (11, 10, Deeper())), caveReach: caveReach);
            c.Eq(1, WaterWallsCovering(mixed, 0, 11f, 10f, 100.875f, 101f),
                $"equal-height mixed liquid closes the 1/8 lip (internal, caveReach={caveReach})");

            SectionSnapshot westLowered = SnapLowered(Shore((63, 10, Deeper())));
            MeshResult edgeMixed = MeshLowered(Shore((0, 10, saltCol)), west: westLowered, caveReach: caveReach);
            c.Eq(1, WaterWallsCovering(edgeMixed, 0, 0f, 10f, 100.875f, 101f),
                $"equal-height mixed liquid closes the 1/8 lip across section edge (caveReach={caveReach})");
        }

        // 6. Terraced 1-block water step (lowered 101.875 beside lowered 100.875):
        // taller water wall extends its bottom down to 100.875 so no 1/8 gap opens at the step.
        ulong[] highWater = { LodSection.PackRun(Water, 102, 99), LodSection.PackRun(Packed, 99, 0) };
        foreach (int caveReach in new[] { 0, 1 })
        {
            MeshResult step = MeshLowered(Shore((10, 10, highWater), (11, 10, Deeper())), caveReach: caveReach);
            c.Eq(1, WaterTopsOver(step, 10, 10, 101.875f),
                $"upper terrace sits at 101.875 (caveReach={caveReach})");
            c.Eq(1, WaterTopsOver(step, 11, 10, 100.875f),
                $"lower terrace sits at 100.875 (caveReach={caveReach})");
            c.Eq(1, WaterWallsCovering(step, 0, 11f, 10f, 100.875f, 101.875f),
                $"terraced step wall spans [100.875, 101.875] with zero gap (internal, caveReach={caveReach})");

            SectionSnapshot westLow = SnapLowered(Shore((63, 10, Deeper())));
            MeshResult edgeStep = MeshLowered(Shore((0, 10, highWater)), west: westLow, caveReach: caveReach);
            c.Eq(1, WaterWallsCovering(edgeStep, 0, 0f, 10f, 100.875f, 101.875f),
                $"terraced step wall spans [100.875, 101.875] across section edge (caveReach={caveReach})");

            // Terraced step beside a lowered wet waterline slab at 100.875.
            MeshResult stepWet = MeshLowered(Shore((10, 10, highWater), (11, 10, WetCell())), caveReach: caveReach);
            c.Eq(1, WaterWallsCovering(stepWet, 0, 11f, 10f, 100.875f, 101.875f),
                $"terraced step wall meets lowered wet slab at 100.875 (caveReach={caveReach})");
        }

        // 7. Shallow terraced water step (upper water [101, 102] over solid bed [0, 101], ending
        // right on the lower water's original integer surface 101): terminal wall extends its
        // bottom down to 100.875 beside both ordinary water and wet slabs, internally and across
        // section edges, under both cave-cull modes.
        ulong[] shallowHighWater = { LodSection.PackRun(Water, 102, 101), LodSection.PackRun(Packed, 101, 0) };
        foreach (int caveReach in new[] { 0, 1 })
        {
            MeshResult shallowOrd = MeshLowered(Shore((10, 10, shallowHighWater), (11, 10, Deeper())), caveReach: caveReach);
            c.Eq(1, WaterWallsCovering(shallowOrd, 0, 11f, 10f, 100.875f, 101.875f),
                $"shallow terrace wall closes [100.875, 101.875] beside ordinary water (internal, caveReach={caveReach})");

            MeshResult shallowWet = MeshLowered(Shore((10, 10, shallowHighWater), (11, 10, WetCell())), caveReach: caveReach);
            c.Eq(1, WaterWallsCovering(shallowWet, 0, 11f, 10f, 100.875f, 101.875f),
                $"shallow terrace wall closes [100.875, 101.875] beside wet slab (internal, caveReach={caveReach})");

            SectionSnapshot westOrd = SnapLowered(Shore((63, 10, Deeper())));
            MeshResult edgeShallowOrd = MeshLowered(Shore((0, 10, shallowHighWater)), west: westOrd, caveReach: caveReach);
            c.Eq(1, WaterWallsCovering(edgeShallowOrd, 0, 0f, 10f, 100.875f, 101.875f),
                $"shallow terrace wall closes [100.875, 101.875] beside ordinary water across section edge (caveReach={caveReach})");

            SectionSnapshot westWet = SnapLowered(Shore((63, 10, WetCell())));
            MeshResult edgeShallowWet = MeshLowered(Shore((0, 10, shallowHighWater)), west: westWet, caveReach: caveReach);
            c.Eq(1, WaterWallsCovering(edgeShallowWet, 0, 0f, 10f, 100.875f, 101.875f),
                $"shallow terrace wall closes [100.875, 101.875] beside wet slab across section edge (caveReach={caveReach})");

            // Stacked liquid directly above another liquid run must NOT emit a duplicate bridging lip
            // on the upper run when the lower liquid run already spans the boundary.
            MeshResult stackedBesideLow = MeshLowered(Shore((10, 10, stackedLiquid), (11, 10, Deeper())), caveReach: caveReach);
            c.Eq(1, WaterWallsCovering(stackedBesideLow, 0, 11f, 10f, 101f, 102f),
                $"stacked upper liquid keeps exact [101, 102] without overlapping the lower liquid run (caveReach={caveReach})");
        }
    }
}
