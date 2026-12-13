using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    const int RainFoldNoiseUnit = 12;
    internal const int RainCurtainWidth = 128, RainCurtainHeight = 32, RainCurtainDepth = 128;
    int rainFoldNoiseTexture;
    int orderedRainFoldSampler = -1, skippingRainFoldSampler = -1;

    static int RainFoldNoiseSampler(IShaderProgram shader) =>
        shader is ShaderProgramBase { LoadError: false, ProgramId: > 0 } native
            ? GL.GetUniformLocation(native.ProgramId, "rainFoldNoise") : -1;

    static (int Texture, int Sampler) CaptureRainFoldBinding()
    {
        GL.ActiveTexture(TextureUnit.Texture0 + RainFoldNoiseUnit);
        return (GL.GetInteger(GetPName.TextureBinding3D), GL.GetInteger(GetPName.SamplerBinding));
    }

    static void RestoreRainFoldBinding((int Texture, int Sampler) binding)
    {
        GL.ActiveTexture(TextureUnit.Texture0 + RainFoldNoiseUnit);
        GL.BindTexture(TextureTarget.Texture3D, binding.Texture);
        GL.BindSampler(RainFoldNoiseUnit, binding.Sampler);
    }

    void BindRainFoldNoise()
    {
        GL.ActiveTexture(TextureUnit.Texture0 + RainFoldNoiseUnit);
        GL.BindSampler(RainFoldNoiseUnit, 0);
        if (rainFoldNoiseTexture == 0) rainFoldNoiseTexture = UploadRainFoldNoise();
        else GL.BindTexture(TextureTarget.Texture3D, rainFoldNoiseTexture);
    }

    static int UploadRainFoldNoise()
    {
        int texture = GL.GenTexture();
        if (texture == 0) throw new InvalidOperationException("could not create the rain curtain noise texture");
        const TextureTarget target = TextureTarget.Texture3D;
        LodGlPixelUnpackGuard unpackGuard = LodGlPixelUnpackGuard.CaptureAndReset(alignment: 4, include3D: true);
        try
        {
            GL.BindTexture(target, texture);
            GL.TexParameter(target, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
            GL.TexParameter(target, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(target, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            GL.TexParameter(target, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            GL.TexParameter(target, TextureParameterName.TextureWrapR, (int)TextureWrapMode.Repeat);
            GL.TexImage3D(target, 0, PixelInternalFormat.Rgba8, RainCurtainWidth, RainCurtainHeight, RainCurtainDepth,
                0, PixelFormat.Rgba, PixelType.UnsignedByte, MakeRainCurtainNoise());
            GL.GenerateMipmap(GenerateMipmapTarget.Texture3D);
            ErrorCode error = GL.GetError();
            if (error != ErrorCode.NoError)
                throw new InvalidOperationException("rain curtain noise texture upload: " + error);
            return texture;
        }
        catch
        {
            GL.DeleteTexture(texture);
            throw;
        }
        finally
        {
            unpackGuard.Restore();
        }
    }

    static float RainCurtainLatticeHash(uint x, uint y, uint z, uint salt)
    {
        uint h = unchecked((x * 2654435761u) ^ (y * 2246822519u) ^ (z * 3266489917u) ^ salt);
        h = unchecked((h ^ (h >> 16)) * 668265263u);
        return ((h ^ (h >> 15)) & 0xFFFFu) / 65535f;
    }

    static float[] BuildPeriodicCurtainOctave(int wx, int wy, int wz, int cx, int cy, int cz, uint salt)
    {
        var lattice = new float[cz * cy * cx];
        int lidx = 0;
        for (uint z = 0; z < cz; z++)
        for (uint y = 0; y < cy; y++)
        for (uint x = 0; x < cx; x++)
            lattice[lidx++] = RainCurtainLatticeHash(x, y, z, salt);

        static void BuildAxis(int w, int c, int[] i0, int[] i1, float[] f)
        {
            for (int i = 0; i < w; i++)
            {
                float pos = (i + 0.5f) * c / w;
                int floorPos = (int)MathF.Floor(pos);
                int a = floorPos % c;
                if (a < 0) a += c;
                i0[i] = a;
                i1[i] = (a + 1) % c;
                float t = pos - floorPos;
                f[i] = t * t * (3f - 2f * t);
            }
        }

        int[] x0 = new int[wx], x1 = new int[wx];
        int[] y0 = new int[wy], y1 = new int[wy];
        int[] z0 = new int[wz], z1 = new int[wz];
        float[] fx = new float[wx], fy = new float[wy], fz = new float[wz];
        BuildAxis(wx, cx, x0, x1, fx);
        BuildAxis(wy, cy, y0, y1, fy);
        BuildAxis(wz, cz, z0, z1, fz);

        var grid = new float[wx * wy * wz];
        int strideZ = cy * cx;
        int idx = 0;
        for (int z = 0; z < wz; z++)
        {
            int oz0 = z0[z] * strideZ;
            int oz1 = z1[z] * strideZ;
            float wzf = fz[z];
            for (int y = 0; y < wy; y++)
            {
                int row00 = oz0 + y0[y] * cx;
                int row01 = oz0 + y1[y] * cx;
                int row10 = oz1 + y0[y] * cx;
                int row11 = oz1 + y1[y] * cx;
                float wyf = fy[y];
                for (int x = 0; x < wx; x++)
                {
                    int ax = x0[x], bx = x1[x];
                    float wxf = fx[x];
                    float c00 = lattice[row00 + ax] + (lattice[row00 + bx] - lattice[row00 + ax]) * wxf;
                    float c01 = lattice[row01 + ax] + (lattice[row01 + bx] - lattice[row01 + ax]) * wxf;
                    float c10 = lattice[row10 + ax] + (lattice[row10 + bx] - lattice[row10 + ax]) * wxf;
                    float c11 = lattice[row11 + ax] + (lattice[row11 + bx] - lattice[row11 + ax]) * wxf;
                    float c0 = c00 + (c01 - c00) * wyf;
                    float c1 = c10 + (c11 - c10) * wyf;
                    grid[idx++] = c0 + (c1 - c0) * wzf;
                }
            }
        }
        return grid;
    }

    static float RainCurtainSmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    // Pre-baked 512x512x512-block periodic 3D noise volume (128x32x128 RGBA8, 2 MiB):
    // R = multi-octave organic edge noise (broad + wisps + ribbons),
    // G = multi-octave rain curtain density, B = fine vertical ribbons, A = 64-block billow noise.
    internal static byte[] MakeRainCurtainNoise()
    {
        const int wx = RainCurtainWidth, wy = RainCurtainHeight, wz = RainCurtainDepth;
        float[] broad = BuildPeriodicCurtainOctave(wx, wy, wz, 4, 3, 4, 0x1B873593u);
        float[] wisps = BuildPeriodicCurtainOctave(wx, wy, wz, 16, 5, 16, 0x85EBCA6Bu);
        float[] ribbons = BuildPeriodicCurtainOctave(wx, wy, wz, 32, 4, 32, 0xC2B2AE35u);
        float[] billow = BuildPeriodicCurtainOctave(wx, wy, wz, 8, 8, 8, 0x27D4EB2Fu);

        int count = wx * wy * wz;
        var texels = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            float b = broad[i], w = wisps[i], r = ribbons[i], bl = billow[i];
            float edge = b * 0.50f + w * 0.34f + r * 0.16f;
            float curtain = RainCurtainSmoothStep(0.14f, 0.86f,
                b * 0.45f + RainCurtainSmoothStep(0.20f, 0.82f, w) * 0.35f + RainCurtainSmoothStep(0.28f, 0.80f, r) * 0.20f);
            int o = i * 4;
            texels[o] = (byte)Math.Clamp((int)MathF.Round(edge * 255f), 0, 255);
            texels[o + 1] = (byte)Math.Clamp((int)MathF.Round(curtain * 255f), 0, 255);
            texels[o + 2] = (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
            texels[o + 3] = (byte)Math.Clamp((int)MathF.Round(bl * 255f), 0, 255);
        }
        return texels;
    }
}
