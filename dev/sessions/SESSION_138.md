# Session 138 — Lightning bolts leave the cloud from its brightest part

**Date:** `2026-11-23`
**Branch/commit:** `main`, dev.96 `d0c7dd8` to dev.98 `0f7f671` (Wave 2 plan `8861f90`)
**Mod version:** `0.5.3-dev.98`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and investigation

The owner judged Session 136's distant lightning at night with `.dlclouds lightningtest 2` and found three ways the bolt
and its cloud disagreed, one after another: the cloud went black while its bolt still showed (replay 18:12), the cloud's
brightest spot sat beside the bolt (screenshot 18:42), and the bolt's top end sat above the bright band, or beside the lit
patch from a low angle (screenshots 18:53 and 18:58).

Evidence: his replay in `Videos\Radeon ReLive\Vintage Story`, read frame by frame in the browser pane through the local
range server (G398), and his screenshots in `Pictures\Vintagestory`, measured pixel by pixel (System.Drawing; Python has no
imaging library here). The game's `cloudmap.fsh` and its `LightningFlash` (decompiled VSEssentials 1.22.7 with `ilspycmd`)
were read for where a cloud's underside sits and where the game's bolt meets the cloud.

Out of scope: rain between the camera and a bolt, the game's fallback per-tile cloud pass, NVIDIA.

## Work narrative

### 1. The cloud went dark under a living bolt (dev.96)

Measured on the 18:12 replay: in the last strike the sky over the cloud rose from 1.0 to 11.3 (mean grey, top third of the
frame) at 12.40 s and was back to 1.3 by 12.52 s, while bolt pixels stayed on screen until 12.62 s. A stroke's last pulse
lights the cloud for 0.06-0.16 s (`PulseSeconds`); its bolt shows for 0.38 s (`BoltSeconds`), and the bolt's light never
reached the cloud. The game's own bolts already lit their cloud for their whole life (`GameBoltLight`), so only ours were
affected. `StormLightning.CloudLight`: the last pulse of a bolting stroke takes `Strength * sqrt(BoltLight)` when that is
brighter than the pulse, so the cloud follows the bolt's return strokes and goes dark with it, never brighter than a pulse
at its peak. The square root keeps the cloud visible as long as the bolt is (owner: **"Excellent. Much better."**).

### 2. The brightest cloud sat beside the bolt (dev.97)

In the 18:42 shot the cloud base's broad glow centred about 60 pixels left of the bolt's top, while the glow's centre is
uploaded at exactly the bolt's x and z. The glow spreads about 300 blocks; a flash lights every cloud sample by distance
alone, so the visible peak is wherever the lit cloud is thickest (G405). The owner asked for "a very bright immediate
circle of light on the underside of the cloud that radiates out from the origin of the bolt", then "more of a sphere too,
in order to spread voluminously through the cloud". A disc on the underside was drafted and replaced before building. The
flash a bolt hangs from now carries `Core = 1` (`StormLightning.Flash`), uploaded as `vhFlashCore[8]`; the cloud pass adds
a ball half the flash's radius, centred over the bolt's top, `q^2` falloff, at 1.5 times the flash's light and added after
the glow's 2.0 cap, so it stands out even at the instant the bolt drops, when the glow is already capped.

### 3. The bolt showed through its cloud (dev.98)

In the 18:53 shot the band and the bolt now lined up across (peak x 630-640, bolt top x 643) but the bolt's top (y 577-579)
sat about 10 pixels above the brightest band (y 588). The game draws each cloud tile's underside
`(-12.5 - 0.05 * height - 25 * undulate)` blocks from the cloud level (`cloudmap.fsh`, `lo`), 12-60 blocks below it, while
our bolt started at the cloud level, and nothing of the cloud ever hid our additive bolt (G404). The 18:58 shot, from low
down, showed the same cause sideways: the white patch about 80 pixels right of a bolt that stood in front of the cloud's
near face.

The bolt shader (`lodlightningbolt.fsh`) now steps from the camera to each bolt pixel through the game's cloud map, every
16 blocks or so, at most 160 steps, adding each tile's cover times the path inside its slab, in tiles: the cloud pass's own
`measureCloud`. The pixel is dimmed by `exp(-depth)`, as the cloud pass composites that cloud, so the bolt fades into the
cloud at its real underside and nearer cloud stands in front of it. The map is the one our cloud pass drew this frame
(`RememberBoltCloudFrame`, at most 250 ms old, origin corrected to the bolt's camera), bound on unit 1, which the state
guard does not keep, so the draw restores it. A first version that only hid the bolt above its own tile's underside was
replaced before building once the 18:58 shot showed cloud in front mattered too. The ball moved from the cloud level to each
tile's own underside (`flashLight(point, base)`).

The game's bolts get the ball too (owner). `LightningFlash.genPoints` walks up from the strike point to 2 blocks above the
cloud level with a random sideways step and reverses the list, so `points[0]` is the top, relative to `origin`;
`StormLightning.GameBoltTop` lights the cloud flash there instead of over the strike. The game's own bolt line is the game's
drawing, so cloud does not hide it.

Owner's reply on dev.98: **"Stellar. Fantastic work."** No screenshot of dev.98 yet.

### 4. Verification

- `scripts/lightning-bolt-cloud-check.py` (new) compiles the real `lodlightningbolt.fsh` in OpenGL and checks its hiding
  against exact optical depths on a synthetic cloud map (underside 175, top 300, camera at 100): under the cloud 1.000; 25
  blocks inside 0.558 (exact 0.58 depth, 0.56); 85 inside 0.155; behind a cloud wall 0.404 (exact 0.366, the gap is the
  16-block step); the clear side 1.000; without a map 1.000. Passed on 1.22.0 and 1.22.7.
- `rain-curtain-check.py --volume` compiles all three cloud-pass programs with the ball; `lightning-glow-check.py` still
  passes; both on both games.
- 28,734 assertions, 0 failures on 1.22.0 and 1.22.7 for dev.98.
- `dev/DocCheck.ps1` at close: 14,644 checks, 2 failures, both personal paths in the owner's private, git-ignored
  `notes/rain-weather-dev23` and `notes/rain-weather-dev25` test output (2026-11-18). DocCheck scans the disk, so it finds
  them; they are not published and were left as they are.

---

## Delivered

- **dev.96** (`d0c7dd8`): `StormLightning.CloudLight`; the cloud the bolt hangs from stays lit for the bolt's life.
- **Wave 2 plan** (`8861f90`): `dev/plans/PLAN_OPAQUE_TERRAIN_OPTIMIZATION.md`, written in Session 137 and left uncommitted
  there, committed at the owner's standing rule.
- **dev.97** (`e33d8aa`): `Flash.Core`, `vhFlashCore[8]` and the bright ball in `lodprecipitationbody.fsh`.
- **dev.98** (`0f7f671`): the bolt hidden by cloud optical depth (`cloudDepthTo`), the ball on each tile's underside, the
  game's bolts lit at their own top with the ball (`GameBoltTop`), `scripts/lightning-bolt-cloud-check.py`.
- `StormLightningChecks` gains the cloud-follows-bolt, core and cloud-hiding checks. Every build copy-installed in both
  profiles. No saved-setting, protocol, blob or schema changes.

## Decisions

- The cloud a bolt hangs from and the bolt agree: lit while the bolt shows, brightest where it enters the cloud, and the
  bolt hidden by cloud as the cloud pass draws it (decision 115). Rejected: lengthening every pulse (in-cloud flicker
  without a bolt was already right); a disc on the underside (owner preferred a ball spreading through the cloud); hiding
  the bolt only above its own tile's underside (cloud in front still showed it); starting the bolt at a CPU estimate of the
  underside (the undulation exists only on the graphics card).
- The game's bolts get the ball at the top of their own line (owner).

## Traps

- G404: a bolt drawn additively after the transparent pass, from the cloud level, shows through its own cloud.
- G405: a wide glow centred on a source peaks where the lit cloud is thickest, not at the source.
- G406: a light tied to a flicker ends before the thing that casts it.
- Also: the cloud map's cover goes above 1 (`opaque * 2`, plus undulation), so a check that expects a bolt "gone" 85 blocks
  into a cover-1 cloud fails; compare with the exact `exp(-cover * path / 50)` instead.

## Flagged and unverified

- **Not seen yet:** dev.98's hiding and underside ball in game (no screenshot after its build); the game's bolts with the
  ball; a bolt behind nearer cloud from a low angle. The 18:53 and 18:58 shots show a white-hot core and were most likely
  dev.97, which the owner did not say.
- **Not built:** rain between the camera and a bolt does not dim it; the game's own bolt line is not hidden by cloud; the
  game's fallback per-tile cloud pass has no ball; where the underside undulates above the cloud level (a rare cloud mode),
  our bolt stops short of it.
- **Unmeasured:** the bolt shader's march (up to 160 cloud-map reads per bolt pixel) while a bolt is lit; NVIDIA.
