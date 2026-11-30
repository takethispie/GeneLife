# Visual target — one finished 16 km inland map

**Companion to:** [`visual-target.html`](visual-target.html) — open it in a browser; it is the one-page target.
**Date:** 2026-11-30 · **Status:** target document, not generator output.

## What it is for

The six research streams say *how* to generate a credible world. This page says *what the result should look like*,
so the first implementation card has something concrete to aim at and a reviewer has something to reject against.

Two views:

1. **The whole canvas (16 km)** — one primary city at a river confluence, 3–6 towns at Christaller spacing,
   hamlets between them, a ridge anchoring relief on the NW edge, hills/forest/dry upland inland, an endorheic
   basin as a legal closed lake, and **no sea anywhere**.
2. **True scale (one 1 km square)** — blocks 96 m, local streets 6 m, collectors 12 m, arterials 20 m,
   a boulevard of two 32 m carriageways with an 8 m planted median, a river with 2–3 tile smoothed banks, and a
   **cardinal staircase** standing in for a diagonal.

## The design rules the picture encodes

| Rule | How it shows up on the page |
|---|---|
| Districts **cross, they do not nest** | the city is a set of overlapping blobs (core, residential, industrial, parks) — the visual opposite of concentric rings |
| One city, not a city filling the map | the urban blob is ~2.5 % of the canvas; most of the world is countryside |
| Roads carry a **width hierarchy** | locals are hairlines, collectors obvious, arterials unmistakable, the boulevard dominates |
| Diagonal is a **staircase**, never a diagonal | bottom of the inset, steps of 2× road width |
| Water is **hydrological**, not decorative | the river descends from the high edge and leaves the map; the tributary joins at the city; the basin lake has no outlet |
| Relief is **anchored**, not random | high ground on the NW edge, plains elsewhere, which is also what gives drainage a direction |
| Colour is the only carrier of meaning | 8 region classes, measured ΔE ≥ 10, colour-blind safe |

## Numbers behind the picture

- Canvas 16 km · 256 km² · 1 tile = 1 m²
- City core radius 1,500–2,500 tiles; towns 3–6 at spacing ratio ≈ 2.6
- Block pitch 96 m; collector 384 m; arterial 768–800 m; 2–4 trunk routes (not a lattice)
- Road widths 2–3 / 6–9 / 12–16 / 20–30 / 30–60 m
- River ≥ 3 tiles wide after smoothing; lake cover 1–4 % of land
- Palette: deep water `#17517a`, forest `#467553`, grass `#7a915f`, dry `#b8ae87`, rock `#2c2d33`,
  snow `#ebeff2`, urban `#f4efe3`, park `#c1efda`

## Honest limits of this page

- **It is hand-drawn schematically, not generated.** Constraint compliance (cardinal roads, block pitch, widths,
  palette) is deliberate; the specific layout is illustrative.
- **Roads are exaggerated ~7×** at canvas scale, because a 6 m street is 0.34 px at 62.5 px/km. True widths are
  visible in the 1 km inset only.
- **No buildings**, per scope — urban ground is shown as fabric, not as structures.
- **Not a style reference for art.** The palette is the measured set, but the shapes here should not be traced;
  they illustrate *structure*, not composition.
