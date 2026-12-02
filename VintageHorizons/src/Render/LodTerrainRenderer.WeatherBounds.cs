using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    public enum WeatherGroupSkipMode
    {
        Auto,
        On,
        Off
    }

    const int WeatherGroupSize = 8;
    const int WeatherGroupsUnit = 10, WeatherBoundsUnit = 11;
    IShaderProgram? weatherBoundsProgram;
    int weatherGroupsFramebuffer, weatherBoundsFramebuffer;
    int weatherGroupsTexture, weatherBoundsTexture, weatherGroupsSize;
    int weatherBoundsCloudMap, weatherBoundsCloudWidth;
    long weatherBoundsFrame = -2;

    /// <summary>Live A/B control for ordered-weather 8x8 empty-group skipping (<c>.dlclouds groupskip</c>).</summary>
    public WeatherGroupSkipMode WeatherGroupSkip { get; set; } = WeatherGroupSkipMode.Auto;

    bool CloudShadowBoundsReady => HasCloudShadowBounds(cloudShadow, CloudShadowSourceFrame);

    bool HasCloudShadowBounds(FarCloudShadows.Frame source, long sourceFrame) => weatherBoundsTexture != 0
        && weatherBoundsCloudMap == source.TextureId && weatherBoundsCloudWidth == source.Width
        && weatherBoundsFrame == sourceFrame;

    // Decides whether ordered precipitation skips dry 8x8 groups. Clouds-only (field == null)
    // always binds weatherGroups because lodprecipitationclouds.fsh declares VH_WEATHER_GROUPS 1.
    // Auto enables skipping when <= 60% of 8x8 rain-table groups are wet. This is a conservative
    // lower bound anchored to the paired RTX 3060 Ti A/B at 57.8% wet groups / 27.7% wet tiles
    // (-10.2% half-trace time); the true upper break-even point and non-NVIDIA (AMD wave64)
    // behavior remain unmeasured. On/Off force the switch for live A/B measurement.
    internal static bool ResolveWeatherGroupSkipping(
        WeatherGroupSkipMode mode,
        FarRainTable.Result? field)
    {
        if (field == null) return true;
        if (mode == WeatherGroupSkipMode.On) return true;
        if (mode == WeatherGroupSkipMode.Off) return false;
        return field.TotalGroups == 0
            || field.PrecipitatingGroups * 5L <= field.TotalGroups * 3L;
    }

    bool LoadWeatherBounds()
    {
        (weatherBoundsProgram as IDisposable)?.Dispose();
        weatherBoundsProgram = NewTaaProgram("lodweatherbounds");
        return weatherBoundsProgram.Compile();
    }

    void ReleaseWeatherBounds()
    {
        (weatherBoundsProgram as IDisposable)?.Dispose();
        weatherBoundsProgram = null;
        if (weatherGroupsFramebuffer != 0) GL.DeleteFramebuffer(weatherGroupsFramebuffer);
        if (weatherBoundsFramebuffer != 0) GL.DeleteFramebuffer(weatherBoundsFramebuffer);
        if (weatherGroupsTexture != 0) GL.DeleteTexture(weatherGroupsTexture);
        if (weatherBoundsTexture != 0) GL.DeleteTexture(weatherBoundsTexture);
        weatherGroupsFramebuffer = weatherBoundsFramebuffer = 0;
        weatherGroupsTexture = weatherBoundsTexture = weatherGroupsSize = 0;
        weatherBoundsCloudMap = weatherBoundsCloudWidth = 0;
        weatherBoundsFrame = -2;
    }

    // Both reductions read this frame's published maps on the GPU. A camera move or weather
    // update cannot use an older answer, and no GPU read-back enters the render loop.
    void DrawWeatherBounds(FarCloudShadows.Frame frame, bool hasWeather, int engineFramebuffer)
    {
        IShaderProgram bounds = weatherBoundsProgram!;
        GL.GetInteger(GetPName.Viewport, rainViewport);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        bool blend = GL.IsEnabled(IndexedEnableCap.Blend, 0);
        try
        {
            if (blend) GL.Disable(IndexedEnableCap.Blend, 0);
            if (scissor) GL.Disable(EnableCap.ScissorTest);
            int groups = (frame.Width + WeatherGroupSize - 1) / WeatherGroupSize;
            if (weatherGroupsSize != groups)
            {
                GL.ActiveTexture(TextureUnit.Texture2);
                SetWeatherBoundsTarget(ref weatherGroupsFramebuffer, ref weatherGroupsTexture, groups);
                if (weatherBoundsFramebuffer == 0)
                    SetWeatherBoundsTarget(ref weatherBoundsFramebuffer, ref weatherBoundsTexture, 1);
                weatherGroupsSize = groups;
            }

            bounds.Use();
            bounds.Uniform("cloudOrigin", rainCloudOriginXZ);
            bounds.Uniform("rainOrigin", rainOriginXZ);
            bounds.Uniform("cloudTileBlocks", frame.TileSize);
            bounds.Uniform("rainTileBlocks", (float)FarRainTable.TileBlocks);
            bounds.Uniform("cloudLevel", frame.CloudLevel);
            bounds.Uniform("windSlant", orderedWind);
            bounds.Uniform("hasWeather", hasWeather ? 1 : 0);
            bounds.BindTexture2D("cloudMap", frame.TextureId, 0);
            bounds.BindTexture2D("rainTable", hasWeather ? rainTableTexture : frame.TextureId, 1);
            bounds.BindTexture2D("groupBounds", frame.TextureId, 2);
            bounds.Uniform("reduceBounds", 0);
            DrawWeatherBoundsTarget(weatherGroupsFramebuffer, groups);

            bounds.BindTexture2D("groupBounds", weatherGroupsTexture, 2);
            bounds.Uniform("reduceBounds", 1);
            DrawWeatherBoundsTarget(weatherBoundsFramebuffer, 1);
            weatherBoundsCloudMap = frame.TextureId;
            weatherBoundsCloudWidth = frame.Width;
            weatherBoundsFrame = frameCounter;
        }
        finally
        {
            if (ShaderProgramBase.CurrentShaderProgram == bounds) bounds.Stop();
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, engineFramebuffer);
            GL.Viewport(rainViewport[0], rainViewport[1], rainViewport[2], rainViewport[3]);
            if (blend) GL.Enable(IndexedEnableCap.Blend, 0);
            if (scissor) GL.Enable(EnableCap.ScissorTest);
        }
    }

    static void SetWeatherBoundsTarget(ref int framebuffer, ref int texture, int size)
    {
        if (framebuffer == 0) framebuffer = GL.GenFramebuffer();
        if (framebuffer == 0) throw new InvalidOperationException("could not create weather bounds framebuffer");
        if (texture == 0) texture = GL.GenTexture();
        if (texture == 0) throw new InvalidOperationException("could not create weather bounds texture");
        GL.BindTexture(TextureTarget.Texture2D, texture);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, 0);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32f, size, size, 0,
            PixelFormat.Rgba, PixelType.Float, IntPtr.Zero);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, framebuffer);
        GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, texture, 0);
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        if (GL.CheckFramebufferStatus(FramebufferTarget.DrawFramebuffer) != FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("weather bounds framebuffer incomplete");
    }

    static void DrawWeatherBoundsTarget(int framebuffer, int size)
    {
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, framebuffer);
        GL.Viewport(0, 0, size, size);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
    }
}
