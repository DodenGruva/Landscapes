using System.Reflection;
using FluffyClouds;
using HarmonyLib;
using Vintagestory.API.Common;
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

    internal const float ThicknessFloor = 0.85f;
    internal const float OpaquenessFloor = 0.9f;
    internal const float MaxDarkening = 0.18f;

    static readonly object gate = new();
    static Harmony? harmony;
    static MethodInfo? patched;
    static AccessTools.FieldRef<CloudRendererMap, double>? windXRef, windZRef;
    static AccessTools.FieldRef<CloudRendererMap, object>? stateLockRef;
    static ILogger? logger;

    static CloudLook look = CloudLook.Default;
    static WeatherSource? source;
    static volatile bool failed;
    static int failLogged;
    static volatile int lastRaised = -1;
    static volatile float playerCover;

    // The engine runs the first pass on the main thread and later passes on its cloud thread.
    [ThreadStatic] static short[]? before;

    sealed record WeatherSource(object Map, FarRainTable Table);
    internal readonly record struct Pass(FarRainTable.Result Field, CloudLook Look, double X, double Z, int Spacing);

    internal static bool Installed => Volatile.Read(ref patched) != null;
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
        }
    }

    internal static void Uninstall()
    {
        lock (gate)
        {
            MethodInfo? pass = patched;
            if (pass == null) return;
            try
            {
                harmony?.Unpatch(pass, HarmonyPatchType.All, HarmonyId);
            }
            catch
            {
            }
            Volatile.Write(ref patched, null);
            Volatile.Write(ref source, null);
            NotAvailableReason = "Far Clouds is not installed";
            lastRaised = -1;
            playerCover = 0;
        }
    }

    internal static void BeforePass(CloudRendererMap __instance, CloudTile[] ___Tiles, out Pass? __state)
    {
        __state = null;
        CloudLook settings = Volatile.Read(ref look);
        WeatherSource? weather = Volatile.Read(ref source);
        if (failed || !FarClouds.Enabled || settings.RainClouds <= 0f || ___Tiles == null
            || weather == null || !ReferenceEquals(weather.Map, __instance) || weather.Table.Latest is not { } field)
            return;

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
                spacing);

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
        if (!FarClouds.Enabled || ___Tiles == null) return;
        try
        {
            int raised = 0;
            for (int i = 0; i < ___Tiles.Length; i++)
            {
                CloudTile t = ___Tiles[i];
                if (__state is { } pass)
                {
                    float amount = pass.Field.AmountAt(pass.X + t.GridXOffset * pass.Spacing,
                        pass.Z + t.GridZOffset * pass.Spacing);
                    if (amount > FarRainTable.DropletCutoff)
                    {
                        ApplyTargets(t, amount, pass.Look, before!.AsSpan(i * 4, 4), changeSpeed);
                        raised++;
                    }
                }
                // The shadow handoff reads the actual tile, even with storm enhancement disabled.
                if (t.GridXOffset != 0 || t.GridZOffset != 0) continue;
                playerCover = Cover(t.CloudOpaqueness, t.SelfThickness);
                if (!__state.HasValue) break;
            }
            lastRaised = __state.HasValue ? raised : -1;
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    /// <summary>The world centre of the offset-zero tile in the cloud map this pass will publish.
    /// On commit the game subtracts any whole wind tiles that the worker rolled into its state.</summary>
    internal static double TileCentre(int centreTile, double wind, int windTilesOnCommit, int width, int spacing) =>
        FarCloudShadows.GridOrigin(centreTile, wind - windTilesOnCommit * (double)spacing, width, spacing)
        + (width / 2 + 0.5) * spacing;

    internal readonly record struct Response(float Thickness, float Coverage, float Darkening, float FlatteningReduction);

    internal static Response ForAmount(float amount, CloudLook settings)
    {
        if (amount <= FarRainTable.DropletCutoff) return default;
        float intensity = Math.Clamp((amount - FarRainTable.DropletCutoff) / (1f - FarRainTable.DropletCutoff), 0f, 1f);
        float shape = MathF.Sqrt(intensity);
        float thickness = settings.RainClouds * settings.StormThickness;
        return new(
            thickness * (0.20f + (ThicknessFloor - 0.20f) * shape),
            settings.RainClouds * settings.StormCoverage * (0.50f + (OpaquenessFloor - 0.50f) * shape),
            settings.RainClouds * settings.StormDarkening * MaxDarkening * intensity,
            thickness * (0.55f + 0.45f * shape));
    }

    internal static void ApplyTargets(CloudTile tile, float amount, CloudLook settings, ReadOnlySpan<short> previous, int speed)
    {
        Response response = ForAmount(amount, settings);
        tile.TargetThickness = Floor(tile.TargetThickness, response.Thickness);
        tile.TargetCloudOpaquenes = Floor(tile.TargetCloudOpaquenes, response.Coverage);
        tile.TargetBrightnes = (short)(tile.TargetBrightnes * (1f - response.Darkening));
        tile.TargetThinCloudMode = (short)(tile.TargetThinCloudMode * (1f - response.FlatteningReduction));
        tile.SelfThickness = Ease(tile.TargetThickness, previous[0], speed);
        tile.CloudOpaqueness = Ease(tile.TargetCloudOpaquenes, previous[1], speed);
        tile.Brightness = Ease(tile.TargetBrightnes, previous[2], speed);
        tile.ThinCloudMode = Ease(tile.TargetThinCloudMode, previous[3], speed);
    }

    /// <summary>A 0-32767 target raised to at least a 0-1 floor.</summary>
    internal static short Floor(short target, float floor) =>
        (short)Math.Max(target, (int)Math.Clamp(floor * 32767f, 0f, 32767f));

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
        return raised < 0 ? "storm clouds waiting for the weather field" : $"storm clouds over {raised} precipitating tiles";
    }
}
