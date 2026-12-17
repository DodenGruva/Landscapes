# Distant anti-aliasing with a fixed performance budget

**Proposed implementation plan · 2026-12-16 · 0.5.5-dev.25 · source checkpoint `06a236c` (revised after 3-AI design audit)**

**Player goal.** Keep fine branches, snow lines and stepped hills readable while walking or
turning. When the camera stops, the picture should settle quickly without sparkling, growing a
bright outline or visibly changing focus. Get as close as possible to a densely sampled reference
without a noticeable change in frame rate or smoothness. The player should be able to leave the
settings alone.

**Recommendation.** Keep the existing terrain pass, depth copy, two history textures and two
full-screen draws. Start with a better match between the strength of sharpening and the amount
of detail lost in motion. Then test sample placement, the time for which older images contribute,
and how quickly to discard stale color. Keep each improvement only if it beats the best cheaper
option. Stop early if a simple change wins.

**Scope.** This is a plan for the mod's distant terrain. All new commands, numerical thresholds
and implementation details below are proposals. The working limit is **at most 0.10 ms of
additional GPU time at the 95th percentile** on the reference PC at 1920 × 1080 rendered,
with independent checks for total frame time and hitches. Aim for zero overhead. The limit
applies to the whole change. It is neither an estimate nor a separate allowance for each step.

**How to use this plan.** Start with the [evidence](#1-what-we-know) and
[acceptance rules](#2-rules-for-accepting-a-change). Build the
[comparison tools](#3-establish-the-test-and-comparison-tools-first) and establish the
[cost baseline](#5-measure-the-full-cost) before running the
[experiments](#4-implement-one-independently-measurable-change-at-a-time).
The [implementation map](#6-implementation-map-and-regression-coverage) lists the integration
points. The [milestones](#7-delivery-order-and-rollback) summarize the decisions and rollback.

## 1. What we know

### How the image is made today

| Step | Current behavior | Consequence for this work |
|---|---|---|
| Before drawing cached terrain | Snapshot the depth left by the game. Compute block size from actual render height and projection. Raise Reach when needed to cover the vanilla edge, up to the existing cap. | Measure effective Reach. A smaller saved number may leave the image unchanged. |
| Draw cached ground and opaque cutout foliage | Move the projected vertices of opaque terrain and opaque cutout foliage by a fraction of a pixel. Repeat eight Halton positions in bases 2 and 3. Nudge 0.50 halves each offset. Default OIT water and translucent thin cover submit later unjittered (`lodwaterbody.vsh`); the optional explicit opaque water path blends color without depth writes. | A long memory can average the same eight positions many times. Wider sampling and a longer sequence have different effects. Test opaque foliage, translucent cover, default OIT and explicit opaque water separately. |
| Identify pixels | Depth nearer than the snapshot belongs to cached geometry. Sky beside it may participate. Other pixels retain the game's image. | Test the outline of the sky and the edge of vanilla terrain separately. |
| Reproject and blend | Find the previous screen position from depth, camera displacement and matrices. Check the nearest history texel's kind, reconstruct color with nine linear Catmull–Rom fetches and constrain it using local 3 × 3 colors while moving. Unowned pixels store original RGB with zero alpha. | Reuse motion, mean, deviation, extrema and the existing color samples. Nearest-kind validation does not certify every neighboring filter tap, and vanilla neighbors can widen the 3 × 3 box or leak into reconstruction. |
| Settle | Whole-camera stillness checks per-frame thresholds (`StillStepBlocks`, `StillTurn`) and ramps over `StillEaseFrames = 16`. Per-pixel motion also affects blending. Motion of 8 pixels per frame or more retains 85% (`fastShare`) of moving memory per frame at full reach. | `StillEaseFrames` lasts 67 ms at 240 FPS versus 267 ms at 60 FPS; per-frame stillness tolerances shift 8× across 30–240 FPS; per-frame `fastShare` shrinks fast-turn half-life from ~70 ms at 30 FPS to ~16 ms at 240 FPS. The camera can stop while history still carries blur. |
| Composite | Sharpen the displayed color using four `texelFetch` neighbors and local contrast. The user sets its maximum strength. Preserve primary alpha. Default OIT water and translucent cover are drawn later. | Contrast adaptation already exists. Neighbor alphas are already fetched (unused). Test whether adapting the maximum over time helps. Never feed sharpened color back into history. |

The [original investigation](../sessions/SESSION_86.md) found that the old depth rejection
test could invalidate history on the very edges that needed it most. A nudge can legitimately
alternate a pixel between a treetop and the ground behind it. Keep the protections in
[architecture decision 34](../ARCHITECTURE.md) and [G174–G178](../GOTCHAS.md).
The distinction between accumulating samples and deciding when they are trustworthy is also
covered by [Yang, Liu and Salvi's survey of temporal AA](https://research.nvidia.com/labs/rtr/publication/yang2020survey/).

### Starting evidence, repeated on dev.25

The offline OpenGL study ran the production resolve and composite shaders on an RX 9070 XT.
It translated a previously recorded terrain image at three scales, plus synthetic snow, foliage
and ridge patterns. A 16 × 16 grid of samples per output pixel supplied the reference. Each
trial lasted 400 frames, with movement for 72 frames followed by a stop. No game ran.

| Control | Reach | Nudge | Sharpen | Turning memory | Still memory | Smear guard |
|---|---:|---:|---:|---:|---:|---:|
| A · settings at the original study | 19.5 | 0.50 | 1.00 | 0.97 | 0.99 | 2.25 |
| B · two-setting trial | 19.5 | 0.50 | 0.50 | 0.92 | 0.99 | 2.25 |
| C · exploratory stop response | 19.5 | 0.50 moving, 1.00 stopped | 0.50 easing toward 0.15 | 0.92 | 0.99 | 2.25 |

A is a recorded profile. The factory Reach is **2.5**. At the primary target (1920 × 1080 rendered,
60° vertical FOV, 256-block vanilla view distance, `blockScale ≈ 935.3`), `LodTaaMath.SeamReach`
raises factory Reach 2.5 to about **12.2 px** (full strength from ~154 blocks forward view depth,
subject to the 0.6 depth share and 32 px cap), so A's 19.5 px (which matches `SeamReach` at a
160-block view distance) behaves identically to factory 2.5 px on cached terrain there; A differs
from factory and B only in Sharpen and turning memory at that target. Still test the untouched
factory profile and the actual profile in use at test time, and test partial-Reach ramp behavior
separately. Never reset a player's configuration to obtain A. In C, the nudge changed on the first
stopped frame. Sharpen followed `0.15 + 0.35 × 0.99^n` after `n` stopped frames. It was an offline
experiment.

| Observation | A | B | C | Interpretation |
|---|---:|---:|---:|---|
| Captured terrain, very slow movement, change in error | 2.12 | 1.90 | 1.90 | B reduced this shimmer proxy by about 10%. |
| Captured terrain, pan, change in error | 7.41 | 5.00 | 5.00 | B reduced the proxy by about 33%. |
| Captured terrain, pan, reference edge contrast | 92% | 79% | 79% | B lost some real edge contrast. |
| Synthetic patterns, pan, reference edge contrast | 59% | 67% | 67% | The same setting helped a different subject. |
| Captured terrain, settled after a pan, image error | 20.43 | 7.92 | 3.66 | C is promising once settled. |
| Synthetic patterns, frames 9–24 after a pan stops, change in error | 1.16 | 1.01 | 1.29 | C made the transition less stable. Do not ship it as tested. |

Errors are root mean square differences in luminance on a 0–255 scale. Edge contrast is
measured along reference gradients. Values above 100% can indicate exaggerated edges.
The quoted percentages are changes in a metric, not percentages of shimmer that a person
will see. The original `measure.py` harness also has structural limits: it translates a 2D image
(omitting perspective, visibility changes, leaf animation, lighting, incoming meshes and final
filtering), synthesizes depth through color attachments, skips stopped frames 1–8, lacks the
production primary alpha mask, uses constant full-Reach depth, and couples starting sample `phase`
to initial scene translation (`phase × (0.13, 0.33)`). No timing conclusion follows from the
study. The older 100 µs resolve/composite and 25 µs depth-copy figures are **separate** p95 values
from an earlier build. Measure a new same-frame baseline.

## 2. Rules for accepting a change

Use the following provisional gates before looking at new results. If an initial repeat of the
same test is noisier than a gate, improve the measurement or mark the result inconclusive.
Do not relax the threshold after seeing a preferred result.

| Area | Proposed decision rule |
|---|---|
| Visual stability | On held-out terrain pans, retain at least 80% of B's reduction in temporal error versus A wherever B improves it. Compute gates from unrounded baseline measurements (using the published rounded values gives 5.482 for pan and 1.944 for creep). Check slow motion separately. |
| Detail and color | Aim for 85–110% reference contrast on the captured pan and at least B's performance on the synthetic pan. Where neither control reaches the target, reduce the distance to 100% without introducing halos. Track actual line survival and maximum per-channel residual (luminance alone can conceal saturated color leakage). |
| After stopping | Preserve legacy frames 9–24 and evaluate the full first 250 ms, including the moving-to-stopped boundary (inspect frames 1–8 individually): no repeatable increase above 5% versus B in temporal error. Compare settled results at matching elapsed times and complete sequence cycles (never raw frame indices across frame rates). Report **pre-composite resolved history RMSE** separately from **post-composite displayed RMSE**: any claimed history/settling improvement must improve pre-composite history RMSE by at least 10% relative to B at identical sharpening so lowering Sharpen alone cannot win the gate. Use `composite(reference)` at matched sharpening as a diagnostic. |
| Ghosting | No new visible trail, double edge or colored fringe. On a controlled reveal, freeze a common settled noise floor before testing (a noisier candidate must not earn an easier threshold). Duration and peak of stale color must be no worse than B within measurement precision; report non-recovery explicitly. |
| Ownership and safety | Zero unintended writes to vanilla pixels, primary alpha or depth. No new holes, water wobble, GL errors, stale-world history or shader failures. One reproducible failure blocks the candidate. |
| GPU | On each primary scene, paired increase in cumulative same-frame p95 AA time (`depth blit + resolve/composite`) at most 100 µs versus A, also compare to B. No shifting cost into terrain, culling or a later pass. |
| Whole frame | Target at most 1% increase in median frame time and 2% in p95 and p99 versus A, within repeatability. No new recurring hitch or drop in 1% lows beyond the corresponding frame-time tolerance. |
| Resources | No extra production draw, depth copy, full-resolution buffer, readback, wait or steady-state managed allocation. Default play must keep diagnostic timers dormant. |
| Human acceptance | The owner can identify a worthwhile improvement in motion or when stopped without a distracting loss in the other. A measured win alone cannot settle a visual tradeoff. |

For the stability rule, if A has error `a` and B has smaller error `b`, the upper bound is
`a - 0.8 × (a - b)`. Where B is worse, aim to match A. For near-zero values use the measured
repeatability floor and absolute differences. Specify reproduction tolerances, percentile
convention and reference-convergence tolerances before evaluating candidates. Report each subject
and motion separately. Do not average a failing treeline into a large area of calm sky.

A is the cost comparison. B is the low-complexity alternative. Compare every new variant to
both, and to the last accepted step. If B wins overall, present it for a defaults decision and
stop. If nothing clears the gates, retain current behavior and report the specific conflict.

## 3. Establish the test and comparison tools first

### Checkpoint 0 · Reproducible offline evidence

1. Start from the local study under `.testdata/aa-study/` where available. Its files and terrain
   capture are private, optional inputs. Build a self-contained synthetic test in a proposed
   `scripts/taa-check.py` using the hidden OpenGL helper in
   [rain-curtain-check.py](../../scripts/rain-curtain-check.py). A clean checkout must be able
   to run the synthetic cases. Do not commit captures, user settings or local paths.
2. Load the actual vertex and fragment pairs from the mod. Use two RGBA16F histories with
   linear filtering and edge clamping. For production framebuffer parity, use an actual depth
   attachment, a matching-format depth blit, raw depth sampling (explicitly disabling depth
   comparison, unlike `rain-curtain-check.py:158–166`'s shadow format and matching
   `LodTerrainRenderer.WaterRepair.cs:147–158`), a nontrivial primary alpha sentinel, depth
   equality checks, geometry spanning the partial Reach ramp, and the original color under
   discarded fragments. Exercise the production uniform values and verify the harness matches
   the C# offsets and motion thresholds.
3. Preserve the legacy 128 × 96 translation path for reproducing the published A/B/C table. In
   the new harness, add deterministic perspective scenes with two depth layers, a foreground
   occluder, a diagonal skyline, one-pixel and subpixel snow shelves, cutout branches, a hard
   vanilla boundary and a sudden lighting change. Add constant-field steps (both directions,
   multiple brightness levels) and slow stationary luminance ramps on actual RGBA16F GPU storage
   at 60 and 240 FPS to measure FP16 latching, residual bias and ripple independently. Add real
   camera-matrix fixtures (creep, diagonal rotation, walking, idle noise, intermittent mouse
   counts and alternating frame intervals) and saturated-foreground contamination fixtures
   isolating reconstruction, 3 × 3 variance clipping and sharpening. Render a dense independent
   reference from the same scene at each camera pose and verify convergence on a subset with
   twice as many samples per axis.
4. Separate tuning and evaluation, and **decouple `phase` from initial scene position** (unlike
   `measure.py:113–121`, which binds both together). Compare candidates on identical scene
   coordinates across every starting phase. Freeze different camera paths, origins, starting
   phases, leaf masks, line widths and edge angles for the final evaluation. Keep identical
   inputs across variants. Include a negative control that deliberately blurs the scene and
   another that over-sharpens it. The scoring must catch both.
5. Record per-scene CSV or JSON with build identifier, shader hashes, settings, dimensions,
   frame interval, motion, sample phase, reference method, validity mask and all scores. Save
   native-pixel crops and short sequences around start, stop and reveal for visual review.
   Keep all output local. GPU readback is permitted only in this offline measurement path.
6. Run the original and new fixtures on both supported offline check installations. A missing
   optional capture must show as skipped. A missing shader, blank draw, invalid float or wrong
   ownership mask is a failure.

**Scoring.** Report **pre-composite resolved history RMSE** separately from **post-composite
displayed RMSE** and temporal error. For a pixel at time `t`, let
`e(t) = displayed luminance − reference luminance`. Calculate RMS of `e(t)` for displayed image
error and RMS of `e(t) − e(t−1)` for the original temporal measure, plus maximum per-channel
residual (so saturated color leakage cannot hide in luminance). Also follow the same surface
between frames using the fixture's known motion; exclude newly revealed pixels from that aligned
score and score their recovery separately against a frozen common noise floor. Compute
`100 × sum(dot(output gradient, reference gradient)) / sum(reference gradient squared)` on a
fixed reference edge mask. Report flat regions separately. Count missed thin lines and bright or
dark overshoot beyond the reference neighborhood. Compare history improvements at identical
sharpening (including a `composite(reference)` diagnostic at matched sharpening). Keep the
original whole-crop measure for the table above alongside the new masked scores, and document
reproduction tolerances, percentile convention and reference-convergence tolerances upfront.

**Exit.** Reproduce A, B and C within numerical tolerance on the same inputs. Show that an
unchanged shader rerun agrees, that a blurred candidate cannot win on stability alone, and
that an unowned test pixel retains its original value. No product edit is needed for this step.

### Checkpoint 1 · A reversible in-game comparison

- Propose a session-only `.dltaa compare current|trial|adaptive|clear`. Current uses the live
  dials, trial changes only effective Sharpen and turning memory to B's two values, and
  adaptive selects the candidate. Clear removes the override. Existing `.dltaa off` still
  disables AA. At the 1080p/60°/256-block target, factory Reach 2.5 and A's Reach 19.5 yield the
  same full-Reach coverage via `SeamReach`; use a disposable benchmark profile matching A's dials
  for exact A/B reproduction without changing the player's profile. If adaptive is unavailable,
  say so and leave the active mode unchanged.
- Apply the override to a copy of the dials at the start of the render frame. Keep stored and
  live slider values untouched. Show active variant, effective settings, effective Reach and
  timing state in the report. Split status formatting out of `DescribeDistantAntiAliasing()`
  (which currently calls `gpuTelemetry.RequestTiming()` unconditionally at
  `LodTerrainRenderer.Taa.cs:960`) so a print-only comparison status never arms extra timers.
- Make successful-frame state commitment transactional. The existing `ResolveTaa` advances
  `taaStillFrames` before drawing (`LodTerrainRenderer.Taa.cs:442–444`) and sets `resolved = true`
  before `TryRestore` (`:539–560`), so a failed restore calls `StopTaa()` yet subsequent lines
  still set `taaHistoryValid = true` and advance counters. Prepare one pending frame snapshot and
  commit history, phase, stillness, effective settings and timestamp only after **both** draw and
  restoration succeed. Add injected failure checks at depth copy, matrix inversion, resolve,
  composite and restoration.
- On a mode change, invalidate history, reset the sample phase, settling clock and previous
  successful timestamp together. Do this once at a frame boundary. Repeating the same command
  must be harmless. Never mix one variant's history into another. Compare identical warm-up
  periods, and treat an immediate switch as a transient.
- Remove the override on world exit. Define and test behavior for a real AA toggle, a settings
  preview and Cancel, a preset or a dial command during a comparison. Prefer clearing the
  override before applying an intentional user edit. An unrelated Save must never store trial
  values. Verify by reloading the saved file.
- Run only the selected path. Avoid two renders per frame, duplicate histories and extra shader
  registrations. Keep the original path available for comparison. Compare the instrumented
  current mode to the unmodified build to catch overhead from a new uniform branch or extra
  registers even when the new algorithm is disabled.

**Exit.** Current mode reproduces the original image after matching sample phase and history,
the original controls still work and the comparison is reversible in one command. Establish
the section 5 timing baseline here, before modifying either production shader.

## 4. Implement one independently measurable change at a time

Prototype variants offline first. Only advance a promising result to an in-game comparison.
For each step, run the previous winner unchanged, the isolated change and the combined
candidate on identical inputs. If a step fails, remove or disable that change before testing
the next. Do not give the next step a moving baseline.

### Checkpoint 2 · Recover sharpness without a focus change

**Question.** Can we win back the pan detail lost by B while keeping its stability?

1. Start with the existing five-color composite. Hold Nudge at 0.50, turning memory at 0.92
   and still memory at 0.99. First sweep fixed Sharpen `0.00` (zero-sharpen control to isolate
   composite error), `0.45`, `0.50`, `0.55` and `0.60`. Record where individual snow lines become
   distinct or grow outlines.
2. Compare a moving maximum of 0.50–0.65 to a settled maximum of 0.15–0.40. Change only the
   maximum sent in the existing `sharpenLobe` uniform. Keep per-channel contrast adaptation,
   the reach ramp and the existing composite mask. Treat each range as a search interval.
3. Ramp down gradually after a confirmed stop using the same unified "time since camera last
   moved" clock defined in Checkpoint 4. Test 100, 200 and 350 ms transitions. Ramp back up over
   35–80 ms when motion resumes. On target change, capture the transition's start strength and
   start timestamp and evaluate elapsed time from that event (do not restart a fixed-duration
   interpolation from the current value every frame, which produces an unintended asymptotic
   response). A brief pause or tiny camera sway must not pulse between values. Check reversal
   before the transition completes.
4. If needed, test a conservative overshoot limit using the four neighbors already loaded.
   Compare to the same adaptive maximum without the limit. Avoid flattening bright snow,
   changing hue or clipping valid high-range input to a display-only range.
5. A user setting of zero must still bypass sharpening. During a trial, expose any effective
   scaling in the report. Do not change the meaning of a saved value outside the trial.

**Failure signals.** A sharp–soft–sharp pulse when stopping, crunchy leaves, a bright fringe
against sky, or a gain visible only in enlarged crops. If a fixed strength wins, keep it and
drop the extra state.

### Checkpoint 3 · Improve where samples fall within each pixel

**Question.** Can we cover more of a thin feature without making the camera appear to vibrate?

- Evaluate the joint **3 × 4 offline matrix** of `(original 8, zero-mean 8, balanced 16)` ×
  fixed amplitudes `(0.50, 0.65, 0.80, 1.00)` before eliminating sequence lengths. Holding
  amplitude at `0.50` only covers `[-0.25, +0.25]²` (25% of pixel area) and can prematurely hide
  16-position benefits that appear at `0.80–1.00`. The existing 8-position Halton centroid is
  already `(-0.0546875, 0)` (`-0.02734 px` at Nudge 0.50), so centering alone is expected to gain
  little. Test 32 only if 16 leaves measurable periodic flicker (a 32-frame cycle lasts ~533 ms
  at 60 FPS and can delay recovery).
- Generate deterministic tables once. Score centroid, consecutive displacement (including
  wraparound), feedback-weighted centroids under the actual memory curve, coverage of quadrants,
  shortest separation, horizontal and vertical bias, and every rolling 4- and 8-frame subset
  including wraparound. Preserve the existing `0.07` check in `DistantAntiAliasingChecks.cs:148`
  for the original sequence and require substantially tighter centering for candidates. Keep both
  axes within half a rendered pixel before any existing distance fade; centering must not push
  an offset outside the range. Test negative indices and long-running counters.
- Only after evaluating the fixed 3 × 4 matrix, test an amplitude that grows gradually while
  still. C changed two things together. Isolate larger offsets from reduced sharpening, and
  compare gradual growth against C's abrupt jump.
- Compute one offset in rendered pixels before the first cached draw. Convert once to clip
  space using the actual width and height. Use the same values and ramp in every participating
  color and depth path (note `lodterrainpackeddepth.vsh:279` applies jitter weight per vertex,
  which matters if a triangle crosses a partial Reach ramp). Preserve the existing behavior that
  advances the sequence only on successful resolve (`LodTerrainRenderer.Taa.cs:568`), gated by
  the transactional draw-and-restore commit from Checkpoint 1. Leave the water vertex path and
  shadow projections alone.
- For a moving amplitude, make the camera decision before drawing geometry. The current
  stillness counter advances inside `ResolveTaa`, too late for this frame's nudge. First
  confirm that the same camera and projection are available at both points. If so, prepare
  a small pending frame state once and commit it only on success. Otherwise keep a fixed
  amplitude until the decision can be made coherently. Never apply a new amplitude to depth
  and an old one to color.
- Confirm the existing one-pixel HZB visibility pad is sufficient at the maximum offset, and test
  downstream seam/silhouette fog interaction (`LodTerrainRenderer.SilhouetteFog.cs:1272–1277,1528`
  uses an 8-frame sparse cycle, harmonically related to 8- and 16-position AA cycles). Check
  foggy ridges and treelines across all 8 relative starting phases (including a TAA reset while
  fog history continues) under stationary, moving and stopping conditions without altering fog.
  Check ridge edges, corners, the seam band and the sky through leaves. Do not widen the HZB pad
  or change visibility policy to hide a sampling fault.

**Exit.** No repeated beat, directional crawl or loss of thin features at any tested phase.
No depth/color disagreement or extra missing terrain. Prefer the shortest passing sequence.
If only a new sequence helps, keep Nudge and its existing control unchanged.

### Checkpoint 4 · Make the history response consistent in time

**Question.** Can a turn, stop and restart feel similar at 30, 60, 120 and 240 FPS?

1. Track monotonic time between successful resolves on the render thread. Start without
   history after invalidation. Handle zero, non-finite, negative or very large intervals
   explicitly. Keep the existing frame-gap and teleport rules. Test a separate real-time gap
   cutoff, initially 250 ms, so a pause cannot revive stale color.
2. Replace `StillEaseFrames = 16` (`67 ms` at 240 FPS vs. `267 ms` at 60 FPS), `StillStepBlocks`
   and `StillTurn` (`LodScreenScale.cs:103–109`, `LodTerrainRenderer.Taa.cs:578–590`) with **one
   unified "time since the camera last moved" clock** using per-second movement and turn rates
   (with a small float-noise floor). Share this clock with Checkpoint 2's confirmed-stop signal.
   Require enough valid samples before declaring a settled picture, and retain whole-camera
   motion detection so walking cannot count as stationary merely because a distant pixel barely
   moved.
3. Separate **speed** in rendered pixels per second from **displacement** in pixels since the
   last resolve (with a bounded reciprocal computed on the CPU). Normalize per-pixel motion
   thresholds — including `fastShare`'s motion input — to **pixels/second** first, then
   time-scale the combined temporal share `baseShare = mix(stillFeedback, feedback, moving) ×
   fastFactor` in the shader via `exp2(k × log2(baseShare))` (`k = dt × referenceFPS`, guarded
   for `baseShare > 0`), and multiply by the spatial `clamp(2.0 × ramp, 0.0, 1.0)` **after** (not
   inside the exponent, which would inflate the spatial fade-in zone at high frame rates). Scaling
   only CPU endpoints leaves `fastShare` frame-rate dependent (fast-turn half-life shifts from
   ~70.2 ms at 30 FPS to ~15.8 ms at 240 FPS). Use actual displacement to judge whether
   reprojection is reliable, and restrict half-interval equivalence checks to the time-based
   retention component. Trial 60 and 120 FPS anchors; never silently reinterpret stored settings
   in current mode.
4. Address **RGBA16F quantization latching** explicitly. Scaling `still = 0.99` from 60 to 240
   FPS (`w ≈ 0.99749`) produces severe half-float rounding steps (`12.75/255` residual on a
   `0.75 → 0.80` constant step; even unscaled `0.99` leaves `6.15/255`, and a global `1/64`
   accumulator both fails per-pixel disocclusion age and still leaves `3.91/255`, exceeding
   Checkpoint 5's `2/255` tolerance). Keep effective internal weights separate from dial
   validation. Test a **simple effective-weight ceiling** first alongside unchanged still
   feedback. Keep open-interval `(-0.5, +0.5)` ULP stochastic rounding (bit-exact on constant
   fields without a gate) as an experimental trial gated by the M0.2 RGBA16F GPU fixtures for
   unbiased convergence, constant-field stability, temporal noise and measured cost. Defer any
   additional history buffer formats or per-pixel sample-age storage.
5. Test steady rates (30, 60, 120, 240 FPS), alternating short and long frames, an isolated
   hitch, pause/resume, smooth slow creep at 240 FPS, intermittent mouse counts, repeated
   micro-turns, a large camera jump, resizing and FOV changes. Compare identical camera movement
   per second and measure settling in milliseconds. Run a separate pixels-per-frame sweep to
   expose sampling resonance. Note that time-scaling AA while keeping `SilhouetteFog` unchanged
   will cause fog and terrain to settle on different timelines at 240 FPS; record that divergence
   as an observation rather than modifying fog here.

**Exit.** At matching real times the controlled fade follows the intended half-life. The
picture recovers promptly after interruptions and never freezes due to precision. Reject
time conversion if it causes more blur at the owner's normal rate than the accepted control.

### Checkpoint 5 · Reject stale color without destroying useful history

**Question.** Can we shorten trails on newly revealed terrain while preserving alternating
coverage on thin branches?

1. Retain the existing checks for valid history, positive previous clip depth, on-screen
   coordinates and eligible previous kind. Do not reintroduce a previous-depth threshold.
   Keep sky and terrain exchange possible at silhouettes.
2. Reuse the existing variance box. Compute the clipped previous color once and measure how
   far the stored color lies outside it. Normalize that distance by local variation plus
   a small positive floor. Start with a scalar using the largest normalized channel error.
   Compare luminance if saturated edges suffer. Avoid dividing by a vanishing deviation.
3. Map small discrepancies to full confidence and large discrepancies to a smoothly reduced
   history contribution. First test a maximum additional reduction of 25%, then 50%. Keep
   motion and the existing clip width as controls. Never allow the new factor to increase
   the baseline weight. A single flickering sample inside a high-contrast neighborhood
   should not discard its history.
4. Test moving and still cases independently. Particularly check newly loaded terrain,
   season or lighting changes while parked, and an opening behind a moving vanilla object.
   Start with no change to still clipping. Only admit a still-view correction if a fixture
   proves persistent stale color and the correction preserves stationary stability.
5. Audit filter boundaries with pass-specific cost accounting. Unowned pixels store their
   original RGB with zero alpha (`lodtaaresolve.fsh:129–132`), so a center kind check can pass
   while a wider footprint touches a vanilla pixel. Use strongly colored foreground tests to
   isolate leakage through reconstruction, the 3 × 3 variance box and sharpening:
   - **`lodtaacomposite.fsh` (0 extra fetches):** lines `41–44` already `texelFetch` the four
     neighbors and discard `.a`; guarding on `abs(neighbor.a) >= 1.0` (substituting center color
     for unowned neighbors) stops sharpening against vanilla silhouettes with no extra texture
     fetches.
   - **`lodtaaresolve.fsh` 3 × 3 box (high cost):** classifying all eight neighbors on `ours`
     pixels would add up to 16 depth fetches per pixel (and `lodtaaresolve.fsh` is `#version 330
     core`, so `textureGather` is unavailable without GLSL 400 / `ARB_texture_gather`). Only
     pursue a 3 × 3 ownership fix if the M0.2 contamination fixtures prove box widening is a real
     failure mode.
   - **History reconstruction:** linearly interpolated alpha is not a reliable ownership mask
     (both because terrain/sky signs cancel and because even unsigned `1 + ramp` vs. `0` can
     average `>= 1.0` when `ramp > 0`). Defer 5-tap Catmull–Rom (it alters filter kernel/energy
     and must pass all quality gates as a separate candidate) and any reconstruction change until
     the contamination fixtures establish which leak path dominates. Verify terrain/sky transitions
     including diagonals, price any added fetches separately and discard any fix that harms
     ordinary edges.
6. Compare the result against simply reducing Smear Guard on the previous winner. A new
   confidence formula is worthwhile only if it handles reveals better without more sparkle.

**Exit.** On a foreground reveal, measure the number of frames and milliseconds until the
error falls below the control's settled noise floor plus 2/255 for three consecutive frames.
Inspect the worst edge as well as the typical one. No trail from a creature, no gray outline
around leaves, no reappearance of the still-camera vibration.

### Checkpoint 6 · Investigate foliage only if it remains the limiting case

Determine whether flicker is already present in the input to AA. Use the same scene with
history disabled in the **offline fixture**, fixed and varied sample positions, and known
coverage masks. Compare a thin texture cutout with an equally thin solid edge. Trace any
difference through atlas sampling, mip selection and the coverage cutoff in
`lodterrainbody.fsh` and matching depth paths. Record which feature actually fails.

If cutouts alone still fail, prepare a separate proposal for coverage-preserving filtering.
Review decisions 69–72, 80, 137 and 140–145 and the applicable plant and atlas checks first.
Measure opaque pass cost, overdraw, depth agreement and seasonal behavior. No new atlas,
material rule, screen-space noise, plant shape or geometry change belongs in the initial
AA experiment. If the source no longer contains a feature, sharpening cannot recover it.

## 5. Measure the full cost

### Instrumentation

The delayed timers in [LodGpuTelemetry.cs](../../VintageHorizons/src/Render/Gpu/LodGpuTelemetry.cs)
already separate copy and resolve/composite. Use them as a cross-check. The first bare
`.dltaa` call requests timing. Do not treat a missing or empty interval as zero cost.
[LodPhaseCost.cs](../../VintageHorizons/src/Render/LodPhaseCost.cs) uses 25 µs buckets below
1 ms. A few buckets can decide this budget.

For precise comparison, use the existing per-frame timestamp capture. In the Dec 13 capture
(`TEST Logs/frames-20261213-204421-0229871Z.json`, 2,590 frames), frames already emit **57 / 64**
`LodFrameGpuQueries` spans (`vh:lod anti-aliasing` p50 `73.7 µs`, p95 `76.8 µs`, p99 `78.8 µs`,
max `1,245 µs`; capture CPU overhead p95 `99.7 µs` stamping and `26.5 µs` polling), and adding
outer/solid subdivisions plus the depth blit can reach **64 / 64**. Moreover, the existing
`vh:lod anti-aliasing` scope (`LodTerrainRenderer.cs:9120–9122`) brackets all of `ResolveTaa()` —
including early returns and `CaptureTaaPipeline()`/`RestoreTaaPipeline()` synchronous `GL.Get*`
queries that can introduce CPU submission gaps.

**Cleaner instrumentation:** keep the outer CPU `HitchLodTaa` hitch scope with `timeGpu: false`,
and place a replacement `LodFrameCapture.BeginGpu` span tightly around the actual resolve and
composite work inside `ResolveTaa` (zero net span growth for resolve). Add one capture-only
`LodFrameCapture.BeginGpu` span around the depth blit in `BeginTaaFrame`, closed in a `finally`
block and isolated from `ThrowOnTaaError` during the 30-frame startup error-check window so a
diagnostic query error cannot trigger `StopTaa()`. Timestamp pairs can nest; do not open another
elapsed-time query inside one already active. Check the 64-span limit and dropped, pending and
unavailable counts (`LodFrameGpuQueries.cs:101–108` silently omits individual unavailable or
malformed query pairs outside `gpuSpansDropped`). If a scene hits the 64-span limit, reduce
optional instrumentation identically for both variants.

Record capture-only validity metadata per run/frame (active variant, actual render dimensions,
AA active/success state, reset reason and phase). For each submitted frame with both valid
durations compute `AA time = depth blit + resolve including composite`. Match strictly by the
existing `frame` identifier, never by `gpuReadFrame`. Do not add two percentiles or sum a parent
span with its children. Reject duplicate, incomplete, disabled and invalid samples explicitly;
retain incomplete counts and check for selective sample loss during expensive frames even below
1%. If more than 1% of expected active frames lack a pair, repeat with lighter instrumentation.
A run with AA unexpectedly disabled or a different effective render size is invalid.

Record CPU preparation, GPU opaque and depth costs, culling and total frame times. A new
sample pattern can change overdraw even if the resolve is equally fast. Run a second set
without GPU capture to check the player-visible frame rate, 1% lows and hitch frequency.
No readback, forced finish, new per-frame logging or new GL error polling in normal play.

### Repeatable game runs

1. **Get approval for each launch.** Give the owner the purpose and approximate duration.
   Use only the project's isolated runner described in [README](../../README.md) and follow
   G11, G280, G310, G338 and G341–G342. Preserve the normal game profile. No game launch is
   needed for planning, shader compilation in the hidden fixture or arithmetic checks.
2. Base the route on [moving rotation](../../bench/routes/moving-rotation.txt) and
   [steady stationary](../../bench/routes/steady-stationary.txt). **Synchronize capture to the
   trajectory:** `BenchModSystem.cs:234–245` executes waypoint commands *before* the default
   20-second settling wait (`:404–411`), so a route running `.dlframe 10 gpu` as a waypoint
   command finishes while stationary before the pan begins, and `:413–420` advances immediately
   on arrival without holding for a stop test. Add a post-settle measurement-start trigger
   distinct from waypoint setup and an explicit endpoint hold for stop tests, and verify the
   submitted camera path and capture interval coincide. Create a small dedicated AA route only
   after verifying that the chosen world actually contains the test subjects. Pin seed, warm
   cache, time, weather, camera path, game build, graphics driver, GPU clock policy, view
   distance, LOD thresholds, preset, foliage, water, clouds and fog. Match the owner's
   chunk-mask setting explicitly. Save the route and effective values with results.
3. Primary target is the RX 9070 XT at 1920 × 1080 **rendered**, 60° vertical FOV and
   256-block vanilla view distance. Verify actual rows and width. Reproduce the player's
   75% scale and FXAA-on presentation when applicable. Keep both fixed for every A/B.
   Separately compare native scale and FXAA off to isolate final filtering. Neither change
   counts as a mod improvement or becomes a required player setting.
4. Warm shaders, terrain and GPU for at least 30 seconds and until mesh counts stabilize.
   Exclude initial compilation and loading from steady-state numbers. Measure first use and
   an active streaming pass separately. Allow at least five seconds and several full sample
   cycles after a mode switch. For stop tests warm before the movement, then record the
   entire stop without throwing away its first frames.
5. With identical instrumentation, run a current-versus-current repeat to establish noise.
   For finalists run A–candidate–candidate–A, then reverse the order. Use at least three
   matched pairs per primary scene and repeat against B. Start with 10-second windows using
   `.dlhitch on` and `.dlframe 10 gpu`. Verify the actual mode, span names and sample count.
   Stay below the capture's 8,192-frame limit. Exclude command entry and screenshots from
   timing windows. Collect visual sequences in separate runs.
6. For each pair subtract baseline p95 from candidate p95. Report median paired change,
   each pair, range, sample counts and p99. Also report median and tail frame times,
   worst 1% mean frame time, counts of frames at least 10 ms, 16.7 ms and 25 ms, longest
   freeze, CPU allocation deltas and query losses. Keep the matched uncapped test separate
   from a normal player-settings check. Record VSync, caps and monitor refresh rate.
7. If a range crosses a budget boundary, first check controls for drift. Run two further
   matched pairs if the setup is valid. If uncertainty still spans the limit, mark the
   result inconclusive and keep the earlier winner. A repeatable whole-frame regression
   vetoes an apparently inexpensive shader.
8. Check at least one higher rendered resolution when available and a second GPU family
   when practical. Report exactly which were measured. The 1080p result cannot establish
   the cost at 4K or on another driver.

### Scene matrix

| Subject | Movement | Watch for | Measurement |
|---|---|---|---|
| Open snow-covered slope | Very slow pan, reverse, hold | White tops vanishing or blinking | Thin-line survival and temporal error |
| Dense treeline against sky | Walk sideways, then stop | Gaps closing, crawling leaves, focus pulse | First 8 frames, first 250 ms, settled contrast |
| Open ridgeline with fine steps | Normal and fast yaw with sudden stop | Repeated peaks, dark outlines | Edge overshoot and recovery time |
| Vanilla object crossing cached ground | Strafe past a high-contrast foreground | Colored trail behind the object | Ownership, maximum stale color, recovery |
| Shoreline, cutout foliage and water paths | Walk across the vanilla boundary | Wobbling water, split depth edge, or foliage/water regressions | Test opaque cutout foliage, translucent thin cover, default OIT water and explicit opaque water separately; depth/color agreement, unowned pixels |
| Fog, cloud shade and changing light | Hold still while light changes; also move and stop along a foggy ridge/treeline across all 8 sparse-fog phases (and after a TAA reset) | Delayed bright patch, FP16 stepping, phase beat or fog/terrain settling lag | Luminance response over time, 8-phase fog stability, fog vs. terrain settling divergence at 240 FPS |
| Streaming cache and LOD handover | Move into newly available detail | Old terrain hanging over new geometry | Local recovery, reset count and frame spikes |
| High sky coverage and heavy terrain coverage | Repeat the same turn in both | Hidden cost on nearly full-screen terrain | Same-frame AA p95 and full-frame p99 |

At minimum use the first three scenes and the heavy-coverage view for the primary performance
decision. Run the remaining cases for correctness. Repeat visual tests with Automatic active
and thresholds held fixed to separate geometry transitions from filter behavior. Preserve the
same thresholds within a comparison.

## 6. Implementation map and regression coverage

Paths below are relative to the repository. Add a new helper only when it makes an arithmetic
rule independently testable. Keep the render path allocation-free.

| Existing component | Planned work | Required checks |
|---|---|---|
| [LodScreenScale.cs](../../VintageHorizons/src/Render/LodScreenScale.cs) | Keep Reach and distance math. Isolate candidate sequences, time weights and transition curves from the current formulas. | Endpoint clamps, finite inputs, repeat period, centering, no frame-rate dependence for a constant signal. |
| [LodTerrainRenderer.Taa.cs](../../VintageHorizons/src/Render/LodTerrainRenderer.Taa.cs) | Own comparison state, unified motion clock, transactional pending-state commit (only after draw and restore succeed), uniforms, tight resolve/copy GPU spans and timer-free status formatting. | No state advances on failed draw or restore (injected failure tests). Print-only status never arms timers. No stale state after reload or resize. Verify both texture bindings and alpha mask. |
| [LodTerrainRenderer.cs](../../VintageHorizons/src/Render/LodTerrainRenderer.cs) | Confirm depth snapshot precedes the first cached draw, all depth and color uploads agree, keep `HitchLodTaa` CPU-only (`timeGpu: false`), and align comments/wiring with actual opaque-cutout vs. OIT thin-cover paths. | Check packed, cutout, outer and solid depth paths, HZB pad, opaque-water and OIT water/thin-cover exclusion. |
| [Resolve shader](../../VintageHorizons/assets/dodenslandscapes/shaders/lodtaaresolve.fsh) | Reuse the current 3 × 3 statistics and Catmull–Rom reconstruction. Trial px/s motion normalization + `exp2(k × log2(baseShare))` (before spatial ramp), FP16 mitigation and confidence only here. | History validity, signed kind and ramp, sky eligibility, no stored-depth test, no sharpening, finite output, constant-field preservation. |
| [Composite shader](../../VintageHorizons/assets/dodenslandscapes/shaders/lodtaacomposite.fsh) | First try changing only the CPU-supplied maximum. If vanilla edge halos reproduce, guard the four already-fetched neighbors with `abs(neighbor.a) >= 1.0` (0 extra fetches). | Constant colors unchanged, Sharpen zero identity, no writes beyond mask, alpha preserved, no halos. |
| [Mod system](../../VintageHorizons/src/VintageHorizonsModSystem.cs) and benchmark runner | Parse session comparisons, report effective values separately from saved values without arming timers, and add post-settle capture trigger + stop hold in `BenchModSystem.cs`. | No accidental save, resets and command errors are deterministic, original commands still work, capture window matches moving/stop trajectory. |
| [DistantAntiAliasingChecks.cs](../../tests/VintageHorizons.Checks/DistantAntiAliasingChecks.cs) and `GpuRendererChecks.cs` | Extend math, current-mode parity, shader wiring, GUI, transactional failure and settings checks. | Preserve protections pinned to exact source text (`DistantAntiAliasingChecks.cs:317, 373–374, 376` and `GpuRendererChecks.cs:722–728` startup error-drain ordering); add equivalent behavioral coverage before changing any pinned expression. |
| [Frame capture](../../VintageHorizons/src/Render/LodFrameCapture.cs) and [GPU queries](../../VintageHorizons/src/Render/Gpu/LodFrameGpuQueries.cs) | Reuse existing capture scopes and delayed results, add capture-only AA validity metadata and prefer a separate offline report reader. | Pair strictly by `frame` (never `gpuReadFrame`), detect missing/omitted/disabled pairs and selective loss, verify <= 64 spans, ignore unrelated enclosing spans, validate with fabricated timing records. |

### Invariants for every candidate

- Preserve the original effective Reach calculation and screen-space ramps. History reaches
  full strength before vertex movement begins. Retain both camera-wide and per-pixel checks.
  Do not apply the jitter twice during reprojection. Verify that a stationary view samples
  its own history at the texel center.
- Keep `0` for unowned history alpha, `1 + ramp` for cached geometry and `−(1 + ramp)` for
  sky. Only eligible pixels with positive ramp are composited. The primary depth attachment,
  primary alpha, draw buffers and the engine's active program must be unchanged afterward.
- Maintain all current invalidation paths. Exercise disabled AA, GPU off/on, unavailable
  primary target, invalid inverse matrices, world change, teleport, skipped frames, resize,
  FOV change, shader reload and GL failure. Verify no reuse of unsuccessful frame state,
  no ordinary movement causing a full reset and no visible jitter after disabling AA.
- Keep shader sources ASCII. Load through the existing reload lifecycle. Match every uploaded
  uniform to its receiving program. Shared terrain uniforms must remain safe on programs
  that do not consume them. Preserve GL state restoration, error isolation and the current
  explicit AA failure report. A failed candidate cannot be recorded as a successful baseline.
- Preserve all six manual controls, preview and Cancel, presets and old configuration files.
  No new saved key, auto-migration, General-tab change, global FXAA toggle or default change
  during experiments. No change to storage, protocol, server behavior, render distance,
  terrain ownership, water, fog or visibility rules.

### Checks before a playable checkpoint

Run the existing Release checks on 1.22.0 and 1.22.7, finishing on 1.22.7. Include
`DistantAntiAliasingChecks`, GPU state and resource checks, configuration checks and new
time/sequence tests. Compile and link the real shaders in the offline fixture on both
installations. Inspect the final diff and verify the comparison build contains the exact
shader sources tested. Use the repository's private development build procedure for each
playable checkpoint. Never reuse a version label. Keep previous installed builds available.

```powershell
$env:VINTAGE_STORY = 'C:\Games\Vintagestory-1.22.0'
dotnet run --project tests/VintageHorizons.Checks/VintageHorizons.Checks.csproj --configuration Release
$env:VINTAGE_STORY = Join-Path $env:APPDATA 'Vintagestory'
dotnet run --project tests/VintageHorizons.Checks/VintageHorizons.Checks.csproj --configuration Release
dotnet build VintageHorizons/VintageHorizons.csproj --configuration Release
```

These commands cover compilation and the existing check suite. The proposed offline fixture
and the approved isolated game runs are separate. A successful build cannot establish how
the result looks or how much it costs.

## 7. Delivery order and rollback

| Milestone | Deliverable | Decision |
|---|---|---|
| M0.1 | Legacy A/B/C reproduction, decoupled phase/origin and production framebuffer parity (real depth attachment, raw depth reads, primary alpha sentinel, partial Reach) | Stop if controls cannot be reproduced or ownership parity fails. |
| M0.2 | FP16 step/ramp fixtures, real camera-matrix motion, independent history/displayed scoring, contamination fixtures, negative controls and held-out cases | Freeze scoring rules, tolerances and common ghosting noise floor before tuning. |
| M1.1 | Draw-path clarifications, transactional frame-state commit (draw + restore), session comparison override and timer-free status formatting | Verify current-mode parity and injected failure recovery. |
| M1.2 | Post-settle capture trigger + stop hold in benchmark runner, replacement inner resolve GPU span (`timeGpu: false` outer) + depth-blit span, validity metadata and A/A noise baseline | Establish actual span headroom (<= 64) and budget headroom before changing rendering. |
| M2 | Fixed sharpening sweep (including 0.00 control) versus CPU-only adaptive sharpening (anchored start-time ramps on unified stop clock) | Keep the simpler result if neither clearly wins. |
| M3 | Joint 3 × 4 sequence/amplitude offline matrix, then in-game winner with HZB, packed depth parity and 8-phase fog checks | Revert sampling alone if edges vibrate, fog beats or cost shifts to terrain. |
| M4 | Time normalization (`px/s` motion + `exp2(k × log2(baseShare))` before spatial ramp + FP16 ceiling/experimental stochastic rounding) and confidence adjustment, evaluated separately against reduced Smear Guard | Drop either independently if it adds blur, trails, FP16 stepping or excessive cost. |
| M5 | Final combined run, one-feature-at-a-time removal tests and owner comparison | Keep the least expensive combination that meets all gates. |
| M6 | Owner decision on whether to adopt it and what players should see | Only then consider defaults, UI changes and removal of temporary comparison code. |
| Deferred | Five-tap Catmull–Rom reconstruction, per-pixel sample-age storage, `textureGather` 3 × 3 depth classification, foliage filtering changes and additional production resources | Only revisit if corrected fixtures prove a remaining dominant failure. |

**First implementation task.** Build the portable synthetic fixture and repeat A and B.
The highest-value first experiment is to recover B's lost moving edge contrast while
avoiding C's stop flicker. Do this before adding a longer sequence or touching foliage.

**Owner comparison.** Show the same treeline, snowy hill and ridge at normal viewing size.
Hide which variant is active until the preference is recorded. Ask three short questions.
Can you follow individual branches while turning? Does snow sparkle when walking slowly?
Does the picture visibly change focus or leave a trail when you stop? Record any case where
the current version wins and reproduce it before choosing the final behavior.

**Rollback.** Clear the session comparison, invalidate its history and restore the original
path with the original dials. If a shader cannot compile, follow the existing visible failure
path and use the previous verified build for comparison. Keep each experiment separable so
the next build can omit just the rejected part. Repeat the final cost test after removing
experimental branches. No performance or fidelity claim is settled until the delivered
combination has passed its own tests and the owner has seen it in motion.

## 8. Execution status (`0.5.5-dev.31`, Session 163 — M0–M6 Complete)

- **Completed (`0.5.5-dev.26`, M0.1–M4, commit `a7bac77`, [Session 162](../sessions/SESSION_162.md)):**
  - `M0.1` / `M0.2`: `scripts/taa-check.py` passing identically on `1.22.0` and `1.22.7` (`parity`, `legacy`, `perspective`, `fp16`, `contamination`, `controls`, `m4`, including `0/48` `HEAD` bit-parity check for `adaptiveFlags=0`).
  - `M1.1` / `M1.2`: Transactional `LodTaaCommitState`, tight GPU spans (`HitchLodTaaCopy` + inner `HitchLodTaa`), timer-free status formatting, session-only `.dltaa compare`, bench `@` triggers + `-StopHold`, and `scripts/taa-frame-report.py` (`14/14` self-tests).
  - `M2` / `M3` / `M4`: Selected Original 8 gradual CPU-only adaptive schedule (`50 ms` stop -> `200 ms` anchored ramps), split `adaptiveFlags` (bit `0` = `px/s` + `exp2` time scaling outside spatial ramp, bit `1` = bit-exact GLSL 3.30 `RoundHalfRgb` fixing AMD RDNA4 `RGBA16F` truncation latching, G510–G511).
  - **6-leg isolated RX 9070 XT Release benchmark (`22,982/22,982` frames, 6/6 `valid=True`, `60/64` max spans, ~426 FPS):** `current` `81.24 / 81.48 µs`, `adaptive` `81.60 µs` (`+0.24 µs`), `adaptive-round` `85.36 µs` (`+4.00 µs`; `+3.76 µs` incremental for `RoundHalfRgb`), `adaptive-m4` `85.32 µs`, `adaptive-m4-120` `85.56 µs` (~4% of `+100 µs` budget). `RGBA32F` history deferred (unmeasured).
- **Completed (`0.5.5-dev.27`–`dev.31`, M5–M6, [Session 163](../sessions/SESSION_163.md), decision 182, G514–G516):**
  - **Moving Moiré & forward-travel mitigation (`dev.27` `4ceebe8`, `dev.28` `e6bbe63`):** Added real 3D triangle snow-staircase `--suite moire` (with 5 fidelity gates and pinned `06a236c` / `4ceebe8` / `e6bbe63` parity controls); added rotation-aware clipping (`bit 2`), projective parallax + 2×2 Catmull-Rom anti-ringing (`bit 3`), and per-axis hysteretic motion nudge (`1.00 ↔ 0.50`, `12/8 px/s`), cutting pitch Moiré ripple `-69%` to `-75%`, eliminating `-26.3/255` snow erasure, and cutting forward-travel Moiré `-68%`.
  - **Strafing snow white-loss fix (`dev.29` `8b78e59`, G514–G515):** Replaced blanket `smoothstep(0.25, 1.0, parallaxPx)` clipping on continuous terrain with contiguous 1-px `sceneDepth`-only downstream probes (`bit 4`, `flags = 31`, `probeCount = min(18, 2 + int(ceil(8.0 * parallaxPx)))`) using an affine reciprocal-depth slope trend (`invZTap > 1.05 * invZRef`). Harness-verified strafe snow retention `-0.2 / -0.3 / -0.5/255` (vs `-36.7/255` on `dev.28`), all 9 thin-pole & wide-ridge cached-occluder trails `<= 0.25/255` (flipped neg control `76.5/255`), and 3.5° grazing vertical flight `-3.5/255` (vs `-15.3/255`).
  - **Owner verdict & M6 Default Promotion (`dev.30` `02543d8` → `dev.31`):** Owner accepted `adaptive-probe-120` (*"NAILED IT! Stellar job! This is just about 100% perfect."*) at **`0.70` moving / `0.35` still sharpen**, reported FPS *"essentially identical to the current tlaa setting"*, and waived the isolated GPU benchmark (final probe-path GPU timing is owner-observed, isolated GPU cost unmeasured). Promoted `adaptive-probe-120 @ 0.70/0.35` to default in **`0.5.5-dev.31`** keeping `lodtaaresolve.fsh` (`27935400ee157591`) and `lodtaacomposite.fsh` byte-identical: promoted defaults (`Blend = 0.92`, `Sharpen = 0.70`, `Nudge = 1.00`; `Reach = 2.5`, `Still = 0.99`, `Clip = 2.25`), wired all 6 live dials directly (explicit `NarrowX`/`NarrowY` latches, G516), added one-time `TaaModel = 2` config migration (`ResetOutdatedTaaDials`) preserving custom values & explicit zeroes, trimmed `.dltaa compare` to `[current|legacy|clear]` (preserving live `Reach`/`Clip` on `legacy`), added `variant = "current-m6"` and `effectiveNudgeX`/`Y` to `.dlframe` diagnostics, and updated VTML-safe slider tips. Verified with `scripts/taa-check.py --suite parity,legacy,contamination,m4,moire` (`promoted-m6` PASS at `Reach = 2.5 / 19.5 / 32.0`, `0/48` pinned parity diffs) and dual-target Release `VintageHorizons.Checks` (`111,938` assertions, `0` failures on both `1.22.0` and `1.22.7`).
