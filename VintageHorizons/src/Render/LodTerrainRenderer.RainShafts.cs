using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// Rain shafts (0.5.3): veils of rain or snow under distant rain clouds, following the game's own
/// rain fronts (<see cref="FarRainTable"/>) under the game's own clouds (its volumetric cloud map,
/// read as for the cloud shadows). Drawn after the clouds and water and before the seam fog, at half
/// resolution with the seam fog's depth-aware rebuild, and after the distant anti-aliasing resolve,
/// so moving streaks never enter its history.
///
/// <para>Nothing is drawn, built or uploaded while Far Clouds or the switch is off, while the game's
/// clouds are not volumetric, or while no tile under the cloud grid has rain or snow. A failure stops
/// the shafts for the session with one error in the log; nothing draws in their place.</para>
/// </summary>
public partial class LodTerrainRenderer
{
    internal const double RainShaftsAfterOitOrder = 0.95;

    /// <summary>Blocks the streaks fall per second.</summary>
    internal const float RainFallBlocksPerSecond = 40f;

    /// <summary>
    /// The shader's noise scales, in blocks: soft folds 160 across, striations 56 across and 420
    /// along the fall (lodrainshafts.fsh). Every horizontal scale divides the wrap period, which is
    /// still a whole number of the 640-block cells dev.10-dev.12's columns used.
    /// </summary>
    internal static readonly float[] RainNoiseScales = { 160f, 56f };
    internal const float RainNoiseCellBlocks = 640f;
    internal const float RainNoiseFallCellBlocks = 420f;

    /// <summary>
    /// The camera position and the fall are wrapped on whole numbers of noise cells, so the shader's
    /// coordinates stay small and the streaks jump only once in this many blocks.
    /// </summary>
    internal const double RainNoiseWrapBlocks = RainNoiseCellBlocks * 14;
    internal const float RainFallWrapBlocks = RainNoiseFallCellBlocks * 256;

    /// <summary>Shafts begin past the game's own rain particles (about 30 blocks around the player).</summary>
    internal const float RainShaftStartBlocks = 96f;
    internal const float RainShaftFadeBlocks = 96f;

    IShaderProgram? rainShaftProg;
    IShaderProgram? rainUpsampleProg;
    bool rainShaderOk;
    bool rainShaftsFailed;
    string? rainOffReason = "nothing has been drawn yet";
    BeforeStageRenderer? rainStageRenderer;
    readonly FarRainTable rainTable = new();
    readonly LodOpenGlStateApi rainStateApi = new();
    readonly float[] rainInvProjection = new float[16];
    readonly float[] rainInvView = new float[16];
    readonly int[] rainViewport = new int[4];
    readonly bool[] rainColorMask = new bool[4];
    int rainVao, rainLowFramebuffer, rainLowFog, rainLowDistance, rainLowWidth, rainLowHeight;
    int rainFramebuffer, rainAttachedColor = -1;
    int rainTableTexture, rainTableTextureWidth;
    int rainCloudSampler;
    bool rainColourKnown = true;
    float rainFallBlocks;

    // Reused every frame: the draw allocates nothing.
    readonly Vec2f rainNoiseXZ = new(), rainOriginXZ = new(), rainCloudOriginXZ = new(), rainSlantXZ = new();
    WeatherSystemClient? rainWeather;
    long rainWindReadMs = long.MinValue;

    /// <summary>Set from the config and `.dlclouds rain`.</summary>
    public bool RainShaftsEnabled { get; set; } = true;

    // The look (CloudLook): rain's brightness as a share of the cloud above it, how thick it is, and
    // how gradually a curtain's sides fade. Set from the config, Developer > Clouds and `.dlclouds`.
    float rainTone = CloudLook.Default.RainTone;
    internal float RainTone { get => rainTone; set => rainTone = Math.Clamp(value, 0f, 1.5f); }
    float rainDensity = CloudLook.Default.RainDensity;
    internal float RainDensity { get => rainDensity; set => rainDensity = Math.Clamp(value, 0f, 4f); }
    float rainEdgeSoftness = CloudLook.Default.RainEdgeSoftness;
    internal float RainEdgeSoftness { get => rainEdgeSoftness; set => rainEdgeSoftness = Math.Clamp(value, 0f, 1f); }

    /// <summary>What `.dlclouds` says about the shafts.</summary>
    internal string RainShaftsStatus
    {
        get
        {
            if (rainShaftsFailed) return "rain shafts stopped after an error this session (the client log says what)";
            if (!RainShaftsEnabled) return "rain shafts off";
            if (rainOffReason != null) return $"rain shafts on but not drawing: {rainOffReason}";
            FarRainTable.Result? latest = rainTable.Latest;
            return latest is { } table
                ? $"rain shafts drawing over {table.RainyTiles} rainy tiles (heaviest {table.Heaviest * 100f:0}%), "
                    + $"tone {rainTone:0.00}, density {rainDensity:0.00}, edge softness {rainEdgeSoftness:0.00}{(rainColourKnown ? "" : ", grey from the fog: the game's cloud colours are not readable")}"
                : "rain shafts drawing";
        }
    }

    /// <summary>The last table's precipitation at a world position, for `.dlclouds here`; null without one or outside it.</summary>
    internal float? RainTableAt(double x, double z)
    {
        if (rainTable.Latest is not { } table) return null;
        int i = (int)Math.Floor(x / FarRainTable.TileBlocks) - table.OriginTileX;
        int j = (int)Math.Floor(z / FarRainTable.TileBlocks) - table.OriginTileZ;
        if (i < 0 || j < 0 || i >= table.Width || j >= table.Width) return null;
        return table.Texels[(j * table.Width + i) * 2] / 255f;
    }

    void LoadRainShaftShaders()
    {
        rainShaftProg = NewTaaProgram("lodrainshafts");
        rainUpsampleProg = NewTaaProgram("lodrainupsample");
        bool marchOk = rainShaftProg.Compile();
        bool upsampleOk = rainUpsampleProg.Compile();
        rainShaderOk = marchOk && upsampleOk;
        // A reload is a fresh chance.
        rainShaftsFailed = false;
        if (!rainShaderOk)
            capi.Logger.Error(
                "[Landscapes] the rain shaft shaders failed to compile; rain shafts stay off and "
                + "nothing else changes. This is ours, not your setup.");
    }

    void RegisterRainShaftStage()
    {
        rainStageRenderer = new BeforeStageRenderer(DrawRainShafts, RainShaftsAfterOitOrder, "rainshafts");
        capi.Event.RegisterRenderer(rainStageRenderer, EnumRenderStage.AfterOIT, "dodenslandscapes-rainshafts");
    }

    void UnregisterRainShaftStage()
    {
        if (rainStageRenderer != null)
        {
            capi.Event.UnregisterRenderer(rainStageRenderer, EnumRenderStage.AfterOIT);
            rainStageRenderer = null;
        }
        if (rainLowFog != 0) GL.DeleteTexture(rainLowFog);
        if (rainLowDistance != 0) GL.DeleteTexture(rainLowDistance);
        if (rainTableTexture != 0) GL.DeleteTexture(rainTableTexture);
        if (rainLowFramebuffer != 0) GL.DeleteFramebuffer(rainLowFramebuffer);
        if (rainFramebuffer != 0) GL.DeleteFramebuffer(rainFramebuffer);
        if (rainVao != 0) GL.DeleteVertexArray(rainVao);
        if (rainCloudSampler != 0) GL.DeleteSampler(rainCloudSampler);
        rainLowFog = rainLowDistance = rainTableTexture = rainLowFramebuffer = rainFramebuffer = 0;
        rainVao = rainCloudSampler = 0;
        rainLowWidth = rainLowHeight = rainTableTextureWidth = 0;
        rainAttachedColor = -1;
        rainTable.Reset();
    }

    void DrawRainShafts(float deltaSeconds)
    {
        if (!capi.IsGamePaused)
            rainFallBlocks = (rainFallBlocks + deltaSeconds * RainFallBlocksPerSecond) % RainFallWrapBlocks;
        if (rainShaftsFailed || !RainShaftsEnabled) return;
        if (!rainShaderOk || rainShaftProg == null || rainShaftProg.LoadError
            || rainUpsampleProg == null || rainUpsampleProg.LoadError)
        {
            rainOffReason = "its shaders did not compile";
            return;
        }
        FrameBufferRef? primary = PrimaryFrameBuffer();
        EntityPlayer? player = capi.World?.Player?.Entity;
        if (primary == null || player == null)
        {
            rainOffReason = "the game is not drawing a world";
            return;
        }
        IClientWorldAccessor world = capi.World!;
        Vec3d cam = player.CameraPos;
        FarCloudShadows.Frame map = FarCloudShadows.ReadMap(capi, cam, out string? mapReason);
        if (!map.On)
        {
            rainOffReason = mapReason ?? "the game's cloud map is not available";
            return;
        }

        // The table: start the next one when due, take a finished one. It is uploaded below,
        // inside the state guard.
        bool upload = rainTable.TryTake(out FarRainTable.Result table, out Exception? tableFailure);
        if (tableFailure != null)
            capi.Logger.Warning("[Landscapes] a rain table could not be worked out; the next one will try again: {0}",
                tableFailure.Message);
        WeatherSystemClient? weather = rainWeather ??= capi.ModLoader.GetModSystem<WeatherSystemClient>();
        CloudClimateSnapshot? climate = CloudClimateSnapshot.Current;
        if (!upload && weather != null && climate != null)
        {
            rainTable.TryStart(capi.ElapsedMilliseconds, weather, climate, world.Calendar.TotalDays,
                world.SeaLevel, cam.X, cam.Z, map.Width);
        }
        FarRainTable.Result? shown = rainTable.Latest;
        if (shown is not { } current)
        {
            rainOffReason = climate == null ? "no far climate yet" : "working out where it rains";
            return;
        }
        if (current.RainyTiles == 0)
        {
            rainOffReason = "no rain or snow falls under the far clouds";
            return;
        }

        float[] projection = capi.Render.CurrentProjectionMatrix;
        float[] view = capi.Render.CameraMatrixOriginf;
        if (Mat4f.Invert(rainInvProjection, projection) == null || Mat4f.Invert(rainInvView, view) == null)
            return;

        LodGlStateSnapshot state = LodGlStateGuard.Capture(rainStateApi,
            LodGlStateMask.Program | LodGlStateMask.Framebuffers
            | LodGlStateMask.Texture2DUnit0 | LodGlStateMask.VertexArray);
        GL.ActiveTexture(TextureUnit.Texture1);
        int textureUnit1 = GL.GetInteger(GetPName.TextureBinding2D);
        GL.ActiveTexture(TextureUnit.Texture2);
        int textureUnit2 = GL.GetInteger(GetPName.TextureBinding2D);
        int samplerUnit2 = GL.GetInteger(GetPName.SamplerBinding);
        GL.ActiveTexture(TextureUnit.Texture3);
        int textureUnit3 = GL.GetInteger(GetPName.TextureBinding2D);
        int samplerUnit3 = GL.GetInteger(GetPName.SamplerBinding);
        GL.ActiveTexture((TextureUnit)state.ActiveTexture);
        IShaderProgram? incoming = ShaderProgramBase.CurrentShaderProgram;
        bool depthTest = GL.IsEnabled(EnableCap.DepthTest);
        bool depthWrite = GL.GetBoolean(GetPName.DepthWritemask);
        bool blend = GL.IsEnabled(EnableCap.Blend);
        bool cull = GL.IsEnabled(EnableCap.CullFace);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        int blendSrcRgb = GL.GetInteger(GetPName.BlendSrcRgb);
        int blendDstRgb = GL.GetInteger(GetPName.BlendDstRgb);
        int blendSrcAlpha = GL.GetInteger(GetPName.BlendSrcAlpha);
        int blendDstAlpha = GL.GetInteger(GetPName.BlendDstAlpha);
        int blendEquationRgb = GL.GetInteger(GetPName.BlendEquationRgb);
        int blendEquationAlpha = GL.GetInteger(GetPName.BlendEquationAlpha);
        int unpackAlignment = GL.GetInteger(GetPName.UnpackAlignment);
        GL.GetInteger(GetPName.Viewport, rainViewport);
        GL.GetBoolean(GetPName.ColorWritemask, rainColorMask);
        Exception? failure = null;
        try
        {
            incoming?.Stop();
            if (upload) UploadRainTable(table);
            if (rainTableTexture == 0) return;
            if (rainVao == 0) rainVao = GL.GenVertexArray();
            if (rainCloudSampler == 0)
            {
                // The game's map is nearest-filtered for its own texelFetch; a sampler object reads it
                // linearly here without touching the texture's own state.
                rainCloudSampler = GL.GenSampler();
                GL.SamplerParameter(rainCloudSampler, SamplerParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                GL.SamplerParameter(rainCloudSampler, SamplerParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                GL.SamplerParameter(rainCloudSampler, SamplerParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                GL.SamplerParameter(rainCloudSampler, SamplerParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            }

            GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(false);
            GL.Disable(EnableCap.CullFace);
            GL.Disable(EnableCap.ScissorTest);
            GL.BindVertexArray(rainVao);

            // Pass one: the march, at half resolution. Every pixel writes, so no clear.
            EnsureRainLowTarget(primary.Width, primary.Height);
            GL.Viewport(0, 0, rainLowWidth, rainLowHeight);
            GL.ColorMask(true, true, true, true);
            GL.Disable(EnableCap.Blend);

            IShaderProgram p = rainShaftProg;
            p.Use();
            p.UniformMatrix("invProjection", rainInvProjection);
            p.UniformMatrix("invView", rainInvView);
            p.Uniform("cameraY", (float)cam.Y);
            rainNoiseXZ.X = (float)RainWrap(cam.X, RainNoiseWrapBlocks);
            rainNoiseXZ.Y = (float)RainWrap(cam.Z, RainNoiseWrapBlocks);
            p.Uniform("cameraNoiseXZ", rainNoiseXZ);
            rainOriginXZ.X = (float)(current.OriginTileX * (double)FarRainTable.TileBlocks - cam.X);
            rainOriginXZ.Y = (float)(current.OriginTileZ * (double)FarRainTable.TileBlocks - cam.Z);
            p.Uniform("rainOrigin", rainOriginXZ);
            p.Uniform("rainTileBlocks", (float)FarRainTable.TileBlocks);
            p.Uniform("rainWidth", (float)current.Width);
            rainCloudOriginXZ.X = map.OriginX;
            rainCloudOriginXZ.Y = map.OriginZ;
            p.Uniform("cloudOrigin", rainCloudOriginXZ);
            p.Uniform("cloudTileBlocks", map.TileSize);
            p.Uniform("cloudWidth", (float)map.Width);
            p.Uniform("cloudLevel", map.CloudLevel);
            p.Uniform("shaftStart", RainShaftStartBlocks);
            p.Uniform("shaftFade", RainShaftFadeBlocks);
            // Inside the game's own fade at 90-95% of the cloud grid's half-width.
            p.Uniform("shaftReach", map.Width * map.TileSize * 0.5f * 0.92f);
            p.Uniform("shaftStrength", rainDensity);
            p.Uniform("rainTone", rainTone);
            p.Uniform("rainEdgeSoftness", rainEdgeSoftness);
            rainColourKnown = map.ColourTextureId != 0;
            p.Uniform("cloudColourOk", rainColourKnown ? 1 : 0);
            p.Uniform("rainFall", rainFallBlocks);
            // The wind where the player is, read once a second; the game's rain leans 0.8 blocks
            // sideways per block of fall at wind speed one.
            if (capi.ElapsedMilliseconds - rainWindReadMs >= 1000)
            {
                rainWindReadMs = capi.ElapsedMilliseconds;
                Vec3d wind = world.BlockAccessor.GetWindSpeedAt(cam);
                rainSlantXZ.X = Math.Clamp((float)wind.X * 0.8f, -1f, 1f);
                rainSlantXZ.Y = Math.Clamp((float)wind.Z * 0.8f, -1f, 1f);
            }
            p.Uniform("rainSlant", rainSlantXZ);
            p.Uniform("rgbaFogIn", capi.Ambient.BlendedFogColor);
            p.Uniform("dayLight", Math.Max(0f, world.Calendar.DayLightStrength));
            p.BindTexture2D("sceneDepth", primary.DepthTextureId, 0);
            p.BindTexture2D("rainTable", rainTableTexture, 1);
            p.BindTexture2D("cloudMap", map.TextureId, 2);
            GL.BindSampler(2, rainCloudSampler);
            // The cloud's own lit colour, beside the map in the game's framebuffer; the map's
            // texture stands in when it is unreadable, and cloudColourOk keeps it unread.
            p.BindTexture2D("cloudColour", rainColourKnown ? map.ColourTextureId : map.TextureId, 3);
            GL.BindSampler(3, rainCloudSampler);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            GL.BindSampler(2, 0);
            GL.BindSampler(3, 0);
            p.Stop();

            // Pass two: rebuilt at full resolution over the primary colour, depth-aware.
            AttachRainFramebuffer(primary);
            GL.Viewport(0, 0, primary.Width, primary.Height);
            // Primary alpha belongs to the later composition; the shafts change RGB only.
            GL.ColorMask(true, true, true, false);
            GL.Enable(EnableCap.Blend);
            GL.BlendEquationSeparate(BlendEquationMode.FuncAdd, BlendEquationMode.FuncAdd);
            GL.BlendFuncSeparate(BlendingFactorSrc.One, BlendingFactorDest.OneMinusSrcAlpha,
                BlendingFactorSrc.One, BlendingFactorDest.OneMinusSrcAlpha);
            p = rainUpsampleProg;
            p.Use();
            p.UniformMatrix("invProjection", rainInvProjection);
            p.BindTexture2D("sceneDepth", primary.DepthTextureId, 0);
            p.BindTexture2D("fogLow", rainLowFog, 1);
            p.BindTexture2D("fogLowDistance", rainLowDistance, 2);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            p.Stop();
            rainOffReason = null;
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            if (ShaderProgramBase.CurrentShaderProgram == rainShaftProg) rainShaftProg!.Stop();
            if (ShaderProgramBase.CurrentShaderProgram == rainUpsampleProg) rainUpsampleProg!.Stop();
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, unpackAlignment);
            GL.BlendEquationSeparate((BlendEquationMode)blendEquationRgb, (BlendEquationMode)blendEquationAlpha);
            GL.BlendFuncSeparate((BlendingFactorSrc)blendSrcRgb, (BlendingFactorDest)blendDstRgb,
                (BlendingFactorSrc)blendSrcAlpha, (BlendingFactorDest)blendDstAlpha);
            if (blend) GL.Enable(EnableCap.Blend); else GL.Disable(EnableCap.Blend);
            if (depthTest) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(depthWrite);
            if (cull) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
            if (scissor) GL.Enable(EnableCap.ScissorTest); else GL.Disable(EnableCap.ScissorTest);
            GL.Viewport(rainViewport[0], rainViewport[1], rainViewport[2], rainViewport[3]);
            GL.ColorMask(rainColorMask[0], rainColorMask[1], rainColorMask[2], rainColorMask[3]);
            GL.BindSampler(2, samplerUnit2);
            GL.BindSampler(3, samplerUnit3);
            GL.ActiveTexture(TextureUnit.Texture3);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit3);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit1);
            GL.ActiveTexture(TextureUnit.Texture2);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit2);
            GL.ActiveTexture((TextureUnit)state.ActiveTexture);
            if (!LodGlStateGuard.TryRestore(rainStateApi, state, out string restoreFailure))
                failure ??= new InvalidOperationException("state restore after rain shafts failed: " + restoreFailure);
            if (incoming != null && ShaderProgramBase.CurrentShaderProgram != incoming)
            {
                incoming.Use();
                if (ReferenceEquals(incoming, prog)) RebindOwnSamplers(prog!);
            }
        }

        if (failure == null) return;
        rainShaftsFailed = true;
        capi.Logger.Error("[Landscapes] rain shafts stopped; they are off for this session instead of "
            + "corrupting later render stages: {0}", failure.Message);
    }

    /// <summary>A world coordinate wrapped onto [0, period), so the shader's noise coordinates stay small.</summary>
    internal static double RainWrap(double value, double period)
    {
        double wrapped = value % period;
        return wrapped < 0 ? wrapped + period : wrapped;
    }

    /// <summary>Inside the state guard: the table's RG texels, linear and clamped, one texel per tile.</summary>
    void UploadRainTable(FarRainTable.Result table)
    {
        GL.ActiveTexture(TextureUnit.Texture0);
        if (rainTableTexture == 0)
        {
            rainTableTexture = GL.GenTexture();
            if (rainTableTexture == 0) throw new InvalidOperationException("the rain table texture was not created");
        }
        GL.BindTexture(TextureTarget.Texture2D, rainTableTexture);
        GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        if (rainTableTextureWidth != table.Width)
        {
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rg8, table.Width, table.Width, 0,
                PixelFormat.Rg, PixelType.UnsignedByte, table.Texels);
            rainTableTextureWidth = table.Width;
        }
        else
        {
            GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, table.Width, table.Width,
                PixelFormat.Rg, PixelType.UnsignedByte, table.Texels);
        }
    }

    /// <summary>Inside the state guard: binds the half-resolution march target, made again when the screen size changes.</summary>
    void EnsureRainLowTarget(int fullWidth, int fullHeight)
    {
        int width = Math.Max(1, (fullWidth + 1) / 2);
        int height = Math.Max(1, (fullHeight + 1) / 2);
        if (rainLowFramebuffer == 0) rainLowFramebuffer = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, rainLowFramebuffer);
        if (rainLowFog != 0 && width == rainLowWidth && height == rainLowHeight) return;

        if (rainLowFog != 0) GL.DeleteTexture(rainLowFog);
        if (rainLowDistance != 0) GL.DeleteTexture(rainLowDistance);
        GL.ActiveTexture(TextureUnit.Texture0);
        rainLowFog = LowTexture(PixelInternalFormat.Rgba16f, PixelFormat.Rgba);
        rainLowDistance = LowTexture(PixelInternalFormat.R32f, PixelFormat.Red);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, rainLowFog, 0);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment1,
            TextureTarget.Texture2D, rainLowDistance, 0);
        GL.DrawBuffers(2, new[] { DrawBuffersEnum.ColorAttachment0, DrawBuffersEnum.ColorAttachment1 });
        FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("half-resolution rain shaft target incomplete: " + status);
        rainLowWidth = width;
        rainLowHeight = height;

        int LowTexture(PixelInternalFormat internalFormat, PixelFormat format)
        {
            int texture = GL.GenTexture();
            if (texture == 0) throw new InvalidOperationException("a half-resolution rain shaft texture was not created");
            GL.BindTexture(TextureTarget.Texture2D, texture);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            GL.TexImage2D(TextureTarget.Texture2D, 0, internalFormat, width, height, 0, format,
                PixelType.Float, IntPtr.Zero);
            return texture;
        }
    }

    void AttachRainFramebuffer(FrameBufferRef primary)
    {
        if (rainFramebuffer == 0) rainFramebuffer = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, rainFramebuffer);
        int color = primary.ColorTextureIds[0];
        // Every frame: the engine can recreate its target under the same name.
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, color, 0);
        if (rainAttachedColor == color) return;
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
        FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("rain shaft framebuffer incomplete: " + status);
        rainAttachedColor = color;
    }
}
