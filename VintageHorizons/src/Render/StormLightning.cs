using Vintagestory.GameContent;

namespace VintageHorizons.Render;

/// <summary>
/// Distant lightning (owner, 2026-11-23; 0.5.3-dev.82): flashes that roll through storm clouds and
/// light them from inside, out to the far clouds' reach. The pure rules; the renderer feeds them the
/// weather field and hands the result to the game's cloud colour pass
/// (<see cref="CloudLightningShaderPatcher"/>).
///
/// <para>Where: the game's own thunderstorms. A thunderstorm is a weather event (light or heavy
/// thunder), chosen per region from the region's rainfall and temperature by weight, beside "no
/// event" and hail (<c>weatherevents/*.json</c>; <c>LightningRate</c> is the chance per 25 ms tick that
/// the server throws a bolt). Where the client holds the region's real weather, its event is used;
/// farther out the event is drawn as the game draws it, from the same weights, deterministically per
/// region group and epoch, as the far weather draws its patterns (<see cref="FarWeatherPick"/>). A
/// stroke strikes only where the weather field says it is raining and at least the event's
/// minimum temperature.</para>
///
/// <para>When: nothing is stored. Time is cut into half-second slots; a hash of world seed, region
/// and slot decides whether a stroke starts in that slot and shapes it, so the flashes lit at any
/// moment are a function of the world clock alone and every player sees the same ones. A stroke is
/// two to six pulses, each a short flicker a little further along a line through the cloud.</para>
/// </summary>
internal static class StormLightning
{
    /// <summary>The cloud shader's array size: the brightest flashes this frame, the rest dropped.</summary>
    internal const int MaxFlashes = 8;

    internal const double SlotSeconds = 0.5;

    /// <summary>Longer than any stroke: six pulses at the widest gap plus the longest pulse.</summary>
    internal const double LongestStrokeSeconds = 1.5;

    /// <summary>The server rolls for a bolt every 25 ms.</summary>
    internal const double GameTicksPerSecond = 40;

    /// <summary>
    /// The share of the game's bolt rate drawn as strokes at a rate dial of 100%: heavy thunder rolls
    /// 0.4 bolts a second per 512-block region, which over a horizon of storm regions flickers
    /// without rest; 0.4 of it is a stroke every six seconds or so per region.
    /// </summary>
    internal const float VisualShare = 0.4f;

    /// <summary>A stroke needs at least this much falling rain under it (the game's bolts need its
    /// rain cloud overlay over 0.15 at the region centre).</summary>
    internal const float MinRainAmount = 0.1f;

    /// <param name="On">The master switch; off computes nothing and lights nothing.</param>
    /// <param name="Rate">How often, 1 the default, 0-4.</param>
    /// <param name="Brightness">How bright a flash is, 1 the default, 0-3.</param>
    /// <param name="Size">How far a flash spreads through the cloud and how far a stroke travels, 1 the default, 0.25-3.</param>
    /// <param name="Bolts">The share of strokes beyond the game's own weather that end in a bolt to the ground, 0-1 (dev.84).</param>
    /// <param name="GroundGlow">How brightly cached ground under a flash or bolt lights, 0-3, 0 off (dev.85).</param>
    /// <param name="Thunder">Thunder's volume for our strokes, 0-2, 0 silent (dev.85).</param>
    /// <param name="SkyGlow">How much the whole dark scene lights up for a flash, 0-3, 0 off (dev.86).</param>
    /// <param name="GroundArea">How far the ground glow spreads around a flash in the cloud, 0.25-10 (dev.88; to 10 in dev.89).</param>
    /// <param name="BoltArea">How far it spreads around a bolt, 0.25-10 (dev.90; owner: bolts and cloud flashes apart).</param>
    internal readonly record struct Look(bool On, float Rate, float Brightness, float Size, float Bolts = DefaultBolts,
        float GroundGlow = CloudLook.DefaultGroundGlow, float Thunder = 1f, float SkyGlow = CloudLook.DefaultSkyGlow,
        float GroundArea = CloudLook.DefaultGroundGlowArea, float BoltArea = CloudLook.DefaultBoltGlowArea)
    {
        internal static readonly Look Default =
            new(true, 1f, CloudLook.DefaultLightningBrightness, CloudLook.DefaultLightningSize);
    }

    internal const float DefaultBolts = 0.35f;

    /// <summary>At most this many bolts drawn at once.</summary>
    internal const int MaxBolts = 4;

    /// <summary>How many spots in its region a stroke tries before it gives up for lack of rain (dev.84).</summary>
    internal const int PlacementTries = 4;

    /// <summary>
    /// A region with a thunderstorm and how many strokes a second it throws. <paramref name="Held"/>:
    /// the game runs this region's weather and throws its own bolts there, so ours stay in the cloud.
    /// </summary>
    internal readonly record struct Storm(int RegionX, int RegionZ, float StrokesPerSecond, float MinTemperature,
        bool Held = false);

    /// <summary>One stroke's shape, all from its hash. <paramref name="Bolt"/>: its last pulse drops a
    /// bolt to the ground.</summary>
    internal readonly record struct Stroke(double Start, double X, double Z, double DirX, double DirZ,
        int Pulses, float Gap, float Step, float Radius, float Strength, ulong Seed, bool Bolt = false);

    /// <summary>A lit spot in the cloud: world X and Z, how far it reaches and how bright it is.
    /// <paramref name="Core"/> 1: a bolt leaves the cloud here, so our cloud pass adds a small hot core
    /// at the cloud base over it (dev.97).</summary>
    internal readonly record struct Flash(double X, double Z, float Radius, float Light, float Core = 0f);

    /// <summary>A bolt lit now: where it comes down, how bright, and the seed of its shape;
    /// <paramref name="GroundY"/> where it strikes when known (the game's own bolts), NaN otherwise.</summary>
    internal readonly record struct BoltFlash(double X, double Z, float Light, ulong Seed, double GroundY = double.NaN);

    /// <summary>
    /// Where each ground spot's light comes from (dev.91), in the order <see cref="GroundFlashes"/> wrote
    /// them: a flash in the cloud from the cloud base, a bolt from halfway up its channel, which also
    /// marks it as a bolt, whose light hills and forests block. <paramref name="groundOf"/> gives a bolt's
    /// ground height where it does not carry one.
    /// </summary>
    internal static void GroundFlashSources(int flashes, ReadOnlySpan<BoltFlash> bolts, int spots, double cloudY,
        Func<BoltFlash, double> groundOf, Span<(double SourceY, bool Bolt)> into)
    {
        for (int i = 0; i < spots && i < into.Length; i++)
        {
            if (i < flashes)
            {
                into[i] = (cloudY, false);
                continue;
            }
            BoltFlash b = bolts[i - flashes];
            double ground = double.IsFinite(b.GroundY) ? b.GroundY : groundOf(b);
            into[i] = (0.5 * (Math.Min(ground, cloudY) + cloudY), true);
        }
    }

    /// <summary>Strokes a second for a region from the game's per-tick bolt chance.</summary>
    internal static float StrokesPerSecond(float ratePerTick, float rateDial) =>
        Math.Max(0f, ratePerTick) * (float)GameTicksPerSecond * VisualShare * Math.Max(0f, rateDial);

    /// <summary>
    /// The weather event the game would choose for a region with this climate, by its own weights
    /// and one draw: its bolt chance per tick and minimum temperature, zero for an event without
    /// lightning.
    /// </summary>
    internal static (float RatePerTick, float MinTemperature) FarEvent(WeatherEventConfig[] configs,
        float rainfall, float temperature, double draw)
    {
        if (configs.Length == 0) return (0f, 0f);
        int index = FarWeatherPick.Pick(configs, rainfall, temperature, draw);
        WeatherEventConfig chosen = configs[index];
        if (chosen.getWeight(rainfall, temperature) <= 0f || chosen.Lightning is not { } lightning)
            return (0f, 0f);
        // The game's WeatherEvent.OnBeginUse: LightningRate / 100 per tick.
        return (lightning.LightningRate / 100f, lightning.MinTemperature);
    }

    /// <summary>The real weather of a region the client holds, or <c>Known</c> false.</summary>
    internal readonly record struct RegionEvent(bool Known, float RatePerTick, float MinTemperature);

    /// <summary>
    /// Every region over <paramref name="field"/> with a thunderstorm. <paramref name="real"/> gives
    /// the game's own event where the client holds the region; elsewhere the far draw at the
    /// region's centre cell decides. Regions whose centre is off the field are skipped.
    /// </summary>
    internal static void FindStorms(FarRainTable.Result field, int regionSize, int seed, double totalHours,
        WeatherEventConfig[]? configs, Func<int, int, RegionEvent> real, float rateDial, List<Storm> into)
    {
        into.Clear();
        if (regionSize <= 0 || rateDial <= 0f) return;
        FarRainTable.Grid grid = field.Grid;
        int firstX = FloorDiv(grid.OriginTileX * FarRainTable.TileBlocks, regionSize);
        int firstZ = FloorDiv(grid.OriginTileZ * FarRainTable.TileBlocks, regionSize);
        int lastX = FloorDiv((grid.OriginTileX + grid.Width) * FarRainTable.TileBlocks - 1, regionSize);
        int lastZ = FloorDiv((grid.OriginTileZ + grid.Width) * FarRainTable.TileBlocks - 1, regionSize);
        for (int rz = firstZ; rz <= lastZ; rz++)
        {
            for (int rx = firstX; rx <= lastX; rx++)
            {
                float rate, minTemperature;
                RegionEvent held = real(rx, rz);
                if (held.Known)
                {
                    // The game's own thunderstorm: its server already weighed the temperature now
                    // (season and hour included) and throws bolts by it, while the field holds the
                    // land's yearly mean, which can be well below the minimum in a warm summer
                    // storm (dev.83). Only the rain under a stroke is checked here.
                    rate = held.RatePerTick;
                    minTemperature = float.NegativeInfinity;
                }
                else
                {
                    if (configs == null) continue;
                    double centreX = (rx + 0.5) * regionSize, centreZ = (rz + 0.5) * regionSize;
                    if (!field.TryAt(centreX, centreZ, out FarRainTable.Cell cell, out _)) continue;
                    long epoch = FarWeatherPick.Epoch(seed, rx, rz, totalHours);
                    // The game weighs its events with the region's climate read as "now values",
                    // whose Rainfall is the falling precipitation, not the yearly rainfall
                    // (WeatherSystemBase: climate.Rainfall = rainCloudness - 0.5): thunder needs
                    // 0.2-0.3 of rain actually falling at the region's centre (dev.83).
                    (rate, minTemperature) = FarEvent(configs, cell.Amount, cell.Temperature,
                        FarWeatherPick.EventDraw(seed, rx, rz, epoch));
                }
                float perSecond = StrokesPerSecond(rate, rateDial);
                if (perSecond > 0f) into.Add(new Storm(rx, rz, perSecond, minTemperature, held.Known));
            }
        }
    }

    /// <summary>Whether a stroke starts in this region and slot, and its shape.</summary>
    internal static bool TryStroke(int seed, int regionX, int regionZ, long slot, int regionSize,
        float strokesPerSecond, float size, out Stroke stroke) =>
        TryStroke(seed, new Storm(regionX, regionZ, strokesPerSecond, 0f, Held: true), slot, regionSize, size, 0f,
            out stroke);

    /// <summary>
    /// Whether a stroke starts in this storm's region and slot, and its shape. A stroke in a region
    /// the game does not run ends in a bolt for <paramref name="boltShare"/> of its hashes.
    /// </summary>
    internal static bool TryStroke(int seed, Storm storm, long slot, int regionSize, float size, float boltShare,
        out Stroke stroke)
    {
        if (!TryStrokeShape(seed, storm.RegionX, storm.RegionZ, slot, regionSize, storm.StrokesPerSecond, size,
                out stroke))
            return false;
        if (!storm.Held && Unit(stroke.Seed, 11) < boltShare) stroke = stroke with { Bolt = true };
        return true;
    }

    /// <summary>
    /// Moves a stroke to the first of <see cref="PlacementTries"/> spots in its region where
    /// <paramref name="canStrike"/> allows it: the first spot is the stroke's own, the rest from its
    /// hash. A storm covers part of its 512-block region; trying again keeps the rate the game's
    /// (dev.84; the owner's dev.83 log dropped eight strokes of ten for lack of rain).
    /// </summary>
    internal static bool Place(ref Stroke stroke, int regionX, int regionZ, int regionSize, float minTemperature,
        Func<double, double, float, bool> canStrike)
    {
        for (int attempt = 0; attempt < PlacementTries; attempt++)
        {
            double x = attempt == 0 ? stroke.X : (regionX + Unit(stroke.Seed, 80 + 2 * attempt)) * regionSize;
            double z = attempt == 0 ? stroke.Z : (regionZ + Unit(stroke.Seed, 81 + 2 * attempt)) * regionSize;
            if (!canStrike(x, z, minTemperature)) continue;
            stroke = stroke with { X = x, Z = z };
            return true;
        }
        return false;
    }

    static bool TryStrokeShape(int seed, int regionX, int regionZ, long slot, int regionSize,
        float strokesPerSecond, float size, out Stroke stroke)
    {
        stroke = default;
        if (strokesPerSecond <= 0f || regionSize <= 0) return false;
        ulong h = Hash(seed, regionX, regionZ, slot);
        double chance = 1.0 - Math.Exp(-strokesPerSecond * SlotSeconds);
        if (Unit(h, 0) >= chance) return false;
        size = Math.Clamp(size, 0.25f, 3f);
        double angle = Unit(h, 4) * 2.0 * Math.PI;
        stroke = new Stroke(
            Start: slot * SlotSeconds + Unit(h, 1) * SlotSeconds,
            X: (regionX + Unit(h, 2)) * regionSize,
            Z: (regionZ + Unit(h, 3)) * regionSize,
            DirX: Math.Cos(angle), DirZ: Math.Sin(angle),
            Pulses: 2 + (int)(Unit(h, 5) * 5),
            Gap: 0.07f + 0.15f * (float)Unit(h, 6),
            Step: (60f + 100f * (float)Unit(h, 7)) * size,
            Radius: (110f + 110f * (float)Unit(h, 8)) * size,
            Strength: 0.6f + 0.6f * (float)Unit(h, 9),
            Seed: h);
        return true;
    }

    /// <summary>How long pulse <paramref name="k"/> of a stroke lasts, 0.06-0.16 s.</summary>
    internal static double PulseSeconds(in Stroke stroke, int k) => 0.06 + 0.1 * Unit(stroke.Seed, 20 + k);

    /// <summary>
    /// Pulse <paramref name="k"/>'s light at <paramref name="now"/>, 0 outside it: a 15 ms rise, a
    /// quadratic fade, each pulse its own strength.
    /// </summary>
    internal static float PulseLight(in Stroke stroke, double now, int k)
    {
        double t = now - (stroke.Start + k * stroke.Gap);
        double length = PulseSeconds(stroke, k);
        if (t < 0 || t > length) return 0f;
        double rise = Math.Min(1.0, t / 0.015);
        double fade = 1.0 - t / length;
        double flicker = 0.55 + 0.45 * Unit(stroke.Seed, 40 + k);
        return (float)(stroke.Strength * rise * fade * fade * flicker);
    }

    /// <summary>Where pulse <paramref name="k"/> lights: a step further along the stroke, a little to the side.</summary>
    internal static (double X, double Z) PulseAt(in Stroke stroke, int k)
    {
        double along = stroke.Step * k;
        double side = (Unit(stroke.Seed, 60 + k) - 0.5) * stroke.Step * 0.8;
        return (stroke.X + stroke.DirX * along - stroke.DirZ * side,
                stroke.Z + stroke.DirZ * along + stroke.DirX * side);
    }

    /// <summary>How long a bolt shows: its first flash and the return strokes that flicker after it.</summary>
    internal const double BoltSeconds = 0.38;

    /// <summary>
    /// A bolt's light at <paramref name="now"/>: it falls with the stroke's last pulse, a 20 ms rise,
    /// then two or three return strokes flickering on a fading tail, 0 outside it.
    /// </summary>
    internal static float BoltLight(in Stroke stroke, double now)
    {
        if (!stroke.Bolt) return 0f;
        double t = now - (stroke.Start + (stroke.Pulses - 1) * stroke.Gap);
        if (t < 0 || t > BoltSeconds) return 0f;
        double rise = Math.Min(1.0, t / 0.02);
        double tail = 1.0 - t / BoltSeconds;
        int beat = (int)(t / 0.06);
        double flicker = beat == 0 ? 1.0 : 0.35 + 0.65 * Unit(stroke.Seed, 100 + beat);
        return (float)(rise * tail * Math.Sqrt(tail) * flicker);
    }

    /// <summary>Where a stroke's bolt comes down: under its last pulse.</summary>
    internal static (double X, double Z) BoltAt(in Stroke stroke) => PulseAt(stroke, stroke.Pulses - 1);

    /// <summary>
    /// The flashes lit at <paramref name="now"/>, brightest first, at most <see cref="MaxFlashes"/>.
    /// <paramref name="canStrike"/> says whether a stroke may start at a block for a storm's minimum
    /// temperature; <paramref name="extra"/> strokes (the test command) light whatever the weather.
    /// <paramref name="lightScale"/> is brightness times the daylight fade.
    /// </summary>
    internal static int Collect(IReadOnlyList<Storm> storms, IReadOnlyList<Stroke> extra, double now, int seed,
        int regionSize, Look look, float lightScale, Func<double, double, float, bool> canStrike, Span<Flash> into) =>
        Collect(storms, extra, now, seed, regionSize, look, lightScale, canStrike, into, [], out _);

    /// <summary>As above, and the bolts lit now into <paramref name="bolts"/>, the brightest kept.</summary>
    internal static int Collect(IReadOnlyList<Storm> storms, IReadOnlyList<Stroke> extra, double now, int seed,
        int regionSize, Look look, float lightScale, Func<double, double, float, bool> canStrike, Span<Flash> into,
        Span<BoltFlash> bolts, out int boltCount)
    {
        int count = 0;
        boltCount = 0;
        if (!look.On || lightScale <= 0f || into.Length == 0) return 0;
        long firstSlot = (long)Math.Floor((now - LongestStrokeSeconds) / SlotSeconds);
        long lastSlot = (long)Math.Floor(now / SlotSeconds);
        float boltShare = Math.Clamp(look.Bolts, 0f, 1f);
        for (int s = 0; s < storms.Count; s++)
        {
            Storm storm = storms[s];
            for (long slot = firstSlot; slot <= lastSlot; slot++)
            {
                if (!TryStroke(seed, storm, slot, regionSize, look.Size, boltShare, out Stroke stroke))
                    continue;
                if (stroke.Start > now || now - stroke.Start > LongestStrokeSeconds) continue;
                if (!Place(ref stroke, storm.RegionX, storm.RegionZ, regionSize, storm.MinTemperature, canStrike))
                    continue;
                count = AddPulses(stroke, now, lightScale, into, count);
                boltCount = AddBolt(stroke, now, bolts, boltCount);
            }
        }
        for (int i = 0; i < extra.Count; i++)
        {
            count = AddPulses(extra[i], now, lightScale, into, count);
            boltCount = AddBolt(extra[i], now, bolts, boltCount);
        }
        return count;
    }

    static int AddBolt(in Stroke stroke, double now, Span<BoltFlash> bolts, int count)
    {
        float light = BoltLight(stroke, now);
        if (light <= 0.01f || bolts.Length == 0) return count;
        (double x, double z) = BoltAt(stroke);
        var bolt = new BoltFlash(x, z, light, stroke.Seed);
        if (count < bolts.Length)
        {
            bolts[count] = bolt;
            return count + 1;
        }
        int dimmest = 0;
        for (int i = 1; i < bolts.Length; i++)
            if (bolts[i].Light < bolts[dimmest].Light) dimmest = i;
        if (light > bolts[dimmest].Light) bolts[dimmest] = bolt;
        return count;
    }

    /// <summary>The speed of sound, blocks a second; thunder from a kilometre arrives three seconds late.</summary>
    internal const double SoundBlocksPerSecond = 343;

    /// <summary>Thunder from further away than this is not played.</summary>
    internal const double ThunderReachBlocks = 12000;

    /// <summary>How long after the flash its thunder arrives, in seconds.</summary>
    internal static double ThunderDelay(double distance) => Math.Max(0, distance) / SoundBlocksPerSecond;

    /// <summary>
    /// Thunder's volume at a distance (dev.85; owner: "it should scale with distance"): 0.9 close by,
    /// falling to a third at 4 km and a tenth at 9 km; a bolt is louder than a flash in the cloud.
    /// Times the Thunder volume dial, at most 1; 0 beyond <see cref="ThunderReachBlocks"/>.
    /// </summary>
    internal static float ThunderVolume(double distance, bool bolt, float dial)
    {
        if (dial <= 0f || distance > ThunderReachBlocks) return 0f;
        double level = 0.9 * Math.Exp(-Math.Max(0, distance) / 4000.0) * (bolt ? 1.35 : 1.0);
        return (float)Math.Clamp(level * dial, 0.0, 1.0);
    }

    /// <summary>Deeper the further away, as the air takes the high notes: 1.05 close, 0.6 at the far end.
    /// <paramref name="unit"/> in [0, 1) varies it a little stroke to stroke.</summary>
    internal static float ThunderPitch(double distance, double unit) =>
        (float)(Math.Clamp(1.05 - Math.Max(0, distance) / 16000.0, 0.8, 1.05) * (0.9 + 0.2 * unit));

    /// <summary>
    /// The slowest a layer may play (dev.87): a lower pitch plays a recording slower and so longer,
    /// and dev.86 stacked three of them (treatment, distance, spread) down to a third of the speed,
    /// three times as long; the owner found some claps far longer than their flash.
    /// </summary>
    internal const float MinThunderPitch = 0.72f;

    /// <summary>The game's sound for a strike: its near crack for a bolt within 1.5 km, its distant rumble otherwise.</summary>
    internal static string ThunderSound(double distance, bool bolt) =>
        bolt && distance < 1500 ? "sounds/weather/lightning-near.ogg" : "sounds/weather/lightning-distant.ogg";

    /// <summary>One sound of a thunderclap: which recording, its share of the clap's volume and pitch,
    /// and how much later than the clap it starts, in seconds.</summary>
    internal readonly record struct ThunderLayer(string Sound, float Volume, float Pitch, double Delay);

    const string Distant = "sounds/weather/lightning-distant.ogg";
    const string Near = "sounds/weather/lightning-near.ogg";
    const string VeryNear = "sounds/weather/lightning-verynear.ogg";
    const string NoDistance = "sounds/weather/lightning-nodistance.ogg";
    const string Grumble = "sounds/weather/lowgrumble.ogg";

    /// <summary>
    /// A clap's sounds (dev.86; owner: repeated bolts sounded exactly alike). The game has five thunder
    /// recordings; played slower they sound deeper and longer, so each strike picks one of four
    /// treatments from its seed: far away the distant rumble, the low grumble, or the near and very
    /// near claps slowed into long rolls; a bolt within 1.5 km the near or very near crack, or the
    /// sharp crack with a slowed roll behind it. Nearly half get a quieter second rumble rolling in
    /// 0.4-1.6 s later. The clap's own pitch (<see cref="ThunderPitch"/>) multiplies each layer's.
    /// </summary>
    internal static void ThunderLayers(double distance, bool bolt, ulong seed, List<ThunderLayer> into)
    {
        into.Clear();
        // dev.87: gentler slowing, and the very near clap (three times the distant one's length) only for
        // a close bolt, so no clap outlasts its flash by much.
        int pick = (int)(Unit(seed, 130) * 4);
        if (bolt && distance < 1500)
        {
            switch (pick)
            {
                case 0: into.Add(new(Near, 1f, 1f, 0)); break;
                case 1: into.Add(new(VeryNear, 0.9f, 1f, 0)); break;
                case 2: into.Add(new(NoDistance, 0.85f, 1f, 0)); into.Add(new(Near, 0.5f, 0.9f, 0.2)); break;
                default: into.Add(new(Near, 0.9f, 0.9f, 0)); break;
            }
        }
        else
        {
            switch (pick)
            {
                case 0: into.Add(new(Distant, 1f, 1f, 0)); break;
                case 1: into.Add(new(Grumble, 1.1f, 1f, 0)); break;
                case 2: into.Add(new(Distant, 0.9f, 0.88f, 0)); break;
                default: into.Add(new(Near, 0.75f, 0.88f, 0)); break;
            }
        }
        if (Unit(seed, 131) < 0.45)
            into.Add(new(Unit(seed, 132) < 0.5 ? Grumble : Distant, 0.4f, 0.95f, 0.3 + 0.7 * Unit(seed, 133)));
    }

    /// <summary>
    /// How much the whole scene lights up for the flashes and bolts lit now (dev.86; owner: "lightning
    /// far away can illuminate everything, albeit faintly"): each counts by its light, a bolt half as
    /// much again, falling off with distance (0.86 at 1 km, 0.41 at 3 km, 0.15 at 6 km). Before the
    /// Sky glow dial and the darkness.
    /// </summary>
    internal static float SkyGlow(ReadOnlySpan<Flash> flashes, ReadOnlySpan<BoltFlash> bolts, double fromX, double fromZ)
    {
        double glow = 0;
        foreach (Flash f in flashes) glow += f.Light * Reach(f.X, f.Z);
        foreach (BoltFlash b in bolts) glow += 1.5 * b.Light * Reach(b.X, b.Z);
        return (float)glow;

        double Reach(double x, double z)
        {
            double d = Math.Sqrt((x - fromX) * (x - fromX) + (z - fromZ) * (z - fromZ)) / 2500.0;
            return 1.0 / (1.0 + d * d);
        }
    }

    /// <summary>
    /// The weight the scene's light, fog and clouds are pulled toward full brightness by: the glow
    /// times the Sky glow dial, at most 0.35, all of it at night and none once the day is bright
    /// (the game flashes its scene only below a daylight of 0.55).
    /// </summary>
    internal static float SkyGlowWeight(float glow, float dial, float dayLight)
    {
        float t = Math.Clamp((dayLight - 0.25f) / 0.3f, 0f, 1f);
        float dark = 1f - t * t * (3f - 2f * t);
        return Math.Clamp(glow * 0.12f * Math.Max(0f, dial), 0f, 0.35f) * dark;
    }

    /// <summary>
    /// Quantized vertex-alpha endpoints for the client's sunlight ramp: level 0 (deep cave / closed
    /// interior) and open sky (<paramref name="sunBrightness"/>). Uses the exact byte quantization
    /// that <c>ColorUtil.LightUtil</c> writes into terrain vertices; returns <c>(0, 0)</c> when the
    /// ramp is absent or unusable so shaders fail open cleanly.
    /// </summary>
    internal static (float Floor, float Open) SkyLightRange(float[]? levels, int sunBrightness)
    {
        if (levels == null || levels.Length == 0 || sunBrightness <= 0) return (0f, 0f);
        int openIndex = Math.Clamp(sunBrightness, 0, levels.Length - 1);
        float floor = LodTerrainRenderer.VertexLightByte(levels[0]);
        float open = LodTerrainRenderer.VertexLightByte(levels[openIndex]);
        return open - floor > 0.001f ? (floor, open) : (0f, 0f);
    }

    /// <summary>
    /// Player sky-exposure factor for lightning's global scene/fog lift, squaring normalized
    /// <c>OnlySunLight / SunBrightness</c>: 0 in deep caves (<c>sunLightLevel == 0</c>), ~0.002 at
    /// level 1, ~0.052 at level 5, and 1 under open sky.
    /// </summary>
    internal static float PlayerSkyExposure(int sunLightLevel, int sunBrightness)
    {
        if (sunBrightness <= 0) return 1f;
        float t = Math.Clamp(sunLightLevel / (float)sunBrightness, 0f, 1f);
        return t * t;
    }

    /// <summary>
    /// Smooths player sky exposure over ~0.5 s when emerging from a cave so sky glow does not pop,
    /// while dropping to 0 immediately when a loaded sample reports zero sunlight so flashes never
    /// follow the player around a dark bend.
    /// </summary>
    internal static float SmoothPlayerSkyExposure(float current, float target, float dtSeconds)
    {
        float clampedTarget = Math.Clamp(target, 0f, 1f);
        if (clampedTarget <= 0f) return 0f;
        if (current < 0f || !float.IsFinite(current)) return clampedTarget;
        float dt = Math.Clamp(float.IsFinite(dtSeconds) ? dtSeconds : 0f, 0f, 0.25f);
        if (dt <= 0f) return Math.Clamp(current, 0f, 1f);
        const float timeConstantSeconds = 0.5f;
        float alpha = 1f - MathF.Exp(-dt / timeConstantSeconds);
        return Math.Clamp(current + (clampedTarget - current) * alpha, 0f, 1f);
    }

    /// <summary>A unit hash of a stroke for its thunder's pitch.</summary>
    internal static double ThunderUnit(in Stroke stroke) => Unit(stroke.Seed, 120);

    /// <summary>At most this many lit spots on the ground: the flashes, our bolts and the game's (dev.87).</summary>
    internal const int MaxGroundFlashes = MaxFlashes + 2 * MaxBolts;

    /// <summary>
    /// The spots of ground lit now (dev.85), x, z, radius, light, into <paramref name="into"/>: under
    /// each flash a wide, soft spread of half its light, under each bolt a smaller, bright pool. Times
    /// Ground glow and, for bolts, the daylight fade (flashes carry it already). Returns how many.
    /// </summary>
    internal static int GroundFlashes(ReadOnlySpan<Flash> flashes, ReadOnlySpan<BoltFlash> bolts, float glow,
        float boltScale, Span<(double X, double Z, float Radius, float Light)> into, float area = 1f, float boltArea = 1f)
    {
        if (glow <= 0f) return 0;
        area = Math.Clamp(area, 0.25f, 10f);
        boltArea = Math.Clamp(boltArea, 0.25f, 10f);
        int n = 0;
        foreach (Flash f in flashes)
        {
            if (n >= into.Length) break;
            into[n++] = (f.X, f.Z, f.Radius * 1.3f * area, f.Light * 0.5f * glow);
        }
        foreach (BoltFlash b in bolts)
        {
            if (n >= into.Length) break;
            into[n++] = (b.X, b.Z, 140f * boltArea, b.Light * 1.4f * glow * boltScale);
        }
        return n;
    }

    /// <summary>One straight piece of a bolt: its ends in world blocks, its width and light as a share of the main channel's.</summary>
    internal readonly record struct BoltSegment(double X0, double Y0, double Z0, double X1, double Y1, double Z1,
        float Width, float Light);

    /// <summary>
    /// A bolt's path from the cloud base (<paramref name="topY"/>) down to the ground
    /// (<paramref name="groundY"/>) at (<paramref name="x"/>, <paramref name="z"/>): a jagged main
    /// channel of steps a few blocks long that wanders and pulls back toward its line, and one or two
    /// thinner, dimmer branches that fork off its upper part and die out in the air. Same seed, same path.
    /// </summary>
    internal static void BoltPath(ulong seed, double x, double z, double topY, double groundY, List<BoltSegment> into)
    {
        into.Clear();
        double height = topY - groundY;
        if (height < 8) return;
        int steps = Math.Clamp((int)(height / 7), 8, 60);
        double dy = height / steps;
        double ox = 0, oz = 0, px = x, py = topY, pz = z;
        var trunk = new (double X, double Y, double Z)[steps + 1];
        trunk[0] = (px, py, pz);
        for (int i = 1; i <= steps; i++)
        {
            ox = ox * 0.8 + (Unit(seed, 200 + 2 * i) - 0.5) * dy * 1.6;
            oz = oz * 0.8 + (Unit(seed, 201 + 2 * i) - 0.5) * dy * 1.6;
            double y = topY - i * dy;
            trunk[i] = (x + ox, y, z + oz);
            into.Add(new BoltSegment(trunk[i - 1].X, trunk[i - 1].Y, trunk[i - 1].Z, trunk[i].X, y, trunk[i].Z, 1f, 1f));
        }
        int branches = 1 + (int)(Unit(seed, 150) * 2);
        for (int b = 0; b < branches; b++)
        {
            int at = 1 + (int)(Unit(seed, 160 + b) * steps * 0.6);
            double angle = Unit(seed, 170 + b) * 2 * Math.PI;
            double reach = (0.25 + 0.3 * Unit(seed, 180 + b)) * (steps - at);
            (double bx, double by, double bz) = trunk[at];
            double sx = Math.Cos(angle) * dy * 0.9, sz = Math.Sin(angle) * dy * 0.9;
            for (int i = 1; i <= (int)reach; i++)
            {
                double nx = bx + sx + (Unit(seed, 400 + 40 * b + 2 * i) - 0.5) * dy * 1.4;
                double nz = bz + sz + (Unit(seed, 401 + 40 * b + 2 * i) - 0.5) * dy * 1.4;
                double ny = by - dy * 0.8;
                float fade = 1f - (float)i / (float)(reach + 1);
                into.Add(new BoltSegment(bx, by, bz, nx, ny, nz, 0.55f * fade + 0.2f, 0.5f * fade));
                (bx, by, bz) = (nx, ny, nz);
            }
        }
    }

    /// <summary>
    /// The light a stroke's last pulse gives the cloud (dev.96; owner: the cloud went black while its
    /// bolt still showed). With a bolt, the pulse's 0.06-0.16 s flicker ends long before the bolt's
    /// 0.38 s, so the cloud the bolt hangs from is lit by the bolt itself until it goes, following its
    /// return strokes. The square root keeps the cloud visible as long as the bolt is; it never
    /// lights the cloud more than the pulse does at its peak.
    /// </summary>
    internal static float CloudLight(in Stroke stroke, double now, int k)
    {
        float light = PulseLight(stroke, now, k);
        if (!stroke.Bolt || k != stroke.Pulses - 1) return light;
        return Math.Max(light, stroke.Strength * MathF.Sqrt(BoltLight(stroke, now)));
    }

    static int AddPulses(in Stroke stroke, double now, float lightScale, Span<Flash> into, int count)
    {
        for (int k = 0; k < stroke.Pulses; k++)
        {
            float light = CloudLight(stroke, now, k) * lightScale;
            if (light <= 0.002f) continue;
            (double x, double z) = PulseAt(stroke, k);
            float core = stroke.Bolt && k == stroke.Pulses - 1 ? 1f : 0f;
            count = Keep(into, count, new Flash(x, z, stroke.Radius, light, core));
        }
        return count;
    }

    /// <summary>One more flash into a full list: kept if brighter than the dimmest (dev.87: the game's own bolts).</summary>
    internal static int AddFlash(Span<Flash> into, int count, Flash flash) => Keep(into, count, flash);

    /// <summary>
    /// The light of one of the game's own bolts (dev.87; owner: "vanilla's lightning bolts do not
    /// illuminate the surrounding area like ours do"), from its <c>secondsAlive</c>: the game grows it
    /// over its first 0.1 and ends it at 0.7, so it is bright as it lands and fades out after.
    /// </summary>
    /// <summary>
    /// How much of a bolt's light one of the game's own gives (dev.89; owner: "the large amount of
    /// illumination seems proportionally off for the tiny lightning bolt of vanilla"). Its spot in the
    /// cloud is three quarters as wide as ours, too.
    /// </summary>
    internal const float GameBoltShare = 0.6f;

    /// <summary>Where one of the game's bolts meets the cloud: its first point, relative to where it
    /// strikes, or straight above the strike when it has none (dev.98).</summary>
    internal static (double X, double Z) GameBoltTop(double originX, double originZ, Vintagestory.API.MathTools.Vec3d? top) =>
        top == null ? (originX, originZ) : (originX + top.X, originZ + top.Z);

    internal static float GameBoltLight(float secondsAlive)
    {
        if (secondsAlive < 0f || secondsAlive > 0.7f) return 0f;
        float grow = Math.Min(1f, secondsAlive / 0.1f);
        float tail = 1f - secondsAlive / 0.7f;
        return grow * MathF.Sqrt(tail);
    }

    /// <summary>Keeps the brightest: fills, then replaces the dimmest when a brighter one comes.</summary>
    static int Keep(Span<Flash> into, int count, Flash flash)
    {
        if (count < into.Length)
        {
            into[count] = flash;
            return count + 1;
        }
        int dimmest = 0;
        for (int i = 1; i < into.Length; i++)
            if (into[i].Light < into[dimmest].Light) dimmest = i;
        if (flash.Light > into[dimmest].Light) into[dimmest] = flash;
        return count;
    }

    /// <summary>
    /// How much of a flash shows by daylight: all of it at night, a quarter in full day. The game
    /// flashes only below a daylight of 0.55; in-cloud light is still faintly seen by day.
    /// </summary>
    internal static float DaylightFade(float dayLight)
    {
        float t = Math.Clamp((dayLight - 0.2f) / 0.6f, 0f, 1f);
        return 1f - 0.75f * t * t * (3f - 2f * t);
    }

    /// <summary>
    /// The world clock in real seconds: the calendar's hours over its speed, the same on every
    /// client the server keeps in step.
    /// </summary>
    internal static double ClockSeconds(double totalHours, float speedOfTime, float speedMultiplier) =>
        totalHours * 3600.0 / Math.Max(0.001, (double)speedOfTime * Math.Max(0.001f, speedMultiplier));

    static int FloorDiv(int a, int b) => (int)Math.Floor((double)a / b);

    static double Unit(ulong h, int index) => (Mix(h + (ulong)index * 0x9E3779B97F4A7C15UL) >> 11) * (1.0 / (1UL << 53));

    static ulong Hash(int seed, int regionX, int regionZ, long slot)
    {
        ulong h = (ulong)(uint)seed * 0xD1B54A32D192ED03UL;
        h = Mix(h ^ (uint)regionX);
        h = Mix(h ^ ((ulong)(uint)regionZ << 1));
        return Mix(h ^ (ulong)slot);
    }

    static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
