# Changelog

Player- and operator-visible changes and other significant established session outcomes
accumulate under **Unreleased** once they are established well enough to describe. Do not
wait for a version release to record significant completed work; a release reviews and
finalizes the accumulated section. See [docs/RELEASING.md](docs/RELEASING.md). Newest
first.

## [Unreleased]

- **Seamless vanilla-to-LOD terrain and water handoff (`0.5.5-dev.33`–`dev.34`):** Eliminated the 1-pixel dark land line and bright opaque cyan water line along the vanilla chunk handoff edge. Exposed level-7 cached water/lava surfaces now sit at vanilla's exact `7/8` (`0.875`) block height (keeping shorelines, wet slabs, stacked liquids, and terraced river steps sealed), and all fragment shader screen-space derivatives (`dFdx`/`dFdy`) are hoisted before any ownership `discard;` so AMD OpenGL 2×2 pixel quads never read killed helper lanes along the handoff boundary.
- **Quieter, leaner client and server logs (`0.5.5-dev.35`):** The `.dlhitch` frame-hitch recorder now defaults to **off** (opt-in via `.dlhitch on`), per-send server console/log messages (`sent N keys`, `offered N sections`) are silenced in normal play, Dense Leaves no longer logs `NullReferenceException` texture-read notices for each tree species, startup essays and repeating server/client debug dumps are condensed and rate-limited, recoverable errors/warnings log concise single-line messages instead of raw stack traces, and `.dlinfo` prints a readable 3-line summary by default (`.dlinfo full` for all counters).
- **Vanilla and cached water shore foam & underwater murkiness restored to vanilla depth scale (`0.5.5-dev.32`):** Extending the camera's far clip plane for distant terrain and Farseer silhouettes (`3,000 → 8,704–33,280` blocks) previously shrank `fogandlight.fsh`'s normalized `linearDepth()` values proportionally, stretching vanilla shoreline foam across entire lake basins (`~1.28 → 3.7–14.2+` blocks) and weakening underwater ground murkiness (`8.57 → 24.9–95.1` blocks) on both vanilla and cached water. Both shore foam (including lava foam and the 3-block foreground grass guard) and underwater murkiness are now normalized back to vanilla's `3,000`-block reference far plane across all 8 vanilla underwater shader consumers (including particles, decoupled from unified shadows) and cached terrain/water shaders, with `.dlwater depthscale [on|off]` available for session-only A/B comparison.
- **Distant anti-aliasing overhaul promoted to default (`0.5.5-dev.26`–`dev.31`):** Distant anti-aliasing now uses an adaptive 120 FPS-anchored temporal resolver with bit-exact stochastic half-float rounding (fixing AMD RDNA4 `RGBA16F` history latching), rotation- and parallax-aware clipping with contiguous slope-aware depth disocclusion probes (eliminating moving snow-staircase Moiré during panning, forward travel, and sideways strafing without trailing behind cached occluders), per-axis hysteretic motion jitter (`Nudge = 1.00` wide, narrowing turning axes independently to `0.50`), adaptive sharpening (`0.70` moving easing to `0.35` once still), and turning memory `0.92`. All six Anti-Aliasing tab sliders drive the new path directly, existing pre-`0.5.5` configs upgrade untouched `0.5.4` defaults once while keeping custom values (including custom Reach and explicit zeroes), and `.dltaa compare [current|legacy|clear]` lets players A/B the new default against the frozen `0.5.4` path at any time.
- **Sub-10-second cached terrain loading, smoother streaming, and instant teleport reprioritization (`0.5.5-dev.9`–`dev.25`):** Warm cached joins now reach `1,200` meshes **~10.3× faster** (`80.2 s → 7.8 s`, first mesh in **`1.3 s`** / `+0.5 s` after control, `any 100%` full horizon coverage in **`3.4 s`** / `+2.6 s`, and full settled target detail in **`9.4 s`** / `+8.6 s` after control down from `19.5 s` in `dev.15` on the reference 12,567-section world) with **0 / 0 / 0** game tick hitches (`≥ 25/50/100 ms`), **99%+** settled outer-ring detail (eliminating a pre-existing infinite empty-mesh `L4` rebuild loop that stranded outer terrain coarse), smooth `~250 fps` median frame pacing (`2 ms` settled GC max), and low seam-repair churn (`232–258` repairs, down from `1,919` in `dev.10`). Eliminated three loading-correctness bugs, accelerated cave culling and side meshing with bit-for-bit identical output, eliminated .NET 10 startup Tier-0 JIT lag on the 27 hottest mesher/cave/v5-decode methods, replaced per-run `BinaryReader` reads on legacy `v4` cache blobs with bulk `DeflateStream` reads (**6.3–7.1× faster** live decode), scaled `≥ 16`-thread clients to 8 mesh workers with cooperative cancellation and shared demand budgets, split serialized SQLite blob reads from 2 parallel decode workers, moved ready-load installs onto rendered frames with cached block classification, budgeted cold installs, starving-frame 2 ms / 16-item shared-budget install borrowing, startup skip-debt waivers, and catch-up tick protection, eliminated ~150-frame startup and mid-join seasonal tint-readiness stalls via `LodSeasonalRefreshStepper` and sampled-prefix tint publication, decoupled disk reads and bounded cardinal side pre-loading from mesh worker backlogs, raised upload throughput to 6/frame under existing ceilings, and added immediate teleport cleanup (`≥ 2,048` blocks via uninterpolated `Entity.Pos` and multi-frame jump bursts) preserving rapid A–B–A returns, live repairs, and required background loads.
- **Direct savegame import for existing worlds (`0.5.5-dev.1`–`dev.8`):** Large existing worlds now import explored terrain directly from the savegame file on a read-only background worker instead of queueing every column through Vintage Story's server chunk loader, keeping live gameplay responsive while filling the distant-terrain cache many times faster (default `64` columns/s live, scaling automatically up to `256` columns/s while singleplayer is paused with **Load Terrain while Paused** enabled). Live terrain and edits always take precedence over dormant imports, unfinished worldgen columns are skipped cleanly without stalling progress or triggering worldgen, warm-cache reloads scale with server tick budgets, and zero-copy copy-on-write save snapshots cut server main-thread Large Object Heap GC pauses in half during active import.

## [0.5.5-dev.35] - 2026-12-18

Private test checkpoint `0.5.5-dev.35` (`2bb5ce9`), [Session 165](dev/sessions/SESSION_165.md): removed `dev.33`'s unneeded `.dltaa solidseam` toggle (`lodtaajitter.vsh`, `vhTaaSolid*` uniforms, `SolidJitterThresholds`), defaulted `.dlhitch` to off (`LodHitchRecorder.enabled = false`, `HitchRecorderChecks`), silenced per-send server console/log spam (`sent N keys`, `offered N sections` gated behind `VINTAGEHORIZONS_STATS=1`, join sync moved to `Detail`), condensed `LodSilhouetteBuilder.Describe()` (`~996 → ~180–240` chars, 5-min unchanged-skipping cadence) and server/client startup & join bursts (`join-timeline` summary-only and `Stats after 30s` 1-line summary unless `VINTAGEHORIZONS_STATS=1`, silenced routine `VanillaShadowShaderPatcher` `seeded 6/6` lines, moved `seam-fog field published` to `VerboseDebug`), fixed Dense Leaves `Origin == null` `NullReferenceException` log spam in `TryReadTextureMean` (G520), replaced 11 full-stack-trace `Error`/`Warning` dumps with concise single-line `e.Message`, and condensed `.dlinfo` to a 3-line summary with `.dlinfo full` for complete counters (decision 186). Verified on `1.22.0` and `1.22.7` (`112,914` assertions, `0` failures, `0` Release warnings; real AMD RX 9070 XT GPU compile/link of all 16 terrain/water/silhouette shaders + `vanilla-shadow-check.py` + `taa-check.py --suite parity`).

## [0.5.5-dev.34] - 2026-12-18

Private test checkpoint `0.5.5-dev.34` (`4a7c4ba`), [Session 165](dev/sessions/SESSION_165.md): fixed the visible 1-pixel vanilla-to-LOD land and water seam by hoisting all screen-space derivatives (`dFdx`/`dFdy`) before any ownership `discard;` across all 7 affected fragment shader files (`lodterrainbody.fsh`, `lodwaterfragment.fsh`, `lodsurfacecolor.fsh`, `lodsurfacefinish.fsh`, `lodterrainpackeddepth.fsh`, `lodterrainpackedouterdepth.fsh`, `lodsilhouette.fsh`) and adding permanent static check `StaticAssetChecks.FragmentDerivativesPrecedeDiscard` across all 13 fragment shaders (decision 185, G519, G521; 3-AI designed and reviewed with Claude Opus 5.5 and ChatGPT Astra 6.3, unanimous `[APPROVE]`). Raw `.dlwater capture` (`20261218-061830-141-56c73b26`) had proved an exact 2×2 GPU quad parity split (`60.9%` odd vs `0.0%` even dark ground rows; `98.3%` odd vs `0.0%` even opaque cyan water rows) from post-`discard` helper-lane corruption on AMD OpenGL. Verified on `1.22.0` and `1.22.7` (`112,992` assertions, `0` failures; real GPU compile/link of all 16 shaders). Owner-verified live on RX 9070 XT (*"Brilliant! Seam is gone and invisible!"*, live capture `20261218-071632-942-9a7880a7`: `0/362` opaque water seam pixels, odd and even land rows matched at `0.9955` vs `0.9951`).

## [0.5.5-dev.33] - 2026-12-17

Private test checkpoint `0.5.5-dev.33` (`e647fc4`), [Session 165](dev/sessions/SESSION_165.md): lowered exposed level-7 cached water/lava top surfaces to vanilla's `7/8` (`0.875`) height matching decompiled `ChunkTesselator.waterLevels[7] == 0.875f` while keeping shorelines, wet slabs, stacked liquids, and terraced river steps sealed (`LodBlockPolicy.LoweredWaterTable`, `LodWorker`, `LodMesher`, `LodTerrainRenderer`, `WetSlabChecks` +40 assertions; decision 184; 3-AI designed and reviewed with Claude Opus 5.5 and ChatGPT Astra 6.3, unanimous `[APPROVE]`). Also added a temporary `.dltaa solidseam` toggle later confirmed unnecessary and removed in `0.5.5-dev.35`. Verified on `1.22.0` and `1.22.7` (`112,940` assertions, `0` failures).

## [0.5.5-dev.32] - 2026-12-17

Private test checkpoint `0.5.5-dev.32` (`f3b4612`), [Session 164](dev/sessions/SESSION_164.md): restored vanilla's `3,000`-block far-plane depth scale to both shore foam and underwater murkiness across vanilla and cached shaders (decision 183, G331 reversed, G517–G518). Added decoupled `VanillaShadowShaderPatcher.TryPatchWaterDepthScale` covering all 8 vanilla underwater consumers (`chunkopaque`, `chunktopsoil`, `chunktransparent`, `chunkliquid`, `entityanimated`, `standard`, `particlescube`, `particlesquad`) without injecting shadow samplers into particles or failing unified shadows on missing/duplicate water anchors, with `ConditionalWeakTable<ShaderProgramBase, object>` instance tracking gated on active uniform location `>= 0`; unified exact and fallback normalized `vhUnderwaterMurkiness()` in `lodwatermurk.fsh`; removed redundant `vhLinearDepth`/`vhZNear`/`vhZFar` and normalized `vhShoreGap` directly on `fogandlight.fsh`'s `linearDepth()` in `lodfragmentinputs.fsh`; kept `getSkyMurkiness()`/`vhSkyMurkiness()` untouched; added session-only `.dlwater depthscale [on|off]` A/B (`vhWaterDepthNorm = 1`, displayed in the diagnostics side panel). 3-AI designed and reviewed with Claude Opus 5.5 and ChatGPT Astra 6.3 (unanimous `[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`112,821` assertions, `0` failures, `0` Release warnings; `scripts/vanilla-shadow-check.py` passing `30` patched world+particle shader variants and GPU invariance fixtures across `zFar = 3,000..33,280`, `zNear = 0.025..0.1`). Owner playtest on RX 9070 XT confirmed the foam/murk fix looks good overall while noting that at certain angles the bottom of some water beds can appear bright/shimmer (queued in `dev/TODO.md` under Session 164).

## [0.5.5-dev.31] - 2026-12-17

Private test checkpoint `0.5.5-dev.31` (`671b1f9`), [Session 163](dev/sessions/SESSION_163.md): Milestone M6 of [PLAN_DISTANT_ANTI_ALIASING](dev/plans/PLAN_DISTANT_ANTI_ALIASING.md) — promoted `adaptive-probe-120` @ `0.70` moving / `0.35` still sharpen to the default distant anti-aliasing path while keeping `lodtaaresolve.fsh` (`27935400ee157591`) and `lodtaacomposite.fsh` byte-identical (decision 182, G516). Updated defaults (`Blend = 0.92`, `Sharpen = 0.70`, `Nudge = 1.00`; `Reach = 2.5`, `Still = 0.99`, `Clip = 2.25`), wired all 6 live `.dlconfig` dials directly into the promoted adaptive schedule (`flags = 31`, `120 FPS` anchor) with explicit `NarrowX`/`NarrowY` hysteresis latches fixing `Nudge <= 0.75`, added uninitialized `TaaModel` (`CurrentTaaModel = 2`) with one-time `ResetOutdatedTaaDials` migration preserving customized values and explicit zeroes, trimmed `.dltaa compare` to `[current|legacy|clear]` (`legacy` preserves live `Reach`/`Clip` with frozen `0.5.4` blend/sharpen/nudge/still and `flags = 0`), added `variant = "current-m6"` and `effectiveNudgeX`/`Y` to `.dlframe` `taaDiagnostics`, and updated VTML-safe slider tips. 3-AI reviewed with Claude Opus 5.5 and ChatGPT Astra 6.3 (unanimous `[APPROVE]` in Round 14). Verified on `1.22.0` and `1.22.7` (`111,938` assertions, `0` failures, `0` Release warnings) and offline OpenGL `scripts/taa-check.py --suite parity,legacy,contamination,m4,moire` (`promoted-m6` PASS at `Reach = 2.5 / 19.5 / 32.0`, `0/48` pinned parity diffs). Isolated GPU timing of the final probe path was waived by the owner (performance owner-observed as essentially identical to legacy TAA).

## [0.5.5-dev.27] - [0.5.5-dev.30] - 2026-12-17

Private test checkpoints `0.5.5-dev.27` (`4ceebe8`), `0.5.5-dev.28` (`e6bbe63`), `0.5.5-dev.29` (`8b78e59`), and `0.5.5-dev.30` (`02543d8`), [Session 163](dev/sessions/SESSION_163.md): Milestone M5 moving Moiré and strafing snow-retention overhaul (decision 182, G514–G515). Built hardware-rasterized 3D triangle staircase `--suite moire` in `scripts/taa-check.py`; added rotation-aware clipping (`adaptive-rigid-120`, `dev.27`), projective parallax + 2×2 anti-ringing + per-axis hysteretic motion nudge (`adaptive-motion-120`, `dev.28`), contiguous 1-px slope-aware reciprocal-depth disocclusion probes (`adaptive-probe-120`, `flags = 31`, `dev.29`: strafe snow `-36.7 → -0.3/255`, all 9 thin-pole/wide-ridge cached-occluder trails `<= 0.25/255`, 3.5° grazing vertical flight `-15.3 → -3.5/255`), and a temporary session-only `.dltaa compare sharpen` tuning dial (`dev.30`). Owner-verified live on RX 9070 XT (*"NAILED IT! Stellar job! This is just about 100% perfect."* at `0.70 / 0.35` sharpen).

## [0.5.5-dev.26] - 2026-12-16

Private test checkpoint `0.5.5-dev.26` (`a7bac77`), [Session 162](dev/sessions/SESSION_162.md): Milestones M0–M4 of [PLAN_DISTANT_ANTI_ALIASING](dev/plans/PLAN_DISTANT_ANTI_ALIASING.md) (decision 181, G510–G513). Added offline OpenGL verification harness (`scripts/taa-check.py` with real `D24` depth, `RGBA16F` history, `0/48` `HEAD` bit-parity regression check, and `m4` suite), `.dlframe` timing analyzer (`scripts/taa-frame-report.py`, `14/14` self-tests), and benchmark `@` post-settle triggers + `-StopHold` (`BenchRoute.cs`, `BenchModSystem.cs`, `scripts/bench-windows.ps1`). Added transactional `LodTaaCommitState` (committing history/stillness/phase only after both draw and GL state restore succeed), tight `HitchLodTaaCopy` + `HitchLodTaa` GPU capture spans with `taaDiagnostics` and per-frame `taa` validity metadata, timer-free `FormatDistantAntiAliasingStatus()`, session-only `.dltaa compare [current|trial|adaptive|adaptive-round|adaptive-m4|adaptive-m4-120|clear]` (never saved to disk; cleared on dial edits, world exit, and dispose), CPU-only M2+M3 adaptive schedule (moving `sh=0.50, nu=0.50, bl=0.92` -> 50 ms stop -> 200 ms anchored ramp to `sh=0.25, nu=1.00`), and split `lodtaaresolve.fsh` flags (`0` = bit-exact legacy `HEAD` path, bit `1` = `px/s` + `exp2` time scaling outside spatial ramp, bit `2` = bit-exact GLSL 3.30 `RoundHalfRgb` fixing AMD RDNA4 `RGBA16F` truncation latching). 3-AI designed and reviewed with Claude Opus 5.5 and ChatGPT Astra 6.3 (`[APPROVE]` from both in Round 3). Verified on `1.22.0` and `1.22.7` (`111,840` assertions, `0` failures, `0` Release warnings; offline OpenGL `parity`/`legacy`/`m4` passing on both installs). Isolated 6-leg RX 9070 XT Release benchmark (`22,982/22,982` frames, 6/6 `valid=True`, `60/64` max spans, ~426 FPS): `current` `81.24 / 81.48 µs`, `adaptive` `81.60 µs` (`+0.24 µs`), `adaptive-round` `85.36 µs` (`+4.00 µs`), `adaptive-m4` `85.32 µs`, `adaptive-m4-120` `85.56 µs` (~4% of `+100 µs` budget). Owner-played live on RX 9070 XT: adaptive modes beat `current` and `trial`, 60 FPS `adaptive-m4` ruled out (too slow to settle at ~425 FPS), `adaptive-round` chosen as working base (`adaptive-m4-120` as challenger), and moving camera-rotation Moiré on snow-capped block staircases identified for the next phase.

## [0.5.5-dev.25] - 2026-12-16

Private test checkpoint `0.5.5-dev.25` (`00ec988`), [Session 161](dev/sessions/SESSION_161.md): Checkpoint G of [PLAN_FASTER_CACHED_JOINS](dev/plans/PLAN_FASTER_CACHED_JOINS.md) — clean revert of `dev.24` C1 same-lane look-ahead plus budgeted seasonal refresh and sampled-prefix tint readiness (decision 180, G508–G509). Added monotonic `LodTintRegistry.CompleteRefresh(int sampledUpTo)` (preventing unsampled late-registered tint slots from publishing untinted), cleared `slotReferenceTaken` inside `InvalidateReadiness()`, and replaced `LodTerrainRenderer`'s single `seasonalRefreshSlot` counter with `LodSeasonalRefreshStepper` (split `TintSlot` / `ClimateRow` cursors, atomic `Reset()` on calendar jump and world clear, idle late-slot suffix fast path sampling at the current camera position without re-walking the 128-row climate field or resetting the 30 s cadence, `1.0 ms/frame` blocking startup/unready sampling budget keeping startup tint+climate publish coupled and deferring the final sweep when sampling exhausts the budget, immediate mid-periodic-pass tint publication, and unchanged 1 unit/frame non-blocking periodic refreshes; `TintReadinessChecks`, `90 ok`). 3-AI designed and code-reviewed with Claude Opus 5.5 and ChatGPT Sol 6.2. Verified on `1.22.0` and `1.22.7` (`111,733` assertions, `0` failures, `0` Release warnings). Owner-verified live on RX 9070 XT (12,567 cached sections, 32,768-block reach; *"Visuals looked good. This was an incredibly successful implementation and fantastic optimization."*): `first / 100 / 300 / 600 / 1,200` meshes **`1.3 / 2.8 / 3.8 / 5.2 / 7.8 s`**, `any 100%` **`3.4 s` (`+2.6 s`)**, full target `95% / 100%` **`9.4 s` (`+8.6 s` after control)** (**-10.1 s / -52% vs `dev.15`**), worker utilization **`71.7%`** (`98–100%` continuously from `t = 3.06 s` through settlement), `look-ahead same-lane` blocks `706 → 3` (**-99.6%**), `seasonal` render `p95` `875 → 200 us`, frame pacing `p50 4.0 ms` (~250 fps, over-baseline `p95/p99` `0.98 / 4.5 ms`), game tick hitches **`0/0/0` (max `17.8 ms`)**, render hitches `1/0/0`, settled GC max `2 ms`, `0` errors.

## [0.5.5-dev.24] - 2026-12-16

Private test checkpoint `0.5.5-dev.24` (`b6b3601`), [Session 161](dev/sessions/SESSION_161.md): Checkpoint F diagnostic A/B test — exact-wave same-lane `W+1` look-ahead (`LodRadialDemandPlanner.TryFindRequestableAtWave`, `LookAheadSameLaneAdmitted`, `RadialDemandChecks` `97 ok`). Unanimously `[APPROVE]`d by Claude Opus 5.5 and ChatGPT Sol 6.2; verified on `1.22.0` and `1.22.7` (`111,712` assertions, `0` failures). Live owner A/B proved the `~535 ms` `t = 3.31..3.58 s` `0%`-worker dead zone survived `141` same-lane `W+1` admissions (`10.9 s` full target vs `10.6 s` in `dev.23`, seam repairs `232 → 252`, overrun skips `42 → 72`), pinpointing `RefreshSeasonalState()` as the actual blocker; cleanly reverted in `dev.25`.

## [0.5.5-dev.23] - 2026-12-16

Private test checkpoint `0.5.5-dev.23` (`4d916b4`), [Session 161](dev/sessions/SESSION_161.md): Checkpoint E — starving-frame shared-budget install borrowing, bulk `v4` + Tier-1 `v5` storage decode overhaul, and read-only wave look-ahead diagnostics (decision 179, G506–G507). Added `LodFrameLoadingBudget.InstallBudgetForFrame` borrowing `2.0 ms / 16 items` (overrun debt threshold capped strictly at `3.0 ms`) when `ActiveOrQueuedMeshes < MeshThreads && PendingMeshResults == 0` while keeping `PumpSidePreloads` pre-schedule inside the `3.0 ms` ceiling; replaced `DeserializeV4`'s ~50k–100k per-item `BinaryReader` calls on `DeflateStream` with bulk `bounded.ReadExactly(MemoryMarshal.AsBytes(...))` (`8.6×` faster cold / `9.3×` faster warm on 200 real L0/L1 blobs from the cache DB, where `58%` of near-spawn L0 and `45%` of near-spawn L1 were legacy `v4` rows); annotated `DeserializeV5Core` with `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` (27th pinned site in `AggressiveOptimizationSitesPinned`) plus `[AggressiveInlining]` on its per-run helpers (`2.2–2.7×` faster); added `(v4 X, v5 Y)` counts to `storage-split:` and join-only `look-ahead` stall diagnostics to `join-split:` (`ReusedStorageChecks` `64 ok`). 3-AI designed and code-reviewed with Claude Opus 5.5 and ChatGPT Sol 6.2. Verified on `1.22.0` and `1.22.7` (`111,692` assertions, `0` failures, `0` Release warnings). Owner-verified live on RX 9070 XT (visuals: *"Visuals looked good"*): `first / 100 / 300 / 600 / 1,200` meshes **`2.2 / 3.6 / 4.7 / 6.3 / 8.8 s`**, `any 100%` **`5.3 s` (`+4.3 s`)**, full target `95% / 100%` **`10.3 / 10.6 s` (`+9.6 s` after control)**, `storage-split:` decode **`5,188.3 → 818.7 ms` (6.34× faster!)**, `idle-with-installs-queued` `18.6 → 8.2` worker-s (`-56%`), overrun skips `72 → 42`, seam repairs `232`, tick hitches **`0/0/0`**, render hitches `1/0/0`, `0` errors.

## [0.5.5-dev.22] - 2026-12-16

Private test checkpoint `0.5.5-dev.22` (`af6da24`), [Session 160](dev/sessions/SESSION_160.md): Checkpoint D of [PLAN_FASTER_CACHED_JOINS](dev/plans/PLAN_FASTER_CACHED_JOINS.md) — 2-worker parallel storage decode, startup install debt waiver, tightened seam hold, catch-up tick guard, and 6 uploads/frame (decision 178, G503–G505). Split `LodStore.ReadSectionBlob` (serialized SQLite `SELECT` returning `openGeneration` + `rowid` via shared `EnsureLoadOneCommand()`) from stateless `DecodeSectionBlob` and byte/rowid/generation-guarded `DeleteCorruptSectionIfCurrent`; added 2 below-normal decode threads in `LodStorageThread.UseParallelStoreDecode()` with decoded-byte reservations against the 16 MiB watermark, save-first shutdown before bounded decoder join, `DecodeLoop` exception guard, and `storage-split:` logging (`ReusedStorageChecks`, `52 ok`); replaced the one-shot tick skip flag with a one-shot latch + `250 ms` `Volatile` window (`TickAllowanceChecks`, `18 ok`); waived install overrun skip debt in `LodDrainBudget.TryConsumeInstallTurn` when zero downstream mesh/upload work exists; tightened `CanUseSoftMeshFallback` to require all mesh workers and load queues idle (`activeOrQueuedMeshes == 0 && pendingLoadResults == 0 && loadsInFlight == 0`) with `SideWaitMaxMilliseconds = 250`; bumped `MeshUploadsPerFrame` `4 → 6` under existing 2 ms / 4 MiB / 3 ms ceilings. 4-AI reviewed with Claude Opus 5.5, ChatGPT Sol 6.2, and local Qwen4 (unanimous `[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`111,658` assertions, `0` failures, `0` Release warnings). Owner-verified live on RX 9070 XT (12,567 cached sections, 32,768-block reach): `first / 100 / 300 / 600 / 1,200` meshes **`2.6 / 4.7 / 6.0 / 7.6 / 10.6 s`**, `any 100%` **`6.7 s` (`+5.6 s`)**, full target `95% / 100%` **`12.4 s` (`+11.3 s` after control)** (**-7.1 s / -36% vs `dev.15`**), seam repairs `699 → 235` (-66% vs `dev.21`), duplicate replacements `579 → 207` (-64%), worker CPU `69.1 → 58.3 s` (-16%), overrun skips `152 → 72` (-53%), upload count stops `389 → 84` (-78%, max queue 10), coarse stand-ins `244,446` (-68% vs `dev.19`), tick hitches **`0/0/0` (max `19.7 ms`)**, render hitches `2/0/0`, settled GC `0–3 ms`, `0` errors. `storage-split:` revealed `97.3%` of storage read time (`5,188.3 ms` vs `144.1 ms` SQL) is pure CPU decode, and `join-split:` showed `18.6` worker-s idle behind `424` 1-ms install time stops.

## [0.5.5-dev.21] - 2026-12-16

Private test checkpoint `0.5.5-dev.21` (`27f2661`), [Session 160](dev/sessions/SESSION_160.md): Checkpoint C2 — 8 mesh workers on `≥ 16`-thread clients pinned at `24` pending mesh jobs (decision 177, G503). Extracted pure `LodWorker.ResolveMeshWorkerCount(processorCount, isClient, overrideCount)` (`clamp(n - 4, 1, 6)` for `< 16` CPUs or servers; `8` on `≥ 16`-thread clients; optional client-only `VINTAGEHORIZONS_MESH_WORKERS`), logged `[Landscapes] Mesh workers: {0}`, kept `MaxPendingMeshJobsFor` pinned at `24`, extracted `CanUseSoftMeshFallback`, and added 8-worker saturated cancellation and pending-work `Dispose` tests (`LoadingCorrectnessChecks`, `2,794 ok`). 4-AI reviewed (unanimous `[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`111,548` assertions, `0` failures). Owner-verified live (visuals: *"Yes, visuals looked good."*): `Mesh workers: 8`, `1,620` meshes settled (`L5:0 / L6:0`), `100 / 300 / 600 / 1,200` meshes `4.5 / 6.2 / 7.9 / 11.1 s`, full target **`13.0 s` (`+12.1 s` after control)**, `0` errors; timeline pinpointed eager soft-fallback seam churn (`699` repairs), single-threaded storage saturation (`5,113 ms`), overrun skips (`152` + one `70 ms` catch-up tick hitch), and 4/frame upload stops (`389`) fixed in `dev.22`.

## [0.5.5-dev.20] - 2026-12-16

Private test checkpoint `0.5.5-dev.20` (`cd30a32`), [Session 160](dev/sessions/SESSION_160.md): Checkpoint C1 — terminal empty mesh publications and budgeted cold installs at 6 workers (decision 176, G500–G502). Recorded clean empty publications in renderer-owned `publishedEmpty` keyed by `(InputRevision, TextureModeRevision)` in `PublishLegacy` before `RecordPublishedSeamGuesses`, treated them as terminal in `RadialDemandTerminal` (unblocking `minimumWave` to Wave 6 and eliminating the 170×/s infinite `L4` spin loop) and included them in `RemeshAll()` while keeping draw/coverage stand-in gates untouched (deferring recursive draw-through to avoid holes, G501), clearing on non-empty publish/eviction/reset, and logging the first 5 empty keys per world; removed the binary 1-cold-item hard yield in `LodPipeline.PumpReadyLoadInstalls` so cheap cold installs batch inside existing frame ms/byte/item budgets with overrun skip debt (G502). 4-AI reviewed (unanimous `[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`111,329` assertions, `0` failures). Owner-verified live: infinite `L4` loop **100% gone** (`0/s`), join settled cleanly (`1,620` meshes, target `80,912 / 81,424` = **99.4%**, `L5:0 / L6:0` on screen, coarse stand-ins `-60%` to `307,785`), `first / 100 / 300 / 600 / 1,200` meshes `2.5 / 4.8 / 6.2 / 8.0 / 11.4 s`, full target **`13.7 s` (`+12.8 s` after control)** (-5.8 s vs `dev.15`), `0/0/0` tick hitches, `7 ms` settled GC, `0` errors.

## [0.5.5-dev.19] - 2026-12-15

Private test checkpoint `0.5.5-dev.19` (`01bf6b0`), [Session 160](dev/sessions/SESSION_160.md): Checkpoint B — 26-site `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` across the hot mesher and cave-cull methods to bypass .NET 10 startup Tier-0 JIT lag (decision 175, G499). Annotated all 26 exact hot methods (`4` in `LodCaveCull.cs` including local functions `ScanLine`/`Sweep`/`SweepThroughWindow` + `RebuildColumn`; `18` in `LodMesher.cs` promoting both `faces.Sort` lambdas to named `static` comparers `CompareHorizontalFaces`/`CompareVerticalFaces`; `2` in `LodPackedCluster.cs`; `2` in `LodPackedQuadFormat.cs`), added a whole-assembly IL metadata pin (`AggressiveOptimizationSitesPinned`) asserting exact 26-site coverage while leaving occupancy/daylight methods unflagged, and verified bit-for-bit golden digest parity (`LoadingDifferentialChecks`, `242 ok`). 4-AI reviewed (unanimous `[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`111,288` assertions, `0` failures). Owner-verified live: `first / 100 / 300 / 600` meshes `2.4 / 4.5 / 6.8 / 8.6 s` (**-4.8 s / -36% at 600** vs `dev.18`), last eligible any `6.5 s` (**-11.3 s / -63%**), backlog stops `1,401 → 164` (-88%), smoother frame pacing (`over-baseline p95/p99/max` `1.50/5.25/72.2 ms`), `0/0/0` tick hitches, `4 ms` settled GC, `0` errors; timeline exposed the infinite `L4` empty-mesh spin loop (`45`/250 ms forever) and `398` cold-install yields fixed in `dev.20`.

## [0.5.5-dev.18] - 2026-12-15

Private test checkpoint `0.5.5-dev.18` (`8e73e08`), [Session 160](dev/sessions/SESSION_160.md): Checkpoint A — measurement control for [PLAN_FASTER_CACHED_JOINS](dev/plans/PLAN_FASTER_CACHED_JOINS.md) (decision 174). Added 250 ms `LodJoinTimeline` (`join-timeline:` / `join-split:`, 128-slot per-worker phase-span rings + bounded 64-retry seqlock separating mesh vs cave worker time, race-free `WorkerEpochCounters`, cold vs warm install timing, split pending-job vs retained-byte stops, submission-based `FirstDrawMs`), benchmark-gated 32,768-block full-range coverage (`VINTAGEHORIZONS_FULL_JOIN_TELEMETRY=1`, default OFF preserving `dev.17`'s lightweight footprint + scratch reuse when ON), and fresh-process zero-warmup `MeshField` startup probe (`--pose/--range/--thresholds/--workers/--startup-sim/--copy-cache`, key-sorted SHA-256 parity digest, selected-key-only neighbor isolation). 4-AI reviewed (unanimous `[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`111,214` assertions, `0` failures). Owner-verified live baseline: `first / 100 / 300 / 600` meshes `2.5 / 5.5 / 8.8 / 13.4 s`, last eligible any `17.8 s`, schedule stops `47 / 1,401`, `185` seam repairs, `0/0/0` tick hitches, `0` errors — and immediately exposed target coverage stuck at `2,896 / 81,424` (`3.5%`) due to the pre-existing `L4` empty-mesh spin loop.

## [0.5.5-dev.17] - 2026-12-15

Private test checkpoint `0.5.5-dev.17` (`5c02bac`), [Session 159](dev/sessions/SESSION_159.md): fixed real-game `/tp` jump detection by reading uninterpolated `Entity.Pos` instead of `Entity.CameraPos` (Vintage Story's `PlayerCamera.OnBeforeRenderFrame3D` linearly interpolates `CameraPos` across 3–4 rendered frames inside each 60 Hz physics tick, splitting a 2,100-block `/tp` into ~525-block frames that missed the single-frame `2,048`-block check; G498) and adding a consecutive teleport-step (`≥ 64` blocks/frame) burst accumulator in `LodTravelDemandState` that resets on any normal walking/flight frame (decision 173). Verified on `1.22.0` and `1.22.7` (`111,011` assertions, `0` failures, `0` Release warnings). Owner-verified live on a 12,429-section world with four 2,100-block A → B → A → B → A teleports: all `4/4` jumps caught immediately (`cancelled 18` in-flight departure mesh jobs + `1` pre-upload reject on the first saturated jump, cutting `1,200` meshes from `21.2 s → 19.3 s`, `0` storage reads backed up, `0/0/0` game tick hitches, `0` errors).

## [0.5.5-dev.16] - 2026-12-15

Private test checkpoint `0.5.5-dev.16` (`59c52f3`), [Session 159](dev/sessions/SESSION_159.md): implemented Phase 5A saturated A–B–A teleport cleanup (decision 173, G496–G497). Added `LodTravelDemandPolicy` / `LodTravelDemandState` (`≥ 2,048`-block horizontal jump detection independent of `worldEpoch`/`ContentRevision`, `1.15×` transition margin + parent-gate preservation + `FarViewDistanceCap`), `LodWorld.RequiredLoads` promoted by `EnsureResident` with `ReleaseInFlight` centralized across all local and remote release sites and monotonic `RequestId` attempt tracking on `LodStorageThread`, owning-thread pre-palette discard (`CancelLoaded`, never poisoning `LoadFailed`, bounded `64 / 0.5 ms` per frame and `256` per tick ahead of cold-item/byte gates), live-data-won ordering fix in `InstallLoaded`, cooperative travel mesh cancellation (`CancelObsoleteMeshJobsCore`), zero-GPU pre-upload travel rejection preserving live-mesh repairs / `opaqueWithheld` backfills / `arenaUploadFailed` retries, and `travel:` diagnostics. 4-AI designed and code-reviewed with Claude Opus 5.5, ChatGPT Sol 6.2, and local Qwen4 (unanimous `[APPROVE]` in Round 2). Verified on `1.22.0` and `1.22.7` (`110,902` assertions, `0` failures). Live owner A–B–A test exposed Vintage Story's `PlayerCamera` sub-tick interpolation (fixed in `dev.17`).

## [0.5.5-dev.15] - 2026-12-15

Private test checkpoint `0.5.5-dev.15` (`b1ed07e`), [Session 159](dev/sessions/SESSION_159.md): eliminated seam-repair churn via admission-time async self-reads and decoupled bounded local cardinal side RAM pre-loading (decision 172, G495). `RequestMesh` now starts non-resident exact-row reads immediately and seeds L0–L3 keys into `PumpSidePreloads` (running before `ScheduleMeshJobs` under the shared 3 ms ceiling so disk reads proceed even while mesh workers are full, excluding synthetic ancestors, `RemoteOnly`, and out-of-range keys, bounded by queue/item/byte backpressure); `ScheduleMeshJobs` keeps dirty obligations in a single trip via `RenderDirty.Restore(best)`; `RadialDemandPending` tracks actual mesh obligations only so side-only RAM pre-loads never suppress radial admission; added 4-bucket assumed-side telemetry. 4-AI designed and unanimously `[APPROVE]`d on Round 1. Verified on `1.22.0` and `1.22.7` (`108,774` assertions, `0` failures). Owner-verified live on the 11,689-section reference world: seam repairs collapsed **-90.9%** (`1,919 → 174`), replacements **-89.7%** (`1,713 → 176`), builds/section `2.30× → 1.13×` (`539.8 → 281.6 MiB` uploaded), stale discards `0`, `first / 100 / 300 / 600 / 1,200` meshes **`2.4 / 5.4 / 9.0 / 14.4 / 18.0 s`** (`any 50%` `2.5 s`, `target 100%` `19.5 s`), `0/0/0` game tick hitches, `0` GC pauses `≥ 10 ms` in settled minute 2.

## [0.5.5-dev.14] - 2026-12-15

Private test checkpoint `0.5.5-dev.14` (`ffcb3b8`), [Session 159](dev/sessions/SESSION_159.md): eliminated the client load-install bottleneck (Phase 2A/2B; decision 172, G494). Added `LodBlockClassificationCache` and `TintSlotOf` caching (single `TryTopSoilColor` hoist), moved ready-load installation onto rendered frames (`PumpReadyLoadInstalls`: `1 ms / 4 MiB / 8 items`, cold-item-only-first including fruit-tree variants, shared 3 ms frame ceiling with 1..4-frame overrun skip debt, progress-only single-queue-head upload rule, visible paused-frame ownership preventing minimized-to-visible double-drain, separate `FillPumpCost`, and stand-in quarter-frame telemetry including whole-parent cover). 4-AI designed and unanimously `[APPROVE]`d. Verified on `1.22.0` and `1.22.7` (`108,732` assertions, `0` failures). Owner-verified live: `loadQ peak` dropped **-56%** (`16.5 → 7.2 MiB`), classification cache hit rate **`99.27%`** (`283,037` hits / `2,093` misses), `0/0/0` game tick hitches (`total p95 3.25 ms`, `0` tick installs).

## [0.5.5-dev.13] - 2026-12-15

Private test checkpoint `0.5.5-dev.13` (`0c3a744`), [Session 159](dev/sessions/SESSION_159.md): Step 4 cooperative mesh cancellation, side priority, ready overtake, bounded wave look-ahead, shared capacity transfer, and 6-worker scaling (decision 171). Added volatile `MeshCancellation` checked before cave culling and meshing, in-sector same-wave cardinal side priority, non-renewing 100 ms soft-preference `LoadsInFlight` ready-overtake, continuous pending-only 150 ms 1-wave look-ahead with 2-slot reserve, shared `32/8` idle capacity transfer across foundation and outward planners (`PrepareAdmissions`), late-diagonal cave positive-control fixture, and `clamp(ProcessorCount - 4, 1, 6)` worker / 6-schedule scaling. Verified on `1.22.0` and `1.22.7`. Owner-verified live: cut `1,200` meshes from `80.2 s` (`dev.10`) to **`23.8 s`** (`first 2.5 s`, `100 / 300 / 600` at `7.0 / 14.2 / 17.7 s`; owner: *"that is a lot, lot faster compared to before we started"*).

## [0.5.5-dev.12] - 2026-12-15

Private test checkpoint `0.5.5-dev.12` (`c5a1121`), [Session 159](dev/sessions/SESSION_159.md): Step 3 Phase 1 cave-cull and mesher CPU shortcuts verified bit-for-bit zero-diff against the offline differential harness on 384 real-cache sections (**3.78×** faster L0, **5.58×** faster L1; decision 170), plus Frame-1 `(0,0,0)` `CameraPos` sync guard (`LodLoadingTelemetry.IsUsableCamera`, G493) fixing `Coverage:` milestone attribution. Verified on `1.22.0` and `1.22.7` and owner-verified live.

## [0.5.5-dev.11] - 2026-12-15

Private test checkpoint `0.5.5-dev.11` (`024bdfd`), [Session 159](dev/sessions/SESSION_159.md): Step 2 worker-feeding budgets and storage read-ahead (decision 169). Raised client install cap (`4 MiB`), split snapshot copy bytes from a `64 MiB` retained-bytes watermark (`OutstandingMeshBytes`), added a bounded zero-GPU discard drain in `UploadFinishedMeshes`, added bounded storage read-ahead (`MaxReadsPerPass = 8`, `16 MiB / 64` result cap with wake-on-consume), and gated early coverage freeze on `playerReady`. Verified on `1.22.0` and `1.22.7` and owner-verified live.

## [0.5.5-dev.10] - 2026-12-15

Private test checkpoint `0.5.5-dev.10` (`177c58f`), [Session 159](dev/sessions/SESSION_159.md): Step 1 baseline loading telemetry (`LodDrainStopStats`, 4 Hz selected coverage, frozen baseline-policy cell footprint), `LodCaveCull.Prepare` test seam, offline `LoadingDifferentialChecks` (11 golden SHA-256 digests + coast/water/withheld/missing-middle/handoff fixtures), and `MeshField` CLI (decision 170). Verified on `1.22.0` and `1.22.7` and established the owner's `dev.10` baseline (`3.6 s` first mesh, `80.2 s` to `1,200` meshes).

## [0.5.5-dev.9] - 2026-12-15

Private test checkpoint `0.5.5-dev.9` (`8ef2388`), [Session 159](dev/sessions/SESSION_159.md): Step 0 correctness fixes (decision 168, G492) — publication-time seam recheck clearing already-resident `AssumedCoveredSides` bits and queueing one repair (`RecordPublishedSeamGuesses`), terminal `MeshResult.Failed` outcomes from `LodWorker.MeshLoop` with bounded input-revision retries (`HandleMeshBuildFailure`) and job-ID-gated slot release (`TryReleaseMeshJob`), and `bool` adoption return from `LodWorld.InstallLoaded` so palette-repair reporting and `MarkChanged` fire only when a loaded section is actually adopted. Verified on `1.22.0` and `1.22.7`.

## [0.5.5-dev.8] - 2026-12-14

Private test checkpoint `0.5.5-dev.8` (`765a52e`), [Session 158](dev/sessions/SESSION_158.md): eliminated server main-thread Large Object Heap (`UInt64[]` / `Int32[]`) snapshot cloning during persistence checkpoints (decision 167, G491). Enforced copy-on-write immutability on `LodSection.Runs` and `ColumnStart` after publication (`LodSection.ColumnRuns(int)` now returns `ReadOnlySpan<ulong>`; `SetColumn` always allocates new arrays even on equal-length edits, also closing a latent race with `LodMip` and mesh snapshots), and changed `LodSaveSnapshot.Of` to share `section.Runs` and `section.ColumnStart` zero-copy while keeping `Captured`/snow masks cloned and `EstimatedBytes` conservative. Added `FrozenTerrainArrays` and `InFlightTerrainSnapshot` in `DirectImportChecks` and updated `EditsPreservePublishedRuns` in `SectionPropertyChecks`. Reviewed by Claude Opus 5.5 (`[APPROVE]`). Offline 2,000-column BodanBoys benchmark cut total process allocations **17–23%** (`72.7 -> 55.8 MB/s` at 64/s live, `115.1 -> 94.9 MB/s` at 256/s live, `190.2 -> 151.6 MB/s` at 256/s paused). Verified on `1.22.0` and `1.22.7` (`108,149` assertions, `0` failures, `0` Release warnings). Owner-verified live on a 448-block-tall world (`11,470/11,470` columns to 100% in `2m 37s` at `~73.1 durable cols/s`, `342` paused steps, `0` errors; server main-thread LOH `74–96 -> 36.6–58.0 MB/s`, Gen2 GCs `11–14 -> 7–10/min`, slowest-1% frame times `7.3 ms`; *"Fantastic. Feels much smoother."*).

## [0.5.5-dev.7] - 2026-12-14

Private test checkpoint `0.5.5-dev.7` (`7801797`), [Session 158](dev/sessions/SESSION_158.md): added `LoadInstallMaxBytes` and `LoadInstallMaxMs` to `LodPipelineTickBudgets` and wired `LodPipeline.InstallLoadedSections(budgets)` (decision 166, G490), lifting the remaining `512 KiB` (`1` section/tick) warm-cache disk-reload bottleneck during late-quadrant direct-import merges (`WarmCacheReloadBudget` in `DirectImportChecks`). Verified on `1.22.0` and `1.22.7` (`0` failures, `0` Release warnings). Owner-verified live on a warm-cache world (`256/s` live): tripled real in-game speed (`97.5 durable cols/s`, `62.79 saves/s` vs `20.00` in `dev.6`, completing `8,547` remaining columns to 100% in `2m 20s`, `0` errors).

## [0.5.5-dev.6] - 2026-12-14

Private test checkpoint `0.5.5-dev.6` (`8b675b6`), [Session 158](dev/sessions/SESSION_158.md): Phase 4 server tick budget presets and paused rate boost (decision 166, G490). Added `LodPipelineTickBudgets` (`ClientDefault` unchanged `512 KiB / 2 ms`, `ServerLiveSingleplayer` `2 MiB / 2 ms`, `ServerLiveDedicated` `6 MiB / 2 ms`, `ServerPaused` `8 MiB / 4 ms`) across `PumpPersistenceCheckpoint` and `ApplyReady` (with elapsed-time guard), raised `MaxInFlight` to `12` at `ChunksY = 12`, raised `DirectImportColumnsPerSecond` default to `64` (clamped `1..512`), and added a proportional singleplayer paused rate boost (`PausedRateFor`: `4×` live up to `256/s`, immediately clamping leftover tokens on resume). Benchmarked on 2,000 real BodanBoys columns (`62.6` / `113.2` / `179.6` durable cols/s at `64` / `128` / `256` paused). Verified on `1.22.0` and `1.22.7` (`0` failures, `0` Release warnings).

## [0.5.5-dev.5] - 2026-12-14

Private test checkpoint `0.5.5-dev.5` (`1831f13`), [Session 158](dev/sessions/SESSION_158.md): moved `CurrentIncompletePass == Done (6)` filtering to startup existence indexing (`LodSavegameColumnDecoder.TryReadMapChunkPass`, `LodSavegameScan.ReadExistence` populating `LodColumnMap Finished` while keeping all rows in `Exists` for 9×9 safety), routed unfinished columns to terminal `EnumDirectImportOutcome.Unfinished` (never entering `fallbackQueue`), added early-pause index handoff, and logged a detailed `Shutdown sweep status:` summary (decision 164, G488). Verified on `1.22.0` and `1.22.7` (`0` failures). Owner-verified live on BodanBoys (`52,204` finished columns completed to 100%, `0` engine worldgen fallback loads, `0` errors).

## [0.5.5-dev.4] - 2026-12-14

Private test checkpoint `0.5.5-dev.4` (`ba1f315`), [Session 158](dev/sessions/SESSION_158.md): fixed `RainHeight == 0` capture and added `LiveChunkColumnSource` mid-scan chunk disposal protection (`RainHeightZeroChecks`, G487); integrated pause-time direct import into singleplayer **Load Terrain while Paused** (`PausedDirectImportPump`, `LodSingleplayerPauseBridge`, deferred worldgen lease release drained at the start of `TickPipeline()`, decision 165, G489); raised `LodTickAllowance` burst window to `150 ms` and added `UnfinishedPass` telemetry. Verified on `1.22.0` and `1.22.7` (`0` failures). Owner-verified live on BodanBoys (`2,103` paused steps, `+2,210` columns committed while paused, clean Save & Quit while paused, `0` errors).

## [0.5.5-dev.1]–[0.5.5-dev.3] - 2026-12-14

Private test checkpoints `0.5.5-dev.1` (`0e6f79d`), `dev.2` (`544c348`), and `dev.3` (`185606f`), [Session 158](dev/sessions/SESSION_158.md): implemented Phases 1–3b of [PLAN_DIRECT_SAVEGAME_IMPORT](dev/plans/PLAN_DIRECT_SAVEGAME_IMPORT.md) (decision 163) — accurate sweep eligibility & ETA (`fe9422d`), isolated read-only SQLite reader & protobuf decoder with capture parity (`cd35daa`), 2×2 L0 batched background importer, live-ownership veto, atomic section+claim transactions, bounded `ServerResidentSectionMiB` server residency (`6c6af17`), and switchable frontier/audit recovery (`5a44773`). Enabled direct import by default for testing (`dev.2`) and fixed live head-of-line, fallback-queue, and storage-backlog stalls (`dev.3`, G486).

## [0.5.4] - 2026-12-13

**Faster CPU and lower VRAM, Zstandard cache format 5, sunrise/sunset shadows, organic falling rain and sunlit storm clouds, seasonal snow and vanilla-matched frost/grass seams, distant fruit trees in every state, glacier/lake ice and slab fidelity, and NVIDIA/GL hardening.** 0.5.4 is the owner-played `0.5.4-dev.71` (`816d8d0`) renumbered, played on AMD (RX 9070 XT) and NVIDIA (RTX 3060 Ti); only the two version stamps differ. Fast checks pass with 0 failures on game 1.22.0 and 1.22.7 (`106,930` assertions). The development entries below record the detail of each step.

**Game versions.** Declares Vintage Story 1.22.0, compiled against 1.22.7, briefly tested on 1.22.0, and intended for 1.22.5 and later.

- **Lower VRAM, faster loading, and smoother flight (`0.5.4-dev.1`–`dev.18`):** Retired duplicate GPU geometry copies when `ClusteredPacked` is active (~6.8× less geometry VRAM per mesh), pooled cluster staging buffers, removed steady-frame GL readbacks, unlocked SQLite during section decompression, added incremental readiness-mask resync, 1-frame shadow-map stagger, bucketed seam-fog texture reuse, and a flat `byte[]` seam mask, and fixed vertical-face Z-fighting on vanilla range entry.
- **Native Zstandard section cache (blob format 5, `0.5.4-dev.11`):** Switched newly written cache sections to a self-contained SoA delta format compressed with Vintage Story's bundled `libzstd` (~45.5% smaller blobs, ~5.9× faster encode, ~4.7× faster decode) while keeping existing format-4 caches readable without a wipe and automatically transcoding v5 -> v4 on the server assist thread for `0.5.3` clients.
- **Fixed chat redraw freeze from `.dlset` (`0.5.4-dev.8`):** Escaped raw angle brackets in chat replies, help text, and VTML tooltips and shortened bare `.dlset` output to one chat line (full table in `client-main.log`).
- **Cleaner distant rain and mountain shadows (`0.5.4-dev.10`, `dev.12`, `dev.14`–`dev.19`):** Added lossless empty-space skipping for distant weather (`.dlclouds groupskip [auto|on|off]`), eliminated concentric distance rings in heavy rain via a finer deterministic march lattice, replaced the 3D LOD shadow map selector with a hole-free top-down quadtree selector, restored mid-range fine shadows, and fixed upper-mountain shadow loss past `400..480` blocks via a dual-channel `RG16` Horizon Shadow Map and far away-wall self-shadowing.
- **Fixed vertical hillside terrain seam holes (`0.5.4-dev.20`):** Eliminated see-through 1-block L-shaped chunk-edge holes on sloped and tree-covered hillsides while keeping zero overlap by unifying centre and edge chunk draw spheres during vanilla partial re-tesselations (`VanillaChunkBoundsPatch`, `.dlexact spherepatch [on|off]`), scanning all centre/edge draw pools, requiring solid-ground LOD 1 draw range, refreshing uploaded chunk spheres on the same frame, and adding a ground-only vertical chunk-plane (`edgeY`) ownership check.
- **Distant glacier ice matches vanilla's (`0.5.4-dev.21`, `dev.23`):** Glacier ice is see-through in the game, and cached terrain drew it as a solid block in its full colour, far too bright. It is now drawn at its texture's own opacity, a slab mod's glacier half blocks included. At the edge of vanilla's glacier ice you no longer see through it into distant ground or sky.
- **Raised minbrightness matches vanilla at night (`0.5.4-dev.22`, GitHub issue 2):** Cached ground no longer turns cyan beside vanilla's grey when `minbrightness` is raised. With dynamic lights off, cached light now follows the game's formula for that setting too (about 5% dimmer than before).
- **No more half-block holes along the vanilla edge over slab steps (`0.5.4-dev.24`).** Vanilla always draws a slab half a block tall, while distant terrain drew a slab under a tree or grass whole, so where the two met a wall was missing.
- **Slabs in water keep their shape (`0.5.4-dev.25`, `dev.26`).** Slab steps under water, and slabs at the water's surface with water over their top half, used to show as flat sea floor or a full block of water. Areas already cached change when they are captured again (walk there or `/dlrefresh`). An older version of the mod reading such a cache shows these spots as dry, untextured slabs.
- **Sea-floor sand ripples match vanilla's (`0.5.4-dev.25`).** The wavy sand is a tiled pattern laid by position; distant terrain showed its first piece on every block.
- **No crash when many mods add shaders (`0.5.4-dev.27`).** The game has room for only 100 named shaders, half of them for mods, and crashed on the next one; with a shader-heavy mod list the crash often named this mod. The table now grows before any mod's shader would overflow it.
- **Small blocks keep their shape in distant terrain (`0.5.4-dev.28`, `dev.29`).** Up close in the cached terrain, fruit-tree trunks are slim poles, boulders are low stones, palisades are stakes and posts, and raised or sideways slabs of cobblestone, plank, stone brick and brick sit where they are, instead of all being full cubes. About 0.8% more faces; `.dlsubblocks off` shows the old look. dev.28 cost AMD cards most of their frame rate (300 to 50 FPS on the owner's); dev.29 removed that cost.
- **No more missing ground one block above your feet (`0.5.4-dev.30`).** Cached ground one block higher than where you stand could vanish, following your height. Back faces were judged from your feet instead of your eyes; they are now judged from the eye, in first and third person.

- **Distant lake ice matches vanilla's (`0.5.4-dev.33`).** Lake ice is see-through in the game, about 58% opaque, and distant terrain drew it as a solid block in its full colour, so far-off ice stood out pale white. It is now drawn at its texture's own opacity, like glacier ice. It may read a little greyer than vanilla's, which shows the water through it.
- **Fruit tree trunks in their own bark (`0.5.4-dev.34`).** Distant fruit trees drew every trunk in one pale colour, taken from the log's cut end. Each trunk now wears its species' bark: dark red-brown apple, grey-brown pear and so on, with the bark texture near the vanilla edge and aged bark on dead trees. Trees already cached show an average bark until their area is captured again. Fruit trees in sections from a server or a shared cache also keep their species and season now; their leaves had been drawn plain.
- **Distant fruit trees in every state (`0.5.4-dev.35`-`dev.43`).** Bare and dead crowns no longer draw as solid blocks: they show the game's own twig cards, and the branches under them its thin bars and poles. Trees in bloom show their species' blossom, evergreens in leaf. A server now keeps distant fruit trees up to date as they change. Trees you have not seen in a while follow the seasons from the game's own rules wherever the climate is known: bare in a cold winter, in blossom in spring. A tree you just saw stays exactly as it was when you walk away, then carries on from there; only a tree that changes in the second before it leaves the game's draw distance can briefly show its previous look.
- **Fixed: no cached terrain at all (`0.5.4-dev.41`).** dev.38 to dev.40 drew no distant terrain because one of its shaders failed to compile.
- **Farseer previews pause instead of stopping (`0.5.4-dev.31`, `dev.32`).** On large modpacks the world generator can take more than 20 seconds to get to a horizon preview while it is busy generating, and Farseer then stopped its previews for the whole session with the chat message "the world generator stopped answering". Previews now pause while the generator is busy and resume on their own once it answers again, with no chat message. Previews the game drops when you pause with Escape are asked for again at once, and coastline detail asked for during a pause is no longer lost.
- **No more sliding ghost shadows in rain, fog, or dusk (`0.5.4-dev.44`).** When thick rain, fog, or low sun shuts the game's shadow pass off, its shadow textures freeze in place and used to slide across open ground with the camera under steady-weather lighting. Patched world shaders now skip frozen vanilla shadow maps and hand off cleanly to our live 3D LOD and mountain shadows.
- **Even winter frost on birch, autumn canopies, fruit trees, and plants (`0.5.4-dev.45`).** Frosted birch and autumn leaves no longer show bright yellow-green blotches where seasonal blue dropped to zero, and fruit trees (olive, orange, apple, wood, twigs, deciduous blossoms), small ferns, crops, mushrooms, wild bamboo shoots, croton, and rafflesia now receive winter frost matching vanilla. Flowers, small ferns, cattails, and saplings also match vanilla's ground-plant seasonal variation scale.
- **Textured distant snow, live seasonal snow updates, and seamless vanilla-matched frost & grass patterns (`0.5.4-dev.46`–`dev.50`).** Distant snow now uses Vintage Story's real 6-alternate snow texture instead of flat white panels and updates dynamically across seasons and `/time set` jumps via an independent seasonal snow field plus nearest-player server refresh (holding recently visited areas for a day while flipping immediately on time jumps). Inside the seam band, frosted ground and seasonal grass/foliage now reproduce vanilla's exact per-triangle noise pattern and mipmapped seasonal colour maps (`.dltint vanilla on|off`, `+0.035 ms` at 256 view distance on RX 9070 XT), removing the chunk-line pattern jump across summer, autumn, and winter.
- **No more lightning flashes leaking into deep caves (`0.5.4-dev.51`).** Lightning ground flashes and sky glow are now gated by real sky light (with a hue-preserving brightness cap so holding a torch or lantern in a cave never amplifies distant flashes), keeping enclosed caves dark during storms while preserving normal outdoor flashes.
- **Faster CPU rendering in caves and open landscapes (`0.5.4-dev.52`–`dev.54`).** Cut per-frame CPU overhead across opaque terrain command building, opaque collection caching, and distant water rendering: moved cached water depth and transparent OIT draws onto a page-grouped regional GPU indirect multi-draw path (`.dlwater indirect on|off`, collapsing ~380 per-section draws per pass to **2 batches**), gated distant ocean-wave map lookups to actual wave reach (eliminating ~1.3M wasted lookups per 10 s), skipped dead climate/fog work in the water-depth vertex shader, and cached opaque seam/mask and neighbor checks. On the owner's RX 9070 XT, total mod CPU dropped by **~27%** on top of `dev.52`'s **+19–23% FPS** jump (`vh:water:draw` **-75%**, `vh:waterdepth:draw` **-56%**, `vh:lod opaque:collect` **-36%**, cave **322 → 411 FPS**) with identical water visuals.
- **Sunrise and sunset shadows across hills, valleys, and trees (`0.5.4-dev.55`–`dev.58`, `dev.60`).** Mountains, trees, buildings, and foreground terrain now keep smooth drop shadows right down to sunrise and sunset instead of snapping flat while the sun is still above the horizon (Developer > Shadows **Low-sun shadows** dial, default 80%; `.dlshadows lowsun`). Distant ridge shadows now cast a soft angular penumbra matching Vintage Story's square sun (`Sun-disc softness` dial, default `2.5°`, range `0–3.5°`; `.dlshadows sundisc`) so light creeps naturally over distant mountains as the sun rises. All shadow chat commands moved from `.dlclouds` to `.dlshadows` (`.dlclouds` redirects legacy shadow subcommands), with `.dlshadows probe` added for live shadow diagnostics.
- **Dry sunlit areas stay bright and shadowed during local rain (`0.5.4-dev.59`).** With Far Clouds on, standing inside a local rain shower no longer strips drop shadows or dims dry, sunlit terrain outside the storm, while rain-covered areas stay appropriately dimmed and shadowless across midday, sunrise, and sunset.
- **Steady low-sun tree shadows (`0.5.4-dev.61`).** Tree and bush shadows at low sun no longer undulate as you move or as nearby sections rebuild: standing textured canopy diagonals now cast camera-independent vertical shadow quads and shadow maps keep their baked sun direction locked across dirty and recenter rebuilds.
- **Organic falling rain curtains without rigid pendulum sway (`0.5.4-dev.62`–`dev.63`).** Distant rain curtains now lean with steady unsheltered sky wind instead of swinging back and forth as one sheet from the game's foliage-sway wind wobble, and feature falling, coalescing rain tufts, eddies, and subtle interior broad-shaft weaving with full live controls on Developer > Clouds (`Rain tufts`, `Rain tuft fall` default `48 b/s`, `Rain tuft bend` default `150%`, `Rain eddy speed` default `100%`, `Rain shaft weave` default `50%`).
- **Coherent storm clouds with dark undersides, undarkened sunlit tops, and organic rain-correlated shape (`0.5.4-dev.64`–`dev.65`, `dev.71`).** Rain and hail clouds now darken broodingly on their undersides and lower bodies (up to 75% dimming at `Storm darkening 100%`, with `0–125%` dial headroom, while snow clouds stay light) without double-darkening the rain underneath, while upper cloud sides and tops stay completely undarkened across both storm clouds and non-raining rain-front/overcast clouds. Storm cloud coverage, thickness, and darkening now scale smoothly from light wispy drizzle up to towering heavy storm cores, preserving the game's natural cloud billows with wind-drifting organic variation and feathered storm rims.
- **Fixed NVIDIA `GL_INVALID_OPERATION` crash and missing sun (`0.5.4-dev.66`).** On NVIDIA GPUs, `dev.57`–`dev.65` could flood `GL_INVALID_OPERATION (program texture usage)`, hide the sun, and shut off distant terrain, water, and cloud shadow projection when built-in shaders reused a pass name. All patched vanilla shaders now assign their shadow sampler slots immediately at link time, and mod render passes clear pre-existing foreign GL errors at pass entry without steady-state `glGetError()` stalls.
- **Login notice for OptiTime's shader option (`0.5.4-dev.67`).** When OptiTime is installed with its `ShaderOptimizations` option turned on (which replaces vanilla terrain shaders and breaks the view-distance handoff), a login notice now explains the issue and offers a one-click button that runs `.optitime shaders off` and prompts a client restart. Its button label was resized to fit (`dev.69`, `dev.70`).
- **Full OpenGL error isolation and pixel-store state protection (`0.5.4-dev.68`).** Closed every remaining OpenGL error-bleed and pixel-store state-leak path across GPU arena uploads, occlusion culling, depth pyramid / HZB classification, distant anti-aliasing, seam fog, volumetric weather noise, mesh/texture uploads, and sky-witness readback, with bounded `GL_CONTEXT_LOST` handling and cull-failure GL-state rollback so errors left queued by other mods cannot shut off distant terrain or visual features, while keeping steady frames free of `glGetError()` sync stalls.

## [0.5.4-dev.71] - 2026-12-13

Private test checkpoint `0.5.4-dev.71` (`816d8d0`), [Session 157](dev/sessions/SESSION_157.md): kept cloud tops completely undarkened across storm, rain-overlay, and overcast clouds while preserving dark undersides and exact reference precipitation brightness (G485). `RainClouds.SunlitBrightness` computes each parcel's exact undarkened sunlit brightness (`CloudTile.brightnessRand`) while Far Clouds is active — including non-raining `rainOverlayPattern` fronts — and writes `B_top - B_ref` into unused `TextureDataBuffer2.b` beside `B_ref - B_vis` in `.g`; `CloudLightningShaderPatcher` packs full sunlit-top RGB lift (`7+7+7` mantissas + `4`-bit shared exponent) plus `6`-bit `vhRainFrac` into `tile.g`; `lodprecipitationbody.fsh` applies full `lift.rgb` to cloud tops and `lift.rgb * lift.a` to falling rain/snow/hail; and patched vanilla `cloudvolumetric.fsh` applies `topLight * vhUnpackRainLift(map.g).rgb`. Verified on `1.22.0` and `1.22.7` (`106,930` assertions, `0` failures, `0` Release warnings, OpenGL `scripts/rain-curtain-check.py --volume` passing across all four cloud paths and six lighting fixtures). Owner-verified in game (*"Much better."*).

## [0.5.4-dev.70] - 2026-12-13

Private test checkpoint `0.5.4-dev.70` (`f037803`), [Session 157](dev/sessions/SESSION_157.md): the OptiTime notice's "Turn off OptiTime shaders" label drops to `GuiStyle.SmallishFontSize` and its button widens from 260 to 280 units, so the label sits inside the button (owner: "Looks great"). Verified on `1.22.0` and `1.22.7` (`106,695` assertions, `0` failures).

## [0.5.4-dev.69] - 2026-12-13

Private test checkpoint `0.5.4-dev.69` (`7afcc7b`), [Session 157](dev/sessions/SESSION_157.md): the OptiTime notice's fix-button label drops to `GuiStyle.SubNormalFontSize`; the owner's screenshot showed it still filling the button. Verified on `1.22.0` and `1.22.7` (`106,695` assertions, `0` failures).

## [0.5.4-dev.68] - 2026-12-12

Private test checkpoint `0.5.4-dev.68` (`79282a1`), [Session 156](dev/sessions/SESSION_156.md): closed remaining foreign OpenGL error, `GL_CONTEXT_LOST` (`0x0507`), pixel-store state leak, and cull-state rollback holes without reintroducing steady-state `glGetError()` syncs (decision 162, G481–G482). Added `LodGlDrainStatus` (`Clean`, `Exhausted`, `ContextLost`) and immediate `0x0507` termination to `LodGlErrorIsolation.DrainPending` and `TryEstablishBaseline`; added zero-alloc `LodGlPixelUnpackGuard` (saving/clearing/restoring `PixelUnpackBufferBinding` and `UNPACK_*` including `UnpackSwapBytes`) around 2D/3D texture uploads (`EnsureNoiseLut3d`, `UploadRainFoldNoise`, `UploadSilhouetteFogBatch`, `UploadSeasonAtlas`) plus pack-state save/restore around `SkyWitness` readback; added pre-setup drains across GPU arena `CreatePage`/`Upload`/`TryRead`, depth pyramid storage checks (`NeedsStorageCheck`), HZB classifier work, TAA resource allocation/resize (`NeedsTaaResourceAllocation`), silhouette fog VAO/draw (post-draw `GL.GetError()` inside `finally` after `TryRestore` and before `incoming.Use()`), precipitation volume / rain-fold noise re-arming, sampler creation, and `ClientSettings.GlErrorChecking`-gated `UploadMesh` calls; split `LodGpuCullPass` single-pass/two-pass warm-up counters and gated opaque cull drains per submission via pure `ShouldDrainOpaqueSubmission` and `ShouldDrainPass2Cull`; added `AbortCull` / `finally` GL-state restoration across `LodGpuDrawBackend` and `LodGpuPackedDrawBackend`; and added behavioural fixtures plus a comment-stripped executable `GL.GetError()` file-inventory guard in `GpuRendererChecks` and `SilhouetteChecks`. Peer-designed and 3-round code-reviewed with ChatGPT Sol and Claude Opus (`[APPROVE]` from both). Verified on `1.22.0` and `1.22.7` (`106,695` assertions, `0` failures, `0` Release warnings).

## [0.5.4-dev.67] - 2026-12-12

Private test checkpoint `0.5.4-dev.67` (`d2dc9d2`), [Session 156](dev/sessions/SESSION_156.md): added `OptiTimeShaderNotice` login dialog shown before `LodModNotice` whenever OptiTime (`optitime`) is enabled and `ModConfig/OptiTime.json` reports `ShaderOptimizations` on (or unreadable), with a button that runs OptiTime's own `.optitime shaders off` command and prompts for a client restart, covered by `DeferralChecks`.

## [0.5.4-dev.66] - 2026-12-11

Private test checkpoint `0.5.4-dev.66` (`39b7f6d`), [Session 155](dev/sessions/SESSION_155.md): fixed NVIDIA `GL_INVALID_OPERATION (program texture usage)` crash introduced in `dev.57` by seeding all six injected shadow sampler uniforms (`10..15`, including `sampler2DArray vhHorizonShadowMap`) immediately after every successful patched vanilla shader link in `VanillaShadowShaderPatcher.cs` (so programs evicted from `(PassName, Oit)` `Use()` hooks — notably `ShaderPrograms.Standard` drawing sun/moon — never collide on unit `0`; decision 161, G479) and always assigning `vhNoiseLut3d` (`sampler3D`) to unit `28`; isolated checked mod render passes from foreign GL errors via zero-alloc `LodGlErrorIsolation.DrainPending` gated by `IsWarmingUp` / `WillCheckErrors(..., withCull, twoPass)` and pure-CPU water command pre-building inside outer `try/catch` handlers (`RenderFrame`, `DrawIndirectOpaque`, `DrawWaterDepthBefore`, `DrawWaterOit`, `RenderLodShadowMapPass`, `RenderHorizonShadowMapPass`, `DrawCloudShadowProjection`; zero steady-state `glGetError()` syncs, decision 161, G480). Peer-designed and reviewed with ChatGPT Sol and Claude Opus (`[APPROVE]` from both). Verified on `1.22.0` and `1.22.7` (`106,630` assertions, `0` failures, `0` Release warnings, `scripts/vanilla-shadow-check.py` passing all 25 patched vanilla shader variants + unseeded negative control). Owner-verified live on NVIDIA RTX 3060 Ti (driver `621.01`, VS `1.22.7`, GL Debug Mode ON, including `.reload shaders`: `0` `GL_INVALID_OPERATION` down from `11,901`, `0` errors/fallbacks, `6/6` seeded across all 12 links, **115–134 FPS** at 8,192-block reach; *"It seemed to run fine. Everything looked good."*).

## [0.5.4-dev.65] - 2026-12-11

Private test checkpoint `0.5.4-dev.65` (`9f9573a`), [Session 154](dev/sessions/SESSION_154.md): added optical-mean vertical cloud-top lighting reusing `tile.g`'s packed `deltaRGB` across ordered weather, `VH_CLOUDS_ONLY`, and an independently falling-back vanilla `cloudvolumetric.fsh` patch (`RainClouds.RainLiftPublished()` gate + `abs(d.y) < 1e-5` NaN guard) so storm undersides stay dark while upper sides and tops recover sunlit light (`25`-block slab `7.7% -> 92.3%`, `350`-block tower `0% -> 100%`; decision 160, G478); replaced `RainClouds`'s abrupt `0.50`/`0.20`/`0.55` onset floors with smooth zero-slope rain-intensity curves, proportional lift preserving vanilla cloud shape, a smooth thin-sky drizzle floor (`smax`), bilinear 4-corner rim feathering (including dry lip tiles), and cloud-parcel-keyed wind-drifting noise (`centre + gridOffset - WindTileOffset`), plus `.dlclouds` rain-lift status, clean-buffer `Fill` skip, and reload-resilient brightness history. Peer-designed and reviewed with Sol and Opus (`[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`106,502` assertions, `0` failures, `0` Release warnings, OpenGL `--volume` passing across ordered direct, grouped, clouds-only, and patched vanilla). Owner-played on RX 9070 XT (*"Looks good."*).

## [0.5.4-dev.64] - 2026-12-09

Private test checkpoint `0.5.4-dev.64` (`c1eb9d0`), [Session 154](dev/sessions/SESSION_154.md): darkened rain and hail clouds by up to `75%` at `100%` `Storm darkening` (`0..125%` dial range, `I^0.72` curve; snow linear `18%..22.5%`) while keeping distant rain at its exact dev.63 darkness via dual-track tile easing (`CloudTile.Brightness` on the `18%` reference, visible brightness eased per `CloudTile` identity across wind rolls, `deltaB` written to `TextureDataBuffer2.g`, darkened `TextureCol` + packed pre-fog `deltaRGB` in `tile.g` via optional `cloudmap.fsh` patch, unpacked in `lodprecipitationbody.fsh` with zero extra precipitation uniforms or fetches; decision 160, G477); locked in owner's `48 b/s` tuft fall and `50%` shaft weave defaults. Peer-reviewed (`[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`40,681` assertions, `0` failures, `0` Release warnings, OpenGL `--volume` max RGB drift `0.000171` across 66 cases, exact `0.0` black-night lift). Owner-played on RX 9070 XT.

## [0.5.4-dev.63] - 2026-12-09

Private test checkpoint `0.5.4-dev.63` (`108cb75`), [Session 154](dev/sessions/SESSION_154.md): replaced `clock * rate` with frame-by-frame phase accumulators (`StepRainAnimation`, zero slider-drag jumps, clean pause freeze), added livelier `19 s / 14.2 s` rain eddies (`RainEddySpeed` `0..300%`) and zero-extra-fetch interior broad-shaft lateral weaving (`RainShaftWeave` `0..200%`, `wetCover > 0.95 && below > 24`, coherent woven coordinate `sw`), raised `Rain tuft fall` cap to `128 b/s`, defaulted `Rain tuft bend` to `150%` (with fold and non-rising caps), and converted all 7 Developer > Clouds `CloudDials` to the 2-column layout (decision 159, G476). Peer-reviewed (`[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`39,948` assertions, `0` failures, `0` Release warnings, OpenGL `--volume`). Owner-played on RX 9070 XT.

## [0.5.4-dev.62] - 2026-12-09

Private test checkpoint `0.5.4-dev.62` (`db3719a`), [Session 154](dev/sessions/SESSION_154.md): switched distant rain slant from `GlobalConstants.CurrentWindSpeedClient` (synthetic 3-term foliage wobble) to steady unsheltered sky wind via `BlockAccessor.GetWindSpeedAt` with near-calm smoothing and `StepRainSlant` (`tau = 4.0 s`), added isotropic 4×-stretched falling rain tufts in `lodprecipitationbody.fsh` (`textureLod(rainFoldNoise, ..., max(0.0, lod - 2.0)).b`, exact color and mean density), and exposed `Rain tufts`, `Rain tuft fall`, and `Rain tuft bend` on Developer > Clouds and `.dlclouds` (decision 159, G475–G476). Peer-reviewed (`[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`39,750` assertions, `0` failures, OpenGL `--volume`). Owner-played on RX 9070 XT (`.dlframe 10 gpu`: `208.8 FPS`, `dl:ordered-weather = 0.596 ms`).

## [0.5.4-dev.61] - 2026-12-09

Private test checkpoint `0.5.4-dev.61` (`47cbb8b`), [Session 154](dev/sessions/SESSION_154.md): fixed undulating low-sun 3D tree shadows by tagging standing textured tree/bush leaf diagonals with bit 12 (`LodPackedQuadFormat`, `LodMesher`) rendered as camera-independent vertical depth quads in `lodshadowmap.vsh`, locking baked sun direction on dirty section and camera-recenter rebuilds (`LodShadowMapMath.ChooseBuildSun`, `HorizonSunDiscMath`, `SunLocked` in `.dlshadows probe`), adding `2°` and `8°` OpenGL depth-FBO fixtures in `scripts/vanilla-shadow-check.py`, and cleaning up 5 pre-existing test-fixture warnings (decision 158, G474). Owner-played on RX 9070 XT (*"Yup, everything was fine"*; dense forest + rain `.dlframe 10 gpu`: `187.6 FPS`, `0.001 ms/frame` amortized 3D shadow rebuild).

## [0.5.4-dev.60] - 2026-12-09

Private test checkpoint `0.5.4-dev.60` (`d5efa88`), [Session 153](dev/sessions/SESSION_153.md): fixed the sunrise dead zone (`~1.5°–4.5°`) for 3D and fine tree/house/small-object shadows (`LowSunShadowMath.Lod3dShadowSun`, `LodShadowMapMath.BuildMatrices(..., minSunY)`, `lodShadowLowSunMode` immediate rebuild, and `vhLowSun3d` setting `vhSun3dFade = 1.0` and removing the `0.015..0.03` fine-shadow choke across vanilla world shaders and `lodsurfacefinish.fsh`, preserving exact legacy behavior when off; decision 155, G473); added zero-allocation `.dlshadows probe` (`LodTerrainRenderer.ShadowProbe.cs`) reporting live sun/moon light, fog penalty, ambient hold, cascade state, and 3D LOD shadow outcome. 3-AI audited and reviewed (`[APPROVE]`). Verified on `1.22.0` and `1.22.7` (`35,987` assertions, `0` failures, `0` Release warnings, `23` patched shaders / `182` fixtures, `seam-fog-cloud-check.py`, `rain-curtain-check.py --volume`). Owner-played on RX 9070 XT (*"It looked good, mostly."*).

## [0.5.4-dev.59] - 2026-12-08

Private test checkpoint `0.5.4-dev.59` (`aa2254f`), [Session 153](dev/sessions/SESSION_153.md): kept daytime vanilla shadow passes live during camera-local rain when Far Clouds steady-weather lighting is active (even with Low-Sun Shadows off/0%), holding only `AmbientManager.DropShadowIntensity` across shadow cascades while subtracting `serverambient` fog and preserving stale-map guards; unified dawn/dusk steady-weather restoration and cloud shadow fade on `LowSunShadowMath.EmergenceRamp` (`-2.25°..+1.5°`, warming cloud projection at `-3°`) across C#, cached LOD, and seam fog, with `vhCloudWeatherLoss` capping cloud-covered rain pixels at their original rain darkness (decision 157, G472); noted optional future Far-Clouds-OFF rain decoupling in `dev/TODO.md`. Verified on `1.22.0` and `1.22.7`.

## [0.5.4-dev.58] - 2026-12-08

Private test checkpoint `0.5.4-dev.58` (`7afb0c8`), [Session 153](dev/sessions/SESSION_153.md): replaced `dev.57`'s 4-knot horizon penumbra bake with a compact single-layer `1024×1024` `RGBA16` two-blocker `(H1, d1, H2, d2) / 4096` Horizon Mountain Shadow Map (`HorizonSunDiscMath`, `lodhorizonshadow.fsh`) and analytical level `2.5°` square sun-disc transmittance matching Vintage Story's `sun.png` bright core across the `0..3.5°` slider range (zero rebakes on elevation/slider changes, locked shader decode mode via `UniformRadiusDeg`, exact `dev.56` `r = 0` parity; decision 156, G471). Verified on `1.22.0` and `1.22.7`.

## [0.5.4-dev.57] - 2026-12-08

Private test checkpoint `0.5.4-dev.57` (`b23aef8`), [Session 153](dev/sessions/SESSION_153.md): added distant-ridge sun-disc angular penumbra (initial 4-knot `Texture2DArray` bake, replaced in `dev.58`) with persisted Developer > Shadows `Sun-disc softness` slider (`SunDiscSoftnessDeg`) and clean session-override preview/save/cancel behavior; migrated all shadow chat commands from `.dlclouds` to `.dlshadows` with updated tooltips, diagnostics, and `.dlclouds` redirect (decision 156). Verified on `1.22.0` and `1.22.7`.

## [0.5.4-dev.56] - 2026-12-08

Private test checkpoint `0.5.4-dev.56` (`962980f`), [Session 153](dev/sessions/SESSION_153.md): refined low-sun shadow emergence to a gentler `-2.25°..+1.5°` `EmergenceRamp` on `ApparentSunY` with a `+1.5°` clamped shadow-casting elevation and `-3°..-2.25°` direction lead-in; scoped calendar sun swaps strictly to vanilla shadow passes while driving cached terrain, seam fog, and the Horizon Mountain Shadow Map via separate `vhShadowSunPos` and `vhFarShadowFade` uniforms; added continuous `1.72°` missing-horizon fallback and preserved exact `0.5.4-dev.54` parity when low-sun shadows are off or `0%` (decision 155, G470). Verified on `1.22.0` and `1.22.7`.

## [0.5.4-dev.55] - 2026-12-08

Private test checkpoint `0.5.4-dev.55` (`c27a2d4`), [Session 153](dev/sessions/SESSION_153.md): kept drop shadows visible near sunrise and sunset via `LowSunShadowMath`, Developer > Shadows `LowSunShadows` dial (default `80%`), pass-scoped `AmbientManager.DropShadowIntensity` hold (`0.02`) across vanilla shadow cascades, and 3-state `vhLowSunFloor` stale-cascade guard (`-1`) in patched vanilla world shaders (decision 155, G470). Verified on `1.22.0` and `1.22.7`.

## [0.5.4-dev.54] - 2026-12-06

Private test checkpoint `0.5.4-dev.54` (`997710b`), [Session 152](dev/sessions/SESSION_152.md): switched `waterIndirectBuilder` from run-preserving (`preserveOrder: true`) to page-pair bucketing (`preserveOrder: false`, G468) and raised water arena pages to `16 MiB` vertex / `8 MiB` index (same `48 MiB` committed, half as many pages), collapsing live multi-page streamed water draws from **121–131 batches/pass down to 2 batches/pass**; surfaced `DescribeWaterIndirectSummary()` directly in bare `.dlwater` and `.dlwater indirect` chat replies. Verified on `1.22.0` and `1.22.7` (`35,381` assertions, `0` failures, `0` Release warnings). Owner-tested `.dlframe 10 gpu` on RX 9070 XT (`dev.52` → `dev.54`): `vh:water:draw` **-72% to -75%** (`0.209 → 0.052 ms`), `vh:waterdepth:draw` **-54% to -60%** (`0.126 → 0.056 ms`), `vh:lod opaque:collect` **-31% to -36%** (`0.157 → 0.100 ms`), total `vh:*` CPU **-26% to -28%** (`1.056 → 0.765 ms`), cave **392/396 → 411/411 FPS** (even with vanilla `stage:ShadowFar` active on a lighter night).

## [0.5.4-dev.53] - 2026-12-06

Private test checkpoint `0.5.4-dev.53` (`7056d5c`), [Session 152](dev/sessions/SESSION_152.md): moved cached water depth (`lodwaterdepthindirect.*`) and OIT (`lodwateroitindirect.*`) onto a single-region expanded `LodGpuGeometryMirror` + indirect multi-draw path (`vhRecordMask.zw` for `vhStandInQuarters` and IEEE-754 `vhOceanity`, live `.dlwater indirect on|off` A/B retaining `MeshRef`s, isolated water-mirror staging with bounded `MaxTransientMirrorRetries` retry so terrain publication is never vetoed, frame-scoped `waterDepthTransientMissingThisFrame` handoff, and hardened draw-backend error propagation); gated `SectionOceanity` to exact wave reach (`vertexwarp.vsh` zero-warp proof) with direct `GetMapRegion`, 250 ms per-region cooldown, and split miss counters (`1.22–1.38M` misses -> `0`); cached opaque mask/seam (`LodOpaqueMaskSeamCache` + `VanillaSeamDistanceField.BuildGeneration`), open edges (`LodWorld.HasDataRevision`), and single `liveMeshStats` lookup (`lastSectionStatsCaptured`) (decision 154, G467, G469). 3-AI designed and reviewed (unanimous `[APPROVE]` from Opus & Sol across 6 rounds). Verified on `1.22.0` and `1.22.7` (`35,388` assertions, `0` failures, `0` Release warnings), `scripts/frost-shader-check.py` (17 shaders, 69 GPU fixtures), and bit-exact AMD OpenGL depth + 6-MRT OIT parity (`max_diff = 0.0`). Owner-verified visually (*"Water looks the same"*); live captures exposed multi-page batch splitting (`121–131b`), fixed in `dev.54`.

## [0.5.4-dev.52] - 2026-12-06

Private test checkpoint `0.5.4-dev.52` (`72f536a`), [Session 151](dev/sessions/SESSION_151.md): restructured `LodGpuIndirectBuilder` to store per-section metadata once and encode/copy each 64 B `LodGpuSectionRecord` once per section instead of per cluster, hoisted `OpaqueClassifyContext` (preserving `double` handoff precision), unified water depth/OIT/legacy passes on zero-alloc `LodWaterDrawCache` (live per-pass camera and cull radii, lazy post-cull oceanity and open-edge lookups, `waterMeshesVersion` safety guard), added `#define VH_WATER_DEPTH 1` to `lodwaterdepth.vsh` (cutting AMD active uniforms `74 -> 39` with bit-exact OpenGL depth parity and a link-time active-uniform guard with visible fallback), removed per-frame scratch allocations in water depth/resolve/`ApplyFrameUniforms`, and added capture-gated CPU sub-timers (`LodHitchMarks.EnterCapturePart`, isolated from the 3D LOD shadow-map drawer) plus `.dlframe` `waterDiagnostics` (decision 153, G465–G466). 3-AI designed and reviewed (unanimous `[APPROVE]` from Opus & Sol). Verified on `1.22.0` (`34,708` assertions) and `1.22.7` (`34,692` assertions, Release `0` warnings) plus bit-exact OpenGL water-depth parity (`waving=0/1`). Owner-tested paired `.dlframe 10 gpu` on RX 9070 XT: surface **305.1 → 364.4 FPS** (+19.4%), cave **321.7 → 391.8 FPS** (+21.8%), cave wall **322.3 → 396.2 FPS** (+22.9%), looking down **619.0 → 630.3 FPS** (+1.8%).

## [0.5.4-dev.51] - 2026-12-06

Private test checkpoint `0.5.4-dev.51` (`0b91e26`), [Session 151](dev/sessions/SESSION_151.md): gated vanilla lightning ground flashes (`vhGroundFlash` in `VanillaShadowShaderPatcher.cs`) by squared sky exposure computed after `dFdx`/`dFdy` (fail-open on degenerate ramps), added a hue-preserving albedo peak cap eliminating 24–30× cave torch blowout, switched bolt height-map occlusion lookup to `textureLod(..., 0.0)`, added eye-level dimension-aware `UpdatePlayerSkyExposure` (`StormLightning.cs`, `LodTerrainRenderer.Lightning.cs`) scaling `SceneBrightness`/`FogBrightness` in `SetSkyGlow` while preserving `CloudBrightness`, bound `vhCameraY` for all active vanilla flashes, and added zero-alloc `BindVanillaWorldWithRollback<TState>` (`LodTerrainRenderer.VanillaShadows.cs`) (decision 152, G464). 3-AI designed and reviewed (unanimous `[APPROVE]` from Opus & Sol across 5 rounds). Verified with `34,380` assertions (`0` failures), 16 new OpenGL `vhGroundFlash` pixel fixtures (`scripts/vanilla-shadow-check.py`), `lightning-glow-check.py`, `lightning-bolt-cloud-check.py`, and `rain-curtain-check.py --volume` on both `1.22.0` and `1.22.7`, Release `0` warnings. Owner-verified in game (*"lightning looks good now"*).

## [0.5.4-dev.50] - 2026-12-06

Private test checkpoint `0.5.4-dev.50` (`96095af`), [Session 150](dev/sessions/SESSION_150.md): bit-exact ~3× scalar `perm()` ALU reduction for inner L0 seam pattern sync (`vhVanillaNoiseHalfInt3`, `vhVanillaNoiseSharedCell3`, `vec3` `vhVanillaNoiseInt3`, and `vhValueNoiseFast` in `lodfragmentinputs.fsh` and `lodsurfacecolor.fsh`, preserving the full seam band with zero visual change). Verified bit-exact (`u_err = 0.00`, `v_err = 0.00`) across `69` GPU pixel fixtures (`scripts/frost-shader-check.py`), `34,355` C# assertions, and `1,792` twig cases on both `1.22.0` and `1.22.7`, Release `0` warnings. Paired `.dlframe 10 gpu` A/B on RX 9070 XT: `+0.103 ms` at 32 vd (−41% vs `dev.49`'s `+0.174 ms`) and **`+0.035 ms`** at 256 vd (`302.5` vs `304.1 FPS`, `0.000 ms` outer/L1–L6).

## [0.5.4-dev.49] - 2026-12-06

Private test checkpoints `0.5.4-dev.48` (`36d8556`) and `0.5.4-dev.49` (`35f9e3d`), [Session 150](dev/sessions/SESSION_150.md): exact vanilla seam pattern sync for frosted ground and all-season grass/foliage inside the inner L0 seam band (`#ifndef VH_NO_SEAM`, `vhInSeamBand` covering the first cache-owned cell even at `.dlband width 8, inner 0`), evaluating vanilla's 3-corner fixed-diagonal `(v0, v2)` triangle `valuenoise` on `worldPos - playerReferencePos` with 4x `vhVanillaNoiseInt3` fast path and analytic `textureGrad` against a per-page mipmapped `128 × (16 * pages)` seasonal atlas (`seasonMipSampler` matching vanilla's `GL_NEAREST_MIPMAP_LINEAR` + `GL_LINEAR`), version-gated binding + 1 s retry cooldown, and live `.dltint vanilla [on|off]` A/B switch (decision 151, G462–G463). `dev.49` fixed the AMD mipmap-incompleteness black-seam bug caught on `dev.48` play-test by uploading levels `0..maxMip` uniformly with `PixelInternalFormat.Rgba8` (`UploadSeasonAtlas`). 3-AI designed and reviewed (unanimous `[APPROVE]` from Opus & Sol through Round 5). Verified on `1.22.0` and `1.22.7` (`34,355` assertions, `15/15` OpenGL shaders + `66/66` GPU fixtures, `1,792` twig cases, `0` warnings). Owner-verified on RX 9070 XT across summer, autumn, and winter (*"At 32 render distance, I literally cannot tell where vanilla ends and LOD begins"* / *"winter and autumn... all absolutely perfect"*); paired `.dlframe 10 gpu` A/B measured `+0.174 ms` in `vh:opaque pass1 color cutout` (`0.000 ms` in outer L0 and L1–L6).

## [0.5.4-dev.47] - 2026-12-06

Private test checkpoints `0.5.4-dev.46` (`6669248`) and `0.5.4-dev.47` (`231b50c`, `b4d3cbe`), [Session 150](dev/sessions/SESSION_150.md): Stage A (`dev.46`, decision 149) textured LOD snow tops from vanilla's live 6-alternate `game:snowlayer-1` slot (`y + 1` alternate hash + exact row-2 albedo mean) and matched vanilla frost contrast via unclamped mapped frost + `vhValueNoiseLinear`. Stage B + C (`dev.47`, decision 150, G460–G461) upgraded server snow refresh to nearest-player region buckets with shared load allowance, calendar-jump priority reset, canary lifecycle, and 30 s cooldown/3-retry fairness (`LodSnowRefreshScheduler`, `LodSavegameSweep`), and added an independent budgeted 128×128 `LodSnowField` (unit 27) simulating vanilla snow accumulation over `[-1, 8.6]`, zero-VRAM per-face `SnowableCapBit`/`ObservedCapBit` Top cap tags, observation-upgrade mesh dirtying, L0 4-quadrant walk-away holds with delayed pre-settle spawn-ring stamping, and immediate `/time set` flip. 3-AI designed and reviewed (unanimous `[APPROVE]` from Opus & Sol across 8 review rounds). Verified on `1.22.0` and `1.22.7` (`34,326` assertions, `15/15` shaders + `46/46` GPU fixtures, `1,792` twig cases, `0` warnings).

## [0.5.4-dev.45] - 2026-12-06

Private test checkpoint `0.5.4-dev.45` (`5eefa16`), [Session 150](dev/sessions/SESSION_150.md): mapped frost now blends a local copy of `tint` toward white before albedo multiplication (`lodsurfacecolor.fsh`), removing the post-multiply `frostedTint / max(tint, vec3(0.02))` division (`lodterrainbody.fsh`) that left zero-blue birch/autumn seasonal rows yellow-green and over-brightened untinted `vhCob` overlays (decision 147, G457); reserved static `SlotFrostableUnmapped = 1` (`FirstDynamicSlot = 2`) with unified packed/unpacked vanilla luminance frost (`vec2(rawAlpha, signed alpha * w)` on unpacked) for mapless frostable blocks (crops, dead crops, fruit wood/twigs/deciduous blossoms, bamboo, mushrooms, wild bamboo shoots, croton, rafflesia; G459); preserved `Frostable` and `Leaves` material identity across `BlockWithColorMaps`, `ColorMapCarrier`, `fruitLooks`, and `LodTintRegistry.slotByMaps` (decision 148, G458); shared `LodFruitTrees.VariantOf(BlockEntity?)`, `ResolveFruitBark`, and `ComposeFruitFoliageLook` so `.dltint` is read-only and cold-cache accurate for fruit trees; cleared baked expanded snow's tint slot in `LodMesher.AddVert`. 3-AI designed and reviewed (Antigravity, Opus, Sol; both `[APPROVE]`). Verified with `34,062` fast-check assertions (`0` failures), `scripts/frost-shader-check.py` (`15` terrain/water OpenGL programs + `14` GPU pixel fixtures), and `scripts/twig-shader-check.py` (`1,792` cases) on both `1.22.0` and `1.22.7`, Release build `0` warnings; owner-verified visually ("It all looked good!").

## [0.5.4-dev.44] - 2026-12-05

Private test checkpoint `0.5.4-dev.44` (`fad35d9`), [Session 150](dev/sessions/SESSION_150.md): fixed sliding ghost shadows on vanilla ground during rain, fog, or dusk when `DropShadowIntensity <= 0.01` causes Vintage Story to skip rendering and clearing `shadowMapFar`/`shadowMapNear` (decision 146, G456). Added `ShadowFarDone`/`ShadowNearDone` completion witnesses (stage order `1.1`) and `VanillaShadowLiveCascades` (`0`/`1`/`2`) in `LodTerrainRenderer.VanillaShadows.cs`, branched `getBrightnessFromShadowMap()` in `VanillaShadowShaderPatcher.cs` ahead of the 9–18 stale shadow-map texture reads to zero stale map coverage and hand off to our live 3D LOD shadow map and fallbacks while keeping daylight boost and reflections weather-free, and hardened `BindVanillaWorldShadows` to fail open to stock on bind errors. 3-AI designed and reviewed (Antigravity, Opus, Sol; both `[APPROVE]`). Verified with `34,018` fast-check assertions (`0` failures) and `scripts/vanilla-shadow-check.py` (`23` patched shaders + `73` OpenGL GPU fixtures) on both `1.22.0` and `1.22.7`, Release build `0` warnings.

## [0.5.4-dev.43] - 2026-12-05

Private test checkpoint `0.5.4-dev.43` (`fe6799b`), [Session 149](dev/sessions/SESSION_149.md): dev.42 recorded no sighting in play, because the columns a capture read were taken after `ReplaceColumns` emptied every unchanged one, so a capture of trees already cached reported none (G454); they are now taken before it. `LodSeenDays.Sight` weighs a capture's day against the calendar as it is applied (keeps a later day for shared runs, never dates after the calendar), and the loaded refresh follows a clock turned back (G455). `UnchangedRecapture` drives the apply step through a fake API. 33,980 assertions, 0 failures on `1.22.0` and `1.22.7`; reviewed with Sol over four rounds; owner-played: the problem trees look right after a visit, and his `SeenDay` table held 10 sightings.

## [0.5.4-dev.42] - 2026-12-05

Private test checkpoints `0.5.4-dev.35` (`ee58101`) to `dev.42` (`a9d4bd3`), [Session 149](dev/sessions/SESSION_149.md): bare and dead fruit tree crowns as the game's twig cards (`LodFruitTwigs`, `twigs:` variants, `vhTwigVertex`, decision 140), wood axis variants and bar/pole boxes (decision 141), blossoms from `largeblossom` (decision 142), server freshness (`FruitTreeStateWatch`, fingerprint over fruit foliage, decision 143), the season display (`LodFruitSeason`, `LodFruitSeasonView`, `ISeasonalLooks`, decision 144), the `VH_PACKED` guard that restored cached terrain (dev.41, G446), and sightings that keep a tree as seen when its chunk is let go (`LodSeenDays`, `LodSightings`, `SeenDay` table, `LodColumnQueue`, decision 145). 33,965 assertions, 0 failures on `1.22.0` and `1.22.7`.

## [0.5.4-dev.34] - 2026-12-04

Private test checkpoints `0.5.4-dev.33` (`02ddc3f`) and `dev.34` (`604e11f`): transparent `game:lakeice` joins decision 127's colour rule (`LodBlockPolicy.IsSeeThroughIce`, 149/255 coverage, decision 136; the glacier seam rule stays glacier-only); fruit tree wood carries `species:plain|dead` palette variants from `BlockEntityFruitTreePart.TreeType` and draws its species' `bark.png` mean and band texture, aged bark when dead, every species' bark averaged when unknown (`FruitWoodLook`, decision 137, G437); servers store that average on wood variants for older clients (`ServerVariantLook`, G438), barks reserved in the `CollectTextures` prefix (G343), canopy cut-off carried across touching wood runs with a bounded walk (G441), fruit looks cleared with the texture registry (G440), and imported sections keep fruit tree variant colours (`RecolorForeignPalette`, G439). Verified with `33,604` fast-check assertions (`0` failures on `1.22.0` and `1.22.7`); reviewed with Sol over five rounds; unplayed. [Session 148](dev/sessions/SESSION_148.md).

## [0.5.4-dev.32] - 2026-12-04

Private test checkpoints `0.5.4-dev.31` (`cd750d8`) and `dev.32` (`cd85eb6`): `LodPreviewAdmission` replaces `LodGenerationStallWatch` (silence on owed requests pauses admission for a 30 s cooldown doubled per failed recovery check, capped at 10 min and forgiven after 5 min open; one `TestMapChunkExists` at the player's column proves life; no chat; decision 138, G442, G445); `LodPreviewQueue` attempt identity, 5-minute expiry with an existence re-check and one retry, claim and `attempted` released on every drop (G444); accelerator fallbacks, retries and held re-checks as gated deferred probes; FIFO drop inference (`TakeDropped`, three quick drops one failure, one delayed re-check while demanded) and coastline refinements in their own lowest-priority queue (decision 139, G443). Verified with fast checks (`0` failures on `1.22.0` and `1.22.7`); designed and reviewed with Sol and an independent Opus review; unplayed. [Session 147](dev/sessions/SESSION_147.md).

## [0.5.4-dev.30] - 2026-12-03

Private test checkpoints `0.5.4-dev.27` (`470749f`), `dev.28` (`aec33c2`), `dev.29` (`1822a0c`) and `dev.30` (`2fdeaa0`): the game's named-shader table grows before any registration overflows it (`ShaderTableGrowth`, `.dlshaderslots`, `ShaderTableChecks`, decision 133); level-0 sub-blocks with the box number in a field the face never reads for position (`LodSubBlockProfiles`, `lodsubblock.vsh`, `.dlsubblocks`, `SubBlockChecks`, `subblockfield`, decision 134; +0.79% quads); the sub-block table as a `switch` instead of const arrays that cost AMD scratch memory per vertex (dev.29); packed camera-side tests measured from the eye (`vhEyeOffset`, decision 135). Verified with `33,533` fast-check assertions (`0` failures on `1.22.0` and `1.22.7`); all four owner-played. [Session 146](dev/sessions/SESSION_146.md)

## [0.5.4-dev.26] - 2026-12-03

Private test checkpoints `0.5.4-dev.24` (`c985a5e`), `dev.25` (`951b7bd`) and `dev.26` (`181ea2e`): chunk-plane slab cover and floors with cave fill handled by cell (decision 130, +0.61% quads); slabs under liquid recovered from the cell's solid layer, tiled cubes' pieces in the alternate pool with the engine's selector (`scripts/tile-selector-check.py`, decision 132); waterline slabs kept with a `wet:<liquid code>` palette variant in the existing variant tail (`LodWetSlab`, `WetSlabChecks`, decision 131). Verified with `33,399` fast-check assertions (`0` failures on `1.22.0` and `1.22.7`); dev.24-dev.26 owner-played. [Session 146](dev/sessions/SESSION_146.md)

## [0.5.4-dev.23] - 2026-12-02

Private test checkpoints `0.5.4-dev.21` (`82fc3cf`), `dev.22` (`1c7fa47`) and `dev.23` (`64c961f`): see-through glacier ice coloured at its texture's opacity, selected by code (two vanilla blocks and a slab mod's half block) or one plain game glacier texture on every face; cached light from `applyLight`'s closed form with the level-0 grey and `scripts/sky-light-check.py`; level-0 glacier seam faces on 32-block chunk planes, cave-filled cells asked by cell (`GlacierSeamChecks`, `glacierfield`). Verified with `33,244` fast-check assertions (`0` failures on `1.22.0` and `1.22.7`); dev.22 owner-played, dev.23 unplayed. [Session 146](dev/sessions/SESSION_146.md)

## [0.5.4-dev.20] - 2026-12-02

Private test checkpoint (`f6b57b3`) fixing vertical hillside terrain seam holes at zero overlap: Harmony chunk-bounds unification across `ChunkRenderer.AddTesselatedChunk` and `TesselatedChunk.MergeIfEqual` (`.dlexact spherepatch [on|off]`), tri-state full-pool `ReadDrawBounds` (`Unavailable | Exact | Split`), `DrawsGround` LOD 1 range gating, same-frame `Before/0.994` upload refreshes, ground-only `edgeY` chunk-plane check in `lodownershiptest.fsh`, and `±1 X/Z` halo + ready-air-cell gating in `CanSkipSectionByPublishedMask`. Verified with `33,089` fast-check assertions (`0` failures on `1.22.0` and `1.22.7`) and 14-variant OpenGL shader/pixel checks; owner-verified visually on RX 9070 XT (no visible holes; non-zero `.dlexact audit` `overOwned` counts logged for follow-up). [Session 145](dev/sessions/SESSION_145.md)

## [0.5.4-dev.19] - 2026-12-02

Private test checkpoints (`0.5.4-dev.1` `8d1ceac` through `0.5.4-dev.19` `e64004c`) delivering the multi-phase performance overhaul (GPU VRAM/upload/GL-overhead cuts, SQLite decompression unlock, incremental readiness resync, shadow stagger, bucketed seam-fog texture pool, flat `byte[]` seam mask), VTML chat-freeze fix (`dev.8`), native `libzstd` SoA delta blob format 5 with `0.5.3` assist transcoding (`dev.11`), lossless ordered-weather group skipping and refined `10*k + 0.25*k^2` rain lattice (`dev.10`, `dev.12`, `dev.15`, `dev.18`), top-down 3D shadow map quadtree selector (`dev.18`), and the dual-channel `RG16` Horizon Shadow Map unbiased `G` crest + far away-wall self-shadowing fix for upper-mountain shadows past `400..480` blocks (`dev.19`). Verified with `33,047` fast-check assertions (0 failures on `1.22.0` and `1.22.7`) and all 5 OpenGL GPU suites; live-verified on RTX 3060 Ti (`dev.7`–`dev.11`) and RX 9070 XT (`dev.17`–`dev.19`). [Session 144](dev/sessions/SESSION_144.md)

## [0.5.3] - 2026-11-24

**Distant clouds, rain, snow, hail, lightning, unified mountain and cloud shadows, seamless ground and
lakebed textures, and major opaque terrain GPU speedups.** 0.5.3 is the owner-played `0.5.3-dev.110`
renumbered, played on AMD (RX 9070 XT) and NVIDIA (RTX 3060 Ti); only the two version stamps differ.
The fast checks pass with 0 failures on game 1.22.0 and 1.22.7 (28,869 assertions). The development
entries below record the detail of each step.

**Game versions.** Declares Vintage Story 1.22.0, compiled against 1.22.7, briefly tested on 1.22.0, and
intended for 1.22.5 and later.

**New: Far Clouds and distant weather (rain, snow and hail).**
- Volumetric clouds now extend past vanilla's sky out to the **Clouds** handle on the Thresholds scale (up
  to 5,000 blocks), following each distant region's climate and rain fronts (with optional server-assisted
  far climate).
- One distance-ordered volumetric weather pass draws moving rain, snow and hail beneath storm clouds,
  leaning downwind with sky wind, with organic feathered edges and a smooth handoff to vanilla's nearby
  particles. Precipitation strengthens storm-cloud coverage, thickness and darkening.
- Distant ground reacts to far weather: darkening under rain and lightening under snow and hail
  (**Developer > Haze**, `.dlclouds wetground|snowground|hailground`).
- Separate **Clouds** and **Rain** reach handles sit on the Thresholds scale; clouds can extend over
  Farseer while falling precipitation stays masked over silhouettes.

**New: Distant lightning and thunder.**
- Thunderstorms flash out to the horizon wherever the game has warm, heavy rain, synchronized across
  players. Flashes illuminate their cloud from inside and light the rain below.
- Beyond vanilla's weather range, some strokes strike the ground as jagged branching bolts hidden behind
  nearer hills and clouds, with a bright sphere where each bolt enters its cloud underside (for vanilla's
  own bolts as well).
- Delayed, distance-attenuated thunder plays using the game's own recordings; in the dark, lightning casts
  faint sky glow and slope-facing, hill-shadowed ground glow across both vanilla and distant terrain.
- Full switch and dial suite under **Developer > Lightning** (`.dlclouds lightning on|off|test`).

**New: Unified cloud and mountain/terrain shadows.**
- Projected cloud shadows, a cached 2048x2048 3D sun-space LOD shadow map (real 3D trees, cliffs and
  buildings), and a pre-baked 1-tap 1024x1024 bare-earth Horizon Mountain Shadow Map (out to 2.56 km) now
  run directly inside both cached LOD shaders and all seven vanilla world shaders (ground, topsoil, glass,
  water, entities and block objects) using the same `min()` shadow rule — eliminating double-darkening and
  seam steps.
- When per-pixel cloud shadows are active, stepping into a localized vanilla rain shower no longer darkens
  neighboring sunlit valleys or washes out distant mountain shadows.
- **Shadow face contrast:** Inside both cloud shadows and mountain/terrain shadows, block tops stay brighter
  than vertical walls with subtle north/south vs east/west separation so blocks keep their depth instead of
  blending into a flat sheet. Sunlit surfaces are untouched, and vanilla and cached terrain use the exact
  same formula across the seam (**Shadow face contrast** dial, 65% default, `.dlclouds shadowcontrast`).
- **Distance haze** softens far valleys toward the horizon air colour from vanilla's edge outward, thinner
  at high altitude (**Developer > Haze**).

**Seamlessly matched ground textures, lakebeds and seam fog.**
- Distant ground at the vanilla edge now wears the game's own textures at vanilla sharpness with matching
  per-position alternates, sand/gravel rotations and mirrored grass tops; per-block speckle defaults off.
- Submerged lakebeds and sea floors keep their textures and match vanilla's underwater light and depth
  darkening (water clarity now defaults to 0, with a one-time reset of saved clarity).
- Fixed cached water vanishing chunk-by-chunk at the handoff under rain or streaking through thin cloud,
  and healed the vanilla-to-LOD water-murk junction.
- **Seam fog** now sits behind clouds (hidden by clouds when viewed from above), takes the ground's cloud
  and mountain shade (**Terrain shade** dial, 100% default), keeps temporal reprojection memory to stop
  edge shimmer and slope striations, and costs roughly a third less via sparse half-ray tile marching.

**Major rendering performance and GPU fixes.**
- **Two-pass temporal HZB occlusion culling** replaces the fixed 512-block split so mountains and hills at
  any distance cull hidden terrain behind them with same-frame disocclusion rescue and zero pop-in.
- **Opaque LOD GPU optimizations (Waves 1 & 2):** packed opaque Z-prepass with post-Early-Z climate/tint
  shading, outer-L0 foliage thinning, single-pass pure-solid L1+ shaders (`SolidDepthPrepass = false`) with
  dead water code and unused varyings stripped, lean `VH_NO_SEAM` Outer-L0 tier with exact per-cell
  mask/seam classification, 1-tap hardware bilinear lookups for water/climate/weather, a 64x64x64 3D
  hardware value-noise LUT, and a dedicated lightweight `lodweatherresolve` upsampler with baked 3D rain
  curtain volume.
- **Fixed NVIDIA cached grass flicker:** snapped flat-face plane coordinates before fragment seasonal and
  rainfall lookups (and 32-block chunk-Y ownership) to stop NVIDIA-only two-tone autumn grass shimmering.

**Settings window and Developer tabs.**
- **General** now arranges its 15 switches in three columns under short names, adding **Clouds**, **Rain**
  and **Shadows** switches; presets (Performance, Balanced, Quality, Max) configure all three and Far Clouds
  defaults on in a fresh install.
- Refined the **Thresholds** distance bar with uniform font, box height and comma-formatted distances across
  all handles, wider breathing room above and below the bar, and a true blue rain-drop icon.
- Added a dedicated **Developer > Shadows** tab (`.dlconfig shadows`) for cloud and terrain shadow switches
  and dials (including **Shadow face contrast**), removed the bottom status text dump from **Developer >
  Clouds**, and shortened **Farseer look** to **Farseer**.
- The terrain import notice now has a saved **Don't Show Again** option, and `.dlframe` posts a chat
  completion notice when a capture finishes saving.

## [0.5.3-dev.110] - 2026-11-24

Private test checkpoints adding overhead sky-dome shadow face contrast across cloud and terrain shadows on
both vanilla and cached terrain (`dev.109`, `4c9c387`, with a dedicated `Developer > Shadows` tab) and
polishing the settings window (`dev.110`, `9901c7c`: wider threshold-bar spacing, uniform handle text and
comma formatting, blue rain-drop icon bypassing Vintage Story's `SvgLoader` R/B swap, `Farseer` tab rename,
and removal of the `Clouds` bottom status text dump). Owner-played and promoted to `0.5.3`.
[Session 143](dev/sessions/SESSION_143.md)

## [0.5.3-dev.108] - 2026-11-24

Private test checkpoint fixing NVIDIA-only two-tone flickering shimmer on cached grass blocks (`ae5030b`):
snapped flat-face plane coordinates before fragment seasonal/rainfall lookups and 32-block chunk-Y
ownership. Owner-verified on NVIDIA RTX 3060 Ti. [Session 142](dev/sessions/SESSION_142.md)

## [0.5.3-dev.107] - 2026-11-24

Private test checkpoints (`dev.102`–`dev.107`, `45e1e85`) delivering Wave 2 opaque LOD GPU optimizations
(`-26.5%` opaque LOD GPU time on top of Wave 1 on RX 9070 XT): single-pass pure-solid L1+, dead
water/varying stripping, lean `VH_NO_SEAM` Outer-L0 tier with exact per-cell mask/seam classification,
64x64x64 3D hardware value-noise LUT, and `.dlframe` chat completion notice.
[Session 141](dev/sessions/SESSION_141.md)

## [0.5.3-dev.101] - 2026-11-23

Private test checkpoint reworking General: three columns of switches under short names with new Clouds, Rain and Shadows
switches, one-line level boxes on the distance bar, presets that set clouds, rain and shadows, and a version label that
fits. Not yet seen in game. [Session 140](dev/sessions/SESSION_140.md)

## [0.5.3-dev.100] - 2026-11-23

Private test checkpoint putting the seam fog behind clouds and in their shade (dev.99-dev.100): cloud between the camera and
the fog hides it, measured as the cloud pass measures it (dev.99; owner: "Excellent"), and the fog takes the ground's cloud
and mountain shade at its average depth, with a Terrain shade dial (dev.100; owner: no performance hit, "It looks great").
[Session 139](dev/sessions/SESSION_139.md)

## [0.5.3-dev.98] - 2026-11-23

Private test checkpoint bringing distant lightning's bolts and clouds into agreement (dev.96-dev.98): the cloud a bolt
hangs from stays lit for the bolt's life (dev.96; owner: "Much better"), a bright ball of light where the bolt enters the
cloud, past the glow's cap (dev.97), and the bolt hidden by the cloud between the camera and each pixel as the cloud pass
draws that cloud, with the ball on each cloud tile's own underside and on the game's bolts too (dev.98).
[Session 138](dev/sessions/SESSION_138.md)

## [0.5.3-dev.95] - 2026-11-23

Private test checkpoint optimizing distant opaque terrain rendering (dev.93-dev.95): single-pyramid two-pass temporal HZB
occlusion culling (`.dlhzb twopass on|off`, zero CPU readbacks, same-frame Pass 2 rescue), pure-solid zero-`discard` L1+
depth and color shaders, 1-tap hardware-linear fragment lookups for water/climate/weather plus dry-pixel murk early-out,
skipped unused legacy shader uploads, and `.dlframe` opaque sub-pass spans. Fixed dev.93's Pass 1 exact-water-depth unit 10
collision (dev.94) and healed the braided vanilla-to-LOD water-junction murk seam (dev.95; owner: "Excellent. That's all
fixed."). Paired three-scene `.dlframe 10 gpu` captures on RX 9070 XT cut `vh:lod opaque` by 14.2%-27.0% (`+18` to `+63 FPS`).
[Session 137](dev/sessions/SESSION_137.md)

## [0.5.3-dev.81] - 2026-11-23

Private test checkpoint for the seam fog: a frame-to-frame memory ends the shimmer along distant trees and ridges (dev.71,
owner: "Looks substantially better with memory on!"), steps no longer jump the seam strip up steep slopes (dev.73, owner:
"Acceptable"), and the fog costs about a third less on the graphics card by marching half its tiles a frame and working
only where there is fog (dev.74-dev.78; 0.395 to 0.249 ms at the owner's spot). dev.80's read-ahead gave nothing and was
taken out; dev.81 is the played dev.79 with a new version. [Session 135](dev/sessions/SESSION_135.md)

## [0.5.3-dev.66] - 2026-11-22

Private test checkpoint making the seam band's ground match the game's: the game's own texture sharpness, alternate
pictures, sand and gravel turns and grass mirrors (dev.62, owner: "I literally cannot tell where vanilla ends"), speckle off
by default and textured lakebeds (dev.63), the game's own underwater light, its dimming of faces that look into water and
one level less depth loss (dev.64, owner: "Outstanding!"), water clarity 0 by default (dev.65) and a saved clarity reset to
0 once (dev.66). dev.65-dev.66 unplayed. [Session 133](dev/sessions/SESSION_133.md)

## [0.5.3-dev.65] - 2026-11-22

Private test checkpoint making the seam band's ground match the game's: the game's own texture sharpness, alternate
pictures, sand and gravel turns and grass mirrors (dev.62, owner: "I literally cannot tell where vanilla ends"), speckle off
by default and textured lakebeds (dev.63), the game's own underwater light, its dimming of faces that look into water and
one level less depth loss (dev.64, owner: "Outstanding!"), and water clarity 0 by default (dev.65, unplayed).
[Session 133](dev/sessions/SESSION_133.md)

## [0.5.3-dev.61] - 2026-11-21

Private test checkpoint adding a packed opaque LOD Z-prepass and forest foliage optimizations (dev.56–dev.57), fixing
coarse-shadow phase ribbons and camera-rotating cutoffs (dev.58), introducing the pre-baked 1-tap 1024x1024 bare-earth peak
Horizon Mountain Shadow Map and near-vanilla 3D depth-skip (dev.59–dev.60, owner: "Excellent! Much better."), and unifying
weather-free seam ambient and steady sun/moon shadow intensity across patched vanilla world shaders and cached LOD terrain
under per-pixel cloud shadows (dev.61, unplayed). [Session 132](dev/sessions/SESSION_132.md)

## [0.5.3-dev.55] - 2026-11-21

Private test checkpoint unifying hill and cloud shadows inside the game's world shaders (dev.52), replacing 2-block fine
tree-blob shadows with a cached 2048x2048 3D LOD shadow map (dev.53), isolating vanilla world-shader sampler units and
seam fade parity (dev.54, owner-played: "It all looks great!"), and optimizing dense-forest shadow rendering and 3D
shadow-map rebuilds (dev.55, unplayed). [Session 131](dev/sessions/SESSION_131.md)

## [0.5.3-dev.51] - 2026-11-20

Private test checkpoint for ground under far weather (dev.43), the water handoff fix (dev.44) and terrain shadows on
vanilla terrain (dev.45-dev.51, still in progress). [Session 130](dev/sessions/SESSION_130.md)

## [0.5.3-dev.42] - 2026-11-20

Private test checkpoint. At the tested ridge, median frame time with Far Clouds and shadows enabled fell from
8.64 ms on dev.41 to 5.28 ms on dev.42 in an isolated run. The late dev.42 sample with Far Clouds off was 5.21 ms.
[Session 129](dev/sessions/SESSION_129.md)

## [0.5.3-dev.38] - 2026-11-19

Private test checkpoint for the changes above. Build and offline shader checks passed. The in-game comparison remains open.
[Session 128](dev/sessions/SESSION_128.md)

## [0.5.3-dev.20] - 2026-11-17

Test build, not released (Session 127). Distance haze is not yet played.

- **Terrain shadows** (on by default): hills, mountains and forests shade the distant ground behind them, from a height map
  of the land and its canopy around you out to about 4 km. Within level 0 (about the first kilometre) small hills, bumps and
  every tree cast shadows too, trees as canopy-sized blobs. They follow the sun, longest at sunrise and sunset, and fade
  under a cloud that hides the sun there. Developer > Clouds: Terrain shadows and Small terrain shadows;
  `.dlclouds terrainshadows | smallshadows`.
- **Distance haze:** distant land fades toward the colour of the air the further away it is, starting at nothing where
  vanilla terrain ends and thinner from high up, so ridges behind one another separate. New Developer > Haze group:
  Distance haze and Haze distance; `.dlclouds haze | hazedistance`.
- **Distant light no longer follows your own weather:** a storm or cloud over you no longer dims every mountain to the
  horizon. Far ground is lit by the time of day and darkened by the clouds over it instead, and matches vanilla terrain at
  the edge.
- **Rain:** rain falls wherever the game says it rains, always from a thick, dark rain cloud (rain now builds one where the
  cloud was thin, near you too), hangs from the cloud's base as a grey curtain in the cloud's own colour, and is hidden by
  clouds in front of it. Developer > Clouds: Rain tone, Rain density and Rain clouds.
- **Cloud shadows** are deeper (55% of the light by default) and no longer disappear when you stand under cloud or fade out
  as you approach them. Developer > Clouds: Cloud shadow depth and Shadow fade at seam.
- Every new setting is a dial on the Developer tab, shown at once as it moves; Save keeps it.
- `.dlclouds here` compares the game's rain where you stand with what the far weather works out there.

## [0.5.3-dev.12] - 2026-11-17

Test build, not released (Session 126). Rain shafts are still being tuned.

- **Far Clouds** (Developer > Clouds, `.dlclouds`, off by default): the game's own volumetric clouds reach 5,000 blocks, over distant terrain, instead of four times your view distance.
- **Far weather:** where the game has no weather (land the server has not sent), far clouds follow the land's climate: the game's own rain fronts, and a weather type per region from its climate. `.dlclouds fill local` copies your own weather instead; `fill off` leaves that sky empty.
- **Cloud shadows** on distant cached ground and water, as dark as a vanilla shadow at most, fading out toward vanilla terrain, at low sun and at night; independent of the game's shadow setting. `.dlclouds shadows`.
- **Far climate from the server:** a server with the mod answers the real climate of regions a client lacks, from its own regions or, once checked against them, the world's climate generator, including a replaced one. Distant terrain colours, snow lines and far clouds follow the real land. `.dlclouds climate`.
- **Rain shafts** under distant rain clouds (`.dlclouds rain`, Developer > Clouds), on with Far Clouds. Still being tuned.
- **Seam fog:** the splotchy shimmer that stayed on the screen while the view moved is gone (its march no longer offsets each pixel by a screen-keyed amount).
- **Fixed:** Defaults on Developer > Plants reset the Farseer look dials instead of the plant switches.
- `.dlclouds` says when a world's saved `/weather setprecip` makes rain the same everywhere.

## [0.5.2] - 2026-11-03

**Trees and plants in the distance, lights at night, measured presets, and a smoother picture on NVIDIA
cards.** 0.5.2 is the owner-played 0.5.2-dev.52 renumbered, played on an AMD and an NVIDIA card; only the
version stamps and the mod page link differ. The fast checks pass with 0 failures on game 1.22.0 and
1.22.7 (27,056 assertions). The development entries below give the detail of each step.

**Game versions.** The mod now declares Vintage Story 1.22.0, so it loads there. It is built against
1.22.7, was briefly tested on 1.22.0, and is intended for 1.22.5 and later.

**Smoother on NVIDIA cards.** Two pieces of measuring code read results back from the graphics card during
normal play, and NVIDIA's driver held the frame for each read, so the frame graph spiked several times a
second. They now run only while their measurement is switched on. The small dark blips that flickered near
water on NVIDIA cards are gone too.

**Trees and plants in the distance:**
- **Leaves** come in five shapes, with Leaf Clusters with Tops the default, plus a costly Vanilla Style
  that no preset uses. **Dense Leaves** (on by default) gives leaves a fuller picture with rounded corners,
  so far canopies look as solid as the game's own.
- **Fruit trees** show their species and what they are doing: in leaf, in blossom, in fruit or bare.
- **Berry bushes** stand as see-through sheets of leaves, **vines** hang as flat sheets, **crops** stand on
  crossed planes and grow by stage, and **reeds and ferns** wear the game's own far textures.
- **Flower Sheets** stand flowers up as their own picture (off by default).
- **Forage:** mushrooms, loose flint, loose ore and resin show on distant terrain and shrink with distance
  like everything else. **Finds Stay Visible** keeps them a few pixels across instead (off by default).
- **Colours:** ferns follow their season, mushrooms show their cap colour, and bushes and crops no longer
  draw black or orange. Loose stones are no longer drawn, and tall grass under trees is a flat patch.
- **Plant Detail** on General switches all of this together; each feature has its own switch under
  Developer > Plants, with a cheaper fallback.

**New: Distant Lights.** At night, lamps, torches and lava light the ground around them on distant terrain,
in their own colour, out to the edge of the cache. Walls stop the light, as they do in the game.

**New: shore foam on distant water.** Shallow distant water foams near the shore like the game's own,
under the Water Effects switch and the game's own foam setting.

**Presets, measured.** Every setting was timed on its own and every preset as a whole. Performance,
Balanced, Quality and Max are buttons at the top of the settings window; Quality is the recommended one.
Each feature shows a measured cost (Minimal, Low, Moderate or High). Players updating are asked once to
pick a preset again; closing the window keeps their settings.

**Farseer costs far less** with long cached distances: at 8,192 blocks, from about 1.3 ms a frame to
nothing measurable. It is on in every preset. A red **NO SAMPLER** beside it in the settings window says
when neither Algernon's Terrain Sampler nor Watersheds is installed.

**Cached distance** can be set as short as 256 blocks, in 64-block steps up to 1,024 and 128-block steps
above. Below the explored distance, Farseer and the fog now meet the cached terrain, and very short
distances no longer lose ground after a few minutes.

**The seam:** the blending band reaches further on the higher presets, its speckle is gentler, and
anti-aliasing runs at full strength from the edge of the game's own terrain.

**Fixes:**
- No more server crash with Algernon's Terrain Sampler on its own.
- `/dlgen` and `/dlworldgen` no longer wait forever for "an old distant-terrain save".
- Ruins are no longer pale, berry bushes no longer stand three blocks tall, and fog no longer settles over
  open country through holes under fruit trees.
- Much shorter logs: routine detail moved to the game's debug logs.
- Distant terrain follows the game's `minbrightness` setting. Idea and first version by ArtificialSloth.

**New commands:** `.dlset` sets any row of the settings window from chat, for example `.dlset preset
quality`.

**Known:** crops drawn from several layered pictures may show as flat patches on installs whose block
textures span two sheets (not seen). `.dlgpu off` then `on` can leave distant terrain undrawn on NVIDIA
cards until the next session.

## [0.5.2-dev.52] - 2026-11-03

**A test build: smoother on NVIDIA cards, fuller trees, and a tidier settings window.** The fast checks pass with 0
failures on game 1.22.0 and 1.22.7 (27,056 assertions). This entry covers dev.33 to dev.52.

**No more stutter on NVIDIA cards.** Two pieces of measuring code read results back from the graphics card during normal
play. NVIDIA's driver held the frame for each read, so the frame graph spiked several times a second (8-19 ms each on an
RTX 3060 Ti); AMD cards were not affected. Both only fed the `.dlhzb` report and now run only while that measurement is on.

**Fuller distant trees.** New **Dense Leaves** (Developer > Plants, on by default) gives leaves a denser picture, about three
quarters leaf instead of half, so cached trees look as solid as the game's own instead of speckled, with rounded corners
so canopies read as lumps rather than squares. It now also works on installs whose block textures span two texture sheets,
which includes every fresh install, and berry bushes stand up as leafy sheets there instead of cubes.

**New leaf shape: Vanilla Style.** Each leaf block gets its own pair of planes, as the game draws distant leaves. It costs
noticeably more for a small difference, so no preset uses it.

**Finds no longer give themselves away.** Resin, mushrooms, loose flint and loose ore used to keep a minimum size at any
distance, so resin showed as a yellow square on far-off trees. They now shrink with distance like everything else. The old
behaviour is **Finds Stay Visible** under Developer > Plants, off by default.

**Settings window:**
- The presets are a row of buttons at the top; the one matching your settings is lit, or Custom when none does.
- Each feature's cost reads Minimal, Low, Moderate or High, measured; the seam fog says Varies.
- **Plant Detail** is on the General page; the individual plant switches moved to Developer > Plants.
- A red **NO SAMPLER** beside Farseer when neither Algernon's Terrain Sampler nor Watersheds is found, explained in its hover.
- The version number shows beside the presets; hover tips no longer show through an open list; dragging a locked distance
  handle while Automatic is on flashes the Automatic label.

**The preset prompt** now offers all four presets, with Quality marked as recommended. Players who answered the old prompt
are asked once more, since the presets changed; closing it keeps your settings.

## [0.5.2-dev.32] - 2026-11-03

**A test build: new presets from measuring every setting, and a much cheaper Farseer.** The fast checks pass with 0
failures on game 1.22.0 and 1.22.7 (27,014 assertions). This entry covers dev.28 to dev.32.

**Farseer costs far less with long cached distances.** Each frame it worked out again, tile by tile, which cached terrain
covered each Farseer tile, about 1.3 ms at a Cache distance of 8,192. It now remembers each tile's answer until the camera
or the terrain's edge has moved far enough to change it. On the test machine Farseer at reach 8,192 went from costing
1.3 ms to nothing measurable. `.dlsilhouette coverage check` compares every remembered answer with a fresh one.

**New presets.** Every setting was timed on its own and every preset as a whole:
- **Performance** now keeps everything that measured as costing nothing: varied tree colours, slab terrain, water effects,
  plants with their pictures and flowers, Distant Lights, and Farseer out to 8,192 blocks. Leaves stay cubes.
- **Balanced** caches terrain to 8,192 blocks and adds seam blending over a third of the most detailed level, far biome
  colours and flowers.
- **Quality** adds far biome colours and flowers, and carries full detail further out: the most detailed level now ends
  where a block is one pixel wide (about 930 blocks at 1080p), while later levels stay as they were.
- **Ultra is renamed Max.**

Picking a preset again applies the new values; until then the settings window shows your settings as Custom.

**New: Level 0 detail target**, in Developer options under Seam band. It sets where the most detailed level hands over, on
screen, when that is finer than the LOD detail target. Quality sets it to 1 pixel.

**`.dlset`** sets any row of the settings window from chat, for example `.dlset preset quality` or `.dlset leaf-shape cubes`.
Band reach also has a slider in Developer options under Seam band.

## [0.5.2-dev.27] - 2026-11-02

**A test build: foam on distant shores, far fewer water blips, and a wider seam band.** The fast checks pass with 0
failures on game 1.22.0 and 1.22.7 (26,998 assertions). This entry covers dev.23 to dev.27.

**New: shore foam on distant water.** Shallow cached water now foams pale and mottled near the shore, as the game's own
water does, under the Water Effects switch and the game's own foam setting. It works on existing terrain at once.

**Water blips are mostly gone.** Small dark squares near water that came and went as the camera moved, worst on some
NVIDIA cards, came from distant water being drawn into the game's quarter-size water-depth picture one coarse pixel at
a time. Distant water's share of that picture is now decided at full screen size, and distant ground and Farseer read
the exact picture. With terrain switched off, a faint rim around water on the sky remains; the game's own water has it
too.

**The seam band reaches further.** It now covers a share of the most detailed level beyond the game's own terrain: all of
it on Ultra, two thirds on Quality, a third on Balanced. `.dlband reach` sets it by hand.

**Seam speckle is gentler,** 0.1 instead of 0.15.

## [0.5.2-dev.22] - 2026-11-01

**A test build: lights on distant ground, and several fixes found in play.** The fast checks pass with 0 failures on game
1.22.0 and 1.22.7 (26,938 assertions). This entry covers dev.19 to dev.22.

**New: Distant Lights.** Lamps, torches and lava light the ground around them on cached terrain, in their own colour,
out to the edge of the cache. It is seen at night, and daylight all but hides it, as it does up close. Walls stop the
light as they do in the game. It lights the top surface only, so roofs, treetops and ground under trees stay dark, and
cached water is unlit. Land you have already explored gains its lights as its chunks load again. It works on servers
without the mod. It has its own switch on General, and Performance turns it off.

**Fog in open country and holes under fruit trees are fixed.** A fruit trunk trimmed away at low foliage left a one-block
hole to the sky, and one hole was enough to bring the seam fog down over open land. Existing terrain is fixed at once.

**Berry bushes no longer stand three blocks tall.** In sections with a sealed cave they drew as reeds. Resin marks and
fruit trunks had the same fault in those sections.

**Ruins are no longer pale.** Roofs that drew cream now draw dark wood, and so do door tops and the upper parts of
banners. Existing terrain is fixed at once.

**Lupines** now stand as their own picture when Flower Sheets is on, a block and a half tall.

## [0.5.2-dev.18] - 2026-11-01

**A test build: plants drawn as what they are, and two fixes for a short cached distance.** The fast checks pass with 0
failures on game 1.22.0 and 1.22.7 (26,875 assertions). This entry covers dev.8 to dev.18.

**New Plants tab.** One Plant Detail switch over a switch for each feature, each falling back to something cheaper. Leaf
Shape is a drop-down on the same tab. Plant Textures moved here from General. Performance turns Plant Detail off.

**Leaves come in five shapes** out to about 620 blocks at default settings: Cubes, Crossed Planes, Crossed Planes with
Tops, Leaf Clusters, and Leaf Clusters with Tops, which is the new default. At one forest spot it held 257 FPS against
260 for cubes. Leaves deep in a tree sit darker, so you can tell one tree from the next.

**Fruit trees** show their species and what they are doing: in leaf, in blossom, in fruit or bare. A tree shows what it
was doing when last loaded. Existing trees turn plain green at once, and their trunks brown, and species arrive as
chunks load again. Fruit Tree Colors is its own switch.

**Vines** hang as flat sheets against what holds them. **Crops** stand on crossed planes and grow by stage.

**Berry bushes** stand as see-through sheets of leaves, as the game builds them, instead of a block. Berries are not
shown. The switch is now called Berry Bush Sheets.

**Forage Markers:** mushrooms, loose flint and loose ore are now found on open ground, as small squares kept big enough
to see. Resin logs show a flat amber mark, so a resin tree stands out from any side. Land you have already explored
shows new finds as its chunks load again; resin shows at once.

**Flower Sheets** stand flowers up as their own picture. Purely for the look, so it is a separate switch, off by default.

**New preset: Ultra**, above Quality in the settings window: everything on, far biome colors, and the finest detail.
Expect it to cost noticeably more than Quality.

**Colors:** the small ferns follow their season, mushrooms show their cap color rather than a tinted guess, and bushes
and crops no longer draw black or orange.

**Anti-aliasing** now runs at full strength from the edge of the game's own terrain outward.

**Removed from distant terrain:** loose stones, which are not drawn at all now, and tall grass under trees, which was
half-height blocks and is a flat patch.

**Cached distance:** with it below the explored distance, Farseer and the fog now meet the terrain, closing the void.
Very short distances no longer lose ground after a few minutes. The slider moves in 128-block steps above 1,024.

## [0.5.2-dev.7] - 2026-10-31

**A test build: plants at distance, and a shorter cached distance.** The fast checks pass with 0 failures on game
1.22.0 and 1.22.7 (26,664 assertions). This entry covers dev.4 to dev.7.

**Reeds wear the game's own far textures.** Cattails, tule and sedge now show the see-through sheets of the game's
far models, with a cattail's cobs on top. Papyrus has no far model and stays in plain color.

**Ferns are visible at distance.** They were half see-through mats a quarter block off the ground, which read as
nothing. Up to about 620 blocks at default settings they now draw as crossed planes wearing the game's frond texture.

**New setting: Plant Textures.** On, reeds and ferns wear those textures. Off, they keep their shape in plain color.
It is on in Quality and Balanced and off in Performance. A file saved on Performance shows Custom until the preset is
picked again.

**Cached terrain can be drawn as short as 256 blocks**, in 64-block steps up to 1,024 and 512-block steps above that.
Below the game's own view distance it shows nothing, because the game draws all of that ground itself.

**Known:** with the Cache distance lower than the explored distance, Farseer and the fog stay out at the explored
edge, leaving a gap after the cached terrain.

## [0.5.2-dev.3] - 2026-10-31

**A test build: reeds at distance.** Cattails, papyrus, tule and sedge now show past the game's own view
distance wherever they grow, on land and in water. They only ever drew under a tree before. Up to about
620 blocks at default settings they draw as two crossed planes at their real height, the shape of the
game's own far model, and further out as a patch of their colour. Land you have already cached gains them
as it is captured again, for example when you walk through it. The fast checks pass with 0 failures on game
1.22.0 and 1.22.7 (26,646 assertions).

## [0.5.2-dev.2] - 2026-10-30

**A test build, not a release: fixes for the first reports from the mod page.** The fast checks pass with 0
failures on game 1.22.0 and 1.22.7 (26,569 assertions). Reviewed and finalized when a release is promoted.

**Game versions.** The mod now declares Vintage Story 1.22.0, so it loads there, but it is intended for
1.22.5 and later. It was briefly tested on 1.22.0 and is built against 1.22.7.

**No more server crash with Algernon's Terrain Sampler alone.** Without Watersheds, the sampler ran the
game's map generation on a second thread while the game was running it too, and the game's map code cannot
do two things at once. The server could stop with `Index was outside the bounds of the array`, and in
singleplayer that dropped you to the menu. The two now take turns.

**`/dlgen` and `/dlworldgen` no longer wait forever for "an old distant-terrain save".** A section that kept
changing counted as waiting to be saved even while its saves were succeeding, which could hold generation
back for good. Its clock now restarts when a save lands; a disk that really fails still holds generation.

**Much shorter logs.** Routine detail moved to the game's `client-debug.log` and `server-debug.log`, so the
mod's lines in a session's `client-main.log` fall from about 150 to about 17. Warnings, errors and one summary
line a minute stay in the main log. Nothing is lost: when reporting a problem, send the debug log as well.

**Cached terrain can be drawn as short as 512 blocks** (it was 1,024). Farseer's reach is unchanged.

**Distant terrain follows the game's `minbrightness` setting**, the way the game does, so dark colours keep
their hue. It changes nothing at the default of 0. Idea and first version by ArtificialSloth.

**Smaller:** the savegame reader can no longer be closed in the middle of a read at shutdown, and the
server's Farseer status line says why it held back.

## [0.5.1] - 2026-10-22

**A fix for distant terrain on newer NVIDIA drivers, explored land everywhere, and fixes for new
installs.** 0.5.1 is the owner-played 0.5.1-dev.7 renumbered; only the version stamps differ. The fast
checks pass with 0 failures (26,512 assertions). Development builds are now numbered `0.5.1-dev.N`, and
release numbers stay consecutive.

**Distant terrain draws on NVIDIA driver 617.** The main distant-terrain shader failed to compile there,
so only distant water showed (an RTX 5090 report). The game's own fog and sky shader code, which the mod
includes, holds `clamp` calls that mix whole numbers and decimals, and at the newer shader language
version the driver called them ambiguous. The colouring half of that shader now uses the same version
as the others.

**Land you explored before installing the mod now appears, wherever it is.** The startup sweep used to
cover a square 4,096 blocks around spawn and stop there. It now imports every explored column in the
save, nearest a player first (spawn while nobody is online), and re-sorts as players move. If the save
file cannot be read directly, the fallback still covers 4,096 blocks, now around the first player to
join. The server setting `SweepRadiusChunks` is gone; a file that set it to 0 to switch the sweep off
keeps the sweep off. Nothing is generated: the edge of explored land is still skipped.

**You are told when explored land is being imported.** When a world has explored land within your Cache
distance that would take ten minutes or more to import, a window explains once a session, with an
estimate. A faint line in the bottom-right corner shows progress while there is land left nearby, then
fades out. On a server every affected player sees it; land outside your own Cache distance never counts.

**New installs: grass tops in the seam no longer show a quarter of bare dirt.** A fresh install of the
game builds its block texture atlas 4096 x 2048, where an upgraded one is square, and the mod's test for
the grass overlay's two-tile image assumed square. Distant grass colour was affected the same way.

**No more flickering speckle in the seam on NVIDIA.** The per-block brightness variation could flip
between neighbouring blocks pixel by pixel, which looked like two surfaces fighting.

**Cattails, flowers and other partly tinted plants are coloured like the game colours them.** Their
leaves take their own seasonal tint and their stems, petals and cobs keep their own colour, instead of
the whole block taking a borrowed plant green. Sod roofing is green at distance instead of grey. Near the
seam, see-through parts of a texture no longer brighten a block: cattails there had glowed lime, even at
night.

**Known:** cattails that are not under a leaf block are not drawn at distance (they never were).
Fixed in 0.5.2-dev.3.

## [0.5.0] - 2026-10-20

**The first public release, as Doden's Landscapes.** 0.5.0 is build 0.4.175, the last build the owner
played, renumbered and otherwise unchanged: the zip holds the same 47 files, and only the version in
`modinfo.json` and the version stamped into the DLL differ. The fast checks pass with 0 failures (26,432
assertions). It needs Vintage Story 1.22.5 or later and a graphics card with OpenGL 4.3 (no Macs).
The entries below gather what changed since the project's earlier summaries, newest first; each
build's own entry follows further down.

**A simpler settings window.** General now opens with one title over the distance bar, a line saying
why Automatic is recommended, and below a rule the visual features in two columns, each with a cost
word (Low, Moderate, High) - Farseer, the seam fog and all-cores garbage collection among them. Load
terrain while paused and Developer options sit beside Defaults. The Advanced switch and the
Anti-Aliasing, Farseer and Performance tabs are gone: every tuning dial is on a Developer tab, in
Anti-aliasing, Farseer look and Seam fog sub-tabs, shown while Developer options is on. Names too long
for their column shrink to fit instead of wrapping onto the next row (0.4.166-0.4.175).

**Presets set the whole picture.** Performance, Balanced and Quality now also set how far cached terrain
is drawn, Farseer and its reach, the seam fog, and how much detail the LOD levels keep (the on-screen
size each level hands over at), and switch Automatic on; your own LOD distances are kept. Quality is
what a new install draws, and the first time you join a world a window asks which preset you want
(0.4.168-0.4.169).

**Automatic LOD distances no longer move with the vanilla view distance.** A far vanilla view distance
pushed every level out; now it holds back only the first, and the rest keep their on-screen size
(0.4.169). The Developer tab has an LOD detail target slider.

**Farseer tells you when a terrain sampler would help.** If the server found neither Algernon's Terrain
Sampler nor Watersheds, the settings window shows a red note: Farseer then builds slowly from the game's
own previews. Neither mod is required; the README's new Recommended mods section explains (0.4.165).

**No fog over your character at login.** The seam fog waits 5 seconds after you enter a world, while the
terrain around you loads, then fades in (0.4.174).

**Generate works from the game's Settings.** Its button is now "Open Live Controls + Unpause": it leaves
Settings, unpauses the game so the world can generate, and opens the live window. Before, the game
stayed paused behind it (0.4.175).

**Defaults leaves all-cores garbage collection alone** (0.4.170).

**Typed coordinates are the ones the game shows.** The Generate page, `/dlworldgen` and `/dlgen` now
read x and z the way the game's coordinate display writes them - measured from spawn, negatives
allowed - and print positions the same way. They used to read them as the map's internal position, so
a player typing what the screen showed generated near the corner of the map, or was refused for a
negative number (0.4.160).

**Another mod's files are left alone.** This mod no longer moves anything from the folders and settings
of the original Vintage Horizons, which share its old name (0.4.160).

**Safer servers and clients.** A server ignores section and silhouette requests far larger than the mod
ever sends and answers one greeting per connection, so a modified client can no longer make it send
hundreds of thousands of replies at once (0.4.161, 0.4.163-0.4.164). A client refuses a downloaded
section that claims to unpack to more than any real one could (0.4.163).

**The savegame sweep no longer holds up the game's saves.** It reads in short batches the game can
save between; on a server with CorruptionProtection off, a long sweep could make the game's chunk
saves fail (0.4.162).

**Smaller fixes.** Command dials accept both `1.5` and `1,5` on any PC (0.4.163). The README states the
OpenGL 4.3 requirement (no Macs) and that `.dlgpu off` hides distant terrain rather than falling back,
and tells server admins that the section list covers the whole world (0.4.162). A new mod icon and a
one-sentence description (0.4.157-0.4.159).

**Mist pours down the edge of the distant terrain.** Without Farseer the distant terrain ends in a
sheer wall in empty sky. The seam fog now hangs a veil of mist down that wall, from the edge to its
foot: it rolls over the edge, crosses the top slowly, falls in streams that change shape as they go,
and ends in tendrils that thin out and fade below the wall. The wall shows dimly through it, as
through real mist. The drift-speed dial sets its pace, and Farseer's fog is unchanged (0.4.149-0.4.156).

**Fog keeps its colour under storms and in caves.** The game darkens its fog colour by the weather
over the player and by how little daylight reaches them. On a bank of fog along the horizon that
turned the whole horizon grey; the seam fog now follows the time of day but takes only part of that
local darkening (0.4.152).

**Distant trees match the game's colours.** Log sides drew at the colour of the cut end's rings, not
the bark - redwood trunks were about 2.5 times as bright as the game's (0.4.143) - and branchy leaves
drew as dark grey-brown cubes, where the game shows ordinary green foliage (0.4.144).

**A settings window for players.** Distances, the feature switches and Farseer's two switches show by
default; an Advanced settings switch reveals the tuning dials, whose values stay in force when hidden
(the Advanced switch was replaced by the Developer tab in 0.4.166-0.4.175, above).
The window fits a 1080p screen at GUI scale 1.5, the login notice opens it, and `.dlconfig <tab>` opens
it on a tab (0.4.145-0.4.148).

**Seam fog without Farseer.** The fog over the edge of the cached terrain no longer needs Farseer: with
Farseer off, or on a server that offers no Farseer terrain, it follows the cached terrain's own edge
(0.4.146). Farseer's defaults are now the tuned look the owner plays with (0.4.146).

**Renamed Doden's Landscapes, under GPL-3.0.** The mod is now Doden's Landscapes (mod id
`dodenslandscapes`), founded on AliasFactory's Vintage Horizons and crediting it. Chat commands start
with `.dl` and chat and log lines with `[Landscapes]`. Builds 0.4.138-0.4.159 moved the earlier
builds' caches and settings over once, on first start (the owner's 7.8 GB moved in place without a
rebuild); 0.4.160 removed that move, because the old folder is also the original mod's. It is licensed
under the GNU General Public License version 3 only, with an exception for combining it with Vintage
Story; the MIT notices of Vintage Horizons and Farseer travel with it (0.4.138, 0.4.140).

**It always draws, and tells players when another LOD mod is on.** It no longer goes idle for other
LOD mods. A login window names a known LOD mod that is switched on and asks the player to keep only
one; otherwise a general reminder shows until dismissed (0.4.139).

**Three long-standing faults fixed.** Horizon silhouettes no longer stop for the session after a pause
in singleplayer, where the game discards a waiting preview (0.4.137). The six shader errors every
startup logged, and the game repeated at world join, are gone: the shaders are built once the game
has loaded the mod's shared shader files (0.4.140). And walls of nearby rock and soil no longer show
the game's "?" texture (0.4.141).

**Rough distant terrain no longer shows over the game's own ground while exploring (0.4.135; tested
and accepted on a fresh world on 2026-10-07).** Two long-standing behaviours combined. When a finer
piece of distant terrain was not ready yet, the coarser piece drawn in its place covered its whole
area, 1-2 km at the coarse levels, so one new piece of ground at the edge of what the game had loaded
put blocky columns over the ground around the player. And a chunk the game had just generated was
handed over to it only after a slow background recheck, by calculation up to about 0.6-2 seconds,
while both drew it; where the mod's version was coarse and taller than the real ground, it showed as
a floating slab. The coarse piece now covers only the quarter that is waiting, and freshly generated
chunks are rechecked every frame until the game has built them. A rarer route remains: a coarse wall
standing exactly on a chunk edge above lower ground, about 1 in 100 chunk edges at the coarse levels
in the owner's world. Closing it would change which ground the game owns, and is held.

**The stutter while exploring is solved, by an opt-in setting.** The small freezes are .NET
garbage collections: with the game's default collector one core does each collection, 450-750 a
minute while exploring new terrain, and each freezes the game for 10-20 ms. Two causes were found and
treated. Most of the garbage came from the game's own chunk thread, which on PCs with 8 or more cores
never rests while half-generated edge columns sit in its queue; 0.4.132 lets it rest, which cut the
game's garbage and collection time but did not change the feel, because the freezes that remained
were still several a second. The fix the owner could feel is the all-cores collector (.NET's Server
GC): every core works on each collection, and they run 15-25 times less often. In his sessions the
1% low rose from 40-57 to 92-138 FPS and the time frozen fell from 2.5-5.2 s to under 0.4 s a
minute; he said it felt much smoother. It costs about 0.3-0.5 GB of memory, and the first minute
after joining a world has a few longer freezes (59-139 ms) while the world loads. A mod cannot
switch the collector inside a running game, so 0.4.134 offers it as a switch on a new Performance
tab (on General since 0.4.167) that adds one line to the game's start-up file and applies from the next
start. A report to the
game's developers has been drafted.

**A player returning to a dedicated server now gets the distant terrain that changed while they
were away.** Before, a player's game asked a server only for sections it did not already hold, and
the live refresh reached only players online at the time. A section that changed while someone was
away was therefore never offered to them again, and their cached copy stayed stale for good.
0.4.126 numbers every section the server saves with a version that only grows. Each player's game
remembers how far it has caught up. On rejoin the server lists everything saved since then, and the
game re-downloads the sections it holds, nearest first, in the background. Progress is saved as it
goes, so quitting halfway loses nothing. The first time a player joins after this update, or after
a server's LOD cache is deleted or rebuilt, their game re-checks every section it holds: the owner's
choice, costing one background re-download of the overlap. Integrated singleplayer is unchanged,
because it already reads the server's cache directly. A four-join dedicated sandbox test matched
every prediction. It also found catch-up running at about one section a second, which 0.4.127
fixes. No second player has been involved yet.

**Farseer's seam fog is now a natural fog bank that follows the terrain.** The rounded 0.4.120
ribbon improved the distant sawtooth outline but showed hard lines where its translucent cards
crossed, so 0.4.121 replaced every card with one continuous medium, and the owner said the fog
itself looked much better, though the exact seam still showed through. 0.4.122 sealed it with a
noise-free core many times denser than the bank, which the owner found too bright, too dense and
unnatural. 0.4.123 redesigns the medium around how see-through the fog column is: just opaque over
a measured band either side of the seam, thinning outward, fraying into strands at its edges, and
lit by the sun. The owner said its shape looks fantastic. 0.4.124 splits the density into seam and
outer dials, stops the outline moving with the camera, and marches at half resolution to cut the
cost he measured at 400 against 550 FPS. 0.4.125 hides the seam with a strip of fog only a few
blocks deep, so the bank above it can be thin enough to see Farseer through, and lets the fog a
moved seam leaves behind dissolve instead of vanishing. The owner said everything looked good.

**The seam fog's defaults are now the owner's own tuning** (after 0.4.125, first shipped in 0.4.126):
spread 36 blocks, floor depth 20 blocks and edge softness 35%; the densities (100%), strip height
(3 blocks) and fade time (0.8 s) already matched. A saved config keeps its own values.

**The startup sweep's payoff is now visible in play, and the arms behind it have reported real
numbers for the first time.** On the owner's `test2`, a first start under 0.4.118 read 17,219
columns in 1.2 s and loaded 10,439 over about 25 minutes; the restart skipped 10,040 of them, loaded
399 and finished in 37 seconds. Under 0.4.119 the same restart skipped 10,172 and loaded 267 in 27
seconds, and after a clean quit only 35 of 10,423 claims no longer matched the file - 0.34%, against
399 a session earlier. Both builds generated nothing, verified 256/256 sampled absent positions, and
logged no capture errors or drops. The background audit re-read 10,591 columns at 16/s and disputed
81 of them in one full pass over 10,431 claims (0.76%), and the dormant-terrain snow refresh made
550 recaptures across 81 regional campaigns with 12,104 columns still queued at 1/s - a backlog from
the six weeks it spent unreachable behind an uncleared flag. No frame-time measurement has been
taken with that trickle running.

**The fog work is accepted, and the terrain-change plan was independently reviewed.** The owner
played 0.4.111 on 2026-09-19 and accepted the seam fog; the client log for that session shows both
silhouette shaders compiled, no `InvalidOperation`, no GL errors and a clean exit. He could not
tell the savegame sweep apart in play, which the server log explains: those five minutes were spent
entirely in the sweep's probe pass, so 0.4.111's player-aware load gate never ran. The Codex
recommendations appended to the terrain-change plan were reviewed; three corrections were applied
to the plan proper (re-fingerprint after the engine writes rather than inside `GameWorldSave`,
which fires before it; commit a fingerprint only on durable capture success; use SQLite's header
change counter instead of file size and mtime). No source changed.

**Multi-thread generation was measured and rejected.** The benchmark did enable Vintage Story's
real engine setting: each sandbox's `servermagicnumbers.json` held the requested
`MaxWorldgenThreads`, no run used `--reducedthreads`, six-thread runs exposed named
`worldgen1`–`worldgen5` threads, and the two-thread run exposed `worldgen1`. With the full active
mod stack, six total pipeline threads improved 8.30–8.37 columns/s only to 8.50/s (about 1.02×,
within run variation); with Vintage Horizons plus vanilla they were no faster than either
one-thread control, while two threads were slower. More importantly, multi-thread scheduling
changed thousands of chunk rows that agreed between the one-thread controls. The Generate page
therefore keeps only its Balanced behavior and does not expose thread controls or Fast/Maximum
presets.

**Known open at release.** The client log carries the once-a-minute frame-time and memory report and
the server log a once-a-minute cache line for the whole session; a player-facing release would hide
them, which needs a new build. The shipped zip has not been launched as a smoke test, and the
game-launching check tiers have not run since the rename. The pre-release review's small in-game
checks (typed coordinates on the Generate page) are still to do; the coordinate conversion, the
admission limits and the batched savegame reads are harness-tested only; section sync has not had a
second player; the all-cores collector has been tried on one Windows PC; the chunk-edge coarse walls
are held. Linux and smaller machines are untested, and macOS is unsupported (OpenGL 4.1).

## [0.4.175] - 2026-10-19

**Generate from the game's Settings unpauses.** The Generate tab's button is now "Open Live Controls +
Unpause": it leaves Settings, closes the pause menu so the world can generate, and opens the live
window. Paused, the tab shows only that button. On General, "Automatic (Recommended)" fits on one line
and the top has more room.

## [0.4.174] - 2026-10-19

**No fog over your character at login.** The seam fog waits 5 seconds after you enter a world, while the
terrain around you loads, then fades in over 2. The Automatic switch reads "Automatic (Recommended)",
with a line under the title saying why.

## [0.4.173] - 2026-10-19

**One title over the distance bar.** General opens with "LOD Thresholds (Drag to adjust)"; the separate
draw-distance heading and its readout (the bar's Cache box shows it) and the help line (now the title's
hover) are gone. Load terrain while paused and Developer options moved beside Defaults.

## [0.4.172] - 2026-10-19

**Visual features lead under the rule, with real costs.** Farseer and the seam fog head the feature list,
all-cores collection beside them. Farseer reads Low, the seam fog High, and Water Effects Low instead of
"Varies".

## [0.4.171] - 2026-10-19

**The draw distance heads General, and a rule parts the bar from the switches.**

## [0.4.170] - 2026-10-19

**Developer sub-tabs.** The Developer tab picks Anti-aliasing, Farseer look or Seam fog from tabs at the
top of the page. Defaults no longer switches all-cores garbage collection off.

## [0.4.169] - 2026-10-19

**Presets set detail too.** Each preset sets how much detail the LOD levels keep (the on-screen size they
hand over at: Quality 1.5 px, Balanced 2, Performance 3) and switches Automatic on. A far vanilla view
distance no longer moves every automatic level, only the first. The Developer tab has an LOD detail
target slider. Long labels shrink further so they no longer wrap.

## [0.4.168] - 2026-10-19

**Presets set the draw distance and Farseer, and Quality is the default.** Performance draws cached
terrain to 2,048 with Farseer to 4,096 and no seam fog, Balanced to 4,096 with Farseer to 8,192, Quality
to 8,192 with Farseer to 8,192. A new install starts at Quality, Defaults restores it, and the first time
you join a world a window asks which preset you want. Balanced gains varied tree colours.

## [0.4.167] - 2026-10-19

**Two columns, and a Developer options switch.** General's switches sit in two columns at the larger
text again; all-cores collection moved here from the Performance tab, which is gone; the Developer tab
shows only while Developer options is on. The distance bar's label boxes no longer touch.

## [0.4.166] - 2026-10-19

**A Developer tab replaces the Advanced switch.** Every tuning dial moved from the Anti-Aliasing and
Farseer tabs to one Developer tab; Farseer's two switches are on General.

## [0.4.165] - 2026-10-19

**A warning when Farseer has no terrain sampler.** If the server found neither Algernon's Terrain Sampler
nor Watersheds, the settings show a red warning; neither is required. README: Recommended mods.

## [0.4.164] - 2026-10-19

**Silhouette requests are never ignored for good.** 0.4.163 ignored an unchanged repeat of a player's
silhouette request within five seconds, and each ignored repeat restarted the five seconds; the window
now runs from the last request acted on. The mod itself never repeats one, and a moving player's
horizon was never affected: the server follows each player's position on its own.

## [0.4.163] - 2026-10-19

**Bounded input and cheaper request ordering.** Section and silhouette tile requests far past what the
mod sends are ignored, a player's silhouette tile queue is capped, and unchanged silhouette requests
repeated within five seconds are ignored. A downloaded section that claims to unpack to more than
64 MB, a column of more than 4,096 runs or a block name over 1,024 bytes is refused before memory is
set aside. The request pumps no longer rebuild and sort their whole wanted list every tick when nothing
can be sent. Command dials read `1.5` and `1,5` alike, and the join log line names the real render
distance cap.

## [0.4.162] - 2026-10-19

**The savegame sweep reads in batches the game can save between.** It used to hold the savegame's
read lock for a whole scan; on a server running without a journal (CorruptionProtection off) the
game's chunk saves waited and failed after 30 seconds.

## [0.4.161] - 2026-10-19

**The server ignores request and greeting floods.** A section request is looked at only after the
greeting and only up to 64 keys; keys past a player's 256-key queue get no reply instead of one refusal
each, and one greeting is answered per connection. A single message from a modified client could
previously make the server send over 100,000 replies at once.

## [0.4.160] - 2026-10-19

**Coordinates as the game shows them, and no more data move.** Typed x and z on the Generate page and in
`/dlworldgen` and `/dlgen` are measured from spawn, as the coordinate display shows them, and may be
negative; positions are printed the same way. The start-up move of `ModData/vintagehorizons` and its
settings files is removed: that folder is also the original Vintage Horizons' own.

## [0.4.159] - 2026-10-18

**A one-sentence description** in the Mod Manager instead of a nine-sentence feature list.

## [0.4.158] - 2026-10-18

**A new mod icon** from a real in-game screenshot of distant terrain at sunset.

## [0.4.157] - 2026-10-18

**A drawn telescope icon**, replaced by 0.4.158.

## [0.4.156] - 2026-10-18

**The mist curtain changes shape as it falls.** Its streams and gaps used to slide down unchanged, like
wallpaper; a slower, unseen swirl now bends them, so they stretch, merge and part as they go. The fog
without Farseer does its outline bookkeeping a set number of times a second rather than every frame,
and `.dlfog stats` reports how long the fog's work on the main thread takes.

## [0.4.155] - 2026-10-18

**The curtain is a veil.** Dense falling streams with the wall dimly visible between them, mist
gathering at the wall's foot, and no pale band under the edge. Less fog to work through where only the
curtain is.

## [0.4.154] - 2026-10-18

**The curtain costs less to draw.** Its pattern is looked up only beside the wall, and the fog steps
through its thin outer wisps in longer strides.

## [0.4.153] - 2026-10-18

**No more fine dashes or smeared fans in the curtain**, no plastic-looking sheet of fog bending over the
edge, and the curtain now reaches 48 blocks below the wall, breaking into hanging tendrils that fade.

## [0.4.152] - 2026-10-18

**The seam fog keeps its colour under storms and in caves**, following the time of day but taking only
part of the darkening of the weather and shade where the player stands.

## [0.4.151] - 2026-10-18

**The curtain flows without pulsing.** It crosses the top slowly, then falls, as one continuous
pattern; the fog rolls over the edge instead of standing out from it like a shelf.

## [0.4.150] - 2026-10-18

**The curtain falls instead of drifting sideways**, flowing out over the edge and down the wall.

## [0.4.149] - 2026-10-18

**Mist hangs down the edge of the distant terrain** when Farseer is off, covering the wall from the
edge to its foot.

## [0.4.148] - 2026-10-16

**The settings window fits smaller screens.** It was 820 units tall: at GUI scale 1.5 on a 1080p
screen its title, tabs and Save button were off-screen, and a 768p laptop could not fit it at 1.0. It is
now 640, with the rows set closer together and nothing removed. Checked by the owner.

## [0.4.147] - 2026-10-16

**`.dlconfig <tab>`** opens the settings window on general, farseer, generate, performance or (with
Advanced settings on) antialiasing. Readouts that lost their last word at GUI scale 1.25 - Farseer's
"50% Balanced" and Generate's "32 chunks / 1,024 blocks" - have room. `.dlfog stats` now reports the fog
field and where the game's fog colour comes from.

## [0.4.146] - 2026-10-14

**Seam fog without Farseer.** The fog's outline was always the cached terrain's own edge; Farseer only
framed where it was looked for and how high the ground stood. With Farseer off, or on a server that
offers none of its terrain, the fog now follows that edge in a disc reaching to where cached terrain
starts fading into the sky, resting on the cached terrain's surface. Switched off, it builds nothing.
The Performance preset turns the fog off too.

**Farseer's defaults are the owner's look:** reach 4,096 blocks, sky-height tint 2.0, light bias 0.75,
far fade bias 0.70, geometry detail 50%, hill softness 25%. LOD edge depth and width are no longer
settings; they are fixed at 0 and 32 blocks, whatever an older settings file holds.

## [0.4.145] - 2026-10-13

**A simpler settings window.** An Advanced settings switch, off by default and remembered, hides the
Anti-Aliasing tab and Farseer's sliders; their values stay in force, and the switch says "(changed)"
when one differs from its default. The Generate tab works through its own buttons, shows progress only
while a job runs, and no longer tells players to type a command for what its buttons do. Performance
marks its switch "(after restart)". "Load terrain while paused" no longer overlaps the draw distance.
The login notice has an Open settings button and says where the settings are; the button the mod adds
to the game's Settings page reads "Landscapes", not "Horizons".

## [0.4.144] - 2026-10-13

**Branchy leaves look like leaves.** The game tints branchy leaves inside their 3D shape rather than on
the block, so distant ones drew untinted, dark grey-brown, through every redwood and pine crown. They
are now drawn as the plain leaves of the same tree. Confirmed by the owner.

## [0.4.143] - 2026-10-13

**Distant log sides draw at their bark's colour.** The game's colour for a block is its top texture,
which for a standing log is the cut end, so distant trunks wore bark's pattern at the brightness of the
rings: a redwood's sides were about 2.5 times as bright as the game's. Sides now carry their own
colour, at every distance. Confirmed by the owner.

## [0.4.142] - 2026-10-13

**One log line instead of twelve for blocks with a "?" texture entry.** 0.4.141 named every block
whose face texture was the game's missing-texture image, which found the cause and then became noise
at every start. The first block is now named once, and the texture status line counts the rest.

## [0.4.141] - 2026-10-13

**Distant walls no longer show the game's "?" missing-texture image.** Close to the seam, the walls of
rock, ore and soil blocks were drawn with a grey "?" pattern, for a long time. Ordinary cube blocks
carry a leftover texture entry, "all", that is the game's "?" image; the game never draws it, because
each face has its own texture. The mod's wall picker skips a wall texture that matches the block's
top (a rule added for redwood trunks), so on a block whose faces all share one texture it skipped
every face and landed on that entry. A texture that is the "?" image is now refused, and such walls
use the block's own texture, which for these blocks is exactly what the game draws. Confirmed in
play near the cliffs where it was reported.

## [0.4.140] - 2026-10-13

**No more shader errors in the log at startup.** Every session logged six "Link error ... Missing
entry point" errors for the distant terrain and water shaders, and the game's end-of-startup summary
("Captured N issues during startup") printed them a second time when the world opened. Nothing was
broken - the shaders compiled a second later - but the red lines looked like a fault in any bug
report. The mod built its shaders a moment before the game had loaded the mod's shared shader files;
it now builds them during the game's own shader reload, when those files are present, so the first
build succeeds. If that reload ever failed to reach the mod, the first frame builds them instead. Any
real shader failure is now reported as an error from the first attempt. Confirmed: the log says
"shaders ready after 1 attempt(s)" and has no link errors.

**Licence: GPL-3.0 only, with a Vintage Story exception.** Doden's Landscapes is now licensed under
the GNU General Public License version 3 only (`LICENSE`), copyright Doden, with an additional
permission that allows combining it with Vintage Story and the libraries the game ships with
(`NOTICE`). Anyone may use, study, change and share it; publishing a modified version, or another
work that includes this code, requires releasing it under the same licence with its source. The MIT
notices of the work it adapts - AliasFactory's Vintage Horizons, which it began as, and Badgerson's
Farseer - are reproduced in `THIRD-PARTY-NOTICES`. All three files ship in the zip.

## [0.4.139] - 2026-10-10

**This mod no longer steps aside for other LOD mods.** Until now it went idle when Farseer, ChunkLOD
or TopoHorizon was switched on. It now always draws, and players choose which LOD mod to keep. The
`.vhdefer` command and its setting are gone; an older settings file that still holds the setting is
read as if it did not.

**A login notice about other LOD mods.** When a known LOD mod is switched on - Farseer, ChunkLOD,
TopoHorizon, Distant Vistas or the original Vintage Horizons - a window at every login names it,
explains that the two draw over each other (a flickering horizon and the frame-rate cost twice) and
asks the player to switch it off in the Mod Manager. It offers only OK and returns at every login
while that mod is on. Otherwise a general reminder that this mod does not step aside appears at
login until the player chooses "Don't show again"; that choice never hides a named conflict. A
Farseer switched off in its own settings does not count. The log names the same mods, which is the
only notice a dedicated-server admin gets.

**The original Vintage Horizons no longer stops this mod.** 0.4.138 stood down while it was switched
on; it is now one of the LOD mods the notice names. While it is switched on, the earlier builds'
caches are not moved, because it would still be using them. Running the two together is untested.

## [0.4.138] - 2026-10-07

**Renamed Doden's Landscapes.** The mod is now Doden's Landscapes, mod id `dodenslandscapes`, built
from - and still crediting - AliasFactory's Vintage Horizons. Chat and log lines start with
`[Landscapes]`, and every chat command starts with `.dl` instead of `.vh` (`.dlconfig`, `.dlhitch`,
`.dlinfo` and so on). The code file is `DodensLandscapes.dll`, and the network channel, asset domain,
settings files (`dodenslandscapes.json`, `dodenslandscapes-server.json`) and cache folder
(`ModData/dodenslandscapes`) carry the new id. A server running the old build and a client running
this one, or the other way round, do not see each other's assist.

**Caches and settings move over once, on first start.** The earlier builds' `ModData/vintagehorizons`
folder and settings files are renamed in place - instant, with no extra disk space - and never over a
newer file of the same name. A rollback to an earlier build therefore starts with empty caches. The
internal names of the cache format and of the all-cores collector's line in the game's start-up file
keep their old spelling, so existing files still open and the switch still recognises its own edit.

## [0.4.137] - 2026-10-07

**Horizon silhouettes no longer stop for the session after a pause.** The game throws away a
world-generation preview that is waiting when it resumes from a pause (the Escape menu in
singleplayer): its chunk thread runs one round before it releases the hold it took when pausing, and
a preview picked up in that round is discarded unanswered. The mod read the silence as a frozen world
generator, stopped previews for the session and warned that leaving the world might hang. It now
checks whether the game's chunk thread is still working: if it is, an unanswered preview was lost and
is asked for once more; a preview lost twice is given up. A generator that has genuinely stopped is
still caught as before.

## [0.4.136] - 2026-10-07

**The temporary stand-in recorder is removed.** The owner played 0.4.135 on a fresh world and
accepted its fix for coarse terrain over the game's own ground; the per-minute `stand-in check` lines
are gone. `.dlstandin` remains as a session switch.

## [0.4.135] - 2026-09-29

**Coarse stand-ins cover only the part that is waiting.** When a finer piece of distant terrain is
not ready, a coarser piece is drawn in its place so there is never a hole. Until now that piece
covered its whole area, up to 1-2 km across, even where the finer terrain beside the missing piece
was ready; it now covers only the missing quarter, and the rest draws its own finer terrain.

**Freshly generated chunks are handed to the game within a frame or two of the game building them.**
The game announces a new chunk before it has built it, so the mod's first check found nothing and
the chunk waited for a slow background recheck while both drew it. Announced chunks are now
rechecked every frame until the game's mesh is up. Which ground the game owns is decided exactly as
before; only the timing changed.

**New ground no longer waits on disk reads** for coarse pieces that do not exist yet, so its finer
terrain arrives sooner.

`.vhstandin on|off` switches the first two back and forth for a comparison in the same session; it is
not saved, and every session starts on. A temporary diagnostic writes a `stand-in check` line to the
client log each minute: how many coarse pieces covered ground the game draws, and how long fresh
chunks waited before the hand-over. A coarse piece that sat over the game's ground for half a second
or more also gets a `stand-in:` line of its own. The diagnostic is removed once the fix is confirmed.
Not yet seen in play.

## [0.4.134] - 2026-09-28

**All-cores garbage collection, as an opt-in setting.** A new **Performance** tab in the settings
holds one switch, off by default. Save adds one line to the game's own start-up file,
`Vintagestory.runtimeconfig.json`, keeping a backup of the original; it applies from the next time
the game starts. Switching it off takes the line back out. A game update replaces that file, so the
mod sets it again on the next start. Switch it off before removing Vintage Horizons, or the game
keeps it until its next update. A setting made by someone else is left alone.

**The hitch recorder reports memory and the longest freeze.** Each minute's collections line now
gives the longest freeze in one frame, how many frames collections held for 10 ms or more, and the
game's memory. Its allocation total is now exact under either collector.

## [0.4.133] - 2026-09-28

**The hitch recorder names the garbage collector in use** when it starts, with any launch setting
that chose it, so a session's log says which collector it ran with.

## [0.4.132] - 2026-09-28

**The game's chunk thread rests when it has nothing to do.** On PCs with 8 or more cores, with the
game's default single world-generation thread, the thread that generates terrain never slept while
half-generated edge columns waited in its queue: it re-checked them up to 170,000 times a second
and made hundreds of MB of garbage a second doing it. It now sleeps as the game's other threads do
after a check that finds nothing, and never when there is work. Generation is unchanged: a headless
pre-generation of 961 columns took 100.7 s with the rest and 101.2 s without the patch.
`/vhchunkrest on|off` switches it for the session; `RestIdleChunkThread` in the server config
removes it entirely. It acts only where this mod's server side runs: singleplayer, LAN hosting or a
server with the mod.

**The hitch recorder's minute report no longer costs a slow frame.** It is written in the
background instead of on the render thread, where it cost 14-58 ms once a minute.

## [0.4.131] - 2026-09-28

**Less stutter while exploring: the seam fog and the distant-terrain meshers reuse their memory.**

- The stutter while exploring is mostly .NET pausing every thread to collect garbage. The seam fog
  created about 50 MB of new arrays on every rebuild, about twice a second while moving, and every
  distant-terrain mesh was copied into new arrays that were thrown away once uploaded.
- Fog rebuilds now reuse their arrays; the old field's arrays are reused once the new one is on
  screen. Meshes borrow their arrays from a shared pool and hand them back after upload. Cave
  filling and terrain capture reuse their working memory too.
- In the owner's session the fog's garbage fell from about 100 MB/s to about 1-2 MB/s, and the 1%
  low while moving rose from 51-62 to 63-103 FPS. The fog looks the same. Most remaining garbage
  comes from the game's own terrain generation.

## [0.4.130] - 2026-09-28

**The hitch recorder says who made the garbage.** Each minute's report adds how much memory was
allocated, by thread and by kind of object, which collections ran and why, and exactly what each of
this mod's own jobs allocated. Sampling costs nothing measurable.

## [0.4.129] - 2026-09-28

**The hitch recorder no longer crashes the game.** 0.4.128 crashed on opening the world-edit menu:
the menu added enough new frame steps that the recorder wrote past the end of an array. Fixed, and
any future failure in the recorder now switches it off with one log line instead of stopping the
game.

## [0.4.128] - 2026-09-26

**The claims the savegame sweep records are now read back from the save file, as intended.**

- After each autosave the mod re-reads the columns it captured, so its record matches what is on
  disk. The answers were only collected by the background audit, which starts after the sweep
  finishes, so on a world whose sweep ran longer than about three minutes this step gave up for the
  rest of the session. Nothing was lost - those columns were checked again at the next start - but
  the step never worked. It now works in every phase, ahead of the audit.

**Hitch recorder (`.vhhitch`, on by default).** Once a minute it writes the frame-time lows to the
client log, and for the slowest 1% of frames what was unusually slow in them - a step of the game's
own frame, this mod's drawing, or a garbage-collection pause - plus the background work the
singleplayer server did. `.vhhitch off` stops it; `.vhhitch` writes the current minute now.

## [0.4.127] - 2026-09-22

**Catching up with a server runs at the server's speed.**

- In 0.4.126 a downloaded section kept its place in the 32-at-a-time fetch queue until the next save
  to disk, and saves happen every 30 seconds. The first dedicated sandbox test measured catch-up at
  about one section a second, where the server serves eight. A full re-check of a large world would
  have taken hours instead of about half an hour.
- A merged section now frees its place at once and waits for its save without being fetched again.
  It still leaves the owed list only once saved. In the same sandbox a rejoin fetched, merged and
  saved its 18 owed sections within about 30 seconds, and a full re-check of 59 sections took 31
  seconds.

## [0.4.126] - 2026-09-22

**A returning player gets what changed on the server while they were away.**

- The server numbers every section it saves with a version that only grows. On an existing server
  cache this is added in place the first time 0.4.126 opens it, with a log line saying so. It took
  62 ms on a copy of the owner's 1.85 GB cache, and nothing is discarded.
- A player's game records the version it has caught up to and the held sections still owed. On
  rejoin the server lists every level-0 section saved since. The game re-downloads the ones it holds,
  nearest first and only within the server's serving range, merges them with the newer copy winning,
  and saves its progress as it goes. While a player is online the same announcements replace the old
  live refresh, so a change made while they play reaches them the same way.
- The first join after this update, or after a server's LOD cache is deleted, rebuilt or written by
  an older mod version, re-checks every section the player holds, in the background, once.
- Older clients and older servers behave exactly as before; the new message fields are ignored by a
  peer that does not know them. Integrated singleplayer keeps reading the server's cache directly.
- The seam fog's defaults are the owner's tuning from Session 108.
- The server's `/vhserver` status reports the cache's version, how many players sync by version, and
  the join and live spans sent; the client log reports each join's catch-up and when it is caught up.

## [0.4.125] - 2026-09-21

**The seam is hidden by a shallow strip of fog, the bank above it can be seen through, and fog
left behind by a moving seam dissolves.**

- A strip of fog about 3 blocks deep now lies along the seam and hides the stepped edge on its own.
  Before, the dense part of the fog filled the bank's full height, so the whole wall had to stay
  thick. The strip is as wide as the staircase strays from the seam's rounded line, plus a small
  margin, and frays out at its edges in lobes so it reads as low mist rather than a stripe.
- The strip rests on whatever surface the camera sees near the seam, not on a rough average of the
  seam's height. On a slope that average can be several blocks off, which would bury a 3-block strip
  on one side and float it on the other.
- The rest of the bank keeps its shape but is much thinner: its density is set by how see-through
  it is from the side, so Farseer terrain shows through it, veiled. In the offline mock-up about half
  of the hills behind the fog show from ground level, against 2% in 0.4.124 on the owner's dials.
- When cached terrain loads in and the seam moves on, the fog that covered the old seam no longer
  vanishes in one frame. It thins, lowers and breaks into wisps over the **Fog fade time**, 0.8 s by
  default, while fog over the new seam appears at once. A second update arriving mid-fade carries
  the fade on rather than restarting or cutting it.
- The Farseer tab gains **Seam strip height** (1-16 blocks) and **Fog fade time** (0-3 s). Fog seam
  density is now **Seam strip density** and Fog outer density is now **Fog density**. Because both
  densities changed meaning, a config saved for 0.4.123 or 0.4.124 has them set once to 100% and
  says so in the log; its other fog dials are kept.

## [0.4.124] - 2026-09-21

**Two fog densities, an outline that follows the terrain instead of the camera, and half the
resolution.**

- The fog's density is two dials. **Fog seam density** covers the band over the seam and the fog
  above it; **Fog outer density** covers the rest of the bank and its haze. The first blends into
  the second across the bank's shoulder, along its wandering rim, so there is no band where they
  meet. A config saved by 0.4.123 has only its densities set once, to 60% and 35%, and says so in
  the log; every other fog dial is kept. The new defaults are the owner's own tuning: coverage 100%,
  spread 40, height 24, floor 16, billow 12, edge softness 50% and quality 52%.
- The outline no longer moves as the camera turns. It had been traced only from Farseer tiles on
  screen, so turning cut the seam in different places and re-fitted its curve. It is now built from
  every Farseer tile within reach, with off-screen tiles re-checked a few per frame, and each point
  of the curve is an average of the staircase near it. Tiles entering at the far edge of the reach
  can no longer bend the fog near the player. The field's resolution follows the reach, not the
  momentary set of tiles.
- The fog is marched at half resolution and rebuilt at full resolution by a depth-aware upsample,
  so it does not bleed across the edge of a tree or ridge in front of it. Noise detail smaller than
  a pixel is skipped, very faint fog reuses the last lighting, and the field is uploaded as half
  floats prepared off the render thread.
- A ray skimming along the seam used to run out of steps before reaching distant fog, which could
  leave the far seam unfogged at the horizon. Thin fog far away is now crossed in longer steps, each
  sampled at its middle, which also slightly improved coverage from above.

## [0.4.123] - 2026-09-21

**The seam fog is redesigned as a natural bank: dense over the seam, thinning outward, wispy at
its edges and lit by the sun.**

- 0.4.122's seal was sized for a sideways view and had no noise, so seen from above it was many times
  more than opaque: a flat, crisp-edged ribbon in the raw horizon fog colour. The fog is now designed
  by how see-through each column is. Over a band measured from how far the real staircase strays
  from the rounded seam, the column is held just opaque; beyond it the bank fades steadily, further
  over Farseer, with a faint haze past its last strands.
- Toward the edges the noise erodes the bank into separate strands, stretched along the wind and
  frayed by finer thread-like noise, instead of dimming the whole pattern evenly. The bank is densest
  at the ground and thins upward under a lumpy top.
- Sunlight shades it: tops bright, undersides and hollows a cool grey, and never brighter than the
  horizon fog. It glows a little toward the sun.
- The noise comes from a small baked 3D texture whose mipmaps average detail too small to show, so
  distant fog does not sparkle.
- A **Seam fog** switch on the Farseer tab, and `.vhfog` for the session, turn the fog off
  completely: no pass is drawn, nothing is built for it, and Farseer is not held back waiting for
  it.
- Fog dials saved for an earlier fog are reset once to the new defaults, with a note in the log,
  because the same numbers no longer describe the same fog.

## [0.4.122] - 2026-09-21

**The continuous fog now guarantees enough extinction at the seam it exists to hide.**

- The first 0.4.121 screenshot showed a smooth, organic bank without the old card lines, but a
  bright stepped ownership strip remained visible through it. Raising density, coverage, spread
  and the other controls could not close the gap without sacrificing the rest of the look.
- A broad smooth core now lives inside the same raymarched medium. It uses the unwobbled signed
  distance, so noise cannot punch a crack through the exact handoff, but retains the field's smooth
  outer and open-end fades and introduces no surface or second draw.
- The core is normalized by its LOD-side width and the renderer's per-block extinction. Coverage
  selects target optical depth 3.0–4.5; the 25% default gives 3.375, more than 96% absorption before
  billows and Farseer spill contribute. Fog density still scales everything and zero still disables
  the pass.
- The coverage help now distinguishes the seam-sealing core from the organic outer bank.

## [0.4.121] - 2026-09-20

**Intersecting fog cards are replaced by one depth-aware continuous volume.**

- The exact directed 32-block ownership frontier is traced into paths, simplified, rounded and
  densely resampled. A separable squared Euclidean distance transform produces a bounded RGBA16F
  field carrying effective signed distance, seam-ground height, unsigned skip distance and open-end
  fade.
- One full-screen triangle reconstructs a ray from primary depth and integrates transmittance
  through that field. Adaptive empty-space stepping, spatial dithering, world-anchored billows,
  rim wobble and the asymmetric Farseer shoulder retain the atmospheric look without any internal
  sheet, slice, fan or card intersection that can become a hard gradation line.
- Field rasterization runs from an immutable main-thread snapshot on one background job. Revision
  checks reject stale results, only the render thread uploads GL state, the first field gates
  Farseer visibility, and a valid old field remains while its replacement builds.
- `Fog layer detail` is now `Fog quality`; its persisted internal field remains compatible, while
  the visible dial controls raymarch precision rather than geometry count. Seam height changes now
  participate in the rebuild signature.
- The post-OIT RGB-only/read-only-depth composition and fail-visible Farseer shutdown remain
  unchanged. The owner reports that the fog itself looks much better.

## [0.4.120] - 2026-09-20

**The ownership staircase became continuous rounded fog paths before the representation changed.**

- Directed boundary edges are traced into maximal open paths and loops, simplified within the fog
  reach, resampled, corner-cut and resampled again. Turns therefore form a fluid centreline instead
  of following every square chunk tooth.
- Only true open path ends receive a swept rounded fade. The wider Farseer-side shoulder and
  guarded wobble remain.
- The owner reported the outer shape better, but distant screenshots showed that alpha stacking
  inside the retained cards still produced hard gradation lines. That observation directly led to
  0.4.121's representation change.

## [0.4.119] - 2026-09-20

**Claims are recorded after the world saves, and the arms that run after the sweep can be seen.**

- A column's claim used to carry the fingerprint read at world start - before the column was loaded.
  Loading a dormant column is itself what changes it: the engine catches up its transient blocks,
  snow and block entities on the way in, the capture reads the corrected column, and the next save
  then leaves the claim describing a file state this cache never held. Measured at 7.0% of claims on
  0.4.116 and 3.8% on 0.4.118. Taking a durable capture and claiming it are now two steps, with the
  world-save event scheduling a re-read a few seconds later and the claim taken from what the file
  then holds. A column with a capture still queued, or one no longer durable, is left waiting.
- Three fallbacks are deliberate: with no read path the claim is written from the startup reading as
  before; a session that ends with columns still waiting claims them the same way, because losing a
  save interval's proven captures would be worse than a stale claim; and re-read batches unanswered
  three times say so once and turn the refresh off for that session.
- The background audit and the dormant-terrain snow refresh both begin when the startup sweep
  finishes, and the status line only printed while a job was unfinished - so both ran for nine
  minutes on the owner's world with the log silent about either. The sweep now carries a signature
  of what its background arms have done, and the status line prints while that moves and stays quiet
  when it does not. It also reports how claims were recorded.
- The fingerprint-rule purge announces itself whenever claims are really dropped, not only when a
  rule marker was already stored - which is why 0.4.118 dropped 2,323 claims without a word.

## [0.4.118] - 2026-09-20

**The savegame fingerprint covers the landscape instead of the whole stored chunk row.**

- Hashing every byte of a chunk row made a berry bush's growth timer cost the same reload as a
  landslide. Measured on the owner's world across 25 days of play, 13,754 of 62,390 columns moved
  their fingerprint and 17.8% of those moved only for state distant terrain cannot show: bushes and
  mycelium and transient blocks ticking, creatures walking past, light, and other mods' per-chunk
  data. The hash now keeps blocks, fluids, the contents of chiselled blocks, the layer count and the
  structural markers, and drops the rest. On his real world this turns 13,754 flagged columns into
  11,307, with no column flagged that the old hash did not already flag.
- Which block entities count as chiselled is resolved from the game's own block registry at world
  start rather than named in the mod, so a mod's own microblock variant is covered instead of
  silently dropping out of the fingerprint. Decors are excluded on the owner's decision.
- The rule is an exclusion list: a field a future game version adds still counts as a change. A row
  that does not parse as the expected shape is hashed whole, which is the previous behaviour.
- Stored claims carry a rule version and are dropped when it changes, with a line naming how many,
  because a claim made under an older rule can never match and would report its column as changed
  forever. They are also dropped now when a cache-format purge deletes the sections they describe -
  previously those claims survived and let the sweep skip terrain the cache no longer held.

## [0.4.117] - 2026-09-20

**The sweep says what it is doing, and a status number stops reading as an alarm.**

- The sweep's own status now prints once a minute beside the cache-work line while work is running,
  with no environment variable needed. The owner cannot copy text out of game chat, so anything
  required to answer "what was the mod doing while that happened?" has to reach the log by default;
  his 0.4.116 session could not be explained from his log for exactly this reason. The p95/p99 phase
  and allocation dumps stay development-only behind `VINTAGEHORIZONS_STATS`.
- The cache-work line printed an oldest-dirty age beside the dirty count as though the two described
  one backlog. They do not. A section stays dirty while it keeps changing, and its age runs from
  when it first became dirty, so during a sweep the coarse parent sections are re-dirtied
  continuously by mip propagation and age without bound while the writes keep up. The line now says
  the oldest has been *changing* that long and prints the real storage queue depth beside it.
- **No storage-pressure brake was added**, against the plan's own §11.3 direction. The save queue is
  already bounded, the dirty count never approached its limit, and the alarming age was never a
  backlog signal - gating the sweep on it would have throttled it permanently for a benign reason.

## [0.4.116] - 2026-09-20

**A background audit, and a dormant arm revived after seven weeks.**

- The audit re-reads a rotating slice of the world through the private savegame path and compares
  it against what this cache proved it captured. Watching changes as they happen is not airtight: a
  column can unload before its capture runs, a crash or a capture error loses one, and terrain
  edited while the mod was disabled is invisible. Those failures are silent and permanent, and
  nothing else in the design would ever notice them.
- A mismatch drops the claim, forgets the stored fingerprint so nothing skips the column meanwhile,
  and asks the engine for it through the ordinary load path. The audit only ever disputes claims
  this cache makes: an uncaptured column is not an audit failure, or it would re-report the whole
  uncaptured world forever.
- `AuditColumnsPerSecond` defaults to 16, which walks a 57,600-column world about once an hour, and
  0 disables it with no residual cost. It waits for the startup sweep to finish, which after first
  adoption takes minutes because most columns are skipped.
- **Automatic dormant-terrain snow refresh has never run.** `verifying` was set when the absence
  verifier started and never cleared, and the sweep's tick handler returns immediately while it is
  set, so every tick after the startup sweep has done nothing since `0596d30` (2026-08-02) -
  including in the accepted 0.4.64 baseline. The snow canary and its regional campaigns have
  therefore never executed once. Nothing reported it because the status line reads configured state
  rather than whether work happened.
- Reviving it switches on a path that issues engine priority loads with none of the brakes added
  since, so the refresh arm now takes the same capture-backlog brake, engine-generation gate and
  player-activity hold with its rate floor. Enabling it bare would have undone 0.4.111 and 0.4.112
  where nobody was looking.

## [0.4.115] - 2026-09-20

**The sweep's snow-candidate rule is enforced in one place.** No behaviour change. The load pass's
per-column outcome is now an explicit decision with the snow rule attached, rather than an ordering
inside a loop that each new branch has to remember. 0.4.113 had added exactly such a branch, and its
correctness rested on where one line sat. The rule is asserted over every outcome rather than the
ones that exist today, along with the rule that only a real load spends the rate allowance.

## [0.4.114] - 2026-09-20

**Sweep telemetry for the savegame read path.** The periodic line reports columns loaded, columns
already captured, fingerprints recorded and where existence came from, so the path can be diagnosed
from the log rather than only through `/vhserver`. Also corrects the index's completion line, which
quoted its own column count as though it were the number of engine probes replaced.

## [0.4.113] - 2026-09-20

**The startup sweep reads the savegame instead of probing the engine.**

- The probe pass is gone when the read path is available. It asked the engine 70,225 times at about
  320/s through the chunk thread that also loads terrain for players: 5m35s on the owner's world,
  every start, capturing nothing while it ran, and on a short session the sweep never got past it.
  The whole-world index replaces it and covers the whole world rather than the probe square, so edge
  columns have better neighbour knowledge than before.
- A column is skipped only when the savegame's content fingerprint and the cache's proven one are
  both known and equal. Either being unknown means "assume changed", which is the prior behaviour.
- A submitted column earns its fingerprint only once its capture has reached the durable row, never
  when its savegame row was read. Recording the latter would leave a column whose capture failed
  carrying a fingerprint that matches an unchanged file forever, invisible to both the next sweep
  and the audit.
- The rate allowance now bounds loads rather than decisions, so a world where nothing changed walks
  its spiral at the tick budget instead of one allowance at a time.
- Sandbox-verified: first adoption read 62,098 columns in 6.4 s with no probe lines at all and
  recorded 1,905 fingerprints; the restart read them back and skipped exactly those columns.
- Underneath it, a private read-only savegame connection on its own thread with journal-mode
  detection, batch pacing, busy handling and self-disable, plus per-column content fingerprints and
  a `ColumnFingerprint` table added to the cache with no schema bump. Any failure falls back to the
  probe pass with a named line.

## [0.4.112] - 2026-09-19

**A held savegame sweep is now slowed, not stopped.**

- 0.4.111's quiet window was renewed by every chunk-boundary crossing, so a player moving faster
  than 32 blocks per five seconds - 6.4 blocks/s - kept renewing it before it lapsed and suspended
  the sweep for as long as they kept walking. Nothing chose that threshold; it fell out of two
  constants picked for other reasons. Measured on the frozen world: about 880 sections/min with the
  pre-gate scheduler, about 110/min held at 5.33 blocks/s, and one whole minute at 7/min at
  6.67 blocks/s.
- A player hold now clamps the rate to `FloorPerSecond`, one eighth of the configured rate and 2/s
  at the default 16/s. The floor is drawn from its own tick allowance that only held ticks spend,
  so a long hold cannot release a catch-up burst. The engine-generation gate stays absolute: it
  means real generation is in flight, and there is nothing to be polite about.
- Same-session A/B on saved terrain with the frozen seed restored per run: the 1% low moved 104.6
  to 103.2 FPS and the 1% tail 9.56 to 9.69 ms, both inside run variation, for 193 columns loaded
  under hold where the control loaded none. Hold counts were unchanged at 1,618 against 1,616, so
  the gate still fires identically and only the trickle is new.
- The sustained virgin-frontier comparison that motivated this is also complete. The pre-gate
  scheduler costs 22.3% of the 1% low and 28.7% of the frame-time tail there, close to its cost on
  saved terrain, and ages the storage queue from 57 to 171 seconds; 0.4.111 recovers most of it. On
  a virgin frontier the player gate is not the binding one - real generation is permanently in
  flight, so the absolute engine gate holds nearly every tick by itself, and the floor never fires.
- Adds `bench/routes/sweep-virgin-frontier.txt` and `-fast.txt`, whose corridor frontier was read
  read-only from the frozen seed rather than assumed.

**Known open:** no in-game play verdict on 0.4.112; whether the floor is the right size;
multi-player fairness; and the snow-refresh arm, which still issues priority loads with no gate of
any kind.

## [0.4.111] - 2026-09-19

**The startup savegame sweep now yields while players are streaming terrain.**

- A controlled frozen-profile integrated-singleplayer A/B confirmed the risk traced in 0.4.110.
  During the priority-load phase, sweep on and off averaged 315.5 and 316.4 FPS, but the sweep
  worsened the 1% low from 110.3 to 88.3 FPS, the 1% frame-time tail from 9.07 to 11.32 ms and RSS
  from 7,578 to 8,820 MB. Average FPS alone hid the player-facing tail cost.
- `CurrentGeneratingChunkCount` was tested as the primary brake at thresholds 8 and 1. It did not
  observe ordinary saved-column priority pressure at the scheduler's cadence, although it became
  visible during real world generation. It remains a secondary threshold-1 guard.
- A new/rejoining player or any player's chunk-boundary crossing now opens a five-second quiet
  window in which the startup load pass issues no new priority loads. Movement by any player extends
  the window. Stationary players and no-player servers still allow configured-rate progress.
- The sweep retains its bounded fractional allowance, so a quiet window cannot produce a catch-up
  burst. The 32-column capture brake, complete-neighbourhood safety rule and generates-nothing
  promise are unchanged. Status and periodic telemetry report player holds, engine holds and the
  observed engine-queue peak.
- The follow-up measured 109.0 FPS 1% low and a 9.17 ms tail, effectively matching the sweep-off
  control's 110.3 / 9.07, with no capture drops/errors. It recorded 1,621 player-activity holds and
  209 engine-pressure holds while still doing useful sweep work during quiet startup time.
- The same restored route was used throughout. A direct before/after save comparison showed that it
  was mixed rather than purely generated terrain: its endpoint's view-distance halo added 178
  `mapchunk` rows and 2,136 vertical `chunk` rows. This validates yielding during the late real
  generation, but a sustained virgin-frontier comparison remains open.

The probe-phase pair had a possible tail difference but conflicting average/median movement, so no
probe scheduling change was made. The terrain-change plan remains separate: 0.4.111 decides when
necessary loads may run; fingerprints and a clean marker are intended to decide whether they are
needed at all. Protocol/blob/schema remain `1 / 4 / 6`; both silhouette stores remain schema `1`.
The Release build is warning-free, 25,190 assertions pass, and the verified/copy-installed 43-entry
package has SHA-256 `06BE22051686FF8F865B53557920D2037AB46141CA4B8D8541F36FAD2961D1AA`.

## [0.4.110] - 2026-09-18

**The seam fog reaches past its ends, and its corners are round (0.4.109-0.4.110).**

- Each fog strip used to stop at its own grid vertex at full density, so wherever the ownership
  frontier did not carry straight on it ended in a wall, and a ninety-degree turn left one empty
  quadrant beside it. A strip now fades its own geometry one spill past any end no boundary edge
  continues collinearly, in its upright sheets as well as its flat ones. Straight runs are
  untouched. The separate corner cap is gone: two swept ends fill the quadrant between them with
  real volume instead of a thinner flat patch whose join stayed visible.
- Quads are split along the diagonal joining their two heavier corners, so a fading end's one dense
  corner lies on both triangles and its density decays over the whole quad. Ordinary strips have
  equal weights on both diagonals and keep their original split.
- A swept end is closed as an arc rather than squared off, so a strip's footprint is its segment
  dilated by the spill. The square footprint 0.4.108 and 0.4.109 used protrudes past the
  neighbouring strips at every turn, and on the chunk-grid staircase the frontier normally follows
  that produced a regular sawtooth along both rims. This reverses the "full spill-by-spill square
  footprint" decision recorded for 0.4.108.
- The fog's crossing profile now travels separately from its density, so the shader bends it into a
  smooth shoulder and pushes the rim in and out with a two-octave world-anchored wobble. The fine
  octave, near the 32-block cell size, is what dissolves the grid's teeth; a broad octave alone only
  slides them sideways. Removing the spikes also thins the rim; **Fog spread** is the dial for that.
- **New control, Fog edge softness** on the Farseer page: how far that wobble moves the rim. Zero
  restores the bare geometric edge. It persists and previews live like the other fog dials.
- **Fog drift speed now works.** The shader offset its noise by elapsed time multiplied by the live
  dial, at 0.006 noise units per second — under a block per second at ordinary billow sizes, and
  invisible at seam distance. Because the offset was time times speed, every change to the dial
  displaced the whole pattern by the elapsed time, which was the only motion the fog ever showed and
  it stopped the moment the slider did. Drift is now integrated from the frame delta and applied as
  a world distance, 6 blocks per second at speed one, so the dial sets a rate and the billow-size
  dial changes the billows' size rather than their pace.

**Farseer was cleared of the exploring-is-slow report.** Measured from the owner's own server log:
2 lattice probes and 2 previews in eight minutes, standing aside on about 73% of its ticks, about
0.3 tiles/s of traffic, its whole 4,096-block disc already exhausted with 1,086 tiles in the store,
and its height intake a free by-product of columns the server was loading anyway. Moving re-centres
the demand every 256 blocks and restarts the scan, but already-probed positions are skipped, so the
new work is only the leading crescent — about nine tiles per 256 blocks travelled. The savegame
sweep was the producer loading 7-14 columns/s in that window; unlike Farseer it does not yield to
the engine's pending-chunk count, and it is centred on spawn rather than the player. Nothing was
changed there; `dev/TODO.md` records it and the A/B to run first.

## [0.4.108] - 2026-09-17

**Volumetric fog over the exact Farseer/LOD seam (0.4.102–0.4.108).**

- Built an exact 32-block ownership-edge mask from live Farseer and installed LOD coverage. Missing
  neighbour tiles do not invent a seam, and an unchanged boundary is neither rebuilt nor uploaded.
- Replaced the rejected flat surface tint with one translucent volume made from crossing vertical
  and horizontal layers. Density is strongest on the ownership line and fades to zero at the
  lateral, upper and lower rim; world-anchored drifting billows hide repeated planes.
- Added eight persisted, live-previewed Farseer controls: fog density, coverage, spread, height,
  floor depth, billow size, drift speed and layer detail. Setting density to zero disables the fog
  pass.
- Isolated fog from the water pipeline: it samples primary depth read-only, writes RGB without
  changing primary alpha, configures ordinary blending explicitly for its one color attachment,
  and fails the Farseer session visibly if guarded GL drawing fails.
- Corrected the final runtime `InvalidOperation`: the shader's float reach uniform had been uploaded
  through the integer overload. The owner then described the volumetric result as “very good.”
- Moved the atmospheric veil after water/OIT so transparent water cannot repaint a sharp chunk edge
  over it. Water shaders, depth, revealage, ownership and shared terrain readiness are unchanged.
- Added layered caps at real ninety-degree turns. 0.4.108 extends them through the full square spill
  footprint while keeping every outer vertex at zero density, removing the rounded missing quadrant
  without adding a hard square edge.

The owner called 0.4.107 excellent and confirmed the general fog/water result, but its final corner
taper still looked like a missing adjacent section. The 0.4.108 corner expansion is built and
harness-tested but not yet seen in game. Protocol/blob/schema remain `1 / 4 / 6`; both silhouette
stores remain schema `1`. Release builds have zero warnings/errors; 25,168 assertions pass. The
verified/copy-installed 43-entry 0.4.108 package has SHA-256
`3ADAB55D48C80E173400A9F690C6146FF9EB282A26DA2E000155D6FA217A088E`.

## [0.4.101] - 2026-09-17

**Farseer edge and ownership corrections (0.4.95–0.4.101).**

- Removed the visible bands introduced by the 0.4.94 buried join. The fallback terrain now keeps
  its distant height and slopes only its near edge down toward replacement terrain.
- Replaced exact-contact joins with an adjustable buried apron; its width defaults to 384 blocks.
  The apron is a frontier fallback, not a reason to lower the whole Farseer field.
- Made suppression over ready vanilla and LOD terrain mandatory, including below excavated vanilla
  ground. Farseer remains visible until replacement geometry is actually ready, preventing an
  early handoff from exposing sky.
- Removed the current frustum and camera direction from ownership. The handoff no longer changes
  merely because the player turns.
- Every installed LOD mesh from L0 through L6 now carries a compact 32-block coverage mask derived
  from the opaque top surfaces it actually contains. The stable selector uses the desired resident
  level, then a coarser parent, then finer descendants; unknown or partial coverage leaves Farseer
  present instead of overclaiming replacement.
- Farseer terrain now has camera-independent slope lighting and gentle distance-depth shading so
  overlapping hills and ridges do not collapse into one identical flat colour.

The changes respond to three observed regressions: 0.4.94's bands, 0.4.99's camera-yaw shifting and
gap, and 0.4.100's Farseer geometry drawn broadly over coarser LOD terrain. 0.4.101 has not yet been
run in game, so the visual result and runtime GLSL compilation remain open. Protocol/blob/schema
remain `1 / 4 / 6`; both silhouette stores remain schema `1`. Release and benchmark builds have
zero warnings/errors; 25,137 assertions pass. The verified/copy-installed 41-entry package has
SHA-256 `14CAC44C0C41DC26F48155DC2352A22E90EF123CE0C5B72F21B4734A99C8B392`.

## [0.4.94] - 2026-09-16

**Farseer persistence, tuning and lightweight rendering (0.4.88–0.4.94).**

- Clients keep authoritative Farseer tiles in a lazy per-world store and read the nearest stored
  terrain first on rejoin. Replies that arrive before the store path are backfilled after opening.
- The visible Settings tab is now **Farseer**. The threshold scale has more vertical room, uses the
  vanilla tab typography, puts distances below `L1`–`L6`, and applies reach changes live.
- Saved **Outline detail** and **Hill softness** controls now materially change geometry selection
  and broad worker-side feathering.
- Farseer tiles use extremely lightweight 16/8/4-quad meshes. Frustum and back-face culling remain;
  decode, meshing, publication, pruning, coverage checks and shape remeshing are bounded, and reach
  changes retain useful work rather than rebuilding the disc.
- Cached ownership is exact per 32-block chunk. At the join, the Farseer surface is buried 32
  blocks, overlaps four blocks under real terrain, and uses a minimal skirt to prevent sky slits.
  Only join tiles select the exact 32-block tier.

The owner saw instant terrain after leave/rejoin and no visual loss from the large geometry cut.
The final 0.4.94 join and shader have not yet been run; final GPU/FPS and hitch measurements remain
open. Protocol/blob/schema remain `1 / 4 / 6`; both silhouette stores remain schema `1`. Release
build: zero warnings/errors; fast tier: 25,115 assertions. The verified/copy-installed 41-entry
package has SHA-256 `718D8EFD656CE1AB186A374539A52CA426AD637C8E33DF48ACD581C65A0B56C4`.

## [0.4.87] - 2026-09-15

**Horizon silhouettes: adaptive drawing, handoff and settings (P4).**
- Each client tile is worker-meshed at 128, 32 and 8 cells per edge. The renderer selects by the
  cell's on-screen size, stitches mixed resolutions at tile edges, anchors against live cached edge
  heights, clamps uncovered sea and sinks the cached join.
- Exact 64-block cached coverage reaches the shader as a tile mask. Covered silhouette fragments
  yield inside the cached fade but may draw beyond cached terrain's far edge.
- Cached terrain and silhouettes share one classic-colour function at their fade, while the
  existing sky path remains the off result. The silhouette extent uses the existing stepped far
  projection; it owns no second camera policy.
- Shader compilation waits for the first drawable tile. A compile/load failure disables the
  feature for the session. Turning it off clears requests, tile data, worker obligations, GPU
  meshes and projection reach.
- `.vhconfig` gains a persistent **Silhouettes** tab with reach, classic-look dials, live preview,
  status and defaults. Cached draw distance and silhouette reach are handles on the General scale.
  Performance turns silhouettes off; Balanced and Quality turn them on. `.vhsilhouette` remains a
  session-only override.

No game was launched. Appearance, GLSL compilation, UI layout, GPU cost and the off-state A/B await
human testing. Protocol/blob/schema remain `1 / 4 / 6`; the tile-store schema remains `1`. Release
build: zero warnings/errors; fast tier: 25,076 assertions. The verified 41-entry package has
SHA-256 `0BEEBE9B8B8CC8561CBDB90F08B86063B7C181F92F68035A99D456B8E0E330AA`.

## [0.4.86] - 2026-09-15

**Horizon silhouettes: bounded P3 tile delivery and dedicated opt-in.**
- Current peers exchange revision manifests and nearest-first tile requests instead of pushing
  every tile. Sixteen requests may be in flight; replies are capped at 20/s per player and 80/s in
  all. Every accepted key gets a tile, explicit refusal or bounded retryable answer.
- Append-only transport generation and world-session fields reject stale worlds and preserve the
  0.4.77-0.4.85 direct-push path for older servers. Tiles/offers outside the moving reach are
  pruned.
- A dedicated admin can opt in with `EnableSilhouettes = true`; requested reach is clamped by
  `SilhouetteReachBlocks` (8,192 by default), and `SilhouettePreviewsPerSecond` is bounded. The
  automatic default remains integrated/LAN on and dedicated off.
- The builder yields to the shared automatic-generation gates as well as explicit generation
  authority.

These are append-compatible protocol-1 additions; compatibility numbers remain `1 / 4 / 6`. The
verified package has SHA-256
`E2C1935080C6DCDAB4CA54BD5DB0801D0EBBD73295F492786F7D099319D0F66D`.

## [0.4.85] - 2026-09-15

**Accepted optional silhouette accelerators.** The owner accepted the P0.3 accuracy and both
supported choices. The live builder prefers Watersheds' native sampler when both are installed,
accepts Algernon's Terrain Sampler when Watersheds is absent, and requires neither.
- The selected sampler supplies a 64-block coarse grid on a background caller.
- Captured heights and engine previews remain authoritative. One real preview refines likely low or
  coastal ground.
- A named sampler failure disables it for the session and the standalone preview path takes over.
- `SilhouetteUseAccelerators = false` keeps previews only. No correction is applied to the accepted
  measured +1.4-block lean.

Compatibility numbers remain `1 / 4 / 6`. The verified package has SHA-256
`6A4D3DD7B950DADC58E16E89F7A207B387A86DAF9A5FACFDF732EC665F997D76`.

## [0.4.84] - 2026-09-15

**Side-by-side and unexplored-land comparison (developer tools, P0.3).**
- **Every cell.** `/vhsilhouetteserver compare [radiusChunks]` measures every 4-block cell the server
  holds in a square around the caller, or around the world centre from the console. It writes a map
  of every cell, and replaces the thinned `[points]` sample.
- **Presample.** `/vhsilhouetteserver presample [radiusChunks]` asks each accelerator about a square
  before the land is generated, and keeps the answers on disk. A later `compare` measures them
  against the real terrain.
- **Scripts.** `scripts/silhouette-compare.ps1` runs both in two isolated server sessions, and
  `scripts/silhouette-compare-render.py` draws the side-by-side.
- **Labels.** Algernon's Terrain Sampler is shown as answering through Watersheds, and the status
  line no longer calls every rain-height match an old save.

**Figures (Session 95):**
- **Before and after.** Answers taken before the land existed matched those taken after at every one
  of 270,336 cells.
- **Height error:** typically 1 block, 95% within 4, and about 1.4 blocks high.
- **Land and sea:** they disagreed at 3.7% of cells, mostly lakes and the waterline.

Silhouettes still use no accelerator; the owner's verdict is pending.

Player-visible behaviour is unchanged. The compatibility numbers remain `1 / 4 / 6`. The fast tier
passes 24,936 assertions. The 0.4.84 package has SHA-256
`135187F8F94863172C60E26EBB064C764A3DDBAF0305B580E0489A4473408A31`.

## [0.4.83] - 2026-09-14

**Measuring silhouette heights on a test server (developer-only).**
- A dedicated server started with `VINTAGEHORIZONS_SILHOUETTE_MEASURE=1` keeps the worldgen heights
  of the columns it loads, so `/vhsilhouetteserver compare` can run there. No config file can turn
  this on.
- It offers players nothing. The silhouette feature is advertised, and requests are answered, only
  where silhouettes are offered.
- The comparison logs a final "finished" line.

**`scripts/silhouette-compare.ps1`** runs the accelerator comparison (P0.3) on an isolated dedicated
test server with the owner's enabled mods, after generating a fresh area.

**First comparison figures (Session 94).** Two fresh Watersheds/TerraPrety worlds:
- **Height error:** typically 1–2 blocks, 95% within 5.
- **Lean:** about 1.5–1.9 blocks high.
- **Land and sea:** disagreed at 5.9–11.6% of points, almost all at the waterline.
- **Speed:** 0.01–0.02 ms per height.
- **One function:** with Watersheds installed, Algernon's Terrain Sampler and Watersheds' sampler
  are the same height function.

Silhouettes still use neither; the owner's verdict is pending.

Player-visible behaviour is unchanged. The compatibility numbers remain `1 / 4 / 6`. The fast tier
passes 24,923 assertions. The 0.4.83 package has SHA-256
`F13602AB1440287008AC20B8CAD382C2051C358E511D2F9850DE6C80CFA1D07B`.

## [0.4.82] - 2026-09-14

This entry groups the 0.4.78–0.4.82 private test checkpoints.

**Silhouettes keep real heights and remember them (0.4.79–0.4.80).**
- **Real heights.** The server keeps the ground height of every column it loads or previews for its
  cache, so silhouettes beside explored land start from real heights.
- **The fill.** Heights in between are filled from every known height, and neighbouring tiles meet
  exactly.
- **Persistence.** Tiles are saved to their own file at each world save and on quit, and read back
  in later sessions. A world gets the file only when a player first asks for silhouettes.
- **Off switch.** `EnableSilhouettes` in the server config turns silhouettes off entirely. Left
  empty it is automatic: on for singleplayer and LAN-hosted worlds.
- **Status.** `/vhsilhouetteserver status` (admins) reports tiles, heights, previews and the store.

**Previews stop before they can wedge the world generator (0.4.78, 0.4.81).**
- **Stops.** Previews stop for the session if the world generator stops answering them for
  20 seconds, or if the server logs three errors while they are being generated. A chat line and
  a log line say which.
- **Fewer previews.** Each unexplored 512-block region is previewed once, not four times, and at
  most four previews wait on the generator.

**Accelerator comparison (0.4.82).** `/vhsilhouetteserver compare [points]` measures Algernon's
Terrain Sampler and Watersheds' own sampler, when installed, against real heights. Silhouettes do
not use either yet.

The exit hang Session 92 left open was the `bodanboys` launch at 16:04 (Session 93). On that world,
previews still stall the world generator for minutes, and leaving waits for it; the owner set it
aside.

The compatibility numbers remain `1 / 4 / 6`; the silhouette store is a separate server file with
its own schema. The fast tier passes 24,916 assertions. The 0.4.82 package has SHA-256
`D519ACDE999DDB708BD25C8420A2D1A620F32C1CA340199FBFEB68B26571A6EB`.

## [0.4.77] - 2026-09-14

**Horizon silhouettes, first look.** In a singleplayer or LAN-hosted world, `.vhsilhouette on`
asks the server for silhouettes out to 8,192 blocks; it lasts for the session only.
- **Server.** Nearest first, it previews one chunk in every 8x8 around the player to the Terrain
  pass. It keeps only heights and writes nothing to the savegame. It holds whenever an explicit
  generation job runs or the game is generating real chunks.
- **Client.** It draws a smooth surface in Farseer's classic sky-derived colour, with a flat hazy
  sea, wherever cached terrain is missing.
- **Far plane.** It widens only while silhouettes draw.
- **Wire.** Four assist message types are appended; the compatibility numbers are unchanged.

The owner saw silhouettes in game. They do not yet join cleanly with adjacent terrain. A hang at
game exit after using them is open and undiagnosed. The silhouette plan was also revised with the
owner's decisions D8–D15 (Session 92).

## [0.4.76] - 2026-09-13

This entry groups the 0.4.71–0.4.76 private test checkpoints.

**Generate World now builds permanent savegame terrain on explicit request.** `/vhworldgen` and the
Generate tab prepare an area, show the permanent-write confirmation and estimates, then drive real
engine generation under bounded queue, capture, durability, load and disk-space gates. Progress is
durable; jobs can pause, resume and stop, and an interrupted job is offered for manual resume rather
than starting silently. Only a permitted player may control it; other clients may observe status.

The default area is a circle. Its 16×16-chunk tiles begin at the player's tile, advance through
circular radial bands clockwise, and visit columns nearest-first inside each tile. The large tile
keeps persistence efficient while the overall reveal grows outward like ordinary exploration.

The integrated Settings window pauses an integrated server, so its Generate page now hands off to
standalone live controls instead of trying to start through a suspended server. Start/control
errors survive status polls, and the job no longer stalls after pause/resume or stop/reopen: tile
boundaries wait only for that job's kept leases and captured-undurable rows, not for unrelated
global capture/dirty work. The owner ultimately reported “Success.”

Correctness fixes include the 64-block L0 section's real 2×2-chunk mapping, progress credit for all
planned chunks represented by a captured L0 row, provenance-safe skipping (a cache row may be only
a transient `/vhgen` peek), and force-loaded release through the exact engine kept-list seam.
Concurrent external generation also makes the sweep's absence sample inconclusive rather than a
false accusation.

Protocol 1 gains append-compatible Generate support: `AssistWelcome.Features` field 7 and
`CanControlWorldGeneration` field 8, server-settings fields 17–23,
`AssistWorldGenRequest`, `AssistWorldGenStatus`, and status `Action` field 28. Feature bits reserve
0 for Generate, 1 for frontier and 2 for silhouettes. Protocol, blob and schema numbers remain
`1 / 4 / 6`.

Release and Debug builds completed with zero warnings/errors; the fast tier passed 24,747
assertions. The 0.4.76 package has SHA-256
`E0E9A9EC98A554334EA5E466627CD851C9DD54165B327D3456CF5F3E4CB40028`.

## [0.4.70] - 2026-09-13

**Retired the `.vhsnowline` comparison.** Its five switches each undid one part of the 0.4.40
spatial snow line, to test whether that change caused the vanilla-to-LOD handoff flash; the flash
had another cause, fixed in 0.4.53. The current snow line is now fixed in place: every vertex reads
the climate field and the snow line always comes from it, so nothing a player sees changes. The two
shader inputs the command drove went with it, and shaders compile only in game, so the edited
terrain shader is first compiled when the owner next loads a world.

Release and Debug builds completed with zero warnings/errors; 24,584 fast assertions pass. The
verified 38-entry package was copy-installed with SHA-256
`7D38C85FD533C4BC8FACACDE99AE6EC5277039E0A17C65173A81B37B3014B322`.

## [0.4.69] - 2026-09-12

**Distant terrain your game already holds now fills in from the server half's cache (0.4.68).**
A far section copied while vanilla pregen had filled only part of it used to stay that way, because
the game never took a newer copy of a section it already had. It now merges the server's copy into
its own. In the owner's world the far view went from thin walls to nearly complete ground within
minutes, with no terrain generated. When the server saves a level-0 section again later, its columns
replace the matching columns of your copy, so server-side snow refreshes still arrive; columns only
your game has are never erased. Watching the server's cache now costs a small fraction of a percent
of one CPU thread instead of about 40%.

**The server-side savegame sweep no longer outruns capture (0.4.69).** It waits while 32 columns are
queued for capture. Before, a backed-up queue let the game unload swept columns before they were
captured: 4,043 in one session.

Thin one-chunk-wide lines that stay empty in a pregenerated area are columns vanilla never finished
(pass 5 of 6). Flying near them makes vanilla finish them, and they then appear.

Versions 0.4.68 and 0.4.69 are private test builds. Release and Debug builds completed with zero
warnings/errors; 24,588 fast assertions pass. The verified 38-entry 0.4.69 package was copy-installed
with SHA-256 `BD48A3BE96ED05B3A153C94BEA2F9E77EA2BA3CE775D31EE213010BE81B3850A`.

## [0.4.67] - 2026-09-12

**World coverage fixes P1 and P2 are complete in private builds 0.4.66-0.4.67.** GPU depth-copy
validation now measures the concrete primary framebuffer, fixing render-scaled sessions where the
API's nominal frame size differs from the real depth attachment. Server cache saving is oldest-first
and performs bounded follow-up snapshots without an unnecessary 30-second delay; `/vhserver` and
the periodic cache-work log expose dirty age, save rate, capture backlog, unload drops and errors.
The owner's integrated 0.4.67 refresh run kept backlog small with zero drops/errors. The remaining
visible holes are P3: existing incomplete client copies still block fuller server rows.

Versions 0.4.65-0.4.66 were the GPU validation implementation and correction. Version 0.4.67 is the
server cache-drain build. Release and Debug builds completed with zero warnings/errors; 24,475 fast
assertions pass. Its verified 39-entry package was copy-installed with SHA-256
`402A45B0E3753B0988A46DC1C6F4D793C648F58AD6B0AC507003C11B677C4FC8`.

## [0.4.64] - 2026-09-12

**Vintage Horizons now has its own tab in the in-game Settings screen.** Open Settings from the
pause menu and choose **Horizons**; `.vhconfig` remains available as a fallback. Both routes use the
same General and Anti-Aliasing editor, with compact rows, descriptions on hover, secondary tabs
clear of the vanilla header and controls sized to keep labels inside the window. If a future game
version changes the private 1.22 Settings seam, the guarded integration leaves vanilla Settings
alone and tells the player to use `.vhconfig`.

**The LOD transition map now explains every part of the distance range.** Vanilla's current render
distance is a separate neutral band, and the coloured, labelled L0–L6 regions begin after it. Each
boundary frame matches the region it introduces. The Vanilla marker is a second real control for
the game's own render-distance setting: it uses the same 32–1,536 range, 32-block steps, mouse-up
commit and Custom graphics-preset result as the vanilla Graphics page. Changing it refreshes
automatic LOD thresholds immediately; because the value belongs to the game, cancelling the mod
page does not undo it.

**LOD terrain may continue loading behind the single-player pause menu.** A saved, default-on
switch runs the same bounded owner-thread cache and mesh work at its usual 50 ms cadence while
rendering continues; it does not unpause the world or advance simulation. The Quality preset now
keeps Far Biome Colors off, matching the deliberate default for that expensive option.

0.4.63 was the first private build of the Settings integration; 0.4.64 is the owner's accepted
layout and interaction refinement. Release build: zero warnings/errors. Fast checks: 23,227
assertions, zero failures. The verified 38-entry package was copy-installed with SHA-256
`91B2CDA032A5AE5C1E99DCA1F2B32A1D1078E697CF434AACA5932BF881856FB6`.

## [0.4.62] - 2026-09-12

**Distant ruins and chiselled builds keep their colours.** Structures built from chiselled blocks,
which ruin mods such as Better Ruins use by the thousand, used to turn almost white past the game's
own view distance while looking right up close. A chiselled block has no colour of its own: its look
is the materials stored inside it, and the part of the mod that captures distant ground on the
server cannot see those, so the block was coloured as the game's missing-texture image. Capture now
reads what each chiselled block is made of and records it as the material that covers most of its
outside, on the server and the client alike. A plank skin over a stone core draws as planks; a stone
block with a thin plank trim stays stone.

The check meant to catch the missing-texture colour now recognises it in every form. Clutter,
bookshelves and similar decorations take a colour from one of their own textures, or neutral grey
if they have none; blocks from a mod you have removed keep the game's own missing-texture look,
matching what you see up close. Ruins already in your cache turn grey when loaded and gain their real
materials when that ground is captured again, for example when you pass near them. The 30-second
report in the client log counts chiselled blocks captured as their material.

Release build: zero warnings/errors. Fast checks: 23,180 assertions, zero failures. The verified
38-entry package was copy-installed with SHA-256
`C395F437CD77FF3B5CFF75735EF4C103359C672E2463B056C0F27F590539CA73`.

## [0.4.61] - 2026-09-12

**Distant terrain no longer shimmers as you move.** Far terrain, snowy mountains most of all,
used to sparkle whenever the camera moved. Past about a thousand blocks one pixel on screen covers
several blocks but can show only the one under its centre, so the smallest camera movement swapped
a white snow top for the dark wall beside it. Distant anti-aliasing now moves distant terrain by a
different fraction of a pixel every frame and blends each pixel with where the same ground was in
earlier frames, so it settles on the average of what it covers. It touches only the mod's own
distant terrain and the sky at its very edge, never the game's own terrain, creatures or water, and
it starts where blocks become small on screen rather than at a fixed distance, so it follows any
view distance, field of view or resolution. On the owner's machine it costs about 0.1 ms of
graphics time per frame; the Performance preset turns it off.

The owner tuned it by eye in 0.4.60, and 0.4.61 makes his values the defaults: reach 2.5 px, nudge
0.5, sharpen 1, memory 0.97 while turning and 0.99 when still, safety check 2.25. `.vhtaa` sets and
reports each one; all are saved, and all are sliders on the new **Anti-Aliasing** tab of
`.vhconfig`, where changes show at once, Save keeps them and Cancel puts them back.

**LOD transition distances can follow the screen.** An **Automatic** switch in `.vhconfig` (on by
default) chooses L1-L6 from the field of view and render resolution, so every level hands over at
the same size on screen; your own distances stay saved for when it is off. `.vhdetail` gains `auto`,
`manual` and `target <px>`.

Release build: zero warnings/errors. Fast checks: 23,129 assertions, zero failures. The verified
38-entry package was copy-installed with SHA-256
`C00F84D4024E4DC4EF9980C1C6C2AF4090BBB2272C2301BD4F3E8E8F1347B715`.

## [0.4.56-0.4.60] - 2026-09-11 to 2026-09-12

Private builds on the way to 0.4.61. 0.4.56 added `.vhdiag` to show or hide the diagnostics side
panel for the session (off by default). 0.4.57 was the first distant anti-aliasing and automatic
thresholds; it looked cleaner but vibrated with the camera still, because it refused history
wherever the nudge itself changed a pixel's depth. 0.4.58 fixed that, blended the edge against the
sky and added `.vhtaa reach`; it was steady but smeared. 0.4.59 kept detail while turning,
tightened the check on snow, waited for the whole camera to hold still before settling, and added
sharpening and saved dials. 0.4.60 added the Anti-Aliasing tab. Each was verified, copy-installed
and checkpointed (`223bfbb`, `1dc2907`, `f255b08`, `c4fbbdd`, `092f518`).

## [0.4.55] - 2026-09-11

**Standing logs now use bark on their walls instead of repeating the cut end on every face.**
Version 0.4.54 expands each live block-texture table slot with separate X- and Z-wall textures and
means, with the previous top texture as the fallback. The owner confirmed the general correction
but found that Redwood quarter-trunks still showed rings: their shape uses bark correctly, while
unused block-file face names call both north and up the cut end. Version 0.4.55 makes wall lookup
skip the already-selected top texture and continue to bark; a sideways-log control preserves real
wall-facing cut ends. `.vhwhy` and `.vhholes` also write their reports to the client log.

**The source cause of the dark rim around icy mountain summits is fixed in 0.4.55.** A staged
0.4.54 capture showed vanilla liquid depth completely clear while the mod-added liquid-depth mask
covered the entire glacier-shaped summit. All `EnumBlockMaterial.Ice` blocks—including solid
transparent glacier ice and opaque packed glacier ice—had been classified as water. That waved
glaciers, rendered them through the water path, and submitted them to the quarter-resolution liquid
depth that drives underwater murk. Ice is now ordinary solid distant terrain. Stored palette flags
are refreshed from live block data on load, so existing caches need no purge or re-exploration.
The visual result and the new opaque distant-ice appearance still await the owner's in-game check.

Release completed with zero warnings/errors and 22,984 assertions passed. The verified 34-entry
0.4.55 private-test archive was copy-installed without touching older zips; source and installed
copies have SHA-256 `F6D61EDEC20E46CDC9BF563F1F24FE52F63287284E4F6AD296462B247BC4F9B5`.
The exact 0.4.54 artifact source was recovered and committed as `21d2e66`. At owner direction,
every future incremented private test build is now committed as an exact source/test/version
checkpoint after verification and local installation; this does not authorize pushing, tagging,
publishing, or public release.

## [0.4.53] - 2026-09-11

**The flash when vanilla terrain hands over to distant terrain is fixed.** Walking away from the
area the game draws itself, a chunk at the edge of the game's draw range could vanish for one
frame and show open sky before distant terrain replaced it. The game moves the player partway
through preparing each frame and only then decides how far it will draw; this mod decided which
chunks the game owned earlier in that same step, from where the player had stood before moving.
Whenever a step took a chunk out of the game's range, the game stopped drawing it one frame before
the mod handed it back. The lag dates from 0.4.13, which moved the mod's per-frame preparation
earlier so distant water could be prepared before the game's own water depth.

The range is now checked a second time after the game has moved the player and before anything
is drawn. That check can only hand ground to distant terrain sooner; it never takes ground away.
The owner confirmed the flash is gone. `.vhlaterange off` restores the old timing for comparison.

Release build: zero warnings/errors. Fast checks: 22,941 assertions, zero failures. The verified
package was copy-installed with SHA-256
`97B16452998681AF2BE3C04F3DE7475A1308DD80602EC31458082234C8096685`.

## [0.4.50-0.4.52] - 2026-09-10

Private diagnostic builds for the handoff flash. 0.4.50 added `.vhgap`, which logs every chunk the
mask gives to vanilla while the game is not drawing it, and `.vhgap release`, which hands such
chunks back at once; the flash was unchanged. 0.4.51 added `.vhsnowline`, which undoes each part
of the 0.4.40 spatial snow line in turn; `legacy` did not help. 0.4.52 added `.vhsnowline fetch`
and `.vhsky`, which counts sky showing below the horizon after distant terrain is drawn and logs
where each flash was and how the chunk mask stood there, with `verify` reading the mask back from
the graphics card. Its first run located the flash exactly and led to the 0.4.53 fix. The builds
passed 22,873, 22,881 and 22,928 fast-check assertions with zero failures. The 0.4.52 package has
SHA-256 `A78B0DCF786F11EDED00B4A553ECB65243B2EE050D9170A9000EDA7868BECF33`.

## [0.4.49] - 2026-09-09-10

**Distant winter state is now spatial and can use vanilla's actual snow.** The old snow threshold
was one uniform calculated under the player, even though terrain colour already had a
position-specific climate field. Crossing a warm/cold boundary therefore repainted every visible
LOD mountain on the next seasonal update. The climate field now carries a snow threshold for each
64-block cell. Loaded client/server chunks additionally record whether each LOD surface column was
actually observed and whether it was snow-covered; generated peeks remain unknown and use the
climate estimate.

Snow layers and blocks whose vanilla variant carries snow contribute to that observed answer.
Two one-bit-per-column maps preserve provenance and coverage independently through persistence
and mip construction. Parent coverage uses an areal majority, retaining snow on a tie, only when
all contributing captured children were observed. The renderer marks the existing top surface as
snow-covered and emits no extra snow slab, cube, wall or cover geometry. Fallback snow remains
position-specific. Frostable grass and foliage use vanilla's current climate/season temperature
and noise as a live colour overlay, without replacing the existing seasonal tint.

Existing terrain can now change after its first capture. Loaded chunks recapture from vanilla's
chunk-dirty event. `/vhrefresh [radius]` manually walks an area, proves which columns already
exist with the same safe-neighbourhood rule as the savegame sweep, and recaptures them without
generating missing terrain. The first automatic design continuously refreshed one full-height
chunk column per second; it was removed after review because snow changes are rare. Its
replacement polls vanilla's regional snow snapshots every 30 seconds, starts finite regional
accumulation/melt campaigns, and wakes one dormant-region canary per poll. The server setting
`RefreshColumnsPerSecond` defaults to 1, clamps to 0–16, and 0 disables the automatic path.
There is no speculative “can accept snow” metadata.

Durably updated level-zero rows now reach connected clients through an append-compatible refresh
flag on the existing key-manifest message. Integrated singleplayer detects newer sibling-cache
rows through `ModifiedMs`. Replacement decode/install is revision-guarded so a later local
capture wins, and clients rebuild mip parents locally instead of transferring every ancestor.
The section blob retains format 4 by appending optional observed/covered bitsets; old readers
ignore them, while new readers treat missing or incomplete tails as unknown. Protocol/blob/schema
remain 1/4/6.

Two handoff hypotheses were implemented and disproved as complete fixes. Version 0.4.48 rejects
mesh results whose render obligation changed after their snapshot; the owner still saw the
flash. Version 0.4.49 stops using mutable cull visibility as a continuing geometry guard and
requires uploaded vanilla pool geometry only while ownership is first gained; the owner still
saw the flash. Its runtime log recorded 158 readiness gains with **zero readiness losses, zero
range-sweep losses, zero owned cells without geometry and zero whole-section skips**, yet the
flicker remained. The clean follow-up must instrument the exact transition instead of inferring
cause from interval totals. The owner reports the snow visuals themselves look fine.

The latest Release build completed with zero warnings/errors and all **22,812 assertions** pass.
The verified 32-entry 0.4.49 test archive was copy-installed with SHA-256
`6057CBD380DEF8D745EB5650389E38EDC92E5F7B42B86C5C3413273F805855DD`.

## [0.4.39] - 2026-09-09

**Terrain and seabed continuity are restored.** This private test build completely removes the
rejected 0.4.38 engine-presence channel and all of its changes to shared terrain readiness,
ownership-mask publication and shared shader state. Apart from its higher version identity,
0.4.39 returns to 0.4.37 behavior: the accepted settled seam remains and the streaming-water
correction stays local to cached OIT pixels.

The owner tested 0.4.39 and called it acceptable. Future water work may not alter shared terrain
readiness or ownership; the residual barely perceptible water flicker is the safer failure.
Release build: zero warnings/errors. Fast checks: 22,656 assertions, zero failures. The verified
32-entry package was copy-installed with SHA-256
`1791924D1FFAEF6575EA70013079E660DE212B81ACD8229FFBF8B9AE0BB62863`.

## [0.4.37-0.4.38] - 2026-09-09

Version 0.4.37 reduces the split-second light patch when a newly loaded vanilla water chunk first
draws. Before durable ownership catches up, cached OIT water is suppressed only when the current
vanilla liquid-depth and full-resolution revealage images both prove liquid coverage. The owner
reported no holes and found the patch much shorter and barely perceptible.

Version 0.4.38 attempted to bridge the remaining frame by carrying engine-announced chunk
presence through a spare channel of the shared readiness mask. The water looked fine, but the
owner found severe terrain and seabed holes. The build is rejected in full despite 22,674 passing
assertions; 0.4.39 rolls back every part of that shared-state extension.

## [0.4.36] - 2026-09-08

**The owner can no longer tell where vanilla water ends and distant water begins in the tested
settled scene.** A staged capture proved the last pale dotted line was overlap rather than a hole:
960 full-resolution pixels received both vanilla and cached OIT water, averaging about 21%
brighter than either adjacent surface. Quarter-resolution liquid depth could say "clear" where
full-resolution revealage proved vanilla had drawn. For the visible OIT surface, revealage now
replaces that coarse answer; liquid depth remains the authority for underwater absorption.

Water material matching now includes the live animated standard-water tile, its mapped alpha,
the climate-water tint's alpha channel and vanilla's view-angle opacity curve. Owner comparisons
selected **1.3 maximum alpha, 1.6 foam and 40-block clarity** as the current defaults. The
preferred clarity changed after the surface-alpha and foam composite became correct.

Release build: zero warnings/errors. Fast checks: 22,651 assertions, zero failures. The verified
32-entry package was copy-installed with SHA-256
`E971ADFACE300CE9EB897C055A5DAF518467EA32152DB293EC1505C388454904`. The accepted source is
checkpointed at `049d0c5`.

## [0.4.28-0.4.35] - 2026-09-08

Private comparison builds established the repaired dedicated renderer on the owner's GPU and
reduced the remaining handoff to a narrow line. They added live water-tile animation, preserved
RGBA through climate-map and fallback tint paths, widened the diagnostic opacity and foam ranges
to vanilla's real working range, and separated view-angle behavior from camera height and render
distance. High and shallow views, seabed clarity, foam and alpha were compared repeatedly before
the accepted defaults were chosen. A brief movement-only blip report was not reproducible and
did not receive a speculative fix.

## [0.4.27] - 2026-09-08

Private test build. The dedicated water vertex and OIT shaders now repair the shared contracts
identified by the owner's AMD compile log: water initializes the surface-color and texture-slot
values consumed by the common vertex body, and OIT composition is called directly instead of
through a macro-renamed fragment entry point. Successful 0.4.27 runtime compilation is pending.

Required renderer failures now stay visible during development. Packed clustered terrain is
the only product opaque path; missing packed data, shader failure, upload failure or draw
failure suppresses cached terrain and logs a `REQUIRED ... FAILED` error. The per-section
opaque and expanded-indirect paths cannot silently substitute. Dedicated water is likewise
mandatory: its surface, depth, repair, junction or requested OIT failure suppresses cached
water and thin cover. The legacy water shader selector is retired. `.vhgpu off` remains an
explicit failure test and `.vhwater pipeline opaque` remains a named dedicated-stage A/B.

Release build: zero warnings/errors. Fast checks: 22,576 assertions, zero failures. The
32-entry package was verified and copy-installed with SHA-256
`FE9B34EEEF57837F4D4EEF7A6AE3762BF7D50E06C1C1A07A6F50320870070727`. It has not yet been
human-tested or runtime-compiled in game.

## [0.4.26] - 2026-09-07

Private diagnostic build. OpenGL error isolation showed that the advanced entry points,
compute/SSBO work and the private depth-copy/mip probe all pass on the owner's machine; packed
clustered terrain also reported complete command coverage. The same log exposed the real
water-path failure: all dedicated water vertex programs failed because `vhSurfaceColor` was
undeclared, and the OIT fragment failed to resolve `vhShadeWater`. Silent legacy/opaque
selection had made the resulting picture look like a valid new-renderer result.

## [0.4.24-0.4.25] - 2026-09-07

Private test builds extended the dedicated water shader with its junction, texture and lighting
inputs, and made expanded level-zero terrain carry the texture slots previously available only
to the packed representation. The owner's visual comparisons did not show the expected texture
or seam improvement; the later 0.4.26 shader log established that the water comparison had been
running through a fallback rather than the intended program.

## [0.4.23] - 2026-09-07

**The broad rectangular water band is gone.** The owner reproduced it in pure vanilla and at a
vanilla water chunk on the edge of the loaded world with no adjacent LOD chunk. Vanilla treats a
missing neighbouring chunk as empty and tessellates a vertical liquid side against that invented
air. Vintage Horizons now rejects only an outward horizontal liquid side whose neighbouring
client chunk is genuinely absent. Loaded shorelines, top/bottom faces and interior faces retain
the engine behavior. The owner confirmed the band disappeared; the narrower vanilla/cached-water
handoff remains.

## [0.4.19-0.4.22] - 2026-09-06-07

Private diagnostic builds separated surface texture/light experiments, depth coverage and the
remaining moving marks. Repair removed the scattered blips in the tested view while the broad
band remained exactly unchanged. Moving to the cache edge and then testing pure vanilla broke
the assumption that the broad band was produced by cached water.

## [0.4.18] - 2026-09-06

Private test build. Cached water geometry now supplies missing liquid depth at the ownership
junction, only where vanilla's frozen depth image is empty. The owner reports seam blips gone
with `.vhwater junction on`, even with repair off. Scattered blips away from the seam remain
when repair is off, and the broad band is unchanged. Surface color and ownership are preserved.
Captures can compare mask-only, junction and repaired depths within one frame.

## [0.4.17] - 2026-09-05

Private test build. Dedicated cached water uses vanilla's OIT transparency stage, with
`.vhwater pipeline opaque|oit` for comparison and an opaque fallback. Frame identity, render
state restoration, stage-aware captures and water/depth GPU timing accompany the move.
The owner saw no visual difference and logs confirmed both paths ran. This did not fix the seam.

## [0.4.16] - 2026-09-05

Private test build. Extracted dedicated water shaders and shared geometry/appearance includes.
The owner found `.vhwater shader legacy|dedicated` visually identical in the tested view.

## [0.4.15] - 2026-09-05

Private test builds 0.4.11–0.4.15 established ground murk, cached liquid-depth coverage,
explicit sampler registration, intermediate captures and bounded depth-hole repair. The
owner found murk through cached water useful; repair removed scattered pale blips but left
the seam pattern. The broad band survived. See Session 79 for evidence and rejected hypotheses.

## [0.4.10] - 2026-09-04

**Ground under water is darkened by how deep it is.** Water swallows one light level per block,
so the game draws a lakebed under eight blocks at 70% of the shore beside it and one under
twenty at 26%. Cached terrain stores no per-position light at all - one sky-exposed brightness
multiplies every surface in the world - so distant water read as flat paint over a bed as bright
as an open field. The depth comes out of the cache you already have, so an existing world gains
it with no re-exploration, and it costs +0.33% of the mesh. `.vhwater depth on|off`.

**Distant water carries the game's own wave where it meets the game's water.** Vanilla pushes
every liquid vertex up and down - a tenth of a block on a pond, up to a whole one on the open
sea - and ours was flat, so where the two met the game's surface dipped below ours and left an
opening. Water now keeps one quad per block within a block of every vanilla chunk edge, which is
the only place a seam can land, and takes the engine's own displacement there. +0.99% of the
mesh, against +16% for doing it everywhere. `.vhwater wave <blocks>`.

**Water is no longer shaded by which way it faces**, because vanilla's water is not. It made no
difference while cached water was a flat plane and drew a bright crease along every chunk edge
once the surface started to move.

**Cached water no longer paints permanent shoreline foam over every ocean.** The game's foam is
a shallow-water effect that switches itself off past a block or two of depth; ours had no way to
read depth and assumed the shallowest case everywhere, adding about a third of the water's own
brightness to every lake and sea.

**A fresh install now draws cached terrain to 4,096 blocks**, and the settings window's Defaults
button agrees with it. A new config said unlimited while the button said 32,768, so pressing
Defaults changed the setting rather than resetting it. Existing configs keep their own value.

**Settings window:** the preset drop-down moved off the right edge and the cost words gained a
"Cost" column heading.

**Seasonal colour maps upload one column instead of the whole store** - two kilobytes rather than
136. It measured no frame-time change; kept for the memory and a simpler shader.

## [0.4.1] - 2026-09-03

**Close Biome Colors covers LOD L0-L2 again, as it did before 0.3.197.** It was narrowed to L0
alone in 0.3.197 because the settings window's own description said "L0 terrain", and the code
was changed to match the description rather than the description written to match the code. The
effect was to halve the distance distant ground wears its own biome colour - roughly 2,048 blocks
down to 1,024 on default thresholds - and to bring the point where it hands over to the biome you
are standing in twice as close. Nobody asked for that.

The window now reads "L0-L2" and "L3-L6", which is what the renderer does and what the frame-time
measurements were taken against.

## [0.4.0] - 2026-09-03

Milestone promotion at owner direction. Source-identical to 0.3.197.

**Distant terrain costs measurably less to draw, and what it draws is now yours to choose.**

The owner measured 360 fps on 0.3.127 against 285 on 0.3.194 in the same scene, and about
half of the difference could be found by switching features off. The other half could not,
because it was not a feature: it was work every vertex of distant terrain paid whether or not
anything on screen ended up showing it. A vertex fetched its fallback colour from a texture
where an older build read it from a small table and paid nothing; it carried eleven extra
numbers to the pixel stage for a block texture only a thin ring near the seam ever reads; and
it did that three million times a frame.

Measured in an isolated world at one viewpoint, with the same geometry drawn before and
after: 1.91 ms a frame down to 1.81 ms, and with every optional feature switched off it now
measures exactly what 0.3.127 did. What is left above that baseline is the features
themselves.

**`.vhconfig` is one page again, and every visual feature on it is remembered.** Seam
blending, close and far biome colours, varied tree colours, slab terrain and water effects
each have a switch, a cost, and an explanation on hover, with Performance, Balanced and
Quality presets. These were session-only settings for several builds - anyone who turned one
off to get frame time back had it on again at the next launch, which is the wrong default for
the people they exist for. The `.vh*` commands that set the same values now save through the
same path, so the window and the commands cannot disagree.

**Far Biome Colors is off by default.** It is the single most expensive thing the renderer
can be asked to do, and not paying for it is most of what this release recovers. Quality
turns it on.

Not yet seen in game: the settings window is source-traced and harness-tested only.

## [0.3.194] - 2026-09-03

**Seam speckle returns to 0.15.** The per-block brightness variation at the seam was reduced to
0.08 on 2026-08-31, because at the time it was the only variation cached ground had - one flat
colour per block type across a whole chunk - and against that it read as scattered noise rather
than as texture. Distant terrain now carries the game's own per-position seasonal colour, so a
single chunk holds real colour variety before any speckle is added, and the owner reports the
original amount reading as texture again. The number is what it was; what it sits on is not.

## [0.3.193] - 2026-09-03

**Distant forests still turn unevenly, at about a third of the price.** The per-position seasonal
variation added in 0.3.187 cost about 40 frames a second in the owner's test scene, and most of
that was being spent where it could not be seen. The variation was drawn across the three nearest
detail levels, fading out only once one cached voxel covered eight blocks. But a cached area holds
the same grid at every level - a coarse one costs the same to draw, it simply covers more ground -
so the bill is set by how many levels are included, and the nearer levels are not the smaller
ones. In a measured view of 110 drawn areas the split was 31 at the finest level and 57 at the
next: fading out at eight blocks charged 97 of them for a variation already down to just over half
strength by the third level.

It is now drawn at the finest level only, where one cached voxel is one block and the variation
appears at the scale the game itself draws it, beside the vanilla trees it has to match. Measured
at the same scene: 292 fps across three levels, 300 at one, 310 with the feature off. No visible
difference between one level and three. `.vhtint leafwide on` restores the wider reach.

## [0.3.192] - 2026-09-03

**Half the seasonal variation's per-vertex cost removed with no change to how it looks.** Working
the variation out meant evaluating the game's value noise four times for every vertex of distant
terrain, every frame - and two of those four produced only the season *column*, which moves the
year by three parts in a hundred and twenty eight. That is a dither finer than the surface it is
smeared across, for half the cost. The column now uses that jitter's average, which also puts it
on exactly the column the flat colour it gets blended with is centred on: the two ends of the
blend had been sitting up to three columns apart depending on the vertex.

The remaining two noises are also no longer evaluated at detail levels that discard the result -
the fade reaches zero before they are used, and the whole draw was computing them and multiplying
by nothing. Worth about 17 fps of the 40 the feature had cost.

## [0.3.191] - 2026-09-03

**Remembered climate actually persists now.** The feature added in 0.3.185 was reading a handle to
the cache writer before the writer existed, so nothing was ever written to or read from disk. The
in-memory half still worked, which is why coverage still grew as you explored and the gap was
invisible - but it started from nothing every time you loaded the world. It is taken at the right
moment now, handed over before the writer shuts down, and released afterwards.

## [0.3.190] - 2026-09-03

**Climate learned in the last half-minute of a session is no longer lost on leaving.** Remembered
climate was written on the same thirty-second cadence as everything else, so quitting discarded
whatever had been learned since the last write - which is exactly the part of a session where you
were moving and learning most. It is handed over on the way out now.

## [0.3.189] - 2026-09-03

**A block placed away from a chunk edge now updates the distant terrain.** Changes reported which
neighbouring areas also needed redrawing, and a block placed in the middle of an area correctly
answered "none" - which was then read as "nothing changed at all", so the area's own distant copy,
its saved row and its coarser levels could all stay stale. A later change near an edge would flush
it, which is why it looked intermittent rather than broken.

## [0.3.188] - 2026-09-03

**Sparse grass no longer wears the full-grass pattern at the seam.** The texture drawn on a
grassy block's top face was taken from the one the game throws as particles when you walk on it -
which for every soil block is the full-coverage one, whatever coverage the block actually has. It
now comes from the texture the game itself draws there. Colour was never affected, only the
pattern, and only close enough to the seam for the pattern to be visible.

## [0.3.187] - 2026-09-03

**Distant forests turn unevenly again.** The game gives each patch of leaves its own shade from a
table of sixteen, chosen by position at a scale of a few blocks - which is why a real autumn wood
is a mix of turned and untinted trees. Distant terrain was drawing the average of all sixteen, so
it stayed one flat green while nearby trees went yellow. It now picks the same way the game does,
using the game's own noise rather than a copy of it, and fades back to the average as one cached
block grows to cover a neighbourhood - below that the variation is finer than distant terrain can
carry. `.vhtint leaves on|off`.

## [0.3.186] - 2026-09-03

**Sparse-grass ground no longer borrows another block's bare dirt.** Grass-covered soil is part
grass and part dirt showing through, and only the grass takes the seasonal colour - so how much
dirt shows decides how much of the block the season cannot touch. Blocks were grouped by the
average of that across the three colour channels, rounded coarsely, which put 29 different ground
types into six groups: very sparse medium soil ended up using forest floor's dirt and came out
about 35% too blue. Each distinct amount now gets its own entry, at exactly the precision the
renderer can actually use.

## [0.3.185] - 2026-09-02

**Distant terrain remembers the climate it has been told.** The game only knows the climate where
it has sent you map regions, so the mod could only colour about a thousand blocks correctly on
arrival and relearned even that from nothing every session. Climate answers are now kept in the
mod's own cache, keyed on world position, so a place answered once stays answered - coverage grows
with exploration instead of resetting when you log in, and it survives across sessions. Nothing is
stored for ground the game never answered for; a guess is never saved as if it were data.

**The height table is gone.** The per-area climate replaced it, and keeping both meant two ways of
computing one colour that both had to stay correct. Block types the shader cannot finish - the
tropical seasonal blend, or a colour map of an unexpected size - now draw the game's own answer
flat, which is what every build before the height table drew anyway. The distant colour table also
settles about seventeen times faster, undoing a slowdown introduced when the height table arrived.

## [0.3.183] - 2026-09-02

**Distant ground is tinted by the climate where it stands.** There was one colour for the entire
visible world and it was sampled where the player was standing, so flying repainted the horizon and
distant terrain wore the player's biome until it caught up. The mod now stores temperature and
rainfall for every 64-block cell around the player and the shader works the colour out per patch of
ground, applying the game's own altitude cooling, rainfall height terms and seasonal blend. Height
stops being an approximation and becomes exact.

The client only knows the climate where it has been sent map regions - about 1,000 blocks on
arrival, growing toward 3,000 as you explore, against 8,192 of drawn terrain - and asking beyond
that returns a fixed default rather than an error. Cells with no real answer take the nearest one
that has, spreading outward, so there is no line in the terrain where the data stops and the far
field takes a real nearby climate instead of the player's own. With nothing known it behaves
exactly as before. `.vhtint field on|off` switches the two in place; `.vhclimate` reports how far
real climate reaches and how fast it changes.

**Distant terrain was about ten in-game days behind the season.** The function the mod asked for
colours reads the seasonal colour table at one point in the year; the shader that draws the world
reads it slightly later, advanced by a noise term. Everything the mod knew about the season came
from that function, so distant ground had always worn a slightly earlier season than the ground
beside it. The offset is constant, but what it costs depends on how fast the seasonal colours are
moving - almost nothing through midsummer, about ten counts of red through the autumn turn, which
is why it was invisible for months. Measured at 5 to 6 percent too red against vanilla in three
screenshots. The table is now read directly at the column the shader reads, using the engine's own
season value.

**The blend band drew the tint table as its ground texture.** Uploading a table bound it to
whichever texture slot happened to be current, which was the block atlas's - and the band is the
only place that atlas is sampled, so terrain inside the band came out several times too bright
while everything outside it was correct. A second fault made it permanent rather than a single
frame every thirty seconds. Every upload now claims its own slot first.

Also fixed: an autumn hillside drew deep blue, from a red/blue swap in the copied colour maps;
distant colour flipped back to the old whole-world tint for a moment on every refresh; and rainfall
was read at sea level, where its height bonus peaks, and then used unchanged at every altitude.

## [0.3.171] - 2026-08-31

**Seam speckle defaults to 0.08**, down from 0.15, at owner direction. The higher value was tuned
when cached ground was 24% too bright with colours drawn from a thirty-pixel sample, and the extra
per-block variation was partly disguising a colour mismatch that is now fixed at source. Not seen
rendering.

## [0.3.170] - 2026-08-31

**Distant ground takes its colour from the texture's own average.** The engine's answer for "what
colour is this block" returns one of thirty pixels the atlas kept, so averaging draws converged on
the thirty rather than on the texture - granite gravel settled 8% high in red and green and 4% low
in blue, which read as a warm, bright cast on distant stone. The exact average was already being
computed for the same texture to normalise the block-texture pattern and is now the source for
both, so the colour and the mean the shader divides by cannot drift apart. Blocks whose texture
cannot be named keep the sampled value; grass-covered ground is unchanged, having used the exact
average already. Existing caches correct themselves on load. Human-tested and accepted.

## [0.3.169] - 2026-08-31

**Cached terrain is no longer 24% too bright.** The lighting derivation shipped in 0.3.51 treated
sky light as full strength; the engine multiplies terrain by the sun light level baked into every
vertex, and sky-exposed ground carries the world's `sunBrightness` of 22, which is 0.808 as the
shader reads it. Applies at every hour on every cached surface. `.vhlight sun off` restores the
old brightness for comparison, beside the four switches from 0.3.51.

**Grass-covered ground no longer shows a third too much bare dirt.** The grass overlay is two
tiles wide - the side fringe on the left, the top face on the right - and the top face is drawn
from the right tile alone. The colour path averaged both, and because the fringe is mostly
transparent the coverage came out around a third low: 0.687 for full grass where the top tile is
1.000. Coverage decides how much untinted soil shows through, and since the seasonal tint carries
almost no blue, that soil was where nearly all the blue in distant grass came from. Existing
caches correct themselves on load, with hand-placed chiselled blocks keeping their own colours.
Human-tested and accepted.

## [0.3.168] - 2026-08-31

**Fixed `.vhtint` breaking the chat panel.** Chat text is parsed as markup and the report contained
an arrow written with a `>`, which reads as a closing tag with nothing open. Because the scrollback
is re-parsed on every redraw it kept erroring until the message scrolled away.

## [0.3.167] - 2026-08-31

**Added `.vhtint`.** Takes one block's distant colour apart: the stored colour, how much of it the
live tint is not allowed to touch, the two-height tint table, and what the shader ends up
multiplying by against the game's own colour-map answer for the same block. Aim at a block, stand
on one, or name one. Written to the client log.

## [0.3.166] - 2026-08-31

**Completed blend-pipeline lifecycle correction.** Fresh captures now assign L0 texture slots.
Turning the saved blend switch off also stops CPU texture resolution and omits texture-slot arrays
from worker snapshots; turning it on repairs resident L0 palettes incrementally before textured
meshes can publish. Mesh work carries world identity, and world changes clear queued work, block
slots and GPU texture-table state.

Block-table refresh now uploads a replacement and swaps only after success. A failed refresh keeps
the previous valid table available for already-published textured meshes until their bounded plain-
colour remesh completes. Built, verified, packaged and copy-installed; not human-tested or
benchmarked.

## [0.3.165] - 2026-08-31

**New saved blend-pipeline master switch.** `.vhconfig` now includes “Seam blending and L0 block
textures”, and `.vhblend on|off` controls the same setting. Turning it off immediately stops seam
field and atlas sampling, then reuses the ordinary bounded scheduler to remesh live L0 terrain to
plain averaged colours. The texture table remains until every old slot-bearing mesh is replaced;
worker jobs carry a texture-mode revision so work from the other side of a live toggle is rejected.

Ownership masking and the constant depth-fighting sink remain active because they prevent holes
and overlap flicker rather than changing the terrain's appearance. Built, verified, packaged and
copy-installed; not human-tested or benchmarked.

## [0.3.164] - 2026-08-31

**Forest Floor now uses its top textures on LOD blocks.** Its base comes from the block's explicit
`up` texture rather than the generic side-colour texture, and its combined TopSoil overlay uses the
right-hand top tile rather than stretching the left-hand side fringe across the top face.

This is also the first packaged artifact in which `.vhband overlap` defaults to 0 after 0.3.162 and
0.3.163 fixed the two holes that the former 16-block margin was hiding. Built, verified, packaged
and copy-installed; not human-tested.

## [0.3.163] - 2026-08-30

**No more holes at the seam.** Where distant terrain meets the game's own, small pieces of wall
were missing and you could see the sky through them. Two separate causes, both fixed.

The first was arithmetic. Every pixel of distant terrain asks "is the game already drawing this
32-block chunk?" and works out which chunk it is in by dividing its own position. That is right
for a pixel inside a block and undefined for one standing exactly on the line between two — and a
wall is always exactly on that line. Walls facing east or south were charged to the chunk next
door, so a wall on the mod's side of the seam was hidden as the game's work while the game drew
nothing there. Only ever on the west and north sides of you, which is what identified it.

The second was crops. The game draws a crop, tall grass, a berry bush or a vine as a see-through
tuft — its own block data says so — while distant terrain draws them as solid cubes, on purpose,
because a field of flat mats reads as a green sheet from far away. That solid cube was allowed to
hide things: the soil's top face under it, and the wall between two of them. Inside distant
terrain that is correct and free. At the seam the game draws its see-through version instead, and
those two hidden faces became a window straight through the terrain. Crops, tall grass, berry
bushes, vines and mushrooms all stop hiding what is behind them. Your existing cache gets this
immediately; nothing needs re-exploring.

**New: `.vhcutout`** puts the old crop behaviour back and reports the live vertex total, so the
cost can be weighed against the picture. Measured against a real cache: +2.2% to +4.4% geometry
over four samples and **no additional draw calls**. New `cutoutfield` harness in the checks
project measures it offline.

Known and unchanged: at the seam a tree can be drawn with the game's real leaves on top and the
mod's blocky version below. The game decides per 32-block cube and measures distance from wherever
the blocks in each cube sit, so the cube holding a canopy and the cube holding the trunk can fall
on opposite sides of that decision. Both halves are drawn by whoever is entitled to draw them.
Making it consistent costs back most of the overlap 0.3.160 removed; `.vhexact off` shows that
trade.

## [0.3.160] - 2026-08-30

**Distant terrain now stops exactly where the game's own terrain starts.** It used to overlap the
last two chunks of it — about 63 blocks at a 256-block view distance — permanently and on purpose.

The game decides whether to draw each chunk by measuring from a point inside that chunk's own
geometry, not from its centre. The mod could not read that point, so it assumed the worst case:
the point could be anywhere in the 32-block chunk, therefore stop claiming ground 46 blocks early.
That guess *was* the overlap. It turns out the point is published by the game, and so is the
distance it draws to, so the mod now reads both instead of guessing. The remaining 16 blocks are a
separate, much smaller guard against the game unloading a chunk before the mod notices; `.vhband
overlap 0` removes it live.

Two smaller errors are fixed along with it. The mod measured from the camera where the game
measures from the player — several blocks apart in third person — and it used the server's view
distance where the game uses your own setting.

**Distant terrain reappears the moment the game stops drawing a chunk**, rather than up to a
second later, because that decision no longer needs to wait for the mod's periodic re-check.

**Fixed: at low view distances the mod claimed almost no ground at all.** With the game's view
distance at 64, distant terrain was drawn on top of live terrain everywhere except within about 18
blocks of you; below 46 it could never claim any ground. Ownership measured 53% of what the game
was drawing before the fix and 100% after, with nothing hidden that the game was not drawing.

**New: `.vhexact audit`** checks the mod against what the game is actually drawing, chunk by
chunk, and writes the result to the client log — including, for anything it misses, which rule let
it through. `.vhskip why` explains why whole cached pieces are not being dropped. `.vhexact map`
shows how much ground the new measurement reclaimed. `.vhinfo` now writes its full body to the
log, which previously received the complete status **once**, thirty seconds after joining.

**`.vhexact off`** restores the previous behaviour if any of this goes wrong.

The startup log now says when the shaders compiled, instead of only ever saying when they failed.
The first attempt always fails — the mod loads its shaders before the game has finished collecting
them — and the log gave no sign that the reload afterwards had worked.

## [0.3.152] - 2026-08-29

**Distant water now meets the game's own water instead of standing in front of it, and stops at
the game's chunk edges rather than at a circle drawn around you.**

The game draws its water in a later pass than distant terrain, and distant water was writing
into the depth buffer first — so the cache's flat sheet was quietly replacing the real animated
surface wherever the two overlapped. Distant water no longer writes depth, so the game's own
water always wins where it exists. That one change is what made everything below possible: a
chunk the mod has not yet confirmed now costs a faint tint underneath real water instead of a
flat sheet in front of it.

**Every circle is gone.** Three separate versions of "hide distant water within a radius" have
been removed outright rather than retuned. Distant water is now hidden by exactly one rule — the
same per-chunk ownership test distant ground uses — so its boundary falls on the game's own
chunk edges and nowhere else. There is no distance-from-camera term left anywhere in the water
path.

**Distant water no longer overlaps the game's terrain.** Distant *ground* deliberately keeps
drawing a little way inside the game's own area, as a guard against holes; water does not need
that guard, and paying it anyway put distant water inside live terrain. Water now has its own
boundary, one chunk tighter than ground's, with ground's overlap completely unchanged.

**Distant water is shaded like the game's.** It carries the game's own opacity, which changes
with the angle you look at it — see-through underfoot, solid further out — instead of one flat
value at every distance. It also carries the game's own sun glint and surface noise, so it no
longer goes matte and flat where the game's water ends.

`.vhwater` reports and adjusts all of it: `edge` moves the boundary by whole chunks, `fresnel`,
`glint` and `foam` control each term, and a chunk count can hide water immediately around you if
shallow water ever looks murky.

Also fixed: the seam blending band's fade was being cut off before it reached zero, leaving a
straight-edged step on the boundary of its own data window. It now completes at every setting.

Diagnostics, after several rounds where screenshots could not answer the question: `.vhband map`
writes the game's committed chunk footprint and the band's weight to the client log; `.vhband
shape` paints ground and water in different colours so a coloured region can be attributed to
the pass that drew it; and every water setting reaches the log, since chat cannot be copied out
of the game.

## [0.3.143] - 2026-08-29

**Terrain slabs are now on by default without the former geometry cliff.** The default
`.vhslabs surface` mode draws half-height slabs throughout level 0 - the first cached-terrain
detail tier, 512 blocks by default - but only on the highest solid terrain in each column.
Slabs under water or plants remain half-height; lower cave and overhang slabs use the ordinary
full-block distant approximation. This is independent of the vanilla blend band.

On the same 120 real cached sections, the shipping clustered stream rises 7.84% instead of
31.52%, with no additional draw clusters. The owner reported that the surface mode works very
well with very little performance cost and selected it as the default. `.vhslabs near` retains
the previous exact level-0 behavior, `.vhslabs all` remains exact at every level, and
`.vhslabs off` remains available.

Packed vertical back faces also stop immediately after their exact camera-side test, before
block-material lookups, tinting, warping, seam, fog, and projection work that fixed-function
back-face culling would otherwise discard only after the vertex shader completed.

## [0.3.141] - 2026-08-28

**The water right in front of you is the game's own again, and distant terrain can now be built
with real half blocks for worlds that use a slab mod.**

Cached water was being drawn on top of the game's own water, everywhere, including on the lake
you are standing beside. The cache draws its terrain in the game's opaque pass, and the game
draws its water in a later pass, so the cache's flat sheet was landing in front of the real
animated surface and hiding it. Cached water now stays out of the near field entirely and only
appears further out, where the game has begun to drop its own - which is what keeps rivers and
lakes from going dry at distance. `.vhwater` moves the boundary or turns it off.

**Terrain Slabs and other half-block terrain mods.** The cache stores terrain a whole block at a
time, so every half-block slab was rebuilt in the distance as a full cube: the stair-steps a slab
mod exists to remove were being put back, and the ground stood half a block high wherever one
sat. On a slab-generated world that is about a third of all soil-covered ground. Distant terrain
can now draw them at their real height, derived from the block's own shape, so it works for any
mod that adds half blocks and picks up shallow snow as well.

It is **off by default**, because it is not free: half-height ground has to show the top half of
the side of every full block beside it, and that is about a third more distant geometry. Turn it
on with `.vhslabs near`, or `.vhslabs all` for every distance. If the only thing that bothers you
is cached blocks standing through the game's own slabs where the two terrains overlap, `.vhband
sink 8` lowers cached ground under vanilla's for no cost at all.

Existing caches gain both without re-exploring anything.

## [0.3.139] - 2026-08-28

**Distant terrain now blends into the game's own terrain at the seam, and near the seam it is drawn
with the game's real block textures rather than one flat colour per block.**

The blend band is derived from which chunks the game is actually drawing, so it follows the real
loaded footprint and its edges step with the world's own blocks. Nothing in it varies at a scale
finer than one block, which is what keeps it reading as terrain rather than as an effect painted
over the world. Its reach, step size, strength and inner edge are all adjustable with `.vhband`.

Inside that band, ground is drawn with the actual textures the game uses for each block, sampled
from the game's own atlas - including the grass layer composited over soil. The texture is applied
as variation around each block's established colour, so it adds detail without changing the colour
distant terrain has always had. `.vhtexture` reports and adjusts it, including how sharply the
texture is drawn at distance.

Three fixes to long-standing problems:

- **Rivers and lakes no longer go dry at the transition.** The game draws water in a separate pass
  with a shorter reach than its ground, so there was a ring where it drew the riverbed and had
  already stopped drawing the river, while the mod suppressed its own water there because the
  ground reported itself drawn. Cached water is no longer suppressed by that signal.
- **Lake and river floors no longer flicker** where the two terrains overlap. Solid cached geometry
  is lowered by a fraction of a block, a constant with no edge anywhere; water surfaces are exempt
  so no lip appears across a flat river.
- **Ground no longer goes missing when the game unloads chunks.** Cached terrain now takes ground
  back slightly earlier than the game gives it up. `.vhband overlap` adjusts the margin.

`.vhnear` removes the small radius that suppressed cached terrain immediately around the player,
which mattered once the game's own view distance is turned low enough to see distant terrain up
close. It defaults to off; `.vhnear 48` restores the old behaviour.

## [0.3.127] - 2026-08-27

**The horizon correction now removes only vanilla terrain's pale render-threshold wall and leaves
all atmospheric haze unchanged.** This supersedes 0.3.125's over-broad clear-air subtraction. The
ambient-manager hook and all fog-density arithmetic are gone; Vintage Horizons no longer writes
ambient, base, blended, weather, underwater, lava, local, cloud, server, or other environmental fog
state.

A fresh clean-room audit of the installed official Vintage Story 1.22.7 renderer narrowed the
distance policy to its five terrain programs: opaque blocks, topsoil, transparent blocks, liquid,
and liquid depth. General objects, instanced content, entities, sky, and Vintage Horizons terrain
keep their own vanilla or mod-owned distance behavior. The replacement distance is the smallest
safe whole-block value derived from the official terrain range boundary, outer chunk vertex,
third-person camera offset, and earliest terrain-shader fade; it does not change saved view
distance, culling, streaming, `viewDistanceLod0`, or distant-cache selection.

Two low-frequency hooks remain, avoiding the general uniform hot path. Missing targets or uniforms,
invalid values, shader variants, callback exceptions, reload incompatibility, deferral, and
disposal all fail open. Failures are isolated and diagnosed once per terrain pass, and teardown
makes callbacks inert before removing only Vintage Horizons' hooks.

Version 0.3.126 was an unplayed intermediate package superseded when final fail-open hardening
changed the binary. Warning-free Release and Debug builds, 5,450 fast assertions, and 1,585
documentation checks pass. The
verified 14-entry 0.3.127 package contains no PDB or game dependency, its DLL matches the Release
output, and the copy-installed archive has matching SHA-256
`5FBEFFCF790B743100A958EA80ED82E9E3C6FA0D02085C6A37B9B61D1A83B886`. The owner played the final
build and accepted both required outcomes: the terrain-threshold radius is gone and vanilla
atmospheric haze looks unchanged. Assist protocol 1, blob format 4, and database schema 6 are
unchanged.

## [0.3.125] - 2026-08-27

**Vintage Horizons now removes Vintage Story's vanilla render-distance fog wall and radial
smoothing circle with its own implementation.** The owner played the resulting build and reported
that it looked great. The implementation was derived only from installed official Vintage Story
1.22.7 behavior; no third-party fog-removal code was inspected or used.

The engine's default clear-air fog contribution is removed after ambient blending without zeroing
weather, underwater, lava, flat-fog, fog-sphere, cloud, or server modifiers. The eight shader
programs that apply the radial `viewDistance` fade receive a farther visual fade distance without
changing the saved view-distance setting, terrain streaming/culling, or `viewDistanceLod0`.
Low-frequency ambient-update, shader-use, and liquid-depth setter hooks avoid the hot general
uniform-upload path and fail open when inactive, incompatible, deferred, or disposed.

Warning-free Release and Debug builds, 5,425 fast assertions, and 1,580 documentation checks pass,
including 37 focused horizon-effect assertions. The verified 14-entry package contains no PDB, preserves the shader
asset tree, and was copy-installed with matching SHA-256
`C84DBA0CDB035B7B7B8ADA68D9A16CE4FBFC4832E1AADCAC76679CF5A625E3B1`. Ordinary clear-horizon
appearance is human-accepted; weather, underwater, lava, local-fog, shader-reload, deferral, and
unload preservation are source- and harness-tested but were not separately human-played. Assist
protocol 1, blob format 4, and database schema 6 are unchanged.

## [0.3.124] - 2026-08-27

**The remaining renderer optimization ideas have been measured before implementation and rejected
where their ceilings are too small.** A fresh six-view comparison found that 16-MiB cluster-arena
pages reduced observed batches only from 76 to 74 while increasing final committed memory from 200
to 368 MiB; mean frame time changed only 2.3433 to 2.3300 ms. Eight-MiB pages remain the product
choice. The command, record, and cull-box stream peaks near 239 KiB per frame, so the proposed
region-anchored record rewrite is not funded.

GPU statistics now isolate the live ordinary, split-near, and split-far cull compute dispatches
with nonblocking timestamp pairs, reported in the client log and captured by the Windows benchmark
scenario proof. On the owner's RX 9070 XT and frozen BodanBoys route, split-far culling measured 25
us at both p95 and p99, with 108 us as the largest interval maximum and zero timer-ring skips or
target conflicts. Two-tier whole-section/cluster culling is rejected because even removing the
existing dispatch entirely would save only about 1% of the 2.3717-ms average frame.

Version 0.3.123 also corrected frame-timeline attribution: a begin-to-begin frame interval is now
paired with the callback that preceded it, not the following callback. The owner's tiny sawtooth
pattern reproduced with all mods disabled, so it is not attributed to Vintage Horizons. The owner
also retired 30-second stutter and join-time warm-up verification after extensive smooth testing.
Warning-free builds and 5,381 fast assertions pass. The verified 14-entry 0.3.124 package contains
no PDB and was copy-installed with SHA-256
`484F058D54BDD92408C52C9BA4A4EEDE2411653C1587EC80F948DDFAFF592867`. Assist protocol 1, blob
format 4, and database schema 6 are unchanged.

## [0.3.122] - 2026-08-27

**Cave culling is now a surface-visibility optimisation, is on by default, and preserves straight
mountain tunnels.** The owner does not need hidden underground networks preserved merely because
they connect cave entrances. The runtime rule therefore keeps a 64-block daylight envelope around
the actual captured terrain surface plus exact unobstructed straight sight from exterior air; it
does not use sea level, follow bends, or keep unrelated network branches.

Long straight tunnels remain open even when both mouths lie outside a mesh job's 3x3 data window:
an uninterrupted ray crossing the complete known window fails open. A fixed four-block clearance
halo extends from a proven ray through all 26 directions and stops at solid terrain, preserving
uneven floors and the visible tunnel volume without becoming a connectivity flood. On the same
40-section real-cache sample the final rule changed 1,554,740 estimated vertices to 1,136,824,
removing 26.88%. The four-block all-direction guard cost about 2,250 estimated vertices, 0.15% of
the baseline, with effectively unchanged paired harness wall time.

The owner reports that a same scene looked visually identical and rose from about 350 FPS to about
400 FPS with culling enabled, then accepted the mountain-tunnel and uneven-floor fixes. This is
qualitative single-machine evidence rather than a controlled benchmark. Reach comparisons kept
1.30% more baseline geometry at 96 and 4.76% more at 128; the owner chose 64. Cave culling now
defaults on, with `VINTAGEHORIZONS_CAVE_CULLING=0` and `.vhcavecull off` retaining immediate
rollback. The in-game command has been renamed from `.vhcaves` to `.vhcavecull`; the old name is
removed. Warning-free Release builds and 5,368 fast assertions pass. The verified, copy-installed
0.3.122 package SHA-256 is
`F971FC4643016AC2EB5A07C8702453C2E31C01257425BB826E51B805F05D9800`.

The previously proposed global span graph, persistent masks, route classifier, separate fluid
graph, and invalidation machinery were not built. Their offline prototype remains useful evidence:
it proved that preserving every entrance-to-entrance route retains deep interior, not merely
visible passages. The plan is closed as superseded by the accepted surface-only rule. Assist
protocol 1, blob format 4, and database schema 6 are unchanged.

## [0.3.116] - 2026-08-26

**Cave culling can now say why it kept a cave.** A screenshot could show a cavern that survived, but
nothing could distinguish which safety rule saved it, and the possible reasons imply completely
different fixes. `LodCaveCull` now tallies every subterranean cell of each classified section into
one of six reasons: removed and filled, kept lit by daylight, kept on a backbone between terminals
we hold terrain for, kept on a backbone whose terminal is light invented at the unknown window wall,
kept because the column has no opaque material to fill with, and water that the air pass never
classifies at all. Each reason reports cells, share, a face-area estimate, and cells per section.

`.vhcaves` with no argument writes the breakdown to the client log under `caves:`, because chat
cannot be copied out of the game; the chat reply keeps its one-line summary and points at the log.
Toggling cave culling resets the tally alongside the existing timing reset.

This changes no culling decision. The accounting reads the finished classification, walks only the
centre section of each window so terrain is not counted nine times, and the one ordering change it
required seeds the same cells to the same values. The cave suite grew from 23 to 36 assertions
pinning exact counts, and the full fast tier passes 5,278. Cave culling remains off by default. The
verified package SHA-256 is
`AE3291B9CA12A0EC5583A197A284B232630DB75AE287767F12A1046A8A15F7D1`. This build has not yet been run
in game.

## [0.3.115] - 2026-08-26

**Cave culling now runs conservatively at every rendered LOD and removes narrow dead branches from
multi-entrance cave networks, but the measured additional value is marginal.** Coarse levels scale
the light budget to approximately four represented columns instead of declining at L4-L6. Dark
cave space is reduced to a conservative passage graph; only bridge-separated branches that lead to
no light-frontier terminal are filled, while every route between terminals, wide rooms, loops, and
ambiguous junctions remain. Columns without an opaque material are left unchanged rather than
being plugged with water or thin cover.

The focused cave suite now passes 23 assertions and the complete fast tier passes 5,167. Real-cache
sampling found only 1.7%, 0.5%, and 0.3% removable at L4, L5, and L6. In the owner's settled live
comparison, the same 1,713 meshes changed from 86,884,340 to 64,791,952 opaque vertices and from
1,858.7 to 1,393.7 MiB with cave culling enabled: 25.43% and 25.02% reductions, only roughly 0.3
percentage points beyond the accepted 0.3.114 result. The complete cave-preparation pass measured
44.984 ms mean and 149.648 ms maximum worker time per section; 0.3.114 lacks the same timer, so this
is current total cost, not the refinement's isolated overhead.

Human review found substantial dry and flooded underground geometry remaining. The local
3x3-section classifier cannot prove that a large cave crossing its unknown boundary is globally
sealed; light-expiration patches are not verified surface mouths; wide natural cave branches form
cycles rather than removable graph bridges; and water is captured as occupied geometry rather than
air the cavity pass can fill. This refinement is not accepted as the final approach and cave
culling remains off by default. The verified package SHA-256 is
`69C6E8FAA2B0D3E2AFCAB3B385FC6E68A4398B507167A890FC425F194FEB9671`.

## [0.3.114] - 2026-08-26

**Cave culling now removes geometry in game instead of adding it.** The culler rebuilt the current
section with hidden air filled, but vertical face collection compared that post-cull terrain with
the original current and neighbour snapshots. Adjacent filled columns therefore saw old cave air
and grew walls through the cavern, reversing the intended saving. One prepared classification now
supplies the rebuilt current section and matching immediate-neighbour boundary coverage to every
face decision. The shipping `cavefield` path and focused checks exercise multi-column chambers and
cross-section seams so the integration disagreement cannot hide behind pre-filled test data again.

The owner accepted the correction in game. At the same settled 1,730 meshes, culling changed
88,606,884 to 66,372,948 opaque vertices and 1,895.7 to 1,427.7 MiB: about 25.1% fewer vertices and
468 MiB less live geometry. Cave culling remains opt-in because it changes terrain geometry. The
verified package SHA-256 is
`AED61A89F84528B52FFBC1595C1C4EF77255BD1F873A69C42B364E9BE26A7871`.

## [0.3.113] - 2026-08-26

**Quadtree subtrees are culled by the real height of the terrain under them.** Whole branches of
the detail tree were tested against a box running from bedrock to sky, so looking up or down
traversed subtrees a real box would refuse. Each node now carries the combined vertical extent of
the meshes resident beneath it. Measured in game this rejects 2 to 20 extra nodes per frame against
the 33-74 the walk already rejected, which is real but small: at a leaf the aggregate is a looser
version of the per-section bound shipped in 0.3.58 and removes a draw that was not happening, and
the walk it speeds up costs 44.3 us of a roughly 2000 us frame. Kept because it is free.
`VINTAGEHORIZONS_SUBTREE_HEIGHT_CULLING=0` restores the old box; `.vhsubtree` reports what it
rejected and `.vhsubtree heights` reports how tall resident terrain actually claims to be.

**Cave systems daylight never reaches can be left unbuilt, behind `.vhcaves`, off by default and
currently defective.** The mesher builds a floor, a ceiling and walls for every buried cavern in
range; measured against a real cache, 55% of all cached geometry sits below the surface and about
30% of it is removable without touching anything a player could see. The rule keeps whatever
daylight reaches within 32 blocks of spreading, and never fills a pocket with more than one way in,
so a tunnel through a mountain still goes through at any length. **Do not switch this on:** in game
it currently increases live geometry by about 2.9% rather than reducing it, for reasons that are
not yet understood. An audit that builds each section both ways is available with
`VINTAGEHORIZONS_CAVE_AUDIT=1`.


## [0.3.105] - 2026-08-25

**Phase 9 closes the packed-memory decision.** A controlled expanded/packed/packed/expanded route
on the primary AMD system measured 2.4392 ms expanded and 2.4367 ms packed. The -0.10% packed delta
is below repeat variation, so this establishes timing parity rather than a speed improvement while
retaining the 86.4% geometry-format reduction. All 24 measured viewpoints settled without timeout.

The regional GPU mirror now retains exactly the representation selected at setup: expanded,
whole-packed, or clustered-packed. The product-default cluster path no longer also allocates and
uploads the expanded and whole-packed regional copies. On the measured route this reduces live
regional duplicate geometry from about 833.7 MiB to about 90.33 MiB. It is not an equivalent total
game-memory reduction: the established per-section meshes remain resident as the complete fallback.

The Windows runner now parses the current split-near/split-far GPU timing sentence and records
upload tail latency plus live and committed bytes for each regional arena. The warning-free Release
build and 5,104 fast assertions pass. The verified 0.3.105 package has SHA-256
`13975952ED56D178B0AE61571B9164682F9F36746199954A8F9D1EC1FEFAE9AE` and was copied beside the
preserved rollback builds. No terrain cache, assist protocol, blob format, or database schema
meaning changed.

## [0.3.104] - 2026-08-25

**Phase 9 hardening begins, and the development line returns to 0.3.x.** The owner withdrew the
0.4.0 milestone promotion after confirming that the GPU renderer had become the default before the
plan's Phase 9 hardening gate was complete. This build follows the last 0.3.x artifact, 0.3.103,
with the next patch identity; it does not reuse a changed binary behind an old version.

Normal rendering is unchanged. Guarded test runs can now set
`VINTAGEHORIZONS_GPU_INJECT_FAILURE=arena|shader|depth-copy|draw` to force one named GPU boundary
to fail once. Arena and shader failures keep cached terrain on the established renderer, a depth
failure draws the complete indirect candidate set without HZB suppression, and a draw failure
permanently disables both indirect drawers so the established renderer owns the frame and later
frames. Unknown values do nothing and warn once.

The complete fast tier passes 5,083 assertions. No terrain cache, assist protocol, blob format or
database schema meaning changed.

All four guarded failures also completed the frozen six-viewpoint game route with zero settle
timeouts on the primary AMD system. Arena, shader and draw demonstrated established-renderer
fallback; depth-copy disabled HZB while packed indirect multi-draw continued unculled. These were
automated isolated runs, not a human visual or cross-driver test.

## [0.4.0] - 2026-08-25

**The GPU-driven terrain renderer is the default path, and it has been played and accepted.**

This is the milestone the 0.3.4x-0.3.103 development series was building toward. Cached terrain
beyond vanilla view distance is now stored in regional GPU buffers, submitted as a small number of
batched indirect draws instead of one call per section, culled against a hierarchical depth buffer
so terrain hidden behind hills and ridges is never drawn, stored as 12-byte packed quads, and
subdivided into clusters so a near hill can hide far terrain within the same frame.

The owner reports the result as visually correct and the performance as a large improvement on his
machine. This is qualitative acceptance on one system rather than a measured figure; the recorded
suppression and frame-rate numbers in this file all predate the 0.3.101 correctness fix and are
retained as history, not as current measurements.

**Unsupported systems are unaffected.** The established renderer remains complete and is selected
whenever the capability probe, a shader, an allocation or a draw fails - in the same frame, without
a restart and without touching the terrain cache. `.vhgpu off` returns any client to it deliberately
and is remembered between sessions.

**The command surface is much smaller.** The switches that staged this work - `.vhphase8`,
`.vhindirect`, `.vhpacked`, `.vhclusters`, `.vhcull`, `.vhlate`, `.vhheight`, `.vhflicker` and
`.vhsplitbias` - are retired along with the code behind them, because each could select a
half-finished configuration that is not the product. `.vhgpu` and `.vhhzb` remain. Scripted
benchmark comparisons are unaffected; the environment overrides still pin either side of an A/B for
a whole run.

Nothing in the terrain cache, the assist protocol, the section blob format or the database schema
changed. An existing cache is used as-is.

The complete fast tier passes 5,067 assertions.

## [0.3.103] - 2026-08-25

**The GPU terrain renderer is now the default.** Cached terrain is drawn from regional GPU buffers
in a few batched calls, culled against a depth pyramid, packed into 12-byte quads and subdivided
into clusters, without anyone turning anything on. Unsupported hardware is unaffected: a failed
capability probe, shader, allocation or draw still selects the established renderer in the same
frame, and that path remains complete.

`.vhgpu off` turns the whole thing off and is remembered between sessions, so a client that
misbehaves can be returned to the old renderer without editing files or restarting. It is now the
only switch, and the only other command kept is `.vhhzb`.

**The sky guard is removed.** The 0.3.102 counter measured what it was costing: 169,994 refusals
over 2,495,527 sampled far commands, each one a piece of terrain the depth test had already proved
hidden and the guard drew anyway. Removing it raises far-command suppression from 26.5% to 33.3%
in that sample. It was written for a sky-silhouette theory that the 0.3.101 mapping fix superseded.

**The staging commands are retired**, along with the code behind them:
`.vhphase8`, `.vhindirect`, `.vhpacked`, `.vhclusters`, `.vhcull`, `.vhlate`,
`.vhheight` and `.vhflicker`. They existed to compare stages of an experiment that is now the
product, and each could select a half-built configuration. The armed per-command flicker capture
they fed is deleted with them; the artifact it was built for is fixed. Scripted A/B comparisons are
unaffected - the environment variables still pin either side for a whole benchmark run, and now
read as opt-out rather than opt-in.

Unrelated commands are untouched. The complete fast tier passes 5,067 assertions.


## [0.3.102] - 2026-08-24

**Cleanup and one safety net, after the flicker fix.** No visual change is intended.

`.vhsplitbias` is removed. It searched a larger safety margin for the far cached bucket, and the
4/16/64/256 comparison it existed for was answered by finding the real cause; both buckets now use
the one established four-step margin. The 0.3.99 one-texel sky guard is **retained but now counted**:
`.vhhzb` reports how many far clusters it refused to hide, so the guard can be deleted on evidence
that it never fires rather than on the argument that it should not. A run reporting zero there is
what retires it.

The depth test now fails open if its screen size is ever not the depth pyramid's own base size.
The pixel-anchored sampling introduced in 0.3.101 reproduces the pyramid's mapping only while those
two agree, which is true by construction today and checked nowhere; a future reduced-resolution
pyramid would otherwise reintroduce the flicker silently.

The culling shader's uniform locations are resolved once when the program links instead of by name
on every dispatch.

The offline `HzbField` widening measurement was re-run against the corrected mapping. Of the
sections the old narrow width could not hide, eight texels hides 18.4% and 25.6% on two camera
seeds at a 350-block modelled vanilla distance, and 16.2%/23.8% at the 192 blocks currently
configured. Changing only the camera seed moves that figure about seven points, which is more than
the mapping correction moved it, so the previously recorded `25.0%` is inside the noise of its own
measurement and is now quoted as a range. The complete fast tier passes 5,091 assertions.


## [0.3.101] - 2026-08-24

**The precise-angle terrain flicker is fixed.** Cached terrain no longer alternates between drawn
and missing at certain camera angles under `.vhphase8 clusters`. The owner has confirmed the
artifact is gone.

The depth pyramid halves each level with floor and folds the leftover odd row and column into its
last texel, so a texel at level L stands for exactly `2^L` screen pixels. Both copies of the
occlusion box test instead scaled the projected rectangle by the level's texel *count*, which is
only the same thing while `levelSize * 2^level == screenSize`. At 1440 rows the chain reaches 45
and then 22, so from level 6 upward the sampled rectangle fell one texel short at its top edge -
skipping exactly the texel that holds whatever lies beyond an occluder's silhouette. Terrain
peeking over a ridge was therefore judged hidden, which the renderer's own conservatism rule
forbids. Screen width was unaffected, since 2560 divides exactly at every level the test selects;
the error was vertical only, which is why the artifact tracked camera pitch.

Under the same-frame near/far split that one wrong verdict became a visible flicker: a wrongly
suppressed near command leaves the exact depth-clear value where its pixels should have been, and
every far cluster whose test rectangle covers that hole flips wholesale between hidden and drawn as
sub-texel noise decides the near verdict each frame. This also accounts for the two failed
remedies - the 4/16/64/256 depth-margin ladder could not close a gap between real depth and the
clear value, and the 0.3.99 one-texel sky perimeter inspects outside the rectangle while the hole
lies inside it.

The rectangle is now anchored in screen pixels and divided down by the level's own halving, with
the far edge clamped to the last texel so the odd-dimension fold is honoured. The change is applied
identically to the culling shader and to its C# reference. It can only ever widen the sampled
region, so it strictly reduces what culling hides and cannot cause missing terrain. The 0.3.99 sky
guard and the `.vhsplitbias` diagnostic are retained but are now expected to be redundant.

A new deterministic check reduces a real 1440-row pyramid and pins the peeking box, the folded
remainder, two exactly-divisible control levels, the nine-texel sampling boundary, and a box in
front of the occluder. The unfixed code failed exactly that fixture before the change was written.
The complete fast tier passes 5,089 assertions.

## [0.3.100] - 2026-08-24

**The flicker capture now follows the actual draw-state chain across both halves of the same-frame
split.** The owner found the one-texel sky guard did not cure the artifact and clarified that most
flickering meshes sit inside visible terrain rather than at a sky silhouette. The 0.3.99 capture
also contained 6,592 high-ranked transitions between two verdicts that both draw, obscuring the
8,666 transitions that actually switched culling on and off.

While explicitly armed, `.vhflicker` now captures split-near as well as split-far commands, tracks
commands disappearing before compute separately from GPU verdict changes, ranks only transitions
that can alter drawing, and labels each offender's screen region. Harmless verdict changes remain
counted in the summary but cannot displace a real offender. Eight fenced slots accommodate both
dispatches without waiting; ordinary frames remain unchanged. The complete fast tier passes 5,073
assertions.

## [0.3.99] - 2026-08-24

**The same-frame far cull now fails open at a cached-terrain silhouette instead of alternating
against sky.** A completely stationary 0.3.98 capture collected 8,416 split-far samples and
27,065,856 command observations with no dropped readbacks and exactly zero view-projection change.
Every leading offender alternated only between `occluded` and `background`; none crossed the
visible-depth threshold. The leading cluster flipped 4,021 times, with its HZB sample alternating
between terrain depth and the exact `1.0` clear value. This closes depth bias as a cause.

Only the split-far cached-on-cached verdict now checks a one-HZB-texel perimeter around an
otherwise hidden projected box. Exact clear sky in that perimeter returns `background` and draws
the cluster; non-sky perimeter depths never participate in its occlusion comparison. Ordinary
vanilla-only culling and the projected box's core depth rule remain unchanged. `.vhflicker` now
keeps its full offender list in the log but shows a concise summary in chat, and replaces the
angle-bracket transition label that Vintage Story misread as markup. The complete fast tier passes
5,071 assertions. The subsequent owner test rejected this as the visible fix: flicker remained
bad, most affected meshes were inside terrain, and 0.3.100 replaced the report's raw-verdict
ranking with actual draw-state attribution. The guard remains narrow historical code and must not
be widened without new evidence.

## [0.3.98] - 2026-08-24

**The precise-angle split flicker now has an explicitly armed per-cluster capture.** The owner's
ridge run on 0.3.97 proves the Phase 8 mechanism is working: the actual split-far command stream
zeroed 80.5% of commands and removed 77.1% of triangle indices, including 92.4%/94.8% at 4-8k,
while FPS rose from about 340 to 460 in that terrain-heavy view. The earlier 9.8% result described
the separate whole-section shadow classifier in a different view, not broken live culling.

The remaining problem is therefore narrow correctness, not whether to retain the split or
clusters. `.vhflicker on` records the actual split-far verdict, nearest box depth, farthest HZB
depth, mip, and texel rectangle for every enabled cluster command, aligned with stable section and
4x4-cell identities. Fenced four-slot readback never waits. `.vhflicker off` ranks repeated
verdict transitions and separates `occluded<->background` sky-edge changes from
`occluded<->visible` depth-threshold changes while reporting camera-matrix drift. The large result
stream is completely dormant until armed; any capture failure disables only the diagnostic.
The complete fast tier passes 5,066 assertions.

## [0.3.97] - 2026-08-24

**`.vhhzb` now reports what the live GPU cull actually removes from the real draw-command
stream.** The earlier percentages came from a separate whole-section shadow classifier, so they
could not establish whether cluster verdicts reached the multi-draw. The real compute pass now
samples its exact enabled command slots asynchronously, once per 30 dispatches per bucket. It
reports commands zeroed, triangle indices removed, background/sky refusals, undecided verdicts,
and all four figures by distance for the ordinary, split-near, and split-far paths. Each
denominator is the enabled command or index workload in sampled frames, never all terrain resident
in memory.

The counter buffers are fenced and polled without waiting; an unfinished sample is kept for a
later frame, and any instrumentation failure disables only the counters while culling and drawing
continue unchanged. Unsampled frames execute no counter atomics. The active packed drawer now also
supplies `.vhcull`'s last-frame status instead of that status always consulting the expanded
drawer. The complete fast tier passes 5,038 assertions.

## [0.3.96] - 2026-08-24

**The same-frame split now has a live safety-margin diagnostic for its cached-on-cached depth
verdict.** The controlled Phase 8 comparison measured the same 386 FPS under `late` and `cull`,
but the known precise-angle flicker appeared only under `late`. This localizes the artifact to the
far cached bucket testing against the freshly drawn near cached bucket; it does not reject the
split or clusters, because clusters provide the smaller units that let near cached terrain hide
farther cached terrain despite whole-section sky overlap.

`.vhsplitbias 4|16|64|256` changes that far-bucket margin live without rebuilding meshes or
weakening ordinary vanilla-only culling. Four preserves the established 0.3.95 behavior, and the
setting is deliberately not saved. The complete fast tier passes 5,018 assertions.

## [0.3.95] - 2026-08-24

**The closest terrain band now receives most of the bounded sharpening allowance.** The accepted
inner foundation previously split loading pressure evenly with the outward wave, even though the
player judges the nearby L0 result first. The total ceiling remains unchanged at 32 unresolved rows
and eight new requests per frame, but the foundation now receives 24/six while the outward wave
retains eight/two.

The outward reservation is deliberately one outstanding row per radial lane, so accelerating the
near band cannot freeze a direction or return to camera-dependent loading. Four additional policy
assertions pin the dominant near share, unchanged total pressure, and continued outward progress;
the complete fast tier passes 5,013 assertions. The owner reports everything good and accepts the
final pacing; cache startup/refinement is complete and Phase 8 resumes.

## [0.3.94] - 2026-08-24

**Newly loaded cached terrain now waits for its real climate and seasonal colours before its
first reveal.** Faster radial loading exposed a second startup race: the initial tint refresh could
finish before any cached palette registered its grass, foliage, or water maps. Those later slots
started as identity white, then remained that way until the ordinary 30-second refresh, making the
horizon visibly snap into colour long after its geometry appeared.

New tint slots now bypass the ordinary cadence and enter the existing one-slot-per-frame sampler
immediately. A section whose palette uses an unpublished slot retains its exact mesh obligation;
coarser parent coverage remains live, while untinted terrain proceeds normally. The completed tint
table is still published atomically, and `.vhinfo` reports ready versus registered slots. Eight
focused assertions pin late-slot wakeup and the appearance gate; the complete fast tier passes
5,009 assertions. The owner accepted the result in game: terrain now reveals with its proper
colours while the radial loading behavior remains intact.

## [0.3.93] - 2026-08-24

**The terrain beneath the player now has its own fast refinement foundation.** The first radial
candidate began outside vanilla's draw range, so cached terrain hidden under vanilla could remain
coarse until movement exposed it. The owner found that reveal jarring and also found the nearest
visible ring took longer than the eye expected to reach final detail.

The first configured LOD band now plans from the player outward through L0 independently of the
larger radial wave. It and the outward planner each retain eight-direction fairness while splitting
the previous allowance: 16 outstanding rows and four new requests per frame apiece, preserving the
same combined 32-row/eight-request ceiling. The inner foundation can therefore finish its required
parent gates and finest rows without waiting behind every outward band, while distant coverage
continues progressing. The complete fast tier passes 5,001 assertions. The owner accepted the
under-player detail and outward sharpening behavior in game; the faster reveal then exposed the
separate delayed-tint race fixed in 0.3.94.

## [0.3.92] - 2026-08-24

**Cached terrain now starts and refines as an orientation-independent radial wave.** Exact stored
rows are separated from synthetic quadtree ancestors, then admitted through eight equally serviced
radial lanes. Nearby coarse coverage starts first; each next wave combines one nearer refinement
step with the next outward band's coarse arrival. Camera direction is absent from demand ordering,
so turning can change what is drawn but cannot create a previously untouched load wave.

The planner runs before the renderer's empty-mesh return, breaking the zero-work join cycle. It
filters work to exact rows in the active radius and levels no finer than distance currently needs,
retains the existing parent-until-children-ready rule, and admits at most 32 unresolved rows rather
than dirtying the complete cache. The Release build is warning-free and the complete fast tier
passes 4,996 assertions. Runtime timing, visual wave quality, memory, and turn-around behavior await
the owner's 5,317-section playtest.

**Cache startup and refinement are now the top development priority; Phase 8 testing is paused.**
The owner's 5,317-section cache reproduced the loading failure decisively: at ten seconds the mod
knew every cache key but had 0 render-dirty sections, 0 loads, 0 mesh jobs, and 5,101 frames skipped
for want of any mesh; at thirty seconds it still had no mesh or queued work. The first mesh arrived
at 75.1 seconds. Source tracing confirms a circular bootstrap—the selection walk creates mesh/load
demand but refuses to run until a mesh exists—and a separate orientation rule that rejects
behind-camera subtrees before they can request data. A dedicated plan now targets bounded immediate
bootstrap, 360-degree coarse coverage, then stable near-to-far refinement without requiring the
player to turn around. Version 0.3.92 is the first source/harness-complete implementation and now
awaits in-game evaluation.

## [0.3.91] - 2026-08-24

**Moving between Phase 8 presets no longer rebuilds every regional mesh.** The first 0.3.90
`late` test correctly selected that stage, but the command also re-requested arenas that were
already on and queued all 1,678 live sections for re-meshing. That made the 362 FPS observation a
warm-up-contaminated number and would have repeated at every ladder step. Active presets now share
their filled buffers; only a transition to or from `off` changes arena ownership. The no-argument
report also describes the effective path for the selected stage instead of always describing the
disabled cluster path.

The visual observation remains valid: the `late` preset reproduced the single older flickering
section but not the more numerous flickers introduced by `clusters`. The next clean adjacent test
is `cull`, which removes the same-frame near/far split while retaining whole-section HZB culling.

## [0.3.90] - 2026-08-24

**The single Phase 8 command now preserves the experiment's stages.** `.vhphase8` accepts
`off`, `batch`, `cull`, `late`, `packed`, and `clusters` as a chronological preset ladder. Each
preset assigns every dependent switch, reports the exact stage and component states, and writes
that evidence to the log. `.vhphase8 on` remains an alias for the complete `clusters` preset.

This follows the first valid 0.3.89 comparison: the log confirms the complete cluster stack was
active, then the complete legacy baseline was active. The owner saw cluster flicker return and the
legacy baseline run faster. That does not erase the substantial wins measured in earlier renderer
phases; it proves only that one or more additions between those winning stages and the complete
stack regressed the result. The preset ladder can locate that boundary without asking the player
to reconstruct seven commands or treating all Phase 8 work as one variable.

## [0.3.89] - 2026-08-24

**Phase 8 now has one master switch.** `.vhphase8 on` enables the entire experiment in dependency
order: regional arenas, batched drawing, packed quads, HZB, GPU depth culling, the same-frame
near/far picture, and 4x4 clusters. `.vhphase8 off` disables the complete stack for the legacy
baseline. With no argument it reports `ON`, `OFF`, or `MIXED`, names every component, says whether
the cluster path is actually active, and writes the same evidence to the log.

This replaces an error-prone seven-command setup. The first 0.3.88 performance follow-up was not a
valid cluster comparison: its log shows late depth initially off, then the hidden share rising from
0.5% to 4.6% after it was enabled, while clusters remained `on, but idle` because packed drawing was
off. The artifact fix remains in place; its retained performance now needs a correctly controlled
master-switch comparison.

## [0.3.88] - 2026-08-24

**GPU depth culling now fails open on borderline depth.** The owner found that normally shaped
terrain pieces could flicker at precise camera angles, and that `.vhcull off` stopped every case
with clusters both on and off. This clears the cluster geometry and identifies the shared depth
verdict as the fault: it treated any difference greater than zero as proof that a draw was hidden,
even when projection, rasterization, and depth-buffer rounding differed by only a few representable
steps.

The CPU reference and both compute paths now reserve a four-step 24-bit depth safety band. A box
inside that band draws; terrain with a real depth separation can still be cancelled. An existing
offline fixture already reproduced the exact one-last-bit self-occlusion and now pins its repair,
along with the shader/reference agreement. The cluster path remains opt-in while visual stability
and the retained performance gain are tested.

## [0.3.87] - 2026-08-24

**Phase 8 clustered terrain is ready for an opt-in playtest.** The packed renderer can now
split each opaque section into a 4x4 grid of exact geometry ranges. Each populated cell has
its own conservative bounds and indirect command, so a ridge that overlaps open sky in one
part of a section no longer forces every hidden part of that section to draw.

Turn it on with `.vhclusters on` after `.vhgpu on`, `.vhindirect on`, `.vhpacked on`,
`.vhhzb on`, and `.vhcull on`; `.vhclusters off` returns immediately to the accepted
whole-section packed path. The benchmark equivalent is `-GpuClusters 0|1`. The old packed
stream, expanded batching, and the established renderer remain complete same-frame fallbacks.
The clustered geometry and command path pass 1,048 focused assertions, and the full fast tier
passes 4,959 assertions. Visual parity and real GPU cost/saving remain human-test gates.

## [0.3.86] - 2026-08-24

**Packed terrain now reuses four decoded corners per quad.** The first 0.3.85 experiment looked
identical but reduced the owner's same-scene frame rate from about 300 to 260 FPS. It saved memory
while making the vertex shader reconstruct six corners for every quad, where the expanded indexed
path processed only four unique corners.

This revision keeps the exact 12-byte records but draws them through one small reusable index
pattern. Each packed quad is decoded four times and the graphics card reuses those results for its
six triangle indices. The 0.3.85 draw-arrays implementation is rejected. In the owner's same-scene
comparison, 0.3.86 looked exactly the same and held exactly the same FPS with packing on and off.
That accepts the indexed format on the primary driver: it is not a standalone FPS win in this
scene, but no longer erases the compact representation's benefit. `.vhpacked` remains opt-in while
paired-route telemetry, a second driver, and retirement of the temporary expanded regional mirror
remain open.

## [0.3.85] - 2026-08-24

**Packed opaque terrain is ready for an opt-in playtest.** Greedy quads now have an exact
12-byte regional representation instead of four vertices plus six indices (88 bytes), an 86.4%
reduction. The worker writes packed records directly, a bounded companion arena publishes them,
and the shader reconstructs the same six triangle vertices. Turn it on with `.vhpacked on` after
`.vhgpu on` and `.vhindirect on`; `.vhpacked off` returns to expanded batching for an immediate
same-view comparison.

This is deliberately not a default yet. Expanded batching and the established renderer remain
complete same-frame fallbacks if packed geometry, a GPU page, the shader, or a draw is unavailable.
The packed path is source- and harness-tested; this package exists to establish visual parity and
real-driver timing before the temporary dual regional representation is retired.

## [0.3.84]

Human-played and accepted on the primary machine.

**Distant terrain now hides other distant terrain from a same-frame depth picture.** The opaque
pass is split into near and far buckets; after the near hills draw, the mod refreshes its depth
snapshot and uses it to cancel hidden far draws. This replaces the one-frame-old experiment and
removes its stale-picture policy, camera-delta re-base and turning guard. The owner reports the
flicker is gone and the result runs very well.

## [0.3.83]

Human-played. Twelve versions (0.3.72-0.3.83) covering one feature, one memory fix and four
diagnostics that were reporting on themselves rather than on the game.

**Distant terrain can hide other distant terrain.** `.vhlate on` takes the depth snapshot at the
end of the frame instead of before distant terrain is drawn, so the mod's own hills become
occluders. From a hilltop looking out, the old arrangement hid nothing at all; this hides 8% of
pieces within a kilometre, 20% at one to two, and 35% at two to four, for the same cost. Off by
default and remembered per install.

**The pool holding distant terrain sizes itself from your draw distance.** It was a fixed 256 MB,
which was refusing a third of the terrain and quietly sending it down the slower path, so the
faster drawing could only help part of the screen. 300 to 480 FPS at the same spot after the
change. It is a limit rather than a reservation, so a distance you never reach costs nothing.

**Depth measurements are readable in an ordinary session.** They previously recorded themselves
only under the benchmark script, so a normal run reported zero and looked free rather than
unmeasured. Switching the depth feature on now starts the clock, and the report says whether its
own figures are real.

**Fixed:** the end-of-frame snapshot was never being taken at all (the engine refuses a second
shader mid-pass); the pass that measures hidden terrain was discarding 99.9% of its own results at
six times the cost of the thing it measured; the culling shader was created too late to report its
own state; and the timer counted frames where nothing was drawn, reporting a fifth of the real
cost.

**Known:** with the end-of-frame snapshot on, a few pieces of distant terrain can flicker while the
camera turns. The next change takes the snapshot during the same frame instead, which removes the
cause rather than guarding against it.

## [0.3.71]

Packaged and installed; not yet run.

**The GPU render path is remembered between sessions.** `.vhgpu`, `.vhindirect` and `.vhcull`
are saved per install rather than retyped every session. They stay off by default for a new
install, and restore in dependency order so a switch is never left on with nothing under it.
`.vhcull on` also switches on the depth pyramid it needs - without that it sat idle, which is
what cost the 0.3.69 test its meaning.

## [0.3.70]

Human-tested. Depth culling confirmed active for the first time.

**Fixed a counter that could only ever read zero.** The figure reporting what the wider depth
sampling bought was gated so that its two conditions were mutually exclusive; it reported "no
benefit" for a full playtest. Corrected, it shows 248 of 404 hidden pieces exist only because
of that change. **`.vhcull` now writes its status to the log**, since game chat cannot be
copied out and a test run that cannot be shown to have tested anything is a wasted run.

## [0.3.69]

Human-tested; looked correct, but could not be attributed - see 0.3.70.

**Depth verdicts can stop terrain being drawn** (off by default). The card cancels the drawing
of hidden pieces in the same frame the decision is made, rather than a frame later, so the
world cannot move on from the answer in between. Every failure path draws everything.

**The hidden-terrain test samples eight texels per axis instead of two**, chosen by measuring
both candidate fixes offline against a real terrain cache.

Also: restoring graphics state after the mod's compute work now covers both buffer slots it
binds rather than one, and the batched path releases the occlusion-query objects it had been
retaining unused for whole sessions.

## [0.3.68]

In development, not yet run. Measurement only; nothing is hidden.

**The mod now weighs the two possible answers to the same problem, side by side.** Distant
terrain often cannot be marked hidden because the piece being tested overlaps open sky. There
are two ways to fix that: draw terrain in smaller pieces, or look at the depth picture in
finer detail. The first changes how terrain is built and drawn; the second changes only the
test. `.vhhzb` now reports what each would win, over exactly the same set of pieces, so the
choice can be made from one number rather than an argument.

Offline, on a synthetic hillside, looking in finer detail found about a quarter more hidden
pieces than the current setting. Whether that holds on real terrain is what the new report is
for. Nothing has changed yet - both figures are measurements.

**The mod also now says WHY it could not judge a piece:** too close to the camera, off the
side of the screen, or a shape it could not work with. A run where half the pieces came back
unjudged could not say which, and that turned out to matter - it was the ring of terrain
right around the player, which can never be judged and which was quietly distorting the
figures.

## [0.3.67]

In development.

**Fixed a 160-millisecond stutter** the first time `.vhhzb on` was used. That was the mod
compiling a small program for the graphics card, which happens once - but it was being timed
as though it were the per-frame cost, and reported as such.

**`.vhhzb why` now answers about something useful.** It was landing on the piece of ground
right beside you, which can never be judged because part of it sits behind the camera. It now
walks past those to the first piece it can actually say something about.

## [0.3.66]

In development, not yet run. Measurement only; nothing is hidden and the picture is unchanged.

**The mod now measures how much it would gain from testing smaller pieces.** Every distant
piece it could not hide gets its footprint split into a 4x4 grid, and each of the sixteen
cells is tested on exactly the same terms as the whole. The share that comes back hidden is
what the mod would save if it drew terrain in smaller units than it does today - reported by
`.vhhzb` as a headroom figure, over precisely the pieces that currently save nothing.

This exists because of what 0.3.65 measured: every piece that was not hidden failed for the
same reason, that its rectangle overlaps open sky. A piece is 64 to 1,024 blocks across, so
part of it reaches past whatever ridge is hiding the rest. The question of whether to build
smaller draw units is a real one, and it should be answered with a number rather than an
argument.

The height is deliberately not split - only the footprint. A piece is refused for being too
wide, not too tall.

## [0.3.65]

In development. Nothing is hidden yet; the picture is unchanged.

**The mod can now find terrain hidden behind hills, and it says how much there is.** After
the game draws its own nearby world, the card holds a picture of how far away everything on
screen is. The mod copies that, shrinks it into a stack where each step remembers the
farthest thing it covers, and then asks - for every piece of distant terrain at once -
whether the whole piece sits behind what is already drawn. Turn it on with `.vhhzb on`, play
for a few seconds, and run `.vhhzb` to see what it found.

**It hides nothing.** This whole stage exists to measure, because the idea only pays if
finding the hidden terrain is cheaper than drawing it. On the test machine the stack costs
about 27 microseconds of card time per frame, against roughly 219 microseconds spent
submitting the distant terrain it could remove - about an eighth.

**What it found, standing on the ground in front of terrain:** a bit under half of distant
pieces hidden within 1 km, rising to essentially all of them past 2 km, across sixteen
million checks at two locations. Standing above the landscape looking at open horizons it
found nothing at all, which is the honest answer for that view.

**One limitation is now measured rather than suspected.** A piece of terrain is only
counted as hidden if every pixel it covers is already drawn over - and sky counts as
"nothing drawn". Since a piece is 64 to 1,024 blocks across, it nearly always pokes into
open sky somewhere, and that makes it unhideable however buried its ground is. Every single
piece that was not hidden failed for exactly this reason. Testing smaller pieces is what
unlocks the rest.

**`.vhhzb why`** points at whatever you are looking at and explains its verdict in words.
Both commands write to the log as well as the screen.

**Also:** `.vhheight` was printing nothing, because the game reads chat as markup and the
`<=4` labels looked like an unclosed tag. And the mod stopped claiming its shaders had
failed on every startup - the first attempt happens before the game has read the mod's
shader files and could never work, which made a real failure indistinguishable from noise.

## [0.3.60]

In development, not yet human-tested. Nothing looks different; nothing is hidden.

**The mod can now build the thing that finds terrain hidden behind hills.** After the game
finishes drawing its own nearby world, the graphics card is holding a picture of how far
away everything on screen is. The mod now takes a private copy of that picture and shrinks
it repeatedly into a stack of smaller and smaller versions, where each pixel of a smaller
one remembers the FARTHEST thing in the patch it stands for. That stack is what lets a
later step ask, about a whole piece of distant terrain at once, "is all of this behind the
hill in front of it?" - cheaply, and without drawing it to find out.

**It decides nothing yet, on purpose.** This step exists to measure what the stack costs,
because the whole idea only pays if building it is cheaper than the drawing it saves, and
no amount of reading the code answers that. It is off by default: `.vhhzb on` turns it on
for a session, `.vhhzb` alone reports its state, and the log grows an `hzb:` line with the
graphics-card time it takes.

Two choices in it are worth knowing about, because both are the difference between working
and quietly deleting scenery. Each smaller pixel takes the farthest of what it covers, never
the average the graphics card would give for free - an average reads as nearer than some of
what is under it, which would hide ground you can actually see through a gap. And the whole
thing refuses to run at all if the game is ever found measuring depth backwards, rather than
guessing and inverting every comparison.

## [0.3.59]

In development, not yet human-tested. Fixes two things the 0.3.58 playtest exposed.

**`.vhheight` printed nothing in chat, and that was a bug in the reply, not the feature.**
The height buckets were labelled `<=4`, `<=16` and so on. The game reads chat text as
markup, so a leading `<` opened a tag it could never close and it refused the whole reply.
The labels are ranges now - `0-4`, `4-16`, `64-256` - and the same line always worked in
the log, which is where the 0.3.58 numbers came from.

**The mod cried wolf about its own shaders on every single start.** It asks the game for
its shaders once when it loads, which is before the game has read the mod's own shader
files - so that first attempt could never work, and the mod logged "shader failed to
compile; LOD rendering disabled" and a matching warning about the batched-drawing variant.
The game then reloads shaders with mod files present and the second attempt succeeds, which
is why terrain drew perfectly well regardless. The errors were noise, and the kind that
matters: reading them in a log is what made batched drawing look broken on this machine
when it is not. The first attempt is quiet now and says what it is waiting for; anything
after it is reported at full volume. The mod also says once, out loud, when the batched
variant compiled - so the log can answer "did it work" rather than only "did it complain".

**And the height report now says where a piece of terrain starts and ends, not just how
tall it is.** 146 blocks tall means something quite different if it runs from y=5 to y=151
than if it runs from y=60 to y=206, and only the first of those is worth acting on.

## [0.3.58]

In development, not yet human-tested.

**Distant terrain is now bounded by how tall it actually is.** Until now the mod judged
every piece of cached terrain against a box running from bedrock to sky, because a piece
never recorded the height of the ground inside it. Sideways that costs nothing - the left
and right edges of your view do the work. Looking up at the sky or down at your feet, it
meant the mod kept working on pieces of ground nowhere near the screen. It now measures
the real top and bottom of what it draws, which it gets for free from work it already does,
and uses that instead. Nothing changes in your cache files; an existing world derives the
new measurement as its terrain loads, like any other.

Solid ground and water are measured separately, since a lake surface sits nowhere near the
lakebed under it and one box round both would give most of the saving straight back.

**And the mod now says out loud how tall your terrain is.** The periodic log line reports
the distribution - the average height of a piece of drawn terrain as a share of the whole
world, and how many pieces the new box rejected that the old one would have kept. That
number decides whether the next stage of the render plan is worth building at all: the
stage after this one hides terrain behind mountains, and it cannot hide a piece that
reaches from bedrock to sky. Nobody knew which of those an ordinary piece of terrain was.

`.vhheight off` puts the old bedrock-to-sky box back for an immediate side-by-side, and
`.vhheight` on its own prints the distribution. If terrain ever vanishes while you look up
or down, that switch is the one to reach for, and the answer is worth reporting.

## [0.3.57]

In development, not yet human-tested. Nothing changes unless you turn it on.

**The batched-drawing comparison can be run as a script rather than typed.** The benchmark
runner takes `-GpuIndirect 0|1`, so the two sides of the comparison are two runs of the same
route with exactly one thing different between them, instead of a chat command flipped by
hand halfway through a session. `.vhindirect` still exists for looking at the two live.

**Distant terrain can now be drawn in a handful of big batches instead of one draw per
piece.** Turn it on with `.vhgpu on` and then `.vhindirect on`; it is off by default and
not saved between sessions. Measurement on this machine said the same view that takes 87
to 182 separate submissions would take 8 to 17 batches, so this is where that saving gets
spent for real. The picture should be identical either way - if anything looks different
with it on, that is a bug worth reporting, and turning it off restores the old path
immediately.

Two things to know while testing it. The delayed occlusion that skips hidden terrain is
suspended while batching is on, because it needs one draw per piece to ask its question;
so compare the two with `.vhtemporal off` on both sides if you want the batching alone.
And pieces the GPU buffers do not hold are still drawn the old way in the same frame, so
partial coverage costs speed rather than terrain.

**Under the hood: one shader, two builds of it.** The shader that draws cached terrain now
lives in a single body file that both paths include, differing only in where each piece's
position and size come from - uniforms for the established path, a buffer for the batched
one. That is what lets "the batched path must look identical" be a real test instead of a
promise.

**Two fixes found by reviewing the above before anyone ran it.** Switching batching on or
off now throws away the hidden-terrain answers collected under the other path, which
would otherwise have shown as missing terrain right after switching back - in exactly the
comparison this switch exists for. And running `.vhgpu` a second time no longer strands
the previous drawing buffers on the graphics card.

**The log can now see the micro-hitches you have been describing.** Nothing in the mod
could measure them: its hitch counters only trip at 25 milliseconds and up, and a whole
frame at 400 FPS is 2.5 milliseconds, so a spike worth a sixth of a frame was counted by
nothing at all. The periodic stats line now carries a `frame timeline:` entry that measures
the gap between one frame and the next, how much of each frame was this mod, and how far
each frame ran over its own recent baseline.

The number to look for is how many frames stood out and how many of those had our own work
elevated too. If the two are far apart, the hitches are not this mod's doing and the next
session should look elsewhere - which is worth knowing before more time goes into our own
code. It measures itself against the frames around it rather than a fixed threshold, so it
means the same thing at 400 FPS as at 60, and a world load does not register as a hitch.

Just play normally with it on; the numbers land in the client log every fifteen seconds.

**Why one world takes a minute to show its horizon, measured rather than guessed.** Your
logs hold six joins. Five of them show the first hundred pieces of distant terrain within
two to nine seconds. One - the big 457 MB world - took sixty seconds, and thirty seconds in
had built nothing at all, with every queue in the mod empty. That is not a slow version of
the others; the mod was not working slowly, it was not asking for anything.

Enough of the mechanism is now established to know where to look: the renderer skips the
walk that asks for terrain until it has at least one piece built, so the very first piece
has to come from somewhere else. In that world it never did. Why is still open, and one log
cannot tell "nothing was ever queued" from "everything queued was still in flight" - which
is exactly the difference that decides the fix.

So this build measures it instead of guessing. If nothing has been built ten seconds after
joining, the log now carries one `Join:` line naming which stage is idle, and there is a
`first mesh after Xs` milestone before the old hundred-mesh one. Join the big world once,
normally, and that line settles it.

## [0.3.52]

In development, not yet human-tested.

**The far edge of the cache now dissolves into the sky the game actually draws.** Every
engine shader asks for sky colour with a daylight value that is not the plain daylight
strength this mod was passing, so the band where cached terrain fades out did not match the
sky behind it - about 20% too dim at dusk and about 60% too bright on a moonlit night,
identical in full daylight. Behind `.vhlight sky`. Not yet human-tested.

**Cached terrain is rebuilt less often when it changes.** When one stored section changed,
the mod rebuilt that section's mesh and all four of its neighbours' meshes, whether or not
the change was anywhere near them - and repeated that at every zoom level, so a single
change could cost up to 35 rebuilds. It now checks which edges of the section actually
moved and only rebuilds the neighbours across those edges. A change in the middle of a
section costs one rebuild instead of five.

**Measured on the frozen benchmark profile, three runs:** 38-40 real content changes
produced 77-80 mesh rebuilds - 2.00 per change against 5.00 before, a 60% cut - with no
frame-rate cost (367-432 FPS against 363-430 for the same route before the change).

**A correction to an earlier claim recorded here.** This changelog previously said that
standing still cost 5,057 mesh rebuilds and about 90 MB of GPU upload every fifteen
seconds, continuously. Measuring it properly shows that was the loading period, not
standing still: for the first two and a half minutes after joining the mod builds the 781
meshes for 3,291 cached sections, at about 237 MB per fifteen seconds, and then it stops.
Once settled, a standing camera costs about **2 MB and three mesh rebuilds per fifteen
seconds**, with many fifteen-second stretches doing none at all. The original figure was a
warm-up measurement labelled as a steady-state one.

So the saving above is real but small in absolute terms, and re-meshing is no longer a
plausible explanation for the frame-time hitches - that hunt moves elsewhere.

## [0.3.51]

**Distant terrain is lit the way the game lights terrain, and sunset and night no longer
drift away from it.** Cached ground matched vanilla in good daylight and diverged further
and further as the day went on, ending up visibly wrong at dusk and at night. The cause was
the light colour: the game tints terrain with an ambient colour built from its reflect
colour, which is deliberately floored at a blue night tint once the sun goes down, while
this mod tinted with the sun colour, which has no such floor and stays orange. After
sundown the two ended up close to opposite hues. Human-tested and reported substantially
better.

Three smaller matching errors were found and corrected in the same pass: the game brightens
all terrain by 22.7% while the sun is high and fades that out as it sets, which this mod did
not do; slopes facing away from the light were 22% too bright at every hour; and at night the
game lights from the moon while this mod still lit from a sun below the horizon.

Established by decompiling the client and decoding the game's own sunlight ramp offline,
with no game run. The earlier leading theory - that the light direction drifted apart
through the day - was disproven by the same reading.

`.vhlight` toggles each correction separately (`moondir`, `ramp`, `ambient`, `boost`,
`sky`, or `all`), so the old lighting remains available for comparison.

## [0.3.50]

In development. The measurement below is game-observed on the primary machine; nothing
about how terrain is drawn has changed.

**Measured: a regional GPU renderer would cut cached-terrain submissions by about 91%.**
On the BodanBoys world at a fixed six-view route, 87-182 opaque submissions per frame
collapse to 8-19 multi-draw batches - roughly eleven times fewer. That clears the 90% bar
the renderer plan set for this stage, so the visible fast path is worth building. Frame
rates were identical to a run with the measurement off, so the shadow itself costs nothing
observable.

**Buffer size is the lever, and it is now a setting.** A batch is one pair of buffers, so
how many on-screen sections can share a batch follows from how many fit in a buffer. At the
original 8 MiB the reduction was only about four times; at 32 MiB it is eleven.
`VINTAGEHORIZONS_GPU_ARENA_PAGE_MB` sets it, so tuning costs a run rather than a build.
Larger buffers pack less efficiently, so a larger ceiling is needed with them.

**Fixes to the measurement itself.** Sections that were drawn but had not made it into the
buffers were silently ignored rather than counted, so a partial mirror reported a
flatteringly small batch count; coverage is now reported as a percentage beside every
result. The memory budget was split between geometry and index buffers by their byte ratio,
but buffers are allocated in pairs, so the index side capped the whole mirror while still
40% empty; the split now follows buffer size. Searching a full page set for room is no
longer counted as an allocation failure.

## [0.3.49]

In development. Source- and harness-tested; nothing here has been observed in game yet.

**Cached terrain is now copied into the large shared GPU buffers a future renderer would
draw from, purely to measure it.** Today every cached piece of terrain is handed to the
graphics card as its own small parcel, so the cost of handing them over grows with how many
there are. The mod can now also pack that same geometry into a few large shared buffers,
grouped by area of the world, and report how few submissions would be needed to draw it.
Nothing is drawn from those buffers and no pixel changes; the established renderer keeps
full authority.

`.vhgpu on` switches the measurement on, `.vhgpu` alone reports what it found, and
`.vhgpu off` releases every buffer. `verify` additionally reads each stored piece back off
the card and compares it byte for byte. It is off by default, is not saved, and is refused
outright on a driver that has not passed the capability checks. Replaced geometry is held
until the graphics card confirms it has finished with it, reclamation is capped per frame
so it can never stall one, and the whole thing lives under a memory ceiling
(`VINTAGEHORIZONS_GPU_ARENA_MB`, 256 MiB by default) because the geometry necessarily
exists twice while it is on.

## [0.3.47]

In development. Telemetry, runtime compute/SSBO validation, and private depth-copy/mip
allocation are game-probed on the primary machine; controlled performance baselines remain
open.

**The renderer now has a legacy-only dual-path boundary for the next GPU phases.** Mesh
publication/removal, frame preparation, opaque/water drawing, world clear and disposal pass
through one coordinator whose visible target is fixed to the established renderer. An
opt-in, CPU-only shadow can mirror section identities and geometry counts after capability
validation, but owns no GL resources and is never asked to draw. Shadow faults disable only
the mirror. World, section-render and resource generations make stale ownership explicit,
and the disposable GPU probes now share exact, verified GL-state restoration. Source and
1,627 fast assertions pass; runtime equivalence remains owner-tested.

**Phase 0 GPU feasibility measurement is now available without changing rendered pixels.**
An opt-in benchmark mode records delayed, nonblocking GPU timings for cached opaque and
water passes plus draw counts, submitted geometry, live mesh bytes, advertised GPU
capabilities and the active depth attachment. The first isolated run on the owner's Radeon
RX 9070 XT confirmed that the instrumentation works and that the chosen generic landscape
camera angle is suitable for repeatable probes.

The entry-point follow-up validated the required advanced OpenGL entry points, compiled and
dispatched a minimal compute shader, read the expected SSBO value and restored the prior
program and generic/indexed SSBO bindings. It cannot activate the proposed fast renderer;
the complete legacy path remains selected.

The private-depth follow-up allocates a same-format, viewport-sized depth texture with a
complete mip chain, blits the active vanilla depth into level zero, verifies framebuffer
completeness and restores the incoming framebuffer and texture bindings. The disposable
probe does not retain the copy or construct a conservative HZB. The isolated primary-machine
run validated a 2,560x1,440 `DEPTH_COMPONENT32` copy with 12 mip levels and no GL errors.
The later uncapped Bodanboys pair is retained only as open-horizon GPU-cost evidence: its
aerial camera placed essentially no cached terrain behind vanilla terrain, so it is not a
temporal-occlusion comparison. The owner now owns FPS baselines and noise-floor evidence.

**LOD cache writes are now coarse checkpoints instead of a stream of tiny transactions.**
Dirty sections remain authoritative in RAM. Each active client or server pipeline starts a
checkpoint no more than once every 30 seconds, freezes at most one section per tick, and
hands at most 256 coalesced snapshots to the storage worker for one SQLite transaction.
Compression, serialization and disk I/O remain off the game thread; leaving a world still
forces an immediate final flush. Exact revision acknowledgements keep mutations made during
a checkpoint dirty for the next one.

**Periodic collection-sized maintenance has been replaced with rolling work.** Seasonal
colour sampling now starts every 30 seconds, updates one tint slot per frame, and publishes
the finished table atomically. GPU mesh eviction checks four resident keys per frame rather
than scanning every mesh every 300 frames, while CPU section eviction checks two keys per
game tick instead of scanning the resident dictionary every five seconds. Server manifest
follow-up scans now match the 30-second persistence cadence.

**The remaining safe SQLite work has left the game thread.** Integrated-singleplayer
sibling-cache blob reads now use a bounded, below-normal read-only worker. OpenGL visibility
queries cannot leave their render context, so they are capped at eight new queries and
sixteen result checks per frame instead. The complete fast tier passes 1,555 assertions and
the Release build is warning-free; no game process was launched for this change.

## [0.3.40]

In development. Automated and source verification are complete; revised in-game layout
acceptance is pending.

**The `.vhconfig` scales are now tighter and more precise after the first in-game review.**
The LOD markers are larger, sit farther from the shared track, and carry their L1-L6 names
inside the handles. Both scales stop at 32,768 blocks, every displayed value uses the full
block number rather than abbreviated `k` notation, and cached draw distance moves in
512-block increments. `Defaults` now restores a 32,768-block draw distance.

## [0.3.39]

Human-tested. The window opened and its first layout received concrete revision requests.

**`.vhconfig` now opens a player-facing LOD settings window.** L1-L6 appear as independently
draggable markers on one logarithmic distance scale. Each marker stops before its immediate
neighbours, keeping the terrain policy ordered, while a separate slider sets the maximum
cached-terrain draw distance. `Defaults` restores the accepted 512 / 1,024 / 2,048 / 4,096 /
8,192 / 16,384 thresholds; `Cancel` discards edits and `Save` applies them live and persists
them.

Older one-distance configuration files migrate to the equivalent doubling sequence.
`.vhdetail` remains as a quick command for resetting that sequence, and no cache, database,
blob, or assist-protocol migration is involved.

## [0.3.38]

Human-tested and accepted. The owner reported an enormous performance increase with very
little visual-fidelity loss.

**The configured detail distance is now the first real LOD transition.** With the default
`.vhdetail 512`, full one-block horizontal detail ends and L1 begins at 512 blocks; L2-L6
then begin at 1,024, 2,048, 4,096, 8,192, and 16,384 blocks. Previously every transition
occurred twice as far away as the command and configuration described. Distance remains
measured to each square section's nearest edge, so a section crossing the nominal circular
boundary stays finer instead of bringing coarse terrain prematurely toward the player.

## [0.3.37]

In development. The delayed occlusion default and its aggressive visual tradeoff were
accepted in game on the owner's machine.

**Cached solid terrain proven hidden by hills is no longer submitted every frame.** The
renderer now wraps selected ordinary opaque terrain draws in asynchronous GPU visibility
queries after vanilla terrain has populated depth. Results are consumed only after the GPU
reports them ready; a zero-sample result skips later submissions, and a periodically drawn
exact mesh doubles as both the visibility probe and the correct terrain for that frame. No
proxy boxes, same-frame wait, or conditional draw dependency is involved.

This is deliberately different from the rejected 0.3.30 prototype. That experiment queried
extra boxes and tried to consume their answers in the same frame, so its overhead replaced
its saving. The accepted path measures real terrain now and reuses the answer later. In the
owner's roughly 4,000-block hill view, the first stationary version raised about 170 FPS to
nearly 500. The accepted motion policy produced roughly 250-350 FPS while moving and turning,
with the exact result varying by area. These are owner-observed playtest ranges, not a
controlled benchmark.

The default `aggressive` profile keeps hidden results through camera turns, rechecks hidden
terrain every four frames while turning, and invalidates after two blocks of translation.
Cached sections at the vanilla/cache ownership seam never inherit a whole-section hidden
answer. A narrow left/right screen-edge band also draws normally while turning, addressing
the fringe distortion exposed by fast yaw without disabling central or stationary culling.
The owner judged the resulting 0.3.37 tradeoff acceptable. `.vhtemporal off` disables the
feature immediately; `.vhtemporalprofile safe|aggressive|extreme` exposes the safety,
accepted, and deliberately unguarded limits for live comparison.

Continuous terrain streaming initially invalidated every visibility result globally. In a
new area this held the game near 190 FPS even when the player was enclosed, while pausing
stopped the churn and allowed about 500 FPS. Mesh replacement now invalidates only that
mesh; readiness events and mask uploads do not erase unrelated results. Hidden exact-mesh
probes provide bounded recovery when the scene changes. `.vhinfo` reports hidden draws,
seam/turning-edge protection, stale results, global invalidations, and pending queries.

## [0.3.30]

In development. The rendering change below was accepted in game on the owner's machine.

**Nearby real terrain now hides distant cached terrain before the cached shader runs.**
Vintage Horizons used to draw immediately before the game's terrain pass. The final image
was correct because real chunks overwrote cached ground, but the GPU had already paid to
shade everything behind the foreground. Cached terrain now draws immediately after real
terrain, allowing the ordinary depth test to reject those hidden pixels first.

In the owner's valley comparison, with roughly 4,000 blocks of cache behind a current hill,
`.vhocclusion on` raised 148 FPS to 179 FPS (about 1.17 ms saved per frame). Looking down at
ground raised 590 FPS to 651 FPS (about 0.16 ms saved). The owner saw only minute distant
changes detectable through immediate toggling and judged them entirely acceptable. The
order is on by default; `.vhocclusion off` restores the earlier order for the current
session.

An earlier same-frame bounding-box query prototype was rejected. It eventually reported
83% of boxes hidden but changed 156 FPS to 155 FPS: its proxy/query/dependency cost replaced
the work it suppressed, and it ran before the nearby real hill existed in depth. None of
that query machinery remains.

## [0.3.27]

In development. Both rendering changes below were accepted in game on the owner's machine.

**Cached solid terrain no longer draws the backs of faces that cannot be seen.** The terrain
mesher now gives every solid face a consistent outward winding, so the GPU can reject the
back-facing half before shading it. Water and thin/cutout surfaces remain two-sided. In the
owner's same-view comparison, `.vhbackface on` raised 218 FPS to 260 FPS with no visible
difference across cliffs, caves, overhangs, high views or low views. The feature is on by
default; `.vhbackface off` is the immediate session-only fallback.

**Cached solid terrain is now submitted nearest first.** Near opaque terrain can therefore
populate the depth buffer before mountains and ground hidden behind it reach fragment
shading. The order is allocation-free after its reusable list grows, applies only to the
opaque pass, and leaves water in its original traversal order. In the owner's same-view
comparison, `.vhfront on` raised 149 FPS to 173 FPS with no visual change. It is on by
default; `.vhfront off` restores the old order for the current session.

These are overdraw reductions, not true occlusion culling. Looking across roughly 4,000
blocks of cached mountainous terrain still measured about 150 FPS against more than 300 FPS
when facing away; 0.3.30 addresses the foreground-overdraw part of that remainder.

## [0.3.23]

In development. The water fix below is confirmed in game.

**Distant water no longer shows a seam at every chunk boundary.** On a large ocean the
cached surface was crossed by a grid of dark vertical lines, one at each cached chunk edge,
and they never went away while you stayed put.

Each cached chunk builds its own shape, and where it has no neighbour to compare against it
closes that edge off with a wall - which is right at the edge of explored world, and wrong
everywhere else. It was deciding "no neighbour" by asking whether the neighbouring chunk was
in memory rather than whether the cache had data for it. Cached chunks are read from disk
nearest-first, so the outward-facing edge of nearly every one of them was built before its
neighbour had arrived, and nothing went back to correct it afterwards. On land the resulting
wall is hidden behind the neighbouring ground; water is see-through, so the wall showed
through the surface as a line.

Cached water now leaves such an edge open, and the chunk is rebuilt once the missing
neighbour actually arrives. Solid ground keeps its wall in the meantime, so a cliff on a
chunk boundary cannot open into a gap. The periodic log reports these repairs as
`seam repairs`.

## [0.3.22]

In development.

**Distant flat ground no longer darkens at dawn and dusk when the ground at your feet does
not.** With the colour itself finally exact, what was left showed up as a match that held at
some times of day and broke at others.

The game deliberately never darkens a flat, upward-facing surface as the sun gets low - there
is a note in its own code saying that block tops coming out darker than block sides looks
wrong. The mod had no such rule and shaded everything by sun angle, so cached ground dropped
to about 55% brightness at sunrise and sunset while the real ground beside it stayed at 95%.
At midday the two agreed, which is why it looked right some of the time.

Cached ground now follows the same rule. Cliffs, slopes and anything not facing upwards are
untouched - the rule can only brighten, never darken.

`.vhtoplight off` goes back to the old shading if you want to compare the two. Worth doing at
dawn or dusk; at midday there is nothing to see. The setting lasts until you quit, so a
restart always returns to the corrected lighting.


## [0.3.21]

In development.

**Distant grass now matches vanilla's exactly, rather than nearly.** 0.3.20 got the shape of
it right - bare dirt showing through a see-through grass layer, with only the grass coloured
for the season - but it asked the game how see-through that grass layer is, and the game
answers that question by looking at **four pixels** of the texture. Four pixels said the
layer covers 57% of the block; the real answer is 69%. So the mod was showing about a fifth
too much bare dirt, and distant ground came out slightly too brown.

The mod now reads the whole texture instead of asking for the four-pixel summary. Measured
against vanilla's own blend for ordinary grassy soil at midsummer, the result is no longer
close - it is the same number.

Sparse and very sparse grass, peat, clay, cob and forest floor all go through the same path,
so they are exact now too. Existing caches repair themselves as they load, as before.


## [0.3.20]

In development.

**Distant grass now has the brown in it that real grass has.** After 0.3.18 and 0.3.19 the
colour was consistent and followed the season, but it was still visibly too green next to
the ground under your feet. Two separate faults were behind it, both found from a screenshot.

The first: the game stores the average colour of a texture and a random pixel of a texture
in **opposite channel orders** - red and blue the other way round. Grass-covered ground is
one of the few things the game answers with a random pixel, and the mod read it as though it
were an average, so grass, and only grass, came through with red and blue exchanged. That is
why it looked as though the grass and the tree colours had been swapped: everything else in
the world was reading correctly.

The second, and the bigger one: grass-covered ground is not one colour in vanilla either. The
game draws bare dirt and then paints a grass layer over it that is only about two-thirds
opaque, and it colours the grass for the season while leaving the dirt exactly as it is. That
untinted brown third is what makes real ground look olive rather than green, and it carries
almost all of the blue - the seasonal grass colour has hardly any blue in it, so anything
tinted by it comes out with none.

The mod now builds the same mixture the game does, and tints only the part the game tints.
Measured against the game's own shader for ordinary grassy soil at midsummer, the green-to-red
balance goes from 28% too green to within 6%, and the blue from nearly absent to slightly
generous. Sparse and very sparse grass get their own correct amount of dirt as well.

Existing caches repair themselves as they load, as before.


## [0.3.19]

In development.

**Distant grass is the right green for the season now.** 0.3.18 fixed neighbouring tiles
being different colours; this fixes the colour they all agreed on being slightly wrong.

The game does not have one grass colour per season. It has a strip of sixteen slightly
different shades for each point in the year, and every individual block picks one of the
sixteen based on where it stands - which is why a real meadow up close is subtly mottled
rather than a flat sheet of green. The mod was taking a single one of those sixteen and
using it for every field in view. In midsummer they range from a dark olive to a bright
yellow-green, so the mod's distant green could be off by about a quarter, in either
direction, and it silently changed to a different one of the sixteen as you travelled.

The mod now mixes all sixteen the way a real field does, sampled across the ground around
you, so distant grass matches the meadow at your feet and stays put as you move. The same
correction applies to every seasonal tint, so autumn leaves benefit too.


## [0.3.18]

In development.

**Neighbouring patches of distant ground no longer come out as completely different
colours.** One tile of cached terrain would be green and the tile beside it brown, with a
hard edge between them, on ground that is the same grass in the real world.

The cause: when the mod files away the colour of a block, it asks the game "what colour is
this block". For grass-covered ground the game answers with **a randomly chosen pixel out of
the grass texture** - a different one every time it is asked. The mod asks once per cached
tile, so each tile picked its own random pixel and painted its entire surface with it. In
the cache from the last playtest, one single block type - ordinary grassy soil - was stored
under 38 different colours across 1,041 tiles.

The mod now works out one colour per block type, once, by averaging many of those draws, and
every tile uses it. Blocks that gave a straight answer before are unaffected, and chiselled
blocks still take their colour from the materials actually in them. Existing caches repair
themselves as they load, so nothing needs re-exploring and no cached terrain is thrown away.


## [0.3.17]

In development.

**Each vanilla chunk now gets its own ground by default.** Until now the mod handed terrain
over to the game at a single measured distance, one radius for the whole world, because the
per-chunk version had a band of missing terrain in it. That band was fixed in 0.3.16 and
confirmed gone in play, and the overlap the fix accepts at the seam went unnoticed, so the
per-chunk version is now what you get.

In practice: cached terrain gives way to real terrain chunk by chunk instead of at one
circle, and a cached piece the game has completely covered is not drawn at all, which is
where the frame-rate gain comes from. `.vhmask off` goes back to the single distance, and
the choice is saved between sessions now rather than lasting only until you quit.

Worth saying plainly: this is a default change made on one player's verdict on one machine,
one world and one view distance, and the mod has not been benchmarked since 0.3.9. If it
looks or performs worse for you, `.vhmask off` is the whole fix.

## [0.3.16]

In development. Both changes are live only with `.vhmask on`.

**The band behind you was terrain the game had quietly stopped drawing.** The game only draws
a chunk of world while it is within your view distance, and it checks that every single frame,
right before drawing. But none of the other signs that a chunk is being drawn change when it
falls out of range: the chunk stays loaded, keeps its shape in memory, and keeps its "drawn"
marker, which only ever gets set and never cleared. Stand still and the game even stops
recalculating what is visible at all.

The mod was reading those signs and concluding the game had that ground covered, so it hid its
own cached terrain there. Nothing drew it. That produced a strip of empty world a couple of
chunks wide, always on the side you had just travelled away from - the side that had loaded
chunks out there in the first place - and standing still never fixed it, because standing
still is exactly when nothing gets re-evaluated.

The mod now applies the same distance rule the game does before handing ground over, and stops
about a chunk and a half short of the true edge. It has to: the game measures the distance to
wherever the terrain in a chunk actually sits, not to the chunk itself, so stopping exactly at
the edge would leave a thinner version of the same empty strip. The trade is that cached
terrain may now be drawn over the outermost sliver of real terrain, which shows as a seam
rather than a gap. The `.vhwhy` and `.vhholes` reports used to answer "the game is drawing this
chunk" for exactly these cells; they now say the chunk is beyond the draw range.

**The ownership map on the graphics card stopped re-poisoning itself with air every 32 blocks.**
0.3.15 stopped empty air from hiding cached terrain, which fixed the sheared horizon. But that
rule was only applied to single updates. The full rebuild - which runs every time you cross a
chunk boundary, so constantly while moving - marked air as the game's again, and only the
once-a-second repair pass cleaned it up. Air ownership is now recorded once and honoured by
both paths, so travelling no longer reintroduces the fault 0.3.15 fixed.

## [0.3.15]

In development.

**The band was the mod cutting the top off its own horizon.** Painting the hidden pixels red
showed the whole band lighting up, which meant the mod really was hiding it - while every
internal record said the ground there belonged to the game and the game was drawing it.
Both were true at once, and that is the answer.

The mod's cached terrain is an approximation, so in places it stands taller than the real
world. The extra height sits in the empty air above the real ground. The mod was treating
air as the game's to draw - correct in one sense, since there is nothing there - and hiding
its own terrain in it. But the game draws nothing in empty air, so hiding there removes the
only thing that was drawing and shears the top off the distant landscape. Hence a band, at
the horizon, that never fills in.

Air no longer hides anything. It still counts as the game's territory everywhere else, which
matters: a column of world only counts as the game's when all of it does, and every column
has sky above it - refusing that outright broke an earlier build completely.

The trade is deliberate: where the approximation overshoots, cached terrain may now show
slightly above the real ground instead of being cut off. A hole is worse than an overlap.

**Also, the map on the graphics card now rebuilds itself from the mod's own records once a
second.** It was only ever updated incrementally, and an incremental copy is only as correct
as the completeness of its update paths - one missing path caused a separate fault fixed in
0.3.13. Any future gap between the two now closes within a second, and the periodic log
counts the corrections so a missing path cannot hide behind the repair.

## [0.3.14]

In development. Diagnostic.

**`.vhpaint on` colours the terrain the mask is hiding bright red instead of hiding it.**
Every argument about this has gone through the mod's own bookkeeping, and that bookkeeping
has been reporting itself healthy while the gap stayed on screen. This asks the picture
instead: if the gap turns red, the mask is hiding that terrain and the question is why; if
the gap stays empty, the mask never touched it and every explanation offered so far - this
one included - has been aimed at the wrong thing.

Whole-piece dropping is suspended while painting, so nothing can escape the paint by never
reaching the graphics card at all.

## [0.3.13]

In development.

**Found and fixed the band of missing terrain.** The mod keeps a small map on the graphics
card saying which patches of world the game is drawing, and that map is a fixed-size ring
that scrolls as you move: a patch leaving the far side hands its slot to a patch arriving on
the near side. When a patch left, the mod forgot it internally but never cleared its slot on
the graphics card - so the arriving patch inherited the departed one's answer. Where that
answer was "the game is drawing here", the mod hid its own terrain over ground nobody was
drawing.

That is why it appeared as a band rather than scattered holes, why it sat behind you as you
flew, why it never filled in on its own, and why every check came back clean: the mod's own
records were correct the whole time and only the copy on the graphics card was stale. It also
explains why none of the ownership rules helped, and why turning off whole-piece dropping
changed nothing.

The routine to clear a departed patch already existed and was documented as necessary.
Nothing had ever called it, from the first version of this feature through 0.3.12. A test now
fails the build if that stops happening again.

## [0.3.12]

In development. Diagnostics.

**`.vhskip` splits the two things the mask does.** Testing established that with the mask on,
every patch of world the mod hands to the game is genuinely being drawn by the game - and the
holes are still there. So the mod is choosing the right patches and doing the wrong thing
with them. There are exactly two places that happens: hiding individual pixels, and dropping
a whole cached piece before drawing it at all. Both only run with the mask on, which is why
they have been indistinguishable.

`.vhskip off` leaves the pixel masking working and stops the whole-piece dropping. If the
holes go, it is the piece dropping; if they stay, it is the pixel masking. Nothing else in
this build changes behaviour.

Note that `.vhholes` cannot find anything while the mask is on, and that is expected rather
than reassuring: the mod already refuses to claim a patch the game is not drawing, so the
command has nothing left to report. It is meaningful with the mask off, where that rule does
not run.

## [0.3.11]

In development. Diagnostics.

**`.vhwhy` was searching 512 blocks and answering about the rest.** The cached band runs out
to the mod's full draw distance, so a hole in its outer half sat past the end of the search
and the command reported "nothing wrong" about ground it had never looked at. It now searches
as far as the mod draws.

**`.vhholes` finds them without aiming.** A band behind you is not something a view ray can
be pointed at, and whatever is visible through a hole answers for itself. This sweeps every
patch of world the mod has handed to the game, reports how many of them the game is not
actually drawing, and lists the nearest few.

Both now print every signal the game offers about a patch side by side - whether it is
empty, whether the game holds a mesh for it, the ray culler's verdict, whether the mesh is
flagged not to draw, and whether it was last inside the view. Each of those has been mistaken
for "the game is drawing here" at some point in this investigation, and reading them together
is what stops the guessing.

The mod also now treats a mesh flagged not to draw as not drawn, which is a separate switch
from the culler's verdict and was being missed.

## [0.3.10]

In development.

**The mod was asking the game the wrong question, and a player's experiment proved it.**
Flying high enough makes the game stop drawing the ground directly below you - in plain
vanilla, with no mods at all. Everything the mod was using to decide "the game is drawing
here" still said yes throughout, so the mod kept hiding its own terrain over ground nobody
was drawing. That is the hole.

The reason: the mod asked whether a patch of world had *ever* been prepared. That marker is
set once and never cleared. Meanwhile the game decides what to actually draw every frame, by
tracing outward from the camera and marking what it reaches, and it has a separate path for
when the camera is above a height limit - which is exactly the case that was tested.

The mod now reads the game's own per-frame verdict instead. It is public information, so no
guesswork is involved, and a check fails the build if a game update moves it. Unknown still
counts as "the game is drawing", so a wrong answer can only cost the correction and never
uncover live terrain.

`.vhwhy` reports the same thing now, so it will no longer say a hole looks fine. `.vhgeom`
still switches the rule off for comparison.

## [0.3.9]

In development.

**`.vhgeom` lets you switch 0.3.8's change off in game.** 0.3.8 stopped treating ground the
game claims but holds no terrain for as the game's to draw. Testing found more holes after
it, not fewer, which does not follow: that change only ever makes the mod draw *more* of its
cached terrain, never less. So if it is responsible, it is because the extra terrain needs
meshes that cannot be built fast enough, and the gap you see is terrain that has not been
built yet rather than terrain being hidden.

`.vhgeom off` reverts to 0.3.8's predecessor behaviour without a new build, so the same hole
can be looked at both ways from one spot.

## [0.3.8]

In development.

**The confirmed cause of the holes is now fixed, behind `.vhmask on`.** A player standing at
a hole ran `.vhwhy` and it reported the exact combination this build was built to find: the
game claimed that patch of world, held no terrain in it, and the mod suppressed its own
cached terrain there and skipped drawing the whole cached piece as well. Nothing drew that
ground, and nothing ever would.

The reason the game can claim ground it is not drawing: its "drawn" marker is set once and
never cleared, so it means "prepared at some point", not "there is terrain here now". A
patch can lose its terrain afterwards and still report drawn forever. The mod no longer
treats such a patch as the game's to draw. Empty sky still counts as the game's, which
matters - every column of the world has sky above it, and refusing that is what broke an
earlier build.

The rule applies only while `.vhmask on`, so the default path is byte-for-byte what was
measured before. It has not been visually confirmed yet.

**Two of my own faults, fixed.** The height breakdown in the periodic log always printed
zeros. And the diagnostic added in 0.3.5 asked the game about every patch it probed, which
takes the same internal lock the game's own loading threads want - worst exactly while a
world is coming up. It now asks only where the answer can change a decision. That is a
suspect for cached terrain being slow to appear after joining, not a proven cause: a log
from a fresh join shows the first hundred cached pieces taking 36 seconds against 6 in an
earlier build.

## [0.3.7]

In development. Diagnostics only; nothing about drawing changed.

**`.vhwhy` can now tell you why a hole is a hole.** Stand looking at one and run it. For
each patch of ground along your line of sight it now also reports what the game itself is
holding there, which is a different question from whether the game says it drew it: the
game's "drawn" counter advances for a chunk of pure air and is never reset afterwards, so
it means "this was prepared at some point", not "there is terrain here now". When the mod
is hiding its cached terrain, the game claims the chunk, the chunk is not air, and the game
holds no terrain for it, the report says so in as many words - that combination is ground
that nothing at all is drawing.

It also no longer walks past that case. `.vhwhy` used to stop only at ground the game says
it is not drawing, so a chunk the game claims while holding nothing looked fine to it and
the answer came back "nothing wrong". You get one verdict, not a list: it reports the first
patch along your line of sight that qualifies, so the terrain behind the hole does not
enter into it.

The periodic log also records where those chunks are, by distance and by height. In a
standing test most of them are underground, where holding no terrain is normal and
invisible, which is why the raw count on its own is not evidence.

## [0.3.6]

In development.

**The per-chunk ownership mask was never actually working, and now it is.** The mod tells
the graphics card which patch of the world each piece of cached terrain belongs to by
handing the shader that piece's position. That one value was being sent in a format the
graphics driver rejects: it refused the value silently, kept the previous one - zero - and
recorded a complaint in the log once per frame. So every piece of cached terrain asked
about ownership as if it sat at the world origin, the answer was almost always "outside the
tracked area", and the per-pixel half of the mask discarded nearly nothing.

That is why four separate attempts to explain the holes came up empty: they were all
looking at bookkeeping that was working correctly. What was broken sat one step later, in
the handoff to the graphics card. Two isolated test runs on the same scene proved it -
19,126 graphics errors per run with the mask on, zero with it off, and zero again after the
fix - and a check now fails the test run if any value is ever sent that way again.

**What this means for playing:** `.vhmask on` now does what it was described as doing, and
it has never been visually judged in that state. The holes may be gone, changed, or moved.
The whole-piece skipping that produced the earlier measured frame-rate gain was always
working and is unchanged; frame rate in a standing test was unaffected by the fix.

## [0.3.5]

In development.

**Fixed a startup fault that switched off part of the mod without saying so.** Two different
commands had been given the same name, `.vhwhy`. The game refuses the second one and stops
loading the mod at that point, so `.vhdetail` did not exist at all and the log recorded
VintageHorizons as a failed system while it carried on drawing. The hole-finding `.vhwhy`
keeps its name; the report about terrain drawing coarser than it should is now `.vhcoarse`.
An automatic check now fails the build's test run if two commands are ever given one name
again.

**The leading explanation for the terrain holes turned out to be wrong, and the mod now
measures the right thing instead.** The game keeps a counter that says a chunk of the world
has been drawn, and it advances that counter for chunks that are pure air without drawing
anything - so the mod could not tell "there is real ground here" from "there is sky here".
The previous conclusion was that the game's own empty-or-not flag could not be trusted to
separate them. Reading the game's compiled code shows the opposite: that flag is sent by the
server along with the chunk, and the game itself uses exactly it to decide whether to draw.
What went wrong in an earlier test build was the rule built on top of it, which took
ownership away from every patch of sky and therefore from every column of the world at once.

Sky being empty is normal and explains the large count reported by the previous build. The
mod now looks for the one case that could actually leave a hole: a chunk that is not empty,
that the game says it drew, and for which the game holds no terrain mesh at all. That count
appears in the periodic log as `drawn-without-geometry chunks`. Nothing acts on it yet; it
decides whether the theory survives at all.

## [0.3.4]

In development. Test builds now carry an incrementing patch number so a reported symptom can
be tied to the exact build that produced it, which the `-dev` suffix could not do. The work below is established and playable behind its own switch, but
it has not been packaged for release, and the release drops the suffix: see
`docs/RELEASING.md`.

**Each vanilla chunk can now own its own ground, instead of one distance deciding for
everything.** Turn it on with `.vhmask on`; it is off by default while it is being
evaluated. The mod keeps a marker for every 32x32x32 chunk the game has finished drawing
and hides cached terrain exactly there, so an unloaded chunk beside you no longer pulls
cached coverage back in every direction the way a single radius had to. Cached pieces that
are wholly replaced are no longer sent to the graphics card at all, which measured a 7.3%
higher frame rate in a controlled standing comparison, with about 42 of every 149 draws
skipped and no change to how much terrain stays in memory. The marker map costs 32 KiB for
a 256-block view distance and three microseconds to update.

Cached terrain also stays out of the near field: it remains suppressed within 48 blocks of
the camera while the chunk you are standing in is confirmed drawn, so per-chunk ownership
cannot put coarse cached geometry at arm's length. If anything goes wrong - a failed
texture upload, a different dimension, an unavailable tracker - the previous measured
radius takes over immediately, and terrain that has not been confirmed always falls back to
the cache rather than disappearing.

Testing at far above normal flight speed found that ownership could not keep up: cached
terrain drew over real terrain, and flying backwards left a band of missing world where the
game had unloaded chunks the mod still believed were drawn. Discovery now follows the
direction of travel rather than restarting from the middle of the view, the probe budget
opens up when it falls behind, and loss detection sweeps the whole boundary each time the
camera crosses a chunk. Formats, protocols and the database schema are unchanged.

**The near handoff now measures where vanilla terrain actually is.** Cached terrain was
hidden inside a fixed radius of half the vanilla view distance, which left a wide band
where both terrains drew the same ground. The radius is now the distance to the nearest
vanilla chunk column the client has not finished rendering, less one chunk of margin. At a
256-block view distance a stationary measurement moved the handoff from 64 to 192 blocks,
shrinking the overlap band from about 192 blocks to between 22 and 96. Coverage is restored
in the same frame when measured ownership shrinks, while growth waits half a second and
applies the smallest radius seen while waiting, so an unloaded chunk cannot leave a hole and
the boundary does not flicker. If the tracker is unavailable or the player leaves the
default dimension, the previous constant returns immediately. This is a visual change only:
cached terrain inside the radius is still drawn and discarded, so no draw-call or GPU saving
is claimed. A person evaluated the packaged build in game and found it acceptable.

**The readiness tracker was validated in a real client, and a defect it exposed is fixed.**
Its interior maintenance sweep only revisited cells it had already committed as vanilla
owned, so it could lose ownership but never gain it; because the client announces a dirty
chunk before that chunk finishes tessellating, a cell's first probe usually failed and
nothing ever looked at it again unless the camera crossed a chunk boundary. One measured
fifteen-second interval spent 432,744 probes re-confirming cells it already owned and none
on the 1,801 cells awaiting an answer. Maintenance no longer filters by state. Across five
isolated runs the tracker held 232 of 441 columns fully owned with no probe errors, no
dropped events, no renderer phase reaching 25 ms, and 18-20 microseconds of average frame
cost. Engine-announced chunk events are now counted separately from the tracker's own
sweeps, and the benchmark runner gained readiness convergence, budget, and
wasted-budget assertions. Formats and protocols are unchanged.

**Chunk-aware vanilla readiness now runs as a pixel-neutral shadow tracker.** An exact
source trace of the installed 1.22.7 client found that `ChunkDirty` precedes tessellation,
`IsChunkRendered` can become true before tessellated output is uploaded, the post-upload
callback is internal, and no public chunk-unload event covers the observed removal path.
The renderer therefore combines dirty-event candidates with bounded polling, requires two
render-frame-separated true observations before readiness gain, and revalidates the
streaming boundary first for prompt loss detection. Fixed tagged-ring storage, coalesced
queues, stale-publication rejection, L0-L6 aggregates, and diagnostics are implemented and
covered by the 1,176-assertion Release tier. The state is intentionally excluded from draw
classification: the existing radial handoff remains the sole pixel owner until runtime
convergence and cost are measured. Formats and protocols are unchanged.

**Cached-terrain transition artifacts have source fixes and an exact handoff plan.**
Terrain color variation now uses a stable section world origin instead of camera-relative
render coordinates, and the five-block approach sink has been removed. The old 78.5%
distance cutoff could discard fallback before vanilla chunks streamed; the current
playtest uses a conservative inner radial handoff with at least 192 blocks of fallback
overlap. That radius remains a stopgap because it cannot identify individual rendered
chunks. The approved follow-up is a bounded hybrid: fully cache-owned meshes use the
unchanged draw path, fully vanilla-owned meshes are skipped on the CPU, and only mixed
frontier meshes sample a compact 32x32x32 readiness mask. Twenty-three focused assertions
were added and now pass as part of the later 1,176-assertion Release tier; the latest
Release playtest package was built for human evaluation. Formats and protocols are
unchanged.

**Server-assist progress logging no longer blocks the server tick.** The elevated-rate
transfer benchmark reproduced multi-millisecond assist tails at the synchronous
every-200-sections notification. Correlated setup/publication/admission, send, allocation,
and GC-crossing telemetry isolated a 3.655 ms callback whose two packet sends totalled
0.075 ms while the progress-log boundary occupied 3.573 ms; no managed collection crossed
the call. The hot-path notification is gone, while `/vhserver` and opt-in interval stats
retain cumulative sections and bytes. The unchanged guarded fix run installed 273
sections, exercised all 16 request slots, declined nothing, and kept active-transfer
assist service at or below 2.061 ms. Formats and protocols are unchanged, and the Release
tier now passes 1,058 assertions.

**Integrated-singleplayer sibling retry and mip recovery are now guarded end to end.**
The Windows runner can launch a named world in a separate integrated sandbox, distinguish
client and `-server` cache files, parse both in-process logs, force one transient local
offer miss, and require that exact section to install later. A clean-cache `/vhgen` run
discovered 211 sibling keys and installed 63 sections, including the forced-miss key, then
converged with no wanted request or client pipeline/storage work left. The client-only mip
interruption hook can no longer be won by the integrated server's storage worker. A hard
integrated-process interruption retained one durable client obligation; recovery loaded
and cleared it, and a third fresh process required zero persisted obligations. Formats
and protocols are unchanged, and the Release tier now passes 1,056 assertions.

**Cache writes now clear dirty state only after the exact revision is durable.** Frozen
section snapshots carry runtime-only revisions and the storage worker returns an explicit
success or failure for every executed write. A stale success cannot erase a newer change,
failures retain dirty state under bounded exponential retry, and repeated pending saves
for one section coalesce to the newest snapshot. Foreign terrain keeps its remote fallback
until a local write succeeds. World close repeatedly drains accepted writes and then
queues the dirty revisions exposed by those acknowledgements until clean or a fixed
timeout; any remainder is logged as exact section coordinates and revisions. The disk,
blob, and network formats are unchanged. The 1,050-assertion Release tier covers injected
failure/retry, repeated mutation, coalescing, a 300-key drain, and newest-row restart. A
3,132-section game cache then reopened, wrote 138 revisions, converged to zero unsaved/
backlog/errors, and shut down normally.

**Mesh preparation and GPU upload are boundary-budgeted.** Render-thread snapshot
production now stops after 1 ms, 2 MiB of estimated retained section arrays, or four
jobs; completed GPU results stop after 2 ms, 4 MiB of live vertex/index data, or four
results. One first item always progresses even if oversized. The complete new
opaque/water pair uploads before the previous mesh is disposed, so a partial failure
retains visible terrain and restores its dirty obligation. New telemetry reports
snapshot/upload throughput, queued bytes, oldest age, direct GL upload time, and disposal
time. A 601-section moving route and a 12,800-block growth route to 3,132 persisted
sections exercised both budgets. The larger run processed 94,285 snapshots/uploads,
bounded sampled queues to 18 snapshots and four uploads, measured direct GL upload below
6.9 ms, recorded no 25 ms renderer phase, and converged every guarded queue. Human visual
review and cross-driver evidence remain open.

**Render-dirty scheduling is incremental between coarse camera-cell crossings.** Exact
dirty membership now publishes new-key deltas into a nearest-first priority index instead
of pruning and searching the complete set every rendered frame. The index rebuilds after
a 256-block camera-cell crossing, detail-policy change, or world clear; stale entries are
validated and temporarily busy mesh/load keys retain their obligations. Twenty focused
assertions cover ordering, pruning, bounded progress, reprioritization, and teardown. A
601-section functional route settled all four moving/full-turn waypoints and converged
543 meshes plus every guarded queue to zero before graceful shutdown. This is functional
evidence, not a controlled performance comparison. A later 3,132-section route also
converged with bounded renderer queues; causal scheduler timing and human review remain
open.

**Visibility-aware quadtree traversal has controlled runtime evidence.** The renderer now
rejects a node's conservative world-height frustum box before descending, so an invisible
subtree performs no draw selection or mesh demand. Refinement waits only for visible child
slots. GPU residency uses a separate distance-and-age policy aligned with CPU section
eviction, so camera direction cannot evict the mesh hierarchy behind the player. In a
same-cache 601-section dedicated-process comparison, selected nodes fell 64.2%, weighted
average traversal time fell 19.8%, and weighted average draw-submission time fell 9.3%.
Both sides retained 543 meshes with zero evictions and zero reported 25 ms game ticks.
Aggregate FPS was effectively unchanged and is not claimed as an improvement. A
later 3,132-section route established automated scaling and convergence, while human
in-motion clipping/turn-around review remains open.

**Interrupted mip work now has durable restart evidence.** The isolated Windows runner can
wait until a real `ApplyToParent` row is written, revalidate and terminate only its sandbox
client, then require the recovery process to load persisted mip work and converge all
capture, mip, save, load, and storage guards. The interrupted run retained one obligation;
the recovery process loaded it and drained cleanly, and a third fresh process reopened the
same 601-section cache with zero persisted obligations. The hook is inert outside an
explicit benchmark environment. This paragraph records the dedicated client/server proof;
the integrated equivalent is recorded in the newer entry above.

**Semantic mip convergence and restart evidence.** The Windows runner can now require a
post-route client state with no pending capture input/results, worker errors, mip
queue/in-flight/dirty work, unsaved sections, asynchronous loads, or storage backlog/errors;
the parsed proof is preserved beside the frame CSV. A 120-second warm-cache movement run
captured 2,401 columns with no 25 ms Vintage Horizons tick and converged completely during
cooldown. A fresh client/server process then loaded 601 sections from the resulting cache
and converged again. These runs establish graceful sustained-work and persisted-restart
behavior, not active-work interruption or integrated-singleplayer recovery.

**Server-assist database reads no longer block the server thread.** Assist blob requests
now use a bounded dedicated reader with its own unpooled read-only SQLite connection.
Player-session tags and ordered in-flight batches preserve response order and prevent a
completed read crossing reconnect; database failures produce explicit retryable replies.
The repeated 64/s cold-client/warm-server route again requested, received, and installed
395 sections with zero declines. A 17.481 ms reader call coincided with only 0.989 ms
maximum owning-thread assist work, directly proving separation. A later 32.450 ms assist
outlier occurred while reads stayed below 0.2 ms and remains a separate send/GC/scheduling
tail rather than evidence that SQLite is still on-thread.

**Completed generation/assist evidence and fixed early-join transfer stalls.** The Windows
runner now proves active server cache state, completed transient generation, and saturated
assist transfer rather than trusting scenario labels. A radius-8 run generated all 289
columns transiently with zero timeouts/height-map failures and kept 256/256 sampled
positions absent from the savegame. The first cold-client/warm-server assist run exposed a
race: all 16 request slots filled before the joining player appeared as `Playing`, and the
50 ms server loop silently removed the queue. Retaining bounded requests until the
disconnect event reports a real departure let the unchanged rerun request, receive, and
install 395 sections with no declines and no client 25 ms tick. The run also measured
synchronous server blob reads at 3.75/17.5/68.755 ms p95/p99/max, establishing the
before-change baseline for the dedicated-reader result above.

**Reproducible warm-join and completed-sweep evidence.** The Windows isolated runner can
now require a warm or cold client cache, pin a server configuration on a fresh process,
require an exact server completion line, and preserve cache/completion provenance beside
the frame CSV. A warm join adopted 558 cached sections; its first interval reached 11.180
ms maximum game-tick time and drained 181 background results by 30 seconds, with no tick at
or above 25 ms. A pinned 24-chunk sweep examined 3,249 dependency-aware positions and
finished in about 68 seconds: 1,018 existing columns loaded, 377 frontier columns skipped,
nothing generated, and 256/256 sampled absent positions remained absent. Server pipeline
ticks peaked at 17.874 ms with no 25 ms hitch. These are single warm-cache isolated
server/client runs, not integrated-singleplayer, cold-cache, default-radius, or human
visual evidence.

**Server observability and telemetry cost evidence.** Explicit stats sessions now report
server capture-pipeline, sweep, transient-generation, and assist phases with p95/p99/max,
hitch, queue, and managed-allocation context. The isolated runners can install the server
mod and perform a genuine stats-disabled comparison; auto-unpause no longer implicitly
turns allocation sampling on. Two warmed stationary on/off pairs measured about a 0.7%
average-FPS and 1.0% median-FPS cost at roughly 445 uncapped FPS, while inconsistent 1%
lows support no tail-latency claim. A later pinned sweep reached completion with bounded
reported server ticks. Live assist blob/send work and completed transient generation
remain open.

**Clean-cache exploration evidence.** A new one-way benchmark follows the active capture
frontier for 1,600 blocks without looping back through earlier legs. Two independently
reset client-cache runs had no Vintage Horizons game ticks at or above 25 ms; their worst
ticks were 15.790 and 10.950 ms. Capture backlog stayed within 20 results / 1.61 MiB /
234 ms and 11 results / 0.89 MiB / 62 ms, then converged during an opt-in endpoint cooldown.
The cooldown holds the final view only after frame measurement and leaves existing route
behavior unchanged by default. This is client-only evidence on one machine; human review
of cold motion, live assist transfer, and integrated-singleplayer scenarios remain open.

**Smoother capture publication during warm-cache traversal.** A full corrected
movement/rotation route reproduced capture-result publication at 12.038 ms on the game
tick. Publication now stops at result boundaries after 2 ms or 512 KiB, retains the
existing item ceiling, and applies backpressure across queued/in-progress jobs and
completed/deferred results. One oldest result always progresses, and cross-world results
are rejected by world epoch. The same full route reduced the measured capture maximum to 5.732 ms while
holding backlog to 9 results / 0.70 MiB / 93 ms old, with average FPS within 0.2%, improved
1% lows at all four waypoints, and no ticks at or above 25 ms. One admitted result remains
non-preemptible. The route crossed terrain already present in the VH cache; a human watched
it and reported smooth motion with no noticed clipping or turn-around stalls. A separate
clean-cache capture-frontier route is now measured; integrated scenarios remain untested.

**Reproducible moving-camera performance route.** The isolated benchmark can now follow
deterministic harness-owned trajectories as well as hold fixed viewpoints. A bundled
1,600-block loop moves continuously while rotating the camera through four full turns,
targeting streaming/capture, traversal, projection stability, and turn-around behavior
without measurement-time teleport commands. Legacy routes retain their original behavior,
and focused checks cover parsing, interpolation, angle preservation, engine pitch mapping,
and loop continuity. The harness also now translates its conventional zero-degree horizon
to Vintage Story's PI-centred camera pitch and pins both mouse axes. Earlier route
screenshots were sky-biased; their capture/mip tick comparison remains useful, but they
are not renderer-load or visual evidence. A corrected terrain-facing warm-cache route
completed with five projection resets and no tick hitches. Human review reported smooth
motion with no noticed clipping or turn-around stalls. Clean-cache endpoint screenshots
are now inspected; human review of the cold route in motion remains open.

**Smoother adoption of server-assisted and singleplayer-cache terrain.** Compressed
foreign sections are now inflated and structurally parsed by the storage worker instead
of on the game tick. The owning thread still performs the live block lookup, terrain
classification, recolouring, and final publication under its existing time/byte budget.
World identity and local-win checks prevent a delayed foreign result from overwriting
terrain the client captured while decode was pending. Network request slots now remain in
flight until actual publication rather than packet arrival. Corrupt or future data fails
one section without stopping later decode work. Focused checks cover queue bounds,
thread-safe deferred palette state, failure isolation, and request transitions. A brief
human playtest reported a noticeable subjective improvement; a controlled assist or
sibling-cache benchmark is still pending.

**Better evidence for allocation-driven stutter.** Explicit stats and benchmark sessions
now record managed allocation totals and worst single-call allocation for client tick,
pipeline, and renderer phases. The counters are opt-in, scoped to the measured client
owners, and read outside the elapsed-time boundary. This makes later movement tests able
to distinguish a phase's own work from memory pressure and garbage-collection effects.

**Smoother server sweeps, generation, and terrain transfer.** Savegame sweeping,
transient generation, and server-assist serving no longer release a full second's work in
one callback. Their configured rates are spread across normal ticks with small elapsed-time
ceilings and bounded probe publication. On the client, arrived server sections, local
singleplayer-cache blobs, and completed background loads now stop after 2 ms or 512 KiB in
a tick instead of draining solely because results are ready. FIFO work always advances by
at least one section, and telemetry reports queued bytes and oldest age. These policies are
source- and harness-tested. Dedicated-server sweep, completed generation, and saturated
assist now have runtime evidence; integrated-singleplayer and human playtesting remain
pending.

**Less per-frame renderer work.** The renderer used to scan every resident distant-terrain
mesh on every frame to find the camera's far edge. Because that distance was an exact
camera-relative number, ordinary movement could also rebuild the game's projection for
tiny changes. The renderer now maintains the outer world-space bounds as meshes arrive and
leave, so the steady calculation takes constant work however large the explored cache is.
The camera projection grows immediately in safe 512-block steps and waits five seconds
before shrinking to a stable lower step. The `.vhfar` cap behaves as before. Isolated
checks and a full automated moving-camera route cover the bounds and projection policy.
The warm-cache route also passed human clipping and turn-around review; behavior while
new distant coverage first arrives remains open.

**Fixed: a temporary section miss no longer leaves that distant terrain stuck for the
session.** A local singleplayer-cache read that missed could stop being wanted while still
occupying an in-flight slot. A server's retryable "not written yet" answer could likewise
finish the network attempt without restoring the pipeline request. Both paths now release
the completed attempt and return the section to an explicit retryable state. Server retries
wait 7.5 seconds and span a bounded window of roughly one minute; permanent refusal and
bad data remain terminal instead of retrying forever.

**Faster large singleplayer and server-assisted caches.** The integrated-singleplayer
client no longer enumerates the sibling server cache's complete SQLite key index on the
game thread. A dedicated read-only worker scans at a coarse cadence and publishes only new
keys in bounded batches. Incoming server manifests are also applied once, one bounded
chunk at a time, instead of passing the complete retained offer set through the pipeline
on every tick. Idle game-thread work no longer grows with every section ever explored or
offered.

**Faster active exploration.** Building coarser horizon levels used to collect, sort, and
merge vertical boundaries on the game tick. In the reproduced short exploration route,
that phase reached 20–22.5 ms p95, 32.5–35 ms p99, and 103.1 ms maximum. The merge now runs
on a bounded worker and carries world/revision identity so an old result cannot overwrite
newer terrain. Two repeats of the same route ended with no mip errors or backlog and no
game ticks at or above 25 ms. These are controlled short-route measurements; long
continuous play and interrupted-restart testing remain open.

## [0.2.1] - 2026-08-15

**Fixed: chiselled blocks drew as one flat wrong colour in the distance.** Reported as
purple. A chiselled block's colour lives in its block entity, and only a probe at the
block's exact position finds it - the world map colours chisel work the same way. The
LOD colour probe asked at a stand-in position, the centre of the chunk column, found no
block entity there, and fell through to the placeholder texture. So every chisel in a
section took the placeholder's colour. The probe now uses the block's own position, and
distant chisel work takes the materials it is made of. Chiselled terrain that came from
a server or from transient generation has no block entity to read. That now draws a
neutral grey instead of the placeholder colour. Ground already cached with the wrong
colour corrects itself when you visit it again.

**Fixed: reloading a singleplayer world crashed with "cache file not writable".** When
you left a world, the mod parked an open handle to the server-side cache in a connection
pool. The handle lived as long as the game process. On the next load of the same world,
the integrated server failed to open its own cache file. On platforms whose file sharing
blocks a writer while any handle is open, this failed every time. 0.1.0 had no
server-side cache, so this fault did not exist there. The mod now closes the handle,
and a check watches the process's handle table so that this stays true.

**Fixed: Vistas Beyond no longer switches this mod off.** Vistas Beyond was on the list
of LOD mods that this one defers to, a guess made from its name. It does not belong
there: it is a server-side worldgen mod that adjusts terrain generation and draws
nothing, so there is no conflict to avoid. The two together now give exactly what that
pairing promises: more dramatic terrain, visible from further away. Reported from the
field.

**Fixed: patches of distant terrain were solid black, and stayed black.** A server has
no texture atlas, so it stores no colour, and the client adds the colour on arrival. The
client also saves what it receives. So anything that stopped the colour step went to the
cache without colour and stayed there. That ground drew as pure black for as long as
that world existed.

What stopped it was a block code that failed to resolve. The mod kept that answer for
the rest of the session, and the lookup runs while a world still starts. So when one
common block lost that race, every section saved after it had no colour at all. The
measurement on a real world found 7 sections with no colour anywhere and 59 more in
patches, on ground as ordinary as soil, slate and tall grass.

The mod no longer keeps a failed lookup, and tries the code again instead. Sections that
were saved without colour get their colour from the texture atlas as they load, and the
mod writes them back. So a cache repairs itself as you play, and nothing is discarded. A
block that this game does not have now draws as plain grey, and the log names both the
count and the block codes. A black patch with no explanation cannot occur again.

**Fixed: joining a server before its cache existed switched the assist off for the whole
session.** The server reported the assist as "off" whenever its cache was empty at the
instant you joined. An empty cache is the ordinary state of a fresh server, and of any
server just before an admin runs `/vhgen`. The client took that answer as final and
ignored everything that the server sent afterwards. No amount of generation helped until
you relogged. The answer now says whether the server *will* serve, not whether it holds
anything at that second, and a server with nothing yet says so plainly.

**Fixed: a server cache that grew while you were online never reached you.** The server
sent its list of sections once, when you joined, and never again. A client only requests
sections that the server offered. So an admin who ran `/vhgen` while people played built
terrain that none of them had a way to request. `.vhwhy` reported `no-data` for ground
that the server held for hours, and a relog was the only cure. A sweep that finished
late did the same, and so did other players who explored. The server now offers what it
gained every few seconds, and `/vhserver` reports how many of those follow-up offers it
sent.

**Fixed: a section requested too early was lost for the rest of the session.** The
server answers every request, but it refused with the same empty packet both when it
will never have that section and when it simply did not write it yet. The client read
both answers as "never" and stopped asking. A server that sweeps or runs `/vhgen` is in
the "not yet" state all the time, so a player who joined in the middle of a run gave up
on sections whose data arrived seconds later. The two answers are now distinct, and the
client retries "not yet" a bounded number of times. An older client ignores the new
field and keeps the behaviour it had.

**Fixed: short freezes while exploring with a cold cache.** A capture that landed on a
section no longer in memory read and decompressed that section inline, on the game
tick. The worst measured case took 113 ms, which is more than two whole game ticks.
Capture now waits for the section to load in the background, and results apply in
order when it arrives.

**Faster.** Flat water broke into one rectangle per depth step of the seabed under it,
because the merge grouped surface quads by a depth they never draw. A flat sea now
collapses the way the mesher always intended: water quads over a sloping seabed went
from 602 to 35, with identical geometry on screen. Opening a world with a large cache
now reads only the keys it needs - 931 ms down to 13 ms on a 691 MB cache. The
singleplayer client now asks the server-side cache what it holds once a second, not
twice a frame, which cost up to 105 ms of main-thread time per second on a large
world. The renderer's per-frame walk drops a square root and a logarithm per node. The
sky colour is computed only for the horizon ring that uses it. And meshing a section
stops allocating 241 KB of scratch buffers - simple terrain now allocates less than
1 KB.

**Fixed: another LOD mod that is switched off no longer switches this one off too.**
0.2.0 went idle whenever Farseer, ChunkLOD, Vistas Beyond or TopoHorizon was loaded. On a server that
runs one of those, the game makes every client load it, and downloads it for you. So
"loaded" never meant "drawing". A player who switched Farseer off in its own dialog and
used this mod instead got no distant terrain from either mod.

This mod now reads Farseer's own switch, in `farseer-client.json`, and draws when
Farseer is off. There is nothing to configure: the setting is already on disk. For the
mods whose switch this mod cannot read, it still defers. `IgnoreOtherLodMods` in
`vintagehorizons.json` overrides that, and `.vhdefer on|off` sets it from chat. A change
applies at the next start, never in the middle of a session.

`.vhinfo` and the log line no longer tell you to remove the other mod. That is advice
that a player on such a server cannot obey.

**Fixed: an idle client made the game log a channel warning.** The deferral path
returned before it registered the network channel. The game then reported "Server sends
me channel name vintagehorizons, but no client side mod registered it" at every join.

**Fixed: a crashing client cleaned up almost nothing.** When the game crashed during its
own shutdown, our teardown ran off the main thread, where the engine refuses these
calls, and each refusal skipped every step behind it. That cost the storage writer's
shutdown, and then, once that was guarded, the release of every GPU mesh. Each step now
stands alone, and our own work runs before the engine calls that can refuse.

## [0.2.0] - 2026-08-03

**Chunk generation on request**, with `/vhgen start [radius] [x z]`. It builds the LOD
picture around a player, or around coordinates you give, for terrain nobody has visited.
It writes nothing to the savegame. Real worldgen runs transiently from the seed, through
the engine's `PeekChunkColumn`. A column that already exists loads normally instead, so
player builds stay correct.

The command needs the controlserver privilege, which every singleplayer host has. Config
ceilings and rate caps bound it. Generated terrain has no trees until a real visit
replaces it. Give both coordinates or neither: the command refuses one on its own, rather
than centring somewhere you did not ask for.

**The non-destructive promise is now measured, twice.** Every sweep and every generation
run re-probes sampled positions that did not exist before it. Each run then prints the
result, as "Verified 256/256 sampled absent positions still absent". So a worldgen mod
that breaks the promise is detected on the server where it happens, and not only in this
repo's test matrix. The check regimen also asserts, byte for byte, that an all-peek run
leaves the savegame's terrain tables identical.

The sample keeps clear of online players, because the engine generates terrain around a
player as ordinary play. A run centred on a player therefore still measures something,
instead of reporting "Verified 0/0".

**Fixed: a client can stop receiving terrain for the rest of a session.** A server
dropped queued section requests without answering them, in two places. The first was
when its cache was not open yet. The second was when a client asked for more than the
queue holds.

A client marks a key in flight when it asks, and forgets it only when a reply arrives. So
a dropped key was stranded. Sixteen of them filled the in-flight cap and blocked every
later request. The server now refuses out loud in both cases, and `/vhserver` counts the
refusals. This fits an intermittent stall seen in testing. It was never caught with
logging in place, so treat it as a defect fixed and not as a diagnosis confirmed.

**Fixed: a bad config file destroyed your settings.** A file that failed to parse was
overwritten with defaults, which deleted every hand-edited setting over one stray comma.
The file is now left untouched, the error names the problem, and defaults apply for that
session only.

**Also fixed.** The client now notices a server-side cache that appears mid-session, from
a sweep after a slow start or from a `/vhgen` run. Before, it looked once at join and
never again. The cache-format purge also reports how many sections it discards, instead
of deleting them in silence.

**Stays out of the way of other LOD mods.** With Farseer, ChunkLOD, Vistas Beyond or
TopoHorizon loaded, this mod now goes idle. Two LOD mods would fight for the camera far
plane and draw over each other. A server that runs one of those forces it onto every
client, while this mod stays optional, so this is the one that yields. `.vhinfo`
reports the idle state and names the mod it defers to.

**Optional server-side assist.** The mod is now Universal, with both
`requiredOnClient` and `requiredOnServer` false. Install it only on your client and it
works exactly as before, on any server, vanilla included.

Install it on the server too and it builds its own LOD cache from everyone's travels. It
then shares that cache with connecting clients on request. A fresh join, or a fresh area,
can therefore already be far. Before, it showed only what that one player had explored.

Server admins get `ModConfig/vintagehorizons-server.json` and a `/vhserver` status
command. The settings cover capture on and off, serving on and off, a serve radius per
player, and rate caps. Serving defaults on, at an 8192-block radius per player.

**Savegame sweeping**, on by default. A server now loads terrain the world generated in
past sessions, so the cache can be built from it at once. Before, the cache grew only
from terrain a player walked past again. Sweeping never generates new terrain. This
covers a dedicated server and singleplayer's own integrated server.

**Pre-generation**, separate and off by default. `PregenRadiusChunks` builds the cache
around spawn at startup, over terrain nobody has visited yet. A server can therefore offer
a horizon on the first join, instead of one that appears over weeks of play.

It now runs the same transient generation `/vhgen` uses. It costs worldgen time but **no
disk**, because the terrain is captured and thrown away. Earlier in this release it loaded
columns instead, which cost a few hundred MB at radius 64. It stays opt-in because it
still reveals map nobody has explored.

**Faster terrain fill-in.** Meshing runs on a thread pool. Before, one thread did capture
and meshing in lockstep, and exploring new terrain starved the mesher. Measured 2-3.5x
faster fill-in at the same load.

**Fixed:**
- LOD regions got permanently stuck coarse, with a hard, unmoving edge between detailed
  and blocky terrain. A wrong "does the server have this" check misfired on ancestor keys.
- LOD colour sometimes resolved to the wrong texture, on a block whose first texture has
  no baked colour. Confirmed on vanilla `fruitingbush-wild-blackberry`, and reported
  against a modded world.
- A false "discarding your cache" message appeared on every new install.
- Singleplayer ran two redundant copies of the whole pipeline in one process.
- Remote terrain now arrives nearest-to-you first, instead of in an arbitrary order.

**Internally**, a repeatable check suite (`scripts/check.sh`) now backs the correctness
claims. Before, each one rested on a hand-run sandbox session.

## [0.1.1] - 2026-07-25

0.1.0 shipped without the LICENSE in the zip. A review afterwards found three defects.
Ground-cover mats floated on mip-merged runs. Thin plants hid water, so shorelines
showed through. And an unbounded scheduler loop turned one frame into a six-figure scan.

## [0.1.0] - 2026-07-25

Initial release. Unlimited render distance, decoupled from the vanilla view-distance
slider. Real 3D terrain, not a heightmap: mountains, overhangs, cave mouths, forests, and
player builds all appear at distance. Translucent water over lake and sea floors. Live
seasonal colour and a derived snow line. Persistent per-world cache that keeps growing as
you play. Fully client-side, works on any server.
