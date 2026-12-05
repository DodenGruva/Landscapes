using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons.Net;

/// <summary>
/// Tells the server's capture when a loaded fruit tree changes what it shows (0.5.4-dev.39).
///
/// A fruit tree's season lives on its root (<c>FruitTreeRootBH</c>). When the root's state
/// moves on, every part of the tree hears it through
/// <c>BlockEntityFruitTreePart.RootBh_OnFruitingStateChange</c>, sets its
/// <see cref="BlockEntityFruitTreePart.FoliageState"/> (bare, flowering, ripe, dead...) and
/// marks itself dirty; picking ripe fruit does the same in <c>OnBlockInteractStop</c>; and a part
/// that has just loaded copies its root's current state in <c>getRootBhSetupListener</c>, a
/// second or so after its chunk arrives (Sol, round 12: a crown saved leafy beside a root that
/// had gone dormant turns bare there, and is not even saved for it). None of these
/// path raises the server's <c>ChunkDirty</c>: the block ids stay the same, so a server capture
/// of the column kept the state it was loaded in. A client sees the change through the game's
/// redraw and recaptures on its own; the server's sections, which other players receive, did
/// not. This also catches a tree catching up after load: the root steps through the days it
/// was unloaded and each step that changes a state lands here.
///
/// Only a change of <c>FoliageState</c> counts, read before and after the game's own method,
/// so interacting with an unripe tree or a state step that keeps the same look queues nothing.
/// It acts only where this mod's server half captures (see LodServerCaptureSystem).
/// </summary>
public static class FruitTreeStateWatch
{
    internal const string HarmonyId = "dodenslandscapes.fruittreestate";
    internal const string StateChangeMethodName = "RootBh_OnFruitingStateChange";
    internal const string SetupMethodName = "getRootBhSetupListener";

    static readonly object gate = new();
    static Harmony? harmony;
    static MethodInfo[] patched = Array.Empty<MethodInfo>();
    static Action<BlockPos>? changed;

    public static bool Installed => Volatile.Read(ref patched).Length > 0;

    /// <summary>The game's methods after which a part's look may have changed.</summary>
    internal static MethodInfo?[] Targets() => new[]
    {
        AccessTools.Method(typeof(BlockEntityFruitTreePart), StateChangeMethodName),
        AccessTools.Method(typeof(BlockEntityFruitTreePart), nameof(BlockEntityFruitTreePart.OnBlockInteractStop)),
        AccessTools.Method(typeof(BlockEntityFruitTreePart), SetupMethodName),
    };

    /// <summary>
    /// Watches fruit trees for this server's lifetime; <paramref name="onChanged"/> gets the
    /// position of a part whose look changed, on the thread the game changed it on (the main
    /// thread). False, having said why in the log, when this game version's fruit trees are
    /// not the ones this build knows; capture then works as before.
    /// </summary>
    public static bool Install(ILogger log, Action<BlockPos> onChanged)
    {
        lock (gate)
        {
            changed = onChanged;
            if (patched.Length > 0) return true;

            MethodInfo?[] targets = Targets();
            MethodInfo? prefix = AccessTools.Method(typeof(FruitTreeStateWatch), nameof(Before));
            MethodInfo? postfix = AccessTools.Method(typeof(FruitTreeStateWatch), nameof(After));
            if (targets.Any(t => t == null) || prefix == null || postfix == null)
            {
                log.Warning("Fruit tree state watch not installed: this game version's fruit trees are "
                    + "not the ones this build knows, so a loaded tree changing season reaches the "
                    + "server's cache only when its chunk loads again.");
                return false;
            }

            var done = new List<MethodInfo>();
            try
            {
                harmony ??= new Harmony(HarmonyId);
                foreach (MethodInfo? target in targets)
                {
                    if (target == null) continue;
                    harmony.Patch(target, prefix: new HarmonyMethod(prefix), postfix: new HarmonyMethod(postfix));
                    done.Add(target);
                }
            }
            catch (Exception e)
            {
                foreach (MethodInfo target in done)
                {
                    try
                    {
                        harmony?.Unpatch(target, HarmonyPatchType.All, HarmonyId);
                    }
                    catch
                    {
                    }
                }
                log.Warning("Fruit tree state watch not installed: {0}", e.Message);
                return false;
            }

            Volatile.Write(ref patched, done.ToArray());
            log.Detail("Fruit tree state watch installed: a loaded fruit tree changing season or "
                + "being picked queues its column for capture.");
            return true;
        }
    }

    /// <summary>The server is going away: remove the patches.</summary>
    public static void Uninstall(ILogger? log = null)
    {
        lock (gate)
        {
            changed = null;
            foreach (MethodInfo target in patched)
            {
                try
                {
                    harmony?.Unpatch(target, HarmonyPatchType.All, HarmonyId);
                }
                catch (Exception e)
                {
                    log?.Warning("Could not remove the fruit tree state watch cleanly: {0}", e.Message);
                }
            }
            Volatile.Write(ref patched, Array.Empty<MethodInfo>());
        }
    }

    internal static void Before(BlockEntityFruitTreePart __instance, out EnumFoliageState __state) =>
        __state = __instance.FoliageState;

    internal static void After(BlockEntityFruitTreePart __instance, EnumFoliageState __state)
    {
        if (__instance.FoliageState == __state) return;
        if (__instance.Api?.Side != EnumAppSide.Server) return;
        BlockPos? pos = __instance.Pos;
        if (pos == null) return;
        try
        {
            changed?.Invoke(pos);
        }
        catch
        {
            // Never let the mod's bookkeeping break the game's own tree.
        }
    }
}
