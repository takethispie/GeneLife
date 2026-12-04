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

## No generation pass can consume a halo today — measured (`GLF-47`)

P5 ships the class and not a consumer, and that is a **measurement now, not a caution**:

- **All five passes in `CreatePipeline()` are world-scale samplers** — `terrain.BiomeAt`, `siting.Settlements`,
  `landUse.ClassifyAt`, `roads.ClassAt`, `Rasteriser.Rasterise`. Each is a per-tile function of a global model, so
  none of them has a *neighbour* to read: a declared radius would pad every chunk and change **zero** tiles.
- **No production pass reads an earlier pass's layer**, and the section above makes that the only legal channel to
  a neighbour's tiles: `ChunkLayers.Read` occurs exclusively in `MapGenerator.RenderChunk:301-302`, *after*
  `Execute` has returned.
- Measured on the pipeline the manifest is computed from: manifest before = after =
  `1:TerrainSamplePass:1:0:2;6:SettlementSitingPass:1:0:3;7:LandUsePass:1:0:4;8:RoadPass:1:0:5;9:RasteriserPass:1:0:6`;
  `DeclaredReadRadius = 0`; `HaloTests` 7/7.

The acceptance row this phase was written against — *the interior changes where the halo matters* — is therefore
**unreachable for any sampler**, because the hazard a halo guards against does not exist for a pure function of a
world-scale model.

**The one pass that looks past its tile, and why converting it would not be a consumer.** `RasteriserPass.cs:45`
rasterises an expanded rect (margin 6) — but it does so by **re-evaluating the world function**, not by reading a
layer. Making it read a neighbour's baked tiles honestly means splitting it into **stamp + cleanup** at its true
radius, and that radius is **2, not 1**: `MajorityWater`/`IsLandSoleIn2x2` reach ±1 and `MarkShore` reaches
±`ShoreBandTiles` = ±2. That is two passes and a rewrite of `Rasteriser` internals which guard the riverbank
invariants and the golden digests, for an output that would not move one tile. It is building the consumer to prove
the consumer; it was measured, refused, and is left to the phase that needs it.

**The customer is a different phase: mutation, not generation.** A pass that reads a *neighbour's baked tiles* is a
**mutation-time re-bake after an edge edit**, and it cannot exist before **"the map is not state"** — the open
defect recorded at the end of [`STATUS.md`](STATUS.md). Generation never needs one, because every input is a
world-scale function; mutation will, because once a chunk is edited its neighbours are no longer derivable from that
function alone. So the class is correct and unexercised, and *that* is the state this note records. One consequence
worth saying out loud: **"regenerate, no edits" is still the policy**, and nothing here tests it either way.

**A radius change is a manifest change, and two artifacts disagree about what that costs.** The milestone's
decision **D-V8-3** (`docs/plans/roadmap-v8/MILESTONE-v8-playable-town.md:54`) rules the manifest **versioned, not
refused**; `Genelife.Application/Persistence/PersistedMapCodec.cs:176-181` still **throws** on any mismatch. This
note records both and settles neither: which one is current is a code question (`GLF-17`), and the milestone doc
carries the same disagreement from its own side. Either way a radius change stays a separate card from P5 — a
versioned manifest does not make the consumer exist.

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
- No new pass that consumes the halo: that is the follow-up card, and it carries a manifest change (see the
  manifest note above — the ruling and the codec do not agree on its cost).
