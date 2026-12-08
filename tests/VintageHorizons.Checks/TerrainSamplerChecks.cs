using System.Reflection;
using VintageHorizons.Render;
using Vintagestory.Client.NoObf;

namespace VintageHorizons.Checks;

public static class TerrainSamplerChecks
{
    public static void Run(Check c)
    {
        // Run the installed engine's actual include expansion and sampler collector.
        // No shader compilation or GL call: the defect exists before either is needed.
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        FieldInfo includes = typeof(ShaderRegistry).GetField("includes", flags)!;
        MethodInfo expand = typeof(ShaderRegistry).GetMethod("HandleIncludes", flags)!;
        MethodInfo collect = typeof(ShaderProgram).GetMethod("collectUniformNames",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        object? previous = includes.GetValue(null);
        var sources = new Dictionary<string, string>();
        foreach (string directory in new[]
        {
            Path.Combine(GameAssemblies.GamePath, "assets", "game", "shaderincludes"),
            Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes")
        })
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                sources[Path.GetFileName(file)] = File.ReadAllText(file);

        try
        {
            includes.SetValue(null, sources);
            foreach (string variant in new[] { "lodterrain", "lodterrainindirect", "lodterrainpacked", "lodterrainpackedearlyz", "lodterrainpackedouter", "lodterrainpackedouterearlyz", "lodterrainpackedsolid", "lodwaterdepth", "lodwaterdepthindirect", "lodwater", "lodwateroit", "lodwateroitindirect" })
            {
                var program = new ShaderProgram();
                var names = new HashSet<string>();
                foreach (string stage in new[] { "vsh", "fsh" })
                {
                    string path = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
                        "dodenslandscapes", "shaders", variant + "." + stage);
                    string code = (string)expand.Invoke(null, [program, File.ReadAllText(path), null])!;
                    collect.Invoke(program, [code, names]);
                }

                int originalLiquid = program.textureLocations["liquidDepth"];
                // The engine counts by declaration, so which of ours it lands on moves with every
                // sampler added. What matters is that it does land on one, which is the original bug.
                c.True(LodTerrainSamplerLayout.Bindings.Any(binding =>
                        binding.Name != "liquidDepth" && binding.Unit == originalLiquid),
                    variant + " reproduces the original liquid-depth collision with one of ours");
                Console.WriteLine($"      {variant}: engine liquidDepth unit {originalLiquid} conflicts with one of ours");

                LodTerrainSamplerLayout.Configure(program);
                c.Eq(program.textureLocations.Count, program.textureLocations.Values.Distinct().Count(),
                    variant + " has no sampler aliases after layout configuration");
                // The horizon array sampler is hidden from the engine's uniform scanner on purpose (0.5.4-dev.57:
                // it would read "sampler2DArray" as a sampler2D named "Array"), so the renderer binds it by location.
                c.True(!program.textureLocations.ContainsKey("vhHorizonShadowMap")
                        && !program.textureLocations.ContainsKey("Array"),
                    variant + " hides the horizon array sampler from the engine scanner");
                foreach (var binding in LodTerrainSamplerLayout.Bindings.Where(b => b.Name != "vhHorizonShadowMap"))
                {
                    c.Eq(binding.Unit, program.textureLocations[binding.Name],
                        variant + " assigns " + binding.Name + " consistently for engine and explicit binds");
                    // A unit number is held to the combined limit, 48 at the least on OpenGL 3.3.
                    // The 16 a fragment stage is promised counts samplers it actually reads.
                    c.True(binding.Unit < 48, variant + " stays within the baseline combined-unit limit");
                }
                var before = program.textureLocations.ToDictionary(pair => pair.Key, pair => pair.Value);
                LodTerrainSamplerLayout.Configure(program);
                c.True(before.All(pair => program.textureLocations[pair.Key] == pair.Value),
                    variant + " layout is stable across repeated configuration");
            }

            // Packed depth pre-pass shader (0.5.3-dev.56): declares only its lean subset of samplers
            // (readinessMask, blockTable, blockAtlas) and configures them to the shared layout units.
            {
                var depthProg = new ShaderProgram();
                var depthNames = new HashSet<string>();
                foreach (string stage in new[] { "vsh", "fsh" })
                {
                    string path = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
                        "dodenslandscapes", "shaders", "lodterrainpackeddepth." + stage);
                    string raw = File.ReadAllText(path);
                    c.True(raw.All(ch => ch < 128), "lodterrainpackeddepth." + stage + " is pure ASCII (G10)");
                    string code = (string)expand.Invoke(null, [depthProg, raw, null])!;
                    collect.Invoke(depthProg, [code, depthNames]);
                }
                LodTerrainSamplerLayout.Configure(depthProg);
                c.Eq(depthProg.textureLocations.Count, depthProg.textureLocations.Values.Distinct().Count(),
                    "lodterrainpackeddepth has no sampler aliases after layout configuration");
                foreach (var name in new[] { "readinessMask", "blockTable", "blockAtlas" })
                {
                    int expectedUnit = LodTerrainSamplerLayout.Bindings.First(b => b.Name == name).Unit;
                    c.Eq(expectedUnit, depthProg.textureLocations[name],
                        "lodterrainpackeddepth assigns " + name + " to shared layout unit");
                }

                // Dev.57 forest optimizations: depth and colour vertex shaders must keep identical
                // early foliage rejections (flat-top angle cull + outer-L0 diagonal thinning), and
                // packed climate/season/solid-albedo resolution runs post-Early-Z in fragment stage.
                string depthVsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackeddepth.vsh"));
                string depthFsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackeddepth.fsh"));
                string bodyVsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaderincludes", "lodterrainbody.vsh"));
                string surfFsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaderincludes", "lodsurfacecolor.fsh"));
                c.True(depthVsh.Contains("abs(vhFlatRel.y) < 0.16 * vhFlatDist", StringComparison.Ordinal)
                    && bodyVsh.Contains("abs(vhFlatRel.y) < 0.16 * vhFlatDist", StringComparison.Ordinal),
                    "depth pre-pass and packed colour pass agree on edge-on flat-top leaf culling");
                c.True(depthVsh.Contains("vhPreferFace7", StringComparison.Ordinal)
                    && bodyVsh.Contains("vhPreferFace7", StringComparison.Ordinal),
                    "depth pre-pass and packed colour pass agree on outer-L0 diagonal leaf thinning");
                c.True(depthFsh.Contains("if (vhFaceAxis == 4)", StringComparison.Ordinal),
                    "depth pre-pass skips reed/crop cob lookups on leaf sheets");
                c.True(surfFsh.Contains("#ifdef VH_PACKED", StringComparison.Ordinal)
                    && surfFsh.Contains("seasonAt(vhSeasonPage, vhSeasonPos, vhIsLeaves)", StringComparison.Ordinal),
                    "packed terrain resolves climate/season/solid albedo in the post-Early-Z fragment pass");
                // G300: NVIDIA interpolates flat face plane coordinates slightly below the integer
                // plane, so flooring raw terrainPos/yLevel flips discrete seasonal grass rows and
                // rainfall steps pixel-by-pixel across flat grass tops and walls.
                c.True(surfFsh.Contains("vhSnapPlane(yLevel)", StringComparison.Ordinal)
                    && surfFsh.Contains("vhSnapPlane(terrainPos.y)", StringComparison.Ordinal)
                    && !surfFsh.Contains("int(floor(yLevel))", StringComparison.Ordinal)
                    && !surfFsh.Contains("seasonAt(vhSeasonPage, floor(terrainPos)", StringComparison.Ordinal),
                    "packed fragment rainfall and seasonal lookups snap flat-face plane coordinates (G300)");
                string ownTestFsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaderincludes", "lodownershiptest.fsh"));
                c.True(ownTestFsh.Contains("float planeOffsetY = maskPlaneOffset(sectionLocal.y);", StringComparison.Ordinal)
                    && ownTestFsh.Contains("int cellY = int(floor((sectionLocal.y - planeOffsetY * float(edgeY)) / 32.0));", StringComparison.Ordinal),
                    "ownership test snaps Y onto 32-block chunk planes (G300)");

                // Dev.93 pure-solid shaders, dev.104 opaque-only dead-code strip, and dev.105 outer-L0 split:
                // pure ASCII, zero discard on pure-solid, VH_NO_SEAM on outer-L0 and pure-solid,
                // no unreachable applyLiquidWarping in packed depth pre-pass.
                foreach (string file in new[]
                {
                    "lodterrainpackedsoliddepth.vsh", "lodterrainpackedsoliddepth.fsh",
                    "lodterrainpackedsolid.vsh", "lodterrainpackedsolid.fsh",
                    "lodterrainpackedouterdepth.vsh", "lodterrainpackedouterdepth.fsh",
                    "lodterrainpackedouter.vsh", "lodterrainpackedouter.fsh",
                    "lodterrainpackedouterearlyz.vsh", "lodterrainpackedouterearlyz.fsh",
                    "lodterrainpacked.vsh", "lodterrainpacked.fsh",
                    "lodterrainpackedearlyz.vsh", "lodterrainpackedearlyz.fsh"
                })
                {
                    string raw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                        "assets", "dodenslandscapes", "shaders", file));
                    c.True(raw.All(ch => ch < 128), file + " is pure ASCII (G10)");
                }
                string earlyZFsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedearlyz.fsh"));
                string outerEarlyZFsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedouterearlyz.fsh"));
                c.True(earlyZFsh.Contains("#version 330 core", StringComparison.Ordinal)
                    && earlyZFsh.Contains("#extension GL_ARB_shader_image_load_store: require", StringComparison.Ordinal)
                    && earlyZFsh.Contains("layout(early_fragment_tests) in;", StringComparison.Ordinal)
                    && !earlyZFsh.Contains("VH_NO_SEAM", StringComparison.Ordinal),
                    "lodterrainpackedearlyz.fsh stays GLSL 3.30 with required early_fragment_tests and keeps seam ownership");
                c.True(outerEarlyZFsh.Contains("#version 330 core", StringComparison.Ordinal)
                    && outerEarlyZFsh.Contains("#extension GL_ARB_shader_image_load_store: require", StringComparison.Ordinal)
                    && outerEarlyZFsh.Contains("layout(early_fragment_tests) in;", StringComparison.Ordinal)
                    && outerEarlyZFsh.Contains("#define VH_NO_SEAM 1", StringComparison.Ordinal),
                    "lodterrainpackedouterearlyz.fsh stays GLSL 3.30 with required early_fragment_tests and VH_NO_SEAM");
                string rendererSrc = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "src", "Render", "LodTerrainRenderer.cs"));
                c.True(rendererSrc.Contains("PrepassColorEarlyZ\n                        && anyPrepass", StringComparison.Ordinal)
                    || rendererSrc.Contains("PrepassColorEarlyZ\r\n                        && anyPrepass", StringComparison.Ordinal),
                    "early-Z shader variants are strictly gated on active pre-pass (DepthMask false + GL_EQUAL)");
                c.True(rendererSrc.Contains("ReferenceEquals(prog, packedEarlyZProg)", StringComparison.Ordinal)
                    && rendererSrc.Contains("ReferenceEquals(prog, packedOuterEarlyZProg)", StringComparison.Ordinal),
                    "ApplyFrameUniforms wires vhClimateLinear for both early-Z shader variants");
                c.False(depthVsh.Contains("applyLiquidWarping", StringComparison.Ordinal),
                    "lodterrainpackeddepth.vsh omits unreachable liquid wave warping");

                var outerDepthProg = new ShaderProgram();
                var outerDepthNames = new HashSet<string>();
                foreach (string stage in new[] { "vsh", "fsh" })
                {
                    string path = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
                        "dodenslandscapes", "shaders", "lodterrainpackedouterdepth." + stage);
                    string code = (string)expand.Invoke(null, [outerDepthProg, File.ReadAllText(path), null])!;
                    collect.Invoke(outerDepthProg, [code, outerDepthNames]);
                }
                LodTerrainSamplerLayout.Configure(outerDepthProg);
                c.Eq(outerDepthProg.textureLocations.Count, outerDepthProg.textureLocations.Values.Distinct().Count(),
                    "lodterrainpackedouterdepth has no sampler aliases after layout configuration");
                foreach (var name in new[] { "blockTable", "blockAtlas" })
                {
                    int expectedUnit = LodTerrainSamplerLayout.Bindings.First(b => b.Name == name).Unit;
                    c.Eq(expectedUnit, outerDepthProg.textureLocations[name],
                        "lodterrainpackedouterdepth assigns " + name + " to shared layout unit");
                }
                c.False(outerDepthProg.textureLocations.ContainsKey("readinessMask"),
                    "lodterrainpackedouterdepth omits readinessMask");

                string outerDepthVsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedouterdepth.vsh"));
                string outerDepthFsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedouterdepth.fsh"));
                c.True(outerDepthVsh.Contains("abs(vhFlatRel.y) < 0.16 * vhFlatDist", StringComparison.Ordinal)
                    && outerDepthVsh.Contains("vhPreferFace7", StringComparison.Ordinal),
                    "outer-L0 depth pre-pass matches packed colour early foliage rejections");
                c.False(outerDepthFsh.Contains("lodownershiptest", StringComparison.Ordinal),
                    "outer-L0 depth pre-pass skips ownership test");

                string outerColorRaw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedouter.fsh"));
                string outerVertRaw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedouter.vsh"));
                c.True(outerColorRaw.Contains("#define VH_NO_SEAM 1", StringComparison.Ordinal)
                    && outerVertRaw.Contains("#define VH_NO_SEAM 1", StringComparison.Ordinal)
                    && !outerColorRaw.Contains("VH_PURE_SOLID", StringComparison.Ordinal)
                    && !outerVertRaw.Contains("VH_PURE_SOLID", StringComparison.Ordinal),
                    "lodterrainpackedouter enables VH_NO_SEAM (without VH_PURE_SOLID) in both stages");

                string solidDepthFsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedsoliddepth.fsh"));
                c.False(solidDepthFsh.Contains("discard", StringComparison.Ordinal),
                    "lodterrainpackedsoliddepth.fsh contains no discard");
                string solidColorRaw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedsolid.fsh"));
                string solidVertRaw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedsolid.vsh"));
                c.True(solidColorRaw.Contains("#define VH_PURE_SOLID 1", StringComparison.Ordinal)
                    && solidVertRaw.Contains("#define VH_PURE_SOLID 1", StringComparison.Ordinal)
                    && solidColorRaw.Contains("#define VH_NO_SEAM 1", StringComparison.Ordinal)
                    && solidVertRaw.Contains("#define VH_NO_SEAM 1", StringComparison.Ordinal),
                    "lodterrainpackedsolid enables VH_PURE_SOLID and VH_NO_SEAM in both stages");
                string finishFsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaderincludes", "lodsurfacefinish.fsh"));
                c.True(finishFsh.Contains("vhBoxDist < vhLodShadowFade.y", StringComparison.Ordinal),
                    "lodsurfacefinish.fsh skips the 3D shadow matrix multiply outside vhLodShadowFade.y");

                // Dev.107 3D hardware value-noise LUT: 64^3 uniform deterministic lattice.
                byte[] lut = LodTerrainNoiseLut.BuildLattice();
                c.Eq(LodTerrainNoiseLut.TexelCount, lut.Length, "3D noise LUT has 64^3 texels");
                byte[] lutAgain = LodTerrainNoiseLut.BuildLattice();
                c.True(lut.AsSpan().SequenceEqual(lutAgain), "3D noise LUT lattice is deterministic");
                long sum = 0;
                byte minVal = 255, maxVal = 0;
                for (int i = 0; i < lut.Length; i++)
                {
                    byte v = lut[i];
                    sum += v;
                    if (v < minVal) minVal = v;
                    if (v > maxVal) maxVal = v;
                }
                double mean = sum / (double)lut.Length / 255.0;
                c.True(mean > 0.49 && mean < 0.51, $"3D noise LUT mean stays centred near 0.5 (got {mean:0.0000})");
                c.Eq(0, minVal, "3D noise LUT covers minimum byte value");
                c.Eq(255, maxVal, "3D noise LUT covers maximum byte value");
            }
        }
        finally
        {
            includes.SetValue(null, previous);
        }

        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        foreach (var (variable, success) in new[]
        {
            ("prog", "shaderOk"), ("indirectProg", "indirectShaderOk"),
            ("packedProg", "packedShaderOk"), ("packedDepthProg", "packedDepthShaderOk"),
            ("packedOuterProg", "packedOuterShaderOk"), ("packedOuterDepthProg", "packedOuterDepthShaderOk"),
            ("packedSolidProg", "packedSolidShaderOk"), ("packedSolidDepthProg", "packedSolidDepthShaderOk")
        })
        {
            string code = renderer.Replace("\r\n", "\n");
            c.True(code.Contains($"{success} = {variable}.Compile();\n        if ({success}) LodTerrainSamplerLayout.Configure({variable});"),
                variable + " configures every successfully compiled replacement before first use");
        }
    }
}
