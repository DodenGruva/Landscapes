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
    IShaderProgram? waterDepthIndirectProg;
    bool waterDepthShaderOk;
    bool waterDepthFailed;
    bool waterDepthIndirectShaderOk;
    bool waterDepthIndirectFailed;
    bool waterDepthReportedPendingError;
    bool waterDepthTransientMissingThisFrame;
    bool waterDepthCompletedThisFrame;
    bool beforeStageRan;
    readonly LodWaterFrameState waterFrame = new();
    bool preparedFrameReady => waterFrame.IsPrepared(frameCounter, currentWorldEpoch());
    bool frameTimingOpen;
    long beforeStageStart;
    long beforeStageTicks;
    public bool WaterIndirectEnabled { get; set; } = true;
    bool waterIndirectThisFrame;
    public string WaterIndirectStatus { get; private set; } = "not prepared";
    public int WaterIndirectDepthBatches { get; private set; }
    public int WaterIndirectDepthCommands { get; private set; }
    public int WaterIndirectOitBatches { get; private set; }
    public int WaterIndirectOitCommands { get; private set; }
    public int WaterDepthDraws { get; private set; }
    public string WaterDepthSkipReason { get; private set; } = "not run";
    public string WaterDepthUniformPath { get; private set; } = "not loaded";
    public string WaterDepthIndirectUniformPath { get; private set; } = "not loaded";
    public long WaterCandidatesWalked => waterDrawCache.CandidatesWalked;
    bool waterDepthLeanUniformsOk;
    bool waterDepthNeedsNoiseOrigin;
    bool waterDepthNeedsSectionSize;
    bool waterDepthNeedsOpenEdges;
    bool waterDepthIndirectLeanUniformsOk;
    readonly LodOpenGlStateApi waterDepthStateApi = new();
    readonly int[] waterDepthViewport = new int[4];
    readonly bool[] waterDepthColorMask = new bool[4];
    readonly Vec2f waterDepthTexelScale = new();
    readonly Vec2f waterResolveBlockSize = new();

    internal readonly record struct WaterCaptureSnapshot(
        string DepthUniformPath,
        string IndirectStatus,
        int IndirectDepthBatches,
        int IndirectDepthCommands,
        int IndirectOitBatches,
        int IndirectOitCommands,
        long IndirectMirrorLiveBytes,
        long IndirectMirrorCommittedBytes,
        int IndirectMirrorPages,
        long CandidatesWalked,
        long OceanitySkippedOutOfReach,
        long OceanityLookups,
        long OceanityHits,
        long OceanityMisses,
        long OceanityNoRegionMisses,
        long OceanityEmptyMapMisses,
        long OceanityCooldownSuppressed,
        long OceanityExceptions);

    internal WaterCaptureSnapshot CaptureWaterDiagnostics() => new(
        waterIndirectThisFrame ? WaterDepthIndirectUniformPath : WaterDepthUniformPath,
        WaterIndirectStatus,
        WaterIndirectDepthBatches,
        WaterIndirectDepthCommands,
        WaterIndirectOitBatches,
        WaterIndirectOitCommands,
        waterMirror?.LiveBytes ?? 0,
        waterMirror?.CommittedBytes ?? 0,
        (waterMirror?.VertexArena.PageCount ?? 0) + (waterMirror?.IndexArena.PageCount ?? 0),
        WaterCandidatesWalked,
        OceanitySkippedOutOfReach,
        OceanityLookups,
        OceanityHits,
        OceanityMisses,
        OceanityNoRegionMisses,
        OceanityEmptyMapMisses,
        OceanityCooldownSuppressed,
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
        public bool StandInResolved;
        public int StandInQuarters;
        public bool OceanityResolved;
        public float Oceanity;
        public bool SurfaceDetailsResolved;
        public byte OpenEdges;
        public float LightTile;
    }

    internal static readonly HashSet<string> WaterPerDrawUniforms = new(StringComparer.Ordinal)
    {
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

    static readonly HashSet<string> WaterDepthIndirectLeanWrittenUniforms = new(StringComparer.Ordinal)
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
    };

    static readonly HashSet<string> WaterDepthLeanWrittenUniforms = new(
        WaterDepthIndirectLeanWrittenUniforms.Concat(WaterPerDrawUniforms),
        StringComparer.Ordinal);

    internal static bool EvaluateWaterDepthIndirectActiveUniforms(
        IEnumerable<string> activeUniformNames,
        out bool leanOk,
        out string? forbiddenPerDrawUniform,
        out string? uncoveredUniform)
    {
        leanOk = true;
        forbiddenPerDrawUniform = null;
        uncoveredUniform = null;
        foreach (string name in activeUniformNames)
        {
            if (string.IsNullOrEmpty(name)) continue;
            if (WaterPerDrawUniforms.Contains(name))
            {
                leanOk = false;
                forbiddenPerDrawUniform = name;
                return false;
            }
            if (leanOk
                && !WaterDepthIndirectLeanWrittenUniforms.Contains(name)
                && !WaterDepthEngineUseUniforms.Contains(name))
            {
                leanOk = false;
                uncoveredUniform = name;
            }
        }
        return true;
    }

    internal static bool EvaluateWaterOitIndirectActiveUniforms(
        IEnumerable<string> activeUniformNames,
        out string? forbiddenPerDrawUniform)
    {
        forbiddenPerDrawUniform = null;
        foreach (string name in activeUniformNames)
        {
            if (string.IsNullOrEmpty(name)) continue;
            if (WaterPerDrawUniforms.Contains(name))
            {
                forbiddenPerDrawUniform = name;
                return false;
            }
        }
        return true;
    }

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
        void NoteOceanitySkippedOutOfReach();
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

        /// <summary>
        /// Exact conservative horizontal wave-reach cutoff for oceanity lookup gating.
        /// When active shader uniforms prove zero horizontal warp in engine vertexwarp.vsh,
        /// waveFade is guaranteed 0 beyond viewDistance + waveReach (plus 1 block for float
        /// rounding). Under any active horizontal warp effect, returns PositiveInfinity so
        /// oceanity resolves normally without duplicating engine noise bounds.
        /// </summary>
        public static double ComputeWaveReachCutoff(
            float viewDistance,
            int seamStripBlocks,
            float waveReachBlocks,
            float glitchWaviness,
            float globalWarpIntensity,
            int perceptionEffectId,
            float perceptionEffectIntensity)
        {
            if (seamStripBlocks <= 0 || waveReachBlocks <= 0f) return 0.0;
            if (glitchWaviness > 0.1f
                || globalWarpIntensity > 0f
                || (perceptionEffectId == 2 && perceptionEffectIntensity > 0f))
            {
                return double.PositiveInfinity;
            }
            return Math.Max(0.0, viewDistance) + waveReachBlocks + 1.0;
        }

        public static bool SectionWithinWaveReach(
            double originX, double originZ, int footprint,
            double camX, double camZ, double waveReachCutoff)
        {
            if (waveReachCutoff <= 0.0) return false;
            if (double.IsPositiveInfinity(waveReachCutoff)) return true;
            double dx = Math.Max(0.0, Math.Max(originX - camX, camX - (originX + footprint)));
            double dz = Math.Max(0.0, Math.Max(originZ - camZ, camZ - (originZ + footprint)));
            return dx * dx + dz * dz < waveReachCutoff * waveReachCutoff;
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
            out double relZ,
            double waveReachCutoff = double.PositiveInfinity)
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

            if (!entry.StandInResolved)
            {
                entry.StandInQuarters = provider.ResolveStandInQuarters(entry.Key);
                entry.StandInResolved = true;
            }

            if (!entry.OceanityResolved)
            {
                if (SectionWithinWaveReach(entry.OriginX, entry.OriginZ, entry.Footprint,
                    camX, camZ, waveReachCutoff))
                {
                    entry.Oceanity = provider.ResolveOceanity(entry.Key, entry.OriginX, entry.OriginZ, entry.Footprint);
                    entry.OceanityResolved = true;
                }
                else
                {
                    entry.Oceanity = 0f;
                    provider.NoteOceanitySkippedOutOfReach();
                }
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

        public void NoteOceanitySkippedOutOfReach() => renderer.OceanitySkippedOutOfReach++;

        public int ResolveStandInQuarters(long key) =>
            renderer.StandInQuartersFor(key);

        public byte ResolveOpenEdges(long key) =>
            renderer.ComputeOpenEdges(key);

        public float ResolveLightTile(long key) =>
            renderer.blockLightTiles.TileNumber(key);
    }

    double ActiveWaterWaveReachCutoff(float viewDistance)
    {
        DefaultShaderUniforms uniforms = capi.Render.ShaderUniforms;
        return LodWaterDrawCache.ComputeWaveReachCutoff(
            viewDistance,
            WaterSeamStripBlocks,
            WaterWaveReachBlocks,
            uniforms.GlitchWaviness,
            uniforms.GlobalWorldWarp,
            uniforms.PerceptionEffectId,
            uniforms.PerceptionEffectIntensity);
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

    byte ComputeOpenEdges(long key) => CachedOpenEdges(key);

    bool TrySetupWaterEntry(
        ref WaterDrawEntry entry,
        float cullDistSq,
        double waveReachCutoff,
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
            out double relZ,
            waveReachCutoff))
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

    bool TryReadActiveUniforms(IShaderProgram program, out List<string>? activeNames, out string failureReason)
    {
        activeNames = null;
        failureReason = "";
        if (program is not ShaderProgramBase native || native.ProgramId <= 0)
        {
            failureReason = "non-native shader program";
            return false;
        }

        try
        {
            DrainGlErrorsBounded();
            GL.GetProgram(native.ProgramId, GetProgramParameterName.ActiveUniforms, out int activeCount);
            if (GL.GetError() != ErrorCode.NoError || activeCount < 0)
            {
                failureReason = "GL active-uniform query failed";
                return false;
            }

            var names = new List<string>(activeCount);
            for (int i = 0; i < activeCount; i++)
            {
                string name = GL.GetActiveUniform(native.ProgramId, i, out _, out _);
                if (!string.IsNullOrEmpty(name)) names.Add(name);
            }
            if (GL.GetError() != ErrorCode.NoError)
            {
                failureReason = "GL uniform enumeration failed";
                return false;
            }

            activeNames = names;
            return true;
        }
        catch (Exception e)
        {
            failureReason = e.Message;
            return false;
        }
    }

    void InspectWaterDepthActiveUniforms(IShaderProgram program)
    {
        waterDepthLeanUniformsOk = false;
        waterDepthNeedsNoiseOrigin = true;
        waterDepthNeedsSectionSize = true;
        waterDepthNeedsOpenEdges = true;
        WaterDepthUniformPath = "full (fallback: uninspected)";

        if (!TryReadActiveUniforms(program, out List<string>? activeNames, out string readFailure))
        {
            WaterDepthUniformPath = "full (fallback: " + readFailure + ")";
            capi.Logger.Warning(
                "[Landscapes] water-depth lean uniforms disabled ({0}); using full frame uniforms.",
                readFailure);
            return;
        }

        if (EvaluateWaterDepthActiveUniforms(
            activeNames!,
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

    bool InspectWaterDepthIndirectActiveUniforms(IShaderProgram program)
    {
        waterDepthIndirectLeanUniformsOk = false;
        WaterDepthIndirectUniformPath = "uninspected";

        if (!TryReadActiveUniforms(program, out List<string>? activeNames, out string readFailure))
        {
            WaterDepthIndirectUniformPath = "REJECTED (" + readFailure + ")";
            capi.Logger.Error(
                "[Landscapes] indirect water-depth shader rejected ({0}); active-uniform verification is required.",
                readFailure);
            return false;
        }

        if (!EvaluateWaterDepthIndirectActiveUniforms(
            activeNames!,
            out bool leanOk,
            out string? forbiddenPerDraw,
            out string? uncovered))
        {
            WaterDepthIndirectUniformPath = "REJECTED (forbidden per-draw uniform " + forbiddenPerDraw + ")";
            capi.Logger.Error(
                "[Landscapes] indirect water-depth shader rejected: per-draw uniform '{0}' remained active.",
                forbiddenPerDraw);
            return false;
        }

        waterDepthIndirectLeanUniformsOk = leanOk;
        WaterDepthIndirectUniformPath = leanOk
            ? "lean"
            : "full (fallback: uncovered " + uncovered + ")";
        if (!leanOk)
        {
            capi.Logger.Warning(
                "[Landscapes] indirect water-depth lean uniforms disabled (uncovered active uniform '{0}'); using full frame uniforms.",
                uncovered);
        }
        return true;
    }

    bool InspectWaterOitIndirectActiveUniforms(IShaderProgram program)
    {
        if (!TryReadActiveUniforms(program, out List<string>? activeNames, out string readFailure))
        {
            capi.Logger.Error(
                "[Landscapes] indirect water OIT shader rejected ({0}); active-uniform verification is required.",
                readFailure);
            return false;
        }

        if (!EvaluateWaterOitIndirectActiveUniforms(activeNames!, out string? forbiddenPerDraw))
        {
            capi.Logger.Error(
                "[Landscapes] indirect water OIT shader rejected: per-draw uniform '{0}' remained active.",
                forbiddenPerDraw);
            return false;
        }

        return true;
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
        prepareStageRenderer = new BeforeStageRenderer(RunBeforePrepareStage, PrepareBeforeOrder, "prepare");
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

    bool preparingFromBeforeStage;

    void RunBeforePrepareStage(float dt)
    {
        preparingFromBeforeStage = true;
        try { PrepareBeforeFrame(dt); }
        finally { preparingFromBeforeStage = false; }
    }

    void PrepareBeforeFrame(float dt)
    {
        EnsureShadersLoaded();
        EndWaterFrameTiming();
        beforeStageStart = frameTimeline.Begin();
        frameTimingOpen = true;
        beforeStageTicks = 0;
        beforeStageRan = true;
        waterIndirectThisFrame = false;
        waterDepthTransientMissingThisFrame = false;
        WaterIndirectDepthBatches = 0;
        WaterIndirectDepthCommands = 0;
        WaterIndirectOitBatches = 0;
        WaterIndirectOitCommands = 0;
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
        waterDepthIndirectFailed = false;
        waterJunctionFailed = false;
        if (waterDepthShaderOk)
            capi.Logger.Detail("[Landscapes] cached water-depth shader ready.");
        else
            capi.Logger.Error(
                "[Landscapes] cached water-depth shader unavailable; when murk/coverage "
                + "is requested cached water will be suppressed instead of using vanilla-only depth.");

        waterDepthIndirectProg = capi.Shader.NewShaderProgram();
        waterDepthIndirectProg.AssetDomain = "dodenslandscapes";
        waterDepthIndirectProg.VertexShader = capi.Shader.NewShader(EnumShaderType.VertexShader);
        waterDepthIndirectProg.FragmentShader = capi.Shader.NewShader(EnumShaderType.FragmentShader);
        RegisterShader("lodwaterdepthindirect", waterDepthIndirectProg);
        waterDepthIndirectShaderOk = waterDepthIndirectProg.Compile();
        if (waterDepthIndirectShaderOk)
        {
            LodTerrainSamplerLayout.Configure(waterDepthIndirectProg);
            waterDepthIndirectShaderOk = InspectWaterDepthIndirectActiveUniforms(waterDepthIndirectProg);
        }
        else
        {
            waterDepthIndirectLeanUniformsOk = false;
            WaterDepthIndirectUniformPath = "shader unavailable";
        }
        if (waterDepthIndirectShaderOk)
            capi.Logger.Detail("[Landscapes] indirect cached water-depth shader ready.");
        else
            capi.Logger.Error(
                "[Landscapes] indirect cached water-depth shader unavailable; indirect water "
                + "will fail visibly until resolved (.dlwater indirect off uses per-section draws).");
    }

    void DrawWaterDepthBefore(float dt)
    {
        bool useIndirect = waterIndirectThisFrame;
        IShaderProgram? activeProg = useIndirect ? waterDepthIndirectProg : waterDepthProg;
        bool shaderReady = useIndirect
            ? waterDepthIndirectShaderOk && !waterDepthIndirectFailed
                && waterMirror != null && waterIndirectDrawer is { Ready: true }
                && waterIndirectBuilder != null
            : waterDepthShaderOk && !waterDepthFailed;

        if (!preparedFrameReady || !WaterGroundMurk || !WaterDepthCoverage
            || !WaterSurfaceVisible || !shaderReady
            || activeProg == null || activeProg.LoadError || waterMeshes.Count == 0)
        {
            WaterDepthSkipReason = !preparedFrameReady ? "frame not prepared"
                : !WaterGroundMurk ? "murk off" : !WaterDepthCoverage ? "coverage off"
                : !WaterSurfaceVisible ? "surface off" : waterMeshes.Count == 0 ? "no meshes"
                : useIndirect ? "indirect depth unavailable" : "depth shader unavailable";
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
        try
        {
            float approvedView = ApprovedViewDistance();
            double waveReachCutoff = ActiveWaterWaveReachCutoff(approvedView);
            float cullSq = LodFarDistance.CullDistanceSquared(FarViewDistanceCap);
            PreparedWaterIndirect? preparedIndirect = useIndirect
                ? PrepareWaterDepthIndirectMeshes(cullSq, waveReachCutoff)
                : null;
            if (preparedIndirect is { Outcome: WaterIndirectSubmitOutcome.Failed } failedPrepared)
                throw new InvalidOperationException(failedPrepared.FailureReason ?? "indirect water-depth draw failed");
            if (useIndirect
                && preparedIndirect is { Outcome: WaterIndirectSubmitOutcome.Submitted }
                && waterIndirectDrawer!.WillCheckErrors(waterIndirectBuilder!, withCull: false, twoPass: false))
                DrainPendingGlErrors("before water-depth pass", ref waterDepthReportedPendingError);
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
                prog = activeProg;
                indirectPassActive = false;
                LodHitchMarks.Scope uniformsPart = LodHitchMarks.EnterCapturePart(
                    HitchWaterDepthBetween, HitchWaterDepthUniforms);
                try
                {
                    prog.Use();
                    bool leanUniforms = useIndirect
                        ? waterDepthIndirectLeanUniformsOk
                        : waterDepthLeanUniformsOk;
                    if (leanUniforms) ApplyWaterDepthUniforms(prog, approvedView);
                    else ApplyFrameUniforms(prog, approvedView);
                    prog.Uniform("maskDebug", 0);
                    prog.Uniform("waterJunctionDepth", 0);
                    prog.Uniform("vhWaterDepthTexelScale", texelScale);
                    if (junctionReady)
                        prog.BindTexture2D("vanillaWaterDepth", waterVanillaDepthTexture,
                            LodTerrainSamplerLayout.VanillaWaterDepth);
                }
                finally { uniformsPart.Leave(); }

                bool transientMissing = false;
                string? transientReason = null;
                // A requested capture also records the old mask-only result in this exact
                // frame. Ordinary frames need one mesh traversal. Depth-min composition
                // makes the diagnostic traversal observational: it cannot change the result.
                // Majority draws elsewhere and resolves afterwards, so there it would not be.
                if (junctionReady && waterCaptureDirectory != null && !majority)
                {
                    if (useIndirect)
                    {
                        var captureOutcome = DrawWaterDepthIndirectMeshes(cullSq, waveReachCutoff, out string? reason, preparedIndirect);
                        if (captureOutcome == WaterIndirectSubmitOutcome.TransientMissing)
                        {
                            transientMissing = true;
                            transientReason = reason;
                        }
                        else if (captureOutcome == WaterIndirectSubmitOutcome.Failed)
                        {
                            throw new InvalidOperationException(reason ?? "indirect water-depth capture draw failed");
                        }
                    }
                    else
                    {
                        DrawWaterDepthMeshes(cullSq, waveReachCutoff);
                    }
                    if (!transientMissing)
                    {
                        CaptureWaterImage("02-mask-only-liquid-depth", EnumFrameBuffer.LiquidDepth, depth: true);
                        WaterDepthDraws = 0;
                    }
                }
                if (!transientMissing)
                {
                    prog.Uniform("waterJunctionDepth", junctionReady ? 1 : 0);
                    LodHitchMarks.Scope drawPart = LodHitchMarks.EnterCapturePart(
                        HitchWaterDepthBetween, HitchWaterDepthDraw);
                    try
                    {
                        if (useIndirect)
                        {
                            var outcome = DrawWaterDepthIndirectMeshes(cullSq, waveReachCutoff, out string? reason, preparedIndirect);
                            if (outcome == WaterIndirectSubmitOutcome.TransientMissing)
                            {
                                transientMissing = true;
                                transientReason = reason;
                            }
                            else if (outcome == WaterIndirectSubmitOutcome.Failed)
                            {
                                throw new InvalidOperationException(reason ?? "indirect water-depth draw failed");
                            }
                        }
                        else
                        {
                            DrawWaterDepthMeshes(cullSq, waveReachCutoff);
                        }
                    }
                    finally { drawPart.Leave(); }
                }
                prog.Stop();
                if (transientMissing)
                {
                    // Transient per-frame mirror gap (e.g., awaiting reclaim or backfill): fail visibly
                    // for THIS frame without latching waterDepthIndirectFailed, and tell OIT to skip
                    // this frame transiently too so neither stage latches a permanent session failure.
                    waterDepthTransientMissingThisFrame = true;
                    WaterDepthSkipReason = "indirect depth missing section";
                    ReportRequiredWaterFailure(transientReason ?? "indirect water section unavailable");
                    return;
                }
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
            finally
            {
                if (timeDepth) gpuTelemetry.EndWaterDepth();
                if (ShaderProgramBase.CurrentShaderProgram == activeProg) activeProg.Stop();
                prog = previous;
                indirectPassActive = previousBuilding;
                culledThisFrame = previousCulled;
                verticalCulledThisFrame = previousVerticalCulled;
                GL.ActiveTexture((TextureUnit)((int)TextureUnit.Texture0 + LodTerrainSamplerLayout.VanillaWaterDepth));
                GL.BindTexture(TextureTarget.Texture2D, previousJunctionTexture);
                pipeline.Restore();
                if (!LodGlStateGuard.TryRestore(stateApi, state, out string restoreFailure))
                {
                    if (useIndirect) waterDepthIndirectFailed = true;
                    else waterDepthFailed = true;
                    waterDepthCompletedThisFrame = false;
                    ReportRequiredWaterFailure("water-depth state restore failed: " + restoreFailure);
                }
            }
        }
        catch (Exception e)
        {
            if (useIndirect) waterDepthIndirectFailed = true;
            else waterDepthFailed = true;
            WaterDepthSkipReason = useIndirect ? "indirect depth draw failed" : "depth draw failed";
            ReportRequiredWaterFailure("cached water-depth draw failed: " + e.Message);
        }
        finally
        {
            beforeStageTicks += Stopwatch.GetTimestamp() - started;
        }
    }

    void DrawWaterDepthMeshes(float cullSq, double waveReachCutoff)
    {
        Span<WaterDrawEntry> entries = EnsureWaterDrawEntries();
        bool needSurface = !waterDepthLeanUniformsOk;
        bool uploadNoise = needSurface || waterDepthNeedsNoiseOrigin;
        bool uploadSize = needSurface || waterDepthNeedsSectionSize;
        bool uploadEdges = needSurface || waterDepthNeedsOpenEdges;
        for (int i = 0; i < entries.Length; i++)
        {
            ref WaterDrawEntry entry = ref entries[i];
            if (!TrySetupWaterEntry(ref entry, cullSq, waveReachCutoff,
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

    internal enum WaterIndirectSubmitOutcome
    {
        Submitted,
        Empty,
        TransientMissing,
        Failed,
    }

    internal readonly record struct WaterIndirectSubmitStats(
        int Batches,
        int Commands,
        int Sections,
        long Vertices,
        long Indices);

    internal readonly record struct PreparedWaterIndirect(
        WaterIndirectSubmitOutcome Outcome,
        int Sections,
        long Vertices,
        long Indices,
        string? FailureReason);

    /// <summary>
    /// Pure-CPU first half of indirect water submission: filters visible water sections, populates
    /// <paramref name="builder"/>, and finalizes exact command/record byte sizes before any GL state
    /// changes so pass-entry error-drain gates can check exact upload sizes without over-estimating.
    /// </summary>
    internal static PreparedWaterIndirect PrepareWaterIndirectCommands<TProvider>(
        Span<WaterDrawEntry> entries,
        LodGpuGeometryMirror mirror,
        LodGpuIndirectBuilder builder,
        LodGpuIndirectDrawer drawer,
        double camX,
        double camY,
        double camZ,
        double worldHeightBlocks,
        float cullDistSq,
        double waveReachCutoff,
        bool needSurfaceDetails,
        ref int culledCount,
        ref int verticalCulledCount,
        ref TProvider provider)
        where TProvider : struct, ILodWaterEntryProvider
    {
        if (!drawer.Ready)
        {
            return new PreparedWaterIndirect(
                WaterIndirectSubmitOutcome.Failed, 0, 0, 0,
                "indirect water drawer is unavailable: " + drawer.FailureReason);
        }

        builder.Begin();
        int added = 0;
        long vertices = 0;
        long indices = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            ref WaterDrawEntry entry = ref entries[i];
            if (!LodWaterDrawCache.TryPrepareEntry(
                ref entry,
                camX, camY, camZ, worldHeightBlocks,
                cullDistSq,
                ref culledCount,
                ref verticalCulledCount,
                needSurfaceDetails: needSurfaceDetails,
                ref provider,
                out double relX,
                out double relZ,
                waveReachCutoff))
            {
                continue;
            }

            if (!mirror.TryGet(entry.Key, out LodGpuGeometryMirror.MirroredSection section))
            {
                builder.AddMissing();
                return new PreparedWaterIndirect(
                    WaterIndirectSubmitOutcome.TransientMissing, 0, 0, 0,
                    $"water section {entry.Key} is missing from the indirect water arena");
            }

            var facts = new LodGpuSectionFacts(
                entry.Key,
                (float)relX, (float)-camY, (float)relZ,
                entry.Footprint,
                (float)entry.OriginX, (float)entry.OriginZ,
                entry.ColumnBlocks,
                entry.MaskOriginX,
                entry.MaskOriginZ,
                needSurfaceDetails ? entry.OpenEdges : (byte)0,
                StandInQuarters: entry.StandInQuarters,
                Oceanity: entry.Oceanity);

            if (!builder.Add(section, facts))
            {
                return new PreparedWaterIndirect(
                    WaterIndirectSubmitOutcome.TransientMissing, 0, 0, 0,
                    $"water section {entry.Key} was rejected by the indirect command builder");
            }

            added++;
            vertices += section.VertexCount;
            indices += section.IndexCount;
        }

        if (added == 0)
            return new PreparedWaterIndirect(WaterIndirectSubmitOutcome.Empty, 0, 0, 0, null);

        try
        {
            builder.End(mirror.VertexArena, mirror.IndexArena);
        }
        catch (Exception e)
        {
            return new PreparedWaterIndirect(
                WaterIndirectSubmitOutcome.Failed, 0, 0, 0,
                "indirect water command finalization failed: " + e.Message);
        }

        if (builder.CommandCount == 0)
            return new PreparedWaterIndirect(WaterIndirectSubmitOutcome.Empty, 0, 0, 0, null);

        return new PreparedWaterIndirect(WaterIndirectSubmitOutcome.Submitted, added, vertices, indices, null);
    }

    internal static WaterIndirectSubmitOutcome SubmitPreparedWaterIndirect(
        LodGpuIndirectBuilder builder,
        LodGpuIndirectDrawer drawer,
        in PreparedWaterIndirect prepared,
        out WaterIndirectSubmitStats stats,
        out string? failureReason)
    {
        stats = default;
        failureReason = prepared.FailureReason;
        if (prepared.Outcome != WaterIndirectSubmitOutcome.Submitted)
            return prepared.Outcome;

        if (!drawer.Ready)
        {
            failureReason = "indirect water drawer is unavailable: " + drawer.FailureReason;
            return WaterIndirectSubmitOutcome.Failed;
        }

        if (!drawer.Draw(builder))
        {
            failureReason = "indirect water draw failed: "
                + (string.IsNullOrEmpty(drawer.FailureReason) ? "drawer refused batch" : drawer.FailureReason);
            return WaterIndirectSubmitOutcome.Failed;
        }

        stats = new WaterIndirectSubmitStats(
            drawer.LastBatches, drawer.LastCommands, prepared.Sections, prepared.Vertices, prepared.Indices);
        return WaterIndirectSubmitOutcome.Submitted;
    }

    /// <summary>
    /// Shared CPU-ordered indirect submission routine used by both water depth and water OIT.
    /// Preflights every visible section before encoding or drawing, calls <see cref="LodGpuIndirectBuilder.End(LodGpuArena, LodGpuArena)"/>
    /// before checking <see cref="LodGpuIndirectBuilder.CommandCount"/>, distinguishes transient
    /// mirror gaps from persistent drawer faults, and returns <see cref="WaterIndirectSubmitOutcome.Empty"/>
    /// cleanly when no sections survive culling.
    /// </summary>
    internal static WaterIndirectSubmitOutcome SubmitWaterIndirect<TProvider>(
        Span<WaterDrawEntry> entries,
        LodGpuGeometryMirror mirror,
        LodGpuIndirectBuilder builder,
        LodGpuIndirectDrawer drawer,
        double camX,
        double camY,
        double camZ,
        double worldHeightBlocks,
        float cullDistSq,
        double waveReachCutoff,
        bool needSurfaceDetails,
        ref int culledCount,
        ref int verticalCulledCount,
        ref TProvider provider,
        out WaterIndirectSubmitStats stats,
        out string? failureReason)
        where TProvider : struct, ILodWaterEntryProvider
    {
        PreparedWaterIndirect prepared = PrepareWaterIndirectCommands(
            entries,
            mirror,
            builder,
            drawer,
            camX, camY, camZ, worldHeightBlocks,
            cullDistSq,
            waveReachCutoff,
            needSurfaceDetails,
            ref culledCount,
            ref verticalCulledCount,
            ref provider);
        return SubmitPreparedWaterIndirect(builder, drawer, prepared, out stats, out failureReason);
    }

    PreparedWaterIndirect PrepareWaterDepthIndirectMeshes(float cullSq, double waveReachCutoff)
    {
        if (waterMirror == null || waterIndirectBuilder == null || waterIndirectDrawer == null)
        {
            return new PreparedWaterIndirect(
                WaterIndirectSubmitOutcome.Failed, 0, 0, 0,
                "indirect water arena/builder/drawer is unavailable");
        }

        Span<WaterDrawEntry> entries = EnsureWaterDrawEntries();
        var provider = new RendererWaterEntryProvider(this);
        int depthCulled = 0;
        int depthVerticalCulled = 0;
        return PrepareWaterIndirectCommands(
            entries,
            waterMirror,
            waterIndirectBuilder,
            waterIndirectDrawer,
            camPos.X, camPos.Y, camPos.Z, worldHeight,
            cullSq,
            waveReachCutoff,
            needSurfaceDetails: !waterDepthIndirectLeanUniformsOk,
            ref depthCulled,
            ref depthVerticalCulled,
            ref provider);
    }

    WaterIndirectSubmitOutcome DrawWaterDepthIndirectMeshes(
        float cullSq, double waveReachCutoff, out string? failureReason, PreparedWaterIndirect? prepared = null)
    {
        if (waterMirror == null || waterIndirectBuilder == null || waterIndirectDrawer == null)
        {
            failureReason = "indirect water arena/builder/drawer is unavailable";
            return WaterIndirectSubmitOutcome.Failed;
        }

        PreparedWaterIndirect ready = prepared ?? PrepareWaterDepthIndirectMeshes(cullSq, waveReachCutoff);
        WaterIndirectSubmitOutcome outcome = SubmitPreparedWaterIndirect(
            waterIndirectBuilder,
            waterIndirectDrawer,
            ready,
            out WaterIndirectSubmitStats stats,
            out failureReason);

        if (outcome == WaterIndirectSubmitOutcome.Empty)
        {
            WaterIndirectDepthBatches = 0;
            WaterIndirectDepthCommands = 0;
        }
        else if (outcome == WaterIndirectSubmitOutcome.Submitted)
        {
            WaterDepthDraws += stats.Sections;
            WaterIndirectDepthBatches = stats.Batches;
            WaterIndirectDepthCommands = stats.Commands;
        }

        return outcome;
    }
}
