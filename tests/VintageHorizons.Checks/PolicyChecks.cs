using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VintageHorizons.Checks;

/// <summary>
/// How a block is classified for LOD. Shared by both sides deliberately: a section
/// captured by a server and one captured by a client must agree about what counts as
/// terrain, or the same ground looks different depending on who saw it first.
/// </summary>
public static class PolicyChecks
{
    public static void Run(Check c)
    {
        Materials(c);
        GroundCover(c);
        FernTree(c);
        HalfBlocks(c);
        Degenerate(c);
        BranchyLeavesLookLikeLeaves(c);
        SeeThroughGlacierIce(c);
    }

    /// <summary>
    /// Glacier ice is drawn see-through by the game and as a solid cube here, so its distant
    /// colour is its texture's at the texture's own opacity (owner's paired shots, 2026-12-02).
    /// Both forms - the mountain layer and the block a player places after breaking it. Packed
    /// glacier ice is opaque; lake ice is dimmed the same way (owner's shots, 2026-12-04) but is
    /// not glacier for the seam table.
    /// </summary>
    static void SeeThroughGlacierIce(Check c)
    {
        c.True(IsGlacier("game", "glacierice", EnumChunkRenderPass.Transparent),
            "glacier ice on a mountain is see-through glacier ice");
        c.True(IsGlacier("game", "ice-glacier", EnumChunkRenderPass.Transparent),
            "so is the glacier ice a player places after breaking it (a lake-ice class)");
        c.False(IsGlacier("game", "packedglacierice", EnumChunkRenderPass.Opaque),
            "packed glacier ice is opaque and keeps its colour");
        c.False(IsGlacier("game", "ice-packedglacier", EnumChunkRenderPass.Opaque),
            "so does placed packed glacier ice");
        c.False(IsGlacier("game", "lakeice", EnumChunkRenderPass.Transparent),
            "lake ice is not glacier ice for the seam table");
        c.True(LodBlockPolicy.IsSeeThroughIce(IceBlock("game", "lakeice", EnumChunkRenderPass.Transparent)),
            "but it is see-through ice for its colour");
        c.True(LodBlockPolicy.IsSeeThroughIce(IceBlock("game", "glacierice", EnumChunkRenderPass.Transparent)),
            "as glacier ice is");
        c.False(LodBlockPolicy.IsSeeThroughIce(IceBlock("game", "lakeice", EnumChunkRenderPass.Opaque)),
            "a lake ice block a mod made opaque draws as its paint");
        c.False(LodBlockPolicy.IsSeeThroughIce(IceBlock("othermod", "lakeice", EnumChunkRenderPass.Transparent)),
            "another mod's block of the same name is not assumed to be vanilla's");
        c.False(LodBlockPolicy.IsSeeThroughIce(IceBlock("game", "packedglacierice", EnumChunkRenderPass.Opaque)),
            "packed glacier ice is not see-through ice");
        Block bakedLake = TexturedIce("game", "lakeice", EnumChunkRenderPass.Transparent,
            ("all", "game", "block/liquid/ice/lake1"));
        bakedLake.Textures["all"].Alternates = new[] { 2, 3 }
            .Select(n => new CompositeTexture(new AssetLocation("game", "block/liquid/ice/lake" + n)))
            .ToArray();
        c.True(LodBlockPolicy.IsSeeThroughIce(bakedLake), "lake ice as the game bakes it, alternates and all");
        c.False(LodBlockPolicy.SeeThroughGlacierIceTable(new Block[] { bakedLake })[0],
            "and the seam table still leaves it out");
        c.False(IsGlacier("game", "glacierice", EnumChunkRenderPass.Opaque),
            "a glacier block a mod made opaque draws as its paint");
        c.False(IsGlacier("othermod", "glacierice", EnumChunkRenderPass.Transparent),
            "another mod's block of the same name is not assumed to be vanilla's");
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(new Block { RenderPass = EnumChunkRenderPass.Transparent }),
            "a block with no code is not glacier ice");

        // Terrain Slabs 1.0.17 (owner's world): its half block of glacier ice is its own code,
        // class BlockGlacierIceSlab, transparent, every face the game's glacier texture, and a
        // bottom-half collision box. Missed by the code rule, it drew bright steps along glaciers.
        Block slab = TexturedIce("terrainslabs", "glacierice-game", EnumChunkRenderPass.Transparent,
            ("all", "game", "block/liquid/ice/glacier*"));
        slab.CollisionBoxes = new[] { new Cuboidf(0f, 0f, 0f, 1f, 0.5f, 1f) };
        c.True(LodBlockPolicy.IsSeeThroughGlacierIce(slab), "a slab mod's glacier ice half block is glacier ice");
        c.Eq(LodPaletteEntry.FlagHalf, LodBlockPolicy.FlagsFor(slab), "and it still draws half a block tall");
        c.Eq(Rgb(128, 152, 169), VintageHorizonsModSystem.TextureColorFor(slab, unchecked((int)0xFF405060),
                new VintageHorizonsModSystem.TextureMean(183f, 217f, 241f, 179f / 255f)),
            "at the same colour as the full block, which its walls share through the one texture");

        // The slab as the game hands it over: texture collection bakes glacier* in place into
        // glacier1 with the other three as alternates, on every face the loader expanded. That
        // is no longer a plain texture, so the code has to carry it (Sol, review round 3).
        Block baked = TexturedIce("terrainslabs", "glacierice-game", EnumChunkRenderPass.Transparent,
            ("all", "game", "block/liquid/ice/glacier1"), ("up", "game", "block/liquid/ice/glacier1"),
            ("north", "game", "block/liquid/ice/glacier1"));
        foreach (CompositeTexture face in baked.Textures.Values)
        {
            face.Alternates = new[] { 2, 3, 4 }
                .Select(n => new CompositeTexture(new AssetLocation("game", "block/liquid/ice/glacier" + n)))
                .ToArray();
        }
        c.False(baked.Textures["all"].IsBasic(), "the fixture really is the baked form, alternates and all");
        c.True(LodBlockPolicy.IsSeeThroughGlacierIce(baked), "the baked slab is glacier ice");
        c.Eq(Rgb(128, 152, 169), VintageHorizonsModSystem.TextureColorFor(baked, unchecked((int)0xFF405060),
                new VintageHorizonsModSystem.TextureMean(183f, 217f, 241f, 179f / 255f)),
            "and its palette colour is dimmed like the full block's");
        c.True(LodBlockPolicy.SeeThroughGlacierIceTable(new Block[] { baked })[0],
            "and the seam table marks it");
        Block bakedElsewhere = TexturedIce("othermod", "glacierslab", EnumChunkRenderPass.Transparent,
            ("all", "game", "block/liquid/ice/glacier1"));
        bakedElsewhere.Textures["all"].Alternates = baked.Textures["all"].Alternates;
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(bakedElsewhere),
            "another mod's baked glacier* is not compared yet, so it is left at its paint");
        c.True(LodBlockPolicy.IsSeeThroughGlacierIce(TexturedIce("othermod", "glacierstep",
                EnumChunkRenderPass.Transparent, ("all", "game", "block/liquid/ice/glacier1"),
                ("up", "game", "block/liquid/ice/glacier1"), ("north", "game", "block/liquid/ice/glacier1"))),
            "beyond the named codes, a block wearing one plain glacier picture on whichever faces the loader expanded");
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(TexturedIce("othermod", "twoglaciers",
                EnumChunkRenderPass.Transparent, ("up", "game", "block/liquid/ice/glacier1"),
                ("sides", "game", "block/liquid/ice/glacier2"))),
            "two different glacier pictures could leave the walls at their own, undimmed colour");
        Block turned = TexturedIce("othermod", "turnedwalls", EnumChunkRenderPass.Transparent,
            ("up", "game", "block/liquid/ice/glacier1"), ("sides", "game", "block/liquid/ice/glacier1"));
        turned.Textures["sides"].Rotation = 90;
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(turned),
            "the same picture turned on the walls bakes under its own name, so it is not the one picture");
        Block overlaid = TexturedIce("othermod", "overlaid", EnumChunkRenderPass.Transparent,
            ("all", "game", "block/liquid/ice/glacier1"));
        overlaid.Textures["all"].Alpha = 128;
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(overlaid),
            "nor is one drawn at another opacity");
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(TexturedIce("terrainslabs", "packedglacierice-game",
                EnumChunkRenderPass.Opaque, ("all", "game", "block/liquid/ice/packedglacier*"))),
            "the packed glacier slab is opaque, and its texture is not glacier ice either");
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(TexturedIce("othermod", "packedslab",
                EnumChunkRenderPass.Transparent, ("all", "game", "block/liquid/ice/packedglacier1"))),
            "packed glacier's texture is not glacier ice, see-through or not");
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(TexturedIce("othermod", "mixed",
                EnumChunkRenderPass.Transparent, ("up", "game", "block/liquid/ice/glacier1"),
                ("sides", "game", "block/stone/rock/granite1"))),
            "a block with glacier on one face only may take its colour from another");
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(TexturedIce("othermod", "lakeslab",
                EnumChunkRenderPass.Transparent, ("all", "game", "block/liquid/ice/lake*"))),
            "lake ice's texture is not glacier ice");
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(TexturedIce("othermod", "ownice",
                EnumChunkRenderPass.Transparent, ("all", "othermod", "block/liquid/ice/glacier1"))),
            "a mod's own picture at the same path is not the game's");
        c.False(LodBlockPolicy.IsSeeThroughGlacierIce(TexturedIce("terrainslabs", "glacierice-game",
                EnumChunkRenderPass.Opaque, ("all", "game", "block/liquid/ice/glacier*"))),
            "and a glacier slab a mod made opaque draws as its paint");

        bool[] table = LodBlockPolicy.SeeThroughGlacierIceTable(new Block[]
        {
            null!, IceBlock("game", "glacierice", EnumChunkRenderPass.Transparent), slab,
            IceBlock("game", "packedglacierice", EnumChunkRenderPass.Opaque),
        });
        c.True(table.SequenceEqual(new[] { false, true, true, false }),
            "the mesher's table marks both glaciers by id, and an empty id is nothing");

        // Vanilla 1.22.7's glacier1.png: every pixel alpha 179, colour 183, 217, 241.
        var glacier = new VintageHorizonsModSystem.TextureMean(183f, 217f, 241f, 179f / 255f);
        VintageHorizonsModSystem.TextureMean seen = VintageHorizonsModSystem.SeenThrough(glacier);
        c.Near(183.0 * 179 / 255, seen.R, 1e-3, "red at the texture's own opacity, about 0.70x its paint");
        c.Near(217.0 * 179 / 255, seen.G, 1e-3, "green likewise");
        c.Near(241.0 * 179 / 255, seen.B, 1e-3, "blue likewise");
        c.Near(glacier.Coverage, seen.Coverage, 0, "coverage is carried, not applied twice");

        var opaque = new VintageHorizonsModSystem.TextureMean(183f, 217f, 241f, 1f);
        c.True(VintageHorizonsModSystem.SeenThrough(opaque) == opaque, "a fully opaque texture is unchanged");

        // The decision StableColorOf actually makes, packed as the palette stores it: opaque,
        // red in the low byte. Each block against its OWN mean: packed glacier orders the same
        // colours differently across its four textures, so their means need not match.
        int glacierColor = Rgb(128, 152, 169); // 183, 217, 241 at 179/255, rounded
        c.Eq(glacierColor, PaletteColor("glacierice", EnumChunkRenderPass.Transparent, glacier),
            "glacier ice on a mountain is stored at its texture's opacity");
        c.Eq(glacierColor, PaletteColor("ice-glacier", EnumChunkRenderPass.Transparent, glacier),
            "and so is glacier ice a player placed");
        var packed = new VintageHorizonsModSystem.TextureMean(182f, 216f, 241f, 1f);
        c.Eq(Rgb(182, 216, 241), PaletteColor("packedglacierice", EnumChunkRenderPass.Opaque, packed),
            "packed glacier ice keeps its texture colour");
        c.Eq(Rgb(182, 216, 241), PaletteColor("ice-packedglacier", EnumChunkRenderPass.Opaque, packed),
            "as does placed packed glacier ice");
        // Vanilla 1.22.7's lake1.png: every pixel alpha 149, mean colour about 168, 184, 195.
        var lake = new VintageHorizonsModSystem.TextureMean(168f, 184f, 195f, 149f / 255f);
        c.Eq(Rgb(98, 108, 114), PaletteColor("lakeice", EnumChunkRenderPass.Transparent, lake),
            "lake ice is stored at its texture's opacity, about 0.58x its paint");
        c.Eq(Rgb(168, 184, 195), PaletteColor("lakeice", EnumChunkRenderPass.Opaque, lake),
            "unless a mod made it opaque");

        const int sampled = unchecked((int)0xFF405060);
        c.Eq(sampled, PaletteColor("glacierice", EnumChunkRenderPass.Transparent, null),
            "with no readable texture the sampled colour stands, for the placeholder repair to judge");
        c.Eq(sampled, PaletteColor("glacierice", EnumChunkRenderPass.Transparent,
                new VintageHorizonsModSystem.TextureMean(0f, 0f, 0f, 0f)),
            "a texture that covers nothing is no answer either");
    }

    static int PaletteColor(string path, EnumChunkRenderPass pass, VintageHorizonsModSystem.TextureMean? mean) =>
        VintageHorizonsModSystem.TextureColorFor(IceBlock("game", path, pass),
            unchecked((int)0xFF405060), mean);

    static int Rgb(int r, int g, int b) => unchecked((int)0xFF000000) | b << 16 | g << 8 | r;

    static bool IsGlacier(string domain, string path, EnumChunkRenderPass pass) =>
        LodBlockPolicy.IsSeeThroughGlacierIce(IceBlock(domain, path, pass));

    static Block IceBlock(string domain, string path, EnumChunkRenderPass pass) => new()
    {
        BlockMaterial = EnumBlockMaterial.Ice,
        Code = new AssetLocation(domain, path),
        RenderPass = pass,
    };

    static Block TexturedIce(string domain, string path, EnumChunkRenderPass pass,
        params (string Face, string Domain, string Path)[] textures)
    {
        Block block = IceBlock(domain, path, pass);
        block.Textures = new Dictionary<string, CompositeTexture>();
        foreach (var (face, textureDomain, texturePath) in textures)
            block.Textures[face] = new CompositeTexture(new AssetLocation(textureDomain, texturePath));
        return block;
    }

    /// <summary>
    /// Branchy leaves carry no colour map of their own - vanilla tints them inside their shape -
    /// so at distance they are drawn as the plain leaves of the same tree and variant.
    /// </summary>
    static void BranchyLeavesLookLikeLeaves(Check c)
    {
        c.Eq("leaves-grown3-redwood", LodBlockPolicy.PlainLeavesCodeFor("leavesbranchy-grown3-redwood"),
            "a branchy redwood leaf is drawn as the plain redwood leaf of the same variant");
        c.Eq("leaves-grown-birch", LodBlockPolicy.PlainLeavesCodeFor("leavesbranchystatic-grown-birch"),
            "the static birch variant too, not misread as branchy with a 'static' prefix");
        c.Eq(null, LodBlockPolicy.PlainLeavesCodeFor("leaves-grown-oak"), "plain leaves keep their own look");
        c.Eq(null, LodBlockPolicy.PlainLeavesCodeFor("leavesnarrow-grown-cypress-1"),
            "narrow leaves have a colour map of their own and keep it");
        c.Eq(null, LodBlockPolicy.PlainLeavesCodeFor("leavesbranchy-"), "a bare prefix names no twin");
        c.Eq(null, LodBlockPolicy.PlainLeavesCodeFor(null), "nor does a block with no code");
    }

    static void Materials(Check c)
    {
        c.Eq(LodPaletteEntry.FlagWater, Flags(EnumBlockMaterial.Water, "water-still-7"), "water is translucent");
        c.Eq(LodPaletteEntry.FlagWater, Flags(EnumBlockMaterial.Lava, "lava-still-7"), "lava uses the water path");
        c.Eq((byte)0, Flags(EnumBlockMaterial.Ice, "lakeice"),
            "lake ice is solid terrain rather than liquid-depth water");
        c.Eq((byte)0, Flags(EnumBlockMaterial.Ice, "glacierice"),
            "transparent glacier ice is solid terrain rather than liquid-depth water");
        c.Eq((byte)0, Flags(EnumBlockMaterial.Ice, "packedglacierice"),
            "opaque packed glacier ice is solid terrain rather than liquid-depth water");
        c.Eq(LodPaletteEntry.FlagSnowLayer, Flags(EnumBlockMaterial.Snow, "snowlayer-3"),
            "vanilla snow is retained as coverage rather than ordinary terrain");

        // Not terrain at all, so it never becomes geometry.
        c.Eq(LodPaletteEntry.FlagSkip, Flags(EnumBlockMaterial.Fire, "fire"), "fire is skipped");
        c.Eq(LodPaletteEntry.FlagSkip, Flags(EnumBlockMaterial.Meta, "meta-invisible"), "meta blocks are skipped");

        c.Eq((byte)0, Flags(EnumBlockMaterial.Stone, "rock-granite"), "stone is ordinary opaque terrain");
        c.Eq((byte)0, Flags(EnumBlockMaterial.Soil, "soil-medium-normal"), "soil is ordinary opaque terrain");
        c.Eq((byte)0, Flags(EnumBlockMaterial.Wood, "log-grown-pine-ud"), "wood is ordinary opaque terrain");
    }

    /// <summary>
    /// Sparse ground cover renders as a pale grey blob when drawn as a solid cube, because
    /// its texture averages toward its transparent pixels. Not all plants qualify: skipping
    /// every plant was tried and flattened the landscape, and dense cover like grass reads
    /// fine as solid colour.
    /// </summary>
    static void GroundCover(Check c)
    {
        c.Eq((byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed), Flags(EnumBlockMaterial.Plant, "flower-forgetmenot"), "flowers are thin past level 0 and may stand at it");
        c.Eq((byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed | LodPaletteEntry.FlagHalf),
            Flags(EnumBlockMaterial.Plant, "fern-normal"),
            "ferns are thin past level 0, and short crossed planes at it");
        c.Eq((byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed),
            Flags(EnumBlockMaterial.Plant, "tallfern-normal"), "tall ferns are tall crossed planes");

        c.Eq(LodPaletteEntry.FlagThin, Flags(EnumBlockMaterial.Plant, "tallgrass-tall"),
            "tall grass lies flat: capture only reaches it under trees, where a cube stood out");
        c.Eq((byte)0, Flags(EnumBlockMaterial.Plant, "seaweed-top"), "unlisted plants stay solid");
    }

    /// <summary>
    /// "fern" is a prefix of "ferntree", and a ferntree is an actual tree. The material
    /// guard is the only thing that stops the prefix match from turning every ferntree
    /// trunk into a quarter-block mat - the prefix list alone would classify it as cover.
    /// </summary>
    static void FernTree(Check c)
    {
        c.Eq((byte)0, Flags(EnumBlockMaterial.Wood, "ferntree-grown-medium"),
            "a ferntree is opaque wood, not ground cover");
        c.Eq((byte)0, Flags(EnumBlockMaterial.Wood, "fern-something-wooden"),
            "the material guard, not the prefix list, is what protects wood");

        // And the guard is genuinely load-bearing: the same code path with material Plant
        // does match the prefix. If someone removes the material check thinking the prefix
        // list is enough, this pair is what shows the difference.
        c.Eq(LodPaletteEntry.FlagThin, Flags(EnumBlockMaterial.Plant, "ferntree-grown-medium"),
            "the same code as a plant would be treated as cover");
    }

    /// <summary>
    /// Terrain-slab mods replace the top block of a smoothed step with a half-height block.
    /// Nothing here knows their names: the rule is the block's own shape, so it catches a
    /// slab whatever a mod calls it and catches a shallow snow layer for free.
    ///
    /// The failure that matters is the false positive. Anything narrower than its cell -
    /// a fence post, a torch, a plant stem - would sink a whole column of distant ground
    /// half a block if it were treated as terrain half a block tall.
    /// </summary>
    static void HalfBlocks(Check c)
    {
        c.Eq(LodPaletteEntry.FlagHalf, Shaped(EnumBlockMaterial.Soil, "soil-low-normal", 0f, 0.5f),
            "a bottom half-slab of soil is half a block tall");
        c.Eq(LodPaletteEntry.FlagHalf, Shaped(EnumBlockMaterial.Stone, "rock-granite", 0f, 0.5f),
            "so is a slab of rock");
        c.Eq(LodPaletteEntry.FlagSnowLayer, Shaped(EnumBlockMaterial.Snow, "snowlayer-3", 0f, 0.375f),
            "a shallow snow layer is appearance rather than half-block terrain");

        c.Eq((byte)0, Shaped(EnumBlockMaterial.Soil, "soil-low-normal", 0f, 1f),
            "a full block is unchanged");
        c.Eq(LodPaletteEntry.FlagSnowLayer, Shaped(EnumBlockMaterial.Snow, "snowlayer-6", 0f, 0.75f),
            "deep snow is the same coverage material rather than a full terrain block");
        c.Eq((byte)0, Shaped(EnumBlockMaterial.Stone, "rock-granite", 0.5f, 1f),
            "a TOP slab keeps its full height: its top face is where the ground is");

        // Narrow things. Each of these is half a block tall or less and none of them is
        // half a block of terrain.
        c.Eq((byte)0, Boxed(EnumBlockMaterial.Wood, "fence-section", 0.4f, 0f, 0.4f, 0.6f, 0.5f, 0.6f),
            "a post is not a slab, however short it is");
        c.Eq((byte)0, Boxed(EnumBlockMaterial.Stone, "rock-granite", 0f, 0f, 0f, 0.5f, 0.5f, 1f),
            "half a block wide is not half a block tall");

        // Water keeps its own classification: it is answered before the shape test, and a
        // half-height water surface is not something this mod draws.
        c.Eq(LodPaletteEntry.FlagWater, Shaped(EnumBlockMaterial.Water, "water-still-3", 0f, 0.5f),
            "a shallow water block is still water, not a slab");

        var covered = new Block
        {
            BlockMaterial = EnumBlockMaterial.Soil,
            Code = new AssetLocation("game", "soil-medium-snow"),
            Variant = new Vintagestory.API.Util.RelaxedReadOnlyDictionary<string, string>(
                new Dictionary<string, string> { ["cover"] = "snow" }),
        };
        c.Eq(LodPaletteEntry.FlagSnowCovered, LodBlockPolicy.FlagsFor(covered),
            "vanilla's cover variant marks an in-place snow-covered surface");
    }

    static void Degenerate(Check c)
    {
        // Code is null on a block that failed to resolve. Classification must survive it,
        // because a modded install is exactly where this happens and exactly where the
        // purple-block reports come from.
        c.NoThrow(() => LodBlockPolicy.FlagsFor(new Block { BlockMaterial = EnumBlockMaterial.Plant }),
            "a block with no code does not throw");
        c.Eq((byte)0, LodBlockPolicy.FlagsFor(new Block { BlockMaterial = EnumBlockMaterial.Plant }),
            "a plant with no code stays solid rather than guessing");
    }

    static byte Flags(EnumBlockMaterial material, string path) =>
        LodBlockPolicy.FlagsFor(new Block
        {
            BlockMaterial = material,
            Code = new AssetLocation("game", path),
        });

    /// <summary>A full-footprint block standing between two heights.</summary>
    static byte Shaped(EnumBlockMaterial material, string path, float y1, float y2) =>
        Boxed(material, path, 0f, y1, 0f, 1f, y2, 1f);

    static byte Boxed(EnumBlockMaterial material, string path,
        float x1, float y1, float z1, float x2, float y2, float z2) =>
        LodBlockPolicy.FlagsFor(new Block
        {
            BlockMaterial = material,
            Code = new AssetLocation("game", path),
            CollisionBoxes = new[] { new Cuboidf(x1, y1, z1, x2, y2, z2) },
        });
}
