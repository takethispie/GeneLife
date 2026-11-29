# `GET /api/genoses/positions` — the agents' draw positions

**Status:** implemented. **Scope:** the data path the renderer polls to draw individual
genos markers. Its own resource, deliberately separate from the map protocol.

## Why it is not part of the map protocol

The map (tiles, buildings, manifest) is **static and cacheable**: a chunk is byte-stable per
`(specHash, cx, cy)` and the client re-uses it until the viewport or the world changes. Agents
**move every tick**. Putting positions into the static chunk batch would either force a batch
rebuild per tick (discarding the caching that makes 32000² servable) or serve stale tiles.

So this read has its **own contract** — no `specHash`, no chunk grid, no manifest entry, no
`MapProtocolSelfTest` check. A client that only wants the map is never forced to know agents
exist. The map protocol is provably untouched by this change: the manifest `specHash` is
identical before and after, and the Godot `MapProtocolSelfTest` stays 40/40.

## The endpoint

```
GET /api/genoses/positions
    ?minX=&minY=&maxX=&maxY=   (optional; world TILE coordinates)
  -> 200 { "asOfTick": <long>, "genoses": [ { "networkId": <ulong>, "x": <float>, "y": <float> } ] }
```

- **Position only.** Identity, household, needs and money stay on `GET /api/genoses`. The draw
  path is polled far more often, so it carries the smallest shape that places a marker.
- **`x`/`y`** are world-space coordinates (`tiles × MapOptions.TileSize`, fractional between
  tiles while moving) — the same space as `GenosStatus.x`/`y`. Tile coordinates are
  `floor(x / TileSize)`.
- **The rectangle** filters by the agent's tile, inclusive on both bounds: an agent is returned
  when `minX ≤ tileX ≤ maxX` and `minY ≤ tileY ≤ maxY`. All four bounds must be supplied
  together, or **none** — with none, every agent is returned.
- **`asOfTick`** is the simulation tick the positions were read at. It is the freshness stamp
  (below).

### Failure modes (defined, and distinct from the map's)

| Request | Response |
|---|---|
| No world loaded | `200` `{ "asOfTick": <tick>, "genoses": [] }` — an **empty** read, never a 500 |
| Partial rect (some but not all of the four bounds) | `400` `{ "code": "incomplete-rect" }` |
| Inverted rect (`min > max`) | `400` `{ "code": "invalid-rect" }` |

## Freshness — `asOfTick`

The hub already pushes a world snapshot every tick (`SendSnapshot` / `SendSnapshotDelta`, each
carrying `tick`). The client compares `asOfTick` against the tick it last saw on that hub
signal: equal means *current*, lower means *stale*. A stale payload is rendered as stale (or
the request retried) — never as a plausible zero. This is V8 AC-4b. No second push mechanism
is introduced: the hub's tick signal is the clock.

## Cadence

**Recommended poll: 2 Hz (every 500 ms).**

At the ruled 32000² extent an agent covers roughly one tile per second, so a 500 ms sample is
at most **half a tile** of travel — smaller than a marker's own footprint, so the eye reads
continuous motion (and the renderer may interpolate between samples). The simulation ticks at
~20 Hz; 2 Hz is a genuinely **low** rate, ten times below the tick rate, which is what a moving
read wants.

## Payload budget

Measured end-to-end (integration test `Payload_budget_at_a_representative_viewport`, ruled
extent 32000² and population 5000):

| Rect | Agents | Bytes |
|---|---:|---:|
| None (whole world) | 5000 | 155,027 (~151 KiB) |
| Representative 1080p view, 80×45 tiles | 5000 | 155,027 (~151 KiB) |

Per agent the payload is ~31 bytes (`{ "networkId":…, "x":…, "y":… }`). At the 2 Hz cadence the
cost is therefore **~310 KiB/s** — and only while a populated view is on screen; a client that
gates the request by zoom (as it already gates Tier B) sends nothing at overview zoom.

**Caveat measured here:** at 32000² the whole population spawns on the town's spawn tiles near
the origin (measured bounding box: tiles `x[0..1] y[0..1]`), so a viewport that shows the town
holds essentially the whole population — the rect filter cannot reduce the payload below what is
genuinely in view. The filter still bounds the cost correctly; it just has little to trim while
the town is a handful of tiles. (Whether the population should spread across a 32000² world is a
separate world-generation question, not this endpoint's.)

## Tests

`Genelife.Api.IntegrationTests/Endpoints/GenosPositionsEndpointTests.cs` — the endpoint's **own**
self-test, independent of the map's Godot `MapProtocolSelfTest`:

- agents come back with real positions and a non-zero `asOfTick`; the count matches a direct
  simulation query over the live world;
- a rect read's count and ids match a direct query for the same rect, and every returned agent's
  tile lies inside the rect;
- a rect covering the world returns every agent;
- a partial rect and an inverted rect are each a defined `400`;
- the payload budget table above.
