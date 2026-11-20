# Session 128 — Volumetric weather, cloud ordering and storm performance

**Date:** `2026-11-18..19`
**Branch/commit:** `main` at `8c76220`
**Mod version:** `0.5.3-dev.38`
**Assist protocol / blob / schema:** `1 / 4 / 6`

> Tier 3 history. The [weather plan](../plans/PLAN_CLOUD_AND_RAIN_OVERHAUL.md) tracks its acceptance gates.

## Context and investigation

The owner wanted to see depth inside a storm and a clear cloud base with precipitation falling below it. The previous
veil darkened a broad area. Dev.21 tried stronger folds, and the owner saw wedges and sheets while turning. Dev.22
exposed the wet cells as opaque columns for diagnosis. The owner found both mismatches, standing in vanilla rain outside
the columns and standing in a column without vanilla rain. That made sampling accuracy the first task.

The game evaluates its precipitation at the player's position and elevation and spawns rain droplets above amount `0.02`,
subject to the type and local particle conditions. The old field used sea-level cell centres and any positive amount.
The 240,000-position synthetic probe found disagreement of 5.78% with the old rule, 5.10% with the cutoff alone, 2.00%
with representative ground heights as well, and 1.04% with 25-block cells. This measured the synthetic scenes, which
used three seeds, two dates and pointwise eligibility as the reference. The shipped field uses 50-block cells. The owner
asked for distinct rain, snow and hail, and left mist available as a visual technique if it gives the right result.

## Work narrative

### 1. A shared field and volume (dev.23–dev.26)

`FarRainTable` captures map inputs in slices with a 0.5 ms target and a 768-cell cap, then evaluates an immutable snapshot
on a worker. It samples the vanilla rain height map, cached terrain, or sea level in that order. It uses held climate or the
published climate field where available, with estimates for missing inputs and explicit types from initialized weather
regions. Auto type is resolved from temperature. The local comparison uses the player's actual position, elevation and
weather. `.dlclouds here` prints both results with the field cell centre, source and age. A routine refresh starts on a
three-second cadence while the previous field is usable. World, footprint, override and calendar checks reject stale
fields. Cloud tiles read the same field at their wind-adjusted world positions and retain the game's easing. Coverage,
thickness and darkening have separate controls driven by the amount of precipitation.

The ordered pass walks the cloud grid and the world-fixed precipitation grid together, from front to back. Each cloud
slab and falling interval use their own heights and colour. Terrain and liquid depth limit the ray. The shader composites
within the game's three transparency distance bins, so a nearer cloud can obscure a farther storm and nearer rain can
appear in front of a cloud. Rain streaks, snow billows and hail pockets have distinct world-space motion and opacity.
The ordered volume became the default with Far Clouds in dev.26. `.dlclouds columns on` enables session-only opaque
rain-cell diagnostics. `.dlclouds volume off` selects the game's volumetric clouds and nearby precipitation.

### 2. Reach, masking and the handoff (dev.27–dev.32)

The wet pass traces at half resolution and reconstructs at full resolution, retracing rays at terrain, water or cloud
edges that fail the depth or colour checks. Dev.28 added a cloud and water-drop reach handle on the Thresholds scale
and a saved **Don't Show Again** option on the terrain import notice. Rain, snow and hail are masked above Farseer-owned
ground. Clouds can extend across the boundary. Dev.29 fixed the binding of the integer ground sampler using its linked
OpenGL location, after the owner reported missing rain and clouds that looked like the ordered volume was off.

Dev.30 added GPU reductions over the cloud and rain maps to skip empty groups in sparse views. Dev.31 established the
handoff to vanilla particles. Dev.32 fixed the handoff distances relative to the player, from a 104-block exclusion to
full distant opacity at 168 blocks. The owner had seen clouds brighten while moving, and reported good visuals after
the correction. The shader compares the actual contributing layers during reconstruction to keep adjacent clouds distinct.

### 3. Profiling and shadows (dev.33–dev.35)

The owner reported roughly 225 FPS falling to 130 FPS in a storm with occasional spikes. `.dlframe` records aligned,
per-frame CPU timings and asynchronous GPU timestamp spans to JSON. The owner ran two GPU captures on dev.34. The
15-second run recorded 4,938 frames and median/p95 frame times of 2.46/5.37 ms. The 30-second run recorded 5,551
frames and 5.47/7.18 ms. The ordered weather GPU span measured 0.54/1.05 ms and 1.11/1.40 ms respectively, median/p95.
In the second run the median half trace was 0.50 ms and reconstruction 0.55 ms. Both captures reported zero dropped GPU
frames and spans. They sample different workloads and cannot establish the FPS cost of the feature by subtraction.

Dev.34 moved the coarse rain-fold noise lattice into a small filtered GPU texture. In three 1080p offline storm scenes,
the weather pass saved 0.35–0.46 ms. The owner later reported shadows with no cloud at the expected source. Dev.35
fixed the geometry by tracing the sunlight ray through the same cloud slabs the sky renderer draws. The shader checks
include a detached patch at the former erroneous position, the actual shadow at a slant, and overhead sun.
Height bounds kept the geometric trace cheaper. In the 12-degree storm fixture, the bounded shadow trace took
0.137 ms compared with 0.670 ms over the full height envelope and 0.043 ms for the old shifted lookup.

### 4. Targeted GPU work (dev.36–dev.38)

Five 1080p A/B weather scenes on an AMD Radeon RX 9070 XT covered a broad storm, a ridge, a view from above, a view
looking up, and a view from inside. Dev.36 reused the measured cloud and precipitation heights to shorten rays in broad
storms. It saved 5–21% of the weather pass, or 0.08–0.26 ms. Detailed group skipping remains for sparse scenes, where
the extra per-group check pays off. Three output comparisons were exact and the overhead view differed by at most one
8-bit channel step. Dev.37 skipped terrain-shadow work when existing shade already determined the result. Five offline
scenes gave identical shading, with about 0.05 ms saved under heavy overcast and effectively flat clear-sky timing.
Two reconstruction variants gave no consistent improvement and were dropped.

Dev.38 reused the coverage classification when multiple precipitation intervals fit inside a single span of ground.
The three Farseer cases saved 0.055 ms on flat terrain, 0.042 ms at a ridge and 0.022 ms at a checkerboard boundary.
The storm interior with the ground mask disabled took 0.007 ms longer. The six transparency attachments matched
pixel for pixel in five comparisons, including mixed ground with an offset camera and a snow/hail scene. These are
isolated GPU pass measurements. The effects of dev.35–dev.38 on whole-game FPS and hitches are open.

---

## Delivered

- Private checkpoints dev.21–dev.38. The dev.38 Release build compiled on 1.22.7 with zero warnings or errors. The
  verified 63-entry zip is installed in both local game profiles. SHA-256
  `E171B9C8FA5E174D0B18FA3C22048DA2D4BE49E702A9CA007C8F40E91910B229`.
- Dev.38 fast checks passed with 27,635 assertions on 1.22.0 and 27,621 on 1.22.7, with zero failures. The offline
  [shader harness](../../scripts/rain-curtain-check.py) passed volumetric weather checks on both and diagnostic
  columns on 1.22.7. It covers cloud order, terrain and water depth, the local handoff, Farseer and cloud shadows.
- Config additions for the renderer, independent rain reach, three storm-cloud controls and import notice dismissal.
  Assist protocol, blob and database schema remain 1/4/6.

## Decisions

- A single intensity field drives both storm clouds and falling precipitation. The exact vanilla comparison reports
  the local player sample alongside the terrain-centred far cell. Keep the columns available for diagnostic use.
- Integrate cloud and precipitation volumes in distance order. Keep vanilla particles near the player and allow
  clouds over Farseer. Keep rendering optimizations tied to offline A/B comparisons and live frame captures.

## Traps

- The diagnostic columns can disagree with local droplets because they represent centre samples between refreshes.
  Compare type, height, climate and amount before adjusting a visual threshold. See G362.
- The game's uniform collector can omit an unsigned sampler. Bind the linked location and restore the texture and
  sampler state. See G363.
- Terrain cloud shadows need the ray toward the sun through actual slabs. A shifted tile lookup can cast a detached
  shadow. See G364.

## Flagged and unverified

- **Owner review:** dev.38 cloud separation and shadow placement, rain depth and brightness in natural storms, the
  vanilla handoff during flight, the distinction between rain, snow and hail, and the settings handles and notice.
- **Evidence still needed:** paired `.dlframe` captures at the same viewpoints and settings with precipitation off/on,
  a natural storm-edge crossing with `.dlclouds here`, restart/rejoin, assisted and client-only climate, and other GPUs.
  Decide on 25-block edge refinement only after locating representative mismatches in game.
