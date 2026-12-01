using System.Diagnostics;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// Pre-baked 1-tap Horizon Mountain Shadow Map (0.5.3-dev.59, refined dev.60).
/// Sweeps the bare-earth coarse 8-block terrain peak field (1024x1024 wrapping ring, 8192x8192
/// blocks) into a matching 1024x1024 R16 shadow-ceiling texture (8-block cells, 2560-block reach)
/// whenever the sun shifts, the camera travels 256 blocks, or terrain uploads finish -- 0 ms on
/// steady frames, replacing the per-pixel multi-step coarse raymarch loop in both cached LOD
/// terrain and patched vanilla world shaders with a single bilinear lookup.
/// </summary>
public partial class LodTerrainRenderer
{
    internal const int HorizonShadowMapResolution = 1024;
    const double HorizonShadowRecentreBlocks = 256.0;
    const long HorizonShadowDirtyIntervalMs = 500;

    IShaderProgram? horizonShadowProg;
    int horizonShadowFramebuffer, horizonShadowTexture;
    bool horizonShadowShaderOk, horizonShadowFailed, horizonShadowValid;
    bool horizonShadowUse3d;
    readonly Vec3f horizonShadowSun = new();
    readonly Vec3f horizonShadowTempSun = new();
    double horizonShadowCamX, horizonShadowCamZ;
    long horizonShadowHeightGen = -1;
    long horizonShadowLastBuildMs;
    bool horizonShadowDeferred;

    /// <summary>True when the 1-tap horizon mountain shadow map holds valid ceilings for this frame.</summary>
    internal bool HorizonShadowMapReady => horizonShadowValid && !horizonShadowFailed
        && horizonShadowTexture != 0 && TerrainShadowsDrawable;

    internal long HorizonShadowMapBuilds { get; private set; }

    /// <summary>
    /// Bounded 1-frame stagger so the 2048x2048 3D shadow map rebuild and the 1024x1024 horizon
    /// shadow raymarch refresh never stack on the same frame during flight. Initial builds,
    /// 3D-map mode transitions, and consecutive-frame refreshes are never deferred.
    /// </summary>
    internal static bool ShouldDeferHorizonShadowRefresh(
        bool lodShadowRebuilt, bool horizonValid, bool modeChanged,
        bool alreadyDeferred, out bool nextDeferred)
    {
        if (lodShadowRebuilt && horizonValid && !modeChanged && !alreadyDeferred)
        {
            nextDeferred = true;
            return true;
        }
        nextDeferred = false;
        return false;
    }

    void LoadHorizonShadowMapShader()
    {
        (horizonShadowProg as IDisposable)?.Dispose();
        horizonShadowProg = NewTaaProgram("lodhorizonshadow");
        horizonShadowShaderOk = horizonShadowProg.Compile();
        horizonShadowFailed = false;
        horizonShadowValid = false;
        if (!horizonShadowShaderOk)
            capi.Logger.Warning("[Landscapes] horizon mountain shadow shader did not compile; falling back to direct coarse raymarch.");
    }

    void DisposeHorizonShadowMap()
    {
        (horizonShadowProg as IDisposable)?.Dispose();
        horizonShadowProg = null;
        if (horizonShadowFramebuffer != 0) GL.DeleteFramebuffer(horizonShadowFramebuffer);
        if (horizonShadowTexture != 0) GL.DeleteTexture(horizonShadowTexture);
        horizonShadowFramebuffer = horizonShadowTexture = 0;
        horizonShadowValid = false;
    }

    /// <summary>
    /// Runs once per frame in PrepareFrame right after UpdateLodShadowMap(). Rebuilds the 1024x1024
    /// R16 horizon ceiling map only on sun movement, camera travel past 256 blocks, 3D-map mode
    /// changes, or throttled coarse height uploads; 0 ms on steady frames.
    /// </summary>
    void UpdateHorizonShadowMap(bool deferRefresh = false)
    {
        if (horizonShadowFailed || !horizonShadowShaderOk
            || horizonShadowProg is not { LoadError: false, Disposed: false }
            || !TerrainShadowsDrawable)
        {
            horizonShadowValid = false;
            horizonShadowDeferred = false;
            return;
        }

        horizonShadowTempSun.Set(capi.World.Calendar.SunPositionNormalized);
        float sunFlat = MathF.Sqrt(horizonShadowTempSun.X * horizonShadowTempSun.X
            + horizonShadowTempSun.Z * horizonShadowTempSun.Z);
        if (horizonShadowTempSun.Y <= 0.003f || sunFlat <= 0.001f)
        {
            horizonShadowValid = false;
            horizonShadowDeferred = false;
            return;
        }

        bool use3d = LodShadowMapReady;
        long nowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
        if (horizonShadowValid)
        {
            float sunDot = horizonShadowTempSun.X * horizonShadowSun.X
                + horizonShadowTempSun.Y * horizonShadowSun.Y
                + horizonShadowTempSun.Z * horizonShadowSun.Z;
            bool sunMoved = sunDot < LodShadowMapMath.SunDotThreshold;
            bool camMoved = Math.Abs(camPos.X - horizonShadowCamX) > HorizonShadowRecentreBlocks
                || Math.Abs(camPos.Z - horizonShadowCamZ) > HorizonShadowRecentreBlocks;
            bool modeChanged = use3d != horizonShadowUse3d;
            bool heightsDirty = shadowHeights.UploadGeneration != horizonShadowHeightGen
                && (nowMs - horizonShadowLastBuildMs) >= HorizonShadowDirtyIntervalMs;
            if (!sunMoved && !camMoved && !modeChanged && !heightsDirty)
            {
                horizonShadowDeferred = false;
                return;
            }
            if (ShouldDeferHorizonShadowRefresh(deferRefresh, horizonShadowValid, modeChanged,
                    horizonShadowDeferred, out bool nextDeferred))
            {
                horizonShadowDeferred = nextDeferred;
                return;
            }
        }

        horizonShadowDeferred = false;
        RenderHorizonShadowMapPass(horizonShadowTempSun, sunFlat, use3d, nowMs);
    }

    void RenderHorizonShadowMapPass(Vec3f sun, float sunFlat, bool use3d, long nowMs)
    {
        LodGlStateSnapshot saved = LodGlStateGuard.Capture(rainStateApi,
            LodGlStateMask.Program | LodGlStateMask.VertexArray
            | LodGlStateMask.Texture2DUnit0 | LodGlStateMask.Framebuffers);
        IShaderProgram? incoming = ShaderProgramBase.CurrentShaderProgram;
        GL.GetInteger(GetPName.Viewport, rainViewport);
        GL.GetBoolean(GetPName.ColorWritemask, rainColorMask);
        bool blend = GL.IsEnabled(IndexedEnableCap.Blend, 0);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        bool depth = GL.IsEnabled(EnableCap.DepthTest);
        bool cull = GL.IsEnabled(EnableCap.CullFace);

        Exception? failure = null;
        try
        {
            incoming?.Stop();
            EnsureHorizonShadowTarget();
            if (rainVao == 0) rainVao = GL.GenVertexArray();

            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, horizonShadowFramebuffer);
            GL.BindVertexArray(rainVao);
            GL.Viewport(0, 0, HorizonShadowMapResolution, HorizonShadowMapResolution);
            GL.ColorMask(0, true, true, true, true);
            if (blend) GL.Disable(IndexedEnableCap.Blend, 0);
            if (scissor) GL.Disable(EnableCap.ScissorTest);
            if (depth) GL.Disable(EnableCap.DepthTest);
            if (cull) GL.Disable(EnableCap.CullFace);

            IShaderProgram shader = horizonShadowProg!;
            shader.Use();
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindSampler(0, 0);
            shader.BindTexture2D("vhHeightField", shadowHeights.TextureId, 0);
            LodShadowHeightField.Shape coarse = LodShadowHeightField.Coarse;
            shader.Uniform("vhSunDir", sun.X / sunFlat, sun.Z / sunFlat);
            shader.Uniform("vhSunRise", sun.Y / sunFlat);
            shader.Uniform("vhWrapUv",
                (float)(RainWrap(camPos.X, coarse.SpanBlocks) / coarse.SpanBlocks),
                (float)(RainWrap(camPos.Z, coarse.SpanBlocks) / coarse.SpanBlocks));
            shader.Uniform("vhSpanBlocks", (float)coarse.SpanBlocks);
            shader.Uniform("vhReachBlocks", coarse.ReachBlocks);
            shader.Uniform("vhUse3dMap", use3d ? 1 : 0);

            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            shader.Stop();

            if (HorizonShadowMapBuilds == 0)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError)
                    throw new InvalidOperationException("horizon mountain shadow map GL error: " + error);
            }

            horizonShadowSun.Set(sun.X, sun.Y, sun.Z);
            horizonShadowCamX = camPos.X;
            horizonShadowCamZ = camPos.Z;
            horizonShadowUse3d = use3d;
            horizonShadowHeightGen = shadowHeights.UploadGeneration;
            horizonShadowLastBuildMs = nowMs;
            horizonShadowValid = true;
            HorizonShadowMapBuilds++;
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            if (ShaderProgramBase.CurrentShaderProgram == horizonShadowProg) horizonShadowProg!.Stop();
            if (cull) GL.Enable(EnableCap.CullFace);
            if (depth) GL.Enable(EnableCap.DepthTest);
            if (scissor) GL.Enable(EnableCap.ScissorTest);
            if (blend) GL.Enable(IndexedEnableCap.Blend, 0);
            GL.ColorMask(0, rainColorMask[0], rainColorMask[1], rainColorMask[2], rainColorMask[3]);
            GL.Viewport(rainViewport[0], rainViewport[1], rainViewport[2], rainViewport[3]);
            if (!LodGlStateGuard.TryRestore(rainStateApi, saved, out string restoreFailure))
                failure ??= new InvalidOperationException("state restore after horizon mountain shadow map failed: " + restoreFailure);
            if (incoming != null && ShaderProgramBase.CurrentShaderProgram != incoming)
                incoming.Use();
        }

        if (failure == null) return;
        horizonShadowFailed = true;
        horizonShadowValid = false;
        capi.Logger.Warning("[Landscapes] horizon mountain shadow map disabled for this session (falling back to coarse raymarch): {0}",
            failure.Message);
    }

    void EnsureHorizonShadowTarget()
    {
        if (horizonShadowFramebuffer != 0 && horizonShadowTexture != 0) return;
        int tex = GL.GenTexture();
        int fbo = GL.GenFramebuffer();
        if (tex == 0 || fbo == 0)
        {
            if (tex != 0) GL.DeleteTexture(tex);
            if (fbo != 0) GL.DeleteFramebuffer(fbo);
            throw new InvalidOperationException("could not allocate horizon mountain shadow map target");
        }

        GL.BindTexture(TextureTarget.Texture2D, tex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.R16,
            HorizonShadowMapResolution, HorizonShadowMapResolution, 0,
            PixelFormat.Red, PixelType.UnsignedShort, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);

        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, fbo);
        GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, tex, 0);
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.DrawFramebuffer);
        if (status != FramebufferErrorCode.FramebufferComplete)
        {
            GL.DeleteFramebuffer(fbo);
            GL.DeleteTexture(tex);
            throw new InvalidOperationException("horizon mountain shadow map FBO incomplete: " + status);
        }

        horizonShadowFramebuffer = fbo;
        horizonShadowTexture = tex;
    }
}
