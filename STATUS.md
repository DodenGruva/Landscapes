# Doden's Landscapes - status

> Tier 2: current state and verification evidence. Historical measurements and development
> narrative live in the sessions; durable design lives in `dev/ARCHITECTURE.md`.

**Status date:** `2026-12-18`
**Mod version:** `0.5.5-dev.35` (`2bb5ce9`; `dev.34` `4a7c4ba`, `dev.33` `e647fc4`, [Session 165](dev/sessions/SESSION_165.md)), built and verified on `1.22.0` and `1.22.7`, copy-installed in both local Mods profiles (`dev.33`–`dev.34` owner-played on RX 9070 XT; `dev.35` built and harness/GPU-checked, awaiting live playtest). Last public release: `0.5.4` (tag `v0.5.4`, [Session 157](dev/sessions/SESSION_157.md)).
**Last accepted baseline:** `0.4.64` at commit `dd0394c`, accepted by the owner on 2026-09-12
**Active branch:** `main`. For earlier development checkpoints, see the [session index](dev/sessions/INDEX.md).
**Target:** intended for Vintage Story 1.22.5+; declares 1.22.0, where it was briefly tested; compiled on 1.22.7; .NET 10
**Source files:** `225` C# files under `VintageHorizons/src`
**Assist protocol:** `1` (feature bit 3 and append-only far-climate pair since `0.5.3-dev.6`; `AssistHello.MaxBlobFormat` field 7 since `0.5.4-dev.11`)
**Blob format:** `5` (native `libzstd` SoA delta format since `0.5.4-dev.11`; backward-compatible format-4 reads and background v5->v4 transcoding for `0.5.3` assist clients)
**Database schema:** `6` (column fingerprints carry their own rule version, now `2`)

## Current result

**0.5.5-dev.33-dev.35 (`e647fc4` to `2bb5ce9`, Session 165): vanilla-to-LOD seam eliminated (`7/8` water height + pre-`discard` fragment derivatives), `.dlhitch` defaulted off, and client/server logs condensed.** `dev.33`–`dev.34` were 3-AI designed and code-reviewed with Claude Opus 5.5 and ChatGPT Astra 6.3 (unanimous `[APPROVE]`; decisions 184–186, G519–G521). Verified on `1.22.0` and `1.22.7` (`112,914` assertions, `0` failures, `0` Release warnings; real AMD RX 9070 XT GPU OpenGL 3.3 Core compile/link of all 10 `lodterrain*` programs + 1,792 twig checks, all 6 `lodwater*`/`lodsilhouette` programs, `scripts/vanilla-shadow-check.py`, and `scripts/taa-check.py --suite parity`), packaged (`dist/dodenslandscapes_0.5.5-dev.35.zip`, `1,432,818` bytes, `98` entries, `0` `.pdb`s, SHA-256 `86316B09A8F2ABA8798DC4268F07C5D50A91CDB66ED78F2FAA24AF8CD42EA1DB`), and copy-installed in both local Mods profiles preserving older zips.

- **7/8 water height (`dev.33`, decision 184):** Lowered exposed `LiquidLevel == 7` cached water/lava top faces to `0.875` matching decompiled `ChunkTesselator.waterLevels[7] == 0.875f`, keeping shorelines, wet slabs, stacked liquids, and terraced river steps sealed (`WetSlabChecks.cs`, +40 assertions).
- **Pre-`discard` fragment derivatives (`dev.34`, decision 185, G519, G521):** Raw `.dlwater capture` (`20261218-061830-141-56c73b26`) proved the 1-px land dark seam (`60.9%` odd vs `0.0%` even rows) and water opaque-cyan seam (`98.3%` odd vs `0.0%` even rows) came from running `dFdx`/`dFdy` after `lodownershiptest.fsh`'s `discard;` on AMD OpenGL 2×2 pixel quads. Hoisted all screen-space derivatives to the top of `main()` before any `discard` across all 7 affected fragment shader files and added permanent static guard `StaticAssetChecks.FragmentDerivativesPrecedeDiscard` covering all 13 fragment shaders. **Owner live verification (`dev.34`, RX 9070 XT):** *"Brilliant! Seam is gone and invisible!"* (live capture `20261218-071632-942-9a7880a7`: `0/362` opaque water seam pixels; odd and even land rows matched at `0.9955` vs `0.9951`).
- **`.dltaa solidseam` removal, `.dlhitch` default off & condensed logging (`dev.35`, decision 186, G520):** Removed `dev.33`'s unneeded `.dltaa solidseam` toggle (`lodtaajitter.vsh`); defaulted `LodHitchRecorder.enabled = false`; silenced per-send server console/log spam (`sent N keys`, `offered N sections` gated behind `VINTAGEHORIZONS_STATS=1`, join sync moved to `Detail`); condensed `LodSilhouetteBuilder.Describe()` (`~996 → ~180–240` chars, 5-min unchanged-skipping cadence) and server/client startup & join bursts (`join-timeline` summary-only and `Stats after 30s` 1-line summary unless `VINTAGEHORIZONS_STATS=1`); fixed Dense Leaves `Origin == null` `NullReferenceException` spam in `TryReadTextureMean`; replaced 11 full-stack-trace `Error`/`Warning` dumps with concise `e.Message`; and made `.dlinfo` print a 3-line summary by default (`.dlinfo full` for complete counters). Awaiting owner live smoke test on `dev.35`.

[Session 165](dev/sessions/SESSION_165.md) records `0.5.5-dev.33` through `0.5.5-dev.35`.

## Previous checkpoints

**0.5.5-dev.32 (`f3b4612`, Session 164): vanilla and cached water shore foam & underwater murkiness normalized to vanilla's `3,000`-block far-plane depth scale.** 3-AI designed and code-reviewed with Claude Opus 5.5 and ChatGPT Astra 6.3 (unanimous `[APPROVE]`; decision 183, G331 reversed, G517–G518). Verified on `1.22.0` and `1.22.7` (`112,821` assertions, `0` failures, `0` Release warnings; `scripts/vanilla-shadow-check.py` passing `30` patched vanilla world+particle shader variants and GPU invariance fixtures across `zFar = 3,000..33,280`, `zNear = 0.025..0.1`), packaged (`dist/dodenslandscapes_0.5.5-dev.32.zip`, `1,431,978` bytes, `98` entries, `0` `.pdb`s, SHA-256 `A988EB1716F32F49909A3019DF60D78B21A5FB676248734130895497A96116AB`), and copy-installed in both local Mods profiles preserving older zips.

- **Root cause & G331 correction:** Decompiled `VintagestoryLib.dll` (`1.22.0` and `1.22.7`) confirmed `Camera.ZFar = 3000f` and recursive `ShaderRegistry.HandleIncludes`, so `ShaderProgramBase.Use()` automatically uploads live `ZNear`/`ZFar` to every shader including `fogandlight.fsh` (both vanilla and mod shaders). Extending `MainCamera.ZFar` (`8,704–33,280` blocks) shrank `linearDepth()` by `3000 / zFar`, inflating vanilla shore foam (`~1.28 → 3.7–14.2+` blocks) across entire lake basins and weakening underwater murkiness (`8.57 → 24.9–95.1` blocks) on both sides of the seam.
- **Vanilla & cached depth normalization:** Added decoupled `VanillaShadowShaderPatcher.TryPatchWaterDepthScale` covering all 8 vanilla underwater consumers (`chunkopaque`, `chunktopsoil`, `chunktransparent`, `chunkliquid`, `entityanimated`, `standard`, `particlescube`, `particlesquad`) without injecting shadow samplers into particles or failing shadows on missing/duplicate water anchors, tracked per-instance via `ConditionalWeakTable<ShaderProgramBase, object>` gated on active uniform location `>= 0` (G518). Unified exact and fallback normalized `vhUnderwaterMurkiness()` in `lodwatermurk.fsh`, removed redundant `vhLinearDepth`/`vhZNear`/`vhZFar` and normalized `vhShoreGap` directly on `linearDepth()` in `lodfragmentinputs.fsh`, kept `getSkyMurkiness()`/`vhSkyMurkiness()` untouched, and added session-only `.dlwater depthscale [on|off]` A/B (`vhWaterDepthNorm = 1`, displayed in the diagnostics side panel).
- **Owner playtest & open follow-up:** Owner confirmed on RX 9070 XT that water looks good overall (*"It all looks pretty good, except at certain angles, the bottom of certain water beds can appear bright/shimmer"*), confirming the distant/angled `D24` depth-buffer quantization risk flagged by Opus and Astra (G517). Tracked for follow-up under [TODO](dev/TODO.md) ("What Session 164 left open").

[Session 164](dev/sessions/SESSION_164.md) records `0.5.5-dev.32`.

**0.5.5-dev.27-dev.31 (`4ceebe8` to `671b1f9`, Session 163): Distant Anti-Aliasing overhaul M5–M6 complete — moving Moiré eliminated, strafing snow retention fixed, and promoted to default (`0.70 / 0.35` sharpen, one-time config upgrade).** Executed Milestones M5–M6 of [PLAN_DISTANT_ANTI_ALIASING](dev/plans/PLAN_DISTANT_ANTI_ALIASING.md) with 3-AI design and peer review across Rounds 5–14 (Antigravity, Claude Opus 5.5, ChatGPT Astra 6.3; unanimous `[APPROVE]`; decision 182, G514–G516). Verified on `1.22.0` and `1.22.7` (`111,938` assertions, `0` failures, `0` Release warnings; offline OpenGL `parity`/`legacy`/`contamination`/`m4`/`moire` passing including `promoted-m6` at `Reach = 2.5 / 19.5 / 32.0` and `0/48` pinned bit-parity diffs across all 4 shader baselines), packaged (`dist/dodenslandscapes_0.5.5-dev.31.zip`, `1,407,952` bytes, `98` entries, `0` `.pdb`s, `lodtaaresolve.fsh` SHA-256[:16] `27935400ee157591`, SHA-256 `214CDAAA021E3F56A436AE2FC3DAD704316D3BD32C7F39168FD5F93E54580457`), and copy-installed in both local Mods profiles preserving older zips. Owner-played `dev.27`–`dev.30` live on RX 9070 XT (*"NAILED IT! Stellar job! This is just about 100% perfect."* at `.dltaa compare sharpen 0.7`, observing FPS *"essentially identical to the current tlaa setting"* and explicitly waiving the isolated GPU benchmark — final probe GPU cost is owner-observed, isolated cost unmeasured).

- **Moving snow-staircase Moiré & forward-travel elimination (`dev.27`–`dev.28`):** Built hardware-rasterized 3D triangle staircase `--suite moire` in `scripts/taa-check.py` (5 fidelity gates). Added rotation-aware clipping (`adaptive-rigid-120`, `flags = 7`, cutting pitch Moiré ripple `-69%` to `-75%` and snow erasure `-26.3 → -0.2/255`), projective parallax `parallaxPx = length(cameraDelta) * blockScale / vz` + 2×2 Catmull-Rom anti-ringing clamp (`bit 3`, `flags = 15`), and per-axis hysteretic motion nudge (`1.00 ↔ 0.50`, `12/8 px/s`), cutting forward-travel Moiré `-68%` (`9.10 → 2.94`) and near-cached forward snow bias `-13.8 → +0.2/255`.
- **Strafing snow retention via slope-aware disocclusion probe (`dev.29`, G514–G515):** Replaced blanket `smoothstep(0.25, 1.0, parallaxPx)` clipping on continuous terrain with contiguous 1-px `sceneDepth`-only downstream probes (`bit 4`, `flags = 31`, `probeCount = min(18, 2 + int(ceil(8.0 * parallaxPx)))`) using an affine reciprocal-depth slope trend (`invZTap > 1.05 * invZRef`). Cut strafing snow brightness drop from `-36.7/255` to **`-0.2 / -0.3 / -0.5/255`** while keeping all 9 thin-pole & wide-ridge cached-occluder trails `<= 0.25/255` (flipped-sign negative control `76.5/255`) and improving 3.5° grazing vertical flight `-15.3 → -3.5/255`.
- **M6 Default Promotion, one-time migration & `.dltaa compare` cleanup (`dev.30`–`dev.31`, G516):** Kept `lodtaaresolve.fsh` (`27935400ee157591`) and `lodtaacomposite.fsh` byte-identical. Promoted `adaptive-probe-120` (`flags = 31`, `120 FPS` anchor, `Blend = 0.92`, `Sharpen = 0.70` moving / `0.35` still, `Nudge = 1.00` wide / `0.50` narrow; `Reach = 2.5`, `Still = 0.99`, `Clip = 2.25`) to default, wiring all 6 `.dlconfig` dials directly with explicit `NarrowX`/`NarrowY` hysteresis latches (verified across `Nudge in {0.0, 0.30, 0.60, 0.75, 1.00}`). Added uninitialized `TaaModel` (`CurrentTaaModel = 2`) and one-time `ResetOutdatedTaaDials` upgrading untouched 0.5.4 defaults (`0.97→0.92`, `1.00→0.70`, `0.50→1.00`) while preserving custom values (including custom `Reach` and explicit zeroes). Trimmed `.dltaa compare` to `[current|legacy|clear]` (`legacy` keeps live `Reach`/`Clip` with frozen 0.5.4 blend/sharpen/nudge/still and `flags = 0`), added `variant = "current-m6"` and `effectiveNudgeX`/`Y` to `.dlframe` diagnostics, and updated VTML-safe slider tips.

[Session 163](dev/sessions/SESSION_163.md) records `0.5.5-dev.27` through `0.5.5-dev.31`.

**0.5.5-dev.26 (`a7bac77`, Session 162): Distant Anti-Aliasing overhaul M0–M4 (`+4.0 µs` p95 on RX 9070 XT — 4% of `+100 µs` budget), six session-only `.dltaa compare` modes, bit-exact AMD FP16 rounding, and moving Moiré diagnosis.** Executed Milestones M0–M4 of [PLAN_DISTANT_ANTI_ALIASING](dev/plans/PLAN_DISTANT_ANTI_ALIASING.md) with 3-AI design and review (Antigravity, Claude Opus 5.5, ChatGPT Astra 6.3; decision 181, G510–G513). Verified on `1.22.0` and `1.22.7` (`111,840` assertions, `0` failures, `0` Release warnings; offline OpenGL `parity`/`legacy`/`m4` passing on both installs with `0/48` `HEAD` bit-diff on `adaptiveFlags=0`; `taa-frame-report.py` `14/14`), packaged (`dist/dodenslandscapes_0.5.5-dev.26.zip`, `1,425,390` bytes, `98` entries, SHA-256 `E1D1911B5A8A34D84BC491092FBD35011E2E5C278F00C384860B6D15CF71D0C8`), and copy-installed in both local Mods profiles preserving older zips. Benchmarked in an isolated 6-leg Release run (`22,982/22,982` frames) and owner-played live on RX 9070 XT; saved settings and defaults remain untouched.

- **Offline OpenGL harness, timing analyzer & transactional commit (`M0.1`–`M1.2`, G512):** Built `scripts/taa-check.py` (real `lodtaaresolve`/`lodtaacomposite` shaders, `D24` depth + `beforeDepth`, `RGBA16F` history, `parity`/`legacy`/`perspective`/`fp16`/`contamination`/`controls`/`m4`), `scripts/taa-frame-report.py` (`14/14` self-tests pairing spans strictly by submitted `frame` ID), and bench `@` post-settle triggers + `-StopHold`. Added transactional `LodTaaCommitState` (committing slot/stillness/phase only after both draw and GL restore succeed), tight GPU spans (`HitchLodTaaCopy` + inner `HitchLodTaa` with outer `timeGpu: false`) with `taaDiagnostics`, timer-free `FormatDistantAntiAliasingStatus()`, and session-only `.dltaa compare` cleared on dial edits, `OnLeaveWorld()`, and `Dispose()`.
- **CPU adaptive schedule, split M4 flags & bit-exact `RoundHalfRgb` (`M2`–`M4`, decision 181, G510–G511):** Selected Original 8 gradual offline (moving `sh=0.50, nu=0.50, bl=0.92` -> `50 ms` confirmed stop on unified per-second clock -> anchored `200 ms` ramps to `sh=0.25, nu=1.00`, `50 ms` sharpen return / instant `0.50` nudge snap on motion, preserving `0` sharpen/nudge bypass); dropped M5 confidence-drop and composite vanilla-neighbor guard offline. Kept `if (adaptiveFlags == 0)` bit-identical to unmodified `HEAD` (`0/48` frame diffs, G511) and split `adaptiveFlags` into bit `0` (`px/s` + `exp2` time scaling outside spatial ramp) and bit `1` (bit-exact GLSL 3.30 `RoundHalfRgb` fixing AMD RDNA4 `RGBA16F` truncation latching, G510).
  - **6-leg isolated Release RX 9070 XT benchmark (`aa-m4-compare`, 1920 × 1080, 60° FOV, `-PlayerSettings -ViewDistance 256`, ~426 FPS, `22,982/22,982` frames, 6/6 `valid=True`, `60/64` max spans, `0` errors):** `current` **`81.24 / 81.48 µs`** p95, `adaptive` **`81.60 µs`** (`+0.24 µs`), `adaptive-round` **`85.36 µs`** (`+4.00 µs`; `+3.76 µs` incremental for `RoundHalfRgb`), `adaptive-m4` **`85.32 µs`** (`+3.96 µs`), `adaptive-m4-120` **`85.56 µs`** (`+4.20 µs`); `vh:lod opaque` p95 `732.6–738.0 µs`.
- **Owner live playtest & moving Moiré next step (G513):** Owner confirmed all adaptive modes beat `current` and `trial`, ruled out 60 FPS `adaptive-m4` (slow settle at ~425 FPS), and saw nearly identical clean results across `adaptive`, `adaptive-round`, and `adaptive-m4-120` -> locked **`adaptive-round`** as working base (`adaptive-m4-120` as challenger). Remaining defect: moving Moiré during any camera rotation (especially pitching up/down on snow-capped white-top/dark-wall staircases), traced with Opus 5.5 and Astra 6.3 to `0.1–0.4 px` foreshortened snow tops combined with `1 - stillness` triggering 100% `3×3` `ClipToBox` collapse on pure rotation. Next: 3D triangle staircase `--suite moire` fixture + rotation-aware `adaptive-rigid` clip & moving Y-jitter tests ([TODO](dev/TODO.md), "What Session 162 left open").

[Session 162](dev/sessions/SESSION_162.md) records `0.5.5-dev.26`.

**0.5.5-dev.23-dev.25 (`4d916b4` to `00ec988`, Session 161): sub-10-second warm cached joins achieved (`19.5 s → 9.4 s` total / `+8.6 s` after control, `any 100%` `3.4 s`, `first mesh` `1.3 s`, `0/0/0` tick hitches, `0` errors).** Executed Checkpoints E–G of [PLAN_FASTER_CACHED_JOINS](dev/plans/PLAN_FASTER_CACHED_JOINS.md) with 3-AI design and peer review (Antigravity, Claude Opus 5.5, ChatGPT Sol 6.2; decisions 179–180, G506–G509). Verified on `1.22.0` and `1.22.7` (`111,733` assertions, `0` failures, `0` Release warnings), packaged (`dist/dodenslandscapes_0.5.5-dev.25.zip`, `1,416,515` bytes, SHA-256 `30F6D2684F0E8D5B43566B5267B44C950DB419E10C106C8B57F102DC3CD1A3D2`), and copy-installed in both local Mods profiles (preserving older zips). Owner-played `dev.23`–`dev.25` live on RX 9070 XT (16 logical CPUs, 12,567 cached sections, 32,768-block reach; `dev.25`: *"Visuals looked good. This was an incredibly successful implementation and fantastic optimization."*).

- **Starving-frame install borrowing & 6–9× storage decode overhaul (`dev.23`, decision 179, G506–G507):** Added `LodFrameLoadingBudget.InstallBudgetForFrame` borrowing `2.0 ms / 16 items` (overrun debt ceiling capped strictly at `3.0 ms`) only when `ActiveOrQueuedMeshes < MeshThreads && PendingMeshResults == 0`, while keeping `PumpSidePreloads` pre-schedule inside the `3.0 ms` ceiling so seam-hold neighbor admission stays intact (G507). Inspecting the live cache DB revealed `58%` of near-spawn L0 (`844/1,443`) and `45%` of near-spawn L1 (`492/1,097`) were legacy `v4` blobs making ~50k–100k per-item `BinaryReader` calls on `DeflateStream` (G506): replaced `DeserializeV4`'s column-count and run loops with bulk `bounded.ReadExactly(MemoryMarshal.AsBytes(...))` (`8.6×` faster cold / `9.3×` faster warm on 200 real L0/L1 blobs) and annotated `DeserializeV5Core` with `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` (27th pinned site in `AggressiveOptimizationSitesPinned`) plus `[AggressiveInlining]` on its per-run helpers (`2.2–2.7×` faster), slashing live `storage-split:` decode time **6.34×** (`5,188.3 → 818.7 ms`) and bringing `dev.23` under 10 s after control (`10.6 s` total / `+9.6 s` after control, `8.8 s` at `1,200` meshes, `5.3 s` `any 100%`).
- **Diagnostic C1 A/B test (`dev.24`, reverted in `dev.25`):** Tested exact-wave same-lane `W+1` look-ahead (`TryFindRequestableAtWave`) after `dev.23`'s read-only `look-ahead` counter reported `706` same-lane blocked frames (`367` inner + `339` outward). Live A/B proved the `~535 ms` `t = 3.1..3.6 s` `0%`-worker freeze survived C1 (`10.9 s` full target, `+20` seam repairs, `+30` overrun skips) and isolated the true root cause to `RefreshSeasonalState()`.
- **Budgeted seasonal refresh & sampled-prefix tint readiness (`dev.25`, decision 180, G508–G509):** Cleanly reverted C1 and eliminated both startup (`~1.0 s`) and mid-join (`~550 ms`) `RefreshSeasonalState()` dead zones where 1-unit/frame stepping across ~150 tint+climate units blocked `RenderDirty` until all 128 climate rows finished (G508) and a single shared cursor risked skipping late-registered slots while marking them ready untinted (G509). Added monotonic `LodTintRegistry.CompleteRefresh(int sampledUpTo)`, cleared `slotReferenceTaken` in `InvalidateReadiness()`, and added `LodSeasonalRefreshStepper` with split `TintSlot`/`ClimateRow` cursors, atomic `Reset()` on calendar jump/world clear, a `1.0 ms/frame` blocking sampling budget (keeping startup tint+climate publish coupled and non-blocking periodic passes at 1 unit/frame), immediate mid-pass tint publication, and an idle late-slot suffix fast path sampling at the current camera position without re-walking `climateField` or disturbing the 30 s cadence (`TintReadinessChecks`, `90 ok`).
  - **Live stationary join (`dev.15` → `dev.22` → `dev.23` → `dev.25`, RX 9070 XT, 12,567 cached sections, 32,768-block reach):** `first / 100 / 300 / 600 / 1,200` meshes **`1.3 / 2.8 / 3.8 / 5.2 / 7.8 s`** (vs `18.0 s` in `dev.15`, `80.2 s` in `dev.10`), `any 100%` **`3.4 s` (`+2.6 s`)**, full settled target `95% / 100%` **`9.4 s` (`+8.6 s` after control)** (**-10.1 s / -52% vs `dev.15`**, **-88% vs `dev.10`**), worker utilization **`71.7%`** (`98–100%` continuously from `t = 3.06 s` through settlement), `look-ahead same-lane` blocks `706 → 3` (**-99.6%**), `seasonal` render cost `p95` `875 → 200 us`, frame pacing `p50 4.0 ms` (~250 fps, over-baseline `p95/p99` `0.98 / 4.5 ms`), game tick hitches **`0/0/0` (max `17.8 ms`)**, render hitches **`1/0/0`**, settled GC max **`2 ms`** (`0` frames `≥ 10 ms`), `0` errors.
- **Open:** Full §7 verification matrix (`VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1` 32,768-block capture, 60/30 FPS caps, active import, quiet rejoin, 180° turn, flight, saturated 2,100-block A–B–A teleport, pause/resume/minimize/leave) ([TODO](dev/TODO.md), "What Session 161 left open").

[Session 161](dev/sessions/SESSION_161.md) records `0.5.5-dev.23` through `0.5.5-dev.25`.

**0.5.5-dev.18-dev.22 (`8e73e08` to `af6da24`, Session 160): faster cached warm joins Checkpoints A–D (`19.5 s → 12.4 s` settled target, `0/0/0` tick hitches, `99%` outer detail).** Executed Checkpoints A–D of [PLAN_FASTER_CACHED_JOINS](dev/plans/PLAN_FASTER_CACHED_JOINS.md) with 4-AI design and peer review (Antigravity, Claude Opus 5.5, ChatGPT Sol 6.2, local Qwen4; decisions 174–178, G499–G505). Verified on `1.22.0` (`111,658` assertions, `0` failures) and `1.22.7` (`0` warnings, `0` errors, `111,658` assertions, `0` failures), packaged (`dist/dodenslandscapes_0.5.5-dev.22.zip`, `1,413,733` bytes, SHA-256 `8F9253DA472DA151D721FA16E4DD6C3EBBF88910A55B8F6B03944581DFE41920`), and copy-installed in both local Mods profiles. Owner-played `dev.18`–`dev.22` live on RX 9070 XT (16 logical CPUs, 12,561–12,567 cached sections, 32,768-block reach).

- **Measurement control & startup JIT elimination (`dev.18`–`dev.19`, decisions 174–175, G499):** Added 250 ms `LodJoinTimeline` (`join-timeline:` / `join-split:`, per-worker phase-span rings + seqlock mesh/cave split, race-free `WorkerEpochCounters`, cold/warm install timing, split pending-job vs retained-byte stops), benchmark-gated 32,768-block full-range coverage (`VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1`, default OFF), and fresh-process zero-warmup `MeshField` startup probe (`dev.18`). Annotated all 26 exact hot mesher/cave methods (`4` in `LodCaveCull.cs`, `18` in `LodMesher.cs`, `2` in `LodPackedCluster.cs`, `2` in `LodPackedQuadFormat.cs`) with `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` plus a whole-assembly IL metadata pin and golden parity checks (`dev.19`), cutting `600`-mesh time **-36%** (`13.4 → 8.6 s`) and exposing a pre-existing infinite `L4` empty-mesh spin loop.
- **Terminal empty publications, budgeted cold installs & 8-worker scaling (`dev.20`–`dev.21`, decisions 176–177, G500–G503):** Recorded clean empty publications in renderer-owned `publishedEmpty` keyed by `(InputRevision, TextureModeRevision)` so `LodRadialDemandPlanner` treats them as terminal (`minimumWave` advances cleanly to Wave 6, stopping the 170×/s `L4` rebuild loop and raising settled target detail from `3.5%` to **`99.4%`** with `L5:0 / L6:0` on screen) while keeping draw-through deferred (G501); removed the binary 1-cold-item hard yield in `PumpReadyLoadInstalls` so cheap cold installs batch inside existing frame ms/byte/item budgets (`dev.20`); scaled `>=16`-thread clients to `8` mesh workers (`ResolveMeshWorkerCount`, optional `VINTAGEHORIZONS_MESH_WORKERS`, pinned at `24` pending jobs, `dev.21`; owner: *"Yes, visuals looked good."*).
- **2-worker parallel storage decode, startup debt waiver, tightened seam hold, catch-up tick guard & 6 uploads/frame (`dev.22`, decision 178, G503–G505):** Split serialized SQLite blob reads (`LodStore.ReadSectionBlob` with `openGeneration` + `rowid` + byte-verified `DeleteCorruptSectionIfCurrent`) from 2 below-normal stateless decode workers in `LodStorageThread` (`storage-split:` logging, decoded-byte watermark reservations, save-first shutdown); waived install overrun skip debt when zero downstream mesh/upload work exists; tightened `CanUseSoftMeshFallback` to require idle workers/loads plus a `250 ms` in-flight hold; guarded back-to-back catch-up ticks with a one-shot skip latch + `250 ms` `Volatile` window; bumped `MeshUploadsPerFrame` `4 → 6` under existing frame ceilings.
  - **Live stationary join (`dev.15` → `dev.22`, RX 9070 XT, 12,567 cached sections, 32,768-block reach):** `first / 100 / 300 / 600 / 1,200` meshes **`2.6 / 4.7 / 6.0 / 7.6 / 10.6 s`** (vs `18.0 s` in `dev.15`, `80.2 s` in `dev.10`), `any 100%` **`6.7 s` (`+5.6 s`)**, full settled target `95% / 100%` **`12.4 s` (`+11.3 s` after control)** (**-7.1 s / -36% vs `dev.15`**), seam repairs `699 → 235` (-66% vs `dev.21`), duplicate replacements `579 → 207` (-64%), worker CPU `69.1 → 58.3 s` (-16%), overrun skips `152 → 72` (-53%), upload count stops `389 → 84` (-78%), coarse stand-ins `244,446` (-68% vs `dev.19`), game tick hitches **`0/0/0` (max `19.7 ms`)**, render hitches `2/0/0`, settled GC `0–3 ms`, `0` errors.
- **Open (next session `0.5.5-dev.23` to clear `< 10 s`):** `dev.22` telemetry pinpointed the last ~2.5–3.5 s: `18.6` worker-s (`2.32 s` wall) idle behind `424` 1-ms frame-install time stops while schedule/upload leave unused headroom inside the 3 ms ceiling, `97.3%` of storage read time (`5,188 ms` vs `144 ms` SQL) spent in un-annotated CPU decode (`DeserializeV5Core` / `LodZstdCodec`), and a ~0.5 s wave-barrier straggler pause ([TODO](dev/TODO.md), "What Session 160 left open").

[Session 160](dev/sessions/SESSION_160.md) records `0.5.5-dev.18` through `0.5.5-dev.22`.

**0.5.5-dev.9-dev.17 (`8ef2388` to `5c02bac`, Session 159): faster terrain loading, refinement, seam-repair elimination, and Phase 5A teleport cleanup.** Executed the full approved Section 6 roadmap of [PLAN_TERRAIN_LOADING_AND_REFINEMENT](dev/plans/PLAN_TERRAIN_LOADING_AND_REFINEMENT.md) with 4-AI design and peer review (Antigravity, Claude Opus 5.5, ChatGPT Sol 6.2, local Qwen4; decisions 168–173, G492–G498). Verified on `1.22.0` (`111,011` assertions, `0` failures) and `1.22.7` (`0` warnings, `0` errors, `111,011` assertions, `0` failures), packaged (`dist/dodenslandscapes_0.5.5-dev.17.zip`, `98` entries, `0` `.pdb`s, `1,393,376` bytes, SHA-256 `84160CA6C03B5A8F4B852A4E58C1852BA8FF689A745A10B179AF58D5DB4EF3F5`), and copy-installed in both local Mods profiles. Owner-played `dev.10`–`dev.17` live on RX 9070 XT.

- **Correctness, baseline telemetry & zero-diff mesher shortcuts (`dev.9`–`dev.12`, decisions 168–170, G492–G493):** Fixed publication-time seam recheck, terminal faulted mesh outcomes with bounded retries and job-ID release, and adoption-gated load repairs (`dev.9`); added drain-stop / 4 Hz coverage telemetry and offline differential harness (`LoadingDifferentialChecks` with 11 golden SHA-256 digests + `MeshField` CLI, `dev.10`); fed workers via 4 MiB install cap, split copy vs `64 MiB` retained-bytes ceiling, bounded zero-GPU upload discard drain, and bounded storage read-ahead (`dev.11`); landed zero-diff Phase 1 cave-cull & side-mesher CPU shortcuts (`3.78×` faster L0, `5.58×` faster L1 on 384 real-cache sections) plus Frame-1 `(0,0,0)` `CameraPos` sync guard (`dev.12`).
- **Cancellation, ordering, 6-worker scaling & frame-paced installs (`dev.13`–`dev.14`, decisions 171–172, G494):** Added cooperative `MeshCancellation`, in-sector cardinal side priority, 100 ms soft-preference ready-overtake, 150 ms 1-wave look-ahead with 2-slot reserve, shared `32/8` planner capacity transfer, and `clamp(ProcessorCount - 4, 1, 6)` worker scaling (`dev.13`, cutting `1,200` meshes from `80.2 s` → `23.8 s`; owner: *"a lot, lot faster"*); added `LodBlockClassificationCache` (`99.27%` hit rate), `TintSlotOf` caching, and per-frame `PumpReadyLoadInstalls` (`1 ms / 4 MiB / 8 items`, cold-item-only-first, shared 3 ms frame ceiling with overrun skip-debt, progress-only upload rule, visible paused-frame ownership, `dev.14`, cutting `loadQ peak` `16.5 → 7.2 MiB` with `0/0/0` tick hitches).
- **Seam-repair elimination via admission reads & cardinal side pre-loading (`dev.15`, decision 172, G495):** `RequestMesh` immediately starts non-resident exact-row reads and seeds L0–L3 keys into `PumpSidePreloads` before `ScheduleMeshJobs` (decoupled from mesh worker backlogs, excluding synthetic ancestors and `RemoteOnly`); `ScheduleMeshJobs` preserves dirty obligations in one trip via `Restore(best)`; `RadialDemandPending` excludes side-only `LoadsInFlight`.
  - **Live stationary join (`dev.10` → `dev.15`, RX 9070 XT, 11,689 cached sections, 32,768-block reach):** first mesh `3.6 → 2.4 s`, `any 50%` `2.5 s`, `100 / 300 / 600 / 1,200` meshes `16.3 / 28.1 / 43.0 / 80.2 s` → **`5.4 / 9.0 / 14.4 / 18.0 s`** (**4.5× faster**), `target 100%` **`19.5 s`**, seam repairs **`1,919 → 174` (-90.9%)**, replacements **`1,713 → 176` (-89.7%)**, builds/unique section **`2.30× → 1.13×`**, GPU upload **`539.8 → 281.6 MiB`**, stale discards **`0`**, game tick hitches **`0/0/0`**, settled min-2 GC `≥ 10 ms` **`0`** at ~235 FPS p50.
- **Phase 5A teleport cleanup (`dev.16`–`dev.17`, decision 173, G496–G498):** Added `LodTravelDemandPolicy` / `LodTravelDemandState` (`≥ 2,048`-block horizontal jumps detected via uninterpolated `Entity.Pos` + consecutive `≥ 64`-block teleport-step burst accumulation, `dev.17`, independent of `worldEpoch`/`ContentRevision`), `LodWorld.RequiredLoads` (`EnsureResident` promotion + centralized `ReleaseInFlight` across all local/remote release sites + `LodStorageThread` `RequestId` attempt tracking), pre-palette `CancelLoaded` discard (never touching `LoadFailed`), live-data-won check before null-miss recording in `InstallLoaded`, cooperative travel mesh cancellation, and zero-GPU pre-upload travel rejection exempting live-mesh repairs, `opaqueWithheld`, and `arenaUploadFailed` retries.
  - **Live A–B–A–B–A teleport run (`dev.17`, 12,429-section world, four 2,100-block `/tp` jumps):** all `4/4` jumps detected immediately on the jump frame (`cancelled 18` in-flight mesh jobs + `1` pre-upload reject on the saturated first jump, cutting `1,200` meshes `21.2 → 19.3 s`, `0` storage reads queued on every jump, `0/0/0` tick hitches, `0` errors, `0` backlog at settle).
- **Open:** Optional follow-ups to investigate closing the remaining gap from ~18–19.5 s toward 5–10 s (cold block-classification pre-warm / Piece D quarter-completion priority / Phase 5B direct descent / Phase 6 return cache) remain deferred unless separately owner-approved ([TODO](dev/TODO.md), "What Session 159 left open").

[Session 159](dev/sessions/SESSION_159.md) records `0.5.5-dev.9` through `0.5.5-dev.17`.

**0.5.5-dev.1-dev.8 (`0e6f79d` to `765a52e`, Session 158): direct savegame import (Phases 1–4), pause-time import, warm-cache reload budgets, and zero-copy save snapshots.** 3-AI designed and code-reviewed with Claude Opus 5.5 and ChatGPT Sol 6.2 ([PLAN_DIRECT_SAVEGAME_IMPORT](dev/plans/PLAN_DIRECT_SAVEGAME_IMPORT.md), decisions 163–167, G486–G491). Verified on `1.22.0` (`108,149` assertions, `0` failures) and `1.22.7` (`0` warnings, `0` errors, `108,149` assertions, `0` failures), packaged (`dist/dodenslandscapes_0.5.5-dev.8.zip`, `98` entries, `0` `.pdb`s, `LICENSE`/`NOTICE`/`THIRD-PARTY-NOTICES` present, `1,347,547` bytes, SHA-256 `16c207fc3e9c1e25a3b396bc44545503debcb97cd4b29804485fc57f3c0e6197`), and copy-installed in both local Mods profiles (matching SHA-256 across all three copies). Owner-played `dev.4`–`dev.8` to 100% completion across multiple large existing worlds (`dev.8`: *"Fantastic. Feels much smoother."*).

- **Read-only direct savegame import (`dev.1`–`dev.3`, decision 163, G486):** Startup savegame sweep reads finished, dormant columns directly from the savegame SQLite database on a private read-only worker (`LodSavegameImportReader`, `LodSavegameColumnDecoder`, `LodColumnBlockSource`, `LodDirectImport`, `LodDirectImportWorker`), batched in 2×2 level-0 section groups without touching the server chunk thread or worldgen. Live gameplay always wins via `LodLiveColumnOwnership` veto + Option A eventual client convergence; `LodColumnClaim` commits fingerprints atomically in the same SQLite transaction as each level-0 section row; `ServerResidentSectionMiB` (default `128`) bounds clean server RAM; `DirectSavegameImport` defaults `"enabled"` with optional `DirectImportFrontier` (default `false`). Fixed live head-of-line, fallback-queue, and storage-backlog stalls in `dev.3`.
- **Hidden terrain parity, pause-time import & index-time `CurrentIncompletePass == Done` gate (`dev.4`–`dev.5`, decisions 164–165, G487–G489):** Fixed `RainHeight == 0` capture and `LiveChunkColumnSource` mid-scan disposal (`dev.4`); integrated paused direct import into singleplayer "Load Terrain while Paused" via `PausedDirectImportPump` and `LodSingleplayerPauseBridge` with deferred worldgen lease drain on `TickPipeline()` (`2,103` paused steps / `+2,210` columns committed cleanly on BodanBoys); moved `CurrentIncompletePass == Done (6)` parsing into `LodSavegameScan.ReadExistence` (`dev.5`, terminal `Unfinished` outcome never entering `fallbackQueue`), completing all `52,204` finished BodanBoys columns to **100%** with `0` engine fallback loads and `0` errors.
- **Server tick budgets, proportional paused boost & warm-cache reload budgets (`dev.6`–`dev.7`, decision 166, G490):** Added context-aware `LodPipelineTickBudgets` (`ClientDefault` `512 KiB / 2 ms` unchanged, `ServerLiveSingleplayer` `2 MiB / 2 ms`, `ServerLiveDedicated` `6 MiB / 2 ms`, `ServerPaused` `8 MiB / 4 ms`) across persistence checkpoints, `ApplyReady`, and `InstallLoadedSections` (`dev.7`), raised `MaxInFlight` to `12` at `ChunksY = 12`, and set `DirectImportColumnsPerSecond` default to `64` (`1..512`) with a `4×` paused singleplayer boost up to `256/s` (instant clamp on resume). Tripled warm-cache live throughput on `awesome kingdom story.vcdbs` (`97.5 durable cols/s`, `62.79 saves/s` vs `20.00` in `dev.6`, 100% in `2m 20s`, `0` errors).
- **Zero-copy immutable `Runs`/`ColumnStart` in `LodSaveSnapshot` (`dev.8`, decision 167, G491):** Enforced copy-on-write immutability on `LodSection.Runs` and `ColumnStart` (`ReadOnlySpan<ulong> ColumnRuns`, always-copy `SetColumn`), sharing terrain arrays zero-copy in `LodSaveSnapshot.Of` (also closing a latent equal-length `SetColumn` race with `LodMip` and mesh snapshots).
  - **Offline BodanBoys benchmark (2,000 columns, `dev.6` → `dev.8`):** Total process allocation dropped **17–23%** (`72.7 → 55.8 MB/s` at 64/s live, `104.9 → 86.8 MB/s` at 128/s live, `115.1 → 94.9 MB/s` at 256/s live, `190.2 → 151.6 MB/s` at 256/s paused; `62.8` / `115.3` / `136.7` / `182.0` durable cols/s) — all removed from main-thread LOH snapshot copies.
  - **Live owner run (`terra prety watersheds.vcdbs`, 448 blocks tall, `256/s`):** All `11,470/11,470` columns completed to **100%** in **`2m 37s`** (`~73.1 durable cols/s`, `342` paused steps, `0` engine fallback loads, `0` errors); server main-thread `UInt64[]` LOH dropped **~45–55%** (`74–96 MB/s` in `dev.7` → **`36.6–58.0 MB/s`**), Gen2 GCs dropped from `11–14/min` to **`7–10/min`**, and slowest-1% frame times dropped to **`7.3 ms`** during active import.
- **Open:** Dedicated-server multiplayer soak with remote assist clients, cold-cache HDD check, and resetting the owner's local `256/s` test config back to default `64/s` when preparing `0.5.5` ([TODO](dev/TODO.md), "What Session 158 left open").

[Session 158](dev/sessions/SESSION_158.md) records `0.5.5-dev.1` through `0.5.5-dev.8`.

**0.5.4 (promoted from `0.5.4-dev.71` `816d8d0`, tag `v0.5.4`, Session 157): OptiTime notice button fits, Optimum client fork parked, and full sunlit cloud tops.** Only the two version strings differ from the owner-played `0.5.4-dev.71`. Packaged `dist/dodenslandscapes_0.5.4.zip` (`98` entries, `0` `.pdb`s, `LICENSE`/`NOTICE`/`THIRD-PARTY-NOTICES` present, `1,322,485` bytes, SHA-256 `E4A50B3DBE57F41B7885CFD773C0E703CA13F377CBF379A3E8AC1754CEB6B079`), verified on `1.22.0` and `1.22.7` (`106,930` fast-check assertions, `0` failures, `0` Release warnings, and OpenGL `scripts/rain-curtain-check.py --volume`), and copy-installed in both local Mods profiles (matching SHA-256 across all three copies).

- **Full sunlit cloud tops (`dev.71`, G485):**
  - Fixed dark grey cloud tops seen from above on storm and non-raining rain-overlay clouds (`dev.65` only undid `RainClouds` extra darkening, leaving vanilla's `0.55` `rainOverlayPattern` and `18%` `ReferenceDarkening` baked into cloud tops).
  - `RainClouds.SunlitBrightness` publishes each parcel's undarkened sunlit headroom `B_top - B_ref` in unused `TextureDataBuffer2.b` alongside `B_ref - B_vis` in `.g` while Far Clouds is on (even without active precipitation); `cloudmap.fsh` packs full sunlit-top RGB lift (`7+7+7` mantissas + `4`-bit shared exponent) plus `6`-bit `vhRainFrac` into `tile.g`; `lodprecipitationbody.fsh` and patched `cloudvolumetric.fsh` (`vhUnpackRainLift`) restore full sunlit tops while falling precipitation keeps exact reference brightness (day max precip RGB error `0.0011`, black night `0.0`, exact extinction).
  - Owner-verified in game: *"Much better."*
- **OptiTime notice button (`dev.69`, `dev.70`):**
  - The "Turn off OptiTime shaders" label now uses `GuiStyle.SmallishFontSize`, on a button widened from 260 to 280.
  - The owner saw it at login with OptiTime's shaders on: "Looks great".
  - Clicking the button has not been reported yet.
- **Optimum client fork (parked by the owner as a full workload):**
  - OptiTime's zip and Optimum's own folder scan were ruled out as the cause of the handoff ring, which no longer reproduces (G483).
  - On `dev.66`, a foreign startup GL error under Optimum switched off water, the readiness mask or indirect drawing. `dev.68`'s hardening has not been run there.
  - Missing seam-band textures and letters in the cloud precipitation footprint are unexplained.
  - The open items are in [TODO](dev/TODO.md), "What Session 157 left open".

**0.5.4-dev.67-dev.68 (`d2dc9d2`, `79282a1`, Session 156): OptiTime shader login notice and comprehensive OpenGL error isolation, pixel-store guards, and cull rollback.** `dev.68` was peer-designed and 3-round code-reviewed with ChatGPT Sol and Claude Opus (`[APPROVE]` from both). Verified on both `1.22.0` and `1.22.7` (`106,695` fast-check assertions, `0` failures, `0` Release warnings). Packaged (`dist/dodenslandscapes_0.5.4-dev.68.zip`, `98` entries, `0` `.pdb`s, `1,320,917` bytes, SHA-256 `1CB6B251B92117B3C9A9C929BB7EE85E732430D5344C88EF330F9C44A2BC833C`) and copy-installed in both local Mods profiles. Unplayed.

- **OptiTime shader-option login notice (`dev.67`):** Added `OptiTimeShaderNotice` (shown before `LodModNotice` while OptiTime is enabled and `ModConfig/OptiTime.json` reports `ShaderOptimizations` on or unreadable) with a one-click button running `.optitime shaders off` and prompting a client restart, covered by `DeferralChecks`.
- **Full GL error isolation & state guards (`dev.68`, decision 162, G481–G482):** Added `LodGlDrainStatus` (`Clean`, `Exhausted`, `ContextLost`) + immediate `0x0507` termination in `LodGlErrorIsolation.DrainPending` and `TryEstablishBaseline`; added zero-alloc `LodGlPixelUnpackGuard` (saving/clearing/restoring `PixelUnpackBufferBinding` and `UNPACK_*` including `UnpackSwapBytes`) around 2D/3D texture uploads (`EnsureNoiseLut3d`, `UploadRainFoldNoise`, `UploadSilhouetteFogBatch`, `UploadSeasonAtlas`) plus pack-state save/restore around `SkyWitness` readback; added pre-setup drains across GPU arena `CreatePage`/`Upload`/`TryRead`, depth pyramid storage growth (`NeedsStorageCheck`), `willWork`-gated HZB classification, TAA allocation/resize (`NeedsTaaResourceAllocation`), silhouette fog VAO/draw (post-draw `GL.GetError()` inside `finally` after `TryRestore` and before `incoming.Use()`), precipitation volume / rain-fold noise re-arming, sampler creation, and `ClientSettings.GlErrorChecking`-gated `UploadMesh` calls; split `LodGpuCullPass` single-pass/two-pass warm-up counters and moved opaque cull drains to pure per-submission `ShouldDrainOpaqueSubmission` + `ShouldDrainPass2Cull` (preserving G373 zero steady-state `glGetError()` syncs even on permanent/alternating pyramid failures); added `AbortCull` / `finally` GL-state restoration across cull and draw backends; and pinned the executable `GL.GetError()` file inventory in `GpuRendererChecks`.
- **Open:** Owner playtest of `0.5.4-dev.68` (`.dlhitch` stationary + streaming, resize/cull spot-checks) and pre-`0.5.4` player-facing docs (`README.md`, log skim) before promoting to `0.5.4` ([TODO](dev/TODO.md), "What Session 156 left open").

[Session 157](dev/sessions/SESSION_157.md) records `0.5.4-dev.69` through `0.5.4-dev.71` and release `0.5.4`; [Session 156](dev/sessions/SESSION_156.md) records `0.5.4-dev.67` and `0.5.4-dev.68`.

**0.5.4-dev.66 (`39b7f6d`, Session 155): fixed NVIDIA `GL_INVALID_OPERATION` sampler-unit crash and isolated pass-entry GL error checks.** Peer-designed and code-reviewed with ChatGPT Sol and Claude Opus (`[APPROVE]` from both). Verified on both `1.22.0` and `1.22.7` (`106,630` fast-check assertions, `0` failures, `0` Release warnings) and `scripts/vanilla-shadow-check.py` (all 25 patched vanilla shader variants + sampler-unit checks + unseeded negative control). Packaged (`dist/dodenslandscapes_0.5.4-dev.66.zip`, `98` entries, `0` `.pdb`s, `1,317,233` bytes, SHA-256 `37C4CE857B9C97AB3EC599A27144A311826753D58F185FB237FC6684B093C408`) and copy-installed in both local Mods profiles. Owner-verified live on NVIDIA RTX 3060 Ti (driver `621.01`, VS `1.22.7`, GL Debug Mode ON, 6-minute run including ~1,550 blocks of flight and `.reload shaders`; *"It seemed to run fine. Everything looked good."*).

- **Link-time sampler unit seeding (decision 161, G479):** `VanillaShadowShaderPatcher.cs` now seeds all six injected shadow sampler uniforms (`10..15`, including `sampler2DArray vhHorizonShadowMap`) immediately after every successful patched vanilla shader link via raw GL `CurrentProgram` save/restore (`SeedInjectedSamplerUnits` / `ApplyInjectedSamplerUnits`), preventing programs whose `(PassName, Oit)` `Use()` hook is later replaced (`standard`, `entityanimated`, `instanced`) from colliding `sampler2DArray` with `sampler2D` on OpenGL default unit `0`. `BindNoiseLut3d` (`LodTerrainRenderer.cs`) likewise assigns `vhNoiseLut3d` (`sampler3D`) to unit `28` unconditionally.
- **Gated outer-pass GL error isolation (decision 161, G480):** Removed internal backend drains (which swallowed caller setup errors) and added zero-alloc `LodGlErrorIsolation.DrainPending`, `IsWarmingUp`, and `WillCheckErrors(..., withCull, twoPass)` (passing `boxBytes = 0` on non-culled passes) plus pure-CPU `PrepareWaterIndirectCommands` inside both water passes' outer `try/catch` failure handlers so foreign GL errors can no longer permanently latch cached terrain, indirect water, or cloud shadow projection off while keeping steady-state frames free of `glGetError()` syncs (G373).
- **Live NVIDIA RTX 3060 Ti result:** `0` `GL_INVALID_OPERATION` / `program texture usage` lines (down from `11,901`), `0` `[Error]`/`[Fatal]`, `0` drained foreign GL errors or pass fallbacks, `6/6` injected sampler units seeded across all 12 patched links at both startup and `.reload shaders`, and **115–134 FPS average** at 8,192-block reach even with GL Debug Mode enabled.
- **Open:** Optional cleanup of brief startup/reload NVIDIA `DebugSeverityMedium DebugTypeUndefinedBehavior` debug notices and deferred decision on object-keyed `Use()` hooks for evicted patched shaders ([TODO](dev/TODO.md), "What Session 155 left open").

[Session 155](dev/sessions/SESSION_155.md) records `0.5.4-dev.66`.

**0.5.4-dev.61-dev.65 (`47cbb8b` to `9f9573a`, Session 154): steady low-sun 3D tree shadows, organic falling rain curtains, darkened rain/hail clouds without double-darkening rain, sunlit storm cloud tops, and organic rain-correlated storm clouds.** Peer-designed and reviewed with ChatGPT Sol and Claude Opus (`[APPROVE]` across all five builds). Verified on both `1.22.0` and `1.22.7` (`106,502` fast-check assertions, `0` failures, `0` Release warnings) and `scripts/rain-curtain-check.py --volume` (ordered direct, grouped, `VH_CLOUDS_ONLY`, and independently patched vanilla `cloudvolumetric.fsh`). Packaged (`dist/dodenslandscapes_0.5.4-dev.65.zip`, `98` entries, `0` `.pdb`s, `1,313,533` bytes, SHA-256 `EE6382748D0356411FA6D3F9448D7E5A1B845D6EAECE2068E9FD7E62C3B009D7`) and copy-installed in both local Mods profiles. Owner-played `dev.61`–`dev.65` on RX 9070 XT (`dev.65`: *"Looks good."*).

- **Steady low-sun 3D tree shadows (`dev.61`, decision 158, G474):** tagged standing textured tree/bush leaf diagonals with bit 12 (`LodPackedQuadFormat`, `LodMesher`) rendered as camera-independent vertical depth quads in `lodshadowmap.vsh` and locked baked sun direction on dirty-section and camera-recenter rebuilds (`LodShadowMapMath.ChooseBuildSun`, `HorizonSunDiscMath`, `SunLocked` in `.dlshadows probe`). Owner confirmed steady (*"Yup, everything was fine"*); `.dlframe 10 gpu` dense forest + rain `187.6 FPS` (`0.001 ms/frame` amortized shadow rebuild).
- **Steady sky-wind rain slant, falling tufts, eddies & broad-shaft weaving (`dev.62`–`dev.63`, decision 159, G475–G476):** replaced `CurrentWindSpeedClient` (synthetic foliage wobble) with unsheltered `BlockAccessor.GetWindSpeedAt` + `StepRainSlant` smoothing (`tau = 4.0 s`); added isotropic 4×-stretched `rainFoldNoise.b` falling tufts (`max(0, lod - 2)`), frame-by-frame phase accumulators (`StepRainAnimation`), livelier `19 s / 14.2 s` eddies, zero-extra-fetch interior broad-shaft weaving (`wetCover > 0.95 && below > 24`, coherent `sw`), and 2-column Developer > Clouds dials (`Rain tufts` 65%, `Rain tuft fall` 48 b/s, `Rain tuft bend` 150%, `Rain eddy speed` 100%, `Rain shaft weave` 50%). Owner `.dlframe 10 gpu` on `dev.62`: `208.8 FPS`, `dl:ordered-weather = 0.596 ms` (`dl:weather half trace = 0.479 ms`).
- **Darkened rain/hail clouds without double-darkening rain (`dev.64`, decision 160, G477):** widened `StormDarkening` to `0..125%` (`75%` max rain/hail dimming at `100%`; snow linear `18%..22.5%`); kept `CloudTile.Brightness` on the `18%` reference while easing visible brightness per `CloudTile` identity across wind rolls, writing `B_ref - B_visible` into `TextureDataBuffer2.g`, darkening `TextureCol` and packing exact removed pre-fog ambient `deltaRGB` into `tile.g` inside an optional `cloudmap.fsh` patch, and unpacking in `lodprecipitationbody.fsh` with zero extra precipitation uniforms or fetches (max RGB drift `0.000171` across 66 day/sunset/fog/night/lightning states, exact `0.0` black-night lift).
- **Sunlit storm cloud tops & organic rain-correlated storm clouds (`dev.65`, decision 160, G478):** reused `tile.g`'s `deltaRGB` at the optically-weighted mean slab depth `u` across ordered weather, `VH_CLOUDS_ONLY`, and independently patched vanilla `cloudvolumetric.fsh` (`RainLiftPublished()` gate + `abs(d.y) < 1e-5` guard) so undersides stay dark while upper sides and tops recover sunlit light (`25`-block slab `7.7% -> 92.3%`, `350`-block tower `0% -> 100%`); replaced `RainClouds` abrupt onset floors with smooth zero-slope curves, proportional lift preserving natural cloud billows, a gentle thin-sky smooth drizzle floor (`smax`), bilinear 4-corner rim feathering + lip tiles, and cloud-parcel-keyed wind-drifting noise (`centre + gridOffset - WindTileOffset`), plus `.dlclouds` lift status, clean-buffer `Fill` skip, and reload-safe history.
- **Open:** optional `.dlframe 10 gpu` clear-vs-storm capture on `dev.65`, optional storm/sunrise visual spot-checks on NVIDIA, and localized rain live check (`dev.59`) ([TODO](dev/TODO.md), "What Session 154 left open").

[Session 154](dev/sessions/SESSION_154.md) records `0.5.4-dev.61` through `0.5.4-dev.65`.

**0.5.4-dev.55-dev.60 (`c27a2d4` to `d5efa88`, Session 153): low-sun sunrise/sunset shadows, two-blocker square sun-disc penumbra, localized rain shadow/light decoupling (Far Clouds on), sunrise 3D/fine tree shadow parity, and `.dlshadows`.** 3-AI designed and code-reviewed (Antigravity, Claude Opus, ChatGPT Sol; `[APPROVE]` across builds). Verified on both `1.22.0` and `1.22.7` (`35,987` fast-check assertions, `0` failures, `0` Release warnings), `scripts/vanilla-shadow-check.py` (`23` patched world shaders, `182/182` GPU/shader fixtures), `scripts/seam-fog-cloud-check.py`, and `scripts/rain-curtain-check.py --volume`. Packaged (`dist/dodenslandscapes_0.5.4-dev.60.zip`, `98` entries, `1,300,790` bytes, SHA-256 `62919A0D80EF98DBD7D09BA6C39F04533D955813FB0ADEB4105F3E26B09DD77A`) and copy-installed in both local Mods profiles. Owner-played `dev.56`–`dev.60` on RX 9070 XT (`dev.60`: *"It looked good, mostly."*).

- **Low-sun drop shadows & smooth emergence (`dev.55`–`dev.56`, decision 155, G470):** `LowSunShadowMath` evaluates a smooth `-2.25°..+1.5°` `EmergenceRamp` on `ApparentSunY` (matching `prepareSunMat`'s altitude dip) with a `+1.5°` shadow-casting elevation clamp, `-3°..-2.25°` direction lead-in, pass-scoped `AmbientManager.DropShadowIntensity` hold (`0.02`) and calendar swap strictly inside vanilla shadow cascades, 3-state `vhLowSunFloor` stale-cascade guard (`-1`), separate `vhShadowSunPos`/`vhFarShadowFade` uniforms, continuous `1.72°` missing-horizon fallback, Developer > Shadows `LowSunShadows` dial (default `80%`), and bit-exact `dev.54` parity when off/0%.
- **Two-blocker `(H, d)` horizon map, square sun-disc penumbra & `.dlshadows` (`dev.57`–`dev.58`, decision 156, G471):** migrated all shadow chat commands from `.dlclouds` to `.dlshadows` (with redirect). Replaced `dev.57`'s 4-knot bake with a single-layer `1024×1024` `RGBA16` two-blocker `(H1, d1, H2, d2) / 4096` Horizon Mountain Shadow Map (`HorizonSunDiscMath`, `lodhorizonshadow.fsh`) and analytical level `2.5°` square sun-disc transmittance matching `sun.png`'s bright core (`SunDiscSoftnessDeg` slider `0..3.5°`, default `2.5°`, zero rebakes on elevation/slider changes, `UniformRadiusDeg` locked decode mode, exact `dev.56` `r = 0` parity).
- **Localized rain lighting & shadow decoupling (`dev.59`, decision 157, G472):** with Far Clouds ON, daytime vanilla shadow passes stay live during camera-local rain even with Low-Sun Shadows off/0% (holding only `DropShadowIntensity` across shadow cascades while subtracting `serverambient` fog), keeping dry sunlit valleys bright and shadowed while rain-covered areas stay dimmed/shadowless (`vhCloudWeatherLoss` cap); unified dawn/dusk steady-weather restoration and cloud shadow fade on `EmergenceRamp`.
- **Sunrise 3D/fine tree shadow parity & `.dlshadows probe` (`dev.60`, decision 155, G473):** fixed the sunrise tree/house shadow dead zone (`1.5°–4.5°`) by routing `LodTerrainRenderer.LodShadowMap` through `LowSunShadowMath.Lod3dShadowSun` (`BuildMatrices(..., minSunY)`), binding `vhLowSun3d` (`vhSun3dFade = 1.0`, removing the `0.015..0.03` fine-shadow choke across vanilla world shaders and `lodsurfacefinish.fsh`), and adding zero-allocation `.dlshadows probe` live telemetry.
- **Open:** follow-up on any remaining details behind *"mostly"* on `dev.60` (grazing-angle flat-ground acne check at `1.5°–2.5°`, close `< 30`-block vanilla shadow probe if needed, near forested-ridge penumbra check), live localized-rain verification with Far Clouds ON, optional future Far-Clouds-OFF rain decoupling, and NVIDIA RTX 3060 Ti check ([TODO](dev/TODO.md), "What Session 153 left open").

[Session 153](dev/sessions/SESSION_153.md) records `0.5.4-dev.55` through `0.5.4-dev.60`.

**0.5.4-dev.53-dev.54 (`7056d5c`, `997710b`, Session 152): page-grouped regional indirect water batching, wave-reach oceanity gating, and opaque collect caching.** `dev.53` was 3-AI designed and code-reviewed (Antigravity, Claude Opus 5.5, ChatGPT Sol 6.2; unanimous `[APPROVE]` across 6 rounds); `dev.54` applied the page-grouping follow-up proven by live `dev.53` captures. Verified on both `1.22.0` and `1.22.7` (`35,388` / `35,381` fast-check assertions, `0` failures, `0` Release warnings), `scripts/frost-shader-check.py` (`17` shader programs compiled & linked, `69` GPU pixel fixtures), and real AMD RX 9070 XT OpenGL depth + 6-MRT OIT bit-exact parity (`WAVINGSTUFF=0/1`, `0` forbidden uniforms, `lean` confirmed, `max_diff = 0.0`). Packaged (`dist/dodenslandscapes_0.5.4-dev.54.zip`, `98` entries, `1,260,294` bytes, SHA-256 `F2D6328F775249491820749BE350F52C57837AF4BC2CEA37D186CFBEF6D80034`) and copy-installed in both local Mods profiles.

- **Page-grouped regional indirect water (`dev.53`–`dev.54`, decision 154, G467–G469):** cached water depth (`lodwaterdepthindirect.*`) and OIT (`lodwateroitindirect.*`) draw from a single-region expanded `LodGpuGeometryMirror` (`16 MiB` vertex / `8 MiB` index pages) via page-pair-bucketed `LodGpuIndirectBuilder` (`preserveOrder: false`, collapsing `dev.53`'s `121–131` streamed batches down to **2 batches/pass** with the same `48 MiB` committed VRAM), carrying `vhStandInQuarters` and IEEE-754 `vhOceanity` in `vhRecordMask.zw` while keeping opaque records unchanged and retaining `MeshRef`s for live `.dlwater indirect on|off` A/B and `.dlwater pipeline opaque`. Water-mirror staging is isolated in its own `try/catch` with bounded `MaxTransientMirrorRetries` (`3`) via `HandleWaterMirrorPublishFailure` so water failures never veto terrain publication, and transient depth gaps propagate via `waterDepthTransientMissingThisFrame` so OIT skips one frame without latching failure or duplicating logs. Bare `.dlwater` and `.dlwater indirect` now surface the batch/oceanity summary directly in chat (`DescribeWaterIndirectSummary()`).
- **Exact wave-reach oceanity gating & opaque collect caching (`dev.53`):** `ComputeWaveReachCutoff` (verified against engine `vertexwarp.vsh`) eliminates distant oceanity lookups outside wave reach (`1.22–1.38M` misses/capture -> `0`), backed by direct `GetMapRegion` with 250 ms cooldown and split miss counters. Opaque collect caches mask/seam classification (`LodOpaqueMaskSeamCache` + `VanillaSeamDistanceField.BuildGeneration`), open edges (`LodWorld.HasDataRevision`), and single `liveMeshStats` lookups (`lastSectionStatsCaptured`).
- **Measured CPU gain (`dev.52` → `dev.53` → `dev.54`, RX 9070 XT, 1920×1080, VSync off, `.dlframe 10 gpu`):**
  - **`vh:water:draw`:** `0.197–0.209 ms` → `0.075–0.077 ms` → **`0.050–0.053 ms`** (**-72% to -75%**).
  - **`vh:waterdepth:draw`:** `0.118–0.141 ms` → `0.077–0.079 ms` → **`0.054–0.056 ms`** (**-54% to -60%**).
  - **`vh:lod opaque:collect`:** `0.147–0.157 ms` → `0.118–0.121 ms` → **`0.100–0.102 ms`** (**-31% to -36%**).
  - **Total `vh:*` mod CPU:** `1.005–1.056 ms` → **`0.740–0.771 ms`** (**-26% to -28%**, saving `0.265–0.291 ms`/frame); cave inward & wall reached **411 FPS** even with vanilla `stage:ShadowFar` active on a lighter night (`dev.52` was 392/396 FPS at pitch-dark midnight with shadows off). Owner confirmed visual parity (*"Water looks the same"*).
- **Open:** ocean-shore check with `WaterSeamStripBlocks > 0` (`oceanityHits > 0`), NVIDIA RTX 3060 Ti check, and minor preflight wording polish for halted water sections ([TODO](dev/TODO.md), "What Session 152 left open").

[Session 152](dev/sessions/SESSION_152.md) records `0.5.4-dev.53` and `0.5.4-dev.54`.

**0.5.4-dev.51-dev.52 (`0b91e26`, `72f536a`, Session 151): cave lightning sky-light gating and opaque/water CPU optimization.** 3-AI designed and code-reviewed (Antigravity, Claude Opus 5.5, ChatGPT Sol 6.2; unanimous `[APPROVE]` on both builds). Verified on both `1.22.0` (`34,708` assertions) and `1.22.7` (`34,692` assertions, `0` failures, `0` Release warnings), `scripts/vanilla-shadow-check.py` (`23` patched shaders + `16` new `vhGroundFlash` GPU pixel fixtures), `scripts/lightning-glow-check.py`, `scripts/lightning-bolt-cloud-check.py`, `scripts/rain-curtain-check.py --volume`, and bit-exact OpenGL water-depth parity (`WAVINGSTUFF=0/1`). Packaged (`dist/dodenslandscapes_0.5.4-dev.52.zip`, `94` entries, `1,266,799` bytes, SHA-256 `8f7a272fef7227102b0b7b8c3b47d1f551b91d8efabf95544091aad441fde7fb`) and copy-installed in both local Mods profiles.

- **Cave lightning fix (`dev.51`, decision 152, G464):** gated `vhGroundFlash` in `VanillaShadowShaderPatcher.cs` by squared sky exposure after `dFdx`/`dFdy` with a hue-preserving albedo peak cap (eliminating 24–30× cave torch blowout) and `textureLod(..., 0.0)` bolt occlusion; added eye-level dimension-aware `UpdatePlayerSkyExposure` scaling `SceneBrightness`/`FogBrightness` in `SetSkyGlow` while preserving `CloudBrightness`, bound `vhCameraY` for all active vanilla flashes, and added zero-alloc `BindVanillaWorldWithRollback<TState>`. Owner-confirmed in play (*"lightning looks good now"*).
- **Opaque & water CPU optimization + capture sub-timers (`dev.52`, decision 153, G465–G466):** restructured `LodGpuIndirectBuilder` to store per-section metadata once and encode/copy each 64 B `LodGpuSectionRecord` once per section, hoisted `OpaqueClassifyContext` (`double` handoff threshold), unified water passes on zero-alloc `LodWaterDrawCache`, added `#define VH_WATER_DEPTH 1` to `lodwaterdepth.vsh` (cutting AMD active uniforms `74 -> 39` with bit-exact depth parity and link-time fallback guard), removed per-frame scratch allocations in water depth/resolve/`ApplyFrameUniforms`, and added capture-gated (`LodFrameCapture.IsRecording`) CPU sub-timers + `.dlframe` `waterDiagnostics`. Measured RX 9070 XT gain (`dev.51` → `dev.52`): surface **305.1 → 364.4 FPS** (+19.4%), cave **321.7 → 391.8 FPS** (+21.8%), cave wall **322.3 → 396.2 FPS** (+22.9%), cave looking down **619.0 → 630.3 FPS** (+1.8%).

[Session 151](dev/sessions/SESSION_151.md) records `0.5.4-dev.51` and `0.5.4-dev.52`.

**0.5.4-dev.44-dev.50 (`fad35d9` to `96095af`, Session 150): frozen shadow-map fix, uniform frost across birch/fruit/plants, textured LOD snow, shader-driven seasonal snow & server refresh, and exact vanilla seam pattern sync across all seasons.** 3-AI designed and code-reviewed (Antigravity, Claude Opus 5.5, ChatGPT Sol 6.2; unanimous `[APPROVE]` on `dev.44`–`dev.48`). Verified on both `1.22.0` and `1.22.7` with `34,355` fast-check assertions (`0` failures, `253` in `SnowSeasonChecks`), `0` Release warnings, `scripts/frost-shader-check.py` (`15` terrain + water OpenGL programs, `69` GPU pixel fixtures), `scripts/twig-shader-check.py` (`1,792` cases), and `scripts/vanilla-shadow-check.py` (`23` patched shaders, `73` GPU shadow fixtures on `dev.44`). Packaged (`dist/dodenslandscapes_0.5.4-dev.50.zip`, `94` entries, `1,238,989` bytes, SHA-256 `663bc9c94fcde1fd8607ace65d0693de1cd8efc47db37cc9930b1cd378cf489d`) and copy-installed in both local Mods profiles. Owner-played `dev.45`, `dev.49`, and `dev.50` across summer, autumn, and winter (*"At 32 render distance, I literally cannot tell where vanilla ends and LOD begins"* / *"I checked winter and autumn. It is all absolutely perfect."*).

- **No sliding ghost shadows in rain, fog, or dusk (`dev.44`, decision 146, G456):** when `DropShadowIntensity <= 0.01`, Vintage Story stops rendering and clearing `shadowMapFar`/`shadowMapNear`; `ShadowFarDone`/`ShadowNearDone` completion witnesses (`VanillaShadowLiveCascades` = `0`/`1`/`2`) let `VanillaShadowShaderPatcher` skip stale shadow-map texture reads and hand off cleanly to our live 3D LOD shadow map and fallbacks while keeping daylight boost and reflections weather-free.
- **Birch, fruit tree, and plant frost (`dev.45`, decisions 147–148, G457–G459):** mapped frost now blends a local copy of `tint` toward white before albedo multiplication (`lodsurfacecolor.fsh`), removing the post-multiply ratio division that left zero-blue birch/autumn rows yellow-green and over-brightened `vhCob`; reserved static `SlotFrostableUnmapped = 1` with unified packed/unpacked vanilla luminance frost for crops, dead crops, fruit wood/twigs/deciduous blossoms, bamboo, mushrooms, wild bamboo shoots, croton, and rafflesia; preserved `Frostable` and `Leaves` across map carriers and tint slots; read-only `.dltint` fruit lookups; Session 146 `dev.28` trigger closed.
- **Textured LOD snow & frost contrast parity (`dev.46`, decision 149):** resolves `game:snowlayer-1` (fallback `game:snowblock`) into a dedicated block-table slot with exact row-2 albedo mean and `y + 1` 6-alternate placement hashing; matches vanilla frost peaks with unclamped mapped frost and linear fine-octave LUT interpolation (`vhValueNoiseLinear`).
- **Server snow refresh & shader-driven seasonal snow (`dev.47`, decision 150, G460–G461):** Stage B replaces the flat dormant queue with nearest-player region buckets, shared load allowance, calendar-jump priority reset, explicit canary lifecycle, and 30 s cooldown/3-retry fairness (`LodSnowRefreshScheduler`, `LodSavegameSweep`). Stage C adds an independent budgeted 128×128 `LodSnowField` (unit 27, shifting `vhNoiseLut3d` to 28) simulating vanilla snow accumulation over `[-1, 8.6]`, zero-VRAM per-face `SnowableCapBit`/`ObservedCapBit` in packed Top cap XOR (`0..16,383.75` height preserved), observation-upgrade mesh dirtying, L0 4-quadrant 1-day walk-away holds with delayed pre-settle spawn-ring stamping, and immediate flip on `/time set` or `SeasonOverride`. Confirmed zero false join-time calendar-jump log lines and clean `/time set` flip in play.
- **Exact vanilla seam pattern sync for frost & all-season grass (`dev.48`–`dev.50`, decision 151, G462–G463):** widens `seasonColumn` to a per-page mipmapped `128 × (16 * pages)` atlas uploaded uniformly as `PixelInternalFormat.Rgba8` across levels `0..maxMip` (`UploadSeasonAtlas`, `dev.49` fixing AMD mixed-format mipmap-incompleteness black seam caught on `dev.48`) with version-gated binding, 1 s retry cooldown, and vanilla's `GL_NEAREST_MIPMAP_LINEAR` + `GL_LINEAR` sampler. Inside `#ifndef VH_NO_SEAM` (`vhInSeamBand`, including the first cache-owned cell at `.dlband width 8, inner 0`), evaluates vanilla's exact 3-corner fixed-diagonal `(v0, v2)` triangle `valuenoise` on `worldPos - playerReferencePos` using bit-exact shared-cell helpers (`vhVanillaNoiseHalfInt3`, `vhVanillaNoiseSharedCell3`, `vec3` `vhVanillaNoiseInt3`, `vhValueNoiseFast` in `dev.50`, cutting scalar `perm()` hashes ~3×) and analytic `textureGrad`, plus live `.dltint vanilla [on|off]` A/B toggle.
- **Measured GPU cost (`dev.50`, RX 9070 XT, 1920×1080, paired `.dlframe 10 gpu`):**
  - **256-block view distance (normal play):** `vh:opaque pass1 color cutout` `0.278 ms` (`on`, `2,929` fr) vs `0.243 ms` (`off`, `2,957` fr) = **`+0.035 ms`** (`vh:lod opaque` `+0.034 ms`, outer/L1–L6 `0.000 ms`, whole frame `3.306` vs `3.289 ms` = `302.5` vs `304.1 FPS`).
  - **32-block view distance (worst-case):** `vh:opaque pass1 color cutout` `0.423 ms` (`on`, `3,181` fr) vs `0.319 ms` (`off`, `3,321` fr) = **`+0.103 ms`** (−41% vs `dev.49`'s `+0.174 ms`, outer/L1–L6 `0.000 ms`, whole frame `332.6` vs `343.8 FPS`). Settled flight (`784–974 blocks/min`, `dev.49`): `306–351 FPS` avg, `1% low 132–159 FPS`, `0` frames `> 50 ms`.
- **Open:** tint slot occupancy check; heavy-rain shadow check (`dev.44`); deferred sky-light under-canopy frost, leaf `perTreeOffset`, crossed-plant mip gradients, spawn-ring 1-day walk-away hold check, multiplayer calendar-sync latency, and NVIDIA RTX 3060 Ti check ([TODO](dev/TODO.md), "What Session 150 left open").

[Session 150](dev/sessions/SESSION_150.md) records `0.5.4-dev.44` through `0.5.4-dev.50`.

**0.5.4-dev.35-dev.43 (`ee58101` to `fe6799b`, Session 149): distant fruit trees in every state.** Verified with `33,980` fast-check assertions and `0` failures on both `1.22.0` and `1.22.7`, the terrain shaders compiled in OpenGL on both, packaged (`dist/dodenslandscapes_0.5.4-dev.43.zip`, 1,229,676 bytes) and copy-installed in both local Mods profiles. dev.40-41 owner-played ("Trees look great! Especially the winter ones"); dev.42 recorded no sighting in play (G454), fixed in dev.43, owner-played: the problem trees look right after a visit.

- **Looks (`dev.35`-`dev.38`, decisions 140-142):** bare and dead crowns show the game's twig cards, wood its bars, poles and stubs, blossoms each species' picture; evergreens bloom in leaf.
- **Freshness and seasons (`dev.39`-`dev.40`, decisions 143-144, G447, G452-G453):** the server recaptures a tree when it changes; trees no one reloaded show the season from the game's own root rules where the climate is real, as a display at the snapshot.
- **No cached terrain in dev.38-dev.40 (`dev.41`, G446):** a packed-only shader name broke the unpacked `lodterrain`; fixed, and every terrain program is now compiled by the check.
- **Walking away never changes a tree (`dev.42`-`dev.43`, decision 145, G448-G451, G454-G455; owner's rule):** sightings per chunk column naming exact runs, seen while loaded, a one-day hold, carry on from what was seen; the `SeenDay` table is ready to stamp all terrain. Accepted limit: the second before the draw edge.
- **Open:** the level-0/level-1 hand-off; the temperature path in game ([TODO](dev/TODO.md), "What Session 149 left open").

[Session 149](dev/sessions/SESSION_149.md) records `0.5.4-dev.35` to `0.5.4-dev.43`.

**0.5.4-dev.33-dev.34 (`02ddc3f`, `604e11f`, Session 148): lake ice and fruit tree trunks.** Verified with `33,604` fast-check assertions and `0` failures on both `1.22.0` and `1.22.7`, packaged (`dist/dodenslandscapes_0.5.4-dev.34.zip`, `94` entries, `1,203,739` bytes, SHA-256 `4da28748d9ab8e56753583a31f4ab876459585254fc5583888de7c2ed84574f3`), copy-installed in both local Mods profiles, reviewed with Sol (dev.33 one round, dev.34 five), unplayed, not pushed.

- **Lake ice at its texture's opacity (`dev.33`, decision 136):** vanilla draws lake ice see-through at 149/255; cached terrain drew it solid at full colour (owner's shots: vanilla's ice about 92/110/110 against ours 145/156/155). Its palette colour is now the texture mean scaled by coverage, 98/108/114, like glacier ice; the glacier seam rule is not extended. Expected to read slightly greyer than vanilla's.
- **Fruit tree trunks in their species' bark (`dev.34`, decision 137, G437-G441):** every trunk drew 116/92/67, the cut end's colour, for every species. Capture now records the species from the trunk's block entity as a palette variant (`species:plain|dead`); a trunk draws its species' bark colour and, in the seam band, its texture, aged bark when dead, every species' bark averaged when unknown. Servers store the average for older clients; barks are reserved before texture collection for two-page atlases; imported sections keep fruit tree variant colours (foliage too, which had been losing species and season). Existing caches change on recapture.
- **Open:** play both; the bark texture on a two-page atlas; a 0.5.3 client against a dev.34 server ([TODO](dev/TODO.md), "What Session 148 left open").

**0.5.4-dev.31-dev.32 (`cd750d8`, `cd85eb6`, Session 147): Farseer previews pause and resume.** Verified with fast checks, `0` failures on both `1.22.0` and `1.22.7` (`33,574` and `33,533` assertions on the final runs), packaged (`dist/dodenslandscapes_0.5.4-dev.32.zip`, `94` entries, `1,201,549` bytes, SHA-256 `c517decaeb8f46953d7bc4c131e2ec7e58aacabd483662b1ceba8e895a979b5a`), copy-installed in both local Mods profiles, designed and reviewed with Sol and an independent Opus review, unplayed, not pushed.

- **Pause, never stop (`dev.31`, decision 138, G442, G444-G445):** ModDB players on heavy modpacks lost previews for the session at every login. One chunk-thread tick serves one peek, then up to 30 generation steps (15 on Linux), so a healthy tick outlasted the 20 s window. `LodPreviewAdmission` now pauses admission on silence and reopens after a doubling cooldown (30 s to 10 min) once anything answers, proving life with one existence check; no chat (owner's choice); the error brake stays latched.
- **Dropped previews retried at once (`dev.32`, decision 139, G443):** a younger preview coming back proves older in-flight ones were dropped (first in, first out), so they no longer hold a slot for 5 minutes; coastline refinements asked for during a pause are kept.
- **Open:** play on a heavy pack; the third report's freeze; possible engine queue growth on very slow packs ([TODO](dev/TODO.md), "What Session 147 left open").

**0.5.4-dev.27-dev.30 (`470749f`, `aec33c2`, `1822a0c`, `2fdeaa0`, Session 146): the shader table, sub-blocks, and ground one block above the feet.** Verified with `33,533` fast-check assertions and `0` failures on both `1.22.0` and `1.22.7`, packaged (`dist/dodenslandscapes_0.5.4-dev.30.zip`, `94` entries, `1,197,521` bytes, SHA-256 `b28adb16679cc589dd6f64a5470e6b936394458333b994a72b52d0ec9a97fca3`), copy-installed in both local Mods profiles, not pushed. Each designed and reviewed with ChatGPT Sol to `[APPROVE]`.

- **The game's shader table (`dev.27`, decision 133, G434):** the game holds 100 named shaders, 50 for mods, and crashed on the next; the table now grows before any mod's registration overflows it. Owner-played with no visible change; the crash was not reproduced in game.
- **Sub-blocks (`dev.28`-`dev.29`, decision 134, G435):** level 0 draws fruit trunks, boulders, palisades and four slab materials at their own size (+0.79% quads, mesh time +1.0% on the owner's cache). dev.28's const box arrays cost AMD scratch memory per vertex (300 to 50 FPS); dev.29's `switch` measured 14.1 to 0.69 ms per 16M vertices offline. Owner: "The sub blocks look good", "Performance is back."
- **Ground one block above the feet (`dev.30`, decision 135, G436):** the packed back-face tests measured from `Entity.CameraPos`, the feet, not the eye, so cached tops one block above the player vanished. They now subtract the eye offset from the inverted view matrix. Proven offline on the owner's GPU with the real shaders; owner: "It's fixed." What made the old test show from dev.28 on is not found; parked by the owner.
- **Open:** the dev.28 trigger, NVIDIA, third person beside a cached wall ([TODO](dev/TODO.md), "What Session 146 left open").

**0.5.4-dev.24-dev.26 (`c985a5e`, `951b7bd`, `181ea2e`, Session 146): slabs at the vanilla edge and in water.** Verified with `33,399` fast-check assertions and `0` failures on both `1.22.0` and `1.22.7`, `0` Release warnings, packaged (`dist/dodenslandscapes_0.5.4-dev.26.zip`, `93` entries, `1,184,799` bytes, SHA-256 `7fe5f61590997dfbc06e3578f2b9648d00021e7abb8c57ded1d0a7a0be5a434e`), copy-installed in both local Mods profiles, not pushed. All three designed and code-reviewed with ChatGPT Sol to `[APPROVE]`.

- **Slab steps at the vanilla edge (`dev.24`, decision 130, G429):** vanilla draws every slab half a block tall, the cache only surface slabs, so half-block holes opened along the edge. On chunk planes a slab now covers only its lower half, with cave fill handled cell by cell; +0.61% quads on the owner's cache, draw clusters unchanged. Owner-played: no more holes.
- **Slabs under water and the wavy sand (`dev.25`, decisions 131-132, G430-G431):** capture reads liquid first, so slabs under water were never drawn; they are now read from the cell's solid layer. The sea floor's `sandwavy` tiles are laid by position with the engine's selector (`scripts/tile-selector-check.py`, 3,840/3,840 on both games). Owner-played: "Looks good."
- **Slabs at the waterline (`dev.26`, decision 131, G432-G433):** a slab with water over its top half keeps the cell as a `wet:<liquid code>` palette variant in the existing variant tail (`dev/WIRE_HISTORY.md`), drawn as the half slab plus the water; as water where half blocks are off; voted as water by parents. Older versions draw it as a dry, untextured slab. Existing caches change on recapture. `WetSlabChecks` (65 assertions, every fix mutation-tested). Owner-played: "Excellent. This looks good."
- **Open:** NVIDIA, issue 2's reply, and the review deferrals ([TODO](dev/TODO.md), "What Session 146 left open").

**0.5.4-dev.21-dev.23 (`82fc3cf`, `1c7fa47`, `64c961f`, Session 146): glacier ice matches vanilla, and raised `minbrightness` matches at night.** Verified with `33,244` fast-check assertions and `0` failures on both `1.22.0` and `1.22.7` (the checks' game DLLs confirmed per run), `0` Release warnings, packaged (`dist/dodenslandscapes_0.5.4-dev.23.zip`, `93` entries, `1,179,018` bytes, SHA-256 `f82f0284b8435ae388021247a2e5fd2bde709e22e88942ebfd3e40e18e04c347`), copy-installed in both local Mods profiles, not pushed. All three designed and code-reviewed with ChatGPT Sol to `[APPROVE]`.

- **Glacier ice at its texture's opacity (`dev.21`, decision 127):** vanilla draws glacier ice see-through at 70% opacity; cached terrain drew it solid at full colour (owner's paired shots: vanilla about 0.64x ours). Its palette colour is now the texture mean scaled by coverage, for the two vanilla blocks and, since `dev.23`, a slab mod's glacier half block (named by code, since baking breaks a texture rule, G427).
- **Raised `minbrightness` (`dev.22`, decision 128, G311, GitHub issue 2):** vanilla's level-0 block light is a `3/255` grey that `minbrightness` lifts; cached light now evaluates `applyLight`'s closed form per pixel, with dynamic-lights-off parity (owner's choice). `scripts/sky-light-check.py` compiles the real block in OpenGL against vanilla. Owner-played: *"Minbrightness matches great."*
- **Glacier seam faces (`dev.23`, decision 129, G426, G428):** at the edge of vanilla's see-through ice the eye passed into the cached chunk's hollow inside. At level 0, glacier ice now covers nothing on a 32-block chunk plane; cave-filled cells are asked by cell and still cover. `GlacierSeamChecks` (74 assertions, every rule mutation-tested); `glacierfield` on the owner's cache: +0.11% quads over 657 sections, draw clusters, water and mesh time unchanged. Owner-played 2026-12-03: "it all looked good".
- **Open:** NVIDIA, and a reply to issue 2 ([TODO](dev/TODO.md), "What Session 146 left open").

[Session 146](dev/sessions/SESSION_146.md) records `0.5.4-dev.21` through `0.5.4-dev.30`.

**0.5.4-dev.20 (`f6b57b3`, Session 145): Vertical hillside terrain seam holes fixed while keeping zero overlap (`OverlapMarginBlocks = 0`).** Verified with `33,089` fast-check assertions and `0` failures on both `1.22.0` and `1.22.7`, `0` Release warnings, all 14 ownership shader variants + 7 GPU pixel assertions passing in real OpenGL on both installs, packaged (`dist/dodenslandscapes_0.5.4-dev.20.zip`, `93` entries, `1,177,740` bytes, `DodensLandscapes.dll` only, `0` `.pdb`s, SHA-256 `9CCA7BD5AB18EE1C010473831E12DC18FDF0BD37995EC2E03C56A1460F01C2B0`), and copy-installed in both local Mods profiles.

- **Vanilla chunk-bounds unification & full-pool ownership (`dev.20`, decision 126, G424–G425):** Fixed see-through 1-block L-shaped chunk-edge holes on sloped/treed hillsides caused by Vintage Story `edgeOnly` re-tesselations assigning a shell-only `boundingSphere` to `edgeModelPoolLocations` while leaving `centerModelPoolLocations` on its earlier sphere. Added `VanillaChunkBoundsPatch` (Harmony unification on `ChunkRenderer.AddTesselatedChunk` and `TesselatedChunk.MergeIfEqual`, `.dlexact spherepatch [on|off]`), tri-state `Unavailable | Exact | Split` scanning across all centre/edge pools, `DrawsGround` LOD 1 range gating, same-frame `Before/0.994` upload refresh, ground-only `edgeY` plane check in `lodownershiptest.fsh` (water untouched), and `±1 X/Z` halo + ready-air-cell gating in `CanSkipSectionByPublishedMask`.
- **Owner-verified visually on RX 9070 XT:** *"Looks good, I don't see any holes like before."*
- **Open follow-up (`dev.20`):** `.dlexact audit` still reported non-zero `hidden with nothing drawing` counts (`122` at `96` render distance, `12` at `32` render distance) even with no visible holes — logged in [Session 145](dev/sessions/SESSION_145.md) and [TODO](dev/TODO.md) for next-session investigation, alongside Session 144's deferred RX 9070 XT initial fill-in `SwapBuffers` (`end`) hitch audit.

[Session 145](dev/sessions/SESSION_145.md) records `0.5.4-dev.20`.

**0.5.4-dev.19 (`e64004c`, Session 144): Multi-phase performance overhaul, native `libzstd` storage format v5, rain-lattice polish, and upper-mountain shadow fix.** Nineteen local checkpoints (`0.5.4-dev.1` `8d1ceac` through `0.5.4-dev.19` `e64004c`), verified with `33,047` fast-check assertions and 0 failures on both `1.22.0` and `1.22.7`, 0 Release warnings, all 5 OpenGL GPU shader suites passing, packaged (`dist/dodenslandscapes_0.5.4-dev.19.zip`, 93 entries, `DodensLandscapes.dll` only, 0 `.pdb`s, SHA-256 `942E2A29A47070D83245F7615E09B3A8F9E1E244240DF92F6A8DD03846D4C08A`), and copy-installed in both local Mods profiles.

- **Phase 1 — CPU, VRAM, GL overhead & SQLite concurrency (`dev.1`–`dev.7`, decision 122):** Fixed vertical-face Z-fighting on vanilla range entry (`dev.1`), retired dead expanded `MeshRef` and flat-packed duplicate GPU streams (~6.8× less GPU geometry VRAM per mesh), pooled `ClusteredPacked` staging buffers for zero-copy GL uploads, removed redundant steady-frame `GL.Get*` readbacks/queries, skipped zero-apron Farseer distance scans/remeshes, unlocked SQLite during section decompression (`DeleteSectionIfMatching`), and removed dead cave-culling buffers. Live RTX 3060 Ti A/B (`0.5.3` vs `dev.7`–`dev.11`): stationary 1% low improved `57–61 -> 70 -> 119–134 FPS`, flying avg/1% low improved `145/48 -> 162–166/53–54 FPS`.
- **VTML chat-freeze fix (`dev.8`, `94f1ca9`, G417):** Replaced raw `<...>` placeholders with `[...]`, escaped `&`/`<`/`>` in chat echoes and VTML tooltips (`EscapeChatVtml`), shortened bare `.dlset` chat reply to 1 line, and added a full-source `VtmlParser.Tokenize` regression check in `StaticAssetChecks`. Live-verified on RTX 3060 Ti.
- **Phase 2 & 4 — Ordered-weather skipping, deterministic rain lattice & flying hitch cuts (`dev.9`–`dev.10`, `dev.12`–`dev.18`, decisions 123–124, G418, G421–G422):** Confirmed via `dev.9` A/B (`0.0%` delta on RTX 3060 Ti driver 621.01) that NVIDIA already early-Z-rejects pre-passed cutout/outer fragments; added lattice-snapped `weatherGroups` empty-space skipping (`[0.0]` OIT delta, `.dlclouds groupskip [auto|on|off]`); added incremental ring-slot readiness resync, 1-frame shadow stagger, zero-LOH block table, bucketed 4-spare seam-fog texture pool, flat `byte[]` seam mask (`vh:prepare:farseer:mask` 0 slow frames on RX 9070 XT), and zero-allocation top-down `SelectSections<TSink>` 3D shadow map quadtree selection; refined the deterministic rain lattice to `10.0*k + 0.25*k^2` (`s < 144`, `4.3×` radial ripple reduction). Owner-verified on RX 9070 XT (`dev.18`: *"The circles are gone from the rain areas. It looks good."*, `dl:weather half trace` `0.563 / 0.610 ms`, frame medians `3.27 / 3.03 ms`).
- **Phase 3 — Native `libzstd` SoA delta blob format 5 & `0.5.3` assist transcoding (`dev.11`, `5780e22`, decision 121, G419–G420):** Reuses Vintage Story's bundled `Lib/libzstd.dll` via `Vintagestory.Common.Convert.ZstdNative` (zero extra DLLs/NuGet packages) with semaphore-bounded pooled native contexts and strict RFC 8878 single-frame validation. Offline 1,000-section real-cache benchmark: 1,000/1,000 bit-exact lossless, **`69.45 -> 37.85 MiB` (`45.5%` smaller)**, **`5.90×` faster encode**, **`4.71×` faster decode**. Keeps `SchemaVersion = "6"` (mixed v4+v5 caches read unchanged) and negotiates `AssistHello.MaxBlobFormat` (field 7) with background v5->v4 transcoding for `0.5.3` clients. Live-verified on RTX 3060 Ti.
- **Upper-mountain shadow fix (`dev.15`, `dev.17`, `dev.19`, `e64004c`, decision 125, G423):** Upgraded `lodhorizonshadow.fsh` to dual-channel `RG16` (`R` far ceiling `t >= 48` with `+4` bias; `G` unbiased `t >= 8` summit ceiling), unified the `G` receiver ramp to `(G - (y + 0.5)) / 3.0` across LOD/vanilla/seam fog, and added far away-wall self-shadowing (`vhWallShadow`) blended at the far endpoint of `vhHorizonBoxFade`. Owner-verified on RX 9070 XT (*"Excellent. Shadows look good now."*).
- **Deferred open follow-up (`dev.19` `.dlhitch` on RX 9070 XT):** Seven `389–1290 ms` `end` (`SwapBuffers`) stalls occurred during the first ~2 minutes of initial mesh fill-in / early flight (`11:50:58–11:53:02`), while the subsequent 90 s / 2,031-block flight had `0` frames `> 50 ms` (`318–328 FPS`, max `20.7 ms`). Not GC, not mod CPU phases, and not timed GPU passes (`opaque <= 1.37 ms`). Documented in [Session 144](dev/sessions/SESSION_144.md) and [TODO](dev/TODO.md) for later A/B and `LodGpuOpenGlArenaBackend.Upload` / `GL.BufferSubData` + `GL.GetError()` investigation.

[Session 144](dev/sessions/SESSION_144.md) records `0.5.4-dev.1` through `0.5.4-dev.19`.

**Release 0.5.3 (`v0.5.3`, promoted from owner-played `0.5.3-dev.110` `9901c7c`, 2026-11-24).** Verified with 0 failures on both `1.22.0` and `1.22.7` (`28,869` assertions), all 16 patched vanilla world shaders and 12 LOD terrain/water shaders compiled and linked cleanly in real OpenGL with 26 GPU shadow pixel checks passing, packaged on `1.22.7` (`dist/dodenslandscapes_0.5.3.zip`, 89 entries, no `.pdb`), copy-installed with SHA-256 verification in both local Mods profiles, tagged `v0.5.3`, and pushed. Added overhead sky-dome shadow face contrast (`dev.109`, `4c9c387`, decision 120, G415) on a new `Developer > Shadows` tab plus settings-scale spacing, blue rain icon (`LoadSvgWithPadding` explicit tint, G416), uniform handle text, and `Farseer` rename (`dev.110`, `9901c7c`). See [Session 143](dev/sessions/SESSION_143.md).

**0.5.3-dev.108: NVIDIA cached grass seasonal-row flicker fix (2026-11-24).** Single checkpoint in Session 142
(`ae5030b`, `28,858` assertions, 0 failures on both games, copy-installed in both profiles; owner-verified on NVIDIA
RTX 3060 Ti: "Excellent. That fixed it.", G414). Added `vhSnapPlane()` (`1/32` slack on horizontal faces) in
`lodfragmentinputs.fsh`, snapped rainfall height and face-aware seasonal coordinates in `lodsurfacecolor.fsh`
(`floor(coord + 0.5)` on vertical walls where float32 ULP at 512k+ exceeds `1/32`), and snapped `cellY` to 32-block
planes in `lodownershiptest.fsh`. See [Session 142](dev/sessions/SESSION_142.md).

**0.5.3-dev.107: Wave 2 opaque LOD terrain GPU optimization (`-26.5%` opaque GPU time on top of Wave 1, 2026-11-24).** Six
checkpoints in Session 141 (`dev.102`–`dev.107`, `45e1e85`, `28,856` assertions, 0 failures on both games, copy-installed
in both profiles; owner-tested across every checkpoint on RX 9070 XT, decisions 118–119, G411–G413). Overlook scene
(`1920x1080`): `vh:lod opaque` `1.992 -> 1.465 ms` (`-0.527 ms` / `-26.5%`), whole frame `4.625 -> 3.940 ms`
(`216.2 -> 253.8 FPS`, `+37.6 FPS`) via single-pass pure-solid L1+ (`SolidDepthPrepass = false`), dead water-code and
varying stripping, lean `VH_NO_SEAM` Outer-L0 tier with exact per-cell mask/seam classification, `64x64x64` 3D hardware
value-noise LUT on reserved unit `27`, and `.dlframe` chat completion notice. Reverted `nodiscard` L0 color after
catching coplanar seam Z-fighting (G411). See [Session 141](dev/sessions/SESSION_141.md) and
[PLAN_OPAQUE_TERRAIN_OPTIMIZATION](dev/plans/PLAN_OPAQUE_TERRAIN_OPTIMIZATION.md).

**0.5.3-dev.101: General in three columns, with Clouds, Rain and Shadows (2026-11-23).** Session 140 (`5763cb4`, `28,745` assertions, 0 failures on both games, copy-installed in both profiles; decision 117, G410). Three columns of five switches under short names with new Clouds, Rain (needs Clouds, greyed while off) and Shadows (off builds no shadow maps) switches; one-line L1-L6 boxes ("L1 928") and 44-unit shorter distance bar; presets set clouds, rain and shadows across the window, first-run prompt and `.dlset`. See [Session 140](dev/sessions/SESSION_140.md).

**0.5.3-dev.100: the seam fog behind clouds and in their shade (2026-11-23).** Session 139 (`dev.99`-`dev.100`, 0 failures on both games, copy-installed in both profiles; owner-played). Cloud between the camera and the fog hides it (G407, G409; owner: "Excellent"), and the fog takes the ground's cloud and mountain shade with a Terrain shade dial (decision 116, G408; owner: 292 FPS on and off, "It looks great"). See [Session 139](dev/sessions/SESSION_139.md).

**0.5.3-dev.98: a lightning bolt and its cloud agree (2026-11-23).** Session 138 (`dev.96`-`dev.98`, `28,734` assertions, 0 failures on both games, copy-installed in both profiles). The cloud stays lit for the bolt's life (G406; owner: "Much better"), a bright ball sits where the bolt enters the cloud's underside, for the game's bolts too (G405), and cloud in front of or around our bolt hides it (G404, decision 115; owner confirmed from above the clouds). See [Session 138](dev/sessions/SESSION_138.md).

**0.5.3-dev.95: faster distant terrain behind mountains (2026-11-23).** Session 137 (`dev.93`-`dev.95`, `28,719` assertions, 0 failures on both games, copy-installed in both profiles; owner-played dev.93-dev.95). Two-pass temporal HZB occlusion culling, pure-solid L1+ shaders and 1-tap hardware-linear lookups (decision 113) cut `vh:lod opaque` by 14.2%-27.0% on three paired `.dlframe 10 gpu` scenes (RX 9070 XT, mountain view `2.417 -> 1.764 ms`); exact water depth binds on Pass 1 and the vanilla-to-LOD water junction reads combined `liquidDepth` (decision 114, G402-G403; owner: "Excellent. That's all fixed."). The Wave 2 plan is [PLAN_OPAQUE_TERRAIN_OPTIMIZATION](dev/plans/PLAN_OPAQUE_TERRAIN_OPTIMIZATION.md). See [Session 137](dev/sessions/SESSION_137.md).

**0.5.3-dev.92: distant lightning (2026-11-23).** Eleven checkpoints in Session 136 (`dev.82`-`dev.92`), each verified with 0 failures on 1.22.0 and 1.22.7 (`28,630` assertions for dev.92) and copy-installed in both profiles; dev.82-dev.91 owner-played. Flashes inside clouds (decision 109; owner: "Excellent"), distant bolts beyond the game's weather (decision 110), delayed thunder from the game's recordings (decision 111, G393; owner: "The sound works great"), sky and ground glow with facing and land-shadowed bolts (decision 112, G396-G397, G399; owner on dev.91: "Everything looks good"), and Developer > Lightning dials defaulted to the owner's values. See [Session 136](dev/sessions/SESSION_136.md).

**0.5.3-dev.81, the seam fog stops shimmering and costs a third less (2026-11-23).** Session 135 (`dev.70`-`dev.81`, `28,419` / `28,431` assertions, 0 failures on both games, copy-installed in both profiles). The fog keeps a reprojected memory without depth rejection (decision 106, G385; owner: "substantially better"), its strip step uses the closing rate on slopes (G386; owner: "Acceptable"), and it marches half its tiles a frame and draws only foggy tiles (decision 107, G387-G389): 0.395 -> 0.249 ms at the owner's spot. See [Session 135](dev/sessions/SESSION_135.md).
**0.5.3-dev.69, wind-slanted organic rain curtains and a cheaper volumetric weather pass (2026-11-22).** Session 134 (`dev.67`-`dev.69`, `28,406` assertions, 0 failures on both games, copy-installed in both profiles). Wind-slanted organic rain curtains (decision 104; owner: "Excellent! This looks fantastic!") and a dedicated lightweight weather resolve with a baked 3D curtain volume (decision 105, G383-G384; interleaved 1440p benchmark `0.584 -> 0.332 ms`). See [Session 134](dev/sessions/SESSION_134.md).

**0.5.3-dev.66, seam band ground textures and the game's underwater light (2026-11-22).** Session 133 (`dev.62`-`dev.66`, `28,397` assertions, 0 failures on both games, copy-installed in both profiles). Band ground textures match vanilla at the seam (`GroundTextureDetail` 0, per-position alternates/turns/mirrors, decision 101, G381; owner: "I literally cannot tell where vanilla ends and LOD begins."), speckle defaults to 0 and submerged faces keep their texture slot (decision 102, G379; owner: "Looks much better."), and `SubmergedLight` copies the engine's 0.67 liquid occlusion and `sky - (d - 1)` bed light with clarity 0 by default and a one-time reset of saved clarity (`WaterLightModel`, decision 103, G380, G382; owner: "Outstanding!"). See [Session 133](dev/sessions/SESSION_133.md).

**0.5.3-dev.61, forest Z-prepass, bare-earth Horizon Mountain Shadow Map, and weather-free seam lighting (2026-11-21).**
Session 132. Six checkpoints (`dev.56`-`dev.61`, `28,340` assertions, 0 failures on both games), copy-installed in both
profiles. Packed opaque Z-prepass and outer-L0 foliage thinning (decision 98; forest ~140 -> ~175 FPS, owner: "Performance
seems really good."), fixed coarse shadow ribbons (G375), the pre-baked `1024x1024` bare-earth peak Horizon Mountain Shadow
Map with near-vanilla 3D depth-skip (decision 99, G376-G377; owner: "Excellent! Much better."), and weather-free seam
lighting under per-pixel cloud shadows (decision 100, G378, unplayed). See [Session 132](dev/sessions/SESSION_132.md).

**0.5.3-dev.55, unified world-shader shadows, cached 3D LOD shadow map, and dense-forest shadow optimization (2026-11-21).**
Session 131. Four checkpoints (`dev.52`–`dev.55`, `28,261` assertions, 0 failures on both games), copy-installed in both
profiles. Retired the dev.45–dev.51 full-screen shadow overlay (`lodvanillashadow.*`) and injected distant hill, outer 3D,
and projected cloud shadows directly inside all seven vanilla world shaders (`VanillaShadowShaderPatcher`, decision 96,
G371–G372, G374), replaced 2-block tree blobs with a cached `2048x2048` 3D LOD shadow map (`LodShadowMap`, decision 97,
G373), and isolated injected samplers on high units `10..14` (owner on dev.54: "It all looks great!"). See
[Session 131](dev/sessions/SESSION_131.md).

**0.5.3-dev.51, ground under far weather, water handoff under rain, and initial vanilla terrain shadows (2026-11-20).**
Session 130. Nine checkpoints (`dev.43`–`dev.51`, 28,020 assertions, 0 failures on both games), copy-installed in both
profiles. Ground under far weather (decision 94; owner: "Looks good."), water handoff fix under rain/cloud dividing out
OIT 0.365 revealage (decision 95, G366; owner: "Looks much better."), and the full-screen vanilla terrain shadow pass
(`dev.45`–`dev.51`, G367–G369, later retired in dev.52 in favor of world-shader injection). See
[Session 130](dev/sessions/SESSION_130.md).

**0.5.3-dev.42, dry-weather culling and shared cloud shadows (2026-11-20).** Session 129. Copy-installed to both
profiles, not pushed. It met the 2.2 ms recovery target in the isolated ridge benchmark. With Far Clouds and shadows enabled,
the original dev.41 capture was 8.64 ms per frame. The late dev.42 capture was 5.28 ms, a 3.36 ms improvement at the
same viewpoint on the AMD Radeon RX 9070 XT at 1920×1080. The late dev.42 control with Far Clouds off was 5.21 ms.
The shared shadow-map build took 0.026 ms on the GPU. Terrain was still filling during the shadows-only test, so
total shadow cost in isolation remains open.

Far Clouds remains opt-in. Terrain and water share a shadow map built from the actual cloud slabs each frame.
Receivers inside the cloud envelope or outside the padded map can trace the slabs directly. The cloud-only shader
skips falling-weather work when no wet cells intersect the configured reach and clips rays that cannot meet the
cloud layer. Rain, snow and hail still share the distance-ordered weather pass, with a vanilla particle handoff
near the player and falling precipitation masked over Farseer.

- **Offline verification.** The Release build compiled on 1.22.7 with zero warnings or errors. Fast checks passed
  with 27,794 assertions on 1.22.0 and 27,788 on 1.22.7, with zero failures. The volumetric shader harness passed on both.
- **Remaining in-game checks.** Natural-storm appearance and the vanilla handoff during movement, shadow edges at low
  sun, controlled rain-only and shadow-only timings, and sustained play on another GPU remain open.

[Session 129](dev/sessions/SESSION_129.md) records the benchmark and its limits. The
[weather plan](dev/plans/PLAN_CLOUD_AND_RAIN_OVERHAUL.md) tracks the remaining work.

**0.5.3-dev.38, ordered volumetric weather (2026-11-19).** Session 128 records the shared 50-block weather field,
separate cloud and rain reach handles, repeatable `.dlframe` captures, `.dlclouds here` comparisons, and saved import
notice dismissal. Dev.35 aligned cloud shadows with the sunward path through the slabs, and dev.36–dev.38 cut GPU
work in offline storm and shadow fixtures. See [Session 128](dev/sessions/SESSION_128.md).

**0.5.3-dev.20, rain from its clouds, terrain shadows, steady distant light, distance haze (2026-11-17).** Session 127,
dev.13 to dev.20. Copy-installed to both Mods folders, not pushed. 27,639 assertions, 0 failures on 1.22.0 and 1.22.7.
Compatibility numbers stay 1/4/6; the client config gains nine keys (the cloud look, terrain shadows and haze). The owner
played dev.13 to dev.19, judging them against his reference screenshots; dev.20 is not seen.

- **Terrain shadows (decision 87, G361):** two height-map rings of land and canopy: 8-block cell means to about 4 km
  (mountains and forest masses) and 2-block highest tops within level 0 (small hills and every tree, trees as canopy
  blobs). They follow the sun's own height, longest at sunrise and sunset, and fade under a cloud hiding the sun
  (dev.19, G354). Owner: "Looks good. Performance seems good too." and "Looks very good." Cost not measured.
- **Distant light (decision 88, G355):** lit without the weather where the player stands, from the game's own light at the
  vanilla edge to the steady light 512 blocks beyond. Owner: "Looks very good."
- **Distance haze (decision 89):** toward the seam fog's steady colour, zero at the vanilla edge, thinner from high up;
  Developer > Haze (60%, 3 km). Unplayed. Reverses for distant terrain the Session 63-64 rule (owner's request).
- **Rain (decision 86, G356-G359):** rain falls where the game rains, from a rain cloud `RainClouds` builds on every raining
  tile (near ones too), as a curtain in a share of the cloud's own colour (tone 0.35, the owner's), hidden by nearer clouds.
  Judged up to dev.15 ("better ... still feels like general fog"); dev.16 not judged since the owner set rain aside.
- **Cloud shadows (decision 85, G360):** their own depth (0.55, the owner's), held to the seam, giving way by the player's
  own cover there; owner: "Darkening on approach is better."
- **Settings:** every value a dial on the Developer tab (owner): Developer > Clouds (switches and seven dials) and a new
  Developer > Haze; `.dlclouds` sets and saves each, and `.dlclouds here` compares the game's rain with the far weather's.

**0.5.3-dev.12, clouds past vanilla's (2026-11-17).** Session 126, dev.1 to dev.12. Copy-installed to both Mods folders,
not pushed. 27,400 assertions, 0 failures on 1.22.0 and 1.22.7. Blob and schema stay 4/6; protocol 1 gains feature bit 3
and `AssistClimateRequest`/`AssistClimateReply` (append-only); the client config gains seven `FarClouds*` keys. The owner
played dev.3, dev.4, dev.6 and dev.8-dev.11; dev.12 is not seen.

- **Far Clouds (decision 82):** the game's own volumetric cloud grid out to 5,000 blocks (`.dlclouds`, Developer > Clouds),
  off by default. Owner, dev.3: "Clouds look great", no measurable cost; the game's cloud thread allocates 22-33 MB/s of
  `Vec3d` on the bigger grid, gen0 pauses at most 3 ms, no frame held 10 ms or more.
- **Far weather (decision 83, G346):** where a client has only dummy weather, rain fronts are the game's own world-wide field
  fed the climate field's rainfall, and each far region gets a weather pattern with the game's weights. A saved
  `/weather setprecip` makes rain uniform everywhere (G347); `.dlclouds` says so.
- **Cloud shadows (decision 85):** on cached ground and water, from the game's cloud map, as dark as vanilla's far shadow,
  independent of the game's shadow setting (owner). Owner: "pretty good".
- **Far climate from the server (decision 84, G351-G352):** held regions first, the world's generator once it reproduces
  them; on his world 9 of 9 regions matched, 270 regions answered in about 100 ms of work, and far climate is
  real under 100% of the far sky.
- **Rain shafts (decision 85, G348-G349, G353):** columns under distant rain clouds, on with Far Clouds; working since dev.9
  and without a screen-fixed pattern since dev.11, but the owner still finds them too bright and misty; dev.12 is darker and
  sparser and unplayed. Their cost is unmeasured.
- **Seam fog:** its screen-keyed dither, the cause of its splotchy shimmer, is removed (dev.12); the mock-up shows the seam
  hidden as before (1.0% average and worst) and the same cost; unseen in game.
- **Fixed:** Defaults on Developer > Plants reset the Farseer look dials.

**0.5.2-dev.52, the settings window, Dense Leaves and the NVIDIA stalls (2026-11-03).** Session 125, dev.33 to dev.52.
Copy-installed to both Mods folders, not pushed. 27,056 assertions, 0 failures on 1.22.0 and 1.22.7. Compatibility numbers
stay 1/4/6; the client config gains `DenseLeaves`, `FindsStayVisible` and `PresetPromptRound`. Owner-played on his AMD
RX 9070 XT and on an NVIDIA RTX 3060 Ti (Ryzen 5 5600G, 1080p, two 4096 x 2048 atlas pages): "Everything looked good" on
NVIDIA, "everything seems great" on AMD. He promoted it to **0.5.2** the same day: only the version stamps and the
mod page link (`/show/mod/75034`; the slug address 404s) changed.

- **NVIDIA stalls (decision 81, G341-G342):** the mod's drawing stalled 8-19 ms several times a second on the RTX 3060 Ti,
  flat with the mod off, on drivers 576.52 and 621.01. Timed parts named the depth pyramid's classification, then the cull
  pass's live counters: measurement-only GPU-to-CPU read-backs that hold the frame on NVIDIA even once fenced. Both run only
  under `.dlhzb on` now; the steady slowest 1% went from 23.5 to 10.1 ms. The pyramid itself stays on for culling.
- **Leaves (decisions 70, 80; G343-G345):** Dense Leaves (on by default) layers each leaf sheet to about 75-81% leaf, with
  rounded tile corners; owner: "Bravo! That looks good!" Vanilla Style is a fifth shape, in no preset ("Too High Cost",
  ~0.7 ms). Dense pictures and berry bush sheets are made at asset load and packed by the game, so they work on two-page
  atlases, where the late insert had built none.
- **Settings window (decision 64):** preset buttons across the top with Custom as a readout and the version at the row's end;
  cost words Minimal/Low/Moderate/High, the seam fog Varies; Plant Detail on General, the plant switches under Developer >
  Plants; NO SAMPLER beside Farseer; no tips through an open list; the Automatic label flashes when a locked handle is
  dragged. The preset prompt offers Max, recommends Quality and asks again for 0.5.2 (decision 63).
- **Finds Stay Visible (decision 71):** off by default, so resin, mushrooms, flint and ore shrink with distance.
- **Open:** layered crops may still use a late-inserted picture on two-page atlases; `.dlgpu off`/`on` leaves terrain
  undrawn on that NVIDIA machine; the ModDB page and the `modinfo.json` website link before release.

**0.5.2-dev.32, what each setting costs and new presets (2026-11-03).** Session 124, dev.28 to dev.32. Copy-installed to
both Mods folders, not pushed. 27,014 assertions, 0 failures on 1.22.0 and 1.22.7. Compatibility numbers stay 1/4/6; the
client config gains `Level0Pixels`. The owner played dev.31; dev.32 is not seen.

- **Benchmarks (sandbox, frozen `vintage cave tales-2`, view distance 32, his mods, RX 9070 XT, no GPU split):** the detail
  target dominates (1.5/2/3 save 0.57/0.80/1.03 ms against 1 px); Cache 2,048 saves 0.29 and 4,096 to 8,192 costs about 0;
  seam fog and seam blending about 0.1 each; biome colours 0.05-0.09 together; every other switch under about 0.05.
- **Farseer (decision 78, G335-G336):** its cost was re-asking each tile's coverage every frame, about 8 us a tile. Each
  tile's answer is now remembered inside margins: Cache 8,192 with reach 8,192 went from 2.99 to 1.73 ms against 1.75 with
  Farseer off. 0 differences in about 30 million checked answers and in his play with the checker on; owner: "Everything
  looked good".
- **Presets (decision 79):** Performance 2,048 / Farseer 8,192 / no fog / 3 px with every free switch; Balanced 8,192 / fog /
  2 px, every switch, seam blending over a third of level 0; Quality 8,192 / fog / 1.5 px, every switch, level 0 out to
  1 px (`Level0Pixels`); Max (Ultra renamed) 1 px everywhere. Measured whole at a valley and an open spot, before the
  build: Performance 1.69 / 1.50 ms, Balanced 2.96 / 2.64, Quality with his hand-set level 0 at 960 3.92 / 3.79 (+0.5 ms
  for the level-0 reach, G340), Max 4.57 / 4.45. Played through dev.33-dev.52.
- **Far Biome Colors (G337):** not broken; it changes almost nothing because the client knows climate only 1-3 km out.
  0.05 ms or less; on from Balanced up, its own switch kept (owner).
- The window's cost tags were relabelled from these numbers in dev.33-dev.34.

**0.5.2-dev.27, shore foam, water blips and the band's reach (2026-11-02).** Session 123, dev.23 to dev.27. Copy-installed
to both Mods folders, not pushed. 26,998 assertions, 0 failures on 1.22.0 and 1.22.7. Compatibility numbers stay 1/4/6;
the client config gains `BandReach`. The owner played dev.23-dev.25 on his AMD card; dev.26 and dev.27 are not seen.

- **Shore foam (decision 75, G330-G331):** the OIT water program reads the scene's depth as vanilla does. Owner on dev.24:
  "Looks very good!"; 0.6 was "way too light", so strength stays 1.0. Cost unmeasured; far shimmer not looked for.
- **Water blips (decision 76, G332):** cached water drawn into the quarter-size liquid depth from each texel's centre.
  Resolved at full resolution by majority in dev.25, owner: "huge difference"; dev.26 gives cached ground, its sky fade
  and Farseer the exact images; normal play "didn't seem to be an issue". NVIDIA, where they were worst, not yet tested.
- **Band reach (decision 77, G333):** the seam band covers a share of level 0 beyond vanilla's edge, Ultra (now Max) 1, Quality 0.66,
  Balanced 0.33, replacing a fixed 128 blocks. Speckle 0.1 (was 0.15). Unplayed.
- **Benchmark:** a per-setting sweep on a copy of `vintage cave tales-2` is designed and deferred to a new session.

**0.5.2-dev.22, Distant Lights and fixes from play (2026-11-01).** Session 122, dev.19 to dev.22. Copy-installed to both
Mods folders, not pushed. 26,938 assertions, 0 failures on 1.22.0 and 1.22.7. Compatibility numbers stay 1/4/6, with a
fourth append-only tail in format 4 for block light. His last session ran dev.22; shaders compiled first time on all four
builds on his AMD card. Owner on dev.22: "Your fix for the fruit trees and fog worked. Everything looks good."

- **Distant Lights (decision 73):** lamps, torches and lava light cached ground, read from the game's finished light per
  column. Owner: "seems to work great", with a night shot of warm pools far away. Frame cost unmeasured, no on/off pair.
  NVIDIA unproven. Land gains light only as chunks load again.
- **Fog in open land (G327):** fruit trunks trimmed to nothing left holes to the sky, and one hole costs its 32-block cell
  the Farseer handoff. Fixed in dev.22; the check fails without the fix. Other fog banks coming from trunks is inferred.
- **Three-tall bushes (G326):** cave culling's section copy dropped `PaletteCanopy`. Fixed in dev.20, with a check that the
  copy carries every field.
- **Pale ruins (decision 74, G328):** invisible chisels and multiblock fillers draw as structure wood. Owner saw the roofs.
- **Lupines:** wear sheets, a block and a half tall.
- **Berries:** studied and dropped by the owner; a cluster is under a pixel at cached distance.
- **Spikes:** frames of about 350 ms are F12 screenshots (G329). Small spikes are unexplained, set aside by the owner.

**0.5.2-dev.18, plants drawn as what they are (2026-11-01).** Session 121, dev.8 to dev.18. Copy-installed to both Mods
folders, not pushed. 26,875 assertions, 0 failures on 1.22.0 and 1.22.7. Compatibility numbers stay 1/4/6, with a third
append-only tail in format 4 for fruit tree variants.

- **A short Cache distance:** the void is closed (dev.8, replay 4,832,311 void cells to 0, owner: looks good, G316). The
  missing ground was an arena ceiling sized from that distance (dev.11, G317); inferred from page counts, not tested by
  flying at 384 or 512, though his sessions since show no packed failure.
- **Leaves (decision 70):** Leaf Clusters with Tops is the default, chosen by the owner from shot pairs. 74-82% of cubes'
  quads on two worlds; 257/141 FPS against 260/145 at one pine spot. Shaded by how buried they are.
- **Plants tab (decision 69):** Plant Detail over a switch per feature; saving proved by his config (G318).
- **Owner-seen and good:** crops, vines ("look good"), flowers ("look great, actually"), stripes gone, the fruit tree slit
  gone, ferns and bushes "looks better" on dev.17.
- **Changed since his last look (dev.18):** bushes a block and a quarter tall, mushrooms from the right picture with no plant
  tint. Harness-tested only.
- **Forage Markers (decision 71):** mushrooms, flint, ore and amber resin. Seen in play, with mushroom colour fixed since;
  no report on resin, flint or ore in the open.
- **Ultra:** not run here; measured and renamed Max in Session 124.
- **Anti-aliasing** runs at full strength from vanilla's edge; shimmer and smearing still need his eye.

**0.5.2-dev.7, plants and a shorter cached distance (2026-10-31).** Session 120. Copy-installed to both Mods folders,
not pushed. His dev.7 session compiled every shader path first time and held 232-257 FPS (a median frame of 3.8-4.1 ms).

- **Reeds and ferns (decision 67, G313-G314):** crossed planes wear the game's sheets at every level-0 distance.
  Owner: "Cattails look great", and ferns "looked great up close". Papyrus has no far model and stays plain.
- **Plant Textures:** on in Quality and Balanced, off in Performance, independent of seam blending. Off keeps plain
  tapered planes with no remesh. Harness-tested; the switch itself has not been reported on.
- **Leaves (decision 68, G315):** textures stay inside the seam band. dev.5 kept them past it, and the owner found them
  useless past about 500 blocks, so dev.6 removed them. No on/off pair was taken.
- **Cached distance:** 256 to 1,024 in 64-block steps, then 512. Owner: "Cache moved in 64 increments."
- **Open:** a Cache distance below the explored distance leaves a void before Farseer and the fog (TODO).
- **Evidence:** 26,664 assertions, 0 failures on both games, four runs. The count still varied once this session.

**0.5.2-dev.3, reeds at distance (2026-10-31).** Session 120. Cattails drew only under trees because capture
starts at the rain map, which ignores blocks rain falls through, and reeds in water were read as water (G312;
measured on one cache: 13 of 9,277 reed runs topped their column, none was a water reed). Capture now looks
above the rain map and under fluids, for reeds only. Reeds draw as two crossed untextured planes, turned to the
camera, 2.75 blocks tall at level 0, and as a mat of their colour past it (decision 67). He found plain planes
underwhelming, which led to dev.4. Cost is an estimate from his 30 October session (about 4.6 million quads held 30 s
in), 0.1-0.2% more quads. Existing caches gain reeds only as land is captured again.

**0.5.2-dev.2, the first ModDB reports (2026-10-30).** Session 120; details in `dev/PLAYER_REPORTS.md`
(private). Copy-installed to both Mods folders, not pushed. The owner ran it once on 1.22.7; none of its
fixes has been judged in play yet.

- **Game versions:** declares 1.22.0, compiled on 1.22.7, intended for 1.22.5+. 0.5.2-dev.1 was owner-played
  on 1.22.0 with no errors from the mod. Dev.2 passes the fast tier on both, and a load probe through the
  game's own resolver compiled all 7,617 methods on both (G308); it does not cover Harmony's attach. The owner
  closed testing below 1.22.5.
- **Algernon crash (G306, decision 65):** the sampler ran the game's map layers on our background thread
  while the chunk thread ran them too. One lock now covers both, for Algernon without Watersheds. Harness- and
  integration-tested headless: bypassed, it crashed within a second with the player's stack; locked, no crash
  on 1.22.7 (654,765 samples) or on a real 1.22.0 server (597,696). The real builder's tile pattern showed 0
  slow ticks over 20.7 million points and matched the no-sampling control (pregen 2:04, 11.4 previews/s). The
  harsh random test's stalls were 98% garbage collection, its own load, not the lock (G309). Not run with the
  real builder and a connected player.
- **"World is in use" (G307):** the game's own save stays open after a chunk-thread crash. Source-traced. Our
  reader's close race was real and is fixed, but left no handle.
- **Generation stall (G238):** a landed write restarts a section's age, so `SaveBacklogAge` fires only when a
  section really has not reached the disk. Harness-tested; crystalkiori has not confirmed.
- **Logs (decision 66, G310):** about 150 of our client lines down to 17 and 83 server lines down to 10 on two
  archived sessions; his dev.2 session agreed (17 of 365 in the main log, 117 in the debug log).
- **Brightness (G311):** distant terrain and water follow `minbrightness` by the game's formula; exactly 1 at
  the default. From pull request 1, credited. Harness-tested; not seen at a raised setting. Superseded in
  0.5.4-dev.22 (decision 128): the level-0 grey it left out turned nights cyan.
- **Also:** cached distance minimum 512; Farseer's held ticks by reason; `SteadyStateAllocation`'s warm-up.
- **Open:** in TODO under "What Session 120 left open".
- **Evidence:** 26,569 assertions, 0 failures, three identical runs.

**0.5.1, the release (2026-10-22).** Session 119. The owner played 0.5.1-dev.7 and promoted it; only the
two version strings changed, and the zip matches dev.7's 47 files apart from `modinfo.json` and the DLL's
version stamp. Copy-installed and pushed; not tagged, not on ModDB.

- **Packed shader on NVIDIA 617 (G299):** the packed fragment stage is GLSL 3.30 again; at 4.30 the game's
  own `fogandlight`/`skycolor` int/float `clamp` calls were ambiguous and an RTX 5090 drew no cached land.
  The fix is source-traced against that player's log (the indirect stage, identical now, compiled there);
  the owner's NVIDIA machine draws the packed path on dev.2 onwards.
- **Whole-world sweep:** every explored column, nearest an online player first (spawn while empty),
  re-sorted off-thread as players move; the probe fallback keeps 4,096 blocks around the first player;
  `SweepRadiusChunks` retired (a saved 0 keeps the sweep off). Sandbox: 60 minutes on a bodanboys copy,
  nothing generated, 17,410 proven captures, but it never reached land past the old square; its slowdown
  from about 8 to 2.7 columns/s after 35 minutes is unexplained.
- **Import status:** every affected player gets a once-a-session popup (ten minutes or more of land left
  within their own Cache distance) and a faint bottom-right progress line (one minute or more), fed by
  `AssistImportStatus` every 5 s. Harness-tested only; never seen in game.
- **NVIDIA and fresh-install seam fixes:** the speckle and the band's steps snap a face's plane (G300,
  owner-confirmed on NVIDIA); the two-tile grass strip test reads a fresh install's 4096 x 2048 atlas in
  pixels (G301; the owner reports the NVIDIA machine "much better" on dev.5); band textures follow the
  packed quad's exact face (dev.4, not the cause, kept).
- **Part-tinted plants (G303) and clear texels (G302):** cattails, flowers and the rest are coloured from
  their model's parts with their leaves' own maps; sod roofing is green; the band reads see-through texels
  as the mean, which ended the glowing lime cattails (owner on dev.7: "the color is correct").
- **Open:** cattails not under a leaf block never render; the NVIDIA camera-motion warble is watched,
  unexplained; tint-slot pressure on modded worlds unmeasured (all in TODO).
- **Evidence:** 26,453-26,512 assertions, 0 failures per build (the count still varies between runs).

**0.5.0, the release (2026-10-20).** Session 118. The owner promoted his newest played build, 0.4.175,
to 0.5.0; only `modinfo.json` and the project file's version changed, and the zip matches 0.4.175 file
for file apart from those two stamps. It is copy-installed and pushed; it is not yet on ModDB and the
repository is still private.

- **Release checklist:** zip spot-check passed (licence files present, no .pdb, version 0.5.0); fast
  tier passes; modinfo's one-sentence description still holds. Not run: the shipped-zip smoke test and
  the game-launching tiers (both launch the game).
- **Logs through a player's eyes (step 4b):** no errors; the always-on once-a-minute hitch report
  (client) and "Cache work" line (server) are developer telemetry a player sees; hiding them needs a
  new build (TODO).
- **ModDB page:** a card description built by private tooling in `notes/moddb/` (Word document and a
  local editor); ModDB's paste rewriting is G297. Pictures are on ImgBB at full size.
- **Evidence:** 26,432 assertions, 0 failures at 0.5.0; the count varies between runs on the same source: 26,377 then 26,432, with 0 failures
  each, and the suite that varies is not identified.

**The settings window, presets that set detail, and the no-sampler warning (0.4.165-0.4.175).**
Session 117, built from the owner's screenshots; every build owner-played.

- **No-sampler warning (0.4.165):** sampler mods stay optional (silhouette plan D13). The server tells
  each player where Farseer's heights come from (`AssistWelcome` field 10); with silhouettes offered and
  neither Algernon's Terrain Sampler nor Watersheds found, General shows a short red note, full text on
  hover. Never seen in game yet. README: Recommended mods.
- **Window (settled decision 64):** tabs General and Generate, plus Developer while the remembered
  Developer options switch is on. Developer holds every dial in Anti-aliasing (with an LOD detail target
  slider), Farseer look and Seam fog sub-tabs. General: "LOD Thresholds (Drag to adjust)", Automatic
  (Recommended) and a line on why, the distance bar, a rule, Visual features in two columns with cost
  words (Seam fog High, measured 0.52-0.68 ms; Farseer and Water Effects Low, estimates), and paused
  loading and Developer options in the action row. Labels shrink to 92% of their box when long (G292).
  Defaults leaves all-cores and Developer options alone.
- **Presets (settled decision 63):** a preset sets the seven switches, draw distance, Farseer and its
  reach, the seam fog and the automatic target, and turns Automatic on: Performance 2,048 / Farseer 4,096
  / no fog / 3 px; Balanced 4,096 / 8,192 / fog / 2 px; Quality 8,192 / 8,192 / fog / 1.5 px (values revised in
  0.5.2-dev.32, decision 79). Quality is
  the new-install default and Defaults; a first-run prompt asks once. The owner found the feature
  switches barely move his frame rate; distances and the target are the real levers. Geometry savings
  (about 56% and 25% of Quality) are arithmetic.
- **Automatic thresholds (decision 35, G294):** the vanilla floor holds L1 only.
- **Fog at login (G296):** held 5 s from entering the world, then a 2 s fade. Harness-tested only.
- **Generate from Settings (G293):** "Open Live Controls + Unpause" closes the pause menu, unpausing the
  game, then opens the live window. Harness-tested only.
- **Evidence:** 26,432 assertions, 0 failures; unseen items and estimates are in TODO.

**Pre-release review and its fixes (0.4.157-0.4.164).** Session 116. Release polish first: a new
icon from the owner's own screenshot (0.4.158, after a drawn one in 0.4.157) and a one-sentence
description (0.4.159). Then a whole-project review in three passes (broken, security, performance),
report-only until the owner chose; findings and progress are in `notes/pre-release-review-2026-10-19.md`
(private). Every fix below is harness-tested only; none of these builds has been played.

- **No legacy-data move (0.4.160, settled decision 60, G276):** nothing under `vintagehorizons` is read,
  moved or deleted; it was the original Vintage Horizons' folder for anyone but the owner.
- **Spawn-relative coordinates (0.4.160, G287):** the Generate page, `/dlworldgen` and `/dlgen` take
  and print x z as the game's coordinate display does; request field 9 `SpawnRelative`.
- **Admission limits (0.4.161, 0.4.163-0.4.164, settled decision 61, G288, G290):** no reply to a
  section or tile request over 64 keys, from a connection that has not said hello, or past 256 queued;
  one hello per connection; an unchanged silhouette request is acted on at most once per 5 s, measured
  from the last one acted on. A moving player's silhouette reach is followed on the server and never
  depends on the client asking again.
- **Batched savegame reads (0.4.162, G286):** each batch is its own query, so the game can save
  between them; a check shows a save failing during one long query and succeeding between batches.
- **Decode limits (0.4.163, G291):** a section that unpacks past 64 MB, claims 4,096+ runs in a column
  or a 1,024+-byte block code is refused before allocating.
- **Smaller (0.4.163):** the request pumps skip their sort when every slot is taken and otherwise sort
  by precomputed distance; command dials read `1.5` and `1,5`; the join line names the real cap.
- **Documented, not built (settled decision 62, G289):** the section list and change notices cover the
  whole world; filtering them by radius breaks section sync, so a design that keeps sync correct is a
  post-release item. README: Requirements (OpenGL 4.3, no Macs), "Sharing the server's cache".
- **Open:** P1 - every bad first minute in the owner's 2026-10-18 logs coincides with 150-1,000 sweep
  loads; correlation only, to be measured with `SweepSavegame: false` (TODO).
- **Evidence:** 26,277-26,408 assertions, 0 failures.

**Mist down the cached terrain's wall, and a steadier fog colour (0.4.149-0.4.156).** Session 115.

- **The curtain (decision 58):** without Farseer the cached terrain ends in a wall from the lip to
  y = 1 in empty sky. The seam fog hangs a veil over it: dense falling streams with the wall dimly
  visible between them (wall 3.6-5.5% visible on average in the mock-up, up to 27-42% between
  streams), rolling over the lip, crossing the top at a third of the fall speed, falling at 8 blocks a
  second times the drift dial, bent by a slower unseen eddy field so its shapes change as they fall,
  and ending in tendrils 48 blocks below the foot. It never rides the wind. Farseer's fog is unchanged
  (the mock-up's Farseer render is byte-identical to 0.4.148's). Owner-played through eight builds:
  coverage right, then "Good enough" after 0.4.156.
- **Fog colour (decision 59, G284):** the game's fog colour carries the weather over the player and
  the cave darkness at their block; the seam fog takes those at 30% and the time of day whole. Owner:
  much better.
- **Cost:** one scene, owner-measured: fog off 490 FPS, fog only 390, Farseer on 410 - the fog costs
  about 0.52 ms a frame. The curtain's own work was cut by about 70% of its extra texture reads in the
  mock-up without moving those numbers, so most of the cost lies elsewhere in the fog. 0.4.156 paces
  the outline's main-thread tile walks by time (960 a second) and reports main-thread timings in
  `.dlfog stats`; neither has been measured yet (the only readings were taken at the instant of
  switching on, G285). The outline's path tracing allocates about 4 MB/s on the main thread while
  travelling.
- **Tools:** `scripts/fog-mockup --cliff` renders the Farseer-off edge with views from the sky, level,
  below, along, the ground, straight down, side-on and at the foot, and prints wall visibility, march
  cost per ray, motion, pulsing and tendril morphing.
- **Evidence:** 26,355 assertions, 0 failures. G281-G285.

**Release polish: tree colours, a settings window for players, and seam fog without Farseer
(0.4.143-0.4.148).** Session 114.

- **Log sides (0.4.143, owner-confirmed):** the engine's block colour is the "up" texture, a log's cut
  end, so distant redwood sides drew 2.5 times vanilla's brightness (G277). Walls carry their own
  colour: block table rows 8-9 and snapshot wall colours.
- **Branchy leaves (0.4.144, owner-confirmed):** tinted inside their shape, not on the block, they drew
  untinted; they are drawn as the plain leaves of the same tree.
- **Settings window (0.4.145-0.4.148, owner: "It looks good"; superseded by Session 117):** an
  Advanced settings switch hid the dials; Generate works through its own buttons; the login notice has
  **Open settings**; `.dlconfig <tab>`; the window is 640 units tall so it fits 1080p at GUI 1.5 (it was
  820).
- **Farseer defaults (0.4.146):** the owner's look (reach 4,096, sky tint 2.0, light bias 0.75, far
  fade 0.70, geometry 50%, hill softness 25%); LOD edge depth/width fixed at 0/32 and removed.
- **Seam fog without Farseer (0.4.146, decision 57):** with Farseer off or offering no tiles, the fog
  traces the cached terrain's own edge in a disc to 0.75 of the far distance. Seen correct in the
  bench sandbox, after its world's black server ambient was cleared (G278), and since Session 115 in
  his own world; the fog uses the natural fog colour (owner), with player-local darkening taken in
  part since 0.4.152 (decision 59).
- **Evidence:** 26,211-26,296 assertions, 0 failures. The bench harness works again (G280).

**Release preparation: renamed Doden's Landscapes, relicensed, and three long-standing faults fixed
(0.4.136-0.4.142).** Session 113.

- **Name (0.4.138, owner):** Doden's Landscapes, id `dodenslandscapes`; `.dl` commands; `[Landscapes]`;
  the assembly, channel, asset domain, settings files and cache folder renamed with the id (G276).
  0.4.138-0.4.159 moved the earlier builds' `ModData/vintagehorizons` and settings files once at first
  start (owner-played: his 7.8 GB moved in place and the world drew 1,148 sections from it); 0.4.160
  removed the move, because that folder is also the original mod's (settled decision 60). Builds either side of the rename do not see each other's
  assist (`dev/WIRE_HISTORY.md`).
- **Other LOD mods (0.4.139, owner):** this mod always draws and keeps no switch to step aside. A
  login window names a known LOD mod that is switched on (Farseer, ChunkLOD, TopoHorizon, Distant
  Vistas, the original Vintage Horizons), OK only; otherwise a general reminder shows until "Don't
  show again", which never hides a named conflict. The log names the same mods. Owner-played: the
  general notice shown and dismissed. Beside the original Vintage Horizons: untested.
- **Licence (0.4.140, owner):** GPL-3.0 only, (c) Doden, with a section 7 exception for Vintage Story
  and its libraries (`NOTICE`); MIT notices for AliasFactory's Vintage Horizons and Farseer in
  `THIRD-PARTY-NOTICES`; all three ship in the zip and a check pins them.
- **Lost silhouette previews (0.4.137):** the engine discards a peek dequeued in the chunk thread's
  first tick after a pause (G273); a silent preview is re-issued once while the thread visibly
  works. Source-traced; the re-issue has not been seen in play.
- **Startup shader errors (0.4.140):** six link errors in every log since at least 0.4.134, replayed
  by the engine's startup summary, came from building shaders before the engine refilled its
  include table (G274). Shaders now build on the engine's reload. Confirmed in his logs: "shaders
  ready after 1 attempt(s)", no link errors.
- **"?" walls (0.4.141-0.4.142):** ordinary cube blocks carry `all=game:unknown`, reached through
  the walls' skip-the-top rule (G275); such a texture is refused and the wall copies the top.
  Confirmed visually near the cliffs where he reported it; 0.4.142 logs one line and counts the rest.
- **Evidence:** 26,214 assertions, 0 failures - the collector checks now read the start-up file as
  shipped, so they pass with his collector on.

**Coarse terrain briefly drawn over the game's own ground: fixed in 0.4.135, accepted by the owner on
a fresh world on 2026-10-07; the temporary recorder was removed in 0.4.136.** Session 112.

- **Report:** a screenshot from 0.4.129 while exploring showed rough coarse LOD terrain over the
  game's terrain for a moment; rare, but jarring. That session's log had rotated out.
- **Cause (source-traced):** a section standing in for a child without a mesh drew its whole
  footprint, 1,024 blocks across at L4 and 2,048 at L5, so one new piece of ground at the loaded edge
  put coarse columns around the player (G269). New ground's placeholder ancestors also paid a store
  miss and an empty background read per level before the first mesh (G271). And a chunk the engine
  announces is not yet tessellated, so its first ownership probe failed and it waited for the
  interior sweep, about 0.6-2 s by arithmetic, while both renderers drew it (G270). Not a regression.
- **Measured read-only on his cache:** L1-L5 tops never rise into a chunk that is empty in the real
  world (0 of 28,573 chunk columns); L6 does in 1.0%; chunk-edge walls rise into a neighbour's air
  cell on 0.3-1.0% of chunk faces, which the air rule never hides (G272).
- **0.4.135:** stand-ins cover only the waiting quarters while the clustered path draws (packed
  clusters for opaque ground, a per-section uniform for water, thin cover, depth and OIT); announced
  chunks are rechecked at the front of every frame, up to 64 a frame for up to 10 s, until the probe
  hands them over or the engine's upload state says no mesh is coming; placeholders skip the store.
  The ownership rules are unchanged. `.dlstandin on|off` switches the first two, session only.
- **Held (owner):** letting air above ground the game draws hide cached terrain, which would close
  the chunk-edge walls; it is a terrain-ownership change.
- **Evidence:** human-tested on a fresh world on 2026-10-07 ("seemed to work well"); the recorder's
  log agreed: half of freshly announced chunks handed over within 94-219 ms and 95% within 281-578
  ms after the first minute, every stand-in drawing only its waiting quarters. One 18.4 s stand-in
  at the player ("not asked for yet") is unexplained. The recorder was removed in 0.4.136.

**The stutter while exploring is solved for the owner by the all-cores garbage collector
(0.4.128-0.4.134).** Sessions 110-111.

- **Cause:** the slowest frames are .NET gen1 collections, 10-20 ms each. With the default
  (workstation) collector, a small collection runs after every 48 MB on the owner's CPU, 450-750 a
  minute while exploring new terrain, and briefly-living objects (the game's chunk meshes waiting to
  upload) survive them into gen1. While gen1 collections outnumber 1% of frames they set the 1% low
  (G263).
- **Chunk thread (0.4.132, decision 53):** with one generation thread on 8+ processors the engine
  re-scanned parked neighbour requests up to 168,000 times a second, building a closure per request
  (G261). The rest sleeps it after an idle pass only where the engine would spin. Headless: the
  thread's garbage 713-816 MB/s to 9-35, its CPU 0.97 to 0.19 cores, pregen 100.7 s against vanilla's
  101.2. In play total garbage fell (803 to 339-644 MB/s) but the owner felt no difference.
- **All-cores collector (0.4.133 launcher, 0.4.134 setting, decision 54):** with the Server GC
  (adaptive heap count), collections fell to 25-38 a minute, time frozen from 2.5-5.2 s to 0.26-0.40 s
  a minute, the longest freeze from 35-40 to 22-23 ms and the 1% low to 92-138 FPS. The owner:
  "Felt MUCH smoother." It costs about 0.3-0.5 GB (whole game 9.3-9.5 GB against 8.8-9.2), and the
  first minute after joining has 56-139 ms collections (G267). The switch, on General since 0.4.167
  (a Performance tab before) and off by default, edits `Vintagestory.runtimeconfig.json` with a backup and applies from the next start.
- **Recorder:** `.dlhitch` names the collector at start, writes its minute report in the background,
  and each minute gives the longest freeze in one frame, frames held 10 ms or more, memory, exact
  allocation (G264), allocation by thread and type, and this mod's jobs. The chunk thread rest adds
  idle passes and the thread's exact allocation to the server-work line.
- **Also:** this mod's own garbage was cut in 0.4.131 (seam-fog rebuilds from about 100 MB/s to 1-2);
  claim re-reads work during the sweep (0.4.128, G257); terrain-change acceptance tests 2/3/16 and 5
  passed in the sandbox; A4 is dropped.
- **Evidence:** owner-played and human-tested for feel; the rest headless-integration-tested; 25,967
  assertions.

**Section sync is built and passed a dedicated sandbox test (0.4.126-0.4.127).** Session 109; the
plan's Phase B, previously unstarted.

- **The defect it fixes:** a player's game asked a server only for sections it did not hold, and the
  live refresh reached only players online at the time. A section changed while someone was away was
  never offered to them again, and their cached copy stayed stale for good.
- **Server:** every server-cache row carries a version, stamped once per checkpoint and committed with
  the counter. A generation names the cache's lineage and is re-minted on a format purge or a
  version-less write by an older build, which a trigger catches. The server answers a join with
  every level-0 section written since the client's recorded version, then broadcasts every 30
  seconds. Joins and broadcasts share one FIFO, which keeps each player's spans contiguous.
- **Client:** it records the generation and version it caught up to, plus the held sections still
  owed, written with each span's version in one transaction. It fetches owed sections nearest
  first, 32 at a time, inside the serving radius. A debt settles only when a copy at least as new
  as announced is merged and durable. A merge frees its fetch slot at once (G256). Integrated play
  does not take part.
- **No record** (first join after the update, or a rebuilt cache) re-checks every held section,
  newest winning: the owner's choice on 2026-09-22, over keeping what the client has. It is
  resumable, so it happens once.
- **Measured** on a copy of the owner's 1.85 GB server cache: the in-place migration takes 3.6 ms
  for the column and 62 ms for the index. A full re-check list reads in 9.5 ms and a live broadcast
  in 0.02 ms, from a covering index. The first index shape was ignored by the planner (G255).

| Sandbox join (dedicated, default serving limits) | Result |
|---|---|
| 1, 0.4.126: first join, fresh caches | Server's live saves arrived as spans; 71 sections merged; catch-up measured at ~1 section/s (G256) |
| 2, 0.4.127: 10 held sections rewritten while away | Exactly 16 changed sections announced; 18 owed merged and saved within ~30 s |
| 3, 0.4.127: nothing changed by the test | Exactly the 19 rows of the server's final save announced; caught up in 31 s |
| 4, 0.4.127: a version-less write, as an older build makes | Generation re-minted; all 59 held sections re-checked in 31 s |

- **Not established:** a real second player, the owner's own play, and the large-world re-check
  time. About 15,000 held sections at 8/s is an estimate of roughly 30 minutes and 700 MB per player
  on a bodanboys-sized world.

**Farseer's seam fog is in a state the owner is happy with; exploring shows hitches of unknown
cause.** Sessions 107-108.

- 0.4.123 redesigned the fog as a natural bank by column optical depth, and the owner called its
  shape fantastic. 0.4.124 split its density, built its outline from every in-reach tile rather
  than the view (G248), and marched it at half resolution. 0.4.123 cost 400 against 550 FPS in one
  scene, about 0.68 ms per frame at 1440p.
- He then found the wall too dense to see Farseer through, though it had to stay dense to hide the
  seam, and saw its fog vanish in one frame whenever the seam moved. Offline, 0.4.124 on his 60/60
  dials showed 1.7% of the terrain behind it from ground level: a bank normalized by its column is
  a wall from the side (G251). And replacing the field removed the old fog outright (G254).
- 0.4.125 made three changes:
  - a seam strip about 3 blocks deep hides the seam on its own; it rests on the surface each ray
    lands on, and steps cannot jump it (G252-G253);
  - the bank is quoted along a level crossing, so Farseer shows through it;
  - a worker-built residual of the previous field dissolves over Fog fade time, 0.8 s by default.
- Offline: the seam shows at most 1% from five viewpoints and 6% straight down (0.4.124 at 60/60:
  12%), and about half of the terrain behind the fog shows from ground level. On a 10-block ramp the
  strip leaked up to 91% before it was anchored to the landing surface.
- His 0.4.125 session compiled all three fog programs, reset the densities once and logged no fog
  failure. He said "Everything looked good", and his tuning then became the defaults.
- He also reported hitches while exploring new terrain, with the minimum FPS dropping low
  periodically. The cause is unknown (the fog or Farseer, the savegame sweep changes, or something
  else); it is noted in TODO for future performance work and has not been measured.

**The startup sweep's payoff is demonstrated in play, on the owner's own world.** Session 105,
production-observed 2026-09-20 from his `test2` logs and measured offline from the files afterwards.

| `test2` start | columns read | skipped as already captured | loaded | sweep duration |
|---|---:|---:|---:|---:|
| 0.4.118, first adoption | 17,219 in 1.2 s | 0 | 10,439 | ~25 min |
| 0.4.118, restart | 17,296 in 1.6 s | 10,040 | 399 | 37 s |
| 0.4.119, restart | 17,296 in 1.1 s | 10,172 | 267 | 27 s |

- Both restarts verified 256/256 sampled absent positions still absent, and generated nothing.
- Capture errors and unloaded-before-capture drops were zero across all three.
- After a clean quit on 0.4.119, **35 of 10,423 claims no longer matched the savegame - 0.34%**,
  against 399 of 10,439 (3.8%) for the equivalent measurement one build earlier. The stale ones
  cluster where the player stood: 16% of claims within three chunks of him, 4% within seven, 0.28%
  of the 8,190 beyond forty.

**The fingerprint now covers the landscape rather than the whole stored row (0.4.118).** Session
105; the measurement that motivated it was taken offline on his own savegames, read-only.

- Over 25 days of his play and generation, 13,754 of 62,390 columns moved their fingerprint -
  22.05% of the world, and **43.5% of the 31,583 columns inside his 128-chunk sweep square**, which
  is where all of the change is.
- Of those changed columns: 81.87% changed blocks, fluids or decors; 12.08% changed only non-chisel
  block entities; 5.98% changed only entities, light or mod data; 0.07% changed chiselled contents.
  The block-entity churn is berry bushes, mycelium, transients, tree hollows, locust nests, beehives.
- The hash now keeps blocks, fluids, chiselled-block contents, the layer count and the structural
  markers, and drops light, light saturation, entities and their count, the block-entity count, mod
  data, server mod data, light positions, decors and the placed/removed counters. **Decors are
  excluded by the owner's decision** of 2026-09-20: ground gaining decor is being worked on for
  other reasons anyway.
- The rule is an exclusion list, so a field a future game version adds still counts as a change.
  Chisel classes come from the game's own block registry, so a mod's own microblock subclass is
  covered; hard-coding the two vanilla names would have dropped it silently.
- Verified with the shipping code against the same two real savegames: **13,754 flagged columns
  become 11,307**, matching an independent offline prediction exactly, with **no column flagged that
  the whole-row hash did not already flag**. Without the chisel filter it would be 12,967. About 45%
  of the bytes are no longer hashed; other mods' chunk data (Watersheds groundwater and flow
  vectors) was 84% of the bytes in a sample of his rows.
- 17.8% is a **lower bound** on capture-irrelevant churn: any change to the packed block bytes was
  counted as relevant, and some of those cannot alter a distant section.

**A claim used to be wrong the moment it was made; 0.4.119 fixes that.** Session 105.

- The sweep fingerprints the savegame once at world start, then loads a column. Loading a dormant
  column is itself what changes it - the engine catches up transient blocks, snow and block entities
  on the way in - and the capture reads the corrected column, so the cache is right. The claim
  carried the pre-load reading, so the next start loaded the column again for nothing.
- Measured at 7.0% of claims on 0.4.116 (162 of 2,323, his own world) and 3.8% on 0.4.118 (399 of
  10,439). In the sandbox, where the whole sweep square sits inside the player's load radius, 26.3%.
- Three signals agreed on the mechanism: claims made in the sweep's first 90 s were stale at 10.6%
  against 5.2% for later ones; columns the sweep had loaded changed at 33.6% against 0.019%
  elsewhere; and 48 of 162 disputed columns had had their cached section rewritten after the claim,
  against 2.2% of agreeing claims (G240).
- 0.4.119 separates taking a durable capture from claiming it. The world-save event schedules a
  re-read a few seconds later - `GameWorldSave` fires *before* the engine writes and there is no
  "finished" event - and the claim is taken from what the file then holds. A column with a capture
  queued, or no longer durable, is left settling.
- Fallbacks: no read path claims from the startup reading as before; a session ending with columns
  still settling claims them the same way, because losing a save interval's proven captures would be
  worse than a stale claim; and re-read batches unanswered three times say so once and turn the
  refresh off for the session.
- **Under load (Session 110):** a save during a long load pass turned claim refresh off until
  0.4.128 (G257); since then a sandbox sweep read back 5,459 of 5,459 claims after saves. Whether a disputed claim's recapture is *wasted* is measured for 48 of 162 columns and
  argued from `ChunkDirty` semantics for the rest; it is not proven.

**The background audit and the dormant-terrain snow refresh report themselves for the first time
(0.4.119).** Both begin when the startup sweep finishes, and the server printed a status line only
while a job was unfinished, so on 2026-09-20 both ran nine minutes on his world with the log silent
about either - G237's shape a second time (G241).

| Arm, `test2` 0.4.119, about 12 minutes | Result |
|---|---|
| Background audit | 10,591 columns re-read at 16/s, **81 no longer matched** and were queued for recapture, one full pass over 10,431 claims |
| Audit dispute rate | 0.76% of re-reads, against 0.71% in the sandbox |
| Dormant-terrain snow refresh | 550 recaptures, 81 regional campaigns, 23 dormant-region probes over 12,551 candidates, **12,104 still queued at 1/s** |
| Claims | 273 recorded, 273 read back after a world save, 0 from the startup reading, 0 waiting |

- The snow-refresh backlog is the debt of six weeks unreachable behind an uncleared flag. About
  three hours of background priority loads on that world; **no FPS or frame-time run has yet been
  taken with that trickle running.**
- The mod's own arms are a floor on claim staleness: each dormant column they wake is updated by the
  engine and written at the next save, which disputes that column's claim (G243).
- Claim re-reads queue behind the audit's 16/s stream: claims for the 20:54 save were not written
  until 20:56:39. Not a correctness fault, but a session ending in that window falls back.

**Terrain change detection: phase A is built and played (0.4.113-0.4.119).** Sessions 103-105.
Phase B is section sync, at the top of this section.

- **The probe pass is gone.** The sweep reads the savegame itself through a private read-only
  connection on its own thread, rather than asking the engine 70,225 times at ~320/s through the
  chunk thread that also loads player terrain. On the owner's `test2` the whole index reads in
  1.1-1.6 s; on his 3.22 GB `bodanboys` it measured 73.3 s cold. The index covers the whole world
  rather than the probe square, so edge columns have better neighbour knowledge than before.
- **The read path detects the journal mode and never sets it**, paces reads in short batches with
  yields (relaxed under WAL), waits out `SQLITE_BUSY`, validates the schema rather than guessing at
  an unexpected one, and disables itself for the session with one named line on any failure, after
  which the sweep probes exactly as it did before. Its checks prove the connection cannot write.
- **A column is skipped only when the savegame's content fingerprint and the cache's proven one are
  both known and equal.** Either unknown means "assume changed". A column earns its claim only once
  its capture reached the durable row, never when its savegame row was read (G232) - and since
  0.4.119, only from a re-read taken after the world has saved (G240).
- **Claims live in the `ColumnFingerprint` table** created with `CREATE TABLE IF NOT EXISTS`, and
  carry a rule version in `Meta`. No schema bump: an existing cache gains the table empty, a missing
  entry reads as "assume changed", and a rule change drops the claims with a line naming how many.
  A cache-format purge now drops them alongside the sections they describe.
- **The background audit** re-reads a rotating slice against those claims and queues a mismatch for
  recapture under the sweep's own safety and scheduling rules. It disputes only claims this cache
  makes. `AuditColumnsPerSecond` defaults to 16 and 0 disables it with no residual cost. Its
  production numbers are in the current result above.
- **Dropped: A4's clean-shutdown fast path** (owner, 2026-09-26). There is no hook after the
  engine's final save (G236), so its marker cannot record the file's post-save state, and A3 cut the
  scan it would skip to 73.3 s of off-thread reading. A4's other half - re-fingerprinting after the
  engine writes - is what 0.4.119 built, in the shape the plan's own 2026-09-19 correction describes.

**The owner played 0.4.116 on `test2` and called it good.** Session 104. First play verdict on
phase A, superseded for sweep numbers by the 0.4.118/0.4.119 sessions above.

- The read path opened on a **WAL** world - change counter 100 - and read all **15,112 columns in
  9.9 s**, with no probe progress lines in the log at all. A3 works on his machine.
- He reported consistent minor FPS dips while exploring new terrain. Attribution: mostly vanilla,
  plus the ~4% of the 1% low the frontier A/B already measured for the sweep. His session was the
  worst case - the sweep was doing first-adoption work throughout, capturing 3,986 sections with its
  capture backlog at 31-40 against a limit of 32 - and that cost is one-time per world.
- The sweep did not finish in that ~10 minute session. It has since finished twice on that world.
- One unloaded-before-capture drop, no capture errors, no client-side errors. The 0.4.118 and
  0.4.119 sessions had none at all.

**A status number read as an alarm and was not.** Session 104; 0.4.117 fixes the diagnostic.

- His log read `52 dirty, oldest dirty 307.6s, 7.38 saves/s`. Those cannot describe one queue.
- A section keeps its first-dirty timestamp while it continues to change, and `CompleteSave` clears
  dirty state only when the completed revision is still the newest. During a sweep the coarse parent
  sections are re-dirtied continuously by mip propagation, so one ages without bound while the
  writes keep up (G238).
- **No storage-pressure brake was added**, reversing plan §11.3. Braking on that age would have
  throttled the sweep permanently for a benign reason; the dirty count never approached its limit;
  and the save queue is already bounded at `MaxStorageBacklog` = 256. This was a diagnostic defect.
- The line now reports the oldest as *changing* for that long and prints the storage queue depth.
  The sweep's own status logs once a minute without `VINTAGEHORIZONS_STATS`; the phase and
  allocation dumps stay development-only.

**Dormant-terrain snow refresh has never run, and now does.** Found 2026-09-20 while building the
audit into the same code path.

- `verifying` was set when the absence verifier started and never cleared. The sweep's tick handler
  returns immediately while it is set, so **every tick after the startup sweep completed has done
  nothing since `0596d30` (2026-08-02)**, including in the accepted 0.4.64 baseline. Automatic snow
  refresh, its canary and its regional campaigns have therefore never executed once.
- Nothing reported it: the status line reads configured state — candidate counts, rates, campaign
  totals — rather than whether any work happened, so it always printed as healthy (G237).
- This is the likely reason winter convergence has sat in the debt list unresolved.
- Reviving it switches on a path that issued engine priority loads with none of the brakes added
  since, so the refresh arm now takes the capture-backlog brake, the engine-generation gate and the
  player-activity hold with its rate floor. Sandbox-observed executing for the first time;
  convergence is **not** demonstrated.

**Farseer: P1-P4 and most P5 built (0.4.77–0.4.125).** Sessions 92–100 and 106–108.
- **Availability and switches.** The saved client choice defaults on. Integrated/LAN servers offer
  silhouettes automatically unless `EnableSilhouettes = false`; dedicated servers default off and
  require `EnableSilhouettes = true`. Their requested reach is clamped by
  `SilhouetteReachBlocks` (8,192 by default). `.dlsilhouette` is a session-only override.
- **Height sources, best first:** captured terrain, the engine's Terrain-pass preview, then an
  accepted optional accelerator. Watersheds is preferred when both supported samplers are present;
  Algernon's Terrain Sampler is accepted alone; neither is required. The accelerator supplies a
  64-block coarse grid off the main thread, and one engine preview refines likely low/coastal
  ground. A named failure disables it for the session and previews take over.
- **Builder and store.** Work is nearest-first through a reach-plus-one-tile disc, yields to every
  shared automatic-generation gate, and stops preview work on generator silence or worldgen errors.
  Tiles persist in `<savegame>-silhouette-server.db` (its own schema 1) and merge better origins.
- **Transport.** Current peers exchange bounded revision manifests and nearest-first tile requests;
  16 may be in flight. Every accepted request ends in success, explicit refusal or bounded retry.
  World-session identity rejects stale packets, and tiles/offers outside the moving reach are
  pruned. The old direct-push form remains for 0.4.77-0.4.85 peers.
- **Client and rendering.** Worker meshes exist at 16/8/4 quads per 512-block tile and are selected
  by projected size. Frustum/back-face culling remain. At a data frontier, only the Farseer edge
  slopes down through an adjustable buried apron; the distant field keeps its representative
  height. Every installed L0-L6 LOD mesh carries exact 32-block coverage derived from the opaque
  top surfaces it actually emitted. A camera-position-only target/parent/descendant selector and
  stable vanilla readiness suppress Farseer only where replacement can draw; unknown coverage
  leaves the fallback present. World-directed slope shading and gentle depth shading separate
  overlapping ridges. The pass follows cached opaque terrain through the existing far-plane policy
  and shared classic colour.
- **Seam fog.** It is built from every Farseer tile within reach, whatever the camera faces.
  - **Outline.** The exact directed replacement frontier is traced into maximal paths and smoothed
    by a fixed-window moving average.
  - **Field.** A bounded worker-built field stores signed lateral distance, seam-ground height,
    conservative skip distance and open-end fade. The worker also measures how far the staircase
    strays from the centreline.
  - **Medium.** A seam strip a few blocks deep hides the seam: its column is 3.5 optical depth over
    the measured stray plus a small margin, it rests on the surface each ray lands on, and march
    steps cannot jump it. Above and around it the bank is scenery, quoted along a level crossing so
    it stays see-through: beyond its core it fades exponentially, wider over Farseer, and erodes
    into wind-stretched strands with a faint haze. Sunlight shades both below the horizon fog
    colour.
  - **Dissolve.** Each build also carries the previous field onto the new lattice as a residual
    whose weight wears down over Fog fade time; the thicker of old and new shows, and new fog
    appears at once.
  - **Draw.** A half-resolution depth-aware raymarch with a checkerboard depth choice feeds a
    depth-aware upsample. The noise comes from a baked mipmapped 3D texture, and billow drift is 6
    blocks per second at speed one.
  - **Composition.** The veil draws after water/OIT, sampling primary depth read-only and
    preserving primary alpha/depth.
- **Persistence, scheduling and settings.** A lazy client store reads nearest saved tiles for
  instant rejoin and closes when off. Decode/mesh work is capped off-thread; owner publication,
  coverage, pruning, remesh and upload are bounded. The **Farseer** tab persists enable, reach,
  Outline detail, Hill softness, apron width/depth, classic-look dials, the Seam fog switch and twelve
  fog dials: Seam strip density and height, Fog density, coverage, spread, height, floor depth,
  billow size, drift speed, Fog fade time, Fog quality and edge softness. `.dlfog` toggles the fog for the session. Cached draw and reach
  remain scale handles.
  Performance turns it off;
  Balanced/Quality turn it on. Off sends one final demand and clears network, RAM, workers, GPU
  meshes and projection extent. The shader is compiled only after a drawable tile arrives.
- **Not built:** optional P5 island/inlet refinement, complete player-facing Farseer rename/license
  bundling, P6 Terrain Ahead, and P7 canopy.

| Silhouette evidence | Result | Level |
|---|---|---|
| Owner test 0.4.77, singleplayer | Silhouettes drew; they "don't connect well with immediately adjacent terrain" | Human-tested |
| 0.4.77 exit hang | The 16:04 `bodanboys` launch, not the 16:11 quit. Previews stopped being answered after 99 coast-map errors, the server never suspended, and the owner killed the game (G201) | Log-measured (Session 93) |
| Owner test 0.4.80, `bodanboys` | The stall guard fired. The world-generation thread was silent about 3.5 min after 144 coast-map errors; three suspend timeouts named `chunkdbthread`; leaving took about 2 min and completed (G204) | Log-measured |
| Store after that test | 96 tiles written at exit (61 KB) | Read offline, read-only |
| Region rebuilt per preview | Identical dungeon placements repeated 4× per region on `bodanboys` and `test2`; `test2` did not stall (G203) | Log-measured; source-traced |
| Worldgen heights on previews (P0.1) | 0 of 1,024 zero on the first preview; forest map present (Watersheds and TerraPrety, 1.22.7) | Log-measured |
| P0.3 comparison, 0.4.83, two fresh worlds (1,680 and 4,096 chunk corners) | Median error 1 and 2 blocks, 95% within 5, worst 21 and 11; lean +1.5 and +1.9; land/sea disagreement 11.6% and 5.9%, almost all at the waterline; 0.01–0.02 ms per sample; both accelerators identical. The worst points were most likely shallow water and low land, not the sea floor first recorded (G208) | Integration-tested on isolated dedicated servers (Session 94) |
| P0.3, 0.4.84, `p03-cold` (270,336 cells, every 4 blocks) | Median error 1, 95% within 4, max 63; lean +1.4; land/sea disagreement 3.7%; 0.16% of cells 8+ blocks off, almost all on land or at the coast. Answers taken before the land existed matched later ones at every cell, and a new region's first sample took under 1 ms. Sea level 82 | Integration-tested over two server sessions (Session 95) |
| Accelerators with Watersheds installed | Algernon's sampler answers Watersheds' height function. Both include river valleys, neither applies the channel carve, and both return the top solid block, as the stored map does | Source-traced (decompiled) |
| Owner's accelerator decision | Accuracy accepted; use Watersheds when both supported samplers exist and Algernon alone otherwise | Human decision; implementation source/harness-tested |
| Client persistence | Leaving and rejoining immediately restored the prior Farseer terrain | Human-tested; cold process/full-disc restart still open |
| 0.4.93 geometry reduction | Owner saw no visual difference after the 16/8/4 reduction and called the performance-oriented removal successful | Human-tested visually; no controlled final timing |
| Early performance observation | About 550→450 FPS at 8 km before the final simplification | Informal owner observation, not a controlled A/B |
| 0.4.94 join | Visible bands and an over-sunken far field; rejected. The owner clarified that only the Farseer edge should slope down near real terrain | Human-observed; removed/reworked in 0.4.95-0.4.97 |
| 0.4.98 suppression | Substantially more stable than 0.4.99, but broad suppression could precede replacement readiness | Human comparison; superseded |
| 0.4.99 readiness handoff | Farseer shifted as the camera turned and a gap reopened beside LOD terrain because ownership came from current-frame/frustum selection | Human-observed; source-traced; superseded |
| 0.4.100 stable handoff | Camera reaction fixed, but broad Farseer geometry remained over visible LOD because only L0 resident meshes were recognized | Human-observed in screenshots; source-traced; superseded |
| 0.4.102 surface fog | Exact boundary location worked, but the visible result was bright, flat and angular with chunk-shaped outlines | Human-observed in screenshots; design rejected |
| 0.4.103 volumetric fog | The layered mesh occupied air, but cards stayed visible and broad water became a near-black void; the client logged repeated OpenGL `InvalidOperation` | Human-observed and production-observed; superseded |
| 0.4.104–0.4.105 guarded draw | Shader compiled, then the first fog draw still failed. The single-attachment blend-helper error was fixed first; the next log proved a second error remained | Production-observed; source-traced; superseded |
| 0.4.106 typed-uniform fix | Corrected integer upload to a declared float uniform. The owner reported that the fog looked “very good” | Human-tested; source/static regression-tested |
| 0.4.107 post-water fog and radial corners | Fog composites after OIT and water stays visible; the owner called the result excellent. Screenshots still showed a rounded/missing diagonal quadrant at turns | Human-tested; corner limitation human-observed |
| 0.4.109 swept ends | The owner called the fog's ends excellent, then reported sharp corners everywhere. The square swept end protrudes at every turn of a staircase frontier | Human-tested; the sawtooth is human-observed and reproduced offline |
| 0.4.110 rounded ends and rim wobble | Plan-view rasterization of the real mesh over a staircase seam: the regular sawtooth is gone and the outline is irregular and continuous. Peak plan density falls 2.71 to 1.50 as the spikes go, so the core still saturates and only the rim thins | Measured offline from the real mesh |
| **Owner acceptance of the fog, 2026-09-19** | Played 0.4.111 and accepted the fog work. The itemised sub-observations the gate asked for — Fog drift speed at 0% and 300%, and the aerial staircase/ninety-degree views — were not separately reported, so the acceptance is a whole-result verdict rather than per-dial evidence | Human-tested |
| Client log for that session | `lodsilhouette` and `lodsilhouettefogvolume` both compiled at 16:13:27; zero `InvalidOperation`, zero GL errors, Farseer never disabled, clean exit at 16:18:36. The client store held 1,097 tiles from earlier sessions and the client asked for a 4,096-block reach | Production-observed (read offline) |
| 0.4.110 drift rate | The previous 0.006 noise-units/second offset is 0.6 blocks/s at a 100-block billow size, and was time multiplied by the live dial, so only a dial change moved it. Drift is now integrated and applied as 6 blocks/s at speed one | Source-traced and static-checked; not human-tested |
| 0.4.120 rounded path | The owner reported the ribbon shape better, but two distant screenshots showed hard internal gradation lines from card intersections | Human-tested; superseded by 0.4.121 |
| 0.4.121 continuous field/raymarch | The owner reported the fog itself much better and the old internal lines absent; one screenshot showed the bright stepped ownership handoff still readable, and trying every available dial could not make it dense enough | Human-tested; core failure human-observed |
| 0.4.122 normalized core | The owner found it too bright, too dense and unnatural (`2026-09-21_09-44-39.png`). Offline, its seal was 10-30 times the bank's density and its column reached optical depth 9-20: an unlit ribbon with a 6-8-block edge (G246) | Human-observed; reproduced offline; superseded |
| 0.4.123 natural bank | Shape "fantastic"; at 35% density the seam showed from above (`16-50-02`), at 60% it was covered (`16-51-46`); the ribbon deformed with the camera; 400 FPS with fog against 550 without in one scene | Human-tested |
| 0.4.124 split density, terrain-built outline, half-resolution march | All three fog programs compiled and loaded, the one-time density notice appeared, and no fog failure was logged in his session; he said "getting better" and later saved seam 60% / outer 60% | Production-observed; human verdict general |
| Offline mock-up of 0.4.124 defaults | At most 5% worst-pixel seam show-through from above, at a distance, at ground level, from the Farseer side and along the seam; 6.5% average and 12.5% worst straight down at 60% seam density | Measured offline (`scripts/fog-mockup`), not in game |
| 0.4.124's bank from the side | On his 60/60 dials, 1.7% of the terrain behind the fog showed from ground level in the mock-up; the owner found it too dense to see Farseer through and saw its fog vanish as the seam moved | Human-observed; measured offline |
| 0.4.125 strip, see-through bank, dissolve | His session compiled all three fog programs and applied the one-time density reset; no fog failure; clean exit after 30 minutes. "Everything looked good" | Production-observed; human verdict general |
| Offline mock-up of 0.4.125, his old shape dials | Seam at most 1% worst from five viewpoints, 1.8% average and 6.0% worst straight down; terrain beyond the fog 48% from ground level, 67% along the seam, 80% from the Farseer side (0.4.124: 1.7%, 9.7%, 38%). On a 10-block ramp, 1% worst except 5.9% straight down, against up to 91% with the strip on the sampled height | Measured offline (`scripts/fog-mockup`), not in game |
| Exploring hitches on 0.4.125 | Hitches with the minimum FPS dropping low periodically while exploring new terrain; cause unknown | Human-observed; not measured |
| Final checks | 25,443 assertions pass; Release mod build has zero warnings/errors | Harness-/build-tested at 0.4.125 and after the defaults change |
| 0.4.125 artifact | 708,897 bytes, 45 root-relative entries, one DLL, all four fog shaders present and matching source, no PDB/wrapper, matching installed copy; SHA-256 `03BC8AE3A662549B9A7A0A7F207DCCBD6FFF0A17B040B4F5D75C889392E8B1C4` | Artifact-verified |
| Farseer's exploring cost | 2 lattice probes and 2 previews in eight minutes, standing aside on about 73% of its ticks, about 0.3 tiles/s, its 4,096-block disc already exhausted with 1,086 stored tiles. The savegame sweep was loading 7-14 columns/s in the same window; 0.4.111 now gates new sweep loads on player terrain activity | Original production log plus controlled Session 102 follow-up |
| Rapid handoff/excavation, weather look, controlled GPU/off A/B, cold/full-disc read-back, dedicated players and mixed versions | Not completed | — |

**The core world-generation/LOD-coverage plan is complete.**
- P1–P5 and P7 landed in 0.4.66–0.4.76.
- P0 proved the engine's multi-thread pipeline was really active, but rejected it for negligible
  speedup and scheduling-dependent terrain. P6 is therefore closed without exposing thread
  controls.
- P8's documentation is Session 91. The remaining runtime matrix is explicit verification debt, not
  a gate for the silhouette plan.

`/dlworldgen` is the deliberate, confirmed exception which writes real terrain to the savegame.
- **Tiles.** It works in persistence-friendly 16×16-chunk tiles. The default circle begins at the
  player's tile, moves through clockwise circular radial bands, and visits nearest columns first.
- **Gates.** Engine-queue, capture, durability, load and disk gates bound the job.
- **Resume.** A durable bitmap supports pause, resume, stop and an offered manual restart resume.
- **Settings.** The Generate page shares the Settings editor. If normal integrated Settings has
  paused the server, it hands off to standalone `.dlconfig` live controls.
- **Fixes in 0.4.74–0.4.76:** the L0 2×2-chunk progress map, transient-cache skip provenance,
  force-loaded release, action/status races, and boundaries waiting on unrelated global dirtiness.

| Generate evidence | Result | Level |
|---|---|---|
| Core owner test | After earlier start and pause/resume failures were fixed, the owner reported “Success” following stop/reopen/fresh-start recovery | Human-tested; full completion/restart matrix still open |
| Full stack, radius 30 | One-thread controls: 448.45 s / 444.81 s; six threads: 437.73 s, 8.50 columns/s versus 8.30–8.37 | Controlled runtime benchmark |
| Minimal stack, radius 15 | One-thread controls: 99.38 s / 99.25 s; six threads: 99.87 s; two threads: 111.46 s | Controlled runtime benchmark |
| Thread activation | Six-thread runs named `worldgen1`–`worldgen5`; two-thread run named `worldgen1`; files held the requested `MaxWorldgenThreads`; no `--reducedthreads` | Config-, launch- and runtime-verified |
| Terrain identity | Full-stack six-thread: 4,050 rows differ where controls agree (3,215 block payloads); minimal six-thread: 1,055/892; minimal two-thread: 408/288 | Offline semantic save comparison; P0 failed |

**P1-P3 remain complete, and distant terrain fills in.**
- **0.4.66** fixed GPU depth-copy validation under render scaling.
- **0.4.67** made server cache saving oldest-first (Session 89).
- **0.4.68** makes the client take the server half's fuller rows for sections it already holds.
  - The sibling cache is scanned by rowid at every level.
  - A first sighting and every parent fill only the columns the client lacks.
  - A level-0 row the server rewrote after the client saw it wins column by column (the owner's
    choice). It never erases columns only the client holds, or replaces observed snow with a
    generated peek.
  - Merges are recorded in the additive `SiblingMerge` table once durable.
- **0.4.69** paces the savegame sweep to the capture queue; **0.4.111** also yields its startup
  priority loads for five seconds after player join/movement and at the first visible engine
  generation request.
- **0.4.70** retires the `.vhsnowline` comparison, fixing the current snow-line design in place.

| Evidence | Result | Level |
|---|---|---|
| Caches before the fix | 645 of 2,912 client rows behind the server, 1,471,451 columns lacking (L4 95/100, L5 34/36, L6 9/9) | Measured offline (`siblingfield`) |
| 0.4.68 in play | "The vast majority of terrain is filled in now"; by 23:31, 2,207 sections merged, 1,468,006 columns filled, 10,231 replaced by newer saves | Human-tested; log-measured |
| Remaining thin lines | 2,461 chunk columns at vanilla pass 5 of 6 in one-chunk lines, 80 finished but never captured, none absent (23:35) | Measured offline, read-only against live files |
| Scanner (D4) | Old full read 828 ms CPU; key read 15.6 ms; incremental about 0.1 ms; 0.056% of one thread over 130 s offline, 0.04-0.11% in play | Measured offline; log-measured |
| Sweep drops | 4,043 unloaded-before-capture drops in the first 0.4.68 session; paced in 0.4.69 | Log-measured; harness-tested only |

The accepted 0.4.64 Settings result and all earlier rendering results remain in place.

## Distant structures and chiselled blocks

Ruins drew near-white at distance while looking right up close. Three things combined:
- **No colour of its own.** A chiselled block, a clutter piece or a cluttered bookshelf stores its
  look in its block entity, which only the side holding the loaded chunk can read.
- **Coloured by block type.** The server half has no texture atlas and stores colour 0, and the
  client coloured such sections by block type. That type's only texture is the game's
  missing-texture image (G181).
- **The guard never fired.** The check meant to catch that image compared an alpha-free atlas value
  exactly against an opaque repack (G180).
- **The white stuck.** A section's palette keeps its first colour per block id, so the client's own
  later capture reused the white entry (G182).

- **Stand-ins (settled decision 36).** Where a capture job is created, the mod copies each chiselled
  block's cuboids and materials.
  - The capture worker records the block as the eligible material with the most exposed voxel
    faces, summed per block; ties go to the first material.
  - Eligible means something distant terrain draws as ground: not snow, liquid, markers, flowers or
    a block-entity block.
  - The chisel's own flags still decide the column's snow.
  - Server and client store the same ordinary block, so its colour, tint and band texture come from
    the existing paths.
- **Placeholder fallbacks.** The missing-texture colour is recognised on RGB against both the atlas
  average and the file mean.
  - A block-entity block whose answer is the placeholder takes another of its own textures, or
    neutral grey. A real entity answer is kept.
  - A plain block whose own answer is the placeholder keeps it, because the game draws a removed
    mod's block the same way up close.
  - A block with no colour texture stays grey.
- **Existing caches.** Stored placeholder colours on block-entity blocks are repaired to that
  fallback on load and written back. Their real materials arrive when the ground is captured again.

| Evidence | Result | Level |
|---|---|---|
| Cache, 0.4.61 | 2,078 structure columns of 10+ chiselled, clutter or bookshelf blocks stored near-white against 62 real; the whites are exactly the missing-texture average | Measured offline |
| Engine, 1.22.7 | A chiselled block's type-level colour is its placeholder texture; its contents are cuboids plus material ids | Source-traced (decompiled) |
| Checks | 51 assertions: engine encoding parity, exposed faces, most-visible against majority-by-volume, placeholder forms, load repair, capture over proxy chunks | Harness-tested |
| Owner's first 30 s on 0.4.62 | 4,496 chiselled blocks captured as their material, 28 with no material that can stand in, 0 failed reads; 1,105 stored placeholder colours repaired | Log-measured (client captures only) |
| 0.4.62 in play | "Excellent! Looks fantastic." | Human-tested |

Limits:
- Clutter, bookshelves, ground storage and lamps have no single material, so they take one of their
  own textures' colours or grey.
- Structures cached before 0.4.62 stay grey until recaptured.
- The server half's stand-in counts are not in the client log.
- The cost of copying chisel contents where capture jobs are created is not measured.

## Distant anti-aliasing

The shimmer was sub-pixel aliasing. Past about a thousand blocks, one rendered pixel covers several
blocks but shows only the one under its centre. So a camera movement smaller than a pixel swaps a
white snow top for the dark wall beside it. The fix nudges distant cached terrain by a different
fraction of a pixel every frame. It then blends each pixel with where the same ground was in
earlier frames, so the pixel settles on the average of what it covers.

- **Ownership.** A depth snapshot taken before the first cached draw marks the pixels cached terrain
  drew. Only those, and sky pixels beside them, are nudged, blended and written back. Vanilla
  terrain, creatures and water keep their pixels (settled decision 34).
- **Strength** follows on-screen block size against the reach.
  - There is none where a block is the reach or wider, and full strength where it is half as wide.
  - History reaches its full share over the first half of that fade, and the nudge comes in over
    the second.
- **Resolve:**
  - Catmull-Rom history re-sampling;
  - a safety check against the mean +/- clip standard deviations of the 3x3 neighbourhood, inside
    its range;
  - history only from cached terrain or sky;
  - the still memory only once the whole camera has held still, eased in over 16 frames;
  - fast turns keep 85% of the turning memory.
- **Composite.** It writes back only the pixels the resolve owns, with contrast-adaptive sharpening
  that never reaches the history.
- **Failure.** A shader compile failure or an early GL error stops the feature for the session,
  with one log line, and terrain draws as it did without it. No GLSL validator is installed here,
  so the shaders are only ever compiled in game.

| Setting | Command | Default (owner's tuning) | Range | Before 0.4.61 |
|---|---|---|---|---|
| Reach | `.dltaa reach` | 2.5 px | 1-32 | 2 |
| Nudge | `.dltaa nudge` | 0.5 | 0-1 | 1 |
| Sharpen | `.dltaa sharpen` | 1 | 0-1 | 0.5 |
| Memory while turning | `.dltaa blend` | 0.97 | 0-0.97 | 0.9 |
| Memory when still | `.dltaa still` | 0.99 | 0-0.99 | 0.97 |
| Smear guard | `.dltaa clip` | 2.25 | 0.5-4 | 1.25 |

- **Saved and on sliders.** All the dials are saved and have sliders in the `.dlconfig` Developer
  tab's Anti-aliasing group (Developer options on). `.dltaa reset` restores the defaults.
- **Ranges kept.** The owner kept these ranges on 2026-09-12, although sharpen and both memories
  sit at their tops.
- **Reporting.** `.dltaa` with no argument reports, in chat and the client log: the state, the reach
  in blocks, the dials, the share of frames with the camera fully still, history resets and GPU
  cost.
- **Showing.** `.dltaa show` tints what it touches.

| Evidence | Result | Level |
|---|---|---|
| Capture, 0.4.54 | One block is one pixel at 935 blocks (60 degrees, 1,080 rendered rows); past 512 blocks 79-89% of snow pixels were one row tall | Measured offline |
| FOV 60 to 20 | Shimmer greatly diminished at nearly unchanged depth precision | Human-tested |
| 0.4.57 | Cleaner, but vibrated with a still camera; 17.9-23.1% of anti-aliased pixels failed the per-pixel depth test (G175) | Human-tested; capture-measured |
| 0.4.58 | Steady when still; smeared, even standing still | Human-tested |
| 0.4.59-0.4.60 | No vibrating spots; tuned "to look very good"; both tabs and all sliders work | Human-tested |
| Cost | Resolve and composite p95 100 us, depth snapshot p95 25 us, over about 464,000 frames at 1920x1080 rendered on an RX 9070 XT | Log-measured, owner's session |
| Stillness | 63-67% of resolved frames had the camera fully still | Log-measured, owner's session |
| 0.4.61 | Defaults equal the owner's saved values; the packaged DLL's constants verified by decompiling; the defaults have been in play since 2026-09-12 | Harness- and artifact-verified; in play |

## Automatic LOD thresholds

With **Automatic** on (the default), each level hands over at the same on-screen size (settled
decision 35).
- **Where levels start.** L1 is where a level-0 column reaches the target on screen (1.5 px for
  Quality, 2 for Balanced, 3 for Performance; `.dldetail target` or the Developer slider), and each
  later level doubles it.
- **Level 0** is held past the vanilla view distance, the blend band and one section. Since 0.4.169
  that floor holds L1 alone; before, it started the doubling and moved every level (G294).
- **At the owner's settings** (60 degrees, 1,080 rendered rows, view distance 128, band 128) that
  gives 624 / 1,248 / 2,496 / 4,992 / 9,984 / 19,968 blocks. His own list stays in the file for
  `.dldetail manual`.
- **Re-selection.** It re-selects at most once a second, only when the render height, FOV, floor or
  target changes, and logs what it applies.
- **Evidence.** In use since 0.4.57 without complaint; not evaluated at other FOVs, render scales or
  view distances.

## Settings integration and editor

In an active world, the vanilla Settings header has a dedicated **Landscapes** tab (0.4.145; it
read "Horizons" until then).
- **The seam.** Vintage Story 1.22 exposes no public page registry. One guarded adapter therefore
  extends the private `GuiCompositeSettings.ComposerHeader` seam and the established Settings leave
  paths.
- **Guarding.** It validates every reflected member before patching. If the seam moves, vanilla
  Settings remains usable and the log directs the player to `.dlconfig`.
- **One editor.** Both entries compose one stateful editor (settled decision 37), so behaviour
  cannot drift between two implementations.

- **The pages (Session 117, settled decision 64).** **General**: the title "LOD Thresholds (Drag to
  adjust)" (the old help line is its hover) beside **Automatic (Recommended)**, a line on why Automatic
  is recommended, the distance map, a rule, then **Visual features** with the preset drop-down and two
  columns of switches with cost words: Farseer and its Seam fog first, All-Cores Garbage Collection
  (0.4.134, decision 54; applies from the next start, its hover says what this session runs), then the
  seven features. The red no-sampler note sits under them when it applies. **Load terrain while
  paused** and **Developer options** sit in the action row between Defaults and Cancel. **Generate**
  holds permanent world-generation controls; paused in Settings it offers only **Open Live Controls +
  Unpause**. **Developer** (while Developer options is on) holds every tuning dial in Anti-aliasing,
  Farseer look and Seam fog sub-tabs.
  - The window is 640 units tall (718 inside vanilla Settings). `.dlconfig <tab>` opens a tab; the old
    names `farseer` and `performance` open General, `aa` opens Developer.
  - Descriptions appear on hover. Labels too long for their box shrink to fit (G292).
  - Defaults on General restores the Quality preset, Automatic and the default LOD distances, and
    leaves all-cores and Developer options alone; on Developer it resets the sub-tab on show. Save
    keeps mod changes; Cancel or closing restores live anti-aliasing, Farseer and fog previews.
- **Distance map.** A logarithmic map begins at 32 blocks.
  - Vanilla's range is neutral grey. The coloured and labelled L0-L6 spans begin at its edge, and
    each L1-L6 marker frame matches the region it introduces.
  - Cached draw distance and Farseer reach are handles; the Farseer band runs between them, levels
    beyond cached draw distance dim, and the Farseer parts hide when the feature is off. L1-L6 put
    their numeric distance on a second line and use the vanilla tab typography.
  - This picture is explanatory, and does not remove the renderer's internal seam overlap.
- **Vanilla render distance.** The white Vanilla marker is a second control for
  `ClientSettings.ViewDistance`, not mod configuration.
  - It uses the game's exact 32-1,536 range, 32-block increments, mouse-up commit and
    Graphics-Custom side effect, then refreshes automatic thresholds immediately.
  - Mod Cancel deliberately does not undo it.
- **Paused loading.** Render stages continue when ordinary single-player game ticks stop.
  - When the saved default-on switch is enabled, the renderer invokes the same bounded owner-thread
    LOD work at 50 ms cadence. It neither unpauses nor advances simulation.
  - Source and harness verification are complete; a direct runtime progress observation remains
    open.
- **Presets (decision 63).** A preset sets the seven switches, the draw distance, Farseer and its
  reach, the seam fog and the automatic target, and turns Automatic on (see Current result). Quality is
  the default. Since 0.5.2-dev.32 (decision 79) presets also set level 0's own size (`Level0Pixels`, Quality 1 px)
  and Far Biome Colors is on from Balanced up. Changing any of them reads
  as Custom. A first-run prompt (`PresetPromptShown`) asks every player once, before the LOD-mod
  notice.

The owner's first 0.4.63 screenshots exposed the remaining tab, colour and Vanilla/L0 separation
defects. He reviewed the corrected 0.4.64 window and said, "This looked good." Session 97 then
iterated the Farseer scale from screenshots; the final 0.4.91 typography/reach result still needs a
focused acceptance look.

## Tree and glacier corrections: accepted

- **0.4.54** gave a block's top, X walls and Z walls their own atlas rows, so standing logs show
  bark on their sides.
- **0.4.55** makes wall lookup skip the already-selected top texture, so Redwood quarter-trunks show
  bark too. A lying-log control preserves a real wall-facing cut end.
- **0.4.55 also** limits liquid classification to Water and Lava. Every `EnumBlockMaterial.Ice`
  block, including the opaque packed glacier ice of mountain summits, had been drawn as water. It
  was also written to the liquid depth that drives underwater murk, painting a dark rim round
  glacier summits (G173).

The owner confirmed all three on 2026-09-12:
- Redwood bark on all four sides, with a cut-end top;
- no dark rim on the captured snowy peak with murk on;
- frozen lake and glacier ice reading right as solid terrain.

## Handoff flash result retained

The one-frame flash of open sky at the edge of vanilla's draw range came from deciding range
ownership at Before/0.994, before the player's physics step at Before/1.0 (G170). The lag dates
from 0.4.13.
- **The fix.** 0.4.53's loss-only late range check at Before/1.001 fixed it, and the owner
  confirmed.
- **Comparing.** `.dllaterange off` restores the old timing for comparison.
- **Records.** [Session 84](dev/sessions/SESSION_84.md) holds the evidence, and settled decision 33
  owns the rule.
- **Not supported.** The owner's earlier build bisection to 0.4.40 is not supported by the code, and
  why 0.4.39 was judged clean is not established (G172).

## Winter data and update paths

| Component | Current behavior | Evidence / limit |
|---|---|---|
| Spatial fallback | The 128×128 climate field carries raw climate and a quantized snow threshold at 64-block spacing; one existing GPU texture sample serves tint and snow | Source and executable checks; owner confirmed global repaint regression no longer describes the result |
| Actual snow | Loaded columns authoritatively record observed/bare-or-covered state; generated peeks stay unknown | Source/check coverage and owner comparisons after travelling; full block/mod survey remains open |
| Coarse LOD | Parent snow requires all contributing captured children observed, then uses areal majority with snow on ties | Deterministic mip checks; mixed real-world boundary matrix remains open |
| Geometry | Snow layers are retained for compatibility but emit no geometry; existing top faces carry the snow material marker | Mesher/packed checks and owner direction |
| Frost | Frostable grass/foliage use local climate, altitude, season temperature and engine value noise, composed over seasonal tint | Shader/static checks and positive owner appearance report |
| Loaded updates | Vanilla `ChunkDirty` queues exact recapture | Source/check evidence; movement-driven updates mostly matched vanilla |
| Dormant updates | Every 30 seconds, vanilla regional snow snapshots may start a finite accumulation/melt campaign; one dormant region is woken as a canary per poll | Built and bounded; a complete real-time accumulation and melt were not clearly observed |
| Manual update | `/dlrefresh [radius]`, default 32 chunks/max 128, recaptures only proven-existing safe columns; `status` and `stop` are available | Source/check evidence; human command matrix remains open |
| Live delivery | Durable changed L0 rows reach clients: integrated play through the sibling cache's rowids; dedicated play through versioned spans since 0.4.126, at join for changes made while away and every 30 s while online (older clients still read them as refresh manifests). A held section merges them column by column, the newer copy winning, never erasing client-only columns (0.4.68); clients rebuild parents | Source/check evidence; integrated merge human-tested in 0.4.68; dedicated delivery sandbox-integration-tested in Session 109; no second-player run |

Snow accumulation and melt are rare transitions, so the scheduler does no column work between
relevant weather changes.
- During a finite campaign, `RefreshColumnsPerSecond` defaults to 1 and clamps to 0–16; 0 disables
  automatic refresh.
- Work stays inside the sweep's generated-column map and shares a 1 ms owning-thread issue budget.

## Storage, wire, and replacement semantics

**Section blob format 4** has two optional append-only 512-byte maps before compression: observed
snow provenance and covered state.
- Old readers ignore the tail.
- Current readers treat a missing tail as unknown and reject partial tails.
- They downgrade provenance-only 0.4.43 rows to unknown, rather than falsely asserting bare terrain.
- Derived snow palette flags use bits 32 and 64 and are reclassified from live blocks.

No cache purge or schema-meaning change is required.

**Protocol 1** has grown only by append-compatible additions:
- optional `AssistServerSettings` field 16, for the refresh rate;
- `AssistKeyManifest` field 4, which distinguishes newer durable contents from a newly discovered
  key;
- in 0.4.74–0.4.75: `AssistWelcome.Features` field 7 and `CanControlWorldGeneration` field 8,
  server-settings fields 17–23, the `AssistWorldGenRequest`/`AssistWorldGenStatus` message types,
  and status `Action` field 28;
- in 0.4.77: four silhouette message types, initially used as a direct-push prototype;
- in 0.4.85: `AssistServerSettings` field 24 reports accelerator use;
- in 0.4.86: settings fields 25-26 report the dedicated reach and preview rate; append-only
  transport-generation and world-session fields activate the registered manifest/request path
  between current peers while retaining direct push for an older peer;
- in 0.4.126: section sync. `AssistHello` fields 3-5 carry the client's recorded generation and
  version, `AssistWelcome` field 9 the cache generation, `AssistKeyManifest` fields 5-7 a versioned
  span's bounds and per-key versions, and `AssistSection` field 4 the served row's version. The
  refresh flag stays set on spans for older clients.

Older protobuf peers ignore the new fields. Feature bits reserve 0 for Generate, 1 for frontier and
2 for silhouettes.

**Refreshed rows.** Since 0.4.68 a refreshed row is merged into the client's copy column by column
instead of replacing it. It wins only while the client's content revision is unchanged since the row
was handed to the decoder; otherwise it only fills. Only L0 is transferred, and parents rebuild
locally. The compatibility numbers remain `1 / 4 / 6`, and `dev/WIRE_HISTORY.md` records the
append-compatible extensions.

**Chiselled positions.** Since 0.4.62 a chiselled position stores its stand-in's block code, for
example planks where the world holds a chisel. Every reader already resolves an ordinary block code,
so neither the blob format nor the schema meaning moved; `dev/WIRE_HISTORY.md` carries the note.

**Additive storage since then:**
- Sessions 84-89 changed nothing on the wire or in the blob format; Sessions 86 and 88 added client
  configuration keys only.
- Session 90 added the client table `SiblingMerge`, which records which server-cache rows a stored
  copy already contains. It is additive.
- Session 91's worldgen state is a separate mod-data plan, not a section-schema meaning.
- Session 93 added the silhouette tile store, a separate server file with its own schema `1`.
  - It is created on a world's first silhouette request.
  - A save merges into the stored row.
  - It shares nothing with the section cache.
- Session 94 changed no stored or transmitted meaning. Features bit 2 now marks a server that
  offers silhouettes, not every server holding a builder (`dev/WIRE_HISTORY.md`).
- Sessions 95-98 changed no section blob or section database meaning. Silhouette transport
  generation 1 is append-compatible protocol 1; the tile payload and tile-store schema remain 1.
- Session 109 added section versions without a schema-meaning bump:
  - Server caches gain `Section.Version` in place, the covering index `SectionVersions`, the
    `SectionLegacyWrite` trigger and `Meta` keys for the generation and version.
  - Client caches gain the `AssistOwed` table and `Meta` keys for the caught-up generation and
    version.
  - A format purge clears both halves' records.

The numbers stay `1 / 4 / 6`.

## Diagnostics

Session-only unless stated; client commands write their findings to the client log, server commands
to the server log.

- `.dltaa` reports distant anti-aliasing (above); `.dltaa show` tints what it touches.
- `.dlhitch` (on by default) writes a report a minute to the client log (Current result above); it
  logs the collector in force when it starts. `/dlchunkrest on|off` (controlserver) switches the
  chunk thread rest for the session and logs who did; each server logs the rest's session totals on
  shutdown.
- Each client start logs "All-cores garbage collection: ..." with the setting, whether this session
  runs it, and the state of the game's start-up file.
- `.dlstandin on|off` (0.4.135, on by default, not saved) switches quarter-limited stand-ins and the
  fast hand-over of fresh chunks together and logs the change; with no argument it reports the
  state. **Temporary, until the fix is confirmed:** each minute with anything to report, a
  `stand-in check` line gives the stand-ins that covered ground the game draws (by level, longest,
  nearest, why the finer piece was missing) and the fresh-chunk hand-over wait (half, 95%, slowest,
  and any over 30 s); a stand-in over the game's ground lasting 0.5 s or more gets a `stand-in:` line
  with its position, at most 20 a minute. Both are written in the background and measure the old
  delay with the switch off too. `.dlcoarse` names the quarters each stand-in covers.
- `scripts/vs-collector-test.cmd` starts the game normally, with a 128 MB gen0 budget, or with the
  Server GC, changing nothing in the install. `scripts/worldgen-thread-gate.ps1 -ChunkThreadRest
  On|Off|Absent` compares the rest headless.
- The 30-second report's `chiselled blocks:` line (0.4.62) counts:
  - chiselled blocks captured as their material;
  - those with no material that can stand in;
  - failed reads;
  - stored placeholder colours repaired on load.
- `.dldiag on|off` (0.4.56) shows or hides the diagnostics side panel for the session; it is off by
  default. The panel lists every `.dltaa` dial, saved and live.
- `.dlsky on|off` counts sky below the horizon after all opaque terrain is drawn, and logs each flash
  with the captured mask. `.dlsky verify on|off` reads the mask texture back after every upload.
- `.dllaterange on|off` switches the 0.4.53 fix; on by default.
- `.dlgap on|off` and `.dlgap release on|off` log, and optionally release, cells the mask gives to
  vanilla while vanilla is not drawing them. The scan still runs before the physics step.
- `.dlwater capture` stores a frame's colour and depth stages with the projection. Session 86
  measured the shimmer from one.
- `.dlsilhouette on|off|log|stats` switches silhouettes for the session. It reports tiles, cells
  by source, offered/in-flight/refused transport, pending and resident meshes, per-resolution draws
  and the shader. It does not rewrite the saved Settings choice.
- `/dlsilhouetteserver [status]` (controlserver) reports the builder, heights, previews, the store
  and any stop, plus accelerator and delivery counters.
- `/dlsilhouetteserver compare [radiusChunks]` compares every cell the server holds in a square
  around the caller (the world centre from the console), and writes a map for the side-by-side.
- `/dlsilhouetteserver presample [radiusChunks]` asks the accelerators about that square before it
  is generated.
- Each of those two logs "Accelerator comparison finished." or "Accelerator presample finished."
  after its last report (0.4.84).
- `VINTAGEHORIZONS_SILHOUETTE_MEASURE=1` (developer-only, dedicated servers) keeps silhouette
  heights so the comparison can run there, offering players nothing. The status line then starts
  "measuring heights only".
- `scripts/silhouette-compare.ps1` runs presample and compare in two isolated dedicated server
  sessions with the owner's enabled mods. `scripts/silhouette-compare-render.py` then draws the
  side-by-side. `-PlanOnly` lists the mods and launches nothing.
- The builder logs a status line every 30 s while a player asks for silhouettes.
- `ModConfig/dodenslandscapes-server.json` owns `EnableSilhouettes`,
  `SilhouetteUseAccelerators`, `SilhouetteReachBlocks` and `SilhouettePreviewsPerSecond`. On a
  dedicated server only explicit `EnableSilhouettes = true` offers the feature.

## Performance and artifact evidence

**Checks and builds.** At 0.4.135 the fast tier ran **26,156 assertions with 14 failures, all
environmental**: `GameCollectorChecks` drives the editor against a copy of the installed game's
start-up file and asserts that it asks for the default collector, and the owner's file has the
all-cores collector switched on (TODO). Every new and affected suite passed, including
`StandInChecks`, the watch list in `VanillaReadinessChecks` (zero steady-state allocation included),
quarter selection in `PackedClusterChecks` and the placeholder shortcut in `ResidencyChecks`. At
0.4.134, before his switch, the tier passed 25,967 assertions with zero failures. The Release mod
build completed with zero warnings and zero errors.

**Chunk thread rest, headless (Session 111).** One run each, vanilla plus this mod, 961 columns:
patch absent 101.2 s, 1.25 server cores; installed but off 80.9 s, 1.30 cores, 75,734-168,385 idle
passes/s, 713-816 MB/s on the chunk thread; on 100.7 s, 0.57 cores, 15-18 idle passes/s, 9-35 MB/s.
The installed-off run's speed is unexplained.

Measured costs, and what is not measured:
- **Sibling-cache scanner.** Its cost is in the current-result table. Merging into held sections
  runs under the existing install budget and is not separately measured.
- **Distant anti-aliasing.** Its measured cost is in its table above.
- **Automatic thresholds** cost nothing per frame unless their inputs change.
- **Pause-time loading** runs the already-bounded owner-thread work at 50 ms cadence, but has no
  paired frame-time capture.
- **Chisel stand-ins** add a copy of each chiselled block's contents where a capture job is created,
  plus arithmetic on the capture worker. Neither is measured.
- **The late range check (0.4.53)** sweeps only on frames where the physics step changed the
  player's block.
- **Snow** adds 1,024 uncompressed bits-array bytes per resident section before compression. No
  paired large-world capture yet isolates winter campaign cost.
- **Savegame sweep.** At the default/current 128-chunk radius it repeats on every enabled world
  start: 70,225 existence probes, then a 66,049-position candidate scan at up to 16 safe priority
  loads/s. Its 50 ms cadence, 1 ms cooperative issue budget and 32-column capture brake bound
  submissions and protect capture correctness. The controlled load-phase A/B measured no average
  FPS difference but a 19.9% worse 1% low, 24.8% worse frame-time tail and 16.4% higher RSS with the
  original sweep. Version 0.4.111 pauses new loads for five seconds after any player joins or
  crosses a chunk boundary and at the first visible engine generation request, while preserving the
  capped no-catch-up allowance. Its 109.0 FPS / 9.17 ms tail result matched the sweep-off control's
  110.3 / 9.07 within run variation. The route was mostly saved terrain but added 178 map columns
  at its endpoint; a sustained virgin-frontier comparison remains open. See
  [the formal analysis §18](dev/plans/ANALYSIS_SAVEGAME_SWEEP_SCHEDULING.md).
- **Farseer:**
  - GPU cost and the off-state A/B are not measured.
  - Captured heights cost one 2 KB copy per column the server loads.
  - Accelerator calls, network decode, fill and three-resolution mesh builds run off the main
    thread. Decode and mesh work are capped at two jobs each; owner-thread publication snapshots at
    most one mesh job per pump.
  - A tile stores 672 base triangles across 16/8/4 meshes and draws one. The edge apron changes
    those existing vertices and adds no separate visible band.
  - Every installed LOD mesh carries a 32-block ground mask built during its existing worker mesh
    pass. It ranges from 2×2 cells at L0 to at most 128×128 cells / 2 KiB at L6. One visible
    Farseer tile performs about 89 bounded resident-map lookups plus bit tests; it does not scan
    geometry, add a render pass or read back the GPU. Live cost is unmeasured.
  - Slope contrast reconstructs the geometric normal with shader derivatives and adds one gentle
    depth term. It adds no terrain geometry; live shader/GPU cost is unmeasured.
  - Seam fog is two post-OIT full-screen triangles: a half-resolution march of at most 192 steps
    per pixel, then a full-resolution depth-aware upsample. Outline changes snapshot the paths on
    the owner thread; one worker builds the distance field, converts it to half floats and builds
    the residual; only the newest revision uploads, the residual as a second texture of the same
    size. While a residual fades, the march evaluates the old field's shape again wherever it still
    has weight. The field covers the whole reach, eight blocks per texel at a
    4,096-block reach (about 1,200 texels square, about 11 MB per upload), with a 2,048x2,048 cap.
    Off-screen tile coverage refreshes 8 tiles per frame.
  - Measured: 0.4.123 cost 400 against 550 FPS in one scene at 1440p (about 0.68 ms per frame), by
    the owner's `.dlfog` switch. 0.4.124-0.4.125 are unmeasured. On 0.4.125 the owner reported
    hitches with low minimum FPS while exploring new terrain; whether the fog's rebuilds and
    residual, Farseer, the savegame sweep or something else causes them is unknown. The owner
    judges fog cost with `.dlfog`, not a timing harness.
  - Render upload is bounded to four tiles, 2 MiB and 2 ms per frame; live GPU time is unmeasured.
  - An accelerator height took 0.01–0.02 ms in freshly generated land (Session 94). On land nobody
    had generated it took under 0.01 ms, and under 1 ms for a new region's first sample (Session 95).
    Sampling beside real generation is not measured.

**The 0.4.127 artifact.** The verified `dist/vintagehorizons_0.4.127.zip` is 725,515 bytes, 45
entries, SHA-256 `B3B4A01AE824A563B6393E597A373E91A4944D9D7A7203D3465253DC21AE8CAF`. Its DLL matches
Release and contains the merge-frees-the-slot fix. It has no PDB or wrapper directory, reports
0.4.127, and was copy-installed as an identical file. 0.4.126's artifact is 725,445 bytes, SHA-256
`3484247FC240B01C4675CA01CB5C1893B82309A347A2448F631A6BD6B922831D`.

**The 0.4.125 artifact.** The verified `dist/vintagehorizons_0.4.125.zip` is 708,897 bytes and has
SHA-256 `03BC8AE3A662549B9A7A0A7F207DCCBD6FFF0A17B040B4F5D75C889392E8B1C4`. Its 45 root-relative file
entries are readable, its DLL matches Release and carries the new dial strings, `modinfo.json`
reports 0.4.125, all four fog shaders are present and match source, it contains no PDB or wrapper
directory, and it was copy-installed as an identical file. 0.4.124's artifact is 701,843 bytes,
SHA-256 `8A15E534A49CDA2DCAD07C1A628B4EBA97C2A8823B206E2A165348A505862C7C`. Every older test build
remains in the Mods folder as a rollback artifact.

**Checkpoints.** Every incremented private test build receives an exact Git checkpoint after
verification and installation. This does not authorize a push, tag, publication or public release.

**Launches.**
- Sessions 94 and 95 launched headless, isolated dedicated test servers under the owner's standing
  permission for needed tests: two runs in Session 94, and one two-session run in Session 95.
- Session 96 launched no server or game client; the owner was unavailable to test and no other
  players were available.
- Session 97 launched no server or game client. The owner ran the private builds and supplied the
  visual/performance observations recorded above.
- Session 98 launched no server or game client. The owner supplied the handoff and contrast
  observations; 0.4.101 remains unrun.
- Session 99 launched no server or game client. The owner ran the fog builds and supplied the
  screenshots, logs and visual verdicts recorded above; 0.4.108 remains unrun.
- Session 100 launched no server or game client. The owner supplied both screenshots and the server
  log that cleared Farseer; 0.4.109 and 0.4.110 remain unrun. The fog's before/after outline was
  rasterized offline from the real mesh instead.
- Session 101 launched no game. It formalized the scheduling analysis and built the seeded A/B
  harness.
- Session 102 launched the integrated client repeatedly after the owner's explicit authorization,
  always through the isolated benchmark harness and a restored frozen profile. It measured probe,
  load, engine-gate and player-aware conditions, then closed all test processes.
- Session 106 launched no game. The owner ran 0.4.120 and 0.4.121 and supplied the three screenshots
  and visual verdicts.
- Session 107 launched no game. The owner ran 0.4.122, 0.4.123 and 0.4.124 and supplied the
  screenshots, the FPS comparison and the verdicts; his 0.4.124 client log was read offline.
- Session 108 launched no game. The owner ran 0.4.125 and supplied the verdict and the exploring-hitch
  report; his client log and saved config were read offline.
- Session 109 launched a dedicated sandbox server and client four times, through
  `scripts/bench-windows.ps1` and a sandbox profile seeded from the default benchmark world. The
  owner asked for the tests to be run for him. His game was confirmed closed first, and no test
  process was left running.
- Session 91's controlled servers ran only after the owner's approval.

**Documentation.** Validation passed **10,919 checks** with no failures at the Session 109 doc pass.
It covers:
- current version and changelog coverage;
- source count;
- compatibility numbers;
- links;
- session routing;
- shader ASCII;
- active-plan routing.

## Established product state retained

- **Accepted baseline.** Version 0.4.64 (owner, 2026-09-12). Its water keeps the settled seam and
  narrowly scoped loading guard accepted in 0.4.39.
- **Server independence.** The client remains useful on an unmodified server. Server capture, safe
  sweeping, optional generation, dormant snow refresh and live assist remain additive.
- **Renderer paths.** Packed clustered terrain is still the required visible opaque path, and
  dedicated OIT water remains required. Automatic plausible renderer fallback remains disabled.
- **Distant anti-aliasing** never changes a vanilla pixel, and never keys anything to a fixed
  distance.
- **Recorded as shown.** A block is recorded as what it shows: a chiselled block as its most visible
  material (settled decision 36).
- **One Settings editor.** Settings has one editor with two entry points. The mirrored vanilla
  distance remains vanilla-owned, and pause loading reuses bounded owner-thread work (settled
  decision 37).
- **Ownership.** The handoff fix changes when ownership's range half is decided, not what ownership
  means, and 0.4.135's watch list changes only when an announced chunk is probed. Water development
  still may not redefine shared terrain ownership, and letting air above owned ground own its cell
  is held (owner, 2026-09-29).
- **Stand-ins.** A parent covers until its children are ready, so a transition can be coarse but never
  a hole; since 0.4.135 it covers only the quarters that are waiting (settled decision 6).
- **Held sections merge.** A held section is merged, never replaced. First sightings and parents
  fill only; a level-0 row the server rewrote after the client saw it wins column by column (owner,
  2026-09-12; G188).
- **Section sync.** A client on a dedicated server is owed exactly what its server's cache changed
  since it last caught up, settled only by a durable, new-enough merge. A client with no record
  re-checks everything it holds, newest winning (owner, 2026-09-22; settled decision 52).
- **Writing real terrain.** Real saved terrain is generated only by an explicit, privileged,
  confirmed `/dlworldgen` job. Sweep, `/dlgen`, automatic frontier work and silhouette previews keep
  the generates-nothing promise (settled decision 38).
- **Yielding.** Automatic producers never monopolize generation authority; the frontier and the
  silhouette builder yield to explicit `/dlworldgen` and `/dlgen` work (settled decision 39).
  Startup-sweep priority loads also yield for five seconds after any player joins or crosses a
  chunk boundary, and at the first visible engine generation request, without accumulating a
  catch-up burst (0.4.111; runtime-measured, not yet owner-human-tested).
- **Farseer ownership.** Farseer is fallback scenery and may never show over ready vanilla or LOD
  terrain, including below excavated vanilla ground. It remains until live replacement coverage is
  proven. The proof comes from stable vanilla readiness and exact all-level installed-mesh
  coverage, never cached data alone, the current frustum or camera yaw (settled decisions 42 and
  45–46).
- **Farseer seam fog.** The veil is a continuous field-driven medium derived from the exact directed
  ownership boundary; it never changes ownership. The outline comes from every in-reach tile and
  local smoothing, never from the view. One signed-distance/height field drives a half-resolution
  depth-aware raymarch and a depth-aware upsample. A shallow strip resting on the landing surface
  hides the seam; the bank above is quoted along a level crossing so it stays see-through; fog left
  by a moved seam dissolves through a worker-built residual while new fog appears at once. It draws
  after OIT as an RGB-only overlay with read-only primary depth, so a fog correction cannot rewrite
  water or terrain ownership (settled decisions 47–51).
- **Thread count.** Multi-thread generation is not a player option. The engine setting was active in
  P0, but failed both the material-speedup and terrain-identity gates (G198).

## Next work

Begin with [Session 128](dev/sessions/SESSION_128.md) and the weather acceptance section of [TODO](dev/TODO.md).
The latest private build is 0.5.3-dev.101 ([Session 140](dev/sessions/SESSION_140.md)), awaiting the owner's look at the reworked General page. Planned, on the owner's order: the opaque terrain Wave 2 ([plan](dev/plans/PLAN_OPAQUE_TERRAIN_OPTIMIZATION.md)) and Distant Lights on every face ([plan](dev/plans/PLAN_DISTANT_LIGHT_EVERY_FACE.md)). Visual acceptance on a natural storm route and paired `.dlframe` measurements
are the next weather checks. Distance haze and the earlier non-weather verification debt remain listed in TODO.

1. **Publishing, on the owner's calls:** 0.5.2 is the latest release, tagged `v0.5.2` and pushed to the public
   `DodenGruva/Landscapes` on 2026-11-03; the owner uploads the zip and the changelog's [0.5.2] entry to ModDB
   (`mods.vintagestory.at/show/mod/75034`) and pastes the updated cards. Still not run: the game-launching check tiers (ask
   before launching). The old `DodenGruva/Horizons` fork is his to delete.
2. **Ask the owner what comes next.** The stutter is solved for him; what it left:
   - **The bug report** to the game's developers is drafted; the owner sends it.
   - **The Server GC's first-minute collections** (56-139 ms while the world loads, G267).
   - **Before recommending it to players:** a longer paired memory look, a smaller machine, Linux and
     macOS; the README now describes the all-cores switch, the ModDB description should at release.
   - **The next slowest frames:** entity ticking and this mod's `vh:prepare`, 2-4 ms spikes.
   - **This mod's remaining garbage:** 55-70 MB/s of large `UInt64[]` from the capture rebuild.
   - **The installed-off headless run was 20% faster**; repeat each mode before claiming speed.
3. **Section sync's remaining evidence:** a dedicated server with a second player changing terrain
   while the first is offline, and a measured large-world re-check. The singleplayer first run is
   done.
4. **Terrain-change acceptance by the owner:** tests 2/3/16 and 5 have sandbox evidence only; 1, 6,
   7, 9, 10 and 14 harness or sandbox evidence at most.
5. **Prove the audit catches a real fault.** Every dispute so far is ordinary change.
6. **Close P3's deferred integration debt** when another player is available: a complete
   singleplayer disc and restart read-back, then dedicated opt-in, reach clamp, fairness,
   disconnect/off cleanup and mixed versions. The P2 `/dlworldgen`-to-tile check also remains.
7. **Finish P4/P5 evidence:** complete camera-yaw, rapid replacement, excavation and weather
   observations beneath the veil; tune Outline detail, Hill softness and apron once the fog is
   accepted; record Farseer off/on and seam fog off/on FPS in one scene.
8. **Finish P5 credit:** refine islands/inlets only if needed, then complete the deliberate
   player-facing Farseer rename plus bundled MIT notice.
9. **P6 is Terrain Ahead,** a separate feature; P7 canopy follows its acceptance.
10. **Worldgen's remaining checks** are not gates: final durable completion, a real restart and
    offered resume, dedicated permissions and read-only status, and a long-run memory and disk pass.
11. **Older TODO debt:** P3's after-comparison; winter convergence, re-judged once the snow
    refresh's backlog has drained; pause loading; Session 84 diagnostic cleanup.

[Session 112](dev/sessions/SESSION_112.md) is the authoritative stand-in and fresh-chunk continuation
point;
[Session 111](dev/sessions/SESSION_111.md) is the authoritative stutter and collector continuation
point;
[Session 110](dev/sessions/SESSION_110.md) retains the hitch recorder and the claim-path fix;
[Session 109](dev/sessions/SESSION_109.md) is the authoritative section-sync continuation point;
[Session 108](dev/sessions/SESSION_108.md) is the authoritative Farseer-fog continuation point;
[Session 107](dev/sessions/SESSION_107.md) retains the natural bank and the terrain-built outline, and
[Session 106](dev/sessions/SESSION_106.md) retains the continuous-medium replacement of the cards;
[Session 105](dev/sessions/SESSION_105.md) retains the terrain-change measurement continuation;
[Session 104](dev/sessions/SESSION_104.md) retains the first phase-A play verdict and the rejected brake;
[Session 103](dev/sessions/SESSION_103.md) retains phase A, the frontier A/B and the snow-refresh bug;
[Session 102](dev/sessions/SESSION_102.md) retains the first sweep A/B and the 0.4.111 gate;
[Session 101](dev/sessions/SESSION_101.md) retains the pre-measurement sweep analysis,
[Session 100](dev/sessions/SESSION_100.md) retains the preceding fog and attribution work, and
[the silhouette handoff](dev/plans/HANDOFF_HORIZON_SILHOUETTES.md) orients a new agent.
- Sessions 98-82 retain ownership/persistence/tuning, the silhouette comparison, P2 and the first
  look, and the Generate,
  delivery, Settings, structure-colour, anti-aliasing, tree/ice, handoff, winter and water history.
- Architecture owns the established invariants, and `dev/WIRE_HISTORY.md` owns compatibility.
- G166-G272 in `dev/GOTCHAS.md` preserve the recent proven traps, including client-store startup,
  buried joins, bounded regeneration, stable all-level ownership, post-water volumetric fog, the
  distinction between pacing priority-load submissions and yielding their downstream engine work,
  the engine generation counter's saved-load blind spot, route-halo generation, and now what a
  whole-row hash really reports, why a claim recorded before the work describes a state nobody
  held, why an arm that starts when a job finishes needs its own voice, why smoothed translucent
  cards still expose their intersections, why organic fog noise cannot own seam opacity, why a seal
  many times denser than its fog paints a wall, why the vertical column is not the shortest path at
  a band's edge, why a frustum-built outline moves with the camera, why a fixed step budget misses
  far fog, that the engine's uniform collector ignores `sampler3D`, why a column-normalized bank is
  a wall from the side, why a thin layer is stepped over or buried on slopes, why replacing a
  field makes its fog vanish, why SQLite reads a column added after a blob from the row unless an
  index leads with the equality, why a fetch slot released only at durability throttles
  catch-up to the save checkpoint, why a shared reader's answers must be collected in every phase,
  why `array[Lookup()] += value` writes past a grown array, why a diagnostic in the render loop needs
  its own safety net, why an allocation tick names a closure without its class, and now why the
  engine's chunk thread spins with one generation thread on 8+ processors, why a tiny virtual getter
  is the wrong thing to patch, why removing throwaway garbage does not change the felt stutter, why
  the approximate allocation count under-reads under the Server GC, why a bigger gen0 budget
  lengthens pauses, why "Optimize RAM" is not a collector setting, why the Server GC's first minute
  is not its steady state, why an A/B's off side must keep its instrumentation, and now why a parent
  standing in for one missing child covered its whole footprint, why the engine announces a chunk
  before tessellating it, why a quadtree placeholder has no stored row, and what a coarse top over
  the game's ground means.

The active performance route remains
[the main-thread performance plan](dev/plans/PLAN_MAIN_THREAD_PERFORMANCE.md). GPU renderer work
is further specified by
[the GPU-driven terrain renderer plan](dev/plans/PLAN_GPU_DRIVEN_TERRAIN_RENDERER.md).
