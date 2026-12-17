namespace VintageHorizons;

/// <summary>
/// How big one block is on screen, under the projection and render resolution actually in use.
///
/// <para>
/// Shared by distant anti-aliasing, which works only where a block has shrunk below a couple of
/// pixels, and by automatic LOD thresholds, which hand every level over at one chosen on-screen
/// size. Both were previously expressible only as distances in blocks, and a distance in blocks is
/// right for one field of view and one resolution. The owner's shimmer began at about 1,000
/// blocks because at 60 degrees and 75% of 1440 rows one block is one pixel at 935 blocks; at
/// 100% it would have begun at 1,247, and a player who changes either moves it again.
/// </para>
/// <para>
/// Engine-free so the check tier can pin it.
/// </para>
/// </summary>
internal static class LodScreenScale
{
    /// <summary>
    /// Pixels one block spans at one block of view depth. The projection's Y scale is the
    /// cotangent of half the vertical field of view, so a surface one block across at view
    /// depth z covers renderHeight * yScale / (2 z) rows: a block is BlockScale / z pixels.
    /// </summary>
    public static float BlockScale(int renderHeight, float projectionYScale) =>
        renderHeight <= 0 || !(projectionYScale > 0f) || !float.IsFinite(projectionYScale)
            ? 0f
            : renderHeight * projectionYScale * 0.5f;

    /// <summary>The view depth at which one block spans the given number of pixels.</summary>
    public static float DepthForBlockPixels(float blockScale, float pixels) =>
        pixels > 0f ? blockScale / pixels : 0f;
}

/// <summary>
/// Distant anti-aliasing's constants and arithmetic. The terrain vertex shader and the resolve
/// pass are handed their ramps through uniforms set from here, so geometry is nudged only where
/// the history blend is already at full share and will average the nudge back out.
///
/// <para>
/// The defaults are the owner's own tuning, set by eye in 0.4.60's settings tab on 2026-09-12
/// and made the defaults in 0.4.61: reach 2.5 px, nudge 0.5, sharpen 1, memory 0.97 turning and
/// 0.99 still, safety check 2.25. Until then they were 2, 1, 0.5, 0.9, 0.97 and 1.25. Sharpen and
/// both memories sit at the top of their ranges, which is where the owner put them.
/// </para>
/// <para>
/// One number sets where it works: the reach, the on-screen width of one block at which it
/// begins. It is full strength where a block is half that wide, so the fade always spans one
/// doubling of distance, whatever the field of view, resolution or reach. History comes in over
/// the first half of the fade and the nudge over the second. 0.4.57 faded both in together, and
/// a pixel nudged at half strength but blended at half share showed most of its nudge, which the
/// owner saw as the faded-in terrain vibrating with the camera still.
/// </para>
/// </summary>
internal static class LodTaaMath
{
    /// <summary>Default reach: anti-aliasing begins where a block is 2.5 pixels wide.</summary>
    public const float DefaultReachPixels = 2.5f;

    public const float MinReachPixels = 1f;

    /// <summary>
    /// Enough to cover every cached block at any usual resolution and FOV: at 32 px it is full
    /// strength from about 60 blocks at 60 degrees and 1080 rendered rows. It works on cached
    /// pixels only, so however large, it never reaches vanilla terrain.
    /// </summary>
    public const float MaxReachPixels = 32f;

    /// <summary>Memory while the view turns (`.dltaa blend`): about the last thirty frames.</summary>
    public const float DefaultFeedback = 0.97f;

    /// <summary>The most turning memory `.dltaa blend` accepts.</summary>
    public const float MaxFeedback = 0.97f;

    /// <summary>
    /// Memory while the whole camera holds still (`.dltaa still`). The nudge repeats every eight
    /// frames, and a running blend of a repeating signal ripples: for a feature seen in one of
    /// the eight positions, by about 4.5% of its contrast at 0.9, 1.3% at 0.97 and 0.4% at 0.99.
    /// </summary>
    public const float DefaultStillFeedback = 0.99f;

    public const float MaxStillFeedback = 0.99f;

    /// <summary>A pixel whose ground moved less than this far since last frame is still.</summary>
    public const float StillMotionPixels = 0.05f;

    /// <summary>From this far per frame on it is moving: full safety check, turning memory.</summary>
    public const float MovingMotionPixels = 0.5f;

    /// <summary>
    /// From this far per frame on a turn is fast and keeps only <see cref="FastShare"/> of the
    /// turning memory: a fast turn smears most, and shimmer is hardest to see during one.
    /// </summary>
    public const float FastMotionPixels = 8f;

    public const float FastShare = 0.85f;

    /// <summary>
    /// Frames the whole camera must hold still before the still memory is fully in force. 0.4.58
    /// decided per pixel, so walking - which barely moves distant ground on screen - counted as
    /// still, and the long memory held on to a turn's blur the moment the turn stopped.
    /// </summary>
    public const int StillEaseFrames = 16;

    /// <summary>A camera step shorter than this, in blocks per frame, is not a movement.</summary>
    public const double StillStepBlocks = 5e-4;

    /// <summary>A view-matrix change smaller than this in every element is not a turn.</summary>
    public const float StillTurn = 1e-5f;

    /// <summary>
    /// Width of the safety check (`.dltaa clip`), in standard deviations of the colours around a
    /// pixel, and never wider than the colours actually there. Lower is tighter: less smear,
    /// more flicker. 4 is in effect the 0.4.58 check, the full range of the neighbourhood, which
    /// on snow - white tops beside dark walls in nearly every 3x3 - let almost any history through.
    /// </summary>
    public const float DefaultClip = 2.25f;
    public const float MinClip = 0.5f;
    public const float MaxClip = 4f;

    /// <summary>
    /// How far terrain is nudged (`.dltaa nudge`), as a share of the full half pixel. Lower is
    /// crisper and shimmers more; 0 leaves only the blending. Half by default: sharper than the
    /// full nudge, with the long memory holding it steady.
    /// </summary>
    public const float DefaultNudge = 0.5f;

    /// <summary>
    /// Sharpening of the anti-aliased terrain (`.dltaa sharpen`), 0 to 1. Applied to the picture
    /// on its way to the screen and never to the memory, so it cannot build up frame on frame.
    /// </summary>
    public const float DefaultSharpen = 1f;

    /// <summary>
    /// The neighbour weight at full sharpening, before the contrast adaptation scales it down:
    /// the strongest setting of AMD's contrast-adaptive sharpening uses -1/5.
    /// </summary>
    public const float MaxSharpenLobe = 0.2f;

    /// <summary>Sub-pixel positions visited before the nudge repeats.</summary>
    public const int JitterSamples = 8;

    public static float ClampReach(float reach) => Math.Clamp(
        float.IsFinite(reach) ? reach : DefaultReachPixels, MinReachPixels, MaxReachPixels);

    /// <summary>Full strength where a block is this wide or narrower: half the reach.</summary>
    public static float FullPixels(float reach) => ClampReach(reach) * 0.5f;

    /// <summary>
    /// How far along the view axis cached terrain can begin, as a share of vanilla's view distance.
    /// Vanilla's edge is that far out in every direction, but a depth is measured straight ahead,
    /// and the corners of a wide view see it this much nearer.
    /// </summary>
    const float SeamDepthShare = 0.6f;

    /// <summary>
    /// The reach in force: the player's, or more, so that see-through leaf sheets are at full
    /// strength wherever cached terrain begins (owner, 2026-11-01). It follows vanilla's view
    /// distance and the block's size on screen, so it means the same at any field of view,
    /// resolution or view distance.
    /// </summary>
    public static float SeamReach(float reach, float blockScale, float vanillaBlocks)
    {
        float set = ClampReach(reach);
        if (!(blockScale > 0f) || !(vanillaBlocks > 0f)) return set;
        return ClampReach(Math.Max(set, 2f * blockScale / (vanillaBlocks * SeamDepthShare)));
    }

    /// <summary>
    /// Where the nudge begins: three quarters of the reach, the middle of the fade. The vertex
    /// shader's own ramp runs from here to <see cref="FullPixels"/>, which is exactly
    /// <see cref="NudgeStrength"/> of <see cref="Ramp"/>.
    /// </summary>
    public static float NudgeStartPixels(float reach) => ClampReach(reach) * 0.75f;

    /// <summary>0 where a block is the reach or wider on screen, 1 at half the reach or narrower.</summary>
    public static float Ramp(float blockScale, float viewDepth, float reach)
    {
        if (!(blockScale > 0f) || !(viewDepth > 0f)) return 0f;
        float start = ClampReach(reach);
        float full = start * 0.5f;
        return Math.Clamp((start - blockScale / viewDepth) / (start - full), 0f, 1f);
    }

    /// <summary>The history share's part of the ramp: full by its middle.</summary>
    public static float HistoryStrength(float ramp) => Math.Clamp(2f * ramp, 0f, 1f);

    /// <summary>The nudge's part: nothing until the middle of the ramp, full at its end.</summary>
    public static float NudgeStrength(float ramp) => Math.Clamp(2f * ramp - 1f, 0f, 1f);

    /// <summary>A dial's value kept to its range; anything that is not a number is the default.</summary>
    public static float ClampDial(float value, float fallback, float min, float max) =>
        Math.Clamp(float.IsFinite(value) ? value : fallback, min, max);

    /// <summary>How far the still memory is in force after the camera has held still this many frames.</summary>
    public static float Stillness(int stillFrames) =>
        Math.Clamp(stillFrames / (float)StillEaseFrames, 0f, 1f);

    /// <summary>The radical inverse of index in the given base: a low-discrepancy sequence.</summary>
    public static float Halton(int index, int radix)
    {
        float fraction = 1f;
        float result = 0f;
        while (index > 0)
        {
            fraction /= radix;
            result += fraction * (index % radix);
            index /= radix;
        }
        return result;
    }

    /// <summary>
    /// This frame's offset in pixels, each axis in [-0.5, 0.5). Halton bases 2 and 3 spread
    /// eight consecutive frames evenly across the pixel, which is what lets eight frames of
    /// history stand in for eight samples.
    /// </summary>
    public static (float X, float Y) JitterPixels(long frame)
    {
        int index = (int)(((frame % JitterSamples) + JitterSamples) % JitterSamples) + 1;
        return (Halton(index, 2) - 0.5f, Halton(index, 3) - 0.5f);
    }
}

/// <summary>
/// Distant anti-aliasing's tuning dials as one value, so the settings window can show a change
/// at once and put back what was in force when it opened.
/// </summary>
internal readonly record struct LodTaaDials(
    float Reach, float Nudge, float Sharpen, float Blend, float Still, float Clip)
{
    public static LodTaaDials Default => new(
        LodTaaMath.DefaultReachPixels, LodTaaMath.DefaultNudge, LodTaaMath.DefaultSharpen,
        LodTaaMath.DefaultFeedback, LodTaaMath.DefaultStillFeedback, LodTaaMath.DefaultClip);
}

/// <summary>Session-only A/B comparison mode for distant anti-aliasing (`.dltaa compare`).</summary>
internal enum LodTaaCompareMode
{
    Current = 0,
    Trial = 1,
    Adaptive = 2,
    AdaptiveRound = 3,
    AdaptiveM4 = 4,
    AdaptiveM4_120 = 5,
    AdaptiveRigid = 6,
    AdaptiveRigid120 = 7,
    AdaptiveMotion120 = 8,
    AdaptiveProbe120 = 9,
}

/// <summary>
/// Pure comparison-mode rules and transactional frame-commit state for distant anti-aliasing.
/// Engine-free so the check tier can exercise mode switching, effective-dial isolation and
/// injected draw/restore failures directly.
/// </summary>
internal static class LodTaaCompare
{
    /// <summary>Control B: lower sharpening and slightly shorter turning memory.</summary>
    public const float TrialSharpen = 0.50f;
    public const float TrialBlend = 0.92f;

    /// <summary>
    /// CPU-only M2+M3 adaptive candidate (zero shader changes):
    /// Original 8-position Halton, turning memory 0.92, moving sharpen 0.50 -> settled 0.25 over
    /// 200 ms (50 ms resume), moving nudge 0.50 -> parked 1.00 over 200 ms after 50 ms confirmed
    /// stop on a unified monotonic time clock.
    /// </summary>
    public const float AdaptiveMoveBlend = 0.92f;
    public const float AdaptiveMoveSharpen = 0.50f;
    public const float AdaptiveStillSharpen = 0.25f;
    public const float AdaptiveMoveNudge = 0.50f;
    public const float AdaptiveStillNudge = 1.00f;
    public const double AdaptiveStopConfirmSec = 0.050;
    public const double AdaptiveRampDownSec = 0.200;
    public const double AdaptiveResumeRampSec = 0.050;
    public const double AdaptiveStillEaseSec = LodTaaMath.StillEaseFrames / 60.0;
    public const double AdaptiveMaxGapSec = 0.250;
    public const float ReferenceFps = 60f;
    public const float ReferenceFps120 = 120f;
    public const float MinTimeScaleK = 0.05f;
    public const float MaxTimeScaleK = 15.0f;
    public const int AdaptiveFlagTimeScale = 1;
    public const int AdaptiveFlagRoundHalf = 2;
    public const int AdaptiveFlagRigidClip = 4;
    public const int AdaptiveFlagMotionRigid = 8;
    public const int AdaptiveFlagDisocclusionProbe = 16;

    /// <summary>Per-axis hysteretic two-target jitter thresholds for adaptive-motion-120.</summary>
    public const float MotionNudgeEnterPxPerSec = 12f;
    public const float MotionNudgeExitPxPerSec = 8f;
    public const double MotionTurnSmoothSec = 0.020;
    public const double MotionNudgeNarrowSec = 0.035;
    public const double MotionNudgeWidenSec = 0.075;

    public static bool UsesAdaptiveSchedule(LodTaaCompareMode mode) => mode is
        LodTaaCompareMode.Adaptive or LodTaaCompareMode.AdaptiveRound
        or LodTaaCompareMode.AdaptiveM4 or LodTaaCompareMode.AdaptiveM4_120
        or LodTaaCompareMode.AdaptiveRigid or LodTaaCompareMode.AdaptiveRigid120
        or LodTaaCompareMode.AdaptiveMotion120 or LodTaaCompareMode.AdaptiveProbe120;

    public static bool UsesMotionNudge(LodTaaCompareMode mode) => mode is
        LodTaaCompareMode.AdaptiveMotion120 or LodTaaCompareMode.AdaptiveProbe120;

    public static int ShaderFlagsFor(LodTaaCompareMode mode) => mode switch
    {
        LodTaaCompareMode.AdaptiveRound => AdaptiveFlagRoundHalf,
        LodTaaCompareMode.AdaptiveM4 => AdaptiveFlagTimeScale | AdaptiveFlagRoundHalf,
        LodTaaCompareMode.AdaptiveM4_120 => AdaptiveFlagTimeScale | AdaptiveFlagRoundHalf,
        LodTaaCompareMode.AdaptiveRigid => AdaptiveFlagRoundHalf | AdaptiveFlagRigidClip,
        LodTaaCompareMode.AdaptiveRigid120 => AdaptiveFlagTimeScale | AdaptiveFlagRoundHalf | AdaptiveFlagRigidClip,
        LodTaaCompareMode.AdaptiveMotion120 => AdaptiveFlagTimeScale | AdaptiveFlagRoundHalf
            | AdaptiveFlagRigidClip | AdaptiveFlagMotionRigid,
        LodTaaCompareMode.AdaptiveProbe120 => AdaptiveFlagTimeScale | AdaptiveFlagRoundHalf
            | AdaptiveFlagRigidClip | AdaptiveFlagMotionRigid | AdaptiveFlagDisocclusionProbe,
        _ => 0,
    };

    public static float ReferenceFpsFor(LodTaaCompareMode mode) => mode switch
    {
        LodTaaCompareMode.AdaptiveM4_120 or LodTaaCompareMode.AdaptiveRigid120
            or LodTaaCompareMode.AdaptiveMotion120 or LodTaaCompareMode.AdaptiveProbe120 => ReferenceFps120,
        _ => ReferenceFps,
    };

    /// <summary>
    /// Compute per-axis screen rotation speed (pixels/sec) from the 3x3 rotational parts of
    /// consecutive column-major view matrices, ignoring camera translation and eye offsets.
    /// </summary>
    public static (float YawPxPerSec, float PitchPxPerSec) ComputeTurnSpeedPxPerSec(
        ReadOnlySpan<float> view, ReadOnlySpan<float> prevView, float blockScale, double dtSec)
    {
        if (view.Length < 11 || prevView.Length < 11
            || !float.IsFinite(blockScale) || !(blockScale > 0f)
            || !double.IsFinite(dtSec) || !(dtSec > 0.0))
        {
            return (0f, 0f);
        }
        // Column-major view matrix rows: R = (m[0], m[4], m[8]), U = (m[1], m[5], m[9]),
        // Back = (m[2], m[6], m[10]) so Forward = -Back.
        float fx = -prevView[2], fy = -prevView[6], fz = -prevView[10];
        float dYaw = MathF.Abs(fx * view[0] + fy * view[4] + fz * view[8]);
        float dPitch = MathF.Abs(fx * view[1] + fy * view[5] + fz * view[9]);
        double scale = blockScale / dtSec;
        float yawRate = double.IsFinite(scale) ? (float)(dYaw * scale) : 0f;
        float pitchRate = double.IsFinite(scale) ? (float)(dPitch * scale) : 0f;
        return (float.IsFinite(yawRate) ? yawRate : 0f,
                float.IsFinite(pitchRate) ? pitchRate : 0f);
    }

    /// <summary>
    /// Compute bounded (timeScaleK = dt * refFps, motionRateScale = 1 / timeScaleK) on the CPU for
    /// `lodtaaresolve.fsh`. Non-finite or non-positive intervals fall back to identity.
    /// </summary>
    public static (float TimeScaleK, float MotionRateScale) ComputeTimeScale(
        double dtSec, float referenceFps = ReferenceFps)
    {
        if (!double.IsFinite(dtSec) || dtSec <= 0.0 || !float.IsFinite(referenceFps) || referenceFps <= 0f)
            return (1f, 1f);
        float maxK = (float)(AdaptiveMaxGapSec * referenceFps);
        float k = Math.Clamp((float)(dtSec * referenceFps), MinTimeScaleK, Math.Max(MaxTimeScaleK, maxK));
        return (k, 1f / k);
    }

    /// <summary>Reference mirror of the shader's time-scaled temporal retention (before spatial ramp).</summary>
    public static float ScaleTemporalShare(float baseShare, float timeScaleK)
    {
        if (!(baseShare > 0f) || !float.IsFinite(baseShare)) return 0f;
        if (baseShare >= 1f) return 1f;
        float k = float.IsFinite(timeScaleK) && timeScaleK > 0f ? timeScaleK : 1f;
        return MathF.Pow(2f, k * MathF.Log2(baseShare));
    }

    /// <summary>Per-second whole-camera stillness thresholds matching 60 FPS defaults with float-noise floors.</summary>
    public const double StillStepBlocksPerSec = LodTaaMath.StillStepBlocks * 60.0;
    public const double StillStepNoiseFloor = 1e-4;
    public const float StillTurnPerSec = LodTaaMath.StillTurn * 60f;
    public const float StillTurnNoiseFloor = 5e-6f;

    /// <summary>True once the CPU-only M2+M3 adaptive candidate is wired for `.dltaa compare adaptive`.</summary>
    public static bool AdaptiveAvailable => true;

    /// <summary>
    /// Rate-consistent whole-camera stillness check using per-second movement and turn rates
    /// with a small float-noise floor, replacing per-frame tolerances in adaptive mode.
    /// </summary>
    public static bool IsCameraStillPerSecond(
        double dx, double dy, double dz,
        ReadOnlySpan<float> view, ReadOnlySpan<float> prevView,
        double dtSec)
    {
        double dt = double.IsFinite(dtSec) && dtSec > 0.0 ? dtSec : (1.0 / 60.0);
        double posTol = Math.Max(StillStepNoiseFloor, StillStepBlocksPerSec * dt);
        if (dx * dx + dy * dy + dz * dz > posTol * posTol) return false;
        float turnTol = (float)Math.Max(StillTurnNoiseFloor, StillTurnPerSec * dt);
        int len = Math.Min(view.Length, prevView.Length);
        for (int i = 0; i < len; i++)
        {
            if (Math.Abs(view[i] - prevView[i]) > turnTol) return false;
        }
        return true;
    }

    public static string ModeName(LodTaaCompareMode mode) => mode switch
    {
        LodTaaCompareMode.Trial => "trial",
        LodTaaCompareMode.Adaptive => "adaptive",
        LodTaaCompareMode.AdaptiveRound => "adaptive-round",
        LodTaaCompareMode.AdaptiveM4 => "adaptive-m4",
        LodTaaCompareMode.AdaptiveM4_120 => "adaptive-m4-120",
        LodTaaCompareMode.AdaptiveRigid => "adaptive-rigid",
        LodTaaCompareMode.AdaptiveRigid120 => "adaptive-rigid-120",
        LodTaaCompareMode.AdaptiveMotion120 => "adaptive-motion-120",
        LodTaaCompareMode.AdaptiveProbe120 => "adaptive-probe-120",
        _ => "current",
    };

    /// <summary>
    /// Parse a `.dltaa compare` argument. Returns false for unrecognized words without mutating
    /// any mode. `clear` maps to <see cref="LodTaaCompareMode.Current"/>.
    /// </summary>
    public static bool TryParseMode(string? text, out LodTaaCompareMode mode)
    {
        string value = (text ?? "").Trim();
        if (value.Equals("current", StringComparison.OrdinalIgnoreCase)
            || value.Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            mode = LodTaaCompareMode.Current;
            return true;
        }
        if (value.Equals("trial", StringComparison.OrdinalIgnoreCase))
        {
            mode = LodTaaCompareMode.Trial;
            return true;
        }
        if (value.Equals("adaptive", StringComparison.OrdinalIgnoreCase))
        {
            mode = LodTaaCompareMode.Adaptive;
            return true;
        }
        if (value.Equals("adaptive-round", StringComparison.OrdinalIgnoreCase))
        {
            mode = LodTaaCompareMode.AdaptiveRound;
            return true;
        }
        if (value.Equals("adaptive-m4", StringComparison.OrdinalIgnoreCase))
        {
            mode = LodTaaCompareMode.AdaptiveM4;
            return true;
        }
        if (value.Equals("adaptive-m4-120", StringComparison.OrdinalIgnoreCase))
        {
            mode = LodTaaCompareMode.AdaptiveM4_120;
            return true;
        }
        if (value.Equals("adaptive-rigid", StringComparison.OrdinalIgnoreCase))
        {
            mode = LodTaaCompareMode.AdaptiveRigid;
            return true;
        }
        if (value.Equals("adaptive-rigid-120", StringComparison.OrdinalIgnoreCase))
        {
            mode = LodTaaCompareMode.AdaptiveRigid120;
            return true;
        }
        if (value.Equals("adaptive-motion-120", StringComparison.OrdinalIgnoreCase))
        {
            mode = LodTaaCompareMode.AdaptiveMotion120;
            return true;
        }
        if (value.Equals("adaptive-probe-120", StringComparison.OrdinalIgnoreCase))
        {
            mode = LodTaaCompareMode.AdaptiveProbe120;
            return true;
        }
        mode = LodTaaCompareMode.Current;
        return false;
    }

    /// <summary>
    /// Apply the active session comparison override to a copy of the live dials. Saved and live
    /// player dials remain untouched.
    /// </summary>
    public static LodTaaDials EffectiveDials(LodTaaDials live, LodTaaCompareMode mode) => mode switch
    {
        LodTaaCompareMode.Trial => live with { Sharpen = TrialSharpen, Blend = TrialBlend },
        LodTaaCompareMode.Adaptive or LodTaaCompareMode.AdaptiveRound
            or LodTaaCompareMode.AdaptiveM4 or LodTaaCompareMode.AdaptiveM4_120
            or LodTaaCompareMode.AdaptiveRigid or LodTaaCompareMode.AdaptiveRigid120 => live with
        {
            Blend = AdaptiveMoveBlend,
            Sharpen = live.Sharpen <= 0f ? 0f : AdaptiveMoveSharpen,
            Nudge = live.Nudge <= 0f ? 0f : AdaptiveMoveNudge,
        },
        LodTaaCompareMode.AdaptiveMotion120 or LodTaaCompareMode.AdaptiveProbe120 => live with
        {
            Blend = AdaptiveMoveBlend,
            Sharpen = live.Sharpen <= 0f ? 0f : AdaptiveMoveSharpen,
            Nudge = live.Nudge <= 0f ? 0f : AdaptiveStillNudge,
        },
        _ => live,
    };
}

/// <summary>
/// Pure value-type state for the CPU-only M2+M3 adaptive schedule (unified monotonic stop clock,
/// anchored-start-time sharpen ramp, gradual parked-nudge ramp). Prepared once in BeginTaaFrame
/// without mutating live state and committed transactionally only after draw and restore succeed.
/// </summary>
internal struct LodTaaAdaptiveState
{
    public double StillElapsedSec;
    public int ValidStillSamples;
    public float CurrentSharpen;
    public float SharpenStartValue;
    public float SharpenTargetValue;
    public double SharpenElapsedSec;
    public double SharpenDurationSec;
    public float CurrentNudge;
    public float NudgeStartValue;
    public float NudgeTargetValue;
    public double NudgeElapsedSec;
    public double NudgeDurationSec;
    public float CurrentNudgeX;
    public float NudgeXStartValue;
    public float NudgeXTargetValue;
    public double NudgeXElapsedSec;
    public double NudgeXDurationSec;
    public float CurrentNudgeY;
    public float NudgeYStartValue;
    public float NudgeYTargetValue;
    public double NudgeYElapsedSec;
    public double NudgeYDurationSec;
    public float SmoothYawPxPerSec;
    public float SmoothPitchPxPerSec;

    public float Stillness =>
        (float)Math.Clamp(StillElapsedSec / LodTaaCompare.AdaptiveStillEaseSec, 0.0, 1.0);

    public bool ConfirmedStop =>
        StillElapsedSec >= LodTaaCompare.AdaptiveStopConfirmSec && ValidStillSamples >= 2;

    public static LodTaaAdaptiveState CreateInitial(LodTaaDials live, bool motionNudge = false,
        float moveSharpen = LodTaaCompare.AdaptiveMoveSharpen)
    {
        float clampedMove = LodTaaMath.ClampDial(moveSharpen, LodTaaCompare.AdaptiveMoveSharpen, 0f, 1f);
        float sh = live.Sharpen <= 0f ? 0f : clampedMove;
        float nu = live.Nudge <= 0f
            ? 0f
            : (motionNudge ? LodTaaCompare.AdaptiveStillNudge : LodTaaCompare.AdaptiveMoveNudge);
        return new LodTaaAdaptiveState
        {
            StillElapsedSec = 0.0,
            ValidStillSamples = 0,
            CurrentSharpen = sh,
            SharpenStartValue = sh,
            SharpenTargetValue = sh,
            SharpenElapsedSec = 0.0,
            SharpenDurationSec = 0.0,
            CurrentNudge = nu,
            NudgeStartValue = nu,
            NudgeTargetValue = nu,
            NudgeElapsedSec = 0.0,
            NudgeDurationSec = 0.0,
            CurrentNudgeX = nu,
            NudgeXStartValue = nu,
            NudgeXTargetValue = nu,
            NudgeXElapsedSec = 0.0,
            NudgeXDurationSec = 0.0,
            CurrentNudgeY = nu,
            NudgeYStartValue = nu,
            NudgeYTargetValue = nu,
            NudgeYElapsedSec = 0.0,
            NudgeYDurationSec = 0.0,
            SmoothYawPxPerSec = 0f,
            SmoothPitchPxPerSec = 0f,
        };
    }

    static void StepStillAndSharpen(ref LodTaaAdaptiveState next, LodTaaDials live,
        bool cameraStill, double dt, float moveSharpen, float stillSharpen)
    {
        if (!cameraStill)
        {
            next.StillElapsedSec = 0.0;
            next.ValidStillSamples = 0;
        }
        else
        {
            next.StillElapsedSec += dt;
            next.ValidStillSamples = Math.Min(next.ValidStillSamples + 1, 1024);
        }

        bool confirmed = next.ConfirmedStop;

        // Zero-sharpen bypass: a user setting of 0 must always keep sharpening off.
        // Anchor transition start on target change without consuming the confirmation frame's dt.
        float clampedMove = LodTaaMath.ClampDial(moveSharpen, LodTaaCompare.AdaptiveMoveSharpen, 0f, 1f);
        float clampedStill = LodTaaMath.ClampDial(stillSharpen, LodTaaCompare.AdaptiveStillSharpen, 0f, 1f);
        float wantSharpen = live.Sharpen <= 0f
            ? 0f
            : (confirmed ? clampedStill : clampedMove);
        if (wantSharpen != next.SharpenTargetValue)
        {
            next.SharpenStartValue = next.CurrentSharpen;
            next.SharpenTargetValue = wantSharpen;
            next.SharpenElapsedSec = 0.0;
            next.SharpenDurationSec = wantSharpen <= 0f ? 0.0
                : (wantSharpen < next.SharpenStartValue
                    ? LodTaaCompare.AdaptiveRampDownSec
                    : LodTaaCompare.AdaptiveResumeRampSec);
        }
        else
        {
            next.SharpenElapsedSec += dt;
        }
        float shT = next.SharpenDurationSec > 0.0
            ? (float)Math.Clamp(next.SharpenElapsedSec / next.SharpenDurationSec, 0.0, 1.0)
            : 1f;
        next.CurrentSharpen = next.SharpenStartValue
            + (next.SharpenTargetValue - next.SharpenStartValue) * shT;
    }

    static void StepMotionAxis(float liveNudge, float smoothedSpeedPxPerSec, double dt,
        ref float current, ref float start, ref float target, ref double elapsed, ref double duration)
    {
        float want;
        if (liveNudge <= 0f)
        {
            want = 0f;
        }
        else if (target > 0.75f)
        {
            want = smoothedSpeedPxPerSec >= LodTaaCompare.MotionNudgeEnterPxPerSec
                ? LodTaaCompare.AdaptiveMoveNudge
                : LodTaaCompare.AdaptiveStillNudge;
        }
        else
        {
            want = smoothedSpeedPxPerSec <= LodTaaCompare.MotionNudgeExitPxPerSec
                ? LodTaaCompare.AdaptiveStillNudge
                : LodTaaCompare.AdaptiveMoveNudge;
        }

        if (want != target)
        {
            start = current;
            target = want;
            elapsed = 0.0;
            duration = want <= 0f ? 0.0
                : (want < start ? LodTaaCompare.MotionNudgeNarrowSec : LodTaaCompare.MotionNudgeWidenSec);
        }
        else
        {
            elapsed += dt;
        }
        float t = duration > 0.0 ? (float)Math.Clamp(elapsed / duration, 0.0, 1.0) : 1f;
        current = start + (target - start) * t;
    }

    /// <summary>
    /// Advance the unified stop clock and anchored-start-time ramps by <paramref name="dtSec"/>,
    /// returning the next pending state without mutating this instance.
    /// </summary>
    public readonly LodTaaAdaptiveState Step(LodTaaDials live, bool historyUsable,
        bool cameraStill, double dtSec,
        float moveSharpen = LodTaaCompare.AdaptiveMoveSharpen,
        float stillSharpen = LodTaaCompare.AdaptiveStillSharpen)
    {
        if (!historyUsable) return CreateInitial(live, motionNudge: false, moveSharpen: moveSharpen);

        double dt = double.IsFinite(dtSec) && dtSec > 0.0
            ? Math.Min(dtSec, LodTaaCompare.AdaptiveMaxGapSec)
            : 0.0;

        LodTaaAdaptiveState next = this;
        StepStillAndSharpen(ref next, live, cameraStill, dt, moveSharpen, stillSharpen);

        // Gradual parked-nudge growth over 200 ms while still; immediate snap back to 0.50 on motion.
        float wantNudge = live.Nudge <= 0f
            ? 0f
            : (next.ConfirmedStop ? LodTaaCompare.AdaptiveStillNudge : LodTaaCompare.AdaptiveMoveNudge);
        if (wantNudge != next.NudgeTargetValue)
        {
            next.NudgeStartValue = next.CurrentNudge;
            next.NudgeTargetValue = wantNudge;
            next.NudgeElapsedSec = 0.0;
            next.NudgeDurationSec = wantNudge > next.NudgeStartValue
                ? LodTaaCompare.AdaptiveRampDownSec
                : 0.0;
        }
        else
        {
            next.NudgeElapsedSec += dt;
        }
        float nuT = next.NudgeDurationSec > 0.0
            ? (float)Math.Clamp(next.NudgeElapsedSec / next.NudgeDurationSec, 0.0, 1.0)
            : 1f;
        next.CurrentNudge = next.NudgeStartValue
            + (next.NudgeTargetValue - next.NudgeStartValue) * nuT;
        next.CurrentNudgeX = next.CurrentNudge;
        next.CurrentNudgeY = next.CurrentNudge;

        return next;
    }

    /// <summary>
    /// Advance adaptive-motion-120: keeps the existing stop clock and sharpening schedule while
    /// driving X and Y jitter independently with a hysteretic two-target switch (1.00 <-> 0.50)
    /// keyed to per-axis rotational screen speed.
    /// </summary>
    public readonly LodTaaAdaptiveState StepMotion(LodTaaDials live, bool historyUsable,
        bool cameraStill, double dtSec, float yawPxPerSec, float pitchPxPerSec,
        float moveSharpen = LodTaaCompare.AdaptiveMoveSharpen,
        float stillSharpen = LodTaaCompare.AdaptiveStillSharpen)
    {
        if (!historyUsable) return CreateInitial(live, motionNudge: true, moveSharpen: moveSharpen);

        double dt = double.IsFinite(dtSec) && dtSec > 0.0
            ? Math.Min(dtSec, LodTaaCompare.AdaptiveMaxGapSec)
            : 0.0;

        LodTaaAdaptiveState next = this;
        StepStillAndSharpen(ref next, live, cameraStill, dt, moveSharpen, stillSharpen);

        float yaw = float.IsFinite(yawPxPerSec) && yawPxPerSec > 0f ? yawPxPerSec : 0f;
        float pitch = float.IsFinite(pitchPxPerSec) && pitchPxPerSec > 0f ? pitchPxPerSec : 0f;
        float alpha = dt > 0.0 ? (float)(1.0 - Math.Exp(-dt / LodTaaCompare.MotionTurnSmoothSec)) : 0f;
        next.SmoothYawPxPerSec = next.SmoothYawPxPerSec + (yaw - next.SmoothYawPxPerSec) * alpha;
        next.SmoothPitchPxPerSec = next.SmoothPitchPxPerSec + (pitch - next.SmoothPitchPxPerSec) * alpha;

        StepMotionAxis(live.Nudge, next.SmoothYawPxPerSec, dt,
            ref next.CurrentNudgeX, ref next.NudgeXStartValue, ref next.NudgeXTargetValue,
            ref next.NudgeXElapsedSec, ref next.NudgeXDurationSec);
        StepMotionAxis(live.Nudge, next.SmoothPitchPxPerSec, dt,
            ref next.CurrentNudgeY, ref next.NudgeYStartValue, ref next.NudgeYTargetValue,
            ref next.NudgeYElapsedSec, ref next.NudgeYDurationSec);

        next.CurrentNudge = MathF.Max(next.CurrentNudgeX, next.CurrentNudgeY);
        return next;
    }

    public readonly LodTaaDials ToEffectiveDials(LodTaaDials live) => live with
    {
        Blend = LodTaaCompare.AdaptiveMoveBlend,
        Sharpen = CurrentSharpen,
        Nudge = CurrentNudge,
    };
}

/// <summary>
/// Transactional per-frame TAA commit state. Pending values are prepared before drawing and
/// committed atomically only after both the GPU draw and GL state restoration succeed.
/// </summary>
internal struct LodTaaCommitState
{
    public int CurrentSlot;
    public bool HistoryValid;
    public int StillFrames;
    public long JitterFrame;
    public long LastResolvedFrame;
    public long LastResolvedTimestamp;
    public long HistoryEpoch;
    public long FramesResolved;
    public long FramesStill;

    public readonly record struct Pending(
        int NextSlot,
        int StillFrames,
        float Stillness,
        long FrameCounter,
        long Timestamp,
        long WorldEpoch);

    public Pending Prepare(bool historyUsable, bool cameraUnchanged, long frameCounter,
        long timestamp, long worldEpoch)
    {
        int nextStill = historyUsable && cameraUnchanged
            ? Math.Min(StillFrames + 1, LodTaaMath.StillEaseFrames)
            : 0;
        return new Pending(
            CurrentSlot ^ 1,
            nextStill,
            LodTaaMath.Stillness(nextStill),
            frameCounter,
            timestamp,
            worldEpoch);
    }

    /// <summary>
    /// Commit the pending snapshot only when both draw and GL state restoration succeeded.
    /// On any failure, history is invalidated and phase/stillness/counters are not advanced.
    /// </summary>
    public bool TryCommit(in Pending pending, bool drawSucceeded, bool restoreSucceeded)
    {
        if (!drawSucceeded || !restoreSucceeded)
        {
            HistoryValid = false;
            return false;
        }

        CurrentSlot = pending.NextSlot;
        HistoryValid = true;
        StillFrames = pending.StillFrames;
        LastResolvedFrame = pending.FrameCounter;
        LastResolvedTimestamp = pending.Timestamp;
        HistoryEpoch = pending.WorldEpoch;
        JitterFrame++;
        FramesResolved++;
        if (pending.Stillness >= 1f) FramesStill++;
        return true;
    }

    /// <summary>Reset history, sample phase, stillness and timestamp together at a mode boundary.</summary>
    public void ResetForModeSwitch()
    {
        HistoryValid = false;
        StillFrames = 0;
        JitterFrame = 0;
        LastResolvedFrame = long.MinValue;
        LastResolvedTimestamp = 0;
    }
}

/// <summary>
/// L1-L6 chosen from the screen rather than typed in blocks.
///
/// <para>
/// A level's columns are twice as wide as the level before it, so if every threshold is twice
/// the one before, every level hands over at the same on-screen column width. The owner's
/// hand-set list (1,024 / 1,536 / 2,048 / 4,096 ...) was not a doubling sequence: level 0 ran on
/// until its columns were 0.9 px wide and level 1 until 1.2 px, while every later level stopped
/// at 1.8 px - geometry finer than a pixel close in, which costs triangles and is exactly the
/// detail that shimmers.
/// </para>
/// </summary>
internal static class LodAutoThresholds
{
    public const float DefaultTargetPixels = 1.5f;
    public const float MinTargetPixels = 1f;
    public const float MaxTargetPixels = 4f;

    /// <summary>
    /// L1 is rounded to this many blocks, so nothing smaller than a real settings change can
    /// re-select the world.
    /// </summary>
    public const int RoundingBlocks = 16;

    /// <summary>
    /// A doubling sequence whose first step puts a level-0 column at targetPixels on screen,
    /// inside the limits every threshold is kept to. floorBlocks - the vanilla edge and its blend
    /// band - holds L1 alone: every later level still hands over at its own on-screen size, and
    /// moves only where L1 would otherwise reach past it. Until 0.4.169 the floor started the
    /// doubling, so a far vanilla edge pushed L2-L6 out with it (owner, 2026-10-19).
    /// level0Pixels hands L1 alone over at a finer size than the rest (Quality: level 0 out to
    /// 1 px, every later level at 1.5 px, owner 2026-11-03); at or above the target it changes nothing.
    /// </summary>
    public static int[] Compute(float blockScale, float targetPixels, int floorBlocks,
        float level0Pixels = MaxTargetPixels)
    {
        float target = Math.Clamp(
            float.IsFinite(targetPixels) ? targetPixels : DefaultTargetPixels,
            MinTargetPixels, MaxTargetPixels);
        float level0 = Math.Clamp(float.IsFinite(level0Pixels) ? level0Pixels : target,
            MinTargetPixels, target);

        int rounded = RoundedDepth(blockScale, target);
        int floor = (int)(Math.Ceiling(Math.Clamp(floorBlocks, 0, LodWorld.MaxLevelThreshold)
            / (double)RoundingBlocks) * RoundingBlocks);

        int[] values = new int[LodWorld.MaxLevel];
        for (int i = 0; i < values.Length; i++)
            values[i] = (int)Math.Min((long)rounded << i, int.MaxValue);
        values[0] = Math.Clamp(Math.Max(RoundedDepth(blockScale, level0), floor),
            LodWorld.MinDetailDistance, LodWorld.MaxLevelThreshold);
        // Normalising keeps each later level past the one before it.
        return LodWorld.NormalizeLevelThresholds(values, LodWorld.DefaultLevelThresholds[0]);
    }

    /// <summary>The view depth at which a block spans that many pixels, rounded and kept in range.</summary>
    static int RoundedDepth(float blockScale, float pixels)
    {
        double depth = blockScale > 0f && float.IsFinite(blockScale)
            ? blockScale / pixels
            : LodWorld.DefaultLevelThresholds[0];
        depth = Math.Min(depth, LodWorld.MaxLevelThreshold);
        int rounded = (int)(Math.Round(depth / RoundingBlocks, MidpointRounding.AwayFromZero)
            * RoundingBlocks);
        return Math.Clamp(rounded, LodWorld.MinDetailDistance, LodWorld.MaxLevelThreshold);
    }
}
