# Terrain, water and climate — procedural generation for a 1 m/tile world

> **PO RULING 2026-11-30 OVERRIDES THE OCEAN PARTS OF THIS STUDY: maps have no coasts.**
> The world is an **inland region**. Read the sea-level quantile, land-fraction target (0.45) and
> distance-to-coast relief gating in this document as **withdrawn**: land is 100 % by construction, relief is
> re-anchored on the map edge (1–2 high edges giving a valley/hills orientation), and all water comes from
> hydrology — rivers, lakes, wetlands, including deliberate endorheic basins. Moisture now comes from a
> declared base humidity carried by wind plus orographic lift and local evapotranspiration, not from marine
> air. Everything else here — domain-warped noise, Priority-Flood depression filling, D8 accumulation, river
> width scaling, rank-normalised Whittaker classification, the palette/L\* rules — stands unchanged and is
> the reason this document is still the foundation for the terrain pass. **Added requirement:** river and lake
> banks are **smoothed over 2–3 tiles** (curve smoothing before rasterising, then a raster cleanup), while
> keeping the river one connected component, never below 3 tiles wide, with no orphan water and small ponds
> exempt.

**Author:** @roberto (Solution Researcher) · **Date:** 2026-11-30
**Scope:** GROUND, WATER, PARKS only. Buildings and roads are separate streams and are treated here only as
"things that will later be stamped onto this surface".
**Binding constraints:** server-side C#/.NET 10; one tile = 1 m; world side 16 000–32 000 tiles; **flat coloured
tiles are the final art**, not placeholder. Nothing here is constrained by the current implementation, by
performance, or by existing code — the only non-negotiable is that the output must be expressible as C#.

**Status:** research + recommendation. No game code was read or modified.

---

## Verdict, in one paragraph

Generate the world **twice at two resolutions**: a coarse *world model* at 16 m/cell (a 2000×2000 grid for the
32 000 world — four million cells) that carries continents, drainage and climate, then a per-tile *refinement*
pass that is a pure function of `(worldSeed, x, y)` plus the coarse fields. This is the only structure that
survives a billion tiles without either a global float array per channel or a seam-ridden chunk pipeline, and it
is also the structure that makes the map *read*: continents and river networks are large-scale facts that must be
solved globally, while colour mottling is a per-tile fact that must not be. On top of that: elevation from
**domain-warped fBm for continentalness plus ridged noise for mountains, with relief amplitude gated by distance
to sea**; sea level chosen as a **quantile of the elevation histogram** so land fraction is a tunable constant
rather than an emergent accident; water from **priority-flood depression filling + D8 flow accumulation**, which
gives lakes, rivers and watersheds from one pass and guarantees every cell drains; climate from **elevation lapse
rate + a seeded regional gradient + wind-advected orographic precipitation**, because at 32 km across *latitude is
irrelevant* and anyone who ports a planet-scale climate model will produce a map with no climate at all; and
finally a **value-laddered CIELAB palette** with a hard budget of ~6 fills per screen, because flat colour has no
texture to fall back on and the failure mode is not "ugly", it is "unreadable".

**One-line conclusion:** *solve continents and drainage globally at 16 m, colour them locally at 1 m, and let the
palette — not the noise — carry the meaning.*

---

## 1. The scale is the design constraint nobody states

The world is not a planet. It is a county.

| Side (tiles) | Side (km) | Area | Tiles | 1 byte/tile |
|---:|---:|---:|---:|---:|
| 16 000 | 16 km | 256 km² | 2.56×10⁸ | 256 MB |
| 24 000 | 24 km | 576 km² | 5.76×10⁸ | 576 MB |
| 32 000 | 32 km | 1 024 km² | 1.02×10⁹ | 1.02 GB |

Three consequences follow, and each one kills a standard technique:

1. **Latitude-driven climate is dead.** 32 km at mid-latitude spans 0.29° of latitude. At a mid-latitude annual
   gradient of ~0.6 °C per 100 km, the entire north–south temperature range of the world is **0.19 °C** — below
   the noise floor of any climate model. A Köppen or Whittaker system fed by latitude will output one biome.
   Climate here must come from **elevation, distance to sea, and wind**, not from the globe.
2. **Elevation lapse rate is the dominant climate term.** At 6.5 °C/km, 1 500 m of relief is **9.75 °C** — fifty
   times the latitude effect. Mountains are the climate machine, which is convenient: it means the climate map is
   legible exactly where the terrain is legible.
3. **1 m/tile is finer than any landform you would draw.** A 32 km world at 1 m is 32 000 samples across a single
   county. Real drainage density is one first-order stream per 1–3 km²; a hill is 300–800 m. So the noise
   wavelengths that matter are **hundreds to thousands of tiles**, and the per-tile layer is *texture*, not
   landform. Getting this backwards is what produces the classic "salt and pepper" procedural map: high-frequency
   noise applied at a scale where the eye expects coherent regions.

### Feature-scale budget

Wavelengths below are the *base octave* of the field that carries the feature; typical lacunarity 2.0, gain 0.5,
3–5 octaves.

| Feature | Wavelength | ~tiles | Field |
|---|---:|---:|---|
| Landmass / continentalness | 10–14 km | 10 000–14 000 | fBm, warped |
| Mountain belt | 5–8 km | 5 000–8 000 | ridged fBm mask |
| Hill country | 800 m–2 km | 800–2 000 | fBm |
| Valley / spur | 200–600 m | 200–600 | fBm (amplitude-damped) |
| Biome patch | 1.5–4 km | 1 500–4 000 | climate fields |
| Lake | 150 m–3 km | 150–3 000 | depressions |
| River spacing (major) | 2–5 km | 2 000–5 000 | drainage network |
| Colour mottling | 6–40 m | 6–40 | fBm, ±3 L* only |

Anything with a wavelength under ~200 tiles must be **decoration on a region**, never a region boundary. This is
the single most common way a flat-colour map reads as noise.

---

## 2. The pipeline

```
  worldSeed
     │
     ├─ S0  primitives      hash / PCG / noise, channel-salted, coordinate-rotated
     │
     ├─ S1  continentalness fBm(warped) ──▶ land mask  (sea level = quantile)
     │        └─▶ distance-to-sea  d(x,y)  [BFS, tiles]
     │
     ├─ S2  elevation       relief amplitude R(d) × (hills + ridges) ──▶ height (m)
     │
     ├─ S3  hydrology       priority-flood ──▶ filled DEM ──▶ lakes
     │                      D8 flow dir ──▶ flow accumulation ──▶ rivers + watersheds
     │
     ├─ S4  climate         T = f(elev, regional gradient, maritime)
     │                      P = f(wind-advected moisture, orographic lift)
     │
     ├─ S5  biome           rank-normalised (T,P) + elevation/riparian/wetland overrides
     │
     ├─ S6  material        substrate: soil / sand / rock / mud / snow; beach & cliff rules
     │
     ├─ S7  water bodies    Ocean | Lake | River | Marsh | Pond  + depth bands
     │
     ├─ S8  cleanup         majority filter, min-region area, connectivity, drainage-tree assert
     │
     └─ S9  palette         CIELAB value ladder ──▶ sRGB byte triple per tile
```

S1–S7 run **once, at 16 m/cell**, on the coarse world model (§3). S7–S9 run **per tile** on demand, reading the
coarse fields and adding per-tile noise. Only S8 has a whole-world obligation, and it operates on the coarse grid.

### Why two resolutions and not one

A single global pass at 1 m needs 1.02×10⁹ floats per channel — 4 GB each in `float`, 1 GB in `byte` — and every
chunk then depends on a global solve, which makes chunk-streamed generation impossible without shipping the whole
world to the client. A pure per-tile function, on the other hand, cannot produce a river network: drainage is
inherently non-local (a channel's width depends on every cell upstream of it). The split is therefore not a
performance compromise, it is the only correct factoring:

- **Globally solvable, low frequency** → coarse grid, 16 m/cell, 4M cells at 32 000 world. Cheap enough to solve
  exactly (priority-flood at 16 m over 4M cells is a sub-second operation), and coarse enough that rivers become
  *polylines* rather than raster.
- **Locally computable, high frequency** → per tile, from `hash(seed, x, y, channel)` and the bilinearly sampled
  coarse fields. Chunk-independent, order-independent, replayable.

The refinement must **not** re-derive landform: it samples `continentalness`, `height`, `temperature`,
`precipitation`, `flowAccumulation` and `distanceToCoast` from the coarse grid and adds only mottling and edge
jitter within tolerance. Anything sharper than the coarse cell belongs in the coarse pass at the next LOD down.

---

## 3. Land and sea

### 3.1 Continentalness

`c(x,y) = fBm_4oct( warp(p) )`, base wavelength 12 000 tiles, where the warp is a second fBm displacing the sample
point by ±600 tiles. Domain warping (Quilez) is not decoration here — unwarped fBm produces blob edges that read
as "noise", while a warp of ~5% of the base wavelength produces coastlines and mountain fronts that read as
*erosion*, which is what the eye is looking for.

Warp both axes with independent, offset noise channels:

```
q  = (fbm(p + (0,0)), fbm(p + (5.2,1.3)))
c  = fbm(p + 4.0*q)
```

### 3.2 Sea level is a quantile, not a constant

Do **not** fix sea level at 0.5 of the noise range and hope for a good land fraction. Compute the elevation
histogram over the whole coarse grid, then choose `seaLevel = quantile(E, 1 − L)` for a target land fraction `L`
(0.38–0.55, shipped default 0.45). This makes land fraction a *parameter* with a guaranteed result, which in turn
makes golden-seed tests stable across noise-parameter changes: retuning the terrain changes the shape but not the
land budget. It also makes "this seed produced a 90% ocean world" impossible as a support ticket.

If the design wants a bounded world (water at the map edge), do not use a radial falloff mask — it produces the
recognisable "island in a circle" silhouette. Instead push continentalness down with a **border band** whose width
is itself wavering (`c -= smoothstep(borderWidth, 0, distToEdge)` with `borderWidth` modulated by low-frequency
noise), so the coast approaches the edge irregularly.

### 3.3 Distance to sea drives relief

`d(x,y)` = BFS distance in tiles from the coast, flooded over land. Real continents are low at the shore and high
inland; a map where mountains touch the sea reads as fantasy, and — more importantly — wrecks the climate model,
because orographic rain then falls on the coast and the interior is a desert.

```
R(d) = R_min + (R_max − R_min) · smoothstep(0, 4 000, d)      // R_min ≈ 40 m, R_max ≈ 1 800 m
```

This one term does more for credibility than any amount of erosion simulation: it produces coastal plains,
foothills, then highlands, in the right order, every time.

---

## 4. Elevation

```
E = R(d) · [ 0.35 · hills + 0.65 · mountains ]

hills     = fBm_5oct(p, λ=1 200)                      // rolling, mean 0, ±1
mountains = (ridged_fBm_3oct(p, λ=6 000))^1.6 · belt  // sharp crests, flat-floored valleys
belt      = smoothstep(0.55, 0.75, fBm_2oct(p, λ=9 000))   // where mountains are allowed at all
```

Four shaping decisions matter:

- **Ridged noise (`1 − |noise|`) for mountains, fBm for hills.** Plain fBm has rounded, worn crests; ridged has
  the sharp ridge lines and V-valleys that read as a mountain range. Mixing the two by relief band is what makes
  lowland and highland look like they were made by different processes, because they were.
- **Exponent redistribution on the low end** (`hills = (hills·0.5+0.5)^1.8·2−1`): this flattens valley floors and
  keeps plains genuinely flat. Flat ground is what makes the 1 m scale legible — a plain that undulates at 2 m
  amplitude looks like static when each tile is a colour block.
- **Terraces are optional and should be off by default.** At flat colour, terracing (`round(h/step)·step`)
  produces contour-band staircases, which *look* like the elevation shading you want — but they also quantise the
  slope field, and slope is what decides cliffs, beaches and buildability. If terracing is wanted for looks, do it
  in the palette step (S9), not in the elevation data.
- **Erosion is a polish pass at coarse LOD, not a generator.** Hydraulic erosion (particle-based, à la SebLague,
  or stream-power, à la Cordonnier) improves realism by carving dendritic gullies and depositing fans, but its
  characteristic scale is metres, and at 16 m/cell its output is sub-cell. The honest version for this game is the
  *analytic* one: the priority-flood + flow-accumulation pass in §5 already produces dendritic valley networks,
  and carving the channel into the DEM is materially the same result at a fraction of the complexity. Reserve true
  erosion for a future "geology polish" if the map ever gets a zoom level below 1 m.

---

## 5. Hydrology — one pass gives lakes, rivers and watersheds

This is the highest-value section in the document. The whole water layer falls out of two standard algorithms, and
they are both ~20 lines of pseudocode.

### 5.1 Priority-flood gives you lakes for free

Barnes/Lehman/Mulla's **Priority-Flood**: push all boundary cells (and all cells already at or below sea level)
into a min-heap keyed by elevation, then repeatedly pop the lowest cell, set each unvisited neighbour's filled
elevation to `max(neighbourElevation, poppedFilledElevation)`, and push it. The result `E_f` is a DEM with **no
depressions**: every cell has a monotonically non-increasing path to the map edge. O(n log n) for floats.

Two products come out of the same pass:

- **Lakes** are exactly the cells where `E_f > E`. The lake surface is `E_f`; the depth is `E_f − E`. No separate
  lake placement, no disc-shaped lakes stamped on the terrain, and lake outlines follow the terrain contour that
  actually contains them — which is the only way a lake shoreline reads as real at 1 m.
- **A guaranteed-draining DEM**, which is the precondition for flow routing. Without it, D8 routing fills pits with
  flat spots and produces rivers that stop in the middle of a field.

If `E_f − E` is large, the basin is deep (a real lake); if it is 1–2 cells thick, it is a wet hollow and should be
a marsh, not water. That single threshold gives you the marsh/wetland class for free, which is otherwise one of the
most tedious biomes to place by hand.

### 5.2 D8 flow accumulation gives you rivers

Route each cell to its steepest downhill neighbour on `E_f` (8-connected, with a tiny epsilon to break ties
deterministically in a fixed neighbour order), then accumulate: `acc(cell) = 1 + Σ acc(upstream)`. `acc` is
drainage area in m² (one cell = 1 m²). Everything else is a threshold:

| Quantity | Rule | Shipped default |
|---|---|---|
| Perennial stream | `acc > A_min` | 300 000 m² (0.3 km²) |
| River width | `w = clamp(1.5 · A_km²^0.4, 3, 200)` tiles | — |
| River centreline | the D8 path from source to outlet | — |
| Watershed id | flood-label from each outlet | used by settlements stream |
| Lake outlet | the single lowest neighbour of a lake's rim | must be exactly one, or endorheic |

`A_min = 0.3 km²` in a 1 024 km² world yields roughly 300–900 headwater channels, which is a drainage density of
one stream per 1–3 km² — the real-world figure — and it produces a network that *looks* like a river network
because it is one.

The width exponent matters: `A^0.4` gives 3 tiles at 1 km², 13 at 100 km², 24 at 1 000 km². Real bankfull widths
span 2 m (brook) to 500 m (great river); this curve lands inside that band across the whole range, which means the
map's biggest river is ~25 tiles wide in a 32 000 world — visibly a river at every zoom level.

**No 1-tile rivers.** A single-tile line at 1 m/tile is a 1 m ditch: it reads as a scratch, not a waterway, and it
is unroutable for gameplay. Clamp the minimum to 3 tiles and let narrow streams simply not exist below the
threshold — headwater gullies are terrain, not water.

**Carving.** Do not merely paint water on flat ground. Lower the channel bed by `depth = 0.5 + 0.15·w` metres and
flatten a valley floor of width `4w` around it, blending back to terrain over another `2w`. This produces the
alluvial valley that the flat-colour palette can then show as a distinct, lighter floodplain strip — which is the
main visual cue that a river is a *feature of the land* rather than a blue line drawn on top of it. It also makes
river crossings, bridges and flood risk meaningful to the simulation.

### 5.3 Connectivity assertions

Three invariants, asserted at generation time (not in tests only):

1. Every river cell has exactly one downstream neighbour and the graph is a **forest** — no cycles. A cycle means
   the flow direction tie-break is unstable and will produce an infinite river.
2. Every lake has **one** outlet, or is explicitly flagged endorheic (no outlet) and given a salt-flat / playa
   material. Half-outlet lakes are the most common visible artefact of a hand-rolled hydrology pass.
3. Ocean and lake water bodies are 4-connected to themselves; any 4-connected water body under N tiles that is not
   a river is either a pond (allowed, ≥ 8 tiles) or removed.

---

## 6. Climate

### 6.1 Temperature

```
T(x,y) = T0 − 0.0065·h(x,y)                       // lapse rate, °C per m
       + G · (projection of (x,y) on a seeded axis)   // regional gradient, G ∈ [−3, +3] °C across the map
       − 0.4 · continentality(x,y)                // inland nights/valleys colder (frost hollows)
```

`T0` (sea-level mean) is a seeded parameter in 12–20 °C. The regional gradient `G` exists purely because the
latitude term cannot: it lets a world be "cooler to the north" for visual variety, but it is an authored knob with
a stated range, not a physical model, and it must be small enough not to fight the lapse rate. The continentality
term uses distance-to-sea: coastal cells are moderated, deep interiors swing harder. That distinction — **mean
temperature from elevation, *amplitude* from continentality** — is the physically correct one and it matters
because the simulation wants both: crops care about the mean and the frost dates, and the frost dates come from
the amplitude, not the mean.

### 6.2 Precipitation — advect moisture along the wind

This is the part that makes a climate map look real, and it is a single sweep, not a simulation.

1. Pick a prevailing wind direction per world (seeded, 8 or 16 compass points; continuous angle is fine).
2. Sweep the coarse grid **in wind order**. Each cell carries a moisture value `m`, initialised to `M0` over
   water and to `m_upwind · decay` over land with no upwind neighbour.
3. At each cell compute `lift = max(0, h(cell) − h(upwind))` — the upslope component along the wind.
4. Rain out: `P = k1·lift + k2·m`, then `m ← m − P·k3` (clamped ≥ 0).

Downwind of a ridge, `lift` is zero and `m` has been drained, so `P` collapses — a **rain shadow**, generated by
the terrain rather than painted on. The windward slope gets a wet belt, the lee gets steppe or desert, and the
transition is as sharp or as soft as the ridge is. This is the mechanism behind the Andes/Amazon asymmetry that
Red Blob's climate section describes, and it costs one linear pass.

Two refinements worth having:

- **Seasonal reversal.** Run the sweep twice with opposite winds (a monsoon) and store `P_wet` and `P_dry`. Biomes
  then key off the annual total *and* the seasonality ratio, which is what separates a Mediterranean climate
  (dry summer) from a humid subtropical one at the same annual rainfall — a distinction players notice because it
  drives which crops are plausible.
- **Coastal moisture reload.** `m` should reload toward `M0` over water so that a second landmass downwind is not
  permanently arid.

Output `P` in mm/year (200–3 500), not as an abstract 0–1 index: the simulation will want it for crop yields,
fire risk, river discharge and snowpack, and a physical unit costs nothing and prevents a later rewrite.

### 6.3 Snow and ice

`T < 0 °C` is the snow line, not a fixed elevation: at `T0 = 15 °C`, permanent snow starts near 2 300 m; at
`T0 = 12 °C`, near 1 850 m. Snow cover should be a *seasonal* function of `T` and `P`, and it should be a material
on the tile, not a biome — snow lies on rock, forest and grass alike, so modelling it as a biome forces you to
duplicate every alpine biome into a snowy variant, which then blows the palette budget (§8).

---

## 7. Biomes: fewer *visual* classes than *simulation* classes

### 7.1 Normalise before classifying

Raw noise fields are approximately Gaussian, so fixed thresholds produce biomes whose area fractions swing wildly
between seeds. **Rank-normalise each climate field to a uniform percentile over land before thresholding.** After
that, a threshold at 0.7 means "the wettest 30% of land", every seed, and biome proportions become a table of
constants you can tune. This is a small step with an outsized effect on test stability and on the ability to say
"this world should be 40% forest".

### 7.2 Classification

Whittaker's temperature × moisture grid remains the right backbone (Red Blob's terrain article uses exactly this,
and Azgaar's generator uses it too). On rank-normalised `(T_pct, P_pct)`, with overrides applied in order:

| Order | Rule | Result |
|---:|---|---|
| 1 | `h < seaLevel` | water (handled by §5) |
| 2 | `seaLevel ≤ h < seaLevel + 2 m` and slope < 0.08 | beach |
| 3 | `acc > A_min` within `w/2` tiles | river (water) |
| 4 | `E_f − E > 0` | lake / marsh / pond |
| 5 | slope > 0.55 (≈29°) | cliff / bare rock |
| 6 | `T < −2 °C` | snow / ice cap |
| 7 | `h > treeline(T)` | alpine rock / tundra |
| 8 | within 2 tiles of river and slope < 0.05 | riparian (lush, distinct material) |
| 9 | Whittaker `(T_pct, P_pct)` | the 10–14 base biomes |

### 7.3 Two ids per tile, not one

```
BiomeId    : simulation semantics (20-ish values; drives flora, fauna, crops, comfort)
PaletteId  : render colour (8-ish values; see §8)
```

Many-to-one. "Birch wood" and "oak wood" can be the same green; "salt marsh" and "freshwater marsh" can differ
only in a fringe tile. Trying to give every simulation biome its own flat colour is how a palette ends up with
fourteen greens, none of which is distinguishable — and at flat colour, an indistinguishable palette is a broken
map, not a stylistic choice.

---

## 8. Flat colour is the hard part

Everything above produces a *map*; this section decides whether it is a *readable* map. The failure mode of flat
colour is not ugliness, it is loss of legibility: the player cannot tell a marsh from a meadow, a beach from a
desert, shallow water from grass at a glance, and the world stops communicating.

### 8.1 Specify the palette in CIELAB, not by eye

Bolting hex codes on until it "looks right" fails under (a) greyscale, (b) colour-vision deficiency, (c) monitor
gamma. Specify each role as `(L*, a*, b*)` and solve for sRGB, then measure every pair that can share a border
with ΔE₇₆ under normal vision and under simulated deuteranopia/protanopia.

The palette below was generated that way and verified: every listed adjacent pair clears **ΔE ≥ 10.3** normal
vision; the weakest pair under colour-vision simulation is ΔE 6.7 (steppe/desert, protanopia), which is acceptable only because an
intermediate `dry_grass` band is required between them.

| Role | sRGB | L* | a* | b* | Note |
|---|---|---:|---:|---:|---|
| water_deep | `#0C2A3E` | 15.9 | −3.1 | −15.9 | > 4 m depth |
| water_mid | `#00476A` | 28.2 | −5.2 | −25.7 | 1–4 m |
| water_shallow | `#00668A` | 40.1 | −11.3 | −26.9 | < 1 m, always adjacent to a shore band |
| marsh | `#3E5C5D` | 36.9 | −10.7 | −4.1 | blue-grey-green, deliberately *not* a green |
| forest | `#465835` | 35.1 | −14.1 | 18.1 | |
| grass | `#677843` | 47.9 | −15.7 | 27.0 | the default ground |
| meadow | `#7F9050` | 57.1 | −16.9 | 31.9 | |
| dry_grass | `#ADA167` | 66.0 | −4.2 | 31.8 | |
| steppe | `#CCAF82` | 73.0 | 4.1 | 27.0 | |
| desert | `#ECBE8B` | 79.9 | 9.9 | 32.0 | |
| sand | `#F0DAB7` | 88.0 | 2.3 | 20.0 | beaches, dunes, river bars |
| rock | `#888683` | 56.0 | 0.2 | 1.9 | neutral grey, the only true grey |
| scree | `#ABA8A3` | 69.0 | 0.2 | 2.9 | |
| snow | `#F3F4F5` | 96.1 | −0.1 | −0.6 | |
| mud | `#67493C` | 33.9 | 10.9 | 12.8 | river banks in flood, tidal flats |

### 8.2 The value ladder is the load-bearing rule

Read the L* column top to bottom: it is **strictly ordered**, and that ordering is the design.

- Water is 16–40, ground is 35–88, rock/snow is 56–96. Water is always darker than the land it touches; land is
  always lighter than the water it touches. That single invariant means the player never confuses the two, in
  greyscale, on any monitor, under any CVD.
- Adjacent terrain classes differ by **≥ 7 L\***. `grass→meadow→dry_grass→steppe→desert` is a ladder, not a set:
  each rung is one step lighter, so the aridity gradient reads as *lightness* — the most robust channel available
  and the only one that survives every form of colour blindness.
- **Only rock and snow are neutral.** Every other family carries chroma. This keeps "grey = mountain" unambiguous
  and stops the map turning into a muddy soup at distance, which is what happens when three families are all
  desaturated.

Test it by desaturating a screenshot. If ground, water and mountain do not separate in greyscale, the palette is
wrong regardless of how it looks in colour. (This is the same value-hierarchy discipline that makes sprite-based
tilemaps read, per Mila's "sticker" analysis: ground is the page and must stay boring; props carry the contrast.)

### 8.3 No palette budget — one tile, one colour

**PO RULING 2026-11-30: there is no colour limit.** The only rule is **one tile = one colour**. Anything in this
document that reads as a fill cap ("~6 per screen", "8-ish values", "PaletteId") is withdrawn — the palette can carry
as many families and variants as the generated world needs, and `PaletteId` no longer has to collapse biomes into a
handful of fills (it may be one-to-one with `BiomeId`).

What still holds, because it is about perception rather than art cost:

- Members of one family may be as numerous as the ground requires, but they should stay *readable as one family*
  (same hue neighbourhood, adjacent ladder rungs) or the map dissolves into confetti.
- The old advice that follows is kept as **guidance** for cases where two classes sit next to each other and mean
  different things — it is no longer a limit on how many classes exist.
- Desert and steppe must not be adjacent without a `dry_grass` band — enforced by the classifier, not by luck.
- If a biome occupies < 0.5% of land area, merge it into its nearest neighbour in colour space rather than
  shipping it. Rare biomes are invisible at map scale and only consume palette.
- Snow is a *material overlay* on rock/forest/grass, not a fourth fill alongside them (§6.3).

### 8.4 Edges — the difference between "map" and "collage"

- **No per-tile outlines.** An outline says "this is an object"; applied to ground it says every tile is an
  object, and the whole map reads as decals on a floor. Ground transitions get *no* outline — the surface runs
  continuously and changes colour only where the terrain changes.
- **Boundaries must be ragged, not straight.** Since the threshold is applied to a warped field, biome edges
  inherit the warp: a coastline bends at 10–100 m, a forest edge fingers into the meadow. A straight 90° boundary
  in flat colour is the single most artificial-looking artefact possible, and it happens by default whenever a
  threshold is compared to a smooth field at high zoom.
- **One-tile ecotone, only between families.** Between water and land, and between rock and vegetation, insert a
  single transition tile (wet sand; scree). Between two members of the same family (grass/meadow), use a hard edge;
  a transition there just costs palette for no information.
- **Mottling inside a region, never across it.** A low-frequency (±3 L\*) variation within a biome, at 6–40 m
  wavelength, kills the "flat plastic" look without introducing a second class. This is the only place
  sub-region noise is allowed, and its amplitude must stay under the ΔE that separates the ladder rungs (≈ 7 L\*),
  or it will read as a real boundary.
- **No dithering.** Flat colour plus dithering is noise plus noise. If a smooth gradient is wanted, use one more
  ladder rung.

### 8.5 Colour and the engine

Author in sRGB hex and store the six digits. Godot converts texture/albedo colour from sRGB to linear on import by
default; converting again in the generator produces washed-out, desaturated terrain that looks like a gamma
mistake rather than an art choice. Keep one source of truth: the palette table above, hex only, with the L*/a*/b*
values retained as documentation for future additions.

---

## 9. Water bodies as tiles

| Type | Definition | Visual |
|---|---|---|
| Ocean | 4-connected to map edge, `h < seaLevel` | depth bands, beach band |
| Lake | `E_f − E ≥ 2 m` and no edge connection | depth bands, sand/pebble shore |
| Pond | lake with < 8 tiles | flat shallow colour, no bands |
| River | `acc > A_min`, `w ≥ 3` | width by discharge; banks in mud/alluvium |
| Marsh | `0 < E_f − E < 2 m`, or flat + near water + high `P` | marsh fill + water inlays |
| Endorheic | lake with no outlet | playa/salt flat ring |

Depth is the only thing worth banding: `depth < 1 m` = shallow, `1–4 m` = mid, `> 4 m` = deep. That is the
tile-scale translation of **bathymetric tinting** — the standard cartographic companion to hypsometric tinting —
and it is what gives a flat ocean the illusion of depth without a single pixel of shading. Three bands is enough;
five is indistinguishable and eats the palette budget.

Shorelines: a beach band 1–3 tiles wide where `slope < 0.08` and `seaLevel ≤ h < seaLevel + 2 m`, replaced by a
cliff face where `slope > 0.55`. This is the entire coastal logic, and it produces the two coastal archetypes —
sandy strand and rocky headland — from one slope threshold.

---

## 10. C# / .NET 10 notes

### 10.1 Determinism traps that will bite

| Don't | Why | Use |
|---|---|---|
| `System.Random` | implementation was replaced in .NET 6 and Microsoft explicitly does not guarantee stability across versions | PCG32 or xoshiro256\*\*, vendored (~20 lines) |
| `string.GetHashCode()` | randomised per process since .NET Core | your own `XxHash32` over bytes |
| `System.HashCode` | randomised seed per process | explicit integer mixing |
| `Dictionary`/`HashSet` iteration order | not contractual | sort keys, or use arrays indexed by id |
| `Math.Sin/Cos/Pow/Exp` in the inner loop | results differ between x86 and ARM, and between libm versions | polynomial approximations, or accept and pin the runtime |
| `DateTime.Now`, `Guid.NewGuid()`, `Random.Shared` | non-reproducible | derive everything from `worldSeed` |

`float` arithmetic in .NET is deterministic for the *same binary on the same architecture*; JIT does not
auto-contract to FMA, and `MathF` is a wrapper over the single-precision CRT. That is good enough for a
server-authoritative world, but it must be **stated and pinned** — a golden-seed test that runs on one machine
proves reproducibility there, not everywhere. If cross-platform reproducibility is ever required, the fix is to
avoid transcendental functions entirely in generation (integer hashing + polynomial noise does this).

### 10.2 Chunk independence

Make S0–S2 pure functions of `(seed, x, y)`:

```
uint h = Hash(worldSeed, x, y, channelId);   // channelId separates elevation, temperature, warp, …
```

with each channel's coordinates passed through a distinct fixed rotation (e.g. 37°, 91°, 143°) so that two
channels cannot correlate along the same axis. Then any chunk can be generated in any order, on any thread, and
re-generating it later produces identical bytes. This is what lets the world be streamed rather than stored.

Hydrology, climate and biome classification are *not* per-tile; they are read from the coarse model via bilinear
sampling with a per-tile jitter of < 1 coarse cell. Sampling must be **bilinear, not nearest** — nearest sampling
of a 16 m grid produces visible 16 m blockiness at biome edges, which at flat colour looks like a grid bug.

### 10.3 Libraries

- **FastNoiseLite** (MIT, single C# file, ~1 800 LOC): OpenSimplex2/2S, Perlin, value, value-cubic, cellular;
  fBm, ridged, ping-pong, and built-in domain warp (progressive and independent). Vendoring one file removes the
  NuGet supply-chain question and lets you pin the noise for golden tests. Recommended.
- **OpenSimplex2** (KdotJPG C# port): the noise core alone, if you want to own the fractal composition.
- Perlin is acceptable but leaves axis-aligned artefacts, most visible in warped fBm as faint horizontal/vertical
  banding — exactly the artefact a flat-colour map cannot hide.
- Whichever is chosen: **any change to the noise library is a world-breaking change.** Pin it, and pin a digest of
  each golden seed's output, or every future noise tweak silently invalidates saved worlds.

### 10.4 Data layout

```
readonly record struct TileTerrain(
    byte   BiomeId,      // ~20 values
    byte   PaletteId,    // 8-ish values
    byte   MaterialId,   // soil/sand/rock/mud/snow/scree
    byte   WaterFlags,   // none|ocean|lake|river|marsh|pond (bit field)
    short  ElevationDm,  // decimetres above sea level, −500…+6000 m
    byte   SlopePct);    // 0–255 ≈ 0–2.55 gradient
```

Six bytes/tile, 6 GB at 32 000 if materialised — which is why the coarse model plus on-demand refinement is the
architecture, not an optimisation. `Span<byte>` over per-chunk arrays, and `TensorPrimitives`/`Vector<T>` for bulk
passes, are available and cheap to use, but they do not drive any decision above.

---

## 11. Validation — make the map assert its own credibility

Every generation run should be able to print a report, and every report should have a range:

| Invariant | Target | Tolerance | Why |
|---|---|---:|---|
| Land fraction | 0.45 | ±0.02 | sea level is chosen as a quantile, so violation = bug |
| Highest point | 1 200–2 200 m | — | flat worlds and 4 km spikes both look wrong |
| Lake cover | 1–4% of land | — | < 1% reads as riverless; > 4% reads as swamp |
| River network | 300–900 headwaters (1 024 km²) | ±25% | drainage density 1 per 1–3 km² |
| River width | 3 ≤ w ≤ 200 tiles | hard | 1-tile rivers are the classic artefact |
| Flow graph | forest, acyclic | hard | a cycle is an infinite loop waiting to happen |
| Lakes | exactly 1 outlet, or endorheic | hard | half-outlet lakes are visible artefacts |
| Biome area | no biome > 35 % of land; every **present** (emitted) biome ≥ 0.5 % | — | monobiome worlds and invisible biomes |
| Speckle | S8-cleanup-attributable connected components of any biome ≤ 1 per 40 km² (a component whose isolation is attributable to water is not counted) | — | salt-and-pepper detection |
| Palette | every adjacent pair ΔE₇₆ ≥ 10 | hard | legibility, incl. CVD simulation |
| Greyscale | water L* < 45, and water darker than the §8.4 shore band it meets (coarse terrain tier); the per-contact form is the render gate's, where the §8.4 ecotone exists | hard | the "does it read desaturated" test |

> **CORRECTION 2026-11-30 (PO ruling t_a4781f81, point 1) — the greyscale row is restated.** The row read
> "water L\* < 45, **land L\* > 45**". The land half was unsatisfiable and contradicted this document's own
> §8.2: the ground band is 35–88, and §8.1 lists three land roles below L\* 45 (forest 35.1, marsh 36.9,
> mud 33.9). It is replaced by the value ladder's real invariant — the water half, plus water darker than the
> shore band it meets. The **per-contact** form of §8.2's invariant ("at every water-land contact the water is
> darker than the land it touches") is **not** asserted at the coarse terrain tier, which has no §8.4 ecotone
> pass (`water_shallow` L\* 40.1 sits directly against `forest` L\* 35.1 there); that claim belongs to the
> **render/visual gate** below, where the ecotone exists. Restating the row rather than re-deriving the ground
> ladder is deliberate: it changes no colour value, so nothing in the render moves. Re-deriving the ladder would
> change palette values and force a golden-digest re-pin plus a fresh ΔE₇₆ ≥ 10.3 re-verification under
> simulated deuteranopia/protanopia.

> **CORRECTION 2026-11-30 (PO ruling t_a4781f81, point 2) — the speckle row is restated to the
> cleanup-attributable count.** The row read "connected components of any biome ≤ 1 per 40 km²". Measured
> literally over land it counts every biome component, and most of what it counts is **not** speckle: a river
> or lake meander cuts a land piece off, and that piece is a component of its biome whose isolation is
> attributable to **water**, not to the classifier's placement. Reclassification cannot merge such a piece —
> whatever biome it became, a land piece whose only 4-neighbours are water would still be water-isolated — so
> the S8 cleanup is not responsible for it. The row now names the metric the S8 cleanup *is* responsible for:
> a component is counted when its isolation is **not** attributable to water. The literal count and the
> water-isolated island count stay **reported** alongside it, so the decomposition is visible and an exploding
> island count is still noticeable; only the cleanup-attributable count is asserted, against the existing
> budget (1 per 40 km² → 6 at the 256 km² product extent). It is a real assertion, not a pass by construction:
> with the S8 cleanup defeated the cleanup-attributable count rises from 4 to 362 on the canonical seed.

> **CORRECTION 2026-11-30 (PO ruling t_a4781f81, point 3) — the biome-area row measures present biomes.** The
> row read "no biome > 35 % of land, none < 0.5 %", measured over **all declared** biomes. A biome the
> classifier never emits, or one §8.3 merges away because it fell below the floor, then reads **0 %** and the
> row fails on a world behaving exactly as designed (it does so on seeds 12345 and 20261231 in the
> pre-amendment code). It now reads "every **present** (emitted) biome ≥ 0.5 %": a biome that is not present is
> not an invisible biome — which is what this row is for — while a biome that is present but tiny is exactly
> what it catches. This makes the row a **guard on §8.3**: §8.3 already merges below-floor biomes away, so the
> row verifies that merge actually ran rather than re-deriving the same threshold against a set that includes
> biomes which no longer exist. The merged-away biome ids stay **reported** so the behaviour is visible rather
> than silent.

Golden seeds: 12–16 canonical `worldSeed` values, each pinned by a digest of the coarse model and of a 512×512
tile render. Any change to the pipeline that moves those digests is a *world change* and must be a deliberate,
recorded decision — not a side effect of refactoring.

Visual gate: render each golden seed at three zoom levels — whole world (1 px = 64 tiles), regional (1 px = 4
tiles), 1 px = 1 tile — and check that (a) continents read at world zoom, (b) river networks read at region zoom,
(c) ground/water separation survives greyscale at tile zoom. A map that only works at one zoom is not finished.

---

## 12. What does not transfer

- **Minecraft's 3D density functions and overhangs.** No vertical axis exists; the noise router's Y-scale and
  density threshold machinery is dead weight. What *does* transfer is its architecture of *named, orthogonal
  climate parameters* (continentalness, erosion, peaks-and-valleys, temperature, humidity) that are computed
  independently and then used both to place biomes and to shape terrain. That separation is the useful lesson.
- **Planet-scale climate models** (latitude bands, Hadley cells, Köppen from monthly normals). 0.29° of latitude,
  §1. Porting these produces a one-biome world with a lot of code.
- **Texture autotiling and edge-set art** (the 13-tile transition sets, Godot `TileSet` terrain modes). These exist
  to hide the seam between two *textures*. With flat colour there is no texture to blend, and a 13-tile edge set
  would be 13 colours pretending to be a gradient. The equivalent is one transition colour or none.
- **Voronoi/polygon map generation** (Azgaar, Red Blob's polygon maps). Excellent for political maps; unusable
  when every tile needs its own colour and its own simulation state. Its *layering* — heightmap, then climate, then
  biomes, then civilisations — transfers exactly.
- **Full hydraulic erosion as a design driver.** At 16 m/cell it is sub-cell; at 1 m it is a day of compute for a
  detail nobody can see under flat colour. The priority-flood channel carve gives the readable 90%.
- **Performance-first architecture.** Specifically excluded by scope, and rightly: the coarse/fine split above was
  chosen because it is the only *correct* factoring of global vs local facts, and it happens to be fast.

---

## 13. Recommendation

| # | Decision | Rationale |
|---:|---|---|
| D1 | Two-resolution generation: 16 m/cell coarse model, per-tile refinement | only correct factoring of non-local drainage vs local colour |
| D2 | Domain-warped fBm for continentalness; sea level from an elevation quantile | land fraction becomes a parameter, coastlines read as eroded |
| D3 | Relief amplitude gated by distance-to-sea | continents look like continents; fixes the climate model's mountain placement |
| D4 | Ridged noise for mountains, exponent-redistributed fBm for hills | the two landforms must look made by different processes |
| D5 | Priority-Flood for lakes + guaranteed drainage | lakes for free, correct shorelines, no pits |
| D6 | D8 flow accumulation; `A_min` = 0.3 km²; width `1.5·A^0.4`, min 3 tiles | real drainage density, rivers readable at every zoom |
| D7 | Carve river valleys (bed + 4w floor) before colouring | turns water from an overlay into a landform |
| D8 | Temperature = lapse rate + seeded regional gradient + continentality amplitude; **no latitude model** | 32 km cannot carry a climate gradient |
| D9 | Precipitation by wind-order moisture advection with orographic lift, in mm/year | rain shadows emerge from terrain; units serve the simulation |
| D10 | Rank-normalise climate fields before Whittaker thresholds | stable biome proportions across seeds |
| D11 | Split `BiomeId` (simulation) from `PaletteId` (render), many-to-one | palette budget cannot hold 20 biomes |
| D12 | CIELAB value ladder, ΔE ≥ 10 between adjacent pairs, ≤ 6 fills per screen, no outlines, no dithering | flat colour has no texture to rescue it |
| D13 | Determinism: no `System.Random`/`GetHashCode`; hash-based per-tile functions; vendored, pinned noise | reproducibility is a product feature, not a nicety |
| D14 | Generate-time invariant assertions + 12–16 golden seeds with pinned digests | the map should prove it is credible |

**Phasing.** P0: palette + determinism primitives + golden harness (a day, and it stops every later regression).
P1: continentalness, sea-level quantile, distance-to-sea, elevation — this alone already renders as a credible
world in three flat colours. P2: priority-flood and rivers/lakes — the biggest visual jump per unit of work. P3:
climate and biomes. P4: materials, beaches, cliffs, depth bands. P5: cleanup passes and the invariant report. P6:
art tuning against the three-zoom render gate.

## Open questions for the PO

1. **Is the world bounded or infinite-feeling?** A hard edge needs a border band (§3.2); a soft edge implies
   generation beyond the play area. This changes the sea-level quantile (over what region is it computed?).
2. **Does gameplay need seasons, or only a seasonal *look*?** Monsoon-seasonality changes which biomes exist, not
   just their colours.
3. **How many biomes must be *nameable* by the player?** Affects whether `BiomeId` can be 20 values or must be 40,
   and therefore how hard the `PaletteId` mapping has to work.
4. **Are floods, droughts or fires in scope?** If yes, the climate fields need to be stored, not just used at
   generation time.

---

## Sources

- Patel, A. *Making maps with noise functions* — Red Blob Games. https://www.redblobgames.com/maps/terrain-from-noise/
  (elevation redistribution, Whittaker biome grid, moisture, island falloff, ridges, terraces, rain-shadow climate)
- Patel, A. *Procedural River Generation* — Red Blob Games. https://www.redblobgames.com/maps/rivers/
  (downhill flow, tributaries, endorheic basins, erosion/sediment notes)
- Barnes, R., Lehman, C., Mulla, D. *Priority-Flood: An Optimal Depression-Filling and Watershed-Labeling Algorithm
  for Digital Elevation Models*, Computers & Geosciences 62 (2014). https://arxiv.org/abs/1511.04463
- Quilez, I. *Domain Warping*. https://iquilezles.org/articles/warp/
- *Simplex noise* — Wikipedia. https://en.wikipedia.org/wiki/Simplex_noise (isotropy, directional artefacts)
- Minecraft Wiki, *Noise router* / *World generation* — https://minecraft.wiki/w/Noise_router (independent climate
  parameters used for both terrain shape and biome placement)
- ten Cate, T. *Around The World, Part 9: Climate* — Frozen Fractal. https://frozenfractal.com/blog/2023/12/29/around-the-world-9-climates/
  (Köppen vs Whittaker vs Holdridge for game biomes)
- Azgaar, *Biomes generation and rendering*. https://azgaar.wordpress.com/2017/06/30/biomes-generation-and-rendering/
  (precipitation from wind + relief; temperature from sea temperature and elevation)
- *Hypsometric tints* — Wikipedia. https://en.wikipedia.org/wiki/Hypsometric_tints (discrete vs continuous banding,
  bathymetric companion)
- Mila, C. *Why Your Tilemap Looks Like Stickers*. https://neta.art/blog/why-your-tilemap-looks-like-stickers
  (value hierarchy, no per-tile outlines, transition sets)
- Auburn, *FastNoiseLite* (MIT, C# single file). https://github.com/Auburn/FastNoiseLite
- Lague, S. *Hydraulic Erosion* (particle-based reference). https://github.com/SebLague/Hydraulic-Erosion
- Cordonnier, G. et al. *Large Scale Terrain Generation from Tectonic Uplift and Fluvial Erosion*, CGF 2016.
  https://www.cs.purdue.edu/cgvlab/www/resources/papers/Cordonnier-Computer_Graphics_Forum-2016-Large_Scale_Terrain_Generation_from_Tectonic_Uplift_and_Fluvial_.pdf

Palette figures in §8.1 were computed from the CIELAB specification with sRGB conversion and ΔE₇₆ checks under
Viénot-style deuteranopia/protanopia simulation; the table values are the measured outputs, not estimates.
