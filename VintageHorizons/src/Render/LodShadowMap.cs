using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.MathTools;

namespace VintageHorizons.Render;

/// <summary>
/// Pure math and texel-snapped orthographic light matrices for the cached 3D LOD shadow map
/// (0.5.3-dev.53). Kept free of OpenGL calls so unit checks can pin orientation, depth sign,
/// and sub-texel camera invariance directly.
/// </summary>
internal static class LodShadowMapMath
{
    internal const int Resolution = 2048;
    internal const float HalfExtentBlocks = 512f;
    internal const float DepthHalfBlocks = 768f;
    internal const float FadeStartBlocks = 400f;
    internal const float FadeEndBlocks = 480f;
    internal const double L0RadiusBlocks = 320.0;
    internal const double RecentreBlocks = 56.0;
    internal const float SunDotThreshold = 0.999962f;
    internal const float MinSunY = 0.03f;
    internal const long DirtyRefreshIntervalMs = 500;

    /// <summary>Keep the world-anchored light grid on the last baked sun until a sun or mode update.</summary>
    internal static Vec3f ChooseBuildSun(
        Vec3f live, Vec3f baked, bool valid, bool bakedLowSunMode, bool lowSunMode, bool sunMoved, out bool sunLocked)
    {
        sunLocked = valid && bakedLowSunMode == lowSunMode && !sunMoved;
        return sunLocked ? baked : live;
    }

    /// <summary>
    /// Builds texel-snapped orthographic light matrices for sun direction <paramref name="sunDir"/>
    /// (pointing from world toward the sun) centered near <paramref name="camPos"/>.
    /// <paramref name="renderMatrix"/> maps points relative to <paramref name="snappedCenter"/>
    /// into OpenGL NDC [-1, 1]^3 with closer-to-sun points at smaller Z (for GL_LESS depth testing).
    /// <paramref name="sampleMatrix"/> maps the same relative points directly into [0, 1]^3 shadow
    /// texture coordinates. Both matrices are column-major for OpenGL <c>transpose = false</c>.
    /// </summary>
    internal static bool BuildMatrices(
        Vec3f sunDir,
        Vec3d camPos,
        out Vec3d snappedCenter,
        float[] renderMatrix,
        float[] sampleMatrix,
        float minSunY = MinSunY)
    {
        snappedCenter = new Vec3d(camPos.X, camPos.Y, camPos.Z);
        double len = Math.Sqrt(sunDir.X * (double)sunDir.X + sunDir.Y * (double)sunDir.Y + sunDir.Z * (double)sunDir.Z);
        if (len < 1e-5 || sunDir.Y / len < minSunY) return false;

        double lx = sunDir.X / len, ly = sunDir.Y / len, lz = sunDir.Z / len;

        // Orthonormal basis (right, up, L) where L points toward the sun.
        double refX = 0.0, refY = 1.0, refZ = 0.0;
        if (Math.Abs(ly) > 0.99)
        {
            refX = 0.0;
            refY = 0.0;
            refZ = 1.0;
        }
        // right = normalize(cross(ref, L))
        double rx = refY * lz - refZ * ly;
        double ry = refZ * lx - refX * lz;
        double rz = refX * ly - refY * lx;
        double rLen = Math.Sqrt(rx * rx + ry * ry + rz * rz);
        rx /= rLen; ry /= rLen; rz /= rLen;

        // up = cross(L, right)
        double ux = ly * rz - lz * ry;
        double uy = lz * rx - lx * rz;
        double uz = lx * ry - ly * rx;

        // Snap center to integer multiples of one shadow texel in light space so edges never shimmer.
        double texel = (2.0 * HalfExtentBlocks) / Resolution;
        double projR = camPos.X * rx + camPos.Y * ry + camPos.Z * rz;
        double projU = camPos.X * ux + camPos.Y * uy + camPos.Z * uz;
        double projL = camPos.X * lx + camPos.Y * ly + camPos.Z * lz;
        double snapR = Math.Floor(projR / texel + 0.5) * texel;
        double snapU = Math.Floor(projU / texel + 0.5) * texel;
        double snapL = Math.Floor(projL + 0.5);

        snappedCenter = new Vec3d(
            rx * snapR + ux * snapU + lx * snapL,
            ry * snapR + uy * snapU + ly * snapL,
            rz * snapR + uz * snapU + lz * snapL);

        float invXY = 1f / HalfExtentBlocks;
        float invZ = -1f / DepthHalfBlocks;

        // Column-major render matrix (NDC [-1, 1]^3):
        renderMatrix[0] = (float)(rx * invXY);
        renderMatrix[1] = (float)(ux * invXY);
        renderMatrix[2] = (float)(lx * invZ);
        renderMatrix[3] = 0f;

        renderMatrix[4] = (float)(ry * invXY);
        renderMatrix[5] = (float)(uy * invXY);
        renderMatrix[6] = (float)(ly * invZ);
        renderMatrix[7] = 0f;

        renderMatrix[8] = (float)(rz * invXY);
        renderMatrix[9] = (float)(uz * invXY);
        renderMatrix[10] = (float)(lz * invZ);
        renderMatrix[11] = 0f;

        renderMatrix[12] = 0f;
        renderMatrix[13] = 0f;
        renderMatrix[14] = 0f;
        renderMatrix[15] = 1f;

        // Column-major sample matrix ([0, 1]^3 = 0.5 * NDC + 0.5):
        float sXY = 0.5f * invXY;
        float sZ = 0.5f * invZ;

        sampleMatrix[0] = (float)(rx * sXY);
        sampleMatrix[1] = (float)(ux * sXY);
        sampleMatrix[2] = (float)(lx * sZ);
        sampleMatrix[3] = 0f;

        sampleMatrix[4] = (float)(ry * sXY);
        sampleMatrix[5] = (float)(uy * sXY);
        sampleMatrix[6] = (float)(ly * sZ);
        sampleMatrix[7] = 0f;

        sampleMatrix[8] = (float)(rz * sXY);
        sampleMatrix[9] = (float)(uz * sXY);
        sampleMatrix[10] = (float)(lz * sZ);
        sampleMatrix[11] = 0f;

        sampleMatrix[12] = 0.5f;
        sampleMatrix[13] = 0.5f;
        sampleMatrix[14] = 0.5f;
        sampleMatrix[15] = 1f;

        return true;
    }

    /// <summary>Multiplies a column-major 4x4 matrix by (x, y, z, 1); used by checks.</summary>
    internal static (float X, float Y, float Z) Transform(float[] m, float x, float y, float z) => (
        m[0] * x + m[4] * y + m[8] * z + m[12],
        m[1] * x + m[5] * y + m[9] * z + m[13],
        m[2] * x + m[6] * y + m[10] * z + m[14]);

    /// <summary>
    /// Zero-allocation sink consumed by <see cref="SelectSections{TSink}"/>. <see cref="AvailableCellsMask"/>
    /// must be side-effect-free and return the 16-bit 4x4 cluster-cell occupancy mask
    /// (<c>1 &lt;&lt; (cz * 4 + cx)</c>), <c>0xFFFF</c> for non-clustered sections, or <c>0</c> if
    /// unavailable. <see cref="Add"/> commits each winning section once per L2 subtree.
    /// </summary>
    internal interface IShadowSectionSink
    {
        int AvailableCellsMask(long key);
        bool Add(long key, int quarters);
    }

    internal const int AllClusterCellsMask = 0xFFFF;

    /// <summary>16-bit mask of the 2x2 cluster cells belonging to quarter (<paramref name="qx"/>, <paramref name="qz"/>).</summary>
    internal static int QuarterClusterCellsMask(int qx, int qz) => 0x0033 << (qz * 8 + qx * 2);

    /// <summary>
    /// Extracts the 4-bit L0 sub-cell mask (matching <see cref="LodStandInPolicy.QuarterBit"/>) for
    /// the 2x2 cluster cells inside quarter (<paramref name="qx"/>, <paramref name="qz"/>).
    /// </summary>
    static int SubCellMaskForQuarter(int cellsMask, int qx, int qz)
    {
        int sub = 0;
        for (int dz = 0; dz < 2; dz++)
        {
            int row = (qz * 2 + dz) * 4 + qx * 2;
            for (int dx = 0; dx < 2; dx++)
                if ((cellsMask & (1 << (row + dx))) != 0)
                    sub |= LodStandInPolicy.QuarterBit(dx, dz);
        }
        return sub;
    }

    readonly struct StagedShadowSection
    {
        internal readonly long Key;
        internal readonly int Quarters;

        internal StagedShadowSection(long key, int quarters)
        {
            Key = key;
            Quarters = quarters;
        }
    }

    /// <summary>
    /// Selects a non-overlapping, gap-free LOD cover (L2 -> L1 -> L0) for the 3D shadow map box.
    /// Each L2 subtree is staged on the stack before committing to <paramref name="sink"/>:
    /// <list type="bullet">
    /// <item>Inside <paramref name="l0RadiusBlocks"/> (including any L1 with at least one L0 child
    /// center inside that radius), all four L0 siblings are visited so straddling L1 parents never
    /// drop outer L0 siblings.</item>
    /// <item>Outside <paramref name="l0RadiusBlocks"/>, a resident L1 draws as a whole section; if
    /// unavailable it is not re-queried after recursing into its L0 children.</item>
    /// <item>Out-of-box children count as covered so edge L2s never re-draw over drawn L1s.</item>
    /// <item>When a clustered coarse fallback draws (<paramref name="quarterStandIns"/> true), the
    /// parent's 16-bit 4x4 cluster-cell mask determines both which uncovered quarters it can actually
    /// fill and which finer staged L0/L1 draws inside an L2 quarter are overlapped by a populated L2
    /// cluster — finer draws sitting over empty L2 cluster cells are preserved rather than erased.
    /// When an unclustered whole-section fallback draws (<paramref name="quarterStandIns"/> false),
    /// all staged child draws under that node are replaced with the single coarse section, deliberately
    /// trading finer resolution in that subtree to prevent coarse-over-fine over-shadowing. If the
    /// coarse parent has no usable geometry, surviving child draws are preserved.</item>
    /// </list>
    /// </summary>
    internal static void SelectSections<TSink>(
        double centerX,
        double centerZ,
        double halfExtentBlocks,
        double marginBlocks,
        double l0RadiusBlocks,
        bool quarterStandIns,
        ref TSink sink,
        out int partialFallbacks)
        where TSink : struct, IShadowSectionSink
    {
        partialFallbacks = 0;
        double reach = halfExtentBlocks + marginBlocks;
        double minBoxX = centerX - reach, maxBoxX = centerX + reach;
        double minBoxZ = centerZ - reach, maxBoxZ = centerZ + reach;
        double l0RadSq = l0RadiusBlocks * l0RadiusBlocks;

        int l2Footprint = LodSection.SectionBlocks << 2;
        const int MaxSectionCoord = 0x3FFFFFFF;
        int minL2X = Math.Max(0, (int)Math.Floor(minBoxX / l2Footprint));
        int minL2Z = Math.Max(0, (int)Math.Floor(minBoxZ / l2Footprint));
        int maxL2X = Math.Min(MaxSectionCoord, (int)Math.Floor(maxBoxX / l2Footprint));
        int maxL2Z = Math.Min(MaxSectionCoord, (int)Math.Floor(maxBoxZ / l2Footprint));
        if (maxL2X < minL2X || maxL2Z < minL2Z) return;

        // An L2 subtree holds at most 16 L0 leaves + 1 L2 fallback (17 <= 21); staging on the stack
        // keeps the rebuild zero-allocation while letting fallbacks discard only overlapped children.
        Span<StagedShadowSection> staged = stackalloc StagedShadowSection[21];
        int fallbacks = 0;
        for (int sz = minL2Z; sz <= maxL2Z; sz++)
        {
            for (int sx = minL2X; sx <= maxL2X; sx++)
            {
                int stagedCount = 0;
                Cover(LodWorld.SectionKey(2, sx, sz), 2, staged, ref stagedCount, ref sink, out _, out _);
                for (int i = 0; i < stagedCount; i++)
                    sink.Add(staged[i].Key, staged[i].Quarters);
            }
        }
        partialFallbacks = fallbacks;

        bool Cover(
            long key,
            int level,
            Span<StagedShadowSection> buffer,
            ref int count,
            ref TSink s,
            out bool anyDrawn,
            out int unresolvedSubCells)
        {
            int footprint = LodSection.SectionBlocks << level;
            double originX = LodWorld.KeySx(key) * (double)footprint;
            double originZ = LodWorld.KeySz(key) * (double)footprint;
            if (originX + footprint < minBoxX || originX > maxBoxX
                || originZ + footprint < minBoxZ || originZ > maxBoxZ)
            {
                anyDrawn = false;
                unresolvedSubCells = 0;
                return true;
            }

            if (level == 0)
            {
                unresolvedSubCells = 0;
                if (s.AvailableCellsMask(key) != 0)
                {
                    buffer[count++] = new StagedShadowSection(key, 0);
                    anyDrawn = true;
                    return true;
                }
                anyDrawn = false;
                return false;
            }

            // Prefer 2-block L1 outside l0RadiusBlocks to cut dense-forest shadow triangles;
            // remember if L1 was unavailable so we never query it twice on the same branch.
            bool l1KnownUnavailable = false;
            if (level == 1 && !AnyChildCenterWithinRadius(key, centerX, centerZ, l0RadSq))
            {
                if (s.AvailableCellsMask(key) != 0)
                {
                    buffer[count++] = new StagedShadowSection(key, 0);
                    anyDrawn = true;
                    unresolvedSubCells = 0;
                    return true;
                }
                l1KnownUnavailable = true;
            }

            int branchMark = count;
            Span<int> childStart = stackalloc int[4];
            Span<int> childEnd = stackalloc int[4];
            Span<int> childUnresolved = stackalloc int[4];
            int uncovered = 0;
            bool childAny = false;
            for (int qz = 0; qz < 2; qz++)
            {
                for (int qx = 0; qx < 2; qx++)
                {
                    int q = qz * 2 + qx;
                    childStart[q] = count;
                    long child = LodWorld.ChildKey(key, qx, qz);
                    bool covered = Cover(
                        child, level - 1, buffer, ref count, ref s, out bool childDrawn, out int subUnresolved);
                    childEnd[q] = count;
                    childUnresolved[q] = subUnresolved;
                    childAny |= childDrawn;
                    if (!covered) uncovered |= LodStandInPolicy.QuarterBit(qx, qz);
                }
            }

            if (uncovered == 0)
            {
                anyDrawn = childAny;
                unresolvedSubCells = 0;
                return true;
            }

            if (l1KnownUnavailable)
            {
                anyDrawn = childAny;
                unresolvedSubCells = uncovered;
                return false;
            }

            int cells = s.AvailableCellsMask(key);
            if (cells == 0)
            {
                anyDrawn = childAny;
                unresolvedSubCells = uncovered;
                return false;
            }

            if (!quarterStandIns)
            {
                // Whole-section unclustered fallback replaces every staged child draw under this
                // node so coarse and fine casters never overlap.
                count = branchMark;
                buffer[count++] = new StagedShadowSection(key, 0);
                if (childAny) fallbacks++;
                anyDrawn = true;
                unresolvedSubCells = 0;
                return true;
            }

            // Clustered fallback: determine which uncovered quarters actually have cluster geometry
            // covering at least one genuinely missing in-box sub-cell (out-of-box cells are already 0
            // in childUnresolved, so clipped cells never trigger a fallback over ready in-box casters).
            int fillable = 0;
            int remainingUncovered = 0;
            for (int q = 0; q < 4; q++)
            {
                int bit = 1 << q;
                if ((uncovered & bit) == 0) continue;
                int qx = q & 1, qz = q >> 1;
                if (level == 1)
                {
                    if ((cells & QuarterClusterCellsMask(qx, qz)) != 0)
                        fillable |= bit;
                    else
                        remainingUncovered |= bit;
                }
                else
                {
                    int l2SubMask = SubCellMaskForQuarter(cells, qx, qz);
                    int missingInQ = childUnresolved[q];
                    if ((l2SubMask & missingInQ) != 0)
                        fillable |= bit;
                    if ((missingInQ & ~l2SubMask) != 0)
                        remainingUncovered |= bit;
                }
            }

            if (fillable == 0)
            {
                anyDrawn = childAny;
                unresolvedSubCells = uncovered;
                return false;
            }

            int quarters = LodStandInPolicy.StandInQuarters(fillable, quarterStandIns: true);
            int write = branchMark;
            for (int q = 0; q < 4; q++)
            {
                if ((fillable & (1 << q)) == 0)
                {
                    for (int j = childStart[q]; j < childEnd[q]; j++)
                        buffer[write++] = buffer[j];
                    continue;
                }
                if (level == 1) continue; // Uncovered L0 children staged 0 draws.

                // At L2, keep any finer staged L0/L1 draw whose cell has NO populated cluster in L2,
                // and drop only the cells that L2's populated clusters actually cover.
                int l2SubMask = SubCellMaskForQuarter(cells, q & 1, q >> 1);
                for (int j = childStart[q]; j < childEnd[q]; j++)
                {
                    StagedShadowSection e = buffer[j];
                    int eLevel = LodWorld.KeyLevel(e.Key);
                    if (eLevel == 0)
                    {
                        int subBit = LodStandInPolicy.QuarterBit(LodWorld.KeySx(e.Key) & 1, LodWorld.KeySz(e.Key) & 1);
                        if ((l2SubMask & subBit) == 0) buffer[write++] = e;
                    }
                    else
                    {
                        int active = e.Quarters == 0 ? LodStandInPolicy.AllQuarters : e.Quarters;
                        int rem = active & ~l2SubMask;
                        if (rem != 0)
                            buffer[write++] = new StagedShadowSection(e.Key, LodStandInPolicy.StandInQuarters(rem, quarterStandIns: true));
                    }
                }
            }
            count = write;

            buffer[count++] = new StagedShadowSection(key, quarters);
            if (childAny) fallbacks++;
            anyDrawn = true;
            unresolvedSubCells = remainingUncovered;
            return remainingUncovered == 0;
        }
    }

    static bool AnyChildCenterWithinRadius(long l1Key, double centerX, double centerZ, double l0RadSq)
    {
        int baseSx = LodWorld.KeySx(l1Key) << 1;
        int baseSz = LodWorld.KeySz(l1Key) << 1;
        for (int qz = 0; qz < 2; qz++)
        {
            double cz = (baseSz + qz + 0.5) * LodSection.SectionBlocks - centerZ;
            for (int qx = 0; qx < 2; qx++)
            {
                double cx = (baseSx + qx + 0.5) * LodSection.SectionBlocks - centerX;
                if (cx * cx + cz * cz <= l0RadSq) return true;
            }
        }
        return false;
    }
}

/// <summary>
/// Owns the 2048x2048 hardware-PCF depth texture and depth-only framebuffer for the cached 3D LOD
/// shadow map. Created lazily on first render; disposed cleanly with the renderer.
/// </summary>
internal sealed class LodShadowMapTarget : IDisposable
{
    internal int FramebufferId { get; private set; }
    internal int DepthTextureId { get; private set; }
    internal bool Ready => FramebufferId != 0 && DepthTextureId != 0;

    internal bool EnsureCreated()
    {
        if (Ready) return true;
        int tex = GL.GenTexture();
        int fbo = GL.GenFramebuffer();
        if (tex == 0 || fbo == 0)
        {
            if (tex != 0) GL.DeleteTexture(tex);
            if (fbo != 0) GL.DeleteFramebuffer(fbo);
            return false;
        }

        GL.BindTexture(TextureTarget.Texture2D, tex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.DepthComponent24,
            LodShadowMapMath.Resolution, LodShadowMapMath.Resolution, 0,
            PixelFormat.DepthComponent, PixelType.Float, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureCompareMode, (int)TextureCompareMode.CompareRefToTexture);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureCompareFunc, (int)DepthFunction.Less);

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
            TextureTarget.Texture2D, tex, 0);
        GL.DrawBuffer(DrawBufferMode.None);
        GL.ReadBuffer(ReadBufferMode.None);
        FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != FramebufferErrorCode.FramebufferComplete)
        {
            GL.DeleteFramebuffer(fbo);
            GL.DeleteTexture(tex);
            return false;
        }

        FramebufferId = fbo;
        DepthTextureId = tex;
        return true;
    }

    public void Dispose()
    {
        if (FramebufferId != 0) GL.DeleteFramebuffer(FramebufferId);
        if (DepthTextureId != 0) GL.DeleteTexture(DepthTextureId);
        FramebufferId = DepthTextureId = 0;
    }
}
