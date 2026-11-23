# Plan — Distant Lights on every face

> Tier 3 plan. Written in Session 135 (2026-11-23) at the owner's request; nothing here is built. Read
> `dev/ARCHITECTURE.md` decision 73 and `dev/GOTCHAS.md` G326 first.

## Goal

Owner, 2026-11-23: "I want us to light all faces, surfaces, and objects however vanilla lights things." Distant Lights
(0.5.2-dev.21, decision 73) lights cached ground only. This plan extends it to walls, roofs, tree canopies, plants and
markers, and then cached water, by the game's own rule.

## What happens today

- **Capture** (`LodWorker.Capture`, observed captures only) reads one light word per column: the cell just above the
  column's top, where the top is the rain map's height (raised one for a reed). `LodBlockLight` packs level, hue and
  saturation into a `ushort`.
- **Storage:** `LodSection.BlockLight` is one `ushort` per column (64x64), replaced whole. It is stored in the fourth
  append-only tail of blob format 4 (count, then column and value pairs). Mips keep the brightest of four.
- **Drawing:** a lit section holds one 64x64 tile in a 2048x2048 RGBA8 texture (1,024 tiles at most, `LodBlockLightTiles`).
  The tile number plus one rides in the section record's float at offset 28. `lodsurfacefinish.fsh` mixes the light the
  way `applyLight` does, only under `VH_BLOCK_LIGHT`, which only `lodterrainbody.fsh` defines, so cached water is unlit.
- **Results:** every face of a column takes the column's one value. A wall takes the light of the ground at its foot, as
  the TODO puts it. A roof or canopy takes the cell above its top, which lamps under it rarely reach, so roofs and
  treetops near lamps stay dark. Ground under trees records nothing, but it is hidden by the canopy anyway.

## The game's rule

A block face is lit from the cell in front of it: the neighbour cell that face looks into
(`TCTCache.CalcBlockFaceLight`; with smooth lighting, from the four cells around each corner on that side). A top face
looks into the cell above it, a north wall into the cell north of it. Block light spreads from each source and drops one
level per block, and light-absorbing blocks reduce it further, so lit cells lie within about 18 blocks of a source.

## Design

### 1. Capture: the light in front of every visible face

For each column, record the block light of the cells its visible faces look into:

- **Top face:** the cell above the top, as today.
- **Walls:** a wall on a column's side spans from the neighbour's top up to this column's top. Its faces look into the
  neighbour column's cells at those heights, which are open cells above the neighbour's top. So for every column it is
  enough to record the open cells from just above its own top up to the tallest of its four neighbours' tops. Each
  wall's light is then stored in the column it looks into.
- **Plants and markers** sit in the cell above the top: the top-face value covers them.
- **Leaf canopies:** the canopy is the column's top run. Its top face looks into the cell above, which the game lights
  the same way. Read the light inside the leaf cells as well, since light passes through leaves partly, and keep the
  brightest. That follows what the game shows on canopy tops near a lamp. To decide in build 1: compare against the
  owner's vanilla shots.

Only cells with light other than 0 are kept. The extra light reads happen inside the walk capture already makes, so the
added work is a handful of reads per column next to a lit area. In a section with no light anywhere it is the one read
done today.

### 2. Storage: a fifth append-only tail

- `LodSection.BlockLight` becomes per column a short vertical run: a base height (the first open cell) and up to N
  values above it. N is capped; first proposal 32. Kept sparse: only columns with any light.
- **Format:** a fifth append-only tail in blob format 4. Old rows keep the fourth tail and read as today's top-only
  light, so existing caches keep their ground glow. A reader that knows the fifth tail ignores the fourth when both are
  present. Record it in `dev/WIRE_HISTORY.md`. A schema bump is not needed: nothing old changes meaning.
- **Mips:** the brightest of four at each height, measured from the same base, which needs the base to be the lowest of
  the four columns.
- **Refresh:** land gains the fuller light as its chunks load again, as with dev.21. The TODO already notes that a
  `FingerprintRule` bump would force one re-sweep per world; the owner decides that separately.
- **Cave culling's copy:** any new field must reach cave culling's section copy too (G326).

### 3. Drawing: a 3D light grid per lit section

- Lit sections get a tile in a 3D texture: 64 x 64 columns x N heights, RGBA8, with the section's base height beside the
  tile number. Memory per tile at N = 32: 512 KB. Lit sections in the owner's three caches: 24-63, which is about
  12-32 MB. A cap on the tile count (first proposal 128 tiles, 64 MB, the rest falling back to top-only), plus a logged
  count of refusals, unlike today's silent `Refused`.
- **Shader rule:** each fragment takes the cell in front of its face: its world position plus half a block along its
  normal, rounded to a cell, then looks that cell up in the section's tile. Top faces, walls, roofs, canopies, plants and
  markers all follow the one rule. Linear filtering between cells stands in for smooth lighting.
- **The mix** stays the dev.21 `applyLight` mix in `lodsurfacefinish.fsh`.
- **Levels:** one texel per column at every level, as today. At level 1 and beyond, a column covers several blocks, so
  the light at a height is the brightest of the blocks it stands for.

### 4. Water (a later build)

Cached water draws through `lodwaterfragment.fsh`, which includes `lodsurfacefinish.fsh` without `VH_BLOCK_LIGHT`. The
water vertex path needs the tile number and base, and the water programs need the texture bound. The same rule applies:
a water surface takes the cell above it.

## Builds

1. **Capture and storage.** Record the vertical runs, the fifth tail, mips, cave culling's copy. Draw from them as
   today, from the top value only, so nothing looks different. Checks: round trip of the new tail, old rows read as
   before, mips keep the brightest at each height, a fixture section with a lamp beside a wall records the wall's cells.
2. **The 3D tiles and the face rule.** Owner test at night, at a few places (a village, a lamp by a cliff, lamps under
   trees), with `.dlframe` pairs with Distant Lights on and off, and a vanilla-and-cached shot pair at the seam band.
3. **Water.**
4. **If wanted:** a `FingerprintRule` bump, so every world picks the fuller light up once without waiting for chunks to
   load again.

## Open questions for the owner

- **Tall walls:** a cliff face taller than N blocks above its foot keeps the top N; above that it takes the last value.
  Is 32 enough? Light reaches at most about 18 blocks from a source.
- **Canopies:** light read inside leaves or only above them (see 1).
- **Memory cap:** 128 lit sections at 512 KB each.
- **The re-sweep** (build 4): whether to force one.

## Risks

- **Packed quads have no spare bits** (decision 73's rejected option), so the face rule must come from the position and
  normal in the shader. The normal is known per face: check what each terrain path (packed, indirect, retired expanded)
  hands the fragment.
- **The seam band:** at the vanilla edge the game's own faces sit beside ours. A mismatch in level or colour shows there
  first. Judge it from the owner's paired shots.
- **NVIDIA:** dev.21's glow was never looked at there (TODO).
