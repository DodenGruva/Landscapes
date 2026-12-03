namespace VintageHorizons.Checks;

/// <summary>
/// Glacier ice covers nothing on a 32-block vanilla chunk plane (LodMesher.SeeThroughAtSeam).
///
/// Vanilla draws glacier ice see-through and hides cached terrain chunk by chunk, so at its
/// edge the eye looked through vanilla's ice into the next, cached chunk below its surface -
/// the hollow inside of solid cached ground - and saw far terrain or sky (owner's clip,
/// 2026-12-02). The cached cell beside the ice now keeps its face on the plane. These pin
/// where those faces appear, which way they face in both output streams, and that nothing
/// else moves: not water, not coarser levels, not ground coverage or shadow heights.
/// </summary>
public static class GlacierSeamChecks
{
    const int Packed = 0, Glacier = 1, Water = 2, GlacierSlab = 3, Slab = 4, Grass = 5;

    public static void Run(Check c)
    {
        WallsOnEveryAxis(c);
        WallsOnlyOnThePlane(c);
        WallAcrossASectionEdge(c);
        WallThroughCaveCoverage(c);
        CaveFillIsNotIce(c);
        LidUnderIceOnAYPlane(c);
        LidsInsideIceCrossingAYPlane(c);
        FloorOverIceOnAYPlane(c);
        SnowCoveredSlab(c);
        WaterAndCoarseLevelsUnchanged(c);
        CoverageAndShadowsUnchanged(c);
        SlabTopsOnThePlane(c);
        SlabTopAtASectionEdge(c);
        SlabTopThroughCaveCoverage(c);
        FloorOverASlabOnAYPlane(c);
        SlabUnderAFilledPocket(c);
        FilledPocketUnderWaterOrSnow(c);
        FloorOverASlabUnderAFilledPocket(c);
        VineColouredFill(c);
        LeafPlaneColouredFill(c);
        PocketWithNothingToCarry(c);
        SlabUnderWater(c);
    }

    /// <summary>
    /// A slab on the sea floor (captured since dev.25) is drawn half a block tall under its
    /// water, and vanilla fills its empty top half with the water. The water beside it builds
    /// no sheet of surface over that half, off a chunk plane and on one; the slab still shows
    /// its half-block step to the deeper floor beside it.
    /// </summary>
    static void SlabUnderWater(Check c)
    {
        ulong[] onSlab = { LodSection.PackRun(Water, 104, 101), LodSection.PackRun(Slab, 101, 100),
            LodSection.PackRun(Packed, 100, 0) };
        ulong[] deeper = { LodSection.PackRun(Water, 104, 100), LodSection.PackRun(Packed, 100, 0) };
        LodSection s = Section((10, 10, onSlab), (11, 10, deeper), (31, 20, onSlab), (32, 20, deeper));
        MeshResult m = Mesh(s, seeThrough: false);
        c.Eq(2, TopsAt(m, 100.5f), "both slabs are drawn half a block tall under the water");
        c.Eq(0, WaterWallsOverlapping(m, 0, 11f, 10f, 100.5f, 101f), "no water sheet over the slab's top half");
        c.Eq(0, WaterWallsOverlapping(m, 0, 32f, 20f, 100.5f, 101f), "nor on a chunk plane");
        c.True(WallsOverlapping(m, 0, 11f, 10f, 100f, 100.5f) > 0, "the slab's step to the deeper floor stays");

        ulong[] dry = { LodSection.PackRun(Slab, 101, 100), LodSection.PackRun(Packed, 100, 0) };
        MeshResult dryBeside = Mesh(Section((10, 10, dry), (11, 10, deeper)), seeThrough: false);
        c.True(WaterWallsOverlapping(dryBeside, 0, 11f, 10f, 100.5f, 101f) > 0,
            "water beside a dry slab still walls the slab's open half");

        // Its own water reaches down to the slab's top where nothing covers it: beside bare ground
        // below the water (a cliff edge, a section not yet captured), and beside a dry slab over
        // its open half. Beside ground as tall as the water, nothing shows.
        ulong[] low = { LodSection.PackRun(Packed, 100, 0) };
        ulong[] tall = { LodSection.PackRun(Packed, 105, 0) };
        MeshResult exposed = Mesh(Section((10, 10, onSlab), (11, 10, low), (10, 20, onSlab), (11, 20, dry),
            (10, 30, onSlab), (11, 30, tall)), seeThrough: false);
        c.Eq(1, WaterWallsCovering(exposed, 0, 11f, 10f, 100.5f, 104f), "water on a slab walls down to the slab's top over bare ground");
        c.Eq(1, WaterWallsCovering(exposed, 0, 11f, 20f, 100.5f, 104f), "and beside a dry slab over its open half");
        c.Eq(0, WaterWallsOverlapping(exposed, 0, 11f, 30f, 100f, 105f), "beside tall ground it is covered");

        // At a section edge, where the wall is walked through cave culling's boundary coverage.
        SectionSnapshot self = Flooded(raised: (0, 20));
        SectionSnapshot?[] neighbours = Around(Flooded());
        neighbours[0] = Flooded(slabs: new[] { (63, 10), (63, 20) });
        c.True(LodCaveCull.Prepare(self, neighbours, 0, LodCaveCull.DefaultReach).HasBoundaryCoverage,
            "the edge fixture walls through boundary coverage");
        MeshResult edge = MeshSnap(self, neighbours, LodCaveCull.DefaultReach, halfLevels: 1, surfaceOnly: true);
        c.Eq(0, WaterWallsOverlapping(edge, 0, 0f, 10f, 100.5f, 101f), "at a section edge no water sheet either");
        c.Eq(1, WallsCovering(edge, 0, 0f, 20f, 100.5f, 102f, -1),
            "and the raised floor beside the slab still walls down to its half-block top");
    }

    /// <summary>
    /// Water 100-104 on packed ground everywhere; slab columns hold water 101-104 over a slab at
    /// 100; a raised column has packed ground to 102 under its water. Palette: 0 packed, 1 slab,
    /// 2 water.
    /// </summary>
    static SectionSnapshot Flooded((int X, int Z)[]? slabs = null, (int X, int Z)? raised = null)
    {
        int grid = LodSection.GridSize;
        var runs = new List<ulong>();
        var starts = new int[grid * grid + 1];
        var slabColumns = new HashSet<int>((slabs ?? Array.Empty<(int, int)>()).Select(p => LodSection.ColumnIndex(p.Item1, p.Item2)));
        int high = raised is { } r ? LodSection.ColumnIndex(r.X, r.Z) : -1;
        for (int col = 0; col < grid * grid; col++)
        {
            starts[col] = runs.Count;
            if (col == high)
            {
                runs.Add(LodSection.PackRun(2, 104, 102));
                runs.Add(LodSection.PackRun(0, 102, 0));
            }
            else if (slabColumns.Contains(col))
            {
                runs.Add(LodSection.PackRun(2, 104, 101));
                runs.Add(LodSection.PackRun(1, 101, 100));
                runs.Add(LodSection.PackRun(0, 100, 0));
            }
            else
            {
                runs.Add(LodSection.PackRun(2, 104, 100));
                runs.Add(LodSection.PackRun(0, 100, 0));
            }
        }
        starts[grid * grid] = runs.Count;
        return new SectionSnapshot
        {
            Runs = runs.ToArray(),
            ColumnStart = starts,
            Captured = Enumerable.Repeat(true, grid * grid).ToArray(),
            PaletteColors = new[] { 0x00A9988A, 0x00A99881, 0x00804020 },
            PaletteFlags = new byte[] { 0, LodPaletteEntry.FlagHalf, LodPaletteEntry.FlagWater },
            PaletteTintSlots = new byte[] { 0, 0, 0 },
            PaletteTextureSlots = new ushort[] { 0, 0, 0 },
        };
    }

    static int WaterWallsCovering(MeshResult m, int axis, float plane, float along, float low, float high)
    {
        if (m.WaterXyz is not { } xyz) return 0;
        int other = axis == 0 ? 2 : 0;
        int found = 0;
        for (int q = 0; q < m.WaterVertexCount / 4; q++)
        {
            int at = q * 12;
            if (!OnPlane(xyz, at, axis, plane)) continue;
            Range(xyz, at, other, out float a0, out float a1);
            Range(xyz, at, 1, out float y0, out float y1);
            if (a0 <= along + 0.001f && a1 >= along + 0.999f && Near(y0, low) && Near(y1, high)) found++;
        }
        return found;
    }

    static int WaterWallsOverlapping(MeshResult m, int axis, float plane, float along, float low, float high)
    {
        if (m.WaterXyz is not { } xyz) return 0;
        int other = axis == 0 ? 2 : 0;
        int found = 0;
        for (int q = 0; q < m.WaterVertexCount / 4; q++)
        {
            int at = q * 12;
            if (!OnPlane(xyz, at, axis, plane)) continue;
            Range(xyz, at, other, out float a0, out float a1);
            Range(xyz, at, 1, out float y0, out float y1);
            if (a0 <= along + 0.001f && a1 >= along + 0.999f && y0 < high - 0.001f && y1 > low + 0.001f) found++;
        }
        return found;
    }

    /// <summary>
    /// Sol's round-4 case: leaves drawn as crossed planes (no cutout flag) cap the pocket. The
    /// fill takes their palette and is drawn as planes, so like the vine it covers nothing.
    /// </summary>
    static void LeafPlaneColouredFill(Check c)
    {
        SectionSnapshot ground = SlabPocket(pocket: null, higher: null, capFlags: LodPaletteEntry.FlagCrossed, groundTop: 43);
        SectionSnapshot inside = SlabPocket(pocket: (31, 10), higher: (32, 10), capFlags: LodPaletteEntry.FlagCrossed, groundTop: 43);
        SectionSnapshot?[] around = Around(ground);
        c.True(LodCaveCull.Prepare(inside, around, 0, LodCaveCull.DefaultReach).Fills(31, 10, 42),
            "the pocket under the leaf planes is filled");
        c.Eq(1, WallsCovering(MeshSnap(inside, around, LodCaveCull.DefaultReach), 0, 32f, 10f, 40.5f, 45f, -1),
            "inside: the wall stands over the leaf-coloured fill");

        SectionSnapshot edgeSelf = SlabPocket(pocket: null, higher: (0, 10), capFlags: LodPaletteEntry.FlagCrossed, groundTop: 43);
        SectionSnapshot?[] withPocket = Around(ground);
        withPocket[0] = SlabPocket(pocket: (63, 10), higher: null, capFlags: LodPaletteEntry.FlagCrossed, groundTop: 43);
        c.Eq(1, WallsCovering(MeshSnap(edgeSelf, withPocket, LodCaveCull.DefaultReach), 0, 0f, 10f, 40.5f, 45f, -1),
            "and at the section edge");
    }

    /// <summary>
    /// Sol's round-4 case: a neighbour column of nothing but thin cover, grass at 44 over grass
    /// at 40, with a sealed pocket between. Cave culling has no material to carry and leaves
    /// the pocket empty, so it covers nothing and the wall beside it stands.
    /// </summary>
    static void PocketWithNothingToCarry(Check c)
    {
        SectionSnapshot ground = SlabPocket(pocket: null, higher: null);
        SectionSnapshot edgeSelf = SlabPocket(pocket: null, higher: (0, 10));
        SectionSnapshot?[] withPocket = Around(ground);
        withPocket[0] = SlabPocket(pocket: (63, 10), higher: null, slabFlags: LodPaletteEntry.FlagThin, floor: false);
        LodCaveCull.Prepared prepared = LodCaveCull.Prepare(edgeSelf, withPocket, 0, LodCaveCull.DefaultReach);
        c.True(prepared.HasBoundaryCoverage && prepared.Fills(-1, 10, 42), "the neighbour's pocket is dark");
        c.True(WallsOverlapping(MeshSnap(edgeSelf, withPocket, LodCaveCull.DefaultReach), 0, 0f, 10f, 41f, 44f) > 0,
            "the wall beside the empty pocket stands");
    }

    /// <summary>
    /// Sol's round-3 case: a vine at 43 caps the pocket over the slab, so cave culling fills
    /// 41-42 with the vine's palette and the mesh draws that fill as a vine, which covers
    /// nothing. The higher column keeps its wall over the fill, inside a section and at its edge.
    /// (SlabUnderAFilledPocket is the control: rock-coloured fill covers.)
    /// </summary>
    static void VineColouredFill(Check c)
    {
        SectionSnapshot ground = SlabPocket(pocket: null, higher: null, capFlags: LodPaletteEntry.FlagCutout, groundTop: 43);
        SectionSnapshot inside = SlabPocket(pocket: (31, 10), higher: (32, 10), capFlags: LodPaletteEntry.FlagCutout, groundTop: 43);
        SectionSnapshot?[] around = Around(ground);
        c.True(LodCaveCull.Prepare(inside, around, 0, LodCaveCull.DefaultReach).Fills(31, 10, 42),
            "the pocket under the vine is filled");
        MeshResult m = MeshSnap(inside, around, LodCaveCull.DefaultReach);
        c.Eq(1, WallsCovering(m, 0, 32f, 10f, 40.5f, 45f, -1), "inside: the wall stands over the vine-coloured fill and the vine");

        SectionSnapshot edgeSelf = SlabPocket(pocket: null, higher: (0, 10), capFlags: LodPaletteEntry.FlagCutout, groundTop: 43);
        SectionSnapshot?[] withPocket = Around(ground);
        withPocket[0] = SlabPocket(pocket: (63, 10), higher: null, capFlags: LodPaletteEntry.FlagCutout, groundTop: 43);
        MeshResult edge = MeshSnap(edgeSelf, withPocket, LodCaveCull.DefaultReach);
        c.Eq(1, WallsCovering(edge, 0, 0f, 10f, 40.5f, 45f, -1), "and at the section edge");
    }

    /// <summary>
    /// Sol's round-2 case: the pocket over the slab capped by water or a snow layer, so with
    /// surface slabs only the merged slab-and-fill run counts as a surface slab. The fill is rock
    /// standing in for dark air and is drawn whole, to y = 44, where the walk beside it already
    /// counts it; drawn half, it left a half-block gap under the higher column's wall.
    /// </summary>
    static void FilledPocketUnderWaterOrSnow(Check c)
    {
        foreach (var (name, flags) in new[] { ("water", LodPaletteEntry.FlagWater), ("snow", LodPaletteEntry.FlagSnowLayer) })
        {
            SectionSnapshot ground = SlabPocket(pocket: null, higher: null, capFlags: flags);
            SectionSnapshot onPlane = SlabPocket(pocket: (31, 10), higher: (32, 10), capFlags: flags);
            SectionSnapshot?[] around = Around(ground);
            c.True(LodCaveCull.Prepare(onPlane, around, 0, LodCaveCull.DefaultReach).Fills(31, 10, 43),
                $"{name}: the pocket's top cell is filled");
            MeshResult m = MeshSnap(onPlane, around, LodCaveCull.DefaultReach, halfLevels: 1, surfaceOnly: true);
            c.Eq(0, TopsAt(m, 43.5f), $"{name}: the filled pocket is drawn whole, not half");
            c.Eq(1, WallsCovering(m, 0, 32f, 10f, 44f, 46f, -1), $"{name}: the higher wall meets the fill's top");
            c.Eq(0, WallsOverlapping(m, 0, 32f, 10f, 41f, 44f), $"{name}: and the fill still covers");

            SectionSnapshot offPlane = SlabPocket(pocket: (40, 10), higher: (41, 10), capFlags: flags);
            MeshResult off = MeshSnap(offPlane, around, LodCaveCull.DefaultReach, halfLevels: 1, surfaceOnly: true);
            c.Eq(0, TopsAt(off, 43.5f), $"{name}: off the plane too");
            c.Eq(0, WallsOverlapping(off, 0, 41f, 10f, 41f, 44f), $"{name}: off the plane the fill covers to 44");
        }
    }

    /// <summary>
    /// Sol's round-2 case: a slab at 63 under a grass-capped pocket 64-67. Cave culling merges the
    /// slab and the fill into one run 63-67, so no run edge sits on the y = 64 plane, yet vanilla
    /// may own the slab below and look up into the cache: a floor at 64. A slab at 60 under a
    /// pocket 61-67 has fill on both sides of the plane and gets none.
    /// </summary>
    static void FloorOverASlabUnderAFilledPocket(Check c)
    {
        SectionSnapshot ground = SlabPocket(pocket: null, higher: null, slab: 63, groundTop: 67);
        SectionSnapshot?[] around = Around(ground);
        SectionSnapshot onPlane = SlabPocket(pocket: (10, 10), higher: null, slab: 63, groundTop: 67);
        c.True(LodCaveCull.Prepare(onPlane, around, 0, LodCaveCull.DefaultReach).Fills(10, 10, 64),
            "the pocket over the slab at 63 is filled");
        c.Eq(1, BottomsAt(MeshSnap(onPlane, around, LodCaveCull.DefaultReach), 64f),
            "a floor at y = 64 over the slab at 63");

        SectionSnapshot deep = SlabPocket(pocket: (10, 10), higher: null, slab: 60, groundTop: 67);
        SectionSnapshot?[] deepAround = Around(SlabPocket(pocket: null, higher: null, slab: 60, groundTop: 67));
        c.Eq(0, BottomsAt(MeshSnap(deep, deepAround, LodCaveCull.DefaultReach), 64f),
            "none where fill lies on both sides of the plane");
    }

    /// <summary>
    /// Sol's case: a slab with a sealed pocket of air above it, capped by grass. Cave culling fills
    /// the pocket with the slab's own palette id, so the slab's run reaches the pocket's top; walked
    /// from that run, the half-block strip would follow it up to the pocket's top and the real
    /// slab's strip would be lost. Inside a section and at its edge alike, the strip stays at the
    /// real slab and the filled pocket covers.
    /// </summary>
    static void SlabUnderAFilledPocket(Check c)
    {
        SectionSnapshot ground = SlabPocket(pocket: null, higher: null);
        SectionSnapshot inside = SlabPocket(pocket: (31, 10), higher: (32, 10));
        SectionSnapshot?[] around = Around(ground);
        LodCaveCull.Prepared prepared = LodCaveCull.Prepare(inside, around, 0, LodCaveCull.DefaultReach);
        c.True(prepared.Fills(31, 10, 42), "the pocket over the slab really is filled");
        MeshResult m = MeshSnap(inside, around, LodCaveCull.DefaultReach);
        c.Eq(1, WallsCovering(m, 0, 32f, 10f, 40.5f, 41f, -1), "inside: the strip over the real slab is kept");
        c.Eq(0, WallsOverlapping(m, 0, 32f, 10f, 41f, 44f), "and the filled pocket covers");
        c.Eq(1, WallsCovering(m, 0, 32f, 10f, 44f, 46f, -1), "above the pocket the grass covers nothing");

        SectionSnapshot edgeSelf = SlabPocket(pocket: null, higher: (0, 10));
        SectionSnapshot?[] withPocket = Around(ground);
        withPocket[0] = SlabPocket(pocket: (63, 10), higher: null);
        MeshResult edge = MeshSnap(edgeSelf, withPocket, LodCaveCull.DefaultReach);
        c.Eq(1, WallsCovering(edge, 0, 0f, 10f, 40.5f, 41f, -1), "at the section edge the same strip is kept");
        c.Eq(0, WallsOverlapping(edge, 0, 0f, 10f, 41f, 44f), "and the neighbour's filled pocket covers");
    }

    /// <summary>
    /// A slab under a tree or under grass is no surface slab, so the cache draws it a whole block
    /// tall, while vanilla always draws it half. On a chunk plane vanilla may own the slab and the
    /// cache the higher block beside it (owner's shots, 2026-12-02: half-block holes over slab
    /// steps along the vanilla edge), so the cache's wall reaches down to the slab's half there.
    /// </summary>
    static void SlabTopsOnThePlane(Check c)
    {
        ulong[] high = { LodSection.PackRun(Packed, 43, 0) };
        LodSection s = Section(
            (31, 10, UnderTree()), (32, 10, high),
            (31, 20, UnderGrass()), (32, 20, high),
            (40, 10, UnderTree()), (41, 10, high));
        MeshResult m = Mesh(s, seeThrough: false);
        c.Eq(1, ExpandedWalls(m, 0, 32f, 10f, 40.5f, 43f, -1),
            "on the chunk plane, the wall beside a slab under a tree reaches the slab's half-block top");
        c.Eq(1, ExpandedWalls(m, 0, 32f, 20f, 40.5f, 43f, -1), "and beside a slab under grass");
        c.Eq(1, ExpandedWalls(m, 0, 41f, 10f, 41f, 43f, -1),
            "off the plane the cache's whole-block slab still covers its own top half");
    }

    static void SlabTopAtASectionEdge(Check c)
    {
        LodSection west = Section((63, 10, UnderTree()));
        LodSection self = Section((0, 10, new[] { LodSection.PackRun(Packed, 43, 0) }));
        MeshResult m = Mesh(self, seeThrough: false, west: (west, false));
        c.Eq(1, ExpandedWalls(m, 0, 0f, 10f, 40.5f, 43f, -1),
            "at a section edge the wall beside the neighbour's slab reaches its half-block top");
    }

    static void SlabTopThroughCaveCoverage(Check c)
    {
        SectionSnapshot self = Solid(43, cavity: (30, 30, 10, 20));
        SectionSnapshot?[] neighbours = { WithSlabOnEdge(Solid(40)), Solid(43), Solid(43), Solid(43),
            Solid(43), Solid(43), Solid(43), Solid(43) };
        c.True(LodCaveCull.Prepare(self, neighbours, 0, LodCaveCull.DefaultReach).HasBoundaryCoverage,
            "the fixture walls through cave culling's boundary coverage");
        MeshResult m = MeshSnap(self, neighbours, LodCaveCull.DefaultReach);
        c.True(ExpandedWallsSpanning(m, 0, 0f, 40.5f, 43f, -1) > 0,
            "on the cave path the wall beside the neighbour's slabs reaches their half-block top");
    }

    /// <summary>A block resting on a slab whose top is y = 64: the block keeps its floor there.</summary>
    static void FloorOverASlabOnAYPlane(Check c)
    {
        LodSection s = Section(
            (10, 10, new[] { LodSection.PackRun(Packed, 70, 64), LodSection.PackRun(Slab, 64, 63),
                LodSection.PackRun(Packed, 63, 0) }),
            (20, 10, new[] { LodSection.PackRun(Packed, 70, 61), LodSection.PackRun(Slab, 61, 60),
                LodSection.PackRun(Packed, 60, 0) }));
        MeshResult m = Mesh(s, seeThrough: false);
        c.Eq(1, BottomsAt(m, 64f), "the block on a slab keeps its floor on the y = 64 plane");
        c.Eq(0, BottomsAt(m, 61f), "off the plane the whole-block slab under it still covers");
    }

    /// <summary>
    /// Ice over packed ice beside a packed column, across each chunk plane in turn. The packed
    /// column gains one wall over the ice's depth, facing the ice, in both streams.
    /// </summary>
    static void WallsOnEveryAxis(Check c)
    {
        var cases = new (string Name, (int X, int Z) Ice, (int X, int Z) Solid, LodPackedFace Face, int Axis, int Sign, float Plane, float Along)[]
        {
            ("facing west", (31, 10), (32, 10), LodPackedFace.West, 0, -1, 32f, 10f),
            ("facing east", (32, 20), (31, 20), LodPackedFace.East, 0, +1, 32f, 20f),
            ("facing north", (10, 31), (10, 32), LodPackedFace.North, 2, -1, 32f, 10f),
            ("facing south", (20, 32), (20, 31), LodPackedFace.South, 2, +1, 32f, 20f),
        };

        foreach (var k in cases)
        {
            LodSection s = Section(
                (k.Ice.X, k.Ice.Z, IceOverPacked(40, 43)),
                (k.Solid.X, k.Solid.Z, new[] { LodSection.PackRun(Packed, 43, 0) }));

            MeshResult on = Mesh(s, seeThrough: true);
            MeshResult off = Mesh(s, seeThrough: false);

            c.Eq(1, ExpandedWalls(on, k.Axis, k.Plane, k.Along, 40f, 43f, k.Sign),
                $"{k.Name}: the packed column keeps one wall over the ice's depth, facing the ice");
            c.Eq(0, ExpandedWalls(on, k.Axis, k.Plane, k.Along, 40f, 43f, -k.Sign),
                $"{k.Name}: and none facing the other way");
            c.Eq(0, ExpandedWalls(off, k.Axis, k.Plane, k.Along, 40f, 43f, k.Sign),
                $"{k.Name}: with the rule off the ice hides it, as before");
            c.Eq(1, PackedWalls(on, k.Face, k.Axis, k.Plane, k.Along, 40f, 43f),
                $"{k.Name}: the packed stream carries the same wall with the same face");
            c.Eq(0, PackedWalls(off, k.Face, k.Axis, k.Plane, k.Along, 40f, 43f),
                $"{k.Name}: and not without the rule");
            c.Eq(Quads(off) + 1, Quads(on), $"{k.Name}: one quad is the whole cost");
        }

        // The control that the sign convention above is outward: an ice column standing alone
        // walls itself off westward into air at x = 5 with the same sign the rule's west wall has.
        LodSection alone = Section((5, 5, IceOverPacked(40, 43)));
        MeshResult lone = Mesh(alone, seeThrough: true);
        c.Eq(1, ExpandedWalls(lone, 0, 5f, 5f, 40f, 43f, -1),
            "an ordinary west wall into air faces -x, so the signs above mean outward");
        c.Eq(1, ExpandedWalls(lone, 0, 6f, 5f, 40f, 43f, +1), "and an east one +x");
    }

    /// <summary>Inside a chunk the ice still covers: no wall off the 32-block grid.</summary>
    static void WallsOnlyOnThePlane(Check c)
    {
        LodSection s = Section(
            (30, 10, IceOverPacked(40, 43)),
            (31, 10, new[] { LodSection.PackRun(Packed, 43, 0) }));
        MeshResult on = Mesh(s, seeThrough: true);
        MeshResult off = Mesh(s, seeThrough: false);
        c.Eq(0, ExpandedWalls(on, 0, 31f, 10f, 40f, 43f, -1), "off the chunk plane the ice still hides the wall");
        c.Eq(Quads(off), Quads(on), "and nothing else is added");
    }

    /// <summary>The neighbour across a section edge answers through its own snapshot.</summary>
    static void WallAcrossASectionEdge(Check c)
    {
        LodSection self = Section((0, 10, new[] { LodSection.PackRun(Packed, 43, 0) }));
        LodSection west = Section((63, 10, IceOverPacked(40, 43)));

        MeshResult on = Mesh(self, seeThrough: true, west: (west, true));
        MeshResult neighbourUnmarked = Mesh(self, seeThrough: true, west: (west, false));
        c.Eq(1, ExpandedWalls(on, 0, 0f, 10f, 40f, 43f, -1),
            "ice in the west section uncovers the wall on the section edge, which is a chunk plane");
        c.Eq(0, ExpandedWalls(neighbourUnmarked, 0, 0f, 10f, 40f, 43f, -1),
            "and the neighbour's own marks decide it, not the section being meshed");
    }

    /// <summary>
    /// Cave culling hands the mesher its boundary coverage for the four edges; the rule has to
    /// hold on that path too, while filled cave air still covers.
    /// </summary>
    static void WallThroughCaveCoverage(Check c)
    {
        // A solid section with one sealed cavity, so cave culling fills it and walls through
        // its boundary coverage; the west neighbour carries glacier ice on top at its edge.
        SectionSnapshot self = Solid(103, cavity: (30, 30, 40, 48));
        SectionSnapshot west = Solid(100);
        west = WithIceOnEdge(west, 100, 103);
        SectionSnapshot plainWest = Solid(100);
        plainWest = WithIceOnEdge(plainWest, 100, 103, seeThrough: false);

        SectionSnapshot?[] neighbours = { west, Solid(103), Solid(103), Solid(103),
            Solid(103), Solid(103), Solid(103), Solid(103) };
        SectionSnapshot?[] plainNeighbours = (SectionSnapshot?[])neighbours.Clone();
        plainNeighbours[0] = plainWest;

        MeshResult on = MeshSnap(self, neighbours, LodCaveCull.DefaultReach);
        MeshResult off = MeshSnap(self, plainNeighbours, LodCaveCull.DefaultReach);
        c.True(LodCaveCull.Prepare(self, neighbours, 0, LodCaveCull.DefaultReach).HasBoundaryCoverage,
            "the fixture really walls through cave culling's boundary coverage");
        c.True(ExpandedWallsSpanning(on, 0, 0f, 100f, 103f, -1) > 0,
            "the section-edge wall beside the neighbour's ice appears on the cave path");
        c.Eq(0, ExpandedWallsSpanning(off, 0, 0f, 100f, 103f, -1),
            "and not when the neighbour's ice is unmarked");
        c.Eq(0, ExpandedWallsSpanning(on, 0, 0f, 0f, 100f, -1),
            "the neighbour's rock below still covers");
    }

    /// <summary>
    /// A sealed cave under a single block of glacier ice (Sol's reproducer): cave culling fills it,
    /// and must not fill it with the ice, or the cave turns into a run of ice that grows a seam
    /// wall down its whole depth and lids at y = 64 inside it. Inside a section and at its edge.
    /// </summary>
    static void CaveFillIsNotIce(Check c)
    {
        // Inside the section: the cave is in column (31, 10), beside the chunk plane x = 32.
        SectionSnapshot self = Layered(66, 67, cavity: (31, 10, 62, 66));
        SectionSnapshot?[] around = Around(Layered(66, 67));
        c.True(LodCaveCull.Prepare(self, around, 0, LodCaveCull.DefaultReach).Self != self,
            "the fixture's cave really is filled");
        MeshResult inside = MeshSnap(self, around, LodCaveCull.DefaultReach);
        c.Eq(1, WallsCovering(inside, 0, 32f, 10f, 66f, 67f, -1),
            "beside the filled cave the seam wall is the ice's one block, as in every other column");
        c.Eq(0, WallsReaching(inside, 0, 32f, 10f, 62f), "and reaches no deeper into the filled cave");
        c.Eq(0, TopsAt(inside, 64f) + BottomsAt(inside, 64f), "and the filled cave has no lids at y = 64");

        // At the section edge: the cave is in the west neighbour's edge column (63, 10).
        SectionSnapshot east = Layered(66, 67);
        SectionSnapshot?[] withCave = Around(Layered(66, 67));
        withCave[0] = Layered(66, 67, cavity: (63, 10, 62, 66));
        MeshResult edge = MeshSnap(east, withCave, LodCaveCull.DefaultReach);
        c.Eq(1, WallsCovering(edge, 0, 0f, 10f, 66f, 67f, -1),
            "at the section edge the wall beside the neighbour's ice is its one block");
        c.Eq(0, WallsReaching(edge, 0, 0f, 10f, 62f), "and the neighbour's filled cave still covers");

        // Ice-only: one glacier block under the cave too, so whichever side cave culling takes its
        // fill from, the fill is ice. The mesher must still read the cells as filled cave.
        SectionSnapshot iceOnly = Layered(66, 67, cavity: (31, 10, 62, 66), iceUnder: true);
        c.True(LodCaveCull.Prepare(iceOnly, around, 0, LodCaveCull.DefaultReach).Self != iceOnly,
            "the ice-only cave really is filled");
        MeshResult iceInside = MeshSnap(iceOnly, around, LodCaveCull.DefaultReach);
        c.Eq(1, WallsCovering(iceInside, 0, 32f, 10f, 66f, 67f, -1), "ice-only, inside: the top ice block has its wall");
        c.Eq(1, WallsCovering(iceInside, 0, 32f, 10f, 61f, 62f, -1), "and so does the ice block under the cave");
        c.Eq(0, WallsOverlapping(iceInside, 0, 32f, 10f, 62f, 66f), "but the filled cave between them has none");
        c.Eq(0, TopsAt(iceInside, 64f) + BottomsAt(iceInside, 64f), "nor lids at y = 64");

        SectionSnapshot?[] iceCave = Around(Layered(66, 67));
        iceCave[0] = Layered(66, 67, cavity: (63, 10, 62, 66), iceUnder: true);
        MeshResult iceEdge = MeshSnap(east, iceCave, LodCaveCull.DefaultReach);
        c.Eq(1, WallsCovering(iceEdge, 0, 0f, 10f, 66f, 67f, -1), "ice-only, at the edge: the top ice block's wall");
        c.Eq(1, WallsCovering(iceEdge, 0, 0f, 10f, 61f, 62f, -1), "and the one under the cave");
        c.Eq(0, WallsOverlapping(iceEdge, 0, 0f, 10f, 62f, 66f), "and the neighbour's filled cave still covers");

        // A cave whose floor is the y = 64 plane, under ice: filled, it joins the ice run above,
        // so the rock under it ends on the plane below cells that read as ice. They are cave
        // air in the game, so the rock keeps no lid there.
        SectionSnapshot floorCave = Layered(66, 67, cavity: (31, 10, 64, 66));
        c.True(LodCaveCull.Prepare(floorCave, around, 0, LodCaveCull.DefaultReach).Self != floorCave,
            "the cave on the plane really is filled");
        c.Eq(0, TopsAt(MeshSnap(floorCave, around, LodCaveCull.DefaultReach), 64f),
            "rock under a filled cave on the plane has no lid at y = 64");
    }

    /// <summary>Packed ice ending on y = 64 under glacier ice: a lid at 64, not counted as ground.</summary>
    static void LidUnderIceOnAYPlane(Check c)
    {
        LodSection onPlane = Section((10, 10, IceOverPacked(64, 66)));
        c.Eq(1, TopsAt(Mesh(onPlane, seeThrough: true), 64f), "the packed ice under the ice keeps its lid on the plane");
        c.Eq(0, TopsAt(Mesh(onPlane, seeThrough: false), 64f), "which the ice hid before");

        LodSection offPlane = Section((10, 10, IceOverPacked(60, 63)));
        c.Eq(0, TopsAt(Mesh(offPlane, seeThrough: true), 60f), "off the plane the ice still covers it");
    }

    /// <summary>
    /// One run of ice crossing y = 64 has no run edge there - capture merges identical blocks
    /// across the plane - so it gets a lid each way inside itself.
    /// </summary>
    static void LidsInsideIceCrossingAYPlane(Check c)
    {
        LodSection s = Section((10, 10, IceOverPacked(62, 66)));
        MeshResult on = Mesh(s, seeThrough: true);
        MeshResult off = Mesh(s, seeThrough: false);
        c.Eq(1, TopsAt(on, 64f), "ice crossing the plane has an upward lid inside it");
        c.Eq(1, BottomsAt(on, 64f), "and a downward one");
        c.Eq(0, TopsAt(off, 64f) + BottomsAt(off, 64f), "neither without the rule");
        c.Eq(1, PackedFlats(on, LodPackedFace.Top, 64f) , "the packed stream carries the upward lid as a top");
        c.Eq(1, PackedFlats(on, LodPackedFace.Bottom, 64f), "and the downward one as a bottom");

        LodSection two = Section((10, 10, IceOverPacked(60, 130)));
        MeshResult tall = Mesh(two, seeThrough: true);
        c.Eq(2, TopsAt(tall, 64f) + TopsAt(tall, 128f), "every plane a tall run crosses gets one");

        LodSection rock = Section((10, 10, new[] { LodSection.PackRun(Packed, 66, 0) }));
        c.Eq(Quads(Mesh(rock, seeThrough: false)), Quads(Mesh(rock, seeThrough: true)),
            "packed ice crossing the plane gets nothing: vanilla's is opaque");
    }

    /// <summary>Packed ice resting on glacier ice whose top is y = 64: a floor at 64.</summary>
    static void FloorOverIceOnAYPlane(Check c)
    {
        ulong[] overhang =
        {
            LodSection.PackRun(Packed, 70, 64),
            LodSection.PackRun(Glacier, 64, 61),
            LodSection.PackRun(Packed, 50, 0),
        };
        LodSection s = Section((10, 10, overhang));
        c.Eq(1, BottomsAt(Mesh(s, seeThrough: true), 64f), "the packed ice over the ice keeps its floor on the plane");
        c.Eq(0, BottomsAt(Mesh(s, seeThrough: false), 64f), "which the ice hid before");
    }

    /// <summary>
    /// A snow-covered half block of glacier ice on the plane: the wall beside it reaches the
    /// slab's floor, and the snowy top itself is untouched.
    /// </summary>
    static void SnowCoveredSlab(Check c)
    {
        ulong[] slab = { LodSection.PackRun(GlacierSlab, 41, 40), LodSection.PackRun(Packed, 40, 0) };
        LodSection s = Section(
            (31, 10, slab),
            (32, 10, new[] { LodSection.PackRun(Packed, 41, 0) }));
        int col = LodSection.ColumnIndex(31, 10);
        s.SnowStateObservedBits[col >> 6] |= 1UL << (col & 63);
        s.SnowCoveredBits[col >> 6] |= 1UL << (col & 63);

        MeshResult on = Mesh(s, seeThrough: true);
        MeshResult off = Mesh(s, seeThrough: false);
        c.Eq(1, ExpandedWalls(on, 0, 32f, 10f, 40f, 41f, -1),
            "the wall beside a snowy glacier slab reaches the slab's floor");
        c.Eq(1, ExpandedWalls(off, 0, 32f, 10f, 40.5f, 41f, -1),
            "where before it stopped at the slab's half-block top");
        c.Eq(TopsAt(off, 40.5f), TopsAt(on, 40.5f), "the slab's own snowy top is untouched");
        c.Eq(1, TopsAt(on, 40.5f), "and it is still there, half a block up");
    }

    /// <summary>Water and coarser levels are outside the rule and come out byte for byte the same.</summary>
    static void WaterAndCoarseLevelsUnchanged(Check c)
    {
        ulong[] waterColumn = { LodSection.PackRun(Water, 43, 40), LodSection.PackRun(Packed, 40, 0) };
        LodSection s = Section((31, 10, IceOverPacked(40, 43)), (32, 10, waterColumn));
        MeshResult on = Mesh(s, seeThrough: true);
        MeshResult off = Mesh(s, seeThrough: false);
        c.Eq(off.WaterVertexCount, on.WaterVertexCount, "water beside ice on the plane builds the same water");
        c.True(SameFloats(off.WaterXyz, on.WaterXyz, off.WaterVertexCount * 3), "vertex for vertex");

        LodSection pair = Section((31, 10, IceOverPacked(40, 43)),
            (32, 10, new[] { LodSection.PackRun(Packed, 43, 0) }));
        long levelOne = LodWorld.SectionKey(1, 0, 0);
        MeshResult coarseOn = Mesh(pair, seeThrough: true, key: levelOne);
        MeshResult coarseOff = Mesh(pair, seeThrough: false, key: levelOne);
        c.Eq(coarseOff.VertexCount, coarseOn.VertexCount, "level 1 is untouched: ownership is a level-0 matter");
        c.True(SameFloats(coarseOff.Xyz, coarseOn.Xyz, coarseOff.VertexCount * 3), "vertex for vertex");
    }

    /// <summary>Buried faces are not ground: the handoff coverage and the shadow heights stay the same.</summary>
    static void CoverageAndShadowsUnchanged(Check c)
    {
        LodSection s = Section(
            (10, 10, IceOverPacked(62, 66)),
            (31, 10, IceOverPacked(64, 66)),
            (32, 10, new[] { LodSection.PackRun(Packed, 66, 0) }));
        MeshResult on = Mesh(s, seeThrough: true);
        MeshResult off = Mesh(s, seeThrough: false);
        c.True(Quads(on) > Quads(off), "the fixture does add seam faces");

        bool sameCoverage = on.OpaqueGroundCoverage.CellsPerEdge == off.OpaqueGroundCoverage.CellsPerEdge;
        for (int x = 0; sameCoverage && x < on.OpaqueGroundCoverage.CellsPerEdge; x++)
            for (int z = 0; z < on.OpaqueGroundCoverage.CellsPerEdge; z++)
                sameCoverage &= on.OpaqueGroundCoverage.Covered(x, z) == off.OpaqueGroundCoverage.Covered(x, z);
        c.True(sameCoverage, "ground coverage for the vanilla handoff is unchanged");
        c.True((on.ShadowTops ?? Array.Empty<ushort>()).SequenceEqual(off.ShadowTops ?? Array.Empty<ushort>()),
            "coarse shadow heights are unchanged");
        c.True((on.FineShadowTops ?? Array.Empty<ushort>()).SequenceEqual(off.FineShadowTops ?? Array.Empty<ushort>()),
            "fine shadow heights are unchanged");
    }

    // ---- Fixtures ----

    /// <summary>A slab 40-41 on packed ground with a tree block high above, so not a surface slab.</summary>
    static ulong[] UnderTree() => new[]
    {
        LodSection.PackRun(Packed, 51, 50), LodSection.PackRun(Slab, 41, 40), LodSection.PackRun(Packed, 40, 0),
    };

    /// <summary>A slab 40-41 with grass growing on it.</summary>
    static ulong[] UnderGrass() => new[]
    {
        LodSection.PackRun(Grass, 42, 41), LodSection.PackRun(Slab, 41, 40), LodSection.PackRun(Packed, 40, 0),
    };

    /// <summary>The section with slabs under a tree along its east edge (palette 1 is the slab here).</summary>
    static SectionSnapshot WithSlabOnEdge(SectionSnapshot s)
    {
        int grid = LodSection.GridSize;
        var runs = new List<ulong>();
        var starts = new int[grid * grid + 1];
        for (int col = 0; col < grid * grid; col++)
        {
            starts[col] = runs.Count;
            if (col % grid == grid - 1)
            {
                runs.Add(LodSection.PackRun(0, 51, 50));
                runs.Add(LodSection.PackRun(1, 41, 40));
                runs.Add(LodSection.PackRun(0, 40, 0));
                continue;
            }
            foreach (ulong run in s.ColumnRuns(col)) runs.Add(run);
        }
        starts[grid * grid] = runs.Count;
        return new SectionSnapshot
        {
            Runs = runs.ToArray(),
            ColumnStart = starts,
            Captured = s.Captured,
            PaletteColors = s.PaletteColors,
            PaletteFlags = new byte[] { 0, LodPaletteEntry.FlagHalf },
            PaletteTintSlots = s.PaletteTintSlots,
            PaletteTextureSlots = s.PaletteTextureSlots,
        };
    }

    /// <summary>
    /// Grass at 44-45 on packed ground everywhere; in the pocket column, a sealed pocket 41-44
    /// over a slab 40-41; one higher packed column. Palette: 0 packed, 1 slab, 2 grass.
    /// </summary>
    static SectionSnapshot SlabPocket((int X, int Z)? pocket, (int X, int Z)? higher,
        byte capFlags = LodPaletteEntry.FlagThin, int slab = 40, int groundTop = 44,
        byte slabFlags = LodPaletteEntry.FlagHalf, bool floor = true)
    {
        int grid = LodSection.GridSize;
        var runs = new List<ulong>();
        var starts = new int[grid * grid + 1];
        int high = higher is { } h ? LodSection.ColumnIndex(h.X, h.Z) : -1;
        int hole = pocket is { } p ? LodSection.ColumnIndex(p.X, p.Z) : -1;
        for (int col = 0; col < grid * grid; col++)
        {
            starts[col] = runs.Count;
            if (col == high)
            {
                runs.Add(LodSection.PackRun(0, groundTop + 2, 0));
                continue;
            }
            runs.Add(LodSection.PackRun(2, groundTop + 1, groundTop));
            if (col != hole)
            {
                runs.Add(LodSection.PackRun(0, groundTop, 0));
                continue;
            }
            runs.Add(LodSection.PackRun(1, slab + 1, slab));
            if (floor) runs.Add(LodSection.PackRun(0, slab, 0));
        }
        starts[grid * grid] = runs.Count;
        return new SectionSnapshot
        {
            Runs = runs.ToArray(),
            ColumnStart = starts,
            Captured = Enumerable.Repeat(true, grid * grid).ToArray(),
            PaletteColors = new[] { 0x00A9988A, 0x00A99881, 0x0040A040 },
            PaletteFlags = new byte[] { 0, slabFlags, capFlags },
            PaletteTintSlots = new byte[] { 0, 0, 0 },
            PaletteTextureSlots = new ushort[] { 0, 0, 0 },
        };
    }

    static ulong[] IceOverPacked(int iceBottom, int iceTop) =>
        new[] { LodSection.PackRun(Glacier, iceTop, iceBottom), LodSection.PackRun(Packed, iceBottom, 0) };

    static LodSection Section(params (int X, int Z, ulong[] Runs)[] columns)
    {
        var s = new LodSection();
        s.FindOrAddPaletteEntry(blockId: 1, color: 0x00A9988A, flags: 0);
        s.FindOrAddPaletteEntry(blockId: 2, color: 0x00A99880, flags: 0);
        s.FindOrAddPaletteEntry(blockId: 3, color: 0x00804020, flags: LodPaletteEntry.FlagWater);
        s.FindOrAddPaletteEntry(blockId: 4, color: 0x00A99881, flags: LodPaletteEntry.FlagHalf);
        s.FindOrAddPaletteEntry(blockId: 5, color: 0x00A99882, flags: LodPaletteEntry.FlagHalf);
        s.FindOrAddPaletteEntry(blockId: 6, color: 0x0040A040, flags: LodPaletteEntry.FlagThin);
        foreach (var (x, z, runs) in columns) s.SetColumn(LodSection.ColumnIndex(x, z), runs);
        return s;
    }

    static SectionSnapshot Snap(LodSection s, bool seeThrough)
    {
        SectionSnapshot snap = Fixtures.Snap(s);
        if (seeThrough) snap.PaletteSeeThroughInVanilla = new[] { false, true, false, true };
        return snap;
    }

    static MeshResult Mesh(LodSection s, bool seeThrough, (LodSection Section, bool SeeThrough)? west = null,
        long key = 0)
    {
        var neighbours = new SectionSnapshot?[4];
        if (west is { } w) neighbours[0] = Snap(w.Section, w.SeeThrough);
        MeshJob job = Fixtures.Job(s, key: key, neighbors: neighbours);
        return LodMesher.BuildMesh(new MeshJob
        {
            Key = job.Key,
            Self = Snap(s, seeThrough),
            Neighbors = job.Neighbors,
            HalfBlockLevels = job.HalfBlockLevels,
            SurfaceHalfBlocksOnly = job.SurfaceHalfBlocksOnly,
            CutoutBlocksCover = job.CutoutBlocksCover,
        });
    }

    static MeshResult MeshSnap(SectionSnapshot self, SectionSnapshot?[] neighbours, int reach,
        int halfLevels = 0, bool surfaceOnly = false) =>
        LodMesher.BuildMesh(new MeshJob
        {
            HalfBlockLevels = halfLevels,
            SurfaceHalfBlocksOnly = surfaceOnly,
            Key = LodWorld.SectionKey(0, 0, 0),
            Self = self,
            Neighbors = neighbours,
            CaveCullReach = reach,
        });

    /// <summary>Packed ice to <paramref name="top"/> over the whole section, with an optional sealed cavity.</summary>
    static SectionSnapshot Solid(int top, (int X, int Z, int Bottom, int Top)? cavity = null)
    {
        int grid = LodSection.GridSize;
        var runs = new List<ulong>();
        var starts = new int[grid * grid + 1];
        for (int cz = 0; cz < grid; cz++)
        {
            for (int cx = 0; cx < grid; cx++)
            {
                starts[LodSection.ColumnIndex(cx, cz)] = runs.Count;
                if (cavity is { } v && v.X == cx && v.Z == cz)
                {
                    runs.Add(LodSection.PackRun(Packed, top, v.Top));
                    runs.Add(LodSection.PackRun(Packed, v.Bottom, 0));
                }
                else
                {
                    runs.Add(LodSection.PackRun(Packed, top, 0));
                }
            }
        }
        starts[grid * grid] = runs.Count;
        return new SectionSnapshot
        {
            Runs = runs.ToArray(),
            ColumnStart = starts,
            Captured = Enumerable.Repeat(true, grid * grid).ToArray(),
            PaletteColors = new[] { 0x00A9988A, 0x00A99880 },
            PaletteFlags = new byte[] { 0, 0 },
            PaletteTintSlots = new byte[] { 0, 0 },
            PaletteTextureSlots = new ushort[] { 0, 0 },
        };
    }

    /// <summary>Glacier ice from <paramref name="iceBottom"/> to <paramref name="iceTop"/> over packed ice, everywhere, marked, with an optional sealed cavity in the packed ice.</summary>
    static SectionSnapshot Layered(int iceBottom, int iceTop, (int X, int Z, int Bottom, int Top)? cavity = null,
        bool iceUnder = false)
    {
        int grid = LodSection.GridSize;
        var runs = new List<ulong>();
        var starts = new int[grid * grid + 1];
        for (int col = 0; col < grid * grid; col++)
        {
            starts[col] = runs.Count;
            runs.Add(LodSection.PackRun(Glacier, iceTop, iceBottom));
            if (cavity is { } v && LodSection.ColumnIndex(v.X, v.Z) == col)
            {
                if (v.Top < iceBottom) runs.Add(LodSection.PackRun(Packed, iceBottom, v.Top));
                if (iceUnder)
                {
                    runs.Add(LodSection.PackRun(Glacier, v.Bottom, v.Bottom - 1));
                    runs.Add(LodSection.PackRun(Packed, v.Bottom - 1, 0));
                }
                else
                {
                    runs.Add(LodSection.PackRun(Packed, v.Bottom, 0));
                }
            }
            else
            {
                runs.Add(LodSection.PackRun(Packed, iceBottom, 0));
            }
        }
        starts[grid * grid] = runs.Count;
        return new SectionSnapshot
        {
            Runs = runs.ToArray(),
            ColumnStart = starts,
            Captured = Enumerable.Repeat(true, grid * grid).ToArray(),
            PaletteColors = new[] { 0x00A9988A, 0x00A99880 },
            PaletteFlags = new byte[] { 0, 0 },
            PaletteTintSlots = new byte[] { 0, 0 },
            PaletteTextureSlots = new ushort[] { 0, 0 },
            PaletteSeeThroughInVanilla = new[] { false, true },
        };
    }

    static SectionSnapshot?[] Around(SectionSnapshot s) => new SectionSnapshot?[] { s, s, s, s, s, s, s, s };

    /// <summary>Expanded walls on the plane, of any width that covers the column at <paramref name="along"/>, from low to high, facing sign.</summary>
    static int WallsCovering(MeshResult m, int axis, float plane, float along, float low, float high, int sign)
    {
        int other = axis == 0 ? 2 : 0;
        int found = 0;
        for (int q = 0; q < m.VertexCount / 4; q++)
        {
            int at = q * 12;
            if (!OnPlane(m.Xyz, at, axis, plane)) continue;
            Range(m.Xyz, at, other, out float a0, out float a1);
            Range(m.Xyz, at, 1, out float y0, out float y1);
            if (a0 <= along + 0.001f && a1 >= along + 0.999f && Near(y0, low) && Near(y1, high)
                && Math.Sign(Normal(m.Xyz, at)[axis]) == sign) found++;
        }
        return found;
    }

    /// <summary>Expanded walls on the plane over the column at <paramref name="along"/> whose height overlaps low..high, either way.</summary>
    static int WallsOverlapping(MeshResult m, int axis, float plane, float along, float low, float high)
    {
        int other = axis == 0 ? 2 : 0;
        int found = 0;
        for (int q = 0; q < m.VertexCount / 4; q++)
        {
            int at = q * 12;
            if (!OnPlane(m.Xyz, at, axis, plane)) continue;
            Range(m.Xyz, at, other, out float a0, out float a1);
            Range(m.Xyz, at, 1, out float y0, out float y1);
            if (a0 <= along + 0.001f && a1 >= along + 0.999f && y0 < high - 0.001f && y1 > low + 0.001f) found++;
        }
        return found;
    }

    /// <summary>Expanded walls on the plane in one column's width that reach down to <paramref name="low"/> or below.</summary>
    static int WallsReaching(MeshResult m, int axis, float plane, float along, float low)
    {
        int other = axis == 0 ? 2 : 0;
        int found = 0;
        for (int q = 0; q < m.VertexCount / 4; q++)
        {
            int at = q * 12;
            if (!OnPlane(m.Xyz, at, axis, plane)) continue;
            Range(m.Xyz, at, other, out float a0, out float a1);
            Range(m.Xyz, at, 1, out float y0, out _);
            if (a0 <= along + 0.001f && a1 >= along + 0.999f && y0 <= low + 0.001f && y0 >= low - 4.001f) found++;
        }
        return found;
    }

    /// <summary>The same section with glacier ice from <paramref name="bottom"/> to <paramref name="top"/> along its east edge.</summary>
    static SectionSnapshot WithIceOnEdge(SectionSnapshot s, int bottom, int top, bool seeThrough = true)
    {
        int grid = LodSection.GridSize;
        var runs = new List<ulong>();
        var starts = new int[grid * grid + 1];
        for (int col = 0; col < grid * grid; col++)
        {
            starts[col] = runs.Count;
            int cx = col % grid;
            if (LodSection.ColumnIndex(cx, col / grid) != col) throw new InvalidOperationException("column order");
            if (cx == grid - 1) runs.Add(LodSection.PackRun(Glacier, top, bottom));
            foreach (ulong run in s.ColumnRuns(col)) runs.Add(run);
        }
        starts[grid * grid] = runs.Count;
        return new SectionSnapshot
        {
            Runs = runs.ToArray(),
            ColumnStart = starts,
            Captured = s.Captured,
            PaletteColors = s.PaletteColors,
            PaletteFlags = s.PaletteFlags,
            PaletteTintSlots = s.PaletteTintSlots,
            PaletteTextureSlots = s.PaletteTextureSlots,
            PaletteSeeThroughInVanilla = seeThrough ? new[] { false, true } : Array.Empty<bool>(),
        };
    }

    // ---- Readers ----

    static int Quads(MeshResult m) => m.VertexCount / 4;

    /// <summary>
    /// Expanded quads lying on the plane <paramref name="axis"/> = <paramref name="plane"/>, one column
    /// wide at <paramref name="along"/>, from <paramref name="low"/> to <paramref name="high"/>, whose
    /// winding faces <paramref name="sign"/> along the axis.
    /// </summary>
    static int ExpandedWalls(MeshResult m, int axis, float plane, float along, float low, float high, int sign)
    {
        int other = axis == 0 ? 2 : 0;
        int found = 0;
        for (int q = 0; q < m.VertexCount / 4; q++)
        {
            int at = q * 12;
            if (!OnPlane(m.Xyz, at, axis, plane)) continue;
            Range(m.Xyz, at, other, out float a0, out float a1);
            Range(m.Xyz, at, 1, out float y0, out float y1);
            if (!Near(a0, along) || !Near(a1, along + 1) || !Near(y0, low) || !Near(y1, high)) continue;
            if (Math.Sign(Normal(m.Xyz, at)[axis]) == sign) found++;
        }
        return found;
    }

    /// <summary>Expanded quads on x = <paramref name="plane"/> spanning exactly low..high, any width, facing <paramref name="sign"/>.</summary>
    static int ExpandedWallsSpanning(MeshResult m, int axis, float plane, float low, float high, int sign)
    {
        int found = 0;
        for (int q = 0; q < m.VertexCount / 4; q++)
        {
            int at = q * 12;
            if (!OnPlane(m.Xyz, at, axis, plane)) continue;
            Range(m.Xyz, at, 1, out float y0, out float y1);
            if (Near(y0, low) && Near(y1, high) && Math.Sign(Normal(m.Xyz, at)[axis]) == sign) found++;
        }
        return found;
    }

    static int TopsAt(MeshResult m, float y) => Flats(m, y, +1);

    static int BottomsAt(MeshResult m, float y) => Flats(m, y, -1);

    static int Flats(MeshResult m, float y, int sign)
    {
        int found = 0;
        for (int q = 0; q < m.VertexCount / 4; q++)
        {
            int at = q * 12;
            if (OnPlane(m.Xyz, at, 1, y) && Math.Sign(Normal(m.Xyz, at)[1]) == sign) found++;
        }
        return found;
    }

    static int PackedWalls(MeshResult m, LodPackedFace face, int axis, float plane, float along, float low, float high)
    {
        uint[] packed = m.ClusteredPackedOpaqueQuads;
        int other = axis == 0 ? 2 : 0;
        int found = 0;
        for (int q = 0; q < packed.Length / LodPackedQuadFormat.WordsPerQuad; q++)
        {
            if (LodPackedQuadFormat.FaceOf(packed, q) != face) continue;
            var corners = PackedCorners(packed, q);
            if (!corners.All(p => Near(p[axis], plane))) continue;
            if (!Near(corners.Min(p => p[other]), along) || !Near(corners.Max(p => p[other]), along + 1)) continue;
            if (Near(corners.Min(p => p[1]), low) && Near(corners.Max(p => p[1]), high)) found++;
        }
        return found;
    }

    static int PackedFlats(MeshResult m, LodPackedFace face, float y)
    {
        uint[] packed = m.ClusteredPackedOpaqueQuads;
        int found = 0;
        for (int q = 0; q < packed.Length / LodPackedQuadFormat.WordsPerQuad; q++)
        {
            if (LodPackedQuadFormat.FaceOf(packed, q) != face) continue;
            if (PackedCorners(packed, q).All(p => Near(p[1], y))) found++;
        }
        return found;
    }

    static float[][] PackedCorners(uint[] packed, int quad)
    {
        var corners = new float[LodPackedQuadFormat.VerticesPerQuad][];
        for (int v = 0; v < corners.Length; v++)
        {
            LodPackedQuadFormat.DecodeVertex(packed, quad, v, 1, out float x, out float y, out float z, out _);
            corners[v] = new[] { x, y, z };
        }
        return corners;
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

    /// <summary>(v1 - v0) x (v2 - v0): outward for the mesher's counter-clockwise winding.</summary>
    static float[] Normal(float[] xyz, int at)
    {
        float ax = xyz[at + 3] - xyz[at], ay = xyz[at + 4] - xyz[at + 1], az = xyz[at + 5] - xyz[at + 2];
        float bx = xyz[at + 6] - xyz[at], by = xyz[at + 7] - xyz[at + 1], bz = xyz[at + 8] - xyz[at + 2];
        return new[] { ay * bz - az * by, az * bx - ax * bz, ax * by - ay * bx };
    }

    static bool SameFloats(float[]? a, float[]? b, int count)
    {
        if (count == 0) return true;
        if (a == null || b == null || a.Length < count || b.Length < count) return false;
        for (int i = 0; i < count; i++) if (a[i] != b[i]) return false;
        return true;
    }

    static bool Near(float a, float b) => Math.Abs(a - b) < 0.001f;
}
