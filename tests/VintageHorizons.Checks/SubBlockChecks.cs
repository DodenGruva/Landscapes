using System.Text.RegularExpressions;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VintageHorizons.Checks;

/// <summary>
/// Sub-blocks (0.5.4, LodSubBlockProfiles): level 0 draws a fruit tree's slim trunk, a low boulder,
/// palisade stakes and ruin slabs at their own size, with the whole-cell faces' box number carried
/// in the packed record and the vertex stage moving them in. These pin the record, the table the
/// shaders hold, which blocks get which box, and what the mesher makes of them.
/// </summary>
public static class SubBlockChecks
{
    // Block ids, and palette entries in the order Fixture() adds them.
    const int RockId = 1, FruitId = 2, BoulderId = 3, StripNId = 4, StripWId = 5, CornerId = 6,
        UpperId = 7, SideWId = 8, HalfId = 9, WaterId = 10, BranchId = 11, HalfTopNId = 12;
    const int Rock = 0, Fruit = 1, Boulder = 2, StripN = 3, StripW = 4, Corner = 5, Upper = 6, SideW = 7,
        Half = 8, Water = 9, Branch = 10, HalfTopN = 11, BarX = 12, BarZ = 13, Stem = 14, OldWood = 15;

    static readonly ushort[] Table = BuildTable();

    static ushort[] BuildTable()
    {
        var t = new ushort[16];
        t[FruitId] = LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitPole);
        t[BoulderId] = LodSubBlockProfiles.Pack(LodSubBlockProfiles.Boulder);
        t[StripNId] = LodSubBlockProfiles.Pack(LodSubBlockProfiles.StripNorth);
        t[StripWId] = LodSubBlockProfiles.Pack(LodSubBlockProfiles.StripWest);
        t[CornerId] = LodSubBlockProfiles.Pack(LodSubBlockProfiles.StripWest, LodSubBlockProfiles.LegNorthFromWest);
        t[UpperId] = LodSubBlockProfiles.Pack(LodSubBlockProfiles.UpperSlab);
        t[SideWId] = LodSubBlockProfiles.Pack(LodSubBlockProfiles.SlabWest);
        // The game's fruit stem and branch are separate blocks with the same slim box.
        t[BranchId] = LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitPole);
        t[HalfTopNId] = LodSubBlockProfiles.Pack(LodSubBlockProfiles.StripNorthHalfTop);
        return t;
    }

    public static void Run(Check c)
    {
        TableMatchesShader(c);
        RecordRoundTrip(c);
        BlocksGetTheirBoxes(c);
        TableChangesNothingElse(c);
        FruitTrunk(c);
        Boulders(c);
        PalisadeWalls(c);
        PalisadeOnAChunkPlane(c);
        RuinSlabs(c);
        CaveFilledCell(c);
        CaveFillBesideAWall(c);
        StemAndBranch(c);
        FruitBranchBars(c);
        HalfTopWall(c);
        PalisadeAcrossAYPlane(c);
        ChiselledSlab(c);
        SectionEdges(c);
        YChunkPlane(c);
        OpeningBesideSideSlab(c);
        DecodersAgree(c);
    }

    // ---- The record and the table ----

    static void TableMatchesShader(Check c)
    {
        string include = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
            "dodenslandscapes", "shaderincludes", "lodsubblock.vsh"));
        var count = Regex.Match(include, @"const int VH_SUBBLOCK_COUNT = (\d+);");
        c.True(count.Success && int.Parse(count.Groups[1].Value) == LodSubBlockProfiles.Count,
            "the shader's table holds as many boxes as LodSubBlockProfiles");
        var boxes = Regex.Matches(include, @"case (\d+)u: return (\d+)u;")
            .ToDictionary(m => int.Parse(m.Groups[1].Value), m => uint.Parse(m.Groups[2].Value));
        bool same = boxes.Count == LodSubBlockProfiles.Count;
        for (int i = 1; same && i < LodSubBlockProfiles.Count; i++)
        {
            var b = LodSubBlockProfiles.Get(i);
            same = boxes.TryGetValue(i, out uint v)
                && new[] { v & 31, v >> 5 & 31, v >> 10 & 31, v >> 15 & 31, v >> 20 & 31, v >> 25 & 31 }
                    .SequenceEqual(new[] { b.MinX, b.MinY, b.MinZ, b.MaxX, b.MaxY, b.MaxZ }.Select(n => (uint)n));
        }
        c.True(same, "every box in the shader's table is LodSubBlockProfiles' box of the same number");
        // 0.5.4-dev.28 held the table as constant arrays indexed per vertex; AMD's compiler copies
        // those into scratch memory for every vertex, and FPS fell from about 300 to 50.
        c.True(!Regex.IsMatch(include, @"const\s+\w+\s+\w+\s*\["),
            "the shader's table is no constant array (per-vertex indexing goes to scratch memory)");
        c.True(LodSubBlockProfiles.Count - 1 <= LodSubBlockProfiles.MaximumId, "every number fits a packed face");
        var five = new[] { "lodterrainpackeddepth.vsh", "lodterrainpackedouterdepth.vsh", "lodterrainpackedsoliddepth.vsh",
            "lodshadowmap.vsh" }.Select(f => Path.Combine("shaders", f)).Append(Path.Combine("shaderincludes", "lodterrainbody.vsh"));
        foreach (string f in five)
        {
            string src = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
                "dodenslandscapes", f));
            int inset = src.IndexOf("vhSubBlockInset(vhFace", StringComparison.Ordinal);
            int backface = src.IndexOf("vhBackface", StringComparison.Ordinal);
            int position = src.IndexOf("vec3 pos", StringComparison.Ordinal);
            c.True(src.Contains("#include lodsubblock.vsh") && inset > 0
                    && (backface < 0 || inset < backface) && (position < 0 || inset < position),
                $"{Path.GetFileName(f)} moves sub-block faces in before any backface test or position");
        }
    }

    static void RecordRoundTrip(Check c)
    {
        bool ok = true;
        int last = LodSubBlockProfiles.Count - 1;
        foreach (LodPackedFace face in new[] { LodPackedFace.Bottom, LodPackedFace.Top, LodPackedFace.West,
            LodPackedFace.East, LodPackedFace.North, LodPackedFace.South })
        {
            foreach (int profile in new[] { 1, last })
            {
                var (x0, x1, z0, z1, y0, y1) = Plain(face);
                uint[] plainWords = new uint[3];
                uint[] tagged = new uint[3];
                LodPackedQuadFormat.Encode(plainWords, face, x0, x1, y0, y1, z0, z1, 0x123456, 7, 0);
                LodPackedQuadFormat.Encode(tagged, face, x0, x1, y0, y1, z0, z1, 0x123456, 7, 0, profile);
                ok &= LodPackedQuadFormat.Profile(plainWords[0], plainWords[1]) == 0;
                ok &= LodPackedQuadFormat.Profile(tagged[0], tagged[1]) == profile;
                var plainFields = LodPackedQuadFormat.PlainFields(plainWords[0], plainWords[1], 0);
                ok &= plainFields == LodPackedQuadFormat.PlainFields(tagged[0], tagged[1], profile);
                ok &= tagged[2] == plainWords[2] && LodPackedQuadFormat.FaceOf(tagged, 0) == face;
            }
        }
        c.True(ok, "every face carries box 1 and the last box and gives back its own coordinates and colour");

        // The highest heights a cap can stand at, ordinary and tagged (Sol: 0xFFFC once read as a box).
        Span<uint> w = stackalloc uint[3];
        bool high = true;
        foreach (float y in new[] { 16383f, 16383.75f, 0f })
        {
            LodPackedQuadFormat.Encode(w, LodPackedFace.Top, 3, 4, y, y, 5, 6, 0, 0);
            high &= LodPackedQuadFormat.Profile(w[0], w[1]) == 0;
            LodPackedQuadFormat.Encode(w, LodPackedFace.Top, 3, 4, y, y, 5, 6, 0, 0, 0, last);
            high &= LodPackedQuadFormat.Profile(w[0], w[1]) == last;
        }
        c.True(high, "a cap at any height, the highest included, is never read as a sub-block and keeps its tag");

        bool threw = false;
        try { LodPackedQuadFormat.Encode(w, LodPackedFace.DiagonalRising, 3, 4, 1, 2, 5, 6, 0, 0, 0, 1); }
        catch (ArgumentException) { threw = true; }
        c.True(threw, "a crossed plane cannot carry a box");
    }

    static (int X0, int X1, int Z0, int Z1, float Y0, float Y1) Plain(LodPackedFace face) => face switch
    {
        LodPackedFace.West => (10, 10, 3, 4, 100, 101),
        LodPackedFace.East => (11, 11, 3, 4, 100, 101),
        LodPackedFace.North => (3, 4, 10, 10, 100, 101),
        LodPackedFace.South => (3, 4, 11, 11, 100, 101),
        _ => (3, 4, 5, 6, 101, 101),
    };

    static void BlocksGetTheirBoxes(Check c)
    {
        static Cuboidf B(float x1, float y1, float z1, float x2, float y2, float z2) => new(x1, y1, z1, x2, y2, z2);
        static ushort Of(string code, params Cuboidf[] boxes) =>
            LodBlockPolicy.SubBlockOf(new Block { Code = new AssetLocation(code), CollisionBoxes = boxes });

        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.Boulder), Of("game:looseboulders-granite-free", B(0.0625f, 0, 0.0625f, 0.9375f, 0.25f, 0.9375f)),
            "a loose boulder is the low box");
        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.StripWest),
            Of("game:palisadewall-four-lower-wall-west", B(0, 0, 0, 0.25f, 1, 1)), "a palisade wall is its edge's stakes");
        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.PostNorthEast),
            Of("game:palisadewall-four-top-cornerin-east", B(0.75f, 0, 0, 1, 1, 0.25f)), "an inside corner is its post");
        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.StripWest, LodSubBlockProfiles.LegNorthFromWest),
            Of("game:palisadewall-four-lower-cornerout-west", B(0, 0, 0, 0.25f, 1, 1), B(0.25f, 0, 0, 1, 1, 0.25f)),
            "an outside corner keeps both legs, apart");
        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.StripSouthHalfTop),
            Of("game:palisadewall-three-halftop-wall-south", B(0, 0, 0.75f, 1, 1, 1)), "a half-top wall is the lower stakes");
        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.StripWest),
            Of("game:palisadewall-four-lowerspiked-wall-west", B(0, 0, 0, 0.25f, 1, 1), B(0.25f, 0, 0, 1, 0.75f, 1)),
            "a spiked lower keeps its stakes and leaves out the spike box");
        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.UpperSlab),
            Of("game:cobblestoneslab-granite-up-free", B(0, 0.5f, 0, 1, 1, 1)), "a slab in the top half");
        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.SlabNorth),
            Of("game:plankslab-aged-north-free", B(0, 0, 0, 1, 1, 0.5f)), "a slab against a side");
        c.Eq((ushort)0, Of("game:cobblestoneslab-granite-down-free", B(0, 0, 0, 1, 0.5f, 1)),
            "a bottom slab keeps its own rule");
        c.Eq((ushort)0, Of("game:glassslab-plain-up-free", B(0, 0.5f, 0, 1, 1, 1)), "other slab families are left whole");
        c.Eq((ushort)0, Of("game:rock-granite", B(0, 0, 0, 1, 1, 1)), "a whole block is whole");
    }

    // ---- The mesher ----

    static LodSection Fixture(params (int X, int Z, ulong[] Runs)[] columns)
    {
        var s = new LodSection();
        s.FindOrAddPaletteEntry(blockId: RockId, color: 0x00808080, flags: 0);
        s.FindOrAddPaletteEntry(blockId: FruitId, color: 0x00402010, flags: 0);
        s.FindOrAddPaletteEntry(blockId: BoulderId, color: 0x00707070, flags: 0);
        s.FindOrAddPaletteEntry(blockId: StripNId, color: 0x00604020, flags: 0);
        s.FindOrAddPaletteEntry(blockId: StripWId, color: 0x00604021, flags: 0);
        s.FindOrAddPaletteEntry(blockId: CornerId, color: 0x00604022, flags: 0);
        s.FindOrAddPaletteEntry(blockId: UpperId, color: 0x00909090, flags: 0);
        s.FindOrAddPaletteEntry(blockId: SideWId, color: 0x00909091, flags: 0);
        s.FindOrAddPaletteEntry(blockId: HalfId, color: 0x00909092, flags: LodPaletteEntry.FlagHalf);
        s.FindOrAddPaletteEntry(blockId: WaterId, color: 0x00804020, flags: LodPaletteEntry.FlagWater);
        s.FindOrAddPaletteEntry(blockId: BranchId, color: 0x00402011, flags: 0);
        s.FindOrAddPaletteEntry(blockId: HalfTopNId, color: 0x00604023, flags: 0);
        // A fruit tree's wood as 0.5.4-dev.37 captures it, with the axis the game draws it along.
        s.FindOrAddPaletteEntry(blockId: BranchId, color: 0x00402012, flags: 0, variant: "cherry:plain:x");
        s.FindOrAddPaletteEntry(blockId: BranchId, color: 0x00402012, flags: 0, variant: "cherry:plain:z");
        s.FindOrAddPaletteEntry(blockId: BranchId, color: 0x00402012, flags: 0, variant: "cherry:plain:y");
        s.FindOrAddPaletteEntry(blockId: BranchId, color: 0x00402012, flags: 0, variant: "cherry:plain");
        foreach (var (x, z, runs) in columns) s.SetColumn(LodSection.ColumnIndex(x, z), runs);
        return s;
    }

    static ulong[] Ground(int top = 100) => new[] { LodSection.PackRun(Rock, top, 0) };

    static ulong[] On(int pid, int top, int bottom = 100) =>
        new[] { LodSection.PackRun(pid, top, bottom), LodSection.PackRun(Rock, bottom, 0) };

    static MeshResult Mesh(LodSection s, bool on = true, int caveReach = 0) =>
        LodMesher.BuildMesh(new MeshJob
        {
            CaveCullReach = caveReach,
            Key = LodWorld.SectionKey(0, 0, 0),
            Self = SectionSnapshot.Of(s, subBlocks: on ? Table : null),
            Neighbors = new SectionSnapshot?[8],
            HalfBlockLevels = 1,
            SurfaceHalfBlocksOnly = true,
        });

    /// <summary>One decoded packed quad: its face, box number and corner bounds.</summary>
    readonly record struct Quad(LodPackedFace Face, int Profile, float X0, float X1, float Y0, float Y1, float Z0, float Z1);

    static List<Quad> Quads(MeshResult m)
    {
        var list = new List<Quad>();
        uint[] w = m.ClusteredPackedOpaqueQuads;
        for (int q = 0; q < m.ClusteredPackedOpaqueQuadCount; q++)
        {
            float x0 = float.MaxValue, y0 = float.MaxValue, z0 = float.MaxValue;
            float x1 = float.MinValue, y1 = float.MinValue, z1 = float.MinValue;
            for (int v = 0; v < LodPackedQuadFormat.VerticesPerQuad; v++)
            {
                LodPackedQuadFormat.DecodeVertex(w, q, v, 1, out float x, out float y, out float z, out _);
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
                y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                z0 = Math.Min(z0, z); z1 = Math.Max(z1, z);
            }
            list.Add(new Quad(LodPackedQuadFormat.FaceOf(w, q), LodPackedQuadFormat.Profile(w[q * 3], w[q * 3 + 1]),
                x0, x1, y0, y1, z0, z1));
        }
        return list;
    }

    /// <summary>Quads with any part inside column (x, z).</summary>
    static IEnumerable<Quad> In(List<Quad> quads, float x, float z, float xEnd = -1, float zEnd = -1) =>
        quads.Where(q => q.X1 >= x && q.X0 <= (xEnd < 0 ? x + 1 : xEnd) && q.Z1 >= z && q.Z0 <= (zEnd < 0 ? z + 1 : zEnd));

    static bool Near(float a, float b) => Math.Abs(a - b) < 0.001f;

    static void TableChangesNothingElse(Check c)
    {
        LodSection plain = Fixture((5, 5, Ground(101)), (6, 5, Ground()), (5, 6, On(Half, 101)), (7, 7, On(Water, 102)));
        MeshResult off = Mesh(plain, on: false), on = Mesh(plain);
        c.True(off.ClusteredPackedOpaqueQuads.AsSpan(0, off.ClusteredPackedOpaqueQuadCount * 3)
                .SequenceEqual(on.ClusteredPackedOpaqueQuads.AsSpan(0, on.ClusteredPackedOpaqueQuadCount * 3)),
            "terrain holding no sub-block meshes word for word as it did without the table");
    }

    static void FruitTrunk(Check c)
    {
        List<Quad> q = Quads(Mesh(Fixture((10, 10, On(Fruit, 104)))));
        var pole = In(q, 10, 10).Where(x => x.Profile == LodSubBlockProfiles.FruitPole).ToList();
        c.Eq(5, pole.Count, "a fruit trunk is four sides up its whole height and a top");
        c.True(pole.Any(x => x.Face == LodPackedFace.West && Near(x.X0, 10.3125f) && Near(x.Y0, 100) && Near(x.Y1, 104)
                && Near(x.Z0, 10.3125f) && Near(x.Z1, 10.6875f)),
            "its west side stands 5/16 in, 6/16 wide, from the ground to the top of the wood");
        c.True(pole.Any(x => x.Face == LodPackedFace.Top && Near(x.Y0, 104) && Near(x.X1 - x.X0, 0.375f)),
            "its top is 6/16 square");
        c.True(In(q, 10, 10).Any(x => x.Profile == 0 && x.Face == LodPackedFace.Top && Near(x.Y0, 100)),
            "the ground under it keeps its top");

        // Fruit wood up in the air is a sideways branch as often as not: drawn as before.
        var branch = Fixture((12, 12, new[] { LodSection.PackRun(Fruit, 104, 103), LodSection.PackRun(Rock, 100, 0) }));
        c.False(Quads(Mesh(branch)).Any(x => x.Profile != 0), "fruit wood not standing on the ground keeps its cube");

        List<Quad> off = Quads(Mesh(Fixture((10, 10, On(Fruit, 104))), on: false));
        c.Eq(5, In(off, 10, 10).Count(x => Near(x.Y1, 104) || Near(x.Y0, 104)) , "switched off, the trunk is the whole cell again");
        c.False(off.Any(x => x.Profile != 0), "and nothing carries a box");
    }

    static void Boulders(Check c)
    {
        List<Quad> q = Quads(Mesh(Fixture((20, 20, On(Boulder, 101)))));
        var rock = In(q, 20, 20).Where(x => x.Profile == LodSubBlockProfiles.Boulder).ToList();
        c.Eq(5, rock.Count, "a boulder is a top and four sides");
        c.True(rock.Any(x => x.Face == LodPackedFace.Top && Near(x.Y0, 100.375f) && Near(x.X0, 20.0625f) && Near(x.X1, 20.9375f)),
            "its top is 6/16 up and 14/16 across");
        c.True(rock.Where(x => x.Face >= LodPackedFace.West).All(x => Near(x.Y0, 100) && Near(x.Y1, 100.375f)),
            "its sides stand 6/16 tall");
        c.True(In(q, 20, 20).Any(x => x.Profile == 0 && x.Face == LodPackedFace.Top && Near(x.Y0, 100)),
            "the ground keeps its top under it");

        // Under water it is still drawn, at its own height.
        var wet = Fixture((22, 22, new[] { LodSection.PackRun(Water, 103, 101), LodSection.PackRun(Boulder, 101, 100),
            LodSection.PackRun(Rock, 100, 0) }));
        c.True(Quads(Mesh(wet)).Any(x => x.Profile == LodSubBlockProfiles.Boulder && x.Face == LodPackedFace.Top
            && Near(x.Y0, 100.375f)), "a boulder under water keeps its top");
    }

    static void PalisadeWalls(Check c)
    {
        // A straight wall of north-edge stakes from x 5 to 12, two blocks tall, on open ground.
        var cols = new List<(int, int, ulong[])>();
        for (int x = 5; x <= 12; x++) cols.Add((x, 30, On(StripN, 102)));
        // A taller block just south of its west end: its north wall faces the stakes' open side.
        cols.Add((5, 31, Ground(102)));
        // Two parallel rows one cell apart.
        for (int x = 5; x <= 12; x++) { cols.Add((x, 40, On(StripN, 101))); cols.Add((x, 41, On(StripN, 101))); }
        // An outside corner on its own.
        cols.Add((50, 50, On(Corner, 101)));
        // A west-edge wall running along z.
        for (int z = 5; z <= 12; z++) cols.Add((20, z, On(StripW, 102)));
        List<Quad> q = Quads(Mesh(Fixture(cols.ToArray())));

        var wall = q.Where(x => x.Profile == LodSubBlockProfiles.StripNorth && x.Z0 >= 30 && x.Z1 <= 31).ToList();
        c.Eq(5, wall.Count, "a straight wall of stakes is five quads: two long sides, a top and two ends");
        c.True(wall.Any(x => x.Face == LodPackedFace.South && Near(x.Z0, 30.25f) && Near(x.X0, 5) && Near(x.X1, 13)),
            "its inner side stands 4/16 in from the edge and runs its whole length");
        c.True(q.Any(x => x.Profile == 0 && x.Face == LodPackedFace.North && Near(x.Z0, 31) && Near(x.Y1, 102)
                && x.X0 <= 5 && x.X1 >= 6),
            "the block beside the stakes' open side keeps its wall");
        c.Eq(5, q.Count(x => x.Profile == LodSubBlockProfiles.StripWest && x.X0 >= 20 && x.X1 <= 21),
            "the same wall turned along z is five quads too");
        c.Eq(2, q.Count(x => x.Profile == LodSubBlockProfiles.StripNorth && x.Face == LodPackedFace.Top
                && x.Z0 >= 40 && x.Z1 <= 42),
            "two rows side by side keep a top each, never one across the gap between them");
        var corner = In(q, 50, 50).Where(x => x.Profile != 0).ToList();
        c.True(corner.Count(x => x.Face == LodPackedFace.Top) == 2
                && corner.Any(x => x.Profile == LodSubBlockProfiles.LegNorthFromWest && Near(x.X0, 50.25f)),
            "an outside corner draws both legs, the second starting clear of the first");
    }

    static void PalisadeOnAChunkPlane(Check c)
    {
        var cols = new List<(int, int, ulong[])>();
        for (int x = 28; x <= 35; x++) cols.Add((x, 20, On(StripN, 101)));
        List<Quad> q = Quads(Mesh(Fixture(cols.ToArray())));
        c.Eq(2, q.Count(x => x.Profile == LodSubBlockProfiles.StripNorth
                && x.Face is LodPackedFace.West or LodPackedFace.East && Near(x.X0, 32)),
            "on a chunk plane the stakes on either side keep their ends, since vanilla may draw one side");
    }

    static void RuinSlabs(Check c)
    {
        LodSection s = Fixture(
            (56, 56, On(Upper, 101)), (55, 56, On(Half, 101)),
            (60, 40, On(SideW, 101)), (59, 40, Ground(101)), (61, 40, Ground(101)));
        List<Quad> q = Quads(Mesh(s));
        c.True(q.Any(x => x.Profile == LodSubBlockProfiles.UpperSlab && x.Face == LodPackedFace.West
                && Near(x.X0, 56) && Near(x.Y0, 100.5f) && Near(x.Y1, 101)),
            "an upper slab's side beside a bottom slab shows only its own half");
        c.True(q.Any(x => x.Profile == LodSubBlockProfiles.UpperSlab && x.Face == LodPackedFace.Bottom && Near(x.Y0, 100.5f)),
            "and its underside shows");
        c.True(In(q, 56, 56).Any(x => x.Profile == 0 && x.Face == LodPackedFace.Top && Near(x.Y0, 100)),
            "the ground under it keeps its top");
        c.False(q.Any(x => x.Profile == 0 && x.Face == LodPackedFace.East && Near(x.X0, 60) && x.Y1 > 100.5f),
            "a block beside a side slab's full face loses the wall the slab hides");
        c.True(q.Any(x => x.Profile == 0 && x.Face == LodPackedFace.West && Near(x.X0, 61) && Near(x.Y1, 101)),
            "a block beside its open half keeps its wall");

        MeshResult coarse = LodMesher.BuildMesh(new MeshJob
        {
            Key = LodWorld.SectionKey(1, 0, 0),
            Self = SectionSnapshot.Of(s),
            Neighbors = new SectionSnapshot?[8],
            HalfBlockLevels = 1,
        });
        c.False(Quads(coarse).Any(x => x.Profile != 0), "coarser levels, which get no table, carry no boxes");
    }

    /// <summary>
    /// An upper slab over a sealed pocket in solid rock: cave culling fills the pocket with the
    /// slab's palette entry, merged into its run. The filled cell is a whole cube (Sol); only the
    /// real cell is the slab.
    /// </summary>
    static void CaveFilledCell(Check c)
    {
        var cols = new List<(int, int, ulong[])>();
        for (int x = 40; x <= 44; x++)
            for (int z = 40; z <= 44; z++)
                cols.Add((x, z, x == 42 && z == 42
                    ? new[] { LodSection.PackRun(Rock, 60, 52), LodSection.PackRun(Upper, 52, 51), LodSection.PackRun(Rock, 50, 0) }
                    : Ground(60)));
        LodSection s = Fixture(cols.ToArray());
        SectionSnapshot snap = SectionSnapshot.Of(s, subBlocks: Table);
        var cave = LodCaveCull.Prepare(snap, new SectionSnapshot?[8], 0, 64);
        c.True(cave.Fills(42, 42, 50), "the fixture's pocket is filled");
        List<Quad> q = Quads(Mesh(s, caveReach: 64));
        c.False(q.Any(x => x.Profile == LodSubBlockProfiles.UpperSlab && x.Y0 < 51), "the filled cell draws no slab");
        c.True(In(q, 42, 42).Any(x => x.Profile == 0 && x.Face == LodPackedFace.Top && Near(x.Y0, 51)),
            "it is a whole cube, whose top shows under the real slab's raised floor");
    }

    /// <summary>
    /// Rock beside an upper slab whose sealed pocket below was filled into the slab's run: the
    /// filled cell covers the rock's wall as a cube would, so no wall is left through it (Sol).
    /// </summary>
    static void CaveFillBesideAWall(Check c)
    {
        var cols = new List<(int, int, ulong[])>();
        for (int x = 40; x <= 44; x++)
            for (int z = 40; z <= 44; z++)
                cols.Add((x, z, x == 42 && z == 42
                    ? new[] { LodSection.PackRun(Rock, 60, 52), LodSection.PackRun(Upper, 52, 51), LodSection.PackRun(Rock, 50, 0) }
                    : Ground(60)));
        List<Quad> q = Quads(Mesh(Fixture(cols.ToArray()), caveReach: 64));
        c.False(q.Any(x => x.Profile == 0 && x.Face is LodPackedFace.West or LodPackedFace.East
                && (Near(x.X0, 43) || Near(x.X0, 42)) && x.Z0 <= 42 && x.Z1 >= 43 && x.Y0 < 51 - 0.001f),
            "rock beside a filled cell under an upper slab draws no wall through the filled cell");
    }

    /// <summary>A trunk of a stem block and branch blocks above it is one slim pole, with leaf planes on or off (Sol).</summary>
    static void StemAndBranch(Check c)
    {
        LodSection s = Fixture((10, 10, new[] { LodSection.PackRun(Branch, 107, 104), LodSection.PackRun(Fruit, 104, 100),
            LodSection.PackRun(Rock, 100, 0) }));
        foreach (bool planes in new[] { false, true })
        {
            var wood = new bool[16];
            wood[FruitId] = wood[BranchId] = true;
            List<Quad> q = Quads(LodMesher.BuildMesh(new MeshJob
            {
                Key = LodWorld.SectionKey(0, 0, 0),
                Self = planes
                    ? SectionSnapshot.Of(s, leafPlanes: new bool[16], canopyWood: wood, subBlocks: Table)
                    : SectionSnapshot.Of(s, subBlocks: Table),
                Neighbors = new SectionSnapshot?[8],
                HalfBlockLevels = 1,
                SurfaceHalfBlocksOnly = true,
            }));
            string mode = planes ? " (leaf planes on)" : "";
            c.False(In(q, 10, 10).Any(x => x.Profile == 0 && x.Y1 > 100.001f),
                "no part of the trunk is a whole cube" + mode);
            c.True(In(q, 10, 10).Any(x => x.Profile == LodSubBlockProfiles.FruitPole && x.Face == LodPackedFace.Top && Near(x.Y0, 107)),
                "the branch block above the stem keeps the slim top" + mode);
        }
    }

    /// <summary>
    /// A fruit tree's wood by its captured axis (0.5.4-dev.37): sideways branches are the game's
    /// 4/16 bars, a stem is the pole wherever it stands, and the pole grows a stub toward each bar
    /// beside it, as vanilla's branch-ver does.
    /// </summary>
    static void FruitBranchBars(Check c)
    {
        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitBarX),
            SectionSnapshot.FruitWoodBox(LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitPole), "cherry:plain:x"),
            "wood growing along X is the bar along X");
        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitPole),
            SectionSnapshot.FruitWoodBox(LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitPole), "cherry:plain"),
            "wood captured before its axis keeps the legacy pole");
        c.Eq(LodSubBlockProfiles.Pack(LodSubBlockProfiles.Boulder),
            SectionSnapshot.FruitWoodBox(LodSubBlockProfiles.Pack(LodSubBlockProfiles.Boulder), "cherry:plain:x"),
            "an axis on anything but fruit wood changes nothing");

        // A stem 100..104 on the ground; at 103 a branch two blocks east, at 102 one block south;
        // a stem standing on a branch, off the ground, at (20, 20).
        LodSection s = Fixture(
            (10, 10, On(Stem, 104)),
            (11, 10, new[] { LodSection.PackRun(BarX, 104, 103), LodSection.PackRun(Rock, 100, 0) }),
            (12, 10, new[] { LodSection.PackRun(BarX, 104, 103), LodSection.PackRun(Rock, 100, 0) }),
            (10, 11, new[] { LodSection.PackRun(BarZ, 103, 102), LodSection.PackRun(Rock, 100, 0) }),
            (20, 20, new[] { LodSection.PackRun(Stem, 112, 110), LodSection.PackRun(Rock, 100, 0) }),
            (24, 24, new[] { LodSection.PackRun(OldWood, 106, 105), LodSection.PackRun(Rock, 100, 0) }));
        List<Quad> q = Quads(Mesh(s));

        c.False(In(q, 11, 10, 13).Any(x => x.Profile == 0 && x.Y1 > 100.001f), "a branch is never a whole cube");
        c.True(q.Any(x => x.Profile == LodSubBlockProfiles.FruitBarX && x.Face == LodPackedFace.Top
                && Near(x.Y0, 103.5f) && Near(x.X0, 11) && Near(x.X1, 13) && Near(x.Z0, 10.375f) && Near(x.Z1, 10.625f)),
            "two bars along X are one 4/16 top at 8/16 up their cells, end to end");
        c.True(q.Any(x => x.Profile == LodSubBlockProfiles.FruitBarZ && x.Face == LodPackedFace.West
                && Near(x.X0, 10.375f) && Near(x.Y0, 102.25f) && Near(x.Y1, 102.5f) && Near(x.Z0, 11) && Near(x.Z1, 12)),
            "a bar along Z runs the length of its cell, 4/16 to 8/16 up");

        var joins = q.Where(x => x.Profile >= LodSubBlockProfiles.FruitJoinWest && x.Profile <= LodSubBlockProfiles.FruitJoinSouth).ToList();
        c.True(joins.Any(x => x.Profile == LodSubBlockProfiles.FruitJoinEast && x.Face == LodPackedFace.Top
                && Near(x.Y0, 103.5f) && Near(x.X0, 10.6875f) && Near(x.X1, 11)),
            "the stem grows a stub from its side to the branch east of it, at the branch's height");
        c.True(joins.Any(x => x.Profile == LodSubBlockProfiles.FruitJoinSouth && x.Face == LodPackedFace.Top
                && Near(x.Y0, 102.5f) && Near(x.Z0, 10.6875f) && Near(x.Z1, 11)),
            "and to the branch south of it, at that one's height");
        c.False(joins.Any(x => x.Profile is LodSubBlockProfiles.FruitJoinWest or LodSubBlockProfiles.FruitJoinNorth),
            "and none where no branch grows");
        c.False(joins.Any(x => x.Y1 > 104.001f || (x.Profile == LodSubBlockProfiles.FruitJoinEast && x.Y0 < 103.249f)),
            "a stub only at the height of its branch");

        c.True(In(q, 20, 20).Any(x => x.Profile == LodSubBlockProfiles.FruitStem && x.Face == LodPackedFace.Top && Near(x.Y0, 112)),
            "a stem whose axis is known is the pole off the ground too");
        c.False(In(q, 20, 20).Any(x => x.Profile == 0 && x.Y1 > 100.001f), "with no cube left of it");
        c.False(In(q, 24, 24).Any(x => x.Profile != 0), "wood with no axis, off the ground, keeps its cube as before");
    }

    /// <summary>Half-top stakes side by side hide each other's ends: a straight wall is five quads (Sol: was 19).</summary>
    static void HalfTopWall(Check c)
    {
        var cols = new List<(int, int, ulong[])>();
        for (int x = 5; x <= 12; x++) cols.Add((x, 30, On(HalfTopN, 101)));
        List<Quad> q = Quads(Mesh(Fixture(cols.ToArray())));
        var wall = q.Where(x => x.Profile == LodSubBlockProfiles.StripNorthHalfTop).ToList();
        c.Eq(5, wall.Count, "a straight half-top wall is five quads");
        c.True(wall.All(x => x.Y1 - x.Y0 < 0.001f || (Near(x.Y0, 100) && Near(x.Y1, 100.625f))),
            "its sides stand 10/16 tall");
    }

    /// <summary>A palisade run crossing a horizontal chunk plane is cut there, each part capped (Sol).</summary>
    static void PalisadeAcrossAYPlane(Check c)
    {
        LodSection s = Fixture((30, 30, new[] { LodSection.PackRun(StripN, 98, 94), LodSection.PackRun(Rock, 94, 0) }),
            (40, 30, new[] { LodSection.PackRun(StripN, 104, 100), LodSection.PackRun(Rock, 100, 0) }));
        List<Quad> q = Quads(Mesh(s));
        c.True(In(q, 30, 30).Any(x => x.Profile == LodSubBlockProfiles.StripNorth && x.Face == LodPackedFace.Top && Near(x.Y0, 96))
                && In(q, 30, 30).Any(x => x.Profile == LodSubBlockProfiles.StripNorth && x.Face == LodPackedFace.Bottom && Near(x.Y0, 96)),
            "stakes running through y 96 have a top and an underside there");
        c.Eq(1, In(q, 40, 30).Count(x => x.Profile == LodSubBlockProfiles.StripNorth && x.Face == LodPackedFace.Top),
            "a run between chunk planes keeps one top");

        // Stakes from y 96 over a sealed pocket at 95, which cave culling fills with the stakes'
        // own entry: in vanilla, which may own the chunk below, the pocket is air (Sol).
        var cols = new List<(int, int, ulong[])>();
        for (int x = 48; x <= 52; x++)
            for (int z = 28; z <= 32; z++)
                cols.Add((x, z, x == 50 && z == 30
                    ? new[] { LodSection.PackRun(Rock, 100, 98), LodSection.PackRun(StripN, 98, 96), LodSection.PackRun(Rock, 95, 0) }
                    : Ground(100)));
        LodSection sealedPocket = Fixture(cols.ToArray());
        var cave = LodCaveCull.Prepare(SectionSnapshot.Of(sealedPocket, subBlocks: Table), new SectionSnapshot?[8], 0, 64);
        c.True(cave.Fills(50, 30, 95), "the fixture's pocket under the stakes is filled");
        c.True(In(Quads(Mesh(sealedPocket, caveReach: 64)), 50, 30).Any(x => x.Profile == LodSubBlockProfiles.StripNorth
                && x.Face == LodPackedFace.Bottom && Near(x.Y0, 96)),
            "stakes over a filled cell at a chunk plane keep their underside");

        // A side slab beside a filled cell at y 96, below and above the plane. The fill inherits
        // the slab's entry from the run above it, which must not hide the cap either (Sol).
        cols.Clear();
        for (int x = 48; x <= 56; x++)
            for (int z = 36; z <= 40; z++)
                cols.Add((x, z, Ground(100)));
        cols.Add((50, 38, new[] { LodSection.PackRun(Rock, 100, 97), LodSection.PackRun(SideW, 97, 96),
            LodSection.PackRun(SideW, 95, 94), LodSection.PackRun(Rock, 94, 0) }));
        cols.Add((54, 38, new[] { LodSection.PackRun(Rock, 100, 98), LodSection.PackRun(SideW, 98, 97),
            LodSection.PackRun(SideW, 96, 95), LodSection.PackRun(Rock, 95, 0) }));
        LodSection slabs = Fixture(cols.ToArray());
        cave = LodCaveCull.Prepare(SectionSnapshot.Of(slabs, subBlocks: Table), new SectionSnapshot?[8], 0, 64);
        c.True(cave.Fills(50, 38, 95) && cave.Fills(54, 38, 96), "the side-slab fixtures' pockets are filled");
        List<Quad> sq = Quads(Mesh(slabs, caveReach: 64));
        c.True(In(sq, 50, 38).Any(x => x.Profile == LodSubBlockProfiles.SlabWest && x.Face == LodPackedFace.Bottom && Near(x.Y0, 96)),
            "a side slab over a filled cell at a chunk plane keeps its underside");
        c.True(In(sq, 54, 38).Any(x => x.Profile == LodSubBlockProfiles.SlabWest && x.Face == LodPackedFace.Top && Near(x.Y0, 96)),
            "and one under a filled cell keeps its top");
    }

    /// <summary>
    /// A chiselled slab: the game carves it from the slab's own box (chiselShapeFromCollisionBox)
    /// and capture records it as its material, so it draws as that slab, the shape it started as.
    /// </summary>
    static void ChiselledSlab(Check c)
    {
        // An upper slab's voxels: x and z 0..16, y 8..16, all material 0.
        uint upperHalf = 0u | 8u << 4 | 0u << 8 | 15u << 12 | 15u << 16 | 15u << 20;
        c.Eq(UpperId, LodChiselStandIn.StandInFor(new[] { upperHalf }, new[] { UpperId }),
            "a chisel carved from an upper slab is recorded as that slab");
        c.True(Quads(Mesh(Fixture((56, 56, On(Upper, 101))))).Any(x => x.Profile == LodSubBlockProfiles.UpperSlab),
            "and drawn as its box");
    }

    /// <summary>
    /// Ownership across a section edge, which is a chunk plane: vanilla may draw either side, so a
    /// sub-block hides nothing across it, in either direction.
    /// </summary>
    static void SectionEdges(Check c)
    {
        // West section: an upper slab at its east edge (z 10) and west-edge stakes there (z 20).
        LodSection west = Fixture((63, 10, On(Upper, 101)), (63, 20, On(StripW, 102)));
        // East section: taller ground right across the plane from both.
        LodSection east = Fixture((0, 10, Ground(102)), (0, 20, Ground(102)));
        SectionSnapshot westSnap = SectionSnapshot.Of(west, subBlocks: Table);
        SectionSnapshot eastSnap = SectionSnapshot.Of(east, subBlocks: Table);

        var nbOfEast = new SectionSnapshot?[8];
        nbOfEast[0] = westSnap;
        List<Quad> q = Quads(LodMesher.BuildMesh(new MeshJob
        {
            Key = LodWorld.SectionKey(0, 1, 0), Self = eastSnap, Neighbors = nbOfEast,
            HalfBlockLevels = 1, SurfaceHalfBlocksOnly = true,
        }));
        c.True(q.Any(x => x.Profile == 0 && x.Face == LodPackedFace.West && Near(x.X0, 0) && x.Z0 <= 10 && x.Z1 >= 11
                && Near(x.Y0, 100) && Near(x.Y1, 102)),
            "ground across a section edge from an upper slab keeps its whole wall, the slab's half included");
        c.True(q.Any(x => x.Profile == 0 && x.Face == LodPackedFace.West && Near(x.X0, 0) && x.Z0 <= 20 && x.Z1 >= 21
                && Near(x.Y0, 100) && Near(x.Y1, 102)),
            "and across from stakes' open side");

        var nbOfWest = new SectionSnapshot?[8];
        nbOfWest[1] = eastSnap;
        List<Quad> w = Quads(LodMesher.BuildMesh(new MeshJob
        {
            Key = LodWorld.SectionKey(0, 0, 0), Self = westSnap, Neighbors = nbOfWest,
            HalfBlockLevels = 1, SurfaceHalfBlocksOnly = true,
        }));
        List<Quad> alone = Quads(Mesh(west));
        // A whole block across the plane is solid whoever draws it, so it hides the slab's outer
        // side as it would a cube's; the slab's other faces and the stakes are untouched.
        var lost = alone.Where(x => x.Profile != 0).Except(w).ToList();
        c.True(lost.Count == 1 && lost[0].Profile == LodSubBlockProfiles.UpperSlab && lost[0].Face == LodPackedFace.East
                && Near(lost[0].X0, 64),
            "ground across the edge hides only the upper slab's side pressed against it");
        c.False(w.Where(x => x.Profile != 0).Except(alone).Any(), "and adds nothing");
    }

    /// <summary>A horizontal chunk plane: a slab's top hides the block resting on it, except there.</summary>
    static void YChunkPlane(Check c)
    {
        LodSection s = Fixture(
            (30, 30, new[] { LodSection.PackRun(Rock, 98, 96), LodSection.PackRun(Upper, 96, 95), LodSection.PackRun(Rock, 95, 0) }),
            (40, 30, new[] { LodSection.PackRun(Rock, 103, 101), LodSection.PackRun(Upper, 101, 100), LodSection.PackRun(Rock, 100, 0) }));
        List<Quad> q = Quads(Mesh(s));
        c.True(In(q, 30, 30).Any(x => x.Profile == 0 && x.Face == LodPackedFace.Bottom && Near(x.Y0, 96)),
            "a block resting on an upper slab at a chunk plane keeps its underside");
        c.False(In(q, 40, 30).Any(x => x.Profile == 0 && x.Face == LodPackedFace.Bottom && Near(x.Y0, 101)),
            "elsewhere the slab's top hides it");
        c.True(In(q, 40, 30).Any(x => x.Profile == 0 && x.Face == LodPackedFace.Top && Near(x.Y0, 100)),
            "the ground under the slab's open lower half keeps its top");
    }

    /// <summary>
    /// A pocket reachable only through a sideways slab's open half. Cave culling counts the slab's
    /// whole cell as solid, so it may call the pocket sealed and fill it; either way, nothing seen
    /// through the open half may be a hole.
    /// </summary>
    static void OpeningBesideSideSlab(Check c)
    {
        var cols = new List<(int, int, ulong[])>();
        for (int x = 40; x <= 47; x++)
            for (int z = 40; z <= 47; z++)
                cols.Add((x, z, Ground(62)));
        // The slab, in the west half of its cell at y 60, roofed over.
        cols.Add((43, 43, new[] { LodSection.PackRun(Rock, 62, 61), LodSection.PackRun(SideW, 61, 60), LodSection.PackRun(Rock, 60, 0) }));
        // The pocket east of it, roofed over.
        cols.Add((44, 43, new[] { LodSection.PackRun(Rock, 62, 61), LodSection.PackRun(Rock, 60, 0) }));
        // Open sky south of the slab, so its open half reaches the outside.
        cols.Add((43, 44, Ground(60)));
        LodSection s = Fixture(cols.ToArray());
        SectionSnapshot snap = SectionSnapshot.Of(s, subBlocks: Table);
        var cave = LodCaveCull.Prepare(snap, new SectionSnapshot?[8], 0, 64);
        bool filled = cave.Fills(44, 43, 60);
        List<Quad> q = Quads(Mesh(s, caveReach: 64));
        bool wall = filled
            ? q.Any(x => x.Profile == 0 && x.Face == LodPackedFace.West && Near(x.X0, 44) && x.Z0 <= 43 && x.Z1 >= 44
                && x.Y0 <= 60 && x.Y1 >= 61)
            : q.Any(x => x.Profile == 0 && x.Face == LodPackedFace.West && Near(x.X0, 45) && x.Z0 <= 43 && x.Z1 >= 44
                && x.Y0 <= 60 && x.Y1 >= 61);
        c.True(wall, filled
            ? "the pocket behind a side slab's open half, filled as rock, shows its wall through the gap"
            : "the pocket behind a side slab's open half is drawn open, its far wall in place");
        c.True(q.Any(x => x.Profile == LodSubBlockProfiles.SlabWest && x.Face == LodPackedFace.East && Near(x.X0, 43.5f)),
            "and the slab's own inner side is drawn");
    }

    /// <summary>The expanded stream's corners, moved in on the CPU, match the packed record's decode, and every packed corner lies inside its cluster's bounds.</summary>
    static void DecodersAgree(Check c)
    {
        var cols = new List<(int, int, ulong[])> { (10, 10, On(Fruit, 104)), (20, 20, On(Boulder, 101)),
            (50, 50, On(Corner, 101)), (56, 56, On(Upper, 101)), (55, 56, On(Half, 101)), (60, 40, On(SideW, 101)) };
        for (int x = 5; x <= 12; x++) cols.Add((x, 30, On(StripN, 102)));
        MeshResult m = Mesh(Fixture(cols.ToArray()));

        var expanded = new List<string>();
        for (int quad = 0; quad < m.VertexCount / 4; quad++)
        {
            var corners = Enumerable.Range(0, 4).Select(v => (m.Xyz[quad * 12 + v * 3], m.Xyz[quad * 12 + v * 3 + 1],
                m.Xyz[quad * 12 + v * 3 + 2])).ToArray();
            expanded.Add(Key(corners));
        }
        var packed = new List<string>();
        uint[] w = m.ClusteredPackedOpaqueQuads;
        for (int quad = 0; quad < m.ClusteredPackedOpaqueQuadCount; quad++)
        {
            var corners = new (float, float, float)[4];
            int[] emitted = { 0, 1, 2, 5 };
            for (int v = 0; v < 4; v++)
            {
                LodPackedQuadFormat.DecodeVertex(w, quad, emitted[v], 1, out float x, out float y, out float z, out _);
                corners[v] = (x, y, z);
            }
            packed.Add(Key(corners));
        }
        expanded.Sort(StringComparer.Ordinal);
        packed.Sort(StringComparer.Ordinal);
        c.True(expanded.SequenceEqual(packed), "the expanded stream and the packed record put every corner in the same place");

        bool inside = true;
        foreach (LodPackedCluster cluster in m.PackedOpaqueClusters)
        {
            for (int quad = cluster.FirstQuad; quad < cluster.FirstQuad + cluster.QuadCount; quad++)
                for (int v = 0; v < LodPackedQuadFormat.VerticesPerQuad; v++)
                {
                    LodPackedQuadFormat.DecodeVertex(w, quad, v, 1, out float x, out float y, out float z, out _);
                    inside &= x >= cluster.MinX - 0.001f && x <= cluster.MaxX + 0.001f
                        && y >= cluster.MinY - 0.001f && y <= cluster.MaxY + 0.001f
                        && z >= cluster.MinZ - 0.001f && z <= cluster.MaxZ + 0.001f;
                }
        }
        c.True(inside, "every moved-in corner lies inside its cluster's bounds");
        c.True(Quads(m).All(x => x.Y0 >= m.Heights.Opaque.MinY - 0.001f && x.Y1 <= m.Heights.Opaque.MaxY + 0.001f), "and inside the section's height range");
    }

    static string Key((float X, float Y, float Z)[] corners) => string.Join(";",
        corners.Select(p => $"{MathF.Round(p.X, 3):0.000},{MathF.Round(p.Y, 3):0.000},{MathF.Round(p.Z, 3):0.000}")
            .OrderBy(s => s, StringComparer.Ordinal));
}
