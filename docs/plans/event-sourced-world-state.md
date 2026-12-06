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

## 4. The log is kept whole — and compaction is still in scope

**PO ruling: keep the log whole. No folding, no archive-and-delete, no pruning of events.** The events
are the save, so every event that was ever appended stays readable; the worst case for retention is the
disk, never a world that cannot be rebuilt.

That is a measured commitment, not a hope. With the checkpoints of §3.1 the log grows at roughly
**44–84 MB/hour**, i.e. **~1–2 GB/day** and tens of GB per month, of which the checkpoint payload is the
larger half. Two consequences follow, and they are stated here so nobody meets them as surprises:

- the **cadence is the knob**, not retention: if that growth is too fast, the checkpoint interval moves
  (600 ticks today) and every checkpoint shrinks proportionally — the model does not change;
- **Marten's stream compaction is available and deliberately unused.** Marten 9.62 compacts a stream by
  folding its events into one `Compacted<T>` snapshot, deleting the folded events and stamping
  `mt_streams.compacted_version` (`StreamCompactingExecution`, `RecordCompactionWatermarkOperation`).
  That is exactly the "fold" this ruling declines, and it is recorded here so the decision can be
  revisited in one place rather than rediscovered — if growth ever forces it, that is the mechanism,
  and the cost is that state then comes only from the folded snapshot.

**Compaction stays in the plan, in the three senses that still apply:**

1. **Chunk-store / plane compaction** — the world's edits are journalled per chunk and baked into a
   compressed record when a chunk crosses its delta threshold (the existing rule: the smaller of 512
   entries or 20 % of the chunk). Baking is what keeps the journal short and the plane rewritable; it is
   the only thing that rewrites the stored plane, and P4 owns when it runs and how plane and journal are
   proved consistent after it (sampled chunk digests after an edit-heavy run).
2. **Postgres maintenance.** The event table is append-only, so it grows but does not bloat. The
   projection documents are the opposite: ~10 000 rows rewritten every checkpoint cycle leave dead
   tuples, so the tables can sit at a multiple of their logical size until autovacuum reclaims them.
   That is a policy to set (autovacuum thresholds for these tables, or a scheduled `VACUUM (ANALYZE)`),
   and P5 measures table size against logical size rather than assuming it.
3. **Nothing else.** No event pruning, no archive partitions, no folded snapshots — per the ruling.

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

**P3 — keep the log whole, and measure it.** No pruning logic ships. Measure the log's growth over a
long run (events/hour, bytes/hour, bytes/day) and confirm the checkpoint cadence still makes sense
against it. Exit: measured growth recorded in this plan, the cadence justified by the number, and no
code that deletes an event.

**P4 — compaction, in the senses that apply.** (a) Chunk-store baking: state when the stored plane is
rewritten and how plane and journal are proved consistent after it, evidenced by sampled chunk digests
after an edit-heavy run. (b) Postgres maintenance: set and document the autovacuum/VACUUM policy for
the projection documents, which are rewritten every checkpoint cycle. No event pruning and no folded
snapshots — those are declined by ruling in §4.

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
- **Growth is a tenth, and measured.** Log growth per hour and the plane's size are measured against
  today's ~700 MB/hour of blobs, and the commitment to keep the log whole is stated with the number it
  implies (~1–2 GB/day) rather than as a preference.
- **Compaction is where it is needed and nowhere else.** Chunk baking keeps the journal short and the
  plane consistent; Postgres maintenance keeps the projection tables honest; and nothing deletes an
  event.

## 7. Risks, stated so they can be argued with

- **Keeping the log whole means it only grows.** ~1–2 GB/day at the current cadence, forever, with the
  checkpoint payload as the larger half. The lever is the cadence, not retention, and the disk number
  must be stated to whoever runs this in production rather than discovered by them.
- **If growth ever forces a fold, it is a state decision.** Marten's stream compaction (§4) folds a
  stream into one snapshot and deletes the folded events; after that, state comes from the snapshot and
  full replay is gone. Recorded, declined, and revisitable in one place.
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
- **Folding, archiving or pruning the log** — declined by ruling (§4); no code may delete an event.
- **Marten stream compaction** — available, recorded, unused.
- **Changing generation, the band geometry, the chunk wire protocol, or the client.**
- **Event-sourcing per-tick values.** They are checkpoints, by ruling, not events.

## 9. References

- `docs/decisions/2026-12-05-dense-tile-plane.md` — the world is one dense plane; the numbers behind it.
- `docs/tickets/0006-bulk-map-generation-at-creation.md` — the work this follows, and §12's follow-up.
- `docs/tickets/0003-snapshot-store-grows-without-bound.md` — the store this replaces.
- `docs/plans/world-creation-performance.md` — the measurements that ended the lazy path.
