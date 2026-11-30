# 06 · Coloured Tile Style — making a flat-colour map read as a place

> **PO RULING 2026-11-30 — there is NO colour budget.** The only colour rule is **one tile = one colour**.
> Read every "≤ 8 fills", "≤ 6 per viewport", "8-colour art budget" statement in this document as **withdrawn**:
> the palette may be as rich as the world needs (dozens of families, per-block variants, 50+ fills if that is what
> the ground wants). What survives is **structure, not arithmetic** — hue families, one lightness ladder, contrast
> distributed rather than flat, and separation where classes are semantically confusable. Those were always the
> reason flat colour reads as a place; the caps were a guess about art cost that no longer applies.

**Scope.** GeneLife's map is flat colour only: 1 tile = 1 m, no textures, no outlines, no shading, no props. It is viewed at ~12 px/tile (street) and at <2 px/tile (world). Colour carries 100% of the meaning. This document collects what cartography, perception science and small-palette game art know about making that constraint produce a *place* rather than a spreadsheet, and turns it into rules that can be implemented as a palette generator.

**The question is not "which colours?" but "what structure do the colours have?"** A spreadsheet is a set of categories that are all equally important, equally saturated, equally spaced and mutually unrelated. A place is a few large quiet masses, a small number of loud lines, and a continuous gradient of material between them. Everything below is a way of buying that structure with hue and lightness alone.

---

## TL;DR — the ten rules

1. **Two axes, not one list.** Hue = *what kind of ground* (family). Lightness = *how much of it / how extreme* (position in the ladder). Never assign a hue per tile type and stop.
2. **One shared lightness ladder.** Every family is sampled from the same L scale (e.g. 0.30 → 0.95), so any two tiles from different families still relate. Families *converge at the extremes* (all peaks go pale, all deep water goes dark) the way real terrain does.
3. **Five to seven top-level families, maximum.** Warm-humid green, cold-humid green, dry/khaki, rock/neutral, water, snow/ice — plus built-up as a *composite*, not a swatch.
4. **Hold chroma roughly constant** across families (terrain C ≈ 0.05–0.09 in OKLCH, i.e. muted). Loud chroma lives only on water, roads and things the player must act on.
5. **Contrast is budgeted, not distributed.** Infrastructure ≫ water > terrain families > variants inside a family. Equal contrast everywhere *is* the spreadsheet look.
6. **Order hues along a natural continuum** (blue → teal → green → yellow-green → khaki → tan → warm grey), so a biome boundary is a short step in hue, not a political border.
7. **Design at the smallest scale first.** Pick 6 colours that survive at 1 px, *then* subdivide each into material variants.
8. **Between-family contrast ≥ 3× within-family spread.** That ratio is what makes downsampling produce clean regions instead of mud.
9. **Per-tile variation is free in hue now, but it still has to survive downsampling.** With no palette cap you may vary hue per tile; what you may *not* do is vary it so finely that it averages to mud below 2 px/tile. The attenuation rule below ~6 px/tile stays as a rendering-quality rule, not as a colour limit.
10. **Verify in greyscale, in deuteranopia, and after 8× box-downsampling.** If it fails any of the three, it is decoration, not information.

---

## 1. The failure mode, measured

The "spreadsheet of arbitrary hues" look has a measurable signature. A typical naive implementation is *n* categories placed evenly around a hue wheel at a single lightness and chroma. Build one — twelve hues at 30° spacing, Oklch L = 0.60, C = 0.10 — and measure it:

| Metric | Naive 12-hue wheel | Designed 6-class palette (§4) |
|---|---|---|
| Hexes | `#b1667e #b4685c #ac713e #977d30 #798940 #519160 #239382 #1590a1 #4188b6 #697dbc #8972b3 #a26a9d` | `#17517a #467553 #7a915f #b8ae87 #2c2d33 #ebeff2` |
| Greyscale relative luminance | **0.467 – 0.503** (a 3.6-point band — one flat tone) | **0.179 – 0.935** (six even steps) |
| Min. pairwise ΔE (normal vision) | 5.2 | 11.0 |
| Min. pairwise ΔE (deuteranopia / protanopia) | **2.0** — 15 of 66 pairs below 8 | 11.2 |
| Max pairwise ΔE | 20.0 | 65.0 |

Two things fall out of that table, and they are the whole argument:

- **A hue wheel has no value structure.** Squint at it, print it greyscale, or look at it from across the room and it collapses to a single mid-grey field. Value is what gives a picture its bones; hue only decorates the bones. Cartographers and painters both say the same thing in different words: *colour attracts the eye, value gives the structure.*
- **A hue wheel has no hierarchy.** Every pair is roughly equally different (median 14, max 20), so nothing is more important than anything else. That is precisely what a spreadsheet is: uniform weight per cell.

A third signature is not in the table: **the hue of each category is unrelated to its neighbours in the world**. Every boundary between two classes is therefore a hard category edge — the visual grammar of a choropleth or a political map, not of land. Real landscapes change by degrees; the palette has to be able to express degrees.

---

## 2. What cartography already solved (and where it went wrong)

### 2.1 Hypsometric tints: the original one-axis palette

Elevation colouring ("hypsometric tints") has been the standard for 150 years, and its structure is exactly the two-axis model this document recommends: **one continuous ramp, applied everywhere, with hue change subordinated to a monotone lightness change.** Imhof's scheme ran green → yellow-green → yellow → red-brown → white from lowlands to peaks; his advice was that tints should "progress evenly from dark lowlands to light highlands" and, later, that hard steps should be replaced by smooth blends.

The important part for GeneLife is *why* it works: because a single ordered ramp is applied to every region, two places that are adjacent in the world are always adjacent in the palette. There is no "category border" anywhere on such a map — only a gradient. That is the property that makes it read as terrain.

### 2.2 The anti-pattern has a name: spectral tints

The mid-19th-century *polychromatic* or *spectral* tint maps assigned unrelated hues to elevation bands — one famous 1857 map used blue for a middle elevation. Imhof's verdict: with such schemes "the continuity of the terrain is lost, and the combination with other map features is difficult." Patterson and Jenny liken the effect to "the diverging rainbow colours used today by computer-generated visualizations."

That is the exact failure GeneLife is trying to avoid, described by cartographers 170 years ago. Note the second half of Imhof's complaint: *combination with other map features becomes difficult*. Arbitrary hue sets don't just look wrong, they stop layering — you cannot put roads, water or a settlement on top of a rainbow without it turning to noise. Since GeneLife's whole map is one layer of meaning stacked on generation data, this matters directly.

### 2.3 Cross-blended tints: hue = environment, value = elevation

Patterson & Jenny's 2009 fix is the most useful single reference for GeneLife. Instead of one global ramp, they used **four environment classes** — warm humid, cold humid, arid, polar — each with its own lowland colour, all sharing a common elevation ramp that converges to white at altitude:

| Environment | Sea-level colour | L\* (Oklch) | C | Notes |
|---|---|---|---|---|
| Arid | `#a0988d` | 68.3 | 0.018 | khaki-brown, no green at all |
| Warm humid | `#72a48d` | 67.6 | 0.064 | rich yellow-green |
| Cold humid | `#789f98` | 67.2 | 0.044 | blue-green |
| Polar | `#95a9c4` | 72.9 | 0.045 | blue-grey, never green |

Three lessons, all directly transferable:

1. **Four was a deliberate cap.** "Limiting the environmental regions to only four … was a deliberate decision to avoid unnecessary complexity." They were mapping the entire planet.
2. **The families sit in a 6-point L\* band and below C 0.065.** Real ground colour, as drawn by the world's best cartographers, is *much* more muted and much closer in value than a programmer's instinct suggests. The discrimination is carried by hue and temperature, not by contrast. That is what "credible" looks like numerically.
3. **Families converge at the extremes.** At 4,000 m and above all four classes share the same near-white; below sea level they all darken. Convergence is what stops a multi-family palette from reading as a patchwork — the map agrees with itself at its extremes.

They also document *why* they bothered: readers systematically misread elevation colour as vegetation. Green lowlands on the Persian Gulf made a desert look lush. The fix was not to fight the association but to use it. **Players will impose real-world semantics on hue whether the designer intends it or not; the only winning move is to honour the convention.** Green = vegetated, blue = water, tan = dry, grey = built/rock, white = cold. Never invert these for aesthetics.

### 2.4 Land-use convention as it exists in the wild

Google Maps' 2023 refresh is a useful modern calibration because it is optimised for exactly our problem (a flat, dense, zoomable map with no texture):

| Layer | Hex | L\* | C |
|---|---|---|---|
| Land | `#f4efe3` | 95.3 | 0.017 |
| Park / vegetation | `#c1efda` | 91.4 | 0.055 |
| Water | `#7bd4e9` | 82.2 | 0.090 |

Park versus land is a **4-point L\* difference**. It works because the areas are large, the shapes are meaningful, and nothing else competes. Meanwhile water is the only high-chroma element on the canvas, and roads/buildings are darker derivatives of the land tone rather than new hues.

The transferable rule: **not every meaning needs its own hue; most meanings need a small step inside a shared neutral, and only the load-bearing ones get chroma.** Google spends its hue budget on water and on nothing else.

---

## 3. What human vision actually allows at 1–2 pixels

This is where a flat-tile palette differs from a printed map, and where most of the concrete numbers come from.

### 3.1 Colour resolution is roughly a quarter of luminance resolution

Chromatic acuity (the finest pattern resolvable *by hue alone*) is about **11–12 cycles/degree**; luminance acuity is around **40–50 cycles/degree** (Mullen 1985 and the long line of work after it). Colour vision is tuned for large fields; fine detail is carried by the achromatic channel. Two consequences, both important:

- **At street zoom (12 px/tile) a single tile is comfortably resolvable in colour.** At a typical 60 px/degree desktop viewing distance, one 12 px tile subtends ~0.2°, i.e. ~5 cycles/degree — well inside the chromatic limit. Hue is usable here.
- **At world zoom (<2 px/tile) it is not.** A one-tile alternation at 2 px/tile is a 4 px period ≈ 15 cycles/degree, *above* the chromatic limit but *well below* the luminance limit. Which means: **per-tile hue differences vanish into an average, while per-tile lightness differences survive as visible speckle.** Hue variation at world zoom is wasted money; lightness variation at world zoom is noise. This single asymmetry drives the whole per-tile-shade-variation rule in §6.

### 3.2 Assimilation: small areas blend, large areas contrast

The Bezold / von Bezold effect: *large adjacent areas are compared and pushed apart (simultaneous contrast); fine interspersed areas are blended and pulled together (chromatic assimilation).* A colour surrounded by thin lines of another colour moves toward that colour.

At tile scale this is not a subtlety, it is the renderer's behaviour: a 1-tile-wide strip of anything (a path, a river, a hedge) will be perceptually swallowed by its surroundings unless its lightness differs enough to survive assimilation. **Narrow features must be separated by value, not by hue.** This is why "the river is blue and the grass is green" fails at 1 tile wide — mid-blue and mid-green have similar luminance and will average into a greyish smear when viewed from a distance or on a small screen.

### 3.3 Colour-vision deficiency sets a hard floor

Red-green deficiency affects ~8% of males and ~0.5% of females; tritanopia ~0.01%. Under deuteranopia and protanopia the red-green axis collapses and what remains is **lightness** and the **blue-yellow axis**. Practical rules:

- If two classes can touch, they must differ in **L\*** — not merely in hue. Lightness survives every red-green deficiency.
- Blue↔orange / blue↔yellow is the most robust hue pair; red↔green at equal lightness is the least.
- Green vs grey, green vs brown, light-green vs yellow are the classic collapses — and they are exactly the pairs a terrain palette wants to put next to each other.
- Test the actual rendered map under simulated deuteranopia and protanopia, not just the swatch list, because adjacency is what fails.

In the naive hue-wheel control above, 15 of 66 pairs fall below a ΔE of 8 under deuteranopia. A palette can look delightful and still be, for one player in twelve, a uniform field.

---

## 4. A palette architecture that produces places

### 4.1 The three-level tree

```
Region class (6, world-view readable)
 └── Family (1 per class, fixed hue + fixed chroma)
      └── Material variant (3–5, small lightness steps inside the family)
```

Authoring order is **top-down**. Bottom-up ("list every tile type, give each a colour") is what produces spreadsheets; it optimises local distinguishability and destroys global structure. Top-down guarantees that the six things the player must recognise at world view are the six things that were designed first.

### 4.2 The shared ladder

Pick one lightness scale and stick to it. A workable one for a game map, expressed in Oklch:

| Slot | L\* | Typical occupant |
|---|---|---|
| 1 | 0.30 | dark rock / basalt / cliffs |
| 2 | 0.42 | deep water, dense forest shadow-mass |
| 3 | 0.52 | forest, dense vegetation |
| 4 | 0.63 | grass, arable, meadow |
| 5 | 0.75 | dry grass, steppe, bare soil |
| 6 | 0.85 | sand, pale rock, built-up |
| 7 | 0.95 | snow, ice, salt flat |

Six to seven slots, ~0.10–0.13 apart. Two properties matter:

- **Any two classes on different slots are separable by lightness alone**, so the map survives greyscale and CVD.
- **The ladder is the map's value structure.** A world generated from this palette automatically has a dark mass (water, forest), a mid mass (grass, fields) and a light mass (mountains, snow) — i.e. it passes the thumbnail test that painters use to check whether a composition has bones at all.

Direction of the ladder is a real choice. Imhof put light on the peaks; some 20th-century schemes put light in the lowlands (it makes labels and roads easier to read). For GeneLife the useful convention is **light = high and cold, dark = low and wet**, because it matches snow-on-mountains and because a dark water network on a lighter land base is the single most legible macro-structure a world map can have.

### 4.3 The chroma band

Hold chroma within a narrow band across terrain families — around **C = 0.05–0.09** — and allow only water and infrastructure above it. Equal chroma is what makes colours of different hue feel like they belong to one material world rather than to a legend. In Oklch, equal C means equal *apparent* colourfulness regardless of hue; in HSV/HSL it does not, which is why palettes authored in HSV come out with a shouting yellow next to a sulking blue.

Everything in the Natural Earth and Google references above sits at C ≤ 0.09. Saturation is the loudest tell of "infographic".

### 4.4 Ordered hue, not spaced hue

Place families along a natural continuum and never jump:

```
water 244° → cold-humid 200° → temperate green 150° → grass 128° → dry 96° → sand 80° → rock 60–275° → snow 240°
```

Two effects. First, a boundary between vegetation and steppe is a *short* hue step, so it reads as a gradient in nature rather than a border between countries. Second, transitions generated by noise or blending automatically land on plausible intermediate colours, because the space between two adjacent families is itself a plausible material.

This is the cheapest single change that stops a map looking like a spreadsheet: it removes the arbitrary hue jumps that the eye reads as "category" rather than "ground".

### 4.5 Contrast budget

Decide, in advance, how much perceptual distance each *kind* of distinction is allowed. Measured in Oklab ΔE×100:

| Distinction | Target ΔE | Why |
|---|---|---|
| Infrastructure (road/rail/wall) vs ground | 40–65 | Must read at 1 tile wide, at every zoom; these are the lines the player navigates by |
| Water vs land | 15–30 | The strongest natural boundary; also the strongest CVD-safe contrast |
| Between region classes | 11–20 | Enough to be unambiguous, not enough to look like a chart |
| Between material variants in one family | 5–9 | Should read as "same stuff, slightly different", never as a new class |
| Per-tile noise | ≤ 3 L\* | Texture, not information |

The numbers are less important than the *shape* of the distribution: a wide top and a narrow bottom. A palette where every distinction is 15 is a spreadsheet; a palette with 60/25/15/6 is a landscape.

### 4.6 Not everything gets a colour: composites and rarity

Two escape hatches that avoid adding a hue:

- **Composite classes.** A town is not a colour, it is *a texture made of flat tiles* — a grid of pale blocks separated by darker street tiles. At street zoom it reads as a settlement because of its repetition and regularity; at world zoom it averages to a pale grey blob that is distinct from field and forest. Its "colour" is therefore a *mean* you design for, not a swatch you paint. This is the honest way to satisfy "flat colours only" while still getting a built-up area.
- **Rarity as a cue.** A class that occupies 0.5% of the map and only ever appears next to snow does not need the same ΔE budget as grass. Rare classes can afford to sit closer to their neighbours; common classes cannot. Allocate contrast by area, not by count of classes.

---

## 5. Worked example (measured, not asserted)

Six region classes, authored top-down, sampled from the shared ladder, chroma held inside the band:

| Class | Hex | L\* | C | H | Greyscale luminance |
|---|---|---|---|---|---|
| Deep water | `#17517a` | 42 | 0.090 | 244 | 0.281 |
| Forest | `#467553` | 52 | 0.075 | 152 | 0.411 |
| Grass / arable | `#7a915f` | 62.5 | 0.075 | 128 | 0.535 |
| Dry grass / steppe | `#b8ae87` | 75 | 0.055 | 96 | 0.681 |
| Rock / cliff | `#2c2d33` | 30 | 0.010 | 275 | 0.179 |
| Snow / ice | `#ebeff2` | 95 | 0.006 | 240 | 0.935 |

Measured properties of this set: **min pairwise ΔE 11.0** (normal), **11.2** (worst of deuteranopia/protanopia), max 65.0, greyscale staircase 0.18 → 0.94 with roughly even 0.11–0.15 steps. Every class is separable without hue, which means the palette also works for a player who is colour-blind, on a bad monitor, or looking at a 40 px thumbnail of their world.

Material variants, deliberately close (ΔE 5–9) so they read as texture rather than as new categories:

| Family | Variants | ΔE to base |
|---|---|---|
| Water | `#0e375c` deep · `#17517a` base · `#2e728d` shallow | 7.1 / 12.2 |
| Forest | `#426f4c` dense · `#5d7f59` open | 6.1 |
| Grass | `#7b935e` meadow · `#949f69` field | 5.2 |
| Dry | `#b5ab84` steppe · `#d2c2a4` sand | 8.1 |
| Rock | `#6e717b` rock · `#80838b` scree | 6.0 |
| Snow | `#ebeff2` snow · `#ccd6da` ice | 8.0 |

This set is a starting point, not a final art direction. Two honest caveats from building it:

- **Grey has no hue home.** Rock and built-up both want to be low-chroma, and low-chroma colours can only be separated by lightness. Any attempt to give rock a "mountain" hue put it within ΔE 9 of grass under deuteranopia. The resolution is to let grey take the *dark* slot (cliffs) and treat pale grey as a composite (town) rather than a class — i.e. use the escape hatches in §4.6 rather than inventing more swatches.
- **The tightest pair is always the pair that actually touches in the world.** Grass and dry grass are adjacent over thousands of tiles in any semi-arid world; they are also the closest pair on the ladder. That is unavoidable, and it is fine, because their *shapes* differ strongly (rectilinear fields vs organic blobs). See §5.1.

### 5.1 Spend contrast where shape doesn't help

Colour is not the only carrier in practice, even when it is the only carrier of *category*. Region shape, size and position do free work:

- Rectangular, repetitive, aligned → farmland, plots, city blocks.
- Dendritic, branching, one-tile wide → water.
- Blobby, fractal-edged, large → forest or natural vegetation.
- Linear and regular connecting nodes → roads.

So the palette does not need maximum separation everywhere. **Allocate hue/value contrast in inverse proportion to how distinctive the shapes are.** Two classes with identical shapes (meadow vs steppe) need the full ΔE budget; two classes with unmistakable shapes (river vs field) can afford to be closer.

---

## 6. Scale behaviour: 12 px and <2 px are two different design problems

The same palette has to satisfy two audiences at once. It can, but only if the *within-family spread is small relative to the between-family spacing*.

Let σ_L be the standard deviation of lightness inside a region and Δ_L the lightness gap to the neighbouring region. Downsampling averages tiles; if σ_L ≪ Δ_L the aggregate converges cleanly on the family colour and the map reads as clean regions with crisp edges. If σ_L approaches Δ_L the aggregate is mud and the world view looks like it has been rained on.

**Rule of thumb: Δ_L ≥ 3σ_L.** With the ladder above (Δ_L ≈ 0.10–0.13) that permits σ_L up to ~0.03 — which is exactly the ±3 L\* variation budget.

Second-order effects at world zoom:

- **Boundaries are the only structure left.** At <2 px/tile a 1-tile boundary becomes a 1–2 px transition band. Long smooth boundaries read as coastlines and forest edges (good); highly crenellated boundaries read as dither noise (bad). If the generator produces fractal edges at tile frequency, low-pass the *classification* (majority filter over 3×3) before colouring, so the boundary is smooth at the scale at which it will be viewed.
- **Minimum feature size.** Anything narrower than ~4 px at world zoom is invisible; either drop it or let it merge. A 2-tile-wide stream through farmland should blend into the field at world zoom and only appear at street zoom — which happens automatically if its colour is a close variant rather than a saturated blue.
- **Aliasing and shimmer.** Per-tile lightness noise at ~15–30 cycles/degree sits right in the band where the eye is most sensitive and where sub-pixel movement (panning) produces crawling. That is why the variation must fade out below ~6 px/tile (§7).

### 6.1 Zoom-dependent palette behaviour

Zoom behaves like distance in a landscape painting: far away you see masses, close up you see material. Two concrete mechanisms, both cheap:

1. **Attenuate variation with zoom.** Amplitude × `smoothstep(4px, 10px, pixelsPerTile)`. Below 4 px/tile the ground is flat family colour; above 10 px/tile it has full grain.
2. **Do not scale contrast.** Resist the urge to "boost contrast when zoomed out". The region classes are already 11–20 ΔE apart, which is the right amount at every scale; boosting turns the world view into a political map.

---

## 7. The per-tile shade variation

The current renderer adds "a subtle per-tile shade variation". This is the right instinct and the single highest-risk element in the whole look, because at world zoom it is the difference between "natural ground" and "TV static".

What the variation is for: flat colour at 12 px/tile looks like plastic. Real ground has low-amplitude, spatially correlated variation — soil patches, moisture, trampling, leaf litter. The goal is that a field of grass at street level reads as *a field* rather than *a swatch*.

Rules:

1. **Vary lightness only, never hue.** Hue jitter at tile scale (a) is invisible below ~4 px/tile except as mud, (b) breaks the family-mean property that makes downsampling work, and (c) at street zoom produces the "confetti" look. A ±3 L\* lightness change on grass moves `#798f5e` to `#708655`–`#829866`: visible as texture, still unmistakably one material.
2. **Keep it small.** ±2 to ±3 L\* (≈ ±5–8 sRGB steps). Above ±4 L\* tiles start reading as two different classes and the region classes lose their meaning.
3. **Keep it zero-mean.** Symmetric around the family colour so the downsampled average is exactly the authored colour. A one-sided jitter (always lighter) silently shifts every region and breaks the ladder.
4. **Make it spatially correlated, not per-tile random.** White noise per tile is the worst case for aliasing: it has energy at exactly the frequencies the eye resolves best and where downsampling folds. Use 2–3 octaves of value noise at **30–150 tile wavelength** for the "place" layer (patchiness that survives all zooms) and, if you want grain, a per-tile layer at ±1 L\* that is faded out with zoom.
5. **Attenuate with zoom** (§6.1). Below ~6 px/tile, per-tile noise contributes nothing but shimmer.
6. **Consider making it semantic.** Sampling the variation from the same noise field used by the terrain generator (moisture, fertility, slope) costs nothing and turns noise into information: wet hollows slightly darker, ridges slightly lighter, disturbed ground near settlements slightly warmer. Even at 100% aesthetic intent this reads as "land that has been shaped by something" — which is most of what "credible place" means.
7. **No dithering at world zoom.** Ordered dithering between two ramp colours is a legitimate way to fake a third tone on a static large surface, but with a panning camera at <2 px/tile it shimmers. If a transition needs softening, generate a genuine intermediate material tile instead.

---

## 8. Do / don't

| Do | Don't |
|---|---|
| Hue = family, lightness = position in a shared ladder | One hue per tile type at one lightness |
| 5–7 top-level classes, subdivided into variants | 20 equally distinct classes |
| Muted chroma (C 0.05–0.09) across terrain | Saturated primaries; saturation as decoration |
| Ordered hues along a natural continuum | Evenly spaced hues around the wheel |
| Let one class be genuinely dark and one genuinely pale | Everything at mid value "so it's fair" |
| Spend contrast on roads, water, and what the player acts on | Equal contrast for equal cell counts |
| Honour green = vegetation, blue = water, tan = dry, grey = built | Inventing semantics players will misread |
| Verify in greyscale, deuteranopia, and at 8× downsample | Verify on the swatch sheet at 100% |
| Let shape and rarity carry part of the meaning | Making colour carry everything and then adding more colours |

---

## 9. Acceptance tests

Run these on a rendered world, not on a palette strip. Each is cheap and each catches a different class of failure.

1. **Greyscale test.** Desaturate a street-zoom tile and a world-zoom tile. Every class that can be adjacent must differ by ≥ 0.08 relative luminance, and the map must still show three masses (dark water/forest, mid land, light peaks).
2. **Squint / thumbnail test.** Downscale the world to 200 px wide. If it reads as static rather than as continents, the variation amplitude or the boundary roughness is wrong — not the hue choice.
3. **One-second glance test.** A still frame, no legend: can you name the terrain in three named places? Mini Metro's legibility bar is "reads without a tooltip, from a still frame".
4. **CVD test.** Simulate deuteranopia and protanopia on screenshots (not swatches) and check every adjacent pair. Pay special attention to green/grey, grass/dry, forest/rock.
5. **8× box-downsample test.** Average each 8×8 block of tiles and check that each region's mean is within ~1 ΔE of its authored colour, and that region means remain ≥ 10 ΔE apart. This is the formal version of "the palette survives zoom-out".
6. **Boundary-length test.** Measure the perimeter/area ratio of coloured regions at world zoom. Very high ratios mean the generator is producing tile-scale crenellation that will look like noise; low-pass and retest.
7. **Pan shimmer test.** Pan at world zoom at normal speed and watch for crawling speckle. If present, the per-tile noise layer is not being attenuated.
8. **Ten-colour test.** Count the distinct colours visible in one screen at world zoom. More than ~8 means the hierarchy has failed, regardless of how nice the colours are.

---

## 10. Integration with the rest of the pipeline

- **01-terrain-and-climate** supplies the classification. The palette should be a pure function `classify(climate, elevation, moisture, landcover) → (family, variantIndex)`, with `family` quantised to 5–7 values. If the climate model emits thirty biome names, the palette needs a many-to-one collapse — thirty biomes is a data model, not a map.
- **Elevation must not create new hues.** Let elevation modulate only the *variant index* inside a family (the cross-blended-tint structure in §2.3). This is what keeps mountains looking like mountains rather than like a different planet.
- **04-minecraft-style-pipeline** can hold the palette as data (family → base colour, variant offsets, noise parameters) so the look can be retuned without touching generation.
- **03-roads-rectilinear** owns the high-contrast layer. Agree the budget: roads must be 40+ ΔE from any ground they cross, which almost certainly means near-neutral greys that are much darker or lighter than *every* terrain family — the one place in the palette where extreme values are mandatory.
- **Determinism.** Variation must be a pure hash of (x, y, seed), never of render order or camera state, or the same world will look different on two machines.

---

## 11. Open questions

- Does the world view actually get a *selected* level of detail (a precomputed coarse tile layer), or does the renderer simply draw 2 px tiles? A precomputed layer is the place to apply the majority filter, the mean-colour guarantee and the noise attenuation in one pass, and would make most of §6 free.
- How much of the map is water? A world that is 60% ocean spends most of its palette on one hue; the ladder should be re-tuned after the first real generation run rather than before.
- Night/seasonal lighting, if it ever exists, must be a *multiplicative* tint on the whole palette (which preserves relative order) and not a per-class shift.
- Colour-vision mode: a second palette (blue/orange remap of the green/tan families) is more robust than relying on lightness alone for the grass/dry pair, which is the one place where the value ladder is tight.

---

## 12. Sources

- Patterson, T. & Jenny, B. (2011). *The Development and Rationale of Cross-blended Hypsometric Tints.* Cartographic Perspectives 69. — four environment classes, convergence at altitude, the misreading problem.
- Patterson, T. & Jenny, B. (2013). *Evaluating Cross-blended Hypsometric Tints: A User Study.* Cartographic Perspectives 75. — readers describe green as vegetation/forest/grass far more than as elevation.
- Patterson, T. *Using Cross-blended Hypsometric Tints for Generalized Environmental Mapping*, shadedrelief.com/hypso. — technique and the "if you can't beat them, join them" argument.
- Imhof, E. (1982). *Cartographic Relief Presentation.* — hypsometric tint design; the critique of spectral/polychromatic tints.
- Huffman, D. & Patterson, T. *The Design of Gray Earth.* Cartographic Perspectives 74. — monochrome terrain, 40% → 10% black ladder, local rather than global ramps.
- Brewer, C. *ColorBrewer.* — qualitative palettes cap out at 9–12 classes before confusion; sequential ramps for ordered data.
- Mullen, K. T. (1985) and follow-ups. — chromatic acuity ~11–12 c/deg versus luminance acuity ~40–50 c/deg.
- von Bezold / Munker–White literature; see overviews of colour assimilation. — small interspersed areas blend, large adjacent areas contrast.
- de Mello, M. / dsyn.studio, *How to build a colour-blind-safe palette*; and standard CVD references. — lightness survives red-green deficiency; blue–orange axis; prevalence ~8% of males.
- Google Maps 2023 palette refresh + published design tokens (`#f4efe3` land, `#c1efda` park, `#7bd4e9` water). — a working flat, textureless, zoomable map.
- Mini Metro post-mortems and design analyses. — 14 core colours total; "reads without a tooltip, from a still frame"; negative space as the readable field.
- Pixel-art tile guidance (8–16 colour palettes, dithering only on large static areas, never on small or animated content). — the shimmer argument behind §7.
- Landscape-painting value-structure practice (notan, 3–5 value masses, squint test, greyscale check). — "colour attracts the eye, value gives the structure".
