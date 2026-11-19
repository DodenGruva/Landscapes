using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using VintageHorizons.Render;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons.Checks;

/// <summary>
/// Far Clouds. The game members it looks up by name must exist in the game the checks run
/// against, Harmony must accept the hook on the game's grid sizing and remove it by exact id,
/// and the argument it hands the game must never shrink the grid and never ask for more than
/// the game's own 200-tile cap gives.
/// </summary>
public static class FarCloudsChecks
{
    public static void Run(Check c)
    {
        GridArithmetic(c);
        FindsTheGameMembers(c);
        InstallsAndRemovesByExactId(c);
        FillFindsTheGameMembers(c);
        FillInstallsWithFarClouds(c);
        ContinuationMatchesTheGameInsideTheAnchor(c);
        FillLeavesOtherCallersAlone(c);
        PickFollowsTheGameWeights(c);
        PickIsDeterministicByGroupAndEpoch(c);
        RainMatchesTheGameClimateEvent(c);
        FarRainThroughTheHooks(c);
        SnapshotReadsTheFieldsCells(c);
        RainReusesTheStoredValueOnReusePasses(c);
        StandInsRunTheGameCode(c);
        ClimateModeReplacesDummies(c);
        LocalModeAndFallbackRunWithAHeldRegion(c);
        PassStatsRoundTrip(c);
    }

    static void FillFindsTheGameMembers(Check c)
    {
        bool found = FarCloudFill.Resolve(out MethodInfo? pass, out MethodInfo? load, out MethodInfo? lerp, out string? reason);
        c.True(found, "the game still has every weather member the far-weather fill uses" + (reason == null ? "" : ": " + reason));
        c.True(FarCloudFill.RainAvailable && lerp != null,
            "the rain part resolves" + (FarCloudFill.RainUnavailableReason is { } r ? ": " + r : ""));
        c.True(FarCloudFill.PatternsAvailable,
            "the weather-type part resolves" + (FarCloudFill.PatternsUnavailableReason is { } p ? ": " + p : ""));
        // G262: a hook on a method the JIT inlines into its caller silently never runs. Every hooked
        // method holds loops or is far above the size the JIT inlines.
        int passIl = pass?.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0;
        int loadIl = load?.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0;
        int lerpIl = lerp?.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0;
        c.True(passIl > 200, $"the cloud pass is too large to be inlined ({passIl} bytes of IL)");
        c.True(loadIl > 100, $"the adjacent-simulation lookup is too large to be inlined ({loadIl} bytes of IL)");
        c.True(lerpIl > 100, $"the climate lerp is too large to be inlined ({lerpIl} bytes of IL)");
    }

    static void FillInstallsWithFarClouds(Check c)
    {
        var log = new CaptureLogger();
        FarCloudFill.Resolve(out MethodInfo? pass, out MethodInfo? load, out MethodInfo? lerp, out _);
        FarClouds.Install(log, on: true, reach: 5000, fill: true);
        try
        {
            c.True(FarCloudFill.Installed && FarCloudFill.On && FarCloudFill.CurrentMode == FarCloudFill.Mode.Climate,
                "the fill installs with Far Clouds and starts on, following the climate");
            Patches? passInfo = pass == null ? null : Harmony.GetPatchInfo(pass);
            c.True(passInfo?.Prefixes.Any(p => p.owner == FarCloudFill.HarmonyId) == true
                    && passInfo.Finalizers.Any(p => p.owner == FarCloudFill.HarmonyId),
                "the cloud pass carries the fill's prefix and finalizer, so the mark is always cleared");
            c.True(load != null && Harmony.GetPatchInfo(load)?.Postfixes.Any(p => p.owner == FarCloudFill.HarmonyId) == true,
                "the adjacent-simulation lookup carries the fill's postfix");
            c.True(lerp != null && Harmony.GetPatchInfo(lerp)?.Postfixes.Any(p => p.owner == FarCloudFill.HarmonyId) == true,
                "the climate lerp carries the fill's postfix");
            c.True(FarClouds.Describe(null).Contains("far-weather fill climate", StringComparison.Ordinal),
                "the report names the climate mode");
            FarCloudFill.Set(true, true, null);
            c.True(FarClouds.Describe(null).Contains("far-weather fill local", StringComparison.Ordinal),
                "and the local mode");
            FarCloudFill.Set(false, false, null);
            c.True(FarClouds.Describe(null).Contains("far-weather fill off", StringComparison.Ordinal),
                "and off when switched off");
            FarCloudFill.Set(true, false, null);
        }
        finally
        {
            FarClouds.Uninstall(log);
        }
        c.False(FarCloudFill.Installed, "the fill removes with Far Clouds");
        foreach (MethodInfo? m in new[] { pass, load, lerp })
            c.False(m != null && Harmony.GetPatchInfo(m)?.Owners.Contains(FarCloudFill.HarmonyId) == true,
                $"{m?.Name} no longer has the fill's owner");
    }

    /// <summary>
    /// Builds the game's own cache for one region exactly as <c>RegenCloudTileCache</c> does and reads
    /// it through the game's own <c>GetCloudDensityAt</c>: the continued pattern must give the same
    /// value at every tile that cache covers without clamping, so continued clouds join the game's.
    /// </summary>
    static void ContinuationMatchesTheGameInsideTheAnchor(Check c)
    {
        var ws = (WeatherSystemBase)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSystemClient));
        int regionSize = 512, tileSize = 50, padding = WeatherPattern.NoisePadding;
        int tilesPerRegion = (int)Math.Ceiling((float)regionSize / tileSize) + 2 * padding;
        int half = ContinuedCloudPattern.HalfTiles(regionSize, tileSize);
        c.Eq(tilesPerRegion / 2, half, "the continued pattern uses the game's tilesPerRegion / 2");

        int baseX = 7 * regionSize / tileSize, baseZ = -3 * regionSize / tileSize;
        var offset = new Vec3i(-37, 0, 12);
        const double time = 1234.5 / 10.0;
        var game = new WeatherPattern(ws, null!, null!, baseX, baseZ)
        {
            LocationalCloudThicknessGen = new SimplexNoise(new[] { 1.0, 0.5, 0.25 }, new[] { 1.0, 2.0, 4.0 }, 99),
        };
        game.State.nowbaseThickness = -0.2f;
        game.State.nowThicknessMul = 0.8f;

        // RegenCloudTileCache, transcribed with its time axis fixed.
        int lastX = baseX + offset.X, lastZ = baseZ + offset.Z;
        var cache = new double[tilesPerRegion, tilesPerRegion];
        for (int k = 0; k < tilesPerRegion; k++)
            for (int l = 0; l < tilesPerRegion; l++)
                cache[k, l] = GameMath.Clamp(game.LocationalCloudThicknessGen.Noise(
                    (double)(lastX + k - tilesPerRegion / 2 - padding) / 20.0,
                    (double)(lastZ + l - tilesPerRegion / 2 - padding) / 20.0, time), 0.0, 1.0);
        game.CloudDensityNoiseCache = cache;
        typeof(WeatherPattern).GetField("tilesPerRegion", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(game, tilesPerRegion);

        var continued = new ContinuedCloudPattern(ws, () => time);
        continued.Bind(game, 40, half);
        continued.EnsureCloudTileCacheIsFresh(offset);

        double worst = 0;
        for (int dx = -padding; dx < tilesPerRegion - padding; dx++)
            for (int dz = -padding; dz < tilesPerRegion - padding; dz++)
                worst = Math.Max(worst, Math.Abs(game.GetCloudDensityAt(dx, dz)
                    - continued.GetCloudDensityAt(baseX + dx, baseZ + dz)));
        c.True(worst == 0, $"inside a region's cache the continuation is the game's own value exactly (worst {worst})");
        c.True(continued.CacheBytes > 0, "the cache is allocated on first use");
        continued.Release();
        c.Eq(0L, continued.CacheBytes, "and given back on release");
        c.Near(game.GetCloudDensityAt(3, 4), continued.GetCloudDensityAt(baseX + 3, baseZ + 4), 0,
            "a released cache answers the same after it is rebuilt");

        double before = continued.GetCloudDensityAt(baseX + 2, baseZ + 3);
        game.State.nowThicknessMul = 0.4f;
        c.Near(before / 2, continued.GetCloudDensityAt(baseX + 2, baseZ + 3), 1e-6,
            "the source's thickness state is read live, not cached");
        double far = continued.GetCloudDensityAt(baseX + 90, baseZ - 70);
        c.True(far >= 0 && far <= 1, "a tile far outside the region gets a value in range");

        game.State.nowbaseThickness = 0.3f;
        game.LocationalCloudThicknessGen = null!;
        continued.Bind(game, 40, half);
        c.Near(0.3 * 0.4, continued.GetCloudDensityAt(baseX + 500, baseZ + 500), 1e-6,
            "a pattern with no locational noise gives the game's zero-noise value");
    }

    static void FillLeavesOtherCallersAlone(Check c)
    {
        var ws = (WeatherSystemBase)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSystemClient));
        var dummy = (WeatherSimulationRegion)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSimulationRegion));
        dummy.IsDummy = true;
        var reader = new WeatherDataReaderPreLoad(null!, ws);
        for (int i = 0; i < 4; i++) reader.AdjacentSims[i] = dummy;
        FarCloudFill.AfterLoadAdjacentSims(reader, new Vec3d(5000, 110, -9000));
        c.True(reader.AdjacentSims.All(s => ReferenceEquals(s, dummy)),
            "outside the cloud pass the game's dummy simulation is left in place");
        reader.lerpRainCloudOverlay = 0.25f;
        FarCloudFill.AfterLoadLerp(reader, new Vec3d(5000, 110, -9000), false, 0.75f);
        c.Eq(0.25f, reader.lerpRainCloudOverlay, "and its rain lerp is left as the game set it");

        var thrown = new InvalidOperationException("the game's own");
        c.True(ReferenceEquals(thrown, FarCloudFill.AfterPass(thrown)),
            "the pass finalizer hands the game's own exception back unchanged");
        c.True(FarCloudFill.AfterPass(null) == null, "and adds none of its own");
    }

    static WeatherPatternConfig Config(float weight, EnumChanceFunction function = EnumChanceFunction.None,
        float? minRain = null, float? maxRain = null) =>
        new() { Weight = weight, WeightFunction = function, MinRain = minRain, MaxRain = maxRain, RainRange = 0.5f };

    static void PickFollowsTheGameWeights(Check c)
    {
        var onlyOne = new[] { Config(0), Config(0), Config(2), Config(0) };
        bool always = true;
        for (int i = 0; i < 100; i++) always &= FarWeatherPick.Pick(onlyOne, 0.3f, 10f, i / 100.0) == 2;
        c.True(always, "a region whose weights allow only one pattern always gets it");

        var weighted = new[] { Config(1), Config(3) };
        c.Eq(0, FarWeatherPick.Pick(weighted, 0, 0, 0.0), "a zero draw takes the first allowed pattern");
        c.Eq(0, FarWeatherPick.Pick(weighted, 0, 0, 0.2), "a draw inside the first weight takes it");
        c.Eq(1, FarWeatherPick.Pick(weighted, 0, 0, 0.3), "a draw past it takes the next");
        c.Eq(0, FarWeatherPick.Pick(new[] { Config(0), Config(0) }, 0, 0, 0.7), "all-zero weights give the first, as the game does");

        // The game's rain tests: needs rain falls away in a dry region, a dry-only pattern in a wet one.
        var rainy = new[] { Config(1, EnumChanceFunction.TestRainTemp, minRain: 0.4f), Config(1, EnumChanceFunction.TestRainTemp, maxRain: 0.4f) };
        c.Eq(1, FarWeatherPick.Pick(rainy, 0.1f, 10f, 0.99), "where it is dry the rain pattern weighs nothing");
        c.Eq(0, FarWeatherPick.Pick(rainy, 0.9f, 10f, 0.99), "where it rains the dry pattern weighs nothing");
        var hotDry = new[] { Config(1, EnumChanceFunction.AvoidHotAndDry), Config(1) };
        c.Eq(1, FarWeatherPick.Pick(hotDry, 0f, 10f, 0.0), "AvoidHotAndDry weighs nothing without rainfall");
    }

    static void PickIsDeterministicByGroupAndEpoch(Check c)
    {
        const int seed = 12345;
        c.Eq(FarWeatherPick.Draw(seed, 4, 7, 10), FarWeatherPick.Draw(seed, 4, 7, 10), "the same region and epoch always draw the same");
        c.Eq(FarWeatherPick.Draw(seed, 3, 6, 10), FarWeatherPick.Draw(seed, 5, 8, 10), "regions of one 3x3 group share the draw, as the game seeds them");
        c.Eq(FarWeatherPick.Draw(seed, -1, 0, 10), FarWeatherPick.Draw(seed, 1, 0, 10),
            "the grouping uses the game's integer division, which puts -1 with 0..2");
        c.True(FarWeatherPick.Draw(seed, 3, 6, 10) != FarWeatherPick.Draw(seed, 6, 6, 10), "the next group draws differently");
        c.True(FarWeatherPick.Draw(seed, 3, 6, 10) != FarWeatherPick.Draw(seed, 3, 6, 11), "the next epoch draws differently");
        c.True(FarWeatherPick.Draw(seed, 3, 6, 10) != FarWeatherPick.Draw(seed + 1, 3, 6, 10), "another world draws differently");

        double phase = FarWeatherPick.PhaseHours(seed, 3, 6);
        c.True(phase >= 0 && phase < FarWeatherPick.EpochHours, "a group's phase lies within one epoch");
        c.Eq(FarWeatherPick.PhaseHours(seed, 3, 6), FarWeatherPick.PhaseHours(seed, 5, 8), "and is shared by the group");
        long epoch = FarWeatherPick.Epoch(seed, 3, 6, 1000);
        double start = FarWeatherPick.EpochStartHours(seed, 3, 6, epoch);
        c.True(start <= 1000 && 1000 < start + FarWeatherPick.EpochHours, "an epoch's start is at or before now and less than one epoch ago");
        c.Eq(epoch, FarWeatherPick.Epoch(seed, 3, 6, start + FarWeatherPick.EpochHours - 1e-6), "the epoch holds until it has lasted its length");
        c.Eq(epoch + 1, FarWeatherPick.Epoch(seed, 3, 6, start + FarWeatherPick.EpochHours + 1e-6), "then the next begins");
    }

    static WeatherSystemBase WeatherWithRain(int seed)
    {
        var ws = (WeatherSystemBase)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSystemClient));
        // WeatherSystemBase.Initialize, which needs a world; the same noises and seeds.
        Set(ws, "precipitationNoise", SimplexNoise.FromDefaultOctaves(4, 1.0 / 150.0, 0.95, (long)(seed - 18971121)));
        Set(ws, "precipitationNoiseSub", SimplexNoise.FromDefaultOctaves(3, 1.0 / 750.0, 0.95, (long)(seed - 1717121)));
        return ws;
    }

    static void Set(object o, string field, object value) =>
        typeof(WeatherSystemBase).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(o, value);

    /// <summary>
    /// The game's value: the climate a tile's NowValues read builds (<c>ClientWorldMap.GetClimateAt(pos, int)</c>:
    /// rainfall from <c>Climate.GetRainFall(raw, y) / 255</c>), passed through the game's own climate event.
    /// </summary>
    static float GameRainCloudOverlay(WeatherSystemBase ws, int rawRainfall, int x, int y, int z, double totalDays)
    {
        var climate = new ClimateCondition { Rainfall = Climate.GetRainFall(rawRainfall, y) / 255f };
        object[] args = { climate, new BlockPos(x, y, z), EnumGetClimateMode.NowValues, totalDays };
        typeof(WeatherSystemBase).GetMethod("Event_OnGetClimate", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(ws, args);
        return ((ClimateCondition)args[0]).RainCloudOverlay;
    }

    static void RainMatchesTheGameClimateEvent(Check c)
    {
        WeatherSystemBase ws = WeatherWithRain(4242);
        int seaLevel = Climate.Sealevel;
        var scratch = new ClimateCondition();
        double worst = 0;
        int rainyCount = 0;
        foreach (int raw in new[] { 20, 90, 160, 230 })
        {
            for (int i = 0; i < 40; i++)
            {
                int x = -20000 + i * 1237, z = 15000 - i * 911;
                double days = 37.25 + i * 0.37;
                float game = GameRainCloudOverlay(ws, raw, x, seaLevel, z, days);
                float ours = GameMath.Clamp(FarWeatherPick.RainCloudness(ws, scratch,
                    FarWeatherPick.GameRainfall(raw, seaLevel), x, z, days), 0f, 1f);
                worst = Math.Max(worst, Math.Abs(game - ours));
                if (game > 0) rainyCount++;
            }
        }
        c.True(worst == 0, $"far rain cloud is the game's own climate-event value exactly (worst {worst})");
        c.True(rainyCount > 0, $"and the sample includes rain ({rainyCount} of 160 positions)");

        ws.OverridePrecipitation = 0.2f;
        float overridden = GameRainCloudOverlay(ws, 90, 100, seaLevel, 100, 3);
        c.Eq(overridden, GameMath.Clamp(FarWeatherPick.RainCloudness(ws, scratch,
            FarWeatherPick.GameRainfall(90, seaLevel), 100, 100, 3), 0f, 1f), "and honours the server's precipitation override");
    }

    static LodClimateField FieldWithClimate(int capacity, System.Func<int, int, bool> known)
    {
        var field = new LodClimateField(capacity);
        field.BeginRefresh(0, 0);
        bool Sample(int x, int z, out byte t, out byte r)
        {
            t = (byte)Math.Clamp(100 + x / 64, 0, 255);
            r = (byte)Math.Clamp(120 + z / 64, 0, 255);
            return known(x, z);
        }
        for (int row = 0; row < field.RefreshRowCount; row++) field.RefreshRow(row, Sample);
        field.CompleteRefresh();
        return field;
    }

    static void SnapshotReadsTheFieldsCells(Check c)
    {
        LodClimateField field = FieldWithClimate(16, (x, z) => x < 0);
        CloudClimateSnapshot.Clear();
        CloudClimateSnapshot.Publish(field);
        CloudClimateSnapshot? snap = CloudClimateSnapshot.Current;
        c.True(snap != null && snap.KnownCells == field.KnownCells && snap.Cells == 256, "a live field publishes a snapshot of every cell");
        double worst = 0;
        foreach ((double x, double z) in new[] { (-300.0, -200.0), (-30.0, 40.0), (200.0, 333.0), (5000.0, -5000.0), (-511.0, 511.0) })
        {
            field.TryClimateAt(x, z, out float t, out float r, out _);
            snap!.At(x, z, out float st, out float sr, out _);
            worst = Math.Max(worst, Math.Max(Math.Abs(t - st), Math.Abs(r - sr)));
        }
        c.True(worst < 1e-4, $"the snapshot reads what the field's own reader reads, clamped the same past the window (worst {worst})");
        snap!.At(-300, -200, out _, out _, out bool realWest);
        snap.At(300, -200, out _, out _, out bool realEast);
        c.True(realWest && !realEast, "a cell answered for real is real, one spread from a neighbour is not");

        CloudClimateSnapshot.Publish(field);
        c.True(ReferenceEquals(snap, CloudClimateSnapshot.Current), "the same build is not copied again");
        CloudClimateSnapshot.Publish(new LodClimateField(16));
        c.True(CloudClimateSnapshot.Current == null, "a field with nothing known publishes no snapshot");
        CloudClimateSnapshot.Clear();
    }

    static void RainReusesTheStoredValueOnReusePasses(Check c)
    {
        WeatherSystemBase ws = WeatherWithRain(777);
        int seaLevel = Climate.Sealevel;
        LodClimateField field = FieldWithClimate(16, (_, _) => true);
        CloudClimateSnapshot.Clear();
        CloudClimateSnapshot.Publish(field);
        CloudClimateSnapshot snap = CloudClimateSnapshot.Current!;
        CloudClimateSnapshot.Clear();

        var state = FarCloudFill.FillState.ForRainCheck(ws, snap, seaLevel, 51.5);
        var pos = new Vec3d(300, seaLevel, -250);
        snap.At(300, -250, out _, out float raw, out _);
        float expected = GameMath.Clamp(FarWeatherPick.RainCloudness(ws, new ClimateCondition(),
            FarWeatherPick.GameRainfall(raw, seaLevel), 300, -250, 51.5), 0f, 1f);
        c.Eq(expected, state.RainForFarTile(pos, false, 0.9f), "a refresh pass computes the tile's rain cloud from its climate");
        c.Eq(0.9f, state.RainForFarTile(pos, true, 0.9f), "a reuse pass hands back the tile's stored value, as the game does for held regions");
        c.Eq(2, state.Stats.Continued, "each far tile is counted");
    }

    /// <summary>
    /// A stand-in for whatever game interface a weather class reads: each property or method by
    /// name answers the value given, anything else its type's default. The weather code under
    /// test reads only plain values through these (calendar, sizes, seed, side, the ambient base).
    /// </summary>
    public class FakeGame : DispatchProxy
    {
        readonly Dictionary<string, object?> values = new(StringComparer.Ordinal);

        public static T Make<T>(params (string Member, object? Value)[] answers) where T : class
        {
            T proxy = DispatchProxy.Create<T, FakeGame>();
            var fake = (FakeGame)(object)proxy;
            foreach ((string member, object? value) in answers) fake.values[member] = value;
            return proxy;
        }

        public static void Answer(object proxy, string member, object? value) => ((FakeGame)proxy).values[member] = value;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method == null) return null;
            if (values.TryGetValue(method.Name, out object? value)) return value;
            Type type = method.ReturnType;
            return type != typeof(void) && type.IsValueType ? Activator.CreateInstance(type) : null;
        }
    }

    const int FixtureSeed = 98765;
    const int FixtureSeaLevel = 110;

    /// <summary>The game's own weather pattern configs, as its weather system loads them from its assets.</summary>
    static WeatherPatternConfig[] GameWeatherConfigs()
    {
        string folder = Path.Combine(GameAssemblies.GamePath, "assets", "game", "config", "weatherpatterns");
        return Directory.GetFiles(folder, "*.json").OrderBy(f => f, StringComparer.Ordinal)
            .SelectMany(f => JsonUtil.FromString<WeatherPatternConfig[]>(File.ReadAllText(f)) ?? Array.Empty<WeatherPatternConfig>())
            .ToArray();
    }

    /// <summary>
    /// A client weather system without a running world: the fields its constructor, Initialize and the
    /// server's asset packet would set, and an API answering what the weather classes read.
    /// <paramref name="mapRegion"/> is what GetMapRegion answers (null: no region held).
    /// </summary>
    static WeatherSystemBase FixtureWeather(WeatherPatternConfig[] configs, IMapRegion? mapRegion)
    {
        IGameCalendar calendar = FakeGame.Make<IGameCalendar>(
            ("get_TotalHours", 1234.5), ("get_TotalDays", 1234.5 / 24), ("get_DaysPerYear", 12),
            ("get_HoursPerDay", 24f), ("get_SpeedOfTime", 60f));
        IBlockAccessor blocks = FakeGame.Make<IBlockAccessor>(("get_RegionSize", 512), ("GetMapRegion", mapRegion));
        IClientWorldAccessor world = FakeGame.Make<IClientWorldAccessor>(
            ("get_Calendar", calendar), ("get_BlockAccessor", blocks), ("get_Seed", FixtureSeed), ("get_SeaLevel", FixtureSeaLevel));
        IAmbientManager ambient = FakeGame.Make<IAmbientManager>(("get_Base", new AmbientModifier().EnsurePopulated()));
        ICoreClientAPI api = FakeGame.Make<ICoreClientAPI>(
            ("get_Side", EnumAppSide.Client), ("get_World", world), ("get_Ambient", ambient));

        WeatherSystemBase ws = WeatherWithRain(FixtureSeed);
        ws.api = api;
        ws.CloudTileSize = 50;
        ws.WeatherConfigs = configs;
        ws.WindConfigs = Array.Empty<WindPatternConfig>();
        ws.WeatherEventConfigs = Array.Empty<WeatherEventConfig>();
        ws.weatherSimByMapRegion = new Dictionary<long, WeatherSimulationRegion>();
        typeof(WeatherSystemBase).GetField("weatherSimByMapRegionLock", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(ws, new object());
        // WeatherSystemBase.InitDummySim's rain overlay pattern, which the reader's blended getters read.
        WeatherPatternConfig overlay = configs.First(c => c.Clouds != null);
        ws.rainOverlayPattern = new WeatherPattern(ws, overlay, new LCGRandom(FixtureSeed), 0, 0);
        ws.rainOverlayPattern.Initialize(0, FixtureSeed);
        ws.rainOverlayPattern.OnBeginUse();
        ws.rainOverlaySnap = new WeatherDataSnapshot();
        return ws;
    }

    static WeatherSimulationRegion Dummy()
    {
        var dummy = (WeatherSimulationRegion)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSimulationRegion));
        dummy.IsDummy = true;
        return dummy;
    }

    static bool InRange(double v, double lo, double hi) => double.IsFinite(v) && v >= lo && v <= hi;

    /// <summary>
    /// Every getter the cloud pass calls, through the game's own reader, as UpdateCloudTilesOffThread
    /// calls them for one tile: the adjacent simulations, the cache refresh, the lerp, then the blends.
    /// </summary>
    static string? ReadLikeThePass(WeatherDataReaderPreLoad reader, Vec3d pos, int tileX, int tileZ)
    {
        reader.EnsureCloudTileCacheIsFresh(new Vec3i(-12, 0, 7));
        reader.LoadLerp(pos);
        double thickness = reader.GetBlendedCloudThicknessAt(tileX, tileZ);
        double opaqueness = reader.GetBlendedCloudOpaqueness();
        double brightness = reader.GetBlendedCloudBrightness(1f);
        double thin = reader.GetBlendedThinCloudModeness();
        double undulating = reader.GetBlendedUndulatingCloudModeness();
        if (!InRange(thickness, 0, 4)) return $"thickness {thickness}";
        if (!InRange(opaqueness, -4, 4)) return $"opaqueness {opaqueness}";
        if (!InRange(brightness, 0, 4)) return $"brightness {brightness}";
        if (!InRange(thin, 0, 4)) return $"thin-cloud mode {thin}";
        if (!InRange(undulating, 0, 4)) return $"undulating mode {undulating}";
        return null;
    }

    static void StandInsRunTheGameCode(Check c)
    {
        WeatherPatternConfig[] configs = GameWeatherConfigs();
        c.True(configs.Length >= 10, $"the game's weather patterns load from its assets ({configs.Length})");
        WeatherSystemBase ws = FixtureWeather(configs, null);
        int half = ContinuedCloudPattern.HalfTiles(512, 50);

        // Every config, built, rolled and read the way the fill does, through the game's own reader.
        var reader = new WeatherDataReaderPreLoad(ws.api, ws);
        string? firstProblem = null;
        for (int i = 0; i < configs.Length; i++)
        {
            try
            {
                var standIn = new FarCloudFill.FillState.StandIn(ws, configs[i], i, FixtureSeed);
                standIn.Roll(i, 164);
                standIn.Pattern.Bind(standIn.Source, 40, half);
                for (int s = 0; s < 4; s++) reader.AdjacentSims[s] = standIn.Sim;
                string? problem = ReadLikeThePass(reader, new Vec3d(40000, FixtureSeaLevel, -25000), 800, -500);
                firstProblem ??= problem == null ? null : $"{configs[i].Code}: {problem}";
                double brightness = standIn.Sim.GetBlendedCloudBrightness(1f);
                double expected = standIn.Source.State.nowCloudBrightness * standIn.Source.State.nowSceneBrightness;
                if (firstProblem == null && Math.Abs(brightness - expected) > 1e-5)
                    firstProblem = $"{configs[i].Code}: brightness {brightness}, the pattern's own is {expected}";
            }
            catch (Exception e)
            {
                firstProblem ??= $"{configs[i].Code} threw {e.GetType().Name}: {e.Message}";
            }
        }
        c.True(firstProblem == null, "every game weather pattern builds, rolls and reads as a stand-in"
            + (firstProblem == null ? "" : ": " + firstProblem));

        // What the review's first finding rests on: a snapshot made by its own constructor.
        var bare = new WeatherDataSnapshot();
        c.True(bare.Ambient != null && bare.climateCond != null,
            "a new WeatherDataSnapshot comes with its Ambient and an (all-zero) climate");
        // Negative control: the check above does catch a stand-in whose ambient is missing.
        var broken = new FarCloudFill.FillState.StandIn(ws, configs[0], 0, FixtureSeed);
        broken.Sim.weatherData.Ambient = null!;
        c.Throws<NullReferenceException>(() => broken.Roll(0, 1),
            "negative control: a stand-in without an ambient throws on its roll, which the loop above would report");

        var a = new FarCloudFill.FillState.StandIn(ws, configs[0], 0, FixtureSeed);
        var b = new FarCloudFill.FillState.StandIn(ws, configs[0], 0, FixtureSeed);
        a.Roll(0, 9);
        b.Roll(0, 9);
        c.Eq(a.Source.State.nowbaseOpaqueness, b.Source.State.nowbaseOpaqueness, "a roll is repeatable for the same pattern and epoch");
        c.Eq(a.Source.State.ActiveUntilTotalHours, b.Source.State.ActiveUntilTotalHours, "including its duration");
    }

    /// <summary>
    /// The whole far-rain path as the cloud pass runs it: the fill's hooks installed, a pass marked
    /// active, and the game's own reader asked for far tiles' adjacent simulations and climate lerp.
    /// Far tiles must come out with the game's rain cloud for their climate, and some of them rainy.
    /// </summary>
    static void FarRainThroughTheHooks(Check c)
    {
        var log = new CaptureLogger();
        WeatherPatternConfig[] configs = GameWeatherConfigs();
        WeatherSystemBase ws = FixtureWeather(configs, null);
        ws.dummySim = Dummy();
        LodClimateField field = FieldWithClimate(16, (_, _) => true);
        CloudClimateSnapshot.Clear();
        CloudClimateSnapshot.Publish(field);
        var reader = new WeatherDataReaderPreLoad(ws.api, ws);
        var state = new FarCloudFill.FillState();
        FieldInfo active = typeof(FarCloudFill).GetField("active", BindingFlags.NonPublic | BindingFlags.Static)!;
        FarClouds.Install(log, on: true, reach: 5000, fill: true);
        int rainy = 0, tiles = 0, differing = 0;
        string? failure = null;
        try
        {
            state.Begin(reader, ws, new Vec3i(0, 0, 0), 40, localPatterns: false, rain: true);
            state.Reader = reader;
            active.SetValue(null, state);
            for (int x = -2000; x <= 2000; x += 250)
            {
                for (int z = -2000; z <= 2000; z += 250)
                {
                    var pos = new Vec3d(x, FixtureSeaLevel, z);
                    reader.LoadAdjacentSims(pos);
                    reader.LoadLerp(pos);
                    float ours = reader.lerpRainCloudOverlay;
                    CloudClimateSnapshot.Current!.At(x, z, out _, out float raw, out _);
                    float game = GameRainCloudOverlay(ws, (int)raw, x, FixtureSeaLevel, z, 1234.5 / 24);
                    tiles++;
                    if (ours > 0) rainy++;
                    if (Math.Abs(ours - game) > 1e-6f) differing++;
                }
            }
        }
        catch (Exception e)
        {
            failure = e.ToString();
        }
        finally
        {
            active.SetValue(null, null);
            FarClouds.Uninstall(log);
            CloudClimateSnapshot.Clear();
        }
        c.True(failure == null, "far tiles run through the hooked reader" + (failure == null ? "" : ": " + failure));
        c.True(FarCloudFill.Failed == false, "and the fill did not stop itself");
        c.Eq(0, differing, $"every far tile gets the game's rain cloud for its climate ({tiles} tiles)");
        c.True(rainy > 0, $"and some far tiles are rainy ({rainy} of {tiles})");
        c.Eq("", FarCloudFill.FixedPrecipitationNote(null), "the status adds nothing while the weather chooses the rain");
        c.True(FarCloudFill.FixedPrecipitationNote(-1f).Contains("fixed at -1 by /weather setprecip", StringComparison.Ordinal),
            "and says so when a saved setprecip fixes it");
    }

    static void ClimateModeReplacesDummies(Check c)
    {
        WeatherPatternConfig[] configs = GameWeatherConfigs();
        WeatherSystemBase ws = FixtureWeather(configs, null);
        LodClimateField field = FieldWithClimate(16, (_, _) => true);
        CloudClimateSnapshot.Clear();
        CloudClimateSnapshot.Publish(field);
        var reader = new WeatherDataReaderPreLoad(ws.api, ws);
        var state = new FarCloudFill.FillState();
        bool began = false;
        c.NoThrow(() => began = state.Begin(reader, ws, new Vec3i(10, 0, -4), 40, localPatterns: false, rain: true),
            "a climate pass begins with a snapshot and no held region");
        c.True(began, "and runs");

        WeatherSimulationRegion dummy = Dummy();
        var sims = new[] { dummy, dummy, dummy, dummy };
        var pos = new Vec3d(-3300, FixtureSeaLevel, 7400);
        c.NoThrow(() => state.ReplaceDummies(sims, pos), "every dummy slot gets a stand-in");
        c.True(sims.All(s => s != null && !s.IsDummy), "no dummy is left");

        // The same slots, the way the game's reader holds them, read as the pass reads them.
        for (int s = 0; s < 4; s++) reader.AdjacentSims[s] = sims[s];
        string? problem = null;
        c.NoThrow(() => problem = ReadLikeThePass(reader, pos, -66, 148), "the pass's reads over climate stand-ins do not throw");
        c.True(problem == null, "and give finite values in range" + (problem == null ? "" : ": " + problem));

        var again = new[] { dummy, dummy, dummy, dummy };
        state.ReplaceDummies(again, pos);
        c.True(again.Zip(sims).All(p => ReferenceEquals(p.First, p.Second)), "the same regions get the same stand-ins within an epoch");
        WeatherSimulationRegion held = Dummy();
        held.IsDummy = false;
        var mixed = new[] { dummy, held, dummy, held };
        state.ReplaceDummies(mixed, pos);
        c.True(ReferenceEquals(mixed[1], held) && ReferenceEquals(mixed[3], held), "a held region's simulation is never replaced");

        float overlay = state.RainForFarTile(pos, false, 0f);
        c.True(InRange(overlay, 0, 1), $"a far tile's rain cloud is in range ({overlay})");
        FarCloudFill.PassStats stats = state.Stats;
        c.True(stats.Types >= 1 && stats.Continued == 1, $"the pass counts its weather types and tiles ({stats})");
        CloudClimateSnapshot.Clear();
    }

    static void LocalModeAndFallbackRunWithAHeldRegion(Check c)
    {
        WeatherPatternConfig[] configs = GameWeatherConfigs();
        IMapRegion region = FakeGame.Make<IMapRegion>();
        WeatherSystemBase ws = FixtureWeather(configs, region);

        // The player's region, as the game's getOrCreateWeatherSimForRegion would hand it back once made.
        var anchor = new WeatherSimulationRegion(ws, 0, 0)
        {
            NewWePattern = new WeatherPattern(ws, configs[1], new LCGRandom(1), 0, 0),
            OldWePattern = new WeatherPattern(ws, configs[2], new LCGRandom(2), 0, 0),
            Weight = 0.6f,
        };
        anchor.NewWePattern.Initialize(1, FixtureSeed);
        anchor.OldWePattern.Initialize(2, FixtureSeed);
        anchor.NewWePattern.OnBeginUse();
        anchor.OldWePattern.OnBeginUse();
        anchor.weatherData.SetAmbientLerped(anchor.OldWePattern, anchor.NewWePattern, anchor.Weight);
        anchor.weatherData.climateCond = new ClimateCondition { WorldgenRainfall = 0.7f, WorldGenTemperature = 12f };
        ws.weatherSimByMapRegion[ws.MapRegionIndex2D(0, 0)] = anchor;
        CloudClimateSnapshot.Clear();

        var reader = new WeatherDataReaderPreLoad(ws.api, ws);
        var pos = new Vec3d(9000, FixtureSeaLevel, 9000);
        foreach (bool local in new[] { true, false })
        {
            var state = new FarCloudFill.FillState();
            bool began = false;
            c.NoThrow(() => began = state.Begin(reader, ws, new Vec3i(3, 0, 3), 40, localPatterns: local, rain: !local),
                local ? "a local pass begins with the player's region held" : "a climate pass begins on the player's region's climate alone");
            c.True(began, local ? "and runs" : "and runs without a snapshot");
            WeatherSimulationRegion dummy = Dummy();
            var sims = new[] { dummy, dummy, dummy, dummy };
            state.ReplaceDummies(sims, pos);
            c.True(sims.All(s => !s.IsDummy), (local ? "local" : "fallback") + " mode fills every dummy slot");
            for (int s = 0; s < 4; s++) reader.AdjacentSims[s] = sims[s];
            string? problem = null;
            c.NoThrow(() => problem = ReadLikeThePass(reader, pos, 180, 180), (local ? "local" : "fallback") + " reads do not throw");
            c.True(problem == null, "and give finite values in range" + (problem == null ? "" : ": " + problem));
            if (local)
                c.Near(anchor.GetBlendedCloudOpaqueness(), sims[0].GetBlendedCloudOpaqueness(), 1e-9,
                    "local mode copies the player's region");
        }
    }

    static void PassStatsRoundTrip(Check c)
    {
        var big = new FarCloudFill.PassStats(40000, 40000, 40000, 18);
        long packed = big.Pack();
        c.True(packed >= 0, "a full 200-tile pass packs to a non-negative value, never the 'no pass' sentinel");
        c.Eq(big, FarCloudFill.PassStats.Unpack(packed), "and unpacks exactly");
        var max = new FarCloudFill.PassStats(65535, 65535, 65535, 64);
        c.Eq(max, FarCloudFill.PassStats.Unpack(max.Pack()), "every count round-trips up to 65,535, types up to 64");
        c.True(max.Pack() >= 0, "and stays non-negative at the top");
    }

    static void GridArithmetic(Check c)
    {
        // Vanilla at view distance 256 passes 8 x 256: 40 tiles, 1,000 blocks each way.
        int vanilla = 8 * 256;
        c.Eq(40, FarClouds.TilesFor(vanilla, 50), "vanilla at 256 builds 40 tiles");
        c.Eq(1000, FarClouds.ReachOfGrid(FarClouds.TilesFor(vanilla, 50), 50),
            "which reach 1,000 blocks each way");

        c.Eq(vanilla, FarClouds.GridArgument(vanilla, false, 5000), "off leaves the game's argument alone");
        int far = FarClouds.GridArgument(vanilla, true, 5000);
        c.Eq(10000, far, "on at 5,000 blocks asks for twice the reach");
        c.Eq(200, FarClouds.TilesFor(far, 50), "which is the game's 200-tile cap");
        c.Eq(5000, FarClouds.ReachOfGrid(FarClouds.TilesFor(far, 50), 50), "reaching 5,000 blocks each way");

        c.Eq(3000, FarClouds.ReachOfGrid(FarClouds.TilesFor(
            FarClouds.GridArgument(vanilla, true, 3000), 50), 50), "a 3,000-block request reaches 3,000");
        c.Eq(2_000, FarClouds.GridArgument(8 * 512, true, 1000),
            "a small Clouds reach reduces the grid even at a long vanilla terrain distance");

        c.Eq(FarClouds.MinReachBlocks, FarClouds.ClampReach(0), "a reach below the game's smallest grid is raised");
        c.Eq(FarClouds.MaxReachBlocks, FarClouds.ClampReach(1_000_000), "and one above its cap is lowered");
        c.Eq(2 * FarClouds.MaxReachBlocks, FarClouds.GridArgument(0, true, int.MaxValue),
            "so the argument cannot overflow");
    }

    static void FindsTheGameMembers(Check c)
    {
        bool found = FarClouds.Resolve(out MethodInfo? target, out string? reason);
        c.True(found, "the game still has every cloud member Far Clouds uses" + (reason == null ? "" : ": " + reason));
        c.True(target?.GetParameters() is [{ ParameterType: var p }] && p == typeof(int),
            "the hooked grid sizing still takes one int, the argument the prefix changes by position");
    }

    static void InstallsAndRemovesByExactId(Check c)
    {
        var log = new CaptureLogger();
        FarClouds.Resolve(out MethodInfo? target, out _);
        bool installed = false;
        c.NoThrow(() => installed = FarClouds.Install(log, on: true, reach: 4000),
            "Far Clouds installs against the current game assembly");
        try
        {
            c.True(installed && FarClouds.Installed, "Harmony accepts the grid-sizing hook");
            c.True(target != null && Harmony.GetPatchInfo(target)?.Prefixes
                    .Any(p => p.owner == FarClouds.HarmonyId) == true,
                "the grid sizing carries a prefix owned by the exact Doden's Landscapes id");
            c.True(FarClouds.Enabled && FarClouds.ReachBlocks == 4000, "the saved settings are taken");

            int argument = 8 * 256;
            FarClouds.BeforeInitCloudTiles(ref argument);
            c.Eq(8000, argument, "the prefix hands the game twice the requested reach");

            c.True(FarClouds.Describe(null).Contains("Hook installed", StringComparison.Ordinal),
                "the report says the hook is installed");
        }
        finally
        {
            FarClouds.Uninstall(log);
        }

        c.False(FarClouds.Installed, "the hook removes cleanly");
        c.False(target != null && Harmony.GetPatchInfo(target)?.Owners.Contains(FarClouds.HarmonyId) == true,
            "the grid sizing no longer has the Doden's Landscapes owner");
        c.True(FarClouds.Describe(null).Contains("Not available", StringComparison.Ordinal),
            "uninstalled, the report says it is not available and why");
        c.NoThrow(() => FarClouds.Uninstall(log), "removal is idempotent");
    }
}
