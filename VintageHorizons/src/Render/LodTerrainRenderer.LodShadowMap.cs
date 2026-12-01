using System.Diagnostics;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// Cached 3D sun-space shadow map rendered directly from the resident packed GPU terrain arenas
/// (0.5.3-dev.53). Replaces the 2-block fine height-map blobs with true 3D shadows of tree
/// canopies, trunks, cliffs, houses and small hills across both cached LOD terrain and outer
/// vanilla terrain, locked to a world-space texel grid and rebuilt only on camera travel,
/// sun movement or throttled nearby section updates.
/// </summary>
public partial class LodTerrainRenderer
{
    readonly LodShadowMapTarget lodShadowTarget = new();
    IShaderProgram? lodShadowProg;
    LodGpuIndirectDrawer? lodShadowDrawer;
    LodGpuIndirectBuilder? lodShadowBuilder;
    bool lodShadowBuilderClustered;
    bool lodShadowShaderOk, lodShadowFailed, lodShadowValid, lodShadowSectionsDirty;
    Vec3d lodShadowCenter = new();
    readonly Vec3f lodShadowSun = new();
    readonly Vec3f lodShadowTempSun = new();
    readonly float[] lodShadowRenderMatrix = new float[16];
    readonly float[] lodShadowSampleMatrix = new float[16];
    readonly int[] lodShadowViewport = new int[4];
    readonly bool[] lodShadowColorMask = new bool[4];
    readonly HashSet<long> lodShadowCoveredL1 = new();
    readonly HashSet<long> lodShadowCoveredL2 = new();
    readonly List<long> lodShadowOuterL0 = new();
    readonly List<long> lodShadowCandidatesL1 = new();
    readonly List<long> lodShadowCandidatesL2 = new();
    long lodShadowLastBuildMs;

    /// <summary>True when the 3D LOD shadow map holds a valid sun-view depth image for this frame.</summary>
    internal bool LodShadowMapReady => lodShadowValid && !lodShadowFailed && lodShadowTarget.Ready
        && TerrainShadowStrength > 0f && SmallShadowShare > 0f;

    internal long LodShadowMapBuilds { get; private set; }
    internal int LodShadowMapLastSections { get; private set; }

    void LoadLodShadowMapShader()
    {
        (lodShadowProg as IDisposable)?.Dispose();
        lodShadowProg = NewTaaProgram("lodshadowmap");
        lodShadowShaderOk = lodShadowProg.Compile();
        lodShadowFailed = false;
        lodShadowValid = false;
        if (!lodShadowShaderOk)
            capi.Logger.Warning("[Landscapes] 3D LOD shadow map shader did not compile; falling back to height-map small shadows.");
    }

    void DisposeLodShadowMap()
    {
        (lodShadowProg as IDisposable)?.Dispose();
        lodShadowProg = null;
        lodShadowDrawer?.Dispose();
        lodShadowDrawer = null;
        lodShadowBuilder = null;
        lodShadowTarget.Dispose();
        lodShadowValid = false;
        lodShadowSectionsDirty = false;
    }

    /// <summary>Immediately withdraws the cached 3D shadow map when opaque arenas change or clear.</summary>
    void InvalidateLodShadowMap()
    {
        lodShadowValid = false;
        lodShadowSectionsDirty = true;
    }

    /// <summary>Flags the cached 3D shadow map for a throttled refresh when a nearby L0-L2 section changes.</summary>
    void NoteLodShadowMapSectionChanged(long key)
    {
        int level = LodWorld.KeyLevel(key);
        if (level > 2) return;
        if (!lodShadowValid)
        {
            lodShadowSectionsDirty = true;
            return;
        }
        int footprint = LodWorld.KeyFootprintBlocks(key);
        double minX = LodWorld.KeySx(key) * (double)footprint;
        double minZ = LodWorld.KeySz(key) * (double)footprint;
        double reach = LodShadowMapMath.HalfExtentBlocks + 96.0;
        if (minX + footprint >= lodShadowCenter.X - reach && minX <= lodShadowCenter.X + reach
            && minZ + footprint >= lodShadowCenter.Z - reach && minZ <= lodShadowCenter.Z + reach)
        {
            lodShadowSectionsDirty = true;
        }
    }

    /// <summary>
    /// Runs once per frame in PrepareFrame (before vanilla opaque terrain at 0.37 and LOD terrain at
    /// 0.38). Rebuilds the 2048x2048 3D shadow map only when camera travel, sun shift or throttled
    /// nearby section uploads require it; 0 ms on steady frames. Returns true when a shadow pass ran.
    /// </summary>
    bool UpdateLodShadowMap()
    {
        if (lodShadowFailed || !lodShadowShaderOk || lodShadowProg is not { LoadError: false, Disposed: false })
        {
            lodShadowValid = false;
            return false;
        }
        if (TerrainShadowStrength <= 0f || SmallShadowShare <= 0f)
        {
            lodShadowValid = false;
            return false;
        }
        LodGpuGeometryMirror? mirror = gpuShadow.Mirror;
        if (mirror == null || opaqueSections.Count == 0)
        {
            lodShadowValid = false;
            return false;
        }
        bool useClustered = (mirror.Retention & LodGpuGeometryRetention.ClusteredPacked) != 0;
        bool usePacked = (mirror.Retention & LodGpuGeometryRetention.Packed) != 0;
        if (!useClustered && !usePacked)
        {
            lodShadowValid = false;
            return false;
        }

        lodShadowTempSun.Set(capi.World.Calendar.SunPositionNormalized);
        if (lodShadowTempSun.Y < LodShadowMapMath.MinSunY)
        {
            lodShadowValid = false;
            return false;
        }

        long nowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
        if (lodShadowValid)
        {
            double dx = camPos.X - lodShadowCenter.X;
            double dy = camPos.Y - lodShadowCenter.Y;
            double dz = camPos.Z - lodShadowCenter.Z;
            bool moved = dx * dx + dz * dz > LodShadowMapMath.RecentreBlocks * LodShadowMapMath.RecentreBlocks
                || Math.Abs(dy) > 96.0;
            float sunDot = lodShadowTempSun.X * lodShadowSun.X
                + lodShadowTempSun.Y * lodShadowSun.Y
                + lodShadowTempSun.Z * lodShadowSun.Z;
            bool sunMoved = sunDot < LodShadowMapMath.SunDotThreshold;
            bool dirtyReady = lodShadowSectionsDirty
                && (nowMs - lodShadowLastBuildMs) >= LodShadowMapMath.DirtyRefreshIntervalMs;
            if (!moved && !sunMoved && !dirtyReady)
                return false;
        }

        if (!LodShadowMapMath.BuildMatrices(lodShadowTempSun, camPos, out Vec3d snappedCenter,
                lodShadowRenderMatrix, lodShadowSampleMatrix))
        {
            lodShadowValid = false;
            return false;
        }

        if (lodShadowBuilder == null || lodShadowBuilderClustered != useClustered)
        {
            lodShadowBuilder = new LodGpuIndirectBuilder(packed: true, clustered: useClustered);
            lodShadowBuilderClustered = useClustered;
        }
        lodShadowDrawer ??= new LodGpuIndirectDrawer(
            new LodGpuOpenGlPackedDrawBackend(msg => capi.Logger.Warning(msg)),
            msg => capi.Logger.Warning(msg));
        if (!lodShadowDrawer.Ready)
        {
            lodShadowFailed = true;
            lodShadowValid = false;
            return false;
        }

        int added = PopulateLodShadowBuilder(mirror, snappedCenter);
        if (added == 0)
        {
            lodShadowValid = false;
            return false;
        }

        try
        {
            lodShadowBuilder.End(mirror);
        }
        catch (Exception e)
        {
            lodShadowValid = false;
            capi.Logger.Warning("[Landscapes] 3D LOD shadow map batch build skipped: {0}", e.Message);
            return false;
        }

        RenderLodShadowMapPass(snappedCenter, lodShadowTempSun, nowMs, added);
        return true;
    }

    int PopulateLodShadowBuilder(LodGpuGeometryMirror mirror, Vec3d snappedCenter)
    {
        lodShadowBuilder!.Begin();
        lodShadowCoveredL1.Clear();
        lodShadowCoveredL2.Clear();
        lodShadowOuterL0.Clear();
        lodShadowCandidatesL1.Clear();
        lodShadowCandidatesL2.Clear();

        double reach = LodShadowMapMath.HalfExtentBlocks + 96.0;
        double minBoxX = snappedCenter.X - reach, maxBoxX = snappedCenter.X + reach;
        double minBoxZ = snappedCenter.Z - reach, maxBoxZ = snappedCenter.Z + reach;
        double l0RadSq = LodShadowMapMath.L0RadiusBlocks * LodShadowMapMath.L0RadiusBlocks;
        int added = 0;

        foreach (long key in opaqueSections)
        {
            int level = LodWorld.KeyLevel(key);
            if (level > 2) continue;
            int footprint = LodWorld.KeyFootprintBlocks(key);
            double originX = LodWorld.KeySx(key) * (double)footprint;
            double originZ = LodWorld.KeySz(key) * (double)footprint;
            if (originX + footprint < minBoxX || originX > maxBoxX
                || originZ + footprint < minBoxZ || originZ > maxBoxZ)
                continue;

            if (level == 0)
            {
                double cx = originX + footprint * 0.5 - snappedCenter.X;
                double cz = originZ + footprint * 0.5 - snappedCenter.Z;
                if (cx * cx + cz * cz <= l0RadSq)
                {
                    if (AddShadowSection(mirror, key, footprint, originX, originZ, snappedCenter))
                    {
                        added++;
                        long p1 = LodWorld.ParentKey(key);
                        lodShadowCoveredL1.Add(p1);
                        lodShadowCoveredL2.Add(LodWorld.ParentKey(p1));
                    }
                }
                else
                {
                    // Prefer 2-block L1 in the outer ring (320..608 blocks) to cut dense-forest
                    // shadow pass triangles; keep outer L0 as fallback only if L1 is not resident.
                    lodShadowOuterL0.Add(key);
                }
            }
            else if (level == 1)
            {
                lodShadowCandidatesL1.Add(key);
            }
            else
            {
                lodShadowCandidatesL2.Add(key);
            }
        }

        for (int i = 0; i < lodShadowCandidatesL1.Count; i++)
        {
            long key = lodShadowCandidatesL1[i];
            if (lodShadowCoveredL1.Contains(key)) continue;
            int footprint = LodWorld.KeyFootprintBlocks(key);
            double originX = LodWorld.KeySx(key) * (double)footprint;
            double originZ = LodWorld.KeySz(key) * (double)footprint;
            if (AddShadowSection(mirror, key, footprint, originX, originZ, snappedCenter))
            {
                added++;
                lodShadowCoveredL1.Add(key);
                lodShadowCoveredL2.Add(LodWorld.ParentKey(key));
            }
        }

        for (int i = 0; i < lodShadowOuterL0.Count; i++)
        {
            long key = lodShadowOuterL0[i];
            long p1 = LodWorld.ParentKey(key);
            if (lodShadowCoveredL1.Contains(p1)) continue;
            int footprint = LodWorld.KeyFootprintBlocks(key);
            double originX = LodWorld.KeySx(key) * (double)footprint;
            double originZ = LodWorld.KeySz(key) * (double)footprint;
            if (AddShadowSection(mirror, key, footprint, originX, originZ, snappedCenter))
            {
                added++;
                lodShadowCoveredL2.Add(LodWorld.ParentKey(p1));
            }
        }

        for (int i = 0; i < lodShadowCandidatesL2.Count; i++)
        {
            long key = lodShadowCandidatesL2[i];
            if (lodShadowCoveredL2.Contains(key)) continue;
            int footprint = LodWorld.KeyFootprintBlocks(key);
            double originX = LodWorld.KeySx(key) * (double)footprint;
            double originZ = LodWorld.KeySz(key) * (double)footprint;
            if (AddShadowSection(mirror, key, footprint, originX, originZ, snappedCenter))
                added++;
        }

        return added;
    }

    bool AddShadowSection(
        LodGpuGeometryMirror mirror,
        long key,
        int footprint,
        double originX,
        double originZ,
        Vec3d snappedCenter)
    {
        if (!mirror.TryGet(key, out LodGpuGeometryMirror.MirroredSection section))
            return false;
        var facts = new LodGpuSectionFacts(
            key,
            (float)(originX - snappedCenter.X),
            (float)-snappedCenter.Y,
            (float)(originZ - snappedCenter.Z),
            footprint,
            (float)originX,
            (float)originZ,
            LodWorld.ColumnStepBlocks(LodWorld.KeyLevel(key)),
            0, 0, 0);
        return lodShadowBuilder!.Add(section, facts);
    }

    void RenderLodShadowMapPass(Vec3d snappedCenter, Vec3f sun, long nowMs, int sectionsAdded)
    {
        LodGlStateSnapshot state = LodGlStateGuard.Capture(rainStateApi,
            LodGlStateMask.Program | LodGlStateMask.Framebuffers
            | LodGlStateMask.Texture2DUnit0 | LodGlStateMask.VertexArray);
        IShaderProgram? incoming = ShaderProgramBase.CurrentShaderProgram;
        bool depthTest = GL.IsEnabled(EnableCap.DepthTest);
        int depthFunc = GL.GetInteger(GetPName.DepthFunc);
        bool depthWrite = GL.GetBoolean(GetPName.DepthWritemask);
        bool cull = GL.IsEnabled(EnableCap.CullFace);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        bool polyOffset = GL.IsEnabled(EnableCap.PolygonOffsetFill);
        GL.GetInteger(GetPName.Viewport, lodShadowViewport);
        GL.GetBoolean(GetPName.ColorWritemask, lodShadowColorMask);

        Exception? failure = null;
        try
        {
            incoming?.Stop();
            if (!lodShadowTarget.EnsureCreated())
                throw new InvalidOperationException("could not allocate 3D LOD shadow map target");

            GL.BindFramebuffer(FramebufferTarget.Framebuffer, lodShadowTarget.FramebufferId);
            GL.Viewport(0, 0, LodShadowMapMath.Resolution, LodShadowMapMath.Resolution);
            GL.ColorMask(false, false, false, false);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Less);
            GL.DepthMask(true);
            GL.Disable(EnableCap.CullFace);
            GL.Disable(EnableCap.ScissorTest);
            GL.Enable(EnableCap.PolygonOffsetFill);
            GL.PolygonOffset(2.5f, 4.0f);
            GL.Clear(ClearBufferMask.DepthBufferBit);

            IShaderProgram p = lodShadowProg!;
            p.Use();
            p.UniformMatrix("vhLightMatrix", lodShadowRenderMatrix);
            p.Uniform("vhSunDir", sun);
            if (!lodShadowDrawer!.Draw(lodShadowBuilder!))
                throw new InvalidOperationException("3D LOD shadow map indirect draw returned false");
            p.Stop();

            // Only query GL.GetError on the initial build to validate the shader/FBO; calling it on
            // every rebuild forces a synchronous CPU/GPU pipeline flush inside PrepareFrame().
            if (LodShadowMapBuilds == 0)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError)
                    throw new InvalidOperationException("3D LOD shadow map GL error: " + error);
            }

            lodShadowCenter.Set(snappedCenter.X, snappedCenter.Y, snappedCenter.Z);
            lodShadowSun.Set(sun.X, sun.Y, sun.Z);
            lodShadowLastBuildMs = nowMs;
            lodShadowSectionsDirty = false;
            lodShadowValid = true;
            LodShadowMapBuilds++;
            LodShadowMapLastSections = sectionsAdded;
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            if (ShaderProgramBase.CurrentShaderProgram == lodShadowProg) lodShadowProg!.Stop();
            GL.PolygonOffset(0f, 0f);
            if (polyOffset) GL.Enable(EnableCap.PolygonOffsetFill); else GL.Disable(EnableCap.PolygonOffsetFill);
            if (scissor) GL.Enable(EnableCap.ScissorTest); else GL.Disable(EnableCap.ScissorTest);
            if (cull) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
            if (depthTest) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
            GL.DepthFunc((DepthFunction)depthFunc);
            GL.DepthMask(depthWrite);
            GL.ColorMask(lodShadowColorMask[0], lodShadowColorMask[1], lodShadowColorMask[2], lodShadowColorMask[3]);
            GL.Viewport(lodShadowViewport[0], lodShadowViewport[1], lodShadowViewport[2], lodShadowViewport[3]);
            if (!LodGlStateGuard.TryRestore(rainStateApi, state, out string restoreFailure))
                failure ??= new InvalidOperationException("state restore after 3D LOD shadow map failed: " + restoreFailure);
            if (incoming != null && ShaderProgramBase.CurrentShaderProgram != incoming)
                incoming.Use();
        }

        if (failure == null) return;
        lodShadowFailed = true;
        lodShadowValid = false;
        capi.Logger.Warning("[Landscapes] 3D LOD shadow map disabled for this session (falling back to height map): {0}",
            failure.Message);
    }

    int SafeLodShadowDepthTextureId()
    {
        if (lodShadowTarget.DepthTextureId != 0) return lodShadowTarget.DepthTextureId;
        // sampler2DShadow must always point at a valid depth texture (never a color texture).
        if (capi.Render.FrameBuffers is { Count: > 11 } fbs && fbs[11] is { DepthTextureId: > 0 } farFb)
            return farFb.DepthTextureId;
        return 0;
    }
}
