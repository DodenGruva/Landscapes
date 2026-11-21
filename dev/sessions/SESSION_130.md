# Session 130 — Ground under weather, the water handoff and terrain shadows on vanilla terrain

**Date:** `2026-11-20`
**Branch/commit:** `main`, dev.43 `0ab8380`, dev.44 `55928aa`, dev.45 `b62b370`, dev.46 `7f05cd3`, dev.47 `60d4e57`,
dev.48 `304043c`, dev.49 `584d6e0`, dev.50 `a1289d7`, dev.51 `b24326b`
**Mod version:** `0.5.3-dev.51`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and investigation

Three requests from play, in order: a visible footprint under distant rain, snow and hail; cached water that failed to
fill in at the vanilla handoff under rain; and terrain shadows that vanished a chunk at a time as the player walked from
cached ground onto vanilla ground. The owner's evidence was ReLive clips and screenshots. No game process was launched in
this session. Clips were stepped through in the built-in browser from a localhost server, and screenshot brightness was
measured by reading pixels on a canvas.

## Work narrative

### 1. Ground under far weather (dev.43)

Cached terrain reads the falling weather's own 50-block cells (`FarRainTable`, amount and type code). Rain darkens the
ground, snow lightens it toward snow white and hail toward a pale blue-white. Cells blend between centres with a
world-anchored noise edge, reach full strength at an amount of 0.15, and fade out across the seam band, because vanilla
terrain never changes under rain. Snow and hail favour up-facing surfaces. Land only, before lighting. The terrain
program uploads the shared rain table at frame start; the upload now restores texture unit 0, the active unit and the
unpack alignment. Defaults 40/45/40% on three dials under Developer > Haze, because the Clouds page has no room left in
the 640-unit window, and `.dlclouds wetground|snowground|hailground`. Owner: "Looks good."

### 2. Cached water hidden at the handoff by clouds and weather (dev.44)

The owner's clip showed black chunk-sized pits in lakes under rain that filled in only when he moved further. He
corrected the first reading: it was the cached water that failed, not the game's. The water junction test treats the
transparency target's revealage (attachment 1) as proof of vanilla water when liquid depth also says water. Clouds and
the ordered rain, snow and hail draw into that revealage at OIT 0.30, before the game's chunks at 0.37, so in chunks where
vanilla draws its ground but its water's alpha has faded, rain in front read as vanilla water and the cached water was
discarded a chunk at a time. Thin cloud did the same per pixel, which the owner had seen as streaks. A second copy of
revealage at OIT 0.365 is now divided out of the 0.38 copy, leaving only what the game's chunks added (G366, decision 95).
Owner: "Looks much better."

### 3. Terrain shadows on vanilla terrain (dev.45-dev.51)

The shadow's loss was a handoff: cached terrain marched its height maps, vanilla terrain had only the game's shadow map,
which holds only what the game draws near the player. Copying or patching the game's terrain shaders was ruled out by
G117, so a full-screen pass runs at opaque 0.375, between the game's terrain (0.37) and ours (0.38), reconstructs each
pixel's position from depth, marches the same two height maps and multiplies the game's pixel.

| Build | Change | What the owner's clips or screenshots showed |
|---|---|---|
| dev.45 | Occluders inside an assumed radius of the game's map left to the game; open-sky guard on the fine map | A lit disc with a hard edge around the player; bright rings around every tree |
| dev.46 | Read the game's shadow map and face shade, darken only as far as the game left the pixel brighter | A dark chunk-edged rectangle near the player. Likely double darkening from a mismatched map lookup; not confirmed |
| dev.47 | Give way by the game's own receiver fade (`shadowcoords.vsh`) on cached and vanilla terrain alike, from the owner's reference videos | Better; bright outlines on every step edge; tree shadows doubled in the fade band |
| dev.48 | No screen-space normals; small shadows off wherever the game draws any | Owner: "Bright lines are gone." A lit ring wherever a hill the game does not draw shaded the ground near the player |
| dev.49 | Split by caster | The overlapping shadow far darker on vanilla ground |
| dev.50 | The cloud at each spot weakens the shadow, as on cached terrain | Still darker, also on a clear day |
| dev.51 | The game's own darkness on its ground | Unplayed |

After dev.48 the owner asked whether one shadow system should handle everything, and whether to suppress the game's.
The recommendation was to keep the game's shadows, which alone draw tree shapes, overhangs, interiors and entities, and to
divide the work by caster instead of by distance. The owner tested ours alone first (game shadow quality off; the code
already handed every caster to us there), then chose the split. In dev.49 each point the march finds belongs to the game
when it lies inside the far shadow map's sampled box (the same 3% border and depth limit as `shadowcoords.vsh`) and in a
chunk the game draws (the readiness mask), weighted by how much of the game's own shadow reaches the pixel; every other
caster is ours. Cached terrain, which the game never shades, takes every caster again. `.dlclouds shadowsplit on` tints
the game's ground red where these shadows land and blue where the game's map holds the caster.

Measured brightness of shadowed against lit grass, from pixel clusters:

| Screenshot | Ground and shadow | Shadow as a share of lit |
|---|---|---|
| 22:02:41 (dev.49) | Ours on vanilla grass | 0.44-0.54 |
| 22:02:41 (dev.49) | Ours on cached grass near the seam | about 0.70 |
| 22:13:23 (dev.50) | The game's own tree shadows | 0.52 |
| 22:13:27 (dev.50) | Ours on the same vanilla grass | 0.41 |

The cloud hypothesis behind dev.50 was right in mechanism (cached ground weakens its shadow by the cloud at each spot, the
pass used the cloud over the player) but did not explain the gap, which remained on a clear day. The cause was strength:
the pass took the full 60% dial while the game's own shadows take at most half the light, times its shadow intensity
(G369). Dev.51 uses the game's darkness on its ground, scaled by the dial relative to its default; with the game's shadows
off the dial applies as on cached terrain. The cached-side 0.70 came from forest ground full of partial shadows and haze
and is not a clean comparison.

### 4. Verification tools

`scripts/vanilla-shadow-check.py` compiles the pass in a hidden OpenGL context through the rain harness's loader and runs
14 fixtures on both game installs: a hill in and out of the game's map, a hill in a chunk the game draws or not, a low
sun, ground past the game's reach, caves, trees on both sides of the split, and half and solid cloud. The rain harness's
volume checks, which compile the cached terrain's shading, passed after every change to `lodsurfacefinish.fsh`.

---

## Delivered

- Nine source checkpoints, dev.43-dev.51, each built on 1.22.7 with zero warnings or errors, checked on 1.22.0 and 1.22.7
  with zero failures (28,020 assertions at dev.51), zip-verified against the build and copy-installed to both profiles.
  Dev.51 SHA-256 `E86AC5AF7D5658AB3223618BCBDC462AEC6B8F67E8AE063D281FD760975C101E`.
- Client config gains `WetGround`, `SnowGround` and `HailGround` (dev.43). Protocol, blob and schema are unchanged.
- Session commands `.dlclouds vanillashadows on|off` and `.dlclouds shadowsplit on|off`, both on the side panel.
- Terrain sampler units 23 (`vhWeatherCells`) and 24 (`vanillaOitRevealageBefore`).
- `scripts/vanilla-shadow-check.py`.

## Decisions

- Wet ground on cached terrain only, faded across the seam band (decision 94).
- The water junction veto reads only the revealage the game's chunks added (decision 95).
- Terrain shadows on the game's ground are **not resolved** (owner: "there's still a lot of work to do on shadows, we
  haven't resolved anything, but we've made progress"). The current direction, not a settled decision: keep the game's
  shadows, split terrain shadows by caster, and give the game's ground the game's darkness. Tried and dropped: a radius
  hand-off, a distance crossfade, reading the game's shadow map to compose with it, screen-space face shade. Weighed and
  not chosen for now: replacing the game's shadows with height maps. The next larger step, if the split stays
  inconsistent, is drawing cached terrain into the game's far shadow map.

## Traps

- Revealage before the game's chunks already holds clouds and weather (G366).
- The game's shadow map holds only what the game draws, inside its box; hand off by caster, never by distance (G367).
- Screen-space normals fail on thin block faces in a full-screen pass (G368).
- The game's own shadows take at most half the light (G369).
- `dev/DocCheck.ps1`'s personal-path check reads every file under the tree, git-ignored notes included (G370).

## Flagged and unverified

- **Shadows overall:** unresolved by the owner's own judgement at session close. Every row of the table in section 3 is
  progress, not acceptance.

- **Owner review:** dev.51's shadow darkness beside the game's own, and across the cached-vanilla edge; the split's box
  alignment in `.dlclouds shadowsplit on` (blue should sit on the game's shadows); wet ground's strengths and its place on
  Developer > Haze; snow and hail ground.
- **Evidence still needed:** the cost of the full-screen pass and of the wet ground; whether rain particles draw between
  OIT 0.365 and 0.38 (would leave part of G366); the dev.46 dark block's cause; NVIDIA; how dark a full shadow on cached
  terrain looks beside the game's at the seam now that the game's ground uses 50%.
