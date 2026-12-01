using HarmonyLib;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// Draws a solid debug column over each raining weather cell under the cloud map.
/// </summary>
public partial class LodTerrainRenderer
{
    // Above the seam fog so the diagnostic colours remain solid.
    internal const double RainShaftsAfterOitOrder = 1.05;

    IShaderProgram? rainShaftProg;
    bool rainShaderOk;
    int orderedGroundSampler = -1, columnsGroundSampler = -1;
    bool rainShaftsFailed;
    string? rainOffReason = "nothing has been drawn yet";
    BeforeStageRenderer? rainStageRenderer;
    readonly FarRainTable rainTable = new();
    readonly LodOpenGlStateApi rainStateApi = new();
    readonly float[] rainInvProjection = new float[16];
    readonly float[] rainInvView = new float[16];
    readonly int[] rainViewport = new int[4];
    readonly bool[] rainColorMask = new bool[4];
    int rainVao;
    int rainFramebuffer, rainAttachedColor = -1;
    int rainTableTexture, rainTableTextureWidth;
    int rainLinearTexture, rainLinearTextureWidth;
    byte[]? rainLinearScratch;

    readonly Vec2f rainOriginXZ = new(), rainCloudOriginXZ = new();
    object? rainFieldMap;
    bool rainFieldFailed;
    WeatherSystemClient? rainWeather;
    readonly BlockPos rainSamplePos = new(0);
    System.Func<int, int, FarRainTable.Input>? readRainInput;
    FarRainTable.Result? uploadedRain;
    FarRainTable.Result? displayedRain;
    internal FarRainTable.Result? WeatherField => rainTable.Latest;
    internal bool RainFieldDisplayed => RainColumnsEnabled && !rainShaftsFailed
        && displayedRain != null && ReferenceEquals(displayedRain, WeatherField);
    static readonly System.Reflection.FieldInfo? WeatherRegionGate =
        AccessTools.Field(typeof(WeatherSystemBase), "weatherSimByMapRegionLock");
    object? weatherRegionGate;

    /// <summary>Set from the config and `.dlclouds rain`.</summary>
    public bool RainShaftsEnabled { get; set; } = true;
    internal int RainReachBlocks { get; set; } = FarRainTable.DefaultReachBlocks;

    /// <summary>Session-only visual diagnostic, set by `.dlclouds columns`.</summary>
    internal bool RainColumnsEnabled { get; set; }
    internal bool DrawsFallingPrecipitation => OrderedWeatherEnabled && RainShaftsEnabled
        && RainReachBlocks > 0 && !RainColumnsEnabled;

    /// <summary>What `.dlclouds` reports about the selected renderer and column diagnostic.</summary>
    internal string RainShaftsStatus
    {
        get
        {
            string volume = OrderedWeatherEnabled
                ? "ordered clouds: " + (FarClouds.Enabled ? DescribeOrderedWeather() : "Far Clouds is off")
                : "game's volumetric clouds selected";
            volume += RainShaftsEnabled && RainReachBlocks > 0
                ? $"; precipitation reach {RainReachBlocks} blocks" : "; falling precipitation off";
            if (!RainColumnsEnabled) return volume;
            if (rainShaftsFailed) return volume + "; rain columns stopped after a render error";
            if (rainOffReason != null) return volume + $"; rain columns on but not drawing: {rainOffReason}";
            return volume + $"; rain columns enabled for {rainTable.Latest?.RainyTiles ?? 0} raining tiles";
        }
    }

    FarRainTable.Input ReadRainInput(int x, int z)
    {
        var blocks = capi.World.BlockAccessor;
        int y = capi.World.SeaLevel;
        var height = FarRainTable.HeightSource.SeaLevel;
        var climate = FarRainTable.ClimateSource.Estimated;
        float temperature = 0f, rainfall = 0f;
        var type = EnumPrecipitationType.Auto;
        float threshold = FarRainTable.DefaultSnowThreshold;
        bool typeKnown = false;
        if ((uint)x >= blocks.MapSizeX || (uint)z >= blocks.MapSizeZ)
            return new(y, height, climate, temperature, rainfall, type, threshold, typeKnown);

        const int chunk = VanillaReadinessMask.ChunkBlocks;
        ushort[]? rainMap = blocks.GetMapChunk(x / chunk, z / chunk)?.RainHeightMap;
        int index = z % chunk * chunk + x % chunk;
        if (rainMap != null && index < rainMap.Length && rainMap[index] < blocks.MapSizeY)
        {
            y = rainMap[index];
            height = FarRainTable.HeightSource.VanillaRainMap;
        }
        else if (TryCachedRainHeight(x, z, out int cached))
        {
            y = cached;
            height = FarRainTable.HeightSource.CachedTerrain;
        }

        if (LodClimateProbe.HasClimate(blocks, x, z))
        {
            rainSamplePos.Set(x, y, z);
            if (blocks.GetClimateAt(rainSamplePos, EnumGetClimateMode.WorldGenValues) is { } land)
            {
                climate = FarRainTable.ClimateSource.VanillaMap;
                temperature = land.Temperature;
                rainfall = land.Rainfall;
            }
        }
        if (weatherRegionGate != null && rainWeather is { } weather)
        {
            int size = blocks.RegionSize;
            long key = weather.MapRegionIndex2D(x / size, z / size);
            lock (weatherRegionGate)
            {
                if (weather.weatherSimByMapRegion.TryGetValue(key, out var region)
                    && region.IsInitialized && !region.IsDummy && region.CurWeatherEvent != null)
                {
                    type = region.CurWeatherEvent.State.PrecType;
                    threshold = region.weatherData.snowThresholdTemp;
                    typeKnown = true;
                }
            }
        }
        return new(y, height, climate, temperature, rainfall, type, threshold, typeKnown);
    }

    bool TryCachedRainHeight(int x, int z, out int height)
    {
        const byte excluded = LodPaletteEntry.FlagCutout | LodPaletteEntry.FlagThin
            | LodPaletteEntry.FlagSkip | LodPaletteEntry.FlagSnowLayer;
        for (int level = 0; level <= LodWorld.MaxLevel; level++)
        {
            int span = LodSection.SectionBlocks << level;
            int step = LodWorld.ColumnStepBlocks(level);
            if (!world.Sections.TryGetValue(LodWorld.SectionKey(level, x / span, z / span), out var section))
                continue;
            int col = LodSection.ColumnIndex(x % span / step, z % span / step);
            if (!section.Captured[col]) continue;
            foreach (ulong run in section.ColumnRuns(col))
            {
                if ((section.Palette[LodSection.RunPaletteId(run)].Flags & excluded) != 0) continue;
                // Runs are top-down and their upper endpoint is exclusive.
                height = LodSection.RunYTop(run) - 1;
                return true;
            }
            break;
        }
        height = 0;
        return false;
    }

    void LoadRainShaftShaders()
    {
        rainShaftProg = NewTaaProgram("lodrainshafts");
        columnsGroundSampler = rainShaftProg.Compile() ? PrecipitationGroundSampler(rainShaftProg) : -1;
        rainShaderOk = columnsGroundSampler >= 0;
        // A reload is a fresh chance.
        rainShaftsFailed = false;
        rainFieldFailed = false;
        LoadOrderedWeatherShader();
        LoadCloudShadowProjection();
        if (!rainShaderOk)
            capi.Logger.Error(
                "[Landscapes] the rain column shader or its ground sampler could not initialize; rain columns stay off.");
    }

    void RegisterRainShaftStage()
    {
        rainStageRenderer = new BeforeStageRenderer(DrawRainShafts, RainShaftsAfterOitOrder, "rainshafts");
        capi.Event.RegisterRenderer(rainStageRenderer, EnumRenderStage.AfterOIT, "dodenslandscapes-rainshafts");
        RegisterOrderedWeather();
        RegisterCloudShadowProjection();
    }

    void UnregisterRainShaftStage()
    {
        UnregisterCloudShadowProjection();
        UnregisterOrderedWeather();
        if (rainStageRenderer != null)
        {
            capi.Event.UnregisterRenderer(rainStageRenderer, EnumRenderStage.AfterOIT);
            rainStageRenderer = null;
        }
        if (rainTableTexture != 0) GL.DeleteTexture(rainTableTexture);
        if (rainLinearTexture != 0) GL.DeleteTexture(rainLinearTexture);
        if (rainFramebuffer != 0) GL.DeleteFramebuffer(rainFramebuffer);
        if (rainVao != 0) GL.DeleteVertexArray(rainVao);
        ReleasePrecipitationGround();
        rainVao = rainFramebuffer = rainTableTexture = rainTableTextureWidth = 0;
        rainLinearTexture = rainLinearTextureWidth = 0;
        rainLinearScratch = null;
        rainAttachedColor = -1;
        ResetRainField();
    }

    void ResetRainField()
    {
        RainClouds.ReleaseWeatherField(rainTable);
        rainFieldMap = null;
        rainWeather = null;
        weatherRegionGate = null;
        uploadedRain = null;
        displayedRain = null;
        rainTable.Reset();
    }

    void DrawRainShafts(float _)
    {
        var timing = LodHitchMarks.Enter("vs:before rain columns", "dl:rain-columns");
        try { DrawRainColumns(); }
        finally { timing.Leave(); }
    }

    void DrawRainColumns()
    {
        displayedRain = null;
        EntityPlayer? player = capi.World?.Player?.Entity;
        if (player == null)
        {
            if (rainFieldMap != null) ResetRainField();
            rainOffReason = "the game is not drawing a world";
            return;
        }
        IClientWorldAccessor world = capi.World!;
        Vec3d cam = player.CameraPos;
        FarCloudShadows.Frame map = FarCloudShadows.ReadMap(capi, cam, out object? cloudMap, out string? mapReason);
        if (!map.On || cloudMap == null)
        {
            if (rainFieldMap != null) ResetRainField();
            rainOffReason = mapReason ?? "the game's cloud map is not available";
            return;
        }

        if (rainFieldFailed) return;
        if (!ReferenceEquals(rainFieldMap, cloudMap))
        {
            ResetRainField();
            rainFieldMap = cloudMap;
            RainClouds.UseWeatherField(cloudMap, rainTable);
        }
        if (rainWeather == null)
        {
            rainWeather = capi.ModLoader.GetModSystem<WeatherSystemClient>();
            if (rainWeather == null) return;
            weatherRegionGate = WeatherRegionGate?.GetValue(rainWeather);
        }
        try
        {
            // Include the edge cells the cloud tiles can drift into between wind rollovers.
            rainTable.Update(capi.ElapsedMilliseconds, currentWorldEpoch(),
                FarRainTable.Grid.Around(cam.X, cam.Z, map.Width + 4), rainWeather,
                CloudClimateSnapshot.Current, world.Calendar.TotalDays, world.SeaLevel,
                readRainInput ??= ReadRainInput);
        }
        catch (Exception e)
        {
            ResetRainField();
            rainFieldFailed = true;
            rainOffReason = "weather sampling stopped after an error";
            capi.Logger.Warning("[Landscapes] rain weather sampling stopped: {0}", e.Message);
            return;
        }
        if (rainTable.Latest is not { } current)
        {
            uploadedRain = null;
            rainOffReason = "working out where it rains";
            return;
        }
        if (!RainColumnsEnabled)
        {
            rainOffReason = "diagnostic is off";
            return;
        }
        if (RainReachBlocks == 0)
        {
            rainOffReason = "Rain reach is off";
            return;
        }
        if (rainShaftsFailed) return;
        if (!rainShaderOk || rainShaftProg == null || rainShaftProg.LoadError)
        {
            rainOffReason = "its shader did not compile";
            return;
        }
        FrameBufferRef? primary = PrimaryFrameBuffer();
        if (primary == null)
        {
            rainOffReason = "the game is not drawing a world";
            return;
        }
        if (current.RainyTiles == 0)
        {
            displayedRain = current; // An empty field is displayed without drawing any columns.
            rainOffReason = "no rain falls under the far clouds";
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
        var incomingGround = CapturePrecipitationGroundBinding();
        GL.ActiveTexture((TextureUnit)state.ActiveTexture);
        IShaderProgram? incoming = ShaderProgramBase.CurrentShaderProgram;
        bool depthTest = GL.IsEnabled(EnableCap.DepthTest);
        bool depthWrite = GL.GetBoolean(GetPName.DepthWritemask);
        bool blend = GL.IsEnabled(EnableCap.Blend);
        bool cull = GL.IsEnabled(EnableCap.CullFace);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        int unpackAlignment = GL.GetInteger(GetPName.UnpackAlignment);
        GL.GetInteger(GetPName.Viewport, rainViewport);
        GL.GetBoolean(GetPName.ColorWritemask, rainColorMask);
        Exception? failure = null;
        try
        {
            incoming?.Stop();
            if (!ReferenceEquals(uploadedRain, current))
            {
                UploadRainTable(current);
                uploadedRain = current;
            }
            if (rainTableTexture == 0) return;
            if (rainVao == 0) rainVao = GL.GenVertexArray();
            AttachRainFramebuffer(primary);
            GL.Viewport(0, 0, primary.Width, primary.Height);
            GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(false);
            GL.Disable(EnableCap.CullFace);
            GL.Disable(EnableCap.ScissorTest);
            GL.Disable(EnableCap.Blend);
            // Primary alpha belongs to the later composition.
            GL.ColorMask(true, true, true, false);
            GL.BindVertexArray(rainVao);

            IShaderProgram p = rainShaftProg;
            p.Use();
            p.UniformMatrix("invProjection", rainInvProjection);
            p.UniformMatrix("invView", rainInvView);
            p.Uniform("cameraY", (float)cam.Y);
            rainOriginXZ.X = (float)(current.Grid.OriginTileX * (double)FarRainTable.TileBlocks - cam.X);
            rainOriginXZ.Y = (float)(current.Grid.OriginTileZ * (double)FarRainTable.TileBlocks - cam.Z);
            p.Uniform("rainOrigin", rainOriginXZ);
            p.Uniform("rainTileBlocks", (float)FarRainTable.TileBlocks);
            p.Uniform("rainParity", (current.Grid.OriginTileX ^ current.Grid.OriginTileZ) & 1);
            rainCloudOriginXZ.X = map.OriginX;
            rainCloudOriginXZ.Y = map.OriginZ;
            p.Uniform("cloudOrigin", rainCloudOriginXZ);
            p.Uniform("cloudTileBlocks", map.TileSize);
            p.Uniform("cloudLevel", map.CloudLevel);
            p.BindTexture2D("sceneDepth", primary.DepthTextureId, 0);
            p.BindTexture2D("rainTable", rainTableTexture, 1);
            p.BindTexture2D("cloudMap", map.TextureId, 2);
            BindPrecipitationGround(p, columnsGroundSampler, cam);
            BindPrecipitationHandoff(p, cam, player);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            p.Stop();
            rainOffReason = null;
            displayedRain = current;
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            if (ShaderProgramBase.CurrentShaderProgram == rainShaftProg) rainShaftProg!.Stop();
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, unpackAlignment);
            if (blend) GL.Enable(EnableCap.Blend); else GL.Disable(EnableCap.Blend);
            if (depthTest) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(depthWrite);
            if (cull) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
            if (scissor) GL.Enable(EnableCap.ScissorTest); else GL.Disable(EnableCap.ScissorTest);
            GL.Viewport(rainViewport[0], rainViewport[1], rainViewport[2], rainViewport[3]);
            GL.ColorMask(rainColorMask[0], rainColorMask[1], rainColorMask[2], rainColorMask[3]);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit1);
            RestorePrecipitationGroundBinding(incomingGround);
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
        capi.Logger.Error("[Landscapes] rain columns stopped; they are off for this session instead of "
            + "corrupting later render stages: {0}", failure.Message);
    }

    /// <summary>A world coordinate wrapped onto [0, period) for terrain-shadow sampling.</summary>
    internal static double RainWrap(double value, double period)
    {
        double wrapped = value % period;
        return wrapped < 0 ? wrapped + period : wrapped;
    }

    /// <summary>Red is precipitation amount and green is the type code, with ineligible cells coded dry.</summary>
    /// The ground under far weather uploads it before terrain draws, so unit 0's texture, the active
    /// unit and the unpack alignment are put back as they were.
    unsafe void UploadRainTable(FarRainTable.Result table)
    {
        int activeUnit = GL.GetInteger(GetPName.ActiveTexture);
        GL.ActiveTexture(TextureUnit.Texture0);
        int incomingTexture = GL.GetInteger(GetPName.TextureBinding2D);
        int incomingUnpack = GL.GetInteger(GetPName.UnpackAlignment);
        bool validateUpload = rainTableTexture == 0 || rainLinearTexture == 0
            || rainTableTextureWidth != table.Grid.Width || rainLinearTextureWidth != table.Grid.Width
            || precipitationErrorChecksLeft > 0;
        try
        {
            if (validateUpload)
                DrainPendingGlErrors("before rain table upload", ref precipitationReportedPendingError);
            UploadRainTableTexels(table);
            if (validateUpload)
            {
                ErrorCode uploadError = GL.GetError();
                if (uploadError != ErrorCode.NoError)
                {
                    rainTableTextureWidth = 0;
                    rainLinearTextureWidth = 0;
                    throw new InvalidOperationException("rain table upload failed: " + uploadError);
                }
            }
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, incomingTexture);
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, incomingUnpack);
            GL.ActiveTexture((TextureUnit)activeUnit);
        }
    }

    unsafe void UploadRainTableTexels(FarRainTable.Result table)
    {
        if (rainTableTexture == 0)
        {
            rainTableTexture = GL.GenTexture();
            if (rainTableTexture == 0) throw new InvalidOperationException("the rain table texture was not created");
        }
        GL.BindTexture(TextureTarget.Texture2D, rainTableTexture);
        GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        int width = table.Grid.Width;
        fixed (byte* texels = table.Texels)
        {
            if (rainTableTextureWidth != width)
            {
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rg8, width, width, 0,
                    PixelFormat.Rg, PixelType.UnsignedByte, (IntPtr)texels);
                rainTableTextureWidth = width;
            }
            else
            {
                GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, width, width,
                    PixelFormat.Rg, PixelType.UnsignedByte, (IntPtr)texels);
            }
        }
        UploadRainLinearTexels(table);
    }

    static readonly float[] RainLinearBorder = [0f, 0f, 0f, 0f];

    /// <summary>Hardware-linear RGBA8 companion for the volumetric precipitation pass:
    /// R = rain, G = snow, B = hail (0 or 255), A = wet amount (0 on dry cells).</summary>
    unsafe void UploadRainLinearTexels(FarRainTable.Result table)
    {
        if (rainLinearTexture == 0)
        {
            rainLinearTexture = GL.GenTexture();
            if (rainLinearTexture == 0) throw new InvalidOperationException("the linear rain texture was not created");
        }
        ReadOnlySpan<byte> source = table.Texels;
        int cells = source.Length / 2;
        if (rainLinearScratch == null || rainLinearScratch.Length != cells * 4)
            rainLinearScratch = new byte[cells * 4];
        byte[] linear = rainLinearScratch;
        for (int i = 0; i < cells; i++)
        {
            byte amt = source[2 * i];
            byte code = source[2 * i + 1];
            int dst = 4 * i;
            if (code == 0)
            {
                linear[dst] = 0;
                linear[dst + 1] = 0;
                linear[dst + 2] = 0;
                linear[dst + 3] = 0;
            }
            else
            {
                linear[dst] = code == (byte)FarRainTable.PrecipitationCode.Rain ? (byte)255 : (byte)0;
                linear[dst + 1] = code == (byte)FarRainTable.PrecipitationCode.Snow ? (byte)255 : (byte)0;
                linear[dst + 2] = code == (byte)FarRainTable.PrecipitationCode.Hail ? (byte)255 : (byte)0;
                linear[dst + 3] = amt > 0 ? amt : (byte)1;
            }
        }
        GL.BindTexture(TextureTarget.Texture2D, rainLinearTexture);
        GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        int width = table.Grid.Width;
        fixed (byte* texels = linear)
        {
            if (rainLinearTextureWidth != width)
            {
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToBorder);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToBorder);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBorderColor, RainLinearBorder);
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, width, width, 0,
                    PixelFormat.Rgba, PixelType.UnsignedByte, (IntPtr)texels);
                rainLinearTextureWidth = width;
            }
            else
            {
                GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, width, width,
                    PixelFormat.Rgba, PixelType.UnsignedByte, (IntPtr)texels);
            }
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
            throw new InvalidOperationException("rain column framebuffer incomplete: " + status);
        rainAttachedColor = color;
    }
}
