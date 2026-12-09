using System.Numerics;
using System.Text.RegularExpressions;
using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Sun-disc penumbra (0.5.4-dev.57; height-indexed exact blocker angles and square-sun profile in 0.5.4-dev.58):
/// bake reuse rules, CPU emulation of <c>lodhorizonshadow.fsh</c> in both point and disc modes, accuracy on
/// distant ridges, kink/sloped/elevated/unknown-cell fixtures, continuity, GLSL copy parity and engine-scanner
/// hiding of the array sampler.
/// </summary>
public static partial class TerrainShadowChecks
{
    const float D2R = MathF.PI / 180f;
    const float R2D = 180f / MathF.PI;

    /// <summary>The engine's own uniform scanner (ShaderProgram.collectUniformNames), verbatim.</summary>
    static readonly Regex EngineUniformScanner = new(
        @"(\s|\r\n)uniform\s*(?<type>float|int|ivec2|ivec3|ivec4|vec2|vec3|vec4|sampler2DShadow|sampler2D|samplerCube|mat3|mat4x3|mat4)\s*(\[[\d\w]+\])?\s*(?<var>[\d\w]+)",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture);

    static HashSet<string> EngineScannerNames(string code)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in EngineUniformScanner.Matches(code)) names.Add(m.Groups["var"].Value);
        return names;
    }

    static readonly string[] SunDiscFunctions =
        ["vhDiscAreaAbove", "vhDiscShadowFromAngle", "vhDiscShadowFromRise", "vhDiscBlockerAngle", "vhSampleHorizonShadow", "vhCoarseDiscShadow"];

    static int CountOf(string text, string needle)
    {
        int n = 0, at = 0;
        while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { n++; at += needle.Length; }
        return n;
    }

    static string ExtractSunDiscHelperBlock(string text)
    {
        text = text.Replace("\r\n", "\n");
        int a = text.IndexOf("float vhDiscAreaAbove(", StringComparison.Ordinal);
        int f = a < 0 ? -1 : text.IndexOf("float vhCoarseDiscShadow(", a, StringComparison.Ordinal);
        int e = f < 0 ? -1 : text.IndexOf("\n}", f, StringComparison.Ordinal);
        if (e < 0) return "";
        return Regex.Replace(text.Substring(a, e + 2 - a), @"\s+", " ").Trim();
    }

    /// <summary>Assertions on a patched or included GLSL text that carries the helpers.</summary>
    static void SunDiscHelpersOnce(Check c, string code, string what)
    {
        foreach (string fn in SunDiscFunctions)
            c.Eq(1, CountOf(code, "float " + fn + "("), what + " defines " + fn + " exactly once");
    }

    /// <summary>The scanner must see vhSunDiscParams (on consumers) and neither the hidden array sampler nor a bogus "Array".</summary>
    static void ScannerHidesHorizonArray(Check c, string code, string what, bool expectDiscParams)
    {
        HashSet<string> seen = EngineScannerNames(code);
        c.True(!seen.Contains("Array") && !seen.Contains("vhHorizonShadowMap"),
            what + ": the engine's uniform scanner captures neither \"Array\" nor vhHorizonShadowMap");
        if (expectDiscParams) c.True(seen.Contains("vhSunDiscParams"), what + ": the scanner captures vhSunDiscParams");
    }

    // ---- CPU emulation of lodhorizonshadow.fsh -------------------------------------------------------------

    static readonly float[] BakeTs = BuildBakeTs();

    static float[] BuildBakeTs()
    {
        var list = new List<float>();
        float t = 8f;
        for (int step = 0; step < 230; step++)
        {
            list.Add(t);
            t += t < 1024f ? 8f : 16f;
            if (t > 2560f) break;
        }
        return list.ToArray();
    }

    static float Q16Norm(float v) => MathF.Round(Math.Clamp(v, 0f, 1f) * 65535f) / 65535f;

    static Vector4 QuantizeTexel(Vector4 v) => new(Q16Norm(v.X), Q16Norm(v.Y), Q16Norm(v.Z), Q16Norm(v.W));

    /// <summary>Disc-mode two-blocker (H, d) bake on a 1D height profile h(t) with self cell bare-earth height h0.</summary>
    static (Vector4 Far, Vector4 Full) BakeDiscBlockers(Func<float, float> h, float h0, bool quantize)
    {
        if (h0 <= 0f) return (Vector4.Zero, Vector4.Zero);
        float baseY = h0 + HorizonSunDiscMath.GroundOffsetBlocks;
        float farP1S = 0f, farP1H = 0f, farP1D = 0f;
        float farP2Sc = -1e9f, farP2H = 0f, farP2D = 0f;
        float farP3Sc = -1e9f, farP3H = 0f, farP3D = 0f;
        float fullP1S = 0f, fullP1H = 0f, fullP1D = 0f;
        float fullP2Sc = -1e9f, fullP2H = 0f, fullP2D = 0f;
        float fullP3Sc = -1e9f, fullP3H = 0f, fullP3D = 0f;
        foreach (float t in BakeTs)
        {
            float hv = h(t);
            if (hv <= 0f) continue;
            float sFull = (hv - baseY) / t;
            if (sFull > fullP1S) { fullP1S = sFull; fullP1H = hv; fullP1D = t; }
            float scFull = hv - HorizonSunDiscMath.Pair2ReferenceSlope * t;
            if (scFull > fullP2Sc) { fullP2Sc = scFull; fullP2H = hv; fullP2D = t; }
            float scFull3 = hv - HorizonSunDiscMath.Pair3FallbackSlope * t;
            if (scFull3 > fullP3Sc) { fullP3Sc = scFull3; fullP3H = hv; fullP3D = t; }
            if (t >= 48f)
            {
                float dFar = t + 4f;
                float sFar = (hv - baseY) / dFar;
                if (sFar > farP1S) { farP1S = sFar; farP1H = hv; farP1D = dFar; }
                float scFar = hv - HorizonSunDiscMath.Pair2ReferenceSlope * dFar;
                if (scFar > farP2Sc) { farP2Sc = scFar; farP2H = hv; farP2D = dFar; }
                float scFar3 = hv - HorizonSunDiscMath.Pair3FallbackSlope * dFar;
                if (scFar3 > farP3Sc) { farP3Sc = scFar3; farP3H = hv; farP3D = dFar; }
            }
        }
        if (farP1D <= 0f) { farP1H = farP2H; farP1D = farP2D; }
        if (MathF.Abs(farP1D - farP2D) < 1f && farP3D > 0f) { farP2H = farP3H; farP2D = farP3D; }
        if (fullP1D <= 0f) { fullP1H = fullP2H; fullP1D = fullP2D; }
        if (MathF.Abs(fullP1D - fullP2D) < 1f && fullP3D > 0f) { fullP2H = fullP3H; fullP2D = fullP3D; }
        Vector4 far = HorizonSunDiscMath.EncodeBlockerTexel(farP1H, farP1D, farP2H, farP2D);
        Vector4 full = HorizonSunDiscMath.EncodeBlockerTexel(fullP1H, fullP1D, fullP2H, fullP2D);
        return quantize ? (QuantizeTexel(far), QuantizeTexel(full)) : (far, full);
    }

    /// <summary>dev.56's single-slope point-sun bake (normalized / 4096 in .x).</summary>
    static (Vector4 Far, Vector4 Full) BakePointCeilings(Func<float, float> h, float rise, bool quantize)
    {
        float far = 0f, full = 0f;
        foreach (float t in BakeTs)
        {
            if (rise * t > 384f) break;
            float hv = h(t);
            full = MathF.Max(full, hv - rise * t);
            if (t >= 48f && rise * (t + 4f) <= 384f) far = MathF.Max(far, hv - rise * (t + 4f));
        }
        full = MathF.Max(full, far);
        Vector4 f0 = new(Math.Clamp(far / 4096f, 0f, 1f), 0f, 0f, 0f);
        Vector4 f1 = new(Math.Clamp(full / 4096f, 0f, 1f), 0f, 0f, 0f);
        return quantize ? (QuantizeTexel(f0), QuantizeTexel(f1)) : (f0, f1);
    }

    /// <summary>Exact non-negative blocker elevation (radians) over the bake samples (full or far).</summary>
    static float ExactBlockerRad(Func<float, float> h, float y, bool farLayer = false)
    {
        float best = 0f;
        foreach (float t in BakeTs)
        {
            if (farLayer && t < 48f) continue;
            float denom = farLayer ? t + 4f : t;
            best = MathF.Max(best, MathF.Atan2(h(t) - y, denom));
        }
        return best;
    }

    static Func<float, float> Ridges(float ground, params (float D, float Elev)[] ridges) => t =>
    {
        foreach ((float d, float elev) in ridges)
            if (t == d) return ground + d * MathF.Tan(elev * D2R);
        return ground;
    };

    static float ShadowAt(float rise, float alphaDeg, float rDeg) =>
        HorizonSunDiscMath.DiscShadowFromRise(rise, alphaDeg * D2R, rDeg * D2R);

    /// <summary>Brute-force strip integral of a uniform level square sun blocked below theta, relative to the part above 0.</summary>
    static double BruteSquareShadow(double alphaDeg, double rDeg, double thetaDeg, int strips = 4000)
    {
        double flat = 0, blocked = 0;
        for (int i = 0; i < strips; i++)
        {
            double e = alphaDeg + rDeg * (-1.0 + (i + 0.5) * 2.0 / strips);
            if (e > 0) { flat += 1.0; if (e < thetaDeg) blocked += 1.0; }
        }
        if (flat <= 1e-12)
            return thetaDeg > 1e-5 * 180.0 / Math.PI ? 1.0 : 0.0;
        return Math.Clamp(blocked / flat, 0.0, 1.0);
    }

    static Func<float, float> NoisyTerrain() => t =>
        150f + 60f * MathF.Sin(t * 0.011f) + 25f * MathF.Sin(t * 0.07f + 1f) + ((int)(t / 8f) % 7) * 3f
        + (t == 200f ? 140f : 0f) + (t == 1500f ? 400f : 0f);

    static void SunDiscPenumbra(Check c)
    {
        string root = GameAssemblies.RepoRoot;
        HorizonSunLock(c);

        // 1. Reuse and invalidation: disc mode depends only on azimuth, never on sun elevation or positive radius tweaks.
        {
            float thr = LodShadowMapMath.SunDotThreshold;
            bool Reuse(bool valid = true, bool cl = false, bool l = false, bool cd = true, bool d = true,
                float dot = 1f, bool cam = false, bool dirty = false) =>
                HorizonSunDiscMath.CanReuseHorizonBake(valid, cl, l, cd, d, dot, cam, dirty);
            bool Must(bool valid = true, bool cl = false, bool l = false, bool cd = true, bool d = true) =>
                HorizonSunDiscMath.MustRebuildNow(valid, cl, l, cd, d);

            c.True(Reuse(), "an unchanged disc bake is reused (and slider moves within (0, 3.5] or elevation changes stay in disc mode)");
            c.False(Reuse(valid: false), "an invalid bake is not reused");
            c.False(Reuse(cl: true, l: false), "a bake-sun mode change is not reused");
            c.False(Reuse(cd: true, d: false), "disc to point sun is not reused");
            c.False(Reuse(cd: false, d: true), "point sun to disc is not reused");
            c.False(Reuse(dot: thr - 1e-5f), "a sun moved past the azimuth dot threshold is not reused");
            c.True(Reuse(dot: thr), "a sun exactly at the dot threshold is reused");
            c.False(Reuse(cam: true), "a camera past its recentre distance is not reused");
            c.False(Reuse(dirty: true), "a due height upload is not reused");
            c.True(Must(valid: false) && Must(cl: true, l: false) && Must(cd: true, d: false) && Must(cd: false, d: true),
                "invalid, bake-sun mode, and point<->disc changes must rebuild immediately");
            c.False(Must(), "steady disc mode never forces an immediate rebuild (azimuth/camera/height changes may be deferred)");
            c.True(HorizonSunDiscMath.IsDiscMode(0.1f) && HorizonSunDiscMath.IsDiscMode(2.5f) && HorizonSunDiscMath.IsDiscMode(3.5f)
                    && !HorizonSunDiscMath.IsDiscMode(0f) && !HorizonSunDiscMath.IsDiscMode(-1f),
                "IsDiscMode cleanly separates point sun (<= 0) from disc mode (> 0)");

            // Point-sun mode (disc == false) matches dev.56's exact reuse predicate on every row.
            int rows = 0;
            foreach (bool valid in new[] { true, false })
            foreach (bool cached in new[] { true, false })
            foreach (bool low in new[] { true, false })
            foreach (float dot in new[] { 1f, thr, thr - 1e-5f, 0.5f })
            foreach (bool cam in new[] { true, false })
            foreach (bool dirty in new[] { true, false })
            {
                bool old = valid && cached == low && !(dot < thr) && !cam && !dirty;
                bool now = HorizonSunDiscMath.CanReuseHorizonBake(valid, cached, low, false, false, dot, cam, dirty);
                rows++;
                if (old != now) c.True(false, $"point-sun reuse row valid {valid} cached {cached} low {low} dot {dot} cam {cam} dirty {dirty} differs from dev.56");
            }
            c.True(rows == 128, "point-sun mode matches dev.56's reuse predicate on all " + rows + " truth-table rows");
        }

        // 2. Flat ground, meadow steps, sun-facing hillside, plateau rim, and unknown h0 == 0 cells: strictly 0.0000 shadow.
        {
            Func<float, float> flat = _ => 100f;
            var (far, full) = BakeDiscBlockers(flat, 100f, false);
            var (farQ, fullQ) = BakeDiscBlockers(flat, 100f, true);
            // 1-block meadow step (bilinear blend of h=100 and h=101 cells at receiver y=100).
            var (far101, full101) = BakeDiscBlockers(_ => 101f, 101f, true);
            Vector4 meadowFull = 0.5f * (fullQ + full101), meadowFar = 0.5f * (farQ + far101);
            // Sun-facing 26.5 deg hillside (h0=100, downhill h(t) = max(20, 100 - 0.5*t), receiver on lower edge y=96).
            var (hillFar, hillFull) = BakeDiscBlockers(t => MathF.Max(20f, 100f - 0.5f * t), 100f, true);
            float worstFull = 0f, worstFar = 0f, worstMeadow = 0f, worstHill = 0f, worstUnknown = 0f;
            foreach (float r in new[] { 0.5f, 2.5f, 3.5f })
                for (float aDeg = -4f; aDeg <= 60f + 1e-4f; aDeg += 0.5f)
                {
                    float aRad = MathF.Asin(MathF.Sin(aDeg * D2R)), rRad = r * D2R;
                    worstFull = MathF.Max(worstFull, HorizonSunDiscMath.EvaluateHorizonDiscShadow(full, 100f, 0.5f, 3f, aRad, rRad));
                    worstFar = MathF.Max(worstFar, HorizonSunDiscMath.EvaluateHorizonDiscShadow(far, 100f, 1f, 4f, aRad, rRad));
                    worstFull = MathF.Max(worstFull, HorizonSunDiscMath.EvaluateHorizonDiscShadow(fullQ, 100f, 0.5f, 3f, aRad, rRad));
                    worstFar = MathF.Max(worstFar, HorizonSunDiscMath.EvaluateHorizonDiscShadow(farQ, 100f, 1f, 4f, aRad, rRad));
                    worstMeadow = MathF.Max(worstMeadow, HorizonSunDiscMath.EvaluateHorizonDiscShadow(meadowFull, 100f, 0.5f, 3f, aRad, rRad));
                    worstMeadow = MathF.Max(worstMeadow, HorizonSunDiscMath.EvaluateHorizonDiscShadow(meadowFar, 100f, 1f, 4f, aRad, rRad));
                    worstHill = MathF.Max(worstHill, HorizonSunDiscMath.EvaluateHorizonDiscShadow(hillFull, 96f, 0.5f, 3f, aRad, rRad));
                    worstHill = MathF.Max(worstHill, HorizonSunDiscMath.EvaluateHorizonDiscShadow(hillFar, 96f, 1f, 4f, aRad, rRad));
                    worstUnknown = MathF.Max(worstUnknown, HorizonSunDiscMath.EvaluateHorizonDiscShadow(Vector4.Zero, 100f, 0.5f, 3f, aRad, rRad));
                }
            Console.WriteLine($"[sundisc] flat/meadow/hillside worst shadow: full {worstFull:0.0000}, far {worstFar:0.0000}, meadow {worstMeadow:0.0000}, hillside {worstHill:0.0000}, unknown {worstUnknown:0.0000}");
            c.True(worstFull == 0f && worstFar == 0f, "flat ground is strictly 0.0000 shadowed on both layers (unquantized and RGBA16)");
            c.True(worstMeadow == 0f, "bilinear 1-block meadow step never self-shadows");
            c.True(worstHill == 0f, "sun-facing 26.5 deg hillside never self-shadows");
            c.True(worstUnknown == 0f, "unknown cell (h0 == 0) never fabricates shadow");

            float worstCoarse = 0f;
            foreach (float r in new[] { 0.5f, 2.5f, 3.5f })
                for (float aDeg = -4f; aDeg <= 60f; aDeg += 0.5f)
                    foreach (float along in new[] { 12f, 17.4f, 53.05f, 234.49f, 714.88f })
                        worstCoarse = MathF.Max(worstCoarse,
                            HorizonSunDiscMath.CoarseDiscShadow(100f, 101.5f, along, MathF.Asin(MathF.Sin(aDeg * D2R)), r * D2R));
            c.True(worstCoarse == 0f, $"flat land is never shadowed by the coarse fallback (worst {worstCoarse:0.0000})");
        }

        // 3. Distant ridge, two-ridge kink, sub-cell slope (Sol P1), fog crests (Sol P2), and bilinear monotonicity.
        {
            const float H0 = 110f;
            float rDeg = 2.5f, rRad = rDeg * D2R;

            // (a) 1 deg at 1000m and 1.5 deg at 1504m match analytic square-sun lit fraction within 0.05 deg of sun angle.
            foreach ((string name, float d, float elevDeg) in new[] { ("1 deg @ 1000m", 1000f, 1.0f), ("1.5 deg @ 1504m", 1504f, 1.5f) })
            {
                Func<float, float> ridge = Ridges(H0, (d, elevDeg));
                var (farQ, fullQ) = BakeDiscBlockers(ridge, H0, true);
                float maxAngleErrDeg = 0f, maxShadowErr = 0f;
                for (float aDeg = -2.5f; aDeg <= 6f + 1e-4f; aDeg += 0.1f)
                {
                    float aRad = aDeg * D2R;
                    float exactFar = 0.5f * (
                        HorizonSunDiscMath.DiscShadowFromAngle(ExactBlockerRad(ridge, H0 + 2f, true), aRad, rRad)
                        + HorizonSunDiscMath.DiscShadowFromAngle(ExactBlockerRad(ridge, H0 + 4f, true), aRad, rRad));
                    float bakedFar = HorizonSunDiscMath.EvaluateHorizonDiscShadow(farQ, H0, 1f, 4f, aRad, rRad);
                    maxShadowErr = MathF.Max(maxShadowErr, MathF.Abs(bakedFar - exactFar));
                    float exactFull = 0.5f * (
                        HorizonSunDiscMath.DiscShadowFromAngle(ExactBlockerRad(ridge, H0 + 1.25f, false), aRad, rRad)
                        + HorizonSunDiscMath.DiscShadowFromAngle(ExactBlockerRad(ridge, H0 + 2.75f, false), aRad, rRad));
                    float bakedFull = HorizonSunDiscMath.EvaluateHorizonDiscShadow(fullQ, H0, 0.5f, 3f, aRad, rRad);
                    maxShadowErr = MathF.Max(maxShadowErr, MathF.Abs(bakedFull - exactFull));
                }
                foreach (float dy in new[] { 2f, 4f, 10f })
                {
                    float est = HorizonSunDiscMath.BlockerAngleFromTexel(farQ, H0 + dy) * R2D;
                    float tru = ExactBlockerRad(ridge, H0 + dy, true) * R2D;
                    maxAngleErrDeg = MathF.Max(maxAngleErrDeg, MathF.Abs(est - tru));
                }
                Console.WriteLine($"[sundisc] distant ridge ({name}): max blocker angle error {maxAngleErrDeg:0.0000} deg, max shadow error {maxShadowErr:0.0000}");
                c.True(maxAngleErrDeg < 0.05f, $"distant ridge {name} blocker angle stays within 0.05 deg ({maxAngleErrDeg:0.0000} deg)");
                c.True(maxShadowErr < 0.01f, $"distant ridge {name} matches analytic square-sun lit fraction ({maxShadowErr:0.0000})");
            }

            // (b) Two-ridge kink: 3m near bump at 48m + 1 deg far ridge at 1000m (pair 1 holds near, pair 2 holds far).
            {
                Func<float, float> kink = t => t == 48f ? H0 + 3f : (t == 1000f ? H0 + 1000f * MathF.Tan(1f * D2R) : H0);
                var (farQ, fullQ) = BakeDiscBlockers(kink, H0, true);
                foreach (float dy in new[] { 1.25f, 2f, 4f, 10f, 20f })
                {
                    float errFull = MathF.Abs(HorizonSunDiscMath.BlockerAngleFromTexel(fullQ, H0 + dy) - ExactBlockerRad(kink, H0 + dy, false)) * R2D;
                    float errFar = MathF.Abs(HorizonSunDiscMath.BlockerAngleFromTexel(farQ, H0 + dy) - ExactBlockerRad(kink, H0 + dy, true)) * R2D;
                    c.True(errFull < 0.05f && errFar < 0.05f,
                        $"two-ridge kink matches exact upper envelope at dy=+{dy} (full err {errFull:0.0000}, far err {errFar:0.0000} deg)");
                }
            }

            // (c) Sol P1 sub-cell slope cases: receiver below cell peak h0=100 facing a ridge at the same height 100.
            {
                // 80m case: valley floor 90, ridge 100 at 80m, receiver y=90, sun 1 deg -> full shadow 1.0 on both layers.
                Func<float, float> valley80 = t => t == 80f ? 100f : 90f;
                var (far80, full80) = BakeDiscBlockers(valley80, 100f, true);
                float sFar80 = HorizonSunDiscMath.EvaluateHorizonDiscShadow(far80, 90f, 1f, 4f, 1f * D2R, rRad);
                float sFull80 = HorizonSunDiscMath.EvaluateHorizonDiscShadow(full80, 90f, 0.5f, 3f, 1f * D2R, rRad);
                c.True(sFar80 > 0.99f && sFull80 > 0.99f,
                    $"Sol P1 (80m): sub-cell receiver y=90 under h0=100 keeps full ridge shadow (far {sFar80:0.000}, full {sFull80:0.000})");

                // 600m case beyond 480m 3D map: valley floor 70, ridge 100 at 600m, receiver y=70, sun 1 deg -> analytic ~0.763.
                Func<float, float> valley600 = t => t == 600f ? 100f : 70f;
                var (_, full600) = BakeDiscBlockers(valley600, 100f, true);
                float got600 = HorizonSunDiscMath.EvaluateHorizonDiscShadow(full600, 70f, 0.5f, 3f, 1f * D2R, rRad);
                float want600 = 0.5f * (
                    HorizonSunDiscMath.DiscShadowFromAngle(MathF.Atan((100f - 71.25f) / 600f), 1f * D2R, rRad)
                    + HorizonSunDiscMath.DiscShadowFromAngle(MathF.Atan((100f - 72.75f) / 600f), 1f * D2R, rRad));
                Console.WriteLine($"[sundisc] Sol P1 (600m sub-cell y=70, h0=100): got {got600:0.000} vs analytic {want600:0.000}");
                c.True(MathF.Abs(got600 - want600) < 5e-3f,
                    $"Sol P1 (600m): sub-cell receiver y=70 matches analytic square-sun shadow ({got600:0.000} vs {want600:0.000})");

                // Sol mixed-ridge P1: y=90, h0=100, H=100@80m PLUS distant H=112@2000m (dedup spare slot keeps H=100@80m).
                Func<float, float> mixed80 = t => t == 80f ? 100f : (t == 2000f ? 112f : 90f);
                var (farMix80, fullMix80) = BakeDiscBlockers(mixed80, 100f, true);
                float sMixFar = HorizonSunDiscMath.EvaluateHorizonDiscShadow(farMix80, 90f, 1f, 4f, 1f * D2R, rRad);
                float sMixFull = HorizonSunDiscMath.EvaluateHorizonDiscShadow(fullMix80, 90f, 0.5f, 3f, 1f * D2R, rRad);
                float sMixFog = HorizonSunDiscMath.EvaluateHorizonDiscShadow(fullMix80, 115f, 0.5f, 3f, 1f * D2R, rRad);
                c.True(sMixFar > 0.99f && sMixFull > 0.99f && sMixFog == 0f,
                    $"Sol mixed-ridge (80m + 2000m): y=90 keeps 1.000 shadow (far {sMixFar:0.000}, full {sMixFull:0.000}) and fog y=115 clears ({sMixFog:0.000})");

                // Sol mixed-ridge 600m: y=70, h0=100, H=100@600m PLUS distant H=120@2000m.
                Func<float, float> mixed600 = t => t == 600f ? 100f : (t == 2000f ? 120f : 70f);
                var (_, fullMix600) = BakeDiscBlockers(mixed600, 100f, true);
                float gotMix600 = HorizonSunDiscMath.EvaluateHorizonDiscShadow(fullMix600, 70f, 0.5f, 3f, 1f * D2R, rRad);
                c.True(MathF.Abs(gotMix600 - want600) < 5e-3f,
                    $"Sol mixed-ridge (600m + 2000m): y=70 keeps analytic shadow ({gotMix600:0.000} vs {want600:0.000})");
            }

            // (d) Sol P2 fog crests at EVERY height (both mid-range +20m and tall +80m): clear cleanly to 0 above crest.
            {
                // Mid-range crest: h0=100, crest=120 at 80m, fog receiver at y=122, sun 1 deg -> strictly 0.0000.
                Func<float, float> midCrest = t => t == 80f ? 120f : 100f;
                var (_, fullMid) = BakeDiscBlockers(midCrest, 100f, true);
                float shd122 = HorizonSunDiscMath.EvaluateHorizonDiscShadow(fullMid, 122f, 0.5f, 3f, 1f * D2R, rRad);
                c.True(shd122 == 0f, $"Sol P2 (+20m crest at 80m): fog at y=122 clears cleanly to 0 (got {shd122:0.0000})");

                // Tall crest: h0=100, crest=180 at 80m, fog receiver at y=180, sun 1 deg -> strictly 0.0000.
                Func<float, float> tallCrest = t => t == 80f ? 180f : 100f;
                var (_, fullTall) = BakeDiscBlockers(tallCrest, 100f, true);
                float shd180 = HorizonSunDiscMath.EvaluateHorizonDiscShadow(fullTall, 180f, 0.5f, 3f, 1f * D2R, rRad);
                c.True(shd180 == 0f, $"Sol P2 (+80m crest at 80m): fog at y=180 clears cleanly to 0 (got {shd180:0.0000})");
            }

            // (e) Bilinear cell-edge monotonicity + generation-skew immunity: blending any two valid (H, d) texels
            //     stays a convex combination of their corner slopes (monotonic, never overshoots) and needs no h0 lookup.
            {
                var (farMtn, _) = BakeDiscBlockers(Ridges(100f, (1000f, 3.0f)), 100f, true);
                var (farFlat, _) = BakeDiscBlockers(_ => 100f, 100f, true);
                float sMtn = HorizonSunDiscMath.BlockerAngleFromTexel(farMtn, 102f);
                float sFlat = HorizonSunDiscMath.BlockerAngleFromTexel(farFlat, 102f);
                float prev = sMtn;
                bool mono = true;
                for (int i = 1; i <= 20; i++)
                {
                    float w = i / 20f;
                    Vector4 blend = Vector4.Lerp(farMtn, farFlat, w);
                    float ang = HorizonSunDiscMath.BlockerAngleFromTexel(blend, 102f);
                    if (ang > prev + 1e-6f || ang < sFlat - 1e-6f) mono = false;
                    prev = ang;
                }
                c.True(mono && sFlat == 0f && sMtn > 2.5f * D2R,
                    "bilinear blend of two (H, d) texels is strictly monotonic with zero overshoot");

                // Zero rebake on elevation or slider moves means smooth sunrise progression with zero generation skew.
                float sBefore = HorizonSunDiscMath.EvaluateHorizonDiscShadow(farMtn, 100f, 1f, 4f, 2.99f * D2R, rRad);
                float sAfter = HorizonSunDiscMath.EvaluateHorizonDiscShadow(farMtn, 100f, 1f, 4f, 3.00f * D2R, rRad);
                c.True(MathF.Abs(sAfter - sBefore) < 0.005f, "no elevation rebakes exist in disc mode, so sunrise progression is strictly smooth");
            }
        }

        // 4. r = 0 parity with dev.56 (point-sun bake and evaluation).
        {
            Func<float, float> h = NoisyTerrain();
            int n = 0;
            foreach (float rise in new[] { 0f, 0.0087f, 0.0175f, 0.05f, 0.0875f, 0.2f, 0.5f, 1f })
            {
                var (far, full) = BakePointCeilings(h, rise, false);
                // Independent dev.56 reference loop.
                float oldFar = 0f, oldFull = 0f;
                foreach (float t in BakeTs)
                {
                    if (rise * t > 384f) break;
                    float hv = h(t);
                    oldFull = MathF.Max(oldFull, hv - rise * t);
                    if (t >= 48f && rise * (t + 4f) <= 384f) oldFar = MathF.Max(oldFar, hv - rise * (t + 4f));
                }
                oldFull = MathF.Max(oldFull, oldFar);
                c.True(MathF.Abs(far.X * 4096f - oldFar) < 1e-3f && MathF.Abs(full.X * 4096f - oldFull) < 1e-3f,
                    $"radius 0 bake matches dev.56 at rise {rise}");
                n++;
            }
            int evals = 0;
            foreach (float cc in new[] { 0f, 50f, 100.2f, 733.5f })
            foreach (float y in new[] { 0f, 49f, 99.7f, 100.4f, 733f, 900f })
            foreach ((float bias, float ramp) in new[] { (0.5f, 3f), (1f, 4f) })
            {
                float expect = Math.Clamp((cc - (y + bias)) / ramp, 0f, 1f);
                float got = HorizonSunDiscMath.EvaluateHorizonDiscShadow(new Vector4(cc / 4096f, 0f, 0f, 0f), y, bias, ramp, 0.3f, 0f);
                evals++;
                if (MathF.Abs(expect - got) > 1e-4f) c.True(false, $"radius 0 evaluate at c {cc} y {y} differs from dev.56: {got} vs {expect}");
            }
            c.True(n == 8 && evals == 48, "radius 0 evaluation is exactly dev.56's clamp ramp");
        }

        // 5. Square-sun profile vs brute-force strip integral + continuity + r -> 0+ limit.
        {
            double worst = 0;
            foreach (float r in new[] { 0.5f, 1f, 2.5f, 3.5f })
            foreach (float a in new[] { -2.4f, -1.5f, -0.5f, 0f, 0.7f, 1.5f, 2.5f, 3.5f, 5f, 10f, 30f })
            foreach (float th in new[] { -1f, 0f, 0.3f, 0.8f, 1.5f, 2.5f, 4f, 7f, 12f, 40f, 85f })
            {
                float got = ShadowAt(MathF.Tan(th * D2R), a, r);
                double want = BruteSquareShadow(a, r, th);
                if (HorizonSunDiscMath.DiscAreaAbove(-a * D2R / (r * D2R)) <= HorizonSunDiscMath.FlatAreaEpsilon) continue;
                worst = Math.Max(worst, Math.Abs(got - want));
            }
            Console.WriteLine($"[sundisc] square sun vs brute-force strip integral (4000 strips): max abs error {worst:0.000000}");
            c.True(worst < 2e-3, $"the level square-sun shadow matches a brute-force strip integral (max error {worst:0.000000})");

            // Continuity & monotonicity across the horizon.
            foreach (float r in new[] { 0.5f, 2.5f, 3.5f })
            {
                float rise = MathF.Tan(1f * D2R);
                float prev = float.NaN, worstJump = 0f, jumpAt = 0f;
                bool nan = false, range = true, mono = true;
                for (float aDeg = -r - 0.5f; aDeg <= 4f + 1e-4f; aDeg += 0.01f)
                {
                    float v = ShadowAt(rise, aDeg, r);
                    if (!float.IsFinite(v)) nan = true;
                    if (v < 0f || v > 1f) range = false;
                    if (!float.IsNaN(prev))
                    {
                        if (v > prev + 1e-6f) mono = false;
                        if (MathF.Abs(v - prev) > worstJump) { worstJump = MathF.Abs(v - prev); jumpAt = aDeg; }
                    }
                    prev = v;
                }
                c.True(!nan && range && mono && worstJump <= 0.05f,
                    $"square-sun shadow is finite, within 0..1, monotonic and smooth across the horizon (r {r}, worst {worstJump:0.0000} at {jumpAt:0.00})");
            }

            // Key numerical fixtures for r = 2.5 deg, ridge = 2.0 deg:
            //   alpha = -0.5 deg -> top edge touches ridge -> shadow = 1.0
            //   alpha =  0.0 deg -> top 0.5 deg above ridge out of 2.5 deg above horizon -> shadow = (0.5 - 0.1)/0.5 = 0.80
            //   alpha =  2.0 deg -> center at ridge -> aFlat = 0.90, aRidge = 0.50 -> shadow = 4/9 = 0.4444
            //   alpha =  4.5 deg -> bottom edge clears ridge -> shadow = 0.0
            float rise2 = MathF.Tan(2f * D2R);
            c.True(MathF.Abs(ShadowAt(rise2, -0.5f, 2.5f) - 1f) < 1e-4f, "alpha -0.5 deg: square top touches 2 deg ridge (shadow 1.0)");
            c.True(MathF.Abs(ShadowAt(rise2, 0f, 2.5f) - 0.8f) < 1e-3f, "alpha 0 deg: top 0.5 deg peeks over 2 deg ridge (20% lit, shadow 0.80)");
            c.True(MathF.Abs(ShadowAt(rise2, 2f, 2.5f) - (4f / 9f)) < 1e-3f, "alpha 2 deg: square center crosses 2 deg ridge (shadow 4/9)");
            c.True(ShadowAt(rise2, 4.5f, 2.5f) < 1e-4f && ShadowAt(rise2, 6f, 2.5f) == 0f, "alpha 4.5 deg: square bottom clears 2 deg ridge (shadow 0)");

            // r -> 0+ limit keeps dev.56's ramp within 0.25 and exact support.
            const float TinyR = 1e-4f;
            float alphaRad = 1.5f * D2R;
            Func<float, float> single = t => t == 504f ? 100f + 504f * MathF.Tan(1.5f * D2R) + 4f : 100f;
            var (_, fullTiny) = BakeDiscBlockers(single, 100f, false);
            float cSun = 100f + 4f;
            float worstDev = 0f;
            for (float y = cSun - 6f; y <= cSun + 6f; y += 0.1f)
            {
                float disc = HorizonSunDiscMath.EvaluateHorizonDiscShadow(fullTiny, y, 0.5f, 3f, alphaRad, TinyR);
                float point = Math.Clamp((cSun - (y + 0.5f)) / 3f, 0f, 1f);
                worstDev = MathF.Max(worstDev, MathF.Abs(disc - point));
            }
            c.True(worstDev <= 0.25f + 2e-2f, $"shrinking the square to a point matches dev.56's ramp within ~0.25 (worst {worstDev:0.0000})");
        }

        // 6. GLSL helper parity, once-only definitions and uses.
        {
            string frag = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes", "lodfragmentinputs.fsh"));
            string finish = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes", "lodsurfacefinish.fsh"));
            string fog = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaders", "lodsilhouettefogvolume.fsh"));
            string bake = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaders", "lodhorizonshadow.fsh"));
            string helpers = ExtractSunDiscHelperBlock(VanillaShadowShaderPatcher.SunDiscGlslHelpers);
            c.True(helpers.Length > 500, "the patcher's helper constant holds the six sun-disc functions");
            c.True(ExtractSunDiscHelperBlock(frag) == helpers, "lodfragmentinputs.fsh carries the patcher's sun-disc helpers verbatim");
            c.True(ExtractSunDiscHelperBlock(fog) == helpers, "lodsilhouettefogvolume.fsh carries the patcher's sun-disc helpers verbatim");
            SunDiscHelpersOnce(c, VanillaShadowShaderPatcher.SunDiscGlslHelpers, "the patcher's helper constant");
            SunDiscHelpersOnce(c, frag, "lodfragmentinputs.fsh");
            SunDiscHelpersOnce(c, fog, "lodsilhouettefogvolume.fsh");
            c.True(finish.Contains("vhSampleHorizonShadow(", StringComparison.Ordinal) && fog.Contains("vhSampleHorizonShadow(", StringComparison.Ordinal),
                "cached terrain's finish and the seam fog both sample the horizon map through vhSampleHorizonShadow");
            c.True(Regex.IsMatch(fog, @"textureLod\(vhHorizonShadowMap,\s*vec3\([^;]*,\s*1\.0\),\s*0\.0\)")
                    && !Regex.IsMatch(fog, @"vhHorizonShadowMap,\s*vec3\([^;]*vhShadowSpan,\s*0\.0\)"),
                "the seam fog reads layer 1 (full set) only");
            c.True(finish.Contains("vec3(vhHorizonUv, 0.0)", StringComparison.Ordinal) && finish.Contains("vec3(vhHorizonUv, 1.0)", StringComparison.Ordinal),
                "cached terrain reads both layers");

            ScannerHidesHorizonArray(c, frag, "lodfragmentinputs.fsh", true);
            ScannerHidesHorizonArray(c, fog, "lodsilhouettefogvolume.fsh", true);
            ScannerHidesHorizonArray(c, bake, "lodhorizonshadow.fsh", false);
            foreach (string text in new[] { frag, fog, VanillaShadowShaderPatcher.SunDiscGlslHelpers })
                c.True(!text.Contains("uniform sampler2DArray", StringComparison.Ordinal),
                    "no declaration hands the scanner a bare sampler2DArray");
            c.True(frag.Contains("uniform /*by location*/ sampler2DArray vhHorizonShadowMap;", StringComparison.Ordinal)
                    && fog.Contains("uniform /*by location*/ sampler2DArray vhHorizonShadowMap;", StringComparison.Ordinal),
                "cached terrain and the fog hide the array sampler from the scanner and set its unit by location");
            c.True(bake.Contains("float baseY = h0 + 2.0;", StringComparison.Ordinal)
                    && MathF.Abs(HorizonSunDiscMath.GroundOffsetBlocks - (1f + 0.25f * 4f)) < 1e-6f
                    && MathF.Abs(HorizonSunDiscMath.GroundOffsetBlocks - (0.5f + 0.5f * 3f)) < 1e-6f,
                "baked baseY offset (2.0) matches far lower quarter-point (1 + 0.25*4) and full ramp midpoint (0.5 + 0.5*3)");
            c.True(!bake.Contains("sampler2DArray", StringComparison.OrdinalIgnoreCase) || bake.Contains("/*by location*/", StringComparison.Ordinal),
                "the bake pass declares no array sampler (it only writes the layers)");
        }

        // 7. CloudLook dial (default 2.5, max 3.5) and session override precedence.
        {
            c.Eq(2.5f, CloudLook.Default.SunDiscSoftnessDeg, "sun-disc softness defaults to 2.5 deg (bright sun square half-height)");
            c.Eq(3.5f, (CloudLook.Default with { SunDiscSoftnessDeg = 5f }).Normalize().SunDiscSoftnessDeg, "sun-disc softness clamps 5 to 3.5");
            c.Eq(3.0f, (CloudLook.Default with { SunDiscSoftnessDeg = 3f }).Normalize().SunDiscSoftnessDeg, "sun-disc softness preserves 3.0 inside 0..3.5");
            c.Eq(2.2f, (CloudLook.Default with { SunDiscSoftnessDeg = 2.2f }).Normalize().SunDiscSoftnessDeg, "explicitly saved 2.2 is preserved");
            c.Eq(0f, (CloudLook.Default with { SunDiscSoftnessDeg = -1f }).Normalize().SunDiscSoftnessDeg, "sun-disc softness clamps -1 to 0");
            c.Eq(0f, HorizonSunDiscMath.NormalizeRadiusDeg(1e-45f), "sub-threshold positive radius snaps to 0 so bake and decoder never disagree");
            c.True(!HorizonSunDiscMath.IsDiscMode(1e-45f) && HorizonSunDiscMath.IsDiscMode(HorizonSunDiscMath.MinPositiveRadiusDeg),
                "IsDiscMode threshold matches NormalizeRadiusDeg");
            c.Eq(0f, HorizonSunDiscMath.UniformRadiusDeg(true, false, 2.5f, 2.5f),
                "published point-sun bake forces uniform radius 0 even if live radius is positive");
            c.Eq(2.5f, HorizonSunDiscMath.UniformRadiusDeg(true, true, 0f, 2.5f),
                "published disc bake keeps a positive uniform radius across a transient 0-radius frame until rebake");
            c.Eq(0f, HorizonSunDiscMath.UniformRadiusDeg(false, true, 0f, 2.5f),
                "unready horizon map passes live 0 radius directly to coarse fallback");
            c.Eq(2.5f, (CloudLook.Default with { SunDiscSoftnessDeg = float.NaN }).Normalize().SunDiscSoftnessDeg, "a non-finite sun-disc softness resets to 2.5");
            c.Eq(2.5f, (CloudLook.Default with { SunDiscSoftnessDeg = 0.7f }).WithShadowDefaults().SunDiscSoftnessDeg, "the shadow defaults reset sun-disc softness to 2.5");
            c.Eq(0f, HorizonSunDiscMath.EffectiveRadiusDeg(0f, 1.5f), "an off override means a point sun");
            c.Eq(2.5f, HorizonSunDiscMath.EffectiveRadiusDeg(HorizonSunDiscMath.SessionOnOverride(0f), 0f), "on with a saved 0 uses the default 2.5");
            c.True(HorizonSunDiscMath.SessionOnOverride(1.5f) is null
                    && HorizonSunDiscMath.EffectiveRadiusDeg(HorizonSunDiscMath.SessionOnOverride(1.5f), 1.5f) == 1.5f,
                "on with a saved 1.5 clears the override and keeps 1.5");
            c.Eq(1.5f, HorizonSunDiscMath.EffectiveRadiusDeg(null, 1.5f), "no override uses the saved radius");
            c.Eq(3.5f, HorizonSunDiscMath.EffectiveRadiusDeg(9f, 0f), "an override is clamped to 3.5");

            var offSession = new HorizonSunDiscMath.SunDiscEditorSession(0f);
            c.Eq(0f, HorizonSunDiscMath.EffectiveRadiusDeg(offSession.PreviewOverride(), 2.5f), "before slider move, off override stays active");
            offSession.MarkEdited();
            c.Eq(1.0f, HorizonSunDiscMath.EffectiveRadiusDeg(offSession.PreviewOverride(), 1.0f), "explicit slider edit to 1.0 previews 1.0 over off override");
            c.Eq(0f, HorizonSunDiscMath.EffectiveRadiusDeg(offSession.CancelOverride(), 2.5f), "Cancel restores the previous off override");
            c.True(offSession.SaveOverride() is null && HorizonSunDiscMath.EffectiveRadiusDeg(offSession.SaveOverride(), 1.0f) == 1.0f,
                "Save clears the off override and activates the saved 1.0 radius");

            var onSession = new HorizonSunDiscMath.SunDiscEditorSession(HorizonSunDiscMath.SessionOnOverride(0f));
            c.Eq(2.5f, HorizonSunDiscMath.EffectiveRadiusDeg(onSession.PreviewOverride(), 0f), "before slider move, on override keeps 2.5");
            onSession.MarkEdited();
            c.Eq(1.5f, HorizonSunDiscMath.EffectiveRadiusDeg(onSession.PreviewOverride(), 1.5f), "explicit slider edit to 1.5 previews 1.5 over on override");
            c.Eq(0f, HorizonSunDiscMath.EffectiveRadiusDeg(onSession.PreviewOverride(), 0f), "explicit slider edit to 0 previews 0 over on override");
            c.Eq(2.5f, HorizonSunDiscMath.EffectiveRadiusDeg(onSession.CancelOverride(), 0f), "Cancel restores the previous on override");
            c.True(onSession.SaveOverride() is null && HorizonSunDiscMath.EffectiveRadiusDeg(onSession.SaveOverride(), 1.5f) == 1.5f,
                "Save clears the on override and activates the saved 1.5 radius");

            var untouched = new HorizonSunDiscMath.SunDiscEditorSession(0f);
            c.Eq(0f, HorizonSunDiscMath.EffectiveRadiusDeg(untouched.SaveOverride(), 2.5f),
                "saving without touching the sun-disc slider preserves an active chat override");
        }

        // 8. Shadow command nest (.dlshadows migration from .dlclouds) and 0-3.5 range consistency.
        {
            string modSys = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "VintageHorizonsModSystem.cs"));
            string diag = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "VintageHorizonsModSystem.Diagnostics.cs"));
            string dialog = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Gui", "VintageHorizonsConfigDialog.cs"));
            c.True(modSys.Contains("Create(\"dlshadows\")", StringComparison.Ordinal),
                "VintageHorizonsModSystem registers the .dlshadows root command");
            c.True(modSys.Contains("shadow commands moved to .dlshadows", StringComparison.Ordinal),
                ".dlclouds points moved shadow subcommands to .dlshadows");
            c.True(modSys.Contains("0-3.5", StringComparison.Ordinal) && dialog.Contains("350, look => look.SunDiscSoftnessDeg", StringComparison.Ordinal),
                "GUI slider and .dlshadows sundisc command agree on the 0..3.5 deg range");
            c.True(diag.Contains("\".dlshadows vanilla\"", StringComparison.Ordinal)
                    && diag.Contains("\".dlshadows lowsun\"", StringComparison.Ordinal)
                    && diag.Contains("\".dlshadows sundisc\"", StringComparison.Ordinal)
                    && diag.Contains("\".dlshadows split\"", StringComparison.Ordinal),
                "diagnostics log shadow toggles under .dlshadows");
            c.True(dialog.Contains("(.dlshadows clouds)", StringComparison.Ordinal)
                    && dialog.Contains("(.dlshadows lowsun)", StringComparison.Ordinal)
                    && dialog.Contains("(.dlshadows sundisc)", StringComparison.Ordinal)
                    && !dialog.Contains("(.dlclouds lowsun)", StringComparison.Ordinal)
                    && !dialog.Contains("(.dlclouds sundisc)", StringComparison.Ordinal)
                    && !dialog.Contains("(.dlclouds shadows)", StringComparison.Ordinal),
                "Developer > Shadows tooltips point to .dlshadows");
        }
    }

    static void HorizonSunLock(Check c)
    {
        static Vector3 Sun(float azimuthDeg, float elevationDeg)
        {
            float yaw = azimuthDeg * D2R, elevation = elevationDeg * D2R;
            return new Vector3(MathF.Cos(yaw) * MathF.Cos(elevation), MathF.Sin(elevation),
                MathF.Sin(yaw) * MathF.Cos(elevation));
        }

        foreach (bool disc in new[] { true, false })
        {
            string mode = disc ? "disc azimuth" : "point direction";
            Vector3 baked = Sun(31f, disc ? 0f : 2f);
            Vector3 live = Sun(31.06f, disc ? 0f : 2.06f);
            Vector3 stepped = Sun(31.6f, disc ? 0f : 2.06f);
            float dot = Vector3.Dot(live, baked);
            c.True(dot >= LodShadowMapMath.SunDotThreshold, $"{mode} fixture is within the sun step");
            foreach (bool recenter in new[] { true, false })
            {
                c.False(HorizonSunDiscMath.CanReuseHorizonBake(true, true, true, disc, disc, dot, recenter, !recenter),
                    $"{mode} rebuild is due after {(recenter ? "camera recenter" : "height upload")}");
                c.Eq(baked, HorizonSunDiscMath.ChooseBuildSun(live, baked, true, true, true, disc, disc, dot),
                    $"{mode} rebuild retains the original baked key");
            }

            c.Eq(stepped, HorizonSunDiscMath.ChooseBuildSun(stepped, baked, true, true, true, disc, disc,
                Vector3.Dot(stepped, baked)), $"{mode} admits accumulated sun movement");
            c.Eq(live, HorizonSunDiscMath.ChooseBuildSun(live, baked, false, true, true, disc, disc, dot),
                $"{mode} reads live sun when invalidated");
            c.Eq(live, HorizonSunDiscMath.ChooseBuildSun(live, baked, true, false, true, disc, disc, dot),
                $"{mode} reads live sun when its low-sun source changes");
            c.Eq(live, HorizonSunDiscMath.ChooseBuildSun(live, baked, true, true, true, !disc, disc, dot),
                $"{mode} reads live sun when switching bake formats");
        }
    }
}
