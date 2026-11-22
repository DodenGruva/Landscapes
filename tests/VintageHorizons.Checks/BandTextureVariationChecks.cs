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
        RegistryWritesVariationRows(c);
        SandTurnsAreQuarterTurns(c);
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
        c.True(body.Contains("texelFetch(blockTable, ivec2(vhBlockSlot, 10), 0)", StringComparison.Ordinal)
            && body.Contains("texelFetch(blockTable, ivec2(vhBlockSlot, 11), 0)", StringComparison.Ordinal),
            "the shader reads the variation rows");
        c.True(body.Contains("max(mipWanted - groundTextureDetail, 0.0)", StringComparison.Ordinal),
            "band ground samples at its own detail");
        c.True(inputs.Contains("uniform float groundTextureDetail;", StringComparison.Ordinal)
            && renderer.Contains("prog.Uniform(\"groundTextureDetail\"", StringComparison.Ordinal),
            "the ground detail is declared and uploaded");
        c.True(body.Contains("vhAcross = sectionLocal.xz;", StringComparison.Ordinal)
            && !body.Contains("? terrainPos.xz", StringComparison.Ordinal),
            "the band's tile coordinate is section-local, not the rounded world position");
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
        var registry = new LodBlockTextureRegistry(block => block.BlockId switch
        {
            1 => new(rock[0], null, 0x00102030, 0x00102030, Variation: new(0, rock, rock, rock)),
            2 => new(rock[0], null, 0x00102030, 0x00102030, Variation: new(
                LodBlockTextureRegistry.FlagJsonTop | LodBlockTextureRegistry.FlagHashHeight,
                Choices: 4, Quarters: new[] { 0, 1, 2, 3 })),
            3 => new(rock[0], null, 0x00102030, 0x00102030, Variation: new(0, mixedPages)),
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
        IReadOnlyList<float> t = registry.Table;
        IReadOnlyList<float> pool = registry.Pool;

        c.Eq(0f * 16 + 4, t[stone * f + 41], "the top's four pictures start the pool");
        c.Eq(4f * 16 + 4, t[stone * f + 42], "each wall axis takes a run of its own");
        c.Eq(8f * 16 + 4, t[stone * f + 43], "and the other axis another");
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
        c.Eq(12, registry.AlternatesAccepted, "only the accepted pictures fill the pool");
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
