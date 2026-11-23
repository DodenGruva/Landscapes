using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons.Render;

/// <summary>
/// Far-weather fill: with Far Clouds on, the part of the game's cloud grid over map regions the
/// client does not hold gets clouds, instead of the empty sky the game's placeholder ("dummy")
/// weather gives there. The client never receives the weather far away; this follows the game's
/// own rules with the land's climate instead.
///
/// <para><b>Climate mode</b> (the default). Two pieces, each the game's own rule fed the climate
/// the client does not have:</para>
/// <list type="bullet">
/// <item>Rain fronts. Rain cloud is one world-wide field (<c>WeatherSystemBase.GetRainCloudness</c>:
/// two world-seeded noises plus the land's rainfall). The game's <c>LoadLerp</c> zeroes it for a
/// tile whose region is not held, so far tiles never get rain cloud. A postfix computes it there
/// from the rainfall in <see cref="CloudClimateSnapshot"/>, at the same position and with the same
/// clamp, so a storm on the horizon is the real one and is still there when the player arrives.</item>
/// <item>Weather type. Each far region gets one of the game's weather patterns, picked
/// deterministically with the game's weights (<c>getWeight</c>) from that region's climate, the
/// region's 3x3 group as the game seeds it, and an epoch of a pattern's average duration
/// (<see cref="FarWeatherPick"/>). One stand-in simulation per pattern carries the game's own
/// pattern for that config, its own rolled state and ambient. The <c>LoadAdjacentSims</c> postfix
/// puts, into each dummy slot, the stand-in for the pattern picked for that slot's region.</item>
/// </list>
/// <para><b>Local mode</b> is 0.5.3-dev.2's: every far slot copies the player's own region.</para>
///
/// <para>The game then blends and creeps every value exactly as it does between real regions.
/// Scope: only the map renderer's own reader, only on the thread running its pass, only while Far
/// Clouds and the fill are on. Every other caller of the shared weather code, the simple cloud
/// mode and the server included, sees the game's own behaviour. Everything the cloud thread
/// reads from the main thread is either a game value the game itself reads there, or an
/// immutable snapshot swapped in by one reference write.</para>
///
/// <para>Fails soft: every member is found by name first. If the rain part or the pattern part
/// cannot be resolved, the other still runs and the status says which. If neither base part
/// resolves the fill is not installed and Far Clouds works without it. Anything our code throws on
/// the cloud thread is caught (an exception escaping that thread ends the game), the fill stops
/// for the session, and one line says why.</para>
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
    internal const string LoadLerpMethodName = "LoadLerp";
    internal const string HereRegionFieldName = "hereMapRegion";

    internal enum Mode { Climate, Local }

    static readonly object gate = new();
    static Harmony? harmony;
    static readonly List<MethodBase> patched = new();
    static FieldInfo? readerField, weatherField, stateField, centerField, instantField;
    static AccessTools.FieldRef<object, int>? lengthRef;
    static AccessTools.FieldRef<WeatherDataReaderBase, IMapRegion>? hereRef;
    static ILogger? logger;

    static volatile bool on = true;
    static volatile bool localMode;
    static volatile bool failed;
    static int failLogged;

    /// <summary>The last finished pass, packed by <see cref="PassStats"/>; -1 when no pass ran the fill.</summary>
    static long lastStats = -1;

    /// <summary>What the cloud thread keeps between passes. Replaced, never mutated, by the main thread.</summary>
    static FillState? state;

    /// <summary>The weather system the last pass ran with, for the status line; written by the cloud thread.</summary>
    static volatile WeatherSystemBase? lastWeather;

    /// <summary>The state of the pass running on this thread; null on every other thread.</summary>
    [ThreadStatic] static FillState? active;

    internal static bool Installed { get { lock (gate) return patched.Count > 0; } }
    internal static bool On => on;
    internal static Mode CurrentMode => localMode ? Mode.Local : Mode.Climate;
    internal static bool Failed => failed;
    internal static bool RainAvailable { get; private set; }
    internal static bool PatternsAvailable { get; private set; }
    internal static string? NotAvailableReason { get; private set; } = "Far Clouds is not installed";
    internal static string? RainUnavailableReason { get; private set; }
    internal static string? PatternsUnavailableReason { get; private set; }

    internal static bool Install(ILogger log, bool fillOn, bool local, FieldInfo tileLength)
    {
        lock (gate)
        {
            logger = log;
            on = fillOn;
            localMode = local;
            if (patched.Count > 0) return true;

            if (!Resolve(out MethodInfo? pass, out MethodInfo? load, out MethodInfo? lerp, out string? reason))
            {
                NotAvailableReason = reason;
                log.Warning("[Landscapes] Far Clouds' far-weather fill is not available on this game "
                    + "version ({0}); Far Clouds works without it.", reason!);
                return false;
            }

            try
            {
                lengthRef = AccessTools.FieldRefAccess<int>(tileLength.DeclaringType!, tileLength.Name);
                harmony ??= new Harmony(HarmonyId);
                harmony.Patch(pass!,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(FarCloudFill), nameof(BeforePass))),
                    finalizer: new HarmonyMethod(AccessTools.Method(typeof(FarCloudFill), nameof(AfterPass))));
                patched.Add(pass!);
                harmony.Patch(load!,
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(FarCloudFill), nameof(AfterLoadAdjacentSims))));
                patched.Add(load!);
                if (lerp != null)
                {
                    harmony.Patch(lerp,
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(FarCloudFill), nameof(AfterLoadLerp))));
                    patched.Add(lerp);
                }
            }
            catch (Exception e)
            {
                UnpatchAll();
                NotAvailableReason = "the hooks could not be applied: " + e.Message;
                log.Warning("[Landscapes] Far Clouds' far-weather fill is not available on this game "
                    + "version ({0}); Far Clouds works without it.", NotAvailableReason);
                return false;
            }

            if (!RainAvailable)
                log.Warning("[Landscapes] Far Clouds' far rain fronts are not available on this game version ({0}); "
                    + "far weather types still follow the climate.", RainUnavailableReason!);
            if (!PatternsAvailable)
                log.Warning("[Landscapes] Far Clouds' climate weather types are not available on this game version "
                    + "({0}); far tiles copy the player's weather instead.", PatternsUnavailableReason!);

            NotAvailableReason = null;
            failed = false;
            Interlocked.Exchange(ref failLogged, 0);
            Volatile.Write(ref lastStats, -1);
            state = new FillState();
            return true;
        }
    }

    internal static void Uninstall()
    {
        lock (gate)
        {
            UnpatchAll();
            NotAvailableReason = "Far Clouds is not installed";
            // A pass running now keeps its own reference (see active) and finishes on it.
            state = null;
            CloudClimateSnapshot.Clear();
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
    /// Finds every game member the fill touches, by name and type. <paramref name="lerp"/> is null
    /// when only the rain part is missing. The hooked methods all hold loops or well over 100 bytes
    /// of IL, so the JIT will not inline them past the hooks (G262); the checks hold them to that.
    /// </summary>
    internal static bool Resolve(out MethodInfo? pass, out MethodInfo? load, out MethodInfo? lerp, out string? reason)
    {
        pass = load = lerp = null;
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
        FieldInfo? stateInfo = AccessTools.Field(mapType, StateFieldName);
        FieldInfo? center = stateInfo == null ? null : AccessTools.Field(stateInfo.FieldType, CenterFieldName);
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
            stateField = stateInfo;
            centerField = center;
            instantField = instant;
            lerp = ResolveRain();
            PatternsAvailable = PatternMembersPresent(out string? patternsReason);
            PatternsUnavailableReason = patternsReason;
            return true;
        }
        return false;
    }

    /// <summary>The rain part: the game's LoadLerp, its private here-region and the rain field. Null when any is missing.</summary>
    static MethodInfo? ResolveRain()
    {
        MethodInfo? lerp = AccessTools.DeclaredMethod(typeof(WeatherDataReaderBase), LoadLerpMethodName,
            new[] { typeof(Vec3d), typeof(bool), typeof(float), typeof(float), typeof(float) });
        FieldInfo? here = AccessTools.DeclaredField(typeof(WeatherDataReaderBase), HereRegionFieldName);
        MethodInfo? cloudness = typeof(WeatherSystemBase).GetMethod("GetRainCloudness",
            new[] { typeof(ClimateCondition), typeof(double), typeof(double), typeof(double) });
        FieldInfo? overlay = typeof(WeatherDataReaderBase).GetField("lerpRainCloudOverlay");

        string? reason = null;
        if (lerp == null || lerp.IsStatic) reason = "WeatherDataReaderBase.LoadLerp is missing";
        else if (here == null || here.FieldType != typeof(IMapRegion)) reason = "WeatherDataReaderBase.hereMapRegion is missing";
        else if (cloudness == null || cloudness.ReturnType != typeof(float)) reason = "WeatherSystemBase.GetRainCloudness is missing";
        else if (overlay == null || overlay.FieldType != typeof(float)) reason = "WeatherDataReaderBase.lerpRainCloudOverlay is missing";
        else
        {
            try
            {
                hereRef = AccessTools.FieldRefAccess<WeatherDataReaderBase, IMapRegion>(HereRegionFieldName);
            }
            catch (Exception e)
            {
                reason = "WeatherDataReaderBase.hereMapRegion cannot be read: " + e.Message;
            }
        }
        RainAvailable = reason == null;
        RainUnavailableReason = reason;
        return reason == null ? lerp : null;
    }

    static bool PatternMembersPresent(out string? reason)
    {
        reason = null;
        if (typeof(WeatherSystemBase).GetField("WeatherConfigs")?.FieldType != typeof(WeatherPatternConfig[]))
            reason = "WeatherSystemBase.WeatherConfigs is missing";
        else if (typeof(ConditionalPatternConfig).GetMethod("getWeight", new[] { typeof(float), typeof(float) }) == null)
            reason = "ConditionalPatternConfig.getWeight is missing";
        else if (typeof(WeatherPattern).GetMethod("Initialize", new[] { typeof(int), typeof(int) }) == null
                 || typeof(WeatherPattern).GetMethod("OnBeginUse", Type.EmptyTypes) == null)
            reason = "WeatherPattern.Initialize or OnBeginUse is missing";
        else if (typeof(WeatherDataSnapshot).GetMethod("SetAmbient", new[] { typeof(WeatherPattern), typeof(float) }) == null)
            reason = "WeatherDataSnapshot.SetAmbient is missing";
        else if (typeof(WeatherPatternConfig).GetField("DurationHours") == null)
            reason = "WeatherPatternConfig.DurationHours is missing";
        return reason == null;
    }

    /// <summary>The public weather members the stand-ins read and write directly, checked by name before any of that code is compiled.</summary>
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
            (typeof(WeatherDataSnapshot), "climateCond", typeof(ClimateCondition)),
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

    /// <summary>Switches the fill and its mode; the next cloud pass snaps every tile to its new target.</summary>
    internal static void Set(bool value, bool local, object? map)
    {
        on = value;
        localMode = local;
        // The game's own switch for "jump to the targets" instead of creeping 32/32767 a pass.
        if (map != null && instantField != null) instantField.SetValue(map, true);
    }

    /// <summary>The last finished pass's numbers; null when no pass ran the fill.</summary>
    internal static PassStats? LastPass
    {
        get
        {
            long packed = Volatile.Read(ref lastStats);
            return packed < 0 ? null : PassStats.Unpack(packed);
        }
    }

    internal static string Describe()
    {
        if (!Installed) return $"fill not available: {NotAvailableReason}";
        if (failed) return "fill stopped after an error this session (the client log says what)";
        if (!on) return "fill off";

        bool climate = !localMode;
        string mode = !climate ? "local (far tiles copy the player's weather)"
            : (RainAvailable, PatternsAvailable) switch
            {
                (true, true) => "climate (far weather types and rain fronts follow the land)",
                (true, false) => $"climate, rain fronts only (weather types copy the player's: {PatternsUnavailableReason})",
                (false, true) => $"climate, weather types only (no far rain fronts: {RainUnavailableReason})",
                _ => "climate unavailable, so local",
            };

        PassStats? last = LastPass;
        if (last == null)
            return $"fill {mode}; no cloud pass has used it yet (the player's region is not held yet, or clouds are not volumetric)";
        PassStats s = last.Value;
        string text = $"fill {mode}; last pass continued {s.Continued} tiles";
        if (climate)
        {
            text += $", {s.Types} weather types in the far sky, {s.Rainy} far tiles with rain cloud";
            text += FixedPrecipitationNote(lastWeather?.OverridePrecipitation) + ". ";
            text += CloudClimateSnapshot.Current is { } snap
                ? $"Far climate from the terrain climate field: real under {Percent(s.RealClimate, s.Continued)} of continued tiles, "
                    + $"{snap.KnownCells} of {snap.Cells} field cells known, the rest spread from the nearest known"
                : "No terrain climate field yet, so every far region uses the climate of the player's region";
        }
        return text;
    }

    /// <summary>
    /// A world's `/weather setprecip` value is saved with it and lasts until `/weather setprecipa`. While
    /// it is set the game's rain cloud is the same everywhere, near and far, so there are no rain fronts
    /// to see; the status says so rather than leave it looking like a fault.
    /// </summary>
    internal static string FixedPrecipitationNote(float? overridePrecipitation) =>
        overridePrecipitation is not float fixedTo ? ""
        : $" (precipitation is fixed at {fixedTo.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} by "
            + "/weather setprecip, so rain cloud is the same everywhere and there are no rain fronts; "
            + "/weather setprecipa lets the weather choose again)";

    static string Percent(int part, int whole) => whole <= 0 ? "0%" : $"{100.0 * part / whole:0}%";

    internal static void BeforePass(object __instance)
    {
        active = null;
        try
        {
            FillState? s = state;
            if (s == null || !on || failed || !FarClouds.Enabled) return;

            if (readerField!.GetValue(__instance) is not WeatherDataReaderBase reader
                || weatherField!.GetValue(__instance) is not WeatherSystemBase ws
                || stateField!.GetValue(__instance) is not { } tileState
                || centerField!.GetValue(tileState) is not Vec3i center)
            {
                return;
            }

            lastWeather = ws;
            if (s.Begin(reader, ws, center, lengthRef!(__instance),
                    localPatterns: localMode || !PatternsAvailable, rain: !localMode && RainAvailable))
                active = s;
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    /// <summary>Always runs, so the mark never outlives the pass; the game's own exception passes through unchanged.</summary>
    internal static Exception? AfterPass(Exception? __exception)
    {
        FillState? s = active;
        active = null;
        Volatile.Write(ref lastStats, s == null ? -1 : s.Stats.Pack());
        return __exception;
    }

    /// <summary>Puts a stand-in into every dummy slot of the marked reader. <c>__0</c> is the game's tile position.</summary>
    internal static void AfterLoadAdjacentSims(WeatherDataReaderBase __instance, Vec3d __0)
    {
        // The one check every other caller of the shared weather code pays.
        FillState? s = active;
        if (s == null || !ReferenceEquals(s.Reader, __instance)) return;
        try
        {
            s.ReplaceDummies(__instance.AdjacentSims, __0);
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    /// <summary>
    /// Rain cloud for tiles whose region is not held. The game zeroed both lerps there; on a
    /// refresh pass (<c>__1</c> false) this puts the game's own rain-cloud value for the tile, on a
    /// reuse pass it hands back the tile's stored argument (<c>__2</c>), as the game does for held
    /// regions. Held tiles are not touched.
    /// </summary>
    internal static void AfterLoadLerp(WeatherDataReaderBase __instance, Vec3d __0, bool __1, float __2)
    {
        FillState? s = active;
        if (s == null || !ReferenceEquals(s.Reader, __instance)) return;
        try
        {
            if (hereRef!(__instance)?.ClimateMap != null) return;
            __instance.lerpRainCloudOverlay = s.RainForFarTile(__0, __1, __2);
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    /// <summary>Stops the fill for the session and says so once. Never throws.</summary>
    internal static void Fail(Exception e)
    {
        failed = true;
        active = null;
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

    /// <summary>One pass's numbers, packed into one long so the main thread reads them in one atomic read.</summary>
    /// <remarks>
    /// Three 16-bit counts (up to 65,535 each; a 200-tile grid has 40,000 tiles) in bits 0-47 and
    /// the type count (at most 64) in bits 48-55, so the packed value is never negative and -1
    /// stays free to mean "no pass".
    /// </remarks>
    internal readonly record struct PassStats(int Continued, int Rainy, int RealClimate, int Types)
    {
        internal long Pack() =>
            Field(Continued, 0xFFFF) | (Field(Rainy, 0xFFFF) << 16)
            | (Field(RealClimate, 0xFFFF) << 32) | (Field(Types, 0xFF) << 48);

        internal static PassStats Unpack(long v) => new(
            (int)(v & 0xFFFF), (int)((v >> 16) & 0xFFFF), (int)((v >> 32) & 0xFFFF), (int)((v >> 48) & 0xFF));

        static long Field(int value, int max) => Math.Clamp(value, 0, max);
    }

    /// <summary>
    /// Everything the cloud thread keeps between passes. Touched only by the thread running a pass;
    /// the game never runs two passes at once (its one main-thread pass happens before the cloud
    /// thread starts).
    /// </summary>
    internal sealed class FillState
    {
        internal WeatherDataReaderBase? Reader;
        WeatherSystemBase? ws;
        bool local, rain;
        int regionSize, seaLevel, halfTiles, gridLength, worldSeed;
        double totalDays, totalHours, hoursPerDay;
        CloudClimateSnapshot? climate;
        int climateGeneration;

        // The fallback climate when there is no snapshot: the player's own region.
        bool fallbackKnown;
        float fallbackRainfall, fallbackTemperature;

        // Local mode: one stand-in copying the player's region.
        WeatherSimulationRegion? localSim;
        ContinuedCloudPattern? localNew, localOld;

        // Climate mode: one stand-in per weather pattern config, made when first picked.
        WeatherPatternConfig[]? configs;
        StandIn?[] standIns = Array.Empty<StandIn?>();
        int stateEpoch = int.MinValue;
        readonly Dictionary<long, Pick> picks = new(1024);
        readonly ClimateCondition scratch = new();
        int pass;

        int continued, rainy, real;
        ulong typesSeen;

        internal PassStats Stats => new(continued, rainy, real, BitOperations.PopCount(typesSeen));

        /// <summary>For the checks: a state holding only what the rain rule reads, as <see cref="Begin"/> leaves it.</summary>
        internal static FillState ForRainCheck(WeatherSystemBase ws, CloudClimateSnapshot? climate, int seaLevel, double totalDays) =>
            new() { ws = ws, climate = climate, seaLevel = seaLevel, totalDays = totalDays, rain = true };

        record struct Pick(long Epoch, int ClimateGeneration, int Pattern);

        internal sealed class StandIn
        {
            internal readonly WeatherSimulationRegion Sim;
            internal readonly WeatherPattern Source;
            internal readonly ContinuedCloudPattern Pattern;
            readonly LCGRandom rand;
            internal int LastUsedPass;

            internal StandIn(WeatherSystemBase ws, WeatherPatternConfig config, int index, int seed)
            {
                // The game's own pattern for this config: Initialize gives it the world-wide noise field
                // every region's pattern of this index has (seed + index + 1512). It rolls its state
                // from the rand it is given, which stays ours.
                rand = new LCGRandom(seed);
                Source = new WeatherPattern(ws, config, rand, 0, 0);
                Source.Initialize(index, seed);
                Pattern = new ContinuedCloudPattern(ws, () => ws.api.World.Calendar.TotalDays / 10.0);
                // Region 0,0 puts its tile base at 0, so the game hands GetCloudDensityAt absolute tiles.
                Sim = new WeatherSimulationRegion(ws, 0, 0)
                {
                    NewWePattern = Pattern,
                    OldWePattern = Pattern,
                    Weight = 1f,
                };
                // The simulation's own snapshot, which its constructor gives a populated Ambient (and,
                // on the client, the game's fog colour); WeatherDataSnapshot's constructor gives it an
                // all-zero climate. SetAmbient reads only climateCond.WorldgenRainfall, to weight the two
                // fog terms; nothing the cloud pass reads depends on it. Made sure of here rather than
                // trusted to either constructor.
                Sim.weatherData ??= new WeatherDataSnapshot();
                Sim.weatherData.Ambient ??= new AmbientModifier().EnsurePopulated();
                Sim.weatherData.climateCond ??= new ClimateCondition();
            }

            /// <summary>Rolls this pattern's state for an epoch with a repeatable rand, and sets its ambient the way the game does for one pattern.</summary>
            internal void Roll(int index, int epoch)
            {
                rand.InitPositionSeed(index, epoch);
                Source.OnBeginUse();
                Sim.weatherData.SetAmbient(Source, 0f);
            }
        }

        /// <summary>Takes this pass's inputs. False when the fill cannot run this pass.</summary>
        internal bool Begin(WeatherDataReaderBase reader, WeatherSystemBase weather, Vec3i center, int length,
            bool localPatterns, bool rain)
        {
            Reader = reader;
            ws = weather;
            local = localPatterns;
            this.rain = rain;
            continued = rainy = real = 0;
            typesSeen = 0;
            pass++;

            int tileSize = weather.CloudTileSize;
            regionSize = weather.api.World.BlockAccessor.RegionSize;
            seaLevel = weather.api.World.SeaLevel;
            worldSeed = weather.api.World.Seed;
            halfTiles = ContinuedCloudPattern.HalfTiles(regionSize, tileSize);
            gridLength = length;
            IGameCalendar calendar = weather.api.World.Calendar;
            totalDays = calendar.TotalDays;
            totalHours = calendar.TotalHours;
            hoursPerDay = calendar.HoursPerDay;

            CloudClimateSnapshot? snapshot = CloudClimateSnapshot.Current;
            if (!ReferenceEquals(snapshot, climate))
            {
                climate = snapshot;
                climateGeneration++;
            }

            WeatherSimulationRegion? anchor = weather.getOrCreateWeatherSimForRegion(
                FloorDiv(center.X * tileSize, regionSize), FloorDiv(center.Z * tileSize, regionSize));
            bool anchorUsable = anchor != null && !anchor.IsDummy;
            fallbackKnown = false;
            if (anchorUsable && anchor!.weatherData?.climateCond is { } cond)
            {
                fallbackKnown = true;
                fallbackRainfall = cond.WorldgenRainfall;
                fallbackTemperature = cond.WorldGenTemperature;
            }

            if (local)
            {
                if (!anchorUsable || anchor!.NewWePattern == null || anchor.OldWePattern == null) return false;
                // Rain fronts without climate weather types still need a climate to follow.
                this.rain = rain && (climate != null || fallbackKnown);
                if (localSim == null)
                {
                    localNew = new ContinuedCloudPattern(weather, () => weather.api.World.Calendar.TotalDays / 10.0);
                    localOld = new ContinuedCloudPattern(weather, () => weather.api.World.Calendar.TotalDays / 10.0);
                    localSim = new WeatherSimulationRegion(weather, 0, 0);
                }
                localNew!.Bind(anchor.NewWePattern, length, halfTiles);
                localOld!.Bind(anchor.OldWePattern, length, halfTiles);
                localSim.NewWePattern = localNew;
                localSim.OldWePattern = localOld;
                localSim.Weight = anchor.Weight;
                localSim.weatherData = anchor.weatherData;
                return true;
            }

            // Without a snapshot the climate comes from the player's region; without either there is nothing to follow.
            if (climate == null && !fallbackKnown) return false;
            PrepareStandIns(weather);
            return true;
        }

        void PrepareStandIns(WeatherSystemBase weather)
        {
            WeatherPatternConfig[]? current = weather.WeatherConfigs;
            if (current == null || current.Length == 0) return;
            if (!ReferenceEquals(current, configs))
            {
                // The server sent new weather assets: every stand-in belongs to the old ones.
                configs = current;
                standIns = new StandIn?[current.Length];
                picks.Clear();
                stateEpoch = int.MinValue;
            }

            int epoch = (int)Math.Floor(totalHours / FarWeatherPick.EpochHours);
            bool reroll = epoch != stateEpoch;
            stateEpoch = epoch;
            for (int i = 0; i < standIns.Length; i++)
            {
                StandIn? standIn = standIns[i];
                if (standIn == null) continue;
                if (reroll) standIn.Roll(i, epoch);
                // Patterns not picked for a while give their cache back.
                if (pass - standIn.LastUsedPass > 1000) standIn.Pattern.Release();
                standIn.Pattern.Bind(standIn.Source, gridLength, halfTiles);
            }
        }

        internal void ReplaceDummies(WeatherSimulationRegion[] sims, Vec3d pos)
        {
            if (local)
            {
                WeatherSimulationRegion? standIn = localSim;
                if (standIn == null) return;
                for (int i = 0; i < sims.Length; i++)
                {
                    if (sims[i] != null && sims[i].IsDummy) sims[i] = standIn;
                }
                return;
            }

            // The game's own slot order: region (round(x / R) - 1 + i, round(z / R) - 1 + j), i outer.
            int baseX = (int)Math.Round(pos.X / regionSize) - 1;
            int baseZ = (int)Math.Round(pos.Z / regionSize) - 1;
            int slot = 0;
            for (int i = 0; i <= 1 && slot < sims.Length; i++)
            {
                for (int j = 0; j <= 1 && slot < sims.Length; j++, slot++)
                {
                    if (sims[slot] == null || !sims[slot].IsDummy) continue;
                    WeatherSimulationRegion? standIn = StandInFor(baseX + i, baseZ + j);
                    if (standIn != null) sims[slot] = standIn;
                }
            }
        }

        WeatherSimulationRegion? StandInFor(int regionX, int regionZ)
        {
            WeatherPatternConfig[]? current = configs;
            if (current == null || standIns.Length != current.Length) return null;

            long key = ((long)regionX << 32) | (uint)regionZ;
            long epoch = FarWeatherPick.Epoch(worldSeed, regionX, regionZ, totalHours);
            if (!picks.TryGetValue(key, out Pick pick) || pick.Epoch != epoch || pick.ClimateGeneration != climateGeneration)
            {
                pick = new Pick(epoch, climateGeneration, PickPattern(current, regionX, regionZ, epoch));
                if (picks.Count >= 8192) picks.Clear();
                picks[key] = pick;
            }

            int index = pick.Pattern;
            StandIn? standIn = standIns[index];
            if (standIn == null)
            {
                standIn = standIns[index] = new StandIn(ws!, current[index], index, worldSeed);
                standIn.Roll(index, stateEpoch);
                standIn.Pattern.Bind(standIn.Source, gridLength, halfTiles);
            }
            standIn.LastUsedPass = pass;
            if (index < 64) typesSeen |= 1UL << index;
            return standIn.Sim;
        }

        /// <summary>
        /// The game's choice for a region (<c>RandomWeatherPattern</c>): every pattern weighted by
        /// <c>getWeight(rainfall, temperature)</c> and one draw. The game's inputs are the region's
        /// current climate at its centre: rainfall is the precipitation there now
        /// (<c>Clamp(rain cloudness - 0.5, 0, 1)</c>, from its NowValues climate read), taken here
        /// at the start of the epoch; temperature is the region's.
        /// </summary>
        int PickPattern(WeatherPatternConfig[] current, int regionX, int regionZ, long epoch)
        {
            int blockX = regionX * regionSize + regionSize / 2;
            int blockZ = regionZ * regionSize + regionSize / 2;
            ClimateAt(blockX, blockZ, out float rainfall, out float temperature, out _);
            double startDays = FarWeatherPick.EpochStartHours(worldSeed, regionX, regionZ, epoch) / Math.Max(1.0, hoursPerDay);
            float precipitation = GameMath.Clamp(
                FarWeatherPick.RainCloudness(ws!, scratch, rainfall, blockX, blockZ, startDays) - 0.5f, 0f, 1f);
            double draw = FarWeatherPick.Draw(worldSeed, regionX, regionZ, epoch);
            return FarWeatherPick.Pick(current, precipitation, temperature, draw);
        }

        /// <summary>
        /// The rainfall the game's climate read would give at sea level (0-1, the height terms
        /// applied) and the world-generation temperature there, from the snapshot or the fallback.
        /// </summary>
        void ClimateAt(int blockX, int blockZ, out float rainfall, out float temperature, out bool isReal)
        {
            if (climate != null)
            {
                climate.At(blockX, blockZ, out float rawTemperature, out float rawRainfall, out isReal);
                rainfall = FarWeatherPick.GameRainfall(rawRainfall, seaLevel);
                temperature = Climate.GetScaledAdjustedTemperatureFloatClient((int)rawTemperature, 0);
                return;
            }
            rainfall = fallbackRainfall;
            temperature = fallbackTemperature;
            isReal = false;
        }

        internal float RainForFarTile(Vec3d pos, bool useArgValues, float storedOverlay)
        {
            continued++;
            if (!rain) return 0f;

            // The tile's own region and position, as the game's LoadLerp would take them.
            int blockX = (int)pos.X;
            int blockZ = (int)pos.Z;
            ClimateAt(blockX, blockZ, out float rainfall, out _, out bool isReal);
            if (isReal) real++;

            float overlay = useArgValues
                ? storedOverlay
                : GameMath.Clamp(FarWeatherPick.RainCloudness(ws!, scratch, rainfall, blockX, blockZ, totalDays), 0f, 1f);
            if (overlay > 0f) rainy++;
            return overlay;
        }
    }

    static int FloorDiv(int a, int b) => (int)Math.Floor((double)a / b);
}

/// <summary>
/// The climate the cloud thread may read: an immutable copy of the terrain climate field's
/// published cells, swapped in by one reference write on the main thread. 64-block cells, the
/// field's own: copying them is 64 KB every 30 seconds at most, and coarser cells would only add
/// a resampling error to a lookup that costs the same.
/// </summary>
internal sealed class CloudClimateSnapshot
{
    static CloudClimateSnapshot? current;
    static long publishedBuild = -1;

    readonly int[] texels;
    readonly int minCellX, minCellZ, capacity;

    internal CloudClimateSnapshot(int[] texels, int minCellX, int minCellZ, int capacity, int knownCells)
    {
        this.texels = texels;
        this.minCellX = minCellX;
        this.minCellZ = minCellZ;
        this.capacity = capacity;
        KnownCells = knownCells;
    }

    internal static CloudClimateSnapshot? Current => Volatile.Read(ref current);
    internal int KnownCells { get; }
    internal int Cells => capacity * capacity;

    /// <summary>Main thread only: takes a new copy when the field has published a new build.</summary>
    internal static void Publish(LodClimateField? field)
    {
        if (field == null || !field.Active)
        {
            if (current != null) Volatile.Write(ref current, null);
            publishedBuild = -1;
            return;
        }
        if (field.Builds == publishedBuild) return;
        publishedBuild = field.Builds;
        Volatile.Write(ref current, new CloudClimateSnapshot(
            (int[])field.Texels.Clone(), field.MinCellX, field.MinCellZ, field.Capacity, field.KnownCells));
    }

    internal static void Clear()
    {
        Volatile.Write(ref current, null);
        publishedBuild = -1;
    }

    /// <summary>
    /// Raw temperature and rainfall (0-255) at a world position, bilinear between cell centres and
    /// clamped to the window, as <see cref="LodClimateField.TryClimateAt"/> reads the same cells.
    /// <paramref name="isReal"/> is true when all four cells were real answers, not spread.
    /// </summary>
    internal void At(double blockX, double blockZ, out float temperature, out float rainfall, out bool isReal)
    {
        double fx = blockX / LodClimateField.CellBlocks - 0.5;
        double fz = blockZ / LodClimateField.CellBlocks - 0.5;
        int cx = Math.Clamp((int)Math.Floor(fx), minCellX, minCellX + capacity - 2);
        int cz = Math.Clamp((int)Math.Floor(fz), minCellZ, minCellZ + capacity - 2);
        float tx = (float)Math.Clamp(fx - cx, 0.0, 1.0);
        float tz = (float)Math.Clamp(fz - cz, 0.0, 1.0);

        int v00 = texels[LodClimateField.TexelIndex(cx, cz, capacity)];
        int v10 = texels[LodClimateField.TexelIndex(cx + 1, cz, capacity)];
        int v01 = texels[LodClimateField.TexelIndex(cx, cz + 1, capacity)];
        int v11 = texels[LodClimateField.TexelIndex(cx + 1, cz + 1, capacity)];
        temperature = Bilerp(v00 >> 16, v10 >> 16, v01 >> 16, v11 >> 16, tx, tz);
        rainfall = Bilerp(v00 >> 8, v10 >> 8, v01 >> 8, v11 >> 8, tx, tz);
        isReal = ((v00 | v10 | v01 | v11) & 0xFF) == 0;
    }

    static float Bilerp(int a, int b, int c, int d, float tx, float tz)
    {
        float top = (a & 0xFF) + ((b & 0xFF) - (a & 0xFF)) * tx;
        float bottom = (c & 0xFF) + ((d & 0xFF) - (c & 0xFF)) * tx;
        return top + (bottom - top) * tz;
    }
}

/// <summary>
/// The pure rules of the far weather: the game's rain cloudness for a climate, and a
/// deterministic, climate-weighted weather pattern per region and epoch.
/// </summary>
internal static class FarWeatherPick
{
    /// <summary>The game's average pattern duration (<c>DurationHours</c>: uniform 7.5 +- 4.5 game hours).</summary>
    internal const double EpochHours = 7.5;

    /// <summary>The game's rainfall at sea level from a raw value: <c>Climate.GetRainFall(raw, y) / 255</c>, as its climate read at the cloud pass's Y gives it.</summary>
    internal static float GameRainfall(float rawRainfall, int seaLevel) =>
        Climate.GetRainFall((int)rawRainfall, seaLevel) / 255f;

    /// <summary>
    /// The game's rain cloudness at a block, exactly as its NowValues climate event asks for it:
    /// at the block's centre, with the climate's rainfall, through <c>GetRainCloudness</c>, which
    /// adds <c>RainCloudDaysOffset</c> and honours <c>OverridePrecipitation</c> itself.
    /// </summary>
    internal static float RainCloudness(WeatherSystemBase ws, ClimateCondition scratch, float rainfall,
        int blockX, int blockZ, double totalDays)
    {
        scratch.Rainfall = rainfall;
        return ws.GetRainCloudness(scratch, blockX + 0.5, blockZ + 0.5, totalDays);
    }

    /// <summary>
    /// The game's weighted draw (<c>RandomWeatherPattern</c>): <paramref name="draw"/> times the sum
    /// of weights, minus each weight in order, the first that reaches zero. All-zero weights give
    /// the first pattern, as in the game. One deliberate difference: a pattern weighing nothing is
    /// never taken. The game takes the first pattern whatever its weight when its draw is exactly
    /// zero, which a hash hits far more often than its rand does.
    /// </summary>
    internal static int Pick(IReadOnlyList<ConditionalPatternConfig> configs, float rainfall, float temperature, double draw)
    {
        float sum = 0f;
        for (int i = 0; i < configs.Count; i++) sum += configs[i].getWeight(rainfall, temperature);
        if (sum <= 0f) return 0;
        float remaining = (float)draw * sum;
        int lastAllowed = 0;
        for (int i = 0; i < configs.Count; i++)
        {
            float weight = configs[i].getWeight(rainfall, temperature);
            if (weight <= 0f) continue;
            lastAllowed = i;
            remaining -= weight;
            if (remaining <= 0f) return i;
        }
        // Only float rounding reaches here.
        return lastAllowed;
    }

    /// <summary>The game's 3x3 grouping: its region rand is seeded with <c>(regionX / 3, regionZ / 3)</c>, C# integer division.</summary>
    internal static (int X, int Z) Group(int regionX, int regionZ) => (regionX / 3, regionZ / 3);

    /// <summary>A group's offset into the epoch cycle, so groups change at different times as the game's regions do.</summary>
    internal static double PhaseHours(int seed, int regionX, int regionZ)
    {
        (int gx, int gz) = Group(regionX, regionZ);
        return Unit(Hash(seed, gx, gz, 0x5EED, 1)) * EpochHours;
    }

    internal static long Epoch(int seed, int regionX, int regionZ, double totalHours) =>
        (long)Math.Floor((totalHours + PhaseHours(seed, regionX, regionZ)) / EpochHours);

    internal static double EpochStartHours(int seed, int regionX, int regionZ, long epoch) =>
        epoch * EpochHours - PhaseHours(seed, regionX, regionZ);

    /// <summary>The draw for a region's group in an epoch, in [0, 1). The same for the nine regions of a group.</summary>
    internal static double Draw(int seed, int regionX, int regionZ, long epoch)
    {
        (int gx, int gz) = Group(regionX, regionZ);
        return Unit(Hash(seed, gx, gz, epoch, 2));
    }

    /// <summary>
    /// The weather-event draw for a region's group in an epoch (dev.82: thunderstorms for distant
    /// lightning), in [0, 1). Like <see cref="Draw"/>, one per group of nine, as the game's region
    /// rand is shared by the group; its own salt so events do not follow patterns.
    /// </summary>
    internal static double EventDraw(int seed, int regionX, int regionZ, long epoch)
    {
        (int gx, int gz) = Group(regionX, regionZ);
        return Unit(Hash(seed, gx, gz, epoch, 3));
    }

    static double Unit(ulong h) => (h >> 11) * (1.0 / (1UL << 53));

    static ulong Hash(int seed, int a, int b, long c, int salt)
    {
        ulong h = (ulong)(uint)seed * 0x9E3779B97F4A7C15UL;
        h = Mix(h ^ (uint)a);
        h = Mix(h ^ ((ulong)(uint)b << 1));
        h = Mix(h ^ (ulong)c);
        return Mix(h ^ (ulong)(uint)salt);
    }

    static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}

/// <summary>
/// One weather pattern answering for any tile on the grid.
///
/// The game's own pattern keeps a cache of one region plus <see cref="WeatherPattern.NoisePadding"/>
/// tiles and clamps lookups at its edge, so it cannot answer far away. This evaluates the same
/// noise at the far tile instead. From <c>RegenCloudTileCache</c> and <c>GetCloudDensityAt</c>, a
/// region with tile base <c>b</c> fed tile offset <c>o</c> stores at index <c>k = dx + P</c> the
/// noise at <c>(b + o + k - T/2 - P) / 20</c>, with <c>T = ceil(RegionSize / CloudTileSize) + 2P</c>.
/// For tile <c>X = b + dx</c> that is <c>(X + o - T/2) / 20</c>, the same for every region, so
/// continuing it matches the game's own value wherever a region's cache reaches.
/// The time axis is the game's <c>TotalDays / 10</c>, taken when the game would refresh its own
/// cache: when the wind tile offset or the noise changes.
/// </summary>
internal sealed class ContinuedCloudPattern : WeatherPattern
{
    readonly Func<double> timeAxis;
    SimplexNoise? noise;
    int halfTiles = int.MinValue;
    int offsetX, offsetZ;
    bool offsetKnown;
    int generation;
    double time;

    // A ring over the grid, addressed by absolute tile modulo the grid width, so a moving player
    // recomputes only the new edge. Allocated on first use, so a pattern no tile reads costs nothing.
    int length;
    long[] cellKey = Array.Empty<long>();
    int[] cellGeneration = Array.Empty<int>();
    double[] cellNoise = Array.Empty<double>();

    internal ContinuedCloudPattern(WeatherSystemBase ws, Func<double> timeAxis)
        : base(ws, null!, null!, 0, 0)
    {
        this.timeAxis = timeAxis;
    }

    /// <summary>The game's <c>tilesPerRegion / 2</c>.</summary>
    internal static int HalfTiles(int regionSize, int tileSize) =>
        ((int)Math.Ceiling((float)regionSize / tileSize) + 2 * NoisePadding) / 2;

    /// <summary>The noise coordinate the game uses for absolute tile <paramref name="tile"/>.</summary>
    internal static double NoiseCoordinate(int tile, int tileOffset, int halfTiles) =>
        (double)(tile + tileOffset - halfTiles) / 20.0;

    internal long CacheBytes => cellKey.LongLength * 8 + cellGeneration.LongLength * 4 + cellNoise.LongLength * 8;

    /// <summary>Takes the source pattern. Its state object is shared, so it is read live.</summary>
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
            Release();
        }
    }

    /// <summary>Gives the cache back; the next read allocates it again.</summary>
    internal void Release()
    {
        cellKey = Array.Empty<long>();
        cellGeneration = Array.Empty<int>();
        cellNoise = Array.Empty<double>();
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
        if (cellKey.Length != length * length)
        {
            cellKey = new long[length * length];
            cellGeneration = new int[length * length];
            cellNoise = new double[length * length];
        }
        int index = Mod(x, length) * length + Mod(z, length);
        long key = ((long)x << 32) | (uint)z;
        if (cellGeneration[index] == generation && cellKey[index] == key) return cellNoise[index];
        double value = Evaluate(x, z);
        cellKey[index] = key;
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
