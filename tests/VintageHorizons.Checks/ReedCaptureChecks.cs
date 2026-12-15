using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace VintageHorizons.Checks;

/// <summary>
/// Reeds at distance. Capture starts at the rain map, which passes through a block that lets rain
/// through, so a reed on land sat one block above where capture began; a reed in water shares its
/// cell with the water. Both were only ever captured under a tree. Everything else that lets rain
/// through must stay out, or every meadow rises by a block.
/// </summary>
public static class ReedCaptureChecks
{
    const int Soil = 10, Reed = 40, Water = 50, TallGrass = 60, Leaf = 70;

    public static void Run(Check c)
    {
        Capture(c);
        CrossedPlanes(c);
        SubmergedSlabs(c);
    }

    /// <summary>
    /// A slab on the sea floor shares its cell with the water, and the capture read answers the
    /// water, so the floor lost its slabs (owner, 2026-12-03). Where a run of liquid ends, the slab
    /// in its last cell takes the cell. Nothing else moves: not a slab above the water, not plain
    /// sea floor, not a column read without the table.
    /// </summary>
    static void SubmergedSlabs(Check c)
    {
        const int Slab = 80, Stone = 90, Flowing = 95;
        // 0: water 100-103 over a slab at 100. 1: one cell of water over a slab. 2: water over
        // soil. 3: a slab with no water. 4: water over a slab over a stone floor, no soil.
        // 5: flowing water 101-103 resting on one cell of still water over a slab.
        // 6: one cell of water over soil. 7: one cell of flowing water over a slab.
        // 8: a slab at the waterline over deeper water: water 98-100, soil below 98.
        // 9: two slabs stacked in water at 99 and 100, soil below.
        static int SolidAt(int lx, int y) => lx switch
        {
            9 => y == 100 || y == 99 ? Slab : y < 99 ? Soil : 0,
            0 or 1 or 7 => y == 100 ? Slab : y < 100 ? Soil : 0,
            8 => y == 100 ? Slab : y < 98 ? Soil : 0,
            2 or 6 => y < 100 ? Soil : 0,
            3 or 5 => y == 100 ? Slab : y < 100 ? Soil : 0,
            _ => y == 100 ? Slab : y < 100 ? Stone : 0,
        };
        static int FluidAt(int lx, int y) => lx switch
        {
            0 or 2 or 4 => y >= 100 && y <= 103 ? Water : 0,
            1 or 6 => y == 100 ? Water : 0,
            5 => y == 100 ? Water : y >= 101 && y <= 103 ? Flowing : 0,
            7 => y == 100 ? Flowing : 0,
            8 => y >= 98 && y <= 100 ? Water : 0,
            9 => y == 99 || y == 100 ? Water : 0,
            _ => 0,
        };

        var chunks = new IWorldChunk?[4];
        for (int cy = 0; cy < chunks.Length; cy++) chunks[cy] = LayeredChunk.Create(cy, SolidAt, FluidAt);
        var rain = new ushort[32 * 32];
        for (int lx = 0; lx <= 9; lx++) rain[lx] = (ushort)(lx is 1 or 3 or 6 or 7 or 8 or 9 ? 100 : 103);

        var table = new byte[Flowing + 1];
        table[Water] = LodBlockPolicy.LiquidBit;
        table[Flowing] = LodBlockPolicy.LiquidBit;
        table[Slab] = LodBlockPolicy.SubmergedHalfBit;
        var wetVariants = new string?[Flowing + 1];
        wetVariants[Water] = LodWetSlab.Prefix + "game:water-still-7";
        wetVariants[Flowing] = LodWetSlab.Prefix + "game:water-d-3";
        CaptureResult? Capture(byte[]? slabs, string?[]? wet = null) => LodWorker.Capture(new CaptureJob
        {
            Epoch = 1,
            SnowStateObserved = true,
            Chunks = chunks,
            RainMap = rain,
            SubmergedSlabs = slabs,
            WetVariants = wet,
        });
        static bool Holds(CaptureResult? result, int lx, params ulong[] runs) =>
            result?.RunsByColumn[LodSection.ColumnIndex(lx, 0)]?.SequenceEqual(runs) == true;

        CaptureResult? got = Capture(table);
        c.True(Holds(got, 0, LodSection.PackRun(Water, 104, 101), LodSection.PackRun(Slab, 101, 100),
                LodSection.PackRun(Soil, 100, 1)),
            "a slab under deep water keeps its cell, the water above it");
        c.True(Holds(got, 1, LodSection.PackRun(Water, 101, 100), LodSection.PackRun(Soil, 100, 1)),
            "a shallow shelf keeps its only cell of water: the slab may not take it");
        c.True(Holds(got, 5, LodSection.PackRun(Flowing, 104, 101), LodSection.PackRun(Slab, 101, 100),
                LodSection.PackRun(Soil, 100, 1)),
            "water split into runs still counts as water above the slab");
        c.True(Holds(got, 2, LodSection.PackRun(Water, 104, 100), LodSection.PackRun(Soil, 100, 1)),
            "water over plain ground is unchanged");
        c.True(Holds(got, 3, LodSection.PackRun(Slab, 101, 100), LodSection.PackRun(Soil, 100, 1)),
            "a slab on dry land is unchanged");
        c.True(Holds(got, 4, LodSection.PackRun(Water, 104, 101), LodSection.PackRun(Slab, 101, 100),
                LodSection.PackRun(Stone, 100, 1)),
            "a slab on a stone floor keeps its cell too");

        c.True(got?.RunVariants == null,
            "with no wet-slab table nothing carries a variant");

        // At the waterline (owner, 2026-12-03): the slab takes the cell and names its water.
        CaptureResult? wet = Capture(table, wetVariants);
        static string? VariantAt(CaptureResult? result, int lx, int yTop) =>
            result?.RunVariants != null
            && result.RunVariants.TryGetValue(LodChiselStandIn.RunKey(LodSection.ColumnIndex(lx, 0), yTop), out string? v)
                ? v : null;
        c.True(Holds(wet, 1, LodSection.PackRun(Slab, 101, 100), LodSection.PackRun(Soil, 100, 1)),
            "a slab at the waterline takes its cell from the water");
        c.True(ReferenceEquals(VariantAt(wet, 1, 101), wetVariants[Water]),
            "and carries its water as the table's own variant string");
        c.True(Holds(wet, 7, LodSection.PackRun(Slab, 101, 100), LodSection.PackRun(Soil, 100, 1))
                && ReferenceEquals(VariantAt(wet, 7, 101), wetVariants[Flowing]),
            "flowing water at the waterline is named as that liquid");
        c.True(Holds(wet, 8, LodSection.PackRun(Slab, 101, 100), LodSection.PackRun(Water, 100, 98),
                LodSection.PackRun(Soil, 98, 1)) && ReferenceEquals(VariantAt(wet, 8, 101), wetVariants[Water]),
            "a slab at the waterline over deeper water is found too, the water below it kept");
        c.True(Holds(wet, 9, LodSection.PackRun(Slab, 101, 100), LodSection.PackRun(Slab, 100, 99),
                LodSection.PackRun(Soil, 99, 1))
                && ReferenceEquals(VariantAt(wet, 9, 101), wetVariants[Water]) && VariantAt(wet, 9, 100) == null,
            "of two slabs stacked in water only the upper is at the waterline; the lower is the floor");
        c.True(Holds(got, 8, LodSection.PackRun(Water, 101, 98), LodSection.PackRun(Soil, 98, 1)),
            "without the wet-slab table that column is water, as before");
        c.True(Holds(wet, 6, LodSection.PackRun(Water, 101, 100), LodSection.PackRun(Soil, 100, 1))
                && VariantAt(wet, 6, 101) == null,
            "one cell of water over plain ground is unchanged");
        c.True(Holds(wet, 0, LodSection.PackRun(Water, 104, 101), LodSection.PackRun(Slab, 101, 100),
                LodSection.PackRun(Soil, 100, 1)) && VariantAt(wet, 0, 101) == null,
            "a slab under deep water is not marked wet: the water above fills its half");
        c.True(Holds(wet, 5, LodSection.PackRun(Flowing, 104, 101), LodSection.PackRun(Slab, 101, 100),
                LodSection.PackRun(Soil, 100, 1)) && VariantAt(wet, 5, 101) == null,
            "nor one under split water");
        c.True(Holds(wet, 3, LodSection.PackRun(Slab, 101, 100), LodSection.PackRun(Soil, 100, 1))
                && VariantAt(wet, 3, 101) == null,
            "a slab on dry land is never marked wet");

        CaptureResult? without = Capture(null);
        c.True(Holds(without, 0, LodSection.PackRun(Water, 104, 100), LodSection.PackRun(Soil, 100, 1)),
            "with no table the slab's cell is water, as it always was");

        Block water = new() { BlockMaterial = EnumBlockMaterial.Water };
        Block stone = new() { BlockMaterial = EnumBlockMaterial.Stone };
        Block slab = new()
        {
            BlockMaterial = EnumBlockMaterial.Stone,
            CollisionBoxes = new[] { new Vintagestory.API.MathTools.Cuboidf(0, 0, 0, 1, 0.5f, 1) },
        };
        Block cutReed = new BlockReeds
        {
            Code = new AssetLocation("game", "papyrus-harvested-free"),
            BlockMaterial = EnumBlockMaterial.Plant,
            CollisionBoxes = new[] { new Vintagestory.API.MathTools.Cuboidf(0, 0, 0, 1, 0.5f, 1) },
        };
        byte reedFlags = LodBlockPolicy.FlagsFor(cutReed);
        c.True((reedFlags & (LodPaletteEntry.FlagCrossed | LodPaletteEntry.FlagHalf))
                == (LodPaletteEntry.FlagCrossed | LodPaletteEntry.FlagHalf),
            "a cut reed is a half-tall crossed plant to the policy");
        byte[] built = LodBlockPolicy.SubmergedSlabTable(new Block?[] { water, stone, slab, null, cutReed }!);
        c.True(built.SequenceEqual(new byte[] { LodBlockPolicy.LiquidBit, 0, LodBlockPolicy.SubmergedHalfBit, 0, 0 }),
            "the table marks liquids and half-block terrain, not a cut reed");
        water.Code = new AssetLocation("game", "saltwater-still-7");
        slab.Code = new AssetLocation("game", "slab-sand");
        string?[] variants = LodWetSlab.VariantTable(new Block?[] { water, stone, slab, null, cutReed }!, built);
        c.True(variants.SequenceEqual(new[] { "wet:game:saltwater-still-7", null, null, null, null }),
            "every liquid, and only a liquid, has a wet-slab variant naming its code");
        water.Code = new AssetLocation("game", new string('w', 128 - "wet:game:".Length));
        c.Eq("wet:game:" + new string('w', 119), LodWetSlab.VariantTable(new Block?[] { water }!, built)[0],
            "a variant of exactly the store's cap is kept");
        water.Code = new AssetLocation("game", new string('w', 129 - "wet:game:".Length));
        c.Eq(null, LodWetSlab.VariantTable(new Block?[] { water }!, built)[0],
            "a liquid named past the store's cap gets no variant: its slabs stay water, and the section stays readable");

        // The real table at work: a cut reed in water stays water, as it always was.
        static int ReedSolid(int lx, int y) => y == 100 ? 1 : y < 100 ? 2 : 0;
        static int ReedFluid(int lx, int y) => y >= 100 && y <= 103 ? 0 + 3 : 0;
        var reedChunks = new IWorldChunk?[4];
        for (int cy = 0; cy < reedChunks.Length; cy++) reedChunks[cy] = LayeredChunk.Create(cy, ReedSolid, ReedFluid);
        var reedRain = new ushort[32 * 32];
        reedRain[0] = 103;
        byte[] real = LodBlockPolicy.SubmergedSlabTable(new Block?[] { null, cutReed, stone, water }!);
        CaptureResult? reedCapture = LodWorker.Capture(new CaptureJob
        {
            Epoch = 1, SnowStateObserved = true, Chunks = reedChunks, RainMap = reedRain, SubmergedSlabs = real,
        });
        c.True(Holds(reedCapture, 0, LodSection.PackRun(3, 104, 100), LodSection.PackRun(2, 100, 1)),
            "a cut reed under water is not taken for a slab");
    }

    /// <summary>
    /// A reed is two crossed planes at level 0, the height of the game's own far model, and a
    /// mat past it. It hides nothing: the ground keeps its top, and water keeps its surface.
    /// </summary>
    static void CrossedPlanes(Check c)
    {
        const byte Crossed = LodPaletteEntry.FlagCrossed | LodPaletteEntry.FlagCutout;

        var section = new LodSection();
        int soil = section.FindOrAddPaletteEntry(blockId: 1, color: 0x00806040, flags: 0);
        int cattail = section.FindOrAddPaletteEntry(blockId: 2, color: 0x00407030, flags: Crossed);
        int sedge = section.FindOrAddPaletteEntry(blockId: 3, color: 0x00507030,
            flags: Crossed | LodPaletteEntry.FlagHalf);
        int water = section.FindOrAddPaletteEntry(blockId: 4, color: 0x00C06030,
            flags: LodPaletteEntry.FlagWater);
        section.SetColumn(LodSection.ColumnIndex(10, 20), new[]
        {
            LodSection.PackRun(cattail, 11, 10), LodSection.PackRun(soil, 10, 1),
        });

        static int Count(MeshResult mesh, params LodPackedFace[] faces) =>
            Enumerable.Range(0, mesh.PackedOpaqueQuadCount)
                .Count(i => faces.Contains(LodPackedQuadFormat.FaceOf(mesh.PackedOpaqueQuads, i)));

        MeshResult near = LodMesher.BuildMesh(Fixtures.Job(section));
        c.Eq(1, Count(near, LodPackedFace.DiagonalRising), "one plane rises across the column");
        c.Eq(1, Count(near, LodPackedFace.DiagonalFalling), "and one falls across it");
        c.Eq(1, Count(near, LodPackedFace.Top), "the ground under a reed keeps its top");
        c.Eq(12.75f, near.Heights.Opaque.MaxY, "a reed stands 2.75 blocks tall");

        MeshResult far = LodMesher.BuildMesh(Fixtures.Job(section, LodWorld.SectionKey(1, 0, 0)));
        c.Eq(0, Count(far, LodPackedFace.DiagonalRising, LodPackedFace.DiagonalFalling),
            "coarser levels draw no planes");
        c.Eq(2, Count(far, LodPackedFace.Top), "they draw the ground and a mat of the reed's colour");
        c.Eq(10.25f, far.Heights.Opaque.MaxY, "and the mat lies a quarter block over the ground");

        section.Palette[cattail] = section.Palette[cattail] with { TextureSlot = 7 };
        MeshResult sheeted = LodMesher.BuildMesh(Fixtures.Job(section, emitTextureSlots: true));
        int plane = Enumerable.Range(0, sheeted.PackedOpaqueQuadCount)
            .First(i => LodPackedQuadFormat.FaceOf(sheeted.PackedOpaqueQuads, i) == LodPackedFace.DiagonalRising);
        int planeWord = plane * LodPackedQuadFormat.WordsPerQuad;
        c.True(LodPackedQuadFormat.IsTextured(sheeted.PackedOpaqueQuads[planeWord]),
            "with textures on, a plane carries the reed's sheet");
        c.Eq(7, LodPackedQuadFormat.TextureSlot(sheeted.PackedOpaqueQuads[planeWord + 2]),
            "and names the slot its block was given");

        var shorter = new LodSection();
        foreach ((int id, int color, byte flags) in new[] { (1, 0x00806040, (byte)0), (2, 0, Crossed), (3, 0, (byte)(Crossed | LodPaletteEntry.FlagHalf)) })
            shorter.FindOrAddPaletteEntry(id, color, flags);
        shorter.SetColumn(0, new[] { LodSection.PackRun(sedge, 11, 10), LodSection.PackRun(soil, 10, 1) });
        c.Eq(11.25f, LodMesher.BuildMesh(Fixtures.Job(shorter)).Heights.Opaque.MaxY,
            "sedge and cut reeds stand 1.25 blocks tall");

        // A fern: planes at level 0, opaque however it draws further out, and still thin cover there.
        const byte Fern = LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed | LodPaletteEntry.FlagHalf;
        var ferny = new LodSection();
        int ground = ferny.FindOrAddPaletteEntry(blockId: 1, color: 0x00806040, flags: 0);
        int fern = ferny.FindOrAddPaletteEntry(blockId: 2, color: 0x00407030, flags: Fern, textureSlot: 9);
        ferny.SetColumn(0, new[] { LodSection.PackRun(fern, 11, 10), LodSection.PackRun(ground, 10, 1) });

        MeshResult fernNear = LodMesher.BuildMesh(Fixtures.Job(ferny, emitTextureSlots: true));
        c.Eq(2, Count(fernNear, LodPackedFace.DiagonalRising, LodPackedFace.DiagonalFalling),
            "a fern is two planes at level 0");
        c.Eq(11.25f, fernNear.Heights.Opaque.MaxY, "and stands 1.25 blocks tall");
        int fernPlane = Enumerable.Range(0, fernNear.PackedOpaqueQuadCount).First(i =>
            LodPackedQuadFormat.FaceOf(fernNear.PackedOpaqueQuads, i) == LodPackedFace.DiagonalRising);
        int fernWord = fernPlane * LodPackedQuadFormat.WordsPerQuad;
        c.Eq(9, LodPackedQuadFormat.TextureSlot(fernNear.PackedOpaqueQuads[fernWord + 2]),
            "wearing its sheet though thin cover carries no texture");
        c.True(fernNear.PackedOpaqueQuads[fernWord + 2] >> 24 < 64,
            "and in the opaque alpha band, not the blended band of a mat");

        MeshResult fernFar = LodMesher.BuildMesh(Fixtures.Job(ferny, LodWorld.SectionKey(1, 0, 0)));
        c.Eq(0, Count(fernFar, LodPackedFace.DiagonalRising, LodPackedFace.DiagonalFalling),
            "a fern draws no planes past level 0");
        c.Eq(1, Count(fernFar, LodPackedFace.Top), "and the ground its own top there");
        c.True(fernFar.Heights.Water.MaxY >= 10f, "with its see-through mat where it always was");

        var wet = new LodSection();
        foreach ((int id, int color, byte flags) in new[] { (1, 0x00806040, (byte)0), (2, 0, Crossed), (3, 0, (byte)0), (4, 0x00C06030, LodPaletteEntry.FlagWater) })
            wet.FindOrAddPaletteEntry(id, color, flags);
        wet.SetColumn(0, new[]
        {
            LodSection.PackRun(cattail, 12, 11), LodSection.PackRun(water, 11, 10),
            LodSection.PackRun(soil, 10, 1),
        });
        MeshResult inWater = LodMesher.BuildMesh(Fixtures.Job(wet));
        c.Eq(12.75f, inWater.Heights.Opaque.MaxY, "a reed in water keeps its height above the bed");
        c.True(inWater.Heights.Water.MaxY >= 11f, "and the water under it keeps its surface");

        Span<uint> words = stackalloc uint[LodPackedQuadFormat.WordsPerQuad];
        LodPackedQuadFormat.Encode(words, LodPackedFace.DiagonalFalling, 3, 4, 1, 3.75f, 5, 6, 0, 0);
        LodPackedQuadFormat.DecodeVertex(words, 0, 0, 1, out float x, out float y, out float z, out _);
        c.True(x == 3 && y == 1 && z == 6, "a falling plane starts at the high Z corner");
        LodPackedQuadFormat.DecodeVertex(words, 0, 2, 1, out x, out y, out z, out _);
        c.True(x == 4 && y == 3.75f && z == 5, "and runs to the low Z corner at its top");
    }

    static void Capture(Check c)
    {
        bool[] table = LodBlockPolicy.ReedTable(new Block?[] { new Block(), new BlockReeds(), null }!);
        c.True(table.SequenceEqual(new[] { false, true, false }), "the table marks reeds by the engine's class");

        // The solid layer, then the fluid layer, of the column at lx.
        static int SolidAt(int lx, int y)
        {
            if (lx is 2 or 3) return y <= 99 ? Soil : lx == 2 && y == 100 ? Reed : 0;
            if (y <= 100) return Soil;
            if (y == 101) return lx switch { 0 or 4 => Reed, 1 => TallGrass, _ => 0 };
            return lx == 4 && y == 105 ? Leaf : 0;
        }
        static int FluidAt(int lx, int y) => lx is 2 or 3 && y == 100 ? Water : 0;

        var chunks = new IWorldChunk?[4];
        for (int cy = 0; cy < chunks.Length; cy++) chunks[cy] = LayeredChunk.Create(cy, SolidAt, FluidAt);

        var rain = new ushort[32 * 32];
        for (int lx = 0; lx <= 3; lx++) rain[lx] = 100;
        rain[4] = 105;

        CaptureResult? Capture(bool[]? reeds) => LodWorker.Capture(new CaptureJob
        {
            Epoch = 1,
            SnowStateObserved = true,
            Chunks = chunks,
            RainMap = rain,
            Reeds = reeds,
        });
        static bool Holds(CaptureResult? result, int lx, params ulong[] runs) =>
            result?.RunsByColumn[LodSection.ColumnIndex(lx, 0)]?.SequenceEqual(runs) == true;

        var reeds = new bool[Leaf + 1];
        reeds[Reed] = true;
        CaptureResult? got = Capture(reeds);

        c.True(Holds(got, 0, LodSection.PackRun(Reed, 102, 101), LodSection.PackRun(Soil, 101, 1)),
            "a reed on land stands one block above the rain map and is captured");
        c.True(Holds(got, 1, LodSection.PackRun(Soil, 101, 1)),
            "tall grass above the rain map stays out, so a meadow keeps its height");
        c.True(Holds(got, 2, LodSection.PackRun(Reed, 102, 101), LodSection.PackRun(Water, 101, 100),
                LodSection.PackRun(Soil, 100, 1)),
            "a reed in water stands on the surface, and the water keeps its cell");
        c.True(Holds(got, 3, LodSection.PackRun(Water, 101, 100), LodSection.PackRun(Soil, 100, 1)),
            "open water beside it is still water");
        c.True(Holds(got, 4, LodSection.PackRun(Leaf, 106, 105), LodSection.PackRun(Reed, 102, 101),
                LodSection.PackRun(Soil, 101, 1)),
            "a reed under a tree is captured as it always was");

        CaptureResult? without = Capture(null);
        c.True(Holds(without, 0, LodSection.PackRun(Soil, 101, 1))
            && Holds(without, 2, LodSection.PackRun(Water, 101, 100), LodSection.PackRun(Soil, 100, 1)),
            "with no table a column captures exactly as it did before reeds");
    }

    /// <summary>Just enough of IWorldChunk for capture, answering each block layer as the game does.</summary>
    public class LayeredChunk : DispatchProxy
    {
        int chunkY;
        System.Func<int, int, int>? solidAt, fluidAt;

        public static IWorldChunk Create(int chunkY, System.Func<int, int, int> solidAt,
            System.Func<int, int, int> fluidAt)
        {
            IWorldChunk chunk = DispatchProxy.Create<IWorldChunk, LayeredChunk>();
            var proxy = (LayeredChunk)(object)chunk;
            proxy.chunkY = chunkY;
            proxy.solidAt = solidAt;
            proxy.fluidAt = fluidAt;
            return chunk;
        }

        int Read(int index, int layer)
        {
            int lx = index % 32, y = chunkY * 32 + index / (32 * 32);
            int solid = solidAt!(lx, y), fluid = fluidAt!(lx, y);
            return layer == BlockLayersAccess.Solid ? solid : fluid != 0 ? fluid : solid;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IWorldChunk.UnpackAndReadBlock) => Read((int)args![0]!, (int)args![1]!),
            nameof(IWorldChunk.Unpack_AndReadLight) => ChiselStandInChecks.ProxyChunk.NoLight(args!),
            "get_" + nameof(IWorldChunk.Disposed) => false,
            "get_" + nameof(IWorldChunk.Empty) => false,
            _ => throw new NotSupportedException("capture reached for IWorldChunk." + targetMethod?.Name),
        };
    }
}
