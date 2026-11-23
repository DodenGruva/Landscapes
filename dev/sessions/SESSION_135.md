# Session 135 — The seam fog stops shimmering, and costs a third less

**Date:** `2026-11-22` to `2026-11-23`
**Branch/commit:** `main`, dev.70 `5426e44` to dev.81 `b68f846` (bench route `a13cefd`)
**Mod version:** `0.5.3-dev.81`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and investigation

The owner asked for the seam fog's shimmer and shake to be investigated from his latest video, without changes, with the
look first and the fog's cost second. Evidence: his replays in `Videos\Radeon ReLive\Vintage Story` (frames pulled with
VLC's scene filter and compared offline), his client logs, and `.dlframe 10 gpu` captures in
`%APPDATA%\VintagestoryData\Doden's Landscapes\frame-captures`, all taken at one spot on his world so builds compare. His
card is an AMD RX 9070 XT at 1920x1080. One sandbox run (cavetales2 profile, 2560x1440, his mods) was made at his request
while he was away. Later in the session he set a standing goal: "I want things hyper-optimized, when possible ... Small
gains here may result in large performance gains for lower end systems."

At the close he asked to light every face as the game does; that is planned, not built
([PLAN_DISTANT_LIGHT_EVERY_FACE](../plans/PLAN_DISTANT_LIGHT_EVERY_FACE.md)).

## Work narrative

### 1. The shimmer is the distant anti-aliasing nudge (no build)

With the camera fully still the flicker stayed, only on the edges of cached trees and ridges against the fog; fog
interiors and cached terrain away from the fog were steady. Source-traced: distant anti-aliasing nudges cached terrain by a
sub-pixel Halton offset every frame and averages only the colour. The fog runs after it, reads this frame's nudged depth,
and lays its strip on each ray's own hit surface, so a one-pixel depth flip flips a pixel between fog and canopy. The owner
confirmed with `.dltaa nudge 0`: the still-camera shimmer was gone (G385).

While moving with the nudge at 0, hard-edged paler patches crawled inside the fog on the half-resolution grid.

### 2. A full-resolution diagnostic (dev.70)

`.dlfog fullres` / `.dlfog halfres`, session-only. Owner: with the nudge at 0 both look close to the same moving; far away
full resolution looks better. So the nudge was the main cause and half resolution costs distant detail.

Every chat command in that session froze the game 0.1-0.55 s, growing through the session, timing-matched to the long
`.dlfog` replies. From dev.71 the chat gets one short line and the full report goes to the log; his next session's worst
frames per minute were 77-169 ms against 300-970 ms (G390).

### 3. The fog remembers (dev.71, decision 106)

The march turns one-surface blocks through their four texels (0, 3, 1, 2); edge blocks keep the far/near choice. The
ray's length and which texel it was ride in an RG32F target. The upsample became a resolve into two ping-pong
full-resolution RGBA16F histories, reprojected as distant anti-aliasing does, clamped to the 3x3 neighbourhood of marched
rays, with no depth rejection (that would refuse exactly the nudged edges). Shares are 0.75 where the pixel's own ray was
marched and 0.9 where it was filled in, halved by 24 pixels of motion. A new composite program lays the result over the
scene. `.dlfog memory on|off`. Owner: **"Looks substantially better with memory on! Excellent."** About 1-3 FPS.

### 4. Striations on uphill slopes (dev.72 wrong, dev.73 right)

His replay showed horizontal bands about 5-6 pixels apart in the fog wall where the seam climbs a steep Farseer face, fixed
to the land. The first theory, the strip's 16-block anchor reach showing the ownership staircase, was tested with a live
`.dlfog anchor` dial in dev.72. Owner: it did not fix the stripes, and higher values painted tree canopies in the band
white. He does not want the fog wall raised, and accepts trees standing out of it.

Reproduced in the mock-up with ground climbing 100 blocks along the seam: the strip step cap (G252) limited each step by
the ray's own descent. Uphill, the ground rises to meet a nearly level ray far faster, so steps jumped the 3-block strip,
drawing ripples, arcs and see-through patches. dev.73 sizes the cap by the closing rate measured over the previous step,
at no extra lookup (G386). Mock-up: matches one-block steps, +11% samples on the slope, unchanged on flat ground. Mirrored
in `scripts/fog-mockup/ShippedFog.cs`; dev.72's switch was reverted. Owner: **"Fog looks much better. Acceptable."**

### 5. The fog's cost, pass by pass (dev.74-dev.81)

dev.74 added `.dlframe` sub-spans `vh:fog march`, `vh:fog mask` (from dev.75), `vh:fog resolve` and `vh:fog composite`.
All figures are the owner's captures at his spot, milliseconds of graphics-card time, sparse on unless noted:

| Build | Change | Fog | March (on / off) | Mask | Resolve | FPS (fog on / off) |
|---|---|---|---|---|---|---|
| dev.73 | start (one 1080p view) | 0.185 | - | - | - | 303 / 319 |
| dev.74 | per-pixel sparse, lazy thread noise, sun-probe reuse, resolve early-out | 0.395 | 0.154 / 0.153 | - | 0.228 | 297 / 340 |
| dev.75 | each checkerboard half packed into its own half-width target; tile mask | 0.288 | 0.128 / 0.227 | 0.021 | 0.126 | 318 / 345 |
| dev.76 | one target, whole 8x8-block tiles discarded; result cleared, fog-free pixels discarded | 0.309 | 0.151 / 0.183 | 0.027 | 0.118 | 313 / 344 |
| dev.77 | sparse tiles drawn as squares; `.dlfog probe empty/tiny` | 0.294 | 0.141 / 0.167 | 0.030 | 0.111 | 310 / 353 |
| dev.78 | resolve drawn only over foggy tiles; every fog read names its level; `.dlfog probe march` | 0.249 | 0.142 / 0.168 | 0.026 | 0.068 | 323 / 354 |
| dev.79 | `.dlfog steps <n>` test | 0.247 | 0.133 | 0.024 | 0.077 | 314 / - |
| dev.80 | next step's field read early | 0.256 | 0.140 | 0.025 | 0.078 | 329 / 362 |

The dev.74 trims that hold: thread noise looked up only where partly dense fog can be eroded (identical), and a look
toward the sun reused within 3 blocks (mock-up: at most 3/255 on 5 of 4.4 million pixels, about 20% fewer looks).

What the probes showed (G387, G388):

- **Thrown-away pixels cost about as much as finished ones on his card.** dev.74's per-pixel checkerboard saved nothing.
  dev.76's whole-tile discard saved 17%. With dev.77's `probe empty` the resolve threw every pixel away at once and cost
  0.130 ms, more than its real work (0.111). With `probe tiny`, drawing one pixel, it cost 0.003. The resolve's one
  implicit-derivative read, `texture(fogHistory)`, likely kept discarded pixels running as helpers (inferred). dev.78 draws
  one square per mask tile and collapses the fog-free ones in the vertex shader; the resolve fell 39%.
- **Packing the halves made each ray dearer.** dev.75's packed full march cost 0.227 against 0.183 unpacked (dev.76), so
  each wave's reads spread over twice the screen.
- **The march is bound by its slowest rays.** `probe march` (one pixel) cost 0.004: no fixed cost. Yet marching half the
  rays saved about 15%, while the step budget at 192/128/64/32 gave 0.133/0.124/0.099/0.068. Owner: 128 looked the same,
  64 the same except very far seam fog vanishing at intermittent spots. On his card all foggy rays run at once, so the pass
  lasts as long as the longest chain of steps. A weaker card queues them, and sparse should save more there (inferred,
  unmeasured).
- **Reading ahead did not help.** A step's length is final before its middle sample, so dev.80 read the next step's field
  then; the mock-up stayed byte-identical (standard, `--ramp=100` and `--cliff`). The march measured 0.140 against 0.142.
  Reverted in dev.81 rather than kept as a rule a later change could break.

The resolve's result is cleared with `GL.ClearBuffer` (G391). A sparse tile not marched this frame keeps the memory, which
moved with the camera; the resolve blends only fresh rays where any are near.

### 6. Sandbox run (dev.75)

At the owner's request while he was away, `bench/routes/fog-passes.txt` timed the passes at a high and a valley view at
2560x1440: march sparse on/off 0.083/0.156 and 0.096/0.181, resolve about 0.126 in both. Valley screenshots with sparse on
and off differed no more than two shots of one setting; no tile artefacts. The game's clouds cleared mid-run, so the high
view's fog-off totals are confounded.

---

## Delivered

- Twelve local checkpoints, each verified with 0 failures on 1.22.0 and 1.22.7, packaged, and copy-installed to both Mods
  folders (counts are given where recorded):
  - `0.5.3-dev.70` (`5426e44`): SHA-256 `999EC4FA355A24E21887232BAE1FB53DF1D0EBBF338C7DB3CA46AD0C5757669D`. Owner-played.
  - `0.5.3-dev.71` (`c201736`): SHA-256 `98227D04E95FFD3B2D201778617AEF0BE4E823C6E8E0E62E0AB85F375E375E5D`. Owner-played.
  - `0.5.3-dev.72` (`bccfc26`): SHA-256 `41DF51198BA7815F8E6490467FE9FB013500D765B8BA42A67968AD15E92E6400`. Owner-played.
  - `0.5.3-dev.73` (`e352be8`): SHA-256 `CEE67216BD4408331D94B65FE2B61F6A6FC5E33CC456B77F90BF3C0C07AEE09A`. Owner-played.
  - `0.5.3-dev.74` (`2d2f307`): SHA-256 `FDFF70CAC5692539FDE8E5A2A37B596122A8D5C64AEAD7830A85D7788901C254`. Owner-played.
  - `0.5.3-dev.75` (`88eb560`): SHA-256 `7970CBB6ABB5F5C1DF793A0506FCB2339A63504C014206F8EA384B85F36C7BA4`. Owner-played,
    and the sandbox run.
  - `0.5.3-dev.76` (`8b63de0`): SHA-256 `7499BBCFE2EB742707FD70A221F71E05C62D8A62065942B22ACE745876FC1DD4`; 28,329 / 28,427
    assertions. Owner-played.
  - `0.5.3-dev.77` (`95691df`): SHA-256 `3FBAF0233FC1029892D02CC26C9624A9DA03EF14B19F1D1C60E2636551692D58`; 28,428 / 28,316.
    Owner-played.
  - `0.5.3-dev.78` (`e9dd3e6`): SHA-256 `96FF1ED4DD39F9648484DC631CA342CACF8C271781A5DEA4CF7BB59032313624`; 28,404 / 28,420.
    Owner-played.
  - `0.5.3-dev.79` (`95b4347`): SHA-256 `A9EB91F44AFAC4202BF08BDB1303E3563C1BDD4163B8A15596DECBEEC458C560`; 28,431 / 28,424.
    Owner-played.
  - `0.5.3-dev.80` (`11d3729`): SHA-256 `BFF9CF32897298B7B0EC06C2CD9C6C8035BF27D2539D7782786C442BAEA26150`; 28,417 / 28,409.
    Owner-played.
  - `0.5.3-dev.81` (`b68f846`): SHA-256 `3D41AB289450647A7450A0F11E3597EAF38E44DC1E74BA24402AC358ADB953B7`; 28,419 / 28,431.
    dev.79's source with the version moved on; unplayed, the picture identical.
- New program `lodsilhouettefogmask` (vertex and fragment). New vertex shader logic in `lodsilhouettefogvolume.vsh` and
  `lodsilhouettefogupsample.vsh`.
- `.dlfog` gains `memory on|off`, `sparse on|off`, `fullres|halfres`, `probe empty|tiny|march|off`, `steps <n>` and
  `stats`; all session-only. The chat reply is one short line; the full report goes to the log.
- `scripts/fog-mockup/ShippedFog.cs` mirrors the closing-rate cap, the lazy thread noise and the sun-probe reuse.
- New bench route `bench/routes/fog-passes.txt`.
- `dev/plans/PLAN_DISTANT_LIGHT_EVERY_FACE.md`.
- Protocol, blob and schema unchanged; no saved settings added.

## Decisions

- **Decision 106:** the seam fog keeps a reprojected full-resolution memory, held to this frame's marched rays and never
  refused by depth; one-surface blocks turn through their texels so the memory gathers every pixel's own ray.
- **Decision 107:** the fog spends work only where it draws: the sparse march marches half its 8x8-block tiles a frame
  and draws only those, the resolve draws only tiles the mask marks as foggy, and no fog read takes implicit derivatives.
  Rejected, measured on the owner's card: per-pixel and whole-tile discards (saved 0-17%), checkerboard halves packed
  into narrower targets (each ray dearer), reading the next step's field early (no change), a lower step budget (far
  fog vanishes at 64; 128 saves about 0.009 ms).
- **Not the fog's height:** raising the strip's anchor reach to cover more of a slope was rejected by the owner. It whitens
  canopies, and he accepts trees standing out of the fog.

## Traps

- **G385:** anything that reads cached terrain's depth after distant anti-aliasing sees the nudge; a per-pixel decision on
  it flickers at edges unless it is averaged over frames without depth rejection.
- **G386:** a step cap sized by the ray's own slope jumps a thin layer that rests on rising ground; size it by how fast the
  ray closes on the layer.
- **G387:** on the owner's card a thrown-away pixel costs about what a finished one does; draw only the pixels that should
  be shaded, and time a pass with a one-pixel probe and an all-discard probe before blaming its work.
- **G388:** a march can be bound by its slowest rays, not by how many it marches; test with a step-budget probe before
  making it sparser.
- **G389:** packing a checkerboard half into a half-width target scatters each wave's reads; it made each fog ray about
  half again as dear.
- **G390:** a long chat reply is laid out again on every later command; keep command replies to a line and put reports in
  the log.
- **G391:** `GL.GetFloat` with an array needs OpenTK.Mathematics, which the mod does not reference; clear one attachment
  with `GL.ClearBuffer` instead of saving and restoring the clear colour.

## Flagged and unverified

- **Judgement calls awaiting human review:**
  - Whether lighting every face is worth its memory cap and format tail (the plan's open questions).
  - Sparse march stays on by default. On his card it saves about 15% of the march; on a weaker card it should save more,
    unmeasured.
- **Claims lacking full evidence:**
  - Weaker cards were not measured; the latency-bound reading of the march is inferred from the step-budget probe.
  - The resolve's derivative read as the reason discards did not stop is inferred; dev.78 changed it together with the
    squares, so their shares are not separated.
  - NVIDIA was not tested for any of dev.70-dev.81.
  - dev.81 was not played; it differs from the played dev.79 only in its version.
  - Run-to-run noise at his spot is about 0.01 ms per pass (dev.78 and dev.80 resolve 0.068 and 0.078 with unchanged code).
  - `dev/DocCheck.ps1`: 14,604 checks, 2 failures, both the personal Windows paths in git-ignored files under
    `notes/rain-weather-dev23` and `notes/rain-weather-dev25` already recorded in Session 133. Nothing tracked is affected.
