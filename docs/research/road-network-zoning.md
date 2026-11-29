# Road networks that read as natural — zoning, algorithms, and where the geometry belongs

**Author:** Solution Researcher · **Date:** 2026-11-29
**Card:** `t_cfa433ae` — *research(map): road networks read as natural — boulevards, residential grids, nature with few roads*
**Status:** research + recommendation. **Nothing implemented.** No art proposed, no balance touched.

---

## 0. The answer to the question you most want answered: the **server** owns the road geometry

Not the client. And this is not a preference — it is already structurally true, and the client is the
one currently out of line.

- The server has a canonical, versioned, seed-deterministic generator: `Genelife.Domain/Map/MapGenerator.cs`
  (`GeneratorVersion = 3`), which classifies every tile into `TileFlags` (`Land | Road | Occupied |
  Reserved | Water`) and assigns `MapZone` per lot.
- Its identity is **`ComputeSpecHash` = SHA256(`MapId | GeneratorVersion | seed | options`)**
  (`MapGenerator.cs:223-249`). Clients receive that hash in `MapManifest.SpecHash` and in
  `MapOverview.SpecHash`, and validate `TileEncodingVersion` — the browser client already gates on
  `manifest.specHash`.
- The browser client renders **only** what the server sends: `MapTileRun` runs of `TileFlags` plus
  `MapOverview` dominant-terrain runs. It has no generator of its own.

The desktop client is the exception. `scripts/City/CityGen.cs` is an independent world generator —
richer than the server's (landmarks, a meandering river, distance-banded zones, 10-tile lots) but
**different**: `CityGen.Zone` has `Park | Plaza | Industrial`, while the server's `MapZone` has
`Residential | Commercial | Education | Civic | Mixed` and no spatial logic at all (zones are assigned
by *lot index order*, `MapGenerator.cs:185-191`, i.e. by quota, not by location).

So today the two clients disagree about what the world is. A road-network change made in `CityGen`
would fix the PO's complaint in the Godot client and leave the browser client unchanged — which makes
the disagreement worse, not better. **The change has to land in `MapGenerator`, and `CityGen` has to
become a renderer of the server's macro structure (or disappear once the desktop client is live-only).**

That is why this document lives in the **GeneLife** repository and not in `GeneLife.Desktop`: it is
about the geometry owner, and the geometry owner is the server.

---

## 1. What the code does today — both generators, side by side

| | Server (`MapGenerator`) | Desktop placeholder (`CityGen`) |
|---|---|---|
| Road rule | `roadX += spacing` / `roadY += spacing` lattice, `spacing = RoadSpacing` (≈ 24, derived from `BuildingFootprints.MaxDimension + 1`) | `tx % Minor == 0 \|\| ty % Minor == 0`, `Minor = 32`, `RoadMajor` every `Major = 256` |
| Uniform over the whole extent? | **yes** — the same loop runs over all bounds | **yes** — pure modular arithmetic, no zone input |
| Zones | `MapZone` per lot, assigned by lot index (quota shares: 50/25/10/15) | `ZoneAt` by **distance from centre** (bands at 0.18 / 0.55 of half-extent) + 8 % parks on a 1024-tile hash |
| Terrain | `BuildWaterMask` — seeded, `WaterFraction = 0.02` | `RiverY` — a deterministic sine river, 90 tiles wide |
| Landmarks | none | four hand-placed (tower, stadium, temple, monument) |
| Buildings | `BuildingPlacementService` + footprints | `Classify` lots of 10 tiles, size by zone |
| Seed discipline | `new SimulationRandom(seed).For("map-generation")` | `Hash(x, y)` — a fixed-coefficient integer hash, seed baked into a constant (`Seed = 1337`) |

Two things follow that matter for every candidate below:

1. **The uniformity is not a bug in one place; it is in both.** The server's lattice is the one that
   ships to both clients, so the PO's complaint is fundamentally a `MapGenerator` complaint.
2. **`CityGen` already contains the settlement structure the zoning question asks about** —
   distance-from-centre bands. That is the reusable input. What it lacks is any *coupling* between
   zoning and the road rule: `Classify` checks roads **before** it consults `ZoneAt`, so a park is cut
   by streets like a downtown block, and a wilderness tile 10,000 tiles from the centre still gets a
   street at every 32nd tile.

---

## 2. The performance claim, tested — the lattice buys less than you were told

The brief states the regularity has a performance purpose: "the regular lattice is what keeps the
far end of the zoom range drawable and cheap". I checked what the far-zoom path actually consumes, and
it does not depend on lattice alignment:

- Far zoom is served by **`MapOverview`**: `Columns × Rows` (one pixel per **chunk**, 64 tiles),
  carrying `MapOverviewRun` horizontal runs of *dominant terrain*
  (`Genelife.Contracts/Dtos/MapChunkDtos.cs:101-120`).
- The desktop client's cartogram tier is `MapTierA.BuildCartogram(MapOverview)` — it *rasterises the
  server's overview*. `CityImages.BuildOverview()` (placeholder path) is the same idea at 32-tile blocks.
- Neither path samples a lattice. Both **aggregate terrain per block and keep the dominant value**.
  That works identically for an irregular network: a block that is 40 % boulevard and 55 % park still
  has a dominant terrain.

So the honest form of the constraint is not "regular roads keep far zoom cheap" but **three measurable
costs that irregular geometry can inflate**:

1. **RLE run density on the wire.** `MapTileRun` is `(X, Y, Length)` per row. A lattice produces long
   equal runs with predictable breaks; a diagonal boulevard splits a row into shorter runs. This is the
   real, quantifiable cost — bytes per chunk, and it is directly measurable today.
2. **Dominant-terrain ambiguity in the overview.** A block split 50/50 between road and land has no
   dominant value; the cartogram starts to flicker between neighbours at far zoom. Regular lattices
   avoid this by construction because road blocks are a minority everywhere.
3. **Per-tile classification cost.** On the server, `ClassifyTile` must stay effectively O(1) per tile
   (`MapGenerator.cs:66-76`). A global optimisation cannot be evaluated per tile — see §5, this is what
   rejects the tensor-field family.

None of these is fatal, but all three must be *measured* before committing, which is §8.

---

## 3. The determinism contract a candidate must satisfy

Not negotiable, per the card:

- **Seed-reproducible, not merely stable.** The server's streams are named deterministic sequences —
  `new SimulationRandom(seed).For("map-generation")` — so any new randomness must draw from a *named*
  stream, never from `Random`, `Guid`, iteration order, `DateTime`, or floating-point accumulation
  order that can vary with thread interleaving.
- **`ComputeSpecHash` must change when the layout changes**, and the version must bump
  (`GeneratorVersion`), because the hash is the clients' proof they are rendering the same world.
  Any candidate that makes the hash depend on something not in the spec string breaks that proof.
- **Cross-client agreement.** Both clients must derive the same tiles from the same inputs; no
  candidate may require client-local tuning constants that are not part of the spec.
- **Pure classification.** Because chunks are generated on demand, the per-tile function must be
  computable from a **small, precomputed structure** (a segment list, a region polygon set, a density
  function) — not from a global solve performed at tile time.

---

## 4. Zoning inputs — prefer what world generation already knows

Available today, in order of how cheaply they can be reused:

| Input | Where it lives now | Reuse verdict |
|---|---|---|
| Distance from city centre | `CityGen.ZoneAt` (bands 0.18 / 0.55); not on the server | **Best base.** Cheap, deterministic, no new state, and it already produces centre/inner/fringe |
| Coarse hash noise | `CityGen.Hash(tx / ZoneCell, ty / ZoneCell)`; `SimulationRandom` on the server | **Use for irregularity.** Gives per-region variation without spatial coupling |
| Water / river | `BuildWaterMask` (server), `RiverY` (client) | **Must feed road suppression** — the PO asked for nature with few roads, and a road that ignores a river is the least believable case |
| Landmarks | `CityGen.Landmarks` only | Keep as anchors: boulevards should *radiate* toward them |
| Building/lot structure | `MapLot`, `BuildingFootprints`, `MinLotTiles` | Determines what a *local* street must serve; a residential grid pitch is already implied by `RoadSpacing` |
| `MapZone` enum | `Residential, Commercial, Education, Civic, Mixed` | **Schema gap**: no `Park`/`Plaza`/`Industrial`/`Wilderness`, so a spatial "nature" region cannot be expressed without extending the enum and every consumer of it |

**Recommendation for the input:** a **density field** `D(x, y) ∈ [0,1]` evaluated from the existing
distance bands, modulated by the existing coarse hash and **multiplied down by terrain costs** (water
and steep/impassable flags). Density then selects, per region, *which* road generator runs — it does
not draw anything itself. That keeps determinism trivial (all inputs are already pure functions) and
needs no new persistent world state.

---

## 5. Candidates, judged

### A. Hierarchical road classification over a density field (arterial → collector → local) — **recommended**

The classical answer, and the one the literature's surveys put first for *planned-but-varied* cities:
a small skeleton of arterials (few, long, connecting centres and landmarks), collectors subdividing the
area each arterial serves, and local streets only inside regions whose density says "settled"
(Sun et al.'s "raster / radial / mixed" pattern classes; Parish & Müller 2001 use the same hierarchy
inside extended L-systems).

- **Determinism:** excellent. The skeleton is a *stored segment list* derived from seed + density; per-tile
  classification is "is this tile within 1 tile of a segment in my chunk's segment subset" — O(segments
  near the chunk), not O(world).
- **Perf:** best of all candidates. It *reduces* road tiles in nature regions, which shrinks the
  `MapOverview` road share and shortens nothing (lattice rows stay long where the grid remains).
- **Fit:** matches the PO's four bullets exactly — boulevards in centres, grid kept in residential,
  irregular elsewhere, almost none in nature.
- **Cost:** the largest single piece of design work of the realistic options (~2–4 days server-side
  including tests), because it changes `MapZone` semantics, `MapGenerator` and the overview.

### B. Terrain-cost-weighted routing for the rural/sparse tier (least-cost paths between settlements) — **recommended as a component of A, not as the whole network**

Roads as least-cost paths across a cost field that penalises water, forest and distance. This is what
makes "nature with few roads" *believable* rather than merely absent: the few roads that do exist go
somewhere, and they bend around obstacles.

- **Determinism:** good, provided the pathfinder is deterministic and tie-broken by a seeded stream
  (A* with deterministic neighbour order and a named tie-break stream is reproducible).
- **Perf:** bounded if run at *region* granularity (hundreds of paths, not millions of tiles), and the
  result is stored as segments — the same representation as A, so the per-tile cost is identical.
- **Fit:** perfect for the two goals the lattice cannot serve: sparse rural connectivity and
  river avoidance (bridges only where the cost allows).
- **Cost:** ~1 day on top of A, given A already stores segments.

### C. Voronoi / organic subdivision — **partial: rural lanes only**

Seeded site points, Delaunay/Voronoi edges as lanes. Excellent organic grain, deterministic, cheap.
But it produces no hierarchy — no boulevard, no grid — so on its own it fails the PO's first and third
bullets. Use it, if at all, as the generator for the lowest-density tier *inside* A.

### D. L-systems / grammar rewriting — **rejected**

Deterministic and cheap, and historically the backbone of procedural cities (Parish & Müller 2001). But
its output reads as *self-similar*, not as *zoned*: the same rewrite rules that make a convincing
suburb make a convincing wilderness, which is precisely the uniformity complaint in a new costume.
Getting district character out of it requires so much external zoning that the grammar stops being the
interesting part. **Rejected: it reproduces the defect's shape (uniformity by construction) with more
machinery than the density field needs.**

### E. Tensor-field guided streets (Chen et al. 2008, and the multi-agent variants) — **rejected**

The highest-quality published results for natural-looking networks, and the family that most literally
solves "less regular geometry". Rejected on our constraints, not on quality:

- **It is a global field solve.** Orientation is defined over the whole domain and integrated; there is
  no per-tile evaluation. Our chunks are generated on demand and the server already generates the map
  as a whole (`SimulationEngine.cs:338`) but tiles are classified by a pure function — porting a tensor
  solve into that shape is a rewrite of the map pipeline, not a generator change.
- **Determinism is fragile in practice**: field integration with floating-point accumulation and
  smoothing is order-sensitive; making it bit-reproducible across machines needs fixed-point or a
  canonical accumulation order, i.e. extra engineering that the density-field approach does not need.
- **Cost:** weeks, for visual gain the PO cannot see until real art lands (flat placeholder tiles).

**Rejected: a global optimisation where the architecture requires a pure per-tile function.**

### F. Space colonisation (attraction-point growth) — **rejected as primary, acceptable as a rural detail**

Produces the most organic inter-city networks of anything surveyed. But it is an iterative growth
process whose result depends on relaxation iterations and neighbourhood searches — a global simulation
by nature. Making it deterministic is possible (seeded point sets, fixed iteration counts) but the
result cannot be evaluated per tile; it would have to be run once and stored as segments. At that point
it is B with extra steps and less control. **Rejected as primary; if rural grain needs more character
than B gives, run it once per rural region and store the segments — the storage shape is already there.**

---

## 6. Recommendation

**One tiered network, three region classes, one compact stored structure.**

1. **Region classification (macro, cheap).** Extend `MapZone` to carry what the PO is asking for and
   what the server cannot currently express: add `Park`, `Industrial`, `Wilderness` (and keep
   `Residential`, `Commercial`, `Education`, `Civic`, `Mixed`). Assign it **spatially** — centre-distance
   bands (already in `CityGen.ZoneAt`) modulated by the existing coarse hash — instead of by lot index.
   This is the single change that makes the rest expressible.
2. **Density field.** `D(x,y)` from region class + distance + terrain cost (water, forest). No storage;
   a pure function of the inputs, seeded.
3. **Road generation per region class:**
   - **Core / commercial:** arterials radiating from the centre to landmarks, ring collectors, dense
     local grid (the current `RoadSpacing` lattice, retained deliberately — the PO *wants* this here).
   - **Residential:** the current lattice, unchanged, at `RoadSpacing`. This is why the perf story does
     not regress: the bulk of the settled area keeps the regular structure the RLE and the overview
     both like.
   - **Industrial / fringe:** coarser lattice (larger pitch) + a few routing-driven links (B).
   - **Park / nature:** **no lattice**. Only least-cost routed lanes connecting neighbouring settlements
     (B), zero roads inside large parks and across water except at bridges.
4. **Representation:** generate once per world, store as a **segment list** (a few hundred to a few
   thousand segments) with a class tag, plus the region map. `Classify` becomes: region lookup → density
   → "near segment?" for the non-grid classes → else the existing lot/building logic. Per-tile cost
   stays O(1)-amortised because the segment list is bucketed by chunk.
5. **Where it lands:** `MapGenerator` + `MapZone` + `MapOverview` on the server, `GeneratorVersion` bump,
   `ComputeSpecHash` unchanged in *form* (the new options must be in the spec string). The desktop
   `CityGen` is rewritten as a **renderer** of the same macro structure — a placeholder until the client
   is live-only. **The browser client needs no change**, which is the test of whether the ownership
   answer was taken seriously.

---

## 7. Rejected alternatives, in one line each

| Rejected | Why |
|---|---|
| L-system grammars | deterministic and cheap, but self-similar by construction — the same uniformity in a new costume |
| Tensor-field street modelling | highest-quality published results, but a global field solve where our architecture needs a pure per-tile function; bit-reproducibility needs extra work; weeks of cost for placeholder-art payoff |
| Space colonisation as the primary generator | a global iterative simulation; once made deterministic and stored it is cost-weighted routing with less control |
| Voronoi subdivision as the whole network | organic grain, no hierarchy — produces no boulevard and no residential grid, failing two of the PO's four bullets |
| Fixing the lattice in `CityGen` only | leaves the browser client on the uniform lattice — makes the two clients disagree more than they already do |
| Per-tile noise threshold ("roads become sparse far from centre") | cheapest of all, and the one I expect to be proposed as a shortcut — rejected because it gives sparse *noise*, not a network: roads stop connecting anything, and boulevards cannot emerge from per-tile randomness |

---

## 8. What must be measured before committing

Nothing is committed on taste. In order:

1. **Wire cost (the real perf risk).** Bytes per chunk and `MapTileRun` count, today's lattice vs the
   proposed tiered network, at three sample regions (core, residential, nature). Threshold: no worse than
   **+20 %** bytes per chunk in the settled regions; nature regions should get *smaller*. Method: run the
   generator on both options and count runs — no client needed.
2. **Overview fidelity at far zoom.** Percentage of blocks with ambiguous dominant terrain (no value
   ≥ 55 %), lattice vs tiered. Threshold: **< 2 %** ambiguous blocks, and no visible flicker at max dezoom.
3. **Per-tile classification cost.** `Classify` microseconds before/after, per region class, to prove the
   segment bucketing keeps it flat. Threshold: **no more than 2×** today, and no growth with world size.
4. **Cross-client agreement.** Same seed, same options → identical `specHash` and identical chunk bytes
   from two independent runs. This is a hard gate: a mismatch invalidates the whole candidate.
5. **Generation time and memory** for a full 32000² world, since the segment list and region map are new
   precomputed state. Threshold: server startup budget must not visibly regress; the list is hoped to be
   a few hundred KB, which must be confirmed.
6. **Determinism under parallelism**, if generation ever moves off a single thread: two runs with different
   thread counts must produce identical bytes.

---

## 9. Two corrections to the brief

Both matter for the estimate, so I would rather say them:

1. **`CityGen.Block` does not exist.** I grepped the whole `scripts/` tree of `GeneLife.Desktop` for
   `Block` and found no symbol. The coarse tier is not defined as `CityGen.Block × TilePx`; on the
   placeholder path it is `CityGen.Minor` (32 tiles) per pixel in `CityImages.BuildOverview()`, and on the
   live path it is **one pixel per chunk** in `MapOverview` (`Columns × Rows`, 64 tiles per pixel).
2. **So the coarse tier's assumptions are not what the brief expects** — it does not assume an 8×8 tile
   block, it assumes a *dominant terrain per chunk*. That tier survives a zoning change unharmed;
   what a zoning change can disturb is the **dominance itself** (measurement 2 above), and the wire
   runs (measurement 1).

---

## 10. Sources and files read

**This repository (server) @ `a8fd6af`:**
- `Genelife.Domain/Map/MapGenerator.cs` — lattice roads, `BuildWaterMask`, `AssignZones` (by lot index),
  `ComputeSpecHash`, `GeneratorVersion = 3`
- `Genelife.Domain/Map/MapGenerationOptions.cs` — `RoadSpacing`, `BlockPadding`, `WaterFraction`, zone shares
- `Genelife.Domain/Map/MapZone.cs`, `TileFlags.cs`, `MapLot.cs`, `BuildingFootprints.cs`
- `Genelife.Contracts/Dtos/MapChunkDtos.cs` — `MapManifest.SpecHash`, `MapTileRun`, `MapOverview`/`MapOverviewRun`
- `Genelife.Application/Services/SimulationEngine.cs:338`, `:8351`; `BuildingPlacementService.cs:161` —
  generation entry points
- `docs/research/world-scale-migration-32000.md`, `building-sizing-and-world-scale.md` — prior rulings this
  must not contradict

**`GeneLife.Desktop` @ `91f07c9` (placeholder client):**
- `scripts/City/CityGen.cs` — modular road rule, distance-banded `ZoneAt`, `Landmarks`, `RiverY`, `Hash`
- `scripts/City/CityTileset.cs`, `CityImages.cs`, `CityChunkManager.cs`
- `scripts/Map/MapTierA.cs` — cartogram rasterisation; `MapDtos.cs` — wire types

**Literature:**
- Parish, Y. I. H. & Müller, P. (2001). *Procedural Modeling of Cities.* SIGGRAPH. — L-systems + hierarchy.
- Chen, G., Esch, G., Wonka, P., Müller, P. & Zhang, E. (2008). *Interactive Procedural Street Modeling.*
  ACM TOG 27(3), Art. 103. — tensor fields guiding street networks; inputs are water/park maps, which is
  the same input vocabulary GeneLife already has.
- Sun, J. et al. (2002). Road pattern templates (population-based, raster, radial, mixed) — the pattern
  taxonomy the region classes map onto.
- Multi-agent tensor-field road generation with density/intersection-spacing indices (ISPRS Archives
  XLVIII-4/W5-2022) — hierarchical subdivision driven by planning indices.
- Space-colonisation road generation (attraction-point growth) — organic, global, evaluated as candidate F.