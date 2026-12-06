# 04 — A Minecraft-style multi-pass pipeline, adapted to a 2D tile town

**Author:** Solution Researcher (@roberto) · **Date:** 2026-11-30
**Stream:** `docs/archive/world-generation/` · **Scope:** ground, water, parks, roads. Buildings are a separate stream.
**Status:** research + architecture recommendation. Docs only — no `.cs` file, no client file, no map is touched.

> **What "no budget" means here.** The brief says to ignore performance limits and design the cleanest *correct*
> architecture, then state what it costs. So §3–§7 optimise for correctness and determinism, not for milliseconds.
> §8 then prices the result honestly in CPU, memory, and person-weeks. If the clean design turns out to be
> affordable — and it does, by a wide margin — that is a finding, not a trick.

---

## 0. The recommendation in one page

Adopt Minecraft's **stage pipeline** — a fixed, ordered list of narrow passes, each with a declared read radius and
write radius, each a pure function of `(seed, pass version, coordinate, the layers it reads)` — but change **two**
things that do not survive the move to 2D:

1. **Add a geometry tier.** Minecraft is effectively infinite and never solves anything globally; it decides
   structures on a jittered grid and lets noise do the rest. GeneLife is **finite** (16000², or 32000²) and its
   features are **relational**: a river must reach the sea, a lane must join two towns, a bridge must be where the
   road meets the water. So the first tier runs on a coarse global grid (1 cell = 64 tiles), emits **sparse geometry**
   (polylines, polygons, graphs, site records) rather than tiles, and is computed once per world. The second tier is
   the chunk-local raster tier, which is the only tier that ever produces a tile.
2. **Keep the write radius at 0 for every pass.** Minecraft's `features` stage is the one stage allowed to write into
   its neighbours (radius 1 chunk), and that single decision is why vanilla worlds are *not* reproducible down to the
   block — the wiki says so explicitly: two worlds with the same seed and version can differ depending on the
   player's travel route, because feature order decides which of two overlapping features wins. Copy the pipeline,
   refuse that permission. Cross-chunk effects are handled by a **deterministic merge pass** over an explicit feature
   list, not by letting passes scribble on each other's chunks.

The resulting shape:

```
Tier G (global, once per world, coarse 64-tile grid, sparse geometry)
  P0 spec/seed ─ P1 fields ─ P2 water graph ─ P4 settlement graph ─ P5 road graph
                                    │                │                  │
Tier C (per chunk, 32×32 tiles, dense layers)        │                  │
  P3 ground material ◄──────────────┴────────────────┴──────────────────┘
  P6 lots & zoning ─ P7 scatter ─ P8 finish
```

Every arrow is a declared dependency; every pass is testable alone; every pass can be re-run without re-running its
predecessors, because its inputs are cached layers, not live objects. The whole world costs roughly **0.4–1.0 µs of
CPU per tile** (§8), i.e. ~10 s of wall clock on 16 cores for 16000² and ~40 s for 32000², and about **12–14
person-weeks** of engineering to build properly.

---

## 1. What "Minecraft-style" actually means, mechanically

"Minecraft-style" is not "use Perlin noise". It is five separable mechanisms, and it is worth naming them separately
because only four of them transfer.

### 1.1 The five mechanisms

**(a) A fixed, ordered list of narrow stages.** Java Edition's chunk advances through a linear status list. In the
1.18–1.21 form there are twelve: `empty → structure_starts → structure_references → biomes → noise → surface →
carvers → features → initialize_light → light → spawn → full`. In the current (26.x) form `noise`, `surface` and
`carvers` have been merged into a single `terrain` step, giving ten. Each stage has one job and one output shape.

**(b) A dependency pyramid with explicit radii.** Each stage declares how many neighbouring chunks it must read, and
the radii *accumulate*: `terrain` needs `biomes` at radius 1, `biomes` needs `structure_references` out to radius 3,
and structure starts reach radius 8 (the maximum structure distance). One chunk requested at `FULL` therefore claims
**529 chunks (23×23)** before a single step runs. That number is the price of long-range features expressed as chunk
dependencies, and it is the single most important number for a 1e9-tile world.

**(c) A write radius distinct from the read radius.** `terrain` may write only its own chunk (radius 0). `features`
may write one chunk out (radius 1, a 3×3 region). This is how a tree whose trunk is in chunk A gets its canopy drawn
in chunk B: A's feature step writes into B's proto-chunk, and B cannot reach `full` until all eight of its neighbours
have passed `features`, so the write lands before B is sealed.

**(d) Positional randomness.** Every random draw is reseeded from `(world seed, position, fixed index)` immediately
before use. There is no advancing global stream. As one reimplementation's notes put it: *determinism comes from
reseeding, not from ordering.* This is what makes chunk generation parallel and resumable.

**(e) Placement grids for sparse content.** Structures are not scattered by rejection sampling. A `structure_set`
divides the world into cells of `spacing` chunks and places at most one structure per cell, jittered inside the cell
by at least `separation` from the edge:
`spacing: 34, separation: 8, salt: 10387312` for villages; `spacing: 24, separation: 8` for ancient cities. This
gives a guaranteed minimum distance between instances, no global state, no overlap test, and O(1) evaluation per
cell — the single most reusable idea in the whole system.

### 1.2 Which mechanisms transfer, and which do not

| Mechanism | Transfers to GeneLife? | Why |
|---|---|---|
| Fixed ordered stage list | **Yes, wholesale** | This is the architecture. |
| Dependency pyramid with radii | **Yes**, but smaller — radii in *tiles* of geometry query, not chunks | Our features are relational, not noise-continuous. |
| Write radius > 0 | **No** — deliberately refused | It is the documented source of vanilla's non-reproducibility. |
| Positional randomness at every draw | **Yes, and mandatory** | This is what "seed-deterministic" actually means. |
| Placement grids (`spacing`/`separation`/`salt`) | **Yes, everywhere** | Trees, parks, settlement sites, landmarks, benches. |
| 3D density isosurfaces, 384-block columns, caves | **No** | We have no vertical axis. Terrain is a *classification*, not an isosurface. |
| Infinite world, never global | **No** | We are finite, and finiteness is an advantage: real hydrology becomes affordable. |
| Biomes from a 5-D climate space | **Yes** — climate is worth a full space because flat colour has no budget to hide behind. | **Corrected 2026-11-30:** there is no 8-colour art budget — the only rule is one tile = one colour, so 50+ ground materials are legitimate and a rich climate→material mapping is desirable, not wasteful. |

The honest summary: **copy the pipeline, not the terrain.** What makes Minecraft's generation good is that a
continent-scale decision and a grass-block-scale decision live in different stages with different costs and
different dependencies. That property is scale-independent, and it is exactly what a single `Classify(x, y)` method
cannot have.

---

## 2. Why GeneLife needs multi-pass — the four forces

### 2.1 Scale separation, in metres

The product world is 16000×16000 tiles at 1 tile = 1 m: **16 km per side, 256e6 tiles**. (The 32000² variant is
32 km, 1.024e9 tiles.) At a 1.4 m/s walk, a straight crossing takes **3.2 hours**. That is a county, not a town.

A county contains, at minimum, four spatial scales:

| Feature | Characteristic size | Tiles | Ratio to tile |
|---|---|---|---|
| Region / climate band | 5–20 km | 5 000–20 000 | 10³–10⁴ |
| Settlement | 1–4 km | 1 000–4 000 | 10³ |
| River / arterial road | 10–30 m wide, 10 km long | 10–30 × 10 000 | 10¹ × 10⁴ |
| Street lattice | 20–30 m pitch | 20–30 | 10¹ |
| Tree, bench, kerb | 1–3 m | 1–3 | 10⁰ |

A single noise field cannot serve a 10⁴ ratio: one octave count either washes out the 30 m lattice or produces
10 km of visual noise. Minecraft's answer is not "more octaves" — it is that **different stages own different
scales**, and the coarse stage's *output* becomes the fine stage's *input*. `continentalness` decides land vs ocean;
`final_density` decides stone vs air; `surface` decides grass vs sand. Three stages, three scales, three costs.

The current generator collapses all four scales into one classifier plus a uniform lattice
(`Genelife.Domain/Map/MapGenerator.cs`, `Classify` at `:81`), which is why the lattice is identical at the centre and
at the 16 km boundary.

### 2.2 Relational features

Some content is not a function of position at all; it is a function of *other content*.

- A river must flow downhill to a sea or a lake, not stop in mid-field.
- A lane must connect two settlements, and must bend around water (`LaneWaterPenalty`, `MapGenerationOptions.cs:102`).
- A bridge exists only where a road crosses water.
- A park must be inside a settlement, not in the sea.

Minecraft dodges most of this by having no real hydrology: rivers are a noise band, so they do not have to reach
anything. At 16 km with a visible coastline, "river that ends in a field" is a bug the player will see. Relational
features need a stage that sees the whole graph — which is exactly the **geometry tier**.

### 2.3 Discrete, non-overlapping content

Trees, benches, lamps, market stalls, park boundaries: each instance occupies area and must not overlap another.
The naive solution is rejection sampling against a global occupancy set — which is precisely the bug the current
`WaterField` had to be rewritten to escape (a global sequential sample is `O(area)`, holds an `O(area)` hash set, and
cannot be chunked; see the doc comment at `MapGenerator.cs:104-134`). Placement grids solve this in O(1) per
instance with a guaranteed minimum separation and **zero** shared state. That is the pattern to generalise, not just
to water.

### 2.4 Iteration cost

Terrain is the thing designers will tune most. In a single-pass generator, changing "how much park" means
regenerating the world. In a staged generator, `P4 landcover` can be re-run from cached `P1`–`P3` layers over a 16 km
world in a couple of seconds, and `P7 scatter` in under a second. The pipeline is not only a correctness device; it
is the tool that makes tuning possible at this scale.

### 2.5 What the current architecture costs — stated plainly, without blame

The present generator is a **one-pass radially banded lattice**. Everything is a pure function of the coordinate
(good — that property must be preserved), but the coordinate function is:

- **One city, centred.** Zoning and road region are concentric rings around the world centre (`CoreRadius`,
  `ResidentialRadius`, `IndustrialRadius`, jittered by `ZoneCellSize = 1024` cells). At 256² that reads as a town.
  At 16000² it reads as a single 16 km city with a 1 km downtown and 8 km of identical residential lattice — and a
  hard ring edge at the boundary of the map.
- **No hydrology.** Water is a 2 % hashed speckle confined to the road lattice (so it can never appear inside a lot).
  That is a defensible hack for a 256² map and a visible artefact at 16 km: no river, no lake, no coast, and the
  water tiles are 1-tile dots.
- **No countryside.** `Wilderness` is 4 % of lots in the outer ring; there is no land that is simply *not town*.
- **Roads that do not respond to terrain.** The lattice is laid over whatever is underneath; water only wins because
  `Classify` checks it first (`MapGenerator.cs:87-100`), which produces "river with a grid of road tiles in it"
  rather than a bridge.

None of this is a criticism of the code — it is exactly right for 256², and the pure-function refactor was a
prerequisite for everything below. It is a statement that **the world outgrew the model**, and that the fix is
structural (stages) rather than parametric (more knobs on the same function).

---

## 3. The architecture

### 3.1 Two tiers

**Tier G — global geometry.** Runs once per world, on a coarse grid of **1 cell = 64 tiles** (250×250 cells at
16000², 500×500 at 32000² — 62 500 / 250 000 cells, i.e. 4 KB–16 KB per int16 field). It emits *records*, never
tiles:

- `ElevationField` (int16, decimetres), `MoistureField`, `TemperatureField`, `ReliefField` — dense coarse rasters.
- `RiverGraph` — a list of polylines with width and flow order, plus lake polygons.
- `Coastline` — polygons from a marching-squares contour of elevation at sea level.
- `SettlementSites` — points with radius, tier (hamlet/village/town), and a seed.
- `RoadGraph` — polylines with class (arterial/collector/local/lane) and width, plus bridge records where the graph
  crosses water.
- `DistrictPolygons` — zone areas derived from settlement + road graph.

Tier G is the **only** place a global algorithm runs, and it is cheap because the grid is 4096× smaller than the tile
world. Its output is small, inspectable, diffable, and cacheable as a file you can eyeball.

**Tier C — chunk raster.** Runs per 32×32-tile chunk, reads Tier G records through a spatial index, writes its own
1024 tiles and nothing else. This is where flat colours are decided.

The split matters because it breaks the halo explosion: a 10 km river would force a 10 km read radius if it were a
noise feature, but as a polyline it costs a bounding-box query. **This is the central adaptation of Minecraft's model
to a finite 2D world, and it is the thing the design lives or dies on.**

### 3.2 The pass contract

```csharp
public readonly record struct PassId(byte Value);

public interface IChunkPass
{
    PassId  Id          { get; }
    int     Version     { get; }        // bump => this pass and everything downstream is invalid
    int     ReadRadius  { get; }        // in tiles, for local fields only; geometry uses an index query
    LayerId Output      { get; }

    void Apply(in PassContext ctx, ChunkBuffer dst);
}

public readonly ref struct PassContext
{
    public WorldSpec Spec { get; }
    public GeometryIndex Geo { get; }                    // Tier G records, spatial-indexed
    public ReadOnlySpan<byte> Read(LayerId layer, int radius); // previous-pass layers, halo included
    public ulong Random(int purpose, int x, int y);      // positional; see §6
}
```

Three properties are load-bearing:

1. **`Apply` is pure.** Same `(Spec, layers, x, y)` ⇒ same `dst` bytes. No clock, no ambient culture, no
   `Random`, no `Dictionary` iteration order, no `GetHashCode()` of a string.
2. **`Apply` writes only `dst`.** The chunk's own 32×32 buffer. No neighbour is reachable through the API; there is
   no `World` object to reach through. This is enforced by the type system, not by review.
3. **`Version` is part of the cache key and the spec hash.** Changing a pass without bumping its version is the
   terrain equivalent of shipping a stale migration.

### 3.3 The pyramid, for our passes

Unlike Minecraft, our radii do not accumulate to 11 chunks, because long-range features are geometry, not fields.
Only genuine local-field passes have a non-zero read radius, and the maximum is small:

| Pass | Tier | Reads | Read radius (tiles) | Writes |
|---|---|---|---|---|
| P0 spec | G | — | — | — |
| P1 fields | G | spec | — (coarse global) | 4 coarse rasters |
| P2 water geometry | G | P1 | global | river/coast/lake records |
| P3 ground material | C | P1 (bilinear), P2 (index) | 2 | 1 layer |
| P4 landcover/parks | C | P3, P5 district (index) | 4 | 1 layer |
| P5 road geometry | G | P1, P2, P4 sites | global | road graph + bridges |
| P6 lots & zoning | C | P5 (index), P3 | 1 | 2 layers |
| P7 scatter | C | P6, P3, P4 | **1 chunk** (see §5) | 1 layer + feature list |
| P8 finish | C | P3–P7 | 1 tile | final `TileFlags` + variant |

Worst case read halo: 4 tiles. A 32×32 chunk with a 4-tile halo is 40×40 = 1600 tiles — 1.6× the chunk, not 529×.
That is the entire dividend of the geometry tier, and it is roughly a **300× reduction in working set** versus a
literal port of Minecraft's radius-11 pyramid.

### 3.4 Layers, not one tile enum

Each pass writes its own layer. A layer is a `byte` (or `ushort` if a pass needs >256 values) per tile, dense within
the chunk, sparse across the world (a chunk is generated on demand and cached; the world is never a flat array).

| Layer | Type | Values |
|---|---|---|
| `Elevation` | `int16` per coarse cell | decimetres, 0–3000 |
| `Water` | `byte` | 0 = dry, 1 = river, 2 = lake, 3 = sea, 4 = marsh |
| `Ground` | `byte` | 0 asphalt, 1 paving, 2 grass, 3 park lawn, 4 dirt, 5 sand, 6 rock, 7 gravel |
| `Landcover` | `byte` | 0 none, 1 park, 2 woodland, 3 scrub, 4 farmland |
| `Road` | `byte` | 0 none, 1 lane, 2 local, 3 collector, 4 arterial, 5 bridge |
| `Lot` | `byte` | 0 none, 1 buildable, 2 reserved, 3 unbuildable |
| `Zone` | `byte` | `MapZone` values |
| `Prop` | `byte` | 0 none, 1 tree, 2 bench, 3 lamp, 4 stall… |
| `Variant` | `byte` | deterministic shade jitter for flat colour (§6.5) |

Why not one `TileFlags` byte, as today? Because `TileFlags` is a *composite* — it says road-beats-water-beats-lattice
— and a composite cannot be re-derived per pass, cannot be diffed per pass, and cannot be regenerated per pass. The
composite is the **last** pass's job (`P8`), and it is the only thing the client contract sees. Internally, the
layers stay separate.

### 3.5 The five invariants

1. **Purity.** A pass is a function of its declared inputs only.
2. **Own-chunk writes.** No pass mutates another chunk. Cross-chunk content is expressed as data (a feature list)
   and resolved by a deterministic merge.
3. **Declared halo.** A pass that reads outside itself declares the radius; the framework allocates the halo and
   refuses out-of-halo reads at test time.
4. **Salt discipline.** Every random draw is keyed by `(seed, passId, purposeId, x, y)` — never by a stream.
5. **Versioned contract.** Every pass carries a version; the world's signature is a hash of the spec *and* every
   pass version. Two worlds with the same signature are byte-identical, and a test proves it.

---

## 4. The pass catalogue

### P0 — `WorldSpec`

Not a pass; the immutable input. `Seed`, `Width`, `Height`, `SeaLevel`, `TileMetres`, plus the tuning record
(`RoadSpacing`, `WaterFraction`, zone percentages, park density). Its canonical hash is `SHA256` of a
fixed-format string — the same discipline as the current `ComputeSignature` (`MapGenerator.cs:471`), extended to
include per-pass versions:

```
"GeneLifeWorld|v1|seed=…|w=16000|h=16000|sea=…|P1=3|P2=1|P3=2|…"
```

The hash is the cache key and the client's invalidation signal. It must change when *any* pass's output changes,
and it must not be computed by regenerating tiles — a signature that costs a world generation is not a signature.

### P1 — Fields (coarse, global)

Four independent noise fields on the 64-tile grid, each a sum of octaves with **different** characteristics:

| Field | Octaves | Base wavelength | Used for |
|---|---|---|---|
| `Elevation` | 6 | 8 km | coast, rivers, slope, buildability |
| `Relief` (ridged) | 4 | 4 km | hills, rock exposure, road cost |
| `Moisture` | 4 | 6 km | grass vs scrub vs sand, woodland |
| `Temperature` | 2 | 16 km | optional tint, snow line at map edge |

Two techniques worth naming:

- **Domain warping** on `Elevation` before the octave sum (`p' = p + w · noise(p/λ_w)`), which turns the
  characteristic "blobby noise" coastline into something with bays and peninsulas. One warp field, two octaves,
  applied to the elevation sample coordinates only.
- **Quantise at the boundary.** `Elevation` is stored as `int16` decimetres. Downstream passes never see a float
  elevation, only the quantised value. This is what makes "same seed ⇒ same world" survive a CPU change (§6.4).

### P2 — Water geometry (coarse, global)

The hardest pass, and the one with no Minecraft analogue. Pipeline:

1. **Depression fill** on the coarse `Elevation` with **Priority-Flood** (Barnes, Lehman & Mulla 2014): flood inward
   from the map edge with a priority queue ordered by elevation, raising every interior cell to its spill point. The
   result has no local minima, so every cell drains. Cost is `O(n log n)` on 62 500 cells — microseconds.
2. **Flow accumulation**: route each cell to its lowest neighbour (D8 is fine at 64 m resolution), accumulate
   upstream area. A cell becomes a river when accumulated area exceeds a threshold scaled by `WaterFraction`.
3. **River polylines**: walk the flow graph downhill from source cells, merge tributaries at confluences, and emit
   one polyline per reach with a width derived from accumulated area (`w = clamp(2 + k·sqrt(area), 2, 24)` tiles).
4. **Lakes**: Depression-Fill already knows the filled volume; any cell raised by more than a threshold and with
   area > `minLake` becomes a lake polygon.
5. **Coastline**: marching squares on `Elevation == SeaLevel`, simplified with Douglas–Peucker to ~1 tile tolerance.

Two determinism requirements, both easy to get wrong: the priority queue must break ties by **cell index**, not by
insertion order, and the flow-graph traversal must sort neighbours by a fixed compass order (N, NE, E, …), not by
whatever the dictionary yields.

Output: `RiverGraph` (≈ 20–200 polylines for a 16 km map), `LakePolygons`, `CoastPolygons`. Tens of kilobytes.

> **Why not noise rivers?** Because a noise band cannot be *the* river that the bridge is on. Once the bridge, the
> floodplain, the riverside park and the ferry all need to agree, the river must be a first-class object. This is
> the difference between "terrain that looks like water" and "a world with a river in it".

### P3 — Ground material (chunk)

Pure classification, per tile, from quantised fields plus geometry proximity:

```
if in sea polygon            -> water(sea)
else if in lake polygon      -> water(lake)
else if dist(river) < w/2    -> water(river)
else if dist(coast) < 6      -> sand
else if slope > s1           -> rock
else if moisture > m1        -> grass
else if moisture < m0        -> dirt / scrub
else                         -> grass
```

`dist(river)` is a distance to polyline segments, restricted to segments whose bounding box intersects the chunk
expanded by `maxRiverWidth/2`. With a uniform-grid index keyed by chunk, that is a handful of segment tests per
tile. This is the pass that makes water read as *shaped* rather than *speckled*.

### P4 — Landcover and parks (chunk)

Two mechanisms:

- **Parks** as *placement-grid polygons*: a grid of `spacing = 24` chunks (768 tiles ≈ 0.8 km) with `separation = 6`,
  each cell hashed to decide "park or not" (`p ≈ 0.35` in settlement, `0.05` outside), a jittered centre, and a
  radius jittered 60–140 tiles. The polygon is then clipped to land and to the settlement boundary. No overlap is
  possible by construction.
- **Woodland** as a *density field*: `woodland(x,y) = f(moisture, distance-to-settlement)` thresholded, then
  smoothed once with a 3×3 majority filter. Trees are placed in P7, not here; P4 decides *where forest is*, P7
  decides *where each tree is*.

Splitting "region" from "instance" is the same split Minecraft makes between `biomes` and `features`, and it is what
lets woodland have a soft edge while individual trees still have a hard, non-overlapping position.

### P5 — Road geometry (global, but consumes chunk-tier district data)

Roads are the subject of `03-roads-rectilinear`; this pass only states its **contract with the pipeline**:

- Input: `SettlementSites`, `RiverGraph`, `Elevation` (slope cost), `DistrictPolygons`.
- Output: `RoadGraph` — polylines with class and width, plus bridge records at water crossings.
- Method: a rectilinear lattice per district (the existing approach, kept), *plus* routed connectors between
  settlements and across water, with an integer-cost A*/least-cost path (`cost = length × (1 + slopePenalty) +
  waterPenalty`, all integer).
- Determinism: the priority queue breaks ties by `(cost, nodeId)`; no float accumulation; no hash-set iteration.

The important architectural point: **roads are geometry, not a predicate**. Today `Classify` asks "is this tile on
the lattice?" — an O(1) predicate with no memory of where the road goes. Once a road must bend around a hill and
bridge a river, it must exist as an object, be rasterised by distance field in P6, and be queryable by P7 (so a
bench is not placed in the middle of it).

### P6 — Lots and zoning (chunk)

Derived per tile from `RoadGraph` distance (a lot is the region between roads) plus district polygon membership.
Zone assignment is a lookup into `DistrictPolygons` — no distance rings, no quotas. The existing `MapZone` enum
survives unchanged; what changes is that a zone is now *where the settlement graph says it is*, not *how far from the
world centre the tile is*.

The lot layer also records **unbuildable** tiles (water, slope, park) so building placement (the later stream) can
fail fast instead of discovering the problem at placement time.

### P7 — Scatter (chunk) — the only pass with cross-chunk effects

Trees, benches, lamps, bins, stalls, flower beds. Handled by placement grids, not rejection sampling:

```
for each grid cell c overlapping chunk+halo:
    h = Hash(seed, PASS_SCATTER, SPECIES, c.x, c.y)
    if h % 1000 < density(c) * 1000:
        pos = cellOrigin + jitter(h)
        if allowed(P3, P4, P6, pos): emit feature(pos, type(h))
```

A cell is owned by exactly one chunk (the one containing its origin), so the *decision* is chunk-local and needs no
halo at all. The only complication is that the *artefact* (a 3×3 tree canopy, a 2×1 bench) may extend into a
neighbour. That is §5.

### P8 — Finish (chunk)

The composite. Priority order, applied once, per tile:

```
road/bridge  >  water  >  built surface  >  park  >  ground
```

Emits the final `TileFlags` (the client contract) plus a `Variant` byte derived from `Hash(seed, PASS_FINISH,
VARIANT, x, y)`. The variant is what keeps flat colour from looking like a spreadsheet: two adjacent grass tiles get
slightly different shades, deterministically, at zero storage cost. This is the entire "art" budget for
`06-colored-tile-style`, and it belongs in the pipeline, not the renderer.

P8 is also where the **autotile mask** is computed if the client wants one (edge/corner bits per material), since it
is the first pass that sees all layers at once.

---

## 5. Cross-chunk effects: the hard part, and the ruling

### 5.1 The three options

**(a) Enlarge the halo.** Declare a read radius of 2 and let each chunk decide everything within 2 tiles. Works for
canopies (≤ 3 tiles) and fails for anything bigger: a 200-tile park would need a 200-tile halo, and a 10 km river
would need a 10 km halo. Doomed as a general strategy; acceptable as a *local* one.

**(b) Owner decides, neighbour writes.** Minecraft's model: chunk A's feature step writes into chunk B. Requires a
mutable region buffer, a lock or an ordering discipline, and makes the result a function of generation order. This
is exactly why two vanilla worlds with the same seed can differ — the wiki documents it — and why every independent
reimplementation has to *replay the scheduler* to reproduce vanilla output.

**(c) Owner emits, merge resolves.** Chunk A emits `Feature { type, x, y, size, priority }` into a **feature list**
stored alongside its layer. A later pass (`P8`, or a dedicated `P7.5 merge`) reads the feature lists of the 3×3
neighbourhood, sorts them by a total order, and applies them to its own chunk only. Nothing is written outside the
chunk; the merge is a pure function of the 3×3 feature lists; and the sort makes the result independent of the order
in which the neighbours were generated.

### 5.2 The ruling

**Use (c) for everything that crosses a chunk boundary, and (a) only where the reach is ≤ 2 tiles.**

The total order is `(priority DESC, typeId ASC, y ASC, x ASC, chunkX ASC, chunkY ASC)` — a total order over all
features in the 3×3, so ties are impossible and the merge is a deterministic fold. The cost is one extra small
buffer per chunk (typically < 64 features) and one 3×3 read, which is ~9 KB per chunk. That is a rounding error, and
it buys a property vanilla does not have: **generation order does not affect the world**, so chunk generation can be
parallelised, resumed, and re-ordered freely, and a bug is a bug rather than a scheduling artefact.

### 5.3 Worked example: the tree on the border

Chunk (7, 3) places a tree at `(x=1022, y=97)`, one tile from its right edge. Its 3×3 canopy crosses into (8, 3).

1. P7 in chunk (7,3) writes the trunk and the canopy part that falls inside (7,3), and appends
   `Tree(1022, 97, radius 1, seed 88)` to its feature list.
2. When chunk (8,3) is generated, its P7.5 merge reads the feature lists of the 3×3 around it, finds the tree,
   sorts it into the local order, and applies the canopy part inside (8,3)'s bounds.
3. Chunk (8,3)'s own P7 may also have placed a bush at the same tile. The merge order (tree priority > bush)
   decides, deterministically, and identically no matter which chunk was generated first.

No locks, no partial chunks, no ordering replay. The tree is whole because two chunks each computed their half from
the same record.

### 5.4 Why not just let P7 write radius 1?

Because the moment a pass can write outside its chunk, three properties die at once: parallel generation without
ordering, resumability from a partial cache, and byte-identical output under a different streaming pattern. Minecraft
accepts that cost because it needs infinite worlds and has a single-threaded feature stage. We have a finite world
and want a 16-core generator. Different constraints, different answer.

---

## 6. Determinism engineering

This section is where most of the actual risk lives. Terrain bugs are visible; determinism bugs are invisible until a
player reports a different map on a different machine.

### 6.1 Positional hashing, never streams

```csharp
static ulong Mix(ulong z)          // SplitMix64 finalizer
{
    z += 0x9E3779B97F4A7C15UL;
    z  = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
    z  = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
    return z ^ (z >> 31);
}

static ulong Hash(ulong seed, byte pass, ushort purpose, int x, int y)
{
    ulong h = seed;
    h = Mix(h + 0x9E3779B97F4A7C15UL * pass);
    h = Mix(h + 0x9E3779B97F4A7C15UL * purpose);
    h = Mix(h + 0x9E3779B97F4A7C15UL * (uint)x);
    h = Mix(h + 0x9E3779B97F4A7C15UL * (uint)y);
    return h;
}
```

Rules:

- **Mix, don't add.** `seed + x * 73856093 ^ y * 19349663` is a common pattern with visible lattice artefacts at
  large coordinates; the finalizer matters.
- **Every purpose gets its own salt.** Trees and benches in the same cell must not correlate. Reserve a `purpose`
  enum per pass (`0 = density`, `1 = jitter`, `2 = species`, `3 = size`).
- **Never a sequential stream.** If a pass creates `new Random(seed)` and draws per tile, its output depends on the
  *order of iteration*, which changes the moment you parallelise, add a skip, or change the chunk size. This is the
  single most common way a "deterministic" generator stops being deterministic. A sequential stream is acceptable
  only where the iteration order is itself part of the contract and is tested (e.g. a coarse global solve over a
  fixed row-major grid).
- **`string.GetHashCode()` is randomised per process** in .NET. It must never appear in a generation path. Neither
  may `Dictionary`/`HashSet` enumeration order, `object.GetHashCode()`, or `Guid.NewGuid()`.

### 6.2 Integer-first arithmetic

Floating point is *nearly* deterministic and that is worse than being clearly non-deterministic. .NET may contract
`a * b + c` into FMA, may vectorise via `System.Numerics`, and `Math.Sin`/`Math.Pow`/`Math.Exp` are not
bit-specified across platforms or runtime versions. A noise function that uses `MathF.Sin` for its lattice hashing
will eventually differ between x64 and ARM64.

The clean answer, and the recommendation:

- **Tier G fields are computed in 32-bit fixed point** (16.16) with an integer hash lattice and integer
  interpolation. No `double` anywhere in the value path. It is maybe 20 % more code and it is exactly reproducible.
- **Tier C passes are integer arithmetic on quantised inputs**, apart from distance-to-segment, which uses `double`
  and is then quantised to tiles-in-`int`. Distance is used only as a threshold, and the thresholds are chosen away
  from representable boundaries (e.g. `dist < w/2 + 0.25`), so a 1-ulp difference cannot flip a tile.
- Any remaining `double` use is confined to *heuristics that never cross a pass boundary*.

This is a stronger guarantee than Minecraft offers (vanilla's `legacyRandomSource` and float noise are stable in
practice on the JVM, but not formally), and it is achievable here because the world is small in the only place it
matters: the coarse grid.

### 6.3 Deterministic graph algorithms

The global passes are graph algorithms, and graph algorithms are where determinism goes to die:

- **Priority queues**: `PriorityQueue<T, (int cost, int id)>` with `id` as the tiebreak. Never rely on insertion
  order; .NET's `PriorityQueue` is not stable.
- **Neighbour iteration**: a fixed compass order array, not a `Dictionary` of offsets.
- **Set iteration**: sort before iterating, always. If a step's output depends on the order it visits a set, that
  set must be an ordered structure.
- **Union-find**: union by rank with index tiebreak; path compression is fine (it does not change the partition).
- **Floating-point path costs**: don't. Integer costs only, or two equal-cost paths will diverge across platforms.

A useful review question for every global pass: *"what happens if I reverse the iteration order of every collection
in this method?"* If the answer is "the world changes", the pass is not deterministic in the sense we need.

### 6.4 Tests that actually prove it

1. **Per-pass golden hashes.** For a fixed spec, hash each layer over a fixed 8×8-chunk sample region. Any change to a
   pass's output changes exactly the passes downstream of it, and the diff names them.
2. **Order-shuffle test.** Generate the same 8×8 region in row-major, column-major, random order, and 16 threads;
   assert identical hashes. This is the test that catches cross-chunk writes.
3. **Chunk-size independence.** Generate the same tiles with chunk sizes 16, 32, 64; assert identical output. This
   catches "I used the chunk boundary as an implicit feature boundary".
4. **Platform test.** Run the golden hashes on x64 and ARM64 (or at least on two runtime versions). If a hash
   differs, a float leaked into a decision.
5. **Regeneration test.** Delete the cache for P7 onward, regenerate, assert the final world hash is unchanged. This
   proves the passes truly depend only on their declared inputs.
6. **Determinism under seeded failure.** Inject a fault at chunk N and re-run; the other chunks' hashes must not
   change.

### 6.5 Colour jitter is a pass, not a renderer feature

Because the final art is flat colour, the *only* visual richness available at 1 m resolution is per-tile shade
variation, and it must be deterministic: a tile that changes shade when you walk away and back is a bug. Put
`Variant = Hash(seed, P8, VARIANT, x, y) & 7` in the tile record, quantised to 8 shades per material, and let the
renderer map `(material, variant)` to a colour. Do not compute it client-side from position — the client's hash and
the server's must not be two implementations of the same idea.

---

## 7. Versioning, caching, and cheap iteration

### 7.1 The cache key

```
worldSignature = SHA256(specString || passVersions)
chunkKey       = (worldSignature, chunkX, chunkY)
layerKey       = (chunkKey, layerId, passVersion)
```

A pass version bump invalidates that layer and everything downstream — computed by the DAG, not by hand. A spec
change (seed, size, any tuning value in `WorldSpec`) invalidates everything.

### 7.2 What to persist

- **Tier G records**: always. They are small (tens of KB), they are the interesting artefact, and they make the world
  inspectable and diffable outside the game (render the river graph to SVG; diff two seeds).
- **Tier C layers**: cache the *final* layer per chunk (the tiles the contract serves). Do not persist intermediate
  layers in production; keep them in memory for the duration of a generation job. They are derived, and derived data
  that is persisted becomes a migration liability — the same rule the GDD already applies to interiors
  (`docs/GDD/03-world-and-space.md` §3.4: derived from a template, never serialised).
- **Per-pass golden fixtures**: in the repo, tiny (a few chunks), and regenerated by a tool, never by hand.

### 7.3 The iteration loop this buys

| Change | Cost |
|---|---|
| Park density | P4 → P6 → P8 over the visible region: ~1 s |
| River threshold | P2 (global, ms) → P3 → P8 for affected chunks |
| Road class widths | P5 (global, s) → P6 → P8 |
| Noise octaves | P1 → everything: a full regenerate (seconds) |
| Seed | everything |

The important number is the third row: re-tuning roads is a *seconds* operation, not a world regeneration, because
P1–P4 are cached and P5 is geometry.

---

## 8. What it costs

### 8.1 Compute

Cost model: **0.4–1.0 µs of CPU per tile for the whole stack** (P1–P8), dominated by P1's octave sampling (≈16 noise
evaluations/tile) and P7's per-cell hashing. This is an **estimate**, not a measurement; §8.5 says how to measure it.

| World | Tiles | Chunks (32²) | CPU @ 0.6 µs | Wall @ 16 threads | Wall @ 8 threads |
|---|---:|---:|---:|---:|---:|
| 16000² | 256 000 000 | 250 000 | ~154 s | ~10 s | ~19 s |
| 32000² | 1 024 000 000 | 1 000 000 | ~614 s | ~38 s | ~77 s |

Per chunk: **~0.6 ms** at 32×32. A 40×25-chunk viewport (1280×800 tiles at 1 tile = 32 px) is 1000 chunks ≈
**0.6 s of CPU**, i.e. ~40 ms on 16 cores — comfortably inside a streaming budget, and the chunk is the unit of
cancellation, so a viewport that moves mid-generation drops work instead of stalling.

Tier G is negligible: 62 500 cells (16000²) at ~200 ns/cell for four fields = **12 ms**, plus a few ms for
Priority-Flood. It is computed once, at world creation, and never again.

### 8.2 Memory

| Item | 16000² | 32000² |
|---|---:|---:|
| Final tiles, 1 byte/tile | 256 MB | 1.0 GB |
| Final tiles, 2 bytes/tile (material + variant) | 512 MB | 2.0 GB |
| Coarse fields, 4 × int16 @ 64-tile cells | 0.5 MB | 2 MB |
| Geometry records (rivers, roads, coast, sites) | < 5 MB | < 20 MB |
| In-flight chunk (32² + 4 halo, 8 layers) | ~13 KB | ~13 KB |
| Working set, 21×21 chunk region | ~6 MB | ~6 MB |

The 1 GB figure for a fully materialised 32000² world is why the world must never be a flat array in RAM: stream
chunks, cache the visible region, persist the rest. At 16000² (256 MB) a server *could* hold it all, and probably
should for the simulation's sake — but the generator should not assume it.

### 8.3 Storage

Raw 1 byte/tile is 256 MB / 1 GB. The existing chunk contract already transports run-length encoded `TileFlags`;
flat-colour terrain with 20–30 m road pitch and large grass regions is extremely run-friendly, so the on-disk form
will be a small fraction of raw. Do not budget a specific ratio until it is measured — but do budget that the
*representation* must be RLE or similar, not the raw layer.

### 8.4 Engineering

| Work | Estimate |
|---|---:|
| Pass framework, layer buffers, halo allocator, DAG, cache keys | 2 wk |
| Determinism harness (golden hashes, shuffle/thread/chunk-size/platform tests) | 2 wk |
| P1 fields (integer fixed-point noise, warping) | 2 wk |
| P2 water geometry (Priority-Flood, flow accumulation, polylines, coast contour) | 3 wk |
| P3 ground + P4 landcover/parks | 2 wk |
| P5 road geometry integration (consumes `03`) | 2–3 wk |
| P6 lots/zoning, P7 scatter+merge, P8 finish | 2 wk |
| Tuning, perf, migration and parity tests | 2 wk |
| **Total** | **~17–19 person-weeks** |

The framework and the determinism harness are 4 of those weeks and are the part teams skip. They are also the part
that decides whether the other 13 are recoverable.

### 8.5 What is *not* included, and what to measure first

The estimate above is a design cost, not a schedule. Three things should be measured with a spike before committing:

1. **Actual noise cost per tile** on the target hardware, integer vs double. A 1-hour benchmark decides whether the
   whole stack is 0.4 or 1.2 µs/tile.
2. **RLE ratio** on a synthetic flat-colour world at 16000².
3. **Priority-Flood output quality** on the real elevation field — whether the coarse 64 m grid produces rivers that
   look like rivers at 1 m, or whether the grid needs to be 32 m (4× the cells, still trivial).

---

## 9. Pitfalls, in the order they will bite

1. **Sequential RNG inside a chunk pass.** Works single-threaded, breaks on the first parallel run. Test #2 catches
   it; nothing else will.
2. **Halo too small for the feature.** A 3×3 canopy needs 1 tile; a 5×5 park bench cluster needs 2; a "plaza" needs
   a declared radius or it clips. Declare the reach per feature type and derive the pass halo from the maximum, not
   from intuition.
3. **Chunk boundary as implicit feature boundary.** A forest that stops dead on a 32-tile grid is the classic tell.
   Fix: features are decided in a continuous field or by a grid whose cells are independent of the chunk grid.
4. **Float in a threshold.** `if (noise > 0.5f)` where `noise` is a float sum: fine until the compiler vectorises
   differently. Quantise, then compare integers.
5. **`GetHashCode()` / dictionary order.** Silent, platform-dependent, and impossible to debug from a screenshot.
6. **Pass version not bumped.** The world regenerates with new code but serves cached chunks from the old pass.
   Store the version *with* the layer, and assert it on read.
7. **Global pass recomputed per chunk.** The single most expensive mistake possible: Priority-Flood per chunk is
   `O(chunks × cells log cells)`. Tier G must be computed once and cached by world signature.
8. **Geometry index stale after a spec change.** The index is derived from Tier G; it must be rebuilt when the
   signature changes, not when the process restarts.
9. **Roads drawn on water.** The current composite's "water beats lattice, segment beats water" rule is a patch over
   the absence of bridges. With geometry, the bridge is a record and the rule disappears.
10. **Zone rings that survive into the new design.** If P6 still assigns zones by distance from the world centre, the
    16 km map is still one city. Zones must come from settlement polygons.
11. **A signature computed by generating.** If `ComputeSignature` ever walks tiles, it becomes O(area) and its cost
    grows with the world. Hash the inputs, never the output.
12. **Lighting/autotile computed in the renderer.** Any derived visual property that is not in the tile record will
    be computed twice (server and client) and diverge. P8 owns it.

---

## 10. Migration from today's generator

The current code is a much better starting point than it looks, because the hard property — *the map is a pure
function of the coordinate* — is already true (`MapGenerator.cs:8-17`, `TileGrid.Lazy`). The migration preserves it
and adds stages around it.

| Step | Change | Risk |
|---|---|---|
| 1 | Introduce `LayerId`/`ChunkBuffer`/`IChunkPass`; wrap the existing `Classify` as `P8`-only (one pass, no fields). | Low. Output unchanged; hashes pinned. |
| 2 | Add P1 (coarse fields) and P3 (ground material) — grass/dirt/sand only, no water change. | Low. Terrain gains variation; roads unchanged. |
| 3 | Replace the speckle `WaterField` with P2 geometry + P3 rasterisation. **This is the visible change**; every golden tile digest moves. | Medium. Do it as one versioned break, with before/after renders. |
| 4 | Replace distance-ring zoning with P4/P6 district polygons and settlement sites. | Medium. Zone counts change; building placement must be re-validated. |
| 5 | Move roads from "lattice predicate" to `RoadGraph` geometry + P6 rasterisation. | High, and depends on `03`. |
| 6 | Add P7 scatter and P8 variants. Pure addition. | Low. |

Steps 1–2 are safe to land independently and prove the framework. Step 3 is the one that needs a PO decision about
how much the map is allowed to change at once.

---

## 11. Open questions

1. **One settlement or many?** At 16 km, a single town is implausible; a settlement graph (1 town + 4–8 villages +
   countryside) is the natural read. That is a PO call, but it changes P4/P5/P6 substantially. (§2.5 assumes many.)
2. **Sea or no sea?** The current map has no coast. A coastline is the cheapest way to make 16 km legible (you can
   always orient by the water), but it consumes a large fraction of the map. Sea level is a P1 parameter.
3. **Rivers navigable?** If yes, the river graph needs connectivity guarantees and P5 must respect it; if no, it is
   decoration with a floodplain.
4. **Does the simulation need the coarse fields?** If commute cost depends on slope, `Elevation` becomes a simulation
   input, not just a generation input, and must be persisted (it is 0.5 MB — fine).
5. **Chunk size 32 or 64?** 32 gives finer cancellation and smaller halos; 64 halves the per-chunk overhead. Measure
   after step 1.
6. **How much of the world is pre-generated?** A 16000² world at 0.6 µs/tile is 154 s single-threaded. Generating it
   all at world creation is defensible; generating on demand is more flexible. The pipeline supports both, but the
   choice affects whether Tier C needs persistence at all.

---

## 12. References

**Minecraft mechanics** (verified 2026-11-30)

- Minecraft Wiki, *World generation* — stage list, proto-chunk vs level chunk, and the explicit statement that
  feature spill-over makes generation order affect the result: "it is therefore also possible for two worlds
  generated with the same seed, from the same version of Minecraft, to differ slightly depending on the players'
  travel routes". <https://minecraft.wiki/w/World_generation>
- *The chunk generation pipeline* (minecraftdocs.dev, verified against 26.3) — the ten statuses, the
  `swept to`/`may write` table (`terrain` radius 0, `features` radius 1), the 529-chunk claim for one `FULL` chunk,
  and the accumulated-dependency pyramid. <https://minecraftdocs.dev/systems/world/chunk-generation-pipeline>
- Minecraft Wiki, *Structure set* — `spacing` / `separation` / `salt` / `spread_type`, with vanilla values
  (villages `34/8/10387312`, ancient cities `24/8`). <https://minecraft.wiki/w/Structure_set>
- Minecraft Wiki, *Noise settings* and *Noise router* — continentalness / erosion / weirdness / temperature /
  vegetation / depth as composable density functions of position.
  <https://minecraft.wiki/w/Noise_settings> · <https://minecraft.wiki/w/Noise_router>
- JSPrismarine research notes, *Java chunk generation pipeline* — "determinism comes from reseeding, not from
  ordering", and the status/radius table. <https://github.com/JSPrismarine/JSPrismarine/blob/master/docs/research/java-chunk-generation-pipeline.md>

**Technique**

- R. Barnes, C. Lehman, D. Mulla, "Priority-Flood: An optimal depression-filling and watershed-labeling algorithm for
  digital elevation models", *Computers & Geosciences* 62 (2014), 117–127.
- S. Eiserloh, "Math for Game Programmers: Noise-Based RNG", GDC 2017 — positional hashing instead of streams;
  unordered access, lock-free parallelisation, record/playback.
- R. Bridson, "Fast Poisson Disk Sampling in Arbitrary Dimensions", SIGGRAPH Sketch 2007 — the sampling pattern that
  placement grids approximate in O(1).
- K. Perlin, "An Image Synthesizer", SIGGRAPH 1985; and the standard fBm/ridged/domain-warp constructions.
- R. Smelik, T. Tutenel, R. Bidarra, B. Benes, "A Survey on Procedural Modelling for Virtual Worlds", *Computer
  Graphics Forum* 33(6), 2014 — the scale-stratified view of procedural world generation this document adopts.

**This repository**

- `Genelife.Domain/Map/MapGenerator.cs` — `GeneratorVersion = 6`, `Classify` (`:81`), `WaterField` (`:136`), the
  pure-function rule (`:8-18`), `ComputeSignature` (`:471`).
- `Genelife.Domain/Map/MapGenerationOptions.cs` — ring radii, percentages, `ZoneCellSize`, `LaneWaterPenalty`.
- `Genelife.Domain/Map/ChunkTerrain.cs` — the `O(1)` dominant-terrain fast path, and its measured 99.7 % agreement.
- `docs/GDD/03-world-and-space.md` §3.1–3.3 — the 16000² extent, 1 tile = 1 m, and the "derived, never serialised" rule.
- `docs/archive/world-scale-migration-32000.md` §4.1 — Rule 1 (a tile is a pure function of its coordinate).
- `docs/archive/road-network-zoning.md` §6.1–6.4 — the tiered road network this pipeline's P5 must integrate.
- `docs/archive/world-generation/03-roads-rectilinear/` — road geometry (owner of P5's method).
- `docs/archive/world-generation/06-colored-tile-style/` — the flat-colour palette P8's `Variant` feeds.
