# World-generation rewrite — delivered state

Last updated: 2026-12-05. This records what is DELIVERED, per the roadmap convention. It is not release sign-off.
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

- **P4 — persistence v1** (`t_8710f338`). Schema **19** saves the explicit generation spec (every
  `MapGenerationOptions` field as its own named value, plus `generatorVersion`, `passManifest` and
  per-field digests), then the store additively: the global `editRevision`, only the non-zero chunk
  revisions, every baked chunk's canonical `ChunkRecord` bytes (base64) and the un-baked journal deltas.
  Restore regenerates the base from the spec, verifies the recomputed signature (naming the field that
  moved), refuses a save from a different generator version/manifest, then rehydrates baked records,
  deltas and revisions without materialising a chunk. A schema-18 save migrates to an explicit spec and
  an empty store — regenerate, no edits. Measured 1 M edits / 10 % touched chunks: 44.1 MB journal-only,
  16.4 MB fully compacted (all 4-bit palettes); saves are proportional to change, not world area.

- **P5 — the neighbourhood class** (`GLF-3`). `PassPipeline` now honours `IChunkPass.ReadRadius`: it resolves
  the halo as `max(ReadRadius)` over the pipeline, materialises a padded layer set, runs the passes over it and
  **crops the margin**, so the returned buffers are exactly the chunk. The padding is clipped to the world the
  way the rasteriser's own margin is, so an edge chunk gets a shorter halo rather than an exception; a halo of
  0 takes the pre-P5 path byte for byte. `HaloTests` proves a doubled halo leaves the interior tiles identical
  (interior and world edge), the padded width is the declared one, a read past the declared radius throws, and
  forcing a halo on the production pipeline moves no tile.

  **No generation pass can consume a halo — measured, not assumed (`GLF-47`).** Every pass in
  `MapGenerator.CreatePipeline()` declares `ReadRadius => 0` **and is a per-tile function of a world-scale model**
  (`BiomeAt`, `Settlements`, `ClassifyAt`, `ClassAt`, `Rasterise`), so no pass has a neighbour to read; and no
  production pass reads an earlier pass's layer, the only legal channel (`ChunkLayers.Read` only in
  `MapGenerator.RenderChunk:301-302`, after `Execute`). Manifest before = after, `DeclaredReadRadius = 0`,
  `HaloTests` 7/7. The one pass that looks past its tile (`RasteriserPass.cs:45`, margin 6) does it by
  **re-evaluating the world function**; making it a genuine consumer is a stamp + cleanup split at radius **2**,
  two passes, output-neutral. **The customer is mutation-time re-bake after an edge edit — a later phase, gated on
  "the map is not state" below — not generation.** `TerrainClassifyPass` (the legacy renderer behind
  `RenderLegacyChunk`) is not a pipeline pass at all: it classifies one chunk from its own buffers. A radius change
  is a manifest change either way, so it stays a separate card; what that change *costs* is disputed — `D-V8-3`
  rules the manifest versioned, `Genelife.Application/Persistence/PersistedMapCodec.cs:176-181` still throws on a
  mismatch (`GLF-17` resolves it, not this file). Details:
  [`P5-neighbourhood-halo.md`](P5-neighbourhood-halo.md).

## Phases

| phase | card | state |
|---|---|---|
| P1 chunk store + journal + compaction + revisions | `t_9815847d` | delivered |
| P2 diff channel (server revision + versions grid; client disk cache) | `t_7ca233fb`, `t_b58c278c` | delivered — server diff channel; client disk cache (per-chunk revision keyed, spec-scoped under `user://chunk-cache`, GeneLife.Desktop #91 `69608de`) |
| P3 mutation command layer | `t_cadaca1e` | delivered |
| P4 persistence v1 + migration | `t_8710f338` | delivered |
| P5 neighbourhood passes with halo | `GLF-3` | delivered — the pipeline materialises chunk + halo (padded layer set, margin cropped); no generation pass can consume one (`GLF-47` — the customer is mutation-time re-bake), see below |
| P6 resize + quarantine | deferred (PO decision §7.1) | — |

## Open defect carried into this plan

- **The map is not state.** `e18970b` ("the seed is the save") means terrain cannot be edited or persisted, and
  `CanonicalSignature` is both the world identity and the client's cache key. Every phase below exists to close
  this without breaking the pure-function world that still runs today.
