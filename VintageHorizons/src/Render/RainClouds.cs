using System.Reflection;
using FluffyClouds;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using CloudTile = FluffyClouds.CloudTile;

namespace VintageHorizons.Render;

/// <summary>
/// Adds source clouds above the shared precipitation field, with the game's own base cloud
/// targets and easing. All precipitation types can build a cloud above their footprint.
/// </summary>
internal static class RainClouds
{
    internal const string HarmonyId = FarClouds.HarmonyId + ".rainclouds";
    internal const string PassMethodName = "UpdateCloudTilesOffThread";
    internal const string WriteMethodName = "WriteTexture";
    internal const string LiftBufferName = "TextureDataBuffer2";
    internal const string ProgramFieldName = "prog";

    internal const float ReferenceDarkening = 0.18f;
    internal const float RainDarkening = 0.75f;

    static readonly object gate = new();
    static Harmony? harmony;
    static MethodInfo? patched;
    static MethodInfo? writeHook;
    static AccessTools.FieldRef<CloudRendererMap, double>? windXRef, windZRef;
    static AccessTools.FieldRef<CloudRendererMap, object>? stateLockRef;
    static AccessTools.FieldRef<CloudRendererMap, short[]>? liftBufferRef;
    static AccessTools.FieldRef<CloudRendererMap, IShaderProgram>? programRef;
    static ILogger? logger;

    static CloudLook look = CloudLook.Default;
    static WeatherSource? source;
    static volatile bool failed;
    static volatile bool liftFailed;
    static string? liftFailure;
    static int failLogged;
    static volatile int lastRaised = -1;
    static volatile float playerCover;

    // The engine runs the first pass on the main thread and later passes on its cloud thread.
    [ThreadStatic] static short[]? before;

    sealed record WeatherSource(object Map, FarRainTable Table)
    {
        internal VisibleBrightnessGrid? Visible;
        internal short[]? UploadedBuffer;
    }

    internal readonly record struct Pass(FarRainTable.Result? Field, CloudLook Look,
        double X, double Z, double ParcelX, double ParcelZ, int Spacing,
        int CenterX, int CenterZ, int WindTileX, int WindTileZ,
        bool SunlitTops, VisibleBrightnessGrid? Visible);

    internal static bool Installed => Volatile.Read(ref patched) != null;
    internal static bool WriteHookInstalled => Volatile.Read(ref writeHook) != null;
    internal static bool Failed => failed;
    internal static void Apply(CloudLook value) => Volatile.Write(ref look, value);

    internal static void UseWeatherField(object map, FarRainTable table) =>
        Volatile.Write(ref source, new WeatherSource(map, table));

    internal static void ReleaseWeatherField(FarRainTable table)
    {
        WeatherSource? current = Volatile.Read(ref source);
        if (ReferenceEquals(current?.Table, table))
            Interlocked.CompareExchange(ref source, null, current);
    }

    /// <summary>
    /// How solid the cloud over the player's own tile is, 0-1, from the last pass: the game dims the
    /// whole view under its own cloud, so cloud shadows near vanilla terrain give way by this much.
    /// </summary>
    internal static float PlayerCover => playerCover;

    internal static string? NotAvailableReason { get; private set; } = "Far Clouds is not installed";

    internal static void Install(ILogger log, Type mapType)
    {
        lock (gate)
        {
            logger = log;
            if (patched != null) return;
            try
            {
                MethodInfo? pass = AccessTools.DeclaredMethod(mapType, PassMethodName, new[] { typeof(int) });
                string? reason = null;
                if (pass == null) reason = $"{PassMethodName}(int) is missing";
                else if (AccessTools.Field(mapType, "Tiles")?.FieldType != typeof(CloudTile[])) reason = "CloudRendererMap.Tiles is missing";
                else if (AccessTools.Field(mapType, "windOffsetX")?.FieldType != typeof(double)
                    || AccessTools.Field(mapType, "windOffsetZ")?.FieldType != typeof(double)
                    || AccessTools.Field(mapType, "cloudStateLock")?.FieldType != typeof(object))
                    reason = "CloudRendererMap wind placement is missing";
                if (reason != null)
                {
                    NotAvailableReason = reason;
                    log.Warning("[Landscapes] rain clouds are not available on this game version ({0}); rain still falls "
                        + "under the game's own clouds.", reason);
                    return;
                }
                windXRef = AccessTools.FieldRefAccess<CloudRendererMap, double>("windOffsetX");
                windZRef = AccessTools.FieldRefAccess<CloudRendererMap, double>("windOffsetZ");
                stateLockRef = AccessTools.FieldRefAccess<CloudRendererMap, object>("cloudStateLock");
                harmony ??= new Harmony(HarmonyId);
                harmony.Patch(pass!,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(RainClouds), nameof(BeforePass))),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(RainClouds), nameof(AfterPass))));
                Volatile.Write(ref patched, pass);
                NotAvailableReason = null;
            }
            catch (Exception e)
            {
                NotAvailableReason = "the hook could not be applied: " + e.Message;
                log.Warning("[Landscapes] rain clouds are not available on this game version ({0}).", NotAvailableReason);
            }
            if (Installed) InstallWriteHook(mapType);
        }
    }

    static void InstallWriteHook(Type mapType)
    {
        MethodInfo? write = null;
        try
        {
            write = AccessTools.DeclaredMethod(mapType, WriteMethodName, Type.EmptyTypes);
            if (write?.ReturnType != typeof(void)
                || AccessTools.Field(mapType, LiftBufferName)?.FieldType != typeof(short[])
                || AccessTools.Field(mapType, ProgramFieldName)?.FieldType != typeof(IShaderProgram))
                throw new MissingMemberException(mapType.FullName, WriteMethodName + "/" + LiftBufferName + "/" + ProgramFieldName);
            liftBufferRef = AccessTools.FieldRefAccess<CloudRendererMap, short[]>(LiftBufferName);
            programRef = AccessTools.FieldRefAccess<CloudRendererMap, IShaderProgram>(ProgramFieldName);
            harmony!.Patch(write,
                prefix: new HarmonyMethod(AccessTools.Method(typeof(RainClouds), nameof(BeforeWrite))),
                postfix: new HarmonyMethod(AccessTools.Method(typeof(RainClouds), nameof(AfterWrite))));
            Volatile.Write(ref writeHook, write);
        }
        catch (Exception e)
        {
            if (write != null) RemoveHook(write);
            DisableLift(e);
        }
    }

    internal static void Uninstall()
    {
        lock (gate)
        {
            MethodInfo? pass = patched;
            if (pass == null) return;
            RemoveHook(pass);
            if (writeHook is { } write) RemoveHook(write);
            Volatile.Write(ref writeHook, null);
            Volatile.Write(ref patched, null);
            Volatile.Write(ref source, null);
            liftFailed = false;
            liftFailure = null;
            NotAvailableReason = "Far Clouds is not installed";
            lastRaised = -1;
            playerCover = 0;
        }
    }

    static void RemoveHook(MethodInfo method)
    {
        try { harmony?.Unpatch(method, HarmonyPatchType.All, HarmonyId); }
        catch { }
    }

    internal static void BeforePass(CloudRendererMap __instance, CloudTile[] ___Tiles, out Pass? __state)
    {
        __state = null;
        CloudLook settings = Volatile.Read(ref look);
        WeatherSource? weather = Volatile.Read(ref source);
        if (failed || ___Tiles == null || weather == null || !ReferenceEquals(weather.Map, __instance))
            return;

        bool sunlitTops = FarClouds.Enabled;
        FarRainTable.Result? field = sunlitTops && settings.RainClouds > 0f ? weather.Table.Latest : null;
        VisibleBrightnessGrid? visible = GetVisibleGrid(__instance, weather, sunlitTops);
        if (field == null)
        {
            if (visible != null && (sunlitTops || visible.HasDifference))
            {
                var next = __instance.offThreadState;
                __state = new(null, settings, 0, 0, 0, 0, 0,
                    next?.CenterTilePos.X ?? 0, next?.CenterTilePos.Z ?? 0,
                    next?.WindTileOffsetX ?? 0, next?.WindTileOffsetZ ?? 0,
                    sunlitTops, visible);
            }
            return;
        }

        try
        {
            int spacing = __instance.CloudTileSize;
            int width = __instance.CloudTileLength;
            var next = __instance.offThreadState;
            var committed = __instance.committedState;
            double windX, windZ;
            lock (stateLockRef!(__instance))
            {
                windX = windXRef!(__instance);
                windZ = windZRef!(__instance);
            }
            __state = new(field, settings,
                TileCentre(next.CenterTilePos.X, windX, next.WindTileOffsetX - committed.WindTileOffsetX, width, spacing),
                TileCentre(next.CenterTilePos.Z, windZ, next.WindTileOffsetZ - committed.WindTileOffsetZ, width, spacing),
                ParcelCentre(next.CenterTilePos.X, 0, next.WindTileOffsetX, width, spacing),
                ParcelCentre(next.CenterTilePos.Z, 0, next.WindTileOffsetZ, width, spacing),
                spacing, next.CenterTilePos.X, next.CenterTilePos.Z,
                next.WindTileOffsetX, next.WindTileOffsetZ,
                sunlitTops, visible);

            if (before?.Length != ___Tiles.Length * 4) before = new short[___Tiles.Length * 4];
            for (int i = 0; i < ___Tiles.Length; i++)
            {
                CloudTile t = ___Tiles[i];
                int at = i * 4;
                before[at] = t.SelfThickness;
                before[at + 1] = t.CloudOpaqueness;
                before[at + 2] = t.Brightness;
                before[at + 3] = t.ThinCloudMode;
            }
        }
        catch (Exception e)
        {
            __state = null;
            Fail(e);
        }
    }

    internal static void AfterPass(CloudTile[] ___Tiles, int changeSpeed, Pass? __state)
    {
        if (___Tiles == null || (!FarClouds.Enabled && !__state.HasValue)) return;
        try
        {
            int raised = 0;
            for (int i = 0; i < ___Tiles.Length; i++)
            {
                CloudTile t = ___Tiles[i];
                if (__state is { } pass)
                {
                    short visibleTarget = t.TargetBrightnes;
                    short previousReference = t.Brightness;
                    double dx = t.GridXOffset * (double)pass.Spacing;
                    double dz = t.GridZOffset * (double)pass.Spacing;
                    if (pass.Field is { } field
                        && TryStormResponse(field, pass.X + dx, pass.Z + dz, pass.ParcelX + dx, pass.ParcelZ + dz,
                            pass.Look, out Response response))
                    {
                        var previous = before!.AsSpan(i * 4, 4);
                        previousReference = previous[2];
                        visibleTarget = ApplyTargets(t, response, previous, changeSpeed);
                        raised++;
                    }
                    short sunlitTarget = pass.SunlitTops
                        ? SunlitBrightness(t, pass.CenterX, pass.CenterZ, pass.WindTileX, pass.WindTileZ)
                        : (short)0;
                    pass.Visible?.Advance(t, visibleTarget, previousReference, changeSpeed, sunlitTarget);
                }
                // The shadow handoff reads the actual tile, even with storm enhancement disabled.
                if (t.GridXOffset != 0 || t.GridZOffset != 0) continue;
                if (FarClouds.Enabled) playerCover = Cover(t.CloudOpaqueness, t.SelfThickness);
                if (!__state.HasValue) break;
            }
            lastRaised = __state?.Field != null ? raised : -1;
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    static VisibleBrightnessGrid? GetVisibleGrid(CloudRendererMap map, WeatherSource weather, bool hasField)
    {
        if (liftFailed || !WriteHookInstalled) return null;
        try
        {
            return weather.Visible = VisibleBrightnessGrid.ForBuffer(weather.Visible, liftBufferRef!(map),
                CloudLightningShaderPatcher.HasRainLift(programRef!(map)), hasField);
        }
        catch (Exception e)
        {
            DisableLift(e);
            return null;
        }
    }

    /// <summary>The parcel's undarkened sunlit cloud brightness, matching CloudRendererMap's per-parcel variation.</summary>
    internal static short SunlitBrightness(CloudTile tile, int centerX, int centerZ, int windTileX, int windTileZ)
    {
        if (tile.brightnessRand == null) return 0;
        tile.brightnessRand.InitPositionSeed(centerX + tile.GridXOffset - windTileX, centerZ + tile.GridZOffset - windTileZ);
        double val = 0.85f + tile.brightnessRand.NextFloat() * 0.15f;
        return (short)(Math.Clamp(val, 0.0, 1.0) * 32767.0);
    }

    // Wind rolls swap the two tile arrays but keep the objects and the input texture buffer.
    // A rebuild replaces the buffer and tiles. The engine commits on the main thread while
    // the worker waits on newStateRready, so the two passes share this grid without a lock.
    internal sealed class VisibleBrightnessGrid(short[] buffer)
    {
        readonly record struct Entry(short Visible, short Top);
        readonly Dictionary<CloudTile, Entry> entries = new(ReferenceEqualityComparer.Instance);
        bool bufferClean;
        internal short[] Buffer { get; } = buffer;
        internal bool HasDifference => entries.Count > 0;
        internal short Difference(CloudTile tile) => entries.TryGetValue(tile, out Entry entry) && entry.Visible >= 0
            ? (short)Math.Max(0, tile.Brightness - entry.Visible)
            : (short)0;
        internal short TopExtra(CloudTile tile) => entries.TryGetValue(tile, out Entry entry) && entry.Top >= 0
            ? (short)Math.Max(0, entry.Top - tile.Brightness)
            : (short)0;

        internal static VisibleBrightnessGrid? ForBuffer(VisibleBrightnessGrid? previous, short[]? buffer,
            bool rainLift, bool hasField)
        {
            if (buffer == null) return null;
            if (previous != null && ReferenceEquals(previous.Buffer, buffer)) return previous;
            return rainLift && hasField ? new(buffer) : null;
        }

        internal void Advance(CloudTile tile, short target, short previousReference, int speed, short sunlitTarget = 0)
        {
            bool tracked = entries.TryGetValue(tile, out Entry existing);
            short visible = -1;
            if (tracked && existing.Visible >= 0)
            {
                short eased = Ease(target, existing.Visible, speed);
                if (eased < tile.Brightness) visible = eased;
            }
            else if (target < tile.TargetBrightnes)
            {
                short eased = Ease(target, previousReference, speed);
                if (eased < tile.Brightness) visible = eased;
            }

            short top = sunlitTarget > tile.Brightness ? sunlitTarget : (short)-1;
            if (visible >= 0 || top >= 0) entries[tile] = new(visible, top);
            else entries.Remove(tile);
        }

        internal bool Fill(CloudTile[] tiles, int width)
        {
            bool hasDifference = HasDifference;
            if (!hasDifference && bufferClean) return false;
            if (tiles.Length != width * width || Buffer.Length != tiles.Length * 4)
                throw new InvalidOperationException("unexpected cloud upload buffer dimensions");
            bufferClean = false;
            if (!hasDifference)
            {
                for (int i = 0; i < Buffer.Length; i += 4)
                {
                    Buffer[i + 1] = 0;
                    Buffer[i + 2] = 0;
                }
                bufferClean = true;
                return true;
            }
            int half = width / 2;
            foreach (CloudTile tile in tiles)
            {
                int texel = (tile.GridZOffset + half) * width + tile.GridXOffset + half;
                if (entries.TryGetValue(tile, out Entry entry))
                {
                    Buffer[4 * texel + 1] = entry.Visible >= 0 ? (short)Math.Max(0, tile.Brightness - entry.Visible) : (short)0;
                    Buffer[4 * texel + 2] = entry.Top >= 0 ? (short)Math.Max(0, entry.Top - tile.Brightness) : (short)0;
                }
                else
                {
                    Buffer[4 * texel + 1] = 0;
                    Buffer[4 * texel + 2] = 0;
                }
            }
            return true;
        }
    }

    static void BeforeWrite(CloudRendererMap __instance, out (WeatherSource Weather, short[] Buffer)? __state)
    {
        __state = null;
        WeatherSource? weather = Volatile.Read(ref source);
        if (weather == null || !ReferenceEquals(weather.Map, __instance)) return;

        Volatile.Write(ref weather.UploadedBuffer, null);
        if (failed || liftFailed || !CloudLightningShaderPatcher.HasRainLift(programRef!(__instance))
            || GetVisibleGrid(__instance, weather, hasField: false) is not { } visible) return;
        try
        {
            visible.Fill(__instance.Tiles, __instance.CloudTileLength);
            __state = (weather, visible.Buffer);
        }
        catch (Exception e)
        {
            DisableLift(e);
        }
    }

    static void AfterWrite((WeatherSource Weather, short[] Buffer)? __state)
    {
        if (__state is { } written) Volatile.Write(ref written.Weather.UploadedBuffer, written.Buffer);
    }

    internal static bool RainLiftReady(IShaderProgram program) => RainLiftIsUploaded(program);

    internal static bool RainLiftPublished() => RainLiftIsUploaded(null);

    static bool RainLiftIsUploaded(IShaderProgram? consumer)
    {
        if (failed || liftFailed || !WriteHookInstalled) return false;
        if (Volatile.Read(ref source) is not { Map: CloudRendererMap map } weather
            || Volatile.Read(ref weather.UploadedBuffer) is not { } uploaded
            || !ReferenceEquals(uploaded, liftBufferRef!(map))) return false;
        IShaderProgram? producer = programRef!(map);
        return (consumer == null || ReferenceEquals(consumer, producer))
            && CloudLightningShaderPatcher.HasRainLift(producer);
    }

    static void DisableLift(Exception e)
    {
        liftFailure = e.Message;
        liftFailed = true;
        try { logger?.Warning("[Landscapes] storm clouds are using the original brightness curve: {0}", e.Message); }
        catch { }
    }

    /// <summary>The world centre of the offset-zero tile in the cloud map this pass will publish.
    /// On commit the game subtracts any whole wind tiles that the worker rolled into its state.</summary>
    internal static double TileCentre(int centreTile, double wind, int windTilesOnCommit, int width, int spacing) =>
        FarCloudShadows.GridOrigin(centreTile, wind - windTilesOnCommit * (double)spacing, width, spacing)
        + (width / 2 + 0.5) * spacing;

    // Both engine versions move grid offsets by windRoll + oldCentre - newCentre.
    // Subtracting the cumulative roll leaves the same key for a surviving parcel,
    // including across negative rolls. Wrapped tiles represent new parcels.
    internal static double ParcelCentre(int centreTile, int gridOffset, int windTiles, int width, int spacing) =>
        ((double)centreTile + gridOffset - windTiles + (width % 2 == 0 ? 0.5 : 0.0)) * spacing;

    internal static float ParcelNoise(double x, double z)
    {
        float n = 0.72f * ValueNoise(x / 400, z / 400, 17) + 0.28f * ValueNoise(x / 150, z / 150, 43);
        return Cubic(Math.Clamp((n - 0.15f) / 0.70f, 0f, 1f));
    }

    static float ValueNoise(double x, double z, int salt)
    {
        int ix = (int)Math.Floor(x), iz = (int)Math.Floor(z);
        float fx = Cubic((float)(x - ix)), fz = Cubic((float)(z - iz));
        float Corner(int cx, int cz) => GameMath.MurmurHash3Mod(cx, salt, cz, 65536) / 65535f;
        return Bilinear(Corner(ix, iz), Corner(ix + 1, iz), Corner(ix, iz + 1), Corner(ix + 1, iz + 1), fx, fz);
    }

    static float Cubic(float f) => f * f * (3f - 2f * f);
    static float Mix(float a, float b, float f) => (1f - f) * a + f * b;
    static float Bilinear(float a, float b, float c, float d, float x, float z) => Mix(Mix(a, b, x), Mix(c, d, x), z);

    internal readonly record struct Response(float Thickness, float Coverage,
        float ExtraDarkening, float RefDarkening, float FlatteningReduction, float CoverageFloor, float ThicknessFloor)
    {
        internal float VisibleDarkening => RefDarkening + ExtraDarkening;
    }

    static float Intensity(float amount) =>
        Math.Clamp((amount - FarRainTable.DropletCutoff) / (1f - FarRainTable.DropletCutoff), 0f, 1f);

    static float Reference(float intensity, CloudLook settings) =>
        settings.RainClouds * Math.Min(settings.StormDarkening, 1f) * ReferenceDarkening * intensity;

    internal static Response ForAmount(float amount, FarRainTable.PrecipitationCode type, CloudLook settings, float noise = 0.5f)
    {
        float x = Intensity(amount);
        return AddDrizzleFloors(ShapeResponse(x, type, settings, noise) with { RefDarkening = Reference(x, settings) },
            x, settings, noise);
    }

    static Response ShapeResponse(float x, FarRainTable.PrecipitationCode type, CloudLook settings, float noise)
    {
        if (x <= 0f) return default;
        float r = 1.015f * x * x / (x + 0.015f);
        float Curve(float p) => r / (p + (1f - p) * r);
        bool rainOrHail = type is FarRainTable.PrecipitationCode.Rain or FarRainTable.PrecipitationCode.Hail;
        float coverage = settings.RainClouds * settings.StormCoverage;
        float thickness = settings.RainClouds * settings.StormThickness;
        float strength = settings.RainClouds * settings.StormDarkening;
        float reference = Reference(1f, settings);
        float extra = rainOrHail
            ? (strength * RainDarkening - reference) * Curve(0.55f) * (0.55f + 0.45f * noise)
            : (strength * ReferenceDarkening - reference) * x;
        return new(
            0.95f * thickness * Curve(0.17f) * (0.60f + 0.40f * noise) * (rainOrHail ? 1f : 0.55f),
            0.90f * coverage * Curve(0.18f) * (0.65f + 0.35f * noise) * (rainOrHail ? 1f : 0.72f),
            Math.Max(0f, extra), 0f,
            0.98f * thickness * Curve(0.34f) * (0.65f + 0.35f * noise) * (rainOrHail ? 1f : 0.55f),
            0f, 0f);
    }

    static Response AddDrizzleFloors(Response response, float x, CloudLook settings, float noise) => response with
    {
        CoverageFloor = 0.35f * settings.RainClouds * settings.StormCoverage * (x / (x + 0.04f)) * (0.7f + 0.6f * noise),
        ThicknessFloor = 0.10f * settings.RainClouds * settings.StormThickness * Math.Min(1f, x / 0.01f)
    };

    internal static bool TryStormResponse(FarRainTable.Result field, double x, double z, double parcelX, double parcelZ,
        CloudLook settings, out Response response)
    {
        bool inside = field.TryAt(x, z, out var containing, out var centre);
        // The four centres are at most one tile away on each axis. For a dry
        // containing cell, any other corner's area reaches within 36 blocks.
        const int lipReach = 36; // ceil(sqrt(2) * TileBlocks / 2)
        if (containing.Amount <= FarRainTable.DropletCutoff && !field.HasPrecipitationWithin(x, z, lipReach))
        {
            response = default;
            return false;
        }

        const int size = FarRainTable.TileBlocks;
        double gx = x / size - 0.5, gz = z / size - 0.5;
        double ix = Math.Floor(gx), iz = Math.Floor(gz);
        int x0 = (int)ix * size + size / 2, z0 = (int)iz * size + size / 2;
        float fx = Cubic((float)(gx - ix)), fz = Cubic((float)(gz - iz));
        FarRainTable.Cell Corner(int cx, int cz, float wx, float wz)
        {
            if (wx <= 0f || wz <= 0f) return default;
            if (inside && cx == centre.X && cz == centre.Z) return containing;
            field.TryAt(cx, cz, out var cell, out _);
            return cell;
        }
        var ca = Corner(x0, z0, 1f - fx, 1f - fz);
        var cb = Corner(x0 + size, z0, fx, 1f - fz);
        var cc = Corner(x0, z0 + size, 1f - fx, fz);
        var cd = Corner(x0 + size, z0 + size, fx, fz);
        float ia = Intensity(ca.Amount), ib = Intensity(cb.Amount), ic = Intensity(cc.Amount), id = Intensity(cd.Amount);
        float drip = Bilinear(ia, ib, ic, id, fx, fz);
        if (drip <= 0f)
        {
            response = default;
            return false;
        }
        float noise = ParcelNoise(parcelX, parcelZ);
        Response a = ShapeResponse(ia, ca.VisualType, settings, noise);
        Response b = ShapeResponse(ib, cb.VisualType, settings, noise);
        Response c = ShapeResponse(ic, cc.VisualType, settings, noise);
        Response d = ShapeResponse(id, cd.VisualType, settings, noise);
        // Apply the drizzle floor to the feathered amount so even a corner hit can seed thin sky.
        response = AddDrizzleFloors(new(
            Bilinear(a.Thickness, b.Thickness, c.Thickness, d.Thickness, fx, fz),
            Bilinear(a.Coverage, b.Coverage, c.Coverage, d.Coverage, fx, fz),
            Bilinear(a.ExtraDarkening, b.ExtraDarkening, c.ExtraDarkening, d.ExtraDarkening, fx, fz),
            Reference(Intensity(containing.Amount), settings),
            Bilinear(a.FlatteningReduction, b.FlatteningReduction, c.FlatteningReduction, d.FlatteningReduction, fx, fz),
            0f, 0f), drip, settings, noise);
        return response != default;
    }

    internal static short ApplyTargets(CloudTile tile, Response response, ReadOnlySpan<short> previous, int speed)
    {
        short visibleTarget = (short)(tile.TargetBrightnes * (1f - response.VisibleDarkening));
        float thickness = Lift(tile.TargetThickness, response.Thickness);
        float coverage = Lift(tile.TargetCloudOpaquenes, response.Coverage);
        tile.TargetThickness = ToTarget(Math.Max(thickness, response.ThicknessFloor));
        tile.TargetCloudOpaquenes = ToTarget(SmoothFloor(coverage, response.CoverageFloor));
        tile.TargetBrightnes = (short)(tile.TargetBrightnes * (1f - response.RefDarkening));
        tile.TargetThinCloudMode = (short)(tile.TargetThinCloudMode * (1f - response.FlatteningReduction));
        tile.SelfThickness = Ease(tile.TargetThickness, previous[0], speed);
        tile.CloudOpaqueness = Ease(tile.TargetCloudOpaquenes, previous[1], speed);
        tile.Brightness = Ease(tile.TargetBrightnes, previous[2], speed);
        tile.ThinCloudMode = Ease(tile.TargetThinCloudMode, previous[3], speed);
        return visibleTarget;
    }

    static float Lift(short target, float gain)
    {
        float native = target / 32767f;
        return native + (1f - native) * gain;
    }

    static short ToTarget(float value) => (short)(value * 32767f);

    static float SmoothFloor(float value, float floor)
    {
        // Narrow the blend as the floor vanishes so the dry edge has no added coverage.
        float k = Math.Min(0.05f, floor);
        float gap = k - Math.Abs(value - floor);
        return Math.Max(value, floor) + (gap > 0f ? 0.25f * gap * gap / k : 0f);
    }

    /// <summary>The game's own easing (<c>LerpTileValue</c>): toward the target by at most the speed.</summary>
    internal static short Ease(int target, int current, int changeSpeed)
    {
        float step = Math.Clamp(target - current, -changeSpeed, changeSpeed);
        return (short)Math.Clamp(current + step, 0f, 32767f);
    }

    /// <summary>cloudmap.fsh's opacity, min(1, opaqueness * min(1, 10 * thickness)) * 2, as a 0-1 cover.</summary>
    internal static float Cover(short opaqueness, short thickness)
    {
        float o = opaqueness / 32767f, th = thickness / 32767f;
        return Math.Clamp(Math.Min(1f, o * Math.Min(1f, 10f * th)), 0f, 1f);
    }

    static void Fail(Exception e)
    {
        failed = true;
        if (Interlocked.Exchange(ref failLogged, 1) != 0) return;
        try
        {
            logger?.Error("[Landscapes] rain clouds stopped for this session; the game's clouds carry on without "
                + "them. {0}", e);
        }
        catch
        {
        }
    }

    internal static string Describe()
    {
        if (!Installed) return $"rain clouds not available: {NotAvailableReason}";
        if (failed) return "rain clouds stopped after an error this session (the client log says what)";
        if (!FarClouds.Enabled || Volatile.Read(ref look).RainClouds <= 0f) return "storm clouds off";
        int raised = lastRaised;
        string clouds = raised < 0 ? "storm clouds waiting for the weather field" : $"storm clouds enhanced on {raised} tiles";
        return $"{clouds}, {DescribeLift()}";
    }

    static string DescribeLift()
    {
        if (liftFailed) return $"using reference brightness ({liftFailure})";
        if (!WriteHookInstalled) return "using reference brightness (upload hook unavailable)";
        if (Volatile.Read(ref source)?.Map is not CloudRendererMap map) return "rain lift waiting for upload";
        if (!CloudLightningShaderPatcher.HasRainLift(programRef!(map)))
            return "using reference brightness (cloud shader correction unavailable)";
        return RainLiftPublished() ? "rain lift active" : "rain lift waiting for upload";
    }
}
