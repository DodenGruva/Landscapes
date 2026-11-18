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

    readonly Vec2f rainOriginXZ = new(), rainCloudOriginXZ = new();
    WeatherSystemClient? rainWeather;

    /// <summary>Set from the config and `.dlclouds rain`.</summary>
    public bool RainShaftsEnabled { get; set; } = true;

    /// <summary>What `.dlclouds` says about the shafts.</summary>
    internal string RainShaftsStatus
    {
        get
        {
            if (rainShaftsFailed) return "rain columns stopped after an error this session (the client log says what)";
            if (!RainShaftsEnabled) return "rain columns off";
            if (rainOffReason != null) return $"rain columns on but not drawing: {rainOffReason}";
            FarRainTable.Result? latest = rainTable.Latest;
            return latest is { } table
                ? $"opaque rain columns enabled for {table.RainyTiles} raining tiles"
                : "opaque rain columns enabled";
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
        rainShaderOk = rainShaftProg.Compile();
        // A reload is a fresh chance.
        rainShaftsFailed = false;
        if (!rainShaderOk)
            capi.Logger.Error(
                "[Landscapes] the rain column shader failed to compile; rain columns stay off and "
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
        if (rainTableTexture != 0) GL.DeleteTexture(rainTableTexture);
        if (rainFramebuffer != 0) GL.DeleteFramebuffer(rainFramebuffer);
        if (rainVao != 0) GL.DeleteVertexArray(rainVao);
        rainVao = rainFramebuffer = rainTableTexture = rainTableTextureWidth = 0;
        rainAttachedColor = -1;
        rainTable.Reset();
    }

    void DrawRainShafts(float _)
    {
        if (rainShaftsFailed || !RainShaftsEnabled) return;
        if (!rainShaderOk || rainShaftProg == null || rainShaftProg.LoadError)
        {
            rainOffReason = "its shader did not compile";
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
            if (upload) UploadRainTable(table);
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
            rainOriginXZ.X = (float)(current.OriginTileX * (double)FarRainTable.TileBlocks - cam.X);
            rainOriginXZ.Y = (float)(current.OriginTileZ * (double)FarRainTable.TileBlocks - cam.Z);
            p.Uniform("rainOrigin", rainOriginXZ);
            p.Uniform("rainTileBlocks", (float)FarRainTable.TileBlocks);
            p.Uniform("rainParity", (current.OriginTileX ^ current.OriginTileZ) & 1);
            rainCloudOriginXZ.X = map.OriginX;
            rainCloudOriginXZ.Y = map.OriginZ;
            p.Uniform("cloudOrigin", rainCloudOriginXZ);
            p.Uniform("cloudTileBlocks", map.TileSize);
            p.Uniform("cloudLevel", map.CloudLevel);
            p.BindTexture2D("sceneDepth", primary.DepthTextureId, 0);
            p.BindTexture2D("rainTable", rainTableTexture, 1);
            p.BindTexture2D("cloudMap", map.TextureId, 2);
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

    /// <summary>Inside the state guard: the table's RG texels, unfiltered and clamped, one texel per tile.</summary>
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
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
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
