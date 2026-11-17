using System.Reflection;
using HarmonyLib;
using VintageHorizons.Render;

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
        c.Eq(8 * 512, FarClouds.GridArgument(8 * 512, true, 1000),
            "a request smaller than vanilla's grid never shrinks it");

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
