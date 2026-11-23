using Vintagestory.API.Common;
using Vintagestory.GameContent;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// Distant lightning (owner, 2026-11-23; 0.5.3-dev.82): flashes rolling through storm clouds, lit in
/// the game's own cloud colour pass. <see cref="StormLightning"/> holds the rules and
/// <see cref="CloudLightningShaderPatcher"/> the shader; this feeds them. It needs Far Clouds' weather
/// field, so it follows Far Clouds; `.dlclouds lightning test` lights a stroke whatever the weather.
/// </summary>
public partial class LodTerrainRenderer
{
    CloudLightningShaderPatcher? cloudLightning;
    StormLightning.Look lightningLook = StormLightning.Look.Default;
    readonly List<StormLightning.Storm> lightningStorms = new();
    readonly List<StormLightning.Stroke> lightningTests = new();
    readonly StormLightning.Flash[] lightningLit = new StormLightning.Flash[StormLightning.MaxFlashes];
    FarRainTable.Result? lightningStormsField;
    long lightningStormsMs = long.MinValue;
    int lightningHeldStorms;
    int lightningLitNow;
    long lightningStrokesSeen;
    double lightningLastStrokeStart = double.NegativeInfinity;
    string lightningOffReason = "the game's clouds have not been drawn yet";
    System.Func<double, double, float, bool>? lightningCanStrike;
    System.Func<int, int, StormLightning.RegionEvent>? lightningRegionEvent;
    FarRainTable.Result? lightningField;

    /// <summary>How often thunderstorms are looked for again while the weather field stays the same.</summary>
    const long LightningStormRefreshMs = 2000;

    /// <summary>The switch and dials, from the config, Developer > Lightning and `.dlclouds lightning`.</summary>
    internal StormLightning.Look LightningLook
    {
        get => lightningLook;
        set
        {
            lightningLook = value;
            lightningStormsMs = long.MinValue;
        }
    }

    void RegisterCloudLightning()
    {
        cloudLightning = new CloudLightningShaderPatcher();
        if (!cloudLightning.Install(capi.Logger, ComputeLightningFlashes))
        {
            lightningOffReason = "its shader hook could not be installed: " + cloudLightning.Failure;
            capi.Logger.Warning("[Landscapes] distant lightning is off: {0}.", lightningOffReason);
            cloudLightning.Dispose();
            cloudLightning = null;
        }
    }

    void UnregisterCloudLightning()
    {
        cloudLightning?.Dispose();
        cloudLightning = null;
        lightningStorms.Clear();
        lightningTests.Clear();
        lightningStormsField = null;
        lightningField = null;
    }

    /// <summary>What `.dlclouds lightning` reports.</summary>
    internal string LightningStatus
    {
        get
        {
            StormLightning.Look look = lightningLook;
            string dials = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "rate {0:0.00}, brightness {1:0.00}, size {2:0.00}", look.Rate, look.Brightness, look.Size);
            if (!look.On) return "distant lightning off (" + dials + ")";
            if (cloudLightning == null) return "distant lightning not available: " + lightningOffReason;
            if (cloudLightning.Failure is { } failure) return "distant lightning not drawing: " + failure;
            if (!cloudLightning.Patched) return "distant lightning waiting for the game's cloud shader (volumetric clouds only)";
            string state = lightningOffReason.Length > 0 ? "; " + lightningOffReason : "";
            return $"distant lightning on ({dials}): {lightningStorms.Count} thunderstorm regions in range"
                + $" ({lightningHeldStorms} with the game's own weather), {lightningStrokesSeen} strokes this session,"
                + $" dropped {lightningDropDry} where too little rain falls, {lightningDropCold} too cold,"
                + $" {lightningDropOff} off the weather map; {lightningLitNow} flashes lit now{state}";
        }
    }

    /// <summary>`.dlclouds lightning test`: a stroke in the clouds ahead, whatever the weather.</summary>
    internal string AddLightningTest(double distance)
    {
        Vintagestory.API.Common.Entities.EntityPos? pos = capi.World?.Player?.Entity?.Pos;
        if (pos == null) return "no player";
        if (!lightningLook.On) return "distant lightning is off; .dlclouds lightning on first";
        var calendar = capi.World!.Calendar;
        double now = StormLightning.ClockSeconds(calendar.TotalHours, calendar.SpeedOfTime, calendar.CalendarSpeedMul);
        Vintagestory.API.MathTools.Vec3f view = pos.GetViewVector();
        double flat = Math.Sqrt(view.X * view.X + view.Z * view.Z);
        double dirX = flat > 1e-4 ? view.X / flat : 0, dirZ = flat > 1e-4 ? view.Z / flat : 1;
        float size = Math.Clamp(lightningLook.Size, 0.25f, 3f);
        lightningTests.Add(new StormLightning.Stroke(now + 0.05, pos.X + dirX * distance, pos.Z + dirZ * distance,
            dirZ, -dirX, 5, 0.14f, 110f * size, 170f * size, 1.1f, (ulong)Environment.TickCount64 * 0x9E3779B97F4A7C15UL));
        if (cloudLightning?.Patched != true) return "added, but the game's cloud shader is not changed: " + LightningStatus;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"a stroke {distance:0} blocks ahead, rolling across your view; it lights only where there is cloud");
    }

    /// <summary>
    /// Runs as the game puts its cloud colour pass in use, once a frame: fills the patcher's flash list,
    /// relative to the player as the pass places its tiles, and returns how many.
    /// </summary>
    int ComputeLightningFlashes()
    {
        lightningLitNow = 0;
        StormLightning.Look look = lightningLook;
        if (!look.On)
        {
            lightningOffReason = "";
            return 0;
        }
        var player = capi.World?.Player?.Entity;
        if (player == null || capi.IsGamePaused)
        {
            lightningOffReason = "paused";
            return 0;
        }
        var calendar = capi.World!.Calendar;
        double now = StormLightning.ClockSeconds(calendar.TotalHours, calendar.SpeedOfTime, calendar.CalendarSpeedMul);
        lightningTests.RemoveAll(s => now - s.Start > StormLightning.LongestStrokeSeconds);

        FarRainTable.Result? field = FarClouds.Enabled ? rainTable.Latest : null;
        lightningField = field;
        int regionSize = capi.World.BlockAccessor.RegionSize;
        int seed = capi.World.Seed;
        if (field == null)
        {
            lightningStorms.Clear();
            lightningHeldStorms = 0;
            lightningOffReason = FarClouds.Enabled ? "working out where it rains" : "Far Clouds is off";
            if (lightningTests.Count == 0) return 0;
        }
        else
        {
            long nowMs = capi.ElapsedMilliseconds;
            if (!ReferenceEquals(field, lightningStormsField) || nowMs - lightningStormsMs >= LightningStormRefreshMs)
            {
                lightningStormsField = field;
                lightningStormsMs = nowMs;
                lightningHeldStorms = 0;
                StormLightning.FindStorms(field, regionSize, seed, calendar.TotalHours,
                    rainWeather?.WeatherEventConfigs, lightningRegionEvent ??= HeldRegionEvent, look.Rate,
                    lightningStorms);
            }
            lightningOffReason = lightningStorms.Count == 0 ? "no thunderstorm in range" : "";
        }

        float lightScale = Math.Clamp(look.Brightness, 0f, 3f)
            * StormLightning.DaylightFade(calendar.DayLightStrength);
        int count = StormLightning.Collect(lightningStorms, lightningTests, now, seed, regionSize, look, lightScale,
            lightningCanStrike ??= CanStrike, lightningLit);
        CountStrokes(now, regionSize, seed, look);

        float[] flashes = cloudLightning!.Flashes;
        for (int i = 0; i < count; i++)
        {
            StormLightning.Flash flash = lightningLit[i];
            flashes[4 * i] = (float)(flash.X - player.Pos.X);
            flashes[4 * i + 1] = (float)(flash.Z - player.Pos.Z);
            flashes[4 * i + 2] = flash.Radius;
            flashes[4 * i + 3] = flash.Light;
        }
        lightningLitNow = count;
        return count;
    }

    // Why strokes were dropped, for the log (dev.83): the owner saw the game's bolts but no flash.
    long lightningDropDry, lightningDropCold, lightningDropOff;
    long lightningLogMs = long.MinValue;
    long lightningLoggedSeen = -1, lightningLoggedDropped = -1;

    /// <summary>A minute between the summary lines.</summary>
    const long LightningLogMs = 60_000;

    enum StrikeVerdict { Strikes, OffField, Dry, Cold }

    /// <summary>
    /// Each stroke once, when it starts: counted as thrown or as dropped and why; and once a minute,
    /// while there is anything to say, a summary line in client-debug.log.
    /// </summary>
    void CountStrokes(double now, int regionSize, int seed, StormLightning.Look look)
    {
        double newest = lightningLastStrokeStart;
        long slot = (long)Math.Floor(now / StormLightning.SlotSeconds);
        foreach (StormLightning.Storm storm in lightningStorms)
        {
            for (long s = slot - 1; s <= slot; s++)
            {
                if (!StormLightning.TryStroke(seed, storm.RegionX, storm.RegionZ, s, regionSize,
                        storm.StrokesPerSecond, look.Size, out StormLightning.Stroke stroke)) continue;
                if (stroke.Start <= lightningLastStrokeStart || stroke.Start > now) continue;
                newest = Math.Max(newest, stroke.Start);
                switch (Judge(stroke.X, stroke.Z, storm.MinTemperature))
                {
                    case StrikeVerdict.Strikes: lightningStrokesSeen++; break;
                    case StrikeVerdict.Dry: lightningDropDry++; break;
                    case StrikeVerdict.Cold: lightningDropCold++; break;
                    default: lightningDropOff++; break;
                }
            }
        }
        lightningLastStrokeStart = newest;

        long nowMs = capi.ElapsedMilliseconds;
        long dropped = lightningDropDry + lightningDropCold + lightningDropOff;
        if (nowMs - lightningLogMs < LightningLogMs) return;
        if (lightningStorms.Count == 0 && lightningStrokesSeen == lightningLoggedSeen && dropped == lightningLoggedDropped)
            return;
        lightningLogMs = nowMs;
        lightningLoggedSeen = lightningStrokesSeen;
        lightningLoggedDropped = dropped;
        capi.Logger.Debug("[Landscapes] {0}", LightningStatus);
    }

    bool CanStrike(double x, double z, float minTemperature) => Judge(x, z, minTemperature) == StrikeVerdict.Strikes;

    StrikeVerdict Judge(double x, double z, float minTemperature)
    {
        if (lightningField is not { } field || !field.TryAt(x, z, out FarRainTable.Cell cell, out _))
            return StrikeVerdict.OffField;
        if (!cell.DrawsRain || cell.Amount < StormLightning.MinRainAmount) return StrikeVerdict.Dry;
        return cell.Temperature >= minTemperature ? StrikeVerdict.Strikes : StrikeVerdict.Cold;
    }

    /// <summary>The game's own event for a region the client holds; the far draw decides the rest.</summary>
    StormLightning.RegionEvent HeldRegionEvent(int regionX, int regionZ)
    {
        if (weatherRegionGate == null || rainWeather is not { } weather) return default;
        long key = weather.MapRegionIndex2D(regionX, regionZ);
        lock (weatherRegionGate)
        {
            if (!weather.weatherSimByMapRegion.TryGetValue(key, out WeatherSimulationRegion? region)
                || !region.IsInitialized || region.IsDummy || region.CurWeatherEvent?.State is not { } state)
                return default;
            lightningHeldStorms += state.LightningRate > 0f ? 1 : 0;
            return new StormLightning.RegionEvent(true, state.LightningRate, state.LightningMinTemp);
        }
    }
}
