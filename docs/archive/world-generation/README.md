> **ARCHIVED — AND ONE OF ITS DECISIONS HAS BEEN REVERSED.** This is the 2026-11-30 world-generation study
> (six research streams + the architecture that integrates them), kept as history: its pipeline, its rules
> ("no global RNG stream", "fields then tiles") and its numbers are still the basis of the shipped generator.
> **Decision #8 and §1.1 below — "the map is never stored, the seed is the save" — no longer hold.** The terrain
> is becoming state (base + journal deltas + baked chunks) because it can be edited after creation; the
> successor for that question is [`docs/research/grid-map-mutation.md`](../../research/grid-map-mutation.md),
> phased in [`docs/plans/worldgen-rewrite/README.md`](../../plans/worldgen-rewrite/README.md). The text below is
> left exactly as written, so the original reasoning stays auditable — amend by banner, never by rewriting.

# World generation — research index and integration decisions

**Date:** 2026-11-30 · **Status:** research complete for ground / water / parks / roads.
**Buildings are a separate, later stream — nothing here pre-empts it.**

This folder holds a full rework study for GeneLife's world generator: six independent research streams
(≈37,700 words, 236 KB) plus an architecture document that integrates them. Start with
**[`00-architecture.md`](00-architecture.md)** for the pipeline; use this page for the decisions, the
numbers, and where the streams disagreed.

---

## 1. The constraints everything was judged against

| # | Constraint | Source |
|---|---|---|
| 1 | 1 tile = **1 m²**; world is a region ~16–32 km per side | PO |
| 2 | Roads are **straight cardinal segments only** — no diagonal or curved road art | PO |
| 3 | **2 tiles is a minimum road width**, not a fixed width ("imagine small countryside roads") | PO ruling 2026-11-29 |
| 4 | Multi-pass generation producing a **natural zone distribution**, not rings | PO |
| 5 | **Flat coloured tiles are the definitive art style** — no textures, sprites or icons | PO |
| 6 | Must be implementable in **C#** | PO |
| 7 | Research must **not** be limited by performance, by the current implementation, or by project specifics | PO |
| 8 | The map is **not persisted** — it regenerates from seed + spec on every restore, so determinism is a hard functional requirement, not a nicety | code, §1.1 |

Scope: ground, water, parks, roads. No buildings, no balance, no art assets.

### 1.1 The map is never stored — the seed is the save

Verified against `develop @ 184d492`. This is the constraint that decides *how* every pass in this
study has to be written, so it is worth stating precisely.

**Nothing persists tiles.** `PersistedMap` (`Genelife.Application/Persistence/PersistedWorldState.cs:642`)
holds the **recipe only**: `MapId`, `Version`, `Seed`, `Width`, `Height`, `TileSize`,
`GenerationOptions`, `CanonicalSignature`. The code says it outright at
`Genelife.Application/Services/SimulationEngine.cs:8826` — *"Schema v17 persists the world as its spec;
the map is regenerated on restore."*

**At runtime it exists exactly once.** `MapGenerator().Generate(...)` runs once when the world is
created, and again on restore (`SimulationEngine.cs:8841`), producing a `MapContext.Generated` held in
server memory. `TileGrid` is a **lazy** view (`TileGrid.Lazy(bounds, classify)`), so a 32,000 × 32,000
world never allocates a tile array — terrain is classified on demand. `GET /api/map/chunks` serves from
that in-memory object (`SimulationManager.GetMapChunks`); no per-request generation, no database read.

**Five consequences for this rework:**

1. **Determinism is load-bearing.** Because nothing is stored, `Seed` + `GenerationOptions` must
   reproduce the identical world forever, on every restart. A change in generation logic silently
   invalidates the terrain of every existing world.
2. **An output-changing pass must bump `GeneratorVersion`.** `CanonicalSignature` is the tripwire:
   restore asserts it matches, so a silent terrain swap under players' buildings surfaces as a
   mismatch instead of as corrupted ground.
3. **`GenerationOptions` is nullable** on `PersistedMap`; `null` falls back to
   `MapGenerationOptions.Default` — and defaults are exactly what this study proposes changing. Any
   new pass parameter that matters to output must be persisted, not defaulted.
4. **Clients cache chunks by `specHash`**; a mismatch returns `409 spec-mismatch` and the client
   purges its chunks, so the regeneration path is already wired end to end.
5. **A pass is cheap to ship and expensive to change.** Once buildings are placed on lots from pass 7,
   altering passes 2–7 moves the ground under them. The zoning argmax and the road hierarchy must be
   right *before* a real world is created; "tune it later" is not available.

---

## 2. The streams

| Folder | Words | What it settles |
|---|---|---|
| [`01-terrain-and-climate/`](01-terrain-and-climate/README.md) | 6,888 | Landform, elevation, erosion, hydrology, climate, biomes, and the flat-colour art rules that follow from them |
| [`02-settlements-and-zoning/`](02-settlements-and-zoning/README.md) | 7,297 | Settlement siting and land-use distribution — the stream that kills the concentric look |
| [`03-roads-rectilinear/`](03-roads-rectilinear/README.md) | 5,704 | Cardinal-only, width-hierarchical road networks, junction rasterisation and invariants |
| [`04-minecraft-style-pipeline/`](04-minecraft-style-pipeline/README.md) | 8,084 | Multi-pass architecture, determinism model, chunking, and the engineering estimate |
| [`05-csharp-libraries/`](05-csharp-libraries/README.md) | 3,912 | Licence-verified library survey and what to write in-house |
| [`06-colored-tile-style/`](06-colored-tile-style/README.md) | 5,414 | Palette architecture and the acceptance tests that make "reads as a place" measurable |

The single most important finding of the whole study, from **02**:

> Concentric zoning is a **code-shape artefact, not a tuning problem**. Any `zone = f(single distance
> scalar)` with thresholds produces nested level sets — rings — and noise only makes them wobbly rings.
> The fix is structural: **every zone class owns an independent score field and the tile takes the
> argmax**, so level sets cross instead of nest.

That is exactly what today's generator does wrong (`ZoneAt` is a distance band with thresholds), and no
amount of parameter tuning fixes it.

---

## 3. Where the streams disagreed, and how I resolved it

Six independent studies were deliberately not coordinated, so their differences are informative. Four
mattered:

| Disagreement | Positions | Resolution |
|---|---|---|
| **Coarse-grid resolution** | `01` wants scalar fields at **16 m** per cell; `04` proposes one coarse cell per **64 tiles** | They are different *layers*, not competing choices. **Scalar fields** (elevation, temperature, moisture) live at **16-tile cells** because river and coastline accuracy demands it. **Settlement and road data are vector** (polylines, polygons) and are resolution-independent. The chunk raster queries both. Adopt `01`'s grid, `04`'s chunk tier. |
| **Arterial spacing** | `03`'s "Scheme B" proposes arterial pitch **1536** while itself citing Brisbane's **800 m** arterial grid; `00` proposed 400–1000 | Split the tier: **arterial 768–800** inside a settlement's influence, and a separate **trunk** tier at ~1536 for inter-town connectivity. 1536 is a reasonable *regional* road spacing and a poor *intra-urban* one. |
| **Zone representation** | `02` argues explicitly **against** Voronoi polygons (block-lattice suitability + relaxation); `01` builds on a Voronoi/Delaunay mesh | Both are right at their own scale: **Voronoi for terrain/biome cells** (kilometre scale), **block lattice for urban land use** (80–120 m scale). The urban layer must not inherit polygon edges, because roads are cardinal and blocks are rectangles. |
| **Colour count** | `01` identifies ~20 biome ids; `06` proposed capping visible fills at ≤8 | **Resolved by PO ruling 2026-11-30: there is no colour budget.** One tile = one colour, and the palette may be as rich as the world needs — `BiomeId` and `PaletteId` may now be one-to-one. `06`'s structure advice (families, ladder, distributed contrast) stands; its numeric caps are withdrawn. |

---

## 4. The parameter set to take into implementation

These are the reconciled defaults from the studies; every one is justified in its subfolder.

| Parameter | Value | Source / why |
|---|---|---|
| Tile | 1 m² | PO |
| Scalar-field cell | **16 tiles** | `01` — river/coast accuracy vs. cost; 4M cells at 32,000² |
| Chunk | 64 tiles | existing protocol |
| **No ocean** | land everywhere; the sea-level quantile concept is **removed** not tuned. Water = rivers, lakes, wetlands only | PO ruling 2026-11-30 (§10.1) |
| Relief amplitude | ramp with distance-to-**map-edge** over 0–4000 m, anchored on 1–2 high edges (a valley/spine orientation) | `01`, re-anchored for no coast (§10.1) — gives plains plus hills, and a drainage direction |
| Hydrology | Priority-Flood depression fill → D8 accumulation; river width `1.5·A_km²^0.4`, min 3 tiles | `01` — lakes/shorelines/marsh fall out of one pass |
| **Riverbank smoothing** | **2–3 tiles**, applied twice: once on the bank curve before rasterising, once as a raster cleanup | PO ruling 2026-11-30 (§10.2) |
| Lake cover | 1–4 % of land; 300–900 headwaters per 1024 km² | `01` — runtime credibility asserts |
| Road widths | **even only**: 2 / 6 / 12 / 20 / 32 | `03` — odd/even parity mismatch forces a 1-tile kerb jog at every junction |
| Block pitch | local **96**, collector **384**, arterial **768–800**, trunk **1536** | `03` Scheme B (+ §3 resolution) — yields ~90 m blocks and ~17 % road coverage, matching Brisbane's 100×200 m blocks |
| Boulevards | **two carriageways + median band**, junction boxes excepted over the median | `03` — the median omission silently severs crossing roads (measured: 2 components, no error raised) |
| Diagonal intent | staircase of cardinal runs, steps 1–2× road width, class ≤ local; perpendicular thickness ≈ 1.41×w | `03` — naive thickened diagonals gave **3 disconnected components** |
| Biome share | no biome above 35 % of land; every present (emitted) biome ≥ 0.5 % | `01` |
| Palette | **No cap.** One tile = one colour; as many families/variants as the ground needs. Families share one L\* ladder; ΔE₇₆ ≥ 10 kept **only** between classes that are semantically confusable | `06` + PO ruling 2026-11-30 |
| Per-tile variation | **lightness only**, ±2–3 L\*, wavelength 30–150 tiles, **zero below 6 px/tile** | `06` — prevents pan shimmer; hue variation at <2 px averages to mud |
| Determinism | positioned hashes keyed by `(seed, pass, purpose, x, y)`; SplitMix64/xoshiro | `01`, `04`, `05` — unanimous; `System.Random` and `string.GetHashCode` are banned by evidence, not taste. The ban's scope, and the population/trait exception to it, are recorded in §12. |

---

## 5. Approaches rejected across the study

| Rejected | Stream | Why |
|---|---|---|
| Tuning the existing distance bands | `02` | Rings are produced by the *shape* of the function, not its constants |
| Burgess concentric model as the design | `02` | The exact artefact being complained about; Hoyt sectors and Harris–Ullman multiple nuclei are the implementable corrections |
| Shared noise fields across zone classes | `02` | Boundaries coincide → a ring system in disguise |
| Voronoi polygons as the urban zoning mechanism | `02` | Produces non-rectilinear boundaries that cannot host cardinal roads without arbitrary rasterisation |
| One 32-wide slab as a boulevard | `03` | Loses the median (often the largest green strip in a centre) and creates one 32-tile junction box |
| Stamping thickened blocks along a diagonal | `03` | Measured 3 disconnected components on a 6-step diagonal — "agents won't cross" |
| 1-tile centrelines thickened afterwards | `03` | The source of nearly every junction defect; band union is correct by construction |
| Global licensing shortcut on `SharpNoise` | `05` | **LGPL-3.0**, not MIT as commonly claimed, and stale (2021) |
| `Triangle.NET` for triangulation | `05` | No licence file, upstream grant unclear, author advises against commercial use — hard blocker |
| `ImageSharp` for debug output | `05` | Six Labors Split License is Apache only under revenue/OSS conditions; use SkiaSharp (MIT) |
| `System.Random` as the world PRNG | `01`, `04`, `05` | Microsoft documents that its seeded sequence is not stable across .NET versions — a world-breaking risk. **Scope: the terrain generator** — the population and trait draws are a documented exception, see §12. |
| Spectral/rainbow hypsometric tints | `06` | Condemned since Imhof (1850s): continuity of terrain is lost and features cannot be layered on top — exactly the current failure |
| Per-tile white-noise shading | `06` | Shimmers when panning and averages to mud when zoomed out |

---

## 6. Libraries — the small set that survived licence verification

| Use | Choice | Licence | Notes |
|---|---|---|---|
| Voronoi / Delaunay | **SharpVoronoiLib 1.3.0** | MIT | netstandard2.x + net10.0 targets, Fortune sweep + Lloyd relaxation, clipped cells |
| Graph algorithms | **QuikGraph 2.5.0** | MS-PL | permissive; file-level reciprocal only if *sources* are modified — we consume binaries |
| Noise | **FastNoiseLite vendored as a single source file** | MIT | no first-party NuGet; vendor with header + pinned commit; pin behind golden-seed digests |
| Constrained triangulation / polygon ops (only if needed) | NetTopologySuite 2.6.0 | BSD-3-Clause (EPL/EDL for JTS-derived parts) | verify at adoption time |
| Optional perf fallback for Delaunay | Delaunator (delaunator-sharp) 1.0.11 | MIT | port of Mapbox Delaunator (ISC) |

**Write in-house:** PRNG (SplitMix64/xoshiro, ~80 LOC + golden vectors), Poisson-disk sampling,
grid/chunk structures, biome classification, road/zoning graph, Dijkstra maps and A\* with deterministic
tie-breaks, erosion (no maintained permissive C# implementation exists), seed serialisation, and
deterministic iteration helpers.

---

## 7. What must be measured before the result is called credible

The words "looks natural" are checkable. Combined from all six streams:

**Structure** — polycentric density field with peaks at geographically sensible sites; road tiles almost
entirely inside settled classes; **broad** block-area histogram (not a spike at pitch²); monotone
road-width distribution by class; rivers continuous source→mouth with no lakes on slopes.

**Ring detection** (`02`) — radial class entropy per radius, per-class anisotropy ratio, urban-mask
boundary fractal dimension 1.2–1.5, and pairwise boundary Jaccard overlap to catch coincident boundaries.

**Road invariants** (`03`) — single connected component; no tile outside an all-road 2×2; no unintended
enclosed void; **no cut plane of width 1**; junction box exactly `wA × wB`. The cut-plane test is the only
one that caught a T-junction stem offset by one tile.

**Determinism** (`04`) — same seed/options → identical bytes; **pass-order shuffle test**; **chunk-size
independence test**; tie-break determinism under parallelism; no dictionary-order or float-cost dependence.

**Colour readability** (`06`) — one tile = one colour with **no count limit**; survives a 200 px thumbnail;
one-second glance test; CVD simulation **on rendered screenshots, not swatches**; 8× box-downsample mean check;
no pan shimmer; semantically confusable classes separable by greyscale Δ ≥ 0.08.

**Runtime self-assertions** (`01`) — acyclic flow graph, one lake outlet (or explicitly endorheic),
1–4 % lake cover, headwater count in range, no biome above 35 % of land, every present (emitted) biome ≥ 0.5 %,
speckle ≤ 1 per 40 km² counted over the cleanup-attributable components, water L\* < 45 and water darker than the §8.4 shore band it meets.

> **CORRECTION 2026-11-30 (PO ruling t_a4781f81, point 1).** The runtime self-assertion read "water L\* < 45 and
> **land > 45**"; the land half contradicted `01`'s own §8.2 (the ground band is 35–88, with three §8.1 land
> roles below 45). It now reads "water L\* < 45 and water darker than the §8.4 shore band it meets". The
> at-every-contact form is the render gate's, not the coarse tier's — see `01-terrain-and-climate/README.md`
> §11's correction note.

> **CORRECTION 2026-11-30 (PO ruling t_a4781f81, points 2 and 3).** Two more §11 rows were restated. **Biome
> area** now reads "every **present** (emitted) biome ≥ 0.5 %" — a biome §8.3 merged away, or one the classifier
> never emits, reads 0 % and is not an invisible biome. **Speckle** now counts the components the S8 cleanup is
> responsible for (isolation not attributable to water); the literal count and the water-isolated island count
> stay reported. Both rows still fail on a genuine violation — see `01-terrain-and-climate/README.md` §11's
> correction notes.

---

## 8. Effort, as estimated by the pipeline stream

`04` puts the full stack at **~17–19 person-weeks**, of which ~4 weeks are the pass framework and the
determinism harness — and it recommends landing that framework first with the *existing* classifier as the
final pass (output unchanged, hashes pinned), then adding fields, then swapping the water model as one
versioned break. That sequencing is adopted in `00-architecture.md` §7.

---

## 9. Open questions for the PO

1. ~~**World extent.**~~ **RESOLVED — PO, 2026-11-30: the canvas is 16 km** (16,000 tiles at 1 m²).
   Consequences are worked through in §10: it is a region with one main city and a handful of towns, not a
   planet, and every density figure in `02` now scales from that.
2. ~~**River and lake shoreline blockiness.**~~ **RESOLVED — PO, 2026-11-30: smooth over 2–3 tiles.**
   Applied in two stages (bank curve before rasterising, then a 2–3 tile raster cleanup) with four invariants
   it must not break — see §10.2.
3. **Median boulevards vs. roads-as-tiles.** Two carriageways plus median consumes 3× the width of a
   single carriageway. Confirm medians are wanted, since they change both `03`'s junction rules and
   `06`'s colour budget for parks-in-street.
4. **Trunk tier — recommendation, not a question.** Now that 16 km is fixed: a 1,536 m trunk grid yields
   ~10 corridors per axis, which is more than a 16 km region has towns to justify. Recommendation: keep the
   tier but expect **2–4 actual trunk routes** (inter-town, connecting settlement pairs from `02`'s siting
   ladder), and do not build it as a regular lattice.

---

## 10. The canvas is 16 km — what that settles

**PO ruling, 2026-11-30.** The world is 16,000 × 16,000 tiles = **16 km per side = 256 km²**. That is a
region: one main city, a handful of towns, their countryside, and the wild land between them. It is the
single most consequential number in the study, because almost every density figure scales from it.

| Consequence | Effect at 16 km | Where it bites |
|---|---|---|
| **Arterial grid** | 16,000 / 800 = **20 arterial lines per axis** (~400 intersections) | `03` Scheme B holds: arterial 768–800 is right for this extent |
| **Trunk tier** | 16,000 / 1,536 ≈ **10 corridors per axis** | §3's split survives, but a trunk is now an *inter-town* road, not a bypass belt: expect 2–4 actual trunk routes, not a grid |
| **Settlement count** | With Christaller spacing (ratio ~2.6) on a 16 km canvas: **1 primary city + 3–6 secondary towns + scattered hamlets** | `02`'s siting ladder; the leading figure is the one that must be validated against a generated map |
| **City core radius** | A city whose influence reaches the next town sits at ~1.5–2.5 km radius, i.e. **1,500–2,500 tiles** | `02` density falloff: at 16 km the wilderness band is only a few km wide, so the countryside must read convincingly in a narrow ring, not as an ocean of empty |
| **Coast** | A 16 km square has **4 edges totalling 64 km** of possible coastline; whether the map is coastal is a seed-level decision, not a given | `01` land fraction 0.45 is now a *very* visible parameter — at this extent, "is there a sea?" changes the whole character |
| **Relief** | 0.29° of latitude ≈ 0.19 °C — climate is **not** latitude-driven; relief and distance-to-sea carry all of it | `01`'s conclusion that Köppen is unusable is stronger at 16 km than at 32 km |
| **Population plausibility** | 256 km² of varied land supports a *town-and-country* region, not a metropolis | Any density figure in `02` implying a multi-million population should be rejected on sight |

**Two things this rules out.** A world-spanning single city (today's failure mode) is geometrically
impossible to justify at 16 km — one continuous urban fabric across the whole canvas would be a 256 km²
city, larger than most real ones. And a multi-continent generator is over-engineering: one landmass with
one sea, or an inland region, is the realistic range of outcomes, which simplifies `01`'s tectonic template
choice to a handful of presets.

**One thing it makes urgent.** At 16 km the wilderness is only a few kilometres wide, so the *edge* between
city and countryside is on screen constantly. That is exactly where the "rings" complaint lives, which is
why `02`'s argmax-of-independent-fields fix is the first thing to implement and the first thing to test.

### 10.1 The map has no coast — what that removes and what it obliges

**PO ruling, 2026-11-30: maps should not have coasts.** The world is an **inland region**. This is a bigger
change than it sounds, because coasts were carrying three separate jobs in `01`:

| Coast was doing | Replace with |
|---|---|
| Giving water a natural place to be (sea level as a quantile of the elevation histogram) | **The quantile is deleted**, not tuned. All water comes from hydrology: rivers, lakes, wetlands. Land is 100 % by construction, so elevation needs a floor — the map cannot dip below "ground" anywhere |
| Anchoring relief (low at the shore, rising inland — `d` = BFS distance to coast) | **Re-anchor on the map edge**: elevation ramps up toward 1–2 chosen edges, giving a valley-and-hills orientation. This is what supplies drainage direction, and it is the only thing that decides where rivers run |
| Supplying moisture (marine air, onshore wind, orographic rain shadow) | **Base humidity becomes a declared parameter** (temperate-continental default) carried by wind across the map, with orographic lift over the new hill edges and evapotranspiration from the river network. Rivers and lakes now *add* moisture locally instead of being irrelevant |

**Four consequences that reach into the other streams:**

1. **Settlement siting loses the harbour signal** (`02`): sites are now scored on fresh water, river
   confluence, flat arable land and defensibility only. River crossings become the strongest single
   attractor, which is a well-evidenced historical pattern (bridging points are the classic town seed).
2. **Drainage must be *closed*** (`01`): an inland region with no outlet either drains to a map edge or ends
   in an internal basin with a lake. Both are legitimate; endorheic basins must be a deliberate, generated
   feature rather than a bug in flow routing, and the "one lake outlet" assertion from `01` needs a second
   legal case: a closed basin that never reaches an edge.
3. **Map edges become visible** (`04`, `01`): with no ocean framing the map, the four borders are a hard cut
   through hills and fields. If the world is meant to read as *part of something larger*, edges need either a
   fall-off treatment or an accepted "survey sheet" framing — otherwise every world looks like a diorama.
4. **The palette keeps its water family** (`06`): rivers and lakes are still the highest-contrast feature on
   the map, and in a coastal world the sea supplied a large, calm blue anchor at the world view. Inland, water
   area is a small fraction, so the **world-view thumbnail has no large blue mass** — the settlement blocks and
   the river ribbon must carry the composition instead.

**What this improves.** It removes the single most generic look in procedural mapping (a landmass on a sea),
and it makes the river network load-bearing rather than decorative: at 16 km with no coast, rivers are the
reason the map has a structure at all.

### 10.2 Riverbanks are smoothed over 2–3 tiles

**PO ruling, 2026-11-30.** With no coast, the river is the map's dominant curve, so its banks cannot be a 1 m
staircase. Smoothing is applied in **two stages**, because either one alone leaves artefacts:

1. **Before rasterising — smooth the bank curve.** Corner-cutting (Chaikin) on the river polyline, 1–2
   iterations, so the rasteriser starts from a curve whose tangents are already varied. This removes the
   source of the staircase instead of patching its symptoms.
2. **After rasterising — a 2–3 tile cleanup pass.** Morphological rules over a 2–3 tile window remove
   single-tile protrusions and steps that survive rasterisation (the "one pixel sticking out" defects), and
   square off the inside corners that a water/ground boundary always leaves.

**Four invariants the smoothing must not break** — these are the reason it cannot be a cosmetic post-pass:

| Invariant | Test |
|---|---|
| River continuity | the water mask stays a single connected component from source to mouth (or to its endorheic outlet) |
| Minimum width | no river section narrows below **3 tiles** after smoothing — smoothing erodes, and a 3-tile river can become a 2-tile trickle |
| No orphan water | smoothing must not create isolated water cells: every water component ≥ some area, or be filled |
| Small features exempt | ponds and ox-bows narrower than ~5 tiles are **skipped**, because a 2–3 tile smoothing on a 4-tile pond deletes it |

The third and fourth matter most: smoothing is a morphological operation and morphological operations
delete thin things. A river that breaks in two, or a village pond that vanishes on one seed in fifty, is the
kind of defect that survives review because it looks fine in the seed you happened to test.

---

## 11. Suggested reading order

1. `00-architecture.md` — the nine-pass pipeline and why the order cannot be shuffled.
2. `02-settlements-and-zoning/` — the structural fix for the complaint that started this work.
3. `03-roads-rectilinear/` — the hardest constraint (cardinal-only) and its measured failure modes.
4. `01-terrain-and-climate/` — the layer everything above is built on.
5. `04-minecraft-style-pipeline/` — how it all runs deterministically at scale.
6. `06-colored-tile-style/` — how it reads, given colour is the only carrier of meaning.
7. `05-csharp-libraries/` — what to adopt and what to write.

---

## 12. Ruling trail — the `System.Random` ban stops at the terrain generator

**Ruling, 2026-11-30 (Tech Leader).** The study's ban on `System.Random` is scoped to the **terrain
generator** — `Genelife.Domain/Map/Generation/`, where it is enforced as a contract (`PassContracts.cs`,
`WorldRandom.cs`) and argued in full in `05-csharp-libraries/README.md` §3. It does **not** reach the
world-**content** path: the population and trait draws are a **known, documented exception**, not an
oversight. This section is that record, so the exception is not rediscovered later as a bug.

### 12.1 The six call sites the exception covers

| Call site | Draw | What it decides |
|---|---|---|
| `Genelife.Application/Services/PopulationGenerator.cs:88` | `new Random(seed)` | **who exists** — the initial population |
| `Genelife.Application/Services/HouseholdAssigner.cs:47` | `new Random(seed)` | household membership |
| `Genelife.Application/Services/HouseholdAssigner.cs:89` | `new Random(seed)` | household membership |
| `Genelife.Domain/Family/TraitsGenerator.cs:49` | `new Random(DeriveSeed(…))` | **what a genos is** — its base traits |
| `Genelife.Domain/Family/TraitsInheritance.cs:129` | `new Random(TraitsGenerator.DeriveSeed(…))` | the inherited-trait coin |
| `Genelife.Domain/Family/TraitsInheritance.cs:137` | `new Random(TraitsGenerator.DeriveSeed(…))` | the trait mutation roll |

### 12.2 Why it is latent, not broken

Every draw above is deterministic **within one .NET version**: the same seed reproduces the same population
and the same traits on the runtime the world was built on. Nothing is wrong today, and no test is red. The
defect is a *future* one — it only bites at a runtime upgrade.

### 12.3 The hazard

`System.Random`'s seeded sequence is not guaranteed stable across .NET versions (Microsoft's own "Notes to
Callers"; see `05-csharp-libraries/README.md` §3). If the population and trait draws keep using it, a .NET
upgrade can silently change **which genoses exist and what every one of them is** — while the terrain, whose
generator was moved onto `WorldRandom`, stays bit-identical. That split is the worst case: the map still
matches its pinned hash, so the world looks unchanged, but every save and replay that depends on population
or traits has moved underneath it. This is exactly the "world-breaking if adopted later" failure the ban
exists to prevent, one layer up from where it was written.

### 12.4 The remedy, when it is wanted

Route the six call sites in §12.1 through `WorldRandom` (or an equivalent seeded PRNG) and add golden
vectors for population and traits, the same way the generator carries `WorldRandomTests`. This is a
**deliberate world-content change**: for a given seed it produces different genoses with different traits, so
it moves every save/replay and must be landed as one versioned break, not slipped in beside a runtime
upgrade. It is deferred, not rejected — the ban's reasoning applies to this path too; only the timing and
the content-hash break are why it is an exception rather than this card's work.
