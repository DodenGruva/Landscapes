# Session 129 — Dry-weather culling and shared cloud shadows

**Date:** `2026-11-20`
**Branch/commit:** `main`, dev.39 `e73085c`, dev.40 `eedd5a4`, dev.41 `c3162a0`, dev.42 `4560e04`
**Mod version:** `0.5.3-dev.42`
**Assist protocol / blob / schema:** `1 / 4 / 6`

## Context and investigation

The owner found a large frame-time increase with Far Clouds enabled from a snowy ridge. The screenshots showed
similar terrain and a broad overhead cloud layer. Two stationary 10-second `.dlframe` GPU captures on dev.41
confirmed the difference. Median frame time was 8.642 ms with Far Clouds on and 5.355 ms with it off. The cached
opaque terrain draw rose from 3.573 to 6.423 ms, while the ordered weather draw took 0.571 ms with Far Clouds on
and the stock cloud draw took 0.059 ms with it off. The broad toggle implicated terrain-side cloud shadows but
also changed cloud rendering. The two largest `.dlhitch` events matched screenshot times outside the captures.
The owner set a target of recovering 2.2 ms, or reaching a 6.44 ms median with clouds and shadows enabled.

## Work narrative

### Dry-weather work in dev.39–dev.41

- Dev.39 moved dry views to a dedicated cloud shader and reused ground-ray parameters in the wet path.
- Dev.40 used the published precipitation cells to test whether any wet cell intersects the falling-weather reach.
  Cell edges count, so the shader can use the cloud-only path while distant precipitation lies outside the reach.
- Dev.41 clipped the dry-pass triangle where view rays cannot touch the cloud height envelope. A conservative bound
  covers every possible terrain or water depth. Ambiguous projections still use the full triangle.

### Shadow work in dev.42

The old shadow trace followed the sun through the real cloud slabs for every receiving fragment. Dev.42 runs the
same slab integration into a shared world-space map at half-tile spacing. Terrain and water below the cloud
envelope use a filtered lookup. Receivers inside the envelope or outside the padded map can still trace the slabs
directly. The fixed sampling lattice keeps the map aligned as the cloud grid recentres. Filtering can soften edges
at the 25-block sample spacing of the usual 50-block cloud grid.

The game publishes the cloud map at OIT order 0.30, and ordered weather can publish matching height bounds at 0.31.
The projection runs at 0.35. Water reads it at 0.38, and opaque terrain uses the same publication before the next
cloud map is drawn. Source-frame, texture and bounds checks prevent stale data from being sampled. The projection
uses an R16F target and produces the separate `vh:cloud shadow projection` timing span.

### Ridge benchmark

The isolated 1.22.7 run used a copy of the saved world, the original camera pose, a fixed afternoon clock and
the player's graphics settings at 1920×1080 on an AMD Radeon RX 9070 XT. The dev.41 data came from the earlier
owner captures. Dev.42 used the last 7.25 seconds of each late GPU capture, after the toggle and before the
benchmark screenshot. The selected windows had no dropped GPU frames or spans.

| Capture | Median frame | P95 frame | Cached opaque terrain, GPU | Ordered weather, GPU |
|---|---:|---:|---:|---:|
| Dev.41 Far Clouds and cloud shadows on | 8.642 ms | 8.829 ms | 6.423 ms | 0.571 ms |
| Dev.41 Far Clouds off | 5.355 ms | 5.505 ms | 3.573 ms | — |
| Dev.42 Far Clouds off, late capture | 5.206 ms | 5.293 ms | 3.508 ms | — |
| Dev.42 Far Clouds and cloud shadows on, late capture | 5.281 ms | 5.387 ms | 3.084 ms | 0.547 ms |

The late dev.42 capture was 3.36 ms faster than the original dev.41 capture with Far Clouds and shadows enabled,
equivalent to roughly 116 to 189 FPS at the median. The late dev.42 on/off medians differed by 0.075 ms. The shadow
projection itself took 0.026 ms. The late on capture's one-second medians settled from 5.332 to 5.261 ms across
its last eight seconds. The benchmark's settling limit was reached on each waypoint. Terrain was still filling
during the separate shadows-off capture, so that test does not give an isolated total shadow cost. The two game
sessions used the same viewpoint and GPU, with independent terrain and weather warm-up.

---

## Delivered

- Dev.39–dev.42 source checkpoints. The verified dev.42 zip was copy-installed in both local profiles. SHA-256
  `9C68AC2187D3FA0F82FA7BF55826FE7D9FBF9A037731437CBB0400B443B85B0E`.
- Dev.42 built on 1.22.7 with zero warnings or errors. Fast checks passed with 27,794 assertions on 1.22.0 and
  27,788 on 1.22.7, with zero failures. The [shader harness](../../scripts/rain-curtain-check.py) passed volumetric
  weather on both versions and diagnostic columns on 1.22.7. Projection fixtures cover slanted and overhead
  sun, high receivers, low-sun reach outside the cloud grid, empty sky and unavailable bounds.
- No compatibility or saved-setting change in this series. The isolated client closed cleanly.

## Decisions

- Use the full ridge frame time as the performance gate. Isolated shader tests validate the mechanism, and the
  `.dlframe` spans show where its cost lands in game.
- Build the shadow map from actual cloud slabs. Keep the direct trace where a receiver's height or position makes
  the projected answer insufficient. A trial using tighter per-ray bounds gave too little extra benefit in the
  combined terrain shader test to include in another build.

## Traps

- Cloud shadows are evaluated in terrain and water shading. Time the opaque terrain draw alongside the cloud pass
  when pricing Far Clouds. Vary the shadow switch independently once terrain reaches a stable draw load (G365).
- Screenshot stalls can dominate hitch reports. Take screenshots outside timings and use later capture windows
  after weather and terrain have caught up (G329).
- Opaque terrain and water run on opposite sides of the cloud map update. Match each shadow lookup to the cloud
  publication and bounds it uses (G350, decision 93).

## Flagged and unverified

- **Owner review:** cloud shadow edges in motion and at low sun, distinct rain, snow and hail, and the handoff
  from the distant volume to vanilla particles while crossing a natural storm.
- **Evidence still needed:** a stable shadows-only A/B for the total shadow cost, paired rain-only timings on dry
  and wet views, and sustained running on another GPU. The 2.2 ms target was met in the isolated ridge benchmark.
