using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// Unified terrain and cloud shadows inside Vintage Story's own world shaders (0.5.3-dev.52).
///
/// Replaces the 0.5.3-dev.45-dev.51 full-screen multiplicative overlay pass at opaque 0.375 with
/// in-memory shader injection via <see cref="VanillaShadowShaderPatcher"/> into
/// <c>getBrightnessFromShadowMap()</c>. Vanilla's shadow maps, distant hill shadows and projected
/// cloud shadows combine with <c>min()</c> before face shading, block-light override, daylight
/// boost and atmospheric fog -- matching cached LOD terrain's exact lighting order and eliminating
/// double-darkening, darkened fog and height-map cave guesses.
/// </summary>
public partial class LodTerrainRenderer
{
    VanillaShadowShaderPatcher? vanillaShadowPatcher;
    readonly Vec3f vanillaShadowSun = new();
    string? vanillaShadowOffReason = "waiting for shader reload";

    /// <summary>How much light the game's own shadows take at full intensity (fogandlight.fsh's 0.5).</summary>
    internal const float GameShadowDarkness = 0.5f;

    /// <summary>Session switch for comparing (`.dlclouds vanillashadows on|off`); not saved.</summary>
    internal bool VanillaTerrainShadowsEnabled { get; set; } = true;

    /// <summary>
    /// Session diagnostic (`.dlclouds shadowsplit on|off`): tints vanilla world pixels by shadow
    /// source -- blue for the game's shadow map, red for distant hill/outer shadows, green for clouds.
    /// </summary>
    internal bool ShadowSplitDebug { get; set; }

    internal string VanillaShadowStatus => vanillaShadowOffReason == null
        ? $"in {vanillaShadowPatcher?.PatchedProgramCount ?? 0} vanilla world shaders"
        : "not on vanilla terrain: " + vanillaShadowOffReason;

    void LoadVanillaShadowShader()
    {
        LoadLodShadowMapShader();
        LoadHorizonShadowMapShader();
        if (vanillaShadowPatcher == null || !vanillaShadowPatcher.Installed)
            vanillaShadowOffReason = "shader hook not installed";
        else if (vanillaShadowPatcher.PatchedProgramCount == 0)
            vanillaShadowOffReason = "no vanilla world shaders patched";
        else
            vanillaShadowOffReason = null;
    }

    void RegisterVanillaShadowStage()
    {
        vanillaShadowPatcher = new VanillaShadowShaderPatcher();
        if (!vanillaShadowPatcher.Install(capi.Logger, BindVanillaWorldShadows))
        {
            vanillaShadowPatcher.Dispose();
            vanillaShadowPatcher = null;
            vanillaShadowOffReason = "shader hook unavailable";
        }
    }

    void UnregisterVanillaShadowStage()
    {
        DisposeLodShadowMap();
        DisposeHorizonShadowMap();
        vanillaShadowPatcher?.Dispose();
        vanillaShadowPatcher = null;
    }

    float steadyWeatherBlend;

    /// <summary>
    /// Computes the shared vanilla/LOD seam lighting once per frame: when per-pixel cloud shadows
    /// are active inside patched vanilla world shaders, smoothly strips the camera-position
    /// "weather" ambient dimming and rain-collapsed DropShadowIntensity so sunlit valleys beside
    /// a rainstorm stay bright with full mountain/tree shadows while clouds darken per pixel.
    /// </summary>
    void UpdateSeamWeatherLighting()
    {
        Vec3f blended = capi.Ambient.BlendedAmbientColor;
        vanillaShadowSun.Set(capi.World.Calendar.SunPositionNormalized);
        float blend = 0f;
        if (VanillaTerrainShadowsEnabled
            && vanillaShadowPatcher is { Installed: true, PatchedProgramCount: > 0 }
            && cloudShadow.On && VanillaCloudProjectionReady && FarCloudShadows.Depth > 0f)
        {
            blend = CloudSunFade(vanillaShadowSun);
        }
        steadyWeatherBlend = blend;
        steadyWeatherActive = blend > 0f;
        seamAmbient.Set(
            blended.X + (weatherFreeAmbient.X - blended.X) * blend,
            blended.Y + (weatherFreeAmbient.Y - blended.Y) * blend,
            blended.Z + (weatherFreeAmbient.Z - blended.Z) * blend);
        effectiveLocalWeatherDim = localWeatherDim * (1f - blend);
        seamShadowIntensity = EffectiveSeamShadowIntensity();
    }

    float EffectiveSeamShadowIntensity()
    {
        float dropShadow = Math.Clamp(capi.Render.ShaderUniforms.DropShadowIntensity, 0f, 1f);
        return dropShadow + (steadyShadowIntensity - dropShadow) * steadyWeatherBlend;
    }

    /// <summary>
    /// Terrain shadow strength at the vanilla/LOD seam: matches the game's own shadow darkness
    /// (<see cref="GameShadowDarkness"/> times effective seam shadow intensity, scaled by the dial
    /// relative to default) when vanilla shadows are on, or the dial times low-sun fade when off.
    /// Shared by both vanilla world shaders and cached LOD terrain at <c>vhSteady == 0</c>.
    /// </summary>
    internal float SeamTerrainShadow(Vec3f sun)
    {
        if (!TerrainShadowsDrawable) return 0f;
        float strength = ClientSettings.ShadowMapQuality > 0
            ? GameShadowDarkness * EffectiveSeamShadowIntensity()
                * TerrainShadowStrength / CloudLook.Default.TerrainShadows
            : TerrainShadowStrength * SmoothStep(0.003f, 0.05f, sun.Y);
        return Math.Clamp(strength, 0f, 1f);
    }

    bool SeamBandOwnsPixels => blendPipelineEnabled && readinessMaskActive && readinessMask != null
        && seamFieldActive && seamField != null && seamFieldTexture != null;

    /// <summary>
    /// Full overcast cloud shadow darkness on vanilla world geometry after accounting for how much
    /// the game's local weather ambient is still dimming the scene (<see cref="effectiveLocalWeatherDim"/>).
    /// Matches <c>vhCloudDepthHere</c> on cached LOD terrain at <c>vhSteady == 0</c>; sun height and
    /// <see cref="FarCloudShadows.SeamFade"/> travel separately in <see cref="VanillaCloudMixScale"/>
    /// so partial cloud cover and seam fade interpolate cleanly between clear-sky and overcast caps.
    /// </summary>
    internal float VanillaCloudShadowStrength()
    {
        if (!cloudShadow.On || !VanillaCloudProjectionReady || FarCloudShadows.Depth <= 0f) return 0f;
        float remaining = LodSteadyFogColour.RemainingCloudDepth(FarCloudShadows.Depth, effectiveLocalWeatherDim);
        return Math.Clamp(remaining, 0f, 1f);
    }

    /// <summary>
    /// Shared sun-elevation and daylight ramp for cloud shadow blending and steady-weather
    /// restoration, keeping both ramps locked together at dawn and dusk.
    /// </summary>
    internal float CloudSunFade(Vec3f sun) =>
        SmoothStep(0f, 0.15f, sun.Y)
        * SmoothStep(0.15f, 0.5f, Math.Max(0f, capi.World.Calendar.DayLightStrength));

    /// <summary>
    /// Cloud blend weight scale on vanilla world geometry (sun height times seam keep). Applies
    /// <see cref="FarCloudShadows.SeamFade"/> only when the seam band actually owns pixels
    /// (<c>bandWeight == 1</c> at the edge on LOD); when the seam band is off, keeps full blend on both sides.
    /// </summary>
    internal float VanillaCloudMixScale(Vec3f sun)
    {
        if (!cloudShadow.On || !VanillaCloudProjectionReady || FarCloudShadows.Depth <= 0f) return 0f;
        float sunFade = CloudSunFade(sun);
        if (sunFade <= 0f) return 0f;
        float seamKeep = SeamBandOwnsPixels ? 1f - Math.Clamp(FarCloudShadows.SeamFade, 0f, 1f) : 1f;
        return Math.Clamp(sunFade * seamKeep, 0f, 1f);
    }

    static float SmoothStep(float from, float to, float x)
    {
        float t = Math.Clamp((x - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    void BindVanillaWorldShadows(ShaderProgramBase program)
    {
        // Always assign dedicated sampler units so our sampler2D uniforms never default to unit 0
        // and collide with sampler2DShadow (shadowMapFar) even when disabled.
        AssignSamplerUnit(program, "vhShadowHeights");
        AssignSamplerUnit(program, "vhFineShadowHeights");
        AssignSamplerUnit(program, "vhCloudShadowBounds");
        AssignSamplerUnit(program, "vhCloudShadowProjection");
        AssignSamplerUnit(program, "vhLodShadowMap");
        AssignSamplerUnit(program, "vhHorizonShadowMap");

        // Distant lightning's ground glow on vanilla terrain (dev.90), whatever the shadows do.
        ApplyGroundLightning(program, vanilla: true);

        if (!VanillaTerrainShadowsEnabled)
        {
            SetUniform(program, "vhVanillaShadowsOn", 0);
            SetUniform(program, "vhSteadyWeatherOn", 0);
            vanillaShadowOffReason = "switched off";
            return;
        }
        if (!preparedFrameReady || capi.World?.Player?.Entity == null)
        {
            SetUniform(program, "vhVanillaShadowsOn", 0);
            SetUniform(program, "vhSteadyWeatherOn", 0);
            return;
        }

        vanillaShadowSun.Set(capi.World.Calendar.SunPositionNormalized);
        float direct = SeamTerrainShadow(vanillaShadowSun);
        float cloudMixScale = VanillaCloudMixScale(vanillaShadowSun);
        bool cloudFade = cloudMixScale > 0f;
        float cloudStrength = cloudFade ? VanillaCloudShadowStrength() : 0f;
        bool terrainOn = direct > 0f && TerrainShadowsDrawable;
        bool active = terrainOn || cloudFade || steadyWeatherActive;

        if (!active && !ShadowSplitDebug)
        {
            SetUniform(program, "vhVanillaShadowsOn", 0);
            SetUniform(program, "vhSteadyWeatherOn", 0);
            vanillaShadowOffReason = !TerrainShadowsDrawable && !cloudShadow.On
                ? "terrain and cloud shadows are off"
                : "the sun is down or hidden";
            return;
        }

        int fallbackTex = shadowHeights.TextureId != 0 ? shadowHeights.TextureId
            : cloudShadowProjectionTexture != 0 ? cloudShadowProjectionTexture : 0;
        if (fallbackTex == 0)
        {
            SetUniform(program, "vhVanillaShadowsOn", 0);
            SetUniform(program, "vhSteadyWeatherOn", 0);
            return;
        }

        SetUniform(program, "vhVanillaShadowsOn", 1);
        SetUniform(program, "vhSteadyWeatherOn", steadyWeatherActive ? 1 : 0);
        if (steadyWeatherActive)
        {
            SetUniform(program, "vhSeamAmbient", seamAmbient);
            SetUniform(program, "vhSeamShadowIntensity", EffectiveSeamShadowIntensity());
        }
        SetUniform(program, "vhCameraY", (float)camPos.Y);
        SetUniform(program, "vhSunPos", vanillaShadowSun);
        SetUniform(program, "vhDirectShadow", terrainOn ? direct : 0f);
        SetUniform(program, "vhShadowContrast", Math.Clamp(ShadowFaceContrast, 0f, 1f));
        SetUniform(program, "vhShadowSplitDebug", ShadowSplitDebug ? 1 : 0);

        // Cloud shadow projection (shared with cached LOD terrain).
        SetUniform(program, "vhCloudFadeOn", cloudFade ? 1 : 0);
        SetUniform(program, "vhCloudShadowStrength", cloudStrength);
        SetUniform(program, "vhCloudMixScale", cloudMixScale);
        bool currentProj = cloudShadowProjectionFrame == frameCounter;
        bool bounds = cloudFade && projectedCloudBounds && weatherBoundsTexture != 0;
        SetUniform(program, "vhCloudShadowBoundsReady", bounds ? 1 : 0);
        SetUniform(program, "vhCloudProjection", projectedCloudSlopeX, projectedCloudSlopeZ,
            cloudFade ? 2f / cloudShadowProjectionSize : 0f, (float)CloudShadowProjectionPadding);
        SetUniform(program, "vhCloudOrigin",
            currentProj ? projectedCloudOriginX : cloudShadow.OriginX,
            currentProj ? projectedCloudOriginZ : cloudShadow.OriginZ);
        SetUniform(program, "vhCloudLevel", currentProj ? projectedCloudLevel : cloudShadow.CloudLevel);
        SetUniform(program, "vhCloudTileSize", Math.Max(1f, currentProj ? projectedCloudTileSize : cloudShadow.TileSize));

        // Terrain height maps (coarse hills + fine outer shadows outside vanilla's shadow range).
        LodShadowHeightField.Shape coarse = LodShadowHeightField.Coarse;
        SetUniform(program, "vhShadowWrap", (float)RainWrap(camPos.X, coarse.SpanBlocks),
            (float)RainWrap(camPos.Z, coarse.SpanBlocks));
        SetUniform(program, "vhShadowSpan", (float)coarse.SpanBlocks);
        SetUniform(program, "vhShadowReach", coarse.ReachBlocks);

        bool small = terrainOn && SmallShadowsDrawable;
        bool map3d = terrainOn && LodShadowMapReady;
        bool horizon = terrainOn && HorizonShadowMapReady;
        SetUniform(program, "vhSmallShadowShare", (map3d || small) ? SmallShadowShare : 0f);
        LodShadowHeightField.Shape fine = LodShadowHeightField.Fine;
        SetUniform(program, "vhFineShadowWrap", (float)RainWrap(camPos.X, fine.SpanBlocks),
            (float)RainWrap(camPos.Z, fine.SpanBlocks));
        SetUniform(program, "vhFineShadowSpan", (float)fine.SpanBlocks);
        SetUniform(program, "vhFineShadowReach", fine.ReachBlocks);
        SetUniform(program, "vhLodShadowMapReady", map3d ? 1 : 0);
        SetUniform(program, "vhHorizonShadowReady", horizon ? 1 : 0);
        if (map3d)
        {
            SetUniformMatrix(program, "vhLodShadowMatrix", lodShadowSampleMatrix);
            SetUniform(program, "vhLodShadowOffset",
                (float)(camPos.X - lodShadowCenter.X),
                (float)(camPos.Y - lodShadowCenter.Y),
                (float)(camPos.Z - lodShadowCenter.Z));
            SetUniform(program, "vhLodShadowFade", LodShadowMapMath.FadeStartBlocks, LodShadowMapMath.FadeEndBlocks);
        }

        // Near-caster edge preservation: casters well inside vanilla's drawn chunks and far shadow box
        // keep vanilla's crisp voxel shadow edge; distant hills cast all the way to the player.
        var uniforms = capi.Render.ShaderUniforms;
        bool hasVanillaShadowMap = ClientSettings.ShadowMapQuality > 0
            && uniforms.ToShadowMapSpaceMatrixFar is { Length: 16 };
        float farRange = uniforms.ShadowRangeFar > 0f ? uniforms.ShadowRangeFar * 0.85f : float.MaxValue;
        float castReach = hasVanillaShadowMap
            ? Math.Max(0f, Math.Min(ApprovedViewDistance() - 48f, farRange))
            : 0f;
        SetUniform(program, "vhVanillaCastReach", castReach);
        if (hasVanillaShadowMap)
            SetUniformMatrix(program, "vhVanillaShadowMatrix", uniforms.ToShadowMapSpaceMatrixFar);

        int prevActive = GL.GetInteger(GetPName.ActiveTexture);
        BindSampler2D(program, "vhShadowHeights", terrainOn || vanillaBoltShadows ? shadowHeights.TextureId : fallbackTex);
        BindSampler2D(program, "vhFineShadowHeights", small ? fineShadowHeights.TextureId : fallbackTex);
        BindSampler2D(program, "vhCloudShadowBounds", bounds ? weatherBoundsTexture : fallbackTex);
        BindSampler2D(program, "vhCloudShadowProjection", cloudFade ? cloudShadowProjectionTexture : fallbackTex);
        int depthTex = SafeLodShadowDepthTextureId();
        if (depthTex != 0) BindSampler2D(program, "vhLodShadowMap", depthTex);
        BindSampler2D(program, "vhHorizonShadowMap", horizon ? horizonShadowTexture : fallbackTex);
        GL.ActiveTexture((TextureUnit)prevActive);

        vanillaShadowOffReason = null;
    }

    static void AssignSamplerUnit(ShaderProgramBase program, string name)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0
            && program.textureLocations.TryGetValue(name, out int unit))
            GL.Uniform1(loc, unit);
    }

    static void BindSampler2D(ShaderProgramBase program, string name, int textureId)
    {
        if (!program.uniformLocations.TryGetValue(name, out int loc) || loc < 0) return;
        if (!program.textureLocations.TryGetValue(name, out int unit)) return;
        GL.Uniform1(loc, unit);
        GL.ActiveTexture(TextureUnit.Texture0 + unit);
        GL.BindTexture(TextureTarget.Texture2D, textureId);
        // Clear any leftover sampler object from earlier stages (G363) without touching TextureWrapT.
        GL.BindSampler(unit, 0);
    }

    static void SetUniform(ShaderProgramBase program, string name, int value)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform1(loc, value);
    }

    static void SetUniform(ShaderProgramBase program, string name, float value)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform1(loc, value);
    }

    static void SetUniform(ShaderProgramBase program, string name, float x, float y)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform2(loc, x, y);
    }

    static void SetUniform(ShaderProgramBase program, string name, float x, float y, float z)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform3(loc, x, y, z);
    }

    static void SetUniform(ShaderProgramBase program, string name, Vec3f value)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform3(loc, value.X, value.Y, value.Z);
    }

    static void SetUniform(ShaderProgramBase program, string name, float x, float y, float z, float w)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.Uniform4(loc, x, y, z, w);
    }

    static void SetUniformMatrix(ShaderProgramBase program, string name, float[] matrix)
    {
        if (program.uniformLocations.TryGetValue(name, out int loc) && loc >= 0)
            GL.UniformMatrix4(loc, 1, false, matrix);
    }
}
