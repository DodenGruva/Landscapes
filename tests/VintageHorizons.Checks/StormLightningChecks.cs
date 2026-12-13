using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using Vintagestory.Client.NoObf;
using HarmonyLib;
using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Distant lightning (dev.82): the cloud shader rewrite against the game's own cloudmap.fsh, the
/// thunderstorm draw by the game's weights, and strokes that are a pure function of the clock.
/// </summary>
public static class StormLightningChecks
{
    public static void Run(Check c)
    {
        ShaderRewrite(c);
        EventDraw(c);
        Strokes(c);
        Collecting(c);
        Storms(c);
        Settings(c);
        Placement(c);
        Bolts(c);
        OwnCloudPass(c);
        Thunder(c);
        GroundGlow(c);
        ThunderVariety(c);
        SkyGlow(c);
        Dev87(c);
        Dev88(c);
        Dev89(c);
        Dev91(c);
        CaveLightningGate(c);
    }

    static void CaveLightningGate(Check c)
    {
        // Client quantized ramp (world packet rounds to 64ths, LightUtil packs to bytes):
        // level 0 = 1/64 -> 3/255, level 1 = 11/64 -> 43/255, open (22) = 51/64 -> 203/255.
        float[] clientRamp = new float[32];
        clientRamp[0] = 1f / 64f;
        clientRamp[1] = 11f / 64f;
        clientRamp[22] = 51f / 64f;
        var (floor, open) = StormLightning.SkyLightRange(clientRamp, 22);
        c.Near(3f / 255f, floor, 1e-6, "sky light floor uses exact quantized level 0 byte");
        c.Near(203f / 255f, open, 1e-6, "sky light open uses exact quantized open-sky byte");
        c.True(StormLightning.SkyLightRange(null, 22) == (0f, 0f), "missing light table fails open (0, 0)");
        c.True(StormLightning.SkyLightRange([], 22) == (0f, 0f), "empty light table fails open (0, 0)");
        c.True(StormLightning.SkyLightRange([0.5f, 0.5f], 1) == (0f, 0f), "flat light table fails open (0, 0)");
        var (nFloor, nOpen) = StormLightning.SkyLightRange([0.05f, 0.10f], 1);
        c.True(nOpen > nFloor && nFloor > 0f, "narrow custom ramp preserves its real step without floor offset");

        // Player eye-level sky exposure follows the same squared curve.
        c.Eq(0f, StormLightning.PlayerSkyExposure(0, 22), "deep cave (sun 0) gets zero scene/fog glow");
        c.Near((1f / 22f) * (1f / 22f), StormLightning.PlayerSkyExposure(1, 22), 1e-6, "level 1 fades gently");
        c.Near((5f / 22f) * (5f / 22f), StormLightning.PlayerSkyExposure(5, 22), 1e-6, "level 5 fades with squared curve");
        c.Eq(1f, StormLightning.PlayerSkyExposure(22, 22), "open sky keeps full glow");
        c.Eq(1f, StormLightning.PlayerSkyExposure(0, 0), "invalid sunBrightness fails open");

        // Exposure smoother drops to 0 immediately on loaded cave darkness and eases smoothly when emerging.
        c.Eq(0f, StormLightning.SmoothPlayerSkyExposure(1f, 0f, 0.016f), "loaded zero sunlight cuts sky glow immediately");
        c.Eq(0.5f, StormLightning.SmoothPlayerSkyExposure(-1f, 0.5f, 0.016f), "first valid sample snaps without lag");
        float stepped = StormLightning.SmoothPlayerSkyExposure(0f, 1f, 0.1f);
        c.True(stepped > 0.1f && stepped < 0.3f, "emerging from cave eases smoothly over ~0.5 s");
        float clampedDt = StormLightning.SmoothPlayerSkyExposure(0f, 1f, 10f);
        c.True(clampedDt < 0.5f, "large frame gap dt is clamped so exposure never jumps");

        // Vanilla shader patcher: derivative-safe flow, sky gate, hue-preserving albedo cap, and textureLod.
        string patcher = VintageHorizonsPatcherText();
        int faceAt = patcher.IndexOf("dFdx(vhWorldPos)", StringComparison.Ordinal);
        int earlyAt = patcher.IndexOf("if (vhSkyExposure <= 0.0) return vec3(0.0);", StringComparison.Ordinal);
        c.True(faceAt > 0 && earlyAt > faceAt, "screen-space derivatives run before any per-pixel sky early return");
        c.True(patcher.Contains("uniform float vhGroundFlashSkyFloor;", StringComparison.Ordinal)
                && patcher.Contains("uniform float vhGroundFlashSkyOpen;", StringComparison.Ordinal),
            "vanilla ground flash declares client sky-ramp uniforms");
        c.True(patcher.Contains("float vhPeak = max(vhAlbedo.r, max(vhAlbedo.g, vhAlbedo.b));", StringComparison.Ordinal)
                && patcher.Contains("if (vhPeak > 1.0) vhAlbedo /= vhPeak;", StringComparison.Ordinal),
            "albedo recovery caps peak at 1.0 preserving hue to prevent 30x torch blowout");
        c.True(patcher.Contains("textureLod(vhShadowHeights, (vhAt + vhShadowWrap) / vhShadowSpan, 0.0).r", StringComparison.Ordinal),
            "bolt hill shadow inside sky-gated branch uses explicit textureLod");

        // Renderer binding safety: fail-open count clear, shadow bind runs before lightning, live vhCameraY,
        // and frozen-clock (/time stop) cave exposure refresh.
        string lightning = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.Lightning.cs"));
        string vanillaShadows = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.VanillaShadows.cs"));
        int clearFn = vanillaShadows.IndexOf("void ClearVanillaWorldEnableUniforms(", StringComparison.Ordinal);
        int bindEntry = vanillaShadows.IndexOf("void BindVanillaWorldShadows(", StringComparison.Ordinal);
        int rollbackCall = vanillaShadows.IndexOf("BindVanillaWorldWithRollback(", bindEntry > 0 ? bindEntry : 0, StringComparison.Ordinal);
        int bindShadowsCall = vanillaShadows.IndexOf("BindVanillaShadowUniforms(s.Program)", rollbackCall > 0 ? rollbackCall : 0, StringComparison.Ordinal);
        int applyFlashCall = vanillaShadows.IndexOf("ApplyGroundLightning(s.Program, vanilla: true)", bindShadowsCall > 0 ? bindShadowsCall : 0, StringComparison.Ordinal);
        c.True(clearFn > 0 && bindEntry > clearFn && rollbackCall > bindEntry && bindShadowsCall > rollbackCall && applyFlashCall > bindShadowsCall,
            "BindVanillaWorldShadows clears all enable flags, binds shadows before ground lightning, and rolls back on failure");

        // Runtime rollback check: a forced failure in either shadow binding or lightning binding
        // clears every enable flag before rethrowing.
        var state = new int[] { 0, 0, 0, 0 }; // [shadowOn, steadyOn, liveCascades, flashCount]
        bool threw = false;
        try
        {
            LodTerrainRenderer.BindVanillaWorldWithRollback(
                state,
                static s => { s[0] = 0; s[1] = 0; s[2] = 0; s[3] = 0; },
                static s => { s[0] = 1; s[1] = 1; s[2] = 2; },
                static s => { s[3] = 2; throw new InvalidOperationException("injected lightning bind failure"); });
        }
        catch (InvalidOperationException) { threw = true; }
        c.True(threw && state[0] == 0 && state[1] == 0 && state[2] == 0 && state[3] == 0,
            "forced lightning-bind failure after successful shadow bind rolls back all shadow and flash enable flags");

        threw = false;
        bool lightningRan = false;
        try
        {
            LodTerrainRenderer.BindVanillaWorldWithRollback(
                state,
                static s => { s[0] = 0; s[1] = 0; s[2] = 0; s[3] = 0; },
                static s => { s[0] = 1; throw new InvalidOperationException("injected shadow bind failure"); },
                s => { lightningRan = true; s[3] = 2; });
        }
        catch (InvalidOperationException) { threw = true; }
        c.True(threw && !lightningRan && state[0] == 0 && state[3] == 0,
            "forced shadow-bind failure rolls back enable flags and skips lightning");
        int applyGround = lightning.IndexOf("void ApplyGroundLightning(", StringComparison.Ordinal);
        int zeroCount = lightning.IndexOf("GL.Uniform1(at.Count, 0);", applyGround > 0 ? applyGround : 0, StringComparison.Ordinal);
        int camYBind = lightning.IndexOf("SetUniform(native, \"vhCameraY\", (float)camPos.Y);", applyGround > 0 ? applyGround : 0, StringComparison.Ordinal);
        int shadowCheck = lightning.IndexOf("if (shadows)", camYBind > 0 ? camYBind : 0, StringComparison.Ordinal);
        int finalCount = lightning.IndexOf("GL.Uniform1(at.Count, count);", shadowCheck > 0 ? shadowCheck : 0, StringComparison.Ordinal);
        c.True(applyGround > 0 && zeroCount > applyGround && camYBind > zeroCount && shadowCheck > camYBind && finalCount > shadowCheck,
            "vhCameraY binds for all active vanilla flashes (including cloud-only) and vhGroundFlashCount enables last");
        c.True(lightning.Contains("if (playerSkyExposureFrame != frameCounter)", StringComparison.Ordinal)
                && lightning.Contains("SetSkyGlow(lightningCachedSkyGlowWeight, cachedExposure);", StringComparison.Ordinal),
            "frozen clock (/time stop) still refreshes player cave exposure once per render frame");
        c.True(lightning.Contains("skyGlowModifier.SceneBrightness.Weight = localWeight;", StringComparison.Ordinal)
                && lightning.Contains("skyGlowModifier.FogBrightness.Weight = localWeight;", StringComparison.Ordinal)
                && lightning.Contains("skyGlowModifier.CloudBrightness.Weight = Math.Min(1f, weight * 1.3f);", StringComparison.Ordinal),
            "SetSkyGlow scales scene and fog glow by player sky exposure while keeping cloud glow visible through openings");
    }

    static void Dev91(Check c)
    {
        // Where each ground spot's light comes from: flashes from the cloud base, bolts from mid channel.
        var bolts = new[]
        {
            new StormLightning.BoltFlash(0, 0, 1f, 1),
            new StormLightning.BoltFlash(500, 0, 1f, 0, GroundY: 120),
        };
        var sources = new (double SourceY, bool Bolt)[StormLightning.MaxGroundFlashes];
        StormLightning.GroundFlashSources(2, bolts, 4, 200, _ => 100, sources);
        c.True(sources[0] == (200, false) && sources[1] == (200, false), "a flash's light comes from the cloud base");
        c.True(sources[2] == (150, true), "our bolt's from halfway up its channel, its ground from the weather field");
        c.True(sources[3] == (160, true), "the game's bolt's from halfway up, from the ground it struck");
        StormLightning.GroundFlashSources(0, [new StormLightning.BoltFlash(0, 0, 1f, 1, GroundY: 260)], 1, 200, _ => 0, sources);
        c.True(sources[0].SourceY == 200, "a bolt striking above the cloud base comes from the cloud base");

        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        foreach ((string where, string text) in new[] { ("distant terrain", finish),
                     ("vanilla terrain", VintageHorizonsPatcherText()) })
        {
            c.True(text.Contains("clamp(0.5 + 0.9 * dot(vhFace, normalize(vhToLight)), 0.15, 1.3)", StringComparison.Ordinal),
                $"{where}: surfaces turned toward a flash or bolt light more, away less (dev.91, C)");
            c.True(text.Contains("vhSource.y > 0.5 && vhFlashShadows == 1", StringComparison.Ordinal)
                    && text.Contains("vhBlocked = max(vhBlocked, clamp((vhLand - vhRay) / 8.0, 0.0, 1.0));", StringComparison.Ordinal),
                $"{where}: hills and forests in the land height map hold a bolt's light back (dev.91, B)");
            c.True(text.Contains("if (vhT * length(vhToLight.xz) < 10.0) continue;", StringComparison.Ordinal),
                $"{where}: a pixel does not shadow itself with its own cell's mean top");
        }
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.VanillaShadows.cs"));
        c.True(renderer.Contains("ApplyGroundLightning(s.Program, vanilla: true)", StringComparison.Ordinal)
                && renderer.Contains("terrainOn || vanillaBoltShadows ? shadowHeights.TextureId : fallbackTex", StringComparison.Ordinal),
            "vanilla terrain gets the land height map for a bolt at night too, and keeps it by day");
    }

    static string VintageHorizonsPatcherText() =>
        typeof(VanillaShadowShaderPatcher).GetField("FragmentHelpers",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null) as string ?? "";

    // The shader's flash shape, transcribed: a core and a glow fading through the cloud.
    static double FlashShape(double r2) =>
        Math.Pow(Math.Max(0, 1 - r2), 2)
        + 0.45 / (1 + 0.2 * r2) * (1 - SmoothStep(25, 64, r2));

    static double SmoothStep(double a, double b, double x)
    {
        double t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    static void Dev89(Check c)
    {
        string body = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodprecipitationbody.fsh"));
        c.True(body.Contains("vec3 flashLight(vec3 point, float base)", StringComparison.Ordinal)
                && body.Contains("cloudFlash = flashLight(ray * layer.y, base);", StringComparison.Ordinal)
                && body.Contains("vec3 d = vec3(point.x - f.x, above / 1.4, point.z - f.y) / max(f.z, 1.0);", StringComparison.Ordinal),
            "each flash is a ball of light inside the cloud, not a slab at its base (owner's dev.88 video)");
        c.False(body.Contains("aboveBase", StringComparison.Ordinal), "the upper cloud is no longer dimmed");
        c.True(body.Contains("flashLightAcross(point.xz) * (0.7 * exp(-below / 180.0))", StringComparison.Ordinal),
            "rain under the cloud still catches it by how far across");
        c.Eq(Count(body, "{"), Count(body, "}"), "braces still balance in the cloud pass");

        double atOne = FlashShape(1), atThree = FlashShape(9), atFive = FlashShape(25), atEight = FlashShape(64);
        double centre = FlashShape(0);
        c.True(atOne > 0.3 && atThree / centre > 0.1 && atFive / centre > 0.05 && atEight == 0,
            "brightest at the source, a ninth of it three radii out, a twentieth at five, gone at eight: the whole cloud, fading");
        bool falls = true;
        for (double r = 0; r < 8; r += 0.05) falls &= FlashShape((r + 0.05) * (r + 0.05)) <= FlashShape(r * r) + 1e-12;
        c.True(falls, "always dimmer further from the source");

        float gameBoltShare = StormLightning.GameBoltShare;
        c.True(gameBoltShare is > 0.4f and < 0.8f,
            "the game's thin bolt lights a little less than ours (owner: proportionally off)");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.Lightning.cs"));
        c.True(renderer.Contains("StormLightning.GameBoltLight(bolt.secondsAlive) * StormLightning.GameBoltShare",
                StringComparison.Ordinal),
            "the share applies to the cloud, the ground and the sky alike");
    }

    static void Dev87(Check c)
    {
        // Thunder no longer stretched far past its flash (owner: some claps much longer than the flash).
        var layers = new List<StormLightning.ThunderLayer>();
        float slowest = 2f;
        bool veryNearFar = false;
        for (ulong seed = 1; seed < 2000; seed++)
            foreach (double d in new[] { 800.0, 3000, 11000 })
                foreach (bool bolt in new[] { false, true })
                {
                    StormLightning.ThunderLayers(d, bolt, seed * 0x9E3779B97F4A7C15UL, layers);
                    float clap = StormLightning.ThunderPitch(d, 0.0);
                    foreach (var l in layers)
                    {
                        slowest = Math.Min(slowest, Math.Max(StormLightning.MinThunderPitch, clap * l.Pitch));
                        veryNearFar |= (d > 1500 || !bolt) && l.Sound.EndsWith("verynear.ogg");
                    }
                }
        c.True(slowest >= StormLightning.MinThunderPitch && StormLightning.MinThunderPitch >= 0.7f,
            "no layer plays slower than 0.72, so none lasts more than about 1.4 times its recording");
        c.False(veryNearFar, "the long very-near clap only for a close bolt");
        StormLightning.ThunderLayers(3000, false, 7, layers);
        c.True(layers.All(l => l.Delay <= 1.0), "a second roll follows within a second");

        // The game's own bolts light the area as ours do.
        c.Eq(0f, StormLightning.GameBoltLight(-0.01f), "dark before the game's bolt");
        c.True(StormLightning.GameBoltLight(0.1f) > 0.9f, "bright as it lands");
        c.True(StormLightning.GameBoltLight(0.5f) < StormLightning.GameBoltLight(0.2f), "fading after");
        c.Eq(0f, StormLightning.GameBoltLight(0.71f), "gone when the game ends it");
        var flashes = new StormLightning.Flash[StormLightning.MaxFlashes];
        int n = 0;
        for (int i = 0; i < StormLightning.MaxFlashes; i++)
            n = StormLightning.AddFlash(flashes, n, new StormLightning.Flash(i, 0, 100, 0.1f));
        n = StormLightning.AddFlash(flashes, n, new StormLightning.Flash(99, 0, 200, 1.2f));
        c.True(n == StormLightning.MaxFlashes && flashes.Any(f => f.X == 99), "a bright game bolt takes a dim flash's place");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.Lightning.cs"));
        c.True(renderer.Contains("count = CollectGameBolts(count, lightScale, look);", StringComparison.Ordinal)
                && renderer.Contains("allBolts.AsSpan(0, bolts)", StringComparison.Ordinal)
                && renderer.Contains("allBolts.AsSpan(0, glowBolts)", StringComparison.Ordinal),
            "the game's bolts light the cloud, the ground and the dark scene");
        c.False(renderer.Contains("gameBolts[i]", StringComparison.Ordinal)
                && File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
                    "LodTerrainRenderer.LightningBolts.cs")).Contains("allBolts", StringComparison.Ordinal),
            "but we never draw them again: the game draws its own");

        // A broad glow around each flash's core, in both cloud passes.
        string body = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodprecipitationbody.fsh"));
        const string glow = "0.45 / (1.0 + 0.2 * r2) * (1.0 - smoothstep(25.0, 64.0, r2))";
        c.True(body.Contains(glow, StringComparison.Ordinal)
                && CloudLightningShaderPatcher.Declarations.Contains(glow, StringComparison.Ordinal),
            "the light fades through the whole cloud, in both cloud passes (owner: too isolated, then dev.89)");

        string mod = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "VintageHorizonsModSystem.cs"));
        c.True(mod.Contains("bolt = blocks >= 2f;", StringComparison.Ordinal)
                && renderer.Contains("internal string AddLightningTest(double distance, bool bolt = true)", StringComparison.Ordinal),
            ".dlclouds lightningtest 1 lights the cloud without a bolt");
    }

    static void ThunderVariety(Check c)
    {
        var layers = new List<StormLightning.ThunderLayer>();
        var farFirsts = new HashSet<(string, float)>();
        var nearFirsts = new HashSet<(string, float)>();
        int rolls = 0, claps = 0, loud = 0;
        var seen = new HashSet<string>();
        for (ulong seed = 1; seed < 2000; seed++)
        {
            StormLightning.ThunderLayers(5000, false, seed * 0x9E3779B97F4A7C15UL, layers);
            farFirsts.Add((layers[0].Sound, layers[0].Pitch));
            claps++;
            if (layers.Count > 1) rolls++;
            foreach (var l in layers)
            {
                seen.Add(l.Sound);
                if (l.Volume > 1.15f) loud++;
            }
            StormLightning.ThunderLayers(800, true, seed * 0x9E3779B97F4A7C15UL, layers);
            nearFirsts.Add((layers[0].Sound, layers[0].Pitch));
            foreach (var l in layers) seen.Add(l.Sound);
        }
        c.Eq(4, farFirsts.Count, "four different treatments of distant thunder (owner: repeated claps sounded the same)");
        c.Eq(4, nearFirsts.Count, "and four for a close bolt");
        c.Near(0.45, rolls / (double)claps, 0.04, "nearly half roll on with a second, quieter rumble");
        c.Eq(0, loud, "no layer louder than the clap allows");
        foreach (string sound in seen)
            c.True(File.Exists(Path.Combine(GameAssemblies.GamePath, "assets", "survival", sound)), "the game has " + sound);
        StormLightning.ThunderLayers(5000, false, 42, layers);
        var again = new List<StormLightning.ThunderLayer>();
        StormLightning.ThunderLayers(5000, false, 42, again);
        c.True(layers.SequenceEqual(again), "the same strike always sounds the same, for every player");
        c.True(layers.All(l => l.Delay >= 0 && l.Delay <= 1.6), "a second roll comes within 1.6 s");
    }

    static void SkyGlow(Check c)
    {
        StormLightning.Flash[] at(double d) => [new StormLightning.Flash(d, 0, 150, 1f)];
        float g1 = StormLightning.SkyGlow(at(1000), [], 0, 0);
        float g3 = StormLightning.SkyGlow(at(3000), [], 0, 0);
        float g6 = StormLightning.SkyGlow(at(6000), [], 0, 0);
        c.True(g1 > g3 && g3 > g6 && g6 > 0.1f, "a flash lights the scene less the further away, still a little at 6 km");
        c.True(StormLightning.SkyGlow([], [new StormLightning.BoltFlash(1000, 0, 1f, 1)], 0, 0) > g1,
            "a bolt more than a flash in the cloud");
        c.Eq(0f, StormLightning.SkyGlowWeight(5f, 1f, 1f), "none by day");
        c.True(StormLightning.SkyGlowWeight(g1, 1f, 0f) > 0.05f, "a nearby flash lifts the dark scene");
        c.True(StormLightning.SkyGlowWeight(100f, 3f, 0f) <= 0.35f, "never more than a faint lift, however many flashes");
        c.Eq(0f, StormLightning.SkyGlowWeight(g1, 0f, 0f), "Sky glow 0 is off");
        c.False(LodSteadyFogColour.IsLocal(LodTerrainRenderer.SkyGlowModifierName),
            "distant terrain and the seam fog take the glow too, as they take the night");
        CloudLook look = (CloudLook.Default with { SkyGlow = 7f }).Normalize();
        c.True(look.SkyGlow == 3f && CloudLook.Default.LightningLook.SkyGlow == 1.5f, "Sky glow 0-3, 150% by default (owner)");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>("{}")!;
        c.Eq(1.5f, legacy.LightningSkyGlow, "configs without it get the default");
    }

    static void Dev88(Check c)
    {
        CloudLook d = CloudLook.Default;
        c.True(d.Lightning && d.LightningRate == 1f && d.LightningBrightness == 1.5f && d.LightningSize == 1.75f && d.GroundGlowArea == 3f && d.BoltGlowArea == 8f
                && d.LightningBolts == 0.35f && d.GroundGlow == 3f && d.ThunderVolume == 1f && d.SkyGlow == 1.5f,
            "the defaults are the owner's settings of 2026-11-23");
        var look = StormLightning.Look.Default;
        c.True(look.Brightness == 1.5f && look.Size == 1.75f && look.GroundGlow == 3f && look.SkyGlow == 1.5f && look.GroundArea == 3f && look.BoltArea == 8f,
            "the renderer starts from the same defaults before the config arrives");
        var flashes = new[] { new StormLightning.Flash(0, 0, 150, 1f) };
        var bolts = new[] { new StormLightning.BoltFlash(500, 0, 1f, 1) };
        var spots = new (double X, double Z, float Radius, float Light)[StormLightning.MaxGroundFlashes];
        StormLightning.GroundFlashes(flashes, bolts, 1f, 1f, spots, 1f);
        float flashRadius = spots[0].Radius, boltRadius = spots[1].Radius, flashLight = spots[0].Light;
        StormLightning.GroundFlashes(flashes, bolts, 1f, 1f, spots, 2f);
        c.True(spots[0].Radius == 2 * flashRadius && spots[1].Radius == boltRadius && spots[0].Light == flashLight,
            "Flash glow area widens the glow under cloud flashes only, without changing its brightness");
        StormLightning.GroundFlashes(flashes, bolts, 1f, 1f, spots, 1f, 10f);
        c.True(spots[0].Radius == flashRadius && spots[1].Radius == 10 * boltRadius,
            "Bolt glow area widens it under bolts only (dev.90; owner: bolts at 1000%, not the cloud flashes)");
        c.True((d with { BoltGlowArea = 20f }).Normalize().BoltGlowArea == 10f && d.LightningLook.BoltArea == 8f
                && (d with { BoltGlowArea = 5f }).WithLightningDefaults().BoltGlowArea == 8f,
            "Bolt glow area 25-1000%, 100% by default, reset with Lightning's Defaults");
        var legacyBolt = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>("{}")!;
        c.Eq(8f, legacyBolt.LightningBoltGlowArea, "configs without it get the default");
        c.True(VintageHorizonsConfigLayout.DialRowsY + 28 + 18 + 8 * VintageHorizonsConfigDialog.LightningDialRowHeight + 30
                <= VintageHorizonsConfigLayout.VersionY,
            "the Lightning page's nine dials end above the version line");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.VanillaShadows.cs"));
        c.True(renderer.Contains("ApplyGroundLightning(s.Program, vanilla: true)", StringComparison.Ordinal),
            "vanilla terrain gets the glow's spots with its other frame values, whatever its shadows do");
        c.True((d with { GroundGlowArea = 20f }).Normalize().GroundGlowArea == 10f
                && (d with { GroundGlowArea = 9f }).Normalize().GroundGlowArea == 9f && d.LightningLook.GroundArea == 3f,
            "Glow area 25-1000% (dev.89: the owner had 400% at the top), 100% by default, handed to the renderer");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>("{}")!;
        c.Eq(3f, legacy.LightningGroundGlowArea, "configs without it get the default");
        c.True(VintageHorizonsConfigLayout.DialRowsY + 28 + 18 + 7 * VintageHorizonsConfigDialog.LightningDialRowHeight + 30
                <= VintageHorizonsConfigLayout.VersionY,
            "the Lightning page's eight dials end above the version line");
    }

    static void Thunder(Check c)
    {
        c.Near(3.0, StormLightning.ThunderDelay(1029), 0.01, "thunder from a kilometre arrives about three seconds late");
        c.Near(0.9 * Math.Exp(-1000 / 4000.0), StormLightning.ThunderVolume(1000, false, 1f), 1e-5, "a flash at 1 km rumbles at about 0.7");
        c.True(StormLightning.ThunderVolume(4000, false, 1f) < 0.4f && StormLightning.ThunderVolume(9000, false, 1f) < 0.12f,
            "a third of that at 4 km, a tenth at 9 km");
        float near = StormLightning.ThunderVolume(800, false, 1f);
        bool falls = true;
        for (int d = 800; d < 12000; d += 200)
            falls &= StormLightning.ThunderVolume(d + 200, false, 1f) <= StormLightning.ThunderVolume(d, false, 1f);
        c.True(falls, "always quieter further away (owner: it should scale with distance)");
        c.True(StormLightning.ThunderVolume(2000, true, 1f) > StormLightning.ThunderVolume(2000, false, 1f),
            "a bolt is louder than a flash in the cloud");
        c.Eq(0f, StormLightning.ThunderVolume(2000, true, 0f), "Thunder volume 0 is silent");
        c.Eq(0f, StormLightning.ThunderVolume(13000, true, 2f), "nothing beyond twelve kilometres");
        c.True(StormLightning.ThunderVolume(0, true, 2f) <= 1f, "never past full volume");
        c.True(StormLightning.ThunderPitch(9000, 0.5) < StormLightning.ThunderPitch(1000, 0.5), "deeper far away");
        c.True(StormLightning.ThunderSound(1000, true).EndsWith("lightning-near.ogg")
                && StormLightning.ThunderSound(1000, false).EndsWith("lightning-distant.ogg")
                && StormLightning.ThunderSound(4000, true).EndsWith("lightning-distant.ogg"),
            "the game's near crack for a close bolt, its distant rumble otherwise");
        foreach (string sound in new[] { StormLightning.ThunderSound(1000, true), StormLightning.ThunderSound(4000, false) })
            // The survival folder's files load in the "game" domain, as the game's own thunder asks for them.
            c.True(File.Exists(Path.Combine(GameAssemblies.GamePath, "assets", "survival", sound))
                    || File.Exists(Path.Combine(GameAssemblies.GamePath, "assets", "game", sound)),
                "the game has " + sound);
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.Lightning.cs"));
        c.True(renderer.Contains("if (!storm.Held) QueueThunder(placed, now);", StringComparison.Ordinal),
            "near storms keep the game's own thunder");
        c.True(renderer.Contains("EnumSoundType.Weather", StringComparison.Ordinal),
            "thunder plays as weather, under the game's weather volume");
    }

    static void GroundGlow(Check c)
    {
        var flashes = new[] { new StormLightning.Flash(100, 200, 150, 0.8f) };
        var bolts = new[] { new StormLightning.BoltFlash(300, 400, 0.9f, 1) };
        var spots = new (double X, double Z, float Radius, float Light)[StormLightning.MaxGroundFlashes];
        int n = StormLightning.GroundFlashes(flashes, bolts, 1f, 1f, spots);
        c.Eq(2, n, "a spot under each flash and each bolt");
        c.True(spots[0].Radius > 150 && spots[0].Light < 0.8f, "under a flash a wider, softer spread");
        c.True(spots[1].X == 300 && spots[1].Light > 0.9f, "under a bolt a brighter pool");
        c.Eq(0, StormLightning.GroundFlashes(flashes, bolts, 0f, 1f, spots), "Ground glow 0 lights nothing");
        c.Eq(StormLightning.MaxGroundFlashes, StormLightning.MaxFlashes + 2 * StormLightning.MaxBolts,
            "room for every flash, our bolts and the game's");

        string assets = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes");
        string inputs = File.ReadAllText(Path.Combine(assets, "lodfragmentinputs.fsh"));
        string finish = File.ReadAllText(Path.Combine(assets, "lodsurfacefinish.fsh"));
        c.True(inputs.Contains($"uniform vec4 vhGroundFlashes[{StormLightning.MaxGroundFlashes}];", StringComparison.Ordinal),
            "the terrain shader holds every lit spot");
        int lit = finish.IndexOf("terraColor.rgb *= shade * light;", StringComparison.Ordinal);
        int glow = finish.IndexOf("terraColor.rgb += albedo * vhGroundFlashColour", StringComparison.Ordinal);
        int fog = finish.IndexOf("terraColor = applyFog(terraColor, groundFog);", StringComparison.Ordinal);
        c.True(lit > 0 && glow > lit && fog > glow, "the glow comes after the ground's own light and before fog and haze");
        c.Eq(Count(finish, "{"), Count(finish, "}"), "braces still balance in the terrain finish");
        string weatherGround = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.WeatherGround.cs"));
        c.True(weatherGround.Contains("ApplyGroundLightning(prog);", StringComparison.Ordinal),
            "every terrain program gets the glow with its frame values");

        CloudLook look = (CloudLook.Default with { GroundGlow = 9f, ThunderVolume = -1f }).Normalize();
        c.True(look.GroundGlow == 6f && look.ThunderVolume == 0f,
            "Ground glow 0-6 (dev.88: the owner set it at 300%, the old top), Thunder volume 0-2");
        c.True(CloudLook.Default.LightningLook.GroundGlow == 3f && CloudLook.Default.LightningLook.Thunder == 1f,
            "ground glow 300% and thunder 100% by default (owner's settings), handed to the renderer");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>("{}")!;
        c.True(legacy.LightningGroundGlow == 3f && legacy.ThunderVolume == 1f, "configs without them get the defaults");
        CloudLook reset = (CloudLook.Default with { GroundGlow = 2f, ThunderVolume = 0.3f, GroundGlowArea = 3f })
            .WithLightningDefaults();
        c.True(reset.GroundGlow == 3f && reset.ThunderVolume == 1f && reset.GroundGlowArea == 3f,
            "Lightning's Defaults resets them");
    }

    static void Placement(Check c)
    {
        // Rain over only the western quarter of a 512-block region.
        Func<double, double, float, bool> westOnly = (x, _, _) => x < 128;
        int single = 0, placed = 0, outside = 0, tried = 0;
        for (long slot = 0; slot < 20000; slot++)
        {
            if (!StormLightning.TryStroke(5, 0, 0, slot, 512, 1f, 1f, out var stroke)) continue;
            tried++;
            if (westOnly(stroke.X, stroke.Z, 0f)) single++;
            var moved = stroke;
            if (!StormLightning.Place(ref moved, 0, 0, 512, 0f, westOnly)) continue;
            placed++;
            if (moved.X >= 128 || moved.X < 0 || moved.Z < 0 || moved.Z >= 512) outside++;
        }
        c.Eq(0, outside, "a placed stroke lands where it rains, inside its region");
        c.Near(1 - Math.Pow(0.75, StormLightning.PlacementTries), placed / (double)tried, 0.02,
            "trying four spots finds a storm covering a quarter of its region about two times in three (dev.84)");
        c.True(placed > 2.5 * single, "far more strokes land than with the one spot of dev.83");
    }

    static void Bolts(Check c)
    {
        var held = new StormLightning.Storm(0, 0, 1f, 0f, Held: true);
        var far = held with { Held = false };
        int heldBolts = 0, allBolts = 0, noBolts = 0, strokes = 0;
        for (long slot = 0; slot < 5000; slot++)
        {
            if (StormLightning.TryStroke(9, held, slot, 512, 1f, 1f, out var h) && h.Bolt) heldBolts++;
            if (StormLightning.TryStroke(9, far, slot, 512, 1f, 1f, out var a)) { strokes++; if (a.Bolt) allBolts++; }
            if (StormLightning.TryStroke(9, far, slot, 512, 1f, 0f, out var n) && n.Bolt) noBolts++;
        }
        c.Eq(0, heldBolts, "no bolts of ours where the game throws its own");
        c.Eq(strokes, allBolts, "Ground bolts at 100% ends every distant stroke in a bolt");
        c.Eq(0, noBolts, "at 0% none");

        long first = 0;
        while (!StormLightning.TryStroke(9, far, first, 512, 1f, 1f, out _)) first++;
        StormLightning.TryStroke(9, far, first, 512, 1f, 1f, out var stroke);
        double fall = stroke.Start + (stroke.Pulses - 1) * stroke.Gap;
        c.Eq(0f, StormLightning.BoltLight(stroke, fall - 0.01), "no bolt before the last pulse");
        c.True(StormLightning.BoltLight(stroke, fall + 0.025) > 0.5f, "the bolt falls with the last pulse");
        c.Eq(0f, StormLightning.BoltLight(stroke, fall + StormLightning.BoltSeconds + 0.01), "and is gone after its return strokes");
        c.True(fall + StormLightning.BoltSeconds - stroke.Start <= StormLightning.LongestStrokeSeconds,
            "a bolt ends inside the stroke's look-back window");
        c.Eq(0f, StormLightning.BoltLight(stroke with { Bolt = false }, fall + 0.025), "a stroke without a bolt has none");

        // dev.96: the cloud the bolt hangs from stays lit while the bolt shows, and goes with it.
        int last = stroke.Pulses - 1;
        double pulseEnd = fall + StormLightning.PulseSeconds(stroke, last);
        bool litThroughout = true;
        for (double t = fall + 0.02; t < fall + StormLightning.BoltSeconds - 0.02; t += 0.01)
            if (StormLightning.BoltLight(stroke, t) > 0f && StormLightning.CloudLight(stroke, t, last) <= 0f)
                litThroughout = false;
        c.True(litThroughout, "the cloud stays lit for as long as its bolt shows");
        c.True(StormLightning.CloudLight(stroke, pulseEnd + 0.05, last) > 0.1f * stroke.Strength,
            "and well past the end of the last pulse");
        c.Eq(0f, StormLightning.CloudLight(stroke, fall + StormLightning.BoltSeconds + 0.01, last),
            "dark once the bolt is gone");
        c.Eq(0f, StormLightning.CloudLight(stroke with { Bolt = false }, pulseEnd + 0.05, last),
            "a stroke without a bolt still goes dark with its last pulse");
        c.True(Enumerable.Range(0, 40).All(i => StormLightning.CloudLight(stroke, fall + i * 0.01, last)
            <= stroke.Strength + 1e-5f), "never brighter than a pulse at its peak");
        c.Eq(StormLightning.PulseLight(stroke, stroke.Start + 0.02, 0), StormLightning.CloudLight(stroke, stroke.Start + 0.02, 0),
            "earlier pulses are unchanged");

        // dev.97: the bolt leaves the cloud from its brightest part, a hot core over the bolt's top.
        var lit = new StormLightning.Flash[StormLightning.MaxFlashes];
        var litBolts = new StormLightning.BoltFlash[StormLightning.MaxBolts];
        var bolting = new StormLightning.Stroke(10, 0, 0, 1, 0, 4, 0.05f, 50, 100, 1f, 7, Bolt: true);
        double dropped = bolting.Start + 3 * bolting.Gap + 0.1;
        int litCount = StormLightning.Collect([], [bolting], dropped, 1, 512, StormLightning.Look.Default, 1f,
            (_, _, _) => false, lit, litBolts, out int litBoltCount);
        (double topX, double topZ) = StormLightning.BoltAt(bolting);
        var cores = lit.Take(litCount).Where(f => f.Core > 0f).ToList();
        c.True(litBoltCount == 1 && cores.Count == 1 && cores[0].X == topX && cores[0].Z == topZ,
            "only the flash the bolt hangs from carries the hot core, right over the bolt's top");
        litCount = StormLightning.Collect([], [bolting with { Bolt = false }], dropped - 0.08, 1, 512,
            StormLightning.Look.Default, 1f, (_, _, _) => false, lit, litBolts, out _);
        c.True(litCount > 0 && lit.Take(litCount).All(f => f.Core == 0f), "a stroke without a bolt has no core");
        string cloudBody = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
            "dodenslandscapes", "shaderincludes", "lodprecipitationbody.fsh"));
        c.True(cloudBody.Contains($"uniform float vhFlashCore[{StormLightning.MaxFlashes}];", StringComparison.Ordinal)
                && cloudBody.Contains("vec3 e = vec3(point.x - f.x, overTop, point.z - f.y) / max(f.z * vhBoltCoreRadius, 1.0);",
                    StringComparison.Ordinal)
                && cloudBody.Contains("float overTop = point.y + cameraY - base;", StringComparison.Ordinal)
                && cloudBody.Contains("(min(lit, 2.0) + min(core * vhBoltCoreBright, 2.0))", StringComparison.Ordinal),
            "the cloud pass adds a bright ball of light where the bolt enters the cloud, past the glow's cap (owner)");
        string lightningSource = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.Lightning.cs"));
        c.True(lightningSource.Contains("GL.Uniform1(at.Core, count, orderedFlashCores);", StringComparison.Ordinal),
            "and is given which flashes carry it");

        // dev.98 (owner's 18:53 shot: the bolt's top sat above the brightest band): the ball sits on each
        // cloud tile's own underside, and the bolt goes into the cloud there instead of showing through it.
        string boltFragment = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
            "dodenslandscapes", "shaders", "lodlightningbolt.fsh"));
        c.True(boltFragment.Contains("depth += cloud.r * dt * inside / cloudTileBlocks;", StringComparison.Ordinal)
                && boltFragment.Contains("float base = cloudLevel + cloud.b * cloudTileBlocks;", StringComparison.Ordinal)
                && boltFragment.Contains("float shown = exp(-cloudDepthTo(boltPosition));", StringComparison.Ordinal)
                && boltFragment.Contains("* air * shown)", StringComparison.Ordinal)
                && Count(boltFragment, "{") == Count(boltFragment, "}"),
            "cloud between the camera and the bolt hides it as the cloud pass makes that cloud opaque (owner's 18:58 shot)");
        string boltRenderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.LightningBolts.cs"));
        string volume = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.PrecipitationVolume.cs"));
        c.True(volume.Contains("RememberBoltCloudFrame(frame, camera);", StringComparison.Ordinal)
                && boltRenderer.Contains("p.BindTexture2D(\"cloudMap\", cloudFrame.TextureId, 1);", StringComparison.Ordinal)
                && boltRenderer.Contains("p.Uniform(\"cloudHides\", clouds ? 1 : 0);", StringComparison.Ordinal)
                && boltRenderer.Contains("GL.BindTexture(TextureTarget.Texture2D, unit1Texture);", StringComparison.Ordinal),
            "the bolt reads the cloud map our cloud pass drew this frame, and gives unit 1 back");
        // dev.99 (owner's 19:30-19:32 shots from above the clouds): the seam fog, laid over the scene after
        // the clouds, is hidden by the cloud between the camera and its box, measured the same way.
        string fogFragment = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
            "dodenslandscapes", "shaders", "lodsilhouettefogvolume.fsh"));
        string fogRenderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.SilhouetteFog.cs"));
        c.True(fogFragment.Contains("depth += cloud.r * dt * inside / cloudTileBlocks;", StringComparison.Ordinal)
                && fogFragment.Contains("if (cloudHides != 0) outFog *= exp(-vhCloudDepthBefore(rayDirection, max(0.0, marchStart)));",
                    StringComparison.Ordinal)
                && fogRenderer.Contains("p.BindTexture2D(\"cloudMap\", fogCloudFrame.TextureId, 4);", StringComparison.Ordinal)
                && fogRenderer.Contains("p.Uniform(\"cloudHides\", fogClouds ? 1 : 0);", StringComparison.Ordinal)
                && Count(fogFragment, "{") == Count(fogFragment, "}"),
            "cloud in front of the seam fog hides it, as the cloud pass measures that cloud");
        c.Eq((105.0, 196.0), StormLightning.GameBoltTop(100, 200, new Vec3d(5, 90, -4)),
            "the game's bolt is lit over the top of its own line");
        c.Eq((100.0, 200.0), StormLightning.GameBoltTop(100, 200, null), "or over where it strikes");
        c.True(lightningSource.Contains("new StormLightning.Flash(topX, topZ, 150f * size, 1.2f * light * lightScale, Core: 1f)",
                StringComparison.Ordinal),
            "and carries the bright ball too (owner)");

        var path = new List<StormLightning.BoltSegment>();
        StormLightning.BoltPath(stroke.Seed, 1000, 2000, 192, 110, path);
        var again = new List<StormLightning.BoltSegment>();
        StormLightning.BoltPath(stroke.Seed, 1000, 2000, 192, 110, again);
        c.True(path.SequenceEqual(again), "the same seed draws the same bolt");
        var trunk = path.Where(s => s.Width == 1f).ToList();
        c.True(trunk.Count >= 8 && Math.Abs(trunk[0].Y0 - 192) < 1e-9 && Math.Abs(trunk[^1].Y1 - 110) < 1e-6,
            "the main channel runs from the cloud base to the ground");
        c.True(trunk.Zip(trunk.Skip(1)).All(p => p.First.X1 == p.Second.X0 && p.First.Y1 == p.Second.Y0),
            "the main channel is one unbroken line");
        c.True(path.All(s => Math.Min(s.Y0, s.Y1) >= 110 - 1e-6), "nothing goes below the ground");
        c.True(path.All(s => Math.Abs(s.X1 - 1000) < 120 && Math.Abs(s.Z1 - 2000) < 120), "it stays near its line");
        c.True(path.Count > trunk.Count, "and has a branch or two, thinner and dimmer");
        StormLightning.BoltPath(stroke.Seed, 0, 0, 100, 96, path);
        c.Eq(0, path.Count, "no bolt where the ground reaches the cloud");

        var flashes = new StormLightning.Flash[StormLightning.MaxFlashes];
        var bolts = new StormLightning.BoltFlash[StormLightning.MaxBolts];
        var tests = Enumerable.Range(0, 10).Select(i => new StormLightning.Stroke(10, i * 50, 0, 1, 0, 1, 0.1f, 50, 100, 1f,
            (ulong)i, Bolt: true)).ToList();
        StormLightning.Collect([], tests, 10.03, 1, 512, StormLightning.Look.Default, 1f, (_, _, _) => false,
            flashes, bolts, out int boltCount);
        c.Eq(StormLightning.MaxBolts, boltCount, "at most four bolts at once; test strokes always bolt");
    }

    static void OwnCloudPass(Check c)
    {
        string assets = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes");
        string body = File.ReadAllText(Path.Combine(assets, "shaderincludes", "lodprecipitationbody.fsh"));
        c.True(body.Contains($"uniform vec4 vhFlashes[{StormLightning.MaxFlashes}];", StringComparison.Ordinal)
                && body.Contains("vec3 flashLight(vec3 point, float base)", StringComparison.Ordinal),
            "our cloud pass declares the flashes and lights them per sample");
        c.Eq(2, Count(body, "+ cloudFlash"), "both cloud composites take the flash, clouds-only and with rain");
        c.True(body.Contains("composite(result, colourSum / extinction + rainFlash,", StringComparison.Ordinal),
            "rain under a flash catches it");
        c.Eq(Count(body, "{"), Count(body, "}"), "braces still balance in the cloud pass");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.PrecipitationVolume.cs"));
        c.True(renderer.Contains("shader.Uniform(\"cloudLevel\", frame.CloudLevel);\n            ApplyOrderedLightning(shader, camera);",
                StringComparison.Ordinal)
            || renderer.Contains("shader.Uniform(\"cloudLevel\", frame.CloudLevel);\r\n            ApplyOrderedLightning(shader, camera);",
                StringComparison.Ordinal),
            "the flashes are set on the cloud pass's program right after it is put in use");
        foreach (string file in new[] { "lodlightningbolt.vsh", "lodlightningbolt.fsh" })
        {
            string source = File.ReadAllText(Path.Combine(assets, "shaders", file));
            c.True(source.StartsWith("#version 330 core", StringComparison.Ordinal) && Count(source, "{") == Count(source, "}"),
                file + " is a whole GLSL 330 shader");
        }
    }

    static void ShaderRewrite(Check c)
    {
        string path = Path.Combine(GameAssemblies.GamePath, "assets", "game", "shaders", "cloudmap.fsh");
        if (!File.Exists(path))
        {
            c.True(false, "the game's cloudmap.fsh is present to check the rewrite against: " + path);
            return;
        }
        string game = File.ReadAllText(path);
        c.True(CloudLightningShaderPatcher.TryPatch(game, out string patched, out string reason),
            "the game's cloud colour pass takes the flashes" + (reason.Length > 0 ? ": " + reason : ""));
        c.False(CloudLightningShaderPatcher.TryPatch(patched, out _, out _), "a changed source is never changed twice");

        int main = patched.IndexOf("void main()", StringComparison.Ordinal);
        int declared = patched.IndexOf("uniform int vhFlashCount;", StringComparison.Ordinal);
        int function = patched.IndexOf("vec3 vhFlashLight(vec3 tile)", StringComparison.Ordinal);
        int anchor = patched.IndexOf(CloudLightningShaderPatcher.LightAnchor, StringComparison.Ordinal);
        int applied = patched.IndexOf("colour.rgb += vhFlashLight(tilePosition);", StringComparison.Ordinal);
        int tile = patched.IndexOf("vec3 tilePosition", main, StringComparison.Ordinal);
        c.True(declared >= 0 && function > declared && main > function,
            "the uniforms and the light function come before main");
        c.True(tile > main && anchor > tile && applied > anchor
                && patched.IndexOf("\n", anchor, StringComparison.Ordinal) < applied,
            "the light is added inside main, on the line after the game's last colour work, after tilePosition exists");
        c.Eq(1, Count(patched, "vhFlashLight(tilePosition)"), "the light is added once");
        c.Eq(1, Count(patched, CloudLightningShaderPatcher.LightAnchor), "the anchor line is kept, once");
        c.Eq(Count(patched, "{"), Count(patched, "}"), "braces still balance");
        c.Eq(Count(patched, "("), Count(patched, ")"), "parentheses still balance");
        c.True(patched.Contains($"uniform vec4 vhFlashes[{StormLightning.MaxFlashes}];", StringComparison.Ordinal),
            "the array holds as many flashes as the renderer sends");
        c.True(CloudLightningShaderPatcher.TryPatch(game, out string lightning, out _, includeRainLift: false),
            "the game source can also compile with just lightning");
        c.Eq(game, lightning.Replace(CloudLightningShaderPatcher.Declarations, "")
                .Replace(CloudLightningShaderPatcher.Application, ""),
            "the lightning-only rewrite consists of two insertions");
        const string gate = "uniform int vhRainLiftReady;";
        c.True(patched.All(ch => ch <= 127) && Count(patched, gate) == 1 && patched.IndexOf(gate, StringComparison.Ordinal) < main,
            "the cloudmap rewrite is ASCII and declares the lift gate once, above main");
        c.True(patched.Contains(CloudLightningShaderPatcher.BrightnessAnchor + CloudLightningShaderPatcher.ReadVisibleBrightness,
                StringComparison.Ordinal) && patched.Contains("(0.1 + vhVisibleB * 0.7)", StringComparison.Ordinal),
            "cloud colour uses visible brightness and reads the spare input channel after the readiness gate");
        c.True(patched.Contains(CloudLightningShaderPatcher.PreFogAnchor + CloudLightningShaderPatcher.CapturePreFog,
                StringComparison.Ordinal) && Count(patched, "tile.g = vhPackRainLift(vhDeltaRGB, vhRainFrac);") == 1,
            "the map packs the pre-fog ambient delta and rain fraction exactly once");
        string missingGreen = game.Replace(CloudLightningShaderPatcher.TileGreenAnchor, "tile.g = 0.;");
        c.True(CloudLightningShaderPatcher.TryPatch(missingGreen, out string fallback, out _),
            "a missing rain-lift anchor still allows lightning");
        c.Eq(lightning.Replace(CloudLightningShaderPatcher.TileGreenAnchor, "tile.g = 0.;"), fallback,
            "missing rain-lift anchors select the exact lightning-only fallback");
        c.False(CloudLightningShaderPatcher.TryPatch(fallback, out string repeated, out _), "fallback rewriting is idempotent");
        c.Eq(fallback, repeated, "an already rewritten fallback stays byte-for-byte unchanged");
        string missingLightning = game.Replace(CloudLightningShaderPatcher.LightAnchor, "");
        c.True(CloudLightningShaderPatcher.TryPatch(missingLightning, out string lift, out _)
                && lift.Contains(gate, StringComparison.Ordinal) && !lift.Contains("vhFlashCount", StringComparison.Ordinal),
            "rain lift can still operate if only the lightning anchor is unavailable");
        c.False(CloudLightningShaderPatcher.TryPatch(missingLightning, out _, out _, includeRainLift: false),
            "a missing lightning anchor leaves the lightning-only attempt unchanged");
        VolumetricRewrite(c, Path.GetDirectoryName(path)!, game, patched);
        PackRainLift(c);
    }

    static void VolumetricRewrite(Check c, string shaderDirectory, string cloudmap, string patchedCloudmap)
    {
        string vanilla = File.ReadAllText(Path.Combine(shaderDirectory, "cloudvolumetric.fsh"));
        c.True(CloudLightningShaderPatcher.TryPatchVolumetric(vanilla, out string patched, out string reason),
            "the installed game's volumetric shader takes the top light correction " + reason);
        const string gate = "vhRainLiftPublished != 0 && map.g > 0.0";
        int apply = patched.IndexOf("col.rgb += topLight * vhUnpackRainLift(map.g).rgb;", StringComparison.Ordinal);
        int blend = patched.IndexOf(CloudLightningShaderPatcher.VolumetricBlend, StringComparison.Ordinal);
        c.True(patched.All(ch => ch <= 127) && Count(patched, "uniform int vhRainLiftPublished;") == 1
            && apply > patched.IndexOf(gate, StringComparison.Ordinal) && apply < blend,
            "the published payload changes only RGB before the original blend");
        c.True(patched.Contains("abs(d.y) < 1e-5", StringComparison.Ordinal)
            && Count(patched, "OITreveal[i] *= 1.0 - col.a * v * b;") == 1,
            "horizontal shade calculation is guarded and native revealage is preserved");
        c.False(CloudLightningShaderPatcher.TryPatchVolumetric(patched, out string repeated, out _),
            "a changed volumetric source is never patched twice");
        c.Eq(patched, repeated, "a repeated rewrite leaves the patched source intact");

        using var patcher = new CloudLightningShaderPatcher();
        var onLoad = AccessTools.Method(patcher.GetType(), "OnLoad");
        var map = new ShaderProgram { PassName = CloudLightningShaderPatcher.PassName, FragmentShader = new() };
        var volume = new ShaderProgram { PassName = CloudLightningShaderPatcher.VolumetricPassName, FragmentShader = new() };
        void Load(ShaderProgram program, string source)
        {
            program.FragmentShader.Code = source;
            onLoad.Invoke(patcher, [program]);
        }
        string unknownVolume = vanilla.Replace(CloudLightningShaderPatcher.VolumetricBlend, "k += col * v;");
        Load(volume, unknownVolume);
        Load(map, cloudmap);
        c.Eq(unknownVolume, volume.FragmentShader.Code, "a missing volume anchor leaves vanilla volume intact");
        c.Eq(patchedCloudmap, map.FragmentShader.Code, "volume fallback preserves cloudmap lightning and rain lift");
        string unknownMap = cloudmap.Replace(CloudLightningShaderPatcher.TileGreenAnchor, "tile.g = 0.;")
            .Replace(CloudLightningShaderPatcher.LightAnchor, "");
        Load(map, unknownMap);
        Load(volume, vanilla);
        c.Eq(unknownMap, map.FragmentShader.Code, "unsupported cloudmap stays on its own fallback");
        c.Eq(patched, volume.FragmentShader.Code, "volume recompiles independently when its source recovers");
        onLoad.Invoke(patcher, [volume]);
        c.Eq(patched, volume.FragmentShader.Code, "reloading an already patched source leaves one volume correction");
        Load(map, cloudmap);
        c.Eq(patchedCloudmap, map.FragmentShader.Code, "a fresh cloudmap reload restores its own corrections");
    }

    static void PackRainLift(Check c)
    {
        // Check the shared exponent, rain fraction, reserved zero and float carrier across its range.
        // The OpenGL harness checks the actual GLSL producer and consumer together.
        foreach (int e in Enumerable.Range(-12, 16))
        foreach (uint rainBits in new uint[] { 0, 1, 23, 31, 61, 62 })
        {
            float scale = MathF.Pow(2, e);
            uint r = 127, g = 69, b = 1;
            uint payload = (rainBits << 25) | ((uint)(e + 12) << 21) | (b << 14) | (g << 7) | r;
            float encoded = BitConverter.UInt32BitsToSingle(payload + 0x00800000);
            c.True(float.IsNormal(encoded) && encoded > 0f, "pack carriers stay positive, finite and normal");
            uint decoded = BitConverter.SingleToUInt32Bits(encoded) - 0x00800000;
            c.Eq(e, (int)((decoded >> 21) & 15u) - 12, "the shared exponent round-trips");
            c.Eq(rainBits, decoded >> 25, "the rain-lift fraction round-trips");
            c.Eq((r, g, b), (decoded & 127u, (decoded >> 7) & 127u, (decoded >> 14) & 127u), "all three mantissas round-trip");
            float step = scale / 127f;
            float input = 0.543f * scale;
            c.Near(input, ((decoded >> 7) & 127u) * step, step / 2,
                "a color channel round-trips within half a mantissa step");
        }
        uint maxPayload = (62u << 25) | (15u << 21) | (127u << 14) | (127u << 7) | 127u;
        c.True(BitConverter.UInt32BitsToSingle(0x00800001) > 0f && float.IsNormal(BitConverter.UInt32BitsToSingle(maxPayload + 0x00800000)),
            "the full usable packed range is separate from exact zero and strictly below Inf/NaN");
    }

    static int Count(string s, string part)
    {
        int n = 0;
        for (int i = s.IndexOf(part, StringComparison.Ordinal); i >= 0; i = s.IndexOf(part, i + part.Length, StringComparison.Ordinal))
            n++;
        return n;
    }

    static WeatherEventConfig[] GameEvents() =>
    [
        // weatherevents/*.json, in the game's load order.
        new WeatherEventConfig
        {
            Code = "heavythunder", Weight = 1, WeightFunction = EnumChanceFunction.TestRainTemp, MinTemp = 12, MinRain = 0.3f,
            Lightning = new LightningConfig { MinTemperature = 12, LightningRate = 1 }
        },
        new WeatherEventConfig { Code = "largehail", Weight = 0.2f, WeightFunction = EnumChanceFunction.TestRainTemp, MinTemp = 18, MinRain = 0.3f },
        new WeatherEventConfig
        {
            Code = "lightthunder", Weight = 1, WeightFunction = EnumChanceFunction.TestRainTemp, MinTemp = 12, MinRain = 0.2f,
            Lightning = new LightningConfig { MinTemperature = 12, LightningRate = 0.5f }
        },
        new WeatherEventConfig { Code = "noevent", Weight = 5 },
        new WeatherEventConfig { Code = "smallhail", Weight = 0.2f },
    ];

    static void EventDraw(Check c)
    {
        WeatherEventConfig[] events = GameEvents();
        int coldThunder = 0, warmHeavy = 0, warmLight = 0;
        const int draws = 20000;
        for (int i = 0; i < draws; i++)
        {
            double draw = (i + 0.5) / draws;
            if (StormLightning.FarEvent(events, 0.9f, 5f, draw).RatePerTick > 0f) coldThunder++;
            (float rate, float min) = StormLightning.FarEvent(events, 0.9f, 25f, draw);
            if (rate == 0.01f && min == 12f) warmHeavy++;
            if (rate == 0.005f && min == 12f) warmLight++;
        }
        c.Eq(0, coldThunder, "below the game's 12 degrees no thunderstorm is ever drawn");
        // Weights at rain 0.9 and 25 degrees: heavy 0.6, large hail 0.2 * 0.6, light 0.7, none 5, small hail 0.2.
        double sum = 0.6 + 0.12 + 0.7 + 5 + 0.2;
        c.Near(0.6 / sum, warmHeavy / (double)draws, 0.002, "heavy thunder takes its share of the game's weights");
        c.Near(0.7 / sum, warmLight / (double)draws, 0.002, "light thunder takes its share of the game's weights");
        c.Eq(0f, StormLightning.FarEvent([], 1f, 30f, 0.5).RatePerTick, "no event configs, no thunder");
        c.Near(0.01 * 40 * 0.4, StormLightning.StrokesPerSecond(0.01f, 1f), 1e-6,
            "heavy thunder's bolt chance a tick becomes 0.16 strokes a second at the default rate");
        c.Eq(0f, StormLightning.StrokesPerSecond(0.01f, 0f), "rate 0 throws nothing");
    }

    static void Strokes(Check c)
    {
        const int seed = 12345, size = 512;
        int hits = 0, outside = 0, tooLong = 0, badPulses = 0, differ = 0;
        const int slots = 40000;
        const float rate = 0.16f;
        for (long slot = 0; slot < slots; slot++)
        {
            if (!StormLightning.TryStroke(seed, 3, -7, slot, size, rate, 1f, out var s)) continue;
            hits++;
            if (s.X < 3 * size || s.X >= 4 * size || s.Z < -7 * size || s.Z >= -6 * size) outside++;
            if (s.Start < slot * StormLightning.SlotSeconds || s.Start >= (slot + 1) * StormLightning.SlotSeconds) outside++;
            if (s.Pulses is < 2 or > 6) badPulses++;
            double end = 0;
            for (int k = 0; k < s.Pulses; k++)
                end = Math.Max(end, k * s.Gap + StormLightning.PulseSeconds(s, k));
            if (end > StormLightning.LongestStrokeSeconds) tooLong++;
            StormLightning.TryStroke(seed, 3, -7, slot, size, rate, 1f, out var again);
            if (again != s) differ++;
        }
        c.Near(1 - Math.Exp(-rate * StormLightning.SlotSeconds), hits / (double)slots, 0.006,
            "strokes start as often as the rate says");
        c.Eq(0, outside, "a stroke starts inside its region and its slot");
        c.Eq(0, badPulses, "two to six pulses");
        c.Eq(0, tooLong, "no stroke outlasts the look-back window");
        c.Eq(0, differ, "the same clock gives the same stroke: every player sees the same lightning");

        long first = -1;
        for (long slot = 0; first < 0; slot++)
            if (StormLightning.TryStroke(seed, 0, 0, slot, size, 1f, 1f, out _)) first = slot;
        StormLightning.TryStroke(seed, 0, 0, first, size, 1f, 1f, out var stroke);
        c.Eq(0f, StormLightning.PulseLight(stroke, stroke.Start - 0.01, 0), "dark before the stroke");
        c.True(StormLightning.PulseLight(stroke, stroke.Start + 0.02, 0) > 0.2f, "bright just after it starts");
        c.Eq(0f, StormLightning.PulseLight(stroke, stroke.Start + StormLightning.PulseSeconds(stroke, 0) + 0.001, 0),
            "dark again after the pulse");
        (double x1, double z1) = StormLightning.PulseAt(stroke, 0);
        (double x3, double z3) = StormLightning.PulseAt(stroke, 1);
        double along = (x3 - x1) * stroke.DirX + (z3 - z1) * stroke.DirZ;
        c.True(along > 0.4 * stroke.Step, "each pulse lights further along the stroke");
        c.True(StormLightning.TryStroke(seed, 0, 0, first, size, 1f, 2f, out var big) && big.Radius > stroke.Radius * 1.9f,
            "Flash size widens the flash");

        c.Near(1f, StormLightning.DaylightFade(0f), 1e-6, "all of a flash shows at night");
        c.Near(0.25f, StormLightning.DaylightFade(1f), 1e-6, "a quarter of it by full day");
        c.Near(60.0, StormLightning.ClockSeconds(1.0, 60f, 1f), 1e-9, "an hour of game time is a real minute at the default speed");
    }

    static void Collecting(Check c)
    {
        var look = StormLightning.Look.Default;
        var flashes = new StormLightning.Flash[StormLightning.MaxFlashes];
        var storms = new List<StormLightning.Storm> { new(0, 0, 4f, 12f) };
        int lit = 0, dry = 0;
        for (double t = 100; t < 160; t += 0.03)
        {
            lit += StormLightning.Collect(storms, [], t, 7, 512, look, 1f, (_, _, _) => true, flashes) > 0 ? 1 : 0;
            dry += StormLightning.Collect(storms, [], t, 7, 512, look, 1f, (_, _, _) => false, flashes);
        }
        c.True(lit > 50, "a busy storm lights flashes over a minute");
        c.Eq(0, dry, "no flash where it is not raining warm enough");
        c.Eq(0, StormLightning.Collect(storms, [], 120, 7, 512, look with { On = false }, 1f, (_, _, _) => true, flashes),
            "off lights nothing");

        var many = new List<StormLightning.Stroke>();
        for (int i = 0; i < 20; i++)
            many.Add(new StormLightning.Stroke(10.0, i * 100, 0, 1, 0, 1, 0.1f, 100, 150, 0.1f + i * 0.05f, (ulong)i));
        int count = StormLightning.Collect([], many, 10.02, 7, 512, look, 1f, (_, _, _) => false, flashes);
        c.Eq(StormLightning.MaxFlashes, count, "at most the shader's eight");
        float dimmestKept = flashes.Take(count).Min(f => f.Light);
        float brightestDropped = 0f;
        foreach (var s in many)
        {
            float light = StormLightning.PulseLight(s, 10.02, 0);
            if (!flashes.Take(count).Any(f => Math.Abs(f.X - s.X) < 1e-6)) brightestDropped = Math.Max(brightestDropped, light);
        }
        c.True(dimmestKept >= brightestDropped, "the brightest are kept; test strokes light whatever the weather");
    }

    static void Storms(Check c)
    {
        // A 4 x 4 region square of 50-block cells (2048 blocks), warm and wet everywhere.
        var grid = new FarRainTable.Grid(41, 0, 0);
        var cells = new FarRainTable.Cell[41 * 41];
        for (int i = 0; i < cells.Length; i++)
            cells[i] = new FarRainTable.Cell(0.5f, 1f, 110, FarRainTable.HeightSource.SeaLevel,
                FarRainTable.ClimateSource.ClimateField, EnumPrecipitationType.Rain, false, 25f, 0.9f);
        var field = new FarRainTable.Result(grid, 1, 1000, 2, default, cells, new byte[cells.Length * 2], 0, 0,
            System.Diagnostics.Stopwatch.GetTimestamp());
        var found = new List<StormLightning.Storm>();
        StormLightning.FindStorms(field, 512, 99, 1000.0, GameEvents(),
            (x, z) => x == 1 && z == 1 ? new StormLightning.RegionEvent(true, 0.01f, 12f)
                : x == 2 && z == 2 ? new StormLightning.RegionEvent(true, 0f, 0f) : default,
            1f, found);
        c.True(found.Any(s => s.RegionX == 1 && s.RegionZ == 1 && Math.Abs(s.StrokesPerSecond - 0.16f) < 1e-5
                && float.IsNegativeInfinity(s.MinTemperature)),
            "a region the client holds uses the game's own thunderstorm and trusts its temperature check (dev.83)");
        c.False(found.Any(s => s.RegionX == 2 && s.RegionZ == 2), "a held region without one has none, whatever the far draw");
        c.True(found.All(s => s.RegionX is >= 0 and <= 4 && s.RegionZ is >= 0 and <= 4), "only regions over the field");

        int far = 0;
        for (int hours = 0; hours < 7500; hours += 8)
        {
            StormLightning.FindStorms(field, 512, 99, hours, GameEvents(), (_, _) => default, 1f, found);
            far += found.Count;
        }
        c.True(far > 0, "far regions draw thunderstorms from their climate as time goes on");

        // A wet climate under light rain: the game weighs the rain falling now, not the yearly rainfall.
        var drizzle = new FarRainTable.Cell[cells.Length];
        for (int i = 0; i < drizzle.Length; i++) drizzle[i] = cells[i] with { Amount = 0.15f, Rainfall = 0.9f };
        var drizzleField = new FarRainTable.Result(grid, 1, 1000, 2, default, drizzle, new byte[drizzle.Length * 2], 0, 0,
            System.Diagnostics.Stopwatch.GetTimestamp());
        int drizzleStorms = 0;
        for (int hours = 0; hours < 7500; hours += 8)
        {
            StormLightning.FindStorms(drizzleField, 512, 99, hours, GameEvents(), (_, _) => default, 1f, found);
            drizzleStorms += found.Count;
        }
        c.Eq(0, drizzleStorms, "light rain below the game's 0.2 never draws a far thunderstorm, however wet the climate (dev.83)");
        StormLightning.FindStorms(field, 512, 99, 1000.0, null, (_, _) => default, 1f, found);
        c.Eq(0, found.Count, "without the game's event list, far regions stay quiet");
    }

    static void Settings(Check c)
    {
        CloudLook look = CloudLook.Default with { LightningRate = 9f, LightningBrightness = -1f, LightningSize = 0f, Lightning = false };
        CloudLook normal = look.Normalize();
        c.True(normal.LightningRate == 4f && normal.LightningBrightness == 0f && normal.LightningSize == 0.25f && !normal.Lightning,
            "the lightning dials are clamped and the switch kept");
        c.True(look.WithCloudDefaults().LightningRate == 9f && !look.WithCloudDefaults().Lightning,
            "Clouds' Defaults leaves lightning alone");
        CloudLook reset = (look with { ShadowDepth = 0.1f }).WithLightningDefaults();
        c.True(reset.Lightning && reset.LightningRate == 1f && reset.LightningSize == CloudLook.DefaultLightningSize
                && reset.ShadowDepth == 0.1f,
            "Lightning's Defaults resets only lightning");
        c.True(CloudLook.Default.Lightning, "distant lightning is on by default");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>("{}")!;
        c.True(legacy.DistantLightning && legacy.LightningRate == 1f && legacy.LightningBrightness == 1.5f
            && legacy.LightningSize == 1.75f && legacy.LightningBolts == StormLightning.DefaultBolts,
            "configs without them get lightning on at its defaults");
        c.True((CloudLook.Default with { LightningBolts = 3f }).Normalize().LightningBolts == 1f
                && (CloudLook.Default with { LightningBolts = 0.6f }).LightningLook.Bolts == 0.6f,
            "Ground bolts is clamped to 0-1 and reaches the renderer");
    }
}
