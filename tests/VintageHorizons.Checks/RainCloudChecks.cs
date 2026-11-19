using System.Reflection;
using System.Runtime.CompilerServices;
using FluffyClouds;
using HarmonyLib;
using Vintagestory.GameContent;
using VintageHorizons.Render;
using CloudTile = FluffyClouds.CloudTile;

namespace VintageHorizons.Checks;

/// <summary>
/// Storm clouds use the published world-space precipitation, the next cloud map placement,
/// and the game's easing.
/// </summary>
public static class RainCloudChecks
{
    public static void Run(Check c)
    {
        GameMembers(c);
        Intensity(c);
        Projection(c);
        PublishedFieldPass(c);
        Floors(c);
        EasingIsTheGames(c);
    }

    static void GameMembers(Check c)
    {
        Type map = typeof(CloudRendererMap);
        c.True(AccessTools.DeclaredMethod(map, RainClouds.PassMethodName, new[] { typeof(int) }) is { } pass
                && pass.GetParameters()[0].Name == "changeSpeed",
            "the game's tile pass still takes changeSpeed, which the postfix reads by name");
        c.True(AccessTools.Field(map, "Tiles")?.FieldType == typeof(CloudTile[]), "the map still holds its tiles in Tiles");
        foreach (string name in new[] { "TargetThickness", "TargetCloudOpaquenes", "TargetBrightnes", "TargetThinCloudMode",
                     "SelfThickness", "CloudOpaqueness", "Brightness", "ThinCloudMode", "GridXOffset", "GridZOffset" })
            c.True(typeof(CloudTile).GetField(name, BindingFlags.Public | BindingFlags.Instance)?.FieldType == typeof(short),
                $"CloudTile.{name} is still a short");
    }

    static void Intensity(Check c)
    {
        CloudLook look = CloudLook.Default;
        c.Eq(default(RainClouds.Response), RainClouds.ForAmount(0.02f, look), "the cutoff gets no extra cloud");
        var light = RainClouds.ForAmount(0.05f, look);
        var moderate = RainClouds.ForAmount(0.3f, look);
        var heavy = RainClouds.ForAmount(0.75f, look);
        var full = RainClouds.ForAmount(1f, look);
        c.True(light.Coverage > 0.5f && light.Thickness > 0.2f, "light precipitation has a source cloud");
        c.True(light.Coverage < moderate.Coverage && moderate.Coverage < heavy.Coverage && heavy.Coverage < full.Coverage,
            "cloud cover keeps increasing above the old 0.15 saturation");
        c.True(light.Thickness < moderate.Thickness && moderate.Thickness < heavy.Thickness && heavy.Thickness < full.Thickness,
            "cloud thickness keeps increasing above the old 0.15 saturation");
        c.True(light.Darkening < moderate.Darkening && moderate.Darkening < heavy.Darkening && heavy.Darkening < full.Darkening,
            "heavier precipitation can dim the cloud more");
        c.Eq(RainClouds.MaxDarkening, full.Darkening, "full precipitation still has a capped brightness reduction");
        c.Eq(heavy with { Coverage = 0f }, RainClouds.ForAmount(0.75f, look with { StormCoverage = 0 }),
            "turning off extra coverage only affects coverage");
        c.Eq(heavy with { Thickness = 0f, FlatteningReduction = 0f }, RainClouds.ForAmount(0.75f, look with { StormThickness = 0 }),
            "turning off extra thickness only affects cloud shape");
        c.Eq(heavy with { Darkening = 0f }, RainClouds.ForAmount(0.75f, look with { StormDarkening = 0 }),
            "turning off darkening preserves the shape response");
        c.Eq(default(RainClouds.Response), RainClouds.ForAmount(1f, look with { RainClouds = 0 }), "the master dial stops all enhancement");

        var legacy = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>("{}")!;
        c.True(legacy.FarCloudsStormCoverage == 1f && legacy.FarCloudsStormThickness == 1f
            && legacy.FarCloudsStormDarkening == 1f, "existing configs get the new default storm controls");
    }

    static void Projection(Check c)
    {
        c.Eq(530.0, RainClouds.TileCentre(10, 5, 0, 20, 50), "an even map places offset zero half a tile past the origin");
        c.Eq(505.0, RainClouds.TileCentre(10, 5, 0, 21, 50), "an odd map centres offset zero on the map");
        c.Eq(530.0, RainClouds.TileCentre(10, 55, 1, 20, 50), "a whole wind tile moves into the committed state");
        c.Eq(-105.0, RainClouds.TileCentre(-2, -55, -1, 21, 50), "negative world and wind offsets preserve placement");
        c.Eq(RainClouds.TileCentre(10, 5, 0, 20, 50), RainClouds.TileCentre(11, 5, 0, 20, 50) - 50,
            "the same world tile is sampled after a grid recenter");
    }

    static void PublishedFieldPass(Check c)
    {
        var map = (CloudRendererMap)RuntimeHelpers.GetUninitializedObject(typeof(CloudRendererMap));
        map.CloudTileLength = 20;
        AccessTools.Property(typeof(CloudRendererMap), "CloudTileSize").SetValue(map, 50);
        map.offThreadState = new();
        map.committedState = new();
        AccessTools.Field(typeof(CloudRendererMap), "cloudStateLock").SetValue(map, new object());
        AccessTools.Field(typeof(CloudRendererMap), "windOffsetX").SetValue(map, 30d);
        CloudTile[] tiles = [Tile(-1), Tile(0), Tile(1), Tile(2)];
        var cells = new FarRainTable.Cell[16];
        cells[0] = new(0.05f, 0.55f, 110, default, default, EnumPrecipitationType.Rain, true);
        cells[1] = cells[0] with { Amount = 0.75f, Type = EnumPrecipitationType.Snow };
        cells[2] = cells[0] with { Amount = 0.45f, Type = EnumPrecipitationType.Hail };
        cells[3] = cells[0] with { Amount = 0.01f };
        var snapshot = new FarRainTable.Result(new(4, 0, 0), 1, 0, 0, default, cells, new byte[32], 1, 3, 0);
        var table = new FarRainTable();
        AccessTools.Field(typeof(FarRainTable), "latest").SetValue(table, snapshot);

        var log = new CaptureLogger();
        bool enabled = FarClouds.Enabled;
        try
        {
            FarClouds.Apply(null!, true, FarClouds.ReachBlocks);
            RainClouds.Install(log, typeof(CloudRendererMap));
            c.True(RainClouds.Installed, "Harmony can install both cloud pass hooks on the game assembly");
            if (!RainClouds.Installed) return;

            RainClouds.UseWeatherField(new object(), table);
            RainClouds.BeforePass(map, tiles, out var wrongWorld);
            c.False(wrongWorld.HasValue, "the cloud pass cannot use the field from a different map");
            RainClouds.UseWeatherField(map, table);
            RainClouds.BeforePass(map, tiles, out var pass);
            c.True(pass.HasValue && ReferenceEquals(snapshot, pass.Value.Field), "a pass captures the published weather revision");
            table.Reset();
            RainClouds.AfterPass(tiles, 32, pass);
            c.True(tiles[0].TargetThickness > 1000 && tiles[0].SelfThickness == 1032,
                "rendered wind placement selects the light rain cell and eases from the pre-pass value");
            c.True(tiles[1].TargetThickness > tiles[2].TargetThickness && tiles[2].TargetThickness > tiles[0].TargetThickness,
                "the same snapshot builds thicker clouds for stronger snow and hail cells");
            c.Eq((short)1000, tiles[3].TargetThickness, "trace amounts leave the game's cloud alone");
            c.Near(RainClouds.Cover(tiles[1].CloudOpaqueness, tiles[1].SelfThickness), RainClouds.PlayerCover,
                1e-6, "cloud shadows use the centre tile after storm easing");
            RainClouds.BeforePass(map, tiles, out var reset);
            c.False(reset.HasValue, "the next pass cannot use a cleared snapshot");
        }
        finally
        {
            RainClouds.ReleaseWeatherField(table);
            RainClouds.Uninstall();
            FarClouds.Apply(null!, enabled, FarClouds.ReachBlocks);
        }

        static CloudTile Tile(short x) => new()
        {
            GridXOffset = x, SelfThickness = 1000, TargetThickness = 1000,
            CloudOpaqueness = 1000, TargetCloudOpaquenes = 1000
        };
    }

    static void Floors(Check c)
    {
        c.Eq((short)(RainClouds.ThicknessFloor * 32767f), RainClouds.Floor(100, RainClouds.ThicknessFloor),
            "a thin tile is raised to the rain cloud's thickness");
        c.Eq((short)32000, RainClouds.Floor(32000, RainClouds.ThicknessFloor), "a thicker one keeps its own");
        c.True(RainClouds.Cover(32767, 32767) == 1f && RainClouds.Cover(0, 32767) == 0f,
            "cover is cloudmap.fsh's opacity, solid at full opaqueness and empty at none");
    }

    static void EasingIsTheGames(Check c)
    {
        MethodInfo lerp = AccessTools.DeclaredMethod(typeof(CloudRendererMap), "LerpTileValue")!;
        var map = (CloudRendererMap)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CloudRendererMap));
        bool same = true;
        foreach (int target in new[] { 0, 500, 16000, 32767 })
        foreach (int current in new[] { 0, 499, 20000, 32767 })
        foreach (int speed in new[] { 1, 32, 32767 })
        {
            short game = (short)lerp.Invoke(map, new object[] { target, current, speed })!;
            if (game != RainClouds.Ease(target, current, speed)) same = false;
        }
        c.True(same, "a raised tile eases toward its target exactly as the game eases any tile");
    }
}
