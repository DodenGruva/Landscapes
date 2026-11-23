using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HarmonyLib;
using OpenTK.Graphics.OpenGL4;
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
/// <para>The same hooks as <see cref="VanillaShadowShaderPatcher"/>, with its own Harmony id: after the
/// engine loads a program's source, after it compiles, and after it is put in use. If the anchors are
/// missing nothing is changed; if the changed source fails to compile the game's own is restored and
/// compiled untouched, and the clouds are exactly the game's.</para>
/// </summary>
internal sealed class CloudLightningShaderPatcher : IDisposable
{
    internal const string HarmonyId = "dodenslandscapes.cloudlightning";
    internal const string PassName = "cloudmap";

    /// <summary>The last line of the game's colour work, after fog and point lights.</summary>
    internal const string LightAnchor = "colour.rgb += vec3(0.1, 0.5, 0.1) * nightVisionStrength;";

    static readonly Regex MainAnchor = new(@"void\s+main\s*\(\s*\)\s*\{", RegexOptions.CultureInvariant);

    static CloudLightningShaderPatcher? active;

    readonly Harmony harmony = new(HarmonyId);
    readonly List<MethodBase> patchedMethods = new();
    readonly ConditionalWeakTable<ShaderProgram, string[]> pendingOriginals = new();
    // Every compiled copy: a shader reload compiles the registered program and the game's new one.
    readonly Dictionary<int, (int Count, int Flashes, int Colour)> programs = new();
    Func<int>? onUse;
    ILogger? logger;
    bool installed;
    bool recovering;
    string? failure;

    internal bool Installed => installed;
    internal bool Patched => programs.Count > 0;
    internal string? Failure => failure;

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
        if (self != null && self.programs.Count > 0
            && self.programs.TryGetValue(__instance.ProgramId, out var locations))
            self.OnUse(locations);
    }

    void OnLoad(ShaderProgram program)
    {
        if (recovering || program?.FragmentShader == null || program.PassName != PassName) return;
        string original = program.FragmentShader.Code;
        if (!TryPatch(original, out string patched, out string reason))
        {
            Fail("its source did not have the expected shape (" + reason + ")");
            return;
        }
        pendingOriginals.Remove(program);
        pendingOriginals.Add(program, [original]);
        program.FragmentShader.Code = patched;
    }

    void OnCompiled(ShaderProgram program, ref bool result)
    {
        if (recovering || program == null || !pendingOriginals.TryGetValue(program, out string[]? original)) return;
        pendingOriginals.Remove(program);
        if (result && !program.LoadError && program.ProgramId > 0 && program.HasUniform("vhFlashCount"))
        {
            int id = program.ProgramId;
            programs[id] = (GL.GetUniformLocation(id, "vhFlashCount"), GL.GetUniformLocation(id, "vhFlashes"),
                GL.GetUniformLocation(id, "vhFlashColour"));
            failure = null;
            return;
        }

        // Fail open: the game's own source, compiled untouched.
        Fail("the changed cloud shader did not compile; the game's own was restored");
        programs.Remove(program.ProgramId);
        recovering = true;
        try
        {
            program.LoadError = false;
            program.FragmentShader.Code = original[0];
            program.uniformLocations.Clear();
            program.textureLocations.Clear();
            result = program.Compile();
        }
        finally
        {
            recovering = false;
        }
    }

    void OnUse((int Count, int Flashes, int Colour) at)
    {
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

    public void Dispose()
    {
        Interlocked.CompareExchange(ref active, null, this);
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

    /// <summary>
    /// The game's cloud colour source with the flashes added: declarations before <c>main</c>, the
    /// light after the last of the game's colour work. False, with why, when either anchor is missing
    /// or the source is already changed.
    /// </summary>
    internal static bool TryPatch(string source, out string patched, out string reason)
    {
        patched = source;
        if (source.Contains("vhFlashCount", StringComparison.Ordinal))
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
        if (light < 0)
        {
            reason = "no night-vision line";
            return false;
        }
        if (!source.Contains("tilePosition", StringComparison.Ordinal))
        {
            reason = "no tilePosition";
            return false;
        }
        patched = source.Insert(light + LightAnchor.Length, Application).Insert(main.Index, Declarations);
        reason = "";
        return true;
    }
}
