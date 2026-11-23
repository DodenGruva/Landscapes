# Session 136 — Distant lightning: storms flash, strike and rumble out to the horizon

**Date:** `2026-11-23`
**Branch/commit:** `main`, dev.82 `a8d32cf` to dev.92 `a02b8be`
**Mod version:** `0.5.3-dev.92`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and investigation

The owner asked whether distant rain and storms animate lightning. They did not: nothing of ours made a flash or a bolt.
The bolts he had seen within a kilometre were the game's own. The game's server rolls bolts in every loaded 512-block weather region, within 200 blocks of
the region's centre, and sends each to every player (`WeatherSimulationRegion.TickEvery25ms`, decompiled VSEssentials
1.22.7), so the game's own bolts reach about a kilometre. He asked for lightning in storms, particularly flashes rolling
through thunder clouds at night, where every distant cloud stayed black.

Evidence through the session: his replays in `Videos\Radeon ReLive\Vintage Story` (frames read in the browser pane through a
small local range-request server, since Python's own server cannot seek and the hidden pane throttles playback), his
`client-main.log` and `client-debug.log`, settings screenshots in `Pictures\Vintagestory`, and four `.dlframe 10 gpu`
captures at the close. The game's weather, lightning, ambient and cloud code was decompiled (VSEssentials, VSSurvivalMod,
VintagestoryLib). The steps were agreed with the owner: flashes in the cloud, bolts to the ground, the ground lit under
them, thunder later and scaled with distance, each judged at night before the next.

## Work narrative

### 1. Where thunderstorms are (dev.82, dev.83)

A thunderstorm is a weather event (light or heavy thunder) the game picks per region by weight beside "no event" and hail,
weighted by the region's rainfall and temperature (`weatherevents/*.json`: at least 12 degrees and 0.2-0.3 of rain), with
`LightningRate` the bolt chance per 25 ms server tick. Where the client holds a region's real weather (within one region of
the player) its event is used; farther out the event is drawn from the same weights deterministically per region group and
7.5-hour epoch, as the far weather draws its patterns (`FarWeatherPick.EventDraw`). Strokes are a pure function of the
clock: half-second slots hashed with world seed and region decide whether a stroke starts and shape it, so every player sees
the same lightning and nothing is stored. A stroke is two to six pulses rolling a few hundred blocks through the cloud.

dev.82 put the flashes in the game's cloud colour pass (`cloudmap.fsh`, patched in memory, fail-open). The owner's test
strokes lit, but natural storms never flashed while the game's bolts fell. dev.83's trace: the weather field held the land's
yearly mean temperature, while the game decides thunder by the temperature now (G392); a region the game is storming is
now trusted, and the far draw weighs the rain falling now, as the game's now-values climate does. A once-a-minute stroke
summary went to the log. Owner: **"Very cool! It works."** His log then showed eight strokes of ten dropped as too dry: a
storm covers part of its region, so dev.84 tries four spots in the region before dropping a stroke.

### 2. Smooth flashes in our own cloud pass, and bolts (dev.84)

His 12:53 replay showed a flash as a patchwork of lit squares: the game's colour pass holds one colour per 50-block tile
(G394). The ordered weather volume already draws the clouds instead of the game's renderer, so the flash is lit per sample
there (`lodprecipitationbody.fsh`), and the game's pass gets no flashes while ours draws. Rain under a flash catches it.

Bolts (step 2): beyond the game's own weather, 35% of strokes end in a bolt from the cloud base to the ground at the last
pulse, about a third of a second with return flickers. The game's bolt is a line a block wide; ours is a CPU-built ribbon
at least a few pixels wide (white core, soft glow) with one or two branches, added after the transparent pass and hidden
by nearer land through the scene's depth (the far plane already reaches cached terrain). Owner: **"It looks great!"**

### 3. Ground glow and thunder (dev.85)

Cached terrain under a flash or bolt brightens in the flash's light, in its own colour, after its light and before fog and
haze. Thunder: each stroke in a storm beyond the game's own weather queues the game's distant rumble (its near crack for a
bolt within 1.5 km) arriving at 343 blocks a second, volume `0.9 * exp(-d / 4000)`, deeper with distance, as weather sound;
near storms keep the game's thunder. Owner: **"Everything looks great. The sound works great."**

### 4. Thunder variety and sky glow (dev.86, dev.87)

Repeated claps sounded identical. The game has five thunder recordings (`assets/survival/sounds/weather`, which load in the
`game` domain, G400); each strike picks one of four treatments from its seed and nearly half roll on with a quieter second
rumble. He also wanted far lightning to light everything faintly in the dark: an ambient modifier of our own, kept last in
the game's list (G399), pulls scene, fog and cloud brightness toward full by a weight from the lit flashes and bolts, at
most 0.35, none by day. It is not one of the seam fog's local modifiers, so distant terrain and the fog lift too.

dev.86's claps ran far longer than their flashes: a lower pitch plays a recording slower, and three pitch cuts stacked to
a third of the speed (G393). dev.87 floors the pitch at 0.72, keeps the long very-near clap for close bolts, and brings the
second roll within a second. dev.87 also lit the area under the game's own bolts (`simLightning.lightningFlashes`), widened
the cloud light, and added `.dlclouds lightningtest 1` (in the cloud only) and `2` (with a bolt).

### 5. The whole cloud lights (dev.88, dev.89)

dev.88 took his settings screenshot as defaults and added Glow area. His 15:11 replay showed each flash as a thin bright
slab along the cloud's underside, the cloud above dark: a flat strip from the side (G395). dev.89 makes each flash a ball of
light 120 blocks above the cloud level, a little taller than wide, with a glow fading through the whole cloud it is in (a
ninth of the centre's light three radii out, a twentieth at five, gone by eight; owner: "the entire cloud in which the
lightning originates should light up, with fading light as it gets further away from the source"). The game's bolts light
at 0.6 of ours (owner: proportionally off for its thin bolt). Owner: **"Excellent."**

### 6. Vanilla terrain, facing and hill shadows (dev.90, dev.91)

Flash and bolt glow areas were split (he sets bolts at 800%). The glow stopped at the vanilla area: the vanilla world shader
patch now adds it before fog in both of the game's fog-and-shadow functions. A vanilla pixel is already texture times light,
so it is divided by distant terrain's light at the seam to recover the texture for sky-lit ground (G397).

He noted strikes lit everything with no shadows. Three routes were priced: a real shadow map per bolt (large, risky engine
hooking, a hitch per strike), shadows from our land height maps (B), and lighting surfaces by their facing (C). He chose B
and C. C: each spot knows its source (a flash's cloud base, a bolt's mid channel) and a surface is lit by
`clamp(0.5 + 0.9 * dot(n, toSource), 0.15, 1.3)` with derivative normals. B: ten samples of the coarse land height map
toward a bolt hold its light back behind a hill or forest, skipping the receiver's own cell. The vanilla shaders receive
the height map only while sun shadows draw, never at night, so it is bound whenever a bolt is lit (G396). Owner:
**"Everything looks good."** dev.92 takes his final settings as defaults.

### 7. Frame cost at the close (dev.91)

Four `.dlframe 10 gpu` captures, 2026-11-23 15:58-16:01 local, his RX 9070 XT. He saw about 300 FPS one way and about 220
toward a mountain with a storm behind it. Medians per frame:

| | Open view | Mountain + storm |
|---|---|---|
| Captures | `frames-20261123-220050` (2,996 frames) | `215855`, `220010`, `220125` (2,340 / 2,293 / 2,257) |
| Frame | 3.24 ms (308 fps) | 4.26-4.43 ms (226-235 fps) |
| GPU total | 3.00 ms | 4.17-4.35 ms |
| `vh:lod opaque` (cached terrain) | 1.30 ms | 2.25-2.40 ms |
| `dl:ordered-weather` (clouds and rain) | 0.54 ms | 0.51-0.67 ms |
| `vh:silhouettefog` (seam fog) | 0.09 ms | 0.07-0.17 ms |
| `vh:lightningbolts` | 0 | 0 (no bolt fell while recording) |

The frame is GPU-bound both ways. About 1 ms of the 1.3 ms is cached terrain drawing: the mountain view puts far more
distant terrain on screen. The storm costs about 0.1 ms. The slowest 1% of frames sit within about 0.3 ms of the median, so
no flash spikes were seen. Investigating the terrain cost is planned (owner), not started.

---

## Delivered

- **dev.82** (`a8d32cf`): `StormLightning` (storms, strokes, pulses), `CloudLightningShaderPatcher` (flashes in the game's
  cloud colour pass, fail-open), Developer > Lightning (switch, rate, brightness, size), `.dlclouds lightning on|off|test`.
- **dev.83** (`21d2189`): held regions trust the game's thunderstorm; far draw by falling rain; minute summary in the log.
- **dev.84** (`608c059`): per-sample flash light in the ordered cloud pass, rain lit, four placement tries, ground bolts
  (`LodTerrainRenderer.LightningBolts`, `lodlightningbolt.vsh/.fsh`), Ground bolts dial.
- **dev.85** (`9aa6a2d`): ground glow on cached terrain; thunder; Ground glow and Thunder volume dials.
- **dev.86** (`6a6d4e1`): thunder treatments and second rolls; sky glow; Sky glow dial.
- **dev.87** (`bad4f67`): thunder pitch floor 0.72; the game's bolts light the cloud, ground and sky; broad cloud glow;
  `.dlclouds lightningtest 1|2|<blocks>`.
- **dev.88** (`d5eeaed`): his settings as defaults; Glow area; Ground glow to 600%.
- **dev.89** (`cd00d81`): flash as a ball of light fading through its whole cloud; the game's bolts at 0.6; Glow area to 1000%.
- **dev.90** (`2c146af`): Flash glow area and Bolt glow area; glow on vanilla terrain; `vanilla-shadow-check.py` mirrors it.
- **dev.91** (`cdf8123`): facing shading and bolt height-field shadows on both terrains; `scripts/lightning-glow-check.py`.
- **dev.92** (`a02b8be`): defaults from his 16:07 screenshot: rate 100%, brightness 150%, size 175%, bolts 35%, ground glow
  300%, flash glow area 300%, bolt glow area 800%, thunder 100%, sky glow 150%.
- Every build copy-installed in both profiles; 28,630 assertions, 0 failures on 1.22.0 and 1.22.7 for dev.92
  (`StormLightningChecks`, 162). In OpenGL on both games: the seven patched vanilla world shaders
  (`vanilla-shadow-check.py`), the weather pass (`rain-curtain-check.py --volume`) and the terrain glow block
  (`lightning-glow-check.py`: wall toward a bolt 1.198, away 0.138; ground in the open 0.426, behind a hill 0).
- Client config gains `DistantLightning`, `LightningRate`, `LightningBrightness`, `LightningSize`, `LightningBolts`,
  `LightningGroundGlow`, `ThunderVolume`, `LightningSkyGlow`, `LightningGroundGlowArea`, `LightningBoltGlowArea`.
  `FarRainTable.Cell` gains `Temperature` and `Rainfall` (in memory only). Protocol/blob/schema unchanged.

## Decisions

- Thunderstorms are the game's: its event where it runs the region, its weights elsewhere; strokes hashed from the clock
  (decision 108). Rejected: our own storm model.
- Flash light is lit per sample in our ordered cloud pass as a 3D ball fading through the cloud; the game's tile pass is a
  fallback only (decision 109). Rejected: per-tile light (squares), light at the cloud base (a slab).
- Our bolts only beyond the game's own weather; the game's bolts lit at 0.6 (decision 110).
- Thunder from the game's recordings, delayed and scaled by distance, never doubling the game's (decision 111).
- Sky glow is an ambient modifier of our own, kept last; ground glow on both terrains by facing, with height-field shadows
  for bolts (decision 112). Rejected: a real shadow map per bolt (cost, a hitch per strike, engine hooking).
- Owner's settings are the defaults (dev.88, dev.92).

## Traps

G392-G401 in `dev/GOTCHAS.md`: the game's now-values climate (G392), pitch stretching a clap (G393), the per-tile cloud
colour (G394), a flash at the cloud base (G395), vanilla shaders without the height map at night (G396), recovering a
vanilla pixel's texture (G397), reading a replay offline (G398), ambient modifier order (G399), survival assets in the game
domain (G400), comments inside a patcher constant break `vanilla-shadow-check.py` (G401).

Also: I first reported the 03:19 replay as a clear starry sky after sampling only the top half of each frame; the owner
corrected me. Whole-frame measurement found the four test flashes (G398).

## Flagged and unverified

- **Not seen yet:** a bolt hidden behind a hill by depth (he found it hard to frame); hill shadows from a bolt (dev.91) in a
  natural storm; dev.92's defaults (version and defaults only).
- **Not built:** nearer rain or cloud between the camera and a bolt does not dim it; the game's fallback cloud pass still
  lights per tile; thunder is not directional; ground under torches or lamps catches less glow in vanilla terrain than it
  should (the seam light is the sky's); individual objects cast no lightning shadows.
- **Unmeasured:** NVIDIA; GPU time while a bolt is lit (no bolt fell during the captures).
- **Planned:** the cached terrain cost in views full of distant land (TODO).
