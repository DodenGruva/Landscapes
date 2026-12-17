using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Terrain shadows (0.5.3-dev.17, small ones dev.18): the coarse map averages each 8-block cell's
/// column tops and the fine map keeps the highest of each 2-block cell, the finer level wins, the
/// ring follows the camera without stale cells, and every terrain program declares what the
/// renderer hands it. The GPU half (upload, the march) is only read here.
/// </summary>
public static partial class TerrainShadowChecks
{
    static readonly LodShadowHeightField.Shape Coarse = LodShadowHeightField.Coarse;
    static readonly LodShadowHeightField.Shape Fine = LodShadowHeightField.Fine;

    public static void Run(Check c)
    {
        CellTops(c);
        FineTops(c);
        Stamping(c);
        RingFollowsTheCamera(c);
        Wiring(c);
        SteadyLight(c);
        LowSun(c);
        LocalizedRain(c);
        Haze(c);
        OnVanillaTerrain(c);
        Lod3dShadowMap(c);
        Lod3dShadowSunAdmission(c);
        Lod3dShadowSunLock(c);
        ShadowProbeReport(c);
        PrepareStaggerAndBlockTableStaging(c);
        SunDiscPenumbra(c);
        WaterDepthScaleNormalization(c);
    }

    static void Lod3dShadowSunAdmission(Check c)
    {
        static float SinDeg(float degrees) => MathF.Sin(degrees * MathF.PI / 180f);
        const float azimuthX = 0.6f, azimuthZ = 0.8f;
        foreach (var (degrees, rawY, expectedLowSun, legacyAdmits) in new[]
        {
            (-3f, LowSunShadowMath.DirectionLeadInStartSunY, false, false),
            (-2.25f, LowSunShadowMath.EmergenceStartSunY, false, false),
            (-1f, SinDeg(-1f), true, false),
            (0f, 0f, true, false),
            (1.5f, LowSunShadowMath.ShadowSunMinY, true, false),
            (1.72f, SinDeg(1.72f), true, true),
            (2.5f, SinDeg(2.5f), true, true),
            (4.6f, SinDeg(4.6f), true, true)
        })
        {
            float flat = MathF.Sqrt(1f - rawY * rawY);
            float rawX = flat * azimuthX, rawZ = flat * azimuthZ;
            var sun = LowSunShadowMath.EvaluateShadowSun(true, rawX, rawY, rawZ, rawY, 1f, 0f);
            foreach (var (enabled, current, selected, directionActive, label) in new[]
            {
                (true, true, sun.SunSelected, sun.ShadowSunActive, "current solar snapshot"),
                (false, true, sun.SunSelected, sun.ShadowSunActive, "session off"),
                (LowSunShadowMath.IsEffectivelyEnabled(true, 0f), true, sun.SunSelected, sun.ShadowSunActive, "zero strength"),
                (true, true, LowSunShadowMath.IsSunSelected(0f, 1f), sun.ShadowSunActive, "moon selected"),
                (true, false, sun.SunSelected, sun.ShadowSunActive, "stale snapshot"),
                (true, true, sun.SunSelected, false, "unusable shadow direction")
            })
            {
                bool admitted = LowSunShadowMath.Lod3dShadowSun(
                    enabled, current, selected, directionActive, sun.Emergence, sun.X, sun.Y, sun.Z, rawX, rawY, rawZ,
                    out float x, out float y, out float z, out float minSunY, out bool lowSunMode);
                bool expectMode = label == "current solar snapshot" && expectedLowSun;
                c.Eq(expectMode || legacyAdmits, admitted, $"3D map admission at {degrees} deg, {label}");
                c.Eq(expectMode, lowSunMode, $"3D map direction mode at {degrees} deg, {label}");
                c.Eq(expectMode ? LowSunShadowMath.ShadowSunMinY - 1e-4f : LodShadowMapMath.MinSunY, minSunY,
                    $"3D map elevation floor at {degrees} deg, {label}");
                c.Eq(expectMode ? (sun.X, sun.Y, sun.Z) : (rawX, rawY, rawZ), (x, y, z),
                    $"3D map direction at {degrees} deg, {label}");
                if (expectMode)
                {
                    c.Near(Math.Max(rawY, LowSunShadowMath.ShadowSunMinY), y, 1e-6, $"3D map shadow elevation at {degrees} deg");
                    c.Near(azimuthX / azimuthZ, x / z, 1e-6, $"3D map preserves azimuth at {degrees} deg");
                }
            }
        }

        foreach ((float x, float y, float z) in new[]
        {
            (float.NaN, 1f, 0f), (0f, float.PositiveInfinity, 0f), (0f, 1f, float.NegativeInfinity),
            (0f, 0f, 0f), (0f, 1e-5f, 0f), (4f, 0.1f, 0f)
        })
        {
            c.True(!LowSunShadowMath.Lod3dShadowSun(false, true, true, true, 1f, 0f, 1f, 0f, x, y, z,
                out _, out _, out _, out _, out _), $"3D map rejects invalid or too-low raw direction ({x}, {y}, {z})");
            c.True(!LowSunShadowMath.Lod3dShadowSun(true, true, true, true, 1f, x, y, z, 0f, 1f, 0f,
                out _, out _, out _, out _, out _), $"3D map rejects invalid or too-low shadow direction ({x}, {y}, {z})");
        }

        float floor = LowSunShadowMath.ShadowSunMinY;
        var direction = new Vec3f(MathF.Sqrt(1f - floor * floor), floor, 0f);
        var render = new float[16];
        var sample = new float[16];
        c.True(!LodShadowMapMath.BuildMatrices(direction, new Vec3d(), out _, render, sample),
            "default 3D matrix floor rejects the 1.5 deg shadow sun below 0.03");
        c.True(LodShadowMapMath.BuildMatrices(direction, new Vec3d(), out _, render, sample, floor - 1e-4f)
                && render.All(float.IsFinite) && sample.All(float.IsFinite),
            "low-sun 3D matrix floor admits the clamped sun and produces finite matrices");
    }

    static void ShadowProbeReport(Check c)
    {
        // Uninitialized renderer and shaders with empty uniform tables let the diagnostic exercise
        // off-mode and rollback without a world or an OpenGL context.
        var renderer = (LodTerrainRenderer)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(LodTerrainRenderer));
        const System.Reflection.BindingFlags privateInstance =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var type = typeof(LodTerrainRenderer);
        var bind = type.GetMethod("BindVanillaShadowUniforms", privateInstance)!;
        var rollback = type.GetMethod("RollbackVanillaWorldShadows", privateInstance)!;
        var frameCounter = type.GetField("frameCounter", privateInstance)!;
        var standard = new Vintagestory.Client.NoObf.ShaderProgram { PassName = "standard", ProgramId = 11 };
        var opaque = new Vintagestory.Client.NoObf.ShaderProgram { PassName = "chunkopaque", ProgramId = 22 };
        var topsoil = new Vintagestory.Client.NoObf.ShaderProgram { PassName = "chunktopsoil", ProgramId = 33 };
        frameCounter.SetValue(renderer, 42L);
        bind.Invoke(renderer, [standard]);
        c.True(renderer.FormatShadowProbe().Contains("bind frame=42 outcome=Off pass=standard programId=11", StringComparison.Ordinal),
            "shadow probe reports the latest program before a terrain bind");
        bind.Invoke(renderer, [opaque]);
        bind.Invoke(renderer, [standard]);
        rollback.Invoke(renderer, [standard]);
        c.True(renderer.FormatShadowProbe().Contains("bind frame=42 outcome=Off pass=chunkopaque programId=22", StringComparison.Ordinal),
            "a later non-terrain bind or rollback does not replace the terrain probe");
        bind.Invoke(renderer, [topsoil]);
        rollback.Invoke(renderer, [topsoil]);
        string report = renderer.FormatShadowProbe();
        string[] lines = report.Split('\n');
        c.True(lines.Length == 3 && lines[0].StartsWith("prepare frame=", StringComparison.Ordinal)
                && lines[0].Contains("currentFrame=42", StringComparison.Ordinal)
                && lines[0].Contains("rawSunDeg=0.00", StringComparison.Ordinal)
                && lines[1].StartsWith("bind frame=42 outcome=RolledBack pass=chunktopsoil programId=33", StringComparison.Ordinal)
                && lines[1].Contains("vanillaShadowsOn=False lowSun3d=False", StringComparison.Ordinal)
                && lines[2].StartsWith("lod frame=", StringComparison.Ordinal)
                && lines[2].Contains("SunLocked=false", StringComparison.Ordinal),
            "shadow probe formats three stage lines with frame IDs, degrees and cleared enables after rollback");
        frameCounter.SetValue(renderer, 43L);
        bind.Invoke(renderer, [standard]);
        c.True(renderer.FormatShadowProbe().Contains("bind frame=43 outcome=Off pass=standard programId=11", StringComparison.Ordinal),
            "the previous frame's terrain probe does not mask the new frame's bind");
    }

    static void Lod3dShadowSunLock(Check c)
    {
        static Vec3f Sun(float azimuthDeg)
        {
            float yaw = azimuthDeg * D2R, elevation = 2f * D2R;
            return new Vec3f(MathF.Cos(yaw) * MathF.Cos(elevation), MathF.Sin(elevation),
                MathF.Sin(yaw) * MathF.Cos(elevation));
        }

        var camera = new Vec3d(512000, 120, 512000);
        var recentered = new Vec3d(camera.X + 60, camera.Y, camera.Z);
        var worldPoint = new Vec3d(camera.X + 10.375, camera.Y + 5.25, camera.Z + 17.125);
        Vec3f baked = Sun(31f), live = Sun(31.06f);
        bool SunMoved(Vec3f candidate) =>
            candidate.X * baked.X + candidate.Y * baked.Y + candidate.Z * baked.Z < LodShadowMapMath.SunDotThreshold;
        c.False(SunMoved(live), "a 0.06 degree drift is below the rebuild threshold");
        c.Eq(500L, LodShadowMapMath.DirtyRefreshIntervalMs, "3D shadow dirty refresh remains at 500 ms");

        var render = new float[16];
        var sample = new float[16];
        (double U, double V) Bake(Vec3f sun, Vec3d cameraPosition)
        {
            c.True(LodShadowMapMath.BuildMatrices(sun, cameraPosition, out var center, render, sample),
                "admitted low sun produces a light-space grid at large world coordinates");
            var uv = LodShadowMapMath.Transform(sample, (float)(worldPoint.X - center.X),
                (float)(worldPoint.Y - center.Y), (float)(worldPoint.Z - center.Z));
            return (uv.X * (double)LodShadowMapMath.Resolution, uv.Y * (double)LodShadowMapMath.Resolution);
        }

        var first = Bake(baked, camera);
        float[] firstRender = (float[])render.Clone(), firstSample = (float[])sample.Clone();
        Vec3f chosen = LodShadowMapMath.ChooseBuildSun(live, baked, true, true, true, SunMoved(live), out bool locked);
        c.True(locked && ReferenceEquals(baked, chosen), "dirty and recenter builds choose the baked sun");
        c.Eq(first, Bake(chosen, camera), "dirty rebuild at a stationary camera keeps the sampled texel");
        c.True(firstRender.SequenceEqual(render) && firstSample.SequenceEqual(sample),
            "dirty rebuild at a stationary camera keeps both matrices bit-for-bit");

        var moved = Bake(chosen, recentered);
        static double PhaseDelta(double a, double b) => Math.Abs((b - a) - Math.Round(b - a));
        c.True(Math.Abs(first.U - moved.U) >= 1, "60-block recenter actually shifts the light-space grid");
        c.Near(0, PhaseDelta(first.U, moved.U), 2e-4, "locked recenter preserves U phase by an integer texel shift");
        c.Near(0, PhaseDelta(first.V, moved.V), 2e-4, "locked recenter preserves V phase by an integer texel shift");
        var drifted = Bake(live, recentered);
        c.True(PhaseDelta(first.U, drifted.U) > 0.1,
            "counter-check: rebaking with the live 0.06 degree drift rephases the grid");

        Vec3f stepped = Sun(31.6f);
        foreach (var (valid, oldMode, mode, sun, reason) in new[]
        {
            (false, true, true, live, "invalid map or first build"),
            (true, false, true, live, "low-sun mode enabled"),
            (true, true, false, live, "low-sun mode disabled"),
            (true, true, true, stepped, "accumulated sun movement"),
        })
        {
            Vec3f rebuild = LodShadowMapMath.ChooseBuildSun(sun, baked, valid, oldMode, mode, SunMoved(sun), out locked);
            c.True(!locked && ReferenceEquals(sun, rebuild), $"{reason} selects the admitted live sun");
        }
    }

    static void Lod3dShadowMap(Check c)
    {
        // Verify texel-snapped orthographic light matrices: closer-to-sun points map to smaller Z
        // (for GL_LESS depth testing), sample matrix maps into [0,1]^3, and sub-texel camera moves
        // keep world points pinned to the exact same shadow texel.
        var render = new float[16];
        var sample = new float[16];
        var overhead = new Vintagestory.API.MathTools.Vec3f(0f, 1f, 0f);
        var cam = new Vintagestory.API.MathTools.Vec3d(100.1, 120.0, 200.2);
        c.True(LodShadowMapMath.BuildMatrices(overhead, cam, out var snap1, render, sample),
            "overhead sun produces valid 3D LOD shadow matrices");
        var canopy = LodShadowMapMath.Transform(sample, 0f, 10f, 0f);
        var ground = LodShadowMapMath.Transform(sample, 0f, 0f, 0f);
        c.True(canopy.Z < ground.Z && canopy.Z > 0f && ground.Z < 1f,
            $"canopy closer to sun has smaller depth than ground beneath it ({canopy.Z:0.####} < {ground.Z:0.####})");
        c.Near(0.5, canopy.X, 1e-5, "snapped center maps to shadow map U=0.5");
        c.Near(0.5, canopy.Y, 1e-5, "snapped center maps to shadow map V=0.5");

        // Tiny camera step within half a texel (0.5 blocks/texel at 512 half-extent) snaps to the
        // exact same light-space texel grid.
        var camSlightlyMoved = new Vintagestory.API.MathTools.Vec3d(100.18, 120.0, 200.22);
        c.True(LodShadowMapMath.BuildMatrices(overhead, camSlightlyMoved, out var snap2, render, sample),
            "sub-texel camera move builds valid shadow matrices");
        c.Near(snap1.X, snap2.X, 1e-6, "sub-texel camera move keeps snapped shadow origin X invariant");
        c.Near(snap1.Z, snap2.Z, 1e-6, "sub-texel camera move keeps snapped shadow origin Z invariant");

        // Grazing sun below MinSunY cleanly disables the orthographic shadow map.
        c.True(!LodShadowMapMath.BuildMatrices(new Vintagestory.API.MathTools.Vec3f(1f, 0.01f, 0f), cam, out _, render, sample),
            "sun below MinSunY gracefully hands off to the coarse height map");

        // Slanted afternoon sun: a ridge 100 blocks toward +X at +40 height projects onto the same UV
        // as ground at (0, 0, 0) with smaller depth.
        var slanted = new Vintagestory.API.MathTools.Vec3f(0.9284767f, 0.37139067f, 0f); // (100, 40, 0) normalized
        c.True(LodShadowMapMath.BuildMatrices(slanted, cam, out _, render, sample),
            "slanted afternoon sun builds valid shadow matrices");
        var ridge = LodShadowMapMath.Transform(sample, 100f, 40f, 0f);
        var valley = LodShadowMapMath.Transform(sample, 0f, 0f, 0f);
        c.Near(ridge.X, valley.X, 1e-4, "sun-aligned ridge projects onto valley U coordinate");
        c.Near(ridge.Y, valley.Y, 1e-4, "sun-aligned ridge projects onto valley V coordinate");
        c.True(ridge.Z < valley.Z, "sunward ridge has smaller depth than shaded valley behind it");

        // Shader files exist, are pure ASCII, and sampler unit 25 is reserved uniquely.
        string root = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons");
        string vsh = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaders", "lodshadowmap.vsh"));
        string fsh = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaders", "lodshadowmap.fsh"));
        c.True(vsh.All(ch => ch < 128) && fsh.All(ch => ch < 128), "lodshadowmap shaders are pure ASCII (G10)");
        c.True(vsh.Contains("uniform vec3 vhSunDir;", StringComparison.Ordinal)
                && vsh.Contains("vhFace == 0u", StringComparison.Ordinal),
            "lodshadowmap skips bottom faces (LodPackedFace.Bottom == 0) and sun-backfacing walls in the vertex stage");
        c.True(vsh.Contains("vhTwigCode(vhFace, vhGeometry) < VH_TWIG_CODES", StringComparison.Ordinal)
                && vsh.Contains("vhX0 == vhX1 && vhZ0 == vhZ1", StringComparison.Ordinal)
                && vsh.Contains("vhX0 == vhX1 || vhZ0 == vhZ1", StringComparison.Ordinal),
            "lodshadowmap explicitly excludes twigs, zero-footprint markers and standing edge planes");
        c.True(vsh.Contains("vhFace >= 6u && vhY0 != vhY1", StringComparison.Ordinal)
                && vsh.Contains("(vhGeometry & 0x80000000u) == 0u", StringComparison.Ordinal)
                && vsh.Contains("(vhPackedWords[vhBase + 2u] & 0x1000u) == 0u", StringComparison.Ordinal),
            "lodshadowmap rejects standing diagonals missing either the texture flag or the canopy flag");
        c.True(!vsh.Contains("vhEyeRel", StringComparison.Ordinal)
                && !vsh.Contains("vhEyeOffset", StringComparison.Ordinal)
                && !vsh.Contains("plantTextureEnabled", StringComparison.Ordinal),
            "lodshadowmap canopy geometry stays independent of the camera and cutout appearance");
        c.True(LodTerrainSamplerLayout.Bindings.Count(b => b.Name == "vhLodShadowMap") == 1
                && LodTerrainSamplerLayout.Bindings.Count(b => b.Unit == LodTerrainSamplerLayout.LodShadowMap) == 1,
            "vhLodShadowMap has its own unique sampler unit in LodTerrainSamplerLayout");

        // Vanilla world shaders bind engine samplers via hardcoded C# property units (chunkopaque:
        // terrainTex=0, terrainTexLinear=1, shadowMapFar=2, shadowMapNear=3, glow=4, sky=5,
        // liquidDepth=6). Injected shadow samplers declared inside fogandlight.fsh must never shift
        // those engine units or collide with them.
        var chunkOpaqueUnits = new Dictionary<string, int>
        {
            ["terrainTex"] = 0,
            ["terrainTexLinear"] = 1,
            ["shadowMapFar"] = 2,
            ["shadowMapNear"] = 3,
            ["vhCloudShadowBounds"] = 4,
            ["vhCloudShadowProjection"] = 5,
            ["vhShadowHeights"] = 6,
            ["vhFineShadowHeights"] = 7,
            ["vhLodShadowMap"] = 8,
            ["vhHorizonShadowMap"] = 9,
            ["glow"] = 10,
            ["sky"] = 11,
            ["liquidDepth"] = 12,
        };
        VanillaShadowShaderPatcher.AssignNonCollidingSamplerUnits(chunkOpaqueUnits);
        c.Eq(0, chunkOpaqueUnits["terrainTex"], "chunkopaque terrainTex keeps engine unit 0");
        c.Eq(1, chunkOpaqueUnits["terrainTexLinear"], "chunkopaque terrainTexLinear keeps engine unit 1");
        c.Eq(2, chunkOpaqueUnits["shadowMapFar"], "chunkopaque shadowMapFar keeps engine unit 2");
        c.Eq(3, chunkOpaqueUnits["shadowMapNear"], "chunkopaque shadowMapNear keeps engine unit 3");
        c.Eq(4, chunkOpaqueUnits["glow"], "chunkopaque glow restores engine unit 4");
        c.Eq(5, chunkOpaqueUnits["sky"], "chunkopaque sky restores engine unit 5");
        c.Eq(6, chunkOpaqueUnits["liquidDepth"], "chunkopaque liquidDepth restores engine unit 6");
        var usedUnits = new HashSet<int>();
        foreach (string name in VanillaShadowShaderPatcher.InjectedSamplerNames)
        {
            int u = chunkOpaqueUnits[name];
            c.True(u >= VanillaShadowShaderPatcher.InjectedSamplerUnitBase && u < 16,
                $"injected sampler {name} lands on dedicated high unit {u} (10..15)");
            c.True(usedUnits.Add(u), $"injected sampler {name} unit {u} is unique");
        }
        c.True(chunkOpaqueUnits.Values.Distinct().Count() == chunkOpaqueUnits.Count,
            "every engine and injected sampler on chunkopaque has a distinct texture unit");

        // 0.5.4-dev.66: every patched vanilla target (including evicted same-name programs like
        // standard, entityanimated and instanced) seeds all injected sampler units at link time,
        // and every /*by location*/ sampler in the patcher must be covered by InjectedSamplerNames.
        string patcherSrc = File.ReadAllText(Path.Combine(root, "src", "Render", "VanillaShadowShaderPatcher.cs"));
        var hiddenMatches = System.Text.RegularExpressions.Regex.Matches(
            patcherSrc, @"uniform\s+/\*by location\*/\s+\w+\s+(\w+)\s*;");
        c.True(hiddenMatches.Count >= 1, "patcher declares at least one /*by location*/ sampler");
        foreach (System.Text.RegularExpressions.Match m in hiddenMatches)
        {
            string hiddenName = m.Groups[1].Value;
            c.True(VanillaShadowShaderPatcher.IsInjectedSampler(hiddenName),
                $"/*by location*/ sampler '{hiddenName}' is covered by VanillaShadowShaderPatcher.InjectedSamplerNames");
        }

        foreach (var (pass, engineSamplers) in new (string Pass, string[] Samplers)[]
        {
            ("standard", ["tex", "tex2dOverlay", "shadowMapFar", "shadowMapNear", "liquidDepth"]),
            ("entityanimated", ["entityTex", "shadowMapFar", "shadowMapNear", "liquidDepth"]),
            ("instanced", ["tex", "shadowMapFar", "shadowMapNear"]),
            ("chunktopsoil", ["terrainTex", "terrainTexLinear", "shadowMapFar", "shadowMapNear", "liquidDepth"]),
            ("chunktransparent", ["terrainTex", "shadowMapFar", "shadowMapNear", "liquidDepth"]),
            ("chunkliquid", ["terrainTex", "depthTex", "shadowMapFar", "shadowMapNear", "liquidDepth"]),
        })
        {
            var table = new Dictionary<string, int>();
            int idx = 0;
            foreach (string s in engineSamplers) table[s] = idx++;
            // Simulate engine scanner interleaving the 5 non-hidden injected samplers.
            foreach (string inj in VanillaShadowShaderPatcher.InjectedSamplerNames)
                if (inj != "vhHorizonShadowMap") table[inj] = idx++;
            VanillaShadowShaderPatcher.AssignNonCollidingSamplerUnits(table);
            for (int i = 0; i < engineSamplers.Length; i++)
                c.Eq(i, table[engineSamplers[i]], $"{pass} keeps engine sampler '{engineSamplers[i]}' on unit {i}");

            var written = new Dictionary<int, int>();
            int fakeLoc = 100;
            var locByName = VanillaShadowShaderPatcher.InjectedSamplerNames.ToDictionary(n => n, _ => fakeLoc++);
            int count = VanillaShadowShaderPatcher.ApplyInjectedSamplerUnits(
                table,
                name => locByName[name],
                (loc, unit) => written[loc] = unit);
            c.Eq(VanillaShadowShaderPatcher.InjectedSamplerNames.Length, count,
                $"{pass} seeds all {VanillaShadowShaderPatcher.InjectedSamplerNames.Length} injected samplers at link time");
            foreach (string inj in VanillaShadowShaderPatcher.InjectedSamplerNames)
                c.Eq(table[inj], written[locByName[inj]], $"{pass} writes unit {table[inj]} for {inj}");
            c.Eq(table.Count, table.Values.Distinct().Count(), $"{pass} has zero sampler unit collisions");
        }

        // Inactive (-1) locations are skipped safely during link-time seeding.
        var partialWritten = new List<(int Loc, int Unit)>();
        int partialCount = VanillaShadowShaderPatcher.ApplyInjectedSamplerUnits(
            chunkOpaqueUnits,
            name => name == "vhHorizonShadowMap" ? 77 : -1,
            (loc, unit) => partialWritten.Add((loc, unit)));
        c.Eq(1, partialCount, "ApplyInjectedSamplerUnits skips -1 locations and still writes active hidden samplers");
        c.Eq((77, chunkOpaqueUnits["vhHorizonShadowMap"]), partialWritten[0],
            "ApplyInjectedSamplerUnits writes the exact reserved unit for vhHorizonShadowMap");

        // BindNoiseLut3d must move sampler3D vhNoiseLut3d off unit 0 before early-returning on missing texture.
        string rendererSrc = File.ReadAllText(Path.Combine(root, "src", "Render", "LodTerrainRenderer.cs"));
        int lutStart = rendererSrc.IndexOf("void BindNoiseLut3d(", StringComparison.Ordinal);
        int lutEnd = rendererSrc.IndexOf("void DisposeNoiseLut3d(", lutStart, StringComparison.Ordinal);
        string lutMethod = rendererSrc[lutStart..lutEnd];
        int assignAt = lutMethod.IndexOf("LodTerrainSamplerLayout.NoiseLut3d", StringComparison.Ordinal);
        int retAt = lutMethod.IndexOf("if (noiseLut3dTexture == 0) return;", StringComparison.Ordinal);
        c.True(assignAt > 0 && retAt > assignAt,
            "BindNoiseLut3d assigns sampler3D vhNoiseLut3d to unit 28 before returning when the 3D texture is absent");

        Lod3dShadowMapSectionSelection(c);
    }

    /// <summary>
    /// 0.5.4-dev.18: verifies top-down quadtree selection for the 3D LOD shadow map leaves zero
    /// 64x64 straddling holes across L0RadiusBlocks (320 blocks), uses exact quarter masks for
    /// partial coarse fallbacks, skips box-edge L2 re-draws, respects opaqueSections eligibility,
    /// and clamps safely when the shadow box crosses world coordinate zero.
    /// </summary>
    static void Lod3dShadowMapSectionSelection(Check c)
    {
        const double centerX = 512640.0;
        const double centerZ = 512896.0;
        const double halfExtent = LodShadowMapMath.HalfExtentBlocks;
        const double margin = 96.0;
        const double l0Radius = LodShadowMapMath.L0RadiusBlocks;
        double reach = halfExtent + margin;
        double minBoxX = centerX - reach, maxBoxX = centerX + reach;
        double minBoxZ = centerZ - reach, maxBoxZ = centerZ + reach;

        // Build a complete resident set of L0, L1, L2 covering the entire box.
        var fullResident = new HashSet<long>();
        for (int level = 0; level <= 2; level++)
        {
            int fp = LodSection.SectionBlocks << level;
            int x0 = (int)Math.Floor(minBoxX / fp) - 1;
            int x1 = (int)Math.Floor(maxBoxX / fp) + 1;
            int z0 = (int)Math.Floor(minBoxZ / fp) - 1;
            int z1 = (int)Math.Floor(maxBoxZ / fp) + 1;
            for (int sz = z0; sz <= z1; sz++)
                for (int sx = x0; sx <= x1; sx++)
                    fullResident.Add(LodWorld.SectionKey(level, sx, sz));
        }

        // Helper: map emitted (key, quarters) onto 64x64 L0 cells inside the shadow box, optionally
        // respecting per-section 16-bit 4x4 cluster occupancy masks (so L2 single-cluster draws only
        // count coverage on populated cluster cells).
        Dictionary<(int X, int Z), int> CountL0Coverage(
            List<(long Key, int Quarters)> emitted,
            System.Func<long, int>? cellsMaskForKey = null)
        {
            var counts = new Dictionary<(int, int), int>();
            int l0MinX = (int)Math.Floor(minBoxX / 64.0);
            int l0MaxX = (int)Math.Floor(maxBoxX / 64.0);
            int l0MinZ = (int)Math.Floor(minBoxZ / 64.0);
            int l0MaxZ = (int)Math.Floor(maxBoxZ / 64.0);
            for (int sz = l0MinZ; sz <= l0MaxZ; sz++)
                for (int sx = l0MinX; sx <= l0MaxX; sx++)
                    counts[(sx, sz)] = 0;

            foreach (var (key, quarters) in emitted)
            {
                int level = LodWorld.KeyLevel(key);
                int sx = LodWorld.KeySx(key);
                int sz = LodWorld.KeySz(key);
                int span = 1 << level;
                int half = span >> 1;
                int cellsMask = cellsMaskForKey != null ? cellsMaskForKey(key) : LodShadowMapMath.AllClusterCellsMask;
                for (int dz = 0; dz < span; dz++)
                {
                    for (int dx = 0; dx < span; dx++)
                    {
                        if (level > 0 && quarters != 0)
                        {
                            int qx = dx / half;
                            int qz = dz / half;
                            if ((quarters & LodStandInPolicy.QuarterBit(qx, qz)) == 0) continue;
                        }
                        if (level == 2 && (cellsMask & (1 << (dz * 4 + dx))) == 0) continue;
                        var cell = (sx * span + dx, sz * span + dz);
                        if (counts.ContainsKey(cell)) counts[cell]++;
                    }
                }
            }
            return counts;
        }

        // Helper: run SelectSections with a zero-alloc struct sink tracking exact availability queries & draws.
        (List<(long Key, int Quarters)> Emitted, int Fallbacks, Dictionary<long, int> Queries) RunSelect(
            System.Func<long, int> availableCells, double cx, double cz, bool quarterStandIns)
        {
            var sink = new TestShadowSink(availableCells);
            LodShadowMapMath.SelectSections(cx, cz, halfExtent, margin, l0Radius, quarterStandIns, ref sink, out int fb);
            return (sink.Emitted, fb, sink.Queries);
        }
        (List<(long Key, int Quarters)> Emitted, int Fallbacks, Dictionary<long, int> Queries) RunSelectAllQuarters(
            System.Func<long, bool> available, double cx, double cz, bool quarterStandIns) =>
            RunSelect(k => available(k) ? LodShadowMapMath.AllClusterCellsMask : 0, cx, cz, quarterStandIns);

        // 1. Complete resident set: every 64x64 cell inside the box is covered EXACTLY once (0 holes, 0 duplicates),
        //    zero L2 draws (even on box edges), zero partial fallbacks, and outer ring uses L1.
        var (emitted, fallbacks, _) = RunSelectAllQuarters(fullResident.Contains, centerX, centerZ, quarterStandIns: true);
        var cov = CountL0Coverage(emitted);
        c.Eq(0, cov.Values.Count(v => v == 0), "full resident set has zero 64x64 shadow holes across the 320-block L0/L1 ring");
        c.Eq(0, cov.Values.Count(v => v > 1), "full resident set has zero duplicate/overlapping shadow draws (including box-edge L2s)");
        c.Eq(0, emitted.Count(e => LodWorld.KeyLevel(e.Key) == 2), "fully covered box emits zero L2 draws");
        c.True(emitted.Any(e => LodWorld.KeyLevel(e.Key) == 0) && emitted.Any(e => LodWorld.KeyLevel(e.Key) == 1),
            "selector draws L0 inside 320m (plus straddling L0 siblings) and L1 in the outer ring");
        c.Eq(0, fallbacks, "full resident set needs zero partial fallbacks");

        // 2. Missing outer L1: falls back seamlessly to its 4 L0 children with zero holes, zero L2 draw,
        //    and queries the missing L1 only once (never double-counted).
        long outerL1 = emitted.First(e => LodWorld.KeyLevel(e.Key) == 1).Key;
        var withoutOuterL1 = new HashSet<long>(fullResident);
        withoutOuterL1.Remove(outerL1);
        var (emittedNoL1, fbNoL1, queriesNoL1) = RunSelectAllQuarters(withoutOuterL1.Contains, centerX, centerZ, quarterStandIns: true);
        var covNoL1 = CountL0Coverage(emittedNoL1);
        c.Eq(0, covNoL1.Values.Count(v => v != 1), "missing outer L1 falls back to its 4 L0 children with exact 1x coverage");
        c.Eq(0, fbNoL1, "all 4 L0 children present needs zero coarse fallback");
        c.Eq(1, queriesNoL1[outerL1], "missing outer L1 is queried once and never retried on the same branch");

        // 3. Straddling L1 with one missing outer L0 child: clustered path draws parent L1 ONLY in that single quarter!
        long straddlingL0 = emitted.First(e =>
        {
            if (LodWorld.KeyLevel(e.Key) != 0) return false;
            double cx = (LodWorld.KeySx(e.Key) + 0.5) * 64.0 - centerX;
            double cz = (LodWorld.KeySz(e.Key) + 0.5) * 64.0 - centerZ;
            return cx * cx + cz * cz > l0Radius * l0Radius;
        }).Key;
        long straddlingParent = LodWorld.ParentKey(straddlingL0);
        int expectedQuarter = LodStandInPolicy.QuarterBit(LodWorld.KeySx(straddlingL0) & 1, LodWorld.KeySz(straddlingL0) & 1);
        var missingOneStraddle = new HashSet<long>(fullResident);
        missingOneStraddle.Remove(straddlingL0);
        var (emittedPartial, fbPartial, _) = RunSelectAllQuarters(missingOneStraddle.Contains, centerX, centerZ, quarterStandIns: true);
        var covPartial = CountL0Coverage(emittedPartial);
        c.Eq(0, covPartial.Values.Count(v => v != 1), "missing straddling L0 is filled by its L1 parent quarter with exact 1x coverage");
        c.True(emittedPartial.Any(e => e.Key == straddlingParent && e.Quarters == expectedQuarter),
            "straddling L1 fallback emits ONLY the single uncovered quarter bitmask");
        c.Eq(1, fbPartial, "single partial fallback is counted accurately");

        // 4. Unclustered path (quarterStandIns: false) replaces the branch's L0 siblings with whole parent
        //    (quarters == 0), achieving exact 1x coverage (zero holes AND zero coarse-over-fine double-cover).
        var (emittedUnclustered, fbUnclustered, _) = RunSelectAllQuarters(missingOneStraddle.Contains, centerX, centerZ, quarterStandIns: false);
        var covUnclustered = CountL0Coverage(emittedUnclustered);
        c.Eq(0, covUnclustered.Values.Count(v => v != 1), "unclustered fallback replaces children cleanly for exact 1x coverage (0 holes, 0 overlap)");
        c.True(emittedUnclustered.Any(e => e.Key == straddlingParent && e.Quarters == 0),
            "unclustered fallback passes quarters=0 (whole section)");
        c.Eq(1, fbUnclustered, "unclustered fallback over resident siblings is counted");

        // 5. Missing L1 + missing one L0 child -> parent L2 fills ONLY that single L1 quarter AND compacts
        //    out the 3 subsumed L0 grandchildren under that L1 so every cell has exact 1x coverage!
        long outerL2 = LodWorld.ParentKey(outerL1);
        int expectedL2Quarter = LodStandInPolicy.QuarterBit(LodWorld.KeySx(outerL1) & 1, LodWorld.KeySz(outerL1) & 1);
        var missingL1AndChild = new HashSet<long>(withoutOuterL1);
        missingL1AndChild.Remove(LodWorld.ChildKey(outerL1, 0, 0));
        var (emittedL2Quarter, fbL2, queriesL2) = RunSelectAllQuarters(missingL1AndChild.Contains, centerX, centerZ, quarterStandIns: true);
        var covL2 = CountL0Coverage(emittedL2Quarter);
        c.Eq(0, covL2.Values.Count(v => v != 1), "missing L1 + missing L0 grandchild achieves exact 1x coverage (0 holes, 0 double-cover)");
        c.True(emittedL2Quarter.Any(e => e.Key == outerL2 && e.Quarters == expectedL2Quarter),
            "L2 fallback emits ONLY the uncovered L1 quarter bitmask");
        c.Eq(1, queriesL2[outerL1], "missing outer L1 is never re-queried even when one of its L0 children is also missing");
        c.Eq(1, fbL2, "L2 partial fallback over subsumed L0 grandchildren is counted");

        // 5b. Missing L1 + missing one L0 child + missing L2 -> preserves the 3 surviving L0 grandchildren!
        var missingL2Too = new HashSet<long>(missingL1AndChild);
        missingL2Too.Remove(outerL2);
        var (emittedBestEffort, _, _) = RunSelectAllQuarters(missingL2Too.Contains, centerX, centerZ, quarterStandIns: true);
        var covBestEffort = CountL0Coverage(emittedBestEffort);
        c.Eq(1, covBestEffort.Values.Count(v => v == 0), "when L1 and L2 are both unavailable, only the 1 missing L0 cell is uncovered");
        c.Eq(0, covBestEffort.Values.Count(v => v > 1), "when L1 and L2 are both unavailable, surviving L0s still have zero double-cover");

        // 5c. Clustered L2 is resident overall but its selected quarter has ZERO clusters -> must NOT
        //     discard the 3 surviving L0 grandchildren under the missing L1!
        int l1Qx = LodWorld.KeySx(outerL1) & 1, l1Qz = LodWorld.KeySz(outerL1) & 1;
        int l2QuarterCells = LodShadowMapMath.QuarterClusterCellsMask(l1Qx, l1Qz);
        int l2MaskEmptyQ = LodShadowMapMath.AllClusterCellsMask & ~l2QuarterCells;
        var (emittedEmptyQuarterL2, fbEmptyQ, _) = RunSelect(
            k => !missingL1AndChild.Contains(k) ? 0 : (k == outerL2 ? l2MaskEmptyQ : LodShadowMapMath.AllClusterCellsMask),
            centerX, centerZ, quarterStandIns: true);
        var covEmptyQ = CountL0Coverage(emittedEmptyQuarterL2, k => k == outerL2 ? l2MaskEmptyQ : LodShadowMapMath.AllClusterCellsMask);
        c.Eq(1, covEmptyQ.Values.Count(v => v == 0), "L2 with empty requested cluster quarter preserves the 3 surviving L0 grandchildren");
        c.Eq(0, covEmptyQ.Values.Count(v => v > 1), "L2 with empty requested cluster quarter causes zero double-cover");
        c.True(!emittedEmptyQuarterL2.Any(e => e.Key == outerL2), "L2 with empty requested quarter is not emitted");
        c.Eq(0, fbEmptyQ, "empty-quarter L2 is not counted as a fallback");

        // 5d. Clustered L2 has ONLY 1 cluster inside the uncovered quarter covering the missing (0,0) L0 cell,
        //     while the other 3 cells in that L2 quarter are empty -> L2 fills ONLY (0,0) and preserves
        //     ALL 3 surviving L0 grandchildren (exact 1x coverage, zero fine shadows erased)!
        int singleCellBit = 1 << ((l1Qz * 2 + 0) * 4 + (l1Qx * 2 + 0));
        int l2MaskSingleCluster = (LodShadowMapMath.AllClusterCellsMask & ~l2QuarterCells) | singleCellBit;
        var (emittedSingleClusterL2, fbSingleC, _) = RunSelect(
            k => !missingL1AndChild.Contains(k) ? 0 : (k == outerL2 ? l2MaskSingleCluster : LodShadowMapMath.AllClusterCellsMask),
            centerX, centerZ, quarterStandIns: true);
        var covSingleC = CountL0Coverage(emittedSingleClusterL2, k => k == outerL2 ? l2MaskSingleCluster : LodShadowMapMath.AllClusterCellsMask);
        c.Eq(0, covSingleC.Values.Count(v => v != 1), "single-cluster L2 quarter fills missing L0 and preserves all 3 surviving L0 siblings with exact 1x coverage");
        c.True(emittedSingleClusterL2.Any(e => e.Key == outerL2 && e.Quarters == expectedL2Quarter),
            "single-cluster L2 emits the uncovered L1 quarter mask");
        c.True(emittedSingleClusterL2.Any(e => e.Key == LodWorld.ChildKey(outerL1, 1, 0))
                && emittedSingleClusterL2.Any(e => e.Key == LodWorld.ChildKey(outerL1, 0, 1))
                && emittedSingleClusterL2.Any(e => e.Key == LodWorld.ChildKey(outerL1, 1, 1)),
            "all 3 surviving L0 siblings sitting over empty L2 cluster cells are preserved");
        c.Eq(1, fbSingleC, "single-cluster L2 fallback is counted");

        // 5e. Box-edge clipped L1 + sparse L2: L1 straddles the shadow box edge (some L0 children clipped
        //     outside the box, one in-box L0 missing, another in-box L0 ready). L2 has clusters ONLY on a
        //     clipped cell and the ready in-box L0 (none on the missing in-box L0) -> L2 must NOT fire
        //     and must NOT discard the ready in-box L0 caster!
        const double edgeCenterX = centerX + 40.0; // edgeMinBoxX % 128 = 72 > 64, so west L0 pair of edge L1 is strictly clipped
        double edgeMinBoxX = edgeCenterX - reach, edgeMaxBoxX = edgeCenterX + reach;
        var (edgeBaseEmitted, _, _) = RunSelectAllQuarters(fullResident.Contains, edgeCenterX, centerZ, quarterStandIns: true);
        long edgeL1 = 0, edgeMissingL0 = 0, edgeReadyL0 = 0;
        int edgeClippedDx = -1, edgeClippedDz = -1, edgeReadyDx = -1, edgeReadyDz = -1;
        foreach (var (k, _) in edgeBaseEmitted)
        {
            if (LodWorld.KeyLevel(k) != 1) continue;
            var inBox = new List<(long Key, int Dx, int Dz)>();
            var outBox = new List<(int Dx, int Dz)>();
            for (int dz = 0; dz < 2; dz++)
            {
                for (int dx = 0; dx < 2; dx++)
                {
                    long ch = LodWorld.ChildKey(k, dx, dz);
                    double ox = LodWorld.KeySx(ch) * 64.0, oz = LodWorld.KeySz(ch) * 64.0;
                    if (ox + 64.0 < edgeMinBoxX || ox > edgeMaxBoxX || oz + 64.0 < minBoxZ || oz > maxBoxZ)
                        outBox.Add((dx, dz));
                    else
                        inBox.Add((ch, dx, dz));
                }
            }
            if (outBox.Count >= 1 && inBox.Count >= 2)
            {
                edgeL1 = k;
                edgeMissingL0 = inBox[0].Key;
                edgeReadyL0 = inBox[1].Key;
                edgeReadyDx = inBox[1].Dx;
                edgeReadyDz = inBox[1].Dz;
                edgeClippedDx = outBox[0].Dx;
                edgeClippedDz = outBox[0].Dz;
                break;
            }
        }
        c.True(edgeL1 != 0, "setup: found an L1 straddling the shadow box edge with clipped and in-box L0 children");
        long edgeL2 = LodWorld.ParentKey(edgeL1);
        int edgeL1Qx = LodWorld.KeySx(edgeL1) & 1, edgeL1Qz = LodWorld.KeySz(edgeL1) & 1;
        int edgeL2QuarterCells = LodShadowMapMath.QuarterClusterCellsMask(edgeL1Qx, edgeL1Qz);
        int edgeL2SparseMask = (LodShadowMapMath.AllClusterCellsMask & ~edgeL2QuarterCells)
            | (1 << ((edgeL1Qz * 2 + edgeClippedDz) * 4 + (edgeL1Qx * 2 + edgeClippedDx)))
            | (1 << ((edgeL1Qz * 2 + edgeReadyDz) * 4 + (edgeL1Qx * 2 + edgeReadyDx)));
        var edgeSet = new HashSet<long>(fullResident);
        edgeSet.Remove(edgeL1);
        edgeSet.Remove(edgeMissingL0);
        var (emittedEdge, fbEdge, _) = RunSelect(
            k => !edgeSet.Contains(k) ? 0 : (k == edgeL2 ? edgeL2SparseMask : LodShadowMapMath.AllClusterCellsMask),
            edgeCenterX, centerZ, quarterStandIns: true);
        c.True(!emittedEdge.Any(e => e.Key == edgeL2), "clipped out-of-box cells never trigger an L2 fallback that fills no in-box gap");
        c.True(emittedEdge.Any(e => e.Key == edgeReadyL0), "ready in-box L0 caster at box edge is preserved");
        c.Eq(0, fbEdge, "non-filling box-edge L2 is not counted as a fallback");

        // 5f. Nested L1 partial fallback trimmed at L2: two L0s missing under a straddling L1 whose
        //     clusters populate only one of those two quarters, while parent L2 is fully populated ->
        //     L2 fills the quarter cleanly and trims out the nested L1 partial draw for exact 1x coverage.
        long straddleL2 = LodWorld.ParentKey(straddlingParent);
        int straddleL1Qx = LodWorld.KeySx(straddlingParent) & 1, straddleL1Qz = LodWorld.KeySz(straddlingParent) & 1;
        long straddleMissA = LodWorld.ChildKey(straddlingParent, 0, 0);
        long straddleMissB = LodWorld.ChildKey(straddlingParent, 1, 0);
        var missingTwoStraddle = new HashSet<long>(fullResident);
        missingTwoStraddle.Remove(straddleMissA);
        missingTwoStraddle.Remove(straddleMissB);
        int partialL1Mask = LodShadowMapMath.QuarterClusterCellsMask(0, 0); // populates ONLY missA's quarter, not missB's
        var (emittedNestedTrim, _, _) = RunSelect(
            k => !missingTwoStraddle.Contains(k) ? 0 : (k == straddlingParent ? partialL1Mask : LodShadowMapMath.AllClusterCellsMask),
            centerX, centerZ, quarterStandIns: true);
        var covNestedTrim = CountL0Coverage(emittedNestedTrim);
        c.Eq(0, covNestedTrim.Values.Count(v => v != 1), "nested L1 partial fallback trimmed by full L2 quarter achieves exact 1x coverage");
        c.True(!emittedNestedTrim.Any(e => e.Key == straddlingParent), "fully overlapped nested L1 partial draw is trimmed out by L2");
        c.True(emittedNestedTrim.Any(e => e.Key == straddleL2 && e.Quarters == LodStandInPolicy.QuarterBit(straddleL1Qx, straddleL1Qz)),
            "parent L2 draws the uncovered L1 quarter");

        // 6. Empty ocean region: 0 draws and 0 partial fallbacks (no false fallback noise).
        var (emittedEmpty, fbEmpty, _) = RunSelectAllQuarters(_ => false, centerX, centerZ, quarterStandIns: true);
        c.Eq(0, emittedEmpty.Count, "empty ocean emits zero draws");
        c.Eq(0, fbEmpty, "empty ocean records zero partial fallbacks");

        // 7. Box crossing world coordinate zero (0, 0): clamps to unsigned coords >= 0 with zero invalid/wrapped keys.
        var (originEmitted, _, _) = RunSelectAllQuarters(
            k =>
            {
                int sx = LodWorld.KeySx(k), sz = LodWorld.KeySz(k);
                return sx >= 0 && sz >= 0 && sx <= 100 && sz <= 100;
            },
            100.0, 100.0, quarterStandIns: true);
        c.True(originEmitted.Count > 0 && originEmitted.All(e => LodWorld.KeySx(e.Key) >= 0 && LodWorld.KeySz(e.Key) >= 0),
            "shadow box crossing world origin clamps cleanly to non-negative section coordinates");

        // 8. Source pin: LodTerrainRenderer.LodShadowMap.cs gates SelectSections via opaque.Contains + builder.CanAddClusterMask + quarter masks.
        string shadowMapCs = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.LodShadowMap.cs"));
        c.True(shadowMapCs.Contains("opaque.Contains(key)", StringComparison.Ordinal)
                && shadowMapCs.Contains("builder.CanAddClusterMask(section)", StringComparison.Ordinal)
                && shadowMapCs.Contains("LodShadowMapMath.SelectSections(", StringComparison.Ordinal)
                && shadowMapCs.Contains("quarters: quarters", StringComparison.Ordinal),
            "LodTerrainRenderer.LodShadowMap gates SelectSections through opaqueSections + CanAddClusterMask and forwards quarter masks");
    }

    struct TestShadowSink : LodShadowMapMath.IShadowSectionSink
    {
        readonly System.Func<long, int> availableCells;
        internal readonly List<(long Key, int Quarters)> Emitted;
        internal readonly Dictionary<long, int> Queries;

        internal TestShadowSink(System.Func<long, int> availableCells)
        {
            this.availableCells = availableCells;
            Emitted = new List<(long, int)>();
            Queries = new Dictionary<long, int>();
        }

        public int AvailableCellsMask(long key)
        {
            Queries[key] = Queries.TryGetValue(key, out int prev) ? prev + 1 : 1;
            return availableCells(key);
        }

        public bool Add(long key, int quarters)
        {
            Emitted.Add((key, quarters));
            return true;
        }
    }

    /// <summary>
    /// Unified terrain and cloud shadows inside Vintage Story's world shaders (0.5.3-dev.52):
    /// VanillaShadowShaderPatcher injects into all 7 allowlisted world programs using real game
    /// includes, combines shadows with min() before face shading, torches and fog, and matches
    /// cached LOD terrain at the seam via vhSeamTerrainShadow and vhLocalWeatherDim.
    /// scripts/vanilla-shadow-check.py compiles and exercises the patched real shaders in OpenGL.
    /// </summary>
    static void OnVanillaTerrain(Check c)
    {
        string root = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons");
        string finish = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaderincludes", "lodsurfacefinish.fsh"));
        string patcherSrc = File.ReadAllText(Path.Combine(root, "src", "Render", "VanillaShadowShaderPatcher.cs")).Replace("\r\n", "\n");
        string vanillaShadowsSrc = File.ReadAllText(Path.Combine(root, "src", "Render", "LodTerrainRenderer.VanillaShadows.cs")).Replace("\r\n", "\n");
        string mainSrc = File.ReadAllText(Path.Combine(root, "src", "Render", "LodTerrainRenderer.cs")).Replace("\r\n", "\n");

        // Local weather dimming math: exact remaining cloud depth so ambient + cloud shadow match far LOD.
        var baseMod = Modifier(1f, 1f, 1f, 1f, 1f, 1f);
        var clearMods = new List<KeyValuePair<string, Vintagestory.API.Common.AmbientModifier>>
        {
            new("sunglow", Modifier(1f, 0.9f, 0.8f, 0.5f, 1f, 0f)),
            new("blackfogincaves", Modifier(0f, 0f, 0f, 1f, 0.1f, 1f)),
        };
        c.Near(0.0, LodSteadyFogColour.LocalWeatherDimming(baseMod, clearMods), 1e-5,
            "caves and clear skies contribute zero weather dimming to outdoor cloud shadows");
        var stormMods = new List<KeyValuePair<string, Vintagestory.API.Common.AmbientModifier>>(clearMods)
        {
            new("weather", Modifier(1f, 1f, 1f, 0f, 0.6f, 1f)),
        };
        float dim = LodSteadyFogColour.LocalWeatherDimming(baseMod, stormMods);
        c.Near(0.4, dim, 1e-5, "a 60% weather scene brightness measures as 40% local weather dimming");
        float rem = LodSteadyFogColour.RemainingCloudDepth(0.55f, dim);
        c.Near(0.45, (1f - dim) * (1f - rem), 1e-5,
            "local weather ambient times remaining cloud shadow equals full steady cloud darkness");
        c.Eq(0f, LodSteadyFogColour.RemainingCloudDepth(0.55f, 0.65f),
            "when local weather already dims past cloud shadow depth, extra cloud shadow is zero");

        // Patch every real game shader on the installed game version (both 1.22.0 and 1.22.7).
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var includesField = typeof(Vintagestory.Client.NoObf.ShaderRegistry).GetField("includes", flags)!;
        var handleIncludes = typeof(Vintagestory.Client.NoObf.ShaderRegistry).GetMethod("HandleIncludes", flags)!;
        var collectUniforms = typeof(Vintagestory.Client.NoObf.ShaderProgram).GetMethod("collectUniformNames",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        string gameAssets = Path.Combine(GameAssemblies.GamePath, "assets", "game");
        var savedIncludes = includesField.GetValue(null);
        var incMap = new Dictionary<string, string>();
        foreach (string file in Directory.EnumerateFiles(Path.Combine(gameAssets, "shaderincludes"), "*", SearchOption.AllDirectories))
            incMap[Path.GetFileName(file)] = File.ReadAllText(file);

        try
        {
            includesField.SetValue(null, incMap);
            string[] requiredSamplers = ["vhShadowHeights", "vhFineShadowHeights", "vhCloudShadowBounds", "vhCloudShadowProjection"];
            string[] requiredUniforms = ["vhVanillaShadowsOn", "vhVanillaLiveCascades", "vhLowSun3d", "vhCameraY", "vhSunPos", "vhDirectShadow",
                "vhCloudFadeOn", "vhCloudShadowStrength", "vhCloudMixScale", "vhShadowWrap", "vhShadowSpan", "vhShadowReach",
                "vhSmallShadowShare", "vhFineShadowWrap", "vhFineShadowSpan", "vhFineShadowReach",
                "vhHorizonShadowReady", "vhVanillaCastReach", "vhVanillaShadowMatrix", "vhShadowSplitDebug", "vhSunDiscParams"];

            foreach (string passName in VanillaShadowShaderPatcher.TargetPrograms)
            {
                var dummy = new Vintagestory.Client.NoObf.ShaderProgram { PassName = passName };
                string rawVert = File.ReadAllText(Path.Combine(gameAssets, "shaders", passName + ".vsh"));
                string rawFrag = File.ReadAllText(Path.Combine(gameAssets, "shaders", passName + ".fsh"));
                string expandedVert = (string)handleIncludes.Invoke(null, [dummy, rawVert, null])!;
                string expandedFrag = (string)handleIncludes.Invoke(null, [dummy, rawFrag, null])!;

                c.True(VanillaShadowShaderPatcher.TryPatchVertex(expandedVert, out string patchedVert, out string vReason),
                    $"vertex patch succeeds for {passName} ({vReason})");
                c.True(VanillaShadowShaderPatcher.TryPatchFragment(expandedFrag, out string patchedFrag, out string fReason),
                    $"fragment patch succeeds for {passName} ({fReason})");
                c.True(patchedVert.All(ch => ch < 128) && patchedFrag.All(ch => ch < 128),
                    $"patched {passName} shaders remain pure ASCII (G10)");
                SunDiscHelpersOnce(c, patchedFrag, $"patched {passName}");
                ScannerHidesHorizonArray(c, patchedFrag, $"patched {passName}", true);
                c.True(patchedFrag.Contains("uniform /*by location*/ sampler2DArray vhHorizonShadowMap;", StringComparison.Ordinal),
                    $"patched {passName} hides the horizon array sampler from the engine scanner");
                if (passName == "chunkopaque")
                    c.True(patchedFrag.Contains("vhEarlyAlpha", StringComparison.Ordinal),
                        "chunkopaque discards transparent leaf-cutout pixels before shadow work");
                else
                    c.True(!patchedFrag.Contains("vhEarlyAlpha", StringComparison.Ordinal),
                        $"{passName} does not receive chunkopaque-only early alpha discard");

                c.True(patchedFrag.Contains(VanillaShadowShaderPatcher.GroundFlashLine, StringComparison.Ordinal)
                        && patchedFrag.IndexOf(VanillaShadowShaderPatcher.GroundFlashLine, StringComparison.Ordinal)
                            < patchedFrag.IndexOf("vec4 outcolor = applyFog(rgbaPixel, fogAmount);", StringComparison.Ordinal)
                                + 400,
                    $"{passName} adds distant lightning's ground glow before fog (dev.90: light spills into vanilla terrain)");
                c.True(patchedFrag.Contains($"uniform vec4 vhGroundFlashes[{StormLightning.MaxGroundFlashes}];", StringComparison.Ordinal),
                    $"{passName} holds every lit spot");
                var names = new HashSet<string>();
                collectUniforms.Invoke(dummy, [patchedVert, names]);
                collectUniforms.Invoke(dummy, [patchedFrag, names]);
                foreach (string u in new[] { "vhGroundFlashCount", "vhGroundFlashColour", "vhGroundFlashPerLight" })
                    c.True(names.Contains(u), $"patched {passName} exposes uniform {u}");
                foreach (string u in requiredUniforms)
                    c.True(names.Contains(u), $"patched {passName} exposes uniform {u}");
                foreach (string s in requiredSamplers)
                    c.True(names.Contains(s) && dummy.textureLocations.ContainsKey(s),
                        $"patched {passName} registers sampler {s} with its own texture unit");
                int shadowFarUnit = dummy.textureLocations.TryGetValue("shadowMapFar", out int sf) ? sf : -1;
                foreach (string s in requiredSamplers)
                    c.True(dummy.textureLocations[s] != shadowFarUnit,
                        $"patched {passName} sampler {s} does not share a unit with shadowMapFar");
            }
        }
        finally
        {
            includesField.SetValue(null, savedIncludes);
        }

        // Verify march parity and min() lighting composition between vanilla injection and LOD terrain.
        string[] sharedMarch =
        [
            "const float vhCoarseSteps[12] = float[12](",
            "12.0, 17.4, 25.23, 36.58, 53.05, 76.92, 111.53, 161.72, 234.49, 340.01, 493.02, 714.88);",
            "for (int vhStep = vhStartStep; vhStep < 12; vhStep++)",
            "smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, length(vhAt + vhLodShadowOffset.xz))",
            "(vhLand - vhRay) / 6.0",
            "for (int vhFineStep = 0; vhFineStep < 8; vhFineStep++)", "float vhNear = 2.0;", "vhNear *= 1.55;",
            "(vhLand - vhRay) / 2.0",
            "1.0 - smoothstep(0.85 * vhShadowReach, vhShadowReach, vhFromCamera)",
            "(1.0 - smoothstep(0.85 * vhFineShadowReach, vhFineShadowReach, vhFromCamera))",
        ];
        foreach (string step in sharedMarch)
            c.True(finish.Contains(step, StringComparison.Ordinal) && patcherSrc.Contains(step, StringComparison.Ordinal),
                "vanilla world shaders and cached LOD terrain march shadows alike: " + step);
        c.True(!finish.Contains("max(12.0, vhLodShadowFade.x - vhBoxDist)", StringComparison.Ordinal),
            "LOD coarse march uses fixed step rungs rather than shifting phase continuously with vhBoxDist");
        c.True(finish.Contains("vhHorizonShadowReady == 1", StringComparison.Ordinal)
                && patcherSrc.Contains("vhHorizonShadowReady == 1 && !vhCheckGame", StringComparison.Ordinal)
                && patcherSrc.Contains("float vhSkipZ = min(vhLegacySkipZ, vhCylSkipZ);", StringComparison.Ordinal)
                && patcherSrc.Contains(VanillaShadowShaderPatcher.LodDepthSpanToken, StringComparison.Ordinal)
                && patcherSrc.Contains("LodShadowMapMath.DepthHalfBlocks", StringComparison.Ordinal),
            "both LOD and vanilla support 1-tap horizon mountain shadows and tapered 2D-cylinder depth-skip on near vanilla");
        c.True(finish.Contains("vhHorizonBoxFade = smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, vhBoxDist);", StringComparison.Ordinal)
                && patcherSrc.Contains("vhHorizonBoxFade = smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, vhBoxDist);", StringComparison.Ordinal)
                && finish.Contains("vhShadowed = mix(vhHorizonFarShadow, vhHorizonFullShadow, vhHorizonNearBlend);", StringComparison.Ordinal)
                && patcherSrc.Contains("float vhFullTarget = vhLowSunHorizon == 1 ? mix(1.0 - vhVanillaCov, vhHorizonNearBlend, vhSun3dFade) : vhHorizonNearBlend;", StringComparison.Ordinal)
                && patcherSrc.Contains("if (vhLowSunHorizon == 1) vhHorizonBoxFade *= vhSun3dFade;", StringComparison.Ordinal)
                && patcherSrc.Contains("float vhSun3dFade = vhLowSun3d == 1 ? 1.0 : smoothstep(0.03, 0.08, vhSunPos.y);", StringComparison.Ordinal)
                && patcherSrc.Contains("vhShadow3d = (1.0 - vhLit) * vhSun3dFade * vhSmallShadowShare;", StringComparison.Ordinal)
                && !patcherSrc.Contains("smoothstep(0.015, 0.03, vhSunPos.y)", StringComparison.Ordinal)
                && patcherSrc.Contains("vhShadowed = mix(vhHorizonFarShadow, vhHorizonFullShadow, vhFullTarget);", StringComparison.Ordinal),
            "vanilla world shaders share the spatial horizon handoff and preserve full fine fallback through sunrise");
        c.True(finish.Contains("vhHorizonFullShadow = vhSampleHorizonShadow(vhHorizonFull, yLevel, 0.5, 3.0);", StringComparison.Ordinal)
                && patcherSrc.Contains("vhHorizonFullShadow = vhSampleHorizonShadow(vhHorizonFull, vhYLevel, 0.5, 3.0);", StringComparison.Ordinal)
                && finish.Contains("float vhHorizonFarShadow = vhSampleHorizonShadow(vhHorizonFar, yLevel, 1.0, 4.0);", StringComparison.Ordinal)
                && patcherSrc.Contains("float vhHorizonFarShadow = vhSampleHorizonShadow(vhHorizonFar, vhYLevel, 1.0, 4.0);", StringComparison.Ordinal)
                && patcherSrc.Contains("if (vhSunDiscParams.y <= 0.0) return clamp((vhTex.x * 4096.0 - (y + bias)) / ramp, 0.0, 1.0);", StringComparison.Ordinal),
            "both LOD and vanilla share the dev.19 full-horizon ceiling threshold (+0.5 / 3.0) and far one (+1.0 / 4.0), exact at radius 0");
        c.True(finish.Contains("vhShadowed = mix(max(vhShadowed, vhShadow3d), max(vhHorizonFullShadow, vhWallShadow), vhHorizonBoxFade);", StringComparison.Ordinal)
                && finish.Contains("vhShadowed = max(vhShadowed, mix(vhShadow3d, vhWallShadow, vhWallFade));", StringComparison.Ordinal)
                && finish.Contains("smoothstep(0.0, 0.05, -dot(normal, vhSun))", StringComparison.Ordinal)
                && finish.Contains("abs(normal.y) < 0.5", StringComparison.Ordinal)
                && !finish.Contains("smoothstep(400.0, 480.0, vhFromCamera)", StringComparison.Ordinal),
            "LOD terrain blends packed solid back-facing wall self-shadow only at the 3D-map far endpoint with ascending smoothstep and no 3D-off distance ring");
        c.True(patcherSrc.Contains("vhShadowed = mix(max(vhShadowed, vhShadow3d), vhHorizonFullShadow, vhHorizonBoxFade);", StringComparison.Ordinal)
                && !patcherSrc.Contains("vhWallShadow", StringComparison.Ordinal),
            "vanilla world shaders keep the horizon-only endpoint without a generic wall term");
        c.True(finish.Contains("float vhNearOccluderBox = length(worldPos.xz + vhSunDir * 48.0 + vhLodShadowOffset.xz);", StringComparison.Ordinal)
                && patcherSrc.Contains("float vhNearOccluderBox = length(vhWorldPos.xz + vhSunDir * 48.0 + vhLodShadowOffset.xz);", StringComparison.Ordinal),
            "both LOD and vanilla advance the horizon near-blend by the 48-block occluder offset");
        string horizonVsh = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaders", "lodhorizonshadow.vsh"));
        string horizonFsh = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaders", "lodhorizonshadow.fsh"));
        c.True(horizonVsh.All(ch => ch < 128) && horizonFsh.All(ch => ch < 128)
                && horizonFsh.Contains("vhHeightField", StringComparison.Ordinal)
                && horizonFsh.Contains("texelFetch", StringComparison.Ordinal)
                && horizonFsh.Contains("vhHorizonDiscMode", StringComparison.Ordinal)
                && horizonFsh.Contains("if (vhSunRise * t > 384.0) break;", StringComparison.Ordinal)
                && horizonFsh.Contains("float climbFar = vhSunRise * (t + 4.0);", StringComparison.Ordinal)
                && horizonFsh.Contains("fullCeil = max(fullCeil, farCeil);", StringComparison.Ordinal)
                && horizonFsh.Contains("float baseY = h0 + 2.0;", StringComparison.Ordinal)
                && horizonFsh.Contains("float sFull = (h - baseY) / t;", StringComparison.Ordinal)
                && horizonFsh.Contains("float scFull = h - 0.005 * t;", StringComparison.Ordinal)
                && !horizonFsh.Contains("vhLodCenterRel", StringComparison.Ordinal)
                && LodTerrainRenderer.HorizonShadowMapResolution == 1024,
            "lodhorizonshadow shaders are pure ASCII, sweep via texelFetch at 1024x1024, keep dev.56 +4 / 384 point mode, and bake two (H, d) blocker pairs in disc mode");

        c.True(finish.Contains("float vhDirectShadow = mix(vhSeamTerrainShadow, vhFarDirectShadow, vhSteady);", StringComparison.Ordinal)
                && finish.Contains("mix(vhClearCap, vhCloudCap, vhCloudMix)", StringComparison.Ordinal)
                && finish.Contains("shade = min(shade, vhCombinedCap);", StringComparison.Ordinal)
                && patcherSrc.Contains("vhClearCap = min(vhClearCap, (1.0 - vhHillDark) * vhHillFace);", StringComparison.Ordinal)
                && patcherSrc.Contains("b = mix(vhClearCap, vhCloudCap, vhCloudMix);", StringComparison.Ordinal)
                && patcherSrc.Contains("float vhFineShare = vhSmallShadowShare * (1.0 - vhVanillaCov);", StringComparison.Ordinal),
            "both sides blend clear-sky and overcast caps monotonically, suppress fine blobs inside vanilla's shadow range, and match at the seam");

        string gameLight = File.ReadAllText(Path.Combine(gameAssets, "shaderincludes", "fogandlight.fsh"));
        c.True(gameLight.Contains("shadowIntensity * totalFar * shadowCoordsFar.w * 0.5", StringComparison.Ordinal)
                && LodTerrainRenderer.GameShadowDarkness == 0.5f
                && vanillaShadowsSrc.Contains("GameShadowDarkness * EffectiveMapShadowIntensity()", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("blend = cloudSunFade;", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("weatherLighting ? steadyWeatherBlend * cloudKeep : 0f;", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("bool active = terrainOn || cloudFade || weatherLighting;", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("SetUniform(program, \"vhCloudMixScale\", cloudMixScale);", StringComparison.Ordinal)
                && patcherSrc.Contains("if (vhSteadyWeatherOn == 1) ambientColor = vhSeamAmbient;", StringComparison.Ordinal)
                && patcherSrc.Contains("vhCloudMix = clamp(vhSunCloudBlocked * vhCloudMixScale * vhOpenSky, 0.0, 1.0);", StringComparison.Ordinal)
                && !File.Exists(Path.Combine(root, "assets", "dodenslandscapes", "shaders", "lodvanillashadow.fsh")),
            "seam darkness matches fogandlight.fsh, aligns steady-weather and cloud-mix sun ramps, weights mix by open sky, activates on cloudFade, and removes the retired overlay shader");

        c.True(mainSrc.Contains("        RegisterRainShaftStage();\n        RegisterVanillaShadowStage();\n", StringComparison.Ordinal)
                && mainSrc.Contains("        LoadRainShaftShaders();\n        LoadVanillaShadowShader();\n", StringComparison.Ordinal)
                && mainSrc.Contains("        UnregisterRainShaftStage();\n        UnregisterVanillaShadowStage();\n", StringComparison.Ordinal),
            "vanilla shadow shader patcher follows the renderer lifecycle");

        VanillaShadowFreshness(c, gameLight, patcherSrc, vanillaShadowsSrc);
        LowSunShadows(c, patcherSrc, vanillaShadowsSrc);
    }

    static void VanillaShadowFreshness(Check c, string gameLight, string patcherSrc, string vanillaShadowsSrc)
    {
        // 1. Live-cascade witness matrix (keyed strictly on quality and current-frame completion so
        //    low-sun forced passes with shader DropShadowIntensity == 0 still qualify).
        c.Eq(0, LodTerrainRenderer.VanillaShadowLiveCascades(1, -1, -1, 1),
            "cold start before ShadowFarDone reports 0 live cascades");
        c.Eq(0, LodTerrainRenderer.VanillaShadowLiveCascades(0, 5, 5, 5),
            "shadow quality 0 reports 0 live cascades even with current stamps");
        c.Eq(1, LodTerrainRenderer.VanillaShadowLiveCascades(1, 5, -1, 5),
            "quality 1 with current far stamp reports 1 live cascade");
        c.Eq(1, LodTerrainRenderer.VanillaShadowLiveCascades(1, 5, 5, 5),
            "quality 1 never reports 2 cascades even if near stamp matches");
        foreach (int q in new[] { 2, 3, 4 })
        {
            c.Eq(2, LodTerrainRenderer.VanillaShadowLiveCascades(q, 5, 5, 5),
                $"quality {q} with current far and near stamps reports 2 live cascades");
            c.Eq(1, LodTerrainRenderer.VanillaShadowLiveCascades(q, 5, 4, 5),
                $"quality {q} with missing near completion reports only 1 cascade so SHADOWQUALITY > 1 falls back");
        }
        // Live -> skipped (rain/fog/dusk cutoff) -> live across consecutive frames.
        c.Eq(2, LodTerrainRenderer.VanillaShadowLiveCascades(2, 10, 10, 10),
            "live frame 10 reports 2 cascades");
        c.Eq(0, LodTerrainRenderer.VanillaShadowLiveCascades(2, 10, 10, 11),
            "frame 11 without new ShadowFarDone completion reports 0");
        c.Eq(0, LodTerrainRenderer.VanillaShadowLiveCascades(2, 10, 10, 12),
            "skipped frame 12 reports 0 cascades");
        c.Eq(2, LodTerrainRenderer.VanillaShadowLiveCascades(2, 13, 13, 13),
            "recovered frame 13 reports 2 cascades");
        // Quality 0 -> 1 -> 2 -> 1 transitions and world rejoin reset.
        c.Eq(0, LodTerrainRenderer.VanillaShadowLiveCascades(0, 20, 20, 20), "quality 0 reports 0");
        c.Eq(1, LodTerrainRenderer.VanillaShadowLiveCascades(1, 21, 20, 21), "quality 0->1 reports 1");
        c.Eq(2, LodTerrainRenderer.VanillaShadowLiveCascades(2, 22, 22, 22), "quality 1->2 reports 2");
        c.Eq(1, LodTerrainRenderer.VanillaShadowLiveCascades(1, 23, 22, 23), "quality 2->1 reports 1");
        c.Eq(0, LodTerrainRenderer.VanillaShadowLiveCascades(2, -1, -1, 0),
            "unregistered/rejoined world with -1 stamps reports 0 even at frame 0");

        // 2. Patcher contract: required anchors fail open, optional loop guards degrade safely,
        //    and non-map weather-free lighting terms stay untouched.
        c.True(VanillaShadowShaderPatcher.TryPatchFragment(gameLight, out string patchedLight, out string reason),
            $"fogandlight.fsh patches cleanly ({reason})");
        c.True(patchedLight.Contains("bool vhVanillaMapOk = (vhVanillaShadowsOn == 0 && vhLowSunFloor == 0.0) || vhVanillaLiveCascades >= 2;", StringComparison.Ordinal)
                && patchedLight.Contains("bool vhVanillaMapOk = (vhVanillaShadowsOn == 0 && vhLowSunFloor == 0.0) || vhVanillaLiveCascades >= 1;", StringComparison.Ordinal)
                && patchedLight.Contains("if (vhVanillaMapOk && shadowCoordsFar.w > 0)", StringComparison.Ordinal)
                && patchedLight.Contains("if (vhVanillaMapOk && shadowCoordsNear.w > 0)", StringComparison.Ordinal)
                && patchedLight.Contains("(vhVanillaMapOk ? max((vhSteadyWeatherOn == 1 ? vhSeamShadowIntensity : shadowIntensity), vhLowSunFloor) : 0.0) * totalFar", StringComparison.Ordinal)
                && patchedLight.Contains("(vhVanillaMapOk ? max((vhSteadyWeatherOn == 1 ? vhSeamShadowIntensity : shadowIntensity), vhLowSunFloor) : 0.0) * totalNear", StringComparison.Ordinal)
                && patchedLight.Contains("float vhVanillaCov = vhVanillaMapOk ? clamp(shadowCoordsFar.w + shadowCoordsNear.w, 0.0, 1.0) : 0.0;", StringComparison.Ordinal)
                && patchedLight.Contains("float vhVanillaCov = vhVanillaMapOk ? clamp(shadowCoordsFar.w, 0.0, 1.0) : 0.0;", StringComparison.Ordinal),
            "patched getBrightnessFromShadowMap gates far/near loops, low-sun map intensity terms, and coverage on vhVanillaMapOk");
        int normalFnAt = patchedLight.IndexOf("float getBrightnessFromNormal(", StringComparison.Ordinal);
        c.True(normalFnAt > 0
                && !patchedLight[normalFnAt..].Contains("vhVanillaMapOk", StringComparison.Ordinal)
                && !patchedLight[normalFnAt..].Contains("vhLowSunFloor", StringComparison.Ordinal),
            "daylight boost, normal floor, and water specular stay on stock/steady intensity without low-sun boost or freshness gating");
        c.True(patchedLight.Contains("#if SHADOWQUALITY == 0\n\treturn clamp(vhApplyWorldShadows(1.0, 0.0,", StringComparison.Ordinal),
            "SHADOWQUALITY == 0 path remains intact");

        // Missing required anchors fail open instead of enabling a half-patched shader.
        c.True(!VanillaShadowShaderPatcher.TryPatchFragment(
                gameLight.Replace("float totalFar = 9.0;", "float totalFar = 0.0;", StringComparison.Ordinal),
                out _, out _),
            "missing totalFar init anchor fails open");
        c.True(!VanillaShadowShaderPatcher.TryPatchFragment(
                gameLight.Replace("shadowIntensity * totalFar", "shadowIntensity * farVal", StringComparison.Ordinal),
                out _, out _),
            "missing far intensity anchor fails open");
        c.True(!VanillaShadowShaderPatcher.TryPatchFragment(
                gameLight.Replace("shadowIntensity * totalNear", "shadowIntensity * nearVal", StringComparison.Ordinal),
                out _, out _),
            "missing near intensity anchor fails open");

        // Missing optional loop-guard anchors still succeed and still zero the map intensity terms.
        string noLoopGuards = gameLight
            .Replace("if (shadowCoordsFar.w > 0)", "if (shadowCoordsFar.w >= 0.0001)", StringComparison.Ordinal)
            .Replace("if (shadowCoordsNear.w > 0)", "if (shadowCoordsNear.w >= 0.0001)", StringComparison.Ordinal);
        c.True(VanillaShadowShaderPatcher.TryPatchFragment(noLoopGuards, out string patchedNoGuards, out _)
                && patchedNoGuards.Contains("(vhVanillaMapOk ? max((vhSteadyWeatherOn == 1 ? vhSeamShadowIntensity : shadowIntensity), vhLowSunFloor) : 0.0) * totalFar", StringComparison.Ordinal)
                && patchedNoGuards.Contains("(vhVanillaMapOk ? max((vhSteadyWeatherOn == 1 ? vhSeamShadowIntensity : shadowIntensity), vhLowSunFloor) : 0.0) * totalNear", StringComparison.Ordinal),
            "optional loop-guard miss still succeeds with safe zeroed map strength");

        // 3. Witness registration lifecycle and fail-open bind ordering.
        c.True(LodTerrainRenderer.LowSunBeforeRestoreOrder < 0.0
                && LodTerrainRenderer.ShadowDoneWitnessOrder > 1.0
                && vanillaShadowsSrc.Contains("EnumRenderStage.Before", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("EnumRenderStage.ShadowFarDone", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("EnumRenderStage.ShadowNearDone", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("UnregisterRenderer(lowSunBeforeRestore, EnumRenderStage.Before)", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("UnregisterRenderer(shadowFarDoneWitness, EnumRenderStage.ShadowFarDone)", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("UnregisterRenderer(shadowNearDoneWitness, EnumRenderStage.ShadowNearDone)", StringComparison.Ordinal),
            "Before pre-restore (< 0.0) and ShadowFarDone/ShadowNearDone (> 1.0) callbacks register and unregister cleanly");

        int clearOnAt = vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhVanillaShadowsOn\", 0);", StringComparison.Ordinal);
        int clearSteadyAt = vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhSteadyWeatherOn\", 0);", StringComparison.Ordinal);
        int clearLiveAt = vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhVanillaLiveCascades\", 0);", StringComparison.Ordinal);
        int clearLowSunAt = vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhLowSunFloor\", 0f);", StringComparison.Ordinal);
        int clearHorizonAt = vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhLowSunHorizon\", 0);", StringComparison.Ordinal);
        int clear3dAt = vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhLowSun3d\", 0);", StringComparison.Ordinal);
        int clearFlashAt = vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhGroundFlashCount\", 0);", StringComparison.Ordinal);
        int bindMethodAt = vanillaShadowsSrc.IndexOf("void BindVanillaShadowUniforms(ShaderProgramBase program)", StringComparison.Ordinal);
        int clearCallAt = vanillaShadowsSrc.IndexOf("ClearVanillaWorldEnableUniforms(program);", Math.Max(0, bindMethodAt), StringComparison.Ordinal);
        int firstSamplerAt = vanillaShadowsSrc.IndexOf("AssignSamplerUnit(program, \"vhShadowHeights\");", StringComparison.Ordinal);
        int rollbackAt = vanillaShadowsSrc.IndexOf("BindVanillaWorldWithRollback(", StringComparison.Ordinal);
        int shadowBindAt = vanillaShadowsSrc.IndexOf("BindVanillaShadowUniforms(s.Program)", rollbackAt > 0 ? rollbackAt : 0, StringComparison.Ordinal);
        int lightningAt = vanillaShadowsSrc.IndexOf("ApplyGroundLightning(s.Program, vanilla: true)", shadowBindAt > 0 ? shadowBindAt : 0, StringComparison.Ordinal);
        int bindTexAt = vanillaShadowsSrc.IndexOf("BindHorizonSamplerArray(program, horizon);", StringComparison.Ordinal);
        int assignHorizonAt = vanillaShadowsSrc.IndexOf("        AssignHorizonSamplerUnit(program);", StringComparison.Ordinal);
        int offGateAt = vanillaShadowsSrc.IndexOf("if (!VanillaTerrainShadowsEnabled)", Math.Max(0, bindMethodAt), StringComparison.Ordinal);
        c.True(assignHorizonAt > firstSamplerAt && assignHorizonAt < offGateAt && firstSamplerAt > 0,
            "the vanilla binder assigns the hidden horizon array sampler's unit by location before any early return");
        int enableOnAt =vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhVanillaShadowsOn\", 1);", StringComparison.Ordinal);
        int enableSteadyAt = vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhSteadyWeatherOn\", weatherLighting ? 1 : 0);", StringComparison.Ordinal);
        c.True(clearOnAt > 0 && clearSteadyAt > clearOnAt && clearLiveAt > clearSteadyAt
                && clearLowSunAt > clearLiveAt && clearHorizonAt > clearLowSunAt && clear3dAt > clearHorizonAt && clearFlashAt > clear3dAt
                && clearCallAt > bindMethodAt && firstSamplerAt > clearCallAt && bindMethodAt > lightningAt
                && shadowBindAt > rollbackAt && lightningAt > shadowBindAt && bindTexAt > firstSamplerAt
                && vanillaShadowsSrc.Contains("static s => s.Self.RollbackVanillaWorldShadows(s.Program),", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("try { ClearVanillaWorldEnableUniforms(program); }", StringComparison.Ordinal)
                && enableSteadyAt > bindTexAt && enableOnAt > enableSteadyAt
                && vanillaShadowsSrc.Contains("finally\n        {\n            GL.ActiveTexture((TextureUnit)prevActive);\n        }", StringComparison.Ordinal),
            "BindVanillaWorldShadows clears all enable/lowsun/flash flags before sampler writes and fallible work, rolls back on throw, restores ActiveTexture in finally, and enables shadows only after all binds succeed");

        // 4. Patcher hook failure path: a throwing bind callback drops the failed program from activeProgramIds.
        var patcher = new VanillaShadowShaderPatcher();
        var privateInstance = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var activeIdsField = typeof(VanillaShadowShaderPatcher).GetField("activeProgramIds", privateInstance)!;
        var onUseField = typeof(VanillaShadowShaderPatcher).GetField("onShaderUse", privateInstance)!;
        var onAfterUse = typeof(VanillaShadowShaderPatcher).GetMethod("OnAfterShaderUse", privateInstance)!;
        var dummyProg = new Vintagestory.Client.NoObf.ShaderProgram { PassName = "chunkopaque", ProgramId = 4242 };
        var activeIds = (HashSet<int>)activeIdsField.GetValue(patcher)!;
        activeIds.Add(dummyProg.ProgramId);
        int calls = 0;
        onUseField.SetValue(patcher, (Action<Vintagestory.Client.NoObf.ShaderProgramBase>)(_ =>
        {
            calls++;
            if (calls == 2) throw new InvalidOperationException("injected bind fault");
        }));
        onAfterUse.Invoke(patcher, [dummyProg]);
        c.True(calls == 1 && activeIds.Contains(dummyProg.ProgramId),
            "successful bind keeps program active");
        onAfterUse.Invoke(patcher, [dummyProg]);
        c.True(calls == 2 && !activeIds.Contains(dummyProg.ProgramId),
            "bind exception removes failed program from active set");
        onAfterUse.Invoke(patcher, [dummyProg]);
        c.Eq(2, calls, "dropped program is not invoked on later frames");
    }

    static void LowSunShadows(Check c, string patcherSrc, string vanillaShadowsSrc)
    {
        // 1. Curve monotonicity: max(vanilla, floor) must never dip as sun climbs from -2.25 to 30 deg.
        foreach (float peak in new[] { 0.45f, 0.80f, 1.00f })
        {
            float prev = -1f;
            bool monotonic = true;
            for (int step = 0; step <= 129; step++)
            {
                float deg = -2.25f + step * 0.25f;
                float sunY = MathF.Sin(deg * MathF.PI / 180f);
                float vanilla = Math.Clamp(2.5f * sunY, 0f, 1f);
                if (vanilla < 0.12f) vanilla = 0f;
                float floor = LowSunShadowMath.RawSolarFloor(sunY, peak);
                float combined = Math.Max(vanilla, floor);
                if (combined + 1e-6f < prev) monotonic = false;
                prev = combined;
            }
            c.True(monotonic, $"low-sun floor peak {peak:0.00} stays strictly monotonic from -2.25 to 30 deg");
        }

        // dev.56 emergence checkpoints: 0 at and below -2.25 deg, half way at the ramp's sine midpoint,
        // full strength from +1.5 deg and flat above (the dev.55 plateau, now reached sooner).
        static float SinDeg(float deg) => MathF.Sin(deg * MathF.PI / 180f);
        c.True(Math.Abs(LowSunShadowMath.EmergenceStartSunY + SinDeg(2.25f)) < 1e-6f
                && Math.Abs(LowSunShadowMath.ShadowSunMinY - SinDeg(1.5f)) < 1e-6f,
            "emergence runs from -sin(2.25 deg) to sin(1.5 deg)");
        c.True(LowSunShadowMath.RawSolarFloor(SinDeg(-2.25f), 0.80f) < 1e-6f, "floor is 0 at -2.25 deg");
        c.Eq(0f, LowSunShadowMath.RawSolarFloor(SinDeg(-6f), 0.80f), "floor is 0 in twilight below -2.25 deg");
        float midY = 0.5f * (LowSunShadowMath.EmergenceStartSunY + LowSunShadowMath.ShadowSunMinY);
        c.True(Math.Abs(LowSunShadowMath.RawSolarFloor(midY, 0.80f) - 0.40f) < 1e-4f, "ramp midpoint gives half the 0.80 peak");
        float atHorizon = LowSunShadowMath.RawSolarFloor(0f, 0.80f);
        c.True(atHorizon > 0.45f && atHorizon < 0.58f,
            $"the sun's centre on the horizon already gives part of the floor (got {atHorizon:0.000})");
        float atMinus1 = LowSunShadowMath.RawSolarFloor(SinDeg(-1f), 0.80f);
        c.True(atMinus1 > 0.15f && atMinus1 < 0.26f, $"-1 deg emerges gently (got {atMinus1:0.000})");
        c.True(Math.Abs(LowSunShadowMath.RawSolarFloor(SinDeg(1.5f), 0.80f) - 0.80f) < 1e-4f
                && Math.Abs(LowSunShadowMath.RawSolarFloor(SinDeg(2f), 0.80f) - 0.80f) < 1e-4f,
            "1.5 deg reaches the full 0.80 peak and it stays flat at 2 deg");
        c.True(Math.Abs(LowSunShadowMath.RawSolarFloor(SinDeg(5f), 0.45f) - 0.45f) < 1e-4f,
            "5 deg holds 0.45 peak");
        // Gentler than dev.55: the steepest 0.1 deg step is about half of the old 0.17..2 deg ramp's.
        float steepest = 0f;
        for (int step = 0; step < 60; step++)
        {
            float a = LowSunShadowMath.RawSolarFloor(SinDeg(-3f + step * 0.1f), 1f);
            float b = LowSunShadowMath.RawSolarFloor(SinDeg(-3f + (step + 1) * 0.1f), 1f);
            steepest = Math.Max(steepest, b - a);
        }
        c.True(steepest > 0.03f && steepest < 0.045f,
            $"steepest 0.1 deg emergence step stays gentle (got {steepest:0.0000}, dev.55 was ~0.082)");

        // Apparent sun: the game draws the disc at 50 * sunY - (Pos.Y - SeaLevel) / 10000 (SystemRenderSunMoon.cs:294)
        // with SunPosition = SunPositionNormalized * 50, so the normalized dip is (Pos.Y - SeaLevel) / 500000.
        c.Eq(500000f, LowSunShadowMath.ApparentDipDivisor, "apparent dip divisor is 50 * 10000");
        foreach ((float sunY, double playerY) in new[] { (0.01f, 360.0), (-0.02f, 30.0), (0.003f, 110.0), (0.0f, 2110.0) })
        {
            float gameDrawn = (50f * sunY - ((float)playerY - 110f) / 10000f) / 50f;
            float apparent = LowSunShadowMath.ApparentSunY(sunY, playerY, 110.0);
            c.True(Math.Abs(apparent - gameDrawn) < 1e-6f,
                $"apparent sun at Y {playerY} matches the game's drawn disc ({apparent:0.000000} vs {gameDrawn:0.000000})");
        }
        c.True(Math.Abs(LowSunShadowMath.ApparentSunY(0.01f, 360.0, 110.0) - 0.0095f) < 1e-6f,
            "250 blocks above sea level lowers the sun by 0.0005");
        c.True(Math.Abs(LowSunShadowMath.ApparentSunY(0.01f, 1e12, 110.0) - (0.01f - LowSunShadowMath.ApparentDipLimit)) < 1e-6f
                && LowSunShadowMath.ApparentSunY(0.01f, double.NaN, 110.0) == 0.01f
                && LowSunShadowMath.ApparentSunY(0.01f, double.PositiveInfinity, 110.0) == 0.01f,
            "apparent dip is clamped and non-finite heights add no dip");
        c.Eq(0f, LowSunShadowMath.EmergenceRamp(LowSunShadowMath.ApparentSunY(float.NaN, 110.0, 110.0)),
            "non-finite sun gives no emergence");

        // 2. Exact SystemRenderShadowMap fog penalty parity.
        c.Eq(0f, LowSunShadowMath.VanillaFogPenalty(null, null), "missing weather and serverambient yields 0 penalty");
        var lightServer = new Vintagestory.API.Common.AmbientModifier().EnsurePopulated();
        lightServer.FogDensity.Weight = 1f;
        lightServer.FogDensity.Value = 0.005f; // * 12 = 0.06; with weather == null, -0.1 + 0.06 <= 0
        c.Eq(0f, LowSunShadowMath.VanillaFogPenalty(null, lightServer),
            "absent weather preserves engine -0.1 baseline before serverambient");
        var lightWeather = new Vintagestory.API.Common.AmbientModifier().EnsurePopulated();
        lightWeather.FogDensity.Weight = 1f;
        lightWeather.FogDensity.Value = 0.005f;
        c.True(Math.Abs(LowSunShadowMath.VanillaFogPenalty(lightWeather, null) - 0.06f) < 1e-5f,
            "present weather overwrites -0.1 baseline (* 12)");
        lightWeather.FlatFogDensity.Weight = 1f;
        lightWeather.FlatFogDensity.Value = 0.01f;
        lightWeather.FlatFogYPos.Weight = 0.5f;
        lightWeather.FlatFogYPos.Value = 10f;
        c.True(Math.Abs(LowSunShadowMath.VanillaFogPenalty(lightWeather, lightServer) - 0.18f) < 1e-5f,
            "weather + positive flat fog + serverambient accumulate identically to SystemRenderShadowMap");
        lightWeather.FlatFogYPos.Value = -5f;
        c.True(Math.Abs(LowSunShadowMath.VanillaFogPenalty(lightWeather, lightServer) - 0.12f) < 1e-5f,
            "negative FlatFogYPos contributes zero flat-fog penalty");

        // 3. Sun vs moon selection (matches MoonLightStrength > SunLightStrength, including ties).
        c.True(LowSunShadowMath.IsSunSelected(0.5f, 0.5f), "sun/moon tie still selects sun");
        c.True(!LowSunShadowMath.IsSunSelected(0.3f, 0.31f), "moonLight > sunLight suppresses solar floor");
        float moonBlocked = LowSunShadowMath.WeatherWeightedSolarFloor(
            MathF.Sin(2f * MathF.PI / 180f), 0.80f, 0f, 0f, sunLightStrength: 0.2f, moonLightStrength: 0.4f);
        c.Eq(0f, moonBlocked, "moon takeover returns zero solar floor");

        // 4. Low-sun hold eligibility and fog continuity when no localized shadow recovery is available.
        float y2Deg = MathF.Sin(2f * MathF.PI / 180f);
        var q0 = LowSunShadowMath.EvaluateFrame(true, true, true, 0, 0f, y2Deg, 0.80f, 0f, 0f, 0.8f, 0.1f);
        c.True(!q0.ApplyAmbientHold && q0.AppliedFloor == 0f, "quality 0 never applies hold or floor");
        foreach (int q in new[] { 1, 2, 3, 4 })
        {
            var forced = LowSunShadowMath.EvaluateFrame(true, true, true, q, 0f, y2Deg, 0.80f, 0f, 0f, 0.8f, 0.1f);
            c.True(forced.ApplyAmbientHold && Math.Abs(forced.AppliedFloor - 0.80f) < 1e-4f,
                $"quality {q} at 2 deg clear sky forces ambient hold with 0.80 floor");
        }
        var noonRain = LowSunShadowMath.EvaluateFrame(
            true, true, true, 2, 0f, MathF.Sin(15f * MathF.PI / 180f), 0.80f, fogPenalty: 0.9f, steadyWeatherBlend: 0f, 0.8f, 0.1f);
        c.True(!noonRain.ApplyAmbientHold && noonRain.AppliedFloor == 0f,
            "noon rain without a localized cloud mask leaves skipped passes idle");
        var stockRunning = LowSunShadowMath.EvaluateFrame(
            true, true, true, 2, 0.22f, MathF.Sin(5f * MathF.PI / 180f), 0.80f, 0f, 0f, 0.9f, 0.1f);
        c.True(!stockRunning.ApplyAmbientHold && Math.Abs(stockRunning.AppliedFloor - 0.80f) < 1e-4f,
            "at 5 deg with stock passes already running, no hold is applied and full 0.80 contrast floor applies");
        var noFieldStock = LowSunShadowMath.EvaluateFrame(
            true, true, ambientFieldReady: false, 2, 0.22f, MathF.Sin(5f * MathF.PI / 180f), 0.80f, 0f, 0f, 0.9f, 0.1f);
        c.True(!noFieldStock.ApplyAmbientHold && Math.Abs(noFieldStock.AppliedFloor - 0.80f) < 1e-4f,
            "missing ambient field ref fails open for hold while keeping 5 deg contrast floor");
        var noFieldForced = LowSunShadowMath.EvaluateFrame(
            true, true, ambientFieldReady: false, 2, 0f, y2Deg, 0.80f, 0f, 0f, 0.9f, 0.1f);
        c.True(!noFieldForced.ApplyAmbientHold && noFieldForced.AppliedFloor == 0f,
            "missing ambient field ref suppresses forced floor when stock passes are skipped");

        // Fog sweep 2.5..5.5 deg with stock == 0: applied floor must taper smoothly to 0 without a big single-frame step.
        float prevFogFloor = -1f;
        float maxFogStep = 0f;
        for (int step = 0; step <= 30; step++)
        {
            float deg = 2.5f + step * 0.1f;
            float sunY = MathF.Sin(deg * MathF.PI / 180f);
            var d = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, sunY, 0.80f, fogPenalty: 0.15f, steadyWeatherBlend: 0f, 0.8f, 0.1f);
            if (prevFogFloor >= 0f)
                maxFogStep = Math.Max(maxFogStep, Math.Abs(d.AppliedFloor - prevFogFloor));
            prevFogFloor = d.AppliedFloor;
        }
        c.True(maxFogStep < 0.06f && prevFogFloor == 0f,
            $"fog sweep 2.5-5.5 deg fades smoothly to 0 with no snap (max step {maxFogStep:0.000}, end {prevFogFloor:0.000})");

        // Exact engine-simulated fog continuity sweeps (SystemRenderShadowMap.cs:58-66):
        // (a) Clear sky: ContinuityFactor stays 1.0 across 2.75..5 deg (exact complement sum).
        bool clearFactorUnity = true;
        for (int step = 0; step <= 40; step++)
        {
            float deg = 2.5f + step * 0.1f;
            float sunY = MathF.Sin(deg * MathF.PI / 180f);
            float stock = 2.5f * sunY >= 0.12f ? 2.5f * sunY : 0f;
            if (Math.Abs(LowSunShadowMath.ContinuityFactor(sunY, stock) - 1f) > 1e-4f)
                clearFactorUnity = false;
        }
        c.True(clearFactorUnity, "clear-sky ContinuityFactor is identically 1.0 across 2.5-6.5 deg");

        // (b) Fog penalty sweep 0..0.30 in 0.001 steps at 3, 4, 4.5 deg (Claude's 4 deg 0.05 vs 0.06 fog step check):
        //     AppliedFloor must stay smooth across vanilla's 0.12 cutoff with no discontinuity (max step bounded by smoothstep slope).
        foreach (float deg in new[] { 3.0f, 4.0f, 4.5f })
        {
            float sunY = MathF.Sin(deg * MathF.PI / 180f);
            float prevApplied = -1f;
            float maxDelta = 0f;
            for (int step = 0; step <= 300; step++)
            {
                float fog = step * 0.001f;
                float num2 = Math.Clamp(2.5f * sunY, 0f, 1f) - fog;
                float stock = num2 < 0.12f ? 0f : num2;
                var d = LowSunShadowMath.EvaluateFrame(true, true, true, 2, stock, sunY, 0.80f, fog, 0f, 0.8f, 0.1f);
                if (prevApplied >= 0f)
                    maxDelta = Math.Max(maxDelta, Math.Abs(d.AppliedFloor - prevApplied));
                prevApplied = d.AppliedFloor;
            }
            c.True(maxDelta < 0.02f, $"fine fog sweep at {deg:0.0} deg has no discontinuity across vanilla 0.12 cutoff (max delta {maxDelta:0.000})");
        }
        // Explicitly check Claude's 4 deg 0.05 -> 0.06 fog step directly:
        float y4Check = MathF.Sin(4.0f * MathF.PI / 180f);
        float f4At05 = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 2.5f * y4Check - 0.05f, y4Check, 0.80f, 0.05f, 0f, 0.8f, 0.1f).AppliedFloor;
        float f4At06 = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, y4Check, 0.80f, 0.06f, 0f, 0.8f, 0.1f).AppliedFloor;
        c.True(Math.Abs(f4At05 - f4At06) < 0.02f,
            $"4 deg 0.05 -> 0.06 fog transition across vanilla cutoff stays continuous ({f4At05:0.000} -> {f4At06:0.000})");

        // (c) Rising/falling sun at fog = 0.09 across 4.818 -> 4.819 deg (Sol's P1 resume-in-fog snap check):
        //     When stock jumps 0 -> 0.12 at 4.819 deg, AppliedFloor must not snap to 0.71.
        float yBefore = MathF.Sin(4.818f * MathF.PI / 180f);
        float yAfter = MathF.Sin(4.819f * MathF.PI / 180f);
        var beforeResume = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, yBefore, 0.80f, 0.09f, 0f, 0.8f, 0.1f);
        var afterResume = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0.12f, yAfter, 0.80f, 0.09f, 0f, 0.8f, 0.1f);
        c.True(Math.Abs(afterResume.AppliedFloor - beforeResume.AppliedFloor) < 0.02f,
            $"stock resume in fog at 4.819 deg does not snap AppliedFloor ({beforeResume.AppliedFloor:0.000} -> {afterResume.AppliedFloor:0.000})");
        // Dusk decay in fog at 4.0 deg (stock decaying 0.12 -> 0 by dt/4): AppliedFloor stays constant.
        float y4Deg = MathF.Sin(4.0f * MathF.PI / 180f);
        float decayBase = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0.12f, y4Deg, 0.80f, 0.06f, 0f, 0.8f, 0.1f).AppliedFloor;
        bool decayFlat = true;
        foreach (float s in new[] { 0.10f, 0.05f, 0.011f, 0.01f, 0.005f, 0f })
        {
            float f = LowSunShadowMath.EvaluateFrame(true, true, true, 2, s, y4Deg, 0.80f, 0.06f, 0f, 0.8f, 0.1f).AppliedFloor;
            if (Math.Abs(f - decayBase) > 1e-4f) decayFlat = false;
        }
        c.True(decayFlat, "dusk dt/4 decay from 0.12 to 0 in fog keeps AppliedFloor continuous across 0.01");

        // 4b. Behavioral ambient-hold lifecycle tests (quality 1..4, abort -> Before/-0.1 restore, toggle-off).
        var hold = new LowSunAmbientHoldState();
        float ambientVal = 0.004f;
        hold.Apply(ref ambientVal);
        c.True(hold.IsActive && ambientVal == LowSunShadowMath.AmbientHoldIntensity,
            "Apply sets AmbientManager.DropShadowIntensity to 0.02");
        hold.OnShadowFarDone(ref ambientVal, currentShadowQuality: 1);
        c.True(!hold.IsActive && Math.Abs(ambientVal - 0.004f) < 1e-6f,
            "quality 1 restores exact saved ambient value at ShadowFarDone");
        foreach (int q in new[] { 2, 3, 4 })
        {
            ambientVal = 0.003f;
            hold.Apply(ref ambientVal);
            hold.OnShadowFarDone(ref ambientVal, currentShadowQuality: q);
            c.True(hold.IsActive && ambientVal == LowSunShadowMath.AmbientHoldIntensity,
                $"quality {q} keeps 0.02 hold alive across ShadowFarDone for ShadowNear");
            hold.OnShadowNearDone(ref ambientVal);
            c.True(!hold.IsActive && Math.Abs(ambientVal - 0.003f) < 1e-6f,
                $"quality {q} restores exact saved value at ShadowNearDone");
        }
        // Interrupted pass (abort during ShadowFar): next frame's Before/-0.1 Restore clears 0.02 before engine update.
        ambientVal = 0f;
        hold.Apply(ref ambientVal);
        c.Eq(0.02f, ambientVal, "forced pass raises ambient to 0.02");
        hold.Restore(ref ambientVal);
        c.True(!hold.IsActive && ambientVal == 0f, "Before/-0.1 backstop restores exact 0f after aborted shadow pass");

        // 4c. NaN / Infinity safety and 0% dial vs session-off parity.
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            c.Eq(CloudLook.DefaultLowSunShadows, (CloudLook.Default with { LowSunShadows = bad }).Normalize().LowSunShadows,
                $"CloudLook.Normalize resets non-finite LowSunShadows ({bad}) to default");
            var badStrength = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, MathF.Sin(15f * MathF.PI / 180f), bad, 0.9f, 1f, 0.8f, 0.1f);
            c.True(!badStrength.ApplyAmbientHold && badStrength.AppliedFloor == 0f,
                $"non-finite strength ({bad}) never wakes daytime ambient hold");
            c.Eq(0f, LowSunShadowMath.RawSolarFloor(bad, 0.80f), $"non-finite sunY ({bad}) returns 0 floor");
        }
        c.True(!LowSunShadowMath.IsEffectivelyEnabled(true, 0f)
                && !LowSunShadowMath.IsEffectivelyEnabled(false, 0.80f)
                && LowSunShadowMath.IsEffectivelyEnabled(true, 0.45f),
            "0% dial and session off share one effective-enable predicate");
        var zeroDial = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, y2Deg, 0f, 0f, 0f, 0.8f, 0.1f);
        c.True(!zeroDial.ApplyAmbientHold && zeroDial.AppliedFloor == 0f,
            "0% dial never applies hold or floor");

        // 5. 3-state vhLowSunFloor encoding (0 = off, -1 = missing cascade proof, > 0 = live boost).
        c.Eq(0f, LowSunShadowMath.ComputeShaderLowSunFloor(false, 0.80f, 2, 2), "off encodes 0");
        c.Eq(0f, LowSunShadowMath.ComputeShaderLowSunFloor(true, 0f, 0, 2), "zero floor encodes 0");
        c.Eq(-1f, LowSunShadowMath.ComputeShaderLowSunFloor(true, 0.80f, 0, 1), "SQ1 missing far encodes -1");
        c.Eq(-1f, LowSunShadowMath.ComputeShaderLowSunFloor(true, 0.80f, 0, 2), "SQ2 missing both encodes -1");
        c.Eq(-1f, LowSunShadowMath.ComputeShaderLowSunFloor(true, 0.80f, 1, 2), "SQ2 missing near encodes -1");
        c.Eq(0.80f, LowSunShadowMath.ComputeShaderLowSunFloor(true, 0.80f, 1, 1), "SQ1 live encodes boost");
        c.Eq(0.80f, LowSunShadowMath.ComputeShaderLowSunFloor(true, 0.80f, 2, 2), "SQ2 live encodes boost");

        // 6. Binder ordering, separate seam-vs-map intensity, horizon mix < 1.72 deg gate, and dial/ramp defaults.
        int lowSunBindAt = vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhLowSunFloor\", shaderLowSunFloor);", StringComparison.Ordinal);
        int preparedGateAt = vanillaShadowsSrc.IndexOf("if (!preparedFrameReady)", StringComparison.Ordinal);
        int activeGateAt = vanillaShadowsSrc.IndexOf("if (!active && !ShadowSplitDebug)", StringComparison.Ordinal);
        int noFallbackGateAt = vanillaShadowsSrc.IndexOf("if (fallbackTex == 0)", StringComparison.Ordinal);
        int lowSun3dBindAt = vanillaShadowsSrc.IndexOf("SetUniform(program, \"vhLowSun3d\", lowSun3d ? 1 : 0);", StringComparison.Ordinal);
        c.True(lowSunBindAt > 0 && preparedGateAt > lowSunBindAt && activeGateAt > preparedGateAt,
            "vhVanillaLiveCascades and vhLowSunFloor bind before preparedFrameReady and terrain/cloud early returns");
        c.True(noFallbackGateAt > activeGateAt && lowSun3dBindAt > noFallbackGateAt
                && vanillaShadowsSrc.Contains("bool lowSun3d = lowSunSnapshotCurrent && lowSunSunSelected && lowSunShadowSunActive && lowSunEmergence > 0f;", StringComparison.Ordinal),
            "vhLowSun3d stays cleared on floor-only paths and binds only for an emerging current solar snapshot");
        c.True(vanillaShadowsSrc.Contains("SetUniform(program, \"vhSeamShadowIntensity\", EffectiveSeamShadowIntensity());", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("EffectiveMapShadowIntensity()", StringComparison.Ordinal),
            "vhSeamShadowIntensity keeps unfloored lighting while SeamTerrainShadow uses EffectiveMapShadowIntensity");
        c.True(patcherSrc.Contains("vhLowSunHorizon == 1 && vhHorizonShadowReady == 1 && !vhUse3dMap && vhSmallShadowShare > 0.0 && vhSunPos.y < 0.03", StringComparison.Ordinal),
            "horizon far-channel mix is explicitly gated to lowSunOn && horizonReady && SmallShadows && !vhUse3dMap && sunY < 0.03");
        string mainRendererSrc = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        string modSystemSrc = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "VintageHorizonsModSystem.cs"));
        int frameWidthAt = mainRendererSrc.IndexOf("if (rapi.FrameWidth == 0)", StringComparison.Ordinal);
        int invalidateAt = frameWidthAt > 0 ? mainRendererSrc.IndexOf("InvalidateLowSunShadowFrame();", frameWidthAt, StringComparison.Ordinal) : -1;
        int frameIncAt = mainRendererSrc.IndexOf("frameCounter++;", StringComparison.Ordinal);
        string waterDepthSrc = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.WaterDepth.cs"));
        c.True(frameWidthAt > 0 && invalidateAt > frameWidthAt && invalidateAt < frameIncAt
                && mainRendererSrc.Contains("PrepareLowSunShadowFrame(preparingFromBeforeStage, weatherMod, serverMod, serverFogPenalty);", StringComparison.Ordinal)
                && waterDepthSrc.Contains("prepareStageRenderer = new BeforeStageRenderer(RunBeforePrepareStage, PrepareBeforeOrder, \"prepare\");", StringComparison.Ordinal)
                && waterDepthSrc.Contains("preparingFromBeforeStage = true;", StringComparison.Ordinal)
                && waterDepthSrc.Contains("finally { preparingFromBeforeStage = false; }", StringComparison.Ordinal)
                && modSystemSrc.Contains("TryParseSetting(mode, out float dial) && float.IsFinite(dial)", StringComparison.Ordinal),
            "zero-width early exit invalidates stamps before frameCounter++, ambient hold is allowed only inside Before (never Opaque fallback), and .dlclouds lowsun rejects NaN/Infinity");
        c.Eq(0.05f, LowSunShadowMath.LegacyRampMaxSunY, "lowsun off preserves exact 0.05 far-terrain ramp top");
        c.Eq(0.80f, CloudLook.Default.LowSunShadows, "Developer dial defaults to 0.80");
        c.Eq(1f, (CloudLook.Default with { LowSunShadows = 2f }).Normalize().LowSunShadows, "LowSunShadows clamps high to 1");
        c.Eq(0f, (CloudLook.Default with { LowSunShadows = -0.5f }).Normalize().LowSunShadows, "LowSunShadows clamps low to 0");
        c.Eq(0.80f, (CloudLook.Default with { LowSunShadows = 0.2f }).WithShadowDefaults().LowSunShadows,
            "WithShadowDefaults resets LowSunShadows");

        LowSunEmergenceShadowSun(c, vanillaShadowsSrc, mainRendererSrc);
    }

    static void LocalizedRain(Check c)
    {
        static float SunY(float degrees) => MathF.Sin(degrees * MathF.PI / 180f);

        var rain = new AmbientModifier().EnsurePopulated();
        rain.FogDensity.Weight = 1f;
        rain.FogDensity.Value = 0.075f; // 0.90 total camera rain penalty
        var server = new AmbientModifier().EnsurePopulated();
        server.FlatFogDensity.Weight = server.FlatFogYPos.Weight = 1f;
        server.FlatFogYPos.Value = 80f;
        float localPenalty = LowSunShadowMath.VanillaFogPenalty(rain, null);
        float daytimeSun = SunY(15f);
        float daytimeClear = LodSteadyFogColour.SteadyShadowIntensity(50f * daytimeSun, -4f, 1f);
        LowSunShadowMath.FrameDecision Daytime(float blend = 1f, bool enabled = false,
            float strength = 0.8f, float stock = 0f, float serverFog = 0f, bool patched = true,
            bool ambientReady = true, int quality = 2, float moonLight = 0f,
            bool weatherSuppressesStock = true)
        {
            float steady = LodSteadyFogColour.SteadyShadowIntensity(50f * daytimeSun, -4f, 1f, serverFog);
            return LowSunShadowMath.EvaluateFrame(enabled, patched, ambientReady, quality, stock, daytimeSun,
                strength, localPenalty + serverFog, blend, 0.8f, moonLight,
                steadyDropShadow: steady, serverFogPenalty: serverFog, weatherSuppressesStock: weatherSuppressesStock);
        }

        c.Eq(0f, LodSteadyFogColour.SteadyShadowIntensity(50f * daytimeSun, -4f, 1f, localPenalty),
            "camera rain alone suppresses the stock shadow target");
        c.True(Daytime().ApplyAmbientHold && Daytime().AppliedFloor == 0f,
            "Far Clouds daytime rain holds the pass with Low-Sun Shadows switched off and no floor");
        c.True(Daytime(enabled: true, strength: 0f).ApplyAmbientHold
            && Daytime(enabled: true, strength: 0f).AppliedFloor == 0f,
            "0% Low-Sun Shadows still holds the daytime pass with no floor");
        c.True(!Daytime(blend: 0f).ApplyAmbientHold && !Daytime(blend: 0f, enabled: true).ApplyAmbientHold,
            "Far Clouds off keeps the daytime passes idle under rain at either Low-Sun Shadows setting");
        c.True(!Daytime(stock: 0.2f).ApplyAmbientHold && !Daytime(weatherSuppressesStock: false).ApplyAmbientHold
            && !Daytime(enabled: true, weatherSuppressesStock: false).ApplyAmbientHold,
            "localized hold requires both an idle pass and a weather-suppressed target");
        c.True(!Daytime(patched: false).ApplyAmbientHold && !Daytime(ambientReady: false).ApplyAmbientHold
            && !Daytime(quality: 0).ApplyAmbientHold && !Daytime(moonLight: 0.9f).ApplyAmbientHold,
            "require patched shaders, the Before-stage ambient field, a shadow cascade, and the solar caster");
        server.FlatFogDensity.Value = (daytimeClear - 0.10f) / 12f;
        float serverFog = LowSunShadowMath.ServerFogPenalty(rain, server);
        c.Near(daytimeClear - 0.10f, serverFog, 1e-6, "server flat fog survives removal of camera rain");
        c.True(!Daytime(serverFog: serverFog).ApplyAmbientHold
            && !Daytime(serverFog: serverFog, enabled: true).ApplyAmbientHold,
            "server fog below the engine's 0.12 target prevents a daytime hold even with rain");
        c.True(Daytime(serverFog: daytimeClear - 0.13f).ApplyAmbientHold,
            "rain still holds when the target after server fog can run stock passes");

        float previous = 0f;
        float previousFloor = 0f;
        var local = new Vec3f(0.4f, 0.4f, 0.4f);
        foreach (float degrees in new[] { -3f, -2.25f, -2.24f, -1f, 0f, 1f, 1.5f, 2.75f, 4f, 5f, 8.6f, 15f })
        {
            float sunY = SunY(degrees);
            float blend = LodTerrainRenderer.CloudSunFade(sunY);
            float steady = LodSteadyFogColour.SteadyShadowIntensity(50f * sunY, -4f, 1f);
            var dawn = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, sunY,
                0.8f, localPenalty, blend, 0.8f, 0f, steadyDropShadow: steady, weatherSuppressesStock: true);
            c.True(blend >= previous && dawn.AppliedFloor >= previousFloor - 1e-5f,
                $"rain-removal ramp and solar floor rise without a dip at {degrees} degrees");
            if (degrees >= 1.5f)
                c.True(blend == 1f && dawn.ApplyAmbientHold && Math.Abs(dawn.AppliedFloor - 0.8f) < 1e-5f,
                    $"full restoration and solar floor at {degrees} degrees");
            float seamLight = 0.4f + 0.6f * blend;
            var seam = new Vec3f(seamLight, seamLight, seamLight);
            float cloudLoss = LodSteadyFogColour.RestoredWeatherCloudLoss(local, seam);
            c.Near(0.4f, seamLight * (1f - cloudLoss), 1e-6,
                $"full cloud compensates for restored ambient at {degrees} degrees");
            previous = blend;
            previousFloor = dawn.AppliedFloor;
        }
        c.True(LodTerrainRenderer.CloudSunFade(SunY(0f)) > 0.6f
            && LodTerrainRenderer.CloudSunFade(SunY(-2.24f)) < 0.001f
            && LodTerrainRenderer.CloudSunFade(LowSunShadowMath.EmergenceStartSunY) == 0f
            && LodTerrainRenderer.CloudSunFade(SunY(-20f)) == 0f,
            "restoration is already active at the horizon and returns smoothly to zero at night");
    }

    /// <summary>
    /// 0.5.4-dev.56: the 1.5 deg shadow-sun clamp, the pass-only calendar swap around SystemRenderShadowMap's
    /// setup, the horizon map and far-terrain/seam-fog emergence, moon-night non-interference and off/0% parity.
    /// </summary>
    static void LowSunEmergenceShadowSun(Check c, string vanillaShadowsSrc, string mainRendererSrc)
    {
        static float SinDeg(float deg) => MathF.Sin(deg * MathF.PI / 180f);
        string root = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons");
        string horizonSrc = File.ReadAllText(Path.Combine(root, "src", "Render", "LodTerrainRenderer.HorizonShadowMap.cs"));
        string fogSrc = File.ReadAllText(Path.Combine(root, "src", "Render", "LodTerrainRenderer.SilhouetteFog.cs"));
        string inputs = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaderincludes", "lodfragmentinputs.fsh"));
        string finish = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaderincludes", "lodsurfacefinish.fsh"));
        string fogFsh = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaders", "lodsilhouettefogvolume.fsh"));

        // 1. ClampShadowSunDirection: live azimuth kept, unit length, never below sin(1.5 deg); identity above.
        foreach ((float deg, float azimuthDeg) in new[] { (-2f, 30f), (-0.5f, 200f), (0f, 95f), (1f, -40f), (1.49f, 310f) })
        {
            float az = azimuthDeg * MathF.PI / 180f;
            float y = SinDeg(deg), flat = MathF.Sqrt(1f - y * y);
            var raw = new Vintagestory.API.MathTools.Vec3f(flat * MathF.Cos(az), y, flat * MathF.Sin(az));
            bool ok = LowSunShadowMath.ClampShadowSunDirection(raw, out var clamped);
            float len = MathF.Sqrt(clamped.X * clamped.X + clamped.Y * clamped.Y + clamped.Z * clamped.Z);
            float rawAz = MathF.Atan2(raw.Z, raw.X), clampedAz = MathF.Atan2(clamped.Z, clamped.X);
            c.True(ok && Math.Abs(len - 1f) < 1e-5f && clamped.Y >= LowSunShadowMath.ShadowSunMinY - 1e-7f
                    && Math.Abs(clamped.Y - LowSunShadowMath.ShadowSunMinY) < 1e-6f
                    && Math.Abs(MathF.IEEERemainder(rawAz - clampedAz, 2f * MathF.PI)) < 1e-5f,
                $"sun at {deg} deg, azimuth {azimuthDeg}: clamped to 1.5 deg on the same azimuth at unit length");
        }
        {
            var high = new Vintagestory.API.MathTools.Vec3f(0.6f, 0.8f, 0f);
            bool ok = LowSunShadowMath.ClampShadowSunDirection(high, out var same);
            c.True(ok && Math.Abs(same.X - 0.6f) < 1e-6f && Math.Abs(same.Y - 0.8f) < 1e-6f && same.Z == 0f,
                "a sun above 1.5 deg passes through unchanged");
            var unnormalized = new Vintagestory.API.MathTools.Vec3f(0f, -0.5f, 25f);
            ok = LowSunShadowMath.ClampShadowSunDirection(unnormalized, out var fromLong);
            c.True(ok && Math.Abs(fromLong.Z - MathF.Sqrt(1f - LowSunShadowMath.ShadowSunMinY * LowSunShadowMath.ShadowSunMinY)) < 1e-5f
                    && fromLong.X == 0f && Math.Abs(fromLong.Y - LowSunShadowMath.ShadowSunMinY) < 1e-7f,
                "an unnormalized SunPosition-sized input still clamps to a unit vector");
            c.True(!LowSunShadowMath.ClampShadowSunDirection(new Vintagestory.API.MathTools.Vec3f(0f, -1f, 0f), out var straightDown)
                    && straightDown.X == 0f && straightDown.Y == 0f && straightDown.Z == 0f,
                "a sun straight below with no azimuth is rejected (zero vector) rather than invented");
            c.True(LowSunShadowMath.ClampShadowSunDirection(new Vintagestory.API.MathTools.Vec3f(0f, 1f, 0f), out var zenith)
                    && zenith.Y == 1f,
                "a zenith sun (zero XZ, above 1.5 deg) passes through");
            c.True(!LowSunShadowMath.ClampShadowSunDirection(new Vintagestory.API.MathTools.Vec3f(0f, 0f, 0f), out _)
                    && !LowSunShadowMath.ClampShadowSunDirection(new Vintagestory.API.MathTools.Vec3f(float.NaN, 0f, 1f), out _)
                    && !LowSunShadowMath.ClampShadowSunDirection(new Vintagestory.API.MathTools.Vec3f(1f, float.PositiveInfinity, 0f), out _),
                "zero and non-finite suns are rejected");
        }
        // Continuity at 1.5 deg: the clamp meets the live sun exactly, so nothing jumps as it crosses.
        LowSunShadowMath.ClampShadowSunDirection(MathF.Cos(1.4999f * MathF.PI / 180f), SinDeg(1.4999f), 0f, out _, out float justBelow, out _);
        LowSunShadowMath.ClampShadowSunDirection(MathF.Cos(1.5001f * MathF.PI / 180f), SinDeg(1.5001f), 0f, out _, out float justAbove, out _);
        c.True(Math.Abs(justAbove - justBelow) < 1e-5f, "shadow-sun height is continuous across 1.5 deg");

        // 2. Clamp predicate and moon-night non-interference.
        c.True(LowSunShadowMath.IsClampSunActive(true, SinDeg(-1f), SinDeg(-1f), 0.4f, 0.1f),
            "sun at -1 deg, sun selected: clamp active");
        c.True(!LowSunShadowMath.IsClampSunActive(true, SinDeg(-1f), SinDeg(-1f), 0.2f, 0.4f),
            "moon selected: clamp never touches the game's moon shadows");
        c.True(!LowSunShadowMath.IsClampSunActive(true, SinDeg(-3.1f), SinDeg(-3.1f), 0.4f, 0f),
            "below -3 deg (before the direction lead-in) the clamp stays off, even on a moonless night where the sun wins the tie");
        c.True(LowSunShadowMath.IsClampSunActive(true, SinDeg(-2.5f), SinDeg(-2.5f), 0.4f, 0f)
                && LowSunShadowMath.EmergenceRamp(SinDeg(-2.5f)) == 0f,
            "inside the -3..-2.25 deg lead-in the clamp is active while the emergence (darkness) is still 0");
        c.True(!LowSunShadowMath.IsClampSunActive(true, SinDeg(2f), SinDeg(2f), 0.6f, 0f),
            "above 1.5 deg the live sun is used");
        c.True(!LowSunShadowMath.IsClampSunActive(false, SinDeg(-1f), SinDeg(-1f), 0.4f, 0.1f)
                && !LowSunShadowMath.IsClampSunActive(true, float.NaN, SinDeg(-1f), 0.4f, 0.1f),
            "off or non-finite: no clamp");
        var moonNight = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, SinDeg(-1f), 0.80f, 0f, 0f,
            sunLightStrength: 0.2f, moonLightStrength: 0.4f);
        c.True(!moonNight.ApplyAmbientHold && moonNight.AppliedFloor == 0f
                && !LowSunShadowMath.ShouldSwapCalendar(true, true, moonNight.AppliedFloor, 0.3f, false),
            "moon-selected twilight applies no hold, no floor and no calendar swap, even with the game's (moon) passes live");
        // The values bound for cached terrain, seam fog and the horizon bake on a moon-selected twilight: no shadow
        // sun (vhShadowSunPos zero), fade -1 (dev.54's ramp on the real sun) and a raw-sun bake, at -1 deg and +1.2 deg.
        foreach (float deg in new[] { -1f, 1.2f })
        {
            float y = SinDeg(deg), flat = MathF.Sqrt(1f - y * y);
            var moonFrame = LowSunShadowMath.EvaluateShadowSun(true, flat, y, 0f, y, 0.2f, 0.4f);
            float moonFade = LowSunShadowMath.FarShadowFadeUniform(true, moonFrame.SunSelected, moonFrame.Emergence);
            bool moonBakeUsable = LowSunShadowMath.HorizonBakeSun(moonFrame.ShadowSunActive, moonFrame.X, moonFrame.Y, moonFrame.Z,
                flat, y, 0f, out _, out float moonBakeY, out _);
            float legacy = SmoothStepRef(0.003f, 0.05f, y);
            c.True(!moonFrame.SunSelected && !moonFrame.ShadowSunActive && !moonFrame.ClampActive
                    && moonFrame.X == 0f && moonFrame.Y == 0f && moonFrame.Z == 0f
                    && moonFade == -1f
                    && Math.Abs(LowSunShadowMath.FarTerrainShadowFade(moonFade, y) - legacy) < 1e-7f
                    && moonBakeY == y && moonBakeUsable == (y > LowSunShadowMath.RampMinSunY),
                $"moon selected at {deg} deg: zero shadow sun, fade -1 (legacy {legacy:0.000}), raw-sun horizon bake (usable {y > 0.003f})");
            var sunFrame = LowSunShadowMath.EvaluateShadowSun(true, flat, y, 0f, y, 0.4f, 0.2f);
            float sunFade = LowSunShadowMath.FarShadowFadeUniform(true, sunFrame.SunSelected, sunFrame.Emergence);
            bool sunBakeUsable = LowSunShadowMath.HorizonBakeSun(sunFrame.ShadowSunActive, sunFrame.X, sunFrame.Y, sunFrame.Z,
                flat, y, 0f, out _, out float sunBakeY, out _);
            c.True(sunFrame.SunSelected && sunFrame.ShadowSunActive && sunFrame.ClampActive
                    && Math.Abs(sunFrame.Y - LowSunShadowMath.ShadowSunMinY) < 1e-6f
                    && Math.Abs(sunFade - LowSunShadowMath.EmergenceRamp(y)) < 1e-7f
                    && sunBakeUsable && sunBakeY == sunFrame.Y,
                $"sun selected at {deg} deg: clamped shadow sun, emergence fade and a clamped bake");
        }
        c.True(LowSunShadowMath.EvaluateShadowSun(false, 1f, SinDeg(-1f), 0f, SinDeg(-1f), 0.4f, 0.2f) == default,
            "off or 0%: no shadow-sun state at all");

        // 3. Negative raw sun: the floor and forced passes emerge before sunrise; the apparent sun drives the floor.
        var preDawn = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, SinDeg(-1f), 0.80f, 0f, 0f, 0.4f, 0.1f);
        c.True(preDawn.ApplyAmbientHold && Math.Abs(preDawn.AppliedFloor - LowSunShadowMath.RawSolarFloor(SinDeg(-1f), 0.80f)) < 1e-6f,
            "sun at -1 deg in clear sky forces the shadow pass with the emergence floor");
        var night = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, SinDeg(-2.5f), 0.80f, 0f, 0f, 0.4f, 0.1f);
        c.True(!night.ApplyAmbientHold && night.AppliedFloor == 0f, "below -2.25 deg nothing is forced");
        var apparentLower = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, SinDeg(-1f), 0.80f, 0f, 0f, 0.4f, 0.1f,
            apparentSunY: SinDeg(-1f) - 0.004f);
        c.True(apparentLower.AppliedFloor < preDawn.AppliedFloor
                && Math.Abs(apparentLower.AppliedFloor - LowSunShadowMath.RawSolarFloor(SinDeg(-1f) - 0.004f, 0.80f)) < 1e-6f,
            "the floor follows the apparent (drawn) sun when given");
        // Dawn and dusk sweep -3..6 deg in clear sky and in 0.06 fog: the applied floor never jumps.
        foreach (float fog in new[] { 0f, 0.06f })
        {
            float prevApplied = -1f, maxStep = 0f;
            for (int step = 0; step <= 900; step++)
            {
                float sunY = SinDeg(-3f + step * 0.01f);
                float num2 = Math.Clamp(2.5f * sunY, 0f, 1f) - fog;
                float stock = num2 < 0.12f ? 0f : num2;
                float applied = LowSunShadowMath.EvaluateFrame(true, true, true, 2, stock, sunY, 0.80f, fog, 0f, 0.4f, 0.1f).AppliedFloor;
                if (prevApplied >= 0f) maxStep = Math.Max(maxStep, Math.Abs(applied - prevApplied));
                prevApplied = applied;
            }
            c.True(maxStep < 0.01f, $"dawn/dusk sweep -3..6 deg in fog {fog:0.00} has no jump (max step {maxStep:0.0000} per 0.01 deg)");
        }
        {
            float cut = LowSunShadowMath.VanillaShadowCutoff;
            c.True(LowSunShadowMath.CutoffFade(cut) == 0f && LowSunShadowMath.CutoffFade(cut + 1e-5f) < 1e-4f
                    && LowSunShadowMath.CutoffFade(2f * cut) == 2f * cut && LowSunShadowMath.CutoffFade(0.5f) == 0.5f
                    && LowSunShadowMath.CutoffFade(0f) == 0f && LowSunShadowMath.CutoffFade(float.NaN) == 0f,
                "the floor turns on from 0 just above the 0.01 cutoff and is untouched from 0.02 up");
        }

        // 4. Calendar swap lifecycle: ShadowFar -0.1 -> +0.01, ShadowNear -0.1 -> +0.01, abort backstops.
        c.True(LodTerrainRenderer.LowSunSwapOrder < 0.0 && LodTerrainRenderer.LowSunSwapRestoreOrder > 0.0
                && LodTerrainRenderer.LowSunSwapRestoreOrder < 0.37,
            "swap wraps only SystemRenderShadowMap's setup (0.0), restoring before terrain (0.37) and entity (0.4) casters");
        LowSunShadowMath.ClampShadowSunDirection(0.9998f, SinDeg(-1f), 0.02f, out float sx, out float sy, out float sz);
        var clampedSun = new Vintagestory.API.MathTools.Vec3f(sx, sy, sz);
        var liveNorm = new Vintagestory.API.MathTools.Vec3f(0.9998f, SinDeg(-1f), 0.02f);
        var livePos = new Vintagestory.API.MathTools.Vec3f(liveNorm.X * 50f, liveNorm.Y * 50f, liveNorm.Z * 50f);
        float n0x = liveNorm.X, n0y = liveNorm.Y, n0z = liveNorm.Z, p0x = livePos.X, p0y = livePos.Y, p0z = livePos.Z;
        bool LiveRestored() => liveNorm.X == n0x && liveNorm.Y == n0y && liveNorm.Z == n0z
            && livePos.X == p0x && livePos.Y == p0y && livePos.Z == p0z;
        bool Swapped() => liveNorm.X == sx && liveNorm.Y == sy && liveNorm.Z == sz
            && livePos.X == sx * 50f && livePos.Y == sy * 50f && livePos.Z == sz * 50f;
        var swap = new LowSunCalendarSwapState();
        bool gate = LowSunShadowMath.ShouldSwapCalendar(true, true, 0.2f, 0f, true);
        c.True(gate, "current snapshot, live floor and active clamp allow the swap");
        swap.Apply(liveNorm, livePos, clampedSun);
        c.True(swap.IsActive && Swapped(), "ShadowFar -0.1 swaps SunPositionNormalized and SunPosition (x50) in place");
        swap.Restore(liveNorm, livePos);
        c.True(!swap.IsActive && LiveRestored(), "ShadowFar +0.01 restores the exact engine values");
        swap.Apply(liveNorm, livePos, clampedSun);
        swap.Apply(liveNorm, livePos, clampedSun);
        c.True(swap.IsActive && Swapped(), "a repeated Apply keeps the swap");
        swap.Restore(liveNorm, livePos);
        c.True(LiveRestored(), "and still restores the engine's values, never its own swapped ones");
        swap.Restore(liveNorm, livePos);
        c.True(!swap.IsActive && LiveRestored(), "a repeated Restore (+0.01, then ShadowNearDone 1.1) is harmless");
        // Abort inside ShadowFar after the swap: ShadowFarDone (1.1) or next frame's Before (-0.1) restores.
        swap.Apply(liveNorm, livePos, clampedSun);
        swap.Restore(liveNorm, livePos);
        c.True(LiveRestored(), "aborted pass: the ShadowFarDone / Before backstop puts the real sun back");
        // A calendar update that landed after the swap is never clobbered by a late restore.
        swap.Apply(liveNorm, livePos, clampedSun);
        liveNorm.Set(0.99f, 0.1f, 0f);
        livePos.Set(49.5f, 5f, 0f);
        swap.Restore(liveNorm, livePos);
        c.True(!swap.IsActive && liveNorm.Y == 0.1f && livePos.Y == 5f, "restore never overwrites a newer calendar value");
        liveNorm.Set(n0x, n0y, n0z);
        livePos.Set(p0x, p0y, p0z);
        swap.Apply(liveNorm, livePos, clampedSun);
        swap.ResetWithoutWrite();
        c.True(!swap.IsActive, "ResetWithoutWrite drops a swap when the calendar is gone");
        c.True(!LowSunShadowMath.ShouldSwapCalendar(false, true, 0.2f, 0.3f, true)
                && !LowSunShadowMath.ShouldSwapCalendar(true, false, 0.2f, 0.3f, true)
                && !LowSunShadowMath.ShouldSwapCalendar(true, true, 0f, 0f, true)
                && !LowSunShadowMath.ShouldSwapCalendar(true, true, 0f, LowSunShadowMath.VanillaShadowCutoff, true)
                && !LowSunShadowMath.ShouldSwapCalendar(true, true, float.NaN, float.NaN, true)
                && !LowSunShadowMath.ShouldSwapCalendar(true, true, 0.2f, 0.3f, false),
            "no swap when off or 0%, on a stale snapshot, when no pass will run (no floor, stock at or under 0.01), or without the clamp (moon / above 1.5 deg / below -3 deg)");
        c.True(LowSunShadowMath.ShouldSwapCalendar(true, true, 0f, 0.3f, true)
                && LowSunShadowMath.ShouldSwapCalendar(true, true, float.NaN, 0.3f, true),
            "the game's own live pass (stock above 0.01) is swapped with no floor: the direction is decoupled from floor eligibility");

        // 4b. Sunrise and sunset with the game's passes already live (its intensity carries a moon term): the
        // direction those passes cast from never jumps. Each frame replays PrepareLowSunShadowFrame's decision and
        // ApplyLowSunCalendarSwap's gate, then reads the sun the pass would see (swapped or live).
        foreach (float stock in new[] { 0.3f, 0.05f })
        foreach (bool sunrise in new[] { true, false })
        {
            float az = 70f * MathF.PI / 180f;
            float prevElev = float.NaN, maxStep = 0f, prevAz = float.NaN, maxAzStep = 0f;
            bool swappedSomewhere = false, noSwapBeforeLeadIn = true;
            for (int step = 0; step <= 700; step++)
            {
                float deg = sunrise ? -4f + step * 0.01f : 3f - step * 0.01f;
                float y = SinDeg(deg), flat = MathF.Sqrt(1f - y * y);
                float rx = flat * MathF.Cos(az), rz = flat * MathF.Sin(az);
                var frame = LowSunShadowMath.EvaluateShadowSun(true, rx, y, rz, y, 0.4f, 0.1f);
                var decision = LowSunShadowMath.EvaluateFrame(true, true, true, 2, stock, y, 0.80f, 0f, 0f, 0.4f, 0.1f, y);
                bool swapNow = LowSunShadowMath.ShouldSwapCalendar(true, true, decision.AppliedFloor, stock, frame.ClampActive);
                float py = swapNow ? frame.Y : y, px = swapNow ? frame.X : rx, pz = swapNow ? frame.Z : rz;
                float elev = MathF.Asin(Math.Clamp(py, -1f, 1f)) * 180f / MathF.PI;
                float pAz = MathF.Atan2(pz, px);
                if (!float.IsNaN(prevElev)) maxStep = Math.Max(maxStep, Math.Abs(elev - prevElev));
                if (!float.IsNaN(prevAz)) maxAzStep = Math.Max(maxAzStep, Math.Abs(MathF.IEEERemainder(pAz - prevAz, 2f * MathF.PI)));
                prevElev = elev;
                prevAz = pAz;
                swappedSomewhere |= swapNow;
                if (deg < -3.05f && swapNow) noSwapBeforeLeadIn = false;
            }
            c.True(swappedSomewhere && noSwapBeforeLeadIn && maxStep < 0.15f && maxAzStep < 1e-4f,
                $"{(sunrise ? "sunrise" : "sunset")} with stock {stock:0.00} live: the pass's sun turns at most {maxStep:0.000} deg per 0.01 deg (was a ~3.5 deg jump), azimuth kept");
        }
        // Stock passes not live below -2.25 deg: nothing is forced and nothing is swapped in the lead-in.
        {
            float y = SinDeg(-2.5f), flat = MathF.Sqrt(1f - y * y);
            var frame = LowSunShadowMath.EvaluateShadowSun(true, flat, y, 0f, y, 0.4f, 0.1f);
            var decision = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0f, y, 0.80f, 0f, 0f, 0.4f, 0.1f, y);
            c.True(frame.ClampActive && !decision.ApplyAmbientHold && decision.AppliedFloor == 0f
                    && !LowSunShadowMath.ShouldSwapCalendar(true, true, decision.AppliedFloor, 0f, frame.ClampActive),
                "-2.5 deg with the game's passes off: the lead-in forces and swaps nothing");
        }
        // The lead-in direction: raw at -3 deg, the clamp from -2.25 deg, monotonic in between, unit length.
        {
            float az = 30f * MathF.PI / 180f;
            float prev = float.NegativeInfinity;
            bool monotonic = true, unit = true;
            for (int step = 0; step <= 75; step++)
            {
                float y = SinDeg(-3f + step * 0.01f), flat = MathF.Sqrt(1f - y * y);
                LowSunShadowMath.ShadowSunDirection(flat * MathF.Cos(az), y, flat * MathF.Sin(az),
                    LowSunShadowMath.DirectionLeadIn(y), out float lx, out float ly, out float lz);
                monotonic &= ly >= prev - 1e-7f;
                unit &= Math.Abs(lx * lx + ly * ly + lz * lz - 1f) < 1e-5f;
                prev = ly;
            }
            float startY = LowSunShadowMath.DirectionLeadInStartSunY, endY = LowSunShadowMath.EmergenceStartSunY;
            LowSunShadowMath.ShadowSunDirection(MathF.Sqrt(1f - startY * startY), startY, 0f,
                LowSunShadowMath.DirectionLeadIn(startY), out _, out float atStart, out _);
            LowSunShadowMath.ShadowSunDirection(MathF.Sqrt(1f - endY * endY), endY, 0f,
                LowSunShadowMath.DirectionLeadIn(endY), out _, out float atEnd, out _);
            c.True(monotonic && unit
                    && Math.Abs(atStart - LowSunShadowMath.DirectionLeadInStartSunY) < 1e-6f
                    && Math.Abs(atEnd - LowSunShadowMath.ShadowSunMinY) < 1e-6f
                    && Math.Abs(LowSunShadowMath.DirectionLeadInStartSunY + SinDeg(3f)) < 1e-6f
                    && LowSunShadowMath.EmergenceRamp(LowSunShadowMath.DirectionLeadInStartSunY) == 0f,
                "the lead-in eases the shadow sun from the live sun at -3 deg to 1.5 deg at -2.25 deg, monotonic and unit length, with no emergence");
        }
        // 4c. Paired hill-shadow vs cascade-darkness checks across the -2.54 deg (lead-in crosses 0.003) and
        //     -2.25 deg (emergence opens) gates with live stock passes (0.30 from moonlight): hill intensity stays
        //     0 at -2.54 deg and fades smoothly from 0 at -2.25 deg, while stock cascade darkness stays 0.30.
        foreach (bool sunrise in new[] { true, false })
        {
            float prevHill = float.NaN, maxHillStep = 0f;
            for (int step = 0; step <= 450; step++)
            {
                float deg = sunrise ? -3.5f + step * 0.01f : 1.0f - step * 0.01f;
                float y = SinDeg(deg), flat = MathF.Sqrt(1f - y * y);
                var sun = LowSunShadowMath.EvaluateShadowSun(true, flat, y, 0f, y, 0.4f, 0.1f);
                var decision = LowSunShadowMath.EvaluateFrame(true, true, true, 2, 0.30f, y, 0.80f, 0f, 0f, 0.4f, 0.1f, y);
                float hill = LowSunShadowMath.EffectiveHillShadowIntensity(
                    true, true, sun.SunSelected, 0.30f, sun.Emergence, decision.AppliedFloor);
                if (!float.IsNaN(prevHill)) maxHillStep = Math.Max(maxHillStep, Math.Abs(hill - prevHill));
                prevHill = hill;
            }
            c.True(maxHillStep < 0.01f,
                $"{(sunrise ? "sunrise" : "sunset")} hill intensity with live 0.30 stock has no snap across -2.54/-2.25 deg (max step {maxHillStep:0.0000})");
        }
        {
            float y260 = SinDeg(-2.60f), y245 = SinDeg(-2.45f), y224 = SinDeg(-2.24f);
            var sun245 = LowSunShadowMath.EvaluateShadowSun(true, MathF.Sqrt(1f - y245 * y245), y245, 0f, y245, 0.4f, 0.1f);
            var sun224 = LowSunShadowMath.EvaluateShadowSun(true, MathF.Sqrt(1f - y224 * y224), y224, 0f, y224, 0.4f, 0.1f);
            c.True(sun245.Y > LowSunShadowMath.RampMinSunY && sun245.Emergence == 0f
                    && LowSunShadowMath.EffectiveHillShadowIntensity(true, true, sun245.SunSelected, 0.30f, sun245.Emergence, 0f) == 0f
                    && LowSunShadowMath.EffectiveHillShadowIntensity(true, true, true, 0.30f, LowSunShadowMath.EmergenceRamp(y260), 0f) == 0f
                    && LowSunShadowMath.EffectiveHillShadowIntensity(true, true, sun224.SunSelected, 0.30f, sun224.Emergence, 0f) < 0.001f,
                "live 0.30 stock keeps hill intensity at 0 across -2.54 deg (where lead-in crosses 0.003) and continuous past -2.25 deg");
            c.Eq(0.30f, LowSunShadowMath.EffectiveHillShadowIntensity(true, true, false, 0.30f, 0f, 0f),
                "moon-selected twilight preserves base hill intensity (dev.54 parity)");
            c.Eq(0.30f, LowSunShadowMath.EffectiveHillShadowIntensity(false, true, true, 0.30f, 0f, 0f),
                "low-sun off preserves base hill intensity (dev.54 parity)");
            c.Eq(0.80f, LowSunShadowMath.EffectiveHillShadowIntensity(true, true, true, 0.30f, 1f, 0.80f),
                "above 1.5 deg (emergence=1) takes max(baseIntensity, appliedFloor)");
        }

        // Wiring: ShadowFar and ShadowNear both get the -0.1 / +0.01 pair, backstops at Before, the Done witnesses,
        // unregister and both toggles; no Harmony patch on the shadow system.
        foreach (string stage in new[] { "ShadowFar", "ShadowNear" })
        {
            string lower = stage == "ShadowFar" ? "shadowFar" : "shadowNear";
            c.True(vanillaShadowsSrc.Contains($"capi.Event.RegisterRenderer({lower}Swap, EnumRenderStage.{stage},", StringComparison.Ordinal)
                    && vanillaShadowsSrc.Contains($"capi.Event.RegisterRenderer({lower}SwapRestore, EnumRenderStage.{stage},", StringComparison.Ordinal)
                    && vanillaShadowsSrc.Contains($"UnregisterRenderer({lower}Swap, EnumRenderStage.{stage})", StringComparison.Ordinal)
                    && vanillaShadowsSrc.Contains($"UnregisterRenderer({lower}SwapRestore, EnumRenderStage.{stage})", StringComparison.Ordinal)
                    && vanillaShadowsSrc.Contains($"{lower}Swap = new ShadowPassWitnessRenderer(ApplyLowSunCalendarSwap, LowSunSwapOrder);", StringComparison.Ordinal)
                    && vanillaShadowsSrc.Contains($"{lower}SwapRestore = new ShadowPassWitnessRenderer(RestoreLowSunCalendarSwap, LowSunSwapRestoreOrder);", StringComparison.Ordinal),
                $"{stage} registers and unregisters the swap at -0.1 and the restore at +0.01");
        }
        int farDoneAt = vanillaShadowsSrc.IndexOf("void OnShadowFarDoneWitness()", StringComparison.Ordinal);
        int nearDoneAt = vanillaShadowsSrc.IndexOf("void OnShadowNearDoneWitness()", StringComparison.Ordinal);
        c.True(farDoneAt > 0 && vanillaShadowsSrc.IndexOf("RestoreLowSunCalendarSwap();", farDoneAt, StringComparison.Ordinal) < nearDoneAt
                && vanillaShadowsSrc.IndexOf("RestoreLowSunCalendarSwap();", nearDoneAt, StringComparison.Ordinal) > nearDoneAt
                && vanillaShadowsSrc.Contains("new ShadowPassWitnessRenderer(\n            RestoreLowSunPassState, LowSunBeforeRestoreOrder);", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("void UnregisterVanillaShadowStage()\n    {\n        RestoreLowSunPassState();", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("vanillaTerrainShadowsEnabled = value;\n            if (!value) RestoreLowSunPassState();", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("lowSunShadowsEnabled = value;\n            if (!value) RestoreLowSunPassState();", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("AmbientModifier? serverMod, float serverFogPenalty)\n    {\n        RestoreLowSunPassState();", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("LowSunShadowMath.ShouldSwapCalendar(EffectiveLowSunShadowsEnabled,", StringComparison.Ordinal)
                && !vanillaShadowsSrc.Contains("HarmonyPatch", StringComparison.Ordinal),
            "ShadowFarDone/ShadowNearDone, Before -0.1, unregister, both toggles and each frame's prepare restore the calendar; no Harmony patch");

        // 5. Shadow sun feeds vanilla hill shadows, the horizon map, cached terrain and seam fog; clouds keep the real sun.
        c.True(vanillaShadowsSrc.Contains("SetUniform(program, \"vhSunPos\", shadowSun);", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("cloudSunFade = CloudSunFade(cal.SunPositionNormalized.Y);", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("lowSunSnapshotCurrent && lowSunClampSunActive && lowSunShadowSunActive", StringComparison.Ordinal),
            "vanilla hill shadows take the clamped sun only while the clamp is active; cloud fade keeps the real sun");
        c.True(LowSunShadowMath.ShadowSunMinY < LodShadowMapMath.MinSunY,
            "the clamped 1.5 deg direction sits below the legacy 3D floor and qualifies for the low-sun horizon fallback");
        c.True(horizonSrc.Contains("Vec3f shadowSun = LowSunShadowSunUniform();", StringComparison.Ordinal)
                && horizonSrc.Contains("bool lowSunBake = !ReferenceEquals(shadowSun, NoShadowSun);", StringComparison.Ordinal)
                && horizonSrc.Contains("bool sunUsable = LowSunShadowMath.HorizonBakeSun(lowSunBake,", StringComparison.Ordinal)
                && !horizonSrc.Contains("horizonShadowTempSun.Y <= 0.003f", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("internal Vec3f LowSunShadowSunUniform() =>\n        EffectiveLowSunShadowsEnabled && lowSunSnapshotFrame == frameCounter && lowSunShadowSunActive", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("LowSunShadowMath.ShadowSunFrame sun = LowSunShadowMath.EvaluateShadowSun(", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("bool lowSunHorizon = lowSunSnapshotCurrent && lowSunSunSelected && SmallShadowsDrawable", StringComparison.Ordinal),
            "the horizon map bakes from the frame's shadow sun (sun selected) and otherwise the raw sun, both behind dev.54's 0.003 cutoff; moon frames keep vanilla's horizon mix off");
        {
            float y = SinDeg(-0.5f), flat = MathF.Sqrt(1f - y * y);
            c.True(!LowSunShadowMath.HorizonBakeSun(false, 0f, 0f, 0f, flat, y, 0f, out _, out _, out _)
                    && !LowSunShadowMath.HorizonBakeSun(true, flat, 0.002f, 0f, flat, y, 0f, out _, out _, out _)
                    && LowSunShadowMath.HorizonBakeSun(true, flat, LowSunShadowMath.ShadowSunMinY, 0f, flat, y, 0f, out _, out float by, out _)
                    && by == LowSunShadowMath.ShadowSunMinY,
                "the bake needs a sun above 0.003 either way: a raw sun under the horizon or a lead-in sun still under 0.003 bakes nothing");
        }
        c.True(mainRendererSrc.Contains("prog.Uniform(\"vhFarShadowFade\", LowSunFarShadowFade());", StringComparison.Ordinal)
                && mainRendererSrc.Contains("prog.Uniform(\"vhShadowSunPos\", LowSunShadowSunUniform());", StringComparison.Ordinal)
                && mainRendererSrc.Contains("prog.Uniform(\"sunPosition\", capi.World.Calendar.SunPositionNormalized);", StringComparison.Ordinal)
                && fogSrc.Contains("p.Uniform(\"vhFarShadowFade\", LowSunFarShadowFade());", StringComparison.Ordinal)
                && fogSrc.Contains("p.Uniform(\"sunPosition\", capi.World.Calendar.SunPositionNormalized);", StringComparison.Ordinal),
            "cached terrain and seam fog get the shadow-only uniforms while sunPosition stays the real sun");
        c.True(inputs.Contains("uniform vec3 vhShadowSunPos = vec3(0.0);", StringComparison.Ordinal)
                && inputs.Contains("uniform float vhFarShadowFade = -1.0;", StringComparison.Ordinal)
                && fogFsh.Contains("uniform float vhFarShadowFade = -1.0;", StringComparison.Ordinal)
                && !inputs.Contains("vhLowSunRampTop", StringComparison.Ordinal)
                && !finish.Contains("vhLowSunRampTop", StringComparison.Ordinal)
                && !fogFsh.Contains("vhLowSunRampTop", StringComparison.Ordinal)
                && !vanillaShadowsSrc.Contains("FarTerrainRampTop", StringComparison.Ordinal),
            "shadow uniforms default to dev.54 behaviour (zero sun, fade -1) and the dev.55 ramp-top uniform is gone");
        c.True(finish.Contains("vec3 vhSun = dot(vhShadowSunPos, vhShadowSunPos) > 0.0001 ? normalize(vhShadowSunPos) : normalize(sunPosition);", StringComparison.Ordinal)
                && finish.Contains("* (vhLowSunOn ? vhFarShadowFade : smoothstep(0.003, 0.05, vhSun.y));", StringComparison.Ordinal)
                && finish.Contains("vhHorizonBoxFade *= vhSun3dFade;", StringComparison.Ordinal)
                && finish.Contains("vhHorizonNearBlend = mix(1.0, vhHorizonNearBlend, vhSun3dFade);", StringComparison.Ordinal)
                && finish.Contains("float vhSun3dFade = vhLowSunOn ? 1.0 : smoothstep(0.03, 0.08, vhSun.y);", StringComparison.Ordinal)
                && finish.Contains("vhShadow3d = (1.0 - vhLit) * vhSun3dFade * vhSmallShadowShare;", StringComparison.Ordinal)
                && finish.ReplaceLineEndings("\n").Contains(
                    "vhWallShadow = smoothstep(0.0, 0.05, -dot(normal, vhSun))\n                    * vhSun3dFade * vhSmallShadowShare;", StringComparison.Ordinal)
                && !finish.Contains("smoothstep(0.015, 0.03, vhSun.y)", StringComparison.Ordinal)
                && finish.Contains("float vhFallbackKeep = vhLowSunOn && vhUse3dMap && vhHorizonShadowReady != 1 ? 1.0 - vhSun3dFade : 0.0;", StringComparison.Ordinal)
                && finish.Contains("int vhStartStep = vhUse3dMap && vhFallbackKeep <= 0.0 && vhBoxDist", StringComparison.Ordinal)
                && finish.Contains("float vhFineKeep = vhUse3dMap ? vhFallbackKeep : 1.0;", StringComparison.Ordinal)
                && finish.Contains("float vhFineShare = vhSmallShadowShare * vhFineKeep;", StringComparison.Ordinal)
                && finish.Contains("vhCloudBlocked * vhCloudKeep * vhCloudSunFade", StringComparison.Ordinal)
                && mainRendererSrc.Contains("prog.Uniform(\"vhCloudSunFade\", cloudSunFade);", StringComparison.Ordinal)
                && fogSrc.Contains("p.Uniform(\"vhCloudSunFade\", cloudSunFade);", StringComparison.Ordinal)
                && fogFsh.Contains("cloudMix = blocked * vhCloudSunFade;", StringComparison.Ordinal),
            "cached terrain uses one emergence fade, with a shared 3D and wall fade and full fine fallback through sunrise");
        c.True(fogFsh.Contains("float sunFade = lowSunOn ? vhFarShadowFade : smoothstep(0.003, 0.05, sun.y);", StringComparison.Ordinal)
                && fogFsh.Contains("bool sunCasts = lowSunOn ? vhFarShadowFade > 0.0 : sun.y > 0.003;", StringComparison.Ordinal)
                && fogFsh.Contains("vec3 sunDirection = normalize(vec3(sunPosition.x, max(sunPosition.y, 0.08), sunPosition.z));", StringComparison.Ordinal),
            "seam fog's mountain shade fades with the emergence and its phase keeps the real sun");

        // 6. Off and 0% parity with dev.54: fade -1 (legacy smoothstep), zero shadow sun, no clamp, no swap.
        c.Eq(-1f, LowSunShadowMath.FarShadowFadeUniform(false, true, 0.7f), "off sends fade -1 (dev.54 ramp)");
        c.Eq(-1f, LowSunShadowMath.FarShadowFadeUniform(true, false, 0.7f), "the moon selected sends fade -1 (dev.54 ramp)");
        c.Eq(0.7f, LowSunShadowMath.FarShadowFadeUniform(true, true, 0.7f), "on with the sun selected sends the emergence ramp");
        c.Eq(0f, LowSunShadowMath.FarShadowFadeUniform(true, true, float.NaN), "non-finite emergence sends 0");
        c.True(!LowSunShadowMath.IsEffectivelyEnabled(true, 0f)
                && LowSunShadowMath.FarTerrainShadowFade(0.7f, 0.01f) == 0.7f
                && LowSunShadowMath.FarTerrainShadowFade(-1f, 0.01f) == SmoothStepRef(0.003f, 0.05f, 0.01f)
                && vanillaShadowsSrc.Contains("float FarTerrainShadowFade(Vec3f sun) => LowSunShadowMath.FarTerrainShadowFade(LowSunFarShadowFade(), sun.Y);", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains(": TerrainShadowStrength * FarTerrainShadowFade(sun);", StringComparison.Ordinal),
            "quality-0 seam uses the bound far fade: emergence when on with the sun, dev.54's smoothstep(0.003, 0.05) at 0%, off or under the moon");

        // 7. Horizon bake cache: the bake mode is part of its key. At a fixed 1.2 deg sun and camera, on bakes from
        // 1.5 deg and off / 0% / the moon from 1.2 deg; 0.3 deg is inside the 0.5 deg reuse tolerance, so without the
        // mode in the key the first off frame would keep the on-mode ceilings (~13 blocks at 2,560).
        {
            float y = SinDeg(1.2f), flat = MathF.Sqrt(1f - y * y);
            bool Bake(LowSunShadowMath.ShadowSunFrame f, out float bx, out float by, out float bz, out bool lowSunBake)
            {
                lowSunBake = f.ShadowSunActive;
                return LowSunShadowMath.HorizonBakeSun(f.ShadowSunActive, f.X, f.Y, f.Z, flat, y, 0f, out bx, out by, out bz);
            }
            var on = LowSunShadowMath.EvaluateShadowSun(LowSunShadowMath.IsEffectivelyEnabled(true, 0.80f), flat, y, 0f, y, 0.4f, 0.1f);
            var off = LowSunShadowMath.EvaluateShadowSun(LowSunShadowMath.IsEffectivelyEnabled(false, 0.80f), flat, y, 0f, y, 0.4f, 0.1f);
            var zero = LowSunShadowMath.EvaluateShadowSun(LowSunShadowMath.IsEffectivelyEnabled(true, 0f), flat, y, 0f, y, 0.4f, 0.1f);
            var moon = LowSunShadowMath.EvaluateShadowSun(true, flat, y, 0f, y, 0.1f, 0.4f);
            Bake(on, out float ox, out float oy, out float oz, out bool onMode);
            foreach ((string name, var frame) in new[] { ("off", off), ("0%", zero), ("moon selected", moon) })
            {
                Bake(frame, out float fx, out float fy, out float fz, out bool mode);
                float dot = ox * fx + oy * fy + oz * fz;
                c.True(onMode && !mode && Math.Abs(fy - y) < 1e-7f && Math.Abs(oy - LowSunShadowMath.ShadowSunMinY) < 1e-6f
                        && dot >= LodShadowMapMath.SunDotThreshold
                        && !HorizonSunDiscMath.CanReuseHorizonBake(true, onMode, mode, false, false, dot, false, false)
                        && !HorizonSunDiscMath.CanReuseHorizonBake(true, mode, onMode, false, false, dot, false, false)
                        && HorizonSunDiscMath.MustRebuildNow(true, onMode, mode, false, false),
                    $"on -> {name} (and back) at a fixed 1.2 deg sun and camera rebuilds the horizon bake though the sun is within tolerance");
            }
            c.True(HorizonSunDiscMath.CanReuseHorizonBake(true, true, true, false, false, 1f, false, false)
                    && HorizonSunDiscMath.CanReuseHorizonBake(true, false, false, false, false, 1f, false, false)
                    && !HorizonSunDiscMath.CanReuseHorizonBake(false, true, true, false, false, 1f, false, false)
                    && !HorizonSunDiscMath.CanReuseHorizonBake(true, true, true, false, false, 0.99f, false, false)
                    && !HorizonSunDiscMath.CanReuseHorizonBake(true, true, true, false, false, 1f, true, false)
                    && !HorizonSunDiscMath.CanReuseHorizonBake(true, true, true, false, false, 1f, false, true),
                "same mode, still sun, camera and heights reuse the bake; anything else rebuilds");
            c.True(horizonSrc.Contains("if (horizonShadowValid && HorizonSunDiscMath.MustRebuildNow(true, horizonShadowLowSunBake, lowSunBake,", StringComparison.Ordinal)
                    && horizonSrc.Contains("horizonShadowLowSunBake = lowSunBake;", StringComparison.Ordinal)
                    && horizonSrc.Contains("HorizonSunDiscMath.CanReuseHorizonBake(horizonShadowValid, horizonShadowLowSunBake, lowSunBake,", StringComparison.Ordinal),
                "a bake-mode change invalidates the map before reuse or the one-frame deferral, and each bake records its mode");
        }
        // The legacy fade the shaders keep for fade < 0 equals the quality-0 seam's off branch everywhere.
        foreach (float y in new[] { -0.02f, 0.003f, 0.01f, 0.03f, 0.05f, 0.2f })
            c.True(Math.Abs(SmoothStepRef(0.003f, 0.05f, y)
                    - LowSunShadowMath.SmoothStep(LowSunShadowMath.RampMinSunY, LowSunShadowMath.LegacyRampMaxSunY, y)) < 1e-7f,
                $"legacy far fade at sunY {y} is unchanged");
    }

    static float SmoothStepRef(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    static void Haze(Check c)
    {
        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        int haze = finish.IndexOf("terraColor.rgb = mix(terraColor.rgb, vhHazeColour, vhHaze);", StringComparison.Ordinal);
        int fade = finish.IndexOf("float fade = max(smoothstep(0.75, 1.0, dist), edgeFade);", StringComparison.Ordinal);
        c.True(haze > 0 && fade > haze,
            "distance haze is laid on before the far edge fades into Farseer's colour, so that join is unchanged");
        c.True(finish.Contains("float vhHorizDist = length(worldPos.xz);", StringComparison.Ordinal)
                && finish.Contains("float vhBeyond = vhHorizDist - vhHazeFrom;", StringComparison.Ordinal)
                && finish.Contains("if (vhBeyond > 0.0)", StringComparison.Ordinal),
            "and it starts at nothing at the vanilla edge");
        string[] uniforms = ["vhHazeStrength", "vhHazeDistance", "vhHazeFrom", "vhHazeColour"];
        foreach ((string variant, HashSet<string> names) in FarCloudShadowChecks.UniformsByProgram())
            foreach (string uniform in uniforms)
                c.True(names.Contains(uniform), $"{variant} declares {uniform}");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        foreach (string uniform in uniforms)
            c.True(renderer.Contains($"prog.Uniform(\"{uniform}\"", StringComparison.Ordinal), $"the frame uniforms hand over {uniform}");
        CloudLook look = new CloudLook(0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.9f, 9f, 0.2f, 0.3f, 0.4f, ShadowContrast: 0.2f);
        CloudLook cloudsReset = look.WithCloudDefaults(), shadowsReset = look.WithShadowDefaults(), hazeReset = look.WithHazeDefaults();
        c.True(cloudsReset.HazeStrength == 0.9f && cloudsReset.RainDensity == CloudLook.Default.RainDensity
                && cloudsReset.ShadowDepth == 0.1f && cloudsReset.ShadowContrast == 0.2f
                && shadowsReset.ShadowDepth == CloudLook.Default.ShadowDepth
                && shadowsReset.ShadowContrast == CloudLook.Default.ShadowContrast
                && shadowsReset.RainDensity == 0.1f && shadowsReset.HazeStrength == 0.9f
                && hazeReset.HazeStrength == CloudLook.Default.HazeStrength && hazeReset.ShadowDepth == 0.1f,
            "Defaults on Clouds, Shadows and Haze each reset only their own group");
        c.Eq(1f, (look with { ShadowContrast = 2.5f }).Normalize().ShadowContrast, "shadow contrast clamps to 1");
        c.Eq(0f, (look with { ShadowContrast = -0.5f }).Normalize().ShadowContrast, "shadow contrast clamps to 0");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<VintageHorizonsConfig>("{}")!;
        c.Eq(CloudLook.DefaultShadowContrast, legacy.ShadowFaceContrast, "existing configs receive the default shadow face contrast");
        foreach ((string variant, HashSet<string> names) in FarCloudShadowChecks.UniformsByProgram())
            c.True(names.Contains("vhShadowContrast"), $"{variant} declares vhShadowContrast");
        string vanillaShadows = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.VanillaShadows.cs"));
        string patcher = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render",
            "VanillaShadowShaderPatcher.cs"));
        c.True(renderer.Contains("prog.Uniform(\"vhShadowContrast\"", StringComparison.Ordinal)
                && vanillaShadows.Contains("SetUniform(program, \"vhShadowContrast\"", StringComparison.Ordinal)
                && finish.Contains("vhFaceFactor", StringComparison.Ordinal)
                && patcher.Contains("vhFaceFactor", StringComparison.Ordinal),
            "shadow face contrast is uploaded to both LOD and patched vanilla shaders and applied to cloud and terrain shadows");
        c.True(look with { HazeDistanceKm = 0f } is { } tooShort && tooShort.Normalize().HazeDistanceKm == 0.5f,
            "the haze distance never falls below half a kilometre");
    }

    /// <summary>A modifier with only an ambient colour and scene brightness, at the given weights.</summary>
    static Vintagestory.API.Common.AmbientModifier Modifier(float r, float g, float b, float colourWeight,
        float scene, float sceneWeight)
    {
        var m = new Vintagestory.API.Common.AmbientModifier().EnsurePopulated();
        m.AmbientColor = Vintagestory.API.MathTools.WeightedFloatArray.New(new[] { r, g, b }, colourWeight);
        m.SceneBrightness = Vintagestory.API.MathTools.WeightedFloat.New(scene, sceneWeight);
        return m;
    }

    static void SteadyLight(Check c)
    {
        var baseModifier = Modifier(1f, 1f, 1f, 1f, 1f, 1f);
        var modifiers = new List<KeyValuePair<string, Vintagestory.API.Common.AmbientModifier>>
        {
            new("sunglow", Modifier(1f, 0.8f, 0.6f, 0.5f, 1f, 0f)),
            new("weather", Modifier(0.5f, 0.5f, 0.5f, 1f, 0.4f, 1f)),
            new("night", Modifier(0f, 0f, 0f, 0f, 0.2f, 0.25f)),
        };
        var steady = LodSteadyFogColour.SteadyAmbient(baseModifier, modifiers, new Vintagestory.API.MathTools.Vec3f());
        // By hand: sunglow takes the colour half way to (1, 0.8, 0.6) = (1, 0.9, 0.8); weather is
        // skipped; night pulls the scene a quarter of the way to 0.2 = 0.8.
        c.True(Math.Abs(steady.X - 0.8f) < 1e-5 && Math.Abs(steady.Y - 0.72f) < 1e-5 && Math.Abs(steady.Z - 0.64f) < 1e-5,
            $"distant light is the game's blend without the player's own weather ({steady.X:0.###}, {steady.Y:0.###}, {steady.Z:0.###})");
        modifiers.RemoveAt(1);
        var noWeather = LodSteadyFogColour.SteadyAmbient(baseModifier, modifiers, new Vintagestory.API.MathTools.Vec3f());
        c.True(noWeather.X == steady.X && noWeather.Y == steady.Y && noWeather.Z == steady.Z,
            "and with no weather modifier at all it is the same light");
        // WeatherFreeAmbient omits only "weather" while keeping caves ("blackfogincaves") intact for vanilla.
        var withCaveAndWeather = new List<KeyValuePair<string, Vintagestory.API.Common.AmbientModifier>>
        {
            new("sunglow", Modifier(1f, 0.8f, 0.6f, 0.5f, 1f, 0f)),
            new("weather", Modifier(0.5f, 0.5f, 0.5f, 1f, 0.4f, 1f)),
            new("blackfogincaves", Modifier(0f, 0f, 0f, 0f, 0.5f, 1f)),
        };
        var weatherFree = LodSteadyFogColour.WeatherFreeAmbient(baseModifier, withCaveAndWeather, new Vintagestory.API.MathTools.Vec3f());
        c.True(Math.Abs(weatherFree.X - 0.5f) < 1e-5 && Math.Abs(weatherFree.Y - 0.45f) < 1e-5 && Math.Abs(weatherFree.Z - 0.4f) < 1e-5,
            $"WeatherFreeAmbient strips global rain dimming while keeping cave darkening ({weatherFree.X:0.###}, {weatherFree.Y:0.###}, {weatherFree.Z:0.###})");
        c.Eq(1f, LodSteadyFogColour.SteadyShadowIntensity(40f, -10f, 1f), "a high sun gives the whole intensity");
        c.Eq(0f, LodSteadyFogColour.SteadyShadowIntensity(1f, -10f, 1f), "below the game's 0.12 it is none, as the game's own fades");
        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        c.True(finish.Contains("vec3 vhAmbient = mix(rgbaAmbientIn, vhSteadyAmbient, vhSteady);", StringComparison.Ordinal)
                && finish.Contains("vec3 vhSky = sunLightLevel * vhAmbient;", StringComparison.Ordinal),
            "the shader lights far ground with the steady light and the seam with the game's own");
        string[] uniforms = ["vhSteadyAmbient", "vhSeamShadowIntensity", "vhSteadyShadowIntensity", "vhSteadyFrom", "vhSteadySpan"];
        foreach ((string variant, HashSet<string> names) in FarCloudShadowChecks.UniformsByProgram())
            foreach (string uniform in uniforms)
                c.True(names.Contains(uniform), $"{variant} declares {uniform}");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        foreach (string uniform in uniforms)
            c.True(renderer.Contains($"prog.Uniform(\"{uniform}\"", StringComparison.Ordinal), $"the frame uniforms hand over {uniform}");
    }

    static void LowSun(Check c)
    {
        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        int start = finish.IndexOf("vec3 vhSun = dot(vhShadowSunPos, vhShadowSunPos) > 0.0001 ? normalize(vhShadowSunPos) : normalize(sunPosition);", StringComparison.Ordinal);
        int end = finish.IndexOf("vec4 terraColor", StringComparison.Ordinal);
        string march = start >= 0 && end > start ? finish[start..end] : "";
        c.True(march.Length > 0 && !march.Contains("shadowIntensity", StringComparison.Ordinal),
            "terrain shadows follow the sun's own height, not the game's shadowIntensity, which fades at low sun and with the player's fog");
        c.True(march.Contains("vhCloudMix < 1.0", StringComparison.Ordinal)
                && march.Contains("mix(vhClearCap, vhCloudCap, vhCloudMix)", StringComparison.Ordinal),
            "and a cloud hiding the sun blends smoothly from clear-sky terrain shadow to overcast without bright edges");
    }

    static short[] EmptyColumns()
    {
        var tops = new short[64 * 64];
        Array.Fill(tops, (short)-1);
        return tops;
    }

    static void CellTops(Check c)
    {
        const int gs = 64;
        short[] tops = EmptyColumns();
        // One 8x8 cell at level 0: half its columns at y 100 (200 half blocks), half at 110.
        for (int z = 0; z < 8; z++)
            for (int x = 0; x < 8; x++)
                tops[z * gs + x] = (short)(x < 4 ? 200 : 220);
        ushort[]? cells = LodShadowHeightField.FromColumnTops(tops, gs, 1, Coarse, out int side);
        c.True(cells != null && side == 8, "a level-0 section is 8 coarse cells of 8 blocks a side");
        c.Eq(LodShadowHeightField.Encode(110f), cells![0], "a coarse cell preserves the highest bare-earth peak in its 8x8 footprint");
        c.Eq((ushort)0, cells[1], "a cell with no columns is unknown");
        c.True(LodShadowHeightField.FromColumnTops(tops, gs, 16, Coarse, out _) == null,
            "levels whose columns are wider than a cell give nothing");
        ushort[]? l3 = LodShadowHeightField.FromColumnTops(tops, gs, 8, Coarse, out int l3Side);
        c.True(l3 != null && l3Side == 64 && l3[0] == LodShadowHeightField.Encode(100f),
            "at level 3 each column is its own cell");
        c.Eq((ushort)(105 * 16), LodShadowHeightField.Encode(105f), "heights are stored as unorm16 of height/4096");
    }

    static void FineTops(Check c)
    {
        const int gs = 64;
        short[] tops = EmptyColumns();
        for (int z = 0; z < gs; z++)
            for (int x = 0; x < gs; x++)
                tops[z * gs + x] = 200;              // flat ground at y 100
        tops[10 * gs + 10] = 2 * 108;                // one spire/tree column at y 108
        ushort[]? fine = LodShadowHeightField.FromColumnTops(tops, gs, 1, Fine, out int side);
        c.True(fine != null && side == 32, "a level-0 section is 32 fine cells of 2 blocks a side");
        c.Eq(LodShadowHeightField.Encode(108f), fine![5 * side + 5],
            "a 1-block column raises its whole 2-block cell to its peak (the highest, not the mean)");
        c.Eq(LodShadowHeightField.Encode(100f), fine[5 * side + 6], "and the cell beside it stays at the ground");
        ushort[]? coarse = LodShadowHeightField.FromColumnTops(tops, gs, 1, Coarse, out _);
        c.Eq(LodShadowHeightField.Encode(108f), coarse![1 * 8 + 1],
            "the coarse bare-earth map also preserves a sharp 1-block peak at 100% height");
        c.True(LodShadowHeightField.FromColumnTops(tops, gs, 2, Fine, out _) != null
                && Fine.MaxLevel == 0,
            "the fine map takes level 0 only (the mesher asks it for nothing coarser)");
        c.True(Fine.ReachBlocks >= 900f, "the fine map reaches past where level 0 usually ends (about 930 blocks)");

        // Verify LodMesher excludes trees/foliage from Coarse ShadowTops while retaining them in
        // FineShadowTops and keeping sharp bare-earth rock peaks at 100% elevation.
        var cols = new List<(int Col, ulong[] Runs)>(gs * gs);
        for (int z = 0; z < gs; z++)
            for (int x = 0; x < gs; x++)
            {
                int col = LodSection.ColumnIndex(x, z);
                if (x == 10 && z == 10)
                {
                    // Cell (1, 1) [x=8..15, z=8..15]: tree reaching Y=122 above Y=100 soil.
                    cols.Add((col, [
                        LodSection.PackRun(2, 122, 115),
                        LodSection.PackRun(3, 115, 100),
                        LodSection.PackRun(0, 100, 95),
                    ]));
                }
                else if (x == 18 && z == 10)
                {
                    // Cell (2, 1) [x=16..23, z=8..15]: razor-sharp 1-block bare rock peak reaching Y=145.
                    cols.Add((col, [LodSection.PackRun(1, 145, 95)]));
                }
                else
                {
                    cols.Add((col, [LodSection.PackRun(0, 100, 95)]));
                }
            }
        LodSection sec = Fixtures.Section(cols.ToArray());
        sec.Palette.Clear();
        sec.Palette.Add(new LodPaletteEntry { BlockId = 1, Color = 0x557733 });
        sec.Palette.Add(new LodPaletteEntry { BlockId = 2, Color = 0x888888 });
        sec.Palette.Add(new LodPaletteEntry { BlockId = 3, Color = 0x226622 });
        sec.Palette.Add(new LodPaletteEntry { BlockId = 4, Color = 0x664422 });

        bool[] nonTerrain = [false, false, false, true, true];
        var mesh = LodMesher.BuildMesh(new MeshJob
        {
            Key = LodWorld.SectionKey(0, 0, 0),
            Self = SectionSnapshot.Of(sec, nonTerrainShadow: nonTerrain),
            Neighbors = new SectionSnapshot?[8],
        });
        c.Eq(LodShadowHeightField.Encode(100f), mesh.ShadowTops![1 * 8 + 1],
            "Coarse bare-earth ShadowTops ignores tree leaves and grown trunks completely");
        c.Eq(LodShadowHeightField.Encode(145f), mesh.ShadowTops[1 * 8 + 2],
            "Coarse bare-earth ShadowTops keeps 100% of a sharp 1-block rock peak");
        c.Eq(LodShadowHeightField.Encode(122f), mesh.FineShadowTops![5 * 32 + 5],
            "FineShadowTops still records the tree canopy for the non-3D-map fallback");

        // Block policy: leaves, plants, snow and grown/resin logs are excluded; stone and placed logs stay.
        var leafBlock = new Vintagestory.API.Common.Block { BlockMaterial = Vintagestory.API.Common.EnumBlockMaterial.Leaves };
        var bushBlock = new Vintagestory.API.Common.Block { BlockMaterial = Vintagestory.API.Common.EnumBlockMaterial.Plant };
        var grownLog = new Vintagestory.API.Common.Block
        {
            BlockMaterial = Vintagestory.API.Common.EnumBlockMaterial.Wood,
            Code = new Vintagestory.API.Common.AssetLocation("game:log-grown-pine-ud"),
        };
        var placedLog = new Vintagestory.API.Common.Block
        {
            BlockMaterial = Vintagestory.API.Common.EnumBlockMaterial.Wood,
            Code = new Vintagestory.API.Common.AssetLocation("game:log-placed-pine-ud"),
        };
        var stoneBlock = new Vintagestory.API.Common.Block { BlockMaterial = Vintagestory.API.Common.EnumBlockMaterial.Stone };
        c.True(LodBlockPolicy.IsNonTerrainShadow(leafBlock)
                && LodBlockPolicy.IsNonTerrainShadow(bushBlock)
                && LodBlockPolicy.IsNonTerrainShadow(grownLog)
                && !LodBlockPolicy.IsNonTerrainShadow(placedLog)
                && !LodBlockPolicy.IsNonTerrainShadow(stoneBlock),
            "LodBlockPolicy.IsNonTerrainShadow excludes leaves, plants and natural tree trunks while keeping stone and placed wood");
    }

    static LodShadowHeightField Field(LodShadowHeightField.Shape shape, double x = 0, double z = 0)
    {
        var field = new LodShadowHeightField(19, shape);
        field.Follow(x, z);
        return field;
    }

    static ushort[] Flat(int side, float height)
    {
        var values = new ushort[side * side];
        Array.Fill(values, LodShadowHeightField.Encode(height));
        return values;
    }

    static void Stamping(Check c)
    {
        LodShadowHeightField field = Field(Coarse);
        field.Put(1, 2, 0, 0, Flat(32, 80f), 32);
        c.Eq(LodShadowHeightField.Encode(80f), field.ValueAt(3, 3), "a section writes its cells");
        field.Put(2, 0, 0, 0, Flat(8, 90f), 8);
        c.Eq(LodShadowHeightField.Encode(90f), field.ValueAt(3, 3), "a finer level overwrites a coarser one");
        field.Put(1, 2, 0, 0, Flat(32, 70f), 32);
        c.Eq(LodShadowHeightField.Encode(90f), field.ValueAt(3, 3), "and a coarser one never overwrites it back");
        c.Eq(LodShadowHeightField.Encode(70f), field.ValueAt(20, 20), "while it still fills the cells only it covers");
        field.Put(3, 4, 0, 0, Flat(64, 50f), 64);
        c.True(field.StampCount == 2, "sections coarser than the field's level are ignored");
        LodShadowHeightField fine = Field(Fine);
        fine.Put(4, 1, 0, 0, Flat(64, 50f), 64);
        c.True(fine.StampCount == 0, "the fine map ignores level 1");
    }

    static void RingFollowsTheCamera(Check c)
    {
        int size = Coarse.Size, cell = Coarse.CellBlocks;
        LodShadowHeightField field = Field(Coarse);
        field.Put(1, 0, 0, 0, Flat(8, 60f), 8);
        int far = size * cell;
        // A section exactly one ring further east lands in the same texels as the first.
        field.Put(2, 0, far, 0, Flat(8, 120f), 8);
        c.Eq(LodShadowHeightField.Encode(60f), field.ValueAt(0, 0),
            "a section outside the window is kept but not written over the cells inside it");
        field.Follow(far, 0);
        c.Eq(LodShadowHeightField.Encode(120f), field.ValueAt(size, 0),
            "once the window reaches it, it is written from its stamp");
        c.Eq((ushort)0, field.ValueAt(0, 0), "and the cells that left the window read as nothing, not as stale land");

        // A partial move: the strip that enters is cleared and refilled, the strip that leaves
        // gives its texels to it without leaking its old land.
        LodShadowHeightField moving = Field(Coarse);
        moving.Put(10, 0, -4000, 0, Flat(8, 33f), 8);   // cells -500..-493, inside at first
        moving.Put(11, 0, 4800, 0, Flat(8, 77f), 8);    // cells 600..607, outside at first
        moving.Put(12, 0, -2400, 0, Flat(8, 44f), 8);   // cells -300..-293, inside before and after
        c.Eq((ushort)0, moving.ValueAt(600, 0), "a section beyond the window waits");
        moving.Follow(800, 0);                           // camera cell 100: the window moves 100 cells east
        c.Eq(LodShadowHeightField.Encode(77f), moving.ValueAt(600, 0), "the strip that enters is filled from its stamps");
        c.Eq((ushort)0, moving.ValueAt(-500 + size, 0),
            "and the texel the departed cell held reads as nothing for the cell that took it over");
        c.Eq(LodShadowHeightField.Encode(44f), moving.ValueAt(-300, 0), "cells that stay keep their land");

        field.Follow(far + 10, 0);
        c.Eq(LodShadowHeightField.Encode(120f), field.ValueAt(size, 0), "a small move keeps the window where it is");
        foreach (LodShadowHeightField.Shape shape in new[] { Coarse, Fine })
            c.True(shape.ReachBlocks < (shape.Size / 2 - shape.RecentreCells) * shape.CellBlocks
                    && (shape.Size & (shape.Size - 1)) == 0,
                $"the shader's reach stays inside what the {shape.CellBlocks}-block ring always holds, and the ring is a power of two");
    }

    static void Wiring(Check c)
    {
        string[] uniforms = ["vhShadowHeights", "vhTerrainShadowStrength", "vhSeamTerrainShadow", "vhShadowWrap", "vhShadowSpan", "vhShadowReach",
            "vhFineShadowHeights", "vhSmallShadowShare", "vhFineShadowWrap", "vhFineShadowSpan", "vhFineShadowReach"];
        foreach ((string variant, HashSet<string> names) in FarCloudShadowChecks.UniformsByProgram())
            foreach (string uniform in uniforms)
                c.True(names.Contains(uniform), $"{variant} declares {uniform}");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        foreach (string uniform in uniforms.Where(u => !u.EndsWith("Heights", StringComparison.Ordinal)))
            c.True(renderer.Contains($"prog.Uniform(\"{uniform}\"", StringComparison.Ordinal), $"the frame uniforms hand over {uniform}");
        foreach ((string name, string field, string unit) in new[]
                 {
                     ("vhShadowHeights", "shadowHeights", "ShadowHeightsUnit"),
                     ("vhFineShadowHeights", "fineShadowHeights", "FineShadowHeightsUnit"),
                 })
            c.True(renderer.Contains($"prog.BindTexture2D(\"{name}\", {field}.TextureId, {unit})", StringComparison.Ordinal)
                    && renderer.Contains($"target.BindTexture2D(\"{name}\", {field}.TextureId, {unit})", StringComparison.Ordinal),
                $"{name} is bound with the frame uniforms and again where the renderer re-binds its samplers");
        c.True(LodTerrainSamplerLayout.Bindings.Count(b => b.Unit == LodTerrainSamplerLayout.ShadowHeights) == 1
                && LodTerrainSamplerLayout.Bindings.Count(b => b.Unit == LodTerrainSamplerLayout.FineShadowHeights) == 1,
            "each height map has a unit of its own");
        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        int gate = finish.IndexOf("if (vhCloudMix < 1.0 && vhTerrainShadowStrength > 0.0", StringComparison.Ordinal);
        int read = finish.IndexOf("texture(vhShadowHeights", StringComparison.Ordinal);
        c.True(gate >= 0 && read > gate, "the shader reads the coarse map only behind its strength");
        int fineKeep = finish.IndexOf("float vhFineKeep = vhUse3dMap ? vhFallbackKeep : 1.0;", StringComparison.Ordinal);
        int fineGate = finish.IndexOf("if (vhFineKeep > 0.0 && vhSmallShadowShare > vhShadowed", StringComparison.Ordinal);
        int fineRead = finish.IndexOf("texture(vhFineShadowHeights", StringComparison.Ordinal);
        c.True(fineKeep > gate && fineGate > fineKeep && fineRead > fineGate,
            "and the fine height-map raymarch runs only behind both strengths and !vhUse3dMap (or the low-sun no-horizon fallback's fading share)");
        c.True(CloudLook.Default.TerrainShadows > 0f && CloudLook.Default.SmallShadows > 0f,
            "terrain shadows and small ones are on by default");
    }

    /// <summary>
    /// 0.5.4-dev.13: horizon shadow 1-frame stagger, shadow-height upload gating, and zero-LOH
    /// block-table staging parity (including in-place bush visibility toggles and Clear() shrink).
    /// </summary>
    static void PrepareStaggerAndBlockTableStaging(Check c)
    {
        c.True(LodTerrainRenderer.ShouldDeferHorizonShadowRefresh(
                lodShadowRebuilt: true, horizonValid: true, alreadyDeferred: false, out bool nextDeferred)
            && nextDeferred,
            "3D shadow rebuild staggers an existing horizon shadow refresh by 1 frame");
        c.False(LodTerrainRenderer.ShouldDeferHorizonShadowRefresh(
                lodShadowRebuilt: true, horizonValid: false, alreadyDeferred: false, out nextDeferred)
            || nextDeferred,
            "initial horizon shadow build is never deferred");
        c.False(LodTerrainRenderer.ShouldDeferHorizonShadowRefresh(
                lodShadowRebuilt: true, horizonValid: true, alreadyDeferred: true, out nextDeferred)
            || nextDeferred,
            "horizon shadow deferral is bounded to 1 consecutive frame");
        c.False(LodTerrainRenderer.ShouldDeferHorizonShadowRefresh(
                lodShadowRebuilt: false, horizonValid: true, alreadyDeferred: true, out nextDeferred)
            || nextDeferred,
            "a quiet frame clears deferral state");

        // 0.5.4-dev.15 / dev.17: dual-channel RG16 horizon shadow map stores both R=far (t>=48) and G=full (t>=8),
        // independent of vhUse3dMap, so steep mountain tops past 480b keep upper-ridge self-shadowing.
        string horizonCs = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.HorizonShadowMap.cs"));
        string horizonFsh = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaders", "lodhorizonshadow.fsh"));
        string fogVolFsh = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaders", "lodsilhouettefogvolume.fsh"));
        c.True(horizonCs.Contains("PixelInternalFormat.Rgba16,", StringComparison.Ordinal)
                && horizonCs.Contains("TextureTarget.Texture2DArray", StringComparison.Ordinal)
                && horizonCs.Contains("FramebufferAttachment.ColorAttachment1", StringComparison.Ordinal)
                && !horizonCs.Contains("PixelInternalFormat.Rg16", StringComparison.Ordinal)
                && !horizonCs.Contains("vhUse3dMap", StringComparison.Ordinal),
            "horizon shadow target is a two-layer RGBA16 array written by one MRT pass and mode-independent");
        c.True(!horizonFsh.Contains("vhUse3dMap", StringComparison.Ordinal)
                && horizonFsh.Contains("float t = 8.0;", StringComparison.Ordinal)
                && horizonFsh.Contains("if (t >= 48.0)", StringComparison.Ordinal)
                && horizonFsh.Contains("farCeil = max(farCeil, h - climbFar);", StringComparison.Ordinal)
                && horizonFsh.Contains("float sFar = (h - baseY) / dFar;", StringComparison.Ordinal)
                && fogVolFsh.Contains("vec3((point.xz + vhShadowWrap) / vhShadowSpan, 1.0), 0.0);", StringComparison.Ordinal)
                && fogVolFsh.Contains("float shadowed = vhSampleHorizonShadow(horizonTex, worldY, 0.5, 3.0);", StringComparison.Ordinal)
                && fogVolFsh.Contains("float shade = mix(clearCap, cloudCap, cloudMix);", StringComparison.Ordinal),
            "lodhorizonshadow bakes R=far(>=48) and G=full(>=8) in one pass and seam fog matches terrain G ramp (+0.5/3.0) and clear/cloud blend");

        var field = new LodShadowHeightField(256, Coarse);
        c.True(field.NeedsUpload, "an uninitialized shadow height field requires an upload");

        static TextureAtlasPosition Rect(float x1) => new()
        {
            atlasTextureId = 5, atlasNumber = 0, x1 = x1, y1 = 0.1f, x2 = x1 + 0.01f, y2 = 0.11f,
        };
        TextureAtlasPosition[] rock = { Rect(0.1f), Rect(0.2f), Rect(0.3f) };
        var registry = new LodBlockTextureRegistry(block => block.BlockId switch
        {
            1 => new(rock[0], null, 0x00102030, 0x00102030, Variation: new(0, rock, rock, rock)),
            2 => new(Rect(0.4f), null, 0x00224422, 0x00224422, DenseLeaves: Rect(0.45f), DenseLeavesMean: 0x00113311),
            _ => new(Rect(0.5f), null, 0x00405060, 0x00405060),
        });
        registry.SlotFor(new Block { BlockId = 1 }, 0x00AABBCC);
        registry.SlotFor(new Block { BlockId = 2 }, 0x00224422);
        registry.SlotFor(new Block { BlockId = 3 }, 0x00405060);

        static float[] ReferenceCopy(LodBlockTextureRegistry r)
        {
            int total = LodBlockTextureRegistry.MaxSlots * LodBlockTextureRegistry.TableRows * 4;
            var expected = new float[total];
            IReadOnlyList<float> table = r.Table;
            for (int slot = 0; slot < LodBlockTextureRegistry.MaxSlots; slot++)
            {
                int from = slot * LodBlockTextureRegistry.FloatsPerSlot;
                for (int row = 0; row < LodBlockTextureRegistry.RowsPerSlot; row++)
                {
                    int at = (row * LodBlockTextureRegistry.MaxSlots + slot) * 4;
                    expected[at + 0] = table[from + row * 4 + 0];
                    expected[at + 1] = table[from + row * 4 + 1];
                    expected[at + 2] = table[from + row * 4 + 2];
                    expected[at + 3] = table[from + row * 4 + 3];
                }
            }
            IReadOnlyList<float> pool = r.Pool;
            int poolAt = LodBlockTextureRegistry.RowsPerSlot * LodBlockTextureRegistry.MaxSlots * 4;
            for (int i = 0; i < pool.Count; i++) expected[poolAt + i] = pool[i];
            return expected;
        }

        int totalFloats = LodBlockTextureRegistry.MaxSlots * LodBlockTextureRegistry.TableRows * 4;
        var staged = new float[totalFloats];
        int stagedSlotEnd = 0, stagedPool = 0;
        LodTerrainRenderer.StageBlockTextureTable(registry, staged, ref stagedSlotEnd, ref stagedPool);
        c.True(staged.AsSpan().SequenceEqual(ReferenceCopy(registry)),
            "StageBlockTextureTable matches full-table layout bit-for-bit");

        // In-place mutation (dense leaves toggled from default true to false) must actually
        // change the staging buffer and match the full reference copy bit-for-bit.
        c.True(registry.DenseLeavesShown, "precondition: DenseLeavesShown defaults to true");
        float[] beforeToggle = (float[])staged.Clone();
        registry.DenseLeavesShown = false;
        LodTerrainRenderer.StageBlockTextureTable(registry, staged, ref stagedSlotEnd, ref stagedPool);
        c.False(staged.AsSpan().SequenceEqual(beforeToggle),
            "toggling DenseLeavesShown mutates the persistent staging buffer");
        c.True(staged.AsSpan().SequenceEqual(ReferenceCopy(registry)),
            "in-place DenseLeavesShown mutation updates the persistent staging buffer bit-for-bit");

        // Clear() followed by fewer slots must clear stale tail slots and pool entries.
        registry.Clear();
        registry.SlotFor(new Block { BlockId = 3 }, 0x00405060);
        LodTerrainRenderer.StageBlockTextureTable(registry, staged, ref stagedSlotEnd, ref stagedPool);
        c.True(staged.AsSpan().SequenceEqual(ReferenceCopy(registry)),
            "Clear() shrink clears stale slots and pool entries in the persistent staging buffer");

        // Rejected refresh must not advance liveVersion, must mark failed, and must preserve an
        // existing live texture for already-published meshes.
        int liveVersion = 7;
        bool tableLive = true;
        bool tableFailed = false;
        c.False(LodTerrainRenderer.CommitBlockTableUpload(
                uploadSucceeded: false, candidateVersion: 8, hasPreviousTexture: true,
                ref liveVersion, ref tableLive, ref tableFailed),
            "a rejected table upload reports failure");
        c.Eq(7, liveVersion, "a rejected upload does not advance blockTableVersion");
        c.True(tableFailed, "a rejected upload disables further table refreshes");
        c.True(tableLive, "an existing live texture stays live until its meshes retire");

        bool noPrevLive = false;
        bool noPrevFailed = false;
        int noPrevVersion = -1;
        c.False(LodTerrainRenderer.CommitBlockTableUpload(
                uploadSucceeded: false, candidateVersion: 1, hasPreviousTexture: false,
                ref noPrevVersion, ref noPrevLive, ref noPrevFailed),
            "a rejected initial upload reports failure");
        c.Eq(-1, noPrevVersion, "initial failure leaves version unchanged");
        c.False(noPrevLive, "initial failure never marks blockTexturesLive");
        c.True(noPrevFailed, "initial failure marks blockTableFailed");
    }

    static void WaterDepthScaleNormalization(Check c)
    {
        // 1. Guard the hardcoded vanilla 3000-block reference far plane against the installed engine.
        var camera = new Vintagestory.Client.NoObf.Camera();
        c.Eq(VanillaShadowShaderPatcher.VanillaReferenceZFar, camera.ZFar,
            "installed Camera.ZFar matches VanillaShadowShaderPatcher.VanillaReferenceZFar (3000)");

        // 2. Pin the corrected G331 fact: ShaderRegistry's recursive include expansion puts
        //    fogandlight.fsh into our terrain, water OIT, and silhouette fragment programs, so
        //    ShaderProgramBase.Use() uploads live zNear/zFar to them too.
        string gameShaders = Path.Combine(GameAssemblies.GamePath, "assets", "game", "shaders");
        string gameIncludes = Path.Combine(GameAssemblies.GamePath, "assets", "game", "shaderincludes");
        string modShaders = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaders");
        string modIncludes = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes");

        var includeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in new[] { gameIncludes, gameShaders, modIncludes, modShaders })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                includeMap[Path.GetFileName(file)] = File.ReadAllText(file);
        }

        static string ExpandWithSet(string code, Dictionary<string, string> map, HashSet<string> seen)
        {
            return System.Text.RegularExpressions.Regex.Replace(code, @"^#include\s+(.*)$", m =>
            {
                string key = m.Groups[1].Value.Trim().ToLowerInvariant();
                if (!seen.Add(key)) return "";
                return map.TryGetValue(key, out string? body) ? ExpandWithSet(body, map, seen) : "";
            }, System.Text.RegularExpressions.RegexOptions.Multiline);
        }

        foreach (string modFrag in new[] { "lodterrainpacked.fsh", "lodwateroit.fsh", "lodwateroitindirect.fsh", "lodsilhouette.fsh" })
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ExpandWithSet(File.ReadAllText(Path.Combine(modShaders, modFrag)), includeMap, seen);
            c.True(seen.Contains("fogandlight.fsh"),
                $"{modFrag} recursively includes fogandlight.fsh so ShaderProgramBase.Use() uploads zNear/zFar");
        }

        // 3. Verify all 8 vanilla underwater consumers, instanced (no murk), and failure isolation.
        string[] allUnderwaterConsumers =
        [
            "chunkopaque", "chunktopsoil", "chunktransparent", "chunkliquid",
            "entityanimated", "standard", "particlescube", "particlesquad",
        ];
        foreach (string passName in allUnderwaterConsumers)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string expanded = ExpandWithSet(File.ReadAllText(Path.Combine(gameShaders, passName + ".fsh")), includeMap, seen);
            c.True(seen.Contains("fogandlight.fsh") && seen.Contains("underwatereffects.fsh"),
                $"{passName}.fsh includes fogandlight.fsh and underwatereffects.fsh");

            bool changed = VanillaShadowShaderPatcher.TryPatchWaterDepthScale(
                expanded, out string patched, out bool patchedFoam, out bool patchedMurk, out string? diag);
            c.True(changed && diag == null, $"{passName}.fsh water depth-scale patch succeeds cleanly");
            c.True(patchedMurk, $"{passName}.fsh rewrites getUnderwaterMurkiness()");
            c.Eq(passName == "chunkliquid", patchedFoam, $"{passName}.fsh foam rewrite matches pass");
            c.True(patched.Contains(VanillaShadowShaderPatcher.WaterDepthNormDecl, StringComparison.Ordinal),
                $"{passName}.fsh declares vhWaterDepthNorm");
            c.False(patched.Contains("*350.0", StringComparison.Ordinal),
                $"{passName}.fsh leaves no unscaled *350.0 murk term");
            c.True(patched.Contains("return 1-(ldepth1+ldepth2+ldepth3)/3.0;", StringComparison.Ordinal),
                $"{passName}.fsh leaves getSkyMurkiness() untouched");

            // Idempotency: patching an already-patched shader is a no-op.
            bool second = VanillaShadowShaderPatcher.TryPatchWaterDepthScale(
                patched, out string patchedTwice, out bool foam2, out bool murk2, out string? diag2);
            c.True(!second && !foam2 && !murk2 && diag2 == null && patchedTwice == patched,
                $"{passName}.fsh water depth-scale patch is idempotent");
        }

        // Particles are NOT shadow targets (no injected shadow samplers or vhVanillaShadowsOn).
        c.False(VanillaShadowShaderPatcher.IsShadowTarget("particlescube"),
            "particlescube is excluded from shadow injection");
        c.False(VanillaShadowShaderPatcher.IsShadowTarget("particlesquad"),
            "particlesquad is excluded from shadow injection");

        // instanced does not include underwatereffects.fsh: water depth-scale is a clean no-op.
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string instancedFrag = ExpandWithSet(File.ReadAllText(Path.Combine(gameShaders, "instanced.fsh")), includeMap, seen);
            c.False(seen.Contains("underwatereffects.fsh"), "instanced.fsh does not include underwatereffects.fsh");
            bool instChanged = VanillaShadowShaderPatcher.TryPatchWaterDepthScale(
                instancedFrag, out _, out bool pf, out bool pm, out string? diag);
            c.True(!instChanged && !pf && !pm && diag == null, "instanced.fsh is left untouched by water depth-scale");
        }

        // Failure isolation: missing or duplicated water anchors never break shadow patching.
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string liquidFrag = ExpandWithSet(File.ReadAllText(Path.Combine(gameShaders, "chunkliquid.fsh")), includeMap, seen);
            c.True(VanillaShadowShaderPatcher.TryPatchFragment(liquidFrag, out string shadowPatched, out _),
                "shadow patch succeeds on chunkliquid");
            string noWaterAnchors = shadowPatched
                .Replace(VanillaShadowShaderPatcher.ChunkLiquidFoamDiffAnchor, "// removed foam", StringComparison.Ordinal)
                .Replace(VanillaShadowShaderPatcher.UnderwaterMurkReturnAnchor, "// removed murk", StringComparison.Ordinal);
            bool changed = VanillaShadowShaderPatcher.TryPatchWaterDepthScale(
                noWaterAnchors, out string afterMissing, out bool pf, out bool pm, out string? diag);
            c.True(!changed && !pf && !pm && diag == null && afterMissing == noWaterAnchors
                && afterMissing.Contains("vhVanillaShadowsOn", StringComparison.Ordinal),
                "missing water anchors fail open cleanly without dropping shadow injection");

            string dupMurk = liquidFrag.Replace(
                VanillaShadowShaderPatcher.UnderwaterMurkReturnAnchor,
                VanillaShadowShaderPatcher.UnderwaterMurkReturnAnchor + "\n"
                + VanillaShadowShaderPatcher.UnderwaterMurkReturnAnchor,
                StringComparison.Ordinal);
            bool dupChanged = VanillaShadowShaderPatcher.TryPatchWaterDepthScale(
                dupMurk, out _, out bool dupFoam, out bool dupMurkApplied, out string? dupDiag);
            c.True(dupChanged && dupFoam && !dupMurkApplied && dupDiag != null && dupDiag.Contains("duplicated", StringComparison.Ordinal),
                "duplicate murk anchor is skipped with diagnostic while unique foam anchor still patches");
        }

        // 4. CPU numerical invariance across zFar = 3000..33280 and zNear = 0.025..0.1.
        static float EncodeDepth(float eyeDepth, float zNear, float zFar)
        {
            float ndc = (zFar + zNear - 2f * zNear * zFar / eyeDepth) / (zFar - zNear);
            return 0.5f * (ndc + 1f);
        }
        static float LinearDepth(float depthSample, float zNear, float zFar)
        {
            float ndc = 2f * depthSample - 1f;
            return 2f * zNear / (zFar + zNear - ndc * (zFar - zNear));
        }

        float[] testZFars = [3000f, 8704f, 16896f, 33280f];
        float[] testZNears = [0.025f, 0.06f, 0.1f];
        float[] testEyes = [10f, 50f, 100f];
        float[] testGaps = [0.25f, 0.5f, 1.0f, 2.0f, 5.0f, 10.0f];

        foreach (float zNear in testZNears)
        {
            foreach (float eye in testEyes)
            {
                // Tight near/mid-field tolerance (well below 1% of [0,1] output) so any foam/murk drift fails.
                double depthTol = 0.02;

                foreach (float gapBlocks in testGaps)
                {
                    float refOwn = LinearDepth(EncodeDepth(eye, zNear, 3000f), zNear, 3000f);
                    float refBed = LinearDepth(EncodeDepth(eye + gapBlocks, zNear, 3000f), zNear, 3000f);
                    float refDiffTotal = Math.Min((25f / 16f) * MathF.Abs(refOwn - refBed), 0.05f);
                    float refFoam = Math.Clamp(1f - refDiffTotal * 1500f, 0f, 1f);
                    float refLava = Math.Clamp(1f - refDiffTotal * 1000f, 0f, 1f);
                    float refMurk = Math.Clamp(MathF.Max(0f, refBed - refOwn) * 350f, 0f, 1f);

                    foreach (float zFar in testZFars)
                    {
                        float scale = zFar / VanillaShadowShaderPatcher.VanillaReferenceZFar;
                        float own = LinearDepth(EncodeDepth(eye, zNear, zFar), zNear, zFar);
                        float bed = LinearDepth(EncodeDepth(eye + gapBlocks, zNear, zFar), zNear, zFar);
                        float signedDiff = (own - bed) * scale;
                        float diffTotal = Math.Min((25f / 16f) * (signedDiff < 0.001f ? MathF.Abs(signedDiff) : 0f), 0.05f);
                        float foam = Math.Clamp(1f - diffTotal * 1500f, 0f, 1f);
                        float lava = Math.Clamp(1f - diffTotal * 1000f, 0f, 1f);
                        float murk = Math.Clamp(MathF.Max(0f, bed - own) * (350f * scale), 0f, 1f);

                        c.Near(refFoam, foam, depthTol * 2.0, $"foam invariance n={zNear} e={eye} g={gapBlocks} zFar={zFar}");
                        c.Near(refLava, lava, depthTol * 2.0, $"lava foam invariance n={zNear} e={eye} g={gapBlocks} zFar={zFar}");
                        c.Near(refMurk, murk, depthTol, $"murk invariance n={zNear} e={eye} g={gapBlocks} zFar={zFar}");
                    }
                }

                // Foreground grass guard (0.001 = 3.0 blocks in front of water) and clear-sky depth (1.0).
                foreach (float zFar in testZFars)
                {
                    float scale = zFar / VanillaShadowShaderPatcher.VanillaReferenceZFar;
                    float own = LinearDepth(EncodeDepth(eye, zNear, zFar), zNear, zFar);
                    float grassNear = LinearDepth(EncodeDepth(eye - 2.0f, zNear, zFar), zNear, zFar);
                    float grassFar = LinearDepth(EncodeDepth(eye - 4.0f, zNear, zFar), zNear, zFar);
                    c.True((own - grassNear) * scale < 0.001f, $"2m foreground stays below 0.001 guard at zFar={zFar}");
                    c.True((own - grassFar) * scale >= 0.001f, $"4m foreground is rejected by 0.001 guard at zFar={zFar}");

                    float clear = LinearDepth(1.0f, zNear, zFar);
                    c.Eq(0f, Math.Clamp(MathF.Max(0f, own - clear) * (350f * scale), 0f, 1f),
                        $"clear liquidDepth=1.0 gives zero murk at zFar={zFar}");
                    float skyGap = (own - clear) * scale;
                    c.True(skyGap < 0f && Math.Min(MathF.Abs(skyGap), 0.05f) >= 0.05f - 1e-6f,
                        $"clear scene depth=1.0 suppresses foam cleanly at zFar={zFar}");
                }
            }

            // chunkliquid.fsh:85-86 discard threshold (murk > 0.05 in zero fog => ~0.429 blocks).
            foreach (float zFar in testZFars)
            {
                float scale = zFar / VanillaShadowShaderPatcher.VanillaReferenceZFar;
                float water = LinearDepth(EncodeDepth(50f, zNear, zFar), zNear, zFar);
                float below = LinearDepth(EncodeDepth(50.3f, zNear, zFar), zNear, zFar);
                float above = LinearDepth(EncodeDepth(50.6f, zNear, zFar), zNear, zFar);
                float murkBelow = Math.Clamp(MathF.Max(0f, below - water) * (350f * scale), 0f, 1f);
                float murkAbove = Math.Clamp(MathF.Max(0f, above - water) * (350f * scale), 0f, 1f);
                c.True(murkBelow < 0.05f && murkAbove > 0.05f,
                    $"chunkliquid discard threshold holds at ~0.429 blocks for zNear={zNear}, zFar={zFar}");
            }
        }
    }
}
