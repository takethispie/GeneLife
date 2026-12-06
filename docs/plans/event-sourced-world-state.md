# Event-sourced world state: events are the save, the projection is the loader

**Status:** plan for PO review · **Owner:** tech-leader · **Supersedes the earlier drafts of this plan**
(the "persist the tile plane" revisions, merged as `a435476` and `9ce9a9f`, which described the world's
entity state as rows or documents — it is neither) · **Recorded follow-up of:**
[`docs/tickets/0006-bulk-map-generation-at-creation.md`](../tickets/0006-bulk-map-generation-at-creation.md) §12

## 1. What is persisted, in one paragraph

**Events are the save.** Facts are appended as they happen (`rent_paid`, `genos_created`, `genos_died`,
`relationship_formed`, `tenancy_started`, …), and every **600 ticks** a **checkpoint event** carries the
values that are recomputed every tick — needs, action and action progress, position, move state. A
projection folds both onto documents, and **at server start the projection is read to build the ECS
world**. Entities are not persisted as rows and are not persisted at all: they exist only once the
fold has run. The only other persisted thing is the **tile plane**, because terrain is not derivable
from events; it stays a blob, written once per world identity and re-written only when terrain changes.

That single change fixes three problems at once: boot stops re-rendering the plane and re-parsing a
5.87 MB full-state blob, the store stops duplicating the whole world ~120 times an hour, and nothing on
the read path has to consult persistence, because the world in memory is the answer (P0b).

## 2. Why this shape

**Measured today, on the live store:**

- The world save is a full-state blob per capture: **5.87 MB**, and **99.3 % of it is entity state**
  (`genoses` 4.133 MB / 1 650; households 0.490; housingUnits 0.456; relationships 0.269;
  householdMeters 0.263; mortalityLog 0.111; householdMembers 0.094; estateQueue + trusts 0.030;
  `map` — spec only, no tiles — 0.002; all 45 remaining keys together 0.011).
- Captures land every **~600 ticks** ≈ every 30 s at 20 ticks/s → **1 046 saves made a 6.1 GB file out
  of a ~6 MB world** (7.5 GB on disk).
- A boot regenerates the 16 000² plane because the blob carries the spec, not the tiles: **265.5 s of
  a 3 m 59 s boot**.
- Marten's event store already exists and is already populated: `mt_events` **52 MB / 129 160 rows**,
  dominated by `rent_paid` (94 325), then `rent_missed` (4 971), `utility_service_cut_off` (4 682),
  `relationship_formed` (3 478), `genos_created` (2 504), `tenancy_started`/`household_relocated`
  (2 225 each). Eight inline projections already fold them onto documents.

**What the event-shaped save costs instead**, same 600-tick cadence:

| | per hour | note |
|---|---|---|
| facts (today's domain events) | ~**4 MB** | measured, 129 k events ≈ 52 MB |
| checkpoint events (needs/action/position/move) | ~**40–80 MB** | one payload per checkpoint; ~330 KB every 30 s, or the same bytes as one event per entity |
| plane | **10–20 MB once** | written when terrain changes |

So ~44–84 MB/hour of append-only events versus ~700 MB/hour of full-state blobs: **roughly a tenth**,
and none of it duplicated — a checkpoint is what the state *is*, not a copy of everything else.

## 3. Design

**3.1 The event stream.** Two kinds of event, one log:

- **facts** — already emitted by the simulation and already folded by the inline projections. Unchanged.
- **checkpoints** — a new event, emitted **every 600 ticks** (the cadence the blob uses today, and the
  engine's existing `SnapshotIntervalSeconds` boundary), carrying for every living entity the values
  that cannot be event-sourced one change at a time: `Needs` (hunger/energy/hygiene/bladder), the
  current action and its remaining time, world position, tile and sub-tile position, and move state
  (target, from, to, progress). Batched into as few events as the transport allows — the bytes are the
  same, the row count is not.

Why a checkpoint rather than per-tick events: per-tick needs decay alone is **~1 500 rows/second, 97 %
of the store** (measured, and the reason they were taken back out of event sourcing). At checkpoint
cadence the same information is written ~30× less often and lands as *state*, not as a change log.

**3.2 The projection and the loader.** The projection folds facts and checkpoints onto documents; the
loader reads them at start and builds the ECS world. Boot order:

1. read and validate the world's spec and the **plane**, decode it (no generation — the plane is stored);
2. read the projection's current documents — genoses, households, units, memberships, units' meters,
   relationships, companies, offices, postings, properties, estates, trusts, social edges — which are
   current as of the last checkpoint;
3. build the ECS world from them and rebuild the derived indices the way restore already does;
4. resume ticking.

`WorldRestoreService` is the prototype of step 3 — it already turns `GenosDocument` / `CompanyDocument`
into entity blueprints — and is **unwired and never called**; it covers genos and company only today.
The work is to finish and wire it, not to delete it.

**3.3 Staleness at start, stated.** Volatile values load as of the last checkpoint: **up to 600 ticks
(≈30 s of simulation) behind**, and that is accepted for now — the world was not running in between, so
those values are the values it stopped at. Facts appended after the last checkpoint are applied on top
during the load, so money, employment, housing and relationships are exact where the volatile numbers
are approximate. If a tighter bound is ever wanted, the cadence is the knob, not the model.

**3.4 Coverage is the contract.** A load is only correct if **every ECS component** the world needs is
either event-sourced by a fact or carried by the checkpoint. The read models are not a save and are
not the contract: `GenosDocument` has 40 fields and carries derived display values (`Stage`, `Tenure`,
`HousingTier`, `Seniority`, `SkillTotal`) while missing wallet and savings cents, `aptitude`,
`morphotype`, `handedness`, `sex`, `temperament`, `heightPotential`, traits flags, birth linkage, the
whole move state and sub-tile position. So the enumeration is the work, it is checked against the
component types by a test that walks the types rather than files, and a component nobody lists is a
component silently lost at start.

**3.5 One database, and it is Postgres.** The events, the projection documents and the plane live in
the same Postgres database Marten already uses; the plane sits in a plain table (an opaque run payload
that nothing queries). **There is no SQLite store at all** — `simulation.db` and its second retention
story go away with the `ISnapshotStore` implementation, which becomes event-backed.

**3.6 Persistence is not on the read path.** The game client's frame path is already engine-sourced
(`GET /api/data` → `engine.GetWorldData`, plus positions, map, player/me, genos day, causes, family
genos). But five list routes read Postgres **first** — `/api/genoses`, `/api/simulation/genoses`,
`/api/simulation/status`, `/api/companies`, `/api/companies/{id}` — through
`GetAllGenosesAsync`/`GetCompanyAsync`/`GetAllCompaniesAsync`, whose first branch is
`readModelStore.TryGet…`, falling through only when the store is missing or throws. The engine's own
comment admits the staleness that creates (*"the read model's needs columns are refreshed by
`WorldSaveService.Build` every 30 s, and the browser client reads needs from the world snapshot, not
from an event"*) while the code does the opposite. P0b flips them: while a world is loaded the answer
is the world, and a route with no world says "no world" rather than serving the last saved documents.

## 4. Stream compaction is required

**PO ruling, 2026-12-06: stream compaction NEEDS to be used.** It reverses the earlier "keep the log
whole" ruling, and it is the right reversal: without it the log is the save and grows forever (~1-2 GB
a day at the current cadence); with it the log is the save and stays bounded, because folded events
become a snapshot the loader reads in their place.

**How it works, and what it needs first.**

- **Compaction folds a stream, so a stream has to be an aggregate.** Measured on the dev database
  today: **138 186 events across 138 186 distinct streams** - one event per stream, 1:1. Compacting that
  folds one event into one snapshot and deletes one event: no bound, no benefit. So **P1b must give
  events aggregate stream identities** - `genos-<networkId>`, `household-<networkId>`,
  `unit-<networkId>`, `company-<networkId>`, `world` for world-scoped facts and checkpoints - and a fold
  (aggregator) per aggregate type. That is a prerequisite, not a detail: compaction means nothing until
  streams are aggregates.
- **Marten 9.62 provides the mechanism.** `StreamCompactingExecution` fetches the events a stream would
  fold, builds the snapshot via the registered aggregator, then queues the replacement and the deletes
  in one unit of work; `RecordCompactionWatermarkOperation` stamps `mt_streams.compacted_version` as
  part of it. Per stream the result is one `Compacted<T>` snapshot plus the events appended since the
  watermark. Verify the exact surface against the version in use before implementing.
- **The snapshot replaces the history; it does not sit beside it.** Folded events are deleted, so after
  compaction a stream is its snapshot plus the events after `compacted_version` - exactly what the
  loader reads at start: snapshot, then replay the tail.

**Policy: once per in-game month.** Compaction runs at the **month boundary** - `SimulationClock`
already exposes `IsMonthBoundary(tick)` and a month is **288 000 ticks** (30 days x 9 600), which is
**about 4 real hours at 20 ticks/s**. One pass per month, per aggregate stream: fold, replace the
snapshot, delete the folded events, stamp `compacted_version`; run it as maintenance work after the
month-boundary save, not inside the tick.

What that bounds, at the measured rates: between two compactions the live log holds **480 checkpoints
(288 000 / 600) at ~330 KB, so ~158 MB**, plus the month's facts **~16 MB** - **~175 MB of live events**
per stream set, on a cycle, with **~6 MB of snapshots** beside it. Against today's ~700 MB/hour (2.8 GB
over the same four hours) that is ~16x less and, more importantly, **bounded and steady** rather than
growing without limit.

**And the price of a monthly cadence is paid at boot, not on disk:** the loader replays snapshot + tail,
so the tail can be as long as one month - ~175 MB and 480 checkpoints. Replay time therefore has to be
measured (P3) rather than assumed; if it is unacceptable the knob is the cadence, in either direction:
checkpoints more often shrinks the tail, compactions more often shrinks it the same way.

**What this costs, stated rather than implied.**

- **History is gone once folded.** A folded stream cannot be replayed from its beginning. That is the
  accepted price, and it is why the fold has to be exact.
- **A wrong fold loses state irreversibly.** The snapshot *is* the stream afterwards, so the fold is on
  the critical path of correctness, not a cache: fold, replay the tail, and the resulting world must
  match the world from before the compaction.
- **Compaction not running is the old world again.** If it stops, growth returns to ~1-2 GB a day; that
  must be a metric with an alert, not a silent cron.

**Compaction in the plane is separate and stays.** Terrain edits are journalled per chunk and baked into
a compressed record when a chunk crosses its delta threshold (the smaller of 512 entries or 20 % of the
chunk); baking keeps the journal short and is the only thing that rewrites the stored plane. P4 owns
when it runs and proves plane and journal consistent after it, with sampled chunk digests.

**Postgres maintenance** is the third, unglamorous item: the event table is append-only between
compactions and does not bloat much, but the projection/snapshot documents are rewritten every cycle and
leave dead tuples, so autovacuum thresholds (or a scheduled `VACUUM (ANALYZE)`) need setting, and P5
measures table size against logical size.

## 5. Phases

Each phase lands alone and leaves the game working.

**P0 — one database, and delete what exists.** Wipe every existing world save (`simulation.db`, the
Marten world documents, stale siblings); remove the schema-migration ladder rather than extending it;
schema 20 is **not backward compatible** and there is no migration — a world is regenerable from its
spec and seed, which is the trade the owner accepted.

**P0b — persistence off the read path.** Flip the five list routes to the engine/published snapshot; a
route with no world answers "no world" rather than documents; nothing on a request path reads Postgres.
Exit: zero document queries during a client session, and the observatory still live because it reads
the same engine the game client does.

**P1 — the plane is stored, not rebuilt.** The plane payload in the blob (run encoding reused from the
chunk wire protocol, chunk-local, one SHA-256 over it), required, written once per world identity and
on terrain change. Boot decodes it instead of generating. Exit: measured boot time on a world whose
plane is stored, against the same world's 3 m 59 s today; a plane that fails its digest or dimensions
refuses the save with the failing check named (no silent repair).

**P1b — checkpoints, and the loader.** Emit the 600-tick checkpoint event with the volatile components,
fold it onto the projection alongside the facts, complete the component enumeration (§3.4) and the
loader (`WorldRestoreService`) so start reads plane + projection and builds the world. Exit: a restart
loses nothing but ≤600 ticks of volatile values; the component list is checked against the ECS
component types by a test; the loader builds the world from a projection with no per-entity blob
parsing.

**P2 — the blob stops being a world copy.** Entity collections leave the save schema; the blob carries
the plane plus the small non-entity state that is not derivable (spec, seed, option bags, tick, chunk
store and journal, metric histories — ~15–40 KB today). Exit: a save is kilobytes plus the plane
reference, not 5.87 MB.

**P3 - stream compaction, once per in-game month.** Aggregate-shaped streams and a fold per aggregate
type (landed with P1b if that is cleaner), and one compaction pass per aggregate at the **month
boundary** (`IsMonthBoundary`), after the month's save and off the tick thread: fold, replace the
snapshot, delete the folded events, stamp `compacted_version`. Exit: the live log is bounded by one
month of events (~175 MB at today's rates) and measured across two month boundaries; **the loader's
replay of a full-month tail is timed**; a restart from snapshot + tail reproduces the pre-compaction
world; and compaction's health is a metric, not a silent cron.

**P4 — the plane's own compaction and Postgres maintenance.** (a) Chunk-store baking: state when the
stored plane is rewritten and how plane and journal are proved consistent after it, evidenced by
sampled chunk digests after an edit-heavy run. (b) Postgres maintenance: set and document the
autovacuum/VACUUM policy for the snapshot and projection documents, which are rewritten every checkpoint
cycle.

**P5 — measure and record.** Boot time before/after at 16 000², encoded plane size, decode memory,
checkpoint payload size, log growth per hour, and projection table size against logical size (the
bloat from rewriting document rows at checkpoint cadence).

## 6. Acceptance

- **Boot is a load, not a render.** A restart reaches `Now listening` in seconds against today's 3 m 59 s,
  measured on the same world, with `hasMap:true` and the same `specHash`.
- **The world comes back from events.** After a restart, genoses, households, employment, housing,
  relationships and money match where they stopped; volatile values match the last checkpoint, within
  the ≤600-tick bound, stated not implied.
- **No entity is persisted as a record.** The save carries events and the plane; no table or document is
  the authoritative copy of an entity, and deleting the projection and re-folding the log must produce
  the same world.
- **Coverage is checked, not remembered.** A test walks the ECS component types and fails when one is
  neither event-sourced nor in the checkpoint payload.
- **Persistence is not on the read path.** Zero document queries during a client session; a route with
  no world answers "no world".
- **A bad plane never becomes terrain.** Missing, wrong digest, wrong dimensions or wrong identity →
  refused, with the failing check named.
- **The log is bounded by the month, and measured.** Steady state is one snapshot per aggregate (~6 MB)
  plus at most one in-game month of live events (~175 MB: 480 checkpoints + ~16 MB of facts at today's
  rates), measured as table sizes across two month boundaries - not asserted, and not a number that
  depends on compaction "usually" running.
- **A month-long tail still loads.** The loader replays up to 288 000 ticks of events on a cold start;
  that timing is measured in P3, because a compacted store that takes minutes to replay has moved the
  boot cost rather than removed it.
- **Compaction is where it is needed and nowhere else.** Chunk baking keeps the journal short and the
  plane consistent; Postgres maintenance keeps the projection tables honest; and nothing deletes an
  event.

## 7. Risks, stated so they can be argued with

- **Compaction is a state operation, not a cache eviction.** The folded snapshot *is* the stream
  afterwards; a wrong fold destroys history irreversibly. It must be proven by fold-then-replay-tail
  against the pre-compaction world before it is switched on.
- **Compaction silently not running is the old world again.** If it stops, growth returns to ~1-2 GB a
  day and the replay tail grows without limit; that must be a metric with an alert.
- **A monthly cadence means a long tail, and a long tail is boot time.** The four hours between
  compactions bound the disk and *unbound* the replay. Both numbers are measured before the cadence is
  called settled.
- **Streams must be aggregates before this means anything.** Today the store is 138 186 events across
  138 186 streams, 1:1. Compaction on that shape is a no-op with extra writes.
- **Staleness at start is real.** ≤600 ticks of volatile values, by design. If a player can notice it,
  the cadence is the knob; do not let it become an unstated surprise.
- **Coverage is the failure mode that hides.** A component missing from both facts and checkpoints does
  not throw — the entity simply comes back with a default. The type-walking test is the only guard.
- **Checkpoint bytes are the new floor.** ~330 KB every 30 s ≈ 40 MB/hour is inherent to persisting
  volatile values at all; it is a tenth of today's blobs, not zero.
- **Two paths during the changeover.** Until P1b lands, the blob path still exists; every phase must
  leave exactly one authoritative source for state, and the PR must say which one it leaves.
- **Removing the document fallback removes a fallback.** The five flipped routes lose "answers even with
  no world"; that property is what made a stale world look live, so losing it is the point — and it must
  fail as "no world", not as an empty list.

## 8. Deliberately out of scope

- **A whole-map digest-equality gate.** Cut by the owner; evidence is measured boot time plus sampled
  chunk digests.
- **Archive partitions / cold-storage archiving** - compaction deletes folded events; it does not
  move them elsewhere. Keeping an archive is a separate decision nobody has asked for.
- **Folding across aggregates** (one snapshot for many entities) - the snapshot is per stream, by the
  mechanism's own shape.
- **Changing generation, the band geometry, the chunk wire protocol, or the client.**
- **Event-sourcing per-tick values.** They are checkpoints, by ruling, not events.

## 9. References

- `docs/decisions/2026-12-05-dense-tile-plane.md` — the world is one dense plane; the numbers behind it.
- `docs/tickets/0006-bulk-map-generation-at-creation.md` — the work this follows, and §12's follow-up.
- `docs/tickets/0003-snapshot-store-grows-without-bound.md` — the store this replaces.
- `docs/plans/world-creation-performance.md` — the measurements that ended the lazy path.
