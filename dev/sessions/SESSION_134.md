# Session 134 — Wind-slanted organic rain curtains and volumetric weather GPU optimization

**Date:** `2026-11-22`
**Branch/commit:** `main`, dev.67 `4cbc43f`, dev.68 `9f0e7b4`, dev.69 `d7af394`
**Mod version:** `0.5.3-dev.69`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and goal

The owner asked to improve distant volumetric rain appearance in two ways: add a wind-driven slant so rain curtains no longer fall ruler-vertical, and replace straight 50-block prism walls with organic, wavy, feathered edges. After approving the new look on dev.67, he ran paired `.dlframe 10 gpu` captures (clouds off vs on) to diagnose a ~300 to ~210 FPS drop, and then a second paired capture on a heavier rain scene after dev.68 while flagging that the distant rain curtain animated all at once in unison.

## Work narrative

### 1. Wind-slanted rain and organic curtain edges (dev.67)

- **Wind slant (`ComputeRainSlant`):** Reads unsheltered sky wind (`GlobalConstants.CurrentWindSpeedClient`, falling back to `GetWindSpeedAt` at cloud level) every 250 ms and computes a horizontal shear in blocks per vertical block of fall (`BaseSlant 0.14` in calm air so distant rain is never ruler-vertical, scaling with wind up to `MaxSlant 0.45`). Precipitation coordinates shear relative to `cloudLevel` so curtains stay anchored to their clouds and lean downwind toward the ground.
- **Conservative bounds padding (`lodweatherbounds.fsh`):** Expanded the 8x8 weather-group wet cell search by both the wind-slant ground/top footprint and half a rain cell (`0.5 * rainTileBlocks + 0.01`) so group skipping never clips slanted or feathered rain curtains.
- **Organic feathered edges (`lodprecipitationbody.fsh`):** Across the 50-block edge belt (`wetCover < 1`), three noise octaves (`broad`, `wisps`, `ribbons`) carve irregular bays and protruding feathery curtains with softer cloud-base emergence.
- Owner on dev.67: **"Excellent! This looks fantastic! I'm very happy with the appearance now."**

### 2. First GPU optimization pass from `.dlframe 10 gpu` (dev.68)

Paired dev.67 captures showed median frame time `3.304 ms` (`302.7 fps`, clouds off) vs `4.764 ms` (`209.9 fps`, clouds on). Almost the entire `+1.650 ms` render delta lived in `dl:ordered-weather` (`1.714 ms`: `dl:weather resolve` `0.936 ms`, `dl:weather half trace` `0.717 ms`, `dl:weather bounds` `0.060 ms`; cloud shadow projection was `0.039 ms`).

- Added a hardware-filtered `RGBA8` `rainLinearTexture` (`GL_LINEAR`, `GL_CLAMP_TO_BORDER` transparent black) alongside the existing nearest `RG8` `rainTableTexture` (still used by `lodrainshafts`, `lodterrainbody`, and `lodweatherbounds`), replacing the second weather DDA grid walk and 4-tap `texelFetch` with a single bilinear lookup.
- Replaced 8-hash `worldNoise` with 3D LUT folding, added distance fade-out for fine octaves, skipped edge erosion inside solid storm interiors (`wetCover >= 0.999`), merged precipitation spans onto a deterministic quadratic distance lattice (`18*k + 0.65*k^2`), added a `!crossesCloud` fast path for rays below clouds, and switched `resolveHalf()` to depth-filtered tap blending with empty-tap discard.
- Raised `nextPrecipitationSpan` and `marchFallSpan` span caps from 8/6 to 32 so merged spans crossing mixed 32-block Farseer bands are not truncated.
- Owner tested dev.68 on a new heavy rain scene ("noticeable performance gains"): median frame time `3.258 ms` (`307.0 fps`, clouds off) vs `4.477 ms` (`223.4 fps`, clouds on); `dl:ordered-weather` `1.346 ms` (`dl:weather resolve` `0.656 ms`, `dl:weather half trace` `0.626 ms`, `dl:weather bounds` `0.060 ms`). He also noted that the entire rain curtain animated downward in unison and looked bad.

### 3. Dedicated resolve shader, baked 3D curtain volume, and removing unison scroll (dev.69)

Analysis of the dev.68 heavy-rain capture showed why `dl:weather resolve` (`0.656 ms`) was still slower than `half trace` (`0.626 ms`): compiling resolve inside the trace uber-shader allocated full raymarch VGPRs across all full-resolution pixels, while the `0.065` contrast rejection and foreground silhouettes (`< 104 m`) still triggered full-res `traceVolume()` warp stalls (G383). Meanwhile, `marchFallSpan()` performed 3-4 manual smoothstep 3D fetches per step.

- **Dedicated `lodweatherresolve.fsh` / `lodweatherresolve.vsh` (decision 105):** Split half-res upsampling into a small resolve-only shader with no `traceVolume()`. Even/even pixels copy half-res bins directly; odd pixels blend depth-matching taps, skip `halfNear`/`halfMiddle` fetches whenever `cameraY` and `weatherBounds` guarantee those bins are empty, fast-discard guaranteed-empty foreground silhouettes (`< localPrecipitationRadius` and below the cloud deck), and search the immediate 3x3 half-res neighborhood on rare 1-pixel mid-distance silhouettes. Stripped `resolveHalf()` and half-res samplers from `lodprecipitationbody.fsh`.
- **Pre-baked `128x32x128` `RGBA8` mipmapped 3D rain curtain volume (`MakeRainCurtainNoise`, decision 104):** Baked `broad`, `wisps`, `ribbons`, and 64-block `billow` into one periodic 512-block volume (`2 MiB`, `GL_LINEAR_MIPMAP_LINEAR`) — turning 3-4 manual 3D fetches per step into 1 hardware-filtered lookup with smooth distance LOD. Added `lastCloudCell` caching in `marchFallSpan()` and tightened heavy-rain early-out to `0.965`.
- **Removed unison vertical rain scroll:** Dropped the uniform `fallSeconds * 48.0` vertical `streak` scroll (G384). Distant rain curtains now read as calm, wind-slanted, organic veils while clouds drift overhead and vanilla close-range particles supply falling-drop motion.
- **Interleaved 2560x1440 GPU `GL_TIME_ELAPSED` benchmark** (heavy rain + foliage silhouettes, full boost): `dev.68` `0.366 ms` half + `0.218 ms` resolve = `0.584 ms` -> `dev.69` `0.245 ms` half (`1.49x`) + `0.087 ms` resolve (`2.50x`) = `0.332 ms` (`1.76x` overall; larger expected gain in-game where full-res fallbacks cost `0.656 ms`).

## Verification

- Clean Release build on 1.22.7 (`--no-incremental`): 0 warnings, 0 errors.
- Release fast checks on both 1.22.0 and 1.22.7: `28,406` assertions, `0` failures (`FarRainChecks` updated for `MakeRainCurtainNoise` and `lodweatherresolve` uniform wiring).
- GPU shader harness (`scripts/rain-curtain-check.py --volume` and column checks): passed (`clear_ridge_pixels = 93/93`, `mean_alpha_error = 0.00146`, `rain` `mean_opacity_change = 0.0`, wind slant + organic feathering verified).
- Packaged `dist/dodenslandscapes_0.5.3-dev.69.zip` (75 files, `1,064,231` bytes, `SHA256 = CD714292D384CF4A7C6DCA2EAE6E5A7FB71189E1D8F30ADA7B66A047D1D63C6D`), copy-installed to both Mods profiles, clean Git checkpoint `d7af394` (not pushed/tagged).
