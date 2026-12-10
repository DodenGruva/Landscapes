using System.Reflection;
using System.Runtime.CompilerServices;
using FluffyClouds;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.GameContent;
using VintageHorizons.Render;
using CloudTile = FluffyClouds.CloudTile;
using PrecipitationCode = VintageHorizons.Render.FarRainTable.PrecipitationCode;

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
        DualBrightness(c);
    }

    static void GameMembers(Check c)
    {
        Type map = typeof(CloudRendererMap);
        c.True(AccessTools.DeclaredMethod(map, RainClouds.PassMethodName, new[] { typeof(int) }) is { } pass
                && pass.GetParameters()[0].Name == "changeSpeed",
            "the game's tile pass still takes changeSpeed, which the postfix reads by name");
        c.True(AccessTools.Field(map, "Tiles")?.FieldType == typeof(CloudTile[]), "the map still holds its tiles in Tiles");
        c.True(AccessTools.DeclaredMethod(map, RainClouds.WriteMethodName, Type.EmptyTypes) is { IsPrivate: true } write
                && write.ReturnType == typeof(void), "the game's cloud upload is private void WriteTexture()");
        c.True(AccessTools.DeclaredField(map, RainClouds.LiftBufferName)?.FieldType == typeof(short[]),
            "the second cloud input texture still uploads a short buffer");
        c.True(AccessTools.DeclaredField(map, RainClouds.ProgramFieldName)?.FieldType == typeof(IShaderProgram),
            "the rendering map owns the shader program used to gate the upload");
        c.True(AccessTools.DeclaredMethod(map, "InitCloudTiles", [typeof(int)]) != null
                && AccessTools.DeclaredMethod(map, "MoveCloudTilesOffThread", [typeof(int), typeof(int)]) != null,
            "the game still rebuilds and rolls its tile grid");
        foreach (string name in new[] { "TargetThickness", "TargetCloudOpaquenes", "TargetBrightnes", "TargetThinCloudMode",
                     "SelfThickness", "CloudOpaqueness", "Brightness", "ThinCloudMode", "GridXOffset", "GridZOffset" })
            c.True(typeof(CloudTile).GetField(name, BindingFlags.Public | BindingFlags.Instance)?.FieldType == typeof(short),
                $"CloudTile.{name} is still a short");
    }

    static void Intensity(Check c)
    {
        CloudLook look = CloudLook.Default;
        c.Eq(default(RainClouds.Response), RainClouds.ForAmount(0.02f, PrecipitationCode.Rain, look), "the cutoff gets no extra cloud");
        var light = RainClouds.ForAmount(0.05f, PrecipitationCode.Rain, look);
        var moderate = RainClouds.ForAmount(0.3f, PrecipitationCode.Rain, look);
        var heavy = RainClouds.ForAmount(0.75f, PrecipitationCode.Rain, look);
        var full = RainClouds.ForAmount(1f, PrecipitationCode.Rain, look);
        c.True(light.Coverage > 0.5f && light.Thickness > 0.2f, "light precipitation has a source cloud");
        c.True(light.Coverage < moderate.Coverage && moderate.Coverage < heavy.Coverage && heavy.Coverage < full.Coverage,
            "cloud cover keeps increasing above the old 0.15 saturation");
        c.True(light.Thickness < moderate.Thickness && moderate.Thickness < heavy.Thickness && heavy.Thickness < full.Thickness,
            "cloud thickness keeps increasing above the old 0.15 saturation");
        c.True(light.VisibleDarkening < moderate.VisibleDarkening && moderate.VisibleDarkening < heavy.VisibleDarkening
                && heavy.VisibleDarkening < full.VisibleDarkening,
            "heavier precipitation can dim the cloud more");
        c.Eq(0.75f, full.VisibleDarkening, "full rain dims the visible cloud by 75% at the default");
        c.Eq(heavy with { Coverage = 0f }, RainClouds.ForAmount(0.75f, PrecipitationCode.Rain, look with { StormCoverage = 0 }),
            "turning off extra coverage only affects coverage");
        c.Eq(heavy with { Thickness = 0f, FlatteningReduction = 0f },
            RainClouds.ForAmount(0.75f, PrecipitationCode.Rain, look with { StormThickness = 0 }),
            "turning off extra thickness only affects cloud shape");
        c.Eq(heavy with { VisibleDarkening = 0f, RefDarkening = 0f },
            RainClouds.ForAmount(0.75f, PrecipitationCode.Rain, look with { StormDarkening = 0 }),
            "turning off darkening preserves the shape response");
        c.Eq(default(RainClouds.Response), RainClouds.ForAmount(1f, PrecipitationCode.Rain, look with { RainClouds = 0 }),
            "the master dial stops all enhancement");

        foreach (float master in new[] { 0f, 0.37f, 1f })
        foreach (float dial in new[] { 0f, 0.3f, 1f, 1.25f })
        foreach (float amount in new[] { 0.02001f, 0.05f, 0.3f, 0.75f, 1f })
        {
            float i = (amount - 0.02f) / 0.98f;
            float legacy = master * Math.Min(dial, 1f) * 0.18f * i;
            CloudLook settings = look with { RainClouds = master, StormDarkening = dial };
            var rain = RainClouds.ForAmount(amount, PrecipitationCode.Rain, settings);
            var hail = RainClouds.ForAmount(amount, PrecipitationCode.Hail, settings);
            var snow = RainClouds.ForAmount(amount, PrecipitationCode.Snow, settings);
            var unknown = RainClouds.ForAmount(amount, PrecipitationCode.Dry, settings);
            c.Eq(legacy, rain.RefDarkening, "the reference reproduces dev.63 and caps the dial at 100%");
            c.Eq(rain, hail, "hail and rain use the same response");
            c.Eq(snow, unknown, "unknown types follow the linear curve");
            c.Eq(legacy, snow.RefDarkening, "the reference is independent of precipitation type");
            c.Eq(master * dial * 0.75f * MathF.Pow(i, 0.72f), rain.VisibleDarkening, "rain follows the power curve");
            c.Eq(master * dial * 0.18f * i, snow.VisibleDarkening, "snow scales linearly through 125%");
            c.True(rain.VisibleDarkening >= legacy && snow.VisibleDarkening >= legacy, "the brightness delta stays nonnegative");
        }

        var legacyConfig = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>("{}")!;
        c.True(legacyConfig.FarCloudsStormCoverage == 1f && legacyConfig.FarCloudsStormThickness == 1f
            && legacyConfig.FarCloudsStormDarkening == 1f, "existing configs get the new default storm controls");
        var saved = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>("""{"FarCloudsStormDarkening":1.0}""",
            new System.Text.Json.JsonSerializerOptions { IncludeFields = true })!;
        c.Eq(1f, saved.ToCloudLook().StormDarkening, "a saved 1.0 stays at exactly 100%");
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
            c.True(RainClouds.WriteHookInstalled, "Harmony can install the paired cloud texture upload hooks");
            if (!RainClouds.Installed) return;

            RainClouds.UseWeatherField(new object(), table);
            RainClouds.BeforePass(map, tiles, out var wrongWorld);
            c.False(wrongWorld.HasValue, "the cloud pass cannot use the field from a different map");
            RainClouds.UseWeatherField(map, table);
            RainClouds.BeforePass(map, tiles, out var pass);
            c.True(pass.HasValue && ReferenceEquals(snapshot, pass.Value.Field), "a pass captures the published weather revision");
            c.True(pass?.Visible == null, "when the patch is unavailable, no visible brightness or lift is published");
            table.Reset();
            RainClouds.AfterPass(tiles, 32, pass);
            c.True(tiles[0].TargetThickness > 1000 && tiles[0].SelfThickness == 1032,
                "rendered wind placement selects the light rain cell and eases from the pre-pass value");
            c.True(tiles[1].TargetThickness > tiles[2].TargetThickness && tiles[2].TargetThickness > tiles[0].TargetThickness,
                "the same snapshot builds thicker clouds for stronger snow and hail cells");
            c.Eq((short)1000, tiles[3].TargetThickness, "trace amounts leave the game's cloud alone");
            foreach (int index in new[] { 0, 1, 2 })
            {
                float i = (cells[index].Amount - 0.02f) / 0.98f;
                c.Eq((short)(10000 * (1f - 0.18f * i)), tiles[index].TargetBrightnes,
                    "reference-only fallback drives the vanilla brightness target exactly as dev.63");
                c.Eq((short)9968, tiles[index].Brightness, "reference-only fallback applies the game's easing");
            }
            c.Near(RainClouds.Cover(tiles[1].CloudOpaqueness, tiles[1].SelfThickness), RainClouds.PlayerCover,
                1e-6, "cloud shadows use the centre tile after storm easing");
            RainClouds.BeforePass(map, tiles, out var reset);
            c.False(reset.HasValue, "the next pass cannot use a cleared snapshot");

            // Snap a second pass using the captured weather. The shared cells resolve both
            // amount and type, including the much stronger hail curve beside the snow.
            foreach (CloudTile tile in tiles) tile.TargetBrightnes = 10000;
            var visible = new RainClouds.VisibleBrightnessGrid(new short[16]);
            RainClouds.AfterPass(tiles, 32767, pass!.Value with { Visible = visible });
            c.True(visible.Difference(tiles[2]) > visible.Difference(tiles[0]) && visible.Difference(tiles[0]) > 0,
                "moderate hail and light rain darken differently from the same snapshot");
            c.True(visible.Difference(tiles[1]) == 0 && visible.Difference(tiles[3]) == 0,
                "snow at 100% and trace weather need no correction");
        }
        finally
        {
            RainClouds.ReleaseWeatherField(table);
            RainClouds.Uninstall();
            c.False(RainClouds.WriteHookInstalled, "uninstall removes the texture upload hook and readiness");
            FarClouds.Apply(null!, enabled, FarClouds.ReachBlocks);
        }

        static CloudTile Tile(short x) => new()
        {
            GridXOffset = x, SelfThickness = 1000, TargetThickness = 1000,
            CloudOpaqueness = 1000, TargetCloudOpaquenes = 1000,
            Brightness = 10000, TargetBrightnes = 10000
        };
    }

    static void DualBrightness(Check c)
    {
        var map = (CloudRendererMap)RuntimeHelpers.GetUninitializedObject(typeof(CloudRendererMap));
        map.CloudTileLength = 2;
        map.Tiles = [new() { GridXOffset = -1, GridZOffset = -1 }, new() { GridXOffset = -1 },
            new() { GridZOffset = -1 }, new()];
        AccessTools.Field(typeof(CloudRendererMap), "tempTiles").SetValue(map, new CloudTile[4]);
        var rain = map.Tiles[1];
        rain.Brightness = 32767;
        var dry = map.Tiles[2];
        short[] buffer = Enumerable.Repeat((short)77, 16).ToArray();
        var grid = new RainClouds.VisibleBrightnessGrid(buffer);

        short Step(float amount, PrecipitationCode type, float dial, int speed)
        {
            short previousReference = rain.Brightness;
            rain.TargetBrightnes = 32767;
            rain.Brightness = RainClouds.Ease(rain.TargetBrightnes, previousReference, speed);
            short target = rain.TargetBrightnes;
            if (amount > FarRainTable.DropletCutoff)
            {
                short[] previous = [rain.SelfThickness, rain.CloudOpaqueness, previousReference, rain.ThinCloudMode];
                target = RainClouds.ApplyTargets(rain,
                    RainClouds.ForAmount(amount, type, CloudLook.Default with { StormDarkening = dial }),
                    previous, speed);
            }
            grid.Advance(rain, target, previousReference, speed);
            grid.Fill(map.Tiles, map.CloudTileLength);
            return target;
        }

        short rainTarget = Step(1f, PrecipitationCode.Rain, 1f, 32767);
        short difference = (short)(rain.Brightness - rainTarget);
        c.Eq(difference, buffer[9], "the upload indexes G by the engine's Z-major texture order");
        c.Eq((short)0, buffer[5], "the dry tile's corresponding channel is clear even in a reused buffer");
        c.True(buffer.Where((_, index) => index % 4 != 1).All(value => value == 77),
            "only the unused green channel is written");

        map.MoveCloudTilesOffThread(1, 1);
        grid.Fill(map.Tiles, map.CloudTileLength);
        c.True(ReferenceEquals(rain, map.Tiles[2]) && ReferenceEquals(dry, map.Tiles[1]), "the real wind roll moves tile identity");
        c.Eq(difference, buffer[5], "the correction follows the same tile through a wrapped wind roll");
        c.Eq((short)0, buffer[9], "the newly occupying dry tile cannot inherit the old correction");
        c.True(ReferenceEquals(grid, RainClouds.VisibleBrightnessGrid.ForBuffer(grid, buffer, rainLift: true, hasField: false)),
            "a wind roll or a missing weather snapshot keeps the existing brightness history");

        short reference = rain.Brightness;
        short darkerTarget = Step(1f, PrecipitationCode.Hail, 1.25f, 32);
        c.Eq(reference, rain.Brightness, "going above 100% holds the dev.63 reference");
        c.True(darkerTarget < rainTarget, "the higher dial sets a darker visible target");
        c.Eq((short)(difference + 32), buffer[5], "the visible tile darkens by exactly one engine step");
        Step(1f, PrecipitationCode.Snow, 1f, 32);
        c.Eq(difference, buffer[5], "switching to snow eases the visible track back toward the reference");
        Step(0f, PrecipitationCode.Dry, 1f, 32);
        c.Eq((short)(reference + 32), rain.Brightness, "dry weather resumes the vanilla reference easing");
        c.Eq(difference, buffer[5], "both tracks brighten at the engine speed on the dry edge");
        Step(0f, PrecipitationCode.Dry, 1f, 32767);
        c.True(!grid.HasDifference && buffer[5] == 0, "convergence retires the tracked difference and clears the channel");

        Step(1f, PrecipitationCode.Snow, 1.25f, 32767);
        c.True(buffer[5] > 0, "snow publishes a correction only above its legacy dial range after settling");
        c.True(RainClouds.VisibleBrightnessGrid.ForBuffer(grid, buffer, rainLift: false, hasField: true) == null,
            "losing the shader patch drops the visible track even on the same grid");
        c.True(RainClouds.VisibleBrightnessGrid.ForBuffer(grid, new short[16], rainLift: true, hasField: false) == null,
            "a same-size rebuild invalidates history and waits for the next worker pass");
        var rebuilt = RainClouds.VisibleBrightnessGrid.ForBuffer(grid, new short[4], rainLift: true, hasField: true)!;
        rebuilt.Fill([new CloudTile { Brightness = rain.Brightness }], 1);
        c.True(!rebuilt.HasDifference && rebuilt.Buffer[1] == 0, "a rebuilt grid starts with no old tile history");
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
