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

**3.2 Where it is stored — one plane per world, never one per snapshot.** This is the constraint that
makes or breaks the plan. Snapshots are written every ~600 ticks and the store is already unbounded
(`SnapshotStore`, 9.53 GB observed, ticket 0003). A 10–20 MB blob duplicated into 174 snapshots would
add **gigabytes** and make 0003 worse, not better. Therefore:

- **one database, Postgres.** The plane lives **once**, keyed by the world identity it belongs to
  (`specHash` + `generatorVersion` + `passManifest`), in a plain table beside the snapshot table in
  the same Postgres database Marten already uses. Not a Marten document — the payload is opaque runs
  and nothing needs to query inside it — and **there is no SQLite store at all**: `simulation.db`
  goes away with this decision, taking the second file, the second retention story and the second
  failure mode with it;
- the world snapshot itself moves to that same database if it has not already (owner ruling,
  2026-12-05): the `ISnapshotStore` port stays exactly as it is, the SQLite adapter is replaced by a
  Postgres one writing `snapshots` (tick, schema version, payload) beside the plane table, and
  retention for both is one policy in one place;
- a snapshot references it by that key; snapshot rows keep carrying spec + edits + simulation state
  and stay the size they are today;
- the plane is **written when it changes** — at creation, and after a compaction that changes the
  baked set — not on every capture.

**3.2b The event store is the third consumer of that one disk budget.** Moving to one database also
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
a policy.** The snapshot blob grows ~1 GB/hour without pruning, the event table ~4 MB/hour without
archival, and the plane once at 10–20 MB. All three share one disk from P3 onward, so all three need a
stated policy.

What is safe to compact: the eight projections are `ProjectionLifecycle.Inline`, so every document is
already current at the moment the event is appended — the API reads documents, never the log. The
event rows are the audit trail, not the source of a query. Marten 9.62 has archival for exactly this:
`opts.Events.UseArchivedStreamPartitioning` plus `IEventStorage.ArchiveStream` / `ArchiveStreamFunction`
(verify the exact surface against the version in use before implementing), which moves archived events
into a partition that can be dropped to reclaim the space.

**The honest trade:** once events are archived away, a projection can no longer be rebuilt from the
full event history — a rebuild after that comes from the save, not from the log. That is a real loss
of replayability, and it is the price of a bounded database; it goes in the decision record, not in a
footnote.

**3.3 Boot path.** Read and validate the spec (already happens before anything is built) → resolve the
plane by world identity → verify its digest and dimensions → decode straight into the dense array,
then replay baked chunks and journal deltas exactly as restore does today. **Generation is skipped
entirely on a hit.**

On a miss — no plane, digest mismatch, wrong dimensions, wrong identity — the save is **refused**, with
a message naming the check that failed and the action to take: delete the save and start a fresh
world. There is no silent repair, no regenerate-and-rewrite, and no second path that produces a plane:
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

**P1 — format and codec, mandatory from the first save.** Define the plane payload, encode/decode
beside the existing chunk RLE, digest it, bump the schema to 20 with the plane required, and write the
plane at creation and on compaction. Remove the schema-migration ladder rather than adding a rung.
Exit: every save schema 20 writes carries a verified plane, its encoded size is measured and reported,
and a save without one is refused.

**P2 — boot reads it.** Resolve the plane, verify it, decode, and skip generation entirely. A save that
fails any check is refused with a named log line and no boot. Exit: measured boot time on the same
save before/after, with `hasMap:true`, the same `specHash`, and the world ticking after.

**P3 — the storage shape.** Move the plane to one record per world identity and keep snapshot rows
free of it. Exit: the store's growth per snapshot is unchanged from today, and the plane is written
once for a world, not once per capture. Do this **before** any P2 deployment is called a win,
otherwise the boot gets fast and the disk gets worse.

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

- **Boot is a parse, not a render.** On a world with a stored plane, a restart reaches `Now listening`
  in seconds, not minutes — measured on the same save that costs ~266 s today, both numbers reported.
- **The world is the same world.** Same `specHash`, same dimensions, same chunk count, and **sampled
  chunk digests** equal to a world generated from the same spec (a sample, deliberately: whole-map
  digest gates are not wanted — see §7).
- **A bad blob never becomes terrain.** A missing plane, a digest mismatch, a wrong-dimension plane or
  a plane from another world identity each **refuse the save** and log which check failed; none of
  them serves a tile, and none of them quietly invents a different world.
- **The snapshot store does not get worse.** Per-snapshot size is unchanged and the plane is written
  once per world identity — measured against the same store that ticket 0003 measures.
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
- **Compacting events costs replayability.** Archiving `mt_events` is what stops the third unbounded
  table, and it also means a projection can never again be rebuilt from full history — a rebuild comes
  from the save instead. That is a capability given up for a bounded disk, and it belongs in the
  decision record rather than being noticed the first time someone wants a replay.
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
