# Generate the whole map once at creation

- **Status:** in-progress
- **PR:** #339

## Context

The generation pass pipeline runs **per chunk on read**: `MapGenerator.Generate` hands
`TileGrid` a chunk renderer, so the first read of any chunk executes the five-pass pipeline over
that 64×64 rect, inside the request, under the engine's world write lock — the same lock `Tick`
takes. A cold viewport therefore stops the world while it renders, and the same tiles are computed
again after a restart. The owner's ruling is that this is the wrong shape: **the pipeline must run
once at map creation, not per chunk on read**, the world's tiles held dense in memory ("even 1 GB is
nothing for a game server"), and a read served from that plane.

This ticket is `0006` because ticket `0005` (prime the chunk cache at startup, PR #338) was the
rejected shape and was deleted — its number stays retired, and #338 is superseded by this ticket in
one line further down.

The implementation lands on the same branch as this text and is described below as the plan of
record: this file is the investigation written down, not a proposal.

## Acceptance

- One `MapGenerator.Generate` call runs the pipeline exactly once per row band at creation, and
  nothing re-runs it on a read — `GeneratedMap.PipelineExecutions` is fixed at creation.
- A world's tiles are one dense `TileFlags[width * height]` plane; `TileGrid` reads it by index, and
  `GeneratedMap.FlagsAt` on a tile is an array access, not a render.
- `POST /api/map/edits` still works: an edit is written through `ChunkStore`, appears immediately in
  `GeneratedMap.FlagsAt`, and is captured by the save.
- The chunk protocol, the RLE encoding, the overview, the client, the population/simulation code and
  the API surface are unchanged.
- Generation is still deterministic: the same spec produces the same tiles as before, by
  construction of the pass order and the tile rules (no gate proves it — see "Deliberately not in
  the plan").

## The plan

### Generation path

1. **`MapGenerator.Generate`** replaces the per-chunk renderer
   (`ChunkStore(bounds, chunk => RenderChunk(...))` wrapped in `TileGrid.FromChunkRenderer`) with one
   bulk run of the pipeline at creation, materialised into a dense `TileFlags[]` per world and handed
   to `TileGrid` in its dense mode. `TileGrid.FromArray` already existed for this and was unused.
   The bulk run is `BulkTileGenerator.Generate` (`Genelife.Domain/Map/Generation/BulkTileGenerator.cs`);
   the road-into-ground composition that used to live in `MapGenerator.RenderChunk` moved there with
   it, unchanged.
2. **Chunked versus banded execution.** One whole-world `ChunkLayers` set is `1 byte/tile/layer` and
   the pipeline writes five layers (`TerrainBiome`, `SettlementId`, `Zone`, `Road`, `RasterTiles`) —
   **1.28 GB at 16 000², 5.12 GB at 32 000²** for the layers alone. On top of them the rasteriser
   allocates a `RasterWorld` (18 B/tile), a `RasterMask` (5 B/tile) and a shore mask (1 B/tile) over
   its own working region, so a whole-world run really peaks at ~29–30 B/tile: **~7.4 GB at 16 000²
   and ~30 GB at 32 000²**, to produce a 1 byte/tile result. Generation therefore runs in **full-width
   row bands**: `DefaultBandTiles = 256` rows, each band expanded by an overlap and then cropped by
   copying only its own rows. Bands write disjoint rows of the plane, so they run **concurrently**
   (`Parallel.For`, `MaxDegreeOfParallelism` = the band concurrency below).
3. **Overlap and determinism.** A band is expanded by
   `OverlapTiles = max(pipeline.DeclaredReadRadius, CleanupWindowTiles + ShoreBandTiles + 2)` = **6**
   rows above and below (clipped to the world). All five passes declare `ReadRadius 0` and the
   rasteriser expands by that same 6-tile margin internally, so a tile's value is decided by its own
   coordinate and the world models — the overlap is the belt to that brace, not the only defence. The
   crop is the copy loop in `BulkTileGenerator.ExecuteBand`.
4. **Memory cap.** One band is `(256 + 2·6) rows × width × 40 B/tile` of capped working set: **171 MB
   at 16 000²**, 343 MB at 32 000² (`WorkingBytesPerTile = 40` is a rounded-up cap of the 29–30 B/tile
   above). Concurrent bands are capped so their working sets together fit
   `BandMemoryBudgetBytes = 1 GiB`, and never exceed `MaxConcurrentBands = 8` or the core count:
   **6 bands at 16 000², 3 at 32 000²**. The band size is a hard cap, not a tuning knob — a
   single-band run at 32 000² would be ~41 GB.
5. **`BuildSpawnPoints(tiles, bounds)`** no longer triggers chunk renders: it reads the dense plane
   like every other reader (and it used to be the reason restore materialised a few chunks).
6. **The legacy branch** (`MapGenerator.GenerateLegacy`, the canvas-relative classifier world below
   the product extent) gets the same treatment — one `O(area)` classifier sweep into a dense plane,
   then the same store seam — so the two paths cannot silently diverge in their read shape. It runs
   no pipeline, so `PipelineExecutions` is 0 there.

### Read path

7. **`TileGrid`** gains the mutable dense base: the plane is the base, `this[TileCoord]` is an index
   plus a bounds check, and `this[int]` indexes the plane directly. `materialised` was read-only
   plumbing around a restored array; it is now the live world plane. `Lazy` survives for synthetic
   grids only.
8. **The lazy machinery is removed for generated worlds:** `TileGrid.FromChunkRenderer`, the
   renderer field, the unevicted chunk dictionary and its lock are gone, and the startup prime
   (#338) becomes unnecessary — there is nothing left to prime, because there is no chunk cache and
   no per-chunk render. `TileGrid.InvalidateChunk`/`InvalidateAll` stay as documented no-ops because
   the command layer and restore call them.
9. **A lazy path is kept, but not used by a generated world:** `TileGrid.Lazy` remains for test
   fixtures and for a world too large for the memory decision in item 16. No product world uses it.

### Mutation and the store

10. **`ChunkStore` stops being a renderer** and becomes an edit overlay over the dense base: a write
    appends the journal delta *and* patches the base array in place (the same instance `TileGrid`
    reads), so the edit is visible to every reader with no invalidation step. The journal and the
    baked records remain what they were — the record of what changed, for compaction, the per-chunk
    revisions and the save — and are never applied twice on a read. The synthetic renderer
    constructor stays for fixtures (no plane to patch).
11. **Every reader is unchanged:** the 74 `WriteLock()` sites, the chunk protocol and its RLE
    encode, the overview, the population/simulation code and the client keep reading the same way.
    `POST /api/map/edits` keeps working through `GeneratedMap.FlagsAt` because the plane it indexes
    is the plane the store patches.

### Persistence and boot

12. **Restore regenerates the plane** through the same bulk path — the cost moves to boot, which is
    this plan's accepted trade — so the save format does not change and there is no schema bump.
    Persisting the plane as an RLE blob (schema 20) is the recorded follow-up, not this PR.
13. The "one generator version + pass manifest, refuse otherwise" rule is untouched: restore
    validates the spec and recomputes the signature exactly as before, then regenerates.

### Tests and evidence

14. Existing goldens (`MapGenerationGoldenTests`, `PopulationGenerationGoldenTests`) pin digests that
    *may* move. The band and crop geometry is the same rule the chunk path applied, so they should
    not move; nothing in this PR is gated on running them, and no whole-map equality check was added.
    The product-extent tests that generated lazily now pay the bulk creation cost once per world
    instead of a few chunk renders: the two whose premise was laziness itself
    (`Generation_is_a_pure_function_at_the_product_extent`,
    `Generating_the_product_world_with_water_stays_lazy`) are restated for the dense world, the
    wall-clock pin is retired with the premise, and
    `MapFoundationTests.A_persisted_world_keeps_its_own_extent_not_the_config_default` — which builds
    the pre-flip **32 000²** world twice — is tagged `Scenario` because it now allocates a 1.02 GB
    plane. Numbers for the suite are the owner's to measure; no tier was run here.
15. One regression guard, as code and not as a gate: `BulkMapGenerationTests` asserts that a world's
    creation costs one pipeline execution per band, that reading tiles/chunks afterwards adds none,
    and that a store write is visible through the grid and the plane.

### Docs and decisions

16. `docs/archive/world-scale-migration-32000.md` §4.1 — "the world is never held as a dense array,
    at 32 000² that is ~1 GB and cannot exist" — and `TileGrid`'s own doc state the opposite rule.
    The archive is **left verbatim**; the reversal is recorded as the dated decision
    `docs/decisions/2026-12-05-dense-tile-plane.md`, and both code docs point at it.
17. **32 000²: allowed.** The plane is 1.02 GB and the band peak is ~343 MB × 3 concurrent bands, so
    creation peaks at roughly 2.05 GB — accepted, and no lazy path is kept for that size. At the
    product extent (16 000²) the plane is 256 MB and the band peak ~171 MB × 6.
18. **The rejected prime (#338) is superseded by this ticket** — the cache it primed no longer
    exists; the PR and its branch are left alone, and no comment or close was posted there.

## Deliberately not in the plan

The owner cut three things from this work on purpose, and they are not oversights to restore later:

- the **whole-map digest-equality check** (that bulk output equals the old per-chunk output) — cut;
- **pre-build measurement** (no band-versus-chunk probe, no benchmarking run) — cut;
- **running the test tiers** (Domain/Integration/Performance, any Godot/gate/`--verify-*` run) — cut.

The consequence, plainly: **a tile difference between the old per-chunk world and this one would be
caught by hand, not by a gate.** Determinism is preserved by construction — the pass order, salts,
versions and per-tile rules are untouched, and a band differs from a chunk only in which rectangle it
owns — and that argument is written down instead of proven.

## References

- `docs/archive/world-scale-migration-32000.md` §1, §4.1 — the dense-array rule this ticket reverses
  (kept verbatim).
- `docs/research/grid-map-mutation.md` §2 — base ⊕ journal ⊕ baked records, the store this ticket
  turns into an edit overlay.
- `docs/plans/worldgen-rewrite/README.md` §4 P1/P4 — the store seam and the persistence contract that
  stay intact.
- `docs/plans/worldgen-rewrite/P5-neighbourhood-halo.md` — the halo/margin rules the band overlap
  follows.
- `docs/decisions/2026-12-05-dense-tile-plane.md` — the dated decision.
