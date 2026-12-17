# Session 162 — Distant Anti-Aliasing Overhaul M0–M4 & Moving Moiré Diagnosis (`0.5.5-dev.26`)

**Date:** `2026-12-16`
**Branch/commit:** `main` / `a7bac77` (`0.5.5-dev.26`)
**Mod version:** `0.5.5-dev.26`
**Assist protocol / blob / schema:** `1 / 5 / 6` (unchanged). No saved-setting changes (all comparison modes are session-only).

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Following the [Distant Anti-Aliasing Overhaul Plan](../plans/PLAN_DISTANT_ANTI_ALIASING.md) (reviewed and revised with Claude Opus 5.5 and ChatGPT Astra 6.3 before coding), this session built the offline OpenGL verification harness (`M0.1`/`M0.2`), added transactional frame-state commits, tight GPU capture spans, benchmark triggers, and session-only comparison modes (`M1.1`/`M1.2`), ran offline GPU matrices for sharpening, jitter schedules, time normalization, `RGBA16F` latching, and M5 rejection tests (`M2`–`M5`), benchmarked all six session-only comparison modes in isolated Release runs on the owner's RX 9070 XT, and gathered the owner's live playtest verdict on `0.5.5-dev.26`.

All work stayed strictly within the cumulative **+100 µs p95 GPU budget**, with **0** extra draws, buffers, readbacks, or steady-state allocations, and left all saved config keys and defaults untouched.

## Work narrative

### 1. M0.1 & M0.2 — Offline OpenGL Verification Harness (`scripts/taa-check.py`)

- Built `scripts/taa-check.py` using the real production `lodtaaresolve` and `lodtaacomposite` shaders on a hidden GLFW OpenGL context (`GL_DEPTH_COMPONENT24` primary/`beforeDepth` with `GL_TEXTURE_COMPARE_MODE = GL_NONE`, `glBlitFramebuffer`, `RGBA16F` linear/clamp ping-pong history, nontrivial primary alpha sentinels, `glColorMask(T,T,T,F)`).
- Encountered and fixed two OpenGL state pitfalls in the harness (G512): `glDisable(GL_DEPTH_TEST)` suppresses depth writes even when `glDepthMask(True)` (fixed via `GL_ALWAYS` when `depth_mask=True, depth_test=False`), and `glClear(GL_DEPTH_BUFFER_BIT)` is a no-op while `glDepthMask(False)`.
- Verified **100% PASS** identically on both `1.22.7` and `1.22.0`:
  - `parity`: `alpha_diff = 0.0`, `depth_diff = 0.0`, `unowned_diff = 0.0`, `ramp_err = 0.00093`.
  - `legacy`: `rerun_diff = 0.00e+00`, exact 2-decimal reproduction of published A/B/C synthetic and recorded-ground (`04-before-cached-water.f32`) anchors.
  - `controls & convergence`: Roberts R2 low-discrepancy reference (`16×16` vs. `32×32` max RMSE `0.4002/255`), blur negative control caught (`grad 75% → 5%`), over-sharpen control (`1.20` -> lobe `0.24`) caught (`grad 127%`).

### 2. M1.1 & M1.2 — Transactional Commit, Tight Spans, Comparison Modes & Analyzer

- **`LodScreenScale.cs` & `LodTerrainRenderer.Taa.cs`:** Added `LodTaaCompareMode`, `LodTaaCompare`, `LodTaaCommitState`, and `LodTaaAdaptiveState`. Frame dials snapshot once at frame start; history slot, stillness, jitter phase, and timestamps commit atomically via `LodTaaCommitState.TryCommit` only when both `drawSucceeded && restoreSucceeded`. Added timer-free `FormatDistantAntiAliasingStatus()` for `.dltaa compare` so status queries never arm delayed GPU timers, cleared session overrides in `OnLeaveWorld()`, `Dispose()`, and on intentional dial edits, and bracketed the depth blit (`HitchLodTaaCopy`) and resolve/composite (`HitchLodTaa`, outer scope `timeGpu: false`) with tight GPU spans plus top-level `taaDiagnostics` and per-frame `taa` validity metadata in `LodFrameCapture.cs` / `LodFrameGpuQueries.cs` (`OmittedSpans`).
- **Bench harness & analyzer (`BenchRoute.cs`, `BenchModSystem.cs`, `scripts/bench-windows.ps1`, `scripts/taa-frame-report.py`):** Added `@ <command>` post-settle measurement-start triggers (parsing cleanly with `!` in either order), trajectory-only `-StopHold` (`VHBENCH_STOP_HOLD`) without contaminating moving `frameMs`, and `scripts/taa-frame-report.py` pairing depth-copy and resolve spans strictly by submitted `frame` ID (`14/14` fabricated self-tests passing).
- **M1.2 unmodified-shader baseline (isolated Release, RX 9070 XT, 1920 × 1080 rendered, 60° FOV, `-PlayerSettings -ViewDistance 256`):** 4 bracketed legs (`curr-1`, `trial-1`, `trial-2`, `curr-2`), `15,480/15,480` frames paired, `0` dropped/omitted/incomplete, `56/64` max spans, `reachNow = 12.18 px`; combined AA p95 **`80.72 / 80.92 / 81.20 / 81.12 µs`** (A/A drift `+0.40 µs`, A/B delta `+0.08 µs`).

### 3. M2 & M3 — Adaptive Schedule Offline Experiments & In-Game Validation (`scripts/taa-experiments.py`)

- Full 16-phase decoupled offline sweeps chose **Original 8 gradual**: moving `sharpen = 0.50`, `nudge = 0.50`, `blend = 0.92`; after a `50 ms` confirmed stop on a unified monotonic time clock (per-second stillness check), anchored linear 200 ms ramps to settled `sharpen = 0.25` and parked `nudge = 1.00` (50 ms sharpen return and immediate `0.50` nudge snap on resumed motion; user `0` bypass preserved for sharpen and nudge).
  - Offline vs. Control B: tied pan (`4.947`) & creep (`2.036`, inside `2.070` gate; `Bal16` missed at `2.072`), beat/tied B across stop `f1..f8` and 250 ms (`0.847` vs. `0.862`), cut settled history RMSE **-33.9%** (`3.706 → 2.450`) and display RMSE **-58.5%** (`6.284 → 2.608`).
- Rejected M5 candidates offline: confidence-drop lost to Control B on pan/settled/reveal (tighter `clipWidth` beat it at 0 shader cost), and the `lodtaacomposite.fsh` vanilla-neighbor guard worsened triple-junction error (`11.94 → 49.64/255` still, `86.86 → 105.41/255` moving). Both were dropped.
- **M2+M3 CPU-only live benchmark (`aa-m23-adaptive`):** 5 legs (`curr-1`, `trial-1`, `adaptive-1`, `adaptive-2`, `curr-2`), `18,893/18,893` frames paired, `0` dropped/omitted/incomplete, `57/64` max spans, ~425 FPS; combined AA p95 `80.72 / 86.64 (269.6 ms hitch) / 81.71 / 81.50 / 81.56 µs` (paired `+0.99 / -0.06 µs`).

### 4. M4 — Time Scaling, AMD `RGBA16F` Latching Fix & 3-AI Review Rounds 1–3

- **AMD RDNA4 `RGBA16F` truncation latching (G510):** Hardware tests on RX 9070 XT proved RDNA4's `RGBA16F` ROP truncates toward zero, causing `-12.38/255` upward step latching even at 60 FPS (`0.75 → 0.80`) and `-12.75/255` (100% freeze) at 240 FPS; naive symmetric `(-0.5, +0.5)` ULP dither drifted `-23.77/255` downward. Implemented Astra's 4-op bit-exact GLSL 3.30 `RoundHalf(float x, uint hash)` with three independent RGB channel salts (`RoundHalfRgb`), emitting exact representable IEEE-754 FP16 values identically on truncating (AMD) and RNE (NVIDIA/Intel) ROPs: `0/31,744` mismatches, `0.000000` error across all 3 RGB channels on exact FP16 constants, and `-0.105/+0.102` 8 s convergence at 240 FPS (analytic `0.102`).
- **Round 2 review fixes (Opus 5.5 & Astra 6.3):**
  - Restored the exact `HEAD` expression sequence inside `if (adaptiveFlags == 0)` in `lodtaaresolve.fsh` (G511); verified with a direct `HEAD`-vs-updated 48-frame perspective GPU parity test (`0/48` differing frames, `max_abs_diff = 0.0`).
  - Split `adaptiveFlags` into bit 0 (`1` = `px/s` motion normalization + `exp2(k * log2(share))` before spatial ramp) and bit 1 (`2` = `RoundHalfRgb`), and split `.dltaa compare` into 6 explicit modes (`current`, `trial`, `adaptive`, `adaptive-round`, `adaptive-m4` at 60 FPS anchor, and `adaptive-m4-120` at 120 FPS anchor).
  - Fixed `LodTaaAdaptiveState.Step` so target-change confirmation frames anchor ramps at `0.0` without consuming `dt` (exact `0.375` sharpen / `0.750` nudge at `50 + 100 ms`).
- **6-leg isolated Release benchmark (`aa-m4-compare`, RX 9070 XT, 1920 × 1080, 60° FOV, `-PlayerSettings -ViewDistance 256`, ~426 FPS median, `22,982/22,982` frames paired, 6/6 `valid=True`, `0` dropped/omitted/incomplete, `60/64` max spans, `0` log/GL errors):**

| Leg | Mode | Flags | Paired Frames | Copy p95 | Resolve+Comp p95 | Total AA p95 | Delta vs `curr` mean (`81.36 µs`) | `vh:lod opaque` p95 |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | `current` | 0 | 3,813 / 3,813 | 17.00 µs | 67.28 µs | **81.24 µs** | — (A/A: `+0.24 µs`) | 738.01 µs |
| 2 | `adaptive` | 0 | 3,847 / 3,847 | 16.79 µs | 67.79 µs | **81.60 µs** | **+0.24 µs** | 732.63 µs |
| 3 | `adaptive-round` | 2 | 3,833 / 3,833 | 16.48 µs | 72.12 µs | **85.36 µs** | **+4.00 µs** (`+3.76 µs` over `adaptive`) | 735.22 µs |
| 4 | `adaptive-m4` (60 FPS) | 3 | 3,833 / 3,833 | 16.32 µs | 72.04 µs | **85.32 µs** | **+3.96 µs** | 735.31 µs |
| 5 | `adaptive-m4-120` (120 FPS) | 3 | 3,831 / 3,831 | 16.22 µs | 72.00 µs | **85.56 µs** | **+4.20 µs** | 734.88 µs |
| 6 | `current` | 0 | 3,825 / 3,825 | 16.60 µs | 68.11 µs | **81.48 µs** | — | 734.92 µs |

- Cumulative M4 delta is **~+4.0 µs p95** (4% of the `+100 µs` budget); `adaptive-m4` had two single-frame AA outliers (`2.93 / 3.72 ms`) coinciding with 7–8 ms GC pauses; `RGBA32F` history remains deferred (unmeasured). Both Opus 5.5 and Astra 6.3 returned **`[APPROVE]`** in Round 3 for owner playtesting.

### 5. Owner Live Playtest (`0.5.5-dev.26`) & Moving Moiré Diagnosis (Round 4)

- Packaged `dist/dodenslandscapes_0.5.5-dev.26.zip` (`1,425,390` bytes, `98` entries, `0` `.pdb`s, SHA-256 `E1D1911B5A8A34D84BC491092FBD35011E2E5C278F00C384860B6D15CF71D0C8`), copy-installed in both local Mods profiles preserving older zips.
- **Owner's live verdict on RX 9070 XT:**
  - All comparison modes look better than `current`; adaptive modes look nicer than `trial`.
  - `adaptive-m4` (60 FPS anchor) feels noticeably too slow to settle when coming to a still (~425 FPS -> ~7× longer memory) — **ruled out**.
  - `adaptive`, `adaptive-round`, and `adaptive-m4-120` all looked great and nearly indistinguishable -> **`adaptive-round` chosen as working base**, keeping `adaptive-m4-120` as challenger.
  - **Remaining defect identified:** Moving **Moiré** during any camera rotation (even standing in place, strongest when pitching up/down, worst by far on snow-capped blocks with white tops over dark side walls, faint at mid-distance and not an issue in vanilla).
- **Round 4 3-AI diagnosis (Opus 5.5 & Astra 6.3, G513):** Distant snow tops viewed nearly edge-on foreshorten to `0.1–0.4 px` tall on a `~1–3 px` vertical staircase period, aliasing into broad rolling 10–20 px Moiré waves under single-sample rasterization. In `lodtaaresolve.fsh`, pure camera rotation sets `moving = 1.0`, forcing 100% hard `3×3` `ClipToBox` even though rigid rotation causes zero disocclusion on static distant terrain; in Moiré dark troughs where all 9 pixels miss the thin snow tops, `ClipToBox` collapses to wall color and discards converged history (Astra's 1D model: `63.6%` uniform neighborhoods, `-27.5/255` mean snow erasure; widening jitter alone without relaxing rotation clip worsened 0.5 px/frame beat RMS by `+59%`). Agreed next step: build a true 3D triangle snow-staircase `--suite moire` GPU fixture, then test rotation/parallax-aware `ClipToBox` (`adaptive-rigid`, ~0–1 µs) paired with moving Y-jitter before considering any terrain-shader sub-pixel pre-filter.

---

## Delivered

- **Build checkpoint commit on `main` (local only, not pushed):**
  - `a7bac77` — `0.5.5-dev.26`: Distant AA overhaul M0–M4 (`LodScreenScale.cs`, `LodTerrainRenderer.Taa.cs`, `LodTerrainRenderer.cs`, `LodFrameCapture.cs`, `LodFrameGpuQueries.cs`, `VintageHorizonsModSystem.cs`, `lodtaaresolve.fsh`, `BenchRoute.cs`, `BenchModSystem.cs`, `scripts/bench-windows.ps1`, `scripts/taa-check.py`, `scripts/taa-experiments.py`, `scripts/taa-frame-report.py`, `DistantAntiAliasingChecks.cs`, `BenchRouteChecks.cs`, `GpuRendererChecks.cs`).
- **Playable test artifact:** `dist/dodenslandscapes_0.5.5-dev.26.zip` (`1,425,390` bytes, `98` entries, `0` `.pdb`s, SHA-256 `E1D1911B5A8A34D84BC491092FBD35011E2E5C278F00C384860B6D15CF71D0C8`), copy-installed in both local Mods profiles preserving older zips.
- **Verification:**
  - `taa-frame-report.py --self-test`: **14/14 PASS** (Harness-tested).
  - `taa-check.py --suite parity,legacy,m4`: **PASS** identically on `1.22.0` and `1.22.7`, including `0/48` `HEAD` bit-diff for `adaptiveFlags=0` (Harness-tested).
  - Release build (`0` warnings, `0` errors) and `VintageHorizons.Checks` (**111,840 assertions, 0 failures**, `distant anti-aliasing: 229 ok`) on both `1.22.0` and `1.22.7` (Built / Harness-tested).
  - Isolated 6-leg Release RX 9070 XT benchmark `aa-m4-compare` (`22,982/22,982` frames, 6/6 `valid=True`, `+4.0 µs` p95) (Integration-tested).
  - Live owner playtest on RX 9070 XT across all six compare modes (Human-tested).

## Decisions

- **Decision 181 (`0.5.5-dev.26`):** Adopt session-only `.dltaa compare` infrastructure (`current | trial | adaptive | adaptive-round | adaptive-m4 | adaptive-m4-120 | clear`), transactional `LodTaaCommitState` (requiring both draw and GL state restore), tight inner GPU capture spans (`HitchLodTaaCopy` + `HitchLodTaa` with outer `timeGpu: false`), CPU-only M2+M3 adaptive schedule (Original 8 gradual: moving `0.50` sharpen / `0.50` nudge / `0.92` blend -> 50 ms confirmed stop -> 200 ms anchored ramp to `0.25` sharpen / `1.00` parked nudge), and split `adaptiveFlags` (`0` = bit-exact legacy `HEAD` branch, bit `1` = `px/s` + `exp2` time scaling outside spatial ramp, bit `2` = bit-exact GLSL 3.30 `RoundHalfRgb`). Rejected M5 confidence-drop and `lodtaacomposite.fsh` vanilla-neighbor guard offline; retired 60 FPS `adaptive-m4` after owner playtest (too slow to settle at ~425 FPS) and locked **`adaptive-round`** as the working base (with `adaptive-m4-120` retained as challenger) ahead of moving Moiré work.

## Traps

- **G510:** AMD RDNA4 `RGBA16F` ROP truncates toward zero, causing `-12.38/255` upward step latching even at 60 FPS (`stillFeedback = 0.99`) and total freeze at 240 FPS; naive symmetric `(-0.5, +0.5)` ULP dither drifts `-23.77/255` downward. Use bit-exact GLSL 3.30 `RoundHalf` outputting exact representable IEEE-754 FP16 values (`+3.76 µs` p95 on RX 9070 XT).
- **G511:** Rewriting `mix(current, previous, share)` as `previous + (current - previous) * (1.0 - share)` (or multiplying `motion * 1.0`) breaks bit-exact `current`/`trial` parity on AMD (`99/144` frames differed up to `0.249/255`). Preserve the exact legacy expression sequence inside `if (adaptiveFlags == 0)` and guard with a direct GPU bit-parity check against baseline `06a236c`.
- **G512:** In OpenGL harnesses, `glDisable(GL_DEPTH_TEST)` suppresses depth buffer writes even when `glDepthMask(True)`, and `glClear(GL_DEPTH_BUFFER_BIT)` is a no-op when `glDepthMask(False)`. Use `GL_ALWAYS` with depth test enabled for depth-writing full-screen passes and enable `glDepthMask(True)` before depth clears.
- **G513:** Distant snow-capped staircases foreshorten tops to `0.1–0.4 px` tall, aliasing into broad rolling Moiré waves under single-sample rasterization during pure camera rotation; keying 100% `3×3` `ClipToBox` to `1.0 - stillness` collapses dark-trough neighborhoods to wall color and discards converged history even though rigid rotation creates zero disocclusion (and widening jitter alone without relaxing rotation clipping can worsen beat amplitude).

## Flagged and unverified

- **Judgement calls awaiting human review:**
  - Choosing the final shipping AA behavior and whether to promote defaults / remove temporary `.dltaa compare` modes after moving Moiré candidates are evaluated.
  - Whether residual moving grain after rotation-aware clipping (`adaptive-rigid`) warrants a separate terrain-shader sub-pixel step pre-filter (which would affect distant hillside appearance and require a mesher cliff guard).
- **Claims lacking full verification / pending follow-ups:**
  - Moving Moiré fixture (`--suite moire` real 3D triangle staircase) and `adaptive-rigid` / anisotropic Y-jitter candidates are designed (Round 4) but not yet built or measured.
  - Pre-checkpoint tooling follow-ups from Round 3 review: pin baseline commit `06a236c` (with expected shader hash) instead of `HEAD` in `scripts/taa-check.py` and `scripts/taa-experiments.py`, clarify `.dltaa` help wording (`blend` is fixed at `0.92` in adaptive modes while `0` sharpen/nudge are preserved), optional 2-hash `RoundHalf` trim, and a 10 s finalist benchmark (7.5 s pan + 2.5 s hold) so the full hold is captured.
  - `RGBA32F` history remains deferred and unmeasured.
