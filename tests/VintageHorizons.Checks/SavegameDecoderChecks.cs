using System.Text;
using Microsoft.Data.Sqlite;
using VintageHorizons.Net;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.Server;

namespace VintageHorizons.Checks;

/// <summary>
/// The direct savegame import's decoder (plan phase 2), proven offline against the game itself.
///
/// Every fixture is written by the engine's own serialisation - <c>ServerChunk.ToBytes</c> and
/// <c>ServerMapChunk.ToBytes</c> over real <c>ChunkData</c>, block entities through their own
/// <c>ToTreeAttributes</c> - into a temporary SQLite file shaped like a savegame. The reference
/// is the live path over the same frozen bytes: <c>ServerChunk.FromBytes</c> and
/// <c>ServerMapChunk.FromBytes</c> (block-entity fields filtered out, since loading those needs a
/// running server), the block entities that wrote those bytes in the chunk's table, the live
/// collectors, and <see cref="LodWorker.Capture"/>. The import path reads the same file through
/// <see cref="LodSavegameImportReader"/>, decodes it with <see cref="LodSavegameColumnDecoder"/>
/// and captures through the same walk. Every difference is a failure.
/// </summary>
public static class SavegameDecoderChecks
{
    // Block ids. High ids stand for a modded world's late registrations.
    internal const int Stone = 1, Soil = 2, Water = 3, Flowing = 4, Slab = 5, Reed = 6, SnowLayer = 7,
        SnowyGrass = 8, Lamp = 9, ChiselBlock = 10, Planks = 11, Gold = 12, Wood = 13, Crown = 14, Chest = 15,
        Ore0 = 100, Modded = 40000;

    internal const string MicroBlockClass = "MicroBlock", FoliageClass = "FruitTreeFoliage",
        BranchClass = "FruitTreeBranch", ContainerClass = "GenericTypedContainer";

    const int ChunkSize = 32;

    public static void Run(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-savegame-decoder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CaptureKinds(c);
            ParityCorpus(c, Path.Combine(dir, "corpus.vcdbs"));
            TallWorld(c, Path.Combine(dir, "tall.vcdbs"));
            MapChunkPassReading(c);
            MapChunkFailures(c);
            ChunkRowFailures(c);
            BlockEntityFailures(c);
            FingerprintIgnoresBranchTimers(c);
            DecodersShareNothing(c);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { /* temp; not worth failing over */ }
        }
    }

    // ---- The capture class allowlist ----

    static void CaptureKinds(Check c)
    {
        c.Eq(LodCaptureEntityKind.Chisel, LodSavegameScan.CaptureKindOf(typeof(BlockEntityMicroBlock)),
            "a chiselled block is read by the import");
        c.Eq(LodCaptureEntityKind.FruitFoliage, LodSavegameScan.CaptureKindOf(typeof(BlockEntityFruitTreeFoliage)),
            "fruit tree foliage is read by the import");
        c.Eq(LodCaptureEntityKind.FruitBranch, LodSavegameScan.CaptureKindOf(typeof(BlockEntityFruitTreeBranch)),
            "and so is a fruit tree branch");
        c.True(LodSavegameScan.CaptureWatches(typeof(BlockEntityFruitTreeBranch))
                && !LodSavegameScan.FingerprintWatches(typeof(BlockEntityFruitTreeBranch)),
            "branches are captured but stay out of the Rule 2 fingerprint");
        c.Eq(LodCaptureEntityKind.None, LodSavegameScan.CaptureKindOf(typeof(BlockEntity)),
            "an ordinary block entity is not read");
    }

    // ---- Parity: the main corpus ----

    /// <summary>
    /// A 64 x 64 block area, four chunk columns, 256 blocks tall: rolling ground, a lake with
    /// flowing water, a submerged slab, a waterline slab, stacked slabs and a reed in water, a
    /// reed on land, a cave and an overhang, a lamp with coloured block light, snow layers on
    /// snowy grass, chiselled blocks (stacked, without entity, stale, of an ineligible material,
    /// empty), fruit trees in every state with stems and sideways branches, a crown in water, one
    /// with no species, one whose root lies outside the area, an unrelated container, a band of
    /// more than 18 ores (the compressed palette), a modded block id, and empty air chunks on top.
    /// </summary>
    static void ParityCorpus(Check c, string path)
    {
        var world = MainWorld();
        var columns = new[] { (0, 0), (1, 0), (0, 1), (1, 1) };
        WriteWorld(path, world, columns, journal: null);

        List<(CaptureResult? Live, CaptureResult? Imported)> pairs = CompareWorld(c, "corpus", path, world, columns);

        // The corpus must actually exercise what it claims to, not merely agree on nothing.
        var imported = pairs.Select(p => p.Imported).Where(r => r != null).Select(r => r!).ToList();
        var variants = imported.SelectMany(r => r.RunVariants?.Values ?? Enumerable.Empty<string>()).ToHashSet();
        foreach (string expected in new[]
                 {
                     "cherry:flowering", "pear:ripe", "twigs:u:cherry", "twigs:u", "cherry:plain:y", "pear:dead:y",
                     "cherry:plain:x", "pear:plain:z", "cherry:fruiting", "wet:game:water-still-7",
                 })
        {
            c.True(variants.Contains(expected), $"the corpus imports the variant {expected}");
        }
        c.True(imported.Sum(r => r.StandInOriginals?.Count ?? 0) >= 2, "the corpus imports chisels as their materials");
        c.True(imported.Sum(r => r.ChiselsWithoutMaterial) >= 1, "and counts a chisel with no eligible material");
        c.True(imported.Any(r => r.BlockLight != null && r.BlockLight.Any(v => LodBlockLight.Level(v) >= 16)),
            "the lamp's light survives a direct import");
        c.True(imported.All(r => r.Source == EnumCaptureSource.DirectSavegameImport),
            "an imported capture says where it came from");
        c.True(imported.Any(r => r.RunsByColumn.Any(runs => runs != null
                && runs.Any(run => LodSection.RunPaletteId(run) == SnowLayer))),
            "snow layers are imported as saved");
        c.True(imported.Any(r => r.RunsByColumn.Any(runs => runs != null
                && runs.Any(run => LodSection.RunPaletteId(run) == Reed))),
            "reeds above the rain map are imported");
        c.True(imported.Any(r => r.RunsByColumn.Any(runs => runs != null
                && runs.Any(run => LodSection.RunPaletteId(run) == Modded))),
            "a modded block id passes through unchanged");

        // Through the cache: one level-0 section from each path, then its level-1 parent.
        LodSection liveL0 = Apply(pairs.Select(p => p.Live));
        LodSection importL0 = Apply(pairs.Select(p => p.Imported));
        List<string> l0 = SectionDifferences(liveL0, importL0);
        c.Eq(0, l0.Count, "the level-0 section is identical from both paths" + First(l0));

        var liveL1 = new LodSection();
        var importL1 = new LodSection();
        LodMip.DownsampleIntoParent(liveL0, liveL1, 0, 0);
        LodMip.DownsampleIntoParent(importL0, importL1, 0, 0);
        List<string> l1 = SectionDifferences(liveL1, importL1);
        c.Eq(0, l1.Count, "and so is its level-1 parent" + First(l1));
        c.True(liveL1.Palette.Count > 3 && liveL1.BlockLight != null, "the level-1 parent holds the corpus, light included");
    }

    /// <summary>A world 512 blocks tall (16 chunks): ground near 300, a lake, a lamp, snow, empty top chunks.</summary>
    static void TallWorld(Check c, string path)
    {
        var world = TallWorldDefinition();
        var columns = new[] { (5, 7) };
        WriteWorld(path, world, columns, journal: null);
        List<(CaptureResult? Live, CaptureResult? Imported)> pairs = CompareWorld(c, "tall world", path, world, columns);
        CaptureResult? got = pairs[0].Imported;
        c.True(got != null && got.RunsByColumn.Any(r => r != null && r.Any(run => LodSection.RunYTop(run) > 300)),
            "a tall world imports terrain above 256 blocks");
        c.True(got?.BlockLight != null, "and its lamp");
    }

    /// <summary>
    /// The heart of the parity checks: every column through both paths, compared field by field,
    /// with the Rule 2 fingerprint checked against the scan's own bit for bit.
    /// </summary>
    static List<(CaptureResult? Live, CaptureResult? Imported)> CompareWorld(Check c, string label, string path,
        FixtureWorld world, (int Cx, int Cz)[] columns)
    {
        var results = new List<(CaptureResult?, CaptureResult?)>();
        var logger = new CaptureLogger();
        using var reader = new LodSavegameImportReader(logger, path, WatchedClasses, busyTimeoutSeconds: 1);
        c.True(reader.Open(), $"{label}: the import reader opens the savegame");
        using var scanReader = new LodSavegameReader(logger, path);
        c.True(scanReader.Open(), $"{label}: the index reader opens it too");
        var scan = new LodSavegameScan(scanReader, WatchedClasses);
        var wholeTable = new Dictionary<long, LodColumnFingerprint>();
        c.True(scan.ReadFingerprints(wholeTable), $"{label}: the whole-table fingerprint pass reads");
        var decoder = new LodSavegameColumnDecoder(Context(world.ChunksY));

        foreach ((int cx, int cz) in columns)
        {
            string where = $"{label} column {cx},{cz}";
            CaptureResult? live = ReferenceCapture(world, cx, cz, path);

            EnumImportReadOutcome read = reader.ReadColumn(cx, cz, world.ChunksY, out LodSavegameColumnRows? rows);
            c.Eq(EnumImportReadOutcome.Ok, read, $"{where}: the import reads the column");
            if (rows == null) { results.Add((live, null)); continue; }

            c.True(scan.FingerprintColumn(cx, cz, world.ChunksY, out LodColumnFingerprint audit),
                $"{where}: the audit fingerprints it");
            c.True(rows.FingerprintValid && rows.Fingerprint == audit
                    && rows.SealedFingerprint == LodSavegameScan.Seal(audit),
                $"{where}: the import's Rule 2 fingerprint is the audit's, bit for bit");
            c.True(wholeTable.TryGetValue(LodColumnMap.Key(cx, cz), out LodColumnFingerprint indexed)
                    && LodSavegameScan.Seal(indexed) == rows.SealedFingerprint,
                $"{where}: and the index's");

            EnumColumnDecodeOutcome decoded = decoder.Decode(rows, out LodDecodedColumn? column, out string reason);
            c.Eq(EnumColumnDecodeOutcome.Ok, decoded, $"{where}: the column decodes ({reason})");
            if (column == null) { results.Add((live, null)); continue; }

            CaptureResult? imported = LodWorker.Capture(ImportJob(column));
            List<string> differences = CaptureDifferences(live, imported);
            c.Eq(0, differences.Count, $"{where}: the import captures exactly what the live path does" + First(differences));
            results.Add((live, imported));
        }
        return results;
    }

    // ---- The world definitions ----

    internal sealed class FixtureWorld
    {
        public required int ChunksY;
        public required System.Func<int, int, int, int> Solid;
        public required System.Func<int, int, int, int> Fluid;
        public required System.Func<int, int, int, uint> Light;
        public required System.Func<int, int, int> Rain;
        public EnumWorldGenPass Pass = EnumWorldGenPass.Done;

        /// <summary>Block entities with real objects, and the class code each is stored under.</summary>
        public List<(BlockEntity Entity, string Class)> Entities = new();

        /// <summary>Hand-made stored entries the live reference never sees (as the engine would discard them).</summary>
        public List<(int X, int Y, int Z, byte[] Entry)> RawEntries = new();
    }

    static int G(int x, int z) => 80 + (x * 7 + z * 13) % 9;

    static bool InLake(int x, int z) => x >= 2 && x < 10 && z >= 2 && z < 10;
    static bool InOverhang(int x, int z) => x >= 16 && x < 18 && z < 8;
    static bool InCave(int x, int y, int z) => x >= 14 && x < 18 && z < 32 && y >= 50 && y <= 60;
    static bool InSnow(int x, int z) => x >= 24 && x < 28 && z < 8;

    internal static FixtureWorld MainWorld()
    {
        int lampY = G(20, 5) + 1;
        var world = new FixtureWorld
        {
            ChunksY = 8,
            Solid = (x, y, z) =>
            {
                if (y == 0) return Stone;
                if (InOverhang(x, z) && y >= 100 && y <= 104) return Stone;
                if (InCave(x, y, z)) return 0;
                if (InLake(x, z))
                {
                    if (y <= 70) return y < 67 ? Stone : Soil;
                    if (x == 4 && z == 4 && y == 71) return Slab;
                    if (x == 6 && z == 6 && y == 75) return Slab;
                    if (x == 7 && z == 7 && y is 74 or 75) return Slab;
                    if (x == 3 && z == 8 && y == 75) return Reed;
                    return 0;
                }
                int g = G(x, z);
                if (z >= 32 && y < 40) return (x + y + z) % 7 == 0 ? Modded : Ore0 + (x + y + z) % 25;
                if (y < g - 3) return Stone;
                if (y < g) return Soil;
                if (y == g) return InSnow(x, z) ? SnowyGrass : Soil;
                if (x == 12 && z == 3 && y == g + 1) return Reed;
                if (InSnow(x, z) && y == g + 1) return SnowLayer;
                if (x == 20 && z == 5 && y == g + 1) return Lamp;
                if (z == 3 && ((x == 34 && (y == g + 1 || y == g + 2)) || (x is 36 or 40 or 42 && y == g + 1)))
                    return ChiselBlock;
                if (z == 10 && x >= 45 && x <= 48)
                {
                    if (y >= g + 1 && y <= g + 3) return Wood;
                    if (y >= g + 4 && y <= g + 5) return Crown;
                }
                if (x == 49 && z == 10 && y == g + 2) return Wood;
                if (x == 50 && z == 11 && y == g + 2) return Wood;
                if (x == 51 && z == 10 && y >= g + 1 && y <= g + 3) return Crown;
                if (x == 52 && z == 10 && y >= g + 1 && y <= g + 2) return Crown;
                if (x == 63 && z == 20 && y >= g + 1 && y <= g + 2) return Crown;
                if (x == 55 && z == 5 && y == g + 1) return Chest;
                return 0;
            },
            Fluid = (x, y, z) =>
            {
                if (InLake(x, z) && y >= 71 && y <= 75) return x == 9 && y == 75 ? Flowing : Water;
                int g = G(x, z);
                if (x == 51 && z == 10 && y >= g + 1 && y <= g + 3) return Water;
                return 0;
            },
            Rain = (x, z) =>
            {
                int g = G(x, z);
                if (InLake(x, z)) return 75;
                if (InOverhang(x, z)) return 104;
                if (InSnow(x, z) || (x == 20 && z == 5) || (x == 55 && z == 5)) return g + 1;
                if (z == 3 && x == 34) return g + 2;
                if (z == 3 && x is 36 or 40 or 42) return g + 1;
                if (z == 10 && x >= 45 && x <= 48) return g + 5;
                if ((x == 49 && z == 10) || (x == 50 && z == 11) || (x == 52 && z == 10) || (x == 63 && z == 20)) return g + 2;
                if (x == 51 && z == 10) return g + 3;
                return g; // a reed on land sits above the rain map
            },
            Light = (x, y, z) => 0,
        };

        world.Light = (x, y, z) =>
        {
            uint value = y > world.Rain(x, z) ? 31u : 0u; // sunlight is not block light
            int d = Math.Abs(x - 20) + Math.Abs(y - lampY) + Math.Abs(z - 5);
            if (d <= 6)
            {
                uint level = (uint)(18 - 2 * d);
                value |= level << 5 | 7u << 10 | 5u << 16;
            }
            return value;
        };

        // Chisels: a plank skin over a stone base, stacked on a solid stone chisel; a chisel
        // with no entity at all (36); a stale entity over plain ground (38); one of gold, which
        // may not stand in (40); and one with no cuboids (42).
        uint upper = Cuboid(0, 6, 0, 16, 16, 16, 0), lower = Cuboid(0, 0, 0, 16, 6, 16, 1), whole = Cuboid(0, 0, 0, 16, 16, 16, 0);
        AddChisel(world, 34, G(34, 3) + 2, 3, new[] { upper, lower }, Planks, Stone);
        AddChisel(world, 34, G(34, 3) + 1, 3, new[] { whole }, Stone);
        AddChisel(world, 38, G(38, 3), 3, new[] { whole }, Planks);
        AddChisel(world, 40, G(40, 3) + 1, 3, new[] { whole }, Gold);
        AddChisel(world, 42, G(42, 3) + 1, 3, Array.Empty<uint>(), Stone);

        // Fruit trees: a trunk of stems under a crown, in every season state.
        (string Type, EnumFoliageState State)[] trees =
        {
            ("cherry", EnumFoliageState.Flowering), ("pear", EnumFoliageState.Ripe),
            ("cherry", EnumFoliageState.DormantNoLeaves), ("pear", EnumFoliageState.Dead),
        };
        for (int i = 0; i < trees.Length; i++)
        {
            int x = 45 + i, g = G(x, 10);
            for (int y = g + 1; y <= g + 3; y++)
                AddFruit(world, new BlockEntityFruitTreeBranch(), x, y, 10, trees[i].Type, trees[i].State,
                    EnumTreePartType.Stem, BlockFacing.UP, timer: y * 1.5);
            for (int y = g + 4; y <= g + 5; y++)
                AddFruit(world, new BlockEntityFruitTreeFoliage(), x, y, 10, trees[i].Type, trees[i].State,
                    EnumTreePartType.Leaves, BlockFacing.UP);
        }
        AddFruit(world, new BlockEntityFruitTreeBranch(), 49, G(49, 10) + 2, 10, "cherry", EnumFoliageState.Plain,
            EnumTreePartType.Branch, BlockFacing.EAST);
        AddFruit(world, new BlockEntityFruitTreeBranch(), 50, G(50, 11) + 2, 11, "pear", EnumFoliageState.Plain,
            EnumTreePartType.Branch, BlockFacing.SOUTH);
        for (int y = G(51, 10) + 1; y <= G(51, 10) + 3; y++)
            AddFruit(world, new BlockEntityFruitTreeFoliage(), 51, y, 10, "cherry", EnumFoliageState.Ripe,
                EnumTreePartType.Leaves, BlockFacing.UP);
        for (int y = G(52, 10) + 1; y <= G(52, 10) + 2; y++)
            AddFruit(world, new BlockEntityFruitTreeFoliage(), 52, y, 10, "", EnumFoliageState.DormantNoLeaves,
                EnumTreePartType.Leaves, BlockFacing.UP);
        for (int y = G(63, 20) + 1; y <= G(63, 20) + 2; y++)
            AddFruit(world, new BlockEntityFruitTreeFoliage(), 63, y, 20, "cherry", EnumFoliageState.Fruiting,
                EnumTreePartType.Leaves, BlockFacing.WEST, rootOff: new Vec3i(5, -2 - (y - G(63, 20) - 1), 0));

        // A container the capture never reads, holding an item stack it could not parse anyway.
        var chest = new TreeAttribute();
        chest.SetInt("posx", 55);
        chest.SetInt("posy", G(55, 5) + 1);
        chest.SetInt("posz", 5);
        chest.SetString("blockCode", "game:chest-east");
        chest["item"] = new ItemstackAttribute(null);
        var inner = new TreeAttribute();
        inner.SetInt("qslots", 16);
        chest["inventory"] = inner;
        world.RawEntries.Add((55, G(55, 5) + 1, 5, Entry(ContainerClass, chest)));
        return world;
    }

    static FixtureWorld TallWorldDefinition()
    {
        static int G2(int x, int z) => 300 + (x + z) % 20;
        static bool Lake(int x, int z) => x >= 180 && x < 186;
        int lampX = 170, lampZ = 230, lampY = G2(lampX, lampZ) + 1;
        var world = new FixtureWorld
        {
            ChunksY = 16,
            Solid = (x, y, z) =>
            {
                if (y == 0) return Stone;
                if (Lake(x, z)) return y <= 280 ? (y < 270 ? Stone : Soil) : 0;
                int g = G2(x, z);
                if (y < g - 5) return Stone;
                if (y <= g) return Soil;
                if (x == lampX && z == lampZ && y == g + 1) return Lamp;
                if (x % 3 == 0 && y == g + 1) return SnowLayer;
                return 0;
            },
            Fluid = (x, y, z) => Lake(x, z) && y > 280 && y <= 290 ? Water : 0,
            Rain = (x, z) =>
            {
                if (Lake(x, z)) return 290;
                int g = G2(x, z);
                return (x == lampX && z == lampZ) || x % 3 == 0 ? g + 1 : g;
            },
            Light = (x, y, z) => 0,
        };
        world.Light = (x, y, z) =>
        {
            uint value = y > world.Rain(x, z) ? 31u : 0u;
            int d = Math.Abs(x - lampX) + Math.Abs(y - lampY) + Math.Abs(z - lampZ);
            if (d <= 5) value |= (uint)(20 - 2 * d) << 5 | 40u << 10 | 3u << 16;
            return value;
        };
        return world;
    }

    static uint Cuboid(int x1, int y1, int z1, int x2, int y2, int z2, int material) =>
        (uint)(x1 | (y1 << 4) | (z1 << 8) | ((x2 - 1) << 12) | ((y2 - 1) << 16) | ((z2 - 1) << 20) | (material << 24));

    static void AddChisel(FixtureWorld world, int x, int y, int z, uint[] cuboids, params int[] ids)
    {
        var chisel = new BlockEntityMicroBlock
        {
            Pos = new BlockPos(x, y, z),
            VoxelCuboids = new List<uint>(cuboids),
            BlockIds = ids,
            Block = new Block { Code = new AssetLocation("game", "chiseledblock-granite") },
        };
        world.Entities.Add((chisel, MicroBlockClass));
    }

    static void AddFruit(FixtureWorld world, BlockEntityFruitTreePart part, int x, int y, int z, string type,
        EnumFoliageState state, EnumTreePartType partType, BlockFacing growth, Vec3i? rootOff = null, double timer = 0)
    {
        part.Pos = new BlockPos(x, y, z);
        part.TreeType = type;
        part.FoliageState = state;
        part.PartType = partType;
        part.GrowthDir = growth;
        part.RootOff = rootOff;
        part.Block = new Block { Code = new AssetLocation("game", part is BlockEntityFruitTreeBranch ? "fruittree-branch" : "fruittree-foliage") };
        if (part is BlockEntityFruitTreeBranch branch) branch.lastGrowthAttemptTotalDays = timer;
        world.Entities.Add((part, part is BlockEntityFruitTreeBranch ? BranchClass : FoliageClass));
    }

    // ---- Writing a savegame ----

    internal static IReadOnlyDictionary<string, LodCaptureEntityKind> EntityClasses => new Dictionary<string, LodCaptureEntityKind>
    {
        [MicroBlockClass] = LodSavegameScan.CaptureKindOf(typeof(BlockEntityMicroBlock)),
        [FoliageClass] = LodSavegameScan.CaptureKindOf(typeof(BlockEntityFruitTreeFoliage)),
        [BranchClass] = LodSavegameScan.CaptureKindOf(typeof(BlockEntityFruitTreeBranch)),
        [ContainerClass] = LodSavegameScan.CaptureKindOf(typeof(BlockEntity)),
    };

    /// <summary>The fingerprint's watched classes, chosen the way the server chooses them.</summary>
    internal static IReadOnlyCollection<string> WatchedClasses => new[]
    {
        (MicroBlockClass, typeof(BlockEntityMicroBlock)), (FoliageClass, typeof(BlockEntityFruitTreeFoliage)),
        (BranchClass, typeof(BlockEntityFruitTreeBranch)), (ContainerClass, typeof(BlockEntity)),
    }.Where(p => LodSavegameScan.FingerprintWatches(p.Item2)).Select(p => p.Item1).ToArray();

    internal static LodSavegameDecodeContext Context(int chunksY) => new()
    {
        ChunksY = chunksY,
        EntityClasses = EntityClasses,
        IsChisel = IsChisel,
        StandsInForChisel = StandsIn,
    };

    static bool IsChisel(int id) => id == ChiselBlock;
    static bool StandsIn(int id) => id is Stone or Planks or Soil;

    static readonly ChunkDataPool Pool = new(ChunkSize, null);

    /// <summary>The engine's own bytes for one column: its map chunk and every chunk row.</summary>
    internal static (byte[] Map, byte[][] Rows) BuildColumn(FixtureWorld world, int cx, int cz)
    {
        var rows = new byte[world.ChunksY][];
        for (int cy = 0; cy < world.ChunksY; cy++)
        {
            ServerChunk chunk = ServerChunk.CreateNew(Pool);
            var data = (ChunkData)chunk.Data;
            bool any = false;
            for (int ly = 0; ly < ChunkSize; ly++)
            for (int lz = 0; lz < ChunkSize; lz++)
            for (int lx = 0; lx < ChunkSize; lx++)
            {
                int x = cx * ChunkSize + lx, y = cy * ChunkSize + ly, z = cz * ChunkSize + lz;
                int index = (ly * ChunkSize + lz) * ChunkSize + lx;
                int solid = world.Solid(x, y, z);
                if (solid != 0) { data[index] = solid; any = true; }
                int fluid = world.Fluid(x, y, z);
                if (fluid != 0) { data.SetFluid(index, fluid); any = true; }
                uint light = world.Light(x, y, z);
                if (light != 0) data.SetLight(index, light);
            }
            if (!any) chunk.Empty = true;

            var entries = new List<byte[]>();
            foreach ((BlockEntity entity, string cls) in world.Entities)
            {
                if (InChunk(entity.Pos.X, entity.Pos.Y, entity.Pos.Z, cx, cy, cz)) entries.Add(EntryOf(entity, cls));
            }
            foreach ((int x, int y, int z, byte[] entry) in world.RawEntries)
            {
                if (InChunk(x, y, z, cx, cy, cz)) entries.Add(entry);
            }
            rows[cy] = WithBlockEntities(chunk.ToBytes(), entries);
        }

        ServerMapChunk map = ServerMapChunk.CreateNew(null);
        for (int lz = 0; lz < ChunkSize; lz++)
        for (int lx = 0; lx < ChunkSize; lx++)
            map.RainHeightMap[lz * ChunkSize + lx] = (ushort)world.Rain(cx * ChunkSize + lx, cz * ChunkSize + lz);
        map.CurrentIncompletePass = world.Pass;
        return (map.ToBytes(), rows);
    }

    static bool InChunk(int x, int y, int z, int cx, int cy, int cz) =>
        x >> 5 == cx && z >> 5 == cz && y >> 5 == cy;

    /// <summary>Writes a savegame-shaped file holding the given columns. <paramref name="journal"/> null leaves SQLite's default.</summary>
    internal static void WriteWorld(string path, FixtureWorld world, (int Cx, int Cz)[] columns, string? journal)
    {
        using var conn = OpenWritable(path);
        if (journal != null) Execute(conn, $"PRAGMA journal_mode={journal};");
        CreateSchema(conn);
        foreach ((int cx, int cz) in columns)
        {
            (byte[] map, byte[][] rows) = BuildColumn(world, cx, cz);
            Insert(conn, "mapchunk", LodSavegameScan.Index(cx, 0, cz), map);
            for (int y = 0; y < rows.Length; y++) Insert(conn, "chunk", LodSavegameScan.Index(cx, y, cz), rows[y]);
        }
    }

    internal static void CreateSchema(SqliteConnection conn) => Execute(conn, @"
        CREATE TABLE gamedata (savegameid INTEGER PRIMARY KEY, data BLOB);
        CREATE TABLE chunk (position INTEGER PRIMARY KEY, data BLOB);
        CREATE TABLE mapchunk (position INTEGER PRIMARY KEY, data BLOB);
        CREATE TABLE mapregion (position INTEGER PRIMARY KEY, data BLOB);");

    internal static void Insert(SqliteConnection conn, string table, long position, byte[]? data)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"INSERT OR REPLACE INTO {table} (position, data) VALUES ($p, $d);";
        cmd.Parameters.AddWithValue("$p", position);
        cmd.Parameters.AddWithValue("$d", (object?)data ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    internal static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    internal static SqliteConnection OpenWritable(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ConnectionString);
        conn.Open();
        return conn;
    }

    // ---- Stored block entities, as ServerChunk.FastSerializeBlockEntities writes them ----

    internal static byte[] Entry(string className, TreeAttribute tree)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(className);
            tree.ToBytes(writer);
        }
        return stream.ToArray();
    }

    internal static byte[] EntryOf(BlockEntity entity, string className)
    {
        var tree = new TreeAttribute();
        entity.ToTreeAttributes(tree);
        return Entry(className, tree);
    }

    // ---- Protobuf surgery on engine-written rows ----

    internal static List<(int Number, byte[] Raw)> Fields(byte[] message)
    {
        var fields = new List<(int, byte[])>();
        int offset = 0;
        while (offset < message.Length)
        {
            int start = offset;
            if (!LodSavegameScan.TryReadVarint(message, ref offset, out ulong tag)) throw new InvalidDataException("bad tag");
            switch ((int)(tag & 7))
            {
                case 0: LodSavegameScan.TryReadVarint(message, ref offset, out _); break;
                case 1: offset += 8; break;
                case 2:
                    LodSavegameScan.TryReadVarint(message, ref offset, out ulong length);
                    offset += (int)length;
                    break;
                case 5: offset += 4; break;
                default: throw new InvalidDataException("bad wire type");
            }
            fields.Add(((int)(tag >> 3), message[start..offset]));
        }
        return fields;
    }

    static byte[] Concat(IEnumerable<byte[]> parts) => parts.SelectMany(p => p).ToArray();

    internal static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        while (value >= 0x80)
        {
            bytes.Add((byte)(value | 0x80));
            value >>= 7;
        }
        bytes.Add((byte)value);
        return bytes.ToArray();
    }

    internal static byte[] LengthField(int number, byte[] payload) =>
        Concat(new[] { Varint((ulong)(number << 3 | 2)), Varint((ulong)payload.Length), payload });

    internal static byte[] VarintField(int number, ulong value) =>
        Concat(new[] { Varint((ulong)(number << 3)), Varint(value) });

    /// <summary>The row with its block-entity count (7) and entries (8) placed in field order.</summary>
    internal static byte[] WithBlockEntities(byte[] row, IReadOnlyList<byte[]> entries)
    {
        var fields = Fields(row).Where(f => f.Number is not (7 or 8)).ToList();
        var output = new List<byte[]>();
        output.AddRange(fields.Where(f => f.Number < 7).Select(f => f.Raw));
        if (entries.Count > 0)
        {
            output.Add(VarintField(7, (ulong)entries.Count));
            output.AddRange(entries.Select(e => LengthField(8, e)));
        }
        output.AddRange(fields.Where(f => f.Number > 8).Select(f => f.Raw));
        return Concat(output);
    }

    internal static byte[] WithoutFields(byte[] row, params int[] numbers) =>
        Concat(Fields(row).Where(f => !numbers.Contains(f.Number)).Select(f => f.Raw));

    /// <summary>The row with field <paramref name="number"/> replaced by <paramref name="raw"/> (or removed), in field order.</summary>
    internal static byte[] WithField(byte[] row, int number, byte[]? raw)
    {
        var fields = Fields(row).Where(f => f.Number != number).ToList();
        if (raw != null) fields.Add((number, raw));
        return Concat(fields.OrderBy(f => f.Number).Select(f => f.Raw));
    }

    // ---- The two capture paths ----

    static readonly bool[] Reeds = MakeReeds();
    static readonly byte[] SubmergedSlabs = MakeSubmerged();
    static readonly string?[] WetVariants = MakeWet();

    static bool[] MakeReeds()
    {
        var table = new bool[Chest + 1];
        table[Reed] = true;
        return table;
    }

    static byte[] MakeSubmerged()
    {
        var table = new byte[Chest + 1];
        table[Water] = LodBlockPolicy.LiquidBit;
        table[Flowing] = LodBlockPolicy.LiquidBit;
        table[Slab] = LodBlockPolicy.SubmergedHalfBit;
        return table;
    }

    static string?[] MakeWet()
    {
        var table = new string?[Chest + 1];
        table[Water] = LodWetSlab.Prefix + "game:water-still-7";
        table[Flowing] = LodWetSlab.Prefix + "game:water-d-3";
        return table;
    }

    /// <summary>
    /// The live path over the frozen bytes: the engine loads the column, the block entities that
    /// wrote it sit in its table, the live collectors copy them, and capture runs as it does in play.
    /// </summary>
    static CaptureResult? ReferenceCapture(FixtureWorld world, int cx, int cz, string path)
    {
        (byte[] map, byte[][] rows) = ReadBack(path, cx, cz, world.ChunksY);
        var chunks = new IWorldChunk?[world.ChunksY];
        for (int cy = 0; cy < world.ChunksY; cy++)
        {
            // Entities, block entities and decors need a running server to load; the chunk's
            // blocks, fluids and light are the engine's own decode.
            chunks[cy] = ServerChunk.FromBytes(WithoutFields(rows[cy], 5, 6, 7, 8, 14), Pool, null);
        }
        foreach ((BlockEntity entity, _) in world.Entities)
        {
            if (entity.Pos.X >> 5 != cx || entity.Pos.Z >> 5 != cz) continue;
            chunks[entity.Pos.Y >> 5]!.BlockEntities[entity.Pos] = entity;
        }
        ushort[] rain = ServerMapChunk.FromBytes(map).RainHeightMap;

        return LodWorker.Capture(new CaptureJob
        {
            Epoch = 1,
            Cx = cx,
            Cz = cz,
            SnowStateObserved = true,
            Chunks = chunks,
            RainMap = (ushort[])rain.Clone(),
            Chisels = LodChiselStandIn.Collect(chunks, cx, cz, IsChisel, StandsIn),
            Foliage = LodFruitTrees.Collect(chunks, cx, cz),
            Reeds = Reeds,
            SubmergedSlabs = SubmergedSlabs,
            WetVariants = WetVariants,
        });
    }

    /// <summary>
    /// The import's job. Deliberately not marked observed: block light must come from the source,
    /// not from the live sighting flag.
    /// </summary>
    internal static CaptureJob ImportJob(LodDecodedColumn column) => new()
    {
        Epoch = 1,
        Cx = column.Cx,
        Cz = column.Cz,
        SnowStateObserved = false,
        Source = EnumCaptureSource.DirectSavegameImport,
        Decoded = column,
        Chunks = Array.Empty<IWorldChunk?>(),
        RainMap = column.RainHeights,
        Chisels = column.Chisels,
        Foliage = column.Foliage,
        Reeds = Reeds,
        SubmergedSlabs = SubmergedSlabs,
        WetVariants = WetVariants,
    };

    static (byte[] Map, byte[][] Rows) ReadBack(string path, int cx, int cz, int chunksY)
    {
        using var conn = OpenWritable(path);
        byte[] Get(string table, long position)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT data FROM {table} WHERE position = $p;";
            cmd.Parameters.AddWithValue("$p", position);
            return (byte[])cmd.ExecuteScalar()!;
        }
        var rows = new byte[chunksY][];
        for (int y = 0; y < chunksY; y++) rows[y] = Get("chunk", LodSavegameScan.Index(cx, y, cz));
        return (Get("mapchunk", LodSavegameScan.Index(cx, 0, cz)), rows);
    }

    // ---- Comparison ----

    static List<string> CaptureDifferences(CaptureResult? live, CaptureResult? imported)
    {
        var diffs = new List<string>();
        if (live == null || imported == null)
        {
            if (live != imported) diffs.Add($"one path captured nothing (live {live != null}, import {imported != null})");
            return diffs;
        }
        if (live.SectionKey != imported.SectionKey) diffs.Add("section key");
        if (live.Cx != imported.Cx || live.Cz != imported.Cz) diffs.Add("column");
        for (int col = 0; col < live.RunsByColumn.Length; col++)
        {
            ulong[]? a = live.RunsByColumn[col], b = imported.RunsByColumn[col];
            if (a == null && b == null) continue;
            if (a == null || b == null || !a.SequenceEqual(b))
                diffs.Add($"runs of section column {col}: live [{Runs(a)}] import [{Runs(b)}]");
        }
        CompareMaps(diffs, "stand-in originals", live.StandInOriginals, imported.StandInOriginals);
        CompareMaps(diffs, "run variants", live.RunVariants, imported.RunVariants);
        if (!(live.BlockLight ?? Array.Empty<ushort>()).SequenceEqual(imported.BlockLight ?? Array.Empty<ushort>()))
            diffs.Add("block light");
        if (live.ChiselStandIns != imported.ChiselStandIns) diffs.Add($"stand-ins {live.ChiselStandIns} vs {imported.ChiselStandIns}");
        if (live.ChiselsWithoutMaterial != imported.ChiselsWithoutMaterial) diffs.Add("chisels without material");
        if (live.EstimatedBytes != imported.EstimatedBytes) diffs.Add("estimated bytes");
        return diffs;
    }

    static string Runs(ulong[]? runs) => runs == null ? "none" : string.Join(" ", runs.Select(r =>
        $"{LodSection.RunPaletteId(r)}@{LodSection.RunYBottom(r)}-{LodSection.RunYTop(r)}"));

    static void CompareMaps<T>(List<string> diffs, string what, Dictionary<int, T>? a, Dictionary<int, T>? b)
    {
        a ??= new Dictionary<int, T>();
        b ??= new Dictionary<int, T>();
        if (a.Count != b.Count) diffs.Add($"{what}: {a.Count} vs {b.Count}");
        foreach ((int key, T value) in a)
        {
            if (!b.TryGetValue(key, out T? other) || !Equals(value, other)) diffs.Add($"{what} at {key}: {value} vs {other}");
        }
    }

    static string First(List<string> diffs) => diffs.Count == 0 ? "" : " - first: " + string.Join("; ", diffs.Take(3));

    /// <summary>A minimal apply: one palette entry per block and variant, coloured by id, as the owning thread would.</summary>
    static LodSection Apply(IEnumerable<CaptureResult?> results)
    {
        var section = new LodSection();
        foreach (CaptureResult? result in results)
        {
            if (result == null) continue;
            var batch = new ulong[]?[result.RunsByColumn.Length];
            for (int col = 0; col < batch.Length; col++)
            {
                ulong[]? runs = result.RunsByColumn[col];
                if (runs == null) continue;
                var mapped = new ulong[runs.Length];
                for (int i = 0; i < runs.Length; i++)
                {
                    int blockId = LodSection.RunPaletteId(runs[i]);
                    string? variant = null;
                    result.RunVariants?.TryGetValue(LodChiselStandIn.RunKey(col, LodSection.RunYTop(runs[i])), out variant);
                    int pid = section.FindOrAddPaletteEntry(blockId, unchecked((int)(0xFF000000u | (uint)blockId * 2654435761u >> 8)),
                        FlagsOf(blockId), variant: variant);
                    mapped[i] = LodSection.PackRun(pid, LodSection.RunYTop(runs[i]), LodSection.RunYBottom(runs[i]));
                }
                batch[col] = mapped;
            }
            section.SetLight(batch, result.BlockLight);
            section.ReplaceColumns(batch, out _);
        }
        return section;
    }

    static byte FlagsOf(int blockId) => blockId switch
    {
        Water or Flowing => LodPaletteEntry.FlagWater,
        SnowLayer => LodPaletteEntry.FlagSnowLayer,
        Reed => LodPaletteEntry.FlagCrossed | LodPaletteEntry.FlagCutout,
        _ => 0,
    };

    static List<string> SectionDifferences(LodSection a, LodSection b)
    {
        var diffs = new List<string>();
        if (a.Palette.Count != b.Palette.Count) diffs.Add($"palette size {a.Palette.Count} vs {b.Palette.Count}");
        for (int i = 0; i < Math.Min(a.Palette.Count, b.Palette.Count); i++)
        {
            LodPaletteEntry x = a.Palette[i], y = b.Palette[i];
            if (x.BlockId != y.BlockId || x.Variant != y.Variant || x.Color != y.Color || x.Flags != y.Flags)
                diffs.Add($"palette entry {i}");
        }
        for (int col = 0; col < LodSection.GridSize * LodSection.GridSize; col++)
        {
            if (!a.ColumnRuns(col).SequenceEqual(b.ColumnRuns(col))) diffs.Add($"column {col}");
        }
        if (!(a.BlockLight ?? Array.Empty<ushort>()).SequenceEqual(b.BlockLight ?? Array.Empty<ushort>())) diffs.Add("light");
        return diffs;
    }

    // ---- Failure and fallback fixtures, decoded in memory ----

    /// <summary>A small world: stone and soil to 40, one chisel and one fruit crown above, two chunks tall.</summary>
    internal static FixtureWorld SmallWorld() => new()
    {
        ChunksY = 2,
        Solid = (x, y, z) => y <= 40 ? (y < 37 ? Stone : Soil) : x == 1 && z == 1 && y == 41 ? ChiselBlock
            : x == 2 && z == 1 && y == 41 ? Crown : 0,
        Fluid = (x, y, z) => 0,
        Light = (x, y, z) => y > 41 ? 31u : 0u,
        Rain = (x, z) => x is 1 or 2 && z == 1 ? 41 : 40,
    };

    static LodSavegameColumnRows Rows(byte[] map, byte[][] rows, int cx = 0, int cz = 0) => new()
    {
        Cx = cx,
        Cz = cz,
        ChunksY = rows.Length,
        MapChunk = map,
        Chunks = rows.Select(r => (byte[]?)r).ToArray(),
        RowsPresent = rows.Length,
    };

    static EnumColumnDecodeOutcome DecodeOutcome(byte[] map, byte[][] rows, out string reason)
    {
        var decoder = new LodSavegameColumnDecoder(Context(rows.Length));
        return decoder.Decode(Rows(map, rows), out _, out reason);
    }

    static void MapChunkPassReading(Check c)
    {
        byte[] done = VarintField(4, 6), preDone = VarintField(4, 5);
        c.True(LodSavegameColumnDecoder.TryReadMapChunkPass(done, out int pass) && pass == 6,
            "the pass reader accepts Done (6)");
        c.True(LodSavegameColumnDecoder.TryReadMapChunkPass(preDone, out pass) && pass == 5,
            "the pass reader distinguishes PreDone (5)");
        c.True(LodSavegameColumnDecoder.TryReadMapChunkPass(Concat(new[] { done, preDone }), out pass) && pass == 5,
            "the last generation pass field wins");
        c.True(LodSavegameColumnDecoder.TryReadMapChunkPass(VarintField(3, 40), out pass) && pass == 0,
            "an absent generation pass has the protobuf default of zero");
        c.False(LodSavegameColumnDecoder.TryReadMapChunkPass(new byte[] { 0x20, 0x80 }, out _),
            "the pass reader rejects a truncated pass varint");
        c.False(LodSavegameColumnDecoder.TryReadMapChunkPass(LengthField(4, new byte[] { 6 }), out _),
            "the pass reader rejects field 4 with the wrong wire type");
        c.False(LodSavegameColumnDecoder.TryReadMapChunkPass(Concat(new[] { done, new byte[] { 0 } }), out _),
            "the pass reader rejects a malformed tag after a completed pass");
        c.False(LodSavegameColumnDecoder.TryReadMapChunkPass(Concat(new[] { done, new byte[] { 0x2A, 0x01 } }), out _),
            "the pass reader rejects a truncated skipped field after a completed pass");
    }

    static void MapChunkFailures(Check c)
    {
        FixtureWorld world = SmallWorld();
        (byte[] map, byte[][] rows) = BuildColumn(world, 0, 0);
        c.Eq(EnumColumnDecodeOutcome.Ok, DecodeOutcome(map, rows, out string reason), "the small world decodes " + reason);

        c.Eq(EnumColumnDecodeOutcome.Ok,
            LodSavegameColumnDecoder.DecodeMapChunk(map, out ushort[]? rain, out int pass, out _),
            "the engine's own map chunk bytes decode");
        c.True(rain != null && rain[1 * 32 + 1] == 41 && rain[0] == 40 && pass == (int)EnumWorldGenPass.Done,
            "to its rain map and its finished pass");
        c.True(LodSavegameColumnDecoder.TryReadMapChunkPass(map, out int quickPass) && quickPass == pass,
            "the pass reader agrees with the full decoder on engine map chunk bytes");

        world.Pass = EnumWorldGenPass.Terrain;
        (byte[] early, _) = BuildColumn(world, 0, 0);
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, DecodeOutcome(early, rows, out reason),
            "a column stopped at an earlier generation pass cannot be decoded");
        c.True(reason.Contains("pass"), "and says which pass");

        ServerMapChunk shortMap = ServerMapChunk.CreateNew(null);
        shortMap.RainHeightMap = new ushort[1023];
        shortMap.CurrentIncompletePass = EnumWorldGenPass.Done;
        c.Eq(EnumColumnDecodeOutcome.Corrupt, DecodeOutcome(shortMap.ToBytes(), rows, out _),
            "a rain map of 1,023 heights is not one the game wrote");

        var decoder = new LodSavegameColumnDecoder(Context(2));
        var missingVertical = Rows(early, rows);
        missingVertical.Chunks[1] = null;
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired,
            decoder.Decode(missingVertical, out _, out reason, out bool unfinished),
            "a missing vertical row does not mask the unfinished generation pass");
        c.True(unfinished && reason.Contains("pass"), "the decoder identifies the unfinished pass for routing");
        var noMap = Rows(map, rows);
        noMap.MapChunk = null;
        c.Eq(EnumColumnDecodeOutcome.Missing, decoder.Decode(noMap, out _, out _), "no map chunk is missing, not corrupt");
        c.Eq(EnumColumnDecodeOutcome.Corrupt, DecodeOutcome(map[..(map.Length / 2)], rows, out _),
            "a truncated map chunk is corrupt");
    }

    static void ChunkRowFailures(Check c)
    {
        FixtureWorld world = SmallWorld();
        (byte[] map, byte[][] rows) = BuildColumn(world, 0, 0);

        byte[][] With(int y, byte[] row)
        {
            var copy = (byte[][])rows.Clone();
            copy[y] = row;
            return copy;
        }

        c.Eq(EnumColumnDecodeOutcome.FallbackRequired,
            DecodeOutcome(map, With(0, WithField(rows[0], 15, VarintField(15, 1))), out string reason),
            "compression version 1 needs the game's fluid conversion");
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, DecodeOutcome(map, With(0, WithField(rows[0], 15, null)), out _),
            "a row with no compression version is the oldest layout");
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, DecodeOutcome(map, With(0, WithField(rows[0], 1, null)), out _),
            "a row with no block layer is not one the game wrote");
        c.Eq(EnumColumnDecodeOutcome.Corrupt, DecodeOutcome(map, With(0, rows[0][..(rows[0].Length / 2)]), out _),
            "a truncated row is corrupt");

        // A layer whose bit planes are not a zstd frame.
        byte[] garbageLayer = Concat(new[] { BitConverter.GetBytes(-8), BitConverter.GetBytes(0), BitConverter.GetBytes(Stone),
            Encoding.ASCII.GetBytes("not a zstd frame at all") });
        c.Eq(EnumColumnDecodeOutcome.Corrupt, DecodeOutcome(map, With(0, WithField(rows[0], 1, LengthField(1, garbageLayer))), out _),
            "bit planes that are not a zstd frame are corrupt");

        // A frame that declares more than the game ever writes is refused before it is unpacked (G291).
        byte[] bomb = LodZstdCodec.TryCompressRaw(new byte[200_000])!;
        byte[] bombLayer = Concat(new[] { BitConverter.GetBytes(-8), BitConverter.GetBytes(0), BitConverter.GetBytes(Stone), bomb });
        c.Eq(EnumColumnDecodeOutcome.Corrupt, DecodeOutcome(map, With(0, WithField(rows[0], 1, LengthField(1, bombLayer))), out reason),
            "a layer declaring 200,000 bytes of bit planes is refused");
        c.True(reason.Contains("declares"), "by its declared size");

        // Empty layers read as air, and an all-air chunk decodes.
        byte[] emptyBlocks = LengthField(1, new byte[4]);
        var decoder = new LodSavegameColumnDecoder(Context(2));
        c.Eq(EnumColumnDecodeOutcome.Ok, decoder.Decode(Rows(map, With(1, WithField(rows[1], 1, emptyBlocks))),
                out LodDecodedColumn? airy, out reason), "a chunk whose block layer is empty decodes " + reason);
        c.True(airy != null && airy.Chunks[1].Blocks == null && airy.Chunks[1].Solid(5) == 0, "as air");

        var missing = Rows(map, rows);
        missing.Chunks[1] = null;
        c.Eq(EnumColumnDecodeOutcome.Missing, decoder.Decode(missing, out _, out reason),
            "a column with a chunk row absent is missing; the game would discard and regenerate it");
    }

    static void BlockEntityFailures(Check c)
    {
        FixtureWorld world = SmallWorld();
        (byte[] map, byte[][] rows) = BuildColumn(world, 0, 0);

        EnumColumnDecodeOutcome WithEntry(byte[] entry, out LodDecodedColumn? column)
        {
            var copy = (byte[][])rows.Clone();
            copy[1] = WithBlockEntities(rows[1], new[] { entry });
            var decoder = new LodSavegameColumnDecoder(Context(2));
            return decoder.Decode(Rows(map, copy), out column, out _);
        }

        TreeAttribute Foliage(string type = "cherry", int state = (int)EnumFoliageState.Ripe, int growth = 4)
        {
            var tree = new TreeAttribute();
            tree.SetInt("posx", 2);
            tree.SetInt("posy", 41);
            tree.SetInt("posz", 1);
            tree.SetString("blockCode", "game:fruittree-foliage");
            tree.SetInt("partType", (int)EnumTreePartType.Leaves);
            tree.SetInt("foliageState", state);
            tree.SetInt("growthDir", growth);
            tree.SetString("treeType", type);
            return tree;
        }
        TreeAttribute Chisel()
        {
            var tree = new TreeAttribute();
            tree.SetInt("posx", 1);
            tree.SetInt("posy", 41);
            tree.SetInt("posz", 1);
            tree["materials"] = new IntArrayAttribute(new[] { Stone });
            tree["cuboids"] = new IntArrayAttribute(new[] { (int)Cuboid(0, 0, 0, 16, 16, 16, 0) });
            return tree;
        }

        c.Eq(EnumColumnDecodeOutcome.Ok, WithEntry(Entry(FoliageClass, Foliage()), out LodDecodedColumn? ok),
            "a hand-written fruit crown decodes");
        c.True(ok?.Foliage != null && ok.Foliage[LodChiselStandIn.IndexOf(2, 41, 1)] == (Crown, "cherry:ripe"),
            "to its crown's look");
        c.Eq(EnumColumnDecodeOutcome.Ok, WithEntry(Entry(MicroBlockClass, Chisel()), out ok), "a hand-written chisel decodes");
        c.True(ok?.Chisels is { Count: 1 } list && list[0].ChiselBlockId == ChiselBlock && list[0].Materials[0] == Stone,
            "to its materials");

        TreeAttribute noState = Foliage();
        noState.RemoveAttribute("foliageState");
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(FoliageClass, noState), out _),
            "a crown with no season state goes to the game rather than being guessed");
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(FoliageClass, Foliage(growth: 9)), out _),
            "a crown growing in no direction the game knows falls back");
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(FoliageClass, Foliage(state: 42)), out _),
            "a season state this build does not know falls back");
        TreeAttribute wrongType = Foliage();
        wrongType.SetString("foliageState", "ripe");
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(FoliageClass, wrongType), out _),
            "a field stored as the wrong type falls back");

        TreeAttribute named = Chisel();
        named["materials"] = new StringArrayAttribute(new[] { "rock-granite" });
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(MicroBlockClass, named), out _),
            "a chisel naming its materials by code needs the game's registry");
        TreeAttribute longCuboids = Chisel();
        longCuboids["cuboids"] = new LongArrayAttribute(new[] { (long)Cuboid(0, 0, 0, 16, 16, 16, 0) });
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(MicroBlockClass, longCuboids), out _),
            "a chisel with its cuboids in the old long form falls back");
        TreeAttribute noCuboids = Chisel();
        noCuboids.RemoveAttribute("cuboids");
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(MicroBlockClass, noCuboids), out _),
            "a chisel with no cuboids would be a default cube to the game; it falls back");
        TreeAttribute withItem = Chisel();
        withItem["item"] = new ItemstackAttribute(null);
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(MicroBlockClass, withItem), out _),
            "an item stack inside a read entity cannot be stepped over outside the game");
        TreeAttribute noPos = Chisel();
        noPos.RemoveAttribute("posx");
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(MicroBlockClass, noPos), out _),
            "an entity with no position falls back");
        byte[] truncated = Entry(MicroBlockClass, Chisel());
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(truncated[..^3], out _),
            "a truncated chisel entry falls back");

        TreeAttribute chest = Chisel();
        chest["item"] = new ItemstackAttribute(null);
        c.Eq(EnumColumnDecodeOutcome.Ok, WithEntry(Entry(ContainerClass, chest), out ok),
            "an entity the capture does not read is never parsed, whatever it holds");
        c.True(ok?.Chisels == null, "and contributes nothing");
        c.Eq(EnumColumnDecodeOutcome.Ok, WithEntry(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x7F, 1, 2 }, out _),
            "an entry whose class code cannot be read is skipped, as the game skips it");
        c.Eq(EnumColumnDecodeOutcome.Ok, WithEntry(Entry(FoliageClass, Foliage(type: "")), out ok),
            "a crown with no species yet decodes");
        c.True(ok?.Foliage == null, "and keeps the block's own look, as the live capture does");

        // Geometry-based chisel bounds (256 addressable materials, 4096 voxels in a 16^3 block).
        TreeAttribute tooManyMaterials = Chisel();
        tooManyMaterials["materials"] = new IntArrayAttribute(Enumerable.Repeat(Stone, LodSavegameColumnDecoder.MaxChiselMaterials + 1).ToArray());
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(MicroBlockClass, tooManyMaterials), out _),
            "a chisel with more than 256 materials falls back before entering StandInFor");
        TreeAttribute tooManyCuboids = Chisel();
        tooManyCuboids["cuboids"] = new IntArrayAttribute(Enumerable.Repeat((int)Cuboid(0, 0, 0, 1, 1, 1, 0), LodSavegameColumnDecoder.MaxChiselCuboids + 1).ToArray());
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(MicroBlockClass, tooManyCuboids), out _),
            "a chisel with more than 4,096 cuboids falls back");
        TreeAttribute fullVolumeSplit = Chisel();
        fullVolumeSplit["cuboids"] = new IntArrayAttribute(new[]
        {
            (int)Cuboid(0, 0, 0, 8, 16, 16, 0),
            (int)Cuboid(8, 0, 0, 16, 16, 16, 0),
        });
        c.Eq(EnumColumnDecodeOutcome.Ok, WithEntry(Entry(MicroBlockClass, fullVolumeSplit), out _),
            "a valid full-volume chisel (4,096 non-overlapping voxels) decodes");
        TreeAttribute overlappingCuboids = Chisel();
        overlappingCuboids["cuboids"] = new IntArrayAttribute(new[]
        {
            (int)Cuboid(0, 0, 0, 16, 16, 16, 0),
            (int)Cuboid(0, 0, 0, 16, 16, 16, 0),
        });
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(MicroBlockClass, overlappingCuboids), out _),
            "an in-limit chisel whose summed cuboid volume exceeds 4,096 voxels falls back before capture");

        // Fruit-tree species size cap checked before caching into LodFruitTrees's static tables.
        string longSpecies = new string('a', LodSavegameColumnDecoder.MaxVariantUtf8Bytes);
        c.Eq(EnumColumnDecodeOutcome.FallbackRequired, WithEntry(Entry(FoliageClass, Foliage(type: longSpecies)), out _),
            "a fruit tree whose species exceeds the persisted variant byte cap falls back");
        TreeAttribute overlongOutOfChunk = Foliage(type: new string('b', LodSavegameColumnDecoder.MaxVariantUtf8Bytes - 4));
        overlongOutOfChunk.SetInt("posx", 99);
        c.Eq(EnumColumnDecodeOutcome.Ok, WithEntry(Entry(FoliageClass, overlongOutOfChunk), out ok),
            "an out-of-chunk fruit entity is skipped before variant length validation or caching");
        c.True(ok?.Foliage == null, "and produces no foliage entry");
    }

    /// <summary>
    /// Keeping the import's class list apart from the fingerprint's: a branch's growth timer still
    /// costs no reload, while a crown's season still does.
    /// </summary>
    static void FingerprintIgnoresBranchTimers(Check c)
    {
        FixtureWorld world = SmallWorld();
        (_, byte[][] rows) = BuildColumn(world, 0, 0);
        byte[][] watched = LodSavegameScan.EncodeWatchedClasses(WatchedClasses);

        byte[] RowWith(BlockEntityFruitTreePart part, string cls)
        {
            part.Pos = new BlockPos(2, 41, 1);
            part.TreeType = "cherry";
            part.Block = new Block { Code = new AssetLocation("game", "fruittree-branch") };
            return WithBlockEntities(rows[1], new[] { EntryOf(part, cls) });
        }

        ulong early = LodSavegameScan.HashRowBytes(RowWith(new BlockEntityFruitTreeBranch { lastGrowthAttemptTotalDays = 1 }, BranchClass), watched);
        ulong later = LodSavegameScan.HashRowBytes(RowWith(new BlockEntityFruitTreeBranch { lastGrowthAttemptTotalDays = 90 }, BranchClass), watched);
        c.Eq(early, later, "a branch's growth timer leaves the Rule 2 fingerprint unchanged");

        ulong ripe = LodSavegameScan.HashRowBytes(RowWith(new BlockEntityFruitTreeFoliage { FoliageState = EnumFoliageState.Ripe }, FoliageClass), watched);
        ulong bare = LodSavegameScan.HashRowBytes(RowWith(new BlockEntityFruitTreeFoliage { FoliageState = EnumFoliageState.DormantNoLeaves }, FoliageClass), watched);
        c.True(ripe != bare, "while a crown's season still changes it");
    }

    /// <summary>Decoders on separate threads share no state: four decode the same rows at once, identically.</summary>
    static void DecodersShareNothing(Check c)
    {
        FixtureWorld world = MainWorld();
        (byte[] map, byte[][] rows) = BuildColumn(world, 1, 0);
        var outputs = new CaptureResult?[4];
        Parallel.For(0, outputs.Length, i =>
        {
            var decoder = new LodSavegameColumnDecoder(Context(world.ChunksY));
            if (decoder.Decode(Rows(map, rows, 1, 0), out LodDecodedColumn? column, out _) == EnumColumnDecodeOutcome.Ok)
                outputs[i] = LodWorker.Capture(ImportJob(column!));
        });
        c.True(outputs.All(o => o != null), "four decoders on four threads all decode");
        c.True(outputs.Skip(1).All(o => CaptureDifferences(outputs[0], o).Count == 0), "and agree exactly");
    }
}
