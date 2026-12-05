# Session 147 — Farseer previews pause and resume

**Date:** `2026-12-04`
**Branch/commit:** `main` (`cd750d8` dev.31, `cd85eb6` dev.32)
**Mod version:** `0.5.4-dev.32`
**Assist protocol / blob / schema:** `1 / 5 / 6`

> Session records are Tier 3 history. Write narrative as needed, but preserve the four required tail sections so future harvesting remains mechanical.

> This record was written after [Session 148](SESSION_148.md), which reserved the number while the work here was
> still undocumented. Decisions and gotchas therefore continue after Session 148's (decision 137, G441).

## Context and investigation

Three ModDB players reported the chat line "[Landscapes] The world generator stopped answering horizon silhouette
previews, so they are stopped for this session":

- one in singleplayer on a GTX 1660 Ti with a large mod list, at every login;
- one with a large mod list on a Steam Deck (Linux);
- one on 0.5.2 and 1.22.7 with about 175 mods including Watersheds 7.0.6, about a minute after joining, followed by no
  new chunks, "Host not responding" and a leave that hung about 2.5 minutes. Lowering
  `SilhouettePreviewsPerSecond` to 16 or 1, with or without Algernon's sampler, did not change it.

No logs were received from any of them. The owner's public reply said Farseer backs off when vanilla generation is
overloaded but never resumes, and that the fix is to back off for a while and resume.

The owner asked whether that reply was accurate. My first answer said overload was not the trigger; reading the engine
showed that was wrong, and I corrected it. In the decompiled 1.22.7 `ServerSystemSupplyChunks.OnSeparateThreadTick`, one
chunk-thread tick:

- dequeues at most one peek, under `PauseAllWorldgenThreads(3600)`;
- drains every existence check;
- then runs up to `MagicNum.ChunkColumnsToGeneratePerThreadTick` generation steps (30; Linux installs get 15 through a
  config migration).

On a heavy pack a step that really generates can take most of a second, so a healthy tick can last more than 20 s,
and our next peek waits for the following tick (G442). `LodGenerationStallWatch` called 20 s of silence with fewer than
100 chunk-thread passes a stall, latched previews off for the session and posted the chat line. So the reply was
mostly right: heavy load trips the test, and nothing ever resumed. The third report's long freeze and slow exit are
not explained by this; see "Flagged and unverified".

## Work narrative

### 1. Design with Sol (dev.31)

The owner asked for a proper fix designed with Sol (`ai-collab/farseer-preview-backoff.md`, outside the repo). Six
design rounds ran before an [APPROVE]. What changed along the way:

- **Pause admission, do not judge the thread.** My first proposal read the chunk thread's pass counts three ways
  (busy, lost, frozen). Sol showed the counts cannot say what happened to one peek: a tick also ends at the step cap,
  and with extra worldgen workers a step can work and still return false. Pass counts became log-only, and the
  pass-count "lost" re-issue (`ReissueLostPeeks`) was removed, since it could throw away a valid peek still queued
  behind other producers.
- **Recovery is proven by one existence check.** `TestMapChunkExists` queues a database query and answers whether or
  not the column exists or is loaded, and it has no pause gate in the supplier. One check, at the first demanding
  player's own chunk column, is sent when a cooldown ends with nothing heard; its result is used only as proof of
  life. At most one is outstanding across cooldowns.
- **Nothing is dropped on a pause.** Pending previews and their tile claims are kept. Sol found that dropping a
  candidate stranded it: `ProbeNext` marks a column `attempted` and moves the spiral on before it takes the claim, so
  releasing only the claim left the tile behind a stationary player's cursor (G444).
- **Accelerator fallbacks stay existence probes.** A failed sample's fallback is held as a deferred probe through a
  pause rather than becoming a preview, so a saved column is not generated again.
- **Rejected along the way:** reading the engine's `peekChunkColumnQueue` by reflection to tell a queued peek from a
  dropped one (exact, but more machinery than the owner's "simplest thing that works"; kept as an option if logs ever
  need it); yielding whenever any real chunk is queued (a steady trickle could starve Farseer on a busy server); a
  chat line after five minutes paused.

The owner chose no chat for pauses: "No chat, build it."

### 2. Implementation and code review (dev.31)

- `LodPreviewAdmission` replaces `LodGenerationStallWatch`. Each submitted request takes a sequence number; silence
  counts only while some request is owed, meaning still outstanding and newer than the last reopen. 20 s of owed
  silence, with the builder itself ticking on time (a 5 s tick-gap grace), pauses admission for a cooldown: 30 s,
  doubled per failed recovery check, capped at 10 minutes, forgiven after 5 minutes open. Any answer during a pause
  lets admission reopen when the cooldown ends. Requests still outstanding at reopen are exempt, so a single dropped
  peek does not pause again at once.
- `LodPreviewQueue` gives every preview an attempt identity (its admission sequence), so a late callback cannot
  consume a newer attempt. A preview unanswered for 5 minutes is re-checked for existence and retried once; a second
  failure releases the claim and `attempted`.
- The error brake (`LodWorldgenErrorBrake`) stays latched and is evaluated before the admission watch, so no recovery
  check is sent after it trips.

Sol's code review asked for changes four times before approving. Its findings, all fixed in dev.31:

- one answer marked every earlier request answered, so a freeze after it went unseen (G445; now per request);
- a full pending queue blocked the accelerator path (the caps moved into the engine-probe branch);
- a recovery check could still go out after the brake tripped;
- accelerator results called `Probe` directly, outside the shared gates (now deferred);
- an expiry retry trusted an old existence answer (now re-checked);
- deferred probes ignored the backlog cap (now share the per-tick and backlog limits);
- negative existence answers held through a pause could be stale (re-checked on reopen);
- late probe answers after the player left created work (kept only if some current demand covers the tile);
- re-checks could livelock (a `Checked` flag allows one per candidate).

Fast checks passed on 1.22.0 and 1.22.7 (33,555 assertions, 0 failures on the last 1.22.7 run). Committed as
`cd750d8`, zipped and copy-installed in both local Mods folders.

### 3. Independent review (dev.32)

At the owner's request an Opus 5.5 subagent reviewed dev.31. It found nothing blocking and raised two weak spots,
both confirmed in source:

- **A dropped preview held one of the four in-flight slots for 5 minutes.** In singleplayer each Escape pause can drop
  a queued peek (G273), so about four pauses within 5 minutes stalled previews until expiry. dev.30's pass-count
  re-issue had covered this; dev.31 had removed it.
- **Coastline refinements asked for during a pause were lost for good.** Once the accelerator's heights landed the
  refinement was never offered again, not even from the stored tile. The reviewer's heavy-pack simulation had
  admission paused about 60% of the time.

Designed with Sol (the owner asked for it and for verification):

- **FIFO inference (G443).** The peek queue has one consumer, and every callback reaches `Land` through the same
  first-in, first-out main-thread queue; Sol verified both on the 1.22.0 and 1.22.7 decompiles. Our attempt numbers
  follow submission order, so when attempt N comes back, every older attempt still in flight was dropped.
  `LodPreviewQueue.TakeDropped` retires them before any early return in `Land` (an empty callback still proves the
  order) and re-checks them for existence at once. Drops do not use up the expiry retry. Three quick drops count as
  one failure: the first time the candidate waits 5 minutes in `delayedProbes` and is re-checked if some player's reach
  still covers the tile (Sol's point: letting it go would strand it behind a stationary player's cursor); the second
  time it is let go. Expiry keeps the drop count.
- **Coast refinements in their own queue.** Required work (fallbacks, retries, held re-checks) waits in
  `deferredProbes`; refinements in `coastProbes`. `IssueWork` runs peeks, then required probes, then discovery, then
  refinements with whatever budget is left (Sol: discovery of tiles with no heights first). A refinement no demand
  covers is released.
- Minor: `Checked` is documented as once per candidate lifetime, not once per pause; the source check became
  `GeneratorSilencePausesTheBuilder`.

Sol approved after two more rounds. Fast checks: 33,574 and 33,533 assertions, 0 failures on the 1.22.7 and 1.22.0
runs (counts vary run to run). Committed as `cd85eb6`, zipped and copy-installed in both local Mods folders.

---

## Delivered

- **`0.5.4-dev.31` (`cd750d8`):** `LodPreviewAdmission` and `LodPreviewQueue` (new); `LodGenerationStallWatch` deleted;
  `LodSilhouetteBuilder` (`WatchGenerator`, `SubmitRecoveryCheck`, `RecheckHeldPreviews`, `GeneratorAnswered`,
  `ReleaseCandidate`, `ReleaseWaitingWork`, `AnyDemandCovers`, `deferredProbes`, the shared issue limits, status text);
  `SilhouetteChecks.PreviewAdmission` replaces `GeneratorStallWatch`. `dist/dodenslandscapes_0.5.4-dev.31.zip`
  (1,200,442 bytes, 94 entries, SHA-256 `a4606a78…b382`).
- **`0.5.4-dev.32` (`cd85eb6`):** `LodPreviewQueue.TakeDropped`, `Drops`, `MaxDrops`; `RetireDroppedBefore`,
  `delayedProbes`, `coastProbes` and the issue order in the builder; queue fixtures for drops, stale landings, the
  delayed re-check and expiry keeping drops. `dist/dodenslandscapes_0.5.4-dev.32.zip` (1,201,549 bytes, 94 entries,
  SHA-256 `c517deca…9b5a`).
- Both copy-installed in both local Mods folders (older zips kept), committed locally on `main`, not pushed.
- **Documentation:** this record, the index row, `CHANGELOG.md`, `GOTCHAS.md` (G202, G204 and G273 updated,
  G442-G445), `ARCHITECTURE.md` (decisions 138-139), `TODO.md`, `STATUS.md`.

## Decisions

- **Decision 138 — silence pauses Farseer previews; it never stops them for the session.** Admission pauses on 20 s
  of silence on owed requests, reopens after a doubling cooldown once anything answers, and proves life with one
  existence check at the player's column. No chat for a pause (owner's choice). The error brake stays latched.
  Rejected: judging the thread by pass counts; reflection into the engine's peek queue; yielding to any queued real
  chunk; a chat line after long pauses.
- **Decision 139 — a younger preview's answer proves older ones were dropped; refinements wait their turn.** Older
  in-flight attempts are retried at once; three quick drops are one failure, retried once after 5 minutes while
  demanded, then let go. Coast refinements are kept through pauses in a lowest-priority queue. Rejected: waiting for
  the 5-minute expiry; letting a thrice-dropped tile go at once; a fresh preview without an existence check.

## Traps

- **G442:** one chunk-thread tick serves at most one peek, then up to 30 generation steps (15 on Linux). On a heavy
  pack a healthy tick outlasts 20 s, so silence with few passes is load, not a stall.
- **G443:** peeks are served and answered first in, first out; when a younger preview comes back, every older one
  still in flight was dropped. Run that inference before any early return.
- **G444:** `ProbeNext` marks a column attempted and moves on before claiming the tile; releasing the claim alone
  strands the candidate for a player who stands still.
- **G445:** a single "last answered" mark lets one answer hide a later freeze; track each request.
- **G202, G204, G273 (updated):** the old stall watch's names and its pass-count verdict are replaced.

## Flagged and unverified

- **Not human-tested:** dev.31 and dev.32 have not been played, and no affected player has tried them. The heavy-pack
  timing is source-traced, not measured. Server logs should show "has not answered for" and "answering again;
  previews resume" lines.
- **The third report's freeze** (no new chunks, "Host not responding", a 2.5-minute exit) is unexplained. A preview's
  map-region creation runs with no deadline once the worldgen workers are paused, so a preview could plausibly cause
  it; it may also not be ours. The new pause log lines say what was outstanding when silence began.
- **Engine queue growth on very slow packs:** past about 75 s per preview, expired attempts still queued in the engine
  plus their retries could grow its peek queue (a capacity estimate of about 8 an hour at 90 s; not measured). Deferred
  until logs show it.
- **A late answer does not cancel its retry:** one wasted preview, only after the 5-minute wait.
- **Pre-existing, owner's call:** because `attempted` is marked before the claim, a tile's other lattice columns are
  skipped while its first probe is out, until the player re-centres.
- **Log wording:** when demand ends or the brake trips, the drop log line can announce retries that cleanup then
  releases.
- **`Checked` is once per candidate lifetime,** so a candidate re-checked once is not re-checked after a later pause.
