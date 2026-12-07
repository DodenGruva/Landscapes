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
            && pass.Contains("ShaderProgramBase.CurrentShaderProgram == waterDepthProg"),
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
        int drawn = pass.IndexOf("DrawWaterDepthMeshes(cullSq);", StringComparison.Ordinal);
        int stopped = drawn > 0 ? pass.IndexOf("prog.Stop();", drawn, StringComparison.Ordinal) : -1;
        int resolved = pass.IndexOf("if (majority) ResolveWaterDepthMajority(target);", StringComparison.Ordinal);
        int repaired = pass.IndexOf("RepairWaterDepth(target);", StringComparison.Ordinal);
        c.True(drawn > 0 && stopped > drawn && resolved > stopped && repaired > resolved,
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
        c.True(murk.Contains("if (vhExactWaterDepth == 0) return getUnderwaterMurkiness();")
            && murk.Contains("if (vhExactWaterDepth == 0) return getSkyMurkiness();"),
            "without this frame's images the engine's own helpers answer, as before");
        c.True(!finish.Contains("getUnderwaterMurkiness()") && !finish.Contains("getSkyMurkiness()")
            && !farseer.Contains("getSkyMurkiness()"),
            "cached ground, its fade to the sky and Farseer all read the exact picture");
        c.True(full.Contains("WaterDepthMajority && waterDepthCompletedThisFrame")
            && full.Contains("&& waterJunctionSnapshotReady"),
            "the exact picture is used only when this frame drew both images");
        c.True(renderer.Contains("BindExactWaterDepth(target);")
            && (renderer.Contains("if (!ReferenceEquals(prog, waterDepthProg))\n            BindExactWaterDepth(prog);")
                || renderer.Contains("if (!ReferenceEquals(prog, waterDepthProg))\r\n            BindExactWaterDepth(prog);")),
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

        c.True(pass.Contains("InspectWaterDepthActiveUniforms(waterDepthProg);"),
            "water-depth active-uniform guard re-runs on every shader load/reload");
        c.True(pass.Contains("if (waterDepthLeanUniformsOk) ApplyWaterDepthUniforms(prog, approvedView);")
            && pass.Contains("else ApplyFrameUniforms(prog, approvedView);"),
            "water-depth falls back to full ApplyFrameUniforms whenever the active-uniform guard rejects");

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
    }

    struct TestWaterEntryProvider(HashSet<long> waterKeys) : LodTerrainRenderer.ILodWaterEntryProvider
    {
        public double MinVisibleMaxY = double.NegativeInfinity;
        public bool OceanMapLoaded;
        public int OceanityProbes;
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

        public int ResolveStandInQuarters(long key) => 0b0011;

        public byte ResolveOpenEdges(long key)
        {
            EdgeProbes++;
            return LodGpuSectionFacts.OpenPlusX;
        }

        public float ResolveLightTile(long key) => 7f;
    }
}
