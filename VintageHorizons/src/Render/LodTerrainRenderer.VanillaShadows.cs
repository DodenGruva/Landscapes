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
/// terrain and ours brings the game's pixels down to the same height-map shadow cached terrain takes.
/// Split by caster (dev.49, owner): a caster the game's far shadow map holds is the game's to shade,
/// every other caster is ours; cached terrain, which the game never shades, takes them all.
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

    /// <summary>
    /// Session diagnostic (`.dlclouds shadowsplit on|off`): tints the game's ground instead of shading
    /// it, red where these shadows land and blue where the game's map holds the caster.
    /// </summary>
    internal bool ShadowSplitDebug { get; set; }
    readonly Vec2f vanillaShadowCameraInChunk = new();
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

    /// <summary>
    /// How much light the shadow takes at full cover right now, 0 when there is nothing to draw. Cached
    /// ground loses its terrain shadow under the cloud hiding the sun at each spot; the shader does the
    /// same from the projected cloud map when <paramref name="perPixelCloud"/>, and otherwise the cloud
    /// over the player stands in for it.
    /// </summary>
    /// <remarks>
    /// dev.51: on the game's ground, as dark as the game's own shadows beside them: its far shadow map
    /// takes at most half the light, times its shadow intensity (fogandlight.fsh), which also fades it
    /// with a low sun and the weather. Terrain shadows took the full dial there, 60%, and next to the
    /// game's own trees' shadows read clearly darker (owner's screenshots: 41% against 52% of the lit
    /// grass). The dial still scales them, relative to its default. Without the game's shadows there
    /// is nothing to match, and the dial and the sun's height apply as on cached terrain.
    /// </remarks>
    float VanillaDirectShadow(Vec3f sun, bool perPixelCloud)
    {
        float cloud = !perPixelCloud && cloudShadow.On && RainClouds.Installed
            ? Math.Clamp(RainClouds.PlayerCover, 0f, 1f) : 0f;
        float strength = ClientSettings.ShadowMapQuality > 0
            ? GameShadowDarkness * Math.Clamp(capi.Render.ShaderUniforms.DropShadowIntensity, 0f, 1f)
                * TerrainShadowStrength / CloudLook.Default.TerrainShadows
            : TerrainShadowStrength * SmoothStep(0.003f, 0.05f, sun.Y);
        return Math.Clamp(strength, 0f, 1f) * (1f - cloud);
    }

    /// <summary>How much light the game's own shadows take at full intensity (fogandlight.fsh's 0.5).</summary>
    internal const float GameShadowDarkness = 0.5f;

    static float SmoothStep(float from, float to, float x)
    {
        float t = Math.Clamp((x - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// Whether cached terrain would weaken its terrain shadows by the cloud at each spot now, with the
    /// projected cloud map available to repeat it: cloud shadows on with a strength above zero (the
    /// cloud shadow depth, the sun up and daylight), and the cloud over the player not solid, which
    /// gives the seam's cloud shadow way entirely (lodsurfacefinish.fsh's vhCloudKeep at the seam).
    /// </summary>
    bool VanillaCloudFade(Vec3f sun)
    {
        if (!cloudShadow.On || !CloudShadowProjectionReady) return false;
        float strength = FarCloudShadows.Depth * SmoothStep(0f, 0.15f, sun.Y)
            * SmoothStep(0.15f, 0.5f, Math.Max(0f, capi.World.Calendar.DayLightStrength));
        float playerCover = RainClouds.Installed ? RainClouds.PlayerCover : 0f;
        return strength > 0f && 1f - Math.Max(FarCloudShadows.SeamFade, playerCover) > 0f;
    }

    void BindCloudFade(IShaderProgram p, bool fade)
    {
        p.Uniform("vhCloudFade", fade ? 1 : 0);
        bool bounds = fade && CloudShadowBoundsReady;
        p.Uniform("vhCloudShadowBoundsReady", bounds ? 1 : 0);
        p.Uniform("vhCloudProjection", projectedCloudSlopeX, projectedCloudSlopeZ,
            fade ? 2f / cloudShadowProjectionSize : 0f, (float)CloudShadowProjectionPadding);
        p.Uniform("vhCloudOrigin", cloudShadow.OriginX, cloudShadow.OriginZ);
        p.Uniform("vhCloudLevel", cloudShadow.CloudLevel);
        p.Uniform("vhCloudTileSize", Math.Max(1f, cloudShadow.TileSize));
        // Both samplers are active in the program: give each a 2D texture even when unread.
        p.BindTexture2D("vhCloudShadowBounds", bounds ? weatherBoundsTexture : shadowHeights.TextureId, 4);
        p.BindTexture2D("vhCloudShadowProjection", fade ? cloudShadowProjectionTexture : shadowHeights.TextureId, 5);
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
        bool cloudFade = VanillaCloudFade(vanillaShadowSun);
        float direct = VanillaDirectShadow(vanillaShadowSun, cloudFade);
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
        GL.ActiveTexture(TextureUnit.Texture5);
        int textureUnit5 = GL.GetInteger(GetPName.TextureBinding2D);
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
            BindShadowSplit(p, cam);
            BindCloudFade(p, cloudFade);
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
            GL.ActiveTexture(TextureUnit.Texture5);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit5);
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
    /// What the pass needs to tell the game's casters from ours: the game's far shadow range (0 when it
    /// draws no shadows, or its matrix is missing), intensity and matrix, as its terrain shader takes
    /// them this frame, and the chunks it draws. Without the chunk mask every caster inside the map's
    /// box counts as the game's.
    /// </summary>
    void BindShadowSplit(IShaderProgram p, Vec3d cam)
    {
        var uniforms = capi.Render.ShaderUniforms;
        bool vanillaShadows = ClientSettings.ShadowMapQuality > 0 && uniforms.ToShadowMapSpaceMatrixFar is { Length: 16 };
        p.Uniform("vhVanillaShadowRange", vanillaShadows ? Math.Max(0f, uniforms.ShadowRangeFar) : 0f);
        p.Uniform("vhVanillaShadowIntensity", Math.Clamp(uniforms.DropShadowIntensity, 0f, 1f));
        if (vanillaShadows) p.UniformMatrix("vhVanillaShadowMatrix", uniforms.ToShadowMapSpaceMatrixFar);
        p.Uniform("vhShadowSplitDebug", ShadowSplitDebug ? 1 : 0);

        int chunkX = (int)Math.Floor(cam.X / 32.0), chunkZ = (int)Math.Floor(cam.Z / 32.0);
        // Two integer scalars: a two-number call reaches glUniform2f, which an integer uniform rejects (G42).
        p.Uniform("vhCameraChunkX", chunkX);
        p.Uniform("vhCameraChunkZ", chunkZ);
        vanillaShadowCameraInChunk.X = (float)(cam.X - chunkX * 32.0);
        vanillaShadowCameraInChunk.Y = (float)(cam.Z - chunkZ * 32.0);
        p.Uniform("vhCameraInChunk", vanillaShadowCameraInChunk);
        bool mask = readinessMaskActive && readinessMask != null && readiness != null && readinessMaskTexture != null;
        p.Uniform("vhMaskReady", mask ? 1 : 0);
        if (mask)
        {
            p.Uniform("maskMinX", readiness!.ActiveMinChunkX);
            p.Uniform("maskMinZ", readiness.ActiveMinChunkZ);
            p.Uniform("maskWidth", readiness.ActiveWidth);
            p.Uniform("maskDepth", readiness.ActiveDepth);
            p.Uniform("maskCapacity", readinessMask!.Width);
            p.Uniform("maskVerticalChunks", readinessMask.VerticalChunks);
        }
        // The sampler is active in the program whether or not the mask is read: give it a 2D texture.
        p.BindTexture2D("readinessMask", mask ? readinessMaskTexture!.TextureId : shadowHeights.TextureId, 3);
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
