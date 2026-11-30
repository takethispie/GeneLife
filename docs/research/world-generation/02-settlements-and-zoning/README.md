# Settlements and Zoning — where cities go and how their districts are shaped

Stream: `02-settlements-and-zoning`
Depends on: `01-terrain-and-climate` (elevation, slope, water, biome, resources), `03-roads-rectilinear` (trunk corridors, block lattice), `06-colored-tile-style` (palette budget).
Binding constraints: one tile = one metre; world 16 000–32 000 tiles on a side; roads are straight cardinal lines, 2 tiles wide; **flat coloured tiles are the final art**, so a zone must be legible as a solid colour region; every shape must be expressible on a rectangular tile grid.

This document answers two questions and nothing else:

1. **Where do settlements go**, at what size, and how far apart?
2. **How is the land around and inside them divided into zones** so the result reads as a real landscape instead of a bullseye?

---

## 0. Summary of the recommendation

| Layer | Representation | Shape source |
|---|---|---|
| Settlement list | explicit `Settlement { x, y, rank, radius }` records | scored siting, greedy with rank-dependent minimum spacing |
| Urban extent | one continuous scalar field `I(x,y)` per settlement, summed | warped, anisotropic, polycentric kernels |
| Zones | **per-class score fields, resolved by `argmax`** | independent noise per class, terrain/corridor affinity terms |
| District boundaries | quantised to the **block lattice** derived from the road grid | union of whole blocks, never a diagonal pixel line |
| Rural band | same argmax, class set swapped to farmland/orchard/pasture/woodlot | low-frequency mosaic + ribbon cells along roads |
| Edges | compatibility relaxation (2–3 passes) + explicit buffer classes | never a hard cut between two saturated colours |

The single most important decision in this document: **no zone may be defined as a function of one scalar distance field.** Nested thresholds over a single field is precisely how concentric rings are produced, and no amount of noise on top fixes the nesting. See §2.

---

## 1. What the literature and real cities actually say

### 1.1 The concentric model is the thing we are trying to avoid

Burgess's 1925 concentric zone model describes a city as five rings around a CBD; it was formulated on early twentieth-century Chicago and is criticised for assuming an isotropic plain, ignoring transport and physical geography, and failing outside the United States.[11] Two corrections followed, and both are directly implementable as generation rules:

- **Hoyt's sector model (1939)** — zones do not expand in uniform rings but as **wedges radiating outward along major transport routes or natural corridors**; the dominant force is the transport corridor, not distance from the centre.[11]
- **Harris and Ullman's multiple nuclei model (1945)** — large cities have **several independent centres**, each functionally specialised, and no regular pattern governs where the satellites sit relative to each other; the dominant force is the *compatibility and incompatibility of land uses*.[11]

Any generator that only knows "distance from the CBD" reproduces Burgess, which is the model every urban geography course teaches as *wrong*. The generator must encode corridors (Hoyt) and multiple nuclei with compatibility rules (Harris–Ullman) as first-class mechanisms, not as decorations.

### 1.2 Density does fall off exponentially — but from *every* centre, additively

Clark's 1951 result is that residential density in a city falls off as a negative exponential in distance from the centre, `ρ = A·e^(−b·d)`, and this holds across cities, countries and two centuries.[9] Later work generalises it to polycentric cities as a **sum of one exponential per centre**, `ρ_i = Σ_j A_j·e^(−d_ij / b_j)`, with the additive form argued as the realistic choice when centres are neither perfect substitutes nor strictly complementary.[10]

Two consequences for us:

- The exponential gives a principled, tunable shape for a *single* settlement's footprint, and it is trivially evaluable per tile: `A * expf(-d / b)`.
- The **sum over centres** is the correct way to let two nearby settlements blend without merging into a blob: additive kernels overlap in the fringe, and the overlap is exactly the peri-urban band (§9). Alternatives explored in the literature are the *upper envelope* (nearest centre wins — keeps towns sharply separate, gives hard boundaries) and the *product* (centres strongly reinforce each other — only usable within one city's nucleus set).[10]

### 1.3 Urban land use models have already been turned into generator code

Groenewegen et al. generate city layouts from 18 district types placed by a **suitability function**, then rasterised through a Voronoi diagram with noise added, then streets.[1] Their district placement is a weighted sum of five terms:[1]

```
S = w_d·S_d + w_t·S_t + w_a·S_a + w_r·S_r + w_h·S_h
S_d = Σ_i A_di · 1/(d_i − min)        A_di ∈ [−100, +100]
```

where `S_d` is attraction/repulsion toward the *n* already-placed districts (distance `d_i` to district `i`, `min` = minimum centre spacing), `S_t` terrain affinity, `S_a` position within the city (the socio-economic gradient), `S_r` distance from rivers, `S_h` distance from highways. District types carry per-type coefficients, and the weights are re-tuned per city archetype — in their North American model the highway term dominates, in the European model terrain and the historic core dominate.[1] They also report that the best results come from generating **about twice as many candidate locations as there are districts** and letting each district claim the best remaining candidate.[1]

This is the closest published match to our problem: a small set of named district classes, each with taste (attraction/repulsion), placed on a raster from high-level inputs, with an explicit colour per class in their figures. Two things they do that we should *not* copy: straight Voronoi cells (they add noise afterwards to hide it) and a purely monocentric `S_a` term (their cities are single-core by construction).

### 1.4 Emergent growth (CA) produces the ragged edges, fields produce the structure

SLEUTH is the best-documented urban growth CA: urbanisation is driven by a seed urban layer, a road hierarchy weighted by class, and slope, with four growth behaviours — **spontaneous growth, new spreading centres, edge growth and road-influenced growth** — governed by diffusion, breed, spread, slope-resistance and road-gravity coefficients, plus an exclusion layer for water and reserves.[2][3] Slope above a critical value (commonly cited as 21 %) cannot be urbanised.[2]

Three lessons survive translation to a one-shot world generator (we are not simulating history):

- The four behaviours are the right *vocabulary*: a settlement seeds itself (spontaneous), spawns a satellite (new spreading centre), thickens at its edge (edge growth), and stretches along a road (road-influenced). Our field kernels are the closed form of those four behaviours.
- **Exclusion layers are not optional.** Water, floodplain, steep slope and reserves must be masks applied *after* zoning, because a zone field will happily claim a cliff.
- Pure CA output is hard to control and expensive to make deterministic across a 32 000² grid; use CA only as a **short relaxation pass** on top of a field, not as the generator (§8.4).

### 1.5 Corridors dominate the fringe

Description after description of the peri-urban fringe says the same thing: a **mosaic of rural, urban and natural sub-systems**, not a line; land use "interspersed or alternatively following radial highways"; outer fringe holding idle land held in speculation; ribbon development along every corridor leaving town.[12] Rural settlement geography adds the third form: **linear** settlement where the corridor (road, river, canal, levee, valley floor) is the scarce good, with long narrow plots perpendicular to it and field boundaries forming "combs".[13]

So the fringe is not a colour — it is a *mix*, and the mix is anisotropic.

---

## 2. Why zone maps come out as rings, and the rule that prevents it

Concentric rings are not a tuning failure; they are the geometric consequence of a specific code shape:

```csharp
// THE RING GENERATOR — do not do this
float d = distance(tile, cityCentre);
if (d < 200) zone = Commercial;
else if (d < 500) zone = DenseResidential;
else if (d < 900) zone = Suburban;
else if (d < 1400) zone = Farmland;
else zone = Nature;
```

Every branch is a threshold on the *same* scalar. Level sets of one scalar are nested closed curves; no matter how much noise you add to `d`, the classes stay nested, ordered and mutually parallel — a contour map. Adding warp to `d` helps (the rings become wobbly), but they are still concentric wobbly rings, and at radius `r` the class distribution has low entropy in every direction. That is exactly the "looks like a bullseye" complaint.

The fix is structural:

> **Every zone class owns its own score field. A tile takes the class whose field wins.**
> `zone(x,y) = argmax_c S_c(x,y)`

Because the fields are built from different kernels, with different noise and different terrain terms, their level sets **cross** rather than nest. Boundaries become interlocking, districts become wedges, pockets and peninsulas, and a class can appear twice in the same city (two industrial quarters on opposite sides, which is what Harris–Ullman predicts).

```
S_c(x,y) =  w_site    · siteProximity_c(x,y)      // kernels of this class's own nuclei
          + w_terrain · terrainAffinity_c(x,y)    // slope, elevation, water distance, biome
          + w_corr    · corridorAccess_c(x,y)     // road class / river / rail proximity
          + w_neigh   · neighbourCompat_c(x,y)    // attraction/repulsion to already-fixed classes
          + w_grad    · intensityBand_c(I(x,y))   // mild pull from the shared urban-extent field
          − w_pen     · incompatibility_c(x,y)
          + w_noise   · noise(x, y, seed_c)       // PER-CLASS independent noise
```

The `intensityBand` term is what keeps the map from becoming confetti: it is the *only* term shared by all classes, and it is deliberately given a small weight so it biases the layout (dense things end up near the core) without dictating it. Weights `w_*` per settlement archetype, mirroring Groenewegen's per-archetype weighting.[1]

**Non-negotiable:** `seed_c` differs per class. If two class fields share a noise field, their boundaries will coincide, and a set of coincident boundaries is a ring system wearing a disguise.

---

## 3. Settlement siting (the macro layer)

### 3.1 Score every candidate tile

Azgaar's fantasy map generator has a clean, battle-tested formulation worth stealing almost verbatim: rank land cells by geographical suitability, place capitals on the best sites with a minimum spacing, connect capitals with roads, **re-rank** land on the resulting road system, then place towns.[8] Their per-site score is elevation (low is better), harbour quality (a coast with a single neighbouring sea polygon is a sheltered haven), river presence scaled by flux, confluence bonus, estuary bonus, and later a road-access term plus a random factor of roughly 0.5× the score so placement is not perfectly deterministic.[8]

Our score, per tile:

```
suitability =
    0.30 · flatnessScore            // 1 − slope/0.21, clamped ≥ 0; SLEUTH critical slope
  + 0.20 · freshWaterAccess         // distance to river/lake, plus spring & oasis points
  + 0.15 · crossingValue            // river ford / bridging point / confluence / estuary
  + 0.15 · harbourQuality           // sheltered bay, single open-sea neighbour
  + 0.10 · biomeHabitability        // from 01-terrain; temperate > steppe > desert > tundra
  + 0.10 · resourceAccess           // ore, fertile soil, fishing, timber — weighted by era
  + 0.05 · defensibility            // hilltop, spur, island, meander neck (early ranks only)
  + noise(seed, x, y) · 0.15        // jitter, so the map is not a lattice
```

The defensibility term must decay with rank: a village founded for a spring in 800 CE does not need a promontory, but the first city on the map plausibly does.

### 3.2 Place in rank order with rank-dependent spacing

Sort all tiles by score; walk the list top-down; accept a tile as a settlement if it is at least `minSpacing(rank)` from every already-accepted settlement **of equal or higher rank**, and if it is not inside the footprint of one. A quadtree or a coarse occupancy bitmap makes this trivial (Azgaar uses a quadtree for exactly this[8]).

Spacing follows central place theory: same-order centres are roughly equidistant, and higher-order centres are further apart than lower-order ones, producing a hexagonal (K = 3, 4 or 7) nesting of market areas.[16] Christaller's hierarchy also predicts a spacing **ratio of roughly 2.6 between consecutive orders**, and a count ratio of about 3:1 per order.[16][1] That gives a geometric ladder we can just implement:

| Rank | Population band | Radius (tiles ≈ m) | Min spacing to equal rank | Expected count, 16k world | Expected count, 32k world |
|---|---|---|---|---|---|
| Hamlet | 30–150 | 25–45 | 1 200 | 60–110 | 240–420 |
| Village | 150–800 | 70–130 | 2 200 | 18–30 | 70–120 |
| Town | 800–6 000 | 220–420 | 4 500 | 5–8 | 20–30 |
| City | 6 000–60 000 | 700–1 400 | 11 000 | 1–2 | 4–7 |
| Metropolis | 60 000+ | 1 800–3 000 | 24 000 | 0 | 0–1 |

Sanity check against the map: at 1 tile = 1 m, a 16 km world is a *small region* — one true city and a scatter of towns is already a dense landscape, and a metropolis would consume a quarter of the map. Do not scale settlement count linearly with area; scale with `area^0.75`-ish and cap the top rank, otherwise a 32 k world turns into a single continuous conurbation.

Also enforce a **hard separation belt**: `minSpacing ≥ 2.2 × (r_a + r_b)` between any two settlements, so their rural bands interleave (§9) but their built-up areas never touch. Cities that merge by accident are the second-most common "it looks wrong" failure after rings.

### 3.3 The settlement's own shape is not a disc

Store, per settlement, not just a radius but a **footprint descriptor**:

```csharp
record Settlement(
    int X, int Y, Rank Rank, float Radius,
    Vec2 Elongation,          // unit axis + aspect ratio (1.0 = round, 2.5 = ribbon/valley town)
    Vec2[] Nuclei,            // 1..5 satellite centres, offset from the main one
    float[] NucleusWeights,   // relative density of each nucleus
    Archetype Archetype       // Riverside, Coastal, Hilltop, Crossroads, Planned, Mining
);
```

Elongation comes from terrain for free: settlements in a valley, on a coastal strip or along a single road are elongated along it — that is what "buildable land is narrow (valley floor, levee)" means in the rural settlement literature.[13] A river town is 2–3× longer along the river than across it. This one field already kills half the roundness.

Nuclei come from the Harris–Ullman logic: a port nucleus at the harbour, a works nucleus at the ore body or the rail head, a market nucleus at the crossroads, a suburb nucleus on the far side of a ridge or river, each with its own weight. In the intensity field they are just extra kernels (§4).

Archetype is chosen from the siting context (which terms dominated the score) and drives the per-class weight vector from §2.

---

## 4. The urban extent field

One field `I(x, y) ∈ [0, 1]` per settlement, and a global field that is the sum of all of them:

```
I_s(x, y) = Σ_k  W_k · exp( −( d̃_k(x, y) / b_k )^σ )

d̃_k = anisotropic, warped distance from tile to nucleus k:
       p  = rotate(x − x_k, y − y_k, θ_k)        // align with valley / coast / main road
       p  = (p.x / aspect_k, p.y)                // stretch along the corridor
       p += warpAmplitude · (noiseX(x,y), noiseY(x,y))   // domain warp, see §6.2
       d̃  = |p|
```

Parameters, derived rather than guessed: with `σ = 1` the density falls exponentially (Clark)[9]; the urban edge sits where `I` drops below the settlement's threshold `t`, so with `A = 1`:

```
b ≈ Radius / ln(1/t)          t = 0.15  →  b ≈ 0.53 · Radius
```

Exponent `σ > 1` flattens the core (a plateau of near-uniform density) and sharpens the edge, which is closer to real cities than a pure exponential and is the "exponential-power" generalisation of Clark's law.[10] Use `σ = 1.0–1.3` for hamlets and villages (little internal structure to protect), `σ = 1.4–1.7` for towns and cities (a flat, dense core that ends decisively).

Global field: `I(x,y) = Σ_s I_s(x,y)`, additive, per §1.2.[10] Then clamp to 1 for banding purposes, but keep the *unclamped* sum as the `intensityBand` input — the fringe of a town near a city genuinely is denser than an isolated town's fringe, and the additive sum expresses that.

A note on whether the "land value" pattern from city builders is the same thing: it is a different field with the same shape. In SimCity, each block's value falls with distance from the population-weighted centre, rises near trees and water, and drops with pollution and crime, and a zone only develops when its local score plus a city-wide demand valve passes a random test.[15] That is a *second* field over the same raster, and it is worth having — but if land value is the only field, the city grows in rings around the highest-value point. Use it to break ties and to pick where densification starts, not to define the zone set.

Bands from `I` (used only as a mild prior in §2's `w_grad` term, and as the mask for "is this urban at all"):

| Band | `I` | Meaning |
|---|---|---|
| core | > 0.65 | CBD / market square / citadel |
| inner | 0.40–0.65 | dense built fabric |
| middle | 0.22–0.40 | ordinary residential, workshops |
| outer | 0.10–0.22 | suburb, ribbon, allotments |
| fringe | 0.04–0.10 | peri-urban mosaic |
| rural | < 0.04 | countryside matrix |

---

## 5. Why the field alone still looks wrong, and what to add

A smooth sum of Gaussians, thresholded, gives *soft blobs with smooth edges*. It fails in four specific ways, each with a specific fix:

| Symptom | Cause | Fix |
|---|---|---|
| Wobbly rings | single scalar, nested thresholds | per-class argmax (§2) |
| "Melted" or "watercolour" boundaries | smooth C¹ field | CA relaxation with stochastic acceptance (§8.4) |
| Round, isotropic cities | `aspect = 1`, no `θ` | elongation from valley/coast/road (§3.3) |
| Every boundary coincident | shared noise field | per-class noise seeds (§2) |
| Uniform texture inside a zone | one field per class, no sub-structure | second, higher-frequency noise inside each class (density/wealth variation) |

Two more mechanisms belong here because they are what makes real towns recognisable at a glance, and both are cheap on a raster:

**The old core is off-centre.** Historical towns grew around a ford, a castle or a cathedral, and the modern centre drifted — the railway station end, the harbour end. Model this as a *small, high-density kernel displaced 0.2–0.4 R from the geometric centroid*, and give the core class a strong `siteProximity` to it. Groenewegen's models make exactly this point: Western European cities have sharply delineated historic cores with three distinct characters (mercantile, feudal, absolutistic) that dominate the district layout.[1] A single displaced kernel is enough to make a town look grown rather than drawn.

**The wedge.** Hoyt's sector is not a ring; it is a wedge along the corridor. Implement it as an anisotropic kernel whose major axis is the trunk road out of town, with a *shorter* scale across the road — a lens shape, not a line. Three or four such lenses at different angles (the road to the capital, the river downstream, the rail line) immediately produce a city with a grain direction. That grain is the single strongest visual signal that the map was not generated by a distance function.

---

## 6. Six ways to break a boundary (in order of value)

### 6.1 Independent per-class fields
Covered in §2. Necessary, not sufficient.

### 6.2 Domain warping
Warp the coordinate before evaluating the field: `p' = p + A · (n₁(p), n₂(p))` with `n` low-frequency simplex/Perlin. This is the standard trick for making Voronoi and contour lines organic — it is what turns straight Voronoi edges into coastlines, at the cost of occasionally creating **enclaves**: a bit of region A stranded inside region B.[7] Enclaves are usually desirable for us (a park inside a district, a hamlet inside farmland) and should be *kept*, but a stranded industrial cell inside the merchant quarter is a bug — the compatibility relaxation in §8.4 removes it.

Amplitude guidance: `A ≈ 0.15–0.35 × b` (the kernel scale). Larger amplitudes detach regions from their nuclei; smaller ones leave visible smoothness.

### 6.3 Corridor terms (ribbon development)
A road or river is a **line kernel**, not a point kernel: `S ∝ exp(−|perpendicular distance| / w) · exp(−along / L)`, with `w ≈ 30–80` tiles and `L` the corridor length. Ribbon development is a real and universal pattern — "land use … following radial highways" in the fringe literature[12] and "linear" settlement in rural geography, with long narrow plots perpendicular to the corridor and property boundaries "forming combs".[13]

Two warnings. Ribbon everywhere looks like a spider; keep it to one or two corridors per settlement plus a low background probability. And never let ribbon classes override the core — weight the corridor term by `I` so it fades out inside the built-up area.

### 6.4 Exclusion and carving
Water bodies, floodplains, slopes above ~21 %, reserves, cliffs and existing woodland are masks applied after the argmax.[2] A river cutting a wedge out of a city is the cheapest realism available, and it is authentic: Burgess's model is criticised precisely for assuming "an isotropic plain … while physical features may restrict the growth of a town in certain direction".[11]

Implementation detail: apply masks by **re-running classification with the masked classes removed from the candidate set**, not by painting the mask colour over the zone map. Otherwise you get a hard seam and no transitional classes at the water's edge.

### 6.5 Multiple nuclei
Already in the settlement record (§3.3). This is the highest-leverage single change for large settlements, and it is the model the literature says is most realistic for big cities.[11]

### 6.6 Historical layering
Run the classification twice with different parameters and blend by a coarse "age" mask: an older, tighter, higher-density regime inside `I > 0.6`, a newer, looser, more regular regime outside. Two regimes give the "old town / new town" discontinuity that real cities have and that single-pass generators never produce.

---

## 7. Zone taxonomy and the colour budget

Flat colour means **the number of classes is a palette constraint, not just a gameplay one**. Every class needs a colour that is distinguishable from its neighbours *and* from its own family at a glance, because there is no texture to carry the difference. Budget: **12–14 land-use classes** plus water and bare terrain from stream 01. Do not spend two classes on a distinction the player cannot see (`low-density residential` vs `suburban` at 3 px/tile is one colour).

| Code | Zone | Reads as | Typical neighbour-zone | Min district size (tiles) | Placement driver |
|---|---|---|---|---|---|
| `COR` | Core / market / civic | dense, dark, saturated | `RES-H`, `CIV`, `PORT` | 1 500 | displaced historic kernel, road junction |
| `RES-H` | Dense residential | mid-dark warm | `COR`, `RES-M`, `IND-L` | 2 000 | ring-minus-wedges around core |
| `RES-M` | Medium residential | mid warm | `RES-H`, `RES-L`, `PARK` | 2 500 | band, lattice-like |
| `RES-L` | Low-density / sprawl | pale warm | `RES-M`, `ORCH`, `PAST` | 1 500 | outer band, corridor-driven, patchy |
| `CIV` | Civic / institutional | singular accent | `COR`, `PARK` | 400 | one per settlement, near core |
| `IND-L` | Light industry / workshops | grey-warm | `RES-M`, `IND-H`, `PORT` | 1 200 | corridor + `I ≈ 0.3–0.5` |
| `IND-H` | Heavy industry / works | dark grey | `IND-L`, `PORT`, `QUAR` | 1 500 | downwind, downstream, rail/ore |
| `PORT` | Docks / warehouse | blue-grey | water, `IND-H`, `IND-L` | 600 | water adjacency + harbour quality |
| `QUAR` | Extractive (quarry/mine) | raw, desaturated | `IND-H`, `SCRUB` | 400 | resource tile, hard terrain requirement |
| `PARK` | Park / green / garden | bright green inside town | any urban | 300 | inverse of `I`, near `RES-*` |
| `ARAB` | Arable / fields | flat yellow-green, **striped** | `PAST`, `ORCH`, farmstead | 2 000 | flat, fertile, low `I` |
| `ORCH` | Orchard / market garden | darker green-gold | `ARAB`, `RES-L` | 800 | peri-urban band, near town |
| `PAST` | Pasture / meadow | pale green | `ARAB`, `FOR`, `SCRUB` | 2 000 | slope, wet, far from town |
| `FOR` | Managed forest | deep green | `PAST`, `SCRUB` | 4 000 | biome |
| `SCRUB` | Scrub / heath / wetland | grey-green | `FOR`, `PAST`, `WATER` | 3 000 | dryness, salinity, flood, altitude |
| — | Nature matrix | biome base colour (01) | everything | — | default: unclaimed |

Two structural notes:

- **`ARAB` is the one zone that wants internal structure**, because real arable land is a patchwork of strips and hedgerows. Give it a second, high-frequency quantised noise (e.g. cell noise at ~40-tile scale, quantised to 3 shades of the same hue) — that reads as fields without introducing new colours. This is the one place where a *texture-free* pattern is worth the effort, because a single flat yellow-green area the size of a village otherwise reads as desert.
- **`PARK` is the inverse-density class** and is what makes a city look inhabited: a handful of green patches inside `I > 0.3`, placed where the argmax of the urban classes leaves a loser, plus explicit siting at rivers, old walls and market squares.

Minimum district size is enforced by merging (§8.4), and the numbers above are tuned for legibility: at a typical viewing scale of 4–8 px/tile, a 2 000-tile district is roughly 90–180 px across — big enough to read as a shape rather than a smudge.

---

## 8. District synthesis on the grid

### 8.1 The unit of zoning is the block, not the tile

The road grid is straight, cardinal and 2 tiles wide. Real blocks are 55–200 m on a side, with 80–130 m on the short side as a working rule of thumb for gridded centres.[14] At 1 tile/m that means **blocks of 80–120 tiles** — one block is ~10 000 tiles, i.e. a zone decision made at tile resolution inside a block is invisible and wasted.

Therefore:

> Zone classification runs at **tile resolution** (fields are continuous), but the zone map that ships is **quantised to the block lattice**: each block takes the class that wins at its centroid (plus a small jitter, so two adjacent blocks sampled near an edge do not both round the same way).

This is the answer to "no arbitrary curved polygons at tile resolution". A district boundary in a real city *is* a staircase of blocks along streets — that is precisely how a wedge cut by a rectilinear street grid looks from above. Quantising to blocks turns every diagonal field contour into an authentic, plausible staircase instead of 1-tile pixel jaggies, and it makes the result trivially expressible as a block-indexed array.

If the road lattice does not exist yet (chicken-and-egg: roads need to know where the city is), use a provisional 96-tile lattice for the first pass and re-quantise after stream 03 emits real blocks. The field is unchanged either way — only the sampling lattice moves.

### 8.2 Per-class seed sets (the Groenewegen pattern, generalised)

For each settlement, for each class `c` with target area `A_c`:

1. Compute the number of nuclei `n_c ≈ A_c / 2 000` (clamped 1..8).
2. Place `n_c` seeds inside the region where `intensityBand_c` is plausible, by **Poisson-disk sampling with radius `r_c = sqrt(A_c / (π·n_c))`**, or simply by taking the top `n_c` candidates of the per-class score field with a minimum separation. Poisson-disk / blue-noise is the standard way to get "random but evenly spread" points, and it is what mapgen4 and comparable generators use for exactly this reason — no clumps, no bald patches.[6]
3. Each seed evaluates the full suitability function `S` from §2 against the *already-placed* districts (Groenewegen's `S_d`, with attraction coefficients in [−100, 100][1]).

The candidate-to-district ratio of ~2:1 from the original paper[1] is a good default; going higher does not improve results.

### 8.3 Shape assignment: warped metric, not polygons

Do **not** build a Voronoi polygon set and rasterise it — that reintroduces arbitrary-angle edges, and polygon clipping at 32 000² is a needless failure mode. Instead, per tile (or per block centroid), find the nearest seed **under the warped, anisotropic metric**:

```
for each tile t:
    best = ∞; zone = Nature
    for each seed s of this settlement:
        d = warp(t) − s.pos                    // domain warp, §6.2
        d = rotate(d, s.angle) / s.aspect      // per-seed anisotropy
        d = |d| / s.radius                     // normalise so big districts win proportionally
        score = s.classWeight − d + terrainBonus(s.cls, t)
        if score > best: best = score; zone = s.cls
```

Normalising by `s.radius` is what lets a 3 000-tile industrial quarter and a 400-tile civic centre coexist: without it the big districts always win the contested ground.

Evaluating seeds per tile sounds expensive and is; that is fine, we are explicitly not optimising. A simple uniform-grid bucket over seeds (bucket = 64 tiles, search 3×3 buckets) reduces it to a handful of comparisons anyway.

### 8.4 Relaxation: Potts-style compatibility passes

Now the zone map exists but is noisy and sometimes incoherent (a lone `IND-H` block inside `RES-H`). Fix it with a small number of **iterated conditional modes** passes over the block lattice — the standard pairwise-Markov-random-field relaxation, which is just a loop:

```
repeat 3 times:
  for each block b in random order:
      for each candidate class c in {current, each neighbour's class}:
          E(c) = −Σ_neighbours  compat[c][neighbour.class] · area(neighbour)
                 + λ · (1 − S_c(centroid(b)))
      keep the c with the lowest E, with a 10–20 % random acceptance of worse moves
```

`compat` is a small signed matrix (e.g. `IND-H`↔`RES-H` = −3, `RES-M`↔`PARK` = +1, `ARAB`↔`FOR` = +1, `PORT`↔`IND-H` = +2). This single table encodes Harris–Ullman's "compatibility and incompatibility of land uses"[11] and is the most direct expression of the multiple-nuclei insight in code.

The stochastic acceptance is what produces the ragged, plausible edge instead of the smooth field contour: it is the same role that SLEUTH's `spread`/`diffusion` randomness plays in the CA,[2] but confined to a polish pass so it stays controllable.

Then **merge undersized districts**: any connected component below the class minimum (§7) is absorbed into the adjacent class with the highest `compat`. Repeat until stable — this converges in 1–2 passes because merges only ever grow regions.

### 8.5 Preserve the grain
Quantising to blocks gives rectangular districts; run the relaxation **before** quantisation (on a 24-tile sub-lattice) and quantisation **after**, so the boundaries end up ragged at block scale rather than grid-perfect. A city whose every district is a clean rectangle looks like a spreadsheet; one whose districts are rectangles-with-bites-out looks surveyed, which is right.

---

## 9. The rural band and the peri-urban mosaic

The fringe is the hardest part to make read, and the literature is unambiguous that it is **a mosaic, not a belt**: "a complex mosaic of rural, urban and natural sub-systems", a "diffuse territory", an area of "mixed urban and rural land use".[12]

Concretely, in the band `0.04 < I < 0.22` (roughly `0.6–1.4 × Radius`):

- **No class dominates.** Target shares roughly `ARAB 30 % / PAST 25 % / RES-L 12 % / ORCH 8 % / FOR 12 % / SCRUB 8 % / other 5 %`, drifting with terrain (a valley floor is more arable, a hillside more pasture and forest).
- **Granularity is small.** Mosaic cells of 60–250 tiles, not 2 000 — but each still above the minimum-legible area, so the effect is "patchwork", not "noise".
- **It follows the corridors.** Ribbon cells of `RES-L` and `ORCH` along every road leaving town, with the density of ribbon cells decaying as `exp(−d/roadReach)`.[12][13]
- **It contains isolated outliers**: single farmsteads, a mill, a wayside inn, a gravel pit. These are 1–3 block items, and their presence is what distinguishes a fringe from a hard edge.
- **It is where the two settlements' bands interleave.** Because `I` is additive (§4), a hamlet sitting in a city's fringe contributes just enough intensity to tip a few mosaic cells from `ARAB` to `RES-L` — which is exactly the "rural sprawl" pattern the literature describes.[12]

Dispersed vs nucleated is a parameter, not a fixed choice: where water is scarce and comes from point sources, settlement nucleates; where water and buildable land are abundant, farmsteads disperse across the fields.[13] Give each region a `nucleation` scalar derived from water availability and terrain openness, and let it drive both farmstead density and village radius.

---

## 10. Nature as the matrix, buffers as classes

Nature is the **default class**, never a fill: a tile is nature because no other field claimed it. This matters because it makes the countryside continuous and the settlements *carved out of* it, instead of islands painted onto a green background.

Three rules:

1. **Never let two saturated classes touch directly** across a rural boundary. Insert 3–10 tiles of an intermediate (`FOR` edge → `SCRUB` → `PAST`, or `ORCH` between `RES-L` and `ARAB`). At flat-colour rendering a hard cut between a dark forest green and a bright field yellow is the single most "computer-generated" artefact available; a one-class buffer costs almost nothing and removes it.
2. **Buffer belts between settlements** (§3.2). Between two towns, the land should be a genuine rural mosaic, not two fringes meeting at a line.
3. **Respect the water.** Riparian strips (reeds/willow = `SCRUB` or a `PARK`-family colour) along every river, and a beach/strand class on coasts. Stream 01 owns water; zoning owns the 1–4 tiles either side of it, and that strip is what makes rivers read as features rather than as painted lines.

---

## 11. Grid expressibility — the legal shape vocabulary

Since only C# implementability binds, here is the exhaustive list of shape primitives that are legal, with what each one buys:

| Primitive | How it appears on the raster | Use for |
|---|---|---|
| Threshold of a warped scalar field | closed region with ragged boundary | urban extent, forest/scrub |
| Argmax over independent fields | interlocking regions with crossing boundaries | district layout (the main tool) |
| Warped-Voronoi cell (nearest seed, warped metric) | convex-ish cell with wobbly edge | single district footprint |
| Anisotropic lens kernel | elongated oval along an axis | corridor districts, valley towns |
| Axis-aligned block union | rectilinear staircase | the *ship* form of every district boundary |
| CA growth from seeds | dendritic, tendrilled edge | fringe, sprawl, squatter areas |
| Signed-distance band around a line | constant-width ribbon | roads, rivers, railways, canals |
| Quantised cellular noise | patchwork of squares | arable fields, allotments |

Illegal (and unnecessary): hand-authored polygons with arbitrary edges, splines, circles drawn as circles, anything needing a rasteriser with anti-aliasing. The block lattice does the anti-aliasing for free.

---

## 12. Pipeline order (what runs when)

```
01 terrain ──► slope, water, biome, resources, fertility
    │
    ├─► (A) settlement scoring over the whole map  → sorted candidate list
    │        greedy accept with rank-dependent min spacing  → Settlement[]
    │
    ├─► (B) trunk road planning  [stream 03]  ← needs Settlement[]
    │        (cardinal, 2-wide, connects ranks in order)
    │
    ├─► (C) road-access field, corridor kernels, block lattice  [stream 03]
    │
    ├─► (D) urban extent fields I(x,y) per settlement, summed  (§4)
    │
    ├─► (E) per-class score fields → argmax at 24-tile sub-lattice  (§2, §8)
    │
    ├─► (F) relaxation passes + min-area merge  (§8.4)
    │
    ├─► (G) quantise to block lattice; assign leftover blocks; buffers (§10)
    │
    └─► (H) ZoneMap: ushort[side × side]  +  per-settlement population capacity
```

C# shape — deliberately plain, no geometry library required:

```csharp
public enum Zone : byte
{
    Nature = 0, Scrub, Pasture, Arable, Orchard, Forest,
    Hamlet, ResidentialLow, ResidentialMid, ResidentialHigh,
    Core, Civic, Park, IndustryLight, IndustryHeavy, Port, Quarry
}

public readonly record struct Settlement(
    int X, int Y, Rank Rank, float Radius,
    float Aspect, float Angle,
    Nucleus[] Nuclei, Archetype Archetype);

public sealed class ZoneMap
{
    public readonly int Side;
    private readonly Zone[] _zones;          // row-major, Side * Side

    public Zone At(int x, int y) => _zones[y * Side + x];

    // Deterministic per-cell jitter: no Random instance, no ordering dependency.
    private static float Jitter(int seed, int x, int y, int channel)
    {
        uint h = (uint)seed;
        h = (h ^ (uint)x) * 0x9E3779B1u;
        h = (h ^ (uint)y) * 0x85EBCA77u;
        h = (h ^ (uint)channel) * 0xC2B2AE3Du;
        h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12;
        return (h & 0xFFFFFF) / (float)0x1000000;
    }
}
```

Three properties this shape guarantees, all of which matter more than they look:

- **Per-cell hashing, not a shared `Random`.** A global RNG makes the result depend on iteration order, which makes it depend on chunking, which produces seams when the world is generated in pieces. Every classification decision must be a pure function of `(worldSeed, x, y, channel)`.
- **Fields are global functions of world position**, never of chunk-local coordinates. Any noise sampled at `(x % chunkSize, y % chunkSize)` will tile visibly at chunk boundaries.
- **`ZoneMap` is `ushort`-indexed per tile** (~2 GB at 32 000² — which we are told not to care about; if that changes, a 2-bit-per-tile zone LUT plus a per-block district index recovers an order of magnitude).

---

## 13. Scale parameters

Two things change with world size and nothing else does:

| | 16 000 side | 32 000 side |
|---|---|---|
| Dominant noise wavelength for the rural mosaic | 400–900 tiles | 800–1 800 tiles |
| Settlement spacing multiplier | 1.0 × | 1.0 × (counts scale with area^0.75) |
| Max rank present | City | Metropolis (at most one) |
| Fringe band width | 0.6–1.4 × Radius (R-dependent) | same |
| Expected "empty" nature fraction of the map | 55–70 % | 65–80 % |

The last row is the sanity check that matters most: if a generated map has less than ~50 % unclaimed nature at 16 k, the settlements are too many, too large, or their fringes are too generous, and the map will read as one continuous stain rather than as places in a landscape.

---

## 14. Validation: the ring test

"It looks like rings" is measurable. For each settlement:

1. **Radial entropy.** For 24 radii `r` spanning the footprint, sample 128 evenly spaced angles, tally the class distribution, compute normalised Shannon entropy `H(r)/log|C|`. A concentric map gives low entropy at every `r` (each ring is one class all the way round). Target: mean > 0.45, and **no more than 8 of 24 radii below 0.30**.
2. **Anisotropy.** For each class, compute the covariance of its tiles' positions. A ring-shaped class has near-equal eigenvalues and a radius-centred centroid; a wedge has a strong major axis. Target: at least 40 % of the area of `RES-*`, `IND-*` and `PORT` in districts with axis ratio > 1.6.
3. **Multiple occupancy.** Each class must appear in ≥ 2 disjoint districts in a City-rank settlement (Harris–Ullman). `IND-H` appearing exactly once, opposite the `COR`, in every city, is a ring system in disguise.
4. **Boundary fractal dimension** of the urban mask, by box counting at 4, 8, 16, 32 tiles. A smooth field gives ≈ 1.0; a plausible city edge gives 1.2–1.5. Below 1.15 means "watercolour blob"; above 1.6 means "confetti".
5. **Coincident boundaries.** Compute the pairwise Jaccard overlap of the boundary pixel sets of every class pair. Three or more classes sharing the same boundary pipeline (overlap > 0.6) means a shared noise field — a bug per §2.

Run these as a generator test, not as a manual review. They are the difference between "we think it looks better" and a gate.

---

## 15. Pitfalls, in the order they bite

1. **Single-scalar zoning.** The original mistake, and the one that survives refactors. If `Zone Classify(...)` contains one distance variable and four thresholds, it is a bullseye.
2. **Shared noise.** Two classes with the same noise field have coincident boundaries; the map looks like a contour map with labels.
3. **Settlements that touch.** Without a hard separation belt, additive intensity merges towns into a mega-blob and the map loses all sense of place.
4. **Zoning before water/slope masking.** A zone field will claim a lake happily; masks must be applied by removing candidates, not by painting over.
5. **Chunk-local coordinates in any field.** Guarantees seams; also guarantees the bug reappears when the chunk size is tuned.
6. **Too many classes.** 20 classes at flat colour is 20 colours the player must memorise; 12–14 is the practical ceiling with one water and one terrain base.
7. **Dithering as a transition.** Checkerboard mixing of two zone colours at the boundary sounds like anti-aliasing and reads as *noise* at flat colour — use a third intermediate class instead (§10).
8. **Perfect symmetry.** Any procedure with a mirror axis (distance fields with a single centre, rotated by 0°/90° only) inherits it. Add per-settlement random rotation and jitter to the lattice.
9. **Ribbon everywhere.** Corridor kernels are seductive; applied to every road the map becomes a spider. Cap ribbon area at ~20 % of built-up area.
10. **Ignoring the block lattice.** Tile-level district boundaries with diagonal edges produce 1-tile staircases that look like rendering errors; block quantisation (§8.1) is the fix and it is also the cheapest realism in the whole document.

---

## 16. Handoffs

- **To `03-roads-rectilinear`**: zoning needs (a) the block lattice (origin, pitch 80–120 tiles, which streets are through-streets) *before* it can ship district boundaries, and (b) a road-class field for the corridor terms. In exchange, zoning exposes `I(x,y)` so the road planner can size street density to intensity — the "road networks are dense in highly populated areas and sparse in less populated areas" pattern,[5] and the highway/street split that CityEngine uses, where highways connect the population peaks globally and streets fill the space between them according to local density.[4]
- **To `06-colored-tile-style`**: zoning commits to ~14 land-use classes plus water and terrain base. The palette must supply, per class, one base colour and two derivable shades (for the arable-strip and wealth-variation passes), with `RES-L`→`RES-H` and `PAST`→`FOR` forming ordered ramps so density gradients are readable without labels.
- **To `01-terrain-and-climate`**: siting needs `slope`, `waterDistance`, `flowAccumulation` at confluences/estuaries, `harbourQuality`, `fertility` and per-tile resource flags. Those six numbers are all of §3.1.

---

## Sources

[1] https://diglib.eg.org/server/api/core/bitstreams/45e69300-3ce3-468a-9964-0ad45131da8e/content — Groenewegen et al. 2009 - Procedural City Layout Generation Based on Urban Land Use Models
[2] https://people.geog.ucsb.edu/~kclarke/Papers/Silva_Clarke_2005.pdf — Silva and Clarke 2005 - Complexity, emergence and cellular urban models
[3] https://people.geog.ucsb.edu/~kclarke/ucime/banff2000/533-jc-paper.htm — Candau, Rasmussen and Clarke 2000 - A coupled cellular automaton model
[4] https://dl.acm.org/doi/pdf/10.1145/383259.383292 — Parish and Muller 2001 - Procedural Modeling of Cities
[5] https://www.citygen.net/files/Procedural_City_Generation_Survey.pdf — Survey of Procedural Techniques for City Generation
[6] https://www.redblobgames.com/x/1830-jittered-grid — Red Blob Games - 2D Point Sets (Poisson disk, blue noise)
[7] https://frozenfractal.com/blog/2023/11/2/around-the-world-1-continents — Frozen Fractal - Around The World Part 1: Continents (domain warping of Voronoi)
[8] https://azgaar.wordpress.com/2017/11/21/settlements — Azgaar - Settlements, Regions, Routes and Labels
[9] https://matthewturner.org/ec1410/readings/Clarke_RSA_1951.pdf — Clark 1951 - Urban Population Densities
[10] https://arxiv.org/html/1511.08236 — Polycentric urban density models (arXiv 1511.08236)
[11] https://cyberleninka.ru/article/n/classical-theories-of-urbanization-process-development-based-on-the-ideas-of-e-burgess-h-hoyt-c-harris-and-e-ullman — Burgess concentric zone, Hoyt sector, Harris-Ullman multiple nuclei
[12] https://journals.itb.ac.id/index.php/jpwk/article/download/1273/807 — Global Review on Peri-Urban Development and Planning
[13] https://cursa.app/en/page/rural-settlement-patterns-and-land-use-organization — Rural Settlement Patterns and Land Use Organization
[14] https://www.arch2o.com/city-block-size — Arch2o - How Big Is a City Block?
[15] https://simgrammar.com/game/simcity-1989 — simgrammar - SimCity (1989) mechanics: land value, RCI, zoning
[16] https://en.wikipedia.org/wiki/Central_place_theory — Central place theory (Christaller)
