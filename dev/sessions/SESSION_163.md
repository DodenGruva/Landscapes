# Session 163 — Distant Anti-Aliasing Moiré Elimination, Strafing Snow Retention & M6 Default Promotion (`0.5.5-dev.27`–`0.5.5-dev.31`)

**Date:** `2026-12-17`
**Versions:** `0.5.5-dev.27` (`4ceebe8`), `0.5.5-dev.28` (`e6bbe63`), `0.5.5-dev.29` (`8b78e59`), `0.5.5-dev.30` (`02543d8`), **`0.5.5-dev.31`** (local commit, not pushed)
**Target / Verification:** Built & verified on `1.22.0` (`111,938` assertions, `0` failures, `0` Release warnings) and `1.22.7` (`111,938` assertions, `0` failures, `0` Release warnings); offline OpenGL harness `scripts/taa-check.py --suite parity,legacy,contamination,m4,moire` passing (`0/48` bit-exact parity across all 4 pinned shader baselines, `lodtaaresolve.fsh` SHA-256[:16] `27935400ee157591`); `dev/DocCheck.ps1` passing.
**Collaboration:** 3-AI design and code review across Rounds 5–14 (Antigravity, Claude Opus 5.5 high, ChatGPT Astra 6.3 high; unanimous `[APPROVE]` on every build including final M6 sign-off).

## Summary

Completed the Distant Anti-Aliasing Overhaul ([PLAN_DISTANT_ANTI_ALIASING](../plans/PLAN_DISTANT_ANTI_ALIASING.md), Milestones M5–M6; decision 182, G514–G516):

1. **Real 3D snow-staircase Moiré fixture & rotation-aware clipping (`0.5.5-dev.27`, `4ceebe8`):**
   - Built hardware-rasterized 3D triangle snow-staircase `--suite moire` in `scripts/taa-check.py` (with `16×16` vs `32×32` reference validated at `0.2685/255` RMSE and 5 fidelity gates reproducing owner-reported bands and `-23.1` to `-26.3/255` snow erasure).
   - Added `adaptive-rigid` (`flags = 6`) and `adaptive-rigid-120` (`flags = 7`): decouples `ClipToBox` from `1 - stillness` on owned cached terrain, relaxing clipping during rigid rotation while preserving full clipping at translation parallax, vanilla/sky boundaries, and 4×4 vanilla footprints (`-39%` to `-51%` band RMS, `-69%` to `-75%` band ripple, unbiased snow `bias = -0.1` to `-0.2/255`).
   - Owner live verdict: *"The adaptive-rigid-120 looks the best. It genuinely looks good. And the Moire effect has been diminished significantly when panning the camera. Though, actively moving TOWARDS or AWAY from terrain with snow still strongly produces the Moire effect."*

2. **Forward-travel Moiré elimination & per-axis motion nudge (`0.5.5-dev.28`, `e6bbe63`):**
   - Replaced uniform translation speed with projective parallax `parallaxPx = length(cameraDelta) * blockScale / vz` + `rotationClip` reprojection + 2×2 Catmull-Rom anti-ringing clamp (`adaptiveFlags` bit 3 / `8`, `flags = 15`), paired with explicit per-axis hysteretic motion nudge (`1.00 ↔ 0.50`, `12 / 8 px/s` thresholds) so forward travel and yaw steering keep full vertical Y-jitter on snow staircases while fast turns narrow the turning axis (`fwd+steer` band RMS `9.10 → 2.94`, `-68%`; `near-cached fwd` bias `-13.8 → +0.2/255`; history cliff gradient `100.2%`).
   - Owner live verdict: *"Fantastic! Looks great!"*, reporting one remaining issue: sideways strafing caused distant snowy hills to lose white brightness while moving and flash back bright when stopping.

3. **Strafing snow white-loss fix via slope-aware disocclusion probe (`0.5.5-dev.29`, `8b78e59`, G514–G515):**
   - Reproduced the owner's Radeon ReLive replay (`284 FPS`, `Reach = 32 px` in force): `smoothstep(0.25, 1.0, parallaxPx)` triggered blanket `ClipToBox` across continuous snowy mountains during sideways strafing (`-17.4` to `-36.7/255` snow brightness loss).
   - Added `adaptive-probe-120` (`adaptiveFlags` bit 4 / `16`, `flags = 31`, `lodtaaresolve.fsh` SHA-256[:16] `27935400ee157591`): contiguous 1-px `sceneDepth`-only downstream parallax probes (`probeCount = min(18, 2 + int(ceil(8.0 * parallaxPx)))`) using an affine reciprocal-depth slope trend (`invZTap > 1.05 * max(invZC, invZC + dot(invZGrad, vec2(tap - texel)))`) running ahead of the 4×4 `prevVanilla` / 2×2 history loop.
   - Harness-verified on RX 9070 XT: strafe snow loss dropped from `-36.7/255` to `-0.2 / -0.3 / -0.5/255`; all 9 cached-occluder thin-pole and wide-ridge fixtures (`r = 0.125..0.92`, including `60 FPS + 300 px/s yaw`) held `<= 0.25/255` (flipped-sign negative control `76.5/255`); 3.5° grazing plain vertical flight improved from `-15.3` to `-3.5/255`; `0/48` bit-exact parity across all 4 pinned controls (`06a236c`, `4ceebe8`, `e6bbe63`).
   - Owner live verdict: *"NAILED IT! Stellar job! This is just about 100% perfect."*

4. **Sharpening dial calibration (`0.5.5-dev.30`, `02543d8`) & Milestone M6 Default Promotion (`0.5.5-dev.31`):**
   - Added a temporary session-only `.dltaa compare sharpen` dial (`dev.30`); owner settled on **`0.70` moving / `0.35` still** (*"I think I settled on .dltaa compare sharpen 0.7. I paid attention to my FPS. It's been essentially identical to the current tlaa setting. Fantastic job!"*) and explicitly waived the isolated RX 9070 XT GPU benchmark (*"I think we can skip 1. Performance is solid."*).
   - Promoted `adaptive-probe-120` @ `0.70 / 0.35` sharpen directly to default in **`0.5.5-dev.31`** while keeping `lodtaaresolve.fsh` (`27935400ee157591`) and `lodtaacomposite.fsh` byte-identical:
     - Promoted `LodTaaMath` defaults: `DefaultFeedback = 0.92f` (`MaxFeedback` kept `0.97f`), `DefaultNudge = 1.00f`, `DefaultSharpen = 0.70f` (`Reach = 2.5f`, `Still = 0.99f`, `Clip = 2.25f` unchanged).
     - Wired all 6 live `.dlconfig` dials directly into the promoted adaptive path (`Current`: `flags = 31`, `120 FPS` anchor, `UsesAdaptiveSchedule = true`, `UsesMotionNudge = true`), replacing implicit `target > 0.75f` hysteresis with explicit `NarrowX` / `NarrowY` latches (`G516`) so hysteresis holds at any `live.Nudge` (including `<= 0.75`).
     - Added uninitialized `VintageHorizonsConfig.TaaModel` (`CurrentTaaModel = 2`) and one-time `ResetOutdatedTaaDials(configLoaded)` upgrading untouched 0.5.4 defaults (`0.97→0.92`, `1.00→0.70`, `0.50→1.00`) while preserving customized values (such as custom `Reach`) and explicit zeroes.
     - Trimmed `.dltaa compare` to `[current|legacy|clear]` (with `legacy` using frozen 0.5.4 blend/sharpen/nudge/still while preserving live `Reach` and `Clip`, `flags = 0`, frame-count stillness), emitted `variant = "current-m6"` / `"legacy"` plus `effectiveNudgeX` / `effectiveNudgeY` in `.dlframe` `taaDiagnostics`, and updated `LodTaaSliders.cs` tips (VTML-safe).
   - Verified `promoted-m6` in `scripts/taa-check.py` (bit-exact history parity with `adaptive-probe-120`, matching `0.70/0.35` display metrics, strafe snow `-0.28/255` at both `Reach = 2.5` and `Reach = 19.5`, cached-occluder trails `<= 0.44/255`, grazing vertical `-3.51/255`, contamination `d1..d4` pass), dual-target Release builds + full `VintageHorizons.Checks` (`111,938` assertions, `0` failures on both `1.22.0` and `1.22.7`), and packaged `dist/dodenslandscapes_0.5.5-dev.31.zip` (`1,407,952` bytes, `98` entries, `0` `.pdb`s, SHA-256 `214CDAAA021E3F56A436AE2FC3DAD704316D3BD32C7F39168FD5F93E54580457`), copy-installed in both local Mods profiles preserving older zips.

## Evidence & Open Items

- **Performance evidence:** Final probe-path GPU performance is **owner-observed** (*"essentially identical to the current tlaa setting"*); isolated GPU timing of the final `flags = 31` probe path was explicitly waived by the owner and remains unmeasured (last isolated RX 9070 XT measurement was `0.5.5-dev.26` `adaptive-m4-120 = 85.56 µs` vs `current = 81.36 µs`).
- **Owner follow-up questions (non-blocking P3 from Opus Round 14):**
  1. Whether `Still` (`0.99`) anchored at 120 FPS counts as an accepted change in meaning (owner played and approved it as-is).
  2. Whether the promoted internal constants (`12/8 px/s` turn-nudge thresholds, `0.5` ratios, ramp times, probe `1.05` depth ratio and `18`-tap cap) remain fixed internals or should become Developer-tab dials later.
- **Playtest check:** Verify one-time config upgrade and promoted defaults directly in `0.5.5-dev.31` (saved `Reach = 19.5` preserved, untouched `0.97 / 1.00 / 0.50` upgraded once to `0.92 / 0.70 / 1.00`).
