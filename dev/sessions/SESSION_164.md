# Session 164 — 0.5.5-dev.32: ZFar-normalized vanilla & cached water shore foam and underwater murkiness

**Date:** `2026-12-17`
**Branch/commit:** `main` / `f3b4612` (`0.5.5-dev.32`)
**Mod version:** `0.5.5-dev.32`
**Assist protocol / blob / schema:** `1 / 5 / 6`

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

The owner compared paired screenshots of the same lake — completely vanilla versus the mod with LOD terrain and Farseer silhouettes — and flagged that the mod was altering vanilla water by introducing heavy foam/chop across almost the entire lake basin (stopping only over the deepest pit), recalling that this had been spotted earlier and left uncorrected.

Decompiling `VintagestoryLib.dll` (both `1.22.0` and `1.22.7`) and inspecting the live game shaders (`chunkliquid.fsh`, `fogandlight.fsh`, `underwatereffects.fsh`, `particlescube.fsh`, `particlesquad.fsh`, `sky.fsh`, `clouds.fsh`, `celestialobject.fsh`, `nightsky.fsh`) alongside our shaders (`lodfragmentinputs.fsh`, `lodsurfacefinish.fsh`, `lodwatermurk.fsh`, `lodsilhouette.fsh`) established the exact mechanism:

1. **Vanilla's `Camera.ZFar` is fixed at `3000f`**, and `fogandlight.fsh`'s `linearDepth(depthSample)` returns `eyeDepth / zFar` identically.
2. **`ShaderRegistry.HandleIncludes` is recursive**, and `ShaderProgramBase.Use()` automatically uploads live `shaderUniforms.ZNear` and `shaderUniforms.ZFar` to every program whose `includes` contains `fogandlight.fsh` — including **all** of our mod's `lodterrain*`, `lodwater*`, and `lodsilhouette` programs. This reversed the second half of Session 123's G331 assumption (which had claimed our programs kept `fogandlight.fsh`'s `0.3` / `1500` defaults).
3. **`LodTerrainRenderer.ApplyZFar()` extends `MainCamera.ZFar`** to fit cached terrain and Farseer silhouettes (typically `8,704` to `33,280` blocks — `2.9×` to `11.1×` vanilla). That shrinks `linearDepth(z)` by `3000 / zFar`, corrupting both hardcoded depth-difference effects proportionally:
   - **Shore foam (`chunkliquid.fsh:175–231` and cached `lodfragmentinputs.fsh` / `lodsurfacefinish.fsh`):** `diff < 0.001` (foreground grass guard), `min(diffTotal, -vn/10 + 0.05)`, water `diffTotal * 1500`, and lava `diffTotal * 1000` all stretch by `zFar / 3000`. Mean water shore foam faded at `3.71–14.20` blocks of view-axis depth instead of vanilla's `1.28` blocks (and wider on noise peaks), flooding entire lakes with bright mottled shoreline foam and extra opacity. In Session 123 (`0.5.2-dev.23`–`dev.24`), cached shore foam had deliberately copied the stretched scale to match the altered vanilla water.
   - **Underwater murkiness (`underwatereffects.fsh:19–37` and `lodwatermurk.fsh:69–80`):** `clamp(max(0.0, fdepth - ldepth) * 350.0, 0.0, 1.0)` weakens by `3000 / zFar` (requiring `24.9–95.1` blocks to saturate instead of vanilla's `8.57` blocks) on both vanilla and cached lakebeds, leaving shallow bays and submerged beds noticeably paler than vanilla.
4. **Sky murkiness (`getSkyMurkiness()` / `vhSkyMurkiness()`) was kept out of scope:** scaling `linearDepth()` globally by `zFar / 3000` would map empty sky depth `1.0` to `zFar / 3000 > 1.0`, driving `1 - mean(ldepth)` negative and breaking unclamped `mix()` calls in `celestialobject.fsh` and `nightsky.fsh` (and clipping ocean horizons past 3,000 blocks).

## Work narrative

### 1. 3-AI design review (Antigravity, Claude Opus 5.5, ChatGPT Astra 6.3)

The owner approved fixing **both** shore foam and underwater murkiness and building `0.5.5-dev.32`, requesting collaboration with Opus and Astra.

Both peers independently verified the decompiled `1.22.0` / `1.22.7` engine behavior (`Camera.ZFar = 3000f`, recursive `HandleIncludes`, `ShaderProgramBase.Use()` uniform uploads, G331 correction) and converged on four design refinements adopted directly into `dev.32`:

- **Decouple water depth-scale patching from the shadow-pass gate:** Apply `TryPatchWaterDepthScale` to all non-`dodenslandscapes` programs including `fogandlight.fsh` plus (`underwatereffects.fsh` or `chunkliquid`), covering all **8** vanilla underwater consumers (`chunkopaque`, `chunktopsoil`, `chunktransparent`, `chunkliquid`, `entityanimated`, `standard`, `particlescube`, `particlesquad`) without injecting shadow samplers or `vhVanillaShadowsOn` into particles, and without letting a missing/duplicate water anchor disable unified shadows.
- **Session-only A/B toggle (`.dlwater depthscale on|off`):** Add `uniform int vhWaterDepthNorm = 1;` (default `1` = normalized to vanilla `3000.0`, `0` = legacy stretched `1.0`) so both vanilla and cached water/terrain flip instantaneously in the same frame for visual A/B comparisons, while keeping the scale synchronized with `zFar` inside GLSL.
- **Remove redundant cached plane uploads:** Drop `vhLinearDepth`, `vhZNear`, and `vhZFar` (`lodfragmentinputs.fsh` and `LodTerrainRenderer.WaterOit.cs:253–254`) and normalize signed gaps on `fogandlight.fsh`'s live `linearDepth()` directly (`float gap = (ownDepth - linearDepth(scene)) * depthScale;` before `< 0.001` and `abs()`), and route both `vhExactWaterDepth == 1` and `vhExactWaterDepth == 0` in `lodwatermurk.fsh` through the same normalized `350.0 * depthScale` calculation.
- **Anticipate distant depth-buffer quantization:** Both Opus and Astra flagged (and Astra experimentally confirmed in a GPU probe at `500–2,000` blocks) that standard `D24` perspective depth quantization (`~e² / (n · 2²⁴)`) was previously masked by the 3–11× stretch; restoring full vanilla murk/foam strength can expose stepping or shimmer on distant shallow beds. Left unmitigated in `dev.32` pending owner in-game judgment.

### 2. Implementation, peer code review, and polish

- Implemented `VanillaShadowShaderPatcher.TryPatchWaterDepthScale` and independent `ShadowsPatched` / `WaterDepthPatched` lifecycle tracking, updated `lodwatermurk.fsh`, `lodfragmentinputs.fsh`, `lodsurfacefinish.fsh`, `LodTerrainRenderer.WaterOit.cs`, `LodTerrainRenderer.cs`, `LodTerrainRenderer.VanillaShadows.cs`, `VintageHorizonsModSystem.cs` (`.dlwater depthscale`), and `VintageHorizonsModSystem.Diagnostics.cs`.
- Added unit and reflection checks in `TerrainShadowChecks.WaterDepthScaleNormalization` (`new Camera().ZFar == 3000f`, recursive `fogandlight.fsh` include proof, all 8 underwater consumers + `instanced` + particle isolation + idempotency + missing/duplicate anchor failure isolation + CPU invariance across `zFar ∈ {3000, 8704, 16896, 33280}` and `zNear ∈ {0.025, 0.06, 0.1}`), updated `StaticAssetChecks.cs` and `WaterDepthPassChecks.cs`, and extended `scripts/vanilla-shadow-check.py` to compile **30** patched vanilla world + particle shader variants (`chunkliquid` with `FOAMEFFECT=0/1`, `particlescube` `oit=0`, `particlesquad` `oit=1`) and run real OpenGL GPU invariance checks for vanilla foam/lava/murk/discard and compiled `lodwatermurk.fsh` exact/fallback paths.
- Round 2 code review yielded unanimous **`[APPROVE]`** from Opus 5.5 and Astra 6.3 with two small non-blocking refinements applied before packaging:
  - Replaced `waterDepthByKey` `(PassName, Oit)` tracking with `ConditionalWeakTable<ShaderProgramBase, object>` keyed by program instance and gated registration on `uniformLocations.TryGetValue("vhWaterDepthNorm", out int normLoc) && normLoc >= 0` (so evicted same-name `standard`/`entityanimated` instances still toggle under `.dlwater depthscale off` and sky-only shaders where the uniform is stripped to `-1` incur zero per-use work, G518).
  - Tightened CPU near/mid-field invariance tolerances (`eye ∈ {10, 50, 100}`, `tol = 0.02`).

### 3. Build, verification, and owner playtest

- `VintageHorizons.Checks` (Release): **112,821 assertions, 0 failures** on both `1.22.0` and `1.22.7`.
- `scripts/vanilla-shadow-check.py`: **PASSED** on both `1.22.0` and `1.22.7` (`30` patched variants + full GPU invariance suite).
- Compiled Release on `1.22.7` (`0` warnings, `0` errors), packaged `dist/dodenslandscapes_0.5.5-dev.32.zip` (`1,431,978` bytes, `98` entries, `0` `.pdb`s, SHA-256 `A988EB1716F32F49909A3019DF60D78B21A5FB676248734130895497A96116AB`), copy-installed to both Mods folders, and committed checkpoint `f3b4612`.
- **Owner playtest:** *"It all looks pretty good, except at certain angles, the bottom of certain water beds can appear bright/shimmer. That may be what you were referring to in 3. Let's update docs for now and add that to TODO."* — Confirming both that the vanilla water foam/murk fix looks right and that the distant/angled depth-buffer quantization risk predicted by Opus and Astra manifests visibly on certain water beds.

---

## Delivered

- **Source & shaders (`0.5.5-dev.32`, commit `f3b4612`):**
  - `VintageHorizons/src/Render/VanillaShadowShaderPatcher.cs`: decoupled `TryPatchWaterDepthScale`, `VanillaReferenceZFar = 3000f`, `uniform int vhWaterDepthNorm = 1`, `ConditionalWeakTable<ShaderProgramBase, object>` instance tracking gated on active uniform location `>= 0`.
  - `VintageHorizons/assets/dodenslandscapes/shaderincludes/lodwatermurk.fsh`, `lodfragmentinputs.fsh`, `lodsurfacefinish.fsh`: `VH_VANILLA_ZFAR = 3000.0`, unified exact/fallback normalized `vhUnderwaterMurkiness()`, removed redundant `vhLinearDepth`/`vhZNear`/`vhZFar`, normalized `vhShoreGap` directly on `fogandlight.fsh`'s `linearDepth()`.
  - `VintageHorizons/src/Render/LodTerrainRenderer.WaterOit.cs`, `LodTerrainRenderer.cs`, `LodTerrainRenderer.VanillaShadows.cs`, `VintageHorizonsModSystem.cs`, `VintageHorizonsModSystem.Diagnostics.cs`: removed `vhZNear`/`vhZFar` uploads, added `WaterDepthNormalized` + `.dlwater depthscale [on|off]` + diagnostics side-panel display.
- **Tests & OpenGL harness:** `TerrainShadowChecks.cs`, `StaticAssetChecks.cs`, `WaterDepthPassChecks.cs`, `scripts/vanilla-shadow-check.py` (`112,821` assertions, `0` failures; `30` OpenGL patched world+particle shader variants + GPU invariance suite on `1.22.0` and `1.22.7`).
- **Playable test build:** `dist/dodenslandscapes_0.5.5-dev.32.zip` (`1,431,978` bytes, SHA-256 `A988EB1716F32F49909A3019DF60D78B21A5FB676248734130895497A96116AB`), copy-installed in both local Mods folders (preserving older zips; not pushed).

## Decisions

- **Normalize both shore foam and underwater murkiness to vanilla's `3000`-block far plane on both vanilla and cached shaders (decision 183):** Keeps vanilla water faithful to unmodded Vintage Story regardless of Cache distance or Farseer reach and keeps the vanilla-to-LOD water seam matched. Rejected: scaling `linearDepth()` globally (breaks `getSkyMurkiness()` on empty sky depth `1.0`), uploading `zFar = 3000` to vanilla shaders (nonlinear perspective reconstruction would break), and fixing foam alone without murkiness (would leave shallow bays paler than vanilla).
- **Keep `getSkyMurkiness()` / `vhSkyMurkiness()` unchanged:** Clamping `e / 3000` past 3,000 blocks would alter distant Farseer ocean horizons; logged as a known residual.
- **Keep existing water material tuning (`waterShoreFoam = 1.0`, `waterFoam = 1.6`, `waterMaxAlpha = 1.3`) untouched in `dev.32`** until owner playtesting evaluates the restored scale.
- **Defer distant water-bed quantization shimmer mitigation to TODO** (owner-directed after playtesting `dev.32`).

## Traps

- **G331 reversal (`fogandlight.fsh` recursive include uploads live `zNear`/`zFar` to mod shaders too):** `ShaderRegistry.InsertIncludedFile` recursively populates `program.includes`, so `ShaderProgramBase.Use()` automatically uploads live `ZNear`/`ZFar` to every mod shader that includes `fogandlight.fsh` (`lodterrain*`, `lodwater*`, `lodsilhouette`), not just vanilla shaders. Separate `vhZNear`/`vhZFar` uniforms are unnecessary.
- **G517 (Restoring vanilla 3,000-block murk/foam scale exposes `D24` depth-buffer quantization shimmer on distant/angled water beds):** Standard perspective depth resolution degrades as `e² / (n · 2²⁴)` (`~0.6` blocks at 1,000 m, `~2.4` blocks at 2,000 m). Previously the 3–11× far-plane stretch hid those steps; at true vanilla scale (`1.28`-block foam / `8.57`-block murk) quantized bed depths can flip bright/shimmer at certain angles and distances (predicted in GPU probe and confirmed by owner in `dev.32`).
- **G518 (`ShaderProgramBase.HasUniform` checks dictionary membership, not active GL location `>= 0`, and `(PassName, Oit)` keying evicts earlier `standard`/`entityanimated` instances):** Optimized-out uniforms stay in `uniformLocations` with `-1`, so checking `HasUniform` alone runs redundant per-use work on sky shaders; tracking water-only uniform binds in a `ConditionalWeakTable<ShaderProgramBase, object>` gated on `uniformLocations.TryGetValue(...) && loc >= 0` covers every live instance without evicting earlier same-name programs or touching stripped sky shaders.

## Flagged and unverified

- **Judgement calls awaiting human review:**
  - Mitigation strategy for the owner-observed bright/shimmering water beds at certain angles (`TODO`, Session 164): whether to apply a distance-aware quantization floor/fade on cached murk/foam, increase near-plane precision, or investigate grazing-angle `liquidDepth` / `fdepth - ldepth` clamping once exact angles/distances are captured.
  - Whether existing `waterShoreFoam = 1.0` / `waterFoam = 1.6` / `waterMaxAlpha = 1.3` need any retuning now that vanilla depth scale is restored.
- **Claims lacking full runtime verification:**
  - `0.5.5-dev.32` has not yet been tested on NVIDIA (RTX 3060 Ti) or with waterfalls / stacked-liquid edge cases under the restored `~0.429`-block `chunkliquid.fsh:85–86` discard threshold.
  - Non-blocking code-review follow-ups from Opus/Astra remain unimplemented: shadow-only compile retry when a combined shadow+water patch fails to compile (`VanillaShadowShaderPatcher.cs:359`), and extracting the production 5-tap `vhShoreGap` snippet directly in `scripts/vanilla-shadow-check.py` instead of an inline copy.
