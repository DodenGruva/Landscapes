using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// Distant lightning's bolts (owner, 2026-11-23; 0.5.3-dev.84): beyond the game's own weather, a share
/// of strokes ends in a bolt from the cloud base to the ground. The game's bolt is a line a block wide,
/// under a pixel a few kilometres out; ours is a ribbon at least a few pixels wide, a white core in a
/// soft glow, so it reads at any distance. Drawn after the transparent pass, added to the scene,
/// and hidden behind nearer land by the scene's depth (the far plane already reaches the cached
/// terrain). Nearer rain or cloud does not dim it yet.
/// </summary>
public partial class LodTerrainRenderer
{
    // After the rain diagnostic columns, above the seam fog.
    internal const double LightningBoltsAfterOitOrder = 1.06;

    /// <summary>Half the ribbon's width in screen pixels, glow included.</summary>
    const float BoltHalfWidthPixels = 3.5f;

    const int BoltFloatsPerVertex = 5;
    const int MaxBoltVertices = 6 * 512;

    IShaderProgram? boltProgram;
    bool boltShaderOk;
    bool boltsFailed;
    BeforeStageRenderer? boltStageRenderer;
    int boltVao, boltVbo;
    readonly float[] boltVertices = new float[MaxBoltVertices * BoltFloatsPerVertex];
    readonly List<StormLightning.BoltSegment> boltPath = new();
    readonly float[] boltInvProjection = new float[16];
    readonly float[] boltInvView = new float[16];
    readonly int[] boltViewport = new int[4];
    readonly bool[] boltColorMask = new bool[4];
    readonly Vec3f boltColour = new(0.85f, 0.9f, 1f);

    // dev.98: the cloud map our cloud pass drew from this frame, so a bolt goes into the cloud at its
    // underside (owner's 18:53 shot: its top showed through the cloud up to the cloud level).
    FarCloudShadows.Frame boltCloudFrame;
    double boltCloudCameraX, boltCloudCameraZ;
    long boltCloudFrameMs = long.MinValue;
    readonly Vec2f cloudMapOrigin = new();

    void RememberBoltCloudFrame(FarCloudShadows.Frame frame, Vec3d camera)
    {
        boltCloudFrame = frame;
        boltCloudCameraX = camera.X;
        boltCloudCameraZ = camera.Z;
        boltCloudFrameMs = capi.ElapsedMilliseconds;
    }

    /// <summary>The cloud map our cloud pass drew this frame, for passes laid over the scene after it (the bolts,
    /// the seam fog since dev.99), with its corner relative to <paramref name="cam"/>; false when it has not drawn lately.</summary>
    bool CloudMapThisFrame(Vec3d cam, out FarCloudShadows.Frame frame)
    {
        frame = boltCloudFrame;
        if (!frame.On || frame.TextureId == 0 || capi.ElapsedMilliseconds - boltCloudFrameMs > 250) return false;
        // The map's origin was taken against the cloud pass's camera; the same frame's, but say it exactly.
        cloudMapOrigin.X = (float)(frame.OriginX + (boltCloudCameraX - cam.X));
        cloudMapOrigin.Y = (float)(frame.OriginZ + (boltCloudCameraZ - cam.Z));
        return true;
    }

    void LoadLightningBoltShader()
    {
        (boltProgram as IDisposable)?.Dispose();
        boltProgram = NewTaaProgram("lodlightningbolt");
        boltShaderOk = boltProgram.Compile();
        boltsFailed = false;
        if (!boltShaderOk) capi.Logger.Warning("[Landscapes] the lightning bolt shader did not compile; bolts stay off.");
    }

    void RegisterLightningBoltStage()
    {
        boltStageRenderer = new BeforeStageRenderer(DrawLightningBolts, LightningBoltsAfterOitOrder, "lightningbolts");
        capi.Event.RegisterRenderer(boltStageRenderer, EnumRenderStage.AfterOIT, "dodenslandscapes-lightningbolts");
    }

    void UnregisterLightningBoltStage()
    {
        if (boltStageRenderer != null)
        {
            capi.Event.UnregisterRenderer(boltStageRenderer, EnumRenderStage.AfterOIT);
            boltStageRenderer = null;
        }
        if (boltVbo != 0) GL.DeleteBuffer(boltVbo);
        if (boltVao != 0) GL.DeleteVertexArray(boltVao);
        boltVbo = boltVao = 0;
        (boltProgram as IDisposable)?.Dispose();
        boltProgram = null;
    }

    void DrawLightningBolts(float _)
    {
        if (boltsFailed || lightningBoltCount == 0 || !boltShaderOk
            || boltProgram is not { LoadError: false, Disposed: false } p) return;
        EntityPlayer? player = capi.World?.Player?.Entity;
        FrameBufferRef? primary = PrimaryFrameBuffer();
        if (player == null || primary == null) return;

        Vec3d cam = player.CameraPos;
        float[] projection = capi.Render.CurrentProjectionMatrix;
        float[] view = capi.Render.CameraMatrixOriginf;
        if (Mat4f.Invert(boltInvProjection, projection) == null || Mat4f.Invert(boltInvView, view) == null) return;
        int vertices = BuildBoltVertices(cam, primary.Height, projection[5]);
        if (vertices == 0) return;

        var timing = LodHitchMarks.Enter("vs:afteroit lightning bolts", "dl:lightning-bolts");
        LodGlStateSnapshot state = LodGlStateGuard.Capture(rainStateApi,
            LodGlStateMask.Program | LodGlStateMask.Framebuffers | LodGlStateMask.Texture2DUnit0
            | LodGlStateMask.VertexArray);
        IShaderProgram? incoming = ShaderProgramBase.CurrentShaderProgram;
        bool depthTest = GL.IsEnabled(EnableCap.DepthTest);
        bool depthWrite = GL.GetBoolean(GetPName.DepthWritemask);
        bool blend = GL.IsEnabled(EnableCap.Blend);
        bool cull = GL.IsEnabled(EnableCap.CullFace);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        int srcRgb = GL.GetInteger(GetPName.BlendSrcRgb), dstRgb = GL.GetInteger(GetPName.BlendDstRgb);
        int srcAlpha = GL.GetInteger(GetPName.BlendSrcAlpha), dstAlpha = GL.GetInteger(GetPName.BlendDstAlpha);
        int eqRgb = GL.GetInteger(GetPName.BlendEquationRgb), eqAlpha = GL.GetInteger(GetPName.BlendEquationAlpha);
        int arrayBuffer = GL.GetInteger(GetPName.ArrayBufferBinding);
        GL.GetInteger(GetPName.Viewport, boltViewport);
        GL.GetBoolean(GetPName.ColorWritemask, boltColorMask);
        // The cloud map goes on unit 1, which the state guard does not keep (dev.98).
        int activeUnit = GL.GetInteger(GetPName.ActiveTexture);
        GL.ActiveTexture(TextureUnit.Texture1);
        int unit1Texture = GL.GetInteger(GetPName.TextureBinding2D);
        GL.ActiveTexture((TextureUnit)activeUnit);
        Exception? failure = null;
        try
        {
            incoming?.Stop();
            AttachRainFramebuffer(primary);
            GL.Viewport(0, 0, primary.Width, primary.Height);
            GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(false);
            GL.Disable(EnableCap.CullFace);
            GL.Disable(EnableCap.ScissorTest);
            GL.Enable(EnableCap.Blend);
            GL.BlendEquation(BlendEquationMode.FuncAdd);
            GL.BlendFunc(BlendingFactor.One, BlendingFactor.One);
            // Primary alpha belongs to the later composition.
            GL.ColorMask(true, true, true, false);

            if (boltVao == 0)
            {
                boltVao = GL.GenVertexArray();
                boltVbo = GL.GenBuffer();
                GL.BindVertexArray(boltVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, boltVbo);
                GL.BufferData(BufferTarget.ArrayBuffer, boltVertices.Length * sizeof(float), IntPtr.Zero,
                    BufferUsageHint.StreamDraw);
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, BoltFloatsPerVertex * sizeof(float), 0);
                GL.EnableVertexAttribArray(1);
                GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, BoltFloatsPerVertex * sizeof(float),
                    3 * sizeof(float));
            }
            GL.BindVertexArray(boltVao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, boltVbo);
            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, vertices * BoltFloatsPerVertex * sizeof(float),
                boltVertices);

            p.Use();
            p.UniformMatrix("projectionMatrix", projection);
            p.UniformMatrix("viewMatrix", view);
            p.UniformMatrix("invProjection", boltInvProjection);
            p.UniformMatrix("invView", boltInvView);
            p.Uniform("boltColour", boltColour);
            p.BindTexture2D("sceneDepth", primary.DepthTextureId, 0);
            bool clouds = CloudMapThisFrame(cam, out FarCloudShadows.Frame cloudFrame);
            p.Uniform("cloudHides", clouds ? 1 : 0);
            if (clouds)
            {
                p.Uniform("cloudOrigin", cloudMapOrigin);
                p.Uniform("cloudTileBlocks", cloudFrame.TileSize);
                p.Uniform("cloudLevel", cloudFrame.CloudLevel);
                p.Uniform("cameraY", (float)cam.Y);
                p.BindTexture2D("cloudMap", cloudFrame.TextureId, 1);
            }
            GL.DrawArrays(PrimitiveType.Triangles, 0, vertices);
            p.Stop();
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            if (ShaderProgramBase.CurrentShaderProgram == boltProgram) boltProgram!.Stop();
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, unit1Texture);
            GL.ActiveTexture((TextureUnit)activeUnit);
            GL.BindBuffer(BufferTarget.ArrayBuffer, arrayBuffer);
            GL.BlendEquationSeparate((BlendEquationMode)eqRgb, (BlendEquationMode)eqAlpha);
            GL.BlendFuncSeparate((BlendingFactorSrc)srcRgb, (BlendingFactorDest)dstRgb,
                (BlendingFactorSrc)srcAlpha, (BlendingFactorDest)dstAlpha);
            if (blend) GL.Enable(EnableCap.Blend); else GL.Disable(EnableCap.Blend);
            if (depthTest) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(depthWrite);
            if (cull) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
            if (scissor) GL.Enable(EnableCap.ScissorTest); else GL.Disable(EnableCap.ScissorTest);
            GL.Viewport(boltViewport[0], boltViewport[1], boltViewport[2], boltViewport[3]);
            GL.ColorMask(boltColorMask[0], boltColorMask[1], boltColorMask[2], boltColorMask[3]);
            if (!LodGlStateGuard.TryRestore(rainStateApi, state, out string restoreFailure))
                failure ??= new InvalidOperationException("state restore after lightning bolts failed: " + restoreFailure);
            if (incoming != null && ShaderProgramBase.CurrentShaderProgram != incoming)
            {
                incoming.Use();
                if (ReferenceEquals(incoming, prog)) RebindOwnSamplers(prog!);
            }
            timing.Leave();
        }
        if (failure == null) return;
        boltsFailed = true;
        capi.Logger.Error("[Landscapes] lightning bolts stopped; they are off for this session instead of "
            + "corrupting later render stages: {0}", failure.Message);
    }

    /// <summary>
    /// The ribbons of this frame's bolts, camera-relative, into <see cref="boltVertices"/>: two
    /// triangles a segment, as wide as <see cref="BoltHalfWidthPixels"/> on screen (never under half a
    /// block), across -1..1 for the shader's core and glow. Returns the vertex count.
    /// </summary>
    int BuildBoltVertices(Vec3d cam, int screenHeight, float focal)
    {
        // World blocks a pixel covers per block of distance.
        float perPixel = 2f / Math.Max(1f, screenHeight * Math.Max(0.01f, focal));
        float cloudLevel = capi.ModLoader.GetModSystem<WeatherSystemClient>() is { } weather
            ? weather.CloudLevelRel * capi.World.BlockAccessor.MapSizeY : capi.World.SeaLevel + 100;
        int n = 0;
        for (int b = 0; b < lightningBoltCount; b++)
        {
            StormLightning.BoltFlash bolt = lightningBolts[b];
            double ground = capi.World.SeaLevel;
            if (lightningField is { } field && field.TryAt(bolt.X, bolt.Z, out FarRainTable.Cell cell, out _))
                ground = cell.Y;
            StormLightning.BoltPath(bolt.Seed, bolt.X, bolt.Z, cloudLevel, ground, boltPath);
            foreach (StormLightning.BoltSegment s in boltPath)
            {
                if (n + 6 > MaxBoltVertices) return n;
                float x0 = (float)(s.X0 - cam.X), y0 = (float)(s.Y0 - cam.Y), z0 = (float)(s.Z0 - cam.Z);
                float x1 = (float)(s.X1 - cam.X), y1 = (float)(s.Y1 - cam.Y), z1 = (float)(s.Z1 - cam.Z);
                float mx = 0.5f * (x0 + x1), my = 0.5f * (y0 + y1), mz = 0.5f * (z0 + z1);
                float dx = x1 - x0, dy = y1 - y0, dz = z1 - z0;
                // Across the segment and across the view: cross(direction, toward the camera).
                float sx = dy * mz - dz * my, sy = dz * mx - dx * mz, sz = dx * my - dy * mx;
                float length = MathF.Sqrt(sx * sx + sy * sy + sz * sz);
                if (length < 1e-6f) continue;
                float distance = MathF.Sqrt(mx * mx + my * my + mz * mz);
                float half = Math.Max(0.5f, BoltHalfWidthPixels * perPixel * distance) * s.Width / length;
                sx *= half; sy *= half; sz *= half;
                float light = bolt.Light * s.Light;
                n = BoltVertex(n, x0 - sx, y0 - sy, z0 - sz, -1f, light);
                n = BoltVertex(n, x0 + sx, y0 + sy, z0 + sz, 1f, light);
                n = BoltVertex(n, x1 + sx, y1 + sy, z1 + sz, 1f, light);
                n = BoltVertex(n, x0 - sx, y0 - sy, z0 - sz, -1f, light);
                n = BoltVertex(n, x1 + sx, y1 + sy, z1 + sz, 1f, light);
                n = BoltVertex(n, x1 - sx, y1 - sy, z1 - sz, -1f, light);
            }
        }
        return n;
    }

    int BoltVertex(int n, float x, float y, float z, float across, float light)
    {
        int i = n * BoltFloatsPerVertex;
        boltVertices[i] = x;
        boltVertices[i + 1] = y;
        boltVertices[i + 2] = z;
        boltVertices[i + 3] = across;
        boltVertices[i + 4] = light;
        return n + 1;
    }
}
