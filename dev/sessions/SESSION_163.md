# Session 163 — Distant Anti-Aliasing Moiré Elimination, Strafing Snow Retention & M6 Default Promotion

**Date:** `2026-12-17`
**Branch/commit:** `main` (`671b1f9` for `0.5.5-dev.31`; `02543d8` `dev.30`, `8b78e59` `dev.29`, `e6bbe63` `dev.28`, `4ceebe8` `dev.27`)
**Mod version:** `0.5.5-dev.31`
**Assist protocol / blob / schema:** `1 / 5 / 6` (unchanged; client config gains `TaaModel = 2` for one-time AA dial migration)

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Session 162 (`0.5.5-dev.26`, `a7bac77`) completed Milestones M0–M4 of [PLAN_DISTANT_ANTI_ALIASING](../plans/PLAN_DISTANT_ANTI_ALIASING.md), establishing the offline OpenGL harness (`scripts/taa-check.py`), bit-exact `RoundHalfRgb` on AMD RDNA4 (`+4.0 µs` p95 on RX 9070 XT), and the CPU adaptive schedule. Owner playtesting confirmed adaptive modes clearly beat `current` and `trial` and ruled out the 60 FPS anchor, while exposing one dominant remaining defect: moving Moiré waves across snow-capped hillsides (`white top ~0.86` over `dark wall ~0.13`) during camera movement (G513).

This session ran Rounds 5–14 of 3-AI design and review with Claude Opus 5.5 (high) and ChatGPT Astra 6.3 (high) to solve moving Moiré across rotation, forward travel, and sideways strafing, calibrate preferred sharpening, and promote the winning path to default (Milestones M5–M6).

## Work narrative

### 1. Real 3D snow-staircase Moiré fixture & rotation-aware clipping (`0.5.5-dev.27`, `4ceebe8`)
- Built hardware-rasterized 3D triangle staircase `--suite moire` in `scripts/taa-check.py` (`VBO`/`VAO`, `D24` depth + `beforeDepth`, `RGBA16F` primary/history, production `lodtaaresolve` + `lodtaacomposite`, `16×16` vs `32×32` GPU supersampled reference validated at `0.2685/255` RMSE).
- Passed all 5 fidelity gates reproducing owner-reported bands (`band 5.20–6.00`, `ripple 10.10`, snow erasure `bias -23.1 to -26.3/255`, pitch > yaw, snow >> grass, stationary convergence).
- Added `adaptiveFlags` bit 2 (`4`, `adaptive-rigid` `flags = 6` and `adaptive-rigid-120` `flags = 7`): decouples `ClipToBox` from `1 - stillness` on owned cached terrain so rigid camera rotation retains accumulated subpixel snow coverage while preserving full clipping at translation parallax, vanilla/sky edges, and 4×4 vanilla footprints (`-39%` to `-51%` band RMS, `-69%` to `-75%` ripple, unbiased snow `-0.1` to `-0.2/255`).
- Owner live verdict: *"The adaptive-rigid-120 looks the best. It genuinely looks good. And the Moire effect has been diminished significantly when panning the camera. Though, actively moving TOWARDS or AWAY from terrain with snow still strongly produces the Moire effect."*

### 2. Forward-travel Moiré elimination & per-axis motion nudge (`0.5.5-dev.28`, `e6bbe63`)
- Replaced uniform world translation speed with projective parallax `parallaxPx = length(cameraDelta) * blockScale / vz`, `rotationClip` reprojection, and a 2×2 Catmull-Rom anti-ringing clamp (`adaptiveFlags` bit 3 / `8`, `flags = 15`), paired with per-axis hysteretic motion nudge (`1.00 ↔ 0.50`, `12 / 8 px/s`) keeping full vertical Y-jitter during forward travel and yaw steering (`fwd+steer` band RMS `9.10 → 2.94`, `-68%`; `near-cached fwd` bias `-13.8 → +0.2/255`; history cliff gradient `100.2%`).
- Owner live verdict: *"Fantastic! Looks great!"*, while identifying one remaining artifact: sideways strafing caused distant snowy terrain to lose white brightness while moving and flash back bright upon stopping.

### 3. Strafing snow white-loss fix via slope-aware disocclusion probe (`0.5.5-dev.29`, `8b78e59`)
- Diagnosed the owner's Radeon ReLive replay (`284 FPS`, `Reach = 32 px` in force): `smoothstep(0.25, 1.0, parallaxPx)` triggered blanket `ClipToBox` across continuous snowy hillsides during sideways strafing, compounding at high frame rates to erase `-17.4` to `-36.7/255` of snow brightness (G514).
- Added `adaptiveFlags` bit 4 (`16`, `adaptive-probe-120`, `flags = 31`, `lodtaaresolve.fsh` SHA-256[:16] `27935400ee157591`): contiguous 1-px `sceneDepth`-only downstream parallax probes (`probeCount = min(18, 2 + int(ceil(8.0 * parallaxPx)))`) using an affine reciprocal-depth slope trend (`invZTap > 1.05 * max(invZC, invZC + dot(invZGrad, vec2(tap - texel)))`) ahead of the 4×4 `prevVanilla` / 2×2 history loop (G515).
- Harness-verified on RX 9070 XT: strafe snow loss dropped `-36.7 → -0.2 / -0.3 / -0.5/255`; all 9 thin-pole & wide-ridge cached-occluder fixtures (`r = 0.125..0.92`, including `60 FPS + 300 px/s yaw`) held `<= 0.25/255` (flipped-sign negative control `76.5/255`); 3.5° grazing plain vertical flight improved `-15.3 → -3.5/255`; `0/48` bit-exact parity across all 4 pinned shader baselines (`06a236c`, `4ceebe8`, `e6bbe63`).
- Owner live verdict: *"NAILED IT! Stellar job! This is just about 100% perfect."*

### 4. Sharpening calibration (`0.5.5-dev.30`, `02543d8`) & M6 Default Promotion (`0.5.5-dev.31`, `671b1f9`)
- Added a temporary session-only `.dltaa compare sharpen [0-1] [still 0-1]` dial in `dev.30`. Owner settled on **`0.70` moving / `0.35` still** (*"I think I settled on .dltaa compare sharpen 0.7. I paid attention to my FPS. It's been essentially identical to the current tlaa setting. Fantastic job!"*) and explicitly waived the isolated RX 9070 XT GPU benchmark (*"I think we can skip 1. Performance is solid."*).
- Promoted `adaptive-probe-120` @ `0.70 / 0.35` sharpen directly to default in **`0.5.5-dev.31`** (`671b1f9`) while keeping `lodtaaresolve.fsh` (`27935400ee157591`) and `lodtaacomposite.fsh` byte-identical:
  - Promoted `LodTaaMath` defaults (`DefaultFeedback = 0.92f` keeping `MaxFeedback = 0.97f`, `DefaultSharpen = 0.70f`, `DefaultNudge = 1.00f`; `Reach = 2.5`, `Still = 0.99`, `Clip = 2.25` unchanged) and wired all 6 `.dlconfig` sliders directly into the promoted path (`Current`: `flags = 31`, `120 FPS` anchor, `UsesAdaptiveSchedule = true`, `UsesMotionNudge = true`).
  - Replaced implicit `target > 0.75f` hysteresis with explicit `NarrowX` / `NarrowY` latches in `LodTaaAdaptiveState` so hysteresis works at any `live.Nudge` including `<= 0.75` (G516).
  - Added uninitialized `VintageHorizonsConfig.TaaModel` (`CurrentTaaModel = 2`) and one-time `ResetOutdatedTaaDials(configLoaded)` upgrading untouched `0.5.4` defaults (`0.97→0.92`, `1.00→0.70`, `0.50→1.00`) while preserving custom values (including custom `Reach`) and explicit zeroes.
  - Trimmed `.dltaa compare` to `[current|legacy|clear]` (with `legacy` using frozen `0.5.4` blend/sharpen/nudge/still while preserving live `Reach` and `Clip`, `flags = 0`, frame-count stillness), emitted `variant = "current-m6"` / `"legacy"` and `effectiveNudgeX`/`Y` in `.dlframe` diagnostics, and updated VTML-safe slider tips.

---

## Delivered

- **Source (`4ceebe8`, `e6bbe63`, `8b78e59`, `02543d8`, `671b1f9`):**
  - `VintageHorizons/assets/dodenslandscapes/shaders/lodtaaresolve.fsh` (`27935400ee157591`, ASCII-only, byte-identical across `dev.29`–`dev.31`).
  - `VintageHorizons/src/Render/LodScreenScale.cs`, `LodTerrainRenderer.Taa.cs`, `LodFrameCapture.cs`, `VintageHorizons/src/Gui/LodTaaSliders.cs`, `VintageHorizons/src/VintageHorizonsModSystem.cs`.
- **Tests & verification tooling:**
  - `tests/VintageHorizons.Checks/DistantAntiAliasingChecks.cs` (`327 ok`, covering promoted defaults, trimmed `current`/`legacy` compare modes, explicit-state hysteresis across `Nudge in {0.0, 0.30, 0.60, 0.75, 1.00}`, live `Blend`/`Sharpen` pass-through, and the 7-case `MigrateConfigDials` suite).
  - `scripts/taa-check.py` (3D staircase `--suite moire`, strafe snow at `Reach = 2.5 / 19.5 / 32.0`, 9 cached-occluder fixtures + flipped-sign negative control, 3.5° grazing vertical flight, `promoted-m6` mode, and 4 pinned shader parity baselines).
  - Dual-target Release builds (`VintageHorizons` + `VintageHorizonsBench`: `0` warnings / `0` errors) and full `VintageHorizons.Checks`: **`111,938` assertions, `0` failures** on both `1.22.0` and `1.22.7`.
- **Playable artifacts:**
  - `dist/dodenslandscapes_0.5.5-dev.31.zip` (`1,407,952` bytes, `98` entries, `0` `.pdb`s, `resolve_sha16 = 27935400ee157591`, SHA-256 `214CDAAA021E3F56A436AE2FC3DAD704316D3BD32C7F39168FD5F93E54580457`), copy-installed in both local Mods profiles preserving older zips.
- **Documentation:** Updated `PLAN_DISTANT_ANTI_ALIASING.md` §8, `STATUS.md`, `CHANGELOG.md`, `dev/TODO.md`, `dev/history/DONE.md`, `dev/ARCHITECTURE.md` (decision 182), `dev/GOTCHAS.md` (G514–G516), `dev/sessions/INDEX.md`, and `dev/sessions/SESSION_163.md`; verified zero tracked failures in `dev/DocCheck.ps1`.

## Decisions

- **Decision 182:** Promoted `adaptive-probe-120` @ `0.70 / 0.35` sharpen (`flags = 31`, `120 FPS` anchor) to default while keeping `lodtaaresolve.fsh` byte-identical (`27935400ee157591`) so AMD FMA compilation stays untouched and all 4 pinned parity checks (`06a236c`, `4ceebe8`, `e6bbe63`) remain executable.
- **Selective one-time config migration (`TaaModel = 2`):** Chose to upgrade only values matching old `0.5.4` defaults rather than resetting all AA dials unconditionally, so custom player settings (like `Reach = 19.5` or explicit `0` bypasses) are preserved.
- **Rejected alternatives:**
  - Blanket `smoothstep(0.25, 1.0, parallaxPx)` clipping during translation (erased `-17` to `-37/255` snow brightness while strafing).
  - Terrain-shader sub-pixel snow pre-filtering (not needed once TAA-side rotation/parallax clipping, per-axis motion nudge, and slope-aware probes solved Moiré across pan, forward travel, and strafing).
  - Removing intermediate `adaptiveFlags` branches in `lodtaaresolve.fsh` during promotion (risked AMD compiler drift for 0 cycles of uniform-branch savings).

## Traps

- **G514:** Keying `ClipToBox` directly to `parallaxPx` causes sideways strafing to erase distant snow brightness (`-17` to `-37/255`). Key translation clipping to contiguous downstream depth disocclusion probes instead.
- **G515:** Fixed-radius or flat-depth disocclusion probes miss fast-moving cached occluders (`41–97/255` trails at `r = 0.125 / 0.92`) and false-trigger on grazing slopes. Scale probe count to `min(18, 2 + int(ceil(8.0 * parallaxPx)))` and test `invZTap > 1.05 * max(invZC, invZC + dot(invZGrad, vec2(tap - texel)))`.
- **G516:** Inferring hysteresis state from a scaled target (`target > 0.75f`) breaks whenever the user sets `live.Nudge <= 0.75f`. Store explicit `bool NarrowX` / `NarrowY` latches instead.

## Flagged and unverified

- **Judgement calls awaiting human review (non-blocking P3 from Opus Round 14):**
  - Confirm whether `Still` (`0.99`) anchored at `120 FPS` counts as an accepted change in meaning (owner played and approved it as-is).
  - Confirm whether the promoted internal constants (`12/8 px/s` turn-nudge thresholds, `0.5` ratios, ramp times, probe `1.05` depth ratio and `18`-tap cap) remain fixed internals or should later become Developer-tab dials.
- **Claims lacking full independent verification:**
  - **Final probe-path GPU cost:** Owner-observed as *"essentially identical to the current tlaa setting"*; isolated RX 9070 XT GPU timing of the final `flags = 31` probe path was explicitly waived by the owner and remains unmeasured (last isolated measurement was `0.5.5-dev.26` `adaptive-m4-120 = 85.56 µs` vs `current = 81.36 µs`).
  - **`0.5.5-dev.31` live smoke check:** `dev.27`–`dev.30` were owner-played live on RX 9070 XT; `0.5.5-dev.31` itself is built, check-verified, and harness-verified (`promoted-m6`) but not yet live-launched by the owner to observe the one-time config migration log line in play.
  - **`promoted-m6` harness parity check (Astra Round 14 P2):** Compares rounded aggregate metrics against `adaptive-probe-120 @ 0.70/0.35` (plus 2,664 schedule snapshots verified zero-diff by Astra) rather than raw framebuffer pixels.
