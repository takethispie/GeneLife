# Road networks that read as natural — zoning, algorithms, and where the geometry belongs

**Author:** Solution Researcher · **Date:** 2026-11-29
**Card:** `t_cfa433ae` — *research(map): road networks read as natural — boulevards, residential grids, nature with few roads*
**Status:** research + recommendation. **Nothing implemented.** No art proposed, no balance touched.

> **Corrections note.** This revision fixes factual errors in the first draft: the server's
> `MapGenerator` is at **`GeneratorVersion = 4`** (not 3), its spec signature is the private
> **`ComputeSignature`** method (there is no `ComputeSpecHash`), water is a **pure predicate**
> (`WaterField`, not `BuildWaterMask`), and **`CityGen.Block = 8` does exist** — the coarse block
> tier is implemented in the desktop client. Every code claim below was re-verified against
> `Genelife` `@ a8fd6af` (server) and `GeneLife.Desktop` `@ 592fe92` (client).

---

## 0. The answer to the question that decides everything else: the **server** owns the road geometry

Not the client. This is already structurally true, and the two clients disagree today only because
one of them still carries a legacy local generator.

- The server has a canonical, versioned, seed-deterministic generator:
  `Genelife.Domain/Map/MapGenerator.cs`. It classifies every tile into `TileFlags`
  (`Land | Road | Occupied | Reserved | Water`) and assigns a `MapZone` per lot.
- Its identity is a **spec signature** — `ComputeSignature` (`MapGenerator.cs:334-360`) =
  `SHA256("MapGenerator|" + GeneratorVersion + "|" + MapId + ... + generation params)`. Clients
  receive it as `MapManifest.SpecHash` and `MapOverview.SpecHash` (`MapChunkDtos.cs:22,109,136`)
  and cache/purge on it. `GeneratorVersion` is **4** (`MapGenerator.cs:32`).
- **The browser client has no generator at all.** It renders only server data: `MapTileRun` runs
  of `TileFlags` (`clients/browser/src/simulation/map/rle-decoder.ts`, `Road = 2`), plus
  `MapOverview` dominant-terrain runs → cartogram (`src/simulation/map/map-tier-a.ts`,
  `buildCartogram` — "cannot see tiles ... built from the overview raster ALONE").
- **The desktop client already consumes the same protocol** on its live path — `scripts/Map/
  MapSession.cs` (fetch the manifest once + the overview once → Tier A; batched chunk requests),
  `MapChunkCache.cs`, `MapTransport.cs`, `MapTierA.cs` (the Tier-A cartogram), `MapViewport.cs`.
  It *also* still ships a **legacy local generator**, `scripts/City/CityGen.cs`, which
  `CityChunkManager.cs` draws as a placeholder — richer than the server (landmarks, a sine river,
  distance-banded zones, 10-tile lots) but **divergent**: `CityGen.Zone` has
  `Residential | Commercial | Industrial | Park | Plaza`, while the server's `MapZone` has
  `Residential | Commercial | Education | Civic | Mixed` and no spatial logic at all (zones are
  assigned by **lot index**, i.e. by quota, `MapGenerator.cs:283-303`).

**Consequence.** A road-network change written into `CityGen` would fix the PO's complaint in the
desktop placeholder city and leave the browser client — and the sim's own world — on the uniform
lattice, making the two clients disagree *more*. **The change must land in `MapGenerator`**, which
is what the manifest + chunk + overview protocol already serves to both clients and what the
simulation itself uses (`SimulationEngine.cs:8549` `new MapGenerator().Generate(...)`; `:373`
`MapContext.Generate`). `CityGen` must become a renderer of that macro structure, or disappear when
the desktop client is live-only.

That is why this document lives in the **GeneLife** repository, not in `GeneLife.Desktop`.

---

## 1. What the code does today — both generators, side by side

| | Server (`MapGenerator`) | Desktop legacy placeholder (`CityGen`) |
|---|---|---|
| Road rule | `Mod(tile.X, spacing) == 0 \|\| Mod(tile.Y, spacing) == 0` → `Land \| Road` (`MapGenerator.cs:77-79`), `spacing = RoadSpacing` (default `BuildingFootprints.MaxDimension + 1` = **24**) | `tx % Minor == 0 \|\| ty % Minor == 0` (`CityGen.cs:179-184`), `Minor = 32`, `RoadMajor` every `Major = 256` |
| Uniform over the whole extent? | **yes** — the predicate is coordinate-only, no zone input | **yes** — pure modular arithmetic, no zone input |
| Zones | `MapZone` per lot, **by lot index / quota** (50/25/10/15, `MapGenerator.cs:283-303`) | `ZoneAt` by **distance from centre** (bands 0.18 / 0.55 of half-extent) + 8 % parks on a 1024-tile hash (`CityGen.cs:155-170`) |
| Water | `WaterField` — a **pure predicate**: splitmix-style hash threshold, expected `WaterFraction` (default 0.02), dry in the centre 1/8 and off the road grid (`MapGenerator.cs:118-239`) | `RiverY` — a deterministic sine river, ~90 tiles wide (`CityGen.cs:119-125`) |
| Landmarks | none | four hand-placed (tower, stadium, temple, monument) (`CityGen.cs:96-102`) |
| Buildings | `BuildingPlacementService` + footprints | `Classify` lots of 10 tiles, size by zone |
| Seed discipline | `MapOptions.Seed` feeds the spec + the water hash | `Hash(x,y)` — fixed-coefficient integer hash, seed baked as `Seed = 1337` |
| Coarse tier | none client-side; the **live** far-zoom tier is the server's `MapOverview` (1 pixel per 64-tile chunk, dominant terrain) | a **local block tier**: `CityGen.Block = 8` (one cell = 8×8 source tiles), drawn by `CityChunkManager.BuildChunk(block:true)` via `CityGen.ClassifyBlock` |

Two things follow, and they matter for every candidate below:

1. **The uniformity is in both generators.** The server's lattice is the one that ships to both
   clients, so the PO's complaint is fundamentally a `MapGenerator` complaint.
2. **`CityGen` already contains the settlement structure the zoning question asks about** —
   distance-from-centre bands. That is the reusable input. What it lacks is any *coupling* between
   zoning and the road rule: `Classify` checks roads **before** it consults `ZoneAt`, so a park is
   cut by streets like a downtown block, and a wilderness tile 10,000 tiles from the centre still
   gets a street every 32nd tile. The server is worse still: it has no spatial zone concept at all.

---

## 2. The performance premise, tested — the lattice buys less than the brief assumes

The brief states the regularity has a performance purpose: "the regular lattice is what keeps the
far end of the zoom range drawable and cheap". I checked what the far-zoom path actually consumes:

- On the **live** path, far zoom is served by **`MapOverview`** — `Columns × Rows` (one pixel per
  **chunk**, 64 tiles) carrying `MapOverviewRun` horizontal runs of *dominant terrain*
  (`MapChunkDtos.cs:134-156`). The browser (`map-tier-a.ts`) and the desktop (`scripts/Map/
  MapTierA.cs`, `BuildCartogram`, `:90`) both rasterise *that*.
- The legacy desktop city path has a separate **block tier** (`CityGen.Block = 8`) whose
  `ClassifyBlock` is explicitly documented to survive by majority vote, with street lines
  preserved (`CityGen.cs:247-278`).

Neither path *samples lattice alignment*. Both **aggregate terrain per cell and keep the dominant
value** (or, for streets, a preserved line). That works identically for an irregular network: a
block that is 40 % boulevard and 55 % park still has a dominant terrain.

So the honest form of the constraint is not "regular roads keep far zoom cheap" but **three
measurable costs that irregular geometry can inflate**:

1. **RLE run density on the wire.** `MapTileRun` is `(X, Y, Length, Flags)` per row. A lattice
   produces long equal runs with predictable breaks; a diagonal boulevard splits a row into shorter
   runs. This is the real, quantifiable cost — bytes per chunk — and it is directly measurable today.
2. **Dominant-terrain ambiguity in the overview.** A block split ~50/50 between road and land has no
   dominant value; the cartogram starts to flicker between neighbours at far zoom. Regular lattices
   avoid this by construction because road cells are a minority everywhere.
3. **Per-tile classification cost.** On the server, `Classify` must stay effectively O(1) per tile
   (`MapGenerator.cs:65-82`). A global optimisation cannot be evaluated per tile — see §5, this is
   what rejects the tensor-field family.

None of these is fatal, but all three must be *measured* before committing (§8).

---

## 3. The determinism contract a candidate must satisfy

Not negotiable, per the card:

- **Seed-reproducible, not merely stable.** Any new randomness must draw from a *named*,
  seed-derived stream (the server already uses `MapOptions.Seed` for the spec and the water hash) —
  never `Random`, `Guid`, iteration order, `DateTime`, or floating-point accumulation order that can
  vary with thread interleaving.
- **`ComputeSignature` must change when the layout changes**, and `GeneratorVersion` must bump
  (`MapGenerator.cs:22-32` says so explicitly: the signature hashes the spec, so leaving the version
  behind would let two different worlds share a signature that lies). Any candidate that makes the
  signature depend on something not in the spec string breaks that proof.
- **Cross-client agreement.** Both clients must derive the same tiles from the same inputs; no
  candidate may require client-local tuning constants absent from the spec.
- **Pure classification.** Because chunks are generated on demand, the per-tile function must be
  computable from a **small, precomputed structure** (a segment list, a region set, a density
  function) — not from a global solve performed at tile time.

---

## 4. Zoning inputs — prefer what world generation already knows

Available today, in order of how cheaply they can be reused:

| Input | Where it lives now | Reuse verdict |
|---|---|---|
| Distance from city centre | `CityGen.ZoneAt` (bands 0.18 / 0.55); **not** on the server | **Best base.** Cheap, deterministic, no new state; already produces centre / inner / fringe |
| Coarse hash noise | `CityGen.Hash(tx / ZoneCell, ty / ZoneCell)`; the server's `WaterField.Noise01` | **Use for irregularity** — per-region variation without spatial coupling |
| Water | `WaterField` (server, pure predicate); `RiverY` (client) | **Must feed road suppression** — the PO asked for nature with few roads, and a road that ignores a river is the least believable case |
| Landmarks | `CityGen.Landmarks` only | Keep as anchors: boulevards should *radiate* toward them |
| Lot / footprint structure | `MapLot`, `BuildingFootprints`, `MinLotTiles`, `RoadSpacing` | Determines what a *local* street must serve; a residential grid pitch is already implied by `RoadSpacing` |
| `MapZone` enum | `Residential, Commercial, Education, Civic, Mixed` | **Schema gap**: no `Park` / `Industrial` / `Wilderness`, so a spatial "nature" region cannot be expressed without extending the enum (and every consumer of it) |

**Recommendation for the input:** a **density field** `D(x, y) ∈ [0,1]` evaluated from the existing
distance bands, modulated by the existing coarse hash and **multiplied down by terrain costs**
(water, and any future impassable flag). Density then selects, per region, *which* road generator
runs — it does not draw anything itself. All inputs are already pure functions of the coordinate,
so determinism is trivial and no new persistent world state is needed.

---

## 5. Candidates, judged

### A. Hierarchical road classification over a density field (arterial → collector → local) — **recommended**

The classical answer, and the one the literature's surveys put first for *planned-but-varied*
cities: a small skeleton of arterials (few, long, connecting centres and landmarks), collectors
subdividing the area each arterial serves, and local streets only inside regions whose density says
"settled" (Sun et al.'s pattern classes; Parish & Müller 2001 use the same hierarchy inside extended
L-systems).

- **Determinism:** excellent. The skeleton is a *stored segment list* derived from seed + density;
  per-tile classification is "is this tile within 1 tile of a segment in my chunk's segment subset?"
  — O(segments near the chunk), not O(world).
- **Perf:** best of all candidates. It *reduces* road tiles in nature regions, which shrinks the
  `MapOverview` road share; lattice rows stay long where the grid remains.
- **Fit:** matches the PO's four bullets exactly — boulevards in centres, grid kept in residential,
  irregular elsewhere, almost none in nature.
- **Cost:** the largest single piece of design work of the realistic options (~2–4 days server-side
  including tests), because it changes `MapZone` semantics, `MapGenerator` and the overview.

### B. Terrain-cost-weighted routing for the rural/sparse tier (least-cost paths between settlements) — **recommended as a component of A**

Roads as least-cost paths across a cost field that penalises water, forest and distance. This is what
makes "nature with few roads" *believable* rather than merely absent: the few roads that exist go
somewhere, and they bend around obstacles.

- **Determinism:** good, provided the pathfinder is deterministic and tie-broken by a seed-derived
  stream (A* with deterministic neighbour order and a named tie-break stream is reproducible).
- **Perf:** bounded if run at *region* granularity (hundreds of paths, not millions of tiles); the
  result is stored as segments — the same representation as A, so the per-tile cost is identical.
- **Fit:** perfect for the two goals the lattice cannot serve: sparse rural connectivity and river
  avoidance (bridges only where the cost allows).
- **Cost:** ~1 day on top of A, given A already stores segments.

### C. Voronoi / organic subdivision — **partial: rural lanes only**

Seeded site points, Delaunay/Voronoi edges as lanes. Excellent organic grain, deterministic, cheap.
But it produces no hierarchy — no boulevard, no grid — so on its own it fails the PO's first and
third bullets. Use it, if at all, as the generator for the lowest-density tier *inside* A.

### D. L-systems / grammar rewriting — **rejected**

Deterministic and cheap, and historically the backbone of procedural cities (Parish & Müller 2001).
But its output reads as *self-similar*, not as *zoned*: the same rewrite rules that make a convincing
suburb make a convincing wilderness, which is precisely the uniformity complaint in a new costume.
Getting district character out of it requires so much external zoning that the grammar stops being the
interesting part. **Rejected: it reproduces the defect's shape (uniformity by construction) with more
machinery than the density field needs.**

### E. Tensor-field guided streets (Chen et al. 2008, and multi-agent variants) — **rejected**

The highest-quality published results for natural-looking networks, and the family that most literally
solves "less regular geometry". Rejected on our constraints, not on quality:

- **It is a global field solve.** Orientation is defined over the whole domain and integrated; there
  is no per-tile evaluation. Our chunks are generated on demand and `Classify` is a pure function —
  porting a tensor solve into that shape is a rewrite of the map pipeline, not a generator change.
- **Determinism is fragile in practice**: field integration with floating-point accumulation and
  smoothing is order-sensitive; bit-reproducibility across machines needs fixed-point or a canonical
  accumulation order — extra engineering the density-field approach does not need.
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
   what the server cannot express: add `Park`, `Industrial`, `Wilderness` (keeping `Residential`,
   `Commercial`, `Education`, `Civic`, `Mixed`). Assign it **spatially** — centre-distance bands
   (already in `CityGen.ZoneAt`) modulated by the existing coarse hash — instead of by lot index.
   This is the single change that makes the rest expressible.
2. **Density field.** `D(x,y)` from region class + distance + terrain cost (water, and any forest
   flag). No storage; a pure function of inputs, seeded.
3. **Road generation per region class:**
   - **Core / commercial:** arterials radiating from the centre to landmarks, ring collectors, dense
     local grid (the current `RoadSpacing` lattice, retained deliberately — the PO *wants* this here).
   - **Residential:** the current lattice, unchanged, at `RoadSpacing`. This is why the perf story
     does not regress: the bulk of the settled area keeps the regular structure the RLE and the
     overview both like.
   - **Industrial / fringe:** coarser lattice (larger pitch) + a few routing-driven links (B).
   - **Park / nature:** **no lattice**. Only least-cost routed lanes connecting neighbouring
     settlements (B); zero roads inside large parks and across water except at bridges.
4. **Representation:** generate once per world, store as a **segment list** (a few hundred to a few
   thousand segments) with a class tag, plus the region map. `Classify` becomes: region lookup →
   density → "near segment?" for the non-grid classes → else the existing lot/building logic.
   Per-tile cost stays O(1)-amortised because the segment list is bucketed by chunk.
5. **Where it lands:** `MapGenerator` + `MapZone` + the overview on the server; bump
   `GeneratorVersion` and add the new options to the `ComputeSignature` spec string. The desktop
   `CityGen` is rewritten as a **renderer** of the same macro structure — a placeholder until the
   client is live-only. **The browser client needs no change**, which is the test of whether the
   ownership answer was taken seriously.

---

## 7. Rejected alternatives, in one line each

| Rejected | Why |
|---|---|
| L-system grammars | deterministic and cheap, but self-similar by construction — the same uniformity in a new costume |
| Tensor-field street modelling | highest-quality published results, but a global field solve where our architecture needs a pure per-tile function; bit-reproducibility needs extra work; weeks of cost for placeholder-art payoff |
| Space colonisation as the primary generator | a global iterative simulation; once made deterministic and stored it is cost-weighted routing with less control |
| Voronoi subdivision as the whole network | organic grain, no hierarchy — produces no boulevard and no residential grid, failing two of the PO's four bullets |
| Fixing the lattice in `CityGen` only | leaves the browser client and the sim on the uniform lattice — makes the two clients disagree more than they already do |
| Per-tile noise threshold ("roads become sparse far from centre") | cheapest of all, and the one I expect to be proposed as a shortcut — rejected because it gives sparse *noise*, not a network: roads stop connecting anything, and boulevards cannot emerge from per-tile randomness |

---

## 8. What must be measured before committing

Nothing is committed on taste. In order:

1. **Wire cost (the real perf risk).** Bytes per chunk and `MapTileRun` count, today's lattice vs the
   proposed tiered network, at three sample regions (core, residential, nature). Threshold: no worse
   than **+20 %** bytes per chunk in the settled regions; nature regions should get *smaller*. Method:
   run the generator on both options and count runs — no client needed.
2. **Overview fidelity at far zoom.** Percentage of blocks with ambiguous dominant terrain (no value
   ≥ 55 %), lattice vs tiered. Threshold: **< 2 %** ambiguous blocks, and no visible flicker at max
   dezoom.
3. **Per-tile classification cost.** `Classify` microseconds before/after, per region class, to prove
   the segment bucketing keeps it flat. Threshold: **no more than 2×** today, and no growth with world
   size.
4. **Cross-client agreement.** Same seed, same options → identical `SpecHash` and identical chunk
   bytes from two independent runs. This is a hard gate: a mismatch invalidates the whole candidate.
5. **Generation time and memory** for a full 32000² world, since the segment list and region map are
   new precomputed state. Threshold: server startup budget must not visibly regress; the list is hoped
   to be a few hundred KB, which must be confirmed.
6. **Determinism under parallelism**, if generation ever moves off a single thread: two runs with
   different thread counts must produce identical bytes.

---

## 9. Corrections to the brief (and to the first draft of this doc)

1. **`CityGen.Block` does exist** — `public const int Block = 8` (`scripts/City/CityGen.cs:78`), and
   the coarse **block tier is implemented** in the desktop client (`CityChunkManager.BuildChunk`
   with `block:true`, `CityGen.ClassifyBlock`, `CityTileset.Build(CityGen.Block * CityGen.TilePx)`).
   The first draft of this document wrongly claimed the symbol did not exist; it had read an older
   desktop revision (`91f07c9`, before the coarse-tileset work landed in `592fe92`).
2. **Two coarse tiers exist, not one.** The **live** far-zoom tier is the server's `MapOverview`
   (1 pixel per 64-tile chunk, dominant terrain). The legacy desktop city path *additionally* has the
   8×8-tile block tier above. Both *aggregate*, and neither depends on lattice alignment — so both
   survive a zoning change unharmed. What a zoning change can disturb is the **dominance itself**
   (measurement 2) and the wire runs (measurement 1), not the tiers.
3. **The brief's framing "CityGen is deterministic and client-side" is true of `CityGen`, but
   `CityGen` is not where the geometry both clients render lives.** That is the server's
   `MapGenerator`, behind the manifest + chunk + overview protocol, and the browser has no generator
   at all. This is the single most consequential correction: it decides that any future work lands in
   `Genelife`, not `GeneLife.Desktop`.

---

## 10. Sources and files read

**This repository (server) @ `a8fd6af`:**
- `Genelife.Domain/Map/MapGenerator.cs` — lattice `Classify` (`:65-82`), `WaterField` (`:118-239`),
  `BuildLots` (`:241-275`), `AssignZones` by lot index (`:283-303`), `ComputeSignature` (`:334-360`),
  `GeneratorVersion = 4` (`:32`)
- `Genelife.Domain/Map/MapGenerationOptions.cs` — `RoadSpacing = BuildingFootprints.MaxDimension + 1`
  (= 24), `WaterFraction = 0.02`, zone shares; `BuildingFootprints.MaxDimension = 23`
- `Genelife.Domain/Map/MapZone.cs`, `TileFlags.cs`, `MapLot.cs`
- `Genelife.Contracts/Dtos/MapChunkDtos.cs` — `MapManifest.SpecHash` (`:22`), `MapTileRun`,
  `MapOverview` (`:134`) / `MapOverviewRun` (`:146`); `MapChunkProtocol.cs` — chunk grid + zoom tiers
- `Genelife.Application/Services/SimulationEngine.cs:373,8549` — generation entry points
- `docs/research/world-scale-migration-32000.md`, `building-sizing-and-world-scale.md` — prior rulings
- `docs/api/map-protocol.md` — the manifest/chunk/overview contract both clients read

**`GeneLife.Desktop` @ `592fe92` (the client):**
- `scripts/City/CityGen.cs` — modular road rule (`:179-184`), distance-banded `ZoneAt` (`:155-170`),
  `Landmarks` (`:96-102`), `RiverY` (`:119-125`), `Hash`, `Block = 8` (`:78`), `ClassifyBlock` (`:247-278`)
- `scripts/City/CityChunkManager.cs` — local chunk streaming (tile + block tiers)
- `scripts/Map/MapSession.cs`, `MapChunkCache.cs`, `MapTransport.cs`, `MapTierA.cs` (`:90`),
  `MapViewport.cs` — the **live server-consuming** path; `docs/map-protocol-client.md`

**`clients/browser` (the browser client):**
- `src/simulation/map/chunk-protocol.ts`, `rle-decoder.ts` (`Road = 2`), `map-tier-a.ts`
  (`buildCartogram`), `src/render/map/tileset.ts` (`roadMaskAt` neighbour autotiling) — server-data
  only; no generator.

**Literature:**
- Parish, Y. I. H. & Müller, P. (2001). *Procedural Modeling of Cities.* SIGGRAPH. — L-systems + hierarchy.
- Chen, G., Esch, G., Wonka, P., Müller, P. & Zhang, E. (2008). *Interactive Procedural Street
  Modeling.* ACM TOG 27(3), Art. 103. — tensor fields guiding street networks.
- Sun, J. et al. (2002). Road pattern templates (population-based, raster, radial, mixed) — the pattern
  taxonomy the region classes map onto.
- Multi-agent tensor-field road generation with density / intersection-spacing indices (ISPRS Archives
  XLVIII-4/W5-2022) — hierarchical subdivision driven by planning indices.
- Space-colonisation road generation (attraction-point growth) — organic, global — evaluated as candidate F.
