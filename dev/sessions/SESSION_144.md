# Session 144 — Multi-Phase Performance Overhaul & Visual Polish (0.5.4-dev.2 through 0.5.4-dev.18, In Progress)

**Date:** `2026-11-30` – `2026-12-02`
**Branch/commit:** `main`, `0.5.4-dev.2` (`09eba08`) through `0.5.4-dev.18` (`189cc11`) *(following `0.5.4-dev.1` `8d1ceac`)*
**Mod version:** `0.5.4-dev.18` *(in-progress checkpoint; session continuing)*
**Assist protocol / blob / schema:** `1 / 5 / 6` *(backward-compatible with format 4 reads and 0.5.3 clients via `AssistHello.MaxBlobFormat` + background v5→v4 transcoding)*

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical. Other tracked docs (`STATUS.md`, `CHANGELOG.md`, `dev/GOTCHAS.md`, `dev/WIRE_HISTORY.md`, `dev/sessions/INDEX.md`, etc.) are intentionally left untouched until session close per owner instruction.

## Context and investigation

Following the `0.5.3` release (and `0.5.4-dev.1` `8d1ceac`, vertical-face Z-fighting fix on vanilla range entry), the owner launched a multi-phase performance overhaul coordinated with three AI agents (Antigravity + Claude Opus 5.5 + ChatGPT `gpt-6.2-sol`) via `ai-collab/collab.py`, requiring unanimous peer `[APPROVE]` before packaging/committing each checkpoint and verification on both Vintage Story `1.22.0` and `1.22.7`.

Work proceeded in three evidence-gated phases:
1. **Phase 1 — CPU, RAM/VRAM, GL-overhead, and storage concurrency (`0.5.4-dev.2` – `0.5.4-dev.7`):** Eliminate dead duplicate GPU geometry streams, pool packed cluster staging buffers for zero-copy GL uploads, strip redundant steady-frame GL readbacks/queries, skip no-op Farseer distance scans, unlock SQLite during section decompression, and remove dead cave-culling buffers.
2. **Bugfix + Phase 2 GPU (`0.5.4-dev.8` – `0.5.4-dev.10`):** Fix a live VTML chat-window freeze discovered during `.dlset` testing on the owner's RTX 3060 Ti rig, then apply data-driven GPU work grounded in the `0.5.4-dev.7` GPU frame captures (`6.616 ms` GPU avg at 1080p Quality preset: `vh:lod opaque` `3.08 ms` and `dl:ordered-weather` `1.49 ms`, while terrain shadow ON vs OFF delta was only `0.03 ms` and therefore skipped).
3. **Phase 3 Storage (`0.5.4-dev.11`):** Replace format-4 `DeflateStream` blobs with a self-contained Structure-of-Arrays (SoA) delta-coded format-5 blob compressed using Vintage Story's own bundled native `libzstd` (`Vintagestory.Common.Convert.ZstdNative`, zero extra DLLs / zero NuGet dependencies), while keeping format-4 read compatibility and adding `0.5.3` multiplayer server-assist backward compatibility.

## Work narrative

### 1. Phase 1 — Memory, GL, CPU, and Storage Concurrency (`0.5.4-dev.2` – `0.5.4-dev.7`)

1. **`0.5.4-dev.2` (`09eba08`) — Retire dead expanded opaque `MeshRef` and flat-packed duplicate stream:**
   - Removed unused expanded `MeshRef` and flat-packed opaque regional geometry copies when `ClusteredPacked` is active (~6.8× less GPU geometry VRAM per mesh; `live geometry` reported `63.11 MiB` / `clusters 54.27 MiB` with `0.00 MiB` in expanded/flat-packed arenas).
2. **`0.5.4-dev.3` (`b2d9086`) — Pool clustered packed quads, direct zero-copy GL upload, and transfer cluster metadata ownership:**
   - Replaced per-mesh throwaway `ClusteredPacked` quad arrays with pooled staging buffers, uploaded directly to GL regional arenas without intermediate copies, and transferred cluster metadata ownership cleanly.
3. **`0.5.4-dev.4` (`5f792ea`) — Remove redundant steady-frame GL queries and gate state-restore readbacks:**
   - Eliminated per-frame synchronous `GL.Get*` state-restore readbacks and redundant steady-frame GL queries outside verification/debug paths.
4. **`0.5.4-dev.5` (`576d426`) — Skip Farseer zero-apron distance scans and apron-only remeshes:**
   - Avoided scanning and remeshing silhouette tiles when the apron distance is zero or only the apron changed.
5. **`0.5.4-dev.6` (`23ffa9f`) — Release SQLite lock during section decompression:**
   - Moved `Deserialize` off `transactionLock` in `LodStore.LoadSection` and guarded corrupt-row deletion with `DeleteSectionIfMatching(level, sx, sz, rowid, bytes, generation)` so concurrent checkpoint writes and demand reads do not stall behind decompression or delete a freshly replaced row.
6. **`0.5.4-dev.7` (`0d56775`) — Remove dead cave-culling buffers and gate diagnostic `Account` sweep:**
   - Removed unused cave-culling buffers and gated the diagnostic memory-accounting sweep.
7. **Live RTX 3060 Ti A/B Verification (`0.5.3` vs `0.5.4-dev.7`, `1.22.7`, 1080p Quality preset, `TEST Logs/2026-12-01_00_*`):**
   - Stationary steady-state 1% low improved from `57–61 FPS` (`0.5.3`, `16.5–17.6 ms` p99 avg) to `70 FPS` on `dev.7` (`14.2 ms`), and on `dev.11` reached `119–134 FPS` (`7.5–8.4 ms`, `0.1%` low `109 FPS`, worst `9.4 ms`, 0 frames >2× median).
   - Flying 1,640–1,888 blocks improved from `145 FPS` avg / `48 FPS` 1% low (`0.5.3`) to `162–166 FPS` avg / `53–54 FPS` 1% low (`dev.7`).
   - Upload stalls dropped ~10×–26×; `dev.7` GPU capture (`frames-20261201-065842-1468342Z.json`) established the Phase 2 GPU baseline: `ScreenManager.Render` `6.616 ms`, `vh:lod opaque` `3.081 ms` (`pass1 color cutout` `1.232 ms`, `pass1 prepass cutout` `0.605 ms`, `pass1 color outer` `0.431 ms`), `dl:ordered-weather` `1.494 ms` (`dl:weather half trace` `1.206 ms`), `vh:silhouettefog` `0.490 ms`, `vh:lod anti-aliasing` `0.201 ms`.

### 2. VTML Chat-Freeze Fix (`0.5.4-dev.8`, `94f1ca9`)

- **Trigger:** While running the `dev.7` test protocol on the 3060 Ti, the owner reported that running `.dlset` permanently broke chat redraws for the session.
- **Root cause:** Vintage Story parses chat output and `/help` text as VTML wrapped in `<font>...</font>`. Raw angle-bracket placeholders (`<name>`, `<value>`) and unescaped `>` arrows (`Settings > Landscapes`, `Developer > Clouds`, and two VTML `GuiElementHoverText` tooltips) malformed the VTML stream and wedged subsequent chat updates.
- **Fix:**
  - Replaced all raw `<...>` placeholders with `[...]` across `VintageHorizonsModSystem.cs`, `.SetCommand.cs`, `.Silhouettes.cs`, and `Net/LodServerCaptureSystem.cs`.
  - Shortened bare `.dlset` chat reply to 1 line while writing the full settings table to `client-main.log`.
  - Added `EscapeChatVtml` (`&` → `&amp;`, `<` → `&lt;`, `>` → `&gt;`) and applied it to echoed user input and refusal strings in `.dlset`, `.dlconfig`, and `.dltint`.
  - Escaped bare `>` → `&gt;` in `Settings &gt; Landscapes`, `Developer &gt; Clouds`, and both VTML hover tooltips in `VintageHorizonsConfigDialog.cs`.
  - Added a full-source regression check in `StaticAssetChecks.cs` that assembles constant string concatenations (including parenthesized groups) across `VintageHorizons/src` and validates them through Vintage Story's real `VtmlParser.Tokenize("<font>" + s + "</font>")`.
- **Verification:** `29,157` assertions / 0 failures on `1.22.0` & `1.22.7`; 0 Release warnings; unanimous `[APPROVE]` (`ai-collab/review-dev8-vtml.md`); **live-verified by owner** in `2026-12-01_12_29_22` (`.dlset` logged all 64 settings cleanly and chat continued updating normally).

### 3. Phase 2A-1 — Pre-Passed Early-Z Cutout & Outer-L0 Shaders (`0.5.4-dev.9`, `5a2baba`)

- Added 4 pure-ASCII GLSL files: `lodterrainpackedearlyz.{vsh,fsh}` and `lodterrainpackedouterearlyz.{vsh,fsh}` (`#version 330 core`, `#extension GL_ARB_shader_image_load_store: require`, `layout(early_fragment_tests) in;`, keeping all `discard;` checks intact for exact-Z coincidences).
- Strictly gated in `LodTerrainRenderer.IssuePackedPrepassAndColor` on `PrepassColorEarlyZ && anyPrepass` with `DepthMask(false)` + `GL_EQUAL` and debug paint modes off (never used on Pass 2 rescue or `DepthMask(true)`).
- Added per-program `frameCounter` uniform stamps (`packedUniformsFrame`, `packedEarlyZUniformsFrame`, `packedOuterUniformsFrame`, `packedOuterEarlyZUniformsFrame`, reset on reload) so Pass 2 rescue on `packedProg`/`packedOuterProg` never skips `ApplyFrameUniforms` when Pass 1 used its early-Z variant.
- Added `.dlprepass earlyz [on|off]` A/B command, `.dlinfo` line, `TerrainSamplerChecks`, and `FarCloudShadowChecks`.
- **Verification:** `29,389` assertions / 0 failures on `1.22.0` & `1.22.7`; 0 Release warnings; unanimous first-round `[APPROVE]` (`ai-collab/review-dev9-earlyz.md`).
- **Live RTX 3060 Ti A/B result (`frames-20261201-183507` vs `183535`):** `ScreenManager.Render` `6.6889 ms` vs `6.6900 ms` (`+0.0011 ms`, `0.0%`), `pass1 color cutout` `1.2723 ms` vs `1.2729 ms`, `pass1 color outer` `0.4736 ms` vs `0.4731 ms`. Confirms NVIDIA RTX 3060 Ti (driver 621.01) already early-rejects pre-passed `DepthMask(false)` + `GL_EQUAL` fragments automatically; the `1.27 ms` cutout color cost is pure visible-pixel shading cost, not overdraw.

### 4. Phase 2B — Lossless Ordered-Weather Empty-Space Skipping & Telemetry (`0.5.4-dev.10`, `c53337b`)

- Added `marchFallGroups(...)` in `lodprecipitationbody.fsh` (under `#if USEOIT > 0 && VH_WEATHER_GROUPS > 0 && VH_CLOUDS_ONLY == 0`) to walk the coarse 8×8 `weatherGroups` mask in both the below-cloud `!crossesCloud` fast path and pre-cloud `fallFrom < cloudFrom` span.
- **Key lossless invariants (caught and verified during peer review with OpenGL OIT rendering):**
  - Each wet group's `[p0, p1]` is snapped outward onto the original quadratic step lattice `T(k) = 18*k + 0.65*k^2` (clamped to `[origFrom, to]`) before merging contiguous/overlapping runs so straddling steps keep identical midpoints and `dt` with zero double-sampling.
  - When `deferEnd` is true (`preEnd < fallTo`) and the pre-cloud tail is dry (`outPendingFrom < 0`), any lattice step straddling `cloudFrom` still carries `[tEdge, to]` into `outPendingFrom/outPendingTo` so a wet cloud tile immediately after `cloudFrom` keeps its exact original midpoint and `dt`.
  - Deferred `rainTable`/`GroundWalk` setup until after the `weatherBounds` check.
- Added ordered-weather wet-tile/group-skip telemetry (`FormatOrderedWeatherTelemetry`, `DescribeOrderedWeather`, `.dlclouds` `RainShaftsStatus`, and periodic debug report), clearing `orderedWeatherActive` and updating `orderedWeatherStatus` on every early exit, shader reload, and unregister.
- Added 3 OpenGL OIT regression scenes (`sparse-below-cloud`, `sparse-pre-cloud`, `sparse-dry-to-wet-handoff`) to `scripts/rain-curtain-check.py`.
- **Verification:** `29,398` assertions / 0 failures on `1.22.0` & `1.22.7`; 0 Release warnings; all 6 GLSL shader variants + all 9 `ordered_oit_checks` passed on both `1.22.0` and `1.22.7` with **`[0.0, 0.0, 0.0, 0.0, 0.0, 0.0]` max delta across all 6 transparency attachments**; unanimous `[APPROVE]` (`ai-collab/review-dev10-weather.md`).
- **Live RTX 3060 Ti telemetry finding (`2026-12-01_12_29_22`):** `client-debug.log:279` reported `ordered weather: half-res clouds+precip (11596/41616 tiles wet = 27.9%, group-skip off)`. Because `ShouldUseWeatherGroupSkipping` (`LodTerrainRenderer.WeatherBounds.cs:25-26`) currently disables group skipping above **25% wet**, group skipping never activated even with **72.1% dry sky**, leaving `dl:weather half trace` at `1.22 ms`. This immediately points to testing a higher group-skip threshold / `.dlclouds groupskip [auto|on|off]` toggle next.

### 5. Phase 3 — Native `libzstd` + Self-Contained SoA Delta Format v5 Storage & 0.5.3 Transcoding (`0.5.4-dev.11`, `5780e22`)

- **Key discovery (Claude Opus 5.5 during Phase 3 design review `ai-collab/plan-phase3-storage.md`):** Vintage Story already ships native `Lib/libzstd.dll` (v1.5.7) and exposes public `Vintagestory.Common.Convert.ZstdNative` in `VintagestoryLib.dll` (already referenced with `Private=false`) with identical signatures on both `1.22.0` and `1.22.7`. Result: **zero new NuGet packages and zero extra DLLs in the mod zip**.
- **Native codec (`VintageHorizons/src/Storage/LodZstdCodec.cs`):**
  - Lazy startup self-test probe wrapped in an outer `try/catch` lambda with `[MethodImpl(MethodImplOptions.NoInlining)]` native helpers so even JIT-time `TypeLoadException`/`MissingMethodException` caches `false` instead of throwing.
  - Native `ZstdCCtx*` and `ZstdDCtx*` contexts pooled in static `ConcurrentBag`s bounded by fixed-capacity `SemaphoreSlim(Clamp(ProcessorCount, 4, 16))` gates (no per-thread leaks across world reloads; null returns from `ZSTD_create*Ctx` release the gate and throw `OutOfMemoryException`).
  - Pure managed RFC 8878 §3.1.1 `IsSingleZstdFrame` validator rejecting skippable frames, multi-frame concatenations, appended empty frames, trailing garbage bytes, and reserved bits/block types before calling `ZSTD_decompressDCtx`.
  - Three separate per-thread scratch slots (`encode`, `compress`, `decode`) capped at `256 KiB` retention (outliers use one-shot arrays so large sections never pin multi-MiB buffers).
- **Format v5 layout (`VintageHorizons/src/Storage/LodStore.cs`):**
  - Header: `[5 (1B)][uint32 LE uncompressedLength (4B)][single Zstd level-3 frame]`.
  - SoA payload: palette (7-bit varint UTF-8 len + UTF-8 + int32 color + byte flags), 4096 column run counts (`0..254` in 1 byte or `255 + uint16 LE`), width-adaptive `paletteIds` (`1 B` if `paletteCount <= 256`, else `2 B`), `uint32 LE topDeltaBytes`, `topDelta` and `thickness` canonical 3-byte zigzag varint streams (delta from previous non-empty column's first `yTop` or previous run's `yBottom`), 3×512 B bitmasks (`captured`, `snowObserved`, `snowCovered`), palette variants, and sparse block light.
  - Exact writer/reader parity: falls back to format 4 when `VINTAGEHORIZONS_BLOB_FORMAT=4`, `!Available`, out-of-range run `paletteId`, or `ExceedsDecompressionRatio` (`frameLen * 2048 + 512 KiB`). Strict `StrictUtf8` decoding, `MaxToleratedTrailingBytes = 4096`, pre-allocation checks before `new ulong[runTotal]`, and `DecoderFallbackException`-only catch so OOM propagates rather than triggering corruption deletion.
  - Codec-unavailable & OOM safety: `LoadSection` skips format-5 rows without deleting them when `!LodZstdCodec.Available` or on `OutOfMemoryException`.
  - `SaveBatch` validates shared reader limits per section and returns `string?[]` per-row outcomes; `LodStorageThread.WriteBatch` only acknowledges `Succeeded = true` for committed rows so skipped snapshots keep their dirty revision.
- **Multiplayer `0.5.3` backward compatibility:**
  - Added `[ProtoMember(7)] public int MaxBlobFormat;` to `AssistHello` (`LodAssistProtocol.cs`); `LodAssistClient` sends `LodStore.SupportedMaxBlobFormat` (`5` if `Available`, else `4`); `LodAssistServerSystem` tracks `maxBlobFormatByPlayer` (normalizing `0 → 4`, cleared on disconnect).
  - `LodAssistBlobReader` transcodes v5 → v4 via `LodStore.TranscodeV5ToV4` on its background thread **after** closing `SqliteDataReader` and **before** `resultBytes` accounting. Confirmed corruption sets `TerminalRefusal = true` (forcing `Retryable = false`), while codec unavailability and runtime exceptions set `ReadFailed = true` (`Retryable = true`).
- **Verification:**
  - `32,652` fast-check assertions, 0 failures on both `1.22.0` and `1.22.7` (with `.dll` added to `GameAssemblies.cs` native resolver); `0 Warning(s), 0 Error(s)` Release on `1.22.7`; unanimous `[APPROVE]` after 5 thorough review rounds (`ai-collab/review-dev11-storage-v5.md`).
  - **Offline benchmark on 1,000 real L0–L6 sections** (`71c0c6af-b071-45a2-b44c-28c961edf2c4.db`, read-only): **1,000 / 1,000** bit-exact lossless; size **`69.45 MiB → 37.85 MiB` (45.5% smaller, 1.84×)**; encode **`3,772 µs → 640 µs` (5.90× faster, `278.7 → 58.2 KiB` alloc/section)**; decode **`2,486 µs → 528 µs` (4.71× faster)**; background v5→v4 transcode **`3.95 ms/section`**.
  - **Live RTX 3060 Ti test (`2026-12-01_12_29_22`):** Opened 1,157 format-4 rows cleanly, saved 59 new/updated format-5 rows during 3,223-block flight with 0 errors, merged 36 sections (`0 unreadable`), and owner confirmed terrain rendered normally after exiting and rejoining.

### 6. Phase 4 — Ordered-Weather Group-Skip, Flying Hitch Elimination, Shadow/Cloud Fixes & Rain Lattice (`0.5.4-dev.12` – `0.5.4-dev.18`)

1. **`0.5.4-dev.12` (`1e03a96`) — Ordered-weather `groupskip` A/B control, wet-group telemetry & cloud-walk parity:**
   - Added `.dlclouds groupskip [auto|on|off]` live A/B toggle, wet-group telemetry, and exact `cloud_walk_group_jump` OpenGL parity checks across continuous/dropping cloud bases, pitched rays, and diagonal corners.
2. **`0.5.4-dev.13` (`3aecc08`) — Incremental ring-slot readiness resync, shadow stagger, zero-LOH block table & `vh:prepare` sub-phase attribution:**
   - Replaced full readiness-mask rebuilds with incremental ring-slot resync, staggered 3D and horizon shadow-map rebuilds by 1 frame during flight (`ShouldDeferHorizonShadowRefresh`), eliminated LOH allocations in block-table staging, and split `vh:prepare` into sub-phase hitch spans.
3. **`0.5.4-dev.14` (`eb9a33a`) — Fix `dev.104` mid-range fine shadow regression & trim lossless fragment work:**
   - Restored mid-range fine shadows regressed in `0.5.3-dev.104` and trimmed lossless fragment ALU work.
4. **`0.5.4-dev.15` (`022aaaa`) — Dual-channel RG16 Horizon Shadow Map & calibrated `groupskip auto`:**
   - Upgraded `lodhorizonshadow.fsh` to dual-channel `RG16` (`R = far ceiling t >= 48` for inside the 3D shadow box, `G = full ceiling` blended in across `400..480 m` and used past `480 m`) and calibrated `groupskip auto` wet-group cutoff.
5. **`0.5.4-dev.16` (`c80141a`) — Bucketed seam-fog texture pool, lazy prepare & Farseer hitch attribution:**
   - Added `SilhouetteFogTexturePool` (bucketed texture reuse with 4-frame reuse age), lazy `vh:prepare` work, and Farseer mask hitch attribution (`vh:prepare:farseer:mask`).
6. **`0.5.4-dev.17` (`d18d578`) — Cloud/terrain shadow blend, tapered 2D-cylinder `vhSkipZ`, `t = 8.0` horizon crest & flat `byte[]` seam mask:**
   - Unified cloud/terrain shadow blending across cached LOD, patched vanilla world shaders, and seam fog; tapered near-vanilla `vhSkipZ` on a 2D cylinder; moved `lodhorizonshadow.fsh` sweep start from `t = 16.0` to `t = 8.0`; flattened `LodSilhouetteSeamMask` to `byte[]` (live RX 9070 XT logs confirmed `vh:prepare:farseer:mask` dropped to **0 frames** in slowest 1% / worst across 16 minutes; 0 mod phase hitches `>=25/50/100ms`).
   - Live RX 9070 XT `.dlframe 10 gpu` baseline (`frames-20261202-033648` / `033719`): median frame `3.28 / 3.08 ms`, `ScreenManager.Render` `2.952 / 2.719 ms`, `dl:ordered-weather` `0.583 / 0.610 ms`, `dl:weather half trace` `0.455 / 0.495 ms`.
   - Owner live test on RX 9070 XT reported two visual issues: (a) faint concentric circles in heavy rain regions (`2026-12-01_21-28-03.png`), and (b) upper mountain slope still unshadowed until flying closer (`2026-12-01_21-38-11.png`, `Vintage Story_replay_2026.12.01-21.39.mp4`). Also confirmed >300 ms spikes in `.dlhitch` were all in `end` (`SwapBuffers`) / `finfr` (`FinalizeFrame`) during screenshots/ReLive saves (0 mod hitches).
7. **`0.5.4-dev.18` (`189cc11`) — 3D LOD shadow map quadtree selector, rain lattice refinement & seam-fog pool budget:**
   - **3D LOD shadow map (`LodShadowMap.cs`, `LodTerrainRenderer.LodShadowMap.cs`, `LodGpuSectionRecords.cs`):** Replaced the 5-pass `PopulateLodShadowBuilder` (which dropped 1–3 outer `L0` siblings whenever 1 inner `L0` drew under a straddling `L1`) with a zero-allocation, stack-staged top-down `L2 → L1 → L0` quadtree selector (`SelectSections<TSink>` + side-effect-free `CanAdd` / 16-bit `CanAddClusterMask` + `unresolvedSubCells` propagation) guaranteeing exact 1× coverage with zero holes and zero coarse-over-fine overlap; surfaced non-zero `LodShadowMapLastFallbacks` in `.dlclouds`.
   - **Concentric rain rings (`lodprecipitationbody.fsh`, `FarRainChecks.cs`, `scripts/rain-curtain-check.py`):** Refined deterministic distance lattice from `18.0*k + 0.65*k^2` (`s < 84`) to `10.0*k + 0.25*k^2` (`s < 144`) via shared `fallLatticeT` / `fallLatticeIndex` helpers (zero screen-keyed dither, G348 / Decision 85 compliant; GPU probe rejected step-aware mip bias because it worsened radial ripple `0.0157 → 0.0235` and crushed streak RMS to `40.8%`). Added `storm_front_radial_p2p` (`old 0.01565 → new 0.00362`, 4.3× reduction) and unbroken `long_wet_span_tail` (`s < 84` mutation) OpenGL GPU regressions.
   - **Seam-fog texture pool (`LodTerrainRenderer.SilhouetteFog.cs`):** Raised `MaxSpares` from `2` to `4` with `SpareByteBudget(liveBytes) = Clamp(liveBytes * 2, 18 MiB, 64 MiB)` and direct deletion of oversized retirees without evicting smaller spares.
   - **Verification:** `33,045` assertions / 0 failures on both `1.22.0` and `1.22.7`; 0 Release warnings; all OpenGL GPU checks passed (`vanilla-shadow-check.py`, `seam-fog-cloud-check.py`, `lightning-bolt-cloud-check.py`, `rain-curtain-check.py --volume`); unanimous `[APPROVE]` (`ai-collab/phase4-dev18-review.md`, 5 rounds).
   - **Live RX 9070 XT test (`2026-12-02` `00:30`–`00:38`, `viewDistance: 96`, `shadowMapQuality: 1`):**
     - **Rain rings: SOLVED** — owner: *"The circles are gone from the rain areas. It looks good."*
     - **Live `.dlframe 10 gpu` (`frames-20261202-063427` & `063453`, 3,065 & 3,287 frames) vs `dev.17`:**
       - Overall frame median: **`3.27 ms`** (`p95 3.67`, `p99 4.19`, `max 12.76`) and **`3.03 ms`** (`p95 3.41`, `p99 3.69`, `max 7.01`) vs `dev.17`'s `3.28 / 3.08 ms`.
       - `ScreenManager.Render` GPU median: **`2.866 ms`** and **`2.658 ms`** vs `dev.17`'s `2.952 / 2.719 ms`.
       - `dl:ordered-weather` GPU median: **`0.681 ms`** and **`0.739 ms`** vs `dev.17`'s `0.583 / 0.610 ms`.
       - `dl:weather half trace` GPU median: **`0.563 ms`** (`p95 0.614`) and **`0.610 ms`** (`p95 0.668`) vs `dev.17`'s `0.455 / 0.495 ms` (**`+0.108` to `+0.115 ms`**, `1.23–1.24×`, well under the `0.70 ms` budget).
     - **Mountain shadow: STILL OPEN** (`Vintage Story_replay_2026.12.02-00.33.mp4`). Post-test analysis ruled out `vhSkipZ` (dev.17) and `SelectSections` straddling holes (dev.18) as the cause of this specific artifact and isolated the remaining strong suspect at the **`400..480 m` 3D-to-horizon shadow handoff**:
       - `lodhorizonshadow.fsh` sweeps from `t = 8.0` with `climb = vhSunRise * (t + 4.0)` and `lodsurfacefinish.fsh` ramps `(vhHorizonRg.y - (yLevel + 1.0)) / 4.0`.
       - On a convex mountain dome under a `35°–50°` sun (`vhSunRise ≈ 0.70–1.19`), offline simulation confirmed the upper 20–40 vertical blocks below the summit drop from **`3D_shadow = 1.00`** (inside `< 400 m`) to **`vhHorizonFullShadow = 0.00`** (past `> 480 m`) while the steeper lower slope remains `1.00`. Furthermore, away-facing vertical walls (`dot(normal, vhSun) < 0`) and 1-block staircase treads within `t < 8` blocks of a riser are 100% shadowed in the 3D map (`shade 0.95 → 0.50` on snow tops, `0.45 → 0.36` on walls) but unshadowed once `vhHorizonFullShadow` falls below `yLevel + 1.0`.
       - **Important caveat before implementing another fix:** Full-res frames of `00.33.mp4` were not extractable (no `ffmpeg`/`cv2`), and exact camera-to-mountain distance / `.dlclouds` readout at the transition point have not yet been logged; verify first that the transition in-game actually occurs across `400..480 m` (or with a quick diagnostic toggle) before committing a third blind fix.

---

## Delivered

- **`0.5.4-dev.2` (`09eba08`) – `0.5.4-dev.7` (`0d56775`):** Phase 1 CPU/VRAM/GL/storage/cave-cull optimizations; packaged and installed to both Mods folders; live-verified on RTX 3060 Ti.
- **`0.5.4-dev.8` (`94f1ca9`):** VTML angle-bracket chat-freeze fix + `VtmlParser` regression checks (`dist/dodenslandscapes_0.5.4-dev.8.zip`, SHA-256 `3DB0DA80D1D55CB511A88100487E78042404D965862C3AF18F915F73C4BB608F`). Live-verified on RTX 3060 Ti.
- **`0.5.4-dev.9` (`5a2baba`):** Early-Z pre-passed cutout & outer-L0 color shaders + `.dlprepass earlyz [on|off]` A/B toggle (`dist/dodenslandscapes_0.5.4-dev.9.zip`, SHA-256 `A9135377FF3155E2F74B2A484E5D3EB30F0AA4A3C14CDD1B5D9B5BAC1FE8026C`). Live A/B-measured on RTX 3060 Ti (`0.0%` delta on NVIDIA 621.01).
- **`0.5.4-dev.10` (`c53337b`):** Lossless ordered-weather `weatherGroups` skipping + wet-tile/group-skip telemetry + 3 OpenGL OIT regression fixtures (`dist/dodenslandscapes_0.5.4-dev.10.zip`, SHA-256 `28714554D270A33068DD451DC1189986403A044CEAA89EC98966EE01BA451A68`).
- **`0.5.4-dev.11` (`5780e22`):** Native `libzstd` + SoA delta format v5 storage + `0.5.3` multiplayer server-assist transcoding + bounded scratch/context pools (`dist/dodenslandscapes_0.5.4-dev.11.zip`, 93 files, `DodensLandscapes.dll` only, 0 PDBs, SHA-256 `B37E2FAA894E4A030613D09652F05DDFBD8CB77A2EF3A1DD8AC64DD5D33BD9B4`). Offline-benchmarked on 1,000 real sections and live-verified on singleplayer save/rejoin on RTX 3060 Ti.
- **`0.5.4-dev.12` (`1e03a96`):** Ordered-weather `groupskip` A/B control, wet-group telemetry, and cloud-walk group-jump parity (`dist/dodenslandscapes_0.5.4-dev.12.zip`, SHA-256 `A0CB206BCF96F301C3183FFC932FEFECCE39A65706B9AEBDAAC377E763BFCABB`).
- **`0.5.4-dev.13` (`3aecc08`):** Incremental ring-slot readiness resync, 1-frame shadow stagger, zero-LOH block table, and `vh:prepare` sub-phase attribution (`dist/dodenslandscapes_0.5.4-dev.13.zip`, SHA-256 `6B1D6C622C220A93A5CF3DCB68F2FA16DF863990B82C37E64D60909A36E8B25B`).
- **`0.5.4-dev.14` (`eb9a33a`):** Fix `dev.104` mid-range fine shadow regression and trim lossless fragment work (`dist/dodenslandscapes_0.5.4-dev.14.zip`, SHA-256 `2D7C098858998E2CB48D0D0B764D6C64F753BB9E7E8C466BD747D45E4C6C03AE`).
- **`0.5.4-dev.15` (`022aaaa`):** Dual-channel RG16 horizon shadow map and calibrated `groupskip auto` (`dist/dodenslandscapes_0.5.4-dev.15.zip`, SHA-256 `DF120D4D0561AAE03D521B45A1FDE13AF1D9CAA1CE52D8E2F559F69F8E7814F5`).
- **`0.5.4-dev.16` (`c80141a`):** Bucketed seam-fog texture pool, lazy prepare, and Farseer hitch attribution (`dist/dodenslandscapes_0.5.4-dev.16.zip`, SHA-256 `F279A4C91BECB17B316CD7E68D803E2B8F2FE668C5E89AD59A525271E573C996`).
- **`0.5.4-dev.17` (`d18d578`):** Cloud/terrain shadow blend, tapered 2D-cylinder `vhSkipZ`, `t = 8.0` horizon crest, and flat `byte[]` seam mask (`dist/dodenslandscapes_0.5.4-dev.17.zip`, SHA-256 `7432F93A26F11E6046E806F749C4F28BAF40C1942559FAB006F3885136B14DBA`). Live-verified on RX 9070 XT (`vh:prepare:farseer:mask` 0 slow frames).
- **`0.5.4-dev.18` (`189cc11`):** Zero-alloc staged 3D LOD shadow map quadtree selector (`SelectSections<TSink>` + `CanAddClusterMask`), deterministic `10*k + 0.25*k^2` rain lattice (`s < 144`), and budgeted 4-spare seam-fog texture pool (`dist/dodenslandscapes_0.5.4-dev.18.zip`, 93 entries, `DodensLandscapes.dll` only, 0 PDBs, SHA-256 `F110D1CEB939D7C7310A3803C97DF7B2D2BCFBCF8EAB4968C0411C4BCBA0C823`). Live-verified on RX 9070 XT (rain rings eliminated; `dl:weather half trace` `0.563 / 0.610 ms`, `+0.11 ms`, frame medians `3.27 / 3.03 ms`; mountain shadow still open).
- **Session log:** `dev/sessions/SESSION_144.md`.

## Decisions

- **Skip terrain-shadow GPU optimization:** Live RTX 3060 Ti `dev.7` captures showed terrain shadows ON vs OFF differed by only `0.03 ms`, so terrain shadows were left untouched.
- **Reuse Vintage Story's bundled `libzstd` via `Vintagestory.Common.Convert.ZstdNative`:** Avoids redistributing native libraries or managed NuGet packages while delivering native C speed (~5.9× faster encode, ~4.7× faster decode, 45.5% smaller blobs) across Windows/Linux/macOS on both `1.22.0` and `1.22.7`.
- **Keep `SchemaVersion = "6"` and preserve mixed v4+v5 caches:** Avoids wiping existing player caches; new/updated sections upgrade lazily to format 5 while old format-4 sections remain readable. Server assist negotiates `AssistHello.MaxBlobFormat` (tag 7) and transcodes v5 → v4 on the background reader thread for `0.5.3` clients.
- **Defer Phase 2A-2/2A-3 shader simplifications until live 3060 Ti measurements arrive:** Confirmed via `dev.9` A/B that NVIDIA already performs early-Z on pre-passed cutout/outer passes, so any future terrain GPU win must target visible-pixel fragment ALU/texture cost rather than overdraw.

- **Keep deterministic rain lattice (`10*k + 0.25*k^2`, `s < 144`) over screen-space dither or step-aware mip bias (`dev.18`):** Respects G348 / Decision 85 (no screen-fixed grain) and real RX 9070 XT GPU probing proved step-aware mip bias worsened radial ripple (`0.0157 → 0.0235`) and crushed vertical streak sharpness to `40.8%` inside storms. Live RX 9070 XT confirmed rings are gone at only `+0.11 ms` (`0.563 / 0.610 ms`).
- **Stage 3D LOD shadow map per-L2 subtrees using 16-bit cluster occupancy masks (`dev.18`):** Prevents both straddling-`L0` holes and coarse-over-fine double-cover (including sparse/empty/single-cluster `L2` quarters and box-edge clipped `L1`s) with zero heap allocations.

## Traps

- **Mountain upper-slope shadow loss at `400..480 m` was NOT `vhSkipZ` (`dev.17`) or `SelectSections` straddling holes (`dev.18`):** Both were real bugs worth fixing, but the owner's mountain shadow artifact persisted in `Vintage Story_replay_2026.12.02-00.33.mp4`. Next investigation must verify the exact in-game distance/shader branch at the transition (strongest current suspect: `lodhorizonshadow.fsh` `t >= 8.0` + `vhSunRise * (t + 4.0)` + `(ceil - (yLevel + 1.0)) / 4.0` leaving upper convex slopes and away-facing vertical walls unshadowed once `vhHorizonBoxFade` hands off from the 3D shadow map across `400..480 m`).
- **PowerShell double-quoted here-strings eat backticks (`` `0 `` → NUL):** When appending markdown to `ai-collab/` transcripts via PowerShell, always use single-quoted `@'...'@` here-strings so backticks are never interpreted as escape sequences.
- **VTML angle brackets freeze chat redraws:** Raw `<placeholder>` or bare `>` anywhere in chat replies, `/help` descriptions, or VTML hover tooltips can wedge Vintage Story's chat widget for the rest of the session. Always use `[...]` for placeholders, escape literal `&`, `<`, `>` via `EscapeChatVtml` / `&gt;`, and let `StaticAssetChecks` validate strings through `VtmlParser.Tokenize`.
- **Ordered-weather `weatherGroups` skipping must snap to the quadratic step lattice:** Cutting a march at raw wet/dry group boundaries or at `cloudFrom` alters step midpoints and `dt` (shifting OIT alpha); outward snapping to `T(k) = 18*k + 0.65*k^2` and carrying any straddling `[tEdge, to]` step across `cloudFrom` keeps `[0.0]` delta across all 6 OIT attachments.
- **`ShouldUseWeatherGroupSkipping` 25% cutoff hides dry-sky skipping:** At `27.9%` wet (`72.1%` dry) in the live `dev.11` session, `ShouldUseWeatherGroupSkipping` stayed off because of `PrecipitatingTiles * 4 <= Width * Width`.
- **`ZstdNative` context ownership & JIT safety:** `ZstdNative` exposes no `ZSTD_free*` import, so `[ThreadStatic]` contexts leak on thread restarts — pool them in a semaphore-bounded `ConcurrentBag`. Also wrap the startup probe in an outer `try/catch` lambda with `[MethodImpl(MethodImplOptions.NoInlining)]` native methods so `Lazy<bool>` never caches a JIT `TypeLoadException`/`MissingMethodException`.
- **Do not mistake codec unavailability or OOM for row corruption:** `LoadSection` deletes rows when `Deserialize` returns `null`, and `LodAssistBlobReader` issues `TerminalRefusal` on corrupt v5 rows. Keep codec unavailability, managed/native OOM (`ZSTD_create*Ctx == null`), and confirmed format corruption as distinct outcomes so valid cached terrain is never deleted.
- **Writer must enforce every limit the reader enforces:** A hyper-repetitive synthetic section (e.g. 4096×128 identical columns) can compress past a Zstd decompression-ratio ceiling; checking the exact same `ExceedsDecompressionRatio` helper on write and falling back to v4 prevents a save-delete-recapture loop.
- **`GameAssemblies.cs` native resolver on Windows:** Probing only `.so` misses `Lib/libzstd.dll` in `VintageHorizons.Checks` on Windows; keep `name + ".dll"` and `"lib" + name + ".dll"` in the candidate list.
- **`StaticAssetChecks` expects literal `store.SaveBatch(batch)` in `LodStorageThread.cs`:** Returning `string?[]` directly from `SaveBatch` preserves the exact call site while giving the storage worker per-row commit outcomes.

## Flagged and unverified

### Judgement calls awaiting human review
- **Open bug — mountain upper-slope shadow disappearance when pulling back (`0.5.4-dev.16`–`dev.18`, `Vintage Story_replay_2026.12.02-00.33.mp4`):** Owner confirmed still unresolved in `dev.18`. Next step: confirm exact camera-to-mountain distance / active shadow branch at the pop point, then fix the `400..480 m` 3D-to-horizon handoff (horizon sweep `+4.0` bias / `t = 0..7` summit-cell self-shadowing / away-facing cliff shading, or any other confirmed branch) with a targeted GPU regression.
- **Rollback to `0.5.3` on a DB containing v5 rows:** Rolling back to `0.5.3` on a world cache that already contains format-5 rows causes `0.5.3` to delete and recapture any visited format-5 row (logging a warning). Keep backups before downgrading, or set `VINTAGEHORIZONS_BLOB_FORMAT=4` when testing if clean rollback to `0.5.3` is needed.

### Claims lacking full live evidence yet
- **Early-Z on non-NVIDIA GPUs (`dev.9`):** Measured `0.0%` delta on RTX 3060 Ti (driver 621.01); unmeasured on AMD/Intel drivers.
- **Multiplayer `0.5.3` server-assist transcode load (`dev.11`):** Unit-tested and offline-benchmarked at `3.95 ms/section` on the background reader thread, but not yet load-tested with multiple live `0.5.3` clients connected simultaneously.
- **RTX 3060 Ti live storm timing for `dev.18` rain lattice:** Live RX 9070 XT verified `dl:weather half trace` at `0.563 / 0.610 ms` (`+0.11 ms`); RTX 3060 Ti live storm capture not yet taken on `dev.18`.
- **Documentation finalization:** `STATUS.md`, `CHANGELOG.md`, `dev/GOTCHAS.md`, `dev/WIRE_HISTORY.md` (format 5 + `AssistHello` field 7), `dev/TODO.md`, `dev/history/DONE.md`, `dev/sessions/INDEX.md`, and `dev/DocCheck.ps1` are deferred until session close per owner request.
