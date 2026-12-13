using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HarmonyLib;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;

namespace VintageHorizons.Render;

/// <summary>
/// Distant lightning in the game's own clouds (0.5.3-dev.82). The game colours its volumetric clouds
/// in a small pass, <c>cloudmap.fsh</c>, one pixel per 50-block cloud tile, which the cloud march
/// (<c>cloudvolumetric.fsh</c>), the rain shafts and the cloud shadows all read. This adds a short list
/// of flashes to that pass in memory when the game loads it: each tile near a flash brightens toward a
/// cold white, so a storm cloud lights from inside wherever it is drawn, and the rain under it with it.
///
/// The same pass can publish the ambient RGB removed by storm cloud darkening in the map's
/// unused green channel. That lets falling precipitation keep the reference cloud lighting.
/// </summary>
internal sealed class CloudLightningShaderPatcher : IDisposable
{
    internal const string HarmonyId = "dodenslandscapes.cloudlightning";
    internal const string PassName = "cloudmap";
    internal const string VolumetricPassName = "cloudvolumetric";

    /// <summary>The last line of the game's colour work, after fog and point lights.</summary>
    internal const string LightAnchor = "colour.rgb += vec3(0.1, 0.5, 0.1) * nightVisionStrength;";
    internal const string BrightnessAnchor = "float cloudBrightness    = data1.a;";
    internal const string GreyscaleAnchor = "(0.1 + cloudBrightness * 0.7)";
    internal const string PreFogAnchor = "colour.rgb *= max(1, 0.9 + skyGlow.a/10);";
    internal const string TileGreenAnchor = "tile.g = 0.0;";
    const string RainLiftUniform = "vhRainLiftReady";
    const string RainLiftPublishedUniform = "vhRainLiftPublished";

    static readonly Regex MainAnchor = new(@"void\s+main\s*\(\s*\)\s*\{", RegexOptions.CultureInvariant);

    static CloudLightningShaderPatcher? active;

    readonly Harmony harmony = new(HarmonyId);
    readonly List<MethodBase> patchedMethods = new();
    sealed record PatchSources(string Original, string Patched, string? LightningOnly, bool RainLift, bool TopLight = false);
    sealed record Locations(int ProgramId, int Count, int Flashes, int Colour, int RainLift, int RainLiftPublished);
    readonly ConditionalWeakTable<ShaderProgram, PatchSources> pending = new();
    // Every compiled copy: a shader reload compiles the registered program and the game's new one.
    readonly ConditionalWeakTable<ShaderProgram, Locations> programs = new();
    Func<int>? onUse;
    ILogger? logger;
    bool installed;
    bool rainLiftWarned;
    bool topLightWarned;
    string? failure;

    internal bool Installed => installed;
    internal bool Patched => programs.Any(entry => entry.Value.Count >= 0);
    internal bool RainLiftPatched => programs.Any(entry => entry.Value.RainLift >= 0);
    internal string? Failure => failure;

    internal static bool HasRainLift(IShaderProgram? program) =>
        program is ShaderProgram shader && Volatile.Read(ref active) is { } self
        && self.programs.TryGetValue(shader, out var at) && at.RainLift >= 0 && at.ProgramId == shader.ProgramId;

    /// <summary>The flashes for this frame: x, z relative to the player, radius, light; four floats each.</summary>
    internal readonly float[] Flashes = new float[StormLightning.MaxFlashes * 4];

    /// <summary>
    /// Hooks the engine. <paramref name="computeFlashes"/> runs each time the cloud colour pass is put in
    /// use: it fills <see cref="Flashes"/> and returns how many there are.
    /// </summary>
    internal bool Install(ILogger log, Func<int> computeFlashes)
    {
        if (installed) return true;
        logger = log;
        onUse = computeFlashes;
        if (Interlocked.CompareExchange(ref active, this, null) != null)
        {
            failure = "a second cloud lightning hook was already active";
            return false;
        }

        MethodInfo? loadProgram = AccessTools.DeclaredMethod(
            typeof(ShaderRegistry), "LoadShaderProgram", [typeof(ShaderProgram), typeof(bool)]);
        MethodInfo? compileProgram = AccessTools.DeclaredMethod(typeof(ShaderProgram), nameof(ShaderProgram.Compile));
        MethodInfo? useProgram = AccessTools.DeclaredMethod(typeof(ShaderProgramBase), nameof(ShaderProgramBase.Use));
        if (loadProgram == null || compileProgram == null || useProgram == null)
        {
            Interlocked.CompareExchange(ref active, null, this);
            failure = "the engine's shader hooks are missing";
            return false;
        }
        try
        {
            harmony.Patch(loadProgram, postfix: new HarmonyMethod(typeof(CloudLightningShaderPatcher), nameof(AfterLoad)));
            patchedMethods.Add(loadProgram);
            harmony.Patch(compileProgram, postfix: new HarmonyMethod(typeof(CloudLightningShaderPatcher), nameof(AfterCompile)));
            patchedMethods.Add(compileProgram);
            harmony.Patch(useProgram, postfix: new HarmonyMethod(typeof(CloudLightningShaderPatcher), nameof(AfterUse)));
            patchedMethods.Add(useProgram);
            installed = true;
            return true;
        }
        catch (Exception e)
        {
            UnpatchAll();
            Interlocked.CompareExchange(ref active, null, this);
            failure = "the shader hooks could not be applied: " + e.Message;
            return false;
        }
    }

    static void AfterLoad(ShaderProgram program) => Volatile.Read(ref active)?.OnLoad(program);

    static void AfterCompile(ShaderProgram __instance, ref bool __result) =>
        Volatile.Read(ref active)?.OnCompiled(__instance, ref __result);

    static void AfterUse(ShaderProgramBase __instance)
    {
        CloudLightningShaderPatcher? self = Volatile.Read(ref active);
        if (self != null && __instance is ShaderProgram program
            && self.programs.TryGetValue(program, out var locations) && locations.ProgramId == program.ProgramId)
            self.OnUse(program, locations);
    }

    void OnLoad(ShaderProgram program)
    {
        if (program?.FragmentShader == null || program.PassName is not (PassName or VolumetricPassName)) return;
        programs.Remove(program);
        string original = program.FragmentShader.Code;
        if (pending.TryGetValue(program, out var previous) && original == previous.Patched) return;
        pending.Remove(program);
        if (program.PassName == VolumetricPassName)
        {
            if (TryPatchVolumetric(original, out string volume, out string volumeReason))
            {
                pending.Add(program, new(original, volume, null, false, TopLight: true));
                program.FragmentShader.Code = volume;
            }
            else WarnTopLight(volumeReason);
            return;
        }

        if (!TryPatch(original, includeRainLift: true, out string patched, out string reason,
                out string? lightning, out bool rainLift))
        {
            Fail("its source did not have the expected shape (" + reason + ")");
            return;
        }
        pending.Add(program, new(original, patched, lightning, rainLift));
        program.FragmentShader.Code = patched;
    }

    void OnCompiled(ShaderProgram program, ref bool result)
    {
        if (!pending.TryGetValue(program, out PatchSources? sources)) return;
        programs.Remove(program);
        if (result && Remember(program, sources.LightningOnly != null, sources.RainLift, sources.TopLight)) return;
        pending.Remove(program);
        if (sources.TopLight)
        {
            WarnTopLight("the changed shader could not be compiled");
            result = Recompile(program, sources.Original);
            return;
        }

        if (sources.RainLift)
        {
            if (!rainLiftWarned)
            {
                rainLiftWarned = true;
                logger?.Warning("[Landscapes] the rain lighting correction could not be compiled. "
                    + "Storm clouds are using the original brightness curve.");
            }
            if (sources.LightningOnly is { } lightning
                && Recompile(program, lightning) && Remember(program, lightning: true, rainLift: false))
            {
                pending.Add(program, sources with { Patched = lightning, RainLift = false });
                result = true;
                return;
            }
        }

        Fail("the changed cloud shader did not compile and the game's own was restored");
        result = Recompile(program, sources.Original);
    }

    bool Remember(ShaderProgram program, bool lightning, bool rainLift, bool topLight = false)
    {
        int id = program.ProgramId;
        if (program.LoadError || id <= 0) return false;
        int count = lightning ? GL.GetUniformLocation(id, "vhFlashCount") : -1;
        int ready = rainLift ? GL.GetUniformLocation(id, RainLiftUniform) : -1;
        int published = topLight ? GL.GetUniformLocation(id, RainLiftPublishedUniform) : -1;
        if ((lightning && count < 0) || (rainLift && ready < 0) || (topLight && published < 0)) return false;

        programs.Add(program, new(id, count,
            lightning ? GL.GetUniformLocation(id, "vhFlashes") : -1,
            lightning ? GL.GetUniformLocation(id, "vhFlashColour") : -1, ready, published));
        if (!topLight) failure = lightning ? null : "its source did not have the expected lightning anchors";
        return true;
    }

    static bool Recompile(ShaderProgram program, string source)
    {
        program.LoadError = false;
        program.FragmentShader.Code = source;
        program.uniformLocations.Clear();
        program.textureLocations.Clear();
        return program.Compile();
    }

    void OnUse(ShaderProgram program, Locations at)
    {
        if (program.PassName == VolumetricPassName && at.RainLiftPublished >= 0)
            GL.Uniform1(at.RainLiftPublished, RainClouds.RainLiftPublished() ? 1 : 0);
        if (at.RainLift >= 0) GL.Uniform1(at.RainLift, RainClouds.RainLiftReady(program) ? 1 : 0);
        if (at.Count < 0) return;
        int count = 0;
        try
        {
            count = Math.Clamp(onUse?.Invoke() ?? 0, 0, StormLightning.MaxFlashes);
        }
        catch (Exception e)
        {
            Fail("working out the flashes failed: " + e.Message);
            onUse = null;
        }
        GL.Uniform1(at.Count, count);
        if (count == 0) return;
        if (at.Flashes >= 0) GL.Uniform4(at.Flashes, count, Flashes);
        if (at.Colour >= 0) GL.Uniform3(at.Colour, FlashColour.R, FlashColour.G, FlashColour.B);
    }

    /// <summary>A cold white, a touch of blue.</summary>
    internal static readonly (float R, float G, float B) FlashColour = (0.82f, 0.88f, 1f);

    void Fail(string reason)
    {
        if (failure == reason) return;
        failure = reason;
        try
        {
            logger?.Warning("[Landscapes] distant lightning is off: {0}.", reason);
        }
        catch
        {
        }
    }

    void WarnTopLight(string reason)
    {
        if (topLightWarned) return;
        topLightWarned = true;
        try { logger?.Warning("[Landscapes] the vanilla cloud top lighting correction is off: {0}.", reason); }
        catch { }
    }

    public void Dispose()
    {
        Interlocked.CompareExchange(ref active, null, this);
        pending.Clear();
        programs.Clear();
        if (!installed) return;
        try
        {
            UnpatchAll();
        }
        catch (Exception e)
        {
            try { logger?.Warning("[Landscapes] cloud lightning hook cleanup failed: {0}", e.Message); }
            catch { }
        }
        installed = false;
    }

    void UnpatchAll()
    {
        foreach (MethodBase method in patchedMethods)
            harmony.Unpatch(method, HarmonyPatchType.All, HarmonyId);
        patchedMethods.Clear();
    }

    // ---- The pure rewrite, checked offline ----

    internal const string VolumetricBlend = "k += (1.0 - k.a) * col * v;";
    const string VolumetricPositive = "if(v > 0.0){";
    const string VolumetricTraverse = "vec4 traverse(vec3 o, vec3 d, float far, float T)";
    const string VolumetricCall = "traverse(origin, direction, far, plane.x / cloudTileSize)";

    const string VolumetricDeclarations = """
        uniform int vhRainLiftPublished;

        vec4 vhUnpackRainLift(float encoded) {
            uint payload = floatBitsToUint(encoded) - 0x00800000u;
            vec3 mantissa = vec3(uvec3(payload, payload >> 7u, payload >> 14u) & 127u);
            float scale = exp2(float((payload >> 21u) & 15u) - 12.0) / 127.0;
            float rainFrac = float(payload >> 25u) * (1.0 / 62.0);
            return vec4(mantissa * scale, rainFrac);
        }

        float vhCloudOpticalMean(float tau) {
            if (tau < 0.25) return 0.5 - tau / 12.0 + (tau * tau * tau) / 720.0;
            float q = exp(-tau);
            return 1.0 / tau - q / (1.0 - q);
        }

        """;

    const string VolumetricTopLight = """

                        if (vhRainLiftPublished != 0 && map.g > 0.0) {
                            float slab = map.a - map.b;
                            float height = max(slab * cloudTileSize, 1.0);
                            float h;
                            if (abs(d.y) < 1e-5) {
                                h = clamp((o.y - map.b) / max(slab, 1e-4), 0.0, 1.0);
                            } else {
                                // Match volume()'s segment clipping and use its optical depth.
                                float startY = o.y + d.y * t;
                                vec2 bounds = (map.ba - startY) / d.y;
                                float nearT = max(0.0, min(bounds.x, bounds.y));
                                float farT = min(min(far, min(tmax.x, tmax.y)) - t, max(bounds.x, bounds.y));
                                float tau = max(0.0, farT - nearT) * map.r;
                                float shadeT = mix(nearT, farT, vhCloudOpticalMean(tau));
                                h = clamp((startY + d.y * shadeT - map.b) * cloudTileSize / height, 0.0, 1.0);
                            }
                            float w = smoothstep(25.0, 300.0, height);
                            float topLight = smoothstep(0.40 - 0.05 * w, 0.60 + 0.15 * w, h);
                            col.rgb += topLight * vhUnpackRainLift(map.g).rgb;
                        }
        """;

    internal static bool TryPatchVolumetric(string source, out string patched, out string reason)
    {
        patched = source;
        if (source.Contains(RainLiftPublishedUniform, StringComparison.Ordinal))
        {
            reason = "already changed";
            return false;
        }
        int traverse = UniqueIndex(source, VolumetricTraverse);
        int map = UniqueIndex(source, "vec4 map = texelFetch(cloudMap, p, 0);");
        int positive = UniqueIndex(source, VolumetricPositive);
        int blend = UniqueIndex(source, VolumetricBlend);
        int call = UniqueIndex(source, VolumetricCall);
        if (traverse < 0 || map <= traverse || positive <= map || blend <= positive || call <= blend
            || source.AsSpan(positive + VolumetricPositive.Length, blend - positive - VolumetricPositive.Length).Trim().Length != 0)
        {
            reason = "the volumetric cloud anchors are missing or changed";
            return false;
        }
        patched = source.Insert(call + VolumetricCall.Length - 1, ", cloudTileSize")
            .Insert(positive + VolumetricPositive.Length, VolumetricTopLight)
            .Insert(traverse + VolumetricTraverse.Length - 1, ", float cloudTileSize")
            .Insert(traverse, VolumetricDeclarations);
        reason = "";
        return true;
    }

    static int UniqueIndex(string source, string anchor)
    {
        int first = source.IndexOf(anchor, StringComparison.Ordinal);
        return first >= 0 && source.LastIndexOf(anchor, StringComparison.Ordinal) == first ? first : -1;
    }

    internal static string Declarations =>
        "// Doden's Landscapes: distant lightning (dev.82). x, z relative to the player as tilePosition is,\n"
        + "// the radius in blocks, the light.\n"
        + "uniform int vhFlashCount;\n"
        + $"uniform vec4 vhFlashes[{StormLightning.MaxFlashes}];\n"
        + "uniform vec3 vhFlashColour;\n"
        + "\n"
        + "vec3 vhFlashLight(vec3 tile) {\n"
        + "    float lit = 0.0;\n"
        + "    for (int i = 0; i < vhFlashCount; i++) {\n"
        + "        vec4 f = vhFlashes[i];\n"
        + "        vec2 d = (tile.xz - f.xy) / max(f.z, 1.0);\n"
        + "        float r2 = dot(d, d);\n"
        + "        float q = max(0.0, 1.0 - r2);\n"
        + "        float glow = 0.45 / (1.0 + 0.2 * r2) * (1.0 - smoothstep(25.0, 64.0, r2));\n"
        + "        lit += f.w * (q * q + glow);\n"
        + "    }\n"
        + "    return vhFlashColour * min(lit, 2.0);\n"
        + "}\n"
        + "\n";

    internal const string Application = "\n    if (vhFlashCount > 0) colour.rgb += vhFlashLight(tilePosition);";

    internal const string RainLiftDeclarations = """
        uniform int vhRainLiftReady;

        float vhPackRainLift(vec3 rgb, float rainFrac) {
            float peak = max(rgb.r, max(rgb.g, rgb.b));
            if (!(peak > 0.0)) return 0.0;
            int exponent = int(clamp(ceil(log2(peak)), -12.0, 3.0));
            float scale = exp2(float(exponent));
            uvec3 mantissa = uvec3(roundEven(clamp(rgb / scale, 0.0, 1.0) * 127.0));
            uint rgbBits = mantissa.r | (mantissa.g << 7u) | (mantissa.b << 14u);
            if (rgbBits == 0u) return 0.0;
            uint rainBits = uint(roundEven(clamp(rainFrac, 0.0, 1.0) * 62.0));
            uint payload = rgbBits | (uint(exponent + 12) << 21u) | (rainBits << 25u);
            // The bias keeps the payload in the finite, normal, positive float range.
            return uintBitsToFloat(payload + 0x00800000u);
        }

        """;

    internal const string ReadVisibleBrightness = """

            float vhDeltaB = vhRainLiftReady != 0 ? clamp(data2.g, 0.0, cloudBrightness) : 0.0;
            float vhTopExtraB = vhRainLiftReady != 0 ? clamp(data2.b, 0.0, 1.0 - cloudBrightness) : 0.0;
            float vhVisibleB = max(0.0, cloudBrightness - vhDeltaB);
            float vhTopDeltaB = vhDeltaB + vhTopExtraB;
        """;
    internal const string CapturePreFog = "\n    vec3 vhPreFog = colour.rgb;";
    internal const string PackRainLift = """
        vec3 vhDeltaRGB = vhTopDeltaB > 0.0
                ? vhPreFog * (1.0 - fogAmountf) * (0.7 * vhTopDeltaB) / (0.1 + 0.7 * vhVisibleB)
                : vec3(0.0);
            float vhRainFrac = vhTopDeltaB > 0.0 ? clamp(vhDeltaB / vhTopDeltaB, 0.0, 1.0) : 0.0;
            tile.g = vhPackRainLift(vhDeltaRGB, vhRainFrac);
        """;

    internal static bool TryPatch(string source, out string patched, out string reason, bool includeRainLift = true) =>
        TryPatch(source, includeRainLift, out patched, out reason, out _, out _);

    static bool TryPatch(string source, bool includeRainLift, out string patched, out string reason,
        out string? lightning, out bool rainLift)
    {
        patched = source;
        lightning = null;
        rainLift = false;
        if (source.Contains("vhFlashCount", StringComparison.Ordinal)
            || source.Contains(RainLiftUniform, StringComparison.Ordinal))
        {
            reason = "already changed";
            return false;
        }
        Match main = MainAnchor.Match(source);
        if (!main.Success)
        {
            reason = "no main()";
            return false;
        }
        int light = source.IndexOf(LightAnchor, main.Index, StringComparison.Ordinal);
        if (light >= 0 && source.Contains("vec3 tilePosition", StringComparison.Ordinal))
        {
            lightning = source.Insert(light + LightAnchor.Length, Application).Insert(main.Index, Declarations);
            patched = lightning;
        }
        if (includeRainLift && HasRainLiftAnchors(source, main.Index))
        {
            int brightness = patched.IndexOf(BrightnessAnchor, main.Index, StringComparison.Ordinal);
            int preFog = patched.IndexOf(PreFogAnchor, brightness, StringComparison.Ordinal);
            patched = patched.Insert(preFog + PreFogAnchor.Length, CapturePreFog)
                .Insert(brightness + BrightnessAnchor.Length, ReadVisibleBrightness)
                .Replace(GreyscaleAnchor, "(0.1 + vhVisibleB * 0.7)", StringComparison.Ordinal)
                .Replace(TileGreenAnchor, PackRainLift, StringComparison.Ordinal)
                .Insert(main.Index, RainLiftDeclarations);
            rainLift = true;
        }
        reason = rainLift || lightning != null ? "" : "the cloud lighting anchors are missing";
        return rainLift || lightning != null;
    }

    static bool HasRainLiftAnchors(string source, int main)
    {
        const string input = "vec4 data2 = texelFetch(mapData2,";
        int data2 = source.IndexOf(input, main, StringComparison.Ordinal);
        int brightness = source.IndexOf(BrightnessAnchor, main, StringComparison.Ordinal);
        int greyscale = source.IndexOf(GreyscaleAnchor, main, StringComparison.Ordinal);
        int preFog = source.IndexOf(PreFogAnchor, main, StringComparison.Ordinal);
        int fog = source.IndexOf("float fogAmountf =", main, StringComparison.Ordinal);
        int output = source.IndexOf(TileGreenAnchor, main, StringComparison.Ordinal);
        return data2 >= main && brightness > data2 && greyscale > brightness
            && preFog > greyscale && fog > preFog && output > fog;
    }
}
