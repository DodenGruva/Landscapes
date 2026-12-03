# Session 146 — Glacier ice at vanilla's opacity, the minbrightness grey, and slabs at the vanilla edge and in water

**Date:** `2026-12-02..03` (session still open; later work is added below)
**Branch/commit:** `main` (`82fc3cf` dev.21, `1c7fa47` dev.22, `64c961f` dev.23, `c985a5e` dev.24, `951b7bd` dev.25, `181ea2e` dev.26)
**Mod version:** `0.5.4-dev.26`
**Assist protocol / blob / schema:** `1 / 5 / 6`

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Three owner reports, each designed and reviewed with ChatGPT (`gpt-6.2-sol`) through the `ai-collab` bridge before a build:

1. **Distant glaciers too bright.** The owner's paired shots of one glacier, vanilla and cached from the same camera, measured vanilla's ice at about 0.64x ours (mean RGB about 103/114/119 against 163/176/182), while gravel and other blocks in the same frames matched within about 3%.
2. **Cached ground cyan at a raised `minbrightness`** (GitHub issue 2, opened 2026-11-05 on 0.5.2): at night, raising `minbrightness` turned cached ground cyan beside vanilla's neutral grey.
3. **After playing dev.21/dev.22** (screenshots and a video clip, 2026-12-02): the half-block glacier ice of a slab mod in his world still drew at full brightness, as bright steps along every glacier edge; and at the edge of vanilla's glacier ice he could see through it into distant ground or sky.
4. **Half-block holes along the vanilla edge** (screenshots and a video, 2026-12-02; he confirmed they sit on the vanilla/cache boundary), over slab steps (dev.24).
5. **After dev.24** (2026-12-03): slab steps under water drew as flat sea floor, and the sea-floor sand's ripple pattern looked "rotated" against vanilla's (dev.25).
6. **After dev.25** ("Looks good. We're missing one thing though", 2026-12-03): a slab at the water's surface, with water only in its top half, drew as a full block of water (dev.26).

Out of scope: lake ice (alpha 149, same pattern, never measured), packed glacier ice (opaque, already right), and the 0.70-against-0.64 gap left after dev.21 (section 1).

## Work narrative

### 1. Glacier ice at its texture's opacity (dev.21)

Source-traced: vanilla `glacierice` is drawn in the transparent pass with a texture whose every pixel has alpha 179 (70%), faces culled only against other glacier ice, one to three layers over opaque packed glacier ice. The palette took the texture's RGB and dropped alpha, so cached glaciers drew like packed ice. Sol checked the decompiled `ChunkRenderer.RenderShadow`: the shadow pass never draws the transparent pass, so the ice casts no shadow; the earlier guess that buried faces sat in the ice's own shadow was wrong.

Converged design (three design rounds, two code-review rounds): `LodBlockPolicy.IsSeeThroughGlacierIce` selects `game:glacierice` and the player-placed `game:ice-glacier` while they draw in the transparent pass, and `StableColorOf` settles its colour through `TextureColorFor`, which scales the texture mean's RGB by its coverage (179/255). The seam band divides by the unscaled mean, so it darkens with the palette colour and is not scaled twice. Existing caches recolour on load. Sol's catch in review: the checks must hold the real decision, so `StableColorOf` routes through `TextureColorFor` rather than repeating it.

### 2. The minbrightness grey (dev.22)

Cause (confirmed with Sol, `ai-collab/minbrightness.md`): vanilla's `applyLight` mixes the vertex's block-light colour into the sky light, and at block light level 0 that colour is a faint neutral grey (`3/255` per channel at runtime), not black. `minbrightness` raises its weight, so a lifted night turns grey. `BrightnessFloorScale` read it as black and scaled the blue night up unchanged, so cached ground went cyan. Sol also found that the base game's sun level reaches the client as `203/255`, not `206`: the world metadata packet truncates the light ramp to sixty-fourths.

Fix: the surface shader evaluates `applyLight`'s closed form per pixel, `contrast * max(s, b) * (2sS + bc) / (2s^2 + bc)`, with uniforms `vhBlockBrightness`, `vhLevel0Grey` and `vhLightContrast` in place of `brightnessFloorScale`. Owner's choice: with dynamic lights off there is no floor and no 1.05 contrast, matching `applyLightWithoutPointLight` (about 4.8% dimmer than before for those players). The Distant Lights blend uses the corrected sky term everywhere, so a lamp's fading edge has no cyan rim. The lightning ground glow divides by the same light. New `scripts/sky-light-check.py REPO GAME` compiles the real sky and lamp blocks in OpenGL against vanilla (480 cases, plus the lamp fade and bright lamps). Owner played it: "Minbrightness matches great."

### 3. Reading the owner's clip

No ffmpeg or Pillow on this machine. The clip was served over localhost (launch config `video-frames` in the outer `.claude/launch.json`), fetched as a blob so seeking works without Range support, then seeked and drawn to a canvas in the browser pane to crop frames.

### 4. The slab (dev.23)

The slab mod's glacier half block is its own block code, transparent, with the game's `glacier*` texture on every face, so the code rule missed it. The first fix chose by texture (any transparent block wearing only game glacier textures). Review then tightened it to a single shared texture, because the palette colour comes from one face and a wall naming another picture keeps its own unscaled colour; and then to the game's `CompositeTexture.IsBasic()` (no rotation, alpha, alternates or overlays), because a turned copy of the same picture bakes under its own atlas name.

Sol's round-3 catch, a regression of that last step: texture collection bakes `glacier*` in place into `glacier1` with the other three as alternates, so in game the slab's baked texture fails `IsBasic()` and the slab would have lost both fixes. The checks had built the slab before baking. Final rule: the slab's block code joins the two vanilla codes; the texture rule remains for blocks wearing one plain glacier texture, and does not yet compare baked alternates (G427). The checks now build the baked form and hold the dimmed palette bytes and the seam-table mark.

### 5. Seeing through vanilla's ice at its edge (dev.23)

Vanilla hides cached terrain chunk by chunk (32 x 32 x 32). Cached faces between two solid cells are never meshed, because nothing can see them. But vanilla's glacier ice is see-through, so where vanilla draws the ice and the next chunk is cached, the eye passes through vanilla's ice into the cached chunk's hollow inside and sees far ground or sky (G426).

Fix (level 0 only, where the per-chunk hand-over happens; decision 129): a cached cell beside glacier ice keeps its face when the face lies on a 32-block chunk plane. That covers walls on X and Z planes, tops and floors on Y planes, and a lid each way at a Y plane inside one ice run that crosses it (capture merges identical blocks, so there is no run edge there). The marks travel on `SectionSnapshot.PaletteSeeThroughInVanilla`, allocated only when a section holds a marked block, for the section and its four side neighbours, and copied by cave culling's snapshot copy (CLAUDE.md's rule for new snapshot fields). Coarser levels, water and shadow heights are unchanged; `lodownershiptest.fsh` already keeps a face on a chunk plane drawn while either neighbouring cell is cached.

Review rounds with Sol:
- **Round 1:** the cave-aware edge collector also needed the rule.
- **Round 2:** cave culling fills a sealed cave with carried material, which can be the ice's palette id, so the filled cave became a run of "ice" that grew a seam wall down its depth and lids inside it. A first fix kept ice out of the fill and was reverted on Sol's advice.
- **Round 3:** the mesher asks cave classification about the actual cell. `SeeThroughCell` = marked run and `!cave.Fills(cx, cz, y)` for tops and floors, each lid checks the cell it faces, and an internal neighbour column holding ice on a seam plane is walked cell by cell like the section edges, so filled cells cover and real ice does not (G428). `Prepared.Fills` already answered for internal columns inside its 3x3 window.
- **Round 4:** the baked slab (section 4). Approved.

Verification (dev.23):
- **Fixtures** (`GlacierSeamChecks`, 74 assertions): walls on every axis with face direction and packed face; only on the plane; across a section edge; through cave coverage; the cave fill cases (packed-only fill, ice-only fill at an internal plane and at a section edge, a cave floor on y = 64); lids under ice, inside ice crossing a plane and over ice; a snow-covered slab; water and coarse levels unchanged; coverage and shadow heights unchanged.
- **Mutations:** each rule removed in turn fails at least one assertion, except the floor's cave check, which is unreachable today. Fill takes the material above, so a filled cell under a non-ice run is never ice. Kept for symmetry on Sol's advice.
- **Benchmark:** `glacierfield` meshes every level-0 section on a real cache holding glacier or bordering one, twice (marked and unmarked), with all eight neighbours and the renderer's half-block settings. The owner's cache, 657 sections (344 holding, 313 bordering): opaque quads `9,192,995 -> 9,203,321` (+0.11%), clustered +0.11%, draw clusters 10,484 unchanged, water vertices identical, mesh time unchanged (71.0 ms a section, both).
- **Both games:** the checks project links the game DLLs from `$(VINTAGE_STORY)` and `dotnet run` rebuilds and recopies them; running the built binary directly does not. After each run the checks' `VintagestoryLib.dll` matched that install's file.

### 6. Slab steps along the vanilla edge (dev.24)

Vanilla always draws a slab half a block tall. The cache draws a slab half only where it is surface terrain (`SurfaceHalfBlocksOnly`); under a tree, grass or another block it draws it whole (G429). Where vanilla owned the slab and the cache owned the block beside it, the cache had no wall over the slab's empty top half, because its own copy of the slab was a full cube: a half-block hole along the edge.

Fix (decision 130), on 32-block chunk planes only, where ownership can change: a neighbouring slab covers only its lower half, and a block resting on a slab whose top lies on a Y plane keeps its floor there. Sol's five rounds (`ai-collab/slab-seam.md`) worked through cave fill: fill is drawn whole; a real slab under fill in one merged run gets a floor at the plane (a grass-capped slab at y = 63 merged with fill up to 67 had lost it); and a filled cell covers a wall only when the material it carries does, so vines, leaf planes and nothing-to-carry do not cover. Cave culling and the mesher now share one carry rule. Stacks of slab cells in one run were deferred; the sample held none.

Cost (`slabfield --samples 3000 --surface-only --half-levels 1`, the owner's cache, rule off -> on): opaque quads `29,288,661 -> 29,466,656` (+0.61%), packed quads +0.60%, draw clusters `47,236` unchanged, water vertices identical. Owner after playing: no more holes.

### 7. Slabs under water and the wavy sea-floor sand (dev.25)

**Slabs under water were never drawn; not a regression.** Capture reads each cell with `BlockLayersAccess.FluidOrSolid`, which returns the liquid where a cell holds both, and that read is as old as capture. A run holds one block per cell, so a slab sharing its cell with water came back as water (G430). Only 9 of 640,307 water floors in the owner's cache were slabs. Fix: where a run of liquid ends and more liquid stays above it, the last cell's solid layer is read once (`BlockLayersAccess.Solid`); a terrain slab there (`LodBlockPolicy.IsTerrainHalf`, which excludes cut reeds) takes the cell and draws half a block tall, the water filling its top half for neighbouring water walls and its own walls reaching down to it. A shallow shelf with one cell of water kept its water: that was the case dev.26 took up.

**The "rotated" sand is tiling.** Vanilla's sea-floor `sandwavy-*` is a tiled cube: 16 pieces, 4 wide, laid by block position (G431). The cache never read tiles, so every block wore piece 1. Tiled cubes whose six faces share one layout now carry their pieces in the alternate pool (count stored less one, so 16 fit; shared faces stored once), and the band shader picks the piece with the engine's `GetTiledTexturesSelector`, with a modulo safe for negative coordinates. New `scripts/tile-selector-check.py` runs the shader's selector on the GPU against the game's formula: 3,840 of 3,840 on both games. Sol (four rounds, `ai-collab/underwater-slabs-wavy-sand.md`) left for later: per-face tiling, underside UV parity, and the now-redundant final shader modulo. Owner after playing: "Looks good."

### 8. Slabs at the waterline (dev.26)

The game keeps a slab and the water filling its top half in one cell, in two layers. The cache kept the water, so a slab-smoothed shore became a full block of water. Three options went to the owner: (A) the slab keeps the cell and its palette entry carries the liquid; (B) infer the water from the neighbours; (C) leave it. He chose A.

Design (decision 131): capture probes the waterline cell itself (liquid here, no liquid in the cell above, tracked from the raw layers so a slab already swapped in does not change the next cell's reading). A submerged-slab solid there takes the cell, and its palette entry gets the variant `wet:<liquid code>` in the existing variant tail, with the liquid's own palette entry added beside it. Nothing about the stored or sent format changed (`dev/WIRE_HISTORY.md`). Each pipeline builds its own variant table and the reverse liquid map on the thread that owns the block registry, and hands them to snapshots and mip jobs. The mesher draws the slab half a block tall and the liquid over its top half: a water top at the cell's top, water walls from there down to the slab, shadow heights at the water's surface. Where a level draws no half blocks, the cell is its water, joined with any water under it. Parents vote it as its liquid; merges carry the liquid's entry with the slab.

Sol's seven rounds (`ai-collab/wet-surface-slabs.md`):
- **Round 1 (design):** no registry reads off thread; merges must carry the liquid; a level with half blocks off must not turn the shore into ground; a waterline slab over deeper water must be caught; bed shading and shadows.
- **Round 2:** a process-wide liquid map could be reset by a second pipeline (the integrated server) under a queued mip job, so it became per pipeline, resolved into each job; stacked slabs were both marked wet, fixed by tracking the raw liquid state; a hidden water top under the slab was culled.
- **Round 3:** a `wet:` variant past `LodStore.MaxVariantBytes` (128) made the whole section unreadable, so such a liquid stays water; the lower of two stacked slabs drew whole, fixed by letting a wet slab above count as water.
- **Rounds 4-6:** what counts as a lid (G432): a bridge with air between, a hanging vine, a crossed plant and a cutout crop are not; only solid cover directly on the slab is, using the side walk's own `CoversWall` with cutouts never a lid (the `.dlcutout` A/B switch only adds faces sealed inside the cutout's cube).
- **Rounds 6-7:** with half blocks off, wet runs dressed as water but numbered apart split the greedy merge: a 64 x 64 checkerboard drew 4,096 water tops for one, and a row over deeper water 192 walls for 2 (G433). `WetAsWater` now repacks wet runs with the liquid's id and joins touching runs of that liquid. Approved.

Verification: `WetSlabChecks` (65 assertions: the shore faces, over deeper water, stacked, at a section edge, half blocks off with the checkerboard and the deep-water row, under a bridge, a vine and a crop with and without cave culling, parents, merges, both storage formats, an unknown liquid) and `ReedCaptureChecks` capture columns (waterline over soil, flowing water, over deeper water, stacked, the 128/129-byte cap). Every fix was mutation-tested: removing it fails at least one assertion. There is no frequency measurement, because existing caches stored these cells as water.

---

## Delivered

- **`0.5.4-dev.21` (`82fc3cf`):** `LodBlockPolicy.IsSeeThroughGlacierIce`; `VintageHorizonsModSystem.TextureColorFor` / `SeenThrough`; `PolicyChecks` cases. 33,109 assertions, 0 failures on 1.22.0 and 1.22.7. `dist/dodenslandscapes_0.5.4-dev.21.zip` (1,177,919 bytes, SHA-256 `67572668…7979`).
- **`0.5.4-dev.22` (`1c7fa47`):** closed-form vanilla light in `lodsurfacefinish.fsh` / `lodfragmentinputs.fsh`, uniforms from `LodTerrainRenderer`, lightning glow divisor; `StaticAssetChecks` parity with both vanilla functions; new `scripts/sky-light-check.py`. 0 failures on both games. `dist/dodenslandscapes_0.5.4-dev.22.zip` (1,178,438 bytes, SHA-256 `4fc280d2…01e3`). Owner-played: "Minbrightness matches great."
- **`0.5.4-dev.23` (`64c961f`):** slab code in the selector, texture rule with `IsBasic()`; seam faces in `LodMesher` (`OnSeamPlane`, `SeeThroughAtSeam`, `SeeThroughCell`, cell-by-cell internal walk); `SectionSnapshot.PaletteSeeThroughInVanilla`; renderer table and level-0 gating; new `GlacierSeamChecks` (pure suite) and `glacierfield` command; `SlabField`'s newest-cache pick skips `-silhouette.db`. 33,244 assertions, 0 failures on both games, Release 0 warnings. `dist/dodenslandscapes_0.5.4-dev.23.zip` (1,179,018 bytes, 93 entries, SHA-256 `f82f0284…e347`).
- **`0.5.4-dev.24` (`c985a5e`):** chunk-plane slab cover and floors, cave fill drawn whole with a floor for a real slab under it, one carry rule shared by cave culling and the mesher (`LodMesher`, `LodCaveCull`); `GlacierSeamChecks` slab cases (111 seam checks). 33,281 assertions, 0 failures on both games. `dist/dodenslandscapes_0.5.4-dev.24.zip` (1,179,320 bytes, 93 entries, SHA-256 `ac342585…701e`). Owner-played: no more holes.
- **`0.5.4-dev.25` (`951b7bd`):** the under-liquid slab probe (`LodWorker`, `LodBlockPolicy.IsTerrainHalf`), water over a slab's top half (`LodMesher`); tiled cubes in the alternate pool (`LodBlockTextureRegistry`, `VintageHorizonsModSystem`) and the engine's tile selector in `lodterrainbody.fsh`; new `scripts/tile-selector-check.py`; `ReedCaptureChecks`, `BandTextureVariationChecks` and `GlacierSeamChecks` cases. 33,319 assertions, 0 failures on both games. `dist/dodenslandscapes_0.5.4-dev.25.zip` (1,181,518 bytes, 93 entries, SHA-256 `1f65ad96…45e0`). Owner-played: "Looks good."
- **`0.5.4-dev.26` (`181ea2e`):** new `LodWetSlab`; the waterline probe and `CaptureJob.WetVariants` (`LodWorker`); per-pipeline tables (`LodPipeline`, `LodTerrainRenderer`); `SectionSnapshot.PaletteWetWater` (copied by cave culling); merge and mip companions (`LodSection`, `LodMip`, `LodWorld`); the mesher's wet slab, `WetTop`, lid rule and `WetAsWater`; new `WetSlabChecks` (pure suite). 33,399 assertions, 0 failures on both games, Release 0 warnings. `dist/dodenslandscapes_0.5.4-dev.26.zip` (1,184,799 bytes, 93 entries, SHA-256 `7fe5f615…434e`). Owner's reply to the build: "Excellent. This looks good."
- All six copy-installed in both local Mods folders (older zips kept), committed locally on `main`, not pushed.
- **Documentation:** this record, the index row, `CHANGELOG.md`, `GOTCHAS.md` (G311 rewritten, G426-G433), `ARCHITECTURE.md` (decisions 127-132), `WIRE_HISTORY.md` (the `wet:` variant), `TODO.md`, `STATUS.md`.

## Decisions

- **Decision 127 — see-through glacier ice is drawn at its texture's opacity.** Its colour is the texture mean scaled by coverage, chosen by block code (`game:glacierice`, `game:ice-glacier`, the slab mod's glacier half block) or by one plain game glacier texture on every face, only while the block draws in the transparent pass. Rejected: a separate seam-band change (the band already follows the palette colour), moving ice into the water buffer (the murk regression), a texture-only rule for the slab (baking breaks it, G427).
- **Decision 128 — cached light follows `applyLight`'s closed form, including the level-0 grey.** With dynamic lights off it follows `applyLightWithoutPointLight`: no floor, no 1.05 contrast (owner's choice). Rejected: the reporter's additive grey (it shifts hue by day too) and keeping the old multiplier.
- **Decision 129 — glacier ice covers nothing on a level-0 chunk plane.** Cave-filled cells are asked by cell and still cover. Rejected: a one-chunk overlap under vanilla (owner keeps overlap at zero), a shader-side fix (the hollow has no faces to draw), keeping ice out of cave fill (changes fill materials and still left lids wrong), marking the corner neighbours (they feed cave light only).
- **Decision 130 — on a chunk plane a slab covers only its lower half.** A block resting on a slab whose top is a Y plane keeps its floor; cave fill is drawn whole and covers only when its carried material would. Rejected: drawing every slab half (changes all cached terrain, not only the edge), an overlap apron. Deferred: stacked slab cells in one run.
- **Decision 131 — a slab sharing its cell with liquid keeps its half block.** Under liquid (dev.25) it takes the cell outright; at the waterline (dev.26) it takes the cell with a `wet:<liquid code>` palette variant and its liquid's entry beside it, drawn as the half slab plus the liquid over its top half, as the liquid where half blocks are not drawn, and voted as the liquid by parents. Owner chose this (option A). Rejected: guessing water from the neighbours (B), leaving it (C), a format change. Older mod versions draw such a cell as a dry, untextured slab.
- **Decision 132 — tiled cubes wear the engine's piece.** Pieces ride in the alternate pool (count less one) and the band shader copies `GetTiledTexturesSelector`; only cubes whose six faces share one layout. Deferred: per-face tiling and underside UV parity.

## Traps

- **G311 (rewritten):** vanilla's level-0 block light is a neutral grey (`3/255`), not black. A floor scale that treats it as black turns a lifted night cyan. Hold any light change to `scripts/sky-light-check.py` and the C# transcriptions of both vanilla functions.
- **G426:** a block vanilla draws see-through exposes the cache's hidden inside across the per-chunk hand-over. Faces between solid cached cells do not exist. Any new see-through block needs its chunk-plane faces kept, at level 0.
- **G427:** texture collection bakes a wildcard texture in place into one base plus alternates, so `IsBasic()` and single-base comparisons fail on the live block. Build the baked form in checks, or name the block by code.
- **G428:** cave culling fills sealed air with a neighbouring palette id, which may be a marked id. A rule keyed on a run's palette entry must ask `cave.Fills` by cell, internal columns included.
- **G429:** vanilla always draws a slab half a block tall; the cache draws a non-surface slab whole. At the vanilla edge a cover rule must use vanilla's shape.
- **G430:** capture reads `FluidOrSolid`, so a block sharing its cell with liquid vanishes. Probe `Solid` at the liquid's edge, keep a second material as a palette variant, and keep the variant within `LodStore.MaxVariantBytes`.
- **G431:** `sandwavy-*` and other tiled cubes lay their pieces by position; reading one texture gives piece 1 everywhere. Copy the engine's selector and check it on the GPU.
- **G432:** "is something resting on it" must use the side walk's cover test; a bridge across air, a vine, a crossed plant or a cutout is not a lid.
- **G433:** palette ids dressed alike but numbered apart, or stacked runs of one material, split the greedy merge. Repack to one id and join touching runs.

## Flagged and unverified

- **Judgement calls awaiting human review:** none open. The owner chose "Both, with Sol" for dev.23 and dynamic-lights-off parity for dev.22.
- **Not yet human-tested (dev.23):** slab steps dimmed; the see-through edge closed; a coarse stand-in over glacier; low-sun shadows with both chunks cached.
- **dev.26:** the owner's reply ("Excellent. This looks good.") does not say whether he played it. Unchecked in game: a `/dlrefresh`ed shoreline against vanilla, shore foam along a half-block-deep edge, and a world reopened on an older mod version (expected: dry, untextured slabs there).
- **Deferred by review:** stacked slab cells at the chunk plane (dev.24); per-face tiling, underside UV parity and the redundant shader modulo (dev.25).
- **dev.21 played only together with dev.22:** the owner's glacier verdict came with the dev.23 reports. Whether the remaining 0.70-against-0.64 gap is visible is unconfirmed, and its cause is unexplained.
- **NVIDIA:** none of dev.21-dev.26 has been seen on the RTX 3060 Ti.
- **GitHub issue 2:** fixed in dev.22, no reply yet; the owner replies himself (a draft can be offered).
- **The general glacier texture rule** does not handle another mod's wildcard glacier textures after baking; such blocks stay at their paint.
- **`dev/DocCheck.ps1`:** 14,752 checks, 2 failures (2026-12-03), both pre-existing: two git-ignored files under `notes/` (`rain-weather-dev23/live-test/packet-probe/results.txt`, `rain-weather-dev25/checks-1.22.0.txt`) hold a personal Windows path. The check reads every file on disk, ignored ones included; nothing tracked is affected. The source-file count in `STATUS.md` was corrected to 198 (`LodWetSlab.cs`).
