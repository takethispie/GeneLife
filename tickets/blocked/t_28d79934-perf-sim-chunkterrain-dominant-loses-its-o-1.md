# perf(sim): ChunkTerrain.Dominant loses its O(1) path on pipeline worlds [RECOVERED]

| | |
|---|---|
| ticket | `t_28d79934` |
| owner | main-dev |
| state | blocked |
| priority | 0 |
| opened | 1796316761 |
| kind | - |

> Moved out of the Hermes kanban board when the team retired it (2026-12-04).
> The body below is the card exactly as it stood; the trail after it is its comment history.

---

**RECOVERED CARD — the original `t_f7475eed` was HARD-DELETED (row gone from `tasks`, and every comment/event/run with it; only `hermes kanban rm` produces that signature). Reconstructed from the tech-leader's session record. Nothing has been re-derived: if the original turns up, this is a duplicate.**

**Status: PARKED — do not release.** PO ruling 2026-12-01: *"we need to have a fully working map generator before having good performance"*. This is generator/overview PERFORMANCE work and is therefore premature.

## The finding (real, and it must not be lost)

`ChunkTerrain` has TWO methods that consult the road model, and only one was cut over to the pipeline:

- **`BuiltTiles` (the overview's 'built' fraction) — FIXED**: it now uses `layout.PipelineRoads.BuiltUpperBound(chunk)`.
- **`Dominant` (dominant terrain per chunk) — BROKEN on every product world**: `Genelife.Domain/Map/ChunkTerrain.cs` reads `layout.RoadNetwork` (line ~43), but `MapGenerator.Generate` sets `RoadNetwork = null` and `PipelineRoads = context.Roads` for `GeneratorVersion` 7+ (line ~157). The guard `network is not null && ...` therefore always fails and `Dominant` always falls through to `ScanDominant` — the exact per-chunk tile scan.

## Fix shape (when unblocked)

Prove the land bound arithmetically instead of scanning: land exists in a chunk when `area > 2*R + W && area > R + 2*W`, with `R = PipelineRoads.BuiltUpperBound` and `W` a new `PipelineWaterModel` derived from `PassContext.Raster` (river capsules ∪ lake cells, expanded by 1 tile for the local cleanup), falling back to `ScanDominant` whenever the proof fails. No golden re-pin — the bound must reproduce today's answers exactly or it is wrong.

## PREMISE MOVES — read before releasing (added 2026-12-03)

The world-generation rewrite (epic `t_3317cc46`, plan `docs/plans/worldgen-rewrite/README.md`) changes the tile read path from 'recompute the chunk from the spec / exact per-chunk scan' to '`base ⊕ journal deltas`, or a baked record' (P1 `e11beb2`), and P3 (`e2929fb`) adds a terrain mutation command layer. `Dominant`'s cost profile is a measurement of the CURRENT pipeline world. When this is re-opened, re-derive BOTH the cost and the fix against the store, not against today's `ScanDominant` fallback — otherwise the card tunes a path that no longer exists.

**Release condition:** only after the PO says the generator is declared fully working (its original parking ruling), and after re-measuring on the post-rewrite read path.

