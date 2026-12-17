namespace VintageHorizons.Checks;

/// <summary>
/// Distant anti-aliasing and automatic LOD thresholds: the screen arithmetic both share, the
/// ramp that decides where terrain is blended and nudged, the tuning dials, and the wiring that
/// keeps water, vanilla terrain and near cached ground out of it.
///
/// What this was built against, measured from the owner's capture on 2026-09-11: at 60 degrees
/// and 1080 rendered rows one block is one pixel at 935 blocks, which is where the owner saw the
/// shimmer begin, and past 512 blocks 79-89% of snow pixels were one row tall. A 20-degree FOV,
/// three times the on-screen size with depth precision unchanged, greatly diminished it in play.
/// 0.4.57 looked cleaner but vibrated with the camera still; the checks marked 0.4.58 keep its
/// three measured causes shut. 0.4.58 was much steadier but smeared, even standing still; the
/// checks marked 0.4.59 pin what answered that.
/// </summary>
public static class DistantAntiAliasingChecks
{
    public static void Run(Check c)
    {
        ScreenScale(c);
        Ramp(c);
        Dials(c);
        CompareAndCommit(c);
        Jitter(c);
        AutomaticThresholds(c);
        Defaults(c);
        ShaderWiring(c);
        RendererWiring(c);
        SettingsWindow(c);
    }

    /// <summary>The projection's Y scale for a vertical field of view in degrees.</summary>
    static float YScale(double degrees) => (float)(1.0 / Math.Tan(degrees * Math.PI / 360.0));

    static void ScreenScale(Check c)
    {
        c.Near(935.3, LodScreenScale.BlockScale(1080, YScale(60)), 0.2,
            "one block is one rendered pixel at ~935 blocks at 60 degrees and 1080 rows");
        c.Near(1247.1, LodScreenScale.BlockScale(1440, YScale(60)), 0.2,
            "and at ~1247 blocks once all 1440 rows are rendered");
        c.Eq(0f, LodScreenScale.BlockScale(0, YScale(60)), "no render target means no scale");
        c.Eq(0f, LodScreenScale.BlockScale(1080, 0f),
            "and neither does a projection without a Y scale");
        c.Near(467.6, LodScreenScale.DepthForBlockPixels(935.3f, 2f), 0.1,
            "a block is two pixels wide at half that distance");
    }

    static void Ramp(Check c)
    {
        const float scale = 1000f;
        // The ramp's arithmetic at a reach of 2 px; the default itself is pinned in Defaults.
        const float reach = 2f;
        c.Eq(0f, LodTaaMath.Ramp(scale, 400f, reach), "a block 2.5 px across is left exactly as drawn");
        c.Eq(0f, LodTaaMath.Ramp(scale, 500f, reach), "and so is one exactly 2 px across");
        c.Near(0.5, LodTaaMath.Ramp(scale, 2000f / 3f, reach), 1e-4, "1.5 px is the middle of the fade");
        c.Eq(1f, LodTaaMath.Ramp(scale, 1000f, reach), "1 px is full strength");
        c.Eq(1f, LodTaaMath.Ramp(scale, 8000f, reach), "and so is anything smaller");
        c.Eq(0f, LodTaaMath.Ramp(0f, 8000f, reach), "a zero scale switches it off everywhere");
        c.Eq(0f, LodTaaMath.Ramp(scale, 0f, reach), "and a zero depth is never weighted");

        // 0.4.58: history first, then the nudge. 0.4.57 faded both in together, and the faded
        // zone showed most of its nudge; the owner saw it vibrate with the camera still.
        c.Eq(1f, LodTaaMath.HistoryStrength(0.5f), "history is at full share by the middle of the fade");
        c.Eq(0f, LodTaaMath.NudgeStrength(0.5f), "where the nudge has not begun");
        c.Eq(1f, LodTaaMath.NudgeStrength(1f), "and the nudge is full at the end of it");
        bool historyLeads = true;
        for (float t = 0f; t <= 1f; t += 1f / 64f)
            historyLeads &= LodTaaMath.NudgeStrength(t) <= 0f || LodTaaMath.HistoryStrength(t) >= 1f;
        c.True(historyLeads, "no pixel is ever nudged before its history is at full share");

        // The vertex shader computes the nudge from its own two endpoints. They must describe
        // exactly the second half of the resolve's ramp, at any reach.
        bool same = true;
        foreach (float r in new[] { 1f, 2f, 5f, 12f, 32f })
        {
            float start = LodTaaMath.NudgeStartPixels(r);
            float full = LodTaaMath.FullPixels(r);
            for (float depth = 10f; depth < 4000f; depth *= 1.07f)
            {
                float blockPixels = scale / depth;
                float vertex = Math.Clamp((start - blockPixels) / Math.Max(start - full, 0.001f), 0f, 1f);
                same &= Math.Abs(vertex - LodTaaMath.NudgeStrength(LodTaaMath.Ramp(scale, depth, r))) < 1e-4f;
            }
        }
        c.True(same, "the vertex shader's nudge ramp is the second half of the resolve's, at any reach");

        c.True(LodScreenScale.DepthForBlockPixels(scale, 12f)
                < LodScreenScale.DepthForBlockPixels(scale, reach),
            "a larger reach begins closer");
        c.Near(0.5, LodTaaMath.FullPixels(12f) / 12f, 1e-6,
            "and is full strength at half its width, one doubling of distance further out");
        c.Eq(LodTaaMath.MaxReachPixels, LodTaaMath.ClampReach(1000f), "the reach is kept to its range");
        c.Eq(LodTaaMath.MinReachPixels, LodTaaMath.ClampReach(0f), "at both ends");
        c.Eq(LodTaaMath.DefaultReachPixels, LodTaaMath.ClampReach(float.NaN),
            "and a value that is not a number is the default");
    }

    static void Dials(Check c)
    {
        c.True(LodTaaMath.DefaultFeedback <= LodTaaMath.MaxFeedback,
            "the default turning memory is inside its range");
        c.True(LodTaaMath.DefaultStillFeedback >= LodTaaMath.DefaultFeedback
                && LodTaaMath.DefaultStillFeedback <= LodTaaMath.MaxStillFeedback,
            "a still camera keeps at least as much memory as a turning one, inside its range");
        c.True(LodTaaMath.StillMotionPixels < LodTaaMath.MovingMotionPixels
                && LodTaaMath.MovingMotionPixels < LodTaaMath.FastMotionPixels,
            "still, moving and fast are told apart by ramps, in that order");
        c.True(LodTaaMath.FastShare > 0f && LodTaaMath.FastShare < 1f,
            "a fast turn keeps less memory, but never none");
        c.True(LodTaaMath.MinClip < LodTaaMath.DefaultClip && LodTaaMath.DefaultClip < LodTaaMath.MaxClip,
            "the safety check's default sits inside its range");
        c.True(LodTaaMath.DefaultNudge > 0f && LodTaaMath.DefaultNudge <= 1f
                && LodTaaMath.DefaultSharpen >= 0f && LodTaaMath.DefaultSharpen <= 1f,
            "nudge and sharpening default inside 0 to 1");
        c.True(LodTaaMath.MaxSharpenLobe > 0f && LodTaaMath.MaxSharpenLobe < 0.25f,
            "full sharpening keeps the composite's divisor, 1 - 4 x lobe, above zero");
        c.Eq(LodTaaMath.MaxClip, LodTaaMath.ClampDial(99f, LodTaaMath.DefaultClip,
                LodTaaMath.MinClip, LodTaaMath.MaxClip),
            "every dial is kept to its range");
        c.Eq(LodTaaMath.DefaultSharpen, LodTaaMath.ClampDial(float.NaN, LodTaaMath.DefaultSharpen, 0f, 1f),
            "and a value that is not a number falls back to the default");

        // 0.4.59: the still memory waits for the whole camera and eases in. 0.4.58 decided per
        // pixel, so walking counted as still and a turn's blur was held the moment it stopped.
        c.Eq(0f, LodTaaMath.Stillness(0), "the still memory is not in force the frame the camera stops");
        c.Near(0.5, LodTaaMath.Stillness(LodTaaMath.StillEaseFrames / 2), 1e-6, "it eases in");
        c.Eq(1f, LodTaaMath.Stillness(LodTaaMath.StillEaseFrames * 4),
            "and is fully in force once the camera has held still long enough");
        c.True(LodTaaMath.StillStepBlocks < 0.004,
            "a camera sneaking along at a thousand frames a second still counts as moving");
    }

    static void CompareAndCommit(Check c)
    {
        // Session comparison mode parsing & effective dial isolation (M1.1)
        c.True(LodTaaCompare.TryParseMode("current", out LodTaaCompareMode mode)
            && mode == LodTaaCompareMode.Current, "compare current parses to Current");
        c.True(LodTaaCompare.TryParseMode("clear", out mode)
            && mode == LodTaaCompareMode.Current, "compare clear maps to Current");
        c.True(LodTaaCompare.TryParseMode("TRIAL", out mode)
            && mode == LodTaaCompareMode.Trial, "compare trial parses case-insensitively");
        c.True(LodTaaCompare.TryParseMode("adaptive", out mode)
            && mode == LodTaaCompareMode.Adaptive, "compare adaptive parses cleanly");
        c.True(LodTaaCompare.TryParseMode("adaptive-round", out mode)
            && mode == LodTaaCompareMode.AdaptiveRound, "compare adaptive-round parses cleanly");
        c.True(LodTaaCompare.TryParseMode("adaptive-m4", out mode)
            && mode == LodTaaCompareMode.AdaptiveM4, "compare adaptive-m4 parses cleanly");
        c.True(LodTaaCompare.TryParseMode("adaptive-m4-120", out mode)
            && mode == LodTaaCompareMode.AdaptiveM4_120, "compare adaptive-m4-120 parses cleanly");
        c.True(LodTaaCompare.TryParseMode("adaptive-rigid", out mode)
            && mode == LodTaaCompareMode.AdaptiveRigid, "compare adaptive-rigid parses cleanly");
        c.True(LodTaaCompare.TryParseMode("adaptive-rigid-120", out mode)
            && mode == LodTaaCompareMode.AdaptiveRigid120, "compare adaptive-rigid-120 parses cleanly");
        c.True(LodTaaCompare.TryParseMode("adaptive-motion-120", out mode)
            && mode == LodTaaCompareMode.AdaptiveMotion120, "compare adaptive-motion-120 parses cleanly");
        c.True(LodTaaCompare.TryParseMode("adaptive-probe-120", out mode)
            && mode == LodTaaCompareMode.AdaptiveProbe120, "compare adaptive-probe-120 parses cleanly");
        c.False(LodTaaCompare.TryParseMode("bogus", out _),
            "an unknown compare argument is rejected");
        c.True(LodTaaCompare.AdaptiveAvailable,
            "CPU-only M2+M3 adaptive comparison mode is wired and available");
        c.True(!LodTaaCompare.UsesAdaptiveSchedule(LodTaaCompareMode.Current)
                && !LodTaaCompare.UsesAdaptiveSchedule(LodTaaCompareMode.Trial)
                && LodTaaCompare.UsesAdaptiveSchedule(LodTaaCompareMode.Adaptive)
                && LodTaaCompare.UsesAdaptiveSchedule(LodTaaCompareMode.AdaptiveRound)
                && LodTaaCompare.UsesAdaptiveSchedule(LodTaaCompareMode.AdaptiveM4)
                && LodTaaCompare.UsesAdaptiveSchedule(LodTaaCompareMode.AdaptiveM4_120)
                && LodTaaCompare.UsesAdaptiveSchedule(LodTaaCompareMode.AdaptiveRigid)
                && LodTaaCompare.UsesAdaptiveSchedule(LodTaaCompareMode.AdaptiveRigid120)
                && LodTaaCompare.UsesAdaptiveSchedule(LodTaaCompareMode.AdaptiveMotion120)
                && LodTaaCompare.UsesAdaptiveSchedule(LodTaaCompareMode.AdaptiveProbe120),
            "adaptive schedule flag matches the eight adaptive compare modes");
        c.True(LodTaaCompare.UsesMotionNudge(LodTaaCompareMode.AdaptiveMotion120)
                && LodTaaCompare.UsesMotionNudge(LodTaaCompareMode.AdaptiveProbe120)
                && !LodTaaCompare.UsesMotionNudge(LodTaaCompareMode.AdaptiveRigid120),
            "per-axis motion nudge is scoped strictly to adaptive-motion-120 and adaptive-probe-120");
        c.Eq(0, LodTaaCompare.ShaderFlagsFor(LodTaaCompareMode.Current), "current uses legacy shader path (flags=0)");
        c.Eq(0, LodTaaCompare.ShaderFlagsFor(LodTaaCompareMode.Trial), "trial uses legacy shader path (flags=0)");
        c.Eq(0, LodTaaCompare.ShaderFlagsFor(LodTaaCompareMode.Adaptive), "adaptive is CPU-only (flags=0)");
        c.Eq(LodTaaCompare.AdaptiveFlagRoundHalf, LodTaaCompare.ShaderFlagsFor(LodTaaCompareMode.AdaptiveRound),
            "adaptive-round enables RoundHalf only (flags=2)");
        c.Eq(LodTaaCompare.AdaptiveFlagTimeScale | LodTaaCompare.AdaptiveFlagRoundHalf,
            LodTaaCompare.ShaderFlagsFor(LodTaaCompareMode.AdaptiveM4),
            "adaptive-m4 enables time scaling and RoundHalf (flags=3)");
        c.Eq(LodTaaCompare.AdaptiveFlagTimeScale | LodTaaCompare.AdaptiveFlagRoundHalf,
            LodTaaCompare.ShaderFlagsFor(LodTaaCompareMode.AdaptiveM4_120),
            "adaptive-m4-120 enables time scaling and RoundHalf (flags=3)");
        c.Eq(LodTaaCompare.AdaptiveFlagRoundHalf | LodTaaCompare.AdaptiveFlagRigidClip,
            LodTaaCompare.ShaderFlagsFor(LodTaaCompareMode.AdaptiveRigid),
            "adaptive-rigid enables RoundHalf and rigid-rotation clipping (flags=6)");
        c.Eq(LodTaaCompare.AdaptiveFlagTimeScale | LodTaaCompare.AdaptiveFlagRoundHalf | LodTaaCompare.AdaptiveFlagRigidClip,
            LodTaaCompare.ShaderFlagsFor(LodTaaCompareMode.AdaptiveRigid120),
            "adaptive-rigid-120 enables 120 FPS time scaling, RoundHalf and rigid-rotation clipping (flags=7)");
        c.Eq(LodTaaCompare.AdaptiveFlagTimeScale | LodTaaCompare.AdaptiveFlagRoundHalf
                | LodTaaCompare.AdaptiveFlagRigidClip | LodTaaCompare.AdaptiveFlagMotionRigid,
            LodTaaCompare.ShaderFlagsFor(LodTaaCompareMode.AdaptiveMotion120),
            "adaptive-motion-120 enables time scaling, RoundHalf, rigid clip and motion-rigid bit 3 (flags=15)");
        c.Eq(LodTaaCompare.AdaptiveFlagTimeScale | LodTaaCompare.AdaptiveFlagRoundHalf
                | LodTaaCompare.AdaptiveFlagRigidClip | LodTaaCompare.AdaptiveFlagMotionRigid
                | LodTaaCompare.AdaptiveFlagDisocclusionProbe,
            LodTaaCompare.ShaderFlagsFor(LodTaaCompareMode.AdaptiveProbe120),
            "adaptive-probe-120 enables time scaling, RoundHalf, rigid clip, motion-rigid and disocclusion probe bit 4 (flags=31)");
        c.Eq(60f, LodTaaCompare.ReferenceFpsFor(LodTaaCompareMode.AdaptiveM4), "adaptive-m4 anchors at 60 FPS");
        c.Eq(120f, LodTaaCompare.ReferenceFpsFor(LodTaaCompareMode.AdaptiveM4_120), "adaptive-m4-120 anchors at 120 FPS");
        c.Eq(60f, LodTaaCompare.ReferenceFpsFor(LodTaaCompareMode.AdaptiveRigid), "adaptive-rigid anchors at 60 FPS");
        c.Eq(120f, LodTaaCompare.ReferenceFpsFor(LodTaaCompareMode.AdaptiveRigid120), "adaptive-rigid-120 anchors at 120 FPS");
        c.Eq(120f, LodTaaCompare.ReferenceFpsFor(LodTaaCompareMode.AdaptiveMotion120), "adaptive-motion-120 anchors at 120 FPS");
        c.Eq(120f, LodTaaCompare.ReferenceFpsFor(LodTaaCompareMode.AdaptiveProbe120), "adaptive-probe-120 anchors at 120 FPS");

        LodTaaDials live = new(3.5f, 0.7f, 0.85f, 0.95f, 0.98f, 1.9f);
        c.Eq(live, LodTaaCompare.EffectiveDials(live, LodTaaCompareMode.Current),
            "current mode passes live dials through unchanged");
        LodTaaDials trial = LodTaaCompare.EffectiveDials(live, LodTaaCompareMode.Trial);
        c.Eq(LodTaaCompare.TrialSharpen, trial.Sharpen, "trial overrides effective sharpen to B");
        c.Eq(LodTaaCompare.TrialBlend, trial.Blend, "trial overrides effective turning memory to B");
        c.True(trial.Reach == live.Reach && trial.Nudge == live.Nudge
                && trial.Still == live.Still && trial.Clip == live.Clip,
            "trial leaves reach, nudge, still memory and smear guard untouched on the live copy");

        // Transactional commit state: draw + restore must BOTH succeed (M1.1)
        var commit = new LodTaaCommitState
        {
            LastResolvedFrame = long.MinValue,
            HistoryEpoch = long.MinValue,
        };

        // First valid frame commits atomically
        var p1 = commit.Prepare(historyUsable: false, cameraUnchanged: true,
            frameCounter: 10, timestamp: 1000, worldEpoch: 1);
        c.Eq(0, p1.StillFrames, "first frame without history starts with zero stillness");
        c.True(commit.TryCommit(in p1, drawSucceeded: true, restoreSucceeded: true),
            "valid draw and restore commit frame 1");
        c.Eq(1, commit.CurrentSlot, "slot flips on successful commit");
        c.True(commit.HistoryValid, "history becomes valid after successful commit");
        c.Eq(1L, commit.JitterFrame, "jitter phase advances on successful commit");
        c.Eq(1L, commit.FramesResolved, "resolved counter advances on successful commit");

        // Second valid frame while camera is still advances stillness without mutating pre-commit
        var p2 = commit.Prepare(historyUsable: true, cameraUnchanged: true,
            frameCounter: 11, timestamp: 2000, worldEpoch: 1);
        c.Eq(0, commit.StillFrames, "Prepare does not mutate live StillFrames before commit");
        c.Eq(1, p2.StillFrames, "pending snapshot computes next stillness");

        // Injected resolve/composite failure: nothing advances and history invalidates
        c.False(commit.TryCommit(in p2, drawSucceeded: false, restoreSucceeded: true),
            "failed resolve or composite draw rejects commit");
        c.False(commit.HistoryValid, "failed draw invalidates history");
        c.Eq(1, commit.CurrentSlot, "failed draw does not flip history slot");
        c.Eq(0, commit.StillFrames, "failed draw does not advance StillFrames");
        c.Eq(1L, commit.JitterFrame, "failed draw does not advance sample phase");
        c.Eq(1L, commit.FramesResolved, "failed draw does not increment resolved count");

        // Re-establish valid history, then inject GL state restore failure (pre-M1.1 bug!)
        var p3 = commit.Prepare(historyUsable: false, cameraUnchanged: true,
            frameCounter: 12, timestamp: 3000, worldEpoch: 1);
        c.True(commit.TryCommit(in p3, drawSucceeded: true, restoreSucceeded: true),
            "clean frame restores valid history");
        var p4 = commit.Prepare(historyUsable: true, cameraUnchanged: true,
            frameCounter: 13, timestamp: 4000, worldEpoch: 1);
        c.False(commit.TryCommit(in p4, drawSucceeded: true, restoreSucceeded: false),
            "failed GL state restore rejects commit even when the draw succeeded");
        c.False(commit.HistoryValid, "failed restore invalidates history");
        c.Eq(0, commit.CurrentSlot, "failed restore does not flip history slot");
        c.Eq(0, commit.StillFrames, "failed restore does not advance StillFrames");
        c.Eq(2L, commit.JitterFrame, "failed restore does not advance sample phase");
        c.Eq(2L, commit.FramesResolved, "failed restore does not increment resolved count");

        // Mode switch resets history, phase, stillness and timestamps together
        var p5 = commit.Prepare(historyUsable: false, cameraUnchanged: true,
            frameCounter: 14, timestamp: 5000, worldEpoch: 1);
        commit.TryCommit(in p5, drawSucceeded: true, restoreSucceeded: true);
        var p6 = commit.Prepare(historyUsable: true, cameraUnchanged: true,
            frameCounter: 15, timestamp: 6000, worldEpoch: 1);
        commit.TryCommit(in p6, drawSucceeded: true, restoreSucceeded: true);
        c.True(commit.HistoryValid && commit.StillFrames == 1 && commit.JitterFrame == 4L,
            "state advances cleanly before mode switch");
        commit.ResetForModeSwitch();
        c.False(commit.HistoryValid, "mode switch invalidates history");
        c.Eq(0, commit.StillFrames, "mode switch resets stillness");
        c.Eq(0L, commit.JitterFrame, "mode switch resets sample phase");
        c.Eq(0L, commit.LastResolvedTimestamp, "mode switch resets last timestamp");

        // CPU-only M2+M3 adaptive schedule (unified monotonic clock, anchored ramps, zero bypass)
        LodTaaAdaptiveState adp = LodTaaAdaptiveState.CreateInitial(live);
        c.Eq(LodTaaCompare.AdaptiveMoveSharpen, adp.CurrentSharpen,
            "adaptive starts at moving sharpen (0.50)");
        c.Eq(LodTaaCompare.AdaptiveMoveNudge, adp.CurrentNudge,
            "adaptive starts at moving nudge (0.50)");
        c.False(adp.ConfirmedStop, "adaptive does not confirm stop before still time elapses");

        // At 60 FPS and 240 FPS, identical elapsed real time reaches the same ramp endpoints
        LodTaaAdaptiveState s60 = adp;
        for (int i = 0; i < 18; i++) // 300 ms at 60 FPS (50 ms confirm + 200 ms ramp + 50 ms margin)
            s60 = s60.Step(live, historyUsable: true, cameraStill: true, dtSec: 1.0 / 60.0);
        LodTaaAdaptiveState s240 = adp;
        for (int i = 0; i < 72; i++) // 300 ms at 240 FPS
            s240 = s240.Step(live, historyUsable: true, cameraStill: true, dtSec: 1.0 / 240.0);
        c.True(s60.ConfirmedStop && s240.ConfirmedStop,
            "both 60 and 240 FPS confirm stop after identical real time");
        c.Near(LodTaaCompare.AdaptiveStillSharpen, s60.CurrentSharpen, 1e-4,
            "60 FPS settles sharpen to 0.25 after 250+ ms");
        c.Near(LodTaaCompare.AdaptiveStillSharpen, s240.CurrentSharpen, 1e-4,
            "240 FPS settles sharpen to 0.25 at the same real time");
        c.Near(LodTaaCompare.AdaptiveStillNudge, s60.CurrentNudge, 1e-4,
            "60 FPS settles parked nudge to 1.00 after 250+ ms");
        c.Near(LodTaaCompare.AdaptiveStillNudge, s240.CurrentNudge, 1e-4,
            "240 FPS settles parked nudge to 1.00 at the same real time");
        c.Near(1.0, s60.Stillness, 1e-4, "60 FPS stillness reaches 1.0 after 267+ ms");
        c.Near(1.0, s240.Stillness, 1e-4, "240 FPS stillness reaches 1.0 at the same real time");

        // Anchored-start-time linearity & mid-transition reversal check:
        // Step 50 ms to confirm (confirmation frame anchors ramp at t=0 without consuming its dt),
        // then +100 ms halfway down -> exact 0.375 sharpen and 0.750 nudge.
        LodTaaAdaptiveState mid = adp;
        for (int i = 0; i < 3; i++) // 50 ms at 60 FPS
            mid = mid.Step(live, historyUsable: true, cameraStill: true, dtSec: 1.0 / 60.0);
        c.True(mid.ConfirmedStop, "50 ms at 60 FPS confirms stop");
        c.Near(LodTaaCompare.AdaptiveMoveSharpen, mid.CurrentSharpen, 1e-5,
            "confirmation frame anchors sharpen ramp at 0.50 without prematurely consuming dt");
        c.Near(LodTaaCompare.AdaptiveMoveNudge, mid.CurrentNudge, 1e-5,
            "confirmation frame anchors parked-nudge ramp at 0.50 without prematurely consuming dt");
        for (int i = 0; i < 6; i++) // +100 ms -> exact half of 200 ms ramp
            mid = mid.Step(live, historyUsable: true, cameraStill: true, dtSec: 1.0 / 60.0);
        c.Near(0.375, mid.CurrentSharpen, 1e-4,
            "sharpen reaches exact 0.375 midpoint 100 ms after stop confirmation");
        c.Near(0.750, mid.CurrentNudge, 1e-4,
            "parked nudge reaches exact 0.750 midpoint 100 ms after stop confirmation");
        // Resume motion mid-ramp: nudge snaps back to 0.50 immediately; sharpen anchors then ramps over 50 ms
        LodTaaAdaptiveState rev0 = mid.Step(live, historyUsable: true, cameraStill: false, dtSec: 0.025);
        c.Eq(LodTaaCompare.AdaptiveMoveNudge, rev0.CurrentNudge,
            "resuming motion immediately restores moving nudge 0.50");
        c.Near(mid.CurrentSharpen, rev0.CurrentSharpen, 1e-5,
            "first motion frame anchors sharpen return smoothly without jumping");
        LodTaaAdaptiveState rev1 = rev0.Step(live, historyUsable: true, cameraStill: false, dtSec: 0.025);
        c.Near((mid.CurrentSharpen + LodTaaCompare.AdaptiveMoveSharpen) * 0.5, rev1.CurrentSharpen, 1e-4,
            "resuming motion mid-ramp reaches exact sharpen midpoint at 25 ms");
        LodTaaAdaptiveState rev2 = rev1.Step(live, historyUsable: true, cameraStill: false, dtSec: 0.025);
        c.Near(LodTaaCompare.AdaptiveMoveSharpen, rev2.CurrentSharpen, 1e-4,
            "sharpen completes return to 0.50 after 50 ms");

        // Zero-sharpen and zero-nudge user bypass invariants
        LodTaaDials noSharpen = live with { Sharpen = 0f };
        LodTaaAdaptiveState zeroSh = LodTaaAdaptiveState.CreateInitial(noSharpen);
        zeroSh = zeroSh.Step(noSharpen, historyUsable: true, cameraStill: true, dtSec: 0.1);
        c.Eq(0f, zeroSh.CurrentSharpen, "user sharpen=0 always bypasses sharpening in adaptive mode");
        LodTaaDials noNudge = live with { Nudge = 0f };
        LodTaaAdaptiveState zeroNu = LodTaaAdaptiveState.CreateInitial(noNudge);
        zeroNu = zeroNu.Step(noNudge, historyUsable: true, cameraStill: true, dtSec: 0.1);
        c.Eq(0f, zeroNu.CurrentNudge, "user nudge=0 always disables jitter in adaptive mode");

        // History invalidation resets adaptive state cleanly; non-finite/negative dt cannot produce NaN
        LodTaaAdaptiveState badDt = s60.Step(live, historyUsable: true, cameraStill: true, dtSec: double.NaN);
        c.True(float.IsFinite(badDt.CurrentSharpen) && float.IsFinite(badDt.CurrentNudge),
            "non-finite dt keeps adaptive dials finite");
        LodTaaAdaptiveState inv = s60.Step(live, historyUsable: false, cameraStill: true, dtSec: 0.016);
        c.Eq(0.0, inv.StillElapsedSec, "invalidated history resets adaptive stop clock");
        c.Eq(LodTaaCompare.AdaptiveMoveSharpen, inv.CurrentSharpen,
            "invalidated history restores moving sharpen");

        // Per-second camera stillness check detects slow creep at 240 FPS while tolerating idle float noise
        float[] id = new float[16];
        id[0] = id[5] = id[10] = id[15] = 1f;
        float[] tinyNoise = (float[])id.Clone();
        tinyNoise[0] += 1e-6f;
        c.True(LodTaaCompare.IsCameraStillPerSecond(2e-5, 0, 0, tinyNoise, id, 1.0 / 240.0),
            "idle float noise counts as still at 240 FPS");
        c.False(LodTaaCompare.IsCameraStillPerSecond(2e-4, 0, 0, id, id, 1.0 / 240.0),
            "slow 0.048 blocks/s creep at 240 FPS is detected as moving");

        // M4 time-scaling math: rate-consistent half-life across 30/60/120/240 FPS
        c.Eq((1f, 1f), LodTaaCompare.ComputeTimeScale(0.0), "zero dt falls back to 60 FPS identity");
        c.Eq((1f, 1f), LodTaaCompare.ComputeTimeScale(double.NaN), "NaN dt falls back to 60 FPS identity");
        c.Eq((1f, 1f), LodTaaCompare.ComputeTimeScale(-0.01), "negative dt falls back to 60 FPS identity");
        var (k240, r240) = LodTaaCompare.ComputeTimeScale(1.0 / 240.0);
        c.Near(0.25, k240, 1e-5, "240 FPS at 60 FPS anchor has timeScaleK = 0.25");
        c.Near(4.0, r240, 1e-4, "240 FPS at 60 FPS anchor has motionRateScale = 4.0");
        var (k240_120, r240_120) = LodTaaCompare.ComputeTimeScale(1.0 / 240.0, LodTaaCompare.ReferenceFps120);
        c.Near(0.50, k240_120, 1e-5, "240 FPS at 120 FPS anchor has timeScaleK = 0.50");
        c.Near(2.0, r240_120, 1e-4, "240 FPS at 120 FPS anchor has motionRateScale = 2.0");
        float baseFast = LodTaaCompare.AdaptiveMoveBlend * LodTaaMath.FastShare;
        float ref100ms = MathF.Pow(baseFast, 6);
        foreach (int fps in new[] { 30, 60, 120, 240 })
        {
            var (k, _) = LodTaaCompare.ComputeTimeScale(1.0 / fps);
            float perFrame = LodTaaCompare.ScaleTemporalShare(baseFast, k);
            int frames100ms = fps / 10;
            c.Near(ref100ms, MathF.Pow(perFrame, frames100ms), 1e-4,
                $"{fps} FPS fast-turn 100 ms retention matches 60 FPS reference");
        }
        float halfStep = LodTaaCompare.ScaleTemporalShare(0.92f, 0.5f);
        c.Near(0.92, halfStep * halfStep, 1e-5,
            "two half-interval time-scaled steps equal one full step");

        // Per-axis turn speed extraction ignores translation/eye offset and separates yaw vs pitch
        float[] v0 = new float[16];
        v0[0] = v0[5] = v0[10] = v0[15] = 1f;
        float[] vTranslated = (float[])v0.Clone();
        vTranslated[12] = 5f; vTranslated[13] = -1.7f; vTranslated[14] = -3f;
        c.Eq((0f, 0f), LodTaaCompare.ComputeTurnSpeedPxPerSec(vTranslated, v0, 935f, 1.0 / 60.0),
            "pure view-matrix translation/eye offset produces zero rotational speed");
        float ang = 0.01f;
        float ca = MathF.Cos(ang), sa = MathF.Sin(ang);
        // Pure yaw rotation: R=(ca,0,sa), U=(0,1,0), B=(-sa,0,ca)
        float[] vYaw = new float[16];
        vYaw[0] = ca; vYaw[8] = sa; vYaw[5] = 1f; vYaw[2] = -sa; vYaw[10] = ca; vYaw[15] = 1f;
        var (ySpd, pSpd) = LodTaaCompare.ComputeTurnSpeedPxPerSec(vYaw, v0, 1000f, 0.5);
        c.Near(MathF.Sin(ang) * 2000f, ySpd, 1e-3, "pure yaw reports exact horizontal screen speed");
        c.Near(0f, pSpd, 1e-6, "pure yaw reports zero vertical pitch speed");
        // Pure pitch rotation: R=(1,0,0), U=(0,ca,sa), B=(0,-sa,ca)
        float[] vPitch = new float[16];
        vPitch[0] = 1f; vPitch[5] = ca; vPitch[9] = sa; vPitch[6] = -sa; vPitch[10] = ca; vPitch[15] = 1f;
        var (ySpd2, pSpd2) = LodTaaCompare.ComputeTurnSpeedPxPerSec(vPitch, v0, 1000f, 0.5);
        c.Near(0f, ySpd2, 1e-6, "pure pitch reports zero horizontal yaw speed");
        c.Near(MathF.Sin(ang) * 2000f, pSpd2, 1e-3, "pure pitch reports exact vertical screen speed");

        // Per-axis hysteretic motion nudge (adaptive-motion-120): starts at 1.0/1.0, yaw steering
        // keeps Y at 1.0, hysteresis holds inside (8, 12) px/s, and user nudge=0 is preserved.
        LodTaaAdaptiveState mot = LodTaaAdaptiveState.CreateInitial(live, motionNudge: true);
        c.Eq(1f, mot.CurrentNudgeX, "motion nudge starts wide on X (1.0)");
        c.Eq(1f, mot.CurrentNudgeY, "motion nudge starts wide on Y (1.0)");
        // Strong yaw steering (30 px/s) with zero pitch: X narrows to 0.50, Y stays 1.00
        for (int i = 0; i < 30; i++)
            mot = mot.StepMotion(live, historyUsable: true, cameraStill: false, dtSec: 0.005, yawPxPerSec: 30f, pitchPxPerSec: 0f);
        c.Near(0.50, mot.CurrentNudgeX, 1e-4, "sustained yaw steering narrows X nudge to 0.50");
        c.Near(1.00, mot.CurrentNudgeY, 1e-4, "yaw steering keeps Y nudge at 1.00 for snow coverage");
        // Drop yaw speed into hysteresis deadband (10 px/s, between 8 and 12): X must stay at 0.50
        for (int i = 0; i < 30; i++)
            mot = mot.StepMotion(live, historyUsable: true, cameraStill: false, dtSec: 0.005, yawPxPerSec: 10f, pitchPxPerSec: 10f);
        c.Near(0.50, mot.CurrentNudgeX, 1e-4, "hysteresis keeps X narrow at 10 px/s");
        c.Near(1.00, mot.CurrentNudgeY, 1e-4, "hysteresis keeps Y wide at 10 px/s");
        // Slow down below 8 px/s: X widens smoothly back to 1.00
        for (int i = 0; i < 40; i++)
            mot = mot.StepMotion(live, historyUsable: true, cameraStill: false, dtSec: 0.005, yawPxPerSec: 0f, pitchPxPerSec: 0f);
        c.Near(1.00, mot.CurrentNudgeX, 1e-4, "stopping yaw widens X back to 1.00");
        LodTaaAdaptiveState motZero = LodTaaAdaptiveState.CreateInitial(noNudge, motionNudge: true)
            .StepMotion(noNudge, historyUsable: true, cameraStill: false, dtSec: 0.016, yawPxPerSec: 0f, pitchPxPerSec: 0f);
        c.Eq(0f, motZero.CurrentNudgeX, "user nudge=0 disables X jitter in adaptive-motion-120");
        c.Eq(0f, motZero.CurrentNudgeY, "user nudge=0 disables Y jitter in adaptive-motion-120");

        // Session-only custom sharpen targets for adaptive compare modes (.dltaa compare sharpen)
        LodTaaAdaptiveState shDial = LodTaaAdaptiveState.CreateInitial(LodTaaDials.Default, motionNudge: true, moveSharpen: 0.70f);
        c.Near(0.70f, shDial.CurrentSharpen, 1e-4f, "custom adaptive move sharpen initializes cleanly");
        shDial = shDial.StepMotion(LodTaaDials.Default, historyUsable: true, cameraStill: true, dtSec: 0.030,
            yawPxPerSec: 0f, pitchPxPerSec: 0f, moveSharpen: 0.70f, stillSharpen: 0.40f);
        shDial = shDial.StepMotion(LodTaaDials.Default, historyUsable: true, cameraStill: true, dtSec: 0.030,
            yawPxPerSec: 0f, pitchPxPerSec: 0f, moveSharpen: 0.70f, stillSharpen: 0.40f);
        shDial = shDial.StepMotion(LodTaaDials.Default, historyUsable: true, cameraStill: true, dtSec: 0.250,
            yawPxPerSec: 0f, pitchPxPerSec: 0f, moveSharpen: 0.70f, stillSharpen: 0.40f);
        c.Near(0.40f, shDial.CurrentSharpen, 1e-4f, "custom adaptive still sharpen settles to requested target");
        LodTaaDials zeroShLive = LodTaaDials.Default with { Sharpen = 0f };
        LodTaaAdaptiveState shZero = LodTaaAdaptiveState.CreateInitial(zeroShLive, motionNudge: true, moveSharpen: 0.70f);
        shZero = shZero.StepMotion(zeroShLive, historyUsable: true, cameraStill: false, dtSec: 0.050,
            yawPxPerSec: 0f, pitchPxPerSec: 0f, moveSharpen: 0.70f, stillSharpen: 0.40f);
        c.Eq(0f, shZero.CurrentSharpen, "user sharpen=0 still forces sharpening off even with custom compare sharpen");
    }

    static void Jitter(Check c)
    {
        var seen = new HashSet<(float, float)>();
        double sumX = 0, sumY = 0;
        bool inRange = true;
        for (long frame = 0; frame < LodTaaMath.JitterSamples; frame++)
        {
            (float x, float y) = LodTaaMath.JitterPixels(frame);
            inRange &= x >= -0.5f && x < 0.5f && y >= -0.5f && y < 0.5f;
            seen.Add((x, y));
            sumX += x;
            sumY += y;
        }
        c.True(inRange, "every nudge stays within half a pixel of the pixel centre");
        c.Eq(LodTaaMath.JitterSamples, seen.Count,
            "the nudge visits a different position every frame of its cycle");
        c.True(Math.Abs(sumX / LodTaaMath.JitterSamples) < 0.07
                && Math.Abs(sumY / LodTaaMath.JitterSamples) < 0.07,
            "and centres on the pixel, so blending cannot drift the image");
        c.Eq(LodTaaMath.JitterPixels(3), LodTaaMath.JitterPixels(3 + LodTaaMath.JitterSamples),
            "the pattern repeats with its period");
        c.Eq(LodTaaMath.JitterPixels(LodTaaMath.JitterSamples - 1), LodTaaMath.JitterPixels(-1),
            "and a negative frame number cannot index outside it");
    }

    static void AutomaticThresholds(Check c)
    {
        float scale = LodScreenScale.BlockScale(1080, YScale(60));
        int[] owner = LodAutoThresholds.Compute(scale, 1.5f, 320);
        c.SeqEq(new[] { 624, 1248, 2496, 4992, 9984, 19968 }, owner,
            "the owner's settings give a doubling sequence from 624 blocks");
        for (int level = 1; level <= LodWorld.MaxLevel; level++)
        {
            double columnBlocks = 1 << (level - 1);
            c.Near(1.5, columnBlocks * scale / owner[level - 1], 0.02,
                $"level {level - 1} hands over at 1.5 px on screen");
        }

        c.Eq(832, LodAutoThresholds.Compute(LodScreenScale.BlockScale(1440, YScale(60)), 1.5f, 320)[0],
            "rendering all 1440 rows moves L1 out to 832 blocks");
        c.True(LodAutoThresholds.Compute(LodScreenScale.BlockScale(1080, YScale(90)), 1.5f, 320)[0]
                < owner[0],
            "a wider field of view brings the levels in");

        int[] held = LodAutoThresholds.Compute(scale, 1.5f, 1000);
        c.True(held[0] >= 1000, "level 0 is held out past a far vanilla edge and its blend band");
        c.SeqEq(owner.Skip(1).ToArray(), held.Skip(1).ToArray(),
            "and every later level keeps its own on-screen size (owner, 2026-10-19)");
        int[] overtaken = LodAutoThresholds.Compute(scale, 1.5f, 1400);
        c.True(overtaken[0] >= 1400 && overtaken[1] > overtaken[0] && overtaken[2] == owner[2],
            "a vanilla edge past L2 moves L2 just beyond L1 and leaves the rest alone");

        c.Eq(LodWorld.MinDetailDistance, LodAutoThresholds.Compute(1f, 1.5f, 0)[0],
            "a degenerate scale cannot pull L1 below the configurable minimum");
        int[] huge = LodAutoThresholds.Compute(1e9f, 1.5f, 0);
        bool increasing = true, within = true;
        for (int i = 0; i < huge.Length; i++)
        {
            within &= huge[i] >= LodWorld.MinDetailDistance && huge[i] <= LodWorld.MaxLevelThreshold;
            if (i > 0) increasing &= huge[i] > huge[i - 1];
        }
        c.True(within && increasing,
            "an absurd scale still yields six ordered thresholds inside the allowed range");
        c.SeqEq(owner, LodAutoThresholds.Compute(scale, 1.5f, 320),
            "the same inputs always give the same thresholds");
        c.SeqEq(LodAutoThresholds.Compute(scale, LodAutoThresholds.MaxTargetPixels, 320),
            LodAutoThresholds.Compute(scale, 99f, 320), "the target is clamped to its range");

        // Quality (owner, 2026-11-03): level 0 out to 1 px, every later level still at 1.5 px.
        c.SeqEq(new[] { 928, 1248, 2496, 4992, 9984, 19968 },
            LodAutoThresholds.Compute(scale, 1.5f, 320, LodVisualSettings.QualityLevel0Pixels),
            "a finer level-0 size moves L1 alone, to where a block is 1 px");
        c.SeqEq(owner, LodAutoThresholds.Compute(scale, 1.5f, 320, 2f),
            "a level-0 size coarser than the target changes nothing");
        c.SeqEq(owner, LodAutoThresholds.Compute(scale, 1.5f, 320, LodVisualSettings.Level0FollowsTarget),
            "and following the target is the old sequence exactly");
        c.True(LodAutoThresholds.Compute(scale, 1.5f, 1000, 1f)[0] >= 1000,
            "the vanilla edge and band still hold level 0 out past a finer size");
    }

    static void Defaults(Check c)
    {
        var config = new VintageHorizonsConfig();
        c.True(config.DistantAntiAliasing, "distant anti-aliasing is on for a fresh install");
        c.True(config.AutoLodThresholds, "and so are automatic LOD thresholds");
        c.Eq(LodAutoThresholds.DefaultTargetPixels, config.LodTargetPixels,
            "aiming at the default on-screen size");
        c.Eq(LodTaaMath.DefaultReachPixels, config.TaaReachPixels,
            "anti-aliasing begins at the default reach unless the player says otherwise");
        // 0.4.61: the owner tuned these by eye in the settings tab on 2026-09-12 and asked for
        // them as the defaults. A change here changes what every fresh install looks like.
        c.True(LodTaaDials.Default == new LodTaaDials(2.5f, 0.5f, 1f, 0.97f, 0.99f, 2.25f),
            "the defaults are the owner's tuning: reach 2.5, nudge 0.5, sharpen 1, memory 0.97 "
            + "turning and 0.99 still, safety check 2.25");
        c.True(config.TaaBlend == LodTaaMath.DefaultFeedback
                && config.TaaStillBlend == LodTaaMath.DefaultStillFeedback
                && config.TaaNudge == LodTaaMath.DefaultNudge
                && config.TaaSharpen == LodTaaMath.DefaultSharpen
                && config.TaaClip == LodTaaMath.DefaultClip,
            "and every tuning dial starts at its default");
        c.True(LodVisualSettings.Default.DistantAntiAliasing, "the Defaults button keeps it on");
        c.True(LodVisualSettings.Quality.DistantAntiAliasing
                && LodVisualSettings.Balanced.DistantAntiAliasing,
            "so do Quality and Balanced");
        c.True(LodVisualSettings.Quality == LodVisualSettings.Default,
            "Quality is the fresh-install visual set");
        c.True(LodVisualSettings.Quality.FarBiomeColours,
            "Quality has Far Biome Colors, measured at 0.05 ms or less (owner, 2026-11-03)");
        c.False(LodVisualSettings.Performance.DistantAntiAliasing,
            "and Performance gives it up with everything else optional");
    }

    static string Asset(string folder, string file) => File.ReadAllText(Path.Combine(
        GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", folder, file))
        .Replace("\r\n", "\n");

    static string Source(params string[] parts) => File.ReadAllText(Path.Combine(
        new[] { GameAssemblies.RepoRoot, "VintageHorizons", "src" }.Concat(parts).ToArray()));

    static void ShaderWiring(Check c)
    {
        string body = Asset("shaderincludes", "lodterrainbody.vsh");
        int surface = body.IndexOf("#include lodvertexsurface.vsh", StringComparison.Ordinal);
        int nudge = body.IndexOf("gl_Position.xy += vec2(vhTaaJitterX, vhTaaJitterY)",
            StringComparison.Ordinal);
        c.True(surface >= 0 && nudge > surface,
            "the terrain body nudges the finished position, after the shared surface code sets it");
        c.True(body.Contains("vhTaaBlockScale / gl_Position.w", StringComparison.Ordinal)
                && body.Contains("(vhTaaStartPixels - vhBlockPixels)", StringComparison.Ordinal),
            "and only in proportion to how small a block is on screen at that vertex");

        foreach (string shared in new[] { "lodvertexsurface.vsh", "lodwaterbody.vsh" })
        {
            c.False(Asset("shaderincludes", shared).Contains("vhTaa", StringComparison.Ordinal),
                $"{shared} carries no nudge: water shares it and is never blended, so it would wobble");
        }

        // The declarations do live in the shared inputs, and must. The engine's Uniform(name, ...)
        // indexes a dictionary built by matching the uniform declarations in a program's source,
        // so an upload naming a uniform the program never declared throws - and the water
        // programs receive the same frame uploads as the terrain. The first build of this put the
        // declarations in the terrain body alone, which would have thrown in every water pass.
        string inputs = Asset("shaderincludes", "lodvertexinputs.vsh");
        string rendererSource = Source("Render", "LodTerrainRenderer.cs");
        string[] uploaded = System.Text.RegularExpressions.Regex
            .Matches(rendererSource, @"prog\.Uniform\(""(?<name>vhTaa\w+)""")
            .Select(match => match.Groups["name"].Value)
            .Distinct()
            .ToArray();
        c.Eq(5, uploaded.Length, "the frame upload sets all five nudge uniforms");
        foreach (string name in uploaded)
        {
            c.True(inputs.Contains($"uniform float {name};", StringComparison.Ordinal),
                $"{name} is declared in the vertex inputs every frame-uniform program shares");
        }
        c.False(inputs.Contains("gl_Position.xy += vec2(vhTaaJitterX", StringComparison.Ordinal),
            "and the shared inputs only declare them; the nudge is the terrain body's alone");

        string resolve = Asset("shaders", "lodtaaresolve.fsh");
        string composite = Asset("shaders", "lodtaacomposite.fsh");
        c.True(resolve.Contains("bool ours = depth < before;", StringComparison.Ordinal),
            "the resolve blends the pixels cached terrain drew this frame");
        c.True(resolve.Contains("bool sky = !ours && before >= 1.0;", StringComparison.Ordinal),
            "0.4.58: and the sky beside them, so the terrain's edge against the sky is averaged too");
        c.False(resolve.Contains("storedDepth", StringComparison.Ordinal),
            "0.4.58: without a per-pixel depth test - the nudge swaps a tree top for the ground "
            + "behind it in about one distant pixel in five, and refusing their history made the "
            + "image jitter with the camera still");
        c.True(resolve.Contains("abs(texelFetch(history, previousTexel, 0).a) >= 1.0",
                StringComparison.Ordinal),
            "history is taken only from cached terrain or sky, never from vanilla terrain or a "
            + "creature, which would leave a trail behind anything that moves");
        c.True(resolve.Contains("vec3 stored = max(HistoryCatmullRom(previousUv, vec2(size)), vec3(0.0));",
                StringComparison.Ordinal),
            "0.4.59: history is re-sampled by Catmull-Rom; bilinear filtering softened it a little "
            + "every frame of a turn and that built up into a smear");
        c.True(resolve.Contains("vec3 boxLo = max(lo, mean - clipWidth * deviation);", StringComparison.Ordinal)
                && resolve.Contains("vec3 boxHi = min(hi, mean + clipWidth * deviation);", StringComparison.Ordinal),
            "0.4.59: the safety check uses the typical colours around a pixel, never wider than "
            + "those present; on snow the full range let nearly any history through");
        c.True(resolve.Contains("vec3 previous = mix(stored, ClipToBox(stored, boxLo, boxHi), moving);",
                StringComparison.Ordinal),
            "the check holds history while anything moves and lets it settle once still");
        c.True(resolve.Contains("float moving = max(1.0 - stillness,", StringComparison.Ordinal),
            "0.4.59: and still means the whole camera, eased in, not just this pixel's ground");
        int expAt = resolve.IndexOf("temporalShare = exp2(timeScaleK * log2(temporalShare));", StringComparison.Ordinal);
        int spatialAt = resolve.IndexOf("float share = temporalShare * clamp(2.0 * ramp, 0.0, 1.0);", StringComparison.Ordinal);
        c.True(resolve.Contains("if (adaptiveFlags == 0)", StringComparison.Ordinal)
                && resolve.Contains("result = mix(current, previous, share);", StringComparison.Ordinal),
            "current/trial/adaptive (adaptiveFlags == 0) preserves the exact legacy blend expression");
        c.True(resolve.Contains("(adaptiveFlags & 1) != 0", StringComparison.Ordinal)
                && resolve.Contains("(adaptiveFlags & 2) != 0", StringComparison.Ordinal)
                && resolve.Contains("(adaptiveFlags & 4) != 0", StringComparison.Ordinal)
                && resolve.Contains("(adaptiveFlags & 8) != 0", StringComparison.Ordinal)
                && resolve.Contains("(adaptiveFlags & 16) != 0", StringComparison.Ordinal),
            "M4+rigid+motion+probe splits time-scaling (bit 0), RoundHalf (bit 1), rigid clip (bit 2), motion-rigid (bit 3) and disocclusion probe (bit 4)");
        c.True(resolve.Contains("float parallaxPx = length(cameraDelta) * blockScale / vz;", StringComparison.Ordinal)
                && resolve.Contains("vec4 rotationClip = previousClip", StringComparison.Ordinal)
                && resolve.Contains("invView[3].xyz + cameraDelta", StringComparison.Ordinal)
                && resolve.Contains("clipFactor = max(smoothstep(0.25, 1.0, parallaxPx), edgeGuard);", StringComparison.Ordinal)
                && resolve.Contains("int probeCount = min(18, 2 + int(ceil(8.0 * parallaxPx)));", StringComparison.Ordinal)
                && resolve.Contains("invZTap > 1.05 * invZRef", StringComparison.Ordinal)
                && resolve.Contains("stored = clamp(stored, max(hMin, vec3(0.0)), max(hMax, vec3(0.0)));", StringComparison.Ordinal)
                && resolve.Contains("bool rigidOwned = rigidClip && ours && ramp > 0.0 && historyValid == 1;", StringComparison.Ordinal)
                && resolve.Contains("if (neighbourBefore < 1.0) neighbour = current;", StringComparison.Ordinal)
                && resolve.Contains("if (texelFetch(history, tap, 0).a == 0.0)", StringComparison.Ordinal),
            "rigid, motion-rigid and probe paths keep legacy rigid clip, projective parallax, contiguous slope-aware depth probe, 2x2 anti-ringing clamp, vanilla box exclusion and 4x4 footprint guard");
        c.True(resolve.Contains("float temporalShare = mix(stillFeedback, feedback, moving)", StringComparison.Ordinal)
                && expAt > 0 && spatialAt > expAt,
            "0.4.58+M4: history reaches full share over the first half of the ramp, and spatial ramp stays outside exp2 time scaling");
        c.True(resolve.Contains("float RoundHalf(float x, uint hash)", StringComparison.Ordinal)
                && resolve.Contains("uint remainder = b & 8191u;", StringComparison.Ordinal),
            "M4: resolve includes bit-exact GLSL 3.30 stochastic half-float rounding");
        c.False(resolve.Contains("sharpenLobe", StringComparison.Ordinal),
            "0.4.59: sharpening never reaches the history, so it cannot build up frame on frame");
        c.True(composite.Contains("vec3 lobe = -amount * (sharpenLobe * ramp);", StringComparison.Ordinal),
            "the composite sharpens, adaptively and only as far as the ramp reaches");
        c.True(composite.Contains("float ramp = abs(value.a) - 1.0;", StringComparison.Ordinal)
                && composite.Contains("if (ramp <= 0.0) discard;", StringComparison.Ordinal),
            "the composite leaves vanilla pixels and everything outside the ramp exactly as drawn");

        // Every uniform and sampler the two passes are handed must be declared by their shader,
        // for the same reason as the frame uploads above.
        string taa = Source("Render", "LodTerrainRenderer.Taa.cs");
        foreach ((string pass, string shader) in new[] { ("resolve", resolve), ("composite", composite) })
        {
            string[] names = System.Text.RegularExpressions.Regex
                .Matches(taa, pass + @"\.(?:Uniform|UniformMatrix|BindTexture2D)\(""(?<name>\w+)""")
                .Select(match => match.Groups["name"].Value)
                .Distinct()
                .ToArray();
            string[] missing = names
                .Where(name => !System.Text.RegularExpressions.Regex.IsMatch(shader,
                    @"uniform\s+\w+\s+" + name + @"\s*;"))
                .ToArray();
            c.True(names.Length > 0 && missing.Length == 0,
                $"every uniform the {pass} pass is handed is declared by its shader"
                + (missing.Length > 0 ? " (missing: " + string.Join(", ", missing) + ")" : ""));
        }
    }

    static void RendererWiring(Check c)
    {
        string renderer = Source("Render", "LodTerrainRenderer.cs");
        string taa = Source("Render", "LodTerrainRenderer.Taa.cs");
        string mod = Source("VintageHorizonsModSystem.cs");

        int begin = renderer.IndexOf("BeginTaaFrame();", StringComparison.Ordinal);
        int pyramid = begin < 0 ? -1
            : renderer.IndexOf("BuildDepthPyramid();", begin, StringComparison.Ordinal);
        int water = renderer.IndexOf("renderPaths.DrawWater();", StringComparison.Ordinal);
        int resolve = renderer.IndexOf("ResolveTaa();", StringComparison.Ordinal);
        c.True(begin >= 0 && pyramid > begin,
            "the before-terrain depth snapshot is taken before a single cached draw");
        c.True(water >= 0 && resolve > water,
            "and the resolve runs after thin cover, which the terrain program also nudged");
        c.True(renderer.Contains(
                "prog.Uniform(\"vhTaaStartPixels\", LodTaaMath.NudgeStartPixels(taaReachNow));",
                StringComparison.Ordinal)
            && renderer.Contains(
                "prog.Uniform(\"vhTaaFullPixels\", LodTaaMath.FullPixels(taaReachNow));",
                StringComparison.Ordinal)
            && taa.Contains("resolve.Uniform(\"startPixels\", taaReachNow);", StringComparison.Ordinal)
            && taa.Contains("resolve.Uniform(\"fullPixels\", LodTaaMath.FullPixels(taaReachNow));",
                StringComparison.Ordinal),
            "the nudge and the blend are both derived from the one reach in force");
        c.True(taa.Contains("taaJitterX = 2f * x * taaFrameNudgeX / taaWidth;", StringComparison.Ordinal)
                && taa.Contains("taaJitterY = 2f * y * taaFrameNudgeY / taaHeight;", StringComparison.Ordinal),
            "the effective frame X/Y nudge scales how far terrain moves each frame");
        c.True(taa.Contains("LodTaaCommitState.Pending pending = taaCommit.Prepare(", StringComparison.Ordinal)
                && taa.Contains("if (!taaCommit.TryCommit(in pending, drawSucceeded, restoreSucceeded))", StringComparison.Ordinal),
            "stillness, phase and history commit transactionally only after both draw and restore succeed");
        int formatStart = taa.IndexOf("public string FormatDistantAntiAliasingStatus()", StringComparison.Ordinal);
        int describeStart = taa.IndexOf("public string DescribeDistantAntiAliasing()", StringComparison.Ordinal);
        string formatBody = formatStart >= 0 && describeStart > formatStart
            ? taa[formatStart..describeStart] : "";
        c.True(formatBody.Length > 0 && !formatBody.Contains("RequestTiming(", StringComparison.Ordinal),
            "print-only TAA status formatting never arms delayed GPU timers");
        c.True(describeStart > 0 && taa[describeStart..].Contains("gpuTelemetry.RequestTiming();", StringComparison.Ordinal),
            "bare .dltaa still arms delayed GPU timers on demand");
        c.True(renderer.Contains("LodHitchMarks.EnterPart(HitchLodBetween, HitchLodTaa, timeGpu: false);",
                StringComparison.Ordinal),
            "outer HitchLodTaa scope is CPU-only so GPU spans bracket only resolve/composite draws");
        c.True(taa.Contains("LodFrameCapture.BeginGpu(HitchLodTaaCopy);", StringComparison.Ordinal)
                && taa.Contains("LodFrameCapture.BeginGpu(HitchLodTaa);", StringComparison.Ordinal),
            "capture GPU spans tightly bracket the depth snapshot and resolve/composite draws");
        c.True(taa.Contains("resolve.Uniform(\"frameSeed\", (shaderFlags & LodTaaCompare.AdaptiveFlagRoundHalf) != 0",
                StringComparison.Ordinal)
                && taa.Contains("? (int)(taaCommit.FramesResolved & 0x7FFFFFFF) : 0);", StringComparison.Ordinal),
            "M4 frameSeed advances monotonically from FramesResolved whenever RoundHalf is enabled");
        int compareStart = mod.IndexOf("if (mode.Equals(\"compare\", StringComparison.OrdinalIgnoreCase))", StringComparison.Ordinal);
        int compareEnd = compareStart >= 0 ? mod.IndexOf("else if (mode.Equals(\"on\"", compareStart, StringComparison.Ordinal) : -1;
        string compareBlock = compareStart >= 0 && compareEnd > compareStart ? mod[compareStart..compareEnd] : "";
        c.True(compareBlock.Contains("FormatDistantAntiAliasingStatus()", StringComparison.Ordinal)
                && !compareBlock.Contains("DescribeDistantAntiAliasing()", StringComparison.Ordinal)
                && !compareBlock.Contains("SaveConfig()", StringComparison.Ordinal),
            ".dltaa compare uses timer-free status formatting and never saves trial values to disk");
        int leaveStart = mod.IndexOf("void OnLeaveWorld()", StringComparison.Ordinal);
        int leaveEnd = leaveStart >= 0 ? mod.IndexOf("void ClearFruitLooks()", leaveStart, StringComparison.Ordinal) : -1;
        string leaveBlock = leaveStart >= 0 && leaveEnd > leaveStart ? mod[leaveStart..leaveEnd] : "";
        c.True(leaveBlock.Contains("renderer.ClearTaaCompareOverride();", StringComparison.Ordinal),
            "ordinary world exit (OnLeaveWorld) clears any active session comparison override");
        c.True(taa.Contains("GL.ColorMask(true, true, true, false);", StringComparison.Ordinal),
            "the composite never writes alpha");
        c.True(renderer.Contains("UpdateAutoThresholds();", StringComparison.Ordinal),
            "automatic thresholds are re-evaluated every prepared frame");
        c.True(mod.Contains("if (!renderer.AutoLodThresholds)", StringComparison.Ordinal),
            "saving with automatic thresholds on keeps the player's own distances in the file");
        foreach ((string saved, string live) in new[]
        {
            ("TaaReachPixels", "TaaReachPixels"), ("TaaBlend", "TaaFeedback"),
            ("TaaStillBlend", "TaaStillFeedback"), ("TaaNudge", "TaaNudge"),
            ("TaaSharpen", "TaaSharpen"), ("TaaClip", "TaaClip"),
        })
        {
            c.True(mod.Contains($"renderer.{live} = config.{saved};", StringComparison.Ordinal)
                    && mod.Contains($"config.{saved} = renderer.{live};", StringComparison.Ordinal),
                $"{saved} is restored at startup and saved with everything else");
        }
    }

    /// <summary>0.4.60: the settings window's Anti-Aliasing tab, asked for to tune by eye.</summary>
    static void SettingsWindow(Check c)
    {
        // Each slider spans exactly its dial's range and every default lands on one of its
        // steps, so opening the window and saving without touching anything changes nothing.
        var expected = new (string Key, float Min, float Max, float Default)[]
        {
            ("taa-reach", LodTaaMath.MinReachPixels, LodTaaMath.MaxReachPixels, LodTaaMath.DefaultReachPixels),
            ("taa-nudge", 0f, 1f, LodTaaMath.DefaultNudge),
            ("taa-sharpen", 0f, 1f, LodTaaMath.DefaultSharpen),
            ("taa-blend", 0f, LodTaaMath.MaxFeedback, LodTaaMath.DefaultFeedback),
            ("taa-still", 0f, LodTaaMath.MaxStillFeedback, LodTaaMath.DefaultStillFeedback),
            ("taa-clip", LodTaaMath.MinClip, LodTaaMath.MaxClip, LodTaaMath.DefaultClip),
        };
        c.Eq(expected.Length, LodTaaSliders.All.Length, "the Anti-Aliasing tab has one slider per dial");
        LodTaaDials defaults = LodTaaDials.Default;
        foreach ((string key, float min, float max, float fallback) in expected)
        {
            LodTaaSliders.Row row = Array.Find(LodTaaSliders.All, r => r.Key == key);
            bool found = row.Key == key;
            c.True(found && Math.Abs(row.FromSlider(row.Min) - min) < 1e-5f
                    && Math.Abs(row.FromSlider(row.Max) - max) < 1e-5f,
                $"{key} spans exactly its dial's range");
            int slot = found ? row.ToSlider(fallback) : -1;
            c.True(found && (slot - row.Min) % row.Step == 0
                    && Math.Abs(row.FromSlider(slot) - fallback) < 1e-5f
                    && Math.Abs(row.Read(defaults) - fallback) < 1e-6f,
                $"{key}'s default lands on one of its steps");

            float moved = found ? row.FromSlider(row.Min + row.Step) : 0f;
            LodTaaDials written = found ? row.Write(defaults, moved) : defaults;
            bool othersKept = LodTaaSliders.All.Where(other => other.Key != key)
                .All(other => other.Read(written) == other.Read(defaults));
            c.True(found && Math.Abs(row.Read(written) - moved) < 1e-6f && othersKept,
                $"{key} moves its own dial and no other");
        }

        string dialog = Source("Gui", "VintageHorizonsConfigDialog.cs");
        string mod = Source("VintageHorizonsModSystem.cs");
        c.True(dialog.Contains("taa.Preview(pendingTaa, pendingShowTaa);", StringComparison.Ordinal),
            "a slider shows its effect at once, so it can be judged by eye");
        c.True(dialog.Contains("if (!saved) taa.Preview(taa.Initial, taa.ShowInitial);",
                StringComparison.Ordinal),
            "and Cancel, or closing the window, puts back what was in force when it opened");
        c.True(dialog.Contains(
                "save(pendingThresholds, pendingAutomatic, pendingFarCap, pendingLoadWhilePaused,",
                StringComparison.Ordinal),
            "Save keeps them with every other setting");
        c.True(mod.Contains("renderer.TaaDials = taaDials;", StringComparison.Ordinal)
                && mod.Contains("WriteTaaDials(taaDials);", StringComparison.Ordinal),
            "and they reach the renderer, or the file while another LOD mod is drawing");
    }
}
