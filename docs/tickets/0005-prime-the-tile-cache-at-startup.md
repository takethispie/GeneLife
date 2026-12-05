# Prime the whole map's tile cache at startup

- **Status:** in-progress
- **PR:** #338

## Context

A viewport request pays the **cold per-chunk render** for every chunk it asks for the first time, and
that render runs inside the request while it holds the engine's **world write lock** — the same lock
`SimulationEngine.Tick` takes. So a cold request does not just make the caller wait, it stops the
world: the tick loop cannot advance until the request's chunk rects are built.

Measured on this machine, server `Genelife.API`, world 16 000² (250×250 chunks of 64 tiles =
**62 500 chunks**), ticks at 20 Hz:

- **Cold: ~11–37 ms per chunk.** The owner's run on `:5288`: 72 chunks = 0.82 s, 20 chunks = 0.42 s,
  a 41×40 = **1 640-chunk rect = 33.34 s**, and the bench log recorded `Simulation tick overran
  budget: 33286.62 ms > 50.00 ms` with 0 ticks advanced and 667 dropped. Reproduced from an
  unmodified `origin/develop` build on the same machine (own instance, `:5388`, world seed 1,
  2 500 genoses): the same 1 640-chunk rect (`cx 0..40`, `cy 0..39`) took **37.41 s**, 4 611 525 B,
  with `Simulation tick overran budget: 37041.06ms > 50.00ms` and `dropped 736 catch-up tick(s)`;
  72 chunks = 2.10 s; 20 chunks = 0.58 s.
- **Warm: ~0.5 ms per chunk** — the same rects cost 0.034 s (72) and 0.78 s (1 640) in the owner's
  run, because the chunk is then a dictionary hit in `TileGrid`'s cache.
- The build runs under the write lock (`SimulationEngine.BuildMapChunks` takes `WriteLock()`, `Tick`
  takes the same lock), which is why a 1 640-chunk cold build froze the tick loop for those 37 s.
- Startup caches **nothing**: `TileGrid` renders a chunk on first access and keeps it in an
  unevicted `Dictionary<long, TileFlags[]>`; the whole-map snapshot path is refused above
  `WholeMapSnapshotTileBudget` (512×512 tiles), so a 16 000² world is chunk-protocol only.
- There is **no eviction and no budget, by the owner's ruling** (2026-12: "we do not need eviction —
  even 1 GB is nothing for a game server — we need every chunk cached at startup"). Memory is not a
  constraint: 4 KB of flags per chunk × 62 500 chunks ≈ **250 MB** (measured heap after a full prime
  was not recorded; the figure is arithmetic from the chunk size, not a measurement).

The narrow scope this ticket covers: hold the **whole map's tiles in memory from startup**, so no
viewport request ever pays the cold cost again. Nothing else — no eviction, no cap, no change to the
request path, the chunk encoding, the client or the generation itself.

## What this does

- `TileGrid.PrimeAll(maxChunks)` renders the world **row-major** (`y` outer, `x` inner) through
  `ChunkData` — the same private method `ChunkTile` uses, i.e. the **same `chunkRenderer` (the
  `ChunkStore` base render) and the same `chunks` dictionary a request reads**. There is no second
  code path and no second cache. It is resumable (an internal cursor) and returns
  `TilePrimeStep(Primed, PrimedTotal, TotalChunks, Complete)`; `CachedChunks` reports the cache size.
  It only reads: a primed tile is the tile the request path would have rendered itself.
- `SimulationEngine.PrimeMapChunks(TimeSpan sliceBudget, int maxChunks = 32)` takes the world write
  lock for **one slice**, renders chunk by chunk and stops when the slice budget is spent (or
  `maxChunks` is hit), so the lock is **released between slices**. It is a no-op (complete) when no
  world is loaded, so a prime racing a world reset shuts itself down.
- `SimulationManager` runs the slicer in a fire-and-forget background task, started from every path
  that materialises a world — boot restore, `StartSimulation`, `RestoreSnapshot`, `CreateMap` — and
  cancels the previous prime when the world is replaced. It logs a line per ~10 % of the world and a
  completion line with the total chunks primed and the elapsed time.

**Slice parameters exactly** (the next decision is about parallelising this loop, so these are the
numbers to argue against):

- **Single-threaded**: one background `Task`, one slice at a time, no parallelism.
- **Slice length**: the lock is held for as many chunks as fit in **12 ms** of wall time, with a
  **minimum of one chunk** — so in practice **one chunk per lock hold** (~25 ms including render
  + bookkeeping at this world size), occasionally two if a chunk rendered in under 12 ms.
  `maxChunks = 32` is only a hard cap; 32 slices' worth is never reached inside 12 ms.
- **Pause between slices**: **10 ms** (`Task.Delay(10)`) with the lock released.
- Cancellation: replaced world, shutdown, dispose.

**Measured priming cost, and the honest headline — this is not (yet) a win:**

- The prime walked **25 000 of 62 500 chunks in 877.6 s** before its run was stopped, i.e.
  **28.4 chunks/s ≈ 35 ms per chunk** including the 10 ms pause (≈25 ms rendering). Extrapolated
  linearly, the full map is **~2 200 s ≈ 36.6 minutes** of background priming.
- On this machine the cold chunk average in the baseline run is 22.8 ms (37.41 s / 1 640), so the
  prime's ~25 ms per chunk is consistent with cold rendering — the prime is dominated by the render,
  not by its own bookkeeping or the pause.
- So the primer currently costs **~36.6 minutes of background work to remove ~37 s of cold cost per
  1 640-chunk rect**. It only pays off if enough rects are requested (or the whole map is), and it
  needs to be faster (parallel rendering, or priming during world generation where the CPU is already
  hot) before it is a boot-time fix rather than a background chore.

**Tick impact while priming** (measured, `:5388`, 2 500 genoses, prime to 40 %):

- The loop logged **8 overruns over the 877.6 s prime window**, counter `overruns` 3 → 11 (two were
  counted but throttled out of the log by the loop's 5 s overrun-log interval):
  `59.22 ms`, `65.83 ms`, `59.26 ms`, `50.74 ms`, `50.29 ms`, `51.89 ms`, `60.73 ms`, `61.48 ms`
  against the 50 ms budget — i.e. **a running tick can be delayed past its budget by a single chunk's
  render**, because the world write lock is held for one whole chunk at a time and a chunk's cold
  render can itself exceed 50 ms.
- **0 dropped catch-up ticks during the prime** (`Simulation loop dropped …` does not appear after
  the world-creation line), and the world keeps ticking at its normal rate.
- The non-prime overrun in the log (`4244.63 ms`, 81 dropped ticks) is **world creation**, before the
  prime starts, and appears identically on an unmodified `origin/develop` build.
- For comparison, the cold 1 640-chunk request froze the loop for **37 041 ms** and dropped
  **736** ticks.

**Not measured / not verified:** the run was stopped at 40 % of the prime, so **no warm rect and no
whole-map rect was timed after the prime completed**. The acceptance below states the warm numbers
the prime is supposed to produce (the owner's ~0.78 s for 1 640 chunks, ~0.5 ms/chunk); they are
**not** verified by this ticket yet, and nothing here should be read as evidence that they are.

## Acceptance

Observable statements, only about priming:

- On a fresh world, every chunk's tiles are in the server's in-memory cache once startup priming has
  finished, so a request for any rect (including the whole map) is served at warm cost: the
  1 640-chunk rect that took 33.34 s / 37.41 s cold comes back in about the warm figure (~0.8 s),
  evidenced by a measured before/after on this machine. **Unmet as of this PR — see "Not measured"
  above.**
- The prime reports progress (a log line at least every ~10 % or every N chunks) and states the
  total chunks primed and elapsed time at completion. **Met** (10 % lines, `28.4 chunks/s`).
- The prime does not make the game unusable while it runs: it runs in bounded slices that release
  the write lock between them, so the tick loop keeps running. **Measured: the loop never stopped and
  dropped no ticks, but 8 ticks overran their 50 ms budget inside the prime window (50.3–65.8 ms).**
  The alternative — completing the prime before ticks start — was rejected because it would make a
  fresh 16 000² world unavailable for the whole prime (~36.6 min extrapolated).
- The pinned map/population digests are unchanged: priming is a read path, it must not move a tile.
  **Not re-run in this PR** (the wider tiers were not executed): the change touches no generation
  code and the prime renders through the request path's own renderer into a cache, so it has no way
  to move a tile. The new `TileGridPrimeTests` prove the primed tiles equal the tiles a cold read
  renders, chord for chord, over whole and clipped chunk grids (`7/7` pass).

## References

- `docs/research/grid-map-mutation.md` — the chunk geometry (64×64 tiles, 250 chunks per side,
  62 500 chunks) and the chunk-local addressing this prime walks.
- `docs/plans/worldgen-rewrite/README.md` — P1's chunk store, which sits between the pass pipeline
  and every reader; `TileGrid`'s chunk cache is the layer directly above it, and priming fills
  exactly that layer.
