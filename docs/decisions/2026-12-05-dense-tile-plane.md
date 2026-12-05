# Decision — the world is held as a dense tile plane

- **Date:** 2026-12-05
- **Owner ruling:** the generation pass pipeline runs **once at map creation**, not per chunk on
  read; tiles are held dense in memory; "even 1 GB is nothing for a game server".
- **Ticket:** `docs/tickets/0006-bulk-map-generation-at-creation.md`
- **Reverses:** the earlier rule, recorded in the archived world-scale dossier, that the world is
  **never** held as a dense `TileFlags[width * height]` array, and its child rule in `TileGrid`'s
  own documentation.

## The decision

A generated world's tiles are **one dense, row-major `TileFlags[width * height]` plane**, produced by
**one** run of the generation pass pipeline at creation and kept for the world's lifetime. A read is
an array index.

- The plane lives in `Genelife.Domain/Map/Generation/BulkTileGenerator.cs` (the bulk run) and is
  wrapped by `TileGrid.FromArray` (the read path). Generation executes in full-width **row bands** of
  256 rows with a **6-row overlap** (the wider of the pipeline's declared read radius and the
  rasteriser's internal margin, `CleanupWindowTiles + ShoreBandTiles + 2`), cropped on the copy, with
  bands run concurrently under a **1 GiB** band-working-set cap (6 bands at 16 000²).
- `ChunkStore` is no longer a renderer: it is the **edit overlay** over that plane. A write appends
  its journal delta *and* patches the plane in place, so `GeneratedMap.FlagsAt`, the chunk protocol
  and the overview all see an edit immediately. The journal and the baked records stay the record of
  what changed — compaction, per-chunk revisions, the save.
- The lazy per-chunk machinery (`TileGrid.FromChunkRenderer`, the unevicted chunk dictionary, the
  startup prime of #338) is removed for generated worlds. `TileGrid.Lazy` survives for synthetic
  grids only.
- Restore **regenerates the plane** through the same bulk path; the save format does not change.
  Persisting the plane as an RLE blob (schema 20) is a recorded follow-up, not part of this decision.

## The cost, stated

| | 16 000² (product) |
|---|---|
| Dense plane (1 B/tile) | 256 MB |
| Band working set per band (40 B/tile cap) | 171 MB |
| Concurrent bands (1 GiB cap) | 6 |
| Creation peak (plane + bands) | ~1.28 GB |
| Read | array index |

What the old rule was protecting against — a whole-world dense array *plus* per-read work
proportional to the world — is not what happens now: the 256 MB array is allocated
once and a read is an index.

The trade this decision accepts: **creation and boot pay what a cold read used to pay**, once,
instead of every cold chunk read paying it under the world write lock. No measurement was taken
before building (owner's ruling); the numbers above are arithmetic from the shapes, and the owner
measures by hand afterwards.

## What is not defended by a gate

The owner cut the whole-map digest-equality check, pre-build measurement and the test tiers for this
change. Determinism is preserved **by construction** — pass order, salts, versions and the per-tile
rules are untouched, and a band differs from a chunk only in which rectangle it owns — but a tile
difference between the old per-chunk world and this one would be found by hand, not by CI.

## Links

- `docs/research/grid-map-mutation.md` §2 — the base ⊕ journal ⊕ baked store this builds on.
- `docs/plans/worldgen-rewrite/README.md` §4 P1, P4 — the store seam and the persistence contract.
- `docs/plans/worldgen-rewrite/P5-neighbourhood-halo.md` — the halo rules the band overlap follows.
