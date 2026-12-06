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

**Correction, 2026-12-06, after P1b (measured):** the checkpoint figure below counts the **genos volatile
state only** (needs, action, position, move). It is not the whole entity state. Only genoses and companies
have documents that can carry entity state today, and no fact or checkpoint carries wallet, savings,
traits, birth linkage or employment; the other 13 entity types have none at all. Those families are the
bulk of the 5.87 MB blob, so **a checkpoint that carried them would be the blob** - the same ~700 MB/h,
with ~2.8 GB of monthly events to replay at boot instead of decoding one snapshot. The plan's saving is
real only once **facts** carry that state, which is why the PO ruled on 2026-12-06: **event-source the 13
types** (and the genos residuals), one family per PR. Until then the blob remains the entity save and P2
stays blocked.

**Correction, after P1d (households, measured):** the family is **0.58 MB of the 5.87 MB** (`households`
0.490 MB / 1 309 records, `householdMembers` 0.094 MB / 1 469 records) and it now loads from
`HouseholdDocument` alone. It needed **four new facts**, not one per residual: the household's state is mostly
stated already (`tenancy_started`, `rent_paid` / `rent_missed`, `tenant_evicted`, `household_member_joined` /
`left`, `household_head_changed`), and what was missing is what no fact ever named — a lease's annual
re-pricing, the month-to-month rent-burden counter, a role change inside a household, and an estate clearing a
household's arrears. Where an amount could not be a delta, the fact that changed it now carries the
**after-value**, because a household settles its bills out of *pooled* cash and no replay of the inputs
reproduces what a household with several wallets actually had left.

**Correction, after P1e (housing, measured):** the family is **0.72 MB of the 5.87 MB** (`housingUnits`
0.456 MB / 1 970 records, `householdMeters` 0.263 MB / 1 309 records, `properties` inside the 0.011 MB the
45 remaining keys share) and it now loads from `PropertyDocument`, `HousingUnitDocument` and
`HouseholdMeterDocument` alone. It needed **three new facts**, not one per residual: a unit's creation (the
property's unit count cannot name the unit ids the network-id registry assigned), a unit's **monthly
condition** (`HousingCostPolicy.ConditionDecayPerMonth` is a monthly move, and a repair and an admin condition
edit are indistinguishable in the property's own fact), and the arrival reserve's marks. The property's
condition folds from the after-value `maintenance_paid` / `maintenance_skipped` already fire monthly, the
meter's usage from a monthly reading, and **nothing in this family goes into the 600-tick checkpoint**: a
monthly condition in a 600-tick payload would be up to 600 ticks stale while the fact that moved it is exact,
and a checkpoint row per unit per 30 s is the write the plan already ruled out (§3.1). `IsVacant`,
`OccupantCount` and `Property.UnitCount` are **not** persisted at all — they are membership functions of the
household facts, and `HousingRegistry.Rebuild` already recomputes all three on every restore.

**Correction, after P1f (relationships and the social graph, measured):** the relationship family is **0.269 MB of
the 5.87 MB** (`relationships`, 2 032 records) and it now loads from `RelationshipDocument` alone; the
player-keyed social state (edges, requests, settings, restrictions) sits inside the 0.011 MB the small keys
share and loads from the player, request and restriction documents. **No fact had to be emitted for the
relationships**: `relationship_formed` already covers creation *and* the Partner → ExPartner change (the engine
fires it from `EdgeChanged` too), and `relationship_ended` is already emitted by every removal path
(`RemoveEdge`, `RemoveEdgesForGenos` at a death, the estate cleanup). **What the document was missing was
nothing**, and that is the finding worth recording: the ambiguity that looks like a missing column — a live
`ExPartner` edge and a removed edge both carrying an ended tick — belongs to the *snapshot*, whose capture gave the
live edge its since-tick there. The document's `EndedTick` is written only by `relationship_ended`, so it already
says whether the edge is still there. The social graph needed
**seven facts** because nothing stated any of its transitions: an edge formed, an edge removed, a request
created, a request answered, a setting changed, a restriction applied and a restriction lifted. Two transitions
are **derived on purpose** rather than emitted — a request's expiry and a restriction's lapse are comparisons
against a deadline the document carries (`ExpiresTick`, `UntilTick`), not decisions, and the same comparison
runs at load. The social family is **player-keyed, not entity-keyed** (no ECS component, no network id), which is
why nothing was persisted for it as an entity and why the aggregates are `player-<playerId>` streams. The
attraction model version is **settings, not entity state**, and stays a world-scoped snapshot field.

**Correction, after P1g (companies, offices, postings, applications and loans, measured):** the family **cannot be
sized from the world this program has been measured against**, because that world has **none of it** — the dev
store carries **0 `mt_doc_companydocument` rows**, and of its **146 470 events across 54 streams** not one is a
company-family fact (no `company_created`, no `office_created`, no `job_posting_opened`, no `employee_hired`, no
`loan_issued`, no `ledger_entry_recorded`, no `wages_paid`). That is ticket 0001's measured world, the one whose
save log read `2500 genoses, 0 companies`: `EnsureCompanies` could not site an office, so the whole family —
companies, their headquarters, their postings, their applications, their loans — is **0 records and 0 bytes** of
the 5.87 MB, and a zero-record family is not a representative size. In a healthy world the record count follows the
seat arithmetic in `PopulationGenerator.EnsureCompanies` (≤10 seats per company, ≥4, one office and one posting per
company), so a product-population world's family is **on the order of 10^2 companies plus one office, one posting
and a handful of applications each** — small in records, and heavy only in what it folds: the account is a fold of
`ledger_entry_recorded` legs, which is the log's largest single event type in any world that has money moving. The
family now loads from `CompanyDocument`, `OfficeDocument`, `JobPostingDocument`, `JobApplicationDocument` and
`LoanDocument` alone. **The account is the phase's finding**: a company's cash folds from ledger legs (so it was
already event-sourced and nothing said so), but its *cycle* figures are not additions — `CorporateTaxSystem` rolls
last-cycle ← this-cycle and zeroes the counters, and `CompanySolvencySystem` recomputes the solvency state, the
arrears-cycle count and the insolvency-cycle count every pay cycle — so the two facts that perform those moves now
state their **after-values** (`corporate_tax_assessed`, and the new `company_solvency_assessed`), while the counters
that are genuine accumulations stay deltas from the facts that carry the amount. The solvency state machine emitted
**nothing at all** before this phase beyond the restructure and liquidation it occasionally performed: a company
could go Tight and back, or sit Insolvent for cycles, and leave no trace in the log. Two identity decisions were made
rather than assumed: an **application** gets its own document keyed by a Guid minted at creation — not by its (applicant,
posting) pair, because a rejected applicant may apply to the same posting again and the world can hold two
applications for one pair, and not as a list on the company's or the posting's, because it moves on its own (a filled
posting rejects the rest one by one, and the retention sweep drops them oldest-first); and a **loan** gets its own
document keyed by `LoanId`, because `LoanBook` mints an identity and every loan fact carries it. Three values are
**derived on purpose** — an office's `SeatsUsed` (= its employees + its postings' open seats, which is exactly
`OfficeSeatAccounting.UsedSeats`), a posting's `IsClosed` (= `OpenSeats == 0`, the test every use site makes and the
condition every writer sets the flag in), and the `OpenPosition` entities (one per open seat, which is what the restore
already created from the count). A posting's `OpenSeats` is **not** carried either: it is a maintained counter with six
writers, so every one of them now states its movement (`job_seat_reserved` / `job_seat_released`, "the open-seat count
moved by N") and the count is its fold. `PendingRevenue` is company-scoped and **stays in the snapshot**, stated: it is
a transient buffer of consumer demand that the revenue pass empties every pay cycle, and a fact per purchase would
state something the next cycle deletes. The blob's `companies`, `offices`, `postings`, `applications` and `loans` are
still **written** and no longer **read** at load.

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

**3.4 Coverage is the contract, and the loader enforces it.** A load is only correct if **every ECS
component** the world needs is either event-sourced by a fact or carried by the checkpoint. The read
models are not the contract: `GenosDocument` has 40 fields and carries derived display values
(`Stage`, `Tenure`, `HousingTier`, `Seniority`, `SkillTotal`) while missing wallet and savings cents,
`aptitude`, `morphotype`, `handedness`, `sex`, `temperament`, `heightPotential`, traits flags, birth
linkage, the whole move state and sub-tile position.

The enumeration lives in the loader, beside the code that reads it: each entity type declares the
components it must produce, and a load that cannot produce one **fails loudly, naming the component and
the entity**, instead of assembling an entity with a default. That is a runtime guard exercised by a
real start, not a test — which matters, because the owner tests by hand and an entity that silently
comes back with default needs is exactly the failure nobody would notice.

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
from an event"*) while the code does the opposite. P0b flips them: **a request never consults Postgres** - the
world answers every query, and a route with no world says "no world" rather than serving the last saved
documents. Two things that are **not** part of this rule: the **write side keeps writing** Marten every
tick (facts, inline projections, the volatile-column flush, the outbox) - nothing about persistence
being off the read path changes what is persisted; and **the loader is exempt by design** - reading
snapshots and documents at start, restart or recovery is exactly what persistence is for.

## 4. Stream compaction is required

**PO ruling, 2026-12-06: stream compaction NEEDS to be used.** It reverses the earlier "keep the log
whole" ruling, and it is the right reversal: without it the log is the save and grows forever (~1-2 GB
a day at the current cadence); with it the log is the save and stays bounded, because folded events
become a snapshot the loader reads in their place.

**4.0a The streams with no document, and the ruling that retires them (measured and decided
2026-12-06).** Before P1b the writer derived a stream id from the CLR event type (`genelife:mt_stream:` +
the type's full name, hashed), so a store carries one stream per event type. Measured on the dev store at
`c657f31`: **54 streams, 146 470 events**, the top one alone `rent_paid` at 110 251. They have no document,
because no projection document is keyed by an event type.

**PO ruling, 2026-12-06: the 54 legacy per-event-type streams are retired once.** The reason is the one this
plan's own design supplies: **nothing reads a stream.** The loader reads documents, the projections are
inline, no stream is reconstituted, and the derived state those 54 held has been in aggregate documents since
P1b — so retiring them removes history nobody can load, and no world needs them replayed to load. They are
**not** retired by a one-off script or a migration: they retire through the P3 pass, in the same
watermark-and-delete shape as every other stream, because the pass must also be correct on a store where
they are already gone and on a fresh world where there are none.

**What this section now says about document-less streams.** A stream with no document is no longer an
`unattributed` bucket that is counted, warned about every pass and kept forever. There are exactly two
kinds, and both are retired:

- **the pre-P1b per-type streams**, recognised by identity — `AggregateStreams.IdFor` of an event type's full
  name *is* the old derivation, and no route produces such an id any more (`AggregateStreams.KeyFor` maps
  every persisted event to an aggregate key), so nothing can append to one;
- **the stream of an aggregate whose document its own terminal fact deleted** (`genos_deleted`,
  `household_dissolved`, `company_deleted`, `trust_released`; the projections delete those documents with the
  entity), which is retirable once a whole pass goes by without its version moving — the pass's proof that
  nothing appends to it.

The pass still refuses one thing and says so: a stream with no document whose version **did** move since the
previous pass. That is not an expected state — something is writing history that no document folds — and it
is the only case the `N stream(s) with no document still receiving events` warning can now report. The
`world` stream is separate and unchanged: it is retired only up to the checkpoint every living genos document
has folded.

**What one pass may cost.** A pass retires at most **50 000** events of document-less history and leaves the
rest for the next pass, reporting what it left as a backlog in its own line — the dev store's 146 470 take
three passes, and its largest stream is folded over three rather than in one transaction. Document-backed
streams need no budget: the month they cover is the bound.

So the honest statement of what P3 buys, after this ruling: **the log is bounded for events appended to
aggregate streams from P1b onward, from the first tick of a fresh world, and the pre-P1b history is retired
by the same pass, once, within a bounded number of passes.** Nothing is left permanently outside the pass.

**4.0 The existing event-store maintenance service is DELETED.**

Found while implementing P0, then ruled on: `Genelife.Infrastructure/Persistence/EventStoreMaintenanceService.cs`
(from #180, enabled by default, sweeping every five minutes) does two jobs - a growth guard that warns past
`MaxEventsPerMinute` (20 000) or `MaxEvents` (10 000 000), written after the store reached **47 GB / 90M
rows**; and **age-based retention that deletes events older than `RetentionDays` (7)** in bounded batches,
then deletes the streams left empty.

Under "events are the save" that second job is **silent world-state loss** - deleting an event older than
seven days deletes state, and a stream whose events are gone cannot be loaded. **PO ruling, 2026-12-06:
the service is deleted**, not reconciled: with it go `EventStoreMaintenanceOptions`,
`EventStoreGrowthGuard`, the `EventStoreMaintenance` section in `appsettings.json` and the DI registration.

What that leaves, and why nothing is lost by deleting it:

- **the alarm it provided is replaced by compaction's own health.** §4 already requires compaction to be a
  metric with an alert, because "compaction not running" is the failure that makes the log grow again.
  That is the same signal the growth guard gave, tied to the thing that actually bounds the log;
- **the 7-day delete is gone before it can delete a save** - no window in which a world loses state
  because a sweep ran;
- **nothing depends on its correctness.** Its own doc comment says so: the projections are inline, no
  stream is ever reconstituted, and an unreachable database only logs and retries.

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
so the tail can be as long as one month — ~175 MB and 480 checkpoints. That is the trade of this ruling,
stated so it is a decision rather than a surprise; the knob, if it ever needs turning, is the cadence in
either direction — checkpoints more often shrink the tail, compactions more often shrink it the same way.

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
leave dead tuples, so autovacuum thresholds (or a scheduled `VACUUM (ANALYZE)`) need setting. **That is now
set for the two tables this application owns** — §5, P4 (3): per-table thresholds on `snapshots` and
`map_planes`, applied at startup. The projection documents are Marten's tables, which no statement of ours may
touch, and the autovacuum GUCs cannot be set at database level either, so they keep the server default unless the
server itself is started with those GUCs — §5, P4 (3) names the flags, and the repo's `docker-compose.yml` now
passes them for the dev compose store.

## 5. Phases

Each phase lands alone and leaves the game working.

**P0 — one database, and delete what exists.** Wipe every existing world save (`simulation.db`, the
Marten world documents, stale siblings); remove the schema-migration ladder rather than extending it;
schema 20 is **not backward compatible** and there is no migration — a world is regenerable from its
spec and seed, which is the trade the owner accepted.

**P0c — delete the event-store maintenance service.** `EventStoreMaintenanceService`,
`EventStoreMaintenanceOptions`, `EventStoreGrowthGuard`, the `EventStoreMaintenance` config section and
its DI registration (§4.0). Exit: no code deletes an event for age; compaction's health metric is the
alarm that replaces the growth guard.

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
fold it and the facts onto the projection, give events aggregate stream identities, complete the
component enumeration (§3.4) and the loader (`WorldRestoreService`, which covers genos and company only
today) so start reads plane + snapshot + tail and builds the world. Exit: the server starts on a
compacted store, the client connects, and the game does not crash; a load that cannot produce a
component names it.

**P1c — the genos residuals.** Wallet and savings, traits and appearance, birth linkage, lifecycle and
employment: each is either projected from a fact that already exists (ledger transfers, `genos_created`,
hiring) or needs one emitted. After this, a genos loads from its document and the checkpoint alone; the
snapshot stops carrying genos state. This family is first because genoses are 4.13 MB of the 5.87 MB.

**P1d — households and their members.** `Household`, `HouseholdMember` and `Residence` load from
`HouseholdDocument` alone: identity and head from `household_formed` / `household_head_changed` /
`household_member_joined`, the tenancy from `tenancy_started` / `household_relocated` / `household_moved` /
`tenant_evicted` / `household_homeless`, the arrears and the notice ladder from the rent and utility facts,
and the membership edges from a member list folded out of `household_member_joined` / `household_member_left`
/ `child_born` / `household_member_role_changed`. Four facts are new because nothing stated their transition —
`household_rent_adjusted` (the annual market re-pricing of a lease), `household_overburden_recorded` (the
month-to-month rent-burden counter), `household_member_role_changed` (an adult child becoming a `Relative`)
and `household_arrears_settled` (an estate paying a household's arrears) — and four existing facts carry the
after-value of the money a pooled-cash settlement leaves behind (`rent_paid.ArrearsCents`,
`utility_bill_paid.ArrearsCents`, `tenant_evicted.DebtCents`, `player_arrears_paid`'s rent/utility split)
plus `tenancy_started.ResetArrears`. Households and memberships the generator, the birth path, the immigrant
path, guardianship, death, merge and split create or move now emit the facts the fold needs; before this a
generated household existed only in the ECS world and in the blob. `HouseholdMeter` and the unit's rent tier
stay the housing-unit family's (P1e), and the blob's `households` / `householdMembers` collections are still
written and no longer read at load.

**P1d…P1n — the other entity families, one PR each.** Households and their members; housing units,
meters and properties; relationships and the social edges; companies, offices, postings, applications and
loans; estates, trusts, pregnancies and guardianship. For each: the facts that state its transitions, the
projection that materialises it, the loader that reads it, and the coverage entry that refuses when it
cannot be produced. One family per PR, each landing with the blob still authoritative for the rest.

**P1e — housing units, properties and household meters.** `HousingUnit`, `Property`, `HouseholdMeter` and the
`HeldForArrival` marker load from `HousingUnitDocument`, `PropertyDocument` and `HouseholdMeterDocument`
alone: the unit's identity, siting, tier, capacity, rent, condition, price, owner and condemnation from
`housing_unit_built` / `housing_unit_updated` / `unit_condition_assessed` / `unit_condemned` /
`home_purchased` / `home_sold` / `units_held_for_arrival`, the property's from `property_created` /
`property_updated` / `maintenance_paid` / `maintenance_skipped`, and the meter's from `utility_meter_read`
and the utility facts that move its money. Three facts are new because nothing stated their transition —
`housing_unit_built` (a unit's creation, and the ids a property's count cannot name), `unit_condition_assessed`
(a unit's condition and condemnation after the monthly pass, a repair, or an eviction's damage) and
`units_held_for_arrival` (the reserve's marks) — plus `utility_meter_read` for the meter's monthly reading; two
existing facts are extended (`property_created` states the owner, condition, neighbourhood and upkeep creation
gave the property, and `maintenance_paid` / `maintenance_skipped` state the property's condition after the
pass). The generator, the admin repository and the construction-completion path now emit the facts the fold
needs — before this a generated unit existed only in the ECS world and the blob, and a generated property's
fact named no owner. `HouseholdMeter` is **per household**, where the component already lives. This is the
half P1d deliberately left refusing — the unit's rent tier and the meter — and after P1e neither refuses.
`UtilityNetwork` and the city-level utility state stay in the snapshot: they are world-scoped, not per entity.
The blob's `properties`, `housingUnits` and `householdMeters` are still written and no longer read at load.

**P1f — relationships and the social graph.** Every live `Relationship` edge loads from `RelationshipDocument`
(identity, both endpoints, kind, source, since-tick) and the `RelationshipIndex` is rebuilt from the loaded
components exactly as before. The player-keyed social state loads from documents too: each player's edges and the
three privacy settings ride on that player's `PlayerDocument` (its identity *is* the player id, and an edge has no
id of its own), while a friend request and a moderation restriction get their own documents because each carries a
Guid identity and a lifetime it is resolved by. The facts are `social_edge_formed` / `social_edge_removed` (one per
directed edge, so a mirrored friendship states both directions), `social_request_created` /
`social_request_answered`, `social_settings_changed` (after-values), and `social_restriction_applied` /
`social_restriction_lifted`; expiry of both a request and a restriction is **derived** from the deadline the
document carries. Nothing new was needed for relationships. The social decisions are made on HTTP request threads
while the outbound event channel is single-writer, so they reach the store through a small sink the tick drains —
the same shape the queued and admin commands already have. The blob's `relationships`, `socialEdges`,
`socialRequests`, `socialSettings` and `socialRestrictions` are still written and no longer read at load. Chat,
report and moderation-action documents are **not** in this family: they are their own retention question and stay
where they are.

**P1g — companies, offices, postings, applications and loans.** The family loads from `CompanyDocument`,
`OfficeDocument`, `JobPostingDocument`, `JobApplicationDocument` and `LoanDocument` alone. The company's account was
half event-sourced already and nobody had said so: **the cash is a fold of `ledger_entry_recorded` legs**
(`CompanyAccountService` is the single mutation point and writes a ledger entry for every debit and credit, and
`FinanceLedger.Sink` emits it), with the seeded capital stated by `company_created` because its leg is written before
the company exists. The *cycle* figures are the other half and are of two kinds: the accumulations fold as deltas from
the facts that carry the amount (`company_revenue_booked` / `company_revenue_settled`, `payroll_cycle_completed`,
`wages_paid`, `office_cost_charged`, `loan_payment_made`, `payroll_shortfall` / `wage_arrears_settled`), and the two
that **recompute** — the pay cycle's roll (`corporate_tax_assessed`) and the solvency state machine — state their
after-values. `company_solvency_assessed` is new because that state machine emitted nothing: a company could go Tight,
Arrears, Insolvent and back without leaving a trace. New facts: `job_application_submitted` / `_resolved` / `_removed`
(an application had no fact at all — it is created by a tick-time decision, resolved by a hire or a rejection and
destroyed by the retention sweep, none of which was stated), `job_posting_salary_adjusted` (nothing stated a posting's
salary change), `company_solvency_assessed`, `company_revenue_settled` (the revenue half of a settlement whose ledger
leg the payer already wrote). Extended: `company_created` (opening balance and tick), `corporate_tax_assessed` (the
roll's after-values), `job_posting_opened` (skill mask and posted tick), `job_posting_closed` (`Removed`, because the
one fact names both "filled its last seat" and "destroyed"), `job_seat_reserved` / `job_seat_released` (seat total
after a resize), `loan_issued` (term) and `loan_payment_made` (cycles remaining). Existing facts that existed but were
never emitted now are: `office_created` from the headquarters `CompanyRepository.Add` creates, `office_closed` from a
restructure and a liquidation, `company_deleted` from a deletion, and the seat movements of every hire, reservation,
resignation and the generator's pre-hire pass. **Derived on purpose:** `Office.SeatsUsed` (its employees + its
postings' open seats — exactly `OfficeSeatAccounting.UsedSeats`), `JobPosting.IsClosed` (`OpenSeats == 0`),
`OpenPosition` (one per open seat) and `CompanyAccount.Balance` (the ledger fold). A world saved before this family
refuses by name, the P0 trade every phase makes, and it refuses one more thing: a `CompanyDocument` with no account,
which is a row the world save wrote rather than the fold. The blob's `companies`, `offices`, `postings`, `applications`
and `loans` are still written and no longer read; `PendingRevenue` stays in the snapshot as a stated P2 debt.

**Correction, after P1n (estates, trusts, pregnancies, guardianship and state care — the last family, measured):** the
family is **0.030 MB of the 5.87 MB** (`estateQueue` + `trusts`, plus `pregnancies`, `stateCare`, `familyInvitations` and
`playerProfiles` inside the 0.011 MB the small keys share) and it now loads from `PregnancyDocument`, `TrustDocument`,
`StateCareDocument`, `FamilyInvitationDocument`, `EstateDocument` and the players' own `PlayerDocument`s alone. It is the
smallest family and it still had the most to say, because it is where the blob held **history** next to state:

- **A trust's balance was already event-sourced and nobody had said so.** `TrustService` is the single writer of
  `TrustAccount.Balance` and it writes a ledger entry for every movement, so the balance is a fold of the legs the trust
  is a party to — the same finding P1g made for a company's cash. The old coverage entry's claim that "the balance
  accrues per tick" was simply wrong. Split at the trust's own creation, the way `company_created`'s opening balance
  already is: the deposit's leg is written *before* the trust exists, so `trust_opened` states the opening balance, and
  each `TrustRelease` leg subtracts.
- **`pregnancy_progressed` stated a risk and nothing else.** `PregnancyService.RecordCare` writes the care money, the
  months, the missed months and the complications and no fact carried any of them, so five document columns had no
  writer at all. The month's fact now carries their **after-values**, and it is emitted *before* the loss roll so a
  pregnancy's final month still states the care it was given. `pregnancy_started` gained `HealthAtConception` (read from
  the parent once, at conception, and restated by nothing). `ReadyToBirth` is **derived on purpose** from `DueTick` —
  the comparison `PregnancySystem` sets it with is the one `BirthSystem` births on — and `ChildrenExpected` is one at
  every creation site and moves nowhere.
- **The estate queue is not a per-tick transient.** `DeathProcessingSystem` queues a request and
  `EstateSettlementSystem` settles it on a **monthly** cadence, so a death's estate waits up to a month and a save can
  catch it waiting — which is why the queue's contents had to be stated rather than dropped. `estate_settlement_requested`
  carried only the genos and the tick; it now carries the whole `EstateRequest` (household, unit, owned unit, name, age,
  cause, both arrears in cents, the heir list), because none of it is derivable at load: `HeirResolver` runs after the
  partnerships have ended, and the arrears are read once, at the death, as the estate's debts.
- **Two facts were ambiguous or absent.** `player_invited` is emitted both for the `FamilyInvitation` *entity* and for
  the player-keyed `PlayerRelationshipInvitation` that has no entity at all, so it now carries the entity's network id
  and the fold writes a document only for the non-zero one. And a trust's guardian pointer's replacement after a
  guardian's death emitted **nothing** (`trust_guardian_reassigned` is new), so a reloaded trust pointed at a dead genos.
- **`StateCare` is the child's component and `MonthlyCostCents` is a stated decision, not a policy read:** it is
  `GuardianshipOptions.StateCareMonthlyCost` at the moment of the placement, and reading the option at load would
  silently reprice every existing placement when the setting changed. `GuardianshipOptions` and `InheritanceOptions` are
  **settings, not entity state**, and stay world-scoped snapshot fields.
- **`PersistedPlayerProfile` folded into `PlayerDocument`**: it was a second row per player keyed by the player id, which
  is exactly that document's identity (P1f's argument made again). Two of its columns hold findings rather than values:
  `LastSequence` is written by **nothing** (always 0), and `LastGenosTraits` is derived from the last life's
  `GenosDocument` instead of stored twice.
- **The mortality log is world-scoped history and stays in the snapshot, for a reason that contradicts the obvious
  reading:** not entity state, not a per-entity document, every field restated by `genos_died` — but it **is** read at
  load (the population metrics' ages at death and cause counts, `/api/simulation/lifecycle`), so P2 cannot drop it
  until those readers fold the death facts.

**The P2 readiness statement, as measured after P1n** — the blob's **written-but-not-read** entity collections are now
`genoses` (P1c), `households` + `householdMembers` (P1d), `properties` + `housingUnits` + `householdMeters` (P1e),
`relationships` + `socialEdges` + `socialRequests` + `socialSettings` + `socialRestrictions` (P1f), `companies` +
`offices` + `postings` + `applications` + `loans` (P1g), and `pregnancies` + `trusts` + `stateCare` + `estateQueue` +
`playerProfiles` + `familyInvitations` (P1n). **Still read at load, and therefore still blocking P2**, with the reason:
`mortalityLog` (world-scoped history the population metrics read), `pendingRevenue` (P1g's stated per-company buffer),
`playerLives` and `playerRelationshipInvitations` (player-keyed state no document carries), `nutrition` and
`storeInventories` (per-genos and per-store component state — **never claimed by any P1 phase**), `schools` (the
education family's entity — never claimed) and `constructionProjects` (the housing-development family — named and left
by P1e), `utilityNetworks` and `serviceLinks` (the city's and its buildings' utility state, world-scoped by P1e's
ruling). The last seven are small — all 45 of the blob's remaining keys together were 0.011 MB — so the P2 decision is
"give them a phase" or "rule them out", not a byte problem. `P2` is **not** unblocked by P1n alone.

**P1n — estates, trusts, pregnancies, guardianship and state care (the last family).** The family loads from
`PregnancyDocument`, `TrustDocument`, `StateCareDocument`, `FamilyInvitationDocument`, `EstateDocument` and the players'
own `PlayerDocument`s alone, and the blob's `pregnancies`, `trusts`, `stateCare`, `estateQueue`, `familyInvitations` and
`playerProfiles` are still **written** and no longer **read** at load. New facts: `trust_guardian_reassigned` (a trust's
guardian pointer moved and nothing stated it) and `player_respawn_child_created` (the player's pointer at the respawn
child it is waiting on — `child_born` and `birth_recorded` describe the child's parents, not the player). Extended:
`pregnancy_started` (health at conception), `pregnancy_progressed` (the month's care after-values, emitted before the
loss roll), `trust_opened` (the release age), `estate_settlement_requested` (the whole queue entry),
`player_invited` (the entity's network id, which is what tells it from the player-keyed invitation). Derived on purpose:
a pregnancy's `ReadyToBirth` (from `DueTick`), a trust's balance (the ledger fold, split at creation where
`trust_opened` states the opening balance as `company_created` does), a profile's `LastGenosTraits` (the last life's own
document) and a pregnancy's `ChildrenExpected` (one, always). The guard refuses by name: an unresolved pregnancy whose
parent has no document, a trust whose beneficiary or guardian has no document, a state-care placement whose child has
none, an estate whose genos has none, an invitation with no id — and any of the five the blob lists with no document. A
**resolved** pregnancy whose parent was destroyed, and an invitation whose party was, are history and are counted and
dropped. `MortalityLog` stays in the snapshot as world-scoped history with the reason written down.

**P2 — the blob stops being a world copy.** Blocked until P1c–P1n land: dropping an entity collection
before its facts and documents exist is deleting the only copy. Then entity collections leave the save
schema; the blob carries
the plane plus the small non-entity state that is not derivable (spec, seed, option bags, tick, chunk
store and journal, metric histories — ~15–40 KB today). Exit: a save is kilobytes plus the plane
reference, not 5.87 MB.

**P2 — landed.** The 22 written-but-not-read collections P1c–P1n left behind are **deleted** from
`PersistedWorldState`, not emptied (an empty array is a collection that can come back), and the per-entity capture
that filled them is gone with them: a capture is now the spec, seed, option bags, tick, the chunk store and journal,
the metric histories, the plane pointer and the **ten** collections a load still reads, at roughly **0.15 MB** against
5.87 MB — `genoses` alone was 4.13 MB, households 0.49, housingUnits 0.456, relationships 0.269, householdMeters 0.263,
members 0.094, mortalityLog 0.111, and of the ten kept only `mortalityLog` is worth even that 0.111 MB. Entity state
lives once, in the documents.

The ten that stay, each with its reader and the family or decision that removes it: `mortalityLog` (read by the
population metrics and `/api/simulation/lifecycle`; the mortality-log decision, which folds `genos_died` in those two
readers), `pendingRevenue` (the revenue pass; the pending-revenue family), `playerLives` and
`playerRelationshipInvitations` (the player registry; player lives and service links), `nutrition` and
`storeInventories` (consumption; inventories and nutrition), `schools` (organisations; education),
`constructionProjects` (economy restore; construction and housing development), `utilityNetworks` and `serviceLinks`
(consumption; utility networks).

The load and the save are now two objects and only one was ever saved: the loader builds the entity rows from the
projection's documents into `LoadedEntityState`, `WorldLoadResult` returns it beside the snapshot, and the restore
reads the two halves separately. While the loader wrote its document-built rows back into the snapshot, the payload
could not stop carrying a copy of the world — which is the structural reason this phase was not just a field deletion.
Schema stays **21**: `System.Text.Json` ignores members it does not know, so a save written before this phase still
restores — read for the ten kept collections and with its entity state from the documents, exactly like a new one.
The loader's document-side refusals are unchanged; the 18 "the snapshot lists an entity the projection has no document
for" checks went with the collections they read, since the save lists no entity now.

Out of scope, named as the follow-up families: schools/education, construction/housing development, utility networks,
inventories/nutrition, player lives and service links, pending revenue, and the mortality log's own decision.

**P3 — stream compaction, once per in-game month.** One compaction pass per aggregate at the **month
boundary** (`IsMonthBoundary`), after the month's save and off the tick thread: fold, replace the
snapshot, delete the folded events, stamp `compacted_version`. Retention is now only this - the age-based
sweep is deleted in its own phase (P0c, §4.0), so there is one policy and it is compaction's.
Exit: a world runs across a month boundary, is restarted, and comes back — server starts, client
connects, nothing crashes — and no sweep deletes an event compaction has not retired.

**P3 — landed, and the mechanism it chose.** `StreamCompactionService` is a `BackgroundService`, not tick
work: it polls the engine's clock, and once a month boundary has passed and the month's save has had its
grace (two checkpoint intervals), it runs one pass against the store. The mechanism is **Marten's own
compaction API, and no SQL against Marten's tables** — `mt_events`, `mt_streams` and `mt_doc_*` are
implementation detail that moves between versions, and a statement against them bypasses the store's schema
and tenant handling, so the pass never issues one. It reads what it needs through the public surface:
`QueryStreamStates()` for every stream's identity, `Version` and `CompactedVersion`, and
`FetchStreamAsync(…, fromVersion: …)` for the `world` stream's tail. It retires a stream through
`CompactStreamAsync<StreamRetirement>(stream, x => x.Version = cutoff)`, which folds the covered events into
one `Compacted<StreamRetirement>` marker, deletes them and stamps the stream's compaction watermark in the
same unit of work. `StreamRetirement` is a **marker, not the aggregate's state**: the document is already
the snapshot the loader reads, so a fold that rebuilt the aggregate would be a second copy of a document
that exists, produced by a second implementation of the same projection. The marker records only what the
documents cannot — that the events through a version are retired because their state is durable in that
document — and costs one row of a few dozen bytes per stream. Its projection is registered `Live`, so it is
a fold and nothing else: no document, no subscription, no table. **Archival was the other public candidate
and is rejected on a fact**: `ArchiveStream` is terminal — Marten refuses any later append to an archived
stream (`MT001`) — and the streams this pass retires are the ones that must stay writable: every aggregate
stream keeps receiving facts, the `world` stream a checkpoint every 600 ticks. Reclaiming the space is the `DELETE`'s own business (dead tuples, then autovacuum or a
scheduled `VACUUM`); the pass runs no DDL and needs no partitioning, which only matters to a pass that
archives. What a pass leaves is the tail.
The currentness test is stated per stream: an entity stream is compacted because its document exists — the
document is the snapshot — while a stream with no document is compacted only once the pass can prove that
nothing appends to it (a pre-P1b per-type stream by its id, anything else by a pass in which its version did
not move), inside a 50 000-event per-pass budget whose remainder is reported as backlog (§4.0a); and the
`world` stream — checkpoints are state about many aggregates at once — is retired only up to
`min(CheckpointTick)` over living genos documents, capped at the boundary; a living genos with `CheckpointTick == 0` is exempt because it was created after the last
checkpoint and was not in it, and the `world` cutoff is the last checkpoint at or before that tick, so the
newer checkpoints and the month's world facts stay. What a pass leaves is the tail: events appended after
the pass, i.e. at most one in-game month (~480 checkpoints × ~330 KB plus ~16 MB of facts ≈ ~175 MB, against
the same four hours of the unbounded path's ~2.8 GB). **After a fold a rebuild from history is no longer
possible** — the snapshot is the stream, and the documents are the snapshot. The health signal P0c's growth
guard was replaced by is the pass line itself — retired streams, retired events, watermark tick — where the
retired count is read back from the watermarks the pass actually advanced rather than assumed, and a pass
that spent its per-pass budget says how much backlog it left; plus a warning for every stream it refused
(with the reason and the event count) and an overdue warning when a whole month passes without a completed
boundary.

**P4 — the plane's own compaction and Postgres maintenance.** (a) Chunk-store baking: state when the
stored plane is rewritten and how plane and journal are proved consistent after it, evidenced by
sampled chunk digests after an edit-heavy run. (b) Postgres maintenance: set and document the
autovacuum/VACUUM policy for the snapshot and projection documents, which are rewritten every checkpoint
cycle — a setting, not a measurement. **Snapshot retention landed here:** the `snapshots` table keeps the
newest **N = 5** rows (`Persistence:Snapshots:Keep`, 5 by default, `0` keeps everything), pruned in each
save's own transaction, so the table is N × payload rather than N rows per 30 s forever.

**P4 — landed, in three parts.**

**(1) `map_planes` no longer accumulates dead planes.** Every world identity — a spec hash, a generator version and a
pass manifest — writes a full plane row, and nothing pruned one, so each regenerated or replaced world left a
~10–20 MB plane behind that nobody reads again: `Load` returns only the rows claiming the spec hash a save names, and
the loader decodes only the one whose identity the pointer matches. The table now keeps the newest **N = 2** rows
(`Persistence:MapPlanes:Keep`, 2 by default, `0` keeps every plane), pruned in the transaction that writes the plane
and in the same shape as snapshot retention: the rows to keep are chosen with `LIMIT @keep`, the cut is the oldest
*kept* `created_at` rather than a row position, and two identities are excluded unconditionally — the row just
written and the row the newest save still points at, because the pointer moves to the new row only after the write
succeeds and the next capture is what records it. A concurrent or out-of-order write therefore makes the pruner
delete fewer rows, never more. Every write that prunes logs one line with the rows removed, the keep bound, the
oldest `created_at` kept and the two identities it protected, because a pruner that stops is indistinguishable from
a table that stopped growing. **Why two:** a plane is read once per boot, not once per capture, and the only plane a
boot can use is the one the newest save names — plus the identity it replaced, which is the only other plane a
surviving snapshot could name (a generator-version bump that kept the spec hash, or a world replacement that failed
between the plane write and the snapshot write). Beyond that an older plane is not rollback depth — the snapshot
journal is — it is bytes nothing can resolve. The bound is the newest two planes plus, at most, the one the newest
save still points at — three rows, ~30–60 MB — instead of one plane per world, forever.

**(2) When the plane is rewritten, and what proves it.** The row is rewritten in place on three paths, and only
those: world creation, an accepted `POST /api/map/edits` commit whose `TilesChanged` is non-zero, and the belt in
`SaveSnapshot` for a world that reaches a capture with no pointer. A chunk-store bake is not a fourth path —
`ChunkStore.Write` bakes inside the edit commit, so the same write covers it. A rewrite re-encodes the **whole**
plane (`MapPlaneCodec.Encode` walks every chunk of the world) and recomputes the payload's SHA-256, so **an
edit-heavy run pays one full encode, one full payload write and one full digest per accepted edit commit** —
O(plane) per commit, not O(tiles changed). That is bounded by the edit rate, not by the tick rate: a capture never
rewrites the plane.

After a rewrite the plane is proved by three checks in `MapPlaneCodec.Resolve`, all of them refusals rather than
repairs: **identity** — the row whose spec hash, generator version and pass manifest equal the pointer's
(`MapPlaneRefusedException.WrongIdentity`); the **digest** — SHA-256 over the payload, recomputed at boot and
compared with the pointer's (`BadDigest`); and the **dimensions** — the payload's own header restates the extent the
save names (`WrongDimensions`). Together they prove the stored payload is intact and is *this* world's plane.

**What they do not prove, stated rather than implied: plane/journal consistency after a rewrite is not checked.**
Nothing compares the decoded plane with a replay of the chunk store's journal, and the "sampled chunk digests after
an edit-heavy run" this phase asked for is evidence nobody has produced. Consistency holds by construction instead:
the plane is encoded from the same dense array the journal's writes patch in place, and a journal delta carries a
tile's *absolute* value, so replaying the journal onto a plane that already contains the edit is idempotent — and a
plane one edit behind is brought forward by the same replay. A plane encoded from the wrong array would still match
its own digest, and that is the gap: it is recorded here, and in the comment beside the plane store, rather than
covered by a check that does not exist. The sampled-digest evidence is the follow-up that would close it.

**(3) Postgres maintenance: a setting where we own the table, and an operator step where we do not.** Two shapes of
churn leave dead tuples: the projection documents are upserted every checkpoint cycle (a few thousand rows every
~30 s), and retention *deletes* rows from `snapshots` and `map_planes`, whose rows are large (~0.15 MB a capture,
~10–20 MB a plane). Autovacuum's default trigger is `50 + 0.2 × live_rows`, which is tuned for many small rows: on a
five-row `snapshots` table it waits for ~51 dead captures (~7 MB), and on a two-row `map_planes` table for ~51 dead
planes (~750 MB). So both of our tables are **threshold-driven with the scale factor at or near zero** — collect
after 20 dead rows on `snapshots`, after 2 on `map_planes` — set by `PostgresAutovacuum` from the stores'
`InitializeAsync`, on **every** start rather than only when a table is created, so a database that predates the
policy gets it on the next boot with no migration and no schema version moving. A table we own that we cannot alter
(the application's role is not its owner) is logged as a warning with the exact `ALTER TABLE … SET (…)` to run, and
startup continues; that instruction is reachable, because a storage parameter is not a SIGHUP GUC.

**The projection documents are not covered by that, and this plan does not claim they are.** They are Marten's
`mt_doc_*` tables, which nothing of ours reads or writes — not even a read — because the schema moves between
versions, so a per-table `ALTER TABLE` on them is exactly the access the ruling forbids. The other obvious route does
not exist either: the autovacuum GUCs are **SIGHUP context**, so Postgres refuses them at database and role level
outright — `ALTER DATABASE … SET autovacuum_vacuum_threshold = 100` fails with `parameter
"autovacuum_vacuum_threshold" cannot be changed now`, and the same for `autovacuum_vacuum_scale_factor` and
`autovacuum_naptime` — so there is no privilege an operator could grant to make it work, and no such statement ships
in the code. **The document tables therefore keep the server default unless the server is started with those
GUCs.** The only place the setting can live is the server configuration, and for the compose store that is the
container command — these are the lines in the `postgres:` service of `docker-compose.yml`:

    services:
      postgres:
        image: postgres:18
        command:
          - postgres
          - -c
          - autovacuum_vacuum_scale_factor=0.05
          - -c
          - autovacuum_vacuum_threshold=100
          - -c
          - autovacuum_analyze_scale_factor=0.1
          - -c
          - autovacuum_analyze_threshold=100

(equivalently, the same four keys in `postgresql.conf`; the compose file spells the same flags as a folded
`command: >` string, which `docker compose config` normalises to exactly the list above). It is **applied in this
repo** as of that `command:` block in the `postgres:` service of `docker-compose.yml` (PR #386), for the dev
environment's compose store only — the store the standalone API and the integration suite's base connection string
use. The values are deliberately looser than our two tables' — the document tables hold thousands of rows, so a
scale factor does the work there.

**What an operator still has to do, for any store outside this repo.** Nothing ships in the code, and nothing can:
the compose file is one container's command, so a store that is not started from it — the Aspire-managed postgres the
AppHost runs, whose container command Aspire owns, and every deployed server — still has the server default until the
same four keys are set in its `postgresql.conf` (or passed as the same `-c key=value` flags, e.g. in that
container's command). Until then, the honest statement for such a store is that document-table autovacuum runs on the
server default; what must not happen is this plan asserting it was set where nobody set it.

**The honest operator story for bloat that already exists.** Autovacuum reclaims space for *reuse*, not for the
filesystem: a table that has already bloated stays that size on disk. Reclaiming it is a one-off `VACUUM FULL` or
`pg_repack`, and both are decisions with a cost rather than a maintenance step: `VACUUM FULL` rewrites the table
under an **ACCESS EXCLUSIVE lock**, so every read and write of it blocks for the duration, and it needs free space
equal to the table's size; `pg_repack` does the same job online, needs the extension installed and the same free
space, and still takes a brief exclusive lock at the end. Neither is prescribed here — the policy above stops the
growth, and whether an existing database is worth that lock is the operator's call.
### 5.1 The world reset is a reset, not two DELETEs (P5, landed)

**The defect, stated exactly.** Entity `NetworkId`s are stable across a restart because the documents carry
them (`NetworkIdRegistry.AllocateWithValue` advances the allocator past the highest restored id), but they
restart at **1** for a different world — and an aggregate stream key is the network id alone
(`AggregateStreams`, `genos-<networkId>`, `household-<networkId>`, …). A regenerated world therefore appends
its facts onto the **previous** world's streams, and the loader, which reads every projection document,
loads both worlds at once. The reset in the code until now was not a reset: `SimulationManager.CreateMap`
called `ISnapshotStore.Clear()`, which deletes the snapshot journal and nothing else, and the refusal text
printed `DELETE FROM public.snapshots; DELETE FROM public.map_planes;` — which leaves the previous world's
documents and **every** stream in place for the loader to read. **Owner ruling: the stream keys stay as they
are, the reset side is fixed, and no world identity is added to a stream key.**

**What an operator does today, and what it now does.** There are exactly two explicit reset entry points,
and nothing else reaches the reset — in particular no load path does:

- `dotnet run --project Genelife.API -- --reset-world-store` — resets the store and exits. It is a command
  rather than an endpoint on purpose: the refusals that make a reset necessary (a plane that cannot be
  verified, a snapshot at another schema, a component a load cannot produce) leave the host refusing to
  start, so a reset that needs the API running would be unusable exactly when it is needed. It reads the
  same configuration the API does, so it targets the same database and schema.
- `POST /api/map/create` with `{"confirm": true}` (the admin UI's “create world”, and what
  `tools/preview/reset.sh` calls) — now resets the store before it builds the new world, so the developer's
  normal “new world” action is a genuine reset rather than a delete of the snapshot row.

**Which path only refuses.** Boot/load: `SnapshotSchemaVersionException`, `MapPlaneRefusedException` (missing
plane, missing pointer, wrong identity, wrong dimensions, bad digest, unknown encoding) and
`WorldLoadCoverageException` still **refuse loudly** and reset nothing. A save that cannot load is refused
and the store is left exactly as it was; the reset is a separate operator action whose message names it.
Nothing wipes a store because a load failed or because a version check failed.

**How the reset is expressed** (`IWorldStoreReset`, `WorldStoreResetService`): everything is **dropped
first, then re-provisioned**, and Marten's schema is only ever touched through Marten's own public surface:

1. `IDocumentStore.Advanced.Clean.CompletelyRemoveAllAsync()` — removes every Marten-related schema object
   for the configured schema (document tables, their indexes, the event store's tables and functions). No
   statement of ours names `mt_events`, `mt_streams` or `mt_doc_*`, not even to read it.
2. `ISnapshotStore.DropAsync()` and `IMapPlaneStore.DropAsync()` — drop `snapshots` and `map_planes`. These
   two are **not** Marten documents (nothing queries inside the plane payload), so Marten's clean surface
   cannot see them; each store drops its own table with the qualified name it already derives, so the reset
   never spells a table name of its own. **If a later phase adds another non-Marten table to this schema, it
   must be dropped and re-provisioned by the reset too** — that is the one maintenance obligation this
   shape has.
3. `IDocumentStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync(AutoCreate.CreateOrUpdate)` — re-applies
   the configured model to the live database: document tables, indexes, the event store's tables and its
   functions. This is the same call the API already makes eagerly at startup, which is what provisions a
   brand-new database today.
4. `ISnapshotStore.InitializeAsync()` and `IMapPlaneStore.InitializeAsync()` — re-run exactly the DDL that a
   boot runs for those two tables (creating the schema-qualified table and its index), so the reset cannot
   drift from boot. **After the reset the store is usable with no manual Postgres step**: schema provisioned,
   `snapshots` and `map_planes` present — including P4's per-table autovacuum policy, which those
   `InitializeAsync` calls re-apply on every run, so a reset store inherits it rather than needing the
   operator to set it.

The reset runs under the process's **document-write gate** and bumps its generation
(`IDocumentWriteCoordinator.ExecuteResetAsync`). The two writers that can be mid-flight during a reset — the
simulation event writer and the world save — read the generation *before* they take their batch and pass it
to the gate, so a batch belonging to the replaced world is discarded instead of appended to the store the
reset re-created. Events still waiting in the outbound channel are drained and discarded by the reset itself
(`SimulationEngine.DiscardQueuedEvents`), because once they leave the channel the writer cannot tell them from
the new world's; and the replaced world's `BuildingRemoved` emissions are skipped on the reset path, so the
old world's network ids and map version are not written into the new world's history. `CreateMap` also keeps
its `store.Clear()` after the new world is generated: the journal is scoped to the current world, and a stale
snapshot capture is dropped before the new world's own snapshot is written. The `world` stream's checkpoint and
the aggregate streams are re-created by the new world's own facts — the store starts with no stream at all.

**The half-reset failure mode — stated, because a half-reset store is worse than either end state.** The
order is drop-everything-then-provision-everything, so what a failure can leave is an **empty** store, never a
store holding half a world:

- If a **drop** step fails, the reset throws (there is deliberately no transient retry on DDL) and the whole
  operation is re-runnable — every drop is `IF EXISTS` and idempotent. `CreateMap` fails with it; no world is
  started on a store that was only partly dropped.
- The dangerous window named by the owner is a **provision** failure after the drops succeeded: the store is
  then **empty with tables missing**. It is recoverable without a psql step. The next boot re-applies Marten's
  configured schema eagerly (`ApplyAllConfiguredChangesToDatabaseAsync`, best-effort at startup, and `CreateOrUpdate`
  creates anything missing) and both stores' `InitializeAsync` recreate their two tables; with no snapshot the
  loader finds nothing to load and the world is created by the explicit `POST /api/simulation/start` or
  `POST /api/map/create`. Nothing of the replaced world can load from that state — no snapshot, no documents,
  no streams. Until that boot (or a re-run of the reset) the store is not usable, which is the honest, visible
  outcome of a failed reset rather than a store that looks alive on half a world.
- **A reset is not a backup.** It deletes the only copy of that world; the plan offers no archive (§8).

**What is deliberately not covered.** The P3 compaction pass is not gated against the reset (it is out of
scope for this change): a pass in flight during a reset can see its statement fail on a dropped table and log
it, and the store it writes is re-created empty; the next monthly pass finds nothing to retire. The chat and
moderation retention workers only delete rows, so a reset can make them log a failure but never resurrect a
world — and the drop itself can wait on a transaction one of those non-gated writers holds open, which is a
timeout the operator sees and can re-run, not a partial reset (every drop is `IF EXISTS`).

**Exit (by hand, §6).** Run the operator reset, start the API on the empty store, and the boot loads nothing
and serves no world until one is created; create a world, restart, and it comes back as that one world only —
no entity, document or stream of the previous world is present.

## 6. Acceptance — by hand, for this work only

For this piece of work the owner tests manually and **only** these are checked (this is a decision
about this plan's acceptance, not a team-wide rule):

- **The server starts** on a world saved in this shape, and comes up with the world loaded.
- **The client connects and the game does not crash** — the world draws, the HUD reads, it keeps running.
- **A load that cannot produce a component refuses loudly**, naming the component and the entity, rather
  than starting with an entity that quietly has defaults.
- **The reset is a reset** (§5.1): after `--reset-world-store` (or a confirmed `POST /api/map/create`) the
  store is empty and provisioned — the boot after it loads nothing and no part of the previous world is
  present — and a refused load left the store exactly as it was. A failed reset leaves an empty store, not
  a store holding half a world.

No automated tests, no timing runs, no benchmarks for this work: everything else in this plan is an
intended outcome, not a gate. The one check that is code rather than testing stays — the plane's digest and identity —
because a corrupt save is refused, not repaired.

## 7. Risks, stated so they can be argued with

- **Compaction is a state operation, not a cache eviction.** The folded snapshot *is* the stream
  afterwards; a wrong fold destroys history irreversibly. It must be proven by fold-then-replay-tail
  against the pre-compaction world before it is switched on.
- **The 7-day delete sweep is being removed now, not later.** Until P0c's commit lands,
  `EventStoreMaintenanceService` is still deleting events older than `RetentionDays` (7) every five
  minutes - silent state loss under this model. Deletion is a small, self-contained change and it comes
  before any of the event-sourced work depends on the log.
- **Compaction silently not running is the old world again.** If it stops, growth returns to ~1-2 GB a
  day and the replay tail grows without limit; that must be a metric with an alert.
- **A monthly cadence means a long tail, and a long tail is boot time.** The four hours between
  compactions bound the disk and *unbound* the replay. Both numbers are measured before the cadence is
  called settled.
- **Streams must be aggregates before this means anything.** Today the store is 138 186 events across
  138 186 streams, 1:1. Compaction on that shape is a no-op with extra writes.
- **Staleness at start is real.** ≤600 ticks of volatile values, by design. If a player can notice it,
  the cadence is the knob; do not let it become an unstated surprise.
- **Coverage is the failure mode that hides** — and with manual-only testing, the load-time guard is the
  only thing between you and an entity that comes back with defaults. It has to be exhaustive by
  construction and loud by default; nothing else is watching.

- **Checkpoint bytes are the new floor.** ~330 KB every 30 s ≈ 40 MB/hour is inherent to persisting
  volatile values at all; it is a tenth of today's blobs, not zero.
- **Two paths during the changeover.** Until P1b lands, the blob path still exists; every phase must
  leave exactly one authoritative source for state, and the PR must say which one it leaves.
- **Removing the document fallback removes a fallback.** The five flipped routes lose "answers even with
  no world"; that property is what made a stale world look live, so losing it is the point — and it must
  fail as "no world", not as an empty list.
- **A reset is destructive and cannot be undone.** It drops the only copy of the world — documents, events,
  snapshot and terrain — and there is no archive (§8). It is an explicit operator action (the
  `--reset-world-store` command, or a confirmed `POST /api/map/create`) and is never reached from a load
  path; a load that fails still only refuses (§5.1). The half-reset outcome is an empty, unprovisioned
  store that the next boot re-provisions — never a store holding half a world.
- **The reset's own table list is a maintenance point, and the compaction pass is not gated by it.** Marten's
  schema goes through Marten's clean surface, and the two non-Marten tables (`snapshots`, `map_planes`) go
  through the stores that own their DDL; a future non-Marten table must be added there. The P3 compaction pass
  is not serialised against the reset (out of scope), so a pass in flight during a reset can log a failure on
  a dropped table; it cannot resurrect the replaced world.

## 8. Deliberately out of scope

- **A whole-map digest-equality gate.** Cut by the owner; evidence is measured boot time plus sampled
  chunk digests.
- **Automated tests for this work.** None — the owner tests it manually; the only checks are that the
  server starts, the client connects and nothing crashes.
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
