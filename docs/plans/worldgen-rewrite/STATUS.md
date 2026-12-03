# World-generation rewrite — delivered state

Last updated: 2026-12-03. This records what is DELIVERED, per the roadmap convention. It is not release sign-off.
The plan is [`README.md`](README.md); the design of record is
[`docs/research/grid-map-mutation.md`](../../research/grid-map-mutation.md).

## Delivered before this plan opened (the foundation — verified on `origin/develop` `609596d`)

- Ordered pass ids and the per-chunk pass contract: `Generation/PassIdentity.cs`, `Generation/PassContracts.cs`.
- Rule 1 (no global RNG; positional hashing per pass) and Rule 2 (fields, then derived tiles):
  `PassContext.Random`, `TerrainModelBuilder`, `LandUseModel`, `LotZoningPass`.
- The global coarse models sampled by chunk passes: terrain, settlement siting, road network, land use, raster plan.
- Chunk-lazy reads with an in-memory chunk cache: `TileGrid`.
- A spec hash over every generation parameter (`MapGenerator.ComputeSignature`, `GeneratorVersion = 13`) and the
  RLE chunk encoding on the wire (`MapChunkProtocol`, `TileEncodingVersion = 1`).

## Delivered by this plan

- **P1 — chunk store, journal, compaction and per-chunk revisions** behind the existing generator
  (`Genelife.Domain/Map/Store/`). `ChunkStore` is the single read path (`base ⊕ deltas`, or fork from a baked
  record), `ChunkRecord` is the palette + bit-packed chunk format (4-bit floor, 12-bit ceiling), `TileJournal`
  is the append-only delta log with per-chunk truncation, `compact(chunk)` bakes at 512 deltas, and
  `int[] chunkRevision` fed from one global `editRevision` exists. In-memory only — no save format, no
  endpoint, no client change. The store is transparent: every existing golden digest and wire test is
  unchanged.

## Phases

| phase | card | state |
|---|---|---|
| P1 chunk store + journal + compaction + revisions | `t_9815847d` | delivered |
| P2 diff channel (server revision + versions grid; client disk cache) | `t_7ca233fb`, `t_b58c278c` | blocked, designed |
| P3 mutation command layer | not carded yet | — |
| P4 persistence v1 + migration | not carded yet | — |
| P5 neighbourhood passes with halo | not carded yet | — |
| P6 resize + quarantine | deferred (PO decision §7.1) | — |

## Open defect carried into this plan

- **The map is not state.** `e18970b` ("the seed is the save") means terrain cannot be edited or persisted, and
  `CanonicalSignature` is both the world identity and the client's cache key. Every phase below exists to close
  this without breaking the pure-function world that still runs today.
