using System.IO.Compression;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons.Checks;

/// <summary>
/// The Plants tab's promises: leaves in each shape cost what their rule says and cover nothing,
/// a plant switched off draws its cheaper form, one switch governs all of it, and a fruit tree's
/// variant survives the trip through storage while older readers can still read the row.
/// </summary>
public static class PlantDetailChecks
{
    const int Leaf = 1;
    const int Stone = 2;
    static readonly bool[] Leaves = { false, true, false };

    public static void Run(Check c)
    {
        Switches(c);
        LeafShapes(c);
        CanopyShadowFlags(c);
        LeavesCoverNothing(c);
        BuriedLeaves(c);
        VineSheets(c);
        GrassUnderTrees(c);
        ForageMarkers(c);
        FlowerSheets(c);
        BushSheets(c);
        MaxPreset(c);
        FruitWoodInTheCanopy(c);
        SwitchedOffPlants(c);
        VariantsInThePalette(c);
        VariantsInStorage(c);
        FruitTreeParts(c);
        BareCrownsCaptureAsTwigs(c);
        Wiring(c);
    }

    static void Switches(Check c)
    {
        LodVisualSettings on = LodVisualSettings.Default with { LeafShape = LodLeafShape.Planes };
        c.True(on.PlantTexturesOn && on.ReedShapesOn && on.CropShapesOn && on.BushTexturesOn
                && on.FruitTreeColorsOn && on.LeafShapeOn == LodLeafShape.Planes,
            "every plant feature is on by default");

        LodVisualSettings off = on with { PlantDetail = false };
        c.False(off.PlantTexturesOn || off.ReedShapesOn || off.CropShapesOn || off.BushTexturesOn
                || off.FruitTreeColorsOn,
            "Plant Detail off turns every one of them off");
        c.Eq(LodLeafShape.Cubes, off.LeafShapeOn, "and leaves go back to cubes");
        c.True(off.PlantTextures && off.LeafShape == LodLeafShape.Planes,
            "keeping the switches' own positions for when it comes back on");

        c.Eq(LodLeafShape.Cubes, (on with { PlantTextures = false }).LeafShapeOn,
            "a leaf plane has nothing to cut it out with Plant Textures off");

        // Owner, 2026-11-03: plants measured essentially free, so every preset keeps them.
        c.True(LodPreset.All.All(preset => preset.Visuals.PlantDetail && preset.Visuals.FlowerSheetsOn),
            "every preset keeps plants, flowers included");
        c.Eq(LodLeafShape.ClustersWithTops, LodVisualSettings.Default.LeafShape,
            "a new player gets the shape the owner chose");
        c.Eq(LodLeafShape.ClustersWithTops, new VintageHorizonsConfig().LeafShape,
            "a fresh config says the same");
        c.Eq(LodLeafShape.Cubes, LodVisualSettings.Performance.LeafShapeOn, "and Performance still draws cubes");
    }

    /// <summary>A tree crown: a 3x3 block of leaves four high, whose middle column is walled in.</summary>
    static LodSection Crown()
    {
        var columns = new List<(int, ulong[])>();
        for (int z = 10; z < 13; z++)
        {
            for (int x = 10; x < 13; x++)
                columns.Add((LodSection.ColumnIndex(x, z), new[] { LodSection.PackRun(0, 104, 100) }));
        }
        LodSection section = Fixtures.Section(columns.ToArray());
        section.Palette.Clear();
        section.Palette.Add(new LodPaletteEntry { BlockId = Leaf, Color = 0x336633, TextureSlot = 7 });
        return section;
    }

    static MeshResult Mesh(LodSection section, LodLeafShape shape)
    {
        bool[]? table = shape == LodLeafShape.Cubes ? null : Leaves;
        return LodMesher.BuildMesh(new MeshJob
        {
            Key = 0,
            Self = SectionSnapshot.Of(section, crossedShapes: _ => LodBlockPolicy.CrossedShapeByFlags,
                leafPlanes: table),
            Neighbors = new SectionSnapshot?[4],
            EmitTextureSlots = true,
            LeafShape = shape,
        });
    }

    static int Planes(MeshResult mesh)
    {
        int planes = 0;
        for (int q = 0; q < mesh.PackedOpaqueQuadCount; q++)
        {
            if (LodPackedQuadFormat.FaceOf(mesh.PackedOpaqueQuads, q) >= LodPackedFace.DiagonalRising) planes++;
        }
        return planes;
    }

    static void LeafShapes(Check c)
    {
        LodSection crown = Crown();
        c.Eq(0, Planes(Mesh(crown, LodLeafShape.Cubes)), "cubes draw no planes");

        // Eight outer columns merge up their height. The middle column's sides are all leaves, so
        // only its top block and its bottom block can be seen: two stretches, not one.
        MeshResult planes = Mesh(crown, LodLeafShape.Planes);
        c.Eq((8 + 2) * 2, Planes(planes), "two planes for each unbroken visible stretch of a column");
        c.Eq(planes.PackedOpaqueQuadCount, Planes(planes), "and nothing else");

        MeshResult tops = Mesh(crown, LodLeafShape.PlanesWithTops);
        c.Eq(Planes(planes) + 1, Planes(tops), "the canopy's tops merge into one flat plane");
        c.Eq(tops.PackedOpaqueQuadCount, Planes(tops), "which is a plane, not a solid top");

        // The crown spans x and z 10..12, so two-block cells 5 and 6 on each axis and heights
        // 50 and 51: four stacks of cells.
        MeshResult clusters = Mesh(crown, LodLeafShape.Clusters);
        c.Eq(4 * 2, Planes(clusters), "cells stack, and each stack is two planes");
        c.Eq(4 * 3, Planes(Mesh(crown, LodLeafShape.ClustersWithTops)), "tops add a flat plane to each stack");
        c.True(clusters.PackedOpaqueQuadCount < planes.PackedOpaqueQuadCount,
            "clusters are the cheapest in faces");
    }

    static void CanopyShadowFlags(Check c)
    {
        // One leaf at a cluster boundary exercises splits of the two-block VanillaStyle sheets.
        LodSection leaf = Fixtures.Section(
            (LodSection.ColumnIndex(16, 15), new[] { LodSection.PackRun(0, 104, 100) }));
        leaf.Palette.Clear();
        leaf.Palette.Add(new LodPaletteEntry { BlockId = Leaf, Color = 0x336633, TextureSlot = 7 });
        foreach (LodLeafShape shape in Enum.GetValues<LodLeafShape>())
        {
            MeshResult mesh = Mesh(leaf, shape);
            CheckCanopyFlags(c, mesh, shape != LodLeafShape.Cubes, shape.ToString());
            if (shape == LodLeafShape.VanillaStyle)
                c.True(mesh.ClusteredPackedOpaqueQuadCount > mesh.PackedOpaqueQuadCount,
                    "VanillaStyle fixture splits standing diagonals across cluster boundaries");
        }

        leaf.Palette.Add(new LodPaletteEntry { BlockId = Stone, Color = 0x444444 });
        leaf.SetColumn(LodSection.ColumnIndex(16, 15),
            [LodSection.PackRun(0, 101, 100), LodSection.PackRun(1, 100, 99)]);
        var reed = new BlockReeds
        {
            Code = new AssetLocation("game", "reeds-normal-free"),
            BlockMaterial = EnumBlockMaterial.Plant,
        };
        foreach (Block plant in new[] { reed, Named("tallgrass-medium-free", EnumBlockMaterial.Plant) })
        {
            leaf.Palette[0] = leaf.Palette[0] with { Flags = LodBlockPolicy.FlagsFor(plant) };
            var mesh = LodMesher.BuildMesh(new MeshJob
            {
                Self = SectionSnapshot.Of(leaf, crossedShapes: _ => LodBlockPolicy.CrossedShapeByFlags),
                Neighbors = new SectionSnapshot?[4],
                EmitTextureSlots = true,
            });
            c.Eq(plant == reed, Planes(mesh) > 0, $"{plant.Code} uses the expected crossed planes or mat");
            CheckCanopyFlags(c, mesh, false, plant.Code.Path);
        }
    }

    static void CheckCanopyFlags(Check c, MeshResult mesh, bool standingCanopy, string plant)
    {
        CheckStream(mesh.PackedOpaqueQuads, mesh.PackedOpaqueQuadCount, "flat");
        CheckStream(mesh.ClusteredPackedOpaqueQuads, mesh.ClusteredPackedOpaqueQuadCount, "clustered");

        void CheckStream(uint[] words, int count, string stream)
        {
            c.True(count > 0, $"{plant} has {stream} packed geometry");
            int flaggedFaces = 0;
            for (int q = 0; q < count; q++)
            {
                int word = q * LodPackedQuadFormat.WordsPerQuad;
                LodPackedFace face = LodPackedQuadFormat.FaceOf(words, q);
                bool textured = LodPackedQuadFormat.IsTextured(words[word]);
                uint heights = words[word + 1];
                bool expected = standingCanopy && face >= LodPackedFace.DiagonalRising
                    && (heights & 0xFFFFu) != heights >> 16;
                bool flagged = textured && (words[word + 2] & LodPackedQuadFormat.CanopyShadowFlag) != 0;
                c.Eq(expected, flagged, $"{plant} {stream} quad {q} canopy flag");
                if (flagged)
                {
                    flaggedFaces |= 1 << (int)face;
                    c.Eq(7, LodPackedQuadFormat.TextureSlot(words[word + 2]), $"{plant} {stream} caster keeps its slot");
                }
            }
            c.Eq(standingCanopy ? (1 << 6) | (1 << 7) : 0, flaggedFaces,
                $"{plant} {stream} stream has the expected caster orientations");
        }
    }

    static void LeavesCoverNothing(Check c)
    {
        // A stone pillar beside a leaf block: as cubes the leaf hides its side, as planes it must not.
        LodSection section = Fixtures.Section(
            (LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(0, 104, 100) }),
            (LodSection.ColumnIndex(11, 10), new[] { LodSection.PackRun(1, 104, 100) }));
        section.Palette.Clear();
        section.Palette.Add(new LodPaletteEntry { BlockId = Leaf, Color = 0x336633, TextureSlot = 7 });
        section.Palette.Add(new LodPaletteEntry { BlockId = Stone, Color = 0x777777 });

        int cubes = Mesh(section, LodLeafShape.Cubes).PackedOpaqueQuadCount;
        MeshResult planes = Mesh(section, LodLeafShape.Planes);
        // Stone's top, bottom and four walls, and the leaf's two planes.
        c.Eq(6 + 2, planes.PackedOpaqueQuadCount, "the stone keeps the wall a cube of leaves would hide");
        c.True(cubes > 0, "and a cube of leaves is still drawn the old way");

        section.Palette[0] = section.Palette[0] with { TextureSlot = 0 };
        c.Eq(0, Planes(Mesh(section, LodLeafShape.Planes)),
            "a leaf with no texture slot has nothing to cut a plane out with, and stays a cube");
    }

    static void BuriedLeaves(Check c)
    {
        // A lone leaf, and a leaf ringed by others at the reach and roofed over.
        LodSection lone = Fixtures.Section(
            (LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(0, 104, 100) }));
        lone.Palette.Clear();
        lone.Palette.Add(new LodPaletteEntry { BlockId = Leaf, Color = 0x336633, TextureSlot = 7 });
        c.Eq(0, HighestShade(Mesh(lone, LodLeafShape.Planes)), "a leaf with nothing around it is not shaded");

        var columns = new List<(int, ulong[])>();
        for (int z = 6; z <= 14; z++)
        {
            for (int x = 6; x <= 14; x++)
            {
                ulong[] runs = x == 10 && z == 10
                    ? new[] { LodSection.PackRun(0, 120, 110), LodSection.PackRun(0, 104, 100) }
                    : new[] { LodSection.PackRun(0, 104, 100) };
                columns.Add((LodSection.ColumnIndex(x, z), runs));
            }
        }
        LodSection ringed = Fixtures.Section(columns.ToArray());
        ringed.Palette.Clear();
        ringed.Palette.Add(new LodPaletteEntry { BlockId = Leaf, Color = 0x336633, TextureSlot = 7 });
        c.True(HighestShade(Mesh(ringed, LodLeafShape.Clusters)) >= 8,
            "a leaf deep in a crown is, and the slot beside the shade still reads back");
        MeshResult mesh = Mesh(ringed, LodLeafShape.Clusters);
        c.Eq(7, LodPackedQuadFormat.TextureSlot(mesh.PackedOpaqueQuads[2]), "the shade leaves the slot alone");
        c.True(HighestShade(mesh) <= LodPackedQuadFormat.MaximumLeafShade, "and fits its four bits");
        c.Eq(0, HighestShade(Mesh(ringed, LodLeafShape.Cubes)), "cubes carry no shade at all");
    }

    static void VineSheets(Check c)
    {
        c.Eq(LodBlockPolicy.CrossedShapeVineNorth, LodBlockPolicy.VineShapeOf("wildvine-section-north"),
            "a vine's code gives the way it faces");
        c.Eq(LodBlockPolicy.CrossedShapeVineWest, LodBlockPolicy.VineShapeOf("wildvine-tropical-end-west"),
            "whatever its other parts");
        c.Eq(LodBlockPolicy.CrossedShapeAsMat, LodBlockPolicy.VineShapeOf("wildvine"),
            "and one with no direction is a flat patch");

        LodSection section = Fixtures.Section(
            (LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(0, 110, 104) }));
        section.Palette.Clear();
        section.Palette.Add(new LodPaletteEntry
        {
            BlockId = Leaf, Color = 0x336633, Flags = LodPaletteEntry.FlagCrossed, TextureSlot = 7,
        });

        MeshResult Build(byte shape, long key = 0) => LodMesher.BuildMesh(new MeshJob
        {
            Key = key,
            Self = SectionSnapshot.Of(section, crossedShapes: _ => shape),
            Neighbors = new SectionSnapshot?[4],
            EmitTextureSlots = true,
        });

        (int X0, int X1, int Z0, int Z1) Span(MeshResult mesh)
        {
            uint geometry = mesh.PackedOpaqueQuads[0];
            return ((int)(geometry & 127u), (int)((geometry >> 7) & 127u),
                (int)((geometry >> 14) & 127u), (int)((geometry >> 21) & 127u));
        }

        MeshResult north = Build(LodBlockPolicy.CrossedShapeVineNorth);
        c.Eq(1, north.PackedOpaqueQuadCount, "a run of vine is one sheet, however long");
        c.Eq((10, 11, 11, 11), Span(north), "a north-facing vine hangs on its cell's south edge");
        c.Eq((10, 11, 10, 10), Span(Build(LodBlockPolicy.CrossedShapeVineSouth)), "south on the north edge");
        c.Eq((10, 10, 10, 11), Span(Build(LodBlockPolicy.CrossedShapeVineEast)), "east on the west edge");
        c.Eq((11, 11, 10, 11), Span(Build(LodBlockPolicy.CrossedShapeVineWest)), "and west on the east edge");
        c.Eq(7, LodPackedQuadFormat.TextureSlot(north.PackedOpaqueQuads[2]), "it wears its own sheet");
        CheckCanopyFlags(c, north, false, "vine");

        c.Eq(0, Planes(Build(LodBlockPolicy.CrossedShapeAsMat)), "switched off it draws no sheet");
        c.Eq(0, Build(LodBlockPolicy.CrossedShapeVineNorth, LodWorld.SectionKey(1, 0, 0)).PackedOpaqueQuadCount,
            "and past level 0 a vine draws nothing");

        LodVisualSettings on = LodVisualSettings.Default;
        c.True(on.VineShapesOn, "vine sheets are on by default");
        c.False((on with { PlantTextures = false }).VineShapesOn, "a sheet needs Plant Textures");
        c.False((on with { PlantDetail = false }).VineShapesOn, "and Plant Detail governs it");
    }

    static Block Named(string path, EnumBlockMaterial material) => new()
    {
        Code = new AssetLocation("game", path),
        BlockMaterial = material,
    };

    static void ForageMarkers(Check c)
    {
        byte marker = (byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed);
        c.Eq(marker, LodBlockPolicy.FlagsFor(Named("mushroom-flyagaric-normal", EnumBlockMaterial.Plant)),
            "a mushroom is a marker");
        c.Eq(marker, LodBlockPolicy.FlagsFor(Named("looseflints-flint-free", EnumBlockMaterial.Stone)),
            "so is loose flint");
        c.Eq(marker, LodBlockPolicy.FlagsFor(Named("looseores-nativecopper-granite-free", EnumBlockMaterial.Ore)),
            "and loose ore");
        c.Eq(LodPaletteEntry.FlagSkip, LodBlockPolicy.FlagsFor(Named("loosestones-granite-free", EnumBlockMaterial.Stone)),
            "loose stones are not drawn at all");
        c.Eq(LodBlockPolicy.CrossedShapeMushroom,
            LodBlockPolicy.CrossedShapeOf(Named("mushroom-flyagaric-normal", EnumBlockMaterial.Plant)),
            "a mushroom stands half a block");
        c.Eq(LodBlockPolicy.CrossedShapeLooseItem,
            LodBlockPolicy.CrossedShapeOf(Named("looseflints-flint-free", EnumBlockMaterial.Stone)),
            "and flint a quarter");

        Block[] registry =
        {
            Named("air", EnumBlockMaterial.Air),
            Named("mushroom-flyagaric-normal", EnumBlockMaterial.Plant),
            Named("looseores-nativecopper-granite-free", EnumBlockMaterial.Ore),
            Named("loosestones-granite-free", EnumBlockMaterial.Stone),
            Named("log-resin-pine-ud", EnumBlockMaterial.Wood),
            Named("log-resinharvested-pine-ud", EnumBlockMaterial.Wood),
        };
        bool[] above = LodBlockPolicy.ReedTable(registry);
        c.True(above[1] && above[2], "capture looks above the rain map for a mushroom and for ore");
        c.False(above[3], "but not for the stones nobody wants drawn");
        bool[] resin = LodBlockPolicy.ResinTable(registry);
        c.True(resin[4], "a log holding resin is marked");
        c.False(resin[5], "a harvested one is not");

        LodSection ground = Fixtures.Section(
            (LodSection.ColumnIndex(10, 12), new[] { LodSection.PackRun(0, 101, 100) }));
        ground.Palette.Clear();
        ground.Palette.Add(new LodPaletteEntry { BlockId = 1, Color = 0x2244AA, Flags = marker });
        MeshResult Build(byte shape) => LodMesher.BuildMesh(new MeshJob
        {
            Key = 0,
            Self = SectionSnapshot.Of(ground, crossedShapes: _ => shape),
            Neighbors = new SectionSnapshot?[4],
        });

        MeshResult mushroom = Build(LodBlockPolicy.CrossedShapeMushroom);
        c.Eq(1, mushroom.PackedOpaqueQuadCount, "a marker is one quad");
        uint geometry = mushroom.PackedOpaqueQuads[0];
        c.True((geometry & 127u) == 10u && ((geometry >> 7) & 127u) == 10u
                && ((geometry >> 14) & 127u) == 12u && ((geometry >> 21) & 127u) == 12u,
            "with no footprint, which is how the vertex stage knows it");
        c.Eq((mushroom.PackedOpaqueQuads[1] >> 16) * 0.25f, 100.5f, "half a block tall from the ground");
        c.Eq(0x2244AAu, mushroom.PackedOpaqueQuads[2] & 0xFFFFFFu, "in the block's own colour");
        c.True((mushroom.PackedOpaqueQuads[2] >> 24) < LodTintRegistry.MaxSlots, "and opaque");
        CheckCanopyFlags(c, mushroom, false, "mushroom marker");
        c.Eq(0, Planes(Build(LodBlockPolicy.CrossedShapeAsMat)), "switched off it is the flat patch");

        LodSection log = Fixtures.Section(
            (LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(0, 103, 100) }));
        log.Palette.Clear();
        log.Palette.Add(new LodPaletteEntry { BlockId = 2, Color = 0x223344 });
        int Markers(bool[]? table, long key = 0)
        {
            MeshResult mesh = LodMesher.BuildMesh(new MeshJob
            {
                Key = key,
                Self = SectionSnapshot.Of(log, resinLogs: table),
                Neighbors = new SectionSnapshot?[4],
            });
            if (table != null && key == 0) CheckCanopyFlags(c, mesh, false, "resin markers");
            return Planes(mesh);
        }
        bool[] logs = { false, false, true };
        c.Eq(3, Markers(logs), "every block of a resin log wears a marker");
        c.Eq(0, Markers(null), "with the switch off the table is not passed, and it is a plain log");
        c.Eq(0, Markers(logs, LodWorld.SectionKey(1, 0, 0)), "and past level 0 there are none");

        c.False((LodVisualSettings.Default with { PlantDetail = false }).ForageMarkersOn,
            "Plant Detail governs the markers");
        c.True((LodVisualSettings.Default with { PlantTextures = false }).ForageMarkersOn,
            "which wear no picture, so need no Plant Textures");
    }

    static void FlowerSheets(Check c)
    {
        Block flower = Named("flower-catmint-free", EnumBlockMaterial.Plant);
        c.Eq((byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed), LodBlockPolicy.FlagsFor(flower),
            "a flower is thin past level 0 and may stand at it");
        c.Eq(LodBlockPolicy.CrossedShapeFlower, LodBlockPolicy.CrossedShapeOf(flower), "as a sheet");
        c.False(LodBlockPolicy.IsFlower(Named("flowerpot-burned", EnumBlockMaterial.Ceramic)), "a flower pot is not one");
        c.Eq(LodBlockPolicy.CrossedShapeTallFlower,
            LodBlockPolicy.CrossedShapeOf(Named("flower-lupine-blue-free", EnumBlockMaterial.Plant)),
            "a lupine stands taller than other flowers");
        c.True(LodBlockPolicy.FlowerStemNames.Contains("plant1astem") && LodBlockPolicy.FlowerPetalNames.Contains("plant1a"),
            "and its pictures have names of their own");

        LodSection ground = Fixtures.Section(
            (LodSection.ColumnIndex(10, 12), new[] { LodSection.PackRun(0, 101, 100) }));
        ground.Palette.Clear();
        ground.Palette.Add(new LodPaletteEntry
        {
            BlockId = 1, Color = 0x2244AA, TextureSlot = 9,
            Flags = (byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed),
        });
        MeshResult Build(byte shape) => LodMesher.BuildMesh(new MeshJob
        {
            Key = 0,
            Self = SectionSnapshot.Of(ground, crossedShapes: _ => shape),
            Neighbors = new SectionSnapshot?[4],
            EmitTextureSlots = true,
        });

        MeshResult sheet = Build(LodBlockPolicy.CrossedShapeFlower);
        c.Eq(1, sheet.PackedOpaqueQuadCount, "one quad, the same as the patch it replaces");
        c.Eq(9, LodPackedQuadFormat.TextureSlot(sheet.PackedOpaqueQuads[2]), "wearing the flower's picture");
        c.Eq(101f, (sheet.PackedOpaqueQuads[1] >> 16) * 0.25f, "a block tall");
        CheckCanopyFlags(c, sheet, false, "flower");
        MeshResult tall = Build(LodBlockPolicy.CrossedShapeTallFlower);
        c.Eq(9, LodPackedQuadFormat.TextureSlot(tall.PackedOpaqueQuads[2]), "a lupine wears its picture the same way");
        c.Eq(101.5f, (tall.PackedOpaqueQuads[1] >> 16) * 0.25f, "a block and a half tall");
        c.Eq(0, Planes(Build(LodBlockPolicy.CrossedShapeAsMat)), "switched off it is the patch again");

        ground.Palette[0] = ground.Palette[0] with { TextureSlot = 0 };
        c.Eq(0, Planes(Build(LodBlockPolicy.CrossedShapeFlower)), "and with no picture to wear, so is it then");
    }

    static void BushSheets(Check c)
    {
        Block[] registry =
        {
            Named("air", EnumBlockMaterial.Air),
            Named("fruitingbush-wild-blackberry-free", EnumBlockMaterial.Plant),
            Named("fruitingbush-wild-blackberry-snow", EnumBlockMaterial.Snow),
        };
        bool[] bushes = LodBlockPolicy.BushTable(registry);
        c.True(bushes[1], "a bush stands as sheets");
        c.False(bushes[2], "and a snowed-over one does not");

        // A bush with a stone pillar beside it, and one at the far corner of the section.
        int last = LodSection.GridSize - 1;
        LodSection section = Fixtures.Section(
            (LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(0, 101, 100) }),
            (LodSection.ColumnIndex(11, 10), new[] { LodSection.PackRun(1, 104, 100) }),
            (LodSection.ColumnIndex(last, last), new[] { LodSection.PackRun(0, 101, 100) }));
        section.Palette.Clear();
        section.Palette.Add(new LodPaletteEntry { BlockId = 1, Color = 0x336633, TextureSlot = 7 });
        section.Palette.Add(new LodPaletteEntry { BlockId = Stone, Color = 0x777777 });
        bool[] table = { false, true, false };

        MeshResult Build(bool[]? sheets) => LodMesher.BuildMesh(new MeshJob
        {
            Key = 0,
            Self = SectionSnapshot.Of(section, crossedShapes: _ => LodBlockPolicy.CrossedShapeByFlags,
                bushSheets: sheets),
            Neighbors = new SectionSnapshot?[4],
            EmitTextureSlots = true,
        });

        MeshResult sheets = Build(table);
        c.Eq(3 * 2, Planes(sheets), "two crossing planes and one lying through them, for each bush");
        CheckCanopyFlags(c, sheets, true, "berry bush");
        c.Eq(0, Planes(Build(null)), "and with the switch off, a block");

        int widest = 0;
        for (int q = 0; q < sheets.PackedOpaqueQuadCount; q++)
        {
            if (LodPackedQuadFormat.FaceOf(sheets.PackedOpaqueQuads, q) < LodPackedFace.DiagonalRising) continue;
            uint geometry = sheets.PackedOpaqueQuads[q * LodPackedQuadFormat.WordsPerQuad];
            widest = Math.Max(widest, (int)((geometry >> 7) & 127u) - (int)(geometry & 127u));
            c.True(((geometry >> 7) & 127u) <= LodSection.GridSize, "and stays inside its section");
        }
        c.Eq(2, widest, "two blocks across, as the game draws it");
        float tallest = 0f;
        for (int q = 0; q < sheets.PackedOpaqueQuadCount; q++)
        {
            if (LodPackedQuadFormat.FaceOf(sheets.PackedOpaqueQuads, q) < LodPackedFace.DiagonalRising) continue;
            tallest = Math.Max(tallest, (sheets.PackedOpaqueQuads[q * LodPackedQuadFormat.WordsPerQuad + 1] >> 16) * 0.25f);
        }
        c.Eq(101.25f, tallest, "and a block and a quarter tall from the ground, not floating at two");
        c.Eq(7, LodPackedQuadFormat.TextureSlot(sheets.PackedOpaqueQuads[2]), "in its own picture");

        section.Palette[0] = section.Palette[0] with { TextureSlot = 0 };
        c.Eq(0, Planes(Build(table)), "with no picture to wear it stays a block");

        LodVisualSettings on = LodVisualSettings.Default;
        c.True(on.BushSheetsOn, "bush sheets are on by default");
        c.False((on with { PlantTextures = false }).BushSheetsOn, "a sheet needs Plant Textures");
        c.False((on with { BushTextures = false }).BushSheetsOn, "and has its own switch");
    }

    static void MaxPreset(Check c)
    {
        LodVisualSettings max = LodVisualSettings.Max;
        c.True(max.PlantTexturesOn && max.ReedShapesOn && max.CropShapesOn && max.BushTexturesOn
                && max.VineShapesOn && max.ForageMarkersOn && max.FruitTreeColorsOn && max.FlowerSheetsOn,
            "Max has every plant feature");
        c.True(max.FarBiomeColours, "and the far biome colors");
        c.Eq(LodLeafShape.ClustersWithTops, max.LeafShapeOn, "and the chosen leaf shape");
        c.Eq("Max", max.PresetName, "it names itself (owner, 2026-11-03: Ultra renamed Max)");
        c.Eq("max", LodPreset.Max.Code, "and .dlset preset max chooses it");
        c.Eq(LodAutoThresholds.MinTargetPixels, LodPreset.Max.TargetPixels, "at the finest detail target");
        c.Eq(LodPreset.Max, LodPreset.All[^1], "above Quality in the list");
        c.True(LodPreset.FirstRun.SequenceEqual(LodPreset.All),
            "and the preset prompt offers all four, Max included (owner, 2026-11-03)");

        // Owner, 2026-11-03: the presets after the per-preset benchmark. Far biome colour, flowers
        // and Cache 8,192 measured essentially free, so Balanced and up have them; Performance keeps
        // every free switch and gives up only what costs.
        LodVisualSettings performance = LodVisualSettings.Performance;
        c.True(performance.LeafSeasonColours && performance.HalfBlockTerrain && performance.WaterEffects
                && performance.PlantTexturesOn && performance.DistantLights,
            "Performance keeps the free switches");
        c.True(!performance.BlendPipeline && !performance.ClimateTint && !performance.DistantAntiAliasing
                && performance.LeafShapeOn == LodLeafShape.Cubes,
            "and gives up seam blending, biome colour, anti-aliasing and leaf shapes");
        c.Eq(8192, LodPreset.Performance.FarseerReach, "Farseer reaches 8,192 on Performance too");
        c.True(LodVisualSettings.Balanced.BlendPipeline && LodVisualSettings.Balanced.FarBiomeColours
                && LodPreset.Balanced.DrawDistance == 8192,
            "Balanced has seam blending, far biome colour and Cache 8,192");
        c.True(LodVisualSettings.Quality.FarBiomeColours && LodVisualSettings.Quality.FlowerSheetsOn,
            "Quality has far biome colour and flowers");

        // Quality alone carries level 0 out to 1 px; the rest follow their detail target.
        c.Eq(LodVisualSettings.QualityLevel0Pixels, LodVisualSettings.Quality.Level0Pixels, "Quality's level 0 is 1 px");
        c.True(LodVisualSettings.Performance.Level0Pixels == LodVisualSettings.Level0FollowsTarget
                && LodVisualSettings.Balanced.Level0Pixels == LodVisualSettings.Level0FollowsTarget
                && LodVisualSettings.Max.Level0Pixels == LodVisualSettings.Level0FollowsTarget,
            "the other presets leave level 0 on the target");
        c.Eq(LodVisualSettings.Level0FollowsTarget, new VintageHorizonsConfig().Level0Pixels,
            "a config file without the key keeps level 0 on the target, so nobody's distances move");

        // Seam band reach (owner, 2026-11-02): all of level 0 on Max, 66% on Quality, 33% on Balanced.
        c.Eq(1f, LodVisualSettings.Max.BandReach, "Max's band reaches the end of level 0");
        c.Eq(0.66f, LodVisualSettings.Quality.BandReach, "Quality's two thirds of it");
        c.Eq(0.33f, LodVisualSettings.Balanced.BandReach, "Balanced's a third");
        c.Eq(LodVisualSettings.QualityBandReach, new VintageHorizonsConfig().BandReach,
            "a config file without the key loads as Quality's reach");
        c.Eq(935f - 256f, LodTerrainRenderer.BandWidthFor(1f, 935, 256, 0),
            "full reach is level 0 beyond vanilla's edge");
        c.True(Math.Abs(LodTerrainRenderer.BandWidthFor(0.66f, 935, 256, 0) - 0.66f * 679f) < 0.01f,
            "a share of it is that share");
        c.Eq(8f, LodTerrainRenderer.BandWidthFor(1f, 200, 256, 0),
            "level 0 inside vanilla's edge leaves one cell, never a negative band");
        c.Eq((LodTerrainRenderer.BandMaxCapacityCells / 4 - 1) * 8f - 40f,
            LodTerrainRenderer.BandWidthFor(1f, 4000, 32, 40),
            "and no reach outruns the seam field, where the ramp would be cut to a hard line");
        string taa = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons/src/Render/LodTerrainRenderer.Taa.cs"));
        c.True(taa.Contains("lodTargetPixels, (int)Math.Ceiling(view + LodSection.SectionBlocks), level0Pixels)[0]"),
            "level 0 is measured before the band stretches it, so the two cannot feed each other");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons/src/Render/LodTerrainRenderer.cs"));
        c.True(renderer.Contains("public float BandSpeckle { get; set; } = 0f;"),
            "speckle is off by default (owner, 2026-11-22)");
    }

    static void GrassUnderTrees(Check c)
    {
        var grass = new Block
        {
            Code = new AssetLocation("game", "tallgrass-medium-free"),
            BlockMaterial = EnumBlockMaterial.Plant,
        };
        c.True((LodBlockPolicy.FlagsFor(grass) & LodPaletteEntry.FlagThin) != 0,
            "tall grass under a tree lies flat instead of standing as a cube");
    }

    static int HighestShade(MeshResult mesh)
    {
        int highest = 0;
        for (int q = 0; q < mesh.PackedOpaqueQuadCount; q++)
        {
            if (LodPackedQuadFormat.IsTextured(mesh.PackedOpaqueQuads[q * LodPackedQuadFormat.WordsPerQuad]))
            {
                highest = Math.Max(highest, LodPackedQuadFormat.LeafShade(
                    mesh.PackedOpaqueQuads[q * LodPackedQuadFormat.WordsPerQuad + 2]));
            }
        }
        return highest;
    }

    static void FruitWoodInTheCanopy(Check c)
    {
        // A trunk from 100 to 110, with foliage either side of it from 106 up.
        LodSection tree = Fixtures.Section(
            (LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(1, 110, 100) }),
            (LodSection.ColumnIndex(9, 10), new[] { LodSection.PackRun(0, 110, 106) }),
            (LodSection.ColumnIndex(11, 10), new[] { LodSection.PackRun(0, 110, 106) }));
        tree.Palette.Clear();
        tree.Palette.Add(new LodPaletteEntry { BlockId = Leaf, Color = 0x336633, TextureSlot = 7 });
        tree.Palette.Add(new LodPaletteEntry { BlockId = Stone, Color = 0x222211 });
        bool[] wood = { false, false, true };

        float Top(LodLeafShape shape, bool[]? table)
        {
            MeshResult mesh = LodMesher.BuildMesh(new MeshJob
            {
                Key = 0,
                Self = SectionSnapshot.Of(tree, crossedShapes: _ => LodBlockPolicy.CrossedShapeByFlags,
                    leafPlanes: shape == LodLeafShape.Cubes ? null : Leaves, canopyWood: table),
                Neighbors = new SectionSnapshot?[4],
                EmitTextureSlots = true,
                LeafShape = shape,
            });
            float top = 0f;
            for (int q = 0; q < mesh.PackedOpaqueQuadCount; q++)
            {
                if (LodPackedQuadFormat.FaceOf(mesh.PackedOpaqueQuads, q) >= LodPackedFace.DiagonalRising) continue;
                top = Math.Max(top, (mesh.PackedOpaqueQuads[q * LodPackedQuadFormat.WordsPerQuad + 1] >> 16) * 0.25f);
            }
            return top;
        }

        c.Eq(110f, Top(LodLeafShape.Planes, null), "without the table a trunk stands to its full height");
        c.Eq(106f, Top(LodLeafShape.Planes, wood), "with it, the wood stops where the foliage starts");
        c.Eq(110f, Top(LodLeafShape.Cubes, wood), "and cubes of leaves hide the trunk as they always did");

        // Foliage down to the foot of the trunk trims all of it away. The ground beneath it must
        // keep its top, or the column is a hole to the sky and costs its 32-block cell Farseer's
        // handoff, which reads as seam fog in open country.
        LodSection low = Fixtures.Section(
            (LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(1, 105, 100), LodSection.PackRun(2, 100, 90) }),
            (LodSection.ColumnIndex(9, 10), new[] { LodSection.PackRun(0, 105, 100) }));
        low.Palette.Clear();
        low.Palette.Add(new LodPaletteEntry { BlockId = Leaf, Color = 0x336633, TextureSlot = 7 });
        low.Palette.Add(new LodPaletteEntry { BlockId = Stone, Color = 0x222211 });
        low.Palette.Add(new LodPaletteEntry { BlockId = 3, Color = 0x446622 });
        MeshResult trimmed = LodMesher.BuildMesh(new MeshJob
        {
            Key = 0,
            Self = SectionSnapshot.Of(low, crossedShapes: _ => LodBlockPolicy.CrossedShapeByFlags,
                leafPlanes: Leaves, canopyWood: wood),
            Neighbors = new SectionSnapshot?[4],
            EmitTextureSlots = true,
            LeafShape = LodLeafShape.Planes,
        });
        bool groundKeepsItsTop = Enumerable.Range(0, trimmed.PackedOpaqueQuadCount).Any(q =>
            LodPackedQuadFormat.FaceOf(trimmed.PackedOpaqueQuads, q) == LodPackedFace.Top
            && (trimmed.PackedOpaqueQuads[q * LodPackedQuadFormat.WordsPerQuad + 1] & 0xFFFFu) * 0.25f == 100f);
        c.True(groundKeepsItsTop, "the ground under a trunk trimmed away keeps its top");

        // One trunk as two touching runs - its stem and branch blocks, or wood with and without a
        // species - with foliage beside it at 104 only. The cut-off belongs to the stack: the upper
        // run must not stand up again at 106 (Sol, review of 0.5.4-dev.34).
        LodSection split = Fixtures.Section(
            (LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(2, 110, 106), LodSection.PackRun(1, 106, 100) }),
            (LodSection.ColumnIndex(9, 10), new[] { LodSection.PackRun(0, 105, 104) }));
        split.Palette.Clear();
        split.Palette.Add(new LodPaletteEntry { BlockId = Leaf, Color = 0x336633, TextureSlot = 7 });
        split.Palette.Add(new LodPaletteEntry { BlockId = Stone, Color = 0x222211 });
        split.Palette.Add(new LodPaletteEntry { BlockId = Stone, Color = 0x331100, Variant = "cherry:plain" });
        MeshResult splitMesh = LodMesher.BuildMesh(new MeshJob
        {
            Key = 0,
            Self = SectionSnapshot.Of(split, crossedShapes: _ => LodBlockPolicy.CrossedShapeByFlags,
                leafPlanes: Leaves, canopyWood: wood),
            Neighbors = new SectionSnapshot?[4],
            EmitTextureSlots = true,
            LeafShape = LodLeafShape.Planes,
        });
        float splitTop = 0f;
        for (int q = 0; q < splitMesh.PackedOpaqueQuadCount; q++)
        {
            if (LodPackedQuadFormat.FaceOf(splitMesh.PackedOpaqueQuads, q) >= LodPackedFace.DiagonalRising) continue;
            splitTop = Math.Max(splitTop, (splitMesh.PackedOpaqueQuads[q * LodPackedQuadFormat.WordsPerQuad + 1] >> 16) * 0.25f);
        }
        c.Eq(104f, splitTop, "a trunk in two touching runs stops at its foliage, and the upper run stays trimmed");

        // A damaged blob can hold a run of no height inside the trunk. The walk down must end
        // there, not find it again for ever (Sol, round 2 of the dev.34 review).
        LodSection damaged = Fixtures.Section(
            (LodSection.ColumnIndex(10, 10), new[]
            {
                LodSection.PackRun(2, 110, 106), LodSection.PackRun(1, 106, 106), LodSection.PackRun(1, 106, 100),
            }),
            (LodSection.ColumnIndex(9, 10), new[] { LodSection.PackRun(0, 105, 104) }));
        damaged.Palette.Clear();
        damaged.Palette.AddRange(split.Palette);
        var build = System.Threading.Tasks.Task.Run(() => LodMesher.BuildMesh(new MeshJob
        {
            Key = 0,
            Self = SectionSnapshot.Of(damaged, crossedShapes: _ => LodBlockPolicy.CrossedShapeByFlags,
                leafPlanes: Leaves, canopyWood: wood),
            Neighbors = new SectionSnapshot?[4],
            EmitTextureSlots = true,
            LeafShape = LodLeafShape.Planes,
        }));
        c.True(build.Wait(TimeSpan.FromSeconds(10)), "a trunk holding a run of no height still meshes");
    }

    static void SwitchedOffPlants(Check c)
    {
        LodSection section = Fixtures.Section(
            (LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(0, 101, 100) }));
        section.Palette.Clear();
        section.Palette.Add(new LodPaletteEntry
        {
            BlockId = Leaf, Color = 0x336633, Flags = LodPaletteEntry.FlagCrossed,
        });

        MeshResult Build(byte shape) => LodMesher.BuildMesh(new MeshJob
        {
            Key = 0,
            Self = SectionSnapshot.Of(section, crossedShapes: _ => shape),
            Neighbors = new SectionSnapshot?[4],
        });

        c.Eq(2, Planes(Build(LodBlockPolicy.CrossedQuartersPerBlock)), "a crop stands on two planes");
        MeshResult mat = Build(LodBlockPolicy.CrossedShapeAsMat);
        c.Eq(0, Planes(mat), "switched off it draws none");
        c.Eq(1, mat.PackedOpaqueQuadCount, "only the one flat patch coarser levels draw");
    }

    static void VariantsInThePalette(Check c)
    {
        var section = new LodSection();
        int cherry = section.FindOrAddPaletteEntry(5, 1, 0, variant: "cherry:plain");
        int pear = section.FindOrAddPaletteEntry(5, 2, 0, variant: "pear:plain");
        int plain = section.FindOrAddPaletteEntry(5, 3, 0);
        c.True(cherry != pear && pear != plain, "one block id holds a palette entry per variant");
        c.Eq(cherry, section.FindOrAddPaletteEntry(5, 9, 0, variant: "cherry:plain"),
            "and finds each again");

        var other = new LodSection();
        other.ReplaceColumns(ColumnWith(LodSection.PackRun(
            other.FindOrAddPaletteEntry(5, 1, 0, variant: "cherry:ripe"), 104, 100)), out _);
        section.MergeFrom(other, LodMergeMode.FillMissing);
        c.True(section.Palette.Any(e => e.Variant == "cherry:ripe"), "a merge keeps a variant");
    }

    static ulong[]?[] ColumnWith(ulong run)
    {
        var batch = new ulong[]?[LodSection.GridSize * LodSection.GridSize];
        batch[0] = new[] { run };
        return batch;
    }

    static void VariantsInStorage(Check c)
    {
        var section = new LodSection();
        section.FindOrAddPaletteEntry(0, 11, 0);
        int cherry = section.FindOrAddPaletteEntry(0, 22, 0, variant: "cherry:flowering");
        section.ReplaceColumns(ColumnWith(LodSection.PackRun(cherry, 104, 100)), out _);

        LodSaveSnapshot snapshot = Fixtures.Snapshot(section);
        snapshot.PaletteVariants = new[] { null, "cherry:flowering" };
        byte[] blob = LodStore.Serialize(snapshot);
        LodSection? back = new LodStore(null!).DeserializeForeign(blob, null);
        c.Eq("cherry:flowering", back?.Palette[cherry].Variant, "a variant survives a save");
        c.Eq(null, back?.Palette[0].Variant, "and the entry beside it has none");

        snapshot.PaletteVariants = Array.Empty<string?>();
        byte[] without = LodStore.Serialize(snapshot);
        c.True(new LodStore(null!).DeserializeForeign(without, null) != null,
            "a section with no fruit tree reads back");

        // A row from before variants ends after its snow tails: this format-4 row, less its two-byte count.
        byte[] withoutV4 = LodStore.SerializeV4(snapshot);
        LodSection? older = new LodStore(null!).DeserializeForeign(WithoutLastTwoBytes(withoutV4), null);
        c.True(older != null && older.Palette.All(e => e.Variant == null),
            "a row written before variants reads back as a section with none");

        snapshot.PaletteVariants = new string?[] { null, new string('x', LodStore.MaxVariantBytes + 1) };
        c.True(new LodStore(null!).DeserializeForeign(LodStore.Serialize(snapshot), null) == null,
            "a variant longer than any real one refuses the blob");
    }

    static byte[] WithoutLastTwoBytes(byte[] blob)
    {
        using var inflated = new MemoryStream();
        using (var input = new MemoryStream(blob, 1, blob.Length - 1))
        using (var inflate = new DeflateStream(input, CompressionMode.Decompress))
            inflate.CopyTo(inflated);

        using var output = new MemoryStream();
        output.WriteByte(blob[0]);
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(inflated.GetBuffer(), 0, (int)inflated.Length - 2);
        return output.ToArray();
    }

    static void FruitTreeParts(Check c)
    {
        var leaf = (100f, 100f, 100f);
        var blossom = (240f, 200f, 220f);
        var fruit = (200f, 40f, 40f);
        var bark = (60f, 50f, 40f);
        List<LodModelParts.Part> Parts(EnumFoliageState state) =>
            LodFruitTrees.PartsOf(state, leaf, blossom, fruit, bark).ToList();

        c.True(Parts(EnumFoliageState.Plain).All(part => part.Tinted), "a tree in leaf takes the whole tint");
        c.False(Parts(EnumFoliageState.Flowering).Any(part => part.Tinted),
            "a tree in blossom shows no leaves, so nothing on it does");
        var evergreenBloom = LodFruitTrees.PartsOf(EnumFoliageState.Flowering, leaf, blossom, fruit, bark, 0.3f).ToList();
        c.True(evergreenBloom.Count == 2 && evergreenBloom[0].Tinted && Math.Abs(evergreenBloom[0].Weight - 0.7f) < 1e-5f
                && !evergreenBloom[1].Tinted && Math.Abs(evergreenBloom[1].Weight - 0.3f) < 1e-5f,
            "an evergreen in bloom keeps its tinted leaves, its blossoms taking the share their picture covers");
        c.True(LodFruitTrees.PartsOf(EnumFoliageState.Ripe, leaf, blossom, fruit, bark, 0.3f)
                .SequenceEqual(Parts(EnumFoliageState.Ripe)),
            "and outside bloom an evergreen is drawn as any tree");
        c.False(Parts(EnumFoliageState.DormantNoLeaves).Any(part => part.Tinted)
                || Parts(EnumFoliageState.Dead).Any(part => part.Tinted),
            "nor does a bare or dead one");
        c.True(LodModelParts.TryCompose(Parts(EnumFoliageState.Ripe), out float r, out _, out float b,
                out LodUntintedShare share) && r > b && share.R > 0f,
            "ripe fruit reddens a tree, and the tint leaves the fruit alone");

        c.True(LodFruitTrees.TryParse(LodFruitTrees.VariantOf("pinkapple", EnumFoliageState.Flowering),
                out string type, out EnumFoliageState state)
                && type == "pinkapple" && state == EnumFoliageState.Flowering,
            "a variant reads back as what it was made from");
        c.False(LodFruitTrees.TryParse("nonsense", out _, out _)
                || LodFruitTrees.TryParse("cherry:sideways", out _, out _),
            "and one this build cannot read is refused");
        c.True(ReferenceEquals(LodFruitTrees.VariantOf("pear", EnumFoliageState.Ripe),
                LodFruitTrees.VariantOf("pear", EnumFoliageState.Ripe)),
            "one tree's blocks share one string, which is how capture compares them");

        // A trunk names its species and only whether it is dead (0.5.4-dev.34): bark does not follow
        // the season, so one tree's wood stays one run whatever its leaves do.
        c.True(ReferenceEquals(LodFruitTrees.WoodVariantOf("cherry", EnumFoliageState.Flowering),
                LodFruitTrees.VariantOf("cherry", EnumFoliageState.Plain))
                && ReferenceEquals(LodFruitTrees.WoodVariantOf("cherry", EnumFoliageState.Ripe),
                    LodFruitTrees.WoodVariantOf("cherry", EnumFoliageState.DormantNoLeaves)),
            "a living trunk is plain in every season");
        c.True(LodFruitTrees.TryParse(LodFruitTrees.WoodVariantOf("pear", EnumFoliageState.Dead),
                out string deadType, out EnumFoliageState deadState)
                && deadType == "pear" && deadState == EnumFoliageState.Dead,
            "and a dead one says so");

        // Its axis (0.5.4-dev.37) picks the box level 0 draws; the look is the same without it.
        string barX = LodFruitTrees.WoodVariantOf("cherry", EnumFoliageState.Ripe, 'x');
        c.Eq("cherry:plain:x", barX, "a branch growing along X names its axis after its species and state");
        c.True(ReferenceEquals(barX, LodFruitTrees.WoodVariantOf("cherry", EnumFoliageState.Plain, 'x')),
            "one string for every block of that branch");
        c.True(ReferenceEquals(LodFruitTrees.WoodVariantOf("cherry", EnumFoliageState.Plain, '\0'),
                LodFruitTrees.WoodVariantOf("cherry", EnumFoliageState.Plain)),
            "a part with no axis keeps the variant it always had");
        c.True(LodFruitTrees.AxisOf(barX) == 'x' && LodFruitTrees.AxisOf("cherry:plain") == '\0'
                && LodFruitTrees.AxisOf(null) == '\0' && LodFruitTrees.AxisOf("cherry:flowering") == '\0',
            "the axis reads back, and a variant without one has none");
        c.True(LodFruitTrees.AxisOf("wet:example:x") == '\0' && LodFruitTrees.AxisOf("wet:plain:x") == '\0'
                && LodFruitTrees.AxisOf("cherry:ripe:x") == '\0'
                && LodFruitTrees.AxisOf("a:b:plain:x") == '\0' && LodFruitTrees.AxisOf("pear:dead:z") == 'z',
            "only a fruit tree's wood variant carries an axis: a liquid code ending in :x is no axis");
        c.True(LodFruitTrees.LookKey(barX) == "cherry:plain"
                && LodFruitTrees.LookKey("cherry:dead:z") == "cherry:dead"
                && LodFruitTrees.LookKey("cherry:ripe") == "cherry:ripe",
            "the look is keyed without the axis");
        c.True(LodFruitTrees.TryParse("pear:dead:y", out string axisType, out EnumFoliageState axisState)
                && axisType == "pear" && axisState == EnumFoliageState.Dead,
            "a variant with an axis still reads as its species and state");
        c.True(LodFruitTrees.WoodAxisOf(EnumTreePartType.Stem, BlockFacing.UP) == 'y'
                && LodFruitTrees.WoodAxisOf(EnumTreePartType.Branch, BlockFacing.UP) == 'y'
                && LodFruitTrees.WoodAxisOf(EnumTreePartType.Branch, BlockFacing.EAST) == 'x'
                && LodFruitTrees.WoodAxisOf(EnumTreePartType.Branch, BlockFacing.WEST) == 'x'
                && LodFruitTrees.WoodAxisOf(EnumTreePartType.Branch, BlockFacing.NORTH) == 'z'
                && LodFruitTrees.WoodAxisOf(EnumTreePartType.Branch, BlockFacing.SOUTH) == 'z'
                && LodFruitTrees.WoodAxisOf(EnumTreePartType.Cutting, BlockFacing.UP) == '\0'
                && LodFruitTrees.WoodAxisOf(EnumTreePartType.Leaves, BlockFacing.UP) == '\0',
            "the axis is vanilla's shape: a stem or upright branch a pole, a sideways branch along its growth");

        // Vanilla 1.22.7's twelve bark.png means: the unknown trunk's colour is their plain mean.
        (float, float, float)[] barks =
        {
            (128f, 115f, 67f), (84f, 72f, 62f), (120f, 114f, 91f), (84f, 72f, 62f), (128f, 115f, 67f),
            (110f, 95f, 74f), (88f, 79f, 63f), (88f, 80f, 72f), (58f, 27f, 4f), (120f, 114f, 91f),
            (58f, 27f, 4f), (58f, 27f, 4f),
        };
        var mean = LodFruitTrees.MeanBark(barks);
        c.True(mean is { } m && Math.Abs(m.R - 93.7f) < 0.1f && Math.Abs(m.G - 78.1f) < 0.1f
                && Math.Abs(m.B - 55.1f) < 0.1f,
            "the unknown trunk is every species' bark averaged, about 94, 78, 55");
        c.True(LodFruitTrees.MeanBark(Array.Empty<(float, float, float)>()) == null,
            "and with no bark to average there is no answer");

        string look = Source("VintageHorizonsModSystem.cs");
        c.True(look.Contains("flowering && !evergreen && bloom != null", StringComparison.Ordinal)
                && look.Contains("sheet = props.GetOrLoadTexture(capi, BlossomSheet);", StringComparison.Ordinal)
                && look.Contains("evergreen ? bloom?.Coverage ?? 0f : null", StringComparison.Ordinal),
            "a deciduous tree in bloom is cut from its blossom picture, and an evergreen's bloom is a share of its leaves");
        string reserved = Source("Render", "LodDenseLeafAssets.cs");
        c.True(reserved.Contains("\"/largeblossom.png\"", StringComparison.Ordinal)
                && reserved.Contains(".Concat(fruitPictures))", StringComparison.Ordinal),
            "the blossom pictures are reserved before the atlas is built, with the barks");

        string trees = Source("Lod", "LodFruitTrees.cs");
        c.True(trees.Contains("entity is not BlockEntityFruitTreePart part", StringComparison.Ordinal)
                && trees.Contains("PartVariantOf(foliage, part.TreeType, part.FoliageState, part.PartType, part.GrowthDir)",
                    StringComparison.Ordinal)
                && trees.Contains("WoodVariantOf(treeType, state, WoodAxisOf(partType, growthDir))", StringComparison.Ordinal),
            "capture records a species on the wood as well as the leaves, and the axis the game draws it along");
    }

    /// <summary>
    /// A bare or dead crown is recorded as air (0.5.4-dev.35), end to end through Collect and the
    /// capture worker over proxy chunks. Columns along x at z 0, stone to y 100 under each:
    /// 0, a living trunk to 103 under a bare crown to 105; 1, a bare crown beside it, 102 to 105;
    /// 2, a ripe crown there instead; 3, foliage whose entity holds no species yet; 4, a dead
    /// crown; 5, a dead trunk under a dead crown; 6, a bare crown with water spread into its
    /// cells, and 7, a ripe one (Sol, review of dev.35: the water read there must keep its cell).
    /// </summary>
    static void BareCrownsCaptureAsTwigs(Check c)
    {
        const int Wood = 20, Crown = 21, Water = 22;
        static int BlockAt(int lx, int y, int lz)
        {
            if (lz != 0 || y < 1 || lx > 7) return 0;
            if (y <= 100) return Stone;
            return lx switch
            {
                0 or 5 => y <= 103 ? Wood : y <= 105 ? Crown : 0,
                _ => y >= 102 && y <= 105 ? Crown : 0,
            };
        }
        static int FluidAt(int lx, int y, int lz) =>
            lz == 0 && lx is 6 or 7 && y >= 101 && y <= 105 ? Water : 0;

        var entities = new Dictionary<BlockPos, BlockEntity>();
        void Part(BlockEntityFruitTreePart part, int x, int yFrom, int yTo, string type, EnumFoliageState state,
            BlockFacing? growth = null)
        {
            for (int y = yFrom; y <= yTo; y++)
            {
                BlockEntityFruitTreePart one = part is BlockEntityFruitTreeBranch
                    ? new BlockEntityFruitTreeBranch() : new BlockEntityFruitTreeFoliage();
                one.Pos = new BlockPos(x, y, 0);
                one.TreeType = type;
                one.FoliageState = state;
                if (growth != null) one.GrowthDir = growth;
                entities[one.Pos] = one;
            }
        }
        var branch = new BlockEntityFruitTreeBranch();
        var foliage = new BlockEntityFruitTreeFoliage();
        Part(branch, 0, 101, 103, "cherry", EnumFoliageState.DormantNoLeaves);
        Part(foliage, 0, 104, 105, "cherry", EnumFoliageState.DormantNoLeaves);
        Part(foliage, 1, 102, 105, "cherry", EnumFoliageState.DormantNoLeaves);
        Part(foliage, 2, 102, 105, "cherry", EnumFoliageState.Ripe);
        Part(foliage, 3, 102, 105, "", EnumFoliageState.DormantNoLeaves);
        Part(foliage, 4, 102, 105, "pear", EnumFoliageState.Dead, BlockFacing.WEST);
        Part(branch, 5, 101, 103, "pear", EnumFoliageState.Dead);
        Part(foliage, 5, 104, 105, "pear", EnumFoliageState.Dead);
        Part(foliage, 6, 102, 105, "cherry", EnumFoliageState.DormantNoLeaves);
        Part(foliage, 7, 102, 105, "cherry", EnumFoliageState.Ripe);

        var chunks = new IWorldChunk?[4];
        for (int cy = 0; cy < chunks.Length; cy++)
            chunks[cy] = ChiselStandInChecks.ProxyChunk.Create(cy, BlockAt, entities, FluidAt);

        var found = LodFruitTrees.Collect(chunks, 0, 0);
        c.True(found != null && found.TryGetValue(LodChiselStandIn.IndexOf(1, 103, 0), out var bare)
                && bare == (Crown, "twigs:u:cherry")
                && found[LodChiselStandIn.IndexOf(6, 103, 0)] == (Crown, "twigs:u:cherry")
                && found[LodChiselStandIn.IndexOf(4, 103, 0)] == (Crown, "twigs:w")
                && !found.ContainsKey(LodChiselStandIn.IndexOf(3, 103, 0)),
            "a bare or dead crown is collected as its twigs, by the way it grows and by its solid layer even "
            + "under water; a bare one names its species so the season can leaf it out, a dead one does not; "
            + "foliage with no species is left out");

        var rain = new ushort[32 * 32];
        for (int lx = 0; lx <= 7; lx++) rain[lx] = 105;
        CaptureResult? got = LodWorker.Capture(new CaptureJob
        {
            Epoch = 1,
            SnowStateObserved = true,
            Chunks = chunks,
            RainMap = rain,
            Foliage = found,
        });
        c.True(got != null, "the proxy columns capture");
        if (got == null) return;

        ulong[] RunsAt(int lx) => got.RunsByColumn[LodSection.ColumnIndex(lx, 0)] ?? Array.Empty<ulong>();
        string? VariantAt(int lx, int yTop) => got.RunVariants != null
            && got.RunVariants.TryGetValue(LodChiselStandIn.RunKey(LodSection.ColumnIndex(lx, 0), yTop), out string? v)
                ? v : null;

        c.True(RunsAt(0).SequenceEqual(new[] { LodSection.PackRun(Crown, 106, 104), LodSection.PackRun(Wood, 104, 101),
                    LodSection.PackRun(Stone, 101, 1) })
                && VariantAt(0, 106) == "twigs:u:cherry" && VariantAt(0, 104) == "cherry:plain",
            "over the trunk a bare crown is its twigs, and the trunk still wears its species");
        c.True(RunsAt(1).SequenceEqual(new[] { LodSection.PackRun(Crown, 106, 102), LodSection.PackRun(Stone, 101, 1) })
                && VariantAt(1, 106) == "twigs:u:cherry",
            "a bare crown beside the trunk is twigs over the ground");
        c.True(RunsAt(2).SequenceEqual(new[] { LodSection.PackRun(Crown, 106, 102), LodSection.PackRun(Stone, 101, 1) })
                && VariantAt(2, 106) == "cherry:ripe",
            "a ripe crown is kept, with its state");
        c.True(RunsAt(3).SequenceEqual(new[] { LodSection.PackRun(Crown, 106, 102), LodSection.PackRun(Stone, 101, 1) })
                && VariantAt(3, 106) == null,
            "foliage the game has not given a species keeps the block's own look");
        c.True(RunsAt(4).SequenceEqual(new[] { LodSection.PackRun(Crown, 106, 102), LodSection.PackRun(Stone, 101, 1) })
                && VariantAt(4, 106) == "twigs:w",
            "a dead crown is its twigs too, growing the way it grows, with no species");
        c.True(RunsAt(5).SequenceEqual(new[] { LodSection.PackRun(Crown, 106, 104), LodSection.PackRun(Wood, 104, 101),
                    LodSection.PackRun(Stone, 101, 1) })
                && VariantAt(5, 104) == "pear:dead",
            "and a dead trunk under it stays, as dead wood");
        c.True(RunsAt(6).SequenceEqual(new[] { LodSection.PackRun(Water, 106, 101), LodSection.PackRun(Stone, 101, 1) })
                && VariantAt(6, 106) == null,
            "water spread into a bare crown keeps its cells");
        c.True(RunsAt(7).SequenceEqual(new[] { LodSection.PackRun(Water, 106, 101), LodSection.PackRun(Stone, 101, 1) })
                && VariantAt(7, 106) == null,
            "and water in a ripe crown keeps them as plain water, with no fruit tree's variant");
    }

    static void Wiring(Check c)
    {
        string dialog = Source("Gui", "VintageHorizonsConfigDialog.cs");
        foreach (string row in new[] { "plant-detail", "fruit-tree-colors", "crop-shapes", "reed-shapes", "vine-shapes", "forage-markers", "flower-sheets",
            "plant-textures", "bush-textures", "leaf-shape" })
        {
            c.True(dialog.Contains($"\"{row}\"", StringComparison.Ordinal), $"the Plants tab has {row}");
        }

        string mod = Source("VintageHorizonsModSystem.cs");
        foreach (string name in new[] { "PlantDetail", "ReedShapes", "VineShapes", "ForageMarkers", "FlowerSheets", "CropShapes", "BushTextures",
            "FruitTreeColors", "LeafShape" })
        {
            c.True(mod.Contains($"config.{name} = v.{name};", StringComparison.Ordinal)
                    && mod.Contains($"{name}: config.{name}", StringComparison.Ordinal),
                $"{name} reaches the config file and comes back out of it");
        }
        // Save reads the plant switches back out of the config, so with a renderer present they
        // have to be written first or the window reopens on the old value and saves it again.
        int apply = mod.IndexOf("void ApplyGuiConfig(", StringComparison.Ordinal);
        int writes = mod.IndexOf("WriteVisualSettings(visuals);", apply, StringComparison.Ordinal);
        int rendererBranch = mod.IndexOf("if (renderer != null)", apply, StringComparison.Ordinal);
        c.True(apply >= 0 && writes >= 0 && writes < rendererBranch,
            "a Save writes the visual settings whether or not a renderer exists");
        c.Eq(2.5f, LodTaaMath.SeamReach(2.5f, 0f, 256f), "with no frame drawn the reach is the player's own");
        c.Eq(32f, LodTaaMath.SeamReach(32f, 1000f, 512f), "and a reach set wider is never narrowed");
        float atSeam = LodTaaMath.SeamReach(2.5f, 1000f, 256f);
        c.True(LodTaaMath.Ramp(1000f, 256f * 0.6f, atSeam) >= 1f,
            "anti-aliasing is at full strength where cached terrain can first appear");
        c.True(LodTaaMath.Ramp(1000f, 256f * 0.1f, atSeam) < 1f,
            "and not on stand-in terrain far inside vanilla's distance");
        c.True(mod.Contains("|| renderer.LeafShape != v.LeafShapeOn", StringComparison.Ordinal)
                && mod.Contains("|| renderer.CropShapesEnabled != v.CropShapesOn", StringComparison.Ordinal),
            "a shape switch re-meshes, since it decides what geometry exists");

        c.True(mod.Contains("if (LodBlockPolicy.IsFruitWood(block)) return FruitWoodLook(block, null).Color;",
                    StringComparison.Ordinal)
                && mod.Contains("VariantLook = FruitTreeLook,", StringComparison.Ordinal)
                && mod.Contains("LodBlockPolicy.IsFruitWood(block) ? FruitWoodLook(block, variant)", StringComparison.Ordinal)
                && mod.Contains("if (LodBlockPolicy.IsFruitWood(block)) return tints.UnmappedSlotFor(block);",
                    StringComparison.Ordinal)
                && mod.Contains("LodBlockPolicy.IsFruitFoliage(block) || LodBlockPolicy.IsFruitWood(block)",
                    StringComparison.Ordinal),
            "a fruit tree's wood takes its species' bark, or every bark's mean, and unmapped frost without a colour map");

        // Fruit tree looks hold texture slots; leaving a world clears the registry that gave them
        // out, so the looks must go with it (Sol, review of 0.5.4-dev.34).
        int registryCleared = mod.IndexOf("blockTextures.Clear();", StringComparison.Ordinal);
        int looksCleared = registryCleared < 0 ? -1
            : mod.IndexOf("ClearFruitLooks();", registryCleared, StringComparison.Ordinal);
        c.True(looksCleared > registryCleared
                && mod.IndexOf('}', registryCleared) > looksCleared,
            "the fruit tree looks are cleared in the same block that clears the texture registry");
        int clearBody = mod.IndexOf("void ClearFruitLooks()", StringComparison.Ordinal);
        string body = clearBody < 0 ? "" : mod.Substring(clearBody, Math.Min(240, mod.Length - clearBody));
        c.True(registryCleared >= 0 && looksCleared > registryCleared
                && body.Contains("fruitLooks.Clear();", StringComparison.Ordinal)
                && body.Contains("fruitWoodLooks.Clear();", StringComparison.Ordinal)
                && body.Contains("fruitBarkMeans.Clear();", StringComparison.Ordinal),
            "leaving a world forgets every fruit tree look along with the texture slots they held");

        c.True(LodBlockPolicy.HasNoLookOfItsOwn(new BlockMicroBlock())
                && LodBlockPolicy.HasNoLookOfItsOwn(new BlockMultiblock())
                && !LodBlockPolicy.HasNoLookOfItsOwn(new Block()),
            "a leftover chisel and a multiblock's filler show nothing of themselves, an ordinary block does");
        c.True(mod.Contains("if (LodBlockPolicy.HasNoLookOfItsOwn(block)) return StructureWoodColor;", StringComparison.Ordinal)
                && mod.Contains("if (LodBlockPolicy.HasNoLookOfItsOwn(block)) return LodTintRegistry.SlotNone;",
                    StringComparison.Ordinal)
                && mod.Contains("&& !LodBlockPolicy.HasNoLookOfItsOwn(block)", StringComparison.Ordinal)
                && mod.Contains("|| LodBlockPolicy.HasNoLookOfItsOwn(block) ? (ushort)0", StringComparison.Ordinal)
                && mod.Contains("|| LodBlockPolicy.HasNoLookOfItsOwn(block))", StringComparison.Ordinal),
            "the pale ruin blocks take structure wood wherever a colour is asked for, so a stored colour corrects on load");

        // A section with a sealed cave is meshed from cave culling's copy. Leaving a field off that
        // copy stood its bushes up as reeds, three blocks tall, in those sections alone.
        string caveCull = Source("Lod", "LodCaveCull.cs");
        foreach (System.Reflection.FieldInfo field in typeof(SectionSnapshot).GetFields())
        {
            c.True(field.IsStatic || caveCull.Contains(field.Name + " = ", StringComparison.Ordinal),
                $"cave culling's copy of a section keeps {field.Name}");
        }

        c.True(mod.Contains("found ??= ColorMapCarrier(climate, season, frostable, isLeaves);", StringComparison.Ordinal)
                && mod.Contains("Frostable = frostable,", StringComparison.Ordinal)
                && mod.Contains("BlockMaterial = isLeaves ? EnumBlockMaterial.Leaves : EnumBlockMaterial.Plant,", StringComparison.Ordinal)
                && mod.Contains("if (block.Textures == null) return null;", StringComparison.Ordinal),
            "a season named only inside a model or fruit species reaches the tint table with its frostable and leaves flags intact");
        c.True(mod.Contains("Dictionary<(int BlockId, string Key), (byte TintSlot, int Color, ushort TextureSlot)> fruitLooks", StringComparison.Ordinal)
                && mod.Contains("Dictionary<(string? Climate, string? Season, bool Frostable, bool IsLeaves), Block?> blocksByColorMaps", StringComparison.Ordinal)
                && mod.Contains("byte untinted = (byte)tints.UnmappedSlotFor(wood);", StringComparison.Ordinal)
                && mod.Contains("byte untinted = (byte)tints.UnmappedSlotFor(foliage);", StringComparison.Ordinal)
                && mod.Contains("(byte)tints.UnmappedSlotFor(foliage)", StringComparison.Ordinal)
                && mod.Contains("ComposeFruitFoliageLook(", StringComparison.Ordinal)
                && mod.Contains("ResolveFruitBark(block, woodKey, loadAtlas: false, out stored, out _);", StringComparison.Ordinal)
                && mod.Contains("TryPeekFruitFoliageLook(block,", StringComparison.Ordinal)
                && !mod.Substring(mod.IndexOf("bool TryPeekFruitFoliageLook(", StringComparison.Ordinal), 1500)
                    .Contains("tints.SlotFor(", StringComparison.Ordinal),
            "fruit tree wood, twigs, deciduous blossoms, synthetic carriers, and read-only .dltint share bark/foliage resolution and preserve frostability and leaves flags without allocating slots");
        c.True(mod.Contains("TryMushroomCapColor(block, out int capColor)", StringComparison.Ordinal),
            "a mushroom takes the colour of its cap");
        c.Eq("cap", LodBlockPolicy.MushroomCapTexture(new[] { "cap", "stipe", "pores" }), "a model may name it");
        c.Eq("puffball", LodBlockPolicy.MushroomCapTexture(new[] { "puffball" }), "or use the mushroom's own name");
        c.Eq("kingbolete", LodBlockPolicy.MushroomCapTexture(new[] { "pores", "kingbolete" }), "beside its underside");
        c.Eq("honeymushroom", LodBlockPolicy.MushroomCapTexture(new[] { "gills", "honeymushroom" }), "whichever comes first");
        c.Eq(null, LodBlockPolicy.MushroomCapTexture(new[] { "pores" }), "and with nothing else it answers nothing");
        c.True(Source("Render", "LodTintRegistry.cs").Contains("block is not Vintagestory.GameContent.BlockMushroom",
                StringComparison.Ordinal),
            "a mushroom takes no plant tint, which turned white ones orange");

        string renderer = Source("Render", "LodTerrainRenderer.cs");
        c.True(renderer.Contains("LodWorld.KeyLevel(best) == 0 ? leafPlanes : null", StringComparison.Ordinal),
            "only level 0 draws leaves as planes");
    }

    static string Source(params string[] path) => File.ReadAllText(Path.Combine(
        new[] { GameAssemblies.RepoRoot, "VintageHorizons", "src" }.Concat(path).ToArray()));
}
