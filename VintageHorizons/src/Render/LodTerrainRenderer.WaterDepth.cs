using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    // Vanilla builds liquid depth at Before/0.995. Prepare current meshes/projection
    // before that, then append cached water before either opaque ground renderer runs.
    internal const double PrepareBeforeOrder = 0.994;
    internal const double WaterDepthBeforeOrder = 0.996;
    // The engine moves the player at Before/1.0 (EntityBehaviorPlayerPhysics), after both of
    // the above. Ownership's range half is checked once more after that, before anything
    // draws; see LodTerrainRenderer.LateRangeCheck.cs.
    internal const double LateRangeBeforeOrder = 1.001;
    BeforeStageRenderer? prepareStageRenderer;
    BeforeStageRenderer? waterDepthStageRenderer;
    BeforeStageRenderer? lateRangeRenderer;
    IShaderProgram? waterDepthProg;
    bool waterDepthShaderOk;
    bool waterDepthFailed;
    bool waterDepthCompletedThisFrame;
    bool beforeStageRan;
    readonly LodWaterFrameState waterFrame = new();
    bool preparedFrameReady => waterFrame.IsPrepared(frameCounter, currentWorldEpoch());
    bool frameTimingOpen;
    long beforeStageStart;
    long beforeStageTicks;
    public int WaterDepthDraws { get; private set; }
    public string WaterDepthSkipReason { get; private set; } = "not run";
    public string WaterDepthUniformPath { get; private set; } = "not loaded";
    public long WaterCandidatesWalked => waterDrawCache.CandidatesWalked;
    bool waterDepthLeanUniformsOk;
    bool waterDepthNeedsNoiseOrigin;
    bool waterDepthNeedsSectionSize;
    bool waterDepthNeedsOpenEdges;
    readonly LodOpenGlStateApi waterDepthStateApi = new();
    readonly int[] waterDepthViewport = new int[4];
    readonly bool[] waterDepthColorMask = new bool[4];
    readonly Vec2f waterDepthTexelScale = new();
    readonly Vec2f waterResolveBlockSize = new();

    internal readonly record struct WaterCaptureSnapshot(
        string DepthUniformPath,
        long CandidatesWalked,
        long OceanityLookups,
        long OceanityMisses,
        long OceanityExceptions);

    internal WaterCaptureSnapshot CaptureWaterDiagnostics() => new(
        WaterDepthUniformPath,
        WaterCandidatesWalked,
        OceanityLookups,
        OceanityMisses,
        OceanityExceptions);
    int waterMeshesVersion;
    readonly LodWaterDrawCache waterDrawCache = new();

    const string HitchWaterDepthBetween = "vh:waterdepth:other";
    const string HitchWaterDepthSnapshot = "vh:waterdepth:snapshot";
    const string HitchWaterDepthUniforms = "vh:waterdepth:uniforms";
    const string HitchWaterDepthDraw = "vh:waterdepth:draw";
    const string HitchWaterDepthPost = "vh:waterdepth:post";

    internal struct WaterDrawEntry
    {
        public long Key;
        public MeshRef Mesh;
        public double OriginX;
        public double OriginZ;
        public int Footprint;
        public float ColumnBlocks;
        public LodHeightSpan HeightSpan;
        public int MaskOriginX;
        public int MaskOriginZ;
        public bool DepthDetailsResolved;
        public float Oceanity;
        public int StandInQuarters;
        public bool SurfaceDetailsResolved;
        public byte OpenEdges;
        public float LightTile;
    }

    static readonly HashSet<string> WaterDepthLeanWrittenUniforms = new(StringComparer.Ordinal)
    {
        // Frame uniforms written by ApplyWaterDepthUniforms
        "viewMatrix",
        "projectionMatrix",
        "viewDistance",
        "farViewDistance",
        "bandSinkBlocks",
        "cacheHandoffDistance",
        "maskEnabled",
        "waterNearChunks",
        "camChunkX",
        "camChunkZ",
        "waterSurfaceVisible",
        "playerpos",
        "waterWaveCounter",
        "windWaveCounter",
        "waterWaveIntensity",
        "windWaveIntensity",
        "windSpeed",
        "vhWaveReach",
        "maskMinX",
        "maskMinZ",
        "maskWidth",
        "maskDepth",
        "maskCapacity",
        "maskVerticalChunks",
        "readinessMask",
        // Pass-local uniforms written by DrawWaterDepthBefore
        "maskDebug",
        "waterJunctionDepth",
        "vhWaterDepthTexelScale",
        "vanillaWaterDepth",
        // Per-draw uniforms written by TrySetupWaterEntry
        "modelMatrix",
        "columnBlocks",
        "vhStandInQuarters",
        "vhOceanity",
        "maskSectionOriginX",
        "maskSectionOriginZ",
        "noiseOrigin",
        "sectionSize",
        "openEdges",
    };

    // Vertexwarp globals uploaded by ShaderProgramBase.Use() (never by ApplyFrameUniforms).
    internal static readonly HashSet<string> WaterDepthEngineUseUniforms = new(StringComparer.Ordinal)
    {
        "glitchWaviness",
        "globalWarpIntensity",
        "perceptionEffectId",
        "perceptionEffectIntensity",
        "timeCounter",
    };

    internal static bool EvaluateWaterDepthActiveUniforms(
        IEnumerable<string> activeUniformNames,
        out bool needsNoiseOrigin,
        out bool needsSectionSize,
        out bool needsOpenEdges,
        out string? uncoveredUniform)
    {
        needsNoiseOrigin = false;
        needsSectionSize = false;
        needsOpenEdges = false;
        uncoveredUniform = null;
        foreach (string name in activeUniformNames)
        {
            if (string.IsNullOrEmpty(name)) continue;
            if (name == "noiseOrigin") needsNoiseOrigin = true;
            else if (name == "sectionSize") needsSectionSize = true;
            else if (name == "openEdges") needsOpenEdges = true;
            if (!WaterDepthLeanWrittenUniforms.Contains(name)
                && !WaterDepthEngineUseUniforms.Contains(name))
            {
                uncoveredUniform = name;
                return false;
            }
        }
        return true;
    }

    internal interface ILodWaterEntryProvider
    {
        bool TryGetWaterMesh(long key, out MeshRef? mesh);
        LodHeightSpan GetWaterHeightSpan(long key);
        bool BoxInView(double minX, double minY, double minZ, double maxX, double maxY, double maxZ);
        float ResolveOceanity(long key, double originX, double originZ, int footprint);
        int ResolveStandInQuarters(long key);
        byte ResolveOpenEdges(long key);
        float ResolveLightTile(long key);
    }

    internal sealed class LodWaterDrawCache
    {
        readonly List<WaterDrawEntry> entries = new();
        bool valid;
        long frame = -1;
        long epoch = -1;
        int meshVersion = -1;

        public long CandidatesWalked { get; private set; }
        public long Builds { get; private set; }
        public Span<WaterDrawEntry> Entries => CollectionsMarshal.AsSpan(entries);

        public void Invalidate()
        {
            valid = false;
            entries.Clear();
        }

        public void EnsureEntries<TProvider>(
            List<long> drawList,
            long currentFrame,
            long currentEpoch,
            int currentMeshVersion,
            ref TProvider provider)
            where TProvider : struct, ILodWaterEntryProvider
        {
            if (valid && frame == currentFrame && epoch == currentEpoch && meshVersion == currentMeshVersion)
                return;

            entries.Clear();
            CandidatesWalked += drawList.Count;
            Builds++;
            ReadOnlySpan<long> keys = CollectionsMarshal.AsSpan(drawList);
            for (int i = 0; i < keys.Length; i++)
            {
                long key = keys[i];
                if (!provider.TryGetWaterMesh(key, out MeshRef? mesh)) continue;
                int footprint = LodWorld.KeyFootprintBlocks(key);
                double originX = LodWorld.KeySx(key) * (double)footprint;
                double originZ = LodWorld.KeySz(key) * (double)footprint;
                entries.Add(new WaterDrawEntry
                {
                    Key = key,
                    Mesh = mesh!,
                    OriginX = originX,
                    OriginZ = originZ,
                    Footprint = footprint,
                    ColumnBlocks = (float)LodWorld.ColumnStepBlocks(LodWorld.KeyLevel(key)),
                    HeightSpan = provider.GetWaterHeightSpan(key),
                    MaskOriginX = (int)(originX / VanillaReadinessMask.ChunkBlocks),
                    MaskOriginZ = (int)(originZ / VanillaReadinessMask.ChunkBlocks),
                });
            }
            frame = currentFrame;
            epoch = currentEpoch;
            meshVersion = currentMeshVersion;
            valid = true;
        }

        public static bool TryPrepareEntry<TProvider>(
            ref WaterDrawEntry entry,
            double camX,
            double camY,
            double camZ,
            double worldHeightBlocks,
            float cullDistSq,
            ref int culledCount,
            ref int verticalCulledCount,
            bool needSurfaceDetails,
            ref TProvider provider,
            out double relX,
            out double relZ)
            where TProvider : struct, ILodWaterEntryProvider
        {
            relX = 0.0;
            relZ = 0.0;
            if (LodFarDistance.SectionPastCull(entry.OriginX, entry.OriginZ, entry.Footprint,
                camX, camZ, cullDistSq))
            {
                return false;
            }

            relX = entry.OriginX - camX;
            relZ = entry.OriginZ - camZ;
            double boxMinY = -camY;
            double boxMaxY = worldHeightBlocks - camY;
            if (entry.HeightSpan.HasGeometry)
            {
                boxMinY = entry.HeightSpan.MinY - camY;
                boxMaxY = entry.HeightSpan.MaxY - camY;
            }

            if (!provider.BoxInView(relX, boxMinY, relZ, relX + entry.Footprint, boxMaxY, relZ + entry.Footprint))
            {
                culledCount++;
                if (entry.HeightSpan.HasGeometry
                    && provider.BoxInView(relX, -camY, relZ,
                        relX + entry.Footprint, worldHeightBlocks - camY, relZ + entry.Footprint))
                {
                    verticalCulledCount++;
                }
                return false;
            }

            if (!entry.DepthDetailsResolved)
            {
                entry.Oceanity = provider.ResolveOceanity(entry.Key, entry.OriginX, entry.OriginZ, entry.Footprint);
                entry.StandInQuarters = provider.ResolveStandInQuarters(entry.Key);
                entry.DepthDetailsResolved = true;
            }

            if (needSurfaceDetails && !entry.SurfaceDetailsResolved)
            {
                entry.OpenEdges = provider.ResolveOpenEdges(entry.Key);
                entry.LightTile = provider.ResolveLightTile(entry.Key);
                entry.SurfaceDetailsResolved = true;
            }

            return true;
        }
    }

    readonly struct RendererWaterEntryProvider(LodTerrainRenderer renderer) : ILodWaterEntryProvider
    {
        public bool TryGetWaterMesh(long key, out MeshRef? mesh) =>
            renderer.waterMeshes.TryGetValue(key, out mesh);

        public LodHeightSpan GetWaterHeightSpan(long key) =>
            renderer.SectionSpan(key, waterPass: true);

        public bool BoxInView(double minX, double minY, double minZ, double maxX, double maxY, double maxZ) =>
            renderer.frustum.BoxInView(minX, minY, minZ, maxX, maxY, maxZ);

        public float ResolveOceanity(long key, double originX, double originZ, int footprint) =>
            renderer.SectionOceanity(key, originX, originZ, footprint);

        public int ResolveStandInQuarters(long key) =>
            renderer.StandInQuartersFor(key);

        public byte ResolveOpenEdges(long key) =>
            renderer.ComputeOpenEdges(key);

        public float ResolveLightTile(long key) =>
            renderer.blockLightTiles.TileNumber(key);
    }

    void InvalidateWaterDrawEntries() => waterDrawCache.Invalidate();

    void InvalidateWaterFrame()
    {
        waterFrame.Invalidate();
        InvalidateWaterDrawEntries();
    }

    Span<WaterDrawEntry> EnsureWaterDrawEntries()
    {
        var provider = new RendererWaterEntryProvider(this);
        waterDrawCache.EnsureEntries(drawList, frameCounter, currentWorldEpoch(), waterMeshesVersion, ref provider);
        return waterDrawCache.Entries;
    }

    byte ComputeOpenEdges(long key) => (byte)(
        (HasNeighbourData(key, -1, 0) ? 0 : LodGpuSectionFacts.OpenMinusX)
        | (HasNeighbourData(key, 1, 0) ? 0 : LodGpuSectionFacts.OpenPlusX)
        | (HasNeighbourData(key, 0, -1) ? 0 : LodGpuSectionFacts.OpenMinusZ)
        | (HasNeighbourData(key, 0, 1) ? 0 : LodGpuSectionFacts.OpenPlusZ));

    bool TrySetupWaterEntry(
        ref WaterDrawEntry entry,
        float cullDistSq,
        bool needSurfaceUniforms,
        bool uploadNoiseOrigin,
        bool uploadSectionSize,
        bool uploadOpenEdges)
    {
        bool needNoise = needSurfaceUniforms || uploadNoiseOrigin;
        bool needSize = needSurfaceUniforms || uploadSectionSize;
        bool needEdges = needSurfaceUniforms || uploadOpenEdges;
        var provider = new RendererWaterEntryProvider(this);
        if (!LodWaterDrawCache.TryPrepareEntry(
            ref entry,
            camPos.X, camPos.Y, camPos.Z, worldHeight,
            cullDistSq,
            ref culledThisFrame,
            ref verticalCulledThisFrame,
            needSurfaceDetails: needNoise || needEdges,
            ref provider,
            out double relX,
            out double relZ))
        {
            return false;
        }

        prog!.Uniform("vhOceanity", entry.Oceanity);
        modelMat.Identity().Translate(relX, -camPos.Y, relZ);
        prog.UniformMatrix("modelMatrix", modelMat.Values);
        prog.Uniform("columnBlocks", entry.ColumnBlocks);
        prog.Uniform("vhStandInQuarters", entry.StandInQuarters);
        if (readinessMaskActive)
        {
            prog.Uniform("maskSectionOriginX", entry.MaskOriginX);
            prog.Uniform("maskSectionOriginZ", entry.MaskOriginZ);
        }
        if (needNoise)
            prog.Uniform("noiseOrigin", (float)entry.OriginX, (float)entry.OriginZ, 0f, entry.LightTile);
        if (needSize)
            prog.Uniform("sectionSize", (float)entry.Footprint);
        if (needEdges)
        {
            byte openEdges = entry.OpenEdges;
            prog.Uniform("openEdges",
                (openEdges & LodGpuSectionFacts.OpenMinusX) != 0 ? 1f : 0f,
                (openEdges & LodGpuSectionFacts.OpenPlusX) != 0 ? 1f : 0f,
                (openEdges & LodGpuSectionFacts.OpenMinusZ) != 0 ? 1f : 0f,
                (openEdges & LodGpuSectionFacts.OpenPlusZ) != 0 ? 1f : 0f);
        }
        return true;
    }

    void InspectWaterDepthActiveUniforms(IShaderProgram program)
    {
        waterDepthLeanUniformsOk = false;
        waterDepthNeedsNoiseOrigin = true;
        waterDepthNeedsSectionSize = true;
        waterDepthNeedsOpenEdges = true;
        WaterDepthUniformPath = "full (fallback: uninspected)";

        if (program is not ShaderProgramBase native || native.ProgramId <= 0)
        {
            WaterDepthUniformPath = "full (fallback: non-native shader program)";
            capi.Logger.Warning(
                "[Landscapes] water-depth lean uniforms disabled (non-native shader program); using full frame uniforms.");
            return;
        }

        try
        {
            DrainGlErrorsBounded();
            GL.GetProgram(native.ProgramId, GetProgramParameterName.ActiveUniforms, out int activeCount);
            if (GL.GetError() != ErrorCode.NoError || activeCount < 0)
            {
                WaterDepthUniformPath = "full (fallback: GL active-uniform query failed)";
                capi.Logger.Warning(
                    "[Landscapes] water-depth lean uniforms disabled (GL active-uniform query failed); using full frame uniforms.");
                return;
            }

            var activeNames = new List<string>(activeCount);
            for (int i = 0; i < activeCount; i++)
            {
                string name = GL.GetActiveUniform(native.ProgramId, i, out _, out _);
                if (!string.IsNullOrEmpty(name)) activeNames.Add(name);
            }
            if (GL.GetError() != ErrorCode.NoError)
            {
                WaterDepthUniformPath = "full (fallback: GL uniform enumeration failed)";
                capi.Logger.Warning(
                    "[Landscapes] water-depth lean uniforms disabled (GL uniform enumeration failed); using full frame uniforms.");
                return;
            }

            if (EvaluateWaterDepthActiveUniforms(
                activeNames,
                out bool needsNoiseOrigin,
                out bool needsSectionSize,
                out bool needsOpenEdges,
                out string? uncovered))
            {
                waterDepthLeanUniformsOk = true;
                waterDepthNeedsNoiseOrigin = needsNoiseOrigin;
                waterDepthNeedsSectionSize = needsSectionSize;
                waterDepthNeedsOpenEdges = needsOpenEdges;
                WaterDepthUniformPath = "lean";
            }
            else
            {
                WaterDepthUniformPath = "full (fallback: uncovered " + uncovered + ")";
                capi.Logger.Warning(
                    "[Landscapes] water-depth lean uniforms disabled (uncovered active uniform '{0}'); using full frame uniforms.",
                    uncovered);
            }
        }
        catch (Exception e)
        {
            WaterDepthUniformPath = "full (fallback: " + e.Message + ")";
            capi.Logger.Warning(
                "[Landscapes] water-depth lean uniforms disabled ({0}); using full frame uniforms.",
                e.Message);
        }
    }

    void ApplyWaterDepthUniforms(IShaderProgram target, float viewDistance)
    {
        var rapi = capi.Render;
        target.UniformMatrix("viewMatrix", rapi.CameraMatrixOriginf);
        target.UniformMatrix("projectionMatrix", rapi.CurrentProjectionMatrix);
        target.Uniform("viewDistance", viewDistance);
        target.Uniform("farViewDistance", TerrainFadeDistance);
        target.Uniform("bandSinkBlocks", Math.Max(0, BandSinkVoxels) / 16f);

        bool maskOwnsPixels = readinessMaskActive && readinessMask != null;
        target.Uniform("cacheHandoffDistance", maskOwnsPixels
            ? MaskNearFloor()
            : readinessOwnsHandoff
                ? readinessHandoffDistance
                : LodNearHandoff.InnerDiscardRadius(viewDistance));
        target.Uniform("maskEnabled", maskOwnsPixels ? 1 : 0);
        target.Uniform("waterNearChunks", waterNearChunks);
        target.Uniform("camChunkX", (int)VanillaRenderReadiness.ChunkCoordinate((double)camPos.X));
        target.Uniform("camChunkZ", (int)VanillaRenderReadiness.ChunkCoordinate((double)camPos.Z));
        target.Uniform("waterSurfaceVisible", WaterSurfaceVisible ? 1 : 0);

        DefaultShaderUniforms engineUniforms = rapi.ShaderUniforms;
        framePlayerPos.Set(
            (float)engineUniforms.playerReferencePos.X,
            (float)engineUniforms.playerReferencePos.Y,
            (float)engineUniforms.playerReferencePos.Z);
        target.Uniform("playerpos", framePlayerPos);
        target.Uniform("waterWaveCounter", engineUniforms.WaterWaveCounter);
        target.Uniform("windWaveCounter", engineUniforms.WindWaveCounter);
        target.Uniform("waterWaveIntensity", engineUniforms.WaterWaveIntensity);
        target.Uniform("windWaveIntensity", engineUniforms.WindWaveIntensity);
        target.Uniform("windSpeed", engineUniforms.WindSpeed);
        target.Uniform("vhWaveReach", WaterSeamStripBlocks > 0 ? WaterWaveReachBlocks : 0f);

        if (maskOwnsPixels && readiness != null && readinessMaskTexture != null)
        {
            target.Uniform("maskMinX", readiness.ActiveMinChunkX);
            target.Uniform("maskMinZ", readiness.ActiveMinChunkZ);
            target.Uniform("maskWidth", readiness.ActiveWidth);
            target.Uniform("maskDepth", readiness.ActiveDepth);
            target.Uniform("maskCapacity", readinessMask!.Width);
            target.Uniform("maskVerticalChunks", readinessMask.VerticalChunks);
            target.BindTexture2D("readinessMask", readinessMaskTexture.TextureId,
                ReadinessMaskUnit);
        }
    }
    bool waterJunctionDepth = true;
    public bool WaterJunctionDepth
    {
        get => waterJunctionDepth;
        set
        {
            if (waterJunctionDepth == value) return;
            waterJunctionDepth = value;
            gpuTelemetry.ResetWaterDepthInterval();
        }
    }
    public string WaterJunctionStatus { get; private set; } = "not run";
    bool waterJunctionFailed;
    bool waterJunctionSnapshotReady;

    sealed class BeforeStageRenderer(Action<float> render, double order, string name) : IRenderer
    {
        // Named once here so the hitch recorder's profiler marks allocate nothing per frame.
        readonly string vanillaBefore = "before vh:" + name;
        readonly string ours = "vh:" + name;

        public double RenderOrder => order;
        public int RenderRange => 9999;

        public void OnRenderFrame(float dt, EnumRenderStage stage)
        {
            LodHitchMarks.Scope range = LodHitchMarks.Enter(vanillaBefore, ours);
            try
            {
                render(dt);
            }
            finally
            {
                range.Leave();
            }
        }

        public void Dispose() { }
    }

    void RegisterWaterDepthStages()
    {
        prepareStageRenderer = new BeforeStageRenderer(PrepareBeforeFrame, PrepareBeforeOrder, "prepare");
        waterDepthStageRenderer = new BeforeStageRenderer(CaptureWaterDepthStage, WaterDepthBeforeOrder, "waterdepth");
        waterCaptureEndRenderer = new BeforeStageRenderer(FinishWaterFrame, 0.99, "watercapture");
        waterOitRenderer = new BeforeStageRenderer(DrawWaterOit, WaterOitOrder, "water");
        revealageBeforeRenderer = new BeforeStageRenderer(SnapshotRevealageBeforeChunks,
            RevealageBeforeChunksOrder, "revealagebefore");
        capi.Event.RegisterRenderer(revealageBeforeRenderer, EnumRenderStage.OIT, "dodenslandscapes-revealagebefore");
        capi.Event.RegisterRenderer(prepareStageRenderer, EnumRenderStage.Before, "dodenslandscapes-prepare");
        capi.Event.RegisterRenderer(waterDepthStageRenderer, EnumRenderStage.Before, "dodenslandscapes-waterdepth");
        lateRangeRenderer = new BeforeStageRenderer(RunLateRangeCheck, LateRangeBeforeOrder, "laterange");
        capi.Event.RegisterRenderer(lateRangeRenderer, EnumRenderStage.Before, "dodenslandscapes-laterange");
        capi.Event.RegisterRenderer(waterCaptureEndRenderer, EnumRenderStage.AfterOIT, "dodenslandscapes-watercapture");
        capi.Event.RegisterRenderer(waterOitRenderer, EnumRenderStage.OIT, "dodenslandscapes-water");
    }

    void UnregisterWaterDepthStages()
    {
        if (prepareStageRenderer != null)
            capi.Event.UnregisterRenderer(prepareStageRenderer, EnumRenderStage.Before);
        if (waterDepthStageRenderer != null)
            capi.Event.UnregisterRenderer(waterDepthStageRenderer, EnumRenderStage.Before);
        if (lateRangeRenderer != null)
            capi.Event.UnregisterRenderer(lateRangeRenderer, EnumRenderStage.Before);
        prepareStageRenderer = waterDepthStageRenderer = lateRangeRenderer = null;
        if (waterCaptureEndRenderer != null)
            capi.Event.UnregisterRenderer(waterCaptureEndRenderer, EnumRenderStage.AfterOIT);
        waterCaptureEndRenderer = null;
        if (waterOitRenderer != null)
            capi.Event.UnregisterRenderer(waterOitRenderer, EnumRenderStage.OIT);
        waterOitRenderer = null;
        if (revealageBeforeRenderer != null)
            capi.Event.UnregisterRenderer(revealageBeforeRenderer, EnumRenderStage.OIT);
        revealageBeforeRenderer = null;
        InvalidateWaterFrame();
        EndWaterFrameTiming();
        waterCaptureDirectory = null;
        DisposeWaterOitCoverageResources();
        DisposeWaterRepairResources();
        DisposeWaterFullDepthResources();
    }

    void PrepareBeforeFrame(float dt)
    {
        EnsureShadersLoaded();
        EndWaterFrameTiming();
        beforeStageStart = frameTimeline.Begin();
        frameTimingOpen = true;
        beforeStageTicks = 0;
        beforeStageRan = true;
        WaterDepthDraws = 0;
        waterDepthCompletedThisFrame = false;
        WaterDepthSkipReason = "not run";
        WaterJunctionStatus = "depth pass not run";
        waterJunctionSnapshotReady = false;
        WaterOitDraws = 0;
        WaterOitSkipReason = "not selected";
        try
        {
            PrepareRenderFrame(dt);
            long silhouetteStart = Stopwatch.GetTimestamp();
            LodHitchMarks.Scope farseerPart = LodHitchMarks.EnterPart(
                HitchPrepareBetween, HitchPrepareFarseer, timeGpu: false);
            try { PrepareSilhouetteFrame(); }
            finally { farseerPart.Leave(); }
            long silhouetteTicks = Stopwatch.GetTimestamp() - silhouetteStart;
            NoteSilhouettePrepare(silhouetteTicks);
            if (Silhouettes is { Enabled: true }) SilhouettePrepareCost.AddElapsedTicks(silhouetteTicks);
            BeginWaterCapture();
        }
        finally { beforeStageTicks = Stopwatch.GetTimestamp() - beforeStageStart; }
    }

    void LoadWaterDepthShader()
    {
        waterDepthProg = capi.Shader.NewShaderProgram();
        waterDepthProg.AssetDomain = "dodenslandscapes";
        waterDepthProg.VertexShader = capi.Shader.NewShader(EnumShaderType.VertexShader);
        waterDepthProg.FragmentShader = capi.Shader.NewShader(EnumShaderType.FragmentShader);
        RegisterShader("lodwaterdepth", waterDepthProg);
        waterDepthShaderOk = waterDepthProg.Compile();
        if (waterDepthShaderOk)
        {
            LodTerrainSamplerLayout.Configure(waterDepthProg);
            InspectWaterDepthActiveUniforms(waterDepthProg);
        }
        else
        {
            waterDepthLeanUniformsOk = false;
            WaterDepthUniformPath = "shader unavailable";
        }
        LoadWaterRepairShader();
        LoadWaterResolveShader();
        waterDepthFailed = false;
        waterJunctionFailed = false;
        if (waterDepthShaderOk)
            capi.Logger.Detail("[Landscapes] cached water-depth shader ready.");
        else
            capi.Logger.Error(
                "[Landscapes] cached water-depth shader unavailable; when murk/coverage "
                + "is requested cached water will be suppressed instead of using vanilla-only depth.");
    }

    void DrawWaterDepthBefore(float dt)
    {
        if (!preparedFrameReady || !WaterGroundMurk || !WaterDepthCoverage
            || !WaterSurfaceVisible || !waterDepthShaderOk || waterDepthFailed
            || waterDepthProg == null || waterDepthProg.LoadError || waterMeshes.Count == 0)
        {
            WaterDepthSkipReason = !preparedFrameReady ? "frame not prepared"
                : !WaterGroundMurk ? "murk off" : !WaterDepthCoverage ? "coverage off"
                : !WaterSurfaceVisible ? "surface off" : waterMeshes.Count == 0 ? "no meshes"
                : "depth shader unavailable";
            return;
        }
        // The engine's Before renderer stops its shader before returning. Do not take
        // over a program left active by another renderer.
        if (ShaderProgramBase.CurrentShaderProgram != null)
        {
            WaterDepthSkipReason = "another shader is active";
            return;
        }

        var buffers = capi.Render.FrameBuffers;
        int index = (int)EnumFrameBuffer.LiquidDepth;
        if (buffers == null || index >= buffers.Count)
        {
            WaterDepthSkipReason = "liquid framebuffer missing";
            return;
        }
        var target = buffers[index];
        if (target == null || target.FboId == 0 || target.DepthTextureId == 0
            || target.Width <= 0 || target.Height <= 0)
        {
            WaterDepthSkipReason = "liquid framebuffer invalid";
            return;
        }
        WaterDepthSkipReason = "none";

        long started = Stopwatch.GetTimestamp();
        var stateApi = waterDepthStateApi;
        var state = LodGlStateGuard.Capture(stateApi,
            LodGlStateMask.Framebuffers | LodGlStateMask.VertexArray | LodGlStateMask.Program
            | LodGlStateMask.Texture2DUnit0);
        var pipeline = LodHzbPipelineState.Capture(waterDepthViewport, waterDepthColorMask);
        IShaderProgram? previous = prog;
        bool previousBuilding = indirectPassActive;
        int previousCulled = culledThisFrame;
        int previousVerticalCulled = verticalCulledThisFrame;
        GL.ActiveTexture((TextureUnit)((int)TextureUnit.Texture0 + LodTerrainSamplerLayout.VanillaWaterDepth));
        int previousJunctionTexture = GL.GetInteger(GetPName.TextureBinding2D);
        // Diagnostic readback stalls the GPU; keep capture frames out of timings.
        bool timeDepth = waterCaptureDirectory == null;
        if (timeDepth) gpuTelemetry.BeginWaterDepth();
        try
        {
            GL.Disable(EnableCap.ScissorTest);
            // Freeze vanilla's actual coverage before appending any cached geometry.
            // On allocation/copy failure retain the established mask-only depth path.
            bool junctionReady = false;
            WaterJunctionStatus = !WaterJunctionDepth ? "off" : "snapshot unavailable";
            LodHitchMarks.Scope snapshotPart = LodHitchMarks.EnterCapturePart(
                HitchWaterDepthBetween, HitchWaterDepthSnapshot);
            try
            {
                if (WaterJunctionDepth && !waterJunctionFailed)
                {
                    try
                    {
                        SnapshotWaterDepth(target, vanillaOnly: true);
                        junctionReady = true;
                        waterJunctionSnapshotReady = true;
                        WaterJunctionStatus = "active";
                    }
                    catch (Exception e)
                    {
                        waterJunctionFailed = true;
                        throw new InvalidOperationException(
                            "required water junction-depth snapshot failed", e);
                    }
                }
                else if (WaterDepthRepair && !waterRepairFailed
                    && (waterRepairErrorChecksLeft > 0 || NeedsWaterRepairStorageCheck(target)))
                {
                    // When the pre-draw junction snapshot did not run, drain foreign incoming GL errors
                    // at pass entry so the post-draw repair snapshot only sees errors from our own draw.
                    DrainPendingGlErrors("before water-depth pass", ref waterRepairReportedPendingError);
                }
            }
            finally { snapshotPart.Leave(); }

            bool majority = WaterDepthMajority;
            Vec2f texelScale;
            if (majority) texelScale = BindFullWaterDepth(target);
            else
            {
                waterDepthTexelScale.X = 1f;
                waterDepthTexelScale.Y = 1f;
                texelScale = waterDepthTexelScale;
                GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, target.FboId);
                GL.Viewport(0, 0, target.Width, target.Height);
            }
            GL.Disable(EnableCap.Blend);
            GL.Disable(EnableCap.CullFace);
            GL.Disable(EnableCap.ScissorTest);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Less);
            GL.DepthMask(true);
            GL.ColorMask(false, false, false, false);
            // Never clear: the nearest of existing vanilla water and surviving cached
            // water belongs in this separate image. Primary terrain depth is untouched.
            prog = waterDepthProg;
            indirectPassActive = false;
            LodHitchMarks.Scope uniformsPart = LodHitchMarks.EnterCapturePart(
                HitchWaterDepthBetween, HitchWaterDepthUniforms);
            try
            {
                prog.Use();
                float approvedView = ApprovedViewDistance();
                if (waterDepthLeanUniformsOk) ApplyWaterDepthUniforms(prog, approvedView);
                else ApplyFrameUniforms(prog, approvedView);
                prog.Uniform("maskDebug", 0);
                prog.Uniform("waterJunctionDepth", 0);
                prog.Uniform("vhWaterDepthTexelScale", texelScale);
                if (junctionReady)
                    prog.BindTexture2D("vanillaWaterDepth", waterVanillaDepthTexture,
                        LodTerrainSamplerLayout.VanillaWaterDepth);
            }
            finally { uniformsPart.Leave(); }

            float cullSq = LodFarDistance.CullDistanceSquared(FarViewDistanceCap);
            // A requested capture also records the old mask-only result in this exact
            // frame. Ordinary frames need one mesh traversal. Depth-min composition
            // makes the diagnostic traversal observational: it cannot change the result.
            // Majority draws elsewhere and resolves afterwards, so there it would not be.
            if (junctionReady && waterCaptureDirectory != null && !majority)
            {
                DrawWaterDepthMeshes(cullSq);
                CaptureWaterImage("02-mask-only-liquid-depth", EnumFrameBuffer.LiquidDepth, depth: true);
                WaterDepthDraws = 0;
            }
            prog.Uniform("waterJunctionDepth", junctionReady ? 1 : 0);
            LodHitchMarks.Scope drawPart = LodHitchMarks.EnterCapturePart(
                HitchWaterDepthBetween, HitchWaterDepthDraw);
            try { DrawWaterDepthMeshes(cullSq); }
            finally { drawPart.Leave(); }
            prog.Stop();
            LodHitchMarks.Scope postPart = LodHitchMarks.EnterCapturePart(
                HitchWaterDepthBetween, HitchWaterDepthPost);
            try
            {
                if (majority) ResolveWaterDepthMajority(target);
                CaptureWaterImage("02a-unrepaired-liquid-depth", EnumFrameBuffer.LiquidDepth, depth: true);
                RepairWaterDepth(target);
            }
            finally { postPart.Leave(); }
            if (!RequiredWaterDepthPrerequisitesAvailable(out string completionFailure))
                throw new InvalidOperationException(completionFailure);
            waterDepthCompletedThisFrame = true;
        }
        catch (Exception e)
        {
            waterDepthFailed = true;
            WaterDepthSkipReason = "depth draw failed";
            ReportRequiredWaterFailure("cached water-depth draw failed: " + e.Message);
        }
        finally
        {
            if (timeDepth) gpuTelemetry.EndWaterDepth();
            if (ShaderProgramBase.CurrentShaderProgram == waterDepthProg) waterDepthProg.Stop();
            prog = previous;
            indirectPassActive = previousBuilding;
            culledThisFrame = previousCulled;
            verticalCulledThisFrame = previousVerticalCulled;
            GL.ActiveTexture((TextureUnit)((int)TextureUnit.Texture0 + LodTerrainSamplerLayout.VanillaWaterDepth));
            GL.BindTexture(TextureTarget.Texture2D, previousJunctionTexture);
            pipeline.Restore();
            if (!LodGlStateGuard.TryRestore(stateApi, state, out string restoreFailure))
            {
                waterDepthFailed = true;
                waterDepthCompletedThisFrame = false;
                ReportRequiredWaterFailure("water-depth state restore failed: " + restoreFailure);
            }
            beforeStageTicks += Stopwatch.GetTimestamp() - started;
        }
    }

    void DrawWaterDepthMeshes(float cullSq)
    {
        Span<WaterDrawEntry> entries = EnsureWaterDrawEntries();
        bool needSurface = !waterDepthLeanUniformsOk;
        bool uploadNoise = needSurface || waterDepthNeedsNoiseOrigin;
        bool uploadSize = needSurface || waterDepthNeedsSectionSize;
        bool uploadEdges = needSurface || waterDepthNeedsOpenEdges;
        for (int i = 0; i < entries.Length; i++)
        {
            ref WaterDrawEntry entry = ref entries[i];
            if (!TrySetupWaterEntry(ref entry, cullSq,
                needSurfaceUniforms: needSurface,
                uploadNoiseOrigin: uploadNoise,
                uploadSectionSize: uploadSize,
                uploadOpenEdges: uploadEdges))
            {
                continue;
            }
            capi.Render.RenderMesh(entry.Mesh);
            WaterDepthDraws++;
        }
    }
}
