using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VintageHorizons;

/// <summary>
/// The seam fog's colour (owner, 2026-10-18): the game's own fog colour, but steadier. The game
/// blends its fog colour from the base and a list of ambient modifiers in order
/// (AmbientManager.UpdateAmbient, decompiled 1.22.7), then darkens it by the blended scene and
/// fog brightness. Several of those modifiers describe only where the player stands: the
/// weather overhead, a desert storm, a lightning flash, and "blackfogincaves", which pulls the
/// fog to black when little sunlight reaches the player or they are below sea level. Vanilla's
/// fog is thin and near, so it hides that; a bank on the horizon shows the whole sky's worth
/// of fog turning grey the moment a storm passes over the player.
///
/// This repeats the game's blend with those local modifiers at a share of their weight, so a
/// storm or a cave still darkens the fog a little while time of day ("night", "sunglow"), the
/// world's saved ambient and the colour of water or lava over the player's eyes count whole.
/// </summary>
internal static class LodSteadyFogColour
{
    /// <summary>The ambient modifiers that describe only the player's surroundings.</summary>
    internal static readonly string[] LocalModifiers =
        { "weather", "desertstorm", "lightningambient", "blackfogincaves" };

    /// <summary>How much of the local modifiers' weight the seam fog takes (owner: "only part").</summary>
    internal const float LocalShare = 0.3f;

    internal static bool IsLocal(string name) => Array.IndexOf(LocalModifiers, name) >= 0;

    /// <summary>
    /// The game's fog colour blend with the local modifiers' weights scaled by
    /// <paramref name="localShare"/>; 1 reproduces the game's own colour. Writes into
    /// <paramref name="into"/> so a frame allocates nothing.
    /// </summary>
    internal static Vec4f Blend(AmbientModifier baseModifier,
        IEnumerable<KeyValuePair<string, AmbientModifier>> modifiers, float localShare, Vec4f into)
    {
        float[] baseColour = baseModifier.FogColor.Value;
        float r = baseColour[0], g = baseColour[1], b = baseColour[2];
        float scene = baseModifier.SceneBrightness.Value;
        float fogBrightness = baseModifier.FogBrightness.Value;
        float share = Math.Clamp(localShare, 0f, 1f);
        foreach (KeyValuePair<string, AmbientModifier> pair in modifiers)
        {
            AmbientModifier modifier = pair.Value;
            if (modifier == null) continue;
            float scale = IsLocal(pair.Key) ? share : 1f;
            if (modifier.FogColor != null && modifier.FogColor.Value is { Length: >= 3 } colour)
            {
                float w = modifier.FogColor.Weight * scale;
                r = w * colour[0] + (1f - w) * r;
                g = w * colour[1] + (1f - w) * g;
                b = w * colour[2] + (1f - w) * b;
            }
            if (modifier.SceneBrightness != null)
            {
                float w = modifier.SceneBrightness.Weight * scale;
                scene = w * modifier.SceneBrightness.Value + (1f - w) * scene;
            }
            if (modifier.FogBrightness != null)
            {
                float w = modifier.FogBrightness.Weight * scale;
                fogBrightness = w * modifier.FogBrightness.Value + (1f - w) * fogBrightness;
            }
        }
        float brightness = scene * fogBrightness;
        into.Set(r * brightness, g * brightness, b * brightness, 1f);
        return into;
    }

    /// <summary>
    /// Distant terrain's light (dev.19; owner: "we seem to be lighting LOD terrain based on the light
    /// of the current position of the player"): the game's ambient colour blend
    /// (AmbientManager.UpdateAmbient: each modifier's AmbientColor and SceneBrightness in order, the
    /// colour then times the scene brightness), with the local modifiers left out entirely. Time of
    /// day, sunglow, the world's saved ambient and water or lava over the eyes count whole; the
    /// weather where the player stands does not, since far ground is darkened by the clouds over it
    /// (FarCloudShadows) instead. The shader returns to the game's own colour near the seam.
    /// </summary>
    internal static Vec3f SteadyAmbient(AmbientModifier baseModifier,
        IEnumerable<KeyValuePair<string, AmbientModifier>> modifiers, Vec3f into)
    {
        float[] baseColour = baseModifier.AmbientColor.Value;
        float r = baseColour[0], g = baseColour[1], b = baseColour[2];
        float scene = baseModifier.SceneBrightness.Value;
        foreach (KeyValuePair<string, AmbientModifier> pair in modifiers)
        {
            AmbientModifier modifier = pair.Value;
            if (modifier == null || IsLocal(pair.Key)) continue;
            if (modifier.AmbientColor != null && modifier.AmbientColor.Value is { Length: >= 3 } colour)
            {
                float w = modifier.AmbientColor.Weight;
                r = w * colour[0] + (1f - w) * r;
                g = w * colour[1] + (1f - w) * g;
                b = w * colour[2] + (1f - w) * b;
            }
            if (modifier.SceneBrightness != null)
            {
                float w = modifier.SceneBrightness.Weight;
                scene = w * modifier.SceneBrightness.Value + (1f - w) * scene;
            }
        }
        into.Set(r * scene, g * scene, b * scene);
        return into;
    }

    /// <summary>
    /// The game's ambient colour blend with only the local sky-weather modifier ("weather")
    /// omitted, preserving caves ("blackfogincaves"), lightning ("lightningambient"), desert
    /// storms, time of day, sunglow, and underwater tint. Used on patched vanilla world shaders
    /// and at the LOD seam whenever per-pixel cloud shadows are active, so stepping under a local
    /// rain cloud no longer darkens neighboring sunlit valleys.
    /// </summary>
    internal static Vec3f WeatherFreeAmbient(AmbientModifier baseModifier,
        IEnumerable<KeyValuePair<string, AmbientModifier>> modifiers, Vec3f into)
    {
        float[] baseColour = baseModifier.AmbientColor.Value;
        float r = baseColour[0], g = baseColour[1], b = baseColour[2];
        float scene = baseModifier.SceneBrightness.Value;
        foreach (KeyValuePair<string, AmbientModifier> pair in modifiers)
        {
            AmbientModifier modifier = pair.Value;
            if (modifier == null || pair.Key == "weather") continue;
            if (modifier.AmbientColor != null && modifier.AmbientColor.Value is { Length: >= 3 } colour)
            {
                float w = modifier.AmbientColor.Weight;
                r = w * colour[0] + (1f - w) * r;
                g = w * colour[1] + (1f - w) * g;
                b = w * colour[2] + (1f - w) * b;
            }
            if (modifier.SceneBrightness != null)
            {
                float w = modifier.SceneBrightness.Weight;
                scene = w * modifier.SceneBrightness.Value + (1f - w) * scene;
            }
        }
        into.Set(r * scene, g * scene, b * scene);
        return into;
    }

    /// <summary>
    /// How much the weather modifiers where the player stands ("weather" and "desertstorm") dim the
    /// game's ambient brightness relative to the steady ambient without them, 0-1. Excludes
    /// "blackfogincaves" and "lightningambient" so caves or lightning do not alter outdoor cloud
    /// shadows. Used to keep per-pixel cloud shadows on vanilla ground and at the seam from
    /// double-darkening when the game has already dimmed the local sky for overcast or storm weather.
    /// </summary>
    internal static float LocalWeatherDimming(AmbientModifier baseModifier,
        IEnumerable<KeyValuePair<string, AmbientModifier>> modifiers)
    {
        float[] baseColour = baseModifier.AmbientColor.Value;
        float sr = baseColour[0], sg = baseColour[1], sb = baseColour[2];
        float wr = sr, wg = sg, wb = sb;
        float sScene = baseModifier.SceneBrightness.Value;
        float wScene = sScene;
        foreach (KeyValuePair<string, AmbientModifier> pair in modifiers)
        {
            AmbientModifier modifier = pair.Value;
            if (modifier == null) continue;
            bool local = IsLocal(pair.Key);
            bool weather = pair.Key is "weather" or "desertstorm";
            if (local && !weather) continue;
            if (modifier.AmbientColor != null && modifier.AmbientColor.Value is { Length: >= 3 } colour)
            {
                float w = modifier.AmbientColor.Weight;
                wr = w * colour[0] + (1f - w) * wr;
                wg = w * colour[1] + (1f - w) * wg;
                wb = w * colour[2] + (1f - w) * wb;
                if (!local)
                {
                    sr = w * colour[0] + (1f - w) * sr;
                    sg = w * colour[1] + (1f - w) * sg;
                    sb = w * colour[2] + (1f - w) * sb;
                }
            }
            if (modifier.SceneBrightness != null)
            {
                float w = modifier.SceneBrightness.Weight;
                wScene = w * modifier.SceneBrightness.Value + (1f - w) * wScene;
                if (!local)
                    sScene = w * modifier.SceneBrightness.Value + (1f - w) * sScene;
            }
        }
        float steadyLuma = (sr + sg + sb) * sScene / 3f;
        float weatherLuma = (wr + wg + wb) * wScene / 3f;
        if (steadyLuma <= 0.001f) return 0f;
        return 1f - Math.Clamp(weatherLuma / steadyLuma, 0f, 1f);
    }

    /// <summary>
    /// The extra cloud shadow depth needed on top of <paramref name="localWeatherDim"/> so that
    /// <c>(1 - localWeatherDim) * (1 - remaining) == 1 - fullDepth</c>, or 0 when local ambient
    /// dimming already reaches or exceeds <paramref name="fullDepth"/>.
    /// </summary>
    internal static float RemainingCloudDepth(float fullDepth, float localWeatherDim)
    {
        float depth = Math.Clamp(fullDepth, 0f, 1f);
        float dim = Math.Clamp(localWeatherDim, 0f, 0.99f);
        if (depth <= dim) return 0f;
        return Math.Clamp((depth - dim) / (1f - dim), 0f, 1f);
    }

    internal static float RestoredWeatherCloudLoss(Vec3f local, Vec3f seam)
    {
        // At full cover cap the restored light at the original rain brightness, even when
        // the cloud depth dial is below the weather dim. The seam already includes the sun fade.
        float seamLight = seam.X + seam.Y + seam.Z;
        float localLight = local.X + local.Y + local.Z;
        return seamLight > 0f ? 1f - Math.Clamp(localLight / seamLight, 0f, 1f) : 0f;
    }

    /// <summary>
    /// The game's target drop-shadow intensity from the sun and moon with the chosen fog terms.
    /// Below 0.12 the engine decays toward zero instead of setting the target.
    /// </summary>
    internal static float SteadyShadowIntensity(float sunY, float moonY, float moonPhaseBrightness,
        float fogPenalty = 0f)
    {
        float intensity = Math.Max(Math.Clamp(sunY / 20f, 0f, 1f),
            Math.Clamp(moonY / 4f, 0f, 1f) * Math.Min(1f, 2f * moonPhaseBrightness - 0.2f)) - fogPenalty;
        return intensity < 0.12f ? 0f : intensity;
    }
}
