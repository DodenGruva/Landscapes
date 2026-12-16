using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    internal const double WaterOitOrder = 0.38;
    const int WaterOitStartupErrorChecks = 240;
    BeforeStageRenderer? waterOitRenderer;
    IShaderProgram? waterOitProg;
    IShaderProgram? waterOitIndirectProg;
    bool waterOitShaderOk;
    bool waterOitFailed;
    bool waterOitIndirectShaderOk;
    bool waterOitIndirectFailed;
    bool previousWaterOit;
    int waterOitErrorChecksLeft = WaterOitStartupErrorChecks;
    bool waterOitReportedPendingError;
    readonly LodOpenGlStateApi waterOitStateApi = new();
    readonly int[] waterOitTextures = new int[LodTerrainSamplerLayout.Bindings.Length];
    int waterVanillaRevealageTexture;
    int waterVanillaRevealageFramebuffer;
    int waterVanillaRevealageWidth;
    int waterVanillaRevealageHeight;
    int waterVanillaRevealageFormat;
    int waterVanillaRevealageSourceTex;
    FrameBufferRef? waterVanillaRevealageTarget;
    bool waterJunctionSurfaceFailed;
    // Revealage before the game's chunks draw (SnapshotRevealageBeforeChunks).
    internal const double RevealageBeforeChunksOrder = 0.365;
    BeforeStageRenderer? revealageBeforeRenderer;
    int revealageBeforeTexture, revealageBeforeFramebuffer;
    int revealageBeforeWidth, revealageBeforeHeight, revealageBeforeFormat, revealageBeforeSourceTex;
    FrameBufferRef? revealageBeforeTarget;
    long revealageBeforeFrame = -1;
    bool revealageBeforeFailed;

    const string HitchWaterOitBetween = "vh:water:other";
    const string HitchWaterOitSnapshot = "vh:water:snapshot";
    const string HitchWaterOitUniforms = "vh:water:uniforms";
    const string HitchWaterOitDraw = "vh:water:draw";

    public bool WaterOitEnabled { get; set; } = true;
    public string WaterPipelineStatus { get; private set; } = "not prepared";
    public string WaterOitSkipReason { get; private set; } = "not selected";
    public string WaterJunctionSurfaceStatus { get; private set; } = "not run";
    public int WaterOitDraws { get; private set; }

    void LoadWaterOitShader()
    {
        waterOitProg = capi.Shader.NewShaderProgram();
        waterOitProg.AssetDomain = "dodenslandscapes";
        waterOitProg.VertexShader = capi.Shader.NewShader(EnumShaderType.VertexShader);
        waterOitProg.FragmentShader = capi.Shader.NewShader(EnumShaderType.FragmentShader);
        RegisterShader("lodwateroit", waterOitProg);
        waterOitShaderOk = waterOitProg.Compile();
        if (waterOitShaderOk) LodTerrainSamplerLayout.Configure(waterOitProg);
        waterOitFailed = false;
        waterOitIndirectFailed = false;
        waterJunctionSurfaceFailed = false;
        revealageBeforeFailed = false;
        waterOitErrorChecksLeft = WaterOitStartupErrorChecks;
        if (waterOitShaderOk)
            capi.Logger.Detail(
                "[Landscapes] dedicated water OIT shader ready; fallback disabled.");
        else
            capi.Logger.Error(
                "[Landscapes] dedicated water OIT shader failed to compile; an OIT "
                + "request will suppress cached water instead of selecting opaque rendering.");

        waterOitIndirectProg = capi.Shader.NewShaderProgram();
        waterOitIndirectProg.AssetDomain = "dodenslandscapes";
        waterOitIndirectProg.VertexShader = capi.Shader.NewShader(EnumShaderType.VertexShader);
        waterOitIndirectProg.FragmentShader = capi.Shader.NewShader(EnumShaderType.FragmentShader);
        RegisterShader("lodwateroitindirect", waterOitIndirectProg);
        waterOitIndirectShaderOk = waterOitIndirectProg.Compile();
        if (waterOitIndirectShaderOk)
        {
            LodTerrainSamplerLayout.Configure(waterOitIndirectProg);
            waterOitIndirectShaderOk = InspectWaterOitIndirectActiveUniforms(waterOitIndirectProg);
        }
        if (waterOitIndirectShaderOk)
            capi.Logger.Detail(
                "[Landscapes] indirect dedicated water OIT shader ready.");
        else
            capi.Logger.Error(
                "[Landscapes] indirect dedicated water OIT shader failed to compile or validate; "
                + "indirect water will fail visibly (.dlwater indirect off uses per-section draws).");
    }

    void PrepareWaterSurfaceStage()
    {
        var buffers = capi.Render.FrameBuffers;
        var target = buffers != null && buffers.Count > (int)EnumFrameBuffer.Transparent
            ? buffers[(int)EnumFrameBuffer.Transparent] : null;
        bool transparent = capi.World is ClientMain client && client.doTransparentRenderPass;
        waterIndirectThisFrame = WaterIndirectEnabled && WaterOitEnabled;
        IShaderProgram? activeOitProg = waterIndirectThisFrame ? waterOitIndirectProg : waterOitProg;
        bool oitShaderReady = waterIndirectThisFrame
            ? waterOitIndirectShaderOk && !waterOitIndirectFailed
                && waterMirror != null && waterIndirectDrawer is { Ready: true }
                && waterIndirectBuilder != null
            : waterOitShaderOk && !waterOitFailed;
        bool available = oitShaderReady && activeOitProg != null
            && !activeOitProg.LoadError && target != null && !target.Disposed
            && target.FboId != 0 && target.Width > 0 && target.Height > 0;
        bool depthReady = RequiredWaterDepthPrerequisitesAvailable(out string depthFailure);
        waterPipelineFailedThisFrame = WaterOitEnabled
            && (!transparent || !available || !depthReady);
        waterFrame.Prepare(frameCounter, currentWorldEpoch(),
            WaterOitEnabled, transparent, available && depthReady);
        WaterIndirectStatus = !WaterOitEnabled ? "inactive (opaque pipeline)"
            : !WaterIndirectEnabled ? "off (A/B)"
            : waterPipelineFailedThisFrame ? "FAILED"
            : "active";
        WaterPipelineStatus = waterFrame.UseOit ? (waterIndirectThisFrame ? "oit (indirect)" : "oit")
            : !WaterOitEnabled ? "opaque (requested)"
            : !depthReady ? "FAILED: " + depthFailure
            : !transparent ? "FAILED: engine transparency is disabled"
            : waterIndirectThisFrame ? "FAILED: indirect OIT is unavailable"
            : "FAILED: dedicated OIT is unavailable";
        if (waterPipelineFailedThisFrame)
            ReportRequiredWaterFailure(!depthReady ? depthFailure
                : !transparent ? "engine transparency is disabled while OIT is requested"
                : waterIndirectThisFrame ? "the indirect OIT shader/arena/drawer is unavailable"
                : "the dedicated OIT shader/framebuffer is unavailable");
        if (previousWaterOit != waterFrame.UseOit)
        {
            gpuTelemetry.ResetWaterInterval();
            previousWaterOit = waterFrame.UseOit;
            capi.Logger.Detail("[Landscapes] water pipeline: {0}; surface timing interval restarted.", WaterPipelineStatus);
        }
        if (waterFrame.UseOit) WaterOitSkipReason = "awaiting OIT";
        WaterJunctionSurfaceStatus = waterFrame.UseOit ? "awaiting OIT" : "opaque pipeline";
    }

    void DrawWaterOit(float dt)
    {
        if (!waterFrame.TryClaimOit(frameCounter, currentWorldEpoch())) return;
        bool useIndirect = waterIndirectThisFrame;
        IShaderProgram? activeProg = useIndirect ? waterOitIndirectProg : waterOitProg;
        long started = Stopwatch.GetTimestamp();
        try
        {
            if (useIndirect && waterDepthTransientMissingThisFrame)
            {
                // Depth already logged the exact missing-section cause via ReportRequiredWaterFailure;
                // set the skip reason and return without alternating the deduplicated failure message.
                WaterOitSkipReason = "indirect depth missing section";
                return;
            }
            if (!RequiredWaterDepthCompleted(out string depthFailure))
                throw new InvalidOperationException(depthFailure);
            var target = capi.Render.FrameBuffers[(int)EnumFrameBuffer.Transparent];
            if (activeProg == null || activeProg.LoadError || target.Disposed
                || GL.GetInteger(GetPName.DrawFramebufferBinding) != target.FboId)
                throw new InvalidOperationException("OIT framebuffer/program changed after preparation");
            if (ShaderProgramBase.CurrentShaderProgram != null)
                throw new InvalidOperationException("another shader is still active at water OIT");
            if (!GL.IsEnabled(EnableCap.Blend) || !GL.IsEnabled(EnableCap.DepthTest))
                throw new InvalidOperationException("engine OIT blend/depth state unavailable");
            float approvedView = ApprovedViewDistance();
            double waveReachCutoff = ActiveWaterWaveReachCutoff(approvedView);
            PreparedWaterIndirect? preparedIndirect = useIndirect
                ? PrepareWaterOitIndirectMeshes(renderCullDistanceSquared, waveReachCutoff)
                : null;
            if (preparedIndirect is { Outcome: WaterIndirectSubmitOutcome.Failed } failedPrepared)
                throw new InvalidOperationException(failedPrepared.FailureReason ?? "indirect water OIT draw failed");
            bool waterIndirectChecking = useIndirect
                && preparedIndirect is { Outcome: WaterIndirectSubmitOutcome.Submitted }
                && waterIndirectDrawer!.WillCheckErrors(waterIndirectBuilder!, withCull: false, twoPass: false);
            if (waterOitErrorChecksLeft > 0 || waterIndirectChecking)
                DrainPendingGlErrors("before water OIT", ref waterOitReportedPendingError);

            CaptureWaterOitRevealage("05a-vanilla-oit-revealage", target);

            var stateApi = waterOitStateApi;
            var state = LodGlStateGuard.Capture(stateApi, LodGlStateMask.Program | LodGlStateMask.VertexArray);
            bool cull = GL.IsEnabled(EnableCap.CullFace);
            bool depthWrite = GL.GetBoolean(GetPName.DepthWritemask);
            int activeTexture = GL.GetInteger(GetPName.ActiveTexture);
            int savedTextures = 0;
            IShaderProgram? previous = prog;
            bool previousIndirect = indirectPassActive;
            bool waterTimingStarted = false;
            try
            {
                bool junctionReady;
                bool surfaceJunctionReady;
                LodHitchMarks.Scope snapshotPart = LodHitchMarks.EnterCapturePart(
                    HitchWaterOitBetween, HitchWaterOitSnapshot);
                try
                {
                    for (int i = 0; i < waterOitTextures.Length; i++)
                    {
                        GL.ActiveTexture((TextureUnit)((int)TextureUnit.Texture0 + LodTerrainSamplerLayout.Bindings[i].Unit));
                        waterOitTextures[i] = GL.GetInteger(GetPName.TextureBinding2D);
                        savedTextures++;
                    }
                    gpuTelemetry.BeginWater();
                    waterTimingStarted = true;

                    junctionReady = waterJunctionSnapshotReady
                        && WaterJunctionDepth && waterVanillaDepthTexture != 0;
                    if (!junctionReady)
                        WaterJunctionSurfaceStatus = WaterJunctionDepth
                            ? "depth unavailable" : "off";
                    surfaceJunctionReady = junctionReady
                        && TrySnapshotVanillaOitRevealage(target);
                }
                finally { snapshotPart.Leave(); }

                // Preserve the engine's indexed blend functions and draw buffers.
                // No ordinary GlToggleBlend call here: it replaces those functions.
                GL.Disable(EnableCap.CullFace);
                GL.DepthMask(false);
                prog = activeProg;
                indirectPassActive = false;
                LodHitchMarks.Scope uniformsPart = LodHitchMarks.EnterCapturePart(
                    HitchWaterOitBetween, HitchWaterOitUniforms);
                try
                {
                    prog.Use();
                    // This pass draws after the game's cloud map (OIT 0.3 before our 0.38), so the map
                    // is this frame's: read its placement again, now that the game has moved it.
                    cloudShadow = Render.FarCloudShadows.Read(capi, camPos);
                    cloudShadowReadsCurrentMap = true;
                    ApplyFrameUniforms(prog, approvedView);
                    RebindOwnSamplers(prog);
                    prog.Uniform("waterJunctionDepth", junctionReady ? 1 : 0);
                    prog.Uniform("waterJunctionSurface", surfaceJunctionReady ? 1 : 0);
                    if (junctionReady)
                        prog.BindTexture2D("vanillaWaterDepth", waterVanillaDepthTexture,
                            LodTerrainSamplerLayout.VanillaWaterDepth);
                    if (surfaceJunctionReady)
                        prog.BindTexture2D("vanillaOitRevealage", waterVanillaRevealageTexture,
                            LodTerrainSamplerLayout.VanillaOitRevealage);
                    bool revealageBeforeReady = surfaceJunctionReady && revealageBeforeFrame == frameCounter
                        && revealageBeforeWidth == waterVanillaRevealageWidth
                        && revealageBeforeHeight == waterVanillaRevealageHeight;
                    prog.Uniform("vanillaOitRevealageBeforeReady", revealageBeforeReady ? 1 : 0);
                    if (revealageBeforeReady)
                        prog.BindTexture2D("vanillaOitRevealageBefore", revealageBeforeTexture,
                            LodTerrainSamplerLayout.VanillaOitRevealageBefore);
                    // The same depth texture and the same write-protected read as vanilla's liquid
                    // shader: this framebuffer shares it, and GL.DepthMask(false) above stands.
                    prog.BindTexture2D("vhShoreDepth", capi.Render.FrameBuffers[(int)EnumFrameBuffer.Primary].DepthTextureId,
                        LodTerrainSamplerLayout.ShoreDepth);
                    prog.Uniform("vhZNear", capi.Render.ShaderUniforms.ZNear);
                    prog.Uniform("vhZFar", capi.Render.ShaderUniforms.ZFar);
                }
                finally { uniformsPart.Leave(); }

                bool transientMissing = false;
                string? transientReason = null;
                LodHitchMarks.Scope drawPart = LodHitchMarks.EnterCapturePart(
                    HitchWaterOitBetween, HitchWaterOitDraw);
                try
                {
                    if (useIndirect)
                    {
                        var outcome = DrawWaterOitIndirectMeshes(renderCullDistanceSquared, waveReachCutoff, out string? reason, preparedIndirect);
                        if (outcome == WaterIndirectSubmitOutcome.TransientMissing)
                        {
                            transientMissing = true;
                            transientReason = reason;
                        }
                        else if (outcome == WaterIndirectSubmitOutcome.Failed)
                        {
                            throw new InvalidOperationException(reason ?? "indirect water OIT draw failed");
                        }
                    }
                    else
                    {
                        Span<WaterDrawEntry> entries = EnsureWaterDrawEntries();
                        for (int i = 0; i < entries.Length; i++)
                        {
                            ref WaterDrawEntry entry = ref entries[i];
                            if (!TrySetupWaterEntry(ref entry, renderCullDistanceSquared, waveReachCutoff,
                                needSurfaceUniforms: true, uploadNoiseOrigin: true,
                                uploadSectionSize: true, uploadOpenEdges: true))
                            {
                                continue;
                            }
                            SubmitWaterMesh(entry.Key, entry.Mesh);
                            WaterOitDraws++;
                        }
                    }
                }
                finally { drawPart.Leave(); }
                if (transientMissing)
                {
                    gpuTelemetry.EndWater();
                    waterTimingStarted = false;
                    WaterOitSkipReason = transientReason ?? "indirect water section unavailable";
                    ReportRequiredWaterFailure(WaterOitSkipReason);
                    return;
                }
                if (waterOitErrorChecksLeft > 0)
                {
                    ErrorCode drawError = GL.GetError();
                    if (drawError != ErrorCode.NoError)
                        throw new InvalidOperationException("water OIT GL error: " + drawError);
                    waterOitErrorChecksLeft--;
                }
                gpuTelemetry.EndWater();
                waterTimingStarted = false;
                CaptureWaterOitRevealage("05b-combined-oit-revealage", target);
                WaterOitSkipReason = "none";
                ClearRequiredWaterFailure();
            }
            finally
            {
                if (waterTimingStarted) gpuTelemetry.EndWater();
                if (ShaderProgramBase.CurrentShaderProgram == activeProg) activeProg.Stop();
                prog = previous;
                indirectPassActive = previousIndirect;
                GL.DepthMask(depthWrite);
                if (cull) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
                for (int i = 0; i < savedTextures; i++)
                {
                    GL.ActiveTexture((TextureUnit)((int)TextureUnit.Texture0 + LodTerrainSamplerLayout.Bindings[i].Unit));
                    GL.BindTexture(TextureTarget.Texture2D, waterOitTextures[i]);
                }
                GL.ActiveTexture((TextureUnit)activeTexture);
                if (!LodGlStateGuard.TryRestore(stateApi, state, out string failure))
                    throw new InvalidOperationException("water OIT state restore: " + failure);
            }
        }
        catch (Exception e)
        {
            if (useIndirect) waterOitIndirectFailed = true;
            else waterOitFailed = true;
            WaterOitSkipReason = e.Message;
            ReportRequiredWaterFailure("dedicated OIT draw failed: " + e.Message);
        }
        finally { beforeStageTicks += Stopwatch.GetTimestamp() - started; }
    }

    PreparedWaterIndirect PrepareWaterOitIndirectMeshes(float cullSq, double waveReachCutoff)
    {
        if (waterMirror == null || waterIndirectBuilder == null || waterIndirectDrawer == null)
        {
            return new PreparedWaterIndirect(
                WaterIndirectSubmitOutcome.Failed, 0, 0, 0,
                "indirect water arena/builder/drawer is unavailable");
        }

        Span<WaterDrawEntry> entries = EnsureWaterDrawEntries();
        var provider = new RendererWaterEntryProvider(this);
        return PrepareWaterIndirectCommands(
            entries,
            waterMirror,
            waterIndirectBuilder,
            waterIndirectDrawer,
            camPos.X, camPos.Y, camPos.Z, worldHeight,
            cullSq,
            waveReachCutoff,
            needSurfaceDetails: true,
            ref culledThisFrame,
            ref verticalCulledThisFrame,
            ref provider);
    }

    WaterIndirectSubmitOutcome DrawWaterOitIndirectMeshes(
        float cullSq, double waveReachCutoff, out string? failureReason, PreparedWaterIndirect? prepared = null)
    {
        if (waterMirror == null || waterIndirectBuilder == null || waterIndirectDrawer == null)
        {
            failureReason = "indirect water arena/builder/drawer is unavailable";
            return WaterIndirectSubmitOutcome.Failed;
        }

        PreparedWaterIndirect ready = prepared ?? PrepareWaterOitIndirectMeshes(cullSq, waveReachCutoff);
        WaterIndirectSubmitOutcome outcome = SubmitPreparedWaterIndirect(
            waterIndirectBuilder,
            waterIndirectDrawer,
            ready,
            out WaterIndirectSubmitStats stats,
            out failureReason);

        if (outcome == WaterIndirectSubmitOutcome.Empty)
        {
            WaterIndirectOitBatches = 0;
            WaterIndirectOitCommands = 0;
        }
        else if (outcome == WaterIndirectSubmitOutcome.Submitted)
        {
            WaterOitDraws += stats.Sections;
            WaterDrawCalls += stats.Batches;
            WaterDrawVertices += stats.Vertices;
            WaterDrawIndices += stats.Indices;
            WaterIndirectOitBatches = stats.Batches;
            WaterIndirectOitCommands = stats.Commands;
            // Join telemetry: OIT water is a real submission too.
            LoadingTelemetry.NoteFirstDraw(Environment.TickCount64, stats.Batches);
        }

        return outcome;
    }

    /// <summary>
    /// Copy vanilla's full-resolution ordinary revealage after its liquid draw. The live
    /// texture is attached to the framebuffer this method returns to, so the cached shader
    /// must never sample it directly. A failed optional copy retains the quarter-resolution
    /// depth junction and leaves ordinary ownership unchanged.
    /// </summary>
    bool TrySnapshotVanillaOitRevealage(FrameBufferRef target)
    {
        if (waterJunctionSurfaceFailed)
        {
            WaterJunctionSurfaceStatus = "unavailable";
            throw new InvalidOperationException(
                "required full-resolution water junction surface snapshot is unavailable");
        }

        try
        {
            SnapshotVanillaOitRevealage(target);
            WaterJunctionSurfaceStatus = "active";
            return true;
        }
        catch (Exception e)
        {
            waterJunctionSurfaceFailed = true;
            WaterJunctionSurfaceStatus = "unavailable";
            throw new InvalidOperationException(
                "required full-resolution water junction surface snapshot failed", e);
        }
    }

    void SnapshotVanillaOitRevealage(FrameBufferRef target) =>
        CopyOitRevealage(target, ref waterVanillaRevealageTexture, ref waterVanillaRevealageFramebuffer,
            ref waterVanillaRevealageWidth, ref waterVanillaRevealageHeight,
            ref waterVanillaRevealageFormat, ref waterVanillaRevealageSourceTex,
            ref waterVanillaRevealageTarget);

    /// <summary>
    /// Copies the transparency target's revealage (attachment 1) into an owned texture of the same
    /// size and format, allocating it on first use or after a resize.
    /// </summary>
    void CopyOitRevealage(FrameBufferRef target, ref int texture, ref int framebuffer,
        ref int width, ref int height, ref int storedFormat, ref int sourceTexture,
        ref FrameBufferRef? sourceTarget)
    {
        if (target.ColorTextureIds == null || target.ColorTextureIds.Length < 2
            || target.ColorTextureIds[1] == 0)
        {
            throw new InvalidOperationException("OIT revealage attachment is unavailable");
        }

        int targetColorTex = target.ColorTextureIds[1];
        bool needsStorageCheck = texture == 0 || width != target.Width
            || height != target.Height || sourceTexture != targetColorTex
            || !ReferenceEquals(target, sourceTarget);
        bool checkErrors = waterOitErrorChecksLeft > 0 || needsStorageCheck;
        if (checkErrors)
            DrainPendingGlErrors("before OIT revealage snapshot", ref waterOitReportedPendingError);

        int previousReadFramebuffer = GL.GetInteger(GetPName.ReadFramebufferBinding);
        int previousDrawFramebuffer = GL.GetInteger(GetPName.DrawFramebufferBinding);
        int previousReadBuffer = GL.GetInteger(GetPName.ReadBuffer);
        int activeTexture = 0;
        int previousTexture = 0;
        if (needsStorageCheck)
        {
            activeTexture = GL.GetInteger(GetPName.ActiveTexture);
            GL.ActiveTexture(TextureUnit.Texture0);
            previousTexture = GL.GetInteger(GetPName.TextureBinding2D);
        }
        try
        {
            if (needsStorageCheck)
            {
                GL.BindTexture(TextureTarget.Texture2D, targetColorTex);
                GL.GetTexLevelParameter(TextureTarget.Texture2D, 0,
                    GetTextureParameter.TextureInternalFormat, out int format);
                if (texture == 0 || width != target.Width || height != target.Height || storedFormat != format)
                {
                    DisposeRevealageCopy(ref texture, ref framebuffer, ref width, ref height,
                        ref storedFormat, ref sourceTexture, ref sourceTarget);
                    texture = GL.GenTexture();
                    framebuffer = GL.GenFramebuffer();
                    AllocateWaterOitRevealageSnapshot(target, format, texture, framebuffer);
                    width = target.Width;
                    height = target.Height;
                    storedFormat = format;
                    waterOitErrorChecksLeft = WaterOitStartupErrorChecks;
                }
                sourceTexture = targetColorTex;
                sourceTarget = target;
            }

            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, target.FboId);
            GL.ReadBuffer(ReadBufferMode.ColorAttachment1);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, framebuffer);
            GL.BlitFramebuffer(0, 0, target.Width, target.Height,
                0, 0, target.Width, target.Height,
                ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
            if (checkErrors)
            {
                ErrorCode copied = GL.GetError();
                if (copied != ErrorCode.NoError)
                    throw new InvalidOperationException("OIT revealage snapshot copy failed: " + copied);
            }
        }
        finally
        {
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, previousReadFramebuffer);
            GL.ReadBuffer((ReadBufferMode)previousReadBuffer);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, previousDrawFramebuffer);
            if (needsStorageCheck)
            {
                GL.ActiveTexture(TextureUnit.Texture0);
                GL.BindTexture(TextureTarget.Texture2D, previousTexture);
                GL.ActiveTexture((TextureUnit)activeTexture);
            }
        }
    }

    static void AllocateWaterOitRevealageSnapshot(FrameBufferRef target, int format, int texture, int framebuffer)
    {
        GL.BindTexture(TextureTarget.Texture2D, texture);
        GL.TexImage2D(TextureTarget.Texture2D, 0, (PixelInternalFormat)format,
            target.Width, target.Height, 0, PixelFormat.Red, PixelType.Float, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, framebuffer);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, texture, 0);
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
        if (GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer)
            != FramebufferErrorCode.FramebufferComplete)
        {
            throw new InvalidOperationException("OIT revealage snapshot framebuffer incomplete");
        }
    }

    static void DisposeRevealageCopy(ref int texture, ref int framebuffer, ref int width,
        ref int height, ref int format, ref int sourceTexture, ref FrameBufferRef? sourceTarget)
    {
        if (framebuffer != 0) GL.DeleteFramebuffer(framebuffer);
        if (texture != 0) GL.DeleteTexture(texture);
        framebuffer = texture = 0;
        width = height = format = sourceTexture = 0;
        sourceTarget = null;
    }

    void DisposeWaterOitCoverageResources()
    {
        DisposeRevealageCopy(ref waterVanillaRevealageTexture, ref waterVanillaRevealageFramebuffer,
            ref waterVanillaRevealageWidth, ref waterVanillaRevealageHeight,
            ref waterVanillaRevealageFormat, ref waterVanillaRevealageSourceTex,
            ref waterVanillaRevealageTarget);
        DisposeRevealageCopy(ref revealageBeforeTexture, ref revealageBeforeFramebuffer,
            ref revealageBeforeWidth, ref revealageBeforeHeight,
            ref revealageBeforeFormat, ref revealageBeforeSourceTex,
            ref revealageBeforeTarget);
        revealageBeforeFrame = -1;
    }

    /// <summary>
    /// OIT, after the game's clouds (0.3, where the ordered weather draws too) and before its chunks
    /// (0.37). Clouds, rain, snow and hail all lower the transparency target's revealage, and the
    /// junction test read that as proof of vanilla water: under rain cached water vanished a chunk at
    /// a time at the handoff, and through thin cloud it streaked (owner, 2026-11-20). Dividing the
    /// copy at 0.38 by this one leaves only what the game's chunks added. A failed copy leaves the
    /// shader on the undivided value, as before.
    /// </summary>
    void SnapshotRevealageBeforeChunks(float dt)
    {
        if (!waterFrame.UseOit || !WaterJunctionDepth || waterJunctionSurfaceFailed || revealageBeforeFailed) return;
        try
        {
            var buffers = capi.Render.FrameBuffers;
            if (buffers == null || buffers.Count <= (int)EnumFrameBuffer.Transparent) return;
            var target = buffers[(int)EnumFrameBuffer.Transparent];
            if (target == null || target.Disposed || GL.GetInteger(GetPName.DrawFramebufferBinding) != target.FboId)
                return;
            CopyOitRevealage(target, ref revealageBeforeTexture, ref revealageBeforeFramebuffer,
                ref revealageBeforeWidth, ref revealageBeforeHeight,
                ref revealageBeforeFormat, ref revealageBeforeSourceTex,
                ref revealageBeforeTarget);
            revealageBeforeFrame = frameCounter;
        }
        catch (Exception e)
        {
            revealageBeforeFailed = true;
            capi.Logger.Warning("[Landscapes] the revealage copy before vanilla chunks failed; "
                + "clouds and weather can hide cached water at the handoff again: {0}", e.Message);
        }
    }

    void EndWaterFrameTiming()
    {
        if (!frameTimingOpen) return;
        frameTimeline.End(beforeStageStart, beforeStageStart + beforeStageTicks);
        frameTimingOpen = false;
    }

    void FinishWaterFrame(float dt)
    {
        if (waterFrame.UseOit && WaterOitSkipReason == "awaiting OIT")
        {
            if (waterIndirectThisFrame) waterOitIndirectFailed = true;
            else waterOitFailed = true;
            WaterOitSkipReason = "OIT callback missing";
            ReportRequiredWaterFailure("the dedicated OIT callback did not run");
        }
        EndWaterFrameTiming();
        FinishWaterCapture(dt);
        InvalidateWaterFrame();
    }

    public string DescribeWaterIndirectSummary()
    {
        string indirectInfo = waterMirror != null
            ? $"indirect {WaterIndirectStatus} (depth {WaterIndirectDepthBatches}b/{WaterIndirectDepthCommands}c, "
                + $"OIT {WaterIndirectOitBatches}b/{WaterIndirectOitCommands}c, "
                + $"{waterMirror.LiveBytes / (1024.0 * 1024.0):0.00}/{waterMirror.CommittedBytes / (1024.0 * 1024.0):0.00} MiB in "
                + $"{waterMirror.VertexArena.PageCount}+{waterMirror.IndexArena.PageCount} pages)"
            : $"indirect {WaterIndirectStatus} (no mirror)";
        return $"{WaterPipelineStatus}; {indirectInfo}; "
            + $"oceanity {OceanityLookups} lookups ({OceanityHits} hits, {OceanitySkippedOutOfReach} out-of-reach, "
            + $"{OceanityNoRegionMisses} no-region, {OceanityEmptyMapMisses} empty-map, "
            + $"{OceanityCooldownSuppressed} cooldown, {OceanityExceptions} errors)";
    }

    public string DescribeWaterPipeline()
    {
        gpuTelemetry.RequestTiming();
        string depthUniforms = waterIndirectThisFrame
            ? $"indirect:{WaterDepthIndirectUniformPath}"
            : WaterDepthUniformPath;
        return $"{DescribeWaterIndirectSummary()}; OIT draws {WaterOitDraws}, skip {WaterOitSkipReason}; "
            + $"depth uniforms {depthUniforms}; candidates {WaterCandidatesWalked}; "
            + $"junction depth {WaterJunctionStatus}, surface fill {WaterJunctionSurfaceStatus}; "
            + $"GPU surface p95 {gpuTelemetry.WaterCost.P95Us:0} us ({gpuTelemetry.WaterCost.Calls} samples), "
            + $"depth+repair p95 {gpuTelemetry.WaterDepthCost.P95Us:0} us ({gpuTelemetry.WaterDepthCost.Calls} samples); "
            + $"timing {gpuTelemetry.DescribeTiming()}";
    }
}
