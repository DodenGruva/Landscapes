# Session 131 — Unified world-shader shadows, cached 3D LOD shadow map, and dense-forest optimization

**Date:** `2026-11-21`
**Branch/commit:** `main`, dev.52 `35054c6`, dev.53 `5a09085`, dev.54 `fc6911b`, dev.55 `cabdb7a`
**Mod version:** `0.5.3-dev.55`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and investigation

Session 130 ended with terrain shadows on vanilla terrain still unresolved after seven iterations of the opaque-0.375
full-screen multiplicative overlay (`lodvanillashadow.vsh/.fsh`, dev.45–dev.51), and the owner also noted dissatisfaction
with the inaccurate 2-block tree-blob shadows on cached terrain. He asked for the best visual and performance solution,
explicitly permitting in-memory modification of vanilla world shaders where appropriate.

Inspection of the game's real shader sources (`fogandlight.fsh`, `fogandlight.vsh`, `shadowcoords.vsh` — zero diff lines
between 1.22.0 and 1.22.7) showed that all seven world shaders (`chunkopaque`, `chunktopsoil`, `chunktransparent`,
`chunkliquid`, `entityanimated` opaque+OIT, `instanced`, `standard`) compute shadow darkening inside
`getBrightnessFromShadowMap()` and combine it with face shading via `min(b, nb)` before block light, daylight boost, and
atmospheric fog. A post-pass multiplying the finished framebuffer unavoidably double-darkened side faces, overlapping
shadows, torches, and fog.

## Work narrative

### 1. Unified vanilla world-shader shadows (dev.52)

`VanillaShadowShaderPatcher` hooks `ShaderRegistry.LoadShaderProgram`, `ShaderProgram.Compile`, and `ShaderProgramBase.Use`
with fail-open compile recovery (restoring untouched originals on any error). All seven target world shaders are rewritten
in memory using pure ASCII GLSL to inject distant hill shadows and projected cloud shadows directly inside
`getBrightnessFromShadowMap()` using `min()`. The retired full-screen overlay shaders (`lodvanillashadow.vsh/.fsh`) were
deleted.

To eliminate the seam brightness step between vanilla and cached LOD terrain:
- `LodSteadyFogColour.LocalWeatherDimming` and `RemainingCloudDepth` subtract local weather ambient dimming from per-pixel
  cloud shadows on both vanilla terrain and LOD terrain at the seam (`vhSteady == 0`), ramping smoothly to full steady
  distant cloud depth across `vhSteadySpan`.
- Both vanilla and cached LOD terrain share `vhSeamTerrainShadow` at the handoff, ramping on LOD across `vhSteadySpan` to
  the full distant terrain-shadow dial.
- `VanillaCloudProjectionReady` and cached `projectedCloudOriginX/Z/Level/TileSize` ensure OIT `0.37` vanilla water and
  glass read the fresh OIT `0.35` cloud projection.
- `.dlclouds vanillashadows on|off` and three-color `.dlclouds shadowsplit on|off` (blue = vanilla shadow map, red = distant
  hills/outer shadows, green = clouds) remain available as session diagnostics.

An isolated sandbox test (`dev52-shadow-check`, RX 9070 XT at 2560x1440, overcast valley/ridge route) confirmed all 8 live
vanilla world shader variants patched with zero GL/shader errors, ~252–306 FPS, and the valley seam brightness step fell
from 66.0 vs 59.0 luma (`valley-off`) to 61.7 vs 59.0 (`valley-on`) with no double-darkening.

### 2. Cached 2048x2048 3D LOD shadow map (dev.53)

To replace the blobby 2-block fine height map (`fineShadowHeights`) in normal play, `LodShadowMap` renders a cached,
world-texel-snapped `2048x2048` orthographic depth shadow map (`lodshadowmap.vsh/.fsh`, `DepthComponent24`, hardware
`CompareRefToTexture`) directly from the resident packed GPU terrain arenas (`LodGpuGeometryMirror` + dedicated
`LodGpuIndirectDrawer`). It draws solid faces and flat leaf canopy planes while skipping markers, flowers, and crossed
reed sheets. Both cached LOD terrain (`LodTerrainSamplerLayout.LodShadowMap = 25`) and outer vanilla terrain outside
vanilla's shadow map sample the same 3D shadow map with rotated hardware PCF, while coarse 8-block height-map casters hand
off smoothly outside the 3D fade ring. The 2-block fine height map stays only as fallback when the sun drops below
`MinSunY` (0.03).

An isolated sandbox test (`dev53-shadow-check`) confirmed `lodshadowmap` compiled and built live with zero errors at
303–317 FPS median, and caught a seam mismatch when `ChunkMask` is off and `FarCloudsShadowSeamFade > 0`: LOD multiplies
`SeamFade` by `bandWeight` (0 when inactive), whereas vanilla applied `1 - SeamFade` unconditionally (G372).

### 3. Sampler-unit collision fix on `chunkopaque` and seam fade parity (dev.54)

Owner play-testing on dev.53 (screenshots and a ReLive clip) showed crisp 3D pine-branch shadows on LOD sand and 300–499
FPS, but exposed a sharp chunk-aligned dark shadow across vanilla gravel and sand (`chunkopaque` pass 0) that vanished on
adjacent grass (`chunktopsoil`), bushes/flowers (`chunkopaque` second pass), and LOD terrain.

Decompiling the seven `ShaderProgram*` classes and `ChunkRenderer.RenderOpaque` via `ilspycmd` proved the cause (G371):
injecting five samplers inside `fogandlight.fsh` assigned them units `4..8` and shifted `glow`/`sky`/`liquidDepth` on
`chunkopaque` out of their hardcoded C# property units (`4`, `5`, `6`). Three lines after `chunkopaque.Use()`,
`ChunkRenderer.RenderOpaque` executed `chunkopaque.LiquidDepth2D = ...`, binding the dry liquid depth buffer (`1.0`) to
hardcoded unit `6` — overwriting `vhShadowHeights` and turning the entire sky into a 4,096-block phantom wall on pass-0
opaque blocks only.

Dev.54 restores all engine samplers in `program.textureLocations` to their exact unpatched sequential slots (`0..N-1`)
immediately after `ShaderProgram.Compile()`, places our five injected samplers on dedicated high units `10..14`, gates
vanilla `SeamFade` by `SeamBandOwnsPixels` (G372), and widens `DirtyRefreshIntervalMs` from 250 ms to 500 ms.

Owner verdict on dev.54: **"It all looks great!"** — while noting a heavy FPS hit in dense forests.

### 4. Dense-forest GPU and `vh:prepare` optimization (dev.55)

Inspecting the owner's live dev.54 `client-main.log` and `client-debug.log` isolated both halves of the forest slowdown:
1. **Steady-state GPU load in dense forests (341 FPS / 2.7 ms plains -> 151 FPS / 7.2 ms dense forest, `end` 70/90 in
   slowest 1%):**
   - In `chunkopaque.fsh`, `getBrightnessFromShadowMap()` runs before the alpha-test `discard`, forcing 50–70% transparent
     leaf-cutout pixels stacked 5–10 layers deep through 18 vanilla PCF taps plus our world shadows before discarding them
     (G374). Dev.55 injects an identical early alpha-test `discard` before `getBrightnessFromShadowMap()` (under
     `#if NORMALVIEW == 0`) on `chunkopaque.fsh` only.
   - On LOD terrain, overlapping leaf sheets (`vhFaceAxis >= 4`) and distant ground (`> 280` blocks) switch from 4-tap PCF
     to 1-tap hardware bilinear PCF (4x fewer depth reads on foliage while keeping 4-tap PCF on near solid surfaces).
   - Both coarse height-map marches drop from 12 steps (`*= 1.45`) to 9 steps (`*= 1.67`, same ~730-block reach), and LOD
     jumps `vhAlong` past `vhLodShadowFade.x - vhBoxDist` in O(1) when the 3D shadow map is active.
2. **Periodic `vh:prepare` spikes (+4.5 to +15.8 ms on 40–114 frames/min, even with `moved 0 blocks`):**
   - `GL.GetError()` ran on every shadow-map build, forcing a synchronous CPU/GPU pipeline flush inside `PrepareFrame()`
     (G373). Dev.55 checks `GL.GetError()` only on the initial build (`LodShadowMapBuilds == 0`).
   - `SunDotThreshold` widened from `0.18 deg` (~1.4 s) to `0.5 deg` (~4 s), cutting stationary rebuilds by 3x.
   - `lodshadowmap.vsh` now skips bottom faces (`vhFace == 1u`) and sun-backfacing walls (~50% fewer solid quads).
   - The 3D shadow box tightened from 640 to 512 half-extent (25% sharper 0.50-block texels, 36% less area; fade 400..480)
     with distance-tiered casters: L0 within 320 blocks and 2-block L1 preferred from 320..608 blocks (L0 fallback if L1 is
     not resident).

---

## Delivered

- Four local source checkpoints (`35054c6`, `5a09085`, `fc6911b`, `cabdb7a`), each built in Release on 1.22.7 with 0
  warnings / 0 errors, harness-tested on both 1.22.0 and 1.22.7 (28,261 assertions, 0 failures at dev.55; all 16 real
  patched shaders and 12 GPU fixtures passing in `scripts/vanilla-shadow-check.py` on both installs; `rain-curtain-check.py
  --volume` passing on 1.22.7), packaged, and copy-installed to both local Mods folders:
  - `0.5.3-dev.52` (`35054c6`): SHA-256 `631E50CAF244DA56E9189C00F8877F18F2F6AFF603D307A17C6CE94566BDC751` (sandbox integration-tested).
  - `0.5.3-dev.53` (`5a09085`): SHA-256 `EF6D054D7D0E957E1E7C49064EF5754E176E541FF7F10403EF9A142BE00C74F4` (sandbox + owner-played).
  - `0.5.3-dev.54` (`fc6911b`): SHA-256 `6C5807F98030FEE6936634F8D5250705A95EB1E1E00F090DBDC89175B70C652F` (owner-played: "It all looks great!").
  - `0.5.3-dev.55` (`cabdb7a`): SHA-256 `438D27B65CF70379F828A491769CF6E54E6B4DB30FC365C86A7B29750D85C46C` (built & harness-tested; unplayed).
- New source/shader files: `VanillaShadowShaderPatcher.cs`, `LodShadowMap.cs`, `LodTerrainRenderer.LodShadowMap.cs`,
  `lodshadowmap.vsh`, `lodshadowmap.fsh`.
- Retired files: `lodvanillashadow.vsh`, `lodvanillashadow.fsh`.
- Terrain sampler unit 25 (`vhLodShadowMap`) added to `LodTerrainSamplerLayout`; vanilla world shaders reserve dedicated
  high units `10..14`.
- Protocol, blob, schema (`1 / 4 / 6`) and saved client config keys are unchanged.

## Decisions

- **Decision 96 — Unified shadows inside vanilla world shaders (`dev.52`, `dev.54`):** Inject distant hill shadows, 3D LOD
  outer shadows, and projected cloud shadows directly inside Vintage Story's seven world shaders'
  `getBrightnessFromShadowMap()` via `min()`, retiring the opaque-0.375 full-screen multiplicative overlay. Unify seam
  terrain shadow strength and local weather ambient dimming across vanilla and cached LOD terrain. Rejected: continuing
  with the full-screen post-pass (unavoidable double-darkening of side faces, torches, and fog).
- **Decision 97 — Cached 3D LOD shadow map (`dev.53`, `dev.55`):** Render a world-texel-snapped `2048x2048` sun-space
  shadow map directly from the resident packed GPU terrain arenas (L0 up to 320 blocks, L1 preferred 320..608 blocks,
  sun-backface culled) and sample it on both cached LOD terrain and outer vanilla terrain, replacing the 2-block fine
  height-map blobs in normal play while keeping the fine height map as fallback below `MinSunY`. Rejected: per-frame
  shadow-map rebuilds, injecting LOD geometry into vanilla's own shadow pass, or retaining 2-block canopy blobs as primary.

## Traps

- **G371:** Engine world shader C# properties hardcode texture units (`chunkopaque.LiquidDepth2D = 6`, `Sky2D = 5`,
  `Glow2D = 4`), so injecting samplers into `fogandlight.fsh` shifts engine units and lets `LiquidDepth2D` overwrite
  `vhShadowHeights` with dry depth `1.0`. Restore engine samplers to `0..N-1` after `Compile()` and put injected samplers
  on dedicated high units `10..14`.
- **G372:** `FarCloudsShadowSeamFade` on LOD multiplies by `bandWeight` (0 when the seam band is off); applying
  `1 - SeamFade` unconditionally on vanilla halves vanilla cloud shadows when `ChunkMask` is off. Gate vanilla `SeamFade`
  by `SeamBandOwnsPixels`.
- **G373:** Calling `GL.GetError()` after every shadow-map build stalls the CPU/GPU pipeline inside `vh:prepare` (+4.5 to
  +15.8 ms), and a `0.18 deg` sun threshold rebuilds every ~1.4 s even when stationary. Check `GL.GetError()` only on the
  initial build and use a `0.5 deg` sun threshold.
- **G374:** In `chunkopaque.fsh`, `getBrightnessFromShadowMap()` runs before alpha-test `discard`, running full shadow
  math on 50–70% transparent leaf-cutout pixels; discarding cutout pixels upfront under `#if NORMALVIEW == 0` is visually
  identical and avoids wasted forest fragment work.

## Flagged and unverified

- **Judgement calls awaiting human review:** None blocking; dev.54 visuals were accepted by the owner ("It all looks great!").
- **Unverified claims:**
  - `0.5.3-dev.55` is built and harness-tested only (unplayed): dense-forest steady-state FPS recovery, `vh:prepare` 1% low
    elimination, L0->L1 outer shadow-caster transition at 320 blocks, and early alpha-discard parity on `chunkopaque` await
    in-game verification.
  - Low-sun (sunrise/sunset) handoff between the 3D shadow map and fine/coarse height maps across the seam, plus behavior on
    an NVIDIA GPU, remain open.
