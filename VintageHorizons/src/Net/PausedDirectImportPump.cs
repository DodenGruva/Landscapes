using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace VintageHorizons.Net;

/// <summary>
/// Keeps the direct savegame import moving while the singleplayer pause menu is open, under the
/// player's "Load Terrain while Paused" setting.
///
/// Pausing singleplayer suspends the integrated server: <c>ServerMain.Process</c> sleeps 2 ms and
/// returns at its top, so no game tick listener runs and the import stops dead. This postfix runs
/// on the server's main thread, the import's owning thread, after each of those suspended passes,
/// and at most every <see cref="PumpIntervalMs"/> hands one bounded step to the capture system
/// (<c>LodServerCaptureSystem.TickPausedDirectImport</c>). That step reads the savegame on the
/// import's private worker and publishes to the mod's own cache; it never asks the engine to
/// load, generate or capture anything.
///
/// The server also suspends itself for an autosave and on the way to shutdown, so a suspended
/// server alone is not a pause. The pump works only when every guard in <see cref="ShouldPump"/>
/// holds, including the client's own report that the player paused at least
/// <see cref="LodSingleplayerPauseBridge.PauseSettleGraceMs"/> ago, and checks again right before
/// the step. Never installed on a dedicated server. A step that throws switches the pump off
/// for the session, once logged; <c>ServerMain.Process</c> itself never sees the exception.
/// </summary>
public static class PausedDirectImportPump
{
    internal const string HarmonyId = "dodenslandscapes.pauseddirectimport";
    internal const string ProcessMethodName = "Process";

    /// <summary>Paused steps at most this often: 20 a second, the pace of the unpaused tick.</summary>
    internal const long PumpIntervalMs = 50;

    static readonly object gate = new();
    static Harmony? harmony;
    static MethodInfo? patched;
    static ILogger? logger;
    static ServerMain? activeServer;
    static Func<EnumServerRunPhase>? runPhase;
    static Action? onPausedTick;
    static long nextPumpMs;
    static int failed;

    public static bool Installed => Volatile.Read(ref patched) != null;

    /// <summary>Paused steps run this session, for the log line at uninstall.</summary>
    static long steps;

    /// <summary>
    /// Whether a suspended pass may run a paused step: it is this session's server, suspended by
    /// a pause (not saving, not stopping, still in the game phase), the client reports a settled
    /// pause with the setting on, and the throttle has elapsed.
    /// </summary>
    internal static bool ShouldPump(
        bool sameServer, bool suspended, bool saving, bool stopped, EnumServerRunPhase runPhase,
        bool bridgeAllows, long nowMs, long nextPumpMs) =>
        sameServer && suspended && !saving && !stopped && runPhase == EnumServerRunPhase.RunGame
        && bridgeAllows && nowMs >= nextPumpMs;

    /// <summary>
    /// Installs the pump for this integrated server's session. False, having said why in the log,
    /// on a dedicated server or when this game version's server loop is not the one this build knows.
    /// </summary>
    public static bool Install(ICoreServerAPI sapi, ILogger log, Action pausedTick)
    {
        lock (gate)
        {
            logger = log;
            if (sapi.Server.IsDedicated || sapi.World is not ServerMain server)
            {
                return false;
            }

            if (patched == null)
            {
                MethodInfo? process = FindProcess();
                MethodInfo? postfix = AccessTools.Method(typeof(PausedDirectImportPump), nameof(AfterProcess));
                if (process == null || postfix == null)
                {
                    log.Warning("[Landscapes] Paused savegame import not installed: this game version's "
                        + "server loop is not the one this build was made for, so the import waits while paused.");
                    return false;
                }
                try
                {
                    harmony ??= new Harmony(HarmonyId);
                    harmony.Patch(process, postfix: new HarmonyMethod(postfix));
                }
                catch (Exception e)
                {
                    try
                    {
                        harmony?.Unpatch(process, HarmonyPatchType.Postfix, HarmonyId);
                    }
                    catch
                    {
                    }
                    log.Warning("[Landscapes] Paused savegame import not installed: the patch could not "
                        + "be applied, so the import waits while paused. {0}", e.Message);
                    return false;
                }
                Volatile.Write(ref patched, process);
            }

            IServerAPI api = sapi.Server;
            runPhase = () => api.CurrentRunPhase;
            onPausedTick = pausedTick;
            nextPumpMs = 0;
            steps = 0;
            failed = 0;
            // Last: the postfix acts only once it sees this session's server.
            Volatile.Write(ref activeServer, server);
            log.Detail("[Landscapes] Paused savegame import installed: with Load Terrain while Paused on, "
                + "the direct import keeps reading the savegame while the singleplayer pause menu is open.");
            return true;
        }
    }

    /// <summary>The server is going away: remove the patch and forget the session.</summary>
    public static void Uninstall()
    {
        lock (gate)
        {
            Volatile.Write(ref activeServer, null);
            onPausedTick = null;
            runPhase = null;
            MethodInfo? process = patched;
            if (process == null) return;
            try
            {
                harmony?.Unpatch(process, HarmonyPatchType.Postfix, HarmonyId);
            }
            catch (Exception e)
            {
                logger?.Warning("[Landscapes] Could not remove the paused savegame import cleanly: {0}", e.Message);
            }
            Volatile.Write(ref patched, null);
            if (steps > 0) logger?.Detail("[Landscapes] Paused savegame import ran {0} steps this session.", steps);
        }
    }

    internal static MethodInfo? FindProcess()
    {
        MethodInfo? process = AccessTools.DeclaredMethod(typeof(ServerMain), ProcessMethodName, Type.EmptyTypes);
        return process != null && !process.IsStatic && process.ReturnType == typeof(void) ? process : null;
    }

    /// <summary>Runs on the server main thread after every <c>ServerMain.Process</c> pass.</summary>
    internal static void AfterProcess(ServerMain __instance)
    {
        // Unpaused passes leave at once: one property read.
        if (!__instance.Suspended) return;
        try
        {
            ServerMain? server = Volatile.Read(ref activeServer);
            Func<EnumServerRunPhase>? phase = runPhase;
            Action? tick = onPausedTick;
            if (server == null || phase == null || tick == null || Volatile.Read(ref failed) != 0) return;

            long nowMs = Environment.TickCount64;
            if (!ShouldPump(ReferenceEquals(__instance, server), __instance.Suspended, __instance.Saving,
                    __instance.stopped, phase(), LodSingleplayerPauseBridge.CanPumpPausedImport(nowMs),
                    nowMs, nextPumpMs)) return;
            nextPumpMs = nowMs + PumpIntervalMs;

            // Once more, as close to the work as possible: a save or a resume may have begun.
            if (__instance.Saving || __instance.stopped || !__instance.Suspended
                || !LodSingleplayerPauseBridge.CanPumpPausedImport(Environment.TickCount64)) return;
            tick();
            steps++;
        }
        catch (Exception e)
        {
            // Never take the server loop down: stop pumping, which is the game's own behaviour.
            if (Interlocked.Exchange(ref failed, 1) == 0)
            {
                logger?.Error("[Landscapes] The paused savegame import failed and is off for this session; "
                    + "the import carries on when the game is unpaused. {0}", e);
            }
        }
    }
}
