# Session 149 — Fruit tree states: bare crowns, blossoms, twigs, freshness, seasons, and walking away

**Date:** `2026-12-04` to `2026-12-05`
**Branch/commit:** `main` (`ee58101` dev.35, `9bd872c` dev.36, `c88ca79` dev.37, `0e991a5` dev.38, `b0e765d` dev.39,
`973ffba` dev.40, `f9801f8` dev.41, `a9d4bd3` dev.42, `fe6799b` dev.43)
**Mod version:** `0.5.4-dev.43`
**Assist protocol / blob / schema:** `1 / 5 / 6`

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

## Context and investigation

The owner asked for distant fruit trees to look like the game's in every state. Each step was designed and reviewed
with ChatGPT (`gpt-6.2-sol`) through the `ai-collab` bridge (`fruit-tree-states.md`, 31 rounds), and no build was
packaged before Sol's `[APPROVE]`.

Evidence: the owner's paired shots `2026-12-04_19-18-47` (vanilla) and `19-19-00` (cached), the game's decompiled
fruit tree code (`BlockEntityFruitTreePart`, `BlockEntityFruitTreeFoliage`, `FruitTreeRootBH`,
`BlockFruitTreeBranch`), its shape files (`sticks/*`, `leaves-ver`, `leaves-hor`, `branch-*`, `stem`), and
`assets/survival/blocktypes/plant/fruittreebranch.json` for each species' timings. The owner's world held fruit
foliage in 296 of 47,441 columns (0.62%), counted read-only from the savegame.

Out of scope: fruit drawn on the tree (it is under a pixel at cached distance; ripe stays a colour hint), a picked
look (picking already makes the block `species:plain`), and seasons at coarse levels (section 7).

## Work narrative

### 1. Bare and dead crowns (dev.35)

A bare or dead crown drew as a solid brown block. Capture now gives such foliage no leafy look, reading the cell's
solid layer so water spread into a crown keeps its cell. dev.35 recorded the crown as air; dev.38 replaced that with
the game's twigs (section 3).

### 2. Blossoms (dev.36)

A deciduous crown in bloom is cut from its species' `largeblossom` picture (35-50% coverage), its colour 0.8 blossom
and 0.2 bark. Evergreens (mango, olive, orange, breadfruit, lychee, pomegranate) bloom as tinted leaf with their
blossom's share of the picture; they had drawn pale. Blossom pictures are reserved beside the barks before texture
collection (G343).

### 3. Branches and twigs (dev.37-dev.38)

With the crown gone in winter, each branch drew as a whole cube, a chunky knot either side of the trunk where vanilla
shows thin bars. dev.37 records the way each wood part runs (`species:plain|dead:x|y|z`, from `PartType` and
`GrowthDir`) and draws the game's bars, poles and stubs at level 0 (sub-block boxes 40-46, joins inferred from
neighbouring bars); the mip vote groups wood by look whatever its axis.

The owner then asked for vanilla's twig cards "as identical as possible". Every fruit foliage block carries
`sticks1.png` on two upright or three leaning flat cards, shown once the leaves fall, each shifted and tilted by a fixed
per-block hash (not an animation; the owner accepted it once told it costs nothing). dev.38 captures a bare or dead
crown as its foliage block with the variant `twigs:<u|n|e|s|w>` and draws one packed record per card at level 0;
`vhTwigVertex` in `lodsubblock.vsh` rebuilds the game's corners. Every other reader takes twigs for air (`Thin` and
`Crossed`). `scripts/twig-shader-check.py` compiles the terrain programs in a hidden OpenGL context and checks the
vertex code against the game's over 1,792 cases.

### 4. The server keeps distant trees current (dev.39)

A server captured a fruit tree when its chunk changed, but a change of season did not change the chunk, and the
savegame sweep's fingerprint ignored the block entity. dev.39 makes the sweep fingerprint watch fruit foliage
(`LodSavegameScan.FingerprintWatches`; branches are left out, as the root's timers tick) and installs a Harmony watch,
`FruitTreeStateWatch`, on `RootBh_OnFruitingStateChange`, `OnBlockInteractStop` and `getRootBhSetupListener`. The last
copies the root's state at load with no save (G453). A server queues the column when a part's look changed.

### 5. Seasons for trees no one reloaded (dev.40)

The owner's decisions (2026-12-04): where the real climate is unknown, keep the last state seen (1a); where it is
known, the season wins (2); show every look (3); and a crown captured leafy turns to upright twigs when bare (4a).

`LodFruitSeason.Replay` is the game's root machine: third-day steps on a fixed grid, the temperature once per day at
`day + 0.5`, a year and a half of replay from a settled, chilled start. Left out: death and the greenhouse bonus. Its
checks run the installed game's `FruitTreeRootBH.onRootTick` by reflection beside it, and the two agree every day.

`LodFruitSeasonView` is a display override (Sol, round 14). A rewritten section would look like a newer local capture
and make a server refresh fall back to filling missing columns only (G447), and it would lose the last state seen. The
season's palette entry stands in for the captured one where a section is copied for meshing, at level 0 only, and the
fog over cached terrain reads the same flags. Climate comes from the client's own climate map, then climate memory,
never the field's spread (G452). Work is budgeted at 0.3 ms a frame: one place per section, rechecked eight a frame,
with a cooldown after a failed temperature. Twigs now carry their species (`twigs:<d>:<species>`); a dead crown keeps
direction-only twigs so it never leafs out.

### 6. Cached terrain stopped drawing (dev.38-dev.40, fixed dev.41)

After playing dev.40 the owner reported that no cached terrain rendered at all. dev.38's ownership line in
`lodterrainbody.vsh` used `vhIsTwig`, which only packed programs declare, so the unpacked `lodterrain` failed to
compile. The renderer returns before planning demand when that program has a load error, so nothing loaded or
meshed: 0 meshes at 30 s, against 443 on dev.36. The engine had dumped the failing source into `client-debug.log`.
dev.41 puts the line under `VH_PACKED`, and the shader check now compiles all 10 `lodterrain*` programs; given the
dev.40 file it fails with the game's exact error (G446).

### 7. Walking away must never change a tree (dev.42)

On dev.41 the owner found the trees good, the winter ones especially, but in vanilla a tree in blossom became leaves
the moment he walked away. The real tree draws its own timings, and the cached copy showed a typical tree's state.
His rule (2026-12-05): walking away from a tree must never change it; walking up to one may. Trees cached before this
build keep the estimate (his "A"). Fruit trees only for now, built so all terrain can be stamped later.

- **Sightings** (`LodSeenDays`, `LodSightings`): the in-game day each look was seen, per vanilla chunk column (a
  level-0 section's quadrant), naming the exact runs seen. They are kept in the cache's own `SeenDay` table, written
  by the storage thread; no format bump.
- **Capture:** only a capture of loaded chunks is a sighting, and only one that read every column of the chunk column
  stamps (G451). A capture forgets looks its columns no longer hold.
- **Loaded columns:** they are seen again every root step while loaded, so the hold starts when the game lets the
  column go.
- **Copies from elsewhere:** they keep only the runs they left standing (`ForeignContentChanged` → `Validate`). A look
  is gathered across every foliage block that shows it, and wood that shares a plain crown's variant is excluded
  (G450).
- **Replay:** it starts from the seen state on the seen day. A bare crown is taken as chilled, and a blossom seen is
  held its full time; this agrees with the game's root started the same way for every look in every month. The seen
  look is held unchanged for one game day after the sighting.
- **Drawing copy:** `SectionSnapshot.Of` asks each run's slot, its quadrant and whether that run was seen
  (`ISeasonalLooks`), and gives each slot that shows otherwise its own copy of the entry, repointing that slot's runs
  in a copy of the runs. The section is never changed (G448).
- **Capture queue:** a changed chunk column holding a sighting jumps it (`LodColumnQueue`, one node per column). The
  game already reports a loaded tree's change (G449).

The owner asked how fast vanilla trees progress. A root steps every 8 game hours; blossom lasts about 4.5 days; green
fruit from 11 days (cherry) to 60 (orange); ripe mostly 8-12 days (olive 24, pear 28); leaves fall 3 days after the
temperature drops below about -3 °C. Re-stamping a loaded tree once a step matches the game's own pace.

Accepted limit (owner, 2026-12-05: "Yes, that's fine"): a tree that changes in the second or so before the player
crosses vanilla's draw edge shows its previous look until its capture and mesh land.

### 8. dev.42 never recorded a sighting (dev.43)

The owner played dev.42: trees fruiting in vanilla drew in blossom once their chunks were let go, even after he walked
up to them and away again. His cache's `SeenDay` table was empty after the whole session and its final save, with no
save warning and no exception logged.

A temporary reader over a copy of his cache (removed afterwards) ran `LodSightings.Note` on every level-0 section: all
292 chunk columns holding living crowns were fully observed and stamped, so the logic held on real data. The server's
copies agreed with the client's for 575 of 576 looks, so `Validate` was not erasing them. The cause was the order in
`ApplyOneCaptureResult` (introduced in dev.42, `a9d4bd3`): the read columns were taken from `batch[col] != null` after
`ReplaceColumns`, which empties the slot of every column it finds unchanged (G454). Server copies fill the cache first,
so nearly every capture of a tree found its columns unchanged, never read the whole chunk column, and never stamped.
dev.42's checks drove `Note` directly on trees not yet cached.

dev.43 takes the read columns before `ReplaceColumns`. Sol's review (rounds 28-31) added three timing rules, as the
loaded refresh runs ahead of captures waiting to be applied (G455): a capture older than a sighting keeps the later
day for the runs both share, unless the calendar itself went back; no capture is dated after the calendar; and the
loaded refresh renews to today in either direction. `UnchangedRecapture` builds a pipeline on a fake API and applies
the same capture twice by reflection; with dev.42's `LodPipeline.cs` it fails.

The owner played dev.43: the problem trees look right after a visit. His `SeenDay` table then held 10 sightings in 7
chunk columns (pinkapple and pear, fruiting), days 1017.79-1018.56, the spread showing the loaded refresh at work.

---

## Delivered

- **`0.5.4-dev.35` (`ee58101`):** bare and dead crowns recorded as empty; trunk and ground show.
- **`0.5.4-dev.36` (`9bd872c`):** blossoms cut from `largeblossom`; evergreens bloom in leaf.
- **`0.5.4-dev.37` (`c88ca79`):** wood axis variants; sub-block boxes 40-46 (bars, pole, joins).
- **`0.5.4-dev.38` (`0e991a5`):** `LodFruitTwigs`, twig records in `LodPackedQuadFormat`, `vhTwigVertex`,
  `scripts/twig-shader-check.py`, `TwigChecks`.
- **`0.5.4-dev.39` (`b0e765d`):** `LodSavegameScan.FingerprintWatches`, `FruitTreeStateWatch`,
  `FruitTreeStateWatchChecks`. 33,729 assertions, 0 failures on both games.
- **`0.5.4-dev.40` (`973ffba`):** `LodFruitSeason`, `LodFruitSeasonView`, the snapshot override, the fog's flags,
  `LodClimateProbe.TryRawMapClimate`, `FruitSeasonChecks`, `FruitSeasonViewChecks`.
- **`0.5.4-dev.41` (`f9801f8`):** the `VH_PACKED` guard; the shader check compiles every terrain program.
- **`0.5.4-dev.42` (`a9d4bd3`):** `LodSeenDays`, `LodSightings`, `ISeasonalLooks` and `SectionSnapshot.SeasonalPalette`,
  `LodColumnQueue`, the `SeenDay` table, the capture and foreign-content hooks, seeded replay, `StoreChecks` cases.
  33,965 assertions, 0 failures on `1.22.0` and `1.22.7`; `dist/dodenslandscapes_0.5.4-dev.42.zip` (1,229,504 bytes).
- **`0.5.4-dev.43` (`fe6799b`):** read columns taken before `ReplaceColumns`; `LodSeenDays.Sight` weighs a capture's day
  against the calendar; the loaded refresh follows a rewind; `UnchangedRecapture`. 33,980 assertions, 0 failures on
  `1.22.0` and `1.22.7`; `dist/dodenslandscapes_0.5.4-dev.43.zip` (1,229,676 bytes).
- Every build copy-installed in both local Mods folders (older zips kept), committed locally on `main`, not pushed.
  dev.35-dev.37 and dev.39 were seen only through dev.40-41; dev.41's trees were owner-played ("look great"); dev.42
  recorded no sighting in play; dev.43 was owner-played (the problem trees look right after a visit).
- **`dev/DocCheck.ps1`:** 14,804 checks, 2 failures (2026-12-05, after dev.43), both pre-existing as in Sessions 146 and 148: two
  git-ignored files under `notes/` hold a personal Windows path; nothing tracked is affected.
- **Documentation:** this record, the index row, `CHANGELOG.md`, `GOTCHAS.md` (G446-G455), `ARCHITECTURE.md`
  (decisions 140-145), `WIRE_HISTORY.md` (fruit tree variants, the `SeenDay` table), `TODO.md`, `STATUS.md`.

## Decisions

- **Decision 140 — bare and dead crowns draw the game's twig cards** at level 0, as a `twigs:` variant taken for air
  by every other reader. Rejected: air (dev.35, where vanilla draws dense sprays), a leaf look.
- **Decision 141 — fruit tree wood takes the game's shape:** bars, poles and stubs by axis variant. Rejected:
  `FruitPole` on every branch (vertical stubs).
- **Decision 142 — blossoms come from each species' blossom picture;** evergreens bloom in leaf.
- **Decision 143 — the server keeps fruit trees current** with a fingerprint over foliage and a Harmony watch on state
  changes. Rejected: polling loaded parts, and a global `MarkDirty` patch.
- **Decision 144 — distant fruit trees show the season as a display, never a rewrite,** from the game's own rules,
  only where the climate is real. Rejected: rewriting sections (G447), seasons at coarse levels (until shots show the
  hand-off), the field's climate spread.
- **Decision 145 — walking away never changes a tree.** Sightings per chunk column, naming exact runs; seen while
  loaded; a one-day hold; carry on from what was seen; never-seen trees keep the estimate. The `SeenDay` record takes a
  whole-column look (`LodSeenDays.WholeColumn`) for when all terrain is stamped. Accepted limit: the second before the
  draw edge. dev.43: a capture's day is weighed against the calendar as it is applied. Rejected: a per-section stamp (dated unseen trees), a hash of the look's runs (one changed tree undated its
  neighbour), stamping server copies as seen, a client-side watch (not needed, G449).

## Traps

- **G446:** an include shared by packed and unpacked terrain programs must compile in each. A packed-only name broke
  `lodterrain`, and the renderer's early return then drew no cached terrain at all. Compile every `lodterrain*`
  program.
- **G447:** rewriting a cached section for display bumps its content revision, so a server refresh decoding at the
  time becomes fill-missing, and the last state seen is lost. Override at the snapshot instead.
- **G448:** one palette entry serves every column and tree of a section. Showing it differently per column or per tree
  needs copies of the entry and repointed runs in the snapshot, never a change to the section.
- **G449:** a loaded tree's change already reaches the client's capture: `FromTreeAttributes` → `MarkDirty(true)` →
  `ClientWorldMap.MarkChunkDirty` → `ChunkDirty`.
- **G450:** axis-less fruit wood carries a plain crown's very variant. Check that the block is foliage before taking a
  variant as a crown or as handled.
- **G451:** the worker skips a column it cannot read (`batch[col] == null`). A capture is evidence only for the
  columns it read.
- **G452:** the climate probe refuses a cell whose sea-level rainfall the engine clamps. Read the raw climate map
  where a raw value is needed.
- **G453:** `getRootBhSetupListener` copies a root's state into its parts at load without saving or marking dirty.
  Anything that watches fruit tree state must watch it too.
- **G454:** `ReplaceColumns` empties the batch slot of every unchanged column. Take what depends on the columns a
  capture read before it runs.
- **G455:** a capture's day is when it was read. Weigh it against the calendar as it is applied, and let the loaded
  refresh follow a clock turned back.

## Flagged and unverified

- **Partly played:** dev.43's fruiting trees look right after a visit; a tree in blossom walked away from and the hold
  ending a day later are not yet seen.
- **Unplayed:** the twig cards, blossoms and branch shapes in the owner's own shots since dev.41; the
  winter-to-spring change; the level-0/level-1 hand-off (coarse levels keep the captured look).
- **Accepted, not measured:** the handoff lag for a tree changing in the last second.
- **Never compared in game:** the prepared-climate temperature path against a direct query at a real tree.
- **Not investigated:** the reddish trunk in the owner's `19-19-00` shot.
- **Owner's call:** the settings tooltip still describes bare trees as before dev.38.
- **Sol's follow-up:** a packed twig-card seam case in the GPU harness.
