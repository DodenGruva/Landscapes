using System.Numerics;
using System.Text.RegularExpressions;
using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Sun-disc penumbra (0.5.4-dev.57): baked knot slopes, bake reuse rules, a CPU emulation of
/// <c>lodhorizonshadow.fsh</c> compared with exact disc integrals, continuity, fixtures, GLSL copy parity and the
/// engine-scanner hiding of the array sampler. The GPU half is only read here.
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
        ["vhDiscAreaAbove", "vhDiscShadowFromRise", "vhDiscBlockerRise", "vhSampleHorizonShadow", "vhCoarseDiscShadow"];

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

    /// <summary>The scanner must see the sun-disc uniforms but neither the hidden array sampler nor a bogus "Array".</summary>
    static void ScannerHidesHorizonArray(Check c, string code, string what, bool expectDiscParams)
    {
        HashSet<string> seen = EngineScannerNames(code);
        c.True(!seen.Contains("Array") && !seen.Contains("vhHorizonShadowMap"),
            what + ": the engine's uniform scanner captures neither \"Array\" nor vhHorizonShadowMap");
        c.True(seen.Contains("vhHorizonSlopes"), what + ": the scanner captures vhHorizonSlopes");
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

    static float Q16(float ceiling) => MathF.Round(Math.Clamp(ceiling / 4096f, 0f, 1f) * 65535f) / 65535f * 4096f;

    static Vector4 V(float[] a, bool quantize) => quantize
        ? new Vector4(Q16(a[0]), Q16(a[1]), Q16(a[2]), Q16(a[3]))
        : new Vector4(a[0], a[1], a[2], a[3]);

    /// <summary>The bake pass on a 1D height profile h(t): far (t &gt;= 48, climb at t + 4) and full ceilings.</summary>
    static (Vector4 Far, Vector4 Full) BakeCeilings(Func<float, float> h, Vector4 s, bool quantize)
    {
        float[] sl = [s.X, s.Y, s.Z, s.W];
        float[] far = new float[4], full = new float[4];
        foreach (float t in BakeTs)
        {
            if (s.X * t > 384f) break;
            float hv = h(t);
            for (int k = 0; k < 4; k++)
            {
                float climb = sl[k] * t;
                if (climb <= 384f) full[k] = MathF.Max(full[k], hv - climb);
            }
            if (t >= 48f)
                for (int k = 0; k < 4; k++)
                {
                    float climb = sl[k] * (t + 4f);
                    if (climb <= 384f) far[k] = MathF.Max(far[k], hv - climb);
                }
        }
        for (int k = 1; k < 4; k++)
        {
            far[k] = MathF.Min(far[k], far[k - 1]);
            full[k] = MathF.Min(full[k], full[k - 1]);
        }
        for (int k = 0; k < 4; k++) full[k] = MathF.Max(full[k], far[k]);
        return (V(far, quantize), V(full, quantize));
    }

    /// <summary>dev.56's single-slope bake, written independently of the knot loop.</summary>
    static (float Far, float Full) Dev56Bake(Func<float, float> h, float rise)
    {
        float far = 0f, full = 0f;
        foreach (float t in BakeTs)
        {
            if (rise * t > 384f) break;
            float hv = h(t);
            full = MathF.Max(full, hv - rise * t);
            if (t >= 48f && rise * (t + 4f) <= 384f) far = MathF.Max(far, hv - rise * (t + 4f));
        }
        return (far, MathF.Max(full, far));
    }

    /// <summary>Exact blocker elevation (radians) over the same samples the bake takes.</summary>
    static float ExactBlockerRad(Func<float, float> h, float y)
    {
        float best = -MathF.PI / 2f;
        foreach (float t in BakeTs) best = MathF.Max(best, MathF.Atan2(h(t) - y, t));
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

    /// <summary>Brute-force strip integral of the disc blocked below elevation theta, relative to the part above 0.</summary>
    static double BruteShadow(double alphaDeg, double rDeg, double thetaDeg, int strips = 4000)
    {
        double flat = 0, blocked = 0;
        for (int i = 0; i < strips; i++)
        {
            double e = alphaDeg + rDeg * (-1.0 + (i + 0.5) * 2.0 / strips);
            double w = 2.0 * Math.Sqrt(Math.Max(0.0, rDeg * rDeg - (e - alphaDeg) * (e - alphaDeg)));
            if (e > 0) { flat += w; if (e < thetaDeg) blocked += w; }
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
        Vector4 pt = default;

        // 1. Baked slopes (overlapping fixed angular grid).
        float[] radii = [0f, 0.5f, 1f, 2.2f, 2.5f];
        int slopeCases = 0;
        for (float y = -0.06f; y <= 0.99f + 1e-5f; y += 0.01f)
            foreach (float r in radii)
            {
                slopeCases++;
                Vector4 s = HorizonSunDiscMath.ComputeBakedSlopes(y, r);
                float[] a = [s.X, s.Y, s.Z, s.W];
                bool ok = a.All(v => float.IsFinite(v) && v >= 0f) && a[0] < a[1] && a[1] < a[2] && a[2] < a[3];
                float[] th = a.Select(v => MathF.Atan(v) * R2D).ToArray();
                float step = HorizonSunDiscMath.KnotStepDeg(r);
                float maxAngle = HorizonSunDiscMath.MaxGridAngleDeg(step);
                float d1 = th[1] - th[0], d2 = th[2] - th[1], d3 = th[3] - th[2];
                bool even = MathF.Abs(d1 - step) < 1e-3f && MathF.Abs(d2 - step) < 1e-3f && MathF.Abs(d3 - step) < 1e-3f
                    && th[3] <= HorizonSunDiscMath.MaxBakeAngleDeg + 1e-3f;
                float alpha = HorizonSunDiscMath.ApparentSunAngleDeg(y);
                bool contained = r <= 0f || HorizonSunDiscMath.LiveBracketContained(s, y, r);
                bool covers = r <= 0f || (th[0] <= MathF.Max(0f, alpha - r) + 1e-3f && (th[3] >= MathF.Min(alpha + r, maxAngle) - 1e-3f));
                bool moves = true;
                if (r > 0f && alpha + r + 0.25f < maxAngle)
                {
                    float up = MathF.Sin((alpha + 0.25f) * D2R), down = MathF.Sin((alpha - 0.25f) * D2R);
                    moves = HorizonSunDiscMath.LiveBracketContained(s, up, r) && HorizonSunDiscMath.LiveBracketContained(s, down, r);
                }
                if (!(ok && even && contained && covers && moves))
                    c.True(false, $"baked slopes at sunY {y:0.00}, r {r}: finite/ascending {ok}, even {even}, contained {contained}, covers {covers}, hyst moves {moves}");
            }
        c.True(slopeCases > 500, $"baked slopes were checked over {slopeCases} (sun height, radius) cases: finite, non-negative, strictly ascending on fixed grid step, covering the disc with >= 0.25 deg hysteresis");
        {
            Vector4 s = HorizonSunDiscMath.ComputeBakedSlopes(MathF.Sin(-3f * D2R), 0.5f);
            c.True(s.X == 0f && s.X < s.Y && s.Y < s.Z && s.Z < s.W,
                "a sun 3 deg below the horizon with a 0.5 deg disc still bakes strictly ascending slopes starting at 0");
            Vector4 z = HorizonSunDiscMath.ComputeBakedSlopes(0.9999f, 2.2f);
            c.True(float.IsFinite(z.W) && z.X < z.Y && z.Y < z.Z && z.Z < z.W, "a near-zenith sun bakes finite ascending slopes");
            Vector4 zp = HorizonSunDiscMath.ComputeBakedSlopes(0.9999f, 0f);
            c.True(float.IsFinite(zp.W) && zp.X < zp.Y && zp.Z < zp.W, "a near-zenith point sun bakes finite ascending slopes");
        }

        // 2. Reuse and invalidation.
        {
            float y0 = MathF.Sin(10f * D2R);
            Vector4 s = HorizonSunDiscMath.ComputeBakedSlopes(y0, 2.2f);
            float thr = LodShadowMapMath.SunDotThreshold;
            bool Reuse(bool valid = true, bool cl = false, bool l = false, float cr = 2.2f, float r = 2.2f, float y = -9f,
                float dot = 1f, bool cam = false, bool dirty = false) =>
                HorizonSunDiscMath.CanReuseHorizonBake(valid, cl, l, cr, r, s, y == -9f ? y0 : y, dot, cam, dirty);
            bool Must(bool valid = true, bool cl = false, bool l = false, float cr = 2.2f, float r = 2.2f, float y = -9f) =>
                HorizonSunDiscMath.MustRebuildNow(valid, cl, l, cr, r, s, y == -9f ? y0 : y);
            c.True(Reuse(), "an unchanged disc bake is reused");
            c.False(Reuse(valid: false), "an invalid bake is not reused");
            c.False(Reuse(cl: true, l: false), "a bake-mode change is not reused");
            c.False(Reuse(cr: 2.2f, r: 0f), "disc to point sun is not reused");
            c.False(Reuse(cr: 0f, r: 2.2f), "point sun to disc is not reused");
            c.False(Reuse(cr: 2.2f, r: 1.0f), "a radius change is not reused");
            float th0 = MathF.Atan(s.X) * R2D, th3 = MathF.Atan(s.W) * R2D;
            float yAboveTop = MathF.Sin((th3 - 2.2f + 0.5f) * D2R);
            float yBelowBot = MathF.Sin((th0 + 2.2f - 0.5f) * D2R);
            c.False(Reuse(y: yAboveTop), "a live disc leaving the top of the knot range is not reused");
            c.False(Reuse(y: yBelowBot), "a live disc leaving the bottom of the knot range is not reused");
            c.False(Reuse(dot: thr - 1e-5f), "a sun moved past the dot threshold is not reused");
            c.True(Reuse(dot: thr), "a sun exactly at the dot threshold is reused");
            c.False(Reuse(cam: true), "a camera past its recentre distance is not reused");
            c.False(Reuse(dirty: true), "a due height upload is not reused");
            c.True(Must(valid: false) && Must(cl: true, l: false) && Must(cr: 2.2f, r: 0f) && Must(cr: 2.2f, r: 1f)
                    && Must(y: yAboveTop) && Must(y: yBelowBot),
                "invalid, mode, radius and bracket changes must rebuild now");
            c.True(!Must() && !HorizonSunDiscMath.MustRebuildNow(true, false, false, 2.2f, 2.2f, s, y0),
                "sun-dot, camera and height changes alone never force an immediate rebuild (they may be deferred)");

            // Radius 0 is exactly dev.56's predicate.
            int rows = 0;
            foreach (bool valid in new[] { true, false })
            foreach (bool cached in new[] { true, false })
            foreach (bool low in new[] { true, false })
            foreach (float dot in new[] { 1f, thr, thr - 1e-5f, 0.5f })
            foreach (bool cam in new[] { true, false })
            foreach (bool dirty in new[] { true, false })
            foreach (float y in new[] { -0.05f, 0.02f, 0.8f })
            {
                bool old = valid && cached == low && !(dot < thr) && !cam && !dirty;
                bool now = HorizonSunDiscMath.CanReuseHorizonBake(valid, cached, low, 0f, 0f, pt, y, dot, cam, dirty);
                rows++;
                if (old != now) c.True(false, $"radius 0 reuse row valid {valid} cached {cached} low {low} dot {dot} cam {cam} dirty {dirty} differs from dev.56");
            }
            c.True(rows == 384, "radius 0 matches dev.56's reuse predicate on all " + rows + " truth-table rows");
        }

        // 3. Flat ground: no self-shadow at any sun height (core inversion, then the shader's own bias and ramp).
        {
            Func<float, float> flat = _ => 100f;
            float worstCore = 0f, worstCoreQ = 0f, worstFull = 0f, worstFar = 0f, worstFullQ = 0f, worstFarQ = 0f;
            float lastFullAlpha = -99f;
            foreach (float r in new[] { 0.5f, 2.2f })
                for (float aDeg = -4f; aDeg <= 60f + 1e-4f; aDeg += 0.5f)
                {
                    float y = MathF.Sin(aDeg * D2R), aRad = MathF.Asin(y), rRad = r * D2R;
                    Vector4 s = HorizonSunDiscMath.ComputeBakedSlopes(y, r);
                    var (far, full) = BakeCeilings(flat, s, false);
                    var (farQ, fullQ) = BakeCeilings(flat, s, true);
                    worstCore = MathF.Max(worstCore, HorizonSunDiscMath.DiscShadowFromRise(HorizonSunDiscMath.BlockerRise(full, s, 100.5f), aRad, rRad));
                    worstCoreQ = MathF.Max(worstCoreQ, HorizonSunDiscMath.DiscShadowFromRise(HorizonSunDiscMath.BlockerRise(fullQ, s, 100.5f), aRad, rRad));
                    float f1 = HorizonSunDiscMath.EvaluateHorizonDiscShadow(full, s, 100f, 0.5f, 3f, aRad, rRad);
                    worstFull = MathF.Max(worstFull, f1);
                    if (f1 > 1e-6f) lastFullAlpha = MathF.Max(lastFullAlpha, aDeg);
                    worstFar = MathF.Max(worstFar, HorizonSunDiscMath.EvaluateHorizonDiscShadow(far, s, 100f, 1f, 4f, aRad, rRad));
                    worstFullQ = MathF.Max(worstFullQ, HorizonSunDiscMath.EvaluateHorizonDiscShadow(fullQ, s, 100f, 0.5f, 3f, aRad, rRad));
                    worstFarQ = MathF.Max(worstFarQ, HorizonSunDiscMath.EvaluateHorizonDiscShadow(farQ, s, 100f, 1f, 4f, aRad, rRad));
                }
            Console.WriteLine($"[sundisc] flat ground worst shadow, unquantized: core {worstCore:0.0000}, full channel (bias 0.5, ramp 3) {worstFull:0.0000} (up to alpha {lastFullAlpha:0.0} deg), far channel (bias 1, ramp 4) {worstFar:0.0000}");
            Console.WriteLine($"[sundisc] flat ground worst shadow, RGBA16-stored: core {worstCoreQ:0.0000}, full {worstFullQ:0.0000}, far {worstFarQ:0.0000}");
            c.True(worstCore == 0f, "flat ground at its own height is never shadowed by the knot inversion alone (unquantized)");
            c.True(worstCoreQ == 0f,
                $"flat ground is not shadowed by the knot inversion alone after RGBA16 storage (worst {worstCoreQ:0.0000})");
            c.True(worstFull < 1e-6f && worstFar < 1e-6f,
                $"flat ground is never shadowed through the shader's bias and ramp (worst full {worstFull:0.0000}, far {worstFar:0.0000})");
        }
            // Coarse fallback: the ray base is y + 1.5 and flat land is at y, so every step lies below the ray.
            float worstCoarse = 0f;
            foreach (float r in new[] { 0.5f, 2.2f })
                for (float aDeg = -4f; aDeg <= 60f; aDeg += 0.5f)
                    foreach (float along in new[] { 12f, 17.4f, 53.05f, 234.49f, 714.88f })
                        worstCoarse = MathF.Max(worstCoarse,
                            HorizonSunDiscMath.CoarseDiscShadow(100f, 101.5f, along, MathF.Asin(MathF.Sin(aDeg * D2R)), r * D2R));
            Console.WriteLine($"[sundisc] flat ground coarse-fallback worst shadow {worstCoarse:0.0000}");
            c.True(worstCoarse == 0f, $"flat land is never shadowed by the coarse fallback (worst {worstCoarse:0.0000})");

        // 4d. The r -> 0+ limit keeps dev.56's ramp, its support and its softness (to within a quarter).
        {
            const float RadiusRad = 1e-4f;
            float alphaDeg = 0.3f, alphaRad = alphaDeg * D2R;
            Vector4 s = HorizonSunDiscMath.ComputeBakedSlopes(MathF.Sin(alphaRad), RadiusRad * R2D);
            // One ridge 500 blocks away, 300 blocks up: C(s) = 300 - 500 s is linear, so the chord is exact.
            Vector4 cs = new(300f - 500f * s.X, 300f - 500f * s.Y, 300f - 500f * s.Z, 300f - 500f * s.W);
            float cSun = 300f - 500f * MathF.Tan(alphaRad);
            float worstDev = 0f; bool support = true;
            foreach ((float bias, float ramp) in new[] { (0.5f, 3f), (1f, 4f) })
                for (float y = cSun - 8f; y <= cSun + 8f; y += 0.05f)
                {
                    float disc = HorizonSunDiscMath.EvaluateHorizonDiscShadow(cs, s, y, bias, ramp, alphaRad, RadiusRad);
                    float point = Math.Clamp((cSun - (y + bias)) / ramp, 0f, 1f);
                    worstDev = MathF.Max(worstDev, MathF.Abs(disc - point));
                    if (y + bias >= cSun && disc != 0f) support = false;
                    if (y + bias + ramp < cSun && disc != 1f) support = false;
                }
            Console.WriteLine($"[sundisc] r -> 0+ limit (1e-4 rad): max deviation from dev.56's ramp {worstDev:0.0000}");
            c.True(worstDev <= 0.25f + 1e-4f, $"as the disc shrinks to a point its shadow stays within 0.25 of dev.56's ramp (worst {worstDev:0.0000})");
            c.True(support, "the shrunk disc has dev.56's support: 0 at or above the ceiling, 1 a full ramp below it");
        }

        // 4a. r = 0 parity with dev.56.
        {
            Func<float, float> h = NoisyTerrain();
            int n = 0;
            foreach (float rise in new[] { 0f, 0.0087f, 0.0175f, 0.05f, 0.0875f, 0.2f, 0.5f, 1f })
            {
                var (far, full) = BakeCeilings(h, HorizonSunDiscMath.PointSlopes(rise), false);
                var (oldFar, oldFull) = Dev56Bake(h, rise);
                bool same = far.X == oldFar && full.X == oldFull && far.Y == far.X && far.Z == far.X && far.W == far.X
                    && full.Y == full.X && full.Z == full.X && full.W == full.X;
                var (qf, qF) = BakeCeilings(h, HorizonSunDiscMath.PointSlopes(rise), true);
                same &= qf.X == Q16(oldFar) && qF.X == Q16(oldFull);
                c.True(same, $"radius 0 bake is bit-identical to dev.56 at rise {rise} (far {far.X} vs {oldFar}, full {full.X} vs {oldFull})");
                n++;
            }
            int evals = 0;
            foreach (float cc in new[] { 0f, 50f, 100.2f, 733.5f })
            foreach (float y in new[] { 0f, 49f, 99.7f, 100.4f, 733f, 900f })
            foreach ((float bias, float ramp) in new[] { (0.5f, 3f), (1f, 4f) })
            {
                float expect = Math.Clamp((cc - (y + bias)) / ramp, 0f, 1f);
                float got = HorizonSunDiscMath.EvaluateHorizonDiscShadow(new Vector4(cc), new Vector4(0.1f), y, bias, ramp, 0.3f, 0f);
                evals++;
                if (expect != got) c.True(false, $"radius 0 evaluate at c {cc} y {y} differs from dev.56: {got} vs {expect}");
            }
            c.True(n == 8 && evals == 48, "radius 0 evaluation is exactly dev.56's clamp ramp");
        }

        // 4b. One ridge against the brute-force disc integral.
        {
            double worst = 0;
            foreach (float r in new[] { 0.5f, 1f, 2.2f })
            foreach (float a in new[] { -2f, -1.5f, -0.5f, 0f, 0.7f, 1.5f, 2.2f, 3f, 5f, 10f, 30f })
            foreach (float th in new[] { -1f, 0f, 0.3f, 0.8f, 1.5f, 2.5f, 4f, 7f, 12f, 40f, 85f })
            {
                float got = ShadowAt(MathF.Tan(th * D2R), a, r);
                double want = BruteShadow(a, r, th);
                // Inside the 0/0 limit (disc under the horizon) the formula is a step; the integral has no area to weigh.
                if (HorizonSunDiscMath.DiscAreaAbove(-a * D2R / (r * D2R)) <= HorizonSunDiscMath.FlatAreaEpsilon) continue;
                worst = Math.Max(worst, Math.Abs(got - want));
            }
            Console.WriteLine($"[sundisc] single ridge vs brute-force disc integral (4000 strips): max abs error {worst:0.000000}");
            c.True(worst < 2e-3, $"the circular-segment shadow matches a brute-force strip integral (max error {worst:0.000000})");

            // Four-knot inversion on a single ridge, unquantized.
            Func<float, float> one = Ridges(100f, (512f, 1.8f));
            float maxAngle = 0, maxShallow = 0, maxShadowErr = 0;
            for (float aDeg = -2.5f; aDeg <= 6f + 1e-4f; aDeg += 0.1f)
            {
                float yy = MathF.Sin(aDeg * D2R);
                Vector4 s = HorizonSunDiscMath.ComputeBakedSlopes(yy, 2.2f);
                var (_, full) = BakeCeilings(one, s, false);
                float th0 = MathF.Atan(s.X), th3 = MathF.Atan(s.W);
                foreach (float recv in new[] { 100f, 101f, 102f, 103f })
                {
                    float thE = ExactBlockerRad(one, recv);
                    float thK = MathF.Atan(HorizonSunDiscMath.BlockerRise(full, s, recv));
                    if (thE >= th0 && thE <= th3)
                    {
                        maxAngle = MathF.Max(maxAngle, MathF.Abs(thK - thE) * R2D);
                        maxShallow = MathF.Max(maxShallow, thE - thK);
                    }
                    float aRad = MathF.Asin(yy);
                    maxShadowErr = MathF.Max(maxShadowErr, MathF.Abs(
                        HorizonSunDiscMath.DiscShadowFromRise(MathF.Tan(thK), aRad, 2.2f * D2R)
                        - HorizonSunDiscMath.DiscShadowFromRise(MathF.Tan(thE), aRad, 2.2f * D2R)));
                }
            }
            Console.WriteLine($"[sundisc] single ridge four-knot inversion: max blocker angle error {maxAngle:0.0000} deg, max shadow error {maxShadowErr:0.0000}, worst under-estimate of angle {maxShallow:0.000000} rad");
            c.True(maxShallow <= 1e-4f, $"the knot inversion is never shallower than the exact blocker (worst {maxShallow:0.000000} rad)");
            c.True(maxAngle <= HorizonSunDiscMath.KnotStepDeg(2.2f) + 1e-3f, $"a single ridge inverts to within one knot spacing ({maxAngle:0.0000} deg); not tiny, because the ground plane puts a kink in C near the ridge slope");
        }

        // 4c. Twin ridges: the knot inversion versus the exact blocker.
        {
            float worstAngleAll = 0, worstShadowAll = 0, worstUnderAll = 0, worstAvgShadow = 0, worstAvgUnder = 0, worstAngleQ = 0;
            int cases = 0;
            (string Name, Func<float, float> H)[] variants =
            [
                ("near 2.0 / far 2.6 deg", Ridges(100f, (128f, 2.0f), (1000f, 2.6f))),
                ("near 3.0 / far 2.2 deg", Ridges(100f, (128f, 3.0f), (1000f, 2.2f))),
            ];
            foreach ((string name, Func<float, float> h) in variants)
            {
                float wAngle = 0, wShadow = 0, wUnder = 0, wAvg = 0, wAvgUnder = 0;
                for (float aDeg = -2.5f; aDeg <= 6f + 1e-4f; aDeg += 0.1f)
                {
                    float yy = MathF.Sin(aDeg * D2R), aRad = MathF.Asin(yy), rRad = 2.2f * D2R;
                    Vector4 s = HorizonSunDiscMath.ComputeBakedSlopes(yy, 2.2f);
                    var (_, full) = BakeCeilings(h, s, false);
                    var (_, fullQ) = BakeCeilings(h, s, true);
                    float th0 = MathF.Atan(s.X), th3 = MathF.Atan(s.W);
                    foreach (float recv in new[] { 100f, 105f, 120f })
                    {
                        cases++;
                        float thE = ExactBlockerRad(h, recv);
                        float rk = HorizonSunDiscMath.BlockerRise(full, s, recv);
                        float thK = MathF.Atan(rk);
                        if (thE >= th0 && thE <= th3)
                        {
                            wAngle = MathF.Max(wAngle, MathF.Abs(thK - thE) * R2D);
                            worstAngleQ = MathF.Max(worstAngleQ, MathF.Abs(MathF.Atan(HorizonSunDiscMath.BlockerRise(fullQ, s, recv)) - thE) * R2D);
                        }
                        float exact = HorizonSunDiscMath.DiscShadowFromRise(MathF.Tan(thE), aRad, rRad);
                        float knot = HorizonSunDiscMath.DiscShadowFromRise(rk, aRad, rRad);
                        wShadow = MathF.Max(wShadow, MathF.Abs(knot - exact));
                        wUnder = MathF.Max(wUnder, exact - knot);

                        float exAvg = 0.5f * (HorizonSunDiscMath.DiscShadowFromRise(MathF.Tan(ExactBlockerRad(h, recv + 0.75f)), aRad, rRad)
                            + HorizonSunDiscMath.DiscShadowFromRise(MathF.Tan(ExactBlockerRad(h, recv + 2.25f)), aRad, rRad));
                        float kAvg = HorizonSunDiscMath.EvaluateHorizonDiscShadow(full, s, recv, 0f, 3f, aRad, rRad);
                        wAvg = MathF.Max(wAvg, MathF.Abs(kAvg - exAvg));
                        wAvgUnder = MathF.Max(wAvgUnder, exAvg - kAvg);
                    }
                }
                Console.WriteLine($"[sundisc] twin ridge ({name}), r 2.2: max blocker angle error {wAngle:0.0000} deg, max shadow error {wShadow:0.0000}, worst under-shadow {wUnder:0.000000}, ramp-averaged: max error {wAvg:0.0000}, worst under-shadow {wAvgUnder:0.000000}");
                worstAngleAll = MathF.Max(worstAngleAll, wAngle);
                worstShadowAll = MathF.Max(worstShadowAll, wShadow);
                worstUnderAll = MathF.Max(worstUnderAll, wUnder);
                worstAvgShadow = MathF.Max(worstAvgShadow, wAvg);
                worstAvgUnder = MathF.Max(worstAvgUnder, wAvgUnder);
            }
            float spacing = HorizonSunDiscMath.KnotStepDeg(2.2f);
            Console.WriteLine($"[sundisc] twin ridge overall over {cases} cases: max blocker angle error {worstAngleAll:0.0000} deg (knot spacing {spacing:0.00} deg; with RGBA16 storage {worstAngleQ:0.0000} deg), max shadow-fraction error {worstShadowAll:0.0000}, under-shadow {(worstUnderAll > 1e-3f || worstAvgUnder > 1e-3f ? "YES" : "no")} (worst {worstUnderAll:0.000000}; ramp-averaged {worstAvgUnder:0.000000}; ramp-averaged max error {worstAvgShadow:0.0000})");
            c.True(worstUnderAll <= 1e-3f, $"twin ridges are never under-shadowed by the knot inversion (worst {worstUnderAll:0.000000})");
            c.True(worstAvgUnder <= 1e-3f, $"twin ridges are never under-shadowed once the ramp is averaged (worst {worstAvgUnder:0.000000})");
            c.True(worstAngleAll <= spacing + 1e-3f, $"twin-ridge blocker angle error {worstAngleAll:0.0000} deg stays within the knot spacing {spacing:0.00} deg");

            // 4e. Rebake invariance at the same live sun angle: overlapping fixed angular knots preserve all
            //     active interpolation intervals across both same-window rebakes (Sol's 2.989 -> 3.49 deg repro)
            //     and rising/falling window-step handoffs on the 128/1000-block twin-ridge fixtures.
            float worstRebakeJump = 0f;
            foreach ((string _, Func<float, float> h) in variants)
            {
                // Exact Sol repro: 2.989 deg bake reused at live 3.49 deg vs fresh 3.49 deg bake.
                Vector4 sOld = HorizonSunDiscMath.ComputeBakedSlopes(MathF.Sin(2.989f * D2R), 2.2f);
                Vector4 sNew = HorizonSunDiscMath.ComputeBakedSlopes(MathF.Sin(3.49f * D2R), 2.2f);
                var (_, cOld) = BakeCeilings(h, sOld, true);
                var (_, cNew) = BakeCeilings(h, sNew, true);
                foreach (float recv in new[] { 100f, 105f, 120f })
                {
                    float aRad = 3.49f * D2R, rRad = 2.2f * D2R;
                    float before = HorizonSunDiscMath.EvaluateHorizonDiscShadow(cOld, sOld, recv, 0.5f, 3f, aRad, rRad);
                    float after = HorizonSunDiscMath.EvaluateHorizonDiscShadow(cNew, sNew, recv, 0.5f, 3f, aRad, rRad);
                    worstRebakeJump = MathF.Max(worstRebakeJump, MathF.Abs(after - before));
                }

                // Rising and falling window-step handoffs across radii 0.5, 2.2, 2.5 deg.
                foreach (float r in new[] { 0.5f, 2.2f, 2.5f })
                {
                    float step = HorizonSunDiscMath.KnotStepDeg(r);
                    float rRad = r * D2R;
                    foreach (int kFrom in new[] { 0, 1 })
                    {
                        // Rising handoff: live top rim crosses (kFrom + 3) * step.
                        float aRise = (kFrom + 3) * step - r + 0.002f;
                        Vector4 sBeforeR = HorizonSunDiscMath.ComputeBakedSlopes(MathF.Sin((aRise - 0.5f) * D2R), r);
                        Vector4 sAfterR = HorizonSunDiscMath.ComputeBakedSlopes(MathF.Sin(aRise * D2R), r);
                        var (_, cbR) = BakeCeilings(h, sBeforeR, true);
                        var (_, caR) = BakeCeilings(h, sAfterR, true);
                        foreach (float recv in new[] { 100f, 105f, 120f })
                        {
                            float j = MathF.Abs(
                                HorizonSunDiscMath.EvaluateHorizonDiscShadow(caR, sAfterR, recv, 0.5f, 3f, aRise * D2R, rRad)
                                - HorizonSunDiscMath.EvaluateHorizonDiscShadow(cbR, sBeforeR, recv, 0.5f, 3f, aRise * D2R, rRad));
                            worstRebakeJump = MathF.Max(worstRebakeJump, j);
                        }

                        // Falling handoff (sunset): live bottom rim crosses (kFrom + 1) * step.
                        float aFall = (kFrom + 1) * step + r - 0.002f;
                        Vector4 sBeforeF = HorizonSunDiscMath.ComputeBakedSlopes(MathF.Sin((aFall + 0.5f) * D2R), r);
                        Vector4 sAfterF = HorizonSunDiscMath.ComputeBakedSlopes(MathF.Sin(aFall * D2R), r);
                        var (_, cbF) = BakeCeilings(h, sBeforeF, true);
                        var (_, caF) = BakeCeilings(h, sAfterF, true);
                        foreach (float recv in new[] { 100f, 105f, 120f })
                        {
                            float j = MathF.Abs(
                                HorizonSunDiscMath.EvaluateHorizonDiscShadow(caF, sAfterF, recv, 0.5f, 3f, aFall * D2R, rRad)
                                - HorizonSunDiscMath.EvaluateHorizonDiscShadow(cbF, sBeforeF, recv, 0.5f, 3f, aFall * D2R, rRad));
                            worstRebakeJump = MathF.Max(worstRebakeJump, j);
                        }
                    }
                }
            }
            Console.WriteLine($"[sundisc] twin-ridge before/after rebake worst jump at same live angle: {worstRebakeJump:0.000000}");
            c.True(worstRebakeJump < 1e-3f, $"overlapping fixed angular knots eliminate rebake jumps on twin ridges (worst {worstRebakeJump:0.000000})");
        }

        // 5. Continuity across the horizon and as the radius shrinks.
        foreach (float r in new[] { 0.5f, 1f, 2.2f })
        {
            float rise = MathF.Tan(1f * D2R);
            float prev = float.NaN, worstJump = 0f, jumpAt = 0f;
            bool nan = false, range = true, mono = true;
            for (float aDeg = -r - 0.5f; aDeg <= 3f + 1e-4f; aDeg += 0.01f)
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
            // The step at exactly alpha = -r (disc just rising) gets its own report.
            float below = ShadowAt(rise, -r - 0.005f, r), above = ShadowAt(rise, -r + 0.005f, r);
            Console.WriteLine($"[sundisc] continuity r {r}: worst step per 0.01 deg {worstJump:0.0000} at alpha {jumpAt:0.00}; across alpha = -r: {below:0.0000} -> {above:0.0000}");
            c.True(!nan && range, $"shadow for a 1 deg ridge is finite and within 0..1 across the horizon (r {r})");
            c.True(mono, $"shadow for a 1 deg ridge only lifts as the sun rises (r {r})");
            c.True(worstJump <= 0.05f, $"shadow steps by at most 0.05 per 0.01 deg of sun height (r {r}, worst {worstJump:0.0000} at {jumpAt:0.00})");
        }
        {
            bool nan = false;
            for (float r = 2.5f; r >= 0.001f; r *= 0.9f)
                foreach (float th in new[] { 0f, 0.5f, 1f, 1.5f })
                    if (!float.IsFinite(ShadowAt(MathF.Tan(th * D2R), 1f, r))) nan = true;
            foreach (float r in new[] { 1e-4f, 1e-5f, 1e-6f })
                if (!float.IsFinite(ShadowAt(MathF.Tan(1f * D2R), 1f, r))) nan = true;
            c.False(nan, "shrinking the disc radius from 2.5 to 0.001 deg at a 1 deg sun never yields NaN");
        }

        // 6. Fixtures: r 2.2 deg, a ridge at 2.0 deg elevation, a flat receiver.
        {
            const double R = 2.2, Ridge = 2.0;
            double Area(double u) { u = Math.Clamp(u, -1, 1); return (Math.Acos(u) - u * Math.Sqrt(Math.Max(0, 1 - u * u))) / Math.PI; }
            double Expected(double a) { double af = Area(-a / R); return Math.Clamp((af - Area((Ridge - a) / R)) / af, 0, 1); }
            float rise = MathF.Tan((float)Ridge * D2R);
            float peek = ShadowAt(rise, -0.2f, 2.2f);
            c.True(peek <= 1f && peek >= 0.9f && MathF.Abs(peek - (float)Expected(-0.2)) < 1e-3f,
                $"alpha -0.2 deg: the disc top just reaches the ridge, shadow {peek:0.0000} is the formula's {Expected(-0.2):0.0000}");
            float rim = ShadowAt(rise, 0f, 2.2f);
            c.True(rim < 1f && rim > 0.9f && MathF.Abs(rim - (float)Expected(0)) < 1e-3f,
                $"alpha 0 deg: the top rim peeks over the ridge, shadow {rim:0.0000} is the formula's {Expected(0):0.0000}");
            float mid = ShadowAt(rise, 2f, 2.2f);
            double af2 = Area(-2.0 / R);
            c.True(MathF.Abs(mid - (float)Expected(2.0)) < 1e-3f && MathF.Abs(mid - (float)((af2 - 0.5) / af2)) < 1e-3f && mid > 0.45f && mid < 0.5f,
                $"alpha 2 deg: the ridge crosses the disc centre, shadow {mid:0.0000} = (A_flat - 0.5) / A_flat");
            c.True(ShadowAt(rise, 4.2f, 2.2f) < 1e-4f && ShadowAt(rise, 6f, 2.2f) == 0f,
                "alpha 4.2 deg: the disc bottom clears the ridge, no shadow");
            bool flatOk = true;
            for (float a = -6f; a <= 70f; a += 0.25f) if (ShadowAt(0f, a, 2.2f) != 0f) flatOk = false;
            c.True(flatOk, "a flat horizon (rise 0) casts no shadow at any sun height");
            c.True(BruteShadow(2.0, 2.2, 2.0) is > 0.45 and < 0.5, "the brute-force integral agrees the centred ridge is just under half");
        }

        // 7. GLSL helper parity, once-only definitions and uses.
        {
            string frag = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes", "lodfragmentinputs.fsh"));
            string finish = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes", "lodsurfacefinish.fsh"));
            string fog = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaders", "lodsilhouettefogvolume.fsh"));
            string bake = File.ReadAllText(Path.Combine(root, "VintageHorizons", "assets", "dodenslandscapes", "shaders", "lodhorizonshadow.fsh"));
            string helpers = ExtractSunDiscHelperBlock(VanillaShadowShaderPatcher.SunDiscGlslHelpers);
            c.True(helpers.Length > 500, "the patcher's helper constant holds the five sun-disc functions");
            c.True(ExtractSunDiscHelperBlock(frag) == helpers, "lodfragmentinputs.fsh carries the patcher's sun-disc helpers verbatim");
            c.True(ExtractSunDiscHelperBlock(fog) == helpers, "lodsilhouettefogvolume.fsh carries the patcher's sun-disc helpers verbatim");
            SunDiscHelpersOnce(c, VanillaShadowShaderPatcher.SunDiscGlslHelpers, "the patcher's helper constant");
            SunDiscHelpersOnce(c, frag, "lodfragmentinputs.fsh");
            SunDiscHelpersOnce(c, fog, "lodsilhouettefogvolume.fsh");
            c.True(finish.Contains("vhSampleHorizonShadow(", StringComparison.Ordinal) && fog.Contains("vhSampleHorizonShadow(", StringComparison.Ordinal),
                "cached terrain's finish and the seam fog both sample the horizon map through vhSampleHorizonShadow");
            c.True(Regex.IsMatch(fog, @"textureLod\(vhHorizonShadowMap,\s*vec3\([^;]*,\s*1\.0\),\s*0\.0\)")
                    && !Regex.IsMatch(fog, @"vhHorizonShadowMap,\s*vec3\([^;]*vhShadowSpan,\s*0\.0\)"),
                "the seam fog reads layer 1 (full ceilings) only");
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
            c.True(!bake.Contains("sampler2DArray", StringComparison.OrdinalIgnoreCase) || bake.Contains("/*by location*/", StringComparison.Ordinal),
                "the bake pass declares no array sampler (it only writes the layers)");
        }

        // 8. CloudLook dial and session override.
        {
            c.Eq(2.2f, CloudLook.Default.SunDiscSoftnessDeg, "sun-disc softness defaults to 2.2 deg");
            c.Eq(2.5f, (CloudLook.Default with { SunDiscSoftnessDeg = 3f }).Normalize().SunDiscSoftnessDeg, "sun-disc softness clamps 3 to 2.5");
            c.Eq(0f, (CloudLook.Default with { SunDiscSoftnessDeg = -1f }).Normalize().SunDiscSoftnessDeg, "sun-disc softness clamps -1 to 0");
            c.Eq(2.2f, (CloudLook.Default with { SunDiscSoftnessDeg = float.NaN }).Normalize().SunDiscSoftnessDeg, "a non-finite sun-disc softness resets to 2.2");
            c.Eq(2.2f, (CloudLook.Default with { SunDiscSoftnessDeg = 0.7f }).WithShadowDefaults().SunDiscSoftnessDeg, "the shadow defaults reset sun-disc softness");
            c.Eq(0f, HorizonSunDiscMath.EffectiveRadiusDeg(0f, 1.5f), "an off override means a point sun");
            c.Eq(2.2f, HorizonSunDiscMath.EffectiveRadiusDeg(HorizonSunDiscMath.SessionOnOverride(0f), 0f), "on with a saved 0 uses the default 2.2");
            c.True(HorizonSunDiscMath.SessionOnOverride(1.5f) is null
                    && HorizonSunDiscMath.EffectiveRadiusDeg(HorizonSunDiscMath.SessionOnOverride(1.5f), 1.5f) == 1.5f,
                "on with a saved 1.5 clears the override and keeps 1.5");
            c.Eq(1.5f, HorizonSunDiscMath.EffectiveRadiusDeg(null, 1.5f), "no override uses the saved radius");
            c.Eq(2.5f, HorizonSunDiscMath.EffectiveRadiusDeg(9f, 0f), "an override is clamped to 2.5");

            // Slider preview/Save/Cancel against active chat session overrides in both directions:
            // (a) .dlshadows sundisc off (override 0, saved 2.2) -> slider to 1.0 -> preview 1.0; Cancel -> 0; Save -> 1.0 (override cleared).
            var offSession = new HorizonSunDiscMath.SunDiscEditorSession(0f);
            c.Eq(0f, HorizonSunDiscMath.EffectiveRadiusDeg(offSession.PreviewOverride(), 2.2f), "before slider move, off override stays active");
            offSession.MarkEdited();
            c.Eq(1.0f, HorizonSunDiscMath.EffectiveRadiusDeg(offSession.PreviewOverride(), 1.0f), "explicit slider edit to 1.0 previews 1.0 over off override");
            c.Eq(0f, HorizonSunDiscMath.EffectiveRadiusDeg(offSession.CancelOverride(), 2.2f), "Cancel restores the previous off override");
            c.True(offSession.SaveOverride() is null && HorizonSunDiscMath.EffectiveRadiusDeg(offSession.SaveOverride(), 1.0f) == 1.0f,
                "Save clears the off override and activates the saved 1.0 radius");

            // (b) saved 0, .dlshadows sundisc on (override 2.2) -> slider to 1.5 (and 0) -> preview slider; Cancel -> 2.2; Save -> slider (override cleared).
            var onSession = new HorizonSunDiscMath.SunDiscEditorSession(HorizonSunDiscMath.SessionOnOverride(0f));
            c.Eq(2.2f, HorizonSunDiscMath.EffectiveRadiusDeg(onSession.PreviewOverride(), 0f), "before slider move, on override keeps 2.2");
            onSession.MarkEdited();
            c.Eq(1.5f, HorizonSunDiscMath.EffectiveRadiusDeg(onSession.PreviewOverride(), 1.5f), "explicit slider edit to 1.5 previews 1.5 over on override");
            c.Eq(0f, HorizonSunDiscMath.EffectiveRadiusDeg(onSession.PreviewOverride(), 0f), "explicit slider edit to 0 previews 0 over on override");
            c.Eq(2.2f, HorizonSunDiscMath.EffectiveRadiusDeg(onSession.CancelOverride(), 0f), "Cancel restores the previous on override");
            c.True(onSession.SaveOverride() is null && HorizonSunDiscMath.EffectiveRadiusDeg(onSession.SaveOverride(), 1.5f) == 1.5f,
                "Save clears the on override and activates the saved 1.5 radius");

            // (c) Unrelated dialog edits preserve the chat session override on Save.
            var untouched = new HorizonSunDiscMath.SunDiscEditorSession(0f);
            c.Eq(0f, HorizonSunDiscMath.EffectiveRadiusDeg(untouched.SaveOverride(), 2.2f),
                "saving without touching the sun-disc slider preserves an active chat override");
        }

        // 9. Shadow command nest (.dlshadows migration from .dlclouds).
        {
            string modSys = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "VintageHorizonsModSystem.cs"));
            string diag = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "VintageHorizonsModSystem.Diagnostics.cs"));
            string dialog = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Gui", "VintageHorizonsConfigDialog.cs"));
            c.True(modSys.Contains("Create(\"dlshadows\")", StringComparison.Ordinal),
                "VintageHorizonsModSystem registers the .dlshadows root command");
            c.True(modSys.Contains("shadow commands moved to .dlshadows", StringComparison.Ordinal),
                ".dlclouds points moved shadow subcommands to .dlshadows");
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
}
