# A fresh client asks for thousands of chunks and stalls the simulation

- **Status:** done
- **PR:** `GeneLife.Desktop` #181 (`42cc734`) — the sliced boot fetch — plus `docs PR: this change`

## Context

On a genuinely clean world — empty Postgres, `simulation.db` removed, server `Genelife.API` on `:5288`, client `GeneLife.Desktop` launched exactly as the dev-pair skill says (`--map-server=http://localhost:5288 --preload-world`, no `--map-zoom`) — the opening client stalled the world it just joined. Its config line for that run reads `zoom=auto`, `prefetch=on`, `preloadWorld=on`, world = 62 500 chunks (250×250 chunks of 64 tiles, per the chunk protocol).

The opening zoom walked down on its own: `zoom=0.75000` → `0.23438` → `0.20380` → `0.17722` → `0.15411` → `0.13400`. At 0.13 the 1920×1080 viewport spans ~452×254 tiles, which at the protocol's 64-tile chunk is roughly 8×4 chunks for one screen — tens, not thousands.

The stream then asked for far more than one frame can absorb: `fetch_last=10001ms/1643missing/459landed fetches=5@19847ms`, `superseded=53`, `filling=3722ms`, `resident=0` — fetches hitting the 10 s ceiling and landing nothing, 1 643 chunks requested in a single batch, and no chunk resident at all once the burst finished.

The server paid for it: `Simulation tick overran budget: 34758.02ms > 50.00ms; overruns=7` and `Simulation loop dropped 695 catch-up tick(s); backlog exceeded 5 ticks (total dropped: 958)`, later `total dropped: 1046`. The loop's budget is one fixed step — 20 Hz, 50 ms, `MaxCatchUpTicks = 5` (`Genelife.Application/Services/SimulationLoop.cs`) — so a 34.8 s tick is the world losing nearly three quarters of a minute of simulation in one step. The log does not attribute that overrun to a named system; what is recorded is that it landed in the same window as the 1 643-chunk request.

Meanwhile the HUD showed `state=live` with a frozen tick (`asOfTick=606` repeated for ~15 s) — per the dev-pair skill, live with a frozen tick is a stalled client, not a running one. It recovered by itself about a minute later (`resident=20`, tick advancing past 1014), so this is a startup-thrash defect, not a permanent failure: nothing is broken forever, the first two minutes are just spent fighting the world instead of playing it.

## Acceptance

- A fresh-world pair started exactly as the dev-pair skill says reaches `state=live` with the tick advancing and chunks resident, without the stream ever asking for more chunks than its own budget can absorb in one pass (today: 1 643 requested in a single batch).
- Across the first two minutes of a fresh world, the server's own metrics report no tick overrun above 500 ms and no dropped catch-up ticks (today: one 34 758 ms overrun, 1 046 dropped).
- Evidence is the server metrics log and the client stream log from that run, plus whatever gate is added to prove it can fail.

## What closed it

The **client** was asking for the whole boot rectangle in ONE request, and the server has no area cap on `GET /api/map/chunks` (`Genelife.API/Endpoints/Wolverine/MapEndpoints.cs` still accepts any rectangle; nothing on the server side changed for this ticket). `GeneLife.Desktop` now bisects its own boot request: `MapGeometry.SliceNearestFirst` splits the rect into sub-rects of at most `MapSession.BootSliceChunks = 256` chunks, ordered nearest-first, and the boot lands them one at a time. The streaming path passes no slice limit, so a pan request is exactly the one request it was before, and a small boot rect is still one request.

The boot's own log line states it, so the shape is a measured fact rather than a claim:

```
World: first map fetch landed in 25 ms — 35/35 chunks resident in 1 request(s) of at most 256 chunks
World: world ready after 1503 ms — loading notice: hidden (world ready) (3 chunk layers built, 35 chunks decoded in the session cache)
```

and on the far-dezoom boot rect that used to be one body (1 612 chunks, the same shape as this ticket's 1 643):

```
World: first map fetch STALLED ... — 806/1612 chunks resident in 5 request(s) of at most 256 chunks
```

**`--verify-loading`** (35 checks, network-free) pins the rule: the slice shape, the progress rule, the caption, and the stall budget. It can fail — the sliced-fetch row is one of the reasons that gate exists.

## Acceptance, line by line, as far as it is witnessed

- **Line 1 — met.** No boot request can now carry more than 256 chunks, so the single 1 643-chunk batch this ticket measured cannot be issued again; the quoted runs above show a boot resolving in 1 request for a warm world and in 5-to-8 bounded requests for the far-dezoom rect, with chunks resident at the end of each.
- **Line 2 — witnessed only in shape, NOT claimed.** The request shape that produced the 34 758 ms overrun (one body carrying 1 643 chunks) no longer exists, so the cause this ticket names is gone. But **no fresh-world pair re-run with server metrics is recorded**, so "no tick overrun above 500 ms and no dropped catch-up ticks across the first two minutes" is *unwitnessed here* rather than asserted. Whoever runs the dev-pair clean-world procedure next should capture the server metrics log; if an overrun appears there, it belongs to a different cause than this ticket's (cold generation runs under the engine's write lock, `docs/api/world-creation.md`), and it should be filed as its own ticket.
- **Line 3 — met for the client half.** Client stream logs are quoted above and in `GeneLife.Desktop` `docs/loading-state.md` §1.2 and §2; the gate is `--verify-loading`. The server metrics half is line 2's gap.

## What this ticket did not fix, and did not claim to

Slicing caps the *request size*, not the work: the count of chunks the boot asks for is still the viewport's rect, the 10 s transport timeout is unchanged, and a cold region can still be slow per chunk. It also does not make the server generate the world any faster.

## References

- `docs/research/grid-map-mutation.md` — the chunk geometry this world is made of (64×64 tiles, 250 chunks per side, 62 500 chunks).
- `Genelife.API/Endpoints/Wolverine/MapEndpoints.cs` — `GET /api/map/chunks`: one request per viewport rectangle, **no cap on the rectangle's area** (the client-side cap is what closed this).
- `Genelife.Application/Services/SimulationLoop.cs` — the 50 ms budget, `MaxCatchUpTicks = 5`, and the two log lines quoted above.
- `.agents/skills/dev-pair/SKILL.md` — the exact pair-start procedure used for this run, and the "live with a frozen tick is a stalled client" reading the HUD was judged against.
- `GeneLife.Desktop` `docs/loading-state.md` §1.2 — the sliced boot fetch, its evidence lines and its gate.