using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VintageHorizons.Checks;

/// <summary>
/// The band copies vanilla's per-position texture choices: which alternate picture a block wears,
/// how a JSON cube is turned and how a grass overlay is mirrored (0.5.3-dev.62). The shader works
/// them out from the block's position with the engine's own hashes, and there is no GLSL compiler
/// here, so the hashes are transcribed below line for line from lodterrainbody.fsh and held to
/// the game's GameMath over many positions, negative and far ones included.
/// </summary>
public static class BandTextureVariationChecks
{
    public static void Run(Check c)
    {
        ShaderHashesMatchTheGame(c);
        ShaderTilesMatchTheGame(c);
        RegistryWritesVariationRows(c);
        RegistryExposesTopMeanRgb(c);
        SandTurnsAreQuarterTurns(c);
        TiledFacesMustAgree(c);
    }

    /// <summary>
    /// A cube's six face entries are one tile set only when they agree in pictures, order, width
    /// and turn: the selector reads width and turn from each face's own first tile, so the same
    /// pictures laid at another width are another layout.
    /// </summary>
    static void TiledFacesMustAgree(Check c)
    {
        static BakedCompositeTexture[] Set(int width = 4, string turn = "")
        {
            var set = new BakedCompositeTexture[16];
            for (int i = 0; i < set.Length; i++)
                set[i] = new BakedCompositeTexture
                {
                    TextureSubId = 100 + i, TilesWidth = width,
                    BakedName = new AssetLocation("game", "block/stone/sand/wavy/claystone" + (i + 1) + turn),
                };
            return set;
        }
        static BakedCompositeTexture[][] Faces(System.Func<int, BakedCompositeTexture[]?> face) =>
            Enumerable.Range(0, 6).Select(i => face(i)!).ToArray();

        BakedCompositeTexture[] one = Set();
        c.True(VintageHorizonsModSystem.SharedTileSet(Faces(_ => one), out int w, out int t) == one && w == 4 && t == 0,
            "six faces sharing one set are one set, four wide");
        c.True(VintageHorizonsModSystem.SharedTileSet(Faces(i => i == 2 ? Set() : one), out _, out _) != null,
            "faces with equal sets but their own arrays agree");
        c.True(VintageHorizonsModSystem.SharedTileSet(Faces(i => i == 2 ? Set(width: 8) : one), out _, out _) == null,
            "the same pictures at another width are refused");
        c.True(VintageHorizonsModSystem.SharedTileSet(Faces(i => i == 1 ? Set(turn: "@90") : one), out _, out _) == null,
            "and at another turn");
        c.True(VintageHorizonsModSystem.SharedTileSet(Faces(i => i == 5 ? null : one), out _, out _) == null,
            "a face without tiles is refused");
        BakedCompositeTexture[] turned = Set(turn: "@180");
        c.True(VintageHorizonsModSystem.SharedTileSet(Faces(_ => turned), out _, out int half) != null && half == 2,
            "a set turned alike keeps its turn");
    }

    public static void RunWiring(Check c)
    {
        string root = GameAssemblies.RepoRoot;
        string body = ModShaderSource.Read(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodterrainbody.fsh"));
        string inputs = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodfragmentinputs.fsh"));
        string renderer = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.cs"));

        c.True(body.Contains("ivec2(at % width, " + LodBlockTextureRegistry.RowsPerSlot + " + at / width)",
                StringComparison.Ordinal),
            "the shader reads the pool from just under the slot rows");
        c.True(body.Contains("texelFetch(blockTable, ivec2(vhTexSlot, 10), 0)", StringComparison.Ordinal)
            && body.Contains("texelFetch(blockTable, ivec2(vhTexSlot, 11), 0)", StringComparison.Ordinal),
            "the shader reads the variation rows");
        c.True(body.Contains("max(mipWanted - groundTextureDetail, 0.0)", StringComparison.Ordinal),
            "band ground samples at its own detail");
        c.True(inputs.Contains("uniform float groundTextureDetail;", StringComparison.Ordinal)
            && renderer.Contains("prog.Uniform(\"groundTextureDetail\"", StringComparison.Ordinal),
            "the ground detail is declared and uploaded");
        c.True(body.Contains("vhAcross = sectionLocal.xz;", StringComparison.Ordinal)
            && !body.Contains("? terrainPos.xz", StringComparison.Ordinal),
            "the band's tile coordinate is section-local, not the rounded world position");
        string[] tileLines =
        {
            "if (side == 0) { a = p.x; b = p.z; c = p.y; }",
            "else if (side == 1) { a = p.z; b = -p.x; c = p.y; }",
            "else if (side == 2) { a = -p.x; b = p.z; c = p.y; }",
            "else if (side == 3) { a = -p.z; b = -p.x; c = p.y; }",
            "else if (side == 5) { c = -p.z; }",
            "if (turn == 0) return vhModInt(-a + b, width) + width * vhModInt(-c, n);",
            "if (turn == 1) return vhModInt(c + b, width) + width * vhModInt(a, n);",
            "if (turn == 2) return vhModInt(a + b, width) + width * vhModInt(c, n);",
            "return vhModInt(-c + b, width) + width * vhModInt(-a, n);",
        };
        c.True(tileLines.All(line => body.Contains(line, StringComparison.Ordinal)),
            "the shader's tile selector is the transcription held to the game above");
        c.True(body.Contains("uint vhPictures = vhRun > 0 ? uint(vhRun & 15) + 1u : 0u;", StringComparison.Ordinal),
            "the shader reads a run's count less one");
        c.True(body.Contains("(vhFlags & " + LodBlockTextureRegistry.FlagTiled + ") != 0", StringComparison.Ordinal),
            "the shader asks the tiled flag");
        c.True(body.Contains("0.10 * (n - 0.5) * (1.0 - vhTextureShown)", StringComparison.Ordinal),
            "the stand-in noise gives way where the real texture shows");
    }

    // ---- lodterrainbody.fsh, transcribed ------------------------------------------------------

    static uint Rotl(uint x, int r) => (x << r) | (x >> (32 - r));

    static uint MurmurStep(uint h, int v)
    {
        unchecked
        {
            h ^= Rotl((uint)v * 0xcc9e2d51u, 15) * 0x1b873593u;
            return Rotl(h, 13) * 5u + 0xe6546b64u;
        }
    }

    static uint Murmur3(int x, int y, int z)
    {
        unchecked
        {
            uint h = MurmurStep(MurmurStep(MurmurStep(0x90u, x), y), z) ^ 3u;
            h = (h ^ (h >> 16)) * 0x85ebca6bu;
            h = (h ^ (h >> 13)) * 0xc2b2ae35u;
            return h ^ (h >> 16);
        }
    }

    static uint ModSigned(uint k, uint n)
    {
        unchecked
        {
            if ((int)k >= 0) return k % n;
            uint r = (~k + 1u) % n;
            return r == 0u ? 0u : n - r;
        }
    }

    static uint Oaat(uint x)
    {
        unchecked
        {
            for (int i = 0; i < 3; i++)
            {
                x += x << 10; x ^= x >> 6; x += x << 3; x ^= x >> 11; x += x << 15;
            }
            return x;
        }
    }

    static int ModInt(int k, int n)
    {
        int r = k % n;
        return r < 0 ? r + n : r;
    }

    static int TileSelector(int side, int px, int py, int pz, int width, int count, int turn)
    {
        int n = count / width;
        int a = px, b = py, c = pz;
        if (side == 0) { a = px; b = pz; c = py; }
        else if (side == 1) { a = pz; b = -px; c = py; }
        else if (side == 2) { a = -px; b = pz; c = py; }
        else if (side == 3) { a = -pz; b = -px; c = py; }
        else if (side == 5) { c = -pz; }
        if (turn == 0) return ModInt(-a + b, width) + width * ModInt(-c, n);
        if (turn == 1) return ModInt(c + b, width) + width * ModInt(a, n);
        if (turn == 2) return ModInt(a + b, width) + width * ModInt(c, n);
        return ModInt(-c + b, width) + width * ModInt(-a, n);
    }

    /// <summary>
    /// Wavy sea-floor sand is tiled: one picture cut into pieces and laid by position
    /// (BakedCompositeTexture.GetTiledTexturesSelector). The shader's transcription, then
    /// GameMath.Mod over the count as CubeTesselator takes it, is held to the game's own method on
    /// every face side and texture turn, at positions near and far, negative included.
    /// </summary>
    static void ShaderTilesMatchTheGame(Check c)
    {
        var random = new Random(20261203);
        int matched = 0, tried = 0;
        foreach ((int width, int count) in new[] { (4, 16), (2, 4), (3, 9), (4, 8) })
        {
            foreach (int turn in new[] { 0, 1, 2, 3 })
            {
                var tiles = new BakedCompositeTexture[count];
                string name = "block/stone/sand/wavy/claystone1" + (turn == 0 ? "" : "@" + turn * 90);
                for (int i = 0; i < count; i++)
                    tiles[i] = new BakedCompositeTexture { BakedName = new AssetLocation("game", name), TilesWidth = width };
                for (int i = 0; i < 2000; i++)
                {
                    int x = random.Next(-3_000_000, 3_000_000), y = random.Next(-64, 1024), z = random.Next(-3_000_000, 3_000_000);
                    int side = i % 6;
                    int game = GameMath.Mod(BakedCompositeTexture.GetTiledTexturesSelector(tiles, side, x, y, z), count);
                    int ours = ModInt(TileSelector(side, x, y, z, width, count, turn), count);
                    tried++;
                    if (game == ours) matched++;
                }
            }
        }
        c.Eq(tried, matched, "the shader's tile picked by position is the game's at every side, turn and position tried");
    }

    static void ShaderHashesMatchTheGame(Check c)
    {
        var random = new Random(20261121);
        int murmur = 0, mods = 0, oaat = 0;
        int[] counts = { 2, 3, 4, 5, 6, 7, 15 };
        for (int i = 0; i < 20000; i++)
        {
            int x = i < 2 ? (i == 0 ? int.MinValue : int.MaxValue) : random.Next(-3_000_000, 3_000_000);
            int y = random.Next(-64, 1024);
            int z = random.Next(-3_000_000, 3_000_000);
            if (Murmur3(x, y, z) == unchecked((uint)GameMath.MurmurHash3(x, y, z))) murmur++;
            int n = counts[i % counts.Length];
            if (ModSigned(Murmur3(x, y, z), (uint)n) == (uint)GameMath.MurmurHash3Mod(x, y, z, n)) mods++;
            if ((Oaat(unchecked((uint)x)) ^ Oaat(unchecked((uint)y)) ^ Oaat(unchecked((uint)z)))
                == GameMath.oaatHashU(x, y, z)) oaat++;
        }
        c.Eq(20000, murmur, "the shader's MurmurHash3 is the game's at every position tried");
        c.Eq(20000, mods, "its never-negative remainder is GameMath.Mod's");
        c.Eq(20000, oaat, "its top-soil hash is the game's oaatHashU");
    }

    static void RegistryWritesVariationRows(Check c)
    {
        static TextureAtlasPosition Rect(float x1, byte page = 0) => new()
        {
            atlasTextureId = 5, atlasNumber = page, x1 = x1, y1 = 0.1f, x2 = x1 + 0.01f, y2 = 0.11f,
        };
        TextureAtlasPosition[] rock = { Rect(0.1f), Rect(0.2f), Rect(0.3f), Rect(0.4f) };
        TextureAtlasPosition[] mixedPages = { Rect(0.5f), Rect(0.6f, page: 1) };
        TextureAtlasPosition[] ripple = Enumerable.Range(0, 16).Select(i => Rect(0.01f * i)).ToArray();
        var registry = new LodBlockTextureRegistry(block => block.BlockId switch
        {
            1 => new(rock[0], null, 0x00102030, 0x00102030, Variation: new(0, rock, rock, rock)),
            2 => new(rock[0], null, 0x00102030, 0x00102030, Variation: new(
                LodBlockTextureRegistry.FlagJsonTop | LodBlockTextureRegistry.FlagHashHeight,
                Choices: 4, Quarters: new[] { 0, 1, 2, 3 })),
            3 => new(rock[0], null, 0x00102030, 0x00102030, Variation: new(0, mixedPages)),
            6 => new(rock[0], null, 0x00102030, 0x00102030, Variation: new(0, rock,
                new[] { Rect(0.7f), Rect(0.71f) }, new[] { Rect(0.8f), Rect(0.81f) })),
            5 => new(rock[0], null, 0x00102030, 0x00102030, Variation: new(LodBlockTextureRegistry.FlagTiled,
                ripple, ripple, ripple, TileWidth: 4, TileTurn: 1)),
            _ => new(rock[0], null, 0x00102030, 0x00102030),
        });

        const int f = LodBlockTextureRegistry.FloatsPerSlot;
        c.Eq(12, LodBlockTextureRegistry.RowsPerSlot, "ten texture rows and two variation rows per slot");
        c.Eq(LodBlockTextureRegistry.RowsPerSlot + LodBlockTextureRegistry.PoolRows,
            LodBlockTextureRegistry.TableRows, "the pool sits under the slot rows");

        int stone = registry.SlotFor(new Block { BlockId = 1 }, 0x00AABBCC);
        int sand = registry.SlotFor(new Block { BlockId = 2 }, 0x00AABBCC);
        int odd = registry.SlotFor(new Block { BlockId = 3 }, 0x00AABBCC);
        int plain = registry.SlotFor(new Block { BlockId = 4 }, 0x00AABBCC);
        int faced = registry.SlotFor(new Block { BlockId = 6 }, 0x00AABBCC);
        int wavy = registry.SlotFor(new Block { BlockId = 5 }, 0x00AABBCC);
        IReadOnlyList<float> t = registry.Table;
        IReadOnlyList<float> pool = registry.Pool;

        c.Eq(0f * 16 + 3, t[stone * f + 41], "the top's four pictures start the pool (count less one)");
        c.Eq(0f * 16 + 3, t[stone * f + 42], "walls wearing the top's pictures share its run");
        c.Eq(0f * 16 + 3, t[stone * f + 43], "on both axes");
        c.Eq(8f * 16 + 1, t[faced * f + 42], "a wall with pictures of its own takes its own run");
        c.Eq(10f * 16 + 1, t[faced * f + 43], "and the other axis another");
        c.Eq(0.3f, pool[2 * 4], "the pool keeps the engine's order");
        c.Eq((float)(LodBlockTextureRegistry.FlagJsonTop | LodBlockTextureRegistry.FlagHashHeight),
            t[sand * f + 40], "a JSON cube carries its flags");
        c.Eq(4f, t[sand * f + 44], "and how many variants its hash picks among");
        c.Eq(4f, t[sand * f + 45], "and how many shapes");
        c.Eq((float)(0 | 1 << 2 | 2 << 4 | 3 << 6), t[sand * f + 46], "two bits of quarter turn per shape");
        c.Eq(0f, t[odd * f + 41], "a face with a picture on another page keeps its one texture");
        c.Eq(1, registry.AlternatesRefused, "and is counted");
        for (int i = 40; i < 48; i++)
            c.Eq(0f, t[plain * f + i], "a block that never varies leaves its variation rows empty");
        c.Eq(12f * 16 + 15, t[wavy * f + 41], "sixteen tiles fit one run");
        c.Eq(t[wavy * f + 41], t[wavy * f + 42], "and every face of a tiled cube shares it");
        c.Eq(t[wavy * f + 41], t[wavy * f + 43], "on both wall axes");
        c.Eq((float)LodBlockTextureRegistry.FlagTiled, t[wavy * f + 40], "a tiled block carries the tiled flag");
        c.Eq(4f * 4 + 1, t[wavy * f + 47], "and its tile width and the texture's turn");
        c.Eq(28, registry.AlternatesAccepted, "only the accepted pictures fill the pool, shared runs once");
    }

    static void RegistryExposesTopMeanRgb(Check c)
    {
        static TextureAtlasPosition Rect(float x1) => new()
        {
            atlasTextureId = 5, atlasNumber = 0, x1 = x1, y1 = 0.1f, x2 = x1 + 0.01f, y2 = 0.11f,
        };
        // StoredColor packs R in low byte, G in byte 1, B in byte 2 (LodBlockTextureRegistry.Channels).
        const int snowMean = (229) | (228 << 8) | (248 << 16);
        const int darkMean = (1) | (2 << 8) | (3 << 16);
        var registry = new LodBlockTextureRegistry(block => block.BlockId switch
        {
            1 => new(Rect(0.1f), null, snowMean, snowMean),
            2 => new(Rect(0.2f), null, darkMean, darkMean),
            _ => default,
        });

        c.False(registry.TryGetTopMeanRgb(0, out _, out _, out _), "slot 0 has no top mean");
        c.False(registry.TryGetTopMeanRgb(-1, out _, out _, out _), "negative slots have no top mean");
        c.False(registry.TryGetTopMeanRgb(1, out _, out _, out _), "unallocated slots have no top mean");

        int snowSlot = registry.SlotFor(new Block { BlockId = 1 }, snowMean);
        int darkSlot = registry.SlotFor(new Block { BlockId = 2 }, darkMean);
        int f = LodBlockTextureRegistry.FloatsPerSlot;

        c.True(registry.TryGetTopMeanRgb(snowSlot, out float sr, out float sg, out float sb),
            "allocated snow slot returns its row-2 mean");
        c.Eq(registry.Table[snowSlot * f + 8], sr, "snow top mean R matches row 2 exactly");
        c.Eq(registry.Table[snowSlot * f + 9], sg, "snow top mean G matches row 2 exactly");
        c.Eq(registry.Table[snowSlot * f + 10], sb, "snow top mean B matches row 2 exactly");

        c.True(registry.TryGetTopMeanRgb(darkSlot, out float dr, out float dg, out float db),
            "dark slot returns its floored row-2 mean");
        c.Eq(0.02f, dr, "row-2 floor of 0.02 survives in TryGetTopMeanRgb R");
        c.Eq(0.02f, dg, "row-2 floor of 0.02 survives in TryGetTopMeanRgb G");
        c.Eq(0.02f, db, "row-2 floor of 0.02 survives in TryGetTopMeanRgb B");
        c.Eq(1, registry.TopAlternateCount(snowSlot), "plain slot reports 1 top picture");
        c.Eq(0, registry.TopAlternateCount(0), "slot 0 reports 0 top pictures");

        TextureAtlasPosition[] sixSnow = Enumerable.Range(0, 6).Select(i => Rect(0.3f + 0.01f * i)).ToArray();
        var altReg = new LodBlockTextureRegistry(_ => new(sixSnow[0], null, snowMean, snowMean,
            Variation: new(0, sixSnow, sixSnow, sixSnow)));
        int multiSnow = altReg.SlotFor(new Block { BlockId = 10 }, snowMean);
        c.Eq(6, altReg.TopAlternateCount(multiSnow), "six-alternate snow slot reports 6 top pictures");

        registry.Clear();
        c.False(registry.TryGetTopMeanRgb(snowSlot, out _, out _, out _),
            "cleared registry no longer reports old slot means");
        c.Eq(0, registry.TopAlternateCount(snowSlot), "cleared registry reports 0 top pictures");
    }

    static void SandTurnsAreQuarterTurns(Check c)
    {
        var cube = new AssetLocation("game", "block/basic/cube");
        var sand = new CompositeShape
        {
            Base = cube,
            Alternates = new[]
            {
                new CompositeShape { Base = cube, rotateY = 90 },
                new CompositeShape { Base = cube, rotateY = 180 },
                new CompositeShape { Base = cube, rotateY = 270 },
            },
        };
        int[]? turns = VintageHorizonsModSystem.CubeQuarterTurns(sand);
        c.True(turns != null && turns.SequenceEqual(new[] { 0, 1, 2, 3 }),
            "sand's shapes are the base, then a quarter, half and three-quarter turn");

        var tilted = new CompositeShape
        {
            Base = cube,
            Alternates = new[] { new CompositeShape { Base = cube, rotateX = 90 } },
        };
        c.True(VintageHorizonsModSystem.CubeQuarterTurns(tilted) == null,
            "a turn about another axis is not a top turned in place");
        var slab = new CompositeShape { Base = new AssetLocation("game", "block/basic/slab/slab-down") };
        c.True(VintageHorizonsModSystem.CubeQuarterTurns(slab) == null, "a shape that is not the cube is left alone");
    }
}
