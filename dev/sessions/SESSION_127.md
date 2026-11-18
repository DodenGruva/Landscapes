# Session 127 — Rain from its clouds, terrain shadows, steady distant light, distance haze

**Date:** `2026-11-17`
**Branch/commit:** `main`, 0.5.3-dev.20 at `bfb979d` (dev.13 `c57295e`, dev.14 `fa5463a`, dev.15 `f4d2f86`, dev.16 `7c99061`, dev.17 `3d6924f`, dev.18 `373711d`, dev.19 `f54a95e`); `7e3bc70` the TODO notes from the Ghostchunks comparison
**Mod version:** `0.5.3-dev.20`, copy-installed to both Mods folders, not pushed
**Assist protocol / blob / schema:** `1 / 4 / 6` (unchanged; the client config gains the cloud-look and haze keys listed under Delivered)

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

The owner set Ghostchunks 1.6.24, a popular LOD mod, beside ours in one world (`Pictures\Vintagestory`, 2026-11-17
16:13-16:58) and asked for a comparison. Its client log names what it patches into the game's cloud shader: "volumetric
clouds: globe, height, reach, haze and lightning". Three differences stood out: its rain hangs as a grey curtain from a
visible cloud base where ours drew dark boxes; its far land fades into haze with distance; and its slopes shade one another.
Measured on the paired rain scene: its distant mountains at 151 grey against a 164 sky, ours at 119 in full colour; its rain
curtain about two thirds of its cloud base's brightness (140 against 210). The owner noted that scene was unusually hazy.
The rest of the comparison (far speckle, overcast sky streaks, our frame-rate lead, 248 against 159 FPS there) went to TODO.
Ghostchunks' mechanisms were not read; everything here is our own, from the game's decompiled code (1.22.7, `ilspycmd`).

The owner played dev.13 to dev.19 and judged each from his own screenshots; dev.20 is unplayed. He set the rain tone (0.35)
and cloud shadow depth (0.55) by hand on dev.14's live dials.

## Work narrative

### 1. Rain shafts: from boxes to curtains (dev.13-dev.15)

dev.12's columns were a 640/160-block cell pattern under a sharp threshold, coloured a quarter of the fog colour: hard-edged
dark boxes floating under thin cloud. dev.13 removed the cells: soft 160-block folds and falling streaks under the game's
cloud map's thick parts, neutral grey from the fog colour, about 0.6 opaque across 500 blocks. Owner: "much better ... still
not quite there"; it read as white mist. Measured: the curtain came out at 208 against the cloud's 219, because the fog
colour in rain is far brighter than a cloud's underside (G358). dev.14 takes the grey from the game's own lit cloud colour
(`CloudRendererMap.TextureCol`, the cloud map's second image), 56-block streaks, and live `.dlclouds raintone|raindensity|
shadowdepth` dials. The owner settled tone 0.35 and depth 0.55, and found the curtain's sides "poorly defined so that it
still seems a general fog": the game's rain field changes slowly across the land, so a ramp on it spread a side over hundreds
of blocks (G359). dev.15 sharpened the sides (a contour of the rain field and of the cloud's solid part) and put every setting
on a Developer > Clouds dial at the owner's request. Owner: edge softness "a bit of a wash ... it almost feels like we need to
re-evaluate our approach".

### 2. Rain from its clouds, hidden by nearer ones (dev.16)

The owner then saw rain under barely any cloud, dark rain showing through nearby white clouds, and a mountain clearly visible
inside a storm. Read in the game: a cloud tile's targets come from the weather reader, which only leans thickness, opacity and
brightness toward its rain-overlay pattern by the tile's rain cloudiness (`pgetBlendedCloudThicknessAt` and siblings), so
light rain falls from a thin sheet (G357). The rain pass runs after the clouds are composited and clouds write no depth, so
rain was painted over every nearer cloud (G356). I proposed rain only under the cloud map's cores; the owner corrected it:
"I want us to draw rain wherever it is ACTUALLY raining. If the cloud map ... doesn't have clouds over where it's actually
raining, we need to PUT clouds there", and "I'm okay changing some vanilla behavior to sensibly fit with our mod".

dev.16: `RainClouds`, a prefix and postfix on the game's tile pass. The prefix copies each tile's values; after the game's
pass every raining tile (rain cloudiness above one half, the game's own rule, kept per tile near and far) gets a floor on its
targets, thick, nearly opaque, darker and not flat, scaled by the Rain clouds dial and how hard it rains, and is eased from
its pre-pass value with the game's own `LerpTileValue` rule. Rain shafts fall wherever the rain table says, no longer gated by
the cloud map; they are densest under the cloud base and thin to half toward the ground; and before drawing, the march
measures the game's clouds between the camera and the first rain with the game's own model and dims the rain by them. Cloud
shadows near vanilla give way by how solid the cloud over the player is (the game dims the whole view there). The owner moved
on from rain after dev.16 without judging it.

### 3. Cloud shadows (dev.14-dev.16)

The owner noticed Ghostchunks' storm darkens the ground beneath it and ours did not. Ours followed the game's
`shadowIntensity`, which drops with the weather where the player stands (G354), and took at most half the light. dev.14 uses
its own depth (0.55) faded only by the sun's height and daylight. Shaded ground then brightened as the player approached and
darkened again once vanilla took over: our shadow faded across the seam band and vanilla terrain has no cloud shadows at all
(its shaders were read; G360). dev.15 holds the shadow to the seam by default (Shadow fade at seam dial). Owner: "Darkening
on approach is better". His next shot showed a hard stepped line at vanilla's edge under a shadow; dev.16's player-cover give-way
is the answer, not yet confirmed.

### 4. Terrain shadows (dev.17-dev.18)

"Can we add very cheap shadows?" The packed 12-byte quad has no spare bit and quads are greedy-merged, so nothing can be baked
into the mesh. Two options were put to the owner: a height map marched toward the sun, or screen-space shadows (cheapest to
build, but gone when the caster is off-screen and dependent on the view). He chose the finer height map that also shades
forests, then asked whether trees would cast shadows: a height map holds one top per cell, so a tree is a solid column to its
canopy and casts a canopy-sized blob; at level-0 distances a block is one to three pixels, so the blob is what reads.

dev.17: `LodShadowHeightField`, a 1024 x 1024 ring of 8-block cells (about 4 km each way, R16 with repeat wrap and linear
filtering, unit 19) holding each cell's MEAN top of land and canopy from levels 0-3. The mesher notes each column's top as it
already walks the column (leaves in, plants and snow out) and hands each section's cell tops back with its mesh. The renderer
stamps them in (the finer level wins), keeps the stamps to refill the strips that enter as the ring follows the camera in
64-cell steps, and uploads at most 64 changed rows a frame. The fragment shader takes twelve widening steps toward the sun
(12 to about 700 blocks). Owner: "Mostly looks good, but smaller stuff, like tiny hills and things feel like they need shadows
too." The 8-block mean averages them away (G361). dev.18 adds a second ring, 2-block cells about 1 km each way, level 0 only,
each the HIGHEST top of its columns, and eight short steps (2 to about 43 blocks) before the coarse march. Level 0 reaches
about 930 blocks on his settings (automatic thresholds). Owner: "Looks good. Performance seems good too."

### 5. Low sun and the player's light (dev.19)

Shadows vanished with the sun low, and distant terrain was lit by the light at the player's position. Both came from values
the game computes for where the player stands (`SystemRenderShadowMap`, `AmbientManager`, decompiled): its drop-shadow
intensity ramps down as the sun nears the horizon and is lowered by the fog at the player, and its blended ambient colour
includes the `weather`, `lightningambient`, `desertstorm` and `blackfogincaves` modifiers (G354, G355). dev.19: terrain shadows
follow the sun's own height (`SunPositionNormalized`), full until about three degrees, and fade under a cloud that hides the
sun there; distant terrain is lit by `LodSteadyFogColour.SteadyAmbient`, the game's ambient blend without the local
modifiers, and the daylight boost by a steady drop-shadow intensity, both taken in from the game's own values at the vanilla
edge over 512 blocks. Owner: "Looks very good."

### 6. Distance haze (dev.20)

"Can we now add a haze effect to LOD that increases with distance?" Cached terrain goes toward the seam fog's steady colour:
zero at the vanilla edge, then strength times `1 - exp(-distance / haze distance)`, thinner where the air between camera and
ground is high above sea level (400-block falloff), laid on before the far edge's fade into Farseer's colour so that join is
unchanged. A new Developer > Haze group carries Distance haze (60%) and Haze distance (3 km). This partly reverses the
Session 63-64 rule that the game's atmosphere stays exactly as the game makes it; the owner asked for it, and vanilla terrain
is untouched. Unplayed.

### 7. Checks

New: `RainCloudChecks` (the game's members, its rain rule, the floors, our easing equal to `LerpTileValue` by reflection) and
`TerrainShadowChecks` (cell means and highest tops, finer-wins stamping, the ring following the camera including a partial
move, wiring of every uniform in every terrain program, the steady light against a hand-worked blend, the low-sun march, the
haze before the far fade). Three lighting checks in `StaticAssetChecks` now pin the blended form of vanilla's formula.
27,639 assertions, 0 failures on 1.22.0 and 1.22.7 at dev.20. The 1.22.7 count came out 27,394, 27,300 and 27,504 on single
runs at dev.14, dev.15 and dev.19 and the full count on reruns; 0 failures every time (Flagged).

---

## Delivered

- **0.5.3-dev.13:** rain shafts as a soft grey curtain under thick cloud; `.dlclouds here` reports the game's rain where the
  player stands against the far weather's.
- **0.5.3-dev.14:** rain grey from the cloud's own colour (`FarCloudShadows.Frame.ColourTextureId`); cloud shadows of their
  own depth, not the game's `shadowIntensity`; live dials.
- **0.5.3-dev.15:** `CloudLook` and five dials on Developer > Clouds; sharper curtain sides; cloud shadows held to the seam.
- **0.5.3-dev.16:** `RainClouds` (`VintageHorizons/src/Render/RainClouds.cs`); rain where the game's rain field says,
  occluded by nearer clouds, hanging from the cloud base; cloud shadows give way by the player's own cover near vanilla.
- **0.5.3-dev.17-dev.18:** terrain shadows (`LodShadowHeightField`, coarse and fine rings, units 19 and 20; `MeshResult`
  `ShadowTops` and `FineShadowTops`); Terrain shadows and Small terrain shadows dials.
- **0.5.3-dev.19:** terrain shadows by the sun's height and the cloud above; steady distant light
  (`LodSteadyFogColour.SteadyAmbient`, `SteadyShadowIntensity`).
- **0.5.3-dev.20:** distance haze; Developer > Haze.
- **Config keys:** `FarCloudsShadowDepth`, `FarCloudsShadowSeamFade`, `FarCloudsRainTone`, `FarCloudsRainDensity`,
  `FarCloudsRainClouds`, `TerrainShadows`, `SmallTerrainShadows`, `HazeStrength`, `HazeDistanceKm`.
- **Commands:** `.dlclouds here | shadowdepth | seamfade | raintone | raindensity | rainclouds | terrainshadows |
  smallshadows | haze | hazedistance`, saved.
- **Checks:** `RainCloudChecks`, `TerrainShadowChecks`; 27,639 assertions, 0 failures on both games.
- **Documentation:** this record, index, changelog, GOTCHAS G354-G361, ARCHITECTURE decisions 85 (amended) and 86-89,
  TODO, DONE, STATUS, CLAUDE.md routing.

## Decisions

- **Rain has a cloud above it, and falls where the game says it rains** (owner; decision 86). Rejected: rain only under the
  cloud map's cores (the owner: rain requires clouds, so put them there); a second cloud layer of our own.
- **Rain is hidden by the clouds in front of it**, measured with the game's own cloud model (decision 86).
- **Cloud shadows have their own depth, hold to the seam, and give way only by the player's own cover** (owner, decision 85).
- **Terrain shadows come from height maps, not screen space or baked shading** (owner; decision 87). Screen-space shadows
  rejected for losing off-screen casters and following the view; baking rejected for the full packed format.
- **Distant light leaves out the player's own weather**, taken in from vanilla's at the seam (owner; decision 88).
- **Distance haze on cached terrain only** (owner; decision 89), reversing in part the Session 63-64 rule for distant terrain;
  vanilla terrain's atmosphere is untouched.
- **Every tuning value is a dial on the Developer tab** (owner, 2026-11-17: "any settings, put them on a dial").

## Traps

G354-G361 in `dev/GOTCHAS.md`: the game's drop-shadow intensity is a player-local, low-sun-fading value; its blended ambient
colour carries the player's weather; a post-cloud pass is not hidden by clouds; light rain falls from a thin rain-overlay
cloud; the fog colour in rain is far brighter than a cloud's underside; ramps on the slow rain field make fog; vanilla terrain
has no cloud shadows; a mean height map averages small hills and trees away.

## Flagged and unverified

- **dev.20's haze is unseen;** its colour at sunset and night, a line at the vanilla edge or the Farseer edge, and whether the
  seven-tab strip fits are all unconfirmed. It does not yet thicken in rain or fog.
- **dev.16's rain is unjudged:** rain clouds over every raining tile, occlusion by nearer clouds, and the curtain hanging from
  its base. Whether a far storm the game holds now appears where vanilla rains (`.dlclouds here` has not been run).
- **The player-cover give-way at vanilla's edge** (dev.16) rests on the game dimming the whole view under the player's cloud;
  a hard line there is unconfirmed either way. Cloud shadows on vanilla terrain itself would be the full answer.
- **Low-sun speckle:** terrain shadows at a grazing sun may stripe voxel slopes; dev.19's low sun is the first real test.
- **Costs unmeasured:** rain shafts' 40 + 24 steps at half resolution, terrain shadows' 12 + 8 taps; the owner reports
  performance "seems good" through dev.18, with no `.dlhitch` pair.
- **The fast tier's assertion count on 1.22.7 varied** on single runs (27,300-27,504 against 27,607) with 0 failures; reruns
  gave the full count. The cause is not identified.
