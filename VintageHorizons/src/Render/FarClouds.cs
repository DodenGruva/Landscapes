using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace VintageHorizons.Render;

/// <summary>
/// Far Clouds: makes the game build its own volumetric cloud grid larger, so the clouds can
/// reach out over distant cached terrain. Nothing else changes: no second cloud layer, no
/// shader, nothing on the network or on disk beyond the two settings in this mod's config.
///
/// The game's volumetric clouds (<c>FluffyClouds.CloudRendererMap</c> in VSEssentials) keep a
/// square grid of 50-block tiles centred on the player. <c>InitCloudTiles(viewDistance)</c>
/// sizes it to <c>Clamp(viewDistance / 50, 20, 200)</c> tiles, so it reaches viewDistance / 2
/// blocks each way; the game passes 8 x the view distance, a reach of 4 x the view distance.
/// A prefix raises that argument to at least twice the requested reach. The game's own cap of
/// 200 tiles (5,000 blocks each way) stays the ceiling.
///
/// This mod never calls <c>InitCloudTiles</c>. A background thread walks the tile arrays that
/// method replaces, and the game calls it only where that thread cannot be running: in the
/// renderer's constructor, before the thread starts, and in <c>CloudTick</c> while the thread
/// has handed over a finished pass and waits. A live change sets the game's own
/// <c>requireTileRebuild</c> flag, the one a view-distance change sets, so the game rebuilds at
/// that same safe point. The flag is read and written only on the main thread, where chat
/// commands run.
///
/// Every game member is looked up by name. If any is missing, nothing is installed, one line
/// says why, and the game's clouds are exactly as they were. The game's third cloud mode
/// ("simple", <c>Vintagestory.GameContent.CloudRenderer</c>) has its own grid and is untouched.
/// </summary>
internal static class FarClouds
{
    internal const string HarmonyId = "dodenslandscapes.farclouds";
    internal const string MapTypeName = "FluffyClouds.CloudRendererMap";
    internal const string ModSystemTypeName = "FluffyClouds.FluffyCloudsModSystem";
    internal const string InitMethodName = "InitCloudTiles";
    internal const string RebuildFieldName = "requireTileRebuild";
    internal const string MapFieldName = "map";
    internal const string TileLengthFieldName = "CloudTileLength";
    internal const string TileSizePropertyName = "CloudTileSize";

    /// <summary>The game's smallest grid: 20 tiles of 50 blocks, 500 blocks each way.</summary>
    internal const int MinReachBlocks = 500;

    /// <summary>The game's largest grid: 200 tiles of 50 blocks, 5,000 blocks each way.</summary>
    internal const int MaxReachBlocks = 5000;

    internal const int DefaultReachBlocks = MaxReachBlocks;

    static readonly object gate = new();
    static Harmony? harmony;
    static MethodInfo? patched;
    static FieldInfo? mapField;
    static FieldInfo? rebuildField;
    static FieldInfo? tileLengthField;
    static PropertyInfo? tileSizeProperty;

    // Read by the prefix whenever the game builds its grid; written by the command.
    static volatile bool enabled;
    static volatile int reachBlocks = DefaultReachBlocks;

    internal static bool Installed => Volatile.Read(ref patched) != null;
    internal static bool Enabled => enabled;
    internal static int ReachBlocks => reachBlocks;

    /// <summary>Why the hook is not installed, for the command's reply; null when it is.</summary>
    internal static string? NotAvailableReason { get; private set; } = "the client has not started it";

    internal static int ClampReach(int blocks) => Math.Clamp(blocks, MinReachBlocks, MaxReachBlocks);

    /// <summary>
    /// What <c>InitCloudTiles</c> is given: the game's own argument, or twice the requested reach
    /// when that is larger. Never smaller than the game's, so Far Clouds cannot shrink the grid.
    /// </summary>
    internal static int GridArgument(int gameArgument, bool on, int requestedReach) =>
        on ? Math.Max(gameArgument, 2 * ClampReach(requestedReach)) : gameArgument;

    /// <summary>The game's tile count for an argument, as <c>InitCloudTiles</c> works it out.</summary>
    internal static int TilesFor(int argument, int tileSize) =>
        Math.Clamp(argument / Math.Max(1, tileSize), 20, 200);

    /// <summary>How far a grid of this many tiles reaches each way from the player, in blocks.</summary>
    internal static int ReachOfGrid(int tiles, int tileSize) => tiles * tileSize / 2;

    /// <summary>
    /// Installs the hook for this client's lifetime, with the saved settings. False, having said
    /// why in the log, when this game's clouds are not the ones this build knows.
    /// </summary>
    internal static bool Install(ILogger log, bool on, int reach, bool fill = true, bool fillLocal = false,
        bool shadows = true)
    {
        lock (gate)
        {
            enabled = on;
            reachBlocks = ClampReach(reach);
            FarCloudShadows.Set(shadows);
            if (patched != null)
            {
                FarCloudFill.Install(log, fill, fillLocal, tileLengthField!);
                return true;
            }

            if (!Resolve(out MethodInfo? target, out string? reason))
            {
                NotAvailableReason = reason;
                log.Warning("[Landscapes] Far Clouds is not available on this game version ({0}); "
                    + "the game's clouds are unchanged.", reason!);
                return false;
            }

            try
            {
                harmony ??= new Harmony(HarmonyId);
                harmony.Patch(target!, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(FarClouds), nameof(BeforeInitCloudTiles))));
            }
            catch (Exception e)
            {
                try
                {
                    harmony?.Unpatch(target!, HarmonyPatchType.All, HarmonyId);
                }
                catch
                {
                }
                NotAvailableReason = "the hook could not be applied: " + e.Message;
                log.Warning("[Landscapes] Far Clouds is not available on this game version ({0}); "
                    + "the game's clouds are unchanged.", NotAvailableReason);
                return false;
            }

            NotAvailableReason = null;
            Volatile.Write(ref patched, target);
            log.Detail("[Landscapes] Far Clouds hook installed, {0}, reach {1} blocks.",
                on ? "on" : "off", reachBlocks);
            // Optional: a game without the fill's members keeps Far Clouds and says so once.
            FarCloudFill.Install(log, fill, fillLocal, tileLengthField!);
            // Optional too: shadows need only the map's own members.
            FarCloudShadows.Resolve(log);
            // Optional: rain clouds over every raining tile (0.5.3-dev.16).
            RainClouds.Install(log, target!.DeclaringType!);
            return true;
        }
    }

    /// <summary>The client is going away: remove the hook.</summary>
    internal static void Uninstall(ILogger? log)
    {
        lock (gate)
        {
            FarCloudFill.Uninstall();
            FarCloudShadows.Uninstall();
            RainClouds.Uninstall();
            MethodInfo? target = patched;
            if (target == null) return;
            try
            {
                harmony?.Unpatch(target, HarmonyPatchType.All, HarmonyId);
            }
            catch (Exception e)
            {
                log?.Warning("[Landscapes] Could not remove the Far Clouds hook cleanly: {0}", e.Message);
            }
            Volatile.Write(ref patched, null);
            NotAvailableReason = "the client has not started it";
        }
    }

    /// <summary>
    /// Finds every game member Far Clouds touches, or says which one this game lacks. All of
    /// them, not only the hooked method: a hook whose switch could not reach the game would
    /// change the grid at the next login but never live.
    /// </summary>
    internal static bool Resolve(out MethodInfo? target, out string? reason)
    {
        target = null;
        Assembly essentials = typeof(WeatherSystemBase).Assembly;
        Type? mapType = essentials.GetType(MapTypeName);
        Type? systemType = essentials.GetType(ModSystemTypeName);
        if (mapType == null || systemType == null)
        {
            reason = "the game has no volumetric cloud renderer this build knows";
            return false;
        }

        MethodInfo? init = AccessTools.DeclaredMethod(mapType, InitMethodName, new[] { typeof(int) });
        FieldInfo? rebuild = AccessTools.DeclaredField(mapType, RebuildFieldName);
        FieldInfo? map = AccessTools.DeclaredField(systemType, MapFieldName);
        FieldInfo? length = AccessTools.Field(mapType, TileLengthFieldName);
        PropertyInfo? size = AccessTools.Property(mapType, TileSizePropertyName);

        if (init == null || init.IsStatic || init.ReturnType != typeof(void))
            reason = $"{MapTypeName}.{InitMethodName}(int) is missing";
        else if (rebuild == null || rebuild.IsStatic || rebuild.FieldType != typeof(bool))
            reason = $"{MapTypeName}.{RebuildFieldName} is missing";
        else if (map == null || map.IsStatic || !mapType.IsAssignableFrom(map.FieldType))
            reason = $"{ModSystemTypeName}.{MapFieldName} is missing";
        else if (length == null || length.IsStatic || length.FieldType != typeof(int))
            reason = $"{MapTypeName}.{TileLengthFieldName} is missing";
        else if (size == null || size.PropertyType != typeof(int) || size.GetMethod == null)
            reason = $"{MapTypeName}.{TileSizePropertyName} is missing";
        else
        {
            target = init;
            rebuildField = rebuild;
            mapField = map;
            tileLengthField = length;
            tileSizeProperty = size;
            reason = null;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Runs wherever the game builds its grid. <c>__0</c> is the game's argument, eight times the
    /// view distance, taken by position so a renamed parameter cannot break the hook.
    /// </summary>
    internal static void BeforeInitCloudTiles(ref int __0) =>
        __0 = GridArgument(__0, enabled, reachBlocks);

    /// <summary>
    /// Takes the new settings and, when they change the grid, asks the game to rebuild it at its
    /// own safe point. The caller saves the config. Main thread only.
    /// </summary>
    internal static void Apply(ICoreClientAPI capi, bool on, int reach)
    {
        int clamped = ClampReach(reach);
        bool changed = on != enabled || (on && clamped != reachBlocks);
        enabled = on;
        reachBlocks = clamped;
        if (changed && Installed) RequestRebuild(capi);
    }

    /// <summary>Switches the far-weather fill and its mode; no rebuild, the next cloud pass shows it. Main thread only.</summary>
    internal static void SetFill(ICoreClientAPI capi, bool on, bool local) =>
        FarCloudFill.Set(on, local, Installed ? FindMap(capi) : null);

    static void RequestRebuild(ICoreClientAPI capi)
    {
        object? map = FindMap(capi);
        // No renderer yet: it is built at LevelFinalize and will read the new settings then.
        if (map != null) rebuildField!.SetValue(map, true);
    }

    /// <summary>The game's cloud map held by its cloud mod system, or null. A reference read: nothing is boxed.</summary>
    internal static object? MapOf(ModSystem? system) =>
        system == null || mapField == null ? null : mapField.GetValue(system);

    static object? FindMap(ICoreClientAPI? capi)
    {
        if (capi == null || mapField == null) return null;
        ModSystem? system = capi.ModLoader.GetModSystem(ModSystemTypeName);
        return system == null ? null : mapField.GetValue(system);
    }

    /// <summary>What <c>.dlclouds</c> reports: the switch, the request and what the game really built.</summary>
    internal static string Describe(ICoreClientAPI? capi)
    {
        string request = $"Far Clouds {(enabled ? "on" : "off")}, requested reach {reachBlocks} blocks";
        if (!Installed)
            return $"{request}. Not available on this game version: {NotAvailableReason}.";
        request += "; far-weather " + FarCloudFill.Describe() + "; " + FarCloudShadows.Describe() + "; " + RainClouds.Describe();

        string mode = "unknown";
        if (capi != null)
        {
            int value = capi.Settings.Int.Get("cloudRenderMode", 0);
            mode = value switch
            {
                0 => "off (0)",
                1 => "volumetric (1)",
                2 => "simple (2), which Far Clouds does not change",
                _ => $"unknown ({value})",
            };
        }

        object? map = null;
        try
        {
            map = FindMap(capi);
        }
        catch (Exception e)
        {
            return $"{request}. Hook installed; the game's cloud grid could not be read: {e.Message}. Cloud mode {mode}.";
        }
        if (map == null)
            return $"{request}. Hook installed; the game's cloud renderer has not started. Cloud mode {mode}.";

        int tiles = (int)tileLengthField!.GetValue(map)!;
        int size = (int)tileSizeProperty!.GetValue(map)!;
        bool pending = (bool)rebuildField!.GetValue(map)!;
        return $"{request}. Hook installed. The game's grid is {tiles} x {tiles} tiles of {size} blocks, "
            + $"reaching {ReachOfGrid(tiles, size)} blocks each way"
            + (pending ? " (a rebuild is waiting; it happens while volumetric clouds are drawing)" : "")
            + $". Cloud mode {mode}.";
    }
}
