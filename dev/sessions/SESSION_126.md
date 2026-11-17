# Session 126 — Far Clouds, far weather and climate, cloud shadows, rain shafts

**Date:** `2026-11-16..17`
**Branch/commit:** `main`, 0.5.3-dev.12 at `2bd6e1d` (dev.1 `8ea202b`, dev.2 `ba663cd`, dev.3 `7bc0f4a`, dev.4 `c9b0221`, dev.5 `090263e`, dev.6 `75427b2`, dev.7 `6191f9d`, dev.8 `137dbac`, dev.9 `72588f7`, dev.10 `e5bd219`, dev.11 `430c15f`); `e275008` committed the earlier pending `hzbfield` and TODO notes
**Mod version:** `0.5.3-dev.12`, copy-installed to both Mods folders, not pushed
**Assist protocol / blob / schema:** `1 / 4 / 6`; protocol 1 gains feature bit 3 and the append-only `AssistClimateRequest` and `AssistClimateReply` (dev.6)

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

The owner asked how clouds could continue vanilla's into the distance and cast shadows on distant terrain. The game's
volumetric clouds (`FluffyClouds.CloudRendererMap` in VSEssentials, decompiled 1.22.7) keep a square grid of 50-block tiles,
`Clamp(arg / 50, 20, 200)` tiles from `InitCloudTiles(8 * view distance)`, so they reach 4x the view distance and cap at 5,000
blocks. A background thread fills each tile from the weather reader; `cloudmap.fsh` renders the grid into a small RGBA32F
map (r opacity, b/a the slab's bottom and top in tiles), and `cloudvolumetric.fsh` ray-marches it against the scene depth,
cached terrain included.

The session ran on Claude Fable 5.2 with coding delegated to an Opus 5.5 sub-agent and reviewed here (dev.1-dev.4), then
the owner switched the session to Opus 5.5 and moved the coding back to the main session (memory
`subagent-coding-only-on-fable`). The owner played dev.3, dev.4, dev.6 and dev.8-dev.11.

## Work narrative

### 1. Far Clouds (dev.1)

A Harmony prefix on `CloudRendererMap.InitCloudTiles(int)` raises the argument to twice the requested reach; the game's
200-tile clamp stays the ceiling. The mod never calls `InitCloudTiles`: a live change sets the game's own private
`requireTileRebuild`, which the game consumes inside `CloudTick` while the cloud thread is idle, so nothing races the
thread that walks the tile arrays. `.dlclouds on|off|<blocks>`, off by default, fails soft by name on any missing member.

Review finding, confirmed in the decompiled reader: the larger grid was mostly empty. A client holds only the map regions
it was sent; `WeatherSystemBase.getOrCreateWeatherSimForRegion` returns null elsewhere and the reader substitutes
`dummySim`, whose `GetBlendedCloudThicknessAt` is 0 (G346).

### 2. Far-weather fill (dev.2, dev.3)

dev.2 continued the player's own weather over the dummy slots. The sub-agent rejected patching the five small
`WeatherSimulationRegion.GetBlended*` getters (small enough to be inlined into their callers, G262) and instead marks the
cloud pass (prefix and finalizer on `UpdateCloudTilesOffThread`, a `[ThreadStatic]` reader mark) and swaps stand-in
simulations into that one reader's `AdjacentSims` in a postfix on `LoadAdjacentSims`. A `ContinuedCloudPattern` evaluates
the anchor pattern's world-wide noise at far tiles; the continuation equals the game's cache exactly inside the anchor
(19x19 tiles, worst difference 0). Review fix: read `farSim` once into a local, since `Uninstall` nulls it from the main
thread.

The owner asked about "your weather is everywhere". Algernon's Terrain Sampler 1.3.0 was read: `SampleColumn` returns
height, `ClimateColor`, rainfall, temperature and forest/shrub density, server side only. Rain cloud turned out to be one
world-wide field, `GetRainCloudness(conds, x, z, totalDays)` (two world-seeded noises plus the land's rainfall), zeroed by
`LoadLerp` only because far tiles lack a climate map. dev.3: far rain fronts are the game's own field fed the terrain
climate field's rainfall (a `CloudClimateSnapshot` copied on the main thread when the field publishes); each far region
gets a weather pattern picked with the game's `getWeight` per 3x3 region group and 7.5-hour epoch, one stand-in per
pattern. `.dlclouds fill on|local|off`. A review claim that the stand-ins' snapshot was empty was wrong
(`WeatherDataSnapshot`'s own constructor fills `Ambient` and `climateCond`); the stats packing bug was real (counts of
32,768 or more read as "no pass"). Owner, dev.3: "Clouds look great", fill on with "essentially no performance cost";
standing still no frame was held 10 ms or more; the game's cloud thread allocates 22-33 MB/s of `Vec3d` on the 200-tile
grid, gen0 pauses at most 3 ms.

### 3. Cloud shadows (dev.4)

`lodsurfacefinish.fsh` follows the light ray to the cloud level, blends four map texels by hand, and darkens by
`1 - exp(-opacity * path through the slab)`, the volumetric shader's own model; full cover equals vanilla's far block
shadow `1 - 0.5 * shadowIntensity`, faded to zero across the seam band; water's glint is weighted by brightness^4 as
`chunkliquid.fsh` does. The map is drawn at OIT 0.3, after opaque terrain, so the opaque stage reads last frame's placement
and the water OIT pass re-reads this frame's (G350). Unit 18. Shaders built first try; owner: "pretty good". He chose that
shadows stay independent of the game's shadow setting.

### 4. Developer > Clouds (dev.5)

Far Clouds, Far weather and Cloud shadows became switches under a new Developer > Clouds group with the status below them
(owner chose all three). Defaults on Developer > Plants had fallen into the dial groups' branch and reset the Farseer look
dials; fixed.

### 5. Far climate from the server (dev.6, dev.7)

The server answers the land's raw temperature and rainfall per 64-block cell for regions a client lacks: from its own held
map regions, otherwise by running the world's climate generator (`GenMaps.climateGen` under `EngineMapGate.MapLayers` and
`lock(climateGen)`, or Watersheds' `WatershedsGenMaps.climateGen` under its own lock), with forced climate around story
locations applied at `landformMapPadding` as both generators do (G351). Generated answers are withheld until the generator
reproduces held regions exactly (at least 3, four matches per mismatch). Owner's world: Watersheds matched 9 of 9; 270
regions answered in about 100 ms of work. Cells are sampled with `GetColorLerpedCorrectly` at the field's cell centres;
temperature is stored as the client stores its own reading, since descaling truncates (G352). The client asks nearest
first inside the field window, one request in flight, and writes only cells it cannot read itself and does not hold, only
into patches the store has answered for; stored patches now merge under learned cells. Far climate rose to real under
100% of the far sky. `.dlclouds climate on|off`.

The owner saw no distant rain. The server audit log showed `/weather setprecip` in use; the game saves that override with
the world until `setprecipa`, and while it is set rain cloud is uniform everywhere (G347). The game's field covers 20-70% of
land (measured offline with its own code), and an end-to-end check drove far tiles through the hooked game reader. dev.7's
status names a fixed precipitation.

### 6. Rain shafts (dev.8-dev.12)

Designed with the owner (start about 96 blocks, past vanilla's 30-60-block particles; on with Far Clouds). A background
thread builds a precipitation and snow-share table per 50-block world tile every 3 s from `GetRainCloudness`; an AfterOIT
pass at 0.95 marches at half resolution under the game's cloud map (read linearly through a sampler object) and rebuilds
with a copy of the seam fog's depth-aware upsample. Both shaders compiled first try. dev.8's table never started:
`long.MinValue` as "never" overflowed in `now - last` (G349); dev.9 fixed it.

The look, from the owner's paired screenshots (far off and inside vanilla's rain): dev.9 a pale even mist; dev.10 darker
and gathered into 224-block columns, but "possibly worse" with a pattern that stayed on the screen while the world moved and
columns nearly see-through; the pattern was a per-pixel march offset hashed from the screen position, copied from the seam
fog, whose shimmer since its cost cut has the same cause (G348). dev.11 removed the dither (pattern gone, owner) and made
columns dense; still too bright and misty. dev.12: rain a quarter of the fog colour, snow about half, columns 640/160
blocks with clear gaps, reach measured across the ground so far columns reach their foot. Seam fog: the march now starts
half a step in for every pixel; mock-up before and after (480 wide and `--cliff`): seam shows 1.0% average and worst from
every view, wall worst pixel within 3 points, steps per ray unchanged. dev.12 unplayed. Owner at close: rain shafts
"still unsatisfactory", to continue in another session.

---

## Delivered

- **0.5.3-dev.1-dev.4 (sub-agent code, reviewed):** Far Clouds (`FarClouds.cs`), far-weather fill and climate mode
  (`FarCloudFill.cs`), cloud shadows (`FarCloudShadows.cs`, `lodfragmentinputs.fsh`, `lodsurfacefinish.fsh`, unit 18).
- **0.5.3-dev.5:** Developer > Clouds; Plants Defaults fix.
- **0.5.3-dev.6-dev.7:** far climate from the server (`LodClimateServer.cs`, `LodClimateFeed.cs`, protocol additions,
  `LodClimateMemory` merge); `.dlclouds` names a fixed precipitation.
- **0.5.3-dev.8-dev.12:** rain shafts (`FarRainTable.cs`, `LodTerrainRenderer.RainShafts.cs`, `lodrainshafts.*`,
  `lodrainupsample.*`), Rain shafts switch; the seam fog's screen dither removed (`lodsilhouettefogvolume.fsh`,
  `scripts/fog-mockup/ShippedFog.cs`).
- **Checks:** far clouds 119, far climate 62, far cloud shadows 119, rain shafts 29; 27,400 assertions, 0 failures on
  1.22.0 and 1.22.7 at dev.12.
- **Documentation:** this record, index, changelog, gotchas G346-G353, decisions 82-85, wire history, TODO, STATUS,
  CLAUDE.md routing.

## Decisions

- **Extend the game's own clouds, not a second layer** (decision 82). A second layer would need its own seam with the
  game's clouds; a bigger grid of the same clouds has none.
- **Far weather follows the game's rules fed the land's climate** (decision 83); rejected: copying the player's weather
  everywhere (kept as `fill local` for comparison), patching the small shared getters.
- **Far climate comes from the server's held regions first, its generator only once it reproduces them** (decision 84);
  Algernon's `SampleColumn` rejected as the source (far more work per sample, climate read at a distorted position).
- **Cloud shadows match vanilla's far shadow and ignore the game's shadow setting** (owner); **rain shafts and the seam fog
  march without any screen-keyed dither** (decision 85).

## Traps

G346-G353 in `dev/GOTCHAS.md`: the client's dummy weather; a saved `setprecip`; screen-keyed dither; `long.MinValue` as
"never"; the cloud map's stage and filter; small getters inlined past a patch (with G262); Watersheds' climate generator
and its lock; the client's truncated temperature descale.

## Flagged and unverified

- **Rain shafts are unsatisfactory (owner).** dev.12's darker, sparser, full-height columns are unplayed. Open: whether a
  coarse noise can read as rain at 1-5 km at all, or whether shafts should follow the cloud cells' own shapes; colour
  against a bright sky; cost of 40 half-resolution steps (no `.dlhitch` comparison yet).
- **The seam fog without its dither is unseen in game;** the mock-up runs at full resolution, the game at half.
- **Developer > Clouds' layout** has not been seen on screen.
- **Far climate** is unverified on a dedicated server, with a second player, and without Watersheds.
- **Snow in the rain table** is judged 30 blocks above sea level, not at the ground.
- **Far Clouds stays off by default;** its cost on weaker machines is unmeasured.
