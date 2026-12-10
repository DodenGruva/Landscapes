namespace VintageHorizons.Render;

/// <summary>
/// The look of far cloud shadows, rain clouds, rain shafts, terrain shadows and distance haze: the
/// dials on Developer > Clouds and > Haze and the numbers `.dlclouds shadowdepth|seamfade|raintone|
/// raindensity|rainclouds|stormcoverage|stormthickness|stormdarkening|terrainshadows|smallshadows|
/// haze|hazedistance|wetground|snowground|hailground` set. Saved in the config.
/// </summary>
/// <param name="ShadowDepth">How much light a fully covering cloud takes while the sun is up, 0-1.</param>
/// <param name="ShadowSeamFade">How much of the shadow fades out across the seam band toward vanilla
/// terrain, 0-1. 0 keeps it to the seam: fading it made shaded ground brighten as the player came
/// near, then darken again once vanilla took over (owner, 2026-11-17).</param>
/// <param name="RainTone">Rain's brightness as a share of the cloud above it, 0-1.5.</param>
/// <param name="RainDensity">How thick the rain is, 1 the default, 0-4.</param>
/// <param name="RainClouds">Master strength for the source clouds above rain, snow, and hail, 0-1.</param>
/// <param name="TerrainShadows">How much light land and forests take from the ground they shade
/// (<see cref="LodShadowHeightField"/>), 0 off, 0-1.</param>
/// <param name="SmallShadows">Small terrain shadows' share of that: small hills and trees within
/// level 0 (the fine map), 0 off, 0-1.</param>
/// <param name="HazeStrength">How far distance haze goes toward the haze colour at the very horizon,
/// 0 off, 0-1 (dev.20).</param>
/// <param name="HazeDistanceKm">How quickly it builds: past the vanilla edge, the distance in
/// kilometres at which it has reached about two thirds of its strength, 0.5-16.</param>
/// <param name="StormCoverage">Strength of the opacity floor for clouds above precipitation, 0-1.</param>
/// <param name="StormThickness">Strength of the thickness and shape response above precipitation, 0-1.</param>
/// <param name="StormDarkening">Strength of the brightness reduction above precipitation, 0-1.25.</param>
/// <param name="WetGround">How much rain darkens the distant ground under it, as wet ground, 0 off, 0-1 (dev.43).</param>
/// <param name="SnowGround">How far falling snow lightens the ground under it toward snow white, 0 off, 0-1.</param>
/// <param name="HailGround">How far falling hail lightens the ground under it toward a pale blue-white, 0 off, 0-1.</param>
/// <param name="RainTuftGain">Strength of the falling rain detail, 0-1.</param>
/// <param name="RainTuftFallSpeed">Fall speed of the rain tufts in whole blocks per second, 0-128.</param>
/// <param name="RainTuftBend">Multiplier for the lateral and vertical bend of rain tufts, 0-2.</param>
/// <param name="RainEddySpeed">Speed multiplier for rain eddies and shaft weaving, 0-3.</param>
/// <param name="RainShaftWeave">Strength of the broad rain shafts' lateral motion, 0-2.</param>
internal sealed record CloudLook(float ShadowDepth, float ShadowSeamFade, float RainTone, float RainDensity,
    float RainClouds, float TerrainShadows, float SmallShadows, float HazeStrength, float HazeDistanceKm,
    float StormCoverage, float StormThickness, float StormDarkening,
    float WetGround = CloudLook.DefaultWetGround, float SnowGround = CloudLook.DefaultSnowGround,
    float HailGround = CloudLook.DefaultHailGround,
    bool Lightning = true, float LightningRate = 1f,
    float LightningBrightness = CloudLook.DefaultLightningBrightness, float LightningSize = CloudLook.DefaultLightningSize,
    float LightningBolts = StormLightning.DefaultBolts, float GroundGlow = CloudLook.DefaultGroundGlow,
    float ThunderVolume = 1f, float SkyGlow = CloudLook.DefaultSkyGlow, float GroundGlowArea = CloudLook.DefaultGroundGlowArea,
    float BoltGlowArea = CloudLook.DefaultBoltGlowArea, bool Shadows = true,
    float ShadowContrast = CloudLook.DefaultShadowContrast,
    float LowSunShadows = CloudLook.DefaultLowSunShadows,
    float SunDiscSoftnessDeg = CloudLook.DefaultSunDiscSoftnessDeg,
    float RainTuftGain = CloudLook.DefaultRainTuftGain, float RainTuftFallSpeed = CloudLook.DefaultRainTuftFallSpeed,
    float RainTuftBend = CloudLook.DefaultRainTuftBend, float RainEddySpeed = CloudLook.DefaultRainEddySpeed,
    float RainShaftWeave = CloudLook.DefaultRainShaftWeave)
{
    /// <summary>
    /// The Shadows switch on General (0.5.3-dev.101, owner): off, terrain shadows are not drawn and no
    /// shadow map is built; the TerrainShadows and SmallShadows dials keep their values for when it is on.
    /// </summary>
    internal float TerrainShadowsInForce => Shadows ? TerrainShadows : 0f;

    /// <summary>The lightning switch and dials as the renderer takes them (dev.82). <c>Lightning</c>:
    /// distant lightning in storm clouds, off computes and lights nothing; <c>LightningRate</c>: how often
    /// strokes come, 0-4; <c>LightningBrightness</c>: how bright a flash is, 0-3; <c>LightningSize</c>: how
    /// far a flash spreads through the cloud and a stroke travels, 0.25-3.</summary>
    internal StormLightning.Look LightningLook =>
        new(Lightning, LightningRate, LightningBrightness, LightningSize, LightningBolts, GroundGlow, ThunderVolume,
            SkyGlow, GroundGlowArea, BoltGlowArea);

    /// <summary>The owner's own lightning settings, taken as the defaults (his 2026-11-23 16:07 screenshot): flash
    /// brightness 150%, flash size 175%, ground glow 300%, flash glow area 300%, bolt glow area 800%, sky glow 150%;
    /// rate 100%, bolts 35% and thunder 100%.</summary>
    internal const float DefaultLightningBrightness = 1.5f, DefaultLightningSize = 1.75f, DefaultGroundGlow = 3f,
        DefaultSkyGlow = 1.5f, DefaultGroundGlowArea = 3f, DefaultBoltGlowArea = 8f;

    internal const float DefaultWetGround = 0.4f, DefaultSnowGround = 0.45f, DefaultHailGround = 0.4f;

    /// <summary>Overhead sky-dome face contrast under cloud and terrain shadows (0-1, default 65%).</summary>
    internal const float DefaultShadowContrast = 0.65f;

    /// <summary>Low-sun shadow intensity floor near sunrise and sunset (0-1, default 80% = 40% darkening).</summary>
    internal const float DefaultLowSunShadows = LowSunShadowMath.DefaultStrength;

    /// <summary>Sun-disc softness for distant ridge shadows, in degrees (0 = point sun, max 3.5).</summary>
    internal const float DefaultSunDiscSoftnessDeg = HorizonSunDiscMath.DefaultSunDiscRadiusDeg;

    internal const float DefaultRainTuftGain = 0.65f, DefaultRainTuftFallSpeed = 48f, DefaultRainTuftBend = 1.5f,
        DefaultRainEddySpeed = 1f, DefaultRainShaftWeave = 0.5f;

    /// <summary>Shadow depth 0.55 and rain tone 0.35 are the owner's own, set by hand against his reference screenshots (2026-11-17).</summary>
    internal static readonly CloudLook Default = new(0.55f, 0f, 0.35f, 1f, 1f, 0.6f, 1f, 0.6f, 3f, 1f, 1f, 1f);

    internal CloudLook Normalize() => new(
        Math.Clamp(ShadowDepth, 0f, 1f), Math.Clamp(ShadowSeamFade, 0f, 1f), Math.Clamp(RainTone, 0f, 1.5f),
        Math.Clamp(RainDensity, 0f, 4f), Math.Clamp(RainClouds, 0f, 1f), Math.Clamp(TerrainShadows, 0f, 1f),
        Math.Clamp(SmallShadows, 0f, 1f), Math.Clamp(HazeStrength, 0f, 1f), Math.Clamp(HazeDistanceKm, 0.5f, 16f),
        Math.Clamp(StormCoverage, 0f, 1f), Math.Clamp(StormThickness, 0f, 1f),
        float.IsNaN(StormDarkening) ? Default.StormDarkening : Math.Clamp(StormDarkening, 0f, 1.25f),
        Math.Clamp(WetGround, 0f, 1f), Math.Clamp(SnowGround, 0f, 1f), Math.Clamp(HailGround, 0f, 1f),
        Lightning, Math.Clamp(LightningRate, 0f, 4f), Math.Clamp(LightningBrightness, 0f, 3f),
        Math.Clamp(LightningSize, 0.25f, 3f), Math.Clamp(LightningBolts, 0f, 1f), Math.Clamp(GroundGlow, 0f, 6f),
        Math.Clamp(ThunderVolume, 0f, 2f), Math.Clamp(SkyGlow, 0f, 3f), Math.Clamp(GroundGlowArea, 0.25f, 10f),
        Math.Clamp(BoltGlowArea, 0.25f, 10f), Shadows, Math.Clamp(ShadowContrast, 0f, 1f),
        float.IsFinite(LowSunShadows) ? Math.Clamp(LowSunShadows, 0f, 1f) : DefaultLowSunShadows,
        HorizonSunDiscMath.NormalizeRadiusDeg(SunDiscSoftnessDeg),
        float.IsFinite(RainTuftGain) ? Math.Clamp(RainTuftGain, 0f, 1f) : DefaultRainTuftGain,
        float.IsFinite(RainTuftFallSpeed) ? MathF.Round(Math.Clamp(RainTuftFallSpeed, 0f, 128f)) : DefaultRainTuftFallSpeed,
        float.IsFinite(RainTuftBend) ? Math.Clamp(RainTuftBend, 0f, 2f) : DefaultRainTuftBend,
        float.IsFinite(RainEddySpeed) ? Math.Clamp(RainEddySpeed, 0f, 3f) : DefaultRainEddySpeed,
        float.IsFinite(RainShaftWeave) ? Math.Clamp(RainShaftWeave, 0f, 2f) : DefaultRainShaftWeave);

    /// <summary>Developer > Clouds' dials (rain and storm clouds) back to their defaults; shadows, haze
    /// and lightning are left as they are.</summary>
    internal CloudLook WithCloudDefaults() =>
        this with
        {
            RainTone = Default.RainTone, RainDensity = Default.RainDensity, RainClouds = Default.RainClouds,
            RainTuftGain = Default.RainTuftGain, RainTuftFallSpeed = Default.RainTuftFallSpeed, RainTuftBend = Default.RainTuftBend,
            RainEddySpeed = Default.RainEddySpeed, RainShaftWeave = Default.RainShaftWeave,
            StormCoverage = Default.StormCoverage, StormThickness = Default.StormThickness,
            StormDarkening = Default.StormDarkening
        };

    /// <summary>Developer > Shadows' dials and switch back to their defaults, everything else left as it is.</summary>
    internal CloudLook WithShadowDefaults() =>
        this with
        {
            Shadows = Default.Shadows, ShadowDepth = Default.ShadowDepth, ShadowSeamFade = Default.ShadowSeamFade,
            TerrainShadows = Default.TerrainShadows, SmallShadows = Default.SmallShadows,
            ShadowContrast = Default.ShadowContrast, LowSunShadows = Default.LowSunShadows,
            SunDiscSoftnessDeg = Default.SunDiscSoftnessDeg
        };

    /// <summary>Developer > Lightning back to its defaults, everything else left as it is.</summary>
    internal CloudLook WithLightningDefaults() =>
        this with
        {
            Lightning = Default.Lightning, LightningRate = Default.LightningRate,
            LightningBrightness = Default.LightningBrightness, LightningSize = Default.LightningSize,
            LightningBolts = Default.LightningBolts, GroundGlow = Default.GroundGlow, ThunderVolume = Default.ThunderVolume,
            SkyGlow = Default.SkyGlow, GroundGlowArea = Default.GroundGlowArea,
            BoltGlowArea = Default.BoltGlowArea
        };

    /// <summary>Developer > Haze's dials (haze and the ground under weather) back to their defaults,
    /// everything else left as it is.</summary>
    internal CloudLook WithHazeDefaults() =>
        this with
        {
            HazeStrength = Default.HazeStrength, HazeDistanceKm = Default.HazeDistanceKm,
            WetGround = Default.WetGround, SnowGround = Default.SnowGround, HailGround = Default.HailGround
        };
}
