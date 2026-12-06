# Persist the tile plane, so boot is a parse instead of a re-render

**Status:** plan for PO review · **Owner:** tech-leader · **Recorded follow-up of:**
[`docs/tickets/0006-bulk-map-generation-at-creation.md`](../tickets/0006-bulk-map-generation-at-creation.md) §12
(*"Persisting the plane as an RLE blob (schema 20) is the recorded follow-up"*) ·
**Coupled to:** [`docs/tickets/0003-snapshot-store-grows-without-bound.md`](../tickets/0003-snapshot-store-grows-without-bound.md)

## 1. The requirement

Every boot rebuilds the whole 16 000² tile plane from the saved spec, because the save carries the
spec and the edits and **no tiles**. That is minutes of CPU before the server answers anything:

| measurement, this machine | wall clock |
|---|---|
| fresh creation, dense plane at creation (16 000², 62 500 chunks) | **217.58 s** |
| restore, one banded run (`BulkTileGenerator`, 6 bands, 63 × 256 rows) | **265.5 s**, boot 3 m 59 s |
| restore before the duplicate build was fixed (#347) | 487.9 s |

During that window `:5288` is deaf. The plane itself is cheap to hold once it exists — 256 MB,
which the owner has already accepted (*"even 1 GB is nothing for a game server"*) — and it is
already the live base: `TileGrid` reads it by index, `ChunkStore` patches it. What is expensive is
only **recomputing** it on every start.

So the requirement is: **a restore decodes the plane it saved instead of generating it again.**

## 2. What exists to build on

- The world is one dense `TileFlags[]` plane, 1 byte per tile — 256 000 000 bytes at 16 000², 62 500
  chunks of 64² (decision `docs/decisions/2026-12-05-dense-tile-plane.md`).
- The save already carries the spec, the baked chunks and the journal, and restore already replays
  edits onto the base (`ChunkStore.Rehydrate`). **Edits do not need a new format** — they land on top
  of whatever base is decoded.
- The wire already has a chunk RLE encoding (`MapChunkProtocol`, `TileEncodingVersion = 1`), chunk-local
  addressing, and an untethered chunk count per side. The plane blob should reuse exactly that run
  encoding, so there is one way to express a chunk's tiles, not two.
- The refusal rule is in place: one world carries one `generatorVersion` + `passManifest`, and a save
  from another build is refused with both versions named. A plane is therefore always paired with
  the generator that made it — no version skew to design around.

**Size estimate.** The whole-map JSON payload measured today is 191 845 727 B for 62 500 chunks
(~3.0 KB/chunk, JSON runs with flags as strings). Binary RLE at ~40 runs per chunk is ≈120–200 B/chunk
→ **~10–20 MB for the plane**, i.e. 13–25× smaller than raw and ~150× smaller than the JSON. The
implementation must measure the real encoded size and report it before the storage shape is fixed;
nothing in this plan depends on the estimate being right, only on it being small relative to 256 MB.

## 3. Design

**3.1 Format (schema 20).** `PersistedMap` gains a **required** plane payload:

- `PlaneEncodingVersion` (own field, so it can move independently of the spec);
- per chunk, the same run list the wire uses, in chunk-local coordinates;
- the plane's own `Width`, `Height`, `ChunkSize` (restated, not inferred);
- **one digest over the whole plane** (SHA-256 of the run bytes in chunk order), so a truncated or
  spliced blob is detected instead of being served as terrain.

**The plane payload is mandatory.** In schema 20 a save either carries a complete, digest-verified
plane or it is not a save: there is no optional field, no "plane if present", and no code path that
boots a plane-less world.

**Schema 20 is not backward compatible, and no migration exists.** A schema-19 save is not read,
upgraded or converted. Every existing world save is **deleted** at the upgrade — the SQLite
`simulation.db`, the Marten world documents, and any stale sibling files beside them. Nothing of value
is lost: a world is
regenerable from its spec and seed, and today's live save has already been deleted and recreated
more than once. The migration ladder in `SnapshotMigrations` is **removed, not extended** — old
schemas stop being readable, which is the point.

**3.2 The blob survives — as the world plane, not as a copy of the world.** The `snapshot` blob keeps
its job and its port; what changes is **what it carries**. Today a save re-serialises the entire
world, and the entities are almost all of it (measured on the latest save, 5.87 MB):

| MB | share | collection | items |
|---|---|---|---|
| 4.133 | 70.5% | `genoses` | 1 650 |
| 0.490 | 8.4% | `households` | 1 309 |
| 0.456 | 7.8% | `housingUnits` | 1 970 |
| 0.269 | 4.6% | `relationships` | 2 032 |
| 0.263 | 4.5% | `householdMeters` | 1 309 |
| 0.111 | 1.9% | `mortalityLog` | 1 116 |
| 0.094 | 1.6% | `householdMembers` | 1 469 |
| 0.020 | 0.3% | `estateQueue` | 88 |
| 0.010 | 0.2% | `trusts` | 62 |
| 0.002 | 0.0% | `map` (spec only, no tiles) | 17 |
| **0.011** | **0.2%** | **everything else, all 45 remaining keys** | — |

**Entity state is 99.3% of every save, and it is re-written in full ~120 times an hour.** That is the
duplication to remove. Therefore a save becomes two halves:

- **The plane, in the snapshot blob.** The blob is where the world's tiles live: the plane's run
  payload plus the small non-entity state that does not belong to any entity — the spec, seed,
  option bags, tick, chunk store and journal (baked chunks + edit deltas), and the metric histories.
  That remainder measures **~15–40 KB** today, against the 5.87 MB of entities beside it. It is
  written **once per world identity** (`specHash` + `generatorVersion` + `passManifest`) and
  re-written only when it changes — a terrain edit, a compaction that changes the baked set — so the
  ~10–20 MB plane is never duplicated once per capture;
- **Entity state, as the projection of events** — `events → projection → the current state of the
  game, loaded into the ECS world at server start`. That is the flow, and it is the point of the event
  store: facts are appended as events (`rent_paid`, `genos_created`, `genos_died`, `relationship_formed`,
  `tenancy_started`, …), the inline projections materialise them onto the per-entity documents, and the
  **loader at start reads those documents and builds the world**. It is a save that happens to be
  queryable; nothing queries it while the world is running (P0b), but it is still a document store and
  not a private binary format invented beside it.
  - **Two writers, one projection.** Facts arrive as events. Volatile values that are *recomputed* every
    tick — needs, action progress, position, move state — are **not** events (that would be ~1 500
    rows/second, 97 % of the store, which is why they were taken out); the periodic save flushes those
    columns onto the same documents. One document per entity, current by the time the next load reads it;
  - **It is the world once, not the world per save.** 1 046 snapshots carrying every collection in full
    made a 6.1 GB file out of a ~6 MB world. A projection row is one row per entity, in place;
  - **The loader is the only reader.** On start, restart or recovery it reads the documents and builds
    the ECS world; no request path touches them (P0b). `WorldRestoreService` is the prototype of that
    loader — it already turns `GenosDocument` / `CompanyDocument` into entity blueprints — and it is
    **unwired and never called**, so the work is to finish and wire it, not to delete it;
- **one database, Postgres**, for both halves. The plane sits in its own plain table beside the
  snapshot rows — not a Marten document, because the payload is opaque runs and nothing queries inside
  it. **There is no SQLite store at all**: `simulation.db` goes away, taking with it the second file,
  the second retention story and the second failure mode.

**3.2a Coverage is the work, and the marker is the guarantee.**

- A save is only correct if **every component of every entity** is in the row. The existing Marten
  documents are read models and must not be reused for this: `GenosDocument` has 40 fields, carries
  derived display fields (`Stage`, `Tenure`, `HousingTier`, `Seniority`, `SkillTotal`) and misses what
  a save needs — wallet and savings cents, `aptitude`, `morphotype`, `handedness`, `sex`,
  `temperament`, `heightPotential`, traits migration flags, birth linkage, the whole move state,
  sub-tile position, job-seeker fields. The save row is **the entity's components as the ECS stores
  them**, enumerated once and checked against the components by a test that walks the component types
  rather than files — enumerating that list is the bulk of P1b's work, and a component nobody lists is
  a component silently lost on restore.
- A blob is all-or-nothing; ~10 000 rows are not. So the snapshot row carries the **save marker**: the
  tick and an epoch every row written for that save records on itself. The loader treats the pair as
  one unit — plane + rows at the same epoch — and **refuses** a set whose marker does not match instead
  of booting half a world. Same discipline as the plane's digest.

**3.2b The read path is the world, not the database.** The plan's premise is that persistence exists to
store data and to load it on start, restart or recovery — **not** to answer queries while the world is
running. Today that premise is only half true, and it is worth fixing here because P1b/P2 make the
documents an increasingly load-bearing store:

- **The game client's frame path is already right.** `GET /api/data` (the 2 Hz poll) goes
  `SimulationManager.GetWorldData` → `engine.GetWorldData()`; `/api/genoses/positions`,
  `/api/map/*`, `/api/player/me`, `/api/genos/{id}/day`, `/api/causes/{id}` and
  `/api/family/genoses/{id}` all read the engine. Nothing there touches Postgres.
- **Five list routes read Postgres FIRST**, with the engine only as a fallback: `/api/genoses`,
  `/api/simulation/genoses`, `/api/simulation/status`, `/api/companies`, `/api/companies/{id}` — all
  through `GetAllGenosesAsync` / `GetCompanyAsync` / `GetAllCompaniesAsync`, whose first branch is
  `readModelStore.TryGet…`. `MartenReadModelStore` returns `null` only when the store is missing or
  the query throws, so on a healthy server those routes answer from documents and never from the
  world.
- **The staleness is admitted in the engine's own comment** (`SimulationEngine.cs` ~957): needs were
  deliberately taken out of event sourcing because they wrote ~1 500 rows/second (97 % of the store),
  *"the read model's needs columns are refreshed by `WorldSaveService.Build` every 30 s, and the
  browser client reads needs from the world snapshot, not from an event."* The comment and
  `GetAllGenosesAsync` disagree: the stated intent is snapshot-first, the implementation is
  Marten-first, and a caller of those five routes sees needs and position up to **~30 s behind** a
  20-tick/s world, beside a live `tick`.
- **`WorldRestoreService` is the loader, and it is unwired.** It is DI-registered in `Program.cs` and
  never called, but it already turns `GenosDocument` / `CompanyDocument` into entity blueprints —
  exactly the shape persistence should have: events → projection → the current state, loaded at start,
  read by nothing else. The work is to finish it (it covers genos and company only today) and wire it,
  not to delete it.

So this plan adds one rule and one cleanup: **while a world is loaded, every route reads the engine or
the published snapshot, and Postgres is not consulted**; a route with no world answers "no world"
rather than stale documents; and the unused document-restore path is deleted. That is what makes §3.2
coherent: the save is a save, read by the loader and by nothing else.

**3.2c The event store is the third consumer of that one disk budget.** Moving to one database also
puts Marten's event store on the same disk as the snapshots and the plane, and it grows on its own
schedule. Measured on the dev database today: **`mt_events` is 52 MB holding 129 160 rows** (~400 B
per event) for a world of ~2 500 genoses — dominated by `rent_paid` (94 325 rows), then `rent_missed`
(4 971), `utility_service_cut_off` (4 682), `relationship_formed` (3 478), `genos_created` (2 504),
`tenancy_started`/`household_relocated` (2 225 each), `unemployment_started` (1 379),
`genos_died`/`estate_settlement_requested` (1 088 each). Rent is a daily posting and a game day is
9 600 ticks ≈ 8 minutes at 20 ticks/s, so a town this size emits **~10 000 events per hour ≈ 4 MB/hour**
into a table with no archival configured at all (`Program.cs` registers eight inline projections and
nothing under `opts.Events`).

That matters here for one reason: **a retention policy that prunes snapshots and not events is half
a policy.** Once §3.2 lands, the per-capture save is small (plane referenced, only the changed entity
rows written), but the event table still grows ~4 MB/hour and the plane is rewritten whenever terrain
changes. All of it shares one disk from P3 onward, so all of it needs a stated policy.

One consequence of row-per-entity saves that belongs here rather than in a surprise later: **rewriting
~10 000 rows every save cycle is where Postgres bloat comes from.** The rows are the right size, but
repeated updates leave dead tuples until autovacuum reclaims them, so the save tables can sit at a
multiple of their logical size on disk unless autovacuum is tuned for this write rate. A real
operational item, measured in P5 like the rest (table size against logical size after a sustained run).

What the events are for: **the write side of the save.** Facts become events, projections materialise
them onto the documents, and the loader reads those documents at start. They are not a runtime read
path (P0b), and they are not merely audit either — they are how state gets written.

That changes what P3b may do. Because the documents are current when a load happens, a load never
replays history, so **archiving events does not slow boot or break the save** — but it does remove the
ability to rebuild a projection from scratch, which is the disaster-recovery path. So P3b chooses
deliberately: keep `mt_events` whole as the rebuild source, keep a window (then archive), or drop it and
accept that a rebuild comes from the documents plus the periodic save. Marten 9.62 has the mechanics for
the kept case — `opts.Events.UseArchivedStreamPartitioning` plus `IEventStorage.ArchiveStream` /
`ArchiveStreamFunction` (verify the exact surface against the version in use before implementing),
moving archived events into a partition that can be dropped.

**The honest trade:** once events are archived away, a projection can no longer be rebuilt from the
full event history — a rebuild after that comes from the save, not from the log. That is a real loss
of replayability, and it is the price of a bounded database; it goes in the decision record, not in a
footnote.

**3.3 Boot path.** Read the latest snapshot row and validate the spec (already happens before anything
is built) → resolve the plane by world identity → verify its digest, dimensions and the **save marker**
against the documents → decode the plane straight into the dense array → replay baked chunks and
journal deltas exactly as restore does today → read the entity documents and build the ECS world from
them, then rebuild the derived indices the way restore already does. **Generation is skipped entirely
on a hit, and so is the per-entity blob parsing that a 5.9 MB save spends most of its bytes on.**

On a miss — no plane, digest mismatch, wrong dimensions, wrong identity, or a document set whose marker
does not match the snapshot — the save is **refused**, with a message naming the check that failed and
the action to take: delete the save and start a fresh world. There is no silent repair, no regenerate-and-rewrite, and no second path that produces a plane:
the plane is the save, and a save whose plane does not verify is a corrupt save. A slow boot is a bad
day; a boot that quietly invents a different world is a bug.

**3.4 What does not change.** Generation itself, the band geometry, the chunk wire protocol, the RLE
run encoding's meaning, the client, the population/simulation code, the edit command layer, and the
"one generator version, refuse otherwise" rule. This plan changes **what a save carries and how boot
gets the base** — nothing about what a tile means.

## 4. Phases

Each phase lands alone and leaves the game working.

**P0 — delete the saves and collapse to one database.** Wipe every existing world save — the SQLite
`simulation.db`, the Marten world documents, the stale siblings — and move the snapshot port onto the
Postgres database so there is one store from schema 20 onward. This is an operator action performed
once plus one adapter swap, not a migration ladder, and together they are the whole upgrade story:
there is no old save to keep readable and no second database left to disagree with the first.

**P0b — make persistence write-only.** Flip the five list routes to read the engine or the published
snapshot first, with no world answering "no world" instead of documents.
Exit: no client-facing or list route reads Postgres while a world is loaded, proven by the routes'
sources and by a Marten query count of zero during a client session — and the observatory still shows
live data, because it now reads the same engine the game client does.

**P1 — format and codec, mandatory from the first save.** Define the plane payload, encode/decode
beside the existing chunk RLE, digest it, bump the schema to 20 with the plane required, and write the
plane at creation and on compaction. Remove the schema-migration ladder rather than adding a rung.
Exit: every save schema 20 writes carries a verified plane, its encoded size is measured and reported,
and a save without one is refused.

**P1b — the projection carries the whole world, and the loader reads it.** Extend the projection
documents until they hold every component the loader needs (the gap today: wallet and savings cents,
aptitude, morphotype, handedness, sex, temperament, heightPotential, traits flags, birth linkage, the
move state, sub-tile position, job-seeker fields — and the derived display fields can stay, they are
cheap), keep facts as events and volatile columns flushed by the periodic save onto the same documents,
stamp the save marker, then finish and wire the loader (`WorldRestoreService` covers genos and company
only) so start reads plane + documents and builds the world. Exit: a save writes the world once
(~6 MB steady state) instead of every collection per capture; the component list is checked against the
ECS component types by a test; the loader rebuilds a world from documents and the plane; and no code
path reads documents except the loader.

**P2 — boot reads it.** Resolve the plane, verify it and the marker, decode, read the documents, rebuild
the world and indices — no generation, no blob entity parsing. A save that fails any check is refused
with a named log line and no boot. Exit: measured boot time on the same save before/after, with
`hasMap:true`, the same `specHash`, and the world ticking after.

**P3 — the storage shape.** One plane record per world identity, snapshot rows small and referencing
it, documents upserted rather than accumulated. Exit: a per-capture save is kilobytes, not megabytes;
the plane is written once per world and only when it changes. Do this **before** any P2 deployment is
called a win, otherwise the boot gets fast and the disk gets worse.

**P3b — compact the event store.** State and implement the archival policy for `mt_events`: what is
archived (per stream, by tick, or by world identity), when it runs, and what dropping the archived
partition reclaims. Exit: after a long run, `mt_events` is bounded by the stated policy while the
documents the API reads stay complete, and the loss of full-history replay is written down as a
consequence rather than discovered later.

**P4 — edits, compaction and rewrite policy.** Decide and implement when the stored plane is rewritten
(compaction crossing the 512-delta threshold, a terrain edit burst, or a periodic bake), so the plane
and the journal never drift. Exit: a world edited heavily then restarted decodes a plane that still
matches its journal replay, evidenced by sampled chunk digests.

**P5 — measure and record.** Boot time before/after at 16 000², encoded plane size, memory peak during
decode, and the failure-path timings (missing plane, corrupt digest). Written into this plan and the
decision record.

## 5. Acceptance

- **Persistence is not on the read path.** While a world is loaded, no client-facing or list route
  reads Postgres — measured as zero document queries during a client session — and a route asked with
  no world says so rather than serving the last saved documents.

- **Boot is a parse, not a render.** On a world with a stored plane, a restart reaches `Now listening`
  in seconds, not minutes — measured on the same save that costs ~266 s today, both numbers reported.
- **The world is the same world.** Same `specHash`, same dimensions, same chunk count, and **sampled
  chunk digests** equal to a world generated from the same spec (a sample, deliberately: whole-map
  digest gates are not wanted — see §7).
- **A bad blob never becomes terrain.** A missing plane, a digest mismatch, a wrong-dimension plane or
  a plane from another world identity each **refuse the save** and log which check failed; none of
  them serves a tile, and none of them quietly invents a different world.
- **A save is kilobytes, not megabytes.** After P1b/P3, a snapshot row carries the plane reference and
the small meta, and the entity state lives in documents that are upserted: per-capture write volume
  falls from ~5.9 MB to the size of what actually changed, measured before/after over the same run.
- **Documents are complete or the save is refused.** A save whose document set is missing a component,
  or whose marker does not match the snapshot, is refused with the failing component or epoch named —
  a component nobody listed must never turn into an entity that quietly comes back empty.
- **One disk, three budgets, all bounded.** After a sustained run, the snapshot table, the plane table
  and `mt_events` are each within their stated policy, measured as table sizes before and after — not
  as an assertion, and not as a policy that names only the snapshots.
- **Edits survive the round trip.** A world with journal deltas and baked chunks restores to a base
  plus its edits, not to a base alone.

## 6. Risks, stated so they can be argued with

- **A plane is trusted terrain.** Every corruption path must resolve to regeneration; the digest, the
  dimensions and the identity check are three independent guards, and the logs must name which fired.
- **The store is already a problem.** 0003 is open precisely because snapshots grow unbounded. P3 is
  not optional bookkeeping — shipping P2 without it trades minutes of boot for gigabytes of disk.
- **The estimate is an estimate.** If the encoded plane turns out to be 100 MB, P3's shape matters
  more, not less, and P1's measurement is what decides.
- **Boot memory.** Decoding allocates the 256 MB plane; today's banded generation peaks higher
  (~1.28 GB with six band working sets), so this should not raise the peak — P5 measures it rather
  than assuming.
- **Compacting events costs replayability — if replayability was ever used.** Archiving `mt_events`
  stops the third unbounded table and means a projection can never again be rebuilt from full history;
  a rebuild comes from the save instead. With the read models off every path (P0b), that capability is
  already unused, which is precisely the argument for deleting the projections rather than archiving
  their input.
- **Removing the document fallback removes a fallback.** Those five routes lose the "answers even with
  no world" property they have today; that property is what makes a client show a stale world as if it
  were live, so losing it is the point. It must fail as "no world", not as an empty list.
- **Deleting the saves is an act, not a fallback.** P0 wipes every world save once, and a corrupt save
  later is refused rather than repaired — which is only acceptable because a world is regenerable
  from its spec and seed. That is the same trade the owner already accepted twice today, and it must
  be stated in the refusal message so nobody discovers it by surprise.

## 7. Deliberately out of scope

- **A whole-map digest-equality gate.** The owner cut that class of test from ticket 0006; the evidence
  here is a measured boot time plus sampled chunk digests, not a new gate that scans or compares the
  world.
- **Snapshot retention and pruning** (ticket 0003's own subject) — this plan only refuses to make that
  problem worse.
- **Changing generation, the band geometry, the wire protocol, or the client.** None of them are
  touched by persisting a plane.
- **Compressing harder than the existing RLE** (zstd on the blob is a build-time detail, not a design
  decision to argue about now).

## 8. References

- `docs/decisions/2026-12-05-dense-tile-plane.md` — why the world is one dense plane, and the numbers
  that made it acceptable.
- `docs/tickets/0006-bulk-map-generation-at-creation.md` — the work this follows, and §12's recorded
  follow-up.
- `docs/tickets/0003-snapshot-store-grows-without-bound.md` — the store this plan must not worsen.
- `docs/plans/world-creation-performance.md` — the measurements that ended the lazy path.
