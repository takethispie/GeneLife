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
  receive it as `MapManifest.SpecHash` and `MapOverview.SpecHash` (`MapChunkDtos.cs`)
  and cache/purge on it. `GeneratorVersion` is **4** (`MapGenerator.cs:32`).
- **The browser client has no generator at all.** It renders only server data: `MapTileRun` runs
  of `TileFlags` (`clients/browser/src/simulation/map/rle-decoder.ts`, `Road = 2`), plus
  `MapOverview` built-density-class runs (encoding v2) → cartogram (`src/simulation/map/map-tier-a.ts`,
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
| Coarse tier | none client-side; the **live** far-zoom tier is the server's `MapOverview` (1 pixel per 64-tile chunk, built-density class v2) | a **local block tier**: `CityGen.Block = 8` (one cell = 8×8 source tiles), drawn by `CityChunkManager.BuildChunk(block:true)` via `CityGen.ClassifyBlock` |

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
  **chunk**, 64 tiles) carrying `MapOverviewRun` horizontal runs of a **built-density class**
  (encoding v2, `MapChunkDtos.cs`). The browser (`map-tier-a.ts`) rasterises *that*. (v2 replaced
  the original single *dominant terrain* per cell, which was degenerate: roads are ~3.5% of tiles
  and can never dominate a 4,096-tile chunk, so every cell collapsed to `Land` and the whole map
  rendered as one flat rectangle at far zoom — card `t_1d79ec9c`.)
- The legacy desktop city path has a separate **block tier** (`CityGen.Block = 8`) whose
  `ClassifyBlock` is explicitly documented to survive by majority vote, with street lines
  preserved (`CityGen.cs:247-278`).

Neither path *samples lattice alignment*. The legacy path **aggregates terrain per cell and keeps
the dominant value** (or, for streets, a preserved line); the live overview now aggregates the
built fraction instead. The dominant-value form works identically for an irregular network: a
block that is 40 % boulevard and 55 % park still has a dominant terrain.

So the honest form of the constraint is not "regular roads keep far zoom cheap" but **three
measurable costs that irregular geometry can inflate**:

1. **RLE run density on the wire.** `MapTileRun` is `(X, Y, Length, Flags)` per row. A lattice
   produces long equal runs with predictable breaks; a diagonal boulevard splits a row into shorter
   runs. This is the real, quantifiable cost — bytes per chunk — and it is directly measurable today.
2. **Overview class ambiguity.** A block split ~50/50 between two density bands sits near a
   threshold; the cartogram can flicker between neighbours at far zoom. The live overview now
   quantises the built fraction, which is monotone in the lattice density, so the ambiguity is a
   thin threshold boundary rather than the whole map.
3. **Per-tile classification cost.** On the server, `Classify` must stay effectively O(1) per tile
   (`MapGenerator.cs:65-82`). A global optimisation cannot be evaluated per tile — see §5, this is
   what rejects the tensor-field family.

None of these is fatal, but all three must be *measured* before committing (§8).

> **Re-measured 2026-11-29 (§11.7)** with the lattice relaxed: the wire cost *falls* (core −15.5 %, residential
> −17.4 %), the overview ambiguity is 0.00 % for every candidate, and the only real cost is per-tile classification
> (+1.84× before the district table). The premise in the paragraph above that the lattice's regularity is what keeps
> these costs down is **wrong in practice**: fewer, irregular streets are cheaper than a uniform grid.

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

> **AMENDED 2026-12-01 — see §12.** Item 3 of this section — the road generation per region, specifically the *arterials radiating from the centre to landmarks*, the *ring collectors*, and the retained core/residential lattice — is **superseded by §12**, which makes the trunk classes **trees** over settlements and landmarks, confines the grid to the residential fabric, and forbids rings and any centre-distance class selection. Kept verbatim for the record.

> **AMENDED 2026-11-29 — see §11.** Measured on the shipped generator, the sentence below that keeps the
> residential lattice "unchanged" is the one that produced the PO's "there is still the ugly grid": 93.6 % of
> road tiles in a 768-tile window at the origin are still the plain `RoadSpacing(24)` lattice. §11 revises
> §6.3's residential and core lattice rules, adds the missing width hierarchy and the ring ladder, and
> re-runs the §2 / §8 numbers. Everything below is kept as written, for the record.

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

> **Re-run 2026-11-29 — see §11.7** (all six measurements, against the shipped `GeneratorVersion 6` world). The
> thresholds below still stand; the results are in §11.7.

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
   (1 pixel per 64-tile chunk, built-density class v2). The legacy desktop city path *additionally* has the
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
  `MapOverview` / `MapOverviewRun`; `MapChunkProtocol.cs` — chunk grid + zoom tiers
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

**This amendment (§11, `t_4598e8a7`, 2026-11-29):**

> **AMENDMENT (tech-leader, 2026-12-01, card `t_4c7044cd`): `tools/measure-t4598e8a7/` has been REMOVED from
> the tree.** It dereferenced `GeneratedMap.RoadNetwork` - the LEGACY lattice, which is null for every
> pipeline world (`GeneratorVersion` 7 and later) - so it could only ever measure a legacy world, and it now
> throws. The original text is kept as written: they record what the harness was, and its output remains
> committed under `docs/research/evidence/relaxed-lattice-measurements.txt` and the
> `docs/research/evidence/relaxed-*.png` evidence images. Only the instrument is gone. Recover it with
> `git log --diff-filter=D -- tools/measure-t4598e8a7` for the commit that deleted it. Note it measured
> `GeneratorVersion` 6 at 32000x32000: an older generator at an extent the product no longer ships
> (the default is now 16000x16000, and the generator is 8).
- `tools/measure-t4598e8a7/Program.cs` + `measure.csproj` — the harness that measured every number in §11
  (one real 32000² world, six lattice rules over the same water/region/segment inputs, plus the evidence PNGs).
- `docs/research/evidence/relaxed-lattice-measurements.txt` — the harness output this section quotes.
- `docs/research/evidence/relaxed-{Baseline,Prune,Districts,Warp,DistrictPitch}-768.png`,
  `…-{Baseline,Districts}-4096.png`, `relaxed-ring-inner-1024.png`, `relaxed-core-rings-6144.png`.
- `GeneLife.Desktop @ ae55ac8`: `scripts/City/CityChunkManager.cs` (`UseBlockTier` `:104`, `CellsPerChunkFor`),
  `scripts/City/CityGen.cs` (`ClassifyBlock` `:195`, `IsStreetLine`), `scripts/Diag/FrameMetrics.cs`.
- `GeneLife.Desktop` `docs/perf/draw-call-attribution.md` (@godot-dev, card `t_19b92776`, PR #41) — the measured
  attribution of the 13 → 3,984 draw-call jump to `scripts/Map/GenosView.cs`, quoted in §11.6.

**Literature:**
- Parish, Y. I. H. & Müller, P. (2001). *Procedural Modeling of Cities.* SIGGRAPH. — L-systems + hierarchy.
- Chen, G., Esch, G., Wonka, P., Müller, P. & Zhang, E. (2008). *Interactive Procedural Street
  Modeling.* ACM TOG 27(3), Art. 103. — tensor fields guiding street networks.
- Sun, J. et al. (2002). Road pattern templates (population-based, raster, radial, mixed) — the pattern
  taxonomy the region classes map onto.
- Multi-agent tensor-field road generation with density / intersection-spacing indices (ISPRS Archives
  XLVIII-4/W5-2022) — hierarchical subdivision driven by planning indices.
- Space-colonisation road generation (attraction-point growth) — organic, global — evaluated as candidate F.

---

## 11. Amendment, 2026-11-29 — "there is still the ugly grid": revised recommendation

> **AMENDED 2026-12-01 — see §12.** This amendment's §11.4.1 (majors continuous across the whole settled area) and §11.4.3 (the six-rung ring ladder) are **superseded by §12**: a lattice everywhere plus rings around a centre is exactly the read the PO rejects. Kept verbatim for the record.

**Card:** `t_4598e8a7` — *design(map): the settled lattice is still one grid end to end* (PO complaint, relayed
by tech-leader).
**Supersedes:** §6 item 3 (road generation per region), specifically the two bullets that keep the core and
residential lattice "unchanged", and the §6.4 note that calls the lattice tile cost a perf win. §6 is kept
verbatim above; where this section disagrees, this section wins.
**Measured against:** `MapGenerator` `GeneratorVersion 6`, 32000×32000, seed 1, `MapGenerationOptions.Default`,
SpecHash `FC97B4555B52A3A9688CC5B6C73EF532A33E00B6FCF5C3DDAD984EC0B0ECEECF`. (tech-leader's `E4BD3E1D…` is a
different seed; the *ratios* below are seed-independent, the exact figures are not.)

> **AMENDMENT (tech-leader, 2026-12-01, card `t_4c7044cd`): `tools/measure-t4598e8a7/` has been REMOVED from
> the tree.** It dereferenced `GeneratedMap.RoadNetwork` - the LEGACY lattice, which is null for every
> pipeline world (`GeneratorVersion` 7 and later) - so it could only ever measure a legacy world, and it now
> throws. The original text is kept as written: they record what the harness was, and its output remains
> committed under `docs/research/evidence/relaxed-lattice-measurements.txt` and the
> `docs/research/evidence/relaxed-*.png` evidence images. Only the instrument is gone. Recover it with
> `git log --diff-filter=D -- tools/measure-t4598e8a7` for the commit that deleted it, then
> `git show <commit>^:tools/measure-t4598e8a7/Program.cs`. Note it measured `GeneratorVersion` 6 at 32000x32000:
> an older generator at an extent the product no longer ships (default is now 16000x16000, generator 8).
**Harness:** `tools/measure-t4598e8a7` — `dotnet run -c Release --project tools/measure-t4598e8a7` (report) and
`… -- images <dir>` (evidence PNGs, committed under `docs/research/evidence/relaxed-*.png`). One real world is
generated; every candidate is then evaluated over the **same** water predicate, the **same** region field and
the **same** segment list, so the only variable between columns is the lattice rule.
**Status:** research + revised spec. **Nothing implemented.**

### 11.1 What the settled area is today — the complaint, quantified

768×768 tiles centred on the origin, 1:1 (the window tech-leader probed):

| measure | today |
|---|---|
| road tiles (% of window) | **8.7 %** |
| road tiles that are the plain 24-lattice | **93.6 %** |
| road tiles drawn by a segment (arterial / ring / lane) | 6.9 % |
| rows+columns that are one **unbroken street across the whole window** | **64** (every 24th row and column) |
| block pitch along a row (p50 / p95 / max) | 24 / 24 / 24 — **one value** |
| dead ends per 1,000 lattice tiles | 0.00 |
| road density at +0 / +3000 / +6000 / +9000 / +12000 / +13500 on x | 10.1 / 8.4 / 6.1 / 6.2 / 4.5 / 2.9 % |

Two things follow, and they are the whole diagnosis:

1. **Zoning works; the lattice does not.** Density falls 3.5× from centre to edge and reaches zero in nature, but
   the *texture* of everything settled is one pitch, one width, no hierarchy. The window is 100 % core region and
   still reads as graph paper, because size and width are constant.
2. **`RoadClass` is computed and thrown away.** 960 arterial, 832 collector, 3,380 industrial-link and 2,266
   nature-lane segments are stored, and every one of them rasterises to **one tile**. `MapTileRun` carries
   `TileFlags` only (`Land | Road | Water | Occupied | Reserved`); `RoadClass` never reaches the wire, so no
   client can render a hierarchy even if it wanted to. A boulevard is the same two bytes as a back alley.

### 11.2 Why this section does not simply "make the grid irregular"

`MapGenerator.BuildLots` (`.cs:259`) *is* the 24-grid: a lot is the rectangle
`[roadX+1 … roadX+23] × [roadY+1 … roadY+23]`, and `WaterField.IsWater` deliberately only ever fires on a
lattice line so a lot interior stays dry and buildable. Move a street off a multiple of 24 and every lot on that
line has a road through the middle of it. That is measured, not argued (§11.8): the warp candidate puts a street
inside **100 % of parcels**; the per-district pitch/offset candidate **99 %**.

So the lattice has three separable properties, and only one of them is the problem:

| property | keeps lots valid? | is it what the PO is complaining about? | verdict |
|---|---|---|---|
| streets lie **on** the 24-grid | required by `BuildLots` + the water invariant | no — nobody sees "aligned to multiples of 24" | **keep** |
| streets are the **same pitch everywhere** | yes | **yes** — this is the graph-paper read | **change** |
| streets are the **same width everywhere** | yes | **yes** — no hierarchy, ring collectors invisible | **change** |

That is the amendment in one sentence: **keep the alignment, vary the grain and the width.** Any candidate that
moves the geometry off the grid is a `MapGenerator` + `BuildLots` + water-invariant rewrite, which this card's
"small increment" constraint excludes — and §11.8 shows it is also the *expensive* option on the wire.

### 11.3 The candidates, measured

Six rules over the same world. `Districts` is the recommendation; the others are the alternatives the card asked
to weigh. Window = 768² at the origin, 1:1; "fullRows" = rows+cols that are one unbroken street across the window;
"distinct pitch" = distinct gaps between consecutive streets along a scanline.

| variant | what it does | road % | on 24-grid | dead ends /1k | fullRows | distinct pitch |
|---|---|---|---|---|---|---|
| **Baseline** | today | 8.7 | 94 % | 0.00 | 64 | 3 |
| **Prune** | drop a deterministic fraction (90/55/30 % kept by region) of every lattice line, per 120-tile cell | 7.8 | 93 % | 0.27 | 32 | 4 |
| **PruneWide** | Prune + 120-tile majors 2 tiles wide + arterials/rings 3 tiles wide | 10.8 | 69 % | 0.00 | 52 | 6 |
| **Districts** ✅ | PruneWide + one *character per neighbourhood* (pitch 24 or 48, keep 0.45–0.98) with wavy district edges + a 6-ring ladder | 11.3 | 63 % | 0.22 | 61 | **7 (24/48/96)** |
| **Warp** | displace the lattice by a smooth ±6-tile field: gently curving streets, spacing drifting 18–30 | 8.8 | 22 % | 5.11 | 4 | 3 |
| **DistrictPitch** | per-192-tile cell: pitch ∈ {20,24,28} and a random phase offset | 8.9 | 7 % | 7.18 | 0 | 7 |

Reading the table:

- **Prune** removes streets but adds no structure. Road share drops 10 %, and 0.27 dead ends/1,000 appear — streets
  that stop in the middle of nothing. Visually it is the same grid with random holes (image
  `relaxed-Prune-768.png`), which is "less grid" but not "more city".
- **Districts** is the only candidate that changes *block size* (24 / 48 / 96 all present in one window) while
  keeping connectivity (0.22 dead ends/1,000 — 23× better than Warp) and adding hierarchy (two width classes and
  six rings).
- **Warp** is the most organic geometry and the worst implementation: 78 % of its road tiles are off the global
  grid (i.e. through parcels), 5.11 dead ends/1,000 from the rasterised curve, and +10…+15 % wire bytes (§11.7).
- **DistrictPitch** is the textbook "jitter spacing and offset" answer and the worst of all: 99 % of parcels cut,
  7.18 dead ends/1,000, +16…+18 % wire bytes, and streets that do not meet at district seams.

### 11.4 The revised spec

Four changes, all closed-form, all seed-derived, none of them new persistent state.

**11.4.1 A district lattice instead of a uniform one (the core change).**

> **AMENDED 2026-12-01 — see §12.** The "majors continuous across the whole settled area" lattice below is **superseded by §12** (a grid only in the residential fabric; the trunk classes are trees).
Keep the 24-grid. Replace "every 24th line exists" with "every 24th *or 48th* line exists, and only some of
them":

- **Major streets** — every `MajorPitch = 120` tiles (5 blocks), **continuous across the whole settled area, two
  tiles wide**. These are never pruned. They carry connectivity and give the eye a hierarchy at every zoom.
- **Local lines** — a line is present inside a neighbourhood with probability `q`, and at the neighbourhood's own
  pitch `p ∈ {24, 48}`. One neighbourhood is one character, chosen once from the seed:

  | region | character A | character B | character C |
  |---|---|---|---|
  | Core | pitch 24, q 0.95 (35 %) | pitch 24, q 0.60 (35 %) | pitch 48, q 0.90 (30 %) |
  | Residential | pitch 24, q 0.92 (28 %) | pitch 24, q 0.55 (34 %) | pitch 48, q 0.85 (38 %) |
  | Industrial | pitch 48, q 0.55 (40 %) | pitch 96, q 0.85 (60 %) | — |
  | Nature | no lattice (unchanged) | | |

- **Neighbourhood size** `DistrictCell = 480` tiles (4 majors), and — this matters more than it sounds — the
  district index is read from a **warped** coordinate (±90 tiles, one smooth noise field), so a district boundary
  is a wavy line. With a rectangular district index the map turns into a checkerboard of square patches
  (`relaxed-Districts-4096.png` before/after is exactly that difference).
- Everything is a pure function of `(x, y, seed)`; the presence test is one 64-bit hash per (line, district) pair,
  and can be precomputed into a ~4.5 k-entry district table (§11.7, per-tile cost).

**11.4.2 Widths: boulevards are 3 tiles, majors 2, locals 1.**
Width is a **rasterisation property of the class**, not new geometry:

- Segments (arterials, ring collectors, lanes): `IsSegmentRoad` currently uses one tolerance
  (`SegmentTolerance = 0.5` → 1 tile). Give it per-class tolerance: `1.5` for `Arterial` and `Collector`
  (→ 3 tiles), `0.5` for `IndustrialLink` / `NatureLane` (→ 1 tile). **Zero new segments.**
- Lattice majors: the rule returns road for `Mod(x, 120) ∈ {0,1}` (and `y` likewise) → 2 tiles. Also zero new
  segments.
- A symmetric distance test can only produce odd widths (1, 3, 5 …); 2-tile *segments* would need a parallel
  offset segment (doubling their segment count). Hence: **segments 3 wide, lattice majors 2 wide** — the two
  cheapest hierarchical steps, and a 3× width contrast is legible with the flat placeholder tiles because it is
  3× the pixels.

**11.4.3 A ring ladder, not "2 rings".** `CollectorRings = 2` produces two rings at `1/3` and `2/3` of the core

> **AMENDED 2026-12-01 — see §12.** The **ring ladder** below is **superseded by §12**: rings around a centre are exactly the "circle" the PO rejects. §12 replaces it with an acyclic trunk and a concentricity test that must show no recoverable centre.
radius — 2,027 and 4,053 tiles from the centre (§11.5). Replace the *count* with a geometric **ladder** at
`{1/20, 1/10, 0.2, 0.4, 0.6, 0.8}` of the core radius: **304, 608, 1,216, 2,432, 3,648, 4,864 tiles**, all
3 tiles wide. The first one is inside a 768-tile view of the spawn; the last one *is* the city edge. This is what
makes "ring collectors" observable at every zoom instead of only at one.

**11.4.4 Lot bounds come from the streets that actually exist.**
Because majors are 2 wide and the ladder adds rings, `BuildLots` may no longer assume "the next street is exactly
`RoadSpacing` away and exactly 1 tile wide". A lot's bounding box becomes: expand from the block's own corner in
each direction up to the first **present** street line (bounded search, `≤ DistrictCell` steps), and inset by that
street's width. Two consequences, both wanted: merged 47×47 parcels in pitch-48 districts (still fits
`BuildingFootprints.MaxDimension = 23`), and no street inside a parcel. **Without this step the widths alone put a
road inside 54.7 % of core parcels — measured (§11.8).**

**11.4.5 Where it lands, determinism, signature.**
All of it is `MapGenerator` + `RoadNetwork` + `MapGenerationOptions` on the server. `GeneratorVersion` 6 → 7; the
new options (`MajorPitch`, `DistrictCell`, `DistrictWarp`, `LocalKeepByCharacter`, `RingLadder`, `WidthByClass`)
go into the `ComputeSignature` spec string, so two worlds can never share a signature that lies. The browser client
is untouched: it derives every tile's look from `TileFlags` plus `roadMaskAt` (the 4-neighbour road mask,
`clients/browser/src/render/map/tileset.ts:28-88`), so a 2- or 3-tile band already renders as a proper wide street
with junctions, and the desktop block tier preserves any street line found in an 8×8 cell
(`CityGen.ClassifyBlock`: `IsStreetLine` wins over the majority vote), so a major survives the coarse tier too.
**No client needs a change — the test of §0 holds.**

### 11.5 Collector rings: the configured feature that is invisible (finding, not design)

`CollectorRings = 2` **is generated**. Measured on the real world: 832 `Collector` segments — consistent with the
two ring circumferences (12,734 + 25,468 = 38,202 tiles) split at `MaxSegmentLength = 48`
(832 × 48 = 39,936 ≥ 38,202). Ring 1 sits at radius **2,027 tiles**, ring 2 at **4,053**. A radial scan finds a
road tile within ±6 tiles of the expected radius at 78 % / 66 % of 720 angles (the misses are where a 1-tile line
passes between tile centres — a curved line on a tile grid is 8-connected, not 4). The rings are there; three
separate things make them unobservable:

1. **The probe window never reaches them.** The 768-tile window at the origin reaches 384 tiles; the inner ring is
   at 2,027 — **5.3× outside it**. The absence tech-leader measured is therefore *expected*, not a bug: a ring
   that shows up 384 tiles from spawn would be a ring around four city blocks.
2. **They are 1 tile wide, like everything else.** A ring is a `Collector` segment; `RoadClass` is not serialised
   and the width is 1, so in the wire and on screen a ring is indistinguishable from a local street. Zoomed to the
   ring itself (`docs/research/evidence/relaxed-ring-inner-1024.png`) it is a single hairline among identical
   hairlines. This *is* the defect: a configured hierarchy that the renderer cannot express.
3. **There is no distributor inside the core's inner half.** `rf = k/(rings+1)` puts nothing between the centre and
   2,027 tiles, so the densest area — the spawn — has no ring at all.

**Verdict: the rings are generated, and their *invisibility is a defect of width and radius choice*, not of
generation.** §11.4.3 fixes both (ladder + 3-tile width). No test would have caught this: the existing tests
assert that all four `RoadClass` values are present, which they are.

### 11.6 The draw-call regression (13 → 3,984): attributed elsewhere, and not coupled to this change

The numbers handed to this card: old world `chunks=16-70 draw_calls=13 primitives=6,736`; new world `chunks=30
draw_calls=3,984 primitives=512,214`; frame time unchanged (p50 6.9 ms / p95 7.3 ms).

**Attribution (measured by @godot-dev, card `t_19b92776`, `docs/perf/draw-call-attribution.md`, PR #41 — live, same
world `E4BD3E1D…`, 1920×1080, `--map-zoom=0.30`):**

| configuration | draw calls |
|---|---|
| pre-#38 (`592fe92`) | 3,227 |
| post-#38 (`ae55ac8`) | 3,257 |
| **genos layer disabled, same config** | **17** |
| city renderer alone (`--measure-dezoom`) | 13–15, flat across the whole zoom range |

So 99.5 % of the frame is the **agent layer**: `scripts/Map/GenosView.cs` draws one antialiased circle marker per
genos at ~**5.0 draw calls per marker**, scaling with the number of agents inside the camera rect (~793 visible in
the logged frame) — not with segments, tiles, cells or lattice blocks. The tilemap batches. The 13 → 3,984 jump
happens to coincide with a world change *and* a client commit, which is exactly the correlation trap this card
flagged as "unattributed"; the actual variable is how many genos were in view.

**Consequence for this proposal — the interaction the card asked about does not exist.** My own cross-check says
the same thing from the other side: primitives per resident cell are the same order in both runs (old ≈1.5–6.6,
new 4.17), so nothing in the *world* produced a 76× primitive increase; and road tiles are 3.6 % of the sampled
area. The structural reason the proposal cannot multiply draw calls is stronger than the arithmetic: **neither
client draws road segments.** The server sends `MapTileRun` rungs of `TileFlags`; the browser derives tile visuals
from `roadMaskAt`; the desktop fills a `TileMapLayer` per chunk with `SetCell`. Therefore:

- segment count does **not** enter draw calls. This proposal adds **0** segments to the closed-form lattice; the
  ring ladder takes the stored list from 7,438 to ≈ **8,366** (+12.5 %, server-side only, ~1,760 Collector segments
  from 32-gon chords) and that number never leaves the server.
- tile count barely moves: road share of the sampled world **3.6 % → 3.7 %** (+0.1 pp); the core window goes
  8.7 % → 11.3 % (boulevard widths and the ring ladder cost more tiles than pruned lines save there) while the
  *runs* — the unit the renderer and the wire pay for — fall everywhere (§11.7). No 64× in either direction.
- **draw calls are unchanged by anything in this amendment**; the 3,984 is the agent layer and its fix is
  `Map/GenosView.cs`, with no file in common with this change (`City/Macro`).

### 11.7 Re-run of §2 and §8 with the lattice relaxed

§2's three costs, re-measured on the real generator. **The result reverses §2's practical conclusion: keeping the
uniform lattice is now the *expensive* option.** RLE runs and JSON bytes per 64×64 chunk, averaged over 625 sampled
chunks grouped by the chunk centre's region:

| region | chunks | baseline runs | baseline bytes/chunk | Districts runs | Districts bytes/chunk | Δ bytes |
|---|---|---|---|---|---|---|
| Core | 79 | 32,206 | 18,094 | 27,300 | 15,296 | **−15.5 %** |
| Residential | 196 | 85,226 | 19,231 | 70,838 | 15,888 | **−17.4 %** |
| Industrial | 138 | 43,557 | 13,784 | 39,799 | 12,527 | **−9.1 %** |
| Nature | 212 | 45,036 | 8,968 | 45,035 | 8,968 | 0.0 % |

- **§2-cost 1 (wire bytes): improves everywhere it changes.** Fewer street lines = fewer runs per row. The
  candidates that move geometry off the grid go the other way: Warp **+10.1 %** core / **+15.0 %** residential,
  DistrictPitch **+15.6 % / +18.4 %**. This is the second reason to keep alignment.
- **§2-cost 2 (overview fidelity): the original "ambiguity" metric was the wrong one.** Ambiguous chunks
  (dominant terrain < 55 %) = **0.00 %** for all six candidates over 4,000 sampled chunks, which looked like a
  non-issue — but that is exactly the defect: at these densities *no* chunk is ever near 50/50 because roads are
  only ~3.5 % of tiles, so the dominant terrain is always `Land` and the far-zoom raster was **one flat colour**.
  Card `t_1d79ec9c` replaced the per-chunk dominant terrain with a quantised built-density class (encoding v2),
  which does carry the settlement footprint at far zoom.
- **§2-cost 3 / §8-3 (per-tile classification): 0.0254 → 0.0467 µs/tile = 1.84×, inside the 2× threshold but the
  biggest single regression in this amendment.** It is the wavy-district lookup (two bilinear noise fields). The
  fix is in the design, not in the threshold: **precompute the district table once per world** (32000/480 = 67²
  = 4,489 entries of `(pitch, q)`), which turns the hot path into two array lookups; the 1.84× is the
  un-optimised upper bound and the implementation card should land the table, not the hashes.
- **§8-4 (determinism): unchanged and still asserted.** Two independent evaluations of the same window are
  identical; segment lists reproduce across generator instances; a different seed moves the network. Every new
  draw is a named stream (`seed ^ tag`) over integer coordinates — no float accumulation, no iteration order.
- **§8-5 (generation time/memory): +0.** Generation is 859 ms for 32,000² with 1,774,224 lots and 7,438 segments
  today; this amendment adds a 4,489-entry table and ~1,760 ring segments, and removes ~20 % of lattice
  classification work.

### 11.8 Rejected variants, with the number that rejects each

| variant | rejected because |
|---|---|
| **Warp** (smooth displacement of the lattice: curving streets, drifting spacing) | the only candidate that removes *straightness* — and it does it by moving streets off the lot grid: **100 % of parcels get a street through them** (7.51 % of parcel area), **+10…+15 % wire bytes**, **5.11 dead ends per 1,000 tiles** from rasterising curves on a tile grid. Would require lots derived from a curving street field — a rewrite, not an increment. |
| **DistrictPitch** (per-192-tile pitch ∈ {20,24,28} + phase offset — the textbook "jitter spacing/offset") | **99 % of parcels cut** (9.05 % of parcel area), **7.18 dead ends/1,000**, **+16…+18 % bytes**, and streets that stop at district seams because two pitches do not meet. Rejected on all three axes at once. |
| **Prune alone** (uniform deterministic drop, no districts) | the cheapest possible change and it does reduce the grid (−7 % core / −25 % residential bytes, 7.8 % road), but it adds no structure: random holes, 0.27 dead ends/1,000, no block-size variety beyond "some lines missing". Kept only as the stepping stone inside Districts. |
| **Per-block jitter of spacing/offset inside 24-tile blocks** | a sub-24 jitter cannot be expressed on the lot grid at all (lots are exactly 23 tiles wide), so it degenerates to DistrictPitch above. |
| **Widths without the lot fix** | 2-wide majors put a road inside **48.4 %** of parcels (baseline already has 16.6 % from arterials, 0.61 % of area). Hence §11.4.4 is not optional. |
| **Boulevards as 2-wide segments** (parallel offset segment) | doubles the arterial+collector segment count for one tile of width; the symmetric tolerance gives 3 tiles for free. |
| **Non-rectilinear streets in this increment** | everything above is the same decision: off-grid geometry invalidates `BuildLots` and the "lot interiors stay dry" water invariant. It is a separate card, and §11.8's Warp row is its cost estimate. |

### 11.9 What this amendment does *not* fix — say it plainly

**The streets stay straight and stay axis-aligned.** The map will still be a grid; it will be a grid of visibly
different grains (24 / 48 / 96 blocks, 3-wide boulevards, 6 rings) instead of one grain edge to edge. At 1:1 the
difference is legible (`relaxed-Districts-768.png` vs `relaxed-Baseline-768.png`); at 4 tiles/pixel it is
dramatic (`…-4096.png`: patchwork of neighbourhoods instead of graph paper). If the PO's complaint is specifically
"the streets are straight", this amendment does not answer it and **no increment that keeps `BuildLots` can** —
the honest options are (a) accept rectilinear streets with hierarchy, or (b) a dedicated card to derive lots from
the street field, whose cost is the Warp row above.

### 11.10 Inputs the implementation card needs

1. **Files:** `Genelife.Domain/Map/RoadNetwork.cs` (lattice rule, ring ladder, per-class width),
   `MapGenerator.cs` (`BuildLots` bounding box, `GeneratorVersion` 6 → 7, spec string),
   `MapGenerationOptions.cs` (new options), `ChunkTerrain.cs` (the O(1) overview proof must account for pruned
   lines and 3-wide segments — its "Land is a strict majority" bound needs re-deriving, not just re-testing).
2. **Segment budget:** lattice **0** new segments (still closed-form); ring ladder 832 → ≈1,760 Collector
   segments, world total 7,438 → ≈8,366 (+12.5 %), server-side only, never on the wire.
3. **Draw-call consequence:** none. Draw calls scale with the agent layer (5 per visible genos marker, attributed in
   `docs/perf/draw-call-attribution.md`), not with road tiles or segments; this change adds 0 segments, +0.1 pp of
   road area and 0 cells. If anything is added to `scripts/Diag/FrameMetrics.cs`, make it `visible_agents` — that is
   the number that moved 13 → 3,984, and its absence from the frame line is what made the jump look like a world
   regression.
4. **Tests to add:** (a) determinism — same seed, two generator instances, identical segments *and* identical
   lattice tiles over a window (§8-4 already does the segments); (b) **rings are visible**: the ladder's radii are
   generated, 3 tiles wide, and a ring is found at the expected radius at 12 angles; (c) **no parcel contains a
   street** for the shipped options (the metric that makes §11.4.4 untestable-in-retrospect otherwise);
   (d) `ChunkTerrain.Dominant` equals a per-tile scan on a sample of chunk-heavy windows at the new widths.
5. **Acceptance the PO can check:** in a 768-tile view of the spawn, block pitch takes **at least three distinct
   values** and at least one ring/boulevard crosses the view at ≥ 2 tiles wide — a one-line assertion over the
   generated tiles, the same shape as this amendment's §11.3 table.

---

## 12. Amendment, 2026-12-01 — highways, boulevards, arterials: the network is a **tree with a length hierarchy**, and it has **no centre**

**Card:** `t_136d4e0e` — *Design new road topology: highways, boulevards, arterials — no grid, no rings* (PO
complaint relayed by tech-leader).
**Supersedes:** §6 item 3 (road generation per region — the *ring collectors* and the *arterials radiating from the
centre to landmarks*), §11.4.1's "majors continuous across the whole settled area" (a lattice, retired), and
§11.4.3 (the six-rung ring ladder). §6 and §11 are kept verbatim above; where this section disagrees, this section
wins. In `03-roads-rectilinear/README.md`, this section supersedes §6.1 where it recommends the *hierarchical
jittered grid* as the primary generator (kept only as the residential-fabric local layer, §12.8).
**Reads with:** `docs/research/world-generation/12-visual-target.md` — the acceptance picture: 2–4 inter-town trunk
routes (not a lattice), a five-class width hierarchy, cardinal-only geometry, and "districts cross, they do not
nest".
**Status:** design of record. Part of it already ships (§12.14 says exactly which parts, so the implementation
card implements the **delta**, not the whole).

### 12.1 The ruling, in one paragraph

**Delete the three interleaved full-span lattices and make the higher classes TREES.** Highways are a sparse
*near-planar* graph over the settlements (a minimum spanning tree plus a couple of extra long, non-crossing links) —
the fewest, longest, thickest, most continuous lines. Boulevards are a rare, prominent tree over **districts and
landmarks** (settlement nuclei and Core/Civic/Port block-cluster centroids), *not* merely settlement-to-settlement
pairs. Arterials, collectors and locals each carry **strictly fewer and strictly longer** bands than the class
below, so the hierarchy lives in the **length distribution**, not only in the widths. **No class above Local may
close a loop around any point**, and **no road class may be chosen by distance from any centre**, so a viewer cannot
recover a city centre by following the roads. A grid is allowed **only inside the residential fabric**; the defect
was a grid *everywhere* plus rings.

### 12.2 The two defects, and why they are separable

The PO's complaint has two independent halves, and each maps to one mechanism in the code:

| Defect | Mechanism | Fix in this amendment |
|---|---|---|
| "ugly road grid" — a uniform lattice edge to edge | `RoadNetworkBuilder.BuildGrid` emits per-axis corridors at three pitches (local 96, collector 384, arterial 768–800), each jittered ±12 % — three interleaved lattices with noise, present in *every* window at *every* class | §12.6: keep a grid **only** in the residential fabric; the collector/arterial tiers become confined structures |
| "still too circle looking" — concentric read | §6's recommendation (ring collectors + arterials radiating from the centre) and a land-use field banded by centre distance | §12.7: the trunk classes are **trees** (acyclic by construction), and the builder reads a land-use **class**, never a centre distance |

They are separable because the first is a *grain* property of the settled area and the second is a *topology*
property of the whole network. A change that only varies the grain still reads as a bullseye; a change that only
removes the rings still reads as graph paper. This amendment does both.

### 12.3 The five-class hierarchy

Widths are the study's own table (`03-roads-rectilinear` §1) plus the appended highway class (`RoadClass.Highway`
= 5, 40 tiles; appended so every existing class keeps its byte value). Hierarchy is expressed in the **length
distribution**: each class up the ladder is **fewer bands and longer bands** than the class below it.

| Class | Width (tiles) | Role | Bands | Median band length |
|---|---|---|---|---|
| `Lane` (0) | 2 | countryside lane / footway — the floor | — | not generated by pass 8 today |
| `Local` (1) | 6 | residential-fabric grid | **most** | **shortest** (~1–2 × LocalPitch) |
| `Collector` (2) | 12 | urban-fabric grid | fewer | longer (~1–2 × CollectorPitch) |
| `Arterial` (3) | 20 | trunk connectors: settlement↔trunk-node, landmark↔trunk-node | fewer | longer |
| `Boulevard` (4) | 32 + 8 median | district↔landmark tree (two carriageways, excepted median §5) | fewer | longer |
| `Highway` (5) | 40 | settlement-to-settlement skeleton (MST + extra long links) | **fewest** | **longest** |

The four invariants a test pins (§12.13): `medianLength` strictly increases up the ladder; `bandCount` strictly
decreases up the ladder; the ladder above Local is acyclic; and every road tile lies on settled land.

### 12.4 Highways — very few, long, settlement-to-settlement

The highway graph is the **skeleton** of settlement connectivity, made sparse and near-planar:

1. Take the `TrunkSettlementCount` largest settlements (deterministic order: rank desc, then id).
2. Build a **minimum spanning tree** over them (Prim, Euclidean, tie-broken by node id — §3's determinism
   contract), giving `TrunkSettlementCount − 1` edges.
3. Sort the MST edges by length **descending**. The `HighwayCount` longest become `Highway`.
4. Add `HighwayExtraLinks` extra links: the longest pairs of settlements **not** already in the tree that
   (a) do not cross an existing highway edge in projection and (b) are at least as long as the shortest kept
   highway edge. These are the "couple of extra long links" — they keep the graph *near-planar* (a tree plus a
   bounded number of chords) rather than a mesh.
5. Every remaining MST edge becomes an `Arterial` connector (§12.6).

A highway edge is drawn as **one or two cardinal bands** (`RoadBand.Between`, the L-route of §12.11): never a
staircase — wide classes never staircase (§7). No median: the highway reads as the single thickest, most continuous
line. Result at 16 km with the defaults: **3 highway bands**, median length in the thousands of tiles.

### 12.5 Boulevards — rare and prominent, between **districts and landmarks**

Boulevards are *not* settlement pairs. Their endpoints are **landmarks**, extracted from what the world already
knows:

- **Nuclei.** Each settlement carries explicit `Settlement.Nuclei` (offset centres with weights, Harris–Ullman
  multiple nuclei). Every nucleus of the primary (largest) settlement with `Weight ≥ LandmarkNucleusMinWeight` is a
  landmark.
- **District centroids.** Union-find the primary settlement's land-use `Blocks` whose `Zone` is `Core`, `Civic` or
  `Port`; each connected cluster with ≥ `LandmarkClusterMinBlocks` blocks contributes its centroid as a landmark.
  This is what makes a boulevard run "between districts".

Then: build a **minimum spanning tree over the landmark set** (same deterministic Prim), keep the
`BoulevardMax` longest edges whose length ≥ `BoulevardMinLengthTiles`, and draw each as a `Boulevard` with the
planted median (`BoulevardMedianWidth = 8`, two carriageways — §5). The landmark tree is the rarest class above
Local; the length floor keeps a boulevard a *prominent* line, not a stub. A boulevard whose endpoints coincide with
a highway/arterial node merges into it (band union already makes the junction correct by construction).

### 12.6 Arterials, collectors, locals — each fewer and longer than the class below

- **Arterials (20).** Three sources, all *short connectors* so their median length stays below the boulevard
  median: (a) the settlement-MST edges not promoted to highway; (b) for every settlement not on a highway edge,
  the cardinal route to its nearest **trunk node** (a highway or boulevard endpoint); (c) for every landmark not on
  a boulevard edge, the route to its nearest trunk node. Short, numerous connectors — more bands than boulevards,
  shorter than boulevards.
- **Collectors (12).** A grid, but **confined to settled land** (`Zones.IsUrban`): a corridor exists only over the
  contiguous runs where the probe tile is urban (`SettledRuns`). This is the existing confined-grid mechanism with
  the *urban* predicate; there is no arterial lattice (the arterial tier is the trunk connectors above).
- **Locals (6).** A grid **confined to the residential fabric only** (`IsResidentialFabric`: `Hamlet`,
  `ResidentialLow`, `ResidentialMid`, `ResidentialHigh`) at `LocalPitch = 96`. This is the one place a grid is
  *wanted* (§12.8).

Because locals are the fine residential grid and collectors the coarse urban grid, and both are confined to
*classes* rather than to a radius, their extent follows the **crossing** district shapes (the land-use argmax),
never a concentric band.

### 12.7 No concentric structure — acyclicity plus decoupling

Two rules, both testable, kill the ring/radial read.

**(a) The trunk is a forest — no rings, by construction.** Highways form a tree (MST) plus a bounded number of
non-crossing chords; boulevards form a tree over landmarks; arterials are leaf connectors. So the sub-graph of
**all edges with class ≥ `Arterial` is acyclic**: `|E| = |V| − components`. The only cycles in the whole network
are the rectangular cells of the confined collector/local **grids**, and those are bounded to settled districts.
A viewer following any highway, boulevard or arterial walks a tree, and a tree has no centre. This is the explicit
prohibition of "ring collectors" and "radial-fan arterials": neither can be generated, because neither is a tree
edge.

**(b) Road geometry is decoupled from any centre-distance field.** The builder's inputs are **only**: the
settlement list (positions are seed-derived, not radially banded), the `LandUseModel` **class** at a probe tile
(`ClassifyAt` returns a `Zone`), the seed, and the options. It must **not** read any distance-to-centre scalar.
The land-use field itself is the **argmax of independent per-class score fields** (this study §2; the `LandUseModel`
argmax), so its level sets *cross rather than nest* — the visual target's "districts cross, they do not nest". The
legacy `MapGenerator` centre-distance bands (`CoreRadius` / `ResidentialRadius` / `IndustrialRadius`, §1 of this
doc) are **not** an input to pass 8; a class is never selected by `|pos − centre|`. Concretely, the following are
forbidden and are the things a reviewer greps for:

- any closed loop generated *as a ring around a point* (excluded by (a));
- any `if (distanceToCentre < r) class = …` in the road builder;
- any radial fan of arterials from a single point (excluded by (a) — a fan is not a tree unless it is a star, and a
  star of long arterials is excluded by the arterial length rule: arterials are short connectors).

### 12.8 Residential districts MAY stay gridded — and should

The study is explicit and this amendment keeps it: a regular grid inside the **residential fabric** is *desirable*
(walkable blocks, legible frontage). The defect is a grid **everywhere** (nature included) plus rings. So the local
grid is retained, confined to the residential zones, at `LocalPitch = 96` with the ±12 % jitter of §6.1. Nothing
else is gridded: collectors exist only over settled land, and the trunk classes are trees.

### 12.9 Determinism

Every random draw is the positional hash `WorldRandom.Positional(seed, PassIds.RoadNetwork, salt, …)` over integer
coordinates — no `Random`, no `Guid`, no `DateTime`, no float accumulation order (§3's contract). The new draws are
the extra-link selection (`HighwayExtraLinks`) and any landmark tie-break; both must be `(seed, P8, salt, …)`. The
MST, the landmark extraction and the trunk routing are pure functions of `(settlements, land use, seed, options)`,
so **the same seed reproduces the network byte-identically**, across processes and chunk orders (the network is
built once, before any chunk is sampled). `GeneratorVersion` bumps and the pipeline signature is re-pinned **with
the old value recorded**, per the standing rule for a world-moving change.

### 12.10 Cost budget (16 000², current baseline 14.1 s)

| Phase | Cost | Note |
|---|---|---|
| Settlement MST (Prim, O(n²)) | negligible | n = `TrunkSettlementCount` ≤ ~10–40 |
| Landmark extraction (union-find over `LandUseModel.Blocks`) | one O(blocks) pass | ~28 k blocks at 96-tile blocks |
| Trunk routing (cardinal A*, coarse step ≈ world/320 ≈ 50 tiles) | the dominant new cost | ≤ ~S + L routes, each O(320²) node expansions worst case |
| Collector/local grids | **cheaper than today** | confined to settled/residential runs instead of map-wide |

Target: **≤ ~20 s** for a 16 000² generate (baseline 14.1 s); **flag if it exceeds ~25 s**. The grid confinement
removes map-wide lattice work, which offsets the added routing; the routing is bounded by a coarse step so it does
not grow with extent (§8-3 of this doc).

### 12.11 Pseudocode

```text
RoadNetworkBuilder.Build(landUse, seed, options):
    world  = landUse.Siting.Terrain.Grid.World
    S      = landUse.Siting.Settlements                 # explicit records, seed-derived
    bands  = []

    # 1 ── HIGHWAYS: sparse near-planar graph over settlements ──────────────────
    nodes  = SortByRankThenId(S)[0 : options.TrunkSettlementCount]
    mst    = EuclideanPrimMST(nodes)                    # O(n^2), tie-break by node id
    mst.Sort(by length desc)
    kept   = mst[0 : options.HighwayCount]              # longest MST edges
    extra  = LongestNonCrossingNonTreeEdges(nodes, mst, options.HighwayExtraLinks,
                                            minLen = kept.last.Length)
    for e in kept + extra:
        Route(e.a, e.b, Highway, median: 0)             # L-route / single band, never a staircase
    for e in mst[options.HighwayCount : ]:
        Route(e.a, e.b, Arterial, median: 0)            # settlement connectors

    # 2 ── LANDMARKS: districts + landmarks (NOT settlement pairs) ──────────────
    primary = nodes[0]
    L = {}
    for nuc in primary.Nuclei where nuc.Weight >= options.LandmarkNucleusMinWeight:
        L.add(primary.centre + nuc.offset)
    for cluster in UnionFindClusters(landUse.Blocks, zone in {Core, Civic, Port},
                                     inside = primary.belt):
        if cluster.blockCount >= options.LandmarkClusterMinBlocks:
            L.add(cluster.centroid)

    # 3 ── BOULEVARDS: rare spanning tree over the landmark set ─────────────────
    ltree = EuclideanPrimMST(L); ltree.Sort(by length desc)
    for e in ltree[0 : options.BoulevardMax] where e.length >= options.BoulevardMinLengthTiles:
        Route(e.a, e.b, Boulevard, median: options.BoulevardMedianWidth)

    # 4 ── ARTERIALS: short connectors to the nearest trunk node ────────────────
    trunk = endpoints of every Highway and Boulevard edge
    for p in (S ∪ L) \ trunk:
        Route(p, Nearest(trunk, p), Arterial, median: 0)

    # 5 ── COLLECTORS: grid confined to settled land ────────────────────────────
    GridBands(confine = Zones.IsUrban,              class = Collector, pitch = options.CollectorPitch)
    # 6 ── LOCALS: grid confined to the residential fabric (the one wanted grid) ─
    GridBands(confine = IsResidentialFabric,        class = Local,     pitch = options.LocalPitch)

    bands = Clip(bands, world)
    (junctions, vOf, hOf) = BuildJunctions(bands, world)     # unchanged (§4)
    graph = BuildGraph(bands, junctions, vOf, hOf)           # unchanged (§3)
    return RoadNetworkModel(world, graph, bands, junctions)

# A cardinal L-route between two points: two bands sharing the corner (an exact
# junction box), or a single band when already on one axis.  Wide classes use this;
# only Local may staircase (§7).
Route(x1,y1,x2,y2, cls, median):
    if x1==x2 or y1==y2: TryAddBand(RoadBand.Between(x1,y1,x2,y2,cls,median)); return
    TryAddBand(RoadBand.Between(x1,y1,x2,y1,cls,median))   # horizontal leg
    TryAddBand(RoadBand.Between(x2,y1,x2,y2,cls,median))   # vertical leg

# GridBands = the existing confined grid (§6.1): per-axis corridors at `pitch`, jittered
# ±JitterPerMille, emitted only over contiguous runs where `confine(ClassifyAt(probe))`.
```

### 12.12 Parameter table

| Parameter | Default | Meaning |
|---|---|---|
| `TrunkSettlementCount` | 10 | settlements in the highway/arterial skeleton |
| `HighwayCount` | 2 | longest settlement-MST edges drawn as `Highway` |
| `HighwayExtraLinks` | 1 | extra long non-crossing chords promoted to `Highway` |
| `BoulevardMax` | 5 | max boulevard edges (landmark tree) |
| `BoulevardMinLengthTiles` | 1200 | a kept boulevard must span at least this |
| `BoulevardMedianWidth` | 8 | planted median, two carriageways (§5) |
| `LandmarkNucleusMinWeight` | 0.5 | a nucleus is a landmark at/above this weight |
| `LandmarkClusterMinBlocks` | 6 | a Core/Civic/Port cluster is a landmark at/above this |
| `CollectorPitch` | 384 | urban-confined collector grid pitch |
| `LocalPitch` | 96 | residential-confined local grid pitch |
| `JitterPerMille` | 120 | ±12 % corridor jitter (§6.1), unchanged |
| `MinClearanceTiles` | 4 | minimum free tiles between parallel bands (§2.4 d), unchanged |
| `StaircaseCount` / `StaircaseStepMultiplier` | 3 / 2 | §7 staircase lanes for unserved settlements, unchanged |
| `UrbanProbeStride` | 8 | coarse stride for the settled-run probe, unchanged |
| `RingScoreMax` | 0.45 | metric: absolute cap on the concentricity score (§12.13) |
| `RingStandoutMax` | 0.10 | metric: cap on (max − mean) concentricity across candidate centres |
| `RingToleranceDeg` / `RMinTiles` | 20 / 512 | metric: angular tolerance and the inner radius it ignores |
| `LocalLatticeAffinityMax` | 0.20 | metric: grid confinement outside the residential fabric |
| `GenerateBudgetSeconds` | 20 | 16 000² budget (flag if > 25) |

### 12.13 Acceptance metrics a test can assert

All are pure functions of the generated `RoadNetworkModel`; no client needed. Seed 1 at 16 000² (or a stated
smaller representative extent, saying so).

**M1 — median segment length is monotone.** `median(band.Length)` strictly increases along
`[Local, Collector, Arterial, Boulevard, Highway]`. Use the **median** (not the mean): a few long arterial
connectors must not drag the arterial median above the boulevard median. *Threshold: strict `>`.*

**M2 — class count is strictly decreasing.** `count(Local) > count(Collector) > count(Arterial) > count(Boulevard)
> count(Highway)`. *Threshold: strict `>`, with the default budgets (`HighwayCount 2 + HighwayExtraLinks 1 = 3`
highways, `BoulevardMax 5`).*

**M3 — ring/concentricity detector.** For a candidate centre `c`, over road bands with midpoint radius
`r = |m − c| ≥ RMinTiles` and bearing `β = atan2(m − c)`:

```text
ringMatch(s)   = 1 if angdist(axisAngle(s), β + 90°) ≤ RingToleranceDeg else 0
radialMatch(s) = 1 if angdist(axisAngle(s), β)        ≤ RingToleranceDeg else 0
Score(c)       = Σ_s max(ringMatch, radialMatch) · length(s)  /  Σ_s length(s)
```

`axisAngle` is the band's axis mod 180° (cardinal geometry ⇒ 0° or 90°; `angdist` is the mod-180 circular
distance). Evaluate `Score(c)` over a 32×32 grid of candidate centres. An isotropic network scores ≈ 0.22 (the two
±20° windows are disjoint); a ring *or* a radial fan scores toward 1.0 at its centre. **Thresholds:**
`Smax = max_c Score(c) < RingScoreMax (0.45)` **and** `Smax − mean_c Score(c) < RingStandoutMax (0.10)`.

**M4 — no recoverable centre.** M3's `Smax − mean_c Score(c) < 0.10` *is* the "no recoverable centre" check: no
candidate centre scores materially better than a typical one, so maximising the concentricity score cannot locate a
centre. Assert both M3 clauses together and name them `No_recoverable_centre`.

**M5 — grid confined.** (a) ≥ 90 % of road tiles lie in urban zones (`Zones.IsUrban`); (b) in nature/non-urban
zones the fraction of road tiles lying on the `LocalPitch` lattice (`x mod 96 ∈ {−1,0,1}` or `y mod 96 ∈ {−1,0,1}`)
is `< LocalLatticeAffinityMax (0.20)` — i.e. no map-wide grid.

**M6 — the trunk is acyclic (no rings).** Over the sub-graph of edges with class ≥ `Arterial`:
`edgeCount == nodeCount − componentCount`. *Threshold: exact equality (a forest).*

**M7 — highway connectivity.** The highway sub-graph is a single connected component, and every settlement in
`TrunkSettlementCount` is within `HighwayMinLengthTiles` of a highway band.

**M8 — determinism.** Same seed, two generator instances ⇒ identical band digest (class, bounds, median per band,
in creation order).

### 12.14 What already ships, and the delta

`t_6991390f` / PR #215 (merged to `develop`) already landed the **shape** of this design in
`Genelife.Domain/Map/Generation/Roads/RoadNetworkBuilder.cs`:

- `RoadClass.Highway = 5`, 40 tiles (appended after `Boulevard`);
- a **nearest-neighbour tree** over the top `TrunkSettlementCount` settlements, edges sorted by length — longest →
  `Highway`, next → `Boulevard`, rest → `Arterial`;
- collectors confined to `Zones.IsUrban`, locals confined to `IsResidentialFabric`;
- no ring collectors and no radial arterials (the builder reads a land-use class, never a centre distance);
- `RoadNetworkTests.The_width_hierarchy_is_monotone_and_confined_to_settled_land` asserting counts non-increasing
  and **mean** length strictly increasing across the ladder.

The **delta** this design adds, for the implementation and test cards:

1. Highways become an MST **plus** `HighwayExtraLinks` extra long, non-crossing links (near-planar), not a bare
   nearest-neighbour tree.
2. Boulevards move from "the 2nd-longest settlement edges" to a **landmark tree** (settlement nuclei + Core/Civic/
   Port cluster centroids) — *districts and landmarks*, per the card.
3. Hierarchy is asserted on the **median** (M1), not the mean, and counts strictly decreasing across **all five**
   classes (M2).
4. The ring/concentricity detector and the no-recoverable-centre check (M3/M4) — not implemented.
5. The grid-confinement check (M5) and the trunk-acyclicity check (M6) — not implemented.
6. `GeneratorVersion` bump + signature re-pin with the old value recorded, on the implementing branch.

### 12.15 Rejected alternatives

| Rejected | Why |
|---|---|
| Keep the three-pitch jittered lattice and only vary the grain | the PO's "ugly grid" is a *grain* complaint and the "circle" is a *topology* complaint; a grain-only change leaves the bullseye, a topology-only change leaves the graph paper |
| Boulevards as "the 2nd-longest settlement pairs" (#215's interim shape) | the card requires boulevards *between districts and landmarks*, not strung between settlements; a landmark tree also keeps them rare and intra-city |
| Any closed ring (ring collector, distributor loop, orbital) | a ring is exactly the "circle" the PO rejects; a ring around a centre makes the centre recoverable |
| Radial-fan arterials from the city centre | a fan makes the centre recoverable and re-creates the bullseye; arterials are *short connectors* in this design |
| A global grid with class-by-distance bands | re-introduces the concentric read; the builder must read a land-use class, never a centre distance |
| Removing the residential grid too | the study wants a grid in the residential fabric; the defect is a grid *everywhere*, not a grid *here* |
| Non-rectilinear trunk geometry | wide classes never staircase (§7); the trunk stays cardinal (L-routes / cardinal A*) |
