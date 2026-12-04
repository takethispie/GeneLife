# P5 — the neighbourhood class (halo)

Design note for `GLF-3`. Read against
[`docs/research/grid-map-mutation.md`](../../research/grid-map-mutation.md) §4 ("three pass classes") and
§8.5 (halo independence), and [`README.md`](README.md) §P5 plus §5 (standing constraints).

## What P5 adds

The research doc's three pass classes are **local** (1×, per chunk), **neighbourhood** (chunk + 8-tile halo,
1.56×) and **global** (one coarse solve, sampled per tile). Today `IChunkPass.ReadRadius` exists and is
serialised into the pass manifest, but the pipeline ignores it: every pass is run over exactly the chunk it
owns, and `ChunkBuffer` rejects any coordinate outside that chunk. A pass that needs its neighbours has no
legal way to read them.

P5 makes the pipeline honour the declaration. `PassPipeline.Execute` now:

1. resolves the halo as `max(pass.ReadRadius)` over the pipeline (0 for a pipeline of local passes);
2. materialises a **padded layer set** — the chunk expanded by that halo on all four sides;
3. runs every pass over the padded set, in order, as before;
4. **crops the margin** and returns layer buffers whose bounds are exactly the chunk.

The halo is therefore a *materialisation* decision, not a `PassContext` field: nothing is added to the
context, and no pass can read a neighbour it did not declare. `PassContext` stays the immutable world
inputs (seed, options, coarse models, positional hash) — the sole channel to a neighbour's tiles is an
earlier pass's layer inside the padded set.

## Rules the implementation enforces

- **Declaration is the contract.** The padded set is exactly `chunk ± max(ReadRadius)`; a read one tile
  further throws `ChunkWriteOutOfBoundsException` from the buffer's bounds check. A pass that needs ten
  tiles must say ten, and the cost is then `(64+20)² / 64²` — the declaration *is* the cost.
- **Writes in the margin are discarded.** A pass may write anywhere in the padded set (its loops already
  walk `dst.Bounds`); only the chunk interior survives the crop, so margin writes can never reach another
  chunk.
- **A world edge is not a special case, and it is never an exception.** The padded set is clipped to the world,
  the same rule `RasteriserPass` already applies to its internal margin. A chunk on the border gets a shorter halo
  on that side instead of padding over ground that does not exist, so world geometry is never sampled out of
  bounds (research §8.6). A pass therefore clamps its samples near the world edge; those are interior tiles, and
  "outside the world is empty" is the rule that decides them — not the halo width.
- **A halo of 0 takes the old path byte for byte.** No padding, no copy: a pipeline whose passes all
  declare 0 is executed and returned exactly as before P5.
- **Clipping is not silent resizing.** The padded set is clipped to the world, never to the chunk: the
  interior always keeps the tiles that exist, and only non-existent ground is dropped.
- **Chunk-local indexing.** Padding is computed in chunk-local coordinates; nothing here reintroduces a
  global `y * width + x` layout.

## Which passes consume the halo today: none in production

Every pass in `MapGenerator.CreatePipeline()` declares `ReadRadius => 0` and is a per-tile function of the
immutable coarse models — the complete list, because `ComputePassManifest()` serialises **every** pass in
that pipeline with its radius: `TerrainSamplePass` (biome), `SettlementSitingPass`, `LandUsePass`,
`RoadPass`, `RasteriserPass`.

`TerrainClassifyPass` also declares `ReadRadius => 0` (`Genelife.Domain/Map/Generation/TerrainClassifyPass.cs:43`),
but it is **not** in `CreatePipeline()` and therefore not in the manifest: it is the pinned legacy classifier
that `RenderLegacyChunk` uses for a sub-product world, while a product world is the five passes above. It is
listed here so the pass inventory is exhaustive and the next reader does not have to find it. `RasteriserPass`
is the only one that looks a couple of tiles past a tile — it does so by
rasterising its own expanded region internally (`margin = CleanupWindowTiles + ShoreBandTiles + 2`), a
local-pass workaround that P5 now makes unnecessary *for a future pass*, but rewriting it is outside this
phase.

That has a hard consequence, and it is the reason P5 ships the class and not a consumer:

> `ReadRadius` is part of `ComputePassManifest()` (`id:type:version:readRadius:output`), and per the PO
> ruling recorded under P4 a save whose manifest differs is **refused** — regenerate the world. Flipping a
> production pass to a non-zero radius, or adding a neighbourhood pass, is therefore a manifest change and
> a separate card.

So P5 changes **no tiles**. The code that decides that is the `ReadRadius => 0` on every pass in the
pipeline the manifest is computed from (and, for the legacy world, on `TerrainClassifyPass` too):
`Execute` resolves the halo to 0 and takes the unpadded path, so `develop` and this branch produce the same
world and schema 19 restores unchanged. A difference would have been reported, not tuned away — there is
none to report.

The class is exercised by test-only passes in `Genelife.Domain.Tests/Map/Generation/HaloTests.cs`: a
positional base layer plus a probe pass that reads at distance exactly 8 (the declared radius), so the
property tests are not vacuous.

## Exit criterion and what each test proves

| Test | What it asserts |
|---|---|
| `Doubled_halo_produces_identical_interior_tiles` | a 64-tile chunk generated with halo 16 has the same interior as halo 8 — no state beyond 8 tiles leaks in (research §8.5) |
| `Doubled_halo_produces_identical_interior_tiles_at_the_world_edge` | the same property on a corner chunk: the clipped halo never samples outside the world, so the edge behaves like the interior |
| `The_halo_is_materialised_at_the_declared_width` | the padded set the probe sees is `(64+2·8)²` at halo 8 and `(64+2·16)²` at halo 16 — 1.56× / 2.25× the chunk's area, the documented costs |
| `Reading_past_the_declared_radius_throws` | a pass that reads at radius+1 fails at the buffer bounds check — neighbour state cannot leak past the declaration |
| `A_halo_pass_is_independent_of_chunk_size` | a whole 128² world rendered at chunk sizes 32 and 64 is identical — the same invariant the local passes already hold |
| `A_local_pipeline_is_unchanged_by_the_halo_path` | the production pipeline's interior at its declared halo (0) equals its interior when the halo is forced wide — the machinery is transparent to passes that do not use it |

## Cost

`(64 + 2·8)² / 64² = 1.5625×` the tiles of a local pass at the 8-tile width the research doc nominates;
the padded layer set is one `byte[]` per layer for the duration of one chunk, discarded by the crop. No
persistent state, no wire change, no client change.

## Non-goals (per the card)

- No pass-implementation rewrite, no golden movement, no schema or manifest change, no client change.
- No parallel execution of chunks (the halo makes it *possible*; this phase does not schedule it).
- No new pass that consumes the halo: that is the follow-up card, and it carries the manifest bump.
