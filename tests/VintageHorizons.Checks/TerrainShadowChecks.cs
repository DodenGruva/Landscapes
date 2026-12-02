using Vintagestory.API.Client;
using Vintagestory.API.Common;
using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Terrain shadows (0.5.3-dev.17, small ones dev.18): the coarse map averages each 8-block cell's
/// column tops and the fine map keeps the highest of each 2-block cell, the finer level wins, the
/// ring follows the camera without stale cells, and every terrain program declares what the
/// renderer hands it. The GPU half (upload, the march) is only read here.
/// </summary>
public static class TerrainShadowChecks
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
        Haze(c);
        OnVanillaTerrain(c);
        Lod3dShadowMap(c);
        PrepareStaggerAndBlockTableStaging(c);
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
        string patcherSrc = File.ReadAllText(Path.Combine(root, "src", "Render", "VanillaShadowShaderPatcher.cs"));
        string vanillaShadowsSrc = File.ReadAllText(Path.Combine(root, "src", "Render", "LodTerrainRenderer.VanillaShadows.cs"));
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
            string[] requiredSamplers = ["vhShadowHeights", "vhFineShadowHeights", "vhCloudShadowBounds", "vhCloudShadowProjection", "vhHorizonShadowMap"];
            string[] requiredUniforms = ["vhVanillaShadowsOn", "vhCameraY", "vhSunPos", "vhDirectShadow",
                "vhCloudFadeOn", "vhCloudShadowStrength", "vhCloudMixScale", "vhShadowWrap", "vhShadowSpan", "vhShadowReach",
                "vhSmallShadowShare", "vhFineShadowWrap", "vhFineShadowSpan", "vhFineShadowReach",
                "vhHorizonShadowReady", "vhVanillaCastReach", "vhVanillaShadowMatrix", "vhShadowSplitDebug"];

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
        string[] sharedHorizonHandoff =
        [
            "vhHorizonBoxFade = smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, vhBoxDist);",
            "vhShadowed = mix(vhHorizonFarShadow, vhHorizonFullShadow, vhHorizonNearBlend);",
            "vhShadowed = mix(max(vhShadowed, vhShadow3d), vhHorizonFullShadow, vhHorizonBoxFade);",
        ];
        foreach (string line in sharedHorizonHandoff)
            c.True(finish.Contains(line, StringComparison.Ordinal) && patcherSrc.Contains(line, StringComparison.Ordinal),
                "vanilla world shaders and cached LOD terrain share the dual-channel horizon handoff: " + line);
        c.True(finish.Contains("float vhNearOccluderBox = length(worldPos.xz + vhSunDir * 48.0 + vhLodShadowOffset.xz);", StringComparison.Ordinal)
                && patcherSrc.Contains("float vhNearOccluderBox = length(vhWorldPos.xz + vhSunDir * 48.0 + vhLodShadowOffset.xz);", StringComparison.Ordinal),
            "both LOD and vanilla advance the horizon near-blend by the 48-block occluder offset");
        string horizonVsh = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaders", "lodhorizonshadow.vsh"));
        string horizonFsh = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaders", "lodhorizonshadow.fsh"));
        c.True(horizonVsh.All(ch => ch < 128) && horizonFsh.All(ch => ch < 128)
                && horizonFsh.Contains("vhHeightField", StringComparison.Ordinal)
                && horizonFsh.Contains("texelFetch", StringComparison.Ordinal)
                && !horizonFsh.Contains("vhLodCenterRel", StringComparison.Ordinal)
                && LodTerrainRenderer.HorizonShadowMapResolution == 1024,
            "lodhorizonshadow shaders are pure ASCII and sweep the bare-earth peak height field at 1024x1024 via texelFetch");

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
                && vanillaShadowsSrc.Contains("GameShadowDarkness * EffectiveSeamShadowIntensity()", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("blend = CloudSunFade(vanillaShadowSun);", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("float sunFade = CloudSunFade(sun);", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("bool active = terrainOn || cloudFade || steadyWeatherActive;", StringComparison.Ordinal)
                && vanillaShadowsSrc.Contains("SetUniform(program, \"vhCloudMixScale\", cloudMixScale);", StringComparison.Ordinal)
                && patcherSrc.Contains("if (vhSteadyWeatherOn == 1) ambientColor = vhSeamAmbient;", StringComparison.Ordinal)
                && patcherSrc.Contains("vhCloudMix = clamp(vhSunCloudBlocked * vhCloudMixScale * vhOpenSky, 0.0, 1.0);", StringComparison.Ordinal)
                && !File.Exists(Path.Combine(root, "assets", "dodenslandscapes", "shaders", "lodvanillashadow.fsh")),
            "seam darkness matches fogandlight.fsh, aligns steady-weather and cloud-mix sun ramps, weights mix by open sky, activates on cloudFade, and removes the retired overlay shader");

        c.True(mainSrc.Contains("        RegisterRainShaftStage();\n        RegisterVanillaShadowStage();\n", StringComparison.Ordinal)
                && mainSrc.Contains("        LoadRainShaftShaders();\n        LoadVanillaShadowShader();\n", StringComparison.Ordinal)
                && mainSrc.Contains("        UnregisterRainShaftStage();\n        UnregisterVanillaShadowStage();\n", StringComparison.Ordinal),
            "vanilla shadow shader patcher follows the renderer lifecycle");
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
                && finish.Contains("1.05 * sunLightLevel * vhAmbient * brightnessFloorScale", StringComparison.Ordinal),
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
        int start = finish.IndexOf("vec3 vhSun = normalize(sunPosition);", StringComparison.Ordinal);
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
        int fineGate = finish.IndexOf("else if (!vhUse3dMap && vhSmallShadowShare > vhShadowed", StringComparison.Ordinal);
        int fineRead = finish.IndexOf("texture(vhFineShadowHeights", StringComparison.Ordinal);
        c.True(fineGate > gate && fineRead > fineGate,
            "and the fine height-map raymarch runs only behind both strengths and !vhUse3dMap");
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
        c.True(horizonCs.Contains("PixelInternalFormat.Rg16", StringComparison.Ordinal)
                && horizonCs.Contains("PixelFormat.Rg", StringComparison.Ordinal)
                && !horizonCs.Contains("vhUse3dMap", StringComparison.Ordinal),
            "horizon shadow target is RG16 and mode-independent");
        c.True(!horizonFsh.Contains("vhUse3dMap", StringComparison.Ordinal)
                && horizonFsh.Contains("float t = 8.0;", StringComparison.Ordinal)
                && horizonFsh.Contains("if (t >= 48.0) farCeil = max(farCeil, ceilAt);", StringComparison.Ordinal)
                && fogVolFsh.Contains("vhHorizonShadowMap, (point.xz + vhShadowWrap) / vhShadowSpan, 0.0).g * 4096.0", StringComparison.Ordinal)
                && fogVolFsh.Contains("float shade = mix(clearCap, cloudCap, cloudMix);", StringComparison.Ordinal),
            "lodhorizonshadow bakes R=far(>=48) and G=full(>=8) in one pass and seam fog blends clear/cloud caps cleanly");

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
}
