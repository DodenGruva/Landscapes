using System.Numerics;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace VintageHorizons.Checks;

/// <summary>
/// A bare or dead fruit tree crown's twigs (LodFruitTwigs, 0.5.4-dev.38): the game's own cards,
/// placed as the game places them, drawn at level 0 and air to everything else.
/// </summary>
public static class TwigChecks
{
    public static void Run(Check c)
    {
        CardsAreTheGames(c);
        JitterIsTheGames(c);
        ShaderHoldsTheSameCards(c);
        RecordRoundTrip(c);
        Classification(c);
        Meshing(c);
        CoarseVote(c);
        Wiring(c);
    }

    /// <summary>
    /// The table's corners and pictures, rebuilt from the installed game's shapes the way its
    /// ShapeTesselator builds them: each element's matrix, the API's face builder, then the
    /// shape's rotateY about the block's centre.
    /// </summary>
    static void CardsAreTheGames(Check c)
    {
        string dir = Path.Combine(GameAssemblies.GamePath, "assets", "survival", "shapes", "block", "plant", "fruittree");
        var shapes = new (string File, float RotY)[]
        {
            ("leaves-ver.json", 0f), ("leaves-hor.json", 90f), ("leaves-hor.json", 0f),
            ("leaves-hor.json", 270f), ("leaves-hor.json", 180f),
        };
        bool same = true;
        float worst = 0f;
        for (int direction = 0; direction < 5; direction++)
        {
            var shape = JsonConvert.DeserializeObject<Shape>(File.ReadAllText(Path.Combine(dir, shapes[direction].File)))!;
            var mesh = new MeshData(24, 36).WithColorMaps().WithRenderpasses();
            var stack = new StackMatrix4();
            stack.PushIdentity();
            foreach (var el in shape.Elements)
                if (el.Name == "sticks") Walk(el, mesh, stack);
            if (shapes[direction].RotY != 0f)
                mesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), 0f, shapes[direction].RotY * GameMath.DEG2RAD, 0f);

            same &= mesh.VerticesCount == 4 * LodFruitTwigs.CardCount(direction);
            for (int card = 0; card < mesh.VerticesCount / 4 && card < LodFruitTwigs.CardCount(direction); card++)
            {
                for (int corner = 0; corner < 4; corner++)
                {
                    int i = card * 4 + corner;
                    var (p, uv) = LodFruitTwigs.StaticCorner(LodFruitTwigs.CodeOf(direction, card), corner);
                    var game = new Vector3(mesh.xyz[i * 3], mesh.xyz[i * 3 + 1], mesh.xyz[i * 3 + 2]);
                    worst = Math.Max(worst, (game - p).Length());
                    same &= MathF.Abs(mesh.Uv[i * 2] - uv.X) < 1e-4f && MathF.Abs(mesh.Uv[i * 2 + 1] - uv.Y) < 1e-4f;
                }
            }
        }
        c.True(same && worst < 1e-4f,
            $"every card's corners and picture are the game's, for all five growth directions (worst {worst:0.000000} blocks)");
        c.Eq(2, LodFruitTwigs.CardCount(0), "an upright crown has two cards");
        c.Eq(3, LodFruitTwigs.CardCount(2), "a sideways one three");
    }

    static void Walk(ShapeElement el, MeshData mesh, StackMatrix4 stack)
    {
        stack.Push();
        double ox = 0, oy = 0, oz = 0;
        if (el.RotationOrigin != null)
        {
            ox = el.RotationOrigin[0]; oy = el.RotationOrigin[1]; oz = el.RotationOrigin[2];
            stack.Translate(ox / 16.0, oy / 16.0, oz / 16.0);
        }
        if (el.RotationX != 0) stack.Rotate(el.RotationX * (Math.PI / 180.0), 1, 0, 0);
        if (el.RotationY != 0) stack.Rotate(el.RotationY * (Math.PI / 180.0), 0, 1, 0);
        if (el.RotationZ != 0) stack.Rotate(el.RotationZ * (Math.PI / 180.0), 0, 0, 1);
        stack.Translate((el.From![0] - ox) / 16.0, (el.From![1] - oy) / 16.0, (el.From![2] - oz) / 16.0);

        var size = new Vec3f((float)(el.To![0] - el.From![0]) / 16f, (float)(el.To![1] - el.From![1]) / 16f,
            (float)(el.To![2] - el.From![2]) / 16f);
        var part = new MeshData(24, 36).WithColorMaps().WithRenderpasses();
        for (int i = 0; i < 6; i++)
        {
            var face = el.FacesResolved?[i];
            if (face == null || !face.Enabled || face.Texture != "sticks1") continue;
            float u1 = face.Uv[0] / 16f, v2 = face.Uv[1] / 16f, u2 = face.Uv[2] / 16f, v1 = face.Uv[3] / 16f;
            ModelCubeUtilExt.AddFace(part, BlockFacing.ALLFACES[i], new Vec3f(size.X / 2, size.Y / 2, size.Z / 2), size,
                new Vec2f(u1, v1), new Vec2f(u2 - u1, v2 - v1), 0, -1, ModelCubeUtilExt.EnumShadeMode.Off,
                new int[4], 1f, (int)(face.Rotation / 90f) % 4);
        }
        if (part.VerticesCount > 0)
        {
            part.MatrixTransform(stack.Top);
            mesh.AddMeshData(part);
        }
        if (el.Children != null) foreach (var child in el.Children) Walk(child, mesh, stack);
        stack.Pop();
    }

    /// <summary>
    /// The per-block shift and tilt, against the game's own: BlockEntityFruitTreeFoliage
    /// .CopyRndSticksMesh's numbers, put through the API's MeshData.Translate and Rotate.
    /// </summary>
    static void JitterIsTheGames(Check c)
    {
        float worst = 0f;
        bool moved = false;
        var positions = new[] { (0, 0, 0), (512012, 118, 511988), (-37, 90, 41), (1, 255, -1), (99999, 3, -99999) };
        for (int direction = 0; direction < 5; direction++)
        {
            for (int card = 0; card < LodFruitTwigs.CardCount(direction); card++)
            {
                int code = LodFruitTwigs.CodeOf(direction, card);
                foreach (var (x, y, z) in positions)
                {
                    var mesh = new MeshData(4, 6);
                    for (int corner = 0; corner < 4; corner++)
                    {
                        var p = LodFruitTwigs.StaticCorner(code, corner).Position;
                        mesh.AddVertexSkipTex(p.X, p.Y, p.Z);
                    }
                    Game(mesh, direction, x, y, z);
                    for (int corner = 0; corner < 4; corner++)
                    {
                        var ours = LodFruitTwigs.Corner(code, corner, x, y, z);
                        var game = new Vector3(mesh.xyz[corner * 3], mesh.xyz[corner * 3 + 1], mesh.xyz[corner * 3 + 2]);
                        worst = Math.Max(worst, (ours - game).Length());
                        moved |= (ours - LodFruitTwigs.StaticCorner(code, corner).Position).Length() > 0.01f;
                    }
                }
            }
        }
        c.True(worst < 1e-4f, $"each card is shifted and tilted at its position as the game does it (worst {worst:0.000000} blocks)");
        c.True(moved, "and the jitter does move them");
    }

    /// <summary>CopyRndSticksMesh, decompiled 1.22.7, by this class's direction numbers.</summary>
    static void Game(MeshData mesh, int direction, int x, int y, int z)
    {
        float num = (GameMath.MurmurHash3Mod(x, y, z, 100) - 50) / 500f;
        float num2 = (GameMath.MurmurHash3Mod(x, -y, z, 100) - 50) / 500f;
        float num3 = (GameMath.MurmurHash3Mod(x, y, -z, 100) - 50) / 500f;
        float num4 = (GameMath.MurmurHash3Mod(-x, -y, z, 100) - 50f) / 150f;
        float num5 = (GameMath.MurmurHash3Mod(-x, -y, -z, 100) - 50f) / 150f;
        float num6 = num4, num7 = num5;
        Vec3f val;
        switch (direction)
        {
            case 1: val = new Vec3f(0.5f, 0.25f, 1.3125f); num6 = -num4; break;
            case 2: num6 = num5; num7 = -num4; val = new Vec3f(-0.3125f, 0.25f, 0.5f); break;
            case 3: val = new Vec3f(0.5f, 0.25f, -0.3125f); break;
            case 4: val = new Vec3f(1.3125f, 0.25f, 0.5f); num6 = 0f; num7 = num4; break;
            default: val = new Vec3f(0.5f, 0f, 0.5f); num2 = 0f; break;
        }
        mesh.Translate(num, num2, num3).Rotate(val, num6, 0f, num7);
    }

    /// <summary>The shader's corner table is the C# one, and every packed decoder that draws planes builds twigs.</summary>
    static void ShaderHoldsTheSameCards(Check c)
    {
        string root = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes");
        string include = File.ReadAllText(Path.Combine(root, "shaderincludes", "lodsubblock.vsh"));
        var cases = Regex.Matches(include, @"case (\d+)u: return vec3\(([-\d.]+), ([-\d.]+), ([-\d.]+)\);");
        int found = 0;
        bool same = true;
        foreach (Match m in cases)
        {
            int index = int.Parse(m.Groups[1].Value);
            var p = LodFruitTwigs.StaticCorner(index / 4, index % 4).Position;
            same &= MathF.Abs(float.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) - p.X) < 1e-5f
                && MathF.Abs(float.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) - p.Y) < 1e-5f
                && MathF.Abs(float.Parse(m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) - p.Z) < 1e-5f;
            found++;
        }
        int expected = 0;
        for (int d = 0; d < 5; d++) expected += 4 * LodFruitTwigs.CardCount(d);
        c.True(same && found == expected, $"the shader's twig corners are LodFruitTwigs' ({found} of {expected})");
        c.True(include.Contains($"const uint VH_TWIG_FIELD_BASE = {LodPackedQuadFormat.TwigFieldBase}u;", StringComparison.Ordinal)
                && include.Contains($"const uint VH_TWIG_CODES = {LodFruitTwigs.CodeCount}u;", StringComparison.Ordinal),
            "the shader reads the twig tag where the record puts it");
        c.True(!Regex.IsMatch(include, @"const\s+\w+\s+\w+\s*\["), "the twig table is no constant array either");
        foreach (string f in new[] { Path.Combine("shaderincludes", "lodterrainbody.vsh"),
            Path.Combine("shaders", "lodterrainpackeddepth.vsh"), Path.Combine("shaders", "lodterrainpackedouterdepth.vsh") })
        {
            string src = File.ReadAllText(Path.Combine(root, f));
            int twig = src.IndexOf("else if (vhIsTwig)", StringComparison.Ordinal);
            int marker = src.IndexOf("else if (vhFace >= 6u && vhX0 == vhX1 && vhZ0 == vhZ1)", StringComparison.Ordinal);
            c.True(src.Contains("bool vhIsTwig = vhTwigCode(vhFace, vhGeometry) < VH_TWIG_CODES;", StringComparison.Ordinal)
                    && src.Contains("if (vhFace >= 6u && !vhIsTwig)", StringComparison.Ordinal)
                    && src.Contains("if (vhIsTwig && plantTextureEnabled == 0)", StringComparison.Ordinal)
                    && twig > 0 && twig < marker && src.Contains("vhTwigVertex(", StringComparison.Ordinal),
                $"{Path.GetFileName(f)} builds a twig card before any marker or plane test can take it");
            c.True(src.Contains("vhLogicalCorner,\n            vhEyeRel - vec3(0.0, vhSinkY, 0.0),", StringComparison.Ordinal)
                    || src.Contains("vhLogicalCorner,\r\n            vhEyeRel - vec3(0.0, vhSinkY, 0.0),", StringComparison.Ordinal),
                $"{Path.GetFileName(f)} turns a card to the eye where it is drawn, sunk with the ground (Sol, round 10)");
        }
        string body = File.ReadAllText(Path.Combine(root, "shaderincludes", "lodterrainbody.vsh"));
        string seamDepth = File.ReadAllText(Path.Combine(root, "shaders", "lodterrainpackeddepth.vsh"));
        int surface = body.IndexOf("#include lodvertexsurface.vsh", StringComparison.Ordinal);
        int owner = body.IndexOf("if (vhIsTwig) sectionLocal = vec3(vhX0, vhY0, vhZ0) + 0.5;", StringComparison.Ordinal);
        c.True(surface > 0 && owner > surface
                && seamDepth.Contains("sectionLocal = vhIsTwig ? vec3(vhX0, vhY0, vhZ0) + 0.5 : vertexPositionIn;", StringComparison.Ordinal),
            "a card leaning over a chunk edge belongs whole to its own cell's chunk, in colour and in seam depth (Sol, round 10)");
        c.True(body.Contains("vhLogicalCorner < 2u && !vhIsTwig", StringComparison.Ordinal),
            "a twig card takes no reed-foot shade");
        string shadow = File.ReadAllText(Path.Combine(root, "shaders", "lodshadowmap.vsh"));
        c.True(shadow.Contains("vhTwigCode(vhFace, vhGeometry) < VH_TWIG_CODES", StringComparison.Ordinal),
            "the shadow pass explicitly skips twig cards");
    }

    static void RecordRoundTrip(Check c)
    {
        Span<uint> w = stackalloc uint[3];
        bool ok = true;
        for (int code = 0; code < LodFruitTwigs.CodeCount; code++)
        {
            LodPackedQuadFormat.EncodeTwig(w, 63, 0, 300, code, 200, 4095);
            ok &= LodPackedQuadFormat.TwigCode(w[0]) == code
                && LodPackedQuadFormat.Profile(w[0], w[1]) == 0
                && LodPackedQuadFormat.FaceOf(w, 0) == LodPackedFace.DiagonalRising
                && LodPackedQuadFormat.IsTextured(w[0]) && (w[2] & 0xFFFu) == 4095u && w[2] >> 24 == 200u
                && (w[1] & 0xFFFFu) == 1200u && w[1] >> 16 == 1204u;
        }
        c.True(ok, "a twig card's record names its code, cell, height and picture, and carries no sub-block box");

        LodPackedQuadFormat.Encode(w, LodPackedFace.DiagonalRising, 3, 64, 100, 102, 5, 6, 0x123456, 7, 9);
        c.Eq(-1, LodPackedQuadFormat.TwigCode(w[0]), "an ordinary crossed plane is no twig, even at the section's far edge");
        LodPackedQuadFormat.Encode(w, LodPackedFace.West, 3, 3, 100, 102, 5, 6, 0x123456, 7, 9, LodSubBlockProfiles.FruitJoinSouth);
        c.Eq(-1, LodPackedQuadFormat.TwigCode(w[0]), "nor is a tagged sub-block face");

        bool threw = false;
        try { LodPackedQuadFormat.EncodeTwig(w, 3, 3, 100, 0, 7, 0); }
        catch (ArgumentOutOfRangeException) { threw = true; }
        c.True(threw, "a twig card without a picture is refused");
    }

    static void Classification(Check c)
    {
        c.True(LodFruitTwigs.VariantOf(BlockFacing.UP, "cherry") == "twigs:u:cherry"
                && LodFruitTwigs.VariantOf(BlockFacing.DOWN, "cherry") == "twigs:u:cherry"
                && LodFruitTwigs.VariantOf(BlockFacing.NORTH, "pear") == "twigs:n:pear"
                && LodFruitTwigs.VariantOf(BlockFacing.EAST, "pear") == "twigs:e:pear"
                && LodFruitTwigs.VariantOf(BlockFacing.SOUTH, "pear") == "twigs:s:pear"
                && LodFruitTwigs.VariantOf(BlockFacing.WEST, "pear") == "twigs:w:pear"
                && LodFruitTwigs.VariantOf(null, "pear") == "twigs:u:pear",
            "a crown's twigs name the way it grows, as the game picks foliage-ver or foliage-hor-*, and its species");
        c.True(ReferenceEquals(LodFruitTwigs.VariantOf(BlockFacing.EAST, "pear"), LodFruitTwigs.VariantOf(BlockFacing.EAST, "pear")),
            "one string per direction and species");
        c.True(LodFruitTwigs.VariantOf(BlockFacing.WEST) == "twigs:w" && LodFruitTwigs.VariantOf((BlockFacing?)null) == "twigs:u"
                && LodFruitTwigs.SpeciesOf(LodFruitTwigs.VariantOf(BlockFacing.NORTH)) == null,
            "a dead crown's twigs name only the way it grows");
        c.True(LodFruitTwigs.IsTwigs("twigs:w:pear") && LodFruitTwigs.IsTwigs("twigs:w")
                && !LodFruitTwigs.IsTwigs("twigs:x") && !LodFruitTwigs.IsTwigs("twigs:x:pear")
                && !LodFruitTwigs.IsTwigs("twigs:w:") && !LodFruitTwigs.IsTwigs("twigs:wpear")
                && !LodFruitTwigs.IsTwigs("cherry:bare") && !LodFruitTwigs.IsTwigs(null)
                && !LodFruitTwigs.IsTwigs("wet:twigs:u"),
            "only a twig variant reads as one, with or without its species");
        c.True(LodFruitTwigs.DirectionOf("twigs:s:pear") == 3 && LodFruitTwigs.DirectionOf("twigs:s") == 3
                && LodFruitTwigs.SpeciesOf("twigs:s:pear") == "pear" && LodFruitTwigs.SpeciesOf("twigs:s") == null,
            "its direction reads either way, its species only where it was written");
        c.Eq((byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed), LodBlockPolicy.VariantFlags(0, "twigs:n"),
            "twigs are thin crossed cover, which every reader but level 0 passes through");
        c.Eq((byte)7, LodBlockPolicy.VariantFlags(7, "cherry:ripe"), "any other variant keeps its block's flags");

        // A twig entry beside a leafy one of the same foliage block: only the leafy one is leaf planes.
        var s = new LodSection();
        s.FindOrAddPaletteEntry(blockId: 1, color: 0x00808080, flags: 0);
        int leaf = s.FindOrAddPaletteEntry(blockId: 21, color: 0x00306020, flags: 0, textureSlot: 5, variant: "cherry:plain");
        int twigs = s.FindOrAddPaletteEntry(blockId: 21, color: 0x00303030, flags: 0, textureSlot: 6, variant: "twigs:e");
        var leafTable = new bool[32];
        leafTable[21] = true;
        SectionSnapshot snap = SectionSnapshot.Of(s, crossedShapes: _ => 0, leafPlanes: leafTable);
        c.True(snap.IsLeafPlane(leaf) && !snap.IsLeafPlane(twigs), "a bare crown is never taken for leaves");
        c.Eq((byte)(LodBlockPolicy.CrossedShapeTwigs + 2), snap.CrossedShape(twigs), "its shape names its direction");
        c.Eq((byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed), snap.PaletteFlags[twigs],
            "and its flags are a twig's even where the stored entry's were not");
        SectionSnapshot neighbour = SectionSnapshot.Of(s, leafPlanes: leafTable);
        c.False(neighbour.IsLeafPlane(twigs), "a neighbour's twigs are no leaves either");
    }

    static LodSection TwigFixture(int slot)
    {
        var s = new LodSection();
        int rock = s.FindOrAddPaletteEntry(blockId: 1, color: 0x00808080, flags: 0);
        int twigs = s.FindOrAddPaletteEntry(blockId: 21, color: 0x00303030,
            flags: LodBlockPolicy.VariantFlags(0, "twigs:u"), textureSlot: (ushort)slot, variant: "twigs:u");
        int side = s.FindOrAddPaletteEntry(blockId: 21, color: 0x00303030,
            flags: LodBlockPolicy.VariantFlags(0, "twigs:e"), textureSlot: (ushort)slot, variant: "twigs:e");
        s.SetColumn(LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(twigs, 106, 103), LodSection.PackRun(rock, 100, 0) });
        s.SetColumn(LodSection.ColumnIndex(11, 10), new[] { LodSection.PackRun(side, 105, 104), LodSection.PackRun(rock, 100, 0) });
        s.SetColumn(LodSection.ColumnIndex(12, 10), new[] { LodSection.PackRun(rock, 100, 0) });
        return s;
    }

    static MeshResult Mesh(LodSection s, long key, bool textures = true) => LodMesher.BuildMesh(new MeshJob
    {
        Key = key,
        Self = SectionSnapshot.Of(s, includeTextureSlots: textures, crossedShapes: _ => 0),
        Neighbors = new SectionSnapshot?[8],
        HalfBlockLevels = 1,
        SurfaceHalfBlocksOnly = true,
        EmitTextureSlots = textures,
    });

    static List<(int Code, int X, int Z, uint Y, uint Geometry)> Twigs(MeshResult m)
    {
        var list = new List<(int, int, int, uint, uint)>();
        uint[] w = m.ClusteredPackedOpaqueQuads;
        for (int q = 0; q < m.ClusteredPackedOpaqueQuadCount; q++)
        {
            int code = LodPackedQuadFormat.TwigCode(w[q * 3]);
            if (code >= 0) list.Add((code, (int)(w[q * 3] & 127u), (int)((w[q * 3] >> 14) & 127u), w[q * 3 + 1] & 0xFFFFu, w[q * 3]));
        }
        return list;
    }

    static void Meshing(Check c)
    {
        long key = LodWorld.SectionKey(0, 3, 5);
        MeshResult m = Mesh(TwigFixture(7), key);
        var twigs = Twigs(m);
        c.Eq(3 * 2 + 1 * 3, twigs.Count, "three upright crown cells of two cards each, one sideways cell of three");
        foreach (var (words, count) in new[]
        {
            (m.PackedOpaqueQuads, m.PackedOpaqueQuadCount),
            (m.ClusteredPackedOpaqueQuads, m.ClusteredPackedOpaqueQuadCount),
        })
        {
            int cards = 0;
            for (int q = 0; q < count; q++)
            {
                int i = q * LodPackedQuadFormat.WordsPerQuad;
                if (LodPackedQuadFormat.TwigCode(words[i]) < 0) continue;
                cards++;
                c.Eq(0u, words[i + 2] & LodPackedQuadFormat.CanopyShadowFlag, "twig card carries no canopy flag");
            }
            c.Eq(twigs.Count, cards, "each packed stream contains the twig cards");
        }
        c.True(twigs.Where(t => t.X == 10).Select(t => t.Y / 4).Distinct().OrderBy(y => y).SequenceEqual(new uint[] { 103, 104, 105 })
                && twigs.Where(t => t.X == 10).All(t => t.Code is 0 or 1),
            "an upright crown's cards stand in each of its cells");
        c.True(twigs.Where(t => t.X == 11).All(t => t.Code is >= 6 and <= 8 && t.Y == 104 * 4),
            "a crown growing east wears foliage-hor-e's three cards");

        var quads = new List<(LodPackedFace Face, float Y)>();
        uint[] w = m.ClusteredPackedOpaqueQuads;
        for (int q = 0; q < m.ClusteredPackedOpaqueQuadCount; q++)
        {
            if (LodPackedQuadFormat.TwigCode(w[q * 3]) >= 0) continue;
            LodPackedQuadFormat.DecodeVertex(w, q, 0, 1, out float x, out float y, out float z, out _);
            if (x >= 10 && x <= 11 && z >= 10 && z <= 11) quads.Add((LodPackedQuadFormat.FaceOf(w, q), y));
        }
        c.True(quads.Any(q => q.Face == LodPackedFace.Top && q.Y == 100f), "the ground under a bare crown keeps its top");
        c.False(quads.Any(q => q.Y > 100.001f), "and nothing but twig cards stands over it");

        c.Eq(0, Twigs(Mesh(TwigFixture(0), key)).Count, "with no picture for them, no cards");
        c.Eq(0, Twigs(Mesh(TwigFixture(7), key, textures: false)).Count, "nor where the job takes no pictures");

        MeshResult coarse = Mesh(TwigFixture(7), LodWorld.SectionKey(1, 3, 5));
        c.Eq(0, Twigs(coarse).Count, "past level 0 a twig is under a pixel and draws nothing");
        uint[] cw = coarse.ClusteredPackedOpaqueQuads;
        bool onlyGround = true;
        for (int q = 0; q < coarse.ClusteredPackedOpaqueQuadCount; q++)
        {
            LodPackedQuadFormat.DecodeVertex(cw, q, 0, 2, out _, out float y, out _, out _);
            onlyGround &= y <= 100.001f;
        }
        c.True(onlyGround, "and nothing else either");
    }

    static void CoarseVote(Check c)
    {
        var child = new LodSection();
        int rock = child.FindOrAddPaletteEntry(blockId: 1, color: 0x00808080, flags: 0);
        int twigs = child.FindOrAddPaletteEntry(blockId: 21, color: 0x00303030,
            flags: LodBlockPolicy.VariantFlags(0, "twigs:u"), variant: "twigs:u");
        int wood = child.FindOrAddPaletteEntry(blockId: 50, color: 0x00402010, flags: 0, variant: "cherry:plain:y");
        int[] cols = { LodSection.ColumnIndex(0, 0), LodSection.ColumnIndex(1, 0), LodSection.ColumnIndex(0, 1), LodSection.ColumnIndex(1, 1) };
        for (int i = 0; i < 4; i++)
        {
            child.SetColumn(cols[i], i == 0
                ? new[] { LodSection.PackRun(twigs, 110, 104), LodSection.PackRun(wood, 104, 100), LodSection.PackRun(rock, 100, 0) }
                : new[] { LodSection.PackRun(twigs, 110, 102), LodSection.PackRun(rock, 100, 0) });
        }
        var parent = new LodSection();
        LodMip.DownsampleIntoParent(child, parent, 0, 0);
        ulong[] runs = parent.ColumnRuns(LodSection.ColumnIndex(0, 0)).ToArray();
        c.True(runs.Length > 0 && LodSection.RunYTop(runs[0]) == 100 && parent.Palette[LodSection.RunPaletteId(runs[0])].BlockId == 1,
            "four columns of a bare crown leave the ground as the parent's top");
        c.False(parent.Palette.Any(e => LodFruitTwigs.IsTwigs(e.Variant)), "no twig reaches a coarse level");
    }

    static void Wiring(Check c)
    {
        string Source(params string[] parts) => File.ReadAllText(Path.Combine(
            new[] { GameAssemblies.RepoRoot, "VintageHorizons", "src" }.Concat(parts).ToArray()));
        string store = Source("Storage", "LodStore.cs");
        c.True(store.Contains("e.Flags = LodBlockPolicy.VariantFlags(flags, e.Variant);", StringComparison.Ordinal),
            "a stored twig entry is classified again as twigs when its section loads");
        string pipeline = Source("Lod", "LodPipeline.cs");
        c.True(pipeline.Contains("LodBlockPolicy.VariantFlags(LodBlockPolicy.FlagsFor(api.World.Blocks[blockId]), variant)", StringComparison.Ordinal),
            "and when capture makes it");
        c.True(pipeline.Contains("if (!foundSurface && !LodFruitTwigs.IsTwigs(section.Palette[pid].Variant))", StringComparison.Ordinal),
            "the snow under a bare tree is the ground's");
        string mod = Source("VintageHorizonsModSystem.cs");
        c.True(mod.Contains("if (LodFruitTwigs.IsTwigs(variant)) return FruitTwigLook(block);", StringComparison.Ordinal)
                && mod.Contains("onePicture: true", StringComparison.Ordinal),
            "twigs wear the game's picture once per card, whatever Fruit Tree Colors says");
        string assets = Source("Render", "LodDenseLeafAssets.cs");
        c.True(assets.Contains("\"/fruittree/sticks1.png\"", StringComparison.Ordinal),
            "the twig picture is reserved before the atlas is built");
    }
}
