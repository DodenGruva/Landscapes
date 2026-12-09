using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using VintageHorizons.Render;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;

namespace VintageHorizons.Checks;

/// <summary>
/// Far Clouds' cloud shadows. The game's cloud map members must exist; the map's placement must
/// put each texel where the game's own two cloud shaders put it; the shadow's arithmetic must be
/// the volumetric pass's own cloud model and vanilla's own shadow depth; and every cached-terrain
/// program must declare what the renderer hands it, with the map read only behind its switch.
/// There is no GLSL compiler here: the shader is held to its declarations by reading it.
/// </summary>
public static class FarCloudShadowChecks
{
    static readonly string[] Uniforms =
        ["vhCloudShadowEnabled", "vhCloudMap", "vhCloudOrigin", "vhCloudLevel", "vhCloudTileSize", "vhCloudWidth",
         "vhCloudShadowDepth", "vhCloudShadowSeamFade", "vhCloudPlayerCover", "vhLocalWeatherDim",
         "vhCloudShadowBounds", "vhCloudShadowBoundsReady", "vhCloudShadowProjection", "vhCloudProjection"];

    public static void Run(Check c)
    {
        FindsTheGameMembers(c);
        PlacementMatchesTheGameShaders(c);
        OffWhenTheMapIsNotFresh(c);
        TransmittanceIsTheVolumetricModel(c);
        DarknessMatchesVanillaAndFadesAtTheSeam(c);
        EveryProgramDeclaresWhatItIsHanded(c);
        ShaderReadsTheMapOnlyBehindItsSwitch(c);
    }

    static Type MapType() => typeof(WeatherSystemBase).Assembly.GetType(FarClouds.MapTypeName)!;

    static void FindsTheGameMembers(Check c)
    {
        bool found = FarCloudShadows.Resolve(null);
        c.True(found, "the game's cloud map still has every member the shadow reads"
            + (FarCloudShadows.NotAvailableReason is { } r ? ": " + r : ""));
    }

    /// <summary>A cloud map with no GL behind it, placed as the game places one.</summary>
    static object Map(int texture, int width, int centreX, int centreZ, double windX, double windZ,
        bool drawing = true, bool firstTick = false, float cloudLevelRel = 0.75f)
    {
        Type mapType = MapType();
        object map = RuntimeHelpers.GetUninitializedObject(mapType);
        void SetField(string name, object? value) => FindField(mapType, name).SetValue(map, value);
        SetField("TextureMap", texture);
        SetField("CloudTileLength", width);
        SetField("windOffsetX", windX);
        SetField("windOffsetZ", windZ);
        SetField("renderCloudMap", drawing);
        SetField("isFirstTick", firstTick);
        FieldInfo committedField = FindField(mapType, "committedState");
        object committed = Activator.CreateInstance(committedField.FieldType)!;
        FindField(committedField.FieldType, "CenterTilePos").SetValue(committed, new Vec3i(centreX, 0, centreZ));
        committedField.SetValue(map, committed);
        var weather = (WeatherSystemBase)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSystemClient));
        weather.CloudLevelRel = cloudLevelRel;
        SetField("weatherSys", weather);
        mapType.GetProperty("CloudTileSize")!.SetValue(map, 50);
        return map;
    }

    static FieldInfo FindField(Type type, string name)
    {
        for (Type? t = type; t != null; t = t.BaseType)
        {
            FieldInfo? f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) return f;
        }
        throw new MissingFieldException(type.Name, name);
    }

    /// <summary>cloudvolumetric.fsh's texel for a world X: origin.xz -= cloudOffset.xz; /= size; += width / 2; floor.</summary>
    static int VolumetricTexel(double worldX, double cameraX, double playerX, int centre, double wind, int width) =>
        (int)Math.Floor(((worldX - cameraX) - (centre * 50.0 - playerX + wind)) / 50.0 + width / 2.0);

    static void PlacementMatchesTheGameShaders(Check c)
    {
        FarCloudShadows.Resolve(null);
        object map = Map(texture: 7, width: 200, centreX: 2013, centreZ: -847, windX: 37.25, windZ: -12.5);
        var camera = new Vec3d(100683.3, 140.2, -42330.8);
        string? reason = FarCloudShadows.ReadPlacement(map, 256, camera, out FarCloudShadows.Frame frame);
        c.True(reason == null && frame.On && frame.TextureId == 7 && frame.Width == 200 && frame.TileSize == 50f,
            "a drawn map is read with its texture, width and tile size" + (reason == null ? "" : ": " + reason));
        c.Near(0.75 * 256 + 0.5, frame.CloudLevel, 1e-4, "the cloud level is the game's CloudLevelRel * MapSizeY + 0.5");

        int worst = 0;
        for (int i = 0; i < 400; i++)
        {
            double x = camera.X - 5100 + i * 25.37;
            int ours = (int)Math.Floor((x - camera.X - frame.OriginX) / frame.TileSize);
            int game = VolumetricTexel(x, camera.X, camera.X, 2013, 37.25, 200);
            worst = Math.Max(worst, Math.Abs(ours - game));
        }
        c.Eq(0, worst, "every world position lands in the texel the game's volumetric pass reads there");

        // cloudmap.fsh draws texel i for the tile centred at centre * 50 + wind + (i + 0.5 - W/2) * 50.
        double centreOf42 = 2013 * 50.0 + 37.25 + (42 + 0.5 - 100) * 50.0;
        double u42 = (centreOf42 - camera.X - frame.OriginX) / frame.TileSize;
        c.Near(42.5, u42, 2e-3, "the shadow ray walks the same cell grid as the visible clouds");
    }

    static void OffWhenTheMapIsNotFresh(Check c)
    {
        FarCloudShadows.Resolve(null);
        var camera = new Vec3d(0, 100, 0);
        c.True(FarCloudShadows.ReadPlacement(Map(7, 200, 0, 0, 0, 0, drawing: false), 256, camera, out var a) != null && !a.On,
            "off while the game's clouds are not volumetric, when it stops drawing the map");
        c.True(FarCloudShadows.ReadPlacement(Map(7, 200, 0, 0, 0, 0, firstTick: true), 256, camera, out var b) != null && !b.On,
            "off until the game has drawn the map once");
        c.True(FarCloudShadows.ReadPlacement(Map(0, 200, 0, 0, 0, 0), 256, camera, out var d) != null && !d.On,
            "off with no texture");
        c.True(default(FarCloudShadows.Frame).On == false, "an unread frame is off");
    }

    /// <summary>cloudvolumetric.fsh's volume(), transcribed.</summary>
    static double Volume(double o, double d, double lo, double hi, double t, double f)
    {
        double mx = (lo - o) / d, my = (hi - o) / d;
        return 1.0 - Math.Exp(-Math.Max(0.0, Math.Min(Math.Max(mx, my), t) - Math.Max(0.0, Math.Min(mx, my))) * f);
    }

    static void TransmittanceIsTheVolumetricModel(Check c)
    {
        const double cloudLevel = 230.5, size = 50;
        double worst = 0;
        foreach (double r in new[] { 0.0, 0.3, 1.0, 2.4 })
        foreach (double lo in new[] { -1.3, -0.25 })
        foreach (double hi in new[] { 0.25, 4.0, 10.25 })
        foreach (double y in new[] { 60.0, 180.0, 230.0, 300.0, 900.0 })
        foreach (double lightY in new[] { 0.2, 0.6, 1.0 })
        {
            // The volumetric pass in tile units from the ground point along the light.
            double game = Volume((y - cloudLevel) / size, lightY, lo, hi, 1e9, r);
            double ours = FarCloudShadowMath.Blocked(r, lo, hi, y, cloudLevel, size, lightY);
            worst = Math.Max(worst, Math.Abs(game - ours));
        }
        c.True(worst < 1e-9, $"the blocked share is the volumetric pass's own 1 - exp(-opacity * path) (worst {worst})");
        c.Eq(0.0, FarCloudShadowMath.Blocked(1.5, -0.25, 0.5, cloudLevel + 0.5 * size + 1, cloudLevel, size, 1),
            "ground above the cloud is never shaded by it");
        c.True(FarCloudShadowMath.Blocked(1, -0.25, 4, 60, cloudLevel, size, 1)
               > FarCloudShadowMath.Blocked(1, -0.25, 0.5, 60, cloudLevel, size, 1),
            "a thick cloud shades more than a thin veil of the same opacity");
    }

    static void DarknessMatchesVanillaAndFadesAtTheSeam(Check c)
    {
        // At full cover the cloud takes its strength of the light; vanilla's min with the facing shade.
        double depth = FarCloudShadows.DefaultDepth;
        c.Near(1.0 - depth, FarCloudShadowMath.Shade(1.0, depth, 1.0, 0.0, 0.0), 1e-6, "full cover at a high sun takes the depth of the light");
        c.Near(1.0 - 0.4 * depth, FarCloudShadowMath.Shade(1.0, 0.4 * depth, 1.0, 0.0, 0.0), 1e-6, "and less as the sun sets");
        c.Near(1.0, FarCloudShadowMath.Shade(1.0, 0.0, 1.0, 0.0, 0.0), 1e-9, "and is gone at night");
        c.Near(0.3, FarCloudShadowMath.Shade(0.3, depth, 1.0, 0.0, 0.0), 1e-9, "a face already darker than the shadow keeps its own shade, as vanilla's min does");
        c.Near(1.0 - depth, FarCloudShadowMath.Shade(1.0, depth, 1.0, 1.0, 0.0), 1e-6,
            "with no seam fade (the default) it holds to the seam, so shaded ground does not brighten as the player nears it");
        c.Near(1.0, FarCloudShadowMath.Shade(1.0, depth, 1.0, 1.0, 1.0), 1e-9, "full seam fade: none at the seam");
        c.Near(1.0 - 0.5 * depth, FarCloudShadowMath.Shade(1.0, depth, 1.0, 0.5, 1.0), 1e-6, "and half across the band");
        c.Near(1.0, FarCloudShadowMath.Shade(1.0, depth, 0.0, 0.0, 0.0), 1e-9, "a clear sky changes nothing");
        c.Eq(0f, CloudLook.Default.ShadowSeamFade, "the default keeps the shadow to the seam (owner, dev.14)");
        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        c.True(finish.Contains("float vhLocalDim = vhLocalWeatherDim * (1.0 - vhSteady);", StringComparison.Ordinal)
                && finish.Contains("float vhCloudKeep = 1.0 - vhCloudShadowSeamFade * bandWeight;", StringComparison.Ordinal)
                && finish.Contains("vhCloudMix = clamp(vhCloudBlocked * vhCloudKeep * vhCloudSunFade, 0.0, 1.0);", StringComparison.Ordinal)
                && finish.Contains("vhCloudBright = min(1.0 - vhCloudDepthHere * vhCloudMix, vhCloudWeatherCap);", StringComparison.Ordinal)
                && !finish.Contains("0.5 * shadowIntensity * vhCloudBlocked", StringComparison.Ordinal),
            "the shader's darkness matches vanilla's local weather dimming at the seam and uses full steady depth beyond it");
    }

    internal static Dictionary<string, HashSet<string>> UniformsByProgram()
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        FieldInfo includes = typeof(ShaderRegistry).GetField("includes", flags)!;
        MethodInfo expand = typeof(ShaderRegistry).GetMethod("HandleIncludes", flags)!;
        MethodInfo collect = typeof(ShaderProgram).GetMethod("collectUniformNames", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object? previous = includes.GetValue(null);
        var sources = new Dictionary<string, string>();
        foreach (string directory in new[]
        {
            Path.Combine(GameAssemblies.GamePath, "assets", "game", "shaderincludes"),
            Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes")
        })
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                sources[Path.GetFileName(file)] = File.ReadAllText(file);

        var result = new Dictionary<string, HashSet<string>>();
        try
        {
            includes.SetValue(null, sources);
            foreach (string variant in new[] { "lodterrain", "lodterrainindirect", "lodterrainpacked", "lodterrainpackedearlyz", "lodterrainpackedouter", "lodterrainpackedouterearlyz", "lodwaterdepth", "lodwaterdepthindirect", "lodwater", "lodwateroit", "lodwateroitindirect" })
            {
                var program = new ShaderProgram();
                var names = new HashSet<string>();
                foreach (string stage in new[] { "vsh", "fsh" })
                {
                    string path = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaders", variant + "." + stage);
                    string code = (string)expand.Invoke(null, [program, File.ReadAllText(path), null])!;
                    collect.Invoke(program, [code, names]);
                }
                names.UnionWith(program.textureLocations.Keys);
                result[variant] = names;
            }
        }
        finally
        {
            includes.SetValue(null, previous);
        }
        return result;
    }

    static void EveryProgramDeclaresWhatItIsHanded(Check c)
    {
        // G174: ShaderProgramBase.Uniform throws on a name the program never declared, and every one
        // of these programs is handed the frame uniforms.
        foreach ((string variant, HashSet<string> names) in UniformsByProgram())
            foreach (string uniform in Uniforms)
                c.True(names.Contains(uniform), $"{variant} declares {uniform}");

        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        foreach (string uniform in Uniforms.Where(u => u is not ("vhCloudMap" or "vhCloudShadowBounds" or "vhCloudShadowProjection")))
            c.True(renderer.Contains($"prog.Uniform(\"{uniform}\"", StringComparison.Ordinal), $"the frame uniforms hand over {uniform}");
        c.True(renderer.Contains("prog.BindTexture2D(\"vhCloudMap\", cloudShadow.TextureId, CloudMapUnit)", StringComparison.Ordinal)
            && renderer.Contains("target.BindTexture2D(\"vhCloudMap\", cloudShadow.TextureId, CloudMapUnit)", StringComparison.Ordinal),
            "the map is bound with the frame uniforms and again wherever the renderer re-binds its own samplers");
        c.True(renderer.Contains("prog.BindTexture2D(\"vhCloudShadowBounds\"", StringComparison.Ordinal)
            && renderer.Contains("target.BindTexture2D(\"vhCloudShadowBounds\"", StringComparison.Ordinal),
            "the height envelope is bound and restored together with the cloud map");
        c.True(renderer.Contains("prog.BindTexture2D(\"vhCloudShadowProjection\"", StringComparison.Ordinal)
            && renderer.Contains("target.BindTexture2D(\"vhCloudShadowProjection\"", StringComparison.Ordinal),
            "the projection is bound and restored together with the cloud map");
        c.True(LodTerrainRenderer.CloudShadowProjectionOrder > 0.3
            && LodTerrainRenderer.CloudShadowProjectionOrder < LodTerrainRenderer.WaterOitOrder,
            "projection follows cloud map publication and precedes the water draw");
        c.True(LodTerrainSamplerLayout.Bindings.Count(b => b.Name == "vhCloudMap") == 1
            && LodTerrainSamplerLayout.Bindings.Count(b => b.Unit == LodTerrainSamplerLayout.CloudMap) == 1,
            "the cloud map has a unit of its own in the sampler layout");
    }

    static void ShaderReadsTheMapOnlyBehindItsSwitch(Check c)
    {
        string root = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes");
        string finish = File.ReadAllText(Path.Combine(root, "shaderincludes", "lodsurfacefinish.fsh"));
        string inputs = File.ReadAllText(Path.Combine(root, "shaderincludes", "lodfragmentinputs.fsh"));
        int gate = finish.IndexOf("if (vhCloudShadowEnabled == 1", StringComparison.Ordinal);
        int firstRead = finish.IndexOf("traceCloudShadow(", StringComparison.Ordinal);
        c.True(gate >= 0 && firstRead > gate, "the map is read only inside the block its switch opens");
        // The block the switch opens ends at the brace matching its own; every read must sit inside it.
        int open = finish.IndexOf('{', gate), depth = 0, close = -1;
        for (int i = open; i < finish.Length; i++)
        {
            if (finish[i] == '{') depth++;
            else if (finish[i] == '}' && --depth == 0) { close = i; break; }
        }
        int lastRead = finish.LastIndexOf("traceCloudShadow(", StringComparison.Ordinal);
        c.True(close > lastRead, "every read of the map is inside that block");
        foreach (string file in Directory.EnumerateFiles(root, "*.?sh", SearchOption.AllDirectories))
        {
            if (file.EndsWith("lodsurfacefinish.fsh", StringComparison.Ordinal)) continue;
            string text = File.ReadAllText(file);
            if (file.EndsWith("lodfragmentinputs.fsh", StringComparison.Ordinal))
                text = text.Replace("uniform sampler2D vhCloudMap;", "", StringComparison.Ordinal);
            c.False(text.Contains("vhCloudMap", StringComparison.Ordinal), $"no other shader touches the cloud map ({Path.GetFileName(file)})");
        }

        // Every vhCloud name the finish uses is a uniform the inputs declare or a local the finish declares.
        var declared = new HashSet<string>(Regex.Matches(inputs, @"uniform\s+\w+\s+(vhCloud\w*)\s*;").Select(m => m.Groups[1].Value));
        declared.UnionWith(Regex.Matches(finish, @"\b(?:bool|float|vec2|vec3|vec4|ivec2|int)\s+(vhCloud\w*)\s*=").Select(m => m.Groups[1].Value));
        var used = Regex.Matches(finish, @"\bvhCloud\w*").Select(m => m.Value).Distinct().ToList();
        string[] missing = used.Where(u => !declared.Contains(u)).ToArray();
        c.True(missing.Length == 0, "every name the shadow uses is declared" + (missing.Length == 0 ? "" : ": " + string.Join(", ", missing)));
        foreach (string name in new[] { "shadowIntensity", "sunPosition", "bandWeight", "yLevel", "worldPos", "shade" })
            c.True(finish.Contains(name, StringComparison.Ordinal), $"the shadow reads {name}, which every program including the finish has");
    }
}
