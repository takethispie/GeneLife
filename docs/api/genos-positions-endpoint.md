# `GET /api/genoses/positions` — the agents' draw positions

**Status:** implemented. **Scope:** the data path the renderer polls to draw individual
genos markers. Its own resource, deliberately separate from the map protocol.

> **Extent note (amended 2026-11-30).** The payload and timing figures below were ruled and measured at
> the **32000×32000** product extent as it stood then; the PO has since halved the product extent to
> **16000×16000**, so today's authority is **`MapOptions.Default`** (`Genelife.Domain/Map/MapOptions.cs`).
> The measurements are kept exactly as taken (a smaller extent only shrinks them) — only the present-tense
> framing of the world size has been corrected.

## Why it is not part of the map protocol

The map (tiles, buildings, manifest) is **static and cacheable**: a chunk is byte-stable per
`(specHash, cx, cy)` and the client re-uses it until the viewport or the world changes. Agents
**move every tick**. Putting positions into the static chunk batch would either force a batch
rebuild per tick (discarding the caching that makes the world servable) or serve stale tiles.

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
| An agent has no position (the world's positions were not loadable) | `500` — a **fault**, not a plausible `(0,0)`. The endpoint refuses to fabricate a draw position. |
| The whole-population read where every agent shares one position | `500` — the agent layer is degenerate (a failed placement/persistence); refusing to serve a plausible zero. A rect read is not checked this way, because two agents can legitimately share a tile. |

**Never a fabricated zero.** A genos whose position was lost used to be served as
`{ "x": 0, "y": 0 }` with a `200` — a full-length array that "successfully" drew nothing, which
is how an exhausted-disk write came back looking like valid data (`t_9ee2f1ba`). The read now
fails loudly instead: a missing position, or a whole-population read collapsed onto one point,
is an error the caller sees. The write side is loud too — a failed periodic save is surfaced on
`GET /api/simulation/status` as `persistenceError` rather than swallowed.

## Freshness — `asOfTick`

The hub already pushes a world snapshot every tick (`SendSnapshot` / `SendSnapshotDelta`, each
carrying `tick`). The client compares `asOfTick` against the tick it last saw on that hub
signal: equal means *current*, lower means *stale*. A stale payload is rendered as stale (or
the request retried) — never as a plausible zero. This is V8 AC-4b. No second push mechanism
is introduced: the hub's tick signal is the clock.

## Cadence

**Recommended poll: 2 Hz (every 500 ms).**

At the then-ruled 32000² extent an agent covers roughly one tile per second, so a 500 ms sample is
at most **half a tile** of travel — smaller than a marker's own footprint, so the eye reads
continuous motion (and the renderer may interpolate between samples). The simulation ticks at
~20 Hz; 2 Hz is a genuinely **low** rate, ten times below the tick rate, which is what a moving
read wants.

## Payload budget

Measured end-to-end (integration test `Payload_budget_at_a_representative_viewport`, ruled
extent 32000² and population 5000):

| Rect | Agents | Bytes |
|---|---:|---:|
| None (whole world) | 5,000 | 182,768 (~178 KiB) |
| Default view at the city (1080p, zoom 0.75 → 80×45 tiles) | 129 | 4,468 (~4 KiB) |
| Zoomed out (832×576 tiles, the capital fully in view) | 3,030 | 107,267 (~105 KiB) |

Per agent the payload is ~37 bytes (`{ "networkId":…, "x":…, "y":… }`). At the 2 Hz cadence the
cost is therefore **~355 KiB/s** for the whole world — and far less while a normal view is on
screen; a client that gates the request by zoom (as it already gates Tier B) sends nothing at
overview zoom and only ~9 KiB/s at the default view.

**Population distribution:** the agents are clustered into settlements
(`Genelife.Domain/Map/MapSpawner.cs`), so a viewport at the world origin — the city — now holds
**129 agents at the client's default view** rather than the ~2 a uniform scatter put there. The
rect filter therefore trims the payload by ~40× at the default view instead of barely at all; the
rule and its numbers are in `docs/research/initial-population-distribution.md`.

## Tests

`Genelife.Api.IntegrationTests/Endpoints/GenosPositionsEndpointTests.cs` — the endpoint's **own**
self-test, independent of the map's Godot `MapProtocolSelfTest`:

- agents come back with real positions and a non-zero `asOfTick`; the count matches a direct
  simulation query over the live world, and the positions are **distinct** (a collapsed array of
  `(0,0)` fails — the `t_9ee2f1ba` regression);
- at the ruled 32000² extent / population 5000 the read returns ≥4,900 distinct positions with a
  median distance from the capital well above zero (never 5,000 zeros);
- a rect read's count and ids match a direct query for the same rect, and every returned agent's
  tile lies inside the rect;
- a rect covering the world returns every agent;
- a partial rect and an inverted rect are each a defined `400`;
- the payload budget table above.

Unit coverage of the loud failures lives in
`Genelife.Domain.Tests/Services/GenosPositionsIntegrityTests.cs`: a genos with no `Location` is
refused (not served as `(0,0)`), a whole-population read collapsed onto one point is refused, a
healthy read returns distinct positions, and a viewport read may still hold two agents on one tile.
