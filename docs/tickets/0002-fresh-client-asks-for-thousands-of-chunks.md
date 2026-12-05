# A fresh client asks for thousands of chunks and stalls the simulation

- **Status:** open
- **PR:** —

## Context

On a genuinely clean world — empty Postgres, `simulation.db` removed, server `Genelife.API` on
`:5288`, client `GeneLife.Desktop` launched exactly as the dev-pair skill says
(`--map-server=http://localhost:5288 --preload-world`, no `--map-zoom`) — the opening client stalls
the world it just joined. Its config line for that run reads `zoom=auto`, `prefetch=on`,
`preloadWorld=on`, world = 62 500 chunks (250×250 chunks of 64 tiles, per the chunk protocol).

The opening zoom walked down on its own: `zoom=0.75000` → `0.23438` → `0.20380` → `0.17722` →
`0.15411` → `0.13400`. At 0.13 the 1920×1080 viewport spans ~452×254 tiles, which at the protocol's
64-tile chunk is roughly 8×4 chunks for one screen — tens, not thousands.

The stream then asked for far more than one frame can absorb:
`fetch_last=10001ms/1643missing/459landed fetches=5@19847ms`, `superseded=53`, `filling=3722ms`,
`resident=0` — fetches hitting the 10 s ceiling and landing nothing, 1 643 chunks requested in a
single batch, and no chunk resident at all once the burst finished.

The server paid for it: `Simulation tick overran budget: 34758.02ms > 50.00ms; overruns=7` and
`Simulation loop dropped 695 catch-up tick(s); backlog exceeded 5 ticks (total dropped: 958)`, later
`total dropped: 1046`. The loop's budget is one fixed step — 20 Hz, 50 ms, `MaxCatchUpTicks = 5`
(`Genelife.Application/Services/SimulationLoop.cs`) — so a 34.8 s tick is the world losing nearly
three quarters of a minute of simulation in one step. The log does not attribute that overrun to a
named system; what is recorded is that it landed in the same window as the 1 643-chunk request.

Meanwhile the HUD showed `state=live` with a frozen tick (`asOfTick=606` repeated for ~15 s) — per
the dev-pair skill, live with a frozen tick is a stalled client, not a running one. It recovered by
itself about a minute later (`resident=20`, tick advancing past 1014), so this is a startup-thrash
defect, not a permanent failure: nothing is broken forever, the first two minutes are just spent
fighting the world instead of playing it.

## Acceptance

- A fresh-world pair started exactly as the dev-pair skill says reaches `state=live` with the tick
  advancing and chunks resident, without the stream ever asking for more chunks than its own budget
  can absorb in one pass (today: 1 643 requested in a single batch).
- Across the first two minutes of a fresh world, the server's own metrics report no tick overrun
  above 500 ms and no dropped catch-up ticks (today: one 34 758 ms overrun, 1 046 dropped).
- Evidence is the server metrics log and the client stream log from that run, plus whatever gate is
  added to prove it can fail.

## References

- `docs/research/grid-map-mutation.md` — the chunk geometry this world is made of (64×64 tiles,
  250 chunks per side, 62 500 chunks).
- `Genelife.API/Endpoints/Wolverine/MapEndpoints.cs` — `GET /api/map/chunks`: one request per
  viewport rectangle, no cap on the rectangle's area.
- `Genelife.Application/Services/SimulationLoop.cs` — the 50 ms budget, `MaxCatchUpTicks = 5`, and
  the two log lines quoted above.
- `.agents/skills/dev-pair/SKILL.md` — the exact pair-start procedure used for this run, and the
  "live with a frozen tick is a stalled client" reading the HUD was judged against.
