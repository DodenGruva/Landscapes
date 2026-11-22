# Session 133 — Seam band ground textures match vanilla, and lakebeds take the game's underwater light

**Date:** `2026-11-21` to `2026-11-22`
**Branch/commit:** `main`, dev.62 `f00a621`, dev.63 `a3b0058`, dev.64 `5bb3344`, dev.65 `ca43f39`, dev.66 `93eaacf`
**Mod version:** `0.5.3-dev.66`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and investigation

The owner reported that the cached ground's textures in the seam band did not match the vanilla blocks beside them
(his screenshot 2026-11-21 17:22:58): grainier, higher-contrast, and different block to block. The investigation was
asked for while another agent finished Session 132, so it was done read-only first; on "Skip and build" it was built as
dev.62. Once the band matched on dry land the owner named the last visible transition, ground under water, which took
three more builds and one wrong theory to close.

Evidence used: the decompiled 1.22.7 engine (`TextureAtlasManager`, `CubeTesselator`, `TopsoilTesselator`,
`JsonTesselator`, `GameMath`, `TCTCache`, `ChunkIlluminator`, `ChunkRenderer`), the game's shaders (`chunkopaque`,
`chunkliquid`, `fogandlight`, `underwatereffects`), the owner's screenshots, and one `.dlwater capture` taken at the lake
(`water-captures/20261122-064736-608-d9713de4`, view distance 32), measured offline.

## Work narrative

### 1. Band ground textures (dev.62)

Four differences from the game, each traced in the engine:

- **Sharpness.** The block atlas filters `NEAREST_MIPMAP_LINEAR` with three mip levels, no bias and no anisotropy. The
  band sampled ground two levels sharper than the game (`.dltexture detail`, set for leaf sheets), which drew the grainy,
  high-contrast look. Ground now has its own `GroundTextureDetail`, default 0, which reproduces the game's level choice by
  the GL rule; plant and leaf sheets keep `BlockTextureDetail` (Dense Leaves is unchanged). `.dltexture ground <n>` sharpens
  ground for a session.
- **Alternates, turns and mirrors.** The game picks a block's picture by position: cubes `Mod(MurmurHash3(x,y,z), n)`,
  top soil `oaatHashU % n`, JSON shapes `MurmurHash3Mod(x, XYZ ? y : 0, z, max(textures, shapes))`, where sand and gravel are
  the cube turned 0/90/180/270 about Y. A grass overlay on a top-soil top is mirrored, not rotated, by
  `MurmurHash3Mod(x,y,z,4)`. The shader now carries these hashes, and the block table grew two variation rows per slot and
  a two-row alternates pool (`LodBlockTextureRegistry`, 12 rows a slot). Leaves take no alternates, to protect Dense Leaves.
- **Orientation.** A plain cube top is laid `(1-fx, 1-fz)`, a JSON cube top `(fx, fz)` before its turn, walls read from
  outside. The band had plain cube tops upside down.
- **Placement.** The tile coordinate came from the summed world position, which rounds at large coordinates (1/32 block
  near spawn, 1/16 past 524,288) and skipped texel rows. It now comes from the section origin plus the section-local
  position, with the face plane snapped and stepped inward.

The 6-block stand-in noise fades where real texture shows. The shader hashes are transcribed into
`BandTextureVariationChecks` and held to `GameMath` at 20,000 positions, negative and far ones included. Owner, with
`.dlband speckle 0`: **"OUTSTANDING! I literally cannot tell where vanilla ends and LOD begins."**

### 2. Speckle off, and lakebeds keep their texture (dev.63)

Speckle defaults to 0 (owner). Under water the band drew flat colour: since `86b4fdf` (2026-09-04) a submerged face gave
up its texture slot, because a textured quad spends its colour word on the slot and the depth darkening was baked into
that colour. A slot is 12 bits of the 24, so the darkening now rides in bits 12-19
(`LodPackedQuadFormat.DepthShadeShift`, 255 - 255 x the depth factor) and the vertex stage passes it to the fragment, which
multiplies it into the table colour. Quads in open air carry 0 and are unchanged; the retired expanded stream keeps the
colour form. Owner: **"Looks much better."**

### 3. Underwater brightness: a wrong theory, then the engine's rule (dev.64)

The owner's next shots showed the band's lakebed still apart from the game's. Two readings went wrong before the capture
settled it, and both are recorded so they are not repeated:

- The first shots were at view distance 32, not 256 as the client settings later read, so the first comparison had the
  two sides swapped and blamed missing murk.
- The capture showed the game's water reaching about 35 pixels past the game's own bed, over ours. A scan keyed on where
  vanilla water starts therefore compared our bed with our bed. Classifying each pixel by whether our ground pass changed
  it (`02c` against `04`) and by which revealage each water layer took (`05a`, `05b`) separated the four cases (G382).

At matched depth the game's bed before water was our bed scaled down, red, green, blue and texture contrast alike: 0.78,
0.80 and 0.835 of ours at 3, 4 and 5 blocks; with our clarity term taken out, a constant 0.72-0.74. A constant suggested a
full shadow, and the shadow-height loop does count water surfaces as ground, but the owner's `.dlclouds shadowsplit on`
shot showed no hill shadow on the game's lakebed, so that theory was dropped.

The cause is in the engine (G380):

- `TCTCache.CalcBlockFaceLight`, with smooth lighting on, treats a face whose neighbour in front is a liquid with light
  absorption as occluded: every corner takes `occ` = 0.67 of its light, at any depth.
- `ChunkIlluminator` stores a block's sunlight before taking off its own absorption, so the water block resting on a bed
  under d blocks holds sky - (d - 1). The table took sky - d.

`LodTerrainRenderer.SubmergedLight` now builds the depth table from both, in the engine's bytes (the level rounded into
the vertex byte, the occlusion truncated), follows the client's `smoothShadows` setting, and rebuilds when it changes.
Predicted from the capture: about 12% darker than the game at the owner's saved clarity 40, about 3% at clarity 0, the
remainder being our water surface standing a little higher than the game's (more water on the view path, more murk).

### 4. Clarity 0 by default (dev.65)

With clarity at 0 the owner's lake shot (2026-11-22 01:33:33) shows the seam only as a very faint chunk outline. Owner:
**"Outstanding! … 0 should be the default now. Fantastic job."** Clarity had stood in for light the table got wrong;
new installs start at 0.

### 5. Saved clarity reset once (dev.66)

The owner chose to reset existing players' saved clarity ("Yes, reset it"). The mod already had the pattern:
`ResetOutdatedFogDials` puts fog densities back once when their meaning moved. `ResetOutdatedWaterClarity` does the same:
a settings file without the new `WaterLightModel` marker (every file before dev.66) gets clarity 0 once, any value, because
every saved value was tuned against a bed lit a third too bright. It logs the old value when it was not already 0. Fresh
installs only record the marker; an unreadable file is never overwritten. Band speckle needs no reset: it is never saved,
so the new default reaches everyone.

---

## Delivered

- Five local checkpoints, each verified with 0 failures on 1.22.0 and 1.22.7, packaged, and copy-installed to both Mods
  folders:
  - `0.5.3-dev.62` (`f00a621`): SHA-256 `0C68375CE601FB467C9BF9B8E252CAAB0B862CE2BCB267FFBD44381E4ADF30C0`; 28,376
    assertions on 1.22.7. Owner-played: band ground matches vanilla on land.
  - `0.5.3-dev.63` (`a3b0058`): SHA-256 `959D9716DBD2516F76CC3EB2CBA33396EF34D42BE2188F136DD653A5FA9A0C5E`. Owner-played:
    lakebeds textured, "Looks much better."
  - `0.5.3-dev.64` (`5bb3344`): SHA-256 `504942595CE233000475A49EEDD2AE1C9DE469010E72EB6A3F537E3D1DA58300`; 28,396 assertions.
    Owner-played with `.dlwater clarity 0`: the lake matches.
  - `0.5.3-dev.65` (`ca43f39`): SHA-256 `5E2C22694CEBC45C202ED4AF39F95B0545A85AE328CE94453DC538A7B902BBAB`; 28,396 assertions.
    Default change only; unplayed as a build.
  - `0.5.3-dev.66` (`93eaacf`): SHA-256 `13FF62E1F10EDDE04035DD048940A2B25841320F2B57324E467FDDE09CE4F7E9`; 28,397 assertions.
    One-time clarity reset; unplayed.
- New check file `BandTextureVariationChecks`; new checks `SubmergedFacesKeepTheirTexture` and `SubmergedLightIsTheGames`
  in `PackedQuadChecks`.
- New commands: `.dltexture ground <0-8>`. Changed defaults: band speckle 0.1 -> 0, water clarity 40 -> 0; a saved clarity is reset to 0 once (new config key
  `WaterLightModel`).
- Block table texture grew from 10 to 14 rows (12 per slot plus the 2-row pool). Packed quad word 2 for a textured solid
  face: slot in bits 0-11, water darkening in 12-19, leaf shade in 20-23. GPU-only; protocol, blob and schema unchanged.

## Decisions

- **Decision 101:** Band ground samples at the game's own mip level and wears the game's per-position picture, turn and
  mirror, read from section-local coordinates; leaf and plant sheets keep their own sharper detail.
- **Decision 102:** A submerged textured face keeps its slot and carries the water's darkening beside it; speckle is off
  by default because the texture is now the variation it stood in for.
- **Decision 103:** The depth table copies the game's underwater light (liquid occlusion 0.67 under smooth lighting, the
  water block's level sky - (d - 1)); clarity defaults to 0 and a saved value is reset once (owner). Rejected: tuning clarity to fit, and shadow-height changes
  (the owner's shadow split shot disproved them for this symptom).

## Traps

- **G379:** a textured quad's colour word holds the slot, so anything baked into its colour is lost; carry it in spare
  bits beside the slot.
- **G380:** the game dims faces looking into water by 0.67 and lights a bed from the water block above it, one level less
  than the depth.
- **G381:** band textures must sample at the game's mip level with its per-position choices and section-local placement,
  or each block reads as a seam.
- **G382:** at the vanilla edge the game's water overhangs our ground; classify capture pixels by which pass drew them,
  not by where vanilla water starts.

## Flagged and unverified

- **Judgement calls awaiting human review:**
  - Our water layer lets through slightly less of the bed than the game's (revealage 0.69 against 0.74 at the capture),
    and the faint surface grain still scales by the water colour rather than the light (G330 fixed shore foam only;
    the owner accepted grain 1.6). Neither was raised by the owner after dev.64.
- **Claims lacking full evidence:**
  - dev.65 and dev.66 were not played; they change only the default and the one-time reset from the played dev.64.
  - The ~3% residual under water is attributed to our water surface standing higher than the game's; not measured.
  - Water surfaces count as ground tops in the terrain-shadow height loop (`LodMesher`, no liquid skip). Not the cause
    here and not shown to be visible anywhere; left unchanged.
  - `dev/DocCheck.ps1` reports two personal Windows paths in git-ignored files under `notes/rain-weather-dev23` and
    `notes/rain-weather-dev25` (2026-11-18 to 11-20, not this session's); the check scans the folder on disk, not tracked
    files. Nothing tracked is affected.
  - The turn directions of sand and gravel and the grass mirror follow the engine's code; the owner's verdict covers
    them as a whole, not each case. NVIDIA is untested for all four builds.
