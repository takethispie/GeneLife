# Initial population distribution

**Status:** implemented. Rule owner: world generation (`Genelife.Domain/Map/MapSpawner.cs`).

## The defect this settles

A ruled 32000² world with the default population of 5,000 placed **every agent on
four tiles at the origin** — `(0,0), (0,1), (1,0), (1,1)`. Two workers found it
independently, from the API side and the client side. The renderer was correct; the
data was collapsed, so the client's agent layer could not show individual markers on
live data at any zoom.

Root cause: the population was placed by round-robining the agent's network id across
`GeneratedMap.SpawnPoints`, the small **town anchor** set (≤9 tiles clustered on the
tiles next to the origin). Four distinct tiles, ~1,250 agents each.

## The rule

A new genos is placed on **a uniform, deterministic scatter over the whole ruled
extent, on a walkable tile** — `MapSpawner.FindScatteredTile(map, sequence)`.

- **Uniform**, not clustered, not road-following. The simulation has no
  settlement-detection or placement-affinity model, and the seed buildings themselves
  are parked by lot id in one corner of the map, so "place each genos at its home
  entry" collapses exactly as hard as the town anchor did. A uniform scatter is the
  honest placeholder for a simulation that does not yet model settlements: it puts
  every agent on its own plausible tile across the full extent rather than inventing a
  structure the sim does not have.
- **Sparse by design.** 5,000 genoses over 32000² is ≈1 per 200,000 tiles. The point
  is not density; it is that the population occupies distinct places, not one point.
- **Deterministic.** The tile is a pure function of `(world seed, genos network id)`.
  The same world and the same genos always land on the same tile, across processes
  and machines. Water and occupied (building) tiles are rejected with a deterministic
  retry; in practice the first draw lands.
- **O(1) per placement.** Classification is a pure function of the coordinate (Rule 1
  of `world-scale-migration-32000.md`), so there is no per-world structure to scan.

Measured on seed 76, 32000², population 5,000: **5,000 distinct tiles / 5,000 distinct
world positions**, spanning `x[-15995..15996] y[-15985..15999]` — the full ruled
extent.

## Movement

Movement **is** modelled — `WorkScheduleSystem` relocates an employee to its office
entry at shift start and to its home entry at shift end. But at the ruled 32000²
extent the commute **cannot be solved**: the pathfinder caps a route at
`MaxPathLength = 4096` tiles and serves 32 requests/tick, and the seed buildings sit
in one corner while an agent may stand tens of thousands of tiles away. A path that
does not fit is dropped silently and the agent does not move — the documented status
quo of `world-pathing-decision.md`. That is why positions in the ruled world are
**static across ticks**: the spread population stays put, and so did the collapsed one.
Fixing the commute at this scale is explicitly out of scope here (it is the pathing /
locality work, not world generation).
