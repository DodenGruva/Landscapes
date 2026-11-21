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
        float[] sampleMatrix)
    {
        snappedCenter = new Vec3d(camPos.X, camPos.Y, camPos.Z);
        double len = Math.Sqrt(sunDir.X * (double)sunDir.X + sunDir.Y * (double)sunDir.Y + sunDir.Z * (double)sunDir.Z);
        if (len < 1e-5 || sunDir.Y / len < MinSunY) return false;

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
