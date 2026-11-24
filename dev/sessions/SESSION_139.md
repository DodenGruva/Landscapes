# Session 139 — The seam fog behind clouds and in their shade

**Date:** `2026-11-23`
**Branch/commit:** `main`, dev.99 `938ffae` to dev.100 `f8abc6e`
**Mod version:** `0.5.3-dev.100`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and investigation

Testing Session 138's bolts from above the clouds, the owner found that clouds hid our bolts, but not the seam fog: his
19:30-19:32 shots show the fog's winding band drawn over the cloud tops, a dark line through a lit cloud at night and a
bright ribbon over the clouds by day. Then, under an overcast and raining sky (19:50 shot), the land was shaded while the
fog band stayed bright white: "supernaturally bright even when there are overcast clouds and shadows on it". He asked for
the fog to be "naturally lit and shaded like normal terrain".

Evidence: his screenshots in `Pictures\Vintagestory`; the fog's passes (`LodTerrainRenderer.SilhouetteFog`,
`lodsilhouettefogvolume.fsh`) and cached terrain's lighting (`lodsurfacefinish.fsh`, `ApplyFrameUniforms`). Out of scope:
the fog's colour model and its 30% share of the player's own weather (decision 59), both unchanged.

## Work narrative

### 1. Clouds hide the fog (dev.99)

The seam fog is laid over the finished scene at `AfterOIT` order 1.0, after the ordered cloud pass, and clouds write no
depth, so nothing told the fog a cloud stood in front of it: the gap Session 138 closed for bolts (G404). From the ground
it never shows, because no cloud lies between a camera under the clouds and ground-level fog.

The fog march records only how far each ray ran, not where its fog begins, but the fog lives in a known height box near the
ground, under the clouds. `vhCloudDepthBefore` steps the game's cloud map (`CloudMapThisFrame`, the map our cloud pass drew
this frame, shared with the bolts and renamed from `BoltCloudMap`) from the camera to where the ray enters the fog's box
(`marchStart`), and the march's result is multiplied by `exp(-depth)`. Depth is the cloud pass's own measure: cover times
the path through each tile's slab, in tiles. The ray is first clipped to every slab's possible heights (underside at least
62.5 below the cloud level, top at most 537.5 above), so a camera under the clouds does no work.

The first build of the test measured 0.287 for a 75-block layer whose exact answer is 0.223: a 16-block step counts whole
samples, so the depth jumped as slab edges crossed them, which would show as steps while flying up or down. Both marches,
the fog's and the bolt's, now take each step's exact share inside the slab in height. Owner: **"Excellent."**

### 2. The fog takes the ground's shade (dev.100)

The fog lit itself: its colour is the game's horizon fog colour (with 30% of the player's local weather, decision 59), and
it shades itself toward the sun through its own density, but it never asked whether a cloud or a mountain stood in the
sun's way. Cached terrain does both, so the two disagreed under any shadow (G408).

Proposed to the owner before building and approved: the march keeps a contribution-weighted average depth along each ray
(`fogDepthSum`, `fogWeightSum`), and once per pixel `vhFogTerrainShade` takes at that point the shade cached terrain gets:
Far Clouds' projected cloud shadow at the cloud shadow depth, less the local weather already in the game's light near the
seam (the same `vhSteady` ramp), and the horizon mountain shadow map, the darker winning, as terrain's `shade`. Same inputs
as terrain, bound on units 5-7, which the fog pass now saves and restores. The fog's own sun shading, shape and colour are
unchanged. A new Developer > Seam fog dial, **Terrain shade** (0-100%, default 100%, config `SilhouetteFogTerrainShade`),
scales it; 0 skips the work. The fog's standing rule that every texture read names its level (G387) caught a plain
`texture()` on the horizon map; it is `textureLod(..., 0.0)`.

Owner: no performance hit, **292 FPS with Terrain shade on and off** at his normal fog test scene; **"It looks great. The
fog feels like its a natural part of the world now and feels like it has more depth now."**

### 3. Verification

- `scripts/seam-fog-cloud-check.py` (new) compiles and links the whole seam fog march in OpenGL, then runs its own
  `vhCloudDepthBefore` and `vhFogTerrainShade` from a test entry point against synthetic maps. Cloud in front: straight
  down through 75 blocks of cover 1, 0.223 (exact 0.223); slanted, 0.120 (exact 0.120); the fog's box before the cloud,
  a camera under the clouds, or no map, 1.000. Shade: under solid cloud 0.450 (terrain 0.450 at depth 0.55); half the
  dial 0.725; behind a ridge 0.400; both 0.450; dial off or clear sky 1.000. Passed on 1.22.0 and 1.22.7.
- `scripts/lightning-bolt-cloud-check.py` still passes with the exact in-slab share (85 blocks in, 0.163).
- `SilhouetteChecks.FogTakesTerrainShade`: the dial's default, range, broken-value fallback, its row and wiring.
- 28,735 assertions for dev.99 and 28,720-28,740 for dev.100 (the count varies run to run), 0 failures on 1.22.0 and 1.22.7.
- `scripts/fog-mockup` reads only named constants from the fog shader, none of which changed, so its pictures cannot.
- Owner, before this session's work: from above the clouds, cloud hides our bolts (dev.98): "They do. Perfect."
- `dev/DocCheck.ps1` at close: 14,650 checks, 2 failures, the same two personal paths in the owner's private, git-ignored
  `notes/` test output recorded in Session 138.

---

## Delivered

- **dev.99** (`938ffae`): `vhCloudDepthBefore` in `lodsilhouettefogvolume.fsh`; cloud map on unit 4; `CloudMapThisFrame`;
  exact in-slab share in both cloud marches; `scripts/seam-fog-cloud-check.py`.
- **dev.100** (`f8abc6e`): `vhFogTerrainShade` and the depth-weighted point; `ApplyFogTerrainShade` binding terrain's cloud
  shadow projection, bounds and horizon map on units 5-7; the Terrain shade dial (`LodSilhouetteSettings.FogTerrainShade`,
  `LodSilhouetteFogVolume.DefaultTerrainShade`).
- Both builds copy-installed in both profiles. Client config gains `SilhouetteFogTerrainShade` (default 1). Protocol, blob
  and schema unchanged.

## Decisions

- Cloud between the camera and the seam fog hides it, measured as the cloud pass measures it, up to the fog's box; and the
  fog takes the ground's shade at its average depth (decision 116). Rejected: drawing the fog before the clouds composite
  (cloud behind the fog bank, against the sky, would then cover it); writing the fog's front distance into its memory
  (changes the memory's format for a small gain); per-step shading (two reads at every step for a light that changes over
  50-block tiles); taking the player's local weather in full (decision 59 stays).
- Terrain shade defaults to 100% (owner).

## Traps

- G407: a pass laid over the scene after the clouds shows through them, whatever it is.
- G408: a medium lit from its own inputs glows beside ground lit from the scene's.
- G409: a stepped march that counts whole samples steps as a slab's edge crosses them.
- Also: `\b` in a Python heredoc string became a backspace character inside a regular expression in the new check script,
  so its entry-point swap silently failed; write `chr(92)` or a raw string in a file, not an escaped heredoc.

## Flagged and unverified

- **Not built:** cloud inside the fog's box (where high mountains raise it into the cloud layer) does not hide the fog; the
  fog's shade is one value per pixel at its average depth, so a cloud-shadow edge through a deep bank lands at that depth;
  the fog has no shade when Far Clouds' shadows or the horizon shadow map are off, as terrain has none then.
- **Unmeasured:** the fog's cost above the clouds with the cloud march running; NVIDIA.
