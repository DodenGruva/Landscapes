# Session 153 — Low-sun shadows, two-blocker square sun-disc penumbra, localized rain decoupling, and `.dlshadows`

**Date:** 2026-12-08 to 2026-12-09  
**Builds:** `0.5.4-dev.55` (`c27a2d4`), `0.5.4-dev.56` (`962980f`), `0.5.4-dev.57` (`b23aef8`), `0.5.4-dev.58` (`7afb0c8`), `0.5.4-dev.59` (`aa2254f`), `0.5.4-dev.60` (`d5efa88`)  
**Branch:** `main` (not pushed)  
**Compatibility:** Protocol / blob / schema remain `1 / 5 / 6`. Client config (`dodenslandscapes.json`) gains `LowSunShadows` (`0..1`, default `0.80`) and `SunDiscSoftnessDeg` (`0..3.5`, default `2.5`). Shadow chat commands migrated from `.dlclouds` to `.dlshadows` (with redirect from `.dlclouds`).

## 1. Goal and starting context

Near sunrise and sunset, Vintage Story drops `AmbientManager.DropShadowIntensity` below `0.01`, shutting off vanilla's shadow passes while the sun is still visible above the horizon and leaving distant ridges, valleys, and trees flat until the sun climbs several degrees. Across six iterative builds (3-AI designed and code-reviewed with Antigravity, Claude Opus, and ChatGPT Sol), Session 153 brought continuous, soft, localized shadows to dawn, dusk, and rainstorms while organizing all shadow controls under `.dlshadows`.

## 2. Build-by-build record

### `0.5.4-dev.55` (`c27a2d4`) & `0.5.4-dev.56` (`962980f`) — Low-sun drop shadows and smooth emergence

- **Pass-scoped vanilla shadow hold (`dev.55`, decision 155, G470):** Added pure `LowSunShadowMath` and a Developer > Shadows dial (`LowSunShadows`, default `0.80` = 40% shadow darkening; `.dlshadows lowsun on|off|0-1`). When the sun is near the horizon, `LodTerrainRenderer.VanillaShadows` temporarily holds `AmbientManager.DropShadowIntensity` at `0.02` strictly across vanilla's shadow stages so cascades stay live, subtracts ambient fog cleanly, and communicates a 3-state `vhLowSunFloor` sentinel (`0` off, `-1` missing current-frame cascade proof to reject stale maps, `> 0` active floor) to patched vanilla world shaders.
- **Gentler emergence & isolated shadow-pass sun state (`dev.56`, decision 155, G470):** Moved sunrise/sunset emergence to `EmergenceRamp` over `-2.25°..+1.5°` on the player's `ApparentSunY` (matching `SystemRenderSunMoon.prepareSunMat`'s `(playerY - seaLevel) / 500000` dip), clamped the shadow-casting sun elevation at `+1.5°` (`ShadowSunMinY = 0.02617695`) with a `-3°..-2.25°` direction-only lead-in (`DirectionLeadIn`), and kept calendar sun mutations strictly isolated to vanilla shadow passes while driving cached terrain, seam fog, and the Horizon Mountain Shadow Map through dedicated `vhShadowSunPos` and `vhFarShadowFade` uniforms. Added a continuous `1.72°` missing-horizon fallback and preserved bit-exact `0.5.4-dev.54` parity when low-sun shadows are disabled or set to `0%`.

### `0.5.4-dev.57` (`b23aef8`) & `0.5.4-dev.58` (`7afb0c8`) — Two-blocker square sun-disc penumbra and `.dlshadows`

- **`.dlshadows` command migration (`dev.57`, decision 156):** Migrated all shadow commands from `.dlclouds` to `.dlshadows` (`clouds`, `depth`, `seamfade`, `terrain`, `small`, `contrast`, `lowsun`, `sundisc`, `vanilla`, `split`, plus `probe` in `dev.60`), updating settings tooltips, diagnostics, and leaving a helpful redirect on `.dlclouds`.
- **Two-blocker `(H, d)` horizon map & level square sun-disc penumbra (`dev.57`–`dev.58`, decision 156, G471):** `dev.57` introduced angular sun-disc penumbra on the Horizon Mountain Shadow Map via a 4-knot `Texture2DArray` MRT bake and added the persisted Developer > Shadows `Sun-disc softness` slider (`SunDiscSoftnessDeg`). After inspecting the owner's low-altitude sunrise screenshot series (showing delayed emergence behind a distant ridge), `dev.58` replaced the 4-knot bake with a compact single-layer `1024×1024` `RGBA16` two-blocker `(H1, d1, H2, d2) / 4096` horizon representation (`HorizonSunDiscMath`, `lodhorizonshadow.fsh`): pair 1 (`.xy`) maximizes blocker slope from ground (`h0 + 2`), and pair 2 (`.zw`) maximizes `h - 0.005 * d` (with `0.025` duplicate-slot fallback) so receivers at any height `y` evaluate `atan(max(0, (H - y) / d))` directly.
- **Exact `sun.png` square profile (`dev.58`):** Measured Vintage Story's `sun.png` (`98×98` bright core in `256×256` at quad distance `44.88`, `sunScale = 0.04`) as a level `2.501°` half-height square (`prepareSunMat` applies pure yaw-then-pitch with zero roll). `HorizonSunDiscMath.DiscAreaAbove` evaluates analytical flat-topped square transmittance (`default 2.5°`, slider `0..3.5°`). Because baked `(H, d)` blockers depend only on horizontal azimuth, neither sun elevation changes nor slider tweaks in `(0, 3.5]` trigger a rebake; `UniformRadiusDeg` locks the shader decoder to the currently published map format (`G471`), and `r = 0` preserves exact `dev.56` point-sun parity.

### `0.5.4-dev.59` (`aa2254f`) — Localized rain lighting and shadow decoupling (Far Clouds on)

- **Owner playtest report:** Standing inside a local rain shower stripped shadows and dimmed lighting across dry sunlit ground outside the storm as well.
- **Fix (decision 157, G472):** When Far Clouds steady-weather lighting is active, daytime vanilla shadow passes now stay active during camera-local rain even when Low-Sun Shadows is off/0%, holding only `AmbientManager.DropShadowIntensity` across shadow cascades while subtracting `serverambient` fog and preserving stale-map guards. Dawn/dusk steady-weather restoration and cloud shadow fade are unified on `LowSunShadowMath.EmergenceRamp` (`-2.25°..+1.5°`, warming cloud projection at `-3°`) across C#, cached LOD, and seam fog, with `vhCloudWeatherLoss` capping cloud-covered rain pixels at their original rain darkness. Recorded a TODO note for optional future localized rain decoupling when Far Clouds is off.

### `0.5.4-dev.60` (`d5efa88`) — Sunrise 3D/fine tree shadow dead zone fix and `.dlshadows probe`

- **Owner screenshot evidence & decompilation audit:** High-angle sunrise screenshots (`~2.5°` sun) showed mountain shadows from `vhHorizonShadowMap` casting cleanly across valley slopes while zero trees, bushes, or houses cast shadows until much higher sun elevation. Decompiling Vintage Story `1.22.7` and auditing with Opus + Sol confirmed why: at `shadowMapQuality = 1` (`ShadowRangeFar = 60`, fading `24..54` blocks), trees beyond ~35–50 blocks depend on `vhLodShadowMap`, which rejected raw sun below `MinSunY = 0.03` (`1.72°`), while both `VanillaShadowShaderPatcher.cs` and `lodsurfacefinish.fsh` faded `vhShadow3d` and `vhWallShadow` with `smoothstep(0.03, 0.08, sun.y)` (`16%` at `2.5°`, `100%` at `4.58°`), and the fine height-map tree fallback was choked to `16%` by `1.0 - smoothstep(0.015, 0.03, vhSunPos.y)` against the `1.5°` (`0.02618`) clamped sun (G473).
- **Fix (decision 155, G473):**
  - Added `LowSunShadowMath.Lod3dShadowSun(...)` returning the clamped shadow sun + `Lod3dMinSunY` (`ShadowSunMinY - 1e-4`) admission floor when low-sun solar shadow mode is active, and parameterized `LodShadowMapMath.BuildMatrices(..., float minSunY = MinSunY)`.
  - Updated `LodTerrainRenderer.LodShadowMap.cs` to use `Lod3dShadowSun`, rebuild immediately on low-sun mode switches (`lodShadowLowSunMode`), and keep existing `GL.PolygonOffset(2.5f, 4.0f)` + `0.0012` bias.
  - Bound `vhLowSun3d` (`1` when `lowSunSnapshotCurrent && lowSunSunSelected && lowSunShadowSunActive && lowSunEmergence > 0f`, cleared in `ClearVanillaWorldEnableUniforms`), bypassing the `0.03..0.08` 3D fade (`vhSun3dFade = 1.0`, avoiding double-applying `emergence`) and removing the `0.015..0.03` fine-shadow choke across both vanilla world shaders and `lodsurfacefinish.fsh` (exact legacy parity when off).
  - Added zero-allocation `LodTerrainRenderer.ShadowProbe.cs` and `.dlshadows probe` (prints to chat and `Mod.Logger.Notification`) to inspect live `sunY`, `sunL/moonL`, `fogPenalty`, `stock`, `appliedFloor`, `boundLowSunFloor`, `holdApplied`, `liveCascades`, `shadowRangeFar`, `lodOutcome`, and `lodSunY` on demand.
- **Owner live feedback (`dev.60`):** *"It looked good, mostly."*

## 3. Verification and artifacts

Every build (`dev.55` through `dev.60`) was verified on both `1.22.0` (first) and `1.22.7` (last) with `0` Release warnings and `0` failures, packaged without `.pdb`, and copy-installed with identical SHA-256 across `dist/` and both local Mods profiles.

- **`0.5.4-dev.60` (`d5efa88`) final verification (`1.22.0` and `1.22.7`):**
  - `VintageHorizons.Checks` (`Release`): `35,987` assertions, `0` failures (`terrain shadows: 1330 ok`).
  - `scripts/vanilla-shadow-check.py`: `23` patched world shaders compiled & linked, `182/182` GPU/shader fixtures passed.
  - `scripts/seam-fog-cloud-check.py`: passed.
  - `scripts/rain-curtain-check.py --volume`: passed.
  - Package: `dist/dodenslandscapes_0.5.4-dev.60.zip` (`98` entries, `1,300,790` bytes, SHA-256 `62919A0D80EF98DBD7D09BA6C39F04533D955813FB0ADEB4105F3E26B09DD77A`).
- **Earlier Session 153 packages in `dist/` (all copy-installed in both local Mods profiles):**
  - `0.5.4-dev.55` (`c27a2d4`): `1,283,653` bytes, SHA-256 `3809C797F660968222C2B3042F6E2BFEDC6E90BDDF0B53F1331BCFE75E6859A8`.
  - `0.5.4-dev.56` (`962980f`): `1,288,494` bytes, SHA-256 `B9B4FB7AB106983018BA8FEA72F3E1918DBBD7797282C56846F8E2DB479CA0C1`.
  - `0.5.4-dev.57` (`b23aef8`): `1,296,327` bytes, SHA-256 `DDA7274862CB35F1B78B085996140E60BD56DE69B417A1400697E78D46530F5F`.
  - `0.5.4-dev.58` (`7afb0c8`): `1,296,054` bytes, SHA-256 `7322EEF728CB7D7B3C0AF2B1EAE6E6DB937AB9059AACC001393E389DB6717132`.
  - `0.5.4-dev.59` (`aa2254f`): `1,298,406` bytes, SHA-256 `FF88732313C56B28A007564D4C12412541592D7414D96A0897E384CF8C2602E7`.

## 4. Left open

- **Follow up on *"mostly"* from the `dev.60` playtest:** Check whether any flat-ground grazing-angle shadow acne (`1.5°–2.5°`, ready to fix with a CPU-precomputed slope-scaled `vhLodShadowBias`), close `< 30`-block vanilla shadow behavior (via `.dlshadows probe`), or hard near-forested-ridge (`< 512 m`) shadow edges need tuning.
- **Localized rain live verification (`dev.59`):** Confirm sunlit dry valleys stay bright and shadowed while standing inside rain with Far Clouds ON (and optionally revisit Far-Clouds-OFF rain decoupling later per `dev/TODO.md`).
- **Cross-GPU check:** Verify `dev.55`–`dev.60` shadow shaders and GPU suites on NVIDIA RTX 3060 Ti.
