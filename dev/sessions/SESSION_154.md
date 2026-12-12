# Session 154 — Steady low-sun tree shadows, organic falling rain tufts, darkened rain clouds, and sunlit storm cloud tops

**Date:** 2026-12-09 to 2026-12-11  
**Builds:** `0.5.4-dev.61` (`47cbb8b`), `0.5.4-dev.62` (`db3719a`), `0.5.4-dev.63` (`108cb75`), `0.5.4-dev.64` (`c1eb9d0`), `0.5.4-dev.65` (`9f9573a`)  
**Branch:** `main` (not pushed)  
**Compatibility:** Protocol / blob / schema remain `1 / 5 / 6`. Client config (`dodenslandscapes.json`) gains `FarCloudsRainTuftGain` (`0..1`, default `0.65`), `FarCloudsRainTuftFallSpeed` (`0..128` whole b/s, default `48`), `FarCloudsRainTuftBend` (`0..2`, default `1.5`), `FarCloudsRainEddySpeed` (`0..3`, default `1.0`), and `FarCloudsRainShaftWeave` (`0..2`, default `0.5`); `FarCloudsStormDarkening` range widens to `0..1.25` (default `1.0`, saved `1.0` preserved).

## 1. Goal and starting context

Following Session 153 (`0.5.4-dev.60`), live owner replays surfaced three visual polish targets:
1. Low-sun 3D tree shadows undulated across individual tree footprints while the camera moved or sections rebuilt.
2. Distant rain curtains swung back and forth as one rigid sheet under synthetic foliage wind wobble, with no internal falling-and-coalescing motion.
3. Dense distant rain curtains appeared much darker than the bright clouds directly above them (especially at sunset), while storm cloud enhancement applied abrupt flat floors across light and heavy rain alike and darkened sunlit cloud tops along with undersides.

Across five builds (`dev.61` through `dev.65`, designed and peer-reviewed with ChatGPT Sol and Claude Opus; `[APPROVE]` across every build), Session 154 resolved all three and verified performance and visuals live on the owner's RX 9070 XT.

## 2. Build-by-build record

### `0.5.4-dev.61` (`47cbb8b`) — Steady low-sun 3D tree shadows

- **Root cause:** Camera-facing leaf diagonals rotated with view direction while dirty section and camera-recenter shadow rebuilds re-sampled the live sun vector, causing tree shadows to undulate across their footprints at low sun (G474).
- **Fix (decision 158, G474):** Tagged standing textured tree/bush leaf diagonals with bit 12 in both flat and clustered packed streams (`LodPackedQuadFormat`, `LodMesher`) and rendered them as camera-independent vertical depth quads in `lodshadowmap.vsh` (keeping twigs, markers, vines, and crossed plants excluded). Locked the baked sun direction on dirty section and camera-recenter rebuilds in both `LodShadowMap` (`LodShadowMapMath.ChooseBuildSun`) and `HorizonShadowMap` (`HorizonSunDiscMath`), surfacing `SunLocked` in `.dlshadows probe`. Added unit checks and OpenGL depth-FBO fixtures at `2°` and `8°` in `scripts/vanilla-shadow-check.py`, and cleaned up 5 pre-existing test-fixture compiler warnings.
- **Owner live feedback & `.dlframe` check:** Confirmed shadows steady in live play (*"Yup, everything was fine"*). Dense forest + distant rain `.dlframe 10 gpu` capture confirmed healthy GPU-bound performance (`187.6 FPS`, `5.25 ms` GPU; dev.61 3D shadow rebuilds amortized `0.001 ms/frame`).

### `0.5.4-dev.62` (`db3719a`) & `0.5.4-dev.63` (`108cb75`) — Steady sky-wind slant, falling rain tufts, eddies, and broad-shaft weaving

- **Root cause of swinging rain curtain (`ilspycmd` on VS `1.22.7` `VSEssentials.dll`, G475):** `WeatherSystemClient` injects a synthetic 3-term sinusoid `(2*sin(t/8) + sin(t/2) + sin(0.5 + 2*t)) / 10 * windSpeedSmoothed.X` into `GlobalConstants.CurrentWindSpeedClient.Z` to sway foliage and particles; feeding it into `windSlant * (cloudLevel - worldY)` swung the entire 5 km rain curtain back and forth as one sheet.
- **Steady sky wind & isotropic falling tufts (`dev.62`, decision 159, G475–G476):** Switched distant rain slant in `LodTerrainRenderer.PrecipitationVolume.cs` to unsheltered sky wind via `BlockAccessor.GetWindSpeedAt` (cached `Vec3d`, zero alloc) with smooth near-calm heading transition (`0..0.05`) and slant-space exponential smoothing (`StepRainSlant`, `tau = 4.0 s`, snapping on initial rain frame even when paused and freezing when paused). Added 1 extra `textureLod(rainFoldNoise, ...).b` fetch stretched 4× horizontally (`1/2048` XZ, `1/512` Y) with `max(0.0, lod - 2.0)` so `128×32×128` texels remain isotropic `16³ m` (`64×128 m` falling tufts) without blurring flat at 2–4 km, preserving exact rain color (`n.b`) and mean density (`E[tuft] ≈ 1.0`). Added initial Developer > Clouds dials (`Rain tufts`, `Rain tuft fall`, `Rain tuft bend`) and `.dlclouds` subcommands.
- **Owner `.dlframe 10 gpu` & tuning (`dev.62`):** Measured **208.8 FPS** (`4.79 ms` avg, `4.70 ms` GPU, `1.64 ms` CPU work; `dl:ordered-weather = 0.596 ms`, `dl:weather half trace = 0.479 ms`). Owner liked the look, preferred `Rain tuft bend` at `150%`, maxed `Rain tuft fall` at `64`, and asked for livelier coalescing on wide distant storms plus all new parameters on dials.
- **Livelier eddies, broad-shaft weaving & 2-column Clouds dials (`dev.63`, decision 159, G476):** Replaced `clock * rate` with frame-by-frame phase accumulators (`StepRainAnimation`, zero live slider-drag jumps, clean pause freeze), raised tuft fall cap to `128 b/s`, defaulted `RainTuftBend` to `150%` (with fold cap `36.7 m` and non-rising bound), added `RainEddySpeed` (`0..300%`, default `100%`; ~4.5× livelier `19 s / 14.2 s` eddy periods) and zero-extra-fetch pure-arithmetic lateral broad-shaft weaving `RainShaftWeave` (`0..200%`, `40 s / 52 s` periods) gated strictly inside the storm interior (`wetCover > 0.95 && below > 24.0`) through one coherent woven coordinate `sw` (preserving the non-rising bound and leaving `rainTable`, `cloudCell`, `handoff`, snow, and hail unwoven; `tufts = 0, weave = 0` keeps bit-exact `dev.61` parity). Switched all 7 `CloudDials` to the 2-column layout matching `StormCloudDials`.
- **Owner live feedback (`dev.63`):** Similar FPS, felt fine; owner tuned defaults to **`48 b/s` tuft fall** and **`50%` shaft weave** and flagged that dense sunset rain curtains looked far darker than the bright clouds overhead.

### `0.5.4-dev.64` (`c1eb9d0`) — Darkened rain/hail clouds without double-darkening rain

- **Root cause:** `RainClouds.cs` capped cloud dimming at `18%` (`MaxDarkening = 0.18f`), which barely registered after `cloudmap.fsh`'s `0.1` brightness floor, sunset `skyGlow`, and fog blend, while `RainTone = 0.35` dimmed rain 65% below its cloud. Directly darkening `CloudTile.TargetBrightnes` alone would double-darken rain underneath and introduce ~30 s brightness spikes if compensated from a live uniform (G477).
- **Fix (decision 160, G477):** Locked in owner's `48 b/s` tuft fall and `50%` shaft weave defaults and widened `StormDarkening` to `0..125%` (default `100%`). Read precipitation `Amount` and `VisualType` from `FarRainTable.Result.TryAt`: rain and hail dim by up to `75%` at `100%` dial (`93.75%` at `125%`, `I^0.72`), while snow stays soft (`18%` at `100%`, `22.5%` at `125%`, linear `I`). Kept engine `CloudTile.Brightness` on the dev.63 `18%` reference curve, eased visible brightness separately keyed to `CloudTile` identity across wind rolls, and wrote `deltaB = B_ref - B_visible` into unused `TextureDataBuffer2.g` in a `WriteTexture` prefix. Extended `CloudLightningShaderPatcher.cs` with an optional, independently falling-back `cloudmap.fsh` patch (`vhRainLiftReady` gated) that darkens `TextureCol` to `B_visible` (so both overhead vanilla clouds and distant clouds darken together) and packs the exact removed pre-fog ambient RGB `deltaRGB` into unused `tile.g` (3×8-bit mantissa + 6-bit shared exponent biased by `0x00800000` via `uintBitsToFloat`, exact `0.0` at night or zero delta). `lodprecipitationbody.fsh` unpacks `cloudMap.g` at the existing `cloudCell` cache refill with zero new precipitation uniforms or texture fetches, preserving dev.63 rain darkness (max RGB error `0.000171` across 66 day/sunset/fog/night/lightning states; exact `0.0` black-night lift).
- **Owner live feedback (`dev.64`):** *"Looks decent"*; asked for organic rain-strength-correlated storm cloud variation instead of flat floors, and observed that storm cloud tops were being darkened even though real cloud tops remain sunlit.

### `0.5.4-dev.65` (`9f9573a`) — Sunlit storm cloud tops and organic rain-correlated storm clouds

- **Sunlit tops + dark brooding bases (decision 160, G478):** Reused `tile.g`'s packed `deltaRGB` payload with zero extra textures or fetches. Updated `measureCloud` in `lodprecipitationbody.fsh` (shared across ordered weather and `VH_CLOUDS_ONLY`) to evaluate the cloud's vertical shading height at the **optically-weighted mean depth** `u = 1/tau - q/(1 - q)` (with Taylor series `0.5 - tau/12 + tau^3/720` for `tau < 0.25`) while keeping geometric midpoint `layer.y` for lightning flashes and OIT bins. Applied height-dependent top-light restoration `w = smoothstep(25, 300, H)`, `topLight = smoothstep(0.40 - 0.05*w, 0.60 + 0.15*w, h)` so shallow slabs restore `7.7%` from below / `92.3%` from above and 350-block storm towers stay fully dark along their underside (`0%`) while transitioning smoothly into bright sunlit upper billows and tops (`100%`). Added an optional, independently falling-back `cloudvolumetric.fsh` patch in `CloudLightningShaderPatcher.cs` gated by `RainClouds.RainLiftPublished()` with an `abs(d.y) < 1e-5` NaN guard so vanilla volumetric clouds match when ordered weather is off.
- **Organic rain-strength-correlated storm clouds (decision 160, G478):** Removed the abrupt `0.50` coverage / `0.20` thickness / `0.55` flattening onset jump at `DropletCutoff` and hard `Math.Max` plateau in `RainClouds.cs`. Replaced with smooth zero-slope curves from `DropletCutoff`, proportional lift (`target + (1 - target) * gain`, verified non-compounding because `UpdateCloudTilesOffThread` rebuilds all four targets fresh each pass), a gentle thin-sky smooth drizzle floor (`smax`, keeping a wispy source cloud over bare sky so rain never falls from clear sky), bilinear 4-corner storm rim feathering (including dry lip tiles with `refDarkening = 0`), and deterministic 2D noise keyed to the **cloud parcel** (`centre + gridOffset - WindTileOffset`, verified invariant across signed wind rolls and grid recentering) so storm turrets drift with the wind instead of pulsing in place. Maintained `visibleDarkening >= refDarkening` across every dial/type/noise combination.
- **Diagnostics & resilience cleanups:** Surfaced rain-lift status in `RainClouds.Describe()` (`.dlclouds`), skipped `Fill` on known-clean dry buffers (clearing green once after convergence while still publishing `UploadedBuffer` in `AfterWrite`), and preserved `weather.Visible` across transient shader reloads.
- **Owner live feedback (`dev.65`):** *"Looks good."*

## 3. Verification and artifacts

Every build (`dev.61` through `dev.65`) was verified on both `1.22.0` (first) and `1.22.7` (last) with `0` Release warnings and `0` failures, packaged without `.pdb`, and copy-installed with identical SHA-256 across `dist/` and both local Mods profiles.

- **`0.5.4-dev.65` (`9f9573a`) final verification (`1.22.0` and `1.22.7`):**
  - `VintageHorizons.Checks` (`Release`): `106,502` assertions, `0` failures (`rain clouds: 66304 ok`, `rain shafts: 3903 ok`, `distant lightning: 480 ok`).
  - `scripts/rain-curtain-check.py --volume`: passed on both `1.22.0` and `1.22.7` (ordered direct, grouped, `VH_CLOUDS_ONLY`, and patched vanilla `cloudvolumetric.fsh`; 25-block slab `7.7%` below / `92.3%` above, 350-block slab `0%` below / `100%` above; precipitation RGB and extinction matched dev.64).
  - Release build (`1.22.7`): `0 Warning(s), 0 Error(s)`.
  - Package: `dist/dodenslandscapes_0.5.4-dev.65.zip` (`98` entries, `0` `.pdb`s, `1,313,533` bytes, SHA-256 `EE6382748D0356411FA6D3F9448D7E5A1B845D6EAECE2068E9FD7E62C3B009D7`).
- **Earlier Session 154 packages in `dist/` (all copy-installed in both local Mods profiles):**
  - `0.5.4-dev.61` (`47cbb8b`): `1,299,157` bytes, SHA-256 `D7315343468CE4A51A870FAA32794129A563124A63BDA9A684656E8113B2EB28`.
  - `0.5.4-dev.62` (`db3719a`): `1,301,026` bytes, SHA-256 `C2828EAE6CC290121A8AEEF69239118E14A39B0BB347B15FE7DCA4AC4291A13E`.
  - `0.5.4-dev.63` (`108cb75`): `1,301,686` bytes, SHA-256 `01805AA828061E8A0A6E063AA4323D75FA9FD99ED8C513AEE844ECBAC6544767`.
  - `0.5.4-dev.64` (`c1eb9d0`): `1,306,212` bytes, SHA-256 `D962B1A915DC14E9FB507C2DCB801856E25269C3E8801F8F1F0BF61C8B753FC4`.

## 4. Left open

- **Cross-GPU verification:** Confirm `dev.55`–`dev.65` (low-sun shadows, standing canopy casters, falling rain tufts + weave, rain-cloud darkening lift, and sunlit storm tops) on NVIDIA RTX 3060 Ti.
- **Optional visual/telemetry polish (deferred unless observed in play):**
  - `.dlframe 10 gpu` comparison on `dev.65` in clear sky vs dense storm to price the 4-corner bilinear lookups in `RainClouds` and optical-mean cloud top shading (expected negligible).
  - Non-blocking Opus P3 notes if ever noticed in play: optional `RainClouds` inner-edge `0.18 * x` base step smoothing, `MathF.Round` in `ToTarget`, `Describe()` status line for the optional `cloudvolumetric.fsh` patch, and renaming injected `unpackRainLift` to `vhUnpackRainLift`; optional inner-edge twinkle or cloud-base kink checks on `dev.63` shaft weave.
  - Localized rain live verification (`dev.59`) with Far Clouds ON (carried from Session 153).
