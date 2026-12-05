# Initial population distribution

> **SUPERSEDED (2026-11-30) — the extent and population below are historical.** This is the
> dated record of the placement work: it measured the world at the **then**-default extent and
> population of 5,000. Both have since moved on the PO's instructions — the product extent is
> now 16,000×16,000 (`MapOptions.Default`, #188) and the default population is now **2,500**
> (`WorldPopulation.Default`, lowered from 5,000 on the PO's *"lower population from 5000 to
> 2500"*, 2026-11-30). The **placement rule** this document defines
> (`MapSpawner.FindSettlementTile`) is unchanged; only the extent and the population it was
> measured at are superseded.

**Status:** implemented. Rule owner: world generation (`Genelife.Domain/Map/MapSpawner.cs`,
`FindSettlementTile`).

## The two defects this settles

The rule has been wrong twice, in opposite directions, and the second wrong answer is
the interesting one because it was *defensible arithmetic*.

1. **Collapsed onto 4 tiles.** A world at the ruled extent with the default population of
   5,000 placed **every agent on four tiles at the origin** — `(0,0), (0,1), (1,0),
   (1,1)` — by round-robining the agent's network id across `GeneratedMap.SpawnPoints`,
   the small ≤9-tile *town anchor* next to the origin. The renderer was correct; the
   data was collapsed, so the agent layer could not show individual markers at any
   zoom. (Fix: `t_a145b977`/PR #157.)

2. **Smeared over the whole extent.** PR #157 left the distribution rule open and
   replaced the anchor with a **uniform scatter over the full ruled extent**. That is
   correct arithmetic — 5,000 agents over the then-default extent is ≈1 per 200,000 tiles — and
   visually empty: a screen at the city holds **0–3** of them, so the client's agent
   layer faithfully drew nothing (`genos: entities=0 visible=0`). Technically
   delivered, visually absent.

A population simulation wants neither a point nor a smear. It wants **settlements**.

## The rule

A new genos is assigned to a **settlement** and placed on a walkable tile drawn
uniformly (by area) inside that settlement's disc — `MapSpawner.FindSettlementTile`.

| Settlement | Centre | Radius (tiles) | Share of population |
|---|---|---:|---:|
| **Capital** | world origin `(0,0)` | 160 | 60% |
| **Satellites** ×6 | ring at 1/4 of the smaller side (8,000 tiles at the extent then in force) | 60 | 40% (÷6) |

- **The capital is centred on the world origin** — the map's spawn anchor
  (`GeneratedMap.SpawnPoints`) and the tile the client's camera opens on. That is the
  tile a player sees first, and it is the tile the acceptance criterion is about.
- **Why some agents are elsewhere.** A single-city world is more honest than a smear,
  but leaving the rest of the map *entirely* empty is its own lie, and the
  simulation is heading for a world of towns. So the capital holds the majority and six
  satellite towns hold the rest, as distinct places a future inter-town economy can
  hang off. (This is a stated choice, not an emergent artefact.)
- **Deterministic.** The tile is a pure function of `(world seed, genos network id,
  bounds)`. The same world and the same genos always land on the same place, across
  processes and machines. Water and occupied (building) tiles are rejected with a
  deterministic retry, then a bounded spiral around the settlement centre, then the
  town anchor.
- **O(1) per placement.** Terrain is classified on demand, so there is no per-world
  structure to scan.
- **A shared tile is ordinary, not a collapse.** Two agents may draw the same tile
  (birthday collision inside a compact town); the client's screen-cell cluster rule
  draws them as one dot. The forbidden state is 5,000 agents on 4 tiles, not a 1.5%
  collision rate.

## Measured (seed 76, the extent then in force, population 5,000)

- **5,000 agents, 4,926 distinct tiles** (≈1.5% birthday collisions inside the
  compact towns).
- **Capital holds 3,014** (60%); the six satellites hold the rest.
- Agent bounding box `x[-8,059..8,059] y[-6,986..6,986]` — seven towns, not the whole
  extent and not a point.

What a player sees, by viewport (the client's own agent read returns only what is in
the camera rect):

| View | Agents in view |
|---|---:|
| Godot desktop default (1080p, zoom 0.75 → 80×45 tiles) | **127** |
| 4K at the same zoom (160×90 tiles) | 534 |
| The card's logged viewport (832×576 tiles) | 3,020 |
| ±1,000 tiles | 3,020 |

So the default view at the city moves from **0–3 agents to 127** — the acceptance
criterion — and zooming out to the logged viewport shows the whole capital (3,020).

## Movement

Movement **is** modelled — `WorkScheduleSystem` relocates an employee to its office
entry at shift start and to its home entry at shift end. But at the ruled extent the commute **cannot be solved**: the pathfinder caps a route at
`MaxPathLength = 4096` tiles and serves 32 requests/tick, and the seed buildings sit
far from the capital. A path that does not fit is dropped silently and the agent does
not move — the documented status quo of `world-pathing-decision.md`. That is why
positions in the ruled world are **static across ticks**. Fixing the commute at this
scale is explicitly out of scope here (it is the pathing / locality work, not world
generation).

## A separate finding: the seed buildings are not in the capital

This rule puts the *population* at the world origin. It does not move the *buildings*.
Measured on seed 76, the 525 seed buildings are placed by the lot engine into
zone-ordered lots and therefore form thin columns at the map edge — 262 residential
anchors at `x = -15,983`, 260 offices at `x = -2,663`, two schools at `x = 3,985`, one
civic at `x = 6,649` — **not** a cluster at the world centre. That is the lot engine's
placement order (`WorldMap.LotsInPlacementOrder` walks lots by id, and
`MapGenerator.AssignZones` assigns zones by id range, so a zone is a contiguous run of
same-column lots), and it is a building-placement question, not a population one. It is
flagged here, not fixed: this card is the population-distribution rule. The desktop
client draws its own procedural city at the origin, so the visible city *is* at the
origin regardless; the sim's buildings should follow it in a separate card.
