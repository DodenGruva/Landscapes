using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Vintagestory.GameContent;
using Vintagestory.API.Common;
using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Rain shafts (0.5.3): the rain table is the game's precipitation at each world tile's centre, snow
/// takes over below the game's rain-to-snow temperature, and the shader is wired to what the
/// renderer sets. The standalone OpenGL check exercises the actual shader.
/// </summary>
public static class FarRainChecks
{
    public static void Run(Check c)
    {
        Precipitation(c);
        ParticleRule(c);
        PublishedField(c);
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

    static void ParticleRule(Check c)
    {
        var source = new FarRainTable.Input(127, FarRainTable.HeightSource.VanillaRainMap,
            FarRainTable.ClimateSource.VanillaMap, 4f, 0.6f, EnumPrecipitationType.Auto, 4f, true);
        c.False(FarRainTable.CreateCell(source, 0.51999f).DrawsRain, "a trace of precipitation emits no droplets");
        c.True(FarRainTable.CreateCell(source, 0.52001f).DrawsRain, "just above 0.02, Auto at the snow threshold becomes rain");
        c.False(FarRainTable.CreateCell(source with { Temperature = 3.9f }, 1f).DrawsRain,
            "Auto below the local threshold is snow even in heavy precipitation");
        c.False(FarRainTable.CreateCell(source with { Type = EnumPrecipitationType.Hail, Temperature = 20f }, 1f).DrawsRain,
            "an explicit hail event stays hail in warm air");
        c.True(FarRainTable.CreateCell(source with { Type = EnumPrecipitationType.Rain, Temperature = -10f }, 1f).DrawsRain,
            "an explicit rain event stays rain in cold air");
        c.Near(0.1, FarRainTable.PlayerAmount(0.1f, 111, 110), 1e-6, "local precipitation uses the game's amount");
        c.Near(0.01, FarRainTable.PlayerAmount(0.1f, 6010, 110), 1e-6, "vanilla high-altitude particle reduction");
    }

    static void PublishedField(Check c)
    {
        var grid = FarRainTable.Grid.Around(-0.1, 550, 2);
        float forced = 0.0201f; // Its encoded amount rounds down, its eligibility must remain intact.
        var revision = new FarRainTable.WeatherRevision(forced, 0);
        var weather = (WeatherSystemClient)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSystemClient));
        var input = new FarRainTable.Input(230, FarRainTable.HeightSource.CachedTerrain,
            FarRainTable.ClimateSource.VanillaMap, 10f, 0.6f, EnumPrecipitationType.Auto, 4f, false);
        FarRainTable.Input[] cells = [input, input with { Type = EnumPrecipitationType.Snow }, input, input];
        var first = FarRainTable.Build(grid, 1, 1000, 2.0, revision, cells, null, 110, weather);
        c.Eq(3, first.RainyTiles, "only eligible rain is counted");
        c.True(first.TryAt(-0.1, 525, out var snowy, out var centre) && centre == (-25, 525),
            "the negative world cell uses floor coordinates and the published centre");
        c.Eq(EnumPrecipitationType.Snow, snowy.Type, "the snapshot preserves explicit precipitation type");
        c.Eq(230, snowy.Y, "the snapshot preserves the sample height");
        c.Eq((byte)5, first.Texels[0], "amount is kept separately from rain eligibility");
        c.Eq((byte)255, first.Texels[1], "quantization cannot erase an eligible light rain column");
        c.Eq((byte)0, first.Texels[3], "snow is not uploaded as eligible rain");
        var second = FarRainTable.Build(grid, 1, 1010, 2.0, revision with { Override = 0 },
            cells, null, 110, weather);
        c.Eq(0, second.RainyTiles, "zero override produces a dry field");
        c.Eq((byte)255, first.Texels[1], "building a new field does not overwrite the published data");
        c.True(first.IsCurrent(grid, 1, revision, 2.001), "small calendar advance preserves a field");
        c.False(first.IsCurrent(grid, 1, revision, 3), "a clock jump rejects stale weather");
        c.False(first.IsCurrent(grid, 2, revision, 2), "a world change rejects the old field");
        c.False(first.IsCurrent(grid, 1, revision with { Override = 0 }, 2), "an override change expires the old field");
        c.False(first.IsCurrent(grid with { OriginTileX = 80 }, 1, revision, 2), "a teleport expires the old footprint");
        c.False(first.IsCurrent(grid with { Width = 20 }, 1, revision, 2), "a grid rebuild expires the old footprint");
    }

    static void Schedule(Check c)
    {
        c.True(FarRainTable.Due(0, null), "the first table is due at once, even at time zero");
        c.True(FarRainTable.Due(long.MaxValue / 2, null), "and at any later time");
        c.False(FarRainTable.Due(5000, 4000), "the next waits out the refresh");
        c.True(FarRainTable.Due(4000 + FarRainTable.RefreshMs, 4000), "and is due when it has passed");
    }

    static void ShaderWiring(Check c)
    {
        string shaders = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaders");
        string march = File.ReadAllText(Path.Combine(shaders, "lodrainshafts.fsh"));
        string draw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.RainShafts.cs"));
        string marchDraw = draw[draw.IndexOf("IShaderProgram p = rainShaftProg;", StringComparison.Ordinal)
            ..draw.IndexOf("GL.DrawArrays", StringComparison.Ordinal)];
        var set = Regex.Matches(marchDraw, "(?:Uniform|UniformMatrix|BindTexture2D)\\(\"(\\w+)\"")
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        var declared = Regex.Matches(march, "uniform\\s+\\w+\\s+(\\w+)\\s*;").Select(m => m.Groups[1].Value).ToHashSet();
        List<string> missing = set.Where(name => !declared.Contains(name)).ToList();
        c.True(set.Count > 0 && missing.Count == 0,
            $"every rain column uniform the renderer sets is declared ({set.Count} set"
            + (missing.Count == 0 ? ")" : "; missing " + string.Join(", ", missing) + ")"));
        List<string> unset = declared.Where(name => !set.Contains(name)).ToList();
        c.True(unset.Count == 0, "and every uniform it declares is set" + (unset.Count == 0 ? "" : ": " + string.Join(", ", unset)));
        c.True(march.All(ch => ch < 128), "the column shader is plain ASCII");
        // Owner, dev.10: a dither keyed to screen pixels stays on the screen while the world moves.
        c.False(Regex.IsMatch(march, @"Hash\s*\(\s*vec\d\s*\(\s*gl_FragCoord"),
            "the march has no dither keyed to screen pixels");
        string seamFog = File.ReadAllText(Path.Combine(shaders, "lodsilhouettefogvolume.fsh"));
        c.False(Regex.IsMatch(seamFog, @"Hash\s*\(\s*vec\d\s*\(\s*gl_FragCoord"),
            "nor has the seam fog: its splotchy shimmer was the same screen-keyed dither (owner, 2026-11-17)");

    }
}
