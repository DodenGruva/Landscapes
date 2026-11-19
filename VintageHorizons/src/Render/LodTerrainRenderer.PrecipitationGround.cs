using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;
using VintageHorizons.Silhouette;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    const int PrecipitationGroundUnit = 9;
    const int GroundWordsPerTile = 8;
    readonly Vec2f precipitationGroundOrigin = new();
    readonly Vec4f precipitationHandoff = new();
    uint[] precipitationGroundData = [];
    uint[] uploadedPrecipitationGround = [];
    int precipitationGroundTexture, groundTextureWidth, groundTextureHeight;

    // Farseer and the weather pass use the same 32-block replacement answers. Reuse this
    // frame's prepared answers where possible, including nearby tiles outside the view whose
    // precipitation can still cross the screen. No GPU read-back or terrain-height sampling.
    unsafe float UploadPrecipitationGround(Vec3d camera)
    {
        if (Silhouettes is not { Enabled: true } silhouettes || !silhouetteShaderOk
            || silhouetteProg is not { LoadError: false }
            || !SilhouetteFogReady || silhouetteMeshes.Count == 0)
            return 0f;

        float start = ApprovedViewDistance() * LodFarDistance.ShaderFadeStartFraction;
        float groundReach = start + Math.Max(1f, silhouettes.ReachBlocks - start - LodFarDistance.ShaderFadeMargin);
        float relevantReach = Math.Min(RainReachBlocks, groundReach);
        double relevantSquared = (double)relevantReach * relevantReach;
        const int blocks = LodSilhouetteTile.TileBlocks;
        int minX = (int)Math.Floor((camera.X - relevantReach) / blocks);
        int minZ = (int)Math.Floor((camera.Z - relevantReach) / blocks);
        int width = (int)Math.Floor((camera.X + relevantReach) / blocks) - minX + 1;
        int height = (int)Math.Floor((camera.Z + relevantReach) / blocks) - minZ + 1;
        int length = width * height * GroundWordsPerTile;
        if (precipitationGroundData.Length < length)
        {
            precipitationGroundData = new uint[length];
            uploadedPrecipitationGround = new uint[length];
            groundTextureWidth = 0;
        }
        Span<uint> data = precipitationGroundData.AsSpan(0, length);
        data.Clear();
        bool any = false;
        for (int z = 0; z < height; z++)
        {
            double relZ = (minZ + z) * (double)blocks - camera.Z;
            double nearestZ = Math.Clamp(0, relZ, relZ + blocks);
            for (int x = 0; x < width; x++)
            {
                if (!silhouetteMeshes.TryGetValue(LodSilhouetteTile.KeyOf(minX + x, minZ + z), out var mesh))
                    continue;
                double relX = (minX + x) * (double)blocks - camera.X;
                double nearestX = Math.Clamp(0, relX, relX + blocks);
                if (nearestX * nearestX + nearestZ * nearestZ > relevantSquared) continue;
                LodSilhouetteCoverage replaced = mesh.FogCoverageFrame == silhouetteFogFrame
                    ? mesh.FogReplacements : SilhouetteStableReplacementCoverage(mesh);
                if (replaced.IsFull) continue;
                any = true;
                int offset = (z * width + x) * GroundWordsPerTile;
                for (int word = 0; word < GroundWordsPerTile; word++)
                    data[offset + word] = ~replaced.IntWord(word);
            }
        }
        if (!any) return 0f;

        precipitationGroundOrigin.X = (float)(minX * (double)blocks - camera.X);
        precipitationGroundOrigin.Y = (float)(minZ * (double)blocks - camera.Z);
        int textureWidth = width * 2;
        bool resize = groundTextureWidth != textureWidth || groundTextureHeight != height;
        Span<uint> uploaded = uploadedPrecipitationGround.AsSpan(0, length);
        if (!resize && data.SequenceEqual(uploaded)) return groundReach;

        if (precipitationGroundTexture == 0) precipitationGroundTexture = GL.GenTexture();
        GL.ActiveTexture(TextureUnit.Texture0 + PrecipitationGroundUnit);
        GL.BindTexture(TextureTarget.Texture2D, precipitationGroundTexture);
        fixed (uint* pixels = data)
        {
            if (resize)
            {
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba32ui, textureWidth, height, 0,
                    PixelFormat.RgbaInteger, PixelType.UnsignedInt, (IntPtr)pixels);
            }
            else
            {
                GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, textureWidth, height,
                    PixelFormat.RgbaInteger, PixelType.UnsignedInt, (IntPtr)pixels);
            }
        }
        groundTextureWidth = textureWidth;
        groundTextureHeight = height;
        data.CopyTo(uploaded);
        return groundReach;
    }

    // The engine's uniform collector skips usampler2D, so resolve the linked location on reload.
    static int PrecipitationGroundSampler(IShaderProgram shader) => shader is ShaderProgramBase native
        ? GL.GetUniformLocation(native.ProgramId, "farseerGround") : -1;

    static (int Texture, int Sampler) CapturePrecipitationGroundBinding()
    {
        GL.ActiveTexture(TextureUnit.Texture0 + PrecipitationGroundUnit);
        return (GL.GetInteger(GetPName.TextureBinding2D), GL.GetInteger(GetPName.SamplerBinding));
    }

    static void RestorePrecipitationGroundBinding((int Texture, int Sampler) binding)
    {
        GL.ActiveTexture(TextureUnit.Texture0 + PrecipitationGroundUnit);
        GL.BindTexture(TextureTarget.Texture2D, binding.Texture);
        GL.BindSampler(PrecipitationGroundUnit, binding.Sampler);
    }

    void BindPrecipitationGround(IShaderProgram shader, int samplerLocation, Vec3d camera, bool hasWeather)
    {
        float groundReach = hasWeather ? UploadPrecipitationGround(camera) : 0f;
        shader.Uniform("precipitationReach", (float)RainReachBlocks);
        shader.Uniform("farseerGroundReach", groundReach);
        shader.Uniform("farseerGroundOrigin", precipitationGroundOrigin);
        // Assign a dedicated unit even on a dry frame. Active samplers of different types cannot
        // share the default unit, and a leftover linear sampler makes an integer texture incomplete.
        GL.Uniform1(samplerLocation, PrecipitationGroundUnit);
        GL.ActiveTexture(TextureUnit.Texture0 + PrecipitationGroundUnit);
        GL.BindTexture(TextureTarget.Texture2D, groundReach > 0f ? precipitationGroundTexture : 0);
        GL.BindSampler(PrecipitationGroundUnit, 0);
    }

    // Vanilla rain starts in a 60-block square and leads the player's horizontal motion by
    // 80 times the engine's motion vector. Leave extra room for the square's corners and drift.
    internal static float LocalPrecipitationRadius(double motionX, double motionZ) =>
        64f + (float)Math.Min(96, 80 * Math.Sqrt(motionX * motionX + motionZ * motionZ));

    void BindPrecipitationHandoff(IShaderProgram shader, Vec3d camera, EntityPlayer player)
    {
        var pos = player.Pos;
        float radius = LocalPrecipitationRadius(pos.Motion.X, pos.Motion.Z);
        precipitationHandoff.X = (float)(pos.X - camera.X);
        precipitationHandoff.Y = (float)(pos.Z - camera.Z);
        precipitationHandoff.Z = radius;
        precipitationHandoff.W = radius + 64f;
        shader.Uniform("precipitationHandoff", precipitationHandoff);
    }

    void ReleasePrecipitationGround()
    {
        if (precipitationGroundTexture != 0) GL.DeleteTexture(precipitationGroundTexture);
        precipitationGroundTexture = groundTextureWidth = groundTextureHeight = 0;
    }
}
