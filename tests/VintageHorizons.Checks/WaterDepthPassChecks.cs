using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;

namespace VintageHorizons.Checks;

public static class WaterDepthPassChecks
{
    public static void Run(Check c)
    {
        // Verify against the installed registration, without constructing a game system.
        var constructor = typeof(SystemRenderTerrain).GetConstructors().Single();
        var instructions = PatchProcessor.GetOriginalInstructions(constructor);
        c.True(instructions.Any(i => i.operand is double d && d == 0.995),
            "the installed terrain renderer retains its Before-stage liquid-depth order");
        c.True(LodTerrainRenderer.PrepareBeforeOrder < 0.995
            && LodTerrainRenderer.WaterDepthBeforeOrder > 0.995,
            "mesh/projection preparation precedes vanilla water depth and cached water follows it");

        string root = GameAssemblies.RepoRoot;
        string renderer = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        string pass = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "LodTerrainRenderer.WaterDepth.cs"));
        string body = ModShaderSource.Read(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes", "lodterrainbody.fsh"));
        string vertex = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaders", "lodwaterdepth.vsh"));
        string fragment = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaders", "lodwaterdepth.fsh"));
        string vertexBody = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes", "lodwaterbody.vsh"));
        c.True(vertex.Contains("#define VH_WATER_DEPTH 1")
            && vertex.Contains("#include lodwaterbody.vsh")
            && fragment.Contains("#include lodterrainbody.fsh")
            && fragment.Contains("#define VH_WATER_DEPTH 1"),
            "depth and visible water share positions, wave displacement and ownership code while depth vertex skips dead shading");
        int colorInit = vertexBody.IndexOf("vec4 vhSurfaceColor = vertexColorIn;", StringComparison.Ordinal);
        int slotInit = vertexBody.IndexOf("vhBlockSlot = -1;", StringComparison.Ordinal);
        int sharedVertex = vertexBody.IndexOf("#include lodvertexsurface.vsh", StringComparison.Ordinal);
        c.True(colorInit > 0 && slotInit > colorInit && sharedVertex > slotInit,
            "expanded water initializes every value consumed by the shared terrain vertex body");
        int depth = body.IndexOf("// The same water mesh, warping and ownership");
        int colour = body.IndexOf("#else", depth);
        string depthBody = body[depth..colour];
        c.True(depthBody.Contains("if (ownershipBand != 1) discard;")
            && !depthBody.Contains("getUnderwaterMurkiness") && !depthBody.Contains("texture("),
            "depth output excludes thin cover and does not sample the image being written");
        c.True(body.IndexOf("if (maskEnabled == 1)") < depth,
            "depth coverage obeys the same ownership decision before any output");
        c.True(pass.Contains("EnumFrameBuffer.LiquidDepth")
            && pass.Contains("GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, target.FboId);")
            && !pass.Contains("GL.Clear("),
            "the pass appends to liquid depth without clearing vanilla or touching primary depth");
        c.True(pass.Contains("GL.DepthFunc(DepthFunction.Less);")
            && pass.Contains("GL.DepthMask(true);")
            && pass.Contains("GL.ColorMask(false, false, false, false);"),
            "only the nearest water depth is written, with colour writes disabled");
        c.True(pass.Contains("pipeline.Restore();")
            && pass.Contains("LodGlStateGuard.TryRestore(stateApi, state,")
            && pass.Contains("ShaderProgramBase.CurrentShaderProgram == activeProg"),
            "the finally path restores pipeline and engine/program state");
        c.True(pass.Contains("!WaterGroundMurk || !WaterDepthCoverage")
            && pass.Contains("!WaterSurfaceVisible"),
            "the master murk and surface switches gate the whole extra pass");
        c.True(pass.Contains("waterDepthCompletedThisFrame = true;")
            && pass.Contains("ReportRequiredWaterFailure(\"cached water-depth draw failed:"),
            "a requested depth pass must complete or visibly suppress cached water");
        c.True(pass.Contains("EnsureWaterDrawEntries();")
            && pass.Contains("CollectionsMarshal.AsSpan(drawList)")
            && pass.Contains("waterMeshes.TryGetValue(key,"),
            "depth draws the prepared current-frame selection using the shared camera-independent water entry cache");
        int prepare = renderer.IndexOf("void PrepareRenderFrame(");
        int draw = renderer.IndexOf("void RenderFrame(", prepare);
        int upload = renderer.IndexOf("UploadFinishedMeshes();", prepare);
        int projection = renderer.IndexOf("ApplyZFar();", prepare);
        int walk = renderer.IndexOf("foreach (long top in world.TopLevelKeys) CollectDrawNodes(top);", prepare);
        c.True(prepare < upload && upload < projection && projection < walk && walk < draw,
            "uploads, projection and one selection finish before either water depth or visible drawing");
        c.True(renderer.IndexOf("BuildDepthPyramid();", draw) > draw,
            "opaque occlusion capture stays in the original opaque callback after vanilla ground");
        string oit = File.ReadAllText(Path.Combine(root, "VintageHorizons/src/Render/LodTerrainRenderer.WaterOit.cs"));
        c.True(pass.Contains("beforeStageStart = frameTimeline.Begin();")
            && renderer.Contains("beforeStageTicks += Stopwatch.GetTimestamp() - drawStart")
            && oit.Contains("beforeStageTicks += Stopwatch.GetTimestamp() - started")
            && oit.Contains("frameTimeline.End(beforeStageStart, beforeStageStart + beforeStageTicks);"),
            "frame timing includes all mod callbacks without charging intervening vanilla rendering");
        c.True(pass.Contains("UnregisterRenderer(prepareStageRenderer, EnumRenderStage.Before)")
            && pass.Contains("UnregisterRenderer(waterDepthStageRenderer, EnumRenderStage.Before)"),
            "both additional callbacks unregister on world teardown");

        // Majority coverage (0.5.2-dev.25): a quarter texel took cached water from its centre
        // sample alone, so sub-texel water toggled with every one-pixel turn.
        string full = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "LodTerrainRenderer.WaterDepthFull.cs"));
        string resolve = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaders", "lodwaterresolve.fsh"));
        string ownership = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes", "lodownershiptest.fsh"));
        c.True(full.Contains("public bool WaterDepthMajority { get; set; } = true;"),
            "majority coverage is on by default and can be switched off to compare");
        c.True(full.Contains("EnumFrameBuffer.Primary") && full.Contains("GL.Clear(ClearBufferMask.DepthBufferBit);")
            && full.Contains("GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, waterFullDepthFramebuffer);"),
            "cached water is drawn at the primary framebuffer's size into a cleared image of our own");
        int drawn = pass.IndexOf("DrawWaterDepthMeshes(cullSq, waveReachCutoff);", StringComparison.Ordinal);
        int drawnIndirect = pass.IndexOf("DrawWaterDepthIndirectMeshes(cullSq, waveReachCutoff, out", StringComparison.Ordinal);
        int stopped = drawn > 0 ? pass.IndexOf("prog.Stop();", drawn, StringComparison.Ordinal) : -1;
        int resolved = pass.IndexOf("if (majority) ResolveWaterDepthMajority(target);", StringComparison.Ordinal);
        int repaired = pass.IndexOf("RepairWaterDepth(target);", StringComparison.Ordinal);
        c.True(drawn > 0 && drawnIndirect > 0 && stopped > drawn && stopped > drawnIndirect
            && resolved > stopped && repaired > resolved,
            "the quarter image is resolved after the full draw and before hole repair");
        c.True(resolve.Contains("if (total == 0 || water * 2 < total) discard;")
            && resolve.Contains("gl_FragDepth = sum / float(water);"),
            "a quarter texel takes cached water only where at least half its pixels are water");
        c.True(!full.Contains("GL.DepthFunc(") && !full.Contains("GL.Clear(ClearBufferMask.DepthBufferBit);\n        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, quarter"),
            "the resolve composes under the pass's Less test and never clears the quarter image");
        c.True(ownership.Contains("ivec2(gl_FragCoord.xy * vhWaterDepthTexelScale)")
            && pass.Contains("prog.Uniform(\"vhWaterDepthTexelScale\", texelScale);"),
            "the junction test reads the quarter snapshot at the right texel when drawing at full size");
        c.True(pass.Contains("waterCaptureDirectory != null && !majority"),
            "the capture's mask-only reference is not drawn into the quarter image ahead of a majority resolve");

        // Exact readers (0.5.2-dev.26): even resolved, the quarter image leaves a rim at every
        // shore, and cached ground under it also loses its fog.
        string shaders = Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes");
        string murk = File.ReadAllText(Path.Combine(shaders, "shaderincludes", "lodwatermurk.fsh"));
        string finish = File.ReadAllText(Path.Combine(shaders, "shaderincludes", "lodsurfacefinish.fsh"));
        string farseer = File.ReadAllText(Path.Combine(shaders, "shaders", "lodsilhouette.fsh"));
        string silhouettePass = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "LodTerrainRenderer.Silhouette.cs"));
        c.True(murk.Contains("return min(vhVanillaWaterDepthAt(pixel), cached);")
            && murk.Contains("texelFetch(vhCachedWaterDepth,"),
            "exact readers take cached water from the full-resolution image and vanilla's from its own snapshot");
        c.True(murk.Contains("uniform int vhCachedWaterHasCoverage;")
            && murk.Contains("if (vhCachedWaterHasCoverage == 0) return vhVanillaWaterDepthAt(pixel);")
            && full.Contains("target.Uniform(\"vhCachedWaterHasCoverage\", exact && WaterDepthDraws > 0 ? 1 : 0);"),
            "dry frames with zero cached water draws skip the full-res vhCachedWaterDepth texelFetch cleanly");
        c.True(murk.Contains("if (d < 1.0)") && murk.Contains("textureLod(liquidDepth, pixel / frameSize.xy, 0.0).r"),
            "vanilla-side water junction pixels read combined repaired liquidDepth so filtering never blends with 1.0 across the chunk edge");
        c.True(murk.Contains("if (vhExactWaterDepth == 0)")
            && murk.Contains("texture(liquidDepth, gl_FragCoord.xy / frameSize.xy).r")
            && murk.Contains("if (vhExactWaterDepth == 0) return getSkyMurkiness();"),
            "without this frame's images the fallback reads the engine's liquidDepth (with normalized depth scale) and sky helper");
        c.True(!finish.Contains("getUnderwaterMurkiness()") && !finish.Contains("getSkyMurkiness()")
            && !farseer.Contains("getSkyMurkiness()"),
            "cached ground, its fade to the sky and Farseer all read the exact picture");
        c.True(full.Contains("WaterDepthMajority && waterDepthCompletedThisFrame")
            && full.Contains("&& waterJunctionSnapshotReady"),
            "the exact picture is used only when this frame drew both images");
        c.True(renderer.Contains("BindExactWaterDepth(target);")
            && renderer.Contains("ReferenceEquals(prog, waterDepthProg)")
            && renderer.Contains("ReferenceEquals(prog, waterDepthIndirectProg)")
            && renderer.Contains("if (!isWaterDepth)"),
            "ApplyFrameUniforms and RebindOwnSamplers both bind exact water depth so vanilla shadow patching cannot leave unit 10 clobbered");
        c.True(silhouettePass.Contains("BindExactWaterDepth(p);"),
            "silhouette pass binds exact water depth before drawing");
        c.True(LodTerrainSamplerLayout.Bindings.Contains(("vhCachedWaterDepth", LodTerrainSamplerLayout.CachedWaterDepth)),
            "the full-resolution image has a reserved unit the engine cannot hand to a table");

        // Lean water-depth uniform guard, lazy oceanity/surface details, and zero-alloc water paths (0.5.4-dev.52).
        string[] activeWavingUniforms =
        [
            "bandSinkBlocks", "cacheHandoffDistance", "camChunkX", "camChunkZ", "columnBlocks",
            "farViewDistance", "glitchWaviness", "globalWarpIntensity", "maskCapacity", "maskDebug",
            "maskDepth", "maskEnabled", "maskMinX", "maskMinZ", "maskSectionOriginX",
            "maskSectionOriginZ", "maskVerticalChunks", "maskWidth", "modelMatrix",
            "perceptionEffectId", "perceptionEffectIntensity", "playerpos", "projectionMatrix",
            "readinessMask", "timeCounter", "vanillaWaterDepth", "vhOceanity", "vhStandInQuarters",
            "vhWaterDepthTexelScale", "vhWaveReach", "viewDistance", "viewMatrix",
            "waterJunctionDepth", "waterNearChunks", "waterSurfaceVisible", "waterWaveCounter",
            "waterWaveIntensity", "windWaveCounter", "windWaveIntensity",
        ];
        c.True(LodTerrainRenderer.EvaluateWaterDepthActiveUniforms(
                activeWavingUniforms,
                out bool needsNoise, out bool needsSize, out bool needsEdges, out string? uncovered)
            && !needsNoise && !needsSize && !needsEdges && uncovered == null,
            "lean water-depth uniform allowlist covers every active uniform in WAVINGSTUFF=1 depth shader");
        c.True(LodTerrainRenderer.EvaluateWaterDepthActiveUniforms(
                [.. activeWavingUniforms, "noiseOrigin", "sectionSize", "openEdges"],
                out needsNoise, out needsSize, out needsEdges, out uncovered)
            && needsNoise && needsSize && needsEdges && uncovered == null,
            "lean water-depth uniform evaluator detects optional per-draw uniforms when active");
        c.False(LodTerrainRenderer.EvaluateWaterDepthActiveUniforms(
                [.. activeWavingUniforms, "fogDensityIn"],
                out _, out _, out _, out uncovered),
            "lean water-depth uniform guard rejects uncovered shader uniforms");
        c.Eq("fogDensityIn", uncovered,
            "lean water-depth uniform guard reports the exact uncovered uniform name");
        c.False(LodTerrainRenderer.EvaluateWaterDepthActiveUniforms(
                [.. activeWavingUniforms, "tintFallback[0]"],
                out _, out _, out _, out uncovered),
            "lean water-depth uniform guard rejects active climate array uniforms");
        c.Eq("tintFallback[0]", uncovered,
            "lean water-depth uniform guard reports uncovered array uniform names");

        // Verify engine ShaderProgramBase.Use() actually references the vertexwarp globals we treat as engine-owned.
        var useMethod = typeof(ShaderProgramBase).GetMethod("Use", BindingFlags.Public | BindingFlags.Instance);
        c.True(useMethod != null, "ShaderProgramBase.Use exists");
        var useStrings = new HashSet<string>(StringComparer.Ordinal);
        if (useMethod != null)
        {
            foreach (var instr in PatchProcessor.GetOriginalInstructions(useMethod))
                if (instr.operand is string s) useStrings.Add(s);
        }
        foreach (string engineUniform in LodTerrainRenderer.WaterDepthEngineUseUniforms)
        {
            c.True(useStrings.Contains(engineUniform),
                $"ShaderProgramBase.Use uploads engine vertexwarp uniform '{engineUniform}'");
        }

        c.True(pass.Contains("InspectWaterDepthActiveUniforms(waterDepthProg);")
            && pass.Contains("InspectWaterDepthIndirectActiveUniforms(waterDepthIndirectProg)"),
            "water-depth active-uniform guards re-run on every shader load/reload for both direct and indirect programs");
        c.True(pass.Contains("if (leanUniforms) ApplyWaterDepthUniforms(prog, approvedView);")
            && pass.Contains("else ApplyFrameUniforms(prog, approvedView);"),
            "water-depth falls back to full ApplyFrameUniforms whenever the active-uniform guard rejects");

        // Indirect water active-uniform evaluators (0.5.4-dev.53): hard-reject any per-draw uniform.
        string[] indirectDepthWavingUniforms = activeWavingUniforms
            .Where(u => !LodTerrainRenderer.WaterPerDrawUniforms.Contains(u))
            .ToArray();
        c.True(LodTerrainRenderer.EvaluateWaterDepthIndirectActiveUniforms(
                indirectDepthWavingUniforms,
                out bool indirectLeanOk, out string? forbiddenPerDraw, out string? indirectUncovered)
            && indirectLeanOk && forbiddenPerDraw == null && indirectUncovered == null,
            "indirect water-depth allowlist accepts lean frame/pass uniforms with zero per-draw uniforms");
        c.True(LodTerrainRenderer.EvaluateWaterDepthIndirectActiveUniforms(
                [.. indirectDepthWavingUniforms, "fogDensityIn"],
                out indirectLeanOk, out forbiddenPerDraw, out indirectUncovered)
            && !indirectLeanOk && forbiddenPerDraw == null && indirectUncovered == "fogDensityIn",
            "indirect water-depth evaluator falls back to full frame uniforms on uncovered non-per-draw uniform");
        foreach (string perDraw in LodTerrainRenderer.WaterPerDrawUniforms)
        {
            c.False(LodTerrainRenderer.EvaluateWaterDepthIndirectActiveUniforms(
                    [.. indirectDepthWavingUniforms, perDraw],
                    out _, out forbiddenPerDraw, out _),
                $"indirect water-depth hard-rejects active per-draw uniform '{perDraw}'");
            c.Eq(perDraw, forbiddenPerDraw,
                $"indirect water-depth names rejected per-draw uniform '{perDraw}'");
            c.False(LodTerrainRenderer.EvaluateWaterOitIndirectActiveUniforms(
                    ["viewMatrix", "projectionMatrix", perDraw],
                    out forbiddenPerDraw),
                $"indirect water OIT hard-rejects active per-draw uniform '{perDraw}'");
            c.Eq(perDraw, forbiddenPerDraw,
                $"indirect water OIT names rejected per-draw uniform '{perDraw}'");
        }
        c.True(LodTerrainRenderer.EvaluateWaterOitIndirectActiveUniforms(
                ["viewMatrix", "projectionMatrix", "vanillaWaterDepth", "vhShoreDepth"],
                out forbiddenPerDraw) && forbiddenPerDraw == null,
            "indirect water OIT accepts frame/pass uniforms with no per-draw uniforms");

        // Oceanity wave-reach gating: exact zero-warp bound, active-warp bypass, and depth->OIT boundary recovery.
        c.Eq(0.0, LodTerrainRenderer.LodWaterDrawCache.ComputeWaveReachCutoff(256f, 0, 64f, 0f, 0f, 0, 0f),
            "oceanity wave cutoff is 0 when seam strips are disabled");
        c.Eq(0.0, LodTerrainRenderer.LodWaterDrawCache.ComputeWaveReachCutoff(256f, 1, 0f, 0f, 0f, 0, 0f),
            "oceanity wave cutoff is 0 when wave reach is 0");
        c.Eq(321.0, LodTerrainRenderer.LodWaterDrawCache.ComputeWaveReachCutoff(256f, 1, 64f, 0f, 0f, 1, 1f),
            "zero horizontal warp yields viewDistance + waveReach + 1");
        c.True(double.IsPositiveInfinity(
                LodTerrainRenderer.LodWaterDrawCache.ComputeWaveReachCutoff(256f, 1, 64f, 0.25f, 0f, 0, 0f)),
            "active temporal-storm glitch warp disables distance skip");
        c.True(double.IsPositiveInfinity(
                LodTerrainRenderer.LodWaterDrawCache.ComputeWaveReachCutoff(256f, 1, 64f, 0f, 0.5f, 0, 0f)),
            "active global world warp disables distance skip");
        c.True(double.IsPositiveInfinity(
                LodTerrainRenderer.LodWaterDrawCache.ComputeWaveReachCutoff(256f, 1, 64f, 0f, 0f, 2, 0.3f)),
            "active drunk perception warp disables distance skip");
        c.False(LodTerrainRenderer.LodWaterDrawCache.SectionWithinWaveReach(512, 0, 64, 0, 0, 321.0),
            "distant section past wave reach is excluded from oceanity probing");
        c.True(LodTerrainRenderer.LodWaterDrawCache.SectionWithinWaveReach(320, 0, 64, 0, 0, 321.0),
            "near edge inside wave reach is included in oceanity probing");
        c.True(LodTerrainRenderer.LodWaterDrawCache.SectionWithinWaveReach(5000, 0, 64, 0, 0, double.PositiveInfinity),
            "active-warp PositiveInfinity cutoff includes every section");

        // Zero per-frame scratch allocations in water depth / majority resolve / ApplyFrameUniforms.
        int drawDepthMethod = pass.IndexOf("void DrawWaterDepthBefore(", StringComparison.Ordinal);
        string drawDepthBody = pass[drawDepthMethod..];
        c.True(!drawDepthBody.Contains("new LodOpenGlStateApi(")
            && !drawDepthBody.Contains("new Vec2f(")
            && !drawDepthBody.Contains("LodHzbPipelineState.Capture()")
            && drawDepthBody.Contains("LodHzbPipelineState.Capture(waterDepthViewport, waterDepthColorMask)"),
            "DrawWaterDepthBefore reuses cached state API, texel-scale Vec2f, and pipeline scratch arrays without per-frame allocation");
        c.True(!full.Contains("new Vec2f("),
            "WaterDepthFull reuses cached Vec2f fields for texel scale and resolve block size");
        int applyFrameStart = renderer.IndexOf("void ApplyFrameUniforms(", StringComparison.Ordinal);
        int applyFrameEnd = renderer.IndexOf("internal List<string> DescribeClimateTint(", applyFrameStart, StringComparison.Ordinal);
        c.True(applyFrameStart > 0 && applyFrameEnd > applyFrameStart
            && !renderer[applyFrameStart..applyFrameEnd].Contains("new Vec3f("),
            "ApplyFrameUniforms reuses scratch Vec3f instead of allocating per call");

        // Sub-part timer isolation: gated on LodFrameCapture.IsRecording (zero normal-play allocations)
        // and never emitted by the 3D LOD shadow-map drawer.
        string drawerSrc = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "Gpu", "LodGpuIndirectDrawer.cs"));
        string shadowSrc = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "LodTerrainRenderer.LodShadowMap.cs"));
        string hitchSrc = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "LodHitchRecorder.cs"));
        c.True(hitchSrc.Contains("LodFrameCapture.IsRecording ? EnterPart(between, part, timeGpu: false) : default;"),
            "capture-only CPU sub-part marks allocate nothing outside active .dlframe captures");
        c.True(drawerSrc.Contains("bool emitOpaqueSubParts = false")
            && !shadowSrc.Contains("emitOpaqueSubParts: true"),
            "3D LOD shadow-map drawer does not emit vh:lod opaque sub-part timers");

        // Shared water draw cache safety: mesh version guard, lazy oceanity/edges after cull, world-clear reset.
        c.True(renderer.Contains("waterMeshesVersion++;")
            && renderer.Contains("InvalidateWaterDrawEntries();")
            && renderer.Contains("oceanityBySection.Clear();"),
            "water mesh mutations version-stamp the shared water list and world clear resets oceanity cache");
        int tryPrepareStart = pass.IndexOf("public static bool TryPrepareEntry<TProvider>(", StringComparison.Ordinal);
        int tryPrepareCull = pass.IndexOf("provider.BoxInView(", tryPrepareStart, StringComparison.Ordinal);
        int tryPrepareOcean = pass.IndexOf("provider.ResolveOceanity(", tryPrepareStart, StringComparison.Ordinal);
        int tryPrepareEdges = pass.IndexOf("provider.ResolveOpenEdges(", tryPrepareStart, StringComparison.Ordinal);
        c.True(tryPrepareStart > 0 && tryPrepareCull > tryPrepareStart
            && tryPrepareOcean > tryPrepareCull && tryPrepareEdges > tryPrepareOcean,
            "LodWaterDrawCache.TryPrepareEntry resolves oceanity and open edges lazily only after distance and frustum culling");
        c.True(oit.Contains("EnsureWaterDrawEntries();")
            && oit.Contains("TrySetupWaterEntry(ref entry, renderCullDistanceSquared,"),
            "water OIT consumes the shared camera-independent entry list while keeping its own live cull");

        // Behavioral fixture exercising the EXACT production LodWaterDrawCache (EnsureEntries, Invalidate,
        // TryPrepareEntry): cache hit across depth->OIT, meshVersion invalidation, live camera move between
        // passes, differing cull radii, skipped depth pass, vertical-cull accounting, and oceanity miss
        // recovering on the next frame without any chunk-dirty callback.
        long waterKey = LodWorld.SectionKey(0, 2, 0);
        long dryKey = LodWorld.SectionKey(0, 3, 0);
        var drawList = new List<long> { dryKey, waterKey };
        var waterSet = new HashSet<long> { waterKey };
        var cache = new LodTerrainRenderer.LodWaterDrawCache();
        var provider = new TestWaterEntryProvider(waterSet);

        // 1. First pass (depth, frame 1, meshVersion 1): builds cache filtering out dry sections.
        cache.EnsureEntries(drawList, currentFrame: 1, currentEpoch: 1, currentMeshVersion: 1, ref provider);
        c.Eq(1L, cache.Builds, "first pass builds the water entry cache once");
        c.Eq(2L, cache.CandidatesWalked, "cache build counts walked drawList candidates");
        c.Eq(1, cache.Entries.Length, "cache filters drawList down to water-bearing sections");

        int culled = 0;
        int verticalCulled = 0;
        // 2. Rejected by tight cull radius: neither oceanity nor open edges are resolved.
        bool drewTooFar = LodTerrainRenderer.LodWaterDrawCache.TryPrepareEntry(
            ref cache.Entries[0], camX: 0.0, camY: 70.0, camZ: 0.0, worldHeightBlocks: 256.0,
            cullDistSq: 64f * 64f, ref culled, ref verticalCulled,
            needSurfaceDetails: false, ref provider, out _, out _);
        c.False(drewTooFar, "water entry past tight depth cull radius is rejected");
        c.Eq(0, provider.OceanityProbes, "culled water entry does not probe oceanity");
        c.Eq(0, provider.EdgeProbes, "culled water entry does not probe open edges");

        // 3. Rejected by tight Y height span while full-height box passes: increments verticalCulled.
        provider.MinVisibleMaxY = 50.0;
        bool drewVertCulled = LodTerrainRenderer.LodWaterDrawCache.TryPrepareEntry(
            ref cache.Entries[0], camX: 0.0, camY: 70.0, camZ: 0.0, worldHeightBlocks: 256.0,
            cullDistSq: 512f * 512f, ref culled, ref verticalCulled,
            needSurfaceDetails: false, ref provider, out _, out _);
        c.False(drewVertCulled, "frustum-rejected water entry is culled");
        c.Eq(1, culled, "frustum cull increments culled count");
        c.Eq(1, verticalCulled, "tight height-span rejection increments verticalCulled count");
        c.Eq(0, provider.OceanityProbes, "frustum-culled entry skips oceanity lookup");

        // 4. Depth pass survives (needSurfaceDetails=false): resolves oceanity (miss -> 0f) + quarters only, skips edges.
        provider.MinVisibleMaxY = double.NegativeInfinity;
        bool drewDepth = LodTerrainRenderer.LodWaterDrawCache.TryPrepareEntry(
            ref cache.Entries[0], camX: 10.0, camY: 70.0, camZ: 5.0, worldHeightBlocks: 256.0,
            cullDistSq: 512f * 512f, ref culled, ref verticalCulled,
            needSurfaceDetails: false, ref provider, out double depthRelX, out double depthRelZ);
        c.True(drewDepth, "visible water entry passes depth preparation");
        c.Eq(118.0, depthRelX, "depth pass computes relX from pre-physics camera");
        c.Eq(-5.0, depthRelZ, "depth pass computes relZ from pre-physics camera");
        c.Eq(1, provider.OceanityProbes, "depth pass resolves oceanity once");
        c.Eq(0f, cache.Entries[0].Oceanity, "unloaded ocean map returns calm 0f");
        c.Eq(0b0011, cache.Entries[0].StandInQuarters, "depth pass caches stand-in quarters");
        c.Eq(0, provider.EdgeProbes, "lean depth pass skips open-edge neighbour lookups");

        // 5. Same-frame OIT pass after Before/1.0 camera move: EnsureEntries is a cache HIT (Builds stays 1),
        //    live camera updates relX/relZ, oceanity is reused from depth, open edges resolve lazily once.
        cache.EnsureEntries(drawList, currentFrame: 1, currentEpoch: 1, currentMeshVersion: 1, ref provider);
        c.Eq(1L, cache.Builds, "OIT reuses the same-frame water cache without rebuilding");
        bool drewOit = LodTerrainRenderer.LodWaterDrawCache.TryPrepareEntry(
            ref cache.Entries[0], camX: 14.5, camY: 70.0, camZ: 7.25, worldHeightBlocks: 256.0,
            cullDistSq: 1024f * 1024f, ref culled, ref verticalCulled,
            needSurfaceDetails: true, ref provider, out double oitRelX, out double oitRelZ);
        c.True(drewOit, "OIT pass draws the same entry with live camera and wider cull radius");
        c.Eq(113.5, oitRelX, "OIT pass recomputes relX from post-physics camera without swimming");
        c.Eq(-7.25, oitRelZ, "OIT pass recomputes relZ from post-physics camera without swimming");
        c.Eq(1, provider.OceanityProbes, "OIT reuses frame-local oceanity from depth pass (matching wave amplitude)");
        c.Eq(1, provider.EdgeProbes, "OIT lazily resolves open edges on first surface pass");
        c.Eq(LodGpuSectionFacts.OpenPlusX, cache.Entries[0].OpenEdges, "OIT caches resolved open edges");
        c.Eq(7f, cache.Entries[0].LightTile, "OIT caches resolved light tile");

        // 6. Mid-frame waterMeshesVersion bump invalidates and rebuilds immediately (disposed MeshRef guard).
        waterSet.Clear();
        cache.EnsureEntries(drawList, currentFrame: 1, currentEpoch: 1, currentMeshVersion: 2, ref provider);
        c.Eq(2L, cache.Builds, "waterMeshesVersion bump forces immediate cache rebuild");
        c.Eq(0, cache.Entries.Length, "removed water mesh is dropped immediately on version bump");

        // 7. Next frame (depth skipped, OIT runs first) after ocean map arrives:
        //    Invalidate() + frame 2 rebuilds cache and oceanity recovers to 0.75f without chunk-dirty events.
        waterSet.Add(waterKey);
        provider.OceanMapLoaded = true;
        cache.Invalidate();
        cache.EnsureEntries(drawList, currentFrame: 2, currentEpoch: 1, currentMeshVersion: 2, ref provider);
        c.Eq(3L, cache.Builds, "skipped-depth OIT builds fresh cache on frame 2");
        bool drewSkippedDepthOit = LodTerrainRenderer.LodWaterDrawCache.TryPrepareEntry(
            ref cache.Entries[0], camX: 14.5, camY: 70.0, camZ: 7.25, worldHeightBlocks: 256.0,
            cullDistSq: 1024f * 1024f, ref culled, ref verticalCulled,
            needSurfaceDetails: true, ref provider, out _, out _);
        c.True(drewSkippedDepthOit, "OIT works cleanly when depth pass was skipped");
        c.Eq(0.75f, cache.Entries[0].Oceanity, "oceanity miss recovers on the next frame once ocean data arrives");
        c.Eq(2, provider.OceanityProbes, "next-frame entry probed oceanity once");
        c.Eq(2, provider.EdgeProbes, "OIT resolved surface details when depth pass did not run");

        // 8. Section outside wave reach in depth pass (Before/0.996) and inside reach in OIT (OIT/0.38)
        //    after player movement: depth skips oceanity without locking OceanityResolved, OIT resolves it!
        cache.Invalidate();
        cache.EnsureEntries(drawList, currentFrame: 3, currentEpoch: 1, currentMeshVersion: 2, ref provider);
        int probesBeforeGate = provider.OceanityProbes;
        int skipsBeforeGate = provider.OceanityOutOfReachSkips;
        // waterKey is at x=[128..192], z=[0..64]. With camX=0, nearest dx=128; cutoff=120 => outside reach.
        bool depthOutOfReach = LodTerrainRenderer.LodWaterDrawCache.TryPrepareEntry(
            ref cache.Entries[0], camX: 0.0, camY: 70.0, camZ: 0.0, worldHeightBlocks: 256.0,
            cullDistSq: 1024f * 1024f, ref culled, ref verticalCulled,
            needSurfaceDetails: false, ref provider, out _, out _, waveReachCutoff: 120.0);
        c.True(depthOutOfReach, "out-of-wave-reach water section still draws in depth pass");
        c.Eq(0f, cache.Entries[0].Oceanity, "out-of-wave-reach water section gets calm 0f oceanity");
        c.False(cache.Entries[0].OceanityResolved, "out-of-wave-reach skip does not lock OceanityResolved");
        c.Eq(probesBeforeGate, provider.OceanityProbes, "out-of-wave-reach depth entry does not probe oceanity");
        c.Eq(skipsBeforeGate + 1, provider.OceanityOutOfReachSkips, "out-of-wave-reach skip increments diagnostic counter");

        // Now player moves to camX=15 (nearest dx=113 < 120) by OIT/0.38: OIT resolves real oceanity!
        bool oitEnteredReach = LodTerrainRenderer.LodWaterDrawCache.TryPrepareEntry(
            ref cache.Entries[0], camX: 15.0, camY: 70.0, camZ: 0.0, worldHeightBlocks: 256.0,
            cullDistSq: 1024f * 1024f, ref culled, ref verticalCulled,
            needSurfaceDetails: true, ref provider, out _, out _, waveReachCutoff: 120.0);
        c.True(oitEnteredReach, "water section draws in OIT after camera enters wave reach");
        c.True(cache.Entries[0].OceanityResolved, "OIT marks OceanityResolved after sampling within reach");
        c.Eq(0.75f, cache.Entries[0].Oceanity, "OIT resolves real oceanity when player movement crosses wave reach");
        c.Eq(probesBeforeGate + 1, provider.OceanityProbes, "OIT probed oceanity once upon entering wave reach");

        // 9. Randomized equivalence test for LodOpaqueMaskSeamCache vs uncached ComputeTouchesMaskOrSeam.
        VerifyOpaqueMaskSeamCacheEquivalence(c);

        // 10. Exercise the shared SubmitWaterIndirect routine end-to-end: populated pass (must call End()
        //     before CommandCount check so commands actually issue!), empty pass, transient mirror gap
        //     recovering cleanly on the next frame without latching drawer failure, and EndDraw restore failure.
        VerifyWaterIndirectSubmissionEndToEnd(c);
    }

    sealed class FakeWaterArenaBackend : ILodGpuArenaBackend
    {
        int nextHandle = 1;
        public bool ThrowOnIndexCreate;
        public bool ThrowOnIndexUpload;
        public bool RejectNextUpload;
        public int CreatePage(LodGpuArenaKind kind, long bytes)
        {
            if (ThrowOnIndexCreate && kind == LodGpuArenaKind.Index)
                throw new InvalidOperationException("injected index page creation exception");
            return nextHandle++;
        }
        public bool Upload(LodGpuArenaKind kind, int page, long offset, ReadOnlySpan<byte> data)
        {
            if (ThrowOnIndexUpload && kind == LodGpuArenaKind.Index)
                throw new InvalidOperationException("injected index upload exception");
            if (RejectNextUpload)
            {
                RejectNextUpload = false;
                return false;
            }
            return true;
        }
        public bool TryRead(LodGpuArenaKind kind, int page, long offset, Span<byte> destination) => true;
        public void DeletePage(LodGpuArenaKind kind, int page) { }
        public long CreateFence() => 1;
        public bool FenceSignaled(long fence) => true;
        public void DeleteFence(long fence) { }
    }

    sealed class FakeWaterDrawBackend : ILodGpuDrawBackend
    {
        public int BatchesIssued;
        public int CommandsIssued;
        public bool FailEndDraw;
        public bool Create() => true;
        public bool UploadFrame(ReadOnlySpan<byte> commands, ReadOnlySpan<byte> records) => commands.Length > 0;
        public bool BeginCull(ReadOnlySpan<byte> boxes) => true;
        public bool EndCull() => true;
        public bool BeginDraw() => true;
        public bool DrawBatch(int vertexPage, int indexPage, int firstCommand, int commandCount)
        {
            BatchesIssued++;
            CommandsIssued += commandCount;
            return true;
        }
        public bool EndDraw() => !FailEndDraw;
        public void Dispose() { }
    }

    static void VerifyWaterIndirectSubmissionEndToEnd(Check c)
    {
        var arenaBackend = new FakeWaterArenaBackend();
        var vLimits = new LodGpuArenaLimits(PageBytes: 4096, CeilingBytes: 16384, ReclaimPerFrame: 8);
        var iLimits = new LodGpuArenaLimits(PageBytes: 2048, CeilingBytes: 8192, ReclaimPerFrame: 8);
        using var mirror = new LodGpuGeometryMirror(
            arenaBackend, ceilingBytes: 24576, vertexLimits: vLimits, indexLimits: iLimits,
            retention: LodGpuGeometryRetention.Expanded, singleRegion: true);

        long k1 = LodWorld.SectionKey(0, 1, 0);
        long k2 = LodWorld.SectionKey(0, 2, 0);
        float[] xyz = [0, 64, 0, 1, 64, 0, 1, 64, 1, 0, 64, 1];
        byte[] rgba = [0, 128, 255, 65, 0, 128, 255, 65, 0, 128, 255, 65, 0, 128, 255, 65];
        int[] idx = [0, 1, 2, 0, 2, 3];

        // 1a. Thrown CreatePage(Index) exception inside TryAllocateIn must abandon the already-allocated
        //     vertex span cleanly with zero leaked bytes and leave the mirror healthy afterward.
        arenaBackend.ThrowOnIndexCreate = true;
        c.Throws<InvalidOperationException>(
            () => mirror.StageExpanded(new LodRenderResourceIdentity(1, k1, 0, 0, 0), xyz, rgba, idx, 4, 6),
            "injected CreatePage(Index) exception propagates out of StageExpanded");
        c.Eq(0L, mirror.VertexArena.UsedBytes, "CreatePage(Index) exception abandons allocated vertex span");
        c.Eq(0L, mirror.IndexArena.UsedBytes, "CreatePage(Index) exception leaves index arena unused");
        c.False(mirror.TryGet(k1, out _), "CreatePage(Index) failure leaves k1 absent from water mirror");
        arenaBackend.ThrowOnIndexCreate = false;

        // 1b. Thrown index-upload exception inside StageExpanded must abandon newly allocated vertex+index
        //     ranges cleanly with zero leaked arena bytes.
        arenaBackend.ThrowOnIndexUpload = true;
        c.Throws<InvalidOperationException>(
            () => mirror.StageExpanded(new LodRenderResourceIdentity(1, k1, 1, 0, 1), xyz, rgba, idx, 4, 6),
            "injected index upload exception propagates out of StageExpanded");
        c.Eq(0L, mirror.VertexArena.UsedBytes, "exception during index upload abandons allocated vertex span");
        c.Eq(0L, mirror.IndexArena.UsedBytes, "exception during index upload abandons allocated index span");
        c.False(mirror.TryGet(k1, out _), "failed staging leaves k1 absent from water mirror");
        arenaBackend.ThrowOnIndexUpload = false;

        // Commit k1 only; leave k2 temporarily missing to verify transient-gap recovery.
        var st1 = mirror.StageExpanded(new LodRenderResourceIdentity(1, k1, 2, 0, 2), xyz, rgba, idx, 4, 6);
        mirror.CommitStaged(st1);

        var drawList = new List<long> { k1, k2 };
        var waterSet = new HashSet<long> { k1, k2 };
        var cache = new LodTerrainRenderer.LodWaterDrawCache();
        var provider = new TestWaterEntryProvider(waterSet) { OceanMapLoaded = true };
        cache.EnsureEntries(drawList, currentFrame: 1, currentEpoch: 1, currentMeshVersion: 1, ref provider);

        var builder = new LodGpuIndirectBuilder(packed: false, clustered: false, preserveOrder: false);
        var drawBackend = new FakeWaterDrawBackend();
        using var drawer = new LodGpuIndirectDrawer(drawBackend, _ => { });
        int culled = 0, vertCulled = 0;

        // 2. Transient mirror gap (k2 missing): returns TransientMissing WITHOUT poisoning drawer.Ready!
        var missingOutcome = LodTerrainRenderer.SubmitWaterIndirect(
            cache.Entries, mirror, builder, drawer,
            camX: 0, camY: 70, camZ: 0, worldHeightBlocks: 256,
            cullDistSq: 1024f * 1024f, waveReachCutoff: 512.0,
            needSurfaceDetails: true, ref culled, ref vertCulled, ref provider,
            out _, out string? missingReason);
        c.Eq(LodTerrainRenderer.WaterIndirectSubmitOutcome.TransientMissing, missingOutcome,
            "missing mirrored section returns TransientMissing");
        c.True(missingReason != null && drawer.Ready,
            "transient mirror gap reports a reason without permanently latching drawer failure");
        c.Eq(0, drawBackend.BatchesIssued, "preflight abort issues zero GPU batches");

        // 3. Once k2 publishes into mirror, the very next pass submits BOTH sections (End() before CommandCount!).
        var st2 = mirror.StageExpanded(new LodRenderResourceIdentity(1, k2, 3, 0, 3), xyz, rgba, idx, 4, 6);
        mirror.CommitStaged(st2);
        var okOutcome = LodTerrainRenderer.SubmitWaterIndirect(
            cache.Entries, mirror, builder, drawer,
            camX: 0, camY: 70, camZ: 0, worldHeightBlocks: 256,
            cullDistSq: 1024f * 1024f, waveReachCutoff: 512.0,
            needSurfaceDetails: true, ref culled, ref vertCulled, ref provider,
            out var stats, out _);
        c.Eq(LodTerrainRenderer.WaterIndirectSubmitOutcome.Submitted, okOutcome,
            "populated indirect water pass submits commands after calling builder.End()");
        c.Eq(1, stats.Batches, "populated pass issues 1 batch");
        c.Eq(2, stats.Commands, "populated pass issues 2 indirect commands");
        c.Eq(2, stats.Sections, "populated pass accounts for both sections");
        c.Eq(8L, stats.Vertices, "populated pass sums water vertices");
        c.Eq(12L, stats.Indices, "populated pass sums water indices");
        c.Eq(1, drawBackend.BatchesIssued, "backend actually received 1 multi-draw batch");
        c.Eq(2, drawBackend.CommandsIssued, "backend actually received 2 indirect commands");

        // 4. Empty pass (tight cull rejects all sections): returns Empty without touching drawer!
        var emptyOutcome = LodTerrainRenderer.SubmitWaterIndirect(
            cache.Entries, mirror, builder, drawer,
            camX: 0, camY: 70, camZ: 0, worldHeightBlocks: 256,
            cullDistSq: 1f, waveReachCutoff: 512.0,
            needSurfaceDetails: false, ref culled, ref vertCulled, ref provider,
            out _, out _);
        c.Eq(LodTerrainRenderer.WaterIndirectSubmitOutcome.Empty, emptyOutcome,
            "fully culled pass returns Empty cleanly");
        c.Eq(1, drawBackend.BatchesIssued, "empty pass issues no additional batches");
        c.True(drawer.Ready, "empty pass leaves drawer ready");

        // 5. EndDraw() restore failure after issuing the final batch must return Failed and mark drawer failed!
        drawBackend.FailEndDraw = true;
        var restoreFailOutcome = LodTerrainRenderer.SubmitWaterIndirect(
            cache.Entries, mirror, builder, drawer,
            camX: 0, camY: 70, camZ: 0, worldHeightBlocks: 256,
            cullDistSq: 1024f * 1024f, waveReachCutoff: 512.0,
            needSurfaceDetails: true, ref culled, ref vertCulled, ref provider,
            out _, out string? restoreFailReason);
        c.Eq(LodTerrainRenderer.WaterIndirectSubmitOutcome.Failed, restoreFailOutcome,
            "EndDraw() restore failure after final batch fails Draw() instead of reporting success");
        c.True(drawer.Failed && !drawer.Ready && restoreFailReason != null,
            "EndDraw() restore failure permanently marks the drawer failed with diagnostic reason");

        // 5b. Vanished arena page during builder.End() must never escape the water-depth/OIT
        //     prebuild helper: PrepareWaterIndirectCommands catches the finalization throw and
        //     returns Failed with the diagnostic cause, keeping the drawer and caller failure
        //     handler intact.
        {
            var vanishedArenaBackend = new FakeWaterArenaBackend();
            using var vanishedMirror = new LodGpuGeometryMirror(vanishedArenaBackend, 4L * 1024 * 1024);
            var stVanished = vanishedMirror.StageExpanded(
                new LodRenderResourceIdentity(1, k1, 9, 0, 9), xyz, rgba, idx, 4, 6);
            vanishedMirror.CommitStaged(stVanished);
            // Drop the vertex arena pages while the mirror table still holds k1 so builder.End()
            // hits the vanished-page InvalidOperationException.
            vanishedMirror.VertexArena.Dispose();

            var vanishedCache = new LodTerrainRenderer.LodWaterDrawCache();
            var vanishedProvider = new TestWaterEntryProvider(new HashSet<long> { k1 }) { OceanMapLoaded = true };
            vanishedCache.EnsureEntries(new List<long> { k1 }, 1, 1, 1, ref vanishedProvider);
            var vanishedDrawBackend = new FakeWaterDrawBackend();
            using var vanishedDrawer = new LodGpuIndirectDrawer(vanishedDrawBackend, _ => { });
            var vanishedBuilder = new LodGpuIndirectBuilder(packed: false, clustered: false, preserveOrder: true);

            var preparedVanished = LodTerrainRenderer.PrepareWaterIndirectCommands(
                vanishedCache.Entries, vanishedMirror, vanishedBuilder, vanishedDrawer,
                camX: 0, camY: 70, camZ: 0, worldHeightBlocks: 256,
                cullDistSq: 1024f * 1024f, waveReachCutoff: 512.0,
                needSurfaceDetails: false, ref culled, ref vertCulled, ref vanishedProvider);
            c.Eq(LodTerrainRenderer.WaterIndirectSubmitOutcome.Failed, preparedVanished.Outcome,
                "vanished arena page during builder.End() returns Failed instead of throwing out of prebuild");
            c.True(preparedVanished.FailureReason != null
                    && preparedVanished.FailureReason.Contains("vanished", StringComparison.OrdinalIgnoreCase),
                "vanished arena page failure preserves the builder.End() exception reason");
            c.Eq(0, vanishedDrawBackend.BatchesIssued,
                "vanished arena page failure issues zero GPU batches");
        }

        // 6. Verify frame-level transient handoff wiring: depth sets waterDepthTransientMissingThisFrame
        //    on TransientMissing, OIT checks it before throwing on incomplete depth (avoiding latching
        //    waterOitIndirectFailed), and PrepareBeforeFrame resets it next frame so both stages recover.
        string depthSrc = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons", "src", "Render", "LodTerrainRenderer.WaterDepth.cs"));
        string oitSrc = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons", "src", "Render", "LodTerrainRenderer.WaterOit.cs"));
        c.True(depthSrc.Contains("waterDepthTransientMissingThisFrame = false;", StringComparison.Ordinal)
            && depthSrc.Contains("waterDepthTransientMissingThisFrame = true;", StringComparison.Ordinal)
            && oitSrc.Contains("if (useIndirect && waterDepthTransientMissingThisFrame)", StringComparison.Ordinal)
            && oitSrc.IndexOf("if (useIndirect && waterDepthTransientMissingThisFrame)", StringComparison.Ordinal)
                < oitSrc.IndexOf("if (!RequiredWaterDepthCompleted(", StringComparison.Ordinal),
            "transient indirect depth gap skips OIT for that frame only without latching waterOitIndirectFailed");

        // 7. Bounded transient retry policy for non-capacity water-mirror staging failures:
        //    inject one real UploadRejected through StageExpanded, assert RenderDirty re-queue,
        //    then verify automatic staging + indirect submission recovery on the next publish,
        //    bounded halt after retry exhaustion, immediate halt on Oversize, and CapacityExhausted deferral.
        var refused = new HashSet<long>();
        var retries = new Dictionary<long, int>();
        var failed = new HashSet<long>();
        var dirty = new List<long>();
        long observedGen = 0;

        long kRetry = LodWorld.SectionKey(0, 4, 0);
        arenaBackend.RejectNextUpload = true;
        var rejectedStage = mirror.StageExpanded(
            new LodRenderResourceIdentity(1, kRetry, 1, 0, 10), xyz, rgba, idx, 4, 6);
        c.Eq(LodGpuMirrorOutcome.Failed, rejectedStage.Outcome,
            "injected Upload false returns Failed from StageExpanded");
        c.Eq(LodGpuMirrorFailureReason.UploadRejected, rejectedStage.FailureReason,
            "injected Upload false classifies failure as UploadRejected");

        bool reqRetry = LodTerrainRenderer.HandleWaterMirrorPublishFailure(
            kRetry, rejectedStage.FailureReason, mirror.CapacityReclaimedGeneration,
            refused, ref observedGen, retries, failed, dirty.Add, out bool haltedRetry);
        c.True(reqRetry && !haltedRetry && dirty.Count == 1 && dirty[0] == kRetry && !failed.Contains(kRetry),
            "first UploadRejected re-dirties kRetry for automatic recovery without halting");

        // Next publish of the re-dirtied section succeeds, clears retries, and submits cleanly.
        var recoveredStage = mirror.StageExpanded(
            new LodRenderResourceIdentity(1, kRetry, 2, 0, 11), xyz, rgba, idx, 4, 6);
        c.Eq(LodGpuMirrorOutcome.Mirrored, recoveredStage.Outcome,
            "re-dirtied section stages cleanly on next publish");
        mirror.CommitStaged(recoveredStage);
        retries.Remove(kRetry);
        c.True(mirror.TryGet(kRetry, out _), "recovered water section is live in mirror");

        var recoveryDrawBackend = new FakeWaterDrawBackend();
        using var recoveryDrawer = new LodGpuIndirectDrawer(recoveryDrawBackend, _ => { });
        var recoveryCache = new LodTerrainRenderer.LodWaterDrawCache();
        var recoveryProvider = new TestWaterEntryProvider(new HashSet<long> { kRetry }) { OceanMapLoaded = true };
        recoveryCache.EnsureEntries(new List<long> { kRetry }, 1, 1, 1, ref recoveryProvider);
        var recoveryOutcome = LodTerrainRenderer.SubmitWaterIndirect(
            recoveryCache.Entries, mirror, builder, recoveryDrawer,
            camX: 0, camY: 70, camZ: 0, worldHeightBlocks: 256,
            cullDistSq: 1024f * 1024f, waveReachCutoff: 512.0,
            needSurfaceDetails: true, ref culled, ref vertCulled, ref recoveryProvider,
            out var recoveryStats, out _);
        c.Eq(LodTerrainRenderer.WaterIndirectSubmitOutcome.Submitted, recoveryOutcome,
            "indirect water pass recovers and submits after bounded transient retry");
        c.Eq(1, recoveryStats.Commands, "recovered indirect pass draws the recovered section");

        // Exhaust all retries on k1 and confirm bounded halt on attempt 4.
        dirty.Clear();
        bool req1 = LodTerrainRenderer.HandleWaterMirrorPublishFailure(
            k1, LodGpuMirrorFailureReason.UploadRejected, 5,
            refused, ref observedGen, retries, failed, dirty.Add, out bool halted1);
        c.True(req1 && !halted1 && dirty.Count == 1 && dirty[0] == k1 && !failed.Contains(k1),
            "first transient UploadRejected re-dirties k1 for automatic recovery without halting");

        // Exhaust remaining retries and confirm bounded halt on attempt 4.
        bool req2 = LodTerrainRenderer.HandleWaterMirrorPublishFailure(
            k1, LodGpuMirrorFailureReason.UploadRejected, 5,
            refused, ref observedGen, retries, failed, dirty.Add, out bool halted2);
        bool req3 = LodTerrainRenderer.HandleWaterMirrorPublishFailure(
            k1, LodGpuMirrorFailureReason.UploadRejected, 5,
            refused, ref observedGen, retries, failed, dirty.Add, out bool halted3);
        bool req4 = LodTerrainRenderer.HandleWaterMirrorPublishFailure(
            k1, LodGpuMirrorFailureReason.UploadRejected, 5,
            refused, ref observedGen, retries, failed, dirty.Add, out bool halted4);
        c.True(req2 && !halted2 && req3 && !halted3 && !req4 && halted4 && failed.Contains(k1) && !retries.ContainsKey(k1),
            "transient water mirror retries are strictly bounded and halt cleanly after 3 retries");

        // Oversize halts immediately without re-dirtying.
        int dirtyBeforeOversize = dirty.Count;
        bool reqOversize = LodTerrainRenderer.HandleWaterMirrorPublishFailure(
            k2, LodGpuMirrorFailureReason.Oversize, 5,
            refused, ref observedGen, retries, failed, dirty.Add, out bool haltedOversize);
        c.True(!reqOversize && haltedOversize && failed.Contains(k2) && dirty.Count == dirtyBeforeOversize,
            "Oversize water mirror refusal halts immediately without spinning RenderDirty");

        // CapacityExhausted enters refused set keyed on reclaim generation.
        long k3 = LodWorld.SectionKey(0, 3, 0);
        bool reqCap = LodTerrainRenderer.HandleWaterMirrorPublishFailure(
            k3, LodGpuMirrorFailureReason.CapacityExhausted, 9,
            refused, ref observedGen, retries, failed, dirty.Add, out bool haltedCap);
        c.True(reqCap && !haltedCap && refused.Contains(k3) && observedGen == 9,
            "CapacityExhausted defers k3 to waterArenaRefused awaiting water mirror reclaim generation");
    }

    static void VerifyOpaqueMaskSeamCacheEquivalence(Check c)
    {
        var mask = new VanillaReadinessMask(32, 4);
        var seam = new VanillaSeamDistanceField(128);
        var cache = new LodTerrainRenderer.LodOpaqueMaskSeamCache();
        var rng = new Random(530053);

        long[] keys =
        [
            LodWorld.SectionKey(0, 0, 0),
            LodWorld.SectionKey(0, 1, 0),
            LodWorld.SectionKey(0, 2, 1),
            LodWorld.SectionKey(0, 5, 5),
            LodWorld.SectionKey(1, 0, 0),
            LodWorld.SectionKey(1, 2, 2),
            LodWorld.SectionKey(2, 0, 0),
        ];

        int activeMinX = 0, activeMinZ = 0, activeW = 12, activeD = 12;
        int margin = 4;
        int activeSeamCells = 12;
        bool maskOn = true, bandOn = true;

        void AssertEquivalent(string phase)
        {
            var stamp = new LodTerrainRenderer.OpaqueMaskSeamStamp(
                maskOn, maskOn ? mask : null, maskOn ? mask.Revision : -1,
                activeMinX, activeMinZ, activeW, activeD,
                bandOn, bandOn ? seam : null, bandOn ? seam.BuildGeneration : -1,
                activeSeamCells);
            foreach (long k in keys)
            {
                int fp = LodWorld.KeyFootprintBlocks(k);
                bool cached = cache.TouchesMaskOrSeam(k, fp, in stamp, mask, seam);
                bool direct = LodTerrainRenderer.LodOpaqueMaskSeamCache.ComputeTouchesMaskOrSeam(
                    k, fp, in stamp, mask, seam);
                c.Eq(direct, cached, $"opaque mask/seam cache matches uncached during {phase} for key {k}");
            }
        }

        // Initial build + warm cache hit.
        mask.Set(new VanillaChunkCell(2, 1, 2), true);
        seam.Build(mask, activeMinX, activeMinZ, activeW, activeD, margin);
        AssertEquivalent("initial-miss");
        AssertEquivalent("initial-hit");
        c.Eq(keys.Length, cache.Count, "cache holds all queried sections while stamp is stable");

        // Margin-only rebuild (mask.Revision UNCHANGED, seam.BuildGeneration MUST advance!).
        long maskRevBefore = mask.Revision;
        long seamGenBefore = seam.BuildGeneration;
        margin = 10;
        seam.Build(mask, activeMinX, activeMinZ, activeW, activeD, margin);
        c.Eq(maskRevBefore, mask.Revision, "margin-only seam rebuild leaves mask revision unchanged");
        c.True(seam.BuildGeneration > seamGenBefore, "seam BuildGeneration advances on margin-only rebuild");
        AssertEquivalent("margin-only-rebuild");

        // Seam Clear() must advance BuildGeneration so cached true values invalidate.
        long seamGenBeforeClear = seam.BuildGeneration;
        seam.Clear();
        c.True(seam.BuildGeneration > seamGenBeforeClear, "seam BuildGeneration advances on Clear()");
        AssertEquivalent("seam-clear");

        // Replacement mask and seam instances (starting at revision/generation 0 again) must invalidate by ref.
        mask = new VanillaReadinessMask(32, 4);
        seam = new VanillaSeamDistanceField(128);
        mask.Set(new VanillaChunkCell(8, 0, 8), true);
        seam.Build(mask, activeMinX, activeMinZ, activeW, activeD, 4);
        AssertEquivalent("instance-replacement");

        // Randomized mutations: Set, ClearColumn, window move, ActiveSeamCells, band/mask toggles.
        for (int step = 0; step < 40; step++)
        {
            int op = rng.Next(6);
            switch (op)
            {
                case 0:
                    mask.Set(new VanillaChunkCell(rng.Next(0, 14), rng.Next(0, 4), rng.Next(0, 14)), rng.Next(2) == 0);
                    break;
                case 1:
                    mask.ClearColumn(rng.Next(0, 14), rng.Next(0, 14));
                    break;
                case 2:
                    activeMinX = rng.Next(-2, 4);
                    activeMinZ = rng.Next(-2, 4);
                    seam.Build(mask, activeMinX, activeMinZ, activeW, activeD, rng.Next(2, 8));
                    break;
                case 3:
                    activeSeamCells = rng.Next(1, 20);
                    break;
                case 4:
                    bandOn = !bandOn;
                    break;
                case 5:
                    maskOn = !maskOn;
                    break;
            }
            AssertEquivalent($"random-step-{step}");
        }

        // LodWorld.HasDataRevision bumps on new section insertion and Clear(), not on duplicate insert.
        var lodWorld = new LodWorld();
        long rev0 = lodWorld.HasDataRevision;
        long sec = LodWorld.SectionKey(0, 4, 5);
        lodWorld.GetOrCreateSection(sec);
        long rev1 = lodWorld.HasDataRevision;
        c.True(rev1 > rev0, "HasDataRevision advances when a new section enters HasDataSet");
        lodWorld.GetOrCreateSection(sec);
        c.Eq(rev1, lodWorld.HasDataRevision, "HasDataRevision stays stable when fetching an already-present section");
        lodWorld.Clear();
        c.True(lodWorld.HasDataRevision > rev1, "HasDataRevision advances when LodWorld.Clear clears HasDataSet");
    }

    struct TestWaterEntryProvider(HashSet<long> waterKeys) : LodTerrainRenderer.ILodWaterEntryProvider
    {
        public double MinVisibleMaxY = double.NegativeInfinity;
        public bool OceanMapLoaded;
        public int OceanityProbes;
        public int OceanityOutOfReachSkips;
        public int EdgeProbes;

        public bool TryGetWaterMesh(long key, out MeshRef? mesh)
        {
            mesh = null;
            return waterKeys.Contains(key);
        }

        public LodHeightSpan GetWaterHeightSpan(long key) => new(60f, 64f, true);

        public bool BoxInView(double minX, double minY, double minZ, double maxX, double maxY, double maxZ) =>
            maxY > MinVisibleMaxY;

        public float ResolveOceanity(long key, double originX, double originZ, int footprint)
        {
            OceanityProbes++;
            return OceanMapLoaded ? 0.75f : 0f;
        }

        public void NoteOceanitySkippedOutOfReach() => OceanityOutOfReachSkips++;

        public int ResolveStandInQuarters(long key) => 0b0011;

        public byte ResolveOpenEdges(long key)
        {
            EdgeProbes++;
            return LodGpuSectionFacts.OpenPlusX;
        }

        public float ResolveLightTile(long key) => 7f;
    }
}
