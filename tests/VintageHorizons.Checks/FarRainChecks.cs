using System.Text.RegularExpressions;
using Vintagestory.API.Common;
using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Rain shafts (0.5.3): the rain table is the game's precipitation at each world tile's centre, snow
/// takes over below the game's rain-to-snow temperature, and the shader is wired to what the
/// renderer sets: every uniform the draw sets is declared, and the rebuild is the seam fog's own.
/// There is no GLSL compiler here, so the shader itself is only read.
/// </summary>
public static class FarRainChecks
{
    public static void Run(Check c)
    {
        Precipitation(c);
        Snow(c);
        TableLaysOutWorldTiles(c);
        Wrapping(c);
        Schedule(c);
        ShaderWiring(c);
    }

    static void Precipitation(Check c)
    {
        c.Eq(0f, FarRainTable.Precipitation(0.3f), "below half way there is rain cloud but no rain");
        c.Eq(0f, FarRainTable.Precipitation(0.5f), "exactly half way is still dry, as in the game");
        c.Near(0.25, FarRainTable.Precipitation(0.75f), 1e-6, "above it, the excess is the rain");
        c.Eq(1f, FarRainTable.Precipitation(2.5f), "and it tops out at one");
    }

    static void Snow(Check c)
    {
        // Raw temperatures for 10 degrees and -5 degrees at the judged height.
        int Warm(float degrees) => Climate.DescaleTemperature(degrees) + (int)MathF.Ceiling(FarRainTable.SnowJudgedAboveSea / 1.5f);
        c.Eq(0f, FarRainTable.SnowShare(Warm(10f)), "ten degrees falls as rain");
        c.Eq(1f, FarRainTable.SnowShare(Warm(-5f)), "five below falls as snow");
        float previous = 2f;
        bool falling = true;
        for (int t = 0; t < 256; t++)
        {
            float share = FarRainTable.SnowShare(t);
            if (share > previous + 1e-6f) falling = false;
            previous = share;
        }
        c.True(falling, "snow gives way to rain steadily as it warms");
    }

    static void TableLaysOutWorldTiles(Check c)
    {
        const int width = 6;
        var texels = new byte[width * width * 2];
        var asked = new List<(int X, int Z)>();
        FarRainTable.ComputeInto(texels, width, -3, 10,
            (x, z) => { asked.Add((x, z)); return (x < 0 ? 200f : 30f, 100f); },
            (rawRainfall, x, z) => x < 0 ? 1.0f : 0.2f,
            out int rainy, out float heaviest);
        c.Eq(width * width, asked.Count, "one climate read per tile");
        c.True(asked[0] == (-3 * 50 + 25, 10 * 50 + 25) && asked[1] == (-2 * 50 + 25, 10 * 50 + 25)
                && asked[width] == (-3 * 50 + 25, 11 * 50 + 25),
            "at each world tile's centre, X fastest, from the origin tile");
        c.Eq(3 * width, rainy, "the three western columns are rainy");
        c.Near(0.5, heaviest, 1e-6, "with the game's precipitation for cloudness one");
        c.True(texels[0] == 128 && texels[1] == 0, "a warm rainy tile is rain");
        c.True(texels[2 * 3] == 0 && texels[2 * 3 + 1] == 0, "a dry tile holds nothing, not even its snow share");
    }

    static void Schedule(Check c)
    {
        c.True(FarRainTable.Due(0, null), "the first table is due at once, even at time zero");
        c.True(FarRainTable.Due(long.MaxValue / 2, null), "and at any later time");
        c.False(FarRainTable.Due(5000, 4000), "the next waits out the refresh");
        c.True(FarRainTable.Due(4000 + FarRainTable.RefreshMs, 4000), "and is due when it has passed");
    }

    static void Wrapping(Check c)
    {
        double period = LodTerrainRenderer.RainNoiseWrapBlocks;
        c.Near(5.0, LodTerrainRenderer.RainWrap(-period + 5, period), 1e-9, "a negative coordinate wraps onto the period");
        c.Near(5.0, LodTerrainRenderer.RainWrap(3 * period + 5, period), 1e-9, "and a large one too");
        c.True(LodTerrainRenderer.RainNoiseScales.All(scale => period % scale == 0),
            "the camera wraps on whole cells of every noise scale");
        string shader = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
            "dodenslandscapes", "shaders", "lodrainshafts.fsh"));
        c.True(LodTerrainRenderer.RainNoiseScales.All(scale => shader.Contains($"/ {scale:0}.0", StringComparison.Ordinal))
                && shader.Contains($"/ {LodTerrainRenderer.RainNoiseFallCellBlocks:0}.0", StringComparison.Ordinal),
            "and those are the scales the shader uses");
        c.Eq(0f, LodTerrainRenderer.RainFallWrapBlocks % LodTerrainRenderer.RainNoiseFallCellBlocks,
            "and the fall on whole cells");
    }

    static void ShaderWiring(Check c)
    {
        string shaders = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaders");
        string march = File.ReadAllText(Path.Combine(shaders, "lodrainshafts.fsh"));
        string draw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.RainShafts.cs"));
        string marchDraw = draw[draw.IndexOf("IShaderProgram p = rainShaftProg;", StringComparison.Ordinal)
            ..draw.IndexOf("p = rainUpsampleProg;", StringComparison.Ordinal)];
        var set = Regex.Matches(marchDraw, "(?:Uniform|UniformMatrix|BindTexture2D)\\(\"(\\w+)\"")
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        var declared = Regex.Matches(march, "uniform\\s+\\w+\\s+(\\w+)\\s*;").Select(m => m.Groups[1].Value).ToHashSet();
        List<string> missing = set.Where(name => !declared.Contains(name)).ToList();
        c.True(set.Count >= 20 && missing.Count == 0,
            $"every uniform the march sets is declared in lodrainshafts.fsh ({set.Count} set"
            + (missing.Count == 0 ? ")" : "; missing " + string.Join(", ", missing) + ")"));
        List<string> unset = declared.Where(name => !set.Contains(name)).ToList();
        c.True(unset.Count == 0, "and every uniform it declares is set" + (unset.Count == 0 ? "" : ": " + string.Join(", ", unset)));
        c.True(march.Contains("layout(location = 0) out vec4 outFog;", StringComparison.Ordinal)
                && march.Contains("layout(location = 1) out float outDistance;", StringComparison.Ordinal),
            "the march writes what the rebuild reads: premultiplied colour and the ray's length");
        c.True(march.All(ch => ch < 128), "the march is plain ASCII");
        // Owner, dev.10: a dither keyed to screen pixels stays on the screen while the world moves.
        c.False(Regex.IsMatch(march, @"Hash\s*\(\s*vec\d\s*\(\s*gl_FragCoord"),
            "the march has no dither keyed to screen pixels");
        string seamFog = File.ReadAllText(Path.Combine(shaders, "lodsilhouettefogvolume.fsh"));
        c.False(Regex.IsMatch(seamFog, @"Hash\s*\(\s*vec\d\s*\(\s*gl_FragCoord"),
            "nor has the seam fog: its splotchy shimmer was the same screen-keyed dither (owner, 2026-11-17)");

        static string Body(string source) => source[source.IndexOf("uniform sampler2D sceneDepth;", StringComparison.Ordinal)..];
        string fogUpsample = File.ReadAllText(Path.Combine(shaders, "lodsilhouettefogupsample.fsh")).Replace("\r\n", "\n");
        string rainUpsample = File.ReadAllText(Path.Combine(shaders, "lodrainupsample.fsh")).Replace("\r\n", "\n");
        c.Eq(Body(fogUpsample), Body(rainUpsample), "the shafts' rebuild is the seam fog's own, line for line");
    }
}
