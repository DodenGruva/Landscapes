using System.Reflection;
using FluffyClouds;
using HarmonyLib;
using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Rain clouds (0.5.3-dev.16): a raining tile's cloud is raised to a thick, dark rain cloud, by the
/// game's own rain rule and eased at the game's own speed, and the game still has every member the
/// patch reads. The pass itself runs on the game's cloud thread, so the rules are checked here.
/// </summary>
public static class RainCloudChecks
{
    public static void Run(Check c)
    {
        GameMembers(c);
        RainRule(c);
        Floors(c);
        EasingIsTheGames(c);
    }

    static void GameMembers(Check c)
    {
        Type map = typeof(CloudRendererMap);
        c.True(AccessTools.DeclaredMethod(map, RainClouds.PassMethodName, new[] { typeof(int) }) is { } pass
                && pass.GetParameters()[0].Name == "changeSpeed",
            "the game's tile pass still takes changeSpeed, which the postfix reads by name");
        c.True(AccessTools.Field(map, "Tiles")?.FieldType == typeof(CloudTile[]), "the map still holds its tiles in Tiles");
        c.True(AccessTools.Field(typeof(CloudTile), "lerpRainCloudOverlay")?.FieldType == typeof(float),
            "each tile still keeps its rain cloudiness");
        foreach (string name in new[] { "TargetThickness", "TargetCloudOpaquenes", "TargetBrightnes", "TargetThinCloudMode",
                     "SelfThickness", "CloudOpaqueness", "Brightness", "ThinCloudMode", "GridXOffset", "GridZOffset" })
            c.True(typeof(CloudTile).GetField(name, BindingFlags.Public | BindingFlags.Instance)?.FieldType == typeof(short),
                $"CloudTile.{name} is still a short");
    }

    static void RainRule(Check c)
    {
        // WeatherSystemBase's climate event: Rainfall = clamp(cloudness - 0.5), RainCloudOverlay = clamp(cloudness).
        c.Eq(0f, RainClouds.Precipitation(0.5f), "half rain-cloudy is still dry, as in the game");
        c.Near(0.3, RainClouds.Precipitation(0.8f), 1e-6, "above half way the excess is the rain");
        c.Eq(0f, RainClouds.Share(0f), "a dry tile gets no rain cloud");
        c.Eq(1f, RainClouds.Share(RainClouds.FullRain), "steady rain gets the whole rain cloud");
        c.True(RainClouds.Share(0.02f) > 0f && RainClouds.Share(0.02f) < 1f, "light rain a share of it");
    }

    static void Floors(Check c)
    {
        c.Eq((short)(RainClouds.ThicknessFloor * 32767f), RainClouds.Floor(100, RainClouds.ThicknessFloor),
            "a thin tile is raised to the rain cloud's thickness");
        c.Eq((short)32000, RainClouds.Floor(32000, RainClouds.ThicknessFloor), "a thicker one keeps its own");
        c.True(RainClouds.Cover(32767, 32767) == 1f && RainClouds.Cover(0, 32767) == 0f,
            "cover is cloudmap.fsh's opacity, solid at full opaqueness and empty at none");
    }

    static void EasingIsTheGames(Check c)
    {
        MethodInfo lerp = AccessTools.DeclaredMethod(typeof(CloudRendererMap), "LerpTileValue")!;
        var map = (CloudRendererMap)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CloudRendererMap));
        bool same = true;
        foreach (int target in new[] { 0, 500, 16000, 32767 })
        foreach (int current in new[] { 0, 499, 20000, 32767 })
        foreach (int speed in new[] { 1, 32, 32767 })
        {
            short game = (short)lerp.Invoke(map, new object[] { target, current, speed })!;
            if (game != RainClouds.Ease(target, current, speed)) same = false;
        }
        c.True(same, "a raised tile eases toward its target exactly as the game eases any tile");
    }
}
