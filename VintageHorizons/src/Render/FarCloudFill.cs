using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons.Render;

/// <summary>
/// Far-weather fill: with Far Clouds on, the part of the game's cloud grid over map regions the
/// client does not hold gets clouds continued from the weather of the player's own region, instead
/// of the empty sky the game's placeholder ("dummy") weather gives there. It is an extrapolation,
/// not the real weather far away, which a client never receives.
///
/// How. The volumetric cloud pass (<c>CloudRendererMap.UpdateCloudTilesOffThread</c>, on the
/// game's cloud thread) asks its own weather reader for the four simulations around each tile;
/// the reader puts the dummy simulation wherever the client lacks the region. A prefix on the pass
/// marks this thread and that reader, and a postfix on the reader's <c>LoadAdjacentSims</c>
/// swaps the dummy for one stand-in simulation (<see cref="farSim"/>) whose weather is the
/// anchor's: the same weight, ambient data and pattern states, and cloud thickness from the
/// anchor's own noise, evaluated at the far tile by <see cref="ContinuedCloudPattern"/>. The
/// game's own code then blends real and continued simulations exactly as it blends two real ones.
/// A finalizer always clears the mark.
///
/// Scope. Only that one reader, only on the thread running the pass, and only while Far Clouds
/// and the fill are on and the player's region is held. Every other caller of the shared weather
/// code, the simple cloud mode and the server included, sees the game's own behaviour. The stand-in
/// never leaves that reader: the next pass's first lookup replaces it.
///
/// Fails soft. Every member is found by name first; if one is missing the fill is not installed and
/// Far Clouds works without it. Anything our code throws on the cloud thread is caught (an
/// exception escaping that thread would end the game), the fill stops for the session, and one
/// line says why.
/// </summary>
internal static class FarCloudFill
{
    internal const string HarmonyId = FarClouds.HarmonyId + ".fill";
    internal const string PassMethodName = "UpdateCloudTilesOffThread";
    internal const string ReaderFieldName = "wreaderpreload";
    internal const string WeatherFieldName = "weatherSys";
    internal const string StateFieldName = "offThreadState";
    internal const string CenterFieldName = "CenterTilePos";
    internal const string InstantBlendFieldName = "instantTileBlend";
    internal const string LoadSimsMethodName = "LoadAdjacentSims";

    static readonly object gate = new();
    static Harmony? harmony;
    static readonly List<MethodBase> patched = new();
    static FieldInfo? readerField, weatherField, stateField, centerField, lengthField, instantField;
    static ILogger? logger;

    static volatile bool on = true;
    static volatile bool failed;
    static int failLogged;
    static int lastResult = -1;

    // The cloud pass's own state. Only the thread running a pass touches it, and the game never
    // runs two passes at once: the one main-thread pass happens before the cloud thread starts.
    static WeatherSystemBase? simWeather;
    static WeatherSimulationRegion? farSim;
    static ContinuedCloudPattern? newPattern, oldPattern;

    /// <summary>The reader whose dummies are being replaced, on the thread running the pass; null elsewhere.</summary>
    [ThreadStatic] static WeatherDataReaderBase? activeReader;

    internal static bool Installed { get { lock (gate) return patched.Count > 0; } }
    internal static bool On => on;
    internal static bool Failed => failed;
    internal static string? NotAvailableReason { get; private set; } = "Far Clouds is not installed";

    internal static bool Install(ILogger log, bool fillOn, FieldInfo tileLength)
    {
        lock (gate)
        {
            logger = log;
            on = fillOn;
            if (patched.Count > 0) return true;

            if (!Resolve(out MethodInfo? pass, out MethodInfo? load, out string? reason))
            {
                NotAvailableReason = reason;
                log.Warning("[Landscapes] Far Clouds' far-weather fill is not available on this game "
                    + "version ({0}); Far Clouds works without it.", reason!);
                return false;
            }
            lengthField = tileLength;

            try
            {
                harmony ??= new Harmony(HarmonyId);
                harmony.Patch(pass!,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(FarCloudFill), nameof(BeforePass))),
                    finalizer: new HarmonyMethod(AccessTools.Method(typeof(FarCloudFill), nameof(AfterPass))));
                patched.Add(pass!);
                harmony.Patch(load!,
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(FarCloudFill), nameof(AfterLoadAdjacentSims))));
                patched.Add(load!);
            }
            catch (Exception e)
            {
                UnpatchAll();
                NotAvailableReason = "the hooks could not be applied: " + e.Message;
                log.Warning("[Landscapes] Far Clouds' far-weather fill is not available on this game "
                    + "version ({0}); Far Clouds works without it.", NotAvailableReason);
                return false;
            }

            NotAvailableReason = null;
            failed = false;
            Interlocked.Exchange(ref failLogged, 0);
            return true;
        }
    }

    internal static void Uninstall()
    {
        lock (gate)
        {
            UnpatchAll();
            NotAvailableReason = "Far Clouds is not installed";
            simWeather = null;
            farSim = null;
            newPattern = oldPattern = null;
        }
    }

    static void UnpatchAll()
    {
        foreach (MethodBase method in patched)
        {
            try
            {
                harmony?.Unpatch(method, HarmonyPatchType.All, HarmonyId);
            }
            catch (Exception e)
            {
                logger?.Warning("[Landscapes] Could not remove a far-weather fill hook cleanly: {0}", e.Message);
            }
        }
        patched.Clear();
    }

    /// <summary>
    /// Finds every game member the fill touches, by name and type. The two hooked methods both
    /// hold loops and well over 100 bytes of IL, so the JIT will not inline them past the hooks
    /// (G262); the checks hold them to that.
    /// </summary>
    internal static bool Resolve(out MethodInfo? pass, out MethodInfo? load, out string? reason)
    {
        pass = load = null;
        Type? mapType = typeof(WeatherSystemBase).Assembly.GetType(FarClouds.MapTypeName);
        if (mapType == null)
        {
            reason = "the game has no volumetric cloud renderer this build knows";
            return false;
        }

        MethodInfo? passMethod = AccessTools.DeclaredMethod(mapType, PassMethodName, new[] { typeof(int) });
        MethodInfo? loadMethod = AccessTools.DeclaredMethod(
            typeof(WeatherDataReaderBase), LoadSimsMethodName, new[] { typeof(Vec3d) });
        FieldInfo? reader = AccessTools.DeclaredField(mapType, ReaderFieldName);
        FieldInfo? weather = AccessTools.Field(mapType, WeatherFieldName);
        FieldInfo? state = AccessTools.Field(mapType, StateFieldName);
        FieldInfo? center = state == null ? null : AccessTools.Field(state.FieldType, CenterFieldName);
        FieldInfo? instant = AccessTools.Field(mapType, InstantBlendFieldName);

        if (passMethod == null || passMethod.IsStatic)
            reason = $"{FarClouds.MapTypeName}.{PassMethodName}(int) is missing";
        else if (loadMethod == null || loadMethod.IsStatic)
            reason = $"WeatherDataReaderBase.{LoadSimsMethodName}(Vec3d) is missing";
        else if (reader == null || !typeof(WeatherDataReaderBase).IsAssignableFrom(reader.FieldType))
            reason = $"{FarClouds.MapTypeName}.{ReaderFieldName} is missing";
        else if (weather == null || !typeof(WeatherSystemBase).IsAssignableFrom(weather.FieldType))
            reason = $"{FarClouds.MapTypeName}.{WeatherFieldName} is missing";
        else if (center == null || center.FieldType != typeof(Vec3i))
            reason = $"{FarClouds.MapTypeName}.{StateFieldName}.{CenterFieldName} is missing";
        else if (instant == null || instant.IsStatic || instant.FieldType != typeof(bool))
            reason = $"{FarClouds.MapTypeName}.{InstantBlendFieldName} is missing";
        else if (WeatherMembersPresent(out reason))
        {
            pass = passMethod;
            load = loadMethod;
            readerField = reader;
            weatherField = weather;
            stateField = state;
            centerField = center;
            instantField = instant;
            return true;
        }
        return false;
    }

    /// <summary>The public weather members the stand-in reads and writes directly, checked by name before any of that code is compiled.</summary>
    static bool WeatherMembersPresent(out string? reason)
    {
        (Type type, string name, Type fieldType)[] fields =
        {
            (typeof(WeatherSimulationRegion), "NewWePattern", typeof(WeatherPattern)),
            (typeof(WeatherSimulationRegion), "OldWePattern", typeof(WeatherPattern)),
            (typeof(WeatherSimulationRegion), "Weight", typeof(float)),
            (typeof(WeatherSimulationRegion), "IsDummy", typeof(bool)),
            (typeof(WeatherSimulationRegion), "weatherData", typeof(WeatherDataSnapshot)),
            (typeof(WeatherDataReaderBase), "AdjacentSims", typeof(WeatherSimulationRegion[])),
            (typeof(WeatherPattern), "State", typeof(WeatherPatternState)),
            (typeof(WeatherPattern), "config", typeof(WeatherPatternConfig)),
            (typeof(WeatherPattern), "LocationalCloudThicknessGen", typeof(SimplexNoise)),
            (typeof(WeatherPattern), "NoisePadding", typeof(int)),
            (typeof(WeatherPatternState), "nowbaseThickness", typeof(float)),
            (typeof(WeatherPatternState), "nowThicknessMul", typeof(float)),
            (typeof(WeatherSystemBase), "api", typeof(ICoreAPI)),
        };
        foreach ((Type type, string name, Type fieldType) in fields)
        {
            FieldInfo? f = type.GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
            if (f == null || f.FieldType != fieldType)
            {
                reason = $"{type.Name}.{name} is missing";
                return false;
            }
        }

        bool virtuals =
            typeof(WeatherPattern).GetMethod("GetCloudDensityAt", new[] { typeof(int), typeof(int) }) is { IsVirtual: true }
            && typeof(WeatherPattern).GetMethod("EnsureCloudTileCacheIsFresh", new[] { typeof(Vec3i) }) is { IsVirtual: true }
            && typeof(WeatherPattern).GetMethod("RegenCloudTileCache", new[] { typeof(Vec3i) }) is { IsVirtual: true }
            && typeof(WeatherPattern).GetConstructor(new[] { typeof(WeatherSystemBase), typeof(WeatherPatternConfig),
                typeof(LCGRandom), typeof(int), typeof(int) }) != null
            && typeof(WeatherSimulationRegion).GetConstructor(new[] { typeof(WeatherSystemBase), typeof(int), typeof(int) }) != null
            && typeof(WeatherSystemBase).GetMethod("getOrCreateWeatherSimForRegion", new[] { typeof(int), typeof(int) }) != null
            && typeof(WeatherSystemBase).GetProperty("CloudTileSize")?.PropertyType == typeof(int);
        reason = virtuals ? null : "the game's weather pattern no longer has the methods the fill overrides";
        return virtuals;
    }

    /// <summary>Switches the fill; the next cloud pass snaps every tile to its new target.</summary>
    internal static void SetOn(bool value, object? map)
    {
        on = value;
        // The game's own switch for "jump to the targets" instead of creeping 32/32767 a pass.
        if (map != null && instantField != null) instantField.SetValue(map, true);
    }

    /// <summary>
    /// Tiles whose clouds were continued in the last finished pass; -1 when that pass had no
    /// anchor or the fill was not running. One int, written once per pass by the cloud thread.
    /// </summary>
    internal static int LastContinued => Volatile.Read(ref lastResult);

    internal static string Describe()
    {
        if (!Installed) return $"fill not available: {NotAvailableReason}";
        if (failed) return "fill stopped after an error this session (the client log says what)";
        if (!on) return "fill off";
        int continued = LastContinued;
        return continued < 0
            ? "fill on, but the last cloud pass had no anchor (the player's region is not held yet, or clouds are not volumetric)"
            : $"fill on, {continued} tiles continued from the player's region in the last cloud pass";
    }

    internal static void BeforePass(object __instance)
    {
        activeReader = null;
        try
        {
            if (!on || failed || !FarClouds.Enabled) return;

            if (readerField!.GetValue(__instance) is not WeatherDataReaderBase reader
                || weatherField!.GetValue(__instance) is not WeatherSystemBase ws
                || stateField!.GetValue(__instance) is not { } state
                || centerField!.GetValue(state) is not Vec3i center)
            {
                return;
            }

            int tileSize = ws.CloudTileSize;
            int regionSize = ws.api.World.BlockAccessor.RegionSize;
            WeatherSimulationRegion? anchor = ws.getOrCreateWeatherSimForRegion(
                FloorDiv(center.X * tileSize, regionSize), FloorDiv(center.Z * tileSize, regionSize));
            if (anchor == null || anchor.IsDummy || anchor.NewWePattern == null || anchor.OldWePattern == null) return;

            if (farSim == null || !ReferenceEquals(simWeather, ws)) CreateStandIn(ws);
            int length = (int)lengthField!.GetValue(__instance)!;
            int halfTiles = ContinuedCloudPattern.HalfTiles(regionSize, tileSize);
            newPattern!.Bind(anchor.NewWePattern, length, halfTiles);
            oldPattern!.Bind(anchor.OldWePattern, length, halfTiles);
            farSim!.NewWePattern = newPattern;
            farSim.OldWePattern = oldPattern;
            farSim.Weight = anchor.Weight;
            farSim.weatherData = anchor.weatherData;
            activeReader = reader;
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    /// <summary>Always runs, so the mark never outlives the pass; the game's own exception passes through unchanged.</summary>
    internal static Exception? AfterPass(Exception? __exception)
    {
        int result = activeReader != null ? newPattern?.ContinuedThisPass ?? 0 : -1;
        activeReader = null;
        Volatile.Write(ref lastResult, result);
        return __exception;
    }

    internal static void AfterLoadAdjacentSims(WeatherDataReaderBase __instance)
    {
        // The one check every other caller of the shared weather code pays.
        if (activeReader == null || !ReferenceEquals(activeReader, __instance)) return;
        try
        {
            // Read once: Uninstall clears the field from the main thread while a pass may be
            // running here, and a null handed to the game would throw on its cloud thread.
            WeatherSimulationRegion? standIn = farSim;
            if (standIn == null) return;
            WeatherSimulationRegion[] sims = __instance.AdjacentSims;
            for (int i = 0; i < sims.Length; i++)
            {
                if (sims[i] != null && sims[i].IsDummy) sims[i] = standIn;
            }
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    // Kept out of BeforePass so a constructor this game does not have fails inside its try.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CreateStandIn(WeatherSystemBase ws)
    {
        Func<double> timeAxis = () => ws.api.World.Calendar.TotalDays / 10.0;
        newPattern = new ContinuedCloudPattern(ws, counts: true, timeAxis);
        oldPattern = new ContinuedCloudPattern(ws, counts: false, timeAxis);
        // Region 0,0 puts its tile base at 0, so the game hands GetCloudDensityAt absolute tiles.
        farSim = new WeatherSimulationRegion(ws, 0, 0);
        simWeather = ws;
    }

    static int FloorDiv(int a, int b) => (int)Math.Floor((double)a / b);

    /// <summary>Stops the fill for the session and says so once. Never throws.</summary>
    internal static void Fail(Exception e)
    {
        failed = true;
        activeReader = null;
        if (Interlocked.Exchange(ref failLogged, 1) != 0) return;
        try
        {
            logger?.Error("[Landscapes] Far Clouds' far-weather fill failed and is off for this session; "
                + "the game's clouds carry on as they are without it. {0}", e);
        }
        catch
        {
        }
    }
}

/// <summary>
/// One of the anchor's two weather patterns (new and old), answering for any tile on the grid.
///
/// The game's own pattern keeps a cache of one region plus <see cref="WeatherPattern.NoisePadding"/>
/// tiles and clamps lookups at its edge, so it cannot answer far away. This evaluates the same
/// noise at the far tile instead. From <c>RegenCloudTileCache</c> and <c>GetCloudDensityAt</c>, a
/// region with tile base <c>b</c> fed tile offset <c>o</c> stores at index <c>k = dx + P</c> the
/// noise at <c>(b + o + k - T/2 - P) / 20</c>, with <c>T = ceil(RegionSize / CloudTileSize) + 2P</c>.
/// For tile <c>X = b + dx</c> that is <c>(X + o - T/2) / 20</c>, the same for every region, so
/// continuing it from the anchor matches the anchor's own value wherever the anchor's cache reaches.
/// The time axis is the game's <c>TotalDays / 10</c>, taken when the game would refresh its own
/// cache: when the wind tile offset or the noise changes.
/// </summary>
internal sealed class ContinuedCloudPattern : WeatherPattern
{
    readonly bool counts;
    readonly Func<double> timeAxis;
    SimplexNoise? noise;
    int halfTiles = int.MinValue;
    int offsetX, offsetZ;
    bool offsetKnown;
    int generation;
    double time;

    // A ring over the grid, addressed by absolute tile modulo the grid width, so a moving player
    // recomputes only the new edge. A cell is valid for one tile and one generation.
    int length;
    int[] cellX = Array.Empty<int>();
    int[] cellZ = Array.Empty<int>();
    int[] cellGeneration = Array.Empty<int>();
    int[] cellPass = Array.Empty<int>();
    double[] cellNoise = Array.Empty<double>();
    int pass;

    /// <summary>Distinct tiles that read this pattern in the current pass (counted on the new pattern only).</summary>
    internal int ContinuedThisPass { get; private set; }

    internal ContinuedCloudPattern(WeatherSystemBase ws, bool counts, Func<double> timeAxis)
        : base(ws, null!, null!, 0, 0)
    {
        this.counts = counts;
        this.timeAxis = timeAxis;
    }

    /// <summary>The game's <c>tilesPerRegion / 2</c>.</summary>
    internal static int HalfTiles(int regionSize, int tileSize) =>
        ((int)Math.Ceiling((float)regionSize / tileSize) + 2 * NoisePadding) / 2;

    /// <summary>The noise coordinate the game uses for absolute tile <paramref name="tile"/>.</summary>
    internal static double NoiseCoordinate(int tile, int tileOffset, int halfTiles) =>
        (double)(tile + tileOffset - halfTiles) / 20.0;

    /// <summary>Takes the anchor pattern for this pass. Its state is shared, so it is read live.</summary>
    internal void Bind(WeatherPattern source, int gridLength, int half)
    {
        State = source.State;
        config = source.config;
        if (!ReferenceEquals(source.LocationalCloudThicknessGen, noise) || half != halfTiles)
        {
            noise = source.LocationalCloudThicknessGen;
            halfTiles = half;
            Invalidate();
        }
        if (gridLength != length && gridLength > 0)
        {
            length = gridLength;
            int cells = gridLength * gridLength;
            cellX = new int[cells];
            cellZ = new int[cells];
            cellGeneration = new int[cells];
            cellPass = new int[cells];
            cellNoise = new double[cells];
            Invalidate();
        }
        pass++;
        ContinuedThisPass = 0;
    }

    void Invalidate()
    {
        generation++;
        time = timeAxis();
    }

    public override void EnsureCloudTileCacheIsFresh(Vec3i tileOffset)
    {
        try
        {
            if (offsetKnown && tileOffset.X == offsetX && tileOffset.Z == offsetZ) return;
            offsetX = tileOffset.X;
            offsetZ = tileOffset.Z;
            offsetKnown = true;
            Invalidate();
        }
        catch (Exception e)
        {
            FarCloudFill.Fail(e);
        }
    }

    public override void RegenCloudTileCache(Vec3i tileOffset)
    {
    }

    /// <summary>The game's formula, at absolute tile <paramref name="dx"/>, <paramref name="dz"/>.</summary>
    public override double GetCloudDensityAt(int dx, int dz)
    {
        try
        {
            WeatherPatternState state = State;
            return GameMath.Clamp(state.nowbaseThickness + Noise(dx, dz), 0.0, 1.0) * state.nowThicknessMul;
        }
        catch (Exception e)
        {
            FarCloudFill.Fail(e);
            return 0.0;
        }
    }

    double Noise(int x, int z)
    {
        if (length <= 0) return Evaluate(x, z);
        int index = Mod(x, length) * length + Mod(z, length);
        if (counts && cellPass[index] != pass)
        {
            cellPass[index] = pass;
            ContinuedThisPass++;
        }
        if (cellGeneration[index] == generation && cellX[index] == x && cellZ[index] == z) return cellNoise[index];
        double value = Evaluate(x, z);
        cellX[index] = x;
        cellZ[index] = z;
        cellGeneration[index] = generation;
        cellNoise[index] = value;
        return value;
    }

    // A pattern with no locational noise has a cache of zeros in the game.
    double Evaluate(int x, int z) => noise == null ? 0.0 : GameMath.Clamp(noise.Noise(
        NoiseCoordinate(x, offsetX, halfTiles), NoiseCoordinate(z, offsetZ, halfTiles), time), 0.0, 1.0);

    static int Mod(int a, int m)
    {
        int r = a % m;
        return r < 0 ? r + m : r;
    }
}
