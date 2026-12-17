# Doden's Landscapes — completed development work

> Tier 3: append-only completion history moved out of `dev/TODO.md`. Released player-visible behavior also belongs in `CHANGELOG.md`.

## 2026-12-16..17 — Distant Anti-Aliasing Overhaul M0–M6: AMD FP16 rounding, moving Moiré elimination, strafing snow retention, and default promotion (`0.5.5-dev.26`–`0.5.5-dev.31`)

- **Offline OpenGL verification harness, transactional commit & AMD RDNA4 FP16 rounding (`0.5.5-dev.26`, `a7bac77`, decision 181, G510–G513):** Built `scripts/taa-check.py` (production `lodtaaresolve`/`lodtaacomposite`, real `D24` depth + `beforeDepth`, `RGBA16F` history, `0/48` pinned baseline parity), `scripts/taa-frame-report.py` (`14/14`), bench `@` post-settle triggers + `-StopHold`, atomic `LodTaaCommitState` (draw + restore), tight GPU spans (`HitchLodTaaCopy` + inner `HitchLodTaa`), CPU-only adaptive schedule, and bit-exact GLSL 3.30 `RoundHalfRgb` eliminating AMD RDNA4 `RGBA16F` truncation latching (`+4.0 µs` p95 on RX 9070 XT, 4% of `+100 µs` budget in isolated 6-leg Release benchmark). [Session 162](../sessions/SESSION_162.md)
- **Moving snow-staircase Moiré elimination, strafing snow retention & M6 default promotion (`0.5.5-dev.27`–`0.5.5-dev.31`, `4ceebe8`–`671b1f9`, decision 182, G514–G516):** Added hardware-rasterized 3D staircase `--suite moire` (5 fidelity gates), rotation-aware clipping (`dev.27`, cutting pitch Moiré ripple `-69%` to `-75%` and snow erasure `-26.3 → -0.2/255`), projective parallax + 2×2 Catmull-Rom anti-ringing + per-axis hysteretic motion nudge (`dev.28`, cutting forward-travel Moiré `-68%`), and contiguous 1-px slope-aware reciprocal-depth disocclusion probes (`dev.29`, `flags = 31`, `lodtaaresolve.fsh` SHA-256[:16] `27935400ee157591`, cutting strafing snow loss `-36.7 → -0.3/255` while holding all 9 thin-pole/wide-ridge cached-occluder trails `<= 0.25/255` vs `76.5/255` flipped negative control and 3.5° grazing vertical flight `-15.3 → -3.5/255`). Owner accepted `adaptive-probe-120` (*"NAILED IT! Stellar job! This is just about 100% perfect."*) at `0.70 / 0.35` sharpen (`dev.30`), observed FPS *"essentially identical to the current tlaa setting"*, and waived the isolated GPU benchmark. Promoted `adaptive-probe-120 @ 0.70/0.35` to default in `0.5.5-dev.31` (`671b1f9`) with byte-identical shaders, live 6-dial pass-through (`Blend = 0.92`, `Sharpen = 0.70`, `Nudge = 1.00`), explicit `NarrowX`/`NarrowY` latches (G516), one-time `TaaModel = 2` config migration preserving custom values and explicit zeroes, trimmed `.dltaa compare [current|legacy|clear]`, and VTML-safe slider tips (`111,938` assertions, `0` failures on `1.22.0` & `1.22.7`; unanimous Opus 5.5 + Astra 6.3 `[APPROVE]`). [Session 163](../sessions/SESSION_163.md)

## 2026-12-11 — Fix NVIDIA `GL_INVALID_OPERATION` sampler-unit crash and isolate pass-entry GL error checks (0.5.4-dev.66)

- **Link-time sampler unit seeding & gated outer-pass GL error isolation (`0.5.4-dev.66`, `39b7f6d`, decision 161, G479–G480):** Fixed the NVIDIA `GL_INVALID_OPERATION (program texture usage)` flood introduced in `dev.57` (when built-in shader re-registrations evicted `ShaderPrograms.Standard` and other programs from `VanillaShadowShaderPatcher`'s `(PassName, Oit)` hook, leaving `sampler2DArray vhHorizonShadowMap` on unit `0` beside `sampler2D tex`) by seeding all 6 injected shadow samplers (`10..15`) at link time for every patched program and always assigning `vhNoiseLut3d` (`sampler3D`) to unit `28`. Isolated checked mod render passes from foreign GL errors via zero-alloc `LodGlErrorIsolation.DrainPending` gated by `IsWarmingUp`, `WillCheckErrors(..., withCull, twoPass)`, and pure-CPU `PrepareWaterIndirectCommands` inside outer `try/catch` failure handlers (zero steady-state `glGetError()` syncs, G373). Peer-designed and reviewed with ChatGPT Sol and Claude Opus (`[APPROVE]` from both); `106,630` fast checks (`0` failures) and `scripts/vanilla-shadow-check.py` (25 patched shader variants + unseeded negative control) passed on `1.22.0` & `1.22.7`. Owner-verified live on NVIDIA RTX 3060 Ti (driver `621.01`, VS `1.22.7`, GL Debug Mode ON, including `.reload shaders`: `0` `GL_INVALID_OPERATION` down from `11,901`, `0` errors/fallbacks, **115–134 FPS** at 8,192-block reach; *"It seemed to run fine. Everything looked good."*). [Session 155](../sessions/SESSION_155.md)

## 2026-12-09..11 — Steady low-sun tree shadows, organic falling rain tufts, darkened rain clouds, and sunlit storm tops (0.5.4-dev.61–dev.65)

- **Steady low-sun 3D tree shadows (`0.5.4-dev.61`, `47cbb8b`, decision 158, G474):** Tagged standing textured tree/bush leaf diagonals with bit 12 (`LodPackedQuadFormat`, `LodMesher`) rendered as camera-independent vertical depth quads in `lodshadowmap.vsh`, locked baked sun direction on dirty and recenter rebuilds (`LodShadowMapMath.ChooseBuildSun`, `HorizonSunDiscMath`, `SunLocked` in `.dlshadows probe`), and cleaned up 5 test-fixture warnings. Owner confirmed shadows steady in play (*"Yup, everything was fine"*); `.dlframe 10 gpu` dense forest + rain `187.6 FPS` (`0.001 ms/frame` amortized 3D shadow rebuild). [Session 154](../sessions/SESSION_154.md)
- **Steady sky-wind rain slant, organic falling tufts, eddies, and broad-shaft weaving (`0.5.4-dev.62`–`dev.63`, `db3719a`, `108cb75`, decision 159, G475–G476):** Replaced `CurrentWindSpeedClient` (synthetic 3-term foliage wobble) with unsheltered `BlockAccessor.GetWindSpeedAt` + slant smoothing (`StepRainSlant`, `tau = 4.0 s`), added isotropic 4×-stretched `rainFoldNoise.b` falling tufts (`max(0, lod - 2)`), frame-by-frame phase accumulators (`StepRainAnimation`), livelier `19 s / 14.2 s` eddies, zero-extra-fetch interior broad-shaft weaving (`wetCover > 0.95 && below > 24`, coherent `sw`), and 2-column Developer > Clouds dials (`Rain tufts` 65%, `Rain tuft fall` 48 b/s, `Rain tuft bend` 150%, `Rain eddy speed` 100%, `Rain shaft weave` 50%). Owner-tested on RX 9070 XT (`dev.62` `.dlframe 10 gpu`: `208.8 FPS`, `dl:ordered-weather = 0.596 ms`). [Session 154](../sessions/SESSION_154.md)
- **Darkened rain/hail clouds without double-darkening rain, sunlit storm tops, and organic rain-correlated storm clouds (`0.5.4-dev.64`–`dev.65`, `c1eb9d0`, `9f9573a`, decision 160, G477–G478):** Widened `StormDarkening` to `0..125%` (`75%` max rain/hail dimming at `100%`, `18%..22.5%` snow) with dual-track tile easing (`TextureDataBuffer2.g` -> optional `cloudmap.fsh` patch -> packed pre-fog `deltaRGB` in `tile.g`, unpacked in `lodprecipitationbody.fsh` with zero extra precipitation uniforms/fetches), added optical-mean vertical cloud-top lighting in ordered weather, `VH_CLOUDS_ONLY`, and independently patched vanilla `cloudvolumetric.fsh` (`RainLiftPublished()` gate + `d.y` NaN guard) so storm undersides stay dark while upper sides and tops recover sunlit light, replaced `RainClouds` abrupt onset floors with smooth zero-slope curves, proportional lift, smooth thin-sky drizzle floor (`smax`), bilinear 4-corner rims + lip tiles, and cloud-parcel-keyed wind-drifting noise (`centre + gridOffset - WindTileOffset`), plus `.dlclouds` lift status, clean-buffer `Fill` skip, and reload-safe history. Owner-verified on RX 9070 XT (*"Looks good."*). [Session 154](../sessions/SESSION_154.md)

## 2026-12-08..09 — Low-sun shadows, square sun-disc penumbra, localized rain decoupling, and `.dlshadows` (0.5.4-dev.55–dev.60)

- **Low-sun drop shadows, smooth emergence, and sunrise tree/small-object parity (`0.5.4-dev.55`, `dev.56`, `dev.60`, `c27a2d4`, `962980f`, `d5efa88`, decision 155, G470, G473):** Added `LowSunShadowMath` (`EmergenceRamp` over `-2.25°..+1.5°` on `ApparentSunY`, `+1.5°` shadow-sun clamp, `-3°..-2.25°` direction lead-in, Developer > Shadows `LowSunShadows` dial default `80%`), pass-scoped `AmbientManager.DropShadowIntensity` hold (`0.02`) and isolated calendar swap across vanilla shadow cascades with 3-state `vhLowSunFloor` stale-cascade guard, separate `vhShadowSunPos`/`vhFarShadowFade` uniforms, continuous `1.72°` missing-horizon fallback, exact `dev.54` parity when off/0%, `Lod3dShadowSun` + `vhLowSun3d` closing the sunrise `1.5°–4.5°` 3D/fine tree shadow dead zone, and zero-allocation `.dlshadows probe`. Owner-played `dev.60` on RX 9070 XT (*"It looked good, mostly."*). [Session 153](../sessions/SESSION_153.md)
- **Two-blocker `(H, d)` Horizon Mountain Shadow Map, square sun-disc penumbra, and `.dlshadows` (`0.5.4-dev.57`–`dev.58`, `b23aef8`, `7afb0c8`, decision 156, G471):** Migrated all shadow chat commands from `.dlclouds` to `.dlshadows` (with redirect and updated tooltips) and replaced `dev.57`'s 4-knot bake with a compact single-layer `1024×1024` `RGBA16` two-blocker `(H1, d1, H2, d2) / 4096` horizon representation (`HorizonSunDiscMath`, `lodhorizonshadow.fsh`) with analytical level `2.5°` square sun-disc transmittance matching `sun.png` core (`SunDiscSoftnessDeg` slider `0..3.5°`, zero rebakes on elevation/slider changes, `UniformRadiusDeg` locked decode mode, exact `dev.56` `r = 0` parity). [Session 153](../sessions/SESSION_153.md)
- **Localized rain lighting & shadow decoupling with Far Clouds on (`0.5.4-dev.59`, `aa2254f`, decision 157, G472):** Kept daytime vanilla shadow passes live during camera-local rain whenever Far Clouds steady-weather lighting is active (even with Low-Sun Shadows off/0%), holding only `DropShadowIntensity` across shadow cascades while subtracting `serverambient` fog, unifying dawn/dusk steady-weather restoration and cloud shadow fade on `EmergenceRamp`, and capping cloud-covered rain pixels with `vhCloudWeatherLoss`. [Session 153](../sessions/SESSION_153.md)

## 2026-12-06 — Cave lightning sky-light gating and two-wave CPU optimization (0.5.4-dev.51–dev.54)

- **Cave lightning sky-light gating (`0.5.4-dev.51`, `0b91e26`, decision 152, G464):** Gated `vhGroundFlash` by squared sky exposure after `dFdx`/`dFdy` with a hue-preserving albedo peak cap (eliminating 24–30× cave torch blowout) and `UpdatePlayerSkyExposure` scaling for `SceneBrightness`/`FogBrightness`. Owner-verified in game (*"lightning looks good now"*). [Session 151](../sessions/SESSION_151.md)
- **Wave 1 opaque & water CPU optimization (`0.5.4-dev.52`, `72f536a`, decision 153, G465–G466):** Per-section `LodGpuIndirectBuilder` encoding, `OpaqueClassifyContext` hoisting, zero-alloc `LodWaterDrawCache`, `#define VH_WATER_DEPTH 1` lean water-depth uniforms (`74 -> 39` active uniforms on AMD), and capture-gated CPU sub-timers + `.dlframe` `waterDiagnostics`. Lifted RX 9070 XT CPU-bound FPS by **+19–23%** (`305 → 364 FPS` surface, `322 → 396 FPS` cave). [Session 151](../sessions/SESSION_151.md)
- **Wave 2 page-grouped indirect water, wave-reach oceanity gating, and opaque collect caching (`0.5.4-dev.53`–`dev.54`, `7056d5c`, `997710b`, decision 154, G467–G469):** Moved cached water depth and OIT onto a single-region expanded `LodGpuGeometryMirror` (`16/8 MiB` pages, `preserveOrder: false`, collapsing `~380` draws/pass and `dev.53`'s `121–131` streamed batches down to **2 batches/pass**), gated `SectionOceanity` to exact wave reach (`1.22–1.38M` misses -> `0`), cached opaque mask/seam, open-edge, and `liveMeshStats` lookups, and surfaced the batch/oceanity summary directly in `.dlwater`. Owner confirmed visual parity (*"Water looks the same"*) and paired `.dlframe 10 gpu` cut `vh:water:draw` **-72–75%**, `vh:waterdepth:draw` **-54–60%**, `vh:lod opaque:collect` **-31–36%**, and total `vh:*` CPU **-26–28%** (`1.056 → 0.765 ms`, cave **411 FPS** even with vanilla shadows active). [Session 152](../sessions/SESSION_152.md)

## 2026-12-03 — The game's shader table guarded (0.5.4-dev.27)

- A player's crash from the game's 100-name shader table (`dev/PLAYER_REPORTS.md`, item 1), earlier dropped by the owner as unguarded: the table now grows before any mod's registration overflows it (decision 133, G434, [Session 146](../sessions/SESSION_146.md)). Not reproduced in game with a real shader-heavy mod list.

## 2026-12-03 — Glacier checks and kapok leaves cleared by the owner

- The dev.23 glacier checks (slab steps, the vanilla ice edge, coarse glaciers, low sun) and the remaining dev.21 brightness gap: owner, 2026-12-03, "it all looked good"; he raises it again if it needs work. [Session 146](../sessions/SESSION_146.md)
- Kapok leaves reported grey/purple at distance after 0.5.2 (2026-11-06): owner, 2026-12-03, they render properly. Never investigated; nothing changed.

## 2026-12-02 — Raised minbrightness at night (0.5.4-dev.22)

- Session 120's unplayed brightness floor was played at a raised `minbrightness` and found cyan beside vanilla's grey (GitHub issue 2). Replaced by `applyLight`'s closed form with the level-0 grey (decision 128, G311 rewritten); owner: "Minbrightness matches great." [Session 146](../sessions/SESSION_146.md)

## 2026-12-02 — Multi-phase performance overhaul, native `libzstd` storage v5, rain-ring & upper-mountain shadow fixes (0.5.4-dev.1–dev.19)

- **Phase 1 CPU, VRAM, GL & storage concurrency (`0.5.4-dev.1`–`dev.7`, decision 122):** Fixed vertical-face Z-fighting on vanilla range entry (`dev.1`, `8d1ceac`), retired dead expanded `MeshRef` and flat-packed duplicate GPU streams (~6.8× less geometry VRAM per mesh), pooled `ClusteredPacked` staging buffers for zero-copy GL uploads, stripped redundant steady-frame `GL.Get*` readbacks/queries, skipped zero-apron Farseer scans/remeshes, released SQLite `transactionLock` during section decompression (`DeleteSectionIfMatching`), and removed dead cave-culling buffers. Live RTX 3060 Ti A/B (`0.5.3` vs `dev.7`–`dev.11`): stationary 1% low `57–61 -> 70 -> 119–134 FPS`, flying `145/48 -> 162–166/53–54 FPS`.
- **VTML chat-freeze fix (`0.5.4-dev.8`, `94f1ca9`, G417):** Replaced `<...>` placeholders with `[...]`, added `EscapeChatVtml`, escaped bare `>` in VTML tooltips, shortened bare `.dlset` chat reply to 1 line, and added full-source `VtmlParser.Tokenize` verification in `StaticAssetChecks`. Live-verified on RTX 3060 Ti.
- **Phase 3 native `libzstd` SoA delta blob format 5 & `0.5.3` assist transcoding (`0.5.4-dev.11`, `5780e22`, decision 121, G419–G420):** Reused Vintage Story's bundled `Lib/libzstd.dll` via `Vintagestory.Common.Convert.ZstdNative` with semaphore-bounded pooled native contexts and strict RFC 8878 single-frame validation. Offline 1,000-section real-cache benchmark: 1,000/1,000 lossless, `69.45 -> 37.85 MiB` (`45.5%` smaller), `5.90×` faster encode, `4.71×` faster decode. Preserved `SchemaVersion = "6"` for mixed v4+v5 caches and added `AssistHello.MaxBlobFormat` (field 7) with background v5->v4 transcoding. Live-verified on RTX 3060 Ti.
- **Phase 2 & 4 GPU/hitch/rain/shadow polish (`0.5.4-dev.9`–`dev.10`, `dev.12`–`dev.19`, decisions 123–125, G418, G421–G423):** Measured Early-Z on RTX 3060 Ti (`dev.9`, `0.0%` delta on driver 621.01); added lattice-snapped ordered-weather `weatherGroups` skipping (`.dlclouds groupskip [auto|on|off]`, `[0.0]` OIT delta); added incremental readiness-mask resync, 1-frame shadow stagger, zero-LOH block table, bucketed 4-spare seam-fog texture pool, flat `byte[]` seam mask (`vh:prepare:farseer:mask` 0 slow frames on RX 9070 XT), and zero-allocation top-down `SelectSections<TSink>` 3D shadow map quadtree selection; refined the deterministic rain lattice to `10.0*k + 0.25*k^2` (`s < 144`, owner-verified on RX 9070 XT: *"The circles are gone from the rain areas. It looks good."* at `+0.11 ms`); and fixed upper-mountain shadow loss past `400..480 m` via dual-channel `RG16` Horizon Shadow Map (`R` biased `t >= 48`, `G` unbiased `t >= 8`), unified `(G - (y + 0.5)) / 3.0` ramp, and far away-wall self-shadowing (`vhWallShadow`, owner-verified on RX 9070 XT: *"Excellent. Shadows look good now."*). See [Session 144](../sessions/SESSION_144.md).

## 2026-11-24 — Shadow face contrast, Developer > Shadows tab, settings scale polish, and 0.5.3 release (0.5.3-dev.109–0.5.3)

- Added overhead sky-dome shadow face contrast inside cloud and mountain/terrain shadows identically in cached LOD and
  all patched vanilla world shaders (keeping block tops brighter than walls and subtly separating N/S from E/W walls,
  sunlit surfaces untouched, terrain-shadow early-out guarded per G415, decision 120), with a live **Shadow face
  contrast** dial (default `65%`, `.dlclouds shadowcontrast`) on a new **`Developer > Shadows`** sub-tab (`.dlconfig
  shadows`) that separates shadow switches and dials from `Developer > Clouds` (`0.5.3-dev.109`, `4c9c387`; owner:
  "it looks great").
- Polished the settings window (`0.5.3-dev.110`, `9901c7c`; owner: "Excellent. Looks great."): expanded the General
  threshold scale (`ScaleHeight` `170 -> 202` inside the 640-tall window) for 10-unit stems clear of the bar and 4-unit
  lane gaps, fixed the yellow/gold rain drop icon by passing explicit RGBA color to `LoadSvgWithPadding` (G416),
  normalized every threshold handle to uniform 14pt / 20-tall comma-formatted labels, shortened `Farseer look` to
  `Farseer`, and removed the bottom diagnostic text wall from `Developer > Clouds`.
- Promoted the owner-played `0.5.3-dev.110` to release **`0.5.3`** (version stamps only), verified on 1.22.0 and 1.22.7
  (`28,869` assertions, 0 failures), packaged and copy-installed to both local Mods profiles, tagged `v0.5.3`, and
  pushed. See [Session 143](../sessions/SESSION_143.md).

## 2026-11-24 — NVIDIA cached grass seasonal-row flicker fix (0.5.3-dev.108)

- Fixed an NVIDIA-only two-tone "z-fighting" shimmer on cached grass blocks (confirmed in-game via `.dltint leaves off`),
  caused by unsnapped `floor(terrainPos)` and `floor(yLevel)` in `lodsurfacecolor.fsh` after packed tinting moved to the
  fragment stage in `dev.57` (regression of G300).
- Added `vhSnapPlane()` (`1/32` slack on horizontal faces so slabs stay intact) in `lodfragmentinputs.fsh`, snapped
  rainfall height and face-aware seasonal coordinates in `lodsurfacecolor.fsh` (nearest-integer `floor(coord + 0.5)` on
  vertical walls where float32 ULP at 512k+ exceeds `1/32`, G414), snapped `cellY` onto 32-block planes in
  `lodownershiptest.fsh`, and added regression guards in `TerrainSamplerChecks`. Owner-verified on NVIDIA RTX 3060 Ti
  ("Excellent. That fixed it."). See [Session 142](../sessions/SESSION_142.md).

## 2026-11-23 — Two-pass temporal HZB occlusion culling, pure-solid L1+ shaders, and water-murk junction fix (0.5.3-dev.93–dev.95)

- Solved Session 136's ~1 ms opaque LOD jump in mountain-occlusion views. Replaced the fixed 512-block two-pyramid split
  with single-pyramid two-pass temporal HZB culling (default on, `.dlhzb twopass on|off`, zero CPU readbacks, same-frame
  Pass 2 disocclusion rescue), split interior L1+ packed batches onto zero-`discard` pure-solid depth and color shaders
  (`lodterrainpackedsoliddepth`, `lodterrainpackedsolid`), switched water/climate/weather bilinear lookups to 1-tap
  hardware filtering via reusable OpenGL sampler objects plus dry-pixel murk early-out and L1+ frost-noise skip, skipped
  unused legacy shader uploads on packed frames, and added `.dlframe` opaque sub-pass spans (dev.93, decision 113).
- Fixed dev.93's all-murk terrain bug where Pass 1 omitted `BindExactWaterDepth` while `VanillaShadowShaderPatcher` bound
  `vhCloudShadowBounds` on unit 10 (dev.94, G402), and healed the braided vanilla-to-LOD water-junction murk seam by
  sampling combined repaired `liquidDepth` whenever the 2x2 vanilla water footprint is `< 1.0` (dev.95, decision 114, G403;
  owner: "Excellent. That's all fixed.").
- Paired three-scene `.dlframe 10 gpu` captures on RX 9070 XT (`1920x1080`) showed `vh:lod opaque` dropping `-14.2%`
  (`2.082 -> 1.787 ms`, `+18 FPS`), `-15.1%` (`2.380 -> 2.020 ms`, `+23 FPS`), and `-27.0%` (`2.417 -> 1.764 ms`,
  `+63 FPS`) on the mountain view. See [Session 137](../sessions/SESSION_137.md).

## 2026-11-23 — Seam fog memory, slope striations and a third off its cost (0.5.3-dev.70–dev.81)

- The fog's edge shimmer was distant anti-aliasing's nudge read through depth (G385); a reprojected memory with turning
  sample texels and no depth rejection fixed it (dev.71, decision 106; owner: "substantially better").
- Stripes up steep slopes were steps jumping the strip; the cap now uses the closing rate (dev.73, G386; owner:
  "Acceptable").
- Done from the Session 115 item "If the graphics card's share is most of it": the fog's passes are timed one by one
  (`.dlframe` sub-spans), and its cost at the owner's spot fell from 0.395 to 0.249 ms by marching half its tiles a frame
  and drawing only tiles with fog (dev.74-dev.78, decision 107, G387-G389). The step-budget probe showed the march is
  bound by its slowest rays (G388); reading ahead (dev.80) was reverted (dev.81). See
  [Session 135](../sessions/SESSION_135.md).

## 2026-11-22 — Wind-slanted organic rain curtains and volumetric weather GPU optimization (0.5.3-dev.67–dev.69)

- Distant volumetric rain leans downwind with unsheltered sky wind (`ComputeRainSlant`), wears multi-octave wavy/feathered
  edges across the 50-block edge belt, and pads 8x8 group bounds conservatively (dev.67, decision 104; owner: "Excellent!
  This looks fantastic!").
- Added hardware-linear `RGBA8` `rainLinearTexture`, deterministic quadratic march lattice (`18*k + 0.65*k^2`), below-cloud
  fast path, `lastCloudCell` caching, pre-baked mipmapped `128x32x128` `RGBA8` 3D rain curtain volume (`MakeRainCurtainNoise`),
  dedicated lightweight `lodweatherresolve` upsampling (decision 105, G383), and removed the unison vertical rain scroll
  animation (G384). Interleaved 1440p GPU benchmark: `0.584 -> 0.332 ms` (`resolve 0.218 -> 0.087 ms`, `half 0.366 -> 0.245 ms`).
  See [Session 134](../sessions/SESSION_134.md).

## 2026-11-22 — Seam band ground textures and the game's underwater light (0.5.3-dev.62–dev.66)

- Band ground samples at the game's mip level (`GroundTextureDetail`, `.dltexture ground`) and wears the game's
  per-position alternates, sand and gravel turns and mirrored grass tops, laid and placed as the game lays them (dev.62,
  decision 101, G381; owner: "I literally cannot tell where vanilla ends").
- Speckle off by default; submerged textured faces keep their slot with the water darkening in colour-word bits 12-19
  (dev.63, decision 102, G379; owner: "Looks much better.").
- The depth table copies the engine's liquid occlusion (0.67 under smooth lighting) and the water block's light level
  sky - (d - 1) (dev.64, decision 103, G380, G382); clarity 0 by default (dev.65; owner: "Outstanding!"), and a saved clarity reset to 0 once (dev.66). See
  [Session 133](../sessions/SESSION_133.md).

## 2026-11-21 — Forest Z-prepass, bare-earth peak Horizon Mountain Shadow Map, and weather-free seam lighting (0.5.3-dev.56–dev.61)

- Added a packed opaque LOD Z-prepass (`lodterrainpackeddepth`, dev.56; forest ~140 -> ~175 FPS), post-Early-Z climate/tint
  shading, and outer-L0 foliage thinning (dev.57, decision 98; owner: "Performance seems really good.").
- Replaced drifting camera-relative coarse step phases with a fixed 12-step geometric ladder and removed the camera-rotating
  `vhVanillaShadowMatrix` gate on the 3D-map path (dev.58, G375; owner: "Shadows no longer turn and rotate with the camera.").
- Added the pre-baked 1-tap `1024x1024` bare-earth peak Horizon Mountain Shadow Map (`lodhorizonshadow`, unit `26` / vanilla
  unit `15`, `0.205 ms/build`, `0 ms` steady frames), bare-earth `8x8` maximum solid terrain heights excluding leaves,
  plants, bushes, and grown tree trunks (`treeFellingGroupCode`), and near-vanilla 3D depth-skip `vhSkipZ` (dev.59–dev.60,
  decision 99, G376–G377; owner: "Excellent! Much better.").
- Unified weather lighting across patched vanilla world shaders and cached LOD terrain under per-pixel cloud shadows by
  stripping global `"weather"` ambient darkening (`WeatherFreeAmbient`) and rain-collapsed `DropShadowIntensity`
  (`SteadyShadowIntensity`) at the seam while fading vanilla shadows per pixel by `(1 - vhSunCloudBlocked)` (dev.61,
  decision 100, G378; unplayed).
- [Session 132](../sessions/SESSION_132.md) records the design, live findings, and verification; dev.61 rain-edge check and
  low-sun / NVIDIA / hitch-log checks remain in [TODO](../TODO.md).

## 2026-11-21 — Unified world-shader shadows and cached 3D LOD shadow map (0.5.3-dev.52–dev.55)

- Retired the opaque-0.375 full-screen shadow overlay (`lodvanillashadow.*`) and injected distant hill, outer 3D, and
  projected cloud shadows directly inside Vintage Story's seven world shaders' `getBrightnessFromShadowMap()` via `min()`,
  unifying seam shadow strength, local weather ambient dimming, and `SeamFade` gating across vanilla and cached terrain
  (dev.52, dev.54, decision 96, G371–G372).
- Replaced 2-block fine height-map tree blobs in normal play with a cached, world-texel-snapped `2048x2048` 3D sun-space
  shadow map rendered from the resident packed GPU arenas (`LodShadowMap`, dev.53, decision 97). Owner on dev.54: "It all
  looks great!"
- Optimized dense-forest GPU cost and `vh:prepare` rebuild spikes in dev.55 (early leaf alpha-discard on `chunkopaque`,
  1-tap hardware PCF on LOD leaf sheets and far terrain, 9-step coarse marches with O(1) inner skip, `GL.GetError()` on
  initial build only, 0.5 deg sun threshold, sun-backface culling, 512-block box with L0/L1 tiering; G373–G374).
- [Session 131](../sessions/SESSION_131.md) records the design, live findings, and verification; dev.55 forest-cost
  recheck and low-sun/NVIDIA checks remain in [TODO](../TODO.md).

## 2026-11-20 — Ground under far weather and water handoff fix (0.5.3-dev.43–dev.51)

- Added distant wet/snow/hail ground footprints from `FarRainTable` cells (dev.43, decision 94; owner: "Looks good.").
- Fixed cached water vanishing and streaking at the vanilla handoff under rain/cloud by dividing out pre-chunk revealage
  copied at OIT 0.365 (dev.44, decision 95, G366; owner: "Looks much better.").
- Built and iterated the full-screen vanilla terrain shadow pass (dev.45–dev.51, G367–G369) and OpenGL shader harness
  (`scripts/vanilla-shadow-check.py`), later superseded by world-shader injection in Session 131.
- [Session 130](../sessions/SESSION_130.md).

## 2026-11-20 — Dry-weather culling and shared cloud shadows (0.5.3-dev.39–dev.42)

- Added a cloud-only pass and selected it whenever falling weather is outside its reach. The dry pass clips view rays
  that cannot meet the cloud layer.
- Distant terrain and water share a shadow map built from the real cloud slabs. The isolated ridge benchmark recovered
  3.36 ms against the original dev.41 capture, meeting the 2.2 ms target there.
- [Session 129](../sessions/SESSION_129.md) records timings and verification. Broader weather acceptance remains in
  [TODO](../TODO.md).

## 2026-11-18..19 — Volumetric weather and profiling (0.5.3-dev.21–dev.38)

- Shared world-fixed intensity and type field, terrain-aware sampling and local vanilla comparison.
- Depth-ordered rain, snow, hail and cloud volumes, with clouds over Farseer and a player-relative vanilla handoff.
- Independent weather reach handles, saved import notice dismissal and opt-in CPU/GPU frame captures.
- Sun-ray slab tracing for cloud shadows and GPU shortcuts verified in offline storm and shadow scenes.
- [Session 128](../sessions/SESSION_128.md) records the implementation and measurements. Latest in-game acceptance remains
  in [TODO](../TODO.md).

## 2026-11-17 - Rain from its clouds, terrain shadows, steady distant light, distance haze (0.5.3-dev.13-dev.20)

- **Rain shafts** (Session 126's open item, owner: "unsatisfactory"): a grey curtain in the cloud's own colour (dev.13-dev.14),
  the owner's tone and cloud shadow depth on live dials, every setting a Developer dial (dev.15), and rain where the game
  rains from a cloud built for it, hidden by nearer clouds (dev.16, decision 86). Not yet judged after dev.15.
- **Distance haze and terrain shadows** (from the owner's reference screenshots, Session 127): terrain shadows from coarse and fine height
  maps (dev.17-dev.18, decision 87), "Looks good. Performance seems good too."; distance haze (dev.20, decision 89), unplayed.
- **Cloud shadows under the player's own cloud and on approach** (dev.14-dev.16, decision 85).
- **Distant terrain lit by the player's position, and shadows gone at a low sun** (dev.19, decision 88), "Looks very good."
- **Developer > Clouds seen on screen** (Session 126's open item), with its dials.
- Session 127 has the narrative.

## 2026-11-03 - The settings window pass, Dense Leaves and the NVIDIA stalls (0.5.2-dev.33-dev.52)

- **The cost tags relabelled** (Session 124's open item): Minimal / Low / Moderate / High from the measurements, the seam fog
  Varies (dev.33-dev.34).
- **dev.32's presets played** through dev.33-dev.52 on both of the owner's machines.
- **NVIDIA tested** (Session 123's open item): on an RTX 3060 Ti everything looked good once the read-back stalls were removed
  (dev.48-dev.49, decision 81), and the Session 79-82 water blips are solved there; Distant Lights' shaders ran.
- **Cached trees against vanilla:** Dense Leaves and rounded tile corners (dev.38-dev.39), packed with the game's atlas so
  they work on two-page installs (dev.50-dev.51, decision 80); berry bush sheets the same.
- **The preset prompt** offers Max and recommends Quality, asked again for 0.5.2 (dev.45); **Finds Stay Visible** (dev.52).
- Session 125 has the narrative.

## 2026-11-02..03 - What each setting costs, and the presets re-designated (0.5.2-dev.28-dev.32)

- **The per-setting benchmark** Session 123 designed ran in the sandbox (Session 124): `.dlset` for every window row
  (dev.28), the bench on Release with his mods and settings at view distance 32, one setting at a time from Ultra down and
  from Performance up, then Farseer against the Cache distance.
- **Distant Lights' cost**, the shore foam, the depth pass and the wider band, open since Sessions 122-123, read under
  0.05 ms in the sweep (the band 33% to 100% +0.07 in the climb).
- **Farseer's cost** was its per-frame coverage question; dev.29-dev.31 cut Farseer at reach 8,192 from about 1.3 ms to
  nothing measurable, owner-played with 0 checker differences.
- **The preset review** (Sessions 121-123) done: each proposed preset measured whole at two spots, then built in dev.32
  with Ultra renamed Max and Quality's level 0 out to 1 px (decision 79). Far Biome Colors, off by default since 0.3.195 as
  "the most expensive", measured 0.05 ms or less and is on from Balanced up; its own switch stays. The presets' geometry
  savings, once arithmetic, are replaced by measured frame times.
## 2026-10-20 - The 0.5.0 release and its ModDB page

- **Version:** the owner called the promotion; 0.4.175, his newest played build, became 0.5.0 with only
  the two version strings changed (`2826b2e`). The zip holds the same 47 files as 0.4.175 (modinfo.json
  and the version-stamped DLL differ), with LICENSE, NOTICE and THIRD-PARTY-NOTICES and no .pdb; fast
  tier 0 failures (26,377 and later 26,432 assertions on the same source); copy-installed to his Mods folder.
- **Push:** with his OK, all 40 waiting commits (0.4.143-0.5.0 and the Session 114-117 documentation)
  went to `DodenGruva/Landscapes` `main`, every author and committer his no-reply address, no
  CLAUDE.md or AGENTS.md.
- **ModDB description written** as click-to-open cards (Session 118), with real numbers on the
  testing card, pictures on ImgBB at full size, and the recommended-mods box and requirements in the
  always-open introduction.
- **Release step 4b done** (log read through a player's eyes); its findings stay open in TODO.

## 2026-10-18 - Mist down the cached terrain's wall, and a steadier fog colour (0.4.149-0.4.156)

- **Fog without Farseer seen in his own world** (Session 114's open item): it covered only the top of
  the cached terrain's wall, which runs from the lip to y = 1. A curtain now hangs over it as a
  streamed veil (decision 58), owner-played through eight builds; "Good enough" after 0.4.156.
- **Fog colour under storms and in caves:** player-local modifiers at 30% (decision 59, G284); owner:
  much better.
- **The fog's cost, first measured without Farseer:** fog off 490 FPS against 390 on, one scene.
- Session 115 has the narrative.

## 2026-10-07..13 - Doden's Landscapes: rename, licence, release preparation (0.4.136-0.4.142)

- **Stand-in fix accepted:** the owner played 0.4.135 on a fresh world on 2026-10-07 ("seemed to work
  well"); the recorder's lines agreed (half of fresh chunks handed over within 94-219 ms, 95% within
  281-578 ms after the first minute). 0.4.136 removed the recorder; `.dlstandin` stays.
- **The all-cores collector check:** reads the start-up file as shipped (installed file, else the
  switch's backup, else a sample), so all 21 assertions pass with the collector on. The question put
  in Session 112 is settled by doing both in order.
- **Lost silhouette previews** (G273), **startup shader errors** (G274) and **"?" walls** (G275)
  found and fixed in 0.4.137, 0.4.140 and 0.4.141; the last two confirmed in play.
- **Renamed Doden's Landscapes** (0.4.138, G276), with legacy data moved once and confirmed in play;
  **never steps aside** for another LOD mod, with a login notice (0.4.139); **GPL-3.0 only** with a
  Vintage Story exception and MIT notices for AliasFactory and Farseer (0.4.140).
- Session 113 has the narrative.

## 2026-09-29 - Coarse stand-ins over the game's ground diagnosed, and a fix built (0.4.135)

- **Diagnosed** from the owner's 0.4.129 screenshot, with no log left: a stand-in drew its whole
  footprint when any visible child lacked a mesh (G269), new ground's placeholder ancestors paid a
  store miss and an empty read per level (G271), and a chunk the engine announces before tessellation
  was confirmed only by the interior sweep while both renderers drew it (G270). Not a regression.
- **Measured read-only on his cache:** L1-L5 tops never rise into an empty chunk (0 of 28,573 chunk
  columns), L6 does in 1.0%, and chunk-edge walls stand in a neighbour's air cell on 0.3-1.0% of
  faces (G272).
- **0.4.135:** stand-ins cover only the waiting quarters while the clustered path draws; announced
  chunks are rechecked every frame until their mesh is up or known not to be coming; placeholders
  skip the store; `.vhstandin`; a temporary minute recorder. Harness-tested (26,156 assertions; the
  collector check's 14 failures are environmental), not yet played. The owner held the
  air-above-owned-ground change. What is open is at the top of `dev/TODO.md`.

## 2026-09-28..29 - The exploring stutter solved (0.4.132-0.4.134)

- **The chunk thread's closure confirmed offline:** `loadOrGenerateChunkColumn_OnChunkThread`
  builds `<>c__DisplayClass17_0` at `IL_0000`; the engine re-scans parked neighbour requests back to
  back with one generation thread on 8+ processors (G261). Same-named closures in the core mods and
  the owner's enabled mods were excluded.
- **Multi-thread generation checked at the owner's request:** already off (`MaxWorldgenThreads: 1`);
  its being off is what lets the thread spin.
- **The chunk thread rests (0.4.132):** after an idle pass where the engine would spin (G262);
  `/vhchunkrest`, `RestIdleChunkThread`. Headless: idle passes 75,734-168,385/s to 15-18/s, the
  thread's garbage 713-816 to 9-35 MB/s, pregen 100.7 s against vanilla's 101.2. In play it cut total
  garbage and collection time but not the feel (G263).
- **The recorder's minute report left the render thread (0.4.132):** no slow frame blamed on it since.
- **The larger gen0 budget was tested offline and not pursued:** capped at 128 MB, longer pauses
  (G265). "Optimize RAM" was checked and does not touch the collector (G266).
- **The all-cores collector (0.4.133 launcher, 0.4.134 setting):** the owner's "much smoother"; 1% low
  92-138 FPS against 40-61, time frozen under 0.4 s a minute against 2.5-5.2 s, about 0.3-0.5 GB
  extra. Offered as an opt-in Performance-tab switch that edits the game's start-up file (settled
  decision 54). The recorder names the collector and reports the longest freeze, held frames, memory
  and exact allocation (G264).

## 2026-09-26..28 - Claim re-reads, A4 dropped, the hitch recorder and less garbage (0.4.128-0.4.131)

- **A4 dropped** (owner, 2026-09-26): its clean-shutdown marker cannot be built (G236) and A3 cut
  the scan it would skip to 73.3 s of off-thread reading.
- **Claim re-reads fixed (0.4.128):** answers were collected only inside the audit step, so an
  autosave during the load pass turned claim refresh off for the session (G257). Collected every
  tick now, ahead of the audit in their own queue, which also closes "give claim re-reads priority
  over audit re-reads". Sandbox: 0.4.127 gave up at 295 s; 0.4.128 read back 5,459 of 5,459.
- **Sandbox acceptance evidence** for terrain-change tests 2/3/16 and 5 (edited WAL save detected
  column for column; forced kill mid-write recovered exactly as predicted).
- **Hitch recorder (0.4.128-0.4.130):** frame-time lows and attribution from the engine's own
  profiler, crash fixed in 0.4.129 (G258) with a safety net (G259), allocation by thread and type in
  0.4.130 (G260). It showed the stutter is .NET collections and who allocates.
- **Less garbage (0.4.131):** seam-fog builds reuse their storage (94-112 MB/s to 0.3-2.2 MB/s), mesh
  output is pooled, the cave cull borrows its rebuild, the capture batch is rented. 1% lows while
  moving 63-103 FPS against 51-62; the owner said the fog looked fine.
- **Section sync's singleplayer first run** logged its one-time migration (6,247 sections) with
  nothing looking different.
- Details: [Session 110](../sessions/SESSION_110.md).

## 2026-09-22 - Section versions: a returning player gets what changed while away (0.4.126-0.4.127)

- A review of the savegame-sweep plans found Phase B of the terrain-change plan unstarted: a section
  that changed while a player was away was never offered to them again.
- The owner chose that a client with no record re-checks everything it holds, newest winning, over
  keeping what it has.
- 0.4.126 built it:
  - **Server:** every server-cache row carries a version, stamped once per checkpoint and committed
    with the counter. A generation names the lineage and is re-minted on a format purge or on a
    version-less write, caught by a trigger. The server answers joins and 30-second broadcasts from
    one FIFO, which keeps every player's spans contiguous.
  - **Client:** it records the version it caught up to plus the held sections still owed, in one
    transaction, and fetches them nearest first inside the serving radius. A debt settles only on a
    durable, new-enough merge.
  - The refresh flag stays on the wire for older clients; integrated play is unchanged.
- The migration measured 62 ms on a copy of the owner's 1.85 GB cache. The first index shape was
  ignored by the planner (G255) and was corrected before the build.
- The owner asked for the tests to be run for him. A four-join dedicated sandbox run matched every
  prediction: 16 changes while away, exactly the 19 rows of a final save, and a full 59-section
  re-check after a simulated older-build write.
- The run also found catch-up at about one section a second: a merged section held its slot until
  its 30-second save (G256). 0.4.127 frees the slot at merge; the same sandbox then caught up in
  about 30 seconds.
- Closed from TODO: "Implement terrain change detection" Phase B. Carried forward: the owner's own
  play, a real second-player test, a measured large-world re-check, and the stationary re-fetch cost
  in the hitch investigation.
- Checkpoints `e668f81` and `89509e9`; 25,610 assertions pass.

## 2026-09-21 - A shallow seam strip, a see-through bank, and fog that dissolves (0.4.125)

- The owner asked for a strip no more than 2-3 blocks deep dedicated to the seam, a much thinner
  fog above it that Farseer can be seen through, and fog that dissipates over a dialled time instead
  of vanishing when the seam moves.
- 0.4.125 built the three pieces:
  - **The strip.** It hides the seam over the measured band plus 6 blocks and rests on the surface
    each ray lands on. Steps cannot jump it (G252), and it cannot be buried or float on a slope
    (G253).
  - **The bank.** It is quoted along a level crossing instead of its vertical column (G251).
  - **The dissolve.** A worker-built residual of the previous field wears down over Fog fade time,
    0.8 s by default (G254).
  - New dials Seam strip height and Fog fade time; the densities were renamed and reset once to
    100%.
- The mock-up gained hills, `--ramp`, a dissolve sheet, a beyond-the-fog count and a frozen 0.4.124
  column. On his old shape dials, 48% of the terrain behind the fog shows from the ground, against
  1.7% in 0.4.124. The seam shows at most 1%, or 6% straight down.
- The owner played 0.4.125 and said "Everything looked good". His tuning then became the source
  defaults.
- Closed from the 0.4.124 list: his tuning as defaults, and committing the mock-up. Carried into
  TODO: fog cost, camera steadiness, upsample edges and straight-down coverage, none separately
  reported. Rebuild hitches were folded into the new exploring-hitch note.
- Checkpoint `92eb9c3`; 25,443 assertions pass.

## 2026-09-21 - A natural seam fog bank that follows the terrain (0.4.123-0.4.124)

- Gave 0.4.122 its visual verdict: the owner found it too bright, too dense and unnatural
  (`2026-09-21_09-44-39.png`). An offline C# port of both shaders reproduced both screenshots.
  0.4.121 left 25-75% of the seam visible. 0.4.122's noise-free seal, normalized to a sideways
  half-crossing, was 10-30 times the bank's density, so its column saturated into an unlit,
  crisp-edged ribbon in the raw horizon colour (G246).
- 0.4.123 redesigned the medium by column optical depth:
  - a seal sized like the bank over a core measured from the staircase's stray plus a margin (G247);
  - an exponential shoulder, coverage erosion into strands, a ground layer under a lumpy top and a
    faint haze;
  - a baked mipmapped 3D noise texture and sunlight with one probe toward the sun;
  - a Seam fog switch, `.vhfog`, and a model-versioned one-time dial reset.

  The owner called its shape fantastic, found 35% density let the seam show from above while 60%
  covered it, saw the ribbon deform with the camera, and measured 400 FPS with the fog against 550
  without.
- 0.4.124 made four changes:
  - it split seam and outer density, and adopted his tuning as the defaults;
  - it built the outline from every in-reach Farseer tile with cached coverage, local smoothing and
    a reach-fixed texel size (G248);
  - it moved the march to half resolution with a checkerboard depth choice and a depth-aware
    upsample;
  - it skipped sub-pixel octaves and faint-step lighting, uploaded the field as half floats, and
    crossed thin distant fog in longer midpoint-sampled strides (G249).

  It compiled and ran in his session.
- Added `scripts/fog-mockup/` (committed in Session 108): six viewpoints through a port of the
  shipping shader, reading its constants from source, with average and worst seam show-through.
- Builds, checks and artifacts are complete through `1fb10f5`: 25,418 assertions pass and both zips
  are copy-installed beside rollback builds. Performance, camera steadiness, upsample edges and
  further refinements remain open in TODO.

## 2026-09-21 - Continuous Farseer seam medium (0.4.120-0.4.122)

- Traced the exact directed 32-block ownership frontier into maximal paths, simplified it within the
  fog reach, rounded/resampled it and limited swept fades to true open ends. This improved the
  distant sawtooth outline in 0.4.120, but the owner's screenshots exposed hard internal lines from
  alpha accumulating where the retained cards crossed (G244).
- Replaced every vertical/horizontal fog sheet and corner surface in 0.4.121 with one bounded
  `RGBA16F` field carrying signed distance, seam-ground height, conservative skip distance and
  open-end fade. A depth-aware full-screen raymarch now integrates transmittance once through
  world-anchored billows and an asymmetric Farseer shoulder.
- Moved the distance transform off the render thread using an immutable owning-thread snapshot,
  one current/pending job, revision rejection and render-thread-only GL publication. Farseer waits
  for the first valid field, and an old valid field remains while a replacement builds.
- Renamed the visible `Fog layer detail` dial to `Fog quality`; the persisted internal value remains
  compatible and now controls march precision. Added seam heights to the field rebuild signature.
- The owner found the 0.4.121 fog itself much better, but the exact stepped handoff remained visible
  through its noisy low-density core and no dial could close it. Version 0.4.122 adds a broad
  width-normalized unwobbled extinction core inside the same medium (G245). Default density and 25%
  coverage integrate to optical depth 3.375 on the LOD side, over 96% absorption before billows.
- Builds, checks and private artifacts are complete through `d46b776`: 25,364 assertions pass and
  all three verified zips are copy-installed beside rollback builds. The 0.4.122 focused visual
  verdict and controlled GPU/quality timings remain open in TODO.

## 2026-09-20 - The fingerprint learns what the landscape is, and the skip path is demonstrated (0.4.118-0.4.119)

- **Measured the terrain-change plan's section 10 question on the owner's own worlds, offline.**
  Over 25 days of his play, 13,754 of 62,390 columns moved their fingerprint - 43.5% of those inside
  his sweep square - and 17.8% of those moved only for state a capture cannot show. Separately, 162
  of 2,323 claims from his 0.4.116 session were already disputed when it ended, because a claim
  carried the fingerprint read at world start while loading a dormant column is itself what changes
  it. G239, G240.
- **0.4.118 fingerprints the landscape only**, with chisel classes resolved from the block registry,
  an exclusion rule so unknown fields still count, and a stored rule version so old claims are
  dropped rather than mismatching forever. Verified with the shipping code on his real world: 13,754
  flagged columns become 11,307. A latent defect was fixed alongside it - a schema purge deleted
  sections but left the claims describing them.
- **The startup sweep's payoff was demonstrated in play for the first time.** On `test2`, a 25
  minute first sweep, then a restart that skipped 10,040 columns, loaded 399 and finished in 37
  seconds; under 0.4.119, 10,172 skipped, 267 loaded, 27 seconds, and 35 of 10,423 claims stale
  after a clean quit.
- **0.4.119 gave the audit and snow refresh a voice** - both start when the sweep finishes, and the
  status line only printed while a job was unfinished, so both had run unobserved (G241) - and moved
  claim commitment to a re-read taken after the world saves, with fallbacks for no read path, an
  ending session and unanswered re-reads.
- **First real numbers from both arms:** the audit re-read 10,591 columns at 16/s and disputed 81 in
  one full pass over 10,431 claims; the snow refresh made 550 recaptures across 81 campaigns with
  12,104 columns still queued.
- Offline analysis traps recorded as G242 (two different clocks in the cache's timestamps) and G243
  (the mod's own background arms invalidate its claims).

## 2026-09-20 - First play verdict on phase A, and a rejected brake (0.4.117)

- The owner played 0.4.116 on `test2` and called it good. His log shows the savegame read path
  opening on a WAL world and reading all 15,112 columns in 9.9 s with no probe lines, so A3 works
  outside the sandbox. The sweep did not finish in his ~10 minute session, so the skip path, the
  audit and the revived snow refresh have still never executed on his machine.
- Attributed his minor exploring FPS dips to vanilla generation plus the ~4% share the Session 103
  frontier A/B already measured, noting his session was the worst case because first adoption is the
  most work a sweep ever does on a world.
- Did **not** build the directed storage-pressure brake. `oldest dirty 307.6s` beside `52 dirty` and
  `7.38 saves/s` cannot describe one queue; a section keeps its first-dirty timestamp while it
  continues to change, so during a sweep the coarse parents age without bound while the writes keep
  up. Braking on it would have throttled the sweep permanently for a benign reason, and the save
  queue is already bounded at 256. G238.
- 0.4.117 fixes the diagnostic instead - the line reports the oldest as *changing* for that long and
  prints the real storage queue depth - and makes the sweep's own status log once a minute without
  `VINTAGEHORIZONS_STATS`, because the owner cannot copy text out of game chat.
- Added a release-procedure step for re-reading the log as a server admin rather than a developer.
- 25,320 assertions and 10,779 documentation checks pass.

## 2026-09-20 - Terrain change detection phase A, and a dormant arm revived (0.4.112-0.4.116)

- Reviewed the Codex section appended to the terrain-change plan and recorded the result as plan
  §12. Three findings were errors or gaps in the plan proper and were corrected there: the
  `GameWorldSave` ordering, when a fingerprint may be committed, and SQLite's header change counter
  replacing file size and mtime. Five findings about §11's own text were left for the owner.
- Ran the sustained virgin-frontier A/B Session 102 left open, with the route grounded in the frozen
  seed rather than assumed. The pre-gate scheduler costs 22.3% of the 1% low and 28.7% of the frame
  tail and ages the save queue from 57 to 171 seconds; 0.4.111 recovers most of it.
- 0.4.112 gave the held sweep a rate floor. The 5 s quiet window is renewed by every chunk crossing,
  so above 6.4 blocks/s it never lapsed - measured at 7 sections/min against 880 ungated. A hold now
  clamps to one eighth of the configured rate from its own allowance. Same-session A/B: 1% low
  104.6 to 103.2 and the tail 9.56 to 9.69 ms, both inside run variation, for 193 columns loaded
  under hold where the control loaded none.
- 0.4.113 replaced the sweep's existence probe pass with a private read-only savegame connection on
  its own thread, and added per-column content fingerprints so a column already captured is skipped.
  Sandbox: 62,098 columns read in 6.4 s with no probe lines at all, and a restart that skipped
  exactly the 1,905 columns the first run had proved. A fingerprint is committed only once a
  capture reaches the durable row.
- 0.4.114 added the telemetry that makes the path diagnosable from the log; 0.4.115 moved the
  snow-candidate rule out of a loop's ordering into an explicit rule checked over every outcome.
- 0.4.116 added the background audit, which re-reads a rotating slice of the world and disputes only
  the claims the cache makes. Building it uncovered that `verifying` was set and never cleared, so
  every sweep tick after startup had done nothing since 2026-08-02 and automatic dormant-terrain
  snow refresh had never run in any released build, including the accepted 0.4.64 baseline. Fixed,
  and the revived arm was given the load pass's gates rather than switched on bare.
- A4's clean-shutdown fast path was not built. Decompilation showed no hook exists after the
  engine's final save, and the whole index measures 73.3 s on the owner's real world, so its payoff
  no longer justifies the trust it requires.
- 25,319 assertions and 10,775 documentation checks pass.

## 2026-09-19 - Savegame-sweep A/B and player-aware yielding (0.4.111)

- Ran the required frozen-profile integrated-singleplayer on/off comparison during both probe and
  priority-load phases. The probe result was noisy; during loads, average FPS was unchanged but the
  original sweep worsened the 1% low from 110.3 to 88.3 FPS, the 1% frame-time tail from 9.07 to
  11.32 ms and RSS from 7,578 to 8,820 MB.
- Rejected `CurrentGeneratingChunkCount` as the primary signal after thresholds 8 and 1 failed to
  observe ordinary saved-column pressure. It remains a secondary threshold-1 guard for actual
  generation.
- Added a five-second quiet window after any player joins or crosses a chunk boundary. Sweep work
  resumes at its configured rate once players are stationary or absent, and the allowance remains
  capped so there is no catch-up burst.
- The follow-up recovered a 109.0 FPS 1% low and 9.17 ms tail, essentially matching the sweep-off
  control, with no capture drops/errors and with useful quiet-time sweep progress.
- Directly compared the seed and final saves. The repeated route was mostly already generated but
  added 178 map columns in the endpoint's view-distance halo, so sustained virgin-frontier
  measurement remains separate open work.

Source, builds, checks and artifact verification are complete at 0.4.111 / `b2fe181`: 25,190
assertions pass and the verified 43-entry package is installed beside rollback builds. Owner-human
acceptance, the frontier-specific A/B and the terrain-change implementation remain open in TODO.

## 2026-09-17 - Volumetric Farseer seam fog (0.4.102-0.4.108)

- Derived one exact ownership frontier from the stable 32-block Farseer/installed-LOD handoff;
  missing neighbour tiles create no invented fog seam and unchanged masks are reused.
- Rejected the first surface-colour treatment after it looked flat and angular, then replaced it
  with one layered translucent mesh: vertical sheets, horizontal sheets, world-anchored drifting
  billows, and zero-density lateral/upper/lower rims.
- Added eight bounded persisted controls for density, coverage, spread, height, floor depth, billow
  size, drift speed and layer detail, all with live preview.
- Isolated the pass from primary alpha/depth, replaced the SSAO-aware blend helper on its
  single-color framebuffer, corrected an integer upload to a GLSL float uniform, and guarded early
  frames against GL errors. The owner then reported that 0.4.106 looked very good.
- Moved the veil after OIT so fog overlays water instead of water repainting the seam. Added caps at
  perpendicular turns, then extended those caps to the full square spill footprint while keeping a
  zero-density perimeter. The owner called 0.4.107 excellent; 0.4.108's final corner shape remains
  the focused visual gate.

Source, builds, checks and artifact verification are complete at 0.4.108 / `6708b19`: 25,168
assertions pass and the verified 43-entry package is installed beside rollback builds. The current
corner verdict, a clean current log, controlled fog cost and the broader Farseer runtime matrix
remain open in TODO.

## 2026-09-17 - Farseer edge, suppression handoff and ridge contrast (0.4.95-0.4.101)

- Removed 0.4.94's visible join bands, replaced them with an adjustable buried apron and then kept
  the distant field at its representative height while sloping only the edge toward real terrain.
- Made Farseer suppression mandatory beneath ready vanilla and LOD terrain, including excavated
  vanilla ground, while keeping Farseer until replacement geometry is actually drawable.
- Rejected current-frame/frustum ownership after 0.4.99 made geometry shift with camera yaw.
- Corrected 0.4.100's level-0-only blind spot by carrying exact 32-block opaque-top coverage with
  every installed L0-L6 mesh and selecting stable target/parent/descendant replacement without
  using view direction.
- Added world-directed slope lighting and gentle depth contrast so overlapping Farseer hills are
  distinguishable without adding geometry.

Source, builds, checks and artifact verification are complete at 0.4.101 / `a137181`. Runtime GLSL,
no-overlap/no-gap behavior, ridge appearance and performance remain open in TODO.

## 2026-09-16 - Farseer P5 persistence and lightweight tuning (0.4.88-0.4.94)

- Added the lazy per-world client tile store and repaired early-reply persistence; the owner saw
  instant Farseer terrain after rejoin.
- Renamed the visible tab to Farseer, repaired reach application, standardized/expanded the scale,
  and added effective Outline detail and Hill softness controls.
- Reduced tile geometry to 16/8/4 quads, kept frustum culling, enabled back-face culling, moved
  decode/mesh work off-thread and bounded publication, coverage, pruning and rolling remesh work.
- Refined ownership to exact 32-block coverage and built the 0.4.94 buried-overlap/skirt join.

P5 client persistence and primary look/performance controls are complete. Final join acceptance,
controlled cost/hitch evidence, optional island/inlet refinement, the remaining Farseer rename and
license bundling stay open in TODO.

## 2026-09-15 - Horizon silhouette P3/P4 source complete (0.4.85-0.4.87)

- **0.4.85:** both optional accelerators accepted; Watersheds preferred when both exist, Algernon's
  Terrain Sampler accepted alone; 64-block coarse grid, low/coastal preview refinement and named
  preview fallback.
- **0.4.86:** revision manifest/request transport, bounded replies/retries, world-session identity,
  reach pruning, all automatic-generation gates, dedicated opt-in and reach/rate clamps.
- **0.4.87:** adaptive 128/32/8 meshes, exact coverage mask, cached/silhouette shared-colour handoff,
  existing far-plane integration, persistent Silhouettes settings, General scale handles, presets
  and complete client off-state cleanup.

These TODO items closed in source and harness evidence:
- the owner's P0.3 verdict and accelerator selection;
- P3 accelerator use, manifest/tile-request transport, dedicated opt-in/reach clamp and shared
  generation gates;
- P4's renderer, handoff, settings and off-state implementation.

P3's singleplayer/dedicated integration gate and all P4 human visual/performance gates remain open
in TODO. P5 tuning and client tile persistence are not built.

## 2026-09-15 - P0.3 side-by-side and unexplored-land test (0.4.84)

0.4.84:
- compares every 4-block cell and writes a map;
- adds `presample`, for land not yet generated;
- runs both across two isolated server sessions (`scripts/silhouette-compare.ps1`);
- draws the side-by-side (`scripts/silhouette-compare-render.py`).

The owner has the page. Session 95 also corrected Session 94's sea-level reading (G208).

These items closed:
- Session 94's options A and B: the side-by-side, and the unexplored-land test;
- the two label fixes (G205, G207).

## 2026-09-14 - P0.3 begins: silhouette heights measured on test servers, first accelerator figures (0.4.83)

Dedicated servers have no silhouette builder, so the 0.4.82 comparison could not run on a test
server. 0.4.83 adds:
- the developer-only switch `VINTAGEHORIZONS_SILHOUETTE_MEASURE`, which keeps heights and allows
  `/vhsilhouetteserver compare` without offering players anything;
- `scripts/silhouette-compare.ps1`.

Two isolated runs measured both accelerators against real heights on fresh worlds with the owner's
mods. See Session 94 and G205–G207.

These items closed:
- running the comparison at all, and the blocker that a dedicated test server could not;
- what Algernon's Terrain Sampler answers with Watersheds installed (G205).

The owner's verdict on the figures stays open in TODO.

## 2026-09-14 - Silhouettes: stall guard, captured heights, tile store, error brake, accelerator comparison (0.4.78-0.4.82)

Session 92's exit hang was re-attributed from the archived logs to the 16:04 `bodanboys` launch, and
five private test builds shipped:
- **0.4.78** stops previews after 20 s of generator silence.
- **0.4.79** feeds tiles the worldgen heights of loaded and cache-previewed columns. It fills unknown
  cells with a deterministic push-pull that agrees across tile borders.
- **0.4.80** persists tiles in their own lazily created store, and adds `/vhsilhouetteserver status`.
- **0.4.81** stops previews on worldgen errors and previews each unexplored region once.
- **0.4.82** adds the P0.3 comparison command.

The owner's 0.4.80 test on `bodanboys` stalled again, for about 3.5 minutes, and the exit completed
on its own. `bodanboys` is set aside, and P3 has begun. See Session 93 and G201–G204.

These items closed:
- the 0.4.77 exit-hang investigation, which moved to the set-aside `bodanboys` stall;
- the 0.4.77 join contributors: captured heights and the fill shipped, the fade handoff is P4;
- the throughput item: one preview per unexplored region.

## 2026-09-13–14 - Generate World built; multi-thread engine path measured and rejected (0.4.71-0.4.76)

Completed P4, P5 and P7 of the world-generation/LOD-coverage plan. `/vhworldgen` now writes real,
confirmed savegame terrain under bounded queue/capture/save/disk gates, in 16×16-chunk tiles ordered
as circular radial bands from the player with nearest-first columns. Durable state supports
pause/resume/stop and an offered restart resume. The Generate tab shares the Settings editor, but
hands integrated play to standalone live controls when Settings has paused the server. Corrected
the L0 2×2-chunk progress map, provenance-unsafe cache skips, kept-column release, action/status
races and global-dirty boundary stalls; the owner ultimately reported “Success.”

P0 used copied sandbox worlds and proved `MaxWorldgenThreads` active through
`servermagicnumbers.json`, launch arguments and named `worldgen1`–`worldgen5` threads. Six total
pipeline threads improved the full-stack result only about 1.02× and did not improve the minimal
stack, while changing thousands of chunk rows that agreed between one-thread controls. P6 is
therefore closed without implementation: no thread selector or Fast/Maximum preset is exposed.
Further next-tile/save overlap work was deferred by the owner. See Session 91 and G192–G198.

## 2026-09-12 - Client copies fill from the server cache; sweep paced to capture (0.4.68-0.4.70)

P3 of the world-generation/LOD-coverage plan is complete. Version 0.4.68 scans the server half's
sibling cache incrementally by rowid at every level and merges its fuller rows into sections the
client already holds (the owner's rule: a rewritten level-0 row wins column by column; first
sightings and parents fill only), recording each merge once the merged copy is durable. The owner
saw the 18:23 world's far terrain fill in; the remaining thin lines are vanilla's unfinished pass-5
columns (G191). Version 0.4.69 paces the savegame sweep to the capture queue after 4,043 dropped
captures in one session. Version 0.4.70 retires the `.vhsnowline` comparison, fixing the current
snow-line design in place. Checkpoints `52d3aa2`, `ae677b7` and `593fd66`; 24,584 assertions pass.

## 2026-09-12 - GPU validation and starvation-free server cache draining (0.4.66-0.4.67)

P1 and P2 of the world-generation/LOD-coverage plan are complete. Version 0.4.66 validates the GPU
depth copy against the concrete primary framebuffer after an owner run proved the nominal API frame
size can disagree under render scaling; the owner passed the corrected build. Version 0.4.67 makes
dirty cache persistence first-dirtied/oldest-first, takes bounded follow-up snapshots without an
extra 30-second wait, and exposes cache age, rate, capture backlog, unload drops and errors. The
owner's real refresh run kept the backlog small with zero drops/errors. Checkpoints `0ed190c` and
`28746a7`; 24,475 assertions pass. The still-visible holes are not completed work: P3 must fill
missing columns into existing client copies, and remains at the top of `dev/TODO.md`.

## 2026-09-12 - Vanilla Settings integration and accepted config polish (0.4.63-0.4.64)

Vintage Horizons now has a guarded dedicated **Horizons** tab in the in-game Settings header, with
`.vhconfig` retained as its fallback and both routes using the same General/Anti-Aliasing editor.
The final page keeps its secondary tabs below the vanilla header and its text inside compact rows.
Its logarithmic map gives Vanilla a neutral exclusive band, shades and labels L0-L6, and matches
each L1-L6 marker frame to the region it introduces. The Vanilla marker writes the real game
render distance with the vanilla 32-1,536 range, 32-block step, mouse-up commit and Custom-preset
side effect; mod Cancel does not roll it back.

Version 0.4.64 also adds a saved, default-on option to drain the same bounded owner-thread LOD work
at 50 ms cadence while the single-player pause menu is open, without unpausing simulation, and
makes Quality keep Far Biome Colors off. The owner accepted the final window: "This looked good."
Checkpoints `0ec6d93` and `dd0394c`; 23,227 assertions pass. Runtime observation of actual loading
progress under pause remains in `dev/TODO.md`.

## 2026-09-12 - Distant ruins drew white; chiselled blocks drawn as their most visible material (0.4.62)

Distant structures built from chiselled, clutter and bookshelf blocks drew near-white while looking
right up close. Measured on the owner's cache: 2,078 structure columns white against 62 real. The
server half cannot read a block entity and the client coloured those sections by block type (G181),
the placeholder guard missed the opaque repack of the atlas colour (G180), and a section's palette
kept its first colour per block id, so the client's own recapture reused the white entry (G182).
0.4.62 records every chisel at capture as its most visible material, repairs the guard and the
stored colours, and keeps blocks from removed mods as the game draws them. The owner ran it:
"Excellent! Looks fantastic." Checkpoint `e565558`; 23,180 assertions pass. What is still open is in
`dev/TODO.md`.

## 2026-09-12 - Owner decisions: 0.4.61 is the accepted baseline

The owner accepted 0.4.61 (`b1fd007`) in place of 0.4.39, which also settles Session 83's open
question of accepting 0.4.53. He confirmed the three 0.4.55 checks: Redwood trunks show bark on all
four sides with a cut-end top, the captured snowy peak shows no dark rim with murk on, and frozen
lake and glacier ice read right as solid terrain. He kept the anti-aliasing slider ranges, although
three of his values sit at their tops.

## 2026-09-12 - Distant shimmer fixed by distant anti-aliasing; automatic LOD thresholds (0.4.56-0.4.61)

Distant terrain shimmered while the camera moved, worst on snow, from about 1,000 blocks out.
Measured offline on a capture it was sub-pixel aliasing: at 60 degrees and 1,080 rendered rows one
block spans one pixel at 935 blocks, and past 512 blocks 79-89% of snow pixels were one row tall;
the owner's FOV-20 test confirmed it. Version 0.4.57 added distant anti-aliasing confined to
cached terrain, and automatic LOD thresholds that hand every level over at the same on-screen
size. 0.4.58 removed the still-camera vibration (G175); 0.4.59 reduced smear and added sharpening
and saved dials; 0.4.60 put the dials on a `.vhconfig` Anti-Aliasing tab, where the owner tuned it
"to look very good" and found no remaining vibrating spots; 0.4.61 makes his values the defaults.
0.4.56 had added `.vhdiag`. Checkpoints `223bfbb`, `1dc2907`, `f255b08`, `c4fbbdd`, `092f518` and
`b1fd007`; 23,129 assertions pass. What is still open is in `dev/TODO.md`.

## 2026-09-11 - Tree wall textures and false glacier liquid depth fixed (0.4.54-0.4.55)

Standing logs had one block texture applied to every face, so their top cut-end tile appeared on
the walls. Version 0.4.54 added independent top, X-wall and Z-wall atlas rows; the owner confirmed
ordinary trees and identified Redwood as the remaining exception. Redwood quarter-trunk block
metadata names an unused north face as the same cut end used on top, so 0.4.55 makes wall lookup
pass over the selected top texture and continue to bark. Lying-log controls preserve a genuine
wall cut end.

The snowy-peak dark rim was isolated from a 0.4.54 staged capture. Vanilla's liquid-depth image
was clear, but the mod-added depth coverage traced the entire glacier summit. The block policy had
treated every Ice material—including transparent glacier ice and opaque packed glacier ice—as
water, which sent solid mountains through water waves, OIT and the quarter-resolution liquid-depth
target that drives underwater murk. Version 0.4.55 returns Ice to ordinary solid terrain. Existing
caches are fixed by the established live-block reclassification on load.

Release completed without warnings or errors; 22,984 assertions passed. The verified 34-entry
0.4.55 archive was copy-installed with matching SHA-256
`F6D61EDEC20E46CDC9BF563F1F24FE52F63287284E4F6AD296462B247BC4F9B5`; visual acceptance remains
open. The exact 0.4.54 source was reconstructed from its packaged DLL and committed as `21d2e66`.
At owner direction, every future incremented private test build is now an automatic exact Git
checkpoint after verification and local installation; remote and public actions still require
separate approval.

The 0.4.53 `.vhsky` follow-up produced only the already-known small cache-owned runs, concentrated
at the outer screen columns, and the owner saw no artifact. That invisible follow-up is closed;
the witness remains available as a diagnostic.

## 2026-09-11 - Vanilla-to-LOD handoff flash found and fixed (0.4.53)

The release blocker Session 83 left open is closed. The flash was one frame of open sky on a chunk
at vanilla's own range edge while the ownership mask still handed it to vanilla. The engine moves
the local player at Before/1.0, after this mod's preparation at 0.994, and fills its culler only
afterwards. Since 0.4.13 the exact range sweep had therefore measured the pre-physics player block
and released each chunk one frame after vanilla stopped drawing it. 0.4.53 re-runs the loss-only
sweep at Before/1.001 whenever the physics step changed the player's block. The owner confirmed
the flash is gone.

Getting there took three diagnostic builds. `.vhgap` (0.4.50) and its same-frame release saw
nothing, because they ran in the same pre-physics slot. `.vhsnowline` (0.4.51–0.4.52) found
nothing in the 0.4.40 snow line that the owner's bisection pointed at. The `.vhsky` GPU witness
(0.4.52) measured the picture directly: single frames of 20,000–215,000 px, always over loaded
vanilla ground 65–67 blocks out that the captured mask gave to vanilla, with the GPU mask
identical to the CPU copy. Decompiling the engine's frame order and every `dist/` build then
located both the mechanism and the build that introduced it. The 0.4.48 stale-result rejection
and the 0.4.49 gain-only geometry gate remain in place as sound but insufficient changes. Details
are in Session 84.

## 2026-09-10 - Spatial winter state and event-driven existing-terrain refresh built

The 0.4.40–0.4.49 development sequence closes the original global-snow regression in source and
in the owner's appearance review. Snow had remained one player-local uniform after grass and
foliage moved to a position-specific climate field, so entering a snowy chunk repainted the whole
visible LOD world. The field now carries each 64-block cell's current seasonal snow threshold.
Where loaded vanilla terrain has been captured, paired per-column provenance and coverage bits
override that estimate with actual snow-layer or snow-covered-variant state. The bits persist,
propagate through mips by observed-only areal majority, and use an append-compatible format-4
tail. Generated peeks remain unknown.

Snow is rendered as material/colour on the existing top surface, as directed, not as additional
geometry. Frostable grass and foliage receive a live vanilla-derived frost overlay while their
ordinary seasonal tint continues underneath. The owner ultimately described the snow visuals as
fine.

The initial perpetual one-full-height-chunk-column-per-second updater was built, questioned, and
removed. Loaded chunks now use vanilla's immediate dirty event. Dormant terrain uses 30-second
regional weather-snapshot polling, finite accumulation/melt campaigns at a configurable default
of one column per second, and one dormant-region canary per poll. `/vhrefresh` supplies a manual
safe recapture over existing terrain only. Durable changed L0 rows reach connected network clients
through an append-compatible refresh manifest and integrated clients through sibling-row
modification detection; parents rebuild locally.

Source/build validation reaches 22,812 assertions with zero failures and a zero-warning/error
Release build. Compatibility remains 1/4/6. The overall 0.4.49 build is **not accepted**, because
the vanilla-to-LOD terrain handoff now visibly flashes; that regression remains open in TODO and
Session 83. The completed entry here is the winter data/render/update architecture, not release
acceptance.

## 2026-09-09 - Streaming-water guard accepted after complete terrain-safe rollback

Version 0.4.37 reduced the split-second light patch seen as newly loaded vanilla water begins
drawing. Cached OIT water is suppressed before durable ownership catches up only when vanilla's
same-frame liquid depth and full-resolution revealage both prove a liquid contribution. The owner
reported no holes and found the patch much shorter and barely perceptible.

A broader 0.4.38 follow-up carried engine-announced chunk presence through a spare channel of the
shared readiness mask. Its focused checks passed and the water looked fine, but the owner found
severe terrain and seabed holes. The entire shared-state change was rejected. Version 0.4.39
removes it completely and returns to 0.4.37 behavior under a higher package identity. The owner
human-tested 0.4.39 and called it acceptable.

The Release build completed with zero warnings/errors, all 22,656 assertions passed, and the
verified 32-entry 0.4.39 package was copy-installed with SHA-256
`1791924D1FFAEF6575EA70013079E660DE212B81ACD8229FFBF8B9AE0BB62863`.
Water development now has a durable boundary: it may not change shared terrain readiness,
ownership or mask-publication semantics. The residual barely perceptible water flicker is an
accepted limitation unless a future correction remains strictly water-local.

## 2026-09-08 - Distant-water material and settled seam accepted in 0.4.36

The dedicated water path is runtime-proven on the owner's machine and the narrow settled handoff
is closed for the tested scene. Successive comparisons matched the live animated vanilla water
tile, preserved climate-map alpha, reproduced the view-angle opacity response and brought foam
and seabed clarity into the same composite. The owner selected alpha 1.3, foam 1.6 and clarity 40
as the defaults.

A staged capture converted the last dotted seam from a visual hypothesis into a measured overlap:
960 full-resolution pixels received both vanilla and cached OIT water and averaged about 21%
brighter than either adjacent surface. Quarter-resolution liquid depth had been allowed to admit
cached water despite full-resolution revealage proving vanilla coverage. Version 0.4.36 makes
revealage authoritative for the OIT surface while retaining liquid depth for underwater murk.
The owner then reported that he could not tell where vanilla water ended and LOD began.

Release build completed without warnings or errors, 22,651 checks passed, and the verified
32-entry package was copy-installed with SHA-256
`E971ADFACE300CE9EB897C055A5DAF518467EA32152DB293EC1505C388454904`. Accepted source is committed
at `049d0c5`. The newly observed split-second light patch while a vanilla water chunk appears is
separate open movement work, not part of this completed settled-seam result.

## 2026-09-07-08 - Broad water band attributed and visible renderer fallbacks retired

The broad rectangular band is closed. After it survived at the edge of LOD coverage, the owner
reproduced it in pure vanilla. The engine was tessellating vertical liquid sides against missing
neighbour chunks. Version 0.4.23 suppresses only those false outward faces, and the owner confirmed
the band disappeared. The narrower vanilla/cached-water seam remains open.

The startup OpenGL uncertainty is also closed for this machine: isolated probes validate the
advanced entry points, compute/SSBO work and private depth-copy/mip path, and runtime telemetry
reported complete packed clustered command coverage. Version 0.4.26 then exposed the reason the
new water work looked unchanged: the dedicated vertex and OIT shaders had compile errors and the
renderer silently selected plausible older output.

Version 0.4.27 repairs those shader contracts and retires visible automatic substitution. Packed
clustered terrain and dedicated water now suppress their cached output and report a required-path
failure when unavailable. The per-section opaque draw call, expanded-indirect fallback and legacy
water selector have no visible authority. Physical per-section `MeshRef` lifecycle removal remains
open, as do runtime validation of 0.4.27 and the residual water seam.

## 2026-09-06 - Water renderer foundation and bounded junction result

Moved out of TODO at Session 79 close. Dedicated shader extraction (0.4.16) and OIT-stage
comparison (0.4.17) were visually unchanged in the owner's tested view. 0.4.18 junction depth
removes seam blips with repair disabled. Broad-band attribution, scattered-blip repair
dependence and full continuity/runtime acceptance remain open; this is not a completed water fix.

The earlier 0.3.152 water TODO is superseded by the current water gate: source/runtime evidence
now includes dedicated OIT, separate liquid depth and captures. Its old claims that water
cannot access depth in its draw stage or that the later shader has never loaded are obsolete.
Historical appearance/geometry limits remain in sessions and the current plan.

The Session 78 season-row items were also completed narrative in TODO: baking the row was
rejected on measurement (about 5.5 fps of a 300-fps scene for +33% packed geometry); uploading
only the live seasonal column reduced 136 KiB to 2 KiB with no measured frame-time gain.
Do not re-propose baking without new evidence. See Session 78 and G152.

## 2026-09-03 - Three colour entries closed in 0.3.185-0.3.193

Retired from `dev/TODO.md` at Session 76 close. See `dev/sessions/SESSION_76.md`.

- **The height ramp is gone** (0.3.185). The 96-step ramp built in Session 74 was superseded by
  the climate field one session later and survived only as the fallback for slots the field
  cannot finish. Keeping two ways to compute one colour meant both had to stay correct, and it
  had already cost a defect - the season change would have blended water toward black on the ramp
  path only. Those slots now draw the engine's own flat answer, which is what every build before
  the ramp drew and is already the mechanism for a slot with no temperature. The distant colour
  table settles about seventeen times faster as a result.
- **The climate field is persisted** (0.3.185, made real in 0.3.191). Coverage accumulates across
  sessions instead of relearning from about 1,000 blocks of 8,192 every login. Keyed on world
  cells, independent of sections, so no terrain format change and no re-exploration. Nothing is
  stored for ground the game never answered for. The rejoin test has not been run; the entry that
  replaces this one carries that debt.
- **Turning leaves keep their seasonal spread** (0.3.187, priced and confined in 0.3.192-0.3.193).
  The shader picks the game's own season map ROW per position using the engine's own
  `noise3d.ash`, and blends toward the averaged colour as one voxel grows. The open design
  question - where the fade should sit - was settled by measurement rather than by eye: the reach
  is a uniform, defaulting to level 0 alone, after the owner measured 292 fps across three levels,
  300 at one and 310 with the feature off, with no visible difference between one and three. G148
  records why the wider fade was so much more expensive than it looked.

## 2026-08-31 - Blend-toggle lifecycle findings corrected in 0.3.166

- Live capture and cache/foreign reclassification now share a master-gated texture-slot resolver.
  Turning off therefore stops CPU atlas work as well as rendering, and plain mesh snapshots omit
  the texture-slot array.
- Turning on incrementally repairs resident L0 palettes under a 256-entry/about-1 ms tick allowance;
  textured publication waits until the repair is complete while newly arriving sections resolve
  directly.
- Mesh jobs/results carry world epochs and cross-world results are rejected before touching
  in-flight or dirty bookkeeping. World leave clears queued mesh work, block-slot registration,
  cached texture means and renderer table/failure state.
- GPU block-table refresh is replace-then-swap. Failure preserves the previous valid table for old
  slot-bearing meshes and advances texture-mode identity so incompatible queued work cannot publish.
- Release built with zero warnings/errors; the complete fast tier passed 5,957 assertions. The
  verified 14-entry 0.3.166 private test artifact was copy-installed with SHA-256
  `7B9CAD84F76229A4252109B188CC32AE787E5FAF9ED624F1C59C570F08A17C94`.

## 2026-08-29 - Surface slabs retained the landscape without the geometry cliff

- **The regression was geometry, not draw calls.** On 120 real level-0 sections, exact half-height
  slabs increased ordinary opaque quads 31.76% and shipping clustered quads 31.52%, while the
  populated draw-cluster count remained 1,851. Added X/Z walls were the dominant bill.
- **Two apparent exact optimizations were measured and reverted.** An alternate vertical rectangle
  cover changed the relative clustered delta to 31.59%; merging render-equivalent palette entries
  changed it to 35.34%. Neither recovered the broad cover planes lost when a cube became shorter.
- **Surface fidelity is the useful boundary.** Only the highest solid run in each column is shortened;
  water and thin cover do not disqualify the ground beneath, while lower cave and overhang slabs use
  the established full-block LOD approximation. Clustered geometry rose 7.84% rather than 31.52%,
  with no additional clusters. The owner accepted the 0.3.142 result as very low cost.
- **0.3.143 makes surface slabs the default throughout all of level 0.** That reaches the configured
  L1 transition, 512 blocks by default, and is independent of the blend band. `.vhslabs near` keeps
  exact level-0 behavior; `all` and `off` remain available.
- **Packed vertical back faces return before expensive shader work.** Exact camera-side plane tests
  now precede material lookup, tint, warp, seam, fog, and projection, following the existing
  back-face-culling switch.
- **Linked-worktree checks now inspect their own files.** Repository-root discovery accepts `.git`
  as either a file or directory, closing a silent cross-branch static-check failure.
- Warning-free Release build, 5,628 fast assertions, and 453 documentation checks. The verified
  14-entry 0.3.143 package was copy-installed with SHA-256
  `7A8AA4ABE1C789F3CC99C44F74E781C1752B3FB862EE8CDFBE1488BAB991A8DE`.

## 2026-08-28 - Terrain slabs read correctly, and cached water kept out of the near field

- **Half-block terrain.** `LodPaletteEntry.FlagHalf` takes free flag bit 2 and is derived from the
  block's own collision shape, so no mod is named anywhere and shallow snow layers are caught for
  free. Flags are recomputed from the live block on load, so an existing cache gains half blocks
  with no re-exploration. The mesher moved to half-block Y units throughout rather than shaving
  surfaces alone: coverage is computed from run spans, so a run reporting one height and drawing
  another culls its neighbour's wall and opens a see-through notch into solid ground.
- **Slab capture was never broken.** Decoding the owner's live cache showed `terrainslabs:` blocks
  carrying byte-identical colours and flags to their vanilla counterparts. Height was the only
  defect, on 13.9% of all captured surface columns and about 31% of soil-family ones.
- **Priced with a new offline harness.** `slabfield` meshes real cache sections twice with the
  shipping mesher and reported +31.76% opaque vertices at level 0 over 120 sections, of which 77%
  is walls. Coarse levels measured +40.60% (L1), +33.48% (L2) and +22.98% (L3), so the feature is
  level-gated and defaults off behind `.vhslabs`.
- **The owner's real complaint has a cheaper answer.** Cached full cubes standing through vanilla's
  slabs at the mesh overlap is what the existing `bandSinkBlocks` was built for; `.vhband sink 8`
  is half a block and costs no geometry. Handed over untested.
- **Cached water no longer stands in front of the game's own.** Vanilla renders its liquid pass in
  the OIT stage, after the opaque stage the mod draws in, so cached water writing depth was
  depth-rejecting vanilla's water everywhere the player could see. Suppression by a plain radius,
  0.70 of the view distance, bounded by the engine's own liquid alpha clamp.
- **One wrong build recorded rather than quietly replaced.** 0.3.140 hung water suppression on the
  per-cell ownership mask, arguing that 0.3.127 had closed G124's ring. G124 was observed after
  0.3.127, and the owner's client log then showed 104 owned mask cells against 2,953 pending -
  ownership is far too sparse to stand between the player and a nearby lake. G125 records it.
- 5,622 assertions, zero failures. G125, G126 and G127 added; G124 annotated as still current.

## 2026-08-27 - Terrain-only horizon wall correction accepted in 0.3.127

- Corrected 0.3.125's over-broad product behavior. The ambient-manager patch, default clear-air
  lookup, fog blend arithmetic, and fog-density mutation were removed completely. All vanilla
  atmospheric haze is now untouched.
- A fresh clean-room audit of installed official Vintage Story 1.22.7 assets and renderer call sites
  narrowed the eight shader search matches to five actual terrain passes: `chunkopaque`,
  `chunktopsoil`, `chunktransparent`, `chunkliquid`, and `chunkliquiddepth`. General objects,
  instances, entities, sky, and Vintage Horizons terrain retain their own distance behavior.
- The replacement is the smallest safe whole-block shader distance derived from
  `sqrt(viewDistance^2 + 400)`, half a 32-block chunk diagonal, the official ten-block third-person
  maximum plus sub-block rounding, and the earliest terrain fade at 72.5%. It is independent of
  distant-cache reach and changes no saved setting, culling, streaming, or `viewDistanceLod0`.
- Shader activation and the liquid-depth late setter remain the only hooks. Missing targets,
  uniforms, invalid values, callbacks, or variants fail open per terrain pass and diagnose once;
  teardown becomes inert before exact-ID unpatching. The general uniform path remains unpatched.
- 0.3.126 was packaged before final invalid-value and partial-install hardening, so G57 required
  0.3.127. The intermediate zip remains an unplayed rollback artifact rather than being overwritten.
- Warning-free Release and Debug builds, 5,450 fast assertions, and 1,585 documentation checks pass.
  The verified 14-entry
  0.3.127 archive was copy-installed with matching SHA-256
  `5FBEFFCF790B743100A958EA80ED82E9E3C6FA0D02085C6A37B9B61D1A83B886`. The owner played it and
  accepted both the absent terrain-threshold radius and visually unchanged vanilla atmosphere.
  Assist protocol 1, blob format 4, and database schema 6 are unchanged.

## 2026-08-27 - Vanilla horizon fog wall and smoothing circle removed in 0.3.125

- Investigation used only Vintage Horizons and installed official Vintage Story 1.22.7 assemblies
  and shaders; no third-party fog-removal code was inspected or used.
- The visible vanilla horizon wall proved to be two independent effects: the ambient manager's
  default clear-air fog-density contribution and radial `viewDistance` fading in eight shader
  programs. There is no separate wall renderer.
- Version 0.3.125 removes only the propagated default clear-air contribution after ambient blending,
  preserving weather and local modifiers. It gives only the eight explicit fade programs a farther
  visual distance without changing the saved view-distance setting, engine culling/streaming, or
  `viewDistanceLod0`.
- Hooks sit on low-frequency ambient update, shader activation, and the liquid-depth late setter.
  The general uniform-upload hot path is not patched. Missing targets, invalid values, deferral,
  disposal, and install failure all preserve vanilla behavior.
- The owner played the build and reported that it looked great, accepting the ordinary clear-horizon
  appearance. Weather, underwater, lava, local fog, shader reload, deferral, and unload preservation
  are source- and harness-tested only, not separately human-played.
- Warning-free Release and Debug builds, 5,425 fast assertions, and 1,580 documentation checks pass,
  including 37 focused hook and policy assertions. The verified 14-entry package was copy-installed with matching SHA-256
  `C84DBA0CDB035B7B7B8ADA68D9A16CE4FBFC4832E1AADCAC76679CF5A625E3B1`. Assist protocol 1, blob
  format 4, and database schema 6 are unchanged.

## 2026-08-27 - Stutter debt and unfunded renderer candidates closed in 0.3.123-0.3.124

- The owner's tiny sawtooth frame-time pattern reproduced with every mod disabled. Vintage
  Horizons is therefore not its cause. The existing `LodFrameTimeline` already had sub-millisecond
  bins, but review found one real attribution flaw: interval N was paired with callback N rather
  than the callback that preceded it. Version 0.3.123 carries the corrected pairing and reports
  "preceding callback ours"; it changes no rendering behavior.
- The owner reports no 30-second stutter in extensive ordinary testing and smooth join-time warm-up
  after the loading-protocol rebuild. Both runtime-verification debts are retired on human evidence.
  The old 237-MiB warm-up burst remains arena/load-sizing evidence, not an open smoothness symptom.
- A fresh six-view BodanBoys comparison rejected 16-MiB cluster-arena pages. Against 8 MiB, mean
  frame time changed 2.3433 to 2.3300 ms (+0.58% FPS, within repeat noise), observed batches changed
  only 76 to 74, and final live/committed bytes changed 69.42/200 MiB to 69.39/368 MiB. The two
  fewer pages do not justify 84% more committed memory or utilization falling 34.7% to 18.9%.
- Command, section-record, and cull-box layouts total 116 bytes per clustered command. The busiest
  observed frame carried 2,107 commands, about 239 KiB per frame and under 100 MiB/s around 400 FPS.
  The proposed region-anchored record rewrite is not funded.
- Version 0.3.124 adds nonblocking GPU timestamp pairs directly around ordinary, split-near, and
  split-far compute dispatches. They can run inside the existing whole-pass TIME_ELAPSED query,
  never wait for results, discard abandoned dispatches, and are captured by the Windows benchmark
  scenario proof.
- The six-view 0.3.124 route produced thousands of valid samples per interval with zero ring-full
  skips or target conflicts. Split-far culling measured 25 us at both p95 and p99 in every settled
  interval; the largest interval maximum was 108 us. Even deleting the pass would save only about
  1% of the route's 2.3717-ms average frame, and the proposed two-tier test could save only part of
  it while adding its own whole-section work. Two-tier cluster culling is rejected.
- Warning-free Release and Debug builds pass, along with 5,381 fast assertions and 1,575
  documentation checks. The verified
  14-entry 0.3.124 package contains no PDB and was copy-installed with matching SHA-256
  `484F058D54BDD92408C52C9BA4A4EEDE2411653C1587EC80F948DDFAFF592867`. Assist protocol 1, blob
  format 4, and database schema 6 are unchanged.

## 2026-08-27 - Surface-only cave culling accepted in 0.3.121; command clarified in 0.3.122

- The owner narrowed the product requirement to geometry visible from the ground surface. Hidden
  cave connectivity has no value merely because it joins entrances, so route/backbone retention was
  removed from the runtime decision. The proposed background global graph, masks, global fluid
  classification, and invalidation machinery were closed as superseded rather than implemented.
- The shipping rule now combines a terrain-derived 64-block daylight envelope with exact straight
  surface sight. It makes no sea-level assumption, does not follow bends, and stops sight at solid
  terrain.
- Version 0.3.118's first sight pass plugged the middle of a long straight mountain tunnel because
  both mouths were outside the local 3x3 window. Version 0.3.119 preserves an uninterrupted line
  crossing the complete window, accepting that a globally sealed straight corridor can also fail
  open. Recorded as G114.
- Version 0.3.120 added a one-block vertical guard for uneven tunnel floors. On the owner's
  direction, 0.3.121 superseded it with a four-block solid-stopped halo through all 26 directions.
  The final halo cost about 2,250 estimated vertices, 0.15% of a 1,554,740-vertex real-cache sample,
  with effectively unchanged paired harness wall time. Recorded as G115.
- The final reach sweep on that sample measured 26.88% removal at 64, 25.58% at 96, and 22.12% at
  128. Relative to 64, the larger reaches retained 1.30% and 4.76% of baseline geometry. The owner
  chose 64, closing the last global-plan measurement decision.
- The owner reported one same scene looked visually identical while increasing from about 350 FPS
  to about 400 FPS with culling enabled, accepted the tunnel fixes, and directed cave culling to
  default on. This is qualitative one-machine evidence, not a controlled benchmark.
- Version 0.3.122 renames the command from `.vhcaves` to `.vhcavecull` with no old-name alias. The
  no-argument report, `on`/`off` remesh, `VINTAGEHORIZONS_CAVE_CULLING=0` fallback, and client-log
  retention telemetry remain.
- Warning-free Release builds of the mod and benchmark project, 5,368 fast assertions, and 1,570
  documentation checks pass. The verified 14-entry 0.3.122 package was copy-installed with SHA-256
  `F971FC4643016AC2EB5A07C8702453C2E31C01257425BB826E51B805F05D9800`; no game process was launched.
- Assist protocol 1, blob format 4, and database schema 6 are unchanged.

## 2026-08-26 - Retention telemetry shipped in 0.3.116, so a surviving cave names its own reason

- Session 58 required that reason telemetry precede any further cave funding: the aggregate
  `.vhcaves` line could show that caves survived but not which safety rule kept them, and the
  candidate reasons imply completely different fixes.
- `LodCaveCull` now carries a pooled per-cell provenance byte beside its light values and tallies
  every subterranean cell of each window's centre section into six reasons: removed and filled, lit
  by daylight, backbone between known terminals, backbone with an unknown-territory terminal, no
  opaque fill material, and unclassified water. Each row reports cells, share, a face-area estimate
  and cells per section.
- `.vhcaves` with no argument writes the block to the client log under `caves:` because game chat
  cannot be copied; the toggle resets the tally beside the existing timing reset.
- No cull decision changed. The accounting reads the finished classification, walks only the centre
  section so terrain is not counted nine times, and the single ordering change seeds the same cells
  to the same values. `CaveCullChecks` grew from 23 to 36 assertions pinning exact counts.
- Warning-free build, verified and copy-installed 0.3.116 package; SHA-256
  `AE3291B9CA12A0EC5583A197A284B232630DB75AE287767F12A1046A8A15F7D1`. **Not yet run in game**, and
  its live cost was never isolated.

## 2026-08-26 - The global cave classifier priced offline, and route tightening found the real limit

- Built `CaveSpanGraph`, an offline whole-cache prototype of the architecture Session 58
  recommended: maximal vertical air spans as nodes, edges only where adjacent columns' spans overlap
  in Y, exterior above each captured column, contiguous portal-adjacent spans as one portal
  identity, portal-only daylight flood, and a separate fluid graph. Measured over the owner's real
  cache: 4,637 level-0 sections, 27,456,106 air spans, 5,439,699 water spans, 51,310,867 edges.
- **Iteration 1.** The global rule alone removes 30.8% of estimated subterranean geometry against
  the shipping local rule's 30.3% - only +5.4 pp - while keeping 29.5% as undecidable. Cause:
  "unknown" is a property of a whole component, only 0.2% of captured columns sit beside something
  uncaptured, and the largest of 386,066 components holds 18,466,178 of 27,456,106 spans.
- **Iteration 2.** Treating every frontier contact as a pseudo-portal, the stance the shipping rule
  already takes at its own window wall, deleted the undecidable verdict entirely and gained
  **0.2 pp**: route retention rose 9.3% -> 34.2% as that geometry moved intact into the multi-portal
  branch. Attribution was made exact by running the flood and peel twice, once from real mouths and
  once from all terminals, charging the difference to the frontier. Recorded as G111.
- **Iteration 3.** Bounding a route to spans within slack `W` of a shortest mouth-to-mouth path
  roughly doubles removal: **62.9% at W=32 k=2, reach 32** (63.8% with the local rule), route
  retention down to 3.6%, curve flattening below W~=32, and the local/global safety disagreement
  collapsing 79% from 3,018,736 to about 620,000 cells. Route retention proved to be deep interior
  hundreds of blocks from any mouth, not passages. Recorded as G112.
- The sightline/tortuosity variant measured about +0.2 pp and was dropped from the runtime design;
  its fixtures were kept. Enclosed water is worth 0.4 pp - fluid is 57% of subterranean cells but
  7.9% of the geometry.
- Both frontier stances remain selectable and reproduce their whole-cache numbers byte-identically
  across every refactor, which is what makes the iteration comparisons legitimate. `CaveSpanChecks`
  stands at 98 assertions; the full fast tier passes 5,278 with zero failures.
- All figures are harness-measured floors in an upper-bound unit (`faces x 4`, and the flood never
  charges for climbing). Nothing global has run in game.

## 2026-08-26 - Cave-culling sign defect fixed and human-proven in 0.3.114

- Source-traced Session 57's in-game reversal to inconsistent geometry coverage. `LodCaveCull`
  rebuilt the current section with selected air filled, while `LodMesher` compared vertical faces
  with the original current/neighbour snapshots. Filled adjacent cave columns therefore saw old air
  and manufactured internal and cross-section walls.
- Added `LodCaveCull.Prepared`, which owns the rebuilt self snapshot and the matching 3x3 boundary
  classification for one mesh build. Internal comparisons now read the rebuilt self; external side
  collection folds in effective filled coverage from the immediately adjacent neighbour column.
- Changed `cavefield --shipping` to exercise `LodMesher.BuildMesh` with culling enabled instead of
  pre-filling away the integration boundary. Added multi-column and cross-section seam regressions.
- Human-validated at the same settled 1,730 meshes: 88,606,884 to 66,372,948 opaque vertices
  (-25.1%) and 1,895.7 to 1,427.7 MiB (-468.0 MiB). The owner reported that it works. This closes
  Session 57's top-priority sign defect and supersedes the greedy-colour lead as its diagnosis.
- Warning-free build and verified, copy-installed 0.3.114 package; SHA-256
  `AED61A89F84528B52FFBC1595C1C4EF77255BD1F873A69C42B364E9BE26A7871`.

## 2026-08-26 - Local coarse/backbone cave refinement measured and bounded in 0.3.115

- On new branch `codex/cave-culling-refinement`, extended the light classifier through L4-L6 with
  an approximately four-column effective reach and replaced whole-component restoration with a
  conservative terminal-to-terminal bridge-tree backbone. Added an opaque-only fill safeguard
  after the first L3 audit found one water fill.
- The cave suite passes 23 assertions; the complete Release fast tier passes 5,167 and the build is
  warning-free. Real-cache L4/L5/L6 sampling removed only 1.7%/0.5%/0.3%. No audited coarse fill
  used water or thin material after the safeguard.
- Human live result at the same settled 1,713 meshes: 86,884,340 to 64,791,952 opaque vertices
  (-25.43%) and 1,858.7 to 1,393.7 MiB (-465.0 MiB). This is only roughly 0.3 percentage points
  beyond the accepted 0.3.114 result and matches the owner's report that the refinement made little
  apparent difference.
- First cave-worker cost measurement: 1,713 sections, 44.984 ms mean and 149.648 ms maximum for the
  complete preparation pass, about 77 seconds aggregate worker CPU. It runs in parallel and cannot
  be attributed solely to the refinement because 0.3.114 lacked the same timer.
- Source review of surviving dry/flooded caves established the approach boundary: a recentered
  3x3 fail-open window cannot prove a large network globally sealed; frontier patches are not real
  portal identities; wide natural cave topology rarely exposes removable bridges; and water is
  stored as occupied geometry rather than cavity air. A global cross-section vertical-span graph,
  real surface portal identities, separate fluid connectivity, conservative coarse masks, and
  reason telemetry are the recommended next direction. None is implemented or approved.
- Verified, copy-installed 0.3.115 package; SHA-256
  `69C6E8FAA2B0D3E2AFCAB3B385FC6E68A4398B507167A890FC425F194FEB9671`. Source remains uncommitted.

## 2026-08-26 - Aggregate subtree bounds shipped and answered in 0.3.107

- `LodSubtreeHeights` gives every quadtree node the combined vertical extent of the meshes resident
  beneath it, maintained by a bottom-up recompute of the changed node's ancestor chain on each mesh
  publish and removal - at most seven nodes of four child lookups. Recomputing rather than
  accumulating is what makes removal exact, since a union has no inverse. The aggregate covers
  RESIDENT meshes, which is safe because only a node with a mesh is drawn and mesh demand comes
  from the radial planner rather than this walk (G8).
- Measured in game over five views: 2 to 20 nodes rejected per frame against the 33-74 the walk
  already rejected horizontally, worst single frame 131.
- **Closed as answered rather than pending.** At a leaf the aggregate box contains the per-section
  box shipped in 0.3.58, so it can only reject a subset of what that test already rejects; three of
  five views rejected only single-mesh nodes, and the one that rejected real branches was pointed
  at sky and drew 2 sections. The quadtree walk it speeds up costs 44.3 us of a roughly 2000 us
  frame. Kept because it is free and keeps those leaves out of the draw list. See G103.
- Deliberately NOT used in `AllVisibleChildrenCovered`, which decides whether a parent may stop
  drawing its coarse mesh over a quadrant rather than what is drawn. A child holding only a deep
  cave mesh would be rejected vertically, the parent would descend believing the quadrant covered,
  and the surface would become a hole. Pinned by
  `StaticAssetChecks.SubtreeBoundsStayOutOfTheCoverageGate`.
- `.vhsubtree` reports what the aggregate rejected and resets its counters for a single view;
  `.vhsubtree heights` reports the floor and ceiling of every RESIDENT mesh, which the periodic
  `section heights:` line cannot do because it measures meshes published in an interval and a
  settled world publishes none.

## 2026-08-26 - The tall-culling-box cause is not phantom seam walls

- Settled reading over 1,713 resident meshes: mean 188.9 blocks tall, 49.2% of the 384-block world,
  mean floor y=19.7, and 81% of floors below y=32. Floors rise from y=5.7 during fill-in, so seam
  repairs do work.
- **Disproved:** that walls left by sections meshed before their neighbours arrived were dragging
  the boxes to bedrock. Only 10.6% of resident meshes still carry a guessed edge against 37% with
  floors at bedrock, so missing neighbours cannot account for most of it. The cause is buried cave
  geometry, which is what sent the session to `LodCaveCull`.
- The earlier y=5.7 figure was a warm-up measurement: the periodic line's only ever-reported
  interval was the first thirty seconds after joining.

## 2026-08-25 - Packed timing and selected-only regional retention complete in 0.3.105

- Ran a controlled expanded/packed/packed/expanded matrix with clusters pinned off so packing was
  the only changed renderer stage. All 24 viewpoints settled without timeout. Expanded averaged
  2.4392 ms and packed 2.4367 ms; the -0.10% delta is below repeat variation, establishing parity
  rather than a speed claim.
- Updated the Windows runner for current split-near/split-far GPU telemetry, upload tails, and each
  regional arena's live/committed bytes. Hash-bound CSV evidence is tracked under
  `bench/results/2026-08-25-phase9-packed-memory`.
- On the owner's decision, the regional mirror now retains only the selected expanded,
  whole-packed, or clustered-packed representation. Missing selected data or any allocation,
  upload, shader, or draw refusal uses the ordinary per-section legacy mesh rather than requiring
  another regional copy.
- The route's product-default clustered copy was about 90.33 MiB live against about 833.7 MiB for
  all three old regional copies, removing roughly 89% of duplicate regional live bytes. This is not
  total-process memory savings because the legacy mesh fallback remains resident.
- Warning-free Release build and 5,104 assertions pass. The verified 0.3.105 package has SHA-256
  `13975952ED56D178B0AE61571B9164682F9F36746199954A8F9D1EC1FEFAE9AE` and was copied beside the
  preserved rollback builds. No wire, blob, or schema meaning changed. Phase 9 settings/lifecycle
  and forced-legacy coverage remain.

## 2026-08-25 - Phase 9 failure-injection surface built in 0.3.104

- Returned the development identity from the premature 0.4.0 promotion to 0.3.104, the next patch
  after the last 0.3.x artifact. No changed binary reused 0.3.103.
- Added one-shot arena, fast-shader, depth-copy, and indirect-draw failure injections plus an
  isolated-runner parameter that records the chosen boundary in `scenario.json`.
- The injections enter existing fail-open routes rather than issuing deliberately invalid GL:
  arena/shader/draw select established rendering, while depth-copy failure leaves the complete
  indirect candidate set unculled.
- Warning-free Release build and 5,083 fast assertions pass. The verified 0.3.104 zip was copied
  into the Mods folder without removing 0.3.103 or 0.4.0. Because 0.4.0 sorts higher, an ordinary
  launch will still select it.
- All four injections passed the frozen six-viewpoint `bodanboys` route with zero settle timeouts.
  Arena refused setup with legacy unchanged and then recovered on retry; shader stayed established;
  depth-copy disabled HZB while packed multi-draw continued; draw disabled both indirect drawers
  for the session while expanded/established rendering completed the route. This is automated
  game-backed evidence on the primary AMD system, not human-watched or cross-driver evidence.

## 2026-08-25 - Two GPU evidence tasks retired by owner decision

- Retired, without completing, the corrected-mapping suppression/FPS re-measurement. The older
  ridge figures remain historical and cannot be quoted as the current 0.4.0 effect size.
- Retired, without completing, the second-GPU/driver run. Acceptance remains specific to the
  primary AMD driver and no portability claim follows from the scope decision.
- Neither retirement closes Phase 9. The paired packed route, final regional-memory policy,
  settings/lifecycle coverage, injected failure fallback, and representative forced-legacy run
  remain the plan's hardening work.

## 2026-08-25 - GPU terrain renderer accepted in play and promoted to 0.4.0

- The owner played 0.3.103, the first build drawing cached terrain through the GPU path by default
  and the first without the 0.3.99 sky guard, and reported the picture correct and performance a
  large improvement. This closes the visual and motion gate on the primary driver in ordinary play -
  the gate that had failed repeatedly since Phase 6.
- Recorded as qualitative acceptance on one machine with no figure attached, because none was
  measured. Every suppression and frame-rate number in the repository still predates the 0.3.101
  mapping fix and remains flagged as historical rather than current.
- Verified before promoting that none of the retired diagnostics is required by any open TODO item.
  All thirteen environment overrides survive, as do the live cull telemetry, the GPU stage timings,
  the section-height distribution and vertical-cull counters, the distance-band report and the
  offline `HzbField` harness. Only switches were removed. The subtree-vertical-bounds item will want
  a new toggle of its own, which is new instrumentation rather than a resurrection.
- Recorded the two things that did become slower to diagnose: isolating culling from batching now
  needs an environment variable and a restart rather than one command, and a flicker recurrence
  would mean restoring the capture from git.
- Version 0.4.0 promoted from the accepted build with no code change beyond the two version strings,
  packaged, verified and installed copy-only. `CLAUDE.md`'s patch-only versioning rule was amended
  to name owner-directed milestone promotions rather than being silently broken.
- Still open and unchanged by the acceptance: a second driver has never run the fast path, the
  paired packed route is untimed, and no current suppression or frame-rate figure exists.

## 2026-08-25 - The GPU terrain path becomes the default and the staging scaffolding is removed

- The owner read 0.3.102's new counter: 169,994 perimeter-guard refusals over 2,495,527 sampled far
  commands (6.8%), against 660,943 culled (26.5%). Every refusal was a command the depth test had
  already proved hidden and the guard drew anyway, so removing it takes far-command suppression to
  33.3% in that sample. Session 51 predicted zero; that prediction was wrong and is withdrawn. With
  the rectangle corrected the guard inspects a genuinely outside ring of texels and trips on any far
  piece with exact clear sky within one texel of its outline, which near a ridge is common. The
  guard is deleted.
- The same log confirmed 0.3.102 healthy on the primary driver: 0 degenerate verdicts, meaning the
  base-size fail-open passes rather than misfires, and 34,868 of 34,868 pyramid builds completed.
- It also corrected the display assumed by sessions 50 and 51. The owner runs 1920x1080, so the
  texel-mapping defect began at pyramid level 4 vertically and also affected width from level 8 -
  wider than the 2560x1440 write-up implied. G96 now states the rule and uses the real display.
- On the owner's decision, every stage of the path defaults on: regional arenas, batched indirect
  drawing, the depth pyramid, GPU culling, the same-frame near/far split, packed quads and clusters.
  Environment overrides flipped from opt-in to opt-out so the benchmark harness can still pin either
  side of a controlled comparison. Capability, shader, allocation and draw failures still select the
  established renderer in the same frame.
- Eight staging commands were retired with the code behind them: `.vhphase8`, `.vhindirect`,
  `.vhpacked`, `.vhclusters`, `.vhcull`, `.vhlate`, `.vhheight` and `.vhflicker`, plus the phase-8
  preset helpers and the entire armed flicker-capture machinery - shader buffer and uniform, the
  eight-slot fenced readback ring, the CPU transition tracker and its checks. `.vhgpu` remains as
  the single saved in-game off switch and `.vhhzb` remains for reading the depth report.
- Checks were inverted rather than dropped: fresh-install defaults now pin ON with the reasoning
  that changed, the retired commands are pinned absent, and the surviving switches pinned present.
- Version 0.3.103 packaged, verified and installed copy-only. Built and harness-tested only, and
  taken deliberately ahead of Phase 9's second-driver and motion gates.

## 2026-08-24 - Post-fix cleanup: rejected diagnostic removed, sky guard made accountable

- `.vhsplitbias`, the far-bucket-only depth-margin search, is removed together with
  `DepthBiasForSteps` and `MaximumDiagnosticDepthBiasSteps`. Its 4/16/64/256 comparison was
  answered by finding the real cause in 0.3.101; both buckets use the established four-step margin,
  which was already the default, so no shipped verdict changed.
- The 0.3.99 one-texel sky perimeter guard is retained but now counts its own refusals. A word
  appended after the distance bands in the live cull telemetry records every far cluster the
  perimeter refused to hide, and `.vhhzb` prints it even at zero. Deleting the guard is now gated
  on one ordinary session reading zero rather than on the argument that the mapping fix made it
  redundant.
- The box test fails open when `textureSize(hzb, 0)` is not `ivec2(screenWidth, screenHeight)`.
  Pixel anchoring reproduces the pyramid's mapping only while those agree; the check sits in the
  shader because the C# call site passes the pyramid's own fields and could only compare a value
  with itself.
- The cull program's ten uniform locations resolve once at link time instead of by name per
  dispatch.
- The `HzbField` widening figure was re-measured against the corrected mapping and the earlier
  same-day annotation calling `25.0%` an overstatement was withdrawn as unmeasured. Four runs gave
  18.4% and 25.6% at a 350-block modelled vanilla distance and 16.2% and 23.8% at the configured
  192 blocks. The camera seed alone moves the figure about seven points, so the old value sits
  inside its own noise; it is now recorded as a range with its conditions, and the choice of eight
  texels rests on the wide-4/wide-8/wide-16 ordering that held in every run. Sixteen added 3.9 to
  5.4 points over eight rather than the 2.5 previously recorded. G98 carries the trap.
- Version 0.3.102 packaged, verified and installed copy-only. Built and harness-tested only: it
  changes the culling shader, and every failure path disables culling rather than hiding terrain.

## 2026-08-24 - Phase 8 precise-angle flicker diagnosed from source and fixed

- The depth pyramid halves each level with floor and folds the leftover odd row and column into its
  last texel, so a level-L texel covers exactly `2^L` screen pixels. Both copies of the occlusion
  box test scaled the projected rectangle by the level's texel COUNT instead, which is equivalent
  only while `levelSize * 2^level == screenSize`. At 1440 rows the chain reaches 45 and then 22, so
  from level 6 up the sampled rectangle fell one texel short at its far edge and skipped precisely
  the texel holding whatever lay beyond an occluder's silhouette. Terrain peeking over a ridge was
  declared occluded, against invariant 8. Screen width was unaffected because 2560 divides exactly
  at every selectable level, making the fault vertical only and pitch-sensitive.
- Under the same-frame split, one wrongly suppressed near command leaves the exact `1.0` clear
  value where its pixels belonged, and every far cluster whose rectangle covers that hole flips
  wholesale between `occluded` and `background` as sub-texel noise decides the near verdict each
  frame. That single mechanism accounts for the null margin ladder, the failed one-texel perimeter
  guard, why clusters multiplied the affected spots, and why `.vhcull off` stopped everything.
- The rectangle is now anchored in screen pixels and shifted down by the level, with the far edge
  clamped to the last texel so the odd-dimension fold is honoured, applied identically to the GLSL
  test and its C# mirror. The change can only widen the sampled region, so it strictly reduces
  hiding and cannot cause missing terrain.
- Gated on reproduction: a new fixture reduces a real 1440-row pyramid and pins the peeking box,
  the folded remainder, two exactly-divisible control levels, the nine-texel sampling boundary and
  a box in front of the occluder. The unfixed code failed exactly that one case out of 5,089
  assertions before the fix was written.
- Version 0.3.101 packaged and installed; the owner ran it and confirmed the precise-angle flicker
  is gone. G96 records the texel-footprint rule and G97 that a reference implementation mirroring a
  shader cannot catch a shared assumption.

## 2026-08-24 - Phase 8 value proved and flicker capture narrowed to real draw-state changes

- A controlled adjacent comparison measured 386 FPS under both `late` and `cull`; the known
  precise-angle flicker occurred only under `late`. This localized the artifact to far cached
  commands testing against the same-frame near cached depth, without rejecting the split or the
  cluster units that make cached-on-cached occlusion useful.
- Version 0.3.96 exposed a live far-only 4/16/64/256-step margin ladder. Every value behaved alike
  and clusters merely made more affected spots visible, rejecting a simple near-equality bias.
- Version 0.3.97 measured the exact live command stream rather than the separate whole-section
  shadow population. In the owner's ridge/end-of-map view, split-near removed 53.3% of commands
  and 52.9% of indices; split-far removed 80.5%/77.1%, reaching 92.4%/94.8% at 4-8k. FPS rose from
  roughly 340 to 460. The earlier 9.8% shadow figure was a different population and view, not a
  broken cull path.
- Version 0.3.98 added an explicitly armed, fenced per-command capture. A stationary run recorded
  8,416 split-far samples and 27,065,856 observations with no dropped readbacks or matrix drift.
  Its leading fixed identities alternated between `occluded` and exact-clear `background`, never
  ordinary visible depth.
- Version 0.3.99 added a one-texel clear-sky refusal around only the split-far test. The owner found
  the flicker still bad and clarified that most affected meshes are inside terrain, not at a sky
  silhouette. Its report also ranked 6,592 draw-safe `visible/background` transitions above 8,666
  real cull-state transitions. The sky guard is therefore a failed hypothesis, not a correctness
  result. G95.
- Version 0.3.100 captures split-near and split-far independently, tracks command presence before
  compute separately from verdict changes, ranks only transitions that can change drawing, and
  labels each offender by projected screen region. It remains view-wide because the exact camera
  angle generally cannot also place the defect under the crosshair. Eight asynchronous slots keep
  the diagnostic nonblocking and dormant until armed.
- A proposed texture barrier was withdrawn before implementation: the pyramid reads and writes
  disjoint, explicitly clamped mip levels, so the same-texel feedback requirement was not shown.
  A partially implemented crosshair capture was also fully reverted before the 0.3.100 build.
- The complete fast tier passes 5,073 assertions. `vintagehorizons_0.3.100.zip` was verified and
  installed without launching the game. Human capture and diagnosis remain open; no flicker fix is
  claimed.

## 2026-08-24 - Cache startup, panoramic refinement, appearance, and near priority accepted

- Source tracing turned a 75.1-second first-mesh join into a zero-work bootstrap fault: persisted
  rows provided keys, but the renderer refused to run the traversal that created their first load
  and mesh obligations. Out-of-frustum rejection separately made camera direction the demand
  authority. G92-G93.
- Version 0.3.92 introduced exact-row availability and a bounded eight-lane radial demand planner
  before the empty-mesh return. Camera orientation is absent; coarse coverage and nearer refinement
  advance as an outward wave under the existing asynchronous/no-hole policies.
- Version 0.3.93 added an independent under-player foundation through L0 after the owner found that
  moving could expose coarse cache beneath vanilla terrain. The owner accepted the spatial loading
  and sharpening behavior.
- Version 0.3.94 fixed the appearance race exposed by faster loading: late tint slots bypass the
  30-second seasonal cadence, and affected meshes retain their exact obligation until every tint
  they use is published. The owner accepted the proper-colour first reveal. G94.
- Version 0.3.95 gives the closest foundation 24 of 32 unresolved slots and six of eight new
  requests per frame. The outward reservation keeps eight/two, including one outstanding slot per
  radial lane. The owner reports everything good and accepts the final pacing.
- The complete fast tier passes 5,013 assertions; 0.3.95 was packaged, verified, and installed.
  Assist protocol 1, blob format 4, and database schema 6 are unchanged. Phase 8 resumes next.

## 2026-08-24 - Phase 8 cluster experiment and controlled preset ladder built

- Workers produce a second 4x4 packed stream with exact contiguous ranges and conservative local
  bounds. A separate bounded arena publishes it, and up to sixteen independently culled commands
  retain whole-section shader addressing and complete same-frame fallback.
- The first owner scene improved from roughly 360 to 390 FPS, but precise-angle flicker affected
  more normally shaped pieces. `.vhcull off` stopped every old and new case while clusters remained
  enabled, clearing geometry/range publication and isolating the shared HZB verdict.
- The CPU reference and both compute uses gained a four-step normalized 24-bit fail-open band,
  pinned by the existing one-ULP self-occlusion fixture. The complete cluster stack still flickered
  in the first valid 0.3.89 comparison and lost to the complete legacy baseline; this rejects the
  composition, not the earlier staged wins.
- Seven live controls became the cumulative `.vhphase8 off`, `batch`, `cull`, `late`, `packed`, and
  `clusters` ladder. Every preset assigns all prerequisites, reports/logs the exact state, and
  preserves filled arenas while moving among active stages. Only crossing `off` attaches/releases
  arenas. G89-G91.
- The first `late` result retained only the single older flickering section, not the numerous
  cluster flickers. Its 362 FPS observation is invalid because the 0.3.90 command unnecessarily
  re-meshed 1,678 sections; 0.3.91 fixes that transition but remains unplayed.
- The cluster suite contributes 1,048 focused assertions; the full fast tier passed 4,980 at that
  boundary. The cache startup/refinement priority is now resolved; Phase 8 resumes at `late` versus
  `cull`.

## 2026-08-24 - Phase 7 indexed packed quads accepted on the primary driver

- Greedy opaque rectangles now have an exact 12-byte regional form rather than four expanded
  vertices plus six indices (88 bytes). Workers emit it directly and a bounded companion arena
  publishes it behind `.vhpacked`, with expanded batching and the established renderer retained as
  same-frame fallbacks.
- The first draw-arrays backend in 0.3.85 matched the picture but reduced the owner's same-scene
  frame rate from about 300 to 260 FPS because it decoded six unique shader vertices per quad.
  That topology is rejected.
- 0.3.86 reuses one `0,1,2,0,2,3` index pattern and decodes four unique corners. The owner reports
  exact visual and FPS parity with packing off and on, accepting the format and draw topology on the
  primary AMD driver. Packing is neutral rather than a standalone FPS optimization in this scene.
- 3,911 fast-tier assertions pass, including 782 packed-format checks. Cross-driver evidence,
  paired-route telemetry, and removal of the temporary expanded regional mirror remain open; the
  next implementation branch is Phase 8 cluster subdivision.

## 2026-08-24 - Phase 6 same-frame split accepted

- Opaque cached terrain is divided into near and far buckets. The depth pyramid is rebuilt after
  the near bucket and the far commands are classified against that same-frame picture.
- The previous-frame path's stale-picture policy, camera-delta re-base and turning guard are
  removed rather than tuned; their only purpose was to make an older picture usable.
- The owner played 0.3.84 and reported that the flickering is gone and it runs very well. This
  closes Phase 6 on the primary machine. Non-AMD coverage and controlled timing remain ordinary
  portability/performance debt, not reasons to reopen the stale design.

## 2026-08-24 - Phase 6 measured, built, played, and redirected

- **Phase 5's cost and correctness halves are both closed.** Culling is confirmed on hardware
  (`67008 dispatches over 1733784 commands, last frame's commands were culled on the card`), the
  depth work costs about 25us of GPU time a frame, and the picture has been human-played across
  four viewpoints - including a bird's-eye view of 27,000 sections with no legitimate occlusion
  available, where it suppressed none. A non-AMD driver and the head-to-head against delayed
  occlusion remain open and are recorded in `dev/TODO.md`.

- **The GPU arena ceiling is derived from the player's draw distance.** The fixed 256 MiB was
  refusing 322 sections and capping the batched path at 35% coverage; the owner measured 300 to
  480 FPS after the change, at 100% coverage with zero failures. G81.

- **GPU timing is available in an ordinary session**, and a pass that did not run no longer files
  a near-zero sample. G80.

- **The classify pass no longer discards the work it pays for.** It read 2 of 2,212 dispatches at
  149us a frame; it now keeps its fence until signalled, never dispatches while a result is
  outstanding, and costs about 1us. G79.

- **Phase 6's option 3 (previous-frame depth) was built, measured and then rejected.** From an
  ordinary hilltop it turned 0% hidden into 8/20/35% by band at the same cost, which is the
  strongest result the phase produced. It was rejected anyway: the owner saw mid-screen flicker
  while turning, and mid-screen means staleness is not containable by a guard. Phase 6 continues
  with the near/far split. The pyramid, cull shader, classifier, arena sizing and most guards
  carry over; the turning guard and the camera-delta re-base do not. G82.

- **The offline harness gained the modes that made the choice arguable without a playtest**:
  `--occlude-all`, `--motion b,d`, a self-occlusion meter, and a stale-versus-fresh safety
  comparison whose floor is exactly zero by construction.

## 2026-08-23 — Phase 3b closed, Phase 4 answered, Phase 5 built and culling frames

- **Phase 3b (section vertical extent) is complete and human-played.** Sections record how
  tall their drawn geometry is and the established renderer culls with that instead of a
  bedrock-to-sky box. Shipped 0.3.58; the open TODO section that tracked it is retired.
- **Phase 4's open question is answered.** Wider sampling beats cluster subdivision by roughly
  two to one and changes only the test. Measured offline over the owner's real cache at his
  own view distance, two seeds, 128 views, and then confirmed in game: 248 of 404 hides exist
  only because of the widening.
- **The measurement moved off the owner's machine.** `HzbField` reconstructs the in-game
  measurement from a cache database with no game process, in under a minute, and reproduced
  the game's own 0-1k figure to within a point at matching settings.
- **Phase 5 is built and has drawn culled frames.** Same-frame suppression - the card zeroes
  indirect draw commands between their upload and the multi-draw - confirmed active on an RX
  9070 XT. Its cost/benefit gate remains open; see `dev/TODO.md`.
- **Fixes carried along:** the GL state guard restores both indexed SSBO slots rather than one;
  the widening counter no longer sits behind a gate that made it structurally zero; `.vhcull`
  writes its status to the log; the batched path releases the occlusion-query objects it had
  been retaining unused.

## 2026-08-17 — documentation foundation

- Reviewed the supplied source with a main-thread performance lens.
- Associated the working directory with the user's GitHub fork as `origin`.
- Located and adopted the lifetime-tiered documentation workflow used by the Layout project.
- Preserved the supplied design and M4/M5 status documents in a dated superseded archive.
- Established the working agreement, architecture, gotchas, current status, TODO, compatibility ledger, plan, session records, and documentation checker.

## 2026-08-17 — fork reconciliation

- Matched the supplied source to fork commit `27e5e6a` by file hashes.
- Attached `codex/main-thread-performance` to `origin/master` release 0.2.1 at `f8d4b03`.
- Preserved pre-reconciliation files, restored the fork's newer source/tests/scripts, and retained the tiered documentation changes.
- Rebased the performance plan and current status around fixes already present in 0.2.1.
- Made the documentation checker portable across Windows PowerShell 5.1 and PowerShell 7; both hosts pass 153 checks.

## 2026-08-17 — main-thread instrumentation and asynchronous mip propagation

- Repaired the Windows SQLite stale-version fixture and completed all fast suites against the installed game.
- Added low-overhead percentile/hitch telemetry for client tick, pipeline, and render phases plus projection-reset and upload-byte counters.
- Added a Windows-native isolated rendered benchmark runner with pidfile safety and graceful client/server shutdown.
- Reproduced synchronous mip propagation at 20–22.5 ms p95, 32.5–35 ms p99, and 103.1 ms maximum on the game tick.
- Moved mip boundary sorting/merge construction to a bounded dedicated worker with world epochs, content revisions, stale/failure retry, and parent pins.
- Added regression checks for immutable worker construction and child mutation during in-flight work.
- Completed two before and two after route runs; after runs ended with no ≥25 ms game-tick hitches and no mip backlog/errors.

## 2026-08-17 — incremental discovery and retry-safe requests

- Moved integrated-singleplayer sibling-cache key enumeration to a dedicated read-only SQLite connection and below-normal reader thread.
- Added coarse background scans that publish only newly discovered keys in bounded immutable batches; unchanged scans produce no game-thread work.
- Applied each incoming server manifest chunk once and stopped re-enumerating the retained remote-key set every tick.
- Replaced implicit local-offer bookkeeping with explicit installed, retryable-miss, and unavailable outcomes.
- Restored retryable server requests to the owning pipeline with a monotonic cooldown and bounded roughly one-minute retry window.
- Cleared queued manifests between worlds and stopped the local reader during both normal world leave and mod disposal.
- Expanded the full game-backed fast tier to 728 passing assertions.

## 2026-08-17 — cached bounds and stable projection

- Replaced the per-frame scan of every opaque mesh with cached horizontal world-space
  bounds covering both opaque and water mesh keys.
- Expanded bounds in constant time on installation and deferred one exact rebuild after an
  extreme mesh removal; ordinary far-distance calculation is independent of mesh count.
- Quantized the applied camera far plane upward in 512-block steps, with immediate growth
  and a five-second stable cooldown before shrink.
- Preserved the continuous shader far edge, vanilla-view safety margin, explicit `.vhfar`
  cap, and world teardown reset.
- Added 30 focused assertions and expanded the full game-backed fast tier to 758 passing
  assertions across 19 suites.
- Built and structurally verified an ignored local Release ZIP for human playtesting.

## 2026-08-17 — smoothed periodic work and bounded client installs

- Replaced one-second sweep and transient-generation batches with 50 ms fractional
  allowances, 1 ms issue deadlines, and at most 16 new probes per tick.
- Replaced one-second server-assist serving with fair per-player/global allowances and a
  2 ms serving deadline; explicit unavailable refusals now drain gradually too.
- Added delayed-tick-safe fractional credit so configured rates remain accurate without
  releasing catch-up work after a slow tick.
- Time/byte-bounded server arrivals, integrated-singleplayer foreign blobs, and completed
  background loads at 2 ms / 512 KiB per owning-thread pass.
- Guaranteed one oldest FIFO item can progress even when it alone exceeds the byte limit.
- Added interval item/byte, pending-byte, and oldest-age telemetry for concrete install
  queues plus stable structural byte estimates for background-loaded sections.
- Added 29 focused assertions and expanded the full game-backed fast tier to 802 passing
  assertions across 21 suites.

## 2026-08-17 — off-thread foreign decode and allocation telemetry

- Moved network and integrated-singleplayer foreign blob inflation and structural parsing
  from the game tick to separately bounded queues on the storage owner.
- Kept live block resolution, classification, recolouring, skip filtering, and publication
  on the owning thread under the 2 ms / 512 KiB install policy.
- Added world epochs, failure isolation, local-win rejection, and request-slot retention
  through actual publication.
- Preserved the foreign reload fallback until storage acknowledgements can prove an
  adopted row durable.
- Added opt-in, per-owner managed-allocation totals and worst-call deltas for client tick,
  pipeline, and render phases without charging counter reads to phase elapsed time.
- Added 75 focused assertions since Session 6 and expanded the full game-backed fast tier
  to 877 passing assertions across 21 suites.
- Built a local test ZIP; a brief human playtest reported a noticeable subjective
  improvement, without a controlled before/after measurement.

## 2026-08-17 — continuous benchmark route and camera correction

- Extended the benchmark route format with elapsed-time position and camera trajectories
  while preserving fixed-waypoint compatibility.
- Added a four-leg, 1,600-block continuous movement route with one full camera turn per
  leg and regression checks for interpolation, angle mapping, and loop continuity.
- Corrected the harness from a false zero-centred pitch assumption to Vintage Story's
  PI-centred camera representation and pinned both mouse axes.
- Reclassified old sky-biased route evidence: its capture/pipeline/mip comparison remains
  useful, but its render load, screenshots, and visual claims do not.
- Completed corrected terrain-facing static and moving integration smokes with graceful
  isolated shutdown and no mod errors or tick hitches.
- Preserved the four short mip before/after CSVs under `bench/results` with their evidence
  limits and kept the large reproducible sandbox ignored.
- Made the Windows runner's PowerShell 7 requirement explicit.
- Added 23 benchmark-route assertions and expanded the full fast tier to 900 assertions
  across 22 suites.

## 2026-08-17 — continuous route evidence and bounded capture publication

- Ran and preserved the corrected 30-second-leg movement/rotation route with one warm-up
  and two measured laps, including hardware, graphics, view-distance, mod-config, and CSV
  context.
- Reproduced capture publication at 12.038 ms maximum and established it as essentially
  the whole worst measured game tick on that route.
- Time/byte-bounded capture publication at result boundaries under the shared 2 ms /
  512 KiB policy while retaining the eight-result ceiling and oldest-item progress.
- Counted queued/in-progress capture jobs plus completed/deferred results under one
  24-item backpressure cap and made ordinary scheduling respect the exact remaining capacity.
- Added result item/byte/age telemetry, worker-side raw-run byte estimates, and world-epoch
  rejection for results published after teardown.
- Repeated the full route: capture maximum fell to 5.732 ms, backlog stayed within 9
  results / 0.70 MiB / 93 ms, and zero ticks reached 25 ms.
- Preserved both full-route CSVs and their evidence limitations under `bench/results`.

## 2026-08-17 — warm-cache route classification and human review

- Established that the full Session 9 route crossed terrain already present in the VH
  cache and reclassified its evidence as warm-cache traversal rather than new exploration.
- Preserved the measured capture-publication comparison because both runs directly
  reported live capture results and owning-thread publication cost.
- Recorded the human verdict that movement and rotation looked good and smooth with no
  noticed clipping or turn-around stalls on that route.
- Closed the warm-cache visual-review task and replaced it with explicit unseen-terrain
  validation whose pre-run cache absence must be proven.

## 2026-08-17 — uncached capture-frontier evidence

- Replaced a self-overlapping cold-cache loop scenario with a one-way 1,600-block route
  that continues the capture frontier for roughly 1,344 blocks beyond its initial streaming
  footprint.
- Added an opt-in post-measurement endpoint cooldown so queue convergence can be observed
  without changing recorded frame samples or existing benchmark defaults.
- Completed two independently reset client-cache runs with zero VH game ticks at or above
  25 ms; worst ticks were 15.790 and 10.950 ms.
- Kept capture backlog within 20 results / 1.61 MiB / 234 ms and 11 results / 0.89 MiB /
  62 ms; the cooldown established zero pending capture, mip, render, save, and storage work.
- Preserved both CSVs and scenario limitations under `bench/results`, including the human
  correction that compact later legs can overlap coverage produced earlier in the same run.

## 2026-08-17 — server telemetry and instrumentation overhead

- Added p95/p99/max, hitch, managed-allocation, queue-depth, and oldest-age telemetry for
  the server capture pipeline, sweep, transient generation, and assist serving.
- Added isolated runner controls for server-mod scenarios, auto-command generation starts,
  and genuine stats-disabled A/B runs.
- Separated auto-unpause from allocation telemetry so unattended stats-off runs are real.
- Added a stationary route and preserved three alternating on/off pairs. The two warmed
  pairs measured about 0.7% lower average FPS and 1.0% lower median FPS with stats at
  roughly 445 uncapped FPS; inconsistent 1% lows support no tail claim.
- Completed a server-mod sweep smoke that emitted the new interval lines and shut down
  gracefully; assist blob/send and generation paths remain runtime-unexercised.

## 2026-08-18 — warm-cache join and completed sweep evidence

- Added non-destructive warm/cold client-cache guards, pinned server-config installation,
  required server terminal-text validation, and portable scenario-provenance JSON to the
  Windows isolated runner.
- Added fixed-view warm-join and completed-sweep routes plus a 24-chunk, 32-column/s sweep
  configuration that excludes assist serving and transient generation.
- Completed a warm join with 558 cached sections, no 25 ms Vintage Horizons tick, and a
  181-section / 51.93 MiB background backlog that drained by 30 seconds.
- Completed a 3,249-position sweep in about 68 seconds: 1,018 existing columns loaded,
  377 frontier columns skipped, nothing generated, and 256/256 sampled absent positions
  remained absent. Reported server ticks stayed below 25 ms.
- Preserved both CSVs, scenario records, context, and evidence limits under
  `bench/results/2026-08-18-join-sweep`.
- Expanded the full game-backed fast tier to 911 passing assertions.

## 2026-08-18 — completed generation and saturated assist evidence

- Added semantic runner guards for active warm/cold server cache state, completed
  transient-generation counters, and saturated live-assist receipt/installation.
- Completed a radius-8 transient run with 289 generated columns, zero failures, and
  256/256 sampled absent positions still absent from the savegame.
- Reproduced an early-join server-assist stall: 16 sections requested, zero received, and
  zero server blob/send work despite a 514-section active server cache.
- Fixed the 50 ms serve loop to retain bounded requests while a joining player is not yet
  exposed as `Playing`; the disconnect event remains responsible for real cleanup.
- Repeated the unchanged scenario with 395 requested/received/installed sections, zero
  declines, and fully drained client transfer/publication queues by 30 seconds.
- Measured server blob reads at 3.75/17.5/68.755 ms p95/p99/max and preserved before/after
  scenario proofs under `bench/results/2026-08-18-generation-assist`.
- Expanded the full game-backed fast tier to 933 passing assertions.

## 2026-08-18 — off-thread server-assist blob reads

- Replaced owning-thread server SQLite blob reads with a bounded dedicated reader that
  owns an unpooled read-only connection and prepared command.
- Preserved per-player request/send order with session-tagged ordered batches; stale
  results cannot cross disconnect/reconnect, and failures return explicit retryable state.
- Removed the shared writable-store blob command and exposed only the server cache path to
  the assist reader.
- Added FIFO, cap, exact-byte, miss, failure, and handle-lifetime regression coverage;
  the full game-backed fast tier increased to 964 passing assertions.
- Repeated the cold-client/warm-server 64/s scenario: 395 sections were requested,
  received, and installed with zero declines and all 16 request slots exercised.
- During a 17.481 ms reader call, owning-thread assist service peaked at 0.989 ms, proving
  the database wait no longer blocks that thread. A separate 32.450 ms service outlier
  occurred with sub-0.2 ms reads and remains a different attribution target.

## 2026-08-18 — mip convergence soak and restart proof

- Added a Windows-runner guard that requires a fresh semantic client sample with zero
  capture prerequisites/results, worker errors, mip obligations, unsaved state,
  asynchronous loads, and storage backlog/errors.
- Ran a 120-second, 1,600-block warm-cache route that loaded 405 sections, captured 2,401
  columns, produced no 25 ms Vintage Horizons tick, and converged completely during a
  45-second cooldown.
- Restarted with fresh server/client processes against the resulting 29,982,720-byte
  cache; 601 sections loaded and the guarded pipeline/storage state converged again.
- Preserved both CSVs, scenario records, context, and limitations under
  `bench/results/2026-08-18-mip-soak`.
- Kept active-work interruption and integrated-singleplayer recovery open rather than
  treating graceful restart as equivalent evidence.

## 2026-08-18 — active mip interruption and durable recovery

- Added an opt-in storage marker emitted only after a row with `ApplyToParent=1` is
  durable, plus a writer hold that prevents the clearing snapshot from racing the runner.
- Added PID-verified client interruption and restart guards to the Windows isolated runner.
- Interrupted one durable level-0 obligation, restarted against the same cache, loaded one
  persisted obligation, and converged all capture/mip/save/load/storage fields to zero.
- Reopened the cache in a third fresh server/client process; it reported zero persisted mip
  obligations and again passed semantic convergence.
- Preserved scenario records, CSVs, context, and limitations under
  `bench/results/2026-08-18-mip-interruption` and expanded the fast tier to 968 assertions.

## 2026-08-18 — visibility-aware traversal and independent residency

- Frustum-tested conservative quadtree node bounds before descent so invisible subtrees
  no longer select draws, request meshes, or gate refinement on invisible children.
- Separated mesh retention from visibility with distance/age residency and added focused
  traversal/residency checks plus explicit subtree-rejection telemetry.
- Ran a byte-identical 601-section cache comparison: selected nodes fell 64.2%, weighted
  average traversal time 19.8%, and weighted average draw submission 9.3%.
- Both sides retained 543 meshes with zero evictions and reported no 25 ms Vintage
  Horizons tick; aggregate FPS was effectively unchanged and is not claimed as a gain.
- Preserved the production functional run, controlled frame/scenario results, 28 matched
  telemetry intervals, method, and limitations under
  `bench/results/2026-08-18-visibility-traversal`.
- Expanded the game-backed fast tier to 975 assertions across 23 suites.

## 2026-08-18 — incremental render-dirty priority scheduling

- Replaced per-frame complete `RenderDirty` pruning and nearest selection with exact
  dirty membership plus an incremental nearest-first priority index.
- Rebuilt priorities only after a 256-block camera-cell crossing, detail-distance change,
  or world clear; ordinary frames inspect only newly added keys.
- Validated stale entries against exact membership and restored temporarily busy keys so
  in-flight meshes/reloads cannot strand or erase newer dirty obligations.
- Added 20 focused assertions for pruning, ordering, delta ingestion, busy-prefix progress,
  camera-cell reprioritization, and clear invalidation; the full tier passes 995 assertions
  across 24 suites.
- Completed a functional 601-section moving/rotation route: all four waypoints settled,
  543 meshes converged with no evictions, all guarded queues reached zero, and isolated
  client/server shutdown was graceful. No controlled performance improvement is claimed.

## 2026-08-18 — frame-budgeted mesh snapshots and GPU uploads

- Added 1 ms / 2 MiB / four-job snapshot-production ceilings and 2 ms / 4 MiB /
  four-result GPU-upload ceilings, with one-first-item progress.
- Estimated snapshot-retained shared/copied arrays and live opaque/water vertex/index
  bytes rather than treating a mesh count as a latency budget.
- Restored exact render-dirty membership when a snapshot waits for the next frame.
- Uploaded and published a complete replacement pair before disposing the previous GPU
  resources; partial upload failure retains visible terrain and restores dirty work.
- Added snapshot/upload throughput, pending bytes, oldest age, direct GL upload timing,
  and disposal timing to render telemetry.
- Made the shared frame-local budget helper allocation-free and expanded the game-backed
  fast tier to 1,002 passing assertions across 24 suites.

## 2026-08-18 — renderer scaling and revision-acknowledged persistence

- Exercised snapshot/upload budgets on 601 cached sections, then grew the isolated cache
  through a 12,800-block corridor to 3,132 rows / 157,724,672 bytes.
- Processed 94,285 snapshots/uploads with sampled queues bounded to 18/four items, direct
  GL upload below 6.9 ms, no 25 ms renderer phase, and complete semantic convergence.
- Fixed the runtime-only `LodDrainBudget` struct-constructor regression found by the first
  current-build launch, added a production-form check, and made the Windows runner reject
  assemblies older than their C# or project inputs.
- Added per-section persistence revisions, exact write success/failure acknowledgements,
  retained dirty state, bounded retry, pending same-key coalescing, durable foreign-route
  promotion, and repeated shutdown drain/ack/enqueue with exact unresolved reporting.
- Added injected failure/retry, repeated mutation, coalescing, 300-key drain, and newest-
  row restart coverage; the Release tier passes 1,050 assertions across 25 suites.
- Reopened the 3,132-section cache in game, wrote 138 revisions, converged unsaved/backlog/
  errors to zero, and shut down both isolated processes normally.
- Preserved route CSV/scenario evidence and limitations under
  `bench/results/2026-08-18-renderer-budgets-large-cache`.

## 2026-08-18 — integrated sibling retry and mip recovery

- Added a separate Windows integrated-singleplayer sandbox and guarded world launch while
  retaining exact PID/command-line interruption safety.
- Forced one transient sibling-cache miss, discovered 211 offered keys, accepted and
  installed 63 sections, and proved exact key `2,2000,2001` retried to installation with
  no wanted request or client convergence work left.
- Scoped the durable mip marker to the client storage worker so the integrated server
  cannot win the shared-environment race.
- Interrupted one durable client obligation, recovered one obligation to clean
  convergence, and required a third fresh process to load zero persisted obligations.
- Added exact zero-obligation and sibling-retry runner guards, two deterministic checks,
  and preserved accepted evidence under
  `bench/results/2026-08-18-integrated-singleplayer`; 1,056 Release assertions pass.

## 2026-08-18 — server-assist tail attribution and progress-log fix

- Repeated the guarded cold-client/warm-server 64/s assist scenario and reproduced a
  12.779 ms service maximum before instrumentation.
- Added opt-in correlated setup/publication/admission, send, allocation, and collection-
  crossing telemetry while preserving the stats-disabled fast path.
- Isolated a 3.655 ms callback whose synchronous every-200-sections progress-log boundary
  occupied 3.573 ms; two sends totalled 0.075 ms and no managed collection crossed the
  callback.
- Removed the owning-thread progress notification, retained cumulative totals in
  `/vhserver` and interval stats, and added a static no-logger guard for the admission
  method.
- Repeated the unchanged scenario after the fix: 273 sections installed, all 16 request
  slots exercised, zero declines, 2.061 ms active-transfer service maximum, 0.647 ms send
  maximum, and no collection crossing any measured callback or send.
- Built and content-verified the fixed Release playtest zip; the final tier passes 1,058
  assertions and no wire, blob, or schema number changed.

## 2026-08-18 - cached-terrain transition source fixes and hybrid design

- Moved cosmetic terrain noise from camera-relative render coordinates to a stable
  section-world coordinate.
- Removed the five-block, 110-block-wide vertex sink that made cached terrain shrink
  downward on approach.
- Replaced the old 78.5% outer cutoff with a conservative inner radial playtest handoff
  that retains at least 192 blocks of fallback overlap.
- Added 23 focused handoff/shader assertions and built two Release playtest packages; the
  newest near-handoff zip has SHA-256
  `89A20E1B48865869FC18D3689EF34C86FD9954BC4A80926B92011F353815BD0D`.
- Source-traced the installed 1.22.5 chunk-rendered signal and recorded its
  tessellation-before-upload caveat.
- Approved and documented a bounded hybrid design with exclusive 32x32x32 ownership, CPU
  whole-mesh skipping, mixed-only GPU masking, independent residency, seam gates, and
  paired performance acceptance.

## 2026-08-18 - pixel-neutral vanilla readiness shadow tracker

- Source-traced the exact installed Vintage Story 1.22.7 client chunk lifecycle: dirty
  notification precedes tessellation, `quantityDrawn` precedes tessellated-result upload,
  the post-upload callback is internal, unload removes the chunk without a public client
  event, and public shader wrappers do not expose a supported 3D texture update path.
- Added a renderer-owned 32x32x32 readiness model with power-of-two tagged-ring storage,
  fixed duplicate-coalesced candidate/deferred queues, two-frame gain stabilization,
  first-false loss proposals, stale-publication rejection, and L0-L6 ancestor counts.
- Wired `ChunkDirty`, bounded initial discovery, boundary-first loss revalidation, slower
  interior maintenance, and public `IsChunkRendered` probes under 256-item and 0.25-ms
  per-frame ceilings.
- Kept the integration pixel-neutral: readiness is absent from draw classification and the
  conservative radial handoff remains the sole pixel owner and exception fallback.
- Added readiness phase/state/queue-age/transition/error/window/event/byte telemetry to
  periodic logs and `.vhinfo`.
- Added 89 focused readiness assertions plus static wiring guards; the complete Release
  tier passes 1,176 assertions with no protocol, blob, schema, shader, package, or release
  change.

## Session 28 (2026-08-19, 0.3.5 - 0.3.15)

- Fixed a duplicate `.vhwhy` registration that threw out of `StartClientSide` and left every
  later command unregistered; `.vhdetail` had not existed in 0.3.4. Coarse-draw report is now
  `.vhcoarse`, guarded by a static uniqueness check.
- Fixed `maskSectionOrigin`, a `uniform ivec2` set through the client's `Vec2i` overload,
  which reaches `glUniform2f` and is rejected against an integer uniform. The per-fragment
  mask had addressed chunk (0,0) for every section since 0.3.0 and raised a GL error every
  frame. Split into two `uniform int`s; guarded by a static check against integer vector
  uniforms. Attributed by a controlled sandbox pair: 19,126 GL errors with the mask, zero
  without, zero after.
- Fixed `VanillaReadinessMask.ClearColumn` never being called since the feature was written,
  which let an arriving column inherit a departed column's ownership through the wrapped
  ring. `ClearSlot` now raises `ColumnEvicted`; the regression test proves the arriving
  column reuses the departed texel and does not inherit its value.
- Corrected G40 from the installed game's IL: `IsChunkRendered` is `quantityDrawn > 0`, the
  tessellator advances it and returns early for an empty chunk, and the client's `Empty`
  flag arrives from the server in the chunk packet rather than being stale. 0.3.3 failed on
  its rule, not its input.
- Established the engine's only real drawing signal, `ClientChunk.CullVisible[bufIndex]`
  (G43), after human testing showed unmodded vanilla stops drawing the ground directly
  beneath a high-altitude camera while `IsChunkRendered` still answers true.
- Added `.vhcoarse`, `.vhgeom`, `.vhskip`, `.vhholes` and `.vhpaint`; `.vhwhy` now searches
  to the full draw distance instead of 512 blocks and prints every engine signal.
- Added a once-per-second rebuild of the ownership atlas from committed tracker state, with
  a counter, bounding any mirror desync to one second.
- Excluded air chunks from the mask texel while keeping them owned in the tracker.
- Added static checks for duplicate chat command names, integer vector uniforms, and control
  characters anywhere in source; the last of these caught two escape-sequence corruptions
  introduced while editing.
- `scripts/package.sh` now resolves `python` where `python3` is absent, and
  `bench-windows.ps1` rejects a label the bench mod would rewrite, which had cost a
  five-minute timeout per run.

### Resolved - OpenGL errors every frame

Every client log on this machine carries `after final compo - OpenGL threw an error:
InvalidOperation`, tens of thousands of times per session: 30,052 in the ~2 minute 0.3.4
run, and 22k-86k in each of the five archived runs before it. It is the bulk of a 5 MB log.

Not attributed. All six sessions had VintageHorizons installed **and** ten other mods,
several of which touch rendering, so there is no control. The errors start seconds to
tens of seconds after the mod's first fill-in rather than at world join, which is
suggestive and nothing more; GL errors are sticky and are reported at the next checkpoint,
not where they were raised.

**Resolved, 0.3.6.** It was ours: a `uniform ivec2` set through the client's `Vec2i`
overload, which reaches `glUniform2f` and is rejected outright. Two isolated sandbox runs
on one stationary scene separated it - 19,126 with `-ChunkMask`, zero without - and a third
confirmed zero after the fix. See G42. The user's own logs should be clean from 0.3.6; if
they are not, what remains belongs to another mod and the same paired-run method applies.

## 2026-08-19 — the band of missing terrain, closed

Twelve builds, six explanations, two sessions. **Resolved in 0.3.16 and confirmed in game
by the owner.**

- **Root cause.** The engine range-culls every terrain mesh against the current camera every
  frame, inside `ModelDataPoolLocation.IsVisible` via `FrustumCulling.InFrustumAndRange`,
  after all four per-chunk signals have said yes. Nothing about the chunk changes when that
  happens: `quantityDrawn` only rises, the mesh stays pooled, `Hide` stays false, and
  `ChunkCuller.CullInvisibleChunks` early-returns while the camera holds one chunk, freezing
  `CullVisible` outright. Committed cells in the annulus between the view-distance circle and
  the tracked window edge therefore stayed committed forever, and the mask discarded cached
  terrain there against nothing — on the trailing side only, permanent while stationary.
- Ownership now denies any cell whose column lies beyond `viewDistance - 46` blocks, air
  included. The 46 clears the in-chunk horizontal diagonal `32*sqrt(2)`, because the engine
  measures from the mesh's geometry-midpoint bounding-sphere centre rather than the chunk
  centre; a nearest-face comparison against the plain view distance leaves a thinner copy of
  the same band. `OwnershipStopsAtTheEnginesDrawRange` asserts the no-hole direction over
  every admissible midpoint placement and fails on the weaker threshold.
- `WriteMask` now honours the air exclusion through a per-cell flag stored at publication and
  kept authoritative by the once-per-second resync. Before this, the wholesale rebuild on
  every window change reintroduced air ownership every 32 blocks of travel, undoing 0.3.15
  continuously while moving.
- `.vhwhy`, `.vhholes` and `DescribeOwnershipAt` no longer answer "engine is drawing this
  chunk" about range-culled ground; all three had been consuming the same incomplete signal,
  which is why every CPU diagnostic reported health for two sessions.
- G43 rewritten: the culler's verdict is necessary, not sufficient. G45 added for the probe
  loop's chunk lock. `scripts/bench-windows.ps1` parses the new counter.
- Retired with it: the cube-granularity theory, which was the only surviving candidate at
  the close of session 28 and had no evidence of its own; and the proposal that the
  `WriteMask` air gap was the primary cause, which the owner's report of a permanent band
  while stationary refuted in one exchange.

## 2026-08-20 — water chunk seams

- Corrected the recorded symptom: the fault was a vertical seam standing at every cached water chunk boundary, never a colour difference, and all three colour candidates previously listed were wrong.
- Found the cause in the mesh scheduler, which established whether a neighbouring section exists from RAM residency (`Sections`) rather than from stored data (`HasDataSet`), the question the shader's `openEdges` has always asked.
- Established why it reached nearly every boundary: sections load and mesh nearest-first, so a section's outward neighbour is routinely still in flight, and neither `InstallLoaded` nor `MarkChanged` ever re-meshed it afterwards.
- Measured the artefact offline on a synthetic ocean section: 1 water quad with the neighbour present against 65 without it, 64 of them a 3,200 block2 sheet of 66%-opaque water on the shared plane.
- Established why only water showed it: an opaque neighbour hides the same wall on land, which is why every land case in the visual matrix concealed the fault.
- Added a per-side assumed-covered mask, permissive for water and conservative for solids, with a targeted re-mesh driven by a new `SectionBecameResident` callback; rejected blanket neighbour dirtying and deferred meshing, both of which spend the join fill-in budget.
- Added mesher regression coverage for all four wall states and pinned the opposite-side pairing the repair depends on; 1,441 assertions pass.
- Added `seam repairs` telemetry, promoted G51, and shipped 0.3.23.
- Human-confirmed in game: ocean seams gone, shores and cliffs clean.

## 2026-08-20 — opaque GPU overdraw

- Source-traced the renderer and installed game client: Vintage Horizons had frustum,
  distance and vanilla-ownership rejection, but no own terrain occlusion. Opaque cached
  meshes were deliberately rendered two-sided despite the game exposing the needed cull
  state.
- Corrected all six solid face directions to outward counter-clockwise winding and enabled
  back-face culling for opaque cached terrain only. Water and thin/cutout geometry remain
  two-sided. Added `.vhbackface` and `VINTAGEHORIZONS_BACKFACE_CULLING` fallbacks.
- Human A/B: 218 FPS off against 260 on (+19.3%, about 0.74 ms saved), with no visible
  difference across cliffs, caves, overhangs, high views or low views. Accepted on by
  default.
- Added reusable allocation-free front-to-back ordering for opaque selected sections while
  preserving water traversal order. Added `.vhfront` and `VINTAGEHORIZONS_FRONT_TO_BACK`
  fallbacks.
- Human A/B: 149 FPS off against 173 on (+16.1%, about 0.93 ms saved), with no visual
  difference. Accepted on by default.
- Added six-direction winding and opaque-order regression coverage. Version 0.3.27 passes
  1,464 assertions and a clean Release build.
- Reprioritized the renderer backlog around conservative occlusion after the owner measured
  about 150 FPS while facing roughly 4,000 blocks of cached mountainous terrain and more
  than 300 FPS while facing away. Fast-flight coarseness remains recorded but is demoted
  because those speeds are outside normal play and extensive ordinary play found no issue.

## 2026-08-20 — post-vanilla depth rejection

- Built a default-off same-frame bounding-box query prototype with a live `.vhocclusion`
  toggle. Fixed its missing shader include, then rejected the design after it reported 83%
  hidden boxes while changing 156 FPS to 155 FPS.
- Removed the query objects, proxy shaders, direct OpenTK dependency and opaque bounds
  metadata rather than retaining a zero-gain experimental branch in production source.
- Source-traced the installed renderer ordering: Vintage Horizons ran at opaque order 0.36
  before vanilla terrain at 0.37, so the nearby current hill was absent from query depth.
- Reused `.vhocclusion` to re-register cached terrain at 0.38. Ordinary depth rejection then
  raised the owner's valley view from 148 to 179 FPS (about 1.17 ms saved) and a ground view
  from 590 to 651 FPS (about 0.16 ms saved).
- The owner found only minute distant changes detectable through immediate A/B toggling and
  judged them entirely acceptable. Post-vanilla order is default-on in 0.3.30;
  `.vhocclusion off` restores 0.36 immediately.

## 2026-08-20 — delayed exact-geometry occlusion

- Reintroduced GPU visibility as an asynchronous reuse policy around the real opaque terrain
  draw after vanilla depth, rather than the rejected same-frame proxy/conditional design.
  Available zero-sample answers skip later submissions; hidden meshes periodically draw as
  their own exact visibility probes, and stale view-epoch answers fail toward drawing.
- Added `.vhtemporal`, `.vhtemporalprofile safe|aggressive|extreme`, an environment fallback,
  and `.vhinfo` counters for skipped draws, hidden/accepted/stale results, global
  invalidations, pending queries, seam protection and turning-edge protection.
- The first stationary hill test raised about 170 FPS to nearly 500. Motion initially erased
  the gain; retaining results through rotation and probing every four frames while turning
  produced roughly 250-350 FPS in the owner's sampled areas.
- Excluded mixed vanilla/cache ownership sections after occasional seam loss. Extreme then
  exposed visible fringe distortion during very fast yaw; aggressive retained very good
  performance with the distortion nearly unnoticeable, and 0.3.37 added a narrow horizontal
  turning-edge guard. The owner accepted the final tradeoff.
- Diagnosed a location-dependent failure from the pause control: continuous chunk/readiness/
  mesh activity globally invalidated every answer, holding an enclosed running view near
  190 FPS while pause allowed about 500. Mesh replacement now invalidates its own section;
  readiness events and mask uploads preserve unrelated state and periodic probes converge.
- Made aggressive default-on in 0.3.37. Safe invalidates on small camera changes; extreme
  deliberately retains results through all camera motion without the edge guard.
- Added pure state-machine, view-threshold, exact-rotation, profile/default wiring, seam-
  invalidation and horizontal frustum-edge coverage. The Release fast tier passes 1,503
  assertions; the packaged and installed archive hash is
  `BF69FB931BCAAFFD5395FA67EDCFD8198F78ABA64903596F98E6A72826C88473`.

## 2026-08-20 — configurable cached-terrain LOD distances

- Corrected the setting semantics so the accepted default transitions begin L1-L6 at 512,
  1,024, 2,048, 4,096, 8,192 and 16,384 blocks instead of twice those distances. Retained
  nearest-edge square-section distance and coarser-parent fallback.
- The owner tested 0.3.38 and reported an enormous performance increase with very little
  visual-fidelity loss, accepting the corrected defaults.
- Replaced the single derived distance with six ordered thresholds and a monotonic policy
  revision. Existing `DetailDistance` configurations migrate to their equivalent doubling
  sequence, and `.vhdetail` remains a quick compatibility control.
- Added `.vhconfig`: six individually draggable constrained handles on one logarithmic LOD
  scale, a separate cached draw-distance slider, and Defaults/Cancel/Save behavior.
- Refined 0.3.40 after the first in-game UI review: larger and more distant handles labelled
  L1-L6, full comma-separated values, 32,768-block ceilings on both scales and 512-block
  cached draw increments. The revised layout remains pending human visual acceptance.
- Added transition, policy-refresh, constraint and static GUI regressions. The complete
  Release tier passes 1,533 assertions and the Release build has zero warnings or errors.
- Packaged and installed `vintagehorizons_0.3.40.zip`; the two copies had SHA-256
  `52B89A30B95187F335DFB6043318B7652C63844E6BD91F27750CE10DCFA2662A`.

## 2026-08-21 — periodic stutter and disk-write audit

- Source-traced ordinary persistence from owning-thread dirty membership through snapshot
  freezing, storage-worker serialization/compression and SQLite. The old path could admit
  six snapshots per 50 ms game tick and execute every row independently; clean idle wrote
  nothing, but active capture could generate a high-frequency transaction stream.
- Replaced ordinary writes with per-pipeline 30-second RAM checkpoints. Snapshot freezing is
  capped at one section per tick and 256 distinct keys per checkpoint; newer/overflow work
  remains dirty in RAM. The storage owner serializes and compresses the batch and commits it
  in one SQLite transaction. Shutdown retains its immediate exact-revision flush.
- Moved integrated-singleplayer sibling-cache blob SQL from the game tick to a bounded
  below-normal read-only worker. Key discovery was already off-thread and remains separate.
- Replaced the 240-frame seasonal burst with a 30-second staged refresh, one tint slot per
  frame and atomic publication. Replaced full GPU mesh and CPU resident-section eviction
  sweeps with rolling four-per-frame and two-per-tick queues.
- Capped unavoidable render-context visibility work at eight query issues and sixteen result
  checks per frame. Aligned server follow-up manifest scans with the 30-second checkpoint.
- Added gated-writer, async-blob, rolling-eviction and cross-file cadence guards. A warning-
  free Release build and 1,555 assertions passed. No game process was launched, so stutter
  improvement and visual/reclamation tradeoffs remain awaiting human playtest.
- Established G57 and the canonical build rule: every changed playable/package/install
  artifact advances the patch component by exactly one; ordinary compile/check runs do not.

## 2026-08-21 — GPU feasibility and legacy-only renderer boundary

- Added opt-in delayed, nonblocking opaque/water GPU timers plus draw-call, submitted-
  geometry and live-mesh-byte telemetry without changing rendered output.
- Runtime-validated the primary Radeon RX 9070 XT's required GL entry points, minimal
  compute dispatch, expected SSBO write/readback and a disposable exact-format copy of the
  active 2,560x1,440 `DEPTH_COMPONENT32` texture with all 12 mip levels.
- Centralized exact capture/restoration and verification for program, generic/indexed SSBO,
  draw/read framebuffer, active texture and texture-unit-zero state.
- Added a renderer lifecycle coordinator for publication/removal, frame preparation,
  opaque/water draw, clear and disposal. Its visible target is structurally fixed to legacy.
- Added an opt-in, validated CPU-only GPU shadow that mirrors generation-tagged identities
  and counts, owns no GL resources, receives no draw calls and fails without affecting
  legacy publication or drawing.
- Added stale-world rejection and globally non-aliasing section/opaque/water resource
  generations, including same-epoch clear coverage.
- Added frozen Bodanboys save seeding and a six-view open-horizon GPU route. Corrected one
  watched/refresh-capped run; retained the uncapped pair only as open-horizon cost evidence
  because it placed essentially no cached terrain behind vanilla terrain.
- Completed Phase 1 source/harness verification with a warning-free Release build, 1,627
  passing assertions and 1,441 documentation checks. FPS benchmarking and runtime
  equivalence remain owner-run.


## 2026-08-22 — vanilla lighting parity, and change locality for re-meshing

- Settled the long-standing "cached terrain drifts from vanilla as the day goes on" report
  offline, by decompiling the client and decoding the engine's own sunlight ramp. The
  dominant term was the light colour: vanilla's terrain multiplies by
  `Ambient.BlendedAmbientColor`, built from `ReflectColor` and floored at a blue night tint
  once the sun is down, while the mod used `SunColor`, which has no such floor. After
  sundown the two hues invert.
- Disproved the plan's leading theory. `LightPosition3D` tracks the sun exactly all day; it
  differs only at night, where vanilla lights from the moon.
- Found a divergence the plan did not contain: vanilla brightens every terrain pixel by
  22.7% while the sun is high and fades that out as it sets, whether or not the player has
  shadows enabled.
- Shipped five corrections behind `.vhlight moondir | ramp | ambient | boost | sky | all`,
  all default on. The four terrain terms are HUMAN-TESTED and accepted in 0.3.51; the sky
  band correction shipped in 0.3.52 and is not yet looked at.
- Narrowed `LodWorld.MarkChanged` to the edges a change actually touched.
  `LodSection.ReplaceColumns` now returns an edge mask, `LodMip.ApplyToParent` carries it,
  and callers with no column-level answer keep the conservative all-edges behaviour.
- Measured it over three benchmark runs on the frozen `bodanboys` profile: 38-40 content
  changes produced 77-80 stale-mesh claims, 2.00-2.03 per change against 5.00 before, with
  no frame-rate cost (367-432 FPS against 363-430 documented).
- Added the `change locality:` counters, which had never existed; the amplification factor
  could previously only be inferred.
- Withdrew the re-mesh section's headline claim. "204-289 MiB built and 76-119 MiB uploaded
  every 15 seconds, continuously, at a standstill" is a warm-up measurement: the first 2.5
  minutes carry 237 MiB per 15 seconds, and settled steady state carries 2.1 MiB. This also
  removes re-meshing as the leading micro-hitch suspect. G62, G63.
- 1,892 assertions and 1,453 documentation checks pass.
