using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// Terrain shadows on the game's own terrain (0.5.3-dev.45). A hillside's shadow lay on cached ground
/// and vanished a chunk at a time as the game took the ground over, because the game's shadow map
/// holds only what is near the player (owner, 2026-11-20). A full-screen pass between the game's
/// terrain and ours brings the game's pixels down to the same height-map shadow cached terrain takes,
/// only as far as the game's own shadow map and face shade left them brighter (dev.46).
/// </summary>
public partial class LodTerrainRenderer
{
    /// <summary>Between the game's terrain (0.37) and ours (<see cref="PostVanillaRenderOrder"/>).</summary>
    internal const double VanillaShadowsOrder = 0.375;
    BeforeStageRenderer? vanillaShadowRenderer;
    IShaderProgram? vanillaShadowProg;
    bool vanillaShadowShaderOk, vanillaShadowsFailed;
    int vanillaShadowFramebuffer, vanillaShadowAttachedColor = -1, vanillaShadowVao;
    readonly float[] vanillaShadowInvProjection = new float[16];
    readonly float[] vanillaShadowInvView = new float[16];
    readonly int[] vanillaShadowViewport = new int[4];
    readonly bool[] vanillaShadowColorMask = new bool[4];
    readonly Vec3f vanillaShadowSun = new();

    /// <summary>Session switch for comparing (`.dlclouds vanillashadows on|off`); not saved.</summary>
    internal bool VanillaTerrainShadowsEnabled { get; set; } = true;
    string? vanillaShadowOffReason = "not drawn yet";

    internal string VanillaShadowStatus => vanillaShadowOffReason == null
        ? "on vanilla terrain too" : "not on vanilla terrain: " + vanillaShadowOffReason;

    void LoadVanillaShadowShader()
    {
        if (vanillaShadowProg is IDisposable disposable) disposable.Dispose();
        vanillaShadowProg = NewTaaProgram("lodvanillashadow");
        vanillaShadowShaderOk = vanillaShadowProg.Compile();
        vanillaShadowsFailed = false;
        if (!vanillaShadowShaderOk)
            capi.Logger.Error("[Landscapes] the vanilla terrain shadow shader did not compile; "
                + "terrain shadows stay on cached terrain only.");
    }

    void RegisterVanillaShadowStage()
    {
        vanillaShadowRenderer = new BeforeStageRenderer(DrawVanillaTerrainShadows, VanillaShadowsOrder, "vanillashadows");
        capi.Event.RegisterRenderer(vanillaShadowRenderer, EnumRenderStage.Opaque, "dodenslandscapes-vanillashadows");
    }

    void UnregisterVanillaShadowStage()
    {
        if (vanillaShadowRenderer != null)
            capi.Event.UnregisterRenderer(vanillaShadowRenderer, EnumRenderStage.Opaque);
        vanillaShadowRenderer = null;
        if (vanillaShadowFramebuffer != 0) GL.DeleteFramebuffer(vanillaShadowFramebuffer);
        if (vanillaShadowVao != 0) GL.DeleteVertexArray(vanillaShadowVao);
        vanillaShadowFramebuffer = vanillaShadowVao = 0;
        vanillaShadowAttachedColor = -1;
        if (vanillaShadowProg is IDisposable disposable) disposable.Dispose();
        vanillaShadowProg = null;
    }

    /// <summary>How much light the shadow takes at full cover right now, 0 when there is nothing to draw.</summary>
    float VanillaDirectShadow(Vec3f sun)
    {
        float sunUp = Math.Clamp((sun.Y - 0.003f) / (0.05f - 0.003f), 0f, 1f);
        sunUp = sunUp * sunUp * (3f - 2f * sunUp);
        // Cached ground loses its terrain shadow under a cloud hiding the sun; over the game's ground,
        // nearer than any far cloud tile, the cloud over the player stands in for it.
        float cloud = cloudShadow.On && RainClouds.Installed ? Math.Clamp(RainClouds.PlayerCover, 0f, 1f) : 0f;
        return TerrainShadowStrength * sunUp * (1f - cloud);
    }

    void DrawVanillaTerrainShadows(float _)
    {
        string? reason = !VanillaTerrainShadowsEnabled ? "switched off"
            : !TerrainShadowsDrawable ? "terrain shadows are off or not ready"
            : !postVanillaDepthCulling ? "cached terrain draws before vanilla in this mode"
            : !vanillaShadowShaderOk || vanillaShadowProg is not { LoadError: false } ? "its shader did not compile"
            : vanillaShadowsFailed ? "stopped after a render error"
            : null;
        if (reason != null)
        {
            vanillaShadowOffReason = reason;
            return;
        }
        if (capi.World?.Player?.Entity is not { } player || PrimaryFrameBuffer() is not { } primary)
        {
            vanillaShadowOffReason = "the game is not drawing a world";
            return;
        }
        vanillaShadowSun.Set(capi.World.Calendar.SunPositionNormalized);
        float direct = VanillaDirectShadow(vanillaShadowSun);
        if (direct <= 0f)
        {
            vanillaShadowOffReason = "the sun is down or hidden";
            return;
        }
        if (Mat4f.Invert(vanillaShadowInvProjection, capi.Render.CurrentProjectionMatrix) == null
            || Mat4f.Invert(vanillaShadowInvView, capi.Render.CameraMatrixOriginf) == null)
            return;

        Vec3d cam = player.CameraPos;
        LodGlStateSnapshot state = LodGlStateGuard.Capture(rainStateApi,
            LodGlStateMask.Program | LodGlStateMask.Framebuffers
            | LodGlStateMask.Texture2DUnit0 | LodGlStateMask.VertexArray);
        GL.ActiveTexture(TextureUnit.Texture1);
        int textureUnit1 = GL.GetInteger(GetPName.TextureBinding2D);
        GL.ActiveTexture(TextureUnit.Texture2);
        int textureUnit2 = GL.GetInteger(GetPName.TextureBinding2D);
        GL.ActiveTexture(TextureUnit.Texture3);
        int textureUnit3 = GL.GetInteger(GetPName.TextureBinding2D);
        GL.ActiveTexture(TextureUnit.Texture4);
        int textureUnit4 = GL.GetInteger(GetPName.TextureBinding2D);
        GL.ActiveTexture((TextureUnit)state.ActiveTexture);
        IShaderProgram? incoming = ShaderProgramBase.CurrentShaderProgram;
        bool depthTest = GL.IsEnabled(EnableCap.DepthTest);
        bool depthWrite = GL.GetBoolean(GetPName.DepthWritemask);
        bool blend = GL.IsEnabled(EnableCap.Blend);
        bool cull = GL.IsEnabled(EnableCap.CullFace);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        int blendSrcRgb = GL.GetInteger(GetPName.BlendSrcRgb), blendDstRgb = GL.GetInteger(GetPName.BlendDstRgb);
        int blendSrcAlpha = GL.GetInteger(GetPName.BlendSrcAlpha), blendDstAlpha = GL.GetInteger(GetPName.BlendDstAlpha);
        int blendEqRgb = GL.GetInteger(GetPName.BlendEquationRgb), blendEqAlpha = GL.GetInteger(GetPName.BlendEquationAlpha);
        GL.GetInteger(GetPName.Viewport, vanillaShadowViewport);
        GL.GetBoolean(GetPName.ColorWritemask, vanillaShadowColorMask);
        Exception? failure = null;
        try
        {
            incoming?.Stop();
            if (vanillaShadowVao == 0) vanillaShadowVao = GL.GenVertexArray();
            AttachVanillaShadowFramebuffer(primary);
            GL.Viewport(0, 0, primary.Width, primary.Height);
            GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(false);
            GL.Disable(EnableCap.CullFace);
            GL.Disable(EnableCap.ScissorTest);
            GL.Enable(EnableCap.Blend);
            // The pixel times the shadow's colour; alpha belongs to the later composition.
            GL.BlendEquation(BlendEquationMode.FuncAdd);
            GL.BlendFunc(BlendingFactor.Zero, BlendingFactor.SrcColor);
            GL.ColorMask(true, true, true, false);
            GL.BindVertexArray(vanillaShadowVao);

            IShaderProgram p = vanillaShadowProg!;
            p.Use();
            p.UniformMatrix("invProjection", vanillaShadowInvProjection);
            p.UniformMatrix("invView", vanillaShadowInvView);
            p.Uniform("cameraY", (float)cam.Y);
            p.Uniform("sunPosition", vanillaShadowSun);
            p.Uniform("vhDirectShadow", direct);
            BindVanillaShadowMaps(p);
            LodShadowHeightField.Shape coarse = LodShadowHeightField.Coarse;
            p.Uniform("vhShadowWrap", (float)RainWrap(cam.X, coarse.SpanBlocks), (float)RainWrap(cam.Z, coarse.SpanBlocks));
            p.Uniform("vhShadowSpan", (float)coarse.SpanBlocks);
            p.Uniform("vhShadowReach", coarse.ReachBlocks);
            bool small = SmallShadowsDrawable;
            p.Uniform("vhSmallShadowShare", small ? SmallShadowShare : 0f);
            LodShadowHeightField.Shape fine = LodShadowHeightField.Fine;
            p.Uniform("vhFineShadowWrap", (float)RainWrap(cam.X, fine.SpanBlocks), (float)RainWrap(cam.Z, fine.SpanBlocks));
            p.Uniform("vhFineShadowSpan", (float)fine.SpanBlocks);
            p.Uniform("vhFineShadowReach", fine.ReachBlocks);
            p.BindTexture2D("sceneDepth", primary.DepthTextureId, 0);
            p.BindTexture2D("vhShadowHeights", shadowHeights.TextureId, 1);
            // The coarse map stands in when the fine one is off; its share is 0 then and it is never read.
            p.BindTexture2D("vhFineShadowHeights", small ? fineShadowHeights.TextureId : shadowHeights.TextureId, 2);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            p.Stop();
            ErrorCode error = GL.GetError();
            if (error != ErrorCode.NoError) throw new InvalidOperationException("vanilla terrain shadow draw: " + error);
            vanillaShadowOffReason = null;
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            if (ShaderProgramBase.CurrentShaderProgram == vanillaShadowProg) vanillaShadowProg!.Stop();
            GL.BlendEquationSeparate((BlendEquationMode)blendEqRgb, (BlendEquationMode)blendEqAlpha);
            GL.BlendFuncSeparate((BlendingFactorSrc)blendSrcRgb, (BlendingFactorDest)blendDstRgb,
                (BlendingFactorSrc)blendSrcAlpha, (BlendingFactorDest)blendDstAlpha);
            if (blend) GL.Enable(EnableCap.Blend); else GL.Disable(EnableCap.Blend);
            if (depthTest) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(depthWrite);
            if (cull) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
            if (scissor) GL.Enable(EnableCap.ScissorTest); else GL.Disable(EnableCap.ScissorTest);
            GL.Viewport(vanillaShadowViewport[0], vanillaShadowViewport[1], vanillaShadowViewport[2], vanillaShadowViewport[3]);
            GL.ColorMask(vanillaShadowColorMask[0], vanillaShadowColorMask[1], vanillaShadowColorMask[2], vanillaShadowColorMask[3]);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit1);
            GL.ActiveTexture(TextureUnit.Texture2);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit2);
            GL.ActiveTexture(TextureUnit.Texture3);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit3);
            GL.ActiveTexture(TextureUnit.Texture4);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit4);
            GL.ActiveTexture((TextureUnit)state.ActiveTexture);
            if (!LodGlStateGuard.TryRestore(rainStateApi, state, out string restoreFailure))
                failure ??= new InvalidOperationException("state restore after vanilla terrain shadows failed: " + restoreFailure);
            if (incoming != null && ShaderProgramBase.CurrentShaderProgram != incoming)
            {
                incoming.Use();
                if (ReferenceEquals(incoming, prog)) RebindOwnSamplers(prog!);
            }
        }

        if (failure == null) return;
        vanillaShadowsFailed = true;
        vanillaShadowOffReason = "stopped after a render error";
        capi.Logger.Error("[Landscapes] terrain shadows on vanilla terrain stopped for this session: {0}", failure.Message);
    }

    /// <summary>
    /// The game's own shadow maps and light, as its terrain shader reads them this frame, so the pass
    /// knows how dark the game already drew each pixel. Quality 0, or a map that is missing, reads as
    /// no shadow from the game: the pass then supplies all of it.
    /// </summary>
    void BindVanillaShadowMaps(IShaderProgram p)
    {
        var uniforms = capi.Render.ShaderUniforms;
        var buffers = capi.Render.FrameBuffers;
        FrameBufferRef? far = buffers.Count > (int)EnumFrameBuffer.ShadowmapFar ? buffers[(int)EnumFrameBuffer.ShadowmapFar] : null;
        FrameBufferRef? near = buffers.Count > (int)EnumFrameBuffer.ShadowmapNear ? buffers[(int)EnumFrameBuffer.ShadowmapNear] : null;
        int quality = Math.Clamp(ClientSettings.ShadowMapQuality, 0, 2);
        bool farReady = far is { Disposed: false, DepthTextureId: > 0, Width: > 0, Height: > 0 }
            && uniforms.ToShadowMapSpaceMatrixFar is { Length: 16 };
        bool nearReady = near is { Disposed: false, DepthTextureId: > 0, Width: > 0, Height: > 0 }
            && uniforms.ToShadowMapSpaceMatrixNear is { Length: 16 };
        if (!farReady) quality = 0;
        else if (!nearReady) quality = Math.Min(quality, 1);
        p.Uniform("vanillaShadowQuality", quality);
        p.Uniform("shadowIntensity", uniforms.DropShadowIntensity);
        p.Uniform("lightPosition", uniforms.LightPosition3D);
        p.Uniform("shadowRangeFar", Math.Max(1f, uniforms.ShadowRangeFar));
        p.Uniform("shadowRangeNear", Math.Max(1f, uniforms.ShadowRangeNear));
        // Both samplers are comparison samplers and need a depth texture behind them even when unread.
        int farTexture = farReady ? far!.DepthTextureId : primary(p);
        int nearTexture = nearReady ? near!.DepthTextureId : farTexture;
        p.BindTexture2D("shadowMapFar", farTexture, 3);
        p.BindTexture2D("shadowMapNear", nearTexture, 4);
        if (farReady)
        {
            p.UniformMatrix("toShadowMapSpaceMatrixFar", uniforms.ToShadowMapSpaceMatrixFar);
            p.Uniform("shadowMapTexelFar", 1f / far!.Width, 1f / far.Height);
        }
        if (nearReady)
        {
            p.UniformMatrix("toShadowMapSpaceMatrixNear", uniforms.ToShadowMapSpaceMatrixNear);
            p.Uniform("shadowMapTexelNear", 1f / near!.Width, 1f / near.Height);
        }

        int primary(IShaderProgram _) => PrimaryFrameBuffer()?.DepthTextureId ?? 0;
    }

    void AttachVanillaShadowFramebuffer(FrameBufferRef primary)
    {
        if (vanillaShadowFramebuffer == 0) vanillaShadowFramebuffer = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, vanillaShadowFramebuffer);
        int color = primary.ColorTextureIds[0];
        // Every frame: the engine can recreate its target under the same name.
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, color, 0);
        if (vanillaShadowAttachedColor == color) return;
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
        FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("vanilla shadow framebuffer incomplete: " + status);
        vanillaShadowAttachedColor = color;
    }
}
