using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons.Render;

/// <summary>
/// Cloud shadows on distant cached terrain, from the game's own volumetric cloud map, so a shadow
/// lies under exactly the cloud the player sees.
///
/// <para>The map (<c>CloudRendererMap.TextureMap</c>, RGBA32F, one texel per 50-block tile) holds
/// per tile r = opacity, b and a = the bottom and top of the cloud slab in tiles above the cloud
/// level. The game redraws it in the OIT stage, after this mod's opaque terrain, so the terrain
/// reads the map the game drew last frame. Everything that places that map in the world - the
/// committed centre tile and the wind offset - changes only inside the map's own render callback
/// (<c>CloudTick</c>), so the values read here in the opaque stage are exactly the ones that last
/// image was drawn with. Texel p covers world X from <c>centre * size + windOffsetX + (p - W/2) * size</c>
/// for one tile, as both <c>cloudmap.fsh</c> and <c>cloudvolumetric.fsh</c> address it.</para>
///
/// <para>Read once a frame on the main thread, before cached terrain draws, through field refs so
/// nothing is boxed. Every member is looked up by name; anything missing, and every state in which
/// the map is not being refreshed, leaves the shadow off and the image exactly as it was.</para>
/// </summary>
internal static class FarCloudShadows
{
    /// <summary>One frame's answer, handed to every cached-terrain program.</summary>
    /// <remarks>
    /// <paramref name="ColourTextureId"/> is the map's second image (<c>CloudRendererMap.TextureCol</c>):
    /// each tile's lit cloud colour as cloudmap.fsh works it out, which rain shafts take their grey
    /// from. 0 when this game version has no such member; the shafts then fall back to the fog colour.
    /// </remarks>
    internal readonly record struct Frame(bool On, int TextureId, int Width, float TileSize,
        float OriginX, float OriginZ, float CloudLevel, int ColourTextureId = 0);

    static AccessTools.FieldRef<object, int>? textureRef, lengthRef, colourRef;
    static AccessTools.FieldRef<object, double>? windXRef, windZRef;
    static AccessTools.FieldRef<object, bool>? drawingRef, firstTickRef;
    static AccessTools.FieldRef<object, object>? committedRef;
    static AccessTools.FieldRef<object, Vec3i>? centreRef;
    static FieldInfo? weatherField;
    static PropertyInfo? tileSizeProperty;
    static ModSystem? cloudSystem;
    static int sizedTexture = -1;
    static float tileSize = 50f;

    static volatile bool on = true;

    internal static bool On => on;

    /// <summary>
    /// How much light a fully covering cloud takes while the sun is up (<see cref="CloudLook"/>).
    /// dev.4-dev.13 took at most half, and less still whenever the player stood under cloud.
    /// </summary>
    internal static readonly float DefaultDepth = CloudLook.Default.ShadowDepth;
    static volatile float depth = DefaultDepth;
    internal static float Depth { get => depth; set => depth = Math.Clamp(value, 0f, 1f); }

    /// <summary>How much of the shadow fades out across the seam band (<see cref="CloudLook"/>); 0 keeps it to the seam.</summary>
    static volatile float seamFade = CloudLook.Default.ShadowSeamFade;
    internal static float SeamFade { get => seamFade; set => seamFade = Math.Clamp(value, 0f, 1f); }
    internal static bool Available { get; private set; }
    internal static string? NotAvailableReason { get; private set; } = "Far Clouds is not installed";

    /// <summary>Why the last frame drew no shadow, or null when it drew one.</summary>
    internal static string? LastOffReason { get; private set; } = "no cached terrain has been drawn yet";

    internal static void Set(bool value) => on = value;

    /// <summary>Finds the map's members. Never throws; false leaves shadows off for the session.</summary>
    internal static bool Resolve(ILogger? log)
    {
        try
        {
            Type? mapType = typeof(WeatherSystemBase).Assembly.GetType(FarClouds.MapTypeName);
            FieldInfo? committed = mapType == null ? null : AccessTools.Field(mapType, "committedState");
            FieldInfo? centre = committed == null ? null : AccessTools.Field(committed.FieldType, "CenterTilePos");
            string? reason = null;
            if (mapType == null) reason = "the game has no volumetric cloud renderer this build knows";
            else if (AccessTools.Field(mapType, "TextureMap")?.FieldType != typeof(int)) reason = "CloudRendererMap.TextureMap is missing";
            else if (AccessTools.Field(mapType, "CloudTileLength")?.FieldType != typeof(int)) reason = "CloudTileLength is missing";
            else if (AccessTools.Field(mapType, "windOffsetX")?.FieldType != typeof(double)
                     || AccessTools.Field(mapType, "windOffsetZ")?.FieldType != typeof(double)) reason = "the wind offset is missing";
            else if (AccessTools.Field(mapType, "renderCloudMap")?.FieldType != typeof(bool)) reason = "CloudRendererMap.renderCloudMap is missing";
            else if (AccessTools.Field(mapType, "isFirstTick")?.FieldType != typeof(bool)) reason = "CloudRendererMap.isFirstTick is missing";
            else if (committed == null || committed.FieldType.IsValueType) reason = "CloudRendererMap.committedState is missing";
            else if (centre == null || centre.FieldType != typeof(Vec3i)) reason = "committedState.CenterTilePos is missing";
            else if (AccessTools.Field(mapType, "weatherSys") is not { } weather
                     || !typeof(WeatherSystemBase).IsAssignableFrom(weather.FieldType)) reason = "CloudRendererMap.weatherSys is missing";
            else if (AccessTools.Property(mapType, "CloudTileSize")?.PropertyType != typeof(int)) reason = "CloudTileSize is missing";

            if (reason == null)
            {
                textureRef = AccessTools.FieldRefAccess<int>(mapType!, "TextureMap");
                lengthRef = AccessTools.FieldRefAccess<int>(mapType!, "CloudTileLength");
                windXRef = AccessTools.FieldRefAccess<double>(mapType!, "windOffsetX");
                windZRef = AccessTools.FieldRefAccess<double>(mapType!, "windOffsetZ");
                drawingRef = AccessTools.FieldRefAccess<bool>(mapType!, "renderCloudMap");
                firstTickRef = AccessTools.FieldRefAccess<bool>(mapType!, "isFirstTick");
                committedRef = AccessTools.FieldRefAccess<object>(mapType!, "committedState");
                centreRef = AccessTools.FieldRefAccess<Vec3i>(committed!.FieldType, "CenterTilePos");
                weatherField = AccessTools.Field(mapType, "weatherSys");
                tileSizeProperty = AccessTools.Property(mapType, "CloudTileSize");
                // Optional: only the rain shafts' colour reads it, and they fall back without it.
                colourRef = AccessTools.Field(mapType, "TextureCol")?.FieldType == typeof(int)
                    ? AccessTools.FieldRefAccess<int>(mapType!, "TextureCol") : null;
            }
            Available = reason == null;
            NotAvailableReason = reason;
            if (reason != null)
                log?.Warning("[Landscapes] Far Clouds' cloud shadows are not available on this game version ({0}).", reason);
            return Available;
        }
        catch (Exception e)
        {
            Available = false;
            NotAvailableReason = "the cloud map could not be read: " + e.Message;
            log?.Warning("[Landscapes] Far Clouds' cloud shadows are not available on this game version ({0}).", NotAvailableReason);
            return false;
        }
    }

    internal static void Uninstall()
    {
        cloudSystem = null;
        sizedTexture = -1;
        LastOffReason = "Far Clouds is not installed";
    }

    /// <summary>
    /// This frame's shadow, read in the opaque stage on the main thread. Off, with
    /// <see cref="LastOffReason"/> saying why, in every case the game's map is not a fresh image
    /// of the clouds on screen.
    /// </summary>
    internal static Frame Read(ICoreClientAPI capi, Vec3d camera)
    {
        Frame off = default;
        try
        {
            if (!FarClouds.Installed) return Off(off, "Far Clouds is not available on this game version");
            if (!Available) return Off(off, "not available");
            if (!on) return Off(off, "switched off");
            if (!FarClouds.Enabled) return Off(off, "Far Clouds is off");

            cloudSystem ??= capi.ModLoader.GetModSystem(FarClouds.ModSystemTypeName);
            object? map = FarClouds.MapOf(cloudSystem);
            if (map == null) return Off(off, "the game's cloud renderer has not started");
            // The game redraws the map only while the volumetric mode is on, and draws it for the
            // first time on its first tick: any other image is stale or empty.
            string? reason = ReadPlacement(map, capi.World.BlockAccessor.MapSizeY, camera, out Frame frame);
            LastOffReason = reason;
            return frame;
        }
        catch (Exception e)
        {
            Available = false;
            NotAvailableReason = "reading the cloud map failed: " + e.Message;
            return Off(off, "stopped after an error: " + e.Message);
        }
    }

    /// <summary>
    /// The game's cloud map for rain shafts: placed exactly as for the shadows, but whether or not
    /// the shadows are switched on, and without touching their status. Off with the reason otherwise.
    /// </summary>
    internal static Frame ReadMap(ICoreClientAPI capi, Vec3d camera, out object? map, out string? reason)
    {
        map = null;
        try
        {
            if (!FarClouds.Installed || !Available)
            {
                reason = "the cloud map cannot be read on this game version";
                return default;
            }
            if (!FarClouds.Enabled)
            {
                reason = "Far Clouds is off";
                return default;
            }
            cloudSystem ??= capi.ModLoader.GetModSystem(FarClouds.ModSystemTypeName);
            map = FarClouds.MapOf(cloudSystem);
            if (map == null)
            {
                reason = "the game's cloud renderer has not started";
                return default;
            }
            reason = ReadPlacement(map, capi.World.BlockAccessor.MapSizeY, camera, out Frame frame);
            return frame;
        }
        catch (Exception e)
        {
            reason = "reading the cloud map failed: " + e.Message;
            return default;
        }
    }

    /// <summary>
    /// Where the game's last cloud map lies, from the map object alone. Null and a placed frame,
    /// or the reason it is not a fresh image of the clouds on screen and an empty frame.
    /// </summary>
    internal static string? ReadPlacement(object map, int mapSizeY, Vec3d camera, out Frame frame)
    {
        frame = default;
        // The game redraws the map only while the volumetric mode is on, and draws it for the
        // first time on its first tick: any other image is stale or empty.
        if (!drawingRef!(map)) return "the game's clouds are not volumetric, so its cloud map is not being drawn";
        if (firstTickRef!(map)) return "the game has not drawn its cloud map yet";
        int texture = textureRef!(map);
        int width = lengthRef!(map);
        if (texture == 0 || width < 2) return "the game's cloud map has no texture";
        if (texture != sizedTexture)
        {
            // Only after a rebuild: the one boxed read, and never per frame.
            tileSize = Math.Max(1, (int)tileSizeProperty!.GetValue(map)!);
            sizedTexture = texture;
        }
        if (committedRef!(map) is not { } committed || weatherField!.GetValue(map) is not WeatherSystemBase weather)
            return "the game's cloud map has no placement yet";
        Vec3i centre = centreRef!(committed);
        double originX = GridOrigin(centre.X, windXRef!(map), width, tileSize);
        double originZ = GridOrigin(centre.Z, windZRef!(map), width, tileSize);
        float cloudLevel = (float)(weather.CloudLevelRel * mapSizeY + 0.5);
        frame = new Frame(true, texture, width, tileSize,
            (float)(originX - camera.X), (float)(originZ - camera.Z), cloudLevel,
            colourRef == null ? 0 : colourRef(map));
        return null;
    }

    static Frame Off(Frame off, string reason)
    {
        LastOffReason = reason;
        return off;
    }

    /// <summary>
    /// The world coordinate of the near edge of texel 0 along one axis. The game puts tile p's
    /// centre at <c>centre * size + wind + (p + 0.5 - W/2) * size</c> (cloudmap.fsh), and the
    /// volumetric pass reads texel <c>floor((x - centre * size - wind) / size + W/2)</c> at world x.
    /// </summary>
    internal static double GridOrigin(int centreTile, double windOffset, int width, float tileSize) =>
        centreTile * (double)tileSize + windOffset - width / 2.0 * tileSize;

    internal static string Describe()
    {
        if (!Available) return $"shadows not available: {NotAvailableReason}";
        if (!on) return "shadows off";
        return LastOffReason == null ? "shadows drawing" : $"shadows on but not drawing: {LastOffReason}";
    }
}

/// <summary>
/// The shadow's arithmetic, line for line what lodsurfacefinish.fsh does, so the checks can hold
/// it to the game's own cloud model.
/// </summary>
internal static class FarCloudShadowMath
{
    /// <summary>The sun is never taken lower than this, so the projection to the cloud stays finite.</summary>
    internal const float MinLightY = 0.05f;

    /// <summary>
    /// The map coordinate a fragment's light ray reaches at the cloud level, in texels, already
    /// shifted half a texel so that floor() gives the lower-left of the four texel centres around it.
    /// <paramref name="relX"/>, <paramref name="relZ"/> are camera-relative; the origin likewise.
    /// </summary>
    internal static (double U, double V) MapCoordinate(double relX, double relZ, double y,
        double lightX, double lightY, double lightZ, double originX, double originZ,
        double cloudLevel, double tileSize)
    {
        // Ground inside or above the slab reads its own column.
        double rise = Math.Max(cloudLevel - y, 0.0) / Math.Max(lightY, MinLightY);
        return ((relX + lightX * rise - originX) / tileSize - 0.5,
                (relZ + lightZ * rise - originZ) / tileSize - 0.5);
    }

    /// <summary>
    /// How much of the light the cloud stops: <c>1 - exp(-r * path)</c>, the path through the slab
    /// [lo, hi] (tiles above the cloud level) along the light, in tiles, as cloudvolumetric.fsh's
    /// volume() measures it. Zero for ground above the slab.
    /// </summary>
    internal static double Blocked(double r, double lo, double hi, double y, double cloudLevel,
        double tileSize, double lightY)
    {
        double below = Math.Max(y, cloudLevel + lo * tileSize);
        double path = Math.Max(0.0, cloudLevel + hi * tileSize - below) / Math.Max(lightY, MinLightY) / tileSize;
        return 1.0 - Math.Exp(-Math.Max(r, 0.0) * path);
    }

    /// <summary>
    /// The shade a fragment ends with: at full cover the cloud takes <paramref name="strength"/> of
    /// the light (the depth, faded as the sun sets), and vanilla's rule takes the darker of that and
    /// the facing shade; across the seam band <paramref name="seamFade"/> of it fades out toward vanilla.
    /// </summary>
    internal static double Shade(double shade, double strength, double blocked, double bandWeight, double seamFade) =>
        Math.Min(shade, CloudBrightness(strength, blocked, bandWeight, seamFade));

    internal static double CloudBrightness(double strength, double blocked, double bandWeight, double seamFade) =>
        1.0 - strength * blocked * (1.0 - seamFade * bandWeight);
}
