using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;

namespace VintageHorizons;

internal readonly record struct LodHzbBuildResult(
    bool Built,
    int Width,
    int Height,
    int Levels,
    string FailureReason)
{
    public static LodHzbBuildResult Failed(string reason) => new(false, 0, 0, 0, reason);
}

/// <summary>
/// Pure cache-reuse decision for <see cref="LodGpuDepthFacts"/>. Keyed on the concrete
/// primary framebuffer object identity (defeating OpenGL handle reuse after rebuilds),
/// active draw FBO and depth texture names, rendered frame size, and the live global
/// depth convention (function + clear value).
/// </summary>
internal static class LodGpuDepthCachePolicy
{
    public static bool CanReuse(
        bool probeEveryFrame,
        bool cacheValid,
        object? cachedPrimaryRef,
        object? currentPrimaryRef,
        bool primaryDisposed,
        int cachedDrawFbo,
        int activeDrawFbo,
        int primaryFboId,
        int cachedDepthTexture,
        int primaryDepthTexture,
        int cachedWidth,
        int cachedHeight,
        int frameWidth,
        int frameHeight,
        int cachedDepthFunc,
        int liveDepthFunc,
        double cachedClearDepth,
        double liveClearDepth) =>
        !probeEveryFrame
        && cacheValid
        && currentPrimaryRef != null
        && !primaryDisposed
        && ReferenceEquals(currentPrimaryRef, cachedPrimaryRef)
        && activeDrawFbo != 0
        && activeDrawFbo == cachedDrawFbo
        && primaryFboId == activeDrawFbo
        && primaryDepthTexture != 0
        && primaryDepthTexture == cachedDepthTexture
        && frameWidth == cachedWidth
        && frameHeight == cachedHeight
        && liveDepthFunc == cachedDepthFunc
        && liveClearDepth.Equals(cachedClearDepth);
}

/// <summary>
/// A private copy of the scene's depth, reduced into a pyramid whose every texel holds the
/// FARTHEST depth in the patch it stands for.
///
/// Phase 4 of the GPU plan. Nothing here decides anything: it copies, reduces, and times
/// itself. Classification comes next, and only after the pyramid has been shown to cost
/// less than the drawing it could remove.
///
/// Three things about it are load-bearing:
///
/// - It copies rather than sampling the live depth buffer. That buffer is still attached to
///   the framebuffer being drawn into, and reading a texture attached for writing is
///   undefined - it would work on one driver and produce garbage on another.
/// - It reduces with max, never the driver's own mipmap generation, which averages. An
///   averaged pyramid reports depths nearer than the samples under it, and a test against
///   that hides terrain that is actually visible.
/// - It refuses to run under a reversed-depth convention rather than flipping the operator,
///   because a wrong guess there inverts the entire test and the failure is invisible until
///   someone notices terrain missing.
///
/// Every GL object it owns belongs to the render thread, and every piece of state it
/// touches is put back before it returns, whether or not the build succeeded.
/// </summary>
internal sealed class LodGpuDepthPyramid : IDisposable
{
    const int DepthComponent16 = 0x81A5;
    const int DepthComponent24 = 0x81A6;
    const int DepthComponent32 = 0x81A7;
    const int DepthComponent32F = 0x8CAC;

    readonly ILodGlStateApi stateApi = new LodOpenGlStateApi();
    readonly ICoreClientAPI capi;
    readonly Func<IShaderProgram?> reduceProgram;

    int texture;
    int framebuffer;
    int vertexArray;
    int width;
    int height;
    internal const int StartupErrorChecks = 240;
    readonly int[] viewportScratch = new int[4];
    readonly bool[] colorMaskScratch = new bool[4];
    int levels;
    int internalFormat;
    int errorChecksLeft = StartupErrorChecks;
    int validatedSourceAttachment;
    int validatedSourceWidth;
    int validatedSourceHeight;
    bool framebufferValidated;
    bool reportedViewportMismatch;
    bool reportedPendingError;

    public int Width => width;
    public int Height => height;
    public int Levels => levels;
    public int TextureName => texture;
    public bool Allocated => texture != 0;

    /// <summary>Builds attempted, completed, and refused since the last interval reset.</summary>
    public long BuildsAttempted { get; private set; }
    public long BuildsCompleted { get; private set; }

    /// <summary>Frames that never asked, because the rendered frame had no area.</summary>
    public long BuildsSkipped { get; private set; }
    public long Reallocations { get; private set; }
    public string LastFailure { get; private set; } = "";

    public LodGpuDepthPyramid(ICoreClientAPI capi, Func<IShaderProgram?> reduceProgram)
    {
        this.capi = capi;
        this.reduceProgram = reduceProgram;
    }

    /// <summary>
    /// Forces the next build to re-query source texture format/dimensions and re-arms
    /// startup GL error checks. Called whenever the caller's depth-facts cache misses
    /// so GL handle reuse or in-place source changes can never bypass format validation.
    /// </summary>
    public void InvalidateSourceValidation()
    {
        validatedSourceAttachment = 0;
        validatedSourceWidth = 0;
        validatedSourceHeight = 0;
        errorChecksLeft = StartupErrorChecks;
    }

    /// <summary>
    /// Copies the current depth attachment and reduces it through every level.
    ///
    /// Returns a failure rather than throwing for anything the driver or the frame can
    /// legitimately present - a resized window mid-frame, a multisample target, a depth
    /// format nobody has validated. A failed build leaves no pyramid, and a caller with no
    /// pyramid must draw everything, which is the only safe direction.
    /// </summary>
    public LodHzbBuildResult Build(
        LodGpuDepthFacts depth,
        int frameWidth,
        int frameHeight)
    {
        // A minimised window can keep rendering frames with a zero-area frame. That is not
        // a failure to report or even an attempt to count - it is the game being in the
        // background - and counting it made two thirds of a real session's builds look
        // broken. Checked before anything else, including the attempt counter.
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            BuildsSkipped++;
            return LodHzbBuildResult.Failed("the rendered frame has no area");
        }

        bool checkErrors = errorChecksLeft > 0;
        if (!reportedViewportMismatch && checkErrors)
        {
            GL.GetInteger(GetPName.Viewport, viewportScratch);
            if (viewportScratch[0] != 0 || viewportScratch[1] != 0
                || viewportScratch[2] != frameWidth || viewportScratch[3] != frameHeight)
            {
                reportedViewportMismatch = true;
                capi.Logger.Notification(
                    "[Landscapes] depth pyramid uses rendered frame {0}x{1}; the GL "
                    + "viewport is {2},{3} {4}x{5} and is not used as the copy size.",
                    frameWidth, frameHeight,
                    viewportScratch[0], viewportScratch[1], viewportScratch[2], viewportScratch[3]);
            }
        }

        BuildsAttempted++;

        if (!depth.AttachmentPresent)
            return Fail("the active depth attachment was not observed");
        if (!depth.AttachmentType.Equals("Texture", StringComparison.OrdinalIgnoreCase))
            return Fail("the active depth attachment is not texture-backed");
        if (depth.Samples != 1)
            return Fail("multisample depth needs a resolve this phase has not validated");
        if (depth.Convention != LodGpuDepthConvention.Conventional)
        {
            // Deliberately not "flip to min and carry on". The whole pyramid is an
            // inequality, and under reversed depth every one of those inequalities points
            // the wrong way - which does not look wrong, it hides visible terrain.
            return Fail($"depth convention {depth.Convention} is not the conventional "
                + "near-zero/far-one this reduction assumes");
        }

        IShaderProgram? program = reduceProgram();
        if (program == null) return Fail("the hzbreduce shader is not available");

        LodGlStateSnapshot state = default;
        bool stateCaptured = false;
        LodHzbPipelineState pipeline = default;
        bool pipelineCaptured = false;

        try
        {
            if (checkErrors)
            {
                for (int i = 0; i < 8; i++)
                {
                    ErrorCode existing = GL.GetError();
                    if (existing == ErrorCode.NoError) break;
                    if (reportedPendingError) continue;
                    reportedPendingError = true;
                    capi.Logger.Warning(
                        "[Landscapes] a GL error ({0}) was already pending before depth pyramid build; "
                        + "cleared here rather than attributed to the pyramid.", existing);
                }
            }

            state = LodGlStateGuard.Capture(
                stateApi,
                LodGlStateMask.Framebuffers | LodGlStateMask.Texture2DUnit0
                    | LodGlStateMask.Program | LodGlStateMask.VertexArray);
            stateCaptured = true;

            pipeline = LodHzbPipelineState.Capture(viewportScratch, colorMaskScratch);
            pipelineCaptured = true;

            if (!TryEnsureStorage(depth, frameWidth, frameHeight, out string storageFailure))
                return Fail(storageFailure);

            // Re-read checkErrors in case TryEnsureStorage reallocated and re-armed checks.
            checkErrors = errorChecksLeft > 0;
            CopyLevelZero(depth);
            ReduceLevels(program);

            if (checkErrors)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError) return Fail("pyramid build raised " + error);
                errorChecksLeft--;
            }

            BuildsCompleted++;
            LastFailure = "";
            return new LodHzbBuildResult(true, width, height, levels, "");
        }
        catch (Exception e)
        {
            return Fail("pyramid build failed: " + e.Message);
        }
        finally
        {
            // Restored in the reverse order of the damage: pipeline switches first, then
            // the bindings the guard owns. A build that threw halfway through has left
            // both changed, so neither restore may be skipped on the failure path.
            if (pipelineCaptured)
            {
                try { pipeline.Restore(); }
                catch (Exception e) { LastFailure = "pipeline restore failed: " + e.Message; }
            }
            if (stateCaptured && !LodGlStateGuard.TryRestore(stateApi, state, out string restoreFailure))
            {
                LastFailure = "state restore failed: " + restoreFailure;
            }
        }
    }

    /// <summary>
    /// Allocates, or reallocates after a resize or a format change. The texture matches the
    /// source depth format exactly, because the copy is a framebuffer blit and a blit will
    /// not convert between depth formats.
    /// </summary>
    bool TryEnsureStorage(LodGpuDepthFacts depth, int frameWidth, int frameHeight, out string failure)
    {
        failure = "";

        if (texture != 0 && width == frameWidth && height == frameHeight
            && validatedSourceAttachment == depth.AttachmentName
            && validatedSourceWidth >= frameWidth
            && validatedSourceHeight >= frameHeight)
        {
            return true;
        }

        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, depth.AttachmentName);
        GL.GetTexLevelParameter(
            TextureTarget.Texture2D, 0, GetTextureParameter.TextureInternalFormat,
            out int sourceFormat);
        GL.GetTexLevelParameter(
            TextureTarget.Texture2D, 0, GetTextureParameter.TextureWidth, out int sourceWidth);
        GL.GetTexLevelParameter(
            TextureTarget.Texture2D, 0, GetTextureParameter.TextureHeight, out int sourceHeight);

        if (!IsSupportedDepthFormat(sourceFormat))
        {
            failure = $"depth internal format 0x{sourceFormat:X} is not validated";
            return false;
        }
        if (sourceWidth < frameWidth || sourceHeight < frameHeight)
        {
            failure = $"depth texture {sourceWidth}x{sourceHeight} does not contain the "
                + $"{frameWidth}x{frameHeight} rendered frame";
            return false;
        }

        if (texture != 0 && width == frameWidth && height == frameHeight
            && internalFormat == sourceFormat)
        {
            validatedSourceAttachment = depth.AttachmentName;
            validatedSourceWidth = sourceWidth;
            validatedSourceHeight = sourceHeight;
            return true;
        }

        ReleaseGpuObjects();

        width = frameWidth;
        height = frameHeight;
        internalFormat = sourceFormat;
        levels = LodHzbReference.LevelCount(width, height);

        texture = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, texture);
        GL.TexStorage2D(
            TextureTarget2d.Texture2D, levels, (SizedInternalFormat)internalFormat, width, height);

        // Nearest and clamped: every read is a texelFetch at an explicit level, so
        // filtering would only ever blend two texels that mean different things. The
        // compare mode is off because this is sampled as a value, never as a shadow test.
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureCompareMode, (int)TextureCompareMode.None);

        framebuffer = GL.GenFramebuffer();

        // Core profile refuses a draw with no vertex array bound, and the reduction has no
        // attributes at all - the full-screen triangle comes out of gl_VertexID. An empty
        // array object is exactly what that needs.
        vertexArray = GL.GenVertexArray();

        validatedSourceAttachment = depth.AttachmentName;
        validatedSourceWidth = sourceWidth;
        validatedSourceHeight = sourceHeight;
        framebufferValidated = false;
        errorChecksLeft = StartupErrorChecks;
        Reallocations++;
        return true;
    }

    /// <summary>Blits the live depth into level zero, the one level not produced by reduction.</summary>
    void CopyLevelZero(LodGpuDepthFacts depth)
    {
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, framebuffer);
        GL.FramebufferTexture2D(
            FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
            TextureTarget.Texture2D, texture, 0);
        // A fresh framebuffer object targets colour attachment zero, which a depth-only
        // attachment can never satisfy. Both have to be turned off before completeness
        // means anything.
        if (!framebufferValidated)
        {
            GL.DrawBuffer(DrawBufferMode.None);
            GL.ReadBuffer(ReadBufferMode.None);
            FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
            if (status != FramebufferErrorCode.FramebufferComplete)
                throw new InvalidOperationException("private depth framebuffer is incomplete: " + status);
            framebufferValidated = true;
        }

        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, depth.DrawFramebuffer);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, framebuffer);
        GL.BlitFramebuffer(
            0, 0, width, height,
            0, 0, width, height,
            ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);
    }

    /// <summary>
    /// Builds every level above zero, each from the one below it.
    ///
    /// Reading and writing the same texture object in one draw is only defined because the
    /// levels are disjoint and the base/max clamp makes that explicit to the driver: the
    /// sampler can see exactly one level, and it is never the level attached for writing.
    /// </summary>
    void ReduceLevels(IShaderProgram program)
    {
        // Use() and Stop() are a pair, and the finally below is not optional. The engine
        // keeps its OWN record of which shader program is in use, in static state that
        // LodGlStateGuard knows nothing about - the guard restores the raw GL binding and
        // leaves that record pointing at us. The next prog.Use() then throws "Already a
        // different shader (hzbreduce) in use!" and takes the client down with it, which
        // is exactly what happened on the first benchmark run of this code.
        program.Use();
        try
        {
        GL.BindVertexArray(vertexArray);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, texture);
        program.Uniform("sourceDepth", 0);

        // Depth writes are the output of this pass, so the test has to be on and has to
        // accept every fragment. Colour is off, blending is off, and nothing is culled or
        // scissored: a scissor left over from the engine would silently leave part of a
        // level holding whatever the last frame put there.
        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Always);
        GL.DepthMask(true);
        GL.Disable(EnableCap.CullFace);
        GL.Disable(EnableCap.Blend);
        GL.Disable(EnableCap.ScissorTest);
        GL.ColorMask(false, false, false, false);

        for (int level = 1; level < levels; level++)
        {
            (int sourceWidth, int sourceHeight) = LodHzbReference.LevelSize(width, height, level - 1);
            (int targetWidth, int targetHeight) = LodHzbReference.LevelSize(width, height, level);

            GL.BindTexture(TextureTarget.Texture2D, texture);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, level - 1);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, level - 1);

            GL.FramebufferTexture2D(
                FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
                TextureTarget.Texture2D, texture, level);

            GL.Viewport(0, 0, targetWidth, targetHeight);

            // Four scalars, never two Vec2i: the engine's vector overload reaches
            // glUniform2f and an integer uniform rejects it outright, leaving zero. G42.
            program.Uniform("sourceWidth", sourceWidth);
            program.Uniform("sourceHeight", sourceHeight);
            program.Uniform("targetWidth", targetWidth);
            program.Uniform("targetHeight", targetHeight);

            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        }

        }
        finally
        {
            // Put the clamp back so the texture is sampleable across its whole chain by
            // whatever reads it next. Left at the last level, every later fetch would
            // silently read a 1x1 image. In the finally because a throw halfway through
            // the loop leaves it clamped just as surely as a clean exit does.
            GL.BindTexture(TextureTarget.Texture2D, texture);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, 0);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, levels - 1);

            // Releases the engine's record of the shader in use. See the note at Use().
            program.Stop();
        }
    }

    public string Describe()
    {
        if (!Allocated) return "no pyramid allocated";
        string failure = LastFailure.Length > 0 ? $" | last failure: {LastFailure}" : "";
        string minimised = BuildsSkipped > 0
            ? $", {BuildsSkipped} frames skipped with no rendered area" : "";
        return $"{width}x{height}, {levels} levels, format 0x{internalFormat:X} | "
            + $"{BuildsCompleted}/{BuildsAttempted} builds completed, "
            + $"{Reallocations} (re)allocations{minimised}{failure}";
    }

    public void ResetInterval()
    {
        BuildsAttempted = 0;
        BuildsCompleted = 0;
        BuildsSkipped = 0;
        Reallocations = 0;
    }

    LodHzbBuildResult Fail(string reason)
    {
        LastFailure = reason;
        return LodHzbBuildResult.Failed(reason);
    }

    static bool IsSupportedDepthFormat(int format) =>
        format is DepthComponent16 or DepthComponent24 or DepthComponent32 or DepthComponent32F;

    void ReleaseGpuObjects()
    {
        try { if (framebuffer != 0) GL.DeleteFramebuffer(framebuffer); }
        catch { /* teardown must continue over an object the driver already released */ }
        try { if (vertexArray != 0) GL.DeleteVertexArray(vertexArray); }
        catch { /* as above */ }
        try { if (texture != 0) GL.DeleteTexture(texture); }
        catch { /* as above */ }
        framebuffer = 0;
        vertexArray = 0;
        texture = 0;
        width = 0;
        height = 0;
        levels = 0;
        internalFormat = 0;
        validatedSourceAttachment = 0;
        validatedSourceWidth = 0;
        validatedSourceHeight = 0;
        framebufferValidated = false;
    }

    public void Dispose() => ReleaseGpuObjects();
}

/// <summary>
/// The fixed-function switches the reduction pass has to change, captured exactly and put
/// back exactly. The shared <see cref="LodGlStateGuard"/> covers bindings; this covers the
/// pipeline, which nothing else in the mod has needed to disturb before.
/// </summary>
internal readonly record struct LodHzbPipelineState(
    bool DepthTest,
    int DepthFunc,
    bool DepthMask,
    bool CullFace,
    bool Blend,
    bool ScissorTest,
    int ViewportX,
    int ViewportY,
    int ViewportWidth,
    int ViewportHeight,
    bool ColorMaskR,
    bool ColorMaskG,
    bool ColorMaskB,
    bool ColorMaskA)
{
    public static LodHzbPipelineState Capture() =>
        Capture(new int[4], new bool[4]);

    public static LodHzbPipelineState Capture(int[] viewport, bool[] colorMask)
    {
        GL.GetInteger(GetPName.Viewport, viewport);
        GL.GetBoolean(GetPName.ColorWritemask, colorMask);

        return new LodHzbPipelineState(
            GL.IsEnabled(EnableCap.DepthTest),
            GL.GetInteger(GetPName.DepthFunc),
            GL.GetBoolean(GetPName.DepthWritemask),
            GL.IsEnabled(EnableCap.CullFace),
            GL.IsEnabled(EnableCap.Blend),
            GL.IsEnabled(EnableCap.ScissorTest),
            viewport[0], viewport[1], viewport[2], viewport[3],
            colorMask[0], colorMask[1], colorMask[2], colorMask[3]);
    }

    public void Restore()
    {
        if (DepthTest) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
        GL.DepthFunc((DepthFunction)DepthFunc);
        GL.DepthMask(DepthMask);
        if (CullFace) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
        if (Blend) GL.Enable(EnableCap.Blend); else GL.Disable(EnableCap.Blend);
        if (ScissorTest) GL.Enable(EnableCap.ScissorTest); else GL.Disable(EnableCap.ScissorTest);
        GL.Viewport(ViewportX, ViewportY, ViewportWidth, ViewportHeight);
        GL.ColorMask(ColorMaskR, ColorMaskG, ColorMaskB, ColorMaskA);
    }
}
