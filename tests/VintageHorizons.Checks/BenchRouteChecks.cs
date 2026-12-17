using VintageHorizonsBench;
using System.Text.Json;

namespace VintageHorizons.Checks;

public static class BenchRouteChecks
{
    public static void Run(Check c)
    {
        string routeDir = Path.Combine(GameAssemblies.RepoRoot, "bench", "routes");

        BenchRoute fixedRoute = BenchRoute.Load(Path.Combine(routeDir, "vhsurvival.txt"));
        c.Eq(5, fixedRoute.Waypoints.Count, "legacy fixed-view route still loads");
        c.False(fixedRoute.Waypoints.Any(wp => wp.HasTrajectory),
            "legacy fixed-view entries remain stationary");

        BenchRoute warmJoinRoute = BenchRoute.Load(Path.Combine(routeDir, "warm-cache-join.txt"));
        c.Eq(1, warmJoinRoute.Waypoints.Count, "warm-cache join route has one measured view");
        c.Eq("warm-cache-join", warmJoinRoute.Waypoints[0].Name,
            "warm-cache join route keeps its scenario identity");
        c.False(warmJoinRoute.Waypoints[0].HasTrajectory,
            "warm-cache join does not mix startup with movement");

        BenchRoute completedSweepRoute = BenchRoute.Load(Path.Combine(routeDir, "completed-sweep.txt"));
        c.Eq(1, completedSweepRoute.Waypoints.Count,
            "completed-sweep route has one measured view");
        c.Eq("completed-sweep", completedSweepRoute.Waypoints[0].Name,
            "completed-sweep route keeps its scenario identity");
        c.False(completedSweepRoute.Waypoints[0].HasTrajectory,
            "completed sweep does not mix server cadence with client movement");

        string sweepConfigPath = Path.Combine(
            GameAssemblies.RepoRoot, "bench", "configs", "completed-sweep.json");
        using JsonDocument sweepConfig = JsonDocument.Parse(File.ReadAllText(sweepConfigPath));
        JsonElement sweepRoot = sweepConfig.RootElement;
        c.True(sweepRoot.GetProperty("SweepSavegame").GetBoolean(),
            "completed-sweep config enables savegame sweeping");
        // Since 0.5.1 the sweep covers all explored land; a radius here would be silently ignored.
        c.False(sweepRoot.TryGetProperty("SweepRadiusChunks", out _),
            "completed-sweep config does not pin the retired sweep radius");
        c.Eq(32, sweepRoot.GetProperty("SweepColumnsPerSecond").GetInt32(),
            "completed-sweep config pins the measured tick allowance");
        c.False(sweepRoot.GetProperty("EnableServing").GetBoolean(),
            "completed-sweep config excludes assist-transfer work");
        c.Eq(0, sweepRoot.GetProperty("PregenRadiusChunks").GetInt32(),
            "completed-sweep config excludes startup generation");

        BenchRoute completedGenerationRoute = BenchRoute.Load(
            Path.Combine(routeDir, "completed-generation.txt"));
        c.Eq(1, completedGenerationRoute.Waypoints.Count,
            "completed-generation route has one measured view");
        c.Eq("completed-generation", completedGenerationRoute.Waypoints[0].Name,
            "completed-generation route keeps its scenario identity");
        c.False(completedGenerationRoute.Waypoints[0].HasTrajectory,
            "completed generation does not mix server worldgen with client movement");

        string generationConfigPath = Path.Combine(
            GameAssemblies.RepoRoot, "bench", "configs", "completed-generation.json");
        using JsonDocument generationConfig = JsonDocument.Parse(File.ReadAllText(generationConfigPath));
        JsonElement generationRoot = generationConfig.RootElement;
        c.False(generationRoot.GetProperty("SweepSavegame").GetBoolean(),
            "completed-generation config excludes sweep work");
        c.False(generationRoot.GetProperty("EnableServing").GetBoolean(),
            "completed-generation config excludes assist-transfer work");
        c.True(generationRoot.GetProperty("EnableGenerateCommand").GetBoolean(),
            "completed-generation config enables command generation");
        c.Eq(8, generationRoot.GetProperty("GenerateMaxRadiusChunks").GetInt32(),
            "completed-generation config pins the command radius");
        c.Eq(32, generationRoot.GetProperty("GenerateColumnsPerSecond").GetInt32(),
            "completed-generation config pins a non-trivial tick allowance");
        c.Eq(0, generationRoot.GetProperty("PregenRadiusChunks").GetInt32(),
            "completed-generation config excludes startup generation");

        BenchRoute saturatedAssistRoute = BenchRoute.Load(
            Path.Combine(routeDir, "saturated-assist.txt"));
        c.Eq(1, saturatedAssistRoute.Waypoints.Count,
            "saturated-assist route has one measured view");
        c.Eq("saturated-assist", saturatedAssistRoute.Waypoints[0].Name,
            "saturated-assist route keeps its scenario identity");
        c.False(saturatedAssistRoute.Waypoints[0].HasTrajectory,
            "saturated assist does not mix transfer work with client movement");

        string assistConfigPath = Path.Combine(
            GameAssemblies.RepoRoot, "bench", "configs", "saturated-assist.json");
        using JsonDocument assistConfig = JsonDocument.Parse(File.ReadAllText(assistConfigPath));
        JsonElement assistRoot = assistConfig.RootElement;
        c.True(assistRoot.GetProperty("EnableServing").GetBoolean(),
            "saturated-assist config enables live transfer");
        c.Eq(0, assistRoot.GetProperty("ServeRadiusBlocks").GetInt32(),
            "saturated-assist config excludes radius refusals");
        c.Eq(64, assistRoot.GetProperty("MaxSectionsPerSecondPerPlayer").GetInt32(),
            "saturated-assist config raises the per-player serving rate");
        c.Eq(64, assistRoot.GetProperty("MaxSectionsPerSecondTotal").GetInt32(),
            "saturated-assist config raises the global serving rate");
        c.False(assistRoot.GetProperty("SweepSavegame").GetBoolean(),
            "saturated-assist config excludes sweep work");
        c.False(assistRoot.GetProperty("EnableGenerateCommand").GetBoolean(),
            "saturated-assist config excludes command generation");
        c.Eq(0, assistRoot.GetProperty("PregenRadiusChunks").GetInt32(),
            "saturated-assist config excludes startup generation");

        // Session 109's section-sync run: the server's own serving limits, so the measured catch-up
        // is what a player would get, and no sweep or generation writing rows of its own.
        BenchRoute sectionSyncRoute = BenchRoute.Load(Path.Combine(routeDir, "section-sync.txt"));
        c.Eq(1, sectionSyncRoute.Waypoints.Count, "section-sync route has one measured view");
        c.Eq("section-sync-spawn", sectionSyncRoute.Waypoints[0].Name,
            "section-sync route keeps its scenario identity");
        c.False(sectionSyncRoute.Waypoints[0].HasTrajectory,
            "section sync does not mix catch-up with client movement");

        string syncConfigPath = Path.Combine(
            GameAssemblies.RepoRoot, "bench", "configs", "section-sync.json");
        using JsonDocument syncConfig = JsonDocument.Parse(File.ReadAllText(syncConfigPath));
        JsonElement syncRoot = syncConfig.RootElement;
        var defaults = new VintageHorizons.Net.LodServerConfig();
        c.True(syncRoot.GetProperty("EnableServing").GetBoolean(), "section-sync config serves sections");
        c.Eq(defaults.ServeRadiusBlocks, syncRoot.GetProperty("ServeRadiusBlocks").GetInt32(),
            "section-sync config keeps the default serving radius");
        c.Eq(defaults.MaxSectionsPerSecondPerPlayer,
            syncRoot.GetProperty("MaxSectionsPerSecondPerPlayer").GetInt32(),
            "section-sync config keeps the default per-player serving rate");
        c.Eq(defaults.MaxSectionsPerSecondTotal, syncRoot.GetProperty("MaxSectionsPerSecondTotal").GetInt32(),
            "section-sync config keeps the default global serving rate");
        c.False(syncRoot.GetProperty("SweepSavegame").GetBoolean(),
            "section-sync config excludes sweep work, whose writes would be announced too");
        c.False(syncRoot.GetProperty("EnableGenerateCommand").GetBoolean(),
            "section-sync config excludes command generation");
        c.Eq(0, syncRoot.GetProperty("PregenRadiusChunks").GetInt32(),
            "section-sync config excludes startup generation");

        BenchRoute movingRoute = BenchRoute.Load(Path.Combine(routeDir, "moving-rotation.txt"));
        c.Eq(4, movingRoute.Waypoints.Count, "moving route loads all four legs");
        c.True(movingRoute.Waypoints.All(wp => wp.HasTrajectory),
            "moving route marks every leg as a trajectory");

        BenchWaypoint east = movingRoute.Waypoints[0];
        c.Near(512020, east.XAt(-1), 0.001, "trajectory clamps before its start");
        c.Near(512220, east.XAt(0.5), 0.001, "trajectory interpolates position");
        c.Near(512420, east.XAt(2), 0.001, "trajectory clamps after its end");
        c.Near(Math.PI, east.YawAt(0.5), 0.0001,
            "0-to-360 yaw preserves a half-turn at midpoint");
        c.Near(Math.PI * 2, east.YawAt(1), 0.0001,
            "yaw is not normalised and completes the requested full turn");
        c.Near(-12 * Math.PI / 180, east.PitchAt(0.5), 0.0001,
            "route-space trajectory pitch remains fixed");
        c.Near(Math.PI + 12 * Math.PI / 180, east.CameraPitchAt(0.5), 0.0001,
            "negative route pitch converts from a zero horizon to engine PI plus look-down");

        for (int i = 1; i < movingRoute.Waypoints.Count; i++)
        {
            BenchWaypoint previous = movingRoute.Waypoints[i - 1];
            BenchWaypoint current = movingRoute.Waypoints[i];
            c.Near(previous.EndX, current.X, 0.001, $"leg {i + 1} starts at prior end X");
            c.Near(previous.EndY, current.Y, 0.001, $"leg {i + 1} starts at prior end Y");
            c.Near(previous.EndZ, current.Z, 0.001, $"leg {i + 1} starts at prior end Z");
        }

        BenchWaypoint last = movingRoute.Waypoints[^1];
        c.Near(movingRoute.Waypoints[0].X, last.EndX, 0.001, "route loop closes on X");
        c.Near(movingRoute.Waypoints[0].Y, last.EndY, 0.001, "route loop closes on Y");
        c.Near(movingRoute.Waypoints[0].Z, last.EndZ, 0.001, "route loop closes on Z");

        // Post-settle measurement-start command ('@') separated from pre-settle setup ('!')
        string tempRoute = Path.Combine(Path.GetTempPath(), $"vh-bench-route-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(tempRoute,
                "# AA synchronized capture syntax\n"
                + "aa-pan 512000 180 512000 0 -10 -> 512000 180 512000 45 -10 ! .dltaa compare trial @ .dlframe 10 gpu\n"
                + "aa-still 512000 180 512000 45 -10 @ .dlframe 5 gpu\n"
                + "aa-rev 512000 180 512000 45 -10 @ .dlframe 12 gpu ! .dltaa compare current\n");
            BenchRoute parsed = BenchRoute.Load(tempRoute);
            c.Eq(3, parsed.Waypoints.Count, "route with @ measure commands loads cleanly");
            c.True(parsed.Waypoints[0].HasTrajectory, "trajectory preserved before ! and @ commands");
            c.Eq(".dltaa compare trial", parsed.Waypoints[0].Command,
                "pre-settle setup command stays in Command");
            c.Eq(".dlframe 10 gpu", parsed.Waypoints[0].MeasureCommand,
                "post-settle capture trigger parses into MeasureCommand");
            c.Eq("", parsed.Waypoints[1].Command, "waypoint with only @ has empty pre-settle Command");
            c.Eq(".dlframe 5 gpu", parsed.Waypoints[1].MeasureCommand,
                "waypoint with only @ parses MeasureCommand");
            c.Eq(".dltaa compare current", parsed.Waypoints[2].Command,
                "setup command still parses cleanly when written after @");
            c.Eq(".dlframe 12 gpu", parsed.Waypoints[2].MeasureCommand,
                "measure command does not swallow trailing ! setup command");
        }
        finally
        {
            if (File.Exists(tempRoute)) File.Delete(tempRoute);
        }
    }
}
