# World-generation rewrite — a grid that is generated once and then changed

**Status:** plan for PO review · **Design of record:** [`docs/research/grid-map-mutation.md`](../../research/grid-map-mutation.md) (2026-12-01) · **Epic card:** `t_3317cc46`

**Scope:** the server's world generation and the storage that backs it — `Genelife.Domain/Map/Generation/`,
`MapGenerator`, `TileGrid`, the map read API, and the world save. **Not in scope:** rendering and art,
buildings-as-entities, simulation logic, and the client UI.

---

## 1. The requirement, and why it is a rewrite

The PO's requirement is that the terrain itself can change after world creation: the grid is generated
in passes at creation, and afterwards **it is edited**. That single requirement invalidates the current
architecture rather than extending it, because today the map has no state at all:

- the map is never stored (`e18970b`, "the seed is the save") — every tile is recomputed from the spec;
- `GeneratedMap.CanonicalSignature` (a spec hash) **is** the world's identity, and a client purges its
  cache when it changes — so an edit has no way to be seen, and no revision to be seen under;
- `TileGrid` caches chunks **in memory only**, on the assumption that a chunk is byte-stable for a spec.

A world with a hole somebody dug has nowhere to live in that design. `grid-map-mutation.md` answers it with
three layers — a **base** that stays a pure function of the spec, an append-only **journal** of tile deltas,
and **baked chunks** once a chunk's deltas are compacted — plus three independent version numbers
(format / generator+pass manifest / edit revision).

## 2. What is ALREADY delivered — do not rebuild any of it

Verified against `origin/develop` (`609596d`), not against memory:

| piece | where | state |
|---|---|---|
| ordered pass ids (P1 terrain sample, P6 settlement siting, P7 land use, P8 roads) | `Generation/PassIdentity.cs` | delivered |
| per-chunk pass contract and layer buffers | `Generation/PassContracts.cs` — `IChunkPass`, `ChunkLayers`, `ChunkBuffer`, `PassContext` | delivered |
| **Rule 1** — no global RNG stream, positional hashing per pass | `PassContext.Random(pass, purpose, x, y)`, `WorldRandom.Positional` | delivered |
| **Rule 2** — passes write fields, tiles are derived (argmax / threshold) | `TerrainModelBuilder`, `LandUseModel`, `LotZoningPass` | delivered |
| the global coarse class (one pass over a coarse model, sampled by chunk passes) | `TerrainModel`, `SettlementSitingModel`, `RoadNetworkModel`, `LandUseModel`, `RasteriserPlan` on `PassContext` | delivered |
| chunk-lazy reads with an in-memory chunk cache | `TileGrid` (`classify` + `chunkRenderer` + `Dictionary<long, TileFlags[]>` under one lock) | delivered |
| spec hash over every generation parameter | `MapGenerator.ComputeSignature` (`GeneratorVersion = 13`) | delivered |
| RLE chunk encoding on the wire | `MapChunkProtocol` (`TileEncodingVersion = 1`) | delivered |

**So this is not a from-scratch generator.** The expensive half — deterministic per-pass identity, field-based
generation, the coarse global models, the chunk read path — is already there and in use. The gap is
**storage and mutation**:

| missing | consequence today |
|---|---|
| no journal, no baked chunks | the terrain cannot hold an edit |
| no chunk revision | nothing can express "this chunk changed" (`t_7ca233fb` is the card that adds it) |
| tiles are not persisted | a save cannot carry terrain, and generator changes silently rewrite every world |
| no terrain write path | mutations do not exist; building placement sits on an immutable grid |
| no neighbourhood class (halo) | erosion / coastal smoothing are impossible without cross-chunk seams |
| no per-pass version in a save | a pass change cannot be scoped to the worlds it actually affects |

## 3. Target architecture (one paragraph, so every phase can be checked against it)

**Base** = `(spec, chunkCoord) → tiles`, unchanged in concept and still never stored. **Journal** = append-only
`(chunkKey, tileIndex, value, revision)` records, amended only through a **command** that validates first, so a
rejected command appends nothing. **Baked chunks** = palette + packed-bit records written when a chunk's delta
count crosses the compaction threshold, which then free their journal entries. Reads are `base ⊕ deltas`, or the
baked record. Addresses are **chunk-local** (`idx = (y & 63) * 64 + (x & 63)`), never `y * width + x`, so growing
the world is append-only. Three versions — `formatVersion`, `generatorVersion + passManifest`, `editRevision` —
answer three different questions and are never collapsed into one.

## 4. Phases

Each phase is **independently landable and leaves the game working** (PO standing rule: it must work before it is
performant). Each ends with the world still drawing in the client.

### P1 — chunk store, journal, compaction, revisions (behind today's generator)

The research doc's "smallest slice" (§12): build the store while the generator is still the one we have.
No behaviour change is intended, which is exactly why it is reviewable.

- `ChunkStore`: per-chunk palette + bit-packed indices (4-bit floor, 12-bit ceiling), chunk-local indexing.
- `TileJournal`: append-only deltas, fenced by `editRevision`, truncatable after compaction.
- `materialise(chunk)` = base ⊕ deltas (or fork from the baked record); `compact(chunk)` = bake, then drop deltas.
- Compaction threshold: **the smaller of 512 entries or 20 % of the chunk** (512 in practice).
- Per-chunk revision counters, fed from one monotonic global source.

**Exit criterion (PO correction 2026-12-03 — this is a REWORK, not a refactor):** the tiles are *allowed* to
differ from today's output, so equality with `develop` is **not** a gate and no palette or pass may be tuned to
match old output. The store must be **transparent to its own base** — `decode(encode(tiles)) == tiles` on the
4/8/12-bit paths, and `base ⊕ deltas == baked record` bit for bit — and bit-exact against **its own** output on
the reload-equality fuzz test (random edits, random compactions, save, reload). Regeneration determinism still
passes over 1,000 chunk-order shuffles, compaction stays idempotent, edge sampling stays silent, the client still
draws the world, and a save at 1 M edits / 10 % touched chunks lands in single-digit MB. **Any difference from
today's served tiles is reported in the PR with the code that decided it** — an undocumented difference is the
failure, not the difference itself.

### P2 — the diff channel (already carded: `t_7ca233fb` server, `t_b58c278c` client)

Per-chunk revision in the chunk payload, plus `GET /api/map/chunks/versions?specHash&x0..y1&since=R` returning
`{unchanged}` or `{changed:[[cx,cy,rev]]}`. The client caches chunks on `(specHash, revision)` on disk.
Those two cards are this phase and are **absorbed by this plan, not duplicated by it** — they stay the work items.

**Exit criterion:** one building placement moves exactly one chunk's revision; a client sees `changed` for that
chunk only and refetches exactly it.

### P3 — the mutation command layer

Every mutation is a command, never a direct tile write: bounds, terrain legality (no building on deep water), no
severed transport link, no orphaned entity after terraforming. Validation happens **before** the append, so the
journal never holds a half-applied edit. The authoritative record is the **materialised delta**; the **intent**
(`Pave`, `Terraform`, `PlaceBuilding`, `Zone`) is stored beside it for undo, audit and tooling — replay is never
authoritative, because one generator change would silently produce different ground.

**Exit criterion:** a rejected command leaves journal length and revisions unchanged; an accepted one is visible to
a second client with no spec change (screenshot); undo works as a **dev tool** (recommended default, see §7).

### P4 — persistence v1 and the migration policy

The save carries `formatVersion`, `generatorVersion`, `passManifest`, the full spec (every parameter explicitly,
never a nullable options object falling back to a `Default` instance), `editRevision`, chunk records and journal
segments. Restoring an old save either runs a registered per-pass migration or keeps the old pass implementation
for already-baked chunks — so a world may legitimately contain terrain from two generator versions, with a seam
where it was explored.

**Exit criterion:** reload equality under fuzz stays green in CI; a save written before a pass change restores
with that pass's *old* baked chunks intact and only newly materialised chunks using the new pass.

**PO ruling 2026-12-03 overrides the two-version half of this phase (card `t_8710f338`):** one world carries
exactly one `generatorVersion` + `passManifest`. A save whose generator differs from the running build is
**refused** with both versions named and "regenerate the world" — no seam, no per-chunk generator
provenance. The exit criterion that binds the delivered phase is therefore: reload equality under fuzz;
a schema-18 spec-only save restores with no edits; the explicit spec reproduces its canonical signature or
the restore names the changed field; and a bumped `generatorVersion` in a fixture is refused.

### P5 — the neighbourhood class (halo)

Materialise a chunk plus an **8-tile halo**, discard the margin — 1.56× the cost of a local pass
(`(64+16)² / 64²`). This is what makes erosion and coastal smoothing possible without a seam at every chunk border.

**Exit criterion:** the halo-independence property test — generating a chunk with a *doubled* halo produces
identical interior tiles, proving no neighbour state leaks beyond 8 tiles.

### P6 — resize and quarantine (deferred, PO decision §7.1)

Growing the map is append-only and nearly free given chunk-local addressing. Shrinking must **quarantine** deltas
outside the new bounds rather than delete them, and relocate or retire entities by a rule the PO agrees to.

## 5. Standing constraints

- **The store is transparent, the generator is not frozen.** With an empty journal and no baked chunks, every
  phase must serve exactly what its own base produces — the store may never alter a tile. That, not equality with
  today's output, is the safety net: the rewrite is expected to change the world (PO ruling 2026-12-03, "this is a
  rework"), so no phase may treat a difference from `develop` as a defect, and none may tune output to match it.
  A difference is reported with the code that decided it.
- **No phase may regress what the client draws.** Acceptance for a visible change is a screenshot, not a green suite.
- **One PR per phase**, branch `<type>/<handle>/<slug>`, checkpoint commits every ~10 minutes.
- **Chunk-local indexing only.** A global `y * width + x` index makes world size part of the data layout.
- **Three versions, never one.**

## 6. Non-goals

- Rewriting the pass **implementations** (terrain, roads, settlement, zoning) beyond what P5 needs. They are
  delivered, deterministic and pinned by goldens; touching them buys nothing for this requirement.
- Interiors, floors as a map axis, and volumetric chunks — deferred by `t_7ca233fb` AMENDMENT 3 and unchanged here.
- Compression work beyond zstd for saves and LZ4 for per-tick deltas (the research doc's own choices).
- Client-side simulation or client authority of any kind.

## 7. Open decisions for the PO (recommended defaults pre-filled)

| # | question | recommended | why |
|---|---|---|---|
| 1 | Does the world ever need to **shrink**? | **No, grow-only for now** | growing is append-only and free with chunk-local addressing; shrinking needs an entity rule and a quarantine policy that buys nothing yet |
| 2 | Is **undo** a product feature or a dev tool? | **Dev tool** (P3) | product undo needs per-player attribution and a retention policy on the journal; that is a product decision with a cost, not a free layer |
| 3 | May terrain from **two generator versions** coexist? | **Yes** | otherwise every generator change becomes a mandatory world migration; the seam appears only where the world was explored |
| 4 | **Terraforming scope** | **Ground covers only** (pave / soil) | water level and elevation are global fields; letting players move them is a much larger commitment than letting them pave |

A PO answer overrides the default and is recorded in the epic card; the default stands until then.

## 8. Risks, stated so they can be argued with

- **Save size creep.** The estimate rests on a 10 % touched-chunk rate. The measurement in P1 is the check; if a
  realistic world exceeds ~50 MB, the palette width and compaction threshold need a sweep before P4.
- **Two-generator-version worlds** are ugly in theory and fine in practice — but only if the seam is *found* by
  tooling rather than by a player. P4's exit criterion is the check.
- **The rewrite can be interleaved with features**, because P1 changes no behaviour. That is deliberate: the world
  keeps working, and the PO's ranking (working before performant, small increments) is respected.
- **Unbounded journal on a hot chunk** is a real failure mode; the compaction threshold is the control, and P1's
  fuzz test with random compactions is what proves it.
