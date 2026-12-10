using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.GameContent;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Rain shafts (0.5.3): the rain table is the game's precipitation at each world tile's centre, snow
/// takes over below the game's rain-to-snow temperature, and the shader is wired to what the
/// renderer sets. The standalone OpenGL check exercises the actual shader.
/// </summary>
public static class FarRainChecks
{
    public static void Run(Check c)
    {
        Precipitation(c);
        ParticleRule(c);
        PublishedField(c);
        PrecipitationReach(c);
        Schedule(c);
        ShaderWiring(c);
        GroundSamplerWiring(c);
        WeatherGroundWiring(c);
        RainFoldLookup(c);
        WindSlant(c);
        RainSlantSmoothing(c);
        RainTuftParameters(c);
        RainTuftSettings(c);
        OrderedRainWiring(c);
        OrderedOitHook(c);
        PrecipitationModes(c);
    }

    static void Precipitation(Check c)
    {
        c.Eq(0f, FarRainTable.Precipitation(0.3f), "below half way there is rain cloud but no rain");
        c.Eq(0f, FarRainTable.Precipitation(0.5f), "exactly half way is still dry, as in the game");
        c.Near(0.25, FarRainTable.Precipitation(0.75f), 1e-6, "above it, the excess is the rain");
        c.Eq(1f, FarRainTable.Precipitation(2.5f), "and it tops out at one");
    }

    static void ParticleRule(Check c)
    {
        var source = new FarRainTable.Input(127, FarRainTable.HeightSource.VanillaRainMap,
            FarRainTable.ClimateSource.VanillaMap, 4f, 0.6f, EnumPrecipitationType.Auto, 4f, true);
        c.False(FarRainTable.CreateCell(source, 0.51999f).DrawsRain, "a trace of precipitation emits no droplets");
        c.True(FarRainTable.CreateCell(source, 0.52001f).DrawsRain, "just above 0.02, Auto at the snow threshold becomes rain");
        c.False(FarRainTable.CreateCell(source with { Temperature = 3.9f }, 1f).DrawsRain,
            "Auto below the local threshold is snow even in heavy precipitation");
        c.False(FarRainTable.CreateCell(source with { Type = EnumPrecipitationType.Hail, Temperature = 20f }, 1f).DrawsRain,
            "an explicit hail event stays hail in warm air");
        c.True(FarRainTable.CreateCell(source with { Type = EnumPrecipitationType.Rain, Temperature = -10f }, 1f).DrawsRain,
            "an explicit rain event stays rain in cold air");
        c.Near(0.1, FarRainTable.PlayerAmount(0.1f, 111, 110), 1e-6, "local precipitation uses the game's amount");
        c.Near(0.01, FarRainTable.PlayerAmount(0.1f, 6010, 110), 1e-6, "vanilla high-altitude particle reduction");
    }

    static void PublishedField(Check c)
    {
        var grid = FarRainTable.Grid.Around(-0.1, 550, 2);
        float forced = 0.0201f; // Its encoded amount rounds down, its eligibility must remain intact.
        var revision = new FarRainTable.WeatherRevision(forced, 0);
        var weather = (WeatherSystemClient)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSystemClient));
        var input = new FarRainTable.Input(230, FarRainTable.HeightSource.CachedTerrain,
            FarRainTable.ClimateSource.VanillaMap, 10f, 0.6f, EnumPrecipitationType.Auto, 4f, false);
        FarRainTable.Input[] cells =
            [input, input with { Type = EnumPrecipitationType.Snow }, input with { Type = EnumPrecipitationType.Hail }, input];
        var first = FarRainTable.Build(grid, 1, 1000, 2.0, revision, cells, null, 110, weather);
        c.Eq(2, first.RainyTiles, "only eligible liquid rain is counted for the diagnostic");
        c.Eq(4, first.PrecipitatingTiles, "the volume also counts snow and hail");
        c.True(first.HasPrecipitationWithin(-25, 525, 1), "the reach check sees eligible snow after quantization");
        c.True(first.TryAt(-0.1, 525, out var snowy, out var centre) && centre == (-25, 525),
            "the negative world cell uses floor coordinates and the published centre");
        c.Eq(EnumPrecipitationType.Snow, snowy.Type, "the snapshot preserves explicit precipitation type");
        c.Eq(230, snowy.Y, "the snapshot preserves the sample height");
        c.Eq((byte)5, first.Texels[0], "amount is kept separately from rain eligibility");
        c.Eq((byte)255, first.Texels[1], "quantization cannot erase an eligible light rain column");
        c.Eq((byte)128, first.Texels[3], "snow has a distinct GPU code");
        c.Eq((byte)64, first.Texels[5], "hail has a distinct GPU code");
        var second = FarRainTable.Build(grid, 1, 1010, 2.0, revision with { Override = 0 },
            cells, null, 110, weather);
        c.Eq(0, second.RainyTiles, "zero override produces a dry field");
        c.False(second.HasPrecipitationWithin(-25, 525, 5000), "a new dry snapshot has no precipitation in range");
        for (int i = 1; i < second.Texels.Length; i += 2)
            c.Eq((byte)0, second.Texels[i], "all types use the dry code below the eligibility threshold");
        c.Eq((byte)255, first.Texels[1], "building a new field does not overwrite the published data");
        c.True(first.IsCurrent(grid, 1, revision, 2.001), "small calendar advance preserves a field");
        c.False(first.IsCurrent(grid, 1, revision, 3), "a clock jump rejects stale weather");
        c.False(first.IsCurrent(grid, 2, revision, 2), "a world change rejects the old field");
        c.False(first.IsCurrent(grid, 1, revision with { Override = 0 }, 2), "an override change expires the old field");
        c.False(first.IsCurrent(grid with { OriginTileX = 80 }, 1, revision, 2), "a teleport expires the old footprint");
        c.False(first.IsCurrent(grid with { Width = 20 }, 1, revision, 2), "a grid rebuild expires the old footprint");
    }

    static void PrecipitationReach(Check c)
    {
        const int width = 132;
        var grid = new FarRainTable.Grid(width, -66, -66);
        (int X, int Z, FarRainTable.PrecipitationCode Code)[] wet =
        [
            (63, 0, FarRainTable.PrecipitationCode.Rain), (64, 0, FarRainTable.PrecipitationCode.Hail),
            (64, 66, FarRainTable.PrecipitationCode.Rain), (66, 66, FarRainTable.PrecipitationCode.Snow),
            (128, 3, FarRainTable.PrecipitationCode.Hail), (130, 131, FarRainTable.PrecipitationCode.Rain)
        ];
        var texels = new byte[width * width * 2];
        foreach (var (x, z, code) in wet)
        {
            int index = 2 * (z * width + x);
            texels[index] = 128;
            texels[index + 1] = (byte)code;
        }
        var field = new FarRainTable.Result(grid, 1, 1000, 2, default, new FarRainTable.Cell[width * width],
            texels, 3, wet.Length, System.Diagnostics.Stopwatch.GetTimestamp());

        c.True(field.HasPrecipitationWithin(-125, 25, 25), "a cell edge in reach is enough even when the centre is outside");
        c.False(field.HasPrecipitationWithin(-125, 25, 24), "a cell beyond the selected reach does not force the rain pass");
        c.False(field.HasPrecipitationWithin(-25, -25, 35), "wet corners outside the horizontal circle do not force rain");
        c.True(field.HasPrecipitationWithin(-25, -25, 36), "crossing the corner brings precipitation into reach");
        c.False(field.HasPrecipitationWithin(-25, 25, 16), "a dry gap between two wet cells stays dry");
        c.True(field.HasPrecipitationWithin(25, 25, 1), "snow on its own keeps the precipitation pass");
        c.True(field.HasPrecipitationWithin(3125, -3125, 1), "hail on its own keeps the precipitation pass");
        c.True(field.HasPrecipitationWithin(-125, -3275, 1), "the last bit in a packed word is visible");
        c.True(field.HasPrecipitationWithin(-75, -3275, 1), "the first bit in the next word is visible");
        c.True(field.HasPrecipitationWithin(-100, -3275, 25), "one row search can span two words");
        c.False(field.HasPrecipitationWithin(25, 25, 0), "zero reach is off even on a wet tile");
        c.False(field.HasPrecipitationWithin(-10000, 0, 5000), "a reach outside the weather grid is dry");

        var random = new Random(439);
        for (int sample = 0; sample < 128; sample++)
        {
            double x = random.Next(-4000, 4000) + 0.25, z = random.Next(-4000, 4000) + 0.75;
            int reach = random.Next(1, 5001);
            double nearest = double.PositiveInfinity;
            foreach (var (cellX, cellZ, _) in wet)
            {
                double left = (grid.OriginTileX + cellX) * FarRainTable.TileBlocks;
                double top = (grid.OriginTileZ + cellZ) * FarRainTable.TileBlocks;
                double dx = x - Math.Clamp(x, left, left + FarRainTable.TileBlocks);
                double dz = z - Math.Clamp(z, top, top + FarRainTable.TileBlocks);
                nearest = Math.Min(nearest, dx * dx + dz * dz);
            }
            if (Math.Abs(Math.Sqrt(nearest) - reach) > 0.1)
                c.Eq(nearest <= reach * (double)reach, field.HasPrecipitationWithin(x, z, reach),
                    $"packed reach agrees with the nearest wet cell (sample {sample})");
        }
    }

    static void Schedule(Check c)
    {
        c.True(FarRainTable.Due(0, null), "the first table is due at once, even at time zero");
        c.True(FarRainTable.Due(long.MaxValue / 2, null), "and at any later time");
        c.False(FarRainTable.Due(5000, 4000), "the next waits out the refresh");
        c.True(FarRainTable.Due(4000 + FarRainTable.RefreshMs, 4000), "and is due when it has passed");
    }

    static void RainFoldLookup(Check c)
    {
        byte[] noise = LodTerrainRenderer.MakeRainCurtainNoise();
        c.Eq((128, 32, 128), (LodTerrainRenderer.RainCurtainWidth, LodTerrainRenderer.RainCurtainHeight,
            LodTerrainRenderer.RainCurtainDepth), "rain curtain noise keeps the baked texture dimensions");
        c.Eq(128 * 32 * 128 * 4, noise.Length, "rain curtain noise uses a single RGBA8 volume");
        byte[] again = LodTerrainRenderer.MakeRainCurtainNoise();
        c.True(noise.AsSpan().SequenceEqual(again), "rain curtain noise generation is deterministic");
        int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0, minA = 255, maxA = 0;
        long sumB = 0;
        for (int i = 0; i < noise.Length; i += 4)
        {
            if (noise[i] < minR) minR = noise[i]; if (noise[i] > maxR) maxR = noise[i];
            if (noise[i + 1] < minG) minG = noise[i + 1]; if (noise[i + 1] > maxG) maxG = noise[i + 1];
            if (noise[i + 2] < minB) minB = noise[i + 2]; if (noise[i + 2] > maxB) maxB = noise[i + 2];
            if (noise[i + 3] < minA) minA = noise[i + 3]; if (noise[i + 3] > maxA) maxA = noise[i + 3];
            sumB += noise[i + 2];
        }
        c.True(maxR - minR > 100 && maxG - minG > 160 && maxB - minB > 180 && maxA - minA > 160,
            "all four baked curtain channels span wide organic contrast ranges");
        c.Near(0.5, sumB / (255.0 * (noise.Length / 4)), 0.01,
            "the realized blue-channel mean keeps the average tuft density factor close to one");
    }

    static void WindSlant(Check c)
    {
        var calm = LodTerrainRenderer.ComputeRainSlant(0, 0);
        c.True(calm.X > 0.1f && calm.Z == 0f, "calm air keeps a subtle prevailing lean rather than vertical columns");

        var breeze = LodTerrainRenderer.ComputeRainSlant(0.3, 0);
        var storm = LodTerrainRenderer.ComputeRainSlant(0.8, 0);
        var gale = LodTerrainRenderer.ComputeRainSlant(5.0, 0);
        c.True(breeze.X > calm.X && storm.X > breeze.X && gale.X >= storm.X,
            "stronger wind leans the rain further downwind");
        c.True(gale.X <= 0.451f, "gale wind slant is capped so curtains stay grounded");

        var diagonal = LodTerrainRenderer.ComputeRainSlant(-0.3, 0.4);
        c.True(diagonal.X < 0f && diagonal.Z > 0f, "slant follows arbitrary horizontal wind direction");
        c.Near(diagonal.X / diagonal.Z, -0.75, 1e-5, "slant preserves the wind vector's heading");
        c.Eq((-0.168f, 0.224f), diagonal, "established diagonal slant is unchanged");

        var justBelow = LodTerrainRenderer.ComputeRainSlant(-0.000099, 0);
        var justAbove = LodTerrainRenderer.ComputeRainSlant(-0.000101, 0);
        c.True(justBelow.X > 0f && justAbove.X > 0f, "a tiny opposing wind keeps the prevailing lean");
        c.Near(calm.X, justAbove.X, 0.0001, "crossing the old calm threshold keeps the slant continuous");

        double previousHeading = 0;
        for (int sample = 1; sample <= 50; sample++)
        {
            double speed = sample * 0.001;
            var slant = LodTerrainRenderer.ComputeRainSlant(-0.6 * speed, 0.8 * speed);
            double heading = Math.Atan2(slant.Z, slant.X);
            c.True(heading > previousHeading, $"near-calm lean turns monotonically toward wind at speed {speed:F3}");
            previousHeading = heading;
        }
        c.Near(Math.Atan2(0.8, -0.6), previousHeading, 1e-7, "the blend reaches the wind heading at speed 0.05");
        c.Eq((-0.154f, 0f), LodTerrainRenderer.ComputeRainSlant(-0.05, 0),
            "the original slant applies at the edge of the near-calm blend");

        for (int sample = 0; sample < 64; sample++)
        {
            double heading = sample * Math.Tau / 64;
            double speed = sample / 8.0;
            var slant = LodTerrainRenderer.ComputeRainSlant(speed * Math.Cos(heading), speed * Math.Sin(heading));
            c.True(SlantLength(slant) <= 0.45 + 1e-7, $"wind sample {sample} stays within the slant cap");
        }
    }

    static double SlantLength((float X, float Z) slant) =>
        Math.Sqrt((double)slant.X * slant.X + (double)slant.Z * slant.Z);

    static void RainSlantSmoothing(Check c)
    {
        c.Eq(4f, LodTerrainRenderer.RainSlantSmoothSeconds, "the wind slant smoothing time constant is four seconds");
        var start = (X: 0.45f, Z: 0f);
        var target = (X: -0.45f, Z: 0f);
        c.Eq(start, LodTerrainRenderer.StepRainSlant(start.X, start.Z, target.X, target.Z, 0f),
            "zero elapsed time leaves slant unchanged");
        c.Eq(start, LodTerrainRenderer.StepRainSlant(start.X, start.Z, target.X, target.Z, -1f),
            "negative elapsed time leaves slant unchanged");

        const float frame = 1f / 60f;
        var slant = start;
        for (int i = 0; i < 240; i++)
        {
            var next = LodTerrainRenderer.StepRainSlant(slant.X, slant.Z, target.X, target.Z, frame);
            float distance = slant.X - next.X;
            c.True(next.X > target.X && next.Z == 0 && distance > 0
                && distance <= (slant.X - target.X) * frame / LodTerrainRenderer.RainSlantSmoothSeconds,
                $"reversal frame {i} advances continuously along the previous heading toward the target");
            slant = next;
        }
        c.Near(target.X + (start.X - target.X) * Math.Exp(-1), slant.X, 2e-6,
            "four seconds of smoothing matches exponential convergence through the reversal");

        var random = new Random(62);
        for (int i = 0; i < 1000; i++)
        {
            double previousHeading = random.NextDouble() * Math.Tau;
            double targetHeading = random.NextDouble() * Math.Tau;
            var previous = LodTerrainRenderer.ComputeRainSlant(Math.Cos(previousHeading), Math.Sin(previousHeading));
            var nextTarget = LodTerrainRenderer.ComputeRainSlant(Math.Cos(targetHeading), Math.Sin(targetHeading));
            float dt = (float)(random.NextDouble() * 8.0);
            var full = LodTerrainRenderer.StepRainSlant(previous.X, previous.Z, nextTarget.X, nextTarget.Z, dt);
            var half = LodTerrainRenderer.StepRainSlant(previous.X, previous.Z, nextTarget.X, nextTarget.Z, dt / 2);
            var split = LodTerrainRenderer.StepRainSlant(half.X, half.Z, nextTarget.X, nextTarget.Z, dt / 2);
            c.True(SlantLength(full) <= 0.45 + 1e-7 && SlantLength(split) <= 0.45 + 1e-7,
                $"smoothed wind pair {i} stays within the slant cap");
            c.Near(full.X, split.X, 1e-7, $"smoothed wind pair {i} converges at the same rate in X");
            c.Near(full.Z, split.Z, 1e-7, $"smoothed wind pair {i} converges at the same rate in Z");
        }
    }

    static void RainTuftParameters(Check c)
    {
        CloudLook defaults = CloudLook.Default;
        double speedScale = Math.Sqrt(1.5);
        c.Eq((speedScale / 19, speedScale / 14.2, speedScale / 40, speedScale / 52),
            LodTerrainRenderer.ComputeRainAnimationRates(defaults.RainTuftFallSpeed, defaults.RainEddySpeed),
            "default eddy and weave cycle rates at 48 blocks/s");
        c.Eq(20f, LodTerrainRenderer.ComputeRainWeaveAmplitude(defaults.RainShaftWeave),
            "default 50% weave gives a 20-block amplitude");
        c.Eq((42f, 36f), LodTerrainRenderer.ComputeRainTuftBend(1.5f), "approved tuft bend at 150%");
        c.Eq((0f, 0f), LodTerrainRenderer.ComputeRainTuftBend(0f), "zero bend disables both axes");
        c.Eq((56f, 36.7f), LodTerrainRenderer.ComputeRainTuftBend(2f), "vertical bend saturates before folding");
        c.Eq((42f, 0f), LodTerrainRenderer.ComputeRainTuftBend(1.5f, 0f), "zero fall keeps only lateral bend");
        c.Eq((0f, 40f, 80f), (LodTerrainRenderer.ComputeRainWeaveAmplitude(0f),
            LodTerrainRenderer.ComputeRainWeaveAmplitude(1f), LodTerrainRenderer.ComputeRainWeaveAmplitude(2f)),
            "weave amplitude is 40 blocks per unit of the dial");

        foreach (float fall in new[] { 0f, 1f, 8f, 32f, defaults.RainTuftFallSpeed, 128f })
        foreach (float eddy in new[] { 0f, 1f, 3f })
        foreach (float bend in new[] { 0f, 1.5f, 2f })
        {
            var (r1, r2, _, _) = LodTerrainRenderer.ComputeRainAnimationRates(fall, eddy);
            float vertical = LodTerrainRenderer.ComputeRainTuftBend(bend, fall, eddy).Vertical;
            c.True(vertical * Math.PI * (r1 + r2) <= 0.6 * fall + 1e-4 && (fall != 0f || vertical == 0f),
                $"tufts cannot rise at fall {fall}, eddy {eddy}, bend {bend}");
        }

        var first = LodTerrainRenderer.StepRainAnimation(default, 1.0, 32f, 1f);
        c.Eq((32.0, 1.0 / 19, 1.0 / 14.2, 1.0 / 40, 1.0 / 52), first, "one second advances all five accumulators");
        c.Eq(first, LodTerrainRenderer.StepRainAnimation(first, 0.0, 128f, 3f),
            "live speed changes leave paused phases unchanged");
        var zeroFall = LodTerrainRenderer.StepRainAnimation(first, 1.0, 0f, 1f);
        c.True(zeroFall.FallOffset == first.FallOffset && zeroFall.EddyPhase1 > first.EddyPhase1
            && zeroFall.WeavePhaseA > first.WeavePhaseA, "eddies and weaving continue at zero fall");
        var zeroEddy = LodTerrainRenderer.StepRainAnimation(first, 1.0, 32f, 0f);
        c.Eq((64.0, first.EddyPhase1, first.EddyPhase2, first.WeavePhaseA, first.WeavePhaseB), zeroEddy,
            "zero eddy speed freezes eddies and weave while rain falls");

        // Start near each wrap and vary both speeds repeatedly. Measure forward deltas across wraps.
        var previous = (FallOffset: 511.9, EddyPhase1: 0.999, EddyPhase2: 0.999, WeavePhaseA: 0.999, WeavePhaseB: 0.999);
        const double dt = 0.1;
        static bool Advanced(double before, double after, double period, double expected) =>
            after >= 0.0 && after < period && Math.Abs((after - before + period) % period - expected) < 1e-10;
        for (int frame = 0; frame < 200; frame++)
        {
            float fall = frame % 2 == 0 ? 128f : 8f;
            float eddy = frame % 2 == 0 ? 3f : 1f;
            var (r1, r2, rA, rB) = LodTerrainRenderer.ComputeRainAnimationRates(fall, eddy);
            var next = LodTerrainRenderer.StepRainAnimation(previous, dt, fall, eddy);
            c.True(Advanced(previous.FallOffset, next.FallOffset, 512.0, fall * dt)
                && Advanced(previous.EddyPhase1, next.EddyPhase1, 1.0, r1 * dt)
                && Advanced(previous.EddyPhase2, next.EddyPhase2, 1.0, r2 * dt)
                && Advanced(previous.WeavePhaseA, next.WeavePhaseA, 1.0, rA * dt)
                && Advanced(previous.WeavePhaseB, next.WeavePhaseB, 1.0, rB * dt),
                $"frame {frame} advances only by the current rates and keeps all phases wrapped");
            previous = next;
        }
    }

    static void RainTuftSettings(Check c)
    {
        static (float Gain, float Speed, float Bend, float Eddy, float Weave) Animation(CloudLook look) =>
            (look.RainTuftGain, look.RainTuftFallSpeed, look.RainTuftBend, look.RainEddySpeed, look.RainShaftWeave);

        var defaults = Animation(CloudLook.Default);
        c.Eq((0.65f, 48f, 1.5f, 1f, 0.5f), defaults, "default rain animation dials");
        var legacy = Newtonsoft.Json.JsonConvert.DeserializeObject<VintageHorizonsConfig>("{\"FarCloudsRainTone\":0.5}")!;
        c.Eq(defaults, Animation(legacy.ToCloudLook()), "a saved config without animation dials uses the defaults");
        c.Eq(0.5f, legacy.ToCloudLook().RainTone, "the legacy config retains its saved rain tone");
        var dev62 = Newtonsoft.Json.JsonConvert.DeserializeObject<VintageHorizonsConfig>(
            "{\"FarCloudsRainTuftGain\":0.5,\"FarCloudsRainTuftFallSpeed\":64,\"FarCloudsRainTuftBend\":1.25}")!;
        c.Eq((0.5f, 64f, 1.25f, 1f, 0.5f), Animation(dev62.ToCloudLook()),
            "dev.62 retains its saved tuft dials and defaults the two new dials");
        var dev63 = Newtonsoft.Json.JsonConvert.DeserializeObject<VintageHorizonsConfig>(
            "{\"FarCloudsRainTuftFallSpeed\":32,\"FarCloudsRainShaftWeave\":1.0,\"FarCloudsStormDarkening\":1.0}")!.ToCloudLook();
        c.Eq((32f, 1f, 1f), (dev63.RainTuftFallSpeed, dev63.RainShaftWeave, dev63.StormDarkening),
            "saved dev.63 rain dials keep their explicit values");

        CloudLook lower = CloudLook.Default with
            { RainTuftGain = -1f, RainTuftFallSpeed = -2f, RainTuftBend = -3f, RainEddySpeed = -1f, RainShaftWeave = -1f };
        CloudLook upper = CloudLook.Default with
            { RainTuftGain = 2f, RainTuftFallSpeed = 129f, RainTuftBend = 3f, RainEddySpeed = 4f, RainShaftWeave = 3f };
        CloudLook invalid = CloudLook.Default with
        {
            RainTuftGain = float.NaN, RainTuftFallSpeed = float.NaN, RainTuftBend = float.NaN,
            RainEddySpeed = float.NaN, RainShaftWeave = float.NaN
        };
        var zeros = (0f, 0f, 0f, 0f, 0f);
        c.Eq(zeros, Animation(lower.Normalize()), "all five animation dials clamp to zero");
        c.Eq((1f, 128f, 2f, 3f, 2f), Animation(upper.Normalize()), "all five animation dials clamp to their maxima");
        c.Eq(defaults, Animation(invalid.Normalize()), "non-finite values restore the animation defaults");

        CloudLook custom = legacy.ToCloudLook() with
        {
            RainTuftGain = 0f, RainTuftFallSpeed = 23.6f, RainTuftBend = 1.75f,
            RainEddySpeed = 2.25f, RainShaftWeave = 1.25f, StormDarkening = 1.25f, HazeStrength = 0.3f
        };
        CloudLook normalized = custom.Normalize();
        c.Eq((0f, 24f, 1.75f, 2.25f, 1.25f), Animation(normalized), "normalize rounds fall speed to whole blocks per second");
        c.Eq(defaults, Animation(custom.WithCloudDefaults()), "Developer > Clouds resets all five animation dials");
        c.Eq(0.3f, custom.WithCloudDefaults().HazeStrength, "resetting Clouds preserves the user's haze dial");

        legacy.ApplyCloudLook(custom);
        c.Eq(24f, legacy.FarCloudsRainTuftFallSpeed, "the rounded fall speed is stored in the config");
        string json = Newtonsoft.Json.JsonConvert.SerializeObject(legacy);
        var reloaded = Newtonsoft.Json.JsonConvert.DeserializeObject<VintageHorizonsConfig>(json)!;
        c.Eq(normalized, reloaded.ToCloudLook(), "the saved CloudLook round-trips custom animation and storm darkening");
        legacy.ApplyCloudLook(custom with
            { RainTuftGain = 0f, RainTuftFallSpeed = 0f, RainTuftBend = 0f, RainEddySpeed = 0f, RainShaftWeave = 0f });
        json = Newtonsoft.Json.JsonConvert.SerializeObject(legacy);
        reloaded = Newtonsoft.Json.JsonConvert.DeserializeObject<VintageHorizonsConfig>(json)!;
        c.Eq(zeros, Animation(reloaded.ToCloudLook()), "explicit zeroes survive saving and reloading");
    }

    static void OrderedRainWiring(Check c)
    {
        string mod = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons");
        string volume = File.ReadAllText(Path.Combine(mod, "src", "Render", "LodTerrainRenderer.PrecipitationVolume.cs"));
        c.False(volume.Contains("CurrentWindSpeedClient", StringComparison.Ordinal),
            "ordered rain wind avoids the synthetic local rustle");
        c.True(Regex.IsMatch(volume, @"\breadonly\s+Vec3d\s+orderedWindSamplePos\s*=\s*new\(\)")
            && Regex.IsMatch(volume, @"orderedWindSamplePos\.Set\(\s*player\.Pos\.X,\s*Math\.Max\(player\.Pos\.Y,\s*frame\.CloudLevel\),\s*player\.Pos\.Z\s*\)")
            && Regex.IsMatch(volume, @"\.GetWindSpeedAt\(\s*orderedWindSamplePos\s*\)"),
            "ordered weather reuses the sample vector to read steady sky wind at or above cloud level");

        int updateStart = volume.IndexOf("bool TryDrawOrderedWeather(", StringComparison.Ordinal);
        int updateEnd = volume.IndexOf("internal string DescribeOrderedWeather(", StringComparison.Ordinal);
        int drawStart = volume.IndexOf("void DrawOrderedWeather(", StringComparison.Ordinal);
        int drawEnd = volume.IndexOf("void TraceOrderedWeatherHalf(", StringComparison.Ordinal);
        c.True(updateStart >= 0 && updateEnd > updateStart && drawStart >= 0 && drawEnd > drawStart,
            "ordered weather update and draw methods are available for the wiring check");
        if (updateStart < 0 || updateEnd <= updateStart || drawStart < 0 || drawEnd <= drawStart) return;

        string update = volume[updateStart..updateEnd];
        string draw = volume[drawStart..drawEnd];
        c.False(Regex.IsMatch(update, @"\bnew\s+Vec3d\b") || Regex.IsMatch(draw, @"\bnew\s+Vec3d\b"),
            "ordered weather allocates no new Vec3d in its update or draw");
        int sample = update.IndexOf("GetWindSpeedAt(", StringComparison.Ordinal);
        int smooth = update.IndexOf("StepRainSlant(", StringComparison.Ordinal);
        int submit = update.IndexOf("DrawOrderedWeather(shader,", StringComparison.Ordinal);
        c.True(sample >= 0 && smooth > sample && submit > smooth,
            "wind sampling and smoothing finish before ordered weather submits its bounds and trace");
        c.True(Regex.IsMatch(update, @"bool advanceWeather = !capi\.IsGamePaused && dt > 0f;\s*if \(advanceWeather\)\s*\{\s*orderedWeatherClock = [^;]+;\s*\([^;]+ =\s*StepRainAnimation\(")
            && update.Contains("if (!orderedWindInitialized || (advanceWeather && now >= nextOrderedWindSample))", StringComparison.Ordinal)
            && Regex.IsMatch(update, @"orderedWindTarget = ComputeRainSlant\(skyWind\.X, skyWind\.Z\);\s*nextOrderedWindSample = now \+ 250;")
            && Regex.IsMatch(update, @"if \(!orderedWindInitialized\)\s*\{\s*\(orderedWind\.X, orderedWind\.Y\) = orderedWindTarget;\s*orderedWindInitialized = true;\s*\}\s*else if \(advanceWeather\)\s*\(orderedWind\.X, orderedWind\.Y\) = StepRainSlant"),
            "a first rain frame snaps to sampled sky wind even paused; only active frames advance, resample or smooth thereafter");
        c.True(Regex.IsMatch(draw, @"ComputeRainTuftBend\(\s*OrderedRainTuftBend, OrderedRainTuftFallSpeed, OrderedRainEddySpeed\)")
            && Regex.IsMatch(draw, "shader.Uniform\\(\"rainTuft\", \\(float\\)rainTuftFallOffset, \\(float\\)rainEddyPhase1, \\(float\\)rainEddyPhase2,\\s*OrderedRainTuftGain\\);")
            && draw.Contains("shader.Uniform(\"rainTuftBend\", lateralBend, verticalBend);", StringComparison.Ordinal)
            && Regex.IsMatch(draw, "shader.Uniform\\(\"rainWeave\", \\(float\\)rainWeavePhaseA, \\(float\\)rainWeavePhaseB,\\s*ComputeRainWeaveAmplitude\\(OrderedRainShaftWeave\\), 0f\\);"),
            "the shared ordered weather draw binds the accumulated phases, tuft controls and weave strength");
    }

    static void ShaderWiring(Check c)
    {
        string shaders = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaders");
        string march = File.ReadAllText(Path.Combine(shaders, "lodrainshafts.fsh"));
        string draw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.RainShafts.cs"));
        string marchDraw = draw[draw.IndexOf("IShaderProgram p = rainShaftProg;", StringComparison.Ordinal)
            ..draw.IndexOf("GL.DrawArrays", StringComparison.Ordinal)];
        var set = Regex.Matches(marchDraw, "(?:Uniform|UniformMatrix|BindTexture2D)\\(\"(\\w+)\"")
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        var declared = Regex.Matches(march, "uniform\\s+\\w+\\s+(\\w+)\\s*;").Select(m => m.Groups[1].Value).ToHashSet();
        List<string> missing = set.Where(name => !declared.Contains(name)).ToList();
        c.True(set.Count > 0 && missing.Count == 0,
            $"every rain column uniform the renderer sets is declared ({set.Count} set"
            + (missing.Count == 0 ? ")" : "; missing " + string.Join(", ", missing) + ")"));
        List<string> unset = declared.Where(name => !set.Contains(name)).ToList();
        c.True(unset.Count == 0, "and every uniform it declares is set" + (unset.Count == 0 ? "" : ": " + string.Join(", ", unset)));
        c.True(march.All(ch => ch < 128), "the column shader is plain ASCII");
        // Owner, dev.10: a dither keyed to screen pixels stays on the screen while the world moves.
        c.False(Regex.IsMatch(march, @"Hash\s*\(\s*vec\d\s*\(\s*gl_FragCoord"),
            "the march has no dither keyed to screen pixels");
        string seamFog = File.ReadAllText(Path.Combine(shaders, "lodsilhouettefogvolume.fsh"));
        c.False(Regex.IsMatch(seamFog, @"Hash\s*\(\s*vec\d\s*\(\s*gl_FragCoord"),
            "nor has the seam fog: its splotchy shimmer was the same screen-keyed dither (owner, 2026-11-17)");
        string precipBody = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes", "lodprecipitationbody.fsh"));
        c.False(Regex.IsMatch(precipBody, @"(?:Hash|dot|fract)\s*\([^;\n]*gl_FragCoord"),
            "nor has lodprecipitationbody.fsh: screen-keyed dither/IGN stays off rain marches (G348)");
        c.True(precipBody.Contains("float fallLatticeT(float k)", StringComparison.Ordinal)
                && precipBody.Contains("float fallLatticeIndex(float t)", StringComparison.Ordinal)
                && precipBody.Contains("10.0 * k + 0.25 * k * k", StringComparison.Ordinal),
            "lodprecipitationbody.fsh uses shared fallLatticeT/fallLatticeIndex helpers on the 10k + 0.25k^2 lattice");

    }

    static void OrderedOitHook(Check c)
    {
        var target = LodTerrainRenderer.ResolveOrderedWeatherTarget();
        c.True(target != null, "the game exposes the volumetric cloud draw and its own cloud map");
        if (target == null) return;

        var patch = new Harmony("dodenslandscapes.checks.orderedweather");
        try
        {
            patch.Patch(target, prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(LodTerrainRenderer),
                nameof(LodTerrainRenderer.BeforeStockClouds))));
            c.True(Harmony.GetPatchInfo(target)?.Owners.Contains(patch.Id) == true,
                "Harmony binds the ordered cloud renderer to the game's draw");
            c.True(LodTerrainRenderer.BeforeStockClouds(0, EnumRenderStage.OIT, null!),
                "the stock renderer runs if no custom renderer owns the pass");
        }
        finally { patch.Unpatch(target, HarmonyPatchType.All, patch.Id); }
        c.False(Harmony.GetPatchInfo(target)?.Owners.Contains(patch.Id) == true, "the ordered renderer hook can be removed");
    }

    /// <summary>
    /// The ground under far weather (dev.43): terrain reads the falling weather's own cells, decodes
    /// their type codes the way the table writes them, and its dials reset with Developer > Haze.
    /// </summary>
    static void WeatherGroundWiring(Check c)
    {
        string mod = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons");
        string includes = Path.Combine(mod, "assets", "dodenslandscapes", "shaderincludes");
        string inputs = File.ReadAllText(Path.Combine(includes, "lodfragmentinputs.fsh"));
        string body = File.ReadAllText(Path.Combine(includes, "lodterrainbody.fsh")).Replace("\r\n", "\n");
        string renderer = Path.Combine(mod, "src", "Render");
        string ground = File.ReadAllText(Path.Combine(renderer, "LodTerrainRenderer.WeatherGround.cs"));
        string main = File.ReadAllText(Path.Combine(renderer, "LodTerrainRenderer.cs")).Replace("\r\n", "\n");
        string columns = File.ReadAllText(Path.Combine(renderer, "LodTerrainRenderer.RainShafts.cs"));

        var names = new HashSet<string>();
        AccessTools.DeclaredMethod(typeof(ShaderProgram), "collectUniformNames")
            ?.Invoke(new ShaderProgram(), ["\n" + inputs, names]);
        string[] wired = Regex.Matches(ground, "prog\\.Uniform\\(\"(\\w+)\"")
            .Select(match => match.Groups[1].Value).ToArray();
        c.True(wired.Length == 4 && wired.All(names.Contains),
            "the game recognizes every ground-under-weather uniform the renderer sets");
        c.True(LodTerrainSamplerLayout.Bindings.Count(b => b.Name == "vhWeatherCells") == 1
            && LodTerrainSamplerLayout.Bindings.Count(b => b.Unit == LodTerrainSamplerLayout.WeatherCells) == 1,
            "the weather cells have a terrain sampler unit of their own");

        // The shader samples the hardware-linear RGBA8 companion texture (R=rain, G=snow, B=hail, A=amount)
        // in 1 tap instead of 4 texelFetches, keeping identical rain/snow/hail channel separation.
        c.True(body.Contains("textureLod(vhWeatherCells, vhWeatherUv, 0.0)", StringComparison.Ordinal)
            && body.Contains("vec3 vhKind = vhWeatherSample.rgb / vhKindSum;", StringComparison.Ordinal)
            && ground.Contains("rainLinearTexture", StringComparison.Ordinal),
            "the ground decodes rain, snow and hail from the hardware-linear weather cells texture");
        c.True(body.Contains("vhWetGroundEnabled == 1 && !translucent", StringComparison.Ordinal)
            && body.Contains("* (1.0 - bandWeight)", StringComparison.Ordinal)
            && body.IndexOf("vhWetGroundEnabled", StringComparison.Ordinal)
                < body.IndexOf("#include lodsurfacefinish.fsh", StringComparison.Ordinal),
            "only land changes, before lighting, fading out toward vanilla across the seam band");

        c.True(main.Contains("cloudShadow = Render.FarCloudShadows.Read(capi, camPos);\n        cloudShadowReadsCurrentMap = false;\n        PrepareWeatherGround();", StringComparison.Ordinal)
            && main.Contains("        ApplyWeatherGround(prog);\n", StringComparison.Ordinal)
            && main.Contains("        RebindWeatherGround(target);\n", StringComparison.Ordinal),
            "the ground's field is prepared once before terrain draws, set with the frame and rebound with our samplers");
        c.True(ground.Contains("if (!ReferenceEquals(field, uploadedRain))", StringComparison.Ordinal)
            && columns.Contains("GL.BindTexture(TextureTarget.Texture2D, incomingTexture);", StringComparison.Ordinal)
            && columns.Contains("GL.PixelStore(PixelStoreParameter.UnpackAlignment, incomingUnpack);", StringComparison.Ordinal),
            "the ground shares the weather pass's upload, which puts unit 0 and the unpack alignment back");

        CloudLook look = CloudLook.Default with { WetGround = 0.1f, SnowGround = 0.2f, HailGround = 0.3f, RainDensity = 0.1f, ShadowDepth = 0.1f };
        CloudLook clouds = look.WithCloudDefaults(), shadows = look.WithShadowDefaults(), haze = look.WithHazeDefaults();
        c.True(CloudLook.Default.WetGround > 0f && CloudLook.Default.SnowGround > 0f && CloudLook.Default.HailGround > 0f,
            "the ground under weather is on by default");
        c.True(clouds.WetGround == 0.1f && clouds.HailGround == 0.3f && clouds.RainDensity == CloudLook.Default.RainDensity
                && clouds.ShadowDepth == 0.1f
                && shadows.ShadowDepth == CloudLook.Default.ShadowDepth && shadows.RainDensity == 0.1f
                && haze.WetGround == CloudLook.Default.WetGround && haze.SnowGround == CloudLook.Default.SnowGround
                && haze.ShadowDepth == 0.1f,
            "the ground's dials reset with Developer > Haze, clouds with Clouds, and shadows with Shadows");
        c.Eq(1f, (look with { WetGround = 3f }).Normalize().WetGround, "the dials are clamped to 0-1");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>("{}")!;
        c.True(legacy.WetGround == CloudLook.DefaultWetGround && legacy.SnowGround == CloudLook.DefaultSnowGround
            && legacy.HailGround == CloudLook.DefaultHailGround, "existing configs get the ground defaults");
    }

    static void GroundSamplerWiring(Check c)
    {
        string mod = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons");
        string asset = File.ReadAllText(Path.Combine(mod, "assets", "dodenslandscapes", "shaderincludes",
            "lodprecipitationground.fsh"));
        string renderer = Path.Combine(mod, "src", "Render");
        string shared = File.ReadAllText(Path.Combine(renderer, "LodTerrainRenderer.PrecipitationGround.cs"));
        string columns = File.ReadAllText(Path.Combine(renderer, "LodTerrainRenderer.RainShafts.cs"));
        string volume = File.ReadAllText(Path.Combine(renderer, "LodTerrainRenderer.PrecipitationVolume.cs"));

        // Run the installed engine's uniform collector; it is separate from OpenGL's linker.
        var names = new HashSet<string>();
        var collect = AccessTools.DeclaredMethod(typeof(ShaderProgram), "collectUniformNames");
        c.True(collect != null, "the engine uniform collector can be exercised offline");
        collect?.Invoke(new ShaderProgram(), ["\n" + asset, names]);
        var engineBindings = Regex.Matches(shared, "shader\\.Uniform\\(\"(\\w+)\"")
            .Select(match => match.Groups[1].Value).ToArray();
        c.True(engineBindings.Length == 4 && engineBindings.All(names.Contains),
            "the game recognizes every ground uniform wired through its wrapper");
        int handoffStart = shared.IndexOf("void BindPrecipitationHandoff(", StringComparison.Ordinal);
        int handoffEnd = shared.IndexOf("void ReleasePrecipitationGround(", StringComparison.Ordinal);
        string handoff = shared[handoffStart..handoffEnd];
        c.True(asset.Contains("const float localPrecipitationRadius", StringComparison.Ordinal)
            && handoff.Contains("shader.Uniform(\"precipitationPlayerOffset\", precipitationPlayerOffset)", StringComparison.Ordinal)
            && !handoff.Contains("Motion", StringComparison.Ordinal),
            "the local rain handoff follows position without changing radius as the player moves");
        c.True(asset.Contains("uniform usampler2D farseerGround;", StringComparison.Ordinal)
            && shared.Contains("GL.GetUniformLocation(native.ProgramId, \"farseerGround\")", StringComparison.Ordinal)
            && shared.Contains("GL.Uniform1(samplerLocation, PrecipitationGroundUnit);", StringComparison.Ordinal)
            && !shared.Contains("BindTexture2D(\"farseerGround\"", StringComparison.Ordinal),
            "the integer ground sampler uses its linked OpenGL location even when the engine omits it");
        c.True(columns.Contains("BindPrecipitationGround(p, columnsGroundSampler,", StringComparison.Ordinal)
            && volume.Contains("BindPrecipitationGround(shader, skipGroups ? skippingGroundSampler : orderedGroundSampler,", StringComparison.Ordinal)
            && columns.Contains("PrecipitationGroundSampler(rainShaftProg)", StringComparison.Ordinal)
            && volume.Contains("PrecipitationGroundSampler(orderedWeatherProgram)", StringComparison.Ordinal)
            && volume.Contains("PrecipitationGroundSampler(skippingWeatherProgram)", StringComparison.Ordinal),
            "each weather program resolves its own linked sampler location on shader reload");

        string shaders = Path.Combine(mod, "assets", "dodenslandscapes", "shaders");
        foreach (string pass in new[] { "lodweatherbounds", "lodweatherresolve", "lodprecipitationvolume",
                     "lodprecipitationdirect", "lodprecipitationclouds" })
        {
            string shader = File.ReadAllText(Path.Combine(shaders, pass + ".fsh"))
                .Replace("#include lodprecipitationbody.fsh", File.ReadAllText(Path.Combine(mod,
                    "assets", "dodenslandscapes", "shaderincludes", "lodprecipitationbody.fsh")));
            names.Clear();
            collect?.Invoke(new ShaderProgram(), [shader, names]);
            string[] uniforms = pass switch
            {
                "lodweatherbounds" => ["cloudMap", "rainTable", "groupBounds", "cloudOrigin", "rainOrigin",
                    "cloudTileBlocks", "rainTileBlocks", "cloudLevel", "windSlant", "hasWeather", "reduceBounds"],
                "lodweatherresolve" => ["sceneDepth", "liquidDepth", "weatherBounds", "halfNear", "halfMiddle",
                    "halfFar", "halfDepth", "invProjection", "invView", "cameraY", "cloudTileBlocks", "cloudLevel",
                    "precipitationPlayerOffset"],
                "lodprecipitationvolume" => ["weatherGroups", "weatherBounds", "rainTuft", "rainTuftBend", "rainWeave"],
                "lodprecipitationdirect" => ["weatherBounds", "rainTuft", "rainTuftBend", "rainWeave"],
                "lodprecipitationclouds" => ["weatherGroups", "weatherBounds"],
                _ => ["weatherBounds"],
            };
            c.True(uniforms.All(names.Contains), pass + " weather bindings are visible to the game's uniform collector");
        }

        string precipBody = File.ReadAllText(Path.Combine(mod, "assets", "dodenslandscapes",
            "shaderincludes", "lodprecipitationbody.fsh"));
        c.True(precipBody.All(ch => ch < 128), "lodprecipitationbody.fsh is pure ASCII (G10)");
        c.True(Regex.IsMatch(precipBody, @"\buniform\s+vec4\s+rainTuft\s*;"),
            "the falling rain shader receives the tuft offset, two eddy phases and gain");
        c.True(Regex.IsMatch(precipBody, @"\buniform\s+vec2\s+rainTuftBend\s*;")
            && Regex.IsMatch(precipBody, @"vec3 tuftWorld = vec3\(\s*sw\.x \+ ex \* rainTuftBend\.x,\s*worldY \+ rainTuft\.x \+ ev \* rainTuftBend\.y,\s*sw\.z \+ ez \* rainTuftBend\.x\s*\);"),
            "the tuft lookup applies the lateral bend to woven XZ and vertical bend in Y");
        c.True(precipBody.Contains("uniform vec4 rainWeave;", StringComparison.Ordinal)
            && precipBody.Contains("if (rainWeave.z > 0.0 && typeW.x > 0.0 && wetCover > 0.95 && below > 24.0)", StringComparison.Ordinal)
            && precipBody.Contains("smoothstep(0.95, 1.0, wetCover) * smoothstep(24.0, 48.0, below)", StringComparison.Ordinal),
            "weaving starts deep inside the wet footprint and below the cloud-base fade");
        c.True(precipBody.Contains("n = textureLod(rainFoldNoise, sw * (1.0 / 512.0), lod);", StringComparison.Ordinal)
            && precipBody.Contains("float ex = sin(TwoPi * (sw.x", StringComparison.Ordinal)
            && precipBody.Contains("float ez = sin(TwoPi * (sw.z", StringComparison.Ordinal),
            "the broad noise and both eddy phases use the same woven position");
        c.True(Regex.IsMatch(precipBody, @"vec2 uv = \(slantedXZ - rainOrigin\) \* invRainSpan;\s*vec4 w = textureLod\(rainTable, uv, 0\.0\);")
            && precipBody.Contains("floor((point.xz - cloudOrigin) / cloudTileBlocks)", StringComparison.Ordinal)
            && precipBody.Contains("vec2 fromPlayer = point.xz - precipitationPlayerOffset;", StringComparison.Ordinal),
            "the weather table, cloud attachment and local precipitation handoff ignore shaft weave");
        c.Eq(4, Regex.Matches(precipBody, @"textureLod\(rainFoldNoise,").Count,
            "shaft weave leaves the four rain noise lookups unchanged");
        c.True(Regex.IsMatch(precipBody, @"float e = 0\.0048 \* mix\(0\.12, 1\.0, n\.g\) \* typeW\.x;\s*if \(rainTuft\.w > 0\.0\)"),
            "zero tuft gain skips modulation and retains the static rain extinction calculation");
        c.True(precipBody.Contains("void marchFallGroups(", StringComparison.Ordinal),
            "lodprecipitationbody.fsh defines coarse weatherGroups skipping for falling precipitation");
        int fastPathIdx = precipBody.IndexOf("if (!crossesCloud)", StringComparison.Ordinal);
        int preCloudIdx = precipBody.IndexOf("if (crossesFall && fallFrom < cloudFrom)", StringComparison.Ordinal);
        int fastGroupCall = fastPathIdx >= 0 ? precipBody.IndexOf("marchFallGroups(", fastPathIdx, StringComparison.Ordinal) : -1;
        int preGroupCall = preCloudIdx >= 0 ? precipBody.IndexOf("marchFallGroups(", preCloudIdx, StringComparison.Ordinal) : -1;
        c.True(fastPathIdx >= 0 && fastGroupCall > fastPathIdx && fastGroupCall < preCloudIdx,
            "below-cloud !crossesCloud fast path uses weatherGroups skipping");
        c.True(preCloudIdx >= 0 && preGroupCall > preCloudIdx,
            "pre-cloud fallFrom < cloudFrom span uses weatherGroups skipping with deferred end merge");
        int traceStartIdx = precipBody.IndexOf("void traceVolume(", StringComparison.Ordinal);
        int boundsFetchIdx = precipBody.IndexOf("vec4 bounds = texelFetch(weatherBounds, ivec2(0), 0);", StringComparison.Ordinal);
        int nonOitElseIdx = boundsFetchIdx >= 0 ? precipBody.IndexOf("#else\n#if VH_CLOUDS_ONLY == 0", boundsFetchIdx, StringComparison.Ordinal) : -1;
        if (nonOitElseIdx < 0 && boundsFetchIdx >= 0)
            nonOitElseIdx = precipBody.IndexOf("#else\r\n#if VH_CLOUDS_ONLY == 0", boundsFetchIdx, StringComparison.Ordinal);
        int earlyGroundWalk = traceStartIdx >= 0 && boundsFetchIdx > traceStartIdx
            ? precipBody.IndexOf("startGroundWalk(", traceStartIdx, boundsFetchIdx - traceStartIdx, StringComparison.Ordinal)
            : -1;
        int oitGroundWalkIdx = boundsFetchIdx >= 0 && nonOitElseIdx > boundsFetchIdx
            ? precipBody.IndexOf("startGroundWalk(ray.xz)", boundsFetchIdx, nonOitElseIdx - boundsFetchIdx, StringComparison.Ordinal)
            : -1;
        c.True(traceStartIdx >= 0 && boundsFetchIdx > traceStartIdx && earlyGroundWalk < 0 && oitGroundWalkIdx > boundsFetchIdx,
            "OIT trace reads weatherBounds before initializing GroundWalk on fall-capable rays");

        c.Eq("waiting",
            LodTerrainRenderer.FormatOrderedWeatherTelemetry(
                false, false, false, 0, 0, 0, 0, LodTerrainRenderer.WeatherGroupSkipMode.Auto, "waiting"),
            "inactive weather telemetry reports fallback status");
        c.Eq("clouds-only (no precipitation field, group-skip on [clouds-only], mode off)",
            LodTerrainRenderer.FormatOrderedWeatherTelemetry(
                true, false, true, 0, 0, 0, 0, LodTerrainRenderer.WeatherGroupSkipMode.Off, "waiting"),
            "clouds-only telemetry notes clouds-only group-skip even when mode is off");
        c.Eq("half-res clouds+precip (150/10000 tiles wet = 1.5%, 10/169 rain-table groups wet = 5.9%, group-skip on, mode auto)",
            LodTerrainRenderer.FormatOrderedWeatherTelemetry(
                true, true, true, 150, 10000, 10, 169, LodTerrainRenderer.WeatherGroupSkipMode.Auto, "waiting"),
            "sparse wet telemetry reports tile share, rain-table group share, effective state and drawn mode");
        c.Eq("half-res clouds+precip (4000/10000 tiles wet = 40.0%, 150/169 rain-table groups wet = 88.8%, group-skip off, mode auto)",
            LodTerrainRenderer.FormatOrderedWeatherTelemetry(
                true, true, false, 4000, 10000, 150, 169, LodTerrainRenderer.WeatherGroupSkipMode.Auto, "waiting"),
            "broad storm telemetry reports tile share, rain-table group share, effective state and drawn mode");

        // Wet-group counting: clustered vs scattered precipitation on a non-multiple-of-8 grid (17x17 => 3x3 = 9 groups).
        var groupGrid = new FarRainTable.Grid(17, 0, 0);
        int tileCount = groupGrid.Width * groupGrid.Width;
        var emptyCells = new FarRainTable.Cell[tileCount];
        var clusteredTexels = new byte[tileCount * 2];
        for (int z = 0; z < 8; z++)
            for (int x = 0; x < 8; x++)
                clusteredTexels[(z * groupGrid.Width + x) * 2 + 1] = (byte)FarRainTable.PrecipitationCode.Rain;
        var clustered = new FarRainTable.Result(groupGrid, 1, 0, 0, default, emptyCells, clusteredTexels, 64, 64, 0);
        c.Eq(9, clustered.TotalGroups, "17x17 grid rounds up to 3x3 = 9 weather groups");
        c.Eq(1, clustered.PrecipitatingGroups, "64 wet tiles inside one 8x8 block count as 1 rain-table group");

        var scatteredTexels = new byte[tileCount * 2];
        int scatteredWet = 0;
        for (int gz = 0; gz < 3; gz++)
            for (int gx = 0; gx < 3; gx++)
            {
                int idx = (gz * 8) * groupGrid.Width + (gx * 8);
                scatteredTexels[idx * 2 + 1] = (byte)FarRainTable.PrecipitationCode.Snow;
                scatteredWet++;
            }
        var scattered = new FarRainTable.Result(groupGrid, 1, 0, 0, default, emptyCells, scatteredTexels, 0, scatteredWet, 0);
        c.Eq(9, scattered.PrecipitatingGroups, "9 tiles spread across all 3x3 blocks light up all 9 rain-table groups");

        // Auto enables group-skip at <= 60% rain-table wet groups (calibrated against RTX 3060 Ti
        // A/B at 57.8% wet groups / 27.7% wet tiles); On/Off force the switch; clouds-only stays on.
        // 40x40 tiles = 5x5 = 25 rain-table groups (8x8 tiles each). 15/25 = 60%, 16/25 = 64%.
        var broadGrid = new FarRainTable.Grid(40, 0, 0);
        int broadTiles = broadGrid.Width * broadGrid.Width;
        var broadCells = new FarRainTable.Cell[broadTiles];
        var at60Texels = new byte[broadTiles * 2];
        int at60Wet = 0;
        for (int g = 0; g < 15; g++)
        {
            int gx = g % 5, gz = g / 5;
            // Fill half of each group (32/64 tiles -> 480/1600 = 30% wet tiles > old 25% tile cutoff,
            // while still at 15/25 = 60% wet groups!).
            for (int lz = 0; lz < 4; lz++)
            for (int lx = 0; lx < 8; lx++)
            {
                int idx = (gz * 8 + lz) * broadGrid.Width + (gx * 8 + lx);
                at60Texels[idx * 2 + 1] = (byte)FarRainTable.PrecipitationCode.Rain;
                at60Wet++;
            }
        }
        var atCutoff = new FarRainTable.Result(broadGrid, 1, 0, 0, default, broadCells, at60Texels, at60Wet, at60Wet, 0);
        c.Eq(15, atCutoff.PrecipitatingGroups, "atCutoff lights up 15/25 (60%) rain-table groups");
        c.Eq(25, atCutoff.TotalGroups, "40x40 grid has 25 rain-table groups");

        var over60Texels = (byte[])at60Texels.Clone();
        // Light up one tile in group 15 -> 16/25 = 64% wet groups.
        int g15Idx = (3 * 8) * broadGrid.Width + (0 * 8);
        over60Texels[g15Idx * 2 + 1] = (byte)FarRainTable.PrecipitationCode.Rain;
        var overCutoff = new FarRainTable.Result(broadGrid, 1, 0, 0, default, broadCells, over60Texels, at60Wet + 1, at60Wet + 1, 0);
        c.Eq(16, overCutoff.PrecipitatingGroups, "overCutoff lights up 16/25 (64%) rain-table groups");

        c.True(LodTerrainRenderer.ResolveWeatherGroupSkipping(
                LodTerrainRenderer.WeatherGroupSkipMode.Off, null),
            "clouds-only (field == null) always keeps group-skip on");
        c.True(LodTerrainRenderer.ResolveWeatherGroupSkipping(
                LodTerrainRenderer.WeatherGroupSkipMode.Auto, atCutoff),
            "mode Auto enables group-skip at <= 60% wet rain-table groups (15/25) even at 30% wet tiles");
        c.False(LodTerrainRenderer.ResolveWeatherGroupSkipping(
                LodTerrainRenderer.WeatherGroupSkipMode.Auto, overCutoff),
            "mode Auto disables group-skip above 60% wet rain-table groups (16/25)");
        c.True(LodTerrainRenderer.ResolveWeatherGroupSkipping(
                LodTerrainRenderer.WeatherGroupSkipMode.On, overCutoff),
            "mode On forces group-skip above 60% wet groups for live A/B measurement");
        c.False(LodTerrainRenderer.ResolveWeatherGroupSkipping(
                LodTerrainRenderer.WeatherGroupSkipMode.Off, atCutoff),
            "mode Off forces direct path at or below 60% wet groups for live A/B measurement");

        // Chat replies separate requested mode from last rendered frame and escape dynamic failure text for VTML.
        string rawError = "cloud map failed: <generic> & <unclosed";
        string queryReply = VintageHorizonsModSystem.EscapeChatVtml(
            VintageHorizonsModSystem.FormatGroupSkipQueryReply(LodTerrainRenderer.WeatherGroupSkipMode.On, rawError));
        string setReply = VintageHorizonsModSystem.EscapeChatVtml(
            VintageHorizonsModSystem.FormatGroupSkipSetReply(LodTerrainRenderer.WeatherGroupSkipMode.Off, rawError));
        c.True(setReply.Contains("takes effect next frame", StringComparison.Ordinal)
            && setReply.Contains("last rendered frame:", StringComparison.Ordinal),
            "groupskip set reply distinguishes next-frame request from last rendered frame");
        string? queryVtmlErr = StaticAssetChecks.CheckVtmlInChatWrapper(queryReply);
        string? setVtmlErr = StaticAssetChecks.CheckVtmlInChatWrapper(setReply);
        c.True(queryVtmlErr == null && setVtmlErr == null && !queryReply.Contains('<') && !setReply.Contains('<'),
            "escaped groupskip replies tokenize cleanly in VTML even with angle brackets and ampersands in fallback status");
    }

    static void PrecipitationModes(Check c)
    {
        var json = new System.Text.Json.JsonSerializerOptions { IncludeFields = true };
        var upgraded = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>(
            """{"FarCloudsOrderedVolume":false,"FarCloudsRainShafts":true}""", json)!;
        c.True(upgraded.FarCloudsUseOrderedVolume && upgraded.FarCloudsRainShafts,
            "old diagnostic-era settings start in the ordered volume");
        var current = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>(
            """{"FarCloudsUseOrderedVolume":false,"FarCloudsRainShafts":false}""", json)!;
        c.False(current.FarCloudsUseOrderedVolume || current.FarCloudsRainShafts,
            "the saved renderer choice and falling precipitation switch persist independently");

        var renderer = (LodTerrainRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LodTerrainRenderer));
        renderer.OrderedWeatherEnabled = upgraded.FarCloudsUseOrderedVolume;
        renderer.RainShaftsEnabled = upgraded.FarCloudsRainShafts;
        renderer.RainReachBlocks = upgraded.FarCloudsRainReachBlocks;
        c.True(renderer.DrawsFallingPrecipitation && !renderer.RainColumnsEnabled,
            "normal precipitation starts with the session diagnostic disabled");
        renderer.RainColumnsEnabled = true;
        c.False(renderer.DrawsFallingPrecipitation, "explicit columns replace the falling effect during diagnosis");
        renderer.RainColumnsEnabled = false;
        renderer.RainReachBlocks = 0;
        c.False(renderer.DrawsFallingPrecipitation, "zero Rain reach skips the falling effect");
        renderer.RainReachBlocks = FarRainTable.DefaultReachBlocks;
        renderer.OrderedWeatherEnabled = false;
        c.False(renderer.DrawsFallingPrecipitation || renderer.RainColumnsEnabled,
            "switching back to vanilla never selects the solid columns");
    }
}
