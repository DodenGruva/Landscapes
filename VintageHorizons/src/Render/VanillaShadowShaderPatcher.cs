using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;

namespace VintageHorizons.Render;

/// <summary>
/// Injects distant terrain shadows and projected cloud shadows directly into Vintage Story's
/// world shaders (ground, topsoil, glass, water, entities and block objects) at shader load time.
///
/// Running inside <c>getBrightnessFromShadowMap()</c> combines vanilla's shadow maps, distant hill
/// shadows and cloud shadows with <c>min()</c> before face shading, block-light override, daylight
/// boost and atmospheric fog -- matching cached LOD terrain's exact lighting order and eliminating
/// post-pass double-darkening, darkened fog and coarse height-map cave guesses.
///
/// Every shader rewrite is pure in-memory ASCII GLSL with fail-open compile recovery: if any
/// patched program fails to compile or link, its original source is restored and compiled untouched.
/// </summary>
internal sealed class VanillaShadowShaderPatcher : IDisposable
{
    internal const string HarmonyId = "dodenslandscapes.vanillashadows";

    static VanillaShadowShaderPatcher? active;

    readonly Harmony harmony = new(HarmonyId);
    readonly List<MethodBase> patchedMethods = new();
    readonly HashSet<int> activeProgramIds = new();
    readonly Dictionary<(string PassName, bool Oit), int> activeByKey = new();
    readonly ConditionalWeakTable<ShaderProgramBase, object> waterDepthPrograms = new();
    static readonly object WaterDepthMarker = new();
    readonly HashSet<string> failedPasses = new(StringComparer.Ordinal);
    readonly HashSet<string> waterDepthLoggedPasses = new(StringComparer.Ordinal);
    readonly ConditionalWeakTable<ShaderProgram, OriginalSources> pendingOriginals = new();

    Action<ShaderProgramBase>? onShaderUse;
    ILogger? logger;
    int waterDepthNormalized = 1;
    bool installed;
    bool recovering;

    sealed class OriginalSources(
        string vertexCode,
        string fragmentCode,
        bool shadowsPatched,
        bool waterDepthPatched)
    {
        public string VertexCode { get; } = vertexCode;
        public string FragmentCode { get; } = fragmentCode;
        public bool ShadowsPatched { get; } = shadowsPatched;
        public bool WaterDepthPatched { get; } = waterDepthPatched;
    }

    internal static readonly string[] TargetPrograms =
    [
        "chunkopaque",
        "chunktopsoil",
        "chunktransparent",
        "chunkliquid",
        "entityanimated",
        "instanced",
        "standard",
    ];

    internal const int InjectedSamplerUnitBase = 10;

    internal static readonly string[] InjectedSamplerNames =
    [
        "vhCloudShadowBounds",
        "vhCloudShadowProjection",
        "vhShadowHeights",
        "vhFineShadowHeights",
        "vhLodShadowMap",
        "vhHorizonShadowMap",
    ];

    internal static bool IsInjectedSampler(string name) =>
        Array.IndexOf(InjectedSamplerNames, name) >= 0;

    /// <summary>
    /// Restores all engine samplers in <paramref name="textureLocations"/> to their exact unpatched
    /// sequential texture units (0, 1, 2, ...) so C# property setters with hardcoded units (such as
    /// <c>ShaderProgramChunkopaque.LiquidDepth2D</c> on unit 6, <c>Sky2D</c> on unit 5 and
    /// <c>Glow2D</c> on unit 4) never collide with or overwrite our injected shadow samplers.
    /// Places our injected samplers on dedicated high units starting at
    /// <see cref="InjectedSamplerUnitBase"/> (10..15).
    /// </summary>
    internal static void AssignNonCollidingSamplerUnits(Dictionary<string, int> textureLocations)
    {
        List<KeyValuePair<string, int>> engineSamplers = new();
        foreach (KeyValuePair<string, int> pair in textureLocations)
        {
            if (!IsInjectedSampler(pair.Key))
                engineSamplers.Add(pair);
        }
        engineSamplers.Sort((a, b) => a.Value.CompareTo(b.Value));

        textureLocations.Clear();
        for (int i = 0; i < engineSamplers.Count; i++)
            textureLocations[engineSamplers[i].Key] = i;

        int nextUnit = Math.Max(InjectedSamplerUnitBase, engineSamplers.Count);
        for (int i = 0; i < InjectedSamplerNames.Length; i++)
            textureLocations[InjectedSamplerNames[i]] = nextUnit + i;
    }

    /// <summary>
    /// Writes every injected sampler's dedicated unit (including hidden by-location samplers such
    /// as <c>sampler2DArray vhHorizonShadowMap</c>) to the linked GL program. Pure helper so checks
    /// can test unit seeding without an OpenGL context.
    /// </summary>
    internal static int ApplyInjectedSamplerUnits(
        IReadOnlyDictionary<string, int> textureLocations,
        System.Func<string, int> getLocation,
        Action<int, int> setUniform)
    {
        int written = 0;
        foreach (string name in InjectedSamplerNames)
        {
            if (!textureLocations.TryGetValue(name, out int unit)) continue;
            int loc = getLocation(name);
            if (loc < 0) continue;
            setUniform(loc, unit);
            written++;
        }
        return written;
    }

    internal static bool IsShadowTarget(string? passName) => passName switch
    {
        "chunkopaque" => true,
        "chunktopsoil" => true,
        "chunktransparent" => true,
        "chunkliquid" => true,
        "entityanimated" => true,
        "instanced" => true,
        "standard" => true,
        _ => false,
    };

    internal int PatchedProgramCount => activeProgramIds.Count;
    internal int FailedPassCount => failedPasses.Count;
    internal bool Installed => installed;

    internal bool WaterDepthNormalized
    {
        get => Volatile.Read(ref waterDepthNormalized) != 0;
        set => Volatile.Write(ref waterDepthNormalized, value ? 1 : 0);
    }

    internal bool Install(ILogger log, Action<ShaderProgramBase> bindCallback)
    {
        if (installed) return true;
        logger = log;
        onShaderUse = bindCallback;

        if (Interlocked.CompareExchange(ref active, this, null) != null)
        {
            logger.Warning("[Landscapes] a second vanilla shadow shader patcher was already active.");
            return false;
        }

        MethodInfo? loadProgram = AccessTools.DeclaredMethod(
            typeof(ShaderRegistry), "LoadShaderProgram", [typeof(ShaderProgram), typeof(bool)]);
        MethodInfo? compileProgram = AccessTools.DeclaredMethod(
            typeof(ShaderProgram), nameof(ShaderProgram.Compile));
        MethodInfo? useProgram = AccessTools.DeclaredMethod(
            typeof(ShaderProgramBase), nameof(ShaderProgramBase.Use));

        MethodInfo? afterLoad = AccessTools.DeclaredMethod(
            typeof(VanillaShadowShaderPatcher), nameof(AfterLoadShaderProgram));
        MethodInfo? afterCompile = AccessTools.DeclaredMethod(
            typeof(VanillaShadowShaderPatcher), nameof(AfterCompileProgram));
        MethodInfo? afterUse = AccessTools.DeclaredMethod(
            typeof(VanillaShadowShaderPatcher), nameof(AfterShaderUse));

        if (loadProgram == null || compileProgram == null || useProgram == null
            || afterLoad == null || afterCompile == null || afterUse == null)
        {
            Interlocked.CompareExchange(ref active, null, this);
            logger.Warning("[Landscapes] could not locate engine shader hooks for unified vanilla shadows; vanilla shaders stay unchanged.");
            return false;
        }

        try
        {
            harmony.Patch(loadProgram, postfix: new HarmonyMethod(afterLoad));
            patchedMethods.Add(loadProgram);
            harmony.Patch(compileProgram, postfix: new HarmonyMethod(afterCompile));
            patchedMethods.Add(compileProgram);
            harmony.Patch(useProgram, postfix: new HarmonyMethod(afterUse));
            patchedMethods.Add(useProgram);
            installed = true;
            return true;
        }
        catch (Exception e)
        {
            UnpatchAll();
            Interlocked.CompareExchange(ref active, null, this);
            logger.Warning("[Landscapes] could not install unified vanilla shadow hooks: {0}", e.Message);
            return false;
        }
    }

    static void AfterLoadShaderProgram(ShaderProgram program)
    {
        Volatile.Read(ref active)?.OnLoadShaderProgram(program);
    }

    static void AfterCompileProgram(ShaderProgram __instance, ref bool __result)
    {
        Volatile.Read(ref active)?.OnAfterCompile(__instance, ref __result);
    }

    static void AfterShaderUse(ShaderProgramBase __instance)
    {
        Volatile.Read(ref active)?.OnAfterShaderUse(__instance);
    }

    void OnLoadShaderProgram(ShaderProgram program)
    {
        if (recovering || program == null || program.FragmentShader == null) return;
        string? passName = program.PassName;
        if (string.Equals(program.AssetDomain, "dodenslandscapes", StringComparison.OrdinalIgnoreCase))
            return;

        bool isGameDomain = string.IsNullOrEmpty(program.AssetDomain)
            || string.Equals(program.AssetDomain, "game", StringComparison.OrdinalIgnoreCase);

        string originalVert = program.VertexShader?.Code ?? "";
        string originalFrag = program.FragmentShader.Code;
        string nextVert = originalVert;
        string nextFrag = originalFrag;
        bool shadowsPatched = false;
        bool waterDepthPatched = false;

        // 1. Unified vanilla shadow injection (game-domain world shaders with shadowcoords.vsh).
        if (isGameDomain && IsShadowTarget(passName) && !failedPasses.Contains(passName!)
            && program.VertexShader != null
            && program.includes.Contains("fogandlight.fsh")
            && program.includes.Contains("fogandlight.vsh")
            && program.includes.Contains("shadowcoords.vsh"))
        {
            if (!TryPatchVertex(originalVert, out string patchedVert, out string vertReason))
            {
                FailPass(passName!, "vertex anchor missing: " + vertReason);
            }
            else if (!TryPatchFragment(originalFrag, out string patchedFrag, out string fragReason))
            {
                FailPass(passName!, "fragment anchor missing: " + fragReason);
            }
            else
            {
                nextVert = patchedVert;
                nextFrag = patchedFrag;
                shadowsPatched = true;
            }
        }

        // 2. ZFar-invariant water shore foam and underwater murkiness (independent of shadow gate
        //    so particles and shadow-fallback passes still normalize depth differences to vanilla's
        //    3,000-block reference far plane, and a missing water anchor never drops shadows).
        bool expectsFoam = string.Equals(passName, "chunkliquid", StringComparison.Ordinal);
        bool expectsMurk = program.includes.Contains("underwatereffects.fsh");
        if (program.includes.Contains("fogandlight.fsh") && (expectsFoam || expectsMurk))
        {
            if (TryPatchWaterDepthScale(
                    nextFrag, out string waterPatchedFrag, out bool patchedFoam, out bool patchedMurk,
                    out string? waterDiagnostic))
            {
                nextFrag = waterPatchedFrag;
                waterDepthPatched = true;
            }

            string label = passName ?? "unknown";
            if (waterDiagnostic != null)
            {
                LogWaterDepthWarningOnce(label, waterDiagnostic);
            }
            else
            {
                if (expectsFoam && !patchedFoam)
                    LogWaterDepthWarningOnce(label + ":foam", "shore-foam depth anchor missing");
                if (expectsMurk && !patchedMurk)
                    LogWaterDepthWarningOnce(label + ":murk", "underwater-murkiness anchor missing");
            }
        }

        if (!shadowsPatched && !waterDepthPatched) return;

        pendingOriginals.Remove(program);
        pendingOriginals.Add(program, new OriginalSources(
            originalVert, originalFrag, shadowsPatched, waterDepthPatched));
        if (shadowsPatched && program.VertexShader != null)
            program.VertexShader.Code = nextVert;
        program.FragmentShader.Code = nextFrag;
    }

    void OnAfterCompile(ShaderProgram program, ref bool result)
    {
        if (recovering || program == null) return;
        if (!pendingOriginals.TryGetValue(program, out OriginalSources? originals)) return;
        pendingOriginals.Remove(program);

        string passName = program.PassName ?? "unknown";
        var key = (passName, program.Oit);
        bool shadowsOk = !originals.ShadowsPatched || program.HasUniform("vhVanillaShadowsOn");
        if (result && !program.LoadError && program.ProgramId > 0 && shadowsOk)
        {
            if (originals.ShadowsPatched)
            {
                AssignNonCollidingSamplerUnits(program.textureLocations);
                // Seed every patched link's injected sampler units immediately at link time so programs
                // evicted from activeByKey (same-name mod shaders such as standard, entityanimated and
                // instanced) never leave sampler2DArray/sampler2DShadow uniforms on unit 0 alongside
                // engine sampler2D uniforms (0.5.4-dev.66).
                int seeded = SeedInjectedSamplerUnits(program);
                bool replaced = activeByKey.TryGetValue(key, out int previousId);
                if (replaced)
                {
                    activeProgramIds.Remove(previousId);
                    activeByKey.Remove(key);
                }
                activeByKey[key] = program.ProgramId;
                activeProgramIds.Add(program.ProgramId);
                if (seeded != InjectedSamplerNames.Length)
                {
                    try
                    {
                        logger?.Detail(
                            "[Landscapes] vanilla shadow shader '{0}' (oit={1}, id={2}): seeded {3}/{4} injected sampler units{5}.",
                            passName, program.Oit, program.ProgramId, seeded, InjectedSamplerNames.Length,
                            replaced ? $"; replaced previous hooked id={previousId}" : "");
                    }
                    catch
                    {
                    }
                }
            }

            if (originals.WaterDepthPatched
                && program.uniformLocations.TryGetValue("vhWaterDepthNorm", out int normLoc)
                && normLoc >= 0)
            {
                waterDepthPrograms.Remove(program);
                waterDepthPrograms.Add(program, WaterDepthMarker);
            }

            return;
        }

        // Fail open: restore untouched vanilla shader code and recompile cleanly.
        if (originals.ShadowsPatched)
            FailPass(passName, "injected shader failed to compile; restored vanilla shader");
        else
            LogWaterDepthWarningOnce(passName, "water depth-scale shader failed to compile; restored vanilla shader");

        recovering = true;
        try
        {
            program.LoadError = false;
            if (originals.ShadowsPatched && program.VertexShader != null)
                program.VertexShader.Code = originals.VertexCode;
            program.FragmentShader.Code = originals.FragmentCode;
            program.uniformLocations.Clear();
            program.textureLocations.Clear();
            result = program.Compile();
        }
        finally
        {
            recovering = false;
        }
    }

    int SeedInjectedSamplerUnits(ShaderProgram program)
    {
        int programId = program.ProgramId;
        try
        {
            int prevProgram = GL.GetInteger(GetPName.CurrentProgram);
            if (prevProgram != programId) GL.UseProgram(programId);
            try
            {
                return ApplyInjectedSamplerUnits(
                    program.textureLocations,
                    name => GL.GetUniformLocation(programId, name),
                    static (loc, unit) => GL.Uniform1(loc, unit));
            }
            finally
            {
                if (prevProgram != programId) GL.UseProgram(prevProgram);
            }
        }
        catch (Exception e)
        {
            try
            {
                logger?.Warning("[Landscapes] could not seed injected sampler units on '{0}' (id={1}): {2}",
                    program.PassName ?? "unknown", programId, e.Message);
            }
            catch
            {
            }
            return 0;
        }
    }

    void OnAfterShaderUse(ShaderProgramBase program)
    {
        if (program == null) return;
        int programId = program.ProgramId;
        if (activeProgramIds.Contains(programId))
        {
            try
            {
                onShaderUse?.Invoke(program);
            }
            catch (Exception e)
            {
                activeProgramIds.Remove(programId);
                FailPass(program.PassName ?? "unknown", "uniform bind failed: " + e.Message);
            }
        }

        if (waterDepthPrograms.TryGetValue(program, out _))
        {
            try
            {
                program.Uniform("vhWaterDepthNorm", Volatile.Read(ref waterDepthNormalized));
            }
            catch (Exception e)
            {
                waterDepthPrograms.Remove(program);
                LogWaterDepthWarningOnce(program.PassName ?? "unknown", "depth-scale bind failed: " + e.Message);
            }
        }
    }

    void FailPass(string passName, string reason)
    {
        if (!failedPasses.Add(passName)) return;
        try
        {
            logger?.Warning("[Landscapes] vanilla shadow injection skipped '{0}' ({1}).", passName, reason);
        }
        catch
        {
        }
    }

    void LogWaterDepthWarningOnce(string key, string reason)
    {
        if (!waterDepthLoggedPasses.Add(key)) return;
        try
        {
            logger?.Warning("[Landscapes] vanilla water depth-scale skipped '{0}' ({1}).", key, reason);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        Interlocked.CompareExchange(ref active, null, this);
        activeProgramIds.Clear();
        activeByKey.Clear();
        waterDepthPrograms.Clear();
        if (!installed) return;
        try
        {
            UnpatchAll();
        }
        catch (Exception e)
        {
            try { logger?.Warning("[Landscapes] vanilla shadow hook cleanup failed: {0}", e.Message); }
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

    // ---- Pure GLSL rewriters (testable offline without OpenGL) ----

    const string VertexCoordsAnchor = "void calcShadowMapCoords(mat4 modelviewMat, vec4 worldPos) {";
    const string VertexApplyLightAnchor = "vec4 applyLight(vec3 ambientColor, vec4 lightColor, int renderFlags, vec4 worldPos) {";
    const string VertexNoPointLightAnchor = "rgba.a = 1;";
    const string VertexPointLightAnchor = "rgba *= bMax / ((rgba.r + rgba.g + rgba.b) / 3);";

    const string VertexDecls =
        "\nout vec3 vhWorldPos;\n"
        + "out float vhSkyLight;\n"
        + "uniform int vhSteadyWeatherOn;\n"
        + "uniform vec3 vhSeamAmbient;\n"
        + "uniform float vhSeamShadowIntensity;\n"
        + "#if SHADOWQUALITY == 0\n"
        + "out float vhBlockBright;\n"
        + "#endif\n";

    const string FragmentShadowFnAnchor = "float getBrightnessFromShadowMap() {";
    const string FragmentNormalFnAnchor = "float getBrightnessFromNormal(";
    const string FragmentBlockBrightAnchor = "b = clamp(b + blockBrightness, 0, 1);";
    const string FragmentNoShadowReturnAnchor = "return 1.0;";
    const string FragmentApplyNormalAnchor = "vec4 applyFogAndShadowWithNormal(";
    const string FragmentApplyBrightAnchor = "vec4 applyFogAndShadowFromBrightness(";
    const string FragmentApplyFogLine = "vec4 outcolor = applyFog(rgbaPixel, fogAmount);";
    const string ShadowFarInitAnchor = "float totalFar = 9.0;";
    const string ShadowFarLoopGuard = "if (shadowCoordsFar.w > 0)";
    const string ShadowNearLoopGuard = "if (shadowCoordsNear.w > 0)";
    const string ShadowFarTerm = "shadowIntensity * totalFar";
    const string ShadowNearTerm = "shadowIntensity * totalNear";
    const string DayBoostLine = "b *= 1+max(0.0, shadowIntensity * 2.0 - 1.66) / 1.5;";
    const string NormalFloorExpr = "0.34 + (1 - shadowIntensity)/8.0";
    const string WaterSpecularExpr = "clamp(1.5 * shadowIntensity, 0, 1)";

    internal const string LodDepthSpanToken = "__VH_LOD_DEPTH_SPAN__";

    /// <summary>
    /// Sun-disc penumbra helpers (0.5.4-dev.58), shared verbatim by the vanilla patch, cached terrain
    /// (<c>lodfragmentinputs.fsh</c>) and seam fog (<c>lodsilhouettefogvolume.fsh</c>); a check compares the copies.
    /// Mirrors <see cref="HorizonSunDiscMath"/>. Needs <c>vhSunDiscParams</c> declared first.
    /// </summary>
    internal const string SunDiscGlslHelpers =
        "float vhDiscAreaAbove(float u)\n"
        + "{\n"
        + "    return clamp(0.5 - 0.5 * u, 0.0, 1.0);\n"
        + "}\n"
        + "float vhDiscShadowFromAngle(float vhTheta)\n"
        + "{\n"
        + "    float vhAFlat = vhDiscAreaAbove(-vhSunDiscParams.x / vhSunDiscParams.y);\n"
        + "    if (vhAFlat <= 1e-4) return vhTheta > 1e-5 ? 1.0 : 0.0;\n"
        + "    float vhARidge = vhDiscAreaAbove((vhTheta - vhSunDiscParams.x) / vhSunDiscParams.y);\n"
        + "    return clamp((vhAFlat - vhARidge) / vhAFlat, 0.0, 1.0);\n"
        + "}\n"
        + "float vhDiscShadowFromRise(float rise)\n"
        + "{\n"
        + "    return vhDiscShadowFromAngle(atan(rise));\n"
        + "}\n"
        + "float vhDiscBlockerAngle(vec4 vhTex, float y)\n"
        + "{\n"
        + "    float vhY = y / 4096.0;\n"
        + "    float vhS = 0.0;\n"
        + "    if (vhTex.y > 0.0002) vhS = max(vhS, (vhTex.x - vhY) / vhTex.y);\n"
        + "    if (vhTex.w > 0.0002) vhS = max(vhS, (vhTex.z - vhY) / vhTex.w);\n"
        + "    return atan(vhS);\n"
        + "}\n"
        + "float vhSampleHorizonShadow(vec4 vhTex, float y, float bias, float ramp)\n"
        + "{\n"
        + "    if (vhSunDiscParams.y <= 0.0) return clamp((vhTex.x * 4096.0 - (y + bias)) / ramp, 0.0, 1.0);\n"
        + "    float vhYc = y + bias;\n"
        + "    return 0.5 * (vhDiscShadowFromAngle(vhDiscBlockerAngle(vhTex, vhYc + 0.25 * ramp))\n"
        + "        + vhDiscShadowFromAngle(vhDiscBlockerAngle(vhTex, vhYc + 0.75 * ramp)));\n"
        + "}\n"
        + "float vhCoarseDiscShadow(float land, float rayBase, float along)\n"
        + "{\n"
        + "    return 0.5 * (vhDiscShadowFromRise((land - (rayBase + 1.5)) / along)\n"
        + "        + vhDiscShadowFromRise((land - (rayBase + 4.5)) / along));\n"
        + "}\n";

    const string FragmentHelpers =
        "\nin vec3 vhWorldPos;\n"
        + "in float vhSkyLight;\n"
        + "#if SHADOWQUALITY == 0\n"
        + "in float vhBlockBright;\n"
        + "#endif\n"
        + "uniform int vhVanillaShadowsOn;\n"
        + "uniform int vhSteadyWeatherOn;\n"
        + "uniform int vhVanillaLiveCascades;\n"
        + "uniform float vhLowSunFloor;\n"
        + "uniform int vhLowSunHorizon;\n"
        + "uniform int vhLowSun3d;\n"
        + "uniform float vhSeamShadowIntensity;\n"
        + "uniform float vhCameraY;\n"
        + "uniform vec3 vhSunPos;\n"
        + "uniform float vhDirectShadow;\n"
        + "uniform float vhShadowContrast;\n"
        + "uniform int vhCloudFadeOn;\n"
        + "uniform float vhCloudShadowStrength;\n"
        + "uniform float vhCloudMixScale;\n"
        + "uniform float vhCloudWeatherLoss;\n"
        + "uniform sampler2D vhCloudShadowBounds;\n"
        + "uniform int vhCloudShadowBoundsReady;\n"
        + "uniform sampler2D vhCloudShadowProjection;\n"
        + "uniform vec4 vhCloudProjection;\n"
        + "uniform vec2 vhCloudOrigin;\n"
        + "uniform float vhCloudLevel;\n"
        + "uniform float vhCloudTileSize;\n"
        + "uniform sampler2D vhShadowHeights;\n"
        + "uniform vec2 vhShadowWrap;\n"
        + "uniform float vhShadowSpan;\n"
        + "uniform float vhShadowReach;\n"
        + "uniform sampler2D vhFineShadowHeights;\n"
        + "uniform float vhSmallShadowShare;\n"
        + "uniform vec2 vhFineShadowWrap;\n"
        + "uniform float vhFineShadowSpan;\n"
        + "uniform float vhFineShadowReach;\n"
        + "uniform sampler2DShadow vhLodShadowMap;\n"
        + "uniform int vhLodShadowMapReady;\n"
        + "uniform mat4 vhLodShadowMatrix;\n"
        + "uniform vec3 vhLodShadowOffset;\n"
        + "uniform vec2 vhLodShadowFade;\n"
        + "uniform /*by location*/ sampler2DArray vhHorizonShadowMap;\n"
        + "uniform int vhHorizonShadowReady;\n"
        + "uniform vec2 vhSunDiscParams;\n"
        + "uniform float vhVanillaCastReach;\n"
        + "uniform mat4 vhVanillaShadowMatrix;\n"
        + "uniform int vhShadowSplitDebug;\n"
        + "float vhDbgVanilla = 0.0;\n"
        + "float vhDbgHill = 0.0;\n"
        + "float vhDbgCloud = 0.0;\n"
        + SunDiscGlslHelpers
        + "\n"
        + "float vhApplyWorldShadows(float b, float vhVanillaCov, vec3 vhNormal) {\n"
        + "    if (vhVanillaShadowsOn == 0) return b;\n"
        + "    if (vhShadowSplitDebug == 1) vhDbgVanilla = clamp((1.0 - b) * 2.0, 0.0, 1.0);\n"
        + "    float vhOpenSky = smoothstep(0.05, 0.25, vhSkyLight);\n"
        + "    if (vhOpenSky <= 0.0) return b;\n"
        + "    float vhFaceFactor = 1.0;\n"
        + "    if (vhShadowContrast > 0.0) {\n"
        + "        float vhNLen = length(vhNormal);\n"
        + "        vec3 vhN = vhNLen > 0.001 ? vhNormal / vhNLen : vec3(0.0, 1.0, 0.0);\n"
        + "        float vhUpDrop = (1.0 - clamp(vhN.y, -1.0, 1.0)) * 0.27;\n"
        + "        float vhAxisDrop = vhN.x * vhN.x * 0.15 + vhN.z * vhN.z * 0.03;\n"
        + "        vhFaceFactor = 1.0 - vhShadowContrast * clamp(vhUpDrop + vhAxisDrop, 0.0, 0.55);\n"
        + "    }\n"
        + "    float vhYLevel = vhCameraY + vhWorldPos.y;\n"
        + "    float vhCloudMix = 0.0;\n"
        + "    float vhCloudFull = 0.0;\n"
        + "    float vhCloudCap = 1.0;\n"
        + "    float vhCloudWeatherCap = 1.0;\n"
        + "    if (vhCloudFadeOn == 1 && vhCloudMixScale > 0.0) {\n"
        + "        vec2 vhCloudHeights = vhCloudShadowBoundsReady == 1\n"
        + "            ? texelFetch(vhCloudShadowBounds, ivec2(0), 0).xy : vec2(-1.25, 11.0);\n"
        + "        vec2 vhCloudPosition = (vhWorldPos.xz - vhCloudOrigin) / vhCloudTileSize;\n"
        + "        float vhCloudReceiver = (vhYLevel - vhCloudLevel) / vhCloudTileSize;\n"
        + "        float vhSunCloudBlocked = 0.0;\n"
        + "        if (vhCloudHeights.x < vhCloudHeights.y && vhCloudReceiver < vhCloudHeights.y\n"
        + "            && vhCloudProjection.z > 0.0 && vhCloudReceiver <= vhCloudHeights.x) {\n"
        + "            vec2 vhCloudAtReference = vhCloudPosition\n"
        + "                + (min(-1.25, vhCloudHeights.x) - vhCloudReceiver) * vhCloudProjection.xy;\n"
        + "            vec2 vhCloudUv = (vhCloudAtReference + vhCloudProjection.w) * vhCloudProjection.z;\n"
        + "            if (all(greaterThanEqual(vhCloudUv, vec2(0.0))) && all(lessThan(vhCloudUv, vec2(1.0))))\n"
        + "                vhSunCloudBlocked = textureLod(vhCloudShadowProjection, vhCloudUv, 0.0).r;\n"
        + "        }\n"
        + "        vhCloudMix = clamp(vhSunCloudBlocked * vhCloudMixScale * vhOpenSky, 0.0, 1.0);\n"
        + "        vhCloudWeatherCap = 1.0 - vhSunCloudBlocked * vhOpenSky * vhCloudWeatherLoss;\n"
        + "        if (vhCloudMix > 0.0) {\n"
        + "            vhCloudFull = vhCloudShadowStrength;\n"
        + "            float vhCloudFace = mix(1.0, vhFaceFactor, clamp(vhCloudFull * 2.0, 0.0, 1.0));\n"
        + "            vhCloudCap = (1.0 - vhCloudFull) * vhCloudFace;\n"
        + "        }\n"
        + "    }\n"
        + "    float vhHillDark = 0.0;\n"
        + "    if ((vhCloudMix < 1.0 || vhShadowSplitDebug == 1) && vhDirectShadow > 0.0 && vhSunPos.y > 0.003) {\n"
        + "        float vhSunFlat = length(vhSunPos.xz);\n"
        + "        float vhFromCamera = length(vhWorldPos.xz);\n"
        + "        float vhShadowFade = 1.0 - smoothstep(0.85 * vhShadowReach, vhShadowReach, vhFromCamera);\n"
        + "        float vhDirect = vhDirectShadow * vhOpenSky;\n"
        + "        if (vhSunFlat > 0.001 && vhFromCamera < vhShadowReach && vhDirect * vhShadowFade > 0.0\n"
        + "            && (vhShadowSplitDebug == 1 || (1.0 - vhDirect * vhShadowFade) * vhFaceFactor < b)) {\n"
        + "            vec2 vhSunDir = vhSunPos.xz / vhSunFlat;\n"
        + "            float vhSunRise = vhSunPos.y / vhSunFlat;\n"
        + "            float vhReachSq = vhShadowReach * vhShadowReach;\n"
        + "            bool vhUse3dMap = vhLodShadowMapReady == 1 && vhSmallShadowShare > 0.0;\n"
        + "            bool vhLowSunHorizonMix = vhLowSunHorizon == 1 && vhHorizonShadowReady == 1 && !vhUse3dMap && vhSmallShadowShare > 0.0 && vhSunPos.y < 0.03;\n"
        + "            bool vhCheckGame = !vhUse3dMap && !vhLowSunHorizonMix && vhVanillaCov > 0.0 && vhVanillaCastReach > 0.0;\n"
        + "            float vhCastReachSq = vhVanillaCastReach * vhVanillaCastReach;\n"
        + "            float vhBoxDist = vhUse3dMap ? length(vhWorldPos.xz + vhLodShadowOffset.xz) : 0.0;\n"
        + "            float vhSun3dFade = vhLowSun3d == 1 ? 1.0 : smoothstep(0.03, 0.08, vhSunPos.y);\n"
        + "            float vhFallbackKeep = vhLowSunHorizon == 1 && vhUse3dMap && vhHorizonShadowReady != 1 ? 1.0 - vhSun3dFade : 0.0;\n"
        + "            float vhShadowed = 0.0;\n"
        + "            bool vhHorizonUsed = false;\n"
        + "            float vhHorizonFullShadow = 0.0;\n"
        + "            float vhHorizonBoxFade = 0.0;\n"
        + "            if (vhHorizonShadowReady == 1 && !vhCheckGame) {\n"
        + "                vhHorizonUsed = true;\n"
        + "                vec2 vhHorizonUv = (vhWorldPos.xz + vhShadowWrap) / vhShadowSpan;\n"
        + "                vec4 vhHorizonFar = texture(vhHorizonShadowMap, vec3(vhHorizonUv, 0.0));\n"
        + "                vec4 vhHorizonFull = texture(vhHorizonShadowMap, vec3(vhHorizonUv, 1.0));\n"
        + "                float vhHorizonFarShadow = vhSampleHorizonShadow(vhHorizonFar, vhYLevel, 1.0, 4.0);\n"
        + "                vhHorizonFullShadow = vhSampleHorizonShadow(vhHorizonFull, vhYLevel, 0.5, 3.0);\n"
        + "                if (vhUse3dMap) {\n"
        + "                    float vhNearOccluderBox = length(vhWorldPos.xz + vhSunDir * 48.0 + vhLodShadowOffset.xz);\n"
        + "                    vhHorizonBoxFade = smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, vhBoxDist);\n"
        + "                    if (vhLowSunHorizon == 1) vhHorizonBoxFade *= vhSun3dFade;\n"
        + "                    float vhHorizonNearBlend = smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, max(vhBoxDist, vhNearOccluderBox));\n"
        + "                    float vhFullTarget = vhLowSunHorizon == 1 ? mix(1.0 - vhVanillaCov, vhHorizonNearBlend, vhSun3dFade) : vhHorizonNearBlend;\n"
        + "                    vhShadowed = mix(vhHorizonFarShadow, vhHorizonFullShadow, vhFullTarget);\n"
        + "                } else if (vhLowSunHorizonMix) {\n"
        + "                    vhShadowed = mix(vhHorizonFullShadow, vhHorizonFarShadow, vhVanillaCov);\n"
        + "                } else {\n"
        + "                    vhShadowed = vhHorizonFullShadow;\n"
        + "                }\n"
        + "            } else {\n"
        + "                const float vhCoarseSteps[12] = float[12](\n"
        + "                    12.0, 17.4, 25.23, 36.58, 53.05, 76.92, 111.53, 161.72, 234.49, 340.01, 493.02, 714.88);\n"
        + "                bool vhCheckFallbackGame = vhFallbackKeep > 0.0 && vhVanillaCov > 0.0 && vhVanillaCastReach > 0.0;\n"
        + "                float vhShadowedFallback = 0.0;\n"
        + "                int vhStartStep = vhUse3dMap && vhFallbackKeep <= 0.0 && vhBoxDist < vhLodShadowFade.x - 12.0\n"
        + "                    ? min(12, int(ceil(log2((vhLodShadowFade.x - vhBoxDist) / 12.0) * 1.8654875 - 0.001)))\n"
        + "                    : 0;\n"
        + "                for (int vhStep = vhStartStep; vhStep < 12; vhStep++) {\n"
        + "                    float vhAlong = vhCoarseSteps[vhStep];\n"
        + "                    vec2 vhAt = vhWorldPos.xz + vhSunDir * vhAlong;\n"
        + "                    if (dot(vhAt, vhAt) > vhReachSq) break;\n"
        + "                    float vhCoarseWeight = vhUse3dMap\n"
        + "                        ? smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, length(vhAt + vhLodShadowOffset.xz))\n"
        + "                        : 1.0;\n"
        + "                    if (vhCoarseWeight > 0.0 || vhFallbackKeep > 0.0) {\n"
        + "                        float vhLand = texture(vhShadowHeights, (vhAt + vhShadowWrap) / vhShadowSpan).r * 4096.0;\n"
        + "                        float vhRay = vhYLevel + 1.5 + vhSunRise * vhAlong;\n"
        + "                        float vhRawBlock = vhSunDiscParams.y > 0.0\n"
        + "                            ? vhCoarseDiscShadow(vhLand, vhYLevel + 1.5, vhAlong)\n"
        + "                            : clamp((vhLand - vhRay) / 6.0, 0.0, 1.0);\n"
        + "                        if (vhRawBlock > 0.0) {\n"
        + "                            float vhGame = 0.0;\n"
        + "                            if ((vhCheckGame || vhCheckFallbackGame) && dot(vhAt, vhAt) < vhCastReachSq) {\n"
        + "                                vec4 vhMap = vhVanillaShadowMatrix * vec4(vhAt.x, vhLand - 1.0 - vhCameraY, vhAt.y, 1.0);\n"
        + "                                if (all(greaterThanEqual(vhMap.xy, vec2(0.03))) && all(lessThanEqual(vhMap.xy, vec2(0.97))) && vhMap.z < 0.98)\n"
        + "                                    vhGame = vhVanillaCov;\n"
        + "                            }\n"
        + "                            if (vhFallbackKeep > 0.0) {\n"
        + "                                vhShadowed = max(vhShadowed, vhRawBlock * vhCoarseWeight);\n"
        + "                                vhShadowedFallback = max(vhShadowedFallback, vhRawBlock * (1.0 - vhGame));\n"
        + "                                if (vhShadowed >= 1.0 && vhShadowedFallback >= 1.0) break;\n"
        + "                            } else {\n"
        + "                                vhShadowed = max(vhShadowed, vhRawBlock * vhCoarseWeight * (1.0 - vhGame));\n"
        + "                                if (vhShadowed >= 1.0) break;\n"
        + "                            }\n"
        + "                        }\n"
        + "                    }\n"
        + "                }\n"
        + "                if (vhFallbackKeep > 0.0)\n"
        + "                    vhShadowed = mix(vhShadowed, vhShadowedFallback, vhFallbackKeep);\n"
        + "            }\n"
        + "            float vhFineShare = vhSmallShadowShare * (1.0 - vhVanillaCov);\n"
        + "            float vhShadow3d = 0.0;\n"
        + "            if (vhUse3dMap && vhSmallShadowShare > vhShadowed && vhBoxDist < vhLodShadowFade.y) {\n"
        + "                vec3 vhLs = (vhLodShadowMatrix * vec4(vhWorldPos.xyz + vhLodShadowOffset, 1.0)).xyz;\n"
        + "                if (vhLs.x > 0.01 && vhLs.x < 0.99 && vhLs.y > 0.01 && vhLs.y < 0.99\n"
        + "                    && vhLs.z > 0.0 && vhLs.z < 0.999) {\n"
        + "                    float vhTexel = 1.0 / 2048.0;\n"
        + "                    float vhLegacySkipZ = mix(0.0012, max(0.0012, vhVanillaCastReach / __VH_LOD_DEPTH_SPAN__), vhVanillaCov);\n"
        + "                    float vhSunAlongH = dot(vhWorldPos.xz, vhSunDir);\n"
        + "                    float vhDistSqH = dot(vhWorldPos.xz, vhWorldPos.xz);\n"
        + "                    float vhRemH = vhDistSqH < vhCastReachSq\n"
        + "                        ? max(0.0, -vhSunAlongH + sqrt(max(0.0, vhSunAlongH * vhSunAlongH - (vhDistSqH - vhCastReachSq))))\n"
        + "                        : 0.0;\n"
        + "                    float vhSkipBlocks = vhRemH / max(vhSunFlat, 0.001);\n"
        + "                    float vhReachFade = smoothstep(0.0, 32.0, vhVanillaCastReach - vhFromCamera);\n"
        + "                    float vhSkipWeight = smoothstep(0.65, 0.95, vhVanillaCov) * vhReachFade;\n"
        + "                    float vhCylSkipZ = mix(0.0012, max(0.0012, vhSkipBlocks / __VH_LOD_DEPTH_SPAN__), vhSkipWeight);\n"
        + "                    float vhSkipZ = min(vhLegacySkipZ, vhCylSkipZ);\n"
        + "                    float vhZ = vhLs.z - vhSkipZ;\n"
        + "                    float vhLit = vhZ <= 0.0 ? 1.0 : 0.25 * (\n"
        + "                        texture(vhLodShadowMap, vec3(vhLs.xy + vec2(-0.75, -0.25) * vhTexel, vhZ)) +\n"
        + "                        texture(vhLodShadowMap, vec3(vhLs.xy + vec2( 0.25, -0.75) * vhTexel, vhZ)) +\n"
        + "                        texture(vhLodShadowMap, vec3(vhLs.xy + vec2( 0.75,  0.25) * vhTexel, vhZ)) +\n"
        + "                        texture(vhLodShadowMap, vec3(vhLs.xy + vec2(-0.25,  0.75) * vhTexel, vhZ)));\n"
        + "                    vhShadow3d = (1.0 - vhLit) * vhSun3dFade * vhSmallShadowShare;\n"
        + "                    if (!vhHorizonUsed) {\n"
        + "                        float vhMapWeight = 1.0 - smoothstep(vhLodShadowFade.x, vhLodShadowFade.y, vhBoxDist);\n"
        + "                        vhShadowed = max(vhShadowed, vhShadow3d * vhMapWeight);\n"
        + "                    }\n"
        + "                }\n"
        + "            }\n"
        + "            float vhFineKeep = vhUse3dMap ? vhFallbackKeep : 1.0;\n"
        + "            if (vhFineKeep > 0.0 && vhFineShare * vhFineKeep > vhShadowed && vhFromCamera < vhFineShadowReach) {\n"
        + "                float vhFineReachSq = vhFineShadowReach * vhFineShadowReach;\n"
        + "                float vhSmall = 0.0;\n"
        + "                float vhNear = 2.0;\n"
        + "                for (int vhFineStep = 0; vhFineStep < 8; vhFineStep++) {\n"
        + "                    vec2 vhAt = vhWorldPos.xz + vhSunDir * vhNear;\n"
        + "                    if (dot(vhAt, vhAt) > vhFineReachSq) break;\n"
        + "                    float vhLand = texture(vhFineShadowHeights, (vhAt + vhFineShadowWrap) / vhFineShadowSpan).r * 4096.0;\n"
        + "                    float vhRay = vhYLevel + 0.6 + vhSunRise * vhNear;\n"
        + "                    vhSmall = max(vhSmall, clamp((vhLand - vhRay) / 2.0, 0.0, 1.0));\n"
        + "                    if (vhSmall >= 1.0) break;\n"
        + "                    vhNear *= 1.55;\n"
        + "                }\n"
        + "                vhShadowed = max(vhShadowed, vhSmall * vhFineShare * vhFineKeep\n"
        + "                    * (1.0 - smoothstep(0.85 * vhFineShadowReach, vhFineShadowReach, vhFromCamera)));\n"
        + "            }\n"
        + "            if (vhHorizonUsed && vhUse3dMap) {\n"
        + "                vhShadowed = mix(max(vhShadowed, vhShadow3d), vhHorizonFullShadow, vhHorizonBoxFade);\n"
        + "            }\n"
        + "            vhHillDark = vhDirect * vhShadowed * vhShadowFade;\n"
        + "            if (vhShadowSplitDebug == 1) vhDbgHill = clamp(vhHillDark * 2.0, 0.0, 1.0);\n"
        + "        }\n"
        + "    }\n"
        + "    float vhClearCap = b;\n"
        + "    if (vhHillDark > 0.0) {\n"
        + "        float vhHillFace = mix(1.0, vhFaceFactor, clamp(vhHillDark * 2.0, 0.0, 1.0));\n"
        + "        vhClearCap = min(vhClearCap, (1.0 - vhHillDark) * vhHillFace);\n"
        + "    }\n"
        + "    if (vhCloudMix > 0.0) {\n"
        + "        b = mix(vhClearCap, vhCloudCap, vhCloudMix);\n"
        + "        b = min(b, vhCloudWeatherCap);\n"
        + "        if (vhShadowSplitDebug == 1) {\n"
        + "            vhDbgVanilla *= (1.0 - vhCloudMix);\n"
        + "            vhDbgHill *= (1.0 - vhCloudMix);\n"
        + "            vhDbgCloud = clamp(vhCloudFull * vhCloudMix * 2.0, 0.0, 1.0);\n"
        + "        }\n"
        + "    } else {\n"
        + "        b = vhClearCap;\n"
        + "    }\n"
        + "    return b;\n"
        + "}\n"
        + "\n"
        + "uniform int vhGroundFlashCount;\n"
        + "uniform vec4 vhGroundFlashes[16];\n"
        + "uniform vec3 vhGroundFlashColour;\n"
        + "uniform float vhGroundFlashPerLight;\n"
        + "uniform float vhGroundFlashSkyFloor;\n"
        + "uniform float vhGroundFlashSkyOpen;\n"
        + "uniform vec2 vhGroundFlashSource[16];\n"
        + "uniform int vhFlashShadows;\n"
        + "\n"
        + "vec3 vhGroundFlash(vec3 lit) {\n"
        + "    vec3 vhFace = normalize(cross(dFdx(vhWorldPos), dFdy(vhWorldPos)));\n"
        + "    if (dot(vhFace, vhWorldPos) > 0.0) vhFace = -vhFace;\n"
        + "    float vhSkySpan = vhGroundFlashSkyOpen - vhGroundFlashSkyFloor;\n"
        + "    float vhSkyT = vhSkySpan > 0.001 ? clamp((vhSkyLight - vhGroundFlashSkyFloor) / vhSkySpan, 0.0, 1.0) : 1.0;\n"
        + "    float vhSkyExposure = vhSkyT * vhSkyT;\n"
        + "    if (vhSkyExposure <= 0.0) return vec3(0.0);\n"
        + "    float vhPixelY = vhCameraY + vhWorldPos.y;\n"
        + "    float vhFlashLit = 0.0;\n"
        + "    for (int vhFlash = 0; vhFlash < vhGroundFlashCount; vhFlash++) {\n"
        + "        vec4 vhF = vhGroundFlashes[vhFlash];\n"
        + "        vec2 vhD = (vhWorldPos.xz - vhF.xy) / max(vhF.z, 1.0);\n"
        + "        float vhQ = max(0.0, 1.0 - dot(vhD, vhD));\n"
        + "        if (vhQ <= 0.0) continue;\n"
        + "        vec2 vhSource = vhGroundFlashSource[vhFlash];\n"
        + "        vec3 vhToLight = vec3(vhF.x - vhWorldPos.x, vhSource.x - vhPixelY, vhF.y - vhWorldPos.z);\n"
        + "        float vhFacing = clamp(0.5 + 0.9 * dot(vhFace, normalize(vhToLight)), 0.15, 1.3);\n"
        + "        float vhSight = 1.0;\n"
        + "        if (vhSource.y > 0.5 && vhFlashShadows == 1 && length(vhToLight.xz) > 4.0) {\n"
        + "            float vhBlocked = 0.0;\n"
        + "            for (int vhStep = 1; vhStep <= 10; vhStep++) {\n"
        + "                float vhT = float(vhStep) / 11.0;\n"
        + "                vhT *= vhT;\n"
        + "                if (vhT * length(vhToLight.xz) < 10.0) continue;\n"
        + "                vec2 vhAt = vhWorldPos.xz + vhToLight.xz * vhT;\n"
        + "                if (dot(vhAt, vhAt) > vhShadowReach * vhShadowReach) break;\n"
        + "                float vhLand = textureLod(vhShadowHeights, (vhAt + vhShadowWrap) / vhShadowSpan, 0.0).r * 4096.0;\n"
        + "                float vhRay = vhPixelY + 2.0 + vhToLight.y * vhT;\n"
        + "                vhBlocked = max(vhBlocked, clamp((vhLand - vhRay) / 8.0, 0.0, 1.0));\n"
        + "                if (vhBlocked >= 1.0) break;\n"
        + "            }\n"
        + "            vhSight = 1.0 - vhBlocked;\n"
        + "        }\n"
        + "        vhFlashLit += vhF.w * vhQ * vhQ * vhFacing * vhSight;\n"
        + "    }\n"
        + "    vec3 vhAlbedo = lit * vhGroundFlashPerLight;\n"
        + "    float vhPeak = max(vhAlbedo.r, max(vhAlbedo.g, vhAlbedo.b));\n"
        + "    if (vhPeak > 1.0) vhAlbedo /= vhPeak;\n"
        + "    return vhAlbedo * vhSkyExposure * vhGroundFlashColour * min(vhFlashLit, 1.5);\n"
        + "}\n"
        + "\n"
        + "vec3 vhApplyShadowDebug(vec3 col) {\n"
        + "    float m = max(vhDbgVanilla, max(vhDbgHill, vhDbgCloud));\n"
        + "    if (m <= 0.01) return col;\n"
        + "    vec3 tint = vec3(vhDbgHill, vhDbgCloud, vhDbgVanilla) / max(vhDbgHill + vhDbgCloud + vhDbgVanilla, 0.001);\n"
        + "    return mix(col, tint, clamp(m * 0.65, 0.0, 0.65));\n"
        + "}\n\n";

    internal static bool TryPatchVertex(string source, out string patched, out string reason)
    {
        patched = source;
        reason = "";
        int coordsAt = source.IndexOf(VertexCoordsAnchor, StringComparison.Ordinal);
        if (coordsAt < 0) { reason = "calcShadowMapCoords"; return false; }

        int applyAt = source.IndexOf(VertexApplyLightAnchor, StringComparison.Ordinal);
        if (applyAt < 0) { reason = "applyLight"; return false; }

        int noPtAt = source.IndexOf(VertexNoPointLightAnchor, StringComparison.Ordinal);
        if (noPtAt < 0) { reason = "applyLightWithoutPointLight"; return false; }

        int ptAt = source.IndexOf(VertexPointLightAnchor, applyAt, StringComparison.Ordinal);
        if (ptAt < 0) { reason = "applyLight bMax"; return false; }

        string s = source;
        s = ReplaceOnce(s, VertexCoordsAnchor,
            VertexDecls + VertexCoordsAnchor + "\n\tvhWorldPos = worldPos.xyz;\n");
        s = ReplaceOnce(s, VertexApplyLightAnchor,
            VertexApplyLightAnchor + "\n\tif (vhSteadyWeatherOn == 1) ambientColor = vhSeamAmbient;\n\tvhSkyLight = lightColor.a;\n");
        s = ReplaceOnce(s, VertexNoPointLightAnchor,
            "#if SHADOWQUALITY == 0\n\tvhBlockBright = clamp(max(bGlow, bBlock) - bSun * 0.5, 0.0, 1.0);\n#endif\n\t"
            + VertexNoPointLightAnchor);
        s = ReplaceOnce(s, VertexPointLightAnchor,
            "#if SHADOWQUALITY == 0\n\tvhBlockBright = clamp(max(bGlow, max(bPoint, bBlock)) - bSun * 0.5, 0.0, 1.0);\n#endif\n\t"
            + VertexPointLightAnchor);
        if (s.Contains(NormalFloorExpr, StringComparison.Ordinal))
        {
            s = s.Replace(NormalFloorExpr,
                "0.34 + (1 - (vhSteadyWeatherOn == 1 ? vhSeamShadowIntensity : shadowIntensity))/8.0",
                StringComparison.Ordinal);
        }

        patched = s;
        return true;
    }

    internal static bool TryPatchFragment(string source, out string patched, out string reason)
    {
        patched = source;
        reason = "";
        int fnStart = source.IndexOf(FragmentShadowFnAnchor, StringComparison.Ordinal);
        if (fnStart < 0) { reason = "getBrightnessFromShadowMap"; return false; }
        int fnEnd = source.IndexOf(FragmentNormalFnAnchor, fnStart, StringComparison.Ordinal);
        if (fnEnd < 0) { reason = "getBrightnessFromNormal"; return false; }

        string fnBody = source[fnStart..fnEnd];
        if (!fnBody.Contains(ShadowFarInitAnchor, StringComparison.Ordinal))
        {
            reason = "totalFar init";
            return false;
        }
        if (!fnBody.Contains(ShadowFarTerm, StringComparison.Ordinal))
        {
            reason = "far shadow intensity term";
            return false;
        }
        if (!fnBody.Contains(ShadowNearTerm, StringComparison.Ordinal))
        {
            reason = "near shadow intensity term";
            return false;
        }
        if (!fnBody.Contains(FragmentBlockBrightAnchor, StringComparison.Ordinal))
        {
            reason = "blockBrightness clamp";
            return false;
        }
        if (!fnBody.Contains(FragmentNoShadowReturnAnchor, StringComparison.Ordinal))
        {
            reason = "SHADOWQUALITY == 0 return";
            return false;
        }

        string head = source[..fnStart];
        string normalArg = head.Contains("in vec3 normal;", StringComparison.Ordinal)
            || head.Contains("in vec3 normal ", StringComparison.Ordinal)
            ? "normal"
            : "vec3(0.0, 1.0, 0.0)";

        const string effShadow = "(vhSteadyWeatherOn == 1 ? vhSeamShadowIntensity : shadowIntensity)";
        const string effMapShadow = "(vhVanillaMapOk ? max(" + effShadow + ", vhLowSunFloor) : 0.0)";
        string patchedFnBody = ReplaceOnce(fnBody, ShadowFarInitAnchor,
            "#if SHADOWQUALITY > 1\n"
            + "\tbool vhVanillaMapOk = (vhVanillaShadowsOn == 0 && vhLowSunFloor == 0.0) || vhVanillaLiveCascades >= 2;\n"
            + "\t#else\n"
            + "\tbool vhVanillaMapOk = (vhVanillaShadowsOn == 0 && vhLowSunFloor == 0.0) || vhVanillaLiveCascades >= 1;\n"
            + "\t#endif\n"
            + "\t" + ShadowFarInitAnchor)
            .Replace(ShadowFarTerm, effMapShadow + " * totalFar", StringComparison.Ordinal)
            .Replace(ShadowNearTerm, effMapShadow + " * totalNear", StringComparison.Ordinal);
        // Skip the 9-18 stale shadow-map texture lookups when the engine skipped its shadow pass.
        // Optional optimization: effMapShadow already zeroes totalFar/totalNear even if an anchor moves.
        if (patchedFnBody.Contains(ShadowFarLoopGuard, StringComparison.Ordinal))
            patchedFnBody = ReplaceOnce(patchedFnBody, ShadowFarLoopGuard, "if (vhVanillaMapOk && shadowCoordsFar.w > 0)");
        if (patchedFnBody.Contains(ShadowNearLoopGuard, StringComparison.Ordinal))
            patchedFnBody = ReplaceOnce(patchedFnBody, ShadowNearLoopGuard, "if (vhVanillaMapOk && shadowCoordsNear.w > 0)");
        patchedFnBody = ReplaceOnce(patchedFnBody, FragmentBlockBrightAnchor,
            "#if SHADOWQUALITY > 1\n"
            + "\tfloat vhVanillaCov = vhVanillaMapOk ? clamp(shadowCoordsFar.w + shadowCoordsNear.w, 0.0, 1.0) : 0.0;\n"
            + "\t#else\n"
            + "\tfloat vhVanillaCov = vhVanillaMapOk ? clamp(shadowCoordsFar.w, 0.0, 1.0) : 0.0;\n"
            + "\t#endif\n"
            + $"\tb = vhApplyWorldShadows(b, vhVanillaCov, {normalArg});\n"
            + "\t" + FragmentBlockBrightAnchor);

        int lastReturn = patchedFnBody.LastIndexOf(FragmentNoShadowReturnAnchor, StringComparison.Ordinal);
        patchedFnBody = patchedFnBody[..lastReturn]
            + $"#if SHADOWQUALITY == 0\n\treturn clamp(vhApplyWorldShadows(1.0, 0.0, {normalArg}) + vhBlockBright, 0.0, 1.0);\n\t#else\n\treturn 1.0;\n\t#endif"
            + patchedFnBody[(lastReturn + FragmentNoShadowReturnAnchor.Length)..];

        string tail = source[fnEnd..]
            .Replace(DayBoostLine, $"b *= 1+max(0.0, {effShadow} * 2.0 - 1.66) / 1.5;", StringComparison.Ordinal)
            .Replace(NormalFloorExpr, $"0.34 + (1 - {effShadow})/8.0", StringComparison.Ordinal)
            .Replace(WaterSpecularExpr, $"clamp(1.5 * {effShadow}, 0, 1)", StringComparison.Ordinal);

        string lodDepthSpan = (2f * LodShadowMapMath.DepthHalfBlocks).ToString("0.0", CultureInfo.InvariantCulture);
        string helpers = FragmentHelpers.Replace(LodDepthSpanToken, lodDepthSpan, StringComparison.Ordinal);
        string s = source[..fnStart] + helpers + patchedFnBody + tail;

        // Optional shadowsplit debug tint in applyFogAndShadowWithNormal and applyFogAndShadowFromBrightness.
        s = InjectDebugAfterAnchor(s, FragmentApplyNormalAnchor);
        s = InjectDebugAfterAnchor(s, FragmentApplyBrightAnchor);

        // In chunkopaque.fsh, getBrightnessFromShadowMap() runs before the alpha-test discard,
        // forcing every transparent leaf-cutout pixel in dense forests through 18 vanilla shadow
        // taps + our world shadow pass before throwing it away. OutColor.a == texColor.a through
        // applyFogAndShadowFromBrightness, so discarding cutout pixels upfront is visually identical
        // and skips 50-70% of leaf fragment work.
        const string chunkOpaqueShadowAnchor = "float b = getBrightnessFromShadowMap();";
        const string chunkOpaqueAlphaCheck = "float aTest = outColor.a + max(0.0, 1 - rgba.a) * min(1, outColor.a * 10) - lod0Fade;";
        int mainAt = s.IndexOf("void main()", StringComparison.Ordinal);
        if (mainAt >= 0 && s.Contains(chunkOpaqueAlphaCheck, StringComparison.Ordinal))
        {
            int callAt = s.IndexOf(chunkOpaqueShadowAnchor, mainAt, StringComparison.Ordinal);
            if (callAt > mainAt)
            {
                s = s[..callAt]
                    + "#if NORMALVIEW == 0\n"
                    + "\tfloat vhEarlyAlpha = texColor.a + max(0.0, 1.0 - rgba.a) * min(1.0, texColor.a * 10.0) - lod0Fade;\n"
                    + "\tif ((renderFlags & WindModeBitMask) == WindModeWeakLowAlphaTest) vhEarlyAlpha *= 4.0;\n"
                    + "\tif (vhEarlyAlpha < alphaTest || rgba.a < 0.005) discard;\n"
                    + "\t#endif\n"
                    + "\t" + s[callAt..];
            }
        }

        patched = s;
        return true;
    }

    /// <summary>
    /// Distant lightning's ground glow on vanilla terrain, after shadow and before fog (dev.90; owner: our
    /// light did not spill into the vanilla area). <c>vhGroundFlash</c> in <see cref="FragmentHelpers"/>
    /// takes the same lit spots as cached terrain, camera-relative. A vanilla pixel is already its texture
    /// times its light, so dividing by the light at the seam (<c>vhGroundFlashPerLight</c>, the inverse of
    /// distant terrain's own light there) recovers the texture for sky-lit ground, and the glow is added as
    /// distant terrain adds it: no edge where vanilla hands over.
    /// </summary>
    internal const string GroundFlashLine =
        "if (vhGroundFlashCount > 0) rgbaPixel.rgb += vhGroundFlash(rgbaPixel.rgb);\n\t";

    // ---- ZFar-invariant water shore foam & underwater murkiness (0.5.5-dev.32) ----
    // Vanilla Camera.ZFar is 3000.0; fogandlight.fsh's linearDepth() returns eyeDepth / zFar.
    // Lifting MainCamera.ZFar for distant terrain and Farseer silhouettes shrinks linearDepth()
    // by 3000 / zFar, inflating chunkliquid's shore-foam depth cutoff and weakening
    // underwatereffects.fsh's underwater murkiness by the same factor. Rescaling only those two
    // depth-difference call sites preserves getSkyMurkiness() (where depthSample == 1.0 must stay
    // 1.0) and stays synchronized with zFar with an A/B toggle (vhWaterDepthNorm, default 1).
    internal const float VanillaReferenceZFar = 3000f;
    internal const string WaterDepthZFarDeclAnchor = "uniform float zFar = 1500.0;";
    internal const string WaterDepthNormDecl = "uniform int vhWaterDepthNorm = 1;";
    internal const string WaterDepthScaleExpr = "(vhWaterDepthNorm != 0 ? zFar / 3000.0 : 1.0)";
    internal const string ChunkLiquidFoamDiffAnchor =
        "float diff = ownDepth - linearDepth(texture(depthTex, vec2(x + dx/frameSize.x, y + dy/frameSize.y)).x);";
    internal const string ChunkLiquidFoamDiffReplacement =
        "float diff = (ownDepth - linearDepth(texture(depthTex, vec2(x + dx/frameSize.x, y + dy/frameSize.y)).x)) * "
        + WaterDepthScaleExpr + ";";
    internal const string UnderwaterMurkReturnAnchor =
        "return clamp(max(0.0, fdepth - ldepth)*350.0, 0.0, 1.0);";
    internal const string UnderwaterMurkReturnReplacement =
        "return clamp(max(0.0, fdepth - ldepth) * (350.0 * " + WaterDepthScaleExpr + "), 0.0, 1.0);";

    internal static bool TryPatchWaterDepthScale(
        string source,
        out string patched,
        out bool patchedFoam,
        out bool patchedMurk,
        out string? diagnostic)
    {
        patched = source;
        patchedFoam = false;
        patchedMurk = false;
        diagnostic = null;

        if (source.Contains(WaterDepthNormDecl, StringComparison.Ordinal))
            return false;

        int zFarDeclCount = CountOccurrences(source, WaterDepthZFarDeclAnchor);
        if (zFarDeclCount != 1)
        {
            diagnostic = zFarDeclCount == 0 ? "zFar declaration missing" : "zFar declaration duplicated";
            return false;
        }

        int foamCount = CountOccurrences(source, ChunkLiquidFoamDiffAnchor);
        int murkCount = CountOccurrences(source, UnderwaterMurkReturnAnchor);
        if (foamCount > 1)
            diagnostic = "shore-foam depth anchor duplicated";
        if (murkCount > 1)
            diagnostic = diagnostic == null
                ? "underwater-murkiness anchor duplicated"
                : diagnostic + "; underwater-murkiness anchor duplicated";

        string s = source;
        if (foamCount == 1)
        {
            s = ReplaceOnce(s, ChunkLiquidFoamDiffAnchor, ChunkLiquidFoamDiffReplacement);
            patchedFoam = true;
        }
        if (murkCount == 1)
        {
            s = ReplaceOnce(s, UnderwaterMurkReturnAnchor, UnderwaterMurkReturnReplacement);
            patchedMurk = true;
        }

        if (!patchedFoam && !patchedMurk)
            return false;

        s = ReplaceOnce(s, WaterDepthZFarDeclAnchor, WaterDepthZFarDeclAnchor + "\n" + WaterDepthNormDecl);
        patched = s;
        return true;
    }

    static int CountOccurrences(string source, string target)
    {
        int count = 0;
        int idx = 0;
        while ((idx = source.IndexOf(target, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += target.Length;
        }
        return count;
    }

    static string InjectDebugAfterAnchor(string source, string fnAnchor)
    {
        int start = source.IndexOf(fnAnchor, StringComparison.Ordinal);
        if (start < 0) return source;
        int fogAt = source.IndexOf(FragmentApplyFogLine, start, StringComparison.Ordinal);
        if (fogAt < 0 || fogAt - start > 600) return source;
        return source[..fogAt]
            + GroundFlashLine
            + "if (vhShadowSplitDebug == 1) rgbaPixel.rgb = vhApplyShadowDebug(rgbaPixel.rgb);\n\t"
            + source[fogAt..];
    }

    static string ReplaceOnce(string source, string target, string replacement)
    {
        int at = source.IndexOf(target, StringComparison.Ordinal);
        return at < 0 ? source : source[..at] + replacement + source[(at + target.Length)..];
    }
}
