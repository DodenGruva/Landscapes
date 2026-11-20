using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    const int RainFoldNoiseUnit = 12;
    const int RainFoldWidth = 64, RainFoldHeight = 32, RainFoldDepth = 64;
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
        if (texture == 0) throw new InvalidOperationException("could not create the rain fold texture");
        const TextureTarget target = TextureTarget.Texture3D;
        try
        {
            GL.BindTexture(target, texture);
            GL.TexParameter(target, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            GL.TexParameter(target, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(target, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            GL.TexParameter(target, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            GL.TexParameter(target, TextureParameterName.TextureWrapR, (int)TextureWrapMode.Repeat);
            GL.TexImage3D(target, 0, PixelInternalFormat.R16, RainFoldWidth, RainFoldHeight, RainFoldDepth,
                0, PixelFormat.Red, PixelType.UnsignedShort, MakeRainFoldNoise());
            ErrorCode error = GL.GetError();
            if (error != ErrorCode.NoError)
                throw new InvalidOperationException("rain fold texture upload: " + error);
            return texture;
        }
        catch
        {
            GL.DeleteTexture(texture);
            throw;
        }
    }

    // The old noise repeated every 8192 blocks on each axis. A fold lattice point
    // is 128 by 256 by 128 blocks, yielding 64 by 32 by 64 16-bit values.
    internal static ushort[] MakeRainFoldNoise()
    {
        var texels = new ushort[RainFoldWidth * RainFoldHeight * RainFoldDepth];
        int index = 0;
        for (uint z = 0; z < RainFoldDepth; z++)
        for (uint y = 0; y < RainFoldHeight; y++)
        for (uint x = 0; x < RainFoldWidth; x++)
        {
            uint h = unchecked(x * 2654435761u ^ y * 2246822519u ^ z * 3266489917u);
            h = unchecked((h ^ (h >> 16)) * 668265263u);
            texels[index++] = unchecked((ushort)(h ^ (h >> 15)));
        }
        return texels;
    }
}
