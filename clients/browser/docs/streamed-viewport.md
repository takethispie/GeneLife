# Streamed viewport — the browser client at 32000×32000 tiles

**Context:** `docs/research/world-scale-migration-32000.md` §2 in the server repo. At
32000 tiles a whole-map fit needs ≈0.05 px/tile (240× below the old `minZoom`), so the
browser's "overview" can no longer be the map render: it is a **cartogram**, and the
tile-true view is a **streamed viewport**. This document is the browser half of that
redesign; the Godot half (`GeneLife.Desktop`, `scripts/Map/*`) is the proven precedent.

## Two tiers, by design not by zoom level

| Tier | View | Source | Resolution |
|---|---|---|---|
| **A** | world / minimap | the server's coarse overview — one built-density class per chunk (encoding v2) | 1 texel per 64-tile chunk (500×500 at 32000) |
| **B** | local / camera | the server's chunk endpoints, RLE per chunk | 1:1, tiles |

Never downscale Tier B for the world view (unreadable), never use Tier A for the local
view (it lies about geometry). Tier A is built from the overview **alone**
(`map-tier-a.ts`), which is the constraint made structural: at 32000² it is 1.02e9
tiles, so a client cannot and must not derive the cartogram from tiles.

## Modules

| File | Role |
|---|---|
| `simulation/map/map-viewport.ts` | the ONE viewport rect: camera rect → prefetch ring → chunk-aligned → chunk set (no round trip) + the zoom gate + the entity fence |
| `simulation/map/map-tier-a.ts` | rasterise the overview's RLE into the world cartogram (fails closed) |
| `simulation/map/map-session.ts` | orchestration: manifest + overview once at open; one batched chunk request per viewport; cache keyed `(cx, cy, specHash)`; backoff + spec-mismatch recovery |
| `simulation/map/viewport-map.ts` | assemble the moving window (`DecodedMap`) from resident chunks + scoped buildings, for targeting/selection |
| `render/map/overview-layer.ts` | Tier A in world space (the whole-map view + the backdrop under the tile tier) |
| `render/map/minimap-layer.ts` | the screen-space minimap: the cartogram + a pure-transform viewport rect |
| `render/map/tile-layer.ts` `renderStreaming` | draw only resident chunks' tiles for the viewport rect; a missing chunk is skipped, so the cartogram shows through |

## Zoom model

`Camera.setWorldExtent(manifest)` sets the extent from the **manifest**, not a decoded
map, and `fitZoom()` is **unclamped at the low end** so the whole 32000-tile world is
frameable. The renderer gates the tile tier on `pixelsPerTile`: below the threshold the
cartogram carries the view and **no chunk is requested**.

The threshold is the **manifest's** rule, not a client constant - `zoom-tiers.ts` reads
`manifest.zoomTiers.tilesToBlocksPixelsPerTile` and falls back to the contract default
(`GAME_CONSTANTS.streamMinPixelsPerTile`, 6) when an older server omits the field. That one
source is shared with the Godot client so the two cannot drift (`docs/api/map-protocol.md` in
the server repo).

## Failure semantics

A failed chunk request backs off (500 ms → 8 s) and **never purges the cache or blanks
the map** — already-loaded chunks and the cartogram keep rendering. A 409
`spec-mismatch` re-fetches the manifest/overview and retries once; a new `specHash` is a
full cache purge.

## Live vs fixture

Live mode drives the two-tier viewport over the HTTP map protocol
(`/api/map/manifest|overview|chunks`) and **suppresses the whole-map SignalR snapshot**
(~11 GB at 32000²). Fixture mode (`?fixtures=1`) keeps the legacy whole-map path with the
small fixture worlds; `?fixtures=1&streaming=1` drives the streaming path from a
procedural world with no server.
