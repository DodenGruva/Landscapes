using System.Diagnostics;
using System.Runtime.CompilerServices;
using OpenTK.Graphics.OpenGL4;
using Vector4 = System.Numerics.Vector4;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// Pre-baked 1-tap Horizon Mountain Shadow Map (0.5.3-dev.59, refined dev.60; sun-disc penumbra
/// 0.5.4-dev.57: a 1024x1024x2 RGBA16 array, layer 0 the far caster set and layer 1 the full set,
/// each holding four ceilings at the four published knot slopes, see <see cref="HorizonSunDiscMath"/>).
/// Sweeps the bare-earth coarse 8-block terrain peak field (1024x1024 wrapping ring, 8192x8192
/// blocks) into a matching 1024x1024 R16 shadow-ceiling texture (8-block cells, 2560-block reach)
/// whenever the sun shifts, the camera travels 256 blocks, or terrain uploads finish -- 0 ms on
/// steady frames, replacing the per-pixel multi-step coarse raymarch loop in both cached LOD
/// terrain and patched vanilla world shaders with a single bilinear lookup.
/// </summary>
public partial class LodTerrainRenderer
{
    internal const int HorizonShadowMapResolution = 1024;
    static readonly DrawBuffersEnum[] HorizonShadowDrawBuffers =
        [DrawBuffersEnum.ColorAttachment0, DrawBuffersEnum.ColorAttachment1];
    const double HorizonShadowRecentreBlocks = 256.0;
    const long HorizonShadowDirtyIntervalMs = 500;

    IShaderProgram? horizonShadowProg;
    int horizonShadowFramebuffer, horizonShadowTexture, horizonShadowFallbackArray;
    bool horizonShadowShaderOk, horizonShadowFailed, horizonShadowValid;
    readonly Vec3f horizonShadowSun = new();
    readonly Vec3f horizonShadowTempSun = new();
    readonly Vec3f horizonShadowApparentSun = new();
    readonly Vec3f horizonShadowTempApparent = new();
    readonly bool[] horizonColorMask1 = new bool[4];
    readonly ConditionalWeakTable<ShaderProgramBase, StrongBox<(int ProgramId, int Location)>> horizonArrayLocations = new();

    /// <summary>Disc radius (deg, 0 = point sun) and knot slopes of the published bake; bound with the texture.</summary>
    float horizonShadowRadiusDeg;
    Vector4 publishedHorizonSlopes;

    /// <summary>Saved Developer dial "Sun-disc softness" (deg): 0 = point sun (exact dev.56), up to 2.5.</summary>
    public float SunDiscSoftnessDeg { get; set; } = HorizonSunDiscMath.DefaultSunDiscRadiusDeg;

    /// <summary>Session override from <c>.dlclouds sundisc off|on</c> (not saved); null follows the dial.</summary>
    internal float? SunDiscSessionRadiusDeg { get; set; }

    /// <summary>The sun-disc radius in force this session (deg); 0 is the point sun.</summary>
    internal float EffectiveSunDiscRadiusDeg =>
        HorizonSunDiscMath.EffectiveRadiusDeg(SunDiscSessionRadiusDeg, SunDiscSoftnessDeg);
    double horizonShadowCamX, horizonShadowCamZ;
    long horizonShadowHeightGen = -1;
    long horizonShadowLastBuildMs;
    bool horizonShadowDeferred;

    /// <summary>The valid bake was made from the low-sun shadow sun (true) or the raw sun (false).</summary>
    bool horizonShadowLowSunBake;

    /// <summary>True when the 1-tap horizon mountain shadow map holds valid ceilings for this frame.</summary>
    internal bool HorizonShadowMapReady => horizonShadowValid && !horizonShadowFailed
        && horizonShadowTexture != 0 && TerrainShadowsDrawable;

    internal long HorizonShadowMapBuilds { get; private set; }

    /// <summary>
    /// Bounded 1-frame stagger so the 2048x2048 3D shadow map rebuild and the 1024x1024 horizon
    /// shadow raymarch refresh never stack on the same frame during flight. Initial builds and
    /// consecutive-frame refreshes are never deferred.
    /// </summary>
    internal static bool ShouldDeferHorizonShadowRefresh(
        bool lodShadowRebuilt, bool horizonValid,
        bool alreadyDeferred, out bool nextDeferred)
    {
        if (lodShadowRebuilt && horizonValid && !alreadyDeferred)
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
        if (horizonShadowFallbackArray != 0) GL.DeleteTexture(horizonShadowFallbackArray);
        horizonShadowFramebuffer = horizonShadowTexture = horizonShadowFallbackArray = 0;
        horizonShadowValid = false;
    }

    /// <summary>
    /// Runs once per frame in PrepareFrame right after UpdateLodShadowMap(). Rebuilds the 1024x1024
    /// two-layer four-knot horizon ceiling array only on sun (or apparent disc) movement, camera travel past 256 blocks,
    /// or throttled coarse height uploads; 0 ms on steady frames.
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

        // Low-sun bake (0.5.4-dev.56): while this frame has a shadow sun (low-sun on, the sun selected, above
        // -3 deg) bake from it, the same direction cached terrain, seam fog and vanilla hill shadows cast from.
        // Otherwise (off, 0%, the moon selected) dev.54's raw sun. Both need dev.54's 0.003 cutoff.
        Vec3f shadowSun = LowSunShadowSunUniform();
        Vec3f rawSun = capi.World.Calendar.SunPositionNormalized;
        bool lowSunBake = !ReferenceEquals(shadowSun, NoShadowSun);
        bool sunUsable = LowSunShadowMath.HorizonBakeSun(lowSunBake, shadowSun.X, shadowSun.Y, shadowSun.Z,
            rawSun.X, rawSun.Y, rawSun.Z, out float bakeX, out float bakeY, out float bakeZ);
        horizonShadowTempSun.Set(bakeX, bakeY, bakeZ);
        float sunFlat = MathF.Sqrt(horizonShadowTempSun.X * horizonShadowTempSun.X
            + horizonShadowTempSun.Z * horizonShadowTempSun.Z);
        if (!sunUsable || sunFlat <= 0.001f)
        {
            horizonShadowValid = false;
            horizonShadowDeferred = false;
            return;
        }

        // Sun-disc penumbra (0.5.4-dev.57): the bake depends only on horizontal sun azimuth and the four
        // overlapping fixed angular grid knots (whose coverage of the live apparent disc is checked by
        // LiveBracketContained). Keying sunDot on normalized XZ azimuth in disc mode avoids unnecessary
        // elevation rebakes inside a window, while window-step rebuilds share all three active knots for
        // zero brightness jump. Radius 0 keeps dev.56's 3D bake-sun key and single slope.
        float radiusDeg = EffectiveSunDiscRadiusDeg;
        bool disc = radiusDeg > 0f;
        float apparentY = Math.Clamp(LiveApparentSunY(), -1f, 1f);
        horizonShadowTempApparent.Set(horizonShadowTempSun.X / sunFlat, 0f, horizonShadowTempSun.Z / sunFlat);

        // A bake-mode change (on/off, 0%, moon/sun selection), a disc mode or radius change, or the live disc
        // leaving the published knot range is never reused or deferred: the clamped and raw suns can sit inside
        // the 0.5 deg reuse tolerance and still move a distant ceiling by tens of blocks.
        if (horizonShadowValid && HorizonSunDiscMath.MustRebuildNow(true, horizonShadowLowSunBake, lowSunBake,
                horizonShadowRadiusDeg, radiusDeg, publishedHorizonSlopes, apparentY))
            horizonShadowValid = false;

        long nowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
        if (horizonShadowValid)
        {
            Vec3f now = disc ? horizonShadowTempApparent : horizonShadowTempSun;
            Vec3f baked = disc ? horizonShadowApparentSun : horizonShadowSun;
            float sunDot = now.X * baked.X + now.Y * baked.Y + now.Z * baked.Z;
            bool camMoved = Math.Abs(camPos.X - horizonShadowCamX) > HorizonShadowRecentreBlocks
                || Math.Abs(camPos.Z - horizonShadowCamZ) > HorizonShadowRecentreBlocks;
            bool heightsDirty = shadowHeights.UploadGeneration != horizonShadowHeightGen
                && (nowMs - horizonShadowLastBuildMs) >= HorizonShadowDirtyIntervalMs;
            if (HorizonSunDiscMath.CanReuseHorizonBake(horizonShadowValid, horizonShadowLowSunBake, lowSunBake,
                    horizonShadowRadiusDeg, radiusDeg, publishedHorizonSlopes, apparentY, sunDot, camMoved, heightsDirty))
            {
                horizonShadowDeferred = false;
                return;
            }
            if (ShouldDeferHorizonShadowRefresh(deferRefresh, horizonShadowValid,
                    horizonShadowDeferred, out bool nextDeferred))
            {
                horizonShadowDeferred = nextDeferred;
                return;
            }
        }

        horizonShadowDeferred = false;
        Vector4 slopes = disc
            ? HorizonSunDiscMath.ComputeBakedSlopes(apparentY, radiusDeg)
            : HorizonSunDiscMath.PointSlopes(horizonShadowTempSun.Y / sunFlat);
        RenderHorizonShadowMapPass(horizonShadowTempSun, sunFlat, nowMs, lowSunBake, radiusDeg, slopes);
    }

    /// <summary>The sun's height as the game draws its disc for this player (dip-corrected), or the calendar's.</summary>
    float LiveApparentSunY()
    {
        Vec3f rawSun = capi.World.Calendar.SunPositionNormalized;
        var player = capi.World.Player?.Entity;
        return player != null
            ? LowSunShadowMath.ApparentSunY(rawSun.Y, player.Pos.Y, capi.World.SeaLevel)
            : rawSun.Y;
    }

    /// <summary>
    /// Sun-disc uniforms for every horizon-map consumer: <c>vhSunDiscParams</c> = (live apparent sun angle, radius)
    /// in radians and <c>vhHorizonSlopes</c>. While the map is ready the radius and slopes are the published bake's,
    /// so a shader never reads one bake mode's ceilings with another's rule; otherwise (coarse fallback) the
    /// radius in force.
    /// </summary>
    internal void HorizonSunDiscUniforms(out float alphaRad, out float radiusRad, out Vector4 slopes)
    {
        bool ready = HorizonShadowMapReady;
        float radiusDeg = ready ? horizonShadowRadiusDeg : EffectiveSunDiscRadiusDeg;
        radiusRad = radiusDeg * (MathF.PI / 180f);
        alphaRad = MathF.Asin(Math.Clamp(LiveApparentSunY(), -1f, 1f));
        if (!float.IsFinite(alphaRad)) alphaRad = 0f;
        slopes = ready ? publishedHorizonSlopes : Vector4.Zero;
    }

    /// <summary>
    /// Binds the horizon map array (or, when not ready, a zeroed 1x1x2 array: never a 2D texture on the array
    /// sampler) to <paramref name="unit"/>, clearing any leftover sampler object (G363). Leaves that unit active.
    /// </summary>
    internal void BindHorizonShadowArray(int unit, bool ready)
    {
        GL.ActiveTexture(TextureUnit.Texture0 + unit);
        int tex = ready && horizonShadowTexture != 0 ? horizonShadowTexture : EnsureHorizonShadowFallbackArray();
        GL.BindTexture(TextureTarget.Texture2DArray, tex);
        GL.BindSampler(unit, 0);
    }

    /// <summary>
    /// Cached-terrain and seam-fog binding: <c>vhSunDiscParams</c>, <c>vhHorizonSlopes</c> and the horizon array (or
    /// its fallback) on <paramref name="unit"/>, each only where the program declares it.
    /// </summary>
    internal void BindHorizonSunDisc(IShaderProgram prog, int unit, bool ready)
    {
        ShaderProgramBase? declared = prog as ShaderProgramBase;
        HorizonSunDiscUniforms(out float alphaRad, out float radiusRad, out Vector4 slopes);
        if (declared == null || declared.HasUniform("vhSunDiscParams"))
            prog.Uniform("vhSunDiscParams", alphaRad, radiusRad);
        if (declared == null || declared.HasUniform("vhHorizonSlopes"))
            prog.Uniform("vhHorizonSlopes", slopes.X, slopes.Y, slopes.Z, slopes.W);
        if (declared != null)
        {
            int loc = HorizonArraySamplerLocation(declared);
            if (loc >= 0) GL.Uniform1(loc, unit);
        }
        BindHorizonShadowArray(unit, ready);
    }

    /// <summary>
    /// The engine's uniform scanner matches <c>sampler2DArray</c> as a <c>sampler2D</c> named "Array" (which would shift
    /// the units of every later engine sampler), so each declaration hides it behind a comment and the unit is set by
    /// location, re-queried whenever the program is relinked.
    /// </summary>
    int HorizonArraySamplerLocation(ShaderProgramBase program)
    {
        StrongBox<(int ProgramId, int Location)> box =
            horizonArrayLocations.GetValue(program, static _ => new((int.MinValue, -1)));
        if (box.Value.ProgramId != program.ProgramId)
            box.Value = (program.ProgramId, GL.GetUniformLocation(program.ProgramId, "vhHorizonShadowMap"));
        return box.Value.Location;
    }

    int EnsureHorizonShadowFallbackArray()
    {
        if (horizonShadowFallbackArray != 0) return horizonShadowFallbackArray;
        int tex = GL.GenTexture();
        if (tex == 0) return 0;
        GL.BindTexture(TextureTarget.Texture2DArray, tex);
        GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba16, 1, 1, 2, 0,
            PixelFormat.Rgba, PixelType.UnsignedShort, new ushort[8]);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        horizonShadowFallbackArray = tex;
        return tex;
    }

    void RenderHorizonShadowMapPass(Vec3f sun, float sunFlat, long nowMs, bool lowSunBake, float radiusDeg, Vector4 slopes)
    {
        LodGlStateSnapshot saved = LodGlStateGuard.Capture(rainStateApi,
            LodGlStateMask.Program | LodGlStateMask.VertexArray
            | LodGlStateMask.Texture2DUnit0 | LodGlStateMask.Framebuffers);
        IShaderProgram? incoming = ShaderProgramBase.CurrentShaderProgram;
        GL.GetInteger(GetPName.Viewport, rainViewport);
        GL.GetBoolean(GetPName.ColorWritemask, rainColorMask);
        // Both MRT outputs: draw buffer 1's mask and blend are separate indexed state.
        GL.GetBoolean((GetIndexedPName)(int)GetPName.ColorWritemask, 1, horizonColorMask1);
        bool blend = GL.IsEnabled(IndexedEnableCap.Blend, 0);
        bool blend1 = GL.IsEnabled(IndexedEnableCap.Blend, 1);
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
            GL.ColorMask(1, true, true, true, true);
            if (blend) GL.Disable(IndexedEnableCap.Blend, 0);
            if (blend1) GL.Disable(IndexedEnableCap.Blend, 1);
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
            shader.Uniform("vhHorizonSlopes", slopes.X, slopes.Y, slopes.Z, slopes.W);
            shader.Uniform("vhWrapUv",
                (float)(RainWrap(camPos.X, coarse.SpanBlocks) / coarse.SpanBlocks),
                (float)(RainWrap(camPos.Z, coarse.SpanBlocks) / coarse.SpanBlocks));
            shader.Uniform("vhSpanBlocks", (float)coarse.SpanBlocks);
            shader.Uniform("vhReachBlocks", coarse.ReachBlocks);

            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            shader.Stop();

            if (HorizonShadowMapBuilds == 0)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError)
                    throw new InvalidOperationException("horizon mountain shadow map GL error: " + error);
            }

            // Published together: the texture, its knot slopes, its disc radius and the key it was baked for.
            horizonShadowSun.Set(sun.X, sun.Y, sun.Z);
            horizonShadowApparentSun.Set(horizonShadowTempApparent.X, horizonShadowTempApparent.Y,
                horizonShadowTempApparent.Z);
            publishedHorizonSlopes = slopes;
            horizonShadowRadiusDeg = radiusDeg;
            horizonShadowLowSunBake = lowSunBake;
            horizonShadowCamX = camPos.X;
            horizonShadowCamZ = camPos.Z;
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
            if (blend1) GL.Enable(IndexedEnableCap.Blend, 1);
            GL.ColorMask(0, rainColorMask[0], rainColorMask[1], rainColorMask[2], rainColorMask[3]);
            GL.ColorMask(1, horizonColorMask1[0], horizonColorMask1[1], horizonColorMask1[2], horizonColorMask1[3]);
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

        // Two RGBA16 layers written by one MRT pass: 0 = far set (t >= 48, +4 bias), 1 = full set (t >= 8).
        int previousArray = GL.GetInteger(GetPName.TextureBinding2DArray);
        GL.BindTexture(TextureTarget.Texture2DArray, tex);
        GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba16,
            HorizonShadowMapResolution, HorizonShadowMapResolution, 2, 0,
            PixelFormat.Rgba, PixelType.UnsignedShort, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
        GL.BindTexture(TextureTarget.Texture2DArray, previousArray);

        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, fbo);
        GL.FramebufferTextureLayer(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.ColorAttachment0, tex, 0, 0);
        GL.FramebufferTextureLayer(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.ColorAttachment1, tex, 0, 1);
        GL.DrawBuffers(2, HorizonShadowDrawBuffers);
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
