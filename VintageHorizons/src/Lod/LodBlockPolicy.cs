using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons;

/// <summary>
/// How a block is drawn, or whether it is drawn at all. Shared by both sides: a section
/// captured by a server and one captured by a client have to agree about what counts as
/// terrain, or the same ground would come out differently depending on who saw it first.
///
/// Which tint applies is a separate question, answered client-side by LodTintRegistry.
/// </summary>
/// <summary>
/// How level 0 draws a leaf block, nearest first in cost to a cube: the owner's trial of what can
/// stand in for one (2026-11-01). Past level 0 leaves stay cubes whatever this says.
/// </summary>
public enum LodLeafShape : byte
{
    /// <summary>Solid cubes. What every build before 0.5.2-dev.12 drew.</summary>
    Cubes,

    /// <summary>Two see-through planes crossing each visible leaf block.</summary>
    Planes,

    /// <summary>The same, with a see-through flat plane merged across the open tops.</summary>
    PlanesWithTops,

    /// <summary>Two planes across each two-block cell holding visible leaves.</summary>
    Clusters,

    /// <summary>The same, with a flat plane through the top of each stack of cells.</summary>
    ClustersWithTops,

    /// <summary>
    /// What the game draws for a distant leaf: each visible leaf block its own two planes, about two
    /// blocks across and two tall, at an angle picked by where it is. Last, so stored values keep.
    /// </summary>
    VanillaStyle,
}

public static class LodBlockPolicy
{
    public static byte FlagsFor(Block block)
    {
        // Vanilla snow is captured as real blocks, but the distant representation needs
        // only its coverage. Keeping this as a distinct derived flag (rather than Skip)
        // leaves the run available to older readers while current meshers draw the surface
        // below it with a snow material marker.
        if (block.BlockMaterial == EnumBlockMaterial.Snow)
        {
            return LodPaletteEntry.FlagSnowLayer;
        }

        if (block.BlockMaterial is EnumBlockMaterial.Water or EnumBlockMaterial.Lava)
        {
            return LodPaletteEntry.FlagWater;
        }

        // Ice is solid terrain, including the glacier and packed-glacier layers used on
        // mountain summits. It used to share FlagWater merely because some ice uses the
        // transparent render pass. That made the LOD wave it like liquid, and—more
        // importantly—submitted whole glaciers to the engine's liquid-depth target. The
        // quarter-resolution depth then applied underwater murk around snowy peaks.
        //
        // Let ice continue through the ordinary terrain rules. Palette flags are rebuilt
        // from the live Block whenever stored sections load, so existing caches gain the
        // correction without re-exploration.

        // Too small for a block, and worth finding: a marker at level 0 and a mat past it. The
        // owner does not want the loose stones that lie everywhere drawn at all.
        if (IsGroundMarker(block)) return (byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed);
        if (block.Code?.Path?.StartsWith("loosestones-", StringComparison.Ordinal) == true)
        {
            return LodPaletteEntry.FlagSkip;
        }

        // Sparse, mostly-transparent ground cover. As solid LOD cubes these come out as
        // pale grey blobs, because their textures average toward the transparent pixels.
        // Not all of EnumBlockMaterial.Plant: skipping every plant was tried and
        // flattened the landscape.
        // The Plant guard also keeps ferntree (material Wood, an actual tree) opaque.
        // A fern is a mat past level 0 and crossed planes at it, so it carries both flags.
        if (block.BlockMaterial == EnumBlockMaterial.Plant && IsThinGroundCover(block))
        {
            return IsCrossedPlant(block)
                ? (byte)(LodPaletteEntry.FlagThin | CrossedFlags(block))
                : LodPaletteEntry.FlagThin;
        }

        // Not terrain at all, so it never becomes geometry.
        if (block.BlockMaterial is EnumBlockMaterial.Fire or EnumBlockMaterial.Meta)
        {
            return LodPaletteEntry.FlagSkip;
        }

        byte flags = 0;

        if (block.Variant != null
            && block.Variant.TryGetValue("cover", out string? cover)
            && string.Equals(cover, "snow", StringComparison.OrdinalIgnoreCase))
        {
            flags |= LodPaletteEntry.FlagSnowCovered;
        }

        // Terrain that only fills the bottom half of its cell. Runs are stored in whole
        // blocks, so this is the only place the difference can be recorded, and the mesher
        // lowers the surface by half a block wherever it is set.
        if (IsBottomHalfBlock(block)) flags |= LodPaletteEntry.FlagHalf;

        // Drawn as a cube, but it covers nothing. See IsSeeThroughPlant.
        if (IsSeeThroughPlant(block)) flags |= LodPaletteEntry.FlagCutout;

        if (IsCrossedPlant(block)) flags |= CrossedFlags(block);

        return flags;
    }

    /// <summary>
    /// Vanilla's see-through glacier ice: the mountain layer (<c>glacierice</c>) and the block a
    /// player places after breaking it (<c>ice-glacier</c>, a lake-ice class with glacier
    /// textures). Its texture is 70% opaque on every pixel and the game draws it in the
    /// transparent pass, so the near terrain shows it a good deal darker than its paint; a solid
    /// cube in its texture colour drew glaciers far too bright (owner's paired shots, 2026-12-02:
    /// vanilla about 0.64x ours while gravel matched). Packed glacier ice is opaque, so it is not
    /// included; lake ice is coloured the same way (<see cref="IsSeeThroughIce"/>) but is not
    /// glacier for the seam. Only while the block still draws see-through.
    ///
    /// Also Terrain Slabs' half block (<c>terrainslabs:glacierice-game</c>, owner's world,
    /// 2026-12-02), which wears the same pictures under its own code; missing it drew bright
    /// steps along every glacier edge. It is named because its <c>glacier*</c> texture, once the
    /// game bakes it, is one base with three alternates, which the general rule below cannot
    /// yet compare face to face.
    ///
    /// Beyond those codes, any see-through block wearing one plain game glacier texture on every
    /// face. Plain (IsBasic: no rotation, alpha, alternates or overlays) and one, not merely
    /// glacier somewhere: the palette colour comes from one face, and a wall baked under another
    /// atlas name keeps its own, unscaled colour, so only a block that wears the same picture
    /// throughout dims evenly.
    /// </summary>
    public static bool IsSeeThroughGlacierIce(Block block) =>
        block.RenderPass == EnumChunkRenderPass.Transparent
        && (block.Code is { Domain: "game", Path: "glacierice" or "ice-glacier" }
                or { Domain: "terrainslabs", Path: "glacierice-game" }
            || WearsOnlyGlacierIce(block));

    /// <summary>
    /// Ice the game draws see-through and this mod as a solid cube, so its stored colour is its
    /// texture's at the texture's own opacity: glacier ice (<see cref="IsSeeThroughGlacierIce"/>)
    /// and lake ice (<c>game:lakeice</c>, every pixel 58% opaque). Owner's shots, 2026-12-04:
    /// vanilla's lake ice about 92, 110, 110 against our full-colour cubes' 145, 156, 155 in the
    /// same frame. Lake ice is one block over water, so the glacier's seam rule (faces kept on
    /// level-0 chunk planes inside ice runs) has nothing to close and stays glacier-only.
    /// Named because <c>lake*</c> bakes into alternates (G426-G428), which a texture test rejects.
    /// </summary>
    public static bool IsSeeThroughIce(Block block) =>
        IsSeeThroughGlacierIce(block)
        || (block.RenderPass == EnumChunkRenderPass.Transparent
            && block.Code is { Domain: "game", Path: "lakeice" });

    const string GlacierTexturePrefix = "block/liquid/ice/glacier";

    static bool WearsOnlyGlacierIce(Block block)
    {
        if (block.Textures == null || block.Textures.Count == 0) return false;
        AssetLocation? shared = null;
        foreach (CompositeTexture? texture in block.Textures.Values)
        {
            // IsBasic: no rotation, alpha, alternates or overlays. Any of those bakes the same
            // base under another atlas name, and a face picker choosing it would colour the
            // wall apart from the dimmed top.
            if (texture?.Base is not { Domain: "game" } path
                || !texture.IsBasic()
                || !path.Path.StartsWith(GlacierTexturePrefix, StringComparison.Ordinal)
                || (shared != null && !shared.Equals(path)))
            {
                return false;
            }
            shared = path;
        }
        return true;
    }

    /// <summary>Which block ids are <see cref="IsSeeThroughGlacierIce"/>, for the mesher's seam faces.</summary>
    public static bool[] SeeThroughGlacierIceTable(IList<Block> blocks)
    {
        var table = new bool[blocks.Count];
        for (int id = 0; id < table.Length; id++)
            table[id] = blocks[id] is { } block && IsSeeThroughGlacierIce(block);
        return table;
    }

    /// <summary>
    /// A plant drawn as crossed planes at level 0: reeds, ferns and crops. A fern as a mat is half
    /// see-through and a quarter block off the ground, so it reads as nothing. A crop's game art
    /// is planes already, so a cube was only ever a block-shaped patch of its colour.
    /// </summary>
    public static bool IsCrossedPlant(Block block) =>
        IsReedOrFern(block) || block is BlockCrop || block is BlockVines || IsFlower(block);

    /// <summary>
    /// A flower, which draws as a colour patch unless its sheet is switched on. By its dash, so a
    /// flower pot is not one.
    /// </summary>
    public static bool IsFlower(Block block) => block.BlockMaterial == EnumBlockMaterial.Plant
        && block.Code?.Path?.StartsWith("flower-", StringComparison.Ordinal) == true;

    /// <summary>
    /// A flower's art is two pictures, its tinted stem and its petals, under names that vary by the
    /// model it uses. They layer on one sheet as a cattail's leaves and cobs do.
    /// </summary>
    public static readonly string[] FlowerStemNames =
        { "northTinted1", "stem1", "flower1Tinted", "flower2Tinted", "leaves1", "plant1astem" };

    public static readonly string[] FlowerPetalNames = { "north1", "petal1", "flower1", "flower2", "plant1a" };

    /// <summary>The crossed plants capture has to look above the rain map for, with the markers (<see cref="ReedTable"/>).</summary>
    static bool IsReedOrFern(Block block) =>
        block is BlockReeds
        || (block.BlockMaterial == EnumBlockMaterial.Plant && block.Code?.Path is { } path
            && (path.StartsWith("fern-", StringComparison.Ordinal)
                || path.StartsWith("tallfern", StringComparison.Ordinal)));

    /// <summary>A reed or fern, whose planes follow its flags (see LodMesher).</summary>
    public const byte CrossedShapeByFlags = 0;

    /// <summary>Any other value is a crop's height in quarter blocks, standing on the ground.</summary>
    public const int CrossedQuartersPerBlock = 4;

    /// <summary>A crossed plant with its shape switched off: the flat patch coarser levels draw.</summary>
    public const byte CrossedShapeAsMat = 254;

    /// <summary>Leaves drawn as planes (<see cref="LodLeafShape"/>), which never come from storage.</summary>
    public const byte CrossedShapeLeaf = 255;

    /// <summary>A vine by the way it faces, and so the far side of its cell, where it hangs.</summary>
    public const byte CrossedShapeVineNorth = 250;
    public const byte CrossedShapeVineEast = 251;
    public const byte CrossedShapeVineSouth = 252;
    public const byte CrossedShapeVineWest = 253;

    /// <summary>A marker's size: a mushroom half a block across, a piece of flint or ore a quarter.</summary>
    public const byte CrossedShapeMushroom = 248;
    public const byte CrossedShapeLooseItem = 249;

    /// <summary>A flower's picture on the same one quad, a block tall.</summary>
    public const byte CrossedShapeFlower = 247;

    /// <summary>A lupine, whose art stands a block and a half.</summary>
    public const byte CrossedShapeTallFlower = 246;

    public static bool IsFlowerShape(byte shape) => shape is CrossedShapeFlower or CrossedShapeTallFlower;

    /// <summary>
    /// A fruit tree crown's twig cards (LodFruitTwigs), by the way the crown grows: this plus its
    /// direction number, up north east south west.
    /// </summary>
    public const byte CrossedShapeTwigs = 241;

    public static bool IsTwigShape(byte shape) => shape is >= CrossedShapeTwigs and < CrossedShapeTwigs + 5;

    /// <summary>
    /// A palette entry's flags once its variant is taken into account; the block's own
    /// (<see cref="FlagsFor"/>) otherwise. A fruit tree crown's twigs (LodFruitTwigs) are crossed
    /// planes at level 0 and thin cover everywhere else, so cover, caves, fog heights and the
    /// silhouette all pass through them as they pass through air. Applied where an entry is made
    /// and where a stored one is classified again on load, so the two agree (Sol).
    /// </summary>
    public static byte VariantFlags(byte flags, string? variant) =>
        LodFruitTwigs.IsTwigs(variant) ? (byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed) : flags;

    public static bool IsMarkerShape(byte shape) =>
        shape is CrossedShapeMushroom or CrossedShapeLooseItem || IsFlowerShape(shape);

    /// <summary>
    /// What a player walks the land looking for and that is far smaller than a block: mushrooms,
    /// loose flint and loose ore. Each is one small square turned to the camera, which at these
    /// distances reads the same as a tiny cube at a sixth of its faces.
    /// </summary>
    public static bool IsGroundMarker(Block block) => block.Code?.Path is { } path
        && (path.StartsWith("mushroom-", StringComparison.Ordinal)
            || path.StartsWith("looseflints-", StringComparison.Ordinal)
            || path.StartsWith("looseores-", StringComparison.Ordinal));

    /// <summary>
    /// Which block ids are logs holding resin. A harvested log is <c>log-resinharvested-</c>, so
    /// the marker goes when the resin does. A table, as mesh jobs do not touch the block registry.
    /// </summary>
    public static bool[] ResinTable(IList<Block> blocks)
    {
        var table = new bool[blocks.Count];
        for (int id = 0; id < table.Length; id++)
            table[id] = blocks[id]?.Code?.Path?.StartsWith("log-resin-", StringComparison.Ordinal) == true;
        return table;
    }

    /// <summary>
    /// Which of a mushroom's pictures shows on its cap. Some models name one "cap"; most give it the
    /// mushroom's own name beside the underside's. Null with nothing to choose from.
    /// </summary>
    public static string? MushroomCapTexture(IEnumerable<string> names)
    {
        string? found = null;
        foreach (string name in names)
        {
            if (name == "cap") return name;
            if (name is "pores" or "gills" or "stipe" or "mane") continue;
            found ??= name;
        }
        return found;
    }

    public static bool IsVineShape(byte shape) =>
        shape is >= CrossedShapeVineNorth and <= CrossedShapeVineWest;

    /// <summary>
    /// How a vine stands, from the last part of its code: <c>wildvine-section-north</c> faces north
    /// and is held up from the south, which the owner's cache bears out two to one over any other
    /// neighbour. A vine of no direction draws as the flat patch.
    /// </summary>
    public static byte VineShapeOf(string? path) => path?.Substring(path.LastIndexOf('-') + 1) switch
    {
        "north" => CrossedShapeVineNorth,
        "east" => CrossedShapeVineEast,
        "south" => CrossedShapeVineSouth,
        "west" => CrossedShapeVineWest,
        _ => CrossedShapeAsMat,
    };

    /// <summary>
    /// Which block ids are leaves, for mesh jobs, which do not touch the block registry. By
    /// material, so a mod's tree counts, branchy leaves included.
    /// </summary>
    public static bool[] LeafTable(IList<Block> blocks)
    {
        var table = new bool[blocks.Count];
        for (int id = 0; id < table.Length; id++)
            table[id] = blocks[id]?.BlockMaterial == EnumBlockMaterial.Leaves;
        return table;
    }

    /// <summary>
    /// Fruit tree foliage: one block for every species, whose look is its block entity's
    /// (<see cref="LodFruitTrees"/>).
    /// </summary>
    public static bool IsFruitFoliage(Block block) => block is BlockFruitTreeFoliage;

    /// <summary>
    /// A fruit tree's trunk or branch. It carries a block entity, but its colour does not depend
    /// on it, and asking at a position answered near-black, which the plant tint then turned green.
    /// </summary>
    public static bool IsFruitWood(Block block) => block is BlockFruitTreeBranch;

    /// <summary>
    /// A block in a structure that shows nothing of itself: a chisel still a chisel after capture,
    /// which means an invisible collider, often holding the beams of a roof, and a multiblock's
    /// filler, the top of a door or a banner. Their own colour is a meta texture or the
    /// missing-texture image, and ruins drew pale with it.
    /// </summary>
    public static bool HasNoLookOfItsOwn(Block block) => block is BlockMicroBlock or BlockMultiblock;

    /// <summary>
    /// Which block ids are a fruit tree's trunk and branches, for mesh jobs. The game draws these
    /// as a thin model its foliage hides; here each is a whole block.
    /// </summary>
    public static bool[] FruitWoodTable(IList<Block> blocks)
    {
        var table = new bool[blocks.Count];
        for (int id = 0; id < table.Length; id++)
            table[id] = blocks[id] is BlockFruitTreeBranch;
        return table;
    }

    /// <summary>
    /// Each block id's sub-block boxes (<see cref="LodSubBlockProfiles"/>), 0 for a block drawn whole.
    /// </summary>
    public static ushort[] SubBlockTable(IList<Block> blocks)
    {
        var table = new ushort[blocks.Count];
        for (int id = 0; id < table.Length; id++)
            table[id] = blocks[id] is { } block ? SubBlockOf(block) : (ushort)0;
        return table;
    }

    /// <summary>
    /// The box or two a level-0 cell of this block draws instead of a whole cube, 0 for none
    /// (0.5.4). Only blocks visibly smaller than their cell whose shape is worth a pixel at cached
    /// distances:
    /// <list type="bullet">
    /// <item>a fruit tree's wood, every cell of it, as its 6/16 stem: the slim trunk is how the eye
    /// knows a fruit tree. Horizontal branches look the same in the palette (their direction is in
    /// the block entity) and sit inside the canopy.</item>
    /// <item>a loose boulder, as a low box.</item>
    /// <item>a palisade, as stakes along the edge its collision box takes, a post at a corner, or for
    /// an outside corner both edges.</item>
    /// <item>any block whose one collision box is the top half or a side half of its cell: the slabs
    /// in ruin walls. Bottom slabs keep their own rule (<see cref="LodPaletteEntry.FlagHalf"/>).</item>
    /// </list>
    /// Level 0 only; coarser levels draw them whole, as before.
    /// </summary>
    public static ushort SubBlockOf(Block block)
    {
        if (block is BlockFruitTreeBranch) return LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitPole);
        string? path = block.Code?.Path;
        if (path?.StartsWith("looseboulders-", StringComparison.Ordinal) == true)
            return LodSubBlockProfiles.Pack(LodSubBlockProfiles.Boulder);

        Cuboidf[]? boxes = block.CollisionBoxes;
        if (boxes == null || boxes.Length == 0) boxes = block.SelectionBoxes;
        if (boxes == null || boxes.Length == 0) return 0;

        if (path?.StartsWith("palisadewall-", StringComparison.Ordinal) == true)
        {
            // The top row's stakes stand about half a block, carved tips above (Sol: 10/16); the
            // collision box is the whole cell.
            bool halfTop = path.Contains("-halftop-", StringComparison.Ordinal);
            int first = 0, second = 0;
            foreach (Cuboidf box in boxes)
            {
                int profile = LodSubBlockProfiles.Find(Sixteenths(box));
                if (profile is < LodSubBlockProfiles.StripWest or > LodSubBlockProfiles.LegEastFromSouth) profile = 0;
                if (profile != 0 && halfTop) profile += LodSubBlockProfiles.HalfTopOffset;
                if (profile == 0 || profile == first || profile == second) continue;
                if (first == 0) first = profile;
                else if (second == 0) second = profile;
            }
            return first == 0 ? (ushort)0 : LodSubBlockProfiles.Pack(first, second);
        }

        // The slabs ruins are built of, in the top half or against a side (Sol: these families only
        // for now). Bottom slabs keep their own rule (FlagHalf).
        if (boxes.Length != 1 || !SubBlockSlabFamilies.Any(prefix => path?.StartsWith(prefix, StringComparison.Ordinal) == true))
            return 0;
        // An ordinary opaque cube by every other rule: not liquid, a plant, ice drawn see-through,
        // a bottom slab or anything else with a rule of its own.
        const byte OwnRules = LodPaletteEntry.FlagWater | LodPaletteEntry.FlagHalf | LodPaletteEntry.FlagCutout
            | LodPaletteEntry.FlagSkip | LodPaletteEntry.FlagThin | LodPaletteEntry.FlagSnowLayer
            | LodPaletteEntry.FlagCrossed;
        if ((FlagsFor(block) & OwnRules) != 0 || block.BlockMaterial == EnumBlockMaterial.Leaves) return 0;
        int slab = LodSubBlockProfiles.Find(Sixteenths(boxes[0]));
        return slab is >= LodSubBlockProfiles.UpperSlab and <= LodSubBlockProfiles.SlabSouth
            ? LodSubBlockProfiles.Pack(slab)
            : (ushort)0;
    }

    static readonly string[] SubBlockSlabFamilies =
        { "cobblestoneslab-", "plankslab-", "stonebrickslab-", "brickslabs-" };

    /// <summary>A collision box rounded to sixteenths of its cell and clamped inside it.</summary>
    static LodSubBlockProfiles.Box Sixteenths(Cuboidf box)
    {
        static byte S(float v) => (byte)Math.Clamp((int)MathF.Round(v * 16f), 0, 16);
        return new(S(Math.Min(box.X1, box.X2)), S(Math.Min(box.Y1, box.Y2)), S(Math.Min(box.Z1, box.Z2)),
            S(Math.Max(box.X1, box.X2)), S(Math.Max(box.Y1, box.Y2)), S(Math.Max(box.Z1, box.Z2)));
    }

    /// <summary>
    /// Blocks excluded from the coarse bare-earth terrain shadow height field: foliage, plants,
    /// snow layers, fire/meta, fruit tree branches, and naturally grown tree trunks (via the
    /// engine's <c>treeFellingGroupCode</c> attribute, with code-prefix fallbacks). Trees and
    /// bushes stay in the near vanilla and 3D LOD shadow maps so distant mountain shadows keep
    /// 100% of sharp peak elevation with zero canopy inflation.
    /// </summary>
    public static bool IsNonTerrainShadow(Block block) =>
        block.BlockMaterial is EnumBlockMaterial.Leaves
            or EnumBlockMaterial.Plant
            or EnumBlockMaterial.Snow
            or EnumBlockMaterial.Fire
            or EnumBlockMaterial.Meta
        || block is BlockFruitTreeBranch
        || block.Attributes?["treeFellingGroupCode"].Exists == true
        || (block.Code?.Path is { } path && (
            path.StartsWith("log-grown-", StringComparison.Ordinal)
            || path.StartsWith("log-resin-", StringComparison.Ordinal)
            || path.StartsWith("log-resinharvested-", StringComparison.Ordinal)
            || path.StartsWith("lognarrow-grown-", StringComparison.Ordinal)
            || path.StartsWith("logsection-grown-", StringComparison.Ordinal)
            || path.StartsWith("bamboo-grown-", StringComparison.Ordinal)
            || path.StartsWith("ferntree-", StringComparison.Ordinal)));

    /// <summary>Which block ids are vegetation or natural tree trunks for coarse shadow meshing.</summary>
    public static bool[] NonTerrainShadowTable(IList<Block> blocks)
    {
        var table = new bool[blocks.Count];
        for (int id = 0; id < table.Length; id++)
            table[id] = blocks[id] is { } block && IsNonTerrainShadow(block);
        return table;
    }

    /// <summary>
    /// Whether vanilla's snow accumulator can place a removable snow layer on top of this block
    /// (<c>WeatherSimulationSnowAccum.UpdateSnowLayer</c> -> <c>Block.AllowSnowCoverage</c> =
    /// <c>SideSolid[BlockFacing.UP.Index]</c>). Leaves have <c>SideSolid[UP] == false</c> in
    /// Vintage Story (they get frost, not snow layers); water, skip, snow layers, and in-cell
    /// snow-covered variants (whose own texture is white and cannot melt by clearing the overlay)
    /// are excluded.
    /// </summary>
    public static bool AllowsSnowCoverage(Block? block)
    {
        if (block == null || block.BlockId <= 0) return false;
        byte flags = FlagsFor(block);
        if ((flags & (LodPaletteEntry.FlagWater | LodPaletteEntry.FlagSkip
            | LodPaletteEntry.FlagSnowLayer | LodPaletteEntry.FlagSnowCovered)) != 0)
            return false;
        if (block.BlockMaterial == EnumBlockMaterial.Leaves) return false;
        return block.SideSolid[BlockFacing.UP.Index];
    }

    /// <summary>Which block ids can receive seasonal snow on exposed upward top faces.</summary>
    public static bool[] SnowableTable(IList<Block> blocks)
    {
        var table = new bool[blocks.Count];
        for (int id = 0; id < table.Length; id++)
            table[id] = blocks[id] is { } block && AllowsSnowCoverage(block);
        return table;
    }

    /// <summary>
    /// Whether vanilla's liquid tessellator draws an exposed top of this block one eighth of a
    /// block below the cell ceiling (<c>ChunkTesselator.waterLevels[7] == 0.875f</c>).
    /// </summary>
    public static bool IsLoweredWaterSurface(Block block) =>
        block.BlockMaterial is EnumBlockMaterial.Water or EnumBlockMaterial.Lava
        && block.LiquidLevel == 7;

    /// <summary>Which block ids are exposed level-7 liquids whose vanilla surface sits at 7/8.</summary>
    public static bool[] LoweredWaterTable(IList<Block> blocks)
    {
        var table = new bool[blocks.Count];
        for (int id = 0; id < table.Length; id++)
            table[id] = blocks[id] is { } block && IsLoweredWaterSurface(block);
        return table;
    }

    /// <summary>
    /// The sheets the game draws a crop's own planes with, in order of preference. Each is one
    /// picture of the plant. Crops built from parts - cabbage, cassava - hold none.
    /// </summary>
    public static readonly string[] CropSheetNames = { "crop", "e", "s", "all", "0" };

    /// <summary>
    /// Fennel and licorice instead cross several sheets of leaves, each a sparse part of the
    /// plant, which layer into one picture (LodBushTile.ComposePlant).
    /// </summary>
    public static readonly string[] CropLayerNames = { "large1", "large2", "large3", "small1", "small2" };

    public static bool HasCropPicture(Block block) => block.Textures != null
        && (CropSheetNames.Any(block.Textures.ContainsKey) || block.Textures.ContainsKey(CropLayerNames[0]));

    /// <summary>
    /// How a crossed plant stands. Not a flag: flags are stored in the palette and every bit of
    /// the byte is taken, and this is only ever wanted while meshing. A picture shows the plant's
    /// real size inside its sheet, so its plane is the sheet's full height. A plain plane is
    /// solid, so it has to grow with the crop or a seedling draws as a block.
    /// </summary>
    public static byte CrossedShapeOf(Block? block)
    {
        if (block is BlockVines) return VineShapeOf(block.Code?.Path);
        if (block != null && IsFlower(block))
        {
            return block.Code!.Path.StartsWith("flower-lupine-", StringComparison.Ordinal)
                ? CrossedShapeTallFlower
                : CrossedShapeFlower;
        }
        if (block != null && IsGroundMarker(block))
        {
            return block.Code!.Path.StartsWith("mushroom-", StringComparison.Ordinal)
                ? CrossedShapeMushroom
                : CrossedShapeLooseItem;
        }
        if (block is not BlockCrop crop) return CrossedShapeByFlags;
        bool tall = block.Shape?.Base?.Path?.Contains("tall", StringComparison.Ordinal) == true
            || block.Code?.Path?.Contains("sunflower", StringComparison.Ordinal) == true;
        int full = (tall ? 2 : 1) * CrossedQuartersPerBlock;
        if (HasCropPicture(block)) return (byte)full;

        int stages = crop.CropProps?.GrowthStages ?? 0;
        return stages > 0 && block.Code != null && int.TryParse(block.LastCodePart(), out int stage)
            ? (byte)Math.Clamp(full * stage / stages, 1, full)
            : (byte)full;
    }

    /// <summary>
    /// A berry bush, wild or planted. The game builds one from many see-through sheets, so no
    /// single texture of its own can dress a cube (LodBushTile). Its block entity tracks growth
    /// and has no bearing on its colour, which is why a bush may hold a texture slot.
    /// </summary>
    public static bool IsBerryBush(Block block) =>
        block.Code?.Path?.StartsWith("fruitingbush-", StringComparison.Ordinal) == true;

    /// <summary>
    /// Which block ids are berry bushes that can stand as sheets, for mesh jobs. A bush under snow
    /// is the snow's.
    /// </summary>
    public static bool[] BushTable(IList<Block> blocks)
    {
        var table = new bool[blocks.Count];
        for (int id = 0; id < table.Length; id++)
            table[id] = blocks[id] is { } block && IsBerryBush(block) && block.BlockMaterial == EnumBlockMaterial.Plant;
        return table;
    }

    /// <summary>Sedge and ferns stand about half as tall as reeds, and a cut reed is a stub.</summary>
    static byte CrossedFlags(Block block) =>
        block.Code?.Path is { } path
        && (path.Contains("brownsedge", StringComparison.Ordinal)
            || path.Contains("-harvested-", StringComparison.Ordinal)
            || path.StartsWith("fern-", StringComparison.Ordinal))
            ? (byte)(LodPaletteEntry.FlagCrossed | LodPaletteEntry.FlagHalf)
            : LodPaletteEntry.FlagCrossed;

    /// <summary>
    /// A plant the game draws as a see-through cutout rather than a solid cube: a crop, tall
    /// grass, a berry bush, a vine, a mushroom.
    ///
    /// Read from the engine's own occlusion answer, not from a list of names.
    /// <c>Block.AllSidesOpaque</c> is the property vanilla's own tesselator consults to decide
    /// whether a block hides the face next to it, and every one of these declares
    /// <c>sideopaque: {all: false}</c> in its block data. The LOD goes on drawing them as
    /// cubes - that is what keeps a meadow from flattening - but a cube that claims an
    /// occlusion the game does not provide opens a hole wherever the game draws instead of us,
    /// which is the vanilla seam. See LodMesher's coverage rules.
    ///
    /// The Plant guard is the same one thin cover uses, and it is doing real work: leaves,
    /// glass, fences, stairs and chiselled blocks are all non-opaque too, and freeing every
    /// one of them from covering would put a wall between every pair of leaves in every
    /// canopy. Leaves have the same defect at the seam and are deliberately left for a
    /// measurement of their own.
    /// </summary>
    static bool IsSeeThroughPlant(Block block) =>
        block.BlockMaterial == EnumBlockMaterial.Plant && !block.AllSidesOpaque;

    /// <summary>
    /// Which block ids are reeds: cattails, papyrus, tule and sedge, by the engine's own class.
    /// Capture starts at the game's rain map, which passes straight through a block that lets
    /// rain through, so on land a reed sits one block above where capture begins and only drew
    /// where a tree happened to stop the rain above it. In water it shares its cell with the
    /// water, which is what a capture read answers. Capture looks for reeds in both places.
    ///
    /// A table, because capture runs on a worker that does not touch the block registry.
    /// Deliberately not every block rain passes through: that is also tall grass, loose stones,
    /// torches and signs, and tall grass alone would raise every meadow by a block.
    /// </summary>
    /// <summary>
    /// Per block id, for capture to find a slab sharing its cell with water: <see cref="LiquidBit"/>
    /// on a liquid, <see cref="SubmergedHalfBit"/> on a slab drawn half a block tall
    /// (<see cref="LodPaletteEntry.FlagHalf"/> on ordinary terrain).
    /// </summary>
    public static byte[] SubmergedSlabTable(IList<Block> blocks)
    {
        var table = new byte[blocks.Count];
        for (int id = 0; id < table.Length; id++)
        {
            if (blocks[id] is not { } block) continue;
            byte flags = FlagsFor(block);
            if ((flags & LodPaletteEntry.FlagWater) != 0) table[id] = LiquidBit;
            else if (IsTerrainHalf(flags)) table[id] = SubmergedHalfBit;
        }
        return table;
    }

    /// <summary>
    /// A half block drawn as a slab of ground: not water, cover, a skipped block, snow, or a plant
    /// standing half a block tall as crossed planes (a cut reed). Capture recovers one under water
    /// and the mesher lets the water fill its top half (LodMesher.UnderWater) by this one rule.
    /// </summary>
    public static bool IsTerrainHalf(byte flags) =>
        (flags & LodPaletteEntry.FlagHalf) != 0
        && (flags & (LodPaletteEntry.FlagWater | LodPaletteEntry.FlagThin | LodPaletteEntry.FlagSkip
            | LodPaletteEntry.FlagSnowLayer | LodPaletteEntry.FlagCrossed | LodPaletteEntry.FlagCutout)) == 0;

    public const byte LiquidBit = 1, SubmergedHalfBit = 2;

    public static bool[] ReedTable(IList<Block> blocks)
    {
        var table = new bool[blocks.Count];
        for (int id = 0; id < table.Length; id++)
            table[id] = blocks[id] is { } block && (IsReedOrFern(block) || IsGroundMarker(block));
        return table;
    }

    /// <summary>
    /// A block whose solid part is the lower half of its cell: a full 1x1 footprint,
    /// standing on the cell floor, no taller than half a block.
    ///
    /// Deliberately geometric rather than a list of block codes. Terrain-slab mods are the
    /// reason this exists, but nothing here knows their names - the same rule catches a
    /// shallow snow layer, and it cannot be fooled by a mod choosing different codes.
    ///
    /// Collision comes first because it is what a player walks on, and falls back to the
    /// selection box for terrain a player can pass through. A block that answers neither is
    /// left as a full cube, which is exactly today's behaviour.
    /// </summary>
    static bool IsBottomHalfBlock(Block block)
    {
        Cuboidf[]? boxes = block.CollisionBoxes;
        if (boxes == null || boxes.Length == 0) boxes = block.SelectionBoxes;
        if (boxes == null || boxes.Length != 1) return false;

        Cuboidf box = boxes[0];
        const float Slack = 0.01f;

        // The whole cell horizontally: a fence post or a torch is not half a terrain block,
        // and drawing it as one would sink a whole column of distant ground.
        if (box.X1 > Slack || box.X2 < 1f - Slack) return false;
        if (box.Z1 > Slack || box.Z2 < 1f - Slack) return false;

        // Standing on the floor, and reaching no higher than the midpoint. A block sitting
        // in the upper half (an inverted slab) still reads as full: its TOP is where the
        // ground is, and that is the only surface the LOD draws.
        return box.Y1 <= Slack && box.Y2 <= 0.5f + Slack;
    }

    static readonly string[] BranchyLeavesPrefixes = { "leavesbranchystatic-", "leavesbranchy-" };

    /// <summary>
    /// The plain-leaves code a branchy-leaves block is drawn as at distance, or null for any
    /// other block. Vanilla's branchy and plain leaves share their variant names
    /// (<c>leavesbranchy-grown3-redwood</c> and <c>leaves-grown3-redwood</c>), so the twin is
    /// the same code with "leaves" in front. Whether that block exists is the caller's to ask.
    /// </summary>
    public static string? PlainLeavesCodeFor(string? path)
    {
        if (path == null) return null;
        foreach (string prefix in BranchyLeavesPrefixes)
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length)
                return "leaves-" + path.Substring(prefix.Length);
        }
        return null;
    }

    // Tall grass reaches a section only under trees, where the rain map starts at the canopy: out
    // in the open rain passes through it and capture begins at the soil. It was half-height cubes,
    // hidden until leaves stopped being cubes.
    static readonly string[] ThinGroundCoverPrefixes = { "flower", "fern", "tallfern", "tallgrass" };

    static bool IsThinGroundCover(Block block)
    {
        string? path = block.Code?.Path;
        if (path == null) return false;

        foreach (string prefix in ThinGroundCoverPrefixes)
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
