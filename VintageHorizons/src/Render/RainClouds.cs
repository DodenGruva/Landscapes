using System.Reflection;
using FluffyClouds;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using CloudTile = FluffyClouds.CloudTile;

namespace VintageHorizons.Render;

/// <summary>
/// Rain has a cloud above it (0.5.3-dev.16; owner, 2026-11-17: "rain requires clouds; if the cloud
/// map does not have clouds where it is actually raining, we need to put them there").
///
/// <para>The game gives each cloud tile a target thickness, opacity, brightness and flatness from
/// the weather, then eases the tile toward it (<c>CloudRendererMap.UpdateCloudTilesOffThread</c>).
/// Where it rains it only leans the tile toward its rain-cloud pattern by the tile's rain cloudiness
/// (<c>lerpRainCloudOverlay</c>), so light rain could fall from a thin sheet. Rain at a tile is the
/// game's own rule, rain cloudiness less one half (<c>WeatherSystemBase</c>'s climate event), held
/// on every tile: the game's own near the player, the far-weather fill's beyond.</para>
///
/// <para>After the game's pass, every raining tile's targets get a floor: thick, nearly opaque,
/// darker and not flat, scaled by <see cref="Strength"/> and by how hard it rains. The tile is
/// then eased toward the raised target from where it stood before the pass, at the game's own
/// speed, so a rain cloud builds and clears as smoothly as any other. Near tiles included (owner:
/// "I'm okay changing some vanilla behavior to sensibly fit with our mod"). Only while Far Clouds
/// is on; fails soft by name like the rest.</para>
/// </summary>
internal static class RainClouds
{
    internal const string HarmonyId = FarClouds.HarmonyId + ".rainclouds";
    internal const string PassMethodName = "UpdateCloudTilesOffThread";

    /// <summary>The floors at full strength and full rain, as shares of the game's 0-1 range.</summary>
    internal const float ThicknessFloor = 0.85f;
    internal const float OpaquenessFloor = 0.9f;
    internal const float Darkening = 0.35f;

    /// <summary>Rain this hard or harder gets the whole floor; lighter rain a share of it.</summary>
    internal const float FullRain = 0.15f;

    static readonly object gate = new();
    static Harmony? harmony;
    static MethodInfo? patched;
    static AccessTools.FieldRef<CloudTile, float>? overlayRef;
    static ILogger? logger;

    static volatile float strength = CloudLook.Default.RainClouds;
    static volatile bool failed;
    static int failLogged;
    static volatile int lastRaised = -1;
    static volatile float playerCover;

    // The cloud thread's copy of each tile's values before the game's pass: thickness, opacity,
    // brightness and flatness, four per tile. Only the thread running a pass touches it.
    static short[] before = Array.Empty<short>();

    internal static bool Installed => Volatile.Read(ref patched) != null;
    internal static bool Failed => failed;
    internal static float Strength { get => strength; set => strength = Math.Clamp(value, 0f, 1f); }

    /// <summary>Tiles the last pass gave a rain cloud; -1 before any pass ran it.</summary>
    internal static int LastRaised => lastRaised;

    /// <summary>
    /// How solid the cloud over the player's own tile is, 0-1, from the last pass: the game dims the
    /// whole view under its own cloud, so cloud shadows near vanilla terrain give way by this much.
    /// </summary>
    internal static float PlayerCover => playerCover;

    internal static string? NotAvailableReason { get; private set; } = "Far Clouds is not installed";

    internal static void Install(ILogger log, Type mapType)
    {
        lock (gate)
        {
            logger = log;
            if (patched != null) return;
            try
            {
                MethodInfo? pass = AccessTools.DeclaredMethod(mapType, PassMethodName, new[] { typeof(int) });
                string? reason = null;
                if (pass == null) reason = $"{PassMethodName}(int) is missing";
                else if (AccessTools.Field(mapType, "Tiles")?.FieldType != typeof(CloudTile[])) reason = "CloudRendererMap.Tiles is missing";
                else if (AccessTools.Field(typeof(CloudTile), "lerpRainCloudOverlay")?.FieldType != typeof(float))
                    reason = "CloudTile.lerpRainCloudOverlay is missing";
                if (reason != null)
                {
                    NotAvailableReason = reason;
                    log.Warning("[Landscapes] rain clouds are not available on this game version ({0}); rain still falls "
                        + "under the game's own clouds.", reason);
                    return;
                }
                overlayRef = AccessTools.FieldRefAccess<CloudTile, float>("lerpRainCloudOverlay");
                harmony ??= new Harmony(HarmonyId);
                harmony.Patch(pass!,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(RainClouds), nameof(BeforePass))),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(RainClouds), nameof(AfterPass))));
                Volatile.Write(ref patched, pass);
                NotAvailableReason = null;
            }
            catch (Exception e)
            {
                NotAvailableReason = "the hook could not be applied: " + e.Message;
                log.Warning("[Landscapes] rain clouds are not available on this game version ({0}).", NotAvailableReason);
            }
        }
    }

    internal static void Uninstall()
    {
        lock (gate)
        {
            MethodInfo? pass = patched;
            if (pass == null) return;
            try
            {
                harmony?.Unpatch(pass, HarmonyPatchType.All, HarmonyId);
            }
            catch
            {
            }
            Volatile.Write(ref patched, null);
            NotAvailableReason = "Far Clouds is not installed";
            lastRaised = -1;
        }
    }

    static bool Active => !failed && FarClouds.Enabled && strength > 0f;

    internal static void BeforePass(CloudTile[] ___Tiles)
    {
        if (!Active || ___Tiles == null) return;
        try
        {
            if (before.Length != ___Tiles.Length * 4) before = new short[___Tiles.Length * 4];
            for (int i = 0; i < ___Tiles.Length; i++)
            {
                CloudTile t = ___Tiles[i];
                int at = i * 4;
                before[at] = t.SelfThickness;
                before[at + 1] = t.CloudOpaqueness;
                before[at + 2] = t.Brightness;
                before[at + 3] = t.ThinCloudMode;
            }
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    internal static void AfterPass(CloudTile[] ___Tiles, int changeSpeed)
    {
        if (!Active || ___Tiles == null || before.Length != ___Tiles.Length * 4) return;
        try
        {
            float s = strength;
            int raised = 0;
            for (int i = 0; i < ___Tiles.Length; i++)
            {
                CloudTile t = ___Tiles[i];
                if (t.GridXOffset == 0 && t.GridZOffset == 0)
                    playerCover = Cover(t.CloudOpaqueness, t.SelfThickness);
                float share = s * Share(Precipitation(overlayRef!(t)));
                if (share <= 0f) continue;
                raised++;
                int at = i * 4;
                t.TargetThickness = Floor(t.TargetThickness, ThicknessFloor * share);
                t.TargetCloudOpaquenes = Floor(t.TargetCloudOpaquenes, OpaquenessFloor * share);
                t.TargetBrightnes = (short)(t.TargetBrightnes * (1f - Darkening * share));
                t.TargetThinCloudMode = (short)(t.TargetThinCloudMode * (1f - share));
                t.SelfThickness = Ease(t.TargetThickness, before[at], changeSpeed);
                t.CloudOpaqueness = Ease(t.TargetCloudOpaquenes, before[at + 1], changeSpeed);
                t.Brightness = Ease(t.TargetBrightnes, before[at + 2], changeSpeed);
                t.ThinCloudMode = Ease(t.TargetThinCloudMode, before[at + 3], changeSpeed);
            }
            lastRaised = raised;
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    /// <summary>The game's precipitation from a tile's rain cloudiness: what rises above half way.</summary>
    internal static float Precipitation(float rainCloudOverlay) => Math.Clamp(rainCloudOverlay - 0.5f, 0f, 1f);

    /// <summary>How much of the rain-cloud floor a tile gets for its rain: none dry, all at <see cref="FullRain"/>.</summary>
    internal static float Share(float precipitation) =>
        precipitation <= 0f ? 0f : GameMath.SmoothStep(Math.Min(1f, precipitation / FullRain));

    /// <summary>A 0-32767 target raised to at least a 0-1 floor.</summary>
    internal static short Floor(short target, float floor) =>
        (short)Math.Max(target, (int)Math.Clamp(floor * 32767f, 0f, 32767f));

    /// <summary>The game's own easing (<c>LerpTileValue</c>): toward the target by at most the speed.</summary>
    internal static short Ease(int target, int current, int changeSpeed)
    {
        float step = Math.Clamp(target - current, -changeSpeed, changeSpeed);
        return (short)Math.Clamp(current + step, 0f, 32767f);
    }

    /// <summary>cloudmap.fsh's opacity, min(1, opaqueness * min(1, 10 * thickness)) * 2, as a 0-1 cover.</summary>
    internal static float Cover(short opaqueness, short thickness)
    {
        float o = opaqueness / 32767f, th = thickness / 32767f;
        return Math.Clamp(Math.Min(1f, o * Math.Min(1f, 10f * th)), 0f, 1f);
    }

    static void Fail(Exception e)
    {
        failed = true;
        if (Interlocked.Exchange(ref failLogged, 1) != 0) return;
        try
        {
            logger?.Error("[Landscapes] rain clouds stopped for this session; the game's clouds carry on without "
                + "them. {0}", e);
        }
        catch
        {
        }
    }

    internal static string Describe()
    {
        if (!Installed) return $"rain clouds not available: {NotAvailableReason}";
        if (failed) return "rain clouds stopped after an error this session (the client log says what)";
        if (strength <= 0f) return "rain clouds off";
        int raised = lastRaised;
        return raised < 0 ? "rain clouds on, no cloud pass yet" : $"rain clouds over {raised} raining tiles";
    }
}
