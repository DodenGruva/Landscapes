using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    // The game's cloud map publishes at OIT 0.3. This image follows that publication:
    // water reads it immediately, opaque terrain reads it before the next publication.
    internal const double CloudShadowProjectionOrder = 0.35;
    const int CloudShadowProjectionPadding = 16;
    const int CloudShadowProjectionStartupErrorChecks = 8;
    BeforeStageRenderer? cloudShadowProjectionRenderer;
    IShaderProgram? cloudShadowProjectionProgram;
    int cloudShadowProjectionFramebuffer, cloudShadowProjectionTexture, cloudShadowProjectionSize;
    int cloudShadowProjectionErrorChecksLeft = CloudShadowProjectionStartupErrorChecks;
    long cloudShadowProjectionFrame = -2;
    int projectedCloudMap, projectedCloudWidth;
    bool cloudShadowProjectionFailed, projectedCloudBounds, cloudShadowProjectionReportedPendingError;
    bool cloudShadowReadsCurrentMap;
    float projectedCloudSlopeX, projectedCloudSlopeZ;
    float projectedCloudOriginX, projectedCloudOriginZ, projectedCloudLevel, projectedCloudTileSize;

    long CloudShadowSourceFrame => cloudShadowReadsCurrentMap ? frameCounter : frameCounter - 1;

    bool CloudShadowProjectionReady => cloudShadowProjectionFrame == CloudShadowSourceFrame
        && projectedCloudMap == cloudShadow.TextureId && projectedCloudWidth == cloudShadow.Width
        && projectedCloudBounds == CloudShadowBoundsReady;

    /// <summary>
    /// True during both Opaque 0.37 (previous frame's projection) and OIT 0.37 (current frame's
    /// projection, built at OIT 0.35 before vanilla liquid and transparent chunks draw).
    /// </summary>
    bool VanillaCloudProjectionReady => cloudShadowProjectionTexture != 0
        && (cloudShadowProjectionFrame == frameCounter || cloudShadowProjectionFrame == frameCounter - 1)
        && projectedCloudMap == cloudShadow.TextureId && projectedCloudWidth == cloudShadow.Width;

    void RegisterCloudShadowProjection()
    {
        cloudShadowProjectionRenderer = new BeforeStageRenderer(_ => ProjectCloudShadows(),
            CloudShadowProjectionOrder, "cloud shadow projection");
        capi.Event.RegisterRenderer(cloudShadowProjectionRenderer, EnumRenderStage.OIT, "dodenslandscapes-cloudshadow");
    }

    void LoadCloudShadowProjection()
    {
        cloudShadowProjectionFrame = -2;
        (cloudShadowProjectionProgram as IDisposable)?.Dispose();
        cloudShadowProjectionProgram = NewTaaProgram("lodcloudshadowprojection");
        cloudShadowProjectionFailed = !cloudShadowProjectionProgram.Compile();
        cloudShadowProjectionErrorChecksLeft = CloudShadowProjectionStartupErrorChecks;
        if (cloudShadowProjectionFailed)
            capi.Logger.Warning("[Landscapes] cloud shadow projection shader unavailable, using direct cloud shadows.");
    }

    void UnregisterCloudShadowProjection()
    {
        if (cloudShadowProjectionRenderer != null)
            capi.Event.UnregisterRenderer(cloudShadowProjectionRenderer, EnumRenderStage.OIT);
        cloudShadowProjectionRenderer = null;
        (cloudShadowProjectionProgram as IDisposable)?.Dispose();
        cloudShadowProjectionProgram = null;
        if (cloudShadowProjectionFramebuffer != 0) GL.DeleteFramebuffer(cloudShadowProjectionFramebuffer);
        if (cloudShadowProjectionTexture != 0) GL.DeleteTexture(cloudShadowProjectionTexture);
        cloudShadowProjectionFramebuffer = cloudShadowProjectionTexture = cloudShadowProjectionSize = 0;
        cloudShadowProjectionFrame = -2;
    }

    void ProjectCloudShadows()
    {
        if (cloudShadowProjectionFailed || !FarClouds.Enabled || !FarCloudShadows.On || FarCloudShadows.Depth <= 0f
            || !preparedFrameReady || ShaderProgramBase.CurrentShaderProgram != null
            || cloudShadowProjectionProgram is not { LoadError: false, Disposed: false } shader)
            return;
        var calendar = capi.World.Calendar;
        Vec3f sun = calendar.SunPositionNormalized;
        // Warm the previous-frame projection before the emergence ramp starts. The ray and
        // receiver projection both clamp the light height, including while the sun is below zero.
        if (sun.Y < LowSunShadowMath.DirectionLeadInStartSunY) return;
        var source = FarCloudShadows.Read(capi, camPos);
        if (!source.On) return;

        cloudShadowProjectionFrame = -2;
        bool boundsReady = HasCloudShadowBounds(source, frameCounter);
        try
        {
            DrawCloudShadowProjection(shader, source, sun, boundsReady);
            projectedCloudMap = source.TextureId;
            projectedCloudWidth = source.Width;
            float inverseHeight = 1f / Math.Max(sun.Y, 0.05f);
            projectedCloudSlopeX = sun.X * inverseHeight;
            projectedCloudSlopeZ = sun.Z * inverseHeight;
            projectedCloudOriginX = source.OriginX;
            projectedCloudOriginZ = source.OriginZ;
            projectedCloudLevel = source.CloudLevel;
            projectedCloudTileSize = source.TileSize;
            projectedCloudBounds = boundsReady;
            cloudShadowProjectionFrame = frameCounter;
        }
        catch (Exception e)
        {
            cloudShadowProjectionFailed = true;
            capi.Logger.Warning("[Landscapes] cloud shadow projection stopped, using direct cloud shadows: {0}", e.Message);
        }
    }

    void DrawCloudShadowProjection(IShaderProgram shader, FarCloudShadows.Frame source, Vec3f sun, bool boundsReady)
    {
        int size = (source.Width + CloudShadowProjectionPadding * 2) * 2;
        bool checkErrors = cloudShadowProjectionErrorChecksLeft > 0 || size != cloudShadowProjectionSize;
        if (checkErrors)
            DrainPendingGlErrors("before cloud shadow projection", ref cloudShadowProjectionReportedPendingError);
        var saved = LodGlStateGuard.Capture(rainStateApi, LodGlStateMask.Program | LodGlStateMask.VertexArray
            | LodGlStateMask.Texture2DUnit0 | LodGlStateMask.Framebuffers);
        GL.ActiveTexture(TextureUnit.Texture1);
        int previousBounds = GL.GetInteger(GetPName.TextureBinding2D);
        GL.GetInteger(GetPName.Viewport, rainViewport);
        GL.GetBoolean(GetPName.ColorWritemask, rainColorMask);
        bool blend = GL.IsEnabled(IndexedEnableCap.Blend, 0);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        bool depth = GL.IsEnabled(EnableCap.DepthTest);
        bool cull = GL.IsEnabled(EnableCap.CullFace);
        try
        {
            GL.ActiveTexture(TextureUnit.Texture0);
            EnsureCloudShadowProjectionTarget(size);
            if (rainVao == 0) rainVao = GL.GenVertexArray();
            GL.BindVertexArray(rainVao);
            GL.Viewport(0, 0, size, size);
            GL.ColorMask(0, true, true, true, true);
            if (blend) GL.Disable(IndexedEnableCap.Blend, 0);
            if (scissor) GL.Disable(EnableCap.ScissorTest);
            if (depth) GL.Disable(EnableCap.DepthTest);
            if (cull) GL.Disable(EnableCap.CullFace);
            shader.Use();
            shader.BindTexture2D("cloudMap", source.TextureId, 0);
            shader.BindTexture2D("weatherBounds", boundsReady ? weatherBoundsTexture : source.TextureId, 1);
            shader.Uniform("boundsReady", boundsReady ? 1 : 0);
            shader.Uniform("projectionSun", sun);
            shader.Uniform("projectionSize", (float)size);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            if (checkErrors)
            {
                var error = GL.GetError();
                if (error != ErrorCode.NoError) throw new InvalidOperationException(error.ToString());
                if (cloudShadowProjectionErrorChecksLeft > 0) cloudShadowProjectionErrorChecksLeft--;
            }
        }
        finally
        {
            if (ShaderProgramBase.CurrentShaderProgram == shader) shader.Stop();
            if (cull) GL.Enable(EnableCap.CullFace);
            if (depth) GL.Enable(EnableCap.DepthTest);
            if (scissor) GL.Enable(EnableCap.ScissorTest);
            if (blend) GL.Enable(IndexedEnableCap.Blend, 0);
            GL.ColorMask(0, rainColorMask[0], rainColorMask[1], rainColorMask[2], rainColorMask[3]);
            GL.Viewport(rainViewport[0], rainViewport[1], rainViewport[2], rainViewport[3]);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, previousBounds);
            if (!LodGlStateGuard.TryRestore(rainStateApi, saved, out string failure))
                throw new InvalidOperationException(failure);
        }
    }

    void EnsureCloudShadowProjectionTarget(int size)
    {
        if (cloudShadowProjectionFramebuffer == 0) cloudShadowProjectionFramebuffer = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, cloudShadowProjectionFramebuffer);
        if (cloudShadowProjectionSize == size) return;
        if (cloudShadowProjectionTexture == 0) cloudShadowProjectionTexture = GL.GenTexture();
        if (cloudShadowProjectionFramebuffer == 0 || cloudShadowProjectionTexture == 0)
            throw new InvalidOperationException("could not allocate the projection target");
        GL.BindTexture(TextureTarget.Texture2D, cloudShadowProjectionTexture);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.R16f, size, size, 0,
            PixelFormat.Red, PixelType.Float, IntPtr.Zero);
        GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, cloudShadowProjectionTexture, 0);
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        if (GL.CheckFramebufferStatus(FramebufferTarget.DrawFramebuffer) != FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("projection framebuffer incomplete");
        cloudShadowProjectionSize = size;
        cloudShadowProjectionErrorChecksLeft = CloudShadowProjectionStartupErrorChecks;
    }
}
