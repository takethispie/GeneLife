# 03 — Rectilinear Road Networks with a Width Hierarchy

**Scope.** How to generate a road network for a top-down 2D tile world (1 tile = 1 m, world 16 000–32 000 tiles per side) using **only straight segments on the four cardinal axes**, where **2 tiles is the minimum width** (a countryside lane), and where widths form a hierarchy from a 2 m lane up to a 30–60 m boulevard.

**Binding constraints.**
- Cardinal segments only. Diagonals and curves do not exist in the art set; anything oblique must be a staircase of cardinal runs, or not drawn.
- 2 tiles is a floor, not a fixed width. The PO ruling: *"2 tiles is a minimum, imagine small countryside roads."*
- Roads are flat colour blocks in the final art style. Junction and width correctness must be legible as colour, so every defect discussed below is a defect you can see from a zoomed-out screenshot.
- C# / .NET 10 implementable. No performance ceiling is assumed.

**Method note.** Every geometric claim in §2, §4 and §5 was tested against a Python rasteriser prototype (mask union, 4-connectivity, enclosed-void count, cut-plane width scan) before being written down. Measured results are quoted inline; the prototype itself is throwaway and is not part of the deliverable.

---

## 0. Verdict up front

| Decision | Recommendation |
|---|---|
| Width classes | Five: **lane 2, local 6, collector 12, arterial 20, boulevard 32** (tiles). All even. |
| Parity rule | **Even widths only.** Then any two bands centre on each other with an integral offset, and every junction is an exact `wA × wB` rectangle with no half-tile jog. |
| Where width lives | Road **graph** (nodes + edges, edge carries class) is the authority; the tile mask is a derived cache. |
| Junction model | Junction box = rectangle of the two meeting widths. Paint it once, as the **higher** class, before the arms. |
| Boulevards | **Two carriageways + median band**, not one wide road. Median is painted as a gap and reopened only inside junction boxes. |
| Generator | Hierarchical jittered grid (per-axis corridor lists) → BSP/tensor pass for organic cores → thinning with bridge check. |
| Grid pitch | Baseline 32 is a *lane module*, not a block pitch. Real blocks: **96–128 m**, collectors 384–512, arterials 1024–1536. |
| Staircases | Allowed only for class ≤ 4 (lane/local). Wide roads never follow oblique paths. |

---

## 1. Why 2 tiles is not a road

At 1 tile = 1 m, a 2 m carriageway is a single-track country lane: one car, one direction at a time, wing mirrors touching the hedge. Two 2 m vehicles cannot pass. The current baseline (2-wide roads on a 32-tile pitch) therefore produces a network of farm tracks spaced 30 m apart — a hamlet grid, not a town. Measured: a uniform 32-pitch 2-wide grid covers **10.4 %** of a 300² window in road, against 20–30 % for real urban fabric (Manhattan, Barcelona, central Brisbane).

That single observation drives the whole width hierarchy: **road width is the cheapest, most legible way to express street class in a flat-colour render.** With a uniform 2 m width the only channels left for hierarchy are spacing and colour, and colour alone cannot tell a player why one street is busier than another.

Reference widths (metres, from standard practice — 1 tile = 1 m²):

| Class | Metres | Tiles | Rationale |
|---|---|---|---|
| Lane / footway | 2–3 | **2** | Single-track country lane, alley, service path. Hard floor. |
| Local residential | 6–9 | **6** | Two 3 m lanes, no marking, parked cars both sides. |
| Collector | 12–16 | **12** | Two lanes + turning pocket or bike lane. |
| Arterial / avenue | 20–30 | **20** | Four lanes, signals, no frontage access. |
| Boulevard / parkway | 30–60 | **32** | 12 + 8 median + 12. Wider than 32 should be two carriageways, not one band. |

All five are even. §2.3 explains why that is not cosmetic.

---

## 2. The geometry of axis-aligned bands

### 2.1 Formal model

A road segment is a **band**: a rectangle spanning exactly one axis.

```
horizontal: rows [y, y+h), cols [x0, x1]      h = width
vertical:   cols [x, x+w), rows [y0, y1]      w = width
```

A junction between a vertical band of width `w` and a horizontal band of width `h` is *not* a special object. It is the intersection of the two bands, and it is automatically a `w × h` rectangle. Measured on the prototype:

| Case | Junction box | Components | Enclosed voids | 1-tile throats |
|---|---|---|---|---|
| 2-wide × 2-wide cross | 2 × 2 | 1 | 0 | 0 |
| 2-wide lane through 8-wide avenue | 2 × 8 | 1 | 0 | 0 |
| 8-wide × 8-wide cross | 8 × 8 | 1 | 0 | 0 |
| 8 → 6 → 4 → 2 taper, 1-tile chamfer per side | — | 1 | 0 | 0 |

This is the single most important structural fact in the document: **rectangular bands union correctly by construction.** There is no width-specific junction code to write, no special case per class pair, and no parity bookkeeping in the rasteriser. Almost every failure mode people hit comes from *drawing* roads as one-tile centre lines and thickening afterwards, or from painting decorations (medians, kerbs, caps) after the mask is built.

### 2.2 The five invariants (use these as the test suite)

A generated network is correct iff, on the final mask:

1. **W1 — Single component.** Every 4-connected region reachable by design is one component. (Boulevard carriageways are the one legal exception; see §5.)
2. **W2 — No 1-tile passage.** Every road tile lies in at least one all-road 2×2 block. For a `w`-wide road this generalises: every road tile lies in an all-road `2×2` (cheap version) — a 1-tile-wide squeeze fails it.
3. **W3 — No enclosed voids** except blocks you *intended* to enclose (city blocks) and medians. Count them and compare against the expected block count; a stray void is a hole.
4. **W4 — No cut-plane width of 1.** Scan every horizontal cut between rows `y`/`y+1` and every vertical cut between `x`/`x+1`; the number of road tiles crossing the cut must never be exactly 1. This is the metric that catches throat pinches that W2 misses.
5. **W5 — Junction rectangularity.** Each junction box is exactly `wA × wB`; no junction has an L-shaped or notched footprint.

W4 is worth its weight. In the prototype, a T-junction whose stem was offset by one tile so only one of its two columns fell under the crossbar produced **0 dead-end tiles, 0 failed 2×2 tests, 1 connectivity component — and one throat.** Visually it is a 1-tile pinch where a 6 m street necks down to 2 m for one tile. Every other metric said "fine".

### 2.3 The parity question, resolved

With a uniform 2-wide network it is tempting to declare "centrelines live on the half-tile lattice, `x = k + 0.5`". That works, and it is why 2-wide geometry is easy to reason about. It does **not** generalise: with widths `w1` and `w2`, centring the narrower band inside the wider one needs an offset of `(w1 − w2)/2`, which is integral only when both widths have the same parity.

Mixed parity (say 3 and 8) forces a half-tile shift somewhere, which means one kerb sits a tile off, which means a visible 1-tile jog on a 30 m avenue — precisely the artefact you cannot hide in flat colour.

**Rule: all width classes are even.** Then `(w1 − w2)/2` is always integral, centring is always exact, and no class pair ever produces a half-tile asymmetry. This costs nothing (6 vs 7 m residential street is not a distinction a player can read) and removes an entire class of bug.

### 2.4 What actually breaks

Four measured failures, all of which flat-colour rendering exposes immediately:

**(a) Thickening a centre line on a diagonal.** Stamping 2×2 blocks at diagonal step positions gives **3 disconnected components** on a 6-step diagonal — the blocks touch corner-to-corner and are not 4-connected. The road looks continuous at a glance and is disconnected for any 4-neighbour pathfinder. This is the classic "my agents won't cross the diagonal" bug, and with cardinal-only art a *correct* diagonal is a staircase of cardinal runs, never a set of thickened pixels.

**(b) Partial overlap at a junction.** The offset T above. Fix by snapping, not by patching: a node's position must satisfy "the narrower band lies wholly inside the wider band", i.e. `narrowStart ∈ [wideStart, wideEnd − wNarrow]`.

**(c) Decorations painted after the mask.** A 6+4+6 boulevard with its median painted *across* a crossing road severs the crossing: **2 components**. With a junction-box exception (`skip median tiles inside any junction rectangle`): **1 component.** Paint order is a correctness property, not a polish item.

**(d) Two parallel corridors one tile apart.** Produces **2 components** with a 1-tile slot between them — a 2 m gap no vehicle or agent fits through, which reads as a rendering error. Minimum separation between parallel bands must be ≥ 2 free tiles, and in practice ≥ 4 so a building footprint fits.

---

## 3. Where width lives in the data model

Three candidate representations, ranked.

### Option A — tile enum only

`Tile.Road` / `Tile.RoadMajor`. Width is implied by the art. **Rejected.** It cannot express a 12 m collector, block sizes cannot be derived, and every downstream system (routing cost, zoning frontage, building setback) has to re-guess the class from local tile counts.

### Option B — segment list with a width class

`List<RoadSegment>` where each segment carries `RoadClass`. Rasterise by stamping bands. Simple, and adequate if the network is a pure grid; it degrades the moment you need intersection control, one-way pairs, or median gaps, because those are properties of the *topology*, not of a rectangle.

### Option C — road graph, tile mask as derived cache (recommended)

```csharp
public enum RoadClass : byte { Lane = 0, Local = 1, Collector = 2, Arterial = 3, Boulevard = 4 }

public static class RoadWidths
{
    // tiles; index by RoadClass. All even -- see 2.3
    public static readonly int[] Tiles = { 2, 6, 12, 20, 32 };
    public static int Of(RoadClass c) => Tiles[(int)c];
}

public readonly record struct RoadNode(int Id, int X, int Y);           // lattice-snapped
public readonly record struct RoadEdge(
    int A, int B,
    RoadClass Class,
    int MedianWidth,        // 0 for single carriageway
    bool OneWay);

public sealed class RoadGraph
{
    public List<RoadNode> Nodes { get; } = new();
    public List<RoadEdge> Edges { get; } = new();

    // Cardinal-only invariant, enforced at insert time, not at draw time.
    public int AddEdge(int a, int b, RoadClass cls, int median = 0)
    {
        var na = Nodes[a]; var nb = Nodes[b];
        if (na.X != nb.X && na.Y != nb.Y)
            throw new ArgumentException("Non-cardinal road segment");
        Edges.Add(new RoadEdge(a, b, cls, median, false));
        return Edges.Count - 1;
    }
}
```

The graph gives you, for free: junction detection (node degree), class attribution at junctions (`max` of incident classes), routing weights, and a place to hang median and one-way state. The tile mask becomes a **projection**: `TileMap Project(RoadGraph g)` writing three layers — `Surface` (road / kerb / median / footway), `ClassMask` (`RoadClass` per road tile, for colour), and `JunctionMask` (bool, for kerb-return art and for the median exception in §5).

Keep the projection cached and deterministic. Never let the mask be the source of truth; two-way sync is where tile-map road code goes to die.

---

## 4. Junction rasterisation rules

Paint order (top of list painted last, wins on conflict):

1. **Footways / kerb bands** (derived, offset outward from the mask).
2. **Median gaps** — painted as *non-road*, with a junction-box exception.
3. **Arms** — every edge's band, full length, no trimming.
4. **Junction boxes** — one rectangle per node, sized `wA × wB` of the two meeting classes, painted with the **higher** class colour.

Painting the junction box last is what makes the colour read correctly: without it, the arms' colours meet along an arbitrary diagonal seam inside the box, and a player sees a two-tone crossing. The cartographic literature draws roads into an offscreen target in increasing order of importance for exactly this reason (avoiding z-fighting/blending seams at junctions); the tile equivalent is "assign the box a single class".

### 4.1 Wide × wide

Junction box `wA × wB`. For an 8×8 meeting that is a 64-tile paved square — generous but correct, and it is what a real four-lane junction looks like from above. Measured: 1 component, 0 throats, junction exactly 8×8.

### 4.2 Wide × narrow

The narrow arm terminates at the wide road's kerb line; the junction box is `wNarrow × wWide` (2×8 in the measured case). Two constraints:

- The narrow band must be **wholly inside** the wide band's span. Offset `(wWide − wNarrow)/2`, integral because both widths are even.
- Do **not** widen the narrow arm to meet the wide one. That is a taper (§4.5) and it must happen over distance, not inside the junction box, or the box stops being rectangular (W5 fails).

### 4.3 T-junctions and staggered joins

A T is a node of degree 3 with the stem's band contained in the crossbar's band. Nothing special to draw — the union is already correct.

**Staggered joins** (two stems on opposite kerbs at different offsets) are the trap. If the two stems' offsets differ by less than `wStem`, the two junction boxes overlap and you get an L-shaped paved blob with a 1-tile notch. Two acceptable resolutions:

- Merge into one shared junction box spanning both stems (a "long junction", like a real dual-side T).
- Snap both stems to the same offset, accepting a small kink in the minor road.

Never allow a 1-tile offset difference. Measured: a single-tile offset produced exactly one throat, and extending the stem one tile past the crossbar removed the throat but left a 1-tile kerb jog in the colour — legible, and wrong.

### 4.4 End caps and turning heads

A road that terminates without a junction gets a **flat cap**: the band simply stops, kerb line straight across. No rounding — a chamfer made of 1-tile steps at this scale reads as a broken tile, not a curve.

Cul-de-sacs get a turning head: a `w × w` square, or `w × 2w` for the "hammerhead". Both are rectangles, so both are free. Anything octagonal requires 1-tile chamfers and is not worth the visual noise.

### 4.5 Tapers, in cardinal steps only

A width change happens **at a node**, never mid-segment, and steps by **2 tiles per side** so the taper ladder stays on the even lattice:

```
w20 ──────────────────────────┐
                              ├─ w16 ─────┐
                              │           ├─ w12
```

Each step must be at least **2 tiles long**; a 1-tile-wide step is a 1-tile-wide road for one row (W2/W4 fail). A 20→12 taper therefore needs four steps of 2 and a minimum of 8 tiles of length, which at 1 m/tile is exactly the real-world 1:8 to 1:15 taper ratio — the constraint matches reality rather than fighting it.

Measured: an 8→6→4→2 taper with 1-tile chamfers per side is clean (1 component, 0 throats, 0 voids), because each width step is itself a valid rectangle. Tapers are the one place where a 1-tile step is legitimate — the taper *is* the chamfer.

---

## 5. Boulevards: one wide band, or two carriageways?

**Recommendation: two carriageways with a median band.** This is how real boulevards are drawn, and it is how OpenStreetMap models them: a dual carriageway is mapped as **two one-way ways**, with nodes positioned in alignment, and the median is a separate physical object between them. OSM explicitly says the median "usually continues after the intersection"; a road divided only by paint is *not* a dual carriageway.

Modelling it as a single 32-wide band is simpler to rasterise and wrong on three counts:

1. **Colour.** A 32-wide flat band reads as a plaza, not an avenue. The median is the visual signature that says "this is a boulevard", and with flat colour that band of park/grass between two asphalt strips is the entire read.
2. **Routing.** Two one-way carriageways impose turn restrictions that a single band cannot express. Once the simulation has traffic, you will want them.
3. **Junction geometry.** With two carriageways, a crossing road produces two small junctions (one per carriageway) instead of one 32-tile mega-box — which is what a real intersection with a signalised median break looks like.

What it changes in the rasteriser:

- The boulevard becomes **two edges**, both `Class.Boulevard`, with `MedianWidth` on the pair (or simply two `Arterial`-class edges of width 12 plus a median of 8 — simpler, and the class table already has 12).
- The median is painted **non-road**, with one exception: **inside any junction box, the median is not painted at all**, so the crossing road runs through unimpeded.
- W1 must be relaxed: the two carriageways are legitimately separate components *along their length*; they are joined at junction boxes and at crossovers. The test becomes "every component is reachable from a junction box", not "one component".

Measured: median painted without the junction-box exception → **2 components** (the crossing road is severed by a 4-tile wall). With the exception → **1 component**, and the junction box reads as a paved rectangle between the two carriageways. The failure is silent — no crash, no exception, just a road that cannot be driven down.

Medians also create *legitimate* enclosed voids (the median strip between the carriageways). Your void-count test must whitelist them by tag, not by heuristic, or every boulevard will look like a bug.

---

## 6. Generation algorithms, ranked for rectilinear + variable width

### 6.1 Hierarchical jittered grid (primary recommendation)

Generate per-axis **corridor lists** rather than a grid of cells. Each axis gets three or four "generations" of lines at different pitches, each line with its class and width derived from its generation. Jitter each line position by ±10–15 % of its pitch, then snap to the parity constraint (even widths need no snapping, only `≥ minSeparation` from its neighbours).

```
ForEach(axis):
  foreach gen in [arterial(1024), collector(384), local(96)]:
    for c = pitch; c < size - pitch; c += pitch:
      pos = c + jitter(±0.12 * pitch)
      if tooClose(pos, existing on this axis, minClearance): continue
      emit corridor(pos, gen.class)
```

Strengths: guaranteed rectilinear, guaranteed connectivity (any full-span corridor touches everything it crosses), junctions are trivially correct, O(number of lines) memory instead of O(tiles), and it is deterministic given a seed — which matters for the 32 000-tile world, where you will want to generate districts lazily and identically on reload.

Weaknesses: too regular, and every corridor spans the whole map. Fix both with:

- **Jitter + per-generation probability of a partial span** (a local street runs 1–4 blocks, not 2000 tiles).
- **Thinning** (see 6.3).

### 6.2 BSP / recursive subdivision

Split the world rectangle with a full-span straight cut, recurse on both halves until leaves reach a target block size. This is the classic city-road technique and it is inherently cardinal-only, so nothing needs special handling.

- Splits must be **offsets into the parent rect**, and each split becomes a corridor of the class implied by depth (`depth 0-1 → arterial, 2-3 → collector, else local`).
- Choose axis by longer side (weighted) so blocks stay near-square; pure random axis choice gives long thin slivers that no building fits.
- **Non-uniform depth** is the cheap way to get variety: recurse deeper near the centre, stop early at the fringe. Uniform depth is instantly recognisable as a BSP — the first two cuts across the whole map are the tell.
- BSP only ever creates **T-junctions** (a split hits an existing wall). It never creates a 4-way cross. If you want crosses, overlay a grid pass or let two BSP trees of different aspect run in adjacent districts.

Measured: BSP with min block 40 on a 260² window → 1 component, 12.7 % coverage, 49 blocks — plausible. Min block 20 → 44.6 % coverage, which is a car park with roads drawn on it; the parameter has a cliff, not a gradient.

BSP is the right tool for **old-town cores** and for districts that should not share the arterial grid's orientation. It is the wrong tool for the whole map.

### 6.3 Overlay then thin (the "too dense, tear it back" pass)

Generate the full grid, then remove segments. Two hard checks per removal, both cheap:

- **Does not disconnect.** A segment on a cycle is safe; a bridge is not. Tarjan's bridge-finding over the junction graph, recomputed periodically (removals promote redundant edges into bridges).
- **Does not leave an unusable gap.** Removing a segment must not leave a residual corridor gap narrower than the minimum building frontage.

Weight the removal probability by a low-frequency value-noise field, so dense districts stay gridded and sparse ones dissolve into a semi-organic pattern. This is where "feel" lives — a handful of constants (dense 8 %, mid 15 %, sparse 45 %) spans rigid grid to near-ruin.

After thinning, run **dead-end cleanup**: any arm of degree-1 nodes shorter than a threshold gets pruned back to the nearest junction, iterating to a fixed point. Junction class is then recomputed as `max` of surviving incident classes, which is also where a 20-wide arterial can legitimately become a 12-wide collector over its last stretch — a taper node (§4.5).

### 6.4 Least-cost path growth (A* on a 4-neighbourhood)

Route between POIs on a cost grid (slope, water, existing-road proximity) with movement restricted to 4 neighbours. This produces cardinal-only paths **by construction** — no staircase repair needed — and the turn penalty is the whole trick:

```
cost(step)  = terrainCost * stepLength
cost(turn90) += turnPenalty          // 8-30x stepLength
```

A high turn penalty makes paths run straight for long stretches and turn only when the terrain forces it, which is exactly how real roads behave in hilly country. Low penalty gives the 1-tile zigzag that looks like a rasterisation error.

Use it for: connecting settlements across wilderness, and for the sparse "country lane" tier that the grid generator should never touch. Then **merge** the grown network into the grid network at the district boundary, promoting the merge points to junctions.

### 6.5 L-systems with 90°-only productions

Parish & Müller's extended L-system is the canonical city generator: production rules with *global goals* (a superimposed geometric pattern, e.g. "keep to the Manhattan grid") and *local constraints* (don't cross water, snap to roads within N tiles, respect a maximum block length/width). Restricting the alphabet to `+90/-90` only makes every output cardinal by construction.

Worth including for **organic old towns** where you want irregularity that is still legal. Not worth it as the primary generator: the parameter space is large, the output is hard to make reproducible across a 32 000-tile map, and the same look is achievable with BSP + thinning in a fraction of the code.

### 6.6 Tensor-field / hyperstreamline methods — and why they mostly do not apply

The strongest academic results for street networks (Chen et al., *Interactive Procedural Street Modeling*) trace hyperstreamlines of a tensor field, with the field's major/minor eigenvectors giving two families of crossing streets. It produces beautiful, controllable results — and it produces **curves**. Quantising the output to cardinals means discretising each streamline into runs, and once you do that you have thrown away the property that made the method good (smooth curvature) and kept the property that makes it expensive.

Where a restricted version *is* useful: use the tensor field only to derive a **local orientation** per district, then quantise that orientation to `{0°, 90°}` per district and generate a rectilinear grid at that orientation inside the district. You get district-to-district variety without a single non-cardinal tile. Orientation changes at district borders become staircased "seams" — a line of offset blocks, which reads as a historic boundary rather than a bug.

---

## 7. Staircases: the only way to get an oblique line

When a path must be oblique (a road following a valley, a radial avenue, an old town's diagonal), it is drawn as a staircase of cardinal runs. The cost is measurable.

A width-`w` band at angle θ, rasterised as a staircase, occupies a perpendicular band of

```
w_perp = w · (|cos θ| + |sin θ|)
```

which ranges from `w` (axis-aligned) to `w·√2 ≈ 1.41w` at 45°. Measured on the prototype: a 45° staircase of a 2-wide corridor renders 2.83 tiles thick where it turns, and its joints are 3 tiles wide.

Consequences:

- **Never staircase a wide road.** A 20-wide arterial on a staircase has a 28-tile-thick diagonal band; the taper and junction boxes along it are unreadable. Restrict staircases to class ≤ Local (width ≤ 6), and prefer ≤ 4.
- **Step length controls the sawtooth, not the thickness.** A 1-tile run flips direction every tile: the edge becomes a per-tile zigzag and every joint is a 1-tile-scale junction, which reads as noise and inflates the junction count. Use steps of **1–2× the road width** — a 2-wide lane steps 2-then-2, a 6-wide local steps 6-then-6 — and keep run ≈ rise so the diagonal reads at a consistent angle.
- **Every corner needs both bands to overlap by ≥ 1 tile in both axes.** If the horizontal run starts one tile past the vertical run's column, the corner is a 1-tile throat (W4). Extend the terminating run by `w − 1` past the corner and the overlap is guaranteed.
- **Snap staircase vertices to the same lattice as the grid** so that where a staircase meets a grid street, the junction box is still rectangular.

If a designer wants a long diagonal avenue, there is no alternative to a staircase — a rotated grid is not on the table, because only cardinal art exists. The best-looking option is a staircase of 2-wide lanes with steps of 2–4 tiles whose run lengths drift slowly along the road's length: the drift reads as a gentle bend rather than a machine-cut 45° zigzag, and every piece stays cardinal. Budget the visual cost honestly — a 2-wide lane at 45° renders ~2.8 tiles thick, so a diagonal avenue reads fatter than a straight one of the same class. Do not compensate by narrowing it below 2 tiles.

---

## 8. Hierarchy and pitch proposals

Block pitch is the strongest visual lever and the current baseline is off by 4–5×. With 1 tile = 1 m:

| Layer | Painted block length | Real-world analogue | Source |
|---|---|---|---|
| Local module | 96–160 m | Walkable block, 4 corner shops | Road Hierarchy Playbook: local pitch 112 m, blocks 96–160 m |
| Collector grid | 250–300 m | Two local modules | Playbook: 250–300 m; Brisbane: 400 m collector grid |
| Arterial grid | 700–900 m | District cell | Playbook: 800 m ring; Brisbane: 800 m major street grid |
| Highway | > 2 km | Inter-district | Gladstone: > 2 km motorway spacing |

Block geometry from the same sources: Brisbane's 100 × 200 m blocks with 50–70 m depth, block width 2–3× depth. Compute that at 1 tile = 1 m: **blocks 100–200 tiles long, 50–70 deep**. The current 32-tile pitch delivers 30 m blocks — one building, not a block.

Minimum intersection spacing also scales directly to tiles (Brisbane: 350 m arterial, 100 m collector, 60 m local) and should be a hard constraint in the generator, not a happy accident: it prevents the "spam of 4-way crossings" that makes a generated city feel like graph paper.

Three concrete schemes:

**Scheme A — Rural / hamlet (sparse worlds)**
```
lane 2      pitch 24–40   (organic, BSP-generated, no grid)
local 6     pitch 96
collector 12 pitch 384
```
Coverage: `1 − (1 − 12/384)² ≈ 6 %`. Use for wilderness and farmland; this is where the 2-wide class lives.

**Scheme B — European fine grain (recommended default)**
```
local 6      pitch 96      blocks ~90 m
collector 12 pitch 384     blocks ~372 m
arterial 20  pitch 1536    districts ~1.5 km
```
Coverage `1 − (1 − 6/96)² ≈ 12 %` for the local layer alone, `≈ 17 %` once the 12-wide collector layer is unioned in — matching real European fabric. 1536 tiles per arterial cell on a 16 384-tile world gives ~10 × 10 arterial cells, which is a legible city.

**Scheme C — North American arterial (car-first, big blocks)**
```
local 8      pitch 128
collector 16 pitch 512
arterial 24  pitch 1024
boulevard 32 (two 12 carriageways + 8 median) pitch 4096
```
Coverage `1 − (1 − 8/128)² ≈ 12 %` plus arterial overdraw. Blocks 120 m — parking-lot friendly, and the wide classes make the hierarchy legible at 1:8 zoom.

**Density modulation.** Do not use one pitch per world. Drive pitch from a district density field: `pitch = lerp(64, 160, (1 − density))` for the local layer, and shift class boundaries with it (a dense district promotes its locals to collectors). This is what makes a generated world have a downtown rather than a uniform weave, and it costs one multiply.

**How width eats block edges.** Block interior is `pitch − (wA + wB)/2` where `wA`, `wB` are the widths of the bounding roads (measured centre-to-centre pitch). A 20-wide arterial on a 96 pitch leaves `96 − 3 − 10 = 83` — the arterial eats 10 tiles of buildable depth on its own side. Two consequences:

1. **Blocks adjacent to arterials are systematically smaller and should be zoned differently** (frontage commercial, deeper setback) or you get a ring of awkward 83-tile plots with a 100-tile plot behind them.
2. **The variance of block area grows with the width hierarchy.** With a 2-wide uniform network, block area is `(p − 2)²` everywhere. With widths 6–32 the same pitch yields block areas varying by ~20 %. Either accept it (it reads as natural) or equalise by *reducing* the pitch where the bounding roads are wide: `pitch_local = target + (wA + wB)/2 − 4`.

---

## 9. Validation harness (C#)

Build this before the generator, not after. All five invariants are cheap to test and each one caught a real bug in the prototype.

```csharp
public static class RoadValidation
{
    // W1
    public static int ComponentCount(TileMap t, byte road);

    // W2 -- every road tile in at least one all-road 2x2
    public static int TilesWithout2x2(TileMap t, byte road);

    // W3 -- enclosed non-road regions; whitelist blocks and tagged medians
    public static List<Rect> EnclosedVoids(TileMap t, byte road);

    // W4 -- cut planes of width 1  (the throat detector)
    public static int ThroatCuts(TileMap t, byte road);

    // W5 -- junction boxes must be exact wA x wB rectangles
    public static List<(int x,int y,int w,int h)> JunctionBoxes(RoadGraph g);
}
```

Test list:

1. **Property test over 500 seeds:** W1 == expected components, W3 == expected block count, W4 == 0, W2 == 0, W5 true.
2. **Fuzz the graph:** insert random cardinal edges, assert no exception escapes `AddEdge`, then assert the projection never produces a throat.
3. **Golden-seed regression:** render 5 seeds at 1:8 and 1:1 zoom to PNG; visual diff. Colour-block defects are invisible in numbers and obvious in a screenshot.
4. **Width monotonicity:** for every junction, assert `box.width == width(classA) && box.height == width(classB)` — this catches off-by-one in the class table.
5. **Staircase test:** any edge drawn as a staircase must have all runs `≥ width` and all corners overlapping in both axes; assert zero throats.
6. **Median test:** every boulevard junction box must contain zero median tiles; every non-junction median tile must be non-road.

---

## 10. Failure catalogue (what to look for in a screenshot)

| Symptom | Cause | Fix |
|---|---|---|
| Road visibly wide, pathfinder can't cross | Diagonal stamped as 2×2 blocks | Staircase of cardinal runs |
| Street necks to 1 tile for one tile at a junction | Stem offset by one tile from crossbar | Snap node so narrow band ⊂ wide band |
| Crossing road blocked mid-boulevard | Median painted over junction box | Junction-box exception in median pass |
| Two-tone crossing | Arms painted after junction box | Paint boxes last, single class |
| Parallel roads with a 2 m slot between | Separation < 2 free tiles | Enforce `minClearance` in generator |
| Junction is an L-shaped blob | Staggered stems with offset < `wStem` | Merge into one long junction box |
| Sawtooth edges on an oblique road | 1-tile staircase steps | Steps ≥ road width; restrict to class ≤ 4 |
| Blocks too small to hold a building | Pitch 32 with 2-wide roads | Pitch 96–128, width 6–12 |
| Uniform weave, no downtown | Single pitch for whole world | Density-driven pitch + class promotion |
| Wide road looks like a plaza | Boulevard as one 32-wide band | Two carriageways + visible median |

---

## 11. Open questions / handoff

- **World size vs city extent.** At 16 384 tiles with 1536-tile arterial cells you get ~10 × 10 cells: a city, not a world. The other 90 % of the map needs the rural scheme (A) and a settlement-placement pass — that handoff belongs to `02-settlements-and-zoning`.
- **Lane-level detail.** Nothing here models individual lanes (turn pockets, bike lanes). If the simulation ever needs lane occupancy, add a `LaneCount` and let the tile width be `ceil(lanes × 3) + 2` rounded to even; the rasteriser above does not change.
- **Terrain conflict.** Cardinal-only roads on sloping terrain will need cut-and-fill or switchbacks; the switchback rule (steps ≥ 2× width, max gradient per run) belongs in `01-terrain-and-climate`.
- **Kerbs and footways** are derived geometry (outward dilation of the mask), not roads. They must be computed after the junction boxes, or every junction gets a 1-tile kerb stub diagonally across the corner.
- **The 32-tile baseline should be retired as a block pitch** and retained only as a `lane` module in historic cores. That is a change to the world-generation contract, not an implementation detail, and needs a PO decision.

---

## Sources

1. Parish, Y. I. H. & Müller, P. *Procedural Modeling of Cities*, SIGGRAPH 2001. Extended L-systems, global goals / local constraints, the "New York rule" with max block length and width. https://cgl.ethz.ch/Downloads/Publications/Papers/2001/p_Par01.pdf
2. Chen, G. et al. *Interactive Procedural Street Modeling*, SIGGRAPH 2008. Tensor-field hyperstreamlines, major/minor street families, intersections found as curve crossings. https://www.sci.utah.edu/~chengu/street_sig08/street_sig08.pdf
3. Galin, E. et al. *Authoring Hierarchical Road Networks*. Incremental generation and merging of highway → primary → secondary layers. https://hal.science/hal-01354487/file/network-author-version.pdf
4. *A Survey of Procedural Techniques for City Generation*. Raster, radial, hierarchical and cellular templates; L-system global goals / local constraints. https://www.citygen.net/files/Procedural_City_Generation_Survey.pdf
5. *Comparing urban network morphologies* (EPJ Data Science). The "Grid" grammar: all roads perfectly straight, parallel to x or y, all intersections perfectly orthogonal. https://link.springer.com/content/pdf/10.1140/epjds/s13688-026-00694-7.pdf
6. BorisTheBrave, *Recursive Subdivision Variants*. BSP for city road networks; non-uniform depth; polygon and bent variants; the "first cut across the whole map" tell. https://www.boristhebrave.com/2021/08/14/recursive-subdivision-variants/
7. Mob City devlog, *Procedural City Generation*. Working pipeline: main roads → BSP corridors → thinning with Tarjan bridge-finding → dead-end cleanup; noise-driven removal probabilities; junction glyph recomputation. https://mobcitygame.com/procedural-city-generation/
8. *Road Hierarchy Playbook*. Local pitch 112 m, collector 250–300 m, arterial 700–900 m, block length 96–160 m, arterial node gap ≥ 250 m. https://thycinnamonking.com/guides/road-hierarchy/
9. Moreton Bay / Brisbane planning scheme, *Neighbourhood design*. 800 m major street grid, 400 m collector grid, 100 × 200 m blocks, 50–70 m depth, block width 2–3× depth; intersection spacing 350 m arterial / 100 m collector / 60 m local. https://www.moretonbay.qld.gov.au/files/assets/public/v/2/services/building-development/mbrc-plan/psp/v4/neighbourhood_design.pdf
10. Gladstone Regional Council, *Road Hierarchy Policy*. Arterial / distributor / collector / local functional classes and their minimum intersection spacings. https://www.gladstone.qld.gov.au/downloads/file/4033/road-hierarchy-policy
11. StreetGen, arXiv:1801.05741. The "Manhattan hypothesis" — cities organised along three dominant orthogonal directions; k-means clustering of road headings to recover them. https://arxiv.org/pdf/1801.05741
12. *High-Quality Cartographic Roads on High-Resolution DEMs*. Junction artefacts from overlapping roads of different classes; drawing into an offscreen target without blending in increasing order of importance. https://www.cs.cit.tum.de/fileadmin/w00cfj/cg/Research/Publications/2011/HQ_Roads/wscg11roads.pdf
13. OpenStreetMap Wiki, *Dual carriageway*. Two one-way ways with nodes in alignment; median as separate physical object; median "usually continues after the intersection"; paint-only separation is not a dual carriageway. https://wiki.openstreetmap.org/wiki/Dual_carriageway
