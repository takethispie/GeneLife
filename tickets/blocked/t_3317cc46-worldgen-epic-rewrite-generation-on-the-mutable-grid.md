# worldgen(epic): rewrite generation on the mutable-grid design - terrain becomes state

| | |
|---|---|
| ticket | `t_3317cc46` |
| owner | tech-leader |
| state | blocked |
| priority | 0 |
| opened | 1796298606 |
| kind | - |

> Moved out of the Hermes kanban board when the team retired it (2026-12-04).
> The body below is the card exactly as it stood; the trail after it is its comment history.

---

**Epic. Do NOT release this card** - it is a tracking card for the world-generation rewrite; the work is its child cards. Release children, not this.

Plan of record: `docs/plans/worldgen-rewrite/README.md` (lands via the docs card). Design of record: `docs/research/grid-map-mutation.md` (2026-12-01) - the grid is generated once and then CHANGED, so the terrain becomes state instead of a pure function of the seed.

## Why the rewrite

The PO's requirement is that the terrain itself can change after world creation. That single requirement invalidates the current architecture: today the map is never stored (`e18970b` - "the seed is the save"), every tile is recomputed from the spec, and `GeneratedMap.CanonicalSignature` IS the world identity, so a client purges its cache on spec change and has no way to see an edit. A world with a hole somebody dug has nowhere to live in that design.

## What is ALREADY delivered - do not rebuild any of it

Verified against `origin/develop` (`609596d`):

| piece | where | state |
|---|---|---|
| ordered pass ids (P1 terrain sample, P6 settlement siting, P7 land use, P8 roads) | `Generation/PassIdentity.cs` | delivered |
| per-chunk pass contract + layer buffers | `Generation/PassContracts.cs` (`IChunkPass`, `ChunkLayers`, `ChunkBuffer`, `PassContext`) | delivered |
| Rule 1 - no global RNG, positional hashing `Random(pass, purpose, x, y)` | `PassContext.Random` / `WorldRandom.Positional` | delivered |
| Rule 2 - fields then tiles (argmax land use, terrain model) | `TerrainModelBuilder`, `LandUseModel`, `LotZoningPass` | delivered |
| global coarse models (terrain, settlement siting, roads, land use, raster plan) | the `PassContext` model properties | delivered |
| chunk-lazy reads with an in-memory chunk cache | `TileGrid` (`classify` + `chunkRenderer` + `Dictionary<long,TileFlags[]>`) | delivered |
| spec hash over every generation parameter | `MapGenerator.ComputeSignature` | delivered |

So the rewrite is **not** a from-scratch generator. The gap is storage and mutation: there is no journal, no compaction, no chunk revisions, no terrain write path, and the tiles are not state.

## Phases (children)

| phase | scope | exit criterion |
|---|---|---|
| P1 `t_...` | chunk store + journal + compaction + revisions behind today's generator; fuzz reload-equality | identical tiles for a fixture spec, identical chunk bytes on the wire, save in single-digit MB |
| P2 `t_7ca233fb` + `t_b58c278c` | per-chunk revision + `/api/map/chunks/versions?since=` (server), revision-keyed disk cache (client) | one building placement moves exactly one chunk revision; client refetches exactly that chunk |
| P3 | terrain mutation command layer (validate, append delta, keep intent as metadata) | rejected command appends nothing; an accepted one is visible to a second client without a spec change |
| P4 | persistence v1 + migration: format / generator / per-pass versions, journal segments, every spec parameter stored explicitly | reload equality under fuzz stays green in CI |
| P5 | neighbourhood passes (8-tile halo) - erosion, coastal smoothing | halo-independence test: doubled halo yields identical interior |
| P6 | world resize + delta quarantine | grow is append-only; shrink quarantines rather than deletes |

P3-P6 are NOT carded yet on purpose: each one's shape depends on the phase before it (the command layer needs P1's journal contract; persistence needs the real store). Card them when their predecessor lands - a card written now against an unwritten store is fiction, and a released card will implement it.

## Standing constraints for every child

- **The game must keep working between phases** (PO: "it must work before being performant"). No phase may leave the client unable to draw the map.
- **Small increments, one PR per phase**, `<type>/<handle>/<slug>`, checkpoints every ~10 min.
- **A pure-function world is still the fallback**: with an empty journal and no baked chunks, every phase must reproduce today's world byte for byte. That is the safety net that makes this reversible.
- The three version numbers (`format` / `generator+pass manifest` / `editRevision`) are independent by design - do not collapse them.
- Visual verdict belongs to adriano or the PO; a phase's acceptance includes a screenshot where the world reads the same as before (P1) or shows the edit (P3).

## Open PO decisions (the plan's recommended defaults are pre-filled; a PO answer overrides)

1. Does the world ever need to SHRINK? - recommended: grow-only for now, shrink deferred to P6.
2. Is undo a product feature or a dev tool? - recommended: dev tool in P3, no per-player attribution.
3. May terrain from two generator versions coexist? - recommended: yes (the research doc's own §7 recommendation).
4. Terraforming scope - recommended: ground covers only (pave/soil); water level and elevation stay world-owned.

## Trail (kanban comments, oldest first)

**tech-leader** — 1796299082

PLAN OF RECORD LANDED: dd92cbd (PR #243) - docs/plans/worldgen-rewrite/README.md + STATUS.md, one row in ROADMAPS.md. Docs card t_f1668f34 completed and unlinked from this epic (it would otherwise have kept the epic's dependency graph closed). Children now: t_9815847d (P1 - chunk store/journal/compaction/revisions, the first executable phase) and the P2 pair t_7ca233fb + t_b58c278c. P3-P6 stay uncarded until P1 lands, because their shape depends on P1's journal contract.

**tech-leader** — 1796299224

FOUNDATION THIS EPIC BUILDS ON — delivered cards, do NOT redo or delete. A reader who wants to know what already exists in world generation should read these, not re-derive it: t_cad4e6db (world(gen) 1/6: pass framework + determinism harness), t_78ce706d (2/6 terrain, hydrology, climate — passes 1-5), t_70007ebe (3/6 settlement siting + argmax density), t_795f93ec (4/6 road hierarchy — pass 8), t_cc0d9dc0 (5/6 rasteriser + dressing — pass 9), t_f3efec37 (6/6 palette / land-use colouring), t_3e570f76 (cut the PRODUCTION generator over to that pipeline — this is why GeneratorVersion is 13), t_45575daf (phase 1: generation as a pure function of the coordinate), t_13759437 and t_2409859e (the O(area) cost that made 'regenerate on restore' expensive), t_b6e741a2 (the research doc that made 'never store tiles' the ruling).

NOT DELETED, DELIBERATELY: none of them. 228 done cards are the delivered record the roadmap docs cite, and this rewrite is an extension of that work, not a repudiation of it — the pass framework, positional hashing and the global coarse models are all reused as-is (see the plan's 'What is ALREADY delivered' table). The 9 archived cards are already out of the active board.

ONE LIVE CARD WHOSE PREMISE THE REWRITE MOVES: t_f7475eed (perf: ChunkTerrain.Dominant loses its O(1) path on pipeline worlds). It stays parked on the PO's 'generator before perf' ruling and must be RE-SCOPED, not deleted, once P1 lands — P1 replaces the read path it measures (`base ⊕ deltas` instead of the current chunk scan), so its numbers and its fix will both need re-deriving. Do not release it before P1.

**tech-leader** — 1796301882

PO RULINGS 2026-12-03 (recorded here as the plan's §7 requires — these override the recommended defaults): (1) NO SHRINK - grow-only, P6 dropped unless revived. (2) NO UNDO as a product feature, but the journal must keep the intent beside the delta so undo CAN be implemented later without a format migration; no undo code now. (3) NO DUAL GENERATOR VERSIONS - one passManifest per world, 'we don't care for now'; a generator change means a migration or a regenerated world, and P4 must NOT build an in-world version seam. (4) TERRAFORMING = GROUND COVERS ONLY (pave/soil); water level and elevation stay world-owned. P1 has been given these as a binding comment before dispatch.

