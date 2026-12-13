using System.Reflection;
using System.Runtime.CompilerServices;
using FluffyClouds;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;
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
        ShapeTargets(c);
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
        var stores = PatchProcessor.GetOriginalInstructions(AccessTools.DeclaredMethod(map, RainClouds.PassMethodName))
            .Where(i => i.opcode == System.Reflection.Emit.OpCodes.Stfld).Select(i => i.operand).OfType<FieldInfo>().ToHashSet();
        foreach (string target in new[] { "TargetThickness", "TargetCloudOpaquenes", "TargetBrightnes", "TargetThinCloudMode" })
            c.True(stores.Contains(typeof(CloudTile).GetField(target)!), $"vanilla writes {target} in each cloud update");
        foreach (string name in new[] { "TargetThickness", "TargetCloudOpaquenes", "TargetBrightnes", "TargetThinCloudMode",
                     "SelfThickness", "CloudOpaqueness", "Brightness", "ThinCloudMode", "GridXOffset", "GridZOffset" })
            c.True(typeof(CloudTile).GetField(name, BindingFlags.Public | BindingFlags.Instance)?.FieldType == typeof(short),
                $"CloudTile.{name} is still a short");
        c.True(typeof(CloudTile).GetField("brightnessRand", BindingFlags.Public | BindingFlags.Instance)?.FieldType == typeof(Vintagestory.API.MathTools.LCGRandom),
            "CloudTile.brightnessRand is still a public LCGRandom");
    }

    static void Intensity(Check c)
    {
        CloudLook look = CloudLook.Default;
        c.Eq(default(RainClouds.Response), RainClouds.ForAmount(0.02f, PrecipitationCode.Rain, look), "the cutoff gets no extra cloud");
        var light = RainClouds.ForAmount(0.05f, PrecipitationCode.Rain, look);
        var moderate = RainClouds.ForAmount(0.3f, PrecipitationCode.Rain, look);
        var heavy = RainClouds.ForAmount(0.75f, PrecipitationCode.Rain, look);
        var full = RainClouds.ForAmount(1f, PrecipitationCode.Rain, look);
        float cutoff = FarRainTable.DropletCutoff;
        var near = RainClouds.ForAmount(cutoff + 0.00001f, PrecipitationCode.Rain, look);
        var nearer = RainClouds.ForAmount(cutoff + 0.000005f, PrecipitationCode.Rain, look);
        c.True(near.Coverage < 1e-6f && near.Thickness < 1e-6f && near.FlatteningReduction < 1e-6f
            && near.ExtraDarkening < 1e-6f && nearer.Coverage < near.Coverage * 0.26f,
            "shape and extra darkening gains start with zero slope at the cutoff");
        c.Near(0.079, light.Coverage, 0.001, "drizzle adds a modest coverage lift");
        c.True(light.Coverage < moderate.Coverage && moderate.Coverage < heavy.Coverage && heavy.Coverage < full.Coverage,
            "cloud cover keeps increasing above the old 0.15 saturation");
        c.True(light.Thickness < moderate.Thickness && moderate.Thickness < heavy.Thickness && heavy.Thickness < full.Thickness,
            "cloud thickness keeps increasing above the old 0.15 saturation");
        c.True(light.VisibleDarkening < moderate.VisibleDarkening && moderate.VisibleDarkening < heavy.VisibleDarkening
                && heavy.VisibleDarkening < full.VisibleDarkening,
            "heavier precipitation can dim the cloud more");
        c.Near(0.622, full.VisibleDarkening, 0.001, "full rain dims an average core by about 62%");
        c.Eq(0.75f, RainClouds.ForAmount(1f, PrecipitationCode.Rain, look, 1f).VisibleDarkening,
            "full rain can dim a peak core by 75% at the default");
        c.Eq(heavy with { Coverage = 0f, CoverageFloor = 0f }, RainClouds.ForAmount(0.75f, PrecipitationCode.Rain, look with { StormCoverage = 0 }),
            "turning off extra coverage only affects coverage");
        c.Eq(heavy with { Thickness = 0f, ThicknessFloor = 0f, FlatteningReduction = 0f },
            RainClouds.ForAmount(0.75f, PrecipitationCode.Rain, look with { StormThickness = 0 }),
            "turning off extra thickness only affects cloud shape");
        c.Eq(heavy with { ExtraDarkening = 0f, RefDarkening = 0f },
            RainClouds.ForAmount(0.75f, PrecipitationCode.Rain, look with { StormDarkening = 0 }),
            "turning off darkening preserves the shape response");
        c.Eq(default(RainClouds.Response), RainClouds.ForAmount(1f, PrecipitationCode.Rain, look with { RainClouds = 0 }),
            "the master dial stops all enhancement");

        foreach (float master in new[] { 0f, 0.37f, 1f })
        foreach (float dial in Enumerable.Range(0, 126).Select(i => i / 100f))
        foreach (float noise in new[] { 0f, 0.25f, 0.50f, 0.75f, 1f })
        foreach (float amount in new[] { 0.02001f, 0.05f, 0.3f, 0.75f, 1f })
        {
            float i = (amount - 0.02f) / 0.98f;
            float legacy = master * Math.Min(dial, 1f) * 0.18f * i;
            CloudLook settings = look with { RainClouds = master, StormDarkening = dial };
            var rain = RainClouds.ForAmount(amount, PrecipitationCode.Rain, settings, noise);
            var hail = RainClouds.ForAmount(amount, PrecipitationCode.Hail, settings, noise);
            var snow = RainClouds.ForAmount(amount, PrecipitationCode.Snow, settings, noise);
            var unknown = RainClouds.ForAmount(amount, PrecipitationCode.Dry, settings, noise);
            c.Eq(legacy, rain.RefDarkening, "the reference reproduces dev.64 and caps the dial at 100%");
            c.Eq(rain, hail, "hail and rain use the same response");
            c.Eq(snow, unknown, "unknown types follow the linear curve");
            c.Eq(legacy, snow.RefDarkening, "the reference is independent of precipitation type");
            c.Near(master * dial * 0.18f * i, snow.VisibleDarkening, 1e-7, "snow scales linearly through 125%");
            c.True(rain.VisibleDarkening >= legacy && snow.VisibleDarkening >= legacy && rain.VisibleDarkening <= 0.9375001f,
                "the brightness delta stays nonnegative and within the dial's ceiling");
            c.True(snow.Thickness <= rain.Thickness && snow.Coverage <= rain.Coverage
                && snow.FlatteningReduction <= rain.FlatteningReduction, "snow keeps its softer shape");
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

        var map = (CloudRendererMap)RuntimeHelpers.GetUninitializedObject(typeof(CloudRendererMap));
        map.CloudTileLength = 9;
        map.Tiles = Enumerable.Range(0, 81).Select(i => new CloudTile
            { GridXOffset = (short)(i / 9 - 4), GridZOffset = (short)(i % 9 - 4) }).ToArray();
        AccessTools.Field(typeof(CloudRendererMap), "tempTiles").SetValue(map, new CloudTile[81]);
        CloudTile parcel = map.Tiles[40];
        double x = RainClouds.ParcelCentre(-440, 0, 11, 9, 50), z = RainClouds.ParcelCentre(320, 0, -20, 9, 50);
        float n = RainClouds.ParcelNoise(x, z);
        foreach (var (rollX, rollZ, centreX, centreZ) in new[] { (1, -1, 0, 0), (-2, 2, 0, 0), (1, -1, 2, -3) })
        {
            map.MoveCloudTilesOffThread(rollX - centreX, rollZ - centreZ);
            double px = RainClouds.ParcelCentre(-440 + centreX, parcel.GridXOffset, 11 + rollX, 9, 50);
            double pz = RainClouds.ParcelCentre(320 + centreZ, parcel.GridZOffset, -20 + rollZ, 9, 50);
            c.Eq((x, z), (px, pz), "signed wind rolls and recentering preserve the engine parcel key");
            c.Eq(n, RainClouds.ParcelNoise(px, pz), "shape noise rides the surviving parcel exactly");
            map.MoveCloudTilesOffThread(-rollX + centreX, -rollZ + centreZ);
        }
        c.True(Enumerable.Range(-8, 17).Select(i => RainClouds.ParcelNoise(i * 50, z)).Distinct().Count() > 8,
            "parcel noise varies across the storm");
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
        CloudTile[] tiles = [Tile(-1), Tile(0), Tile(1), Tile(2), Tile(3)];
        var cells = new FarRainTable.Cell[16];
        cells[0] = new(0.05f, 0.55f, 110, default, default, EnumPrecipitationType.Rain, true);
        cells[1] = cells[0] with { Amount = 0.75f, Type = EnumPrecipitationType.Snow };
        cells[2] = cells[0] with { Amount = 0.45f, Type = EnumPrecipitationType.Hail };
        cells[3] = cells[0] with { Amount = 0.01f };
        byte[] texels = new byte[32];
        for (int i = 0; i < cells.Length; i++) texels[2 * i + 1] = (byte)cells[i].VisualType;
        var snapshot = new FarRainTable.Result(new(4, 0, 0), 1, 0, 0, default, cells, texels, 1, 3, 0);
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
            c.True(tiles[1].TargetThickness > tiles[0].TargetThickness && tiles[2].TargetThickness > tiles[0].TargetThickness,
                "the same snapshot builds thicker clouds for stronger precipitation");
            c.True(tiles[3].TargetThickness > 1000 && tiles[3].TargetBrightnes == 10000,
                "neighbouring hail feathers into a lip with the containing dry cell's reference brightness");
            c.Eq((short)1000, tiles[4].TargetThickness, "a dry tile beyond the lip keeps its game's target");
            c.True(RainClouds.Describe().Contains("enhanced on 4 tiles"), "diagnostics count the lip alongside wet tiles");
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
            var targets = tiles.Select(t => (t.TargetThickness, t.TargetCloudOpaquenes, t.TargetBrightnes, t.TargetThinCloudMode)).ToArray();
            foreach (CloudTile tile in tiles)
            {
                tile.TargetThickness = tile.TargetCloudOpaquenes = 1000;
                tile.TargetBrightnes = 10000;
                tile.TargetThinCloudMode = 0;
            }
            var visible = new RainClouds.VisibleBrightnessGrid(new short[16]);
            RainClouds.AfterPass(tiles, 32767, pass!.Value with { Visible = visible });
            c.True(targets.SequenceEqual(tiles.Select(t => (t.TargetThickness, t.TargetCloudOpaquenes, t.TargetBrightnes, t.TargetThinCloudMode))),
                "fresh vanilla targets produce identical lifted targets across repeated passes");
            c.True(visible.Difference(tiles[2]) > visible.Difference(tiles[0]) && visible.Difference(tiles[0]) > 0,
                "moderate hail and light rain darken differently from the same snapshot");
            c.True(visible.Difference(tiles[3]) > 0 && visible.Difference(tiles[4]) == 0,
                "extra darkening feathers into the lip and vanishes outside it");
            c.True(RainClouds.TryStormResponse(snapshot, 150, 25, 0, 0, CloudLook.Default, out var lip),
                "a dry containing cell at the boundary still sees the hail corner");
            var hail = RainClouds.ForAmount(cells[2].Amount, PrecipitationCode.Hail, CloudLook.Default, RainClouds.ParcelNoise(0, 0));
            c.Eq(0f, lip.RefDarkening, "the lip has the dry reference");
            c.Near(hail.Thickness * 0.5, lip.Thickness, 1e-7, "the lip gets half the wet corner's thickness at the boundary");
            c.Near(hail.ExtraDarkening * 0.5, lip.ExtraDarkening, 1e-7, "the lip gets half the wet corner's extra dimming");
            c.True(RainClouds.TryStormResponse(snapshot, 150, 50, 0, 0, CloudLook.Default, out var quarter),
                "a diagonal wet corner also reaches a dry tile");
            c.Near(hail.Coverage * 0.25, quarter.Coverage, 1e-7, "both bilinear axes feather the corner");
            c.True(RainClouds.TryStormResponse(snapshot, 0, 0, 0, 0, CloudLook.Default, out var drizzle),
                "one drizzle corner reaches the outside of the weather grid");
            var thinSky = new CloudTile();
            RainClouds.ApplyTargets(thinSky, drizzle, new short[4], 32767);
            c.True(RainClouds.Cover(thinSky.CloudOpaqueness, thinSky.SelfThickness) > 0.025f,
                "a corner-on drizzle still has a wispy source above empty sky");
            Publication(c, map);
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
        c.Eq((short)0, buffer[10], "without sunlit headroom above the reference, blue stays zero");
        c.True(buffer.Where((_, index) => index % 4 is not (1 or 2)).All(value => value == 77),
            "only the unused green and blue channels are written");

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
        c.True(ReferenceEquals(grid, RainClouds.VisibleBrightnessGrid.ForBuffer(grid, buffer, rainLift: false, hasField: true)),
            "a shader reload retains visible history when the buffer still matches");
        c.True(RainClouds.VisibleBrightnessGrid.ForBuffer(grid, new short[16], rainLift: true, hasField: false) == null,
            "a same-size rebuild invalidates history and waits for the next worker pass");
        var rebuilt = RainClouds.VisibleBrightnessGrid.ForBuffer(grid, new short[4], rainLift: true, hasField: true)!;
        rebuilt.Fill([new CloudTile { Brightness = rain.Brightness }], 1);
        c.True(!rebuilt.HasDifference && rebuilt.Buffer[1] == 0 && rebuilt.Buffer[2] == 0, "a rebuilt grid starts with no old tile history");

        // Sunlit top headroom works for vanilla rain-overlay/overcast clouds even without rain,
        // and stacks cleanly with storm base darkening while following tile identity through wind rolls.
        var topBuffer = new short[16];
        var topGrid = new RainClouds.VisibleBrightnessGrid(topBuffer);
        var rand = new Vintagestory.API.MathTools.LCGRandom(12345);
        var overlayTile = new CloudTile { GridXOffset = -1, GridZOffset = 0, brightnessRand = new Vintagestory.API.MathTools.LCGRandom(12345) };
        var stormTile = new CloudTile { GridXOffset = 0, GridZOffset = -1, brightnessRand = new Vintagestory.API.MathTools.LCGRandom(12345) };
        var sunlitDry = new CloudTile { GridXOffset = -1, GridZOffset = -1, brightnessRand = new Vintagestory.API.MathTools.LCGRandom(12345) };
        var filler = new CloudTile { GridXOffset = 0, GridZOffset = 0, brightnessRand = new Vintagestory.API.MathTools.LCGRandom(12345) };
        CloudTile[] topTiles = [sunlitDry, overlayTile, stormTile, filler];
        short sunlitOverlay = RainClouds.SunlitBrightness(overlayTile, 10, -4, 3, 2);
        rand.InitPositionSeed(10 + overlayTile.GridXOffset - 3, -4 + overlayTile.GridZOffset - 2);
        c.Eq((short)(Math.Clamp((double)(0.85f + rand.NextFloat() * 0.15f), 0.0, 1.0) * 32767.0), sunlitOverlay,
            "SunlitBrightness matches vanilla's exact per-parcel random brightness factor");
        short sunlitDryTarget = RainClouds.SunlitBrightness(sunlitDry, 10, -4, 3, 2);
        short sunlitStorm = RainClouds.SunlitBrightness(stormTile, 10, -4, 3, 2);
        short sunlitFiller = RainClouds.SunlitBrightness(filler, 10, -4, 3, 2);
        sunlitDry.TargetBrightnes = sunlitDry.Brightness = sunlitDryTarget;
        filler.TargetBrightnes = filler.Brightness = sunlitFiller;
        overlayTile.TargetBrightnes = overlayTile.Brightness = (short)(sunlitOverlay * 0.55f);
        stormTile.TargetBrightnes = stormTile.Brightness = (short)(sunlitStorm * 0.55f * 0.82f);
        short stormVisibleTarget = (short)(sunlitStorm * 0.55f * 0.25f);
        topGrid.Advance(sunlitDry, sunlitDry.TargetBrightnes, sunlitDry.Brightness, 32767, sunlitDryTarget);
        topGrid.Advance(filler, filler.TargetBrightnes, filler.Brightness, 32767, sunlitFiller);
        topGrid.Advance(overlayTile, overlayTile.TargetBrightnes, overlayTile.Brightness, 32767, sunlitOverlay);
        topGrid.Advance(stormTile, stormVisibleTarget, stormTile.Brightness, 32767, sunlitStorm);
        c.True(topGrid.Difference(sunlitDry) == 0 && topGrid.TopExtra(sunlitDry) == 0,
            "an undarkened dry cloud publishes zero rain delta and zero top extra");
        c.True(topGrid.Difference(overlayTile) == 0 && topGrid.TopExtra(overlayTile) == (short)(sunlitOverlay - overlayTile.Brightness),
            "a non-raining rain-overlay cloud publishes zero rain lift and full sunlit top headroom");
        c.True(topGrid.Difference(stormTile) == (short)(stormTile.Brightness - stormVisibleTarget)
            && topGrid.TopExtra(stormTile) == (short)(sunlitStorm - stormTile.Brightness),
            "a storm cloud publishes both rain-base delta and sunlit-top headroom separately");
        topGrid.Fill(topTiles, 2);
        c.Eq((short)0, topBuffer[9], "overlay tile green channel stays zero");
        c.Eq((short)(sunlitOverlay - overlayTile.Brightness), topBuffer[10], "overlay tile blue channel carries full sunlit top lift");
        c.Eq((short)(stormTile.Brightness - stormVisibleTarget), topBuffer[5], "storm tile green channel carries rain-base delta");
        c.Eq((short)(sunlitStorm - stormTile.Brightness), topBuffer[6], "storm tile blue channel carries reference-to-sunlit headroom");
        // Recovering both darkened tiles to sunlit brightness clears both channels.
        overlayTile.TargetBrightnes = overlayTile.Brightness = sunlitOverlay;
        stormTile.TargetBrightnes = stormTile.Brightness = sunlitStorm;
        topGrid.Advance(overlayTile, sunlitOverlay, overlayTile.Brightness, 32767, sunlitOverlay);
        topGrid.Advance(stormTile, sunlitStorm, stormTile.Brightness, 32767, sunlitStorm);
        topGrid.Fill(topTiles, 2);
        c.True(!topGrid.HasDifference && topBuffer[5] == 0 && topBuffer[6] == 0 && topBuffer[9] == 0 && topBuffer[10] == 0,
            "recovering to sunlit brightness retires tracking and clears both green and blue");
    }

    static void ShapeTargets(Check c)
    {
        foreach (float amount in new[] { 0.05f, 0.15f, 0.4f, 0.75f, 1f })
        foreach (float noise in new[] { 0f, 0.5f, 1f })
        {
            var response = RainClouds.ForAmount(amount, PrecipitationCode.Rain, CloudLook.Default, noise);
            var empty = new CloudTile();
            RainClouds.ApplyTargets(empty, response, new short[4], 32767);
            c.True(empty.TargetThickness >= 3276 && RainClouds.Cover(empty.CloudOpaqueness, empty.SelfThickness) > 0.10f,
                "even low-noise drizzle builds a wispy source cloud over empty sky");

            var valley = new CloudTile { TargetThickness = 15000, TargetCloudOpaquenes = 15000 };
            var peak = new CloudTile { TargetThickness = 28000, TargetCloudOpaquenes = 28000 };
            RainClouds.ApplyTargets(valley, response, new short[4], 32767);
            RainClouds.ApplyTargets(peak, response, new short[4], 32767);
            c.True(peak.TargetThickness > valley.TargetThickness && peak.TargetCloudOpaquenes > valley.TargetCloudOpaquenes,
                "a proportional lift preserves vanilla peaks and valleys above the thin-sky floor");
            c.Near(13000 * (1f - response.Coverage), peak.TargetCloudOpaquenes - valley.TargetCloudOpaquenes, 1.01,
                "coverage shrinks the native difference in proportion to the remaining headroom");
        }
        c.True(RainClouds.Cover(32767, 32767) == 1f && RainClouds.Cover(0, 32767) == 0f,
            "cover is cloudmap.fsh's opacity, solid at full opaqueness and empty at none");
    }

    static void Publication(Check c, CloudRendererMap map)
    {
        var mapType = typeof(CloudRendererMap);
        var programField = AccessTools.Field(mapType, RainClouds.ProgramFieldName);
        var bufferField = AccessTools.Field(mapType, RainClouds.LiftBufferName);
        var producer = new ShaderProgram { PassName = CloudLightningShaderPatcher.PassName, ProgramId = 65 };
        var consumer = new ShaderProgram { PassName = CloudLightningShaderPatcher.VolumetricPassName, ProgramId = 66 };
        programField.SetValue(map, producer);
        map.CloudTileLength = 1;
        map.Tiles = [new CloudTile { TargetBrightnes = 10000, Brightness = 10000 }];
        var buffer = new short[4];
        bufferField.SetValue(map, buffer);
        c.True(RainClouds.Describe().Contains("using reference brightness (cloud shader correction unavailable)"),
            "diagnostics identify a missing shader correction");

        // Supply the compile hook's recorded uniform locations without creating an OpenGL context.
        using var patcher = new CloudLightningShaderPatcher();
        var patcherType = patcher.GetType();
        AccessTools.Field(patcherType, "active").SetValue(null, patcher);
        object programs = AccessTools.Field(patcherType, "programs").GetValue(patcher)!;
        Type locations = patcherType.GetNestedType("Locations", BindingFlags.NonPublic)!;
        void MarkProducerCompiled() => programs.GetType().GetMethod("Add")!.Invoke(programs,
            [producer, Activator.CreateInstance(locations, producer.ProgramId, 1, 2, 3, 4, -1)]);
        MarkProducerCompiled();
        c.True(RainClouds.Describe().Contains("rain lift waiting for upload") && !RainClouds.RainLiftPublished(),
            "a compiled producer still waits for the first matching upload");

        object weather = AccessTools.Field(typeof(RainClouds), "source").GetValue(null)!;
        var historyField = AccessTools.Field(weather.GetType(), "Visible");
        var history = new RainClouds.VisibleBrightnessGrid(buffer);
        historyField.SetValue(weather, history);
        void Upload()
        {
            object?[] write = [map, null];
            AccessTools.Method(typeof(RainClouds), "BeforeWrite").Invoke(null, write);
            AccessTools.Method(typeof(RainClouds), "AfterWrite").Invoke(null, [write[1]]);
        }
        var tile = map.Tiles[0];
        history.Advance(tile, 5000, 10000, 32767);
        Upload();
        c.Eq((short)5000, buffer[1], "the upload writes the current brightness difference");
        c.True(RainClouds.RainLiftReady(producer) && !RainClouds.RainLiftReady(consumer) && RainClouds.RainLiftPublished(),
            "the fallback draw uses publication while readiness remains tied to the producer");
        c.True(RainClouds.Describe().Contains("rain lift active"), "diagnostics report an active upload");

        producer.ProgramId++;
        c.False(RainClouds.RainLiftPublished(), "a shader reload invalidates the old compiled producer");
        RainClouds.BeforePass(map, map.Tiles, out var reloading);
        Upload();
        c.True(ReferenceEquals(history, reloading?.Visible) && buffer[1] == 5000 && !RainClouds.RainLiftReady(producer),
            "reload preserves the CPU history and suppresses writes and readiness");
        programs.GetType().GetMethod("Remove", [typeof(ShaderProgram)])!.Invoke(programs, [producer]);
        MarkProducerCompiled();
        c.False(RainClouds.RainLiftPublished(), "a recovered shader waits for a fresh upload after shader loss");
        Upload();
        c.True(RainClouds.RainLiftPublished() && buffer[1] == 5000, "the recovered shader resumes the same history");

        history.Advance(tile, tile.TargetBrightnes, tile.Brightness, 32767);
        Upload();
        c.True(buffer[1] == 0 && !history.HasDifference, "the wet-to-dry upload clears green once");
        c.False(history.Fill(map.Tiles, 1), "subsequent dry frames skip filling the clean buffer");
        Upload();
        c.True(RainClouds.RainLiftPublished() && RainClouds.RainLiftReady(producer), "a skipped fill still publishes its buffer");
        bufferField.SetValue(map, new short[4]);
        c.False(RainClouds.RainLiftPublished(), "a different same-size source buffer invalidates publication");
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
