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
        RemoveSkyGlow();
        playerSkyExposure = -1f;
        playerSkyExposureTicks = 0;
        playerSkyExposureFrame = -1;
        playerSkyExposureEpoch = -1;
        lightningCachedSkyGlowWeight = 0f;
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
                "rate {0:0.00}, brightness {1:0.00}, size {2:0.00}, bolts {3:0.00}, ground glow {4:0.00}, thunder {5:0.00}, "
                + "sky glow {6:0.00} (now {7:0.000}), glow area {8:0.00} under flashes and {9:0.00} under bolts",
                look.Rate, look.Brightness, look.Size, look.Bolts, look.GroundGlow, look.Thunder, look.SkyGlow, skyGlowWeight, look.GroundArea, look.BoltArea);
            if (!look.On) return "distant lightning off (" + dials + ")";
            string pass = OrderedLightningDrawing ? "lit per pixel in our cloud pass"
                : cloudLightning?.Patched == true ? "lit per 50-block tile in the game's cloud colour pass"
                : "no cloud pass takes it yet" + (cloudLightning?.Failure is { } failure ? " (" + failure + ")" : "");
            string bolts = boltsFailed ? "bolts stopped after a render error"
                : !boltShaderOk ? "bolts waiting for their shader" : $"{lightningBoltsSeen} bolts";
            string state = lightningOffReason.Length > 0 ? "; " + lightningOffReason : "";
            return $"distant lightning on ({dials}), {pass}: {lightningStorms.Count} thunderstorm regions in range"
                + $" ({lightningHeldStorms} with the game's own weather), {lightningStrokesSeen} strokes, {bolts}, {gameBoltsSeen} of the game's own bolts lit and"
                + $" {thunderPlayed} thunderclaps this session ({thunderQueue.Count} on their way),"
                + $" dropped {lightningDropDry} where too little rain falls, {lightningDropCold} too cold,"
                + $" {lightningDropOff} off the weather map; {lightningLitNow} flashes lit now{state}";
        }
    }

    /// <summary>`.dlclouds lightning test`: a stroke in the clouds ahead, whatever the weather.</summary>
    internal string AddLightningTest(double distance, bool bolt = true)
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
        var test = new StormLightning.Stroke(now + 0.05, pos.X + dirX * distance, pos.Z + dirZ * distance,
            dirZ, -dirX, 5, 0.14f, 110f * size, 170f * size, 1.1f, (ulong)Environment.TickCount64 * 0x9E3779B97F4A7C15UL,
            Bolt: bolt);
        lightningTests.Add(test);
        QueueThunder(test, now);
        if (cloudLightning?.Patched != true && !OrderedLightningDrawing)
            return "added, but neither cloud pass takes it: " + LightningStatus;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"a stroke {distance:0} blocks ahead, rolling across your view{(bolt ? " and ending in a bolt to the ground" : ", in the cloud only")}; the flash lights only where there is cloud");
    }

    // The bolts lit this frame (dev.84), drawn after the transparent pass.
    readonly StormLightning.BoltFlash[] lightningBolts = new StormLightning.BoltFlash[StormLightning.MaxBolts];
    int lightningBoltCount;
    long lightningBoltsSeen;

    // Our own cloud pass (the ordered weather volume) lights flashes per pixel; while it draws, the
    // game's tile colour pass, which can only light whole 50-block tiles, is given none (dev.84).
    long orderedLightningMs = long.MinValue;
    readonly Dictionary<int, (int Count, int Flashes, int Colour, int Core)> orderedFlashLocations = new();
    readonly float[] orderedFlashes = new float[StormLightning.MaxFlashes * 4];
    readonly float[] orderedFlashCores = new float[StormLightning.MaxFlashes];

    bool OrderedLightningDrawing => capi.ElapsedMilliseconds - orderedLightningMs < 250;

    /// <summary>The game's cloud colour pass: flashes relative to the player, none while our cloud pass draws them.</summary>
    int ComputeLightningFlashes()
    {
        if (OrderedLightningDrawing) return 0;
        var player = capi.World?.Player?.Entity;
        int count = UpdateLightning();
        if (player == null) return 0;
        float[] flashes = cloudLightning!.Flashes;
        for (int i = 0; i < count; i++)
        {
            StormLightning.Flash flash = lightningLit[i];
            flashes[4 * i] = (float)(flash.X - player.Pos.X);
            flashes[4 * i + 1] = (float)(flash.Z - player.Pos.Z);
            flashes[4 * i + 2] = flash.Radius;
            flashes[4 * i + 3] = flash.Light;
        }
        return count;
    }

    /// <summary>
    /// Our cloud pass (<c>lodprecipitationbody.fsh</c>): the flashes relative to the camera, as its rays
    /// place their samples. Set on whichever of its programs draws, after <c>Use</c>.
    /// </summary>
    void ApplyOrderedLightning(Vintagestory.API.Client.IShaderProgram shader, Vintagestory.API.MathTools.Vec3d camera)
    {
        if (shader is not Vintagestory.Client.NoObf.ShaderProgramBase native) return;
        int id = native.ProgramId;
        if (!orderedFlashLocations.TryGetValue(id, out var at))
        {
            at = (OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhFlashCount"),
                OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhFlashes"),
                OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhFlashColour"),
                OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhFlashCore"));
            orderedFlashLocations[id] = at;
        }
        orderedLightningMs = capi.ElapsedMilliseconds;
        int count = UpdateLightning();
        if (at.Count >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform1(at.Count, count);
        if (count == 0) return;
        for (int i = 0; i < count; i++)
        {
            StormLightning.Flash flash = lightningLit[i];
            orderedFlashes[4 * i] = (float)(flash.X - camera.X);
            orderedFlashes[4 * i + 1] = (float)(flash.Z - camera.Z);
            orderedFlashes[4 * i + 2] = flash.Radius;
            orderedFlashes[4 * i + 3] = flash.Light;
            orderedFlashCores[i] = flash.Core;
        }
        if (at.Flashes >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform4(at.Flashes, count, orderedFlashes);
        if (at.Core >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform1(at.Core, count, orderedFlashCores);
        var colour = CloudLightningShaderPatcher.FlashColour;
        if (at.Colour >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform3(at.Colour, colour.R, colour.G, colour.B);
    }

    /// <summary>
    /// Works out the flashes and bolts lit now into <see cref="lightningLit"/> and
    /// <see cref="lightningBolts"/>, and returns the flash count. A pure function of the clock and the
    /// weather, so the cloud passes may each ask in the same frame.
    /// </summary>
    int UpdateLightning()
    {
        StormLightning.Look look = lightningLook;
        if (!look.On)
        {
            lightningLitNow = lightningBoltCount = 0;
            lightningCachedSkyGlowWeight = 0f;
            thunderQueue.Clear();
            SetSkyGlow(0f);
            lightningOffReason = "";
            return 0;
        }
        var player = capi.World?.Player?.Entity;
        if (player == null || capi.IsGamePaused)
        {
            lightningLitNow = lightningBoltCount = 0;
            lightningCachedSkyGlowWeight = 0f;
            SetSkyGlow(0f);
            lightningOffReason = "paused";
            return 0;
        }
        var calendar = capi.World!.Calendar;
        double now = StormLightning.ClockSeconds(calendar.TotalHours, calendar.SpeedOfTime, calendar.CalendarSpeedMul);
        // Terrain, clouds and bolts each ask once a frame; the clock stands still within one (dev.85).
        // Still refresh player sky exposure once per render frame even on a clock-cache hit (e.g.
        // under /time stop) so walking into a dark cave clears any active scene/fog glow immediately.
        if (now == lightningUpdatedAt && look == lightningUpdatedLook && lightningTests.Count == lightningUpdatedTests)
        {
            if (playerSkyExposureFrame != frameCounter)
            {
                float cachedExposure = UpdatePlayerSkyExposure(player);
                SetSkyGlow(lightningCachedSkyGlowWeight, cachedExposure);
            }
            return lightningLitNow;
        }
        float skyExposure = UpdatePlayerSkyExposure(player);
        lightningUpdatedAt = now;
        lightningUpdatedLook = look;
        lightningLitNow = lightningBoltCount = 0;
        lightningTests.RemoveAll(s => now - s.Start > StormLightning.LongestStrokeSeconds);
        lightningUpdatedTests = lightningTests.Count;
        PlayDueThunder();

        FarRainTable.Result? field = FarClouds.Enabled ? rainTable.Latest : null;
        lightningField = field;
        int regionSize = capi.World.BlockAccessor.RegionSize;
        int seed = capi.World.Seed;
        if (field == null)
        {
            lightningStorms.Clear();
            lightningHeldStorms = 0;
            lightningOffReason = FarClouds.Enabled ? "working out where it rains" : "Far Clouds is off";
            if (lightningTests.Count == 0)
            {
                lightningCachedSkyGlowWeight = 0f;
                SetSkyGlow(0f, skyExposure);
                return 0;
            }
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
            lightningCanStrike ??= CanStrike, lightningLit, lightningBolts, out lightningBoltCount);
        CountStrokes(now, regionSize, seed, look);
        count = CollectGameBolts(count, lightScale, look);
        lightningLitNow = count;
        int glowBolts = AllBolts();
        float glow = count > 0 || glowBolts > 0
            ? StormLightning.SkyGlow(lightningLit.AsSpan(0, count), allBolts.AsSpan(0, glowBolts),
                player.Pos.X, player.Pos.Z)
            : 0f;
        // The flashes' light already carries Flash brightness and the daylight fade.
        lightningCachedSkyGlowWeight = StormLightning.SkyGlowWeight(glow, look.SkyGlow, calendar.DayLightStrength);
        SetSkyGlow(lightningCachedSkyGlowWeight, skyExposure);
        return count;
    }

    // Once a frame (dev.85): the clock, switch and test count the flashes were last worked out for.
    double lightningUpdatedAt = double.NaN;
    StormLightning.Look lightningUpdatedLook;
    int lightningUpdatedTests = -1;

    // Thunder waiting for its sound to arrive (dev.85): when, which sound, how loud, how deep.
    readonly List<(long DueMs, string Sound, float Volume, float Pitch)> thunderQueue = new();
    long thunderPlayed;

    /// <summary>At most this many rumbles on their way at once; more would only blur together.</summary>
    const int MaxQueuedThunder = 16;

    /// <summary>
    /// Thunder for a stroke that has just started: from its bolt, or its last pulse, at the speed of
    /// sound, quieter and deeper with distance (owner, 2026-11-23: "it should scale with distance").
    /// </summary>
    void QueueThunder(in StormLightning.Stroke stroke, double now)
    {
        if (lightningLook.Thunder <= 0f || capi.World?.Player?.Entity?.Pos is not { } pos) return;
        if (thunderQueue.Count >= MaxQueuedThunder) return;
        (double x, double z) = StormLightning.BoltAt(stroke);
        double distance = Math.Sqrt((x - pos.X) * (x - pos.X) + (z - pos.Z) * (z - pos.Z));
        float volume = StormLightning.ThunderVolume(distance, stroke.Bolt, lightningLook.Thunder);
        if (volume < 0.02f) return;
        double flashIn = Math.Max(0, stroke.Start + (stroke.Pulses - 1) * stroke.Gap - now);
        double arrives = flashIn + StormLightning.ThunderDelay(distance);
        float pitch = StormLightning.ThunderPitch(distance, StormLightning.ThunderUnit(stroke));
        // dev.86: one of several recordings and treatments per strike, sometimes a second roll behind.
        StormLightning.ThunderLayers(distance, stroke.Bolt, stroke.Seed, thunderLayers);
        foreach (StormLightning.ThunderLayer layer in thunderLayers)
        {
            long due = capi.ElapsedMilliseconds + (long)((arrives + layer.Delay) * 1000);
            thunderQueue.Add((due, layer.Sound, Math.Min(1f, volume * layer.Volume),
                Math.Max(StormLightning.MinThunderPitch, pitch * layer.Pitch)));
        }
    }

    readonly List<StormLightning.ThunderLayer> thunderLayers = new();

    // The game's own bolts lit now (dev.87): they light the cloud above them, the ground under them
    // and the dark scene as ours do; the game draws the bolts themselves, so they are not in ours.
    readonly StormLightning.BoltFlash[] gameBolts = new StormLightning.BoltFlash[StormLightning.MaxBolts];
    int gameBoltCount;
    long gameBoltsSeen;
    readonly HashSet<Vintagestory.GameContent.LightningFlash> gameBoltsCounted = new();
    readonly StormLightning.BoltFlash[] allBolts = new StormLightning.BoltFlash[2 * StormLightning.MaxBolts];
    Vintagestory.GameContent.WeatherSystemClient? lightningWeather;

    int CollectGameBolts(int count, float lightScale, StormLightning.Look look)
    {
        gameBoltCount = 0;
        var weather = rainWeather ?? (lightningWeather ??= capi.ModLoader.GetModSystem<Vintagestory.GameContent.WeatherSystemClient>());
        if (weather?.simLightning?.lightningFlashes is not { Count: > 0 } live)
        {
            gameBoltsCounted.Clear();
            return count;
        }
        float size = Math.Clamp(look.Size, 0.25f, 3f);
        foreach (var bolt in live)
        {
            if (!bolt.Alive || bolt.origin == null) continue;
            if (gameBoltsCounted.Add(bolt)) gameBoltsSeen++;
            // dev.89: a share of our bolts' light (owner: the light seemed too much for the game's thin bolt).
            float light = StormLightning.GameBoltLight(bolt.secondsAlive) * StormLightning.GameBoltShare;
            if (light <= 0.01f) continue;
            if (gameBoltCount < gameBolts.Length)
                gameBolts[gameBoltCount++] = new StormLightning.BoltFlash(bolt.origin.X, bolt.origin.Z, light, 0,
                    bolt.origin.Y);
            // dev.98 (owner: the ball for the game's bolts too): lit over the top of the game's own line,
            // which wanders a few blocks from where it strikes on its way up to the cloud level
            // (LightningFlash.genPoints: points relative to the origin, the top first).
            (double topX, double topZ) = StormLightning.GameBoltTop(bolt.origin.X, bolt.origin.Z,
                bolt.points is { Count: > 0 } points ? points[0] : null);
            count = StormLightning.AddFlash(lightningLit, count,
                new StormLightning.Flash(topX, topZ, 150f * size, 1.2f * light * lightScale, Core: 1f));
        }
        gameBoltsCounted.RemoveWhere(b => !b.Alive);
        return count;
    }

    /// <summary>Our bolts and the game's in <see cref="allBolts"/>, for the glow on the ground and in the sky.</summary>
    int AllBolts()
    {
        int n = 0;
        for (int i = 0; i < lightningBoltCount; i++) allBolts[n++] = lightningBolts[i];
        for (int i = 0; i < gameBoltCount; i++) allBolts[n++] = gameBolts[i];
        return n;
    }

    // The whole dark scene lit faintly by our flashes (dev.86): an ambient modifier of our own, kept
    // last in the game's list so the night and the weather darken first and this lifts after them.
    // Not one of LodSteadyFogColour's local modifiers, so distant terrain and the seam fog take it too.
    internal const string SkyGlowModifierName = "dodenslandscapes-lightning";
    AmbientModifier? skyGlowModifier;
    long skyGlowOrderMs = long.MinValue;
    float skyGlowWeight;
    float lightningCachedSkyGlowWeight;
    float playerSkyExposure = -1f;
    long playerSkyExposureTicks;
    long playerSkyExposureFrame = -1;
    long playerSkyExposureEpoch = -1;
    readonly Vintagestory.API.MathTools.BlockPos lightningEyePos = new(0);

    /// <summary>
    /// Samples loaded <see cref="EnumLightLevelType.OnlySunLight"/> at the player's actual eye
    /// position (with the block below as fallback, dimension-aware), smoothed independently of flash
    /// pulses. Holds the last valid exposure in this world while chunks are unloaded (starting at 0
    /// until the first loaded sample) and drops immediately to 0 in dark caves.
    /// </summary>
    float UpdatePlayerSkyExposure(Vintagestory.API.Common.EntityPlayer player)
    {
        long epoch = currentWorldEpoch();
        if (epoch != playerSkyExposureEpoch)
        {
            playerSkyExposureEpoch = epoch;
            playerSkyExposure = -1f;
            playerSkyExposureTicks = 0;
            playerSkyExposureFrame = -1;
        }
        if (playerSkyExposureFrame == frameCounter && playerSkyExposure >= 0f)
            return playerSkyExposure;
        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        float dtSeconds = playerSkyExposureTicks == 0
            ? 0f
            : Math.Max(0f, (float)((nowTicks - playerSkyExposureTicks) / (double)System.Diagnostics.Stopwatch.Frequency));
        playerSkyExposureTicks = nowTicks;
        playerSkyExposureFrame = frameCounter;

        var blocks = capi.World?.BlockAccessor;
        if (blocks == null) return playerSkyExposure >= 0f ? playerSkyExposure : 0f;

        double eyeX = player.Pos.X + (player.LocalEyePos?.X ?? 0.0);
        double eyeY = player.Pos.Y + (player.LocalEyePos?.Y ?? 0.0);
        double eyeZ = player.Pos.Z + (player.LocalEyePos?.Z ?? 0.0);
        int bx = (int)Math.Floor(eyeX);
        int by = (int)Math.Floor(eyeY);
        int bz = (int)Math.Floor(eyeZ);
        int dim = player.Pos.Dimension;

        int maxSun = -1;
        if (by >= blocks.MapSizeY)
        {
            playerSkyExposure = StormLightning.SmoothPlayerSkyExposure(playerSkyExposure, 1f, dtSeconds);
            return playerSkyExposure;
        }
        for (int dy = 0; dy >= -1; dy--)
        {
            int sy = by + dy;
            if (sy < 0 || sy >= blocks.MapSizeY) continue;
            lightningEyePos.Set(bx, sy, bz);
            lightningEyePos.dimension = dim;
            if (blocks.GetChunkAtBlockPos(lightningEyePos) == null) continue;
            int sun = blocks.GetLightLevel(lightningEyePos, EnumLightLevelType.OnlySunLight);
            if (sun > maxSun) maxSun = sun;
        }

        if (maxSun < 0)
            return playerSkyExposure >= 0f ? playerSkyExposure : 0f;

        float target = StormLightning.PlayerSkyExposure(maxSun, capi.World!.SunBrightness);
        playerSkyExposure = StormLightning.SmoothPlayerSkyExposure(playerSkyExposure, target, dtSeconds);
        return playerSkyExposure;
    }

    void SetSkyGlow(float weight, float skyExposure = 1f)
    {
        skyGlowWeight = weight;
        if (skyGlowModifier == null)
        {
            if (weight <= 0f) return;
            skyGlowModifier = new AmbientModifier().EnsurePopulated();
            skyGlowModifier.FlatFogDensity.Weight = 0f;
            skyGlowModifier.FlatFogYPos.Weight = 0f;
            skyGlowModifier.FogMin.Weight = 0f;
            skyGlowModifier.FogDensity.Weight = 0f;
            skyGlowModifier.CloudDensity.Weight = 0f;
            skyGlowModifier.LerpSpeed.Weight = 0f;
            skyGlowModifier.FogColor.Weight = 0f;
            skyGlowModifier.AmbientColor.Weight = 0f;
            skyGlowModifier.SceneBrightness.Value = 1f;
            skyGlowModifier.FogBrightness.Value = 1f;
            skyGlowModifier.CloudBrightness.Value = 1f;
        }
        var modifiers = capi.Ambient.CurrentModifiers;
        long nowMs = capi.ElapsedMilliseconds;
        if (!modifiers.ContainsKey(SkyGlowModifierName)
            || (nowMs - skyGlowOrderMs > 5000 && modifiers.IndexOfKey(SkyGlowModifierName) != modifiers.Count - 1))
        {
            modifiers.Remove(SkyGlowModifierName);
            modifiers[SkyGlowModifierName] = skyGlowModifier;
            skyGlowOrderMs = nowMs;
        }
        float localWeight = weight * Math.Clamp(skyExposure, 0f, 1f);
        skyGlowModifier.SceneBrightness.Weight = localWeight;
        skyGlowModifier.FogBrightness.Weight = localWeight;
        skyGlowModifier.CloudBrightness.Weight = Math.Min(1f, weight * 1.3f);
    }

    void RemoveSkyGlow()
    {
        if (skyGlowModifier == null) return;
        try { capi.Ambient.CurrentModifiers.Remove(SkyGlowModifierName); }
        catch { }
        skyGlowModifier = null;
        skyGlowWeight = 0f;
    }

    /// <summary>Plays the thunder whose time has come, as the game plays its own: not placed in the world.</summary>
    void PlayDueThunder()
    {
        if (thunderQueue.Count == 0) return;
        long nowMs = capi.ElapsedMilliseconds;
        for (int i = thunderQueue.Count - 1; i >= 0; i--)
        {
            var (due, sound, volume, pitch) = thunderQueue[i];
            if (due > nowMs) continue;
            thunderQueue.RemoveAt(i);
            // Over half a minute late (a long pause) it no longer belongs to any flash.
            if (nowMs - due > 30_000) continue;
            capi.World.PlaySoundAt(new AssetLocation(sound), 0, 0, 0, null, EnumSoundType.Weather, pitch, 32f, volume);
            thunderPlayed++;
        }
    }

    // The ground's lit spots this frame, camera-relative, for the terrain shaders (dev.85).
    readonly (double X, double Z, float Radius, float Light)[] groundFlashSpots =
        new (double, double, float, float)[StormLightning.MaxGroundFlashes];
    readonly float[] groundFlashUniforms = new float[StormLightning.MaxGroundFlashes * 4];
    readonly (double SourceY, bool Bolt)[] groundFlashSourceSpots = new (double, bool)[StormLightning.MaxGroundFlashes];
    readonly float[] groundFlashSourceUniforms = new float[StormLightning.MaxGroundFlashes * 2];
    System.Func<StormLightning.BoltFlash, double>? boltGroundOf;

    /// <summary>A vanilla program in use needs the land height map for a bolt's shadows this frame.</summary>
    bool vanillaBoltShadows;

    sealed class GroundFlashLocations(int id)
    {
        internal readonly int Count = OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhGroundFlashCount");
        internal readonly int Flashes = OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhGroundFlashes");
        internal readonly int Colour = OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhGroundFlashColour");
        internal readonly int PerLight = OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhGroundFlashPerLight");
        internal readonly int SkyFloor = OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhGroundFlashSkyFloor");
        internal readonly int SkyOpen = OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhGroundFlashSkyOpen");
        internal readonly int Source = OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhGroundFlashSource");
        internal readonly int Shadows = OpenTK.Graphics.OpenGL4.GL.GetUniformLocation(id, "vhFlashShadows");
    }

    readonly Dictionary<int, GroundFlashLocations> groundFlashLocations = new();

    /// <summary>A bolt's ground: where the weather field samples it, or sea level off the field.</summary>
    double BoltGround(StormLightning.BoltFlash bolt) =>
        lightningField is { } field && field.TryAt(bolt.X, bolt.Z, out FarRainTable.Cell cell, out _)
            ? cell.Y : capi.World.SeaLevel;

    /// <summary>
    /// One over the light distant terrain has at the seam, where vanilla hands over to it (the terrain
    /// shader's sky light, VanillaSkyLight): a vanilla pixel divided by it is its texture again, for
    /// ground the sky lights. At most 30, for the darkest nights (dev.90).
    /// </summary>
    float GroundFlashPerLight()
    {
        float sun = LightSunLevel ? SunLightLevel() : 1f;
        int dynamicLights = capi.Settings.Int["maxDynamicLights"];
        float level0Grey = Level0BlockLight();
        Vintagestory.API.MathTools.Vec3f light = VanillaSkyLight(new(sun * seamAmbient.X, sun * seamAmbient.Y, sun * seamAmbient.Z),
            VanillaBlockBrightness(level0Grey, capi.Settings.Float["minbrightness"], dynamicLights),
            level0Grey, VanillaLightContrast(dynamicLights));
        float luminance = 0.299f * light.X + 0.587f * light.Y + 0.114f * light.Z;
        return 1f / Math.Max(1f / 30f, luminance);
    }

    /// <summary>
    /// Cached terrain's ground glow, set with the rest of a terrain program's frame values. Set by
    /// location so a program that optimised the glow out is simply skipped.
    /// </summary>
    void ApplyGroundLightning(Vintagestory.API.Client.IShaderProgram prog, bool vanilla = false)
    {
        if (prog is not Vintagestory.Client.NoObf.ShaderProgramBase native) return;
        int id = native.ProgramId;
        if (!groundFlashLocations.TryGetValue(id, out var at))
        {
            at = new GroundFlashLocations(id);
            groundFlashLocations[id] = at;
        }
        if (at.Count < 0) return;
        int flashes = UpdateLightning();
        int count = 0;
        int bolts = AllBolts();
        if (lightningLook.GroundGlow > 0f && (flashes > 0 || bolts > 0))
        {
            float boltScale = Math.Clamp(lightningLook.Brightness, 0f, 3f)
                * StormLightning.DaylightFade(capi.World.Calendar.DayLightStrength);
            count = StormLightning.GroundFlashes(lightningLit.AsSpan(0, flashes),
                allBolts.AsSpan(0, bolts), Math.Clamp(lightningLook.GroundGlow, 0f, 6f), boltScale,
                groundFlashSpots, lightningLook.GroundArea, lightningLook.BoltArea);
        }
        OpenTK.Graphics.OpenGL4.GL.Uniform1(at.Count, 0);
        if (vanilla) vanillaBoltShadows = false;
        if (count == 0) return;
        // Vanilla terrain only (dev.90): the inverse of distant terrain's light at the seam,
        // and the client's quantized sunlight ramp endpoints so dark caves and interiors never flash.
        if (at.PerLight >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform1(at.PerLight, GroundFlashPerLight());
        if (at.SkyFloor >= 0 || at.SkyOpen >= 0)
        {
            var world = capi.World;
            (float skyFloor, float skyOpen) = StormLightning.SkyLightRange(
                world?.SunLightLevels, world?.SunBrightness ?? 0);
            if (at.SkyFloor >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform1(at.SkyFloor, skyFloor);
            if (at.SkyOpen >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform1(at.SkyOpen, skyOpen);
        }
        for (int i = 0; i < count; i++)
        {
            var spot = groundFlashSpots[i];
            groundFlashUniforms[4 * i] = (float)(spot.X - camPos.X);
            groundFlashUniforms[4 * i + 1] = (float)(spot.Z - camPos.Z);
            groundFlashUniforms[4 * i + 2] = spot.Radius;
            groundFlashUniforms[4 * i + 3] = spot.Light;
        }
        if (at.Flashes >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform4(at.Flashes, count, groundFlashUniforms);
        var colour = CloudLightningShaderPatcher.FlashColour;
        if (at.Colour >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform3(at.Colour, colour.R, colour.G, colour.B);

        // dev.91: where each spot's light comes from, so surfaces turn to it and hills block a bolt's.
        float cloudY = capi.ModLoader.GetModSystem<Vintagestory.GameContent.WeatherSystemClient>() is { } weather
            ? weather.CloudLevelRel * capi.World.BlockAccessor.MapSizeY : capi.World.SeaLevel + 100;
        StormLightning.GroundFlashSources(Math.Min(flashes, count), allBolts.AsSpan(0, bolts), count, cloudY,
            boltGroundOf ??= BoltGround, groundFlashSourceSpots);
        bool anyBolt = false;
        for (int i = 0; i < count; i++)
        {
            groundFlashSourceUniforms[2 * i] = (float)groundFlashSourceSpots[i].SourceY;
            groundFlashSourceUniforms[2 * i + 1] = groundFlashSourceSpots[i].Bolt ? 1f : 0f;
            anyBolt |= groundFlashSourceSpots[i].Bolt;
        }
        if (at.Source >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform2(at.Source, count, groundFlashSourceUniforms);
        bool shadows = anyBolt && TerrainShadowsDrawable;
        if (at.Shadows >= 0) OpenTK.Graphics.OpenGL4.GL.Uniform1(at.Shadows, shadows ? 1 : 0);
        if (vanilla)
        {
            vanillaBoltShadows = shadows;
            // Always bind vhCameraY for active vanilla flashes (including cloud-only flashes at night
            // when daytime shadow binding returned early) so vhToLight.y uses the live camera height.
            SetUniform(native, "vhCameraY", (float)camPos.Y);
            if (shadows)
            {
                // The vanilla shaders get the land height map only while sun shadows draw, never at night;
                // a bolt's shadows need it whenever one is lit.
                LodShadowHeightField.Shape coarse = LodShadowHeightField.Coarse;
                SetUniform(native, "vhShadowWrap", (float)RainWrap(camPos.X, coarse.SpanBlocks), (float)RainWrap(camPos.Z, coarse.SpanBlocks));
                SetUniform(native, "vhShadowSpan", (float)coarse.SpanBlocks);
                SetUniform(native, "vhShadowReach", coarse.ReachBlocks);
                int active = OpenTK.Graphics.OpenGL4.GL.GetInteger(OpenTK.Graphics.OpenGL4.GetPName.ActiveTexture);
                BindSampler2D(native, "vhShadowHeights", shadowHeights.TextureId);
                OpenTK.Graphics.OpenGL4.GL.ActiveTexture((OpenTK.Graphics.OpenGL4.TextureUnit)active);
            }
        }
        // Enable ground flashes only after every flash uniform, sky ramp, camera height and sampler bound cleanly.
        OpenTK.Graphics.OpenGL4.GL.Uniform1(at.Count, count);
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
                if (!StormLightning.TryStroke(seed, storm, s, regionSize, look.Size, Math.Clamp(look.Bolts, 0f, 1f),
                        out StormLightning.Stroke stroke)) continue;
                if (stroke.Start <= lightningLastStrokeStart || stroke.Start > now) continue;
                newest = Math.Max(newest, stroke.Start);
                StormLightning.Stroke placed = stroke;
                if (StormLightning.Place(ref placed, storm.RegionX, storm.RegionZ, regionSize, storm.MinTemperature,
                        lightningCanStrike ??= CanStrike))
                {
                    lightningStrokesSeen++;
                    if (placed.Bolt) lightningBoltsSeen++;
                    // Near storms keep the game's own thunder, as they keep its bolts.
                    if (!storm.Held) QueueThunder(placed, now);
                    continue;
                }
                // Dropped after every try: the reason is the first spot's.
                switch (Judge(stroke.X, stroke.Z, storm.MinTemperature))
                {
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
