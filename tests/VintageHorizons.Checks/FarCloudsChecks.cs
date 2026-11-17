using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using VintageHorizons.Render;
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
    }

    static void FillFindsTheGameMembers(Check c)
    {
        bool found = FarCloudFill.Resolve(out MethodInfo? pass, out MethodInfo? load, out string? reason);
        c.True(found, "the game still has every weather member the far-weather fill uses" + (reason == null ? "" : ": " + reason));
        // G262: a hook on a method the JIT inlines into its caller silently never runs. Both hooked
        // methods hold loops and are far above the size the JIT inlines.
        int passIl = pass?.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0;
        int loadIl = load?.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0;
        c.True(passIl > 200, $"the cloud pass is too large to be inlined ({passIl} bytes of IL)");
        c.True(loadIl > 100, $"the adjacent-simulation lookup is too large to be inlined ({loadIl} bytes of IL)");
    }

    static void FillInstallsWithFarClouds(Check c)
    {
        var log = new CaptureLogger();
        FarCloudFill.Resolve(out MethodInfo? pass, out MethodInfo? load, out _);
        FarClouds.Install(log, on: true, reach: 5000, fill: true);
        try
        {
            c.True(FarCloudFill.Installed && FarCloudFill.On, "the fill installs with Far Clouds and starts on");
            Patches? passInfo = pass == null ? null : Harmony.GetPatchInfo(pass);
            c.True(passInfo?.Prefixes.Any(p => p.owner == FarCloudFill.HarmonyId) == true
                    && passInfo.Finalizers.Any(p => p.owner == FarCloudFill.HarmonyId),
                "the cloud pass carries the fill's prefix and finalizer, so the mark is always cleared");
            c.True(load != null && Harmony.GetPatchInfo(load)?.Postfixes.Any(p => p.owner == FarCloudFill.HarmonyId) == true,
                "the adjacent-simulation lookup carries the fill's postfix");
            c.True(FarClouds.Describe(null).Contains("far-weather fill on", StringComparison.Ordinal),
                "the report says the fill is on");
            FarCloudFill.SetOn(false, null);
            c.True(FarClouds.Describe(null).Contains("far-weather fill off", StringComparison.Ordinal),
                "and off when switched off");
            FarCloudFill.SetOn(true, null);
        }
        finally
        {
            FarClouds.Uninstall(log);
        }
        c.False(FarCloudFill.Installed, "the fill removes with Far Clouds");
        c.False(pass != null && Harmony.GetPatchInfo(pass)?.Owners.Contains(FarCloudFill.HarmonyId) == true,
            "the cloud pass no longer has the fill's owner");
        c.False(load != null && Harmony.GetPatchInfo(load)?.Owners.Contains(FarCloudFill.HarmonyId) == true,
            "nor the adjacent-simulation lookup");
    }

    /// <summary>
    /// Builds the game's own cache for one region exactly as <c>RegenCloudTileCache</c> does and reads
    /// it through the game's own <c>GetCloudDensityAt</c>: the continued pattern must give the same
    /// value at every tile that cache covers without clamping, so continued clouds join the anchor's.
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

        var continued = new ContinuedCloudPattern(ws, counts: true, () => time);
        continued.Bind(game, 40, half);
        continued.EnsureCloudTileCacheIsFresh(offset);

        double worst = 0;
        for (int dx = -padding; dx < tilesPerRegion - padding; dx++)
            for (int dz = -padding; dz < tilesPerRegion - padding; dz++)
                worst = Math.Max(worst, Math.Abs(game.GetCloudDensityAt(dx, dz)
                    - continued.GetCloudDensityAt(baseX + dx, baseZ + dz)));
        c.True(worst == 0, $"inside the anchor's cache the continuation is the game's own value exactly (worst {worst})");
        c.Eq(tilesPerRegion * tilesPerRegion, continued.ContinuedThisPass, "each tile is counted once a pass");

        double before = continued.GetCloudDensityAt(baseX + 2, baseZ + 3);
        game.State.nowThicknessMul = 0.4f;
        c.Near(before / 2, continued.GetCloudDensityAt(baseX + 2, baseZ + 3), 1e-6,
            "the anchor's thickness state is read live, not cached");
        double far = continued.GetCloudDensityAt(baseX + 90, baseZ - 70);
        c.True(far >= 0 && far <= 1, "a tile far outside the anchor gets a value in range");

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
        FarCloudFill.AfterLoadAdjacentSims(reader);
        c.True(reader.AdjacentSims.All(s => ReferenceEquals(s, dummy)),
            "outside the cloud pass the game's dummy simulation is left in place");

        var thrown = new InvalidOperationException("the game's own");
        c.True(ReferenceEquals(thrown, FarCloudFill.AfterPass(thrown)),
            "the pass finalizer hands the game's own exception back unchanged");
        c.True(FarCloudFill.AfterPass(null) == null, "and adds none of its own");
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
