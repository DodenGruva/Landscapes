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
            foreach (string variant in new[] { "lodterrain", "lodterrainindirect", "lodterrainpacked", "lodterrainpackedprepassed", "lodterrainpackedsolid", "lodwaterdepth", "lodwater", "lodwateroit" })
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
                foreach (var binding in LodTerrainSamplerLayout.Bindings)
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
                    && surfFsh.Contains("seasonAt(vhSeasonPage, floor(terrainPos)", StringComparison.Ordinal),
                    "packed terrain resolves climate/season/solid albedo in the post-Early-Z fragment pass");

                // Dev.93 pure-solid shaders and dev.103 pre-passed L0 zero-discard shaders:
                // pure ASCII, zero discard statements for full Early-Z/Hi-Z.
                foreach (string file in new[]
                {
                    "lodterrainpackedsoliddepth.vsh", "lodterrainpackedsoliddepth.fsh",
                    "lodterrainpackedsolid.vsh", "lodterrainpackedsolid.fsh",
                    "lodterrainpackedprepassed.vsh", "lodterrainpackedprepassed.fsh"
                })
                {
                    string raw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                        "assets", "dodenslandscapes", "shaders", file));
                    c.True(raw.All(ch => ch < 128), file + " is pure ASCII (G10)");
                }
                string solidDepthFsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedsoliddepth.fsh"));
                c.False(solidDepthFsh.Contains("discard", StringComparison.Ordinal),
                    "lodterrainpackedsoliddepth.fsh contains no discard");
                string solidColorRaw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedsolid.fsh"));
                c.True(solidColorRaw.Contains("#define VH_PURE_SOLID 1", StringComparison.Ordinal),
                    "lodterrainpackedsolid.fsh enables VH_PURE_SOLID");
                string prepassedColorRaw = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaders", "lodterrainpackedprepassed.fsh"));
                c.True(prepassedColorRaw.Contains("#define VH_PREPASSED 1", StringComparison.Ordinal),
                    "lodterrainpackedprepassed.fsh enables VH_PREPASSED");
                string bodyFsh = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
                    "assets", "dodenslandscapes", "shaderincludes", "lodterrainbody.fsh"));
                c.True(bodyFsh.Contains("#elif defined(VH_PREPASSED)", StringComparison.Ordinal)
                    && bodyFsh.Contains("#ifndef VH_PREPASSED", StringComparison.Ordinal),
                    "lodterrainbody.fsh guards ownership and foliage discards behind VH_PREPASSED");
                // Parity check: every discard condition omitted by VH_PREPASSED must exist in lodterrainpackeddepth.fsh.
                c.True(depthFsh.Contains("#include lodownershiptest.fsh", StringComparison.Ordinal)
                    && depthFsh.Contains("if (vhFacing < mix(0.25, 0.5, vhDither)) discard;", StringComparison.Ordinal)
                    && depthFsh.Contains("if (vhCornerSq > 1.0) discard;", StringComparison.Ordinal)
                    && depthFsh.Contains("if (vhCornerSq > 1.0 - 0.6 * vhRagged * min(vhCorner.x, vhCorner.y)) discard;", StringComparison.Ordinal)
                    && depthFsh.Contains("if (vhCoverage < mix(0.5, 0.12, vhSheetLod / 3.0)) discard;", StringComparison.Ordinal),
                    "lodterrainpackeddepth.fsh enforces every discard omitted by VH_PREPASSED");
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
            ("packedProg", "packedShaderOk"), ("packedPrepassedProg", "packedPrepassedShaderOk"),
            ("packedDepthProg", "packedDepthShaderOk"),
            ("packedSolidProg", "packedSolidShaderOk"), ("packedSolidDepthProg", "packedSolidDepthShaderOk")
        })
        {
            string code = renderer.Replace("\r\n", "\n");
            c.True(code.Contains($"{success} = {variable}.Compile();\n        if ({success}) LodTerrainSamplerLayout.Configure({variable});"),
                variable + " configures every successfully compiled replacement before first use");
        }
        c.True(renderer.Contains("applyCutoutUniforms: pass1UsedPrepassedCutout", StringComparison.Ordinal),
            "Pass 2 uploads frame uniforms to packedProg whenever Pass 1 used packedPrepassedProg");
    }
}
