# World generation rework — architecture for a credible 2D tile world

**Author:** Solution Researcher · **Date:** 2026-11-29
**Scope:** ground, water, parks, roads. **Buildings are a separate, later stream — nothing here assumes them.**
**Status:** architecture proposal + research index. Nothing implemented.

> **Binding constraints from the PO**
> 1. The map must stop being "circular zones with a city centre in the middle and a uniform grid everywhere".
> 2. **Diagonal roads do not work** — road art is cardinal only. Every road is a straight segment on the
>    X or Y axis.
> 3. **Roads are 2 tiles wide** (see §4: this needs a width *hierarchy*, because a 2 m boulevard is not a
>    boulevard — the numbers are below).
> 4. **1 tile = 1 square metre.**
> 5. Generation must be **multi-pass**, producing a natural-looking zone distribution.
> 6. **The flat coloured tiles are the definitive art style** — not placeholders. No textures, no sprites,
>    no icon art. Colour is the only carrier of meaning.
> 7. Research must not be limited by performance, by the current implementation, or by project specifics
>    other than "must be a C# solution".

---

## 1. Why the current map reads as ugly — the actual causes

The complaint ("circular zones, city centre in the middle, ugly grid everywhere") is not a taste issue.
Four specific decisions produce exactly that impression:

| Cause | Where | What it does to the eye |
|---|---|---|
| Zones are **distance bands from one centre** | `CityGen.ZoneAt`: `d < 0.18` core, `d < 0.55` inner, else fringe | Concentric rings — the single most artificial look available. Real cities are polycentric and anisotropic |
| Roads are **one lattice across the whole world** | `tx % 32 == 0 \|\| ty % 32 == 0`, majors every 256 | Grid over wilderness. Grid is *correct* in a residential district and *absurd* 10 km out |
| **Block pitch is 32 tiles = 32 m** | `Minor = 32`, `Major = 256` | Real urban blocks are **80–200 m**. A 32 m pitch is 3–6× too tight, so the grid reads as fine noise at far zoom instead of as city structure |
| **Streets are 1 tile wide** in the placeholder | `roadV \|\| roadH` sets a single cell | 1 m streets with no width hierarchy. Real carriageways are 6–20 m, boulevards 30–60 m; when every street is the same width, nothing looks more important than anything else, so nothing looks like a city |

Add the absence of any water-driven morphology (the river is a sine wave, ignored by the road rule except
for bridges) and the map has no reason behind its shapes. **The fix is not "add noise"; it is to give the
map a reason: terrain decides where settlements can be, settlements decide density, density decides roads.**

---

## 2. The scale problem, stated with numbers

Because the PO fixed 1 tile = 1 m², every geometric constant is literal metres. That makes some current
choices impossible to defend and it forces one honest correction to "roads are 2 tiles wide":

| Real-world element | Real width / spacing | In tiles at 1 m² | Current code | Verdict |
|---|---|---|---|---|
| Local street | 6–9 m | 6–9 | 1 (placeholder) / 2 (PO rule) | 2 tiles reads as an **alley or footpath**, not a street |
| Collector street | 12–16 m | 12–16 | 1 | — |
| Arterial / avenue | 20–30 m | 20–30 | 1 | — |
| Boulevard / parkway | 30–60 m | 30–60 | 1 | a 2 m boulevard cannot exist |
| Residential block | 80–200 m | 80–200 | **32** | 3–6× too tight |
| Arterial spacing | 400–1000 m | 400–1000 | 256 | ~2–4× too tight |
| Motorway | 30–45 m | 30–45 | — | out of scope for now |

**RESOLVED — PO ruling, 2026-11-29:** *"2 tiles is a minimum, imagine small countryside roads."*

So the width rule is a **floor, not a fixed width**, and the hierarchy is authorised: countryside lane /
footpath **2–3**, local residential street **6–9**, collector **12–16**, arterial / avenue **20–30**,
boulevard / parkway **30–60** tiles. The minimum class exists precisely so the map can have the thing it
currently lacks — narrow lanes threading through countryside that is otherwise roadless — while the
centre can carry boulevards wide enough to read as boulevards in flat colour.

Two consequences the rasteriser must handle, because width class changes geometry rather than just paint:

- **Junctions are rectangles of the meeting widths**, not 2×2 squares. Wide × narrow needs an end cap and a
  widening taper expressed in cardinal steps only; wide × wide needs corner in-fill.
- **A boulevard is usually two carriageways with a median**, not one 30-tile slab. That is how real
  boulevards are built and how they read on a map; modelling it as one wide road loses the median, which
  is often the largest green strip in a city centre.

Similarly, block pitch must move from 32 → **60–120 tiles** and arterial spacing from 256 → **400–1000
tiles**, or the grid will keep reading as noise no matter how organic the zoning becomes.

---

## 3. The pipeline — nine passes, each with a reason to exist

Ordinary multi-pass world generation (the Azgaar / Red Blob / Mapgen4 family, and Minecraft's
layer-based generation) is a dependency chain: **terrain → climate → water → biomes → habitable sites →
settlements → field/density → networks → detail**. GeneLife needs the same chain, plus a rasterisation
step because the world is a tile grid, not polygons.

| # | Pass | Produces | Determinism source | Why this order |
|---|---|---|---|---|
| 1 | **Macro landform** | Inland relief: a valley/hills orientation from 1–2 high map edges, mountain chains, basins. **No ocean, no coast** (PO ruling 2026-11-30) | Seeded noise (FBM) + domain warp, edge-anchored ramp | Everything downstream needs "how high, and which way does water flow" |
| 2 | **Elevation** | Height field (float) | Noise + distance-to-coast shaping (Red Blob's BFS approach) | Coastlines that look like coastlines need distance shaping, not raw noise |
| 3 | **Erosion + hydrology** | Rivers, lakes, watersheds, floodplains | Droplet/basin erosion, then flow accumulation downhill, depression filling first | Rivers must follow real drainage, which needs a settled height field |
| 4 | **Climate** | Temperature (latitude + altitude), moisture (distance to water + rain shadow) | Pure functions of pass 1–3 outputs | Biomes need both, and rain shadow needs mountains |
| 5 | **Biomes / natural cover** | Grass, forest, marsh, sand, rock, snow — the *natural* tile classes | Whittaker-style classification of (temp, moisture) + slope | Natural cover is the background the city interrupts |
| 6 | **Settlement sites** | 1..n towns, each with a centre, a radius of influence, a type | Suitability scoring over passes 1–5 (flat, fresh water, coast/river confluence, arable, defensible) + blue-noise spacing of sites | Cities exist where geography permits; several sites = polycentric, which kills the single-centre look |
| 7 | **Land use / density field** | Per-region land use: core, residential, industrial, park, farmland, wilderness; plus a continuous density value | Multiple-nuclei growth model + sector modifiers (see `02-settlements-and-zoning/`) | This is the pass that replaces "circular zones". Density is continuous; class is derived |
| 8 | **Transport network** | Road graph: boulevards, arterials, collectors, locals; bridges; footpaths | Rectilinear network growth over the density/cost field (`03-roads-rectilinear/`) | Roads connect density peaks and follow cost; they must not be laid before density exists |
| 9 | **Rasterise + dress** | Assign every tile: water, park, road (with width class), verge, ground | Longest-segment-wins + tie-break rules; then junction and corner fixing; then **riverbank smoothing over 2–3 tiles** (PO ruling) | One pass turns continuous geometry into the 1 m² grid without seams, and without a 1 m staircase on the map's dominant curve |

Two properties make this work at 16,000²–32,000² tiles:

- **Pass 1–5 are resolution-independent** — they live on a coarse grid (e.g. one cell per 16 or 32 tiles)
  and are *sampled*, not stored per tile.
- **Pass 6–8 produce small explicit structures** (a few dozen settlement records, a few thousand road
  segments). Pass 9 is the only per-tile pass, and it is a pure function of
  `(tile, sampled fields, structures)` — which is what keeps chunk-on-demand generation possible and
  what makes the whole thing seed-reproducible.

That last point is the architectural heart: **continuous geometry, raster at the very end.** It lets the
world look organic (polygons, curved rivers, irregular district boundaries) while every road remains a
cardinal straight segment, because the rasteriser's job is to approximate a target by axis-aligned steps.

---

## 4. How cardinal-only roads still look organic

The constraint is real but it is not fatal — real cities with pure rectilinear grids are some of the most
convincing maps in the world (Manhattan, Chicago, Barcelona's Eixample, Kyoto, most of North America).
Four techniques make cardinal networks read as natural:

1. **Staircase approximation of diagonal intent.** A diagonal boulevard becomes a 2-wide staircase whose
   step length varies (e.g. 8–24 tiles) — at street level it reads as a series of avenues; at map scale it
   reads as a diagonal. This is how rectilinear cities actually handle diagonal corridors.
2. **Grid distortion fields.** Instead of one global lattice, give each district its own lattice defined by
   (origin, pitch, rotation-free skew, local warp). Two adjacent districts with different pitch meet at a
   *seam street*, which is exactly what real cities look like. Block pitch varying 60 → 120 across a city
   removes the "one grid everywhere" feel while keeping every segment cardinal.
3. **Hierarchy, not a single lattice.** Boulevards connect settlement centres and landmarks; arterials
   connect boulevards; collectors subdivide the space between arterials; locals exist only inside
   residential/industrial regions. Wilderness gets footpaths, not streets.
4. **Grid breaks where geography forbids it.** Water, steep slopes and parks interrupt the lattice; roads
   that would cross are either absent (and the block becomes a superblock), rerouted with a dog-leg of two
   cardinal segments, or bridged. Bridges only where the cost field allows.

**Junction rules that must be explicit** (they are visible in flat colour): two 2-wide roads crossing must
produce a solid 2×2 junction with no 1-tile stub; a 16-wide arterial meeting an 8-wide collector needs end
caps; a road ending at a park needs a turning point, not a hairline. These are rasterisation rules, not art
assets.

---

## 5. What each sub-study must answer

Six parallel research streams, each with its own folder. They are independent by design so none inherits
another's assumptions:

| Folder | Question it answers |
|---|---|
| `01-terrain-and-climate/` | How to generate landforms, height, erosion, rivers, climate and biomes that read as a real region |
| `02-settlements-and-zoning/` | Where settlements go and how land use is distributed so it is polycentric and anisotropic, not concentric |
| `03-roads-rectilinear/` | How to build a hierarchical network from straight cardinal segments, 2 tiles minimum width, with correct junctions |
| `04-minecraft-style-pipeline/` | How to structure a multi-pass, seed-deterministic, chunk-generatable pipeline (Minecraft's model, in 2D) |
| `05-csharp-libraries/` | Which permissively-licensed C# libraries to reuse, and which to write ourselves |
| `06-colored-tile-style/` | How flat colour alone can make the result read as a place, including the palette rules |

---

## 6. What "credible" will be measured against

A map that "looks natural" is not a vibe; it can be checked. Before any implementation is accepted, these
should be measured on generated worlds:

1. **Polycentricity** — does the density field have more than one peak, and are peaks at geographically
   sensible sites (river confluence, coast, arable basin)?
2. **Grid confinement** — fraction of road tiles inside a residential/industrial class; target: essentially
   all of them, with wilderness road density near zero.
3. **Block-size distribution** — histogram of enclosed block areas; should be broad (real cities have
   superblocks, tiny lanes and irregular leftovers), not a single spike at pitch².
4. **Road width distribution** — must be monotone by class (locals majority, boulevards rare). A flat
   distribution means the hierarchy is not doing anything.
5. **Water realism** — river continuity from source to mouth (or to an endorheic outlet), no lakes on slopes, and after bank smoothing: still one connected component, never narrower than 3 tiles, no orphan water cells, small ponds exempt.
6. **Colour readability** — at 1.5–2 px per tile (max dezoom) the classes must still separate; measured
   with a perceptual distance check on the palette (see `06-colored-tile-style/`).
7. **Determinism** — same seed, same options → identical bytes, across runs and across clients.

---

## 7. Recommended phasing (research → implementation, later)

1. **Terrain and climate first** (passes 1–5). It is the foundation; nothing above it can be validated
   until rivers and biomes are believable.
2. **Settlement sites and density** (passes 6–7). This is what kills the concentric look, and it is
   independent of roads.
3. **Road hierarchy** (pass 8) — the largest single piece of design work.
4. **Rasteriser and dressing** (pass 9), including the junction rules.
5. Only then **buildings**, as a separate research stream, on top of a land-use map that already makes sense.

Each phase is independently visible: after phase 1 the map already looks like a landscape; after phase 2 it
looks like a populated region; after phase 3 it looks like a city.

---

## 8. Sub-study index and integration

All six streams have reported (~37,700 words). Each subfolder holds the full research: findings, verified
sources and a recommendation. **[`README.md`](README.md) is the integration layer** — it carries the
reconciled parameter set, the rejected approaches, and the four places where the streams disagreed and how
that was resolved:

| Disagreement | Resolution |
|---|---|
| `01` wants 16 m scalar cells, `04` proposes 64-tile coarse cells | Different layers: scalar fields at 16-tile cells, settlement/road data as vectors, chunk raster queries both |
| `03` proposes arterial pitch 1536, itself citing an 800 m reality | Split: arterial 768–800 intra-urban, trunk ~1536 inter-town |
| `02` rejects Voronoi for zoning, `01` builds on a Voronoi mesh | Voronoi at kilometre scale (biomes), block lattice at 80–120 m scale (land use) |
| `01` finds ~20 biome ids, `06` proposed capping visible fills at ≤ 8 | **PO ruling 2026-11-30: no colour budget, one tile = one colour.** The split becomes optional (`PaletteId` may equal `BiomeId`), and the palette can expand to dozens of materials |

One correction to this document, from `03`: the staircase rule in §4 is directionally right but must be
specified — steps of 1–2× road width, corners overlapping on both axes, class ≤ local, perpendicular
thickness ≈ 1.41×w. Naive thickened diagonals were measured at **3 disconnected components** on a 6-step
diagonal, so this is a correctness rule, not a style preference.

---

## 9. Open questions for the PO

1. ~~**Road width hierarchy**~~ — **RESOLVED 2026-11-29:** 2 tiles is a minimum ("imagine small
   countryside roads"), with local 6–9, collector 12–16, arterial 20–30 and boulevard 30–60 above it (§2).
2. **World scale** — at 1 tile = 1 m², the present extent (16,000 or 32,000 tiles) is 16–32 km per side.
   That is a *region*, not a planet: one or a few cities plus countryside. Is that the intended canvas?
3. **Artefact tolerance** — the flat-colour style means nothing can hide behind texture. Is a visibly
   "procedural" look acceptable if the structure is right (e.g. visibly blocky coastlines at 1 m
   resolution), or must shorelines be smoothed at tile level?
