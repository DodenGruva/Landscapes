# Session 146 — Glacier ice at vanilla's opacity, its slab and seam, and the minbrightness grey

**Date:** `2026-12-02` (session still open; later work is added below)
**Branch/commit:** `main` (`82fc3cf` dev.21, `1c7fa47` dev.22, `64c961f` dev.23)
**Mod version:** `0.5.4-dev.23`
**Assist protocol / blob / schema:** `1 / 5 / 6`

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

Three owner reports, each designed and reviewed with ChatGPT (`gpt-6.2-sol`) through the `ai-collab` bridge before a build:

1. **Distant glaciers too bright.** The owner's paired shots of one glacier, vanilla and cached from the same camera, measured vanilla's ice at about 0.64x ours (mean RGB about 103/114/119 against 163/176/182), while gravel and other blocks in the same frames matched within about 3%.
2. **Cached ground cyan at a raised `minbrightness`** (GitHub issue 2, opened 2026-11-05 on 0.5.2): at night, raising `minbrightness` turned cached ground cyan beside vanilla's neutral grey.
3. **After playing dev.21/dev.22** (screenshots and a video clip, 2026-12-02): the half-block glacier ice of a slab mod in his world still drew at full brightness, as bright steps along every glacier edge; and at the edge of vanilla's glacier ice he could see through it into distant ground or sky.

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

Verification:
- **Fixtures** (`GlacierSeamChecks`, 74 assertions): walls on every axis with face direction and packed face; only on the plane; across a section edge; through cave coverage; the cave fill cases (packed-only fill, ice-only fill at an internal plane and at a section edge, a cave floor on y = 64); lids under ice, inside ice crossing a plane and over ice; a snow-covered slab; water and coarse levels unchanged; coverage and shadow heights unchanged.
- **Mutations:** each rule removed in turn fails at least one assertion, except the floor's cave check, which is unreachable today. Fill takes the material above, so a filled cell under a non-ice run is never ice. Kept for symmetry on Sol's advice.
- **Benchmark:** `glacierfield` meshes every level-0 section on a real cache holding glacier or bordering one, twice (marked and unmarked), with all eight neighbours and the renderer's half-block settings. The owner's cache, 657 sections (344 holding, 313 bordering): opaque quads `9,192,995 -> 9,203,321` (+0.11%), clustered +0.11%, draw clusters 10,484 unchanged, water vertices identical, mesh time unchanged (71.0 ms a section, both).
- **Both games:** the checks project links the game DLLs from `$(VINTAGE_STORY)` and `dotnet run` rebuilds and recopies them; running the built binary directly does not. After each run the checks' `VintagestoryLib.dll` matched that install's file.

---

## Delivered

- **`0.5.4-dev.21` (`82fc3cf`):** `LodBlockPolicy.IsSeeThroughGlacierIce`; `VintageHorizonsModSystem.TextureColorFor` / `SeenThrough`; `PolicyChecks` cases. 33,109 assertions, 0 failures on 1.22.0 and 1.22.7. `dist/dodenslandscapes_0.5.4-dev.21.zip` (1,177,919 bytes, SHA-256 `67572668…7979`).
- **`0.5.4-dev.22` (`1c7fa47`):** closed-form vanilla light in `lodsurfacefinish.fsh` / `lodfragmentinputs.fsh`, uniforms from `LodTerrainRenderer`, lightning glow divisor; `StaticAssetChecks` parity with both vanilla functions; new `scripts/sky-light-check.py`. 0 failures on both games. `dist/dodenslandscapes_0.5.4-dev.22.zip` (1,178,438 bytes, SHA-256 `4fc280d2…01e3`). Owner-played: "Minbrightness matches great."
- **`0.5.4-dev.23` (`64c961f`):** slab code in the selector, texture rule with `IsBasic()`; seam faces in `LodMesher` (`OnSeamPlane`, `SeeThroughAtSeam`, `SeeThroughCell`, cell-by-cell internal walk); `SectionSnapshot.PaletteSeeThroughInVanilla`; renderer table and level-0 gating; new `GlacierSeamChecks` (pure suite) and `glacierfield` command; `SlabField`'s newest-cache pick skips `-silhouette.db`. 33,244 assertions, 0 failures on both games, Release 0 warnings. `dist/dodenslandscapes_0.5.4-dev.23.zip` (1,179,018 bytes, 93 entries, SHA-256 `f82f0284…e347`).
- All three copy-installed in both local Mods folders (older zips kept), committed locally on `main`, not pushed.
- **Documentation:** this record, the index row, `CHANGELOG.md`, `GOTCHAS.md` (G311 rewritten, G426-G428), `ARCHITECTURE.md` (decisions 127-129), `TODO.md`, `STATUS.md`.

## Decisions

- **Decision 127 — see-through glacier ice is drawn at its texture's opacity.** Its colour is the texture mean scaled by coverage, chosen by block code (`game:glacierice`, `game:ice-glacier`, the slab mod's glacier half block) or by one plain game glacier texture on every face, only while the block draws in the transparent pass. Rejected: a separate seam-band change (the band already follows the palette colour), moving ice into the water buffer (the murk regression), a texture-only rule for the slab (baking breaks it, G427).
- **Decision 128 — cached light follows `applyLight`'s closed form, including the level-0 grey.** With dynamic lights off it follows `applyLightWithoutPointLight`: no floor, no 1.05 contrast (owner's choice). Rejected: the reporter's additive grey (it shifts hue by day too) and keeping the old multiplier.
- **Decision 129 — glacier ice covers nothing on a level-0 chunk plane.** Cave-filled cells are asked by cell and still cover. Rejected: a one-chunk overlap under vanilla (owner keeps overlap at zero), a shader-side fix (the hollow has no faces to draw), keeping ice out of cave fill (changes fill materials and still left lids wrong), marking the corner neighbours (they feed cave light only).

## Traps

- **G311 (rewritten):** vanilla's level-0 block light is a neutral grey (`3/255`), not black. A floor scale that treats it as black turns a lifted night cyan. Hold any light change to `scripts/sky-light-check.py` and the C# transcriptions of both vanilla functions.
- **G426:** a block vanilla draws see-through exposes the cache's hidden inside across the per-chunk hand-over. Faces between solid cached cells do not exist. Any new see-through block needs its chunk-plane faces kept, at level 0.
- **G427:** texture collection bakes a wildcard texture in place into one base plus alternates, so `IsBasic()` and single-base comparisons fail on the live block. Build the baked form in checks, or name the block by code.
- **G428:** cave culling fills sealed air with a neighbouring palette id, which may be a marked id. A rule keyed on a run's palette entry must ask `cave.Fills` by cell, internal columns included.

## Flagged and unverified

- **Judgement calls awaiting human review:** none open. The owner chose "Both, with Sol" for dev.23 and dynamic-lights-off parity for dev.22.
- **Not yet human-tested (dev.23):** slab steps dimmed; the see-through edge closed; a coarse stand-in over glacier; low-sun shadows with both chunks cached.
- **dev.21 played only together with dev.22:** the owner's glacier verdict came with the dev.23 reports. Whether the remaining 0.70-against-0.64 gap is visible is unconfirmed, and its cause is unexplained.
- **NVIDIA:** none of dev.21-dev.23 has been seen on the RTX 3060 Ti.
- **GitHub issue 2:** fixed in dev.22, no reply yet; the owner replies himself (a draft can be offered).
- **The general glacier texture rule** does not handle another mod's wildcard glacier textures after baking; such blocks stay at their paint.
- **`dev/DocCheck.ps1`:** 14,745 checks, 2 failures, both pre-existing: two git-ignored files under `notes/` (2026-11-18 rain logs) hold a personal Windows path. The check reads every file on disk, ignored ones included; nothing tracked is affected.
